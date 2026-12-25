using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LogServer.Access;
using LogServer.Storage;

namespace LogServer.Query;

public sealed record SearchResult(List<JsonElement> Rows, string? Cursor, bool Partial, DateTime SearchedFrom);

/// <summary>Arayüzün, API'nin ve AI araçlarının ortak kullandığı okuma katmanı.</summary>
/// <param name="scope">Okunabilen projeler ve servisler; her sorguya eklenir.</param>
public sealed class LogQueries(ClickHouse ch, Scope scope)
{
    public const string RowColumns = "id, ts, level, project, service, env, host, version, commit, pattern_id, template, message, trace_id, span_id, exception_type, exception, source_file, source_line, source_function, duration_ms, attrs";
    private readonly ClickHouse _ch = ch;
    private readonly Scope _scope = scope;
    public Scope Scope => _scope;
    /// <summary>Aynı sorgular tek projeyle sınırlı; boş verilirse kendisi.</summary>
    public LogQueries Within(string? project) => string.IsNullOrEmpty(project) ? this : new(_ch, _scope.Within(Project.Stored(project)));
    public bool Sees(JsonElement e) => _scope.Allows(Str(e, "project"), Str(e, "service"));
    private string Mine(Dictionary<string, object> a) => _scope.Sql(a);
    private string Db => _ch.Db;

    private static Dictionary<string, object> Range(DateTime from, DateTime to) => new() { ["from"] = from, ["to"] = to };
    private const string InRange = "ts >= {from:DateTime64(9, 'UTC')} AND ts < {to:DateTime64(9, 'UTC')}";
    private const string InMinutes = "minute >= toStartOfMinute({from:DateTime64(9, 'UTC')}) AND minute < {to:DateTime64(9, 'UTC')}";

    /// <summary>
    /// Yeniden eskiye arar. Aralığı sondan başlayıp büyüyen dilimlere böler: son kayıtlar hemen bulunur,
    /// nadir kelimede hiçbir dilim iki kez okunmaz. Süre dolarsa o ana kadar bulunan sonuç ve nereye kadar bakıldığı döner.
    /// </summary>
    public async Task<SearchResult> Search(string? query, DateTime from, DateTime to, int limit, string? cursor, CancellationToken ct, int budgetSeconds = 20)
    {
        limit = Math.Clamp(limit, 1, 1000);
        var args = new Dictionary<string, object>();
        var where = $"{Mine(args)} AND ({QueryLang.Compile(query, args).Sql})";
        if (cursor is not null)
        {
            var parts = cursor.Split('|');
            if (parts.Length != 2 || !DateTime.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var cts) || !ulong.TryParse(parts[1], out _)) throw new QuerySyntaxException("invalid cursor", 0);
            args["cts"] = parts[0].Replace('T', ' ').TrimEnd('Z'); args["cid"] = parts[1];
            where = $"({where}) AND (ts, id) < ({{cts:DateTime64(9, 'UTC')}}, {{cid:UInt64}})";
            if (cts.AddTicks(1) < to) to = cts.AddTicks(1);
        }

        var rows = new List<JsonElement>();
        var end = to;
        var size = TimeSpan.FromMinutes(15);
        var started = Environment.TickCount64;
        while (end > from && rows.Count < limit)
        {
            var left = budgetSeconds - (int)((Environment.TickCount64 - started) / 1000);
            if (left <= 0) return new(rows, Next(rows, limit), true, end);
            var start = end - size > from ? end - size : from;
            args["from"] = start; args["to"] = end;
            var (before, asked) = (rows.Count, Environment.TickCount64);
            try { rows.AddRange(await _ch.Query($"SELECT {RowColumns} FROM {Db}.logs WHERE {InRange} AND ({where}) ORDER BY ts DESC, id DESC LIMIT {limit - rows.Count}", args, ct, left)); }
            catch (ClickHouseException e) when (e.TimedOut) { return new(rows, Next(rows, limit), true, end); }
            end = start;
            // Hemen boş dönen dilimden sonra daha büyük adım atılır; ağır aramada adım küçük kalır ki süre dolduğunda bulunanlar gösterilebilsin
            size *= rows.Count == before && Environment.TickCount64 - asked < 150 ? 16 : 4;
        }

        return new(rows, Next(rows, limit), false, end);
    }

    private static string? Next(List<JsonElement> rows, int limit) => rows.Count < limit ? null : rows[^1].GetProperty("ts").GetString() + "|" + rows[^1].GetProperty("id").GetString();

    /// <summary>Canlı akış: son görülen numaradan sonrasını okur. Paralel yazımda geç inen satırlar için pencere örtüşür, istemci numaraya göre eler.</summary>
    public Task<List<JsonElement>> Tail(string? query, ulong after, int limit, CancellationToken ct)
    {
        var args = new Dictionary<string, object> { ["after"] = after };
        var where = QueryLang.Compile(query, args).Sql;
        return _ch.Query($"SELECT {RowColumns} FROM {Db}.logs WHERE ts > now() - INTERVAL 1 DAY AND id > {{after:UInt64}} AND {Mine(args)} AND ({where}) ORDER BY id DESC LIMIT {limit}", args, ct, 5);
    }

    /// <summary>Aramaya uyan satır sayısı ve sonuncusunun mesajı.</summary>
    public async Task<(long Count, string Last)> Count(string? query, DateTime from, DateTime to, CancellationToken ct)
    {
        var a = Range(from, to);
        var where = QueryLang.Compile(query, a).Sql;
        var r = (await _ch.Query($"SELECT count() AS n, argMax(message, ts) AS last FROM {Db}.logs WHERE {InRange} AND {Mine(a)} AND ({where})", a, ct))[0];
        return ((long)Num(r, "n"), Str(r, "last"));
    }

    /// <summary>Son bir gün, verilen uzunlukta dilimlere bölünür: en az ve en çok satır görülen dilim.</summary>
    public async Task<(long Min, long Max)> Extremes(string? query, int minutes, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var count = Math.Max(1, 1440 / minutes);
        var a = Range(now.AddMinutes(-(double)count * minutes), now);
        a["w"] = minutes * 60;
        var where = QueryLang.Compile(query, a).Sql;
        var r = await _ch.Query($"SELECT intDiv(dateDiff('second', toDateTime64({{from:DateTime64(9, 'UTC')}}, 9, 'UTC'), ts), {{w:UInt32}}) AS b, count() AS n FROM {Db}.logs WHERE {InRange} AND {Mine(a)} AND ({where}) GROUP BY b", a, ct);
        return (r.Count < count || r.Count == 0 ? 0 : (long)r.Min(x => Num(x, "n")), r.Count == 0 ? 0 : (long)r.Max(x => Num(x, "n")));
    }

    public async Task<JsonElement?> Get(ulong id, CancellationToken ct)
    {
        var a = new Dictionary<string, object> { ["id"] = id };
        var r = await _ch.Query($"SELECT {RowColumns} FROM {Db}.logs WHERE id = {{id:UInt64}} AND {Mine(a)} LIMIT 1", a, ct);
        return r.Count == 0 ? null : r[0];
    }

    /// <summary>Bir kaydın aynı servis ve sunucudaki komşuları.</summary>
    public async Task<List<JsonElement>> Context(JsonElement row, int each, CancellationToken ct)
    {
        var ts = Time(row, "ts");
        var a = new Dictionary<string, object> { ["project"] = Str(row, "project"), ["service"] = Str(row, "service"), ["env"] = Str(row, "env"), ["host"] = Str(row, "host"), ["cts"] = row.GetProperty("ts").GetString()!.Replace('T', ' ').TrimEnd('Z'), ["cid"] = Str(row, "id"), ["from"] = ts.AddMinutes(-10), ["to"] = ts.AddMinutes(10) };
        var same = $"{InRange} AND {Mine(a)} AND project = {{project:String}} AND service = {{service:String}} AND env = {{env:String}} AND host = {{host:String}}";
        var before = _ch.Query($"SELECT {RowColumns} FROM {Db}.logs WHERE {same} AND (ts, id) <= ({{cts:DateTime64(9, 'UTC')}}, {{cid:UInt64}}) ORDER BY ts DESC, id DESC LIMIT {each + 1}", a, ct);
        var after = _ch.Query($"SELECT {RowColumns} FROM {Db}.logs WHERE {same} AND (ts, id) > ({{cts:DateTime64(9, 'UTC')}}, {{cid:UInt64}}) ORDER BY ts, id LIMIT {each}", a, ct);
        var l = await before;
        l.Reverse();
        l.AddRange(await after);
        return l;
    }

    public Task<List<JsonElement>> Trace(string traceId, int limit, CancellationToken ct)
    {
        var a = new Dictionary<string, object> { ["t"] = traceId };
        return _ch.Query($"SELECT {RowColumns} FROM {Db}.logs WHERE trace_id = {{t:String}} AND {Mine(a)} ORDER BY ts, id LIMIT {limit}", a, ct);
    }

    // Bir servise dışarıdan giren iş: izin başı ya da başka servisin çağırdığı adım. İç adımlar listeyi doldurmasın
    private const string Entry = "(parent_id = '' OR kind IN ('server', 'consumer'))";

    /// <summary>İz listesi. Süzgeçler girişlere uygulanır; aynı izden birden çok giriş bulunursa isteği başlatan gösterilir, adım, hata ve servis sayıları bütün izden hesaplanır.</summary>
    public Task<List<JsonElement>> Traces(string? service, string? operation, string? text, bool errors, double minMs, bool slow, DateTime from, DateTime to, int limit, CancellationToken ct, string? calls = null, double maxMs = 0)
    {
        var a = Range(from, to);
        var mine = Mine(a);
        var w = $"{InRange} AND {mine} AND {Entry}";
        if (!string.IsNullOrEmpty(service)) { a["s"] = service; w += " AND service = {s:String}"; }
        if (!string.IsNullOrEmpty(operation)) { a["o"] = operation; w += " AND name = {o:String}"; }
        if (!string.IsNullOrEmpty(text)) { a["q"] = "%" + text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%"; w += " AND (name ILIKE {q:String} OR trace_id = lower(trim(BOTH '%' FROM {q:String})) OR arrayExists(v -> v ILIKE {q:String}, mapValues(attrs)))"; }
        // Haritadan gelinir: istek sırasında bu servise, veritabanına, kuyruğa ya da adrese gidilmiş olmalı
        if (!string.IsNullOrEmpty(calls)) { a["c"] = calls; w += $" AND trace_id IN (SELECT trace_id FROM {Db}.spans WHERE {InRange} AND {mine} AND (service = {{c:String}} OR arrayExists(v -> v = {{c:String}} OR position(v, concat('//', {{c:String}})) > 0, mapValues(attrs))))"; }
        // Hata bir alt adımda olabilir: isteğin kendisi başarılı görünse de listeye girer
        if (errors) w += $" AND trace_id IN (SELECT trace_id FROM {Db}.spans WHERE {InRange} AND {mine} AND status = 'error')";
        if (minMs > 0) { a["ms"] = minMs; w += " AND duration_ms >= {ms:Float64}"; }
        if (maxMs > 0) { a["mx"] = maxMs; w += " AND duration_ms <= {mx:Float64}"; }
        return _ch.Query($$"""
            SELECT e.trace_id AS trace_id, e.ts AS ts, e.project AS project, e.service AS service, e.env AS env, e.name AS name, e.duration_ms AS duration_ms, e.status AS status, t.spans AS spans, t.errors AS errors, t.services AS services
            FROM (SELECT * FROM (SELECT trace_id, parent_id, ts, project, service, env, name, duration_ms, status FROM {{Db}}.spans WHERE {{w}} ORDER BY {{(slow ? "duration_ms DESC" : "ts DESC")}} LIMIT {{limit * 4}}) ORDER BY parent_id = '' DESC, ts LIMIT 1 BY trace_id) AS e
            LEFT JOIN (
              SELECT trace_id, count() AS spans, countIf(status = 'error') AS errors, groupUniqArray(12)(service) AS services FROM {{Db}}.spans
              WHERE ts >= {from:DateTime64(9, 'UTC')} - INTERVAL 1 HOUR AND ts < {to:DateTime64(9, 'UTC')} + INTERVAL 1 HOUR AND {{mine}}
                AND trace_id IN (SELECT trace_id FROM {{Db}}.spans WHERE {{w}} ORDER BY {{(slow ? "duration_ms DESC" : "ts DESC")}} LIMIT {{limit * 4}})
              GROUP BY trace_id
            ) AS t ON e.trace_id = t.trace_id ORDER BY {{(slow ? "duration_ms DESC" : "ts DESC")}} LIMIT {{limit}}
            """, a, ct);
    }

    public Task<List<JsonElement>> Spans(string traceId, int limit, CancellationToken ct)
    {
        var a = new Dictionary<string, object> { ["t"] = traceId };
        return _ch.Query($"SELECT ts, span_id, parent_id, name, kind, project, service, env, host, version, duration_ms, status, status_message, attrs, events FROM {Db}.spans WHERE trace_id = {{t:String}} AND {Mine(a)} ORDER BY ts, duration_ms DESC LIMIT {limit}", a, ct);
    }

    /// <summary>Servislere gelen işlerin adına göre sayı, hata ve süre dağılımı.</summary>
    public Task<List<JsonElement>> Operations(string? service, DateTime from, DateTime to, CancellationToken ct)
    {
        var a = Range(from, to);
        var w = $"{InRange} AND {Mine(a)}";
        if (!string.IsNullOrEmpty(service)) { a["s"] = service; w += " AND service = {s:String}"; }
        return _ch.Query($"SELECT project, service, name, count() AS count, countIf(status = 'error') AS errors, quantilesTDigest(0.5, 0.95, 0.99)(duration_ms) AS q, max(duration_ms) AS slowest FROM {Thinning.Requests(_ch)} WHERE {w} GROUP BY project, service, name ORDER BY count * q[2] DESC LIMIT 300", a, ct);
    }

    public Task<List<JsonElement>> Histogram(string? query, DateTime from, DateTime to, int buckets, CancellationToken ct)
    {
        var a = Range(from, to);
        var c = QueryLang.Compile(query, a);
        var step = Step(to - from, buckets);
        return c.SummaryOnly && step >= 60
            ? _ch.Query($"SELECT toStartOfInterval(minute, INTERVAL {step} SECOND) AS t, level, sum(count) AS n FROM {Db}.pattern_minutes WHERE {InMinutes} AND {Mine(a)} AND ({c.Sql}) GROUP BY t, level ORDER BY t", a, ct)
            : _ch.Query($"SELECT toStartOfInterval(toDateTime(ts), INTERVAL {step} SECOND) AS t, level, count() AS n FROM {Db}.logs WHERE {InRange} AND {Mine(a)} AND ({c.Sql}) GROUP BY t, level ORDER BY t", a, ct);
    }

    public static int Step(TimeSpan range, int buckets)
    {
        int[] nice = [1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 14400, 21600, 43200, 86400];
        var want = range.TotalSeconds / Math.Clamp(buckets, 5, 500);
        return nice.FirstOrDefault(n => n >= want, 86400 * (int)Math.Ceiling(want / 86400));
    }

    /// <summary>Sütun veya öznitelik değerlerine göre sayım; arayüzdeki süzgeçler ve AI'nın toplama aracı kullanır.</summary>
    private static readonly string[] Columns = ["level", "project", "service", "env", "host", "version", "exception_type", "source_file", "template", "trace_id"];

    /// <summary>Birkaç alanın değerlerine göre satır sayısı, ilk ve son satırın zamanı.</summary>
    public Task<List<JsonElement>> Groups(string? query, string[] fields, DateTime from, DateTime to, int limit, bool latest, CancellationToken ct)
    {
        var a = Range(from, to);
        var c = QueryLang.Compile(query, a);
        var by = string.Join(", ", fields.Select((f, i) => { if (Columns.Contains(f)) return $"toString({f})"; a["gf" + i] = f; return $"attrs[{{gf{i}:String}}]"; }));
        const string Iso = "'%Y-%m-%dT%H:%i:%S', 'UTC'";
        return _ch.Query($"SELECT [{by}] AS v, count() AS n, formatDateTime(min(ts), {Iso}) || '.' || leftPad(toString(toUnixTimestamp64Nano(min(ts)) % 1000000000), 9, '0') || 'Z' AS a, formatDateTime(max(ts), {Iso}) || '.' || leftPad(toString(toUnixTimestamp64Nano(max(ts)) % 1000000000), 9, '0') || 'Z' AS b, toString(toUnixTimestamp64Nano(max(ts))) AS ns FROM {Db}.logs WHERE {InRange} AND {Mine(a)} AND ({c.Sql}) GROUP BY v ORDER BY {(latest ? "max(ts)" : "n")} DESC, v LIMIT {limit}", a, ct);
    }

    public Task<List<JsonElement>> GroupBy(string? query, string field, DateTime from, DateTime to, int limit, CancellationToken ct)
    {
        var a = Range(from, to);
        var c = QueryLang.Compile(query, a);
        var summary = c.SummaryOnly && field is "level" or "project" or "service" or "env" or "version";
        a["field"] = field;
        var x = Columns.Contains(field) ? $"toString({field})" : "attrs[{field:String}]";
        return summary && (to - from).TotalMinutes >= 5
            ? _ch.Query($"SELECT {x} AS v, sum(count) AS n FROM {Db}.pattern_minutes WHERE {InMinutes} AND {Mine(a)} AND ({c.Sql}) GROUP BY v ORDER BY n DESC LIMIT {limit}", a, ct)
            : _ch.Query($"SELECT {x} AS v, count() AS n FROM {Db}.logs WHERE {InRange} AND {Mine(a)} AND ({c.Sql}) GROUP BY v HAVING v != '' ORDER BY n DESC LIMIT {limit}", a, ct);
    }

    public Task<List<JsonElement>> AttributeKeys(DateTime from, DateTime to, CancellationToken ct)
    {
        var a = Range(from, to);
        return _ch.Query($"SELECT arrayJoin(mapKeys(attrs)) AS k, count() AS n FROM (SELECT attrs FROM {Db}.logs WHERE {InRange} AND {Mine(a)} LIMIT 50000) GROUP BY k ORDER BY n DESC LIMIT 200", a, ct);
    }

    /// <summary>
    /// Kalıpları iki pencerede karşılaştırır. <c>is_new</c>: kalıp bu pencereden önce hiç görülmedi (kalıcı kayıttan okunur).
    /// <c>no_history</c>: servis bu pencerede ya da ondan çok az önce (pencerenin onda birinden kısa) log göndermeye başladı; karşılaştıracak geçmiş yok, bu yüzden "yeni" denmez.
    /// </summary>
    public Task<List<JsonElement>> Patterns(DateTime from, DateTime to, DateTime baseFrom, DateTime baseTo, string? service, string? env, string? minLevel, int limit, string sort, CancellationToken ct, bool gone = false)
    {
        var a = new Dictionary<string, object> { ["from"] = from, ["to"] = to, ["bfrom"] = baseFrom, ["bto"] = baseTo, ["enough"] = from - (to - from) / 10 };
        var mine = Mine(a);
        var w = " AND " + mine;
        if (!string.IsNullOrEmpty(service)) { a["service"] = service; w += " AND service = {service:String}"; }
        if (!string.IsNullOrEmpty(env)) { a["env"] = env; w += " AND env = {env:String}"; }
        if (!string.IsNullOrEmpty(minLevel)) { a["levels"] = QueryLang.Levels.SkipWhile(l => l != Ingest.LogEvent.NormalizeLevel(minLevel)).ToList(); w += " AND level IN {levels:Array(String)}"; }
        var ratio = Math.Max(1, (to - from).TotalSeconds) / Math.Max(1, (baseTo - baseFrom).TotalSeconds);
        a["ratio"] = ratio;
        var order = sort switch { "count" => "count DESC", "last" => "last_seen DESC", "first" => "first_seen DESC", "change" => "is_new DESC, abs(log2((count + 1) / (expected + 1))) DESC", _ => "score DESC, count DESC" };
        return _ch.Query($$"""
            SELECT m.project AS project, m.env AS env, m.service AS service, m.pattern_id AS pattern_id, p.template AS template, p.level AS level, p.exception_type AS exception_type,
                   p.source_file AS source_file, p.source_line AS source_line, p.source_function AS source_function,
                   p.first_seen AS first_seen, p.last_seen AS last_seen, p.first_version AS first_version, p.first_commit AS first_commit, p.total AS total,
                   m.cur AS count, m.base AS before, round(m.base * {ratio:Float64}, 1) AS expected,
                   h.since >= {enough:DateTime64(9, 'UTC')} AS no_history, p.first_seen >= {from:DateTime64(9, 'UTC')} AND NOT no_history AS is_new,
                   multiIf(p.level IN ('error', 'fatal'), 3, p.level = 'warn', 1.5, 0.3) * if(p.exception_type != '', 1.3, 1) * if(is_new, 4, 1) * log2(1 + m.cur) * if(no_history, 1, least(10, greatest(0.1, (m.cur + 1) / (expected + 1)))) AS score
            FROM (
              SELECT project, env, service, pattern_id, sumIf(count, minute >= toStartOfMinute({from:DateTime64(9, 'UTC')}) AND minute < {to:DateTime64(9, 'UTC')}) AS cur,
                     sumIf(count, minute >= {bfrom:DateTime64(9, 'UTC')} AND minute < toStartOfMinute({bto:DateTime64(9, 'UTC')})) AS base
              FROM {{Db}}.pattern_minutes WHERE minute >= toStartOfMinute(least({from:DateTime64(9, 'UTC')}, {bfrom:DateTime64(9, 'UTC')})) AND minute < greatest({to:DateTime64(9, 'UTC')}, {bto:DateTime64(9, 'UTC')}){{w}}
              GROUP BY project, env, service, pattern_id HAVING cur > 0{{(gone ? " OR base > 0" : "")}}
            ) AS m
            INNER JOIN (
              SELECT project, env, service, pattern_id, anyLast(template) AS template, anyLast(level) AS level, anyLast(exception_type) AS exception_type, anyLast(source_file) AS source_file, anyLast(source_line) AS source_line, anyLast(source_function) AS source_function,
                     min(x.first_seen) AS first_seen, max(x.last_seen) AS last_seen, sum(x.total) AS total, argMinMerge(x.first_version) AS first_version, argMinMerge(x.first_commit) AS first_commit
              FROM {{Db}}.patterns AS x WHERE x.last_seen >= {{(gone ? "least({from:DateTime64(9, 'UTC')}, {bfrom:DateTime64(9, 'UTC')})" : "{from:DateTime64(9, 'UTC')}")}} - INTERVAL 1 MINUTE AND {{mine}}{{(string.IsNullOrEmpty(service) ? "" : " AND service = {service:String}")}}{{(string.IsNullOrEmpty(env) ? "" : " AND env = {env:String}")}} GROUP BY project, env, service, pattern_id
            ) AS p USING (project, env, service, pattern_id)
            INNER JOIN (SELECT project, env, service, min(y.first_seen) AS since FROM {{Db}}.patterns AS y WHERE {{mine}} GROUP BY project, env, service) AS h USING (project, env, service)
            ORDER BY {{order}} LIMIT {{limit}}
            """, a, ct);
    }

    public Task<List<JsonElement>> Pattern(ulong id, CancellationToken ct)
    {
        var a = new Dictionary<string, object> { ["id"] = id };
        return _ch.Query($"""
        SELECT project, env, service, pattern_id, anyLast(template) AS template, anyLast(level) AS level, anyLast(exception_type) AS exception_type, anyLast(source_file) AS source_file, anyLast(source_line) AS source_line, anyLast(source_function) AS source_function,
               min(p.first_seen) AS first_seen, max(p.last_seen) AS last_seen, sum(p.total) AS total, argMinMerge(first_version) AS first_version, argMinMerge(first_commit) AS first_commit
        FROM {Db}.patterns AS p WHERE pattern_id = {"{id:UInt64}"} AND {Mine(a)} GROUP BY project, env, service, pattern_id ORDER BY total DESC
        """, a, ct);
    }

    /// <summary>
    /// Kalıplara küçük grafik verisi ekler: "trend" sayıları, ilk "split" tanesi pencereden öncesine aittir.
    /// Parça sayısı iki pencerenin uzunluğuyla orantılı bölünür. Pencerenin başladığı dakika pencereye sayılır; sayılarla tutması için.
    /// </summary>
    public async Task<List<JsonObject>> WithTrend(IReadOnlyCollection<JsonElement> patterns, DateTime baseFrom, DateTime from, DateTime to, CancellationToken ct)
    {
        var list = patterns.Select(p => JsonObject.Create(p)!).ToList();
        if (list.Count == 0) return list;
        double before = Math.Max(60, (from - baseFrom).TotalSeconds), after = Math.Max(60, (to - from).TotalSeconds);
        var (split, parts) = TrendParts(before, after);
        var a = new Dictionary<string, object> { ["bfrom"] = baseFrom, ["from"] = from, ["to"] = to, ["p"] = patterns.Select(p => Str(p, "pattern_id")).Distinct().ToList() };
        var rows = await _ch.Query($$"""
            SELECT project, env, service, pattern_id, sum(count) AS n, if(minute >= toStartOfMinute({from:DateTime64(9, 'UTC')}),
                     {{split}} + least({{parts - split - 1}}, greatest(0, intDiv(dateDiff('second', {from:DateTime64(9, 'UTC')}, minute) * {{parts - split}}, {{(long)after}}))),
                     least({{split - 1}}, greatest(0, intDiv(dateDiff('second', {bfrom:DateTime64(9, 'UTC')}, minute) * {{split}}, {{(long)before}})))) AS part
            FROM {{Db}}.pattern_minutes WHERE minute >= {bfrom:DateTime64(9, 'UTC')} AND minute < {to:DateTime64(9, 'UTC')} AND {{Mine(a)}} AND pattern_id IN (SELECT toUInt64(arrayJoin({p:Array(String)})))
            GROUP BY project, env, service, pattern_id, part
            """, a, ct);
        static string Key(JsonElement e) => $"{Str(e, "project")}|{Str(e, "env")}|{Str(e, "service")}|{Str(e, "pattern_id")}";
        var by = new Dictionary<string, long[]>();
        foreach (var r in rows)
        {
            var k = Key(r);
            if (!by.TryGetValue(k, out var v)) by[k] = v = new long[parts];
            v[(int)Num(r, "part")] += (long)Num(r, "n");
        }

        foreach (var (o, p) in list.Zip(patterns))
        {
            o["trend"] = JsonSerializer.SerializeToNode(by.GetValueOrDefault(Key(p)) ?? new long[parts]);
            o["split"] = split;
        }

        return list;
    }

    /// <summary>Toplam en çok 24 parça, her parça en az 2 dakika. İki pencere eşitse parçalar da eşit bölünür.</summary>
    internal static (int Split, int Parts) TrendParts(double beforeSeconds, double afterSeconds)
    {
        var parts = Math.Clamp((int)((beforeSeconds + afterSeconds) / 120), 2, 24) / 2 * 2;
        return (Math.Clamp((int)Math.Round(parts * beforeSeconds / (beforeSeconds + afterSeconds)), 1, parts - 1), parts);
    }

    /// <summary>Kalıpların penceredeki dağılımı: eşit zaman dilimleri, sunucular ve sık görülen değerler. Hatanın ne zaman ve nerede başladığını gösterir.</summary>
    public async Task<Dictionary<string, Spread>> Spreads(IReadOnlyCollection<ulong> patterns, DateTime from, DateTime to, int parts, CancellationToken ct)
    {
        if (patterns.Count == 0) return [];
        var a = Range(from, to);
        a["p"] = patterns.Select(p => p.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToList();
        var In = "pattern_id IN (SELECT toUInt64(arrayJoin({p:Array(String)}))) AND " + Mine(a);
        var time = _ch.Query($"SELECT project, service, pattern_id, least({parts - 1}, greatest(0, intDiv(dateDiff('second', {{from:DateTime64(9, 'UTC')}}, minute) * {parts}, {Math.Max(60, (long)(to - from).TotalSeconds)}))) AS part, sum(count) AS n FROM {Db}.pattern_minutes WHERE {InMinutes} AND {In} GROUP BY project, service, pattern_id, part", a, ct);
        var hosts = _ch.Query($"SELECT project, service, pattern_id, host, count() AS n FROM {Db}.logs WHERE {InRange} AND {In} GROUP BY project, service, pattern_id, host ORDER BY n DESC LIMIT 5 BY project, service, pattern_id", a, ct);
        var all = _ch.Query($"SELECT project, service, uniqExact(host) AS n FROM {Db}.logs WHERE {InRange} AND (project, service) IN (SELECT DISTINCT project, service FROM {Db}.pattern_minutes WHERE {InMinutes} AND {In}) GROUP BY project, service", a, ct);
        var values = _ch.Query($"SELECT project, service, pattern_id, attrs FROM {Db}.logs WHERE {InRange} AND {In} ORDER BY ts DESC LIMIT 200 BY project, service, pattern_id", a, ct);
        var r = new Dictionary<string, Spread>();
        Spread At(JsonElement e) { var k = SpreadKey(e); if (!r.TryGetValue(k, out var s)) r[k] = s = new(new long[parts], [], []); return s; }
        foreach (var e in await time) At(e).Parts[(int)Num(e, "part")] = (long)Num(e, "n");
        foreach (var e in await hosts) At(e).Hosts.Add((Str(e, "host"), (long)Num(e, "n")));
        var total = (await all).ToDictionary(e => Str(e, "project") + "|" + Str(e, "service"), e => (int)Num(e, "n"));
        foreach (var g in (await values).GroupBy(At))
        {
            var rows = g.ToList();
            if (rows.Count < 10) continue;
            foreach (var v in rows.SelectMany(x => x.GetProperty("attrs").EnumerateObject()).GroupBy(p => (p.Name, Value: p.Value.GetString()!)).Where(v => v.Key.Value.Length is > 0 and < 60 && v.Count() >= rows.Count * 0.7).OrderByDescending(v => v.Count()).Take(5))
                g.Key.Values.Add((v.Key.Name, v.Key.Value, 100 * v.Count() / rows.Count));
        }

        foreach (var (k, s) in r) s.ServiceHosts = total.GetValueOrDefault(k[..k.LastIndexOf('|')]);
        return r;
    }

    public static string SpreadKey(JsonElement e) => Str(e, "project") + "|" + Str(e, "service") + "|" + Str(e, "pattern_id");

    /// <summary>Kalıptan en yeni örnekler; istek zinciri olanlar öne alınır.</summary>
    public Task<List<JsonElement>> Samples(ulong pattern, string? service, DateTime from, DateTime to, int n, CancellationToken ct, string? project = null, List<string>? versions = null)
    {
        var a = Range(from, to);
        a["p"] = pattern;
        var w = " AND " + Mine(a);
        if (project is not null) { a["pr"] = project; w += " AND project = {pr:String}"; }
        if (!string.IsNullOrEmpty(service)) { a["s"] = service; w += " AND service = {s:String}"; }
        if (versions is not null) { a["v"] = versions; w += " AND version IN {v:Array(String)}"; }
        return _ch.Query($"SELECT {RowColumns} FROM {Db}.logs WHERE {InRange} AND pattern_id = {{p:UInt64}}{w} ORDER BY trace_id != '' DESC, ts DESC LIMIT {n}", a, ct);
    }

    /// <summary>Sürümler ve elle bildirilen deploy'lar. Bir servisin ilk sürümü deploy sayılmaz, çünkü öncesi yoktur.</summary>
    public async Task<List<Deploy>> Deploys(DateTime from, DateTime to, string? service, CancellationToken ct)
    {
        var a = Range(from, to);
        a["service"] = service ?? "";
        var auto = _ch.Query($$"""
            SELECT project, env, service, version, first_seen, commit, prev_version, prev_commit FROM (
              SELECT project, env, service, version, first_seen, commit, lagInFrame(version) OVER w AS prev_version, lagInFrame(commit) OVER w AS prev_commit FROM (
                SELECT project, env, service, version, min(v.first_seen) AS first_seen, max(v.commit) AS commit FROM {{Db}}.versions AS v WHERE {{Mine(a)}} GROUP BY project, env, service, version)
              WINDOW w AS (PARTITION BY project, env, service ORDER BY first_seen, version ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING))
            WHERE prev_version != '' AND first_seen >= {from:DateTime64(9, 'UTC')} AND first_seen < {to:DateTime64(9, 'UTC')} AND ({service:String} = '' OR service = {service:String})
            ORDER BY first_seen DESC LIMIT 200
            """, a, ct);
        var manual = _ch.Query($"SELECT value FROM {Db}.meta FINAL WHERE kind = 'deploy' AND deleted = 0 ORDER BY updated DESC LIMIT 1000", null, ct);
        var list = (await auto).Select(r => new Deploy(Str(r, "service"), Str(r, "env"), Str(r, "version"), Str(r, "commit"), Str(r, "prev_version"), Str(r, "prev_commit"), Time(r, "first_seen"), "auto", "", "", [], Str(r, "project"))).ToList();
        foreach (var m in (await manual).Select(r => JsonSerializer.Deserialize<Deploy>(Str(r, "value"), Json.Relaxed)!))
        {
            if (!_scope.Allows(m.Project, m.Service) || m.Time < from || m.Time >= to || (!string.IsNullOrEmpty(service) && m.Service != service)) continue;
            // Aynı sürüm hem bildirildi hem loglarda görüldüyse tek kayda iner; bildirilen kaydın commit bilgisi korunur
            var i = list.FindIndex(d => d.Project == m.Project && d.Service == m.Service && d.Version == m.Version && (m.Env.Length == 0 || d.Env == m.Env));
            if (i >= 0) list[i] = m with { Env = list[i].Env, PreviousVersion = Or(m.PreviousVersion, list[i].PreviousVersion), PreviousCommit = Or(m.PreviousCommit, list[i].PreviousCommit), Commit = Or(m.Commit, list[i].Commit) };
            else list.Add(m);
        }

        return list.OrderByDescending(d => d.Time).ToList();
    }

    private static string Or(string a, string b) => a.Length > 0 ? a : b;

    public Task<List<JsonElement>> Services(DateTime from, DateTime to, CancellationToken ct)
    {
        var a = Range(from, to);
        var mine = Mine(a);
        return _ch.Query($"""
        SELECT c.project AS project, c.service AS service, c.env AS env, c.total AS total, c.errors AS errors, c.warnings AS warnings, d.p50 AS p50, d.p95 AS p95, d.p99 AS p99, d.requests AS requests
        FROM (SELECT project, service, env, sum(count) AS total, sumIf(count, level IN ('error', 'fatal')) AS errors, sumIf(count, level = 'warn') AS warnings FROM {Db}.pattern_minutes WHERE {InMinutes} AND {mine} GROUP BY project, service, env) AS c
        LEFT JOIN (SELECT project, service, env, sum(count) AS requests, quantilesTDigestMerge(0.5, 0.95, 0.99)(q) AS qs, qs[1] AS p50, qs[2] AS p95, qs[3] AS p99 FROM {Db}.durations WHERE {InMinutes} AND {mine} GROUP BY project, service, env) AS d USING (project, service, env)
        ORDER BY errors DESC, total DESC LIMIT 500
        """, a, ct);
    }

    /// <summary>Loglardan çıkan zaman serisi: sayı, hata, süre.</summary>
    public async Task<(int Step, List<JsonElement> Counts, List<JsonElement> Durations)> Series(string service, string? env, DateTime from, DateTime to, CancellationToken ct)
    {
        var a = Range(from, to);
        a["s"] = service; a["e"] = env ?? "";
        var step = Math.Max(60, Step(to - from, 90));
        var w = $"{InMinutes} AND {Mine(a)} AND service = {{s:String}} AND ({{e:String}} = '' OR env = {{e:String}})";
        var c = _ch.Query($"SELECT toStartOfInterval(minute, INTERVAL {step} SECOND) AS t, sum(count) AS total, sumIf(count, level IN ('error', 'fatal')) AS errors FROM {Db}.pattern_minutes WHERE {w} GROUP BY t ORDER BY t", a, ct);
        var d = _ch.Query($"SELECT toStartOfInterval(minute, INTERVAL {step} SECOND) AS t, quantilesTDigestMerge(0.5, 0.95, 0.99)(q) AS q FROM {Db}.durations WHERE {w} GROUP BY t ORDER BY t", a, ct);
        return (step, await c, await d);
    }

    public Task<List<JsonElement>> MetricNames(DateTime from, DateTime to, CancellationToken ct)
    {
        var a = Range(from, to);
        return _ch.Query($"SELECT name, project, service, anyLast(kind) AS kind, anyLast(unit) AS unit, max(ts) AS last_seen FROM {Db}.metrics WHERE {InRange} AND {Mine(a)} GROUP BY name, project, service ORDER BY service, name LIMIT 1000", a, ct);
    }

    /// <summary>
    /// Bir metriğin zaman serisi. Ölçerde ortalama, sayaçta dakikadaki artış, histogramda ölçüm başına ortalama döner.
    /// Birikimli değerler her kaynak için ayrı farka çevrilir; süreç yeniden başlayınca değer düşer, o zaman yeni değerin kendisi artıştır.
    /// </summary>
    public Task<List<JsonElement>> Metric(string name, string service, DateTime from, DateTime to, CancellationToken ct)
    {
        var a = Range(from, to);
        a["n"] = name; a["s"] = service;
        var step = Step(to - from, 90);
        return _ch.Query($"""
            SELECT toStartOfInterval(toDateTime(ts), INTERVAL {step} SECOND) AS t,
                   multiIf(any(kind) = 'gauge', avg(value), any(kind) IN ('counter', 'delta'), sum(dv) * 60 / {step}, sum(dv) / nullIf(sum(dc), 0)) AS value
            FROM (
              SELECT ts, kind, value,
                     multiIf(kind IN ('delta', 'histogram_delta'), value, n = 1, 0, value >= pv AND count >= pc, value - pv, value) AS dv,
                     multiIf(kind = 'histogram_delta', toFloat64(count), n = 1, 0, value >= pv AND count >= pc, toFloat64(count) - toFloat64(pc), toFloat64(count)) AS dc
              FROM (
                SELECT ts, kind, value, count, row_number() OVER w AS n, lagInFrame(value) OVER w AS pv, lagInFrame(count) OVER w AS pc
                FROM {Db}.metrics WHERE {InRange} AND name = {"{n:String}"} AND service = {"{s:String}"} AND {Mine(a)}
                WINDOW w AS (PARTITION BY project, env, host, kind, cityHash64(mapKeys(attrs), mapValues(attrs)) ORDER BY ts ROWS BETWEEN 1 PRECEDING AND CURRENT ROW)
              )
            ) GROUP BY t HAVING isNotNull(value) ORDER BY t
            """, a, ct);
    }

    public sealed record TableSize(string Table, double Rows, double Bytes, double Raw, double Parts, string Oldest);
    public async Task<List<TableSize>> Storage(CancellationToken ct) =>
        [.. (await _ch.QueryShards("SELECT table, sum(rows) AS rows, sum(bytes_on_disk) AS bytes, sum(data_uncompressed_bytes) AS raw, count() AS parts, toString(min(min_time)) AS oldest FROM system.parts WHERE active AND database = {db:String} GROUP BY table", new Dictionary<string, object> { ["db"] = Db }, ct))
            .GroupBy(r => Str(r, "table")).Select(g => new TableSize(g.Key, g.Sum(r => Num(r, "rows")), g.Sum(r => Num(r, "bytes")), g.Sum(r => Num(r, "raw")), g.Sum(r => Num(r, "parts")), g.Min(r => Str(r, "oldest"))!)).OrderByDescending(t => t.Bytes)];

    public static string Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString()! : v.ValueKind == JsonValueKind.Null ? "" : v.GetRawText() : "";
    public static double Num(JsonElement e, string name) => double.TryParse(Str(e, name), CultureInfo.InvariantCulture, out var d) ? d : 0;
    public static DateTime Time(JsonElement e, string name) => DateTime.Parse(Str(e, name), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
}

public sealed record Deploy(string Service, string Env, string Version, string Commit, string PreviousVersion, string PreviousCommit, DateTime Time, string Source, string Url, string Message, string[] Files, string Project = "");

/// <summary>Bir kalıbın zaman, sunucu ve değer dağılımı.</summary>
public sealed record Spread(long[] Parts, List<(string Host, long Count)> Hosts, List<(string Name, string Value, int Percent)> Values) { public int ServiceHosts { get; set; } }
