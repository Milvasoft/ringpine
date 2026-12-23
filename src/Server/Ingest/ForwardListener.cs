using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using LogServer.Storage;

namespace LogServer.Ingest;

/// <summary>
/// Fluentd ve Fluent Bit'in "forward" çıkışının bağlandığı TCP kapısı. Onay isteyen gönderene onay, kayıt diske indikten sonra gider.
/// Anahtar ayarlandıysa gönderen onu paylaşılan anahtar olarak kanıtlar; ayarlanmadıysa kapı yalnızca güvenilen bir ağa açılmalıdır.
/// </summary>
public sealed class ForwardListener(Settings settings, Pipeline pipe, MetaStore meta, Usage usage, IngestStats stats, ILogger<ForwardListener> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var s = settings;
        if (s.ForwardPort == 0 && s.ForwardTlsPort == 0) return;
        var store = new PortStore("forward", s.ForwardKey, s.ForwardProject, pipe, meta, usage, stats, log);
        Task Client(Stream c, string from, CancellationToken ct) => new ForwardSession(c, s.ForwardKey, s.MaxBodyBytes, store.Save, pipe.TryReserve, pipe.Release, stats, log, from).Run(ct);
        var work = new List<Task>();
        using var on = CancellationTokenSource.CreateLinkedTokenSource(stop);
        try
        {
            if (s.ForwardPort > 0) work.Add(Port.Listen(Port.Bind("forward", SocketType.Stream, s.ForwardPort), null, Client, on.Token));
            if (s.ForwardTlsPort > 0) work.Add(Port.Listen(Port.Bind("forward", SocketType.Stream, s.ForwardTlsPort), new(s.ListenTlsCert, s.ListenTlsKey, s.ListenTlsClientCa, log), Client, on.Token));
            log.LogInformation("Fluent forward is accepted on port {Ports}, shared key: {Key}", string.Join(" and TLS port ", new[] { s.ForwardPort, s.ForwardTlsPort }.Where(p => p > 0)), store.Open ? "none" : "required");
            await await Task.WhenAny(work);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { on.Cancel(); try { await Task.WhenAll(work); } catch (OperationCanceledException) { } }
    }
}

/// <summary>Tek bağlantı. Büyük iletinin tamponu sunucunun ortak bellek sınırından ayrılır; yer yoksa okuma bekler.</summary>
internal sealed class ForwardSession(Stream s, string key, int max, Func<List<LogEvent>, UInt128, bool, CancellationToken, Task<bool>> save, Func<long, bool> reserve, Action<long> release, IngestStats stats, ILogger log, string from = "")
{
    private const int Small = 65536;
    private byte[] _buf = new byte[Small];
    private int _n;
    private long _held;
    private MsgPackFrame _frame;

    public async Task Run(CancellationToken stop)
    {
        // Onay istemeyen tek tek iletiler (Docker sürücüsü) birlikte yazılır; her biri diski ayrı beklemez
        var loose = new List<LogEvent>();
        var since = Environment.TickCount64; // yarım iletinin başladığı an
        try
        {
            if (key.Length > 0 && !await Hello(stop)) return;
            while (true)
            {
                var start = 0;
                while (_frame.Find(_buf.AsSpan(start, _n - start)) is > 0 and var length)
                {
                    if (!await Take(_buf.AsMemory(start, (int)length), loose, stop)) return;
                    start += (int)length;
                }

                if (loose.Count > 0) { var ok = await save(loose, default, true, stop); loose = []; if (!ok) return; }
                if (start > 0) since = Environment.TickCount64;
                Keep(start);
                if (_frame.AtLeast > max || _n > max) { Interlocked.Increment(ref stats.RejectedBad); Warn($"a message is larger than {max >> 20} MB, the connection is closed"); return; }
                if (_n == _buf.Length && !await Grow(stop)) return;
                var got = await Port.Read(s, _buf.AsMemory(_n), _n, since, stop);
                if (got == 0) return;
                if (_n == 0) since = Environment.TickCount64;
                _n += got;
            }
        }
        catch (BadPayloadException) { Interlocked.Increment(ref stats.RejectedBad); } // çerçeve bozuk: sonraki iletinin yeri bilinmez
        // Bağlantı ne nedenle kapanırsa kapansın, alınmış satırlar yazılır
        finally { release(_held); if (loose.Count > 0) await Last(loose, stop); }
    }

    private async Task Last(List<LogEvent> loose, CancellationToken stop)
    {
        try { await save(loose, default, true, stop); }
        catch (OperationCanceledException)
        {
            // Sunucu kapanıyor: iptal edilen yazma kuyruğa girmemiştir, satırlar kısa bir süreyle yeniden yazılır
            using var last = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await save(loose, default, true, last.Token); } catch (OperationCanceledException) { Interlocked.Add(ref stats.RejectedBusy, loose.Count); }
        }
    }

    // Anahtarsız biri bozuk iletiyle sunucunun kendi günlüğünü dolduramasın; sayılar istatistikte tam kalır
    private static long _told = long.MinValue / 2;
    private void Warn(string what)
    {
        var now = Environment.TickCount64;
        var told = Interlocked.Read(ref _told);
        if (now - told >= 60_000 && Interlocked.CompareExchange(ref _told, now, told) == told) log.LogWarning("forward: {What} ({From})", what, from);
    }

    /// <summary>Kabul edilemeyen anahtarda ya da dolu kuyrukta false: onay gitmez, bağlantı kapanır ve gönderen yeniden dener.</summary>
    private async Task<bool> Take(ReadOnlyMemory<byte> message, List<LogEvent> loose, CancellationToken stop)
    {
        var chunk = "";
        // Sıkıştırılmış paket açılınca büyür
        var room = message.Length * 4L;
        if (!await Reserve(room, stop)) return false;
        try
        {
            List<LogEvent> events;
            using var more = new Room(reserve, release, room);
            try { events = ForwardParser.Parse(message.Span, max * 4L, DateTime.UtcNow, ref chunk, more); }
            catch (BadPayloadException e)
            {
                // HTTP'deki 400 gibi: bozuk içerik yeniden denenmesin diye onaylanır, ama sayılır ve yazılır
                Interlocked.Increment(ref stats.RejectedBad);
                Warn("a message was refused: " + e.Message);
                events = [];
            }
            catch (QueueFullException) { Interlocked.Increment(ref stats.RejectedBusy); await Task.Delay(1000, stop); return false; }

            if (chunk.Length == 0) { loose.AddRange(events); return true; }
            // Onayı yolda kaybolan parti aynı kimlikle yine gelir ve ikinci kez yazılmaz
            var id = Id(from, message.Span, chunk);
            if (events.Count > 0 && !await save(events, id, false, stop)) { await Task.Delay(1000, stop); return false; }
            var b = Encoding.UTF8.GetBytes(chunk);
            await s.WriteAsync((byte[])[0x81, 0xa3, (byte)'a', (byte)'c', (byte)'k', 0xda, (byte)(b.Length >> 8), (byte)b.Length, .. b], stop);
            await s.FlushAsync(stop);
            return true;
        }
        finally { release(room); }
    }

    /// <summary>Fluent Bit'in kimliği içeriğin özetidir: iki makine ya da iki etiket aynı satırları yollarsa kimlik de aynı olur. Gönderen ve etiket eklenmezse ikincisi sessizce kaybolurdu.</summary>
    internal static UInt128 Id(string from, ReadOnlySpan<byte> message, string chunk)
    {
        var r = new MsgPack(message);
        r.Array();
        return System.IO.Hashing.XxHash128.HashToUInt128(Encoding.UTF8.GetBytes($"forward\n{from}\n{r.Text()}\n{chunk}"));
    }

    private void Keep(int start)
    {
        var rest = _n - start;
        if (_buf.Length > Small && rest < Small / 2 && _frame.AtLeast < Small)
        {
            var b = new byte[Small];
            _buf.AsSpan(start, rest).CopyTo(b);
            _buf = b;
            release(_held); _held = 0;
        }
        else if (start > 0) _buf.AsSpan(start, rest).CopyTo(_buf);
        _n = rest;
    }

    private async Task<bool> Grow(CancellationToken stop)
    {
        var size = _buf.Length * 2L;
        if (!await Reserve(size, stop)) return false;
        _held += size;
        Array.Resize(ref _buf, (int)Math.Min(size, Array.MaxLength));
        return true;
    }

    private async Task<bool> Reserve(long bytes, CancellationToken stop)
    {
        for (var i = 0; !reserve(bytes); i++)
        {
            // Bekleyenler birbirinin tuttuğu yeri beklemesin
            if (i == 100) { Interlocked.Increment(ref stats.RejectedBusy); return false; }
            await Task.Delay(100, stop);
        }

        return true;
    }

    /// <summary>Fluentd'nin el sıkışması: HELO, PING, PONG. Anahtarın kendisi ağdan geçmez.</summary>
    private async Task<bool> Hello(CancellationToken stop)
    {
        using var t = CancellationTokenSource.CreateLinkedTokenSource(stop);
        t.CancelAfter(10_000);
        var nonce = RandomNumberGenerator.GetBytes(16);
        var helo = new List<byte> { 0x92, 0xa4 };
        helo.AddRange("HELO"u8);
        helo.Add(0x83);
        helo.AddRange([0xa5, .. "nonce"u8, 0xc4, 16, .. nonce, 0xa4, .. "auth"u8, 0xa0, 0xa9, .. "keepalive"u8, 0xc3]);
        await s.WriteAsync(helo.ToArray(), t.Token);
        await s.FlushAsync(t.Token);
        long length;
        while ((length = _frame.Find(_buf.AsSpan(0, _n))) == 0)
        {
            if (_n > 4096) return false;
            var got = await s.ReadAsync(_buf.AsMemory(_n), t.Token);
            if (got == 0) return false;
            _n += got;
        }

        var (ok, salt) = Ping(_buf.AsSpan(0, (int)length), nonce);
        Keep((int)length);
        if (!ok) { Interlocked.Increment(ref stats.RejectedAuth); Warn("a sender with a wrong shared key was refused"); }
        var name = Encoding.UTF8.GetBytes(Settings.Brand.ToLowerInvariant());
        var why = ok ? [] : "shared key mismatch"u8.ToArray();
        // Yanlış anahtarda özet verilmez; yoksa gönderen anahtarı bu cevapla deneyebilirdi
        var digest = ok ? Digest(salt, name, nonce) : [];
        await s.WriteAsync((byte[])[0x95, 0xa4, .. "PONG"u8, ok ? (byte)0xc3 : (byte)0xc2, 0xd9, (byte)why.Length, .. why, 0xd9, (byte)name.Length, .. name, 0xd9, (byte)digest.Length, .. digest], t.Token);
        await s.FlushAsync(t.Token);
        return ok;
    }

    private (bool, byte[]) Ping(ReadOnlySpan<byte> b, byte[] nonce)
    {
        var r = new MsgPack(b);
        if (r.Array() < 4 || r.Text() != "PING") return (false, []);
        var host = r.Bytes();
        var salt = r.Bytes().ToArray();
        return (CryptographicOperations.FixedTimeEquals(Digest(salt, host, nonce), Encoding.ASCII.GetBytes(r.Text().ToLowerInvariant())), salt);
    }

    private byte[] Digest(ReadOnlySpan<byte> salt, ReadOnlySpan<byte> host, ReadOnlySpan<byte> nonce) =>
        Encoding.ASCII.GetBytes(Convert.ToHexStringLower(SHA512.HashData([.. salt, .. host, .. nonce, .. Encoding.UTF8.GetBytes(key)])));
}
