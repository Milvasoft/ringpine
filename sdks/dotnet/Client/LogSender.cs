using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;

namespace LogClient;

/// <summary>Where the logs go and what describes this application.</summary>
public sealed class LogSenderOptions
{
    public string Url { get; set; } = "";
    public string Key { get; set; } = "";
    public string? Service { get; set; }
    public string? Env { get; set; }
    public string? Version { get; set; }
    public string? Commit { get; set; }
    public int QueueLimit { get; set; } = 10_000;
    public int BatchSize { get; set; } = 500;
    public TimeSpan Period { get; set; } = TimeSpan.FromSeconds(2);
    public TimeSpan CloseTimeout { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>For tests and proxies.</summary>
    public HttpMessageHandler? Handler { get; set; }
}

/// <summary>One log line. Attribute values are written as JSON when they are simple, otherwise as text.</summary>
public sealed class LogRecord
{
    public DateTimeOffset Time { get; set; } = DateTimeOffset.UtcNow;
    public string Level { get; set; } = "info";
    public string? Message { get; set; }
    public string? Template { get; set; }
    public string? Exception { get; set; }
    public string? Logger { get; set; }
    public string? TraceId { get; set; }
    public string? SpanId { get; set; }
    public List<KeyValuePair<string, object?>> Attributes { get; } = [];
}

/// <summary>Queues log lines and sends them in the background. Never blocks and never throws into the application.</summary>
public sealed class LogSender : IDisposable
{
    private const int MaxBatchBytes = 1_000_000;
    private static readonly string Prefix = (typeof(LogSender).Assembly.GetName().Name ?? "LOG.Client").Split('.')[0].ToUpperInvariant();

    private readonly LogSenderOptions _options;
    private readonly HttpClient _http;
    private readonly ConcurrentQueue<byte[]> _queue = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenSource _abort = new();
    private readonly List<KeyValuePair<string, string>> _common = [];
    private readonly Task _loop;
    private int _count;
    private long _dropped;
    private long _reported;
    private int _said;
    private int _flushWaiting;
    private int _pending;
    private bool _complained;

    public LogSender(LogSenderOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Url)) throw new ArgumentException("Url is required", nameof(options));
        _options = options;
        _http = options.Handler is null ? new HttpClient() : new HttpClient(options.Handler, false);
        _http.BaseAddress = new Uri(options.Url.TrimEnd('/') + "/");
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.Add("X-Api-Key", options.Key);
        var app = Assembly.GetEntryAssembly();
        Common("service", options.Service ?? app?.GetName().Name);
        Common("env", options.Env ?? Env("ENV") ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") ?? Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"));
        // The build puts the commit after "+" in the informational version (1.4.2+9f2c1ab…).
        var info = app?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+');
        Common("version", options.Version ?? Env("VERSION") ?? info?[0]);
        Common("commit", options.Commit ?? Env("COMMIT") ?? (info?.Length > 1 ? info[1] : null));
        Common("host", Environment.MachineName);
        _loop = Task.Run(Loop);
        AppDomain.CurrentDomain.ProcessExit += OnExit;
    }

    /// <summary>Lines that could not be delivered and were given up.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    public void Send(LogRecord record) => Send(record, false);

    // own: the note about lost lines; it must fit even when the queue is full
    private void Send(LogRecord record, bool own)
    {
        if (_stop.IsCancellationRequested) return;
        if (Interlocked.Increment(ref _count) > _options.QueueLimit && !own) { Interlocked.Decrement(ref _count); Interlocked.Increment(ref _dropped); return; }
        try { _queue.Enqueue(Write(record)); }
        catch (Exception e) { Interlocked.Decrement(ref _count); Interlocked.Increment(ref _dropped); Complain(e.Message); return; }
        if (_count >= _options.BatchSize) Wake();
    }

    /// <summary>Waits until everything queued so far is delivered, or the timeout passes. Returns false on timeout.</summary>
    public async Task<bool> FlushAsync(TimeSpan timeout)
    {
        var until = Stopwatch.StartNew();
        Interlocked.Increment(ref _flushWaiting);
        try
        {
            while (Volatile.Read(ref _count) + Volatile.Read(ref _pending) > 0)
            {
                if (until.Elapsed > timeout) return false;
                Wake();
                await Task.Delay(15).ConfigureAwait(false);
            }

            return true;
        }
        finally { Interlocked.Decrement(ref _flushWaiting); }
    }

    public void Dispose()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        Wake();
        if (!_loop.Wait(_options.CloseTimeout)) { _abort.Cancel(); try { _loop.Wait(1000); } catch (AggregateException) { } }
        SayLost();
        _http.Dispose();
    }

    // Closed without Dispose, for example without Log.CloseAndFlush(): at least say what is lost.
    private void OnExit(object? sender, EventArgs e) => SayLost();

    // Once, at the end: lines that nobody will see in the UI, not even as a number.
    private void SayLost()
    {
        AppDomain.CurrentDomain.ProcessExit -= OnExit;
        if (Interlocked.Exchange(ref _said, 1) == 1) return;
        var lost = Dropped - Interlocked.Read(ref _reported) + Volatile.Read(ref _count) + Volatile.Read(ref _pending);
        if (lost > 0) Say($"{lost} log lines were not delivered before the application closed");
    }

    private void Wake() { try { if (_wake.CurrentCount == 0) _wake.Release(); } catch (SemaphoreFullException) { } }
    private static string? Env(string name) => Environment.GetEnvironmentVariable(Prefix + "_" + name) is { Length: > 0 } v ? v : null;
    private void Common(string key, string? value) { if (!string.IsNullOrEmpty(value)) _common.Add(new(key, value!)); }
    private void Complain(string text) { if (_complained) return; _complained = true; Say(text); }
    private static void Say(string text) => Console.Error.WriteLine($"[{Prefix.ToLowerInvariant()}] {text}");
    private void Settle(int lines, bool lost = false) { if (lost) Interlocked.Add(ref _dropped, lines); Interlocked.Add(ref _pending, -lines); }

    private async Task Loop()
    {
        var batch = new List<byte[]>();
        while (true)
        {
            var closing = _stop.IsCancellationRequested;
            if (_queue.IsEmpty) { if (closing) return; await _wake.WaitAsync(_options.Period).ConfigureAwait(false); }
            else if (!closing && _count < _options.BatchSize && Volatile.Read(ref _flushWaiting) == 0) await _wake.WaitAsync(_options.Period).ConfigureAwait(false);
            var bytes = 0;
            while (batch.Count < _options.BatchSize && bytes < MaxBatchBytes && _queue.TryDequeue(out var line)) { Interlocked.Increment(ref _pending); Interlocked.Decrement(ref _count); batch.Add(line); bytes += line.Length; }
            if (batch.Count == 0) continue;
            try { await Deliver(batch).ConfigureAwait(false); }
            catch (OperationCanceledException) { Interlocked.Add(ref _dropped, Volatile.Read(ref _pending)); return; }
            finally { batch.Clear(); Volatile.Write(ref _pending, 0); }
            var lost = Dropped;
            var reported = Interlocked.Read(ref _reported);
            if (lost > reported && !_complained && !_stop.IsCancellationRequested)
            {
                var r = new LogRecord { Level = "warn", Template = "{Dropped} log lines were dropped before they could be sent", Message = $"{lost - reported} log lines were dropped before they could be sent", Logger = Prefix.ToLowerInvariant() };
                r.Attributes.Add(new("Dropped", lost - reported));
                Interlocked.Exchange(ref _reported, lost);
                Send(r, true);
            }
        }
    }

    private async Task Deliver(List<byte[]> lines)
    {
        var id = Guid.NewGuid().ToString("N"); // the server drops a second copy of the same batch
        var wait = 500.0;
        while (true)
        {
            _abort.Token.ThrowIfCancellationRequested();
            TimeSpan? retryAfter = null;
            try
            {
                using var content = Body(lines);
                content.Headers.TryAddWithoutValidation("X-Batch-Id", id);
                using var r = await _http.PostAsync("ingest", content, _abort.Token).ConfigureAwait(false);
                if (r.IsSuccessStatusCode) { Settle(lines.Count); _complained = false; return; }
                var code = (int)r.StatusCode;
                if (code == 413 && lines.Count > 1)
                {
                    await Deliver(lines.GetRange(0, lines.Count / 2)).ConfigureAwait(false);
                    await Deliver(lines.GetRange(lines.Count / 2, lines.Count - lines.Count / 2)).ConfigureAwait(false);
                    return;
                }

                if (code is >= 400 and < 500 && code is not (408 or 429))
                {
                    Settle(lines.Count, true);
                    Complain($"the server refused {lines.Count} log lines: {code} {await r.Content.ReadAsStringAsync().ConfigureAwait(false)}");
                    return;
                }

                retryAfter = r.Headers.RetryAfter?.Delta;
                Complain($"server answered {code}; will keep trying");
            }
            catch (Exception e) when (e is HttpRequestException or IOException || e is OperationCanceledException && !_abort.IsCancellationRequested) { Complain($"cannot reach {_http.BaseAddress}: {e.Message}; will keep trying"); }

            var ms = retryAfter?.TotalMilliseconds ?? wait;
            // While closing there are only a few seconds: try more often.
            await Delay(_stop.IsCancellationRequested ? Math.Min(ms, 500) : ms).ConfigureAwait(false);
            wait = Math.Min(wait * 2, 30_000);
        }
    }

    private async Task Delay(double ms)
    {
        for (var left = ms; left > 0; left -= 250)
        {
            await Task.Delay((int)Math.Min(250, left), _abort.Token).ConfigureAwait(false);
            if (_stop.IsCancellationRequested && ms > 500) return;
        }
    }

    private static HttpContent Body(List<byte[]> lines)
    {
        var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, true)) foreach (var l in lines) gz.Write(l, 0, l.Length);
        var c = new ByteArrayContent(ms.GetBuffer(), 0, (int)ms.Length);
        c.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.serilog.clef");
        c.Headers.ContentEncoding.Add("gzip");
        return c;
    }

    private byte[] Write(LogRecord r)
    {
        using var ms = new MemoryStream(256);
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("@t", r.Time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
            w.WriteString("@l", r.Level);
            if (r.Message is not null) w.WriteString("@m", r.Message);
            if (r.Template is not null) w.WriteString("@mt", r.Template);
            if (r.Exception is not null) w.WriteString("@x", r.Exception);
            var a = Activity.Current;
            var trace = r.TraceId ?? (a is null || a.IdFormat != ActivityIdFormat.W3C ? null : a.TraceId.ToHexString());
            var span = r.SpanId ?? (a is null || a.IdFormat != ActivityIdFormat.W3C ? null : a.SpanId.ToHexString());
            if (!string.IsNullOrEmpty(trace)) w.WriteString("@tr", trace);
            if (!string.IsNullOrEmpty(span)) w.WriteString("@sp", span);
            if (!string.IsNullOrEmpty(r.Logger)) w.WriteString("logger", r.Logger);
            foreach (var c in _common) w.WriteString(c.Key, c.Value);
            foreach (var x in r.Attributes) { if (x.Key.Length == 0) continue; w.WritePropertyName(x.Key[0] == '@' ? "@" + x.Key : x.Key); Value(w, x.Value, 0); }
            w.WriteEndObject();
        }

        ms.WriteByte((byte)'\n');
        return ms.ToArray();
    }

    private static void Value(Utf8JsonWriter w, object? v, int depth)
    {
        switch (v)
        {
            case null: w.WriteNullValue(); break;
            case string s: w.WriteStringValue(s); break;
            case bool b: w.WriteBooleanValue(b); break;
            case int or long or short or byte or sbyte or ushort or uint: w.WriteNumberValue(Convert.ToInt64(v, CultureInfo.InvariantCulture)); break;
            case ulong u: w.WriteNumberValue(u); break;
            case decimal m: w.WriteNumberValue(m); break;
            case double d when !double.IsNaN(d) && !double.IsInfinity(d): w.WriteNumberValue(d); break;
            case float f when !float.IsNaN(f) && !float.IsInfinity(f): w.WriteNumberValue(f); break;
            case DateTime t: w.WriteStringValue(t.ToString("O", CultureInfo.InvariantCulture)); break;
            case DateTimeOffset t: w.WriteStringValue(t.ToString("O", CultureInfo.InvariantCulture)); break;
            case IEnumerable<KeyValuePair<string, object?>> o when depth < 6: w.WriteStartObject(); foreach (var p in o) { w.WritePropertyName(p.Key); Value(w, p.Value, depth + 1); } w.WriteEndObject(); break;
            case System.Collections.IEnumerable list when depth < 6: w.WriteStartArray(); foreach (var i in list) Value(w, i, depth + 1); w.WriteEndArray(); break;
            case IFormattable f: w.WriteStringValue(f.ToString(null, CultureInfo.InvariantCulture)); break;
            default: w.WriteStringValue(v.ToString()); break;
        }
    }
}
