using System.Buffers;
using System.Security.Cryptography;
using LogServer.Storage;

namespace LogServer.Ingest;

/// <summary>Sayaçlar: kabul edilen, reddedilen, bozuk, maskelenen. Hepsi arayüzde görünür; sessiz kayıp olmaz.</summary>
public sealed class IngestStats
{
    public long Accepted, AcceptedBytes, RejectedBusy, RejectedBad, RejectedAuth, RejectedQuota, RejectedSeries, Truncated, ClockSkew, Shipped, Spans, ShipErrors, RejectedByDb, Repeated;
    public string LastShipError = "";
    public DateTime LastShipped = DateTime.MinValue;
    public readonly DateTime Started = DateTime.UtcNow;
}

/// <summary>Ayrıştırılmış kayıtları maskeler, kalıba bağlar ve diske yazar. Dönüş, kaydın kalıcı olduğu anlamına gelir.</summary>
public sealed class Pipeline(DiskQueue queue, SpanQueue spans, Settings settings, MetaStore meta, IngestStats stats, Usage usage, LogServer.Processing.Processor processor)
{
    private readonly LogServer.Processing.Processor _processor = processor;
    private readonly DiskQueue _queue = queue, _spans = spans.Queue;
    private readonly Settings _s = settings;
    private readonly MetaStore _meta = meta;
    private readonly IngestStats _stats = stats;
    private readonly Usage _usage = usage;
    private readonly PatternLimiter _limiter = new(settings.PatternsPerService);
    private readonly ulong _node = (ulong)RandomNumberGenerator.GetInt32(1 << 10);
    private long _seq;
    private long _inFlight;
    private Masker? _masker;

    public long PatternOverflow => _limiter.Overflow;
    public long Masked => _masker?.MaskedCount ?? 0;
    public Masker Masker => _masker ??= new(_meta.MaskKeyBytes, _s.MaskPersonal);

    /// <summary>İstek gövdesi okunmadan önce yer ayırır; yer yoksa istemci beklemeye yönlendirilir.</summary>
    public bool TryReserve(long bytes)
    {
        if (Interlocked.Add(ref _inFlight, bytes) <= _s.MaxInFlightBytes) return true;
        Interlocked.Add(ref _inFlight, -bytes);
        return false;
    }

    public void Release(long bytes) => Interlocked.Add(ref _inFlight, -bytes);

    /// <summary>40 bit milisaniye + 10 bit sunucu + 14 bit sıra: giriş sırasına göre artar, sunucular arasında çakışmaz.</summary>
    private ulong NextId()
    {
        var ms = (ulong)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 1_700_000_000_000);
        return (ms << 24) | (_node << 14) | ((ulong)Interlocked.Increment(ref _seq) & 0x3fff);
    }

    public async Task Accept(List<LogEvent> events, UInt128 batch, IngestKey key, CancellationToken ct)
    {
        if (events.Count == 0) return;
        if (_queue.Full(0) is { } why) throw new QueueFullException(why);
        // Parti veritabanı bloğunu aşmasın diye büyük istekler bölünmez ama satır sınırı uygulanır
        using var buf = new PooledWriter(events.Count * 512);
        var now = DateTime.UtcNow;
        var run = _processor.Begin(); // kural yoksa null
        var kept = events.Count;
        foreach (var e in events)
        {
            e.Project = key.Place(e.Attributes);
            if (key.Service.Length > 0) e.Service = key.Service;
            Clean(e, now);
            if (run is not null)
            {
                // Kurallar maskelemeden önce çalışır: metinden çıkardıkları alanlar da maskelenir. Bir servise bağlı anahtar kuralla da başka servis adına yazamaz
                if (!run.Apply(e, Masker, key.Service)) { kept--; continue; }
            }

            Stamp(e);
            Masker.Mask(e);
            var template = PatternExtractor.Apply(e);
            if (!_limiter.Admit(e.Project, e.Service, e.PatternId)) { e.PatternId = PatternLimiter.OtherId; template = "(other: pattern limit reached)"; }
            e.Id = NextId();
            RowWriter.Write(buf, e, template);
        }

        if (kept == 0) { run!.Commit(); return; } // bütün satırları kurallar attı
        if (!await _queue.AppendAsync(buf.WrittenMemory, kept, batch, ct)) { Interlocked.Add(ref _stats.Repeated, kept); return; }
        run?.Commit();
        Interlocked.Add(ref _stats.Accepted, kept);
        Interlocked.Add(ref _stats.AcceptedBytes, buf.WrittenMemory.Length);
        _usage.Add(key, kept, buf.WrittenMemory.Length);
    }

    /// <summary>İz adımlarını aynı kurallarla (anahtarın yeri, sınırlar, maskeleme) kendi kuyruğuna yazar.</summary>
    public async Task Accept(List<Span> spans, UInt128 batch, IngestKey key, CancellationToken ct)
    {
        if (spans.Count == 0) return;
        if (_spans.Full(0) is { } why) throw new QueueFullException(why);
        using var buf = new PooledWriter(spans.Count * 512);
        var now = DateTime.UtcNow;
        var run = _processor.Begin();
        foreach (var s in spans)
        {
            s.E.Project = key.Place(s.E.Attributes);
            if (key.Service.Length > 0) s.E.Service = key.Service;
            Clean(s.E, now);
            run?.Apply(s, Masker);
            Stamp(s.E);
            Masker.Mask(s.E);
            s.E.Message = Short(s.E.Message);
            if (s.Events.Length > 0) s.Events = Masker.Text(Cut(s.Events));
            RowWriter.Write(buf, s, now);
        }

        if (!await _spans.AppendAsync(buf.WrittenMemory, spans.Count, batch, ct)) { Interlocked.Add(ref _stats.Repeated, spans.Count); return; }
        run?.Commit();
        Interlocked.Add(ref _stats.Spans, spans.Count);
        _usage.Add(key, spans.Count, buf.WrittenMemory.Length);
    }

    /// <summary>Sürümünü yazmayan satır, servisin son bildirilen deploy'unun sürümünü alır. Eski tarihli satır hangi sürümden, bilinmez.</summary>
    private void Stamp(LogEvent e)
    {
        if (e.Version.Length > 0 || e.Timestamp < DateTime.UtcNow.AddMinutes(-10) || _meta.RunningNow(e.Project, e.Service, e.Env) is not { } r) return;
        e.Version = r.Version;
        if (e.Commit.Length == 0) e.Commit = r.Commit;
    }

    private void Clean(LogEvent e, DateTime now)
    {
        // Saati bozuk istemci: gelecekteki veya saklama süresinden eski kayıt sessizce silinmesin, şimdiye çekilsin
        if (e.Timestamp > now.AddHours(1) || e.Timestamp < now.AddDays(-_meta.Retention.Longest))
        {
            e.Attributes.Add(new("original_timestamp", e.Timestamp.ToString("O")));
            e.Timestamp = now;
            e.Nanos = 0;
            Interlocked.Increment(ref _stats.ClockSkew);
        }

        e.Message = Cut(e.Message); e.Exception = Cut(e.Exception); e.Template = Cut(e.Template);
        e.Service = Short(e.Service); e.Env = Short(e.Env); e.Host = Short(e.Host); e.Version = Short(e.Version); e.Commit = Short(e.Commit);
        e.TraceId = Short(e.TraceId); e.SpanId = Short(e.SpanId);
        if (e.Attributes.Count > _s.MaxAttributes)
        {
            var dropped = e.Attributes.Count - _s.MaxAttributes;
            e.Attributes.RemoveRange(_s.MaxAttributes, dropped);
            e.Attributes.Add(new("dropped_attributes", dropped.ToString()));
            Interlocked.Increment(ref _stats.Truncated);
        }

        for (var i = 0; i < e.Attributes.Count; i++)
        {
            var a = e.Attributes[i];
            if (a.Value.Length > 8192 || a.Key.Length > 200) e.Attributes[i] = new(a.Key.Length > 200 ? a.Key[..200] : a.Key, a.Value.Length > 8192 ? a.Value[..8192] + "…" : a.Value);
        }
    }

    private static string Short(string v) => v.Length > 200 ? v[..200] : v;
    private string Cut(string v)
    {
        if (v.Length <= _s.MaxFieldLength) return v;
        Interlocked.Increment(ref _stats.Truncated);
        var n = char.IsHighSurrogate(v[_s.MaxFieldLength - 1]) ? _s.MaxFieldLength - 1 : _s.MaxFieldLength;
        return v[..n] + $"… [{v.Length - n} chars cut]";
    }
}

/// <summary>Havuzdan alınan büyüyen tampon.</summary>
public sealed class PooledWriter(int size) : IBufferWriter<byte>, IDisposable
{
    private byte[] _b = ArrayPool<byte>.Shared.Rent(Math.Max(size, 4096));
    private int _n;
    public ReadOnlyMemory<byte> WrittenMemory => _b.AsMemory(0, _n);
    public void Advance(int count) => _n += count;
    public Memory<byte> GetMemory(int hint = 0) { Grow(hint); return _b.AsMemory(_n); }
    public Span<byte> GetSpan(int hint = 0) { Grow(hint); return _b.AsSpan(_n); }

    private void Grow(int hint)
    {
        if (_b.Length - _n >= Math.Max(hint, 1)) return;
        var b = ArrayPool<byte>.Shared.Rent(Math.Max(_b.Length * 2, _n + hint));
        _b.AsSpan(0, _n).CopyTo(b);
        ArrayPool<byte>.Shared.Return(_b);
        _b = b;
    }

    public void Dispose() { var b = _b; _b = []; if (b.Length > 0) ArrayPool<byte>.Shared.Return(b); }
}
