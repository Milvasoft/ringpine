using System.Globalization;
using System.Text;
using System.Text.Json;
using LogServer.Ingest;

namespace LogServer.Sentry;

/// <summary>Uygulamanın bir açılışı. Aynı sid yeniden gelir; en kötü sonuç, eşitse son gelen (seq) geçerlidir.</summary>
public sealed record AppSession(string Service, string Env, string Version, string Sid, string User, DateTime Started, ulong Seq, long Total, long Errored, long Crashed, long Abnormal, double Seconds);

/// <summary>Sentry istemcilerinin gönderdiği zarf: satır satır JSON başlıklar ve gövdeler. Olaylar loga, işlemler ize, oturumlar çökme oranına dönüşür.</summary>
public static class Envelope
{
    public sealed class Result
    {
        public readonly List<LogEvent> Logs = [];
        public readonly List<Span> Spans = [];
        public readonly List<AppSession> Sessions = [];
        public string EventId = "";
        /// <summary>Gönderildiği an her denemede değişir; yinelenen zarf gövdesinden tanınır.</summary>
        public string Batch = "";
    }

    private const int MaxItems = 200;

    internal static Result Parse(ReadOnlyMemory<byte> body, Room? room = null)
    {
        var r = new Result();
        var at = 0;
        var head = Line(body, ref at);
        try
        {
            using var h = JsonDocument.Parse(head);
            if (h.RootElement.ValueKind != JsonValueKind.Object) throw new BadPayloadException("invalid envelope header");
            r.EventId = S(h.RootElement, "event_id");
            r.Batch = "sentry:" + System.IO.Hashing.XxHash128.HashToUInt128(body.Span[at..]).ToString("x32");
            var drift = Drift(At(h.RootElement, "sent_at"));
            for (var n = 0; at < body.Length && n < MaxItems; n++)
            {
                var line = Line(body, ref at);
                if (line.Span.Trim((byte)' ').IsEmpty) continue;
                using var ih = JsonDocument.Parse(line);
                var type = S(ih.RootElement, "type");
                ReadOnlyMemory<byte> data;
                if (At(ih.RootElement, "length") is { ValueKind: JsonValueKind.Number } l && l.TryGetInt32(out var length))
                {
                    if (length < 0 || length > body.Length - at) throw new BadPayloadException("an envelope item is shorter than its length");
                    data = body.Slice(at, length);
                    at += length;
                    if (at < body.Length && body.Span[at] == '\n') at++;
                }
                else data = Line(body, ref at);

                // Ekran kaydı, ekran görüntüsü, profil gibi türler saklanmaz
                if (type is not ("event" or "transaction" or "session" or "sessions" or "log" or "span" or "feedback" or "user_report") || data.IsEmpty) continue;
                using var d = JsonDocument.Parse(data);
                One(r, type, d.RootElement, drift, room);
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { throw new BadPayloadException("invalid envelope: " + e.Message); }
        return r;
    }

    /// <summary>Eski istemcilerin /store adresi: gövde tek bir olaydır.</summary>
    internal static Result Store(ReadOnlyMemory<byte> body, Room? room = null)
    {
        try
        {
            using var d = JsonDocument.Parse(body);
            var r = new Result { EventId = S(d.RootElement, "event_id") };
            r.Batch = r.EventId.Length > 0 ? "sentry:" + r.EventId : "";
            One(r, S(d.RootElement, "type") == "transaction" ? "transaction" : "event", d.RootElement, default, room);
            return r;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { throw new BadPayloadException("invalid event: " + e.Message); }
    }

    private static ReadOnlyMemory<byte> Line(ReadOnlyMemory<byte> b, ref int at)
    {
        var rest = b[at..];
        var i = rest.Span.IndexOf((byte)'\n');
        at += i < 0 ? rest.Length : i + 1;
        return i < 0 ? rest : rest[..i];
    }

    private static void One(Result r, string type, JsonElement x, TimeSpan drift, Room? room)
    {
        switch (type)
        {
            case "event": case "feedback": var e = Events.Read(x, drift, type == "feedback"); room?.Event(e); r.Logs.Add(e); break;
            case "transaction": Traces.Transaction(x, drift, r.Spans, room); break;
            case "span": foreach (var s in Items(x, "items")) { var y = Traces.Streamed(s, drift); if (y is not null) { room?.Event(y.E); r.Spans.Add(y); } } break;
            case "log": foreach (var l in Items(x, "items")) { var y = Log(l, drift); room?.Event(y); r.Logs.Add(y); } break;
            case "user_report":
                var f = new LogEvent { Level = "info", LevelKnown = true, Timestamp = DateTime.UtcNow, Message = Cut(S(x, "comments"), 4000), Template = "User feedback" };
                Add(f, "feedback", "true"); Add(f, "associated_event_id", S(x, "event_id")); Add(f, "user.email", S(x, "email")); Add(f, "user.name", S(x, "name"));
                if (f.Message.Length > 0) r.Logs.Add(f);
                break;
            case "session": if (Session(x, drift) is { } one) r.Sessions.Add(one); break;
            case "sessions": Counted(r, x, drift); break;
        }
    }

    private static LogEvent Log(JsonElement x, TimeSpan drift)
    {
        var e = new LogEvent { Timestamp = Time(At(x, "timestamp"), drift), TimeKnown = true, Level = LogEvent.NormalizeLevel(S(x, "level")), LevelKnown = true, Message = S(x, "body"), TraceId = S(x, "trace_id"), SpanId = S(x, "span_id") };
        var values = new List<(int N, string V)>();
        foreach (var (k, v) in Attributes(x))
            switch (k)
            {
                case "sentry.release": Release(e, v); break;
                case "sentry.environment": e.Env = v; break;
                case "server.address": e.Host = v; break;
                case "sentry.message.template": e.Template = v; break;
                case "sentry.trace.parent_span_id": if (e.SpanId.Length == 0) e.SpanId = v; break;
                case "sentry.origin" or "sentry.timestamp.sequence" or "sentry.sdk.name" or "sentry.sdk.version": break;
                default:
                    if (k.StartsWith("sentry.message.parameter.", StringComparison.Ordinal)) { if (int.TryParse(k[25..], out var n)) values.Add((n, v)); else Add(e, k[25..], v); }
                    else Add(e, k, v);
                    break;
            }

        // "Order %s paid" → "Order {0} paid": kalıp, değerin yerini bilir
        if (e.Template.Contains("%s", StringComparison.Ordinal))
        {
            var sb = new StringBuilder(); var rest = e.Template; var i = 0;
            while (rest.IndexOf("%s", StringComparison.Ordinal) is >= 0 and var at) { sb.Append(rest, 0, at).Append('{').Append(i++).Append('}'); rest = rest[(at + 2)..]; }
            e.Template = sb.Append(rest).ToString();
        }
        foreach (var (n, v) in values) Add(e, n.ToString(CultureInfo.InvariantCulture), v);
        return e;
    }

    // ---- Oturumlar

    private static AppSession? Session(JsonElement x, TimeSpan drift)
    {
        var sid = S(x, "sid");
        var a = At(x, "attrs");
        if (sid.Length == 0 || S(a, "release").Length == 0) return null;
        var e = new LogEvent();
        Release(e, S(a, "release"));
        var status = S(x, "status");
        var crashed = status == "crashed" ? 1 : 0;
        var abnormal = status == "abnormal" ? 1 : 0;
        var stamp = Time(At(x, "timestamp"), drift);
        // Sıra numarası olmayan istemcide sonlanan oturumun kaydı, açılış kaydını geçer
        var seq = At(x, "seq") is { ValueKind: JsonValueKind.Number } q && q.TryGetUInt64(out var n) ? n : (ulong)Math.Max(0, new DateTimeOffset(stamp).ToUnixTimeMilliseconds());
        // Çöken uygulama yeniden açılınca aynı oturumu bir de "kapandı" diye bildirir; çöküş kaydı ona yenilmemeli
        seq = Math.Min(seq, (1UL << 60) - 1) | (ulong)(crashed * 2 + abnormal) << 60;
        return new(e.Service, Cut(S(a, "environment"), 200), e.Version, Cut(sid, 100), S(x, "did"), Time(At(x, "started"), drift), seq, 1, crashed + abnormal == 0 && Number(x, "errors") > 0 ? 1 : 0, crashed, abnormal, Math.Clamp(Number(x, "duration"), 0, 1e8));
    }

    /// <summary>Sunucu istemcileri oturumları tek tek değil, dakikalık toplam olarak gönderir.</summary>
    private static void Counted(Result r, JsonElement x, TimeSpan drift)
    {
        var a = At(x, "attrs");
        if (S(a, "release").Length == 0) return;
        var e = new LogEvent();
        Release(e, S(a, "release"));
        var i = 0;
        foreach (var g in Items(x, "aggregates").Take(1000))
        {
            long N(string k) => (long)Math.Clamp(Number(g, k), 0, 1e9);
            var (errored, crashed, abnormal) = (N("errored"), N("crashed"), N("abnormal"));
            var total = N("exited") + errored + crashed + abnormal;
            if (total > 0) r.Sessions.Add(new(e.Service, Cut(S(a, "environment"), 200), e.Version, $"{r.Batch}:{i++}", S(g, "did"), Time(At(g, "started"), drift), 0, total, errored, crashed, abnormal, 0));
        }
    }

    // ---- Ortak

    /// <summary>"com.example.shop@1.4.2+45": önü uygulamanın, ardı sürümün adıdır. Servis adını asıl anahtar belirler; anahtar bir servise bağlı değilse bu kullanılır.</summary>
    internal static void Release(LogEvent e, string release)
    {
        if (release.Length == 0) return;
        var i = release.LastIndexOf('@');
        e.Version = i >= 0 ? release[(i + 1)..] : release;
        if (i > 0 && e.Service == "unknown") e.Service = release[..i];
    }

    /// <summary>İstemcinin saati bozuksa gönderdiği an bizimkinden bir dakikadan çok farklıdır; olayların saati o kadar kaydırılır.</summary>
    private static TimeSpan Drift(JsonElement sent)
    {
        if (sent.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)) return default;
        var d = DateTime.UtcNow - Time(sent, default);
        return d.Duration() > TimeSpan.FromMinutes(1) ? d : default;
    }

    internal static DateTime Time(JsonElement x, TimeSpan drift)
    {
        DateTime? t = x.ValueKind switch
        {
            JsonValueKind.Number when x.TryGetDouble(out var s) && s is > 0 and < 32_000_000_000 => DateTime.UnixEpoch.AddTicks((long)(s * TimeSpan.TicksPerSecond)),
            JsonValueKind.String when DateTime.TryParse(x.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var v) => v,
            _ => null,
        };
        if (t is not { } y) return DateTime.UtcNow;
        try { return y + drift; } catch (ArgumentOutOfRangeException) { return DateTime.UtcNow; }
    }

    internal static JsonElement At(JsonElement x, params string[] path)
    {
        foreach (var p in path) if (x.ValueKind != JsonValueKind.Object || !x.TryGetProperty(p, out x)) return default;
        return x;
    }

    internal static string S(JsonElement x, params string[] path) => Text(At(x, path));
    internal static double Number(JsonElement x, string name) => At(x, name) is { ValueKind: JsonValueKind.Number } n && n.TryGetDouble(out var d) && double.IsFinite(d) ? d : 0;

    internal static string Text(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString()!,
        JsonValueKind.Undefined or JsonValueKind.Null => "",
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => v.GetRawText(),
    };

    /// <summary>Dizi ya da {"values": [...]}: istemciler ikisini de gönderir.</summary>
    internal static IEnumerable<JsonElement> Items(JsonElement x, string name)
    {
        var v = At(x, name);
        if (v.ValueKind == JsonValueKind.Object) v = At(v, "values");
        return v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Where(y => y.ValueKind == JsonValueKind.Object) : [];
    }

    internal static IEnumerable<(string Key, string Value)> Attributes(JsonElement x)
    {
        var a = At(x, "attributes");
        if (a.ValueKind != JsonValueKind.Object) yield break;
        foreach (var p in a.EnumerateObject()) if (Text(p.Value.ValueKind == JsonValueKind.Object ? At(p.Value, "value") : p.Value) is { Length: > 0 } v) yield return (p.Name, v);
    }

    /// <summary>Alan doğrudan eklenir: kullanıcının "version" ya da "host" adlı etiketi uygulamanın kimliğini değiştirmesin.</summary>
    internal static void Add(LogEvent e, string key, string value) { if (value.Length > 0 && key.Length > 0) e.Attributes.Add(new(key, value)); }
    internal static string Cut(string s, int n) => s.Length <= n ? s : s[..(char.IsHighSurrogate(s[n - 1]) ? n - 1 : n)];
}
