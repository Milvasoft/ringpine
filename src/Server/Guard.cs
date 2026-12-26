using LogServer.Access;
using LogServer.Query;
using LogServer.Storage;
using Microsoft.AspNetCore.Http.Features;

namespace LogServer;

/// <summary>Yetki ve ortak hata cevapları. Giriş uçları kendi anahtar denetimini yapar. Yetkisi yazılmamış uç kapalıdır.</summary>
public sealed class Guard(RequestDelegate next, MetaStore meta, LogServer.Ingest.Readers readers, ILogger<Guard> log)
{
    public const string Cookie = "session", Inside = "inside";
    private readonly RequestDelegate _next = next;
    private readonly MetaStore _meta = meta;
    private readonly LogServer.Ingest.Readers _readers = readers;
    private readonly ILogger<Guard> _log = log;

    public async Task Invoke(HttpContext c)
    {
        c.Response.Headers["X-Content-Type-Options"] = "nosniff";
        c.Response.Headers["X-Frame-Options"] = "DENY";
        c.Response.Headers["Referrer-Policy"] = "same-origin";
        c.Response.Headers["Content-Security-Policy"] = "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'";
        var path = c.Request.Path;
        var api = c.GetEndpoint()?.Metadata.GetMetadata<LogServer.Sentry.OwnKey>() is null && path.StartsWithSegments("/api") && !path.StartsWithSegments("/api/events") && !path.StartsWithSegments("/api/auth");
        var mcp = path.StartsWithSegments("/mcp") || path == "/" && HttpMethods.IsPost(c.Request.Method);
        // İzinli ağ kuralı kişileri ilgilendirir; anahtarla gelen istekler (log gönderen sunucular, betikler) her yerden gelebilir
        if (path.StartsWithSegments("/api/auth") && !_meta.NetworkAllowed(c.Connection.RemoteIpAddress)) { await Fail(c, 403, new { error = "network_not_allowed" }); return; }
        if (api || mcp)
        {
            var key = Key(c.Request);
            var actor = key is null ? null : _meta.KeyActor(key) ?? (c.GetEndpoint()?.Metadata.GetMetadata<ConfigKeyAllowed>() is null ? null : _meta.ConfigActor(key));
            // Uygulamanın jetonu yalnızca MCP'de geçer; MCP araçlarının içeriden çağırdığı uçlar da onun parçasıdır
            if (actor is null && key is not null && (mcp || c.Items.ContainsKey(Inside))) actor = await _meta.AppActor(key, c.RequestAborted);
            if (actor is null && !mcp && _meta.SessionUser(c.Request.Cookies[Cookie]) is { } u) actor = _meta.ActorOf(u);
            if (actor is null)
            {
                if (mcp) Apps.Challenge(c, _meta, key is not null);
                await Fail(c, 401, new { error = mcp ? "Send an API key with 'read' or 'control' scope as 'Authorization: Bearer <key>'. Create one in the UI under Connect." : "Sign in or send an API key." });
                return;
            }

            // Çerezle gelen yazma isteği aynı siteden olmalı
            if (actor.User is not null && !HttpMethods.IsGet(c.Request.Method) && c.Request.Headers["Sec-Fetch-Site"].ToString() is not ("" or "same-origin" or "none")) { c.Response.StatusCode = 403; return; }
            if ((actor.User ?? actor.Owner) is { MustChange: true } && !path.StartsWithSegments("/api/me")) { await Fail(c, 403, new { error = "must_change" }); return; }
            if ((actor.User ?? actor.Owner) is { } person)
            {
                if (!_meta.NetworkAllowed(c.Connection.RemoteIpAddress)) { await Fail(c, 403, new { error = "network_not_allowed" }); return; }
                if (_meta.MissesSecondStep(person) && !path.StartsWithSegments("/api/me")) { await Fail(c, 403, new { error = "second_step_missing" }); return; }
            }

            if (actor.Key && c.GetEndpoint()?.Metadata.GetMetadata<PersonOnly>() is not null) { await Fail(c, 403, new { error = "person_only" }); return; }
            var needs = c.GetEndpoint()?.Metadata.GetOrderedMetadata<Need>() ?? [];
            var missing = needs.FirstOrDefault(n => n.Permission is { } p && !actor.Can(p));
            if (needs.Count == 0 || missing is not null) { await Fail(c, 403, new { error = "forbidden", permission = missing?.Permission }); return; }
            c.Items["actor"] = actor;
            var project = c.Request.Headers["X-Project"].ToString() is { Length: > 0 } h ? h : c.Request.Query["project"].ToString();
            var reads = actor.Scope(Perm.Logs);
            // Virgülle birden çok proje: yalnızca okumayı daraltır, yazma işlerinde tek proje gerekir
            var several = project.Contains(',');
            // Proje yazılmayan silme ya da kayıt "hepsi" demektir; birkaç proje isteyen sessizce hepsine uygulanmasın
            if (several && !HttpMethods.IsGet(c.Request.Method) && !c.Request.Path.StartsWithSegments("/api/v1")) { await Fail(c, 400, new { error = "one_project" }); return; }
            if (several) reads = reads.Within([.. project.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(Project.Stored)]);
            else if (project.Length > 0) { c.Items["project"] = project = Project.Stored(project); reads = reads.Within(project); }
            c.Items["scope"] = reads;
            _readers.Seen();
        }

        try { await _next(c); }
        catch (QuerySyntaxException e) { await Fail(c, 400, new { error = e.Message, position = e.Position }); }
        catch (ArgumentException e) { await Fail(c, 400, new { error = e.Message }); }
        catch (KeyNotFoundException) { await Fail(c, 404, new { error = "not_found" }); }
        catch (ClickHouseException e) when (e.TimedOut || e.OutOfMemory) { await Fail(c, 422, new { error = "too_heavy" }); }
        catch (ClickHouseException e) { _log.LogError("Query failed: {Error}", e.Message.Split('\n')[0]); await Fail(c, 500, new { error = "query_failed" }); }
        catch (HttpRequestException e) { _log.LogWarning("Database is not reachable: {Error}", e.Message); await Fail(c, 503, new { error = "database_unavailable" }); }
        catch (OperationCanceledException) when (c.RequestAborted.IsCancellationRequested) { }
        catch (Exception e) when (e is OperationCanceledException or IOException && !c.Response.HasStarted) { _log.LogWarning("Database did not answer: {Error}", e.Message); await Fail(c, 503, new { error = "database_unavailable" }); }
    }

    private static async Task Fail(HttpContext c, int code, object body)
    {
        if (c.Response.HasStarted) return;
        c.Response.StatusCode = code;
        await c.Response.WriteAsJsonAsync(body);
    }

    public static string? Key(HttpRequest r)
    {
        var a = r.Headers.Authorization.ToString();
        if (a.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return a[7..].Trim();
        // Elasticsearch istemcileri "ApiKey base64(ad:anahtar)", Loki ve Filebeat "Basic base64(ad:anahtar)" gönderir
        foreach (var kind in (ReadOnlySpan<string>)["ApiKey ", "Basic "])
        {
            if (!a.StartsWith(kind, StringComparison.OrdinalIgnoreCase)) continue;
            var v = a[kind.Length..].Trim();
            var buf = new byte[v.Length];
            if (!Convert.TryFromBase64String(v, buf, out var n)) return v;
            var text = System.Text.Encoding.UTF8.GetString(buf, 0, n);
            return text.IndexOf(':') is >= 0 and var i ? text[(i + 1)..] : v;
        }

        foreach (var h in (ReadOnlySpan<string>)["X-Api-Key", "X-Seq-ApiKey"]) if (r.Headers[h].ToString() is { Length: > 0 } v) return v;
        return null;
    }
}
