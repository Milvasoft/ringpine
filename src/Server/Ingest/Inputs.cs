using System.Globalization;
using System.Text;
using System.Text.Json;
using LogServer.Access;
using LogServer.Storage;

namespace LogServer.Ingest;

/// <summary>Kendi cevap biçimi olan HTTP girişleri: düz JSON, Splunk HEC ve AWS Data Firehose. Denetim, sınır ve yazma <see cref="IngestEndpoints"/> ile ortaktır.</summary>
public static class Inputs
{
    private static readonly string[] HecPaths = ["/services/collector", "/services/collector/event", "/services/collector/event/1.0"];
    private static readonly string[] RawPaths = ["/services/collector/raw", "/services/collector/raw/1.0"];
    private static long _ack;

    public static void Map(WebApplication app)
    {
        app.MapPost("/ingest/json", Json);
        app.MapPost("/firehose", Firehose);
        foreach (var p in HecPaths) app.MapPost(p, c => Hec(c, raw: false));
        foreach (var p in RawPaths) app.MapPost(p, c => Hec(c, raw: true));
        // Docker'ın splunk sürücüsü açılışta OPTIONS ile adresi dener ve 200 bekler
        foreach (var p in (string[])["/ingest/json", .. HecPaths, .. RawPaths]) app.MapMethods(p, ["OPTIONS"], c => { IngestEndpoints.Cors(c); return Task.CompletedTask; });
        foreach (var p in new[] { "/services/collector/health", "/services/collector/health/1.0" }) app.MapGet(p, Health);
        app.MapPost("/services/collector/ack", Acks);
    }

    /// <summary>Bağlan sayfası örneklerde gerçek kapıları gösterir. Giriş ayrı sunucudaysa buradaki sıfırlar o sunucuyu anlatmaz.</summary>
    public static void MapApi(WebApplication app) => app.MapGet("/api/inputs", (Settings s) => new { here = s.Ingests, syslog = s.SyslogPort, syslogTls = s.SyslogTlsPort, forward = s.ForwardPort, forwardTls = s.ForwardTlsPort, forwardKey = s.ForwardKey.Length > 0 }).Need(null);

    private static async Task Json(HttpContext c)
    {
        IngestEndpoints.Cors(c);
        var n = 0;
        var (status, error) = await IngestEndpoints.Process(c, new(null, "", 1, (b, room) => { var l = PlainJson.Parse(b.Span, room); n = l.Count; return l; }));
        Retry(c, status);
        c.Response.StatusCode = status;
        await c.Response.WriteAsJsonAsync(error is null ? new { accepted = n } : (object)new { error });
    }

    // ---- Splunk HTTP Event Collector

    private static string? SplunkKey(HttpContext c)
    {
        var a = c.Request.Headers.Authorization.ToString();
        return a.StartsWith("Splunk ", StringComparison.OrdinalIgnoreCase) ? a[7..].Trim() : Guard.Key(c.Request);
    }

    private static async Task Hec(HttpContext c, bool raw)
    {
        IngestEndpoints.Cors(c);
        var key = SplunkKey(c);
        HecParser.Problem? bad = null;
        var q = c.Request.Query;
        var (status, error) = await IngestEndpoints.Process(c, new(key, "", 1, (b, room) =>
        {
            var (list, problem) = raw ? HecParser.Raw(b.Span, q["host"].ToString(), q["source"].ToString(), q["sourcetype"].ToString(), q["index"].ToString(), room) : HecParser.Events(b.Span, room);
            bad = problem;
            return list;
        }));
        // Splunk'taki gibi: bozuk olaydan öncekiler alınır, cevap hangisinin bozuk olduğunu söyler
        if (status == 200 && bad is { } p) { Interlocked.Increment(ref c.RequestServices.GetRequiredService<IngestStats>().RejectedBad); await Reply(c, 400, p.Text, p.Code, p.Event); return; }
        switch (status)
        {
            case 200:
                // Kanal gönderen istemci onay numarası bekleyebilir. Cevap zaten diske yazıldıktan sonra gittiği için her numara onaylıdır
                c.Response.StatusCode = 200;
                await c.Response.WriteAsJsonAsync(Channel(c) ? new { text = "Success", code = 0, ackId = Interlocked.Increment(ref _ack) } : (object)new { text = "Success", code = 0 });
                return;
            case 401: await (key is null ? Reply(c, 401, "Token is required", 2) : Reply(c, 403, "Invalid token", 4)); return;
            // HEC istemcilerinin çoğu 4xx'i kalıcı sayıp veriyi atar; beklemesi gereken herkese 503 gider
            case 429 or 503: Retry(c, 429); await Reply(c, 503, "Server is busy", 9); return;
            case 413: await Reply(c, 413, "Request entity too large", 27); return;
            default: await Reply(c, 400, error == "invalid compressed body" ? "Invalid data format" : error ?? "Invalid data format", 6); return;
        }
    }

    private static bool Channel(HttpContext c) => c.Request.Headers.ContainsKey("X-Splunk-Request-Channel") || c.Request.Query.ContainsKey("channel");

    private static Task Reply(HttpContext c, int status, string text, int code, int? number = null)
    {
        c.Response.StatusCode = status;
        return c.Response.WriteAsJsonAsync(number is { } n ? new Dictionary<string, object> { ["text"] = text, ["code"] = code, ["invalid-event-number"] = n } : new Dictionary<string, object> { ["text"] = text, ["code"] = code });
    }

    private static Task Health(HttpContext c) =>
        c.RequestServices.GetRequiredService<MetaStore>().Ready && c.RequestServices.GetRequiredService<DiskQueue>().Full(0) is null ? Reply(c, 200, "HEC is healthy", 17) : Reply(c, 503, "HEC is unhealthy, queues are full", 18);

    private static async Task Acks(HttpContext c)
    {
        var s = c.RequestServices.GetRequiredService<Settings>();
        var key = SplunkKey(c);
        if (!s.OpenIngest && (key is null || c.RequestServices.GetRequiredService<MetaStore>().Ingest(key) is null)) { await (key is null ? Reply(c, 401, "Token is required", 2) : Reply(c, 403, "Invalid token", 4)); return; }
        try
        {
            if (c.Request.ContentLength is null or > 1 << 20) { await Reply(c, 400, "Invalid data format", 6); return; }
            using var d = await JsonDocument.ParseAsync(c.Request.Body, default, c.RequestAborted);
            var acks = new Dictionary<string, bool>();
            foreach (var x in d.RootElement.GetProperty("acks").EnumerateArray()) acks[x.GetInt64().ToString(CultureInfo.InvariantCulture)] = true;
            await c.Response.WriteAsJsonAsync(new { acks });
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { await Reply(c, 400, "Invalid data format", 6); }
    }

    // ---- AWS Data Firehose

    private static async Task Firehose(HttpContext c)
    {
        var h = c.Request.Headers;
        var id = h["X-Amz-Firehose-Request-Id"].ToString();
        var key = h["X-Amz-Firehose-Access-Key"].ToString() is { Length: > 0 } k ? k.Trim() : null;
        var max = c.RequestServices.GetRequiredService<Settings>().MaxBodyBytes * 4L;
        // Firehose yeniden denemede aynı istek kimliğini gönderir; parti kimliği olarak kullanılınca satır iki kez yazılmaz
        var (status, error) = await IngestEndpoints.Process(c, new(key, id.Length is > 0 and <= 100 ? "firehose:" + id : "", 4, (b, room) => FirehoseParser.Parse(b, h["X-Amz-Firehose-Common-Attributes"].ToString(), max, ref id, room)));
        Retry(c, status);
        c.Response.StatusCode = status;
        // Firehose cevapta sıkıştırma kabul etmez ve uzunluğun yazılmasını ister
        c.Response.Headers.ContentEncoding = "identity";
        c.Response.ContentType = "application/json";
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var body = JsonSerializer.SerializeToUtf8Bytes(error is null ? new { requestId = id, timestamp = now } : (object)new { requestId = id, timestamp = now, errorMessage = error.Length > 1000 ? error[..1000] : error });
        c.Response.ContentLength = body.Length;
        await c.Response.Body.WriteAsync(body);
    }

    private static void Retry(HttpContext c, int status) { if (status is 429 or 503) c.Response.Headers.RetryAfter = c.Items["retry"] is int wait ? wait.ToString(CultureInfo.InvariantCulture) : "2"; }
}

/// <summary>Splunk HEC gövdeleri: art arda JSON zarfları ya da düz satırlar.</summary>
public static class HecParser
{
    public sealed record Problem(string Text, int Code, int? Event = null);
    // Biçimin adı olan türler servis adı sayılmaz
    private static readonly HashSet<string> Formats = new(StringComparer.OrdinalIgnoreCase) { "_json", "json", "json_no_timestamp", "httpevent", "generic_single_line", "manual", "access_combined", "syslog", "log4j", "log", "text", "csv" };

    internal static (List<LogEvent> Events, Problem? Bad) Events(ReadOnlySpan<byte> body, Room? room = null)
    {
        var list = new List<LogEvent>();
        var r = new Utf8JsonReader(body, PlainJson.Many);
        try
        {
            while (r.Read())
            {
                // Bazı istemciler zarfları dizi içinde gönderir
                if (r.TokenType is JsonTokenType.StartArray or JsonTokenType.EndArray && r.CurrentDepth == 0) continue;
                if (r.TokenType != JsonTokenType.StartObject) return (list, new("Invalid data format", 6, list.Count));
                if (One(ref r, list, room) is { } bad) return (list, bad);
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { return (list, new("Invalid data format", 6, list.Count)); }

        return list.Count == 0 ? (list, new("No data", 5)) : (list, null);
    }

    private static Problem? One(ref Utf8JsonReader r, List<LogEvent> list, Room? room)
    {
        var f = new Fields(new() { Timestamp = DateTime.UtcNow });
        string host = "", source = "", type = "", index = "";
        DateTime? time = null;
        bool has = false, blank = false;
        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
        {
            var name = r.GetString();
            r.Read();
            switch (name)
            {
                case "time": var v = ClefParser.Text(ref r); if (v.Length > 0) time = Fields.Time(v) ?? time; break;
                case "host": host = ClefParser.Text(ref r); break;
                case "source": source = ClefParser.Text(ref r); break;
                case "sourcetype": type = ClefParser.Text(ref r); break;
                case "index": index = ClefParser.Text(ref r); break;
                case "event":
                    has = r.TokenType != JsonTokenType.Null;
                    if (r.TokenType == JsonTokenType.StartObject) PlainJson.Read(ref r, ref f);
                    else { var text = ClefParser.Text(ref r); blank = has && string.IsNullOrWhiteSpace(text); f.Put("message", text); }
                    break;
                case "fields" when r.TokenType == JsonTokenType.StartObject: PlainJson.Read(ref r, ref f); break;
                default: r.Skip(); break;
            }
        }

        if (!has) return new("Event field is required", 12, list.Count);
        if (blank) return new("Event field cannot be blank", 13, list.Count);
        room?.Event(f.E);
        list.Add(Finish(f, time, host, source, type, index));
        return null;
    }

    /// <summary>Zarfın zamanı ve bilgisayar adı, olayın içindekilerden önce gelir.</summary>
    private static LogEvent Finish(Fields f, DateTime? time, string host, string source, string type, string index)
    {
        var e = f.E;
        if (time is { } t) { e.Timestamp = t; e.TimeKnown = true; }
        if (host.Length > 0) e.Host = host;
        foreach (var (k, v) in (ReadOnlySpan<(string, string)>)[("source", source), ("sourcetype", type), ("index", index)]) if (v.Length > 0) e.Attributes.Add(new(k, v));
        e = f.Done();
        if (time is { } own) e.Timestamp = own;
        if (e.Service == "unknown") e.Service = type.Length > 0 && !Formats.Contains(type) ? type : source.Length > 0 && !source.StartsWith("http:", StringComparison.OrdinalIgnoreCase) ? source[(source.LastIndexOfAny(['/', '\\']) + 1)..] is { Length: > 0 } last ? last : source : "unknown";
        return e;
    }

    /// <summary>Her satır bir olaydır; girintili devam satırları (yığın izi) öncekine eklenir.</summary>
    internal static (List<LogEvent> Events, Problem? Bad) Raw(ReadOnlySpan<byte> body, string host = "", string source = "", string type = "", string index = "", Room? room = null)
    {
        var list = new List<LogEvent>();
        foreach (var s in Lines(body, room))
        {
            var f = new Fields(new() { Timestamp = DateTime.UtcNow });
            f.Put("message", s);
            list.Add(Finish(f, null, host, source, type, index));
        }

        return list.Count == 0 ? (list, new("No data", 5)) : (list, null);
    }

    internal static List<string> Lines(ReadOnlySpan<byte> body, Room? room = null)
    {
        var l = new List<string>();
        var start = 0;
        void Add(ReadOnlySpan<byte> all, int from, int to) { var row = all[from..to].TrimEnd("\r\n "u8); if (row.Trim(" \t"u8).IsEmpty) return; room?.Event(); l.Add(Encoding.UTF8.GetString(row)); }
        for (var i = 0; i < body.Length;)
        {
            var nl = body[i..].IndexOf((byte)'\n');
            i = nl < 0 ? body.Length : i + nl + 1;
            var more = i < body.Length && (body[i] is (byte)' ' or (byte)'\t' || body[i..].StartsWith("Caused by: "u8));
            if (more) continue;
            Add(body, start, i);
            start = i;
        }

        return l;
    }
}

/// <summary>Firehose'un HTTP hedefi: base64 kayıtlar. CloudWatch Logs aboneliğinin sıkıştırılmış paketi açılır, diğerleri JSON ya da düz satır sayılır.</summary>
public static class FirehoseParser
{
    internal static List<LogEvent> Parse(ReadOnlyMemory<byte> body, string commonAttributes, long max, ref string id, Room? room = null)
    {
        var list = new List<LogEvent>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (id.Length == 0 && root.TryGetProperty("requestId", out var r)) id = r.ToString();
            if (!root.TryGetProperty("records", out var records) || records.ValueKind != JsonValueKind.Array) throw new BadPayloadException("'records' is missing");
            var common = new List<KeyValuePair<string, string>>();
            if (commonAttributes.Length > 0)
            {
                using var a = JsonDocument.Parse(commonAttributes);
                if (a.RootElement.TryGetProperty("commonAttributes", out var all) && all.ValueKind == JsonValueKind.Object) foreach (var p in all.EnumerateObject()) common.Add(new(p.Name, p.Value.ToString()));
            }

            var left = max;
            foreach (var x in records.EnumerateArray())
            {
                if (!x.TryGetProperty("data", out var d) || !d.TryGetBytesFromBase64(out var data)) throw new BadPayloadException("a record must have base64 'data'");
                if (data.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x1f, 0x8b])) data = ForwardParser.Inflate(data, left, room);
                if ((left -= data.Length) < 0) throw new BadPayloadException("too large when unpacked");
                Record(data, common, list, room);
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { throw new BadPayloadException(e.Message); }

        return list;
    }

    private static void Record(byte[] data, List<KeyValuePair<string, string>> common, List<LogEvent> to, Room? room)
    {
        var from = to.Count;
        var text = data.AsSpan().Trim(" \r\n\t"u8);
        if (text.IsEmpty) return;
        if (text[0] == '{')
        {
            var packet = false;
            try { packet = CloudWatch(text, to, room); } catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { } // pakete benzeyen başka bir kayıt
            if (!packet)
            {
                to.RemoveRange(from, to.Count - from);
                try { to.AddRange(PlainJson.Parse(text, room)); }
                catch (BadPayloadException) { Plain(text, to, room); } // '{' ile başlayan düz metin
            }
        }
        else Plain(text, to, room);

        foreach (var e in to.Skip(from))
            foreach (var (k, v) in common)
                switch (k)
                {
                    // Elle verilen ad, log grubundan tahmin edilenden önce gelir
                    case "service" or "service.name" or "app": e.Service = v; break;
                    default: e.Set(k, v); break;
                }
    }

    private static void Plain(ReadOnlySpan<byte> text, List<LogEvent> to, Room? room)
    {
        foreach (var s in HecParser.Lines(text, room)) { var f = new Fields(new() { Timestamp = DateTime.UtcNow }); f.Put("message", s); to.Add(f.Done()); }
    }

    private static bool CloudWatch(ReadOnlySpan<byte> text, List<LogEvent> to, Room? room)
    {
        if (text.IndexOf("\"messageType\""u8) < 0 || text.IndexOf("\"logGroup\""u8) < 0) return false;
        // Bir kayıtta birden çok paket art arda gelebilir
        var r = new Utf8JsonReader(text, PlainJson.Many);
        while (r.Read())
        {
            if (r.TokenType != JsonTokenType.StartObject) throw new JsonException("expected a JSON object");
            using var doc = JsonDocument.ParseValue(ref r);
            var o = doc.RootElement;
            string S(string n) => o.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            // Aynı adları kullanan bir uygulama kaydı paket değildir; log olarak kalır
            if (S("messageType") is not ("DATA_MESSAGE" or "CONTROL_MESSAGE")) return false;
            if (S("messageType") != "DATA_MESSAGE" || !o.TryGetProperty("logEvents", out var events) || events.ValueKind != JsonValueKind.Array) continue; // CONTROL_MESSAGE bağlantı denemesidir
            string group = S("logGroup"), stream = S("logStream"), owner = S("owner");
            var service = group.TrimEnd('/') is var g ? g[(g.LastIndexOf('/') + 1)..] : "";
            foreach (var x in events.EnumerateArray())
            {
                room?.Event();
                var f = new Fields(new() { Timestamp = DateTime.UtcNow });
                if (x.TryGetProperty("timestamp", out var t) && t.TryGetInt64(out var ms) && Fields.Time(ms) is { } at) { f.E.Timestamp = at; f.E.TimeKnown = true; }
                f.Put("message", x.TryGetProperty("message", out var m) ? m.ToString() : "");
                foreach (var (k, v) in (ReadOnlySpan<(string, string)>)[("aws.log_group", group), ("aws.log_stream", stream), ("aws.account", owner)]) if (v.Length > 0) f.E.Attributes.Add(new(k, v));
                var e = f.Done();
                if (e.Service == "unknown" && service.Length > 0) e.Service = service;
                to.Add(e);
            }
        }

        return true;
    }
}
