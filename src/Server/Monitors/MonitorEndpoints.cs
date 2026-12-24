using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LogServer.Access;
using LogServer.Ingest;
using LogServer.Query;
using LogServer.Storage;
using Microsoft.AspNetCore.Mvc;
using static LogServer.Query.LogQueries;

namespace LogServer.Monitors;

/// <summary>İşler, yoklamalar, hedefler ve işlerin haber verdiği /ping adresi.</summary>
public static class MonitorEndpoints
{
    public sealed record HeartbeatRequest(string? Name, bool Enabled, string? Project, string? Service, string? Env, string[]? Channels, bool WriteLog, int Every, string? Cron, string? Zone, int Grace, int MaxRun, string[]? Tags = null);
    public sealed record UptimeRequest(string? Name, string? Kind, bool Enabled, string? Project, string? Service, string? Env, string[]? Channels, bool WriteLog, string? Url, string? Method, string? Expect, string? Contains, int Timeout, int Every, int CertDays, bool AnyCert, string[]? Tags = null,
        string? Headers = null, string? Body = null, string? User = null, string? Password = null, string? JsonPath = null, string? JsonValue = null, string? Record = null, string? Resolver = null, string? Id = null);
    public sealed record EnabledRequest(bool Enabled);
    public sealed record ImportRequest(JsonElement Backup, string? Project, string? Service, string[]? Channels, bool Apply);
    public sealed record SloRequest(string? Name, bool Enabled, string? Project, string? Service, string? Env, string[]? Channels, string? Source, int LimitMs, double Percent, int Days, bool Alert);
    public sealed record ScheduleRequest(string? Cron, string? Zone);

    public const int MaxHeartbeats = 500, MaxUptime = 500, MaxSlos = 50, MaxText = 1000, PingsPerMinute = 60;
    private static readonly ConcurrentDictionary<string, (long Minute, int Count)> Calls = new();

    public static void Map(WebApplication app)
    {
        app.MapMethods("/ping/{token}/{signal?}", ["GET", "HEAD", "POST"], Ping);

        var read = app.MapGroup("/api/monitors").Need(Perm.Logs);
        read.MapGet("", List);
        read.MapGet("/history", Bars);
        read.MapGet("/{id}", Detail);

        var jobs = app.MapGroup("/api/heartbeats").Need(Perm.Alerts);
        jobs.MapPost("", async (HttpContext c, Watches w, MetaStore m, Activity log, HeartbeatRequest r, CancellationToken ct) =>
        {
            await w.Fresh(0, ct);
            if (w.All.Count(x => x.Kind == "heartbeat") >= MaxHeartbeats) throw new ArgumentException("monitor_limit");
            var (token, hash) = NewToken();
            var x = Build(c, m, null, r) with { Hash = hash };
            await w.Save(x, ct);
            await log.Add(c, "monitor.create", x.Name, x.Kind);
            return Results.Json(new { x.Id, token }, statusCode: 201);
        });
        jobs.MapPut("/{id}", async (HttpContext c, Watches w, MetaStore m, Activity log, string id, HeartbeatRequest r, CancellationToken ct) => { var old = await Mine(c, w, id, true, ct); await Update(c, w, log, old, Build(c, m, old, r), ct); return Results.NoContent(); });
        jobs.MapDelete("/{id}", async (HttpContext c, Watches w, Activity log, string id, CancellationToken ct) => await Delete(c, w, log, await Mine(c, w, id, true, ct), ct));
        jobs.MapPut("/{id}/enabled", async (HttpContext c, Watches w, Activity log, string id, EnabledRequest r, CancellationToken ct) => await Turn(c, w, log, await Mine(c, w, id, true, ct), r.Enabled, ct));
        // Adres yalnızca bir kez gösterilir; kaybolursa yenisi alınır ve eskisi o anda geçersiz olur
        jobs.MapPost("/{id}/token", async (HttpContext c, Watches w, Activity log, string id, CancellationToken ct) =>
        {
            var old = await Mine(c, w, id, true, ct);
            var (token, hash) = NewToken();
            await w.Save(old with { Hash = hash }, ct);
            await log.Add(c, "monitor.token", old.Name);
            return Results.Json(new { token });
        });
        jobs.MapPost("/schedule", (ScheduleRequest r) =>
        {
            var (cron, zone) = (Cron.Parse(r.Cron), Cron.Zone(r.Zone));
            var next = new List<DateTime>();
            for (var at = cron.Next(DateTime.UtcNow, zone); at is { } t && next.Count < 3; at = cron.Next(t, zone)) next.Add(t);
            return Results.Json(new { next });
        });

        var up = app.MapGroup("/api/uptime").Need(Perm.Settings);
        up.MapPost("", async (HttpContext c, Watches w, MetaStore m, Activity log, UptimeRequest r, CancellationToken ct) =>
        {
            await w.Fresh(0, ct);
            if (w.All.Count(x => x.Target is not null) >= MaxUptime) throw new ArgumentException("monitor_limit");
            // Kopyada yazılmamış sırlar aslından gelir; başka sunucuya gidecekse yine istenir
            var x = Build(c, m, string.IsNullOrEmpty(r.Id) ? null : await Mine(c, w, r.Id, false, ct), r) with { Id = NewId(), Since = DateTime.UtcNow };
            await w.Save(x, ct);
            await log.Add(c, "monitor.create", x.Name, $"{x.Kind} {MonitorWorker.Shown(x.Target!.Url)}");
            return Results.Json(new { x.Id }, statusCode: 201);
        });
        up.MapPut("/{id}", async (HttpContext c, Watches w, MetaStore m, Activity log, string id, UptimeRequest r, CancellationToken ct) => { var old = await Mine(c, w, id, false, ct); await Update(c, w, log, old, Build(c, m, old, r), ct); return Results.NoContent(); });
        up.MapDelete("/{id}", async (HttpContext c, Watches w, Activity log, string id, CancellationToken ct) => await Delete(c, w, log, await Mine(c, w, id, false, ct), ct));
        up.MapPut("/{id}/enabled", async (HttpContext c, Watches w, Activity log, string id, EnabledRequest r, CancellationToken ct) => await Turn(c, w, log, await Mine(c, w, id, false, ct), r.Enabled, ct));
        up.MapPost("/import", Import).WithMetadata(new RequestSizeLimitAttribute(8 << 20));
        // Kaydetmeden dener. Kayıtlı bir yoklama düzenleniyorsa yazılmamış sırlar ondan gelir. Yanıtın içeriği dönmez, yalnızca sonucu
        var tests = new SemaphoreSlim(4, 4);
        up.MapPost("/test", async (HttpContext c, Watches w, MetaStore m, Protector p, Activity log, UptimeRequest r, CancellationToken ct) =>
        {
            var x = Build(c, m, string.IsNullOrEmpty(r.Id) ? null : await Mine(c, w, r.Id, false, ct), r with { Name = "-" });
            await tests.WaitAsync(ct);
            try
            {
                await log.Add(c, "monitor.test", MonitorWorker.Shown(x.Target!.Url), x.Kind);
                var o = await Checker.Run(x.Kind, x.Target, ct, Vault.Open(p, x.Target));
                return Results.Json(new { up = o.Up, o.Ms, o.Code, o.Error, o.Expires });
            }
            finally { tests.Release(); }
        });

        var slos = app.MapGroup("/api/slos").Need(Perm.Alerts);
        slos.MapPost("", async (HttpContext c, Watches w, MetaStore m, Activity log, SloRequest r, CancellationToken ct) =>
        {
            await w.Fresh(0, ct);
            if (w.Slos.Count >= MaxSlos) throw new ArgumentException("monitor_limit");
            var x = Build(c, m, null, r);
            await w.Save(x, ct);
            await log.Add(c, "slo.create", x.Name);
            return Results.Json(new { x.Id }, statusCode: 201);
        });
        slos.MapPut("/{id}", async (HttpContext c, Watches w, MetaStore m, Activity log, string id, SloRequest r, CancellationToken ct) => { var x = Build(c, m, await MySlo(c, w, id, ct), r); await w.Save(x, ct); await log.Add(c, "slo.update", x.Name); return Results.NoContent(); });
        slos.MapDelete("/{id}", async (HttpContext c, Watches w, Activity log, string id, CancellationToken ct) => { var x = await MySlo(c, w, id, ct); await w.Delete(Watches.SloKind, id, ct); await log.Add(c, "slo.delete", x.Name); return Results.NoContent(); });
        app.MapGet("/api/slos/{id}", async (HttpContext c, Watches w, SloMath math, string id, CancellationToken ct) =>
        {
            await w.Fresh(2, ct);
            var x = w.Slos.FirstOrDefault(v => v.Id == id && c.Actor().Scope(Perm.Logs).Allows(v.Project, v.Service)) ?? throw new KeyNotFoundException();
            var to = DateTime.UtcNow;
            var from = to.AddDays(-x.Days);
            var step = Step(to - from, 120);
            return Results.Json(new { from, to, step, rows = (await math.Series(x, from, to, step, ct)).Select(r => new { t = Time(r, "t"), good = Num(r, "g"), total = Num(r, "n") }) });
        }).Need(Perm.Logs);
    }

    // ---- işlerin haber verdiği adres

    private static async Task<IResult> Ping(HttpContext c, Watches w, CheckStore store, MetaStore meta, Pipeline pipeline, string token, string? signal, CancellationToken ct)
    {
        static IResult Say(int code, string text) => Results.Text(text + "\n", "text/plain", statusCode: code);
        c.Response.Headers.CacheControl = "no-store";
        var (status, exit) = signal?.ToLowerInvariant() switch
        {
            null or "" or "success" => ("ok", 0),
            "start" => ("start", 0),
            "fail" => ("fail", 0),
            var s => s.Length <= 3 && int.TryParse(s, System.Globalization.NumberStyles.None, null, out var n) && n <= 255 ? (n == 0 ? "ok" : "fail", n) : ("", 0),
        };
        if (status.Length == 0) return Say(400, "use /start, /success, /fail or an exit code from 0 to 255");
        if (!meta.Ready) return Say(503, "the server is starting, try again");
        try
        {
            var hash = Hash(token);
            await w.Fresh(5, ct);
            var x = w.ByHash(hash);
            // Az önce başka sunucuda oluşturulmuş olabilir; yanlış adresle gelenler veritabanını saniyede birden fazla sormaz
            if (x is null) { await w.Fresh(1, ct); x = w.ByHash(hash); }
            if (x is null) return Say(404, "unknown address");
            if (!x.Enabled) return Say(200, "paused");
            var minute = Environment.TickCount64 / 60_000;
            if (Calls.AddOrUpdate(x.Id, (minute, 1), (_, o) => o.Minute == minute ? (minute, o.Count + 1) : (minute, 1)).Count > PingsPerMinute) return Say(429, "too many calls");
            var text = pipeline.Masker.Text(await Body(c.Request, ct));
            await store.Add(x, DateTime.UtcNow, status, exit, text.Length > MaxText ? text[..MaxText] : text, ct);
            return Say(200, "ok");
        }
        catch (Exception e) when (e is ClickHouseException or HttpRequestException || e is TaskCanceledException && !ct.IsCancellationRequested) { return Say(503, "the database is not reachable, try again"); }
    }

    /// <summary>Gövdenin yalnızca başı okunur; iş bütün çıktısını gönderse de bellek büyümez.</summary>
    private static async Task<string> Body(HttpRequest r, CancellationToken ct)
    {
        if (!HttpMethods.IsPost(r.Method)) return "";
        var buf = new byte[MaxText * 4];
        var n = await r.Body.ReadAtLeastAsync(buf, buf.Length, throwOnEndOfStream: false, ct);
        return Clean(Encoding.UTF8.GetString(buf, 0, n));
    }

    internal static string Clean(string s)
    {
        var b = new StringBuilder(Math.Min(s.Length, MaxText));
        foreach (var ch in s.Trim()) { if (b.Length == MaxText) break; b.Append(ch is '\n' or '\t' || !char.IsControl(ch) ? ch : ' '); }
        return b.ToString().TrimEnd('\uFFFD', ' ', '\n');
    }

    private static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    private static (string Token, string Hash) NewToken() { var t = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(20)); return (t, Hash(t)); }

    // ---- liste ve ayrıntı

    private static bool Owns(HttpContext c, Watch w) => (w.Target is null ? Perm.Alerts : Perm.Settings) is var p && c.Actor().Can(p) && c.Actor().Scope(p).Allows(w.Project, w.Service);
    private static bool Owns(HttpContext c, Slo x) => c.Actor().Can(Perm.Alerts) && c.Actor().Scope(Perm.Alerts).Allows(x.Project, x.Service);

    private static async Task<IResult> List(HttpContext c, Watches w, CheckStore store, SloMath math, CancellationToken ct)
    {
        await w.Fresh(2, ct);
        var (reads, now) = (c.Reads(), DateTime.UtcNow);
        var all = w.All.Where(x => reads.Allows(x.Project, x.Service)).ToList();
        var goals = w.Slos.Where(x => reads.Allows(x.Project, x.Service)).ToList();
        var beats = await store.Last([.. all.Where(x => x.Schedule is not null).Select(x => x.Id)], ct);
        var days = await store.Day([.. all.Where(x => x.Target is not null).Select(x => x.Id)], ct);
        var shares = await math.Shares(goals, ct);
        return Results.Json(new
        {
            heartbeats = all.Where(x => x.Schedule is not null).OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).Select(x => Job(c, x, beats.GetValueOrDefault(x.Id), now)),
            uptime = all.Where(x => x.Target is not null).OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).Select(x => Site(c, x, days.GetValueOrDefault(x.Id))),
            slos = goals.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).Select(x =>
            {
                var s = shares[x.Data];
                var b = SloMath.Burn(x.Percent, x.Days, s);
                return new { x.Id, x.Name, x.Enabled, project = Project.Shown(x.Project), x.Service, x.Env, x.Channels, x.Source, x.LimitMs, x.Percent, x.Days, x.Alert, mine = Owns(c, x), good = s[4].Good, total = s[4].Total, left = b?.Left, hour = b?.Hour, sixHours = b?.SixHours, burning = b is null ? "" : b.Fast ? "fast" : b.Slow ? "slow" : "" };
            }),
        });
    }

    private static object Job(HttpContext c, Watch x, Beat b, DateTime now)
    {
        var s = Beats.Evaluate(x, b, now);
        return new { x.Id, x.Name, x.Kind, x.Enabled, project = Project.Shown(x.Project), x.Service, x.Env, x.Channels, tags = x.Tags ?? [], x.WriteLog, x.Schedule, mine = Owns(c, x), state = s.State, s.Due, since = s.At, b.Started, b.Ended, b.Ok, b.Code, b.Text };
    }

    private static object Site(HttpContext c, Watch x, CheckStore.Uptime? u) => new
    {
        x.Id, x.Name, x.Kind, x.Enabled, project = Project.Shown(x.Project), x.Service, x.Env, x.Channels, tags = x.Tags ?? [], x.WriteLog, mine = Owns(c, x), hasPassword = Owns(c, x) && x.Target!.User.Length > 0,
        // Adresin sorgu bölümünde anahtar olabilir; tamamını yalnızca değiştirebilen görür
        target = Owns(c, x) ? x.Target! with { Vault = "" } : x.Target! with { Vault = "", Url = MonitorWorker.Shown(x.Target.Url), Contains = "", Headers = "", Body = "", User = "", JsonPath = "", JsonValue = "", Resolver = "" },
        state = !x.Enabled ? "paused" : u is null ? "waiting" : u.Up ? "up" : "down", last = u?.Ts, u?.Ms, u?.Code, u?.Error, u?.Expires, u?.Checks, u?.Failed, u?.Avg, u?.Good,
    };

    /// <summary>Listedeki şeritler: görülebilen bütün yoklamaların geçmişi, dilim dilim.</summary>
    private static async Task<IResult> Bars(HttpContext c, Watches w, History history, string? range, CancellationToken ct)
    {
        await w.Fresh(2, ct);
        var (reads, now, x) = (c.Reads(), DateTime.UtcNow, History.Of(range));
        var all = w.All.Where(v => v.Target is not null).ToList();
        var past = await history.Get(x, [.. all.Select(v => v.Id)], [.. all.Where(v => reads.Allows(v.Project, v.Service)).Select(v => v.Id)], now, ct);
        return Results.Json(new
        {
            range = x.Name, from = x.From(now), x.Step, x.Count,
            checks = past.ToDictionary(p => p.Key, p => new
            {
                p.Value.Checks, p.Value.Failed, avg = Short(p.Value.Avg),
                n = p.Value.Slices.Select(v => v.Checks),
                bad = p.Value.Failed > 0 ? p.Value.Slices.Select(v => v.Failed) : null,
                ms = p.Value.Slices.Select(v => v.Checks > v.Failed ? Short(v.Sum / (v.Checks - v.Failed)) : null),
            }),
        });
    }
    private static double? Short(double? v) => v is { } x ? Math.Round(x, x < 10 ? 1 : 0) : null;

    private static async Task<IResult> Detail(HttpContext c, Watches w, CheckStore store, string id, string? from, string? to, CancellationToken ct)
    {
        await w.Fresh(2, ct);
        var x = w.All.FirstOrDefault(v => v.Id == id && c.Actor().Scope(Perm.Logs).Allows(v.Project, v.Service)) ?? throw new KeyNotFoundException();
        if (x.Schedule is not null) return Results.Json(new { runs = await store.Runs(id, 60, ct) });
        var (f, t) = TimeArg.Range(from, to, "24h");
        var step = Math.Max(x.Target!.Every, Step(t - f, 150));
        const int most = 100;
        var now = DateTime.UtcNow;
        var series = store.Series(id, f, t, step, ct);
        var stretches = store.Stretches(id, f, t, most, ct);
        var failures = store.Failures(id, f, t, 50, ct);
        var windows = store.Totals(id, [.. History.Windows.Select(v => v.From(now))], ct);
        await Task.WhenAll(series, stretches, failures, windows);
        var rows = await series;
        return Results.Json(new
        {
            from = f, to = t, step, checks = rows.Sum(r => Num(r, "n")), failed = rows.Sum(r => Num(r, "bad")),
            rows = rows.Select(r => new { t = Time(r, "t"), n = Num(r, "n"), bad = Num(r, "bad"), avg = Str(r, "avg").Length > 0 ? Num(r, "avg") : (double?)null, max = Num(r, "n") > Num(r, "bad") ? Num(r, "max") : (double?)null }),
            windows = History.Windows.Zip(await windows, (v, p) => new { range = v.Name, p.Checks, p.Failed, avg = p.Checks > p.Failed ? p.Sum / (p.Checks - p.Failed) : (double?)null, max = p.Checks > p.Failed ? p.Max : (double?)null }),
            outages = Outages.Of(await stretches, f, t < now ? t : now, x.Target.Every, (await stretches).Count == most, x.Enabled),
            failures = (await failures).Select(r => new { ts = Time(r, "ts"), code = (int)Num(r, "code"), error = Str(r, "detail"), ms = Num(r, "ms") }),
        });
    }

    // ---- kayıt

    private static async Task<Watch> Mine(HttpContext c, Watches w, string id, bool job, CancellationToken ct)
    {
        await w.Fresh(0, ct);
        return w.All.FirstOrDefault(x => x.Id == id && x.Schedule is not null == job && Owns(c, x)) ?? throw new KeyNotFoundException();
    }

    private static async Task<Slo> MySlo(HttpContext c, Watches w, string id, CancellationToken ct) { await w.Fresh(0, ct); return w.Slos.FirstOrDefault(x => x.Id == id && Owns(c, x)) ?? throw new KeyNotFoundException(); }

    private static async Task Update(HttpContext c, Watches w, Activity log, Watch old, Watch x, CancellationToken ct)
    {
        await w.Save(x, ct);
        await log.Add(c, "monitor.update", x.Name, x.Enabled == old.Enabled ? "" : x.Enabled ? "enabled" : "disabled");
    }

    private static async Task<IResult> Turn(HttpContext c, Watches w, Activity log, Watch old, bool on, CancellationToken ct)
    {
        if (old.Enabled != on) await Update(c, w, log, old, old with { Enabled = on, Since = DateTime.UtcNow }, ct);
        return Results.NoContent();
    }

    /// <summary>Uptime Kuma yedeği. Önce ne olacağı gösterilir, sonra aynı istek Apply ile gelir.</summary>
    private static async Task<IResult> Import(HttpContext c, Watches w, MetaStore m, Activity log, ImportRequest r, CancellationToken ct)
    {
        await w.Fresh(0, ct);
        var (checks, jobs) = (w.All.Count(x => x.Target is not null), w.All.Count(x => x.Schedule is not null));
        var have = w.All.Select(x => (x.Name, x.Kind, x.Target?.Url ?? "")).ToHashSet();
        var (made, rows) = (new List<Watch>(), new List<object>());
        foreach (var i in Kuma.Read(r.Backup, r.Project, r.Service, r.Channels))
        {
            Watch? x = null;
            var (notes, error, token) = (i.Notes, i.Job is null && i.Check is null ? i.Notes[0] : "", "");
            if (error.Length == 0)
                try
                {
                    if (i.Job is not null && !c.Actor().Can(Perm.Alerts)) throw new ArgumentException("permission");
                    x = i.Job is not null ? Build(c, m, null, i.Job) : Build(c, m, null, i.Check!);
                    if (have.Contains((x.Name, x.Kind, x.Target?.Url ?? ""))) throw new ArgumentException("exists");
                    if (i.Job is not null ? jobs >= MaxHeartbeats : checks >= MaxUptime) throw new ArgumentException("monitor_limit");
                    if (i.Job is not null) { jobs++; (token, var hash) = NewToken(); x = x with { Hash = hash }; } else checks++;
                    made.Add(x);
                }
                // Yer ve yetki yanlışı bütün kayıtlarda aynıdır, tek hata olarak döner
                catch (ArgumentException e) when (e.Message is not ("out_of_scope" or "project_unknown")) { (x, error) = (null, e.Message); }
            rows.Add(new { i.Name, i.Type, kind = x?.Kind ?? "", target = x?.Target is { } t ? MonitorWorker.Shown(t.Url) : "", x?.Enabled, error, notes = error.Length > 0 ? [] : notes, token = r.Apply ? token : "" });
        }

        if (r.Apply && made.Count > 0)
        {
            await w.Save(made, ct);
            await log.Add(c, "monitor.import", $"{made.Count}", "Uptime Kuma");
        }

        return Results.Json(new { added = made.Count, rows });
    }

    private static async Task<IResult> Delete(HttpContext c, Watches w, Activity log, Watch x, CancellationToken ct)
    {
        await w.Delete(Watches.Kind, x.Id, ct);
        await log.Add(c, "monitor.delete", x.Name);
        return Results.NoContent();
    }

    /// <summary>Üç türün ortak alanları: ad, yer, kanallar.</summary>
    private static (string Name, string Project, string Service, string Env, string[] Channels) Place(HttpContext c, MetaStore m, string perm, string? name, string? project, string? service, string? env, string[]? channels)
    {
        var p = c.ProjectFor(perm, project);
        if (m.Projects.All(x => x.Id != p)) throw new ArgumentException("project_unknown");
        var s = AccessEndpoints.Text(service, 200);
        c.Require(perm, p, s);
        return (AccessEndpoints.Required(AccessEndpoints.Text(name, 100), "name_required"), p, s, AccessEndpoints.Text(env, 200), Alerts.AlertEndpoints.Usable(m, channels, p));
    }

    private static string NewId() => Guid.NewGuid().ToString("N")[..12];

    private static Watch Build(HttpContext c, MetaStore m, Watch? old, HeartbeatRequest r)
    {
        var p = Place(c, m, Perm.Alerts, r.Name, r.Project, r.Service, r.Env, r.Channels);
        var s = ScheduleOf(r);
        return new(old?.Id ?? NewId(), p.Name, "heartbeat", r.Enabled, p.Project, p.Service, p.Env, p.Channels, old is not null && old.Schedule == s && (old.Enabled || !r.Enabled) ? old.Since : DateTime.UtcNow, r.WriteLog, s, null, old?.Hash ?? "", TagsOf(r.Tags));
    }

    internal static Schedule ScheduleOf(HeartbeatRequest r)
    {
        var text = AccessEndpoints.Text(r.Cron, 200);
        var zone = Cron.Zone(r.Zone);
        if (text.Length > 0)
        {
            // Haberler 400 gün saklanır; ondan seyrek çalışan işin son haberi bulunamaz
            if (Cron.Parse(text).Longest(DateTime.UtcNow, zone) > TimeSpan.FromDays(367)) throw new ArgumentException("cron_rare");
        }
        else if (r.Every is < 1 or > 60 * 24 * 31) throw new ArgumentException("every_invalid");
        if (r.Grace is < 0 or > 10080) throw new ArgumentException("grace_invalid");
        if (r.MaxRun is < 0 or > 10080) throw new ArgumentException("max_run_invalid");
        return new(text.Length > 0 ? 0 : r.Every, text, text.Length > 0 ? r.Zone?.Trim() ?? "" : "", r.Grace, r.MaxRun);
    }

    internal static Watch Build(HttpContext c, MetaStore m, Watch? old, UptimeRequest r)
    {
        var p = Place(c, m, Perm.Settings, r.Name, r.Project, r.Service, r.Env, r.Channels);
        var kind = old?.Kind ?? r.Kind ?? "";
        var t = Sealed(c.RequestServices.GetRequiredService<Protector>(), TargetOf(kind, r), old?.Target, r);
        return new(old?.Id ?? NewId(), p.Name, kind, r.Enabled, p.Project, p.Service, p.Env, p.Channels, old is not null && old.Target == t && old.Enabled == r.Enabled ? old.Since : DateTime.UtcNow, r.WriteLog, null, t, "", TagsOf(r.Tags));
    }

    internal static string[] TagsOf(string[]? v)
    {
        string[] l = [.. (v ?? []).Select(x => x?.Trim() ?? "").Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
        return l.Length <= 10 && l.All(x => x.Length <= 40 && !x.Contains(',') && !x.Any(char.IsControl)) ? l : throw new ArgumentException("tags_invalid");
    }

    private static readonly string[] Fixed = ["content-length", "transfer-encoding", "connection", "upgrade", "expect", "te", "trailer", "keep-alive", "proxy-connection"];

    /// <summary>
    /// Sırları şifreler. Değeri yazılmamış başlık ve hiç gönderilmemiş parola eskisinden kalır, ama yalnızca adres aynı sunucudaysa:
    /// yoksa değiştirme yetkisi olan biri, göremediği parolayı kendi sunucusuna yollatabilirdi.
    /// </summary>
    internal static Target Sealed(Protector p, Target t, Target? old, UptimeRequest r)
    {
        var web = t.Url.Contains("://", StringComparison.Ordinal);
        if (!web) return t;
        var was = old is not null && Checker.Same(new(old.Url), new(t.Url)) ? Vault.Open(p, old) ?? new() : null;
        var values = new Dictionary<string, string>();
        foreach (var line in (r.Headers ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var i = line.IndexOf(':');
            var (name, value) = i < 0 ? (line, "") : (line[..i].TrimEnd(), line[(i + 1)..].Trim());
            if (name.Length is 0 or > 100 || !name.All(ch => char.IsAsciiLetterOrDigit(ch) || "!#$%&'*+-.^_`|~".Contains(ch)) || Fixed.Contains(name.ToLowerInvariant()) || value.Length > 4000 || value.Any(ch => char.IsControl(ch) || ch > 255)) throw new ArgumentException("headers_invalid");
            if (values.Keys.FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } twice) values.Remove(twice);
            values[name] = value.Length > 0 ? value : was?.Headers?.GetValueOrDefault(name) ?? throw new ArgumentException("secret_again");
        }

        if (values.Count > 20) throw new ArgumentException("headers_invalid");
        var password = t.User.Length == 0 ? "" : r.Password ?? (was is not null && old!.User == t.User ? was.Password : throw new ArgumentException("secret_again"));
        if (password.Length > 1000) throw new ArgumentException("text_invalid");
        t = t with { Headers = string.Join('\n', values.Keys) };
        // Değişmeyen sır yeniden şifrelenmez: her şifreleme farklı metin verir ve tanım değişmiş sayılırdı
        if (was is not null && was.Password == password && old!.Headers == t.Headers && values.All(x => was.Headers?.GetValueOrDefault(x.Key) == x.Value)) return t with { Vault = old.Vault };
        return t with { Vault = new Vault(password, values).Close(p) };
    }

    internal static Target TargetOf(string kind, UptimeRequest r)
    {
        if (kind is not ("http" or "ws" or "tcp" or "ping" or "dns") && !Handshake.Ports.ContainsKey(kind)) throw new ArgumentException("check_kind_invalid");
        if (r.Every is < 30 or > 3600) throw new ArgumentException("check_every_invalid");
        if (r.Timeout is < 1 or > 30) throw new ArgumentException("check_timeout_invalid");
        if (kind == "ping")
        {
            var host = r.Url?.Trim() ?? "";
            return new(host.Length <= 255 && Uri.CheckHostName(host) is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6 ? host : throw new ArgumentException("target_invalid"), "", "", "", r.Timeout, r.Every, 0);
        }

        if (kind == "dns")
        {
            var record = r.Record?.Trim().ToUpperInvariant() is { Length: > 0 } v ? v : "A";
            if (!DnsQuery.Types.ContainsKey(record)) throw new ArgumentException("record_invalid");
            return new(DnsQuery.Name(r.Url, record), "", "", AccessEndpoints.Text(r.Contains, 500), r.Timeout, r.Every, 0, Record: record, Resolver: DnsQuery.Resolver(r.Resolver));
        }

        if (kind is not ("http" or "ws"))
        {
            var text = r.Url?.Trim() ?? "";
            // Kapı yazılmamışsa türün bilinen kapısı
            if (Handshake.Ports.TryGetValue(kind, out var known) && text.Length > 0 && (text.EndsWith(']') || !text.Contains(':'))) text += ":" + known;
            var (h, port) = Checker.HostPort(text);
            return new(h.Contains(':') ? $"[{h}]:{port}" : $"{h}:{port}", "", "", "", r.Timeout, r.Every, 0);
        }

        var url = kind == "ws" ? Checker.Url(r.Url, "ws", "wss") : Checker.Url(r.Url);
        var method = r.Method?.ToUpperInvariant() ?? "GET";
        if (method is not ("GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE" or "OPTIONS")) throw new ArgumentException("check_method_invalid");
        var expect = string.IsNullOrWhiteSpace(r.Expect) ? "200-299" : r.Expect.Trim();
        Checker.Codes(expect);
        var contains = AccessEndpoints.Text(r.Contains, 500);
        if (contains.Length > 0 && method == "HEAD") throw new ArgumentException("contains_head");
        if (r.CertDays is < 0 or > 365) throw new ArgumentException("cert_days_invalid");
        var user = AccessEndpoints.Text(r.User, 200);
        if (user.Contains(':')) throw new ArgumentException("text_invalid");
        if (kind == "ws") return new(url, "", "", "", r.Timeout, r.Every, r.CertDays, r.AnyCert, User: user);
        var (path, body) = (AccessEndpoints.Text(r.JsonPath, 200), r.Body ?? "");
        if (path.Length > 0) Checker.Steps(path);
        if (path.Length > 0 && method == "HEAD") throw new ArgumentException("contains_head");
        if (body.Length > 10_000) throw new ArgumentException("body_too_long");
        return new(url, method, expect, contains, r.Timeout, r.Every, r.CertDays, r.AnyCert, User: user, Body: method is "GET" or "HEAD" ? "" : body, JsonPath: path, JsonValue: path.Length > 0 ? AccessEndpoints.Text(r.JsonValue, 500) : "");
    }

    internal static Slo Build(HttpContext c, MetaStore m, Slo? old, SloRequest r)
    {
        var p = Place(c, m, Perm.Alerts, r.Name, r.Project, r.Service, r.Env, r.Channels);
        if (p.Service.Length == 0) throw new ArgumentException("slo_service");
        if (r.Source is not ("logs" or "traces")) throw new ArgumentException("slo_source");
        if (r.LimitMs is < 0 or > 3_600_000) throw new ArgumentException("slo_limit");
        if (!(r.Percent is >= 50 and <= 99.999)) throw new ArgumentException("slo_percent");
        if (r.Days is not (7 or 28 or 30)) throw new ArgumentException("slo_days");
        // Yalnızca ölçülen şey değişince baştan sayılır; hedef ya da dönem değişince eski sayımlar geçerlidir
        var same = old is not null && (old.Project, old.Service, old.Env, old.Source, old.LimitMs) == (p.Project, p.Service, p.Env, r.Source, r.LimitMs);
        return new(old?.Id ?? NewId(), p.Name, r.Enabled, p.Project, p.Service, p.Env, r.Source, r.LimitMs, Math.Round(r.Percent, 3), r.Days, r.Alert, p.Channels, same ? old!.Data : NewId(), old?.Created ?? DateTime.UtcNow);
    }
}
