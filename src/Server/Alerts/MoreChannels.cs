using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using LogServer.Access;

namespace LogServer.Alerts;

/// <summary>PagerDuty, Discord, Mattermost ve ntfy: hedefin denetimi ve gönderilen istek.</summary>
public static partial class MoreChannels
{
    public static readonly string[] Kinds = ["pagerduty", "discord", "mattermost", "ntfy"];
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    [GeneratedRegex("^[A-Za-z0-9]{32}$")] private static partial Regex RoutingKey();
    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")] private static partial Regex Topic();
    [GeneratedRegex(@"[\\*_~`|>\[\]#]")] private static partial Regex Marks();

    public static Channel Build(Protector p, Channel? old, string kind, string id, string name, string given, AlertEndpoints.ChannelRequest r)
    {
        if (kind == "pagerduty")
        {
            // Hedef bölge adıdır; aynı arayüzü konuşan başka bir hizmet için tam adres yazılabilir. Sır değildir.
            var to = r.Target?.Trim() ?? "";
            if (to is not ("" or "us" or "eu")) to = Outbound.Url(to, "channel");
            if (to == "us") to = "";
            if (given.Length > 0 && !RoutingKey().IsMatch(given)) throw new ArgumentException("notify_routing_key");
            if (given.Length == 0 && old is null) throw new ArgumentException("notify_routing_key");
            if (given.Length == 0 && old!.Target != to) throw new ArgumentException("secret_again");
            return new(id, kind, name, r.Enabled, to, given.Length > 0 ? p.Protect(given) : old!.Secret);
        }

        var before = p.Reveal(old?.Target);
        var url = string.IsNullOrWhiteSpace(r.Target) && old is not null ? before : Outbound.Url(r.Target, "channel", kind == "discord" ? ["https"] : ["https", "http"]);
        var at = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u : throw new ArgumentException("channel_url_invalid");
        if (kind == "discord" && !at.AbsolutePath.Contains("/api/webhooks/", StringComparison.Ordinal)) throw new ArgumentException("notify_discord_url");
        if (kind == "mattermost" && !at.AbsolutePath.Contains("/hooks/", StringComparison.Ordinal)) throw new ArgumentException("notify_mattermost_url");
        if (kind == "ntfy" && (at.Query.Length > 0 || !Topic().IsMatch(at.Segments[^1]))) throw new ArgumentException("notify_ntfy_url");
        if (kind != "ntfy") return new(id, kind, name, r.Enabled, p.Protect(url), "");
        // Sunucu değişirse kayıtlı anahtar yeni sunucuya gönderilmez
        if (given.Length == 0 && old is { Secret.Length: > 0 } && (!Uri.TryCreate(before, UriKind.Absolute, out var b) || b.Authority != at.Authority || b.Scheme != at.Scheme)) throw new ArgumentException("secret_again");
        return new(id, kind, name, r.Enabled, p.Protect(url), given.Length > 0 ? p.Protect(given) : old?.Secret ?? "");
    }

    internal static string Cut(string v, int max) => v.Length > max ? v[..(max - 1)] + "…" : v;
    /// <summary>Sınırı bayt olan yerler için: Türkçe ve Çince harfler birden çok bayt tutar.</summary>
    private static string CutBytes(string v, int max)
    {
        if (Encoding.UTF8.GetByteCount(v) <= max) return v;
        int bytes = 3, end = 0;
        foreach (var r in v.EnumerateRunes()) { if ((bytes += r.Utf8SequenceLength) > max) break; end += r.Utf16SequenceLength; }
        return v[..end] + "…";
    }
    private static string Plain(string v) => Marks().Replace(v, @"\$0");
    /// <summary>Loglardaki "@channel" herkesi çağırmasın diye işaretten sonra görünmez bir boşluk konur.</summary>
    private static string Quiet(string v) => Plain(v).Replace("@", "@\u200b");

    /// <summary>Aynı sorunun açılışı ve kapanışı aynı anahtarı taşır; tek seferlik bildirimlerde anahtar hatanın kendisidir.</summary>
    public static string Dedup(Notice n)
    {
        var d = n.Data;
        var what = n.Status == "event" && d.Patterns is [{ } p, ..] ? $"{d.Project}/{d.Service}/{d.Env}/{p.Id}" : n.Kind == "system" ? $"{d.Problem}/{d.Host}/{(n.Status == "event" ? n.Id : "")}" : n.Status == "event" ? n.Id : d.Kind == "host" ? $"{d.Problem}/{d.Host}" : ""; // makine uyarısı makine başına açılıp kapanır
        return Cut($"{Settings.Brand.ToLowerInvariant()}/{(n.RuleId.Length > 0 ? n.RuleId : n.Data.Kind)}/{what}".TrimEnd('/'), 255);
    }

    private static string Severity(Notice n) => n.Data.Kind is "test" or "report" ? "info" : n.Kind != "system" ? "error" : n.Data.Problem is "database" or "queue" ? "critical" : "warning";

    public static HttpRequestMessage Request(Channel c, Outgoing o, string target, string secret)
    {
        var n = o.Source;
        var text = string.Join('\n', o.Lines.Where(l => l.Length > 0));
        var ok = n.Status == "resolved";
        switch (c.Kind)
        {
            case "pagerduty":
                var links = new[] { (o.Url, o.UrlText), (o.Ack, o.AckText) }.Where(l => l.Item1.Length > 0).Select(l => new { href = l.Item1, text = l.Item2 }).ToArray();
                return Post(PagerUrl(target), ok ? new { routing_key = secret, event_action = "resolve", dedup_key = Dedup(n) } : new
                {
                    routing_key = secret, event_action = "trigger", dedup_key = Dedup(n), client = Settings.Brand, client_url = o.Url, links,
                    payload = new { summary = Cut(o.Title, 1024), source = n.Data.Service.Length > 0 ? n.Data.Service : n.Data.Host.Length > 0 ? n.Data.Host : Settings.Brand, severity = Severity(n), timestamp = n.Ts, component = n.Data.Service, group = n.Data.Project is "*" ? "" : n.Data.Project, @class = n.Data.Kind, custom_details = new { text = Cut(text, 8000), rule = n.Data.Rule, env = n.Data.Env, notice = n.Id } },
                });
            case "discord":
                var more = string.Join(" · ", new[] { (o.Url, o.UrlText), (o.Ack, o.AckText) }.Where(l => l.Item1.Length > 0).Select(l => $"[{Plain(l.Item2)}]({l.Item1})"));
                return Post(target, new { allowed_mentions = new { parse = Array.Empty<string>() }, embeds = new[] { new { title = Cut(Plain(o.Title), 256), description = Cut(Plain(text), Math.Clamp(4000 - more.Length, 200, 3500)) +(more.Length > 0 ? "\n\n" + more : ""), color = ok ? 0x16A34A : n.Data.Kind is "test" or "report" ? 0x737373 : 0xDC2626 } } });
            case "mattermost":
                return Post(target, new { text = $"**{Quiet(o.Title)}**\n{Cut(Quiet(text), 12000)}" + string.Concat(new[] { (o.Url, o.UrlText), (o.Ack, o.AckText) }.Where(l => l.Item1.Length > 0).Select(l => $"\n[{Plain(l.Item2)}]({l.Item1})")) });
            default:
                var i = target.LastIndexOf('/');
                var actions = new[] { (o.Url, o.UrlText), (o.Ack, o.AckText) }.Where(l => l.Item1.Length > 0).Select(l => new { action = "view", label = l.Item2, url = l.Item1 }).ToArray();
                // Konu gövdede yazılır: başlıklar yalnızca ASCII taşıyabilir
                var q = Post(target[..i] + "/", new Dictionary<string, object> { ["topic"] = target[(i + 1)..], ["title"] = Cut(o.Title, 250), ["message"] = CutBytes(text.Length > 0 ? text : o.Title, 3500), ["priority"] = ok || n.Data.Kind is "test" or "report" ? 3 : 4, ["tags"] = new[] { ok ? "white_check_mark" : n.Data.Kind is "test" or "report" ? "information_source" : "rotating_light" }, ["actions"] = actions }.With("click", o.Url));
                if (secret.Length > 0) q.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
                return q;
        }
    }

    /// <summary>Deneme mesajı nöbetçinin üzerinde açık kalmasın: hemen ardından kapatılır.</summary>
    public static HttpRequestMessage? AfterTest(Channel c, Outgoing o, string target, string secret) => c.Kind == "pagerduty" && o.Source.Data.Kind == "test" ? Post(PagerUrl(target), new { routing_key = secret, event_action = "resolve", dedup_key = Dedup(o.Source) }) : null;

    private static string PagerUrl(string target) => target switch { "" or "us" => "https://events.pagerduty.com/v2/enqueue", "eu" => "https://events.eu.pagerduty.com/v2/enqueue", _ => target };
    private static Dictionary<string, object> With(this Dictionary<string, object> d, string k, string v) { if (v.Length > 0) d[k] = v; return d; }
    private static HttpRequestMessage Post(string url, object body) => new(HttpMethod.Post, url) { Content = new StringContent(JsonSerializer.Serialize(body, Web), Encoding.UTF8, "application/json") };
}
