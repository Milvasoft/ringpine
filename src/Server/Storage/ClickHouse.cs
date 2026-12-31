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
}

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

    private static void Mark(DbHost h, int state, string error) { h.State = state; h.Error = error.Split('\n')[0] is { Length: > 200 } e ? e[..200] : error.Split('\n')[0]; }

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
                else if (was < 2 && N("late") > 10) Mark(h, 1, $"catching up, {N("late"):0} s behind");
                else
                {
                    // Ayarlar okunup geri yazılır: eskisini okumamak için sıradaki kayıtların gelmesi beklenir
                    if (was < 2 && N("meta") > 0) { Mark(h, 1, "catching up"); await Run(h, $"SYSTEM SYNC REPLICA {Db}.meta LIGHTWEIGHT", limit.Token); }
                    Mark(h, 2, "");
                }
                return was == 0 || h.Bare;
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or IOException or OperationCanceledException or ClickHouseException) { if (h.Error != "catching up") Mark(h, 0, e.Message); return false; }
        }));
        return back.Any(b => b);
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
    public Task Execute(string sql, CancellationToken ct = default, string extra = "", IReadOnlyDictionary<string, object>? args = null, int shard = 0) =>
        Try(shard, false, async h => { if (sql.StartsWith("INSERT INTO ", StringComparison.Ordinal)) Whole(h); await Run(h, sql, ct, extra, args); return true; }, ct);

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

    /// <summary>Bir partiyi tek blok olarak yazar. Aynı token aynı parçaya ikinci kez gelirse, başka kopyadan da gelse, ClickHouse onu yok sayar.</summary>
    public Task Insert(string table, string columns, Func<HttpContent> rows, string token, int shard, CancellationToken ct)
    {
        var sql = Uri.EscapeDataString($"INSERT INTO {Db}.{table} ({columns}) FORMAT RowBinary");
        // Üç ve daha çok kopyada satır, çoğunluğa ulaşmadan yazılmış sayılmaz: bir sunucu tamamen kaybolsa da veri kaybolmaz
        var quorum = _shards[shard].Length > 2 ? "&insert_quorum=auto&insert_quorum_timeout=20000" : "";
        // Her tablo Keeper'a ayrı yazar; art arda beklemek yerine birlikte beklerler
        if (Cluster) quorum += "&parallel_view_processing=1";
        // Onarılmamış kopya: hiç gönderilmemiş sayılır, parti sağlam bir parçaya gidebilir ya da kuyrukta bekler
        if (Active(shard).Bare) throw new HttpRequestException(HttpRequestError.ConnectionError, "tables are missing");
        return Try(shard, true, async h =>
        {
            Whole(h);
            using var q = Request(h, $"query={sql}&insert_deduplication_token={Uri.EscapeDataString(token)}&insert_deduplicate=1&deduplicate_blocks_in_dependent_materialized_views=1&async_insert=0&input_format_parallel_parsing=0&max_insert_block_size=20000000&max_partitions_per_insert_block=5000&wait_end_of_query=1&http_max_field_value_size=1048576{quorum}", rows());
            var began = System.Diagnostics.Stopwatch.GetTimestamp();
            using var r = await _http.SendAsync(q, ct);
            await Check(r, ct);
            Timing.Insert.Since(began);
            return true;
        }, ct);
    }
}
