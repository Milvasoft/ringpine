using System.Text.Json;
using LogServer.Access;
using LogServer.Apm;
using LogServer.Query;

namespace Server.Tests;

public class ApmTests
{
    private static readonly DateTime Now = new(2026, 5, 31, 12, 0, 40, DateTimeKind.Utc);
    private static DateTime At(int h, int m) => new(2026, 5, 31, h, m, 0, DateTimeKind.Utc);
    private static List<JsonElement> Rows(string json) => [.. JsonDocument.Parse(json).RootElement.EnumerateArray()];

    [Fact]
    public void Spans_that_arrive_very_late_reach_the_map()
    {
        long W(int hour, int minute) => new DateTimeOffset(At(hour, minute)).ToUnixTimeSeconds();
        Assert.Equal([W(9, 10), W(9, 0)], CallMap.Grown(null, new() { [W(9, 0)] = 5, [W(9, 10)] = 2 }, At(12, 0))); // ilk bakış: pencereler boşken yazılmış olabilir
        var seen = new CallMap.Seen(At(8, 0), At(11, 50), new() { [W(9, 0)] = 5, [W(9, 10)] = 7 });
        Assert.Equal([W(10, 0), W(9, 10)], CallMap.Grown(seen, new() { [W(7, 50)] = 9, [W(9, 0)] = 5, [W(9, 10)] = 8, [W(10, 0)] = 1, [W(11, 50)] = 4 }, At(12, 0)));
        Assert.Equal([W(11, 50), W(11, 40)], CallMap.Grown(seen with { To = At(11, 40) }, new() { [W(9, 0)] = 5, [W(11, 40)] = 3, [W(11, 50)] = 4 }, At(12, 0))); // uzun aradan sonra
    }

    [Fact]
    public void Apm_first_run_starts_with_the_last_hour_then_goes_back_a_day()
    {
        CallMap.State? s = null;
        var windows = new List<(DateTime From, DateTime To)>();
        while (CallMap.Plan(s, Now) is { } p) { windows.Add((p.From, p.To)); s = p.Next; Assert.True(windows.Count < 1000); }
        Assert.Equal(At(11, 0), windows[0].From);
        Assert.Equal(At(12, 0), s!.Done);
        Assert.Equal(At(11, 50), s.Settled);
        Assert.Equal(At(12, 0).AddDays(-1), s.Back);
        Assert.All(windows, w => Assert.InRange((w.To - w.From).TotalMinutes, 1, 10));
        // Son 24 saatin her dakikası en az bir kez yazılmış olmalı
        for (var m = At(12, 0).AddDays(-1); m < At(12, 0); m = m.AddMinutes(1)) Assert.Contains(windows, w => w.From <= m && m < w.To);
    }

    [Fact]
    public void Apm_each_minute_is_written_again_after_ten_minutes()
    {
        var s = new CallMap.State(At(12, 0), At(11, 50), At(12, 0).AddDays(-2));
        var p = CallMap.Plan(s, Now.AddMinutes(1))!.Value;
        Assert.Equal((At(12, 0), At(12, 1)), (p.From, p.To));
        p = CallMap.Plan(p.Next, Now.AddMinutes(1))!.Value;
        Assert.Equal((At(11, 50), At(11, 51)), (p.From, p.To));
        Assert.Null(CallMap.Plan(p.Next, Now.AddMinutes(1)));
    }

    [Fact]
    public void Apm_long_stop_skips_what_is_older_than_a_day()
    {
        var p = CallMap.Plan(new(At(12, 0).AddDays(-9), At(12, 0).AddDays(-9), At(12, 0).AddDays(-10)), Now)!.Value;
        Assert.Equal(At(12, 0).AddDays(-1), p.From);
    }

    private const string Calls = """
        [{"project":"","service":"web","dir":"self","kind":"","peer":"","peer_project":"","system":"","n":"100","f":"2","d":[5,20,40]},
         {"project":"","service":"web","dir":"out","kind":"service","peer":"orders","peer_project":"","system":"","n":"80","f":"8","d":[4,15,30]},
         {"project":"","service":"web","dir":"out","kind":"service","peer":"billing","peer_project":"","system":"","n":"20","f":"0","d":[4,15,30]},
         {"project":"","service":"orders","dir":"out","kind":"db","peer":"shop","peer_project":"","system":"postgresql","n":"300","f":"0","d":[1,2,3]},
         {"project":"","service":"mailer","dir":"in","kind":"queue","peer":"mails","peer_project":"","system":"kafka","n":"7","f":"0","d":[1,2,3]}]
        """;
    private const string Shared = """[{"kind":"db","peer":"shop","system":"postgresql","n":"300","f":"0","d":[1,2,3]},{"kind":"queue","peer":"mails","system":"kafka","n":"7","f":"0","d":[1,2,3]}]""";

    [Fact]
    public void Apm_map_joins_services_databases_and_queues()
    {
        var (nodes, edges, more) = CallMap.Build(Rows(Calls), Rows(Shared), Scope.All, 200);
        Assert.Equal(0, more);
        Assert.Equal(["billing", "mailer", "mails", "orders", "shop", "web"], nodes.Select(n => n.Name).Order());
        Assert.Contains(edges, e => e.From == "service||web" && e.To == "service||orders" && e.Errors == 8);
        // Kuyruktan okuma: ok kuyruktan servise gider
        Assert.Contains(edges, e => e.From == "queue|kafka|mails" && e.To == "service||mailer");
        Assert.Equal(20, nodes.Single(n => n.Name == "web").Q![1]);
        Assert.Equal(4, CallMap.Build(Rows(Calls), Rows(Shared), Scope.All, 2).More);
    }

    [Fact]
    public void Apm_statement_matches_calls_on_every_shard()
    {
        Assert.Contains("FROM logs.spans", CallMap.Sql("logs", false));
        var many = CallMap.Sql("logs", true);
        Assert.Contains("INSERT INTO logs.call_minutes", many);
        Assert.Contains("GLOBAL ANY LEFT JOIN", many);
        Assert.DoesNotContain("FROM logs.spans", many);
    }

    [Fact]
    public void Apm_differences_are_ordered_and_small_ones_dropped()
    {
        var d = ApmQueries.Rank(Rows("""
            [{"k":"","v":"","a":"100","b":"1000"},
             {"k":"region","v":"eu","a":"55","b":"500"},{"k":"region","v":"us","a":"45","b":"500"},
             {"k":"version","v":"2.1","a":"90","b":"100"},{"k":"version","v":"2.0","a":"10","b":"900"},
             {"k":"host","v":"a","a":"50","b":"501"}]
            """));
        Assert.Equal(["version", "region"], d.Select(x => x.Field));
        Assert.Equal(new DifferentValue("2.1", 0.9, 0.1), d[0].Values[0]);
        Assert.Empty(ApmQueries.Rank([]));
    }

    [Fact]
    public void Apm_metric_filters_accept_only_columns_a_metric_has()
    {
        var m = new Measure("metric", "host = web-1 and region = eu", "cpu", Group: "region");
        Assert.Equal(m, m.Checked());
        foreach (var q in new[] { "level = error", "version = 2", "timeout" }) Assert.Equal("measure_filter", Assert.Throws<ArgumentException>(() => (m with { Query = q }).Checked()).Message);
        Assert.Equal("measure_filter", Assert.Throws<ArgumentException>(() => (m with { Group = "level" }).Checked()).Message);
        Assert.Equal("level = error", new Measure("logs", "level = error").Checked().Query);
    }
}
