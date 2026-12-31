using System.Buffers.Binary;
using System.IO.Hashing;
using System.Threading.Channels;
using Microsoft.Win32.SafeHandles;

namespace LogServer.Ingest;

/// <summary>Kuyruk veya disk dolu: istemci beklemeli ve yeniden denemeli (503).</summary>
public sealed class QueueFullException(string message) : Exception(message);

/// <summary>Loglara şu sıralar bakan var mı? Kimse bakmıyorken satırlar daha büyük partilerle yazılır; veritabanı boşuna çalışmaz.</summary>
public sealed class Readers
{
    private const int Stays = 60_000;
    private long _until = long.MinValue;
    public void Seen() => Interlocked.Exchange(ref _until, Environment.TickCount64 + Stays);
    public bool Here => Environment.TickCount64 < Interlocked.Read(ref _until);
}

/// <summary>
/// Kalıcı giriş kuyruğu. <see cref="AppendAsync"/> yalnızca veri diske indikten (fsync) sonra tamamlanır; onay sözü buna dayanır.
/// Aynı anda gelen istekler tek fsync'i paylaşır. Kapanan her dosya veritabanına tek parti olarak gider ve başarıyla yazılınca silinir.
/// </summary>
public sealed class DiskQueue : IAsyncDisposable
{
    public sealed record Segment(string Path, long Bytes, int Rows, UInt128[] Batches, bool Recovered = false)
    {
        public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
        /// <summary>Satırların biçimi; 0.3'ten önceki dosyaların adında yoktur.</summary>
        public string Format => Name.Contains('.') ? Name[(Name.IndexOf('.') + 1)..] : "";
    }

    private sealed record Item(ReadOnlyMemory<byte> Data, int Rows, UInt128 Batch, TaskCompletionSource Done);

    private const int Header = 28; // uzunluk, satır sayısı, crc32, parti kimliği (yoksa sıfır)
    private readonly BatchMemory _batches;
    private readonly string _dir;
    private readonly Settings _s;
    private readonly ILogger _log;
    private readonly Readers? _readers;
    private readonly Channel<Item> _in = Channel.CreateBounded<Item>(new BoundedChannelOptions(4096) { SingleReader = true });
    private readonly Channel<Segment> _sealed = Channel.CreateUnbounded<Segment>();
    private readonly Task _writer;
    private long _bytes, _rows, _pendingBytes;
    private long _freeCheckedAt;
    private bool _diskLow;
    private Exception? _fault;
    private int _seq;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _waiting = new();

    public string NodeId { get; }
    public bool Failed => _fault is not null;
    public long Bytes => Interlocked.Read(ref _bytes);
    public long Rows => Interlocked.Read(ref _rows);
    public int RecoveredRows { get; }
    public ChannelReader<Segment> Sealed => _sealed.Reader;
    public string RejectedDir => Path.Combine(_dir, "rejected");

    private readonly string _format;
    public DiskQueue(Settings settings, ILogger<DiskQueue> log, Readers? readers = null) : this(settings, log, "queue", RowWriter.Format, readers) { }

    public DiskQueue(Settings settings, ILogger<DiskQueue> log, string folder, string format, Readers? readers = null)
    {
        _readers = readers;
        _format = format;
        _s = settings;
        _log = log;
        _dir = Path.Combine(settings.DataDir, folder);
        Directory.CreateDirectory(_dir);
        var idFile = Path.Combine(_dir, "node-id");
        if (!File.Exists(idFile)) File.WriteAllText(idFile, Guid.NewGuid().ToString("N")[..12]);
        NodeId = File.ReadAllText(idFile).Trim();
        _batches = new(_dir);
        foreach (var f in Directory.GetFiles(_dir, "*.wal").Order(StringComparer.Ordinal))
        {
            var rows = 0;
            var ids = new List<UInt128>();
            foreach (var r in Read(f)) { rows += r.Rows; if (r.Batch != 0) { ids.Add(r.Batch); _batches.Known(r.Batch); } }
            var len = new FileInfo(f).Length;
            if (rows == 0) { File.Delete(f); continue; }
            RecoveredRows += rows;
            _bytes += len; _rows += rows;
            _waiting[f] = 0;
            _sealed.Writer.TryWrite(new(f, len, rows, [.. ids], Recovered: true));
        }

        if (RecoveredRows > 0) _log.LogInformation("Recovered {Rows} queued rows from disk", RecoveredRows);
        _writer = Task.Factory.StartNew(WriteLoop, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
    }

    /// <summary>Şu ana kadar alınmış satırların veritabanına yazılmasını bekler. Süre yetmezse false.</summary>
    public async Task<bool> Settle(TimeSpan most, CancellationToken ct)
    {
        _readers?.Seen();
        var files = _waiting.Keys.ToArray();
        for (var until = Environment.TickCount64 + (long)most.TotalMilliseconds; files.Any(_waiting.ContainsKey); await Task.Delay(50, ct))
            if (Environment.TickCount64 > until) return false;
        return true;
    }

    /// <summary>Kuyruğun yeni veri kabul edip edemeyeceğini söyler; edemezse nedenini döndürür.</summary>
    public string? Full(long incoming)
    {
        if (_fault is not null) return "queue writer failed: " + _fault.Message;
        if (Bytes + Interlocked.Read(ref _pendingBytes) + incoming > _s.QueueMaxBytes) return "ingest queue is full";
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _freeCheckedAt) > 1000)
        {
            Interlocked.Exchange(ref _freeCheckedAt, now);
            try { _diskLow = new DriveInfo(Path.GetFullPath(_dir)).AvailableFreeSpace < _s.MinFreeDiskBytes; } catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { _diskLow = false; }
        }

        return _diskLow ? "disk is almost full" : null;
    }

    /// <summary>Partiyi yazar. Aynı kimlikle daha önce alınmış parti yeniden yazılmaz; o zaman false döner.</summary>
    public async Task<bool> AppendAsync(ReadOnlyMemory<byte> data, int rows, UInt128 batch, CancellationToken ct)
    {
        if (batch == 0) { await Append(data, rows, batch, ct); return true; }
        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_batches.Begin(batch, mine.Task) is { } earlier) { await earlier.WaitAsync(ct); return false; }
        try { await Append(data, rows, batch, ct); _batches.End(batch, saved: true); mine.SetResult(); return true; }
        catch (Exception e)
        {
            _batches.End(batch, saved: false);
            mine.SetException(e is OperationCanceledException ? new QueueFullException("the first copy of this batch was cancelled") : e);
            _ = mine.Task.Exception; // bekleyen yoksa gözlenmemiş hata sayılmasın
            throw;
        }
    }

    private async Task Append(ReadOnlyMemory<byte> data, int rows, UInt128 batch, CancellationToken ct)
    {
        if (Full(data.Length) is { } why) throw new QueueFullException(why);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Add(ref _pendingBytes, data.Length);
        try
        {
            await _in.Writer.WriteAsync(new(data, rows, batch, done), ct);
            // Kuyruğa girdikten sonra iptal edilmez: tampon yazıcı işini bitirmeden geri verilemez
            await done.Task;
        }
        finally { Interlocked.Add(ref _pendingBytes, -data.Length); }
    }

    /// <summary>Bundan küçük dosya az trafik sayılır; bekletilince parti büyür, veritabanı daha az birleştirme yapar.</summary>
    private const int Little = 1 << 20;

    /// <summary>Açık dosyanın en çok ne kadar bekleyeceği. Biri bakmaya başlayınca kısalır.</summary>
    private int Hold(long length) => _s.FlushQuietMs > _s.FlushMs && length < Little && _readers?.Here != true ? _s.FlushQuietMs : _s.FlushMs;

    private async Task WriteLoop()
    {
        SafeFileHandle? file = null;
        var path = "";
        var rows = 0;
        long opened = 0, length = 0; // length: diske indiği bilinen kısım
        var batch = new List<Item>();
        var ids = new List<UInt128>();
        var parts = new List<ReadOnlyMemory<byte>>();
        void Seal()
        {
            if (file is null) return;
            var seg = new Segment(path, length, rows, [.. ids]);
            file.Dispose();
            file = null; rows = 0; ids.Clear();
            _sealed.Writer.TryWrite(seg);
        }

        try
        {
            while (true)
            {
                if (batch.Count == 0 && !_in.Reader.TryPeek(out _))
                {
                    // Açık dosya varsa süresi dolana kadar beklenir; yoksa veri gelene kadar uyunur
                    var wait = _in.Reader.WaitToReadAsync().AsTask();
                    while (file is not null && !wait.IsCompleted)
                    {
                        var left = Hold(length) - (Environment.TickCount64 - opened);
                        if (left <= 0) Seal();
                        else await Task.WhenAny(wait, Task.Delay((int)Math.Min(left, Math.Max(1, _s.FlushMs)))); // arada bakan biri çıkmış olabilir
                    }

                    if (!await wait) break;
                }

                long size = 0;
                while (size < 8 << 20 && _in.Reader.TryRead(out var it)) { batch.Add(it); size += it.Data.Length; }
                try
                {
                    if (file is null)
                    {
                        path = Path.Combine(_dir, $"{DateTime.UtcNow:yyyyMMddHHmmssfff}-{_seq++ % 1_000_000:D6}.{_format}.wal");
                        file = File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                        _waiting[path] = 0;
                        length = 0;
                        opened = Environment.TickCount64;
                    }

                    parts.Clear();
                    long added = 0;
                    foreach (var b in batch)
                    {
                        var header = new byte[Header];
                        BinaryPrimitives.WriteInt32LittleEndian(header, b.Data.Length);
                        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), b.Rows);
                        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), Crc32.HashToUInt32(b.Data.Span));
                        BinaryPrimitives.WriteUInt128LittleEndian(header.AsSpan(12), b.Batch);
                        parts.Add(header); parts.Add(b.Data);
                        added += Header + b.Data.Length;
                    }

                    var began = System.Diagnostics.Stopwatch.GetTimestamp();
                    RandomAccess.Write(file, parts, length);
                    RandomAccess.FlushToDisk(file);
                    Storage.Timing.Flush.Since(began);
                    length += added;
                    Interlocked.Add(ref _bytes, added);
                    foreach (var b in batch) { rows += b.Rows; Interlocked.Add(ref _rows, b.Rows); if (b.Batch != 0) ids.Add(b.Batch); }
                    foreach (var b in batch) b.Done.TrySetResult();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Yazılamadı: onay verilmez. Dosya son sağlam kayda kısaltılır; böylece yer de açılır. Yazıcı durmaz, yer açılınca sürer.
                    _log.LogError(e, "Queue write failed");
                    foreach (var b in batch) b.Done.TrySetException(new QueueFullException("disk write failed: " + e.Message));
                    try { if (file is not null) RandomAccess.SetLength(file, length); } catch (IOException) { } // olmazsa yarım kayıt okurken atlanır
                    if (rows > 0) Seal(); else if (file is not null) { file.Dispose(); file = null; try { File.Delete(path); } catch (IOException) { } }
                    await Task.Delay(200);
                }

                batch.Clear();
                if (file is not null && (length >= _s.SegmentBytes || Environment.TickCount64 - opened >= Hold(length))) Seal();
            }

            Seal();
        }
        catch (Exception e)
        {
            _fault = e;
            _log.LogCritical(e, "Queue writer stopped");
            foreach (var b in batch) b.Done.TrySetException(e);
            while (_in.Reader.TryRead(out var it)) it.Done.TrySetException(e);
        }
        finally { _sealed.Writer.TryComplete(); }
    }

    /// <summary>Bir dosyadaki sağlam kayıtları okur. Çökme anında yarım kalan son kayıt zaten onaylanmamıştır, atlanır.</summary>
    public static IEnumerable<(byte[] Data, int Rows, UInt128 Batch)> Read(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
        var h = new byte[Header];
        while (f.ReadAtLeast(h, Header, throwOnEndOfStream: false) == Header)
        {
            var len = BinaryPrimitives.ReadInt32LittleEndian(h);
            var rows = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(4));
            if (len <= 0 || rows <= 0 || len > f.Length - f.Position) yield break;
            var data = new byte[len];
            f.ReadExactly(data);
            if (Crc32.HashToUInt32(data) != BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(8))) yield break;
            yield return (data, rows, BinaryPrimitives.ReadUInt128LittleEndian(h.AsSpan(12)));
        }
    }

    public void Complete(Segment s)
    {
        _batches.Keep(s); // önce kimlikler yazılır, sonra veri silinir: arada çökerse parti yine tanınır
        File.Delete(s.Path);
        _waiting.TryRemove(s.Path, out _);
        Interlocked.Add(ref _bytes, -s.Bytes);
        Interlocked.Add(ref _rows, -s.Rows);
    }

    /// <summary>Veritabanının kalıcı olarak reddettiği partiyi silmez, incelenmek üzere kenara koyar.</summary>
    public void Reject(Segment s)
    {
        Directory.CreateDirectory(RejectedDir);
        File.Move(s.Path, Path.Combine(RejectedDir, Path.GetFileName(s.Path)), overwrite: true);
        _waiting.TryRemove(s.Path, out _);
        Interlocked.Add(ref _bytes, -s.Bytes);
        Interlocked.Add(ref _rows, -s.Rows);
    }

    public void Requeue(Segment s) => _sealed.Writer.TryWrite(s);

    public async ValueTask DisposeAsync()
    {
        _in.Writer.TryComplete();
        await _writer;
    }
}

/// <summary>
/// Son 10–20 dakikada alınan partilerin kimlikleri. Cevabı yolda kaybolan istemci aynı partiyi yeniden yollar; ikinci kopya buradan tanınır.
/// Kimlikler veriyle birlikte kuyruk dosyasında, veri taşındıktan sonra da küçük bir .ids dosyasında durur; sunucu çökse de unutulmaz.
/// </summary>
public sealed class BatchMemory
{
    private static readonly TimeSpan Turn = TimeSpan.FromMinutes(10);
    private readonly string _dir;
    private readonly Lock _lock = new();
    private readonly Dictionary<UInt128, Task> _pending = [];
    private HashSet<UInt128> _new = [], _old = [];
    private long _turnedAt = Environment.TickCount64;

    public BatchMemory(string dir)
    {
        _dir = dir;
        foreach (var f in Directory.GetFiles(dir, "*.ids"))
        {
            var b = File.ReadAllBytes(f);
            for (var i = 0; i + 16 <= b.Length; i += 16) _new.Add(BinaryPrimitives.ReadUInt128LittleEndian(b.AsSpan(i)));
        }
    }

    public void Known(UInt128 id) { lock (_lock) _new.Add(id); }

    /// <summary>Parti ilk kez geliyorsa null; yazılmışsa bitmiş, yazılıyorsa süren işi döndürür.</summary>
    public Task? Begin(UInt128 id, Task mine)
    {
        lock (_lock)
        {
            if (_new.Contains(id) || _old.Contains(id)) return Task.CompletedTask;
            return _pending.TryAdd(id, mine) ? null : _pending[id];
        }
    }

    public void End(UInt128 id, bool saved) { lock (_lock) { _pending.Remove(id); if (saved) _new.Add(id); } }

    public void Keep(DiskQueue.Segment s)
    {
        if (s.Batches.Length > 0)
        {
            var b = new byte[s.Batches.Length * 16];
            for (var i = 0; i < s.Batches.Length; i++) BinaryPrimitives.WriteUInt128LittleEndian(b.AsSpan(i * 16), s.Batches[i]);
            var file = Path.ChangeExtension(s.Path, ".ids");
            // Disk doluysa kimlikler yalnızca bellekte kalır; yer açacak olan silme işlemi bunun yüzünden durmamalı
            try { File.WriteAllBytes(file, b); } catch (IOException) { try { File.Delete(file); } catch (IOException) { } }
        }

        lock (_lock)
        {
            if (Environment.TickCount64 - _turnedAt < Turn.TotalMilliseconds) return;
            _turnedAt = Environment.TickCount64;
            (_old, _new) = (_new, []);
        }

        foreach (var f in Directory.GetFiles(_dir, "*.ids")) if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow - 2 * Turn) File.Delete(f);
    }
}
