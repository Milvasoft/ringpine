using System.Security.Cryptography;

namespace LogServer.Storage;

/// <summary>Tabloları kurar ve saklama süresini uygular. Her açılışta güvenle yeniden çalışır.</summary>
public static class Schema
{
    /// <summary>Adımın sunucuya varış anı. Sütun eklenmeden önce yazılan adımlarda sıfırdır.</summary>
    private const string Received = "received DateTime64(3, 'UTC') DEFAULT toDateTime64(0, 3, 'UTC') CODEC(Delta(8), ZSTD(1))";
    private const string Engine = "SETTINGS non_replicated_deduplication_window = 10000";

    /// <summary>
    /// Bir satırdaki rakamlı kelimeler (istek numarası, adres, süre). Neredeyse hepsi tek bir satırda geçer; metin dizininin çoğunu onlar tutardı.
    /// Bu yüzden ayrı, küçük bir dizindedirler. Sorgu aynı ifadeyi yazmalıdır, yoksa dizin kullanılmaz;
    /// işlevlere sabit parametre verilirse (concat ile araya boşluk koymak gibi) indexHint dizini tanımaz.
    /// </summary>
    public const string Numbers = "arrayFilter(t -> match(t, '[0-9]'), arrayConcat(tokens(lower(message)), tokens(lower(exception)), arrayFlatten(arrayMap(x -> tokens(lower(x)), mapValues(attrs)))))";
    private static string Wordy(string x) => $"replaceRegexpAll({x}, '[0-9A-Za-z\\\\x{{80}}-\\\\x{{10FFFF}}]*[0-9][0-9A-Za-z\\\\x{{80}}-\\\\x{{10FFFF}}]*', ' ')";
    /// <summary>Kelime dizinlerinde rakamlı kelime yoktur: onları burada aramak hep boş döner, <see cref="Numbers"/> ile aranırlar.</summary>
    private static readonly string[] TextIndexes =
    [
        $"INDEX i_words message TYPE text(tokenizer = splitByNonAlpha, preprocessor = lower({Wordy("message")}))",
        $"INDEX i_exception_words exception TYPE text(tokenizer = splitByNonAlpha, preprocessor = lower({Wordy("exception")}))",
        $"INDEX i_attr_words mapValues(attrs) TYPE text(tokenizer = splitByNonAlpha, preprocessor = {Wordy("mapValues(attrs)")})",
        $"INDEX i_numbers {Numbers} TYPE bloom_filter(0.01) GRANULARITY 1",
    ];

    public static IEnumerable<string> Statements(Settings s, string db)
    {
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.logs (
              id UInt64 CODEC(Delta(8), ZSTD(1)),
              ts DateTime64(9, 'UTC') CODEC(Delta(8), ZSTD(1)),
              level LowCardinality(String), service LowCardinality(String), env LowCardinality(String), host LowCardinality(String),
              version LowCardinality(String), commit LowCardinality(String),
              pattern_id UInt64 CODEC(ZSTD(1)),
              template String CODEC(ZSTD(1)),
              message String CODEC(ZSTD(1)),
              trace_id String CODEC(ZSTD(1)), span_id String CODEC(ZSTD(1)),
              exception_type LowCardinality(String), exception String CODEC(ZSTD(1)),
              source_file LowCardinality(String), source_line UInt32 CODEC(ZSTD(1)), source_function LowCardinality(String),
              duration_ms Float64 CODEC(ZSTD(1)),
              attrs Map(LowCardinality(String), String) CODEC(ZSTD(1)),
              project LowCardinality(String),
              INDEX i_id id TYPE minmax GRANULARITY 1,
              INDEX i_trace trace_id TYPE bloom_filter(0.001) GRANULARITY 1,
              INDEX i_pattern pattern_id TYPE bloom_filter(0.01) GRANULARITY 1,
              {string.Join(",\n              ", TextIndexes)},
              INDEX i_project project TYPE set(64) GRANULARITY 1
            ) ENGINE = MergeTree PARTITION BY toDate(ts) ORDER BY (toStartOfFiveMinutes(ts), service, ts)
            TTL toDateTime(ts) + INTERVAL {s.RetentionDays} DAY DELETE
            {Engine}, ttl_only_drop_parts = 1
            """;
        // Kalıp başına kalıcı kayıt: "ilk ne zaman, hangi sürümde görüldü" sorusu ham log silindikten sonra da cevaplanır
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.patterns (
              env LowCardinality(String), service LowCardinality(String), pattern_id UInt64,
              template SimpleAggregateFunction(anyLast, String),
              level SimpleAggregateFunction(anyLast, LowCardinality(String)),
              exception_type SimpleAggregateFunction(anyLast, LowCardinality(String)),
              source_file SimpleAggregateFunction(anyLast, LowCardinality(String)),
              source_line SimpleAggregateFunction(anyLast, UInt32),
              source_function SimpleAggregateFunction(anyLast, LowCardinality(String)),
              first_seen SimpleAggregateFunction(min, DateTime64(3, 'UTC')),
              last_seen SimpleAggregateFunction(max, DateTime64(3, 'UTC')),
              total SimpleAggregateFunction(sum, UInt64),
              first_version AggregateFunction(argMin, String, DateTime64(3, 'UTC')),
              first_commit AggregateFunction(argMin, String, DateTime64(3, 'UTC')),
              project LowCardinality(String)
            ) ENGINE = AggregatingMergeTree ORDER BY (env, service, pattern_id, project)
            TTL toDateTime(last_seen) + INTERVAL {s.PatternRetentionDays} DAY DELETE
            {Engine}
            """;
        // Karşılaştırma, histogram ve paket bunu okur; ham log taranmaz
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.pattern_minutes (
              env LowCardinality(String), service LowCardinality(String), minute DateTime('UTC') CODEC(Delta(4), ZSTD(1)),
              level LowCardinality(String), version LowCardinality(String), pattern_id UInt64 CODEC(ZSTD(1)), count UInt64 CODEC(ZSTD(1)), project LowCardinality(String)
            ) ENGINE = SummingMergeTree(count) PARTITION BY toDate(minute) ORDER BY (toStartOfHour(minute), service, env, pattern_id, minute, level, version, project)
            TTL minute + INTERVAL {Math.Max(s.RetentionDays, 90)} DAY DELETE
            {Engine}, ttl_only_drop_parts = 1
            """;
        // Loglardan çıkan metrikler: istek süresi dağılımı
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.durations (
              env LowCardinality(String), service LowCardinality(String), minute DateTime('UTC'),
              count SimpleAggregateFunction(sum, UInt64), slowest SimpleAggregateFunction(max, Float64),
              q AggregateFunction(quantilesTDigest(0.5, 0.95, 0.99), Float64), project LowCardinality(String)
            ) ENGINE = AggregatingMergeTree PARTITION BY toDate(minute) ORDER BY (service, env, minute, project)
            TTL minute + INTERVAL {Math.Max(s.RetentionDays, 90)} DAY DELETE
            {Engine}, ttl_only_drop_parts = 1
            """;
        // Sürüm alanı ilk kez görülünce otomatik deploy kaydı sayılır
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.versions (
              env LowCardinality(String), service LowCardinality(String), version String,
              first_seen SimpleAggregateFunction(min, DateTime64(3, 'UTC')), last_seen SimpleAggregateFunction(max, DateTime64(3, 'UTC')),
              commit SimpleAggregateFunction(max, String), total SimpleAggregateFunction(sum, UInt64), project LowCardinality(String)
            ) ENGINE = AggregatingMergeTree ORDER BY (env, service, version, project)
            {Engine}
            """;
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.metrics (
              ts DateTime64(3, 'UTC') CODEC(Delta(8), ZSTD(1)), name LowCardinality(String), service LowCardinality(String), env LowCardinality(String), host LowCardinality(String),
              kind LowCardinality(String), unit LowCardinality(String), value Float64 CODEC(ZSTD(1)), count UInt64 CODEC(ZSTD(1)), attrs Map(LowCardinality(String), String) CODEC(ZSTD(1)), project LowCardinality(String)
            ) ENGINE = MergeTree PARTITION BY toDate(ts) ORDER BY (name, service, ts)
            TTL toDateTime(ts) + INTERVAL {s.RetentionDays} DAY DELETE
            {Engine}, ttl_only_drop_parts = 1
            """;
        // Hizmete giren her isteğin özeti: izler seyreltilse de istek sayısı ve süreler kesin kalır
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.requests (
              ts DateTime64(3, 'UTC') CODEC(Delta(8), ZSTD(1)), project LowCardinality(String), service LowCardinality(String), env LowCardinality(String), name LowCardinality(String), kind LowCardinality(String),
              duration_ms Float32 CODEC(ZSTD(1)), status LowCardinality(String)
            ) ENGINE = MergeTree PARTITION BY toDate(ts) ORDER BY (service, name, ts)
            TTL toDateTime(ts) + INTERVAL {s.RetentionDays} DAY DELETE
            {Engine}, ttl_only_drop_parts = 1
            """;
        // İz adımları: bir isteğin hangi serviste ne kadar sürdüğü
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.spans (
              ts DateTime64(9, 'UTC') CODEC(Delta(8), ZSTD(1)), trace_id String CODEC(ZSTD(1)), span_id String CODEC(ZSTD(1)), parent_id String CODEC(ZSTD(1)),
              name LowCardinality(String), kind LowCardinality(String), service LowCardinality(String), env LowCardinality(String), host LowCardinality(String), version LowCardinality(String),
              duration_ms Float64 CODEC(ZSTD(1)), status LowCardinality(String), status_message String CODEC(ZSTD(1)),
              attrs Map(LowCardinality(String), String) CODEC(ZSTD(1)), events String CODEC(ZSTD(1)), project LowCardinality(String), {Received},
              INDEX i_trace trace_id TYPE bloom_filter(0.001) GRANULARITY 1
            ) ENGINE = MergeTree PARTITION BY toDate(ts) ORDER BY (service, toStartOfFiveMinutes(ts), name, ts)
            TTL toDateTime(ts) + INTERVAL {Math.Min(s.RetentionDays, 14)} DAY DELETE
            {Engine}, ttl_only_drop_parts = 1
            """;
        // Servis haritasının özeti: dakikada kim kimi kaç kez çağırdı. Aynı dakika yeniden yazılabilir, son yazılış (made) geçerlidir. Yalnızca ilk parçada durur
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.call_minutes (
              minute DateTime('UTC') CODEC(Delta(4), ZSTD(1)), project LowCardinality(String), env LowCardinality(String), service LowCardinality(String),
              dir LowCardinality(String), kind LowCardinality(String), peer String CODEC(ZSTD(1)), peer_project LowCardinality(String), system LowCardinality(String),
              count UInt64 CODEC(ZSTD(1)), errors UInt64 CODEC(ZSTD(1)), q AggregateFunction(quantilesTDigest(0.5, 0.95, 0.99), Float64), made DateTime64(9, 'UTC') CODEC(ZSTD(1))
            ) ENGINE = MergeTree PARTITION BY toDate(minute) ORDER BY (minute, service, env, project)
            TTL minute + INTERVAL {Math.Max(s.RetentionDays, 90)} DAY DELETE
            {Engine}, ttl_only_drop_parts = 1
            """;
        // Sunucu ve kapsayıcı ölçümleri: ham metriklerin dakikalık özeti kısa, on dakikalık özeti uzun saklanır; host_now her ölçümün son değeridir
        foreach (var (table, partition, order, days) in new[] { ("host_minutes", "toDate(minute)", "toStartOfHour(minute), project, host, container, metric, item, part, minute, service", s.HostMinuteDays), ("host_tens", "toYYYYMM(minute)", "project, host, container, metric, item, part, minute, service", s.HostDays) })
            yield return $"""
                CREATE TABLE IF NOT EXISTS {db}.{table} (
                  project LowCardinality(String), service LowCardinality(String), host LowCardinality(String), container LowCardinality(String), metric LowCardinality(String), item LowCardinality(String), part LowCardinality(String),
                  minute DateTime('UTC') CODEC(Delta(4), ZSTD(1)), n SimpleAggregateFunction(sum, UInt64) CODEC(ZSTD(1)), total SimpleAggregateFunction(sum, Float64) CODEC(ZSTD(1)), peak SimpleAggregateFunction(max, Float64) CODEC(ZSTD(1)), latest AggregateFunction(argMax, Float64, DateTime64(3, 'UTC')),
                  at SimpleAggregateFunction(max, DateTime64(3, 'UTC')) CODEC(ZSTD(1))
                ) ENGINE = AggregatingMergeTree PARTITION BY {partition} ORDER BY ({order})
                TTL minute + INTERVAL {days} DAY DELETE
                {Engine}, ttl_only_drop_parts = 1
                """;
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.host_now (
              project LowCardinality(String), service LowCardinality(String), host LowCardinality(String), container LowCardinality(String), metric LowCardinality(String), item LowCardinality(String), part LowCardinality(String),
              seen SimpleAggregateFunction(max, DateTime64(3, 'UTC')), latest AggregateFunction(argMax, Float64, DateTime64(3, 'UTC')), info AggregateFunction(argMax, String, DateTime64(3, 'UTC'))
            ) ENGINE = AggregatingMergeTree ORDER BY (project, host, container, metric, item, part, service)
            TTL toDateTime(seen) + INTERVAL 30 DAY DELETE
            {Engine}
            """;
        // Gönderen başına dakikalık gecikme: satırın zamanı ile varış anı arasındaki en küçük fark (ms). Eksiyse gönderenin saati ileridir. Dakika varış anınındır
        foreach (var table in new[] { "clock_logs", "clock_spans" })
            yield return $"""
                CREATE TABLE IF NOT EXISTS {db}.{table} (
                  project LowCardinality(String), service LowCardinality(String), host LowCardinality(String), minute DateTime('UTC') CODEC(Delta(4), ZSTD(1)),
                  n SimpleAggregateFunction(sum, UInt64) CODEC(ZSTD(1)), early SimpleAggregateFunction(sum, UInt64) CODEC(ZSTD(1)), low SimpleAggregateFunction(min, Int64) CODEC(ZSTD(1))
                ) ENGINE = AggregatingMergeTree PARTITION BY toDate(minute) ORDER BY (toStartOfHour(minute), project, host, service, minute)
                TTL minute + INTERVAL {Math.Max(s.RetentionDays, 90)} DAY DELETE
                {Engine}, ttl_only_drop_parts = 1
                """;
        // Deploy, çözüm, anahtar, ayar: az sayıda kayıt, son yazılan geçerli
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.meta (
              kind LowCardinality(String), key String, value String, deleted UInt8 DEFAULT 0, updated DateTime64(6, 'UTC') DEFAULT now64(6)
            ) ENGINE = ReplacingMergeTree(updated) ORDER BY (kind, key)
            """;
        // Anahtar başına günlük kullanım: kotalar buna bakar
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.usage (
              day Date, key String, project LowCardinality(String), lines UInt64, bytes UInt64
            ) ENGINE = SummingMergeTree ORDER BY (day, key, project)
            TTL day + INTERVAL 400 DAY DELETE
            """;
        // İşleme kuralı başına günlük sayılar: kaç satıra uydu, kaçını attı, kaçında başarısız oldu
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.processing (
              day Date, rule String, matched UInt64, dropped UInt64, failed UInt64
            ) ENGINE = SummingMergeTree ORDER BY (day, rule)
            TTL day + INTERVAL 400 DAY DELETE
            {Engine}
            """;
        // Yüklenen source map'ler: sıkıştırılmış, base64, 1 MB'lık parçalar. Eskiyenleri SourcesJanitor siler, çünkü süre son kullanıma bakar
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.source_maps (
              project LowCardinality(String), service LowCardinality(String), version String, file String, part UInt32,
              parts UInt32, size UInt64, stored UInt64, data String CODEC(ZSTD(1)), created DateTime64(3, 'UTC')
            ) ENGINE = ReplacingMergeTree(created) ORDER BY (project, service, version, file, part)
            """;
        // iOS ve Android derlemelerinin çözülmüş sembolleri; blok ya bir adres aralığı ya da bir Android sınıfıdır
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.symbols (
              project LowCardinality(String), id String, block String, start UInt64, data String CODEC(ZSTD(3)), created DateTime64(3, 'UTC')
            ) ENGINE = ReplacingMergeTree(created) ORDER BY (project, id, block, start)
            SETTINGS index_granularity = 64
            """;
        // Yüklenen dosyaların birleştirilmeyi bekleyen parçaları
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.upload_chunks (
              project LowCardinality(String), sha String, part UInt32, parts UInt32, size UInt64, data String CODEC(NONE), created DateTime DEFAULT now()
            ) ENGINE = MergeTree PARTITION BY toDate(created) ORDER BY (project, sha, part)
            TTL created + INTERVAL 1 DAY DELETE
            """;
        // Uygulama açılışları: çökmesiz oturum oranı bundan çıkar. Açılış ve kapanış aynı satırdır, büyük seq geçerlidir
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.app_sessions (
              project LowCardinality(String), service LowCardinality(String), env LowCardinality(String), version LowCardinality(String), sid String, user String,
              started DateTime64(3, 'UTC'), seq UInt64, total UInt64, errored UInt64, crashed UInt64, abnormal UInt64, seconds Float64
            ) ENGINE = ReplacingMergeTree(seq) PARTITION BY toYYYYMM(started) ORDER BY (project, service, env, version, sid)
            TTL toDateTime(started) + INTERVAL {Math.Max(s.RetentionDays, 90)} DAY DELETE
            """;
        // Bir hatanın geçmişi: yorumlar, durum değişiklikleri, birleştirmeler
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.issue_events (
              project LowCardinality(String), service LowCardinality(String), pattern String, id String, at DateTime64(3, 'UTC'), kind LowCardinality(String),
              actor String, actor_name String, text String, deleted UInt8, updated DateTime64(6, 'UTC') DEFAULT now64(6)
            ) ENGINE = ReplacingMergeTree(updated) ORDER BY (project, service, pattern, id)
            TTL toDateTime(at) + INTERVAL {s.PatternRetentionDays} DAY DELETE
            """;
        // Webhook'la gelen commit'ler; seq geliş sırasıdır
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.commits (
              hook LowCardinality(String), branch LowCardinality(String), sha String, author String, message String, url String, at DateTime64(3, 'UTC'), seq UInt64, files Array(String)
            ) ENGINE = ReplacingMergeTree(seq) ORDER BY (hook, branch, sha)
            TTL toDateTime(intDiv(seq, 1000000)) + INTERVAL 180 DAY DELETE
            """;
        // Süreli paylaşım bağlantıları: o anki görüntü ve anahtarın özeti
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.shares (
              id String, hash String, kind LowCardinality(String), title String, project LowCardinality(String), service LowCardinality(String), actor String, actor_name String,
              created DateTime64(3, 'UTC'), expires DateTime64(3, 'UTC'), revoked UInt8, data String CODEC(ZSTD(3)), updated DateTime64(6, 'UTC') DEFAULT now64(6)
            ) ENGINE = ReplacingMergeTree(updated) ORDER BY id
            TTL toDateTime(expires) DELETE
            """;
        // Kim, ne zaman, neyi değiştirdi
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.activity (
              ts DateTime64(3, 'UTC') DEFAULT now64(3), actor String, actor_name String, action LowCardinality(String), target String, detail String, ip String, ok UInt8
            ) ENGINE = MergeTree PARTITION BY toYYYYMM(ts) ORDER BY ts
            TTL toDateTime(ts) + INTERVAL {Math.Max(s.RetentionDays, 365)} DAY DELETE
            """;
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.notices (
              id String, ts DateTime64(3, 'UTC') DEFAULT now64(3), rule String, kind LowCardinality(String), status LowCardinality(String), data String, project LowCardinality(String), service LowCardinality(String)
            ) ENGINE = ReplacingMergeTree ORDER BY (ts, id)
            TTL toDateTime(ts) + INTERVAL 90 DAY DELETE
            """;
        // Yoklama sonuçları ve işlerin haberleri. İşlerinki uzun saklanır: yılda bir çalışan işin son haberi de bulunmalıdır
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.checks (
              ts DateTime64(3, 'UTC') CODEC(Delta(8), ZSTD(1)), monitor String, kind LowCardinality(String), status LowCardinality(String), ms Float64, code Int32, detail String CODEC(ZSTD(1)), cert DateTime('UTC'), project LowCardinality(String), service LowCardinality(String)
            ) ENGINE = MergeTree PARTITION BY toYYYYMM(ts) ORDER BY (monitor, ts)
            TTL toDateTime(ts) + toIntervalDay(if(kind = 'heartbeat', 400, {s.MonitorRetentionDays})) DELETE
            """;
        // Hedeflerin dakikalık sayımları; aynı dakika geç gelen loglarla yeniden yazılabilir
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.slo_minutes (
              slo String, minute DateTime('UTC'), good UInt64, total UInt64, updated DateTime64(3, 'UTC') DEFAULT now64(3)
            ) ENGINE = ReplacingMergeTree(updated) PARTITION BY toYYYYMM(minute) ORDER BY (slo, minute)
            TTL minute + INTERVAL 40 DAY DELETE
            """;
        // AI istekleri: günlük sınır ve kullanım buradan sayılır. requests: soru, calls: modele giden çağrı
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.ai_calls (
              ts DateTime64(3, 'UTC') DEFAULT now64(3), id String, user String, user_name String, kind LowCardinality(String), model LowCardinality(String), requests UInt32, calls UInt32, input UInt64, output UInt64
            ) ENGINE = MergeTree PARTITION BY toYYYYMM(ts) ORDER BY ts
            TTL toDateTime(ts) + INTERVAL 400 DAY DELETE
            """;
        // Kişinin AI konuşmaları; silinenin metni boş yazılır
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.ai_chats (
              user String, id String, title String, body String CODEC(ZSTD(3)), deleted UInt8 DEFAULT 0, updated DateTime64(6, 'UTC') DEFAULT now64(6)
            ) ENGINE = ReplacingMergeTree(updated) ORDER BY (user, id)
            TTL toDateTime(updated) + INTERVAL 90 DAY DELETE
            """;
        // Yapılan teşhisler; hata sayfası sonuncusunu gösterir
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.diagnoses (
              id String, created DateTime64(3, 'UTC'), user String, user_name String, project LowCardinality(String), service LowCardinality(String), pattern String, title String, summary String, confidence LowCardinality(String), body String CODEC(ZSTD(3))
            ) ENGINE = MergeTree ORDER BY (pattern, created)
            TTL toDateTime(created) + INTERVAL 180 DAY DELETE
            """;
    }

    /// <summary>Her sunucuda bulunması gereken tablolar ve görünümler.</summary>
    public static string[] Names(Settings s) => [.. Statements(s, s.Database).Select(NameOf), .. Views(s.Database).Select(v => v.Table + "_mv")];
    private static string NameOf(string sql) => System.Text.RegularExpressions.Regex.Match(sql, @"EXISTS \w+\.(\w+)").Groups[1].Value;

    /// <summary>Loglardan türeyen tabloları besleyen görünümler. Sorgusu değişen görünüm yerinde güncellenir, arada satır kaçmaz.</summary>
    private static (string Table, string Query)[] Views(string db) =>
    [
        ("patterns", $"""
            SELECT project, env, service, pattern_id, anyLast(l.template) AS template, anyLast(l.level) AS level, anyLast(l.exception_type) AS exception_type,
                   anyLast(l.source_file) AS source_file, anyLast(l.source_line) AS source_line, anyLast(l.source_function) AS source_function,
                   min(toDateTime64(ts, 3, 'UTC')) AS first_seen, max(toDateTime64(ts, 3, 'UTC')) AS last_seen, count() AS total,
                   argMinState(toString(l.version), toDateTime64(ts, 3, 'UTC')) AS first_version, argMinState(toString(l.commit), toDateTime64(ts, 3, 'UTC')) AS first_commit
            FROM {db}.logs AS l GROUP BY project, env, service, pattern_id
            """),
        ("pattern_minutes", $"""
            SELECT project, env, service, toStartOfMinute(ts) AS minute, level, version, pattern_id, count() AS count
            FROM {db}.logs GROUP BY project, env, service, minute, level, version, pattern_id
            """),
        ("durations", $"""
            SELECT project, env, service, toStartOfMinute(ts) AS minute, count() AS count, max(duration_ms) AS slowest, quantilesTDigestState(0.5, 0.95, 0.99)(duration_ms) AS q
            FROM {db}.logs WHERE NOT isNaN(duration_ms) GROUP BY project, env, service, minute
            """),
        ("versions", $"""
            SELECT project, env, service, toString(l.version) AS version, min(toDateTime64(ts, 3, 'UTC')) AS first_seen, max(toDateTime64(ts, 3, 'UTC')) AS last_seen, max(toString(l.commit)) AS commit, count() AS total
            FROM {db}.logs AS l WHERE l.version != '' GROUP BY project, env, service, version
            """),
        ("requests", $"""
            SELECT project, service, env, name, kind, toDateTime64(ts, 3, 'UTC') AS ts, toFloat32(duration_ms) AS duration_ms, status
            FROM {db}.spans WHERE parent_id = '' OR kind IN ('server', 'consumer')
            """),
        .. Hosts.HostSql.Views(db),
        .. Hosts.Clocks.Views(db),
    ];

    /// <summary>Bu tabloya yazılan satırların görünümlerle ulaştığı tablolar.</summary>
    internal static IEnumerable<string> Fed(string table) => Views("db").Where(v => System.Text.RegularExpressions.Regex.IsMatch(v.Query, $@"\bdb\.{table}\b")).Select(v => v.Table);

    /// <summary>0.3'ten önce kurulmuş tablolara proje sütunu eklenir. Toplayan tablolarda sıralama anahtarına da girmelidir, yoksa iki projenin aynı kalıbı birleşir.</summary>
    private static async Task AddProject(ClickHouse ch, string db, CancellationToken ct)
    {
        var has = (await ch.Query("SELECT table FROM system.columns WHERE database = {db:String} AND name = 'project'", new Dictionary<string, object> { ["db"] = db }, ct)).Select(r => r.GetProperty("table").GetString()!).ToHashSet();
        foreach (var (table, extra) in new[]
        {
            ("logs", "ADD INDEX i_project project TYPE set(64) GRANULARITY 1"), ("metrics", ""),
            ("patterns", "MODIFY ORDER BY (env, service, pattern_id, project)"), ("pattern_minutes", "MODIFY ORDER BY (toStartOfHour(minute), service, env, pattern_id, minute, level, version, project)"),
            ("notices", "ADD COLUMN service LowCardinality(String)"), ("durations", "MODIFY ORDER BY (service, env, minute, project)"), ("versions", "MODIFY ORDER BY (env, service, version, project)"),
        })
            if (!has.Contains(table)) await ch.Execute($"ALTER TABLE {db}.{table} ADD COLUMN project LowCardinality(String){(extra.Length > 0 ? ", " + extra : "")}", ct);
    }

    /// <summary>
    /// Eksik tabloları kurar. Kümede kopyalar birbirini tablonun kimliğiyle (UUID) bulur: bir sunucuda olan tablo diğerlerine aynı kimlikle ve aynı tanımla açılır.
    /// Boş diskle geri gelen sunucu da böyle onarılır.
    /// </summary>
    /// <param name="salt">Yeni tabloların kimliğini değiştirir; geri yüklemede eskileriyle karışmaz.</param>
    public static async Task Create(ClickHouse ch, Settings s, string db, string salt, CancellationToken ct)
    {
        await ch.OnHosts($"CREATE DATABASE IF NOT EXISTS {db}", ct);
        if (!ch.Cluster) { foreach (var sql in Statements(s, db)) await ch.Execute(sql, ct); return; }
        var hosts = ch.Hosts.Where(h => h.State > 0).ToArray();
        var have = new Dictionary<(DbHost, string), string>();
        foreach (var h in hosts)
            foreach (var r in await ch.Read(h, "SELECT name, toString(uuid) AS id, engine FROM system.tables WHERE database = {db:String} AND engine LIKE '%MergeTree'", new Dictionary<string, object> { ["db"] = db }, 20, ct))
            {
                // Tek sunucunun tabloları kopyalanamaz; yanına boş bir sunucu eklemek sessizce yarım bir küme kurardı
                if (!r.GetProperty("engine").GetString()!.StartsWith("Replicated", StringComparison.Ordinal)) throw new ClickHouseException(0, $"{h.Name} holds the tables of a single database server. Make a backup with only that address, start a cluster with an empty database, and restore it there");
                have[(h, r.GetProperty("name").GetString()!)] = r.GetProperty("id").GetString()!;
            }
        await Task.WhenAll(Statements(s, db).Select(async sql =>
        {
            var table = NameOf(sql);
            var ids = hosts.Where(h => have.ContainsKey((h, table))).Select(h => have[(h, table)]).Distinct().ToArray();
            if (ids.Length > 1) throw new ClickHouseException(0, $"{table} is not the same table on every database server; remove the database {db} from the server that was away and it will be filled again");
            // Kimlik ada bağlıdır: aynı anda açılan iki sunucu aynı tabloyu kurar
            var id = ids.FirstOrDefault() ?? new Guid(MD5.HashData(System.Text.Encoding.UTF8.GetBytes($"{db}.{table}.{salt}"))).ToString();
            await Task.WhenAll(hosts.Where(h => !have.ContainsKey((h, table))).Select(async h =>
            {
                var from = hosts.Where(x => have.ContainsKey((x, table))).OrderByDescending(x => x.Shard == h.Shard).FirstOrDefault();
                var create = from is null ? Replicated(sql, h, id) : Moved((await ch.Read(from, $"SELECT create_table_query AS q FROM system.tables WHERE database = {{db:String}} AND name = {{t:String}} SETTINGS show_table_uuid_in_table_create_query_if_not_nil = 1", new Dictionary<string, object> { ["db"] = db, ["t"] = table }, 20, ct))[0].GetProperty("q").GetString()!, h);
                try { await ch.Run(h, create, ct); }
                catch (ClickHouseException e) when (e.Code == 253 && hosts.FirstOrDefault(x => x.Shard == h.Shard && x != h) is { } other)
                {
                    // Bu sunucu diskini kaybetmiş: Keeper'daki eski kaydı silinir, tablo boş açılıp diğer kopyadan dolar
                    await ch.Run(other, $"SYSTEM DROP REPLICA 'r{h.Replica + 1}' FROM ZKPATH '{Path(id, h)}'", ct);
                    await ch.Run(h, create, ct);
                }
            }));
        }));
    }

    private static string Path(string id, DbHost h) => $"/{Settings.Brand.ToLowerInvariant()}/tables/{id}/s{h.Shard + 1}";
    private static string Replicated(string sql, DbHost h, string id) => System.Text.RegularExpressions.Regex.Replace(
        System.Text.RegularExpressions.Regex.Replace(sql, @"(EXISTS \w+\.\w+)", $"$1 UUID '{id}'"), @"ENGINE = (\w*)MergeTree(?:\((\w+)\))?", m => $"ENGINE = Replicated{m.Groups[1].Value}MergeTree('{Path(id, h)}', 'r{h.Replica + 1}'{(m.Groups[2].Success ? ", " + m.Groups[2].Value : "")})")
        .Replace(Engine, "SETTINGS replicated_deduplication_window = 10000, replicated_deduplication_window_seconds = 604800");
    private static string Moved(string sql, DbHost h) => System.Text.RegularExpressions.Regex.Replace(sql, @"(Replicated\w*MergeTree\('[^']*/s)\d+', 'r\d+'", $"${{1}}{h.Shard + 1}', 'r{h.Replica + 1}'");

    /// <summary>Birden çok parça varsa okuma bunların üstünden olur: her tablo için bütün parçaları birleştiren görünüm.</summary>
    public static async Task Shared(ClickHouse ch, Settings s, string db, CancellationToken ct)
    {
        if (ch.Shards == 1) return;
        await ch.OnHosts($"CREATE DATABASE IF NOT EXISTS {db}_all", ct);
        await Task.WhenAll(ClickHouse.Spread.Select(t => ch.OnHosts($"CREATE OR REPLACE TABLE {db}_all.{t} AS {db}.{t} ENGINE = Distributed('{s.ClickHouseCluster}', '{db}', '{t}', rand())", ct)));
    }

    public static async Task Apply(ClickHouse ch, Settings s, CancellationToken ct)
    {
        await Create(ch, s, s.Database, "", ct);
        if (!ch.Cluster) await AddProject(ch, s.Database, ct);
        await Task.WhenAll(ch.Hosts.Where(h => !ch.Cluster || h.State > 0).Select(async h =>
        {
            var views = (await ch.Read(h, "SELECT name, as_select AS q FROM system.tables WHERE database = {db:String} AND engine = 'MaterializedView'", new Dictionary<string, object> { ["db"] = s.Database }, 20, ct)).ToDictionary(r => r.GetProperty("name").GetString()!, r => r.GetProperty("q").GetString()!);
            if (!views.ContainsKey("clock_spans_mv")) await ch.Run(h, $"ALTER TABLE {s.Database}.spans ADD COLUMN IF NOT EXISTS {Received}", ct);
            foreach (var (table, query) in Views(s.Database))
            {
                if (!views.TryGetValue(table + "_mv", out var old)) await ch.Run(h, $"CREATE MATERIALIZED VIEW IF NOT EXISTS {s.Database}.{table}_mv TO {s.Database}.{table} AS\n{query}", ct);
                else if (table is "host_minutes" or "host_tens" or "host_now" && !old.Contains(table == "host_now" ? "least(ts" : "max(ts) AS at", StringComparison.Ordinal))
                {
                    if (table != "host_now") await ch.Run(h, $"ALTER TABLE {s.Database}.{table} ADD COLUMN IF NOT EXISTS at SimpleAggregateFunction(max, DateTime64(3, 'UTC')) CODEC(ZSTD(1))", ct);
                    await ch.Run(h, $"ALTER TABLE {s.Database}.{table}_mv MODIFY QUERY\n{query}", ct);
                }
                else if (!old.TrimStart().StartsWith("SELECT project,", StringComparison.Ordinal)) await ch.Run(h, $"ALTER TABLE {s.Database}.{table}_mv MODIFY QUERY\n{query}", ct);
            }

            h.Complete();
        }));

        await Pack(ch, s, ct);
        await Split(ch, s.Database, ct);
        await Shared(ch, s, s.Database, ct);

        var saved = (await ch.Query($"SELECT value AS v FROM {s.Database}.meta FINAL WHERE kind = 'setting' AND key = 'retention' AND deleted = 0", null, ct)).FirstOrDefault();
        await ApplyRetention(ch, s, saved.ValueKind == System.Text.Json.JsonValueKind.Object ? System.Text.Json.JsonSerializer.Deserialize<Retention>(saved.GetProperty("v").GetString()!)! : Retention.Default(s), ct);
    }

    /// <summary>
    /// Metin dizinleri sıkıştırılır; diskin yarısı onlardır. Tablo ayarı olduğu için eski kurulumda da anında geçer: yazılmış satırların dizini
    /// olduğu gibi okunur, yeniler ve birleştirilenler küçülür. Ayarı tanımayan veritabanında dizinler eskisi gibi kalır.
    /// </summary>
    private static async Task Pack(ClickHouse ch, Settings s, CancellationToken ct)
    {
        const string Name = "text_index_posting_list_codec";
        foreach (var h in ch.Hosts.Where(h => !ch.Cluster || h.State > 0)) // kopyalanan tabloda da her sunucunun ayarı kendinedir
        {
            var known = await ch.Read(h, $"SELECT position(create_table_query, '{Name}') AS n FROM system.tables WHERE database = {{db:String}} AND name = 'logs' AND EXISTS (SELECT 1 FROM system.merge_tree_settings WHERE name = '{Name}')", new Dictionary<string, object> { ["db"] = s.Database }, 20, ct);
            if (known.Count > 0 && LogServer.Query.LogQueries.Num(known[0], "n") == 0) await ch.Run(h, $"ALTER TABLE {s.Database}.logs MODIFY SETTING {Name} = 'bitpacking'", ct);
        }
    }

    /// <summary>
    /// 0.11'den önceki tek metin dizinini ikiye ayırır. Bir sütunda iki metin dizini olamadığı için değişim tek komuttur.
    /// Eski satırların dizini arka planda kurulur; o sürede arama doğru ama daha yavaştır.
    /// </summary>
    private static async Task Split(ClickHouse ch, string db, CancellationToken ct)
    {
        for (var shard = 0; shard < ch.Shards; shard++)
        {
            var have = (await ch.Read(ch.Active(shard), "SELECT name FROM system.data_skipping_indices WHERE database = {db:String} AND table = 'logs'", new Dictionary<string, object> { ["db"] = db }, 20, ct)).Select(r => r.GetProperty("name").GetString()!).ToHashSet();
            var missing = TextIndexes.Where(i => !have.Contains(i.Split(' ')[1])).ToArray();
            if (missing.Length == 0) continue;
            string[] steps = [.. new[] { "i_message", "i_exception", "i_attrs" }.Where(have.Contains).Select(i => "DROP INDEX " + i), .. missing.Select(i => "ADD " + i), .. missing.Select(i => "MATERIALIZE INDEX " + i.Split(' ')[1])];
            await ch.Execute($"ALTER TABLE {db}.logs {string.Join(", ", steps)}", ct, "&alter_sync=0&mutations_sync=0", null, shard);
        }
    }

    /// <summary>
    /// Veritabanı "yazdım" deyince kuyruktaki kopya silinir; satır o anda diskte değilse makine birden kapanınca kaybolur.
    /// Tablo ayarıdır: veritabanının kendi dosyalarına dokunmadan her kurulumda ve eski tablolarda geçerli olur.
    /// </summary>
    private static async Task Durable(ClickHouse ch, DbHost h, string db, CancellationToken ct)
    {
        string[] on = ["fsync_after_insert = 1", "fsync_part_directory = 1", "min_compressed_bytes_to_fsync_after_merge = 1"];
        foreach (var t in await ch.Read(h, "SELECT name, create_table_query AS q FROM system.tables WHERE database = {db:String} AND engine LIKE '%MergeTree'", new Dictionary<string, object> { ["db"] = db }, 20, ct))
        {
            var missing = on.Where(x => !t.GetProperty("q").GetString()!.Contains(x, StringComparison.Ordinal)).ToArray();
            if (missing.Length > 0) await ch.Run(h, $"ALTER TABLE {db}.{t.GetProperty("name").GetString()} MODIFY SETTING {string.Join(", ", missing)}", ct);
        }
    }

    /// <summary>Soğuk depo, veritabanında "tiered" adlı bir saklama düzeni tanımlıysa vardır.</summary>
    public static async Task<bool> HasCold(ClickHouse ch, CancellationToken ct) => (await ch.Query("SELECT 1 AS x FROM system.storage_policies WHERE policy_name = 'tiered' AND volume_name = 'cold' LIMIT 1", null, ct)).Count > 0;

    /// <summary>Diske yazma ayarı ve değiştiyse süre, mevcut tablolara uygulanır.</summary>
    public static async Task ApplyRetention(ClickHouse ch, Settings s, Retention r, CancellationToken ct)
    {
        var cold = await HasCold(ch, ct);
        foreach (var h in ch.Hosts.Where(h => !ch.Cluster || h.State > 0)) { await Durable(ch, h, s.Database, ct); await ApplyRetention(ch, h, s, r, cold, ct); }
    }

    // Kopyalanan tabloda süreyi ilk sunucu değiştirir, diğerleri aynısını almış olur; saklama düzeni ise her sunucuda ayrı ayarlanır
    private static async Task ApplyRetention(ClickHouse ch, DbHost h, Settings s, Retention r, bool cold, CancellationToken ct)
    {
        var derived = Math.Max(r.Longest, 90);
        foreach (var (table, column, days) in new[] { ("logs", "toDateTime(ts)", r.Longest), ("metrics", "toDateTime(ts)", r.MetricDays), ("spans", "toDateTime(ts)", r.TraceDays), ("requests", "toDateTime(ts)", r.TraceDays), ("pattern_minutes", "minute", derived), ("durations", "minute", derived), ("call_minutes", "minute", derived), ("host_minutes", "minute", s.HostMinuteDays), ("host_tens", "minute", s.HostDays), ("clock_logs", "minute", derived), ("clock_spans", "minute", derived), ("patterns", "toDateTime(last_seen)", s.PatternRetentionDays) })
        {
            var def = (await ch.Read(h, "SELECT create_table_query AS q FROM system.tables WHERE database = {db:String} AND name = {t:String}", new Dictionary<string, object> { ["db"] = s.Database, ["t"] = table }, 20, ct))[0].GetProperty("q").GetString()!;
            var move = cold && r.ColdDays > 0 && r.ColdDays < days && Janitor.Daily.Contains(table);
            if (cold && Janitor.Daily.Contains(table) && !def.Contains("storage_policy = 'tiered'", StringComparison.Ordinal)) await ch.Run(h, $"ALTER TABLE {s.Database}.{table} MODIFY SETTING storage_policy = 'tiered'", ct);
            if (!def.Contains($"toIntervalDay({days})", StringComparison.Ordinal) || move != def.Contains("TO VOLUME 'cold'", StringComparison.Ordinal) || (move && !def.Contains($"toIntervalDay({r.ColdDays}) TO VOLUME", StringComparison.Ordinal)))
                await ch.Run(h, $"ALTER TABLE {s.Database}.{table} MODIFY TTL {(move ? $"{column} + INTERVAL {r.ColdDays} DAY TO VOLUME 'cold', " : "")}{column} + INTERVAL {days} DAY DELETE", ct, "&materialize_ttl_after_modify=" + (move ? 1 : 0));
        }
    }

    public static string NewSecret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
}
