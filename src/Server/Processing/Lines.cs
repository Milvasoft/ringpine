using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using LogServer.Ingest;
using LogServer.Query;

namespace LogServer.Processing;

/// <summary>Bir satırın alanlarını arama dilindeki adlarıyla okuyup değiştirir ve metinden alan çıkarır.</summary>
public static class Lines
{
    public const int MaxFound = 64;

    public static bool Same(string a, string b) => (QueryLang.Column(a) ?? a) == (QueryLang.Column(b) ?? b);

    /// <summary>Alanın değeri; yoksa null.</summary>
    public static string? Get(LogEvent e, string name)
    {
        var v = QueryLang.Column(name) switch
        {
            null => QueryLang.Attribute(e, name) ?? "",
            "level" => e.Level, "service" => e.Service, "project" => Access.Project.Shown(e.Project), "env" => e.Env, "host" => e.Host, "version" => e.Version, "commit" => e.Commit,
            "message" => e.Message, "template" => e.Template, "trace_id" => e.TraceId, "span_id" => e.SpanId, "exception" => e.Exception, "exception_type" => e.ExceptionType,
            "source_file" => e.SourceFile, "source_function" => e.SourceFunction, "source_line" => e.SourceLine == 0 ? "" : e.SourceLine.ToString(CultureInfo.InvariantCulture),
            "duration_ms" => double.IsNaN(e.DurationMs) ? "" : e.DurationMs.ToString(CultureInfo.InvariantCulture),
            _ => "",
        };
        return v.Length == 0 ? null : v;
    }

    /// <summary>Alanı yazar. Bilinen ad ilgili sütuna, kalanı özniteliklere gider. Uymayan değer (tanınmayan seviye, sayı olmayan süre) yok sayılır.</summary>
    public static bool Set(LogEvent e, string name, string v, int maxAttributes)
    {
        if (v.Length == 0) return false;
        static string Short(string s) => s.Length > 200 ? s[..200] : s;
        switch (QueryLang.Column(name))
        {
            case "level": if (Level(v) is not { } l) return false; e.Level = l; e.LevelKnown = true; return true;
            case "service": e.Service = Short(v); return true;
            case "env": e.Env = Short(v); return true;
            case "host": e.Host = Short(v); return true;
            case "version": e.Version = Short(v); return true;
            case "commit": e.Commit = Short(v); return true;
            // Şablon eski metni anlatır; kalıp yeni metinden çıkarılsın
            case "message": e.Message = v; e.Template = ""; return true;
            case "trace_id": e.TraceId = Short(v); return true;
            case "span_id": e.SpanId = Short(v); return true;
            case "exception": e.Exception = v; return true;
            case "exception_type": e.ExceptionType = Short(v); return true;
            case "duration_ms": if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) || !double.IsFinite(ms)) return false; e.DurationMs = ms; return true;
            case not null: return false;
        }

        if (name.Length > 200) name = name[..200];
        if (v.Length > 8192) v = v[..8192] + "…";
        for (var i = 0; i < e.Attributes.Count; i++) if (e.Attributes[i].Key == name) { e.Attributes[i] = new(name, v); return true; }
        if (e.Attributes.Count >= maxAttributes) return false;
        e.Attributes.Add(new(name, v));
        return true;
    }

    public static void Remove(LogEvent e, string name)
    {
        switch (QueryLang.Column(name))
        {
            case null: for (var i = e.Attributes.Count - 1; i >= 0; i--) if (e.Attributes[i].Key == name) e.Attributes.RemoveAt(i); return;
            case "env": e.Env = ""; return;
            case "host": e.Host = ""; return;
            case "version": e.Version = ""; return;
            case "commit": e.Commit = ""; return;
            case "trace_id": e.TraceId = ""; return;
            case "span_id": e.SpanId = ""; return;
            case "exception": e.Exception = e.ExceptionType = e.SourceFile = e.SourceFunction = ""; e.SourceLine = 0; return;
            case "exception_type": e.ExceptionType = ""; return;
            case "duration_ms": e.DurationMs = double.NaN; return;
        }
    }

    /// <summary>Alandan gelen seviye. Tanınmayan sözcük tahmin edilmez; sayılar pino ve bunyan'ın kullandıklarıdır.</summary>
    public static string? Level(string v) => v.Trim().ToLowerInvariant() switch
    {
        "trace" or "trc" or "verbose" or "vrb" or "finest" or "finer" or "t" or "10" => "trace",
        "debug" or "dbg" or "fine" or "d" or "20" => "debug",
        "info" or "inf" or "information" or "informational" or "notice" or "log" or "i" or "30" => "info",
        "warn" or "wrn" or "warning" or "w" or "40" => "warn",
        "error" or "err" or "severe" or "e" or "50" => "error",
        "fatal" or "ftl" or "critical" or "crit" or "alert" or "emerg" or "emergency" or "panic" or "f" or "c" or "60" => "fatal",
        _ => null,
    };

    // ---- metinden alan çıkarma

    private static bool KeyChar(char c) => char.IsLetterOrDigit(c) || c is '_' or '.' or '-' or '@' or '/';

    /// <summary>anahtar=değer çiftleri. Anahtar satır başında, boşluktan ya da virgülden sonra başlamalıdır; adresteki "?a=1" sayılmaz.</summary>
    public static List<(string Name, string Value)> LogFmt(string s)
    {
        var found = new List<(string, string)>();
        for (var from = 0; found.Count < MaxFound;)
        {
            var eq = s.IndexOf('=', from);
            if (eq < 0) break;
            from = eq + 1;
            var k = eq;
            while (k > 0 && KeyChar(s[k - 1])) k--;
            if (k == eq || !(char.IsLetter(s[k]) || s[k] is '_' or '@') || (k > 0 && !(char.IsWhiteSpace(s[k - 1]) || s[k - 1] is ',' or ';' or '[' or '{' or '(')) || eq + 1 >= s.Length) continue;
            var name = s[k..eq];
            var c = s[eq + 1];
            if (c is '"' or '\'')
            {
                var sb = new StringBuilder();
                var i = eq + 2;
                for (; i < s.Length && s[i] != c; i++)
                {
                    if (s[i] == '\\' && i + 1 < s.Length && (s[i + 1] == c || s[i + 1] == '\\')) i++;
                    sb.Append(s[i]);
                }

                if (i >= s.Length) continue; // kapanmayan tırnak
                found.Add((name, sb.ToString()));
                from = i + 1;
                continue;
            }

            var end = eq + 1;
            while (end < s.Length && !char.IsWhiteSpace(s[end])) end++;
            from = end;
            var value = s.AsSpan(eq + 1, end - eq - 1).TrimEnd(",;)]}");
            if (value.Length > 0 && value[0] != '=') found.Add((name, value.ToString()));
        }

        return found;
    }

    /// <summary>Metnin içindeki ilk JSON nesnesi. İç içe alanlar nokta ile birleşir, diziler metin olarak kalır.</summary>
    public static List<(string Name, string Value)> JsonFields(string s)
    {
        var found = new List<(string, string)>();
        var tries = 0;
        for (var i = s.IndexOf('{'); i >= 0 && tries < 3; i = s.IndexOf('{', i + 1))
        {
            // Nesneye benzemeyen süslü parantez ayrıştırıcıya hiç gitmez: hatası pahalıdır
            var n = i + 1;
            while (n < s.Length && char.IsWhiteSpace(s[n])) n++;
            if (n >= s.Length || s[n] != '"') continue;
            tries++;
            var bytes = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(s.Length - i));
            try
            {
                var len = Encoding.UTF8.GetBytes(s.AsSpan(i), bytes);
                var r = new Utf8JsonReader(bytes.AsSpan(0, len), new JsonReaderOptions { MaxDepth = 32 });
                using var doc = JsonDocument.ParseValue(ref r);
                Flatten(doc.RootElement, "", 0, found);
                return found;
            }
            catch (JsonException) { found.Clear(); }
            finally { ArrayPool<byte>.Shared.Return(bytes); }
        }

        return found;
    }

    private static void Flatten(JsonElement e, string prefix, int depth, List<(string, string)> to)
    {
        foreach (var p in e.EnumerateObject())
        {
            if (to.Count >= MaxFound) return;
            var name = prefix + p.Name;
            if (p.Value.ValueKind == JsonValueKind.Object && depth < 4) Flatten(p.Value, name + ".", depth + 1, to);
            else if (p.Value.ValueKind is not JsonValueKind.Null && name.Length > 0) to.Add((name, p.Value.ToString()));
        }
    }
}
