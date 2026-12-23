using System.Text.Json;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using LogServer.Access;
using LogServer.Alerts;
using LogServer.Ingest;
using LogServer.Query;

namespace LogServer.Storage;

/// <summary>Yedeğin içindeki kısa bilgi dosyası. En son yazılır; bu dosyası olmayan yedek yarım kalmıştır.</summary>
/// <param name="Base">Artımlı yedekte dayandığı yedek; tam yedekte boş.</param>
public sealed record BackupInfo(string Name, string Base, DateTime Created, double Bytes, double Seconds, string Version, string By, string Db);

/// <param name="Hour">Her gün bu saatte (UTC).</param>
/// <param name="Keep">En son kaç yedek kalsın; artımlı yedeğin dayandıkları ayrıca kalır.</param>
/// <param name="FullEvery">Kaç yedekte bir tam alınsın; 1: hep tam.</param>
public sealed record BackupPlan(bool Enabled = false, int Hour = 2, int Keep = 14, int FullEvery = 7);

/// <summary>Yedeklerin durduğu yer. Liste her zaman yerin kendisinden okunur; veritabanı tamamen kaybolsa da yedekler görünür.</summary>
public abstract class BackupStore
{
    public const string InfoFile = "backup-info.json";
    public abstract string Where { get; }
    /// <summary>ClickHouse'un BACKUP/RESTORE komutundaki adres. Sır içerebilir, günlüğe yazılmaz.</summary>
    public abstract string Sql(string name);
    public abstract Task<List<BackupInfo>> List(CancellationToken ct);
    public abstract Task Put(BackupInfo b, CancellationToken ct);
    public abstract Task Delete(string name, CancellationToken ct);

    public static BackupStore? From(Settings s) => s.BackupS3Url.Length > 0 ? new S3Store(s) : s.BackupDir.Length > 0 ? new DiskStore(s.BackupDir) : null;
    protected static string Q(string v) => "'" + v.Replace("\\", "\\\\").Replace("'", "\\'") + "'";
}

/// <summary>ClickHouse'ta "backups" adlı disk; aynı klasör bu sunucuya da bağlıdır.</summary>
public sealed class DiskStore(string dir) : BackupStore
{
    // Alt klasörü ClickHouse kendi oluşturur, böylece izinleri de onun ayarından gelir
    private const string Sub = "data";
    private readonly string _dir = Path.Combine(dir, Sub);
    public override string Where => dir;
    public override string Sql(string name) => $"Disk('backups', {Q(Sub + "/" + name)})";

    public override async Task<List<BackupInfo>> List(CancellationToken ct)
    {
        var l = new List<BackupInfo>();
        if (Directory.Exists(_dir)) foreach (var d in Directory.GetDirectories(_dir)) if (Path.Combine(d, InfoFile) is var f && File.Exists(f)) l.Add(JsonSerializer.Deserialize<BackupInfo>(await File.ReadAllTextAsync(f, ct))!);
        return [.. l.OrderByDescending(b => b.Created)];
    }

    public override Task Put(BackupInfo b, CancellationToken ct) => File.WriteAllTextAsync(Path.Combine(_dir, b.Name, InfoFile), JsonSerializer.Serialize(b), ct);
    public override Task Delete(string name, CancellationToken ct)
    {
        var d = Path.Combine(_dir, name);
        if (File.Exists(Path.Combine(d, InfoFile))) File.Delete(Path.Combine(d, InfoFile)); // yarıda kalırsa bozuk yedek listede görünmez
        if (Directory.Exists(d)) Directory.Delete(d, recursive: true);
        return Task.CompletedTask;
    }
}

/// <summary>S3 uyumlu depo. Veriyi ClickHouse taşır; bu sınıf yalnızca listeler, bilgi dosyasını yazar ve siler.</summary>
public sealed class S3Store : BackupStore
{
    private readonly AmazonS3Client _s3;
    private readonly string _bucket, _prefix, _url, _key, _secret;

    /// <param name="s">BACKUP_S3_URL: https://sunucu/kova[/klasör]</param>
    public S3Store(Settings s)
    {
        if (!Uri.TryCreate(s.BackupS3Url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || u.AbsolutePath.Trim('/').Length == 0) throw new InvalidOperationException($"{Settings.Prefix}BACKUP_S3_URL must look like https://s3.example.com/bucket/folder");
        var path = u.AbsolutePath.Trim('/').Split('/', 2);
        (_bucket, _prefix) = (path[0], path.Length > 1 ? path[1].TrimEnd('/') + "/" : "");
        (_url, _key, _secret) = ($"{u.Scheme}://{u.Authority}/{_bucket}/{_prefix}", s.BackupS3Key, s.BackupS3Secret);
        _s3 = new(new BasicAWSCredentials(_key, _secret), new AmazonS3Config { ServiceURL = $"{u.Scheme}://{u.Authority}", ForcePathStyle = true, AuthenticationRegion = s.BackupS3Region, RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED, ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED, Timeout = TimeSpan.FromSeconds(30), MaxErrorRetry = 2 });
    }

    public override string Where => _url;
    public override string Sql(string name) => $"S3({Q(_url + name)}, {Q(_key)}, {Q(_secret)})";

    public override async Task<List<BackupInfo>> List(CancellationToken ct)
    {
        var names = new List<string>();
        var q = new ListObjectsV2Request { BucketName = _bucket, Prefix = _prefix, Delimiter = "/" };
        while (true)
        {
            var r = await _s3.ListObjectsV2Async(q, ct);
            names.AddRange((r.CommonPrefixes ?? []).Select(p => p[_prefix.Length..].TrimEnd('/')));
            if (r.IsTruncated != true) break;
            q.ContinuationToken = r.NextContinuationToken;
        }

        var infos = await Task.WhenAll(names.Select(async n =>
        {
            try
            {
                using var o = await _s3.GetObjectAsync(_bucket, _prefix + n + "/" + InfoFile, ct);
                using var t = new StreamReader(o.ResponseStream);
                return JsonSerializer.Deserialize<BackupInfo>(await t.ReadToEndAsync(ct));
            }
            catch (AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound) { return null; }
        }));
        return [.. infos.OfType<BackupInfo>().OrderByDescending(b => b.Created)];
    }

    public override Task Put(BackupInfo b, CancellationToken ct) => _s3.PutObjectAsync(new PutObjectRequest { BucketName = _bucket, Key = _prefix + b.Name + "/" + InfoFile, ContentBody = JsonSerializer.Serialize(b), ContentType = "application/json" }, ct);

    public override async Task Delete(string name, CancellationToken ct)
    {
        await _s3.DeleteObjectAsync(_bucket, _prefix + name + "/" + InfoFile, ct);
        while (true)
        {
            var r = await _s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = _bucket, Prefix = _prefix + name + "/" }, ct);
            if (r.S3Objects is not { Count: > 0 } all) return;
            // Toplu silme bazı S3 uyumlu depolarda yoktur; tek tek ama aynı anda silinir
            await Parallel.ForEachAsync(all, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = ct }, async (o, c) => await _s3.DeleteObjectAsync(_bucket, o.Key, c));
        }
    }
}

/// <summary>Zamanlanmış ve elle yedek, geri yükleme. Aynı anda tek iş yürür.</summary>
public sealed class Backups(ClickHouse ch, MetaStore meta, Settings settings, IServiceProvider services, ILogger<Backups> log) : BackgroundService
{
    /// <param name="Kind">backup ya da restore</param>
    /// <param name="Status">running, done ya da failed</param>
    public sealed record Job(string Kind, string Name, string Status, DateTime Started, DateTime? Finished = null, string Error = "");

    private readonly ClickHouse _ch = ch;
    private readonly MetaStore _meta = meta;
    private readonly Settings _s = settings;
    private readonly IServiceProvider _services = services;
    private readonly ILogger<Backups> _log = log;
    private readonly SemaphoreSlim _one = new(1);
    private DateTime _retry;

    public BackupStore? Store { get; } = BackupStore.From(settings);
    /// <summary>Bu sunucudaki son iş. Geri yükleme sırasında veritabanına yazılamadığı için bellekte de durur.</summary>
    public Job? Last { get; private set; }

    public async Task<BackupPlan> Plan(CancellationToken ct) => await _meta.Get("setting", "backup", ct) is { } v ? v.Deserialize<BackupPlan>()! : new();
    public async Task<Job?> Current(CancellationToken ct) => Last is { Status: "running" } ? Last : await _meta.Get("job", "backup", ct) is { } v ? v.Deserialize<Job>() : Last;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (Store is null) return;
        var boot = _services.GetRequiredService<Bootstrap>();
        try
        {
            await boot.SchemaReady.WaitAsync(stop);
            while (true)
            {
                try
                {
                    if (boot.Works && DateTime.UtcNow >= _retry && await Plan(stop) is { Enabled: true } p && await _meta.Lease("backup", TimeSpan.FromMinutes(3), stop) && await Due(p, stop))
                    {
                        _retry = DateTime.UtcNow.AddHours(1);
                        await Create(p, "schedule", stop);
                        _retry = default;
                    }
                }
                catch (Exception e) when (!stop.IsCancellationRequested && e is ArgumentException or ClickHouseException or HttpRequestException or TaskCanceledException or AmazonServiceException or AmazonClientException or IOException or UnauthorizedAccessException or JsonException)
                {
                    _log.LogWarning("Backup check failed, will retry: {Error}", Clean(e.Message));
                }

                await Task.Delay(TimeSpan.FromSeconds(_s.JanitorSeconds * 2), stop);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task<bool> Due(BackupPlan p, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var at = now.Date.AddHours(p.Hour);
        if (at > now) at = at.AddDays(-1);
        return !(await Store!.List(ct)).Any(b => b.Created >= at);
    }

    /// <summary>Yedeği alır, eskileri siler. Başarısızlık bildirim olur ve yukarı fırlatılır.</summary>
    public async Task<BackupInfo> Create(BackupPlan p, string by, CancellationToken ct)
    {
        if (!await _one.WaitAsync(0, ct)) throw new ArgumentException("backup_busy");
        var name = $"{Settings.Brand.ToLowerInvariant()}-{DateTime.UtcNow:yyyyMMdd-HHmmss}";
        var job = new Job("backup", name, "running", DateTime.UtcNow);
        try
        {
            await Note(job);
            var all = await Store!.List(ct);
            // Zincir bir sonraki tam yedeğe kadar uzar; zincirdeki tek bozuk dosya sonrakileri de bozacağı için sınırlıdır
            var chain = 0;
            for (var b = all.FirstOrDefault(); b is not null && b.Base.Length > 0; b = all.FirstOrDefault(x => x.Name == b.Base)) chain++;
            var from = all.Count > 0 && chain + 1 < p.FullEvery ? all[0].Name : "";
            var bytes = await Run($"BACKUP DATABASE {_ch.Db} TO {Store.Sql(name)}", from.Length > 0 ? $"base_backup = {Store.Sql(from)}" : "", ct);
            var info = new BackupInfo(name, from, DateTime.UtcNow, bytes, (DateTime.UtcNow - job.Started).TotalSeconds, typeof(Settings).Assembly.GetName().Version!.ToString(3), by, _ch.Db);
            await Store.Put(info, ct);
            await Prune(p.Keep, ct);
            _log.LogInformation("Backup {Name} is ready ({Mb} MB)", name, (long)(bytes / 1048576));
            await Note(job with { Status = "done", Finished = DateTime.UtcNow });
            return info;
        }
        catch (Exception e) when (e is not ArgumentException)
        {
            var why = Clean(e.Message);
            _log.LogError("Backup failed: {Error}", why);
            await Note(job with { Status = "failed", Finished = DateTime.UtcNow, Error = why });
            await _services.GetRequiredService<AlertWorker>().Trouble("backup", why);
            throw;
        }
        finally { _one.Release(); }
    }

    /// <summary>Hata metninde depo anahtarı geçerse gizler.</summary>
    private string Clean(string v) { v = v.Split('\n')[0]; foreach (var x in new[] { _s.BackupS3Secret, _s.BackupS3Key }) if (x.Length > 0) v = v.Replace(x, "***"); return v.Length > 300 ? v[..300] : v; }

    private async Task Note(Job j)
    {
        Last = j;
        try { await _meta.Put("job", "backup", JsonSerializer.Serialize(j)); }
        catch (Exception e) when (e is ClickHouseException or HttpRequestException or TaskCanceledException) { /* geri yüklemede tablo yoktur; bellekteki kayıt yeter */ }
    }

    private async Task Prune(int keep, CancellationToken ct)
    {
        var all = await Store!.List(ct);
        var needed = new HashSet<string>();
        foreach (var b in all.Take(Math.Max(1, keep))) for (var x = b; x is not null && needed.Add(x.Name); x = all.FirstOrDefault(y => y.Name == x.Base)) { }
        foreach (var b in all.Where(b => !needed.Contains(b.Name))) { _log.LogInformation("Removing old backup {Name}", b.Name); await Store.Delete(b.Name, ct); }
    }

    public async Task Remove(string name, CancellationToken ct)
    {
        var all = await Store!.List(ct);
        if (all.All(b => b.Name != name)) throw new KeyNotFoundException();
        if (all.Any(b => b.Base == name)) throw new ArgumentException("backup_needed");
        await Store.Delete(name, ct);
    }

    /// <summary>Komutu arka planda başlatır ve bitene kadar izler. Kopyalanan bayt sayısını döndürür.</summary>
    private async Task<double> Run(string sql, string settings, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N");
        await _ch.Execute($"{sql} SETTINGS id = '{id}'{(settings.Length > 0 ? ", " + settings : "")} ASYNC", ct);
        while (true)
        {
            await Task.Delay(500, ct);
            var r = (await _ch.Query("SELECT toString(status) AS s, error AS e, compressed_size AS b FROM system.backups WHERE id = {id:String}", new Dictionary<string, object> { ["id"] = id }, ct)).FirstOrDefault();
            if (r.ValueKind != JsonValueKind.Object) throw new ClickHouseException(0, "the database lost track of the job (was it restarted?)");
            var status = LogQueries.Str(r, "s");
            if (status is "BACKUP_CREATED" or "RESTORED") return LogQueries.Num(r, "b");
            if (status.Contains("FAILED", StringComparison.Ordinal) || status.Contains("CANCELLED", StringComparison.Ordinal)) throw new ClickHouseException(0, LogQueries.Str(r, "e"));
        }
    }

    /// <summary>
    /// Bütün veriyi yedekteki haliyle değiştirir. Yedek önce yan bir veritabanına açılır; o bozuksa şu anki veriye hiç dokunulmaz.
    /// Sonra tablolar yer değiştirir. Şu anki veri silinmez, "_before_restore" veritabanında kalır. Yer değiştirme sırasında gelen loglar disk kuyruğunda bekler.
    /// </summary>
    public async Task Restore(string name, bool live, CancellationToken ct)
    {
        if (!await _one.WaitAsync(0, ct)) throw new ArgumentException("backup_busy");
        var job = new Job("restore", name, "running", DateTime.UtcNow);
        string db = _ch.Db, old = db + "_before_restore", side = db + "_restoring";
        try
        {
            if (Store is null) throw new ArgumentException("backup_off");
            var info = (await Store.List(ct)).FirstOrDefault(b => b.Name == name) ?? throw new KeyNotFoundException();
            Last = job;
            _log.LogWarning("Restoring {Name}; the current data will be kept in {Db}", name, old);
            await _ch.Execute($"DROP DATABASE IF EXISTS {side} SYNC", ct);
            await _ch.Execute($"CREATE DATABASE {side}", ct);
            await Run($"RESTORE DATABASE {info.Db} AS {side} FROM {Store.Sql(name)}", "create_database = 'if-not-exists'", ct);
            // Görünümler yeniden kurulur; yedektekiler eski ada bakıyor olabilir
            var next = await Tables(side, ct);
            if (next.All(t => t.Name != "meta")) throw new ClickHouseException(0, "the backup has no settings table; it is not a backup of this product");
            foreach (var v in next.Where(t => t.View)) await _ch.Execute($"DROP TABLE {side}.{v.Name} SYNC", ct);

            await _ch.Execute($"CREATE DATABASE IF NOT EXISTS {db}", ct);
            var now = await Tables(db, ct);
            if (live)
            {
                // Bütün sunucular yazmayı bıraksın; işareti en geç beş saniyede bir okurlar
                await _meta.Put("setting", "pause", JsonSerializer.Serialize(DateTime.UtcNow.AddMinutes(2)), ct);
                await _meta.Refresh(ct);
                await Task.Delay(8000, ct);
            }

            await _ch.Execute($"DROP DATABASE IF EXISTS {old} SYNC", ct);
            await _ch.Execute($"CREATE DATABASE {old}", ct);
            foreach (var v in now.Where(t => t.View)) await _ch.Execute($"DROP TABLE {db}.{v.Name} SYNC", ct);
            await _ch.Execute("RENAME TABLE " + string.Join(", ", now.Where(t => !t.View).Select(t => $"{db}.{t.Name} TO {old}.{t.Name}").Concat(next.Where(t => !t.View).Select(t => $"{side}.{t.Name} TO {db}.{t.Name}"))), ct);
            await Schema.Apply(_ch, _s, ct); // eski sürümün yedeği de güncel tablolara gelir
            await _meta.Refresh(ct);
            if (now.Count == 0) await _ch.Execute($"DROP DATABASE IF EXISTS {old} SYNC", ct);
            _log.LogInformation("Restored {Name}", name);
            await Note(job with { Status = "done", Finished = DateTime.UtcNow });
        }
        catch (Exception e) when (e is not (ArgumentException or KeyNotFoundException))
        {
            _log.LogError("Restore failed: {Error}", Clean(e.Message));
            await Note(job with { Status = "failed", Finished = DateTime.UtcNow, Error = Clean(e.Message) });
            throw;
        }
        finally
        {
            try { await _ch.Execute($"DROP DATABASE IF EXISTS {side} SYNC", CancellationToken.None); } catch (Exception e) when (e is ClickHouseException or HttpRequestException or TaskCanceledException) { _log.LogWarning("Could not remove {Db}: {Error}", side, e.Message.Split('\n')[0]); }
            _one.Release();
        }
    }

    private async Task<List<(string Name, bool View)>> Tables(string db, CancellationToken ct) =>
        (await _ch.Query("SELECT name AS t, engine AS e FROM system.tables WHERE database = {db:String}", new Dictionary<string, object> { ["db"] = db }, ct)).Select(r => (LogQueries.Str(r, "t"), LogQueries.Str(r, "e") == "MaterializedView")).ToList();

    /// <summary>Komut satırından: --backups, --backup, --restore ad|latest. Sunucu çalışmıyorken de kullanılır.</summary>
    public async Task<int> Cli(string[] args)
    {
        if (Store is null) { Console.Error.WriteLine($"No backup place is set. Use {Settings.Prefix}BACKUP_S3_URL or {Settings.Prefix}BACKUP_DIR."); return 2; }
        try
        {
            if (args is ["--backup"]) { await Schema.Apply(_ch, _s, default); await _meta.Refresh(default); var b = await Create(await Plan(default), "command line", default); Console.WriteLine(b.Name); return 0; }
            var all = await Store.List(default);
            if (args is ["--backups"]) { foreach (var b in all) Console.WriteLine($"{b.Name}  {b.Created:yyyy-MM-dd HH:mm} UTC  {b.Bytes / 1048576:0.0} MB  {(b.Base.Length > 0 ? "changes since " + b.Base : "full")}"); return 0; }
            if (args is ["--restore", var name]) { name = name == "latest" ? all.FirstOrDefault()?.Name ?? throw new KeyNotFoundException() : name; await Restore(name, live: false, default); Console.WriteLine($"Restored {name}. The previous data is kept in the database {_ch.Db}_before_restore."); return 0; }
            Console.Error.WriteLine("Usage: --backups | --backup | --restore <name|latest>");
            return 2;
        }
        catch (KeyNotFoundException) { Console.Error.WriteLine("No such backup. See --backups."); return 1; }
        catch (Exception e) when (e is ClickHouseException or HttpRequestException or AmazonServiceException or AmazonClientException or IOException or UnauthorizedAccessException) { Console.Error.WriteLine(Clean(e.Message)); return 1; }
    }

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api/backups").Need(Perm.Settings);
        api.MapGet("", async (Backups b, MetaStore m, ClickHouse ch, CancellationToken ct) =>
        {
            if (b.Store is null) return Results.Json(new { configured = false });
            List<BackupInfo> all = [];
            var error = "";
            try { all = await b.Store.List(ct); } catch (Exception e) when (e is AmazonServiceException or AmazonClientException or IOException or UnauthorizedAccessException or HttpRequestException) { error = b.Clean(e.Message); }
            var kept = (await ch.Query("SELECT sum(bytes_on_disk) AS b FROM system.parts WHERE database = {d:String}", new Dictionary<string, object> { ["d"] = ch.Db + "_before_restore" }, ct))[0];
            return Results.Json(new { configured = true, where = b.Store.Where, plan = await b.Plan(ct), job = await b.Current(ct), error, items = all, previousBytes = LogQueries.Num(kept, "b") });
        });
        api.MapPut("/plan", async (HttpContext c, MetaStore m, Activity log, BackupPlan p, CancellationToken ct) =>
        {
            if (p.Hour is < 0 or > 23 || p.Keep is < 1 or > 1000 || p.FullEvery is < 1 or > 60) throw new ArgumentException("plan_invalid");
            await m.Put("setting", "backup", JsonSerializer.Serialize(p), ct);
            await log.Add(c, "settings.backup", p.Enabled ? $"{p.Hour}:00 UTC" : "off");
            return Results.NoContent();
        });
        api.MapPost("", async (HttpContext c, Backups b, Activity log, CancellationToken ct) =>
        {
            if (b.Store is null) throw new ArgumentException("backup_off");
            if (b.Last is { Status: "running" }) throw new ArgumentException("backup_busy");
            var plan = await b.Plan(ct);
            var by = c.Actor().Name;
            _ = Task.Run(async () => { try { await b.Create(plan, by, CancellationToken.None); } catch (Exception) { /* sonucu iş kaydında ve bildirimde */ } }, CancellationToken.None);
            await log.Add(c, "backup.create", "");
            return Results.StatusCode(202);
        });
        api.MapDelete("/{name}", async (HttpContext c, Backups b, Activity log, string name, CancellationToken ct) => { if (b.Store is null) throw new ArgumentException("backup_off"); await b.Remove(name, ct); await log.Add(c, "backup.delete", name); return Results.NoContent(); });
        // Bütün veriyi değiştirdiği için kullanıcıları da yönetebilen biri ister
        app.MapPost("/api/backups/{name}/restore", async (HttpContext c, Backups b, Activity log, string name, CancellationToken ct) =>
        {
            if (b.Store is null) throw new ArgumentException("backup_off");
            if (!c.Actor().Can(Perm.Settings)) return Results.Json(new { error = "forbidden" }, statusCode: 403);
            if (b.Last is { Status: "running" }) throw new ArgumentException("backup_busy");
            if ((await b.Store.List(ct)).All(x => x.Name != name)) throw new KeyNotFoundException();
            var (id, who, ip) = (c.Actor().Id, c.Actor().Name, Activity.Ip(c));
            _ = Task.Run(async () => { try { await b.Restore(name, live: true, CancellationToken.None); await log.Add(id, who, ip, "backup.restore", name, "", true); } catch (Exception) { /* sonucu iş kaydında */ } }, CancellationToken.None);
            return Results.StatusCode(202);
        }).Need(Perm.Users);
        app.MapDelete("/api/backups/previous", async (HttpContext c, ClickHouse ch, Activity log, CancellationToken ct) => { await ch.Execute($"DROP DATABASE IF EXISTS {ch.Db}_before_restore SYNC", ct); await log.Add(c, "backup.delete", "before restore"); return Results.NoContent(); }).Need(Perm.Users);
    }
}
