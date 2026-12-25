using System.Diagnostics;
using System.Text.Json;
using LogServer.Query;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Monitors;

/// <param name="Good">Hedefe uyan istekler.</param>
public readonly record struct Share(double Good, double Total) { public double Bad => Total - Good; }

/// <param name="Hour">Bütçe son bir saatte, tam dönem sonunda bitecek hızın kaç katıyla harcandı.</param>
/// <param name="Left">Kalan hata bütçesi, yüzde; aşıldıysa eksi.</param>
public sealed record BurnRate(bool Fast, bool Slow, double Hour, double SixHours, double Left);

/// <summary>
/// Hedeflerin sayımı. Ham loglardan dönem boyunca her seferinde saymak pahalıdır: dakikalık iyi/toplam sayıları {db}.slo_minutes'e yazılır,
/// gerisi oradan okunur. Yeni hedefin geçmişi parça parça geriye doğru doldurulur.
/// </summary>
public sealed class SloMath(ClickHouse ch, MetaStore meta)
{
    private readonly ClickHouse _ch = ch;
    private readonly MetaStore _meta = meta;
    /// <summary>From ile To arası sayıldı.</summary>
    private sealed record Counted(DateTime From, DateTime To);
    private readonly Dictionary<string, Counted> _done = [];
    private static readonly TimeSpan Chunk = TimeSpan.FromHours(6), Least = TimeSpan.FromMinutes(45), Late = TimeSpan.FromMinutes(10);
    /// <summary>Çok log olan yerde 6 saat tek sorguya sığmaz; süresi dolan sorgudan sonra parça yarıya iner. Tam dakikada kalır: yarım dakika sayılsaydı tam olanın üstüne yazılırdı.</summary>
    private TimeSpan _chunk = Chunk;

    public void Forget() { _done.Clear(); _chunk = Chunk; }

    public async Task Collect(Slo x, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var clock = Stopwatch.StartNew();
        if (!_done.TryGetValue(x.Data, out var c))
        {
            if (await _meta.Get("slofill", x.Data, ct) is { } v)
            {
                var saved = v.Deserialize<Counted>()!;
                var r = (await _ch.Query($"SELECT count() AS n, max(minute) AS last FROM {_ch.Db}.slo_minutes WHERE slo = {{s:String}}", new Dictionary<string, object> { ["s"] = x.Data }, ct))[0];
                c = Num(r, "n") > 0 && Time(r, "last") > saved.To ? saved with { To = Time(r, "last") } : saved;
            }
            else { var start = now.Date.AddHours(now.Hour); await Mark(x, c = new(start, start), ct); }
        }

        // Kısa bütçe: tek hedefin geçmişi öbürlerini ve yoklamaları bekletmez
        do
        {
            if (c.To < now.AddSeconds(-20))
            {
                var from = Max(c.To - Late, c.From);
                var to = from + _chunk < now ? from + _chunk : now;
                try { await Count(x, from, to, ct); }
                catch (ClickHouseException e) when (Heavy(e)) { Halve(); throw; }
                c = c with { To = to };
            }
            else if (c.From > now.AddDays(-x.Days))
            {
                // Geçmiş sayılamasa da güncel sayımlar tamdır: bütçe uyarısı çalışmayı sürdürür
                var back = c.From - _chunk;
                try { await Count(x, back, c.From, ct); }
                catch (ClickHouseException e) when (Heavy(e)) { Halve(); break; }
                await Mark(x, c = c with { From = back }, ct);
            }
            else break;
            _done[x.Data] = c;
        } while (clock.ElapsedMilliseconds < 1500);
        _done[x.Data] = c;
    }

    private static bool Heavy(ClickHouseException e) => e.TimedOut || e.OutOfMemory;
    private void Halve() { if (_chunk > Least) _chunk /= 2; }
    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
    private Task Mark(Slo x, Counted c, CancellationToken ct) => _meta.Put("slofill", x.Data, JsonSerializer.Serialize(c), ct);

    private async Task Count(Slo x, DateTime from, DateTime to, CancellationToken ct)
    {
        from = from.AddTicks(-(from.Ticks % TimeSpan.TicksPerMinute));
        var a = new Dictionary<string, object> { ["from"] = from, ["to"] = to, ["p"] = x.Project, ["s"] = x.Service, ["e"] = x.Env, ["ms"] = (double)x.LimitMs };
        var traces = x.Source == "traces";
        var bad = x.LimitMs > 0 ? "duration_ms > {ms:Float64}" : traces ? "status = 'error'" : "level IN ('error', 'fatal')";
        var rows = await _ch.Query($$"""
            SELECT toStartOfMinute(ts) AS t, count() AS n, countIf({{bad}}) AS bad FROM {{(traces ? Thinning.Requests(_ch) : _ch.Db + ".logs")}}
            WHERE ts >= {from:DateTime64(9, 'UTC')} AND ts < {to:DateTime64(9, 'UTC')} AND project = {p:String} AND service = {s:String} AND ({e:String} = '' OR env = {e:String}) AND {{(traces ? "kind IN ('server', 'consumer')" : "isFinite(duration_ms)")}}
            GROUP BY t ORDER BY t
            """, a, ct, 20); // kiradan kısa: yoklamalar da bu sırada bekler
        if (rows.Count == 0) return;
        await _ch.Execute($"INSERT INTO {_ch.Db}.slo_minutes (slo, minute, good, total) FORMAT JSONEachRow\n" + string.Join('\n', rows.Select(r => JsonSerializer.Serialize(new { slo = x.Data, minute = new DateTimeOffset(Time(r, "t")).ToUnixTimeSeconds(), good = (long)(Num(r, "n") - Num(r, "bad")), total = (long)Num(r, "n") }))), ct);
    }

    private static readonly int[] Windows = [5, 30, 60, 360];

    /// <summary>Kısa pencereler ve bütün dönem için sayılar.</summary>
    public async Task<Dictionary<string, Share[]>> Shares(IReadOnlyCollection<Slo> all, CancellationToken ct)
    {
        if (all.Count == 0) return [];
        var a = new Dictionary<string, object> { ["ids"] = all.Select(x => x.Data).ToArray(), ["now"] = DateTime.UtcNow };
        var sums = string.Join(", ", Windows.Concat([7 * 1440, 28 * 1440, 30 * 1440]).Select(m => $"sumIf(good, minute >= {{now:DateTime64(3, 'UTC')}} - INTERVAL {m} MINUTE) AS g{m}, sumIf(total, minute >= {{now:DateTime64(3, 'UTC')}} - INTERVAL {m} MINUTE) AS t{m}"));
        var rows = (await _ch.Query($"SELECT slo, {sums} FROM {_ch.Db}.slo_minutes FINAL WHERE slo IN {{ids:Array(String)}} AND minute >= {{now:DateTime64(3, 'UTC')}} - INTERVAL 30 DAY GROUP BY slo", a, ct)).ToDictionary(r => Str(r, "slo"));
        return all.DistinctBy(x => x.Data).ToDictionary(x => x.Data, x => Windows.Append(x.Days * 1440).Select(m => rows.TryGetValue(x.Data, out var r) ? new Share(Num(r, "g" + m), Num(r, "t" + m)) : default).ToArray());
    }

    public async Task<BurnRate?> Burn(Slo x, CancellationToken ct) => Burn(x.Percent, x.Days, (await Shares([x], ct))[x.Data]);

    /// <summary>
    /// Hızlı: bir saatte bütçenin %2'si. Yavaş: altı saatte %5'i. İkisinde de kısa pencere aynı hızda olmalıdır, böylece sorun bitince uyarı da biter.
    /// </summary>
    /// <param name="s">5 dakika, 30 dakika, 1 saat, 6 saat ve bütün dönem.</param>
    public static BurnRate? Burn(double percent, int days, Share[] s)
    {
        var budget = 1 - percent / 100;
        if (s[4].Total <= 0 || budget <= 0) return null;
        double Rate(Share v) => v.Total > 0 ? v.Bad / v.Total / budget : 0;
        // Hedef düşükse hız hiçbir zaman eşiğe varamaz: isteklerin %80'i kötüyse her durumda yüksek sayılır
        double Limit(double part, double hours) => Math.Min(part * days * 24 / hours, 0.8 / budget);
        const int least = 10; // birkaç istekten oran çıkmaz
        double fast = Limit(0.02, 1), slow = Limit(0.05, 6);
        return new(s[2].Total >= least && Rate(s[2]) >= fast && Rate(s[0]) >= fast, s[3].Total >= least && Rate(s[3]) >= slow && Rate(s[1]) >= slow, Rate(s[2]), Rate(s[3]), (1 - Rate(s[4])) * 100);
    }

    public Task<List<JsonElement>> Series(Slo x, DateTime from, DateTime to, int step, CancellationToken ct) =>
        _ch.Query($"SELECT toStartOfInterval(minute, INTERVAL {step} SECOND) AS t, sum(good) AS g, sum(total) AS n FROM {_ch.Db}.slo_minutes FINAL WHERE slo = {{s:String}} AND minute >= {{from:DateTime64(3, 'UTC')}} AND minute < {{to:DateTime64(3, 'UTC')}} GROUP BY t ORDER BY t LIMIT 5000", new Dictionary<string, object> { ["s"] = x.Data, ["from"] = from, ["to"] = to }, ct);
}
