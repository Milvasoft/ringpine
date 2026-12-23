using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LogServer.Access;

namespace LogServer.Ai;

/// <summary>
/// OpenAI'ın sohbet arayüzünü konuşan her sunucu: OpenAI, Azure OpenAI, Ollama, vLLM, LM Studio…
/// Sunucular ayrıntıda ayrıldığı için beklenmeyen alanlar yok sayılır; gelen her şeyin boyutu sınırlıdır.
/// </summary>
public sealed class CompatibleModel(string address, string key, string model) : IChatModel
{
    private const int MaxLine = 1 << 20, MaxText = 200_000, MaxArguments = 20_000, MaxCalls = 16;
    private const long MaxTotal = 16L << 20;
    // Yerel model ilk soruda belleğe yüklenir; süreyi çağıran sınırlar
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5), ConnectTimeout = TimeSpan.FromSeconds(10), ConnectCallback = Outbound.Connect }) { Timeout = Timeout.InfiniteTimeSpan };
    private readonly Uri _url = Endpoint(address);
    private readonly string _key = key;
    private readonly string _model = model;

    /// <summary>Kök adres de tam adres de yazılabilir; Azure'un api-version değeri korunur.</summary>
    public static Uri Endpoint(string address)
    {
        var u = new UriBuilder(address);
        var path = u.Path.TrimEnd('/');
        if (!path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) path = (path.Length == 0 ? "/v1" : path) + "/chat/completions";
        u.Path = path;
        return u.Uri;
    }

    private static bool Azure(string host) => host.EndsWith(".azure.com", StringComparison.OrdinalIgnoreCase);

    public static JsonObject Body(string model, ModelRequest r, string limit, bool usage)
    {
        var messages = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = r.System } };
        foreach (var t in r.Turns)
        {
            if (t.Answers is { } answers) { foreach (var a in answers) messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = a.Id, ["content"] = a.Text }); continue; }
            var m = new JsonObject { ["role"] = t.User ? "user" : "assistant", ["content"] = t.Text };
            if (t.Calls is { Count: > 0 } calls) m["tool_calls"] = new JsonArray([.. calls.Select(c => new JsonObject { ["id"] = c.Id, ["type"] = "function", ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.Arguments } })]);
            messages.Add(m);
        }

        var body = new JsonObject { ["model"] = model, ["messages"] = messages, ["stream"] = true, [limit] = r.MaxTokens };
        if (usage) body["stream_options"] = new JsonObject { ["include_usage"] = true };
        // Son adımda araçlar hiç gönderilmez: "tool_choice: none" her sunucuda çalışmaz
        if (r.Tools is { Count: > 0 } tools && !r.Finish) body["tools"] = new JsonArray([.. tools.Select(t => new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["parameters"] = JsonNode.Parse(t.Schema.GetRawText()) } })]);
        return body;
    }

    public async Task<Reply> Ask(ModelRequest r, Func<string, Task>? text, CancellationToken ct)
    {
        // Yeni OpenAI modelleri max_tokens alanını reddeder, diğer sunucular ise yenisini tanımaz
        var limit = _url.Host == "api.openai.com" || Azure(_url.Host) ? "max_completion_tokens" : "max_tokens";
        var (usage, resent) = (true, false);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                using var q = new HttpRequestMessage(HttpMethod.Post, _url) { Content = new StringContent(Body(_model, r, limit, usage).ToJsonString(Json.Relaxed), Encoding.UTF8, "application/json") };
                q.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                if (_key.Length > 0) { if (Azure(_url.Host)) q.Headers.TryAddWithoutValidation("api-key", _key); else q.Headers.TryAddWithoutValidation("Authorization", "Bearer " + _key); }
                HttpResponseMessage a;
                try { a = await Http.SendAsync(q, HttpCompletionOption.ResponseHeadersRead, ct); }
                // Karşı taraf boşta duran bağlantıyı tam o anda kapatmış olabilir: tek harf yanıt gelmeden kopan istek bir kez yinelenir
                catch (HttpRequestException e) when (!resent && e.InnerException is IOException && e.HttpRequestError is HttpRequestError.Unknown or HttpRequestError.ResponseEnded) { resent = true; continue; }
                using var _ = a;
                await using var s = await a.Content.ReadAsStreamAsync(ct);
                if (a.IsSuccessStatusCode) return a.Content.Headers.ContentType?.MediaType == "application/json" ? await Whole(s, text, ct) : await Read(s, text, ct);
                var why = await Start(s, ct);
                if (attempt < 2 && a.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
                {
                    if (limit == "max_tokens" && why.Contains("max_completion_tokens", StringComparison.Ordinal)) { limit = "max_completion_tokens"; continue; }
                    if (limit != "max_tokens" && why.Contains("max_completion_tokens", StringComparison.Ordinal)) { limit = "max_tokens"; continue; }
                    if (usage && why.Contains("stream_options", StringComparison.Ordinal)) { usage = false; continue; }
                }

                throw Failure(a.StatusCode, why);
            }
        }
        catch (HttpRequestException e) { throw new AiException(e.Message == "address_not_allowed" ? "ai_address_wrong" : "ai_unreachable", e.Message); }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException || (e is OperationCanceledException && !ct.IsCancellationRequested)) { throw new AiException("ai_failed", e.Message); }
    }

    public static AiException Failure(HttpStatusCode code, string why)
    {
        var detail = $"{(int)code} {(why.Length > 300 ? why[..300] : why).ReplaceLineEndings(" ")}";
        bool Says(string s) => why.Contains(s, StringComparison.OrdinalIgnoreCase);
        return (int)code switch
        {
            401 or 403 => new("ai_key_invalid", ((int)code).ToString(System.Globalization.CultureInfo.InvariantCulture)), // bazı sunucular anahtarı hataya yazar
            404 when Says("model") || Says("deployment") => new("ai_model_unknown", detail),
            (>= 300 and < 400) or 404 or 405 => new("ai_address_wrong", detail),
            429 => new("ai_busy", detail),
            400 or 422 when Says("tool") && (Says("support") || Says("tool-call-parser")) => new("ai_no_tools", detail),
            400 or 422 when Says("model") && (Says("not exist") || Says("not found") || Says("invalid model")) => new("ai_model_unknown", detail),
            400 or 413 or 422 when Says("context") && (Says("length") || Says("window") || Says("size")) => new("ai_too_long", detail),
            _ => new("ai_failed", detail),
        };
    }

    private static async Task<string> Start(Stream s, CancellationToken ct)
    {
        var b = new byte[4096];
        var n = await s.ReadAtLeastAsync(b, b.Length, false, ct);
        return Encoding.UTF8.GetString(b, 0, n);
    }

    /// <summary>Akış istenmesine rağmen tek parça cevap veren sunucular için.</summary>
    private static async Task<Reply> Whole(Stream s, Func<string, Task>? text, CancellationToken ct)
    {
        var b = new byte[2 << 20];
        var n = await s.ReadAtLeastAsync(b, b.Length, false, ct);
        if (n == b.Length) throw new AiException("ai_failed", "the answer is too large");
        using var doc = JsonDocument.Parse(b.AsMemory(0, n));
        var p = new Parts();
        p.Take(doc.RootElement, "message");
        return await p.Reply(text);
    }

    /// <summary>Olay akışını okur. Yarıda kesilen akış cevap sayılmaz.</summary>
    public static async Task<Reply> Read(Stream s, Func<string, Task>? text, CancellationToken ct)
    {
        var p = new Parts();
        await foreach (var line in Lines(s, ct))
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var data = line.AsMemory(5).Trim();
            if (data.Length == 0) continue;
            if (data.Span is "[DONE]") { p.Done = true; break; }
            using var doc = JsonDocument.Parse(data);
            var said = p.Take(doc.RootElement, "delta");
            if (said.Length > 0 && text is not null) await text(said);
        }

        return await p.Reply(null, text);
    }

    private static async IAsyncEnumerable<string> Lines(Stream s, [EnumeratorCancellation] CancellationToken ct)
    {
        using var r = new StreamReader(s, Encoding.UTF8);
        var buffer = new char[8192];
        var line = new StringBuilder();
        long total = 0;
        int n;
        while ((n = await r.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            if ((total += n) > MaxTotal) throw new AiException("ai_failed", "the answer is too large");
            var from = 0;
            for (var i = 0; i < n; i++)
            {
                if (buffer[i] != '\n') continue;
                line.Append(buffer, from, i - from);
                from = i + 1;
                yield return line.ToString().TrimEnd('\r');
                line.Clear();
            }

            line.Append(buffer, from, n - from);
            if (line.Length > MaxLine) throw new AiException("ai_failed", "a line of the answer is too long");
        }

        if (line.Length > 0) yield return line.ToString().TrimEnd('\r');
    }

    /// <summary>Parça parça gelen cevabı birleştirir.</summary>
    private sealed class Parts
    {
        private sealed class Call { public string Key = "", Id = "", Name = ""; public readonly StringBuilder Arguments = new(); }
        private readonly StringBuilder _text = new();
        private readonly List<Call> _calls = [];
        private readonly Thoughts _thoughts = new();
        private string _finish = "";
        private long _input, _output;
        public bool Done;

        public string Take(JsonElement e, string part)
        {
            if (e.ValueKind != JsonValueKind.Object) return "";
            if (e.TryGetProperty("error", out var err) && err.ValueKind is JsonValueKind.Object or JsonValueKind.String) throw Failure(HttpStatusCode.BadRequest, err.GetRawText());
            if (e.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object) { _input = Math.Max(_input, Long(u, "prompt_tokens")); _output = Math.Max(_output, Long(u, "completion_tokens")); }
            if (!e.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0) return "";
            var c = choices[0];
            if (Text(c, "finish_reason") is { Length: > 0 } f) _finish = f;
            if (!c.TryGetProperty(part, out var d) || d.ValueKind != JsonValueKind.Object) return "";
            if (d.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array) foreach (var x in calls.EnumerateArray()) Add(x);
            var said = _thoughts.Take(Text(d, "content"));
            if (_text.Length + said.Length > MaxText) throw new AiException("ai_failed", "the answer is too long");
            _text.Append(said);
            return said;
        }

        private void Add(JsonElement x)
        {
            var id = Text(x, "id");
            // Sıra numarası yoksa kimliği değişen parça yeni çağrıdır
            var key = x.TryGetProperty("index", out var i) && i.ValueKind == JsonValueKind.Number ? "i" + i.GetRawText() : id.Length > 0 ? id : _calls.Count > 0 ? _calls[^1].Key : "0";
            var call = _calls.FirstOrDefault(c => c.Key == key);
            if (call is null) { if (_calls.Count >= MaxCalls) return; _calls.Add(call = new() { Key = key }); }
            if (id.Length > 0) call.Id = id;
            if (!x.TryGetProperty("function", out var f) || f.ValueKind != JsonValueKind.Object) return;
            if (Text(f, "name") is { Length: > 0 } name) call.Name = name;
            if (!f.TryGetProperty("arguments", out var a) || a.ValueKind == JsonValueKind.Null) return;
            call.Arguments.Append(a.ValueKind == JsonValueKind.String ? a.GetString() : a.GetRawText());
            if (call.Arguments.Length > MaxArguments) throw new AiException("ai_failed", "tool arguments are too long");
        }

        public async Task<Reply> Reply(Func<string, Task>? all, Func<string, Task>? rest = null)
        {
            if (_finish.Length == 0 && !Done) throw new AiException("ai_failed", "the answer was cut off");
            var end = _thoughts.End();
            _text.Append(end);
            if (end.Length > 0 && rest is not null) await rest(end);
            if (all is not null && _text.Length > 0) await all(_text.ToString());
            var stop = _finish switch { "length" => Stop.Length, "content_filter" => Stop.Refused, _ => _calls.Count > 0 ? Stop.Tools : Stop.End };
            var calls = stop == Stop.Tools ? _calls.Select((c, n) => new ToolCall(c.Id.Length > 0 ? c.Id : "call_" + n, c.Name, c.Arguments.Length > 0 ? c.Arguments.ToString() : "{}")).ToList() : [];
            return new(_text.ToString(), calls, stop, _input, _output);
        }

        private static string Text(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        private static long Long(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var x) ? x : 0;
    }

    /// <summary>Bazı yerel modeller düşüncelerini cevabın başına &lt;think&gt; içinde yazar; bunlar cevaptan ayıklanır.</summary>
    public sealed class Thoughts
    {
        private const string Open = "<think>", Close = "</think>";
        private readonly StringBuilder _held = new();
        private int _state; // 0: başlangıç, 1: düşünüyor, 2: cevap

        public string Take(string s)
        {
            if (_state == 2 || s.Length == 0) return s;
            _held.Append(s);
            var h = _held.ToString();
            if (_state == 0)
            {
                var t = h.TrimStart();
                if (t.Length < Open.Length && Open.StartsWith(t, StringComparison.Ordinal)) return "";
                if (!t.StartsWith(Open, StringComparison.Ordinal)) { _state = 2; _held.Clear(); return h; }
                _state = 1;
            }

            var end = h.IndexOf(Close, StringComparison.Ordinal);
            if (end < 0) { if (h.Length > Close.Length) { _held.Clear(); _held.Append(h, h.Length - Close.Length, Close.Length); } return ""; }
            _state = 2;
            _held.Clear();
            return h[(end + Close.Length)..].TrimStart();
        }

        public string End() { var h = _state == 0 ? _held.ToString() : ""; _held.Clear(); _state = 2; return h; }
    }
}
