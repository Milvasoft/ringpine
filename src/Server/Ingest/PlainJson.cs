using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace LogServer.Ingest;

/// <summary>
/// Adları önceden bilinmeyen alanlardan log çıkarır. JSON, HEC, Fluent ve Firehose aynı kuralları kullanır: alan adının yaygın yazılışları tanınır,
/// kalanlar öznitelik olur. Okunamayan zaman veya seviye kaydı düşürmez, öznitelik olarak kalır.
/// </summary>
internal struct Fields(LogEvent e)
{
    private enum Is { Other, Time, Message, Weak, Template, Level, Priority, Exception, MaybeException, ExceptionMessage, ExceptionType, Trace, Span, Service, Host, Drop }

    private static readonly FrozenDictionary<string, Is> Names = new (Is Kind, string[] Names)[]
    {
        (Is.Time, ["@t", "@timestamp", "timestamp", "time", "ts", "date", "datetime", "eventTime", "event_time", "asctime", "time_iso8601", "timestampUtc", "time_local"]),
        (Is.Message, ["@m", "message", "msg", "short_message"]),
        // Gerçek bir mesaj alanı yoksa mesaj sayılır; varsa öznitelik kalır
        (Is.Weak, ["log", "line", "text", "body", "event"]),
        (Is.Template, ["@mt", "messageTemplate", "message_template"]),
        (Is.Level, ["@l", "level", "severity", "lvl", "loglevel", "log_level", "levelname", "level_name", "severityText", "severity_text"]),
        (Is.Priority, ["priority"]),
        (Is.Exception, ["@x", "exception", "stack", "stacktrace", "stack_trace", "exc_info", "traceback", "backtrace", "err.stack", "error.stack", "exception.stack", "err.stacktrace", "error.stacktrace", "exception.stack_trace"]),
        (Is.MaybeException, ["error", "err"]),
        (Is.ExceptionMessage, ["err.message", "err.msg"]),
        (Is.ExceptionType, ["err.type", "err.name", "error.name", "error.kind", "exception.name", "exception.class", "exc_type"]),
        (Is.Trace, ["@tr", "traceid", "trace_id", "trace.id", "otelTraceID", "dd.trace_id"]),
        (Is.Span, ["@sp", "spanid", "span_id", "span.id", "otelSpanID", "dd.span_id"]),
        (Is.Service, ["service", "servicename", "service_name", "service.name", "app", "appname", "app_name", "application", "applicationName", "application_name", "programname", "syslog_identifier"]),
        (Is.Host, ["host", "hostname", "host_name", "host.name", "machinename", "_hostname", "computername"]),
        (Is.Drop, ["@i", "@r"]),
    }.SelectMany(x => x.Names.Select(n => new KeyValuePair<string, Is>(n, x.Kind))).ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public readonly LogEvent E = e;
    private bool _message;
    private string? _weakKey, _weak;

    /// <summary>İç içe alanın adına eklenen baş. Adlar zaten 200 karakterde kesilir; uzun bir baş her alt alan için yeniden kopyalanmasın.</summary>
    internal static string Prefix(string key) => (key.Length > 200 ? key[..200] : key) + ".";

    public void Put(string key, string value)
    {
        if (value.Length == 0 || key.Length == 0) return;
        switch (Names.GetValueOrDefault(key))
        {
            case Is.Time when !E.TimeKnown && Time(value) is { } t: E.Timestamp = t; E.TimeKnown = true; return;
            case Is.Message when !_message: E.Message = value; _message = true; return;
            case Is.Weak when _weak is null: _weakKey = key; _weak = value; return;
            case Is.Template when E.Template.Length == 0: E.Template = value; return;
            case Is.Level when !E.LevelKnown: E.Level = Level(value); E.LevelKnown = true; return;
            case Is.Priority when !E.LevelKnown && value.Length == 1 && value[0] is >= '0' and <= '7': E.Level = Syslog.Level(value[0] - '0'); E.LevelKnown = true; return;
            case Is.Exception: E.Set("exception.stacktrace", value); return;
            case Is.MaybeException when value.Contains('\n'): E.Set("exception.stacktrace", value); return;
            case Is.ExceptionMessage: E.Set("exception.message", value); return;
            case Is.ExceptionType when E.ExceptionType.Length == 0: E.ExceptionType = value; return;
            case Is.Trace when E.TraceId.Length == 0: E.TraceId = value; return;
            case Is.Span when E.SpanId.Length == 0: E.SpanId = value; return;
            case Is.Service when E.Service == "unknown": E.Service = value; return;
            case Is.Host when E.Host.Length == 0: E.Host = value; return;
            case Is.Drop: return;
            // Aynı işi gören ikinci alan ilkini ezmez
            case Is.Service or Is.Host or Is.Trace or Is.Span: E.Attributes.Add(new(key, value)); return;
        }

        if (E.Attributes.Count >= 10_000) return; // yüzlercesi bile saklanmaz; tek kayıt belleği doldurmasın
        E.Set(key.StartsWith("@@", StringComparison.Ordinal) ? key[1..] : key, value);
    }

    /// <summary>Kaydı tamamlar: mesajı seçer, içteki JSON'u açar, seviyeyi ve servisi bulur.</summary>
    public readonly LogEvent Done()
    {
        if (_weak is not null) { if (_message || E.Template.Length > 0) E.Attributes.Add(new(_weakKey!, _weak)); else E.Message = _weak; }
        if (E.Message.Length == 0 && E.Template.Length > 0) E.Message = ClefParser.Render(E.Template, E, null);
        if (E.Message.Length > 0 && E.Message[^1] is '\n' or '\r') E.Message = E.Message.TrimEnd('\r', '\n');
        SplitTrace(E);
        var e = Foreign.Finish(E);
        if (e.Message.Length == 0) e.Message = Summary(e);
        return e;
    }

    /// <summary>Tek metin olarak gelen "mesaj + yığın izi" ikiye ayrılır; böylece hata kendi kalıbına ve satırına bağlanır.</summary>
    internal static void SplitTrace(LogEvent e)
    {
        var nl = e.Message.IndexOf('\n');
        if (nl <= 0 || e.Exception.Length > 0 || e.Message[0] == '{') return;
        foreach (var line in e.Message.AsSpan(nl + 1).EnumerateLines())
        {
            var l = line.TrimStart();
            if ((l.Length == line.Length || !(l.StartsWith("at ") || l.StartsWith("File \""))) && !l.StartsWith("Caused by: ") && !l.StartsWith("Traceback (")) continue;
            e.Exception = e.Message;
            e.Message = e.Message[..nl].TrimEnd('\r');
            return;
        }
    }

    // Mesajsız kayıt listede boş görünmesin. Gizli alanlar burada atlanır: ad=değer metninde maskeleme onları tanımayabilir
    private static string Summary(LogEvent e)
    {
        var sb = new StringBuilder();
        foreach (var a in e.Attributes)
        {
            if (Masker.IsSecretKey(a.Key)) continue;
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(a.Key).Append('=').Append(a.Value.Length > 80 ? a.Value.AsSpan(0, 80) : a.Value);
            if (sb.Length > 300) break;
        }

        return sb.ToString();
    }

    internal static string Level(string v)
    {
        if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return LogEvent.NormalizeLevel(v);
        // 0-7 syslog, 10-60 pino ve bunyan, 100-600 monolog
        return n < 8 ? Syslog.Level((int)Math.Max(n, 0)) : n >= 100 ? n < 200 ? "debug" : n < 300 ? "info" : n < 400 ? "warn" : n < 500 ? "error" : "fatal"
            : n < 20 ? "trace" : n < 30 ? "debug" : n < 40 ? "info" : n < 50 ? "warn" : n < 60 ? "error" : "fatal";
    }

    internal static DateTime? Time(string v)
    {
        if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return Time(n);
        const DateTimeStyles utc = DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces;
        if (DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, utc, out var t)
            || v.Contains(',') && DateTimeOffset.TryParse(v.Replace(',', '.'), CultureInfo.InvariantCulture, utc, out t) // Python: 10:00:00,123
            || DateTimeOffset.TryParseExact(v, "dd/MMM/yyyy:HH:mm:ss zzz", CultureInfo.InvariantCulture, utc, out t)) return t.UtcDateTime;
        return null;
    }

    /// <summary>Birim büyüklükten anlaşılır: saniye, milisaniye, mikrosaniye, nanosaniye.</summary>
    internal static DateTime? Time(double n)
    {
        var s = n > 1e17 ? n / 1e9 : n > 1e14 ? n / 1e6 : n > 1e11 ? n / 1e3 : n;
        return s is > 0 and < 250_000_000_000 ? DateTime.UnixEpoch.AddTicks((long)(s * 1e7)) : null;
    }
}

/// <summary>Düz JSON: tek nesne, dizi ya da art arda (satır satır veya bitişik) nesneler. Alanlar serbesttir.</summary>
public static class PlainJson
{
    internal static readonly JsonReaderOptions Many = new() { AllowMultipleValues = true, CommentHandling = JsonCommentHandling.Skip };

    internal static List<LogEvent> Parse(ReadOnlySpan<byte> body, Room? room = null)
    {
        var list = new List<LogEvent>();
        if (body.StartsWith("\uFEFF"u8)) body = body[3..];
        var r = new Utf8JsonReader(body, Many);
        try
        {
            while (r.Read())
                if (r.TokenType == JsonTokenType.StartObject) list.Add(One(ref r, room));
                else if (r.TokenType == JsonTokenType.StartArray) { while (r.Read() && r.TokenType != JsonTokenType.EndArray) if (r.TokenType == JsonTokenType.StartObject) list.Add(One(ref r, room)); else throw new BadPayloadException($"entry {list.Count}: expected a JSON object"); }
                else throw new BadPayloadException($"entry {list.Count}: expected a JSON object");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { throw new BadPayloadException($"entry {list.Count}: {e.Message}"); }

        return list;
    }

    private static LogEvent One(ref Utf8JsonReader r, Room? room)
    {
        var f = new Fields(new() { Timestamp = DateTime.UtcNow });
        Read(ref r, ref f);
        room?.Event(f.E);
        return f.Done();
    }

    /// <summary>Nesnenin alanlarını okur; iç içe nesneler noktalı ada açılır, diziler JSON metni kalır.</summary>
    internal static void Read(ref Utf8JsonReader r, ref Fields f, string prefix = "")
    {
        while (r.Read() && r.TokenType == JsonTokenType.PropertyName)
        {
            var key = prefix + r.GetString();
            r.Read();
            if (r.TokenType == JsonTokenType.StartObject) Read(ref r, ref f, Fields.Prefix(key));
            else f.Put(key, ClefParser.Text(ref r));
        }
    }
}
