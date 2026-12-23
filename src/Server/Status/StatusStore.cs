using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LogServer.Monitors;
using LogServer.Query;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Status;

/// <summary>Hazır cevap: bir kez üretilir ve sıkıştırılır, sonraki ziyaretçilere olduğu gibi verilir.</summary>
public sealed record Ready(string Type, byte[] Plain, byte[] Brotli, byte[] Gzip, string Tag)
{
    public static Ready Of(string type, string text) => Of(type, Encoding.UTF8.GetBytes(text), true);
    public static Ready Of(string type, byte[] plain, bool pack)
    {
        byte[] Pack(Func<Stream, Stream> f) { if (!pack) return []; using var m = new MemoryStream(); using (var z = f(m)) z.Write(plain); return m.ToArray(); }
        return new(type, plain, Pack(m => new BrotliStream(m, CompressionLevel.Fastest)), Pack(m => new GZipStream(m, CompressionLevel.Fastest)), "\"" + Convert.ToHexStringLower(SHA256.HashData(plain), 0, 10) + "\"");
    }
}

/// <summary>Bir sayfanın o anki görüntüsü ve ondan üretilmiş cevaplar.</summary>
public sealed class Snapshot(View view)
{
    public View View { get; } = view;
    private readonly ConcurrentDictionary<string, Lazy<Ready>> _made = new();
    /// <param name="key">Yalnızca sayfadaki sabit adlardan oluşur; ziyaretçinin yazdığı metin anahtar olmaz.</param>
    public Ready Get(string key, Func<View, Ready> make) => _made.GetOrAdd(key, _ => new(() => make(View))).Value;
}

/// <summary>
/// Sayfaların, olayların ve hazır görüntülerin bellekteki kopyası. Ziyaretçi sayısı veritabanına yansımaz: bir sayfa için en çok 30 saniyede bir
/// sorgu çalışır, o sırada eski görüntü verilir. Veritabanı kapalıyken son görüntü, ne zamandan kaldığı yazılarak gösterilir.
/// </summary>
public sealed class StatusStore(MetaStore meta, ClickHouse ch, Watches watches, CheckStore checks, Settings settings, ILogger<StatusStore> log)
{
    public const string PageKind = "statuspage", IncidentKind = "statusincident", LogoKind = "statuslogo", SubKind = "statussub", MailKind = "statusmail";
    public const int MaxPages = 50, MaxParts = 100, MaxIncidents = 500, MaxLogo = 200 << 10;
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(30);

    private readonly MetaStore _meta = meta;
    private readonly ClickHouse _ch = ch;
    private readonly Watches _watches = watches;
    private readonly CheckStore _checks = checks;
    private readonly Settings _s = settings;
    private readonly ILogger<StatusStore> _log = log;

    private sealed record Config(StatusRules Rules, Dictionary<string, StatusPage> Pages, Dictionary<string, string> Slugs, Dictionary<string, string> Hosts, ILookup<string, Incident> Incidents, string Mark);
    private volatile Config _config = new(new(), [], [], [], Array.Empty<Incident>().ToLookup(x => x.Page), "");
    private readonly SemaphoreSlim _one = new(1, 1);
    public SemaphoreSlim Writing { get; } = new(1, 1);

    private sealed class Slot { public Snapshot? Made; public string Mark = "", TriedMark = ""; public DateTime At, Tried, LogoTried; public Task? Running; public (string Key, List<(string Monitor, DateOnly Date, Day Day)> Rows) Past = ("", []); public (string Hash, Ready? Data) Logo = ("", null); }
    private readonly ConcurrentDictionary<string, Slot> _slots = new();

    public bool Enabled => _s.StatusPages && _config.Rules.Enabled;
    public StatusRules Rules => _config.Rules;
    public ICollection<StatusPage> Pages => _config.Pages.Values;
    public StatusPage? ById(string id) => _config.Pages.GetValueOrDefault(id);
    public StatusPage? BySlug(string slug) => _config.Slugs.TryGetValue(slug, out var id) ? _config.Pages[id] : null;
    /// <summary>Kapalı ya da taslak sayfanın adı da sahiplidir: o adla uygulamaya girilemez. "ad." da aynı addır.</summary>
    public StatusPage? ByHost(string host) => _config.Hosts.Count > 0 && _config.Hosts.TryGetValue(Plain(host), out var id) ? _config.Pages[id] : null;
    private static string Plain(string host) => host.ToLowerInvariant().TrimEnd('.');
    // Sunucu, veritabanı kapalıyken yeniden başlarsa sayfalar henüz bilinmez; o arada sayfanın adı uygulamayı açmasın diye adlar diskte de durur
    private readonly string _file = Path.Combine(settings.DataDir, "status-hosts.json");
    private HashSet<string>? _kept;
    /// <summary>Bu ad bir sayfanın, ama sayfalar daha okunamadı.</summary>
    public bool Waiting(string host) => _config.Mark.Length == 0 && (_kept ??= Kept()).Contains(Plain(host));
    private HashSet<string> Kept()
    {
        try { return File.Exists(_file) ? JsonSerializer.Deserialize<HashSet<string>>(File.ReadAllText(_file)) ?? [] : []; }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { return []; }
    }
    private void Keep(ICollection<string> hosts)
    {
        if ((_kept ??= Kept()).SetEquals(hosts)) return;
        try { File.WriteAllText(_file + ".tmp", JsonSerializer.Serialize(hosts)); File.Move(_file + ".tmp", _file, overwrite: true); _kept = [.. hosts]; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _log.LogWarning("The names of the status pages could not be kept: {Error}", e.Message); }
    }
    public IEnumerable<Incident> Incidents(string page) => _config.Incidents[page];

    /// <summary>Dışarıdan görülen adres; bilinmiyorsa boş. İstekteki ada güvenilmez, çünkü cevap başkalarına da verilir.</summary>
    public string Address(StatusPage p) => p.Host.Length > 0 ? $"{(_meta.General.PublicUrl.StartsWith("http:", StringComparison.OrdinalIgnoreCase) ? "http" : "https")}://{p.Host}" : _meta.General.PublicUrl is { Length: > 0 } u ? $"{u}/status/{p.Slug}" : "";
    public string Language(StatusPage p) => p.Language == "auto" ? _meta.General.Language : p.Language;

    public async Task Load(CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try
        {
            var rows = await _ch.Query($"SELECT kind, value FROM {_ch.Db}.meta FINAL WHERE deleted = 0 AND (kind IN ('{PageKind}', '{IncidentKind}') OR kind = 'setting' AND key = 'status') ORDER BY kind, key", null, ct);
            var mark = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(rows.Select(r => Str(r, "kind") + Str(r, "value"))))));
            if (mark == _config.Mark) return;
            IEnumerable<T> All<T>(string kind) => rows.Where(r => Str(r, "kind") == kind).Select(r => JsonSerializer.Deserialize<T>(Str(r, "value"))!);
            var pages = All<StatusPage>(PageKind).ToDictionary(p => p.Id);
            // İki sunucuya aynı anda aynı ad verilmişse eski sayfa geçerlidir
            var old = pages.Values.OrderBy(p => p.Created).ToList();
            _config = new(All<StatusRules>("setting").FirstOrDefault() ?? new(), pages, old.GroupBy(p => p.Slug).ToDictionary(g => g.Key, g => g.First().Id), old.Where(p => p.Host.Length > 0).GroupBy(p => p.Host).ToDictionary(g => g.Key, g => g.First().Id), All<Incident>(IncidentKind).ToLookup(i => i.Page), mark);
            Keep(_config.Hosts.Keys);
            foreach (var id in _slots.Keys.Where(k => !pages.ContainsKey(k))) _slots.TryRemove(id, out _);
        }
        finally { _one.Release(); }
    }

    public async Task Save(StatusPage p, CancellationToken ct) { await _meta.Put(PageKind, p.Id, JsonSerializer.Serialize(p), ct); await Load(ct); }
    public async Task Save(Incident i, CancellationToken ct) { await _meta.Put(IncidentKind, i.Id, JsonSerializer.Serialize(i), ct); await Load(ct); }
    public async Task Save(StatusRules r, CancellationToken ct) { await _meta.Put("setting", "status", JsonSerializer.Serialize(r), ct); await Load(ct); }
    public async Task Delete(Incident i, CancellationToken ct) { await _meta.Put(IncidentKind, i.Id, "{}", ct, deleted: true); await Load(ct); }
    /// <summary>Kişinin sildiği olay: aynı uyarı sürüyor olsa da yeniden açılmaz.</summary>
    public Task Forget(Incident i, CancellationToken ct) => i.Auto.Length == 0 ? Task.CompletedTask : _meta.Put(MailKind, Gone(i), JsonSerializer.Serialize(new { at = DateTime.UtcNow }), ct);
    internal static string Gone(Incident i) => $"{AutoMark}{i.Page}|{i.Auto}";
    internal const string AutoMark = "auto|";
    /// <summary>Yazmadan hemen önce okunur; başka sunucunun az önceki değişikliği ezilmesin.</summary>
    public async Task<Incident?> Read(string id, CancellationToken ct) => await _meta.Get(IncidentKind, id, ct) is { } v ? v.Deserialize<Incident>() : null;

    public async Task Delete(StatusPage p, CancellationToken ct)
    {
        foreach (var i in Incidents(p.Id).ToList()) await _meta.Put(IncidentKind, i.Id, "{}", ct, deleted: true);
        foreach (var (key, _) in await Subscribers(p.Id, ct)) await _meta.Put(SubKind, key, "{}", ct, deleted: true);
        await _meta.Put(LogoKind, p.Id, "{}", ct, deleted: true);
        await _meta.Put(PageKind, p.Id, "{}", ct, deleted: true);
        await Load(ct);
    }

    // ---- logo

    public Task SaveLogo(string page, byte[] data, CancellationToken ct) => _meta.Put(LogoKind, page, JsonSerializer.Serialize(new { data = Convert.ToBase64String(data) }), ct);
    public async Task<Ready?> Logo(StatusPage p, CancellationToken ct)
    {
        if (p.LogoHash.Length == 0) return null;
        var slot = _slots.GetOrAdd(p.Id, _ => new());
        if (slot.Logo is var (hash, data) && hash == p.LogoHash) return data;
        await _one.WaitAsync(ct);
        try
        {
            if (slot.Logo.Hash == p.LogoHash) return slot.Logo.Data;
            // Okunamadıysa sıradaki her ziyaretçi veritabanını yeniden beklemez
            if (DateTime.UtcNow - slot.LogoTried < TimeSpan.FromSeconds(5)) throw new HttpRequestException("logo");
            slot.LogoTried = DateTime.UtcNow;
            var b = await _meta.Get(LogoKind, p.Id, ct) is { } v && v.TryGetProperty("data", out var d) ? Convert.FromBase64String(d.GetString()!) : [];
            (slot.Logo, slot.LogoTried) = ((p.LogoHash, StatusMath.ImageType(b) is { } type ? Ready.Of(type, b, false) : null), default);
            return slot.Logo.Data;
        }
        finally { _one.Release(); }
    }

    // ---- aboneler

    public async Task<List<(string Key, Subscriber Value)>> Subscribers(string page, CancellationToken ct) =>
        [.. (await _ch.Query($"SELECT key, value FROM {_ch.Db}.meta FINAL WHERE deleted = 0 AND kind = '{SubKind}' AND startsWith(key, {{p:String}}) ORDER BY key LIMIT 10000", new Dictionary<string, object> { ["p"] = page + ":" }, ct)).Select(r => (Str(r, "key"), JsonSerializer.Deserialize<Subscriber>(Str(r, "value"))!))];
    public async Task<Dictionary<string, long>> Counts(CancellationToken ct) =>
        (await _ch.Query($"SELECT splitByChar(':', key)[1] AS p, count() AS n FROM {_ch.Db}.meta FINAL WHERE deleted = 0 AND kind = '{SubKind}' GROUP BY p", null, ct)).ToDictionary(r => Str(r, "p"), r => (long)Num(r, "n"));

    // ---- görüntü

    /// <summary>Elde eski görüntü varsa hemen onu verir ve arkada yeniler. Hiç yoksa ve veritabanı kapalıysa null.</summary>
    public async Task<Snapshot?> Get(StatusPage p, CancellationToken ct)
    {
        var slot = _slots.GetOrAdd(p.Id, _ => new());
        var mark = _config.Mark;
        Task? run = null;
        lock (slot)
        {
            var now = DateTime.UtcNow;
            if (slot.Made is not null && slot.Mark == mark && now - slot.At < Fresh) return slot.Made;
            // Veritabanı cevap vermiyorsa her ziyaretçi yeniden denemez
            if (slot.Running is null && now - slot.Tried > (slot.TriedMark == mark ? TimeSpan.FromSeconds(5) : TimeSpan.Zero)) { (slot.Tried, slot.TriedMark) = (now, mark); slot.Running = Task.Run(() => Refresh(p, slot, mark), CancellationToken.None); }
            run = slot.Running;
            if (slot.Made is not null && (slot.Mark == mark || run is null)) return slot.Made;
        }
        if (run is not null) try { await run.WaitAsync(TimeSpan.FromSeconds(10), ct); } catch (TimeoutException) { }
        return slot.Made;
    }

    private async Task Refresh(StatusPage p, Slot slot, string mark)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var v = await Build(p, slot, cts.Token);
            lock (slot) (slot.Made, slot.Mark, slot.At) = (new(v), mark, DateTime.UtcNow);
        }
        catch (Exception e) when (e is ClickHouseException or HttpRequestException or OperationCanceledException or JsonException or FormatException) { _log.LogWarning("Status page {Page} keeps its last state: {Error}", p.Slug, e.Message.Split('\n')[0]); }
        catch (Exception e) { _log.LogError(e, "Status page {Page} could not be built", p.Slug); }
        finally { lock (slot) slot.Running = null; }
    }

    private async Task<View> Build(StatusPage p, Slot slot, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        await _watches.Fresh(5, ct);
        var ids = p.Parts.Select(x => x.Monitor).Where(x => x.Length > 0).Distinct().ToHashSet();
        var all = _watches.All.Where(w => ids.Contains(w.Id)).ToList();
        var incidents = Incidents(p.Id).ToList();
        var facts = all.Count == 0 ? [] : await Facts(p, slot, all, incidents, now, ct);
        return StatusMath.Compose(p, incidents, facts, now);
    }

    private async Task<Dictionary<string, Facts>> Facts(StatusPage p, Slot slot, List<Watch> all, List<Incident> incidents, DateTime now, CancellationToken ct)
    {
        var (from, today) = (now.Date.AddDays(1 - p.Days), now.Date);
        var sites = all.Where(w => w.Target is not null).ToList();
        var jobs = all.Where(w => w.Schedule is not null).ToList();
        // Planlı bakımdaki başarısız yoklamalar kesinti sayılmaz
        var planned = incidents.Where(i => i.Maintenance && i.To > from && i.From < now).OrderByDescending(i => i.From).Take(50).Select(i => (i.From, To: i.To!.Value, Ids: p.Parts.Where(x => i.Affected.Any(a => a.Key == x.Key)).Select(x => x.Monitor).Where(x => x.Length > 0).ToArray())).Where(x => x.Ids.Length > 0).ToList();
        async Task<List<(string, DateOnly, Day)>> Days(DateTime a, DateTime b)
        {
            var args = new Dictionary<string, object> { ["ids"] = all.Select(w => w.Id).ToArray(), ["a"] = a, ["b"] = b };
            var skip = new StringBuilder();
            for (var i = 0; i < planned.Count; i++)
            {
                if (planned[i].To <= a || planned[i].From >= b) continue;
                (args[$"i{i}"], args[$"f{i}"], args[$"t{i}"]) = (planned[i].Ids, planned[i].From, planned[i].To);
                skip.Append($" AND NOT (monitor IN {{i{i}:Array(String)}} AND ts >= {{f{i}:DateTime64(3, 'UTC')}} AND ts < {{t{i}:DateTime64(3, 'UTC')}})");
            }
            return [.. (await _ch.Query($"SELECT monitor, toString(toDate(ts, 'UTC')) AS d, count() AS n, countIf(status = 'down') AS bad FROM {_ch.Db}.checks WHERE monitor IN {{ids:Array(String)}} AND ts >= {{a:DateTime64(3, 'UTC')}} AND ts < {{b:DateTime64(3, 'UTC')}}{skip} GROUP BY monitor, d", args, ct))
                .Select(r => (Str(r, "monitor"), DateOnly.ParseExact(Str(r, "d"), "yyyy-MM-dd"), new Day((long)Num(r, "n"), (long)Num(r, "bad"))))];
        }

        // Geçmiş günler değişmez; saatte bir ya da tanım değişince okunur
        var key = $"{now:yyyyMMddHH}|{p.Days}|{string.Join(',', all.Select(w => w.Id).Order())}|{string.Join(',', planned.Select(x => $"{x.From:O}{x.To:O}{string.Join(' ', x.Ids)}"))}";
        if (slot.Past.Key != key) slot.Past = (key, await Days(from, today));
        var days = slot.Past.Rows.Concat(await Days(today, now.AddMinutes(1))).ToLookup(x => x.Item1, x => (x.Item2, x.Item3));

        var last = await _checks.Day([.. sites.Select(w => w.Id)], ct);
        var result = new Dictionary<string, Facts>();
        foreach (var w in sites)
        {
            var u = last.GetValueOrDefault(w.Id);
            // Yoklama durduysa son bilinen "çalışıyor" gösterilmez
            var state = !w.Enabled || u is null || u.Ts < now.AddSeconds(-Math.Max(600, w.Target!.Every * 3)) ? "unknown" : u.Up ? "ok" : "down";
            result[w.Id] = new(state, days[w.Id].ToDictionary(x => x.Item1, x => x.Item2));
        }
        if (jobs.Count == 0) return result;

        var beats = await _checks.Last([.. jobs.Select(w => w.Id)], ct);
        // Haber vermeyen işin satırı yoktur; sorunlu süresi uyarının açılış ve kapanışından bulunur
        var who = new Dictionary<string, object> { ["r"] = jobs.Select(w => w.RuleId).ToArray(), ["f"] = from };
        var turns = (await _ch.Query($"SELECT rule, ts, status FROM {_ch.Db}.notices WHERE rule IN {{r:Array(String)}} AND ts >= {{f:DateTime64(3, 'UTC')}} ORDER BY ts LIMIT 50000", who, ct)).ToLookup(r => Str(r, "rule"), r => (Time(r, "ts"), Str(r, "status") == "firing"));
        var before = (await _ch.Query($"SELECT rule, argMax(status, ts) AS s FROM {_ch.Db}.notices WHERE rule IN {{r:Array(String)}} AND ts < {{f:DateTime64(3, 'UTC')}} GROUP BY rule", who, ct)).Where(r => Str(r, "s") == "firing").Select(r => Str(r, "rule")).ToHashSet();
        foreach (var w in jobs)
        {
            var state = Beats.Evaluate(w, beats.GetValueOrDefault(w.Id), now) is var b && b.Bad ? "down" : b.State is "waiting" or "paused" ? "unknown" : "ok";
            var bad = StatusMath.Seconds(turns[w.RuleId], days[w.Id].Select(x => (DateOnly?)x.Item1).Min(), before.Contains(w.RuleId), from, now, [.. planned.Where(x => x.Ids.Contains(w.Id)).Select(x => (x.From, x.To)).OrderBy(x => x.From)]);
            result[w.Id] = new(state, bad);
        }
        return result;
    }
}
