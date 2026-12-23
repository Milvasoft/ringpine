using System.Net;
using LogServer.Storage;

namespace LogServer.Ingest;

/// <summary>Kapanan kuyruk dosyalarını veritabanına taşır. Başarısızlıkta bekleyip yeniden dener; dosya ancak yazıldıktan sonra silinir.</summary>
public sealed class Shipper(DiskQueue queue, SpanQueue spans, ClickHouse ch, Settings settings, IngestStats stats, Bootstrap boot, ILogger<Shipper> log) : BackgroundService
{
    private readonly DiskQueue _queue = queue, _spans = spans.Queue;
    private readonly ClickHouse _ch = ch;
    private readonly Settings _s = settings;
    private readonly IngestStats _stats = stats;
    private readonly Bootstrap _boot = boot;
    private readonly ILogger<Shipper> _log = log;

    protected override Task ExecuteAsync(CancellationToken stop) => Task.WhenAll(Enumerable.Range(0, _s.Shippers).Select(_ => Task.Run(() => Loop(_queue, "logs", RowWriter.Columns, stop), stop)).Append(Task.Run(() => Loop(_spans, "spans", _ => SpanQueue.Columns, stop), stop)));

    private async Task Loop(DiskQueue queue, string table, Func<string, string> columns, CancellationToken stop)
    {
        try
        {
            await _boot.SchemaReady.WaitAsync(stop);
            await foreach (var seg in queue.Sealed.ReadAllAsync(stop)) await Ship(queue, table, columns(seg.Format), seg, stop);
        }
        catch (OperationCanceledException) { }
    }

    private async Task Ship(DiskQueue queue, string table, string columns, DiskQueue.Segment seg, CancellationToken stop)
    {
        // Parti hep aynı parçaya yeniden gider, çünkü tekrarı ancak orası tanır; yalnızca hiç gitmediği kesinse parça değişir
        var key = queue.NodeId + seg.Name;
        var (shard, maybe) = (_ch.Pick(key), false);
        for (var attempt = 0; ; attempt++)
        {
            while (_boot.Paused) await Task.Delay(500, stop);
            try
            {
                await _ch.Insert(table, columns, () => new SegmentContent(seg.Path), queue.NodeId + ":" + seg.Name, shard, stop);
                queue.Complete(seg);
                if (queue == _queue) Interlocked.Add(ref _stats.Shipped, seg.Rows);
                _stats.LastShipped = DateTime.UtcNow;
                return;
            }
            catch (ClickHouseException e) when (e.Permanent)
            {
                _log.LogError(e, "Database rejected a batch of {Rows} rows; moved to {Dir}", seg.Rows, queue.RejectedDir);
                Interlocked.Add(ref _stats.RejectedByDb, seg.Rows);
                _stats.LastShipError = e.Message;
                queue.Reject(seg);
                return;
            }
            catch (Exception e) when (e is HttpRequestException or ClickHouseException or IOException or TaskCanceledException && !stop.IsCancellationRequested)
            {
                maybe |= !ClickHouse.NeverSent(e);
                if (!maybe) shard = _ch.Pick(key);
                Interlocked.Increment(ref _stats.ShipErrors);
                _stats.LastShipError = e.Message;
                if (attempt % 10 == 0) _log.LogWarning("Database write failed, will retry: {Error}", e.Message.Split('\n')[0]);
                await Task.Delay(Math.Min(15_000, 250 << Math.Min(attempt, 6)) + Random.Shared.Next(250), stop);
            }
        }
    }

    private sealed class SegmentContent(string path) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) { foreach (var (data, _, _) in DiskQueue.Read(path)) await stream.WriteAsync(data); }
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }
}

/// <summary>Veritabanı hazır olana kadar dener: tabloları kurar, anahtarları yükler, sonra düzenli tazeler.</summary>
public sealed class Bootstrap(ClickHouse ch, MetaStore meta, Settings settings, ILogger<Bootstrap> log) : BackgroundService
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ClickHouse _ch = ch;
    private readonly MetaStore _meta = meta;
    private readonly Settings _s = settings;
    private readonly ILogger<Bootstrap> _log = log;

    public Task SchemaReady => _ready.Task;
    public bool DatabaseUp { get; private set; }
    public bool Paused => _meta.Paused;
    /// <summary>Arka plan işleri yalnızca bu doğruyken veritabanına dokunur.</summary>
    public bool Works => DatabaseUp && !_meta.Paused;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        _meta.LoadCache();
        var repair = false;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                if (!_ready.Task.IsCompleted) { await Schema.Apply(_ch, _s, stop); _log.LogInformation("Database schema is ready"); }
                // Boş diskle geri gelen bir kopyanın tabloları yeniden kurulur, verisini diğer kopyadan alır
                // Onarım yarıda kalırsa bitene kadar yinelenir; geri yükleme sürerken tablolara dokunulmaz
                repair |= await _ch.Watch(() => Paused, stop);
                if (repair && !Paused) { await Schema.Apply(_ch, _s, stop); repair = false; }
                await _meta.Refresh(stop);
                DatabaseUp = true;
                _ready.TrySetResult();
                await Task.Delay(5000, stop);
            }
            catch (Exception e) when (e is HttpRequestException or ClickHouseException or IOException or TaskCanceledException)
            {
                if (stop.IsCancellationRequested) return;
                if (DatabaseUp || !_ready.Task.IsCompleted) _log.LogWarning("Database is not reachable: {Error}", e.Message.Split('\n')[0]);
                DatabaseUp = false;
                await Task.Delay(2000, stop).ContinueWith(_ => { }, CancellationToken.None);
            }
        }
    }
}
