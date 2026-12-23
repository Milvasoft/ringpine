using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LogServer.Ingest;
using LogServer.Storage;

namespace LogServer.Access;

/// <summary>Güvenlik kuralları, işlem kaydının dosya olarak alınması ve başka bir sisteme gönderilmesi.</summary>
public static class PolicyEndpoints
{
    /// <param name="ForwardUrl">null ya da boş: kayıtlı adres kalır. Gönderimi kapatmak için Forward false olur.</param>
    public sealed record PolicyRequest(string? SecondStep, string[]? Roles, int MinPassword, int SessionHours, string[]? Networks, bool Forward = false, string? ForwardUrl = null, string? ForwardSecret = null);

    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/settings/security").Need(Perm.Settings);
        g.MapGet("", async (HttpContext c, MetaStore m, Protector p, Settings s, CancellationToken ct) =>
        {
            var x = m.Security;
            var state = await ActivityForward.State(m, ct);
            return Results.Json(new
            {
                x.SecondStep, roles = x.Roles ?? [], x.MinPassword, x.SessionHours, networks = x.Networks ?? [], off = s.PolicyOff, ip = Activity.Ip(c),
                // Vekilin adresi istemcininki sanılırsa ağ kuralı ya herkesi alır ya kimseyi
                proxied = !s.TrustProxy && c.Request.Headers.ContainsKey("X-Forwarded-For"),
                without = m.Users.Count(u => u.Active && m.HasOwnPassword(u) && u.Totp.Length == 0 && u.Passkeys is not { Length: > 0 }),
                forward = x.ForwardUrl.Length > 0, forwardHost = Uri.TryCreate(p.Reveal(x.ForwardUrl), UriKind.Absolute, out var u) ? u.Host : "", hasForwardSecret = x.ForwardSecret.Length > 0, forwardSent = state?.Sent, forwardError = state?.Error ?? "",
            });
        });
        g.MapPut("", async (HttpContext c, MetaStore m, Protector p, Activity log, PolicyRequest r, CancellationToken ct) =>
        {
            var old = m.Security;
            var next = Build(m, p, old, r);
            if (!May(c.Actor(), p, old, next)) return Results.Json(new { error = "forbidden" }, statusCode: 403);
            // Kaydeden kişi kendini dışarıda bırakamaz
            if (!next.Allows(c.Connection.RemoteIpAddress)) throw new ArgumentException("network_lockout");
            if (c.Actor().User is { } me && me.Totp.Length == 0 && me.Passkeys is not { Length: > 0 } && m.HasOwnPassword(me) && (next.SecondStep == "everyone" || next.SecondStep == "roles" && next.Roles!.Any(me.Roles.Contains))) throw new ArgumentException("second_step_first");
            if (next.ForwardUrl.Length > 0 && old.ForwardUrl.Length == 0) await ActivityForward.Begin(m, ct);
            await m.Save("setting", "security", next, ct);
            await log.Add(c, "settings.security", "", string.Join(", ", new[] { "second step: " + (next.SecondStep.Length == 0 ? "optional" : next.SecondStep == "roles" ? string.Join("/", next.Roles!) : next.SecondStep), $"password {next.MinPassword}", $"session {next.SessionHours} h", "networks: " + (next.Networks!.Length == 0 ? "any" : string.Join(" ", next.Networks)), next.ForwardUrl.Length > 0 ? "forwarding on" : "forwarding off" }));
            return Results.NoContent();
        });
        g.MapPost("/forward-test", async (MetaStore m, Protector p, CancellationToken ct) =>
        {
            if (m.Security.ForwardUrl.Length == 0) throw new ArgumentException("forward_url");
            return Results.Json(new { error = await ActivityForward.Send(m.Security, p, [], ct) });
        });

        app.MapGet("/api/activity/export", Export).Need(Perm.Activity);
    }

    /// <summary>Girişi değiştiren kural kullanıcı yönetme yetkisi ister. İşlem kaydını bir adrese göndermek onu okumaktır, o da kendi yetkisini ister.</summary>
    internal static bool May(Actor a, Protector p, SecurityPolicy old, SecurityPolicy next)
    {
        static string Rules(SecurityPolicy x) => JsonSerializer.Serialize(new { x.SecondStep, Roles = x.Roles ?? [], x.MinPassword, x.SessionHours, Networks = x.Networks ?? [] });
        return (a.Can(Perm.Users) || Rules(old) == Rules(next)) && (a.Can(Perm.Activity) || next.ForwardUrl.Length == 0 || p.Reveal(old.ForwardUrl) == p.Reveal(next.ForwardUrl));
    }

    internal static SecurityPolicy Build(MetaStore m, Protector p, SecurityPolicy old, PolicyRequest r)
    {
        var step = r.SecondStep ?? "";
        if (step is not ("" or "everyone" or "roles")) throw new ArgumentException("second_step_kind");
        var roles = step == "roles" ? (r.Roles ?? []).Distinct().ToArray() : [];
        if (step == "roles" && roles.Length == 0) throw new ArgumentException("role_required");
        if (roles.Any(x => m.Roles.All(y => y.Id != x))) throw new ArgumentException("role_unknown");
        if (r.MinPassword is < SecurityPolicy.ShortestPassword or > 128) throw new ArgumentException("password_length");
        if (r.SessionHours is < 1 or > SecurityPolicy.LongestSession) throw new ArgumentException("session_hours");
        var given = (r.Networks ?? []).Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
        if (given.Length > 100) throw new ArgumentException("network_invalid");
        var nets = given.Select(x => SecurityPolicy.TryNetwork(x, out var n) ? n.ToString() : throw new ArgumentException("network_invalid")).Distinct().ToArray();
        if (!r.Forward) return new(step, roles, r.MinPassword, r.SessionHours, nets);
        var url = string.IsNullOrWhiteSpace(r.ForwardUrl) ? p.Reveal(old.ForwardUrl) : Outbound.Url(r.ForwardUrl, "forward");
        if (url.Length == 0) throw new ArgumentException("forward_url_invalid");
        var secret = r.ForwardSecret?.Trim() ?? "";
        if (secret.Length > 500) throw new ArgumentException("text_invalid");
        // Adres değişirse eski imza anahtarı yeni adrese gönderilmez
        if (secret.Length == 0 && old.ForwardSecret.Length > 0 && p.Reveal(old.ForwardUrl) != url) throw new ArgumentException("secret_again");
        return new(step, roles, r.MinPassword, r.SessionHours, nets, p.Protect(url), secret.Length > 0 ? p.Protect(secret) : old.ForwardSecret);
    }

    private static async Task Export(HttpContext c, ClickHouse ch, Activity log, string? format, string? from, string? to, string? actor, string? action, CancellationToken ct)
    {
        if (format is not ("csv" or "ndjson")) throw new ArgumentException("format must be csv or ndjson");
        var (f, t) = Query.TimeArg.Range(from, to, "30d");
        var a = new Dictionary<string, object> { ["from"] = f, ["to"] = t, ["a"] = actor ?? "", ["x"] = action ?? "" };
        // Hücre "=", "+", "-" ya da "@" ile başlarsa tablo programı onu formül diye çalıştırır
        static string Safe(string x) => $"if(match({x}, '^[=+\\\\-@\\\\t\\\\r]'), concat('''', {x}), {x}) AS `{x}`";
        var where = $"FROM {ch.Db}.activity WHERE ts >= {{from:DateTime64(3, 'UTC')}} AND ts < {{to:DateTime64(3, 'UTC')}} AND ({{a:String}} = '' OR actor = {{a:String}}) AND ({{x:String}} = '' OR startsWith(action, {{x:String}})) ORDER BY ts DESC LIMIT 1000000";
        var sql = format == "csv"
            ? $"SELECT formatDateTime(ts, '%Y-%m-%dT%H:%i:%S.%fZ', 'UTC') AS `time`, {string.Join(", ", new[] { "actor", "actor_name", "action", "target", "detail", "ip" }.Select(Safe))}, ok FROM (SELECT * {where}) SETTINGS prefer_column_name_to_alias = 1 FORMAT CSVWithNames"
            : $"SELECT ts, actor, actor_name, action, target, detail, ip, ok {where} FORMAT JSONEachRow";
        await log.Add(c, "activity.export", format, $"{f:yyyy-MM-dd HH:mm} – {t:yyyy-MM-dd HH:mm}");
        try
        {
            await ch.Stream(sql, a, c.Response.Body, 300, async () =>
            {
                c.Response.ContentType = format == "csv" ? "text/csv; charset=utf-8" : "application/x-ndjson";
                c.Response.Headers.ContentDisposition = string.Create(CultureInfo.InvariantCulture, $"attachment; filename=\"{Settings.Brand.ToLowerInvariant()}-activity-{DateTime.UtcNow:yyyyMMdd-HHmmss}.{format}\"");
                if (format == "csv") await c.Response.Body.WriteAsync("\uFEFF"u8.ToArray(), ct);
            }, ct);
        }
        catch (Exception e) when (c.Response.HasStarted && e is not OperationCanceledException) { c.Abort(); }
    }
}

/// <summary>
/// İşlem kaydını webhook'a gönderir. Nereye kadar gönderildiği meta tablosunda durur: sunucu kapansa da kayıt atlanmaz, en kötü durumda bir parti iki kez gider.
/// Birden fazla kopya varsa kirayı alan gönderir.
/// </summary>
public sealed class ActivityForward(ClickHouse ch, MetaStore meta, Bootstrap boot, Protector protector, ILogger<ActivityForward> log) : BackgroundService
{
    /// <param name="At">Son gönderilen satırın zamanı, veritabanının yazdığı biçimde.</param>
    public sealed record Cursor(string At, DateTime? Sent, string Error);
    private const string Key = "activity-forward";
    private readonly ClickHouse _ch = ch;
    private readonly MetaStore _meta = meta;
    private readonly Bootstrap _boot = boot;
    private readonly Protector _protector = protector;
    private readonly ILogger<ActivityForward> _log = log;

    public static async Task<Cursor?> State(MetaStore m, CancellationToken ct) => (await m.Get("cursor", Key, ct))?.Deserialize<Cursor>();
    /// <summary>Gönderim açıldığı andan başlar; geçmiş, dosya olarak alınabilir.</summary>
    public static Task Begin(MetaStore m, CancellationToken ct) => m.Put("cursor", Key, JsonSerializer.Serialize(new Cursor(DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture), null, "")), ct);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            await _boot.SchemaReady.WaitAsync(stop);
            for (var fails = 0; ;)
            {
                var more = false;
                try
                {
                    if (_boot.Works && _meta.Security.ForwardUrl.Length > 0 && await _meta.Lease(Key, TimeSpan.FromMinutes(2), stop)) (more, fails) = await Next(stop) is { } sent ? (sent, 0) : (false, fails + 1);
                }
                catch (Exception e) when (!stop.IsCancellationRequested && e is ClickHouseException or HttpRequestException or TaskCanceledException or JsonException or IOException) { fails++; _log.LogWarning("Activity was not forwarded, will retry: {Error}", e.Message.Split('\n')[0]); }
                await Task.Delay(more ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromSeconds(Math.Min(10 << Math.Min(fails, 6), 600)), stop);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Sıradaki parti. Dönüş: devamı var mı; gönderilemediyse null.</summary>
    private async Task<bool?> Next(CancellationToken ct)
    {
        if (await State(_meta, ct) is not { } at) { await Begin(_meta, ct); return false; }
        // Son birkaç saniye bekletilir: başka kopyanın yazdığı satır, zamanı daha eski olduğu halde sonradan görünebilir. Aynı andaki satırlar bölünmez.
        var rows = await _ch.Query($"SELECT toString(ts) AS at, ts, actor, actor_name, action, target, detail, ip, ok FROM {_ch.Db}.activity WHERE ts > toDateTime64({{at:String}}, 3, 'UTC') AND ts < now64(3) - INTERVAL 5 SECOND ORDER BY ts LIMIT 500 WITH TIES", new Dictionary<string, object> { ["at"] = at.At }, ct);
        if (rows.Count == 0) return false;
        var error = await Send(_meta.Security, _protector, rows, ct);
        if (error.Length > 0) { if (error != at.Error) { _log.LogWarning("Activity was not forwarded, will retry: {Error}", error); await _meta.Put("cursor", Key, JsonSerializer.Serialize(at with { Error = error }), ct); } return null; }
        await _meta.Put("cursor", Key, JsonSerializer.Serialize(new Cursor(rows[^1].GetProperty("at").GetString()!, DateTime.UtcNow, "")), ct);
        return rows.Count >= 500;
    }

    internal static async Task<string> Send(SecurityPolicy s, Protector p, List<JsonElement> rows, CancellationToken ct)
    {
        try
        {
            using var q = Request(p.Reveal(s.ForwardUrl), p.Reveal(s.ForwardSecret), rows, DateTimeOffset.UtcNow);
            using var r = await Outbound.Http.SendAsync(q, HttpCompletionOption.ResponseHeadersRead, ct);
            return r.IsSuccessStatusCode ? "" : "HTTP " + (int)r.StatusCode;
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or TaskCanceledException or UriFormatException) { return e is TaskCanceledException ? "timeout" : e.Message.Split('\n')[0]; }
    }

    /// <summary>İmza, webhook kanalındakiyle aynıdır: alıcı "zaman.gövde" metnini aynı anahtarla imzalayıp karşılaştırır.</summary>
    internal static HttpRequestMessage Request(string url, string secret, List<JsonElement> rows, DateTimeOffset now)
    {
        string S(JsonElement r, string k) => r.TryGetProperty(k, out var v) ? v.ToString() : "";
        var json = JsonSerializer.Serialize(new { type = rows.Count == 0 ? "test" : "activity", entries = rows.Select(r => new { ts = S(r, "ts"), actor = S(r, "actor"), actorName = S(r, "actor_name"), action = S(r, "action"), target = S(r, "target"), detail = S(r, "detail"), ip = S(r, "ip"), ok = S(r, "ok") == "1" }) }, Json.Relaxed);
        var q = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (secret.Length == 0) return q;
        var t = now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        q.Headers.Add($"X-{Settings.Brand}-Timestamp", t);
        q.Headers.Add($"X-{Settings.Brand}-Signature", "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(t + "." + json))));
        return q;
    }
}
