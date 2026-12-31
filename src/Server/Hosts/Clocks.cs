using System.Collections.Concurrent;
using System.Text.Json;
using LogServer.Access;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Hosts;

/// <param name="Host">Boşsa gönderen makine adını yazmamıştır; o zaman <paramref name="Service"/> doludur. İkisi de doluysa makinenin öbür servisleri doğrudur, yalnızca bu servisin zamanları şaşmıştır.</param>
/// <param name="Kind">ahead: ileri. behind: geri. unsure: geri ya da geç gönderiyor, hangisi olduğu bilinmiyor. late: saati doğru, geç gönderiyor. apart: <paramref name="Other"/> ile arası açık, hangisi yanlış bilinmiyor. all: herkes aynı kadar ileri, bu sunucunun saati geri olabilir.</param>
/// <param name="Since">Aralığın ortasında başladıysa ilk görüldüğü an.</param>
/// <param name="Zone">Fark yarım saatin katı: saat değil, zaman dilimi yanlış yazılmış olabilir.</param>
/// <param name="Moved">Fark o kadar büyük ki satırlar geldikleri anla saklandı.</param>
/// <param name="Traces">Yönü istek izleri belirledi.</param>
public sealed record ClockIssue(string Project, string Host, string Service, string Kind, double Seconds, DateTime? Since = null, DateTime? Until = null, bool Zone = false, bool Moved = false, bool Traces = false, string Other = "");

/// <summary>
/// Saati yanlış makineyi bulur. Üç kanıt vardır:
/// geldiği andan sonrasını gösteren satırlar (o saat kesin ileridir), çağıranın adımından taşan çağrılan adımlar (iki makinenin birbirine göre farkı)
/// ve hep aynı uzunlukta gecikme (saat geridir ya da satırlar geç gönderiliyordur; hangisi olduğunu ancak izler söyler).
/// Satır başına iş yoktur: dakikalık özeti veritabanı, yazılan her partiden kendisi çıkarır.
/// </summary>
public sealed class Clocks(ClickHouse ch, MetaStore meta)
{
    private readonly ClickHouse _ch = ch;
    private readonly MetaStore _meta = meta;

    /// <summary>
    /// Bundan küçük fark söylenmez (ms). Eşitlenen saatler birbirinden milisaniyelerle ayrılır; saniyeye yuvarlanan zaman ve ağ gecikmesi 1 saniyeyi bulabilir,
    /// okuyan kişi için olayların sırası da ancak saniyelerde karışır.
    /// </summary>
    internal const double Small = 2000;
    /// <summary>Gecikme tek başına bundan uzunsa dikkate alınır (ms). Kütüphaneler ve toplayıcılar satırları 30 saniyeye kadar biriktirir.</summary>
    internal const double Long = 60_000;
    private const int FewLines = 5, FewMinutes = 5, FewPairs = 5, FewDevices = 20;
    /// <summary>Bundan ilerideki satır geldiği anla saklanır (Pipeline.Clean).</summary>
    private const double Replaced = 3600_000;

    /// <summary>Dakikalık özeti dolduran görünümler. Logun varış anı kimliğinin içindedir, adımınki ayrı sütundadır.</summary>
    public static IEnumerable<(string Table, string Query)> Views(string db)
    {
        const string log = "(toInt64(bitShiftRight(id, 24)) + 1700000000000)", span = "toUnixTimestamp64Milli(received)";
        foreach (var (table, from, came, length, where) in new[] { ("clock_logs", "logs", log, "", ""), ("clock_spans", "spans", span, " - toInt64(duration_ms)", "WHERE received > toDateTime64(0, 3, 'UTC') ") })
        {
            // Çok ileri ya da çok eski zaman, varış anıyla değiştirilirken asıl değer alana yazılır
            var stamp = $"if(abs({came} - toUnixTimestamp64Milli(ts)) < 1000 AND attrs['original_timestamp'] != '', toUnixTimestamp64Milli(ifNull(parseDateTime64BestEffortOrNull(attrs['original_timestamp'], 3, 'UTC'), toDateTime64(ts, 3, 'UTC'))), toUnixTimestamp64Milli(ts))";
            var late = $"({came} - {stamp}{length})";
            yield return (table, $"""
                SELECT project, service, host, toStartOfMinute(fromUnixTimestamp64Milli({came}, 'UTC')) AS minute, count() AS n, countIf({late} < -{Small}) AS early, min({late}) AS low
                FROM {db}.{from} {where}GROUP BY project, service, host, minute
                """);
        }
    }

    // ---- okuma

    /// <summary>Bir gönderenin aralıktaki özeti. Gecikmeler milisaniyedir; eksi, gelecekten gelen satırdır.</summary>
    /// <param name="Best">Dakikaların en küçük gecikmelerinin alt onda biri.</param>
    internal sealed record Node(string Project, string Service, string Host, long Lines, double Best, long Early, long Late);
    /// <summary>Birkaç dakikalık dilim. Low, Mid, High: dakikaların en küçük gecikmelerinin çeyrekleri.</summary>
    internal sealed record Slice(string Project, string Service, string Host, DateTime T, long Lines, long Early, int Minutes, double Low, double Mid, double High);
    /// <summary>İki makine arasındaki çağrılar. Start: çağrılan, çağırandan kaç ms sonra başlıyor; End: kaç ms sonra bitiyor. Saatler doğruysa ilki artı, ikincisi eksidir.</summary>
    /// <param name="StartHigh">Dörtte üçünün altında kaldığı değer.</param>
    /// <param name="EndLow">Dörtte üçünün üstünde kaldığı değer.</param>
    internal sealed record Pair((string Project, string Host, string Service) From, (string Project, string Host, string Service) To, long Count, double StartHigh, double StartMid, double EndLow, double EndMid);

    private static string Rows(string db, string scope) => $"""
        (SELECT project, service, host, minute, sum(k) AS lines, sum(e) AS soon, min(l) AS least FROM (
          SELECT project, service, host, minute, n AS k, early AS e, low AS l FROM {db}.clock_logs WHERE minute >= {"{from:DateTime64(3, 'UTC')}"} AND minute <= {"{to:DateTime64(3, 'UTC')}"} AND {scope}
          UNION ALL
          SELECT project, service, host, minute, n AS k, early AS e, low AS l FROM {db}.clock_spans WHERE minute >= {"{from:DateTime64(3, 'UTC')}"} AND minute <= {"{to:DateTime64(3, 'UTC')}"} AND {scope}
        ) GROUP BY project, service, host, minute)
        """;

    /// <summary>Aralıkta saati şaşmış görünenler, en büyük fark başta. En az yarım saate, en çok son bir güne bakılır.</summary>
    public async Task<List<ClockIssue>> Read(Scope scope, DateTime from, DateTime to, CancellationToken ct)
    {
        if (to - from < TimeSpan.FromMinutes(30)) from = to.AddMinutes(-30);
        if (to - from > TimeSpan.FromDays(1)) from = to.AddDays(-1);
        Dictionary<string, object> Args() => new() { ["from"] = from, ["to"] = to };
        var a = Args();
        var nodes = (await _ch.Query($"SELECT project, service, host, sum(lines) AS n, quantileExact(0.1)(least) AS best, countIf(least < -{Small}) AS early, countIf(least > {Long}) AS late FROM {Rows(_ch.Db, scope.Sql(a))} GROUP BY project, service, host ORDER BY early + late DESC, n DESC LIMIT 20000", a, ct))
            .Select(r => new Node(Str(r, "project"), Str(r, "service"), Str(r, "host"), (long)Num(r, "n"), Num(r, "best"), (long)Num(r, "early"), (long)Num(r, "late"))).ToList();
        var odd = nodes.Where(n => n.Early > 0 || n.Late >= FewMinutes).Take(200).ToList();
        var slices = new List<Slice>();
        if (odd.Count > 0)
        {
            var step = Math.Max(1, (int)Math.Ceiling((to - from).TotalMinutes / 60)) * 60;
            var b = Args();
            (b["step"], b["h"], b["s"]) = (step, odd.Select(n => n.Host).Distinct().ToList(), odd.Select(n => n.Service).Distinct().ToList());
            // Aynı makinenin öbür servisleri de gerekir: şaşan saat mi, tek servisin yazdığı zaman mı?
            slices = (await _ch.Query($$"""
                SELECT project, service, host, intDiv(toUnixTimestamp(minute), {step:UInt32}) * {step:UInt32} AS t, sum(lines) AS n, sum(soon) AS early, count() AS minutes, quantilesExact(0.25, 0.5, 0.75)(least) AS q
                FROM {{Rows(_ch.Db, scope.Sql(b))}} WHERE host IN {h:Array(String)} AND service IN {s:Array(String)} GROUP BY project, service, host, t ORDER BY t LIMIT 100000
                """, b, ct)).Select(r =>
            {
                var q = r.GetProperty("q").EnumerateArray().Select(x => double.Parse(x.ToString(), System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                return new Slice(Str(r, "project"), Str(r, "service"), Str(r, "host"), DateTimeOffset.FromUnixTimeSeconds((long)Num(r, "t")).UtcDateTime, (long)Num(r, "n"), (long)Num(r, "early"), (int)Num(r, "minutes"), q[0], q[1], q[2]);
            }).ToList();
        }

        // Şaşan makinenin adımları aralığın dışına düşer; bilinen en büyük fark kadar geniş aranır
        var reach = Math.Clamp(slices.Select(s => Math.Abs(s.Mid)).DefaultIfEmpty(0).Max() + 300_000, 300_000, 86_400_000);
        return Judge(nodes, slices, nodes.Count > 1 ? await Pairs(scope, from < to.AddHours(-1) ? to.AddHours(-1) : from, to, TimeSpan.FromMilliseconds(reach), ct) : [], _meta.Retention.Longest);
    }

    /// <summary>Başka makineyi bekleyerek çağıran adımlar ve karşılıkları. Her gönderenden en çok 2000 örnek alınır; veritabanı yoğunsa bu kanıttan vazgeçilir.</summary>
    private async Task<List<Pair>> Pairs(Scope scope, DateTime from, DateTime to, TimeSpan reach, CancellationToken ct)
    {
        var a = new Dictionary<string, object> { ["from"] = from, ["to"] = to, ["first"] = from - reach, ["last"] = to + reach };
        var mine = scope.Sql(a);
        const string Who = "toString(project) AS w1, toString(host) AS w2, if(host = '', toString(service), '') AS w3, toUnixTimestamp64Milli(ts) AS s0, duration_ms AS d0";
        try
        {
            return (await _ch.Query($$"""
                SELECT p.w1 AS p1, p.w2 AS p2, p.w3 AS p3, c.w1 AS c1, c.w2 AS c2, c.w3 AS c3, count() AS n, quantilesExact(0.5, 0.75)(toFloat64(c.s0 - p.s0)) AS s, quantilesExact(0.25, 0.5)(c.s0 + c.d0 - p.s0 - p.d0) AS e
                FROM (SELECT {{Who}}, trace_id AS t, parent_id AS i FROM {{_ch.Db}}.spans WHERE ts >= {first:DateTime64(9, 'UTC')} AND ts < {last:DateTime64(9, 'UTC')} AND kind = 'server' AND parent_id != '' AND {{mine}}) AS c
                INNER JOIN (SELECT {{Who}}, trace_id AS t, span_id AS i FROM {{_ch.Db}}.spans WHERE ts >= {from:DateTime64(9, 'UTC')} AND ts < {to:DateTime64(9, 'UTC')} AND kind = 'client' AND {{mine}} LIMIT 2000 BY project, service, host LIMIT 300000) AS p ON c.t = p.t AND c.i = p.i
                WHERE (p.w1, p.w2, p.w3) != (c.w1, c.w2, c.w3) AND c.d0 <= p.d0
                GROUP BY p1, p2, p3, c1, c2, c3 HAVING n >= {{FewPairs}} ORDER BY n DESC LIMIT 5000
                """, a, ct, 4)).Select(r =>
            {
                double[] Q(string k) => [.. r.GetProperty(k).EnumerateArray().Select(x => double.Parse(x.ToString(), System.Globalization.CultureInfo.InvariantCulture))];
                var (s, e) = (Q("s"), Q("e"));
                return new Pair((Str(r, "p1"), Str(r, "p2"), Str(r, "p3")), (Str(r, "c1"), Str(r, "c2"), Str(r, "c3")), (long)Num(r, "n"), s[1], s[0], e[0], e[1]);
            }).ToList();
        }
        catch (ClickHouseException e) when (e.TimedOut || e.OutOfMemory) { return []; }
    }

    // ---- son bir saat: sunucular sayfası 15 saniyede bir sorar

    private readonly ConcurrentDictionary<string, (long At, List<ClockIssue> Issues)> _recent = new();
    public async Task<List<ClockIssue>> Recent(Scope scope, CancellationToken ct)
    {
        var key = JsonSerializer.Serialize(scope.Limits);
        if (_recent.TryGetValue(key, out var x) && Environment.TickCount64 - x.At < 60_000) return x.Issues;
        var now = DateTime.UtcNow;
        var found = await Read(scope, now.AddHours(-1), now, ct);
        if (_recent.Count > 200) _recent.Clear();
        _recent[key] = (Environment.TickCount64, found);
        return found;
    }

    // ---- karar

    private static double Median(IEnumerable<double> v) { var l = v.Order().ToList(); return l[l.Count / 2]; }
    private static double Width(List<double> v) { v.Sort(); return v[v.Count * 3 / 4] - v[v.Count / 4]; }
    /// <summary>Tam saat ya da buçuk; satırın yolda geçirdiği süre kadar pay bırakılır.</summary>
    internal static bool IsZone(double ms) => Math.Abs(ms) >= 3_540_000 && Math.Abs(Math.Abs(ms) - Math.Round(Math.Abs(ms) / 1_800_000) * 1_800_000) <= 60_000;

    private sealed record Run(double Off, DateTime? Since, DateTime? Until, List<Slice> Slices);
    /// <summary>Kötü dilimlerin sürdüğü bölüm: baştan sona beşte dördü kötüyse hepsi, değilse aralıksız en uzunu.</summary>
    private static Run? Stretch(List<Slice> all, Func<Slice, bool> bad)
    {
        int first = all.FindIndex(x => bad(x)), last = all.FindLastIndex(x => bad(x));
        if (first < 0) return null;
        if (all.Skip(first).Take(last - first + 1).Count(bad) < 0.8 * (last - first + 1))
        {
            var (at, best) = (0, 0);
            for (var i = 0; i < all.Count; i++)
            {
                var n = all.Skip(i).TakeWhile(bad).Count();
                if (n > best) (at, best) = (i, n);
                i += n;
            }

            (first, last) = (at, at + best - 1);
        }

        var l = all.Skip(first).Take(last - first + 1).Where(bad).ToList();
        return new(Median(l.Select(x => x.Mid)), first > 0 ? all[first].T : null, last < all.Count - 1 ? all[last + 1].T : null, l);
    }

    /// <summary>Satırların çoğu gelecekten geliyorsa. Tek tük ileri tarihli satır (planlanan bir işin zamanı) saat hatası değildir.</summary>
    private static Run? Ahead(List<Slice> all, bool named)
    {
        if (Stretch(all, x => x.Mid < -Small) is not { } r || r.Slices.Sum(x => x.Lines) < FewLines) return null;
        // Saati az ileri makinenin biriktirip gönderdiği satırların çoğu geçmişte görünür. Makine adı yoksa birçok cihaz olabilir; hepsi birden ileri olmalıdır
        var share = !named ? 0.9 : r.Off < -30_000 ? 0.5 : 0.1;
        return r.Slices.Sum(x => x.Early) >= share * r.Slices.Sum(x => x.Lines) && Width([.. r.Slices.Select(x => x.Mid)]) <= 10_000 - r.Off / 4 ? r : null;
    }

    /// <summary>
    /// Uzun ve hep aynı gecikme. Eski dosya aktarılırken ve kesintiden sonra birikenler yollanırken gecikme dakikadan dakikaya değişir;
    /// arada yeni satırlar da gelir. İkisi de buraya düşmez.
    /// </summary>
    private static Run? Behind(List<Slice> all) => Stretch(all, x => x.Mid > Long) is { } r && r.Slices.Sum(x => x.Minutes) >= FewMinutes && r.Slices.Sum(x => x.Lines) >= FewLines
        && Width([.. r.Slices.Select(x => x.Mid)]) <= 10_000 && Median(r.Slices.Select(x => x.High - x.Low)) <= 10_000 ? r : null;

    internal static List<ClockIssue> Judge(List<Node> nodes, List<Slice> slices, List<Pair> pairs, int keepDays)
    {
        static (string Project, string Host, string Service) Key(string project, string host, string service) => (project, host, host.Length > 0 ? "" : service);
        var lines = slices.GroupBy(s => (s.Project, s.Host, s.Service)).ToDictionary(g => g.Key, g => g.OrderBy(s => s.T).ToList());
        var found = new Dictionary<(string Project, string Host, string Service), ClockIssue>();
        var single = new List<ClockIssue>(); // makinenin yalnızca bir servisi
        var off = new Dictionary<(string Project, string Host, string Service), double>(); // bilinen sapma, ms; artı ileridir
        static bool Right(Node n) => n.Best is >= -Small and <= Small;

        foreach (var g in nodes.GroupBy(n => Key(n.Project, n.Host, n.Service)))
        {
            var bad = g.Select(n => (Node: n, All: lines.GetValueOrDefault((n.Project, n.Host, n.Service)))).Where(x => x.All is not null)
                .Select(x => (x.Node, Ahead: Ahead(x.All!, x.Node.Host.Length > 0), Behind: Behind(x.All!))).Where(x => x.Ahead is not null || x.Behind is not null).OrderByDescending(x => x.Node.Lines).ToList();
            var right = g.Any(n => Right(n) && n.Lines >= FewLines && !bad.Any(b => b.Node == n));
            if (right || bad.Count == 0 && g.Any(Right)) off[g.Key] = 0;
            foreach (var x in bad)
            {
                var r = x.Ahead ?? x.Behind!;
                var zone = IsZone(r.Off);
                var issue = new ClockIssue(g.Key.Project, g.Key.Host, right && g.Key.Host.Length > 0 ? x.Node.Service : g.Key.Service, x.Ahead is not null ? "ahead" : right ? zone ? "behind" : "late" : "unsure", Math.Abs(r.Off) / 1000, r.Since, r.Until, zone, Moves(r.Off, keepDays));
                if (right && g.Key.Host.Length > 0) { single.Add(issue); continue; }
                found[g.Key] = issue;
                if (x.Ahead is not null) off[g.Key] = -r.Off;
                break;
            }
        }

        // Yakın zamanda satır yollayan başka biri yoksa gecikme ortaktır (veritabanı ya da ağ); kimsenin saati suçlanmaz
        var fair = off.Any(x => Math.Abs(x.Value) <= Small);
        foreach (var k in found.Where(x => x.Value.Kind == "unsure" && !fair).Select(x => x.Key).ToList()) found.Remove(k);

        var early = found.Values.Where(x => x.Kind == "ahead" && x.Host.Length > 0).ToList();
        if (early.Count > 1 && !fair && nodes.All(n => found.ContainsKey(Key(n.Project, n.Host, n.Service)) || n.Lines < FewLines) && early.Max(x => x.Seconds) - early.Min(x => x.Seconds) <= 2 + early.Max(x => x.Seconds) / 20)
            return [new("", "", "", "all", Median(early.Select(x => x.Seconds)), early.All(x => x.Since is not null) ? early.Min(x => x.Since) : null, Moved: early.All(x => x.Moved))];

        // Sapması bilinenden bilinmeyene, çağrılar boyunca
        var edges = pairs.Where(p => p.Count >= (p.From.Host.Length > 0 && p.To.Host.Length > 0 ? FewPairs : FewDevices) && !Far(p.From) && !Far(p.To))
            .Select(p => (p.From, p.To, p.Count, By: p.EndLow >= Small || p.StartHigh <= -Small ? (p.StartMid + p.EndMid) / 2 : p.StartMid >= -Small && p.EndMid <= Small ? 0 : double.NaN)).Where(e => !double.IsNaN(e.By)).OrderByDescending(e => e.Count).ToList();
        bool Far((string, string, string) k) => found.TryGetValue(k, out var x) && x.Moved; // zamanları değiştirildi, adımları bir şey söylemez
        var told = new HashSet<(string, string, string)>();
        for (var again = true; again;)
        {
            again = false;
            foreach (var e in edges)
            {
                var (a, b) = (off.ContainsKey(e.From), off.ContainsKey(e.To));
                if (a == b) continue;
                if (a) { off[e.To] = off[e.From] + e.By; told.Add(e.To); } else { off[e.From] = off[e.To] - e.By; told.Add(e.From); }
                again = true;
            }
        }

        foreach (var k in told)
        {
            var by = off[k];
            if (found.TryGetValue(k, out var x)) found[k] = by <= -Math.Max(Small, x.Seconds * 500) ? x with { Kind = "behind", Seconds = -by / 1000, Traces = true } : by < Small && by > -Small ? x with { Kind = "late", Traces = true, Zone = false } : x;
            else if (Math.Abs(by) >= Small) found[k] = new(k.Item1, k.Item2, k.Item3, by > 0 ? "ahead" : "behind", Math.Abs(by) / 1000, Zone: IsZone(by), Traces: true);
        }

        foreach (var e in edges.Where(e => Math.Abs(e.By) >= Small && !found.ContainsKey(e.From) && !found.ContainsKey(e.To)))
        {
            if (off.TryGetValue(e.From, out var a) && off.TryGetValue(e.To, out var b) && Math.Abs(e.By - (b - a)) < Small) continue;
            var (fast, slow) = e.By > 0 ? (e.To, e.From) : (e.From, e.To);
            found[fast] = new(fast.Item1, fast.Item2, fast.Item3, "apart", Math.Abs(e.By) / 1000, Zone: IsZone(e.By), Traces: true, Other: slow.Item2.Length > 0 ? slow.Item2 : slow.Item3);
        }

        return [.. found.Values.Concat(single).OrderBy(x => x.Kind switch { "ahead" or "behind" => 0, "late" => 2, _ => 1 }).ThenByDescending(x => x.Seconds)];
    }

    private static bool Moves(double late, int keepDays) => -late > Replaced || late > keepDays * 86_400_000.0;
}
