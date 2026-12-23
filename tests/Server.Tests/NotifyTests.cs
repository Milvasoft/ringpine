using System.Text.Json;
using LogServer;
using LogServer.Access;
using LogServer.Alerts;
using LogServer.Storage;
using LogServer.Trackers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Server.Tests;

public class NotifyTests
{
    private static readonly General En = new("https://logs.example.com");
    private static DateTime Utc(string v) => DateTime.SpecifyKind(DateTime.Parse(v, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);
    private static Notice Alert(string status = "firing", string rule = "r1") => new("n1", Utc("2026-12-01 10:00"), rule, "alert", status, new("Many @here errors", "above", "checkout", "prod", Count: 12, Threshold: 5, Minutes: 5, Project: "shop"));
    private static Channel Ch(string kind) => new("c", kind, "x", true, "", "");
    private static async Task<JsonElement> Body(HttpRequestMessage q) => JsonSerializer.Deserialize<JsonElement>(await q.Content!.ReadAsStringAsync());
    private static Protector Keys() => new(new Settings { SecretKey = "test-key-test-key-test-key-test-key" }, NullLogger<Protector>.Instance);
    private static AlertEndpoints.ChannelRequest Asked(string target) => JsonSerializer.Deserialize<AlertEndpoints.ChannelRequest>(JsonSerializer.Serialize(new { name = "x", enabled = true, target }), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    // ---- kanallar
    [Fact]
    public async Task PagerDuty_opens_and_closes_with_one_key()
    {
        var up = await Body(MoreChannels.Request(Ch("pagerduty"), Sender.Render(Alert(), En), "", "k"));
        var over = MoreChannels.Request(Ch("pagerduty"), Sender.Render(Alert("resolved"), En), "eu", "k");
        var down = await Body(over);
        Assert.Equal("https://events.eu.pagerduty.com/v2/enqueue", over.RequestUri!.ToString());
        Assert.Equal(("trigger", "resolve"), (up.GetProperty("event_action").GetString(), down.GetProperty("event_action").GetString()));
        Assert.Equal(up.GetProperty("dedup_key").GetString(), down.GetProperty("dedup_key").GetString());
        Assert.NotEqual(up.GetProperty("dedup_key").GetString(), MoreChannels.Dedup(Alert(rule: "r2")));
        Assert.Equal("checkout", up.GetProperty("payload").GetProperty("source").GetString());
    }

    [Fact]
    public async Task Chat_messages_cannot_call_everyone_and_carry_the_acknowledge_link()
    {
        var o = Sender.Render(Alert(), En) with { Ack = "https://logs.example.com/ack?t=x", AckText = "Acknowledge" };
        var discord = await Body(MoreChannels.Request(Ch("discord"), o, "https://discord.com/api/webhooks/1/a", ""));
        Assert.Equal(0, discord.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength());
        var mm = (await Body(MoreChannels.Request(Ch("mattermost"), o, "https://chat.example.com/hooks/a", ""))).GetProperty("text").GetString()!;
        Assert.DoesNotContain("@here", mm, StringComparison.Ordinal); // dile göre arama görünmez boşluğu yok sayar
        Assert.Contains("/ack?t=x", mm);
        var q = MoreChannels.Request(Ch("ntfy"), o, "https://ntfy.example.com/alerts", "tk_1");
        var ntfy = await Body(q);
        Assert.Equal("https://ntfy.example.com/", q.RequestUri!.ToString());
        Assert.Equal("alerts", ntfy.GetProperty("topic").GetString());
        Assert.Equal(2, ntfy.GetProperty("actions").GetArrayLength());
        Assert.Equal("Bearer tk_1", q.Headers.Authorization!.ToString());
    }

    [Theory]
    [InlineData("discord", "https://discord.com/channels/1/2", "", "notify_discord_url")]
    [InlineData("discord", "http://discord.com/api/webhooks/1/a", "", "channel_url_invalid")]
    [InlineData("mattermost", "https://chat.example.com/town", "", "notify_mattermost_url")]
    [InlineData("ntfy", "https://ntfy.sh", "", "notify_ntfy_url")]
    [InlineData("pagerduty", "", "short", "notify_routing_key")]
    [InlineData("pagerduty", "", "", "notify_routing_key")]
    public void Wrong_channel_targets_are_refused(string kind, string target, string secret, string error) => Assert.Equal(error, Assert.Throws<ArgumentException>(() => MoreChannels.Build(Keys(), null, kind, "1", "x", secret, Asked(target))).Message);

    [Fact]
    public void Channel_secrets_are_stored_protected_and_do_not_move_to_another_server()
    {
        var p = Keys();
        var c = MoreChannels.Build(p, null, "ntfy", "1", "x", "tk_secret", Asked("https://ntfy.example.com/alerts"));
        Assert.DoesNotContain("tk_secret", JsonSerializer.Serialize(c));
        Assert.DoesNotContain("ntfy.example.com", c.Target);
        Assert.Equal("tk_secret", p.Reveal(MoreChannels.Build(p, c, "ntfy", "1", "x", "", Asked("https://ntfy.example.com/other")).Secret));
        Assert.Equal("secret_again", Assert.Throws<ArgumentException>(() => MoreChannels.Build(p, c, "ntfy", "1", "x", "", Asked("https://evil.example.net/alerts"))).Message);
    }

    private static AlertEndpoints.ChannelRequest Ask(object v) => JsonSerializer.Deserialize<AlertEndpoints.ChannelRequest>(JsonSerializer.Serialize(v), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    private static Outgoing Linked(Notice? n = null) => Sender.Render(n ?? Alert(), En) with { Ack = "https://logs.example.com/ack?t=x", AckText = "Acknowledge" };

    [Fact]
    public async Task Crewhall_gets_a_card_with_buttons()
    {
        var card = (await Body(MoreChannels.Request(Ch("crewhall"), Linked(), "https://chat.example.com/hook/a", ""))).GetProperty("card");
        Assert.Equal(("critical", "checkout (prod)", 2), (card.GetProperty("severity").GetString(), card.GetProperty("subtitle").GetString(), card.GetProperty("buttons").GetArrayLength()));
        var calm = (await Body(MoreChannels.Request(Ch("crewhall"), Sender.Render(Alert("resolved"), new("")), "https://chat.example.com/hook/a", ""))).GetProperty("card");
        Assert.Equal(("success", 0), (calm.GetProperty("severity").GetString(), calm.GetProperty("buttons").GetArrayLength()));
    }

    [Fact]
    public async Task Notifike_gets_one_message_per_recipient_and_repeats_carry_the_same_id()
    {
        var c = Ch("notifike") with { Via = "email", To = "a@example.com, b@example.com" };
        var q = MoreChannels.Request(c, Linked(), "https://api.example.com", "nfk_1");
        var mail = await Body(q);
        Assert.Equal("https://api.example.com/api/v1.0/notifications/send", q.RequestUri!.ToString());
        Assert.Equal("nfk_1", q.Headers.GetValues("X-Api-Key").Single());
        Assert.Equal((1, 9, 2), (mail.GetProperty("channel").GetInt32(), mail.GetProperty("priority").GetInt32(), mail.GetProperty("recipients").GetArrayLength()));
        Assert.Contains("/ack?t=x", mail.GetProperty("body").GetString()!);
        static string Id(JsonElement b, int i) => b.GetProperty("recipients")[i].GetProperty("externalId").GetString()!;
        Assert.Equal(Id(mail, 0), Id(await Body(MoreChannels.Request(c, Linked(), "https://api.example.com", "nfk_1")), 0));
        Assert.NotEqual(Id(mail, 0), Id(mail, 1));
        Assert.NotEqual(Id(mail, 0), Id(await Body(MoreChannels.Request(c, Linked(Alert("resolved")), "https://api.example.com", "nfk_1")), 0));

        var sms = await Body(MoreChannels.Request(c with { Via = "sms", To = "+905551112233" }, Linked(), "https://api.example.com", "k"));
        Assert.False(sms.TryGetProperty("subject", out _));
        Assert.EndsWith("/ack?t=x", sms.GetProperty("body").GetString());
        var chat = await Body(MoreChannels.Request(c with { Via = "whatsapp", To = "+905551112233", Template = "alert" }, Linked(), "https://api.example.com", "k"));
        Assert.Equal("alert", chat.GetProperty("templateKey").GetString());
        Assert.False(chat.TryGetProperty("body", out _));
        var vars = chat.GetProperty("recipients")[0].GetProperty("variables").EnumerateArray().ToDictionary(v => v.GetProperty("key").GetString()!, v => v.GetProperty("value").GetString()!);
        Assert.Equal("shop", vars["project"]);
        Assert.DoesNotContain('\n', vars["text"]);
    }

    [Theory]
    [InlineData("email", "a@example.com", "", null)]
    [InlineData("email", "a@example.com, nobody", "", "email_invalid")]
    [InlineData("sms", "+90 555 111 22 33", "", null)]
    [InlineData("sms", "a@example.com", "", "notify_phone")]
    [InlineData("push", "", "", "notify_push_to")]
    [InlineData("whatsapp", "+905551112233", "", "notify_template_needed")]
    [InlineData("whatsapp", "+905551112233", "a b", "notify_template")]
    [InlineData("fax", "+905551112233", "", "notify_via")]
    public void Notifike_settings_are_checked(string via, string to, string template, string? error)
    {
        Channel Build() => MoreChannels.Build(Keys(), null, "notifike", "1", "x", "nfk_1", Ask(new { target = "https://api.example.com/", via, to, template }));
        if (error is null) Assert.Equal("https://api.example.com", Build().Target); else Assert.Equal(error, Assert.Throws<ArgumentException>(Build).Message);
    }

    [Theory]
    [InlineData("notifike", "{\"isSuccess\":true,\"messages\":[]}", "")]
    [InlineData("notifike", "{\"isSuccess\":false,\"messages\":[{\"message\":\"No route\"}]}", "No route")]
    [InlineData("notifike", "<html>", "notify_unexpected")]
    [InlineData("webhook", "{\"errcode\":310000,\"errmsg\":\"keywords not in content\"}", "310000 keywords not in content")]
    [InlineData("webhook", "{\"errcode\":0,\"errmsg\":\"ok\"}", "")]
    [InlineData("webhook", "ok", "")]
    public void A_refusal_with_status_200_is_noticed(string kind, string answer, string error) => Assert.Equal(error, MoreChannels.Refused(Ch(kind) with { Body = "x" }, answer));

    [Fact]
    public async Task A_custom_body_keeps_its_format_whatever_the_log_says()
    {
        var o = Linked() with { Title = "He said \"no\" & left", Lines = ["a\nb", "{{url}}"] };
        async Task<(string Type, string Body)> Sent(string template, string headers = "")
        {
            var q = Sender.Request(Ch("webhook"), o, "https://x.example.com/a", "sign", headers, template);
            Assert.True(q.Headers.Contains($"X-{Settings.Brand}-Signature"));
            return (q.Content!.Headers.ContentType!.MediaType!, await q.Content.ReadAsStringAsync());
        }
        var (type, json) = await Sent("{\"t\":\"{{title}}\",\"m\":\"{{ text }}\"}");
        var d = JsonSerializer.Deserialize<JsonElement>(json);
        Assert.Equal(("application/json", o.Title, "a\nb\n{{url}}"), (type, d.GetProperty("t").GetString(), d.GetProperty("m").GetString()));
        Assert.Equal(("text/plain", o.Title), await Sent("{{title}}"));
        Assert.Equal(("application/x-www-form-urlencoded", "t=He%20said%20%22no%22%20%26%20left"), await Sent("t={{title}}", "Content-Type: application/x-www-form-urlencoded"));
    }

    [Fact]
    public void Custom_headers_and_bodies_are_checked_and_stay_with_their_server()
    {
        static string Error(Action a) => Assert.Throws<ArgumentException>(a).Message;
        Assert.Equal("notify_body_field", Error(() => CustomBody.Template("{{nothing}}", "")));
        Assert.Equal("notify_body_json", Error(() => CustomBody.Template("{\"a\": {{title}} b}", "")));
        Assert.Equal("notify_headers", Error(() => CustomBody.Headers("Host: x", "", true)));
        Assert.Equal("notify_headers", Error(() => CustomBody.Headers("X-Key:", "", true)));
        Assert.Equal("X-Key: a\nX-New: b", CustomBody.Headers("x-key:\nX-New: b".Replace("x-key", "X-Key"), "X-Key: a", true));
        Assert.Equal("secret_again", Error(() => CustomBody.Headers("X-Key:", "X-Key: a", false)));
        Assert.Equal("secret_again", Error(() => CustomBody.Headers(null, "X-Key: a", false)));
        Assert.Equal("", CustomBody.Headers("", "X-Key: a", true));
        Assert.Equal("X-Key:", CustomBody.Shown("X-Key: a"));
        var p = Keys();
        var c = AlertEndpoints.Build(p, null, Ask(new { kind = "webhook", name = "x", target = "https://x.example.com/a", headers = "Authorization: Bearer hush", body = "{{title}} token=hush" }));
        Assert.DoesNotContain("hush", JsonSerializer.Serialize(c));
        Assert.Equal("{{title}} token=hush", p.Reveal(AlertEndpoints.Build(p, c, Ask(new { name = "y" })).Body));
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.20.0.5", true)]
    [InlineData("172.32.0.5", false)]
    [InlineData("192.168.1.9", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("224.0.0.1", true)]
    [InlineData("93.184.216.34", false)]
    [InlineData("::1", true)]
    [InlineData("::ffff:10.0.0.1", true)]
    [InlineData("fd12::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("64:ff9b::a00:1", true)]
    [InlineData("2002:a00:1::", true)]
    [InlineData("2606:4700::1111", false)]
    public void Private_addresses_are_recognised(string ip, bool inner) => Assert.Equal(inner, Outbound.Private(System.Net.IPAddress.Parse(ip)));

    // ---- bakım zamanları
    private static Silence Quiet(bool weekly = false, string[]? rules = null, string? project = null, string[]? services = null, int[]? days = null, int start = 0, int minutes = 60) => new("s", "Update", true, rules ?? [], project, services ?? [], weekly, weekly ? null : Utc("2026-12-01 10:00"), weekly ? null : Utc("2026-12-01 12:00"), days ?? [], start, minutes, "UTC");

    [Fact]
    public void One_time_maintenance_ends()
    {
        Assert.Null(Quiet().Until(Utc("2026-12-01 09:59")));
        Assert.Equal(Utc("2026-12-01 12:00"), Quiet().Until(Utc("2026-12-01 10:00")));
        Assert.Null(Quiet().Until(Utc("2026-12-01 12:00")));
        Assert.Null((Quiet() with { Enabled = false }).Until(Utc("2026-12-01 11:00")));
    }

    [Fact]
    public void Weekly_maintenance_may_pass_midnight()
    {
        var s = Quiet(weekly: true, days: [0], start: 23 * 60, minutes: 120); // pazar 23:00 - pazartesi 01:00
        Assert.Null(s.Until(Utc("2026-12-06 22:59")));
        Assert.Equal(Utc("2026-12-07 01:00"), s.Until(Utc("2026-12-06 23:00")));
        Assert.Equal(Utc("2026-12-07 01:00"), s.Until(Utc("2026-12-07 00:59")));
        Assert.Null(s.Until(Utc("2026-12-07 01:00")));
        Assert.Null(s.Until(Utc("2026-12-07 23:30")));
    }

    [Fact]
    public void Maintenance_covers_only_what_was_chosen()
    {
        Rule rule = JsonSerializer.Deserialize<Rule>("""{"Id":"r1","Name":"x","Kind":"above","Channels":[]}""")!, system = rule with { Id = "server", Kind = "system" };
        NoticeData shop = new("x", "above", "pay-api", Project: "shop"), other = shop with { Project = "blog" };
        Assert.True(Quiet().Covers(rule, shop) && Quiet().Covers(system, new("x", "system")));
        Assert.True(Quiet(rules: ["r1"]).Covers(rule, shop) && !Quiet(rules: ["r2"]).Covers(rule, shop));
        Assert.True(Quiet(project: "shop", services: ["pay-*"]).Covers(rule, shop));
        Assert.False(Quiet(project: "shop", services: ["web"]).Covers(rule, shop) || Quiet(project: "shop").Covers(rule, other) || Quiet(project: "shop").Covers(system, new("x", "system")));
    }

    // ---- özetler
    [Fact]
    public void Report_is_due_at_local_time()
    {
        var z = TimeZoneInfo.CreateCustomTimeZone("t", TimeSpan.FromHours(3), "t", "t");
        var daily = new Report("1", "x", true, false, 0, 9 * 60, "UTC", null, [], "", [], "", default);
        Assert.Equal(Utc("2026-12-01 06:00"), daily.Slot(Utc("2026-12-01 06:00"), z, 0));
        Assert.Equal(Utc("2026-11-30 06:00"), daily.Slot(Utc("2026-12-01 05:59"), z, 0));
        var weekly = daily with { Weekly = true, Day = 1 };
        Assert.Equal(Utc("2026-11-30 06:00"), weekly.Slot(Utc("2026-12-06 23:00"), z, 0));
        Assert.Equal(Utc("2026-12-07 06:00"), weekly.Slot(Utc("2026-12-06 23:00"), z, 1));
    }

    [Theory]
    [InlineData(150, 100, "en", "50% more than before")]
    [InlineData(50, 100, "tr", "öncekinden %50 az")]
    [InlineData(5, 0, "en", "nothing in the period before")]
    [InlineData(100, 100, "fr", "stable par rapport à la période précédente")]
    public void Change_is_told_in_words(double now, double before, string language, string text) => Assert.Equal(text, Reports.Change(now, before, language));

    [Fact]
    public void Report_mail_escapes_log_text()
    {
        var o = Reports.Message("Week", "en", new("Weekly report: Week", "a – b", [new("Errors", "1,200", "")], [new("New errors", [new("<img src=x onerror=alert(1)>", "3", "shop", "https://logs.example.com/p/1")], "None"), new("Slowest", [], "Nothing measured")], ""));
        Assert.DoesNotContain("<img", o.Html);
        Assert.Contains("&lt;img", o.Html);
        Assert.Contains("Nothing measured", o.Lines);
        Assert.Contains(o.Lines, l => l.Contains("3 · <img"));
    }

    // ---- iş takip araçları
    private static Tracker Tr(string kind, string url = "", string project = "acme/shop", string user = "", string type = "Bug") => new("t", kind, "T", true, url, project, "", user, type, ["bug", "from logs"], true);

    [Fact]
    public async Task Each_tracker_gets_its_own_request()
    {
        var hub = TrackerClient.NewIssue(Tr("github"), "tok", "Title", "Body");
        Assert.Equal("https://api.github.com/repos/acme/shop/issues", hub.RequestUri!.ToString());
        Assert.Equal("Bearer tok", hub.Headers.Authorization!.ToString());
        Assert.Equal("https://git.example.com/api/v3/repos/acme/shop/issues", TrackerClient.NewIssue(Tr("github", "https://git.example.com"), "tok", "T", "B").RequestUri!.ToString());
        var lab = TrackerClient.NewIssue(Tr("gitlab"), "tok", "Title", "Body");
        Assert.Equal("https://gitlab.com/api/v4/projects/acme%2Fshop/issues", lab.RequestUri!.AbsoluteUri);
        Assert.Equal("tok", lab.Headers.GetValues("PRIVATE-TOKEN").Single());
        var jira = TrackerClient.NewIssue(Tr("jira", "https://acme.atlassian.net", "SHOP", "a@example.com"), "tok", "Title", "Body");
        Assert.StartsWith("Basic ", jira.Headers.Authorization!.ToString());
        Assert.Equal("from-logs", (await Body(jira)).GetProperty("fields").GetProperty("labels")[1].GetString());
        Assert.Equal("Bearer tok", TrackerClient.NewIssue(Tr("jira", "https://jira.example.com", "SHOP"), "tok", "T", "B").Headers.Authorization!.ToString());
        var azure = TrackerClient.NewIssue(Tr("azure", "https://dev.azure.com/acme", "My Shop"), "tok", "Title", "Body");
        Assert.Equal("https://dev.azure.com/acme/My%20Shop/_apis/wit/workitems/$Bug?api-version=6.0", azure.RequestUri!.AbsoluteUri);
        Assert.Equal("application/json-patch+json", azure.Content!.Headers.ContentType!.MediaType);
        Assert.Equal("/fields/Microsoft.VSTS.TCM.ReproSteps", (await Body(azure))[1].GetProperty("path").GetString());
    }

    [Fact]
    public void Description_is_written_in_the_trackers_own_markup()
    {
        const string body = "**Service:** shop\nhttps://logs.example.com/patterns/1\n\n```\nat <T> {noformat} **x**\n```";
        Assert.Equal(body, TrackerClient.Format(body, "github"));
        var jira = TrackerClient.Format(body, "jira");
        Assert.StartsWith("*Service:* shop", jira);
        Assert.Equal(2, jira.Split("{noformat}").Length - 1);
        Assert.Contains("**x**", jira);
        var html = TrackerClient.Format(body, "azure");
        Assert.Contains("<b>Service:</b> shop", html);
        Assert.Contains("<a href=\"https://logs.example.com/patterns/1\">", html);
        Assert.Contains("at &lt;T&gt;", html);
    }

    [Theory]
    [InlineData("github", """{"state":"closed"}""", true)]
    [InlineData("gitlab", """{"state":"opened"}""", false)]
    [InlineData("jira", """{"fields":{"status":{"name":"Bitti","statusCategory":{"key":"done"}}}}""", true)]
    [InlineData("jira", """{"fields":{"status":{"statusCategory":{"key":"indeterminate"}}}}""", false)]
    [InlineData("azure", """{"fields":{"System.State":"Active"}}""", false)]
    [InlineData("azure", """{"fields":{"System.State":"Fertig","Microsoft.VSTS.Common.ClosedDate":"2026-12-01T00:00:00Z"}}""", true)]
    public void Closed_issues_are_recognised(string kind, string answer, bool closed) => Assert.Equal(closed, TrackerClient.IsClosed(kind, JsonSerializer.Deserialize<JsonElement>(answer)));

    [Theory]
    [InlineData("github", "acme", "notify_repo_github")]
    [InlineData("github", "acme/shop/../x", "notify_repo_github")]
    [InlineData("gitlab", "shop", "notify_repo_gitlab")]
    [InlineData("jira", "my shop", "notify_repo_jira")]
    [InlineData("azure", "a/b", "notify_repo_azure")]
    public void Wrong_projects_are_refused(string kind, string project, string error) => Assert.Equal(error, Assert.Throws<ArgumentException>(() => TrackerClient.CheckedProject(kind, project)).Message);

    [Fact]
    public void Tracker_errors_are_readable() => Assert.Equal("Validation Failed; title: is too long", TrackerClient.Reason(JsonSerializer.Deserialize<JsonElement>("""{"message":"Validation Failed","errors":[{"field":"title","message":"is too long"}]}""")));

    [Fact]
    public void Draft_has_what_a_developer_needs()
    {
        var row = JsonSerializer.Deserialize<JsonElement>("""{"env":"prod","template":"Coupon {Code} failed","exception_type":"InvalidOperationException","total":"1200","first_seen":"2026-12-01 10:00:00.000","last_seen":"2026-12-02 11:30:00.000","first_version":"1.4.0","source_file":"Coupon.cs","source_line":12,"source_function":"Apply"}""");
        var log = JsonSerializer.Deserialize<JsonElement>("""{"version":"1.5.0","exception":"InvalidOperationException: x\n ``` at Coupon.Apply()","message":"m"}""");
        var d = JsonSerializer.SerializeToElement(TrackerDesk.Compose(En, "shop", "checkout", [row], log, 7));
        var body = d.GetProperty("body").GetString()!;
        Assert.Equal("[checkout] InvalidOperationException: Coupon {Code} failed", d.GetProperty("title").GetString());
        foreach (var part in (string[])["checkout (prod)", "1200", "2026-12-01 10:00 UTC (1.4.0)", "2026-12-02 11:30 UTC (1.5.0)", "Coupon.cs:12 Apply", "https://logs.example.com/patterns/7?project=shop", "at Coupon.Apply()"]) Assert.Contains(part, body);
        Assert.Equal(4, body.Split("```").Length - 1);
    }
}
