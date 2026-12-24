using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LogServer.Storage;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace LogServer.Access;

/// <summary>Kayıtlı geçiş anahtarı. Yalnızca açık anahtar durur; sır kullanıcının cihazındadır.</summary>
/// <param name="Rp">Kaydedildiği alan adı; sunucunun adresi değişirse bu anahtar tarayıcıda çıkmaz.</param>
public sealed record Passkey(string Id, string Key, string Name, DateTime Created, DateTime? Used, uint Count, string[] Transports, bool Eligible, bool BackedUp, string Rp);

/// <summary>Geçiş anahtarı (WebAuthn) kaydı ve girişi. İmza, kaynak ve sayaç denetimini .NET'in kendi işleyicisi yapar; buradaki kod onu kullanıcı kayıtlarımıza bağlar.</summary>
public sealed class Passkeys(MetaStore meta)
{
    public const string StateCookie = "passkey";
    public const int Most = 20;
    private static readonly TimeSpan Wait = TimeSpan.FromMinutes(5);
    private sealed record State(string Kind, string Value, string User, DateTime Until);
    private readonly MetaStore _meta = meta;
    /// <summary>Bir kez kullanılan soru ikinci kez kabul edilmez.</summary>
    private readonly ConcurrentDictionary<string, DateTime> _used = new();

    /// <summary>Anahtarın bağlanacağı alan adı ve isteğin gelmesi gereken adres: ayarlardaki sunucu adresi, yoksa isteğinki.</summary>
    internal (string Domain, string Origin) Site(HttpContext c)
    {
        var u = new Uri(_meta.General.PublicUrl is { Length: > 0 } p ? p : $"{c.Request.Scheme}://{c.Request.Host}");
        if (u.HostNameType != UriHostNameType.Dns) throw new ArgumentException("passkey_domain");
        if (u.Scheme != "https" && u.Host != "localhost" && !u.Host.EndsWith(".localhost", StringComparison.Ordinal)) throw new ArgumentException("passkey_https");
        return (u.IdnHost, u.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped));
    }

    private PasskeyHandler<User> Handler((string Domain, string Origin) site) => new(
        new UserManager<User>(new Store(_meta), Options.Create(new IdentityOptions()), null!, null!, null!, null!, null!, null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<UserManager<User>>.Instance),
        Options.Create(new IdentityPasskeyOptions
        {
            ServerDomain = site.Domain, UserVerificationRequirement = "required", ResidentKeyRequirement = "required", AttestationConveyancePreference = "none", AuthenticatorTimeout = Wait,
            ValidateOrigin = x => ValueTask.FromResult(!x.CrossOrigin && string.IsNullOrEmpty(x.TopOrigin) && x.Origin == site.Origin),
        }));

    private void Keep(HttpContext c, string kind, string value, string user, string origin) =>
        c.Response.Cookies.Append(StateCookie, _meta.Seal("passkey:" + JsonSerializer.Serialize(new State(kind, value, user, DateTime.UtcNow + Wait))), new() { HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = origin.StartsWith("https:", StringComparison.Ordinal), Path = "/api", MaxAge = Wait });

    private string Take(HttpContext c, string kind, string user)
    {
        var raw = _meta.Unseal(c.Request.Cookies[StateCookie]);
        c.Response.Cookies.Delete(StateCookie, new() { Path = "/api" });
        if (raw is null || !raw.StartsWith("passkey:", StringComparison.Ordinal) || JsonSerializer.Deserialize<State>(raw[8..]) is not { } s || s.Kind != kind || s.User != user || s.Until < DateTime.UtcNow) throw new ArgumentException("passkey_expired");
        if (_used.Count > 10_000) foreach (var (k, t) in _used) if (t < DateTime.UtcNow) _used.TryRemove(k, out _);
        return _used.TryAdd(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))), s.Until) ? s.Value : throw new ArgumentException("passkey_expired");
    }

    /// <summary>Kayıt sorusu. Hesapta duran anahtarlar aynı cihazda ikinci kez kaydedilmesin diye bildirilir.</summary>
    public async Task<string> Register(HttpContext c, User u)
    {
        var site = Site(c);
        var o = await Handler(site).MakeCreationOptionsAsync(new() { Id = u.Id, Name = u.UserName, DisplayName = u.Name.Length > 0 ? u.Name : u.UserName }, c);
        Keep(c, "create", o.AttestationState ?? "", u.Id, site.Origin);
        return o.CreationOptionsJson;
    }

    public async Task<Passkey> Registered(HttpContext c, User u, string credential, string name)
    {
        var site = Site(c);
        var r = await Handler(site).PerformAttestationAsync(new() { HttpContext = c, CredentialJson = credential, AttestationState = Take(c, "create", u.Id) });
        if (!r.Succeeded || r.UserEntity.Id != u.Id || !r.Passkey.IsUserVerified) throw new ArgumentException("passkey_failed");
        var p = r.Passkey;
        return new(Base64UrlEncoder.Encode(p.CredentialId), Convert.ToBase64String(p.PublicKey), name, DateTime.UtcNow, null, p.SignCount, p.Transports ?? [], p.IsBackupEligible, p.IsBackedUp, site.Domain);
    }

    /// <summary>Giriş sorusu. Kullanıcı adı sorulmaz ve kayıtlı anahtarlar bildirilmez; kimin hesabı olduğu buradan öğrenilemez.</summary>
    public async Task<string> Ask(HttpContext c)
    {
        var site = Site(c);
        var o = await Handler(site).MakeRequestOptionsAsync(null, c);
        Keep(c, "get", o.AssertionState ?? "", "", site.Origin);
        return o.RequestOptionsJson;
    }

    /// <summary>Doğruysa hesabın yeni hâli (sayacı ilerlemiş), değilse null.</summary>
    public async Task<User?> Answered(HttpContext c, string credential)
    {
        var r = await Handler(Site(c)).PerformAssertionAsync(new() { HttpContext = c, CredentialJson = credential, AssertionState = Take(c, "get", "") });
        if (!r.Succeeded || !r.Passkey.IsUserVerified) return null;
        var id = Base64UrlEncoder.Encode(r.Passkey.CredentialId);
        return r.User with { Passkeys = [.. (r.User.Passkeys ?? []).Select(p => p.Id == id ? p with { Count = r.Passkey.SignCount, BackedUp = r.Passkey.IsBackedUp, Used = DateTime.UtcNow } : p)] };
    }

    /// <summary>Girişte kullanılan anahtarın sayacını hesabın güncel kaydına yazar. Hesap bu arada kapatıldıysa, silindiyse ya da anahtar kaldırıldıysa null döner.</summary>
    internal static User? Counted(User? now, User seen)
    {
        var used = seen.Passkeys?.MaxBy(p => p.Used);
        return used is not null && now is { Active: true, Passkeys: { } keys } && keys.Any(p => p.Id == used.Id) ? now with { Passkeys = [.. keys.Select(p => p.Id == used.Id ? p with { Count = Math.Max(p.Count, used.Count), BackedUp = used.BackedUp, Used = used.Used } : p)] } : null;
    }

    /// <summary>İşleyicinin yalnızca okuduğu kullanıcı deposu; yazma bizim uçlarımızdadır.</summary>
    private sealed class Store(MetaStore meta) : IUserPasskeyStore<User>
    {
        private readonly MetaStore _meta = meta;
        private static UserPasskeyInfo Info(Passkey p) => new(Base64UrlEncoder.DecodeBytes(p.Id), Convert.FromBase64String(p.Key), p.Created, p.Count, p.Transports, true, p.Eligible, p.BackedUp, [], []);
        private static bool Is(Passkey p, byte[] id) => p.Id == Base64UrlEncoder.Encode(id);
        public Task<IList<UserPasskeyInfo>> GetPasskeysAsync(User user, CancellationToken ct) => Task.FromResult<IList<UserPasskeyInfo>>([.. (user.Passkeys ?? []).Select(Info)]);
        public Task<User?> FindByPasskeyIdAsync(byte[] id, CancellationToken ct) => Task.FromResult(_meta.Users.FirstOrDefault(u => u.Passkeys?.Any(p => Is(p, id)) == true));
        public Task<UserPasskeyInfo?> FindPasskeyAsync(User user, byte[] id, CancellationToken ct) => Task.FromResult(user.Passkeys?.FirstOrDefault(p => Is(p, id)) is { } p ? Info(p) : null);
        public Task<User?> FindByIdAsync(string id, CancellationToken ct) => Task.FromResult(_meta.Users.FirstOrDefault(u => u.Id == id));
        public Task<User?> FindByNameAsync(string name, CancellationToken ct) => Task.FromResult(_meta.Users.FirstOrDefault(u => u.UserName.Equals(name, StringComparison.OrdinalIgnoreCase)));
        public Task<string> GetUserIdAsync(User user, CancellationToken ct) => Task.FromResult(user.Id);
        public Task<string?> GetUserNameAsync(User user, CancellationToken ct) => Task.FromResult<string?>(user.UserName);
        public Task<string?> GetNormalizedUserNameAsync(User user, CancellationToken ct) => Task.FromResult<string?>(user.UserName.ToUpperInvariant());
        public Task AddOrUpdatePasskeyAsync(User user, UserPasskeyInfo passkey, CancellationToken ct) => throw new NotSupportedException();
        public Task RemovePasskeyAsync(User user, byte[] id, CancellationToken ct) => throw new NotSupportedException();
        public Task SetUserNameAsync(User user, string? name, CancellationToken ct) => throw new NotSupportedException();
        public Task SetNormalizedUserNameAsync(User user, string? name, CancellationToken ct) => throw new NotSupportedException();
        public Task<IdentityResult> CreateAsync(User user, CancellationToken ct) => throw new NotSupportedException();
        public Task<IdentityResult> UpdateAsync(User user, CancellationToken ct) => throw new NotSupportedException();
        public Task<IdentityResult> DeleteAsync(User user, CancellationToken ct) => throw new NotSupportedException();
        public void Dispose() { }
    }

    // ---- uçlar

    public sealed record StartRequest(string? Password);
    public sealed record AddRequest(string? Name, JsonElement Credential);
    public sealed record NameRequest(string? Name);
    public sealed record AnswerRequest(JsonElement Credential);
    private static readonly RequestSizeLimitAttribute Small = new(64 << 10);

    public static void Map(WebApplication app)
    {
        app.MapPost("/api/auth/passkey/options", async (HttpContext c, Passkeys k, MetaStore m) => !m.Ready ? Results.StatusCode(503) : Results.Text(await k.Ask(c), "application/json")).WithMetadata(Small);
        app.MapPost("/api/auth/passkey", async (HttpContext c, Passkeys k, MetaStore m, Activity log, ILogger<Passkeys> trace, AnswerRequest r, CancellationToken ct) =>
        {
            var ip = Activity.Ip(c);
            if (AccessEndpoints.Locked(ip, AccessEndpoints.MaxFromAddress)) return Results.StatusCode(429);
            if (!m.Ready) return Results.StatusCode(503);
            // Kapalı hesap, tanınmayan anahtar ve yanlış imza aynı cevabı alır
            var u = r.Credential.ValueKind == JsonValueKind.Object ? await k.Answered(c, r.Credential.GetRawText()) : null;
            // Hesabı başka bir sunucu az önce kapatmış olabilir. Veritabanı kapalıyken giriş durmaz, eldeki kayda bakılır.
            if (u is not null) try { await m.Refresh(ct); u = Counted(m.Users.FirstOrDefault(x => x.Id == u.Id), u); } catch (Exception e) when (e is HttpRequestException or ClickHouseException or TaskCanceledException) { trace.LogWarning("Passkey sign-in uses the last known accounts: {Error}", e.Message.Split('\n')[0]); }
            if (u is not { Active: true } || !(m.General.PasswordLogin || u.Id == MetaStore.FirstUser) || !m.HasOwnPassword(u))
            {
                AccessEndpoints.Fail(ip);
                _ = log.Add(u?.Id ?? "", u?.UserName ?? "", ip, "auth.failed", u?.UserName ?? "", "passkey", false);
                await Task.Delay(300, ct);
                return Results.Json(new { error = "passkey_failed" }, statusCode: 401);
            }

            // Sayaç yazılamasa da girilir: veritabanı kapalıyken giriş durmaz
            try { await m.Save("user", u.Id, u, ct); } catch (Exception e) when (e is HttpRequestException or ClickHouseException or TaskCanceledException) { trace.LogWarning("Passkey counter was not saved: {Error}", e.Message.Split('\n')[0]); }
            AccessEndpoints.SignIn(c, m, u, log, "passkey");
            return Results.NoContent();
        }).WithMetadata(Small);

        var me = app.MapGroup("/api/me/passkeys").Need(null).WithMetadata(new PersonOnly());
        me.MapGet("", (HttpContext c, MetaStore m) => Results.Json((c.Me().Passkeys ?? []).Select(p => new { p.Id, p.Name, p.Created, p.Used, p.BackedUp, p.Rp })));
        me.MapPost("/options", async (HttpContext c, Passkeys k, MetaStore m, StartRequest r) =>
        {
            var u = c.Me();
            if (!m.HasOwnPassword(u)) throw new ArgumentException("password_none");
            AccessEndpoints.Confirm(m, u, r.Password);
            if (u.Passkeys?.Length >= Most) throw new ArgumentException("too_many_passkeys");
            return Results.Text(await k.Register(c, u), "application/json");
        });
        me.MapPost("", async (HttpContext c, Passkeys k, MetaStore m, Activity log, AddRequest r, CancellationToken ct) =>
        {
            var name = AccessEndpoints.Required(AccessEndpoints.Text(r.Name, 60), "name_required");
            var p = await k.Registered(c, c.Me(), r.Credential.ValueKind == JsonValueKind.Object ? r.Credential.GetRawText() : "{}", name);
            var u = await m.Change(c.Me(), u => u.Passkeys?.Length >= Most ? throw new ArgumentException("too_many_passkeys") : u with { Passkeys = [.. u.Passkeys ?? [], p] }, ct);
            await log.Add(c, "user.passkey-add", u.UserName, name);
            return Results.Json(new { p.Id }, statusCode: 201);
        }).WithMetadata(Small);
        me.MapPut("/{id}", async (HttpContext c, MetaStore m, Activity log, string id, NameRequest r, CancellationToken ct) =>
        {
            var name = AccessEndpoints.Required(AccessEndpoints.Text(r.Name, 60), "name_required");
            await m.Change(c.Me(), u => u.Passkeys?.Any(p => p.Id == id) == true ? u with { Passkeys = [.. u.Passkeys.Select(p => p.Id == id ? p with { Name = name } : p)] } : throw new KeyNotFoundException(), ct);
            return Results.NoContent();
        });
        me.MapPost("/{id}/remove", async (HttpContext c, MetaStore m, Activity log, string id, StartRequest r, CancellationToken ct) =>
        {
            var u = c.Me();
            var old = u.Passkeys?.FirstOrDefault(p => p.Id == id) ?? throw new KeyNotFoundException();
            AccessEndpoints.Confirm(m, u, r.Password);
            await m.Change(u, x => x is { Passkeys.Length: 1, Totp: "" } && m.RequiresSecondStep(x) ? throw new ArgumentException("second_step_last") : x with { Passkeys = [.. (x.Passkeys ?? []).Where(p => p.Id != id)] }, ct);
            await log.Add(c, "user.passkey-remove", u.UserName, old.Name);
            return Results.NoContent();
        });
    }
}
