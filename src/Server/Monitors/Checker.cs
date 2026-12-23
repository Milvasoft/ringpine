using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using LogServer.Access;

namespace LogServer.Monitors;

/// <param name="Error">Boşsa başarılı. Arayüzün çevirdiği kısa kod, gerekirse ardından ": ayrıntı".</param>
/// <param name="Expires">Sertifikanın bitişi.</param>
public sealed record Outcome(double Ms, int Code, string Error, DateTime? Expires)
{
    public bool Up => Error.Length == 0;
}

/// <summary>
/// Kullanıcının yazdığı adrese tek yoklama. İç ağ adreslerine izin vardır, bulut kimlik servislerine yoktur; denetim adla değil,
/// bağlanılan adresle yapılır. Vekil kullanılmaz: istek vekilden geçseydi asıl adres denetlenemezdi.
/// </summary>
public static class Checker
{
    public const int MaxBody = 1 << 20, MaxRedirects = 5;

    /// <summary>169.254.0.0/16 ve eşdeğerleri Outbound'da; burada onun dışındaki bulut adresleri ve IPv4 adresini saklayan IPv6 biçimleri.</summary>
    public static bool Forbidden(IPAddress a)
    {
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (Outbound.Forbidden(a) || a.IsIPv6Multicast) return true;
        var b = a.GetAddressBytes();
        if (b.Length == 4) return b is [100, 100, 100, 200] or [168, 63, 129, 16] or [192, 0, 0, 192] or [0, ..] or [>= 224, ..];
        if (a.Equals(IPAddress.IPv6Loopback)) return false;
        // fd00:ec2::/32 ve fd20:ce::/32: AWS ve Google'ın IPv6 bilgi servisleri
        if (b is [0xfd, 0x00, 0x0e, 0xc2, ..] or [0xfd, 0x20, 0x00, 0xce, ..]) return true;
        if (b is [0x00, 0x64, 0xff, 0x9b, ..] || b.AsSpan(0, 12).IndexOfAnyExcept((byte)0) < 0) return Forbidden(new IPAddress(b.AsSpan(12))); // NAT64 ve ::a.b.c.d
        return b is [0x20, 0x02, ..] && Forbidden(new IPAddress(b.AsSpan(2, 4))); // 6to4
    }

    /// <summary>Adın izin verilen adresleri; hiçbiri uygun değilse yoklama yapılmaz.</summary>
    /// <remarks>Başlamış ad çözme iptal edilemez; yanıt vermeyen DNS sunucusu yoklamayı süresinden uzun tutmasın diye beklemekten vazgeçilir.</remarks>
    internal static async Task<IPAddress[]> Allowed(string host, CancellationToken ct)
    {
        var ips = (IPAddress.TryParse(host.Trim('[', ']'), out var ip) ? [ip] : await Dns.GetHostAddressesAsync(host, ct).WaitAsync(ct)).Where(a => !Forbidden(a)).ToArray();
        return ips.Length > 0 ? ips : throw new ProbeException("address_not_allowed");
    }

    private static async Task<Socket> Connect(string host, int port, CancellationToken ct)
    {
        var ips = await Allowed(host, ct);
        var s = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try { await s.ConnectAsync(ips, port, ct); return s; }
        catch { s.Dispose(); throw; }
    }

    /// <param name="secrets">Parola ve başlık değerleri; yalnızca yazılan adresin kendi sunucusuna gider.</param>
    public static async Task<Outcome> Run(string kind, Target t, CancellationToken stop, Vault? secrets = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(t.Timeout));
        var clock = Stopwatch.StartNew();
        DateTime? expires = null;
        Outcome Done(string error, int code = 0, double? ms = null) => new(Math.Round(ms ?? clock.Elapsed.TotalMilliseconds, 1), code, error, expires);
        try
        {
            switch (kind)
            {
                case "ping": return Done("", 0, await Icmp.Run((await Allowed(t.Url, limit.Token))[0], limit.Token));
                case "dns":
                {
                    var found = await DnsQuery.Ask(t.Url, t.Record, t.Resolver, limit.Token);
                    return Done(found.Count == 0 ? "dns_empty" : t.Contains.Length > 0 && !found.Any(x => x.Contains(t.Contains, StringComparison.OrdinalIgnoreCase)) ? "value_differs: " + First(string.Join(", ", found.Take(5))) : "");
                }
                case "http" or "ws": break;
                default:
                {
                    var (host, port) = HostPort(t.Url);
                    using var s = await Connect(host, port, limit.Token);
                    if (kind == "tcp") return Done("");
                    await using var n = new NetworkStream(s);
                    await Handshake.Run(kind, n, limit.Token);
                    return Done("");
                }
            }

            // Her yoklama yeni bağlantı açar: ad çözme, bağlanma ve sertifika da ölçülsün
            using var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false, UseProxy = false, AutomaticDecompression = DecompressionMethods.All, MaxResponseHeadersLength = 32,
                ConnectCallback = async (x, ct) => new NetworkStream(await Connect(x.DnsEndPoint.Host, x.DnsEndPoint.Port, ct), ownsSocket: true),
                SslOptions = new SslClientAuthenticationOptions
                {
                    RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                    {
                        if (cert is not null && expires is null) expires = cert is X509Certificate2 c2 ? c2.NotAfter.ToUniversalTime() : DateTime.Parse(cert.GetExpirationDateString(), System.Globalization.CultureInfo.CurrentCulture).ToUniversalTime();
                        return errors == SslPolicyErrors.None || t.AnyCert;
                    },
                },
            };
            var own = new List<(string Name, string Value)>();
            if (t.User.Length > 0) own.Add(("Authorization", "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{t.User}:{secrets?.Password}"))));
            foreach (var h in t.Headers.Split('\n', StringSplitOptions.RemoveEmptyEntries)) if (secrets?.Headers?.GetValueOrDefault(h) is { } v) { own.RemoveAll(x => x.Name.Equals(h, StringComparison.OrdinalIgnoreCase)); own.Add((h, v)); }
            if (kind == "ws")
            {
                using var ws = new System.Net.WebSockets.ClientWebSocket();
                ws.Options.CollectHttpResponseDetails = true;
                foreach (var (name, value) in own) ws.Options.SetRequestHeader(name, value);
                using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);
                try { await ws.ConnectAsync(new Uri(t.Url), invoker, limit.Token); }
                catch (System.Net.WebSockets.WebSocketException) when ((int)ws.HttpStatusCode is > 0 and not 101) { return Done("status", (int)ws.HttpStatusCode); }
                return Done("", 101);
            }

            using var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            var (first, url, method) = (new Uri(t.Url), new Uri(t.Url), new HttpMethod(t.Method));
            for (var hop = 0; ; hop++)
            {
                using var q = new HttpRequestMessage(method, url);
                q.Headers.TryAddWithoutValidation("User-Agent", Settings.Brand + "-Monitor/1");
                q.Headers.TryAddWithoutValidation("Accept", "*/*");
                // Başlıklar, parola ve gövde başka sunucuya yönlendirilince geride kalır
                if (Same(first, url))
                {
                    if (t.Body.Length > 0 && method != HttpMethod.Get && method != HttpMethod.Head) q.Content = new StringContent(t.Body, Encoding.UTF8, t.Body.TrimStart() is ['{' or '[', ..] ? "application/json" : "text/plain");
                    foreach (var (name, value) in own)
                    {
                        q.Headers.Remove(name);
                        if (q.Headers.TryAddWithoutValidation(name, value) || q.Content is null) continue;
                        q.Content.Headers.Remove(name);
                        q.Content.Headers.TryAddWithoutValidation(name, value);
                    }
                }

                using var r = await http.SendAsync(q, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                var code = (int)r.StatusCode;
                if (!Expected(t.Expect, code) && code is 301 or 302 or 303 or 307 or 308 && r.Headers.Location is { } to)
                {
                    if (hop == MaxRedirects) return Done("too_many_redirects", code);
                    to = new Uri(url, to);
                    // Şifreli adresten şifresize ve http dışındaki şemalara gidilmez
                    if (to.Scheme is not ("http" or "https") || url.Scheme == "https" && to.Scheme == "http") return Done("redirect_refused", code);
                    if (code < 304 && method != HttpMethod.Head) method = HttpMethod.Get;
                    url = to;
                    continue;
                }

                if (!Expected(t.Expect, code)) return Done("status", code);
                if (t.JsonPath.Length > 0) return Done(await JsonProblem(r, t, limit.Token), code);
                if (t.Contains.Length > 0 && !await Has(r, t.Contains, limit.Token)) return Done("text_missing", code);
                return Done("", code);
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { return Done("timeout"); }
        catch (Exception e) when (e is HttpRequestException or IOException or SocketException or System.Net.WebSockets.WebSocketException or AuthenticationException or UriFormatException or InvalidOperationException or InvalidDataException or DecoderFallbackException) { return Done(Reason(e)); }
    }

    internal static bool Same(Uri a, Uri b) => a.Scheme == b.Scheme && a.Host.Equals(b.Host, StringComparison.OrdinalIgnoreCase) && a.Port == b.Port;

    private static async Task<string> JsonProblem(HttpResponseMessage r, Target t, CancellationToken ct)
    {
        await using var s = await r.Content.ReadAsStreamAsync(ct);
        var m = new MemoryStream();
        var buf = new byte[16384];
        for (int n; (n = await s.ReadAsync(buf, ct)) > 0; m.Write(buf, 0, n)) if (m.Length + n > MaxBody) return "json_invalid";
        var body = m.GetBuffer().AsMemory(0, (int)m.Length);
        if (t.Contains.Length > 0 && body.Span.IndexOf(Encoding.UTF8.GetBytes(t.Contains)) < 0) return "text_missing";
        try
        {
            using var d = System.Text.Json.JsonDocument.Parse(body);
            // Bulunan değer yazılmaz: yoklama, iç sunucuların içeriğini okumaya yaramasın
            return Find(d.RootElement, t.JsonPath) is not { } v ? "json_missing" : t.JsonValue.Length > 0 && v != t.JsonValue ? "json_differs" : "";
        }
        catch (System.Text.Json.JsonException) { return "json_invalid"; }
    }

    /// <summary>"data.items[0].state" gibi bir yolun parçaları.</summary>
    /// <exception cref="ArgumentException">json_path_invalid</exception>
    internal static List<string> Steps(string path)
    {
        var p = path.StartsWith('$') ? path[1..].TrimStart('.') : path;
        var l = new List<string>();
        foreach (var part in p.Split('.'))
        {
            var i = part.IndexOf('[');
            if (i != 0) l.Add(i < 0 ? part : part[..i]);
            for (; i >= 0; i = part.IndexOf('[', i + 1))
            {
                var end = part.IndexOf(']', i);
                if (end < 0 || !int.TryParse(part.AsSpan(i + 1, end - i - 1), System.Globalization.NumberStyles.None, null, out var n) || end + 1 < part.Length && part[end + 1] != '[') throw new ArgumentException("json_path_invalid");
                l.Add("[" + n);
            }
        }

        // Yalnız yol: işlev ve karşılaştırma yazan biri hiç tutmayacak bir kontrol kurmasın
        return l.Count <= 30 && l.All(x => x.Length > 0 && x.IndexOfAny([.. "]()*'\"`=<>&|?{}+,!^~"]) < 0) ? l : throw new ArgumentException("json_path_invalid");
    }

    internal static string? Find(System.Text.Json.JsonElement v, string path)
    {
        foreach (var s in Steps(path))
            if (s[0] == '[') { var n = int.Parse(s.AsSpan(1)); if (v.ValueKind != System.Text.Json.JsonValueKind.Array || n >= v.GetArrayLength()) return null; v = v[n]; }
            else if (v.ValueKind != System.Text.Json.JsonValueKind.Object || !v.TryGetProperty(s, out v)) return null;
        return v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : v.GetRawText();
    }

    private static string Reason(Exception e)
    {
        for (var x = e; x is not null; x = x.InnerException)
            switch (x)
            {
                case ProbeException: return x.Message;
                case AuthenticationException: return "tls: " + First(x.InnerException?.Message ?? x.Message);
                case SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain }: return "dns";
                case SocketException { SocketErrorCode: SocketError.ConnectionRefused }: return "refused";
                case SocketException { SocketErrorCode: SocketError.NetworkUnreachable or SocketError.HostUnreachable }: return "unreachable";
            }
        return "connection: " + First(e.Message);
    }

    private static string First(string v) { v = v.Split('\n')[0].Trim(); return v.Length > 200 ? v[..200] : v; }

    /// <summary>Metin en çok 1 MB içinde aranır; parça sınırına denk gelen metin de bulunsun diye her okumada öncekinin sonu tutulur.</summary>
    private static async Task<bool> Has(HttpResponseMessage r, string text, CancellationToken ct)
    {
        await using var s = await r.Content.ReadAsStreamAsync(ct);
        var want = Encoding.UTF8.GetBytes(text);
        var buf = new byte[want.Length + 16384];
        for (int kept = 0, total = 0; total < MaxBody;)
        {
            var n = await s.ReadAsync(buf.AsMemory(kept, Math.Min(buf.Length - kept, MaxBody - total)), ct);
            if (n == 0) return false;
            total += n;
            var have = kept + n;
            if (buf.AsSpan(0, have).IndexOf(want) >= 0) return true;
            kept = Math.Min(have, want.Length - 1);
            buf.AsSpan(have - kept, kept).CopyTo(buf);
        }

        return false;
    }

    public static bool Expected(string ranges, int code) => Codes(ranges).Any(r => code >= r.From && code <= r.To);

    /// <exception cref="ArgumentException">expect_invalid</exception>
    public static List<(int From, int To)> Codes(string? ranges)
    {
        var l = (ranges ?? "").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Select(p =>
        {
            var x = p.Split('-');
            return x.Length <= 2 && x.All(v => v.Length == 3 && v.All(char.IsAsciiDigit)) && (int.Parse(x[0]), int.Parse(x[^1])) is var (a, b) && a is >= 100 and <= 599 && b >= a && b <= 599 ? (a, b) : throw new ArgumentException("expect_invalid");
        }).ToList();
        return l.Count is > 0 and <= 20 ? l : throw new ArgumentException("expect_invalid");
    }

    /// <exception cref="ArgumentException">target_invalid</exception>
    public static (string Host, int Port) HostPort(string? v)
    {
        v = v?.Trim() ?? "";
        var i = v.LastIndexOf(':');
        if (i <= 0 || v.Length > 300 || !int.TryParse(v[(i + 1)..], System.Globalization.NumberStyles.None, null, out var port) || port is < 1 or > 65535) throw new ArgumentException("target_invalid");
        var host = v[..i];
        if (host.StartsWith('[') != host.EndsWith(']') || Uri.CheckHostName(host.Trim('[', ']')) is UriHostNameType.Unknown or UriHostNameType.Basic || !host.StartsWith('[') && host.Contains(':')) throw new ArgumentException("target_invalid");
        return (host.Trim('[', ']'), port);
    }

    /// <exception cref="ArgumentException">target_invalid</exception>
    public static string Url(string? v, params string[] schemes)
    {
        v = v?.Trim() ?? "";
        return v.Length <= 2000 && Uri.TryCreate(v, UriKind.Absolute, out var u) && (schemes.Length > 0 ? schemes : ["http", "https"]).Contains(u.Scheme) && u.UserInfo.Length == 0 && u.Host.Length > 0 ? v : throw new ArgumentException("target_invalid");
    }
}
