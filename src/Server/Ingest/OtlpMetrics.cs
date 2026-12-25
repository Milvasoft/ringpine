using System.Text;
using System.Text.Json;
using LogServer.Storage;

namespace LogServer.Ingest;

/// <summary>OTLP metriklerinden sayaç, ölçer ve histogramı okur. Histogramın toplamı ve adedi saklanır.
/// Türler: gauge (anlık), counter ve histogram (süreç başından beri birikimli), delta ve histogram_delta (son gönderimden beri).</summary>
public static class OtlpMetrics
{
    /// <param name="Tags">Yalnızca sunucu ve kapsayıcı kaynaklarında dolu: satırda da bulunması gereken kaynak bilgileri.</param>
    private sealed record Res(string Service, string Env, string Host, string Project, Dictionary<string, string>? Tags, SeriesGate? Admit);
    private static Res Of(LogEvent e, IngestKey k) => new(k.Service.Length > 0 ? k.Service : e.Service, e.Env, e.Host, k.Place(e.Attributes), LogServer.Hosts.HostSql.Tags(e.Attributes), k.Admit);

    public static (string Rows, int Count) Parse(ReadOnlySpan<byte> body, IngestKey key)
    {
        var sb = new StringBuilder();
        var n = 0;
        var root = new OtlpParser.Proto(body);
        while (root.Next())
        {
            if (root.Field != 1) { root.Skip(); continue; }
            var rm = root.Bytes();
            var e = new LogEvent();
            var p = new OtlpParser.Proto(rm);
            while (p.Next())
            {
                if (p.Field != 1) { p.Skip(); continue; }
                var r = new OtlpParser.Proto(p.Bytes());
                while (r.Next()) if (r.Field == 1) { var kv = OtlpParser.KeyValue(r.Bytes()); e.Set(kv.Key, kv.Value); } else r.Skip();
            }

            var res = Of(e, key);
            p = new OtlpParser.Proto(rm);
            while (p.Next())
            {
                if (p.Field != 2) { p.Skip(); continue; }
                var s = new OtlpParser.Proto(p.Bytes());
                while (s.Next()) if (s.Field == 2) n += Metric(s.Bytes(), res, sb); else s.Skip();
            }
        }

        return (sb.ToString(), n);
    }

    /// <summary>Tarayıcı ve Node dışa aktarıcılarının varsayılanı olan JSON biçimi.</summary>
    public static (string Rows, int Count) ParseJson(ReadOnlyMemory<byte> body, IngestKey key)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var sb = new StringBuilder();
            var n = 0;
            foreach (var rm in OtlpParser.Items(doc.RootElement, "resourceMetrics"))
            {
                var e = new LogEvent();
                if (rm.TryGetProperty("resource", out var r)) foreach (var a in OtlpParser.Items(r, "attributes")) { var kv = OtlpParser.Pair(a); e.Set(kv.Key, kv.Value); }
                var res = Of(e, key);
                foreach (var m in OtlpParser.Items(rm, "scopeMetrics").SelectMany(s => OtlpParser.Items(s, "metrics")))
                    foreach (var kind in (string[])["gauge", "sum", "histogram", "exponentialHistogram"])
                    {
                        if (!m.TryGetProperty(kind, out var data)) continue;
                        var stored = Kind(kind, Temporality(data), data.TryGetProperty("isMonotonic", out var mono) && mono.ValueKind == JsonValueKind.True);
                        foreach (var p in OtlpParser.Items(data, "dataPoints"))
                        {
                            var histogram = kind is "histogram" or "exponentialHistogram";
                            double? v = histogram ? Number(p, "sum") : Number(p, "asDouble") ?? Number(p, "asInt");
                            if (v is null) continue;
                            var attrs = OtlpParser.Items(p, "attributes").Select(OtlpParser.Pair).GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.Last().Value);
                            if (Write(sb, res, stored, OtlpParser.Str(m, "name"), OtlpParser.Str(m, "unit"), OtlpParser.Num(p, "timeUnixNano"), v.Value, histogram ? OtlpParser.Num(p, "count") : 1, attrs)) n++;
                        }
                    }
            }

            return (sb.ToString(), n);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { throw new BadPayloadException(e.Message); }
    }

    private static string Kind(string otlp, bool delta, bool monotonic) => otlp switch
    {
        "histogram" or "exponentialHistogram" => delta ? "histogram_delta" : "histogram",
        "sum" => delta ? "delta" : monotonic ? "counter" : "gauge",
        _ => "gauge",
    };

    // JSON'da sayı (1) ya da ad (AGGREGATION_TEMPORALITY_DELTA) olarak gelebilir
    private static bool Temporality(JsonElement data) => data.TryGetProperty("aggregationTemporality", out var v) && v.ToString() is "1" or "AGGREGATION_TEMPORALITY_DELTA";

    // int64 değerler OTLP JSON'da dize olarak gelir
    private static double? Number(JsonElement e, string name) => !e.TryGetProperty(name, out var v) ? null : v.ValueKind == JsonValueKind.Number ? v.GetDouble() : v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;

    private static int Metric(ReadOnlySpan<byte> d, Res res, StringBuilder sb)
    {
        string name = "", unit = "";
        var p = new OtlpParser.Proto(d);
        while (p.Next()) if (p.Field == 1) name = p.String(); else if (p.Field == 3) unit = p.String(); else p.Skip();
        var n = 0;
        p = new OtlpParser.Proto(d);
        while (p.Next())
        {
            var kind = p.Field switch { 5 => "gauge", 7 => "sum", 9 or 10 => "histogram", _ => null };
            if (kind is null) { p.Skip(); continue; }
            var body = p.Bytes();
            ulong temporality = 0, monotonic = 0;
            if (kind != "gauge")
            {
                var head = new OtlpParser.Proto(body);
                while (head.Next()) if (head.Field == 2) temporality = head.Number(); else if (head.Field == 3 && kind == "sum") monotonic = head.Number(); else head.Skip();
            }

            var stored = Kind(kind, temporality == 1, monotonic == 1);
            var data = new OtlpParser.Proto(body);
            while (data.Next()) if (data.Field == 1) { if (Point(data.Bytes(), stored, name, unit, res, sb)) n++; } else data.Skip();
        }

        return n;
    }

    private static bool Point(ReadOnlySpan<byte> d, string kind, string name, string unit, Res res, StringBuilder sb)
    {
        var attrs = new Dictionary<string, string>();
        ulong time = 0, count = 1;
        double value = 0;
        var has = false;
        var p = new OtlpParser.Proto(d);
        while (p.Next())
        {
            if (kind.StartsWith("histogram", StringComparison.Ordinal))
                switch (p.Field)
                {
                    case 3: time = p.Number(); break;
                    case 4: count = p.Number(); break;
                    case 5: value = BitConverter.UInt64BitsToDouble(p.Number()); has = true; break;
                    case 9: var kv = OtlpParser.KeyValue(p.Bytes()); attrs[kv.Key] = kv.Value; break;
                    default: p.Skip(); break;
                }
            else
                switch (p.Field)
                {
                    case 3: time = p.Number(); break;
                    case 4: value = BitConverter.UInt64BitsToDouble(p.Number()); has = true; break;
                    case 6: value = (long)p.Number(); has = true; break;
                    case 7: var kv = OtlpParser.KeyValue(p.Bytes()); attrs[kv.Key] = kv.Value; break;
                    default: p.Skip(); break;
                }
        }

        return has && Write(sb, res, kind, name, unit, time, value, count, attrs);
    }

    private static bool Write(StringBuilder sb, Res res, string kind, string name, string unit, ulong time, double value, ulong count, Dictionary<string, string> attrs)
    {
        if (!double.IsFinite(value)) return false;
        if (res.Tags is not null) LogServer.Hosts.HostSql.Tag(name, res.Tags, attrs);
        if (res.Admit?.Pass(res.Project, name, res.Service, res.Env, res.Host, attrs) == false) return false;
        var ts = time == 0 ? DateTime.UtcNow : DateTime.UnixEpoch.AddTicks((long)(time / 100));
        sb.Append(JsonSerializer.Serialize(new { ts = ts.ToString("yyyy-MM-dd HH:mm:ss.fff"), name, service = res.Service, env = res.Env, host = res.Host, kind, unit, value, count, attrs, project = res.Project }, Json.Relaxed)).Append('\n');
        return true;
    }
}
