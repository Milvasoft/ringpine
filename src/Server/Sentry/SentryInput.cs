using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LogServer.Ingest;
using LogServer.Storage;

namespace LogServer.Sentry;

/// <summary>Kendi anahtarını kendisi denetleyen /api uçları: istemcinin yazdığı adres değiştirilemez.</summary>
public sealed class OwnKey;

/// <summary>
/// Sentry istemcileri için adres. Uygulamada yalnızca DSN değişir: https://ANAHTAR@sunucu/1. Sondaki sayı istemcinin istediği biçimdir, anlamı yoktur;
/// projeyi ve servisi anahtar belirler.
/// </summary>
public static class SentryInput
{
    public static void Map(WebApplication app)
    {
        foreach (var (path, store) in new[] { ("/api/{id:long}/envelope", false), ("/api/{id:long}/store", true) })
        {
            app.MapPost(path, c => Handle(c, store)).WithMetadata(new OwnKey());
            app.MapMethods(path, ["OPTIONS"], c => { Cors(c); c.Response.StatusCode = 204; return Task.CompletedTask; }).WithMetadata(new OwnKey());
        }
    }

    private static void Cors(HttpContext c)
    {
        IngestEndpoints.Cors(c);
        c.Response.Headers.AccessControlAllowHeaders = "authorization, content-type, content-encoding, x-sentry-auth, sentry-trace, baggage, x-requested-with";
        c.Response.Headers.AccessControlExposeHeaders = "retry-after";
    }

    /// <summary>Anahtar adreste ya da "Sentry sentry_key=..., sentry_version=7" başlığında gelir.</summary>
    internal static string? Key(HttpRequest r)
    {
        if (r.Query["sentry_key"].ToString() is { Length: > 0 } q) return q;
        foreach (var h in new[] { r.Headers["X-Sentry-Auth"].ToString(), r.Headers.Authorization.ToString() })
            if (h.StartsWith("Sentry", StringComparison.OrdinalIgnoreCase))
                foreach (var part in h[6..].Split(',')) if (part.Trim().Split('=', 2) is ["sentry_key", var v]) return v.Trim();
        return null;
    }

    private static async Task Handle(HttpContext c, bool store)
    {
        Cors(c);
        var r = new Envelope.Result();
        // Anahtar okunamadıysa boş gider: başka başlıklardaki kimlik burada geçerli değildir
        var own = new IngestEndpoints.Own(Key(c.Request) ?? "", "", 2, (b, room) => { r = store ? Envelope.Store(b, room) : Envelope.Parse(b, room); return r.Logs; }) { Later = () => r.Batch, Spans = () => r.Spans };
        own.First = (key, ct) => Place(c, r.Logs, key, ct);
        own.Then = (key, ct) => Save(c, r.Sessions, key, ct);
        var (status, error) = await IngestEndpoints.Process(c, own);
        c.Response.StatusCode = status;
        // İstemci bu süre boyunca göndermez, kendi kuyruğunda bekletir
        if (status is 429 or 503) c.Response.Headers.RetryAfter = c.Items["retry"] is int wait ? wait.ToString(CultureInfo.InvariantCulture) : "10";
        await c.Response.WriteAsJsonAsync(error is null ? new { id = r.EventId } : (object)new { detail = error });
    }

    /// <summary>
    /// Çökmenin yeri özgün koda göre yazılır: küçültülmüş adlar ve adresler her derlemede değişir, aynı hata her sürümde yeni bir hata gibi görünürdü.
    /// Yetişmezse olay olduğu gibi kaydedilir.
    /// </summary>
    private static async Task Place(HttpContext c, List<LogEvent> logs, IngestKey key, CancellationToken ct)
    {
        var crashes = logs.Where(e => e.Exception.Length > 0).Take(20).ToList();
        if (crashes.Count == 0) return;
        var stacks = c.RequestServices.GetRequiredService<Sources.Stacks>();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(3));
        try { foreach (var e in crashes) await stacks.Place(e, key.Project, key.Service.Length > 0 ? key.Service : e.Service, limit.Token); }
        catch (Exception e) when (!ct.IsCancellationRequested && e is OperationCanceledException or ClickHouseException or HttpRequestException or JsonException) { }
    }

    private static async Task Save(HttpContext c, List<AppSession> sessions, IngestKey key, CancellationToken ct)
    {
        if (sessions.Count == 0) return;
        var sp = c.RequestServices;
        var ch = sp.GetRequiredService<ClickHouse>();
        var meta = sp.GetRequiredService<MetaStore>();
        var now = DateTime.UtcNow;
        var oldest = now.AddDays(-meta.Retention.Longest);
        var sb = new StringBuilder();
        foreach (var s in sessions)
        {
            if (s.Started < oldest) continue; // günler sonra çevrimiçi olan cihazın eski açılışı bugünün oranını bozmasın
            static string Short(string v) => v.Length > 200 ? v[..200] : v;
            var started = s.Started > now ? now : s.Started;
            var service = Short(key.Service.Length > 0 ? key.Service : s.Service);
            // Kişi yalnızca sayılır; kimliği özet olarak saklanır
            var user = s.User.Length == 0 ? "" : Convert.ToHexStringLower(HMACSHA256.HashData(meta.MaskKeyBytes, Encoding.UTF8.GetBytes($"{key.Project}|{service}|{s.User}")).AsSpan(0, 8));
            sb.Append(JsonSerializer.Serialize(new { project = key.Project, service, env = Short(s.Env), version = Short(s.Version), sid = s.Sid, user, started = started.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture), seq = s.Seq, total = s.Total, errored = s.Errored, crashed = s.Crashed, abnormal = s.Abnormal, seconds = s.Seconds }, Json.Relaxed)).Append('\n');
        }

        if (sb.Length > 0) await ch.Execute($"INSERT INTO {ch.Db}.app_sessions (project, service, env, version, sid, user, started, seq, total, errored, crashed, abnormal, seconds) FORMAT JSONEachRow\n{sb}", ct, "&async_insert=1&wait_for_async_insert=1");
    }
}
