using System.Text.Json;
using LogServer.Access;
using LogServer.Query;
using LogServer.Storage;
using static LogServer.Hosts.HostSql;
using static LogServer.Query.LogQueries;

namespace LogServer.Hosts;

/// <param name="Used">0-1</param>
public sealed record Fill(string Item, double Used, double? UsedBytes = null, double? FreeBytes = null);

/// <summary>Bir makinenin son hali. Bilinmeyen ölçüm null'dır.</summary>
public sealed record HostRow(string Project, string Name, DateTime Seen, bool Up)
{
    public double? Cpu { get; set; }
    public double? Memory { get; set; }
    public double? MemoryBytes { get; set; }
    public double? MemoryLimit { get; set; }
    public double? Swap { get; set; }
    public double? Load { get; set; }
    public double? Cores { get; set; }
    public double? Receive { get; set; }
    public double? Transmit { get; set; }
    public double? Temperature { get; set; }
    public double? Uptime { get; set; }
    public Fill[] Disks { get; set; } = [];
    public int Containers { get; set; }
    public int Stopped { get; set; }
    public string Agent { get; set; } = "";
    public string Os { get; set; } = "";
    public string OsType { get; set; } = "";
    public string Arch { get; set; } = "";
}

/// <param name="State">running, exited gibi; "gone": artık bildirilmiyor.</param>
/// <param name="Cpu">1 = bir çekirdek</param>
public sealed record ContainerRow(string Project, string Host, string Name, string Service, string Image, string State, string Health, bool Running, DateTime Seen, double? Cpu, double? Memory, double? MemoryLimit, double? Receive, double? Transmit, double? Uptime, double? Restarts, string Id = "", string HostName = "");

/// <param name="Kind">disk, memory, cpu, container_restarted, container_stopped ya da container_memory</param>
/// <param name="At">Sınırın ilk aşıldığı dakika.</param>
public sealed record Oddity(string Kind, string Item, double Value, DateTime At);
public sealed record HostState(string Project, string Host, Oddity[] Items);

/// <summary>Makine ve kapsayıcı ölçümlerini okur. Yalnızca özet tablolara bakar; her sorgu soranın kapsamıyla sınırlıdır.</summary>
public sealed class HostStore(ClickHouse ch, MetaStore meta, Settings settings)
{
    private readonly ClickHouse _ch = ch;
    private readonly MetaStore _meta = meta;
    private readonly Settings _s = settings;
    /// <summary>Bu süre haber gelmeyen makine kapalı sayılır.</summary>
    public static readonly TimeSpan Silent = TimeSpan.FromSeconds(90);
    private const string Avg = "sum(total) / sum(n)";
    /// <summary>Özetteki son ölçümün gerçek anı. Hız, dakika başlarının değil bu anların farkına bölünür. Sütun eklenmeden önceki satırlarda boştur, orada dakikanın başı sayılır.</summary>
    internal const string Moment = "greatest(max(at), toDateTime64(minute, 3, 'UTC'))";

    internal sealed record Now(string Project, string Service, string Host, string Container, string Metric, string Item, string Part, DateTime Seen, double Value, string Info);
    private async Task<List<Now>> Latest(Scope scope, string where, Dictionary<string, object> a, CancellationToken ct) =>
        (await _ch.Query($"SELECT project, service, host, container, metric, item, part, max(seen) AS at, argMaxMerge(latest) AS v, if(metric IN ('{Uptime}', '{BoxState}', '{BoxMemory}'), argMaxMerge(info), '') AS i FROM {_ch.Db}.host_now WHERE {scope.Sql(a)} AND {where} GROUP BY project, service, host, container, metric, item, part LIMIT 500000", a, ct))
            .Select(r => new Now(Str(r, "project"), Str(r, "service"), Str(r, "host"), Str(r, "container"), Str(r, "metric"), Str(r, "item"), Str(r, "part"), Time(r, "at"), Num(r, "v"), Str(r, "i"))).ToList();

    /// <summary>Son birkaç dakikanın hızları ve işlemci ortalaması.</summary>
    private async Task<Dictionary<(string Project, string Host, string Container, string Metric, string Item, string Part), double>> Recent(Scope scope, string where, Dictionary<string, object> a, string[] metrics, CancellationToken ct)
    {
        var rows = await _ch.Query($"""
            SELECT project, host, container, metric, item, part, toUnixTimestamp64Milli({Moment}) / 1000 AS t, {Avg} AS v, argMaxMerge(latest) AS c FROM {_ch.Db}.host_minutes
            WHERE minute >= toStartOfMinute(now() - INTERVAL 5 MINUTE) AND metric IN ({List(metrics)}) AND {scope.Sql(a)} AND {where} GROUP BY project, host, container, metric, item, part, minute ORDER BY minute LIMIT 1000000
            """, a, ct);
        return rows.GroupBy(r => (Str(r, "project"), Str(r, "host"), Str(r, "container"), Str(r, "metric"), Str(r, "item"), Str(r, "part")))
            .Select(g => (g.Key, Value: Counters.Contains(g.Key.Item4) ? Rate([.. g.Select(r => (Num(r, "t"), Num(r, "c")))]) : g.TakeLast(2).Average(r => Num(r, "v")))).Where(x => x.Value is not null).ToDictionary(x => x.Key, x => x.Value!.Value);
    }

    /// <summary>Birikimli sayacın saniyedeki artışı. Değer düştüyse sayaç sıfırlanmıştır: yeni değer kadar artmış sayılır. Tek değerden hız çıkmaz.</summary>
    internal static double? Rate(IReadOnlyList<(double T, double V)> p)
    {
        if (p.Count < 2 || p[^1].T <= p[0].T) return null;
        var sum = 0.0;
        for (var i = 1; i < p.Count; i++) sum += p[i].V >= p[i - 1].V ? p[i].V - p[i - 1].V : p[i].V;
        return sum / (p[^1].T - p[0].T);
    }

    // ---- kaldırılan makineler: yeniden haber gelirse kendiliğinden döner
    private async Task<Dictionary<string, DateTime>> Gone(CancellationToken ct) => (await _meta.List("host_gone", ct)).ToDictionary(x => x.Key, x => x.Value.GetDateTime().ToUniversalTime());
    private static string Key(string project, string host) => project + "|" + host;
    public Task Forget(string project, string host, CancellationToken ct) => _meta.Put("host_gone", Key(project, host), JsonSerializer.Serialize(DateTime.UtcNow), ct);

    public async Task<List<HostRow>> Hosts(Scope scope, CancellationToken ct, string? only = null)
    {
        Dictionary<string, object> Args() => only is null ? [] : new() { ["h"] = only };
        var mine = only is null ? "1" : "host = {h:String}";
        var latest = Latest(scope, $"container = '' AND {mine}", Args(), ct);
        var recent = Recent(scope, $"container = '' AND {mine}", Args(), [Cpu, NetIo], ct);
        var boxes = Latest(scope, $"metric = '{BoxState}' AND {mine}", Args(), ct);
        var (gone, now) = (await Gone(ct), DateTime.UtcNow);
        return Fold(await latest, await recent, await boxes, now).Where(h => !gone.TryGetValue(Key(h.Project, h.Name), out var g) || h.Seen > g.AddSeconds(5)).ToList();
    }

    internal static List<HostRow> Fold(List<Now> latest, Dictionary<(string Project, string Host, string Container, string Metric, string Item, string Part), double> recent, List<Now> boxes, DateTime now)
    {
        var live = recent.ToLookup(r => (r.Key.Project, r.Key.Host));
        var inside = boxes.ToLookup(b => (b.Project, b.Host));
        return latest.GroupBy(x => (x.Project, x.Host)).Select(g =>
        {
            // Sökülen diskin ya da kartın son değeri tabloda durur; makineyle birlikte görülmeyen sayılmaz
            var seen = g.Max(x => x.Seen);
            // Aynı makineyi iki servis birden bildirirse (ajan ve Collector) aynı bayt iki kez sayılmaz, son gelen geçerlidir
            var l = g.Where(x => x.Seen > seen.AddMinutes(-3)).GroupBy(x => (x.Metric, x.Item, x.Part)).Select(x => x.MaxBy(y => y.Seen)!).ToList();
            double? One(string metric, string part = "") => l.Where(x => x.Metric == metric && x.Part == part).Select(x => (double?)x.Value).FirstOrDefault();
            var up = now - seen <= Silent;
            var (used, all) = Parts(l, Memory);
            var limit = One(HostSql.MemoryLimit) ?? (all > 0 ? all : null);
            var (swap, swapAll) = Parts(l, HostSql.Swap);
            var about = Info(l.Where(x => x.Metric == HostSql.Uptime).Select(x => x.Info).FirstOrDefault());
            double? Net(string part) => up && live[g.Key].Where(r => r.Key.Metric == NetIo && r.Key.Part == part && RealCard(r.Key.Item)).Select(r => r.Value).ToList() is { Count: > 0 } v ? v.Sum() : null;
            var mine = inside[g.Key].Where(b => b.Seen > seen.AddMinutes(-3)).ToList();
            return new HostRow(g.Key.Project, g.Key.Host, seen, up)
            {
                Cpu = live[g.Key].Where(r => r.Key.Metric == HostSql.Cpu).Select(r => (double?)r.Value).FirstOrDefault() ?? One(HostSql.Cpu),
                Memory = One(MemoryShare) ?? (limit > 0 && used > 0 ? used / limit : null), MemoryBytes = used > 0 ? used : null, MemoryLimit = limit, Swap = swapAll > 0 ? swap / swapAll : null,
                Load = One(HostSql.Load + "1m"), Cores = One(HostSql.Cores), Receive = Net("receive"), Transmit = Net("transmit"), Uptime = One(HostSql.Uptime),
                Temperature = l.Where(x => x.Metric == HostSql.Temperature).Select(x => (double?)x.Value).Max(), Disks = Disks(l), Containers = mine.Count, Stopped = mine.Count(b => b.Value < 1),
                Agent = about("ringpine.agent.version"), Os = about("os.description"), OsType = about("os.type"), Arch = about("host.arch"),
            };
        }).OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static (double Used, double All) Parts(IEnumerable<Now> l, string metric, string? item = null)
    {
        double used = 0, all = 0;
        foreach (var x in l) if (x.Metric == metric && (item is null || x.Item == item) && x.Part != "reserved") { all += x.Value; if (x.Part == "used") used += x.Value; }
        return (used, all);
    }

    private static Fill[] Disks(List<Now> l) => [.. l.Where(x => x.Metric is HostSql.Disk or DiskShare && x.Item.Length > 0 && RealDisk(x.Item)).Select(x => x.Item).Distinct().Select(m =>
    {
        var (used, all) = Parts(l, HostSql.Disk, m);
        var share = l.Where(x => x.Metric == DiskShare && x.Item == m).Select(x => (double?)x.Value).FirstOrDefault() ?? (all > 0 ? used / all : 0);
        return new Fill(m, share, all > 0 ? used : null, all > 0 ? all - used : null);
    }).OrderByDescending(d => d.Used)];

    private static Func<string, string> Info(string? json)
    {
        if (string.IsNullOrEmpty(json)) return _ => "";
        var d = JsonSerializer.Deserialize<Dictionary<string, string>>(json)!;
        return k => d.GetValueOrDefault(k) ?? "";
    }

    // ---- kapsayıcılar

    /// <param name="host">null: bütün makineler (uyarılar için).</param>
    public async Task<List<ContainerRow>> Containers(Scope scope, string? host, DateTime since, CancellationToken ct)
    {
        Dictionary<string, object> Args() => host is null ? [] : new() { ["h"] = host };
        var where = "container != ''" + (host is null ? "" : " AND host = {h:String}");
        // Makinenin kendi satırı da okunur: son kapsayıcısı silinen makinede onu eskiten başka kapsayıcı yoktur
        var alive = where.Replace("container != ''", $"(container != '' OR metric = '{HostSql.Uptime}')", StringComparison.Ordinal);
        var a = Args();
        a["since"] = since;
        var latest = Latest(scope, alive + " AND seen >= {since:DateTime64(3, 'UTC')}", a, ct);
        var recent = await Recent(scope, where, Args(), [BoxCpu, BoxNet], ct);
        return Boxes(await latest, recent);
    }

    internal static List<ContainerRow> Boxes(List<Now> all, Dictionary<(string Project, string Host, string Container, string Metric, string Item, string Part), double> recent)
    {
        var live = recent.ToLookup(r => (r.Key.Project, r.Key.Host, r.Key.Container));
        var hosts = all.GroupBy(x => (x.Project, x.Host)).ToDictionary(g => g.Key, g => g.Max(x => x.Seen));
        return all.Where(x => x.Container.Length > 0).GroupBy(x => (x.Project, x.Host, x.Container)).Select(g =>
        {
            var seen = g.Max(x => x.Seen);
            var l = g.Where(x => x.Seen > seen.AddMinutes(-3)).ToList();
            double? One(string metric) => l.Where(x => x.Metric == metric).OrderByDescending(x => x.Seen).Select(x => (double?)x.Value).FirstOrDefault();
            double? Net(string part) => live[g.Key].Where(r => r.Key.Metric == BoxNet && r.Key.Part == part).Select(r => r.Value).ToList() is { Count: > 0 } v ? v.Sum() : null;
            var about = Info(l.Where(x => x.Info.Length > 0).OrderByDescending(x => x.Metric == BoxState).Select(x => x.Info).FirstOrDefault());
            var gone = hosts[(g.Key.Project, g.Key.Host)] - seen > TimeSpan.FromMinutes(3);
            // docker_stats durum yollamaz, yalnızca çalışanları bildirir
            var running = !gone && (One(BoxState) ?? 1) >= 1;
            return new ContainerRow(g.Key.Project, g.Key.Host, g.Key.Container, l.MaxBy(x => x.Seen)!.Service, about("container.image.name"), gone ? "gone" : about("state") is { Length: > 0 } s ? s : running ? "running" : "stopped", about("health"), running, seen,
                live[g.Key].Where(r => r.Key.Metric == BoxCpu).Select(r => (double?)r.Value).FirstOrDefault(), One(BoxMemory), One(BoxLimit) is > 0 and var m ? m : null, Net("receive"), Net("transmit"), One(BoxUptime), One(BoxRestarts), about("container.id"), about("container.hostname"));
        }).OrderByDescending(c => c.Running).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ---- grafikler

    private static readonly int[] Steps = [60, 120, 300, 600, 1200, 1800, 3600, 7200, 14400, 21600, 43200, 86400];
    /// <summary>En çok 300 nokta çıkacak adım; dakikalık özetin saklandığı süreden eskiye bakılıyorsa on dakikalık özet okunur.</summary>
    internal static (int Step, string Table) Plan(DateTime from, DateTime to, DateTime now, int minuteDays)
    {
        var old = from < now.AddDays(-minuteDays);
        var step = Steps.FirstOrDefault(s => (to - from).TotalSeconds / s <= 300 && (!old || s >= 600), 86400);
        return (step, step >= 600 ? "host_tens" : "host_minutes");
    }

    public sealed record Curve(string Metric, string Item, string Part, List<double?[]> Points);

    /// <summary>Seçilen makinenin ya da kapsayıcının bütün ölçümleri. Nokta: zaman (ms), ortalama, en yüksek. Sayaçlar saniyedeki artıştır.</summary>
    public async Task<(int Step, List<Curve> Curves)> Series(Scope scope, string host, string container, DateTime from, DateTime to, CancellationToken ct)
    {
        var (step, table) = Plan(from, to, DateTime.UtcNow, _s.HostMinuteDays);
        var unit = table == "host_tens" ? 600 : 60;
        // Hız için aralıktan önceki son değer de gerekir
        var a = new Dictionary<string, object> { ["h"] = host, ["c"] = container, ["from"] = from, ["before"] = from.AddSeconds(-3 * unit), ["to"] = to, ["step"] = step };
        var rows = await _ch.Query($$"""
            SELECT intDiv(toUnixTimestamp(minute), {step:UInt32}) * {step:UInt32} AS t, metric, item, part, if(metric IN ({{List(Counters)}}), sum(dv) / nullIf(sum(dt), 0), sum(amount) / sum(cnt)) AS v, max(high) AS p
            FROM (
              SELECT minute, metric, item, part, cnt, amount, high, if(rn = 1, 0, if(cur >= prev, cur - prev, cur)) AS dv, if(rn = 1, 0, (toUnixTimestamp64Milli(moment) - toUnixTimestamp64Milli(was)) / 1000) AS dt
              FROM (
                SELECT minute, metric, item, part, cnt, amount, high, cur, row_number() OVER w AS rn, lagInFrame(cur) OVER w AS prev, moment, lagInFrame(moment) OVER w AS was
                FROM (
                  SELECT minute, metric, item, part, sum(n) AS cnt, sum(total) AS amount, max(peak) AS high, argMaxMerge(latest) AS cur, {{Moment}} AS moment FROM {{_ch.Db}}.{{table}}
                  WHERE minute >= {before:DateTime64(3, 'UTC')} AND minute < {to:DateTime64(3, 'UTC')} AND host = {h:String} AND container = {c:String} AND {{scope.Sql(a)}}
                  GROUP BY minute, metric, item, part
                )
                WINDOW w AS (PARTITION BY metric, item, part ORDER BY minute ROWS BETWEEN 1 PRECEDING AND CURRENT ROW)
              )
            )
            WHERE minute >= toDateTime(intDiv(toUnixTimestamp({from:DateTime64(3, 'UTC')}), {step:UInt32}) * {step:UInt32}, 'UTC')
            GROUP BY t, metric, item, part ORDER BY metric, item, part, t LIMIT 200000
            """, a, ct);
        return (step, [.. rows.GroupBy(r => (Str(r, "metric"), Str(r, "item"), Str(r, "part"))).Where(g => g.Key.Item1 is not (NetIo) || RealCard(g.Key.Item2)).Where(g => !g.Key.Item1.StartsWith("system.filesystem", StringComparison.Ordinal) || RealDisk(g.Key.Item2))
            .Select(g => new Curve(g.Key.Item1, g.Key.Item2, g.Key.Item3, [.. g.Select(r => new[] { Num(r, "t") * 1000, Maybe(r, "v"), Maybe(r, "p") })]))]);
    }

    private static double? Maybe(JsonElement r, string k) => Str(r, k) is { Length: > 0 } v && double.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) ? d : null;

    /// <summary>Loglarında bu makinenin ya da üstündeki kapsayıcıların adı geçen servisler.</summary>
    public async Task<List<(string Project, string Service, long Lines, long Errors)>> Services(Scope scope, string host, IEnumerable<ContainerRow> boxes, DateTime from, DateTime to, CancellationToken ct)
    {
        // Kapsayıcıdaki uygulama kendi logunda makine adı olarak kapsayıcının kimliğini yazar
        var names = boxes.SelectMany(b => new[] { b.Id, b.HostName }).Where(x => x.Length > 0).Append(host).Distinct().Take(1000).ToList();
        if (from < to.AddDays(-1)) from = to.AddDays(-1);
        var a = new Dictionary<string, object> { ["n"] = names, ["from"] = from, ["to"] = to };
        return (await _ch.Query($"SELECT project, service, count() AS n, countIf(level IN ('error', 'fatal')) AS e FROM {_ch.Db}.logs WHERE ts >= {{from:DateTime64(9, 'UTC')}} AND ts < {{to:DateTime64(9, 'UTC')}} AND host IN {{n:Array(String)}} AND {scope.Sql(a)} GROUP BY project, service ORDER BY e DESC, n DESC LIMIT 100", a, ct))
            .Select(r => (Str(r, "project"), Str(r, "service"), (long)Num(r, "n"), (long)Num(r, "e"))).ToList();
    }

    // ---- loglardan makineye

    public const double Nearly = 0.9;

    /// <summary>Loglardaki makine adlarından, o aralıkta olağan dışı durumda olanlar. Ad, makinenin kendisi ya da üstündeki kapsayıcının kimliği olabilir.</summary>
    public async Task<List<HostState>> Unusual(Scope scope, IReadOnlyCollection<string> names, DateTime from, DateTime to, CancellationToken ct)
    {
        var asked = names.Where(n => n.Length is > 0 and <= 300).Distinct().Take(50).ToList();
        if (asked.Count == 0) return [];
        var a = new Dictionary<string, object> { ["n"] = asked, ["s"] = asked.Select(n => n.Length > 12 ? n[..12] : n).ToList() };
        // Hiç makine izlenmiyorsa tablo boştur, sorgu hemen biter
        var found = await _ch.Query($"""
            SELECT DISTINCT project, host FROM (
              SELECT project, host, container, argMaxMerge(info) AS i FROM {_ch.Db}.host_now WHERE {scope.Sql(a)} AND (host IN {"{n:Array(String)}"} OR metric = '{BoxMemory}') GROUP BY project, host, container, metric, item, part
            ) WHERE host IN {"{n:Array(String)}"} OR (JSONExtractString(i, 'container.id') IN {"{s:Array(String)}"} AND JSONExtractString(i, 'container.id') != '') OR (JSONExtractString(i, 'container.hostname') IN {"{n:Array(String)}"} AND JSONExtractString(i, 'container.hostname') != '') LIMIT 50
            """, a, ct);
        if (found.Count == 0) return [];
        var table = from < DateTime.UtcNow.AddDays(-_s.HostMinuteDays) ? "host_tens" : "host_minutes";
        var b = new Dictionary<string, object> { ["n"] = found.Select(r => Str(r, "host")).Distinct().ToList(), ["from"] = from, ["to"] = to };
        var rows = await _ch.Query($$"""
            SELECT project, host, container, metric, item, part, minute AS t, {{Avg}} AS v, argMaxMerge(latest) AS c FROM {{_ch.Db}}.{{table}}
            WHERE minute >= toStartOfTenMinutes({from:DateTime64(3, 'UTC')} - INTERVAL {{(table == "host_tens" ? 10 : 0)}} MINUTE) AND minute <= {to:DateTime64(3, 'UTC')} AND host IN {n:Array(String)} AND {{scope.Sql(b)}}
              AND metric IN ({{List([HostSql.Cpu, Memory, HostSql.MemoryLimit, MemoryShare, HostSql.Disk, DiskShare, BoxRestarts, BoxState, BoxUptime, BoxMemory, BoxLimit])}})
            GROUP BY project, host, container, metric, item, part, minute ORDER BY minute LIMIT 300000
            """, b, ct);
        var known = found.Select(r => (Str(r, "project"), Str(r, "host"))).ToHashSet();
        return rows.Select(r => new Point(Str(r, "project"), Str(r, "host"), Str(r, "container"), Str(r, "metric"), Str(r, "item"), Str(r, "part"), Time(r, "t"), Num(r, "v"), Num(r, "c"))).GroupBy(p => (p.Project, p.Host)).Where(g => known.Contains(g.Key))
            .Select(g => new HostState(g.Key.Project, g.Key.Host, Judge([.. g]))).Where(s => s.Items.Length > 0).ToList();
    }

    internal sealed record Point(string Project, string Host, string Container, string Metric, string Item, string Part, DateTime T, double Value, double Last);

    /// <summary>Zaman sıralı noktalardan yalnızca olağan dışı olanları seçer; en önemlisi başta.</summary>
    internal static Oddity[] Judge(List<Point> all)
    {
        var o = new List<Oddity>();
        void Over(string kind, string item, IEnumerable<(DateTime T, double V)> line, int minutes = 1)
        {
            var high = line.Where(x => x.V >= Nearly).ToList();
            if (high.Count >= minutes) o.Add(new(kind, item, high.Max(x => x.V), high[0].T));
        }

        IEnumerable<(DateTime, double)> Share(IEnumerable<Point> p, string share, string usage, string? limit)
        {
            var l = p.ToList();
            var direct = l.Where(x => x.Metric == share).Select(x => (x.T, x.Value)).ToList();
            return direct.Count > 0 ? direct : l.Where(x => x.Metric == usage || x.Metric == limit).GroupBy(x => x.T).Select(g =>
            {
                var used = g.Where(x => x.Metric == usage && x.Part is "used" or "").Sum(x => x.Metric == usage ? x.Value : 0);
                var max = g.Where(x => x.Metric == limit).Sum(x => x.Value);
                if (max == 0 && limit != BoxLimit) max = g.Where(x => x.Metric == usage && x.Part != "reserved").Sum(x => x.Value);
                return (g.Key, max > 0 ? used / max : 0);
            });
        }

        var host = all.Where(p => p.Container.Length == 0).ToList();
        foreach (var d in host.Where(p => p.Metric is HostSql.Disk or DiskShare && RealDisk(p.Item)).GroupBy(p => p.Item)) Over("disk", d.Key, Share(d, DiskShare, HostSql.Disk, null));
        Over("memory", "", Share(host.Where(p => p.Metric is Memory or MemoryShare or HostSql.MemoryLimit), MemoryShare, Memory, HostSql.MemoryLimit));
        Over("cpu", "", host.Where(p => p.Metric == HostSql.Cpu).Select(p => (p.T, p.Value)), 2);
        foreach (var c in all.Where(p => p.Container.Length > 0).GroupBy(p => p.Container))
        {
            var more = Rises(c.Where(p => p.Metric == BoxRestarts));
            // Aynı adla yeniden kurulan kapsayıcıda sayaç sıfırdan başlar; çalışma süresinin düşmesi de yeniden başlamadır
            var again = more ?? Falls(c.Where(p => p.Metric == BoxUptime));
            if (again is { } t) o.Add(new("container_restarted", c.Key, 1, t));
            var state = c.Where(p => p.Metric == BoxState).ToList();
            if (state.Count > 1 && state[0].Value >= 1 && state[^1].Last < 1) o.Add(new("container_stopped", c.Key, 0, state.First(x => x.Last < 1).T));
            Over("container_memory", c.Key, Share(c.Where(p => p.Metric is BoxMemory or BoxLimit), "", BoxMemory, BoxLimit));
        }

        return [.. o.OrderBy(x => x.Kind switch { "disk" => 0, "container_stopped" => 1, "container_restarted" => 2, "memory" => 3, "container_memory" => 4, _ => 5 }).ThenByDescending(x => x.Value).Take(6)];

        static DateTime? Rises(IEnumerable<Point> p) { double? was = null; foreach (var x in p) { if (was is { } w && x.Last > w) return x.T; was = x.Last; } return null; }
        static DateTime? Falls(IEnumerable<Point> p) { double? was = null; foreach (var x in p) { if (was is { } w && x.Last < w) return x.T; was = x.Last; } return null; }
    }
}
