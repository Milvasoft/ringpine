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
              project LowCardinality(String),
              INDEX i_id id TYPE minmax GRANULARITY 1,
              INDEX i_trace trace_id TYPE bloom_filter(0.001) GRANULARITY 1,
              INDEX i_pattern pattern_id TYPE bloom_filter(0.01) GRANULARITY 1,
              INDEX i_message message TYPE text(tokenizer = splitByNonAlpha, preprocessor = lower(message)),
              INDEX i_exception exception TYPE text(tokenizer = splitByNonAlpha, preprocessor = lower(exception)),
              INDEX i_attrs mapValues(attrs) TYPE text(tokenizer = splitByNonAlpha),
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
        // İz adımları: bir isteğin hangi serviste ne kadar sürdüğü
        yield return $"""
            CREATE TABLE IF NOT EXISTS {db}.spans (
              ts DateTime64(9, 'UTC') CODEC(Delta(8), ZSTD(1)), trace_id String CODEC(ZSTD(1)), span_id String CODEC(ZSTD(1)), parent_id String CODEC(ZSTD(1)),
              name LowCardinality(String), kind LowCardinality(String), service LowCardinality(String), env LowCardinality(String), host LowCardinality(String), version LowCardinality(String),
              duration_ms Float64 CODEC(ZSTD(1)), status LowCardinality(String), status_message String CODEC(ZSTD(1)),
              attrs Map(LowCardinality(String), String) CODEC(ZSTD(1)), events String CODEC(ZSTD(1)), project LowCardinality(String),
              INDEX i_trace trace_id TYPE bloom_filter(0.001) GRANULARITY 1
            ) ENGINE = MergeTree PARTITION BY toDate(ts) ORDER BY (service, toStartOfFiveMinutes(ts), name, ts)
            TTL toDateTime(ts) + INTERVAL {Math.Min(s.RetentionDays, 14)} DAY DELETE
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
    }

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
    ];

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

    public static async Task Apply(ClickHouse ch, Settings s, CancellationToken ct)
    {
        foreach (var sql in Statements(s)) await ch.Execute(sql, ct);
        await AddProject(ch, s.Database, ct);
        var views = (await ch.Query("SELECT name, as_select AS q FROM system.tables WHERE database = {db:String} AND engine = 'MaterializedView'", new Dictionary<string, object> { ["db"] = s.Database }, ct)).ToDictionary(r => r.GetProperty("name").GetString()!, r => r.GetProperty("q").GetString()!);
        foreach (var (table, query) in Views(s.Database))
        {
            if (!views.TryGetValue(table + "_mv", out var old)) await ch.Execute($"CREATE MATERIALIZED VIEW IF NOT EXISTS {s.Database}.{table}_mv TO {s.Database}.{table} AS\n{query}", ct);
            else if (!old.TrimStart().StartsWith("SELECT project,", StringComparison.Ordinal)) await ch.Execute($"ALTER TABLE {s.Database}.{table}_mv MODIFY QUERY\n{query}", ct);
        }

        var saved = (await ch.Query($"SELECT value AS v FROM {s.Database}.meta FINAL WHERE kind = 'setting' AND key = 'retention' AND deleted = 0", null, ct)).FirstOrDefault();
        await ApplyRetention(ch, s, saved.ValueKind == System.Text.Json.JsonValueKind.Object ? System.Text.Json.JsonSerializer.Deserialize<Retention>(saved.GetProperty("v").GetString()!)! : Retention.Default(s), ct);
    }

    /// <summary>Soğuk depo, veritabanında "tiered" adlı bir saklama düzeni tanımlıysa vardır.</summary>
    public static async Task<bool> HasCold(ClickHouse ch, CancellationToken ct) => (await ch.Query("SELECT 1 AS x FROM system.storage_policies WHERE policy_name = 'tiered' AND volume_name = 'cold' LIMIT 1", null, ct)).Count > 0;

    /// <summary>Süre ayarı değiştiyse mevcut tablolara uygulanır.</summary>
    public static async Task ApplyRetention(ClickHouse ch, Settings s, Retention r, CancellationToken ct)
    {
        var cold = await HasCold(ch, ct);
        var derived = Math.Max(r.Longest, 90);
        foreach (var (table, column, days) in new[] { ("logs", "toDateTime(ts)", r.Longest), ("metrics", "toDateTime(ts)", r.MetricDays), ("spans", "toDateTime(ts)", r.TraceDays), ("pattern_minutes", "minute", derived), ("durations", "minute", derived), ("patterns", "toDateTime(last_seen)", s.PatternRetentionDays) })
        {
            var def = (await ch.Query("SELECT create_table_query AS q FROM system.tables WHERE database = {db:String} AND name = {t:String}", new Dictionary<string, object> { ["db"] = s.Database, ["t"] = table }, ct))[0].GetProperty("q").GetString()!;
            var move = cold && r.ColdDays > 0 && r.ColdDays < days && Janitor.Daily.Contains(table);
            if (cold && Janitor.Daily.Contains(table) && !def.Contains("storage_policy = 'tiered'", StringComparison.Ordinal)) await ch.Execute($"ALTER TABLE {s.Database}.{table} MODIFY SETTING storage_policy = 'tiered'", ct);
            if (!def.Contains($"toIntervalDay({days})", StringComparison.Ordinal) || move != def.Contains("TO VOLUME 'cold'", StringComparison.Ordinal) || (move && !def.Contains($"toIntervalDay({r.ColdDays}) TO VOLUME", StringComparison.Ordinal)))
                await ch.Execute($"ALTER TABLE {s.Database}.{table} MODIFY TTL {(move ? $"{column} + INTERVAL {r.ColdDays} DAY TO VOLUME 'cold', " : "")}{column} + INTERVAL {days} DAY DELETE", ct, "&materialize_ttl_after_modify=" + (move ? 1 : 0));
        }
    }

    public static string NewSecret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
}
