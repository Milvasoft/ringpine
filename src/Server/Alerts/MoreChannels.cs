using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using LogServer.Access;

namespace LogServer.Alerts;

/// <summary>PagerDuty, Discord, Mattermost, ntfy, Crewhall ve Notifike: hedefin denetimi ve gönderilen istek.</summary>
public static partial class MoreChannels
{
    public static readonly string[] Kinds = ["pagerduty", "discord", "mattermost", "ntfy", "crewhall", "notifike"];
    public static readonly Dictionary<string, int> Vias = new() { ["email"] = 1, ["sms"] = 2, ["push"] = 3, ["whatsapp"] = 4 };
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    [GeneratedRegex("^[A-Za-z0-9]{32}$")] private static partial Regex RoutingKey();
    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")] private static partial Regex Topic();
    [GeneratedRegex(@"^\+?[0-9][0-9 ()-]{5,24}$")] private static partial Regex Phone();
    [GeneratedRegex("^[A-Za-z0-9._-]{1,100}$")] private static partial Regex TemplateKey();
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

        if (kind == "notifike")
        {
            // Adres sır değildir; kayıtlı anahtar başka sunucuya gönderilmez
            var to = Outbound.Url(r.Target, "channel", "https", "http");
            var via = r.Via ?? old?.Via ?? "email";
            if (!Vias.ContainsKey(via)) throw new ArgumentException("notify_via");
            if (given.Length == 0 && (old is null || old.Secret.Length == 0)) throw new ArgumentException("notify_api_key");
            if (given.Any(x => x is <= ' ' or > '~')) throw new ArgumentException("notify_api_key");
            if (given.Length == 0 && old!.Target != to) throw new ArgumentException("secret_again");
            var list = (r.To ?? "").Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToArray();
            if (list.Length is 0 or > 50 || list.Any(x => via switch { "email" => !MimeKit.MailboxAddress.TryParse(x, out var m) || m.Address != x || !x.Contains('@'), "push" => x.Length > 4096 || x.Any(char.IsWhiteSpace), _ => !Phone().IsMatch(x) })) throw new ArgumentException(via == "email" ? "email_invalid" : via == "push" ? "notify_push_to" : "notify_phone");
            var template = r.Template?.Trim() ?? "";
            if (template.Length > 0 && !TemplateKey().IsMatch(template)) throw new ArgumentException("notify_template");
            // WhatsApp, konuşma başlatan mesajda yalnızca onaylı şablona izin verir
            if (via == "whatsapp" && template.Length == 0) throw new ArgumentException("notify_template_needed");
            return new(id, kind, name, r.Enabled, to, given.Length > 0 ? p.Protect(given) : old!.Secret, Via: via, To: string.Join(", ", list), Template: template);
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

    internal static string Severity(Notice n) => n.Data.Kind is "test" or "report" ? "info" : n.Kind != "system" ? "error" : n.Data.Problem is "database" or "queue" ? "critical" : "warning";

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
            case "crewhall":
                var buttons = new[] { (o.Url, o.UrlText), (o.Ack, o.AckText) }.Where(l => l.Item1.Length > 0).Select(l => new { text = Cut(l.Item2, 80), url = l.Item1 }).ToArray();
                return Post(target, new { card = new Dictionary<string, object> { ["severity"] = ok ? "success" : Severity(n) switch { "info" => "info", "warning" => "warning", _ => "critical" }, ["title"] = Cut(o.Title, 300), ["source"] = Settings.Brand, ["buttons"] = buttons }
                    .With("subtitle", Cut(n.Data.Service + (n.Data.Env.Length > 0 ? $" ({n.Data.Env})" : ""), 300)).With("text", Cut(text, 4000)) });
            case "notifike":
                return Notifike(c, o, target, secret);
            default:
                var i = target.LastIndexOf('/');
                var actions = new[] { (o.Url, o.UrlText), (o.Ack, o.AckText) }.Where(l => l.Item1.Length > 0).Select(l => new { action = "view", label = l.Item2, url = l.Item1 }).ToArray();
                // Konu gövdede yazılır: başlıklar yalnızca ASCII taşıyabilir
                var q = Post(target[..i] + "/", new Dictionary<string, object> { ["topic"] = target[(i + 1)..], ["title"] = Cut(o.Title, 250), ["message"] = CutBytes(text.Length > 0 ? text : o.Title, 3500), ["priority"] = ok || n.Data.Kind is "test" or "report" ? 3 : 4, ["tags"] = new[] { ok ? "white_check_mark" : n.Data.Kind is "test" or "report" ? "information_source" : "rotating_light" }, ["actions"] = actions }.With("click", o.Url));
                if (secret.Length > 0) q.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
                return q;
        }
    }

    private static HttpRequestMessage Notifike(Channel c, Outgoing o, string target, string secret)
    {
        var n = o.Source;
        var text = string.Join('\n', o.Lines.Where(l => l.Length > 0));
        var values = CustomBody.Values(o);
        // WhatsApp şablon değerinde satır sonu kabul etmez
        if (c.Via == "whatsapp") foreach (var k in values.Keys.ToList()) values[k] = Cut(values[k].Replace("\n", " · "), 900);
        static object[] Pairs(IEnumerable<KeyValuePair<string, string>> v) => [.. v.Select(x => new { key = x.Key, value = x.Value })];
        var links = string.Concat(new[] { o.Url, o.Ack }.Where(l => l.Length > 0).Select(l => "\n" + l));
        var body = new Dictionary<string, object>
        {
            ["channel"] = Vias.GetValueOrDefault(c.Via, 1), ["priority"] = n.Status == "resolved" || Severity(n) == "info" ? 5 : 9, ["tags"] = new[] { Settings.Brand.ToLowerInvariant() },
            // Aynı mesaj yeniden denenirse karşı taraf ikinci kez göndermez
            ["recipients"] = c.To.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(to =>
            {
                var r = new Dictionary<string, object> { ["to"] = to, ["externalId"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"{n.Id}|{n.Ts.Ticks}|{n.Status}|{c.Id}|{to}"))) };
                if (c.Template.Length > 0) r["variables"] = Pairs(values);
                return r;
            }).ToArray(),
        };
        if (c.Template.Length > 0) body["templateKey"] = c.Template;
        else
        {
            // SMS'in konusu yoktur ve uzunluğu ücretlidir: başlık, ilk satır ve bağlantılar yeter
            if (c.Via != "sms") body["subject"] = Cut(o.Title.ReplaceLineEndings(" "), 500);
            body["body"] = c.Via switch { "email" => Sender.Html(o), "sms" => Cut(o.Title + (o.Lines.FirstOrDefault(l => l.Length > 0) is { } l ? "\n" + l : ""), 300) + links, _ => Cut(text.Length > 0 ? text : o.Title, 1000) };
        }
        if (c.Via == "push") body["data"] = Pairs(new[] { KeyValuePair.Create("url", o.Url), KeyValuePair.Create("status", n.Status) }.Where(x => x.Value.Length > 0));
        var q = Post(target + "/api/v1.0/notifications/send", body);
        q.Headers.TryAddWithoutValidation("X-Api-Key", secret);
        return q;
    }

    /// <summary>Hatayı 200 ile dönen hizmetler için: cevap kabul edilmediğini söylüyorsa nedeni, yoksa boş.</summary>
    public static string Refused(Channel c, string answer)
    {
        if (c.Kind == "webhook" && c.Body.Length > 0)
        {
            // DingTalk, WeCom ve Feishu (Lark) reddettiği mesaja da 200 der; nedeni errcode ya da code alanındadır
            try
            {
                using var d = JsonDocument.Parse(answer);
                var x = d.RootElement;
                string? Said(string code, string text) => x.ValueKind == JsonValueKind.Object && x.TryGetProperty(code, out var n) && n.ValueKind == JsonValueKind.Number && n.GetDouble() != 0 && x.TryGetProperty(text, out var t) && t.ValueKind == JsonValueKind.String ? Cut($"{n} {t.GetString()}", 200) : null;
                return Said("errcode", "errmsg") ?? Said("code", "msg") ?? "";
            }
            catch (JsonException) { return ""; }
        }

        if (c.Kind != "notifike") return "";
        try
        {
            using var d = JsonDocument.Parse(answer);
            if (d.RootElement.ValueKind == JsonValueKind.Object && d.RootElement.TryGetProperty("isSuccess", out var ok) && ok.ValueKind == JsonValueKind.True) return "";
            return d.RootElement.TryGetProperty("messages", out var m) && m.ValueKind == JsonValueKind.Array && m.GetArrayLength() > 0 && m[0].TryGetProperty("message", out var t) && t.GetString() is { Length: > 0 } said ? Cut(said, 200) : "notify_unexpected";
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return "notify_unexpected"; }
    }

    /// <summary>Deneme mesajı nöbetçinin üzerinde açık kalmasın: hemen ardından kapatılır.</summary>
    public static HttpRequestMessage? AfterTest(Channel c, Outgoing o, string target, string secret) => c.Kind == "pagerduty" && o.Source.Data.Kind == "test" ? Post(PagerUrl(target), new { routing_key = secret, event_action = "resolve", dedup_key = Dedup(o.Source) }) : null;

    private static string PagerUrl(string target) => target switch { "" or "us" => "https://events.pagerduty.com/v2/enqueue", "eu" => "https://events.eu.pagerduty.com/v2/enqueue", _ => target };
    private static Dictionary<string, object> With(this Dictionary<string, object> d, string k, string v) { if (v.Length > 0) d[k] = v; return d; }
    private static HttpRequestMessage Post(string url, object body) => new(HttpMethod.Post, url) { Content = new StringContent(JsonSerializer.Serialize(body, Web), Encoding.UTF8, "application/json") };
}
