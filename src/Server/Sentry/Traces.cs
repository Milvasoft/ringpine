using System.Text.Json;
using LogServer.Ingest;
using static LogServer.Sentry.Envelope;

namespace LogServer.Sentry;

/// <summary>Sentry işlemleri ve adımları iz kaydına dönüşür.</summary>
internal static class Traces
{
    private static string Kind(string op) => op.StartsWith("http.server", StringComparison.Ordinal) ? "server" : op.StartsWith("http.client", StringComparison.Ordinal) || op.StartsWith("db", StringComparison.Ordinal) || op.StartsWith("resource", StringComparison.Ordinal) ? "client"
        : op.StartsWith("queue.publish", StringComparison.Ordinal) ? "producer" : op.StartsWith("queue.process", StringComparison.Ordinal) ? "consumer" : "internal";
    private static string Status(string s) => s is "ok" or "cancelled" ? "ok" : s is "" or "unknown" ? "" : "error";

    private static Span? Make(JsonElement x, string trace, string name, string op, string status, TimeSpan drift, string end)
    {
        var id = S(x, "span_id");
        if (trace.Length == 0 || id.Length == 0) return null;
        var start = Time(At(x, "start_timestamp"), drift);
        var s = new Span { ParentId = S(x, "parent_span_id"), Kind = Kind(op), Status = Status(status), DurationMs = Math.Max(0, (Time(At(x, end), drift) - start).TotalMilliseconds) };
        s.E.Timestamp = start; s.E.TraceId = trace; s.E.SpanId = id;
        s.E.Message = name.Length > 0 ? name : op.Length > 0 ? op : "(no name)";
        Add(s.E, "op", op is "default" ? "" : op);
        if (s.Status == "error") { s.E.Exception = status; Add(s.E, "status", status); }
        return s;
    }

    public static void Transaction(JsonElement x, TimeSpan drift, List<Span> to, Room? room)
    {
        var t = At(x, "contexts", "trace");
        var trace = S(t, "trace_id");
        // Kök adımın kimliği trace alanında, saatleri olayın kendisindedir
        var shell = new Dictionary<string, JsonElement>();
        foreach (var k in new[] { "span_id", "parent_span_id" }) if (At(t, k) is { ValueKind: JsonValueKind.String } v) shell[k] = v;
        foreach (var k in new[] { "start_timestamp", "timestamp" }) if (At(x, k) is { ValueKind: not JsonValueKind.Undefined } v) shell[k] = v;
        var root = Make(JsonSerializer.SerializeToElement(shell), trace, S(x, "transaction"), S(t, "op"), S(t, "status"), drift, "timestamp");
        if (root is null) return;
        var id = new LogEvent { Env = S(x, "environment"), Host = S(x, "server_name") };
        Release(id, S(x, "release"));
        Fields(root.E, At(t, "data"));
        Fields(root.E, At(x, "tags"));
        Add(root.E, "user.id", S(x, "user", "id"));
        foreach (var k in new[] { "model", "manufacturer" }) Add(root.E, "device." + k, S(x, "contexts", "device", k));
        Add(root.E, "os.name", S(x, "contexts", "os", "name")); Add(root.E, "os.version", S(x, "contexts", "os", "version"));
        // Açılış süresi, donan kare sayısı gibi ölçüler
        if (At(x, "measurements") is { ValueKind: JsonValueKind.Object } m) foreach (var p in m.EnumerateObject()) Add(root.E, "measure." + p.Name, S(p.Value, "value"));
        var all = new List<Span> { root };
        foreach (var y in Items(x, "spans").Take(2000))
            if (Make(y, S(y, "trace_id") is { Length: > 0 } own ? own : trace, S(y, "description"), S(y, "op"), S(y, "status"), drift, "timestamp") is { } s) { Fields(s.E, At(y, "data")); all.Add(s); }
        foreach (var s in all) { (s.E.Service, s.E.Version, s.E.Env, s.E.Host) = (id.Service, id.Version, id.Env, id.Host); room?.Event(s.E); to.Add(s); }
    }

    /// <summary>Yeni istemciler adımları işlem beklemeden tek tek gönderir.</summary>
    public static Span? Streamed(JsonElement x, TimeSpan drift)
    {
        var a = Attributes(x).ToList();
        string Of(string k) => a.Find(p => p.Key == k).Value ?? "";
        if (Make(x, S(x, "trace_id"), S(x, "name"), Of("sentry.op"), S(x, "status"), drift, "end_timestamp") is not { } s) return null;
        Release(s.E, Of("sentry.release"));
        s.E.Env = Of("sentry.environment");
        foreach (var (k, v) in a) if (!k.StartsWith("sentry.", StringComparison.Ordinal) && !k.StartsWith("culture.", StringComparison.Ordinal) && k is not ("device.boot_time" or "device.archs" or "device.cpu_description" or "device.processor_frequency" or "app.start_time")) Add(s.E, k, v);
        return s;
    }

    private static void Fields(LogEvent e, JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object) return;
        foreach (var p in data.EnumerateObject()) if (!p.Name.StartsWith("sentry.", StringComparison.Ordinal)) Add(e, p.Name, Cut(Text(p.Value), 1000));
    }
}
