using LogServer.Storage;
using System.Buffers;
using System.Text;
using LogServer;
using LogServer.Ingest;
using LogServer.Query;
using Microsoft.Extensions.Logging.Abstractions;

namespace Server.Tests;

public class PatternTests
{
    [Theory]
    [InlineData(3600, 3600, 12, 24)]
    [InlineData(900, 900, 7, 14)]
    [InlineData(3600, 300, 22, 24)]
    [InlineData(86400, 1209600, 2, 24)]
    [InlineData(60, 60, 1, 2)]
    public void Trend_parts_follow_window_lengths(double before, double after, int split, int parts) => Assert.Equal((split, parts), LogServer.Query.LogQueries.TrendParts(before, after));

    [Theory]
    [InlineData("User 42 signed in from 10.0.0.7", "User 981 signed in from 203.0.113.20")]
    [InlineData("GET /api/orders/9312/items took 14ms", "GET /api/orders/77/items took 2031ms")]
    [InlineData("Order ORD-18273 failed", "Order ORD-9 failed")]
    [InlineData("trace 0af7651916cd43dd8448eb211c80319c done", "trace deadbeefdeadbeefdeadbeefdeadbeef done")]
    [InlineData("Column 'discount_v2' missing", "Column 'price' missing")]
    [InlineData("sizes 1, 2, 3 ok", "sizes 4, 5 ok")]
    [InlineData("mail <email:1a2b3c4d> bounced", "mail <email:99998888> bounced")]
    public void Same_pattern(string a, string b) => Assert.Equal(PatternExtractor.Normalize(a), PatternExtractor.Normalize(b));

    [Theory]
    [InlineData("GET /api/orders/9312 failed", "GET /api/users/9312 failed")]
    [InlineData("Payment captured", "Payment refused")]
    [InlineData("can't open file", "can't close file")]
    public void Different_pattern(string a, string b) => Assert.NotEqual(PatternExtractor.Normalize(a), PatternExtractor.Normalize(b));

    [Fact]
    public void Interpolated_text_sent_as_template_is_still_one_pattern()
    {
        var a = new LogEvent { Template = "Thumbnail for upload ebc75012 could not be made", Message = "x" }; var b = new LogEvent { Template = "Thumbnail for upload 25e71212 could not be made", Message = "x" };
        Assert.Equal("Thumbnail for upload <*> could not be made", PatternExtractor.Apply(a)); PatternExtractor.Apply(b);
        Assert.Equal(a.PatternId, b.PatternId);
        Assert.Equal("Item {0} of 3", PatternExtractor.Apply(new LogEvent { Template = "Item {0} of 3", Message = "x" }));
    }

    [Fact]
    public void Keeps_endpoint_and_version_segment() => Assert.Equal("GET /api/v1/orders/<*>/items", PatternExtractor.Normalize("GET /api/v1/orders/9312/items"));

    [Fact]
    public void Generic_catch_message_is_split_by_exception()
    {
        var a = new LogEvent { Message = "Unhandled exception", Exception = "System.NullReferenceException: x\n   at Shop.A.B() in /src/A.cs:line 4" };
        var b = new LogEvent { Message = "Unhandled exception", Exception = "System.TimeoutException: x\n   at Shop.C.D() in /src/C.cs:line 9" };
        PatternExtractor.Apply(a); PatternExtractor.Apply(b);
        Assert.NotEqual(a.PatternId, b.PatternId);
    }

    [Fact]
    public void Line_number_change_keeps_the_pattern()
    {
        LogEvent E(int line) => new() { Message = "boom", Exception = $"System.InvalidOperationException: x\n   at Shop.A.B() in /src/A.cs:line {line}" };
        var a = E(10); var b = E(14);
        PatternExtractor.Apply(a); PatternExtractor.Apply(b);
        Assert.Equal(a.PatternId, b.PatternId);
    }

    [Fact]
    public void Limiter_counts_overflow()
    {
        var l = new PatternLimiter(2);
        Assert.True(l.Admit("", "s", 1)); Assert.True(l.Admit("", "s", 2)); Assert.False(l.Admit("", "s", 3)); Assert.True(l.Admit("", "s", 1)); Assert.True(l.Admit("", "other", 3));
        Assert.Equal(1, l.Overflow);
    }

    [Fact]
    public void Level_is_part_of_the_pattern()
    {
        var ok = new LogEvent { Message = "HTTP GET /a responded 200", Level = "info" };
        var bad = new LogEvent { Message = "HTTP GET /a responded 500", Level = "error" };
        PatternExtractor.Apply(ok); PatternExtractor.Apply(bad);
        Assert.NotEqual(ok.PatternId, bad.PatternId);
    }
}

public class StackTests
{
    [Theory]
    [InlineData("System.NullReferenceException: x\n   at System.Linq.Enumerable.First()\n   at Shop.Cart.Apply(Cart c) in /src/Cart.cs:line 142\n   at Shop.Handler.Run() in /src/Handler.cs:line 5", "System.NullReferenceException", "/src/Cart.cs", 142, "Shop.Cart.Apply")]
    [InlineData("TypeError: Cannot read properties of undefined\n    at Object.parse (node:internal/x:1:2)\n    at applyCoupon (/app/src/cart.js:42:15)\n    at run (/app/src/index.js:9:1)", "TypeError", "/app/src/cart.js", 42, "applyCoupon")]
    [InlineData("Traceback (most recent call last):\n  File \"/app/main.py\", line 10, in run\n    pay()\n  File \"/app/pay.py\", line 33, in pay\n    charge()\n  File \"/usr/lib/python3/site-packages/x.py\", line 3, in charge\n    raise\nValueError: bad amount", "ValueError", "/app/pay.py", 33, "pay")]
    [InlineData("java.lang.IllegalStateException: no stock\n\tat java.base/java.util.Optional.get(Optional.java:1)\n\tat com.shop.Stock.take(Stock.java:88)\n\tat com.shop.Main.main(Main.java:3)", "java.lang.IllegalStateException", "Stock.java", 88, "com.shop.Stock.take")]
    [InlineData("panic: runtime error: index out of range\n\ngoroutine 1 [running]:\nmain.pick(0x1)\n\t/app/pick.go:17 +0x1d\nmain.main()\n\t/app/main.go:5 +0x1", "panic", "/app/pick.go", 17, "main.pick")]
    [InlineData("RuntimeException: db down\n#0 /app/vendor/x/Y.php(3): Y->q()\n#1 /app/src/Repo.php(55): Repo->find(1)\n#2 {main}", "RuntimeException", "/app/src/Repo.php", 55, "Repo->find")]
    [InlineData("NoMethodError: undefined method `x' for nil\n/usr/lib/ruby/gems/a.rb:3:in `y'\n/app/lib/cart.rb:21:in `apply'", "NoMethodError", "/app/lib/cart.rb", 21, "apply")]
    public void Finds_type_and_app_frame(string stack, string type, string file, int line, string fn)
    {
        var e = new LogEvent { Exception = stack };
        StackParser.Fill(e);
        Assert.Equal((type, file, (uint)line, fn), (e.ExceptionType, e.SourceFile, e.SourceLine, e.SourceFunction));
    }

    [Theory]
    [InlineData("    at ", "a", " (", "b")]
    [InlineData(".rb:", "\n", "a.rb:", " ")]
    [InlineData(".go:\na", "()", "x", "(")]
    [InlineData("X:line \n    at ", " ", "x\u0001", " ")]
    public void A_hostile_stack_does_not_hold_up_the_intake(string start, string a, string middle, string b)
    {
        var e = new LogEvent { Exception = start + string.Concat(Enumerable.Repeat(a, 30_000)) + middle + string.Concat(Enumerable.Repeat(b, 30_000)) };
        var watch = System.Diagnostics.Stopwatch.StartNew();
        StackParser.Fill(e);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"{watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void A_long_line_does_not_hide_the_real_frame()
    {
        var e = new LogEvent { Exception = "TypeError: " + new string('x', 5000) + "\n\n    at total (src/cart.ts:5:3)\n    at main (src/app.ts:9:1)" };
        StackParser.Fill(e);
        Assert.Equal(("src/cart.ts", 5u, "total"), (e.SourceFile, e.SourceLine, e.SourceFunction));
    }
}

public class MaskerTests
{
    private readonly Masker _m = new(Encoding.UTF8.GetBytes("test-key"));

    [Theory]
    [InlineData("login password=hunter22 ok", "hunter22")]
    [InlineData("Authorization: Bearer abcdefghijklmnop", "abcdefghijklmnop")]
    [InlineData("postgres://app:s3cretpw@db:5432/x", "s3cretpw")]
    [InlineData("jwt eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0In0.abcDEF123", "eyJhbGciOiJIUzI1NiJ9")]
    [InlineData("mail to ayse.yilmaz@example.com sent", "ayse.yilmaz@example.com")]
    [InlineData("card 4111 1111 1111 1111 declined", "4111 1111 1111 1111")]
    [InlineData("iban TR330006100519786457841326 ok", "TR330006100519786457841326")]
    [InlineData("tckn 10000000146 ok", "10000000146")]
    [InlineData("{\"client_secret\": \"zzzYYY111\"}", "zzzYYY111")]
    [InlineData("your token: 482913 is valid for 5 minutes", "482913")] // tek kullanımlık şifre
    [InlineData("password: 123456 'x'", "123456")]
    [InlineData("password: admin:falseflag1", "falseflag1")]
    public void Masks(string text, string secret) => Assert.DoesNotContain(secret, _m.Text(text));

    [Theory]
    [InlineData("Order 12345678901 created")]
    [InlineData("card number 1234567890123456 is not valid")]
    [InlineData("the password is required")]
    [InlineData("token expired for request")]
    [InlineData("control-looking token: 128247 '</s>' was not marked")]
    [InlineData("dbPassword: version:false")]
    [InlineData("took 1500 ms at 2026-12-22T10:11:12.123Z")]
    public void Leaves_normal_text(string text) => Assert.Equal(text, _m.Text(text));

    [Fact]
    public void Same_value_same_alias_and_idempotent()
    {
        var a = _m.Text("user a@b.com");
        Assert.Equal(a, _m.Text("user a@b.com"));
        Assert.Equal(a, _m.Text(a));
        Assert.NotEqual(a, _m.Text("user c@b.com"));
        Assert.NotEqual(a, new Masker(Encoding.UTF8.GetBytes("other")).Text("user a@b.com"));
    }

    [Fact]
    public void Output_pass_keeps_aliases_and_ids()
    {
        var once = _m.Text("password=hunter2 for a@b.com");
        Assert.Equal(once, _m.Text(once));
        Assert.Equal(once, _m.Output(once));
        for (ulong id = 1643708706409971714; id < 1643708706409971714 + 200; id++) Assert.Equal($"id {id}", _m.Output($"id {id}"));
        Assert.DoesNotContain("x@y.com", _m.Output("mail x@y.com"));
    }

    [Theory]
    [InlineData("4111111111111111", true)]
    [InlineData("5500 0000 0000 0004", true)]
    [InlineData("378282246310005", true)]
    [InlineData("9792030394440796", true)]
    [InlineData("1643708706409971717", false)]
    [InlineData("0000000000000000", false)]
    public void Card_needs_a_known_network(string text, bool card) => Assert.Equal(card, Masker.IsCard(text));

    [Fact]
    public void Masks_secret_attributes()
    {
        var e = new LogEvent { Message = "x" };
        e.Attributes.Add(new("db.password", "abc")); e.Attributes.Add(new("ApiKey", "abc")); e.Attributes.Add(new("tokens_used", "42"));
        _m.Mask(e);
        Assert.StartsWith("<secret:", e.Attributes[0].Value); Assert.StartsWith("<secret:", e.Attributes[1].Value); Assert.Equal("42", e.Attributes[2].Value);
    }
}

public class QueryTests
{
    private static (string Sql, Dictionary<string, object> Args) C(string q) { var a = new Dictionary<string, object>(); return (QueryLang.Compile(q, a).Sql, a); }

    [Theory]
    [InlineData("level >= warn", "level IN")]
    [InlineData("service = checkout and not level = info", "NOT level =")]
    [InlineData("StatusCode >= 500", "toFloat64OrNull")]
    [InlineData("id in (1, 2)", "OR")]
    [InlineData("payment in progress", "hasAllTokens")]
    [InlineData("http://localhost:8080/x", "hasAllTokens")]
    [InlineData("has(OrderId)", "mapContains")]
    public void Compiles(string q, string part) => Assert.Contains(part, C(q).Sql);

    // Rakamlı kelime metin dizininde yoktur: oraya sorulursa hep boş döner
    [Theory]
    [InlineData("timeout", true, false)]
    [InlineData("8f3a", false, true)]
    [InlineData("\"retry 12 of order\"", true, true)]
    [InlineData("OrderId = A17", false, true)]
    [InlineData("path = \"/api/v2/orders\"", true, true)]
    public void Numbers_are_never_asked_from_the_word_index(string q, bool words, bool numbers)
    {
        var (sql, a) = C(q);
        Assert.Equal(words, sql.Contains("hasAllTokens(")); Assert.Equal(numbers, sql.Contains("indexHint("));
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(sql, @"hasAllTokens\([^{]*\{(\w+):")) Assert.DoesNotContain((List<string>)a[m.Groups[1].Value], t => t.Any(char.IsAsciiDigit));
        Assert.DoesNotContain("indexHint", LogServer.Query.QueryLang.Compile(q, [], false).Sql);
    }

    [Theory]
    [InlineData("a and (")]
    [InlineData("\"open")]
    [InlineData("level =")]
    [InlineData("a in (")]
    [InlineData("pattern = abc")]
    [InlineData(")")]
    public void Reports_syntax_errors(string q) => Assert.Throws<QuerySyntaxException>(() => C(q));

    [Theory]
    [InlineData("'; DROP TABLE logs; --")]
    [InlineData("x = \"'; DROP TABLE logs\"")]
    [InlineData("a{b} = 1 or DROP")]
    public void Never_puts_user_text_in_sql(string q) { try { Assert.DoesNotContain("DROP", C(q).Sql); } catch (QuerySyntaxException) { } }

    [Fact]
    public void Summary_only_when_all_fields_are_in_the_summary_table()
    {
        Assert.True(QueryLang.Compile("service = a and level >= warn", []).SummaryOnly);
        Assert.False(QueryLang.Compile("service = a and timeout", []).SummaryOnly);
        Assert.False(QueryLang.Compile("host = a", []).SummaryOnly);
    }
}

public class ParserTests
{
    [Theory]
    [InlineData("{\"@m\":\"a\",\"AppName\":\"shop-api\",\"Environment\":\"test\"}", "shop-api", "test")]
    [InlineData("{\"@m\":\"a\",\"Application\":\"shop\",\"AppName\":\"other\"}", "shop", "")]
    [InlineData("{\"@m\":\"a\",\"AppName\":\"other\",\"Application\":\"shop\"}", "shop", "")]
    [InlineData("{\"@m\":\"a\",\"service_name\":\"shop\",\"deployment_environment\":\"prod\"}", "shop", "prod")]
    [InlineData("{\"@m\":\"a\",\"service\":\"shop\",\"environment\":\"prod\"}", "shop", "prod")]
    public void Names_that_seq_clients_use_become_the_service(string line, string service, string env)
    {
        var e = Assert.Single(ClefParser.Parse(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(line))));
        Assert.Equal((service, env), (e.Service, e.Env));
    }

    [Fact]
    public void Otlp_json_metrics()
    {
        var (rows, n) = OtlpMetrics.ParseJson(Encoding.UTF8.GetBytes("""{"resourceMetrics":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"a"}}]},"scopeMetrics":[{"metrics":[{"name":"cpu","gauge":{"dataPoints":[{"timeUnixNano":"1766361600000000000","asDouble":0.5}]}},{"name":"req","sum":{"isMonotonic":true,"aggregationTemporality":2,"dataPoints":[{"asInt":"7"}]}},{"name":"lat","unit":"ms","histogram":{"aggregationTemporality":1,"dataPoints":[{"count":"4","sum":10}]}}]}]}]}"""), new("k", "k", "shop"));
        Assert.Contains("\"project\":\"shop\"", rows);
        Assert.Equal(3, n);
        Assert.Contains("\"value\":0.5", rows);
        Assert.Contains("\"value\":7", rows);
        Assert.Contains("\"kind\":\"counter\"", rows);
        Assert.Contains("\"kind\":\"histogram_delta\",\"unit\":\"ms\",\"value\":10,\"count\":4", rows);
        Assert.Throws<BadPayloadException>(() => OtlpMetrics.ParseJson("{oops"u8.ToArray(), IngestKey.Env));
    }

    private static List<LogEvent> P(string s) => ClefParser.Parse(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(s)));

    [Theory]
    [InlineData("""{"@mt":"[{ServiceName}] Started","ServiceName":"Dispatcher","AppName":"jobs-api"}""", "jobs-api", "", "[Dispatcher] Started")]
    [InlineData("""{"@mt":"[{ServiceName}] Started","AppName":"jobs-api","ServiceName":"Dispatcher"}""", "jobs-api", "", "[Dispatcher] Started")]
    [InlineData("""{"@mt":"{AppName} is ready","AppName":"jobs-api"}""", "jobs-api", "", "jobs-api is ready")]
    [InlineData("""{"@mt":"Started","ServiceName":"jobs-api","AppName":"x"}""", "jobs-api", "", "Started")]
    [InlineData("""{"@mt":"GET {Scheme}://{Host}{PathBase}{Path}{QueryString}","Scheme":"http","Host":"shop.example","PathBase":"","Path":"/a","QueryString":"","MachineName":"m1","Application":"shop"}""", "shop", "m1", "GET http://shop.example/a")]
    public void A_name_inside_the_sentence_is_not_the_application(string line, string service, string host, string message)
    {
        var e = P(line)[0];
        Assert.Equal((service, host, message), (e.Service, e.Host, e.Message));
    }

    [Theory]
    [InlineData("POST", 3, "server.address=api.example.com;url.full=https://api.example.com/a/1", "POST api.example.com")]
    [InlineData("GET", 3, "http.url=https://old.example.com/a", "GET old.example.com")]
    [InlineData("HTTP GET", 3, "net.peer.name=db.local", "GET db.local")]
    [InlineData("GET", 2, "url.path=/api/v1/orders/8f14e45f-ceea/lines;http.response.status_code=200", "GET /api/v1/orders/{id}/lines")]
    [InlineData("GET", 2, "url.path=/wp-login.php;http.response.status_code=404", "GET (no route)")]
    [InlineData("GET", 2, "http.target=/cart?token=x", "GET /cart")]
    [InlineData("GET", 2, "http.route=/a/{x};url.path=/a/1", "GET /a/{x}")]
    [InlineData("GET", 2, "", "GET")]
    [InlineData("GET /cart", 2, "url.path=/cart/1", "GET /cart")]
    [InlineData("checkout", 3, "server.address=x", "checkout")]
    public void A_span_named_only_after_its_method_says_what_it_calls(string name, int kind, string attrs, string expected)
    {
        var list = string.Join(',', attrs.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(a => a.Split('=', 2)).Select(a => $$$"""{"key":"{{{a[0]}}}","value":{"stringValue":"{{{a[1]}}}"}}"""));
        var spans = OtlpTraces.ParseJson(Encoding.UTF8.GetBytes($$"""{"resourceSpans":[{"scopeSpans":[{"spans":[{"traceId":"0af7651916cd43dd8448eb211c80319c","spanId":"b7ad6b7169203331","name":"{{name}}","kind":{{kind}},"attributes":[{{list}}]}]}]}]}"""));
        Assert.Equal(expected, spans[0].E.Message);
    }

    [Fact]
    public void Otlp_record_attributes_do_not_replace_the_resource()
    {
        var e = OtlpParser.ParseJson(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes("""{"resourceLogs":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"shop"}}]},"scopeLogs":[{"logRecords":[{"body":{"stringValue":"a"},"attributes":[{"key":"ServiceName","value":{"stringValue":"Dispatcher"}},{"key":"Version","value":{"stringValue":"2"}},{"key":"Host","value":{"stringValue":"h"}}]}]}]}]}""")))[0];
        Assert.Equal(("shop", "2", "h"), (e.Service, e.Version, e.Host));
        Assert.Contains(e.Attributes, a => a is { Key: "ServiceName", Value: "Dispatcher" });
    }

    [Theory]
    [InlineData("log.iostream", "service", "shop-api", "", "shop-api")]
    [InlineData("log.iostream", "Application", "shop-api", "", "shop-api")]
    [InlineData("log.iostream", "ServiceName", "Dispatcher", "[{ServiceName}] Started", "backend")]
    [InlineData("log.iostream", "service", "", "", "backend")]
    [InlineData("log.file.path", "service", "shop-api", "", "shop-api")]
    [InlineData("thread.name", "service", "shop-api", "", "backend")]
    public void Agent_lines_keep_the_name_the_application_writes(string source, string key, string value, string template, string expected)
    {
        var e = OtlpParser.ParseJson(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes($$$"""{"resourceLogs":[{"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"backend"}},{"key":"container.name","value":{"stringValue":"shop-backend"}}]},"scopeLogs":[{"logRecords":[{"body":{"stringValue":"Started"},"attributes":[{"key":"{{{source}}}","value":{"stringValue":"stdout"}},{"key":"{{{key}}}","value":{"stringValue":"{{{value}}}"}},{"key":"message_template.text","value":{"stringValue":"{{{template}}}"}}]}]}]}]}""")))[0];
        Assert.Equal(expected, e.Service);
    }

    [Fact]
    public void Clef_renders_template_and_formats()
    {
        var e = P("""{"@t":"2026-12-22T10:00:00.5Z","@mt":"Took {Elapsed:0.0} ms for {@User} {{x}}","@r":["12.3"],"Elapsed":12.345,"User":{"Id":4}}""")[0];
        Assert.Equal("Took 12.3 ms for {@User} {x}", e.Message);
        Assert.Contains(e.Attributes, a => a is { Key: "User.Id", Value: "4" });
        Assert.Equal(12.345, e.DurationMs);
    }

    [Fact]
    public void Pino_numeric_level_and_epoch() { var e = P("""{"level":50,"time":1766397600000,"msg":"x"}""")[0]; Assert.Equal("error", e.Level); Assert.Equal(2025, e.Timestamp.Year); }

    [Theory]
    [InlineData("{bad")]
    [InlineData("[1]")]
    [InlineData("{\"@t\":\"not a date\"}")]
    public void Bad_payload(string s) => Assert.Throws<BadPayloadException>(() => P(s));

    [Fact]
    public void Otlp_random_bytes_never_crash()
    {
        var r = new Random(7);
        for (var i = 0; i < 20_000; i++)
        {
            var b = new byte[r.Next(1, 200)];
            r.NextBytes(b);
            if (i % 2 == 0) b[0] = 10;
            try { OtlpParser.ParseProtobuf(b); OtlpMetrics.Parse(b, IngestKey.Env); } catch (BadPayloadException) { }
            try { OtlpTraces.ParseProtobuf(b); } catch (BadPayloadException) { }
            try { LokiParser.ParseProtobuf(b, 1 << 20); } catch (BadPayloadException) { }
            try { ElasticParser.Parse(b); } catch (BadPayloadException) { }
            try { GelfParser.ParseLines(b); } catch (BadPayloadException) { }
        }
    }
}

public class ForeignTests
{
    [Fact]
    public void Snappy_copies_can_overlap()
    {
        // "abab…": 2 baytlık parça, ardından iki geriden 8 bayt kopya
        Assert.Equal("ababababab"u8.ToArray(), Snappy.Unpack([10, 1 << 2, (byte)'a', (byte)'b', (8 - 4) << 2 | 1, 2], 100));
        Assert.Throws<BadPayloadException>(() => Snappy.Unpack([10, 1 << 2, (byte)'a', (byte)'b', (8 - 4) << 2 | 1, 3], 100)); // başlangıçtan öncesi
        Assert.Throws<BadPayloadException>(() => Snappy.Unpack([0xff, 0xff, 0xff, 0xff, 7, 0], 100)); // yer ayırmadan reddedilir
        Assert.Throws<BadPayloadException>(() => Snappy.Unpack([5, 0, (byte)'a'], 100));
    }

    [Theory]
    [InlineData("2026-01-01 10:00 [ERROR] boom", "error")]
    [InlineData("level=warn msg=x", "warn")]
    [InlineData("I read about an error somewhere", "error")]
    [InlineData("terrors and informations", "info")]
    [InlineData("plain", "info")]
    public void Level_is_read_from_the_text(string line, string level) => Assert.Equal(level, Foreign.Finish(new LogEvent { Message = line }).Level);

    [Fact]
    public void Json_that_is_data_stays_as_it_is() => Assert.Equal("{\"a\":1}", Foreign.Finish(new LogEvent { Message = "{\"a\":1}" }).Message);

    [Fact]
    public void Labels() => Assert.Equal([new("a", "x,}\"y"), new("b", "")], LokiParser.Labels("""{a="x,}\"y", b=""}"""));
}

public class QueueTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "q-" + Guid.NewGuid().ToString("N"));
    private Settings S(long max = 1 << 30) => new() { DataDir = _dir, FlushMs = 50, QueueMaxBytes = max, MinFreeDiskBytes = 0 };
    public void Dispose() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

    [Fact]
    public async Task Few_rows_wait_while_nobody_reads()
    {
        var readers = new Readers();
        var s = S();
        s.FlushQuietMs = 60_000;
        await using var q = new DiskQueue(s, NullLogger<DiskQueue>.Instance, readers);
        await q.AppendAsync("a"u8.ToArray(), 1, default, default);
        await Task.Delay(400);
        Assert.False(q.Sealed.TryPeek(out _));
        readers.Seen(); // biri bakınca bekleyen satırlar hemen gider
        Assert.Equal(1, (await q.Sealed.ReadAsync(new CancellationTokenSource(5000).Token)).Rows);
        await q.AppendAsync("b"u8.ToArray(), 1, default, default);
        Assert.Equal(1, (await q.Sealed.ReadAsync(new CancellationTokenSource(5000).Token)).Rows);
    }

    [Fact]
    public async Task Many_rows_do_not_wait()
    {
        var s = S();
        s.FlushQuietMs = 60_000;
        await using var q = new DiskQueue(s, NullLogger<DiskQueue>.Instance, new Readers());
        await q.AppendAsync(new byte[2 << 20], 1, default, default);
        Assert.Equal(1, (await q.Sealed.ReadAsync(new CancellationTokenSource(5000).Token)).Rows);
    }

    [Fact]
    public async Task Acknowledged_rows_survive_restart_and_torn_tail_is_ignored()
    {
        var q = new DiskQueue(S(), NullLogger<DiskQueue>.Instance);
        await Task.WhenAll(Enumerable.Range(0, 200).Select(i => q.AppendAsync(Encoding.UTF8.GetBytes("row" + i), 1, default, default)));
        await q.DisposeAsync();
        var last = Directory.GetFiles(Path.Combine(_dir, "queue"), "*.wal").Order().Last();
        await using (var f = new FileStream(last, FileMode.Append)) f.Write([200, 0, 0, 0, 1, 0, 0, 0, 1, 2]); // çökmede yarım kalan kayıt
        await using var q2 = new DiskQueue(S(), NullLogger<DiskQueue>.Instance);
        Assert.Equal(200, q2.RecoveredRows);
        var rows = new HashSet<string>();
        while (q2.Sealed.TryRead(out var seg)) { foreach (var (d, _, _) in DiskQueue.Read(seg.Path)) rows.Add(Encoding.UTF8.GetString(d)); q2.Complete(seg); }
        Assert.Equal(200, rows.Count);
        Assert.Equal((0, 0), (q2.Rows, q2.Bytes));
    }

    [Fact]
    public async Task Repeated_batch_is_written_once_even_after_a_restart()
    {
        var data = "row"u8.ToArray();
        var q = new DiskQueue(S(), NullLogger<DiskQueue>.Instance);
        var both = await Task.WhenAll(q.AppendAsync(data, 1, 7, default), q.AppendAsync(data, 1, 7, default)); // istemci zaman aşımından sonra yeniden yollarken ilki hâlâ yazılıyor
        Assert.Equal([true, false], both.OrderDescending());
        Assert.False(await q.AppendAsync(data, 1, 7, default));
        Assert.True(await q.AppendAsync(data, 1, 8, default));
        await q.DisposeAsync();
        var q2 = new DiskQueue(S(), NullLogger<DiskQueue>.Instance); // veri hâlâ kuyrukta
        Assert.False(await q2.AppendAsync(data, 1, 7, default));
        while (q2.Sealed.TryRead(out var seg)) q2.Complete(seg);
        await q2.DisposeAsync();
        await using var q3 = new DiskQueue(S(), NullLogger<DiskQueue>.Instance); // veri taşındı, kimlik duruyor
        Assert.Equal(0, q3.RecoveredRows);
        Assert.False(await q3.AppendAsync(data, 1, 8, default));
        Assert.True(await q3.AppendAsync(data, 1, 0, default)); Assert.True(await q3.AppendAsync(data, 1, 0, default)); // kimliksiz istek hep yazılır
    }

    [Fact]
    public async Task Refused_batch_can_be_sent_again()
    {
        await using var q = new DiskQueue(S(max: 250), NullLogger<DiskQueue>.Instance);
        await q.AppendAsync(new byte[100], 1, 1, default); await q.AppendAsync(new byte[60], 1, 2, default);
        await Assert.ThrowsAsync<QueueFullException>(() => q.AppendAsync(new byte[100], 1, 3, default));
        await Task.Delay(200);
        while (q.Sealed.TryRead(out var seg)) q.Complete(seg);
        Assert.True(await q.AppendAsync(new byte[100], 1, 3, default));
    }

    [Fact]
    public async Task Full_queue_rejects_instead_of_dropping()
    {
        await using var q = new DiskQueue(S(max: 1000), NullLogger<DiskQueue>.Instance);
        var ok = 0; var full = 0;
        for (var i = 0; i < 20; i++) try { await q.AppendAsync(new byte[100], 1, default, default); ok++; } catch (QueueFullException) { full++; }
        Assert.True(ok is > 0 and < 11); Assert.Equal(20, ok + full); Assert.Equal(ok, q.Rows);
    }
}

public class NoticeTextTests
{
    [Theory]
    [InlineData(350_000_000, "By", "en", "350 MB")]
    [InlineData(1_250_000, "By", "fr", "1.3 Mo")]
    [InlineData(12, "{request}/min", "en", "12 request/min")]
    [InlineData(81.5, "%", "tr", "81.5%")]
    [InlineData(3, "1", "zh", "3")]
    public void Metric_values_are_readable(double v, string unit, string language, string expected) => Assert.Equal(expected, LogServer.Alerts.Sender.Amount(v, unit, language));

    [Theory]
    [InlineData("en", "New error in shop/checkout (prod)")]
    [InlineData("tr", "Yeni hata: shop/checkout (prod)")]
    [InlineData("zh", "shop/checkout (prod) 出现新错误")]
    [InlineData("fr", "Nouvelle erreur dans shop/checkout (prod)")]
    public void Notices_speak_the_chosen_language(string language, string title)
    {
        var n = new LogServer.Alerts.Notice("1", DateTime.UtcNow, "r", "alert", "event", new("Rule", "new_error", "checkout", "prod", Project: "shop", Patterns: [new("7", "Coupon {Code} failed", 3, "1.5.0", "InvalidOperationException")]));
        var o = LogServer.Alerts.Sender.Render(n, new General("https://logs.example.com", Language: language));
        Assert.EndsWith(title, o.Title);
        Assert.Contains("InvalidOperationException: Coupon {Code} failed (×3, 1.5.0)", o.Lines);
        Assert.Equal("https://logs.example.com/patterns/7?project=shop", o.Url);
    }
}
