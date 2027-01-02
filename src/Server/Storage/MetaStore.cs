using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LogServer.Access;
using LogServer.Alerts;

namespace LogServer.Storage;

/// <param name="Project">Gönderen anahtarda null ya da boş: hazır proje. Okuyan anahtarda null: bütün projeler.</param>
public sealed record ApiKey(string Id, string Name, string Scope, string Hash, string Hint, DateTime Created, string By = "", DateTime? Expires = null, string? Project = null, string Service = "", int PerMinute = 0, int DailyMb = 0, string User = "", string[]? Projects = null);

/// <summary>Log gönderen anahtarın bağlı olduğu yer ve sınırları.</summary>
/// <param name="Service">Boş değilse gelen her satır bu servise yazılır; tarayıcıya konan anahtar başka servis adına log yazamaz.</param>
/// <param name="PerMinute">Dakikada en çok satır; 0 sınırsız.</param>
/// <param name="DailyMb">Günde en çok MB; 0 sınırsız.</param>
/// <param name="Route">Birden çok projeye yazan anahtarda: istenen projenin kimliği, izin yoksa null.</param>
/// <param name="Admit">Günlük seri sınırı varsa: bu ölçüm serisi yazılabilir mi?</param>
public sealed record IngestKey(string Id, string Name, string Project = "", string Service = "", int PerMinute = 0, int DailyMb = 0, Func<string, string?>? Route = null, LogServer.Ingest.SeriesGate? Admit = null)
{
    /// <summary>Kaydın yazılacağı proje. Kayıt "project" alanıyla izinli bir projeyi söylüyorsa alan kaldırılır ve oraya yazılır; yoksa anahtarın kendi projesine gider.</summary>
    public string Place(List<KeyValuePair<string, string>> fields)
    {
        if (Route is null) return Project;
        var i = fields.FindIndex(x => x.Key == "project");
        if (i < 0 || Route(fields[i].Value) is not { } p) return Project;
        fields.RemoveAt(i);
        return p;
    }

    public string Place(Dictionary<string, string> fields)
    {
        if (Route is null || !fields.TryGetValue("project", out var asked) || Route(asked) is not { } p) return Project;
        fields.Remove("project");
        return p;
    }

    public static readonly IngestKey Open = new("open", "OPEN_INGEST"), Env = new("env", "INGEST_KEY");
}

/// <summary>Bir servisin son bildirilen deploy'u. Sürümünü yazmayan log satırları bunu alır.</summary>
public sealed record Running(string Project, string Service, string Env, string Version, string Commit);

/// <param name="PublicUrl">Tarayıcıdan görülen adres; SSO dönüş adresi ve bildirimlerdeki bağlantılar bundan üretilir.</param>
/// <param name="PasswordLogin">Kapalıysa yalnızca SSO ile girilir. İlk yönetici hesabı her zaman parolayla girebilir.</param>
/// <param name="LoginPage">Giriş ekranı: "forest" hareketli orman, "classic" hareketsiz sayfa. Boşsa orman.</param>
public sealed record General(string PublicUrl = "", bool PasswordLogin = true, string Language = "en", string? LoginPage = null);

/// <summary>
/// Anahtar, kullanıcı ve ayar kayıtları. Giriş yolu veritabanına sormaz: bellekteki kopyayı kullanır, kopya diskte de durur.
/// Böylece veritabanı kapalıyken sunucu yeniden başlasa bile log kabul etmeyi sürdürür.
/// </summary>
public sealed partial class MetaStore(ClickHouse ch, Settings settings, ILogger<MetaStore> log)
{
    private sealed record Snapshot(List<ApiKey> Keys, string SigningKey, string MaskKey, string PasswordHash, List<User>? Users, List<Role>? Roles, List<SsoProvider>? Sso, General? General, List<Channel>? Channels, List<Rule>? Rules, List<Project>? Projects = null, Retention? Retention = null, List<Session>? Sessions = null, SecurityPolicy? Security = null, List<ScimProvider>? Scim = null, List<LogServer.Processing.ProcessingRule>? Processing = null, List<Running>? Running = null, List<ConnectedApp>? Apps = null, string? SamlKey = null);
    /// <summary>Kurulumdaki ilk hesap. Parolası ortam değişkeninden verilebilir ve silinemez; böylece SSO bozulsa da içeri girilir.</summary>
    public const string FirstUser = "admin";

    private readonly ClickHouse _ch = ch;
    private readonly Settings _s = settings;
    private readonly ILogger<MetaStore> _log = log;
    private readonly string _file = Path.Combine(settings.DataDir, "meta-cache.json");
    private volatile Snapshot? _snap;
    private readonly ConcurrentDictionary<string, (ApiKey Key, Snapshot Of)> _checked = new();

    /// <summary>Geri yükleme tabloları değiştirirken veritabanına kimse yazmasın diye konan süreli işaret.</summary>
    public bool Paused => _pause > DateTime.UtcNow;
    private DateTime _pause;

    public bool Ready => _snap is not null;
    public string SigningKey => _snap!.SigningKey;
    /// <summary>Şifreli SAML bildirimlerini açan anahtar çifti (PFX); ilk istenene kadar boştur.</summary>
    public string SamlKey => _snap?.SamlKey ?? "";
    public byte[] MaskKeyBytes => Encoding.UTF8.GetBytes(_s.MaskKey.Length > 0 ? _s.MaskKey : _snap!.MaskKey);
    public bool HasUsers => _snap?.Users is { Count: > 0 } || _snap?.PasswordHash.Length > 0 || FixedPassword;
    public bool FixedPassword => _s.AdminPassword.Length > 0;
    public IReadOnlyList<ApiKey> Keys => _snap?.Keys ?? [];
    public IReadOnlyList<User> Users => _snap?.Users ?? [];
    /// <summary>Hazır roller ve eklenenler. Hazır rol değiştirildiyse kayıttaki hali geçerlidir; yönetici rolü değişmez.</summary>
    public IReadOnlyList<Role> Roles => [.. Role.Defaults.Select(d => d.Id == "admin" ? d : _snap?.Roles?.FirstOrDefault(r => r.Id == d.Id) ?? d), .. (_snap?.Roles ?? []).Where(r => Role.Defaults.All(d => d.Id != r.Id))];
    public IReadOnlyList<SsoProvider> Sso => _snap?.Sso ?? [];
    public General General => _snap?.General ?? new();
    public bool RetentionSaved => _snap?.Retention is not null;
    /// <summary>Arayüzden kaydedilmediyse ortam değişkenindeki süre geçerlidir.</summary>
    public Retention Retention => _snap?.Retention ?? Retention.Default(_s);
    public IReadOnlyList<Channel> Channels => _snap?.Channels ?? [];
    public IReadOnlyList<Rule> Rules => _snap?.Rules ?? [];
    /// <summary>Gelen satırlara uygulanan kurallar. Liste ancak ayarlar değişince yeni bir nesne olur; giriş yolu buna bakarak yenilenir.</summary>
    public IReadOnlyList<LogServer.Processing.ProcessingRule> Processing => _snap?.Processing ?? [];
    /// <summary>İlk sırada hazır proje durur; adı değiştirilebilir, silinemez.</summary>
    public IReadOnlyList<Project> Projects => [_snap?.Projects?.FirstOrDefault(p => p.Id == "") ?? new("", "Default", "", default), .. (_snap?.Projects ?? []).Where(p => p.Id != "").OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];

    private volatile Dictionary<(string, string, string), Running> _running = [];
    private static Dictionary<(string, string, string), Running> Index(Snapshot? s) => (s?.Running ?? []).GroupBy(r => (r.Project, r.Service, r.Env)).ToDictionary(g => g.Key, g => g.Last());

    /// <summary>Servisin son bildirilen deploy'u; ortamı yazılmadan bildirilen deploy her ortama uyar.</summary>
    public Running? RunningNow(string project, string service, string env) =>
        _running.Count == 0 ? null : _running.GetValueOrDefault((project, service, env)) ?? (env.Length > 0 ? _running.GetValueOrDefault((project, service, "")) : null);

    /// <summary>Şu an çalışan sürümü yazar. Geçmişe dönük bildirilen deploy çalışan sürümü değiştirmez.</summary>
    public async Task Run(IEnumerable<LogServer.Query.Deploy> deploys, CancellationToken ct)
    {
        var l = deploys.Where(d => d.Time > DateTime.UtcNow.AddHours(-6)).Select(d => new Running(d.Project, d.Service, d.Env, d.Version, d.Commit)).ToList();
        if (l.Count == 0) return;
        await PutAll(l.Select(r => ("running", $"{r.Project}/{r.Service}|{r.Env}", JsonSerializer.Serialize(r), false)), ct);
        await Refresh(ct);
    }

    public void LoadCache()
    {
        if (!File.Exists(_file)) return;
        try { _snap = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(_file)); _running = Index(_snap); }
        catch (Exception e) when (e is JsonException or IOException) { _log.LogWarning(e, "Could not read the metadata cache"); }
    }

    // Aynı anda iki yenileme olursa geç biten eski listeyi yazabilirdi; az önce kaydedilen değişiklik bir süre geri dönmüş görünürdü
    private readonly SemaphoreSlim _one = new(1, 1);

    public async Task Refresh(CancellationToken ct)
    {
        await _one.WaitAsync(ct);
        try { await Read(ct); }
        finally { _one.Release(); }
    }

    private async Task Read(CancellationToken ct)
    {
        await SaveSessions(ct);
        var rows = (await _ch.Query($"SELECT kind, key, value FROM {_ch.Db}.meta FINAL WHERE deleted = 0 AND kind IN ('key', 'secret', 'user', 'role', 'sso', 'setting', 'channel', 'rule', 'project', 'session', 'processing', 'scim', 'running', 'app') ORDER BY kind, key", null, ct))
            .Select(r => (Kind: r.GetProperty("kind").GetString()!, Key: r.GetProperty("key").GetString()!, Value: r.GetProperty("value").GetString()!)).ToList();
        _pause = rows.FirstOrDefault(r => r.Kind == "setting" && r.Key == "pause").Value is { } p ? JsonSerializer.Deserialize<DateTime>(p).ToUniversalTime() : default;
        string Secret(string name) => rows.FirstOrDefault(r => r.Kind == "secret" && r.Key == name).Value ?? "";
        List<T> All<T>(string kind) => rows.Where(r => r.Kind == kind).Select(r => JsonSerializer.Deserialize<T>(r.Value)!).ToList();
        var general = rows.FirstOrDefault(r => r.Kind == "setting" && r.Key == "general").Value;
        var snap = new Snapshot(All<ApiKey>("key"), Secret("signing"), Secret("mask"), Secret("password"), All<User>("user"), All<Role>("role"), All<SsoProvider>("sso"), general is null ? null : JsonSerializer.Deserialize<General>(general), All<Channel>("channel"), All<Rule>("rule"), All<Project>("project"), rows.FirstOrDefault(r => r.Kind == "setting" && r.Key == "retention").Value is { } ret ? JsonSerializer.Deserialize<Retention>(ret) : null, Sessions: All<Session>("session"), Security: rows.FirstOrDefault(r => r.Kind == "setting" && r.Key == "security").Value is { } sec ? JsonSerializer.Deserialize<SecurityPolicy>(sec) : null, Scim: All<ScimProvider>("scim"), Processing: All<LogServer.Processing.ProcessingRule>("processing"), Running: All<Running>("running"), Apps: All<ConnectedApp>("app"), SamlKey: Secret("saml"));
        if (snap.SigningKey.Length == 0 || snap.MaskKey.Length == 0)
        {
            if (snap.SigningKey.Length == 0) await Put("secret", "signing", Schema.NewSecret(), ct);
            if (snap.MaskKey.Length == 0) await Put("secret", "mask", Schema.NewSecret(), ct);
            await Read(ct);
            return;
        }

        // İlk açılışta iki hazır uyarı kuralı gelir; silinirse geri gelmez
        if (snap.General is null)
        {
            foreach (var r in Rule.Defaults) await Put("rule", r.Id, JsonSerializer.Serialize(r), ct);
            await Put("setting", "general", JsonSerializer.Serialize(new General()), ct);
            await Read(ct);
            return;
        }

        // Tek parolalı eski kurulum ve ortamdan verilen parola: ilk yönetici hesabı kendiliğinden oluşur, parola aynı kalır
        if (snap.Users!.Count == 0 && (snap.PasswordHash.Length > 0 || _s.AdminPassword.Length > 0))
        {
            await Put("user", FirstUser, JsonSerializer.Serialize(new User(FirstUser, FirstUser, "Admin", "", ["admin"], snap.PasswordHash, true, Schema.NewSecret()[..16], DateTime.UtcNow, [])), ct);
            await Read(ct);
            return;
        }

        var text = JsonSerializer.Serialize(snap);
        if (_snap is not null && JsonSerializer.Serialize(_snap) == text) return;
        _snap = snap;
        _running = Index(snap);
        _checked.Clear();
        var tmp = _file + ".tmp";
        await File.WriteAllTextAsync(tmp, text, ct);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, _file, overwrite: true);
    }

    public async Task Put(string kind, string key, string value, CancellationToken ct = default, bool deleted = false)
    {
        var row = JsonSerializer.Serialize(new { kind, key, value, deleted = deleted ? 1 : 0 }, Json.Relaxed);
        await _ch.Execute($"INSERT INTO {_ch.Db}.meta (kind, key, value, deleted) FORMAT JSONEachRow\n{row}", ct);
    }

    public async Task<List<(string Key, JsonElement Value)>> List(string kind, CancellationToken ct = default)
    {
        var rows = await _ch.Query($"SELECT key, value FROM {_ch.Db}.meta FINAL WHERE deleted = 0 AND kind = {{k:String}} ORDER BY updated DESC LIMIT 5000", new Dictionary<string, object> { ["k"] = kind }, ct);
        return rows.Select(r => (r.GetProperty("key").GetString()!, JsonSerializer.Deserialize<JsonElement>(r.GetProperty("value").GetString()!))).ToList();
    }

    public async Task<JsonElement?> Get(string kind, string key, CancellationToken ct = default)
    {
        var rows = await _ch.Query($"SELECT value FROM {_ch.Db}.meta FINAL WHERE deleted = 0 AND kind = {{k:String}} AND key = {{n:String}}", new Dictionary<string, object> { ["k"] = kind, ["n"] = key }, ct);
        return rows.Count == 0 ? null : JsonSerializer.Deserialize<JsonElement>(rows[0].GetProperty("value").GetString()!);
    }

    private readonly string _me = Guid.NewGuid().ToString("N");
    /// <summary>Kira: aynı işi birden çok sunucu yapmasın diye. Süresi dolmuşsa yazılır, kısa süre sonra kimin yazısının kaldığına bakılır.</summary>
    public async Task<bool> Lease(string name, TimeSpan hold, CancellationToken ct)
    {
        static (string Owner, DateTime Until) Read(JsonElement? v) => v is { } x ? (x.GetProperty("owner").GetString()!, x.GetProperty("until").GetDateTime().ToUniversalTime()) : ("", default);
        var (owner, until) = Read(await Get("lease", name, ct));
        if (owner != _me && until > DateTime.UtcNow) return false;
        await Put("lease", name, JsonSerializer.Serialize(new { owner = _me, until = DateTime.UtcNow.Add(hold).ToString("O") }), ct);
        if (owner == _me) return true;
        await Task.Delay(1500, ct);
        return Read(await Get("lease", name, ct)).Owner == _me;
    }

    public async Task<(ApiKey Key, string Secret)> CreateKey(ApiKey k, CancellationToken ct)
    {
        var secret = $"{Settings.Brand.ToLowerInvariant()[..2]}_{(k.Scope == "ingest" ? "in" : k.Scope == "config" ? "cf" : "rd")}_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(20));
        k = k with { Id = Guid.NewGuid().ToString("N")[..12], Hash = Hash(secret), Hint = secret[..9] + "…" + secret[^4..], Created = DateTime.UtcNow };
        await Put("key", k.Id, JsonSerializer.Serialize(k), ct);
        await Refresh(ct);
        return (k, secret);
    }

    public async Task DeleteKey(string id, CancellationToken ct) { await Put("key", id, "{}", ct, deleted: true); await Refresh(ct); }

    /// <summary>Log gönderebilen anahtar; değilse null.</summary>
    private string? Writable(string[] many, string asked)
    {
        var id = Project.Stored(asked);
        return asked.Length > 0 && (many.Contains("*") || many.Contains(id)) && Projects.Any(p => p.Id == id) ? id : null;
    }

    public IngestKey? Ingest(string secret)
    {
        if (secret.Length is 0 or > 200) return null;
        if (_s.IngestKey.Length > 0 && Same(secret, _s.IngestKey)) return IngestKey.Env;
        return Find(secret) is { Scope: "ingest" } k ? new(k.Id, k.Name, k.Project ?? "", k.Service, k.PerMinute, k.DailyMb, k.Projects is { Length: > 0 } many ? asked => Writable(many, asked) : null) : null;
    }

    public Actor? KeyActor(string secret)
    {
        if (Find(secret) is { Scope: "read" } k)
        {
            Limit[]? limits = k.Project is null && k.Service.Length == 0 ? null : [new(k.Project ?? "*", k.Service.Length > 0 ? [k.Service] : [])];
            var can = limits is null ? Perm.ReadKey : [.. Perm.ReadKey.Where(p => !Perm.Whole.Contains(p))];
            return new("key:" + k.Id, k.Name, can, null, [new(can, limits)]);
        }

        // Yönetim anahtarı sahibinin o anki yetkisiyle çalışır: rolü değişince anahtar da değişir, hesabı kapanınca anahtar da biter
        if (Find(secret) is { Scope: "control" } own) return Users.FirstOrDefault(u => u.Id == own.User) is { Active: true } u ? ActorOf(u) with { Name = $"{ActorOf(u).Name} ({own.Name})", Key = true } : null;
        return Ingest(secret) is { } i ? new("key:" + i.Id, i.Name, Perm.IngestKey, null, [new(Perm.IngestKey, [new(i.Project, i.Service.Length > 0 ? [i.Service] : [])])]) : null;
    }

    private ApiKey? Find(string secret)
    {
        if (secret.Length is 0 or > 200 || _snap is not { } snap) return null;
        if (!_checked.TryGetValue(secret, out var hit) || !ReferenceEquals(hit.Of, snap))
        {
            var h = Hash(secret);
            if (snap.Keys.FirstOrDefault(k => k.Hash == h) is not { } k) return null;
            _checked[secret] = hit = (k, snap); // yalnızca geçerli anahtarlar tutulur, saldırgan belleği dolduramaz
        }

        return hit.Key.Expires < DateTime.UtcNow ? null : hit.Key;
    }

    public async Task Save<T>(string kind, string key, T value, CancellationToken ct) { await Put(kind, key, JsonSerializer.Serialize(value), ct); await Refresh(ct); }
    public async Task Delete(string kind, string key, CancellationToken ct) { await Put(kind, key, "{}", ct, deleted: true); await Refresh(ct); }

    /// <summary>Birden çok kaydı tek yazmada saklar: ya hepsi yazılır ya hiçbiri.</summary>
    public async Task PutAll(IEnumerable<(string Kind, string Key, string Value, bool Deleted)> all, CancellationToken ct)
    {
        var rows = all.Select(x => JsonSerializer.Serialize(new { kind = x.Kind, key = x.Key, value = x.Value, deleted = x.Deleted ? 1 : 0 }, Json.Relaxed)).ToList();
        if (rows.Count > 0) await _ch.Execute($"INSERT INTO {_ch.Db}.meta (kind, key, value, deleted) FORMAT JSONEachRow\n{string.Join('\n', rows)}", ct);
    }

    /// <summary>
    /// Kişinin kendi hesabında yaptığı değişiklik. Hesap yeniden okunur ve yalnızca istenen alan değişir: başka bir sunucuda az önce kapatılan,
    /// silinen ya da her yerden çıkılan hesap, buradaki eski kopyasıyla geri yazılmaz.
    /// </summary>
    public async Task<User> Change(User me, Func<User, User> change, CancellationToken ct)
    {
        await Refresh(ct);
        var next = change(Users.FirstOrDefault(u => u.Id == me.Id && u.Active && u.Stamp == me.Stamp) ?? throw new KeyNotFoundException());
        await Save("user", next.Id, next, ct);
        return next;
    }

    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        return Convert.ToHexStringLower(salt) + "." + Convert.ToHexStringLower(Rfc2898DeriveBytes.Pbkdf2(password, salt, 210_000, HashAlgorithmName.SHA512, 32));
    }

    // Kullanıcı yokken de aynı süre harcanır; yanıt süresinden kullanıcı adı öğrenilemez
    private static readonly string Decoy = HashPassword("-");
    public bool CheckPassword(User? u, string password)
    {
        if (u?.Id == FirstUser && FixedPassword) return Same(password, _s.AdminPassword);
        var stored = u?.Password is { Length: > 0 } p ? p : Decoy;
        if (stored.Split('.') is not [var salt, var hash]) return false;
        var ok = CryptographicOperations.FixedTimeEquals(Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromHexString(salt), 210_000, HashAlgorithmName.SHA512, 32), Convert.FromHexString(hash));
        return ok && u?.Password.Length > 0;
    }

    // Açılan ya da kullanıldığı saat değişen oturumlar. Giriş veritabanını beklemez; kayıt bir sonraki yenilemede yazılır, veritabanı kapalıysa bekler.
    private readonly ConcurrentDictionary<string, Session> _sessions = new();
    private readonly ConcurrentDictionary<string, DateTime> _closed = new();

    private async Task SaveSessions(CancellationToken ct)
    {
        if (Paused) return;
        foreach (var (id, s) in _sessions)
        {
            if (!_closed.ContainsKey(id)) await Put("session", id, JsonSerializer.Serialize(s), ct);
            _sessions.TryRemove(new(id, s)); // yazılırken değiştiyse bir dahakine kalır
            if (!_closed.ContainsKey(id) && _snap is { } old && old.Sessions?.Any(x => x.Id == id) != true) _snap = old with { Sessions = [.. old.Sessions ?? [], s] };
        }

        foreach (var (id, at) in _closed) { await Put("session", id, "{}", ct, deleted: true); if (at < DateTime.UtcNow.AddMinutes(-5)) _closed.TryRemove(id, out _); }
    }

    /// <summary>Kullanıcının açık oturumları, son kullanılan önce.</summary>
    public IReadOnlyList<Session> Sessions(User u) => [.. (_snap?.Sessions ?? []).Where(s => !_sessions.ContainsKey(s.Id)).Concat(_sessions.Values).Where(s => s.UserId == u.Id && s.Stamp == u.Stamp && s.Until > DateTime.UtcNow && s.Created + SessionLife > DateTime.UtcNow && !_closed.ContainsKey(s.Id)).OrderByDescending(s => s.Used)];
    public async Task CloseSession(string id, CancellationToken ct)
    {
        _closed[id] = DateTime.UtcNow;
        _sessions.TryRemove(id, out _);
        await Put("session", id, "{}", ct, deleted: true);
    }

    /// <summary>Oturum çerezi: kullanıcı, bitiş, oturum numarası, imza. Damga imzanın içindedir; parola değişince ya da "her yerden çıkış" denince eski çerezler geçersiz olur.</summary>
    public string NewSession(User u, string ip, string agent, string how)
    {
        var now = DateTimeOffset.UtcNow;
        var s = new Session(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12)), u.Id, u.Stamp, now.UtcDateTime, now.Add(SessionLife).UtcDateTime, now.UtcDateTime, ip, agent.Length > 300 ? agent[..300] : agent, how);
        _sessions[s.Id] = s;
        var v = u.Id + "." + now.AddDays(SessionDays).ToUnixTimeSeconds() + "." + s.Id;
        return v + "." + Sign(v, u);
    }

    public const int SessionDays = 14;
    /// <summary>Çerezdeki oturumun numarası; imzası denetlenmez, yalnızca denetlenmiş çerezle kullanılır.</summary>
    public static string SessionId(string? cookie) => cookie?.Split('.') is [_, _, var id, _] ? id : "";
    public User? SessionUser(string? cookie)
    {
        if (_snap is null || cookie?.Split('.') is not [var id, var exp, var sid, var sig] || !long.TryParse(exp, out var t) || t <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return null;
        // Çerezdeki bitiş her zaman açılıştan 14 gün sonradır; daha kısa ömür kuralı açık oturumlara da hemen uygulansın diye açılışa bakılır
        if (t - SessionDays * 86400L + (long)SessionLife.TotalSeconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return null;
        if (Users.FirstOrDefault(x => x.Id == id) is not { Active: true } u || !Same(sig, Sign(id + "." + exp + "." + sid, u)) || _closed.ContainsKey(sid)) return null;
        // Açılırken yazılan bitiş de geçerlidir: süre sonradan uzatılınca bitmiş oturum yeniden açılmaz
        if (_sessions.TryGetValue(sid, out var open)) return open.Until > DateTime.UtcNow ? u : null;
        // Başka sunucuda az önce açılan oturumun kaydı buraya birkaç saniyede ulaşır; o arada imza yeter
        if (_snap.Sessions?.FirstOrDefault(s => s.Id == sid) is not { } known) return DateTimeOffset.FromUnixTimeSeconds(t).AddDays(-SessionDays) > DateTimeOffset.UtcNow.AddSeconds(-15) ? u : null;
        if (known.Until <= DateTime.UtcNow) return null;
        if (known.Used < DateTime.UtcNow.AddHours(-1)) _sessions.TryAdd(sid, known with { Used = DateTime.UtcNow });
        return u;
    }

    public Actor ActorOf(User u)
    {
        var roles = Roles.Where(r => u.Roles.Contains(r.Id)).ToList();
        return new(u.Id, u.Name.Length > 0 ? u.Name : u.UserName, roles.SelectMany(r => r.Permissions).ToHashSet(), u, Grants(roles));
    }

    public static Grant[] Grants(IEnumerable<Role> roles) => [.. roles.Select(r => new Grant(r.Permissions.ToHashSet(), r.Limits))];

    /// <summary>Kısa ömürlü imzalı değer (SSO durum çerezi).</summary>
    public string Seal(string v) => Convert.ToBase64String(Encoding.UTF8.GetBytes(v)) + "." + Mac("seal:" + v);
    public string? Unseal(string? s)
    {
        if (_snap is null || s?.Split('.') is not [var body, var mac]) return null;
        try { var v = Encoding.UTF8.GetString(Convert.FromBase64String(body)); return Same(mac, Mac("seal:" + v)) ? v : null; }
        catch (FormatException) { return null; }
    }

    private string Mac(string v) => Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(SigningKey), Encoding.UTF8.GetBytes(v)));
    private string Sign(string v, User u) => Mac($"session:{v}:{u.Stamp}{(u.Id == FirstUser && FixedPassword ? Hash(_s.AdminPassword) : "")}");
    private static string Hash(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    private static bool Same(string a, string b) => CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(a)), SHA256.HashData(Encoding.UTF8.GetBytes(b)));
}
