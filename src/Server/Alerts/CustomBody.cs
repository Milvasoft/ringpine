using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using LogServer.Access;

namespace LogServer.Alerts;

/// <summary>Webhook'un kendi başlıkları ve gövde şablonu: hazır kanalı olmayan her hizmete istediği biçimde yazabilmek için.</summary>
public static partial class CustomBody
{
    private const int MostHeaders = 20;
    private static readonly HashSet<string> Taken = new(StringComparer.OrdinalIgnoreCase) { "Host", "Content-Length", "Transfer-Encoding", "Connection", "Upgrade", "TE", "Trailer", "Expect" };
    public static readonly string[] Fields = ["title", "text", "url", "ack", "status", "severity", "kind", "rule", "project", "service", "env", "host", "id", "time"];
    [GeneratedRegex(@"\{\{\s*([^{}]*?)\s*\}\}")] private static partial Regex Slots();
    [GeneratedRegex("^[A-Za-z0-9!#$%&'*+.^_`|~-]{1,100}$")] private static partial Regex HeaderName();
    private static readonly JsonSerializerOptions Raw = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static List<(string Name, string Value)> Lines(string v)
    {
        var all = new List<(string, string)>();
        foreach (var line in v.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var i = line.IndexOf(':');
            if (i < 1) throw new ArgumentException("notify_headers");
            all.Add((line[..i].Trim(), line[(i + 1)..].Trim()));
        }
        return all;
    }

    /// <summary>Uptime kontrolündeki gibi: değeri yazılmayan ad kayıtlı değerini korur.</summary>
    /// <param name="same">Adres aynı sunucuda mı: değilse gizli değerler oraya taşınmaz.</param>
    public static string Headers(string? given, string before, bool same)
    {
        if (given is null) return before.Length == 0 || same ? before : throw new ArgumentException("secret_again");
        if (given.Length > 8000) throw new ArgumentException("notify_headers");
        var kept = Lines(before);
        var all = Lines(given);
        if (all.Count > MostHeaders || all.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != all.Count) throw new ArgumentException("notify_headers");
        return string.Join('\n', all.Select(x =>
        {
            if (!HeaderName().IsMatch(x.Name) || Taken.Contains(x.Name) || x.Value.Any(char.IsControl) || x.Value.Length > 4000) throw new ArgumentException("notify_headers");
            if (x.Value.Length > 0) return x.Name + ": " + x.Value;
            var was = kept.FirstOrDefault(k => k.Name.Equals(x.Name, StringComparison.OrdinalIgnoreCase));
            return was.Name is null ? throw new ArgumentException("notify_headers") : !same ? throw new ArgumentException("secret_again") : x.Name + ": " + was.Value;
        }));
    }

    public static string Shown(string headers) => string.Join('\n', Lines(headers).Select(x => x.Name + ":"));

    private static string Type(string template, string headers)
    {
        var own = Lines(headers).FirstOrDefault(x => x.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).Value;
        // "{{başlık}}" ile başlayan metin JSON değildir
        return !string.IsNullOrEmpty(own) ? own : template.AsSpan().TrimStart() is ['[', ..] or ['{', not '{', ..] ? "application/json" : "text/plain";
    }

    /// <summary>Değerler gövdenin biçimine göre kaçırılır; logdaki bir tırnak JSON'u bozmaz.</summary>
    public static string Fill(string template, string type, IReadOnlyDictionary<string, string> values)
    {
        Func<string, string> clean = type.Contains("json", StringComparison.OrdinalIgnoreCase) ? v => JsonSerializer.Serialize(v, Raw)[1..^1]
            : type.Contains("x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) ? Uri.EscapeDataString
            : type.Contains("xml", StringComparison.OrdinalIgnoreCase) || type.Contains("html", StringComparison.OrdinalIgnoreCase) ? v => System.Net.WebUtility.HtmlEncode(v)
            : v => v;
        return Slots().Replace(template, m => clean(values.GetValueOrDefault(m.Groups[1].Value, "")));
    }

    public static string Template(string? given, string headers)
    {
        var v = given?.Replace("\r\n", "\n").Trim() ?? "";
        if (v.Length == 0) return "";
        if (v.Length > 10_000) throw new ArgumentException("text_invalid");
        if (Slots().Matches(v).Any(m => !Fields.Contains(m.Groups[1].Value))) throw new ArgumentException("notify_body_field");
        var type = Type(v, headers);
        if (!MediaTypeHeaderValue.TryParse(type, out _)) throw new ArgumentException("notify_headers");
        if (type.Contains("json", StringComparison.OrdinalIgnoreCase))
            try { using var _ = JsonDocument.Parse(Fill(v, type, Fields.ToDictionary(f => f, _ => "1"))); }
            catch (JsonException) { throw new ArgumentException("notify_body_json"); }
        return v;
    }

    public static Dictionary<string, string> Values(Outgoing o)
    {
        var (n, d) = (o.Source, o.Source.Data);
        return new()
        {
            ["title"] = o.Title, ["text"] = MoreChannels.Cut(string.Join('\n', o.Lines.Where(l => l.Length > 0)), 8000), ["url"] = o.Url, ["ack"] = o.Ack, ["status"] = n.Status, ["severity"] = MoreChannels.Severity(n), ["kind"] = d.Kind, ["rule"] = d.Rule,
            ["project"] = d.Project == "*" ? "" : Project.Shown(d.Project), ["service"] = d.Service, ["env"] = d.Env, ["host"] = d.Host, ["id"] = n.Id, ["time"] = n.Ts.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    public static StringContent Content(string template, string headers, Outgoing o)
    {
        var type = Type(template, headers);
        var body = new StringContent(Fill(template, type, Values(o)), Encoding.UTF8);
        body.Headers.ContentType = MediaTypeHeaderValue.Parse(type);
        body.Headers.ContentType.CharSet ??= "utf-8";
        return body;
    }

    public static void Add(HttpRequestMessage q, string headers)
    {
        foreach (var (name, value) in Lines(headers))
            if (!name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) && !q.Headers.TryAddWithoutValidation(name, value)) q.Content!.Headers.TryAddWithoutValidation(name, value);
    }
}
