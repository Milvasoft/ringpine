using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LogServer.Storage;

public sealed record ApiKey(string Id, string Name, string Scope, string Hash, string Hint, DateTime Created);

/// <summary>
/// Anahtar ve ayar kayıtları. Giriş yolu veritabanına sormaz: bellekteki kopyayı kullanır, kopya diskte de durur.
/// Böylece veritabanı kapalıyken sunucu yeniden başlasa bile log kabul etmeyi sürdürür.
/// </summary>
public sealed class MetaStore(ClickHouse ch, Settings settings, ILogger<MetaStore> log)
{
    private sealed record Snapshot(List<ApiKey> Keys, string SigningKey, string MaskKey, string PasswordHash);

    private readonly ClickHouse _ch = ch;
    private readonly Settings _s = settings;
    private readonly ILogger<MetaStore> _log = log;
    private readonly string _file = Path.Combine(settings.DataDir, "meta-cache.json");
    private volatile Snapshot? _snap;
    private readonly ConcurrentDictionary<string, (string? Scope, Snapshot Of)> _checked = new();

    public bool Ready => _snap is not null;
    public string SigningKey => _snap!.SigningKey;
    public byte[] MaskKeyBytes => Encoding.UTF8.GetBytes(_s.MaskKey.Length > 0 ? _s.MaskKey : _snap!.MaskKey);
    public bool HasPassword => _s.AdminPassword.Length > 0 || _snap?.PasswordHash.Length > 0;
    public IReadOnlyList<ApiKey> Keys => _snap?.Keys ?? [];

    public void LoadCache()
    {
        if (!File.Exists(_file)) return;
        try { _snap = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(_file)); }
        catch (Exception e) when (e is JsonException or IOException) { _log.LogWarning(e, "Could not read the metadata cache"); }
    }

    public async Task Refresh(CancellationToken ct)
    {
        var rows = await _ch.Query($"SELECT kind, key, value FROM {_ch.Db}.meta FINAL WHERE deleted = 0 AND kind IN ('key', 'secret') ORDER BY key", null, ct);
        string Secret(string name) => rows.FirstOrDefault(r => r.GetProperty("kind").GetString() == "secret" && r.GetProperty("key").GetString() == name) is { ValueKind: JsonValueKind.Object } r ? r.GetProperty("value").GetString()! : "";
        var keys = rows.Where(r => r.GetProperty("kind").GetString() == "key").Select(r => JsonSerializer.Deserialize<ApiKey>(r.GetProperty("value").GetString()!)!).ToList();
        var snap = new Snapshot(keys, Secret("signing"), Secret("mask"), Secret("password"));
        if (snap.SigningKey.Length == 0 || snap.MaskKey.Length == 0)
        {
            if (snap.SigningKey.Length == 0) await Put("secret", "signing", Schema.NewSecret(), ct);
            if (snap.MaskKey.Length == 0) await Put("secret", "mask", Schema.NewSecret(), ct);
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

    public async Task<(ApiKey Key, string Secret)> CreateKey(string name, string scope, CancellationToken ct)
    {
        var secret = $"{Settings.Brand.ToLowerInvariant()[..2]}_{(scope == "ingest" ? "in" : "rd")}_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(20));
        var k = new ApiKey(Guid.NewGuid().ToString("N")[..12], name, scope, Hash(secret), secret[..9] + "…" + secret[^4..], DateTime.UtcNow);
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
        if (_snap is not { } snap) return null;
        if (_checked.TryGetValue(secret, out var hit) && ReferenceEquals(hit.Of, snap)) return hit.Scope;
        var h = Hash(secret);
        var scope = snap.Keys.FirstOrDefault(k => k.Hash == h)?.Scope;
        if (scope is not null) _checked[secret] = (scope, snap); // yalnızca geçerli anahtarlar tutulur, saldırgan belleği dolduramaz
        return scope;
    }

    public async Task SetPassword(string password, CancellationToken ct)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var h = Rfc2898DeriveBytes.Pbkdf2(password, salt, 210_000, HashAlgorithmName.SHA512, 32);
        await Put("secret", "password", Convert.ToHexStringLower(salt) + "." + Convert.ToHexStringLower(h), ct);
        await Refresh(ct);
    }

    public bool CheckPassword(string password)
    {
        if (_s.AdminPassword.Length > 0) return Same(password, _s.AdminPassword);
        if (_snap?.PasswordHash.Split('.') is not [var salt, var hash]) return false;
        return CryptographicOperations.FixedTimeEquals(Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromHexString(salt), 210_000, HashAlgorithmName.SHA512, 32), Convert.FromHexString(hash));
    }

    /// <summary>Oturum çerezi. Parola değişince eski oturumlar geçersiz olur.</summary>
    public string NewSession() { var exp = DateTimeOffset.UtcNow.AddDays(14).ToUnixTimeSeconds().ToString(); return exp + "." + Sign(exp); }
    public bool CheckSession(string? c) => _snap is not null && c?.Split('.') is [var exp, var sig] && long.TryParse(exp, out var t) && t > DateTimeOffset.UtcNow.ToUnixTimeSeconds() && Same(sig, Sign(exp));

    private string Sign(string v) => Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(SigningKey), Encoding.UTF8.GetBytes($"session:{v}:{(_s.AdminPassword.Length > 0 ? Hash(_s.AdminPassword) : _snap!.PasswordHash)}")));
    private static string Hash(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    private static bool Same(string a, string b) => CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(a)), SHA256.HashData(Encoding.UTF8.GetBytes(b)));
}
