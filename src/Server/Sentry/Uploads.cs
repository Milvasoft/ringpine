using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LogServer.Access;
using LogServer.Query;
using LogServer.Sources;
using LogServer.Storage;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using static LogServer.Query.LogQueries;

namespace LogServer.Sentry;

/// <summary>
/// sentry-cli ve onu çağıran derleme eklentileri (Gradle, Xcode, Expo, webpack, Vite) için adresler. Dosya parçalar halinde gelir, sonra birleştirilir.
/// Parçalar veritabanında bekler: ardışık istekler farklı sunucuya düşebilir.
/// </summary>
public sealed class Uploads(ClickHouse ch, SourceMaps maps, Symbols symbols)
{
    private const int Chunk = 8 << 20, Row = 1 << 20;
    private const long MaxFile = int.MaxValue, MaxDaily = 8L << 30;
    private readonly ClickHouse _ch = ch;
    private readonly SourceMaps _maps = maps;
    private readonly Symbols _symbols = symbols;
    private readonly SemaphoreSlim _heavy = new(1, 1);

    private async Task Receive(HttpContext c, string project, CancellationToken ct)
    {
        if (MediaTypeHeaderValue.TryParse(c.Request.ContentType, out var type) is false || HeaderUtilities.RemoveQuotes(type!.Boundary).Value is not { Length: > 0 and < 200 } boundary) throw new ArgumentException("multipart body expected");
        var used = (await _ch.Query($"SELECT sum(size) AS n FROM {_ch.Db}.upload_chunks WHERE project = {{p:String}}", new Dictionary<string, object> { ["p"] = project }, ct))[0];
        if (Num(used, "n") > MaxDaily) throw new ArgumentException("more than 8 GB was uploaded in a day");
        var reader = new MultipartReader(boundary, c.Request.Body) { BodyLengthLimit = Chunk + 65536 };
        while (await reader.ReadNextSectionAsync(ct) is { } part)
        {
            if (!ContentDispositionHeaderValue.TryParse(part.ContentDisposition, out var d)) continue;
            var (name, sha) = (HeaderUtilities.RemoveQuotes(d.Name).Value, HeaderUtilities.RemoveQuotes(d.FileName).Value ?? "");
            if (name is not ("file" or "file_gzip")) continue;
            using var raw = new MemoryStream();
            await using var from = name == "file_gzip" ? new GZipStream(part.Body, CompressionMode.Decompress) : part.Body;
            var buf = new byte[81920];
            for (int n; (n = await from.ReadAsync(buf, ct)) > 0;) { raw.Write(buf, 0, n); if (raw.Length > Chunk) throw new ArgumentException("a chunk is too large"); }
            var data = raw.GetBuffer().AsMemory(0, (int)raw.Length);
            if (Convert.ToHexStringLower(SHA1.HashData(data.Span)) != sha) throw new ArgumentException("a chunk does not match its checksum");
            var sb = new StringBuilder();
            var parts = Math.Max(1, (data.Length + Row - 1) / Row);
            for (var i = 0; i < parts; i++)
            {
                var piece = data.Slice(i * Row, Math.Min(Row, data.Length - i * Row));
                sb.Append(JsonSerializer.Serialize(new { project, sha, part = i, parts, size = piece.Length, data = Convert.ToBase64String(piece.Span) }, Json.Relaxed)).Append('\n');
            }

            await _ch.Execute($"INSERT INTO {_ch.Db}.upload_chunks (project, sha, part, parts, size, data) FORMAT JSONEachRow\n{sb}", ct);
        }
    }

    private static bool Sha(string s) => s.Length == 40 && s.All(char.IsAsciiHexDigitLower);

    private async Task<string[]> Missing(string project, string[] chunks, CancellationToken ct)
    {
        var have = new HashSet<string>();
        foreach (var some in chunks.Distinct().Chunk(200))
            foreach (var r in await _ch.Query($"SELECT sha FROM {_ch.Db}.upload_chunks WHERE project = {{p:String}} AND sha IN ('{string.Join("','", some)}') GROUP BY sha HAVING uniqExact(part) = any(parts)", new Dictionary<string, object> { ["p"] = project }, ct)) have.Add(Str(r, "sha"));
        return [.. chunks.Where(x => !have.Contains(x)).Distinct()];
    }

    private async Task<string> Join(string project, string sha, string[] chunks, CancellationToken ct)
    {
        var path = Path.Combine(Path.GetTempPath(), $"upload-{Guid.NewGuid():N}");
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            await using var to = File.Create(path);
            foreach (var x in chunks)
                foreach (var r in await _ch.Query($"SELECT part, any(data) AS d FROM {_ch.Db}.upload_chunks WHERE project = {{p:String}} AND sha = {{x:String}} GROUP BY part ORDER BY part", new Dictionary<string, object> { ["p"] = project, ["x"] = x }, ct))
                {
                    var b = Convert.FromBase64String(Str(r, "d"));
                    hash.AppendData(b);
                    await to.WriteAsync(b, ct);
                    if (to.Length > MaxFile) throw new InvalidDataException("the file is larger than 2 GB");
                }

            return Convert.ToHexStringLower(hash.GetHashAndReset()) == sha ? path : throw new InvalidDataException("the file does not match its checksum");
        }
        catch { File.Delete(path); throw; }
    }

    /// <summary>Bir dosyayı birleştirip işler. Eksik parça varsa istemci onları gönderip yeniden sorar.</summary>
    private async Task<object> Assemble(string project, string sha, JsonElement x, Func<string, Task<object>> then, CancellationToken ct)
    {
        var chunks = Envelope.At(x, "chunks") is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray().Select(Envelope.Text).ToArray() : [];
        if (!Sha(sha) || chunks.Length > 1000 || !chunks.All(Sha)) throw new ArgumentException("invalid checksum");
        var missing = chunks.Length == 0 ? [] : await Missing(project, chunks, ct);
        if (chunks.Length == 0 || missing.Length > 0) return new { state = "not_found", missingChunks = missing };
        if (!await _heavy.WaitAsync(TimeSpan.FromSeconds(20), ct)) return new { state = "created", missingChunks = Array.Empty<string>() };
        try
        {
            var path = await Join(project, sha, chunks, ct);
            try { return await then(path); }
            finally { File.Delete(path); }
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or JsonException) { return new { state = "error", missingChunks = Array.Empty<string>(), detail = e.Message }; }
        finally { _heavy.Release(); }
    }

    /// <summary>Haritalar bir zip'te gelir. Her üretilmiş dosyanın haritası, dosyanın adı ve derleme kimliğiyle saklanır.</summary>
    private async Task<int> Bundle(string project, string service, string release, string path, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        // Zip'in önünde sekiz baytlık bir işaret vardır
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        var manifest = zip.GetEntry("manifest.json") ?? throw new InvalidDataException("the bundle has no manifest");
        if (manifest.Length > 64 << 20) throw new InvalidDataException("the manifest is too large");
        await using var ms = await manifest.OpenAsync(ct);
        using var m = await JsonDocument.ParseAsync(ms, cancellationToken: ct);
        if (release.Length == 0) release = Envelope.S(m.RootElement, "release");
        var e = new Ingest.LogEvent();
        Envelope.Release(e, release);
        var version = e.Version.Length > 0 ? e.Version : "build " + (Envelope.S(m.RootElement, "debug_id") is { Length: >= 8 } b ? b[..8] : Path.GetFileName(path)[^8..]);
        var files = new List<(string Entry, string Type, string Url, string Id, string Map)>();
        if (Envelope.At(m.RootElement, "files") is { ValueKind: JsonValueKind.Object } all)
            foreach (var f in all.EnumerateObject())
            {
                string H(string name) => Envelope.At(f.Value, "headers") is { ValueKind: JsonValueKind.Object } h ? h.EnumerateObject().Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(p => Envelope.Text(p.Value)).FirstOrDefault("") : "";
                files.Add((f.Name, Envelope.S(f.Value, "type"), Envelope.S(f.Value, "url"), Events.DebugId(H("debug-id")), H("sourcemap") is { Length: > 0 } s ? s : H("x-sourcemap")));
            }

        var n = 0;
        foreach (var map in files.Where(f => f.Type == "source_map").Take(SourceMaps.MaxFiles))
        {
            // Haritanın ait olduğu dosya: aynı kimliği taşıyan ya da haritayı gösteren
            var code = files.Find(f => f.Type == "minified_source" && (map.Id.Length > 0 ? f.Id == map.Id : f.Map.Length > 0 && map.Url.EndsWith("/" + f.Map.TrimStart('.', '/'), StringComparison.Ordinal)));
            if (zip.GetEntry(map.Entry) is not { } entry) continue;
            await using var body = await entry.OpenAsync(ct);
            await _maps.Add(project, service, version, SourceMaps.Name(code.Url is { Length: > 0 } u ? u : map.Url) + (map.Id.Length > 0 ? "#" + map.Id : ""), body, ct);
            n++;
        }

        return n;
    }

    private static async Task<JsonElement> Body(HttpContext c, CancellationToken ct)
    {
        try { using var d = await JsonDocument.ParseAsync(c.Request.Body, cancellationToken: ct); return d.RootElement.ValueKind == JsonValueKind.Object ? d.RootElement.Clone() : throw new ArgumentException("invalid body"); }
        catch (JsonException) { throw new ArgumentException("invalid body"); }
    }

    /// <summary>Servis: anahtar bir servise bağlıysa o, değilse komuttaki proje adı.</summary>
    private static (string Project, string Service) Place(HttpContext c, string slug)
    {
        var project = c.ProjectFor(Perm.Deploys);
        var bound = Guard.Key(c.Request) is { } key ? c.RequestServices.GetRequiredService<MetaStore>().Ingest(key)?.Service ?? "" : "";
        var service = bound.Length > 0 ? bound : AccessEndpoints.Text(slug, 200);
        c.Require(Perm.Deploys, project, service);
        return (project, service);
    }

    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/0").Need(Perm.Deploys);
        g.MapGet("/", (HttpContext c) => Results.Json(new { version = "0", auth = new { scopes = new[] { "project:releases" } }, user = (object?)null }));
        g.MapGet("/organizations/{org}/chunk-upload", (HttpContext c, string org) => Results.Json(new
        {
            url = $"{c.Request.Scheme}://{c.Request.Host}/api/0/organizations/{Uri.EscapeDataString(org)}/chunk-upload/",
            chunkSize = Chunk, chunksPerRequest = 2, maxFileSize = MaxFile, maxRequestSize = 2 * Chunk, concurrency = 2, hashAlgorithm = "sha1", compression = new[] { "gzip" },
            accept = new[] { "debug_files", "release_files", "artifact_bundles", "artifact_bundles_v2", "proguard" },
        }));
        g.MapPost("/organizations/{org}/chunk-upload", async (HttpContext c, Uploads u, CancellationToken ct) =>
        {
            if (c.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = 3L * Chunk;
            try { await u.Receive(c, c.ProjectFor(Perm.Deploys), ct); }
            catch (Exception e) when (e is InvalidDataException) { throw new ArgumentException("invalid upload: " + e.Message); }
            return Results.Json(Array.Empty<string>());
        });
        g.MapPost("/organizations/{org}/artifactbundle/assemble", async (HttpContext c, Uploads u, Activity log, CancellationToken ct) =>
        {
            var x = await Body(c, ct);
            var (project, service) = Place(c, Envelope.At(x, "projects") is { ValueKind: JsonValueKind.Array } p && p.GetArrayLength() > 0 ? Envelope.Text(p[0]) : "");
            if (service.Length == 0) throw new ArgumentException("service_required");
            var release = Envelope.S(x, "version");
            return Results.Json(await u.Assemble(project, Envelope.S(x, "checksum"), x, async path =>
            {
                var n = await u.Bundle(project, service, release, path, ct);
                if (n > 0) await log.Add(c, "sourcemap.create", $"{service} {release}".Trim());
                return new { state = "ok", missingChunks = Array.Empty<string>() };
            }, ct));
        });
        g.MapPost("/projects/{org}/{slug}/files/difs/assemble", async (HttpContext c, Uploads u, Activity log, CancellationToken ct) =>
        {
            var project = c.ProjectFor(Perm.Deploys);
            var to = new Dictionary<string, object>();
            foreach (var f in (await Body(c, ct)).EnumerateObject().Take(500))
            {
                var name = Envelope.S(f.Value, "name");
                object Known(IEnumerable<Symbols.File> all) => all.Select(d => new { id = "1", uuid = Shown(d.Id), debugId = Shown(d.Id), objectName = d.Name, cpuName = d.Arch.Length > 0 ? d.Arch : "any", sha1 = f.Name, data = d.Kind == "proguard" ? (object)new { features = new[] { "mapping" } } : new { type = "dbg", features = new[] { "debug" } } }).First();
                if (!Sha(f.Name)) throw new ArgumentException("invalid checksum");
                if (await u._symbols.Has(project, f.Name, ct)) { to[f.Name] = new { state = "ok", missingChunks = Array.Empty<string>(), dif = Known([new("", name, name.Contains("proguard/") ? "proguard" : "", "", 0, 0, "") { Id = Events.DebugId(Envelope.S(f.Value, "debug_id")) is { Length: 32 } i ? i : new string('0', 32) }]) }; continue; }
                to[f.Name] = await u.Assemble(project, f.Name, f.Value, async path =>
                {
                    var all = await u._symbols.Add(project, name, f.Name, path, ct);
                    await log.Add(c, "symbols.create", $"{all[0].Name} {all[0].Arch}".Trim());
                    return new { state = "ok", missingChunks = Array.Empty<string>(), dif = Known(all) };
                }, ct);
            }

            return Results.Json(to);
        });
        // Android eklentisi eşleme dosyasını yükledikten sonra bir sürüme bağlamak ister; kimlik yettiği için bir şey yapılmaz
        g.MapPost("/projects/{org}/{slug}/files/proguard-artifact-releases", () => Results.Json(new { }, statusCode: 201));
        g.MapPost("/organizations/{org}/releases", async (HttpContext c, CancellationToken ct) => { var v = Envelope.S(await Body(c, ct), "version"); return Results.Json(Release(v), statusCode: 201); });
        g.MapPut("/organizations/{org}/releases/{version}", (string version) => Results.Json(Release(version)));
        g.MapGet("/organizations/{org}/releases/{version}", (string version) => Results.Json(Release(version)));
        g.MapPost("/organizations/{org}/releases/{version}/deploys", async (HttpContext c, CancellationToken ct) => { var x = await Body(c, ct); return Results.Json(new { id = "1", environment = Envelope.S(x, "environment"), name = (string?)null, dateStarted = (string?)null, dateFinished = DateTime.UtcNow }, statusCode: 201); });
    }

    private static object Release(string version) => new { version, url = (string?)null, dateCreated = DateTime.UtcNow, dateReleased = (string?)null, lastEvent = (string?)null, newGroups = 0, projects = Array.Empty<object>() };
    private static string Shown(string id) => id.Length >= 32 ? new Guid(id[..32]).ToString() + (id.Length > 32 ? "-" + id[32..] : "") : id;
}
