using System.Net;
using System.Net.Sockets;

namespace LogServer.Access;

/// <summary>Yöneticinin yazdığı adreslere giden istemci. Yönlendirme izlemez ve bulut kimlik servislerinin durduğu bağlantı-yerel adreslere gitmez.</summary>
public static class Outbound
{
    public static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5), ConnectCallback = Connect }) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 2 << 20 };

    public static bool Forbidden(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        return a.IsIPv6LinkLocal || a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any) || (a.AddressFamily == AddressFamily.InterNetwork && a.GetAddressBytes() is [169, 254, ..]) || a.ToString() == "fd00:ec2::254";
    }

    public static async Task<IPAddress[]> Resolve(string host, CancellationToken ct)
    {
        var all = (await Dns.GetHostAddressesAsync(host, ct)).Where(a => !Forbidden(a)).ToArray();
        return all.Length > 0 ? all : throw new HttpRequestException("address_not_allowed");
    }

    internal static async ValueTask<Stream> Connect(SocketsHttpConnectionContext x, CancellationToken ct)
    {
        var ips = await Resolve(x.DnsEndPoint.Host, ct);
        var s = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try { await s.ConnectAsync(ips, x.DnsEndPoint.Port, ct); return new NetworkStream(s, ownsSocket: true); }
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
