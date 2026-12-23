using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using LogServer.Ingest;
using Microsoft.Extensions.Logging.Abstractions;

namespace Server.Tests;

public class IngestSyslogTests
{
    private static readonly DateTime Now = new(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc);
    private static LogEvent P(string s, TimeZoneInfo? zone = null) => Syslog.Parse(Encoding.UTF8.GetBytes(s), Now, zone ?? TimeZoneInfo.Utc);
    private static string? A(LogEvent e, string k) => e.Attributes.Where(a => a.Key == k).Select(a => a.Value).FirstOrDefault();

    [Fact]
    public void Rfc5424()
    {
        var e = P("<165>1 2026-03-10T11:59:00.003Z web-1 checkout 812 ID47 [ex@32473 iut=\"3\" q=\"a \\\"b\\\" \\] c\"][trace trace_id=\"abc\"] \uFEFFPayment refused\n");
        Assert.Equal(("info", "web-1", "checkout", "Payment refused", "abc"), (e.Level, e.Host, e.Service, e.Message, e.TraceId));
        Assert.Equal(new DateTime(2026, 3, 10, 11, 59, 0, 3, DateTimeKind.Utc), e.Timestamp);
        Assert.Equal(("3", "a \"b\" ] c", "812", "ID47", "local4"), (A(e, "ex.iut"), A(e, "ex.q"), A(e, "pid"), A(e, "msgid"), A(e, "facility")));
    }

    [Fact]
    public void Rfc5424_with_empty_fields() { var e = P("<11>1 - - - - - - boom"); Assert.Equal(("error", "boom", Now, ""), (e.Level, e.Message, e.Timestamp, e.Host)); }

    [Theory]
    [InlineData("<34>Mar 10 11:14:15 mymachine su: 'su root' failed", "fatal", "mymachine", "su", "'su root' failed", "2026-03-10T11:14:15")]
    [InlineData("<30>Mar  1 01:02:03 box sshd[4123]: Accepted", "info", "box", "sshd", "Accepted", "2026-03-01T01:02:03")]
    [InlineData("<28>Dec 31 23:59:59 box cron[1]: late", "warn", "box", "cron", "late", "2025-12-31T23:59:59")]
    [InlineData("<27>Mar 10 11:14:15 nginx[7]: no host", "error", "", "nginx", "no host", "2026-03-10T11:14:15")]
    [InlineData("<13>2026-03-10T14:14:15.5+03:00 box app: iso time", "info", "box", "app", "iso time", "2026-03-10T11:14:15.5")]
    [InlineData("<189>123: *Mar 10 2026 11:46:11.123: %SYS-5-CONFIG_I: Configured", "info", "", "local7", "%SYS-5-CONFIG_I: Configured", "2026-03-10T11:46:11.123")]
    [InlineData("<13>just a text", "info", "", "user", "just a text", "2026-03-10T12:00:00")]
    [InlineData("ERROR no priority", "error", "", "unknown", "ERROR no priority", "2026-03-10T12:00:00")]
    public void Rfc3164(string line, string level, string host, string service, string message, string time)
    {
        var e = P(line);
        Assert.Equal((level, host, service, message), (e.Level, e.Host, e.Service, e.Message));
        Assert.Equal(DateTime.Parse(time, null, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal), e.Timestamp);
    }

    [Fact]
    public void Old_format_uses_the_zone() => Assert.Equal(new DateTime(2026, 3, 10, 11, 0, 0, DateTimeKind.Utc), P("<13>Mar 10 14:00:00 box app: x", TimeZoneInfo.CreateCustomTimeZone("t", TimeSpan.FromHours(3), "t", "t")).Timestamp);

    [Fact]
    public void Json_and_traces_in_the_message()
    {
        var j = P("<14>1 - h app - - - {\"level\":\"error\",\"msg\":\"inner\",\"user\":7}");
        Assert.Equal(("error", "inner", "app", "7"), (j.Level, j.Message, j.Service, A(j, "user")));
        var t = P("<11>1 - h app - - - IOException: x#012\tat A.b(A.java:12)");
        Assert.Equal("IOException: x", t.Message);
        Assert.Contains("\n\tat A.b", t.Exception);
    }

    [Fact]
    public void Random_text_never_fails()
    {
        var r = new Random(3);
        const string set = "<>[]=\"\\ 1:-JanMarT.\n\0é";
        for (var i = 0; i < 20_000; i++)
        {
            var s = string.Concat(Enumerable.Range(0, r.Next(0, 60)).Select(_ => set[r.Next(set.Length)]));
            P(i % 3 == 0 ? "<13>1 " + s : i % 3 == 1 ? "<13>Mar 10 11:14:15 " + s : s);
        }
    }

    private static async Task<List<string>> Receive(int piece, string all)
    {
        var got = new List<string>();
        await SyslogListener.Receive(new Slow(Encoding.UTF8.GetBytes(all), piece), m => { got.Add(Encoding.UTF8.GetString(m.Span)); return Task.CompletedTask; }, () => got.Add("BAD"), default);
        return got;
    }

    [Theory]
    [InlineData(1)] [InlineData(7)] [InlineData(5000)]
    public async Task Both_tcp_framings(int piece)
    {
        Assert.Equal(["<13>a\nb", "<13>ç", "<13>line", "12 monkeys", "<13>last"], await Receive(piece, "7 <13>a\nb6 <13>ç\n<13>line\r\n12 monkeys\n<13>last").ContinueWith(t => t.Result.Select(x => x.TrimEnd('\r')).ToList()));
        Assert.Equal(["<13>ok", "BAD"], await Receive(piece, "<13>ok\n999999999 <13>x"));
        Assert.Equal(["<13>ok", "BAD"], await Receive(piece, "<13>ok\n50 <13>cut off"));
        var big = new string('x', 100_000);
        Assert.Equal([big, "<13>after"], await Receive(piece == 1 ? 900 : piece, big + "\n<13>after\n"));
    }

    [Fact]
    public async Task Endless_line_closes_the_connection() => Assert.Equal(["BAD"], await Receive(60_000, new string('x', 2_000_000)));

    /// <summary>Veriyi küçük parçalar halinde veren akış.</summary>
    private sealed class Slow(byte[] b, int piece) : MemoryStream(b)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> to, CancellationToken ct = default) => base.ReadAsync(to.Length > piece ? to[..piece] : to, ct);
    }
}

public class IngestJsonTests
{
    private static List<LogEvent> P(string s) => PlainJson.Parse(Encoding.UTF8.GetBytes(s));
    private static string? A(LogEvent e, string k) => e.Attributes.Where(a => a.Key == k).Select(a => a.Value).FirstOrDefault();

    [Fact]
    public void One_record_cannot_grow_without_limit()
    {
        var e = P("{\"message\":\"m\"," + string.Join(',', Enumerable.Range(0, 200_000).Select(i => $"\"stack\":\"s{i}\",\"f{i}\":1")) + "}")[0];
        Assert.InRange(e.Exception.Length, 1, 110_000);
        Assert.InRange(e.Attributes.Count, 1, 10_000);
        Assert.Equal("m", e.Message);
    }

    [Fact]
    public void A_long_name_is_not_copied_for_every_field_under_it()
    {
        var e = P("{\"" + new string('k', 100_000) + "\":{" + string.Join(',', Enumerable.Range(0, 2000).Select(i => $"\"f{i}\":1")) + "}}")[0];
        Assert.All(e.Attributes, a => Assert.True(a.Key.Length < 300));
    }

    [Theory]
    [InlineData("""{"msg":"a"}""", 1)]
    [InlineData("""[{"msg":"a"},{"msg":"b"}]""", 2)]
    [InlineData("{\"msg\":\"a\"}\n{\"msg\":\"b\"}\n", 2)]
    [InlineData("""{"msg":"a"}{"msg":"b"} [{"msg":"c"}]""", 3)]
    [InlineData("[]", 0)]
    [InlineData("", 0)]
    public void Shapes(string s, int n) => Assert.Equal(n, P(s).Count);

    [Theory]
    [InlineData("5")] [InlineData("[1]")] [InlineData("{bad")] [InlineData("""[{"msg":"a"}""")]
    public void Not_objects(string s) => Assert.Throws<BadPayloadException>(() => P(s));

    [Fact]
    public void Usual_names()
    {
        var e = P("""{"Timestamp":"2026-03-10 11:00:00,250","Severity":"WARNING","MSG":"slow","serviceName":"pay","hostname":"h1","trace_id":"t1","spanId":"s1","err":{"type":"IOException","message":"disk","stack":"IOException: disk\n  at A.b"},"http":{"status":500},"tags":["a","b"],"env":"prod"}""")[0];
        Assert.Equal(("warn", "slow", "pay", "h1", "t1", "s1", "prod", "IOException"), (e.Level, e.Message, e.Service, e.Host, e.TraceId, e.SpanId, e.Env, e.ExceptionType));
        Assert.Equal(new DateTime(2026, 3, 10, 11, 0, 0, 250, DateTimeKind.Utc), e.Timestamp);
        Assert.StartsWith("IOException: disk", e.Exception);
        Assert.Equal(("500", "[\"a\",\"b\"]"), (A(e, "http.status"), A(e, "tags")));
    }

    [Theory]
    [InlineData("""{"level":30,"msg":"x"}""", "info")]
    [InlineData("""{"level":400,"level_name":"ERROR","message":"x"}""", "error")]
    [InlineData("""{"PRIORITY":"3","MESSAGE":"x"}""", "error")]
    [InlineData("""{"log":"2026-01-01 WARN disk\n"}""", "warn")]
    public void Levels(string s, string level) => Assert.Equal(level, P(s)[0].Level);

    [Fact]
    public void Weak_message_names_yield_to_a_real_one()
    {
        Assert.Equal("started", P("""{"event":"started","user":5}""")[0].Message);
        var e = P("""{"event":"user.login","message":"Ann signed in"}""")[0];
        Assert.Equal(("Ann signed in", "user.login"), (e.Message, A(e, "event")));
    }

    [Fact]
    public void Without_a_message_the_fields_are_shown_but_secrets_are_not()
    {
        var e = P("""{"action":"login","authorization":"abc","count":3}""")[0];
        Assert.Equal("action=login count=3", e.Message);
    }

    [Fact]
    public void Unreadable_time_stays_as_a_field() { var e = P("""{"time":"yesterday","msg":"x"}""")[0]; Assert.Equal("yesterday", A(e, "time")); Assert.True(DateTime.UtcNow - e.Timestamp < TimeSpan.FromMinutes(1)); }

    [Theory]
    [InlineData("1766397600", 2025)] [InlineData("1766397600000", 2025)] [InlineData("1766397600000000000", 2025)] [InlineData("1766397600.5", 2025)] [InlineData("10/Oct/2025:13:55:36 +0200", 2025)]
    public void Times(string s, int year) => Assert.Equal(year, Fields.Time(s)?.Year);

    [Theory]
    [InlineData("1e300")] [InlineData("NaN")] [InlineData("-5")] [InlineData("x")]
    public void Bad_times(string s) => Assert.Null(Fields.Time(s));
}

public class IngestHecTests
{
    private static (List<LogEvent> Events, HecParser.Problem? Bad) P(string s) => HecParser.Events(Encoding.UTF8.GetBytes(s));

    [Fact]
    public void Events_one_after_another()
    {
        var (l, bad) = P("""{"time":1766397600.25,"host":"h","source":"/var/log/app.log","sourcetype":"_json","event":"ERROR boom"}{"event":{"message":"m","level":"warn","time":1},"fields":{"service":"pay","region":"eu"},"time":"1766397601"}""");
        Assert.Null(bad);
        Assert.Equal(("ERROR boom", "error", "h", "app.log", 250), (l[0].Message, l[0].Level, l[0].Host, l[0].Service, l[0].Timestamp.Millisecond));
        Assert.Equal(("m", "warn", "pay", 2025), (l[1].Message, l[1].Level, l[1].Service, l[1].Timestamp.Year));
    }

    [Theory]
    [InlineData("", 5, null, 0)]
    [InlineData("""{"event":"a"}{"time":1}""", 12, 1, 1)]
    [InlineData("""{"event":" "}""", 13, 0, 0)]
    [InlineData("""{"event":"a"}{"event":"b"}{bad""", 6, 2, 2)]
    [InlineData("hello", 6, 0, 0)]
    public void Errors(string s, int code, int? number, int taken) { var (l, bad) = P(s); Assert.Equal((code, number, taken), (bad!.Code, bad.Event, l.Count)); }

    [Fact]
    public void Array_is_also_read() => Assert.Equal(2, P("""[{"event":"a"},{"event":"b"}]""").Events.Count);

    [Fact]
    public void Raw_keeps_stack_traces_together()
    {
        var (l, bad) = HecParser.Raw("first\r\nIOException: x\n\tat A.b(A.java:1)\nCaused by: y\n\nERROR last"u8, "h", "app");
        Assert.Null(bad);
        Assert.Equal(["first", "IOException: x", "ERROR last"], l.Select(e => e.Message));
        Assert.EndsWith("Caused by: y", l[1].Exception);
        Assert.Equal(("h", "app", "error"), (l[2].Host, l[2].Service, l[2].Level));
    }
}

public class IngestFirehoseTests
{
    internal static byte[] Gzip(byte[] b) { using var to = new MemoryStream(); using (var z = new GZipStream(to, CompressionMode.Compress)) z.Write(b); return to.ToArray(); }
    private static List<LogEvent> P(params byte[][] records) { var id = ""; var l = FirehoseParser.Parse(Encoding.UTF8.GetBytes("{\"requestId\":\"r1\",\"timestamp\":1,\"records\":[" + string.Join(',', records.Select(r => $"{{\"data\":\"{Convert.ToBase64String(r)}\"}}")) + "]}"), """{"commonAttributes":{"env":"prod"}}""", 1 << 20, ref id); Assert.Equal("r1", id); return l; }

    [Fact]
    public void A_record_that_only_looks_like_a_cloudwatch_packet_is_kept()
    {
        var l = P("{\"message\":\"app line\",\"messageType\":\"ORDER\",\"logGroup\":\"g\"}"u8.ToArray(), "{\"messageType\" \"logGroup\" broken"u8.ToArray());
        Assert.Equal(["app line", "{\"messageType\" \"logGroup\" broken"], l.Select(e => e.Message));
        Assert.Empty(P("{\"messageType\":\"CONTROL_MESSAGE\",\"logGroup\":\"g\",\"logEvents\":[{\"message\":\"probe\"}]}"u8.ToArray()));
    }

    [Fact]
    public void CloudWatch_logs()
    {
        var data = """{"messageType":"DATA_MESSAGE","owner":"123","logGroup":"/aws/lambda/checkout","logStream":"s","subscriptionFilters":["f"],"logEvents":[{"id":"1","timestamp":1766397600123,"message":"ERROR boom\n"},{"id":"2","timestamp":1766397600124,"message":"{\"level\":\"warn\",\"message\":\"inner\",\"service\":\"pay\"}"}]}""";
        var l = P(Gzip(Encoding.UTF8.GetBytes(data)), Gzip("""{"messageType":"CONTROL_MESSAGE","logGroup":"","logEvents":[{"id":"","timestamp":1,"message":"CWL CONTROL MESSAGE"}]}"""u8.ToArray()));
        Assert.Equal(2, l.Count);
        Assert.Equal(("ERROR boom", "error", "checkout", "prod", 123), (l[0].Message, l[0].Level, l[0].Service, l[0].Env, l[0].Timestamp.Millisecond));
        Assert.Equal(("inner", "warn", "pay"), (l[1].Message, l[1].Level, l[1].Service));
        Assert.Contains(l[1].Attributes, a => a is { Key: "aws.log_group", Value: "/aws/lambda/checkout" });
    }

    [Fact]
    public void Other_records() => Assert.Equal(["a", "b", "plain 1", "plain 2", "{not json"], P("""{"msg":"a"}{"msg":"b"}"""u8.ToArray(), "plain 1\nplain 2\n"u8.ToArray(), "{not json"u8.ToArray()).Select(e => e.Message));

    [Fact]
    public void Limits()
    {
        Assert.Throws<BadPayloadException>(() => P(Gzip(new byte[3 << 20])));
        var id = "";
        foreach (var bad in new[] { "{}", "[]", "x", """{"records":[{"data":"%%"}]}""", """{"records":[{"data":5}]}""", """{"records":[5]}""" }) Assert.Throws<BadPayloadException>(() => FirehoseParser.Parse(Encoding.UTF8.GetBytes(bad), "", 1000, ref id));
    }
}

public class IngestForwardTests
{
    // ---- küçük MessagePack yazıcısı
    private static byte[] S(string s) { var b = Encoding.UTF8.GetBytes(s); return b.Length < 32 ? [(byte)(0xa0 | b.Length), .. b] : [0xda, (byte)(b.Length >> 8), (byte)b.Length, .. b]; }
    private static byte[] Bin(byte[] b) => [0xc6, (byte)(b.Length >> 24), (byte)(b.Length >> 16), (byte)(b.Length >> 8), (byte)b.Length, .. b];
    private static byte[] Arr(params byte[][] x) => [(byte)(0x90 | x.Length), .. x.SelectMany(b => b)];
    private static byte[] Map(params (string K, byte[] V)[] x) => [(byte)(0x80 | x.Length), .. x.SelectMany(p => S(p.K).Concat(p.V))];
    private static byte[] U32(uint n) => [0xce, (byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n];
    private static readonly byte[] At = [0xd7, 0, .. U32(1766397600)[1..], .. U32(250_000_000)[1..]];
    private static byte[] Rec(string m) => Map(("log", S(m)), ("k8s", Map(("pod", S("p1")), ("n", [0xd1, 0xff, 0x00]))), ("list", Arr([1], S("x"), [0xc0], [0xc3])));

    [Fact]
    public void A_small_message_cannot_fill_the_memory()
    {
        // Ad olarak iç içe eşleme: her katta tırnaklar ikiye katlanırdı
        byte[] key = S("k");
        for (var i = 0; i < 28; i++) key = [0x81, .. key, 0xc0];
        Assert.Throws<BadPayloadException>(() => P(Arr(S("app"), At, [0x81, .. S("m"), .. key]), out _));
        Assert.Throws<BadPayloadException>(() => P(Arr(S("app"), At, [0x81, .. key, 0xc0]), out _));
        // Uzun ad, altındaki her alan için yeniden kopyalanmaz
        var many = Enumerable.Range(0, 2000).SelectMany(i => S("f" + i).Append((byte)1)).ToArray();
        var e = P([0x93, .. S("app"), .. At, 0x81, .. S(new string('k', 60_000)), 0xde, 2000 >> 8, 2000 & 255, .. many], out _)[0];
        Assert.All(e.Attributes, a => Assert.True(a.Key.Length < 300));
    }

    [Fact]
    public void Tiny_entries_are_counted_against_the_shared_memory()
    {
        long held = 0;
        var chunk = "";
        byte[] entries = [.. Enumerable.Repeat((byte[])[0x92, 0x00, 0x80], 20_000).SelectMany(b => b)];
        var m = Arr(S("app"), Bin(IngestFirehoseTests.Gzip(entries)), Map(("compressed", S("gzip")), ("chunk", S("c1"))));
        using (var room = new Room(n => { held += n; return true; }, n => held -= n, 1000))
        {
            Assert.Equal(20_000, ForwardParser.Parse(m, 1 << 20, DateTime.UtcNow, ref chunk, room).Count);
            Assert.True(held >= 20_000 * 200 - 1000);
        }

        Assert.Equal(0, held);
        using var full = new Room(_ => false, _ => { }, 1000);
        Assert.Throws<QueueFullException>(() => ForwardParser.Parse(m, 1 << 20, DateTime.UtcNow, ref chunk, full));
    }

    [Fact]
    public void Same_content_under_another_tag_or_sender_is_not_a_repeat()
    {
        byte[] M(string tag) => Arr(S(tag), At, Rec("x"));
        var id = ForwardSession.Id("10.0.0.1", M("a"), "c1");
        Assert.Equal(id, ForwardSession.Id("10.0.0.1", M("a"), "c1"));
        Assert.NotEqual(id, ForwardSession.Id("10.0.0.1", M("b"), "c1"));
        Assert.NotEqual(id, ForwardSession.Id("10.0.0.2", M("a"), "c1"));
    }

    [Fact]
    public async Task Received_lines_are_written_when_the_server_stops()
    {
        using var stop = new CancellationTokenSource();
        var saved = new List<string>();
        var m = new MemoryStream(Arr(S("app"), At, Rec("kept")));
        var session = new ForwardSession(m, "", 32 << 20, async (e, _, _, ct) =>
        {
            if (saved.Count == 0 && !stop.IsCancellationRequested) { stop.Cancel(); await Task.Delay(1000, ct); } // kuyruk doluyken kapanış
            ct.ThrowIfCancellationRequested();
            saved.AddRange(e.Select(x => x.Message));
            return true;
        }, _ => true, _ => { }, new(), NullLogger.Instance);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.Run(stop.Token));
        Assert.Equal(["kept"], saved);
    }

    [Fact]
    public void An_unfinished_message_has_one_deadline()
    {
        Assert.Equal(60_000, Port.Left(1000, 0, 1000));
        Assert.Equal(1_000, Port.Left(1000, 4, 60_001)); // yeni bayt süreyi baştan başlatmaz
        Assert.Equal(0, Port.Left(1000, 4, 500_000));
        Assert.True(Port.Left(1000, 32 << 20, 500_000) > 60_000); // büyük ileti yavaş hattan da geçer
    }

    private static List<LogEvent> P(byte[] b, out string chunk) { chunk = ""; return ForwardParser.Parse(b, 1 << 20, DateTime.UtcNow, ref chunk); }

    [Fact]
    public void All_modes()
    {
        var entries = Arr(At, Rec("ERROR one")).Concat(Arr(Arr(At, Map()), Rec("two"))).ToArray();
        foreach (var m in new[]
        {
            Arr(S("app"), Arr(Arr(At, Rec("ERROR one")), Arr(At, Rec("two"))), Map(("chunk", S("c1")))),
            Arr(S("app"), Bin(entries), Map(("size", [2]), ("chunk", S("c1")))),
            Arr(S("app"), Bin(IngestFirehoseTests.Gzip(entries)), Map(("compressed", S("gzip")), ("chunk", S("c1")))),
        })
        {
            var l = P(m, out var chunk);
            Assert.Equal("c1", chunk);
            Assert.Equal(["ERROR one", "two"], l.Select(e => e.Message));
            Assert.Equal(("error", "app", 250), (l[0].Level, l[0].Service, l[0].Timestamp.Millisecond));
            Assert.Contains(l[0].Attributes, a => a is { Key: "k8s.n", Value: "-256" });
            Assert.Contains(l[0].Attributes, a => a is { Key: "list", Value: "[1,\"x\",null,true]" });
        }

        var one = P(Arr(S("app"), U32(1766397600), Rec("single")), out var none);
        Assert.Equal(("single", "", 2025), (one[0].Message, none, one[0].Timestamp.Year));
    }

    [Fact]
    public void Refused_content_still_names_the_chunk()
    {
        var chunk = "";
        Assert.Throws<BadPayloadException>(() => ForwardParser.Parse(Arr(S("m"), Bin([1, 2]), Map(("fluent_signal", [1]), ("chunk", S("c9")))), 1000, DateTime.UtcNow, ref chunk));
        Assert.Equal("c9", chunk);
        Assert.Throws<BadPayloadException>(() => P(Arr(S("m"), Bin(IngestFirehoseTests.Gzip(new byte[3 << 20])), Map(("compressed", S("gzip")))), out _));
    }

    [Fact]
    public void Random_bytes_never_crash()
    {
        var r = new Random(5);
        var good = Arr(S("app"), Arr(Arr(At, Rec("ERROR one"))), Map(("chunk", S("c1"))));
        for (var i = 0; i < 30_000; i++)
        {
            var b = i % 2 == 0 ? (byte[])good.Clone() : new byte[r.Next(1, 80)];
            if (i % 2 == 1) r.NextBytes(b); else for (var k = 0; k < 3; k++) b[r.Next(b.Length)] = (byte)r.Next(256);
            try { P(b, out _); } catch (BadPayloadException) { }
            try { new MsgPackFrame().Find(b); } catch (BadPayloadException) { }
        }

        // Derin iç içe dizi yığını taşırmaz
        Assert.Throws<BadPayloadException>(() => P([0x93, .. S("t"), .. U32(1), 0x81, .. S("a"), .. Enumerable.Repeat((byte)0x91, 100_000), 1], out _));
    }

    [Fact]
    public void Frame_is_found_piece_by_piece()
    {
        var m = Arr(S("app"), Bin(new byte[500]), Map(("chunk", S("c1"))));
        var f = new MsgPackFrame();
        for (var i = 0; i < m.Length; i++) Assert.Equal(0, f.Find(m.AsSpan(0, i)));
        Assert.Equal(m.Length, f.Find((byte[])[.. m, 0x93]));
    }

    private static async Task<(List<string> Saved, byte[] Answer)> Talk(string key, Func<Stream, Task> client, Func<List<LogEvent>, UInt128, bool>? store = null)
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var saved = new List<string>();
        using var c = new TcpClient();
        await c.ConnectAsync((IPEndPoint)l.LocalEndpoint);
        using var s = await l.AcceptTcpClientAsync();
        using var t = new CancellationTokenSource(20_000);
        var held = 0L;
        var server = Task.Run(async () =>
        {
            await new ForwardSession(s.GetStream(), key, 32 << 20, (e, id, _, _) => { var ok = store?.Invoke(e, id) ?? true; if (ok) saved.AddRange(e.Select(x => x.Message)); return Task.FromResult(ok); }, n => { Interlocked.Add(ref held, n); return true; }, n => Interlocked.Add(ref held, -n), new(), NullLogger.Instance).Run(t.Token);
            s.Client.Shutdown(SocketShutdown.Send);
        });
        var mine = c.GetStream();
        await client(mine);
        c.Client.Shutdown(SocketShutdown.Send);
        var rest = new MemoryStream();
        await mine.CopyToAsync(rest, t.Token);
        await server;
        Assert.Equal(0, held); // ayrılan yerin tamamı geri verilir
        return (saved, rest.ToArray());
    }

    [Fact]
    public async Task Ack_comes_only_after_the_lines_are_stored()
    {
        var m = Arr(S("app"), Arr(Arr(At, Rec("one"))), Map(("chunk", S("c1"))));
        var (saved, answer) = await Talk("", async s => { await s.WriteAsync(Arr(S("app"), At, Rec("zero"))); foreach (var b in m) await s.WriteAsync((byte[])[b]); });
        Assert.Equal(["one", "zero"], saved.Order());
        Assert.Equal([0x81, .. S("ack"), 0xda, 0, 2, (byte)'c', (byte)'1'], answer);
        Assert.Empty((await Talk("", s => s.WriteAsync(m).AsTask(), (_, _) => false)).Answer);
    }

    [Fact]
    public async Task Message_larger_than_the_buffer()
    {
        var text = new string('x', 60_000);
        var entries = Enumerable.Range(0, 20).SelectMany(_ => Arr(At, Map(("log", S(text))))).ToArray();
        var (saved, answer) = await Talk("", async s => { var m = Arr(S("app"), Bin(entries), Map(("chunk", S("c1")))); await s.WriteAsync(m); await s.WriteAsync(Arr(S("app"), At, Rec("after"))); });
        Assert.Equal(21, saved.Count);
        Assert.NotEmpty(answer);
    }

    [Theory]
    [InlineData("secret-key", true)]
    [InlineData("other", false)]
    public async Task Shared_key(string mine, bool allowed)
    {
        byte[] pong = [], nonce = [];
        static string Hash(params byte[][] x) => Convert.ToHexStringLower(SHA512.HashData([.. x.SelectMany(b => b)]));
        byte[] salt = [1, 2, 3], me = "client"u8.ToArray(), key = Encoding.UTF8.GetBytes(mine);
        var (saved, _) = await Talk("secret-key", async s =>
        {
            var b = new byte[4096];
            var n = await s.ReadAsync(b);
            nonce = Helo(b.AsSpan(0, n));
            await s.WriteAsync(Arr(S("PING"), S("client"), Bin(salt), S(Hash(salt, me, nonce, key)), S(""), S("")));
            n = await s.ReadAsync(b);
            pong = b[..n];
            if (allowed) await s.WriteAsync(Arr(S("app"), At, Rec("in")));
        });
        Assert.Equal(allowed ? ["in"] : [], saved);
        var (ok, name, digest) = Pong(pong);
        Assert.Equal(allowed, ok);
        Assert.Equal(allowed ? Hash(salt, Encoding.UTF8.GetBytes(name), nonce, key) : "", digest);

        static byte[] Helo(ReadOnlySpan<byte> b) { var r = new MsgPack(b); Assert.Equal(2, r.Array()); Assert.Equal("HELO", r.Text()); r.Next(out _, out var pairs); Assert.Equal(3, pairs); Assert.Equal("nonce", r.Text()); return r.Bytes().ToArray(); }
        static (bool, string, string) Pong(byte[] b) { var r = new MsgPack(b); Assert.Equal(5, r.Array()); Assert.Equal("PONG", r.Text()); var ok = r.Value() == "true"; r.Skip(); return (ok, r.Text(), r.Text()); }
    }
}

public class IngestTlsTests
{
    private static (X509Certificate2 Cert, string Pem) Make(string name, X509Certificate2? by = null, bool ca = false)
    {
        using var k = RSA.Create(2048);
        var q = new CertificateRequest("CN=" + name, k, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        q.CertificateExtensions.Add(new X509BasicConstraintsExtension(ca, false, 0, true));
        if (!ca) q.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new("1.3.6.1.5.5.7.3.1"), new("1.3.6.1.5.5.7.3.2")], false));
        var (from, to) = (DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(by is null ? 30 : 20));
        using var made = by is null ? q.CreateSelfSigned(from, to) : q.Create(by, from, to, RandomNumberGenerator.GetBytes(8)).CopyWithPrivateKey(k);
        return (X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable), made.ExportCertificatePem() + "\n" + k.ExportPkcs8PrivateKeyPem());
    }

    [Fact]
    public async Task Only_senders_with_a_certificate_of_the_authority()
    {
        var dir = Directory.CreateTempSubdirectory("ingest-tls").FullName;
        try
        {
            var ca = Make("ca", ca: true); var other = Make("other", ca: true);
            var server = Make("localhost", ca.Cert); var good = Make("sender", ca.Cert); var bad = Make("sender", other.Cert);
            File.WriteAllText(Path.Combine(dir, "server.pem"), server.Pem);
            File.WriteAllText(Path.Combine(dir, "ca.pem"), ca.Cert.ExportCertificatePem());
            var tls = new PortTls(Path.Combine(dir, "server.pem"), "", Path.Combine(dir, "ca.pem"), NullLogger.Instance);
            Assert.Equal("hello", await Send(tls, good.Cert));
            Assert.Null(await Send(tls, bad.Cert));
            Assert.Null(await Send(tls, null));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task A_certificate_renewed_before_its_key_is_picked_up()
    {
        var dir = Directory.CreateTempSubdirectory("ingest-tls").FullName;
        try
        {
            string cert = Path.Combine(dir, "c.pem"), key = Path.Combine(dir, "k.pem");
            static (string Cert, string Key) Split(string pem) { var i = pem.IndexOf("-----BEGIN PRIVATE KEY", StringComparison.Ordinal); return (pem[..i], pem[i..]); }
            var (one, two) = (Split(Make("one").Pem), Split(Make("two").Pem));
            File.WriteAllText(cert, one.Cert); File.WriteAllText(key, one.Key);
            var tls = new PortTls(cert, key, "", NullLogger.Instance);
            Assert.Equal("CN=one", await Name(tls));
            File.WriteAllText(cert, two.Cert); File.SetLastWriteTimeUtc(cert, DateTime.UtcNow.AddMinutes(1));
            Assert.Equal("CN=one", await Name(tls));
            File.WriteAllText(key, two.Key); File.SetLastWriteTimeUtc(key, DateTime.UtcNow.AddMinutes(1));
            Assert.Equal("CN=two", await Name(tls));
        }
        finally { Directory.Delete(dir, true); }

        static async Task<string> Name(PortTls tls)
        {
            using var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            using var c = new TcpClient();
            await c.ConnectAsync((IPEndPoint)l.LocalEndpoint);
            using var s = await l.AcceptTcpClientAsync();
            await using var mine = new SslStream(c.GetStream());
            var server = tls.Accept(s.GetStream(), default);
            await mine.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "x", RemoteCertificateValidationCallback = (_, _, _, _) => true });
            await using var _ = await server;
            return mine.RemoteCertificate!.Subject;
        }
    }

    private static async Task<string?> Send(PortTls tls, X509Certificate2? mine)
    {
        using var stop = new CancellationTokenSource(20_000);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var got = new TaskCompletionSource<string?>();
        var listen = Port.Listen(socket, tls, async (s, from, ct) => { Assert.Equal("127.0.0.1", from); using var r = new StreamReader(s); got.TrySetResult(await r.ReadToEndAsync(ct)); }, stop.Token);
        try
        {
            using var c = new TcpClient();
            await c.ConnectAsync((IPEndPoint)socket.LocalEndPoint!);
            await using var s = new SslStream(c.GetStream());
            await s.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = (_, _, _, _) => true, ClientCertificates = mine is null ? null : [mine], LocalCertificateSelectionCallback = mine is null ? null : (_, _, _, _, _) => mine }, stop.Token);
            await s.WriteAsync("hello"u8.ToArray(), stop.Token);
            await s.ShutdownAsync();
            c.Client.Shutdown(SocketShutdown.Send);
            if (await s.ReadAsync(new byte[1], stop.Token) == 0 && !got.Task.IsCompleted) await Task.WhenAny(got.Task, Task.Delay(500));
        }
        catch (Exception e) when (e is IOException or System.Security.Authentication.AuthenticationException) { }
        finally { await stop.CancelAsync(); try { await listen; } catch (OperationCanceledException) { } }
        return got.Task.IsCompletedSuccessfully ? got.Task.Result : null;
    }
}
