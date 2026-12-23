using System.Text.Json;
using System.Text.RegularExpressions;

namespace LogServer.Ingest;

/// <summary>Başka ürünler için yazılmış toplayıcıların (Filebeat, Logstash, Fluent Bit, Promtail, Alloy, Docker) biçimlerinin ortak kısmı.</summary>
public static partial class Foreign
{
    [GeneratedRegex(@"(?:^|[\s\[|(""=])(TRACE|VERBOSE|DEBUG|INFO|INFORMATION|NOTICE|WARN|WARNING|ERROR|ERR|SEVERE|FATAL|CRITICAL|PANIC|EMERG)(?=$|[\s\]|)"":,])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LevelWord();

    // Servis adını toplayıcı değil uygulama bilir; yoksa kapsayıcı ya da iş adı en yakın bilgidir. Sıra önemlidir.
    private static readonly string[] ServiceKeys = ["service_name", "fields.service", "kubernetes.labels.app_kubernetes_io/name", "kubernetes.labels.app.kubernetes.io/name", "app_kubernetes_io_name", "kubernetes.labels.app", "kubernetes.labels.k8s-app", "kubernetes.deployment.name", "k8s.deployment.name", "kubernetes.container.name", "kubernetes.container_name", "container.name", "container_name", "container", "job", "unit", "tag", "log.syslog.appname", "facility"];
    private static readonly string[] EnvKeys = ["environment", "service.environment", "fields.env", "kubernetes.namespace_name", "kubernetes.namespace", "namespace"];

    /// <summary>
    /// Toplayıcı, uygulamanın yazdığı satırı olduğu gibi metin olarak getirir. Satır JSON ise alanları açılır, değilse seviyesi metinden okunur.
    /// </summary>
    public static LogEvent Finish(LogEvent e)
    {
        var text = e.Message.AsSpan().Trim();
        if (text.Length is > 2 and < 1_000_000 && text[0] == '{' && text[^1] == '}' && Inner(e) is { } inner) e = inner;
        if (!e.LevelKnown && e.Message.Length > 0)
        {
            var head = e.Message.Length > 160 ? e.Message[..160] : e.Message;
            var m = LevelWord().Match(head);
            e.Level = m.Success ? LogEvent.NormalizeLevel(m.Groups[1].ValueSpan) : e.Exception.Length > 0 ? "error" : "info";
        }

        if (e.Service == "unknown" && First(e, ServiceKeys) is { } s) e.Service = s.TrimStart('/');
        if (e.Env.Length == 0 && First(e, EnvKeys) is { } n) e.Env = n;
        if (e.Message.Length == 0) e.Message = e.Exception.Length > 0 ? e.Exception.Split('\n')[0].TrimEnd('\r') : "";
        return e;
    }

    private static string? First(LogEvent e, string[] keys) { foreach (var k in keys) foreach (var a in e.Attributes) if (a.Key == k && a.Value.Length > 0) return a.Value; return null; }

    private static LogEvent? Inner(LogEvent outer)
    {
        LogEvent x;
        try { x = ClefParser.ParseLine(System.Text.Encoding.UTF8.GetBytes(outer.Message)); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException or ArgumentException) { return null; }
        // Mesajı olmayan JSON bir log satırı değil, veridir; olduğu gibi kalır
        if (x.Message.Length == 0) return null;
        if (!x.TimeKnown) x.Timestamp = outer.Timestamp;
        if (!x.LevelKnown && outer.LevelKnown) { x.Level = outer.Level; x.LevelKnown = true; }
        static string Or(string a, string b) => a.Length > 0 ? a : b;
        if (x.Service == "unknown") x.Service = outer.Service;
        x.Env = Or(x.Env, outer.Env); x.Host = Or(x.Host, outer.Host); x.Version = Or(x.Version, outer.Version); x.Commit = Or(x.Commit, outer.Commit);
        x.TraceId = Or(x.TraceId, outer.TraceId); x.SpanId = Or(x.SpanId, outer.SpanId); x.Exception = Or(x.Exception, outer.Exception); x.ExceptionType = Or(x.ExceptionType, outer.ExceptionType);
        var own = x.Attributes.Select(a => a.Key).ToHashSet();
        x.Attributes.AddRange(outer.Attributes.Where(a => !own.Contains(a.Key)));
        return x;
    }
}

/// <summary>Elasticsearch _bulk gövdesi: bir işlem satırı, ardından belge.</summary>
public static class ElasticParser
{
    /// <param name="Results">Her işlemin adı ve hatası; istemci cevapta aynı sayıda öğe bekler.</param>
    public static (List<LogEvent> Events, List<(string Action, string Error)> Results) Parse(ReadOnlySpan<byte> body)
    {
        var events = new List<LogEvent>();
        var results = new List<(string, string)>();
        string? action = null;
        var n = 0;
        while (!body.IsEmpty)
        {
            var nl = body.IndexOf((byte)'\n');
            var row = (nl < 0 ? body : body[..nl]).Trim(" \r\t"u8);
            body = nl < 0 ? default : body[(nl + 1)..];
            n++;
            if (row.IsEmpty) continue;
            if (action is null)
            {
                var r = new Utf8JsonReader(row);
                try
                {
                    if (!r.Read() || r.TokenType != JsonTokenType.StartObject || !r.Read() || r.TokenType != JsonTokenType.PropertyName) throw new BadPayloadException($"line {n}: expected an action such as {{\"create\":{{}}}}");
                    action = r.GetString()!;
                }
                catch (JsonException e) { throw new BadPayloadException($"line {n}: {e.Message}"); }

                if (action == "delete") { results.Add((action, "deleting is not supported")); action = null; }
                else if (action is not ("create" or "index" or "update")) throw new BadPayloadException($"line {n}: unknown action '{action}'");
                continue;
            }

            if (action == "update") results.Add((action, "updating is not supported"));
            else
                // Tek bozuk belge diğerlerini düşürmez; istemci yalnızca onu hatalı sayar
                try { events.Add(Foreign.Finish(ClefParser.ParseLine(row))); results.Add((action, "")); }
                catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { results.Add((action, e.Message)); }
            action = null;
        }

        return (events, results);
    }
}

/// <summary>Loki itme biçimi: JSON ya da snappy ile sıkıştırılmış protobuf.</summary>
public static class LokiParser
{
    public static List<LogEvent> ParseJson(ReadOnlyMemory<byte> body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var list = new List<LogEvent>();
            foreach (var s in OtlpParser.Items(doc.RootElement, "streams"))
            {
                var labels = s.TryGetProperty("stream", out var l) && l.ValueKind == JsonValueKind.Object ? l.EnumerateObject().Select(p => new KeyValuePair<string, string>(p.Name, p.Value.ToString())).ToList() : [];
                foreach (var v in OtlpParser.Items(s, "values"))
                {
                    if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() < 2) throw new BadPayloadException("each value must be [time, line]");
                    if (!long.TryParse(v[0].ValueKind == JsonValueKind.String ? v[0].GetString() : v[0].GetRawText(), out var ns)) throw new BadPayloadException("time must be in nanoseconds");
                    var more = v.GetArrayLength() > 2 && v[2].ValueKind == JsonValueKind.Object ? v[2].EnumerateObject().Select(p => new KeyValuePair<string, string>(p.Name, p.Value.ToString())) : [];
                    list.Add(Line(DateTime.UnixEpoch.AddTicks(ns / 100), v[1].GetString() ?? "", labels, more));
                }
            }

            return list;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { throw new BadPayloadException(e.Message); }
    }

    public static List<LogEvent> ParseProtobuf(ReadOnlySpan<byte> packed, int max)
    {
        var list = new List<LogEvent>();
        var root = new OtlpParser.Proto(Snappy.Unpack(packed, max));
        while (root.Next())
        {
            if (root.Field != 1) { root.Skip(); continue; }
            var stream = root.Bytes();
            List<KeyValuePair<string, string>> labels = [];
            var p = new OtlpParser.Proto(stream);
            while (p.Next()) if (p.Field == 1) labels = Labels(p.String()); else p.Skip();
            p = new OtlpParser.Proto(stream);
            while (p.Next())
            {
                if (p.Field != 2) { p.Skip(); continue; }
                var e = new OtlpParser.Proto(p.Bytes());
                long seconds = 0, nanos = 0;
                var line = "";
                List<KeyValuePair<string, string>> more = [];
                while (e.Next())
                    switch (e.Field)
                    {
                        case 1:
                            var t = new OtlpParser.Proto(e.Bytes());
                            while (t.Next()) if (t.Field == 1) seconds = (long)t.Number(); else if (t.Field == 2) nanos = (long)t.Number(); else t.Skip();
                            break;
                        case 2: line = e.String(); break;
                        case 3:
                            var m = new OtlpParser.Proto(e.Bytes());
                            string k = "", v = "";
                            while (m.Next()) if (m.Field == 1) k = m.String(); else if (m.Field == 2) v = m.String(); else m.Skip();
                            more.Add(new(k, v));
                            break;
                        default: e.Skip(); break;
                    }

                if (seconds is < 0 or > 250_000_000_000 || nanos is < 0 or > 999_999_999) throw new BadPayloadException("invalid time");
                list.Add(Line(DateTime.UnixEpoch.AddSeconds(seconds).AddTicks(nanos / 100), line, labels, more));
            }
        }

        return list;
    }

    private static LogEvent Line(DateTime time, string line, List<KeyValuePair<string, string>> labels, IEnumerable<KeyValuePair<string, string>> more)
    {
        var e = new LogEvent { Timestamp = time, Message = line };
        foreach (var (k, v) in labels.Concat(more))
            if (k is "level" or "detected_level" or "severity") { if (v != "unknown") { e.Level = LogEvent.NormalizeLevel(v); e.LevelKnown = true; } }
            else e.Set(k, v);
        return Foreign.Finish(e);
    }

    /// <summary>{app="api", env="prod"} metnini okur; değerde Go kaçışları olabilir.</summary>
    internal static List<KeyValuePair<string, string>> Labels(string s)
    {
        var l = new List<KeyValuePair<string, string>>();
        var i = 0;
        void Space() { while (i < s.Length && s[i] is ' ' or ',' or '{') i++; }
        for (Space(); i < s.Length && s[i] != '}'; Space())
        {
            var eq = s.IndexOf('=', i);
            if (eq < 0 || eq + 1 >= s.Length || s[eq + 1] != '"') throw new BadPayloadException("invalid labels");
            var key = s[i..eq].Trim();
            var v = new System.Text.StringBuilder();
            for (i = eq + 2; ; i++)
            {
                if (i >= s.Length) throw new BadPayloadException("invalid labels");
                if (s[i] == '"') { i++; break; }
                if (s[i] == '\\' && i + 1 < s.Length) { i++; v.Append(s[i] switch { 'n' => '\n', 't' => '\t', 'r' => '\r', var c => c }); }
                else v.Append(s[i]);
            }

            l.Add(new(key, v.ToString()));
        }

        return l;
    }
}

/// <summary>Snappy blok biçimini açar. Loki istemcileri protobuf gövdeyi her zaman böyle gönderir.</summary>
public static class Snappy
{
    public static byte[] Unpack(ReadOnlySpan<byte> src, int max)
    {
        static BadPayloadException Bad() => new("invalid snappy data");
        ulong size = 0;
        var i = 0;
        for (var shift = 0; ; shift += 7)
        {
            if (i >= src.Length || shift > 28) throw Bad();
            var b = src[i++];
            size |= (ulong)(b & 0x7f) << shift;
            if (b < 0x80) break;
        }

        // Boyut bildirimi doğrulanmadan yer ayrılmaz: bir baytlık parça en çok 64 bayt açar
        if (size > (ulong)max) throw new BadPayloadException("request body is too large");
        if (size > (ulong)src.Length * 64) throw Bad();
        var dst = new byte[size];
        var o = 0;
        while (i < src.Length)
        {
            var tag = src[i++];
            int len, offset;
            if ((tag & 3) == 0)
            {
                len = tag >> 2;
                if (len >= 60)
                {
                    var n = len - 59;
                    if (i + n > src.Length) throw Bad();
                    uint v = 0;
                    for (var k = 0; k < n; k++) v |= (uint)src[i + k] << (8 * k);
                    if (v >= int.MaxValue) throw Bad();
                    len = (int)v;
                    i += n;
                }

                len++;
                if (len > src.Length - i || len > dst.Length - o) throw Bad();
                src.Slice(i, len).CopyTo(dst.AsSpan(o));
                i += len; o += len;
                continue;
            }

            switch (tag & 3)
            {
                case 1:
                    if (i + 1 > src.Length) throw Bad();
                    len = ((tag >> 2) & 7) + 4; offset = (tag >> 5 << 8) | src[i]; i += 1; break;
                case 2:
                    if (i + 2 > src.Length) throw Bad();
                    len = (tag >> 2) + 1; offset = src[i] | src[i + 1] << 8; i += 2; break;
                default:
                    if (i + 4 > src.Length) throw Bad();
                    len = (tag >> 2) + 1; offset = (int)(src[i] | (uint)src[i + 1] << 8 | (uint)src[i + 2] << 16 | (uint)src[i + 3] << 24); i += 4; break;
            }

            if (offset <= 0 || offset > o || len > dst.Length - o) throw Bad();
            for (var k = 0; k < len; k++) dst[o + k] = dst[o - offset + k]; // kaynak ve hedef üst üste binebilir
            o += len;
        }

        return o == dst.Length ? dst : throw Bad();
    }
}

/// <summary>Graylog'un GELF biçimi: Docker, Kubernetes ve birçok kütüphane doğrudan yazabilir.</summary>
public static class GelfParser
{
    private static readonly string[] Levels = ["fatal", "fatal", "fatal", "error", "warn", "info", "info", "debug"];

    public static List<LogEvent> ParseLines(ReadOnlySpan<byte> body)
    {
        var l = new List<LogEvent>();
        // Tek nesne satırlara bölünmüş olabilir; önce bütünü denenir
        if (body.Trim(" \r\n\t"u8) is var all && all.IndexOf((byte)'\n') < 0 || IsWhole(all)) { if (!all.IsEmpty) l.Add(Parse(all)); return l; }
        while (!body.IsEmpty)
        {
            var nl = body.IndexOf((byte)'\n');
            var row = (nl < 0 ? body : body[..nl]).Trim(" \r\t"u8);
            body = nl < 0 ? default : body[(nl + 1)..];
            if (!row.IsEmpty) l.Add(Parse(row));
        }

        return l;
    }

    private static bool IsWhole(ReadOnlySpan<byte> b) { var r = new Utf8JsonReader(b); try { return r.Read() && r.TrySkip() && r.BytesConsumed == b.Length; } catch (JsonException) { return false; } }

    public static LogEvent Parse(ReadOnlySpan<byte> json)
    {
        try
        {
            var r = new Utf8JsonReader(json);
            using var doc = JsonDocument.ParseValue(ref r);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new BadPayloadException("expected a JSON object");
            var e = new LogEvent { Timestamp = DateTime.UtcNow };
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                var v = p.Value.ValueKind == JsonValueKind.Null ? "" : p.Value.ToString();
                switch (p.Name)
                {
                    case "version": break; // GELF'in sürümü, uygulamanın değil
                    case "host": e.Host = v; break;
                    case "short_message": e.Message = v; break;
                    case "full_message": if (v.Length > 0) e.Exception = v; break;
                    case "timestamp" when double.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out var t) && t is > 0 and < 250_000_000_000: e.Timestamp = DateTime.UnixEpoch.AddTicks((long)(t * 1e7)); break;
                    case "level" when int.TryParse(v, out var n) && n is >= 0 and < 8: e.Level = Levels[n]; e.LevelKnown = true; break;
                    default: e.Set(p.Name.StartsWith('_') ? p.Name[1..] : p.Name, v); break;
                }
            }

            // full_message çoğu kütüphanede mesajın kendisidir; yığın izi değilse mesaj olarak kalır
            if (e.Exception.Length > 0 && !e.Exception.Contains("\n", StringComparison.Ordinal)) { if (e.Message.Length < e.Exception.Length) e.Message = e.Exception; e.Exception = ""; }
            return Foreign.Finish(e);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { throw new BadPayloadException(e.Message); }
    }
}
