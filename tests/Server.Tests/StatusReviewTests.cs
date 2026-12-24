using System.Net;
using System.Text;
using System.Text.Json;
using LogServer;
using LogServer.Access;
using LogServer.Alerts;
using LogServer.Monitors;
using LogServer.Status;
using LogServer.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Server.Tests;

/// <summary>Durum sayfalarının güvenlik denetiminde bulunan hatalar geri gelmesin.</summary>
public sealed class StatusReviewTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 5, 10, 12, 0, 0, DateTimeKind.Utc);
    private static StatusPage Page(string id = "p1", string host = "") => new(id, "Acme", id, "", true, "auto", "en", 30, [new("", [new("api", "API", "m1")])], DateTime.UtcNow.AddDays(-5), Host: host);
    private static Incident Case(string id, DateTime from, DateTime? to = null, string kind = "incident", string auto = "", params IncidentUpdate[] updates) => new(id, "p1", kind, "Slow", [new("api", "down")], from, to, updates, auto);

    /// <summary>Meta ve notices tablolarına yetecek kadar veritabanı.</summary>
    private sealed class Db : IDisposable
    {
        private readonly HttpListener _l = new();
        private readonly Dictionary<(string Kind, string Key), string> _rows = [];
        public string Url { get; } = "";
        public bool Broken;
        /// <summary>Yalnızca bu tabloya giden sorgular başarısız olur.</summary>
        public string BrokenTable = "-";
        public int Asked;
        public string Firing = "";
        public Action<string, string>? Wrote;

        public Db()
        {
            for (var i = 0; ; i++)
            {
                Url = $"http://127.0.0.1:{Random.Shared.Next(20000, 60000)}";
                _l = new(); _l.Prefixes.Add(Url + "/");
                try { _l.Start(); break; } catch (HttpListenerException) when (i < 20) { }
            }

            Set("secret", "signing", "test"); Set("secret", "mask", "test"); Set("setting", "general", JsonSerializer.Serialize(new General("https://logs.example.com"))); Set("setting", "status", JsonSerializer.Serialize(new StatusRules(true)));
            _ = Task.Run(async () =>
            {
                while (_l.IsListening)
                {
                    HttpListenerContext c;
                    try { c = await _l.GetContextAsync(); } catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { return; }
                    using var r = new StreamReader(c.Request.InputStream);
                    var sql = await r.ReadToEndAsync();
                    Interlocked.Increment(ref Asked);
                    c.Response.KeepAlive = false;
                    if (Broken || sql.Contains($".{BrokenTable} ")) c.Response.StatusCode = 500; else await c.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(Answer(sql, c.Request.QueryString)));
                    c.Response.Close();
                }
            });
        }

        public void Set(string kind, string key, string? value) { lock (_rows) if (value is null) _rows.Remove((kind, key)); else _rows[(kind, key)] = value; }
        public List<string> Keys(string kind) { lock (_rows) return [.. _rows.Keys.Where(k => k.Kind == kind).Select(k => k.Key)]; }

        private string Answer(string sql, System.Collections.Specialized.NameValueCollection q)
        {
            if (sql.StartsWith("INSERT", StringComparison.Ordinal))
            {
                foreach (var x in sql.Split('\n').Skip(1).Select(l => JsonDocument.Parse(l).RootElement))
                {
                    var (kind, key) = (x.GetProperty("kind").GetString()!, x.GetProperty("key").GetString()!);
                    Set(kind, key, x.GetProperty("deleted").GetInt32() == 1 ? null : x.GetProperty("value").GetString());
                    Wrote?.Invoke(kind, key);
                }
                return "";
            }

            if (sql.Contains(".notices ")) return Firing.Length == 0 ? "{\"data\":[]}" : JsonSerializer.Serialize(new { data = new[] { new { rule = "mon:m1", s = "firing", q = "", last = Firing } } });
            lock (_rows)
            {
                var rows = !sql.Contains(".meta ") ? [] : _rows.Where(r => (q["param_k"] is not { } k || r.Key.Kind == k) && (q["param_n"] is not { } n || r.Key.Key == n) && (!sql.Contains($"'{StatusStore.PageKind}'") || r.Key.Kind is StatusStore.PageKind or StatusStore.IncidentKind || r.Key == ("setting", "status")) && (!sql.Contains($"'{StatusStore.SubKind}'") || r.Key.Kind == StatusStore.SubKind));
                return JsonSerializer.Serialize(new { data = rows.Select(r => new { kind = r.Key.Kind, key = r.Key.Key, value = r.Value }) });
            }
        }

        public void Dispose() => _l.Close();
    }

    private readonly Db _db = new();
    private readonly string _dir = Directory.CreateTempSubdirectory("status-review").FullName;
    public void Dispose() { _db.Dispose(); Directory.Delete(_dir, true); }

    private sealed record Copy(MetaStore Meta, StatusStore Store, StatusMail Mail, StatusSite Site, StatusWorker Worker, Func<int> Passed)
    {
        public async Task<HttpContext> Ask(string host, string path, string query = "", string method = "GET")
        {
            var c = new DefaultHttpContext();
            (c.Request.Method, c.Request.Path, c.Request.Host, c.Request.QueryString) = (method, path, new HostString(host), new QueryString(query));
            c.Response.Body = new MemoryStream();
            await Site.Invoke(c);
            return c;
        }
    }

    private async Task<Copy> Server(bool load = true)
    {
        var s = new Settings { DataDir = _dir, ClickHouseUrl = _db.Url, SecretKey = "test" };
        var ch = new ClickHouse(s);
        var meta = new MetaStore(ch, s, NullLogger<MetaStore>.Instance);
        meta.LoadCache();
        if (load) await meta.Refresh(default);
        var watches = new Watches(meta);
        var store = new StatusStore(meta, ch, watches, new CheckStore(ch), s, NullLogger<StatusStore>.Instance);
        if (load) await store.Load(default);
        var mail = new StatusMail(meta, store, new Protector(s, NullLogger<Protector>.Instance), NullLogger<StatusMail>.Instance);
        var passed = 0;
        return new(meta, store, mail, new(_ => { passed++; return Task.CompletedTask; }, store, mail, meta, s), new(store, mail, watches, meta, ch, null!, NullLogger<StatusWorker>.Instance), () => passed);
    }

    private void Put(StatusPage p) => _db.Set(StatusStore.PageKind, p.Id, JsonSerializer.Serialize(p));
    private void Put(Incident i) => _db.Set(StatusStore.IncidentKind, i.Id, JsonSerializer.Serialize(i));

    [Fact]
    public async Task Own_domain_never_reaches_the_application()
    {
        Put(Page(host: "status.example.com") with { Published = false });
        var a = await Server();
        foreach (var host in new[] { "status.example.com", "STATUS.example.com.", "status.example.com.:443" }) Assert.Equal(404, (await a.Ask(host, "/api/auth")).Response.StatusCode);
        Assert.Equal(0, a.Passed());
        // Veritabanı kapalıyken yeniden başlayan sunucu sayfaları henüz bilmez
        _db.Broken = true;
        var b = await Server(load: false);
        Assert.Equal(503, (await b.Ask("status.example.com.", "/api/auth")).Response.StatusCode);
        Assert.Equal(0, b.Passed());
        await b.Ask("logs.example.com", "/api/auth");
        Assert.Equal(1, b.Passed());
    }

    [Fact]
    public async Task Visitors_do_not_repeat_failing_queries()
    {
        _db.Set("monitor", "m1", JsonSerializer.Serialize(new Watch("m1", "m1", "http", true, "", "", "", [], default, Target: new("https://example.com"))));
        Put(Page() with { LogoHash = "0123456789abcdef" });
        var a = await Server();
        _db.BrokenTable = "checks";
        // İlk ziyaretçi dener; hemen ardından gelenler veritabanına gitmez
        await a.Ask("logs.example.com", "/status/p1");
        _db.Broken = true;
        await a.Ask("logs.example.com", "/status/p1/logo");
        var asked = _db.Asked;
        for (var i = 0; i < 5; i++) { Assert.Equal(503, (await a.Ask("logs.example.com", "/status/p1")).Response.StatusCode); Assert.Equal(503, (await a.Ask("logs.example.com", "/status/p1/logo")).Response.StatusCode); }
        Assert.Equal(asked, _db.Asked);
    }

    [Fact]
    public async Task Leaving_again_and_again_does_not_write_forever()
    {
        Put(Page());
        var a = await Server();
        var link = "?t=" + a.Mail.Seal("leave|p1|p1:someone");
        var wrote = 0;
        _db.Wrote = (kind, _) => { if (kind == StatusStore.SubKind) wrote++; };
        for (var i = 0; i < 5; i++) Assert.Equal(200, (await a.Ask("logs.example.com", "/status/p1/unsubscribe", link, "POST")).Response.StatusCode);
        Assert.Equal(429, (await a.Ask("logs.example.com", "/status/p1/unsubscribe", link, "POST")).Response.StatusCode);
        Assert.Equal(5, wrote);
        Assert.Equal(200, (await a.Ask("logs.example.com", "/status/p1/unsubscribe", "?t=" + a.Mail.Seal("leave|p1|p1:other"), "POST")).Response.StatusCode);
    }

    [Fact]
    public void Spellings_of_one_mailbox_share_a_limit()
    {
        Assert.All(["Ann.Lee@example.com", "annlee+1@example.com", "a.n.n.l.e.e+x+y@EXAMPLE.com"], x => Assert.Equal("annlee@example.com", StatusMath.Mailbox(x)));
        Assert.Equal("+x@example.com", StatusMath.Mailbox("+x@example.com"));
        Assert.NotEqual(StatusMath.Mailbox("ann@example.com"), StatusMath.Mailbox("ann@example.org"));
    }

    [Fact]
    public async Task A_server_that_lost_its_turn_sends_nothing_more()
    {
        _db.Set("channel", "post", JsonSerializer.Serialize(new { Id = "post", Name = "Post", Kind = "email", Enabled = true, From = "status@example.com", Host = "127.0.0.1", Port = 1 }));
        Put(Page() with { MailChannel = "post" });
        var at = DateTime.UtcNow.AddMinutes(-5);
        Put(Case("c1", at, updates: [new("u1", at, "investigating", "", true), new("u2", at.AddMinutes(1), "identified", "", true)]));
        var a = await Server();
        Assert.True(a.Mail.Ready(a.Store.ById("p1")!));
        // İlk gönderim sürerken kira başka sunucuya geçti
        _db.Wrote = (kind, key) => { if (key == "u1") _db.Set("lease", "status", JsonSerializer.Serialize(new { owner = "other", until = DateTime.UtcNow.AddMinutes(2).ToString("O") })); };
        await a.Worker.Work(default);
        Assert.Equal(["u1"], _db.Keys(StatusStore.MailKind));
    }

    [Fact]
    public async Task Deleted_incident_stays_deleted_and_old_ones_make_room()
    {
        _db.Set("monitor", "m1", JsonSerializer.Serialize(new Watch("m1", "m1", "http", true, "", "", "", [], default)));
        Put(Page() with { AutoIncidents = true });
        var old = DateTime.UtcNow.AddDays(-3);
        for (var i = 0; i < StatusStore.MaxIncidents; i++) Put(Case($"old{i:000}", old.AddMinutes(i), old.AddMinutes(i + 1)));
        _db.Firing = DateTime.UtcNow.AddMinutes(-10).ToString("O");
        var a = await Server();
        await a.Worker.Work(default);
        var opened = Assert.Single(a.Store.Incidents("p1"), i => i.Auto.Length > 0);
        Assert.Equal(StatusStore.MaxIncidents, a.Store.Incidents("p1").Count());
        Assert.DoesNotContain(a.Store.Incidents("p1"), i => i.Id == "old000");
        await a.Store.Forget(opened, default); await a.Store.Delete(opened, default);
        await a.Worker.Work(default);
        Assert.DoesNotContain(a.Store.Incidents("p1"), i => i.Auto.Length > 0);
        // Sonraki kesinti yeni bir olaydır
        _db.Firing = DateTime.UtcNow.AddMinutes(-9).ToString("O");
        await a.Worker.Work(default);
        Assert.Single(a.Store.Incidents("p1"), i => i.Auto.Length > 0);
    }

    [Fact]
    public void Outage_that_began_in_maintenance_waits_after_it()
    {
        var p = Page() with { AutoIncidents = true, AutoAfter = 2 };
        var on = new Dictionary<string, DateTime> { ["m1"] = Now.AddMinutes(-30) };
        List<Incident> all = [Case("c1", Now.AddHours(-1), Now, "maintenance")];
        List<Incident> Plan(DateTime at) => StatusWorker.Plan(p, all, on, new HashSet<string> { "m1" }, at, StatusText.Of("en"));
        Assert.Empty(Plan(Now.AddMinutes(1)));
        Assert.Equal(Now, Assert.Single(Plan(Now.AddMinutes(2))).From);
    }

    [Fact]
    public void Outage_is_announced_again_when_a_stopped_monitor_runs_again()
    {
        var p = Page() with { AutoIncidents = true, AutoAfter = 0 };
        var on = new Dictionary<string, DateTime> { ["m1"] = Now };
        List<Incident> Plan(List<Incident> all, bool runs, DateTime at, DateTime since) => StatusWorker.Plan(p, all, runs ? on : [], runs ? new HashSet<string> { "m1" } : [], at, StatusText.Of("en"), new Dictionary<string, DateTime> { ["m1"] = since });
        var opened = Assert.Single(Plan([], true, Now, Now.AddDays(-1)));
        var stopped = Assert.Single(Plan([opened], false, Now.AddMinutes(5), Now.AddMinutes(5)));
        // İlk yoklamanın sonucu beklenir
        Assert.Empty(Plan([stopped], true, Now.AddMinutes(10).AddSeconds(30), Now.AddMinutes(10)));
        Assert.Equal(Now.AddMinutes(10), Assert.Single(Plan([stopped], true, Now.AddMinutes(11), Now.AddMinutes(10))).From);
        var byHand = opened with { To = Now.AddMinutes(5), Updates = [new("u", Now, "resolved", "", false, "Ann")] };
        Assert.Empty(Plan([byHand], true, Now.AddMinutes(20), Now.AddMinutes(10)));
    }

    [Fact]
    public void Planned_work_is_not_downtime_of_a_job()
    {
        var today = DateOnly.FromDateTime(Now);
        Dictionary<DateOnly, Day> Bad(params (DateTime, DateTime)[] planned) => StatusMath.Seconds([(Now.AddHours(-4), true), (Now.AddHours(-1), false)], today, false, Now.Date.AddDays(-3), Now, planned);
        Assert.Equal(3 * 3600, Bad()[today].Bad);
        Assert.Equal(3600, Bad((Now.AddHours(-5), Now.AddHours(-3)), (Now.AddHours(-2), Now.AddHours(1)))[today].Bad);
        Assert.Equal(3 * 3600 - 600, Bad((Now.AddHours(-3), Now.AddHours(-3).AddMinutes(10)))[today].Bad);
        Assert.Equal(0, Bad((Now.AddHours(-6), Now))[today].Bad);
    }

    [Fact]
    public void Only_monitors_a_person_may_see_can_be_published()
    {
        Watch W(string id, string project) => new(id, id, "http", true, project, "", "", [], default);
        Watch[] all = [W("m1", "shop"), W("m2", "bank")];
        Assert.Equal(["m1"], StatusEndpoints.Mine(Scope.Of("shop"), all));
        Assert.Empty(StatusEndpoints.Mine(new([]), all));
        Assert.Equal(2, StatusEndpoints.Mine(Scope.All, all).Count);
    }
}
