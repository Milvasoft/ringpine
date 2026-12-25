using LogServer.Access;
using LogServer.Query;

namespace LogServer.Storage;

/// <summary>Bir projenin izlerinden hangilerinin saklanacağı. Hata içeren ve bir hata loguna bağlı izler her zaman kalır. İlk uyan kural geçerlidir.</summary>
/// <param name="Project">null: bütün projeler; boş: hazır proje.</param>
/// <param name="Percent">Sıradan izlerden saklanacak pay.</param>
/// <param name="SlowMs">Bundan uzun süren izler hep kalır. 0: süreye bakılmaz.</param>
/// <param name="First">Her işin her dakikadaki ilk izi kalsın mı? Seyrek çalışan iş örneksiz kalmaz.</param>
public sealed record TraceRule(string? Project, double Percent, int SlowMs, bool First);

/// <summary>Bir projenin diskte tutabileceği en çok yer.</summary>
public sealed record ProjectCap(string Project, double Gb);

/// <summary>
/// İzleri seçerek saklar. Karar iz bittikten sonra, bütün adımları veritabanındayken verilir: iz hangi sunucuya gelmiş olursa olsun
/// bütün olarak değerlendirilir ve yeni gelen iz bir süre eksiksiz görünür. Karar aynı iz için hep aynıdır.
/// </summary>
public static class Thinning
{
    /// <summary>Saatin bitmesinden sonra geç gelen adımlar için beklenen süre.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromMinutes(30);
    /// <summary>Tek silme komutuna yazılan en çok iz. İz, kimliğinin 64 bitlik özetiyle yazılır: veritabanı bir parametrede en çok 128 KB alır.</summary>
    private const int PerCommand = 5_000;

    /// <summary>Sırası gelen saat; yoksa null. Kuralın açıldığı saat yarım olduğundan dokunulmaz, bir sonraki saatten başlanır.</summary>
    public static DateTime? Due(DateTime from, DateTime? done, DateTime now)
    {
        var first = new DateTime(from.Year, from.Month, from.Day, from.Hour, 0, 0, DateTimeKind.Utc).AddHours(1);
        var h = done is { } d && d >= first ? d.AddHours(1) : first;
        return h.AddHours(1) + Wait <= now ? h : null;
    }

    private static string Pick(TraceRule[] rules, Dictionary<string, object> a, Func<TraceRule, string> value, string none)
    {
        string P(string v) { var n = "tp" + a.Count; a[n] = v; return $"{{{n}:String}}"; }
        return "multiIf(" + string.Concat(rules.Select(r => $"{(r.Project is null ? "1" : $"project = {P(r.Project)}")}, {value(r)}, ")) + none + ")";
    }

    private static string N(double v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Verilen saatteki silme komutları. Her komut kendi dakikalarını ve o dakikalarda saklanacak izleri taşır.</summary>
    public static async Task<List<(string Where, Dictionary<string, object> Args)>> Plan(ClickHouse ch, TraceRule[] rules, DateTime hour, CancellationToken ct)
    {
        var a = new Dictionary<string, object> { ["a"] = hour, ["b"] = hour.AddHours(1), ["wa"] = hour.AddHours(-1), ["wb"] = hour.AddHours(1) + Wait };
        // Saat sınırını aşan iz iki saatte de aynı kararı alsın diye çevresine de bakılır
        const string In = "ts >= {a:DateTime64(9, 'UTC')} AND ts < {b:DateTime64(9, 'UTC')} AND trace_id != ''", Wide = "ts >= {wa:DateTime64(9, 'UTC')} AND ts < {wb:DateTime64(9, 'UTC')} AND trace_id != ''";
        // Paya zaten girenler listeye yazılmaz; liste böylece kısa kalır
        var spared = $"cityHash64(trace_id) % 10000 < toUInt64({Pick(rules, a, r => N(Math.Round(r.Percent * 100)), "10000")})";
        var slow = Pick(rules, a, r => r.SlowMs > 0 ? r.SlowMs.ToString() : "inf", "inf");
        var first = Pick(rules, a, r => r.First ? "1" : "0", "0");
        // Tek geçiş: iç içe arama, izin adımları birkaç parçaya dağılmışken çalışmaz
        var rows = await ch.Query($"""
            SELECT m, arrayMap(x -> toString(x), groupUniqArray({PerCommand + 1})(cityHash64(trace_id))) AS ids FROM (
              SELECT trace_id, arrayJoin(arrayDistinct(arrayFlatten(groupArray(minutes)))) AS m FROM (
                SELECT trace_id, groupUniqArrayIf(toUnixTimestamp(toStartOfMinute(ts)), {In} AND NOT ({spared})) AS minutes,
                  countIf(status = 'error') > 0 OR (max(toUnixTimestamp64Nano(ts) / 1e6 + duration_ms) - min(toUnixTimestamp64Nano(ts) / 1e6)) >= min({slow}) AS keep
                FROM {ch.Db}.spans WHERE {Wide} GROUP BY trace_id
                UNION ALL SELECT trace_id, [] AS minutes, 1 AS keep FROM {ch.Db}.logs WHERE {Wide} AND level IN ('error', 'fatal') GROUP BY trace_id
                UNION ALL SELECT argMin(trace_id, ts), [] AS minutes, 1 AS keep FROM {ch.Db}.spans WHERE {Wide} AND parent_id = '' AND {first} GROUP BY project, service, name, toStartOfMinute(ts)
              ) GROUP BY trace_id HAVING max(keep) = 1
            ) GROUP BY m ORDER BY m
            """, a, ct, seconds: 120);
        var by = rows.ToDictionary(r => DateTime.UnixEpoch.AddSeconds(LogQueries.Num(r, "m")), r => r.GetProperty("ids").EnumerateArray().Select(x => ulong.Parse(x.GetString()!, System.Globalization.CultureInfo.InvariantCulture)).ToArray());

        var plan = new List<(string, Dictionary<string, object>)>();
        var from = hour;
        var ids = new HashSet<ulong>();
        void Close(DateTime to)
        {
            if (to <= from) return;
            var x = new Dictionary<string, object> { ["a"] = from, ["b"] = to, ["ids"] = ids.Order().ToArray() };
            var share = $"cityHash64(trace_id) % 10000 < toUInt64({Pick(rules, x, r => N(Math.Round(r.Percent * 100)), "10000")})";
            plan.Add(($"{In} AND NOT ({share}) AND cityHash64(trace_id) NOT IN {{ids:Array(UInt64)}}", x));
        }

        for (var m = hour; m < hour.AddHours(1); m = m.AddMinutes(1))
        {
            var more = by.GetValueOrDefault(m) ?? [];
            // Bir dakikada bu kadar çok ayrıksı iz varsa o dakika olduğu gibi bırakılır
            if (more.Length > PerCommand) { Close(m); ids.Clear(); from = m.AddMinutes(1); continue; }
            if (ids.Count + more.Length > PerCommand) { Close(m); ids.Clear(); from = m; }
            ids.UnionWith(more);
        }

        Close(hour.AddHours(1));
        return plan;
    }

    public sealed record Piece(string Table, DateTime Day, string Project, double Bytes);

    /// <summary>
    /// Yer açmak için sırayla nelerin silineceği: en çok yer tutan projenin en eski günü. Aynı günde önce sıradan izler, sonra ölçümler ve yavaş ya da hatalı izler,
    /// en son loglar gider. Bugün hiç silinmez.
    /// </summary>
    /// <param name="over">Sınırı aşan bayt; 0 ya da altı: toplam sınır aşılmadı.</param>
    public static List<Piece> Give(IEnumerable<Piece> all, double over, IReadOnlyDictionary<string, double> caps, DateTime today)
    {
        var left = all.Where(p => p.Bytes > 0).ToList();
        var total = left.GroupBy(p => p.Project).ToDictionary(g => g.Key, g => g.Sum(p => p.Bytes));
        var gone = new List<Piece>();
        static int Order(Piece p) => p.Table switch { "spans-" => 0, "metrics" => 1, "spans" => 2, "requests" => 3, _ => 4 };
        while (true)
        {
            var next = total.Where(t => over > 0 || (caps.TryGetValue(t.Key, out var cap) && t.Value > cap)).OrderByDescending(t => t.Value).Select(t => t.Key)
                .Select(p => left.Where(x => x.Project == p && x.Day < today).OrderBy(x => x.Day).ThenBy(Order).FirstOrDefault()).FirstOrDefault(x => x is not null);
            if (next is null) return gone;
            left.Remove(next); gone.Add(next); total[next.Project] -= next.Bytes; over -= next.Bytes;
        }
    }

    /// <summary>Hizmete giren istekler: izler seyreltilmişse onlardan ayrı tutulan özetten, önceki zaman için izlerin kendisinden.</summary>
    public static string Requests(ClickHouse ch)
    {
        const string Entry = "(parent_id = '' OR kind IN ('server', 'consumer'))", Columns = "ts, project, service, env, name, kind, duration_ms, status";
        return ch.Thinned?.Invoke() is not { } since ? $"(SELECT {Columns} FROM {ch.Db}.spans WHERE {Entry})"
            : $"(SELECT {Columns} FROM {ch.Db}.spans WHERE {Entry} AND ts < toDateTime('{since:yyyy-MM-dd HH:mm:ss}', 'UTC') UNION ALL SELECT {Columns} FROM {ch.Db}.requests WHERE ts >= toDateTime('{since:yyyy-MM-dd HH:mm:ss}', 'UTC'))";
    }
}
