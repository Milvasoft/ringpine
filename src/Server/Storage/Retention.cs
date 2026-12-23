using System.Text.Json;
using LogServer.Access;
using LogServer.Ingest;
using LogServer.Query;

namespace LogServer.Storage;

/// <summary>Bir grup log için ayrı saklama süresi. Boş alan "hepsi" demektir; ilk uyan kural geçerlidir.</summary>
/// <param name="Project">null: bütün projeler; boş: hazır proje.</param>
/// <param name="Service">"odeme-*" gibi ön ek olabilir.</param>
public sealed record RetentionRule(string? Project, string Service, string Env, string[] Levels, int Days);

/// <param name="MaxGb">Yerel diskteki log tablolarının toplam sınırı; aşılınca en eski günler silinir. 0: sınır yok.</param>
/// <param name="DiskPercent">Veritabanı diski bu doluluğu geçince uyarı çıkar. 0: kapalı.</param>
/// <param name="ColdDays">Bu kadar günden eski loglar soğuk depoya taşınır; soğuk depo kurulu değilse etkisizdir. 0: kapalı.</param>
public sealed record Retention(int Days, int MetricDays, int TraceDays, double MaxGb, int DiskPercent, RetentionRule[] Rules, int ColdDays = 7)
{
    public static Retention Default(Settings s) => new(s.RetentionDays, s.RetentionDays, Math.Min(s.RetentionDays, 14), 0, 85, []);
    /// <summary>Tablonun kendi süresi en uzun kurala göredir; kısalar ayrıca silinir.</summary>
    public int Longest => Rules.Select(r => r.Days).Append(Days).Max();
    public int Shortest => Rules.Select(r => r.Days).Append(Days).Min();

    public string? Problem()
    {
        if (new[] { Days, MetricDays, TraceDays }.Concat(Rules.Select(r => r.Days)).Any(d => d is < 1 or > 3650)) return "days_invalid";
        if (MaxGb is not (>= 0 and <= 10_000_000) || DiskPercent is < 0 or > 99 || ColdDays is < 0 or > 3650) return "limit_invalid";
        if (Rules.Length > 50 || Rules.Any(r => r.Levels.Any(l => !LogLevels.Contains(l)))) return "rule_invalid";
        return null;
    }
    private static readonly string[] LogLevels = ["trace", "debug", "info", "warn", "error", "fatal"];

    /// <summary>Satırın kaç gün saklanacağını hesaplayan SQL ifadesi.</summary>
    public string DaysSql(Dictionary<string, object> args)
    {
        if (Rules.Length == 0) return Days.ToString();
        string P(object v, string type) { var n = "rt" + args.Count; args[n] = v; return $"{{{n}:{type}}}"; }
        return "multiIf(" + string.Concat(Rules.Select(r =>
        {
            var c = new List<string>();
            if (r.Project is not null) c.Add($"project = {P(r.Project, "String")}");
            if (r.Service.Length > 0) c.Add(r.Service.EndsWith('*') ? $"startsWith(service, {P(r.Service[..^1], "String")})" : $"service = {P(r.Service, "String")}");
            if (r.Env.Length > 0) c.Add($"env = {P(r.Env, "String")}");
            if (r.Levels.Length > 0) c.Add($"level IN {P(r.Levels, "Array(String)")}");
            return (c.Count == 0 ? "1" : string.Join(" AND ", c)) + $", {r.Days}, ";
        })) + Days + ")";
    }
}

/// <summary>Kullanıcının istediği kalıcı silme. Sırası gelince arka planda yürür; sunucu kapanırsa kaldığı yerden sürer.</summary>
/// <param name="Status">waiting, running, done ya da failed</param>
public sealed record Purge(string Id, string Query, string? Project, DateTime From, DateTime To, long Count, string By, DateTime Created, string Status = "waiting", string Error = "", DateTime? Finished = null);

/// <summary>
/// Saklama kurallarını uygular, boyut sınırını korur ve istenen silmeleri yapar. Sunucu birden fazlaysa kirayı alan çalışır.
/// </summary>
public sealed class Janitor(ClickHouse ch, MetaStore meta, Bootstrap boot, Settings settings, ILogger<Janitor> log) : BackgroundService
{
    private readonly ClickHouse _ch = ch;
    private readonly MetaStore _meta = meta;
    private readonly Bootstrap _boot = boot;
    private readonly Settings _s = settings;
    private readonly ILogger<Janitor> _log = log;
    private Retention? _applied;
    private DateTime _next;

    /// <summary>Günlük bölümlere ayrılmış, boyut sınırına giren tablolar.</summary>
    public static readonly string[] Daily = ["logs", "metrics", "spans"];

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            await _boot.SchemaReady.WaitAsync(stop);
            while (true)
            {
                try
                {
                    if (_boot.Works && await _meta.Lease("janitor", TimeSpan.FromMinutes(5), stop))
                    {
                        await Purges(stop);
                        var r = _meta.Retention;
                        if (DateTime.UtcNow >= _next || _applied is null || JsonSerializer.Serialize(_applied) != JsonSerializer.Serialize(r))
                        {
                            await Schema.ApplyRetention(_ch, _s, r, stop);
                            await Expire(r, stop);
                            await Shrink(r, stop);
                            // Bir oturumun son kaydı en çok 14 gün geçerlidir; daha eskiler silinirken kapatılmış bir oturum geri gelemez
                            if ((await _ch.Query($"SELECT 1 FROM {_ch.Db}.meta WHERE kind = 'session' AND updated < now() - INTERVAL {MetaStore.SessionDays + 1} DAY LIMIT 1", null, stop)).Count > 0) await Mutate("meta", $"DELETE WHERE kind = 'session' AND updated < now() - INTERVAL {MetaStore.SessionDays + 1} DAY", [], stop);
                            _applied = r;
                            _next = DateTime.UtcNow.AddMinutes(30);
                        }
                    }
                }
                catch (Exception e) when (!stop.IsCancellationRequested && e is ClickHouseException or HttpRequestException or TaskCanceledException or JsonException) { _log.LogWarning("Retention did not finish, will retry: {Error}", e.Message.Split('\n')[0]); }
                await Task.Delay(TimeSpan.FromSeconds(_s.JanitorSeconds), stop);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Tablo süresinden kısa kuralları günlük bölümlerde uygular. Bölümün tamamı eskiyse bölüm atılır, yoksa yalnızca uyan satırlar silinir.</summary>
    private async Task Expire(Retention r, CancellationToken ct)
    {
        if (r.Rules.Length == 0 || r.Shortest == r.Longest || await Busy("logs", ct)) return;
        var today = DateTime.UtcNow.Date;
        foreach (var day in (await Partitions("logs", ct)).Select(p => p.Day).Distinct().Where(d => (today - d).Days > r.Shortest))
        {
            var a = new Dictionary<string, object> { ["day"] = Day(day), ["age"] = (today - day).Days };
            var old = $"{r.DaysSql(a)} < {{age:UInt32}}";
            var n = (await _ch.Query($"SELECT count() AS n, countIf({old}) AS x FROM {_ch.Db}.logs WHERE toDate(ts) = toDate({{day:String}})", a, ct, seconds: 60))[0];
            if (LogQueries.Num(n, "x") == 0) continue;
            _log.LogInformation("Retention: removing {Rows} of {All} lines of {Day}", LogQueries.Str(n, "x"), LogQueries.Str(n, "n"), Day(day));
            if (LogQueries.Str(n, "x") == LogQueries.Str(n, "n")) await _ch.OnShards($"ALTER TABLE {_ch.Db}.logs DROP PARTITION '{Day(day)}'", ct);
            else await Mutate("logs", $"DELETE IN PARTITION '{Day(day)}' WHERE {old}", a, ct);
        }
    }

    /// <summary>Yerel diskteki toplam boyut sınırı aşıyorsa en eski günler soğuk depoya taşınır, soğuk depo yoksa atılır. Bugün hiçbir zaman atılmaz.</summary>
    private async Task Shrink(Retention r, CancellationToken ct)
    {
        if (r.MaxGb == 0) return;
        var parts = new List<(string Table, DateTime Day, long Bytes)>();
        foreach (var t in Daily) parts.AddRange((await Partitions(t, ct)).Select(p => (t, p.Day, p.Bytes)));
        var total = parts.Sum(p => p.Bytes);
        var cold = await Schema.HasCold(_ch, ct);
        foreach (var day in parts.Where(p => p.Bytes > 0 && p.Day < DateTime.UtcNow.Date).GroupBy(p => p.Day).OrderBy(g => g.Key))
        {
            if (total <= r.MaxGb * (1L << 30)) return;
            _log.LogWarning("Size limit of {Max} GB is exceeded; {What} {Day}", r.MaxGb, cold ? "moving to cold storage:" : "dropping", Day(day.Key));
            foreach (var p in day)
            {
                // Taşıma her sunucunun kendi diskindedir, atma ise kopyalara kendiliğinden geçer
                if (cold) await Move(p.Table, Day(p.Day), ct); else await _ch.OnShards($"ALTER TABLE {_ch.Db}.{p.Table} DROP PARTITION '{Day(p.Day)}'", ct);
                total -= p.Bytes;
            }
        }
    }

    private async Task Move(string table, string day, CancellationToken ct)
    {
        foreach (var h in _ch.Hosts.Where(h => !_ch.Cluster || h.State > 0))
            if (!_ch.Cluster || (await _ch.Read(h, "SELECT 1 AS x FROM system.parts WHERE active AND database = {db:String} AND table = {t:String} AND partition = {d:String} AND disk_name IN (SELECT name FROM system.disks WHERE lower(type) = 'local') LIMIT 1", new Dictionary<string, object> { ["db"] = _ch.Db, ["t"] = table, ["d"] = day }, 20, ct)).Count > 0)
                await _ch.Run(h, $"ALTER TABLE {_ch.Db}.{table} MOVE PARTITION '{day}' TO VOLUME 'cold'", ct);
    }

    private async Task<List<(DateTime Day, long Bytes)>> Partitions(string table, CancellationToken ct) =>
        (await _ch.QueryShards("SELECT partition AS d, sumIf(bytes_on_disk, disk_name IN (SELECT name FROM system.disks WHERE lower(type) = 'local')) AS b FROM system.parts WHERE active AND database = {db:String} AND table = {t:String} GROUP BY d ORDER BY d", new Dictionary<string, object> { ["db"] = _ch.Db, ["t"] = table }, ct))
            .Select(x => (DateTime.Parse(LogQueries.Str(x, "d"), System.Globalization.CultureInfo.InvariantCulture), (long)LogQueries.Num(x, "b"))).GroupBy(x => x.Item1).Select(g => (g.Key, g.Sum(x => x.Item2))).OrderBy(x => x.Key).ToList();

    private static string Day(DateTime d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private async Task<bool> Busy(string table, CancellationToken ct) => (await _ch.QueryShards("SELECT latest_fail_reason AS e FROM system.mutations WHERE database = {db:String} AND table = {t:String} AND NOT is_done AND NOT is_killed", new Dictionary<string, object> { ["db"] = _ch.Db, ["t"] = table }, ct)).Count > 0;

    /// <summary>Tablodan satır siler ve bitmesini bekler.</summary>
    private async Task Mutate(string table, string command, Dictionary<string, object> args, CancellationToken ct)
    {
        await _ch.OnShards($"ALTER TABLE {_ch.Db}.{table} {command}", ct, "&mutations_sync=0&allow_nondeterministic_mutations=1", args);
        while (await Busy(table, ct))
        {
            var why = (await _ch.QueryShards("SELECT latest_fail_reason AS e FROM system.mutations WHERE database = {db:String} AND table = {t:String} AND NOT is_done AND latest_fail_reason != '' LIMIT 1", new Dictionary<string, object> { ["db"] = _ch.Db, ["t"] = table }, ct)).FirstOrDefault();
            if (why.ValueKind == JsonValueKind.Object) _log.LogWarning("Deleting from {Table} is being retried by the database: {Error}", table, LogQueries.Str(why, "e").Split('\n')[0]);
            await _meta.Lease("janitor", TimeSpan.FromMinutes(5), ct);
            await Task.Delay(500, ct);
        }
    }

    // ---- istenen silmeler

    /// <summary>Silmenin kapsadığı satırların koşulu.</summary>
    public static string Match(Purge p, Dictionary<string, object> args)
    {
        args["from"] = p.From; args["to"] = p.To;
        var scope = p.Project is null ? "1" : Scope.Of(p.Project).Sql(args);
        return $"ts >= {{from:DateTime64(9, 'UTC')}} AND ts < {{to:DateTime64(9, 'UTC')}} AND {scope} AND ({QueryLang.Compile(p.Query, args).Sql})";
    }

    private async Task Purges(CancellationToken ct)
    {
        foreach (var p in (await _meta.List("purge", ct)).Select(x => x.Value.Deserialize<Purge>()!).Where(p => p.Status is "waiting" or "running").OrderBy(p => p.Created))
        {
            await _meta.Put("purge", p.Id, JsonSerializer.Serialize(p with { Status = "running" }), ct);
            var result = p with { Status = "done" };
            try { await Run(p, ct); }
            catch (ClickHouseException e) { _log.LogError("Deleting logs failed: {Error}", e.Message.Split('\n')[0]); result = p with { Status = "failed", Error = e.Message.Split('\n')[0] }; }
            await _meta.Put("purge", p.Id, JsonSerializer.Serialize(result with { Finished = DateTime.UtcNow }), ct);
        }
    }

    /// <summary>
    /// Önce sayımlar düzeltilir, loglar en son silinir: yarıda kalırsa baştan yürütmek güvenlidir.
    /// Hiç satırı kalmayan kalıbın kaydı da silinir, çünkü kalıp metni silinmek istenen bilgiyi taşıyabilir.
    /// </summary>
    private async Task Run(Purge p, CancellationToken ct)
    {
        Dictionary<string, object> A(out string match) { var a = new Dictionary<string, object>(); match = Match(p, a); return a; }
        const string Keys = "project, env, service, pattern_id";
        var a = A(out var m);
        var range = (await _ch.Query($"SELECT count() AS n, min(ts) AS a, max(ts) AS b FROM {_ch.Db}.logs WHERE {m}", a, ct, seconds: 120))[0];
        if (LogQueries.Num(range, "n") == 0) return;
        a["m0"] = LogQueries.Time(range, "a").AddSeconds(-LogQueries.Time(range, "a").Second);
        a["m1"] = LogQueries.Time(range, "b");
        const string Minutes = "minute >= toStartOfMinute({m0:DateTime64(9, 'UTC')}) AND minute <= {m1:DateTime64(9, 'UTC')}";
        var touched = $"SELECT {Keys} FROM {_ch.Db}.logs WHERE {m}";
        await Mutate("pattern_minutes", $"DELETE WHERE {Minutes} AND ({Keys}) IN ({touched})", a, ct);
        await _ch.OnShards($"INSERT INTO {_ch.Db}.pattern_minutes ({Keys}, minute, level, version, count) SELECT {Keys}, toStartOfMinute(ts) AS minute, level, version, count() FROM {_ch.Db}.logs WHERE ts >= toStartOfMinute({{m0:DateTime64(9, 'UTC')}}) AND ts < toStartOfMinute({{m1:DateTime64(9, 'UTC')}}) + INTERVAL 1 MINUTE AND ({Keys}) IN ({touched}) AND NOT ({m}) GROUP BY {Keys}, minute, level, version", ct, "", a);
        await Mutate("patterns", $"DELETE WHERE ({Keys}) IN ({touched}) AND ({Keys}) NOT IN (SELECT {Keys} FROM {_ch.Db}.logs WHERE NOT ({m}))", a, ct);
        foreach (var t in new[] { "versions", "durations" })
            await Mutate(t, $"DELETE WHERE (project, env, service) IN (SELECT project, env, service FROM {_ch.Db}.logs WHERE {m}) AND (project, env, service) NOT IN (SELECT project, env, service FROM {_ch.Db}.logs WHERE NOT ({m}))", a, ct);
        await Mutate("logs", $"DELETE WHERE {m}", a, ct);
        _log.LogInformation("Deleted {Rows} log lines as asked by {By}", LogQueries.Str(range, "n"), p.By);
    }
}

/// <summary>Saklama ayarı, kalıcı silme ve depo durumu uçları.</summary>
public static class RetentionEndpoints
{
    public sealed record PurgeRequest(string? Query, string? From, string? To, string? Project, long? Expect);
    public sealed record RuleRequest(string? Project, string? Service, string? Env, string[]? Levels, int Days);
    public sealed record PolicyRequest(int Days, int MetricDays, int TraceDays, double MaxGb, int DiskPercent, int ColdDays, RuleRequest[]? Rules);

    internal static Retention Build(MetaStore m, PolicyRequest r)
    {
        var rules = (r.Rules ?? []).Select(x => new RetentionRule(string.IsNullOrEmpty(x.Project) ? null : m.Projects.FirstOrDefault(p => p.Id == Project.Stored(x.Project))?.Id ?? throw new ArgumentException("project_unknown"), AccessEndpoints.Text(x.Service, 200), AccessEndpoints.Text(x.Env, 100), [.. (x.Levels ?? []).Distinct()], x.Days)).ToArray();
        var next = new Retention(r.Days, r.MetricDays, r.TraceDays, r.MaxGb, r.DiskPercent, rules, r.ColdDays);
        return next.Problem() is { } e ? throw new ArgumentException(e) : next;
    }

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/settings/retention", async (MetaStore m, ClickHouse ch, CancellationToken ct) =>
        {
            var r = m.Retention;
            var a = new Dictionary<string, object> { ["db"] = ch.Db };
            // Gün başına ortalama boyut, süre seçerken "bu kadar yer ister" diyebilmek içindir
            var use = (await ch.QueryShards("SELECT table, partition AS day, sum(bytes_on_disk) AS bytes, sum(rows) AS n, partition < toString(today()) AS past FROM system.parts WHERE active AND database = {db:String} AND table IN ('logs', 'metrics', 'spans') GROUP BY table, day", a, ct))
                .GroupBy(x => LogQueries.Str(x, "table")).Select(g =>
                {
                    var past = g.Where(x => LogQueries.Num(x, "past") > 0).ToList();
                    var days = past.Select(x => LogQueries.Str(x, "day")).Distinct().Count();
                    return new { table = g.Key, bytes = g.Sum(x => LogQueries.Num(x, "bytes")), rows = g.Sum(x => LogQueries.Num(x, "n")), oldest = g.Min(x => LogQueries.Str(x, "day")), perDay = days > 0 ? past.Sum(x => LogQueries.Num(x, "bytes")) / days : g.Sum(x => LogQueries.Num(x, "bytes")) };
                });
            return Results.Json(new { r.Days, r.MetricDays, r.TraceDays, r.MaxGb, r.DiskPercent, r.ColdDays, rules = r.Rules.Select(x => new { project = x.Project is null ? null : Project.Shown(x.Project), x.Service, x.Env, x.Levels, x.Days }), fromSettings = m.RetentionSaved, use, disks = await Disks(ch, ct), cold = await Schema.HasCold(ch, ct) });
        }).Need(Perm.Settings);
        app.MapPut("/api/settings/retention", async (HttpContext c, MetaStore m, Activity log, PolicyRequest r, CancellationToken ct) =>
        {
            var next = Build(m, r);
            await m.Save("setting", "retention", next, ct);
            await log.Add(c, "settings.retention", $"{next.Days} days", $"{next.Rules.Length} rules, {next.MaxGb} GB");
            return Results.NoContent();
        }).Need(Perm.Settings);

        var purge = app.MapGroup("/api/logs/purge").Need(Perm.Delete);
        purge.MapGet("", async (MetaStore m, CancellationToken ct) => Results.Json((await m.List("purge", ct)).Select(x => x.Value.Deserialize<Purge>()!).OrderByDescending(p => p.Created).Take(20).Select(p => new { p.Id, p.Query, project = p.Project is null ? null : Project.Shown(p.Project), p.From, p.To, p.Count, p.By, p.Created, p.Status, p.Error, p.Finished })));
        purge.MapPost("/preview", async (ClickHouse ch, HttpContext c, PurgeRequest r, CancellationToken ct) => { var p = Read(c, r); return Results.Json(new { count = await Count(ch, p, ct), p.From, p.To }); });
        purge.MapPost("", async (HttpContext c, ClickHouse ch, MetaStore m, Activity log, PurgeRequest r, CancellationToken ct) =>
        {
            var p = Read(c, r);
            var n = await Count(ch, p, ct);
            // Gösterilen sayıdan belirgin fazlası silinecekse kullanıcı yeniden onaylar
            if (r.Expect is not { } seen || n > seen + Math.Max(100, seen / 100)) return Results.Json(new { error = "purge_changed", count = n }, statusCode: 409);
            if (n == 0) throw new ArgumentException("purge_empty");
            await m.Put("purge", p.Id, JsonSerializer.Serialize(p with { Count = n }), ct);
            await log.Add(c, "logs.delete", p.Query.Length > 0 ? p.Query : "*", $"{p.From:yyyy-MM-dd HH:mm} – {p.To:yyyy-MM-dd HH:mm}, {n} lines{(p.Project is null ? "" : ", " + Project.Shown(p.Project))}");
            return Results.Json(new { p.Id }, statusCode: 202);
        });
    }

    private static Purge Read(HttpContext c, PurgeRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.From)) throw new ArgumentException("range_required");
        var (f, t) = TimeArg.Range(r.From, r.To);
        var query = AccessEndpoints.Text(r.Query, 2000);
        QueryLang.Compile(query, []);
        var project = !string.IsNullOrEmpty(r.Project) ? Project.Stored(r.Project) : c.Items["project"] as string;
        return new(Guid.NewGuid().ToString("N")[..12], query, project, f, t, 0, c.Actor().Name, DateTime.UtcNow);
    }

    private static async Task<long> Count(ClickHouse ch, Purge p, CancellationToken ct) { var a = new Dictionary<string, object>(); var m = Janitor.Match(p, a); return (long)LogQueries.Num((await ch.Query($"SELECT count() AS n FROM {ch.Db}.logs WHERE {m}", a, ct, seconds: 60))[0], "n"); }

    public sealed record Disk(string Name, string Host, double Free, double Total);
    /// <summary>Veritabanı sunucularının yerel diskleri. Kümede sunucu adı da gelir.</summary>
    public static async Task<List<Disk>> Disks(ClickHouse ch, CancellationToken ct) =>
        [.. (await Task.WhenAll(ch.Hosts.Where(h => !ch.Cluster || h.State > 0).Select(async h => (await ch.Read(h, "SELECT name, free_space AS free, total_space AS total FROM system.disks WHERE lower(type) = 'local' ORDER BY name", null, 20, ct))
            .Select(d => new Disk(LogQueries.Str(d, "name"), ch.Cluster ? h.Name : "", LogQueries.Num(d, "free"), LogQueries.Num(d, "total")))))).SelectMany(d => d)];
}
