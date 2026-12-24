using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using LogServer.Query;
using LogServer.Storage;

namespace LogServer.Ingest;

/// <summary>
/// Anahtar başına kullanım ve kota. Sayılar bellekte birikir, 10 saniyede bir veritabanına yazılır ve bütün sunucuların toplamı geri okunur:
/// günlük kota sunucu sayısından bağımsızdır. Dakikalık sınır her sunucuda ayrı uygulanır.
/// </summary>
public sealed class Usage(ClickHouse ch, Bootstrap boot, ILogger<Usage> log) : BackgroundService
{
    private sealed class Count { public long Lines, Bytes, Saving, Minute, InMinute; public string Project = ""; }

    private readonly ClickHouse _ch = ch;
    private readonly Bootstrap _boot = boot;
    private readonly ILogger<Usage> _log = log;
    private readonly ConcurrentDictionary<string, Count> _new = new();
    private volatile Dictionary<string, long> _bytes = [];
    private DateTime _day = DateTime.UtcNow.Date;
    /// <summary>Kotası dolan anahtarlar; uyarı denetleyicisi buradan okur.</summary>
    public ConcurrentQueue<(IngestKey Key, string Limit)> Full { get; } = new();
    private readonly ConcurrentDictionary<string, DateTime> _told = new();

    public void Add(IngestKey k, int lines, long bytes)
    {
        var c = _new.GetOrAdd(k.Id, _ => new());
        c.Project = k.Project;
        Interlocked.Add(ref c.Lines, lines);
        Interlocked.Add(ref c.Bytes, bytes);
        if (k.PerMinute == 0) return;
        lock (c) { var m = Environment.TickCount64 / 60_000; if (c.Minute != m) { c.Minute = m; c.InMinute = 0; } c.InMinute += lines; }
    }

    /// <summary>Kota dolmuşsa nedenini ve kaç saniye sonra yeniden denenmesi gerektiğini döndürür.</summary>
    public (string Why, int Retry)? Refuse(IngestKey k)
    {
        if (k is { PerMinute: 0, DailyMb: 0 }) return null;
        var c = _new.GetValueOrDefault(k.Id);
        if (k.PerMinute > 0 && c is not null)
            lock (c) if (c.Minute == Environment.TickCount64 / 60_000 && c.InMinute >= k.PerMinute) { Tell(k, "minute", TimeSpan.FromHours(1)); return ($"this key may send {k.PerMinute} lines per minute", 60 - (int)(Environment.TickCount64 / 1000 % 60)); }
        if (k.DailyMb > 0 && Today(k.Id) >= (long)k.DailyMb << 20) { Tell(k, "day", TimeSpan.FromHours(20)); return ($"this key may send {k.DailyMb} MB per day (UTC)", 300); }
        return null;
    }

    private void Tell(IngestKey k, string limit, TimeSpan quiet)
    {
        var now = DateTime.UtcNow;
        if (_told.TryGetValue(k.Id + limit, out var t) && now - t < quiet) return;
        _told[k.Id + limit] = now;
        Full.Enqueue((k, limit));
    }

    public long Today(string key) => (DateTime.UtcNow.Date == _day ? _bytes.GetValueOrDefault(key) : 0) + (_new.TryGetValue(key, out var c) ? Interlocked.Read(ref c.Bytes) + Interlocked.Read(ref c.Saving) : 0);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            await _boot.SchemaReady.WaitAsync(stop);
            while (true)
            {
                await Sync(stop);
                await Task.Delay(TimeSpan.FromSeconds(10), stop);
            }
        }
        catch (OperationCanceledException) { }
    }

    public override async Task StopAsync(CancellationToken ct) { await base.StopAsync(ct); await Sync(ct); }

    private async Task Sync(CancellationToken ct)
    {
        var taken = new List<(Count C, long Lines, long Bytes)>();
        try
        {
            var today = DateTime.UtcNow.Date;
            var sb = new StringBuilder();
            foreach (var (key, c) in _new)
            {
                var (lines, bytes) = (Interlocked.Exchange(ref c.Lines, 0), Interlocked.Exchange(ref c.Bytes, 0));
                // Yazılmakta olan sayı toplam geri okunana kadar burada durur; yoksa dolmuş kota o arada açılırdı
                Interlocked.Exchange(ref c.Saving, bytes);
                if (lines == 0 && bytes == 0) continue;
                taken.Add((c, lines, bytes));
                sb.Append(System.Text.Json.JsonSerializer.Serialize(new { day = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), key, project = c.Project, lines, bytes }, Json.Relaxed)).Append('\n');
            }

            if (sb.Length > 0) await _ch.Execute($"INSERT INTO {_ch.Db}.usage (day, key, project, lines, bytes) FORMAT JSONEachRow\n{sb}", ct);
            taken.Clear();
            var rows = await _ch.Query($"SELECT key, sum(bytes) AS b FROM {_ch.Db}.usage WHERE day = toDate({{d:String}}) GROUP BY key", new Dictionary<string, object> { ["d"] = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }, ct);
            var saved = rows.ToDictionary(r => LogQueries.Str(r, "key"), r => (long)LogQueries.Num(r, "b"));
            Saved();
            _bytes = saved;
            _day = today;
        }
        catch (Exception e) when (e is ClickHouseException or HttpRequestException or TaskCanceledException)
        {
            // Yazılamayan sayı geri konur; bir sonraki turda gider
            Saved();
            foreach (var (c, lines, bytes) in taken) { Interlocked.Add(ref c.Lines, lines); Interlocked.Add(ref c.Bytes, bytes); }
            if (!ct.IsCancellationRequested) _log.LogWarning("Usage was not saved, will retry: {Error}", e.Message.Split('\n')[0]);
        }

        void Saved() { foreach (var (_, c) in _new) Interlocked.Exchange(ref c.Saving, 0); }
    }

    /// <summary>Son 30 günün toplamı, anahtar başına.</summary>
    public async Task<Dictionary<string, (long Lines, long Bytes)>> Month(CancellationToken ct) =>
        (await _ch.Query($"SELECT key, sum(lines) AS l, sum(bytes) AS b FROM {_ch.Db}.usage WHERE day > today() - 30 GROUP BY key", null, ct)).ToDictionary(r => LogQueries.Str(r, "key"), r => ((long)LogQueries.Num(r, "l"), (long)LogQueries.Num(r, "b")));
}
