using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace LogServer.Monitors;

/// <summary>Yoklamanın bilinen bir nedenle başarısız olması; ileti "kod" ya da "kod: ayrıntı".</summary>
internal sealed class ProbeException(string code) : IOException(code);

/// <summary>
/// Veritabanı ve kuyruk sunucularının açılış konuşması. Kapının açık olması yetmez: arkasındaki sürecin cevap verdiği ve o türden olduğu da görülür.
/// Oturum açılmaz, parola gönderilmez, sürücü kullanılmaz.
/// </summary>
internal static class Handshake
{
    public static readonly Dictionary<string, int> Ports = new() { ["postgres"] = 5432, ["mysql"] = 3306, ["sqlserver"] = 1433, ["redis"] = 6379, ["mongodb"] = 27017, ["rabbitmq"] = 5672 };

    public static async Task Run(string kind, Stream s, CancellationToken ct)
    {
        try
        {
            await (kind switch { "postgres" => Postgres(s, ct), "mysql" => MySql(s, ct), "sqlserver" => SqlServer(s, ct), "redis" => Redis(s, ct), "mongodb" => Mongo(s, ct), _ => Rabbit(s, ct) });
        }
        catch (EndOfStreamException) { throw new ProbeException("protocol"); }
        // Bağlandıktan sonra konuşmayı keserek reddeden de aynı şeyi söyler: kapanışı sıfırlama olarak görmek yalnızca zamanlamadır
        catch (IOException e) when (e.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted }) { throw new ProbeException("protocol"); }
    }

    private static async Task<byte[]> Read(Stream s, int n, CancellationToken ct) { var b = new byte[n]; await s.ReadExactlyAsync(b, ct); return b; }

    /// <summary>Sunucunun yazdığı metin bildirimlere girer: kısa ve tek satır olsun.</summary>
    private static string Say(ReadOnlySpan<byte> b) { var t = MonitorEndpoints.Clean(Encoding.UTF8.GetString(b)).Replace('\n', ' '); return t.Length > 150 ? t[..150] : t; }

    private static async Task Postgres(Stream s, CancellationToken ct)
    {
        // pg_isready gibi: var olmayan bir kullanıcıyla başlanır, parola istenince ya da reddedilince sunucu ayaktadır
        var text = "user\0monitor\0database\0postgres\0application_name\0monitor\0\0"u8.ToArray();
        var b = new byte[8 + text.Length];
        BinaryPrimitives.WriteInt32BigEndian(b, b.Length);
        BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(4), 196608);
        text.CopyTo(b, 8);
        await s.WriteAsync(b, ct);
        var h = await Read(s, 5, ct);
        var n = BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(1)) - 4;
        if (h[0] is not ((byte)'R' or (byte)'E' or (byte)'v') || n is < 1 or > 65536) throw new ProbeException("protocol");
        if (h[0] != 'E') return;
        var (code, message) = ("", "");
        foreach (var f in Encoding.UTF8.GetString(await Read(s, Math.Min(n, 4096), ct)).Split('\0')) { if (f.StartsWith('C')) code = f[1..]; if (f.StartsWith('M')) message = f[1..]; }
        // 57P: açılıyor ya da kapanıyor, 53: bağlantı ya da bellek kalmadı
        if (code.StartsWith("57P", StringComparison.Ordinal) || code.StartsWith("53", StringComparison.Ordinal)) throw new ProbeException("not_ready: " + Say(Encoding.UTF8.GetBytes(message)));
    }

    private static async Task MySql(Stream s, CancellationToken ct)
    {
        var h = await Read(s, 4, ct);
        var n = h[0] | h[1] << 8 | h[2] << 16;
        if (n is < 3 or > 65536 || h[3] != 0) throw new ProbeException("protocol");
        var b = await Read(s, Math.Min(n, 1024), ct);
        if (b[0] == 0xff) throw new ProbeException($"not_ready: {b[1] | b[2] << 8} {Say(b.AsSpan(3))}");
        if (b[0] is not (9 or 10) || Array.IndexOf(b, (byte)0) < 2) throw new ProbeException("protocol");
    }

    private static async Task SqlServer(Stream s, CancellationToken ct)
    {
        // TDS PRELOGIN: sürüm ve şifreleme seçenekleri
        await s.WriteAsync(new byte[] { 0x12, 1, 0, 26, 0, 0, 1, 0, /* sürüm */ 0, 0, 11, 0, 6, /* şifreleme */ 1, 0, 17, 0, 1, 0xff, 0, 0, 0, 0, 0, 0, 0 }, ct);
        var h = await Read(s, 9, ct);
        if (h[0] != 4 || BinaryPrimitives.ReadUInt16BigEndian(h.AsSpan(2)) < 9 || h[8] != 0) throw new ProbeException("protocol");
    }

    private static async Task Redis(Stream s, CancellationToken ct)
    {
        await s.WriteAsync("PING\r\n"u8.ToArray(), ct);
        var b = new byte[512];
        var n = 0;
        while (n < b.Length && Array.IndexOf(b, (byte)'\n', 0, n) < 0) { var r = await s.ReadAsync(b.AsMemory(n), ct); if (r == 0) break; n += r; }
        var line = Say(b.AsSpan(0, n));
        // -NOAUTH da cevaptır; yükleniyor ya da ana sunucusu yok ise henüz iş görmez
        if (line.StartsWith("-LOADING", StringComparison.Ordinal) || line.StartsWith("-MASTERDOWN", StringComparison.Ordinal)) throw new ProbeException("not_ready: " + line[1..]);
        if (!line.StartsWith("+PONG", StringComparison.Ordinal) && !(line.Length > 3 && line[0] == '-' && char.IsAsciiLetterUpper(line[1]))) throw new ProbeException("protocol");
    }

    private static async Task Mongo(Stream s, CancellationToken ct)
    {
        // OP_MSG içinde { hello: 1, $db: "admin" }
        byte[] doc = [31, 0, 0, 0, 0x10, .. "hello\0"u8, 1, 0, 0, 0, 0x02, .. "$db\0"u8, 6, 0, 0, 0, .. "admin\0"u8, 0];
        var b = new byte[21 + doc.Length];
        doc[0] = (byte)doc.Length;
        BinaryPrimitives.WriteInt32LittleEndian(b, b.Length);
        b[4] = 1;
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(12), 2013);
        doc.CopyTo(b, 21);
        await s.WriteAsync(b, ct);
        var h = await Read(s, 16, ct);
        if (BinaryPrimitives.ReadInt32LittleEndian(h) is < 21 or > 48_000_000 || BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(8)) != 1 || BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(12)) != 2013) throw new ProbeException("protocol");
    }

    private static async Task Rabbit(Stream s, CancellationToken ct)
    {
        await s.WriteAsync(new byte[] { (byte)'A', (byte)'M', (byte)'Q', (byte)'P', 0, 0, 9, 1 }, ct);
        var h = await Read(s, 8, ct);
        // Sürümü beğenmeyen sunucu kendi başlığını yollar
        if (h.AsSpan(0, 3) is not [1, 0, 0]) throw new ProbeException("protocol");
        h = [.. h, .. await Read(s, 3, ct)];
        if (h.AsSpan(7) is not [0, 10, 0, 10]) throw new ProbeException("protocol");
    }
}

/// <summary>ICMP yankısı. Linux'ta ayrıcalık istemeyen yuva kullanılır; çekirdek izin vermezse .NET'in kendi yolu denenir.</summary>
internal static class Icmp
{
    /// <returns>Gidiş dönüş süresi, ms.</returns>
    public static async Task<double> Run(IPAddress to, CancellationToken ct)
    {
        try { if (OperatingSystem.IsLinux()) return await Unprivileged(to, ct); }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.AccessDenied or SocketError.ProtocolNotSupported or SocketError.SocketNotSupported or SocketError.OperationNotSupported) { }
        using var p = new Ping();
        try
        {
            while (true)
            {
                var r = await p.SendPingAsync(to, TimeSpan.FromSeconds(2), cancellationToken: ct);
                if (r.Status == IPStatus.Success) return r.RoundtripTime;
                if (r.Status is not (IPStatus.TimedOut or IPStatus.Unknown)) throw new ProbeException("unreachable");
                await Task.Delay(200, ct);
            }
        }
        catch (Exception e) when (e is PlatformNotSupportedException or PingException { InnerException: PlatformNotSupportedException or System.ComponentModel.Win32Exception }) { throw new ProbeException("ping_forbidden"); }
        catch (PingException) { throw new ProbeException("unreachable"); }
    }

    private static async Task<double> Unprivileged(IPAddress to, CancellationToken ct)
    {
        var v6 = to.AddressFamily == AddressFamily.InterNetworkV6;
        using var s = new Socket(to.AddressFamily, SocketType.Dgram, v6 ? ProtocolType.IcmpV6 : ProtocolType.Icmp);
        await s.ConnectAsync(new IPEndPoint(to, 0), ct);
        var buf = new byte[256];
        // Kayıp tek paket kesinti sayılmasın: süre dolana kadar iki saniyede bir yeniden gönderilir
        for (ushort seq = 1; ; seq++)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await s.SendAsync(Echo(v6, seq), ct);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(2000);
            try
            {
                while (true)
                {
                    var n = await s.ReceiveAsync(buf, wait.Token);
                    if (n >= 8 && buf[0] == (v6 ? 129 : 0) && BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(6)) == seq) return clock.Elapsed.TotalMilliseconds;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
    }

    internal static byte[] Echo(bool v6, ushort seq)
    {
        var b = new byte[40];
        b[0] = (byte)(v6 ? 128 : 8);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(6), seq);
        for (var i = 8; i < b.Length; i++) b[i] = (byte)('a' + i % 23);
        uint sum = 0;
        for (var i = 0; i < b.Length; i += 2) sum += BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(i));
        while (sum >> 16 != 0) sum = (sum & 0xffff) + (sum >> 16);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2), (ushort)~sum);
        return b;
    }
}

/// <summary>Seçilen sunucuya tek DNS sorusu. .NET yalnızca adres sorabildiği ve sunucu seçtirmediği için ileti burada kurulur.</summary>
internal static class DnsQuery
{
    public static readonly Dictionary<string, ushort> Types = new() { ["A"] = 1, ["NS"] = 2, ["CNAME"] = 5, ["SOA"] = 6, ["PTR"] = 12, ["MX"] = 15, ["TXT"] = 16, ["AAAA"] = 28, ["SRV"] = 33, ["CAA"] = 257 };

    /// <exception cref="ArgumentException">target_invalid</exception>
    public static string Name(string? v, string type)
    {
        v = v?.Trim().TrimEnd('.') ?? "";
        if (type == "PTR" && IPAddress.TryParse(v, out var ip))
        {
            var b = ip.GetAddressBytes();
            return b.Length == 4 ? $"{b[3]}.{b[2]}.{b[1]}.{b[0]}.in-addr.arpa" : string.Join('.', b.Reverse().SelectMany(x => new[] { x & 15, x >> 4 }).Select(x => x.ToString("x"))) + ".ip6.arpa";
        }

        if (v.Any(c => c > 127)) try { v = new System.Globalization.IdnMapping().GetAscii(v); } catch (ArgumentException) { throw new ArgumentException("target_invalid"); }
        return v.Length is > 0 and <= 253 && v.Split('.').All(l => l.Length is > 0 and <= 63 && l.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '*')) ? v : throw new ArgumentException("target_invalid");
    }

    /// <summary>Boş: bu sunucunun kendi çözücüsü.</summary>
    /// <exception cref="ArgumentException">resolver_invalid</exception>
    public static string Resolver(string? v)
    {
        v = v?.Trim() ?? "";
        if (v.Length == 0) return "";
        if (IPAddress.TryParse(v, out var ip)) return ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ip}]:53" : $"{ip}:53";
        try { var (h, p) = Checker.HostPort(v.Contains(':') ? v : v + ":53"); return h.Contains(':') ? $"[{h}]:{p}" : $"{h}:{p}"; }
        catch (ArgumentException) { throw new ArgumentException("resolver_invalid"); }
    }

    public static async Task<List<string>> Ask(string name, string type, string resolver, CancellationToken ct)
    {
        IPEndPoint to;
        if (resolver.Length > 0) { var (h, p) = Checker.HostPort(resolver); to = new((await Checker.Allowed(h, ct))[0], p); }
        // Bulutlarda çözücünün kendisi 169.254 ile başlayabilir; makinenin kendi ayarı olduğu için denetlenmez
        else to = new(Own() ?? throw new ProbeException("dns"), 53);
        var id = (ushort)Random.Shared.Next(65536);
        var q = Question(id, name, Types[type]);
        var a = await Udp(to, q, id, ct);
        if ((a[2] & 2) != 0) a = await Tcp(to, q, ct); // yanıt kırpılmış
        var (code, found) = Answer(a, id, Types[type]);
        return code switch { 0 => found, 3 => throw new ProbeException("dns_missing"), _ => throw new ProbeException("dns_failed: " + (code switch { 1 => "FORMERR", 2 => "SERVFAIL", 5 => "REFUSED", _ => "code " + code })) };
    }

    private static IPAddress? Own()
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                return File.ReadLines("/etc/resolv.conf").Select(l => l.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries)).Where(p => p.Length > 1 && p[0] == "nameserver").Select(p => IPAddress.TryParse(p[1], out var ip) ? ip : null).FirstOrDefault(x => x is not null);
            return NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up).SelectMany(n => n.GetIPProperties().DnsAddresses).Where(a => !a.IsIPv6SiteLocal).OrderBy(a => a.AddressFamily == AddressFamily.InterNetworkV6).FirstOrDefault();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NetworkInformationException) { return null; }
    }

    private static async Task<byte[]> Udp(IPEndPoint to, byte[] q, ushort id, CancellationToken ct)
    {
        using var s = new Socket(to.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        await s.ConnectAsync(to, ct);
        var buf = new byte[4096];
        while (true)
        {
            await s.SendAsync(q, ct);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(2000);
            try { while (true) { var n = await s.ReceiveAsync(buf, wait.Token); if (n >= 12 && BinaryPrimitives.ReadUInt16BigEndian(buf) == id) return buf[..n]; } }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
    }

    private static async Task<byte[]> Tcp(IPEndPoint to, byte[] q, CancellationToken ct)
    {
        using var s = new Socket(to.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        await s.ConnectAsync(to, ct);
        await using var n = new NetworkStream(s);
        await n.WriteAsync((byte[])[(byte)(q.Length >> 8), (byte)q.Length, .. q], ct);
        var h = new byte[2];
        await n.ReadExactlyAsync(h, ct);
        var b = new byte[BinaryPrimitives.ReadUInt16BigEndian(h)];
        await n.ReadExactlyAsync(b, ct);
        return b;
    }

    internal static byte[] Question(ushort id, string name, ushort type)
    {
        var b = new List<byte> { (byte)(id >> 8), (byte)id, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var l in name.Split('.')) { b.Add((byte)l.Length); b.AddRange(Encoding.ASCII.GetBytes(l)); }
        b.AddRange([0, (byte)(type >> 8), (byte)type, 0, 1]);
        return [.. b];
    }

    /// <summary>Yanıt yabancıdan gelir: her uzunluk sınanır, bozuksa okunmaz.</summary>
    internal static (int Code, List<string> Found) Answer(byte[] b, ushort id, ushort type)
    {
        try
        {
            ushort U(int i) => BinaryPrimitives.ReadUInt16BigEndian(b.AsSpan(i));
            if (U(0) != id || (b[2] & 0x80) == 0) throw new ProbeException("protocol");
            var (questions, answers, at) = (U(4), Math.Min((int)U(6), 200), 12);
            for (var i = 0; i < questions && i < 4; i++) { Read(b, ref at); at += 4; }
            var l = new List<string>();
            for (var i = 0; i < answers; i++)
            {
                Read(b, ref at);
                var (kind, size, d) = (U(at), U(at + 8), at + 10);
                at = d + size;
                if (at > b.Length) throw new ProbeException("protocol");
                if (kind != type) continue;
                string Host(int skip) { var p = d + skip; return Read(b, ref p); }
                l.Add(type switch
                {
                    1 or 28 => new IPAddress(b.AsSpan(d, type == 1 ? 4 : 16)).ToString(),
                    2 or 5 or 12 => Host(0),
                    6 => Host(0),
                    15 => $"{U(d)} {Host(2)}",
                    33 => $"{U(d)} {U(d + 2)} {U(d + 4)} {Host(6)}",
                    257 => $"{b[d]} {Encoding.ASCII.GetString(b, d + 2, b[d + 1])} {Encoding.ASCII.GetString(b, d + 2 + b[d + 1], size - 2 - b[d + 1])}",
                    _ => Text(b, d, d + size),
                });
            }

            return (b[3] & 15, l);
        }
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException) { throw new ProbeException("protocol"); }
    }

    private static string Text(byte[] b, int at, int end)
    {
        var s = new StringBuilder();
        while (at < end) { var n = b[at++]; if (at + n > end) throw new ProbeException("protocol"); s.Append(Encoding.UTF8.GetString(b, at, n)); at += n; }
        return s.ToString();
    }

    private static string Read(byte[] b, ref int at)
    {
        var s = new StringBuilder();
        var (p, jumps, moved) = (at, 0, false);
        while (true)
        {
            var n = b[p];
            if (n >= 0xc0)
            {
                if (++jumps > 20) throw new ProbeException("protocol");
                if (!moved) { at = p + 2; moved = true; }
                p = (n & 0x3f) << 8 | b[p + 1];
                continue;
            }

            if (n == 0) { if (!moved) at = p + 1; return s.ToString(); }
            if (s.Length + n > 255) throw new ProbeException("protocol");
            if (s.Length > 0) s.Append('.');
            s.Append(Encoding.ASCII.GetString(b, p + 1, n));
            p += n + 1;
        }
    }
}
