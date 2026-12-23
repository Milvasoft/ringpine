using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using LogServer.Storage;

namespace LogServer.Ingest;

/// <summary>
/// HTTP dışındaki girişlerin (syslog, Fluent) ortak kısmı: kayıtların hangi projeye yazılacağı ve dolu kuyrukta bekleme.
/// Bir gönderim anahtarı verildiyse proje, servis ve kota ondan gelir; anahtar silinirse giriş de kapanır.
/// </summary>
public sealed class PortStore(string name, string key, string project, Pipeline pipe, MetaStore meta, Usage usage, IngestStats stats, ILogger log)
{
    private readonly IngestKey _open = new(name, name, Access.Project.Stored(project.Length > 0 ? project : Access.Project.DefaultName));
    private long _told;

    /// <summary>Diske yazılınca true döner. <paramref name="wait"/> kapalıysa kuyruk veya kota doluyken beklemez, false döner: gönderen yeniden dener.</summary>
    public async Task<bool> Save(List<LogEvent> events, UInt128 batch, bool wait, CancellationToken stop)
    {
        while (true)
        {
            string why;
            if (!meta.Ready) why = "waiting for the database for the first time";
            else if ((key.Length > 0 ? meta.Ingest(key) : _open) is not { } who)
            {
                Interlocked.Add(ref stats.RejectedAuth, events.Count);
                Tell("the sending key in the settings is not valid; lines are refused");
                return false;
            }
            else if (usage.Refuse(who) is { } full) { why = "quota reached: " + full.Why; Interlocked.Increment(ref stats.RejectedQuota); }
            else
                try { await pipe.Accept(events, batch, who, stop); return true; }
                catch (QueueFullException e) { why = e.Message; Interlocked.Increment(ref stats.RejectedBusy); }

            if (meta.Ready) Tell("senders wait: " + why);
            if (!wait) return false;
            await Task.Delay(1000, stop);
        }
    }

    public bool Open => key.Length == 0;

    private void Tell(string what)
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _told) < 60_000 && _told != 0) return;
        Interlocked.Exchange(ref _told, now);
        log.LogWarning("{Input}: {What}", name, what);
    }
}

/// <summary>Onaysız girişlerin (syslog) satırlarını toplu yazar. Bekleyen satırlar hem sayıca hem baytça sınırlıdır.</summary>
public sealed class PortBuffer(PortStore store, IngestStats stats)
{
    private const long MaxBytes = 64 << 20;
    private readonly Channel<(LogEvent E, int Bytes)> _in = Channel.CreateBounded<(LogEvent, int)>(new BoundedChannelOptions(20_000) { SingleReader = true });
    private long _bytes;

    /// <summary>Yer yoksa satır düşer ve sayılır; UDP'nin göndereni bekletme yolu yoktur.</summary>
    public void Offer(LogEvent e, int bytes)
    {
        if (Interlocked.Read(ref _bytes) + bytes <= MaxBytes && _in.Writer.TryWrite((e, bytes))) Interlocked.Add(ref _bytes, bytes);
        else Interlocked.Increment(ref stats.RejectedBusy);
    }

    /// <summary>Yer açılana kadar bekler; TCP göndereni böylece yavaşlar, satır düşmez.</summary>
    public async Task Put(LogEvent e, int bytes, CancellationToken stop)
    {
        while (Interlocked.Read(ref _bytes) > MaxBytes) await Task.Delay(20, stop);
        Interlocked.Add(ref _bytes, bytes);
        await _in.Writer.WriteAsync((e, bytes), stop);
    }

    public async Task Run(CancellationToken stop)
    {
        var batch = new List<LogEvent>();
        try
        {
            while (await _in.Reader.WaitToReadAsync(stop))
            {
                await Task.Delay(200, stop); // tek tek gelen satırlar toplu yazılır
                await Flush(batch, stop);
            }
        }
        catch (OperationCanceledException)
        {
            // Kapanırken alınmış satırlar da diske iner
            using var last = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { do await Flush(batch, last.Token); while (batch.Count > 0 || _in.Reader.TryPeek(out _)); } catch (OperationCanceledException) { Interlocked.Add(ref stats.RejectedBusy, batch.Count); }
        }
    }

    private async Task Flush(List<LogEvent> batch, CancellationToken stop)
    {
        long bytes = 0;
        while (batch.Count < 5000 && _in.Reader.TryRead(out var x)) { batch.Add(x.E); bytes += x.Bytes; }
        try { await store.Save(batch, default, wait: true, stop); batch.Clear(); }
        finally { Interlocked.Add(ref _bytes, -bytes); }
    }
}

/// <summary>TLS sertifikası dosyadan okunur ve dosya yenilenince yeniden yüklenir.</summary>
public sealed class PortTls
{
    private readonly string _cert, _key;
    private readonly X509Certificate2Collection? _clients;
    private readonly ILogger _log;
    private SslStreamCertificateContext _now;
    private (DateTime, DateTime) _at, _tried;
    private long _triedAt;

    public PortTls(string cert, string key, string clientCa, ILogger log)
    {
        if (cert.Length == 0) throw new InvalidOperationException($"{Settings.Prefix}LISTEN_TLS_CERT is needed for a TLS port");
        (_cert, _key, _log) = (cert, key, log);
        if (clientCa.Length > 0) { _clients = []; _clients.ImportFromPemFile(clientCa); }
        _at = _tried = Stamp();
        _now = Load();
    }

    private (DateTime, DateTime) Stamp() => (File.GetLastWriteTimeUtc(_cert), _key.Length > 0 ? File.GetLastWriteTimeUtc(_key) : default);

    /// <summary>Sertifika ile anahtar ayrı ayrı yenilenir. İkisi birbirine uyana kadar eskisi kalır ve saniyede en çok bir kez yeniden denenir.</summary>
    private void Reload()
    {
        try
        {
            var at = Stamp();
            if (at == _at || at == _tried && Environment.TickCount64 - Interlocked.Read(ref _triedAt) < 1000) return;
            var first = at != _tried;
            _tried = at;
            Interlocked.Exchange(ref _triedAt, Environment.TickCount64);
            try { _now = Load(); _at = at; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or System.Security.Cryptography.CryptographicException) { if (first) _log.LogWarning("The new TLS certificate could not be read, the old one stays: {Error}", e.Message); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private SslStreamCertificateContext Load()
    {
        using var pem = X509Certificate2.CreateFromPemFile(_cert, _key.Length > 0 ? _key : null);
        // Windows geçici anahtarla TLS açamaz; anahtar bir kez paketlenip geri okunur
        var own = X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
        var chain = new X509Certificate2Collection();
        chain.ImportFromPemFile(_cert);
        return SslStreamCertificateContext.Create(own, chain, offline: true);
    }

    public async Task<Stream> Accept(Stream s, CancellationToken ct)
    {
        Reload();
        var tls = new SslStream(s);
        try
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificateContext = _now, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                ClientCertificateRequired = _clients is not null, RemoteCertificateValidationCallback = _clients is null ? null : Known,
            }, ct);
            return tls;
        }
        catch { await tls.DisposeAsync(); throw; }
    }

    private bool Known(object sender, X509Certificate? c, X509Chain? given, SslPolicyErrors errors)
    {
        if (c is null) return false;
        using var chain = new X509Chain { ChainPolicy = { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck } };
        chain.ChainPolicy.CustomTrustStore.AddRange(_clients!);
        chain.ChainPolicy.ApplicationPolicy.Add(new("1.3.6.1.5.5.7.3.2")); // istemci kimliği
        if (given is not null) foreach (var x in given.ChainElements) chain.ChainPolicy.ExtraStore.Add(x.Certificate);
        return chain.Build((X509Certificate2)c);
    }
}

public static class Port
{
    public static Socket Bind(string what, SocketType type, int port)
    {
        var s = new Socket(AddressFamily.InterNetworkV6, type, type == SocketType.Dgram ? ProtocolType.Udp : ProtocolType.Tcp) { DualMode = true };
        try { s.Bind(new IPEndPoint(IPAddress.IPv6Any, port)); return s; }
        catch (SocketException e) { s.Dispose(); throw new InvalidOperationException($"{what}: port {port} cannot be opened: {e.Message}"); }
    }

    private const int Most = 1000;

    /// <summary>Bağlantıları karşılar. Aynı anda en çok 1000 bağlantı; ölen karşı taraf canlılık yoklamasıyla düşer.</summary>
    public static async Task Listen(Socket l, PortTls? tls, Func<Stream, string, CancellationToken, Task> client, CancellationToken stop)
    {
        using var own = l;
        l.Listen(256);
        using var slots = new SemaphoreSlim(Most);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                await slots.WaitAsync(stop);
                Socket c;
                try { c = await l.AcceptAsync(stop); }
                catch (SocketException) { slots.Release(); await Task.Delay(50, stop); continue; }
                catch { slots.Release(); throw; }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        c.NoDelay = true;
                        c.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                        c.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 120);
                        var from = Name((c.RemoteEndPoint as IPEndPoint)?.Address);
                        await using Stream raw = new NetworkStream(c, ownsSocket: true);
                        if (tls is null) { await client(raw, from, stop); return; }
                        using var hello = CancellationTokenSource.CreateLinkedTokenSource(stop);
                        hello.CancelAfter(10_000);
                        await using var safe = await tls.Accept(raw, hello.Token);
                        await client(safe, from, stop);
                    }
                    catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException or AuthenticationException) { }
                    finally { c.Dispose(); try { slots.Release(); } catch (ObjectDisposedException) { } }
                }, CancellationToken.None);
            }
        }
        // Kapanırken açık bağlantılar aldıkları satırları yazsın diye beklenir
        finally { for (var i = 0; i < 120 && slots.CurrentCount < Most; i++) await Task.Delay(50, CancellationToken.None); }
    }

    public static string Name(IPAddress? a) => a is null ? "" : (a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).ToString();

    /// <summary>
    /// Yarım kalan iletinin süresi, başladığı andan sayılır: bir dakika, artı gelen her 4 KB için bir saniye. Süre her okumada yeniden başlasaydı
    /// dakikada bir bayt yollayan gönderen yerini ve tamponunu sonsuza dek tutardı.
    /// </summary>
    internal static int Left(long since, int have, long now) => (int)Math.Clamp(since + 60_000 + have / 4 - now, 0, int.MaxValue);

    /// <summary>Yarım kalan ileti süresinde tamamlanmazsa bağlantı kapanır; boşta duran bağlantı (<paramref name="have"/> sıfır) açık kalır.</summary>
    public static async ValueTask<int> Read(Stream s, Memory<byte> to, int have, long since, CancellationToken stop)
    {
        if (have == 0) return await s.ReadAsync(to, stop);
        using var t = CancellationTokenSource.CreateLinkedTokenSource(stop);
        t.CancelAfter(Left(since, have, Environment.TickCount64));
        return await s.ReadAsync(to, t.Token);
    }
}
