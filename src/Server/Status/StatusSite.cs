using System.Net;
using System.Security.Cryptography;
using System.Text;
using LogServer.Access;
using LogServer.Storage;
using Microsoft.AspNetCore.Http.Features;

namespace LogServer.Status;

/// <summary>
/// Oturum açmadan görülen tek yer: /status/ad ve sayfaya verilen ad. Uygulamanın kalanından önce çalışır; bir sayfanın adıyla gelen istek
/// uygulamaya hiç ulaşmaz. Cevaplar <see cref="Snapshot"/> içinden verilir, ziyaretçi hiçbir sorgu başlatamaz.
/// </summary>
public sealed class StatusSite(RequestDelegate next, StatusStore store, StatusMail mail, MetaStore meta, Settings settings)
{
    private readonly RequestDelegate _next = next;
    private readonly StatusStore _store = store;
    private readonly StatusMail _mail = mail;
    private readonly MetaStore _meta = meta;
    private readonly Settings _s = settings;

    private readonly Limiter _reads = new(600, TimeSpan.FromMinutes(1), open: true), _posts = new(10, TimeSpan.FromMinutes(1)), _daily = new(20, TimeSpan.FromDays(1));
    private readonly Limiter _tries = new(5, TimeSpan.FromMinutes(1)), _pageTries = new(60, TimeSpan.FromMinutes(1)), _address = new(2, TimeSpan.FromHours(6)), _pageMails = new(60, TimeSpan.FromHours(1));
    private readonly Limiter _person = new(6, TimeSpan.FromHours(6)), _leaves = new(5, TimeSpan.FromHours(1), open: true);
    private readonly SemaphoreSlim _hash = new(2, 2);
    private static readonly TimeSpan Stay = TimeSpan.FromDays(7);

    public Task Invoke(HttpContext c)
    {
        if (_store.ByHost(c.Request.Host.Host) is { } own) return Serve(c, own, "", c.Request.Path.Value!.TrimStart('/'));
        if (_store.Waiting(c.Request.Host.Host)) { Head(c); c.Response.Headers.RetryAfter = "30"; var w = StatusText.For(c.Request.Headers.AcceptLanguage.ToString()); return Html(c, 503, StatusHtml.Say(w, w["down"], w["downText"], ""), c.RequestAborted); }
        if (!c.Request.Path.StartsWithSegments("/status", out var rest)) return _next(c);
        var path = rest.Value!.TrimStart('/');
        var cut = path.IndexOf('/');
        var slug = cut < 0 ? path : path[..cut];
        return Serve(c, _store.BySlug(slug), "/status/" + slug, cut < 0 ? "" : path[(cut + 1)..]);
    }

    /// <summary>Taslak, kapalı ve hiç olmayan sayfa aynı cevabı alır.</summary>
    private async Task Serve(HttpContext c, StatusPage? p, string root, string path)
    {
        Head(c);
        var ct = c.RequestAborted;
        var seen = p is { Published: true } && _store.Enabled && _meta.Ready;
        // Taslağın dili de varlığını ele verirdi
        var w = seen && p is { Language: not "auto" } ? StatusText.Of(p.Language) : StatusText.For(c.Request.Headers.AcceptLanguage.ToString());
        try
        {
            var ip = Limiter.Of(c.Connection.RemoteIpAddress);
            var get = HttpMethods.IsGet(c.Request.Method) || HttpMethods.IsHead(c.Request.Method);
            if (!get && !HttpMethods.IsPost(c.Request.Method)) { c.Response.StatusCode = 405; c.Response.Headers.Allow = "GET, HEAD, POST"; return; }
            // Vekilin arkasında olup bunu bilmeyen kurulumda bütün ziyaretçiler tek adresten gelir; okuma zaten hazır cevaptır, sınırlanmaz
            // Başlığı herkes yazabilir; yalnızca iç ağdan gelen istekte vekil sayılır
            var hidden = !_s.TrustProxy && c.Request.Headers.ContainsKey("X-Forwarded-For") && Limiter.Near(c.Connection.RemoteIpAddress);
            // Tek tıkla ayrılma isteğini posta sağlayıcısı yollar; birçok kişininki aynı adresten gelir
            path = path.TrimEnd('/');
            if (get || path == "unsubscribe" ? !hidden && !_reads.Take(ip) : !_posts.Take(hidden ? "proxy" : ip)) { c.Response.Headers.RetryAfter = "60"; await Html(c, 429, StatusHtml.Say(w, w["slow"], "", ""), ct); return; }
            // Sayfa kapatılmış olsa da abonelikten çıkılabilir
            if (path == "unsubscribe" && p is not null && _meta.Ready && _mail.Leaving(p, c.Request.Query["t"].ToString()) is not null) { await Letter(c, p, w, root, false, get, ct); return; }
            if (p is null || !seen) { await Html(c, 404, StatusHtml.Say(w, w["gone"], w["goneText"], ""), ct); return; }
            if (!get && c.Request.Headers["Sec-Fetch-Site"].ToString() is not ("" or "same-origin" or "none")) { c.Response.StatusCode = 403; return; }

            // Bu iki bağlantı iletinin içindedir ve kendi kanıtını taşır; parola istenmez
            if (path is "confirm" or "unsubscribe") { await Letter(c, p, w, root, path == "confirm", get, ct); return; }
            if (path == "password" && !get) { await Enter(c, p, w, root, hidden ? "proxy" : ip, ct); return; }
            var locked = p.Password.Length > 0;
            if (locked && !Entered(c, p)) { await Html(c, 401, StatusHtml.Lock(w, root, p.Theme, ""), ct); return; }
            if (path == "subscribe" && !get) { await Subscribe(c, p, w, root, hidden ? "proxy" : ip, ct); return; }
            if (!get) { await Html(c, 404, StatusHtml.Say(w, w["gone"], w["goneText"], p.Theme, root), ct); return; }

            if (path == "logo")
            {
                if (await _store.Logo(p, ct) is { } logo) { c.Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox"; await Send(c, logo, locked ? "private, max-age=3600" : "public, max-age=300", false); }
                else c.Response.StatusCode = 404;
                return;
            }
            if (path.Length > 100 || !(path is "" or "status.json" or "badge.svg" or "feed.xml") && !path.StartsWith("c/", StringComparison.Ordinal)) { await Html(c, 404, StatusHtml.Say(w, w["gone"], w["goneText"], p.Theme, root), ct); return; }
            if (await _store.Get(p, ct) is not { } shot) { c.Response.Headers.RetryAfter = "30"; await Html(c, 503, StatusHtml.Say(w, w["down"], w["downText"], p.Theme), ct); return; }

            var old = DateTime.UtcNow - shot.View.At > TimeSpan.FromMinutes(5);
            // Dili tarayıcıdan okunan sayfayı aradaki bir önbellek başka dildeki ziyaretçiye vermesin
            var cache = locked ? "private, no-cache" : p.Language == "auto" ? "private, max-age=20" : "public, max-age=20";
            if (path == "")
            {
                var form = _mail.Ready(p);
                await Send(c, shot.Get($"page {w.Code} {root.Length > 0} {old} {form}", v => Ready.Of("text/html; charset=utf-8", StatusHtml.Page(v, w, root, p.Theme, p.Index && !locked, form, old))), cache, false);
                return;
            }
            var fixedText = StatusText.Of(_store.Language(p));
            if (path == "status.json") await Send(c, shot.Get("json", v => Ready.Of("application/json; charset=utf-8", StatusHtml.Data(v))), locked ? cache : "public, max-age=20", !locked);
            else if (path == "feed.xml") await Send(c, shot.Get("feed", v => Ready.Of("application/atom+xml; charset=utf-8", StatusHtml.Feed(v, fixedText, _store.Address(p), p.Slug))), locked ? cache : "public, max-age=60", !locked);
            else if (path == "badge.svg") await Send(c, shot.Get("badge", v => Ready.Of("image/svg+xml; charset=utf-8", StatusHtml.Badge(v.Name, v.State, fixedText))), locked ? cache : "public, max-age=60", !locked);
            else if (path.Split('/') is ["c", var key, var file and ("status.json" or "badge.svg")] && StatusHtml.Find(shot.View, key) is { } found)
                await Send(c, shot.Get($"{found.Part.Key}/{file}", v => file == "badge.svg" ? Ready.Of("image/svg+xml; charset=utf-8", StatusHtml.Badge(found.Part.Name, found.Part.State, fixedText)) : Ready.Of("application/json; charset=utf-8", StatusHtml.Data(v, found.Part.Key))), locked ? cache : "public, max-age=60", !locked);
            else await Html(c, 404, StatusHtml.Say(w, w["gone"], w["goneText"], p.Theme, root), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (e is ClickHouseException or HttpRequestException or OperationCanceledException) { if (!c.Response.HasStarted) await Html(c, 503, StatusHtml.Say(w, w["down"], w["downText"], p?.Theme ?? ""), ct); }
        catch (Exception e) when (e is BadHttpRequestException or InvalidDataException) { if (!c.Response.HasStarted) c.Response.StatusCode = 400; }
    }

    internal static void Head(HttpContext c)
    {
        var h = c.Response.Headers;
        h["X-Content-Type-Options"] = "nosniff";
        h["X-Frame-Options"] = "DENY";
        h["Referrer-Policy"] = "same-origin";
        h["Content-Security-Policy"] = StatusHtml.Policy;
        h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
        h["Cross-Origin-Opener-Policy"] = "same-origin";
        h["Cross-Origin-Resource-Policy"] = "same-origin";
        h.CacheControl = "no-store";
    }

    private static Task Html(HttpContext c, int code, string text, CancellationToken ct)
    {
        c.Response.StatusCode = code;
        c.Response.ContentType = "text/html; charset=utf-8";
        c.Response.Headers["X-Robots-Tag"] = "noindex";
        return HttpMethods.IsHead(c.Request.Method) ? Task.CompletedTask : c.Response.WriteAsync(text, ct);
    }

    /// <param name="open">Başka sitelerdeki sayfalar da okuyabilir (rozet, JSON, besleme).</param>
    private static async Task Send(HttpContext c, Ready r, string cache, bool open)
    {
        var h = c.Response.Headers;
        h.CacheControl = cache;
        h.ETag = r.Tag;
        h.Vary = cache.StartsWith("private", StringComparison.Ordinal) ? "Accept-Encoding, Accept-Language, Cookie" : "Accept-Encoding";
        if (open) { h.AccessControlAllowOrigin = "*"; h["Cross-Origin-Resource-Policy"] = "cross-origin"; }
        if (!r.Type.StartsWith("text/html", StringComparison.Ordinal)) h["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; sandbox";
        if (c.Request.Headers.IfNoneMatch.ToString().Contains(r.Tag, StringComparison.Ordinal)) { c.Response.StatusCode = 304; return; }
        c.Response.ContentType = r.Type;
        var take = c.Request.Headers.AcceptEncoding.ToString();
        var body = r.Plain;
        if (r.Brotli.Length > 0 && take.Contains("br", StringComparison.OrdinalIgnoreCase)) (body, h.ContentEncoding) = (r.Brotli, "br");
        else if (r.Gzip.Length > 0 && take.Contains("gzip", StringComparison.OrdinalIgnoreCase)) (body, h.ContentEncoding) = (r.Gzip, "gzip");
        c.Response.ContentLength = body.Length;
        if (!HttpMethods.IsHead(c.Request.Method)) await c.Response.Body.WriteAsync(body, c.RequestAborted);
    }

    private static async Task<IFormCollection> Form(HttpContext c, CancellationToken ct)
    {
        if (c.Request.ContentType?.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) != true || c.Request.ContentLength > 4096) throw new InvalidDataException("form");
        if (c.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } f) f.MaxRequestBodySize = 4096;
        return await c.Request.ReadFormAsync(new FormOptions { ValueCountLimit = 10, KeyLengthLimit = 100, ValueLengthLimit = 2000 }, ct);
    }

    // ---- parola

    private static string Cookie(StatusPage p) => "status_" + p.Slug;
    /// <summary>Parola değişince eski çerezler geçersiz olur.</summary>
    private static string Mark(StatusPage p) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(p.Password)), 0, 12);
    private bool Entered(HttpContext c, StatusPage p) => c.Request.Cookies[Cookie(p)] is { Length: < 500 } v && _meta.Unseal(v)?.Split('|') is ["status", var slug, var exp, var mark] && slug == p.Slug && mark == Mark(p) && long.TryParse(exp, out var t) && t > DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private async Task Enter(HttpContext c, StatusPage p, StatusText w, string root, string ip, CancellationToken ct)
    {
        if (p.Password.Length == 0) { Go(c, root); return; }
        var given = (await Form(c, ct))["password"].ToString();
        if (!_tries.Take(ip) || !_pageTries.Take(p.Id)) { await Html(c, 429, StatusHtml.Lock(w, root, p.Theme, w["slow"]), ct); return; }
        // Özet bilerek yavaştır; aynı anda çok deneme işlemciyi doldurmasın
        await _hash.WaitAsync(ct);
        bool ok;
        try { ok = given.Length is > 0 and <= 200 && _meta.CheckPassword(new User("status", "", "", "", [], p.Password, true, "", default, []), given); }
        finally { _hash.Release(); }
        if (!ok) { await Html(c, 401, StatusHtml.Lock(w, root, p.Theme, w["wrong"]), ct); return; }
        c.Response.Cookies.Append(Cookie(p), _meta.Seal($"status|{p.Slug}|{DateTimeOffset.UtcNow.Add(Stay).ToUnixTimeSeconds()}|{Mark(p)}"), new() { HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = c.Request.IsHttps, Path = root.Length > 0 ? root : "/", MaxAge = Stay });
        Go(c, root);
    }

    private static void Go(HttpContext c, string root) { c.Response.StatusCode = 303; c.Response.Headers.Location = root.Length > 0 ? root : "/"; }

    // ---- abonelik

    private async Task Subscribe(HttpContext c, StatusPage p, StatusText w, string root, string ip, CancellationToken ct)
    {
        if (!_mail.Ready(p)) { await Html(c, 404, StatusHtml.Say(w, w["gone"], w["goneText"], p.Theme, root), ct); return; }
        var f = await Form(c, ct);
        if (StatusMath.Email(f["email"]) is not { } email) { await Html(c, 400, StatusHtml.SubscribeAgain(w, root, p.Theme, w["subBad"]), ct); return; }
        if (!_daily.Take(ip)) { await Html(c, 429, StatusHtml.SubscribeAgain(w, root, p.Theme, w["slow"]), ct); return; }
        // Adresin sınırı dolmuşsa da aynı cevap verilir: kimin abone olduğu ya da denediği anlaşılmaz
        if (f["website"].ToString().Length == 0 && _address.Take($"{p.Id}|{StatusMath.Mailbox(email)}") && _person.Take(StatusMath.Mailbox(email)) && _pageMails.Take(p.Id)) _ = Task.Run(() => _mail.Confirm(p, email, w.Code), CancellationToken.None);
        await Html(c, 200, StatusHtml.Say(w, w["subTitle"], w["subSent"], p.Theme, root), ct);
    }

    private async Task Letter(HttpContext c, StatusPage p, StatusText w, string root, bool join, bool get, CancellationToken ct)
    {
        var token = c.Request.Query["t"].ToString();
        c.Response.Headers["Referrer-Policy"] = "no-referrer";
        var who = join ? _mail.Joining(p, token) : null;
        var key = join ? null : _mail.Leaving(p, token);
        if (who is null && key is null) { await Html(c, 400, StatusHtml.Say(w, w["linkBad"], "", p.Theme, root), ct); return; }
        if (get) { await Html(c, 200, join ? StatusHtml.Ask(w, w["confirmTitle"], w["confirmText"], w["confirm"], root + "/confirm", token, p.Theme) : StatusHtml.Ask(w, w["leaveTitle"], w["leaveText"], w["leave"], root + "/unsubscribe", token, p.Theme), ct); return; }
        // Her ayrılma veritabanına yazar; aynı bağlantı durmadan gönderilerek yük bindirilemesin
        if (key is not null && !_leaves.Take(key)) { c.Response.Headers.RetryAfter = "3600"; await Html(c, 429, StatusHtml.Say(w, w["slow"], "", p.Theme, root), ct); return; }
        if (key is not null) { await _mail.Remove(key, ct); await Html(c, 200, StatusHtml.Say(w, w["left"], "", p.Theme, root), ct); return; }
        var ok = await _mail.Join(p, who!.Value.Email, who.Value.Language, ct);
        await Html(c, ok ? 200 : 503, StatusHtml.Say(w, ok ? w["confirmed"] : w["down"], "", p.Theme, root), ct);
    }
}
