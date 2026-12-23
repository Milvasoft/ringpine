using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LogServer.Ingest;

namespace LogServer.Storage;

/// <summary>Süre dağılımı. Her ölçümde iki atomik toplama yapar, bellek ayırmaz.</summary>
public sealed class Timing(params double[] bounds)
{
    private readonly double[] _bounds = bounds;
    private readonly long[] _n = new long[bounds.Length + 1];
    private long _ticks;

    public void Since(long started) => Add(Stopwatch.GetElapsedTime(started));
    public void Add(TimeSpan t)
    {
        var i = 0;
        while (i < _bounds.Length && t.TotalSeconds > _bounds[i]) i++;
        Interlocked.Increment(ref _n[i]);
        Interlocked.Add(ref _ticks, t.Ticks);
    }

    public void Write(StringBuilder b, string name, string labels)
    {
        var total = 0L;
        for (var i = 0; i < _n.Length; i++)
        {
            total += Interlocked.Read(ref _n[i]);
            b.Append(name).Append("_bucket{").Append(labels).Append(",le=\"").Append(i < _bounds.Length ? _bounds[i].ToString(CultureInfo.InvariantCulture) : "+Inf").Append("\"} ").Append(total).Append('\n');
        }

        b.Append(name).Append("_sum{").Append(labels).Append("} ").Append((Interlocked.Read(ref _ticks) / (double)TimeSpan.TicksPerSecond).ToString(CultureInfo.InvariantCulture)).Append('\n');
        b.Append(name).Append("_count{").Append(labels).Append("} ").Append(total).Append('\n');
    }

    public static readonly Timing Flush = new(.001, .0025, .005, .01, .025, .05, .1, .25, .5, 1, 5);
    public static readonly Timing Insert = new(.01, .025, .05, .1, .25, .5, 1, 2.5, 5, 10, 30), Query = new(.005, .01, .025, .05, .1, .25, .5, 1, 2.5, 5, 10, 30);
}

/// <summary>Sunucunun kendi durumu, Prometheus metin biçiminde. Sayaçlar bu kopyaya aittir; her kopya ayrı okunmalıdır.</summary>
public static class Metrics
{
    public static void Map(WebApplication app, Settings s)
    {
        if (!s.Metrics) return;
        app.MapGet("/metrics", (HttpContext c, IngestStats st, DiskQueue q, SpanQueue sq, Pipeline p, Bootstrap b, ClickHouse ch) =>
        {
            if (s.MetricsToken.Length > 0 && !Same(Guard.Key(c.Request) ?? "", s.MetricsToken)) { c.Response.Headers.WWWAuthenticate = "Bearer"; return Results.Text("The metrics token is missing or wrong.\n", statusCode: 401); }
            return Results.Text(Write(s, st, q, sq, p, b, ch), "text/plain; version=0.0.4; charset=utf-8");
        }).ExcludeFromDescription();
    }

    private static bool Same(string a, string b) => CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(a)), SHA256.HashData(Encoding.UTF8.GetBytes(b)));
    internal static string Label(string v) => v.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");

    internal static string Write(Settings s, IngestStats st, DiskQueue q, SpanQueue sq, Pipeline p, Bootstrap up, ClickHouse ch)
    {
        var b = new StringBuilder(8192);
        var brand = Settings.Brand.ToLowerInvariant();
        var copy = $"copy=\"{Label(Environment.MachineName)}\"";
        void Head(string name, string type, string help) => b.Append("# HELP ").Append(brand).Append('_').Append(name).Append(' ').Append(help).Append("\n# TYPE ").Append(brand).Append('_').Append(name).Append(' ').Append(type).Append('\n');
        void Row(string name, double v, string more = "") => b.Append(brand).Append('_').Append(name).Append('{').Append(copy).Append(more).Append("} ").Append(v.ToString("0.######", CultureInfo.InvariantCulture)).Append('\n');
        void One(string name, string type, string help, double v) { Head(name, type, help); Row(name, v); }
        void Time(string name, string help, Timing t) { Head(name, "histogram", help); t.Write(b, brand + "_" + name, copy); }

        Head("info", "gauge", "Version and role of this copy."); Row("info", 1, $",version=\"{typeof(Settings).Assembly.GetName().Version!.ToString(3)}\",role=\"{Label(s.Role)}\"");
        One("start_time_seconds", "gauge", "When this copy started, in unix seconds.", new DateTimeOffset(st.Started).ToUnixTimeMilliseconds() / 1000d);
        if (s.Ingests)
        {
            One("lines_accepted_total", "counter", "Log lines accepted and written to the disk queue.", Interlocked.Read(ref st.Accepted));
            One("bytes_accepted_total", "counter", "Size of the accepted request bodies.", Interlocked.Read(ref st.AcceptedBytes));
            Head("rejected_total", "counter", "Refused requests or lines by reason.");
            foreach (var (why, n) in new[] { ("busy", Interlocked.Read(ref st.RejectedBusy)), ("invalid", Interlocked.Read(ref st.RejectedBad)), ("key", Interlocked.Read(ref st.RejectedAuth)), ("quota", Interlocked.Read(ref st.RejectedQuota)), ("database", Interlocked.Read(ref st.RejectedByDb)) }) Row("rejected_total", n, $",reason=\"{why}\"");
            One("lines_repeated_total", "counter", "Lines dropped because the client sent the same batch again.", Interlocked.Read(ref st.Repeated));
            One("lines_truncated_total", "counter", "Lines shortened because they were too long.", Interlocked.Read(ref st.Truncated));
            One("lines_stored_total", "counter", "Lines written to the database.", Interlocked.Read(ref st.Shipped));
            One("spans_accepted_total", "counter", "Trace spans accepted.", Interlocked.Read(ref st.Spans));
            One("store_errors_total", "counter", "Failed attempts to write a batch to the database.", Interlocked.Read(ref st.ShipErrors));
            One("last_stored_time_seconds", "gauge", "When a batch last reached the database, in unix seconds; 0 if none yet.", st.LastShipped == DateTime.MinValue ? 0 : new DateTimeOffset(st.LastShipped).ToUnixTimeMilliseconds() / 1000d);
            One("masked_total", "counter", "Personal values replaced before storing.", p.Masked);
            Head("queue_lines", "gauge", "Lines waiting on disk for the database."); Row("queue_lines", q.Rows, ",queue=\"logs\""); Row("queue_lines", sq.Queue.Rows, ",queue=\"spans\"");
            Head("queue_bytes", "gauge", "Bytes waiting on disk for the database."); Row("queue_bytes", q.Bytes, ",queue=\"logs\""); Row("queue_bytes", sq.Queue.Bytes, ",queue=\"spans\"");
            One("queue_limit_bytes", "gauge", "Size at which new lines are refused.", s.QueueMaxBytes);
            One("queue_accepting", "gauge", "1 while the queue accepts new lines.", !q.Failed && q.Full(0) is null ? 1 : 0);
            Time("queue_flush_seconds", "Time to write a batch to the queue and flush it to disk.", Timing.Flush);
            Time("insert_seconds", "Time of one insert into the database, retries counted separately.", Timing.Insert);
        }

        One("database_up", "gauge", "1 while the database answers.", up.DatabaseUp ? 1 : 0);
        if (ch.Cluster)
        {
            Head("database_host_state", "gauge", "Per database server: 0 not reachable, 1 reading only, 2 ready.");
            foreach (var h in ch.Hosts) Row("database_host_state", h.State, $",host=\"{Label(h.Name)}\",shard=\"{h.Shard + 1}\",replica=\"{h.Replica + 1}\"");
        }

        Time("query_seconds", "Time of one database query made by this copy.", Timing.Query);
        using var me = Process.GetCurrentProcess();
        One("memory_bytes", "gauge", "Memory used by the process.", me.WorkingSet64);
        One("cpu_seconds_total", "counter", "Processor time used by the process.", me.TotalProcessorTime.TotalSeconds);
        return b.ToString();
    }
}
