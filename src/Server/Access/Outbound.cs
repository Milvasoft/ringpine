using System.Net;
using System.Net.Sockets;

namespace LogServer.Access;

/// <summary>Yöneticinin yazdığı adreslere giden istemci. Yönlendirme izlemez ve bulut kimlik servislerinin durduğu bağlantı-yerel adreslere gitmez.</summary>
public static class Outbound
{
    public static readonly HttpClient Http = Client(Connect, true);
    /// <summary>Yönetici olmayanın yazdığı adresler için: iç ağa ve sunucunun kendisine gitmez. Vekil sunucu adı kendisi çözeceği için kullanılmaz.</summary>
    public static readonly HttpClient Outer = Client(ConnectOuter, false);
    private static HttpClient Client(Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> connect, bool proxy) => new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = proxy, PooledConnectionLifetime = TimeSpan.FromMinutes(5), ConnectCallback = connect }) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 2 << 20 };

    public static bool Forbidden(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        return a.IsIPv6LinkLocal || a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any) || (a.AddressFamily == AddressFamily.InterNetwork && a.GetAddressBytes() is [169, 254, ..]) || a.ToString() == "fd00:ec2::254";
    }

    /// <summary>İnternette geçerli olmayan adresler: iç ağ, sunucunun kendisi, taşıyıcı ağı, çoklu yayın ve içinde IPv4 taşıyan IPv6 biçimleri.</summary>
    public static bool Private(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (Forbidden(a) || IPAddress.IsLoopback(a)) return true;
        return a.GetAddressBytes() switch
        {
            { Length: 4 } b => b[0] is 0 or 10 or >= 224 || b is [172, >= 16 and < 32, ..] or [192, 168, ..] or [100, >= 64 and < 128, ..] or [192, 0, 0, _] or [198, 18 or 19, ..],
            var b => (b[0] & 0xe0) != 0x20 /* yalnızca 2000::/3 geneldir */ || b is [0x20, 0x02, ..] or [0x20, 0x01, 0, 0, ..],
        };
    }

    public static async Task<IPAddress[]> Resolve(string host, CancellationToken ct, bool outer = false)
    {
        var all = (await Dns.GetHostAddressesAsync(host, ct)).Where(a => !(outer ? Private(a) : Forbidden(a))).ToArray();
        return all.Length > 0 ? all : throw new HttpRequestException("address_not_allowed");
    }

    internal static ValueTask<Stream> Connect(SocketsHttpConnectionContext x, CancellationToken ct) => Open(x.DnsEndPoint.Host, x.DnsEndPoint.Port, false, ct);
    private static ValueTask<Stream> ConnectOuter(SocketsHttpConnectionContext x, CancellationToken ct) => Open(x.DnsEndPoint.Host, x.DnsEndPoint.Port, true, ct);

    /// <summary>Denetlenen adresin kendisine bağlanır; ad ikinci kez sorulmadığı için arada başka bir adrese dönemez.</summary>
    public static async ValueTask<Stream> Open(string host, int port, bool outer, CancellationToken ct)
    {
        var ips = await Resolve(host, ct, outer);
        var s = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try { await s.ConnectAsync(ips, port, ct); return new NetworkStream(s, ownsSocket: true); }
        catch { s.Dispose(); throw; }
    }

    /// <summary>Kullanıcının yazdığı adresi denetler ve sonundaki / işaretini atar.</summary>
    public static string Url(string? v, string field, params string[] schemes)
    {
        v = v?.Trim() ?? "";
        if (v.Length > 1000 || !Uri.TryCreate(v, UriKind.Absolute, out var u) || !(schemes.Length > 0 ? schemes : ["https", "http"]).Contains(u.Scheme) || u.UserInfo.Length > 0) throw new ArgumentException(field + "_url_invalid");
        return v.TrimEnd('/');
    }
}
