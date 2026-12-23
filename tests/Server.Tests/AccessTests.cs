using System.Net;
using System.Text.Json;
using LogServer;
using LogServer.Access;
using LogServer.Alerts;
using LogServer.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace Server.Tests;

public class AccessTests
{
    // RFC 6238, ek B: "12345678901234567890" anahtarının base32 hâli
    private const string Rfc = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";

    [Theory]
    [InlineData(59, "287082")]
    [InlineData(1111111109, "081804")]
    [InlineData(1234567890, "005924")]
    [InlineData(20000000000, "353130")]
    public void Totp_matches_the_rfc(long time, string code) => Assert.Equal(code, Totp.Code(Rfc, time / 30));

    [Fact]
    public void Totp_code_works_once_and_only_near_its_time()
    {
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000); var step = now.ToUnixTimeSeconds() / 30; var user = Guid.NewGuid().ToString();
        Assert.False(Totp.Check(user, Rfc, Totp.Code(Rfc, step - 2), now));
        Assert.True(Totp.Check(user, Rfc, Totp.Code(Rfc, step), now));
        Assert.False(Totp.Check(user, Rfc, Totp.Code(Rfc, step), now));
        Assert.False(Totp.Check(user, Rfc, Totp.Code(Rfc, step - 1), now)); // eskisi de artık geçmez
        Assert.True(Totp.Check(user, Rfc, Totp.Code(Rfc, step + 1), now));
        Assert.False(Totp.Check(user, "", "000000", now));
    }

    [Fact]
    public void New_totp_secrets_are_valid_base32() { var s = Totp.NewSecret(); Assert.Equal(32, s.Length); Assert.Matches("^[A-Z2-7]+$", s); Assert.NotEqual(s, Totp.NewSecret()); }

    private static Protector P(string key) => new(new Settings { SecretKey = key }, NullLogger<Protector>.Instance);

    [Fact]
    public void Stored_secrets_need_the_same_key()
    {
        var stored = P("one").Protect("smtp-pass");
        Assert.DoesNotContain("smtp-pass", stored);
        Assert.NotEqual(stored, P("one").Protect("smtp-pass"));
        Assert.Equal("smtp-pass", P("one").Reveal(stored));
        Assert.Equal("", P("two").Reveal(stored));
        Assert.Equal("", P("").Reveal(stored));
        Assert.Equal("plain", P("one").Reveal("plain")); // anahtar sonradan verilmişse eski düz değer okunur
    }

    [Theory]
    [InlineData("169.254.169.254", true)]
    [InlineData("::ffff:169.254.169.254", true)]
    [InlineData("fd00:ec2::254", true)]
    [InlineData("fe80::1", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("10.0.0.5", false)]
    [InlineData("127.0.0.1", false)]
    public void Cloud_metadata_addresses_are_closed(string ip, bool closed) => Assert.Equal(closed, Outbound.Forbidden(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://user:pass@example.com")]
    [InlineData("example.com")]
    public void Bad_addresses_are_refused(string url) => Assert.Throws<ArgumentException>(() => Outbound.Url(url, "x"));

    [Fact]
    public void Ldap_filter_is_escaped() => Assert.Equal("\\2a\\29\\28uid=\\5c\\00", Sso.Escape("*)(uid=\\\0"));

    private static External Claims(string json, string groups = "groups") => Sso.FromClaims(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!, groups);

    [Fact]
    public void Claims_are_read_in_their_usual_shapes()
    {
        var a = Claims("""{"sub":"1","email":"a@example.com","email_verified":"true","groups":["ops","dev"]}""");
        Assert.Equal("a@example.com", a.UserName); Assert.True(a.EmailVerified); Assert.Equal(["ops", "dev"], a.Groups!);
        var b = Claims("""{"sub":"2","preferred_username":"bee","realm_access":{"roles":["admin"]}}""", "realm_access.roles");
        Assert.Equal("bee", b.UserName); Assert.Null(b.EmailVerified); Assert.Equal(["admin"], b.Groups!);
        Assert.Null(Claims("""{"sub":"3"}""").Groups);
        Assert.False(Claims("""{"sub":"4","email_verified":false}""").EmailVerified);
    }

    [Fact]
    public void Built_in_roles_only_hold_known_permissions()
    {
        Assert.All(Role.Defaults, r => Assert.All(r.Permissions, p => Assert.Contains(p, Perm.All)));
        Assert.Equal([Perm.Logs], Role.Defaults.Single(r => r.Id == "viewer").Permissions);
        Assert.DoesNotContain(Perm.Users, Perm.ReadKey);
    }
}

public class AlertTextTests
{
    private static Notice N(NoticeData d, string status = "firing") => new("n1", new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), "r1", "alert", status, d);
    private static General G(string lang = "en", string url = "https://logs.example.com") => new() { Language = lang, PublicUrl = url };
    private static readonly NoticeData Above = new("Checkout errors", "above", Project: "*", Query: "service = checkout & x", Count: 40, Threshold: 20, Minutes: 5, Sample: "<b>boom</b>", From: new DateTime(2026, 1, 2, 3, 0, 0, DateTimeKind.Utc), To: new DateTime(2026, 1, 2, 3, 5, 0, DateTimeKind.Utc));

    [Fact]
    public void Threshold_message_links_to_the_same_search()
    {
        var o = Sender.Render(N(Above), G());
        Assert.Equal($"[{Settings.Brand}] Checkout errors", o.Title);
        Assert.Contains("40 lines in the last 5 minutes, limit 20", o.Lines);
        Assert.Equal("https://logs.example.com/logs?q=service%20%3D%20checkout%20%26%20x&from=2026-01-02T03%3A00%3A00Z&to=2026-01-02T03%3A05%3A00Z", o.Url);
        Assert.Empty(Sender.Render(N(Above), G(url: "")).Url);
    }

    [Fact]
    public void Resolved_message_has_no_sample_and_follows_the_language()
    {
        var o = Sender.Render(N(Above, "resolved"), G("tr"));
        Assert.Contains("Normale döndü", o.Title); Assert.DoesNotContain(o.Lines, l => l.Contains("boom"));
    }

    [Fact]
    public void Many_new_errors_become_one_short_message()
    {
        var o = Sender.Render(N(new("New errors", "new_error", "checkout", "prod", Patterns: [.. Enumerable.Range(1, 8).Select(i => new NoticePattern($"p{i}", $"Error {i}", i, "1.0", "X"))])), G());
        Assert.Contains("8 new errors in checkout (prod)", o.Title); Assert.Equal(6, o.Lines.Length); Assert.Equal("and 3 more", o.Lines[^1]);
    }

    [Fact]
    public async Task Slack_text_cannot_carry_markup()
    {
        var o = Sender.Render(N(Above), G());
        var body = await Sender.Request(new("c", "slack", "ops", true, "", ""), o, "https://hooks.example.com/x", "").Content!.ReadAsStringAsync();
        Assert.Contains("&lt;b&gt;boom", body); Assert.DoesNotContain("<b>", body);
    }

    [Fact]
    public async Task Webhook_signature_can_be_checked_by_the_receiver()
    {
        var q = Sender.Request(new("c", "webhook", "ops", true, "", ""), Sender.Render(N(Above), G()), "https://example.com/hook", "s3cret");
        var body = await q.Content!.ReadAsByteArrayAsync(); var t = q.Headers.GetValues($"X-{Settings.Brand}-Timestamp").Single();
        var want = Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData("s3cret"u8, [.. System.Text.Encoding.UTF8.GetBytes(t + "."), .. body]));
        Assert.Equal("sha256=" + want, q.Headers.GetValues($"X-{Settings.Brand}-Signature").Single());
    }
}
