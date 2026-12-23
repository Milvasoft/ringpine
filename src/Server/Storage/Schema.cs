using System.Security.Cryptography;

namespace LogServer.Storage;

/// <summary>Tabloları kurar ve saklama süresini uygular. Her açılışta güvenle yeniden çalışır.</summary>
public static class Schema
{
    private const string Engine = "SETTINGS non_replicated_deduplication_window = 10000";

    public static IEnumerable<string> Statements(Settings s)
    {
        var db = s.Database;
        yield return $"CREATE DATABASE IF NOT EXISTS {db}";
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
              INDEX i_id id TYPE minmax GRANULARITY 1,
              INDEX i_trace trace_id TYPE bloom_filter(0.001) GRANULARITY 1,
              INDEX i_pattern pattern_id TYPE bloom_filter(0.01) GRANULARITY 1,
              INDEX i_message message TYPE text(tokenizer = splitByNonAlpha, preprocessor = lower(message)),
              INDEX i_exception exception TYPE text(tokenizer = splitByNonAlpha, preprocessor = lower(exception)),
              INDEX i_attrs mapValues(attrs) TYPE text(tokenizer = splitByNonAlpha)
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
              first_commit AggregateFunction(argMin, String, DateTime64(3, 'UTC'))
            ) ENGINE = AggregatingMergeTree ORDER BY (env, service, pattern_id)
            TTL toDateTime(last_seen) + INTERVAL {s.PatternRetentionDays} DAY DELETE
            {Engine}
            """;
        yield return $"""
            CREATE MATERIALIZED VIEW IF NOT EXISTS {db}.patterns_mv TO {db}.patterns AS
            SELECT env, service, pattern_id, anyLast(l.template) AS template, anyLast(l.level) AS level, anyLast(l.exception_type) AS exception_type,
                   anyLast(l.source_file) AS source_file, anyLast(l.source_line) AS source_line, anyLast(l.source_function) AS source_function,
                   min(toDateTime64(ts, 3, 'UTC')) AS first_seen, max(toDateTime64(ts, 3, 'UTC')) AS last_seen, count() AS total,
                   argMinState(toString(l.version), toDateTime64(ts, 3, 'UTC')) AS first_version, argMinState(toString(l.commit), toDateTime64(ts, 3, 'UTC')) AS first_commit
            FROM {db}.logs AS l GROUP BY env, service, pattern_id
            """;
        // Karşılaştırma, histogram ve paket bunu okur; ham log taranmaz
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.pattern_minutes (
              env LowCardinality(String), service LowCardinality(String), minute DateTime('UTC') CODEC(Delta(4), ZSTD(1)),
              level LowCardinality(String), version LowCardinality(String), pattern_id UInt64 CODEC(ZSTD(1)), count UInt64 CODEC(ZSTD(1))
            ) ENGINE = SummingMergeTree(count) PARTITION BY toDate(minute) ORDER BY (toStartOfHour(minute), service, env, pattern_id, minute, level, version)
            TTL minute + INTERVAL {Math.Max(s.RetentionDays, 90)} DAY DELETE
            {Engine}, ttl_only_drop_parts = 1
            """;
        yield return $"""
            CREATE MATERIALIZED VIEW IF NOT EXISTS {db}.pattern_minutes_mv TO {db}.pattern_minutes AS
            SELECT env, service, toStartOfMinute(ts) AS minute, level, version, pattern_id, count() AS count
            FROM {db}.logs GROUP BY env, service, minute, level, version, pattern_id
            """;
        // Loglardan çıkan metrikler: istek süresi dağılımı
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.durations (
              env LowCardinality(String), service LowCardinality(String), minute DateTime('UTC'),
              count SimpleAggregateFunction(sum, UInt64), slowest SimpleAggregateFunction(max, Float64),
              q AggregateFunction(quantilesTDigest(0.5, 0.95, 0.99), Float64)
            ) ENGINE = AggregatingMergeTree PARTITION BY toDate(minute) ORDER BY (service, env, minute)
            TTL minute + INTERVAL {Math.Max(s.RetentionDays, 90)} DAY DELETE
            {Engine}, ttl_only_drop_parts = 1
            """;
        yield return $"""
            CREATE MATERIALIZED VIEW IF NOT EXISTS {db}.durations_mv TO {db}.durations AS
            SELECT env, service, toStartOfMinute(ts) AS minute, count() AS count, max(duration_ms) AS slowest, quantilesTDigestState(0.5, 0.95, 0.99)(duration_ms) AS q
            FROM {db}.logs WHERE NOT isNaN(duration_ms) GROUP BY env, service, minute
            """;
        // Sürüm alanı ilk kez görülünce otomatik deploy kaydı sayılır
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.versions (
              env LowCardinality(String), service LowCardinality(String), version String,
              first_seen SimpleAggregateFunction(min, DateTime64(3, 'UTC')), last_seen SimpleAggregateFunction(max, DateTime64(3, 'UTC')),
              commit SimpleAggregateFunction(max, String), total SimpleAggregateFunction(sum, UInt64)
            ) ENGINE = AggregatingMergeTree ORDER BY (env, service, version)
            {Engine}
            """;
        yield return $"""
            CREATE MATERIALIZED VIEW IF NOT EXISTS {db}.versions_mv TO {db}.versions AS
            SELECT env, service, toString(l.version) AS version, min(toDateTime64(ts, 3, 'UTC')) AS first_seen, max(toDateTime64(ts, 3, 'UTC')) AS last_seen, max(toString(l.commit)) AS commit, count() AS total
            FROM {db}.logs AS l WHERE l.version != '' GROUP BY env, service, version
            """;
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.metrics (
              ts DateTime64(3, 'UTC') CODEC(Delta(8), ZSTD(1)), name LowCardinality(String), service LowCardinality(String), env LowCardinality(String), host LowCardinality(String),
              kind LowCardinality(String), unit LowCardinality(String), value Float64 CODEC(ZSTD(1)), count UInt64 CODEC(ZSTD(1)), attrs Map(LowCardinality(String), String) CODEC(ZSTD(1))
            ) ENGINE = MergeTree PARTITION BY toDate(ts) ORDER BY (name, service, ts)
            TTL toDateTime(ts) + INTERVAL {s.RetentionDays} DAY DELETE
            {Engine}, ttl_only_drop_parts = 1
            """;
        // Deploy, çözüm, anahtar, ayar: az sayıda kayıt, son yazılan geçerli
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.meta (
              kind LowCardinality(String), key String, value String, deleted UInt8 DEFAULT 0, updated DateTime64(6, 'UTC') DEFAULT now64(6)
            ) ENGINE = ReplacingMergeTree(updated) ORDER BY (kind, key)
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
              id String, ts DateTime64(3, 'UTC') DEFAULT now64(3), rule String, kind LowCardinality(String), status LowCardinality(String), data String
            ) ENGINE = ReplacingMergeTree ORDER BY (ts, id)
            TTL toDateTime(ts) + INTERVAL 90 DAY DELETE
            """;
    }

    public static async Task Apply(ClickHouse ch, Settings s, CancellationToken ct)
    {
        foreach (var sql in Statements(s)) await ch.Execute(sql, ct);
        // Süre ayarı değiştiyse mevcut tablolara uygulanır
        foreach (var (table, column, days) in new[] { ("logs", "toDateTime(ts)", s.RetentionDays), ("metrics", "toDateTime(ts)", s.RetentionDays), ("pattern_minutes", "minute", Math.Max(s.RetentionDays, 90)), ("durations", "minute", Math.Max(s.RetentionDays, 90)), ("patterns", "toDateTime(last_seen)", s.PatternRetentionDays) })
        {
            var def = (await ch.Query("SELECT create_table_query AS q FROM system.tables WHERE database = {db:String} AND name = {t:String}", new Dictionary<string, object> { ["db"] = s.Database, ["t"] = table }, ct))[0].GetProperty("q").GetString()!;
            if (!def.Contains($"toIntervalDay({days})", StringComparison.Ordinal)) await ch.Execute($"ALTER TABLE {s.Database}.{table} MODIFY TTL {column} + INTERVAL {days} DAY DELETE", ct, "&materialize_ttl_after_modify=0");
        }
    }

    public static string NewSecret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
}
