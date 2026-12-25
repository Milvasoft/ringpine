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
    private enum Format { Otlp, Clef, Metrics, Traces, Elastic, Loki, Gelf, Own, PromText, PromWrite }

    /// <summary>Kendi yetki başlığı ve cevabı olan girişler (<see cref="Inputs"/>). Weight, gövdenin açılınca kaç kat büyüyebileceğidir.</summary>
    internal sealed record Own(string? Key, string Batch, int Weight, Func<ReadOnlyMemory<byte>, Room, List<LogEvent>> Parse)
    {
        /// <summary>Parti kimliği gövdeden çıkıyorsa.</summary>
        public Func<string>? Later;
        public Func<List<Span>>? Spans;
        /// <summary>Kuyruğa girmeden önce.</summary>
        public Func<IngestKey, CancellationToken, Task>? First;
        public Func<IngestKey, CancellationToken, Task>? Then;
    }

    public static void Map(WebApplication app)
    {
        app.MapPost("/v1/logs", c => Handle(c, Format.Otlp));
        app.MapPost("/v1/metrics", c => Handle(c, Format.Metrics));
        app.MapPost("/v1/traces", c => Handle(c, Format.Traces));
        app.MapPost("/opentelemetry.proto.collector.trace.v1.TraceService/Export", c => Grpc(c, Format.Traces));
        app.MapPost("/loki/api/v1/push", c => Handle(c, Format.Loki));
        app.MapPost("/gelf", c => Handle(c, Format.Gelf));
        // Prometheus: remote write kendi yolunda, metin biçimi iki yolda (ikincisini başka depolara yazan toplayıcılar kullanır)
        app.MapPost("/api/v1/write", c => Handle(c, Format.PromWrite)).WithMetadata(new LogServer.Sentry.OwnKey());
        app.MapPost("/ingest/prometheus", c => Handle(c, Format.PromText));
        app.MapPost("/api/v1/import/prometheus", c => Handle(c, Format.PromText)).WithMetadata(new LogServer.Sentry.OwnKey());
        Elastic(app);
        Inputs.Map(app);
        foreach (var p in new[] { "/ingest", "/ingest/clef", "/api/events/raw", "/api/events/raw/" }.Distinct()) if (!p.EndsWith('/')) app.MapPost(p, c => Handle(c, Format.Clef));
        app.MapPost("/opentelemetry.proto.collector.logs.v1.LogsService/Export", c => Grpc(c, Format.Otlp));
        app.MapPost("/opentelemetry.proto.collector.metrics.v1.MetricsService/Export", c => Grpc(c, Format.Metrics));
        // Tarayıcı SDK'sı başka alan adından yazar
        foreach (var p in new[] { "/v1/logs", "/v1/traces", "/v1/metrics", "/ingest", "/ingest/clef" }) app.MapMethods(p, ["OPTIONS"], c => { Cors(c); c.Response.StatusCode = 204; return Task.CompletedTask; });
    }

    /// <summary>
    /// Elasticsearch'e yazan toplayıcılar (Filebeat, Logstash, Fluent Bit, Vector) adresi değiştirerek buraya yazar. Yalnızca _bulk loga dönüşür;
    /// açılışta sordukları sürüm, lisans ve şablon istekleri sorun çıkarmasın diye olumlu cevaplanır.
    /// </summary>
    private static void Elastic(WebApplication app)
    {
        foreach (var p in new[] { "/elastic/_bulk", "/elastic/{index}/_bulk" }) app.MapMethods(p, ["POST", "PUT"], c => Handle(c, Format.Elastic));
        app.Map("/elastic/{**path}", async (HttpContext c, string? path) =>
        {
            c.Response.Headers["X-Elastic-Product"] = "Elasticsearch";
            var s = c.RequestServices.GetRequiredService<Settings>();
            if (!s.OpenIngest && (Guard.Key(c.Request) is not { } key || c.RequestServices.GetRequiredService<MetaStore>().Ingest(key) is null)) { c.Response.StatusCode = 401; await c.Response.WriteAsJsonAsync(new { error = new { type = "security_exception", reason = "missing or invalid ingest key" }, status = 401 }); return; }
            object body = path?.Trim('/') switch
            {
                null or "" => new { name = Settings.Brand.ToLowerInvariant(), cluster_name = Settings.Brand.ToLowerInvariant(), cluster_uuid = "log-server", version = new { number = "8.17.0", build_flavor = "default", build_type = "docker", build_hash = "0", build_date = "2024-12-11T12:08:05Z", build_snapshot = false, lucene_version = "9.12.0", minimum_wire_compatibility_version = "7.17.0", minimum_index_compatibility_version = "7.0.0" }, tagline = "You Know, for Search" },
                "_license" => new { license = new { status = "active", uid = "log-server", type = "basic", mode = "basic" } },
                "_xpack" => new { features = new { }, license = new { status = "active", type = "basic", mode = "basic" } },
                _ when HttpMethods.IsGet(c.Request.Method) => new { },
                _ => new { acknowledged = true },
            };
            if (!HttpMethods.IsHead(c.Request.Method)) await c.Response.WriteAsJsonAsync(body);
        });
    }

    internal static void Cors(HttpContext c)
    {
        c.Response.Headers.AccessControlAllowOrigin = "*";
        c.Response.Headers.AccessControlAllowHeaders = "authorization, content-type, content-encoding, x-api-key, x-batch-id, x-project";
        c.Response.Headers.AccessControlAllowMethods = "POST";
        c.Response.Headers.AccessControlMaxAge = "86400";
    }

    private static async Task Handle(HttpContext c, Format format)
    {
        Cors(c);
        var (status, error) = await Process(c, format, c.Request.Headers.ContentEncoding.ToString(), grpc: false);
        c.Response.StatusCode = status;
        if (status is 429 or 503) c.Response.Headers.RetryAfter = c.Items["retry"] is int wait ? wait.ToString() : "2";
        if (format == Format.Elastic) c.Response.Headers["X-Elastic-Product"] = "Elasticsearch";
        if (error is not null) { await c.Response.WriteAsJsonAsync(format == Format.Elastic ? new { error = new { type = status == 401 ? "security_exception" : "log_server_exception", reason = error }, status } : (object)new { error }); return; }
        if (format is Format.Loki or Format.PromText or Format.PromWrite) { c.Response.StatusCode = 204; return; }
        if (format is Format.Gelf) { c.Response.StatusCode = 202; return; }
        if (format is Format.Elastic)
        {
            var r = (List<(string Action, string Error)>)c.Items["items"]!;
            var index = c.Request.RouteValues["index"] as string ?? "logs";
            await c.Response.WriteAsJsonAsync(new { took = 1, errors = r.Any(x => x.Error.Length > 0), items = r.Select(x => new Dictionary<string, object> { [x.Action] = x.Error.Length == 0 ? new { _index = index, _id = Guid.NewGuid().ToString("N"), _version = 1, result = "created", status = 201 } : new { _index = index, status = 400, error = new { type = "document_parsing_exception", reason = x.Error } } }) });
            return;
        }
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

    internal static Task<(int Status, string? Error)> Process(HttpContext c, Own own) => Process(c, Format.Own, c.Request.Headers.ContentEncoding.ToString(), grpc: false, own);

    private static async Task<(int, string?)> Process(HttpContext c, Format format, string encoding, bool grpc, Own? own = null)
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
            key = own?.Key ?? Guard.Key(c.Request) ?? (c.Request.Query["apiKey"].ToString() is { Length: > 0 } q ? q : null);
            if (key is null || meta.Ingest(key) is not { } k) { Interlocked.Increment(ref stats.RejectedAuth); return (401, "missing or invalid ingest key"); }
            who = k;
            // Birden çok projeye yazan anahtar: bütün istek için proje başlıkta ya da adreste de söylenebilir
            var asked = c.Request.Headers["X-Project"].ToString() is { Length: > 0 } h ? h : c.Request.Query["project"].ToString();
            if (k.Route is { } route && asked.Length > 0)
            {
                if (route(asked) is not { } project) { Interlocked.Increment(ref stats.RejectedBad); return (400, "unknown project, or this key may not write to it"); }
                who = k with { Project = project };
            }
        }

        if (sp.GetRequiredService<Usage>().Refuse(who) is { } full) { Interlocked.Increment(ref stats.RejectedQuota); c.Items["retry"] = full.Retry; return (429, "quota reached: " + full.Why); }
        var length = Math.Max(c.Request.ContentLength ?? 262_144, 4096);
        var reserve = (encoding.Length > 0 ? length * 6 : length) * 2 * (own?.Weight ?? 1);
        if (!pipe.TryReserve(reserve)) { Interlocked.Increment(ref stats.RejectedBusy); return (429, "server is busy, retry later"); }
        try
        {
            using var room = new Room(pipe.TryReserve, pipe.Release, reserve);
            using var body = new PooledWriter((int)Math.Min(length, 1 << 20));
            if (!await Read(c, body, encoding, s.MaxBodyBytes * 4L, room)) return (413, "request body is too large");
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
                        if (!await Copy(new GZipStream(new MemoryStream(data.ToArray()), CompressionMode.Decompress), inflated, s.MaxBodyBytes * 4L, room, c.RequestAborted)) return (413, "request body is too large");
                        data = inflated.WrittenMemory;
                    }
                }

                if (format is Format.Metrics or Format.PromText or Format.PromWrite)
                {
                    if (meta.Retention.MetricSeries > 0) who = who with { Admit = await sp.GetRequiredService<SeriesLimit>().Gate(meta.Retention.MetricSeries, c.RequestAborted) };
                    var (rows, n) = format == Format.PromText ? Prometheus.Text(data.Span, who, c.Request.ContentType?.Contains("openmetrics", StringComparison.OrdinalIgnoreCase) == true)
                        : format == Format.PromWrite ? Prometheus.RemoteWrite(data.Span, who, s.MaxBodyBytes * 4) : IsJson(c) ? OtlpMetrics.ParseJson(data, who) : OtlpMetrics.Parse(data.Span, who);
                    var ch = sp.GetRequiredService<ClickHouse>();
                    // Kimlikli istek kendi parçasını yazar: yanıtı kaybolup yeniden gelirse veritabanı onu tanır ve yok sayar, yeniden başlamadan sonra da
                    var sent = BatchId(c, key);
                    var once = sent == default ? Guid.NewGuid().ToString() : sent.ToString("x32");
                    var how = sent == default ? "&async_insert=1&wait_for_async_insert=1"
                        : $"&async_insert=0&insert_deduplicate=1&insert_deduplication_token={once}&input_format_parallel_parsing=0&max_insert_block_size=20000000&max_partitions_per_insert_block=0";
                    if (n > 0) await ch.Execute($"INSERT INTO {s.Database}.metrics (ts, name, service, env, host, kind, unit, value, count, attrs, project) FORMAT JSONEachRow\n{rows}", c.RequestAborted, how, shard: ch.Pick(once));
                    sp.GetRequiredService<Usage>().Add(who, n, data.Length);
                    return (200, null);
                }

                if (format == Format.Traces)
                {
                    await pipe.Accept(IsJson(c) ? OtlpTraces.ParseJson(data) : OtlpTraces.ParseProtobuf(data.Span), BatchId(c, key), who, c.RequestAborted);
                    return (200, null);
                }

                var events = own is not null ? own.Parse(data, room) : format == Format.Elastic ? Bulk(c, data.Span) : format == Format.Loki ? IsJson(c) ? LokiParser.ParseJson(data) : LokiParser.ParseProtobuf(data.Span, s.MaxBodyBytes * 4) : format == Format.Gelf ? GelfParser.ParseLines(data.Span)
                    : format == Format.Clef ? ClefParser.Parse(new ReadOnlySequence<byte>(data)) : IsJson(c) ? OtlpParser.ParseJson(new ReadOnlySequence<byte>(data)) : OtlpParser.ParseProtobuf(data.Span);
                var id = (own?.Later?.Invoke() ?? own?.Batch) is { Length: > 0 } batch ? BatchId(batch, key) : BatchId(c, key);
                if (own?.First is { } first) await first(who, c.RequestAborted);
                await pipe.Accept(events, id, who, c.RequestAborted);
                if (own?.Spans is { } spans) await pipe.Accept(spans(), id, who, c.RequestAborted);
                if (own?.Then is { } then) await then(who, c.RequestAborted);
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

    private static List<LogEvent> Bulk(HttpContext c, ReadOnlySpan<byte> body) { var (events, results) = ElasticParser.Parse(body); c.Items["items"] = results; return events; }

    /// <summary>İstemcinin parti kimliği. Anahtarla birlikte özetlenir; bir uygulama başkasının partisini engelleyemez.</summary>
    private static UInt128 BatchId(HttpContext c, string? key) => c.Request.Headers["X-Batch-Id"].ToString() is { Length: > 0 and <= 100 } id ? BatchId(id, key) : default;
    private static UInt128 BatchId(string id, string? key) => System.IO.Hashing.XxHash128.HashToUInt128(System.Text.Encoding.UTF8.GetBytes(key + "\n" + id));

    private static Task<bool> Read(HttpContext c, PooledWriter to, string encoding, long max, Room room)
    {
        Stream src = encoding.ToLowerInvariant() switch
        {
            "" or "identity" or "snappy" => c.Request.Body, // Loki gövdesi kendi ayrıştırıcısında açılır
            "gzip" => new GZipStream(c.Request.Body, CompressionMode.Decompress),
            "deflate" => new ZLibStream(c.Request.Body, CompressionMode.Decompress),
            "br" => new BrotliStream(c.Request.Body, CompressionMode.Decompress),
            _ => throw new BadPayloadException("unsupported content encoding: use gzip, deflate or br"),
        };
        return Copy(src, to, max, room, c.RequestAborted);
    }

    /// <summary>Sıkıştırma bombasına karşı açılmış boyutu sınırlar.</summary>
    private static async Task<bool> Copy(Stream src, PooledWriter to, long max, Room room, CancellationToken ct)
    {
        while (true)
        {
            var n = await src.ReadAsync(to.GetMemory(16384), ct);
            if (n == 0) return true;
            to.Advance(n);
            if (to.WrittenMemory.Length > max) return false;
            room.Bytes(n);
        }
    }
}
