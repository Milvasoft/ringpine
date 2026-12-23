using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using LogServer.Access;
using LogServer.Storage;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace LogServer.Alerts;

/// <summary>Bildirimin dışarı giden hali.</summary>
public sealed record Outgoing(string Title, string[] Lines, string Url, string UrlText, Notice Source);

/// <summary>Bildirimleri kanallara yollar. Arka planda üç kez dener; başaramazsa zile düşer.</summary>
public sealed class Sender(MetaStore meta, Protector protector, Notices notices, ILogger<Sender> log)
{
    private readonly MetaStore _meta = meta;
    private readonly Protector _protector = protector;
    private readonly Notices _notices = notices;
    private readonly ILogger<Sender> _log = log;
    private readonly ConcurrentDictionary<string, bool> _broken = new();

    public void Send(Notice n, IEnumerable<string> channels)
    {
        var g = _meta.General;
        foreach (var c in _meta.Channels.Where(x => x.Enabled && channels.Contains(x.Id))) _ = Task.Run(() => Deliver(c, Render(n, g)));
    }

    private async Task Deliver(Channel c, Outgoing o)
    {
        for (var attempt = 0; ; attempt++)
        {
            var error = await Try(c, o);
            if (error.Length == 0) { _broken.TryRemove(c.Id, out _); await Record(c, ""); return; }
            _log.LogWarning("Channel {Channel} did not take the notification (attempt {Attempt}): {Error}", c.Name, attempt + 1, error);
            if (attempt == 2)
            {
                await Record(c, error);
                if (_broken.TryAdd(c.Id, true)) await _notices.Add(new(Guid.NewGuid().ToString("N"), DateTime.UtcNow, "", "system", "event", new(c.Name, "system", Problem: "channel", Detail: error)));
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(attempt == 0 ? 5 : 30));
        }
    }

    private async Task Record(Channel c, string error)
    {
        try { await _meta.Put("chstat", c.Id, JsonSerializer.Serialize(new { time = DateTime.UtcNow, error }, Json.Relaxed)); }
        catch (Exception e) when (e is ClickHouseException or HttpRequestException or TaskCanceledException) { /* yalnızca bilgi */ }
    }

    /// <summary>Tek deneme. Boş dönerse gönderildi.</summary>
    public async Task<string> Try(Channel c, Outgoing o)
    {
        try
        {
            if (c.Kind == "email") { await Mail(c, o); return ""; }
            using var q = Request(c, o, _protector.Reveal(c.Target), _protector.Reveal(c.Secret));
            using var r = await Outbound.Http.SendAsync(q);
            if (r.IsSuccessStatusCode) return "";
            var body = await r.Content.ReadAsStringAsync();
            return $"HTTP {(int)r.StatusCode} {(body.Length > 200 ? body[..200] : body)}".Trim();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or InvalidOperationException or UriFormatException or System.Net.Sockets.SocketException or MailKit.ProtocolException or MailKit.CommandException or MailKit.Security.AuthenticationException or SslHandshakeException or FormatException)
        {
            return e is TaskCanceledException ? "timeout" : e.Message.Split('\n')[0];
        }
    }

    internal static HttpRequestMessage Request(Channel c, Outgoing o, string target, string secret)
    {
        static string Slack(string v) => v.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        var text = o.Title + "\n" + string.Join('\n', o.Lines) + (o.Url.Length > 0 ? "\n" + o.Url : "");
        object body = c.Kind switch
        {
            "slack" => new { text = $"*{Slack(o.Title)}*\n{Slack(string.Join('\n', o.Lines))}" + (o.Url.Length > 0 ? $"\n<{o.Url}|{Slack(o.UrlText)}>" : ""), unfurl_links = false },
            "gchat" => new { text },
            "telegram" => new { chat_id = target, text, link_preview_options = new { is_disabled = true } },
            "teams" => new { type = "message", attachments = new[] { new { contentType = "application/vnd.microsoft.card.adaptive", content = Card(o) } } },
            _ => new { id = o.Source.Id, time = o.Source.Ts, status = o.Source.Status, title = o.Title, text = string.Join('\n', o.Lines), url = o.Url, data = o.Source.Data },
        };
        var json = JsonSerializer.Serialize(body, new JsonSerializerOptions(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        var q = new HttpRequestMessage(HttpMethod.Post, c.Kind == "telegram" ? $"https://api.telegram.org/bot{secret}/sendMessage" : target) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (c.Kind == "webhook" && secret.Length > 0)
        {
            // Alıcı "zaman.gövde" metnini aynı anahtarla imzalayıp karşılaştırır
            var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            q.Headers.Add($"X-{Settings.Brand}-Timestamp", t);
            q.Headers.Add($"X-{Settings.Brand}-Signature", "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(t + "." + json))));
        }

        return q;
    }

    private static Dictionary<string, object> Card(Outgoing o)
    {
        var body = new List<object> { new { type = "TextBlock", text = o.Title, weight = "Bolder", size = "Medium", wrap = true } };
        body.AddRange(o.Lines.Where(l => l.Length > 0).Select(l => new { type = "TextBlock", text = l, wrap = true, spacing = "Small" }));
        var card = new Dictionary<string, object> { ["type"] = "AdaptiveCard", ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json", ["version"] = "1.4", ["body"] = body };
        if (o.Url.Length > 0) card["actions"] = new[] { new { type = "Action.OpenUrl", title = o.UrlText, url = o.Url } };
        return card;
    }

    private async Task Mail(Channel c, Outgoing o)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var m = new MimeMessage { Subject = o.Title };
        m.From.Add(MailboxAddress.Parse(c.From));
        foreach (var a in c.Target.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) m.To.Add(MailboxAddress.Parse(a));
        static string H(string v) => System.Net.WebUtility.HtmlEncode(v);
        m.Body = new BodyBuilder
        {
            TextBody = string.Join('\n', o.Lines) + (o.Url.Length > 0 ? "\n\n" + o.Url : ""),
            HtmlBody = $"<div style=\"font:15px/1.5 -apple-system,Segoe UI,Roboto,sans-serif;color:#171717;max-width:640px\"><h2 style=\"font-size:18px;margin:0 0 12px\">{H(o.Title)}</h2>{string.Concat(o.Lines.Where(l => l.Length > 0).Select(l => $"<p style=\"margin:0 0 8px\">{H(l)}</p>"))}{(o.Url.Length > 0 ? $"<p style=\"margin:16px 0 0\"><a href=\"{H(o.Url)}\" style=\"color:#0e6a4c\">{H(o.UrlText)}</a></p>" : "")}</div>",
        }.ToMessageBody();
        await Outbound.Resolve(c.Host, cts.Token);
        using var s = new SmtpClient { Timeout = 15_000 };
        await s.ConnectAsync(c.Host, c.Port, c.Security switch { "ssl" => SecureSocketOptions.SslOnConnect, "none" => SecureSocketOptions.None, _ => SecureSocketOptions.StartTls }, cts.Token);
        if (c.UserName.Length > 0) await s.AuthenticateAsync(c.UserName, _protector.Reveal(c.Secret), cts.Token);
        await s.SendAsync(new MailKit.SendRequest(m), cts.Token);
        await s.DisconnectAsync(true, cts.Token);
    }

    internal static Outgoing Render(Notice n, General g)
    {
        var d = n.Data;
        string L(string en, string tr) => g.Language == "tr" ? tr : en;
        var where = (d.Project is "" or "*" ? "" : d.Project + "/") + d.Service + (d.Env.Length > 0 ? $" ({d.Env})" : "");
        var lines = new List<string>();
        string title, path = "";
        static string Q(params (string, string)[] p) => string.Join('&', p.Where(x => x.Item2.Length > 0).Select(x => x.Item1 + "=" + Uri.EscapeDataString(x.Item2)));
        static string F(double v) => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
        string At(DateTime? t) => t?.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture) ?? "";
        switch (d.Kind)
        {
            case "new_error":
                var ps = d.Patterns ?? [];
                title = ps.Length == 1 ? L($"New error in {where}", $"Yeni hata: {where}") : L($"{ps.Length} new errors in {where}", $"{ps.Length} yeni hata: {where}");
                foreach (var p in ps.Take(5)) lines.Add($"{(p.ExceptionType.Length > 0 ? p.ExceptionType + ": " : "")}{(p.Template.Length > 300 ? p.Template[..300] + "…" : p.Template)} (×{p.Count}{(p.Version.Length > 0 ? ", " + p.Version : "")})");
                if (ps.Length > 5) lines.Add(L($"and {ps.Length - 5} more", $"ve {ps.Length - 5} tane daha"));
                path = ps.Length == 1 ? "/patterns/" + ps[0].Id + (d.Project.Length > 0 ? "?project=" + d.Project : "") : "/incident?" + Q(("project", d.Project == "*" ? "" : Project.Shown(d.Project)), ("service", d.Service), ("env", d.Env), ("from", At(d.From)), ("to", At(d.To)));
                break;
            case "regressed" or "assigned":
                var list = d.Patterns ?? [];
                title = d.Kind == "assigned" ? L($"{d.Detail} assigned you an error in {where}", $"{d.Detail} size bir hata atadı: {where}") : L($"A resolved error is back in {where}", $"Çözülen hata geri geldi: {where}");
                foreach (var p in list.Take(5)) lines.Add($"{(p.ExceptionType.Length > 0 ? p.ExceptionType + ": " : "")}{(p.Template.Length > 300 ? p.Template[..300] + "…" : p.Template)}{(p.Version.Length > 0 ? $" ({p.Version})" : "")}");
                path = list.Length > 0 ? "/patterns/" + list[0].Id + (d.Project.Length > 0 ? "?project=" + d.Project : "") : "/patterns";
                break;
            case "metric_above" or "metric_below":
                title = n.Status == "resolved" ? L($"Back to normal: {d.Rule}", $"Normale döndü: {d.Rule}") : d.Rule;
                var what = d.Metric.Length > 0 ? d.Metric : L("Request duration", "İstek süresi") + (d.Agg.Length > 0 ? $" ({d.Agg})" : "");
                var unit = d.Metric.Length > 0 ? "" : " ms";
                lines.Add(L($"{what}: {F(d.Count)}{unit} over the last {d.Minutes} minutes, limit {F(d.Threshold)}{unit}", $"{what}: son {d.Minutes} dakikada {F(d.Count)}{unit}, sınır {F(d.Threshold)}{unit}"));
                path = "/services?" + Q(("project", d.Project == "*" ? "" : Project.Shown(d.Project)), ("from", At(d.From)), ("to", At(d.To)));
                break;
            case "above" or "below":
                title = n.Status == "resolved" ? L($"Back to normal: {d.Rule}", $"Normale döndü: {d.Rule}") : d.Rule;
                lines.Add(d.Kind == "above" ? L($"{F(d.Count)} lines in the last {d.Minutes} minutes, limit {F(d.Threshold)}", $"Son {d.Minutes} dakikada {F(d.Count)} satır, sınır {F(d.Threshold)}") : L($"Only {F(d.Count)} lines in the last {d.Minutes} minutes, expected at least {F(d.Threshold)}", $"Son {d.Minutes} dakikada yalnızca {F(d.Count)} satır, en az {F(d.Threshold)} bekleniyordu"));
                if (d.Query.Length > 0) lines.Add(L("Search: ", "Arama: ") + d.Query);
                if (d.Sample.Length > 0 && n.Status != "resolved") lines.Add(L("Last line: ", "Son satır: ") + d.Sample);
                path = "/logs?" + Q(("project", d.Project == "*" ? "" : Project.Shown(d.Project)), ("q", d.Service.Length > 0 ? $"service = \"{d.Service}\"" + (d.Query.Length > 0 ? $" and ({d.Query})" : "") : d.Query), ("from", At(d.From)), ("to", At(d.To)));
                break;
            case "test":
                title = L($"Test message from {Settings.Brand}", $"{Settings.Brand} deneme mesajı");
                lines.Add(L("This channel works. Alerts will arrive here.", "Bu kanal çalışıyor. Uyarılar buraya gelecek."));
                path = "/alerts";
                break;
            default:
                title = (d.Problem, n.Status) switch
                {
                    ("database", "resolved") => L("The database is reachable again", "Veritabanına yeniden ulaşılıyor"),
                    ("database", _) => L("The log database is not reachable", "Log veritabanına ulaşılamıyor"),
                    ("queue", "resolved") => L("The log queue is back to normal", "Log kuyruğu normale döndü"),
                    ("queue", _) => L("The log queue is filling up", "Log kuyruğu doluyor"),
                    ("disk", "resolved") => L("The database disk has room again", "Veritabanı diskinde yeniden yer var"),
                    ("disk", _) => L($"The database disk is {d.Detail} full", $"Veritabanı diski %{d.Detail.TrimEnd('%')} dolu"),
                    ("backup", _) => L("The backup failed", "Yedek alınamadı"),
                    ("quota", _) => L($"The API key {d.Detail} reached its limit", $"{d.Detail} anahtarı sınırına ulaştı"),
                    ("rejected", _) => L("The database refused some lines", "Veritabanı bazı satırları kabul etmedi"),
                    _ => L($"A notification could not be sent: {d.Rule}", $"Bildirim gönderilemedi: {d.Rule}"),
                };
                if (d.Host.Length > 0) lines.Add(L("Server: ", "Sunucu: ") + d.Host);
                if (d.Problem == "database" && n.Status != "resolved") lines.Add(L("New lines are kept in the disk queue.", "Yeni satırlar disk kuyruğunda tutuluyor."));
                if (d.Problem == "quota") lines.Add(d.Query == "day" ? L($"{F(d.Threshold)} MB per day. Lines sent with this key are refused until midnight UTC.", $"Günde {F(d.Threshold)} MB. Bu anahtarla gönderilen satırlar gece yarısına (UTC) kadar kabul edilmiyor.") : L($"{F(d.Threshold)} lines per minute. Lines above it are refused for the rest of the minute.", $"Dakikada {F(d.Threshold)} satır. Fazlası dakikanın sonuna kadar kabul edilmiyor."));
                else if (d.Detail.Length > 0 && d.Problem != "disk" && n.Status != "resolved") lines.Add(d.Detail);
                path = "/system";
                break;
        }

        return new($"[{Settings.Brand}] {title}", [.. lines], g.PublicUrl.Length > 0 ? g.PublicUrl + path : "", L($"Open in {Settings.Brand}", $"{Settings.Brand}'da aç"), n);
    }
}
