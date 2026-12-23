using System.Net;
using System.Net.Sockets;
using LogServer.Storage;

namespace LogServer.Ingest;

/// <summary>
/// Syslog'un UDP, TCP ve TLS kapısı. Bu biçimde anahtar gönderilemez: kapalı gelir ve yalnızca güvenilen bir ağa, ya da istemci sertifikasıyla açılır.
/// Biçimin onayı da yoktur; TCP göndereni dolu kuyrukta bekletilir, UDP satırı düşer ve sayılır.
/// </summary>
public sealed class SyslogListener : BackgroundService
{
    internal const int MaxMessage = 256 << 10;
    private readonly Settings _s;
    private readonly IngestStats _stats;
    private readonly ILogger<SyslogListener> _log;
    private readonly PortBuffer _to;
    private readonly TimeZoneInfo _zone;

    public SyslogListener(Settings s, Pipeline pipe, MetaStore meta, Usage usage, IngestStats stats, ILogger<SyslogListener> log)
    {
        (_s, _stats, _log) = (s, stats, log);
        _to = new(new("syslog", s.SyslogKey, s.SyslogProject, pipe, meta, usage, stats, log), stats);
        try { _zone = TimeZoneInfo.FindSystemTimeZoneById(s.SyslogTimeZone); }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException) { throw new InvalidOperationException($"{Settings.Prefix}SYSLOG_TIMEZONE: '{s.SyslogTimeZone}' is not a known time zone; write it like Europe/Berlin"); }
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (_s.SyslogPort == 0 && _s.SyslogTlsPort == 0) return;
        using var on = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var work = new List<Task> { _to.Run(on.Token) };
        try
        {
            if (_s.SyslogPort > 0)
            {
                work.Add(Udp(Port.Bind("syslog", SocketType.Dgram, _s.SyslogPort), on.Token));
                work.Add(Port.Listen(Port.Bind("syslog", SocketType.Stream, _s.SyslogPort), null, Client, on.Token));
                _log.LogInformation("Syslog is accepted without a key on UDP and TCP port {Port}", _s.SyslogPort);
            }

            if (_s.SyslogTlsPort > 0)
            {
                work.Add(Port.Listen(Port.Bind("syslog", SocketType.Stream, _s.SyslogTlsPort), new(_s.ListenTlsCert, _s.ListenTlsKey, _s.ListenTlsClientCa, _log), Client, on.Token));
                _log.LogInformation("Syslog over TLS is accepted on port {Port}, client certificates: {Clients}", _s.SyslogTlsPort, _s.ListenTlsClientCa.Length > 0 ? "required" : "not asked");
            }

            // Biri durursa diğerleri de durur ve hata görünür; yarım çalışan giriş kalmaz
            await await Task.WhenAny(work);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { on.Cancel(); try { await Task.WhenAll(work); } catch (OperationCanceledException) { } }
    }

    private async Task Udp(Socket s, CancellationToken stop)
    {
        using var _ = s;
        try { s.ReceiveBufferSize = 8 << 20; } catch (SocketException) { }
        var buf = new byte[65536];
        var any = new IPEndPoint(IPAddress.IPv6Any, 0);
        var from = any.Serialize();
        while (!stop.IsCancellationRequested)
        {
            int n;
            try { n = await s.ReceiveFromAsync(buf, SocketFlags.None, from, stop); }
            catch (SocketException) { continue; } // karşı tarafın kapanan kapısı bazı sistemlerde buraya hata olarak döner
            if (n == 0) continue;
            var e = Syslog.Parse(buf.AsSpan(0, n), DateTime.UtcNow, _zone);
            if (e.Host.Length == 0) e.Host = Port.Name(((IPEndPoint)any.Create(from)).Address);
            if (e.Message.Length > 0 || e.Attributes.Count > 1) _to.Offer(e, n);
        }
    }

    private Task Client(Stream s, string from, CancellationToken stop) => Receive(s, async m =>
    {
        var e = Syslog.Parse(m.Span, DateTime.UtcNow, _zone);
        if (e.Host.Length == 0) e.Host = from;
        if (e.Message.Length > 0 || e.Attributes.Count > 1) await _to.Put(e, m.Length, stop);
    }, () => Interlocked.Increment(ref _stats.RejectedBad), stop);

    /// <summary>İki çerçeve de tanınır (RFC 6587): "uzunluk ileti" ve satır sonuyla biten ileti.</summary>
    internal static async Task Receive(Stream s, Func<ReadOnlyMemory<byte>, Task> take, Action bad, CancellationToken stop)
    {
        var buf = new byte[16384];
        int n = 0, seen = 0;
        var since = Environment.TickCount64; // yarım iletinin başladığı an
        while (true)
        {
            var start = 0;
            while (true)
            {
                var (at, length, next) = Frame(buf.AsSpan(start, n - start), Math.Max(seen - start, 0));
                if (length > MaxMessage) { bad(); return; }
                if (next == 0) break;
                if (length > 0) await take(buf.AsMemory(start + at, length));
                start += next;
            }

            buf.AsSpan(start, n - start).CopyTo(buf);
            n -= start;
            seen = n; // satır sonu aranmış kısım bir daha taranmaz
            if (n == buf.Length) { if (n > MaxMessage) { bad(); return; } Array.Resize(ref buf, n * 2); }
            if (start > 0) since = Environment.TickCount64;
            int got;
            try { got = await Port.Read(s, buf.AsMemory(n), n, since, stop); }
            catch (Exception e) when (n > 0 && !stop.IsCancellationRequested && e is OperationCanceledException or IOException) { got = 0; }
            if (got == 0) break;
            if (n == 0) since = Environment.TickCount64;
            n += got;
        }

        // Son satır satır sonu olmadan gelebilir; uzunluğu bildirilip tamamlanmayan ileti ise yarımdır
        if (n == 0) return;
        if (Counted(buf.AsSpan(0, n), out _, out _)) bad(); else await take(buf.AsMemory(0, n));
    }

    private static bool Counted(ReadOnlySpan<byte> b, out int head, out int length)
    {
        head = length = 0;
        if (b[0] is < (byte)'1' or > (byte)'9') return false;
        while (head < b.Length && head < 9 && b[head] is >= (byte)'0' and <= (byte)'9') length = length * 10 + b[head++] - '0';
        return head + 1 < b.Length && b[head] == ' ' && b[++head] == '<';
    }

    /// <summary>Next sıfırsa ileti henüz tamamlanmamıştır.</summary>
    private static (int At, int Length, int Next) Frame(ReadOnlySpan<byte> b, int seen)
    {
        if (b.IsEmpty) return default;
        if (Counted(b, out var head, out var length)) return length > MaxMessage || head + length <= b.Length ? (head, length, head + length) : default;
        if (b.Length < 12 && b.IndexOfAnyExcept("0123456789 "u8) < 0) return default; // uzunluk mu, metin mi belli değil
        var end = b[seen..].IndexOfAny((byte)'\n', (byte)0);
        return end < 0 ? default : (0, seen + end, seen + end + 1);
    }
}
