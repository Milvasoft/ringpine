using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using LogServer;
using LogServer.Access;
using LogServer.Monitors;
using LogServer.Status;
using LogServer.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Server.Tests;

public class StatusTests
{
    private static readonly DateTime Now = new(2026, 5, 10, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Today = DateOnly.FromDateTime(Now);
    private static StatusPage Page(string theme = "auto") => new("internal-page-id", "Acme <b>Cloud</b>", "acme", "Shop & \"pay\"", true, theme, "en", 30, [new("Core", [new("api", "Public API", "internal-monitor-1"), new("web", "<script>alert(1)</script>", "internal-monitor-2")]), new("", [new("office", "Office")])], Now.AddDays(-5));
    private static Incident Case(string key, string impact, DateTime from, DateTime? to = null, string kind = "incident", string auto = "") => new("c1", "internal-page-id", kind, "Slow & \"odd\" <img src=x onerror=1>", [new(key, impact)], from, to, [new("u1", from, kind == "incident" ? "investigating" : "", "line one\n<script>x</script>", true, "Mina Internal")], auto);
    private static Dictionary<string, Facts> Good() => new() { ["internal-monitor-1"] = new("ok", new Dictionary<DateOnly, Day> { [Today] = new(1000, 1), [Today.AddDays(-1)] = new(1000, 200) }), ["internal-monitor-2"] = new("ok", new Dictionary<DateOnly, Day> { [Today] = new(10, 0) }) };

    [Fact]
    public void Days_and_state_come_from_checks()
    {
        var v = StatusMath.Compose(Page(), [], Good(), Now);
        Assert.Equal("ok", v.State);
        var api = v.Groups[0].Parts[0];
        Assert.Equal(30, api.Bars.Length);
        Assert.Equal(["none", "down", "degraded"], api.Bars[^3..].Select(b => b.Level));
        Assert.Equal(89.95, api.Uptime);
        Assert.Equal(99.99, StatusMath.Share(1_000_000, 1)); // tek hata bile %100 yazdırmaz
        Assert.Equal("ok", v.Groups[1].Parts[0].Bars[^5].Level);
        Assert.Equal("none", v.Groups[1].Parts[0].Bars[^7].Level); // sayfa daha yokken
    }

    [Fact]
    public void Incidents_and_maintenance_change_the_state()
    {
        Assert.Equal("degraded", StatusMath.Compose(Page(), [Case("api", "degraded", Now.AddHours(-1))], Good(), Now).State);
        Assert.Equal("partial", StatusMath.Compose(Page(), [Case("office", "down", Now.AddHours(-1))], Good(), Now).State);
        Assert.Equal("ok", StatusMath.Compose(Page(), [Case("api", "down", Now.AddHours(-2), Now.AddHours(-1))], Good(), Now).State);
        var facts = Good(); facts["internal-monitor-1"] = facts["internal-monitor-1"] with { State = "down" };
        Assert.Equal("partial", StatusMath.Compose(Page(), [], facts, Now).State);
        // Bakım sürerken düşen yoklama kesinti görünmez
        var work = StatusMath.Compose(Page(), [Case("api", "down", Now.AddHours(-1), Now.AddHours(1), "maintenance")], facts, Now);
        Assert.Equal(("maintenance", "maintenance", 1), (work.State, work.Groups[0].Parts[0].State, work.Open.Length));
        var later = StatusMath.Compose(Page(), [Case("api", "down", Now.AddHours(1), Now.AddHours(2), "maintenance")], Good(), Now);
        Assert.Equal(("ok", 1, 0), (later.State, later.Planned.Length, later.Open.Length));
        Assert.Equal("unknown", StatusMath.Compose(Page() with { Groups = [Page().Groups[0]] }, [], new Dictionary<string, Facts>(), Now).State);
    }

    [Fact]
    public void Problem_seconds_are_split_over_days()
    {
        var from = Now.Date.AddDays(-3);
        var d = StatusMath.Seconds([(Now.Date.AddDays(-1).AddHours(23), true), (Now.Date.AddHours(1), false)], Today.AddDays(-2), false, from, Now);
        Assert.Equal([new Day(86400, 0), new Day(86400, 3600), new Day(43200, 3600)], d.OrderBy(x => x.Key).Select(x => x.Value));
        Assert.Equal(4, StatusMath.Seconds([], null, true, from, Now).Count); // pencereden önce açılmış, hâlâ sürüyor
        Assert.All(StatusMath.Seconds([], null, true, from, Now).Values, x => Assert.Equal(x.All, x.Bad));
        Assert.Empty(StatusMath.Seconds([], null, false, from, Now));
    }

    [Fact]
    public void Nothing_internal_leaves_and_everything_is_escaped()
    {
        var v = StatusMath.Compose(Page(), [Case("api", "down", Now.AddHours(-1))], Good(), Now);
        var w = StatusText.Of("en");
        string[] all = [StatusHtml.Page(v, w, "/status/acme", "auto", false, true, false), StatusHtml.Data(v), StatusHtml.Data(v, "api"), StatusHtml.Feed(v, w, "https://status.example.com", "acme"), StatusHtml.Badge(v.Name, v.State, w), StatusHtml.Badge("<script>", "down", w)];
        foreach (var x in all) { Assert.DoesNotContain("internal", x, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("<script>alert", x); Assert.DoesNotContain("<script>x", x); Assert.DoesNotContain("<img src=x", x); Assert.DoesNotContain("Mina", x); }
        Assert.Contains("line one<br>&lt;script&gt;", all[0]);
        Assert.Contains("noindex", all[0]);
        // Besleme ve rozet geçerli XML'dir
        Assert.Equal(1, XDocument.Parse(all[3]).Root!.Elements().Count(e => e.Name.LocalName == "entry"));
        XDocument.Parse(all[4]); XDocument.Parse(all[5]);
        XDocument.Parse(StatusHtml.Badge(new string('x', 59) + "😀 long", "ok", w));
        Assert.Equal("api", JsonDocument.Parse(all[2]).RootElement.GetProperty("key").GetString());
    }

    [Fact]
    public void Every_language_has_every_text()
    {
        foreach (var x in StatusText.All.Skip(1))
            foreach (var (a, b) in new[] { (StatusText.All[0].T, x.T), (StatusText.All[0].Part, x.Part), (StatusText.All[0].State, x.State), (StatusText.All[0].Overall, x.Overall) }) Assert.Equal(a.Keys.Order(), b.Keys.Order());
        Assert.Equal("fr", StatusText.For("de-DE,fr;q=0.8,en;q=0.5").Code);
        Assert.Equal("en", StatusText.For("").Code);
        var v = StatusMath.Compose(Page(), [Case("api", "down", Now.AddHours(-1), Now.AddHours(1), "maintenance")], Good(), Now);
        foreach (var x in StatusText.All) Assert.DoesNotContain("{", StatusHtml.Page(v, x, "", "dark", true, true, true).Split("</style>")[1].Split("<script>")[0]);
    }

    [Fact]
    public void Inline_style_and_script_match_the_policy()
    {
        var html = StatusHtml.Page(StatusMath.Compose(Page(), [], Good(), Now), StatusText.Of("en"), "", "auto", false, true, false);
        foreach (var tag in new[] { "style", "script" })
        {
            var text = html.Split($"<{tag}>")[1].Split($"</{tag}>")[0];
            Assert.Contains($"{tag}-src 'sha256-{Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)))}'", StatusHtml.Policy);
        }
        Assert.DoesNotContain(" style=\"", html);
        Assert.DoesNotContain("http://", html.Replace("http://www.w3.org", "")); Assert.DoesNotContain("https://", html);
    }

    [Theory]
    [InlineData("a@example.com", "a@example.com")]
    [InlineData(" A.b+c@Example.COM ", "A.b+c@example.com")]
    [InlineData("a@localhost", null)]
    [InlineData("a@b@example.com", null)]
    [InlineData("Eve <a@example.com>", null)]
    [InlineData("a@example.com,b@example.com", null)]
    [InlineData("a@example.com\r\nBcc: b@example.com", null)]
    [InlineData("a|b@example.com", null)]
    [InlineData("a@169.254.169.254", null)]
    [InlineData("", null)]
    public void Only_plain_addresses_can_subscribe(string text, string? address) => Assert.Equal(address, StatusMath.Email(text));

    [Fact]
    public void Logo_type_is_read_from_its_content()
    {
        Assert.Equal("image/png", StatusMath.ImageType([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0]));
        Assert.Equal("image/webp", StatusMath.ImageType("RIFF0000WEBPVP8 "u8));
        Assert.Null(StatusMath.ImageType("<svg xmlns=\"http://www.w3.org/2000/svg\"><script/></svg>"u8));
        Assert.Null(StatusMath.ImageType("<!doctype html>"u8));
        Assert.Null(StatusMath.ImageType([]));
    }

    [Fact]
    public void Keys_stay_when_names_change()
    {
        Assert.Equal("odeme-servisi", StatusMath.KeyOf("Ödeme Servisi", []));
        Assert.Equal("strasse-oeuvre-lodz-cafe", StatusMath.KeyOf("Straße / Œuvre, Łódź: Café", []));
        var pay = StatusMath.KeyOf("支付", []);
        Assert.Matches("^part-[0-9a-f]{6}$", pay);
        Assert.Equal(pay, StatusMath.KeyOf("支付", []));
        Assert.NotEqual(pay, StatusMath.KeyOf("搜索", []));
        Assert.Equal(pay + "-2", StatusMath.KeyOf("支付", [pay]));
        Assert.StartsWith("part-", StatusMath.KeyOf("!!!", []));
        Assert.Equal("api-2", StatusMath.KeyOf("API!", ["api"]));
        StatusEndpoints.PageRequest R(params StatusEndpoints.PartRequest[] p) => new("Acme", "acme", "", true, "auto", "en", 90, [new("", p)], null, "", false, false, 2, "");
        var first = StatusEndpoints.Shape(null, R(new(null, "API", "m1"), new(null, "API", "")), new HashSet<string> { "m1" });
        Assert.Equal(["api", "api-2"], first.Parts.Select(x => x.Key));
        var next = StatusEndpoints.Shape(first, R(new("api-2", "Gateway", ""), new("api", "Main", "m1"), new("made-up", "API", "")), new HashSet<string>());
        Assert.Equal(["api-2", "api", "api-3"], next.Parts.Select(x => x.Key));
        Assert.Equal("status_monitor", Assert.Throws<ArgumentException>(() => StatusEndpoints.Shape(first, R(new StatusEndpoints.PartRequest(null, "x", "m9")), new HashSet<string>())).Message);
        Assert.Equal("status_slug", Assert.Throws<ArgumentException>(() => StatusEndpoints.Shape(null, R() with { Slug = "../x" }, new HashSet<string>())).Message);
        Assert.Equal("status_host", Assert.Throws<ArgumentException>(() => StatusEndpoints.Shape(null, R() with { Host = "127.0.0.1" }, new HashSet<string>())).Message);
        Assert.Equal("status_password", Assert.Throws<ArgumentException>(() => StatusEndpoints.Shape(null, R() with { Password = "abc" }, new HashSet<string>())).Message);
    }

    [Fact]
    public void People_see_pages_only_when_every_monitor_is_theirs()
    {
        Watch W(string id, string project, string service) => new(id, id, "http", true, project, service, "", [], default);
        var all = new[] { W("internal-monitor-1", "shop", "api"), W("internal-monitor-2", "shop", "web") };
        var page = Page() with { Groups = [Page().Groups[0]] };
        Assert.True(StatusEndpoints.Allowed(Scope.All, Page(), all));
        Assert.True(StatusEndpoints.Allowed(Scope.Of("shop"), page, all));
        Assert.False(StatusEndpoints.Allowed(new([new("shop", ["api"])]), page, all));
        Assert.False(StatusEndpoints.Allowed(Scope.Of("shop"), page, all[..1]));
        Assert.False(StatusEndpoints.Allowed(Scope.Of("shop"), Page(), all)); // yoklamasız bileşenin sahibi belli değildir
    }

    [Fact]
    public void An_outage_opens_one_incident_and_closes_it()
    {
        var p = Page() with { AutoIncidents = true, AutoAfter = 2 };
        var w = StatusText.Of("en");
        var live = new HashSet<string> { "internal-monitor-1" };
        var on = new Dictionary<string, DateTime> { ["internal-monitor-1"] = Now.AddMinutes(-1) };
        Assert.Empty(StatusWorker.Plan(p, [], on, live, Now, w));
        var opened = Assert.Single(StatusWorker.Plan(p, [], on, live, Now.AddMinutes(2), w));
        Assert.Equal(("Public API is not available", "api"), (opened.Title, opened.Affected[0].Key));
        Assert.Empty(StatusWorker.Plan(p, [opened], on, live, Now.AddMinutes(3), w));
        var byHand = opened with { To = Now.AddMinutes(3) };
        Assert.Empty(StatusWorker.Plan(p, [byHand], on, live, Now.AddMinutes(4), w)); // elle kapatıldı, kesinti sürüyor
        var closed = Assert.Single(StatusWorker.Plan(p, [opened], new Dictionary<string, DateTime>(), live, Now.AddMinutes(9), w));
        Assert.Equal((Now.AddMinutes(9), "resolved"), (closed.To!.Value, closed.Updates[^1].State));
        Assert.Equal("", Assert.Single(StatusWorker.Plan(p, [opened], new Dictionary<string, DateTime>(), new HashSet<string>(), Now, w)).Updates[^1].Text); // yoklama durduruldu
        Assert.Empty(StatusWorker.Plan(p, [Case("api", "down", Now.AddHours(-1), Now.AddHours(1), "maintenance")], on, live, Now.AddMinutes(5), w));
        Assert.Empty(StatusWorker.Plan(p with { AutoIncidents = false }, [], on, live, Now.AddMinutes(5), w));
    }

    [Fact]
    public void Times_of_incidents_are_checked()
    {
        StatusEndpoints.IncidentRequest R(DateTime? from, DateTime? to, string title = "x") => new(null, title, [new("api", "nonsense"), new("api", "down"), new("nobody", "down")], from, to, null, null, false);
        var plan = Case("api", "down", Now, null, "maintenance");
        Assert.Equal([new Affected("api", "degraded")], StatusEndpoints.Checked(Page(), plan, R(Now, Now.AddHours(1)), Now).Affected);
        Assert.Equal("status_time", Assert.Throws<ArgumentException>(() => StatusEndpoints.Checked(Page(), plan, R(Now, Now), Now)).Message);
        Assert.Equal("status_time", Assert.Throws<ArgumentException>(() => StatusEndpoints.Checked(Page(), plan, R(Now, null), Now)).Message);
        Assert.Equal("status_future", Assert.Throws<ArgumentException>(() => StatusEndpoints.Checked(Page(), Case("api", "down", Now), R(Now.AddHours(1), null), Now)).Message);
        Assert.Null(StatusEndpoints.Checked(Page(), Case("api", "down", Now), R(Now.AddHours(-1), Now), Now).To); // açık olay yalnızca güncellemeyle kapanır
        Assert.Equal("status_title", Assert.Throws<ArgumentException>(() => StatusEndpoints.Checked(Page(), plan, R(Now, Now.AddHours(1), " "), Now)).Message);
        Assert.Throws<ArgumentException>(() => StatusEndpoints.Words("a\u0000b"));
        Assert.Equal("a\nb", StatusEndpoints.Words(" a\r\nb "));
    }

    [Fact]
    public void Limits_hold_and_memory_is_bounded()
    {
        var l = new Limiter(2, TimeSpan.FromMinutes(1), keys: 3);
        Assert.Equal([true, true, false], Enumerable.Range(0, 3).Select(_ => l.Take("a")));
        l.Take("b"); l.Take("c");
        Assert.False(l.Take("d"));
        Assert.True(new Limiter(1, TimeSpan.FromMinutes(1), open: true, keys: 0).Take("x"));
        Assert.Equal(Limiter.Of(IPAddress.Parse("2001:db8:1:2::1")), Limiter.Of(IPAddress.Parse("2001:db8:1:2:ffff::9")));
        Assert.All(["127.0.0.1", "10.1.2.3", "172.20.0.1", "::ffff:10.0.0.1", "fd00::1"], x => Assert.True(Limiter.Near(IPAddress.Parse(x))));
        Assert.All(["203.0.113.9", "172.32.0.1", "2001:db8::1"], x => Assert.False(Limiter.Near(IPAddress.Parse(x))));
        Assert.Equal("10.0.0.1", Limiter.Of(IPAddress.Parse("::ffff:10.0.0.1")));
    }

    [Fact]
    public async Task Unknown_pages_answer_alike_and_other_paths_pass()
    {
        var s = new Settings { DataDir = Path.GetTempPath() };
        var ch = new ClickHouse(s);
        var meta = new MetaStore(ch, s, NullLogger<MetaStore>.Instance);
        var store = new StatusStore(meta, ch, new Watches(meta), new CheckStore(ch), s, NullLogger<StatusStore>.Instance);
        var passed = 0;
        var site = new StatusSite(_ => { passed++; return Task.CompletedTask; }, store, new StatusMail(meta, store, new Protector(s, NullLogger<Protector>.Instance), NullLogger<StatusMail>.Instance), meta, s);
        async Task<HttpContext> Ask(string path, string method = "GET") { var c = new DefaultHttpContext(); c.Request.Method = method; c.Request.Path = path; c.Request.Host = new("logs.example.com"); c.Response.Body = new MemoryStream(); await site.Invoke(c); return c; }
        await Ask("/logs"); await Ask("/statuses"); await Ask("/api/status-pages");
        Assert.Equal(3, passed);
        var gone = await Ask("/status/none");
        Assert.Equal((404, "no-store"), (gone.Response.StatusCode, gone.Response.Headers.CacheControl.ToString()));
        Assert.Contains("default-src 'none'", gone.Response.Headers.ContentSecurityPolicy.ToString());
        Assert.Equal(405, (await Ask("/status/none", "DELETE")).Response.StatusCode);
        Assert.Equal(404, (await Ask("/status")).Response.StatusCode);
        Assert.Equal(3, passed);
        for (var i = 0; i < 10; i++) await Ask("/status/none/password", "POST");
        Assert.Equal(429, (await Ask("/status/none/password", "POST")).Response.StatusCode);
    }
}
