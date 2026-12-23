using System.Text;
using System.Text.RegularExpressions;

namespace LogServer.Status;

/// <summary>Yöneticinin genel anahtarı. Kapalıyken hiçbir durum sayfası cevap vermez.</summary>
public sealed record StatusRules(bool Enabled = false);

/// <param name="Slug">/status/ altındaki adresi.</param>
/// <param name="Language">en, tr, zh, fr ya da auto: ziyaretçinin tarayıcısından okunur.</param>
/// <param name="Password">"tuz.özet"; boşsa sayfa herkese açıktır.</param>
/// <param name="Host">Doluysa bu adla gelen istekler yalnızca bu sayfayı görür, uygulamanın kalanına ulaşamaz.</param>
/// <param name="AutoAfter">Yoklama bu kadar dakika kapalı kalırsa olay kendiliğinden açılır.</param>
/// <param name="MailChannel">Abonelere yazarken SMTP ayarı kullanılacak e-posta kanalı; boşsa e-posta aboneliği yoktur.</param>
public sealed record StatusPage(string Id, string Name, string Slug, string Description, bool Published, string Theme, string Language, int Days, StatusGroup[] Groups, DateTime Created, string Password = "", string Host = "", bool Index = false, bool AutoIncidents = false, int AutoAfter = 2, string MailChannel = "", string LogoHash = "")
{
    public IEnumerable<StatusPart> Parts => Groups.SelectMany(g => g.Parts);
}

public sealed record StatusGroup(string Name, StatusPart[] Parts);

/// <param name="Key">Adreslerde görünen ad; bir kez üretilir, görünen ad değişse de aynı kalır.</param>
/// <param name="Monitor">Boşsa durumu yalnızca yazılan olaylar belirler.</param>
public sealed record StatusPart(string Key, string Name, string Monitor = "");

/// <param name="Impact">degraded ya da down</param>
public sealed record Affected(string Key, string Impact);

/// <param name="State">investigating, identified, monitoring, resolved; bakım notunda boş.</param>
/// <param name="Notify">Abonelere gönderilir.</param>
public sealed record IncidentUpdate(string Id, DateTime At, string State, string Text, bool Notify, string By = "");

/// <param name="Kind">incident ya da maintenance</param>
/// <param name="From">Bakımın başlangıcı; olayda başladığı an.</param>
/// <param name="To">Bakımın bitişi; olayda çözüldüğü an, sürüyorsa boş.</param>
/// <param name="Auto">Yoklamanın açtığı olayda "bileşen|uyarının zamanı"; aynı kesinti ikinci kez olay açmaz.</param>
public sealed record Incident(string Id, string Page, string Kind, string Title, Affected[] Affected, DateTime From, DateTime? To, IncidentUpdate[] Updates, string Auto = "")
{
    public bool Maintenance => Kind == "maintenance";
    public string State(DateTime now) => Maintenance ? now < From ? "planned" : now < To ? "running" : "done" : To is not null ? "resolved" : Updates.LastOrDefault(u => u.State.Length > 0)?.State ?? "investigating";
    public bool Open(DateTime now) => Maintenance ? now >= From && now < To : To is null;
}

/// <param name="Email">Korunmuş adres.</param>
public sealed record Subscriber(string Page, string Email, string Language, DateTime At);

// ---- dışarıya çıkan görüntü. Sayfa, JSON, besleme ve rozet yalnızca bunlardan üretilir; adres, hata metni, iç kimlik ve proje adı bu türlerde yer almaz.

public sealed record View(string Name, string Description, string Logo, int Days, string State, ViewGroup[] Groups, ViewIncident[] Open, ViewIncident[] Planned, ViewIncident[] Past, DateTime At);
public sealed record ViewGroup(string Name, ViewPart[] Parts);
/// <param name="Uptime">0-100; hiç yoklanmadıysa boş.</param>
public sealed record ViewPart(string Key, string Name, string State, double? Uptime, ViewDay[] Bars);
public sealed record ViewDay(DateOnly Date, string Level, double? Uptime);
public sealed record ViewIncident(string Id, bool Maintenance, string Title, string State, DateTime From, DateTime? To, string[] Affected, ViewUpdate[] Updates);
public sealed record ViewUpdate(DateTime At, string State, string Text);

/// <summary>Bir günün yoklamaları. İşlerde birim saniyedir: geçen süre ve sorunlu süre.</summary>
public readonly record struct Day(long All, long Bad);
/// <param name="State">ok, down, unknown</param>
public sealed record Facts(string State, IReadOnlyDictionary<DateOnly, Day> Days);

public static partial class StatusMath
{
    [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,58}[a-z0-9])?$")] public static partial Regex SlugFormat();
    [GeneratedRegex(@"^(?=.{4,253}$)(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z](?:[a-z0-9-]{0,61}[a-z0-9])$")] public static partial Regex HostFormat();

    private static readonly string[] Order = ["ok", "unknown", "maintenance", "degraded", "down"];
    public static string Worst(string a, string b) => Array.IndexOf(Order, a) >= Array.IndexOf(Order, b) ? a : b;
    public static string Level(Day d) => d.All <= 0 ? "none" : d.Bad <= 0 ? "ok" : d.Bad * 10 >= d.All ? "down" : "degraded";
    /// <summary>Aşağı yuvarlanır: tek bir hata bile varsa %100 yazmaz.</summary>
    public static double? Share(long all, long bad) => all <= 0 ? null : Math.Floor((all - Math.Min(bad, all)) * 10000.0 / all) / 100;

    public static string Overall(IReadOnlyList<string> parts, bool incident)
    {
        var down = parts.Count(x => x == "down");
        if (down > 0) return down == parts.Count ? "down" : "partial";
        if (parts.Contains("degraded") || incident) return "degraded";
        if (parts.Contains("maintenance")) return "maintenance";
        return parts.Count > 0 && parts.All(x => x == "unknown") ? "unknown" : "ok";
    }

    /// <summary>Uyarı açılış ve kapanışlarından günlük sorunlu saniye. Bilinen ilk günden öncesi boş kalır.</summary>
    /// <param name="planned">Eskiden yeniye bakımlar; içlerinde geçen süre sorunlu sayılmaz.</param>
    public static Dictionary<DateOnly, Day> Seconds(IEnumerable<(DateTime Ts, bool Bad)> turns, DateOnly? first, bool badBefore, DateTime from, DateTime now, IReadOnlyList<(DateTime From, DateTime To)>? planned = null)
    {
        var bad = new Dictionary<DateOnly, long>();
        void Span(DateTime a, DateTime b)
        {
            foreach (var x in planned ?? []) if (x.From < b && x.To > a) { Add(a, x.From); a = x.To; }
            Add(a, b);
        }
        void Add(DateTime a, DateTime b)
        {
            for (var d = a < from ? from : a; d < b;)
            {
                var end = d.Date.AddDays(1) < b ? d.Date.AddDays(1) : b;
                var k = DateOnly.FromDateTime(d);
                bad[k] = bad.GetValueOrDefault(k) + (long)(end - d).TotalSeconds;
                d = end;
            }
        }
        DateTime? open = badBefore ? from : null;
        foreach (var (ts, b) in turns) if (b) open ??= ts; else if (open is { } o) { Span(o, ts); open = null; }
        if (open is { } on) Span(on, now);
        if (bad.Count > 0 && (first is null || bad.Keys.Min() < first)) first = bad.Keys.Min();
        var all = new Dictionary<DateOnly, Day>();
        if (first is not { } start) return all;
        for (var d = start > DateOnly.FromDateTime(from) ? start : DateOnly.FromDateTime(from); d <= DateOnly.FromDateTime(now); d = d.AddDays(1))
            all[d] = new(Math.Max(1, (long)((d == DateOnly.FromDateTime(now) ? now : d.AddDays(1).ToDateTime(default)) - d.ToDateTime(default)).TotalSeconds), bad.GetValueOrDefault(d));
        return all;
    }

    /// <summary>Yoklama sonuçlarından ve yazılan olaylardan dışarıya gösterilecek görüntü.</summary>
    public static View Compose(StatusPage p, IReadOnlyList<Incident> incidents, IReadOnlyDictionary<string, Facts> facts, DateTime now)
    {
        var names = p.Parts.ToDictionary(x => x.Key, x => x.Name);
        var today = DateOnly.FromDateTime(now);
        var groups = p.Groups.Where(g => g.Parts.Length > 0).Select(g => new ViewGroup(g.Name, [.. g.Parts.Select(x =>
        {
            var f = x.Monitor.Length == 0 ? null : facts.GetValueOrDefault(x.Monitor);
            var mine = incidents.Where(i => i.Affected.Any(a => a.Key == x.Key)).ToList();
            var state = x.Monitor.Length == 0 ? "ok" : f?.State ?? "unknown";
            foreach (var i in mine.Where(i => !i.Maintenance && i.Open(now))) state = Worst(state, i.Affected.First(a => a.Key == x.Key).Impact);
            // Bakım sürerken yoklamanın düşmesi beklenir
            if (mine.Any(i => i.Maintenance && i.Open(now))) state = "maintenance";
            var bars = Enumerable.Range(0, p.Days).Select(n => today.AddDays(n - p.Days + 1)).Select(d =>
            {
                var day = f?.Days.GetValueOrDefault(d) ?? default;
                var level = x.Monitor.Length > 0 ? Level(day) : d < DateOnly.FromDateTime(p.Created) ? "none" : "ok";
                foreach (var i in mine.Where(i => !i.Maintenance && DateOnly.FromDateTime(i.From) <= d && DateOnly.FromDateTime(i.To ?? now) >= d)) level = i.Affected.First(a => a.Key == x.Key).Impact is "down" || level == "down" ? "down" : "degraded";
                return new ViewDay(d, level, Share(day.All, day.Bad));
            }).ToArray();
            var seen = f?.Days.Where(d => d.Key > today.AddDays(-p.Days) && d.Key <= today).Select(d => d.Value).ToList() ?? [];
            return new ViewPart(x.Key, x.Name, state, Share(seen.Sum(d => d.All), seen.Sum(d => d.Bad)), bars);
        })])).ToArray();

        ViewIncident Show(Incident i) => new(i.Id, i.Maintenance, i.Title, i.State(now), i.From, i.To, [.. i.Affected.Where(a => names.ContainsKey(a.Key)).Select(a => names[a.Key])], [.. i.Updates.OrderByDescending(u => u.At).Select(u => new ViewUpdate(u.At, u.State, u.Text))]);
        var open = incidents.Where(i => i.Open(now)).OrderByDescending(i => i.From).ToList();
        return new(p.Name, p.Description, p.LogoHash.Length > 0 ? p.LogoHash[..12] : "", p.Days, Overall([.. groups.SelectMany(g => g.Parts).Select(x => x.State)], open.Any(i => !i.Maintenance)), groups,
            [.. open.Take(30).Select(Show)],
            [.. incidents.Where(i => i.Maintenance && i.From > now).OrderBy(i => i.From).Take(20).Select(Show)],
            [.. incidents.Where(i => !i.Open(now) && i.From <= now && i.To > now.AddDays(-p.Days)).OrderByDescending(i => i.From).Take(50).Select(Show)], now);
    }

    private const string From = "ıİşșğüöçéèêëēėęàâäáãåāăąîïíìīįôóòõőøōûùúůűūųñńňýÿžźżščćřěłľĺśďđťțţķģļņ", To = "iissguoceeeeeeeaaaaaaaaaiiiiiiooooooouuuuuuunnnyyzzzsccrelllsddtttkgln";
    /// <summary>Görünen addan adres parçası; Latin harfi yoksa adın özetinden kısa ve hep aynı bir ad üretilir.</summary>
    public static string KeyOf(string name, ICollection<string> used)
    {
        var b = new StringBuilder();
        foreach (var raw in name.ToLowerInvariant().Replace("ß", "ss").Replace("æ", "ae").Replace("œ", "oe").Replace("þ", "th").Replace("ð", "d"))
        {
            // Unicode ayrıştırması kültürsüz çalışan sunucuda iş görmez
            var at = From.IndexOf(raw);
            var ch = at < 0 ? raw : To[at];
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9') b.Append(ch);
            else if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.NonSpacingMark && b.Length > 0 && b[^1] != '-') b.Append('-');
            if (b.Length == 40) break;
        }
        var key = b.ToString().Trim('-') is { Length: > 0 } s ? s : "part-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(name)), 0, 3);
        for (var n = 1; ; n++) if ((n == 1 ? key : $"{key}-{n}") is var k && !used.Contains(k)) return k;
    }

    /// <summary>Türü içeriğinden okunur; gönderenin söylediğine bakılmaz. SVG betik taşıyabildiği için kabul edilmez.</summary>
    public static string? ImageType(ReadOnlySpan<byte> b) =>
        b.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) ? "image/png"
        : b.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? "image/jpeg"
        : b.StartsWith("GIF87a"u8) || b.StartsWith("GIF89a"u8) ? "image/gif"
        : b.Length > 12 && b.StartsWith("RIFF"u8) && b[8..].StartsWith("WEBP"u8) ? "image/webp" : null;

    /// <summary>Aynı kutuya giden yazılışlar (a.b+x@ ve ab@) tek ada iner; yalnızca sınır saymak içindir, yollarken kullanılmaz.</summary>
    public static string Mailbox(string email)
    {
        var v = email.ToLowerInvariant();
        var at = v.IndexOf('@');
        var name = v[..at].Split('+')[0].Replace(".", "");
        return (name.Length > 0 ? name : v[..at]) + v[at..];
    }

    /// <summary>Düz e-posta adresi; görünen ad, birden çok adres ve satır sonu kabul edilmez.</summary>
    public static string? Email(string? v)
    {
        v = v?.Trim() ?? "";
        if (v.Length is < 6 or > 254 || v.Any(ch => ch <= ' ' || ch is '|' or '<' or '>' or ',' or ';' or '"' or '(' or ')' or '\\' || char.IsControl(ch)) || v.Count(ch => ch == '@') != 1) return null;
        var at = v.IndexOf('@');
        return at is > 0 and <= 64 && HostFormat().IsMatch(v[(at + 1)..].ToLowerInvariant()) ? v[..at] + "@" + v[(at + 1)..].ToLowerInvariant() : null;
    }
}

/// <summary>Pencere başına istek sınırı. Bellek sınırlıdır: yer kalmayınca yeni gelen, <paramref name="open"/> değilse reddedilir.</summary>
public sealed class Limiter(int max, TimeSpan window, bool open = false, int keys = 20_000)
{
    private readonly int _max = max, _keys = keys;
    private readonly long _window = (long)window.TotalMilliseconds;
    private readonly bool _open = open;
    private readonly Dictionary<string, int> _seen = [];
    private long _until;

    public bool Take(string key)
    {
        lock (_seen)
        {
            var now = Environment.TickCount64;
            if (now >= _until) { _seen.Clear(); _until = now + _window; }
            if (!_seen.TryGetValue(key, out var n) && _seen.Count >= _keys) return _open;
            if (n >= _max) return false;
            _seen[key] = n + 1;
            return true;
        }
    }

    /// <summary>Bu bilgisayar ya da iç ağ.</summary>
    public static bool Near(System.Net.IPAddress? ip)
    {
        if (ip is null || System.Net.IPAddress.IsLoopback(ip)) return true;
        var b = (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).GetAddressBytes();
        return b.Length == 4 ? b[0] == 10 || b[0] == 172 && b[1] is >= 16 and < 32 || b[0] == 192 && b[1] == 168 : (b[0] & 0xfe) == 0xfc || b[0] == 0xfe && (b[1] & 0xc0) == 0x80;
    }
    /// <summary>IPv6'da bir müşteriye bütün bir /64 verilir; adres adres sayılsa sınırın anlamı kalmaz.</summary>
    public static string Of(System.Net.IPAddress? a)
    {
        if (a is null) return "";
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        return a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? Convert.ToHexString(a.GetAddressBytes(), 0, 8) : a.ToString();
    }
}
