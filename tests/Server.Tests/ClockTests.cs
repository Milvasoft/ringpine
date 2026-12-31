using LogServer.Hosts;

namespace Server.Tests;

public class ClockTests
{
    private static readonly DateTime Now = new(2026, 5, 31, 12, 0, 0, DateTimeKind.Utc);
    private readonly List<Clocks.Node> _nodes = [];
    private readonly List<Clocks.Slice> _slices = [];
    private readonly List<Clocks.Pair> _pairs = [];

    /// <param name="late">Dakika başına en küçük gecikme, saniye. Eksi: gelecekten.</param>
    private void Host(string host, double[] late, string service = "shop", int lines = 10, double early = 1)
    {
        _nodes.Add(new("", service, host, lines * late.Length, late.Order().ElementAt(late.Length / 10) * 1000, late.Count(x => x < -2), late.Count(x => x > 60)));
        _slices.AddRange(late.Select((x, i) => new Clocks.Slice("", service, host, Now.AddMinutes(i), lines, x < -2 ? (long)(lines * early) : 0, 1, x * 1000, x * 1000, x * 1000)));
    }

    private static double[] Same(double seconds, int minutes = 10) => [.. Enumerable.Range(0, minutes).Select(i => seconds + i % 3 * 0.2)];
    /// <summary>Çağrılanın saati çağırandan bu kadar saniye ileride; istek 100 ms, işi 60 ms sürer.</summary>
    private void Calls(string from, string to, double ahead, int count = 20) => _pairs.Add(new(("", from, ""), ("", to, ""), count, ahead * 1000 + 25, ahead * 1000 + 20, ahead * 1000 - 25, ahead * 1000 - 20));
    private List<ClockIssue> Judge() => Clocks.Judge(_nodes, _slices, _pairs, 30);
    private ClockIssue One() => Assert.Single(Judge());

    [Fact]
    public void Clock_ahead_is_found_by_lines_from_the_future()
    {
        Host("web-1", Same(0.1)); Host("auth-2", Same(-720));
        var x = One();
        Assert.Equal(("auth-2", "ahead", false, false), (x.Host, x.Kind, x.Zone, x.Moved));
        Assert.Equal(720, x.Seconds, 0.5);
        Assert.Equal("auth-2: its clock is about 12 min ahead, so its lines really happened about 12 min earlier than their time stamps say; subtract that before you read the order of events across servers.", HostText.Clock(x));
    }

    [Theory]
    [InlineData(1.9, false)]
    [InlineData(3, true)]
    public void Clock_ahead_counts_from_two_seconds(double ahead, bool found)
    {
        Host("web-1", Same(0.1)); Host("web-2", [.. Enumerable.Repeat(-ahead, 10)]);
        Assert.Equal(found, Judge().Count == 1);
    }

    [Fact]
    public void Clock_a_few_lines_from_the_future_are_not_a_wrong_clock()
    {
        Host("web-1", Same(0.1)); Host("jobs-1", Same(-600), early: 0.2);
        Assert.Empty(Judge());
    }

    [Fact]
    public void Clock_that_jumped_says_when()
    {
        Host("web-1", Same(0.1)); Host("web-2", [.. Same(0.1, 20), .. Same(-300, 5), .. Same(0.1, 5)]);
        var x = One();
        Assert.Equal((Now.AddMinutes(20), Now.AddMinutes(25)), (x.Since, x.Until));
        Assert.Contains("since 2026-05-31 12:20 UTC until 2026-05-31 12:25 UTC", HostText.Clock(x));
    }

    [Fact]
    public void Clock_behind_or_late_is_not_decided_without_traces()
    {
        Host("web-1", Same(0.1)); Host("web-2", Same(300));
        var x = One();
        Assert.Equal("unsure", x.Kind);
        Assert.Contains("about 5 min behind, or its lines are sent that much late; which of the two is not known", HostText.Clock(x));
    }

    [Fact]
    public void Clock_behind_is_decided_by_traces()
    {
        Host("web-1", Same(0.1)); Host("web-2", Same(300)); Calls("web-1", "web-2", -299);
        var x = One();
        Assert.Equal(("behind", 299.0, true), (x.Kind, x.Seconds, x.Traces));
    }

    [Fact]
    public void Clock_late_delivery_is_not_called_a_wrong_clock()
    {
        Host("web-1", Same(0.1)); Host("web-2", Same(300)); Calls("web-1", "web-2", 0);
        var x = One();
        Assert.Equal("late", x.Kind);
        Assert.Contains("its time stamps are right", HostText.Clock(x));
    }

    [Fact]
    public void Clock_offset_travels_along_the_calls()
    {
        // b ve c'nin gecikmesi bilinmiyor (satırları birikip geliyor)
        Host("a", Same(0.1)); Host("b", Same(20)); Host("c", Same(20)); Calls("a", "b", 0); Calls("b", "c", -8);
        var x = One();
        Assert.Equal(("c", "behind", 8.0), (x.Host, x.Kind, x.Seconds));
    }

    [Fact]
    public void Clock_two_servers_apart_when_neither_is_known()
    {
        Host("b", Same(20)); Host("c", Same(20)); Calls("b", "c", -8);
        var x = One();
        Assert.Equal(("b", "apart", "c"), (x.Host, x.Kind, x.Other));
        Assert.Contains("which of the two is wrong is not known", HostText.Clock(x));
    }

    [Fact]
    public void Clock_needs_many_calls()
    {
        Host("a", Same(0.1)); Host("b", Same(20)); Calls("a", "b", -8, 4);
        Assert.Empty(Judge());
    }

    [Fact]
    public void Clock_import_and_retry_raise_nothing()
    {
        Host("web-1", Same(0.1));
        Host("files", [.. Enumerable.Range(0, 20).Select(i => 86400.0 * 3 - i * 4000)]); // eski dosya: gecikme eriyor
        Host("again", [.. Enumerable.Range(0, 20).Select(i => 86400.0 + i * 60)]); // aynı dosya yeniden yollanıyor
        Host("once", [86400 * 9]);
        Host("retry", [.. Same(0.1, 8), 540, 400, 200, .. Same(0.1, 5)]);
        Host("batch", Same(28));
        Assert.Empty(Judge());
    }

    [Fact]
    public void Clock_import_inside_one_long_slice_raises_nothing()
    {
        Host("web-1", Same(0.1));
        _nodes.Add(new("", "shop", "files", 1000, 86_400_000, 0, 20));
        _slices.Add(new("", "shop", "files", Now, 1000, 0, 20, 86_400_000, 100_000_000, 120_000_000));
        Assert.Empty(Judge());
    }

    [Fact]
    public void Clock_common_delay_blames_nobody()
    {
        Host("web-1", Same(300)); Host("web-2", Same(301));
        Assert.Empty(Judge());
    }

    [Fact]
    public void Clock_of_the_log_server_itself()
    {
        Host("web-1", Same(-40)); Host("web-2", Same(-40.5));
        var x = One();
        Assert.Equal("all", x.Kind);
        Assert.Contains("ahead of the clock of this log server", HostText.Clock(x));
    }

    [Fact]
    public void Clock_of_one_service_is_not_the_clock_of_the_machine()
    {
        Host("web-1", Same(0.1)); Host("web-1", Same(-10_800), "legacy");
        var x = One();
        Assert.Equal(("web-1", "legacy", true, true), (x.Host, x.Service, x.Zone, x.Moved));
        var text = HostText.Clock(x);
        Assert.StartsWith("service legacy on web-1: its time stamps are about 3 h ahead (a round number of hours", text);
        Assert.Contains("stored its lines with the time of arrival", text);
    }

    [Fact]
    public void Clock_without_a_host_names_the_service()
    {
        Host("web-1", Same(0.1)); Host("", Same(-90), "worker"); Host("", Same(-90), "browser", early: 0.7); // tarayıcılar ayrı ayrı cihazlardır
        var x = One();
        Assert.Equal(("", "worker"), (x.Host, x.Service));
    }

    [Theory]
    [InlineData(5, "5 s")]
    [InlineData(180, "3 min")]
    [InlineData(200, "3 min 20 s")]
    [InlineData(12_610, "3 h 30 min")]
    [InlineData(864_000, "10 days")]
    public void Clock_size_reads_well(double seconds, string text) => Assert.Equal(text, HostText.Size(seconds));
}
