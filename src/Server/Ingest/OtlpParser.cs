using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace LogServer.Ingest;

/// <summary>
/// OTLP ExportLogsServiceRequest okur (protobuf ve JSON). Üretilmiş sınıf kullanmaz: alanlar doğrudan LogEvent'e yazılır,
/// böylece yüksek hacimde ara nesne oluşmaz.
/// </summary>
public static class OtlpParser
{
    /// <summary>Protobuf okuyucusu: yalnızca OTLP'nin kullandığı dört tel türünü bilir.</summary>
    internal ref struct Proto(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> _d = data;
        public int Field;
        private int _wire;

        public bool Next()
        {
            if (_d.IsEmpty) return false;
            var tag = Varint();
            Field = (int)(tag >> 3);
            _wire = (int)(tag & 7);
            if (Field == 0) throw new BadPayloadException("invalid protobuf tag");
            return true;
        }

        public ulong Varint()
        {
            ulong v = 0;
            for (var i = 0; i < 10; i++)
            {
                if (i >= _d.Length) break;
                var b = _d[i];
                v |= (ulong)(b & 0x7f) << (7 * i);
                if (b < 0x80) { _d = _d[(i + 1)..]; return v; }
            }

            throw new BadPayloadException("truncated protobuf varint");
        }

        public ulong Fixed64() { var s = Take(8); return BinaryPrimitives.ReadUInt64LittleEndian(s); }

        public ReadOnlySpan<byte> Bytes()
        {
            if (_wire != 2) throw new BadPayloadException("unexpected protobuf wire type");
            var n = Varint();
            return n > int.MaxValue ? throw new BadPayloadException("protobuf field too long") : Take((int)n);
        }

        public string String() => Encoding.UTF8.GetString(Bytes());

        /// <summary>Zamanlar fixed64 olmalı; bazı istemciler varint yazar, ikisi de kabul edilir.</summary>
        public ulong Number() => _wire switch { 0 => Varint(), 1 => Fixed64(), 5 => BinaryPrimitives.ReadUInt32LittleEndian(Take(4)), _ => throw new BadPayloadException("unexpected protobuf wire type") };

        public void Skip()
        {
            switch (_wire)
            {
                case 0: Varint(); break;
                case 1: Take(8); break;
                case 2: Bytes(); break;
                case 5: Take(4); break;
                default: throw new BadPayloadException("unsupported protobuf wire type");
            }
        }

        private ReadOnlySpan<byte> Take(int n)
        {
            if (n > _d.Length) throw new BadPayloadException("truncated protobuf message");
            var s = _d[..n];
            _d = _d[n..];
            return s;
        }
    }

    public static List<LogEvent> ParseProtobuf(ReadOnlySpan<byte> body)
    {
        var list = new List<LogEvent>();
        var root = new Proto(body);
        while (root.Next())
        {
            if (root.Field != 1) { root.Skip(); continue; }
            var rl = root.Bytes();
            var resource = new List<KeyValuePair<string, string>>();
            var p = new Proto(rl);
            // Kaynak öznitelikleri kayıtlardan sonra da gelebilir; önce onlar okunur.
            while (p.Next())
            {
                if (p.Field != 1) { p.Skip(); continue; }
                var res = new Proto(p.Bytes());
                while (res.Next()) if (res.Field == 1) resource.Add(KeyValue(res.Bytes())); else res.Skip();
            }

            p = new Proto(rl);
            while (p.Next())
            {
                if (p.Field != 2) { p.Skip(); continue; }
                var sl = p.Bytes();
                var scope = "";
                var s = new Proto(sl);
                while (s.Next())
                {
                    if (s.Field != 1) { s.Skip(); continue; }
                    var sc = new Proto(s.Bytes());
                    while (sc.Next()) if (sc.Field == 1) scope = sc.String(); else sc.Skip();
                }

                s = new Proto(sl);
                while (s.Next()) if (s.Field == 2) list.Add(Record(s.Bytes(), resource, scope)); else s.Skip();
            }
        }

        return list;
    }

    private static LogEvent Record(ReadOnlySpan<byte> d, List<KeyValuePair<string, string>> resource, string scope)
    {
        var e = new LogEvent();
        foreach (var r in resource) AddResource(e, r.Key, r.Value);
        ulong time = 0, observed = 0;
        var severity = 0;
        var severityText = "";
        var eventName = "";
        var p = new Proto(d);
        while (p.Next())
        {
            switch (p.Field)
            {
                case 1: time = p.Number(); break;
                case 2: severity = (int)p.Number(); break;
                case 3: severityText = p.String(); break;
                case 5: e.Message = AnyValue(p.Bytes()); break;
                case 6: var kv = KeyValue(p.Bytes()); e.SetOnRecord(kv.Key, kv.Value); break;
                case 9: e.TraceId = Convert.ToHexStringLower(p.Bytes()); break;
                case 10: e.SpanId = Convert.ToHexStringLower(p.Bytes()); break;
                case 11: observed = p.Number(); break;
                case 12: eventName = p.String(); break;
                default: p.Skip(); break;
            }
        }

        Finish(e, time, observed, severity, severityText, scope, eventName);
        return e;
    }

    private static void AddResource(LogEvent e, string key, string value)
    {
        // Kaynağın SDK bilgisi her satırda tekrar eder ve aramaya yaramaz.
        if (key.StartsWith("telemetry.sdk.", StringComparison.Ordinal) || key is "service.instance.id") return;
        e.Set(key, value);
    }

    private static void Finish(LogEvent e, ulong time, ulong observed, int severity, string severityText, string scope, string eventName)
    {
        var ns = time != 0 ? time : observed;
        e.Timestamp = ns == 0 ? DateTime.UtcNow : DateTime.UnixEpoch.AddTicks((long)(ns / 100));
        e.Nanos = (byte)(ns % 100);
        e.Level = severity switch { 0 => LogEvent.NormalizeLevel(severityText), <= 4 => "trace", <= 8 => "debug", <= 12 => "info", <= 16 => "warn", <= 20 => "error", _ => "fatal" };
        if (e.Attributes.Exists(a => a.Key is "log.iostream" or "log.file.path")) OwnName(e);
        if (scope.Length > 0) e.Attributes.Add(new("logger", scope));
        if (eventName.Length > 0) e.Attributes.Add(new("event.name", eventName));
        if (e.Message.Length == 0) e.Message = e.Template.Length > 0 ? ClefParser.Render(e.Template, e, null) : eventName.Length > 0 ? eventName : e.Exception;
        // .NET OTel dışa aktarıcısı biçimlenmemiş şablonu gövdeye yazabilir
        else if (e.Template.Length == 0 && e.Message.Contains('{') && LooksLikeTemplate(e)) { e.Template = e.Message; e.Message = ClefParser.Render(e.Template, e, null); }
    }

    // Çıktıyı ya da dosyayı okuyan ajanın bildirdiği servis, konteynerin ya da dosyanın adından bir tahmindir; uygulama satırına kendi adını yazdıysa o geçerlidir
    private static void OwnName(LogEvent e)
    {
        foreach (var name in OwnNames)
        {
            var i = e.Attributes.FindIndex(a => a.Key == name && a.Value.Length <= 200);
            // Cümlenin içindeki değer uygulamanın adı değildir
            if (i < 0 || ClefParser.Hole(e.Template, name) || ClefParser.Hole(e.Message, name)) continue;
            e.Service = e.Attributes[i].Value;
            e.Attributes.RemoveAt(i);
            return;
        }
    }

    private static readonly string[] OwnNames = ["service", "Service", "service_name", "ServiceName", "Application", "ApplicationName", "AppName", "app_name", "app"];

    private static bool LooksLikeTemplate(LogEvent e)
    {
        foreach (var a in e.Attributes) if (e.Message.Contains("{" + a.Key, StringComparison.Ordinal)) return true;
        return false;
    }

    internal static KeyValuePair<string, string> KeyValue(ReadOnlySpan<byte> d)
    {
        string k = "", v = "";
        var p = new Proto(d);
        while (p.Next()) if (p.Field == 1) k = p.String(); else if (p.Field == 2) v = AnyValue(p.Bytes()); else p.Skip();
        return new(k, v);
    }

    private static string AnyValue(ReadOnlySpan<byte> d, bool nested = false, int depth = 0)
    {
        if (depth > 16) throw new BadPayloadException("attribute nesting too deep");
        var p = new Proto(d);
        while (p.Next())
        {
            switch (p.Field)
            {
                case 1: var s = p.String(); return nested ? JsonSerializer.Serialize(s, Json.Relaxed) : s;
                case 2: return p.Varint() != 0 ? "true" : "false";
                case 3: return ((long)p.Varint()).ToString(CultureInfo.InvariantCulture);
                case 4: return BitConverter.UInt64BitsToDouble(p.Fixed64()).ToString("R", CultureInfo.InvariantCulture);
                case 5:
                    {
                        var sb = new StringBuilder("[");
                        var a = new Proto(p.Bytes());
                        while (a.Next()) if (a.Field == 1) { if (sb.Length > 1) sb.Append(','); sb.Append(AnyValue(a.Bytes(), true, depth + 1)); } else a.Skip();
                        return sb.Append(']').ToString();
                    }
                case 6:
                    {
                        var sb = new StringBuilder("{");
                        var a = new Proto(p.Bytes());
                        while (a.Next())
                        {
                            if (a.Field != 1) { a.Skip(); continue; }
                            var kv = new Proto(a.Bytes());
                            string k = "", v = "null";
                            while (kv.Next()) if (kv.Field == 1) k = kv.String(); else if (kv.Field == 2) v = AnyValue(kv.Bytes(), true, depth + 1); else kv.Skip();
                            if (sb.Length > 1) sb.Append(',');
                            sb.Append(JsonSerializer.Serialize(k, Json.Relaxed)).Append(':').Append(v);
                        }

                        return sb.Append('}').ToString();
                    }
                case 7: return Convert.ToBase64String(p.Bytes());
                default: p.Skip(); break;
            }
        }

        return nested ? "null" : "";
    }

    public static List<LogEvent> ParseJson(ReadOnlySequence<byte> body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var list = new List<LogEvent>();
            foreach (var rl in Items(doc.RootElement, "resourceLogs"))
            {
                var resource = new List<KeyValuePair<string, string>>();
                if (rl.TryGetProperty("resource", out var res)) foreach (var a in Items(res, "attributes")) resource.Add(Pair(a));
                foreach (var sl in Items(rl, "scopeLogs"))
                {
                    var scope = sl.TryGetProperty("scope", out var sc) ? Str(sc, "name") : "";
                    foreach (var r in Items(sl, "logRecords"))
                    {
                        var e = new LogEvent();
                        foreach (var a in resource) AddResource(e, a.Key, a.Value);
                        if (r.TryGetProperty("body", out var b)) e.Message = Any(b);
                        foreach (var a in Items(r, "attributes")) { var kv = Pair(a); e.SetOnRecord(kv.Key, kv.Value); }
                        e.TraceId = Str(r, "traceId").ToLowerInvariant() is { Length: > 0 } t ? t : e.TraceId;
                        e.SpanId = Str(r, "spanId").ToLowerInvariant() is { Length: > 0 } s ? s : e.SpanId;
                        Finish(e, Num(r, "timeUnixNano"), Num(r, "observedTimeUnixNano"), (int)Num(r, "severityNumber"), Str(r, "severityText"), scope, Str(r, "eventName"));
                        list.Add(e);
                    }
                }
            }

            return list;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { throw new BadPayloadException(e.Message); }
    }

    internal static JsonElement.ArrayEnumerator Items(JsonElement e, string name) => e.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray() : default;
    internal static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    internal static ulong Num(JsonElement e, string name) => !e.TryGetProperty(name, out var v) ? 0 : v.ValueKind == JsonValueKind.String ? ulong.TryParse(v.GetString(), out var n) ? n : 0 : v.ValueKind == JsonValueKind.Number && v.TryGetUInt64(out var u) ? u : 0;
    internal static KeyValuePair<string, string> Pair(JsonElement a) => new(Str(a, "key"), a.TryGetProperty("value", out var v) ? Any(v) : "");

    private static string Any(JsonElement v)
    {
        if (v.ValueKind == JsonValueKind.String) return v.GetString()!;
        if (v.ValueKind != JsonValueKind.Object) return v.GetRawText();
        foreach (var p in v.EnumerateObject())
            return p.Name switch
            {
                "stringValue" or "intValue" or "bytesValue" => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : p.Value.GetRawText(),
                "arrayValue" => "[" + string.Join(',', Items(p.Value, "values").Select(x => Quote(x))) + "]",
                "kvlistValue" => "{" + string.Join(',', Items(p.Value, "values").Select(x => JsonSerializer.Serialize(Str(x, "key"), Json.Relaxed) + ":" + (x.TryGetProperty("value", out var y) ? Quote(y) : "null"))) + "}",
                _ => p.Value.GetRawText(),
            };
        return "";
    }

    private static string Quote(JsonElement v) => v.ValueKind == JsonValueKind.Object && v.TryGetProperty("stringValue", out var s) ? JsonSerializer.Serialize(s.GetString(), Json.Relaxed) : Any(v) is { Length: > 0 } t ? t : "null";
}
