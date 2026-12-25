using System.Globalization;
using System.Text;
using LogServer.Storage;

namespace LogServer.Ingest;

/// <summary>
/// Prometheus ölçümleri: metin biçimi (OpenMetrics dahil) ve remote write. Etiketlerin hepsi olduğu gibi saklanır;
/// service (yoksa job), env ve host (yoksa instance) ayrıca kendi sütununa yazılır, yetki ve süzgeç oradan çalışır.
/// </summary>
public static class Prometheus
{
    public static (string Rows, int Count) Text(ReadOnlySpan<byte> body, IngestKey key, bool openMetrics)
    {
        var sb = new StringBuilder();
        var n = 0;
        var kinds = new Dictionary<string, string>(StringComparer.Ordinal);
        var row = 0;
        foreach (var range in body.Split((byte)'\n'))
        {
            row++;
            var line = Encoding.UTF8.GetString(body[range]).AsSpan().Trim();
            if (line.IsEmpty) continue;
            if (line[0] == '#')
            {
                var p = line.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (p is ["#", "TYPE", _, _, ..]) kinds[p[2].Trim('"')] = p[3];
                continue;
            }

            try { if (Sample(line, kinds, key, openMetrics, sb)) n++; }
            catch (Exception e) when (e is FormatException or IndexOutOfRangeException or ArgumentOutOfRangeException) { throw new BadPayloadException($"line {row} is not a Prometheus sample"); }
        }

        return (sb.ToString(), n);
    }

    private static bool Sample(ReadOnlySpan<char> s, Dictionary<string, string> kinds, IngestKey key, bool openMetrics, StringBuilder sb)
    {
        var i = 0;
        while (i < s.Length && s[i] is not ('{' or ' ' or '\t')) i++;
        var name = s[..i].ToString();
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        while (s[i] is ' ' or '\t') i++;
        if (s[i] == '{')
        {
            i++;
            while (true)
            {
                while (s[i] is ' ' or ',' or '\t') i++;
                if (s[i] == '}') { i++; break; }
                var k = s[i] == '"' ? Quoted(s, ref i) : null;
                if (k is not null)
                {
                    while (s[i] is ' ' or '\t') i++;
                    if (s[i] is ',' or '}') { name = k; continue; } // {"ad.nokta", etiket="değer"}
                }
                else { var from = i; while (s[i] is not ('=' or ' ')) i++; k = s[from..i].ToString(); }
                while (s[i] is ' ' or '\t') i++;
                if (s[i++] != '=') throw new FormatException();
                while (s[i] is ' ' or '\t') i++;
                labels[k] = Quoted(s, ref i);
            }
        }

        if (name.Length == 0) throw new FormatException();
        var rest = s[i..].Trim().ToString().Split((char[])[' ', '\t'], 4, StringSplitOptions.RemoveEmptyEntries);
        var value = Number(rest[0]);
        DateTime? at = null;
        if (rest.Length > 1 && rest[1] != "#")
        {
            var t = double.Parse(rest[1], NumberStyles.Float, CultureInfo.InvariantCulture);
            at = DateTime.UnixEpoch.AddMilliseconds(openMetrics ? t * 1000 : t);
        }

        return Write(sb, key, name, labels, value, at ?? DateTime.UtcNow, Kind(name, kinds));
    }

    private static string Quoted(ReadOnlySpan<char> s, ref int i)
    {
        if (s[i++] != '"') throw new FormatException();
        var sb = new StringBuilder();
        for (; s[i] != '"'; i++)
            if (s[i] != '\\') sb.Append(s[i]);
            else sb.Append(s[++i] switch { 'n' => '\n', var c => c });
        i++;
        return sb.ToString();
    }

    internal static double Number(string s) => s.ToLowerInvariant() switch
    {
        "nan" => double.NaN,
        "+inf" or "inf" or "+infinity" or "infinity" => double.PositiveInfinity,
        "-inf" or "-infinity" => double.NegativeInfinity,
        _ => double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture),
    };

    /// <summary>Türü bildirilmemiş ölçümde ad yol gösterir: Prometheus'ta sayaçların adı böyle biter.</summary>
    private static string Kind(string name, Dictionary<string, string> kinds)
    {
        if (kinds.TryGetValue(name, out var k) && k is not ("unknown" or "untyped" or "histogram" or "summary")) return k == "counter" ? "counter" : "gauge";
        foreach (var end in (ReadOnlySpan<string>)["_total", "_bucket", "_count", "_sum"]) if (name.EndsWith(end, StringComparison.Ordinal)) return "counter";
        return "gauge";
    }

    /// <summary>Remote write 1.0: snappy ile sıkıştırılmış protobuf.</summary>
    public static (string Rows, int Count) RemoteWrite(ReadOnlySpan<byte> packed, IngestKey key, int max)
    {
        var sb = new StringBuilder();
        var n = 0;
        var kinds = new Dictionary<string, string>(StringComparer.Ordinal);
        var body = Snappy.Unpack(packed, max);
        var root = new OtlpParser.Proto(body);
        while (root.Next())
        {
            if (root.Field != 3) { root.Skip(); continue; }
            var m = new OtlpParser.Proto(root.Bytes());
            string family = "";
            ulong type = 0;
            while (m.Next()) if (m.Field == 1) type = m.Number(); else if (m.Field == 2) family = m.String(); else m.Skip();
            if (type is 1 or 2) kinds[family] = type == 1 ? "counter" : "gauge";
        }

        root = new OtlpParser.Proto(body);
        while (root.Next())
        {
            if (root.Field != 1) { root.Skip(); continue; }
            var series = root.Bytes();
            var name = "";
            var labels = new Dictionary<string, string>(StringComparer.Ordinal);
            var p = new OtlpParser.Proto(series);
            while (p.Next())
            {
                if (p.Field != 1) { p.Skip(); continue; }
                var l = new OtlpParser.Proto(p.Bytes());
                string k = "", v = "";
                while (l.Next()) if (l.Field == 1) k = l.String(); else if (l.Field == 2) v = l.String(); else l.Skip();
                if (k == "__name__") name = v; else labels[k] = v;
            }

            if (name.Length == 0) continue;
            p = new OtlpParser.Proto(series);
            while (p.Next())
            {
                if (p.Field != 2) { p.Skip(); continue; }
                var x = new OtlpParser.Proto(p.Bytes());
                double value = 0;
                long ms = 0;
                while (x.Next()) if (x.Field == 1) value = BitConverter.UInt64BitsToDouble(x.Number()); else if (x.Field == 2) ms = (long)x.Number(); else x.Skip();
                if (Math.Abs(ms) < 100_000_000_000_000 && Write(sb, key, name, labels, value, DateTime.UnixEpoch.AddMilliseconds(ms), Kind(name, kinds))) n++;
            }
        }

        return (sb.ToString(), n);
    }

    private static bool Write(StringBuilder sb, IngestKey key, string name, Dictionary<string, string> labels, double value, DateTime at, string kind)
    {
        // Kaybolan serinin işareti de NaN'dır; saklanmaz, seri beş dakika sonra sorgudan düşer
        if (!double.IsFinite(value) || at.Year is < 1980 or > 2200) return false;
        string L(string a, string b) => labels.TryGetValue(a, out var v) || labels.TryGetValue(b, out v) ? v : "";
        var project = key.Place(labels);
        var service = key.Service.Length > 0 ? key.Service : L("service", "job");
        string env = L("env", "environment"), host = L("host", "instance");
        if (key.Admit?.Pass(project, name, service, env, host, labels) == false) return false;
        sb.Append(System.Text.Json.JsonSerializer.Serialize(new { ts = at.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture), name, service, env, host, kind, unit = "", value, count = 1, attrs = labels, project }, Json.Relaxed)).Append('\n');
        return true;
    }
}
