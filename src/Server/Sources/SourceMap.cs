using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace LogServer.Sources;

/// <param name="Line">1'den başlar.</param>
/// <param name="Name">Haritada o yer için yazan ad; çağrılan işlevin adıdır, çağıranın değil.</param>
/// <param name="From">Context'in ilk satırının numarası.</param>
public sealed record Original(string File, int Line, int Column, string Name, bool Library, int From, string[] Context);

/// <summary>
/// Source map (sürüm 3) okuyucusu. Harita belleğe açılmaz: istenen yerler tek geçişte bulunur, bu yüzden
/// 60 MB'lık bir harita da kendi boyutundan fazla yer tutmaz.
/// </summary>
public static class SourceMap
{
    private const int Around = 3, MaxLine = 300, MaxTokens = 5_000_000;
    private static readonly sbyte[] Digits = [.. Enumerable.Range(0, 128).Select(i => (sbyte)"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/".IndexOf((char)i))];

    /// <summary>Yüklenen dosya gerçekten bir harita mı? Değilse nedeni, haritaysa null döner.</summary>
    public static string? Check(ReadOnlyMemory<byte> file)
    {
        try
        {
            // Milyonlarca küçük değer ("0,0,0") sıkışınca birkaç KB'dir, belge olarak açılınca yüzlerce MB; önce yer tutmadan sayılır
            var count = new Utf8JsonReader(Trim(file).Span, new JsonReaderOptions { MaxDepth = 16 });
            for (var i = 0; count.Read(); i++) if (i >= MaxTokens) return "sourcemap_large";
            using var d = JsonDocument.Parse(Trim(file), new() { MaxDepth = 16 });
            var r = d.RootElement;
            if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("version", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var n) || n != 3) return "sourcemap_version";
            return r.TryGetProperty("sections", out var s) ? s.ValueKind == JsonValueKind.Array ? null : "sourcemap_invalid" : r.TryGetProperty("mappings", out var m) && m.ValueKind == JsonValueKind.String && r.TryGetProperty("sources", out var l) && l.ValueKind == JsonValueKind.Array ? null : "sourcemap_invalid";
        }
        catch (JsonException) { return "sourcemap_invalid"; }
    }

    /// <param name="at">Üretilmiş dosyadaki yerler: satır ve sütun, ikisi de 1'den başlar.</param>
    public static Original?[] Find(ReadOnlyMemory<byte> file, IReadOnlyList<(int Line, int Column)> at)
    {
        var found = new Original?[at.Count];
        try
        {
            using var d = JsonDocument.Parse(Trim(file), new() { MaxDepth = 16 });
            var r = d.RootElement;
            if (!r.TryGetProperty("sections", out var sections) || sections.ValueKind != JsonValueKind.Array) { In(r, [.. at.Select((p, i) => (i, p.Line - 1, p.Column - 1))], found); return found; }
            // Parçalı harita: her yer, kendisinden önce başlayan son parçada aranır
            var starts = sections.EnumerateArray().Select(s => (Line: Int(s.GetProperty("offset"), "line"), Column: Int(s.GetProperty("offset"), "column"), Map: s.TryGetProperty("map", out var m) ? m : default)).ToList();
            foreach (var g in at.Select((p, i) => (i, Line: p.Line - 1, Column: p.Column - 1, S: starts.FindLastIndex(s => s.Line < p.Line - 1 || s.Line == p.Line - 1 && s.Column <= p.Column - 1))).Where(x => x.S >= 0).GroupBy(x => x.S))
            {
                var s = starts[g.Key];
                if (s.Map.ValueKind == JsonValueKind.Object) In(s.Map, [.. g.Select(x => (x.i, x.Line - s.Line, x.Line == s.Line ? x.Column - s.Column : x.Column))], found);
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException) { }
        return found;
    }

    private static void In(JsonElement map, List<(int Index, int Line, int Column)> want, Original?[] found)
    {
        if (!map.TryGetProperty("mappings", out var m) || m.ValueKind != JsonValueKind.String || !map.TryGetProperty("sources", out var sources)) return;
        var raw = JsonMarshal.GetRawUtf8Value(m);
        raw = raw[1..^1];
        var hits = Scan(raw.Contains((byte)'\\') ? Encoding.UTF8.GetBytes(m.GetString()!) : raw, [.. want.Select(w => (w.Line, w.Column))]);
        var root = map.TryGetProperty("sourceRoot", out var sr) && sr.ValueKind == JsonValueKind.String ? sr.GetString()! : "";
        var ignored = new[] { "ignoreList", "x_google_ignoreList" }.SelectMany(k => map.TryGetProperty(k, out var l) && l.ValueKind == JsonValueKind.Array ? l.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Number).Select(x => x.TryGetInt32(out var i) ? i : -1) : []).ToHashSet();
        var content = new Dictionary<int, string>();
        for (var k = 0; k < want.Count; k++)
        {
            if (hits[k] is not { } h || h.Source < 0 || h.Source >= sources.GetArrayLength() || sources[h.Source].ValueKind != JsonValueKind.String || h.Line < 0) continue;
            var name = h.Name >= 0 && map.TryGetProperty("names", out var names) && names.ValueKind == JsonValueKind.Array && h.Name < names.GetArrayLength() && names[h.Name].ValueKind == JsonValueKind.String ? names[h.Name].GetString()! : "";
            if (!content.TryGetValue(h.Source, out var text)) content[h.Source] = text = map.TryGetProperty("sourcesContent", out var sc) && sc.ValueKind == JsonValueKind.Array && h.Source < sc.GetArrayLength() && sc[h.Source].ValueKind == JsonValueKind.String ? sc[h.Source].GetString()! : "";
            var path = Clean(root, sources[h.Source].GetString()!);
            var from = Math.Max(0, h.Line - Around);
            found[want[k].Index] = new(path, h.Line + 1, h.Column + 1, name.Length > 200 ? name[..200] : name, ignored.Contains(h.Source) || path.Contains("node_modules/", StringComparison.Ordinal) || path.StartsWith("webpack/", StringComparison.Ordinal), from + 1, Lines(text, from, h.Line + Around));
        }
    }

    internal readonly record struct Spot(int Source, int Line, int Column, int Name);

    /// <summary>Her yer için, aynı satırda ondan önce başlayan son parça.</summary>
    internal static Spot?[] Scan(ReadOnlySpan<byte> s, (int Line, int Column)[] want)
    {
        var r = new Spot?[want.Length];
        var order = Enumerable.Range(0, want.Length).OrderBy(i => want[i].Line).ThenBy(i => want[i].Column).ToArray();
        int next = 0, line = 0, column = 0, source = 0, sl = 0, sc = 0, name = 0;
        Spot? last = null;
        Span<int> v = stackalloc int[5];
        var p = 0;
        // Stack'te ":0:5" da yazabilir; öne sıralanan böyle bir yer ilk satırdakileri bekletmesin
        while (next < order.Length && want[order[next]].Line < 0) next++;
        while (next < order.Length)
        {
            if (p >= s.Length || s[p] == ';')
            {
                // Satır bitti: bu satırda sırası gelmeyenler son parçaya düşer
                while (next < order.Length && want[order[next]].Line == line) r[order[next++]] = last;
                if (p >= s.Length) break;
                line++; column = 0; last = null; p++;
                while (next < order.Length && want[order[next]].Line < line) next++;
                continue;
            }

            if (s[p] == ',') { p++; continue; }
            var n = 0;
            while (p < s.Length && s[p] is not ((byte)',' or (byte)';'))
            {
                long value = 0;
                var shift = 0;
                int digit;
                do
                {
                    if (p >= s.Length || s[p] >= 128 || (digit = Digits[s[p]]) < 0 || shift > 30) return r; // bozuk harita: buraya kadar bulunanlar geçerli
                    value |= (long)(digit & 31) << shift;
                    shift += 5; p++;
                } while ((digit & 32) != 0);
                if (n < 5) v[n++] = (int)((value & 1) != 0 ? -(value >> 1) : value >> 1);
            }

            column = unchecked(column + v[0]);
            while (next < order.Length && want[order[next]] is var w && w.Line == line && w.Column < column) r[order[next++]] = last;
            if (n >= 4) { source = unchecked(source + v[1]); sl = unchecked(sl + v[2]); sc = unchecked(sc + v[3]); if (n > 4) name = unchecked(name + v[4]); last = new(source, sl, sc, n > 4 ? name : -1); }
            else last = null;
        }

        return r;
    }

    /// <summary>"webpack://app/./src/a.ts?1f2a" ve "../../src/a.ts" gibi yollar depodaki yola indirilir.</summary>
    internal static string Clean(string root, string path)
    {
        if (root.Length > 0 && !path.Contains("://", StringComparison.Ordinal) && !path.StartsWith('/')) path = root.TrimEnd('/') + "/" + path;
        if (path.IndexOf("://", StringComparison.Ordinal) is > 0 and var i)
        {
            var web = path.StartsWith("http", StringComparison.Ordinal) || path.StartsWith("webpack", StringComparison.Ordinal) || path.StartsWith("turbopack", StringComparison.Ordinal);
            var rest = path[(i + 3)..];
            path = web && rest.IndexOf('/') is >= 0 and var j ? rest[(j + 1)..] : rest;
        }

        if (path.IndexOf('?') is > 0 and var q) path = path[..q];
        var parts = new List<string>();
        foreach (var x in path.Replace('\\', '/').Split('/')) if (x == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); } else if (x is not ("" or ".")) parts.Add(x);
        path = string.Join('/', parts);
        return path.Length > 500 ? path[^500..] : path;
    }

    private static string[] Lines(string text, int from, int to)
    {
        if (text.Length == 0) return [];
        var l = new List<string>();
        int at = 0, n = 0;
        while (at <= text.Length && n <= to)
        {
            var end = text.IndexOf('\n', at);
            if (end < 0) end = text.Length;
            if (n >= from) { var s = text.AsSpan(at, end - at).TrimEnd('\r'); l.Add(s.Length > MaxLine ? s[..MaxLine].ToString() + "…" : s.ToString()); }
            at = end + 1; n++;
        }

        return [.. l];
    }

    /// <summary>Bazı sunucular haritanın başına ")]}'" yazar; bir de BOM olabilir.</summary>
    private static ReadOnlyMemory<byte> Trim(ReadOnlyMemory<byte> f)
    {
        if (f.Span.StartsWith("\uFEFF"u8)) f = f[3..];
        if (f.Span.StartsWith(")]}"u8)) { var i = f.Span.IndexOf((byte)'\n'); if (i >= 0) f = f[(i + 1)..]; }
        return f;
    }

    private static int Int(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : 0;
}
