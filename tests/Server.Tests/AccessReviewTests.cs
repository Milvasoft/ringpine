using System.Net;
using System.Text;
using System.Text.Json;
using LogServer;
using LogServer.Access;
using LogServer.Alerts;
using LogServer.Monitors;
using LogServer.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Server.Tests;

/// <summary>Güvenlik gözden geçirmesinde bulunan hatalar. Uçlar gerçek hâlleriyle, meta tablosunu taklit eden küçük bir veritabanına karşı çağrılır.</summary>
public sealed partial class AccessReviewTests : IDisposable
{
    private readonly FakeDb _db = new();
    private readonly List<string> _dirs = [];
    private readonly List<WebApplication> _apps = [];
    public void Dispose()
    {
        foreach (var a in _apps) ((IDisposable)a).Dispose();
        _db.Dispose();
        foreach (var d in _dirs) Directory.Delete(d, true);
    }

    /// <summary>Meta tablosu: son yazılan geçerlidir, silinen görünmez.</summary>
    private sealed class FakeDb : IDisposable
    {
        private readonly HttpListener _l = new();
        private readonly Dictionary<(string Kind, string Key), string> _rows = [];
        public readonly List<string> Inserts = [];
        public string Url { get; }

        public FakeDb()
        {
            for (var i = 0; ; i++)
            {
                Url = $"http://127.0.0.1:{Random.Shared.Next(20000, 60000)}";
                _l = new(); _l.Prefixes.Add(Url + "/");
                try { _l.Start(); break; } catch (HttpListenerException) when (i < 20) { }
            }

            Set("secret", "signing", "test"); Set("secret", "mask", "test"); Set("setting", "general", JsonSerializer.Serialize(new General()));
            _ = Task.Run(async () =>
            {
                while (_l.IsListening)
                {
                    HttpListenerContext c;
                    try { c = await _l.GetContextAsync(); } catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { return; }
                    using var r = new StreamReader(c.Request.InputStream);
                    var answer = Encoding.UTF8.GetBytes(Answer(await r.ReadToEndAsync(), c.Request.QueryString));
                    c.Response.KeepAlive = false;
                    await c.Response.OutputStream.WriteAsync(answer);
                    c.Response.Close();
                }
            });
        }

        public void Set(string kind, string key, string? value) { lock (_rows) if (value is null) _rows.Remove((kind, key)); else _rows[(kind, key)] = value; }
        public void Set<T>(string kind, string key, T value) where T : class => Set(kind, key, JsonSerializer.Serialize(value));
        public T? Get<T>(string kind, string key) where T : class { lock (_rows) return _rows.TryGetValue((kind, key), out var v) ? JsonSerializer.Deserialize<T>(v) : null; }

        private string Answer(string sql, System.Collections.Specialized.NameValueCollection q)
        {
            lock (_rows)
            {
                if (sql.StartsWith("INSERT", StringComparison.Ordinal))
                {
                    if (!sql.Contains(".meta ")) return "";
                    Inserts.Add(sql);
                    foreach (var x in sql.Split('\n').Skip(1).Select(l => JsonDocument.Parse(l).RootElement)) Set(x.GetProperty("kind").GetString()!, x.GetProperty("key").GetString()!, x.GetProperty("deleted").GetInt32() == 1 ? null : x.GetProperty("value").GetString());
                    return "";
                }

                var rows = !sql.Contains(".meta ") ? [] : _rows.Where(r => (q["param_k"] is not { } k || r.Key.Kind == k) && (q["param_n"] is not { } n || r.Key.Key == n));
                return JsonSerializer.Serialize(new { data = rows.Select(r => new { kind = r.Key.Kind, key = r.Key.Key, value = r.Value }) });
            }
        }

        public void Dispose() => _l.Close();
    }

    private sealed class HasBody : IHttpRequestBodyDetectionFeature { public bool CanHaveBody => true; }

    /// <summary>Aynı veritabanına bakan bir sunucu kopyası. Dinlemeye başlamaz; uçları doğrudan çağrılır.</summary>
    private sealed class Copy(WebApplication app)
    {
        public MetaStore Meta => app.Services.GetRequiredService<MetaStore>();
        public Sso Sso => app.Services.GetRequiredService<Sso>();
        public Protector Keys => app.Services.GetRequiredService<Protector>();
        public Saml Saml => app.Services.GetRequiredService<Saml>();
        public HttpContext Request() { var c = new DefaultHttpContext { RequestServices = app.Services }; c.Request.Scheme = "http"; c.Request.Host = new("localhost", 5000); return c; }
        public async Task<(int Status, string Error, HttpContext Http)> Call(string method, string route, object? body, Actor? actor, string id = "", string cookie = "")
        {
            var c = new DefaultHttpContext { RequestServices = app.Services };
            c.Features.Set<IHttpRequestBodyDetectionFeature>(new HasBody());
            c.Request.Method = method; c.Request.Scheme = "http"; c.Request.Host = new("localhost", 5000);
            c.Request.ContentType = "application/json"; c.Request.Body = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(body, JsonSerializerOptions.Web));
            c.Request.RouteValues["id"] = id; c.Request.Headers.Cookie = cookie;
            c.Connection.RemoteIpAddress = IPAddress.Loopback;
            c.Response.Body = new MemoryStream();
            if (actor is not null) c.Items["actor"] = actor;
            var e = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>().Single(e => e.RoutePattern.RawText!.TrimEnd('/') == route && e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains(method));
            // Bu istisnaları gerçek sunucuda Guard cevaba çevirir
            try { await e.RequestDelegate!(c); } catch (ArgumentException x) { return (400, x.Message, c); } catch (KeyNotFoundException) { return (404, "not_found", c); }
            c.Response.Body.Position = 0;
            var text = await new StreamReader(c.Response.Body).ReadToEndAsync();
            return (c.Response.StatusCode, text.StartsWith('{') && JsonDocument.Parse(text).RootElement.TryGetProperty("error", out var v) ? v.GetString()! : "", c);
        }
    }

    private async Task<Copy> Server()
    {
        var dir = Directory.CreateTempSubdirectory("access-review").FullName; _dirs.Add(dir);
        var s = new Settings { SecretKey = "test", DataDir = dir, ClickHouseUrl = _db.Url };
        var b = WebApplication.CreateBuilder();
        foreach (var t in typeof(Program).Assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false, IsGenericType: false, IsNested: false } && t.GetMethod("<Clone>$") is null && t.GetConstructors().Length > 0)) b.Services.AddSingleton(t, _ => throw new InvalidOperationException(t.Name));
        b.Services.AddSingleton(s).AddSingleton<ClickHouse>().AddSingleton<MetaStore>().AddSingleton<Protector>().AddSingleton<Activity>().AddSingleton<Passkeys>().AddSingleton<Sso>().AddSingleton<SamlKey>().AddSingleton<Saml>().AddSingleton<Watches>();
        var app = b.Build(); _apps.Add(app);
        AccessEndpoints.Map(app); PolicyEndpoints.Map(app); Passkeys.Map(app); Scim.Map(app); ConfigFile.Map(app);
        var x = new Copy(app);
        await x.Meta.Refresh(default);
        return x;
    }

    private static User Person(string id, params string[] roles) => new(id, id, "Test Person", "", roles.Length > 0 ? roles : ["member"], "hash", true, "s", DateTime.UtcNow, []);
    private static Actor Can(params string[] permissions) => new("boss", "Test Boss", permissions.ToHashSet(), null, [new(permissions.ToHashSet(), null)]);
    private static Actor All => Can([.. Perm.All]);
    private static SsoProvider Oidc(string id = "idp") => new(id, "oidc", "Login", true, "https://login.example.com", "client", "", "", "", true, "viewer", [], []);

    // ---- dizindeki hesaba giriş

    private static External Claims(string json) => Sso.FromClaims(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!, "groups");

    [Theory]
    [InlineData("""{"sub":"9","email":"jane@example.com","email_verified":false}""", false)] // doğrulanmamış adres, kullanıcı adı yerine geçiyordu
    [InlineData("""{"sub":"9","email":"jane@example.com","email_verified":true}""", true)]
    [InlineData("""{"sub":"9","preferred_username":"jane@example.com"}""", true)] // Entra doğrulama bilgisi göndermez
    [InlineData("""{"sub":"ext-1","email":"other@example.com","email_verified":false}""", true)] // dizindeki numara kimliğin kendisidir
    public async Task Unverified_email_does_not_open_a_directory_account(string claims, bool opens)
    {
        _db.Set("scim", "dir", new ScimProvider("dir", "Directory", true, "h", "", default, "viewer", [], "idp"));
        _db.Set("user", "u1", Person("u1") with { UserName = "jane@example.com", Scim = "dir|ext-1" });
        Assert.Equal(opens, (await Server()).Meta.ScimUser("idp", Claims(claims)) is not null);
    }

    [Theory]
    [InlineData(Perm.Logs, true)]
    [InlineData(Perm.Users, false)]
    [InlineData(Perm.Settings, false)]
    public async Task A_provider_does_not_open_an_administrator_by_email(string permission, bool opens)
    {
        _db.Set("role", "x", new Role("x", "X", "", [permission]));
        _db.Set("user", "u1", Person("u1", "x") with { Email = "jane@example.com" });
        var s = await Server();
        var u = await s.Sso.Provision(Oidc(), Claims("""{"sub":"9","email":"jane@example.com","email_verified":true}"""), "", default);
        Assert.Equal(opens, u.Id == "u1");
    }

    [Fact]
    public async Task A_directory_account_in_use_is_not_given_to_another_identity()
    {
        _db.Set("scim", "dir", new ScimProvider("dir", "Directory", true, "h", "", default, "viewer", [], "idp"));
        _db.Set("user", "u1", Person("u1") with { UserName = "jane", Scim = "dir|", Links = ["idp|first"] });
        var m = (await Server()).Meta;
        Assert.Null(m.ScimUser("idp", Claims("""{"sub":"second","preferred_username":"jane"}""")));
    }

    // ---- oturum

    [Fact]
    public async Task A_longer_lifetime_does_not_revive_an_ended_session()
    {
        _db.Set("setting", "security", new SecurityPolicy(SessionHours: 1));
        _db.Set("user", "u1", Person("u1"));
        var m = (await Server()).Meta;
        var cookie = m.NewSession(m.Users[0], "", "", "password");
        await m.Refresh(default);
        var id = MetaStore.SessionId(cookie);
        Assert.NotNull((await Server()).Meta.SessionUser(cookie));
        _db.Set("session", id, _db.Get<Session>("session", id)! with { Until = DateTime.UtcNow.AddMinutes(-1) });
        _db.Set("setting", "security", new SecurityPolicy());
        Assert.Null((await Server()).Meta.SessionUser(cookie));
    }

    // ---- başka kopyada kapatılan hesap

    [Theory]
    [InlineData("PUT", "/api/me", false)]
    [InlineData("PUT", "/api/me", true)]
    [InlineData("POST", "/api/me/sign-out-everywhere", false)]
    [InlineData("POST", "/api/me/sign-out-everywhere", true)]
    public async Task A_closed_account_cannot_write_itself_back(string method, string route, bool deleted)
    {
        var u = Person("u1");
        _db.Set("user", "u1", u);
        var a = await Server();
        _db.Set("user", "u1", deleted ? null : JsonSerializer.Serialize(u with { Active = false, Stamp = "new" }));
        var r = await a.Call(method, route, new { name = "Back" }, a.Meta.ActorOf(a.Meta.Users[0]));
        Assert.Equal(404, r.Status);
        Assert.NotEqual(true, _db.Get<User>("user", "u1")?.Active);
        Assert.Empty(r.Http.Response.Headers.SetCookie.ToString());
    }

    [Fact]
    public async Task Own_changes_keep_what_another_copy_wrote()
    {
        _db.Set("user", "u1", Person("u1", "admin"));
        var a = await Server();
        _db.Set("user", "u1", Person("u1", "viewer"));
        Assert.Equal(204, (await a.Call("PUT", "/api/me", new { name = "New Name" }, a.Meta.ActorOf(a.Meta.Users[0]))).Status);
        var now = _db.Get<User>("user", "u1")!;
        Assert.Equal(("New Name", "viewer"), (now.Name, now.Roles.Single()));
    }

    [Fact]
    public async Task Editing_a_user_does_not_reopen_the_account()
    {
        _db.Set("user", "u1", Person("u1"));
        var a = await Server();
        _db.Set("user", "u1", Person("u1") with { Active = false });
        Assert.Equal(204, (await a.Call("PUT", "/api/users/{id}", new { name = "Renamed" }, All, "u1")).Status);
        Assert.False(_db.Get<User>("user", "u1")!.Active);
    }

    [Fact]
    public async Task A_recovery_code_works_on_one_copy_only()
    {
        var code = Totp.NewRecovery()[0];
        _db.Set("user", "u1", Person("u1") with { Password = MetaStore.HashPassword("right-password"), Recovery = [Totp.Hash(code)] });
        var (a, b) = (await Server(), await Server());
        _db.Set("user", "u1", _db.Get<User>("user", "u1")! with { Totp = a.Keys.Protect(Totp.NewSecret()) });
        await a.Meta.Refresh(default); await b.Meta.Refresh(default);
        var body = new { userName = "u1", password = "right-password", code };
        Assert.Equal(204, (await a.Call("POST", "/api/auth/login", body, null)).Status);
        Assert.Equal((401, "bad_code"), (await b.Call("POST", "/api/auth/login", body, null)) is var r ? (r.Status, r.Error) : default);
    }

    [Theory]
    [InlineData("")]
    [InlineData("disabled")]
    [InlineData("deleted")]
    [InlineData("removed")]
    public async Task Passkey_sign_in_looks_at_the_current_account(string what)
    {
        var a = await Server();
        var (u, d, k) = (Person("u1"), new AdminTests.Device(), new Passkeys(a.Meta));
        var c = (await a.Call("GET", "/api/me/passkeys", null, a.Meta.ActorOf(u))).Http;
        c.Response.Headers.Clear();
        var o = await k.Register(c, u);
        var next = new DefaultHttpContext(); next.Request.Scheme = "http"; next.Request.Host = new("localhost", 5000); next.Request.Headers.Cookie = c.Response.Headers.SetCookie.ToString().Split(';')[0];
        u = u with { Passkeys = [await k.Registered(next, u, d.Create(o), "Laptop")] };
        _db.Set("user", "u1", u); await a.Meta.Refresh(default);

        var asked = await a.Call("POST", "/api/auth/passkey/options", null, null);
        asked.Http.Response.Body.Position = 0;
        var question = await new StreamReader(asked.Http.Response.Body).ReadToEndAsync();
        var left = what switch { "disabled" => u with { Active = false, Stamp = "new" }, "deleted" => null, "removed" => u with { Passkeys = [] }, _ => u with { Name = "Changed Elsewhere" } };
        _db.Set("user", "u1", left is null ? null : JsonSerializer.Serialize(left));
        var r = await a.Call("POST", "/api/auth/passkey", new { credential = JsonDocument.Parse(d.Get(question, "u1")).RootElement }, null, cookie: asked.Http.Response.Headers.SetCookie.ToString().Split(';')[0]);
        var now = _db.Get<User>("user", "u1");
        if (what == "") { Assert.Equal(204, r.Status); Assert.Equal("Changed Elsewhere", now!.Name); Assert.NotNull(now.Passkeys![0].Used); return; }
        Assert.Equal((401, "passkey_failed"), (r.Status, r.Error));
        Assert.Equal(JsonSerializer.Serialize(left), JsonSerializer.Serialize(now));
    }

    // ---- kendinden yetkiliye dokunmak

    [Theory]
    [InlineData("PUT", true)]
    [InlineData("PUT", false)]
    [InlineData("DELETE", true)]
    [InlineData("DELETE", false)]
    public async Task A_directory_that_gives_higher_roles_needs_those_permissions(string method, bool lesser)
    {
        _db.Set("scim", "dir", new ScimProvider("dir", "Directory", true, "h", "", default, "admin", []));
        _db.Set("user", "u1", Person("u1", "admin") with { Scim = "dir|1" });
        var a = await Server();
        var r = await a.Call(method, "/api/scim/{id}", new { name = "Directory", enabled = true, defaultRole = "viewer" }, lesser ? Can(Perm.Users, Perm.Logs) : All, "dir");
        if (!lesser) { Assert.Equal(204, r.Status); return; }
        Assert.Equal("more_than_you", r.Error);
        Assert.Equal(("admin", "dir|1"), (_db.Get<User>("user", "u1")!.Roles.Single(), _db.Get<User>("user", "u1")!.Scim));
    }

    [Theory]
    [InlineData("https://evil.example.com", "link", true)]
    [InlineData("https://evil.example.com", "scim", true)]
    [InlineData("https://evil.example.com", "", false)] // bağlı kimse yok
    [InlineData("https://login.example.com", "link", false)] // kimliği söyleyen yer aynı
    public async Task A_provider_of_stronger_users_cannot_be_pointed_elsewhere(string authority, string tie, bool refused)
    {
        _db.Set("sso", "idp", Oidc());
        _db.Set("scim", "dir", new ScimProvider("dir", "Directory", true, "h", "", default, "admin", [], "idp"));
        _db.Set("user", "u1", Person("u1", "admin") with { Links = tie == "link" ? ["idp|42"] : [], Scim = tie == "scim" ? "dir|1" : "" });
        var body = new { kind = "oidc", name = "Renamed", enabled = true, authority, clientId = "client", autoCreate = true, defaultRole = "viewer" };
        var a = await Server();
        var r = await a.Call("PUT", "/api/sso/{id}", body, Can(Perm.Users, Perm.Logs), "idp");
        Assert.Equal(refused ? "more_than_you" : "", r.Error);
        Assert.Equal(refused ? "Login" : "Renamed", _db.Get<SsoProvider>("sso", "idp")!.Name);
        Assert.Equal(204, (await a.Call("PUT", "/api/sso/{id}", body, All, "idp")).Status);
    }

    [Fact]
    public async Task Security_rules_need_the_permission_they_stand_for()
    {
        _db.Set("setting", "security", new SecurityPolicy("everyone"));
        var a = await Server();
        Task<(int Status, string Error, HttpContext Http)> Put(Actor by, string step = "everyone", int hours = 336, string? to = null) => a.Call("PUT", "/api/settings/security", new { secondStep = step, minPassword = 10, sessionHours = hours, forward = to is not null, forwardUrl = to }, by);
        Assert.Equal((403, "forbidden"), await Put(Can(Perm.Settings), step: "") is var x ? (x.Status, x.Error) : default);
        Assert.Equal(403, (await Put(Can(Perm.Settings, Perm.Activity), hours: 24)).Status);
        // İşlem kaydını okuyamayan onu kendi adresine de gönderemez
        Assert.Equal(403, (await Put(Can(Perm.Settings, Perm.Users), to: "https://evil.example.com/x")).Status);
        Assert.Equal(204, (await Put(Can(Perm.Settings, Perm.Activity), to: "https://siem.example.com/x")).Status);
        Assert.Equal(403, (await Put(Can(Perm.Settings), to: "https://evil.example.com/x")).Status);
        Assert.Equal(204, (await Put(Can(Perm.Settings))).Status); // kapatmak kaydı kimseye göstermez
        Assert.Equal(204, (await Put(Can(Perm.Settings, Perm.Users), step: "")).Status);
    }

    // ---- ayar dosyası

    [Fact]
    public async Task Import_does_not_remove_a_role_above_the_asker()
    {
        _db.Set("role", "strong", new Role("strong", "Strong", "", [Perm.Settings]));
        _db.Set("role", "weak", new Role("weak", "Weak", "", [Perm.Logs]));
        var a = await Server();
        var r = await a.Call("POST", "/api/settings/file", new { file = new { version = 1, roles = Array.Empty<object>() }, remove = true, apply = true }, Can(Perm.Users, Perm.Logs));
        Assert.Equal((422, "file_errors"), (r.Status, r.Error));
        Assert.NotNull(_db.Get<Role>("role", "strong"));
        Assert.Equal(200, (await a.Call("POST", "/api/settings/file", new { file = new { version = 1, roles = Array.Empty<object>() }, remove = true, apply = true }, All)).Status);
        Assert.Null(_db.Get<Role>("role", "strong"));
    }

    [Fact]
    public async Task Import_is_written_in_one_piece()
    {
        _db.Set("role", "old", new Role("old", "Old", "", [Perm.Logs]));
        var a = await Server(); _db.Inserts.Clear();
        var roles = new[] { "one", "two" }.Select(id => new { id, name = id, permissions = new[] { Perm.Logs } });
        Assert.Equal(200, (await a.Call("POST", "/api/settings/file", new { file = new { version = 1, roles }, remove = true, apply = true }, All)).Status);
        Assert.Single(_db.Inserts);
        Assert.True(_db.Get<Role>("role", "one") is not null && _db.Get<Role>("role", "two") is not null && _db.Get<Role>("role", "old") is null);
    }

    // ---- kanal

    [Theory]
    [InlineData("https://hooks.example.com/other", "", null)]
    [InlineData("", "", null)]
    [InlineData("https://evil.example.com/x", "", "secret_again")]
    [InlineData("http://hooks.example.com/x", "", "secret_again")]
    [InlineData("https://evil.example.com/x", "new-secret", null)]
    public void A_webhook_moved_to_another_server_asks_for_the_secret(string target, string secret, string? error)
    {
        var p = new Protector(new() { SecretKey = "test" }, NullLogger<Protector>.Instance);
        Channel Build() => AlertEndpoints.Build(p, new("c", "webhook", "Hook", true, p.Protect("https://hooks.example.com/a"), p.Protect("sign")), new("webhook", "Hook", true, target, secret, null, 0, null, null, null));
        if (error is null) Assert.Equal(secret.Length > 0 ? secret : "sign", p.Reveal(Build().Secret)); else Assert.Equal(error, Assert.Throws<ArgumentException>(Build).Message);
    }
}
