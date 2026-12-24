using System.Text.Json;
using System.Text.RegularExpressions;

namespace LogServer.Sentry;

/// <summary>Android'in ad kısaltma dosyası (R8/ProGuard mapping.txt). Her sınıf ayrı saklanır; bir çökme için yalnızca geçen sınıflar okunur.</summary>
internal static partial class Proguard
{
    [GeneratedRegex(@"^(?<real>[^\s:#][^\s:]*) -> (?<name>[^\s:]+):\s*$")] private static partial Regex Class();
    [GeneratedRegex(@"^\s+(?:(?<a>[0-9]{1,9}):(?<b>[0-9]{1,9}):)?\S+ (?<real>[^\s(]+)\([^)]*\)(?::(?<c>[0-9]{1,9}))?(?::(?<d>[0-9]{1,9}))? -> (?<name>\S+)\s*$")] private static partial Regex Method();

    /// <summary>Kısaltılmış sınıf adı ve o sınıfın satırları; ilk satır gerçek adıdır.</summary>
    public static IEnumerable<(string Name, string Data)> Classes(TextReader from)
    {
        var name = "";
        var data = new System.Text.StringBuilder();
        while (from.ReadLine() is { } line)
        {
            if (line.Length > 4000 || line.Length == 0) continue;
            if (line[0] is not (' ' or '\t' or '#') && Class().Match(line) is { Success: true } m)
            {
                if (name.Length > 0) yield return (name, data.ToString());
                name = m.Groups["name"].Value;
                data.Clear().Append(m.Groups["real"].Value).Append('\n');
            }
            // Alan adları stack'te geçmez
            else if (name.Length > 0 && (line.Contains('(') || line.Contains("sourceFile", StringComparison.Ordinal)) && data.Length < 4 << 20) data.Append(line).Append('\n');
        }

        if (name.Length > 0) yield return (name, data.ToString());
    }

    public static string Real(string data) => data[..data.IndexOf('\n')];

    /// <summary>Kısaltılmış bir satırın gerçek karşılığı; gömülmüş işlevler en içtekinden başlayarak ayrı satırdır.</summary>
    public static List<(string Function, string File, int Line)> Find(string data, string method, int line)
    {
        var real = Real(data);
        var file = "";
        var found = new List<(string Function, string File, int Line)>();
        var any = new List<string>();
        var range = "";
        foreach (var l in data.Split('\n').Skip(1))
        {
            if (l.TrimStart().StartsWith('#')) { if (l.Contains("sourceFile", StringComparison.Ordinal)) file = SourceFile(l); continue; }
            if (!l.EndsWith(" -> " + method, StringComparison.Ordinal) || Method().Match(l) is not { Success: true } m) continue;
            int N(string g) => m.Groups[g].Success ? int.Parse(m.Groups[g].Value) : 0;
            var (a, b, c, d) = (N("a"), N("b"), N("c"), N("d"));
            var fn = m.Groups["real"].Value;
            any.Add(fn);
            var key = $"{a}:{b}";
            if (found.Count > 0) { if (key != range || a == 0) continue; } // aynı aralığın ardışık satırları iç içe çağrıdır
            else if (line == 0 ? a != 0 : a != 0 && (line < a || line > b)) continue;
            range = key;
            found.Add((fn, "", c == 0 ? line : d == 0 || d - c != b - a ? c : c + line - a));
        }

        if (found.Count == 0) found.Add((any.Distinct().Count() == 1 ? any[0] : method, "", line));
        return [.. found.Select(f =>
        {
            // Başka sınıftan gömülen işlev sınıfıyla birlikte yazılıdır
            var owner = f.Function.LastIndexOf('.') is > 0 and var i ? f.Function[..i] : real;
            var name = f.Function[(f.Function.LastIndexOf('.') + 1)..];
            var simple = owner[(owner.LastIndexOf('.') + 1)..].Split('$')[0];
            var source = owner == real && file.Length > 0 ? file : simple.EndsWith("Kt", StringComparison.Ordinal) ? simple[..^2] + ".kt" : simple + ".java";
            var folder = owner.LastIndexOf('.') is > 0 and var p ? owner[..p].Replace('.', '/') + "/" : "";
            return ($"{owner}.{name}", folder + source, f.Line);
        })];
    }

    private static string SourceFile(string line)
    {
        try { using var d = JsonDocument.Parse(line[(line.IndexOf('#') + 1)..]); return Envelope.S(d.RootElement, "fileName"); }
        catch (JsonException) { return ""; }
    }
}
