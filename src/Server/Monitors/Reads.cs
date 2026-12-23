using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Monitors;

/// <param name="State">waiting, ok, running, late, missing, failed, long; yoklamalarda waiting, up, down; ikisinde de paused.</param>
/// <param name="Bad">Şu an bir sorun var.</param>
/// <param name="Since">Beklenen, başarısız olan ya da son yoklanan zaman.</param>
public sealed record MonitorState(string Id, string State, bool Bad, DateTime? Since, double? Ms);

/// <param name="Checks">O günkü yoklamalar ya da işin biten çalışmaları.</param>
public sealed record MonitorDay(DateOnly Day, long Checks, long Failed);

/// <param name="Ended">Boşsa sürüyor.</param>
/// <param name="Problem">Başlangıçtaki neden: iş için missing, failed, long; yoklama için "kod: ayrıntı".</param>
/// <param name="Silenced">Bakım zamanında başlamış.</param>
public sealed record MonitorIncident(string MonitorId, DateTime Started, DateTime? Ended, string Problem, bool Silenced);

/// <summary>
/// İzlenenlerin durumunu başka ekranlara veren okumalar. Yetkiye bakmazlar: hangi kimliklerin sorulacağına çağıran karar verir.
/// Tanımlar <see cref="Watches.All"/> içindedir; önce <see cref="Watches.Fresh"/> çağrılır.
/// </summary>
public sealed partial class CheckStore
{
    /// <summary>Şu anki durum, verilen her tanım için bir kayıt.</summary>
    public async Task<Dictionary<string, MonitorState>> States(IReadOnlyCollection<Watch> all, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var beats = await Last([.. all.Where(x => x.Schedule is not null).Select(x => x.Id)], ct);
        var days = await Day([.. all.Where(x => x.Target is not null).Select(x => x.Id)], ct);
        return all.ToDictionary(x => x.Id, x =>
        {
            if (x.Schedule is not null) { var s = Beats.Evaluate(x, beats.GetValueOrDefault(x.Id), now); return new MonitorState(x.Id, s.State, s.Bad, s.At, null); }
            var u = days.GetValueOrDefault(x.Id);
            return !x.Enabled ? new(x.Id, "paused", false, u?.Ts, null) : u is null ? new(x.Id, "waiting", false, null, null) : new(x.Id, u.Up ? "up" : "down", !u.Up, u.Ts, u.Ms);
        });
    }

    /// <summary>Gün gün (UTC) yoklama ve başarısızlık sayıları, eskiden yeniye. Hiç yoklanmayan gün listede yoktur.</summary>
    public async Task<Dictionary<string, List<MonitorDay>>> Days(IReadOnlyCollection<string> ids, int days, CancellationToken ct) =>
        ids.Count == 0 ? [] : (await _ch.Query($"""
            SELECT monitor, toDate(ts) AS d, count() AS n, countIf(status IN ('down', 'fail')) AS bad FROM {_ch.Db}.checks
            WHERE monitor IN {"{ids:Array(String)}"} AND status != 'start' AND ts >= toStartOfDay(now('UTC')) - INTERVAL {Math.Clamp(days, 1, 400) - 1} DAY GROUP BY monitor, d ORDER BY monitor, d
            """, new Dictionary<string, object> { ["ids"] = ids.ToArray() }, ct)).GroupBy(r => Str(r, "monitor")).ToDictionary(g => g.Key, g => g.Select(r => new MonitorDay(DateOnly.Parse(Str(r, "d"), System.Globalization.CultureInfo.InvariantCulture), (long)Num(r, "n"), (long)Num(r, "bad"))).ToList());

    /// <summary>Kesintiler, yeniden eskiye. Bildirimlerden okunur, o yüzden en çok 90 gün geriye gider. Aralıktan önce açılıp hâlâ süren de listededir.</summary>
    public async Task<List<MonitorIncident>> Incidents(IReadOnlyCollection<string> ids, DateTime since, CancellationToken ct) =>
        ids.Count == 0 ? [] : Pair((await _ch.Query($"""
            SELECT rule, argMax(status, ts) AS last, argMax(JSONExtractString(data, 'problem'), ts) AS problem, argMax(JSONExtractString(data, 'silenced'), ts) AS silenced FROM {_ch.Db}.notices
            WHERE rule IN {"{rules:Array(String)}"} AND ts < {"{since:DateTime64(3, 'UTC')}"} AND status IN ('firing', 'resolved') GROUP BY rule HAVING last = 'firing'
            """, new Dictionary<string, object> { ["rules"] = ids.Select(x => "mon:" + x).ToArray(), ["since"] = since }, ct)).Select(r => (Str(r, "rule")[4..], since, true, Str(r, "problem"), Str(r, "silenced").Length > 0)).Concat((await _ch.Query($"""
            SELECT rule, ts, status, JSONExtractString(data, 'problem') AS problem, JSONExtractString(data, 'silenced') AS silenced FROM {_ch.Db}.notices FINAL
            WHERE rule IN {"{rules:Array(String)}"} AND ts >= {"{since:DateTime64(3, 'UTC')}"} AND status IN ('firing', 'resolved') ORDER BY ts
            """, new Dictionary<string, object> { ["rules"] = ids.Select(x => "mon:" + x).ToArray(), ["since"] = since }, ct)).Select(r => (Str(r, "rule")[4..], Time(r, "ts"), Str(r, "status") == "firing", Str(r, "problem"), Str(r, "silenced").Length > 0))), since);

    /// <summary>Bakımda başlayıp sonra gönderilen uyarı ikinci kez açılmış görünür; tek kesinti sayılır. Başlangıcı aralıktan önceyse aralığın başı yazılır.</summary>
    internal static List<MonitorIncident> Pair(IEnumerable<(string Id, DateTime Ts, bool Firing, string Problem, bool Silenced)> rows, DateTime since)
    {
        var (open, done) = (new Dictionary<string, MonitorIncident>(), new List<MonitorIncident>());
        foreach (var (id, ts, firing, problem, silenced) in rows)
        {
            if (firing) { open.TryAdd(id, new(id, ts, null, problem, silenced)); continue; }
            done.Add((open.Remove(id, out var x) ? x : new(id, since, null, problem, silenced)) with { Ended = ts });
        }

        return [.. done.Concat(open.Values).OrderByDescending(x => x.Started)];
    }
}
