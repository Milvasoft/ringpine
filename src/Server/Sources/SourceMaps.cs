using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using LogServer.Access;
using LogServer.Ingest;
using LogServer.Query;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Sources;

/// <summary>
/// Yüklenen source map'ler. Sıkıştırılmış parçalar veritabanında durur: bütün sunucu kopyaları görür, yedeğe girer.
/// Harita yalnızca bir stack okunurken açılır; log girişi bundan hiç etkilenmez.
/// </summary>
public sealed class SourceMaps(ClickHouse ch, MetaStore meta, Settings settings, ILogger<SourceMaps> log)
{
    /// <summary>Açılmış haritanın en büyük boyutu.</summary>
    public const int MaxFile = 64 << 20;
    public const int MaxFiles = 3000;
    private const int Part = 1 << 20, Remember = 5000;
    private const string Same = "project = {p:String} AND service = {s:String} AND version = {v:String}";

    private readonly ClickHouse _ch = ch;
    private readonly MetaStore _meta = meta;
    private readonly Settings _s = settings;
    private readonly ILogger<SourceMaps> _log = log;
    // Bir harita 64 MB'a kadar yer tutar; aynı anda en çok ikisi açılır
    private readonly SemaphoreSlim _heavy = new(2, 2);
    // Yüklemenin sırası ayrıdır: gövdesi yavaş gelen iki yükleme stack okuyanları bekletmesin
    private readonly SemaphoreSlim _upload = new(2, 2);
    internal TimeSpan BodyTime = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, Original?> _known = new();
    private readonly ConcurrentDictionary<string, DateTime> _used = new();

    private static Dictionary<string, object> Args(string project, string service, string version) => new() { ["p"] = project, ["s"] = service, ["v"] = version };

    public sealed record Release(string Project, string Service, string Version, long Files, long Bytes, long Stored, DateTime Created, DateTime? Used);

    public async Task<List<Release>> List(Scope scope, CancellationToken ct)
    {
        var a = new Dictionary<string, object>();
        var rows = await _ch.Query($"SELECT project, service, version, uniqExact(file) AS files, sumIf(size, part = 0) AS bytes, sum(stored) AS stored, max(m.created) AS last FROM {_ch.Db}.source_maps AS m FINAL WHERE {scope.Sql(a)} GROUP BY project, service, version ORDER BY last DESC LIMIT 1000", a, ct);
        var used = (await _meta.List("sourcemap", ct)).ToDictionary(x => x.Key, x => x.Value.GetDateTime().ToUniversalTime());
        return [.. rows.Select(r => new Release(Str(r, "project"), Str(r, "service"), Str(r, "version"), (long)Num(r, "files"), (long)Num(r, "bytes"), (long)Num(r, "stored"), Time(r, "last"), used.TryGetValue(Key(Str(r, "project"), Str(r, "service"), Str(r, "version")), out var u) ? u : null))];
    }

    private static string Key(string project, string service, string version) => $"{project}|{service}|{version}";

    /// <summary>Haritayı denetler, sıkıştırır ve yazar. Aynı ada ikinci yükleme öncekinin yerine geçer.</summary>
    public async Task<(long Size, bool First)> Add(string project, string service, string version, string file, Stream body, CancellationToken ct)
    {
        if (!await _upload.WaitAsync(TimeSpan.FromSeconds(30), ct)) throw new ArgumentException("sourcemap_busy");
        try
        {
            using var raw = new PooledWriter(1 << 20);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(BodyTime);
            try
            {
                while (true)
                {
                    var n = await body.ReadAsync(raw.GetMemory(65536), limit.Token);
                    if (n == 0) break;
                    raw.Advance(n);
                    if (raw.WrittenMemory.Length > MaxFile) throw new ArgumentException("sourcemap_large");
                }
            }
            catch (Exception e) when (e is InvalidDataException or InvalidOperationException) { throw new ArgumentException("sourcemap_invalid"); } // bozuk brotli ikincisini atar
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ArgumentException("sourcemap_busy"); }
            if (SourceMap.Check(raw.WrittenMemory) is { } wrong) throw new ArgumentException(wrong);
            var a = Args(project, service, version);
            a["f"] = file;
            var now = (await _ch.Query($"SELECT uniqExactIf(file, {Same} AND file != {{f:String}}) AS files, sum(stored) AS stored FROM {_ch.Db}.source_maps FINAL", a, ct))[0];
            if (Num(now, "files") >= MaxFiles) throw new ArgumentException("sourcemap_files");
            if (Num(now, "stored") >= _s.SourceMapMaxBytes) throw new ArgumentException("sourcemap_full");
            using var packed = new MemoryStream();
            await using (var z = new BrotliStream(packed, new BrotliCompressionOptions { Quality = 5 }, leaveOpen: true)) await z.WriteAsync(raw.WrittenMemory, ct);
            var text = Convert.ToBase64String(packed.GetBuffer(), 0, (int)packed.Length);
            var created = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture);
            var parts = (text.Length + Part - 1) / Part;
            for (var i = 0; i < parts; i++)
            {
                var data = text.Substring(i * Part, Math.Min(Part, text.Length - i * Part));
                var row = JsonSerializer.Serialize(new { project, service, version, file, part = i, parts, size = raw.WrittenMemory.Length, stored = data.Length, data, created }, Json.Relaxed);
                await _ch.Execute($"INSERT INTO {_ch.Db}.source_maps (project, service, version, file, part, parts, size, stored, data, created) FORMAT JSONEachRow\n{row}", ct);
            }

            return (raw.WrittenMemory.Length, Num(now, "files") == 0);
        }
        finally { _upload.Release(); }
    }

    public async Task Remove(string project, string service, string version, CancellationToken ct)
    {
        await _ch.Execute($"ALTER TABLE {_ch.Db}.source_maps DELETE WHERE {Same}", ct, "&mutations_sync=1", Args(project, service, version));
        await _meta.Put("sourcemap", Key(project, service, version), "null", ct, deleted: true);
    }

    /// <summary>Uzun süredir ne yüklenen ne kullanılan sürümleri siler.</summary>
    public async Task Expire(CancellationToken ct)
    {
        var limit = DateTime.UtcNow.AddDays(-_s.SourceMapDays);
        // Ekrandaki liste en yeni 1000 sürümle sınırlıdır; silinecekler eskiden yeniye ayrıca aranır
        foreach (var r in await _ch.Query($"SELECT project, service, version, max(m.created) AS last FROM {_ch.Db}.source_maps AS m WHERE part = 0 GROUP BY project, service, version HAVING last < {{limit:DateTime64(3, 'UTC')}} ORDER BY last LIMIT 10000", new Dictionary<string, object> { ["limit"] = limit }, ct))
        {
            var (project, service, version) = (Str(r, "project"), Str(r, "service"), Str(r, "version"));
            if (await _meta.Get("sourcemap", Key(project, service, version), ct) is { ValueKind: JsonValueKind.String } u && u.GetDateTime().ToUniversalTime() >= limit) continue;
            await Remove(project, service, version, ct);
            _log.LogInformation("Removed the source maps of {Service} {Version}: not used for {Days} days", service, version, _s.SourceMapDays);
        }
    }

    /// <summary>Haritası yüklenmiş sürümler, yeniden eskiye.</summary>
    public async Task<List<string>> Versions(string project, string service, CancellationToken ct) =>
        [.. (await _ch.Query($"SELECT version, max(m.created) AS last FROM {_ch.Db}.source_maps AS m WHERE project = {{p:String}} AND service = {{s:String}} AND part = 0 GROUP BY version ORDER BY last DESC LIMIT 50", new Dictionary<string, object> { ["p"] = project, ["s"] = service }, ct)).Select(r => Str(r, "version"))];

    /// <summary>Üretilmiş dosyadaki yerlerin özgün karşılıkları. Harita yoksa hepsi null; ilk değer bu sürüme harita yüklenmiş mi.</summary>
    /// <param name="ids">Dosyaların derleme kimlikleri. Kimliği bilinen dosyanın haritası sürüm ve servis adı tutmasa da bulunur.</param>
    public async Task<(bool Any, Original?[] Found)> Resolve(string project, string service, string version, IReadOnlyList<(string File, int Line, int Column)> at, CancellationToken ct, Dictionary<string, string>? ids = null)
    {
        var found = new Original?[at.Count];
        var exact = ids is { Count: > 0 } && at.Count > 0 ? await ById(project, ids, ct) : [];
        if (version.Length == 0 && exact.Count == 0 || at.Count == 0) return (false, found);
        var home = (Service: service, Version: version);
        var a = Args(project, service, version);
        var files = (await _ch.Query($"SELECT file, toString(max(m.created)) AS made FROM {_ch.Db}.source_maps AS m WHERE {Same} AND part = 0 GROUP BY file", a, ct)).ToDictionary(r => Str(r, "file"), r => Str(r, "made"));
        if (files.Count == 0 && exact.Count == 0) return (false, found);
        var touched = new HashSet<string>();
        foreach (var g in at.Select((x, i) => (x.File, x.Line, x.Column, i)).GroupBy(x => x.File).Take(20))
        {
            string file, made;
            if (exact.TryGetValue(g.Key, out var own)) (service, version, file, made) = own;
            else if (Match(files.Keys, g.Key, files) is { } name) (service, version, file, made) = (home.Service, home.Version, name, files[name]);
            else continue;
            string Id(int line, int column) => $"{project}|{service}|{version}|{file}|{made}|{line}:{column}";
            touched.Add(Key(project, service, version));
            var missing = g.Where(x => !_known.TryGetValue(Id(x.Line, x.Column), out found[x.i])).ToList();
            if (missing.Count == 0) continue;
            // Harita açılamıyorsa stack olduğu gibi gösterilir; okuyan bekletilmez
            if (!await _heavy.WaitAsync(TimeSpan.FromSeconds(10), ct)) break;
            try
            {
                a["s"] = service; a["v"] = version; a["f"] = file; a["made"] = made;
                var parts = await _ch.Query($"SELECT parts, data FROM {_ch.Db}.source_maps FINAL WHERE {Same} AND file = {{f:String}} AND created = {{made:DateTime64(3, 'UTC')}} ORDER BY part", a, ct);
                if (parts.Count == 0 || parts.Count != (int)Num(parts[0], "parts")) continue; // yükleme sürüyor
                using var raw = new PooledWriter(1 << 20);
                var text = new StringBuilder();
                foreach (var p in parts) text.Append(p.GetProperty("data").GetString());
                await using (var z = new BrotliStream(new MemoryStream(Convert.FromBase64String(text.ToString())), CompressionMode.Decompress))
                    while (await z.ReadAsync(raw.GetMemory(65536), ct) is > 0 and var n && raw.WrittenMemory.Length <= MaxFile) raw.Advance(n);
                var r = SourceMap.Find(raw.WrittenMemory, [.. missing.Select(x => (x.Line, x.Column))]);
                if (_known.Count > Remember) _known.Clear();
                for (var i = 0; i < r.Length; i++) _known[Id(missing[i].Line, missing[i].Column)] = found[missing[i].i] = r[i];
            }
            catch (Exception e) when (e is FormatException or InvalidDataException or InvalidOperationException) { _log.LogWarning("The source map of {File} cannot be read: {Error}", file, e.Message); }
            finally { _heavy.Release(); }
        }

        if (found.Any(x => x is not null)) foreach (var key in touched) await Touch(key, ct);
        return (true, found);
    }

    private async Task<Dictionary<string, (string Service, string Version, string File, string Made)>> ById(string project, Dictionary<string, string> ids, CancellationToken ct)
    {
        var want = ids.Values.Distinct().Take(40).ToArray();
        var a = new Dictionary<string, object>(want.Select((w, i) => KeyValuePair.Create($"i{i}", (object)w))) { ["p"] = project };
        var rows = await _ch.Query($"SELECT splitByChar('#', file)[-1] AS id, argMax((service, version, file), m.created) AS f, toString(max(m.created)) AS made FROM {_ch.Db}.source_maps AS m WHERE project = {{p:String}} AND part = 0 AND position(file, '#') > 0 AND id IN ({string.Join(',', want.Select((_, i) => $"{{i{i}:String}}"))}) GROUP BY id", a, ct);
        var known = rows.ToDictionary(r => Str(r, "id"), r => { var f = r.GetProperty("f"); return (f[0].GetString()!, f[1].GetString()!, f[2].GetString()!, Str(r, "made")); });
        return ids.Where(x => known.ContainsKey(x.Value)).ToDictionary(x => x.Key, x => known[x.Value]);
    }

    /// <summary>Son kullanım günde iki kezden sık yazılmaz.</summary>
    private async Task Touch(string key, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (_used.TryGetValue(key, out var last) && now - last < TimeSpan.FromHours(12)) return;
        if (_used.Count > 5000) _used.Clear();
        _used[key] = now;
        await _meta.Put("sourcemap", key, JsonSerializer.Serialize(now), ct);
    }

    /// <summary>Yüklenen ad: adres, baştaki "./", "~/" ve sondaki ".map" atılır.</summary>
    internal static string Name(string file)
    {
        file = Bare(file.Trim());
        if (file.EndsWith(".map", StringComparison.OrdinalIgnoreCase)) file = file[..^4];
        return file.Length is > 0 and <= 500 && !file.Any(char.IsControl) ? file : throw new ArgumentException("sourcemap_file");
    }

    private static string Bare(string file)
    {
        file = file.Replace('\\', '/');
        if (file.IndexOf("://", StringComparison.Ordinal) is > 0 and var i) { var rest = file[(i + 3)..]; file = rest.IndexOf('/') is >= 0 and var j ? rest[j..] : rest; }
        if (file.IndexOfAny(['?', '#']) is > 0 and var q) file = file[..q];
        while (file.StartsWith("./", StringComparison.Ordinal) || file.StartsWith("~/", StringComparison.Ordinal)) file = file[2..];
        return file.TrimStart('/');
    }

    /// <summary>
    /// Stack'teki dosyaya uyan harita: yolun sonu yüklenen adla aynı olan (en uzunu). Hiçbiri uymuyorsa ve aynı dosya adını taşıyan
    /// tek harita varsa o; CI "dist/assets/a.js" yüklerken sitede "/assets/a.js" yazar.
    /// </summary>
    internal static string? Match(IEnumerable<string> names, string file, Dictionary<string, string>? made = null)
    {
        // Aynı sürüm iki kez derlenmiş olabilir; kimliği bilinmiyorsa en son yüklenen
        if (made is not null && names.Any(n => n.Contains('#')))
        {
            var last = names.GroupBy(n => n.Split('#')[0]).ToDictionary(g => g.Key, g => g.MaxBy(n => made[n])!);
            return Match(last.Keys, file) is { } hit ? last[hit] : null;
        }

        file = Bare(file);
        if (file.Length == 0) return null;
        var all = names as ICollection<string> ?? [.. names];
        var best = all.Where(n => file.Length == n.Length ? file == n : file.EndsWith("/" + n, StringComparison.Ordinal)).MaxBy(n => n.Length);
        if (best is not null) return best;
        var bare = file[(file.LastIndexOf('/') + 1)..];
        var same = all.Where(n => n[(n.LastIndexOf('/') + 1)..] == bare).Take(2).ToList();
        return same.Count == 1 ? same[0] : null;
    }

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/sourcemaps", async (HttpContext c, SourceMaps x, Settings s, CancellationToken ct) => Results.Json(new
        {
            days = s.SourceMapDays, max = s.SourceMapMaxBytes,
            releases = (await x.List(c.Items["project"] is string p ? c.Actor().Scope(Perm.Deploys).Within(p) : c.Actor().Scope(Perm.Deploys), ct)).Select(r => new { project = Project.Shown(r.Project), r.Service, r.Version, r.Files, r.Bytes, r.Stored, r.Created, r.Used }),
        })).Need(Perm.Deploys).Need(Perm.Logs); // log gönderen anahtar tarayıcı kodunda açıkta olabilir: yalnızca yükler, göremez ve silemez
        // Gövde haritanın kendisidir; "Content-Encoding: gzip" ile sıkıştırılmış da gelebilir
        app.MapPost("/api/sourcemaps", async (HttpContext c, SourceMaps x, Activity log, string? service, string? version, string? file, CancellationToken ct) =>
        {
            var s = AccessEndpoints.Required(AccessEndpoints.Text(service, 200), "service_required");
            var v = AccessEndpoints.Required(AccessEndpoints.Text(version, 200), "version_required");
            var name = Name(file ?? "");
            var project = c.ProjectFor(Perm.Deploys);
            c.Require(Perm.Deploys, project, s);
            if (c.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = MaxFile + 1;
            Stream body = c.Request.Headers.ContentEncoding.ToString().ToLowerInvariant() switch
            {
                "" or "identity" => c.Request.Body,
                "gzip" => new GZipStream(c.Request.Body, CompressionMode.Decompress),
                "br" => new BrotliStream(c.Request.Body, CompressionMode.Decompress),
                _ => throw new ArgumentException("unsupported content encoding: use gzip or br"),
            };
            var (bytes, first) = await x.Add(project, s, v, name, body, ct);
            if (first) await log.Add(c, "sourcemap.create", $"{s} {v}"); // yüzlerce dosya geçmişi doldurmasın
            return Results.Json(new { project = Project.Shown(project), service = s, version = v, file = name, bytes }, statusCode: 201);
        }).Need(Perm.Deploys);
        app.MapDelete("/api/sourcemaps", async (HttpContext c, SourceMaps x, Activity log, string service, string version, CancellationToken ct) =>
        {
            var project = c.ProjectFor(Perm.Deploys);
            c.Require(Perm.Deploys, project, service);
            await x.Remove(project, service, version, ct);
            await log.Add(c, "sourcemap.delete", $"{service} {version}");
            return Results.NoContent();
        }).Need(Perm.Deploys).Need(Perm.Logs);
    }
}

/// <summary>Bu klasördeki zamanlı temizlik. Kira sayesinde bir anda tek sunucu yapar.</summary>
public sealed class SourcesJanitor(SourceMaps maps, Sentry.Symbols symbols, MetaStore meta, Bootstrap boot, ILogger<SourcesJanitor> log) : BackgroundService
{
    private readonly SourceMaps _maps = maps;
    private readonly Sentry.Symbols _symbols = symbols;
    private readonly MetaStore _meta = meta;
    private readonly Bootstrap _boot = boot;
    private readonly ILogger<SourcesJanitor> _log = log;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            await _boot.SchemaReady.WaitAsync(stop);
            while (true)
            {
                await Task.Delay(TimeSpan.FromMinutes(20), stop);
                try { if (_boot.Works && !_meta.Paused && await _meta.Lease("sources", TimeSpan.FromMinutes(45), stop)) { await _maps.Expire(stop); await _symbols.Expire(stop); } }
                catch (Exception e) when (!stop.IsCancellationRequested && e is ClickHouseException or HttpRequestException or TaskCanceledException or JsonException) { _log.LogWarning("Old source maps were not removed, will retry: {Error}", e.Message.Split('\n')[0]); }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }
}
