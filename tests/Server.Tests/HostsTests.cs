using LogServer.Alerts;
using LogServer.Hosts;

namespace Server.Tests;

public class HostsTests
{
    private static readonly DateTime Now = new(2026, 5, 31, 12, 0, 0, DateTimeKind.Utc);
    private static Rule Make(string what, double limit = 90, int minutes = 5, string[]? hosts = null) => new("r1", "Watch", "host", true, "", "", "", limit, minutes, [], Host: new(what, hosts));
    private static HostStore.Point P(string metric, int minute, double value, string item = "", string part = "", string container = "", double? last = null) => new("default", "web-1", container, metric, item, part, Now.AddMinutes(minute), value, last ?? value);
    private static Dictionary<(string, string), NoticeData> None => [];
    private static Dictionary<(string, string), NoticeData> Open(string what, string host, string item = "") => new() { [(HostWatch.Problem(what, "default", item), host)] = new("Old name", "host", Problem: HostWatch.Problem(what, "default", item), Host: host, Metric: what, Detail: item) };

    // ---- hız

    [Fact]
    public void Hosts_rate_is_the_growth_per_second() => Assert.Equal(10, HostStore.Rate([(0, 1000), (60, 1600), (120, 2200)]));

    [Fact]
    public void Hosts_rate_after_a_reset_counts_from_zero() => Assert.Equal((600 + 300 + 600) / 180.0, HostStore.Rate([(0, 90_000), (60, 90_600), (120, 300), (180, 900)])!.Value, 6);

    [Fact]
    public void Hosts_rate_of_a_single_value_is_unknown() => Assert.Null(HostStore.Rate([(0, 5000)]));

    // Geçmiş dakikada bir, canlı ölçüm 15 saniyede bir gelir; son dakika da yarımdır. Hız hep saniyede 100
    [Fact]
    public void Hosts_rate_divides_by_the_time_between_the_values() => Assert.Equal(100, HostStore.Rate([(0, 0), (60, 6000), (165, 16_500), (172.5, 17_250)])!.Value, 6);

    [Fact]
    public void Hosts_rate_keeps_right_over_a_gap() => Assert.Equal(100, HostStore.Rate([(0, 0), (1000, 100_000), (1015, 101_500)])!.Value, 6);

    [Fact]
    public void Hosts_summaries_carry_the_real_moment_of_the_last_value()
    {
        var views = HostSql.Views("db").ToDictionary(v => v.Table, v => v.Query);
        Assert.Contains("max(ts) AS at", views["host_minutes"]);
        Assert.Contains("max(ts) AS at", views["host_tens"]);
        // Saati ileri olan makinenin değeri, saat düzelince son değer olarak kalmaz
        Assert.Contains("argMaxState(toJSONString(attrs), least(ts, now64(3, 'UTC')))", views["host_now"]);
        // Collector bellek payını her durum için ayrı yollar; yalnızca kullanılan sayılır
        Assert.All(views.Values, q => Assert.Contains("NOT (name = 'system.memory.utilization' AND attrs['state'] NOT IN ('', 'used'))", q));
    }

    // ---- son hal

    private static HostStore.Now N(string metric, double value, string item = "", string part = "", string container = "", string service = "host", int ago = 5) => new("default", service, "web-1", container, metric, item, part, Now.AddSeconds(-ago), value, "");

    [Fact]
    public void Hosts_machine_reported_by_two_senders_is_not_counted_twice()
    {
        var h = Assert.Single(HostStore.Fold([N("system.memory.usage", 60, part: "used", ago: 20), N("system.memory.usage", 40, part: "free", ago: 20), N("system.memory.usage", 61, part: "used", service: "collector"), N("system.memory.usage", 39, part: "free", service: "collector")], [], [], Now));
        Assert.Equal((61.0, 100.0, 0.61), (h.MemoryBytes!.Value, h.MemoryLimit!.Value, h.Memory!.Value));
    }

    [Fact]
    public void Hosts_unknown_speed_is_not_zero() => Assert.Null(Assert.Single(HostStore.Fold([N("system.uptime", 60)], [], [], Now)).Receive);

    [Fact]
    public void Hosts_last_container_of_a_machine_does_not_run_forever()
    {
        Assert.Equal("gone", Assert.Single(HostStore.Boxes([N("system.uptime", 60), N("container.state", 1, container: "api", ago: 600)], [])).State);
        Assert.Equal("running", Assert.Single(HostStore.Boxes([N("system.uptime", 60), N("container.state", 1, container: "api")], [])).State);
    }

    [Theory]
    [InlineData(1, 0, 60, "host_minutes")]
    [InlineData(24, 0, 300, "host_minutes")]
    [InlineData(24 * 7, 0, 3600, "host_tens")]
    [InlineData(1, 24 * 30, 600, "host_tens")] // dakikalıklar silinmiş, kısa aralık da on dakikalıktan okunur
    public void Hosts_chart_step_fits_the_range(int hours, int agoHours, int step, string table)
    {
        var to = Now.AddHours(-agoHours);
        Assert.Equal((step, table), HostStore.Plan(to.AddHours(-hours), to, Now, 14));
    }

    // ---- olağan dışı an

    [Fact]
    public void Hosts_quiet_machine_has_nothing_to_tell() => Assert.Empty(HostStore.Judge([P("system.cpu.utilization", 0, 0.4), P("system.cpu.utilization", 1, 0.5), P("system.memory.utilization", 0, 0.7), P("system.filesystem.utilization", 0, 0.6, "/")]));

    [Fact]
    public void Hosts_full_disk_and_the_minute_it_began()
    {
        var o = Assert.Single(HostStore.Judge([P("system.filesystem.utilization", 0, 0.88, "/"), P("system.filesystem.utilization", 1, 0.93, "/"), P("system.filesystem.utilization", 2, 0.97, "/")]));
        Assert.Equal(("disk", "/", 0.97, Now.AddMinutes(1)), (o.Kind, o.Item, o.Value, o.At));
    }

    [Fact]
    public void Hosts_memory_share_comes_from_the_parts_when_it_is_not_sent()
    {
        var o = Assert.Single(HostStore.Judge([P("system.memory.usage", 0, 95, part: "used"), P("system.memory.usage", 0, 5, part: "free")]));
        Assert.Equal(("memory", 0.95), (o.Kind, Math.Round(o.Value, 3)));
    }

    [Fact]
    public void Hosts_cpu_must_stay_busy_for_two_minutes()
    {
        Assert.Empty(HostStore.Judge([P("system.cpu.utilization", 0, 0.99), P("system.cpu.utilization", 1, 0.2)]));
        Assert.Equal("cpu", Assert.Single(HostStore.Judge([P("system.cpu.utilization", 0, 0.99), P("system.cpu.utilization", 1, 0.95)])).Kind);
    }

    [Fact]
    public void Hosts_container_restart_stop_and_memory()
    {
        Assert.Equal(("container_restarted", "api", Now.AddMinutes(1)), HostStore.Judge([P("container.restarts", 0, 2, container: "api"), P("container.restarts", 1, 3, container: "api")]).Select(o => (o.Kind, o.Item, o.At)).Single());
        // Yeniden kurulan kapsayıcıda sayaç artmaz, çalışma süresi düşer
        Assert.Equal("container_restarted", HostStore.Judge([P("container.uptime", 0, 900, container: "api"), P("container.uptime", 1, 20, container: "api")]).Single().Kind);
        Assert.Equal("container_stopped", HostStore.Judge([P("container.state", 0, 1, container: "api"), P("container.state", 1, 0, container: "api")]).Single().Kind);
        Assert.Equal("container_memory", HostStore.Judge([P("container.memory.usage", 0, 96, container: "api"), P("container.memory.limit", 0, 100, container: "api")]).Single().Kind);
        Assert.Empty(HostStore.Judge([P("container.memory.usage", 0, 96, container: "api")]));
    }

    [Fact]
    public void Hosts_line_for_the_packet() => Assert.Equal("web-1: disk / 97% full since 12:01 UTC, container api restarted at 12:02 UTC", HostText.Line(new("default", "web-1", [new("disk", "/", 0.97, Now.AddMinutes(1)), new("container_restarted", "api", 1, Now.AddMinutes(2))])));

    // ---- uyarılar

    [Fact]
    public void Hosts_each_machine_opens_and_closes_its_own_alert()
    {
        var r = Make("cpu");
        var o = HostWatch.Decide(r, r.Host!, [new("default", "web-1", "", true, 97), new("default", "web-2", "", true, 95), new("default", "web-3", "", false, 10)], Open("cpu", "web-2"), true);
        var one = Assert.Single(o);
        Assert.Equal(("firing", "web-1", "cpu", 97.0), (one.Status, one.Data.Host, one.Data.Metric, one.Data.Count));
        Assert.Equal(("resolved", "web-2"), HostWatch.Decide(r, r.Host!, [new("default", "web-2", "", false, 10)], Open("cpu", "web-2"), true).Select(x => (x.Status, x.Data.Host)).Single());
    }

    [Fact]
    public void Hosts_unknown_state_keeps_the_alert()
    {
        var r = Make("disk");
        Assert.Empty(HostWatch.Decide(r, r.Host!, [new("default", "web-1", "", null)], Open("disk", "web-1"), true));
        Assert.Empty(HostWatch.Decide(r, r.Host!, [new("default", "web-1", "", null)], None, true));
    }

    [Fact]
    public void Hosts_removed_machine_closes_its_alert()
    {
        var r = Make("down");
        var x = Assert.Single(HostWatch.Decide(r, r.Host!, [], Open("down", "web-1"), true));
        Assert.Equal(("resolved", "web-1", "Watch"), (x.Status, x.Data.Host, x.Data.Rule));
        // Düzeldiği bilinmiyor: "yeniden açık" denmez
        Assert.Equal("No longer watched: web-1", HostText.Of(new("n1", Now, "r1", "alert", "resolved", x.Data), "en").Title);
        var box = Make("container");
        Assert.Equal("No longer watched: api", HostText.Of(new("n1", Now, "r1", "alert", "resolved", HostWatch.Decide(box, box.Host!, [], Open("container", "web-1", "api"), true).Single().Data), "en").Title);
        Assert.Equal("Server is up again: web-1", HostText.Of(new("n1", Now, "r1", "alert", "resolved", HostWatch.Decide(r, r.Host!, [new("default", "web-1", "", false)], Open("down", "web-1"), true).Single().Data), "en").Title);
    }

    // Uyarılara seyrek bakılırken iki bakışın arası "sunucu ara verdi" sayılırsa kapalı uyarısı hiç açılmaz
    [Theory]
    [InlineData(15, 120)]
    [InlineData(600, 1800)]
    public void Hosts_slow_rounds_are_not_a_pause(int alertSeconds, int pause) => Assert.Equal(pause, HostWatch.Pause(alertSeconds).TotalSeconds);

    [Fact]
    public void Hosts_down_waits_after_a_start_and_skips_long_gone_machines()
    {
        var r = Make("down");
        Assert.Empty(HostWatch.Decide(r, r.Host!, [new("default", "web-1", "", true, 3)], None, settled: false));
        Assert.Single(HostWatch.Decide(r, r.Host!, [new("default", "web-1", "", true, 3)], None, settled: true));
        Assert.Empty(HostWatch.Decide(r, r.Host!, [new("default", "web-1", "", true, 9000, Fresh: false)], None, settled: true));
    }

    [Fact]
    public void Hosts_a_network_cut_does_not_send_hundreds_at_once()
    {
        var r = Make("down");
        Assert.Equal(50, HostWatch.Decide(r, r.Host!, [.. Enumerable.Range(0, 300).Select(i => new HostWatch.Reading("default", "web-" + i, "", true, 3))], None, true).Count);
    }

    [Fact]
    public void Hosts_value_around_the_limit_does_not_flap()
    {
        Assert.False(HostWatch.Over(89.9, 90, false));
        Assert.True(HostWatch.Over(90.1, 90, false));
        Assert.True(HostWatch.Over(88.5, 90, true));
        Assert.False(HostWatch.Over(88, 90, true));
    }

    [Theory]
    [InlineData("disks", 90, 5, "host_what")]
    [InlineData("disk", 0, 5, "host_percent")]
    [InlineData("cpu", 100, 5, "host_percent")]
    [InlineData("down", 0, 0, "host_minutes")]
    [InlineData("container", 0, 61, "host_minutes")]
    public void Hosts_rule_is_checked(string what, double limit, int minutes, string error) => Assert.Equal(error, Assert.Throws<ArgumentException>(() => HostRule.Checked(new(what), limit, minutes)).Message);

    [Fact]
    public void Hosts_rule_cleans_its_names() => Assert.Equal(["web-1", "web-2"], HostRule.Checked(new("down", [" web-1", "web-2", "web-1", ""]), 0, 5).Hosts!);

    [Theory]
    [InlineData("en")]
    [InlineData("tr")]
    [InlineData("zh")]
    [InlineData("fr")]
    public void Hosts_message_names_the_machine(string language)
    {
        var r = Make("disk");
        var d = Assert.Single(HostWatch.Decide(r, r.Host!, [new("default", "web-1", "", true, 97.44, "/var")], None, true)).Data;
        var (title, lines, path) = HostText.Of(new("n1", Now, "r1", "alert", "firing", d), language);
        Assert.Contains("web-1", title);
        Assert.Contains("97.4", title);
        Assert.Contains(lines, l => l.Contains("/var"));
        Assert.StartsWith("/hosts/web-1?", path);
    }

    // ---- gelen ölçümler

    [Fact]
    public void Hosts_application_metrics_carry_nothing_extra() => Assert.Null(HostSql.Tags([new("service.name", "web"), new("host.name", "web-1")]));

    [Fact]
    public void Hosts_machine_facts_are_written_once_on_uptime()
    {
        var tags = HostSql.Tags([new("os.description", "Debian 13"), new("ringpine.agent.version", "1.0"), new("host.arch", "amd64")])!;
        Dictionary<string, string> cpu = [], up = [];
        HostSql.Tag("system.cpu.utilization", tags, cpu);
        HostSql.Tag("system.uptime", tags, up);
        Assert.Empty(cpu);
        Assert.Equal("Debian 13", up["os.description"]);
    }

    [Fact]
    public void Hosts_container_id_is_short_and_point_values_win()
    {
        var tags = HostSql.Tags([new("container.name", "api"), new("container.id", new string('a', 64))])!;
        Dictionary<string, string> attrs = new() { ["container.name"] = "own" };
        HostSql.Tag("container.memory.usage", tags, attrs);
        Assert.Equal(("own", 12), (attrs["container.name"], attrs["container.id"].Length));
    }

    [Theory]
    [InlineData("eth0", true)]
    [InlineData("ens18", true)]
    [InlineData("lo", false)]
    [InlineData("veth12ab", false)]
    [InlineData("docker0", false)]
    [InlineData("br-1f2e", false)]
    public void Hosts_only_real_cards_count(string device, bool real) => Assert.Equal(real, HostSql.RealCard(device));

    [Theory]
    [InlineData("/", true)]
    [InlineData("/data", true)]
    [InlineData("C:", true)]
    [InlineData("/snap/core/1", false)]
    [InlineData("/run", false)]
    [InlineData("/runner", true)]
    public void Hosts_only_real_disks_count(string mount, bool real) => Assert.Equal(real, HostSql.RealDisk(mount));

    [Theory]
    [InlineData("sda1", false)]
    [InlineData("sda", true)]
    [InlineData("nvme0n1p2", false)]
    [InlineData("nvme0n1", true)]
    [InlineData("nvme1n1", true)]
    [InlineData("dm-10", true)]
    public void Hosts_partitions_are_not_counted_twice(string device, bool whole) => Assert.Equal(whole, HostSql.Whole(device, ["sda", "sda1", "nvme0n1", "nvme0n1p2", "nvme1n1", "dm-1", "dm-10"]));
}
