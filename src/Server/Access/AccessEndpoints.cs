using System.Collections.Concurrent;
using System.Net.Mail;
using LogServer.Storage;
using Microsoft.AspNetCore.Mvc;

namespace LogServer.Access;

/// <summary>Giriş, profil, kullanıcı, rol ve tek oturum açma uçları.</summary>
public static class AccessEndpoints
{
    public sealed record SetupRequest(string? Password, string? UserName, string? Name);
    public sealed record LoginRequest(string? Password, string? UserName, string? Code);
    public sealed record MeRequest(string? Name, string? Email, string[]? Hide);
    public sealed record PasswordRequest(string? Current, string? Password);
    public sealed record CodeRequest(string? Code, string? Password);
    public sealed record UserRequest(string? UserName, string? Name, string? Email, string[]? Roles, string? Password, bool? Active);
    public sealed record RoleRequest(string? Name, string? Description, string[]? Permissions, Limit[]? Limits = null);
    public sealed record SsoRequest(string? Kind, string? Name, bool Enabled, string? Authority, string? ClientId, string? Secret, string? Scopes, string? GroupsClaim, bool AutoCreate, string? DefaultRole, string[]? Domains, GroupRole[]? Map, string? BaseDn, string? UserFilter, string? Metadata = null);

    /// <summary>Aynı adres ve kullanıcı adı için 5, aynı adresten toplam 40 yanlış deneme; sonra 5 dakika beklenir. Ofisteki tek kişi herkesi kilitlemez.</summary>
    internal const int MaxFailures = 5, MaxFromAddress = 40;
    private static readonly ConcurrentDictionary<string, (int Count, DateTime Until)> Failures = new();
    /// <summary>Uygulamaya yeni eklenen ama henüz kodla doğrulanmamış iki adım anahtarları.</summary>
    private static readonly ConcurrentDictionary<string, (string Secret, DateTime Until)> Pending = new();

    public static void Map(WebApplication app)
    {
        Auth(app);
        Me(app);
        Users(app);
        Roles(app);
        Providers(app);
        app.MapGet("/api/activity", async (Activity a, string? actor, string? action, DateTime? before, int? limit, CancellationToken ct) => Results.Json(await a.List(actor, action, before?.ToUniversalTime(), limit ?? 100, ct))).Need(Perm.Activity);
        app.MapGet("/api/settings/general", (HttpContext c, MetaStore m, Sso sso, Protector p) => Results.Json(new { m.General.PublicUrl, m.General.PasswordLogin, m.General.Language, loginPage = LoginPage(m), detected = $"{c.Request.Scheme}://{c.Request.Host}", encrypts = p.Encrypts })).Need(Perm.Settings);
        app.MapPut("/api/settings/general", async (HttpContext c, MetaStore m, Activity log, General r, CancellationToken ct) =>
        {
            var url = string.IsNullOrWhiteSpace(r.PublicUrl) ? "" : Outbound.Url(r.PublicUrl, "public");
            if (!r.PasswordLogin && !m.Sso.Any(x => x.Enabled)) throw new ArgumentException("sso_first");
            // Parolayla girişi kapatmak bir erişim kararıdır
            if (r.PasswordLogin != m.General.PasswordLogin && !c.Actor().Can(Perm.Users)) return Results.Json(new { error = "forbidden" }, statusCode: 403);
            await m.Save("setting", "general", new General(url, r.PasswordLogin, r.Language is "tr" or "zh" or "fr" ? r.Language : "en", r.LoginPage is "forest" or "classic" ? r.LoginPage : m.General.LoginPage), ct);
            await log.Add(c, "settings.general", url, r.PasswordLogin ? "" : "password sign-in off");
            return Results.NoContent();
        }).Need(Perm.Settings);
    }

    private static string LoginPage(MetaStore m) => m.General.LoginPage ?? "forest";

    // ---- giriş

    private static CookieOptions Cookie(HttpContext c, MetaStore m) => new() { HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = c.Request.IsHttps, Path = "/", MaxAge = m.SessionLife };

    internal static bool Locked(string key, int max = MaxFailures) => Failures.TryGetValue(key, out var f) && f.Count >= max && f.Until > DateTime.UtcNow;
    internal static void Fail(string key)
    {
        if (Failures.Count > 20_000) foreach (var (k, v) in Failures) if (v.Until < DateTime.UtcNow) Failures.TryRemove(k, out _);
        Failures.AddOrUpdate(key, (1, DateTime.UtcNow.AddMinutes(5)), (_, x) => (x.Until < DateTime.UtcNow ? 1 : x.Count + 1, DateTime.UtcNow.AddMinutes(5)));
    }

    private static void Session(HttpContext c, MetaStore m, User u, string how) => c.Response.Cookies.Append(Guard.Cookie, m.NewSession(u, Activity.Ip(c), c.Request.Headers.UserAgent.ToString(), how), Cookie(c, m));

    internal static void SignIn(HttpContext c, MetaStore m, User u, Activity log, string how)
    {
        Session(c, m, u, how);
        _ = log.Add(u.Id, u.Name, Activity.Ip(c), "auth.login", u.UserName, how, true);
        _ = Task.Run(async () => { try { await m.Put("seen", u.Id, $"\"{DateTime.UtcNow:O}\""); } catch (Exception e) when (e is HttpRequestException or ClickHouseException or TaskCanceledException) { /* son giriş zamanı yalnızca bilgidir */ } });
    }

    private static void Auth(WebApplication app)
    {
        app.MapGet("/api/auth", (HttpContext c, MetaStore m) =>
        {
            var u = m.SessionUser(c.Request.Cookies[Guard.Cookie]);
            return Results.Json(new
            {
                brand = Settings.Brand, ready = m.Ready, setup = m.Ready && !m.HasUsers, signedIn = u is not null, passwordLogin = m.General.PasswordLogin || m.Sso.Any(p => p is { Enabled: true, Kind: "ldap" }),
                passkeys = m.Users.Any(x => x is { Active: true, Passkeys.Length: > 0 } && (m.General.PasswordLogin || x.Id == MetaStore.FirstUser)), minPassword = m.Security.MinPassword, loginPage = LoginPage(m),
                sso = m.Sso.Where(p => p is { Enabled: true, Kind: "oidc" or "saml" }).Select(p => new { p.Id, p.Name }),
                user = u is null ? null : new { u.Id, u.UserName, u.Name, u.Email, roles = m.Roles.Where(r => u.Roles.Contains(r.Id)).Select(r => new { r.Id, r.Name }), permissions = m.ActorOf(u).Permissions, u.MustChange, hasPassword = u.Password.Length > 0, fixedPassword = u.Id == MetaStore.FirstUser && m.FixedPassword, passkeys = u.Passkeys?.Length ?? 0, secondStepMissing = m.MissesSecondStep(u), twoStep = u.Totp.Length > 0, recoveryLeft = u.Recovery?.Length ?? 0, hide = u.Hide ?? [], links = u.Links.Select(l => l.Split('|')[0]) },
            });
        });
        app.MapPost("/api/auth/setup", async (HttpContext c, MetaStore m, Activity log, SetupRequest r, CancellationToken ct) =>
        {
            await m.Refresh(ct); // başka bir sunucu hesabı az önce açmış olabilir
            if (m.HasUsers) return Results.StatusCode(409);
            var u = new User(MetaStore.FirstUser, UserName(r.UserName ?? "admin"), Text(r.Name, 80) is { Length: > 0 } n ? n : "Admin", "", ["admin"], MetaStore.HashPassword(Password(m, r.Password)), true, Schema.NewSecret()[..16], DateTime.UtcNow, []);
            await m.Save("user", u.Id, u, ct);
            SignIn(c, m, u, log, "setup");
            return Results.NoContent();
        });
        app.MapPost("/api/auth/login", async (HttpContext c, MetaStore m, Sso sso, Protector prot, Activity log, ILogger<Sso> trace, LoginRequest r, CancellationToken ct) =>
        {
            var name = Text(r.UserName, 200) is { Length: > 0 } n ? n : m.Users.FirstOrDefault(x => x.Id == MetaStore.FirstUser)?.UserName ?? "admin";
            string ip = Activity.Ip(c), who = ip + "|" + name.ToLowerInvariant();
            if (Locked(who) || Locked(ip, MaxFromAddress)) return Results.StatusCode(429);
            if (!m.Ready) return Results.StatusCode(503);
            var password = r.Password is { Length: <= 200 } pw ? pw : "";
            var u = m.Users.FirstOrDefault(x => x.UserName.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? (name.Contains('@') ? m.Users.FirstOrDefault(x => x.Email.Equals(name, StringComparison.OrdinalIgnoreCase)) : null);
            var ok = m.CheckPassword(u, password) && u is { Active: true } && (m.General.PasswordLogin || u.Id == MetaStore.FirstUser);
            var how = "password";
            if (!ok && password.Length > 0 && (u is null || u.Password.Length == 0) && m.Sso.FirstOrDefault(p => p is { Enabled: true, Kind: "ldap" }) is { } ldap)
            {
                try { if (await sso.Ldap(ldap, name, password, ct) is { } x) { u = await sso.Provision(ldap, x, "", ct); ok = true; how = ldap.Name; } }
                catch (SsoException e) { _ = log.Add("", name, ip, "auth.failed", name, e.Message, false); return Results.Json(new { error = e.Code }, statusCode: 403); }
                catch (Exception e) when (e is Novell.Directory.Ldap.LdapException or IOException or System.Net.Sockets.SocketException or HttpRequestException or InvalidOperationException) { trace.LogWarning("LDAP sign-in failed: {Error}", e.Message.Split('\n')[0]); return Results.Json(new { error = "ldap_down" }, statusCode: 503); }
            }

            if (ok && how == "password" && u!.Totp.Length > 0)
            {
                if (string.IsNullOrWhiteSpace(r.Code)) return Results.Json(new { error = "code_needed" }, statusCode: 401);
                var code = r.Code.Trim();
                if (!Totp.Check(u.Id, prot.Reveal(u.Totp), code, DateTimeOffset.UtcNow))
                {
                    var h = Totp.Hash(code);
                    // Kod güncel kayıtta aranır: başka sunucuda kullanılmış kod ikinci kez geçmez
                    var used = false;
                    if (u.Recovery?.Contains(h) == true) try { u = await m.Change(u, x => x.Recovery?.Contains(h) == true ? x with { Recovery = [.. x.Recovery.Where(y => y != h)] } : throw new KeyNotFoundException(), ct); used = true; } catch (KeyNotFoundException) { }
                    if (!used) { Fail(who); Fail(ip); _ = log.Add(u.Id, u.Name, ip, "auth.failed", name, "code", false); return Results.Json(new { error = "bad_code" }, statusCode: 401); }
                    how = "recovery code";
                }
            }
            // İkinci adımı geçiş anahtarı olan hesap yalnızca parolayla girerse kural atlanmış olur
            else if (ok && how == "password" && u!.Passkeys is { Length: > 0 } && m.RequiresSecondStep(u)) { Failures.TryRemove(who, out _); return Results.Json(new { error = "passkey_needed" }, statusCode: 401); }

            if (!ok)
            {
                Fail(who); Fail(ip);
                _ = log.Add(u?.Id ?? "", name, ip, "auth.failed", name, "", false);
                await Task.Delay(300, ct);
                return Results.StatusCode(401);
            }

            Failures.TryRemove(who, out _);
            SignIn(c, m, u!, log, how);
            return Results.NoContent();
        });
        app.MapPost("/api/auth/logout", async (HttpContext c, MetaStore m, CancellationToken ct) => { if (m.SessionUser(c.Request.Cookies[Guard.Cookie]) is not null) try { await m.CloseSession(MetaStore.SessionId(c.Request.Cookies[Guard.Cookie]), ct); } catch (Exception e) when (e is HttpRequestException or ClickHouseException) { /* kapandığı bellekte duruyor, yenilemede yazılır */ } c.Response.Cookies.Delete(Guard.Cookie); return Results.NoContent(); });

        app.MapGet("/api/auth/sso/{id}", async (HttpContext c, MetaStore m, Sso sso, Saml saml, ILogger<Sso> log, string id, string? to, string? link, CancellationToken ct) =>
        {
            if (m.Sso.FirstOrDefault(p => p.Id == id && p is { Enabled: true, Kind: "oidc" or "saml" }) is not { } p) return Results.Redirect("/?sso=sso_failed");
            // Bağlama isteğini yalnızca oturum sahibi başlatabilir: oturum çerezi başka siteden gelen istekte gönderilmez
            var me = link == "1" ? m.SessionUser(c.Request.Cookies[Guard.Cookie])?.Id : "";
            if (me is null) return Results.Redirect("/?sso=sso_expired");
            try { return Results.Redirect(p.Kind == "saml" ? await saml.Begin(c, p, to, me, ct) : await sso.Begin(c, p, to, me, ct)); }
            catch (SsoException e) { log.LogWarning("SSO sign-in could not start: {Error}", e.Message); return Results.Redirect("/?sso=" + e.Code); }
            catch (Exception e) when (e is InvalidOperationException or HttpRequestException or IOException or OperationCanceledException) { log.LogWarning("SSO provider {Provider} is not reachable: {Error}", p.Name, e.Message.Split('\n')[0]); return Results.Redirect("/?sso=sso_down"); }
        });
        app.MapGet(Sso.CallbackPath, (HttpContext c, MetaStore m, Sso sso, Activity log, ILogger<Sso> trace, CancellationToken ct) => Finish(c, m, log, trace, sso.Finish, ct));
        app.MapGet(Saml.FinishPath, (HttpContext c, MetaStore m, Saml saml, Activity log, ILogger<Sso> trace, CancellationToken ct) => Finish(c, m, log, trace, saml.Finish, ct));
        app.MapGet(Saml.MetadataPath, async (HttpContext c, Saml saml, CancellationToken ct) => Results.Text(await saml.Metadata(c, ct), "application/samlmetadata+xml"));
        app.MapGet(Saml.CertificatePath, async (Saml saml, CancellationToken ct) => Results.File(System.Text.Encoding.ASCII.GetBytes(await saml.Certificate(ct)), "application/x-pem-file", "ringpine-saml-encryption.crt"));
        app.MapPost(Saml.AcsPath, async (HttpContext c, Saml saml, Activity log, ILogger<Sso> trace, CancellationToken ct) =>
        {
            c.Response.Headers.CacheControl = "no-store";
            c.Response.StatusCode = 303;
            var to = Saml.FinishPath;
            try { await saml.Receive(c, ct); }
            catch (SsoException e) { trace.LogWarning("SAML response was refused: {Code} {Why}", e.Code, e.Message); _ = log.Add("", "", Activity.Ip(c), "auth.failed", "SAML", e.Message.Length > 300 ? e.Message[..300] : e.Message, false); to = "/?sso=" + e.Code; }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException) { trace.LogWarning("SAML sign-in failed: {Error}", e.Message.Split('\n')[0]); to = "/?sso=sso_down"; }
            c.Response.Headers.Location = to;
        }).DisableAntiforgery();

        static async Task<IResult> Finish(HttpContext c, MetaStore m, Activity log, ILogger<Sso> trace, Func<HttpContext, CancellationToken, Task<(User User, SsoProvider Provider, string Return)>> finish, CancellationToken ct)
        {
            c.Response.Headers.CacheControl = "no-store";
            try { var (u, p, back) = await finish(c, ct); SignIn(c, m, u, log, p.Name); return Results.Redirect(back); }
            catch (SsoException e) { trace.LogWarning("SSO sign-in was refused: {Code} {Why}", e.Code, e.Message); _ = log.Add("", "", Activity.Ip(c), "auth.failed", "SSO", e.Message, false); return Results.Redirect("/?sso=" + e.Code); }
            catch (Exception e) when (e is InvalidOperationException or HttpRequestException or IOException or OperationCanceledException or System.Text.Json.JsonException) { trace.LogWarning("SSO sign-in failed: {Error}", e.Message.Split('\n')[0]); return Results.Redirect("/?sso=sso_down"); }
        }
    }

    private static IEnumerable<object> Shown(MetaStore m, User u, string current) => m.Sessions(u).Select(s => new { s.Id, s.Created, s.Used, s.Until, s.Ip, s.Agent, s.How, current = s.Id == current });
    private static async Task<IResult> Close(HttpContext c, MetaStore m, Activity log, User u, string id, CancellationToken ct)
    {
        if (m.Sessions(u).All(s => s.Id != id)) return Results.NotFound();
        await m.CloseSession(id, ct);
        await log.Add(c, "user.session-close", u.UserName);
        return Results.NoContent();
    }

    // ---- profil

    private static void Me(WebApplication app)
    {
        var me = app.MapGroup("/api/me").Need(null).WithMetadata(new PersonOnly());
        me.MapPut("", async (HttpContext c, MetaStore m, MeRequest r, CancellationToken ct) =>
        {
            await m.Change(c.Me(), u => u with { Name = r.Name is null ? u.Name : Required(Text(r.Name, 80), "name_required"), Email = r.Email is null ? u.Email : Email(m, r.Email, u.Id), Hide = r.Hide is null ? u.Hide : [.. r.Hide.Where(x => x is "alert" or "system")] }, ct);
            return Results.NoContent();
        });
        me.MapPost("/password", async (HttpContext c, MetaStore m, Activity log, PasswordRequest r, CancellationToken ct) =>
        {
            var u = c.Me();
            if (u.Id == MetaStore.FirstUser && m.FixedPassword) throw new ArgumentException("password_fixed");
            if (u.Password.Length > 0) Confirm(m, u, r.Current); else throw new ArgumentException("password_none");
            var hash = MetaStore.HashPassword(Password(m, r.Password));
            var next = await m.Change(u, x => x with { Password = hash, Stamp = Schema.NewSecret()[..16], MustChange = false }, ct);
            await log.Add(c, "user.password", u.UserName);
            Session(c, m, next, "password"); // diğer oturumlar kapanır, bu açık kalır
            return Results.NoContent();
        });
        me.MapPost("/sign-out-everywhere", async (HttpContext c, MetaStore m, Activity log, CancellationToken ct) =>
        {
            var next = await m.Change(c.Me(), u => u with { Stamp = Schema.NewSecret()[..16] }, ct);
            await log.Add(c, "user.sign-out-everywhere", next.UserName);
            Session(c, m, next, "");
            return Results.NoContent();
        });
        me.MapGet("/sessions", (HttpContext c, MetaStore m) => Results.Json(Shown(m, c.Me(), MetaStore.SessionId(c.Request.Cookies[Guard.Cookie]))));
        me.MapDelete("/sessions/{id}", (HttpContext c, MetaStore m, Activity log, string id, CancellationToken ct) => Close(c, m, log, c.Me(), id, ct));
        me.MapPost("/two-step", (HttpContext c, MetaStore m, CodeRequest r) =>
        {
            var u = c.Me();
            if (u.Password.Length == 0 && !(u.Id == MetaStore.FirstUser && m.FixedPassword)) throw new ArgumentException("password_none");
            Confirm(m, u, r.Password);
            var secret = Totp.NewSecret();
            Pending[u.Id] = (secret, DateTime.UtcNow.AddMinutes(15));
            return Results.Json(new { secret, uri = $"otpauth://totp/{Uri.EscapeDataString(Settings.Brand + ":" + u.UserName)}?secret={secret}&issuer={Uri.EscapeDataString(Settings.Brand)}" });
        });
        me.MapPost("/two-step/confirm", async (HttpContext c, MetaStore m, Protector prot, Activity log, CodeRequest r, CancellationToken ct) =>
        {
            var u = c.Me();
            if (!Pending.TryGetValue(u.Id, out var p) || p.Until < DateTime.UtcNow || !Totp.Check(u.Id, p.Secret, r.Code ?? "", DateTimeOffset.UtcNow)) throw new ArgumentException("bad_code");
            Pending.TryRemove(u.Id, out _);
            var codes = Totp.NewRecovery();
            await m.Change(u, x => x with { Totp = prot.Protect(p.Secret), Recovery = [.. codes.Select(Totp.Hash)] }, ct);
            await log.Add(c, "user.two-step-on", u.UserName);
            return Results.Json(new { codes });
        });
        me.MapPost("/two-step/off", async (HttpContext c, MetaStore m, Activity log, CodeRequest r, CancellationToken ct) =>
        {
            var u = c.Me();
            Confirm(m, u, r.Password);
            await m.Change(u, x => x.Passkeys is not { Length: > 0 } && m.RequiresSecondStep(x) ? throw new ArgumentException("second_step_last") : x with { Totp = "", Recovery = null }, ct);
            await log.Add(c, "user.two-step-off", u.UserName);
            return Results.NoContent();
        });
        me.MapDelete("/links/{provider}", async (HttpContext c, MetaStore m, Activity log, string provider, CancellationToken ct) =>
        {
            var u = c.Me();
            if (u.Password.Length == 0 && !(u.Id == MetaStore.FirstUser && m.FixedPassword)) throw new ArgumentException("last_way_in");
            await m.Change(u, x => x with { Links = [.. x.Links.Where(l => !l.StartsWith(provider + "|", StringComparison.Ordinal))] }, ct);
            await log.Add(c, "user.unlink", u.UserName, m.Sso.FirstOrDefault(p => p.Id == provider)?.Name ?? provider);
            return Results.NoContent();
        });
    }

    /// <summary>Hassas değişiklikte mevcut parola yeniden sorulur; deneme sayısı girişteki gibi sınırlıdır.</summary>
    internal static void Confirm(MetaStore m, User u, string? password)
    {
        var key = "confirm|" + u.Id;
        if (Locked(key)) throw new ArgumentException("too_many");
        if (password is { Length: > 0 and <= 200 } && m.CheckPassword(u, password)) { Failures.TryRemove(key, out _); return; }
        Fail(key);
        throw new ArgumentException("bad_password");
    }

    // ---- kullanıcılar

    private static void Users(WebApplication app)
    {
        var api = app.MapGroup("/api/users").Need(Perm.Users);
        api.MapGet("", async (MetaStore m, CancellationToken ct) =>
        {
            var seen = (await m.List("seen", ct)).ToDictionary(x => x.Key, x => x.Value.GetString());
            return Results.Json(m.Users.OrderBy(u => u.Name, StringComparer.OrdinalIgnoreCase).Select(u => new { u.Id, u.UserName, u.Name, u.Email, u.Roles, u.Active, u.Created, u.MustChange, hasPassword = u.Password.Length > 0, twoStep = u.Totp.Length > 0, passkeys = u.Passkeys?.Length ?? 0, directory = m.Scim.FirstOrDefault(x => u.Scim.StartsWith(x.Id + "|", StringComparison.Ordinal))?.Name, first = u.Id == MetaStore.FirstUser, fixedPassword = u.Id == MetaStore.FirstUser && m.FixedPassword, sso = u.Links.Select(l => m.Sso.FirstOrDefault(p => p.Id == l.Split('|')[0])?.Name).Where(x => x is not null), lastLogin = seen.GetValueOrDefault(u.Id) }));
        });
        api.MapPost("", async (HttpContext c, MetaStore m, Activity log, UserRequest r, CancellationToken ct) =>
        {
            var name = UserName(r.UserName);
            if (m.Users.Any(u => u.UserName.Equals(name, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("user_exists");
            var roles = RoleIds(c, m, r.Roles);
            // Parola yazılmazsa hesap yalnızca SSO ile açılır
            var hash = string.IsNullOrEmpty(r.Password) ? "" : MetaStore.HashPassword(Password(m, r.Password));
            var u = new User(Guid.NewGuid().ToString("N")[..12], name, Text(r.Name, 80) is { Length: > 0 } n ? n : name, Email(m, r.Email, ""), roles, hash, r.Active ?? true, Schema.NewSecret()[..16], DateTime.UtcNow, [], MustChange: hash.Length > 0);
            await m.Save("user", u.Id, u, ct);
            await log.Add(c, "user.create", u.UserName, RoleNames(m, roles));
            return Results.Json(new { u.Id }, statusCode: 201);
        });
        api.MapPut("/{id}", async (HttpContext c, MetaStore m, Activity log, string id, UserRequest r, CancellationToken ct) =>
        {
            await m.Refresh(ct); // eski kopya geri yazılırsa başka sunucuda ya da dizinde kapatılan hesap yeniden açılır
            var u = Target(c, m, id);
            var next = u with { Name = r.Name is null ? u.Name : Required(Text(r.Name, 80), "name_required"), Email = r.Email is null ? u.Email : Email(m, r.Email, id), UserName = r.UserName is null ? u.UserName : UserName(r.UserName), Roles = r.Roles is null ? u.Roles : RoleIds(c, m, r.Roles), Active = r.Active ?? u.Active };
            if (m.Users.Any(x => x.Id != id && x.UserName.Equals(next.UserName, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("user_exists");
            if (id == MetaStore.FirstUser && (!next.Active || !next.Roles.Contains("admin"))) throw new ArgumentException("first_user");
            if (id == c.Actor().Id && (!next.Active || !Permissions(m, next.Roles).Contains(Perm.Users))) throw new ArgumentException("not_yourself");
            if (!next.Active && u.Active) next = next with { Stamp = Schema.NewSecret()[..16] };
            await m.Save("user", id, next, ct);
            await log.Add(c, next.Active == u.Active ? "user.update" : next.Active ? "user.enable" : "user.disable", next.UserName, next.Roles.SequenceEqual(u.Roles) ? "" : RoleNames(m, u.Roles) + " → " + RoleNames(m, next.Roles));
            return Results.NoContent();
        });
        api.MapPost("/{id}/password", async (HttpContext c, MetaStore m, Activity log, string id, PasswordRequest r, CancellationToken ct) =>
        {
            await m.Refresh(ct);
            var u = Target(c, m, id);
            if (id == MetaStore.FirstUser && m.FixedPassword) throw new ArgumentException("password_fixed");
            await m.Save("user", id, u with { Password = MetaStore.HashPassword(Password(m, r.Password)), Stamp = Schema.NewSecret()[..16], MustChange = id != c.Actor().Id }, ct);
            await log.Add(c, "user.password", u.UserName);
            return Results.NoContent();
        }).WithMetadata(new PersonOnly());
        api.MapGet("/{id}/sessions", (HttpContext c, MetaStore m, string id) => Results.Json(Shown(m, Target(c, m, id), c.Me().Id == id ? MetaStore.SessionId(c.Request.Cookies[Guard.Cookie]) : "")));
        api.MapDelete("/{id}/sessions/{session}", (HttpContext c, MetaStore m, Activity log, string id, string session, CancellationToken ct) => Close(c, m, log, Target(c, m, id), session, ct));
        api.MapDelete("/{id}/two-step", async (HttpContext c, MetaStore m, Activity log, string id, CancellationToken ct) =>
        {
            await m.Refresh(ct);
            var u = Target(c, m, id);
            await m.Save("user", id, u with { Totp = "", Recovery = null }, ct);
            await log.Add(c, "user.two-step-off", u.UserName);
            return Results.NoContent();
        }).WithMetadata(new PersonOnly());
        api.MapDelete("/{id}/passkeys", async (HttpContext c, MetaStore m, Activity log, string id, CancellationToken ct) =>
        {
            await m.Refresh(ct);
            var u = Target(c, m, id);
            await m.Save("user", id, u with { Passkeys = null }, ct);
            await log.Add(c, "user.passkey-remove", u.UserName);
            return Results.NoContent();
        }).WithMetadata(new PersonOnly());
        api.MapDelete("/{id}", async (HttpContext c, MetaStore m, Activity log, string id, CancellationToken ct) =>
        {
            var u = Target(c, m, id);
            if (id == MetaStore.FirstUser) throw new ArgumentException("first_user");
            if (id == c.Actor().Id) throw new ArgumentException("not_yourself");
            await m.Delete("user", id, ct);
            await log.Add(c, "user.delete", u.UserName);
            return Results.NoContent();
        });
    }

    private static HashSet<string> Permissions(MetaStore m, IEnumerable<string> roles) => [.. m.Roles.Where(r => roles.Contains(r.Id)).SelectMany(r => r.Permissions)];

    private static string RoleNames(MetaStore m, IEnumerable<string> ids) => string.Join(", ", ids.Select(i => m.Roles.FirstOrDefault(r => r.Id == i)?.Name ?? i));

    /// <summary>Kimse kendinden yetkili birini değiştiremez.</summary>
    private static User Target(HttpContext c, MetaStore m, string id)
    {
        var u = m.Users.FirstOrDefault(x => x.Id == id) ?? throw new KeyNotFoundException();
        Grantable(c, m.ActorOf(u).Grants);
        return u;
    }

    /// <summary>Kimse kendinde olmayan yetkiyi veremez, kendi gördüğünden geniş bir yeri de açamaz.</summary>
    internal static void Grantable(HttpContext c, IEnumerable<Grant> grants)
    {
        foreach (var g in grants) if (!MayGrant(c, g)) throw new ArgumentException("more_than_you");
    }
    internal static bool MayGrant(HttpContext c, Grant g) => g.Permissions.All(p => c.Actor().Can(p) && c.Actor().Scope(p).Covers(new(g.Limits)));
    internal static Grant Of(Role r) => new(r.Permissions.ToHashSet(), r.Limits);

    internal static string[] RoleIds(HttpContext c, MetaStore m, string[]? roles)
    {
        var ids = (roles ?? []).Distinct().ToArray();
        if (ids.Length == 0) throw new ArgumentException("role_required");
        if (ids.Any(i => m.Roles.All(r => r.Id != i))) throw new ArgumentException("role_unknown");
        Grantable(c, MetaStore.Grants(m.Roles.Where(r => ids.Contains(r.Id))));
        return ids;
    }

    // ---- roller

    private static void Roles(WebApplication app)
    {
        var api = app.MapGroup("/api/roles").Need(Perm.Users);
        api.MapGet("", (MetaStore m) => Results.Json(new { permissions = Perm.All, whole = Perm.Whole, roles = m.Roles.Select(r => new { r.Id, r.Name, r.Description, r.Permissions, limits = r.Limits?.Select(l => new { project = l.Project == "*" ? "*" : Project.Shown(l.Project), l.Services }), builtIn = Role.Defaults.Any(d => d.Id == r.Id), fixedRole = r.Id == "admin", users = m.Users.Count(u => u.Roles.Contains(r.Id)) }) }));
        api.MapPost("", (HttpContext c, MetaStore m, Activity log, RoleRequest r, CancellationToken ct) => SaveRole(c, m, log, Guid.NewGuid().ToString("N")[..12], r, "role.create", ct));
        api.MapPut("/{id}", (HttpContext c, MetaStore m, Activity log, string id, RoleRequest r, CancellationToken ct) =>
        {
            if (id == "admin") throw new ArgumentException("role_fixed");
            var old = m.Roles.FirstOrDefault(x => x.Id == id) ?? throw new KeyNotFoundException();
            Grantable(c, [Of(old)]);
            if (c.Actor().User is { } me && me.Roles.Contains(id) && !Permissions(m, me.Roles.Where(x => x != id)).Union(r.Permissions ?? []).Contains(Perm.Users)) throw new ArgumentException("not_yourself");
            return SaveRole(c, m, log, id, r, "role.update", ct);
        });
        api.MapDelete("/{id}", async (HttpContext c, MetaStore m, Activity log, string id, CancellationToken ct) =>
        {
            var role = m.Roles.FirstOrDefault(x => x.Id == id) ?? throw new KeyNotFoundException();
            if (Role.Defaults.Any(d => d.Id == id)) throw new ArgumentException("role_fixed");
            Grantable(c, [Of(role)]);
            if (m.RoleUsed(id)) throw new ArgumentException("role_used");
            await m.Delete("role", id, ct);
            await log.Add(c, "role.delete", role.Name);
            return Results.NoContent();
        });
    }

    private static async Task<IResult> SaveRole(HttpContext c, MetaStore m, Activity log, string id, RoleRequest r, string action, CancellationToken ct)
    {
        var role = BuildRole(c, m, id, r);
        await m.Save("role", id, role, ct);
        await log.Add(c, action, role.Name, string.Join(", ", role.Permissions) + (role.Limits is null ? "" : " @ " + string.Join("; ", role.Limits.Select(l => (l.Project == "*" ? "*" : Project.Shown(l.Project)) + (l.Services.Length > 0 ? "/" + string.Join(",", l.Services) : "")))));
        return Results.Json(new { id }, statusCode: action == "role.create" ? 201 : 200);
    }

    internal static Role BuildRole(HttpContext c, MetaStore m, string id, RoleRequest r)
    {
        var name = Required(Text(r.Name, 60), "name_required");
        var perms = Perm.All.Where(p => r.Permissions?.Contains(p) == true).ToArray();
        if (perms.Length == 0) throw new ArgumentException("permission_required");
        // Boş liste "hiçbir yer" değil, seçilmemiş demektir; yanlışlıkla her yeri açmasın diye reddedilir
        if (r.Limits is { Length: 0 }) throw new ArgumentException("limit_required");
        var limits = r.Limits?.Take(200).Select(l => new Limit(l.Project == "*" ? "*" : m.Projects.FirstOrDefault(p => p.Id == Project.Stored(l.Project ?? ""))?.Id ?? throw new ArgumentException("project_unknown"), [.. (l.Services ?? []).Select(v => Text(v, 200)).Where(v => v.Length > 0).Distinct().Take(200)])).ToArray();
        if (limits is not null && perms.Any(Perm.Whole.Contains)) throw new ArgumentException("limit_whole");
        var role = new Role(id, name, Text(r.Description, 200), perms, limits);
        Grantable(c, [Of(role)]);
        if (m.Roles.Any(x => x.Id != id && x.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("role_exists");
        return role;
    }

    // ---- tek oturum açma. Rol dağıttığı için kullanıcı yönetme yetkisi ister.

    private static void Providers(WebApplication app)
    {
        var api = app.MapGroup("/api/sso").Need(Perm.Users);
        api.MapGet("", (HttpContext c, MetaStore m, Sso sso) => Results.Json(new { callback = sso.PublicUrl(c) + Sso.CallbackPath, samlEntity = sso.PublicUrl(c) + Saml.MetadataPath, samlAcs = sso.PublicUrl(c) + Saml.AcsPath, samlCertificate = sso.PublicUrl(c) + Saml.CertificatePath, providers = m.Sso.Select(p => new { p.Id, p.Kind, p.Name, p.Enabled, p.Authority, p.ClientId, hasSecret = p.Secret.Length > 0, p.Scopes, p.GroupsClaim, p.AutoCreate, p.DefaultRole, p.Domains, p.Map, p.BaseDn, p.UserFilter, hasMetadata = p.Metadata.Length > 0, users = m.Users.Count(u => u.Links.Any(l => l.StartsWith(p.Id + "|", StringComparison.Ordinal))) }) }));
        api.MapPost("", async (HttpContext c, MetaStore m, Protector prot, Activity log, SsoRequest r, CancellationToken ct) => { var p = Build(c, m, prot, null, r); await m.Save("sso", p.Id, p, ct); await log.Add(c, "sso.create", p.Name, p.Kind); return Results.Json(new { p.Id }, statusCode: 201); });
        api.MapPut("/{id}", async (HttpContext c, MetaStore m, Protector prot, Activity log, string id, SsoRequest r, CancellationToken ct) =>
        {
            var old = m.Sso.FirstOrDefault(x => x.Id == id) ?? throw new KeyNotFoundException();
            var p = Build(c, m, prot, old, r);
            // Kimliği söyleyen yer değişirse bağlı hesapların hepsine oradan girilebilir; aralarında daha yetkilisi varsa değiştirilemez
            if ((p.Authority, p.ClientId, p.Metadata, p.BaseDn, p.UserFilter) != (old.Authority, old.ClientId, old.Metadata, old.BaseDn, old.UserFilter))
                foreach (var u in m.Users.Where(u => u.Links.Any(l => l.StartsWith(id + "|", StringComparison.Ordinal)) || m.Scim.Any(x => x.Sso == id && u.Scim.StartsWith(x.Id + "|", StringComparison.Ordinal)))) Grantable(c, m.ActorOf(u).Grants);
            if (!p.Enabled) KeepOneWayIn(m, id);
            await m.Save("sso", id, p, ct);
            await log.Add(c, "sso.update", p.Name, p.Enabled ? "" : "disabled");
            return Results.NoContent();
        });
        api.MapDelete("/{id}", async (HttpContext c, MetaStore m, Activity log, string id, CancellationToken ct) =>
        {
            var p = m.Sso.FirstOrDefault(x => x.Id == id) ?? throw new KeyNotFoundException();
            KeepOneWayIn(m, id);
            await m.Delete("sso", id, ct);
            await log.Add(c, "sso.delete", p.Name);
            return Results.NoContent();
        });
        api.MapPost("/test", async (HttpContext c, MetaStore m, Protector prot, Sso sso, Saml saml, [FromQuery] string? id, SsoRequest r, CancellationToken ct) => { var p = Build(c, m, prot, m.Sso.FirstOrDefault(x => x.Id == id), r); return Results.Json(new { error = p.Kind == "saml" ? await saml.Test(p, ct) : await sso.Test(p, ct) }); });
    }

    private static void KeepOneWayIn(MetaStore m, string id) { if (!m.General.PasswordLogin && !m.Sso.Any(x => x.Id != id && x.Enabled)) throw new ArgumentException("sso_last"); }

    private static SsoProvider Build(HttpContext c, MetaStore m, Protector prot, SsoProvider? old, SsoRequest r)
    {
        var kind = old?.Kind ?? r.Kind;
        if (kind is not ("oidc" or "saml" or "ldap")) throw new ArgumentException("kind must be oidc, saml or ldap");
        bool ldap = kind == "ldap", saml = kind == "saml";
        // SAML'de adres ya da dosyanın kendisi verilir; yeni dosya gönderilmezse eskisi kalır, adres yazılırsa dosya bırakılır
        var metadata = !saml || !string.IsNullOrWhiteSpace(r.Authority) ? "" : r.Metadata is { Length: > 0 } x ? x.Length <= 500_000 ? x : throw new ArgumentException("metadata_invalid") : old?.Metadata ?? "";
        if (saml && metadata.Length == 0 && string.IsNullOrWhiteSpace(r.Authority)) throw new ArgumentException("metadata_required");
        var url = metadata.Length > 0 ? "" : ldap ? Outbound.Url(r.Authority, "ldap", "ldaps", "ldap") : Outbound.Url(r.Authority, "authority");
        // Keşif adresinin tamamı yapıştırılırsa sonu atılır
        if (url.EndsWith("/.well-known/openid-configuration", StringComparison.Ordinal)) url = url[..^"/.well-known/openid-configuration".Length];
        if (ldap && r.Enabled && m.Sso.Any(x => x.Id != old?.Id && x is { Kind: "ldap", Enabled: true })) throw new ArgumentException("ldap_one");
        var client = Text(r.ClientId, 500);
        if (!ldap && !saml && client.Length == 0) throw new ArgumentException("client_required");
        if (ldap && string.IsNullOrWhiteSpace(r.BaseDn)) throw new ArgumentException("base_required");
        if (ldap && r.UserFilter is { Length: > 0 } f && (!f.Contains("{0}") || !f.StartsWith('('))) throw new ArgumentException("filter_invalid");
        // Adres değişirse eski sır yeni adrese gönderilmez; yeniden girilmesi istenir
        var secret = r.Secret is { Length: > 0 } ns ? prot.Protect(ns.Trim()) : old is null ? "" : old.Authority == url || old.Secret.Length == 0 ? old.Secret : throw new ArgumentException("secret_again");
        var map = (r.Map ?? []).Select(x => new GroupRole(Text(x.Group, 300), x.Role)).Where(x => x.Group.Length > 0).Take(100).ToArray();
        var def = r.DefaultRole ?? "";
        foreach (var id in map.Select(x => x.Role).Append(def).Where(x => x.Length > 0).Distinct()) RoleIds(c, m, [id]);
        var domains = (r.Domains ?? []).Select(d => d.Trim().TrimStart('@').ToLowerInvariant()).Where(d => d.Length > 0).Distinct().ToArray();
        // Herkesin hesap açabildiği sağlayıcıda alan adı sınırı olmadan kendiliğinden hesap açılmaz
        if (!ldap && r is { AutoCreate: true, Enabled: true } && domains.Length == 0 && (url == "https://accounts.google.com" || url.Contains("/common/") || url.Contains("/organizations/") || url.Contains("/consumers/"))) throw new ArgumentException("domain_required");
        return new(old?.Id ?? Guid.NewGuid().ToString("N")[..12], kind, Required(Text(r.Name, 60), "name_required"), r.Enabled, url, client, secret, Text(r.Scopes, 300), Text(r.GroupsClaim, 100), r.AutoCreate, def, domains, map, Text(r.BaseDn, 500), Text(r.UserFilter, 500), metadata);
    }

    // ---- alan denetimleri

    internal static string Text(string? v, int max) { v = v?.Trim() ?? ""; return v.Length <= max && !v.Any(char.IsControl) ? v : throw new ArgumentException("text_invalid"); }
    internal static string Required(string v, string error) => v.Length > 0 ? v : throw new ArgumentException(error);
    internal static string UserName(string? v) { v = Text(v, 100); return v.Length >= 2 && v.All(ch => char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_' or '@' or '+') ? v : throw new ArgumentException("user_name_invalid"); }
    private static string Password(MetaStore m, string? v) => v is { Length: >= SecurityPolicy.ShortestPassword and <= 200 } && v.Length >= m.Security.MinPassword ? v : throw new ArgumentException("password_short");
    internal static string Email(MetaStore m, string? v, string self)
    {
        v = Text(v, 200);
        if (v.Length == 0) return v;
        if (!MailAddress.TryCreate(v, out var a) || a.Address != v) throw new ArgumentException("email_invalid");
        return m.Users.Any(u => u.Id != self && u.Email.Equals(v, StringComparison.OrdinalIgnoreCase)) ? throw new ArgumentException("email_exists") : v;
    }
}
