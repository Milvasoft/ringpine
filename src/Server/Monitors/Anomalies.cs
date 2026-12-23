using System.Collections.Concurrent;
using LogServer.Access;
using LogServer.Alerts;
using LogServer.Query;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Monitors;

/// <summary>Olağan dışılık kuralının ayarı.</summary>
/// <param name="Sensitivity">low, medium, high</param>
/// <param name="Direction">up, down, both</param>
/// <param name="MinCount">Penceredeki satır (sürede: istek) sayısı bundan azsa karar verilmez.</param>
public sealed record AnomalySetting(string Sensitivity = "medium", string Direction = "up", int MinCount = 20);

/// <param name="V">Satır sayısı ya da süre (ms).</param>
/// <param name="N">Ölçümün dayandığı satır sayısı.</param>
public readonly record struct Sample(double V, double N);

/// <param name="Usual">Ortanca.</param>
/// <param name="Spread">Ortancadan olağan uzaklık.</param>
public sealed record Expected(double Usual, double Spread);

/// <summary>
/// Şimdiki pencereyi önceki günlerin aynı saatiyle karşılaştırır. Ortanca ve ortanca sapma kullanılır: geçmişteki tek bir arıza "olağan"ı bozmaz.
/// Hafta içi hafta içiyle, hafta sonu hafta sonuyla karşılaştırılır.
/// </summary>
public static class Anomalies
{
    public const int Days = 28;
    private const int LeastDays = 3;
    public static readonly int[] Windows = [5, 10, 15, 30, 60, 120, 180, 360];

    /// <param name="From">İlk dilimin başı; bütün dilimler pencere kadardır ve UTC'ye hizalıdır.</param>
    /// <param name="Slots">null: o dilimde ölçüm yok.</param>
    public sealed record History(DateTime From, int Minutes, Sample?[] Slots, bool Counts)
    {
        public int PerDay => 1440 / Minutes;
        public DateTime At(int i) => From.AddMinutes((double)i * Minutes);
    }

    /// <summary>Verilen dilimin olağan değeri: önceki günlerin aynı dilimi ve iki komşusu. Yeterli gün yoksa null.</summary>
    public static Expected? Usual(History h, int slot)
    {
        var weekend = Weekend(h.At(slot));
        var l = new List<double>(Days * 3);
        var days = 0;
        for (var d = 1; d <= Days; d++)
        {
            var same = slot - d * h.PerDay;
            if (same < 0) break;
            if (Weekend(h.At(same)) != weekend) continue;
            var before = l.Count;
            for (var i = Math.Max(0, same - 1); i <= same + 1; i++) if (i < h.Slots.Length && h.Slots[i] is { } s) l.Add(s.V);
            if (l.Count > before) days++;
        }

        if (days < LeastDays) return null;
        var usual = Median(l);
        var mad = Median([.. l.Select(v => Math.Abs(v - usual))]) * 1.4826; // normal dağılımda standart sapmaya eşit olsun
        // Hep aynı giden ölçümde en küçük oynama olay sayılmasın: sayımda rastlantının kendisi, sürede %10
        return new(usual, Math.Max(mad, h.Counts ? Math.Max(1, Math.Sqrt(usual)) : Math.Max(1, usual * 0.1)));
    }

    private static bool Weekend(DateTime t) => t.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

    public static double Median(List<double> l)
    {
        if (l.Count == 0) return 0;
        l.Sort();
        return l.Count % 2 == 1 ? l[l.Count / 2] : (l[l.Count / 2 - 1] + l[l.Count / 2]) / 2;
    }

    public static double Factor(string sensitivity) => sensitivity switch { "high" => 3.5, "low" => 8, _ => 5 };

    /// <param name="firing">Uyarı açıkken sınır biraz içeri alınır; sınırda gidip gelen değer durmadan açıp kapatmaz.</param>
    public static bool Odd(AnomalySetting a, Expected e, Sample s, bool counts, bool firing)
    {
        var limit = Factor(a.Sensitivity) * e.Spread * (firing ? 0.75 : 1);
        // Azalmada şimdiki sayı zaten küçüktür; sayımda olağan değere bakılır
        var up = a.Direction != "down" && s.V > e.Usual + limit && s.N >= a.MinCount;
        var down = a.Direction != "up" && s.V < e.Usual - limit && (counts ? e.Usual : s.N) >= a.MinCount;
        return up || down;
    }

    /// <summary>Yalnızca özet tablolar okunur: 28 günlük ham log her kuralda baştan taranamaz.</summary>
    private static async Task<List<(DateTime T, Sample S)>> Read(ClickHouse ch, Rule r, DateTime from, DateTime to, int step, CancellationToken ct)
    {
        var a = new Dictionary<string, object> { ["from"] = from, ["to"] = to };
        var where = $"minute >= {{from:DateTime64(3, 'UTC')}} AND minute < {{to:DateTime64(3, 'UTC')}} AND {r.Scope.Sql(a)}";
        var env = r.Measure is { } x ? x.Env : r.Env;
        if (env.Length > 0) { a["env"] = env; where += " AND env = {env:String}"; }
        var t = step == 0 ? "toDateTime(0, 'UTC')" : $"toStartOfInterval(minute, INTERVAL {step} SECOND, 'UTC')";
        var sql = r.Measure is { } m
            ? $"SELECT {t} AS t, toFloat64(quantilesTDigestMerge(0.5, 0.95, 0.99)(q)[{(m.Agg switch { "p50" => 1, "p99" => 3, _ => 2 })}]) AS v, sum(count) AS n FROM {ch.Db}.durations WHERE {where} GROUP BY t HAVING n > 0 ORDER BY t LIMIT 20000"
            : $"SELECT {t} AS t, sum(count) AS v, v AS n FROM {ch.Db}.pattern_minutes WHERE {where} AND ({QueryLang.Compile(r.Query, a).Sql}) GROUP BY t ORDER BY t LIMIT 20000";
        return [.. (await ch.Query(sql, a, ct, 30)).Where(x => Str(x, "v").Length > 0).Select(x => (Time(x, "t"), new Sample(Num(x, "v"), Num(x, "n"))))];
    }

    private static async Task<History> Load(ClickHouse ch, Rule r, DateTime to, int days, CancellationToken ct)
    {
        var from = to.Date.AddDays(-days);
        var counts = r.Measure is null;
        var slots = new Sample?[(int)Math.Ceiling((to - from).TotalMinutes / r.Minutes)];
        var rows = await Read(ch, r, from, to, r.Minutes * 60, ct);
        foreach (var (t, s) in rows) if ((int)((t - from).TotalMinutes / r.Minutes) is >= 0 and var i && i < slots.Length) slots[i] = s;
        // Satır sayısında boş dilim sıfırdır, ama ilk satırdan öncesi bilinmiyordur
        if (counts && rows.Count > 0) for (var i = Array.FindIndex(slots, x => x is not null); i < slots.Length; i++) slots[i] ??= new(0, 0);
        return new(from, r.Minutes, slots, counts);
    }

    /// <summary>Özetler dakikalıktır: yarım kalan dakikalar sayılırsa pencere geçmiştekilerden hep eksik çıkar ve kısa pencerede azalma sanılır. Son satırların yazılması da beklenir.</summary>
    internal static (DateTime From, DateTime To) Window(DateTime now, int minutes)
    {
        var to = now.AddSeconds(-10);
        to = to.AddTicks(-(to.Ticks % TimeSpan.TicksPerMinute));
        return (to.AddMinutes(-minutes), to);
    }

    private static readonly ConcurrentDictionary<string, (string Key, DateTime Read, History H)> Cache = new();

    /// <summary>Kuralın durumu değiştiyse bildirimin içeriği, değişmediyse ya da karar verilemiyorsa null.</summary>
    public static async Task<(bool Bad, NoticeData Data)?> Check(ClickHouse ch, Rule r, bool firing, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var key = $"{r.Query}|{r.Measure}|{r.Project}|{r.Service}|{r.Env}|{r.Minutes}";
        // Geçmiş saatte bir okunur; her denetimde yalnızca son pencere sorulur
        if (!Cache.TryGetValue(r.Id, out var c) || c.Key != key || c.Read < now.AddHours(-1) || c.Read.Date != now.Date)
        {
            if (Cache.Count > 1000) Cache.Clear();
            Cache[r.Id] = c = (key, now, await Load(ch, r, now, Days + 1, ct));
        }

        var (from, to) = Window(now, r.Minutes);
        if (Usual(c.H, (int)Math.Round((from - c.H.From).TotalMinutes / r.Minutes)) is not { } usual) return null;
        var rows = await Read(ch, r, from, to, 0, ct);
        if (rows.Count == 0 && r.Measure is not null) return null;
        var s = rows.Count > 0 ? rows[0].S : new(0, 0);
        var bad = Odd(r.Anomaly ?? new(), usual, s, r.Measure is null, firing);
        if (bad == firing) return null;
        return (bad, new(r.Name, "anomaly", r.Service, Project: r.Project ?? "*", Query: r.Query, Count: Math.Round(s.V, 1), Threshold: Math.Round(usual.Usual, 1), Minutes: r.Minutes, From: from, To: to, Agg: r.Measure?.Agg ?? "", Unit: r.Measure is null ? "" : "ms"));
    }

    public sealed record Point(DateTime T, double? V, double? Usual, double? High, double? Low, bool Fired);

    /// <summary>Son yedi günde kural ne zaman çalışırdı? Dilim çoksa bitişikler birleştirilir, uçtaki değer gösterilir.</summary>
    public static async Task<object> Preview(ClickHouse ch, Rule r, CancellationToken ct)
    {
        const int show = 7;
        var h = await Load(ch, r, DateTime.UtcNow, Days + show, ct);
        var (points, times) = Replay(h, r.Anomaly ?? new(), h.Slots.Length - show * h.PerDay);
        var group = (int)Math.Ceiling(points.Count / 340.0);
        var down = r.Anomaly?.Direction == "down";
        return new
        {
            step = r.Minutes * 60 * group, times, days = show, learning = points.All(p => p.Usual is null),
            points = points.Chunk(group).Select(g => new Point(g[0].T, down ? g.Min(p => p.V) : g.Max(p => p.V), g.Average(p => p.Usual), g.Average(p => p.High), g.Average(p => p.Low), g.Any(p => p.Fired))),
        };
    }

    public static (List<Point> Points, int Times) Replay(History h, AnomalySetting a, int first)
    {
        var (l, firing, times) = (new List<Point>(), false, 0);
        for (var i = Math.Max(0, first); i < h.Slots.Length; i++)
        {
            var (e, s) = (Usual(h, i), h.Slots[i]);
            // Süren pencere daha dolmamıştır; azalma sanılmasın
            var bad = e is not null && s is { } v && i < h.Slots.Length - 1 && Odd(a, e, v, h.Counts, firing);
            if (bad && !firing) times++;
            firing = bad;
            var room = e is null ? 0 : Factor(a.Sensitivity) * e.Spread;
            l.Add(new(h.At(i), i == h.Slots.Length - 1 && h.Counts ? null : s?.V, e?.Usual, a.Direction == "down" || e is null ? null : e.Usual + room, a.Direction == "up" || e is null ? null : Math.Max(0, e.Usual - room), bad));
        }

        return (l, times);
    }

    /// <summary>Kural kaydının bu türe özgü denetimi.</summary>
    public static AnomalySetting Checked(AnomalySetting? a, string query, Measure? m, int minutes)
    {
        a ??= new();
        if (!Windows.Contains(minutes)) throw new ArgumentException("anomaly_minutes");
        if (a.Sensitivity is not ("low" or "medium" or "high") || a.Direction is not ("up" or "down" or "both") || a.MinCount is < 0 or > 1_000_000_000) throw new ArgumentException("anomaly_setting");
        if (m is not null && (m.Source != "duration" || m.Query.Length > 0 || m.Agg is not ("" or "p50" or "p95" or "p99"))) throw new ArgumentException("anomaly_measure");
        if (m is null && !QueryLang.Compile(query, []).SummaryOnly) throw new ArgumentException("anomaly_query");
        return a;
    }
}
