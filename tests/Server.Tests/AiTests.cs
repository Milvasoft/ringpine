using System.Net;
using System.Text;
using System.Text.Json;
using LogServer.Ai;
using LogServer.Query;
using Xunit;

namespace LogServer.Tests;

public class AiTests
{
    private static Task<Reply> Read(string s, Func<string, Task>? text = null) => CompatibleModel.Read(new MemoryStream(Encoding.UTF8.GetBytes(s)), text, default);
    private static string Chunk(object delta, string? finish = null) => "data: " + JsonSerializer.Serialize(new { choices = new[] { new { index = 0, delta, finish_reason = finish } } }) + "\n\n";
    private static readonly ToolSpec Ping = new("ping", "test", JsonSerializer.SerializeToElement(new { type = "object", properties = new { word = new { type = "string" } }, required = new[] { "word" } }));

    [Theory]
    [InlineData("https://api.openai.com/v1", "https://api.openai.com/v1/chat/completions")]
    [InlineData("http://localhost:11434", "http://localhost:11434/v1/chat/completions")]
    [InlineData("http://localhost:11434/v1/", "http://localhost:11434/v1/chat/completions")]
    [InlineData("https://x.openai.azure.com/openai/deployments/d/chat/completions?api-version=2024-10-21", "https://x.openai.azure.com/openai/deployments/d/chat/completions?api-version=2024-10-21")]
    [InlineData("https://x.openai.azure.com/openai/deployments/d?api-version=1", "https://x.openai.azure.com/openai/deployments/d/chat/completions?api-version=1")]
    public void AddressOfTheChatEndpoint(string given, string expected) => Assert.Equal(expected, CompatibleModel.Endpoint(given).ToString());

    [Fact]
    public async Task ReadsTextAndUsage()
    {
        var said = new List<string>();
        var r = await Read(": hi\n\n" + Chunk(new { role = "assistant", content = "" }) + Chunk(new { content = "Merhaba " }) + Chunk(new { content = "dünya" }) + Chunk(new { }, "stop") + "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":12,\"completion_tokens\":3}}\r\n\r\ndata: [DONE]\n\n", t => { said.Add(t); return Task.CompletedTask; });
        Assert.Equal("Merhaba dünya", r.Text);
        Assert.Equal(["Merhaba ", "dünya"], said);
        Assert.Equal((Stop.End, 12L, 3L), (r.Stop, r.Input, r.Output));
    }

    [Fact]
    public async Task JoinsToolCallsThatArriveInPieces()
    {
        var r = await Read(Chunk(new { tool_calls = new[] { new { index = 0, id = "a", function = new { name = "search_logs", arguments = "{\"que" } } } }) + Chunk(new { tool_calls = new[] { new { index = 0, function = new { arguments = "ry\":\"x\"}" } } } }) + Chunk(new { tool_calls = new[] { new { index = 1, id = "b", function = new { name = "get_log", arguments = "" } } } }) + Chunk(new { }, "tool_calls"));
        Assert.Equal(Stop.Tools, r.Stop);
        Assert.Equal([new ToolCall("a", "search_logs", "{\"query\":\"x\"}"), new ToolCall("b", "get_log", "{}")], r.Calls);
    }

    [Fact]
    public async Task ToolCallsDoNotRunWhenTheAnswerWasCutOff()
    {
        var r = await Read(Chunk(new { tool_calls = new[] { new { index = 0, id = "a", function = new { name = "search_logs", arguments = "{\"que" } } } }, "length"));
        Assert.Equal(Stop.Length, r.Stop);
        Assert.Empty(r.Calls);
    }

    [Fact]
    public async Task AnAnswerWithoutAnEndIsAnError() => Assert.Equal("ai_failed", (await Assert.ThrowsAsync<AiException>(() => Read(Chunk(new { content = "half" })))).Code);

    [Fact]
    public async Task AnErrorInsideTheStreamIsAnError() => Assert.Equal("ai_no_tools", (await Assert.ThrowsAsync<AiException>(() => Read("data: {\"error\":{\"message\":\"this model does not support tools\"}}\n\n"))).Code);

    [Fact]
    public async Task ThereIsALimitForOneLine() => Assert.Equal("ai_failed", (await Assert.ThrowsAsync<AiException>(() => Read("data: " + new string('x', 1_200_000)))).Code);

    [Theory]
    [InlineData(new[] { "<thi", "nk>secret", " plan</th", "ink>\n\nAnswer", " two" }, "Answer two")]
    [InlineData(new[] { "<", "b> is a tag" }, "<b> is a tag")]
    [InlineData(new[] { "Plain ", "<think>stays</think>" }, "Plain <think>stays</think>")]
    [InlineData(new[] { "<th" }, "<th")]
    [InlineData(new[] { "<think>never closed" }, "")]
    public void DropsTheThoughtsOfLocalModels(string[] parts, string expected)
    {
        var t = new CompatibleModel.Thoughts();
        Assert.Equal(expected, string.Concat(parts.Select(t.Take)) + t.End());
    }

    [Fact]
    public void TheLastStepIsSentWithoutTools()
    {
        var turns = new List<Turn> { new(true, "why"), new(false, "", [new("a", "ping", "{}")]), new(true, "", Answers: [new("a", "pong")]) };
        var body = CompatibleModel.Body("m", new("sys", turns, [Ping], 100), "max_tokens", true);
        Assert.Equal(["system", "user", "assistant", "tool"], body["messages"]!.AsArray().Select(m => (string)m!["role"]!));
        Assert.Equal("a", (string)body["messages"]![3]!["tool_call_id"]!);
        Assert.Single(body["tools"]!.AsArray());
        Assert.Null(CompatibleModel.Body("m", new("sys", turns, [Ping], 100, Finish: true), "max_tokens", true)["tools"]);
    }

    [Theory]
    [InlineData(401, "Incorrect API key provided: sk-secret", "ai_key_invalid")]
    [InlineData(404, "{\"error\":\"model 'x' not found\"}", "ai_model_unknown")]
    [InlineData(404, "404 page not found", "ai_address_wrong")]
    [InlineData(301, "", "ai_address_wrong")]
    [InlineData(429, "slow down", "ai_busy")]
    [InlineData(400, "registry.ollama.ai/library/x does not support tools", "ai_no_tools")]
    [InlineData(400, "maximum context length is 8192", "ai_too_long")]
    [InlineData(500, "oops", "ai_failed")]
    public void ErrorsOfTheServerBecomeCodes(int status, string body, string code)
    {
        var e = CompatibleModel.Failure((HttpStatusCode)status, body);
        Assert.Equal(code, e.Code);
        Assert.DoesNotContain("sk-secret", e.Detail);
    }

    [Fact]
    public void ASavedKeyIsNotSentToANewPlace()
    {
        var old = new AiConfig("anthropic", "", "sk-old", "claude-opus-5-6");
        Assert.Equal("ai_key_again", Assert.Throws<ArgumentException>(() => AiService.Merge(old, new(null, "m", "compatible", "http://localhost:1/v1"), false)).Message);
        Assert.Equal("", AiService.Merge(old, new("", "m", "compatible", "http://localhost:1/v1/"), false).Key);
        var local = new AiConfig("compatible", "http://a/v1", "k", "m");
        Assert.Equal("ai_key_again", Assert.Throws<ArgumentException>(() => AiService.Merge(local, new(null, "m", null, "http://b/v1"), false)).Message);
        Assert.Equal("k", AiService.Merge(local, new(null, "m2", null, "http://a/v1"), false).Key);
        Assert.Equal("sk-old", AiService.Merge(old, new(null, null), false).Key);
    }

    [Fact]
    public void SettingsAreChecked()
    {
        var old = new AiConfig("anthropic", "", "", "claude-opus-5-6");
        string Code(AiService.SettingsRequest r) => Assert.Throws<ArgumentException>(() => AiService.Merge(old, r, false)).Message;
        Assert.Equal("ai_provider_unknown", Code(new(null, null, "other")));
        Assert.Equal("ai_url_invalid", Code(new(null, "m", "compatible")));
        Assert.Equal("ai_url_invalid", Code(new(null, "m", "compatible", "file:///etc/passwd")));
        Assert.Equal("ai_url_invalid", Code(new(null, "m", "compatible", "http://user:pass@host/v1")));
        Assert.Equal("ai_model_required", Code(new(null, "", "compatible", "http://host/v1")));
        Assert.Equal("ai_limit_invalid", Code(new(null, null, UserLimit: -1)));
        Assert.Equal(Explain.DefaultModel, AiService.Merge(old, new(null, null), false).Model);
    }

    [Fact]
    public void TheChatHasOnlyToolsThatRead()
    {
        var names = AiTools.Specs.Select(t => t.Name).ToList();
        Assert.Contains("search_logs", names);
        Assert.Contains("get_trace", names);
        Assert.Contains("get_full_evidence", names);
        Assert.Contains("read_code", names);
        Assert.DoesNotContain(AiTools.For(false), t => McpTools.Coding.Contains(t.Name));
        Assert.DoesNotContain("record_resolution", names);
        Assert.DoesNotContain("set_issue_status", names);
        Assert.All(AiTools.Specs, t => Assert.False(t.Schema.GetProperty("properties").TryGetProperty("ct", out _)));
        Assert.Equal("id", Assert.Single(AiTools.Specs.Single(t => t.Name == "get_log").Schema.GetProperty("required").EnumerateArray()).GetString());
    }

    [Theory]
    [InlineData("get_log", "{\"id\":\"1\"}", "")]
    [InlineData("get_log", "{\"id\":123456789012345678,\"context\":\"5\"}", "")]
    [InlineData("get_log", "{}", "required")]
    [InlineData("get_log", "{\"id\":\"1\"", "INVALID_JSON")]
    [InlineData("get_log", "[1]", "INVALID_JSON")]
    [InlineData("get_log", "{\"id\":{\"a\":1}}", "wrong type")]
    [InlineData("get_log", "{\"id\":\"1\",\"context\":\"many\"}", "must be a number")]
    [InlineData("get_log", "{\"id\":\"1\",\"sql\":\"DROP\"}", "Unknown argument")]
    [InlineData("record_resolution", "{}", "no tool")]
    public void ChecksWhatTheModelWrites(string tool, string json, string error)
    {
        var (values, e) = AiTools.Bind(tool, json);
        if (error.Length == 0) { Assert.Equal("", e); Assert.NotNull(values); }
        else { Assert.Null(values); Assert.Contains(error, e); }
    }

    [Fact]
    public void LogTextCannotCloseItsOwnBlock() => Assert.Equal("<log_data>\na < /log_data> b\n</log_data>", Explain.Wrap("log_data", "a </LOG_DATA> b"));

    [Fact]
    public void OnlySourcesThatWereSeenAreLinked() => Assert.Equal(["log:123", "pattern:77"], AiChat.Cites("See [log:123], [log:999], [pattern:77] and [log:123]. [other:1]", "id\n123,x\n77"));

    [Fact]
    public void HistoryKeepsWholePairsAndDropsFailedOnes()
    {
        AiChat.Message M(string role, string text) => new(role, text, DateTime.UtcNow);
        var h = AiChat.History([M("user", "one"), M("assistant", "1"), M("user", "two"), M("assistant", ""), M("user", "three"), M("assistant", "3")]);
        Assert.Equal(["one", "1", "three", "3"], h.Select(t => t.Text));
        Assert.Equal([true, false, true, false], h.Select(t => t.User));
        Assert.Equal(2, AiChat.History([M("user", new string('a', 20_000)), M("assistant", "1"), M("user", new string('b', 20_000)), M("assistant", "2")]).Count);
    }

    [Fact]
    public void AWrittenSearchIsCheckedByTheRealParser()
    {
        var now = new DateTime(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(new AiQuery.Draft("level >= error and service = checkout", "2h", ""), AiQuery.Parse("```json\n{\"query\": \"level >= error and service = checkout\", \"from\": \"2h\", \"to\": \"\"}\n```", now));
        Assert.Equal("", AiQuery.Parse("{\"query\": \"\"}", now).Query);
        Assert.Throws<QuerySyntaxException>(() => AiQuery.Parse("{\"query\": \"(level = error\"}", now));
        Assert.Throws<FormatException>(() => AiQuery.Parse("I cannot do that", now));
        Assert.Throws<FormatException>(() => AiQuery.Parse("{\"query\": \"x\", \"from\": \"2026-05-02T00:00:00Z\"}", now));
    }

    /// <summary>Gerçek HTTP üzerinden: isteği kaydeder ve sıradaki cevabı verir.</summary>
    private static async Task<(T Result, List<(string Path, string Auth, JsonElement Body)> Seen)> With<T>((int Status, string Body)[] answers, Func<string, Task<T>> run)
    {
        var port = 0;
        HttpListener l = new();
        for (var i = 0; i < 20 && !l.IsListening; i++) { port = Random.Shared.Next(20000, 60000); l = new(); l.Prefixes.Add($"http://127.0.0.1:{port}/"); try { l.Start(); } catch (HttpListenerException) { } }
        var seen = new List<(string, string, JsonElement)>();
        var server = Task.Run(async () =>
        {
            foreach (var (status, body) in answers)
            {
                var c = await l.GetContextAsync();
                using var r = new StreamReader(c.Request.InputStream);
                seen.Add((c.Request.Url!.PathAndQuery, c.Request.Headers["Authorization"] ?? c.Request.Headers["x-api-key"] ?? "", JsonSerializer.Deserialize<JsonElement>(await r.ReadToEndAsync())));
                c.Response.StatusCode = status;
                c.Response.ContentType = body.StartsWith('{') ? "application/json" : "text/event-stream";
                c.Response.KeepAlive = false;
                await c.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(body));
                c.Response.Close();
            }
        });
        try { var x = await run($"http://127.0.0.1:{port}"); await server; return (x, seen); }
        finally { l.Close(); }
    }

    [Fact]
    public async Task TriesTheOtherNameOfTheTokenLimit()
    {
        var (r, seen) = await With([(400, "{\"error\":{\"message\":\"Unsupported parameter: 'max_tokens'. Use 'max_completion_tokens' instead.\"}}"), (200, Chunk(new { content = "ok" }, "stop") + "data: [DONE]\n\n")], url => new CompatibleModel(url, "k", "m").Ask(new("s", [new(true, "q")]), null, default));
        Assert.Equal("ok", r.Text);
        Assert.Equal(["/v1/chat/completions", "/v1/chat/completions"], seen.Select(x => x.Path));
        Assert.Equal("Bearer k", seen[0].Auth);
        Assert.True(seen[0].Body.TryGetProperty("max_tokens", out _));
        Assert.True(seen[1].Body.TryGetProperty("max_completion_tokens", out _));
    }

    [Fact]
    public async Task AcceptsAnAnswerThatIsNotStreamed()
    {
        var said = "";
        var (r, _) = await With([(200, "{\"choices\":[{\"message\":{\"content\":\"all at once\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":1,\"completion_tokens\":2}}")], url => new CompatibleModel(url, "", "m").Ask(new("s", [new(true, "q")]), t => { said += t; return Task.CompletedTask; }, default));
        Assert.Equal(("all at once", "all at once", 2L), (r.Text, said, r.Output));
    }

    [Theory]
    [InlineData(1, "here")]
    [InlineData(2, "")]
    public async Task AConnectionThatDropsBeforeAnyAnswerIsTriedOnceMore(int drops, string expected)
    {
        using var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var seen = 0;
        var server = Task.Run(async () =>
        {
            while (true)
            {
                using var c = await l.AcceptTcpClientAsync();
                var (s, buffer, text) = (c.GetStream(), new byte[8192], "");
                while (!text.Contains("\"stream\":true", StringComparison.Ordinal)) text += Encoding.UTF8.GetString(buffer, 0, await s.ReadAsync(buffer));
                if (++seen <= drops) continue;
                var body = "{\"choices\":[{\"message\":{\"content\":\"here\"},\"finish_reason\":\"stop\"}]}";
                await s.WriteAsync(Encoding.UTF8.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
            }
        });
        var ask = new CompatibleModel($"http://127.0.0.1:{((IPEndPoint)l.LocalEndpoint).Port}", "", "m").Ask(new("sys", [new(true, "hi")], null, 100), null, default);
        if (expected.Length > 0) Assert.Equal(expected, (await ask).Text);
        else Assert.Equal("ai_unreachable", (await Assert.ThrowsAsync<AiException>(() => ask)).Code);
        Assert.Equal(2, seen);
    }

    [Fact]
    public async Task AServerThatIsNotThereIsReportedAsSuch() => Assert.Equal("ai_unreachable", (await Assert.ThrowsAsync<AiException>(() => new CompatibleModel("http://127.0.0.1:9", "", "m").Ask(new("s", [new(true, "q")]), null, default))).Code);

    [Fact]
    public async Task AnthropicRunsToolsAndGetsItsOwnBlocksBack()
    {
        static string E(object o) { var j = JsonSerializer.SerializeToElement(o); return $"event: {j.GetProperty("type").GetString()}\ndata: {j.GetRawText()}\n\n"; }
        static string Start() => E(new { type = "message_start", message = new { id = "msg_1", type = "message", role = "assistant", model = "claude-opus-5-6", content = Array.Empty<object>(), stop_reason = (string?)null, stop_sequence = (string?)null, usage = new { input_tokens = 10, cache_creation_input_tokens = 5, cache_read_input_tokens = 7, output_tokens = 1 } } });
        static string End(string stop) => E(new { type = "message_delta", delta = new { stop_reason = stop, stop_sequence = (string?)null }, usage = new { output_tokens = 20 } }) + E(new { type = "message_stop" });
        var first = Start()
            + E(new { type = "content_block_start", index = 0, content_block = new { type = "thinking", thinking = "", signature = "" } }) + E(new { type = "content_block_delta", index = 0, delta = new { type = "signature_delta", signature = "SIGNED" } }) + E(new { type = "content_block_stop", index = 0 })
            + E(new { type = "content_block_start", index = 1, content_block = new { type = "tool_use", id = "toolu_1", name = "ping", input = new { } } }) + E(new { type = "content_block_delta", index = 1, delta = new { type = "input_json_delta", partial_json = "{\"word\":" } }) + E(new { type = "content_block_delta", index = 1, delta = new { type = "input_json_delta", partial_json = "\"hi\"}" } }) + E(new { type = "content_block_stop", index = 1 })
            + End("tool_use");
        var second = Start() + E(new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "" } }) + E(new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text = "Done." } }) + E(new { type = "content_block_stop", index = 0 }) + End("end_turn");
        var said = "";
        var ((a, b), seen) = await With([(200, first), (200, second)], async url =>
        {
            Environment.SetEnvironmentVariable("ANTHROPIC_BASE_URL", url);
            try
            {
                var m = new AnthropicModel("sk-test", "claude-opus-5-6");
                var turns = new List<Turn> { new(true, "ping please") };
                var a = await m.Ask(new("s", turns, [Ping]), null, default);
                turns.Add(new(false, a.Text, a.Calls, Raw: a.Raw));
                turns.Add(new(true, "", Answers: [new(a.Calls[0].Id, "pong")]));
                return (a, await m.Ask(new("s", turns, [Ping], Finish: true), t => { said += t; return Task.CompletedTask; }, default));
            }
            finally { Environment.SetEnvironmentVariable("ANTHROPIC_BASE_URL", null); }
        });
        Assert.Equal((Stop.Tools, 22L, 20L), (a.Stop, a.Input, a.Output));
        Assert.Equal("hi", JsonDocument.Parse(Assert.Single(a.Calls).Arguments).RootElement.GetProperty("word").GetString());
        Assert.Equal(("Done.", "Done.", Stop.End), (b.Text, said, b.Stop));
        var messages = seen[1].Body.GetProperty("messages");
        Assert.Equal("SIGNED", messages[1].GetProperty("content")[0].GetProperty("signature").GetString());
        Assert.Equal("toolu_1", messages[2].GetProperty("content")[0].GetProperty("tool_use_id").GetString());
        Assert.Equal("none", seen[1].Body.GetProperty("tool_choice").GetProperty("type").GetString());
        Assert.Equal("medium", seen[0].Body.GetProperty("output_config").GetProperty("effort").GetString());
    }
}
