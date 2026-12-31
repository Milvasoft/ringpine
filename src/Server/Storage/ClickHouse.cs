using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace LogServer.Storage;

/// <summary>ClickHouse'un döndürdüğü hata. <see cref="Permanent"/> ise aynı veriyi yeniden göndermek işe yaramaz.</summary>
public sealed class ClickHouseException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
    public bool Permanent => Code is 6 or 26 or 27 or 33 or 41 or 53 or 72 or 117 or 130 or 131;
    public bool TimedOut => Code is 159 or 160;
    public bool OutOfMemory => Code is 241;
    /// <summary>Sunucu Keeper'a ulaşamadığı için yazmaya kapalı.</summary>
    public bool ReadOnly => Code is 242 or 225;
}

/// <summary>Veritabanı sunucularından biri.</summary>
public sealed class DbHost(int shard, int replica, string url)
{
    public int Shard { get; } = shard;
    public int Replica { get; } = replica;
    public string Url { get; } = url;
    public string Name { get; } = new Uri(url).Authority;
    /// <summary>2: iyi. 1: açık ama geride ya da yazmaya kapalı. 0: ulaşılamıyor.</summary>
    public int State = 2;
    /// <summary>Tablosu ya da görünümü eksik: diskini kaybetmiş ve henüz onarılmamış. Buraya yazılan satır sayaçlara geçmezdi, bu yüzden yazılmaz.</summary>
    public volatile bool Bare;
    /// <summary>Tabloların kaç kez tamamlandığı.</summary>
    public int Repaired;
    public void Complete() { Interlocked.Increment(ref Repaired); Bare = false; }
    public string Error = "";
    public long Tried;

    // ---- iki kopyalı parçada
    /// <summary>Kopya geri geliyor: yeni satırları ikisi de alır, eksikleri henüz tamamlanmadı.</summary>
    public volatile bool Joining;
    /// <summary>Eksiği olmadığına en az bir kez bakıldı.</summary>
    public bool Full;
    /// <summary>Yeni satırları zamanında almadığı için kaç kez bırakıldığı.</summary>
    public int Drops;
    /// <summary>Bırakılan kopya bu andan önce yeniden denenmez. Hep geç kalan kopya yazmayı sürekli bekletmesin diye ara her seferinde uzar.</summary>
    public long RetryAt;
    public int Pause;
    /// <summary>Süren eşitleme.</summary>
    public Task Sync = Task.CompletedTask;
    public long FullAt;
    /// <summary>Sunucuya ulaşılamadığı anlaşılınca yarıda kalan yazmaları keser.</summary>
    public CancellationTokenSource Gone = new();
}

/// <summary>Satırları yalnızca ulaşılamayan bir sunucuda olabileceği için bırakılmayan parti.</summary>
public sealed class Held(int shard)
{
    public int Shard { get; } = shard;
    /// <summary>Yeniden yazılmaya başlandı. Yarıda kaldıysa satırlar yerinde, sayaçları eksik olabilir: aynı belirteçle bitene kadar yinelenir.</summary>
    public bool Again { get; set; }
}

/// <summary>Bir partinin ilk satırını bulan koşul.</summary>
public sealed record FirstRow(string Where, IReadOnlyDictionary<string, object> Args);

/// <summary>
/// ClickHouse HTTP istemcisi. Değerler her zaman parametre olarak gider, SQL metnine eklenmez.
/// Adres birden fazlaysa küme olur: "," aynı veriyi tutan kopyaları, ";" veriyi paylaşan parçaları ayırır. Her parçada hep ilk sağlam kopya kullanılır;
/// böylece yazılan satır hemen ardından okunabilir. Ayar, kullanıcı ve bildirim kayıtları yalnızca ilk parçadadır.
/// </summary>
public sealed class ClickHouse
{
    /// <summary>Parçalara dağıtılan tablolar. Birden çok parça varsa okurken "_all" veritabanındaki ortak görünümleri kullanılır.</summary>
    public static readonly string[] Spread = ["logs", "patterns", "pattern_minutes", "durations", "versions", "metrics", "spans", "requests", "host_minutes", "host_tens", "host_now", "clock_logs", "clock_spans"];

    private readonly Settings _s;
    private readonly DbHost[][] _shards;
    private readonly System.Text.RegularExpressions.Regex _spread;
    private readonly HttpClient _http = Client(TimeSpan.FromMinutes(2)), _slow = Client(Timeout.InfiniteTimeSpan);

    public ClickHouse(Settings settings)
    {
        _s = settings;
        _shards = [.. settings.ClickHouseUrl.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select((s, i) => s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select((u, j) => new DbHost(i, j, u.TrimEnd('/'))).ToArray())];
        Hosts = [.. _shards.SelectMany(s => s)];
        _spread = new($@"\b{Db}\.({string.Join('|', Spread)})\b", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    }

    private static HttpClient Client(TimeSpan timeout) => new(new SocketsHttpHandler { MaxConnectionsPerServer = 64, PooledConnectionLifetime = TimeSpan.FromMinutes(5), AutomaticDecompression = DecompressionMethods.GZip, ConnectTimeout = TimeSpan.FromSeconds(5) }) { Timeout = timeout };

    public string Db => _s.Database;
    /// <summary>İzlerin seyreltilmeye başladığı an; hiç başlamadıysa null.</summary>
    public Func<DateTime?>? Thinned { get; set; }
    public DbHost[] Hosts { get; }
    public int Shards => _shards.Length;
    /// <summary>Birden çok adres varsa tablolar kopyalanır; bunun için veritabanı sunucularında Keeper gerekir.</summary>
    public bool Cluster => Hosts.Length > 1;

    // ---- sunucu seçimi

    public DbHost Active(int shard) => _shards[shard] is [var only] ? only : _shards[shard].OrderByDescending(h => h.State).ThenBy(h => h.State == 0 ? Interlocked.Read(ref h.Tried) : 0).First();

    /// <summary>Bir partinin gideceği parça. Aynı ad hep aynı sırayı verir: yarım kalan parti, sunucu yeniden açılınca da aynı yere gider. Kapalı parça atlanır.</summary>
    public int Pick(string name) => Shards == 1 ? 0 : Enumerable.Range(0, Shards).OrderByDescending(i => _shards[i].Any(h => h.State == 2)).ThenBy(i => System.IO.Hashing.XxHash3.HashToUInt64(Encoding.UTF8.GetBytes($"{name}/{i}"))).First();

    /// <summary>İstek hiç gitmediyse doğrudur; başka bir sunucuda denemek iki kez yazmaz.</summary>
    public static bool NeverSent(Exception e) => e is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError } || e is TaskCanceledException { InnerException: TimeoutException { InnerException: null } } t && t.Message.Contains("ConnectTimeout", StringComparison.Ordinal);

    /// <param name="again">İş yarıda kalmış olsa da başka kopyada baştan yapılabilir mi (okuma, ya da tekrarı ayıklanan yazma)?</param>
    private async Task<T> Try<T>(int shard, bool again, Func<DbHost, Task<T>> run, CancellationToken ct)
    {
        var maybe = false; // önceki denemelerden biri yarıda kaldı: iş yapılmış olabilir
        for (var left = _shards[shard].Length - 1; ; left--)
        {
            var h = Active(shard);
            Interlocked.Exchange(ref h.Tried, Environment.TickCount64);
            try { return await run(h); }
            catch (Exception e) when (Cluster && !ct.IsCancellationRequested && (e is HttpRequestException or IOException || NeverSent(e)))
            {
                Mark(h, 0, e.Message);
                if (left <= 0 && maybe) throw new IOException(e.Message, e);
                if (left <= 0 || !(again || NeverSent(e))) throw;
                maybe |= !NeverSent(e);
            }
            catch (ClickHouseException e) when (Cluster && e.ReadOnly)
            {
                Mark(h, 1, e.Message);
                if (left <= 0) throw;
                maybe = true;
            }
        }
    }

    private static void Mark(DbHost h, int state, string error)
    {
        h.State = state;
        if (state == 0) h.Joining = false;
        h.Error = error.Split('\n')[0] is { Length: > 200 } e ? e[..200] : error.Split('\n')[0];
    }

    /// <summary>
    /// Kümedeki her sunucuya bakar. Geri gelen kopya, eksik satırları alana kadar kullanılmaz.
    /// Kapalıyken geri gelen ya da tablosu, görünümü eksik olan varsa doğru döner: <see cref="Schema.Apply"/> çalışmalıdır.
    /// </summary>
    /// <param name="swapping">Geri yükleme sürüyor mu? Tablolar yer değiştirirken eksik görünür; bu, onarılacak bir kopya demek değildir.</param>
    public async Task<bool> Watch(Func<bool> swapping, CancellationToken ct)
    {
        if (!Cluster) return false;
        var need = Schema.Names(_s);
        var back = await Task.WhenAll(Hosts.Select(async h =>
        {
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(8));
                var seen = Volatile.Read(ref h.Repaired);
                var r = (await Read(h, "SELECT (SELECT count() FROM system.tables WHERE database = {db:String} AND name IN ({need:Array(String)})) AS n, max(absolute_delay) AS late, max(is_readonly OR is_session_expired) AS ro, sumIf(inserts_in_queue, table = 'meta') AS meta FROM system.replicas WHERE database = {db:String}", new Dictionary<string, object> { ["db"] = Db, ["need"] = need }, 6, limit.Token))[0];
                double N(string k) => double.Parse(r.GetProperty(k).ToString(), CultureInfo.InvariantCulture);
                var was = h.State;
                // Bakış sürerken kurulum bittiyse sayı eskidir
                if (seen == Volatile.Read(ref h.Repaired)) h.Bare = N("n") < need.Length && !swapping();
                if (N("ro") > 0) Mark(h, 1, "Keeper is not reachable, the server accepts no writes");
                else if (h.Bare) Mark(h, 1, "tables are missing");
                else if (Pair(h.Shard) && was == 1 && Environment.TickCount64 < h.RetryAt) { }
                else if (was < 2 && N("late") > 10) Mark(h, 1, $"catching up, {N("late"):0} s behind");
                else if (Pair(h.Shard)) Join(h, was, ct);
                else
                {
                    // Ayarlar okunup geri yazılır: eskisini okumamak için sıradaki kayıtların gelmesi beklenir
                    if (was < 2 && N("meta") > 0) { Mark(h, 1, "catching up"); await Run(h, $"SYSTEM SYNC REPLICA {Db}.meta LIGHTWEIGHT", limit.Token); }
                    Mark(h, 2, "");
                }
                return was == 0 || h.Bare;
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or IOException or OperationCanceledException or ClickHouseException) { if (h.Error != "catching up" || Pair(h.Shard)) { Mark(h, 0, e.Message); Interlocked.Exchange(ref h.Gone, new()).Cancel(); } return false; }
        }));
        return back.Any(b => b);
    }

    // ---- iki kopya: satır ikisine de ulaşınca yazılmış sayılır
    // Bunun için insert_quorum kullanılmaz. Oylama yarım kalırsa ClickHouse, yazan sunucu kısa süre kapandığında satırı geri alır (tek kopyayla yeniden yazılmış olsa bile),
    // o arada birleştirilmişse geri almaz ama belirteci unutur: satır ya kaybolur ya çiftlenir. Burada satır oylamasız yazılır, sonra ötekine ulaşması beklenir.

    /// <summary>İki kopya varken ikinci kopya en çok bu kadar beklenir; sonra tek kopyaya yazılır.</summary>
    private const int ConfirmSeconds = 10;
    /// <summary>Geri gelen kopyanın eksiklerini tamamlaması en çok bu kadar sürer; sonra baştan denenir, o arada alınan satırlar yerinde kalır.</summary>
    private const int JoinSeconds = 110;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, int> _alone = new(); // ikinci kopyayı beklemeden süren yazmalar
    private readonly Dictionary<(DbHost, string), Round> _rounds = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string[]> _fed = new();
    private long _writes;

    private sealed class Round { public Task Running = Task.CompletedTask; public Task? Next; }

    private bool Pair(int shard) => _shards[shard].Length == 2;
    private DbHost Other(DbHost h) => _shards[h.Shard][1 - h.Replica];
    /// <summary>Kopya yeni satırları alıyor mu? Alıyorsa beklenir.</summary>
    internal static bool Takes(DbHost h) => (h.State == 2 || h.Joining) && !h.Bare;
    /// <summary>Kopyanın başka bir sunucuda olmayan satırları olabilir ya da eksikleri var: veri şu an tek kopyada.</summary>
    public bool Away(DbHost h) => h.State == 0 || h.State == 1 && Pair(h.Shard);

    /// <summary>Kopya yeni satırları zamanında almadı: tamamlanana kadar beklenmez, yazma tek kopyayla sürer.</summary>
    internal static void Drop(DbHost h, string error)
    {
        lock (h)
        {
            if (!Takes(h)) return; // aynı anda bekleyen başka bir yazma söylemiş
            var now = Environment.TickCount64;
            h.Pause = h.Pause == 0 || h.State == 2 && now - h.FullAt > 600_000 ? 10_000 : Math.Min(h.Pause * 2, 300_000);
            h.RetryAt = now + h.Pause;
            Interlocked.Increment(ref h.Drops);
            h.Joining = false;
            Mark(h, 1, "Does not take new lines in time, they are written to one copy: " + error);
        }
    }

    /// <summary>
    /// Geri gelen kopyayı ikinci kopya yapar. Önce yeni satırlar ikisine birden yazılmaya başlar, sonra o ana kadar tek kopyaya yazılanların gelmesi beklenir;
    /// böylece "çalışıyor" görünen kopyada eksik satır yoktur. Eşitleme uzun sürebilir: denetim onu beklemez, sürerken yenisini de başlatmaz.
    /// </summary>
    private void Join(DbHost h, int was, CancellationToken ct)
    {
        // Açılışta etkin kopya zaten tam sayılır; ötekinin geride olup olmadığına bakılır
        if (was == 2 && (h.Full || Active(h.Shard) == h)) { h.Full = true; return; }
        if (was < 2) Mark(h, 1, "catching up");
        if (h.Sync.IsCompleted) h.Sync = Task.Run(() => Go(h, ct), CancellationToken.None);
    }

    private async Task Go(DbHost h, CancellationToken stop)
    {
        var drops = Volatile.Read(ref h.Drops);
        // Bu arada kapandıysa ya da diski boş geri geldiyse baştan başlanır
        bool Lost() => h.State == 0 || h.Bare;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromSeconds(JoinSeconds));
        try
        {
            // Hiç satır almayan kopya yazmaları bekletmesin: önce kendi başına yetişebildiğine bakılır
            await All();
            if (Lost()) return;
            h.Joining = true;
            var open = _alone.Where(x => x.Value == h.Shard).Select(x => x.Key).ToArray();
            while (open.Any(_alone.ContainsKey)) await Task.Delay(20, limit.Token);
            await All();
        }
        catch (Exception e) when (e is ClickHouseException or HttpRequestException or IOException or OperationCanceledException)
        {
            lock (h) { h.Joining = false; if (h.State == 2 && !h.Full) Mark(h, 1, "catching up"); }
            return;
        }
        lock (h)
        {
            if (drops != h.Drops || !h.Joining || Lost()) return;
            (h.Joining, h.Full, h.FullAt) = (false, true, Environment.TickCount64);
            Mark(h, 2, "");
        }

        async Task All() => await Task.WhenAll((await Read(h, "SELECT table AS t FROM system.replicas WHERE database = {db:String}", new Dictionary<string, object> { ["db"] = Db }, 20, limit.Token))
            .Select(t => Run(h, $"SYSTEM SYNC REPLICA {Db}.{t.GetProperty("t").GetString()} LIGHTWEIGHT", limit.Token, $"&receive_timeout={JoinSeconds}&max_execution_time={JoinSeconds}")));
    }

    /// <summary>Kopya, bu çağrıdan önce yazılmış satırların hepsini alınca biter. Aynı anda soranlar tek beklemeyi paylaşır.</summary>
    private Task Caught(DbHost h, string table)
    {
        lock (_rounds)
        {
            if (!_rounds.TryGetValue((h, table), out var r)) _rounds[(h, table)] = r = new();
            return r.Next ??= Task.Run(() => Go(r));
        }

        async Task Go(Round r)
        {
            await r.Running.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            lock (_rounds) (r.Running, r.Next) = (r.Next!, null);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(ConfirmSeconds + 2));
            await Run(h, $"SYSTEM SYNC REPLICA {Db}.{table} LIGHTWEIGHT", limit.Token, $"&receive_timeout={ConfirmSeconds}&max_execution_time={ConfirmSeconds}");
        }
    }

    /// <summary>Tek kopyaya yazılmış satırlar için: öteki kopya sağlamsa onun da alması beklenir. Almazsa bırakılır; yazan sunucu bu arada gittiyse sonuç belirsizdir.</summary>
    /// <param name="began">Yazma başlamadan önceki an (<see cref="Environment.TickCount64"/>).</param>
    private async Task Confirm(DbHost h, string table, long began, CancellationToken ct)
    {
        var other = Other(h);
        if (!Takes(other)) return;
        Exception? late = null;
        var asked = Environment.TickCount64;
        try { await Task.WhenAll(Fed(table).Select(t => Caught(other, t))).WaitAsync(TimeSpan.FromSeconds(ConfirmSeconds), ct); }
        catch (Exception e) when (!ct.IsCancellationRequested && e is ClickHouseException or HttpRequestException or IOException or OperationCanceledException or TimeoutException) { late = e; }
        // Yanıt vermesi yetmez: diskiyle yok olan sunucunun yerine bu arada boşu gelmiş olabilir, o zaman öteki kopya da satırı beklemekten vazgeçer.
        // Çabuk biten bekleyişte buna zaman yoktur, bakılmaz.
        if (late is null && Environment.TickCount64 - asked < 1000) return;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(3000);
            var up = double.Parse((await Read(h, "SELECT uptime() AS up", new Dictionary<string, object>(), 3, limit.Token))[0].GetProperty("up").ToString(), CultureInfo.InvariantCulture);
            if (!Stayed(up, Environment.TickCount64 - began)) throw new IOException("it was started again");
        }
        catch (Exception x) when (!ct.IsCancellationRequested && x is ClickHouseException or HttpRequestException or IOException or OperationCanceledException) { throw new HttpRequestException("the database server went away before its replica had the lines", x); /* çağıranlar kopan bağlantı gibi ele alır */ }
        if (late is not null) Drop(other, late.Message);
    }

    /// <summary>Sunucu yazma başladığından beri hep açık mıydı? Süre tam saniyedir, aşağı yuvarlanır; emin olunamıyorsa hayır.</summary>
    internal static bool Stayed(double upSeconds, long sinceMs) => upSeconds * 1000 >= sinceMs;

    /// <summary>Tablo ve onun satırlarından beslenen tablolar.</summary>
    private string[] Fed(string table) => _fed.GetOrAdd(table, t => [t, .. Schema.Fed(t)]);

    /// <summary>Partinin satırları bu kopyada mı?</summary>
    private async Task<bool> Has(DbHost h, string table, FirstRow row, CancellationToken ct) => (await Read(h, $"SELECT 1 AS x FROM {Db}.{table} WHERE {row.Where} LIMIT 1", row.Args, 20, ct)).Count > 0;

    /// <summary><see cref="Insert"/>'in bırakmadığı partiyi bitirmeyi dener.</summary>
    /// <returns>Parti bırakılabilir mi?</returns>
    public async Task<bool> Finish(string table, string columns, Func<HttpContent> rows, string token, int shard, FirstRow row, Held held, CancellationToken ct)
    {
        using var _ = Alone(shard);
        var began = Environment.TickCount64;
        var used = await Try(shard, true, h => Repeat(h, table, columns, rows, token, row, held, ct), ct);
        if (used is null) return false;
        await Confirm(used, table, began, ct);
        return true;
    }

    /// <summary>
    /// Daha önce gönderilmiş olabilecek partiyi yazar. Belirteç Keeper'da, satır sunucudadır: ilk deneme satırı yalnızca giden sunucuya bıraktıysa
    /// aynı belirteçle yazmak burada "zaten var" diye yok sayılır. Bu yüzden satırın kendisine bakılır.
    /// </summary>
    /// <returns>Null: satırın gelip gelmeyeceği henüz belli değil.</returns>
    private async Task<DbHost?> Repeat(DbHost h, string table, string columns, Func<HttpContent> rows, string token, FirstRow row, Held held, CancellationToken ct)
    {
        const string Views = "&parallel_view_processing=1";
        if (!held.Again)
        {
            // Satır burada: yarım kalmış olabilecek sayaçlar tamamlanır
            if (await Has(h, table, row, ct) || await Nothing(h, table, ct) is var none && none && await Has(h, table, row, ct)) { await Send(h, table, columns, rows, token, Views, ct); return h; }
            if (!none) return null;
            // Ya hiç yazılmamıştır ya da onu tutan sunucu diskiyle birlikte yok olmuştur. İkincisinde bu yazma yok sayılır. Görünümlerin belirteçleri de sorulur: sorulmazsa yok sayılan satır sayaçlara yine eklenir
            await Send(h, table, columns, rows, token, Views, ct);
            if (await Has(h, table, row, ct)) return h;
            held.Again = true;
        }

        await Send(h, table, columns, rows, token + "/again", Views, ct);
        return h;
    }

    /// <summary>İkinci kopyayı beklemeden süren yazma. Geri gelen kopya, bunların bitmesini bekler.</summary>
    private Mine Alone(int shard) { var id = Interlocked.Increment(ref _writes); _alone[id] = shard; return new(_alone, id); }
    private readonly struct Mine(System.Collections.Concurrent.ConcurrentDictionary<long, int> all, long id) : IDisposable { public void Dispose() => all.TryRemove(id, out _); }

    /// <summary>
    /// Kopyanın alacağı satır kalmadı mı? Başka sunucudaki satır, o sunucu kapalıyken "gelecek" sayılır; veritabanı ancak onu tutan hiçbir kopya kalmayınca (diski yok olup yerine boşu gelince) vazgeçer.
    /// </summary>
    private async Task<bool> Nothing(DbHost h, string table, CancellationToken ct)
    {
        try { await Caught(h, table).WaitAsync(ct); return true; }
        catch (Exception e) when (!ct.IsCancellationRequested && e is ClickHouseException or OperationCanceledException) { return false; }
    }

    // ---- istekler

    private HttpRequestMessage Request(DbHost h, string query, HttpContent content)
    {
        var r = new HttpRequestMessage(HttpMethod.Post, h.Url + "/?" + query) { Content = content };
        r.Headers.TryAddWithoutValidation("X-ClickHouse-User", _s.ClickHouseUser);
        if (_s.ClickHousePassword.Length > 0) r.Headers.TryAddWithoutValidation("X-ClickHouse-Key", _s.ClickHousePassword);
        return r;
    }

    private static async Task Check(HttpResponseMessage r, CancellationToken ct)
    {
        if (r.IsSuccessStatusCode) return;
        var body = await r.Content.ReadAsStringAsync(ct);
        var code = r.Headers.TryGetValues("X-ClickHouse-Exception-Code", out var h) && int.TryParse(h.First(), out var c) ? c : 0;
        body = Reason(body);
        throw new ClickHouseException(code, body.Length > 1000 ? body[..1000] : body);
    }

    /// <summary>Yanıt başladıktan sonra çıkan hata, boş satır ve "__exception__" işaretiyle, bazen yarım verinin ardından gelir. İleti "Code: " ile başlayan yerdedir.</summary>
    public static string Reason(string body)
    {
        var mark = body.IndexOf("__exception__", StringComparison.Ordinal);
        var at = body.IndexOf("Code: ", mark < 0 ? 0 : mark, StringComparison.Ordinal);
        return at >= 0 && (mark >= 0 || body[..at].Trim().Length == 0) ? body[at..] : body.TrimStart();
    }

    /// <summary>Tek sunucuda çalıştırır. <paramref name="slow"/> ise süre sınırı yoktur.</summary>
    public async Task Run(DbHost h, string sql, CancellationToken ct = default, string extra = "", IReadOnlyDictionary<string, object>? args = null, bool slow = false)
    {
        // Uzun işte bağlantı sessiz kalıp kopmasın diye veritabanı ara ara ilerleme başlığı yollar
        using var q = Request(h, "wait_end_of_query=1" + (slow ? "&max_execution_time=0&send_progress_in_http_headers=1&http_headers_progress_interval_ms=20000" : "") + extra + Args(args), new StringContent(sql));
        using var r = await (slow ? _slow : _http).SendAsync(q, ct);
        await Check(r, ct);
    }

    /// <summary>Tek parçanın etkin kopyasında çalıştırır; parça verilmezse ayarların durduğu ilk parçada.</summary>
    public async Task Execute(string sql, CancellationToken ct = default, string extra = "", IReadOnlyDictionary<string, object>? args = null, int shard = 0)
    {
        var insert = sql.StartsWith("INSERT INTO ", StringComparison.Ordinal);
        if (!insert || !Pair(shard)) { await Try(shard, false, async h => { if (insert) Whole(h); await Run(h, sql, ct, extra, args); return true; }, ct); return; }
        // Bir kopyaya yazılır, sonra ötekinin alması beklenir
        using var _ = Alone(shard);
        var began = Environment.TickCount64;
        var used = await Try(shard, false, async h => { Whole(h); await Run(h, sql, ct, extra, args); return h; }, ct);
        await Confirm(used, sql[(sql.IndexOf('.') + 1)..].Split(' ', 2)[0], began, ct);
    }

    private static void Whole(DbHost h) { if (h.Bare) throw new ClickHouseException(60, "tables are missing"); }

    /// <summary>Her parçanın bir kopyasında: satır silme, bölüm atma, sütun ve süre değişikliği. Diğer kopyalara veritabanı taşır.</summary>
    public async Task OnShards(string sql, CancellationToken ct = default, string extra = "", IReadOnlyDictionary<string, object>? args = null) { for (var i = 0; i < Shards; i++) await Execute(sql, ct, extra, args, i); }

    /// <summary>Ulaşılan her sunucuda: tablo ve veritabanı kurma, silme, ad değiştirme. Bunları veritabanı kopyalara taşımaz.</summary>
    public async Task OnHosts(string sql, CancellationToken ct = default) => await Task.WhenAll(Hosts.Where(h => !Cluster || h.State > 0).Select(h => Run(h, sql, ct)));

    /// <summary>Sorgular girişten ayrı sınırlarla çalışır: süre, bellek ve iş parçacığı tavanı vardır.</summary>
    public Task<List<JsonElement>> Query(string sql, IReadOnlyDictionary<string, object>? args = null, CancellationToken ct = default, int seconds = 20)
    {
        var all = Shards > 1 ? _spread.Replace(sql, Db + "_all.$1") : sql;
        return Try(0, true, h => Read(h, all, args, seconds, ct, All), ct);
    }

    // Parçalar arasındaki IN ve JOIN'ler tek listeyle bütün parçalara gider; kopyalardan yazılanla aynısı okunur
    private string All => Shards > 1 ? "&distributed_product_mode=global&load_balancing=in_order&max_replica_delay_for_distributed_queries=60" : "";

    /// <summary>Aynı sorguyu her parçada çalıştırır, satırları arka arkaya döndürür. Sistem tabloları için.</summary>
    public async Task<List<JsonElement>> QueryShards(string sql, IReadOnlyDictionary<string, object>? args = null, CancellationToken ct = default) =>
        [.. (await Task.WhenAll(Enumerable.Range(0, Shards).Select(i => Try(i, true, h => Read(h, sql, args, 20, ct), ct)))).SelectMany(r => r)];

    public async Task<List<JsonElement>> Read(DbHost h, string sql, IReadOnlyDictionary<string, object>? args, int seconds, CancellationToken ct, string extra = "")
    {
        var u = new StringBuilder("output_format_json_quote_64bit_integers=1&output_format_json_quote_denormals=0&date_time_output_format=iso&wait_end_of_query=1&enable_http_compression=1&readonly=2&cancel_http_readonly_queries_on_client_close=1");
        u.Append("&max_execution_time=").Append(seconds).Append("&max_memory_usage=2000000000&max_bytes_before_external_group_by=800000000&max_bytes_before_external_sort=800000000&priority=2");
        u.Append(extra).Append(Args(args));
        using var q = Request(h, u.ToString(), new StringContent(sql + " FORMAT JSON"));
        q.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        using var r = await _http.SendAsync(q, HttpCompletionOption.ResponseHeadersRead, ct);
        await Check(r, ct);
        await using var s = await r.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(s, cancellationToken: ct);
        Timing.Query.Since(began);
        return doc.RootElement.GetProperty("data").EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private static string Args(IReadOnlyDictionary<string, object>? args) => args is null ? "" : string.Concat(args.Select(a => $"&param_{a.Key}={Uri.EscapeDataString(Param(a.Value))}"));

    /// <summary>Büyük sonucu belleğe almadan karşıya aktarır. Akış ortasında çıkan hata, bağlantıyı yarıda keser.</summary>
    public async Task Stream(string sql, IReadOnlyDictionary<string, object> args, Stream to, int seconds, Func<Task> before, CancellationToken ct)
    {
        if (Shards > 1) sql = _spread.Replace(sql, Db + "_all.$1");
        using var r = await Try(0, true, async h =>
        {
            using var q = Request(h, $"readonly=2&output_format_json_quote_64bit_integers=1&output_format_json_quote_denormals=0&date_time_output_format=iso&http_write_exception_in_output_format=0&max_execution_time={seconds}&max_memory_usage=2000000000&priority=3&cancel_http_readonly_queries_on_client_close=1{All}" + Args(args), new StringContent(sql));
            var x = await _http.SendAsync(q, HttpCompletionOption.ResponseHeadersRead, ct);
            try { await Check(x, ct); } catch { x.Dispose(); throw; }
            return x;
        }, ct);
        await before();
        await using var s = await r.Content.ReadAsStreamAsync(ct);
        await s.CopyToAsync(to, ct);
    }

    /// <summary>Sonucu RowBinary olarak verir; çok sayıda ölçüm JSON'a çevrilmeden okunur.</summary>
    public async Task Binary(string sql, IReadOnlyDictionary<string, object> args, int seconds, Func<Stream, Task> read, CancellationToken ct)
    {
        if (Shards > 1) sql = _spread.Replace(sql, Db + "_all.$1");
        using var r = await Try(0, true, async h =>
        {
            using var q = Request(h, $"readonly=2&wait_end_of_query=1&max_execution_time={seconds}&max_memory_usage=2000000000&max_bytes_before_external_group_by=800000000&priority=2&cancel_http_readonly_queries_on_client_close=1" + All + Args(args), new StringContent(sql + " FORMAT RowBinary"));
            var x = await _http.SendAsync(q, HttpCompletionOption.ResponseHeadersRead, ct);
            try { await Check(x, ct); } catch { x.Dispose(); throw; }
            return x;
        }, ct);
        await using var s = await r.Content.ReadAsStreamAsync(ct);
        await read(s);
    }

    private static string Param(object v) => v switch
    {
        DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture),
        string s => s.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\0", "\\0"),
        IEnumerable<string> l => "[" + string.Join(',', l.Select(x => "'" + x.Replace("\\", "\\\\").Replace("'", "\\'").Replace("\t", "\\t").Replace("\n", "\\n").Replace("\r", "\\r") + "'")) + "]",
        IEnumerable<ulong> l => "[" + string.Join(',', l) + "]",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? "",
    };

    /// <summary>
    /// Bir partiyi tek blok olarak yazar. Aynı token aynı parçaya ikinci kez gelirse, başka kopyadan da gelse, ClickHouse onu yok sayar.
    /// İki kopya sağlamsa satır ikisine de ulaşınca biter; biri zamanında almazsa tek kopyayla sürer.
    /// </summary>
    /// <param name="tried">Bu parti daha önce gönderilmiş olabilir mi?</param>
    /// <param name="first">Partinin ilk satırı. İki kopyada, belirsiz bir denemeden sonra satırların yerinde olduğuna bununla bakılır.</param>
    /// <returns>Null: yazıldı. Değilse parti bırakılmamalı: satırları yalnızca öteki sunucuda ve ona şu an ulaşılamıyor; <see cref="Finish"/> ile bitirilir.</returns>
    public async Task<Held?> Insert(string table, string columns, Func<HttpContent> rows, string token, int shard, CancellationToken ct, bool tried = false, Func<FirstRow>? first = null)
    {
        // Üç ve daha çok kopyada satır, çoğunluğa ulaşmadan yazılmış sayılmaz: bir sunucu tamamen kaybolsa da veri kaybolmaz
        var more = _shards[shard].Length > 2 ? "&insert_quorum=auto&insert_quorum_timeout=20000" : "";
        // Her tablo Keeper'a ayrı yazar; art arda beklemek yerine birlikte beklerler
        if (Cluster) more += "&parallel_view_processing=1";
        // Onarılmamış kopya: hiç gönderilmemiş sayılır, parti sağlam bir parçaya gidebilir ya da kuyrukta bekler
        if (Active(shard).Bare) throw new HttpRequestException(HttpRequestError.ConnectionError, "tables are missing");
        if (!Pair(shard)) { await Try(shard, true, async h => { await Send(h, table, columns, rows, token, more, ct); return true; }, ct); return null; }

        using var _ = Alone(shard);
        var began = Environment.TickCount64;
        try
        {
            var held = new Held(shard);
            var used = await Try(shard, true, async h =>
            {
                if (tried && first is not null) return await Repeat(h, table, columns, rows, token, first(), held, ct);
                var gone = h.Gone.Token;
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, gone);
                try { await Send(h, table, columns, rows, token, more, limit.Token); return h; }
                catch (OperationCanceledException e) when (gone.IsCancellationRequested && !ct.IsCancellationRequested) { tried = true; throw new HttpRequestException("the database server does not answer", e); }
                catch (Exception e) when (!NeverSent(e)) { tried = true; throw; }
            }, ct);
            if (used is null) return held;
            await Confirm(used, table, began, ct);
            return null;
        }
        catch (Exception e) when (tried && NeverSent(e)) { throw new IOException(e.Message, e); }
    }

    private async Task Send(DbHost h, string table, string columns, Func<HttpContent> rows, string token, string more, CancellationToken ct)
    {
        Whole(h);
        var sql = Uri.EscapeDataString($"INSERT INTO {Db}.{table} ({columns}) FORMAT RowBinary");
        using var q = Request(h, $"query={sql}&insert_deduplication_token={Uri.EscapeDataString(token)}&insert_deduplicate=1&async_insert=0&input_format_parallel_parsing=0&max_insert_block_size=20000000&max_partitions_per_insert_block=5000&wait_end_of_query=1&http_max_field_value_size=1048576&deduplicate_blocks_in_dependent_materialized_views=1{more}", rows());
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        using var r = await _http.SendAsync(q, ct);
        await Check(r, ct);
        Timing.Insert.Since(began);
    }
}
