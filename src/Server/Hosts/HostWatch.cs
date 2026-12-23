using LogServer.Alerts;
using LogServer.Query;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Hosts;

/// <param name="What">down, disk, memory, cpu ya da container</param>
/// <param name="Hosts">Boş: bütün makineler, sonradan eklenenler dahil.</param>
public sealed record HostRule(string What, string[]? Hosts = null)
{
    private static readonly string[] Kinds = ["down", "disk", "memory", "cpu", "container"];
    public static HostRule Checked(HostRule? r, double threshold, int minutes)
    {
        if (r is null || !Kinds.Contains(r.What)) throw new ArgumentException("host_what");
        if (r.What is "disk" or "memory" or "cpu" && threshold is < 1 or > 99.9) throw new ArgumentException("host_percent");
        if (minutes is < 1 or > 60) throw new ArgumentException("host_minutes");
        var hosts = (r.Hosts ?? []).Select(h => h.Trim()).Where(h => h.Length > 0).Distinct().ToArray();
        return hosts.Length > 500 || hosts.Any(h => h.Length > 300) ? throw new ArgumentException("text_invalid") : new(r.What, hosts);
    }
}

/// <summary>
/// Makine uyarıları. Her makine (ve her kapsayıcı) için ayrı açılır, ayrı kapanır.
/// Açık uyarılar bildirim kayıtlarından okunur; sunucu yeniden başlasa da kirayı başkası alsa da aynı uyarı ikinci kez açılmaz.
/// </summary>
public sealed class HostWatch(ClickHouse ch, HostStore store, Settings settings)
{
    private readonly ClickHouse _ch = ch;
    private readonly HostStore _store = store;
    private readonly TimeSpan _pause = Pause(settings.AlertSeconds);
    private DateTime _since = DateTime.MaxValue, _last;
    /// <summary>Tek turda en çok bu kadar yeni uyarı; ağ koptuğunda yüzlerce ileti bir anda gitmez, kalanlar sonraki turlarda gider.</summary>
    private const int Most = 50;

    /// <summary>Bir makinenin ya da kapsayıcının o anki durumu. Bad null: karar verilemiyor, önceki durum sürer.</summary>
    /// <param name="Fresh">Yeni uyarı açılabilir mi? Çoktan kapanmış makine için sonradan eklenen kural uyarmaz.</param>
    internal sealed record Reading(string Project, string Host, string Item, bool? Bad, double Value = 0, string Detail = "", string Service = "", string Problem = "", bool Fresh = true);

    public async Task<List<(string Status, NoticeData Data)>> Check(Rule r, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        // Bu sunucu bir süre bakmadıysa (yeni başladı, kira başkasındaydı) makinelere haber yollayacak zaman tanınır
        if (now - _last > _pause) _since = now;
        _last = now;
        var set = r.Host!;
        var open = await Open(r.Id, ct);
        var readings = await Read(r, set, now, open.Keys.ToHashSet(), ct);
        return Decide(r, set, readings, open, settled: now - _since > Limit(r) + TimeSpan.FromSeconds(30));
    }

    /// <summary>İki bakış arası bundan uzunsa sunucu ara vermiştir. Seyrek bakacak şekilde ayarlanmış sunucuda her tur ara sayılıp "kapalı" uyarısı hiç açılmaz olmasın.</summary>
    internal static TimeSpan Pause(int alertSeconds) => TimeSpan.FromSeconds(Math.Max(120, alertSeconds * 3));
    private static TimeSpan Limit(Rule r) => TimeSpan.FromSeconds(Math.Max(HostStore.Silent.TotalSeconds, r.Minutes * 60));
    /// <summary>Makinenin adı iki projede birden olabilir; kayıtta ayrı ayrı izlenir.</summary>
    internal static string Problem(string what, string project, string item) => $"host_{what}|{project}|{item}";

    internal static List<(string Status, NoticeData Data)> Decide(Rule r, HostRule set, List<Reading> readings, Dictionary<(string Problem, string Host), NoticeData> open, bool settled)
    {
        var o = new List<(string, NoticeData)>();
        var seen = new HashSet<(string, string)>();
        foreach (var x in readings)
        {
            var key = (Problem(set.What, x.Project, x.Item), x.Host);
            seen.Add(key);
            if (x.Bad is not { } bad || bad == open.ContainsKey(key) || bad && (!x.Fresh || !settled && set.What == "down" || o.Count >= Most)) continue;
            o.Add((bad ? "firing" : "resolved", new(r.Name, "host", x.Service, Count: Math.Round(x.Value, 1), Threshold: r.Threshold, Minutes: r.Minutes, Problem: key.Item1, Host: x.Host, Detail: x.Detail, Project: x.Project, Metric: set.What, Agg: x.Problem)));
        }

        // Listeden kaldırılan makinenin, silinen kapsayıcının ya da artık seçili olmayanın uyarısı açık kalmaz; düzeldiği bilinmediği için "yeniden açık" da denmez
        foreach (var (key, d) in open) if (!seen.Contains(key)) o.Add(("resolved", d with { Rule = r.Name, Agg = "gone", From = null, To = null, Silenced = "", AckWithin = 0, Ai = "" }));
        return o;
    }

    private async Task<Dictionary<(string, string), NoticeData>> Open(string rule, CancellationToken ct) =>
        (await _ch.Query($"SELECT JSONExtractString(data, 'problem') AS p, JSONExtractString(data, 'host') AS h, argMax(status, ts) AS s, argMax(data, ts) AS d FROM {_ch.Db}.notices WHERE rule = {{r:String}} AND status != 'event' AND JSONExtractString(data, 'kind') = 'host' GROUP BY p, h HAVING s = 'firing'", new Dictionary<string, object> { ["r"] = rule }, ct))
            .ToDictionary(x => (Str(x, "p"), Str(x, "h")), x => Notices.Read(Str(x, "d")));

    private async Task<List<Reading>> Read(Rule r, HostRule set, DateTime now, HashSet<(string Problem, string Host)> open, CancellationToken ct)
    {
        bool Mine(string host) => set.Hosts is not { Length: > 0 } l || l.Contains(host);
        var hosts = (await _store.Hosts(r.Scope, ct)).Where(h => Mine(h.Name)).ToList();
        if (set.What == "down") return [.. hosts.Select(h => new Reading(h.Project, h.Name, "", now - h.Seen > Limit(r), Math.Floor((now - h.Seen).TotalMinutes), h.Seen.ToString("yyyy-MM-dd HH:mm 'UTC'", System.Globalization.CultureInfo.InvariantCulture), Fresh: now - h.Seen < TimeSpan.FromDays(1)))];
        if (set.What == "disk") return [.. hosts.Select(h => h is { Up: true, Disks: [var d, ..] } ? new Reading(h.Project, h.Name, "", Over(d.Used * 100, r.Threshold, open.Contains((Problem("disk", h.Project, ""), h.Name))), d.Used * 100, d.Item) : new Reading(h.Project, h.Name, "", null))];
        if (set.What is "memory" or "cpu")
        {
            var a = new Dictionary<string, object> { ["m"] = set.What == "cpu" ? HostSql.Cpu : HostSql.MemoryShare, ["from"] = now.AddMinutes(-r.Minutes) };
            var avg = (await _ch.Query($"SELECT project, host, sum(total) / sum(n) AS v, uniqExact(minute) AS c FROM {_ch.Db}.host_minutes WHERE minute >= toStartOfMinute({{from:DateTime64(3, 'UTC')}}) AND metric = {{m:String}} AND container = '' AND {r.Scope.Sql(a)} GROUP BY project, host", a, ct)).ToDictionary(x => (Str(x, "project"), Str(x, "host")), x => (V: Num(x, "v") * 100, C: Num(x, "c")));
            return [.. hosts.Select(h =>
            {
                // Yeni açılmış makinenin ilk dakikası sürenin tamamı sayılmaz
                double? v = h.Up && avg.TryGetValue((h.Project, h.Name), out var x) ? x.C >= r.Minutes ? x.V : null : h.Up && set.What == "memory" ? h.Memory * 100 : null;
                return new Reading(h.Project, h.Name, "", v is { } n ? Over(n, r.Threshold, open.Contains((Problem(set.What, h.Project, ""), h.Name))) : null, v ?? 0);
            })];
        }

        var up = hosts.ToDictionary(h => (h.Project, h.Name), h => h.Up);
        var recent = await Boxes(r, now, ct);
        return [.. (await _store.Containers(r.Scope, null, now.AddDays(-30), ct)).Where(c => up.ContainsKey((c.Project, c.Host)) && c.State != "gone").Select(c =>
        {
            var b = recent.GetValueOrDefault((c.Project, c.Host, c.Name));
            var again = b.Again > 0 || c.State == "restarting";
            // Makine kapalıyken kapsayıcısı hakkında bir şey bilinmez; o zaman "makine kapalı" uyarısı konuşur
            return new Reading(c.Project, c.Host, c.Name, !up[(c.Project, c.Host)] ? null : again || !c.Running && b.Points > 0 && b.Alive < 1, b.Again, c.Name, c.Service, again ? "restarting" : "stopped", again || b.Ran);
        })];
    }

    /// <summary>Sınırda gidip gelen değer her turda uyarı açıp kapatmasın: açık uyarı ancak iki puan altında kapanır.</summary>
    internal static bool Over(double v, double limit, bool open) => v > (open ? limit - 2 : limit);

    /// <summary>Kapsayıcının son dakikaları: hiç çalıştı mı, kendiliğinden kaç kez yeniden başladı, son bir günde en az beş dakika çalışmış mı (tek seferlik işler durunca uyarılmaz).</summary>
    private async Task<Dictionary<(string, string, string), (double Alive, double Points, double Again, bool Ran)>> Boxes(Rule r, DateTime now, CancellationToken ct)
    {
        var a = new Dictionary<string, object> { ["stop"] = now.AddMinutes(-r.Minutes), ["again"] = now.AddMinutes(-Math.Max(10, r.Minutes)) };
        var near = await _ch.Query($"""
            SELECT project, host, container, maxIf(v, metric = '{HostSql.BoxState}' AND minute >= {"{stop:DateTime64(3, 'UTC')}"}) AS alive, countIf(metric = '{HostSql.BoxState}' AND minute >= {"{stop:DateTime64(3, 'UTC')}"}) AS points,
                   arraySum(x -> greatest(x, 0), arrayDifference(arrayMap(x -> x.2, arraySort(groupArrayIf((minute, v), metric = '{HostSql.BoxRestarts}'))))) AS again
            FROM (
              SELECT project, host, container, metric, minute, if(metric = '{HostSql.BoxState}', max(peak), argMaxMerge(latest)) AS v FROM {_ch.Db}.host_minutes
              WHERE minute >= toStartOfMinute({"{again:DateTime64(3, 'UTC')}"}) AND metric IN ('{HostSql.BoxState}', '{HostSql.BoxRestarts}') AND {r.Scope.Sql(a)} GROUP BY project, host, container, metric, minute
            ) GROUP BY project, host, container
            """, a, ct);
        var b = new Dictionary<string, object>();
        var ran = (await _ch.Query($"SELECT project, host, container FROM {_ch.Db}.host_tens WHERE minute >= now() - INTERVAL 1 DAY AND metric = '{HostSql.BoxState}' AND {r.Scope.Sql(b)} GROUP BY project, host, container HAVING sum(total) / sum(n) * uniqExact(minute) * 10 >= 5", b, ct)).Select(x => (Str(x, "project"), Str(x, "host"), Str(x, "container"))).ToHashSet();
        return near.ToDictionary(x => (Str(x, "project"), Str(x, "host"), Str(x, "container")), x => (Num(x, "alive"), Num(x, "points"), Num(x, "again"), ran.Contains((Str(x, "project"), Str(x, "host"), Str(x, "container")))));
    }

    /// <summary>Kural formu: şu an sınırı aşan makineler ve en yüksek değer.</summary>
    public async Task<object> Preview(Rule r, CancellationToken ct)
    {
        var l = await Read(r, r.Host!, DateTime.UtcNow, [], ct);
        return new { total = l.Select(x => (x.Project, x.Host)).Distinct().Count(), bad = l.Where(x => x.Bad == true).Select(x => x.Item.Length > 0 ? $"{x.Host}: {x.Item}" : x.Host).Take(20), max = r.Host!.What is "disk" or "memory" or "cpu" && l.Any(x => x.Bad is not null) ? l.Where(x => x.Bad is not null).Max(x => x.Value) : (double?)null };
    }
}
