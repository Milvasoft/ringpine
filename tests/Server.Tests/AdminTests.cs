using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LogServer;
using LogServer.Access;
using LogServer.Alerts;
using LogServer.Ingest;
using LogServer.Query;
using LogServer.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Server.Tests;

public class AdminTests
{
    private static readonly Settings Plain = new() { SecretKey = "test" };
    private static readonly ClickHouse Db = new(Plain);
    private static readonly Protector Keys = new(Plain, NullLogger<Protector>.Instance);

    /// <summary>Veritabanı olmadan, verilen kayıtları okumuş gibi duran depo.</summary>
    private static MetaStore Store(Settings? s = null, params (string Name, object Value)[] with)
    {
        var m = new MetaStore(Db, s ?? Plain, NullLogger<MetaStore>.Instance);
        var type = typeof(MetaStore).GetNestedType("Snapshot", BindingFlags.NonPublic)!;
        var ctor = type.GetConstructors().First(c => c.GetParameters().Length > 5);
        var args = ctor.GetParameters().Select(p => with.FirstOrDefault(w => w.Name == p.Name).Value ?? (p.ParameterType == typeof(string) ? "test" : p.Name == "Keys" ? new List<ApiKey>() : null)).ToArray();
        typeof(MetaStore).GetField("_snap", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(m, ctor.Invoke(args));
        return m;
    }

    private static User Person(string id = "u1", string password = "hash", string[]? roles = null, string totp = "", Passkey[]? keys = null, string scim = "") => new(id, id, "Test Person", "", roles ?? ["member"], password, true, "s", DateTime.UtcNow, [], Totp: totp, Passkeys: keys, Scim: scim);
    private static HttpContext Http(IEnumerable<string>? permissions = null)
    {
        var c = new DefaultHttpContext();
        var p = (permissions ?? Perm.All).ToHashSet();
        c.Items["actor"] = new Actor("u1", "Test Person", p, null, [new(p, null)]);
        c.Request.Scheme = "http"; c.Request.Host = new("localhost", 5000);
        return c;
    }

    // ---- ağlar ve kurallar

    [Theory]
    [InlineData("10.1.2.3/8", "10.0.0.0/8")]
    [InlineData(" 192.0.2.7 ", "192.0.2.7/32")]
    [InlineData("2001:db8::5/32", "2001:db8::/32")]
    [InlineData("::ffff:192.0.2.7", "192.0.2.7/32")]
    [InlineData("0.0.0.0/0", "0.0.0.0/0")]
    [InlineData("10.0.0.0/33", null)]
    [InlineData("10.1/8", null)]
    [InlineData("10.0.0.0/-1", null)]
    [InlineData("10.0.0.0/8/8", null)]
    [InlineData("fe80::1%eth0", null)]
    [InlineData("office", null)]
    [InlineData("", null)]
    public void Networks_are_read_and_trimmed(string given, string? want) => Assert.Equal(want, SecurityPolicy.TryNetwork(given, out var n) ? n.ToString() : null);

    [Fact]
    public void Only_allowed_networks_may_enter()
    {
        var p = new SecurityPolicy(Networks: ["10.0.0.0/8", "2001:db8::/32"]);
        Assert.True(p.Allows(IPAddress.Parse("10.200.1.1")));
        Assert.True(p.Allows(IPAddress.Parse("::ffff:10.200.1.1")));
        Assert.True(p.Allows(IPAddress.Parse("2001:db8::9")));
        Assert.False(p.Allows(IPAddress.Parse("11.0.0.1")));
        Assert.False(p.Allows(IPAddress.Parse("::1")));
        Assert.False(p.Allows(null)); // adresi bilinmeyen de giremez
        Assert.True(new SecurityPolicy().Allows(null));
    }

    [Fact]
    public void Policy_off_switch_opens_the_door_again()
    {
        var rule = ("Security", (object)new SecurityPolicy("everyone", Networks: ["10.0.0.0/8"]));
        Assert.False(Store(null, rule).NetworkAllowed(IPAddress.Loopback));
        Assert.True(Store(null, rule).MissesSecondStep(Person()));
        var off = Store(new Settings { PolicyOff = true }, rule);
        Assert.True(off.NetworkAllowed(IPAddress.Loopback));
        Assert.False(off.MissesSecondStep(Person()));
    }

    [Fact]
    public void Second_step_is_asked_from_the_right_people()
    {
        var all = Store(null, ("Security", new SecurityPolicy("everyone")));
        Assert.True(all.MissesSecondStep(Person()));
        Assert.False(all.MissesSecondStep(Person(totp: "secret")));
        Assert.False(all.MissesSecondStep(Person(keys: [new("a", "k", "Key", DateTime.UtcNow, null, 0, [], false, false, "localhost")])));
        Assert.False(all.MissesSecondStep(Person(password: ""))); // yalnızca SSO ile giren
        var some = Store(null, ("Security", new SecurityPolicy("roles", ["admin"])));
        Assert.True(some.MissesSecondStep(Person(roles: ["member", "admin"])));
        Assert.False(some.MissesSecondStep(Person(roles: ["member"])));
    }

    [Theory]
    [InlineData("maybe", 10, 24, null, "second_step_kind")]
    [InlineData("roles", 10, 24, null, "role_required")]
    [InlineData("", 9, 24, null, "password_length")]
    [InlineData("", 10, 0, null, "session_hours")]
    [InlineData("", 10, 100000, null, "session_hours")]
    [InlineData("", 10, 24, "10.0.0.0/99", "network_invalid")]
    public void Wrong_policies_are_refused(string step, int length, int hours, string? net, string error) =>
        Assert.Equal(error, Assert.Throws<ArgumentException>(() => PolicyEndpoints.Build(Store(), Keys, new(), new(step, null, length, hours, net is null ? null : [net]))).Message);

    [Fact]
    public void Forwarding_keeps_its_secret_only_for_the_same_address()
    {
        var one = PolicyEndpoints.Build(Store(), Keys, new(), new("", null, 10, 24, null, true, "https://siem.example.com/a", "sign"));
        Assert.DoesNotContain("example", one.ForwardUrl);
        Assert.Equal("sign", Keys.Reveal(PolicyEndpoints.Build(Store(), Keys, one, new("", null, 10, 24, null, true)).ForwardSecret));
        Assert.Equal("secret_again", Assert.Throws<ArgumentException>(() => PolicyEndpoints.Build(Store(), Keys, one, new("", null, 10, 24, null, true, "https://other.example.com/a"))).Message);
    }

    [Fact]
    public async Task Forwarded_entries_are_signed()
    {
        var row = JsonDocument.Parse("""{"ts":"2026-01-02 03:04:05.000","actor":"u1","actor_name":"A","action":"key.create","target":"ci","detail":"","ip":"","ok":1}""").RootElement;
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        using var q = ActivityForward.Request("https://siem.example.com/", "sign", [row], now);
        var body = await q.Content!.ReadAsStringAsync();
        Assert.Equal("activity", JsonDocument.Parse(body).RootElement.GetProperty("type").GetString());
        Assert.Contains("key.create", body);
        Assert.Equal("sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes("sign"), Encoding.UTF8.GetBytes("1800000000." + body))), q.Headers.GetValues($"X-{Settings.Brand}-Signature").Single());
        using var bare = ActivityForward.Request("https://siem.example.com/", "", [row], now);
        Assert.False(bare.Headers.Contains($"X-{Settings.Brand}-Signature"));
    }

    // ---- SCIM

    [Fact]
    public void Scim_filters_of_both_products_are_read()
    {
        Assert.Equal([("username", "a@example.com")], Scim.Filter("userName eq \"a@example.com\""));
        Assert.Equal([("externalid", "x\"y"), ("active", "true")], Scim.Filter("externalId eq \"x\\\"y\" and active eq true"));
        Assert.Equal([("emails.value", "a@example.com")], Scim.Filter("emails[type eq \"work\"].value eq \"a@example.com\""));
        Assert.Empty(Scim.Filter(null));
        foreach (var bad in new[] { "userName co \"a\"", "userName eq", "userName eq \"a\" or active eq true", "(userName eq \"a\")", new string('a', 3000) }) Assert.Equal(400, Assert.Throws<ScimException>(() => Scim.Filter(bad)).Code);
    }

    private static JsonObject Obj(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void Scim_patch_understands_entra_and_okta()
    {
        var entra = new Scim.Draft();
        Scim.Patch(entra, Obj("""{"Operations":[{"op":"Replace","path":"active","value":"False"},{"op":"Add","path":"emails[type eq \"work\"].value","value":"a@example.com"},{"op":"Replace","path":"name.familyName","value":"Doe"}]}"""));
        Assert.Equal((false, "a@example.com", "Jane Doe"), (entra.Active, entra.Email, entra.Name("Jane Roe")));
        var okta = new Scim.Draft();
        Scim.Patch(okta, Obj("""{"Operations":[{"op":"replace","value":{"active":false}}]}"""));
        Assert.False(okta.Active);
        Assert.Null(okta.UserName);
        foreach (var bad in new[] { "{}", """{"Operations":[]}""", """{"Operations":[{"op":"move","path":"active"}]}""", """{"Operations":[{"op":"replace","path":"active","value":"perhaps"}]}""" }) Assert.Throws<ScimException>(() => Scim.Patch(new Scim.Draft(), Obj(bad)));
    }

    [Fact]
    public void Scim_group_members_and_roles()
    {
        var g = new ScimGroup("g", "p", "Operators", "ext", ["a", "b"], default, default);
        Assert.Equal(["a", "b", "c"], Scim.Patch(g, Obj("""{"Operations":[{"op":"add","path":"members","value":[{"value":"c"},{"value":"a"}]}]}""")).Members);
        Assert.Equal(["b"], Scim.Patch(g, Obj("""{"Operations":[{"op":"remove","path":"members[value eq \"a\"]"}]}""")).Members);
        Assert.Equal(["a"], Scim.Patch(g, Obj("""{"Operations":[{"op":"Remove","path":"members","value":[{"value":"b"}]}]}""")).Members);
        Assert.Empty(Scim.Patch(g, Obj("""{"Operations":[{"op":"remove","path":"members"}]}""")).Members);
        var p = new ScimProvider("p", "Dir", true, "", "", default, "viewer", [new("operators", "ops")]);
        Assert.Equal(["ops"], Scim.Roles(p, [g], "a"));
        Assert.Equal(["viewer"], Scim.Roles(p, [g], "z"));
        Assert.Equal(["viewer"], Scim.Roles(p, [g with { Provider = "other" }], "a")); // başka dizinin grubu rol vermez
        Assert.Empty(Scim.Roles(p with { DefaultRole = "" }, [g], "z"));
    }

    [Theory]
    [InlineData(null, null, 1)]
    [InlineData("-5", "5", 1)]
    [InlineData("11", "100000", 11)]
    public void Scim_paging_is_bounded(string? start, string? count, int from) { var r = Scim.Range(start, count); Assert.Equal(from, r.Start); Assert.InRange(r.Count, 0, Scim.MostPerPage); }

    [Fact]
    public void Scim_tokens_are_not_stored_and_a_switched_off_one_is_refused()
    {
        var (secret, hash, hint) = MetaStore.NewScimToken();
        Assert.DoesNotContain(secret, hash + hint);
        ScimProvider P(bool on) => new("p", "Dir", on, hash, hint, default, "", []);
        Assert.Equal("p", Store(null, ("Scim", new List<ScimProvider> { P(true) })).ScimOf(secret)?.Id);
        Assert.Null(Store(null, ("Scim", new List<ScimProvider> { P(true) })).ScimOf(secret + "0"));
        Assert.Null(Store(null, ("Scim", new List<ScimProvider> { P(true) })).ScimOf(""));
        Assert.Null(Store(null, ("Scim", new List<ScimProvider> { P(false) })).ScimOf(secret));
    }

    // ---- geçiş anahtarları

    /// <summary>Yazılımdan bir doğrulayıcı: tarayıcının ve cihazın yaptığını yapar.</summary>
    internal sealed class Device
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly byte[] _id = RandomNumberGenerator.GetBytes(32);
        public string Origin = "http://localhost:5000", Rp = "localhost";
        public byte Flags = 0x05; // kullanıcı orada (1) ve kimliği doğrulandı (4)
        public uint Count;

        private static string B(byte[] b) => Convert.ToBase64String(b).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        private byte[] Client(string type, string options) => JsonSerializer.SerializeToUtf8Bytes(new { type, challenge = JsonDocument.Parse(options).RootElement.GetProperty("challenge").GetString(), origin = Origin, crossOrigin = false });
        private byte[] Data(byte more) => [.. SHA256.HashData(Encoding.UTF8.GetBytes(Rp)), (byte)(Flags | more), .. new[] { (byte)(Count >> 24), (byte)(Count >> 16), (byte)(Count >> 8), (byte)Count }];

        public string Create(string options)
        {
            var q = _key.ExportParameters(false).Q;
            byte[] cose = [0xA5, 1, 2, 3, 0x26, 0x20, 1, 0x21, 0x58, 32, .. q.X!, 0x22, 0x58, 32, .. q.Y!];
            byte[] data = [.. Data(0x40), .. new byte[16], 0, 32, .. _id, .. cose];
            byte[] made = [0xA3, 0x63, .. "fmt"u8, 0x64, .. "none"u8, 0x67, .. "attStmt"u8, 0xA0, 0x68, .. "authData"u8, 0x58, (byte)data.Length, .. data];
            return JsonSerializer.Serialize(new { id = B(_id), rawId = B(_id), type = "public-key", clientExtensionResults = new { }, response = new { clientDataJSON = B(Client("webauthn.create", options)), attestationObject = B(made), transports = new[] { "internal" } } });
        }

        public string Get(string options, string user, bool forged = false)
        {
            var (client, data) = (Client("webauthn.get", options), Data(0));
            using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var sign = (forged ? other : _key).SignData([.. data, .. SHA256.HashData(client)], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            return JsonSerializer.Serialize(new { id = B(_id), rawId = B(_id), type = "public-key", clientExtensionResults = new { }, response = new { clientDataJSON = B(client), authenticatorData = B(data), signature = B(sign), userHandle = B(Encoding.UTF8.GetBytes(user)) } });
        }
    }

    /// <summary>Sunucunun verdiği çerezle gelen sonraki istek.</summary>
    private static HttpContext Next(HttpContext c) { var n = Http(); n.Request.Headers.Cookie = c.Response.Headers.SetCookie.ToString().Split(';')[0]; return n; }

    private static async Task<(User User, Passkeys Server, Device Device)> Registered()
    {
        var (u, d, k, c) = (Person(), new Device(), new Passkeys(Store()), Http());
        var p = await k.Registered(Next2(c, await k.Register(c, u), out var o), u, d.Create(o), "Laptop");
        Assert.Equal(("Laptop", "localhost"), (p.Name, p.Rp));
        u = u with { Passkeys = [p] };
        return (u, new Passkeys(Store(null, ("Users", new List<User> { u }))), d);
    }
    private static HttpContext Next2(HttpContext c, string options, out string same) { same = options; return Next(c); }

    [Fact]
    public async Task Passkey_signs_in_once_per_question()
    {
        var (u, k, d) = await Registered();
        var c = Http(); var o = await k.Ask(c); d.Count = 7;
        var (answer, next) = (d.Get(o, u.Id), Next(c));
        var seen = await k.Answered(next, answer);
        Assert.Equal((u.Id, 7L), (seen?.Id, (long)seen!.Passkeys![0].Count));
        Assert.NotNull(seen.Passkeys[0].Used);
        // Aynı cevap ikinci kez geçmez
        Assert.Null(await Quiet(() => k.Answered(Next(c), answer)));
    }

    private static async Task<User?> Quiet(Func<Task<User?>> f) { try { return await f(); } catch (ArgumentException) { return null; } }

    [Theory]
    [InlineData("forged")]
    [InlineData("origin")]
    [InlineData("domain")]
    [InlineData("unverified")]
    [InlineData("nocookie")]
    [InlineData("count")]
    public async Task Passkey_refusals(string what)
    {
        var (u, k, d) = await Registered();
        if (what == "count")
        {
            // Sayacı geri giden anahtar kopyalanmış olabilir
            u = u with { Passkeys = [u.Passkeys![0] with { Count = 9 }] }; k = new(Store(null, ("Users", new List<User> { u }))); d.Count = 3;
        }
        if (what == "origin") d.Origin = "https://evil.example.com";
        if (what == "domain") d.Rp = "evil.example.com";
        if (what == "unverified") d.Flags = 0x01;
        var c = Http(); var o = await k.Ask(c);
        Assert.Null(await Quiet(() => k.Answered(what == "nocookie" ? Http() : Next(c), d.Get(o, u.Id, what == "forged"))));
    }

    [Fact]
    public async Task Passkey_registration_needs_verification_and_the_own_question()
    {
        var (u, k) = (Person(), new Passkeys(Store()));
        var c = Http(); var o = await k.Register(c, u);
        await Assert.ThrowsAsync<ArgumentException>(() => k.Registered(Next(c), u, new Device { Flags = 0x01 }.Create(o), "x"));
        c = Http(); o = await k.Register(c, u);
        await Assert.ThrowsAsync<ArgumentException>(() => k.Registered(Next(c), Person("u2"), new Device().Create(o), "x")); // başka hesaba yazılamaz
        c = Http(); await k.Ask(c);
        await Assert.ThrowsAsync<ArgumentException>(() => k.Registered(Next(c), u, new Device().Create(o), "x")); // giriş sorusuyla kayıt olmaz
    }

    [Fact]
    public async Task Sign_in_question_tells_nothing_about_accounts()
    {
        var (_, k, _) = await Registered();
        var o = JsonDocument.Parse(await k.Ask(Http())).RootElement;
        Assert.True(!o.TryGetProperty("allowCredentials", out var l) || l.GetArrayLength() == 0);
        Assert.Equal("required", o.GetProperty("userVerification").GetString());
    }

    [Theory]
    [InlineData("https://logs.example.com/base", "logs.example.com", "https://logs.example.com", null)]
    [InlineData("https://logs.example.com:8443", "logs.example.com", "https://logs.example.com:8443", null)]
    [InlineData("", "localhost", "http://localhost:5000", null)]
    [InlineData("http://logs.example.com", null, null, "passkey_https")]
    [InlineData("https://192.0.2.1", null, null, "passkey_domain")]
    public void Passkey_site_follows_the_public_address(string url, string? domain, string? origin, string? error)
    {
        var k = new Passkeys(Store(null, ("General", new General() with { PublicUrl = url })));
        if (error is not null) Assert.Equal(error, Assert.Throws<ArgumentException>(() => k.Site(Http())).Message);
        else Assert.Equal((domain, origin), k.Site(Http()));
    }

    // ---- ayar dosyası

    private static async Task<ConfigFile.Plan> Try(MetaStore m, string file, Dictionary<string, string>? secrets = null, bool remove = false, IEnumerable<string>? permissions = null) => await ConfigFile.Compare(new(Http(permissions), m.Preview(), Keys), Db, new(Obj(file), secrets, remove), default);
    private static MetaStore WithChannel() => Store(null, ("Channels", new List<Channel> { new("ops", "webhook", "Ops", true, Keys.Protect("https://hooks.example.com/T/secret-part"), Keys.Protect("sign")) }));

    [Fact]
    public async Task Export_has_placeholders_instead_of_secrets()
    {
        var file = await ConfigFile.Export(new(Http(), WithChannel(), Keys), [.. ConfigKinds.All.Where(k => k.Name is "channels" or "roles" or "projects" or "retention")], default);
        var text = file.ToJsonString();
        Assert.DoesNotContain("secret-part", text);
        Assert.DoesNotContain("sign\"", text);
        Assert.Equal(["channel.ops.target", "channel.ops.secret"], file["placeholders"]!.AsArray().Select(x => x!.GetValue<string>()));
        // Kendi dosyasıyla karşılaştırılınca hiçbir şey değişmez
        var plan = await Try(WithChannel(), text);
        Assert.Equal(0, plan.Errors);
        Assert.All(plan.Changes, x => Assert.Equal("same", x.Action));
        Assert.All(plan.Placeholders, x => Assert.Equal("kept", x.State));
        Assert.Empty(plan.Writes);
    }

    [Fact]
    public async Task Import_shows_what_would_change()
    {
        const string more = """{"version":1,"channels":[{"id":"new","kind":"webhook","name":"New","target":"${channel.new.target}"}]}""";
        var missing = await Try(WithChannel(), more);
        Assert.Equal("file_secret_missing", missing.Changes.Single(x => x.Id == "new").Error);
        Assert.Equal("extra", missing.Changes.Single(x => x.Id == "ops").Action);
        var given = await Try(WithChannel(), more, new() { ["channel.new.target"] = "https://hooks.example.com/x" }, remove: true);
        Assert.Equal(0, given.Errors);
        Assert.Equal(["add", "remove"], given.Changes.Select(x => x.Action));
        Assert.Equal(2, given.Writes.Count);
        Assert.NotEqual(missing.Stamp, given.Stamp);
        Assert.True(((Channel)given.Writes[0].Item.Value).Enabled);
        var changed = await Try(WithChannel(), """{"version":1,"channels":[{"id":"ops","kind":"webhook","name":"Ops","enabled":true,"target":"${channel.ops.target}","secret":"${channel.ops.secret}"}]}""", new() { ["channel.ops.secret"] = "other" });
        Assert.Equal(["secret"], changed.Changes.Single().Fields.Select(f => f.Name));
        Assert.Null(changed.Changes.Single().Fields[0].After); // değer gösterilmez
    }

    [Theory]
    [InlineData("""{"version":2}""", "file_version")]
    [InlineData("""{}""", "file_version")]
    [InlineData("""{"version":1,"users":[]}""", "file_section")]
    [InlineData("""{"version":1,"roles":{}}""", "file_format")]
    public async Task Wrong_files_are_refused(string file, string error) => Assert.Equal(error, (await Assert.ThrowsAsync<ArgumentException>(() => Try(Store(), file))).Message);

    [Theory]
    [InlineData("""{"id":"x y","name":"A","permissions":["logs.read"]}""", "file_id")]
    [InlineData("""{"id":"admin","name":"A","permissions":["logs.read"]}""", "role_admin")]
    [InlineData("""{"id":"x","name":"A","permissions":["everything"]}""", "file_permission_unknown")]
    [InlineData("""{"id":"x","name":"A","permissions":["logs.read"],"color":"red"}""", "file_field:color")]
    [InlineData("\"x\"", "file_item")]
    public async Task Wrong_entries_are_named(string role, string error) => Assert.Equal(error, (await Try(Store(), $$"""{"version":1,"roles":[{{role}}]}""")).Changes.First(x => x.Error is not null).Error);

    [Fact]
    public async Task Import_cannot_give_more_than_the_asker_has()
    {
        const string file = """{"version":1,"roles":[{"id":"x","name":"A","permissions":["logs.read"]}]}""";
        Assert.Equal("file_forbidden", (await Try(Store(), file, permissions: [Perm.Settings])).Changes.Single().Error);
        Assert.Equal("more_than_you", (await Try(Store(), file.Replace("logs.read", "settings.manage"), permissions: [Perm.Users])).Changes.First(x => x.Id == "x").Error);
        Assert.Empty((await Try(Store(), file, permissions: [Perm.Settings])).Writes);
    }

    [Fact]
    public async Task A_rule_must_name_a_known_channel_and_may_use_one_from_the_same_file()
    {
        const string rule = """{"id":"r","name":"Errors","kind":"above","query":"level = error","threshold":5,"minutes":5,"channels":["new"]}""";
        Assert.Equal("file_channel_unknown", (await Try(Store(), $$"""{"version":1,"rules":[{{rule}}]}""")).Changes.First(x => x.Id == "r").Error);
        var both = await Try(Store(), $$"""{"version":1,"rules":[{{rule}}],"channels":[{"id":"new","kind":"webhook","name":"N","target":"https://hooks.example.com/x"}]}""");
        Assert.NotEqual("file_channel_unknown", both.Changes.First(x => x.Id == "r").Error);
    }

    [Fact]
    public void A_check_with_credentials_stays_out_of_the_file()
    {
        var t = new LogServer.Monitors.Target("https://example.com/health");
        Assert.Equal("https://example.com/health", ConfigKinds.Check(t)?["url"]?.GetValue<string>());
        Assert.All(new[] { t with { Vault = "sealed" }, t with { Headers = "Authorization" }, t with { User = "probe" }, t with { Body = "token=1" } }, x => Assert.Null(ConfigKinds.Check(x)));
    }

    [Fact]
    public void Every_kind_has_its_own_name_and_a_known_permission()
    {
        Assert.Equal(ConfigKinds.All.Length, ConfigKinds.All.Select(k => k.Name).Distinct().Count());
        Assert.All(ConfigKinds.All, k => Assert.Contains(k.Permission, Perm.All));
    }

    // ---- API belgesi

    [Fact]
    public async Task Api_description_is_made_from_the_real_endpoints()
    {
        var b = WebApplication.CreateBuilder();
        // Sunucu açılmaz: servislerin yalnızca kayıtlı olması yeter, hiçbiri kurulmaz
        foreach (var t in typeof(Program).Assembly.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false, IsGenericType: false, IsNested: false } && t.GetMethod("<Clone>$") is null && t.GetConstructors().Length > 0)) b.Services.AddSingleton(t, _ => throw new InvalidOperationException());
        ApiDoc.Add(b.Services);
        await using var app = b.Build();
        app.UseRouting();
        IngestEndpoints.Map(app); ApiEndpoints.Map(app); AccessEndpoints.Map(app); PolicyEndpoints.Map(app); Passkeys.Map(app); Scim.Map(app); ConfigFile.Map(app); ApiDoc.Map(app); AlertEndpoints.Map(app); Reports.Map(app); RetentionEndpoints.Map(app); Workspace.Map(app);
        LogServer.Processing.ProcessingEndpoints.Map(app); LogServer.Monitors.MonitorEndpoints.Map(app); LogServer.Apm.ApmEndpoints.Map(app); LogServer.Trackers.TrackerDesk.Map(app); LogServer.Sources.CodeLinks.Map(app); LogServer.Sources.CodeAccounts.Map(app); LogServer.Sources.SourceMaps.Map(app); LogServer.Sources.IssueDetail.Map(app); LogServer.Sources.DeployHooks.Map(app);
#pragma warning disable ASP0014
        app.UseEndpoints(_ => { });
#pragma warning restore ASP0014
        var doc = await app.Services.GetRequiredKeyedService<IOpenApiDocumentProvider>("v1").GetOpenApiDocumentAsync();
        using var text = new StringWriter();
        doc.SerializeAsV31(new Microsoft.OpenApi.OpenApiJsonWriter(text));
        var d = JsonDocument.Parse(text.ToString()).RootElement;
        Assert.StartsWith("3.1", d.GetProperty("openapi").GetString());
        var paths = d.GetProperty("paths");
        Assert.Equal("Search log lines, newest first", paths.GetProperty("/api/search").GetProperty("get").GetProperty("summary").GetString());
        Assert.Contains("settings.manage", paths.GetProperty("/api/settings/file").GetProperty("post").GetProperty("description").GetString());
        Assert.DoesNotContain(paths.EnumerateObject(), p => p.Name.StartsWith("/scim", StringComparison.Ordinal));
        Assert.True(d.GetProperty("components").GetProperty("securitySchemes").TryGetProperty("key", out _));
    }

    // ---- ölçümler

    [Fact]
    public void Metric_text_is_escaped_and_buckets_add_up()
    {
        Assert.Equal("a\\\"b\\\\c\\nd", Metrics.Label("a\"b\\c\nd"));
        var t = new Timing(.1, 1); t.Add(TimeSpan.FromMilliseconds(50)); t.Add(TimeSpan.FromMilliseconds(500)); t.Add(TimeSpan.FromSeconds(5));
        var b = new StringBuilder(); t.Write(b, "x", "copy=\"a\"");
        Assert.Equal("""
            x_bucket{copy="a",le="0.1"} 1
            x_bucket{copy="a",le="1"} 2
            x_bucket{copy="a",le="+Inf"} 3
            x_sum{copy="a"} 5.55
            x_count{copy="a"} 3

            """.ReplaceLineEndings("\n"), b.ToString());
    }
}
