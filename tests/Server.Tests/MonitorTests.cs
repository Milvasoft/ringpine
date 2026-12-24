using System.Net;
using System.Net.Sockets;
using System.Text;
using LogServer.Alerts;
using LogServer.Monitors;
using LogServer.Query;

namespace Server.Tests;

public class MonitorTests
{
    private static DateTime U(string s) => DateTime.Parse(s, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);

    /// <summary>Orta Avrupa kuralı: martın son pazarı 02:00'de ileri, ekimin son pazarı 03:00'te geri. Makinede saat dilimi listesi olmasa da çalışır.</summary>
    private static readonly TimeZoneInfo Cet = TimeZoneInfo.CreateCustomTimeZone("cet", TimeSpan.FromHours(1), "cet", "cet", "cest",
        [TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 5, DayOfWeek.Sunday), TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 3, 0, 0), 10, 5, DayOfWeek.Sunday))]);

    [Theory]
    [InlineData("0 3 * * *", "2026-05-10 02:59", "2026-05-10 03:00")]
    [InlineData("0 3 * * *", "2026-05-10 03:00", "2026-05-11 03:00")]
    [InlineData("*/15 * * * *", "2026-05-10 10:07", "2026-05-10 10:15")]
    [InlineData("5-10/5,50 8 * * *", "2026-05-10 08:06", "2026-05-10 08:10")]
    [InlineData("0 9 * * MON-FRI", "2026-05-08 10:00", "2026-05-11 09:00")]
    [InlineData("0 0 * * 7", "2026-05-06 00:00", "2026-05-10 00:00")]
    [InlineData("0 0 29 2 *", "2026-03-01 00:00", "2028-02-29 00:00")]
    [InlineData("0 0 13 * FRI", "2026-05-10 00:00", "2026-05-13 00:00")] // gün alanlarının ikisi de verilmişse biri yeter
    [InlineData("@hourly", "2026-05-10 10:07", "2026-05-10 11:00")]
    [InlineData("0 12 1 JAN *", "2026-05-10 00:00", "2027-01-01 12:00")]
    public void Cron_finds_the_next_time(string text, string from, string next) => Assert.Equal(U(next), Cron.Parse(text).Next(U(from), TimeZoneInfo.Utc));

    [Theory]
    [InlineData("")]
    [InlineData("* * * *")]
    [InlineData("60 * * * *")]
    [InlineData("* 24 * * *")]
    [InlineData("* * 0 * *")]
    [InlineData("10-5 * * * *")]
    [InlineData("*/0 * * * *")]
    [InlineData("a * * * *")]
    [InlineData("1,,2 * * * *")]
    [InlineData("@never")]
    public void Cron_refuses_what_it_does_not_understand(string text) => Assert.Equal("cron_invalid", Assert.Throws<ArgumentException>(() => Cron.Parse(text)).Message);

    [Fact]
    public void Cron_follows_the_time_zone_and_its_clock_changes()
    {
        var c = Cron.Parse("30 2 * * *");
        Assert.Equal(U("2026-01-10 01:30"), c.Next(U("2026-01-10 00:00"), Cet));
        Assert.Equal(U("2026-07-10 00:30"), c.Next(U("2026-07-09 12:00"), Cet));
        // 29 Mart'ta 02:30 yoktur: iş kaybolmaz ve aynı gün iki kez beklenmez
        var skipped = c.Next(U("2026-03-28 12:00"), Cet)!.Value;
        Assert.InRange(skipped, U("2026-03-29 00:30"), U("2026-03-30 00:30"));
        Assert.Equal(U("2026-03-30 00:30"), c.Next(skipped > U("2026-03-29 02:00") ? U("2026-03-29 02:00") : skipped, Cet));
        // 25 Ekim'de 02:30 iki kez yaşanır; bir kez beklenir
        var twice = c.Next(U("2026-10-24 12:00"), Cet)!.Value;
        Assert.Equal(U("2026-10-26 01:30"), c.Next(twice, Cet));
        Assert.Null(Cron.Parse("0 0 31 2 *").Next(U("2026-01-01 00:00"), TimeZoneInfo.Utc));
        Assert.Equal("zone_invalid", Assert.Throws<ArgumentException>(() => Cron.Zone("Mars/Base")).Message);
    }

    private static Watch Job(int every = 60, int grace = 10, int maxRun = 0, string cron = "") => new("j", "Job", "heartbeat", true, "", "", "", [], U("2026-05-10 00:00"), Schedule: new(every, cron, "", grace, maxRun));
    private static Beat Done(string at, bool ok = true) => new(null, U(at), ok, ok ? 0 : 3, "");

    [Fact]
    public void Jobs_are_missing_only_after_the_grace_period()
    {
        var w = Job();
        Assert.Equal("waiting", Beats.Evaluate(w, default, U("2026-06-01 00:00")).State);
        Assert.Equal("ok", Beats.Evaluate(w, Done("2026-05-10 10:00"), U("2026-05-10 10:59")).State);
        Assert.Equal("late", Beats.Evaluate(w, Done("2026-05-10 10:00"), U("2026-05-10 11:05")).State);
        var x = Beats.Evaluate(w, Done("2026-05-10 10:00"), U("2026-05-10 11:11"));
        Assert.Equal(("missing", true, U("2026-05-10 11:00")), (x.State, x.Bad, x.At));
        Assert.Equal("paused", Beats.Evaluate(w with { Enabled = false }, Done("2026-05-10 10:00"), U("2026-05-12 11:11")).State);
        // Yeniden açılan işin eski sessizliği sayılmaz
        Assert.Equal("ok", Beats.Evaluate(w with { Since = U("2026-05-12 11:00") }, Done("2026-05-10 10:00"), U("2026-05-12 11:11")).State);
    }

    [Fact]
    public void Jobs_fail_run_too_long_and_recover()
    {
        Assert.Equal("failed", Beats.Evaluate(Job(), Done("2026-05-10 10:00", ok: false), U("2026-05-10 10:01")).State);
        var on = Done("2026-05-10 10:00").With("start", U("2026-05-10 11:00"), 0, "");
        Assert.Equal("running", Beats.Evaluate(Job(maxRun: 30), on, U("2026-05-10 11:29")).State);
        Assert.Equal("long", Beats.Evaluate(Job(maxRun: 30), on, U("2026-05-10 11:31")).State);
        Assert.Equal("ok", Beats.Evaluate(Job(maxRun: 30), on.With("ok", U("2026-05-10 11:40"), 0, ""), U("2026-05-10 11:41")).State);
        Assert.Equal("missing", Beats.Evaluate(Job(cron: "0 3 * * *"), Done("2026-05-10 03:02"), U("2026-05-11 03:11")).State);
        // Zamanından birkaç saniye önce gelen haber o çalışmanın haberidir
        Assert.Equal("ok", Beats.Evaluate(Job(cron: "0 3 * * *"), Done("2026-05-10 02:59:50"), U("2026-05-10 03:11")).State);
    }

    [Fact]
    public void Calls_are_paired_into_runs()
    {
        var r = Beats.Runs([(U("2026-05-10 01:00"), "start", 0, ""), (U("2026-05-10 01:05"), "ok", 0, "done"), (U("2026-05-10 02:00"), "start", 0, ""), (U("2026-05-10 03:00"), "start", 0, ""), (U("2026-05-10 03:01"), "fail", 2, "disk full"), (U("2026-05-10 04:00"), "ok", 0, ""), (U("2026-05-10 05:00"), "start", 0, "")]);
        Assert.Equal(["running", "ok", "fail", "unfinished", "ok"], r.Select(x => x.Status));
        Assert.Equal(300_000, r[^1].Ms);
        Assert.Equal((2, "disk full"), (r[2].Code, r[2].Text));
        Assert.Null(r[1].Ms);
    }

    [Theory]
    [InlineData("169.254.169.254", true)]
    [InlineData("::ffff:169.254.169.254", true)]
    [InlineData("64:ff9b::a9fe:a9fe", true)]
    [InlineData("2002:a9fe:a9fe::1", true)]
    [InlineData("::169.254.169.254", true)]
    [InlineData("fd00:ec2::254", true)]
    [InlineData("100.100.100.200", true)]
    [InlineData("168.63.129.16", true)]
    [InlineData("0.0.0.0", true)]
    [InlineData("224.0.0.1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("192.168.5.6", false)]
    [InlineData("fd12:3456::1", false)]
    [InlineData("93.184.216.34", false)]
    public void Cloud_metadata_addresses_are_never_called(string ip, bool forbidden) => Assert.Equal(forbidden, Checker.Forbidden(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("200-299, 401", 401, true)]
    [InlineData("200-299, 401", 404, false)]
    [InlineData("204", 200, false)]
    public void Expected_codes(string ranges, int code, bool ok) => Assert.Equal(ok, Checker.Expected(ranges, code));

    [Fact]
    public void Addresses_are_checked_before_saving()
    {
        foreach (var bad in new[] { "", "ftp://example.com", "file:///etc/passwd", "example.com", "http://user:pw@example.com/" }) Assert.Equal("target_invalid", Assert.Throws<ArgumentException>(() => Checker.Url(bad)).Message);
        foreach (var bad in new[] { "", "db", "db:0", "db:70000", "a b:1", "::1:80" }) Assert.Equal("target_invalid", Assert.Throws<ArgumentException>(() => Checker.HostPort(bad)).Message);
        Assert.Equal(("::1", 5432), Checker.HostPort("[::1]:5432"));
        Assert.Equal(("db.internal", 5432), Checker.HostPort(" db.internal:5432 "));
        foreach (var bad in new[] { "", "20", "299-200", "abc", "200-299-300" }) Assert.Equal("expect_invalid", Assert.Throws<ArgumentException>(() => Checker.Codes(bad)).Message);
    }

    /// <summary>Verilen cevapları sırayla döndüren küçük sunucu.</summary>
    private static (int Port, TcpListener L) Serve(Func<string, string> answer)
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using var c = await l.AcceptTcpClientAsync();
                    var s = c.GetStream();
                    var buf = new byte[8192];
                    var n = await s.ReadAsync(buf);
                    if (n == 0) continue;
                    var body = answer(Encoding.ASCII.GetString(buf, 0, n).Split(' ')[1]);
                    if (body.Length > 0) await s.WriteAsync(Encoding.UTF8.GetBytes(body)); else await Task.Delay(3000);
                }
            }
            catch { /* deneme bitti */ }
        });
        return (((IPEndPoint)l.LocalEndpoint).Port, l);
    }

    private static string Answer(int code, string body, string extra = "") => $"HTTP/1.1 {code} X\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n{extra}\r\n{body}";

    [Fact]
    public async Task Checks_a_server_and_names_the_reason()
    {
        var (port, l) = Serve(p => p switch
        {
            "/ok" => Answer(200, new string('x', 20000) + "all systems go"),
            "/move" => Answer(302, "", "Location: /ok\r\n"),
            "/loop" => Answer(302, "", "Location: /loop\r\n"),
            "/meta" => Answer(302, "", "Location: http://169.254.169.254/latest/\r\n"),
            "/file" => Answer(302, "", "Location: file:///etc/passwd\r\n"),
            "/slow" => "",
            _ => Answer(500, "broken"),
        });
        using var _ = l;
        Task<Outcome> Run(string path, string contains = "", string expect = "200-299", int timeout = 5) => Checker.Run("http", new($"http://127.0.0.1:{port}{path}", Expect: expect, Contains: contains, Timeout: timeout), default);
        Assert.True((await Run("/ok", "all systems go")).Up);
        Assert.Equal("text_missing", (await Run("/ok", "All systems")).Error);
        Assert.Equal(200, (await Run("/move")).Code);
        Assert.True((await Run("/move", expect: "302")).Up);
        Assert.Equal("too_many_redirects", (await Run("/loop")).Error);
        Assert.Equal("address_not_allowed", (await Run("/meta")).Error);
        Assert.Equal("redirect_refused", (await Run("/file")).Error);
        Assert.Equal(("status", 500), (await Run("/broken") is var x ? x.Error : "", x.Code));
        Assert.Equal("timeout", (await Run("/slow", timeout: 1)).Error);
        Assert.True((await Checker.Run("tcp", new($"127.0.0.1:{port}", "", "", "", 5), default)).Up);
        l.Stop();
        Assert.False((await Checker.Run("tcp", new($"127.0.0.1:{port}", "", "", "", 5), default)).Up);
    }

    [Fact]
    public void Burn_rate_needs_both_windows()
    {
        // %99,9 hedef, 28 gün: hızlı eşik 13,44, yavaş eşik 5,6
        static Share[] S(double m5, double m30, double h1, double h6, double all) => [new(1000 - m5, 1000), new(1000 - m30, 1000), new(1000 - h1, 1000), new(1000 - h6, 1000), new(1_000_000 - all, 1_000_000)];
        Assert.Null(SloMath.Burn(99.9, 28, new Share[5]));
        var calm = SloMath.Burn(99.9, 28, S(1, 1, 1, 1, 250))!;
        Assert.Equal((false, false, 75), (calm.Fast, calm.Slow, Math.Round(calm.Left)));
        Assert.True(SloMath.Burn(99.9, 28, S(20, 20, 20, 3, 250))!.Fast);
        Assert.False(SloMath.Burn(99.9, 28, S(0, 20, 20, 3, 250))!.Fast); // sorun bitti
        var slow = SloMath.Burn(99.9, 28, S(7, 7, 7, 7, 250))!;
        Assert.Equal((false, true), (slow.Fast, slow.Slow));
        Assert.True(SloMath.Burn(99.9, 28, S(0, 0, 0, 0, 2000))!.Left < 0);
        // Düşük hedefte de uyarı açılabilir
        Assert.True(SloMath.Burn(90, 28, S(900, 900, 900, 900, 250))!.Fast);
        Assert.False(SloMath.Burn(99.9, 28, [new(0, 2), new(0, 2), new(0, 2), new(0, 2), new(998, 1000)])!.Fast);
    }

    private static Anomalies.History Weeks(Func<DateTime, double?> value, int days = 36, bool counts = true)
    {
        var from = U("2026-04-01 00:00");
        return new(from, 60, [.. Enumerable.Range(0, days * 24).Select(i => value(from.AddHours(i)) is { } v ? new Sample(v, counts ? v : 100) : (Sample?)null)], counts);
    }

    private static bool Weekend(DateTime t) => t.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

    [Fact]
    public void Anomalies_compare_with_the_same_hour_and_kind_of_day()
    {
        // Gündüz 1000, gece 50, hafta sonu 100; bir de geçmişte büyük bir arıza
        var h = Weeks(t => t == U("2026-04-20 12:00") ? 90_000 : Weekend(t) ? 100 : t.Hour is >= 8 and < 20 ? 1000 : 50);
        int At(string t) => (int)(U(t) - h.From).TotalHours;
        Assert.Equal(1000, Anomalies.Usual(h, At("2026-05-05 12:00"))!.Usual);
        Assert.Equal(50, Anomalies.Usual(h, At("2026-05-05 03:00"))!.Usual);
        Assert.Equal(100, Anomalies.Usual(h, At("2026-05-03 12:00"))!.Usual);
        Assert.Null(Anomalies.Usual(h, At("2026-04-03 12:00")));
        var a = new AnomalySetting();
        var day = Anomalies.Usual(h, At("2026-05-05 12:00"))!;
        Assert.False(Anomalies.Odd(a, day, new(1100, 1100), true, false));
        Assert.True(Anomalies.Odd(a, day, new(1200, 1200), true, false));
        Assert.True(Anomalies.Odd(a, day, new(1130, 1130), true, true)); // açıkken sınırın biraz altında kapanmaz
        Assert.False(Anomalies.Odd(a with { Sensitivity = "low" }, day, new(1200, 1200), true, false));
        Assert.False(Anomalies.Odd(a, day, new(0, 0), true, false));
        Assert.True(Anomalies.Odd(a with { Direction = "down" }, day, new(0, 0), true, false));
        Assert.False(Anomalies.Odd(a with { MinCount = 5000 }, day, new(3000, 3000), true, false));
    }

    [Fact]
    public void Preview_counts_each_event_once()
    {
        var h = Weeks(t => t >= U("2026-05-05 10:00") && t < U("2026-05-05 13:00") ? 5000 : 1000);
        var (points, times) = Anomalies.Replay(h, new(), h.Slots.Length - 7 * 24);
        Assert.Equal((1, 3, 7 * 24), (times, points.Count(p => p.Fired), points.Count));
        // Süren pencere azalma sayılmaz
        var (_, drops) = Anomalies.Replay(Weeks(t => t >= U("2026-05-06 23:00") ? 3 : 1000), new(Direction: "down"), 29 * 24);
        Assert.Equal(0, drops);
    }

    [Fact]
    public void Anomaly_rules_only_use_summaries()
    {
        Assert.Equal("medium", Anomalies.Checked(null, "level >= error and service = api", null, 30).Sensitivity);
        Assert.Equal("anomaly_query", Assert.Throws<ArgumentException>(() => Anomalies.Checked(null, "user = 5", null, 30)).Message);
        Assert.Equal("anomaly_minutes", Assert.Throws<ArgumentException>(() => Anomalies.Checked(null, "", null, 7)).Message);
        Assert.Equal("anomaly_setting", Assert.Throws<ArgumentException>(() => Anomalies.Checked(new("huge"), "", null, 30)).Message);
        Assert.Equal("anomaly_measure", Assert.Throws<ArgumentException>(() => Anomalies.Checked(null, "", new Measure("metric", Metric: "x"), 30)).Message);
        Anomalies.Checked(null, "", new Measure("duration", Agg: "p99"), 30);
    }

    [Theory]
    [InlineData("heartbeat", "missing")]
    [InlineData("heartbeat", "failed")]
    [InlineData("heartbeat", "long")]
    [InlineData("uptime", "tls: name mismatch")]
    [InlineData("uptime", "not_ready: starting up")]
    [InlineData("cert", "")]
    [InlineData("slo", "fast")]
    [InlineData("anomaly", "")]
    public void Messages_exist_in_every_language(string kind, string problem)
    {
        foreach (var status in new[] { "firing", "resolved" })
        {
            var all = new[] { "en", "tr", "zh", "fr" }.Select(l => MonitorText.Of(new Notice("1", DateTime.UtcNow, "mon:1", "alert", status, new NoticeData("Nightly", kind, "api", Problem: problem, Count: 3, Threshold: 99.9, Minutes: 60, Detail: "https://example.com/x", From: DateTime.UtcNow, To: DateTime.UtcNow)), l)).ToList();
            Assert.All(all, x => { Assert.Contains("Nightly", x.Title); Assert.DoesNotContain(x.Lines, string.IsNullOrWhiteSpace); Assert.StartsWith("/", x.Path); });
            Assert.Equal(4, all.Select(x => x.Title).Distinct().Count());
        }
    }

    [Theory]
    [InlineData("en", "the budget is used up", "12.5% of the budget is left")]
    [InlineData("tr", "bütçe tükendi", "bütçenin %12.5 kadarı kaldı")]
    [InlineData("zh", "预算已用完", "预算剩余 12.5%")]
    [InlineData("fr", "le budget est épuisé", "il reste 12.5 % du budget")]
    public void An_overspent_budget_is_used_up_not_negative(string language, string spent, string some)
    {
        string Said(string left, string status) => string.Join('\n', MonitorText.Of(new Notice("1", DateTime.UtcNow, "slo:1", "alert", status, new NoticeData("Payments", "slo", "pay", Problem: "fast", Count: 32.6, Threshold: 99.9, Minutes: 60, Detail: left)), language).Lines);
        foreach (var status in new[] { "firing", "resolved" })
        {
            foreach (var left in new[] { "-246.6", "0", "-0" }) { Assert.Contains(spent, Said(left, status)); Assert.DoesNotContain(left + "%", Said(left, status)); Assert.DoesNotContain("-", Said(left, status)); }
            Assert.Contains(some, Said("12.5", status));
        }
    }

    [Fact]
    public void Text_from_a_job_is_cut_and_cleaned()
    {
        Assert.Equal("a b\nc", MonitorEndpoints.Clean("  a\0b\nc \n"));
        Assert.Equal(MonitorEndpoints.MaxText, MonitorEndpoints.Clean(new string('x', 5000)).Length);
        Assert.Equal("https://a/b?…", MonitorWorker.Shown("https://a/b?key=1"));
    }

    // ---- öbür yoklama türleri

    /// <summary>İlk bağlantıda soruyu okuyup verilen baytları yollar.</summary>
    private static async Task<(string Error, byte[] Asked)> Speak(string kind, byte[] answer, bool first = false, bool reset = false)
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var asked = Array.Empty<byte>();
        var peer = Task.Run(async () =>
        {
            using var c = await l.AcceptTcpClientAsync();
            var (s, buf) = (c.GetStream(), new byte[1024]);
            if (!first) asked = buf[..await s.ReadAsync(buf)];
            if (reset) { c.LingerState = new(true, 0); return; }
            await s.WriteAsync(answer);
            c.Client.Shutdown(SocketShutdown.Send);
            try { while (await s.ReadAsync(buf) > 0) { } } catch (IOException) { }
        });
        var o = await Checker.Run(kind, new($"127.0.0.1:{((IPEndPoint)l.LocalEndpoint).Port}", Timeout: 5), default);
        await peer;
        return (o.Error, asked);
    }

    private static byte[] B(string s) => Encoding.Latin1.GetBytes(s);

    [Fact]
    public async Task Databases_and_queues_are_recognised_without_signing_in()
    {
        var pg = await Speak("postgres", [(byte)'R', 0, 0, 0, 8, 0, 0, 0, 10]);
        Assert.Equal("", pg.Error);
        Assert.Equal(pg.Asked.Length, pg.Asked[3]);
        Assert.Equal("", (await Speak("postgres", [(byte)'E', 0, 0, 0, 23, .. B("SFATAL\0C28000\0Mno\0\0")])).Error);
        Assert.Equal("not_ready: starting up", (await Speak("postgres", [(byte)'E', 0, 0, 0, 32, .. B("SFATAL\0C57P03\0Mstarting up\0\0")])).Error);
        Assert.Equal("protocol", (await Speak("postgres", B("HTTP/1.1 400 Bad Request\r\n\r\n"))).Error);

        Assert.Equal("", (await Speak("mysql", [12, 0, 0, 0, 10, .. B("8.4.0\0abcde")], first: true)).Error);
        Assert.Equal("not_ready: 1040 Too many", (await Speak("mysql", [11, 0, 0, 0, 0xff, 0x10, 0x04, .. B("Too many")], first: true)).Error);
        Assert.Equal("protocol", (await Speak("mysql", B("SSH-2.0-OpenSSH\r\n"), first: true)).Error);

        var ms = await Speak("sqlserver", [4, 1, 0, 26, 0, 0, 1, 0, 0, 0, 11, 0, 6, 1, 0, 17, 0, 1, 0xff, 16, 0, 0, 0, 0, 0, 2]);
        Assert.Equal("", ms.Error);
        Assert.Equal((26, (byte)26), (ms.Asked.Length, ms.Asked[3]));
        Assert.Equal("protocol", (await Speak("sqlserver", B("nothing like it"))).Error);

        Assert.Equal("", (await Speak("redis", B("+PONG\r\n"))).Error);
        Assert.Equal("", (await Speak("redis", B("-NOAUTH Authentication required.\r\n"))).Error);
        Assert.StartsWith("not_ready: LOADING", (await Speak("redis", B("-LOADING dataset in memory\r\n"))).Error);
        Assert.Equal("protocol", (await Speak("redis", [])).Error);
        Assert.Equal("protocol", (await Speak("redis", [], reset: true)).Error);

        var mongo = await Speak("mongodb", [40, 0, 0, 0, 9, 0, 0, 0, 1, 0, 0, 0, 0xdd, 7, 0, 0, 0, 0, 0, 0, 0]);
        Assert.Equal("", mongo.Error);
        // İleti ve içindeki belge kendi boylarını doğru yazmalı
        Assert.Equal((mongo.Asked.Length, mongo.Asked.Length - 21), (mongo.Asked[0], mongo.Asked[21]));

        Assert.Equal("", (await Speak("rabbitmq", [1, 0, 0, 0, 0, 1, 0, 0, 10, 0, 10, 0, 9])).Error);
        Assert.Equal("protocol", (await Speak("rabbitmq", [.. B("AMQP"), 0, 1, 0, 0])).Error);
    }

    [Fact]
    public void Dns_questions_and_answers()
    {
        Assert.Equal("4.3.2.1.in-addr.arpa", DnsQuery.Name("1.2.3.4", "PTR"));
        Assert.EndsWith(".ip6.arpa", DnsQuery.Name("2001:db8::1", "PTR"));
        Assert.StartsWith("1.0.0.0.", DnsQuery.Name("2001:db8::1", "PTR"));
        foreach (var bad in new[] { "", "a..b", "a b", new string('x', 64), "http://a" }) Assert.Throws<ArgumentException>(() => DnsQuery.Name(bad, "A"));
        Assert.Equal(("", "1.1.1.1:53", "[2606:4700::1111]:53", "dns.example:5353"), (DnsQuery.Resolver(""), DnsQuery.Resolver("1.1.1.1"), DnsQuery.Resolver("2606:4700::1111"), DnsQuery.Resolver("dns.example:5353")));
        Assert.Equal("resolver_invalid", Assert.Throws<ArgumentException>(() => DnsQuery.Resolver("a b")).Message);

        var q = DnsQuery.Question(7, "example.com", 15);
        byte[] Reply(int answers, params byte[] rest) { byte[] b = [.. q, .. rest]; b[2] = 0x81; b[3] = 0x80; b[7] = (byte)answers; return b; }
        // MX kaydının adı sorudaki ada geri gönderme yapar
        var (code, found) = DnsQuery.Answer(Reply(1, [0xc0, 12, 0, 15, 0, 1, 0, 0, 0, 60, 0, 9, 0, 10, 4, .. B("mail"), 0xc0, 12]), 7, 15);
        Assert.Equal((0, "10 mail.example.com"), (code, found.Single()));
        Assert.Empty(DnsQuery.Answer(Reply(1, 0xc0, 12, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 1, 2, 3, 4), 7, 15).Found);
        Assert.Equal("1.2.3.4", DnsQuery.Answer(Reply(1, 0xc0, 12, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 1, 2, 3, 4), 7, 1).Found.Single());
        // Bozuk yanıtlar: kendine dönen ad, taşan uzunluk, kesik ileti, başka kimlik
        foreach (var bad in new[] { Reply(1, 0xc0, 29, 0, 15), Reply(1, 0xc0, 12, 0, 1, 0, 1, 0, 0, 0, 60, 1, 0, 1), Reply(3), Reply(1, 0xc0, 12, 0, 1, 0, 1, 0, 0, 0, 60, 0, 2, 1, 2) }) Assert.Equal("protocol", Assert.Throws<ProbeException>(() => DnsQuery.Answer(bad, 7, 1)).Message);
        Assert.Throws<ProbeException>(() => DnsQuery.Answer(Reply(0), 8, 1));
    }

    [Fact]
    public void Echo_requests_carry_a_valid_checksum()
    {
        var b = Icmp.Echo(false, 5);
        uint sum = 0;
        for (var i = 0; i < b.Length; i += 2) sum += (uint)(b[i] << 8 | b[i + 1]);
        while (sum >> 16 != 0) sum = (sum & 0xffff) + (sum >> 16);
        Assert.Equal((0xffffu, (byte)8, (byte)5), (sum, b[0], b[7]));
    }

    [Theory]
    [InlineData("status", "ok")]
    [InlineData("$.checks[1].state", "down")]
    [InlineData("checks[0].n", "3")]
    [InlineData("list[1][0]", "true")]
    [InlineData("nothing", null)]
    [InlineData("checks[9]", null)]
    [InlineData("status.deeper", null)]
    public void Json_values_are_found(string path, string? value) => Assert.Equal(value, Checker.Find(System.Text.Json.JsonDocument.Parse("""{"status":"ok","checks":[{"n":3},{"state":"down"}],"list":[1,[true]]}""").RootElement, path));

    [Theory]
    [InlineData("a..b")]
    [InlineData("a[x]")]
    [InlineData("a[1")]
    [InlineData("$count(a)[0]b")]
    [InlineData("$sum(a.b)")]
    [InlineData("a = 1")]
    [InlineData("$")]
    public void Json_paths_are_checked(string path) => Assert.Equal("json_path_invalid", Assert.Throws<ArgumentException>(() => Checker.Steps(path)).Message);

    private static MonitorEndpoints.UptimeRequest Site(string url, string? headers = null, string? user = null, string? password = null) => new("Shop", "http", true, "", "", "", [], false, url, "POST", "", "", 5, 60, 0, false, null, headers, "{}", user, password);

    [Fact]
    public void Secrets_stay_encrypted_and_with_their_server()
    {
        var p = new LogServer.Access.Protector(new LogServer.Settings { SecretKey = "k" }, Microsoft.Extensions.Logging.Abstractions.NullLogger<LogServer.Access.Protector>.Instance);
        Target Make(MonitorEndpoints.UptimeRequest r, Target? old = null) => MonitorEndpoints.Sealed(p, MonitorEndpoints.TargetOf("http", r), old, r);
        var t = Make(Site("https://shop.example/health", "X-Token: secret-one\nAccept: text/plain", "probe", "secret-two"));
        Assert.Equal("X-Token\nAccept", t.Headers);
        Assert.DoesNotContain("secret", System.Text.Json.JsonSerializer.Serialize(t));
        Assert.Equal(("secret-two", "secret-one"), (Vault.Open(p, t)!.Password, Vault.Open(p, t)!.Headers!["X-Token"]));
        // Değerler yazılmadan kaydedilen tanım aynı kalır
        Assert.Equal(t, Make(Site("https://shop.example/health", "X-Token:\nAccept:", "probe"), t));
        Assert.Equal("secret-one", Vault.Open(p, Make(Site("https://shop.example/other", "X-Token:"), t))!.Headers!["X-Token"]);
        foreach (var url in new[] { "https://evil.example/health", "http://shop.example/health", "https://shop.example:8443/health" }) Assert.Equal("secret_again", Assert.Throws<ArgumentException>(() => Make(Site(url, "X-Token:"), t)).Message);
        Assert.Equal("secret_again", Assert.Throws<ArgumentException>(() => Make(Site("https://shop.example/health", "", "other"), t)).Message);
        foreach (var bad in new[] { "Content-Length: 5", "Bad Name: x", ": x" }) Assert.Equal("headers_invalid", Assert.Throws<ArgumentException>(() => Make(Site("https://shop.example/", bad))).Message);
    }

    [Fact]
    public async Task Secrets_do_not_follow_a_redirect_to_another_server()
    {
        var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();
        TcpListener Listen(Func<string> answer)
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            _ = Task.Run(async () => { try { while (true) { using var c = await l.AcceptTcpClientAsync(); var (s, buf) = (c.GetStream(), new byte[8192]); seen.Enqueue(Encoding.ASCII.GetString(buf, 0, await s.ReadAsync(buf))); await s.WriteAsync(Encoding.ASCII.GetBytes(answer())); } } catch { /* deneme bitti */ } });
            return l;
        }

        using var other = Listen(() => Answer(200, """{"state":"up"}"""));
        using var shop = Listen(() => Answer(307, "", $"Location: http://127.0.0.1:{((IPEndPoint)other.LocalEndpoint).Port}/\r\n"));
        var o = await Checker.Run("http", new($"http://127.0.0.1:{((IPEndPoint)shop.LocalEndpoint).Port}/", "POST", Headers: "X-Token", User: "probe", Body: "{\"a\":1}", JsonPath: "state", JsonValue: "up", Timeout: 5), default, new("pw", new() { ["X-Token"] = "secret-one" }));
        Assert.True(o.Up, o.Error);
        var all = seen.ToArray();
        Assert.Equal(2, all.Length);
        Assert.Contains("X-Token: secret-one", all[0]);
        Assert.Contains("Authorization: Basic " + Convert.ToBase64String("probe:pw"u8), all[0]);
        Assert.Contains("application/json", all[0]);
        Assert.DoesNotContain("secret-one", all[1]);
        Assert.DoesNotContain("Authorization", all[1]);
        Assert.DoesNotContain("\"a\"", all[1]);
    }

    [Fact]
    public void Kinds_fill_in_their_port_and_refuse_nonsense()
    {
        Target Of(string kind, string url, string? record = null) => MonitorEndpoints.TargetOf(kind, Site(url) with { Record = record });
        Assert.Equal(("db:5432", "db:6432", "[::1]:27017"), (Of("postgres", "db").Url, Of("postgres", "db:6432").Url, Of("mongodb", "[::1]").Url));
        Assert.Equal(("example.com", "MX"), (Of("dns", "example.com.", "mx").Url, Of("dns", "example.com.", "mx").Record));
        Assert.Equal("wss://a.example/x", Of("ws", "wss://a.example/x").Url);
        foreach (var (kind, url) in new[] { ("ping", "a b"), ("ping", "http://a"), ("ws", "https://a"), ("http", "ws://a"), ("tcp", "db"), ("redis", "") }) Assert.Equal("target_invalid", Assert.Throws<ArgumentException>(() => Of(kind, url)).Message);
        Assert.Equal("check_kind_invalid", Assert.Throws<ArgumentException>(() => Of("gopher", "a")).Message);
        Assert.Equal("record_invalid", Assert.Throws<ArgumentException>(() => Of("dns", "a", "ZZ")).Message);
        Assert.Equal(["web", "prod"], MonitorEndpoints.TagsOf([" web", "prod", "Web", ""]));
        Assert.Throws<ArgumentException>(() => MonitorEndpoints.TagsOf([new string('x', 41)]));
    }

    [Fact]
    public void Uptime_kuma_backups_are_read_and_gaps_are_named()
    {
        var l = Kuma.Read(System.Text.Json.JsonDocument.Parse("""
            {"version":"1.23.0","monitorList":[
              {"id":1,"name":"Web","type":"group","active":true},
              {"id":2,"name":"Shop","type":"keyword","url":"https://shop.example/","method":"GET","keyword":"cart","parent":1,"interval":20,"active":true,"ignoreTls":true,"expiryNotification":true,"accepted_statuscodes":["200-299","301"],"headers":"{\"X-A\":\"b\"}","basic_auth_user":"u","basic_auth_pass":"p","tags":[{"name":"prod","value":""},{"name":"team","value":"a,b"}],"timeout":48},
              {"id":3,"name":"Job","type":"push","interval":90,"active":0},
              {"id":4,"name":"Db","type":"postgres","databaseConnectionString":"postgres://user:hidden@db.example:6432/shop","interval":60},
              {"id":5,"name":"Game","type":"steam"},
              {"id":6,"name":"Port","type":"port","hostname":"mail.example","port":25},
              {"id":7,"name":"Down","type":"http","url":"https://x.example","upsideDown":true},
              {"id":8,"name":"Dns","type":"dns","hostname":"example.com","dns_resolve_type":"MX","dns_resolve_server":"1.1.1.1","port":53},
              {"id":9,"name":"Json","type":"json-query","url":"https://x.example","jsonPath":"$sum(a.b)","expectedValue":"1"}]}
            """).RootElement, "default", "", []);
        Assert.Equal(["Shop", "Job", "Db", "Game", "Port", "Down", "Dns", "Json"], l.Select(x => x.Name));
        var shop = l[0].Check!;
        Assert.Equal(("http", "cart", "200-299, 301", "X-A: b", "u", "p", 30, 30, 14, true), (shop.Kind, shop.Contains, shop.Expect, shop.Headers, shop.User, shop.Password, shop.Every, shop.Timeout, shop.CertDays, shop.AnyCert));
        Assert.Equal(["Web", "prod", "team: a b"], shop.Tags!);
        Assert.Equal(["interval"], l[0].Notes);
        Assert.Equal((2, false), (l[1].Job!.Every, l[1].Job!.Enabled));
        Assert.Equal(("postgres", "db.example:6432"), (l[2].Check!.Kind, l[2].Check!.Url));
        Assert.Equal(("type", "upside_down", "json"), (l[3].Notes[0], l[5].Notes[0], l[7].Notes[0]));
        Assert.Equal(("mail.example:25", "MX", "1.1.1.1"), (l[4].Check!.Url, l[6].Check!.Record, l[6].Check!.Resolver));
        // Çevrilen her kayıt elle eklenenin denetiminden geçer
        foreach (var x in l.Where(x => x.Check is not null)) MonitorEndpoints.TargetOf(x.Check!.Kind!, x.Check);
        Assert.Equal("import_invalid", Assert.Throws<ArgumentException>(() => Kuma.Read(System.Text.Json.JsonDocument.Parse("[]").RootElement, null, null, null)).Message);
    }

    [Theory]
    [InlineData("sqlserver", "Server=tcp:db.example,1433;Database=x;Password=y", "db.example:1433")]
    [InlineData("sqlserver", "Data Source=db\\SQLEXPRESS", null)]
    [InlineData("mongodb", "mongodb://u:p%40@a.example:27017,b.example:27017/?replicaSet=x", "a.example:27017")]
    [InlineData("mongodb", "mongodb+srv://u:p@cluster.example/x", null)]
    [InlineData("rabbitmq", "http://mq.example:15672", "mq.example")]
    [InlineData("redis", "redis://cache.example", "cache.example")]
    [InlineData("redis", "", null)]
    public void Connection_strings_give_only_the_server(string kind, string text, string? host) => Assert.Equal(host, Kuma.Host(kind, text));

    [Fact]
    public void Incidents_are_paired()
    {
        var since = U("2026-05-10 00:00");
        var l = CheckStore.Pair([("a", U("2026-05-10 01:00"), false, "timeout", false), ("a", U("2026-05-10 02:00"), true, "status", true), ("a", U("2026-05-10 02:30"), true, "status", false), ("a", U("2026-05-10 03:00"), false, "status", false), ("b", U("2026-05-10 04:00"), true, "missing", false)], since);
        Assert.Equal([("b", U("2026-05-10 04:00"), null), ("a", U("2026-05-10 02:00"), U("2026-05-10 03:00")), ("a", since, (DateTime?)U("2026-05-10 01:00"))], l.Select(x => (x.MonitorId, x.Started, x.Ended)));
        Assert.True(l[1].Silenced);
    }

    // ---- sonradan bulunan hatalar

    [Theory]
    [InlineData(false)] // kapı kapalı
    [InlineData(true)] // 101 der ama el sıkışması yanlıştır
    public async Task A_broken_websocket_counts_as_down(bool answers)
    {
        var (port, l) = Serve(_ => "HTTP/1.1 101 X\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: wrong\r\n\r\n");
        using var _ = l;
        if (!answers) l.Stop();
        var o = await Checker.Run("ws", new($"ws://127.0.0.1:{port}/", Timeout: 5), default);
        Assert.False(o.Up);
        if (!answers) Assert.Equal("refused", o.Error);
    }

    [Fact]
    public void A_job_that_hangs_is_reported_again_after_it_is_resumed()
    {
        var hung = Done("2026-05-10 10:00").With("start", U("2026-05-10 11:00"), 0, "");
        var w = Job(maxRun: 30) with { Since = U("2026-05-10 15:00") };
        Assert.Equal("running", Beats.Evaluate(w, hung, U("2026-05-10 15:30")).State);
        Assert.Equal("missing", Beats.Evaluate(w, hung, U("2026-05-10 16:11")).State);
        // Süresi içinde çalışan iş, sıradaki zamanı geçse de kaçırmış sayılmaz
        Assert.Equal("running", Beats.Evaluate(Job(maxRun: 300), hung, U("2026-05-10 12:30")).State);
    }

    [Theory]
    [InlineData("waiting", null, true)]
    [InlineData("running", "failed", true)] // yeniden başladı ama daha iyi bitmedi
    [InlineData("running", "missing", false)]
    [InlineData("running", null, false)]
    [InlineData("ok", "failed", false)]
    [InlineData("failed", "failed", false)]
    public void A_failed_job_is_fine_again_only_after_a_good_run(string state, string? open, bool wait) => Assert.Equal(wait, Beats.Undecided(state, open));

    [Theory]
    [InlineData("2026-05-10 10:07:30", 5, "2026-05-10 10:02", "2026-05-10 10:07")]
    [InlineData("2026-05-10 10:07:05", 5, "2026-05-10 10:01", "2026-05-10 10:06")] // son satırlar daha yolda olabilir
    [InlineData("2026-05-10 10:07:10", 60, "2026-05-10 09:07", "2026-05-10 10:07")]
    public void The_measured_window_has_whole_minutes_only(string now, int minutes, string from, string to) => Assert.Equal((U(from), U(to)), Anomalies.Window(U(now), minutes));

    /// <summary>Veritabanı yerine geçer. Hata kodu dönerse sorgu o kodla başarısız olur.</summary>
    private static async Task Db(Func<string, System.Collections.Specialized.NameValueCollection, (int Code, object[] Rows)> answer, Func<LogServer.Storage.ClickHouse, LogServer.Storage.MetaStore, Task> run)
    {
        HttpListener l = new();
        var port = 0;
        for (var i = 0; i < 20 && !l.IsListening; i++) { port = Random.Shared.Next(20000, 60000); l = new(); l.Prefixes.Add($"http://127.0.0.1:{port}/"); try { l.Start(); } catch (HttpListenerException) { } }
        _ = Task.Run(async () =>
        {
            while (l.IsListening)
            {
                HttpListenerContext c;
                try { c = await l.GetContextAsync(); } catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { return; }
                using var r = new StreamReader(c.Request.InputStream);
                var (code, rows) = answer(await r.ReadToEndAsync(), c.Request.QueryString);
                if (code > 0) { c.Response.StatusCode = 500; c.Response.Headers["X-ClickHouse-Exception-Code"] = code.ToString(); }
                c.Response.KeepAlive = false;
                await c.Response.OutputStream.WriteAsync(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { data = rows }));
                c.Response.Close();
            }
        });
        var s = new LogServer.Settings { ClickHouseUrl = $"http://127.0.0.1:{port}" };
        var db = new LogServer.Storage.ClickHouse(s);
        try { await run(db, new(db, s, Microsoft.Extensions.Logging.Abstractions.NullLogger<LogServer.Storage.MetaStore>.Instance)); }
        finally { l.Close(); }
    }

    [Fact]
    public async Task A_job_that_is_switched_on_later_is_read_with_its_whole_history()
    {
        var asked = new List<string>();
        var old = DateTime.UtcNow.AddHours(-5).ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        await Db((_, q) =>
        {
            asked.Add(q["param_ids"]!);
            var far = DateTime.Parse(q["param_from"]!, System.Globalization.CultureInfo.InvariantCulture) < DateTime.UtcNow.AddHours(-20);
            return (0, far && q["param_ids"]!.Contains("late") ? [new { monitor = "late", starts = 0, ends = 1, started = "1970-01-01T00:00:00Z", ended = old, result = "ok", last_code = 0, last_detail = "" }] : []);
        }, async (db, _) =>
        {
            var store = new CheckStore(db);
            var all = new Dictionary<string, Beat> { ["known"] = Done("2026-05-10 10:00") };
            await store.Follow(all, ["known", "late", "never"], DateTime.UtcNow.AddMinutes(-2), default);
            Assert.True(all["late"].Ended is { } e && e < DateTime.UtcNow.AddHours(-4));
            Assert.Equal(U("2026-05-10 10:00"), all["known"].Ended);
            asked.Clear();
            await store.Follow(all, ["known", "late", "never"], DateTime.UtcNow.AddMinutes(-2), default);
            Assert.Single(asked); // hiç haber vermemiş işin geçmişi her turda yeniden aranmaz
        });
    }

    [Fact]
    public async Task An_import_is_saved_in_one_write()
    {
        var writes = new List<string>();
        await Db((sql, _) => { if (sql.StartsWith("INSERT")) writes.Add(sql); return (0, []); }, async (_, meta) => await new Watches(meta).Save([Job(), Job() with { Id = "k" }], default));
        Assert.Equal(3, Assert.Single(writes).Split('\n').Length);
    }

    [Fact]
    public async Task Calls_do_not_queue_up_while_the_database_is_down()
    {
        var asked = 0;
        await Db((_, _) => { asked++; return (999, []); }, async (_, meta) =>
        {
            var w = new Watches(meta);
            await Assert.ThrowsAnyAsync<Exception>(() => w.Fresh(5, default));
            var first = asked;
            await Assert.ThrowsAsync<HttpRequestException>(() => w.Fresh(5, default));
            Assert.Equal(first, asked);
        });
    }

    [Fact]
    public async Task A_target_with_too_many_logs_is_counted_in_smaller_steps()
    {
        var spans = new List<double>();
        await Db((sql, q) =>
        {
            if (!sql.Contains("toStartOfMinute")) return (0, []);
            DateTime At(string k) => DateTime.Parse(q[k]!, System.Globalization.CultureInfo.InvariantCulture);
            if (At("param_to").TimeOfDay.Ticks % TimeSpan.TicksPerHour != 0 && spans.Count == 0) return (0, []); // güncel kısım sayılır
            spans.Add((At("param_to") - At("param_from")).TotalMinutes);
            return (159, []);
        }, async (db, meta) =>
        {
            var math = new SloMath(db, meta);
            var x = new Slo("s", "S", true, "", "pay", "", "logs", 0, 99, 28, true, [], "d", DateTime.UtcNow);
            for (var i = 0; i < 5; i++) try { await math.Collect(x, default); } catch (LogServer.Storage.ClickHouseException) { }
        });
        Assert.Equal([360, 180, 90, 45, 45], spans.Where(v => v >= 45));
    }

    [Theory]
    [InlineData("mon:a", true)]
    [InlineData("mon:off", false)]
    [InlineData("mon:deleted", false)]
    [InlineData("cert:a", true)]
    [InlineData("cert:off", false)]
    [InlineData("cert:nodays", false)]
    [InlineData("cert:plain", false)] // adres http oldu: sertifikaya bakan yok
    [InlineData("slo:a", true)]
    [InlineData("slo:off", false)]
    [InlineData("slo:mute", false)]
    [InlineData("slo:deleted", false)]
    public void Only_what_is_still_watched_keeps_its_alert(string rule, bool watched)
    {
        Watch W(string id, bool on = true, string url = "https://a", int days = 14) => new(id, id, "http", on, "", "", "", [], DateTime.UtcNow, Target: new(url, CertDays: days));
        Slo S(string id, bool on = true, bool alert = true) => new(id, id, on, "", "pay", "", "logs", 0, 99, 28, alert, [], id, DateTime.UtcNow);
        Assert.Equal(watched, MonitorWorker.Watched(rule, [W("a"), W("off", false), W("nodays", days: 0), W("plain", url: "http://a")], [S("a"), S("off", false), S("mute", alert: false)]));
    }

    [Theory]
    [InlineData("mon:j", "uptime", false)] // sonuncusu da silindi
    [InlineData("mon:j", "heartbeat", true)] // durduruldu
    [InlineData("slo:j", "slo", false)]
    public async Task An_alert_of_something_no_longer_watched_is_closed_once(string rule, string kind, bool paused)
    {
        static string Text(object v) => System.Text.Json.JsonSerializer.Serialize(v);
        var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var opened = System.Text.Json.JsonSerializer.Serialize(new NoticeData("Payments", kind, "pay", Problem: "why", Detail: "-5", Channels: ["Ops"], To: DateTime.UtcNow), web);
        var (open, lease, told) = (true, "", new List<System.Text.Json.JsonElement>());
        await Db((sql, q) =>
        {
            if (sql.StartsWith("INSERT"))
            {
                var row = System.Text.Json.JsonDocument.Parse(sql[sql.IndexOf('{')..]).RootElement;
                if (sql.Contains(".notices ")) { told.Add(row); open = false; }
                else if (row.GetProperty("kind").GetString() == "lease") lease = row.GetProperty("value").GetString()!;
                return (0, []);
            }

            if (sql.Contains("match(rule")) return (0, open ? [new { rule, s = "firing", p = "why", q = "" }] : []);
            if (sql.Contains(".notices")) return (0, [new { i = "n1", d = opened }]);
            return (0, q["param_k"] switch
            {
                "lease" when lease.Length > 0 => [new { value = lease }],
                "monitor" when paused => [new { key = "j", value = Text(Job() with { Enabled = false, Name = "Renamed" }) }],
                _ => [],
            });
        }, async (db, meta) =>
        {
            var log = Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance;
            var notices = new Notices(db, new Microsoft.Extensions.Logging.Logger<Notices>(log));
            var duty = new Duty(meta, db, notices, new Sender(meta, null!, notices, new Microsoft.Extensions.Logging.Logger<Sender>(log)), new Microsoft.Extensions.Logging.Logger<Duty>(log));
            var w = new MonitorWorker(new(meta), new(db), new(db, meta), meta, db, duty, null!, null!, new(), null!, new Microsoft.Extensions.Logging.Logger<MonitorWorker>(log));
            for (var i = 0; i < 3; i++) await w.Once(default);
        });
        var n = Assert.Single(told);
        Assert.Equal((rule, "resolved"), (n.GetProperty("rule").GetString(), n.GetProperty("status").GetString()));
        var d = Notices.Read(n.GetProperty("data").GetString()!);
        Assert.Equal(("gone", "why", paused ? "Renamed" : "Payments"), (d.Agg, d.Problem, d.Rule));
    }

    [Theory]
    [InlineData("en", "No longer watched: Nightly")]
    [InlineData("tr", "Artık izlenmiyor: Nightly")]
    [InlineData("zh", "不再监控：Nightly")]
    [InlineData("fr", "N’est plus surveillé : Nightly")]
    public void Something_no_longer_watched_does_not_work_again(string language, string title)
    {
        foreach (var kind in new[] { "heartbeat", "uptime", "cert", "slo" })
        {
            var x = MonitorText.Of(new Notice("1", DateTime.UtcNow, "mon:1", "alert", "resolved", new NoticeData("Nightly", kind, "api", Problem: "fast", Detail: "-5", Agg: "gone")), language);
            Assert.Equal(title, x.Title);
            Assert.DoesNotContain(x.Lines, l => string.IsNullOrWhiteSpace(l) || l.Contains("()"));
            if (kind == "slo") Assert.Empty(x.Lines);
        }
    }

    [Fact]
    public async Task An_outage_from_before_the_period_is_listed_while_it_lasts()
    {
        var since = U("2026-05-10 00:00");
        List<MonitorIncident> l = [];
        await Db((sql, _) => (0, sql.Contains("ts < {since")
            ? [new { rule = "mon:a", last = "firing", problem = "timeout", silenced = "" }, new { rule = "mon:b", last = "firing", problem = "refused", silenced = "" }]
            : [new { rule = "mon:b", ts = "2026-05-10T02:00:00Z", status = "resolved", problem = "refused", silenced = "" }]), async (db, _) => l = await new CheckStore(db).Incidents(["a", "b", "c"], since, default));
        Assert.Equal([("a", since, null, "timeout"), ("b", since, (DateTime?)U("2026-05-10 02:00"), "refused")], l.OrderBy(x => x.MonitorId).Select(x => (x.MonitorId, x.Started, x.Ended, x.Problem)));
    }

    [Fact]
    public void A_zone_that_is_gone_from_the_machine_does_not_stop_the_others()
    {
        var w = Job() with { Schedule = new(0, "0 3 * * *", "Mars/Base", 10, 0) };
        Assert.Equal(new BeatState("ok", null), Beats.Evaluate(w, Done("2026-05-10 10:00"), U("2026-05-10 11:00")));
        Assert.True(Beats.Evaluate(w, Done("2026-05-10 10:00", ok: false), U("2026-05-10 11:00")).Bad);
    }

    [Fact]
    public void Broken_text_in_an_import_is_refused_not_a_server_error()
    {
        foreach (var bad in new[] { """{"monitorList":[{"type":"http","name":"\ud800"}]}""", """{"monitorList":[{"type":"push","name":"x","tags":[{"name":"\udfff"}]}]}""" })
            Assert.Equal("import_invalid", Assert.Throws<ArgumentException>(() => Kuma.Read(System.Text.Json.JsonDocument.Parse(bad).RootElement, null, null, null)).Message);
    }

    [Fact]
    public async Task History_of_all_checks_is_one_query_and_then_only_the_newest_slices_are_read()
    {
        var w = History.Of("24h");
        var now = U("2026-05-10 12:10");
        long Slot(string at) => new DateTimeOffset(U(at)).ToUnixTimeSeconds() / 1800;
        object Row(string id, string at, int n, int bad, double total, double slowest) => new { monitor = id, slot = Slot(at), n, bad, total, slowest };
        List<(string Ids, string From)> asked = [];
        var (rows, code) = (new object[] { Row("a", "2026-05-10 11:30", 10, 2, 800, 150), Row("a", "2026-05-10 12:00", 5, 0, 500, 120), Row("b", "2026-05-09 12:30", 1, 1, 0, 0) }, 0);
        await Db((_, q) => { asked.Add((q["param_ids"]!, q["param_from"]!)); return (code, code > 0 ? [] : rows); }, async (db, _) =>
        {
            var h = new History(db);
            Task<Dictionary<string, Past>> Get(params string[] ids) => h.Get(w, ids, ids, now, default);
            var x = await Get("a", "b");
            Assert.Single(asked);
            Assert.Equal(48, x["a"].Slices.Length);
            Assert.Equal((15, 2, 100d, 150d), (x["a"].Checks, x["a"].Failed, x["a"].Avg!.Value, x["a"].Max!.Value));
            Assert.Equal((5, 0), (x["a"].Slices[47].Checks, x["a"].Slices[47].Failed));
            Assert.Equal((1, null), (x["b"].Slices[0].Checks, x["b"].Avg));
            Assert.Equal(U("2026-05-09 12:30"), w.From(now));

            now = now.AddSeconds(5); // yenice okundu
            await Get("a", "b");
            Assert.Single(asked);

            // Yarım saat dönünce en eski dilim düşer; yalnızca son dilimler okunur, okunmayanlar bellekten gelir
            (now, rows) = (U("2026-05-10 12:15").AddSeconds(30), [Row("a", "2026-05-10 12:00", 9, 1, 800, 120)]);
            x = await Get("a", "b");
            Assert.Equal(2, asked.Count);
            Assert.Contains("2026-05-10 11:30", asked[1].From.Replace('T', ' '));
            Assert.Equal((9, 1), (x["a"].Checks, x["a"].Failed));

            // Yeni yoklama bütün geçmişiyle okunur, ötekiler yeniden okunmaz
            (now, rows) = (now.AddSeconds(5), [Row("c", "2026-05-10 01:00", 7, 0, 70, 10)]);
            x = await Get("a", "b", "c");
            Assert.Equal(3, asked.Count);
            Assert.DoesNotContain("'a'", asked[2].Ids);
            Assert.Equal((9, 7), (x["a"].Checks, x["c"].Checks));

            // Yarıda kalan okuma eldekini bozmaz
            (now, code) = (now.AddMinutes(1), 999);
            await Assert.ThrowsAnyAsync<Exception>(() => Get("a", "c"));
            (code, rows) = (0, []);
            x = await Get("a", "c");
            Assert.Equal((0, 7), (x["a"].Checks, x["c"].Checks));

            // Geç yazılan sonuçlar için arada bir hepsi baştan okunur; silinen yoklama bellekten çıkar
            (now, rows) = (now.AddMinutes(11), [Row("c", "2026-05-10 01:00", 8, 0, 80, 10)]);
            x = await Get("c");
            Assert.Equal(8, x["c"].Checks);
            Assert.StartsWith("2026-05-09", asked[^1].From);
            Assert.False((await h.Get(w, ["c"], ["b", "c"], now, default)).ContainsKey("b"));
        });
        Assert.Equal("24h", History.Of("5y").Name);
        Assert.All(History.Windows, v => Assert.InRange(v.Count, 40, 100));
    }

    [Fact]
    public void Outages_say_when_they_began_and_whether_they_ended()
    {
        var (from, now) = (U("2026-05-10 00:00"), U("2026-05-10 12:00"));
        Outages.Stretch Bad(string a, string b, int code = 503) => new(false, U("2026-05-10 " + a), U("2026-05-10 " + b), 3, code, "status");
        Outages.Stretch Good(string a, string b) => new(true, U("2026-05-10 " + a), U("2026-05-10 " + b), 9, 200, "");
        // Yeniden eskiye: süren, biten, dönem başlarken süren
        var l = Outages.Of([Bad("11:50", "11:59", 500), Good("08:03", "11:49"), Bad("08:00", "08:02"), Good("00:05", "07:59"), Bad("00:00", "00:04")], from, now, 60, false, true);
        Assert.Equal([(U("2026-05-10 11:50"), null, false, false), (U("2026-05-10 08:00"), (DateTime?)U("2026-05-10 08:03"), false, false), (U("2026-05-10 00:00"), U("2026-05-10 00:05"), true, false)], l.Select(x => (x.Started, x.Ended, x.Before, x.Lost)));
        Assert.Equal(500, l[0].Code);
        // Yoklama arada durduysa ne zaman düzeldiği bilinmez
        Assert.Equal((null, true, U("2026-05-10 03:10")), Outages.Of([Good("09:00", "11:59"), Bad("03:00", "03:10")], from, now, 60, false, true).Select(x => (x.Ended, x.Lost, x.Last)).Single());
        Assert.True(Outages.Of([Bad("11:50", "11:59")], from, now, 60, false, enabled: false).Single().Lost);
        // Seyrek yoklamada bir saatlik ara olağandır
        Assert.False(Outages.Of([Good("05:00", "11:59"), Bad("04:00", "04:00")], from, now, 3600, false, true).Single().Lost);
        Assert.False(Outages.Of([Bad("00:01", "11:59")], from, now, 60, cut: true, true).Single().Before);
        Assert.Empty(Outages.Of([], from, now, 60, false, true));
    }
}
