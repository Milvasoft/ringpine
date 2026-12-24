using System.Text.Json;
using LogServer.Query;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Monitors;

/// <summary>Yoklama sonuçları ve işlerden gelen haberler ({db}.checks).</summary>
public sealed partial class CheckStore(ClickHouse ch)
{
    private readonly ClickHouse _ch = ch;

    private static string Row(Watch w, DateTime ts, string status, double ms, int code, string detail, DateTime? cert) =>
        JsonSerializer.Serialize(new { ts = ts.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture), monitor = w.Id, kind = w.Kind, status, ms, code, detail, cert = cert is { } c && c.Year is > 1970 and < 2106 ? new DateTimeOffset(c, TimeSpan.Zero).ToUnixTimeSeconds() : 0, project = w.Project, service = w.Service }, Json.Relaxed);

    private Task Insert(IEnumerable<string> rows, CancellationToken ct) =>
        _ch.Execute($"INSERT INTO {_ch.Db}.checks (ts, monitor, kind, status, ms, code, detail, cert, project, service) FORMAT JSONEachRow\n{string.Join('\n', rows)}", ct, "&async_insert=1&wait_for_async_insert=1");

    public Task Add(Watch w, DateTime ts, string status, int code, string text, CancellationToken ct) => Insert([Row(w, ts, status, 0, code, text, null)], ct);
    public Task Add(IEnumerable<(Watch W, DateTime Ts, Outcome O)> all, CancellationToken ct) => Insert(all.Select(x => Row(x.W, x.Ts, x.O.Up ? "up" : "down", x.O.Ms, x.O.Code, x.O.Error, x.O.Expires)), ct);

    /// <summary>İşlerin son durumu. Sık çalışan işin bütün geçmişi okunmasın diye önce yakın zamana, bulunamayanlar için daha geriye bakılır.</summary>
    public async Task<Dictionary<string, Beat>> Last(IReadOnlyCollection<string> ids, CancellationToken ct, DateTime? since = null)
    {
        var all = new Dictionary<string, Beat>();
        foreach (var from in since is { } x ? [x] : new[] { DateTime.UtcNow.AddDays(-2), DateTime.UtcNow.AddDays(-40), DateTime.UtcNow.AddDays(-401) })
        {
            var left = ids.Where(i => !all.ContainsKey(i)).ToArray();
            if (left.Length == 0) break;
            foreach (var r in await _ch.Query($"""
                SELECT monitor, countIf(status = 'start') AS starts, countIf(status != 'start') AS ends, maxIf(ts, status = 'start') AS started, maxIf(ts, status != 'start') AS ended,
                       argMaxIf(status, ts, status != 'start') AS result, argMaxIf(code, ts, status != 'start') AS last_code, argMaxIf(detail, ts, status != 'start') AS last_detail
                FROM {_ch.Db}.checks WHERE monitor IN {"{ids:Array(String)}"} AND ts >= {"{from:DateTime64(3, 'UTC')}"} GROUP BY monitor
                """, new Dictionary<string, object> { ["ids"] = left, ["from"] = from }, ct))
                all[Str(r, "monitor")] = new(Num(r, "starts") > 0 ? Time(r, "started") : null, Num(r, "ends") > 0 ? Time(r, "ended") : null, Str(r, "result") == "ok", (int)Num(r, "last_code"), Str(r, "last_detail"));
        }

        return all;
    }

    /// <summary>Bellekteki durumu tazeler. Listede olmayan iş (sonradan açılmış ya da eklenmiş) bütün geçmişiyle, öbürleri yalnızca yeni haberleriyle okunur.</summary>
    public async Task Follow(Dictionary<string, Beat> all, IReadOnlyCollection<string> ids, DateTime since, CancellationToken ct)
    {
        var fresh = ids.Where(i => !all.ContainsKey(i)).ToList();
        if (fresh.Count > 0) { var found = await Last(fresh, ct); foreach (var i in fresh) all[i] = found.GetValueOrDefault(i); }
        if (fresh.Count == ids.Count) return;
        foreach (var (id, b) in await Last(ids, ct, since))
        {
            var old = all.GetValueOrDefault(id);
            if (b.Started is { } s) old = old.With("start", s, 0, "");
            if (b.Ended is { } e) old = old.With(b.Ok ? "ok" : "fail", e, b.Code, b.Text);
            all[id] = old;
        }
    }

    public sealed record Uptime(DateTime Ts, bool Up, double Ms, int Code, string Error, DateTime? Expires, long Checks, long Failed, double Avg, DateTime? Good = null);

    /// <summary>Yoklamaların son sonucu ve son bir günün özeti. Good: son başarılı yoklama.</summary>
    public async Task<Dictionary<string, Uptime>> Day(IReadOnlyCollection<string> ids, CancellationToken ct) =>
        ids.Count == 0 ? [] : (await _ch.Query($"""
            SELECT monitor, max(c.ts) AS last, argMax(c.status, c.ts) AS s, argMax(c.ms, c.ts) AS m, argMax(c.code, c.ts) AS k, argMax(c.detail, c.ts) AS d, argMaxIf(c.cert, c.ts, toUnixTimestamp(c.cert) > 0) AS e, count() AS n, countIf(c.status = 'down') AS bad, avgIf(c.ms, c.status = 'up') AS a, maxIf(c.ts, c.status = 'up') AS g
            FROM {_ch.Db}.checks AS c WHERE monitor IN {"{ids:Array(String)}"} AND c.ts >= now() - INTERVAL 1 DAY GROUP BY monitor
            """, new Dictionary<string, object> { ["ids"] = ids.ToArray() }, ct)).ToDictionary(r => Str(r, "monitor"), r => new Uptime(Time(r, "last"), Str(r, "s") == "up", Num(r, "m"), (int)Num(r, "k"), Str(r, "d"), Time(r, "e") is { Year: > 1970 } x ? x : null, (long)Num(r, "n"), (long)Num(r, "bad"), Num(r, "a"), Num(r, "n") > Num(r, "bad") ? Time(r, "g") : null));

    /// <summary>Yanıt süresi ve başarısız yoklamalar, dilim dilim.</summary>
    public Task<List<JsonElement>> Series(string id, DateTime from, DateTime to, int step, CancellationToken ct) =>
        _ch.Query($"SELECT toStartOfInterval(toDateTime(ts), INTERVAL {step} SECOND) AS t, count() AS n, countIf(status = 'down') AS bad, avgIf(ms, status = 'up') AS avg, maxIf(ms, status = 'up') AS max FROM {_ch.Db}.checks WHERE monitor = {{id:String}} AND ts >= {{from:DateTime64(3, 'UTC')}} AND ts < {{to:DateTime64(3, 'UTC')}} GROUP BY t ORDER BY t LIMIT 5000", new Dictionary<string, object> { ["id"] = id, ["from"] = from, ["to"] = to }, ct);

    public Task<List<JsonElement>> Failures(string id, DateTime from, DateTime to, int limit, CancellationToken ct) =>
        _ch.Query($"SELECT ts, code, detail, ms FROM {_ch.Db}.checks WHERE monitor = {{id:String}} AND status = 'down' AND ts >= {{from:DateTime64(3, 'UTC')}} AND ts < {{to:DateTime64(3, 'UTC')}} ORDER BY ts DESC LIMIT {limit}", new Dictionary<string, object> { ["id"] = id, ["from"] = from, ["to"] = to }, ct);

    /// <summary>Verilen anlardan bugüne toplamlar. Başlangıçlar listedeki şeritlerle aynı olursa iki ekrandaki yüzdeler birbirini tutar.</summary>
    public async Task<Slice[]> Totals(string id, DateTime[] from, CancellationToken ct)
    {
        var args = new Dictionary<string, object> { ["id"] = id, ["min"] = from.Min() };
        for (var i = 0; i < from.Length; i++) args[$"f{i}"] = from[i];
        var columns = from.Select((_, i) => { var since = $"ts >= {{f{i}:DateTime64(3, 'UTC')}}"; return $"countIf({since}) AS n{i}, countIf({since} AND status = 'down') AS bad{i}, sumIf(ms, {since} AND status = 'up') AS total{i}, maxIf(ms, {since} AND status = 'up') AS slowest{i}"; });
        var r = (await _ch.Query($"SELECT {string.Join(", ", columns)} FROM {_ch.Db}.checks WHERE monitor = {{id:String}} AND ts >= {{min:DateTime64(3, 'UTC')}}", args, ct)).First();
        return [.. from.Select((_, i) => new Slice((long)Num(r, $"n{i}"), (long)Num(r, $"bad{i}"), Num(r, $"total{i}"), Num(r, $"slowest{i}")))];
    }

    /// <summary>Art arda aynı sonuçlar tek satırda, yeniden eskiye.</summary>
    public async Task<List<Outages.Stretch>> Stretches(string id, DateTime from, DateTime to, int limit, CancellationToken ct) =>
        [.. (await _ch.Query($"""
            SELECT s, min(ts) AS a, max(ts) AS b, count() AS n, argMin(code, ts) AS k, argMin(detail, ts) AS d FROM (
              SELECT ts, status AS s, code, detail, sum(turn) OVER (ORDER BY ts ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS part FROM (
                SELECT ts, toString(status) AS status, code, detail, status != lagInFrame(status) OVER (ORDER BY ts ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) AS turn
                FROM {_ch.Db}.checks WHERE monitor = {"{id:String}"} AND ts >= {"{from:DateTime64(3, 'UTC')}"} AND ts < {"{to:DateTime64(3, 'UTC')}"}))
            GROUP BY part, s ORDER BY a DESC LIMIT {limit}
            """, new Dictionary<string, object> { ["id"] = id, ["from"] = from, ["to"] = to }, ct)).Select(r => new Outages.Stretch(Str(r, "s") == "up", Time(r, "a"), Time(r, "b"), (long)Num(r, "n"), (int)Num(r, "k"), Str(r, "d")))];

    public async Task<List<Run>> Runs(string id, int limit, CancellationToken ct) =>
        Beats.Runs((await _ch.Query($"SELECT ts, status, code, detail FROM {_ch.Db}.checks WHERE monitor = {{id:String}} ORDER BY ts DESC LIMIT {limit * 2}", new Dictionary<string, object> { ["id"] = id }, ct)).Reverse<JsonElement>().Select(r => (Time(r, "ts"), Str(r, "status"), (int)Num(r, "code"), Str(r, "detail")))).Take(limit).ToList();
}
