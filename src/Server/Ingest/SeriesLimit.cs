using System.Collections.Concurrent;
using System.IO.Hashing;
using System.Text;
using LogServer.Query;
using LogServer.Storage;

namespace LogServer.Ingest;

/// <summary>Bir isteğin ölçümlerini süzer: günün sınırı dolmuşsa yeni seri yazılmaz, bilinen seriler yazılmaya devam eder.</summary>
public sealed class SeriesGate(SeriesLimit all, int most)
{
    public bool Pass(string project, string name, string service, string env, string host, Dictionary<string, string> labels) => all.Pass(project, SeriesLimit.Id(name, service, env, host, labels), most);
}

/// <summary>
/// Proje başına günde en çok kaç ayrı ölçüm serisi yazılabileceği. Etikete her istekte değişen bir değer (kimlik gibi) konunca seri sayısı patlar
/// ve bütün sorgular yavaşlar. Günün serileri açılışta veritabanından okunur, böylece yeniden başlamak sınırı sıfırlamaz. Her sunucu kendi gördüklerini sayar.
/// </summary>
public sealed class SeriesLimit(ClickHouse ch, IngestStats stats, ILogger<SeriesLimit> log)
{
    private readonly ClickHouse _ch = ch;
    private readonly IngestStats _stats = stats;
    private readonly ILogger<SeriesLimit> _log = log;
    private readonly SemaphoreSlim _one = new(1);
    private volatile Day? _day;

    private sealed class Day(DateTime date) { public readonly DateTime Date = date; public readonly ConcurrentDictionary<string, Seen> Projects = new(); }
    private sealed class Seen { public readonly HashSet<ulong> Ids = []; public bool Told; }

    public async Task<SeriesGate> Gate(int most, CancellationToken ct)
    {
        var today = DateTime.UtcNow.Date;
        if (_day?.Date != today)
        {
            await _one.WaitAsync(ct);
            try { if (_day?.Date != today) _day = await Load(today, _day is null, ct); }
            finally { _one.Release(); }
        }
        return new(this, most);
    }

    private async Task<Day> Load(DateTime today, bool started, CancellationToken ct)
    {
        var day = new Day(today);
        if (!started) return day; // gün değişti: sayım sıfırdan
        var rows = await _ch.Query($"SELECT project, toString(xxHash64(arrayStringConcat(arrayConcat([name, service, env, host], arraySort(arrayMap((k, v) -> k || '=' || v, mapKeys(attrs), mapValues(attrs)))), '\\n'))) AS id FROM {_ch.Db}.metrics WHERE ts >= {{d:DateTime64(3, 'UTC')}} GROUP BY project, id LIMIT 2000000", new Dictionary<string, object> { ["d"] = today }, ct, seconds: 60);
        foreach (var r in rows) day.Projects.GetOrAdd(LogQueries.Str(r, "project"), _ => new()).Ids.Add(ulong.Parse(LogQueries.Str(r, "id"), System.Globalization.CultureInfo.InvariantCulture));
        return day;
    }

    internal static ulong Id(string name, string service, string env, string host, Dictionary<string, string> labels) =>
        XxHash64.HashToUInt64(Encoding.UTF8.GetBytes(string.Join('\n', new[] { name, service, env, host }.Concat(labels.Select(x => (Bytes: Encoding.UTF8.GetBytes(x.Key + "=" + x.Value), Text: x.Key + "=" + x.Value)).Order(Comparer<(byte[] Bytes, string Text)>.Create((a, b) => a.Bytes.AsSpan().SequenceCompareTo(b.Bytes))).Select(x => x.Text)))));

    internal bool Pass(string project, ulong id, int most)
    {
        var seen = _day!.Projects.GetOrAdd(project, _ => new());
        lock (seen)
        {
            if (seen.Ids.Contains(id)) return true;
            if (seen.Ids.Count < most) { seen.Ids.Add(id); return true; }
            if (!seen.Told) { seen.Told = true; _log.LogWarning("Project {Project} reached its limit of {Max} metric series today; new series are not stored until midnight UTC", LogServer.Access.Project.Shown(project), most); }
        }
        Interlocked.Increment(ref _stats.RejectedSeries);
        return false;
    }
}
