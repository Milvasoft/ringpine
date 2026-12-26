using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LogServer.Storage;
using Microsoft.AspNetCore.WebUtilities;

namespace LogServer.Access;

/// <summary>Kişinin MCP'ye bağladığı uygulama (Claude gibi). Jetonlar saklanmaz, imzalıdır; bu kayıt silinince hepsi geçersiz olur.</summary>
/// <param name="Stamp">Bağlandığı andaki oturum damgası: parola değişince ya da "her yerden çıkış" denince bağlantı da biter.</param>
/// <param name="Host">Uygulamanın dönüş adresi. Adı kendisi söyler, doğrulanamaz; adresi ise gerçektir.</param>
/// <param name="Access">read ya da control.</param>
/// <param name="Turn">Yenileme jetonunun sırası. Her yenilemede artar; eski sıra yeniden gelirse jeton çalınmış demektir.</param>
public sealed record ConnectedApp(string Id, string User, string Stamp, string Name, string Host, string Access, int Turn, DateTime Created, DateTime Used);

/// <summary>
/// Uygulamaların anahtar istemeden, kişinin girişiyle MCP'ye bağlanması: OAuth 2.1 (PKCE), RFC 8414, 9728, 7591, 7009 ve 9207.
/// Verilen jeton yalnızca /mcp'de geçer ve kişinin o anki yetkisini aşamaz.
/// </summary>
public static partial class Apps
{
    public const string Kind = "app", Codes = "app_code", Prefix = "ri_ap_";
    public static readonly TimeSpan Short = TimeSpan.FromHours(1), Idle = TimeSpan.FromDays(90), CodeLife = TimeSpan.FromSeconds(90), Grace = TimeSpan.FromMinutes(1);
    private const int Most = 50;
    private static readonly SemaphoreSlim One = new(1, 1);

    public sealed record Client(string N, string[] R);
    public sealed record Ask(string? ClientId, string? RedirectUri, string? ResponseType, string? Challenge, string? Method, string? State, string? Resource, string? Access, bool Allow);
    private sealed record Code(string User, string Stamp, string Name, string Client, string Redirect, string Challenge, string Access, DateTime Until);

    public static string Base(HttpContext c, MetaStore m) => (m.General.PublicUrl is { Length: > 0 } u ? u : $"{c.Request.Scheme}://{c.Request.Host}").TrimEnd('/');

    /// <summary>401 cevabında istemciye nereden giriş yapılacağını söyler. Kök adres de MCP'dir; kişi sonuna /mcp yazmayı unutabilir.</summary>
    public static void Challenge(HttpContext c, MetaStore m, bool sent) =>
        c.Response.Headers.WWWAuthenticate = $"Bearer {(sent ? "error=\"invalid_token\", " : "")}resource_metadata=\"{Base(c, m)}/.well-known/oauth-protected-resource{(c.Request.Path == "/" ? "" : "/mcp")}\"";

    public static void Map(WebApplication app)
    {
        static object Resource(string url, string at) => new { resource = url + at, authorization_servers = new[] { url }, scopes_supported = new[] { "read", "control" }, bearer_methods_supported = new[] { "header" }, resource_name = Settings.Brand };
        app.MapGet("/.well-known/oauth-protected-resource", (HttpContext c, MetaStore m) => Results.Json(Resource(Base(c, m), "")));
        app.MapGet("/.well-known/oauth-protected-resource/mcp", (HttpContext c, MetaStore m) => Results.Json(Resource(Base(c, m), "/mcp")));
        app.MapGet("/.well-known/oauth-authorization-server", (HttpContext c, MetaStore m) =>
        {
            var u = Base(c, m);
            return Results.Json(new
            {
                issuer = u, authorization_endpoint = u + "/oauth/authorize", token_endpoint = u + "/oauth/token", registration_endpoint = u + "/oauth/register", revocation_endpoint = u + "/oauth/revoke",
                response_types_supported = new[] { "code" }, response_modes_supported = new[] { "query" }, grant_types_supported = new[] { "authorization_code", "refresh_token" }, code_challenge_methods_supported = new[] { "S256" },
                token_endpoint_auth_methods_supported = new[] { "none" }, revocation_endpoint_auth_methods_supported = new[] { "none" }, scopes_supported = new[] { "read", "control" }, authorization_response_iss_parameter_supported = true,
            });
        });
        // Burada olmayan bir bilgi dosyası için arayüzün sayfası dönmesin: istemci onu bozuk cevap sanır
        app.MapFallback("/.well-known/{**path}", () => Results.StatusCode(404));

        app.MapPost("/oauth/register", Register);
        app.MapPost("/oauth/token", Token);
        app.MapPost("/oauth/revoke", async (HttpContext c, MetaStore m, CancellationToken ct) =>
        {
            if (await Form(c, ct) is not { } f) return Bad("invalid_request", "a form is expected");
            // Kimin jetonu olduğu söylenmez; geçersizse de cevap aynıdır (RFC 7009)
            if ((m.Opened("app_refresh", Bare(f("token"))) ?? m.Opened("app_access", Bare(f("token")))) is { } t && Load(await m.Get(Kind, t.Split('|')[0], ct)) is { } a) await m.Delete(Kind, a.Id, ct);
            return Results.Ok();
        });

        var api = app.MapGroup("/api/oauth").WithMetadata(new PersonOnly());
        api.MapPost("/check", (HttpContext c, MetaStore m, Ask r) =>
        {
            var (client, to) = Checked(c, m, r);
            return Results.Json(new { name = client.N, host = Place(to), local = to.IsLoopback });
        }).Need(Perm.Logs);
        api.MapPost("/answer", Answer).Need(Perm.Logs);

        var me = app.MapGroup("/api/me/apps").WithMetadata(new PersonOnly()).Need(null);
        me.MapGet("", (HttpContext c, MetaStore m) => Results.Json(m.AppsOf(c.Me()).Select(a => new { a.Id, a.Name, a.Host, a.Access, a.Created, a.Used })));
        me.MapDelete("/{id}", async (HttpContext c, MetaStore m, Activity log, string id, CancellationToken ct) =>
        {
            var a = m.AppsOf(c.Me()).FirstOrDefault(x => x.Id == id) ?? throw new KeyNotFoundException();
            await m.Delete(Kind, id, ct);
            await log.Add(c, "app.disconnect", a.Name, a.Host);
            return Results.NoContent();
        });
    }

    // İstemcinin kaydı saklanmaz: kimliği, kendi adı ve dönüş adreslerinin imzalı halidir. Girişsiz bir uç böylece veritabanını dolduramaz.
    private static async Task<IResult> Register(HttpContext c, MetaStore m, CancellationToken ct)
    {
        if (!m.Ready) return Results.StatusCode(503);
        JsonElement r;
        try { r = JsonSerializer.Deserialize<JsonElement>(await Text(c, ct) ?? ""); }
        catch (JsonException) { return Bad("invalid_client_metadata", "JSON is expected"); }
        if (r.ValueKind != JsonValueKind.Object) return Bad("invalid_client_metadata", "JSON is expected");
        var uris = r.TryGetProperty("redirect_uris", out var l) && l.ValueKind == JsonValueKind.Array ? l.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : "").Distinct().ToArray() : [];
        if (uris.Length is 0 or > 10 || uris.Any(u => u.Length > 500 || !Safe(u)) || uris.Sum(u => u.Length) > 1500) return Bad("invalid_redirect_uri", "redirect_uris: up to 10 addresses with https, http on this computer, or an application scheme");
        var name = r.TryGetProperty("client_name", out var n) && n.ValueKind == JsonValueKind.String ? Shown(n.GetString()!) : "";
        if (name.Length == 0) name = Place(new(uris[0]));
        c.Response.Headers.CacheControl = "no-store";
        return Results.Json(new { client_id = m.Ticket("app_client", JsonSerializer.Serialize(new Client(name, uris))), client_id_issued_at = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), client_name = name, redirect_uris = uris, grant_types = new[] { "authorization_code", "refresh_token" }, response_types = new[] { "code" }, token_endpoint_auth_method = "none", scope = "read control" }, statusCode: 201);
    }

    private static (Client Client, Uri To) Checked(HttpContext c, MetaStore m, Ask r)
    {
        if (m.Opened("app_client", r.ClientId) is not { } text) throw new ArgumentException("app_unknown");
        var client = JsonSerializer.Deserialize<Client>(text)!;
        if (r.RedirectUri is not { Length: > 0 } to || !Safe(to) || !client.R.Any(x => Matches(x, to))) throw new ArgumentException("app_address");
        if (r.ResponseType != "code" || r.Method != "S256" || r.Challenge is null || !ChallengeFormat().IsMatch(r.Challenge) || r.State is { Length: > 2000 }) throw new ArgumentException("app_request");
        if (!Ours(c, m, r.Resource)) throw new ArgumentException("app_resource");
        return (client, new(to));
    }

    private static async Task<IResult> Answer(HttpContext c, MetaStore m, Activity log, Ask r, CancellationToken ct)
    {
        var (client, to) = Checked(c, m, r);
        string Back(params (string, string?)[] q) => QueryHelpers.AddQueryString(r.RedirectUri!, q.Append(("state", r.State)).Append(("iss", Base(c, m))).Where(x => x.Item2 is not null).ToDictionary(x => x.Item1, x => x.Item2));
        if (!r.Allow) return Results.Json(new { to = Back(("error", "access_denied")) });
        if (r.Access is not ("read" or "control")) throw new ArgumentException("app_request");
        foreach (var (key, v) in await m.List(Codes, ct)) if (v.Deserialize<Code>()!.Until < DateTime.UtcNow) await m.Put(Codes, key, "{}", ct, deleted: true);
        var code = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        await m.Put(Codes, Hash(code), JsonSerializer.Serialize(new Code(c.Me().Id, m.AppStamp(c.Me()), client.N, Hash(r.ClientId!), r.RedirectUri!, r.Challenge!, r.Access, DateTime.UtcNow + CodeLife)), ct);
        await log.Add(c, "app.connect", client.N, $"{Place(to)} {r.Access}");
        return Results.Json(new { to = Back(("code", code)) });
    }

    private static async Task<IResult> Token(HttpContext c, MetaStore m, ILogger<ConnectedApp> log, CancellationToken ct)
    {
        c.Response.Headers.CacheControl = "no-store";
        if (!m.Ready) return Results.StatusCode(503);
        if (await Form(c, ct) is not { } f) return Bad("invalid_request", "a form is expected");
        if (f("resource") is { Length: > 0 } asked && !Ours(c, m, asked)) return Bad("invalid_target", "this server gives tokens only for its own /mcp");
        await One.WaitAsync(ct); // aynı kod ya da aynı yenileme jetonu aynı anda iki kez kullanılamasın
        try
        {
            if (f("grant_type") == "authorization_code")
            {
                var key = Hash(f("code"));
                if ((await m.Get(Codes, key, ct))?.Deserialize<Code>() is not { } code) return Bad("invalid_grant", "the code is unknown or was used");
                await m.Put(Codes, key, "{}", ct, deleted: true); // yanlış denense de bir kez geçer
                if (code.Until < DateTime.UtcNow || code.Client != Hash(f("client_id")) || code.Redirect != f("redirect_uri") || f("code_verifier") is not { Length: >= 43 and <= 128 } v || WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(v))) != code.Challenge) return Bad("invalid_grant", "the code does not belong to this request");
                if (m.Users.FirstOrDefault(x => x.Id == code.User) is not { Active: true } u || m.AppStamp(u) != code.Stamp) return Bad("invalid_grant", "the account changed");
                foreach (var old in m.AppsOf(u).Skip(Most - 1)) await m.Put(Kind, old.Id, "{}", ct, deleted: true);
                var a = new ConnectedApp(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12)), u.Id, code.Stamp, code.Name, Place(new(code.Redirect)), code.Access, 1, DateTime.UtcNow, DateTime.UtcNow);
                await m.Save(Kind, a.Id, a, ct);
                return Given(m, a, code.Client);
            }

            if (f("grant_type") != "refresh_token") return Bad("unsupported_grant_type", "authorization_code or refresh_token");
            if (m.Opened("app_refresh", Bare(f("refresh_token")))?.Split('|') is not [var id, var n, var client] || client != Hash(f("client_id")) && f("client_id").Length > 0 || Load(await m.Get(Kind, id, ct)) is not { } app || m.AppUser(app) is null) return Bad("invalid_grant", "the connection has ended; connect again");
            var turn = int.Parse(n, System.Globalization.CultureInfo.InvariantCulture);
            // Cevabı alamayan istemci aynı jetonla yeniden dener: bir dakika içinde aynı sonucu alır
            if (turn == app.Turn - 1 && app.Used > DateTime.UtcNow - Grace) return Given(m, app, client);
            if (turn != app.Turn)
            {
                await m.Delete(Kind, app.Id, ct);
                log.LogWarning("A used refresh token of the connected application {App} came again. The connection was closed.", app.Name);
                return Bad("invalid_grant", "the token was used before; connect again");
            }

            app = app with { Turn = app.Turn + 1, Used = DateTime.UtcNow };
            await m.Save(Kind, app.Id, app, ct);
            return Given(m, app, client);
        }
        finally { One.Release(); }

        static IResult Given(MetaStore store, ConnectedApp a, string client) => Results.Json(new
        {
            access_token = Prefix + store.Ticket("app_access", $"{a.Id}|{DateTimeOffset.UtcNow.Add(Short).ToUnixTimeSeconds()}"), token_type = "Bearer", expires_in = (int)Short.TotalSeconds,
            refresh_token = Prefix + store.Ticket("app_refresh", $"{a.Id}|{a.Turn}|{client}"), scope = a.Access,
        });
    }

    internal static ConnectedApp? Load(JsonElement? v) => v?.Deserialize<ConnectedApp>();
    internal static string Bare(string s) => s.StartsWith(Prefix, StringComparison.Ordinal) ? s[Prefix.Length..] : "";
    private static IResult Bad(string error, string text) => Results.Json(new { error, error_description = text }, statusCode: 400);
    private static string Hash(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    private static bool Ours(HttpContext c, MetaStore m, string? resource) => string.IsNullOrEmpty(resource) || resource.TrimEnd('/') is var r && (r.Equals(Base(c, m), StringComparison.OrdinalIgnoreCase) || r.Equals(Base(c, m) + "/mcp", StringComparison.OrdinalIgnoreCase));
    private static string Place(Uri u) => u.Scheme is "http" or "https" ? u.IsDefaultPort || u.IsLoopback ? u.IdnHost : $"{u.IdnHost}:{u.Port}" : u.Scheme + ":";
    // Yön değiştiren ve görünmeyen karakterler adı başka göstermesin
    private static string Shown(string s) { s = new string([.. s.Where(x => !char.IsControl(x) && char.GetUnicodeCategory(x) is not (System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator or System.Globalization.UnicodeCategory.Surrogate))]).Trim(); return s.Length > 60 ? s[..60] : s; }

    /// <summary>Dönüş adresi: https, bu bilgisayardaki http ya da uygulamanın kendi şeması. Tarayıcının çalıştıracağı şemalar geçmez.</summary>
    internal static bool Safe(string s) => !s.Any(x => char.IsControl(x) || x is ' ' or '\\') && Uri.TryCreate(s, UriKind.Absolute, out var u) && u.Fragment.Length == 0 && u.UserInfo.Length == 0
        && (u.Scheme == "https" || u.Scheme == "http" && u.IsLoopback || !Blocked.Contains(u.Scheme) && s.StartsWith(u.Scheme + ":/", StringComparison.OrdinalIgnoreCase));
    private static readonly HashSet<string> Blocked = ["http", "javascript", "data", "vbscript", "file", "blob", "about", "view-source", "filesystem", "ftp", "ws", "wss", "mailto", "ms-msdt", "search-ms", "intent"];

    /// <summary>Adres harfi harfine aynı olmalı; bu bilgisayardaki programların kapısı her seferinde değişebilir (RFC 8252).</summary>
    internal static bool Matches(string known, string asked)
    {
        if (known == asked) return true;
        var (a, b) = (new Uri(known), new Uri(asked));
        return a.Scheme == "http" && b.Scheme == "http" && a.IsLoopback && b.IsLoopback && a.Host == b.Host && a.PathAndQuery == b.PathAndQuery;
    }

    private static async Task<string?> Text(HttpContext c, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[4096];
        for (int n; (n = await c.Request.Body.ReadAsync(buf, ct)) > 0;) { ms.Write(buf, 0, n); if (ms.Length > 16_384) return null; }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static async Task<Func<string, string>?> Form(HttpContext c, CancellationToken ct)
    {
        if (c.Request.ContentType?.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) != true || await Text(c, ct) is not { } t) return null;
        var q = QueryHelpers.ParseQuery(t);
        return q.Any(x => x.Value.Count > 1) ? null : k => q.TryGetValue(k, out var v) ? v.ToString() : "";
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{43}$")] private static partial Regex ChallengeFormat();
}
