using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace LogServer.Ingest;

/// <summary>
/// Satır başına bir JSON nesnesi okur. Hem CLEF (@t, @mt, @l, @x) hem düz JSON (timestamp, level, message) kabul eder.
/// Seq'e yazan bir uygulama yalnızca adresi değiştirerek buraya yazabilir.
/// </summary>
public static class ClefParser
{
    public static List<LogEvent> Parse(ReadOnlySequence<byte> body)
    {
        var bytes = body.IsSingleSegment ? body.FirstSpan : body.ToArray();
        var list = new List<LogEvent>();
        var line = 0;
        while (!bytes.IsEmpty)
        {
            var nl = bytes.IndexOf((byte)'\n');
            var row = nl < 0 ? bytes : bytes[..nl];
            bytes = nl < 0 ? default : bytes[(nl + 1)..];
            line++;
            row = row.Trim(" \r\t"u8);
            if (row.IsEmpty) continue;
            try { list.Add(ParseLine(row)); }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { throw new BadPayloadException($"line {line}: {e.Message}"); }
        }

        return list;
    }

    internal static LogEvent ParseLine(ReadOnlySpan<byte> row)
    {
        var reader = new Utf8JsonReader(row);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new JsonException("expected a JSON object");
        var e = new LogEvent { Timestamp = DateTime.UtcNow };
        List<string>? renderings = null;
        var hasMessage = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var key = reader.GetString()!;
            reader.Read();
            switch (key)
            {
                case "@t" or "timestamp" or "time" or "ts" or "@timestamp": (e.Timestamp, e.Nanos) = ReadTime(ref reader); e.TimeKnown = true; break;
                case "@m" or "message" or "msg": e.Message = Text(ref reader); hasMessage = true; break;
                case "@mt" or "messageTemplate" or "template": e.Template = Text(ref reader); break;
                case "@l" or "level" or "severity" or "lvl": e.Level = LevelOf(ref reader); e.LevelKnown = true; break;
                case "@x" or "exception" or "stack" or "stacktrace": e.Exception = Text(ref reader); break;
                case "@tr" or "traceId": e.TraceId = Text(ref reader); break;
                case "@sp" or "spanId": e.SpanId = Text(ref reader); break;
                case "@i" or "@ps" or "@st" or "@sk" or "@ra": reader.Skip(); break;
                case "@r": renderings = ReadArray(ref reader); break;
                default: Flatten(e, key.StartsWith("@@", StringComparison.Ordinal) ? key[1..] : key, ref reader); break;
            }
        }

        // Kimlik yalnızca cümlenin içinde geçiyorsa yine de "unknown"dan iyidir. İstek adresi olan {Host} makine adı sayılmaz.
        if (e.Service == "unknown") foreach (var a in e.Attributes) if (a.Key is "ServiceName" or "Service" or "service" or "Application" or "service_name" or "app" or "AppName" or "app_name" or "ApplicationName") { e.Service = a.Value; break; }
        if (!hasMessage) e.Message = e.Template.Length > 0 ? Render(e.Template, e, renderings) : e.Exception.Length > 0 ? FirstLine(e.Exception) : "";
        return e;
    }

    private static string LevelOf(ref Utf8JsonReader r)
    {
        // pino ve bunyan sayısal seviye yazar
        if (r.TokenType == JsonTokenType.Number) { var n = r.GetDouble(); return n < 20 ? "trace" : n < 30 ? "debug" : n < 40 ? "info" : n < 50 ? "warn" : n < 60 ? "error" : "fatal"; }
        return LogEvent.NormalizeLevel(Text(ref r));
    }

    private static (DateTime Time, byte Nanos) ReadTime(ref Utf8JsonReader r)
    {
        if (r.TokenType == JsonTokenType.Number && r.TryGetInt64(out var ns) && ns > 100_000_000_000_000_000) return (DateTime.UnixEpoch.AddTicks(ns / 100), (byte)(ns % 100));
        if (r.TokenType == JsonTokenType.Number)
        {
            var n = r.GetDouble();
            var ticks = n > 1e17 ? n / 100 : n > 1e14 ? n * 10 : n > 1e11 ? n * 1e4 : n * 1e7; // ns, µs, ms, s
            return (DateTime.UnixEpoch.AddTicks((long)ticks), 0);
        }

        // Saniyenin 8. ve 9. basamağı DateTime'a sığmaz; ayrıştırıcı yuvarlamasın diye ayrılır
        var s = r.GetString()!;
        byte rest = 0;
        var dot = s.LastIndexOf('.');
        if (dot > 0)
        {
            var n = 0;
            while (dot + 1 + n < s.Length && char.IsAsciiDigit(s[dot + 1 + n])) n++;
            if (n > 7) { rest = (byte)((s[dot + 8] - '0') * 10 + (n > 8 ? s[dot + 9] - '0' : 0)); s = s.Remove(dot + 8, n - 7); }
        }
        return (DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).UtcDateTime, rest);
    }

    private static List<string> ReadArray(ref Utf8JsonReader r)
    {
        var l = new List<string>();
        if (r.TokenType != JsonTokenType.StartArray) { r.Skip(); return l; }
        while (r.Read() && r.TokenType != JsonTokenType.EndArray) l.Add(Text(ref r));
        return l;
    }

    internal static string Text(ref Utf8JsonReader r)
    {
        switch (r.TokenType)
        {
            case JsonTokenType.String: return r.GetString()!;
            case JsonTokenType.Null: return "";
            case JsonTokenType.True: return "true";
            case JsonTokenType.False: return "false";
            case JsonTokenType.Number: return Encoding.UTF8.GetString(r.ValueSpan);
            default: using (var d = JsonDocument.ParseValue(ref r)) return d.RootElement.GetRawText();
        }
    }

    /// <summary>İç içe nesneleri noktalı anahtarlara açar; dizileri JSON metni olarak saklar.</summary>
    private static void Flatten(LogEvent e, string key, ref Utf8JsonReader r)
    {
        if (r.TokenType != JsonTokenType.StartObject) 
        {
            var value = Text(ref r);
            // "[{ServiceName}] Started" cümlesindeki ad anlatılan şeydir, satırı yazan uygulama değil
            if (value.Length > 0 && LogEvent.Ambiguous(key) && Hole(e.Template, key)) e.Attributes.Add(new(key, value)); else e.Set(key, value);
            return;
        }

        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
        {
            var k = r.GetString()!;
            r.Read();
            if (k == "$type") { r.Skip(); continue; }
            Flatten(e, Fields.Prefix(key) + k, ref r);
        }
    }

    /// <summary>Mesaj şablonunu alanlarla doldurur. Biçimli alanlar için gönderenin hazır metnini (@r) kullanır.</summary>
    internal static string Render(string template, LogEvent e, List<string>? renderings)
    {
        var sb = new StringBuilder(template.Length + 32);
        var ri = 0;
        for (var i = 0; i < template.Length; i++)
        {
            var c = template[i];
            if (c == '{' && i + 1 < template.Length && template[i + 1] == '{') { sb.Append('{'); i++; continue; }
            if (c == '}' && i + 1 < template.Length && template[i + 1] == '}') { sb.Append('}'); i++; continue; }
            var end = c == '{' ? template.IndexOf('}', i) : -1;
            if (end < 0) { sb.Append(c); continue; }
            var hole = template.AsSpan(i + 1, end - i - 1).TrimStart("@$");
            var cut = hole.IndexOfAny(',', ':');
            var formatted = cut >= 0 && hole[cut..].Contains(':');
            var name = cut >= 0 ? hole[..cut] : hole;
            var value = formatted && renderings is not null && ri < renderings.Count ? renderings[ri++] : Find(e, name);
            sb.Append(value ?? template.AsSpan(i, end - i + 1));
            i = end;
        }

        return sb.ToString();
    }

    internal static bool Hole(string template, string name)
    {
        for (var i = template.IndexOf(name, StringComparison.Ordinal); i > 0; i = template.IndexOf(name, i + 1, StringComparison.Ordinal))
            if (template[i - 1] is '{' or '@' or '$' && i + name.Length < template.Length && template[i + name.Length] is '}' or ':' or ',') return true;
        return false;
    }

    private static string? Find(LogEvent e, ReadOnlySpan<char> name)
    {
        foreach (var a in e.Attributes) if (name.SequenceEqual(a.Key)) return a.Value;
        if (e.Blank is not null) foreach (var b in e.Blank) if (name.SequenceEqual(b)) return "";
        return name switch { "Service" or "Application" or "service" or "app" or "AppName" or "ApplicationName" => e.Service, "Version" or "version" => e.Version, "Host" or "host" or "MachineName" => e.Host, "Environment" or "env" or "Env" => e.Env, "TraceId" => e.TraceId, _ => null };
    }

    private static string FirstLine(string s) { var i = s.IndexOf('\n'); return i < 0 ? s : s[..i].TrimEnd('\r'); }
}
