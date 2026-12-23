using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LogServer.Access;
using LogServer.Alerts;

namespace LogServer.Storage;

public sealed record ApiKey(string Id, string Name, string Scope, string Hash, string Hint, DateTime Created, string By = "", DateTime? Expires = null);

/// <param name="PublicUrl">Tarayıcıdan görülen adres; SSO dönüş adresi ve bildirimlerdeki bağlantılar bundan üretilir.</param>
/// <param name="PasswordLogin">Kapalıysa yalnızca SSO ile girilir. İlk yönetici hesabı her zaman parolayla girebilir.</param>
public sealed record General(string PublicUrl = "", bool PasswordLogin = true, string Language = "en");

/// <summary>
/// Anahtar, kullanıcı ve ayar kayıtları. Giriş yolu veritabanına sormaz: bellekteki kopyayı kullanır, kopya diskte de durur.
/// Böylece veritabanı kapalıyken sunucu yeniden başlasa bile log kabul etmeyi sürdürür.
/// </summary>
public sealed class MetaStore(ClickHouse ch, Settings settings, ILogger<MetaStore> log)
{
    private sealed record Snapshot(List<ApiKey> Keys, string SigningKey, string MaskKey, string PasswordHash, List<User>? Users, List<Role>? Roles, List<SsoProvider>? Sso, General? General, List<Channel>? Channels, List<Rule>? Rules);
    /// <summary>Kurulumdaki ilk hesap. Parolası ortam değişkeninden verilebilir ve silinemez; böylece SSO bozulsa da içeri girilir.</summary>
    public const string FirstUser = "admin";

    private readonly ClickHouse _ch = ch;
    private readonly Settings _s = settings;
    private readonly ILogger<MetaStore> _log = log;
    private readonly string _file = Path.Combine(settings.DataDir, "meta-cache.json");
    private volatile Snapshot? _snap;
    private readonly ConcurrentDictionary<string, (ApiKey Key, Snapshot Of)> _checked = new();

    public bool Ready => _snap is not null;
    public string SigningKey => _snap!.SigningKey;
    public byte[] MaskKeyBytes => Encoding.UTF8.GetBytes(_s.MaskKey.Length > 0 ? _s.MaskKey : _snap!.MaskKey);
    public bool HasUsers => _snap?.Users is { Count: > 0 } || _snap?.PasswordHash.Length > 0 || FixedPassword;
    public bool FixedPassword => _s.AdminPassword.Length > 0;
    public IReadOnlyList<ApiKey> Keys => _snap?.Keys ?? [];
    public IReadOnlyList<User> Users => _snap?.Users ?? [];
    /// <summary>Hazır roller ve eklenenler. Hazır rol değiştirildiyse kayıttaki hali geçerlidir; yönetici rolü değişmez.</summary>
    public IReadOnlyList<Role> Roles => [.. Role.Defaults.Select(d => d.Id == "admin" ? d : _snap?.Roles?.FirstOrDefault(r => r.Id == d.Id) ?? d), .. (_snap?.Roles ?? []).Where(r => Role.Defaults.All(d => d.Id != r.Id))];
    public IReadOnlyList<SsoProvider> Sso => _snap?.Sso ?? [];
    public General General => _snap?.General ?? new();
    public IReadOnlyList<Channel> Channels => _snap?.Channels ?? [];
    public IReadOnlyList<Rule> Rules => _snap?.Rules ?? [];

    public void LoadCache()
    {
        if (!File.Exists(_file)) return;
        try { _snap = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(_file)); }
        catch (Exception e) when (e is JsonException or IOException) { _log.LogWarning(e, "Could not read the metadata cache"); }
    }

    public async Task Refresh(CancellationToken ct)
    {
        var rows = (await _ch.Query($"SELECT kind, key, value FROM {_ch.Db}.meta FINAL WHERE deleted = 0 AND kind IN ('key', 'secret', 'user', 'role', 'sso', 'setting', 'channel', 'rule') ORDER BY kind, key", null, ct))
            .Select(r => (Kind: r.GetProperty("kind").GetString()!, Key: r.GetProperty("key").GetString()!, Value: r.GetProperty("value").GetString()!)).ToList();
        string Secret(string name) => rows.FirstOrDefault(r => r.Kind == "secret" && r.Key == name).Value ?? "";
        List<T> All<T>(string kind) => rows.Where(r => r.Kind == kind).Select(r => JsonSerializer.Deserialize<T>(r.Value)!).ToList();
        var general = rows.FirstOrDefault(r => r.Kind == "setting" && r.Key == "general").Value;
        var snap = new Snapshot(All<ApiKey>("key"), Secret("signing"), Secret("mask"), Secret("password"), All<User>("user"), All<Role>("role"), All<SsoProvider>("sso"), general is null ? null : JsonSerializer.Deserialize<General>(general), All<Channel>("channel"), All<Rule>("rule"));
        if (snap.SigningKey.Length == 0 || snap.MaskKey.Length == 0)
        {
            if (snap.SigningKey.Length == 0) await Put("secret", "signing", Schema.NewSecret(), ct);
            if (snap.MaskKey.Length == 0) await Put("secret", "mask", Schema.NewSecret(), ct);
            await Refresh(ct);
            return;
        }

        // İlk açılışta iki hazır uyarı kuralı gelir; silinirse geri gelmez
        if (snap.General is null)
        {
            foreach (var r in Rule.Defaults) await Put("rule", r.Id, JsonSerializer.Serialize(r), ct);
            await Put("setting", "general", JsonSerializer.Serialize(new General()), ct);
            await Refresh(ct);
            return;
        }

        // Tek parolalı eski kurulum ve ortamdan verilen parola: ilk yönetici hesabı kendiliğinden oluşur, parola aynı kalır
        if (snap.Users!.Count == 0 && (snap.PasswordHash.Length > 0 || _s.AdminPassword.Length > 0))
        {
            await Put("user", FirstUser, JsonSerializer.Serialize(new User(FirstUser, FirstUser, "Admin", "", ["admin"], snap.PasswordHash, true, Schema.NewSecret()[..16], DateTime.UtcNow, [])), ct);
            await Refresh(ct);
            return;
        }

        var text = JsonSerializer.Serialize(snap);
        if (_snap is not null && JsonSerializer.Serialize(_snap) == text) return;
        _snap = snap;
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

    public async Task<(ApiKey Key, string Secret)> CreateKey(string name, string scope, string by, DateTime? expires, CancellationToken ct)
    {
        var secret = $"{Settings.Brand.ToLowerInvariant()[..2]}_{(scope == "ingest" ? "in" : "rd")}_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(20));
        var k = new ApiKey(Guid.NewGuid().ToString("N")[..12], name, scope, Hash(secret), secret[..9] + "…" + secret[^4..], DateTime.UtcNow, by, expires);
        await Put("key", k.Id, JsonSerializer.Serialize(k), ct);
        await Refresh(ct);
        return (k, secret);
    }

    public async Task DeleteKey(string id, CancellationToken ct) { await Put("key", id, "{}", ct, deleted: true); await Refresh(ct); }

    /// <summary>Anahtarın kapsamını döndürür ("ingest", "read"); geçersizse null.</summary>
    public string? Scope(string secret)
    {
        if (secret.Length is 0 or > 200) return null;
        if (_s.IngestKey.Length > 0 && Same(secret, _s.IngestKey)) return "ingest";
        return Find(secret)?.Scope;
    }

    public Actor? KeyActor(string secret) => Find(secret) is { } k ? new("key:" + k.Id, k.Name, k.Scope == "read" ? Perm.ReadKey : Perm.IngestKey, null) : Scope(secret) == "ingest" ? new("key:env", "INGEST_KEY", Perm.IngestKey, null) : null;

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

    /// <summary>Oturum çerezi: kullanıcı, bitiş, imza. Damga imzanın içindedir; parola değişince ya da "her yerden çıkış" denince eski çerezler geçersiz olur.</summary>
    public string NewSession(User u) { var v = u.Id + "." + DateTimeOffset.UtcNow.AddDays(14).ToUnixTimeSeconds(); return v + "." + Sign(v, u); }
    public User? SessionUser(string? cookie)
    {
        if (_snap is null || cookie?.Split('.') is not [var id, var exp, var sig] || !long.TryParse(exp, out var t) || t <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return null;
        return Users.FirstOrDefault(x => x.Id == id) is { Active: true } u && Same(sig, Sign(id + "." + exp, u)) ? u : null;
    }

    public Actor ActorOf(User u) => new(u.Id, u.Name.Length > 0 ? u.Name : u.UserName, Roles.Where(r => u.Roles.Contains(r.Id)).SelectMany(r => r.Permissions).ToHashSet(), u);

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
