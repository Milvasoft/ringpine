using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using LogServer.Storage;

namespace LogServer.Ingest;

/// <summary>
/// GELF'in UDP ve TCP kapısı; Docker'ın "gelf" günlük sürücüsü buraya yazar. Bu biçimde anahtar gönderilemediği için kapalı gelir
/// ve yalnızca güvenilen bir ağa açılmalıdır. Loglar ayardaki projeye yazılır. UDP doğası gereği onaysızdır; dolu kuyrukta satır düşer ve sayılır.
/// </summary>
public sealed class GelfListener(Settings settings, Pipeline pipe, MetaStore meta, IngestStats stats, ILogger<GelfListener> log) : BackgroundService
{
    private sealed class Pending(int count) { public readonly byte[]?[] Parts = new byte[count][]; public int Have; public long Started = Environment.TickCount64; }

    private readonly Settings _s = settings;
    private readonly Pipeline _pipe = pipe;
    private readonly MetaStore _meta = meta;
    private readonly IngestStats _stats = stats;
    private readonly ILogger<GelfListener> _log = log;
    private readonly Channel<LogEvent> _in = Channel.CreateBounded<LogEvent>(new BoundedChannelOptions(20_000) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (_s.GelfPort == 0) return;
        try { await Task.WhenAll(Udp(stop), Tcp(stop), Write(stop)); }
        catch (OperationCanceledException) { }
    }

    private async Task Write(CancellationToken stop)
    {
        var key = new IngestKey("gelf", "gelf", Access.Project.Stored(_s.GelfProject.Length > 0 ? _s.GelfProject : Access.Project.DefaultName));
        var batch = new List<LogEvent>();
        while (await _in.Reader.WaitToReadAsync(stop))
        {
            await Task.Delay(200, stop); // tek tek gelen satırlar toplu yazılır
            while (batch.Count < 5000 && _in.Reader.TryRead(out var e)) batch.Add(e);
            while (!_meta.Ready) await Task.Delay(500, stop);
            try { await _pipe.Accept(batch, default, key, stop); }
            catch (QueueFullException e) { Interlocked.Add(ref _stats.RejectedBusy, batch.Count); _log.LogWarning("{Rows} GELF lines were dropped: {Error}", batch.Count, e.Message); }
            batch.Clear();
        }
    }

    private void Take(ReadOnlySpan<byte> data)
    {
        try { if (!_in.Writer.TryWrite(GelfParser.Parse(data))) Interlocked.Increment(ref _stats.RejectedBusy); }
        catch (BadPayloadException) { Interlocked.Increment(ref _stats.RejectedBad); }
    }

    private async Task Udp(CancellationToken stop)
    {
        using var s = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp) { DualMode = true, ReceiveBufferSize = 8 << 20 };
        s.Bind(new IPEndPoint(IPAddress.IPv6Any, _s.GelfPort));
        _log.LogInformation("GELF is accepted without a key on UDP and TCP port {Port}", _s.GelfPort);
        var buf = new byte[65536];
        var parts = new Dictionary<ulong, Pending>();
        var from = new IPEndPoint(IPAddress.IPv6Any, 0);
        while (!stop.IsCancellationRequested)
        {
            int n;
            try { n = (await s.ReceiveFromAsync(buf, SocketFlags.None, from, stop)).ReceivedBytes; }
            catch (SocketException) { continue; } // karşı tarafın kapanan kapısı bazı sistemlerde buraya hata olarak döner
            var d = buf.AsMemory(0, n);
            if (n >= 12 && buf[0] == 0x1e && buf[1] == 0x0f) { if (Join(parts, d.Span) is not { } whole) continue; d = whole; }
            try { Take(Inflate(d)); }
            catch (Exception e) when (e is InvalidDataException or IOException) { Interlocked.Increment(ref _stats.RejectedBad); }
        }
    }

    /// <summary>Parçalı iletiyi birleştirir. Beş saniyede tamamlanmayan parçalar atılır; bellek, bekleyen ileti sayısıyla sınırlıdır.</summary>
    private static byte[]? Join(Dictionary<ulong, Pending> all, ReadOnlySpan<byte> d)
    {
        var id = BinaryPrimitives.ReadUInt64LittleEndian(d[2..]);
        int seq = d[10], count = d[11];
        if (count is 0 or > 128 || seq >= count) return null;
        if (!all.TryGetValue(id, out var p))
        {
            if (all.Count >= 1000) foreach (var k in all.Where(x => Environment.TickCount64 - x.Value.Started > 5000).Select(x => x.Key).ToList()) all.Remove(k);
            if (all.Count >= 1000) all.Clear();
            all[id] = p = new(count);
        }

        if (p.Parts.Length != count || p.Parts[seq] is not null) return null;
        p.Parts[seq] = d[12..].ToArray();
        if (++p.Have < count) return null;
        all.Remove(id);
        return Environment.TickCount64 - p.Started > 5000 ? null : [.. p.Parts.SelectMany(x => x!)];
    }

    private byte[] Inflate(ReadOnlyMemory<byte> d)
    {
        var b = d.Span;
        if (b.Length < 2 || b[0] is not (0x1f or 0x78)) return d.ToArray();
        using var src = new MemoryStream(d.ToArray());
        using Stream z = b[0] == 0x1f ? new GZipStream(src, CompressionMode.Decompress) : new ZLibStream(src, CompressionMode.Decompress);
        using var to = new MemoryStream();
        var buf = new byte[16384];
        for (int n; (n = z.Read(buf)) > 0;) { to.Write(buf, 0, n); if (to.Length > 4 << 20) throw new InvalidDataException("too large"); }
        return to.ToArray();
    }

    private async Task Tcp(CancellationToken stop)
    {
        using var l = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp) { DualMode = true };
        l.Bind(new IPEndPoint(IPAddress.IPv6Any, _s.GelfPort));
        l.Listen(256);
        using var slots = new SemaphoreSlim(1000);
        while (!stop.IsCancellationRequested)
        {
            await slots.WaitAsync(stop);
            Socket c;
            try { c = await l.AcceptAsync(stop); } catch (SocketException) { slots.Release(); continue; }
            _ = Task.Run(async () => { try { await Client(c, stop); } finally { slots.Release(); } }, CancellationToken.None);
        }
    }

    /// <summary>TCP'de iletiler sıfır baytıyla ayrılır. Okuma, kuyruk dolunca yavaşlar; satır düşmez.</summary>
    private async Task Client(Socket c, CancellationToken stop)
    {
        using (c)
        {
            var buf = new byte[65536];
            var n = 0;
            try
            {
                while (true)
                {
                    if (n == buf.Length) { if (n >= 4 << 20) { Interlocked.Increment(ref _stats.RejectedBad); return; } Array.Resize(ref buf, n * 2); }
                    var got = await c.ReceiveAsync(buf.AsMemory(n), stop);
                    if (got == 0) break;
                    n += got;
                    var start = 0;
                    for (int z; (z = buf.AsSpan(start, n - start).IndexOf((byte)0)) >= 0; start += z + 1) if (z > 0) await Put(buf.AsMemory(start, z));
                    buf.AsSpan(start, n - start).CopyTo(buf);
                    n -= start;
                }

                if (n > 0) await Put(buf.AsMemory(0, n));
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException) { }
        }

        async Task Put(ReadOnlyMemory<byte> d)
        {
            LogEvent e;
            try { e = GelfParser.Parse(d.Span); } catch (BadPayloadException) { Interlocked.Increment(ref _stats.RejectedBad); return; }
            await _in.Writer.WriteAsync(e, stop);
        }
    }
}
