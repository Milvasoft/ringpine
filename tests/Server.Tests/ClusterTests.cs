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

    [Fact]
    public void The_second_copy_is_waited_for_only_while_it_takes_lines()
    {
        var ch = Db("http://a1:1,http://a2:1");
        var h = ch.Hosts[1];
        Assert.True(ClickHouse.Takes(h));
        Assert.False(ch.Away(h));
        ClickHouse.Drop(h, "Code: 319. DB::Exception: timeout");
        Assert.False(ClickHouse.Takes(h));
        Assert.True(ch.Away(h));
        Assert.Equal((1, 10_000), (h.State, h.Pause));
        // Aynı anda bekleyen öteki yazmalar arayı uzatmaz
        ClickHouse.Drop(h, "again");
        Assert.Equal((1, 10_000), (h.Drops, h.Pause));
        h.Joining = true;
        Assert.True(ClickHouse.Takes(h));
        Assert.True(ch.Away(h));
        ClickHouse.Drop(h, "still slow");
        Assert.Equal(20_000, h.Pause);
        h.State = 2; h.Bare = true;
        Assert.False(ClickHouse.Takes(h));
    }

    [Fact]
    public void A_copy_that_is_always_late_is_tried_ever_less_often()
    {
        var h = Db("http://a1:1,http://a2:1").Hosts[1];
        for (var i = 0; i < 12; i++) { h.Joining = true; ClickHouse.Drop(h, "late"); }
        Assert.Equal(300_000, h.Pause);
        // Uzun süre sağlam çalıştıktan sonra geç kalması yeni bir olaydır
        (h.State, h.FullAt) = (2, Environment.TickCount64 - 700_000);
        ClickHouse.Drop(h, "late");
        Assert.Equal(10_000, h.Pause);
    }

    [Fact]
    public void Three_copies_are_away_only_when_down()
    {
        var ch = Db("http://a1:1,http://a2:1,http://a3:1");
        ch.Hosts[1].State = 1;
        Assert.False(ch.Away(ch.Hosts[1]));
        ch.Hosts[1].State = 0;
        Assert.True(ch.Away(ch.Hosts[1]));
    }

    [Fact]
    public void Tables_filled_by_views_are_waited_for_too()
    {
        Assert.Equal(["patterns", "pattern_minutes", "durations", "versions"], Schema.Fed("logs").Take(4));
        Assert.Contains("requests", Schema.Fed("spans"));
        Assert.Contains("host_minutes", Schema.Fed("metrics"));
        Assert.Empty(Schema.Fed("meta"));
    }

    /// <summary>Yok olup boş diskle geri gelen sunucu yanıt verir ama yazılanlar artık onda değildir.</summary>
    [Theory]
    [InlineData(3600, 10_500, true)]
    [InlineData(5, 10_500, false)]
    [InlineData(10, 10_500, false)]
    [InlineData(11, 10_500, true)]
    public void A_server_that_started_after_the_write_does_not_vouch_for_it(double up, long since, bool stayed) => Assert.Equal(stayed, ClickHouse.Stayed(up, since));

    [Fact]
    public void The_first_row_of_a_batch_is_found_again()
    {
        var w = new System.Buffers.ArrayBufferWriter<byte>();
        var e = new LogServer.Ingest.LogEvent { Id = 77, Timestamp = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), TraceId = new string('a', 200), SpanId = "b1", Message = "m" };
        LogServer.Ingest.RowWriter.Write(w, e, "t");
        var log = LogServer.Ingest.RowWriter.Find(w.WrittenSpan, spans: false);
        Assert.Contains("id = {id:UInt64}", log.Where);
        Assert.Equal((77UL, 1767323045000000000L), ((ulong)log.Args["id"], (long)log.Args["ts"]));
        w.Clear();
        var step = new LogServer.Ingest.Span();
        (step.E.Timestamp, step.E.TraceId, step.E.SpanId) = (e.Timestamp, e.TraceId, e.SpanId);
        LogServer.Ingest.RowWriter.Write(w, step, e.Timestamp);
        var span = LogServer.Ingest.RowWriter.Find(w.WrittenSpan, spans: true);
        Assert.Equal((e.TraceId, "b1", 1767323045000000000L), ((string)span.Args["t"], (string)span.Args["s"], (long)span.Args["ts"]));
    }
}
