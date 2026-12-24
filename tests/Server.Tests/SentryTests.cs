using System.Globalization;
using System.Text;
using System.Text.Json;
using LogServer.Ingest;
using LogServer.Sentry;

namespace Server.Tests;

public class SentryTests
{
    private static Envelope.Result Send(params string[] lines) => Envelope.Parse(Encoding.UTF8.GetBytes(string.Join('\n', lines)));
    private static LogEvent Event(string json) => Assert.Single(Send("{}", """{"type":"event"}""", json).Logs);

    /// <summary>Beklenen değerler llvm-symbolizer'ın aynı dosyalar için verdiği cevaplardır.</summary>
    [Fact]
    public void Every_address_reads_the_same_as_in_llvm()
    {
        using var all = JsonDocument.Parse(File.ReadAllText("symbols.json"));
        foreach (var x in all.RootElement.EnumerateArray())
        {
            var o = Assert.Single(ObjectFile.Read(Convert.FromBase64String(Envelope.S(x, "file"))));
            Assert.Equal(Envelope.S(x, "id").Replace("-", ""), o.Id);
            Assert.Equal("arm64", o.Arch);
            var blocks = Symbols.Blocks(o, default).Blocks.ToList();
            foreach (var e in x.GetProperty("expect").EnumerateObject())
            {
                var at = ulong.Parse(e.Name.AsSpan(2), NumberStyles.HexNumber) - o.Base;
                var (_, start, data) = blocks.Last(b => b.Item2 <= at);
                var want = e.Value.EnumerateArray().Select(f => (f[0].GetString()!, f[1].GetString()!, f[2].GetInt32())).ToList();
                Assert.True(want.SequenceEqual(Symbols.Look(data, at - start)), $"{Envelope.S(x, "name")} {e.Name}: {string.Join(" < ", Symbols.Look(data, at - start))}");
            }
        }
    }

    [Fact]
    public void Damaged_symbol_files_are_refused_without_hanging()
    {
        using var all = JsonDocument.Parse(File.ReadAllText("symbols.json"));
        var random = new Random(5);
        foreach (var x in all.RootElement.EnumerateArray())
        {
            var file = Convert.FromBase64String(Envelope.S(x, "file"));
            for (var i = 0; i < 400; i++)
            {
                var bad = i % 4 == 0 ? file[..random.Next(file.Length)] : (byte[])file.Clone();
                for (var k = 0; k < 6 && bad.Length > 0; k++) bad[random.Next(bad.Length)] = (byte)random.Next(256);
                try { foreach (var o in ObjectFile.Read(bad)) foreach (var b in Symbols.Blocks(o, default).Blocks) Assert.NotNull(b.Item3); }
                catch (InvalidDataException) { }
            }
        }
    }

    [Fact]
    public void Damaged_envelopes_are_refused_cleanly()
    {
        var good = Encoding.UTF8.GetBytes(string.Join('\n', "{}", """{"type":"event"}""", """{"message":"a","exception":{"values":[{"type":"A","value":"b","stacktrace":{"frames":[{"function":"f","lineno":1,"colno":2,"filename":"a.js"}]}}]},"breadcrumbs":[{"timestamp":1,"data":{"url":"x"}}]}""", """{"type":"transaction"}""", """{"contexts":{"trace":{"trace_id":"a","span_id":"b"}},"start_timestamp":1,"timestamp":2,"spans":[{}]}""", """{"type":"sessions"}""", """{"attrs":{"release":"a@1"},"aggregates":[{"started":"2026-01-01","exited":1}]}"""));
        var random = new Random(7);
        for (var i = 0; i < 20000; i++)
        {
            var bad = (byte[])good.Clone();
            for (var k = random.Next(1, 5); k > 0; k--) bad[random.Next(bad.Length)] = (byte)"{}[]\":,0a\n"[random.Next(10)];
            try { Envelope.Parse(bad); } catch (BadPayloadException) { }
        }
    }

    [Fact]
    public void Item_length_is_respected_and_must_fit()
    {
        var body = "{\"message\":\"one\ttwo\"}".Replace("\t", "\\n");
        Assert.Equal("one\ntwo", Assert.Single(Send("{}", $$"""{"type":"attachment","length":3}""", "a\nb", $$"""{"type":"event","length":{{body.Length}}}""", body).Logs).Message);
        Assert.Throws<BadPayloadException>(() => Send("{}", """{"type":"event","length":999}""", "{}"));
    }

    [Fact]
    public void Causes_read_from_the_outermost_error_and_python_the_other_way()
    {
        const string values = """[{"type":"RangeError","value":"bad index","stacktrace":{"frames":[{"filename":"b.js","function":"inner","lineno":3,"colno":4,"in_app":true}]}},{"type":"TypeError","value":"no price","stacktrace":{"frames":[{"filename":"a.js","function":"outer","lineno":1,"colno":2,"in_app":true}]}}]""";
        var e = Event($$"""{"platform":"node","exception":{"values":{{values}} } }""");
        Assert.Equal("TypeError: no price\n    at outer (a.js:1:2)\nCaused by: RangeError: bad index\n    at inner (b.js:3:4)", e.Exception);
        Assert.Equal(("TypeError", "a.js", 1u, "outer", "no price"), (e.ExceptionType, e.SourceFile, e.SourceLine, e.SourceFunction, e.Message));
        var p = Event($$"""{"platform":"python","exception":{"values":{{values}} } }""");
        Assert.StartsWith("Traceback (most recent call last):\n  File \"b.js\", line 3, in inner\nRangeError: bad index\n", p.Exception);
        Assert.EndsWith("TypeError: no price", p.Exception);
        Assert.Equal("a.js", p.SourceFile);
    }

    [Fact]
    public void Tags_do_not_replace_the_identity_of_the_app()
    {
        var e = Event("""{"release":"shop@2.0+7","environment":"prod","tags":[["version","x"],["host","y"],["level","z"]],"message":{"message":"Paid %s","params":["1"],"formatted":"Paid 1"}}""");
        Assert.Equal(("shop", "2.0+7", "prod", "Paid 1", "Paid %s", ""), (e.Service, e.Version, e.Env, e.Message, e.Template, e.Host));
        Assert.Contains(e.Attributes, a => a is { Key: "version", Value: "x" });
        Assert.Equal("3f2a1", Event("""{"release":"3f2a1","message":"a"}""").Version);
    }

    [Fact]
    public void Steps_never_exceed_the_field_limit_and_the_newest_stay()
    {
        var steps = string.Join(',', Enumerable.Range(0, 100).Select(i => $$"""{"timestamp":{{i + 1}},"category":"c","message":"{{new string('x', 290)}}{{i}}"}"""));
        var v = Event($$"""{"message":"a","breadcrumbs":[{{steps}}]}""").Attributes[0];
        Assert.Equal("breadcrumbs", v.Key);
        Assert.InRange(v.Value.Length, 5000, 8192);
        using var d = JsonDocument.Parse(v.Value);
        Assert.EndsWith("99", d.RootElement.EnumerateArray().Last().GetProperty("m").GetString());
    }

    [Theory]
    [InlineData("a", 2, "com.example.Cart.total|com/example/Cart.kt|43")]
    [InlineData("a", 4, "com.example.Prices.check|com/example/Prices.java|9;com.example.Cart.total|com/example/Cart.kt|50")]
    [InlineData("a", 99, "com.example.Cart.a|com/example/Cart.kt|99")]
    [InlineData("b", 0, "com.example.Cart.empty|com/example/Cart.kt|0")]
    public void Android_names_are_translated(string method, int line, string want)
    {
        const string map = "com.example.Cart -> a.b:\n# {\"id\":\"sourceFile\",\"fileName\":\"Cart.kt\"}\n    int size -> a\n    1:3:int total():42:44 -> a\n    4:4:void com.example.Prices.check(int):9:9 -> a\n    4:4:int total():50 -> a\n    boolean empty() -> b\nx.Y -> a.c:\n";
        var c = Proguard.Classes(new StringReader(map)).ToList();
        Assert.Equal(["a.b", "a.c"], c.Select(x => x.Name));
        Assert.Equal(want, string.Join(';', Proguard.Find(c[0].Data, method, line).Select(f => $"{f.Function}|{f.File}|{f.Line}")));
    }
}
