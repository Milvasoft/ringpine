using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LogServer.Access;
using LogServer.Storage;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing.Template;

namespace LogServer.Ai;

/// <summary>
/// Sunucunun kendi uçları: MCP araçları bunları bulur ve ağa çıkmadan çağırır. Yetki, kapsam ve hata cevapları aynı <see cref="Guard"/>'dan geçer.
/// Yeni uç eklenince araçlara kendiliğinden girer.
/// </summary>
public sealed class ApiBook(EndpointDataSource routes, IServiceScopeFactory scopes, MetaStore meta, LogServer.Ingest.Readers readers, ILogger<Guard> log)
{
    /// <param name="Person">Yalnızca oturum açmış kişi yapabilir.</param>
    /// <param name="Destroys">Geri alınamayan kayıp doğurabilir.</param>
    internal sealed record Call(string Method, string Path, string Summary, string Details, string? Permission, bool Person, bool Destroys, string Query, string Body)
    {
        public string Line(Actor a) => $"{Method} {Path} — {Summary}{(Person ? " (only in the interface)" : Permission is { } p && !a.Can(p) ? $" (this key lacks {p})" : "")}";
    }

    private const int Most = 8 << 20;
    /// <summary>Akan, dosya alan ya da tarayıcı isteyen uçlar buradan çağrılmaz.</summary>
    private static readonly HashSet<string> Not = ["GET /api/tail", "GET /api/export", "GET /api/activity/export", "POST /api/sourcemaps", "POST /api/ai/ask", "POST /api/ai/explain", "POST /api/ai/diagnose"];
    private static readonly HashSet<string> Loses = ["POST /api/logs/purge", "POST /api/backups/{name}/restore", "PUT /api/settings/retention", "POST /api/settings/file"];
    private readonly EndpointDataSource _routes = routes;
    private readonly IServiceScopeFactory _scopes = scopes;
    private readonly MetaStore _meta = meta;
    private readonly LogServer.Ingest.Readers _readers = readers;
    private readonly ILogger<Guard> _log = log;
    private List<Call>? _all;

    private static bool Outside(string method, string path) => Not.Contains($"{method} {path}") || path.StartsWith("/api/auth", StringComparison.Ordinal) || path.StartsWith("/api/0", StringComparison.Ordinal) || path == ApiDoc.Path;
    private static string Pattern(RouteEndpoint e) => "/" + e.RoutePattern.RawText!.Trim('/').Replace(":long", "").Replace(":ulong", "");

    internal async Task<List<Call>> All(HttpContext from, CancellationToken ct)
    {
        if (_all is { } known) return known;
        var (status, text) = await Send(from, "GET", ApiDoc.Path, null, ct, own: true);
        if (status != 200) throw new ArgumentException("the list of calls is not available");
        var doc = JsonNode.Parse(text)!;
        var person = _routes.Endpoints.OfType<RouteEndpoint>().Where(e => e.Metadata.GetMetadata<PersonOnly>() is not null).SelectMany(e => Methods(e).Select(m => $"{m} {Pattern(e)}")).ToHashSet();
        var list = new List<Call>();
        foreach (var (path, ops) in doc["paths"]!.AsObject())
            foreach (var (m, op) in ops!.AsObject())
            {
                var method = m.ToUpperInvariant();
                if (Outside(method, path)) continue;
                var (summary, details) = ApiDoc.Texts.GetValueOrDefault($"{method} {path}", (path, ""));
                var query = string.Join(", ", (op!["parameters"]?.AsArray() ?? []).Where(p => (string?)p!["in"] == "query").Select(p => (string)p!["name"]!));
                var body = op["requestBody"]?["content"]?["application/json"]?["schema"] is { } s ? Shape(doc, s, 0) : "";
                var need = _routes.Endpoints.OfType<RouteEndpoint>().FirstOrDefault(e => Pattern(e) == path && Methods(e).Contains(method))?.Metadata.GetMetadata<Need>();
                list.Add(new(method, path, summary, details, need?.Permission, person.Contains($"{method} {path}"), method == "DELETE" || Loses.Contains($"{method} {path}"), query, body));
            }

        return _all = list;
    }

    private static IReadOnlyList<string> Methods(RouteEndpoint e) => e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [];

    /// <summary>Gövdenin kısa yazımı: { name: string, minutes: integer, channels: [string] }.</summary>
    private static string Shape(JsonNode doc, JsonNode s, int depth)
    {
        if ((string?)s["$ref"] is { } r) return depth > 4 ? "object" : Shape(doc, doc["components"]!["schemas"]![r.Split('/')[^1]]!, depth + 1);
        if ((s["oneOf"] ?? s["anyOf"]) is JsonArray any) return string.Join(" | ", any.Where(x => (string?)(x!["type"] as JsonValue) != "null").Select(x => Shape(doc, x!, depth)));
        var type = s["type"] is JsonArray many ? many.Select(x => (string)x!).LastOrDefault(x => x is not ("null" or "string")) ?? "string" : (string?)s["type"] ?? "any";
        return type switch
        {
            "object" when s["properties"] is JsonObject p => "{ " + string.Join(", ", p.Select(x => $"{x.Key}: {Shape(doc, x.Value!, depth + 1)}")) + " }",
            "object" when s["additionalProperties"] is JsonObject v => $"{{ [name]: {Shape(doc, v, depth + 1)} }}",
            "array" => $"[{(s["items"] is { } i ? Shape(doc, i, depth + 1) : "any")}]",
            _ => (string?)s["format"] == "date-time" ? "time" : type,
        };
    }

    // ---- Arama
    private static IEnumerable<string> Words(string s)
    {
        var at = 0;
        for (var i = 0; i <= s.Length; i++)
        {
            if (i < s.Length && char.IsAsciiLetterOrDigit(s[i])) continue;
            if (i > at) yield return Stem(s[at..i].ToLowerInvariant());
            at = i + 1;
        }
    }
    private static string Stem(string w) => w.Length > 4 && w.EndsWith("ies", StringComparison.Ordinal) ? w[..^3] + "y" : w.Length > 3 && w.EndsWith('s') && !w.EndsWith("ss", StringComparison.Ordinal) ? w[..^1] : w;
    private static readonly HashSet<string> Small = ["a", "an", "the", "of", "to", "for", "in", "on", "and", "or", "with", "all", "my", "api", "is", "how", "what", "i"];
    private static readonly Dictionary<string, string> Same = new() { ["add"] = "create", ["new"] = "create", ["make"] = "create", ["invite"] = "create", ["update"] = "change", ["edit"] = "change", ["set"] = "change", ["remove"] = "delete", ["host"] = "server", ["machine"] = "server", ["crash"] = "error", ["exception"] = "error", ["issue"] = "error", ["website"] = "uptime", ["ping"] = "uptime", ["alarm"] = "alert", ["log"] = "log", ["pause"] = "pause", ["disable"] = "pause", ["release"] = "deploy", ["cron"] = "heartbeat" };

    internal static List<Call> Find(List<Call> all, string search, int limit)
    {
        var words = Words(search).Where(w => !Small.Contains(w)).Distinct().ToList();
        if (words.Count == 0) return [];
        // Az geçen kelime daha çok şey söyler
        var said = all.Select(c => (Call: c, Main: Words(c.Summary + " " + c.Path).ToHashSet(), Extra: Words(c.Details + " " + c.Query + " " + c.Body).ToHashSet())).ToList();
        double Weight(string w) => Math.Log(1 + all.Count / (1.0 + said.Count(x => Has(x.Main, w))));
        var weights = words.ToDictionary(w => w, Weight);
        var scored = said.Select(x => (x.Call, Score: words.Sum(w => weights[w] * (Has(x.Main, w) ? 3 : Same.TryGetValue(w, out var o) && Has(x.Main, Stem(o)) ? 2 : Has(x.Extra, w) ? 1 : 0)))).Where(x => x.Score > 0).OrderByDescending(x => x.Score).ToList();
        return scored.Count == 0 ? [] : [.. scored.TakeWhile(x => x.Score >= scored[0].Score * 0.45).Take(limit).Select(x => x.Call)];
    }
    private static bool Has(HashSet<string> set, string w) => set.Contains(w) || w.Length > 4 && set.Any(x => x.Length > 4 && (x.StartsWith(w, StringComparison.Ordinal) || w.StartsWith(x, StringComparison.Ordinal)));

    // ---- Çağrı
    /// <summary>Yol ve yöntem hangi uca gidiyorsa onu bulur.</summary>
    private (RouteEndpoint Endpoint, RouteValueDictionary Values)? Route(string method, string path)
    {
        foreach (var e in _routes.Endpoints.OfType<RouteEndpoint>().Where(e => Pattern(e).StartsWith("/api", StringComparison.Ordinal) && Methods(e).Contains(method)).OrderBy(e => e.RoutePattern.InboundPrecedence))
        {
            var values = new RouteValueDictionary();
            if (new TemplateMatcher(TemplateParser.Parse(e.RoutePattern.RawText!.TrimStart('/')), []).TryMatch(path, values)) return (e, values);
        }

        return null;
    }

    /// <summary>Yolun belgedeki karşılığı; yoksa ya da buradan çağrılamıyorsa anlaşılır bir hata.</summary>
    internal async Task<Call> Match(HttpContext from, string method, string path, CancellationToken ct)
    {
        path = path.Split('?')[0];
        if (Route(method, path) is not { } r) throw new ArgumentException($"There is no {method} {path}. Look it up with find_calls.");
        var name = Pattern(r.Endpoint);
        if (Outside(method, name)) throw new ArgumentException($"{method} {name} cannot be called from here.");
        return (await All(from, ct)).FirstOrDefault(c => c.Method == method && c.Path == name) ?? throw new ArgumentException($"{method} {name} cannot be called from here.");
    }

    internal async Task<(int Status, string Body)> Send(HttpContext from, string method, string path, string? body, CancellationToken ct, bool own = false)
    {
        var cut = path.IndexOf('?');
        var (at, query) = cut < 0 ? (path, "") : (path[..cut], path[cut..]);
        if (!at.StartsWith("/api/", StringComparison.Ordinal) || Route(method, at) is not { } r || !own && Outside(method, Pattern(r.Endpoint))) throw new ArgumentException($"There is no {method} {at}. Look it up with find_calls.");
        var (key, address, host, scheme) = (from.Request.Headers.Authorization, from.Connection.RemoteIpAddress, from.Request.Host, from.Request.Scheme);
        var single = from.Request.Headers["X-Api-Key"];
        // Kendi akışında çalışır: içerideki istek, dışarıdakinin bağlamını değiştirmesin
        Task<(int, string)> run;
        using (ExecutionContext.SuppressFlow()) run = Task.Run(() => Run(r.Endpoint, r.Values, method, at, query, body, key, single, address, host, scheme, ct), CancellationToken.None);
        return await run;
    }

    private async Task<(int, string)> Run(RouteEndpoint e, RouteValueDictionary values, string method, string path, string query, string? body, Microsoft.Extensions.Primitives.StringValues key, Microsoft.Extensions.Primitives.StringValues single, IPAddress? address, HostString host, string scheme, CancellationToken ct)
    {
        await using var scope = _scopes.CreateAsyncScope();
        using var answer = new Bounded(Most);
        var c = new DefaultHttpContext { RequestServices = scope.ServiceProvider, RequestAborted = ct };
        c.Items[Guard.Inside] = true;
        c.Request.Method = method;
        c.Request.Scheme = scheme;
        c.Request.Host = host;
        c.Request.Path = PathString.FromUriComponent(path);
        c.Request.QueryString = new(query);
        c.Request.Headers.Authorization = key;
        if (single.Count > 0) c.Request.Headers["X-Api-Key"] = single;
        c.Connection.RemoteIpAddress = address;
        foreach (var (k, v) in values) c.Request.RouteValues[k] = v is string s ? Uri.UnescapeDataString(s) : v;
        if (body is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            c.Request.Body = new MemoryStream(bytes);
            c.Request.ContentLength = bytes.Length;
            c.Request.ContentType = "application/json";
        }

        c.Features.Set<IHttpRequestBodyDetectionFeature>(new HasBody(body is not null));
        c.Response.Body = answer;
        c.SetEndpoint(e);
        scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>().HttpContext = c;
        try { await new Guard(e.RequestDelegate!, _meta, _readers, _log).Invoke(c); }
        catch (BadHttpRequestException x) { return (x.StatusCode, x.Message); }
        catch (Bounded.Full) { return (413, "The answer is too large. Ask for less: a shorter time, a filter or a limit."); }
        await c.Response.CompleteAsync();
        return (c.Response.StatusCode, Encoding.UTF8.GetString(answer.GetBuffer(), 0, (int)answer.Length));
    }

    private sealed record HasBody(bool CanHaveBody) : IHttpRequestBodyDetectionFeature;
    /// <summary>Belleği büyük cevaptan korur.</summary>
    private sealed class Bounded(int most) : MemoryStream
    {
        public sealed class Full : Exception;
        private readonly int _most = most;
        private void Check(int n) { if (Length + n > _most) throw new Full(); }
        public override void Write(byte[] b, int o, int n) { Check(n); base.Write(b, o, n); }
        public override void Write(ReadOnlySpan<byte> b) { Check(b.Length); base.Write(b); }
        public override Task WriteAsync(byte[] b, int o, int n, CancellationToken ct) { Check(n); return base.WriteAsync(b, o, n, ct); }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> b, CancellationToken ct = default) { Check(b.Length); return base.WriteAsync(b, ct); }
    }

    // ---- Cevabı küçültme
    /// <summary>İstenen alanlar dışındakileri atar; hiçbiri yoksa içeriye bakar.</summary>
    internal static JsonNode? Pick(JsonNode? n, HashSet<string> keep)
    {
        switch (n)
        {
            case JsonArray a: return new JsonArray([.. a.Select(x => Pick(x, keep))]);
            case JsonObject o:
                var hit = o.Any(x => keep.Contains(x.Key));
                var made = new JsonObject();
                foreach (var (k, v) in o) if (hit ? keep.Contains(k) : v is JsonObject or JsonArray) made[k] = hit ? v?.DeepClone() : Pick(v, keep);
                return made;
            default: return n?.DeepClone();
        }
    }
}
