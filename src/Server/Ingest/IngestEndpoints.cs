using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using LogServer.Storage;

namespace LogServer.Ingest;

/// <summary>
/// Giriş uçları. Kural: 2xx yalnızca veri diske indikten sonra döner. Dolu veya meşgul: 429/503 ve Retry-After. Bozuk veri: 400 (yeniden denenmez).
/// </summary>
public static class IngestEndpoints
{
    private enum Format { Otlp, Clef, Metrics }

    public static void Map(WebApplication app)
    {
        app.MapPost("/v1/logs", c => Handle(c, Format.Otlp));
        app.MapPost("/v1/metrics", c => Handle(c, Format.Metrics));
        app.MapPost("/v1/traces", (HttpContext c) => { c.Response.ContentType = "application/x-protobuf"; return Task.CompletedTask; }); // iz verisi saklanmaz; OTel toplayıcısı hata almasın
        foreach (var p in new[] { "/ingest", "/ingest/clef", "/api/events/raw", "/api/events/raw/" }.Distinct()) if (!p.EndsWith('/')) app.MapPost(p, c => Handle(c, Format.Clef));
        app.MapPost("/opentelemetry.proto.collector.logs.v1.LogsService/Export", c => Grpc(c, Format.Otlp));
        app.MapPost("/opentelemetry.proto.collector.metrics.v1.MetricsService/Export", c => Grpc(c, Format.Metrics));
        // Tarayıcı SDK'sı başka alan adından yazar
        foreach (var p in new[] { "/v1/logs", "/ingest", "/ingest/clef" }) app.MapMethods(p, ["OPTIONS"], c => { Cors(c); c.Response.StatusCode = 204; return Task.CompletedTask; });
    }

    private static void Cors(HttpContext c)
    {
        c.Response.Headers.AccessControlAllowOrigin = "*";
        c.Response.Headers.AccessControlAllowHeaders = "authorization, content-type, content-encoding, x-api-key, x-batch-id";
        c.Response.Headers.AccessControlAllowMethods = "POST";
        c.Response.Headers.AccessControlMaxAge = "86400";
    }

    private static async Task Handle(HttpContext c, Format format)
    {
        Cors(c);
        var (status, error) = await Process(c, format, c.Request.Headers.ContentEncoding.ToString(), grpc: false);
        c.Response.StatusCode = status;
        if (status is 429 or 503) c.Response.Headers.RetryAfter = c.Items["retry"] is int wait ? wait.ToString() : "2";
        if (error is not null) { await c.Response.WriteAsJsonAsync(new { error }); return; }
        if (format == Format.Clef) { c.Response.StatusCode = 201; await c.Response.WriteAsync("{\"MinimumLevelAccepted\":null}"); return; }
        c.Response.ContentType = IsJson(c) ? "application/json" : "application/x-protobuf";
        if (IsJson(c)) await c.Response.WriteAsync("{}");
    }

    private static async Task Grpc(HttpContext c, Format format)
    {
        c.Response.ContentType = "application/grpc";
        var (status, error) = await Process(c, format, "", grpc: true);
        if (status == 200) await c.Response.Body.WriteAsync(new byte[5]);
        c.Response.AppendTrailer("grpc-status", status switch { 200 => "0", 400 or 413 => "3", 401 => "16", 429 => "8", _ => "14" });
        if (error is not null) c.Response.AppendTrailer("grpc-message", Uri.EscapeDataString(error));
    }

    private static bool IsJson(HttpContext c) => c.Request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true;

    private static async Task<(int, string?)> Process(HttpContext c, Format format, string encoding, bool grpc)
    {
        var sp = c.RequestServices;
        var s = sp.GetRequiredService<Settings>();
        var stats = sp.GetRequiredService<IngestStats>();
        var meta = sp.GetRequiredService<MetaStore>();
        var pipe = sp.GetRequiredService<Pipeline>();
        if (!meta.Ready) return (503, "starting: waiting for the database for the first time");
        string? key = null;
        var who = IngestKey.Open;
        if (!s.OpenIngest)
        {
            key = Guard.Key(c.Request) ?? (c.Request.Query["apiKey"].ToString() is { Length: > 0 } q ? q : null);
            if (key is null || meta.Ingest(key) is not { } k) { Interlocked.Increment(ref stats.RejectedAuth); return (401, "missing or invalid ingest key"); }
            who = k;
        }

        if (sp.GetRequiredService<Usage>().Refuse(who) is { } full) { Interlocked.Increment(ref stats.RejectedQuota); c.Items["retry"] = full.Retry; return (429, "quota reached: " + full.Why); }
        var length = Math.Max(c.Request.ContentLength ?? 262_144, 4096);
        var reserve = (encoding.Length > 0 ? length * 6 : length) * 2;
        if (!pipe.TryReserve(reserve)) { Interlocked.Increment(ref stats.RejectedBusy); return (429, "server is busy, retry later"); }
        try
        {
            using var body = new PooledWriter((int)Math.Min(length, 1 << 20));
            if (!await Read(c, body, encoding, s.MaxBodyBytes * 4L)) return (413, "request body is too large");
            ReadOnlyMemory<byte> data = body.WrittenMemory;
            PooledWriter? inflated = null;
            try
            {
                if (grpc)
                {
                    if (data.Length < 5 || BinaryPrimitives.ReadUInt32BigEndian(data.Span[1..]) != data.Length - 5) throw new BadPayloadException("invalid gRPC frame");
                    var zipped = data.Span[0] == 1;
                    data = data[5..];
                    if (zipped)
                    {
                        inflated = new PooledWriter(data.Length * 4);
                        if (!await Copy(new GZipStream(new MemoryStream(data.ToArray()), CompressionMode.Decompress), inflated, s.MaxBodyBytes * 4L, c.RequestAborted)) return (413, "request body is too large");
                        data = inflated.WrittenMemory;
                    }
                }

                if (format == Format.Metrics)
                {
                    var (rows, n) = IsJson(c) ? OtlpMetrics.ParseJson(data, who) : OtlpMetrics.Parse(data.Span, who);
                    if (n > 0) await sp.GetRequiredService<ClickHouse>().Execute($"INSERT INTO {s.Database}.metrics (ts, name, service, env, host, kind, unit, value, count, attrs, project) FORMAT JSONEachRow\n{rows}", c.RequestAborted, "&async_insert=1&wait_for_async_insert=1");
                    sp.GetRequiredService<Usage>().Add(who, n, data.Length);
                    return (200, null);
                }

                var events = format == Format.Clef ? ClefParser.Parse(new ReadOnlySequence<byte>(data)) : IsJson(c) ? OtlpParser.ParseJson(new ReadOnlySequence<byte>(data)) : OtlpParser.ParseProtobuf(data.Span);
                await pipe.Accept(events, BatchId(c, key), who, c.RequestAborted);
                return (200, null);
            }
            finally { inflated?.Dispose(); }
        }
        catch (BadPayloadException e) { Interlocked.Increment(ref stats.RejectedBad); return (400, e.Message); }
        catch (InvalidDataException) { Interlocked.Increment(ref stats.RejectedBad); return (400, "invalid compressed body"); }
        catch (BadHttpRequestException e) { return (e.StatusCode, "invalid request"); }
        catch (QueueFullException e) { Interlocked.Increment(ref stats.RejectedBusy); return (503, e.Message); }
        catch (Exception e) when (e is ClickHouseException or HttpRequestException) { return (503, "database unavailable"); } // yalnızca metrikler doğrudan yazar
        finally { pipe.Release(reserve); }
    }

    /// <summary>İstemcinin parti kimliği. Anahtarla birlikte özetlenir; bir uygulama başkasının partisini engelleyemez.</summary>
    private static UInt128 BatchId(HttpContext c, string? key) => c.Request.Headers["X-Batch-Id"].ToString() is { Length: > 0 and <= 100 } id ? System.IO.Hashing.XxHash128.HashToUInt128(System.Text.Encoding.UTF8.GetBytes(key + "\n" + id)) : default;

    private static Task<bool> Read(HttpContext c, PooledWriter to, string encoding, long max)
    {
        Stream src = encoding.ToLowerInvariant() switch
        {
            "" or "identity" => c.Request.Body,
            "gzip" => new GZipStream(c.Request.Body, CompressionMode.Decompress),
            "deflate" => new ZLibStream(c.Request.Body, CompressionMode.Decompress),
            "br" => new BrotliStream(c.Request.Body, CompressionMode.Decompress),
            _ => throw new BadPayloadException("unsupported content encoding: use gzip, deflate or br"),
        };
        return Copy(src, to, max, c.RequestAborted);
    }

    /// <summary>Sıkıştırma bombasına karşı açılmış boyutu sınırlar.</summary>
    private static async Task<bool> Copy(Stream src, PooledWriter to, long max, CancellationToken ct)
    {
        while (true)
        {
            var n = await src.ReadAsync(to.GetMemory(16384), ct);
            if (n == 0) return true;
            to.Advance(n);
            if (to.WrittenMemory.Length > max) return false;
        }
    }
}
