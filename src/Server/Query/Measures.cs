using System.Text.Json;
using LogServer.Access;
using LogServer.Storage;

namespace LogServer.Query;

/// <summary>Pano parçasının ve metrik uyarısının ölçtüğü şey.</summary>
/// <param name="Source">logs: aramaya uyan satır sayısı. duration: istek süresi. metric: OpenTelemetry metriği.</param>
/// <param name="Agg">duration: p50, p95, p99, avg, max. metric: ölçerde avg, max, min; sayaçta her zaman dakikadaki artış.</param>
/// <param name="Group">Sütun ya da öznitelik adı; boşsa tek seri.</param>
public sealed partial record Measure(string Source = "logs", string Query = "", string Metric = "", string Agg = "", string Service = "", string Env = "", string Group = "")
{
    // Metrik tablosunda olmayan sütunlar; adlar sorguda düz yazılır, değerler ise parametredir
    [System.Text.RegularExpressions.GeneratedRegex(@"\b(level|version|commit|message|template|trace_id|span_id|exception|exception_type|source_file|source_line|source_function|pattern_id|id|duration_ms)\b")] private static partial System.Text.RegularExpressions.Regex LogOnly();

    public Measure Checked()
    {
        if (Source is not ("logs" or "duration" or "metric")) throw new ArgumentException("measure_source");
        if (Source == "metric" && string.IsNullOrWhiteSpace(Metric)) throw new ArgumentException("measure_metric");
        if (Agg is not ("" or "p50" or "p95" or "p99" or "avg" or "max" or "min") || Source == "metric" && Agg.StartsWith('p') || Source == "duration" && Agg == "min") throw new ArgumentException("measure_agg");
        var x = this with { Query = AccessEndpoints.Text(Query, 2000), Metric = AccessEndpoints.Text(Metric, 300), Service = AccessEndpoints.Text(Service, 200), Env = AccessEndpoints.Text(Env, 200), Group = AccessEndpoints.Text(Group, 200) };
        var c = QueryLang.Compile(x.Query, []);
        if (x.Source == "metric" && (LogOnly().IsMatch(c.Sql) || x.Group is "level" or "version" or "exception_type" or "template" or "source_file")) throw new ArgumentException("measure_filter");
        return x;
    }
}

/// <param name="Name">Grubun değeri. null: gruplama yok; "\u0000other": listeye girmeyenlerin toplamı.</param>
public sealed record Line(string? Name, List<(DateTime T, double V)> Points);

public sealed partial class Measures(ClickHouse ch, Scope scope)
{
    [System.Text.RegularExpressions.GeneratedRegex(@"hasAllTokens\(mapValues\(attrs\), \{\w+:Array\(String\)\}\) AND ")] private static partial System.Text.RegularExpressions.Regex Tokens();
    public const string Other = "\u0000other";
    private static readonly string[] Columns = ["level", "project", "service", "env", "host", "version", "exception_type", "template", "source_file"];
    private readonly ClickHouse _ch = ch;
    private readonly Scope _scope = scope;

    /// <summary>Zaman serisi. Grup varsa en büyük <paramref name="top"/> tanesi ayrı, kalanı tek çizgidir (yalnızca toplanabilen sayımda).</summary>
    public async Task<List<Line>> Series(Measure m, DateTime from, DateTime to, int step, int top, CancellationToken ct)
    {
        List<string>? names = null;
        if (m.Group.Length > 0) names = (await Rows(m, from, to, 0, null, top + 1, ct)).Select(r => LogQueries.Str(r, "g")).Take(top).ToList();
        var rows = await Rows(m, from, to, step, names, 0, ct);
        return rows.GroupBy(r => m.Group.Length == 0 ? null : LogQueries.Str(r, "g")).Select(g => new Line(g.Key, [.. g.Select(r => (LogQueries.Time(r, "t"), LogQueries.Num(r, "v")))]))
            .OrderBy(l => l.Name == Other ? int.MaxValue : names?.IndexOf(l.Name ?? "") ?? 0).ToList();
    }

    /// <summary>Bütün aralık için tek sayı; ölçüm hiç yoksa null. Satır sayısında yokluk sıfırdır.</summary>
    public async Task<double?> Value(Measure m, DateTime from, DateTime to, CancellationToken ct)
    {
        var r = await Rows(m with { Group = "" }, from, to, 0, null, 0, ct);
        return r.Count > 0 && LogQueries.Str(r[0], "v") is { Length: > 0 } v ? double.Parse(v, System.Globalization.CultureInfo.InvariantCulture) : m.Source == "logs" ? 0 : null;
    }

    public async Task<List<(string Name, double Value)>> Top(Measure m, DateTime from, DateTime to, int limit, CancellationToken ct) =>
        (await Rows(m, from, to, 0, null, limit, ct)).Select(r => (LogQueries.Str(r, "g"), LogQueries.Num(r, "v"))).ToList();

    /// <summary>Metriğin birimi. Sayaçlar dakikadaki artış olarak ölçüldüğü için "/min" ile biter.</summary>
    public async Task<string> Unit(Measure m, CancellationToken ct)
    {
        if (m.Source != "metric") return "";
        var a = new Dictionary<string, object> { ["name"] = m.Metric };
        var r = await _ch.Query($"SELECT anyLast(kind) AS kind, anyLast(unit) AS unit FROM {_ch.Db}.metrics WHERE name = {{name:String}} AND ts >= now() - INTERVAL 7 DAY AND {_scope.Sql(a)}", a, ct);
        return r.Count == 0 ? "" : LogQueries.Str(r[0], "unit") + (LogQueries.Str(r[0], "kind") is "counter" or "delta" ? "/min" : "");
    }

    /// <param name="step">0: bütün aralık tek değer.</param>
    private Task<List<JsonElement>> Rows(Measure m, DateTime from, DateTime to, int step, List<string>? names, int limit, CancellationToken ct)
    {
        var a = new Dictionary<string, object> { ["from"] = from, ["to"] = to };
        var c = QueryLang.Compile(m.Query, a);
        // Metrik tablosunda kelime indeksi yok; aynı koşulun indeks elemesi çıkarılır, eşitliğin kendisi kalır
        var where = _scope.Sql(a) + $" AND ({(m.Source == "metric" ? Tokens().Replace(c.Sql, "") : c.Sql)})";
        if (m.Service.Length > 0) { a["ms"] = m.Service; where += " AND service = {ms:String}"; }
        if (m.Env.Length > 0) { a["me"] = m.Env; where += " AND env = {me:String}"; }
        a["mg"] = m.Group;
        var column = Columns.Contains(m.Group);
        var group = m.Group.Length == 0 ? "''" : column ? $"toString({m.Group})" : "attrs[{mg:String}]";
        if (names is not null) { a["mn"] = names; group = m.Source == "logs" ? $"if({group} IN {{mn:Array(String)}}, {group}, '\\0other')" : group; if (m.Source != "logs") where += $" AND {group} IN {{mn:Array(String)}}"; }
        var seconds = Math.Max(1, (to - from).TotalSeconds);
        string Bucket(string column) => step == 0 ? "toDateTime(0, 'UTC')" : $"toStartOfInterval(toDateTime({column}), INTERVAL {step} SECOND)";
        const string InRange = "ts >= {from:DateTime64(9, 'UTC')} AND ts < {to:DateTime64(9, 'UTC')}", InMinutes = "minute >= toStartOfMinute({from:DateTime64(9, 'UTC')}) AND minute < {to:DateTime64(9, 'UTC')}";
        var tail = $"GROUP BY t, g HAVING isNotNull(v){(m.Group.Length > 0 && names is null ? " AND g != ''" : "")} ORDER BY {(step == 0 ? "v DESC" : "t")}{(limit > 0 ? $" LIMIT {limit}" : " LIMIT 20000")}";
        // Özet tablolar dakikalıktır; daha ince adım ya da kısa aralık ham loglardan okunur
        var minutes = (step == 0 ? seconds >= 600 : step >= 60) && (m.Group.Length == 0 || m.Group is "project" or "service" or "env" || m.Source == "logs" && m.Group is "level" or "version");
        switch (m.Source)
        {
            case "logs":
                return minutes && c.SummaryOnly
                    ? _ch.Query($"SELECT {Bucket("minute")} AS t, {group} AS g, sum(count) AS v FROM {_ch.Db}.pattern_minutes WHERE {InMinutes} AND {where} {tail}", a, ct)
                    : _ch.Query($"SELECT {Bucket("ts")} AS t, {group} AS g, count() AS v FROM {_ch.Db}.logs WHERE {InRange} AND {where} {tail}", a, ct);
            case "duration":
                var q = m.Agg switch { "p50" => 0.5, "p99" => 0.99, _ => 0.95 };
                return minutes && m.Query.Length == 0 && m.Agg is "" or "p50" or "p95" or "p99"
                    ? _ch.Query($"SELECT {Bucket("minute")} AS t, {group} AS g, toFloat64(quantilesTDigestMerge(0.5, 0.95, 0.99)(q)[{(q == 0.5 ? 1 : q == 0.95 ? 2 : 3)}]) AS v FROM {_ch.Db}.durations WHERE {InMinutes} AND {where} {tail}", a, ct)
                    : _ch.Query($"SELECT {Bucket("ts")} AS t, {group} AS g, toFloat64({(m.Agg == "avg" ? "avg(duration_ms)" : m.Agg == "max" ? "max(duration_ms)" : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"quantileTDigest({q})(duration_ms)"))}) AS v FROM {_ch.Db}.logs WHERE {InRange} AND isFinite(duration_ms) AND {where} {tail}", a, ct);
            default:
                a["mm"] = m.Metric;
                // Birikimli değerler her kaynak için ayrı farka çevrilir; ayrıntısı LogQueries.Metric'te
                return _ch.Query($"""
                    SELECT {Bucket("ts")} AS t, g, multiIf(any(kind) = 'gauge', {(m.Agg is "max" or "min" ? m.Agg : "avg")}(value), any(kind) IN ('counter', 'delta'), sum(dv) * 60 / {(step == 0 ? seconds.ToString(System.Globalization.CultureInfo.InvariantCulture) : step.ToString())}, sum(dv) / nullIf(sum(dc), 0)) AS v
                    FROM (
                      SELECT ts, g, kind, value,
                             multiIf(kind IN ('delta', 'histogram_delta'), value, n = 1, 0, value >= pv AND count >= pc, value - pv, value) AS dv,
                             multiIf(kind = 'histogram_delta', toFloat64(count), n = 1, 0, value >= pv AND count >= pc, toFloat64(count) - toFloat64(pc), toFloat64(count)) AS dc
                      FROM (
                        SELECT ts, {group} AS g, kind, value, count, row_number() OVER w AS n, lagInFrame(value) OVER w AS pv, lagInFrame(count) OVER w AS pc
                        FROM {_ch.Db}.metrics WHERE {InRange} AND name = {"{mm:String}"} AND {where}
                        WINDOW w AS (PARTITION BY project, service, env, host, kind, cityHash64(mapKeys(attrs), mapValues(attrs)) ORDER BY ts ROWS BETWEEN 1 PRECEDING AND CURRENT ROW)
                      )
                    ) {tail}
                    """, a, ct);
        }
    }
}
