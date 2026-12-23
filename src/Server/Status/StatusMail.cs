using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LogServer.Access;
using LogServer.Alerts;
using LogServer.Storage;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace LogServer.Status;

/// <summary>
/// E-posta aboneliği. Onaylanana kadar hiçbir şey saklanmaz: istek, şifrelenmiş olarak onay bağlantısının içindedir. Böylece yabancılar veritabanını
/// dolduramaz ve adres sunucu kayıtlarına düşmez.
/// </summary>
public sealed class StatusMail(MetaStore meta, StatusStore store, Protector protector, ILogger<StatusMail> log)
{
    public const int MaxSubscribers = 2000;
    private readonly MetaStore _meta = meta;
    private readonly StatusStore _store = store;
    private readonly Protector _protector = protector;
    private readonly ILogger<StatusMail> _log = log;
    private readonly SemaphoreSlim _slots = new(2, 2);

    private Channel? Smtp(StatusPage p) => p.MailChannel.Length == 0 ? null : _meta.Channels.FirstOrDefault(c => c.Id == p.MailChannel && c is { Kind: "email", Enabled: true });
    public bool Ready(StatusPage p) => Smtp(p) is not null && _store.Address(p).Length > 0;

    // ---- bağlantılar

    private byte[] Key => HMACSHA256.HashData(Encoding.UTF8.GetBytes(_meta.SigningKey), "status mail"u8);
    internal string Seal(string v)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(12), plain = Encoding.UTF8.GetBytes(v), cipher = new byte[plain.Length], tag = new byte[16];
        using var aes = new AesGcm(Key, 16);
        aes.Encrypt(nonce, plain, cipher, tag);
        return Convert.ToBase64String([.. nonce, .. tag, .. cipher]).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
    internal string[]? Open(string? t)
    {
        if (t is null or { Length: < 40 or > 1000 }) return null;
        try
        {
            var b = Convert.FromBase64String(t.Replace('-', '+').Replace('_', '/').PadRight((t.Length + 3) / 4 * 4, '='));
            var plain = new byte[b.Length - 28];
            using var aes = new AesGcm(Key, 16);
            aes.Decrypt(b.AsSpan(0, 12), b.AsSpan(28), b.AsSpan(12, 16), plain);
            return Encoding.UTF8.GetString(plain).Split('|');
        }
        catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException) { return null; }
    }

    private string SubKey(string page, string email) => page + ":" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(_meta.SigningKey), Encoding.UTF8.GetBytes($"sub|{page}|{email.ToLowerInvariant()}")), 0, 16);
    private string Leave(string page, string key) => Seal($"leave|{page}|{key}");

    /// <summary>Bağlantı bu sayfanın geçerli bir onay bağlantısıysa adres ve dil.</summary>
    public (string Email, string Language)? Joining(StatusPage p, string? token) => Open(token) is ["join", var page, var lang, var exp, var email] && page == p.Id && long.TryParse(exp, out var t) && t > DateTimeOffset.UtcNow.ToUnixTimeSeconds() ? (email, lang) : null;
    public string? Leaving(StatusPage p, string? token) => Open(token) is ["leave", var page, var key] && page == p.Id && key.StartsWith(p.Id + ":", StringComparison.Ordinal) ? key : null;

    public async Task<bool> Join(StatusPage p, string email, string language, CancellationToken ct)
    {
        var key = SubKey(p.Id, email);
        if ((await _store.Subscribers(p.Id, ct)) is var all && all.All(x => x.Key != key) && all.Count >= MaxSubscribers) return false;
        await _meta.Put(StatusStore.SubKind, key, JsonSerializer.Serialize(new Subscriber(p.Id, _protector.Protect(email), language, DateTime.UtcNow)), ct);
        return true;
    }
    public Task Remove(string key, CancellationToken ct) => _meta.Put(StatusStore.SubKind, key, "{}", ct, deleted: true);

    // ---- iletiler

    private static string H(string s) => System.Net.WebUtility.HtmlEncode(s);
    private MimeMessage Message(Channel c, StatusPage p, string to, string subject, string[] lines, (string Text, string Url)[] links)
    {
        var m = new MimeMessage { Subject = subject };
        var from = MailboxAddress.Parse(c.From);
        m.From.Add(new MailboxAddress(p.Name, from.Address));
        m.To.Add(new MailboxAddress("", to));
        m.Headers.Add("Auto-Submitted", "auto-generated");
        m.Body = new BodyBuilder
        {
            TextBody = string.Join("\n\n", lines) + "\n\n" + string.Join("\n", links.Select(l => $"{l.Text}: {l.Url}")),
            HtmlBody = $"<div style=\"font:15px/1.5 -apple-system,Segoe UI,Roboto,sans-serif;color:#171717;max-width:640px\">{string.Concat(lines.Select((l, i) => $"<p style=\"margin:0 0 12px{(i == 0 ? ";font-size:18px;font-weight:600" : "")}\">{H(l).Replace("\n", "<br>")}</p>"))}{string.Concat(links.Select(l => $"<p style=\"margin:0 0 8px\"><a href=\"{H(l.Url)}\" style=\"color:#0e6a4c\">{H(l.Text)}</a></p>"))}</div>",
        }.ToMessageBody();
        return m;
    }

    private async Task<SmtpClient> Connect(Channel c, CancellationToken ct)
    {
        await Outbound.Resolve(c.Host, ct);
        var s = new SmtpClient { Timeout = 15_000 };
        try
        {
            await s.ConnectAsync(c.Host, c.Port, c.Security switch { "ssl" => SecureSocketOptions.SslOnConnect, "none" => SecureSocketOptions.None, _ => SecureSocketOptions.StartTls }, ct);
            if (c.UserName.Length > 0) await s.AuthenticateAsync(c.UserName, _protector.Reveal(c.Secret), ct);
            return s;
        }
        catch { s.Dispose(); throw; }
    }

    private static bool Failed(Exception e) => e is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException or System.Net.Sockets.SocketException or MailKit.ProtocolException or MailKit.CommandException or AuthenticationException or SslHandshakeException or FormatException or ParseException;

    /// <summary>Onay iletisi. Sonucu ziyaretçiye söylenmez: adresin abone olup olmadığı dışarıdan anlaşılmamalı.</summary>
    public async Task Confirm(StatusPage p, string email, string language)
    {
        if (Smtp(p) is not { } c) return;
        await _slots.WaitAsync();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            if ((await _store.Subscribers(p.Id, cts.Token)) is var all && (all.Count >= MaxSubscribers || all.Any(x => x.Key == SubKey(p.Id, email)))) return;
            var w = StatusText.Of(language);
            var token = Seal($"join|{p.Id}|{w.Code}|{DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds()}|{email}");
            using var s = await Connect(c, cts.Token);
            await s.SendAsync(new MailKit.SendRequest(Message(c, p, email, $"{p.Name}: {w["mailConfirm"]}", [w["mailConfirm"], w["mailConfirmText"]], [(w["confirm"], $"{_store.Address(p)}/confirm?t={token}")])), cts.Token);
            await s.DisconnectAsync(true, cts.Token);
        }
        // Hata metninde alıcının adresi geçebilir; yalnızca türü yazılır
        catch (Exception e) when (Failed(e) || e is ClickHouseException) { _log.LogWarning("Status page {Page}: a confirmation message was not sent ({Error})", p.Slug, e.GetType().Name); }
        finally { _slots.Release(); }
    }

    /// <summary>Bir gelişmeyi bütün abonelere tek tek yollar; kimse başkasının adresini görmez.</summary>
    /// <param name="keep">Uzun gönderimde kirayı tazeler; false dönerse durulur.</param>
    public async Task Announce(StatusPage p, Incident i, IncidentUpdate u, Func<Task<bool>> keep, CancellationToken ct)
    {
        if (Smtp(p) is not { } c || _store.Address(p) is not { Length: > 0 } address) return;
        var names = p.Parts.ToDictionary(x => x.Key, x => x.Name);
        var parts = string.Join(", ", i.Affected.Where(a => names.ContainsKey(a.Key)).Select(a => names[a.Key]));
        static string At(DateTime d) => d.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) + " UTC";
        int sent = 0, bad = 0, n = 0;
        SmtpClient? s = null;
        var held = Stopwatch.GetTimestamp();
        try
        {
            foreach (var (key, sub) in await _store.Subscribers(p.Id, ct))
            {
                // Yavaş posta sunucusunda 25 ileti kiradan uzun sürebilir
                if (++n % 25 == 0 || Stopwatch.GetElapsedTime(held) > TimeSpan.FromSeconds(20)) { if (!await keep()) break; held = Stopwatch.GetTimestamp(); }
                var email = _protector.Reveal(sub.Email);
                if (email.Length == 0) { bad++; continue; }
                var w = StatusText.Of(sub.Language);
                var leave = $"{address}/unsubscribe?t={Leave(p.Id, key)}";
                var state = u.State.Length > 0 ? w.State[u.State] : i.Maintenance ? w.State[i.State(u.At)] : w.State[""];
                string[] lines = [i.Title, string.Join(" · ", new[] { state, i.Maintenance ? $"{w["from"]} {At(i.From)} {w["to"]} {At(i.To!.Value)}" : At(u.At), parts.Length > 0 ? $"{w["affects"]}: {parts}" : "" }.Where(x => x.Length > 0)), .. u.Text.Length > 0 ? new[] { u.Text } : []];
                var m = Message(c, p, email, $"{p.Name}: {i.Title} ({state})", lines, [(w["mailOpen"], address), (w["mailLeave"], leave)]);
                m.Headers.Add(HeaderId.ListUnsubscribe, $"<{leave}>");
                m.Headers.Add("List-Unsubscribe-Post", "List-Unsubscribe=One-Click");
                for (var attempt = 0; ; attempt++)
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(30));
                    try { s ??= await Connect(c, cts.Token); await s.SendAsync(new MailKit.SendRequest(m), cts.Token); sent++; break; }
                    catch (Exception e) when (!ct.IsCancellationRequested && Failed(e))
                    {
                        // Sunucu bu alıcıyı reddettiyse bağlantı sağlamdır, sıradakine geçilir
                        if (e is SmtpCommandException && s is { IsConnected: true }) { bad++; break; }
                        s?.Dispose(); s = null;
                        if (attempt == 2) { _log.LogWarning("Status page {Page}: updates cannot be sent ({Error})", p.Slug, e.GetType().Name); bad++; return; }
                        await Task.Delay(TimeSpan.FromSeconds(attempt == 0 ? 2 : 8), ct);
                    }
                }
            }
            if (s is { IsConnected: true }) try { await s.DisconnectAsync(true, ct); } catch (Exception e) when (Failed(e)) { }
        }
        finally { s?.Dispose(); if (n > 0) _log.LogInformation("Status page {Page}: update sent to {Sent} subscribers, {Bad} failed", p.Slug, sent, bad); }
    }
}
