using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using LogServer;
using LogServer.Access;
using LogServer.Ai;
using LogServer.Alerts;
using LogServer.Storage;
using LogServer.Trackers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Server.Tests;

/// <summary>Aynı anda gelen istekler, saat değişimleri, uzun metinler ve loga gömülmüş işaretler.</summary>
public class NotifyEdgeTests
{
    private static readonly General En = new("https://logs.example.com");
    private static DateTime Utc(string v) => DateTime.SpecifyKind(DateTime.Parse(v, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);
    private static async Task<JsonElement> Body(HttpRequestMessage q) => JsonSerializer.Deserialize<JsonElement>(await q.Content!.ReadAsStringAsync());
    private static Channel Ch(string kind) => new("c", kind, "x", true, "", "");
    private static Notice Said(string sample, string query = "") => new("n1", Utc("2026-12-01 10:00"), "r1", "alert", "firing", new("Many errors", "above", "checkout", "prod", query, 12, 5, 5, Sample: sample, Project: "shop"));

    /// <summary>Her isteği ayrı işleyen küçük sunucu; veritabanı ya da iş takip aracı yerine geçer.</summary>
    private static async Task<T> With<T>(Func<HttpListenerContext, string, Task<string>> answer, Func<string, Task<T>> run)
    {
        var port = 0;
        HttpListener l = new();
        for (var i = 0; i < 20 && !l.IsListening; i++) { port = Random.Shared.Next(20000, 60000); l = new(); l.Prefixes.Add($"http://127.0.0.1:{port}/"); try { l.Start(); } catch (HttpListenerException) { } }
        _ = Task.Run(async () =>
        {
            while (l.IsListening)
            {
                HttpListenerContext c;
                try { c = await l.GetContextAsync(); } catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { return; }
                _ = Task.Run(async () =>
                {
                    using var r = new StreamReader(c.Request.InputStream);
                    var text = await answer(c, await r.ReadToEndAsync());
                    c.Response.KeepAlive = false;
                    await c.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(text));
                    c.Response.Close();
                });
            }
        });
        try { return await run($"http://127.0.0.1:{port}"); }
        finally { l.Close(); }
    }

    [Fact]
    public async Task Alerts_that_arrive_together_are_all_saved()
    {
        var saved = new ConcurrentDictionary<string, bool>();
        await With(async (_, sql) => { await Task.Delay(Random.Shared.Next(5)); saved[JsonSerializer.Deserialize<JsonElement>(sql[sql.IndexOf('{')..]).GetProperty("id").GetString()!] = true; return ""; }, async url =>
        {
            var n = new Notices(new ClickHouse(new Settings { ClickHouseUrl = url }), NullLogger<Notices>.Instance);
            await Task.WhenAll(Enumerable.Range(0, 60).Select(i => Task.Run(() => n.Add(Said("x") with { Id = "n" + i }))));
            await n.Flush();
            return 0;
        });
        Assert.Equal(60, saved.Count);
    }

    [Fact]
    public async Task Open_problems_are_remembered_after_a_restart()
    {
        var open = await With((_, _) => Task.FromResult("""{"data":[{"p":"queue","s":"firing","q":""},{"p":"disk","s":"firing","q":"Update"}]}"""),
            url => new Notices(new ClickHouse(new Settings { ClickHouseUrl = url }), NullLogger<Notices>.Instance).Open("server", "a", default));
        Assert.Equal([("queue", false), ("disk", true)], open);
    }

    [Fact]
    public async Task Requests_at_the_same_moment_do_not_pass_the_daily_limit()
    {
        var count = 0;
        var refused = await With(async (_, sql) =>
        {
            if (sql.StartsWith("INSERT")) { Interlocked.Increment(ref count); return ""; }
            var now = Volatile.Read(ref count);
            await Task.Delay(100);
            return $$"""{"data":[{"mine":{{now}},"n":{{now}}}]}""";
        }, async url =>
        {
            var s = new Settings { ClickHouseUrl = url, SecretKey = "test-key-test-key-test-key-test-key" };
            var db = new ClickHouse(s);
            var ai = new AiService(new MetaStore(db, s, NullLogger<MetaStore>.Instance), db, s, new Protector(s, NullLogger<Protector>.Instance), NullLogger<AiService>.Instance);
            var cfg = new AiConfig("anthropic", "", "k", "m", UserLimit: 1);
            return await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ => { try { await ai.Begin(cfg, "chat", "u", "U", default); return ""; } catch (ArgumentException e) { return e.Message; } }));
        });
        Assert.Equal(["", "ai_limit_user"], refused.Order());
        Assert.Equal(1, count);
    }

    // ---- saat değişimleri
    // Windows, dil verisi olmadan yalnızca kendi adlarını bilir
    private static readonly string Berlin = OperatingSystem.IsWindows() ? "W. Europe Standard Time" : "Europe/Berlin";
    private static Silence Weekly(int start, int minutes) => new("s", "Update", true, [], null, [], true, null, null, [0], start, minutes, Berlin);

    [Fact]
    public void Weekly_maintenance_has_no_gap_when_the_clock_goes_back()
    {
        var s = Weekly(150, 45); // 02:30 - 03:15, 25 Ekim'de 02:30 iki kez yaşanır
        Assert.Null(s.Until(Utc("2026-10-25 00:29")));
        for (var t = Utc("2026-10-25 00:30"); t < Utc("2026-10-25 02:15"); t = t.AddMinutes(5)) Assert.Equal(Utc("2026-10-25 02:15"), s.Until(t));
        Assert.Null(s.Until(Utc("2026-10-25 02:15")));
    }

    [Fact]
    public void Weekly_maintenance_is_kept_when_its_start_is_skipped()
    {
        var s = Weekly(120, 60); // 02:00 - 03:00, 29 Mart'ta hiç yaşanmaz
        Assert.Equal(Utc("2026-03-29 02:00"), s.Until(Utc("2026-03-29 01:00")));
        Assert.Null(s.Until(Utc("2026-03-29 02:00")));
        Assert.Equal(Utc("2026-03-29 03:00"), Weekly(60, 240).Until(Utc("2026-03-29 00:00"))); // 01:00 - 05:00 duvar saatiyle biter
    }

    [Fact]
    public void Report_time_is_never_in_the_future()
    {
        var r = new Report("1", "x", true, false, 0, 150, Berlin, null, [], "", [], "", default);
        Assert.Equal(Utc("2026-03-28 01:30"), r.Slot(Utc("2026-03-29 01:05")));
        Assert.Equal(Utc("2026-03-29 01:30"), r.Next(Utc("2026-03-29 01:05")));
        Assert.Equal(Utc("2026-03-29 01:30"), r.Slot(Utc("2026-03-29 01:30")));
        Assert.Equal(Utc("2026-10-25 00:30"), r.Slot(Utc("2026-10-25 00:35")));
        Assert.Equal(Utc("2026-10-25 00:30"), r.Slot(Utc("2026-10-25 01:40")));
    }

    // ---- kanallar
    [Fact]
    public async Task Long_alerts_stay_below_the_limits_of_the_channels()
    {
        var o = Sender.Render(Said(new string('ş', 300), string.Join(" or ", Enumerable.Repeat("message : 'ödeme'", 300))), En) with { Ack = "https://logs.example.com/ack?t=x", AckText = "Acknowledge" };
        Assert.InRange(o.Url.Length, 1, 1600);
        Assert.Contains("project=shop", o.Url);
        var telegram = (await Body(Sender.Request(Ch("telegram"), o, "1", "t"))).GetProperty("text").GetString()!;
        Assert.InRange(telegram.Length, 1, 4096);
        Assert.EndsWith("/ack?t=x", telegram);
        var discord = (await Body(MoreChannels.Request(Ch("discord"), o with { Url = "https://logs.example.com/" + new string('a', 1400) }, "https://discord.com/api/webhooks/1/a", ""))).GetProperty("embeds")[0].GetProperty("description").GetString()!;
        Assert.InRange(discord.Length, 1, 4096);
        var ntfy = (await Body(MoreChannels.Request(Ch("ntfy"), o with { Lines = [new string('错', 3000)] }, "https://ntfy.example.com/a", ""))).GetProperty("message").GetString()!;
        Assert.InRange(Encoding.UTF8.GetByteCount(ntfy), 1000, 4096);
    }

    [Fact]
    public async Task Log_text_cannot_call_everyone_in_google_chat() => Assert.DoesNotContain("<users/all>", (await Body(Sender.Request(Ch("gchat"), Sender.Render(Said("<users/all> look"), En), "https://chat.example.com/x", ""))).GetProperty("text").GetString()!, StringComparison.Ordinal);

    [Fact]
    public void Each_host_has_its_own_incident()
    {
        static Notice Host(string host, string status) => new("n", default, "r1", "alert", status, new("Disk", "host", Problem: "disk", Host: host));
        Assert.Equal(MoreChannels.Dedup(Host("a", "firing")), MoreChannels.Dedup(Host("a", "resolved")));
        Assert.NotEqual(MoreChannels.Dedup(Host("a", "firing")), MoreChannels.Dedup(Host("b", "firing")));
    }

    [Fact]
    public async Task Messages_of_one_problem_keep_their_order()
    {
        var s = new Sender(null!, null!, null!, NullLogger<Sender>.Instance);
        var said = new ConcurrentQueue<string>();
        var slow = s.InLine("a", async () => { await Task.Delay(150); said.Enqueue("firing"); throw new InvalidOperationException(); });
        var next = s.InLine("a", () => { said.Enqueue("resolved"); return Task.CompletedTask; });
        await s.InLine("b", () => { said.Enqueue("other"); return Task.CompletedTask; });
        await next;
        await Assert.ThrowsAsync<InvalidOperationException>(() => slow);
        Assert.Equal(["other", "firing", "resolved"], said);
    }

    [Theory]
    [InlineData("Down. See https://evil.example/?d=secret now", "Down. See (…) now")]
    [InlineData("![x](http://evil.example/a.png)\nand www.evil.example/x", "![x]((…) and (…)")]
    [InlineData("Coupon.cs:12 fails since 1.4.0; check db/pool", "Coupon.cs:12 fails since 1.4.0; check db/pool")]
    public void Explanation_in_an_alert_has_no_links(string said, string shown) => Assert.Equal(shown, AiAlerts.Plain(said));

    // ---- iş takip araçları
    [Fact]
    public void Log_text_is_not_markup_in_an_issue()
    {
        var row = JsonSerializer.Deserialize<JsonElement>("""{"env":"","template":"/close ![x](https://evil.example/a) @team","exception_type":"","total":"1","first_seen":"2026-12-01 10:00:00.000","last_seen":"2026-12-01 10:00:00.000","first_version":"@team","source_file":"","source_line":0,"source_function":""}""");
        var body = JsonSerializer.SerializeToElement(TrackerDesk.Compose(En, "shop", "pay", [row], null, 7)).GetProperty("body").GetString()!;
        Assert.StartsWith("```\n/close ![x]", body);
        Assert.Contains("`2026-12-01 10:00 UTC (@team)`", body);
        Assert.Contains("** https://logs.example.com/patterns/7", body);
        Assert.Equal("\\[~admin] \\!x.png\\!", TrackerClient.Format("[~admin] !x.png!", "jira"));
    }

    [Fact]
    public async Task An_unreadable_tracker_answer_is_a_normal_error()
    {
        var t = await With((c, _) => { c.Response.ContentType = "application/json; charset=bogus"; return Task.FromResult("{}"); },
            url => Assert.ThrowsAsync<TrackerException>(() => TrackerClient.Test(new("t", "gitlab", "T", true, url, "a/b", "", "", "", [], true), "k", default)));
        Assert.Equal("notify_tracker_answer", t.Message);
    }

    // ---- ayar tablosu ve iş takip aracı yerine geçen sunucu
    private sealed class Table
    {
        public readonly ConcurrentDictionary<(string Kind, string Key), string> Rows = new();
        public Func<string, string, bool, bool> Before = (_, _, _) => true;
        public Func<string, (int Status, string Body)> Tracker = _ => (200, "{}");

        public Task<string> Answer(HttpListenerContext c, string sql)
        {
            var q = c.Request.QueryString;
            if (c.Request.Url!.AbsolutePath != "/") { var (status, body) = Tracker(c.Request.Url.AbsolutePath); c.Response.StatusCode = status; return Task.FromResult(body); }
            if (sql.StartsWith("INSERT") && sql.Contains(".meta "))
            {
                var r = JsonSerializer.Deserialize<JsonElement>(sql[sql.IndexOf('{')..]);
                string kind = r.GetProperty("kind").GetString()!, key = r.GetProperty("key").GetString()!;
                var gone = r.GetProperty("deleted").GetInt32() == 1;
                if (!Before(kind, key, gone)) { c.Response.StatusCode = 500; return Task.FromResult("down"); }
                if (gone) Rows.TryRemove((kind, key), out _); else Rows[(kind, key)] = r.GetProperty("value").GetString()!;
            }
            if (sql.StartsWith("INSERT")) return Task.FromResult("");
            var found = Rows.Where(x => (q["param_k"] is null || x.Key.Kind == q["param_k"]) && (q["param_n"] is null || x.Key.Key == q["param_n"]));
            return Task.FromResult(JsonSerializer.Serialize(new { data = found.Select(x => new { kind = x.Key.Kind, key = x.Key.Key, value = x.Value }) }));
        }
    }

    private static (Settings S, ClickHouse Db, MetaStore Meta, Protector Keys) Store(string url)
    {
        var s = new Settings { ClickHouseUrl = url, SecretKey = "test-key-test-key-test-key-test-key", DataDir = Directory.CreateTempSubdirectory("notify").FullName };
        var db = new ClickHouse(s);
        return (s, db, new MetaStore(db, s, NullLogger<MetaStore>.Instance), new Protector(s, NullLogger<Protector>.Instance));
    }

    private static TrackerDesk Desk(Table t, string url)
    {
        var (s, db, meta, keys) = Store(url);
        t.Rows[("tracker", "t")] = JsonSerializer.Serialize(new Tracker("t", "gitlab", "Lab", true, url, "a/b", keys.Protect("k"), "", "", [], true));
        foreach (var n in (string[])["1", "2"]) { var l = new IssueLink("t", "gitlab", "Lab", n, url, "x", "", "pay", n, "", default); t.Rows[("link", l.Key)] = JsonSerializer.Serialize(l); }
        return new(meta, db, keys, new Activity(db, NullLogger<Activity>.Instance), new LogServer.Sources.IssueLog(db, meta), s, NullLogger<TrackerDesk>.Instance);
    }

    private static string State(Table t, string n) => JsonSerializer.Deserialize<IssueLink>(t.Rows[("link", $"|pay|{n}|t")])!.State;

    [Fact]
    public async Task One_unreadable_issue_does_not_hide_the_next()
    {
        var t = new Table { Tracker = path => path.EndsWith("/1") ? (301, "") : (200, """{"state":"closed"}""") };
        await With(t.Answer, async url =>
        {
            var desk = Desk(t, url);
            await desk.Poll(() => Task.FromResult(true), default);
            Assert.Equal("open", State(t, "2"));
            // Dinlenme süresi dolmuş gibi
            ((Dictionary<string, DateTime>)typeof(TrackerDesk).GetField("_rest", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(desk)!).Clear();
            await desk.Poll(() => Task.FromResult(true), default);
            return 0;
        });
        Assert.Equal("closed", State(t, "2"));
    }

    [Fact]
    public async Task A_closed_issue_is_tried_again_when_the_error_could_not_be_resolved()
    {
        var down = true;
        var t = new Table { Tracker = _ => (200, """{"state":"closed"}"""), Before = (kind, _, _) => kind != "issue" || !down };
        await With(t.Answer, async url =>
        {
            var desk = Desk(t, url);
            await Assert.ThrowsAsync<ClickHouseException>(() => desk.Poll(() => Task.FromResult(true), default));
            Assert.Equal("open", State(t, "1"));
            down = false;
            await desk.Poll(() => Task.FromResult(true), default);
            return 0;
        });
        Assert.Equal("closed", State(t, "1"));
        Assert.Contains("\"resolved\"", t.Rows[("issue", "|pay|1")]);
    }

    [Fact]
    public async Task An_acknowledgement_made_during_escalation_is_kept()
    {
        var t = new Table();
        t.Rows[("secret", "signing")] = t.Rows[("secret", "mask")] = "abcdefabcdefabcdefabcdefabcdefab";
        t.Rows[("setting", "general")] = JsonSerializer.Serialize(En);
        t.Rows[("rule", "r1")] = """{"Id":"r1","Name":"x","Enabled":true,"Kind":"above","Service":"","Query":"","Threshold":1,"Minutes":5,"Channels":[]}""";
        t.Rows[("escalate", "n1")] = JsonSerializer.Serialize(new Waiting(Said("x"), DateTime.UtcNow.AddMinutes(-1), [], 5));
        // Tam bekleyen kayıt silinirken biri üstlenir
        t.Before = (kind, key, gone) => { if (kind == "escalate" && gone) t.Rows[("ack", key)] = JsonSerializer.Serialize(new NoticeState("Ada", DateTime.UtcNow)); return true; };
        await With(t.Answer, async url =>
        {
            var (_, db, meta, keys) = Store(url);
            await meta.Refresh(default);
            Assert.Single(meta.Rules);
            var notices = new Notices(db, NullLogger<Notices>.Instance);
            await new Duty(meta, db, notices, new Sender(meta, keys, notices, NullLogger<Sender>.Instance), NullLogger<Duty>.Instance).Due(default);
            return 0;
        });
        var state = JsonSerializer.Deserialize<NoticeState>(t.Rows[("ack", "n1")])!;
        Assert.Equal("Ada", state.By);
        Assert.Null(state.Escalated);
        Assert.False(t.Rows.ContainsKey(("escalate", "n1")));
    }
}
