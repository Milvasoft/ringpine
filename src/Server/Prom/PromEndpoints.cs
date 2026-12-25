using System.Globalization;
using System.Text.Json;
using LogServer.Access;
using LogServer.Storage;

namespace LogServer.Prom;

/// <summary>Prometheus HTTP API'si: Grafana ve Prometheus konuşan araçlar adresi değiştirerek buradan okur.</summary>
public static class PromEndpoints
{
    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api/v1").Need(Perm.Logs);
        void Both(string path, Func<HttpContext, Args, PromStore, Task> run) => api.MapMethods(path, ["GET", "POST"], (HttpContext c, ClickHouse ch) => Answer(c, async () => await run(c, await Args.Of(c), new PromStore(ch, c.Reads()))));

        Both("/query", async (c, a, store) =>
        {
            var at = a.Time("time") ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var (type, rows) = await store.Run(a["query"], at, at, 0, a.Lookback, c.RequestAborted);
            await Data(c, w => Write(w, type, rows, a.Limit));
        });
        Both("/query_range", async (c, a, store) =>
        {
            long from = a.Time("start") ?? throw new PromException("start is missing"), to = a.Time("end") ?? throw new PromException("end is missing");
            var step = a.Span("step") ?? throw new PromException("step is missing");
            if (step <= 0) throw new PromException("step must be longer than zero");
            if (to < from) throw new PromException("end must not be before start");
            if ((to - from) / step > PromEngine.MaxPoints) throw new PromException($"more than {PromEngine.MaxPoints} points per series; use a longer step");
            var (type, rows) = await store.Run(a["query"], from, to, step, a.Lookback, c.RequestAborted);
            await Data(c, w => Write(w, type, rows, a.Limit));
        });
        Both("/labels", async (c, a, store) => { var l = await Found(c, a, store); await Data(c, w => Names(w, l.SelectMany(x => x.All.Select(y => y.Key)), a.Limit)); });
        api.MapGet("/label/{name}/values", (HttpContext c, string name, ClickHouse ch) => Answer(c, async () => { var a = await Args.Of(c); var l = await Found(c, a, new(ch, c.Reads())); await Data(c, w => Names(w, l.Select(x => x[name]).Where(v => v.Length > 0), a.Limit)); }));
        Both("/series", async (c, a, store) =>
        {
            if (a.All("match[]").Length == 0) throw new PromException("match[] is missing");
            var l = await Found(c, a, store);
            await Data(c, w => { w.WriteStartArray(); foreach (var x in l.Take(a.Limit)) Metric(w, x); w.WriteEndArray(); });
        });
        api.MapGet("/metadata", (HttpContext c, ClickHouse ch) => Answer(c, async () =>
        {
            var q = new Dictionary<string, object>();
            var one = c.Request.Query["metric"].ToString();
            q["one"] = one;
            var rows = await ch.Query($"SELECT name, anyLast(kind) AS k, anyLast(unit) AS u FROM {ch.Db}.metrics WHERE ts > now() - INTERVAL 1 DAY AND ({{one:String}} = '' OR name = {{one:String}}) AND {c.Reads().Sql(q)} GROUP BY name ORDER BY name LIMIT 10000", q, c.RequestAborted);
            await Data(c, w =>
            {
                w.WriteStartObject();
                foreach (var r in rows)
                {
                    var kind = r.GetProperty("k").GetString()!;
                    w.WriteStartArray(r.GetProperty("name").GetString()!);
                    w.WriteStartObject(); w.WriteString("type", kind.StartsWith("histogram", StringComparison.Ordinal) ? "histogram" : kind == "gauge" ? "gauge" : "counter"); w.WriteString("help", ""); w.WriteString("unit", r.GetProperty("u").GetString()); w.WriteEndObject();
                    w.WriteEndArray();
                }
                w.WriteEndObject();
            });
        }));
        // Grafana sürüme bakarak hangi istekleri atacağını seçer
        api.MapGet("/status/buildinfo", (HttpContext c) => Data(c, w => { w.WriteStartObject(); w.WriteString("version", "3.0.0"); w.WriteString("application", Settings.Brand); w.WriteEndObject(); }));
        api.MapMethods("/query_exemplars", ["GET", "POST"], (HttpContext c) => Data(c, w => { w.WriteStartArray(); w.WriteEndArray(); }));
        api.MapGet("/rules", (HttpContext c) => Data(c, w => { w.WriteStartObject(); w.WriteStartArray("groups"); w.WriteEndArray(); w.WriteEndObject(); }));
    }

    private static Task<List<Labels>> Found(HttpContext c, Args a, PromStore store)
    {
        var to = a.Time("end") ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return store.Find([.. a.All("match[]").Select(PromParser.Only)], a.Time("start") ?? to - 86_400_000, to, c.RequestAborted);
    }

    /// <summary>Hata da Prometheus biçiminde döner; yoksa Grafana iletiyi gösteremez.</summary>
    private static async Task Answer(HttpContext c, Func<Task> run)
    {
        try { await run(); }
        catch (PromException e) { await Fail(c, 400, "bad_data", e.Message); }
        catch (ClickHouseException e) when (e.TimedOut || e.OutOfMemory) { await Fail(c, 422, "execution", "the query is too heavy; use a shorter time or more labels"); }
    }

    private static Task Fail(HttpContext c, int code, string type, string error)
    {
        c.Response.StatusCode = code;
        return c.Response.WriteAsJsonAsync(new { status = "error", errorType = type, error });
    }

    private static async Task Data(HttpContext c, Action<Utf8JsonWriter> write)
    {
        c.Response.ContentType = "application/json";
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        await using (var w = new Utf8JsonWriter(buffer, new() { Encoder = Json.Relaxed.Encoder })) { w.WriteStartObject(); w.WriteString("status", "success"); w.WritePropertyName("data"); write(w); w.WriteEndObject(); }
        await c.Response.Body.WriteAsync(buffer.WrittenMemory, c.RequestAborted);
    }

    private static void Names(Utf8JsonWriter w, IEnumerable<string> all, int limit) { w.WriteStartArray(); foreach (var n in all.Distinct().Order(StringComparer.Ordinal).Take(limit)) w.WriteStringValue(n); w.WriteEndArray(); }
    private static void Metric(Utf8JsonWriter w, Labels l) { w.WriteStartObject(); foreach (var (k, v) in l.All) w.WriteString(k, v); w.WriteEndObject(); }
    private static void Point(Utf8JsonWriter w, long t, double v) { w.WriteStartArray(); w.WriteNumberValue(t / 1000m); w.WriteStringValue(PromEngine.Text(v)); w.WriteEndArray(); }

    private static void Write(Utf8JsonWriter w, PromType type, List<Series> rows, int limit)
    {
        w.WriteStartObject();
        w.WriteString("resultType", type.ToString().ToLowerInvariant());
        w.WritePropertyName("result");
        if (type == PromType.Scalar) Point(w, rows[0].T[0], rows[0].V[0]);
        else
        {
            w.WriteStartArray();
            foreach (var s in rows.Take(limit))
            {
                w.WriteStartObject();
                w.WritePropertyName("metric"); Metric(w, s.Labels);
                if (type == PromType.Vector) { w.WritePropertyName("value"); Point(w, s.T[0], s.V[0]); }
                else { w.WriteStartArray("values"); for (var i = 0; i < s.T.Length; i++) Point(w, s.T[i], s.V[i]); w.WriteEndArray(); }
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        w.WriteEndObject();
    }

    /// <summary>Adresten ve form gövdesinden gelen değerler.</summary>
    private sealed class Args(IQueryCollection q, IFormCollection? f)
    {
        private readonly IQueryCollection _q = q;
        private readonly IFormCollection? _f = f;
        public static async Task<Args> Of(HttpContext c) => new(c.Request.Query, c.Request.HasFormContentType ? await c.Request.ReadFormAsync(c.RequestAborted) : null);
        public string? this[string n] => _f?[n].FirstOrDefault() ?? _q[n].FirstOrDefault();
        public string[] All(string n) => [.. (_f?[n].ToArray() ?? []).Concat(_q[n].ToArray()).Where(v => !string.IsNullOrEmpty(v)).Select(v => v!)];
        public int Limit => int.TryParse(this["limit"], out var n) && n > 0 ? n : int.MaxValue;
        public long Lookback => Span("lookback_delta") is > 0 and var v ? v : 300_000;

        public long? Time(string n)
        {
            if (this[n] is not { Length: > 0 } s) return null;
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && Math.Abs(d) < 1e11) return (long)Math.Round(d * 1000);
            return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t.ToUnixTimeMilliseconds() : throw new PromException($"cannot read the time \"{s}\"");
        }

        public long? Span(string n) => this[n] is not { Length: > 0 } s ? null
            : double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? double.IsFinite(d) && d < 1e10 ? (long)(d * 1000) : throw new PromException($"{n} is too long") : PromParser.Duration(s);
    }
}
