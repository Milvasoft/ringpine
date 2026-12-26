using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LogServer.Storage;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Novell.Directory.Ldap;

namespace LogServer.Access;

/// <summary>Dış kimlikle girişte beklenen, kullanıcıya gösterilen hata.</summary>
public sealed class SsoException(string code, string? why = null) : Exception(why ?? code) { public string Code { get; } = code; }

/// <summary>Sağlayıcıdan gelen kimlik.</summary>
/// <param name="EmailVerified">Sağlayıcı söylemediyse boştur.</param>
/// <param name="Groups">Sağlayıcı grup bilgisi göndermediyse boştur.</param>
public sealed record External(string Subject, string UserName, string Name, string Email, bool? EmailVerified, string[]? Groups);

/// <summary>
/// OIDC (sunucu tarafında kod akışı, PKCE, state, nonce) ve LDAP ile giriş. Sağlayıcının belirteci tarayıcıya verilmez;
/// kimlik doğrulandıktan sonra kendi oturum çerezimiz yazılır.
/// </summary>
public sealed class Sso(MetaStore meta, Protector protector, ILogger<Sso> log)
{
    private sealed record State(string Provider, string Value, string Nonce, string Verifier, string Return, string Link, string Redirect, DateTime Until);

    public const string StateCookie = "sso", CallbackPath = "/api/auth/sso/callback";
    private readonly MetaStore _meta = meta;
    private readonly Protector _protector = protector;
    private readonly ILogger<Sso> _log = log;
    private readonly ConcurrentDictionary<string, ConfigurationManager<OpenIdConnectConfiguration>> _discovery = new();
    private readonly SemaphoreSlim _provision = new(1, 1);

    private static string Random() => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
    private Task<OpenIdConnectConfiguration> Discover(SsoProvider p, CancellationToken ct) => _discovery.GetOrAdd(p.Authority, a => new(a + "/.well-known/openid-configuration", new OpenIdConnectConfigurationRetriever(), new HttpDocumentRetriever(Outbound.Http) { RequireHttps = a.StartsWith("https:", StringComparison.OrdinalIgnoreCase) })).GetConfigurationAsync(ct);

    public string PublicUrl(HttpContext c) => _meta.General.PublicUrl is { Length: > 0 } u ? u : $"{c.Request.Scheme}://{c.Request.Host}";

    /// <summary>Kullanıcıyı sağlayıcıya yollar. <paramref name="link"/> doluysa sonuç o hesaba bağlanır.</summary>
    public async Task<string> Begin(HttpContext c, SsoProvider p, string? back, string link, CancellationToken ct)
    {
        var o = await Discover(p, ct);
        back = Local(back);
        var s = new State(p.Id, Random(), Random(), Random(), back, link, PublicUrl(c) + CallbackPath, DateTime.UtcNow.AddMinutes(10));
        c.Response.Cookies.Append(StateCookie, _meta.Seal(JsonSerializer.Serialize(s)), new() { HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = s.Redirect.StartsWith("https:", StringComparison.OrdinalIgnoreCase), Path = CallbackPath, MaxAge = TimeSpan.FromMinutes(10) });
        var q = new Dictionary<string, string> { ["client_id"] = p.ClientId, ["response_type"] = "code", ["response_mode"] = "query", ["scope"] = Scopes(p), ["redirect_uri"] = s.Redirect, ["state"] = s.Value, ["nonce"] = s.Nonce, ["code_challenge"] = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(s.Verifier))), ["code_challenge_method"] = "S256" };
        return o.AuthorizationEndpoint + (o.AuthorizationEndpoint.Contains('?') ? '&' : '?') + string.Join('&', q.Select(x => x.Key + "=" + Uri.EscapeDataString(x.Value)));
    }

    /// <summary>Yalnızca kendi sitemizdeki yola dönülür.</summary>
    internal static string Local(string? back) => back is null || !back.StartsWith('/') || back.StartsWith("//", StringComparison.Ordinal) || back.Contains('\\') || back.Any(char.IsControl) || back.Length > 2500 ? "/" : back;

    private static string Scopes(SsoProvider p) => string.Join(' ', ("openid " + (p.Scopes.Length > 0 ? p.Scopes : "profile email")).Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct());

    public async Task<(User User, SsoProvider Provider, string Return)> Finish(HttpContext c, CancellationToken ct)
    {
        var raw = _meta.Unseal(c.Request.Cookies[StateCookie]);
        c.Response.Cookies.Delete(StateCookie, new() { Path = CallbackPath });
        var s = raw is null ? null : JsonSerializer.Deserialize<State>(raw);
        if (s is null || s.Until < DateTime.UtcNow || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(s.Value), Encoding.UTF8.GetBytes(c.Request.Query["state"].ToString()))) throw new SsoException("sso_expired");
        if (c.Request.Query["error"].ToString() is { Length: > 0 } err) throw new SsoException("sso_refused", err + " " + c.Request.Query["error_description"]);
        var p = _meta.Sso.FirstOrDefault(x => x.Id == s.Provider && x is { Enabled: true, Kind: "oidc" }) ?? throw new SsoException("sso_expired");
        var x = await Exchange(p, c.Request.Query["code"].ToString(), s, ct);
        return (await Provision(p, x, s.Link, ct), p, s.Return);
    }

    private async Task<External> Exchange(SsoProvider p, string code, State s, CancellationToken ct)
    {
        var o = await Discover(p, ct);
        var form = new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = s.Redirect, ["code_verifier"] = s.Verifier, ["client_id"] = p.ClientId };
        var secret = _protector.Reveal(p.Secret);
        using var q = new HttpRequestMessage(HttpMethod.Post, o.TokenEndpoint);
        q.Headers.Accept.Add(new("application/json"));
        // Yalnızca Basic destekleyen sağlayıcılar için; diğerlerinde sır gövdede gider
        var basic = o.TokenEndpointAuthMethodsSupported is { Count: > 0 } m && !m.Contains("client_secret_post") && m.Contains("client_secret_basic");
        if (secret.Length > 0 && basic) q.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.EscapeDataString(p.ClientId) + ":" + Uri.EscapeDataString(secret))));
        else if (secret.Length > 0) form["client_secret"] = secret;
        q.Content = new FormUrlEncodedContent(form);
        using var r = await Outbound.Http.SendAsync(q, ct);
        var body = await r.Content.ReadAsStringAsync(ct);
        if (!r.IsSuccessStatusCode) throw new SsoException("sso_failed", $"token endpoint returned {(int)r.StatusCode}: {(body.Length > 300 ? body[..300] : body)}");
        using var doc = JsonDocument.Parse(body);
        string? T(string n) => doc.RootElement.TryGetProperty(n, out var v) ? v.GetString() : null;

        var idToken = T("id_token") ?? throw new SsoException("sso_failed", "the provider sent no id_token");
        var v = await Validate(p, o, idToken);
        if (v.Exception is SecurityTokenSignatureKeyNotFoundException) { _discovery[p.Authority].RequestRefresh(); v = await Validate(p, await Discover(p, ct), idToken); } // sağlayıcı anahtarını yeni değiştirmiş
        if (!v.IsValid) throw new SsoException("sso_failed", "id_token: " + v.Exception?.Message.Split('\n')[0]);
        var claims = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(Base64UrlEncoder.Decode(idToken.Split('.')[1]))!;
        if (Str(claims, "nonce") != s.Nonce) throw new SsoException("sso_failed", "nonce does not match");
        var sub = Str(claims, "sub");

        if (o.UserInfoEndpoint is { Length: > 0 } ui && T("access_token") is { } at && (Str(claims, "email").Length == 0 || !claims.ContainsKey(Groups(p))))
        {
            using var u = new HttpRequestMessage(HttpMethod.Get, ui) { Headers = { Authorization = new("Bearer", at) } };
            using var ur = await Outbound.Http.SendAsync(u, ct);
            if (ur.IsSuccessStatusCode && ur.Content.Headers.ContentType?.MediaType == "application/json" && await ur.Content.ReadFromJsonAsync<Dictionary<string, JsonElement>>(ct) is { } more && Str(more, "sub") == sub) foreach (var (k, val) in more) claims.TryAdd(k, val);
        }

        return FromClaims(claims, Groups(p));
    }

    private static string Groups(SsoProvider p) => p.GroupsClaim.Length > 0 ? p.GroupsClaim : "groups";
    private static string Str(Dictionary<string, JsonElement> c, string n) => c.TryGetValue(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    internal static External FromClaims(Dictionary<string, JsonElement> c, string groupsClaim)
    {
        bool? verified = !c.TryGetValue("email_verified", out var ev) ? null : ev.ValueKind == JsonValueKind.True || (ev.ValueKind == JsonValueKind.String && ev.GetString() == "true");
        string[]? groups = null;
        // "realm_access.roles" gibi iç içe adlar da olur
        JsonElement? g = c.TryGetValue(groupsClaim, out var direct) ? direct : null;
        if (g is null && groupsClaim.Split('.') is { Length: > 1 } path && c.TryGetValue(path[0], out var at)) { g = at; foreach (var k in path[1..]) g = g is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(k, out var n) ? n : null; }
        if (g is { ValueKind: JsonValueKind.Array } l) groups = [.. l.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)];
        else if (g is { ValueKind: JsonValueKind.String } one) groups = [one.GetString()!];
        var email = Str(c, "email");
        var user = Str(c, "preferred_username") is { Length: > 0 } pu ? pu : email.Length > 0 ? email : Str(c, "sub");
        return new(Str(c, "sub"), user, Str(c, "name") is { Length: > 0 } nm ? nm : user, email, verified, groups);
    }

    private static Task<TokenValidationResult> Validate(SsoProvider p, OpenIdConnectConfiguration o, string token) => new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
    {
        ValidAudience = p.ClientId, IssuerSigningKeys = o.SigningKeys, RequireSignedTokens = true, RequireExpirationTime = true, ClockSkew = TimeSpan.FromMinutes(2),
        ValidAlgorithms = ["RS256", "RS384", "RS512", "PS256", "PS384", "PS512", "ES256", "ES384", "ES512"],
        // Entra'nın çok kiracılı adresi yayıncıda {tenantid} yer tutucusu verir
        IssuerValidator = (iss, t, _) => iss == o.Issuer || (o.Issuer.Contains("{tenantid}") && t is JsonWebToken j && j.TryGetPayloadValue<string>("tid", out var tid) && iss == o.Issuer.Replace("{tenantid}", tid)) ? iss : throw new SecurityTokenInvalidIssuerException("unexpected issuer " + iss),
    });

    // ---- LDAP

    /// <summary>Parolayı LDAP sunucusunda dener. Kullanıcı yoksa ya da parola yanlışsa null döner.</summary>
    public async Task<External?> Ldap(SsoProvider p, string user, string password, CancellationToken ct)
    {
        if (password.Length == 0) return null; // boş parola LDAP'ta "anonim giriş" sayılır ve başarılı olur
        using var cn = await Connect(p, ct);
        var e = await Find(cn, p, user, ct);
        if (e is null) return null;
        try { await cn.BindAsync(e.Dn, password, ct); }
        catch (LdapException x) when (x.ResultCode is LdapException.InvalidCredentials or LdapException.UnwillingToPerform or LdapException.ConstraintViolation) { return null; }
        string A(params string[] n) => n.Select(k => e.GetOrDefault(k)?.StringValue).FirstOrDefault(v => !string.IsNullOrEmpty(v)) ?? "";
        var id = e.GetOrDefault("objectGUID")?.ByteValue is { Length: 16 } b ? new Guid(b).ToString() : A("entryUUID") is { Length: > 0 } uu ? uu : e.Dn.ToLowerInvariant();
        // Grup hem tam adıyla hem kısa adıyla eşlenebilir
        var groups = (e.GetOrDefault("memberOf")?.StringValueArray ?? []).SelectMany(g => new[] { g, g.Split(',')[0].Split('=')[^1] }).ToArray();
        var name = A("sAMAccountName", "uid", "cn");
        return new(id, name.Length > 0 ? name : user, A("displayName", "cn"), A("mail"), true, groups);
    }

    private async Task<LdapConnection> Connect(SsoProvider p, CancellationToken ct)
    {
        var u = new Uri(p.Authority);
        var ssl = u.Scheme == "ldaps";
        await Outbound.Resolve(u.Host, ct);
        var cn = new LdapConnection(ssl ? new LdapConnectionOptions().UseSsl() : new LdapConnectionOptions()) { ConnectionTimeout = 8000 };
        try
        {
            await cn.ConnectAsync(u.Host, u.IsDefaultPort || u.Port < 0 ? (ssl ? 636 : 389) : u.Port, ct);
            if (p.ClientId.Length > 0) await cn.BindAsync(p.ClientId, _protector.Reveal(p.Secret), ct);
            return cn;
        }
        catch { cn.Dispose(); throw; }
    }

    private static async Task<LdapEntry?> Find(LdapConnection cn, SsoProvider p, string user, CancellationToken ct)
    {
        var filter = (p.UserFilter.Length > 0 ? p.UserFilter : "(&(objectClass=person)(|(sAMAccountName={0})(uid={0})(mail={0})))").Replace("{0}", Escape(user));
        var r = await cn.SearchAsync(p.BaseDn, LdapConnection.ScopeSub, filter, ["sAMAccountName", "uid", "cn", "displayName", "mail", "memberOf", "objectGUID", "entryUUID"], false, ct);
        LdapEntry? found = null;
        await foreach (var e in r.WithCancellation(ct)) { if (found is not null) throw new SsoException("sso_failed", "the user filter matches more than one entry"); found = e; }
        return found;
    }

    internal static string Escape(string v) => string.Concat(v.Select(ch => ch is '*' or '(' or ')' or '\\' or '\0' ? "\\" + ((int)ch).ToString("x2") : ch.ToString()));

    // ---- hesap

    /// <summary>Dış kimliği yerel hesaba bağlar; gerekiyorsa hesabı açar ve rolleri gruplara göre yazar.</summary>
    public async Task<User> Provision(SsoProvider p, External x, string link, CancellationToken ct)
    {
        if (x.Subject.Length == 0) throw new SsoException("sso_failed", "the provider sent no user id");
        if (p.Domains.Length > 0 && (x.EmailVerified == false || !p.Domains.Contains(x.Email.Split('@')[^1], StringComparer.OrdinalIgnoreCase) || !x.Email.Contains('@'))) throw new SsoException("sso_domain");
        await _provision.WaitAsync(ct);
        try
        {
            await _meta.Refresh(ct);
            var key = p.Id + "|" + x.Subject;
            var u = _meta.Users.FirstOrDefault(v => v.Links.Contains(key));
            if (link.Length > 0)
            {
                if (u is not null && u.Id != link) throw new SsoException("sso_linked_other");
                var me = _meta.Users.FirstOrDefault(v => v.Id == link && v.Active) ?? throw new SsoException("sso_expired");
                if (u is null) await _meta.Save("user", me.Id, u = me with { Links = [.. me.Links.Where(l => !l.StartsWith(p.Id + "|", StringComparison.Ordinal)), key] }, ct);
                return u;
            }

            // Grup gelmediyse hiçbir grupta sayılmaz: gruptan çıkarılan kişinin eski yetkisi kalmaz
            var mapped = p.Map.Length > 0 ? p.Map.Where(m => (x.Groups ?? []).Contains(m.Group, StringComparer.OrdinalIgnoreCase)).Select(m => m.Role).Distinct().ToArray() : null;
            // Yalnızca sağlayıcının doğruladığı e-posta var olan hesaba bağlanır; yoksa başkasının adresini yazan onun hesabına girerdi.
            // Yönetici hesabı böyle bağlanmaz, sahibi profilinden bağlar: sağlayıcı ekleyebilen biri kendinden yetkili bir hesaba girebilirdi.
            u ??= _meta.ScimUser(p.Id, x);
            u ??= x is { EmailVerified: true, Email.Length: > 0 } ? _meta.Users.FirstOrDefault(v => v.Email.Equals(x.Email, StringComparison.OrdinalIgnoreCase) && Claimable(v)) : null;
            if (u is null)
            {
                if (!p.AutoCreate) throw new SsoException("sso_no_account");
                if (mapped is { Length: 0 } && p.DefaultRole.Length == 0) throw new SsoException("sso_no_role");
                var name = x.UserName; for (var i = 2; _meta.Users.Any(v => v.UserName.Equals(name, StringComparison.OrdinalIgnoreCase)); i++) name = x.UserName + i;
                u = new(Guid.NewGuid().ToString("N")[..12], name, x.Name, x.Email, [], "", true, Schema.NewSecret()[..16], DateTime.UtcNow, []);
            }

            if (!u.Active) throw new SsoException("sso_disabled");
            var roles = mapped is { Length: > 0 } ? mapped : mapped is not null || u.Roles.Length == 0 ? (p.DefaultRole.Length > 0 ? [p.DefaultRole] : []) : u.Roles;
            if (u.Id == MetaStore.FirstUser || _meta.ScimManaged(u)) roles = u.Roles;
            var next = u with { Links = u.Links.Contains(key) ? u.Links : [.. u.Links, key], Roles = roles, Name = u.Name.Length > 0 ? u.Name : x.Name, Email = u.Email.Length > 0 ? u.Email : x.Email };
            if (JsonSerializer.Serialize(next) != JsonSerializer.Serialize(_meta.Users.FirstOrDefault(v => v.Id == u.Id))) await _meta.Save("user", next.Id, next, ct);
            if (next.Roles.Length == 0) throw new SsoException("sso_no_role");
            return next;
        }
        finally { _provision.Release(); }
    }

    internal bool Claimable(User u) => u.Id != MetaStore.FirstUser && _meta.ActorOf(u) is var a && !a.Can(Perm.Users) && !a.Can(Perm.Settings);

    /// <summary>Kaydetmeden önce ayarları dener. Boş dönerse her şey yolunda.</summary>
    public async Task<string> Test(SsoProvider p, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            if (p.Kind == "ldap")
            {
                using var cn = await Connect(p, cts.Token);
                await Find(cn, p, "test-user-that-does-not-exist", cts.Token);
                return "";
            }

            _discovery.TryRemove(p.Authority, out _);
            var o = await Discover(p, cts.Token);
            if (!o.Issuer.Contains("{tenantid}") && o.Issuer.TrimEnd('/') != p.Authority) return "issuer: " + o.Issuer;
            if (o.SigningKeys.Count == 0) return "no signing keys";
            // Yanlış sır, sahte bir kodla sorulduğunda "invalid_client" olarak ortaya çıkar
            using var r = await Outbound.Http.PostAsync(o.TokenEndpoint, new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = "test", ["redirect_uri"] = "https://localhost/", ["code_verifier"] = Random(), ["client_id"] = p.ClientId, ["client_secret"] = _protector.Reveal(p.Secret) }), cts.Token);
            var body = await r.Content.ReadAsStringAsync(cts.Token);
            return body.Contains("invalid_client", StringComparison.Ordinal) || body.Contains("unauthorized_client", StringComparison.Ordinal) ? "invalid_client" : "";
        }
        catch (Exception e) when (e is LdapException or InvalidOperationException or HttpRequestException or IOException or OperationCanceledException or JsonException or System.Net.Sockets.SocketException or SsoException)
        {
            _log.LogWarning("SSO test for {Provider} failed: {Error}", p.Name, e.Message.Split('\n')[0]);
            return e is OperationCanceledException ? "timeout" : (e.InnerException?.Message ?? e.Message).Split('\n')[0];
        }
    }
}
