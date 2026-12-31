using System.Text.Json;

namespace LogServer.Ingest;

/// <summary>Bir isteğin tek adımı. Ortak alanlar (servis, sürüm, öznitelikler) ve maskeleme logla aynıdır, bu yüzden bir LogEvent taşır.</summary>
public sealed class Span
{
    public readonly LogEvent E = new();
    public string ParentId = "", Kind = "", Status = "", Events = "";
    public double DurationMs;
}

/// <summary>İz verisinin kendi kuyruğu: yoğun iz verisi logların önüne geçmesin diye ayrıdır.</summary>
public sealed class SpanQueue(Settings settings, ILogger<DiskQueue> log, Readers? readers = null) : IAsyncDisposable
{
    public const string Format = "s2";
    private const string First = "ts,trace_id,span_id,parent_id,name,kind,service,env,host,version,duration_ms,status,status_message,attrs,events,project";
    /// <summary>Eski sürümün kuyrukta bıraktığı dosyada varış anı yoktur.</summary>
    public static string Columns(string format) => format == Format ? First + ",received" : First;
    public DiskQueue Queue { get; } = new(settings, log, "spans", Format, readers);
    public ValueTask DisposeAsync() => Queue.DisposeAsync();
}

/// <summary>OTLP iz isteğini okur (protobuf ve JSON).</summary>
public static class OtlpTraces
{
    private static readonly string[] Kinds = ["", "internal", "server", "client", "producer", "consumer"];
    private static string KindOf(ulong n) => n < 6 ? Kinds[n] : "";
    private static string StatusOf(ulong n) => n == 2 ? "error" : n == 1 ? "ok" : "";
    private static void Resource(LogEvent e, string k, string v) { if (!k.StartsWith("telemetry.sdk.", StringComparison.Ordinal) && k != "service.instance.id") e.Set(k, v); }

    public static List<Span> ParseProtobuf(ReadOnlySpan<byte> body)
    {
        var list = new List<Span>();
        var root = new OtlpParser.Proto(body);
        while (root.Next())
        {
            if (root.Field != 1) { root.Skip(); continue; }
            var rs = root.Bytes();
            var resource = new List<KeyValuePair<string, string>>();
            var p = new OtlpParser.Proto(rs);
            while (p.Next())
            {
                if (p.Field != 1) { p.Skip(); continue; }
                var r = new OtlpParser.Proto(p.Bytes());
                while (r.Next()) if (r.Field == 1) resource.Add(OtlpParser.KeyValue(r.Bytes())); else r.Skip();
            }

            p = new OtlpParser.Proto(rs);
            while (p.Next())
            {
                if (p.Field != 2) { p.Skip(); continue; }
                var s = new OtlpParser.Proto(p.Bytes());
                while (s.Next()) if (s.Field == 2) list.Add(One(s.Bytes(), resource)); else s.Skip();
            }
        }

        return list;
    }

    private static Span One(ReadOnlySpan<byte> d, List<KeyValuePair<string, string>> resource)
    {
        var s = new Span();
        foreach (var (k, v) in resource) Resource(s.E, k, v);
        ulong start = 0, end = 0;
        var events = new List<object>();
        var p = new OtlpParser.Proto(d);
        while (p.Next())
            switch (p.Field)
            {
                case 1: s.E.TraceId = Convert.ToHexStringLower(p.Bytes()); break;
                case 2: s.E.SpanId = Convert.ToHexStringLower(p.Bytes()); break;
                case 4: s.ParentId = Convert.ToHexStringLower(p.Bytes()); break;
                case 5: s.E.Message = p.String(); break;
                case 6: s.Kind = KindOf(p.Number()); break;
                case 7: start = p.Number(); break;
                case 8: end = p.Number(); break;
                case 9: var a = OtlpParser.KeyValue(p.Bytes()); s.E.Attributes.Add(a); break;
                case 11:
                    var e = new OtlpParser.Proto(p.Bytes());
                    ulong t = 0;
                    var name = "";
                    var attrs = new Dictionary<string, string>();
                    while (e.Next()) if (e.Field == 1) t = e.Number(); else if (e.Field == 2) name = e.String(); else if (e.Field == 3) { var kv = OtlpParser.KeyValue(e.Bytes()); attrs[kv.Key] = kv.Value; } else e.Skip();
                    if (events.Count < 50) events.Add(new { time = Time(t), name, attrs });
                    break;
                case 15:
                    var st = new OtlpParser.Proto(p.Bytes());
                    while (st.Next()) if (st.Field == 2) s.E.Exception = st.String(); else if (st.Field == 3) s.Status = StatusOf(st.Number()); else st.Skip();
                    break;
                default: p.Skip(); break;
            }

        return End(s, start, end, events);
    }

    public static List<Span> ParseJson(ReadOnlyMemory<byte> body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var list = new List<Span>();
            foreach (var rs in OtlpParser.Items(doc.RootElement, "resourceSpans"))
            {
                var resource = rs.TryGetProperty("resource", out var r) ? OtlpParser.Items(r, "attributes").Select(OtlpParser.Pair).ToList() : [];
                foreach (var x in OtlpParser.Items(rs, "scopeSpans").SelectMany(ss => OtlpParser.Items(ss, "spans")))
                {
                    var s = new Span { ParentId = OtlpParser.Str(x, "parentSpanId").ToLowerInvariant() };
                    foreach (var (k, v) in resource) Resource(s.E, k, v);
                    s.E.TraceId = OtlpParser.Str(x, "traceId").ToLowerInvariant();
                    s.E.SpanId = OtlpParser.Str(x, "spanId").ToLowerInvariant();
                    s.E.Message = OtlpParser.Str(x, "name");
                    s.Kind = OtlpParser.Str(x, "kind") is { Length: > 0 } kind ? kind.Replace("SPAN_KIND_", "").ToLowerInvariant() is var low && Kinds.Contains(low) ? low : "" : KindOf(OtlpParser.Num(x, "kind"));
                    if (x.TryGetProperty("status", out var st)) { s.E.Exception = OtlpParser.Str(st, "message"); s.Status = OtlpParser.Str(st, "code") switch { "STATUS_CODE_ERROR" => "error", "STATUS_CODE_OK" => "ok", _ => StatusOf(OtlpParser.Num(st, "code")) }; }
                    foreach (var a in OtlpParser.Items(x, "attributes")) s.E.Attributes.Add(OtlpParser.Pair(a));
                    var events = OtlpParser.Items(x, "events").Take(50).Select(e => (object)new { time = Time(OtlpParser.Num(e, "timeUnixNano")), name = OtlpParser.Str(e, "name"), attrs = OtlpParser.Items(e, "attributes").Select(OtlpParser.Pair).GroupBy(a => a.Key).ToDictionary(g => g.Key, g => g.Last().Value) }).ToList();
                    list.Add(End(s, OtlpParser.Num(x, "startTimeUnixNano"), OtlpParser.Num(x, "endTimeUnixNano"), events));
                }
            }

            return list;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { throw new BadPayloadException(e.Message); }
    }

    private static DateTime Time(ulong ns) => ns == 0 ? DateTime.UtcNow : DateTime.UnixEpoch.AddTicks((long)(ns / 100));

    private static string? Verb(string name) => (name.StartsWith("HTTP ", StringComparison.Ordinal) ? name[5..] : name) is "GET" or "POST" or "PUT" or "PATCH" or "DELETE" or "HEAD" or "OPTIONS" ? name.Replace("HTTP ", "") : null;

    /// <summary>Kütüphaneler giden isteğe ve yolu tanınmayan gelen isteğe yalnızca "GET" adını verir. Gidende hedef sunucu, gelende sadeleştirilmiş yol eklenir.</summary>
    private static string Named(Span s, string verb)
    {
        string At(params string[] keys) => keys.Select(k => s.E.Attributes.Find(a => a.Key == k).Value).FirstOrDefault(v => !string.IsNullOrEmpty(v)) ?? "";
        if (s.Kind != "server")
        {
            var host = At("server.address", "net.peer.name", "http.host", "peer.service");
            if (host.Length == 0 && Uri.TryCreate(At("url.full", "http.url"), UriKind.Absolute, out var url)) host = url.Host;
            return host.Length > 0 ? $"{verb} {host}" : verb;
        }

        if (At("http.route") is { Length: > 0 } route) return $"{verb} {route}";
        // Botların denediği binlerce olmayan adres ayrı ayrı işlem olmasın
        if (At("http.response.status_code", "http.status_code") is "404" or "405") return $"{verb} (no route)";
        var path = At("url.path", "http.target").Split('?')[0];
        if (path.Length == 0) return verb;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return $"{verb} /{string.Join('/', parts.Take(6).Select(Part))}{(parts.Length > 6 ? "/…" : "")}";
    }

    private static string Part(string x) => x.Length > 24 || x.Any(char.IsDigit) && !(x.Length <= 4 && x[0] is 'v' or 'V') || x.Contains('%') || x.Contains('@') ? "{id}" : x;

    private static Span End(Span s, ulong start, ulong end, List<object> events)
    {
        if (s.E.TraceId.Length == 0 || s.E.SpanId.Length == 0) throw new BadPayloadException("a span needs a trace id and a span id");
        if (s.ParentId.All(c => c == '0')) s.ParentId = "";
        s.E.Timestamp = Time(start);
        s.DurationMs = end > start ? (end - start) / 1e6 : 0;
        if (Verb(s.E.Message) is { } verb) s.E.Message = Named(s, verb);
        if (events.Count > 0) s.Events = JsonSerializer.Serialize(events, Json.Relaxed);
        return s;
    }
}
