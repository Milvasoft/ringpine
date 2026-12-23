using LogServer.Ingest;
using LogServer.Processing;
using LogServer.Query;

namespace Server.Tests;

public class ProcessingTests
{
    private static readonly Masker Masks = new("test-key"u8.ToArray(), true);
    private static LogEvent Line(string message = "hello", string level = "info", string service = "api", params (string, string)[] attrs)
    {
        var e = new LogEvent { Id = 7, Timestamp = DateTime.UtcNow, Message = message, Level = level, Service = service, Env = "prod" };
        foreach (var (k, v) in attrs) e.Attributes.Add(new(k, v));
        return e;
    }

    private static ProcessingRule Rule(string kind, string method = "", string field = "", string to = "", string pattern = "", double keep = 0, string[]? fields = null, string query = "", string service = "", string[]? levels = null, string? project = null) =>
        new("r", "rule", true, 1, kind, project, service, "", levels, query, method, field, to, pattern, keep, fields);
    private static Outcome Run(ProcessingRule r, LogEvent e, Action<ProcessingRule, LogEvent>? count = null) => new Compiled(r.Checked()).Apply(e, Masks, 100, count);
    private static string? At(LogEvent e, string key) => e.Attributes.Where(a => a.Key == key).Select(a => a.Value).FirstOrDefault();
    private static string Bad(ProcessingRule r) => Assert.Throws<ArgumentException>(() => r.Checked()).Message;

    // ---- gizli değer kuralla açığa çıkmaz

    [Theory]
    [InlineData("rename", "password", "note")]
    [InlineData("copy", "db.password", "note")]
    [InlineData("rename", "password", "host")]
    [InlineData("copy", "user", "host")]
    [InlineData("rename", "user", "version")]
    public void A_moved_value_stays_hidden(string method, string from, string to)
    {
        var value = from == "user" ? "someone@example.com" : "hunter22";
        var e = Line(attrs: [(from, value)]);
        Assert.Equal(Outcome.Matched, Run(Rule("field", method, from, to), e));
        Masks.Mask(e);
        Assert.StartsWith("<", Lines.Get(e, to));
        Assert.DoesNotContain(e.Attributes, a => a.Value.Contains(value));
    }

    [Fact]
    public void An_extracted_secret_stays_hidden_under_a_prefix()
    {
        var e = Line("{\"token\":\"abc123\",\"host\":\"web-1\"}");
        Run(Rule("extract", "json", "message", "req_"), e);
        Assert.StartsWith("<secret:", At(e, "req_token"));
        Assert.Equal("web-1", At(e, "req_host"));
        e = Line(attrs: ("password", "a=hunter22"));
        Run(Rule("extract", "logfmt", "password"), e);
        Assert.StartsWith("<secret:", At(e, "a"));
        e = Line("from someone@example.com");
        Run(Rule("extract", "regex", "message", pattern: "from (?<host>.+)"), e);
        Assert.StartsWith("<email:", e.Host);
    }

    [Fact]
    public void A_secret_field_is_hidden_whatever_it_starts_with()
    {
        var e = Line(attrs: ("password", "<hunter22"));
        Masks.Mask(e);
        Assert.StartsWith("<secret:", At(e, "password"));
    }

    [Fact]
    public void Fields_hidden_by_name_stay_hidden_while_a_slow_pattern_rests()
    {
        var rule = new Compiled(Rule("mask", to: "x", pattern: @"^(?<x>(a|aa)+)\1c$", fields: ["customer"]).Checked());
        for (var i = 0; i < 8; i++)
        {
            var e = Line(new string('a', 60), attrs: ("customer", "4411"));
            Assert.Equal(Outcome.Failed, rule.Apply(e, Masks, 100));
            Assert.StartsWith("<x:", At(e, "customer"));
        }
    }

    private static Processor.Run Runs(params ProcessingRule[] rules) => new(new Processor(null!, new LogServer.Settings(), null!, null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<Processor>.Instance), [.. rules.Select(r => new Compiled(r.Checked()))]);

    [Fact]
    public void A_rule_cannot_move_a_bound_key_to_another_service()
    {
        var e = Line(service: "mine");
        Assert.True(Runs(Rule("field", "set", "service", "other"), Rule("drop", service: "other")).Apply(e, Masks, "mine"));
        Assert.Equal("mine", e.Service);
        Assert.False(Runs(Rule("field", "set", "service", "other"), Rule("drop", service: "other")).Apply(e, Masks));
    }

    [Fact]
    public void Events_of_a_trace_step_are_hidden_like_the_step()
    {
        Span Step(string name) { var s = new Span { Events = "[{\"name\":\"paid by CUST-1\",\"attrs\":{\"customer\":\"4411\"}}]" }; s.E.Message = name; return s; }
        var rule = Rule("mask", to: "x", pattern: @"CUST-\d+", fields: ["customer"], query: "message like 'pay%'");
        var (pay, other) = (Step("pay"), Step("list"));
        var run = Runs(rule); run.Apply(pay, Masks); run.Apply(other, Masks);
        Assert.DoesNotContain("CUST-1", pay.Events);
        Assert.DoesNotContain("4411", pay.Events);
        Assert.Contains("CUST-1", other.Events);
    }

    [Fact]
    public void A_batch_that_may_be_stored_keeps_its_shard()
    {
        var b = new Processor.Batch("", "t");
        Assert.Equal(0, b.Shard(_ => 0));
        b.Failed(new HttpRequestException(HttpRequestError.ConnectionError));
        Assert.Equal(1, b.Shard(_ => 1)); // hiç gitmedi: başka parça olur
        b.Failed(new IOException("cut"));
        Assert.Equal(1, b.Shard(_ => 0));
    }

    [Fact]
    public void A_prepared_pattern_does_not_pay_for_the_start_of_the_engine()
    {
        var like = QueryLang.Match("path like 'a%c_e'", out _)!;
        var rule = new Compiled(Rule("mask", to: "x", pattern: @"CUST-\d+").Checked());
        var e = Line("CUST-1", attrs: ("path", "abcde"));
        var t = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(like(e));
        Assert.Equal(Outcome.Matched, rule.Apply(e, Masks, 100));
        Assert.InRange(t.ElapsedMilliseconds, 0, 45);
    }

    [Theory]
    [InlineData("status < 500", "NaN", false)]
    [InlineData("status <= 500", "NaN", false)]
    [InlineData("path like 'abc'", "abc\n", false)]
    [InlineData("path like '%abc'", "abc\n", false)]
    [InlineData("path like 'a_c'", "abc", true)]
    public void Conditions_agree_with_the_database(string query, string value, bool match) => Assert.Equal(match, QueryLang.Match(query, out _)!(Line(attrs: [("status", value), ("path", value)])));

    // ---- koşul: arama dili bellekte

    [Theory]
    [InlineData("", true)]
    [InlineData("checkout", true)]
    [InlineData("check", false)]
    [InlineData("check*", true)]
    [InlineData("\"checkout failed\"", true)]
    [InlineData("\"failed checkout\"", false)]
    [InlineData("level = error", true)]
    [InlineData("level >= warn", true)]
    [InlineData("level < warn", false)]
    [InlineData("level >= warn and service = web", false)]
    [InlineData("level >= warn or service = web", true)]
    [InlineData("not service = web", true)]
    [InlineData("status >= 500", true)]
    [InlineData("status < 500", false)]
    [InlineData("status in (404, 503)", true)]
    [InlineData("path = \"/orders*\"", true)]
    [InlineData("message ~ \"out FAIL\"", true)]
    [InlineData("has(status)", true)]
    [InlineData("has(missing)", false)]
    [InlineData("missing = 1", false)]
    [InlineData("(level = info or status = 503) and checkout", true)]
    public void Conditions_use_the_search_language(string query, bool match)
    {
        var e = Line("checkout failed for order 42", "error", "api", ("status", "503"), ("path", "/orders/42"));
        Assert.Equal(match, QueryLang.Match(query, out _)?.Invoke(e) ?? true);
    }

    [Theory]
    [InlineData("pattern = 5")]
    [InlineData("id = 5")]
    [InlineData("level = ")]
    [InlineData("(level = error")]
    public void Conditions_that_cannot_be_checked_are_refused(string query) => Assert.Throws<QuerySyntaxException>(() => Rule("drop", query: query).Checked());

    [Fact]
    public void Place_and_level_narrow_a_rule()
    {
        Assert.Equal(Outcome.Dropped, Run(Rule("drop", service: "pay-*"), Line(service: "pay-api")));
        Assert.Equal(Outcome.None, Run(Rule("drop", service: "pay-*"), Line(service: "web")));
        Assert.Equal(Outcome.None, Run(Rule("drop", levels: ["debug"]), Line()));
        Assert.Equal(Outcome.None, Run(Rule("drop", project: "shop"), Line()));
    }

    // ---- alan çıkarma

    [Fact]
    public void Grok_fills_fields_and_known_names_go_to_their_column()
    {
        var e = Line("10.0.0.7 POST /orders/42 503 WARN");
        Assert.Equal(Outcome.Matched, Run(Rule("extract", "grok", pattern: "%{IP:client.ip} %{METHOD:method} %{PATH:path} %{INT:status} %{LEVEL:level}"), e));
        Assert.Equal(("10.0.0.7", "POST", "/orders/42", "503", "warn"), (At(e, "client.ip"), At(e, "method"), At(e, "path"), At(e, "status"), e.Level));
    }

    [Fact]
    public void Every_named_pattern_compiles_without_backtracking_and_finds_its_example()
    {
        foreach (var (name, _, example) in Grok.Patterns)
        {
            var (text, _) = Grok.Expand($"%{{{name}:x}}");
            var r = new System.Text.RegularExpressions.Regex(text, System.Text.RegularExpressions.RegexOptions.NonBacktracking | System.Text.RegularExpressions.RegexOptions.ExplicitCapture);
            if (name is not ("ACCESSLOG" or "UUID")) Assert.True(r.IsMatch(example), name);
        }

        var e = Line("203.0.113.9 - ada [02/Jan/2026:10:20:30 +0000] \"GET /a?b=1 HTTP/1.1\" 200 512 \"-\" \"curl/8\"");
        Assert.Equal(Outcome.Matched, Run(Rule("extract", "grok", pattern: "%{ACCESSLOG}"), e));
        Assert.Equal(("GET", "/a?b=1", "200", "curl/8"), (At(e, "method"), At(e, "path"), At(e, "status"), At(e, "agent")));
    }

    [Fact]
    public void Regex_logfmt_and_json_fill_fields()
    {
        var e = Line("took 120 ms");
        Assert.Equal(Outcome.Matched, Run(Rule("extract", "regex", pattern: "took (?<duration_ms>[0-9]+) ms"), e));
        Assert.Equal(120, e.DurationMs);
        e = Line("GET /x?a=1 status=200 user=\"Ada L\" open=\"x");
        Assert.Equal(Outcome.Matched, Run(Rule("extract", "logfmt", to: "req."), e));
        Assert.Equal(("200", "Ada L", null, null), (At(e, "req.status"), At(e, "req.user"), At(e, "req.a"), At(e, "req.open")));
        e = Line("payload {\"order\":{\"id\":5},\"ok\":true,\"none\":null} end");
        Assert.Equal(Outcome.Matched, Run(Rule("extract", "json"), e));
        Assert.Equal("5", At(e, "order.id"));
        Assert.Null(At(e, "none"));
        Assert.Equal(Outcome.None, Run(Rule("extract", "json"), Line("nothing {here}")));
    }

    // ---- atma

    [Fact]
    public void Sampling_keeps_or_drops_a_trace_as_a_whole()
    {
        var rule = new Compiled(Rule("drop", keep: 25).Checked());
        var kept = 0;
        for (var i = 0; i < 4000; i++)
        {
            var trace = Guid.NewGuid().ToString("N");
            var all = Enumerable.Range(0, 3).Select(_ => { var e = Line(service: "s" + _); e.TraceId = trace; e.Id = 0; return rule.Apply(e, Masks, 100); }).Distinct().ToList();
            Assert.Single(all);
            if (all[0] == Outcome.Matched) kept++;
        }

        Assert.InRange(kept, 850, 1150);
        Assert.Equal(Outcome.Dropped, Run(Rule("drop"), Line()));
    }

    // ---- alan işlemleri

    [Fact]
    public void Fields_are_set_renamed_copied_and_removed()
    {
        var e = Line(attrs: [("sev", "WARNING"), ("app", "billing"), ("junk", "x")]);
        Assert.Equal(Outcome.Matched, Run(Rule("field", "copy", "sev", "level"), e));
        Assert.Equal(Outcome.Matched, Run(Rule("field", "rename", "app", "service"), e));
        Assert.Equal(Outcome.Matched, Run(Rule("field", "remove", "junk"), e));
        Assert.Equal(Outcome.Matched, Run(Rule("field", "set", "team", "payments"), e));
        Assert.Equal(("warn", "billing", null, null, "payments", "WARNING"), (e.Level, e.Service, At(e, "app"), At(e, "junk"), At(e, "team"), At(e, "sev")));
        Assert.Equal(Outcome.None, Run(Rule("field", "rename", "missing", "x"), e));
    }

    [Fact]
    public void Rename_puts_the_field_back_when_the_target_refuses_the_value()
    {
        var e = Line(attrs: ("sev", "odd"));
        Assert.Equal(Outcome.None, Run(Rule("field", "rename", "sev", "level"), e));
        Assert.Equal(("info", "odd"), (e.Level, At(e, "sev")));
    }

    // ---- gizleme

    [Fact]
    public void Masking_hides_fields_and_matches_with_a_stable_code()
    {
        var e = Line("card CUST-123456 used", attrs: [("customer.tag", "ada"), ("note", "see CUST-123456")]);
        Assert.Equal(Outcome.Matched, Run(Rule("mask", pattern: "CUST-[0-9]{6}", fields: ["tag"], to: "cust"), e));
        Assert.Matches("^card <cust:[0-9a-f]{8}> used$", e.Message);
        Assert.Equal("see " + e.Message[5..^5], At(e, "note"));
        Assert.Matches("^<cust:[0-9a-f]{8}>$", At(e, "customer.tag")!);
        Assert.Equal(Outcome.None, Run(Rule("mask", fields: ["tag"]), e)); // yeniden gizlenmez
        e = Line("pin=<b>1234</b>");
        Run(Rule("mask", pattern: "pin=(?<p>.*)"), e);
        Assert.Matches("^pin=<masked:[0-9a-f]{8}>$", e.Message);
    }

    // ---- metrik ve hata

    [Fact]
    public void Metric_counts_and_keeps_the_line()
    {
        var n = 0;
        Assert.Equal(Outcome.Matched, Run(Rule("metric", to: "orders.failed", fields: ["path"]), Line(), (_, _) => n++));
        Assert.Equal(1, n);
    }

    [Fact]
    public void A_slow_pattern_leaves_the_line_unchanged_and_rests_after_repeated_timeouts()
    {
        var rule = new Compiled(Rule("extract", "regex", pattern: @"^(?<x>(a|aa)+)\1c$").Checked()); // geriye dönük başvuru: hızlı motor kullanılamaz
        var text = new string('a', 60) + "cc";
        for (var i = 0; i < 5; i++) { var e = Line(text); Assert.Equal(Outcome.Failed, rule.Apply(e, Masks, 100)); Assert.Equal((text, 0), (e.Message, e.Attributes.Count)); }
        var t = Environment.TickCount64;
        for (var i = 0; i < 1000; i++) Assert.Equal(Outcome.Failed, rule.Apply(Line(text), Masks, 100));
        Assert.True(Environment.TickCount64 - t < 1000);
    }

    [Fact]
    public void Wrong_rules_are_refused()
    {
        Assert.Equal("name_required", Bad(Rule("drop") with { Name = " " }));
        Assert.Equal("processing_kind", Bad(Rule("other")));
        Assert.Equal("processing_keep", Bad(Rule("drop", keep: 100)));
        Assert.Equal("processing_level", Bad(Rule("drop", levels: ["loud"])));
        Assert.Equal("processing_no_fields", Bad(Rule("extract", "regex", pattern: "abc")));
        Assert.Contains("unknown pattern %{NOPE}", Bad(Rule("extract", "grok", pattern: "%{NOPE:x}")));
        Assert.Equal("processing_pattern_empty", Bad(Rule("mask", pattern: "x*")));
        Assert.Equal("processing_mask_what", Bad(Rule("mask")));
        Assert.Equal("processing_field_fixed", Bad(Rule("field", "remove", "message")));
        Assert.Equal("processing_field_same", Bad(Rule("field", "copy", "a", "a")));
        Assert.Equal("processing_metric_name", Bad(Rule("metric", to: "1 a")));
        Assert.NotEmpty(Bad(Rule("extract", "regex", pattern: "(?<a>[")));
        var clean = (Rule("drop") with { Pattern = "left over", To = "x" }).Checked();
        Assert.Equal(("", ""), (clean.Pattern, clean.To));
    }
}
