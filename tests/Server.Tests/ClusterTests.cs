using LogServer.Storage;

namespace LogServer.Tests;

public class ClusterTests
{
    [Theory]
    [InlineData("Code: 60. DB::Exception: no table", "Code: 60. DB::Exception: no table")]
    [InlineData("\r\n__exception__\r\nabcdef\r\nCode: 394. DB::Exception: cancelled\r\n", "Code: 394. DB::Exception: cancelled\r\n")]
    [InlineData("{\"data\":[\"Code: 1\"\r\n__exception__\r\nx\r\nCode: 241. DB::Exception: memory", "Code: 241. DB::Exception: memory")]
    [InlineData("\n upstream timed out", "upstream timed out")]
    [InlineData("", "")]
    public void TheReasonOfADatabaseErrorIsFound(string body, string expected) => Assert.Equal(expected, ClickHouse.Reason(body));

    private static ClickHouse Db(string url) => new(new Settings { ClickHouseUrl = url });

    [Fact]
    public void Address_lists_replicas_and_shards()
    {
        var ch = Db("http://a1:8123, http://a2:8123;http://b1:8123/");
        Assert.True(ch.Cluster);
        Assert.Equal(2, ch.Shards);
        Assert.Equal([(0, 0, "http://a1:8123"), (0, 1, "http://a2:8123"), (1, 0, "http://b1:8123")], ch.Hosts.Select(h => (h.Shard, h.Replica, h.Url)));
        Assert.False(Db("http://one:8123").Cluster);
    }

    [Fact]
    public void A_batch_always_goes_to_the_same_shard_while_it_is_up()
    {
        var ch = Db("http://a:1;http://b:1;http://c:1");
        var first = Enumerable.Range(0, 3000).Select(i => ch.Pick("s" + i)).ToArray();
        Assert.Equal(first, Enumerable.Range(0, 3000).Select(i => ch.Pick("s" + i)));
        Assert.All(first.CountBy(x => x), g => Assert.InRange(g.Value, 800, 1200));
        ch.Hosts[1].State = 0;
        var next = Enumerable.Range(0, 3000).Select(i => ch.Pick("s" + i)).ToArray();
        Assert.DoesNotContain(1, next);
        Assert.All(first.Zip(next).Where(x => x.First != 1), x => Assert.Equal(x.First, x.Second));
    }

    [Fact]
    public void A_replica_that_is_behind_is_used_only_when_no_other_is_left()
    {
        var ch = Db("http://a1:1,http://a2:1");
        Assert.Equal(0, ch.Active(0).Replica);
        ch.Hosts[0].State = 1;
        Assert.Equal(1, ch.Active(0).Replica);
        ch.Hosts[1].State = 0;
        Assert.Equal(0, ch.Active(0).Replica);
    }
}
