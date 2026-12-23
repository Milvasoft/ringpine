using System.Text.Json;
using LogServer.Access;
using LogServer.Ai;
using LogServer.Ingest;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Query;

/// <summary>Arayüzün ve betiklerin kullandığı JSON API.</summary>
public static class ApiEndpoints
{
    public sealed record DeployRequest(string? Service, string? Version, string? Env, string? Commit, string? PreviousVersion, string? PreviousCommit, DateTime? Time, string? Url, string? Message, string[]? Files);
    public sealed record ResolutionRequest(string PatternId, string Cause, string Fix, string? Commit);
    public sealed record KeyRequest(string Name, string Scope, int? Days = null);

    public static void Map(WebApplication app)
    {
        // Okuma uçları tek yetkiye bağlıdır; yazanlar kendi yetkisini ister
        var api = app.MapGroup("/api").Need(Perm.Logs);
        var free = app.MapGroup("/api");

        api.MapGet("/search", async (LogQueries q, string? query, string? from, string? to, int? limit, string? cursor, CancellationToken ct) =>
        {
            var (f, t) = TimeArg.Range(from, to);
            var r = await q.Search(query, f, t, limit ?? 100, cursor, ct);
            return Results.Json(new { rows = r.Rows, cursor = r.Cursor, partial = r.Partial, searchedFrom = r.SearchedFrom });
        });
        api.MapGet("/histogram", async (LogQueries q, string? query, string? from, string? to, int? buckets, CancellationToken ct) =>
        {
            var (f, t) = TimeArg.Range(from, to);
            return Results.Json(new { from = f, to = t, step = Step(t - f, buckets ?? 80), rows = await q.Histogram(query, f, t, buckets ?? 80, ct) });
        });
        api.MapGet("/group", async (LogQueries q, string field, string? query, string? from, string? to, int? limit, CancellationToken ct) =>
        {
            var (f, t) = TimeArg.Range(from, to);
            return Results.Json(await q.GroupBy(query, field, f, t, Math.Clamp(limit ?? 20, 1, 500), ct));
        });
        api.MapGet("/fields", async (LogQueries q, string? from, string? to, CancellationToken ct) => { var (f, t) = TimeArg.Range(from, to); return Results.Json(await q.AttributeKeys(f, t, ct)); });
        api.MapGet("/tail", Tail);
        api.MapGet("/logs/{id}", async (LogQueries q, ulong id, CancellationToken ct) => await q.Get(id, ct) is { } r ? Results.Json(r) : Results.NotFound());
        api.MapGet("/logs/{id}/context", async (LogQueries q, ulong id, int? each, CancellationToken ct) => await q.Get(id, ct) is { } r ? Results.Json(await q.Context(r, Math.Clamp(each ?? 25, 1, 200), ct)) : Results.NotFound());
        api.MapGet("/traces/{id}", async (LogQueries q, string id, CancellationToken ct) => Results.Json(await q.Trace(id, 1000, ct)));

        api.MapGet("/patterns", async (LogQueries q, string? from, string? to, string? service, string? env, string? level, string? sort, int? limit, CancellationToken ct) =>
        {
            var (f, t) = TimeArg.Range(from, to);
            var rows = await q.Patterns(f, t, f - (t - f), f, service, env, level, Math.Clamp(limit ?? 200, 1, 1000), sort ?? "score", ct);
            return Results.Json(await q.WithTrend(rows, f - (t - f), f, t, ct));
        });
        api.MapGet("/patterns/{id}", async (LogQueries q, MetaStore m, ulong id, string? service, string? from, string? to, CancellationToken ct) =>
        {
            var p = await q.Pattern(id, ct);
            if (p.Count == 0) return Results.NotFound();
            var (f, t) = TimeArg.Range(from, to, "24h");
            var samples = q.Samples(id, service, f, t, 20, ct);
            var histogram = q.Histogram($"pattern = {id}", f, t, 80, ct);
            var res = (await m.List("resolution", ct)).Select(r => r.Value).ToList();
            var match = IncidentPacketBuilder.Similar(p, res.Select(r => ("", r)).ToList()).Select(x => new { resolution = x.Item1, why = x.Item2 });
            return Results.Json(new { patterns = p, samples = await samples, histogram = await histogram, from = f, to = t, step = Step(t - f, 80), resolutions = match });
        });

        api.MapGet("/services", async (LogQueries q, string? from, string? to, CancellationToken ct) => { var (f, t) = TimeArg.Range(from, to); return Results.Json(await q.Services(f, t, ct)); });
        api.MapGet("/series", async (LogQueries q, string service, string? env, string? from, string? to, CancellationToken ct) =>
        {
            var (f, t) = TimeArg.Range(from, to);
            var r = await q.Series(service, env, f, t, ct);
            return Results.Json(new { from = f, to = t, step = r.Step, counts = r.Counts, durations = r.Durations });
        });
        api.MapGet("/metrics", async (LogQueries q, string? from, string? to, CancellationToken ct) => { var (f, t) = TimeArg.Range(from, to); return Results.Json(await q.MetricNames(f, t, ct)); });
        api.MapGet("/metrics/series", async (LogQueries q, string name, string service, string? from, string? to, CancellationToken ct) => { var (f, t) = TimeArg.Range(from, to); return Results.Json(new { from = f, to = t, step = Step(t - f, 90), rows = await q.Metric(name, service, f, t, ct) }); });

        api.MapGet("/deploys", async (LogQueries q, string? service, string? from, string? to, CancellationToken ct) => { var (f, t) = TimeArg.Range(from, to, "14d"); return Results.Json(await q.Deploys(f, t, service, ct)); });
        free.MapPost("/deploys", async (MetaStore m, DeployRequest r, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(r.Service) || string.IsNullOrWhiteSpace(r.Version)) throw new ArgumentException("service and version are required");
            var d = new Deploy(r.Service.Trim(), r.Env ?? "", r.Version.Trim(), r.Commit ?? "", r.PreviousVersion ?? "", r.PreviousCommit ?? "", (r.Time ?? DateTime.UtcNow).ToUniversalTime(), "api", r.Url ?? "", r.Message ?? "", (r.Files ?? []).Take(300).ToArray());
            await m.Put("deploy", $"{d.Service}|{d.Env}|{d.Version}", JsonSerializer.Serialize(d, Json.Relaxed), ct);
            return Results.Json(d, statusCode: 201);
        }).Need(Perm.Deploys);

        api.MapGet("/incident", async (IncidentPacketBuilder b, Pipeline p, string? from, string? to, string? service, string? env, string? version, int? maxTokens, CancellationToken ct) =>
        {
            var now = DateTime.UtcNow;
            var (text, data) = await b.Build(new(TimeArg.Parse(from, now), TimeArg.Parse(to, now), service, env, version, maxTokens), ct);
            return Results.Json(new { text = p.Masker.Output(text), data });
        });
        api.MapGet("/resolutions", async (MetaStore m, CancellationToken ct) => Results.Json((await m.List("resolution", ct)).Select(r => r.Value)));
        free.MapPost("/resolutions", async (HttpContext c, LogQueries q, MetaStore m, Pipeline p, Activity log, ResolutionRequest r, CancellationToken ct) => { var id = await Resolutions.Save(q, m, p.Masker, r.PatternId, r.Cause, r.Fix, r.Commit ?? "", c.Actor().Name, ct); await log.Add(c, "fix.create", r.PatternId); return Results.Json(new { id }, statusCode: 201); }).Need(Perm.Fixes);
        free.MapDelete("/resolutions/{id}", async (HttpContext c, MetaStore m, Activity log, string id, CancellationToken ct) => { await m.Put("resolution", id, "{}", ct, deleted: true); await log.Add(c, "fix.delete", id); return Results.NoContent(); }).Need(Perm.Fixes);

        free.MapGet("/keys", (MetaStore m) => Results.Json(m.Keys.Select(k => new { k.Id, k.Name, k.Scope, k.Hint, k.Created, k.By, k.Expires }))).Need(Perm.Keys);
        free.MapPost("/keys", async (HttpContext c, MetaStore m, Activity log, KeyRequest r, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 80 || r.Scope is not ("ingest" or "read")) throw new ArgumentException("name and scope (ingest or read) are required");
            if (r.Days is < 1 or > 3650) throw new ArgumentException("days must be between 1 and 3650");
            var (k, secret) = await m.CreateKey(r.Name.Trim(), r.Scope, c.Actor().Name, r.Days is { } d ? DateTime.UtcNow.AddDays(d) : null, ct);
            await log.Add(c, "key.create", k.Name, k.Scope);
            return Results.Json(new { k.Id, k.Name, k.Scope, k.Hint, k.Created, k.By, k.Expires, secret }, statusCode: 201);
        }).Need(Perm.Keys);
        free.MapDelete("/keys/{id}", async (HttpContext c, MetaStore m, Activity log, string id, CancellationToken ct) => { var k = m.Keys.FirstOrDefault(x => x.Id == id); if (k is null) return Results.NotFound(); await m.DeleteKey(id, ct); await log.Add(c, "key.delete", k.Name); return Results.NoContent(); }).Need(Perm.Keys);
        free.MapGet("/system", System_).Need(Perm.System);
    }

    private static async Task<IResult> System_(LogQueries q, IngestStats st, DiskQueue dq, Pipeline p, Bootstrap b, Settings s, CancellationToken ct)
    {
        List<JsonElement> storage = [];
        if (b.DatabaseUp) try { storage = await q.Storage(ct); } catch (Exception e) when (e is ClickHouseException or HttpRequestException) { }
        return Results.Json(new
        {
            version = typeof(Settings).Assembly.GetName().Version!.ToString(3), database = b.DatabaseUp, started = st.Started, role = s.Role, retentionDays = s.RetentionDays, maskPersonal = s.MaskPersonal,
            ingest = new { st.Accepted, st.AcceptedBytes, st.Shipped, st.RejectedBusy, st.RejectedBad, st.RejectedAuth, st.RejectedByDb, st.Truncated, st.ClockSkew, st.Repeated, st.ShipErrors, st.LastShipError, lastShipped = st.LastShipped == DateTime.MinValue ? (DateTime?)null : st.LastShipped, masked = p.Masked, patternOverflow = p.PatternOverflow },
            queue = new { rows = dq.Rows, bytes = dq.Bytes, max = s.QueueMaxBytes, full = dq.Full(0) }, storage,
        });
    }

    /// <summary>Canlı akış (SSE). Sunucu veritabanını yoklar, böylece giriş ve sorgu ayrı makinelerdeyken de çalışır. Saniyede en çok 200 satır gönderir, fazlasını sayar.</summary>
    private static async Task Tail(HttpContext c, LogQueries q, string? query)
    {
        var ct = c.RequestAborted;
        QueryLang.Compile(query, []);
        c.Response.ContentType = "text/event-stream";
        c.Response.Headers.CacheControl = "no-cache";
        c.Response.Headers["X-Accel-Buffering"] = "no";
        c.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
        // Numara giriş zamanını taşır; 10 saniyelik örtüşme, paralel yazımda geç inen satırı yakalar
        static ulong At(DateTimeOffset t) => (ulong)(t.ToUnixTimeMilliseconds() - 1_700_000_000_000) << 24;
        var sent = new HashSet<ulong>();
        var after = At(DateTimeOffset.UtcNow.AddSeconds(-2));
        while (!ct.IsCancellationRequested)
        {
            const int max = 200;
            var rows = await q.Tail(query, after, max * 5, ct);
            var fresh = rows.Where(r => sent.Add(ulong.Parse(Str(r, "id")))).ToList();
            var skipped = Math.Max(0, fresh.Count - max);
            if (fresh.Count > 0) await c.Response.WriteAsync($"data: {JsonSerializer.Serialize(new { rows = fresh.Take(max).Reverse(), skipped }, Json.Relaxed)}\n\n", ct);
            else await c.Response.WriteAsync(": ping\n\n", ct);
            await c.Response.Body.FlushAsync(ct);
            var next = At(DateTimeOffset.UtcNow.AddSeconds(-10));
            if (next > after) { after = next; sent.RemoveWhere(i => i <= next); }
            await Task.Delay(1000, ct);
        }
    }
}
