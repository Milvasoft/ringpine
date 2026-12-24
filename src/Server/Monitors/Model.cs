using LogServer.Storage;

namespace LogServer.Monitors;

/// <param name="Kind">heartbeat: işin kendisi haber verir. http, ws, tcp, ping, dns ve Handshake.Ports içindekiler: sunucu dışarıya bakar.</param>
/// <param name="Hash">Heartbeat adresindeki gizli parçanın özeti; adresin kendisi saklanmaz.</param>
/// <param name="Since">Tanımın bu hali ne zamandır geçerli. Zamanlaması değişen ya da yeniden açılan iş, eski duruma göre gecikmiş sayılmaz.</param>
/// <param name="WriteLog">Başarısızlık log satırı olarak da yazılır.</param>
public sealed record Watch(string Id, string Name, string Kind, bool Enabled, string Project, string Service, string Env, string[] Channels, DateTime Since, bool WriteLog = false, Schedule? Schedule = null, Target? Target = null, string Hash = "", string[]? Tags = null)
{
    public string RuleId => "mon:" + Id;
    public string CertRule => "cert:" + Id;
}

/// <param name="Every">Dakika; Cron boşsa geçerlidir.</param>
/// <param name="Grace">Beklenen zamandan sonra bu kadar dakika daha beklenir.</param>
/// <param name="MaxRun">Başladığını bildiren iş bu kadar dakikada bitmezse uyarılır; 0: bakılmaz.</param>
public sealed record Schedule(int Every, string Cron, string Zone, int Grace, int MaxRun);

/// <param name="Url">http, ws: adres. ping, dns: ad. Öbürleri: ad:kapı.</param>
/// <param name="Expect">Kabul edilen durum kodları: "200-299, 401"</param>
/// <param name="Contains">http: yanıtta geçmesi gereken metin. dns: kayıtlardan birinde.</param>
/// <param name="Headers">Başlıkların adları, satır satır; değerleri Vault içindedir.</param>
/// <param name="Vault">Şifreli sırlar (<see cref="Monitors.Vault"/>). Dışarıya hiç verilmez.</param>
/// <param name="JsonPath">Yanıttaki değerin yolu; JsonValue boşsa değerin bulunması yeter.</param>
/// <param name="Resolver">Sorulacak DNS sunucusu; boşsa makineninki.</param>
/// <param name="CertDays">Sertifikanın bitmesine bu kadar gün kala uyarılır; 0: bakılmaz.</param>
public sealed record Target(string Url, string Method = "GET", string Expect = "200-299", string Contains = "", int Timeout = 10, int Every = 60, int CertDays = 14, bool AnyCert = false,
    string Headers = "", string Body = "", string User = "", string Vault = "", string JsonPath = "", string JsonValue = "", string Record = "", string Resolver = "");

/// <summary>Yoklamanın sırları.</summary>
public sealed record Vault(string Password = "", Dictionary<string, string>? Headers = null)
{
    public static Vault? Open(Access.Protector p, Target t)
    {
        try { return t.Vault.Length > 0 && p.Reveal(t.Vault) is { Length: > 0 } v ? System.Text.Json.JsonSerializer.Deserialize<Vault>(v) : null; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    public string Close(Access.Protector p) => Password.Length == 0 && Headers is not { Count: > 0 } ? "" : p.Protect(System.Text.Json.JsonSerializer.Serialize(this));
}

/// <summary>Bir istek yüzdesi hedefi.</summary>
/// <param name="Source">logs: süresi yazılmış log satırları. traces: gelen istek adımları.</param>
/// <param name="LimitMs">0: hatasız istekler sayılır. Değilse bu süreden kısa olanlar.</param>
/// <param name="Percent">Hedef, ör. 99.9</param>
/// <param name="Data">Dakikalık sayımların anahtarı; ölçülen şey değişince yenilenir, eski sayımlar karışmaz.</param>
public sealed record Slo(string Id, string Name, bool Enabled, string Project, string Service, string Env, string Source, int LimitMs, double Percent, int Days, bool Alert, string[] Channels, string Data, DateTime Created)
{
    public string RuleId => "slo:" + Id;
}

/// <summary>Tanımların kısa ömürlü kopyası. Ping adresi her çağrıda veritabanına gitmesin, bilinmeyen adresle de zorlanamasın diye.</summary>
public sealed class Watches(MetaStore meta)
{
    public const string Kind = "monitor", SloKind = "slo";
    private readonly MetaStore _meta = meta;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<string, Watch> _all = [], _hashes = [];
    private List<Slo> _slos = [];
    private DateTime _read, _failed;

    /// <exception cref="HttpRequestException">Hiç okunamadıysa; okunmuş olan tanımlar veritabanı kapalıyken de geçerlidir.</exception>
    public async Task Fresh(int seconds, CancellationToken ct)
    {
        if (_read > DateTime.UtcNow.AddSeconds(-seconds)) return;
        await _gate.WaitAsync(ct);
        try
        {
            if (_read > DateTime.UtcNow.AddSeconds(-seconds)) return;
            // Veritabanı kapalıyken sıradaki her çağrı onu yeniden beklemesin
            if (seconds > 0 && _failed > DateTime.UtcNow.AddSeconds(-1)) { if (_read != default) return; throw new HttpRequestException("database_unavailable"); }
            try
            {
                // Silinmiş kanalın kimliği kayıtta kalmış olabilir; var görünüp kimseye haber vermesin
                var there = (await _meta.List("channel", ct)).Select(x => x.Key).ToHashSet();
                string[] Real(string[] c) => c.All(there.Contains) ? c : [.. c.Where(there.Contains)];
                var all = (await Read<Watch>(Kind, ct)).ConvertAll(x => x with { Channels = Real(x.Channels ?? []) });
                _slos = (await Read<Slo>(SloKind, ct)).ConvertAll(x => x with { Channels = Real(x.Channels ?? []) });
                (_all, _hashes) = (all.ToDictionary(x => x.Id), all.Where(x => x.Hash.Length > 0).ToDictionary(x => x.Hash));
                _read = DateTime.UtcNow;
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or ClickHouseException or TaskCanceledException) { _failed = DateTime.UtcNow; if (_read == default) throw; }
        }
        finally { _gate.Release(); }
    }

    private async Task<List<T>> Read<T>(string kind, CancellationToken ct) => [.. (await _meta.List(kind, ct)).Select(x => System.Text.Json.JsonSerializer.Deserialize<T>(x.Value)!)];

    /// <summary>Projede tanım var mı?</summary>
    public static async Task<bool> Uses(MetaStore meta, string project, CancellationToken ct) => (await meta.List(Kind, ct)).Concat(await meta.List(SloKind, ct)).Any(x => x.Value.GetProperty("Project").GetString() == project);

    public ICollection<Watch> All => _all.Values;
    public List<Slo> Slos => _slos;
    public Watch? ByHash(string hash) => _hashes.GetValueOrDefault(hash);

    public async Task Save(Watch x, CancellationToken ct) { await _meta.Put(Kind, x.Id, System.Text.Json.JsonSerializer.Serialize(x), ct); await Fresh(0, ct); }
    /// <summary>Çok kaydı tek yazmada saklar: yarıda kesilen içe aktarma, adresi hiç gösterilmemiş işler bırakmasın.</summary>
    public async Task Save(IEnumerable<Watch> all, CancellationToken ct) { await _meta.PutAll(all.Select(x => (Kind, x.Id, System.Text.Json.JsonSerializer.Serialize(x), false)), ct); await Fresh(0, ct); }
    public async Task Save(Slo x, CancellationToken ct) { await _meta.Put(SloKind, x.Id, System.Text.Json.JsonSerializer.Serialize(x), ct); await Fresh(0, ct); }
    public async Task Delete(string kind, string id, CancellationToken ct) { await _meta.Put(kind, id, "{}", ct, deleted: true); await Fresh(0, ct); }
}
