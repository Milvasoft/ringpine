using System.Text;
using System.Text.RegularExpressions;

namespace LogServer.Processing;

/// <summary>
/// "%{IP:client} %{NUMBER:status}" biçimindeki desenler. %{AD} hazır deseni, %{AD:alan} onun bulduğu metni alana yazar; arada kalan metin düzenli ifadedir.
/// Hazır desenler geriye dönmeyen motorda çalışacak biçimde yazılmıştır.
/// </summary>
public static partial class Grok
{
    private const string Octet = "(?:25[0-5]|2[0-4][0-9]|1?[0-9]?[0-9])", Time = "[0-2][0-9]:[0-5][0-9](?::[0-6][0-9](?:[.,][0-9]+)?)?", Month = "(?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)";

    public static readonly (string Name, string Regex, string Example)[] Patterns =
    [
        ("WORD", @"\w+", "checkout"),
        ("NOTSPACE", @"\S+", "order-42/a"),
        ("SPACE", @"\s*", " "),
        ("DATA", ".*?", "as little as possible"),
        ("REST", ".*", "everything to the end"),
        ("INT", "[+-]?[0-9]+", "-12"),
        ("NUMBER", @"[+-]?[0-9]+(?:\.[0-9]+)?", "12.5"),
        ("LEVEL", "(?i:trace|debug|info(?:rmation)?|notice|warn(?:ing)?|err(?:or)?|severe|crit(?:ical)?|fatal|panic|emerg(?:ency)?)", "WARN"),
        ("TIMESTAMP", @"[0-9]{4}[-/][0-1][0-9][-/][0-3][0-9][T ]" + Time + @"(?: ?(?:Z|[+-][0-2][0-9]:?[0-5][0-9]))?", "2026-01-02T10:20:30.123Z"),
        ("TIME", Time, "10:20:30"),
        ("HTTPDATE", @"[0-3][0-9]/" + Month + @"/[0-9]{4}:[0-2][0-9]:[0-5][0-9]:[0-6][0-9] [+-][0-9]{4}", "02/Jan/2026:10:20:30 +0000"),
        ("SYSLOGTIME", Month + @" [ 0-3]?[0-9] [0-2][0-9]:[0-5][0-9]:[0-6][0-9]", "Jan  2 10:20:30"),
        ("IP", $@"(?:{Octet}(?:\.{Octet}){{3}}|[0-9A-Fa-f]{{0,4}}(?::[0-9A-Fa-f]{{0,4}}){{2,7}})", "10.0.0.7"),
        ("HOST", @"[A-Za-z0-9](?:[A-Za-z0-9_-]*[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9_-]*[A-Za-z0-9])?)*", "api.example.com"),
        ("METHOD", "(?:GET|HEAD|POST|PUT|PATCH|DELETE|OPTIONS|TRACE|CONNECT)", "GET"),
        ("PATH", @"/[^\s?#""]*", "/orders/42"),
        ("URL", @"[A-Za-z][A-Za-z0-9+.-]*://[^\s""<>]+", "https://example.com/a?b=1"),
        ("UUID", "[0-9A-Fa-f]{8}-(?:[0-9A-Fa-f]{4}-){3}[0-9A-Fa-f]{12}", "0b1c…"),
        ("HEX", "(?:0x)?[0-9A-Fa-f]+", "0x1f"),
        ("EMAIL", @"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+", "ada@example.com"),
        ("QUOTED", @"""(?:[^""\\]|\\.)*""", "\"some text\""),
        ("ACCESSLOG", @"%{NOTSPACE:client} \S+ %{NOTSPACE:user} \[%{HTTPDATE:time}\] ""%{WORD:method} %{NOTSPACE:path}(?: HTTP/%{NUMBER:http})?"" %{INT:status} (?:%{INT:bytes}|-)(?: ""%{DATA:referrer}"" ""%{DATA:agent}"")?", "nginx, Apache"),
    ];
    private static readonly Dictionary<string, string> Known = Patterns.ToDictionary(p => p.Name, p => p.Regex);

    [GeneratedRegex(@"%\{(?<n>\w+)(?::(?<f>[^}:]+))?(?::\w+)?\}")] private static partial Regex Part();

    /// <summary>Düzenli ifadeye çevirir. Alan adında nokta olabileceği için gruplar sıra numarası alır, adları ayrıca döner.</summary>
    public static (string Regex, Dictionary<string, string> Names) Expand(string pattern)
    {
        var names = new Dictionary<string, string>();
        var sb = new StringBuilder();
        Add(pattern, 0);
        return (sb.ToString(), names);

        void Add(string p, int depth)
        {
            var at = 0;
            foreach (Match m in Part().Matches(p))
            {
                sb.Append(p, at, m.Index - at);
                at = m.Index + m.Length;
                if (!Known.TryGetValue(m.Groups["n"].Value, out var inner) || depth > 2) throw new ArgumentException($"unknown pattern %{{{m.Groups["n"].Value}}}");
                if (names.Count >= Lines.MaxFound) throw new ArgumentException("processing_too_many_fields");
                if (m.Groups["f"].Success) { var g = "f_" + names.Count; names[g] = m.Groups["f"].Value.Trim(); sb.Append("(?<").Append(g).Append('>'); }
                else sb.Append("(?:");
                Add(inner, depth + 1);
                sb.Append(')');
            }

            sb.Append(p, at, p.Length - at);
        }
    }
}
