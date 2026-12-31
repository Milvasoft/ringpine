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
/// <param name="Ack">Doluysa "üstlendim" bağlantısı.</param>
/// <param name="Html">Doluysa e-postanın gövdesi; boşsa satırlardan üretilir.</param>
public sealed record Outgoing(string Title, string[] Lines, string Url, string UrlText, Notice Source, string Ack = "", string AckText = "", string? Html = null);

/// <summary>Bildirimleri kanallara yollar. Arka planda üç kez dener; başaramazsa zile düşer.</summary>
public sealed class Sender(MetaStore meta, Protector protector, Notices notices, ILogger<Sender> log)
{
    private readonly MetaStore _meta = meta;
    private readonly Protector _protector = protector;
    private readonly Notices _notices = notices;
    private readonly ILogger<Sender> _log = log;
    private readonly ConcurrentDictionary<string, bool> _broken = new();
    private readonly Dictionary<string, Task> _line = [];

    public void Send(Notice n, IEnumerable<string> channels)
    {
        Send(Render(n, _meta.General), channels);
    }

    public void Send(Outgoing o, IEnumerable<string> channels)
    {
        foreach (var c in _meta.Channels.Where(x => x.Enabled && channels.Contains(x.Id))) InLine(c.Id + "|" + MoreChannels.Dedup(o.Source), () => Deliver(c, o));
    }

    /// <summary>Aynı sorunun mesajları sırayla gider: yeniden denenen açılış kapanıştan sonra ulaşırsa karşı tarafta sonsuza dek açık kalırdı.</summary>
    internal Task InLine(string key, Func<Task> work)
    {
        lock (_line)
        {
            var before = _line.GetValueOrDefault(key);
            Task mine = null!;
            return _line[key] = mine = Task.Run(async () =>
            {
                if (before is not null) await before.ContinueWith(_ => { }, TaskScheduler.Default);
                try { await work(); }
                finally { lock (_line) if (_line.GetValueOrDefault(key) == mine) _line.Remove(key); }
            });
        }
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
            using var q = Request(c, o, _protector.Reveal(c.Target), _protector.Reveal(c.Secret), _protector.Reveal(c.Headers), _protector.Reveal(c.Body));
            var http = c.Inner ? Outbound.Http : Outbound.Outer;
            using var r = await http.SendAsync(q);
            if (r.IsSuccessStatusCode)
            {
                if (MoreChannels.Refused(c, await r.Content.ReadAsStringAsync()) is { Length: > 0 } why) return why;
                if (MoreChannels.AfterTest(c, o, _protector.Reveal(c.Target), _protector.Reveal(c.Secret)) is { } end) using (end) using (await http.SendAsync(end)) { }
                return "";
            }

            var body = await r.Content.ReadAsStringAsync();
            return $"HTTP {(int)r.StatusCode} {(body.Length > 200 ? body[..200] : body)}".Trim();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or InvalidOperationException or UriFormatException or System.Net.Sockets.SocketException or MailKit.ProtocolException or MailKit.CommandException or MailKit.Security.AuthenticationException or SslHandshakeException or FormatException)
        {
            // .NET iletinin sonuna adresi ekler; kod yalın kalsın ki arayüz çevirebilsin
            return e is TaskCanceledException ? "timeout" : e.Message.StartsWith("address_not_allowed") ? "address_not_allowed" : e.Message.Split('\n')[0];
        }
    }

    internal static HttpRequestMessage Request(Channel c, Outgoing o, string target, string secret, string headers = "", string template = "")
    {
        if (MoreChannels.Kinds.Contains(c.Kind)) return MoreChannels.Request(c, o, target, secret);
        static string Slack(string v) => v.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        var links = (o.Url.Length > 0 ? "\n" + o.Url : "") + (o.Ack.Length > 0 ? $"\n{o.AckText}: {o.Ack}" : "");
        // İki uygulama da 4096 karakterden uzun mesajı reddeder; metin kısalır, bağlantılar kalır
        string Text(Func<string, string> clean) => MoreChannels.Cut(clean(o.Title + "\n" + string.Join('\n', o.Lines)), Math.Max(200, 4000 - links.Length)) + links;
        object body = c.Kind switch
        {
            "slack" => new { text = $"*{Slack(o.Title)}*\n{Slack(string.Join('\n', o.Lines))}" + (o.Url.Length > 0 ? $"\n<{o.Url}|{Slack(o.UrlText)}>" : "") + (o.Ack.Length > 0 ? $"\n<{o.Ack}|{Slack(o.AckText)}>" : ""), unfurl_links = false, unfurl_media = false },
            // Logdaki "<users/all>" herkesi çağırmasın
            "gchat" => new { text = Text(v => v.Replace("<", "<\u200b")) },
            "telegram" => new { chat_id = target, text = Text(v => v), link_preview_options = new { is_disabled = true } },
            "teams" => new { type = "message", attachments = new[] { new { contentType = "application/vnd.microsoft.card.adaptive", content = Card(o) } } },
            _ => new { id = o.Source.Id, time = o.Source.Ts, status = o.Source.Status, title = o.Title, text = string.Join('\n', o.Lines), url = o.Url, ack = o.Ack, data = o.Source.Data },
        };
        var json = JsonSerializer.Serialize(body, new JsonSerializerOptions(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        var custom = c.Kind == "webhook" && template.Length > 0 ? CustomBody.Content(template, headers, o) : null;
        if (custom is not null) json = CustomBody.Fill(template, custom.Headers.ContentType!.ToString(), CustomBody.Values(o));
        var q = new HttpRequestMessage(HttpMethod.Post, c.Kind == "telegram" ? $"https://api.telegram.org/bot{secret}/sendMessage" : target) { Content = custom ?? new StringContent(json, Encoding.UTF8, "application/json") };
        if (c.Kind == "webhook") CustomBody.Add(q, headers);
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
        if (o.Url.Length > 0) card["actions"] = new[] { (o.UrlText, o.Url), (o.AckText, o.Ack) }.Where(x => x.Item2.Length > 0).Select(x => new { type = "Action.OpenUrl", title = x.Item1, url = x.Item2 }).ToArray();
        return card;
    }

    internal static string Html(Outgoing o)
    {
        static string H(string v) => System.Net.WebUtility.HtmlEncode(v);
        return o.Html ?? $"<div style=\"font:15px/1.5 -apple-system,Segoe UI,Roboto,sans-serif;color:#171717;max-width:640px\"><h2 style=\"font-size:18px;margin:0 0 12px\">{H(o.Title)}</h2>{string.Concat(o.Lines.Where(l => l.Length > 0).Select(l => $"<p style=\"margin:0 0 8px\">{H(l)}</p>"))}{(o.Url.Length > 0 ? $"<p style=\"margin:16px 0 0\"><a href=\"{H(o.Url)}\" style=\"color:#0e6a4c\">{H(o.UrlText)}</a></p>" : "")}{(o.Ack.Length > 0 ? $"<p style=\"margin:8px 0 0\"><a href=\"{H(o.Ack)}\" style=\"color:#0e6a4c\">{H(o.AckText)}</a></p>" : "")}</div>";
    }

    private async Task Mail(Channel c, Outgoing o)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var m = new MimeMessage { Subject = o.Title };
        m.From.Add(MailboxAddress.Parse(c.From));
        foreach (var a in c.Target.Split([',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) m.To.Add(MailboxAddress.Parse(a));
        m.Body = new BodyBuilder
        {
            TextBody = string.Join('\n', o.Lines) + (o.Url.Length > 0 ? "\n\n" + o.Url : "") + (o.Ack.Length > 0 ? $"\n\n{o.AckText}: {o.Ack}" : ""),
            HtmlBody = Html(o),
        }.ToMessageBody();
        using var s = new SmtpClient { Timeout = 15_000 };
        await using var line = await Outbound.Open(c.Host, c.Port, !c.Inner, cts.Token);
        await s.ConnectAsync(line, c.Host, c.Port, c.Security switch { "ssl" => SecureSocketOptions.SslOnConnect, "none" => SecureSocketOptions.None, _ => SecureSocketOptions.StartTls }, cts.Token);
        if (c.UserName.Length > 0) await s.AuthenticateAsync(c.UserName, _protector.Reveal(c.Secret), cts.Token);
        await s.SendAsync(new MailKit.SendRequest(m), cts.Token);
        await s.DisconnectAsync(true, cts.Token);
    }

    /// <summary>OpenTelemetry birimleriyle okunur sayı: "By" bayttır, "{istek}" sayılan şeyin adıdır, "1" birimsizdir.</summary>
    internal static string Amount(double v, string unit, string language)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (unit == "By")
        {
            string[] names = language == "fr" ? ["o", "Ko", "Mo", "Go", "To"] : ["B", "KB", "MB", "GB", "TB"];
            var i = 0;
            while (Math.Abs(v) >= 1000 && i < names.Length - 1) { v /= 1000; i++; }
            return v.ToString("0.#", inv) + " " + names[i];
        }
        var u = unit is "1" ? "" : unit.Replace("{", "").Replace("}", "");
        return v.ToString("0.###", inv) + (u.Length == 0 ? "" : u == "%" ? "%" : " " + u);
    }

    internal static Outgoing Render(Notice n, General g)
    {
        var d = n.Data;
        string L(string en, string tr, string zh, string fr) => g.Language switch { "tr" => tr, "zh" => zh, "fr" => fr, _ => en };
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
                title = ps.Length == 1 ? L($"New error in {where}", $"Yeni hata: {where}", $"{where} 出现新错误", $"Nouvelle erreur dans {where}") : L($"{ps.Length} new errors in {where}", $"{ps.Length} yeni hata: {where}", $"{where} 出现 {ps.Length} 个新错误", $"{ps.Length} nouvelles erreurs dans {where}");
                foreach (var p in ps.Take(5)) lines.Add($"{(p.ExceptionType.Length > 0 ? p.ExceptionType + ": " : "")}{(p.Template.Length > 300 ? p.Template[..300] + "…" : p.Template)} (×{p.Count}{(p.Version.Length > 0 ? ", " + p.Version : "")})");
                if (ps.Length > 5) lines.Add(L($"and {ps.Length - 5} more", $"ve {ps.Length - 5} tane daha", $"还有 {ps.Length - 5} 个", $"et {ps.Length - 5} de plus"));
                if (d.Ai.Length > 0) lines.Add(L("AI: ", "AI: ", "AI：", "IA : ") + d.Ai);
                path = ps.Length == 1 ? "/patterns/" + ps[0].Id + (d.Project.Length > 0 ? "?project=" + d.Project : "") : "/incident?" + Q(("project", d.Project == "*" ? "" : Project.Shown(d.Project)), ("service", d.Service), ("env", d.Env), ("from", At(d.From)), ("to", At(d.To)));
                break;
            case "regressed" or "assigned":
                var list = d.Patterns ?? [];
                title = d.Kind == "assigned" ? L($"{d.Detail} assigned you an error in {where}", $"{d.Detail} size bir hata atadı: {where}", $"{d.Detail} 将 {where} 的一个错误指派给你", $"{d.Detail} vous a attribué une erreur dans {where}") : L($"A resolved error is back in {where}", $"Çözülen hata geri geldi: {where}", $"{where} 中已解决的错误再次出现", $"Une erreur résolue est revenue dans {where}");
                foreach (var p in list.Take(5)) lines.Add($"{(p.ExceptionType.Length > 0 ? p.ExceptionType + ": " : "")}{(p.Template.Length > 300 ? p.Template[..300] + "…" : p.Template)}{(p.Version.Length > 0 ? $" ({p.Version})" : "")}");
                path = list.Length > 0 ? "/patterns/" + list[0].Id + (d.Project.Length > 0 ? "?project=" + d.Project : "") : "/patterns";
                break;
            case "metric_above" or "metric_below":
                title = n.Status == "resolved" ? L($"Back to normal: {d.Rule}", $"Normale döndü: {d.Rule}", $"已恢复正常：{d.Rule}", $"Retour à la normale : {d.Rule}") : d.Rule;
                var what = d.Metric.Length > 0 ? d.Metric : L("Request duration", "İstek süresi", "请求耗时", "Durée des requêtes") + (d.Agg.Length > 0 ? $" ({d.Agg})" : "");
                var rate = d.Unit.EndsWith("/min") ? L(" per minute", " / dakika", "/分钟", " par minute") : "";
                string V(double v) => Amount(v, d.Metric.Length > 0 ? d.Unit.Replace("/min", "") : "ms", g.Language) + rate;
                lines.Add(L($"{what}: {V(d.Count)} over the last {d.Minutes} minutes, limit {V(d.Threshold)}", $"{what}: son {d.Minutes} dakikada {V(d.Count)}, sınır {V(d.Threshold)}", $"{what}：最近 {d.Minutes} 分钟为 {V(d.Count)}，阈值 {V(d.Threshold)}", $"{what} : {V(d.Count)} sur {d.Minutes} minutes, seuil {V(d.Threshold)}"));
                path = "/services?" + Q(("project", d.Project == "*" ? "" : Project.Shown(d.Project)), ("from", At(d.From)), ("to", At(d.To)));
                break;
            case "above" or "below":
                title = n.Status == "resolved" ? L($"Back to normal: {d.Rule}", $"Normale döndü: {d.Rule}", $"已恢复正常：{d.Rule}", $"Retour à la normale : {d.Rule}") : d.Rule;
                lines.Add(d.Kind == "above" ? L($"{F(d.Count)} lines in the last {d.Minutes} minutes, limit {F(d.Threshold)}", $"Son {d.Minutes} dakikada {F(d.Count)} satır, sınır {F(d.Threshold)}", $"最近 {d.Minutes} 分钟内 {F(d.Count)} 行，阈值 {F(d.Threshold)}", $"{F(d.Count)} lignes en {d.Minutes} minutes, seuil {F(d.Threshold)}") : L($"Only {F(d.Count)} lines in the last {d.Minutes} minutes, expected at least {F(d.Threshold)}", $"Son {d.Minutes} dakikada yalnızca {F(d.Count)} satır, en az {F(d.Threshold)} bekleniyordu", $"最近 {d.Minutes} 分钟内仅 {F(d.Count)} 行，预期至少 {F(d.Threshold)} 行", $"Seulement {F(d.Count)} lignes en {d.Minutes} minutes, au moins {F(d.Threshold)} attendues"));
                if (d.Query.Length > 0) lines.Add(L("Search: ", "Arama: ", "搜索：", "Recherche : ") + d.Query);
                if (d.Sample.Length > 0 && n.Status != "resolved") lines.Add(L("Last line: ", "Son satır: ", "最后一行：", "Dernière ligne : ") + d.Sample);
                path = "/logs?" + Q(("project", d.Project == "*" ? "" : Project.Shown(d.Project)), ("q", d.Service.Length > 0 ? $"service = \"{d.Service}\"" + (d.Query.Length > 0 ? $" and ({d.Query})" : "") : d.Query), ("from", At(d.From)), ("to", At(d.To)));
                break;
            case "heartbeat" or "uptime" or "cert" or "slo" or "anomaly":
                (title, var said, path) = LogServer.Monitors.MonitorText.Of(n, g.Language);
                lines.AddRange(said);
                break;
            case "host":
                (title, var told, path) = LogServer.Hosts.HostText.Of(n, g.Language);
                lines.AddRange(told);
                break;
            case "test":
                title = L($"Test message from {Settings.Brand}", $"{Settings.Brand} deneme mesajı", $"来自 {Settings.Brand} 的测试消息", $"Message de test de {Settings.Brand}");
                lines.Add(L("This channel works. Alerts will arrive here.", "Bu kanal çalışıyor. Uyarılar buraya gelecek.", "该渠道可用，告警会发送到这里。", "Ce canal fonctionne. Les alertes arriveront ici."));
                path = "/alerts";
                break;
            default:
                title = (d.Problem, n.Status) switch
                {
                    ("database", "resolved") => L("The database is reachable again", "Veritabanına yeniden ulaşılıyor", "数据库已恢复连接", "La base de données est de nouveau joignable"),
                    ("database", _) => L("The log database is not reachable", "Log veritabanına ulaşılamıyor", "无法连接日志数据库", "La base de données des logs est injoignable"),
                    ("replica", "resolved") => L("All database servers are running again", "Bütün veritabanı sunucuları yeniden çalışıyor", "所有数据库服务器均已恢复运行", "Tous les serveurs de base de données fonctionnent à nouveau"),
                    ("replica", _) => L("A database server is down or behind; the others go on", "Bir veritabanı sunucusu kapalı ya da geride; diğerleri çalışmaya devam ediyor", "一台数据库服务器已停止或数据落后，其余服务器仍在运行", "Un serveur de base de données est arrêté ou en retard ; les autres continuent"),
                    ("queue", "resolved") => L("The log queue is back to normal", "Log kuyruğu normale döndü", "日志队列已恢复正常", "La file des logs est revenue à la normale"),
                    ("queue", _) => L("The log queue is filling up", "Log kuyruğu doluyor", "日志队列即将写满", "La file des logs se remplit"),
                    ("disk", "resolved") => L("The database disk has room again", "Veritabanı diskinde yeniden yer var", "数据库磁盘空间已恢复", "Le disque de la base a de nouveau de la place"),
                    ("disk", _) => L($"The database disk is {d.Detail} full", $"Veritabanı diski %{d.Detail.TrimEnd('%')} dolu", $"数据库磁盘已用 {d.Detail}", $"Le disque de la base est plein à {d.Detail}"),
                    ("backup", _) => L("The backup failed", "Yedek alınamadı", "备份失败", "La sauvegarde a échoué"),
                    ("quota", _) => L($"The API key {d.Detail} reached its limit", $"{d.Detail} anahtarı sınırına ulaştı", $"API 密钥 {d.Detail} 已达到限额", $"La clé API {d.Detail} a atteint sa limite"),
                    ("code_account", _) => L($"The git account {d.Detail} no longer accepts its token", $"{d.Detail} git hesabı anahtarı artık kabul etmiyor", $"Git 账户 {d.Detail} 不再接受其令牌", $"Le compte git {d.Detail} n’accepte plus son jeton"),
                    ("code_token", _) => L($"The token of a git account ends soon: {d.Detail}", $"Git hesabının anahtarı yakında bitiyor: {d.Detail}", $"Git 账户的令牌即将到期：{d.Detail}", $"Le jeton d’un compte git expire bientôt : {d.Detail}"),
                    ("rejected", _) => L("The database refused some lines", "Veritabanı bazı satırları kabul etmedi", "数据库拒绝了部分日志行", "La base de données a refusé des lignes"),
                    _ => L($"A notification could not be sent: {d.Rule}", $"Bildirim gönderilemedi: {d.Rule}", $"通知发送失败：{d.Rule}", $"Une notification n’a pas pu être envoyée : {d.Rule}"),
                };
                if (d.Host.Length > 0) lines.Add(L("Server: ", "Sunucu: ", "服务器：", "Serveur : ") + d.Host);
                if (d.Problem == "database" && n.Status != "resolved") lines.Add(L("New lines are kept in the disk queue.", "Yeni satırlar disk kuyruğunda tutuluyor.", "新的日志行会保存在磁盘队列中。", "Les nouvelles lignes sont gardées dans la file sur disque."));
                if (d.Problem == "quota") lines.Add(d.Query == "day" ? L($"{F(d.Threshold)} MB per day. Lines sent with this key are refused until midnight UTC.", $"Günde {F(d.Threshold)} MB. Bu anahtarla gönderilen satırlar gece yarısına (UTC) kadar kabul edilmiyor.", $"每天 {F(d.Threshold)} MB。UTC 零点之前，用此密钥发送的日志行会被拒绝。", $"{F(d.Threshold)} Mo par jour. Les lignes envoyées avec cette clé sont refusées jusqu’à minuit UTC.") : L($"{F(d.Threshold)} lines per minute. Lines above it are refused for the rest of the minute.", $"Dakikada {F(d.Threshold)} satır. Fazlası dakikanın sonuna kadar kabul edilmiyor.", $"每分钟 {F(d.Threshold)} 行。超出部分在该分钟内会被拒绝。", $"{F(d.Threshold)} lignes par minute. Au-delà, les lignes sont refusées jusqu’à la fin de la minute."));
                else if (d.Detail.Length > 0 && d.Problem != "disk" && n.Status != "resolved") lines.Add(d.Detail);
                path = "/system";
                break;
        }

        // Çok uzun bir arama adresi mesajı kanalın sınırının üstüne çıkarır ve uyarı hiç gitmezdi
        if (path.Length > 1500 && path.Split('?', 2) is [var page, var query]) path = page + "?" + string.Join('&', query.Split('&').Where(x => x.Length < 1000));
        return new($"[{Settings.Brand}] {title}", [.. lines], g.PublicUrl.Length > 0 ? g.PublicUrl + path : "", L($"Open in {Settings.Brand}", $"{Settings.Brand}'da aç", $"在 {Settings.Brand} 中打开", $"Ouvrir dans {Settings.Brand}"), n);
    }
}
