using System.Globalization;
using System.Text.Json;
using LogServer.Access;
using LogServer.Query;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Apm;

/// <summary>Seçilen kayıtlar kalanından nasıl ayrılıyor?</summary>
/// <param name="Source">logs ya da traces</param>
/// <param name="Pick">errors, slow ya da query</param>
/// <param name="SlowMs">Boşsa en yavaş yüzde beşin sınırı.</param>
/// <param name="PickQuery">Pick query ise: aynı arama diliyle seçim (yalnızca loglarda).</param>
public sealed record CompareRequest(string? Source, string? Pick, string? Query, string? PickQuery, string? Service, string? Env, string? Operation, double? SlowMs, string? From, string? To);
public sealed record Difference(string Field, List<DifferentValue> Values);
/// <param name="Picked">Seçilenlerde bu değeri taşıyanların payı, 0-1.</param>
public sealed record DifferentValue(string Value, double Picked, double Rest);

/// <summary>Tek işlemin ayrıntısı, metriklerin listesi ve karşılaştırma. Her sorgu kişinin kapsamıyla sınırlıdır.</summary>
public sealed class ApmQueries(ClickHouse ch, Scope scope)
{
    private readonly ClickHouse _ch = ch;
    private readonly Scope _scope = scope;
    private const string InRange = "ts >= {from:DateTime64(9, 'UTC')} AND ts < {to:DateTime64(9, 'UTC')}";
    // Listedeki işlemlerle aynı sayılar çıksın diye aynı koşul: servise dışarıdan giren iş
    private const string Entry = "(parent_id = '' OR kind IN ('server', 'consumer'))";
    private const string Stats = "count() AS n, countIf(status = 'error') AS f, quantilesTDigest(0.5, 0.95, 0.99)(duration_ms) AS q, avg(duration_ms) AS mean, max(duration_ms) AS slowest";

    private string Operation(string service, string name, string? env, DateTime from, DateTime to, Dictionary<string, object> a)
    {
        a["from"] = from; a["to"] = to; a["s"] = service; a["o"] = name;
        var w = $"{InRange} AND {_scope.Sql(a)} AND service = {{s:String}} AND name = {{o:String}}";
        if (!string.IsNullOrEmpty(env)) { a["e"] = env; w += " AND env = {e:String}"; }
        return w;
    }

    public async Task<JsonElement> Total(string service, string name, string? env, DateTime from, DateTime to, CancellationToken ct)
    {
        var a = new Dictionary<string, object>();
        var w = Operation(service, name, env, from, to, a);
        return (await _ch.Query($"SELECT {Stats} FROM {Thinning.Requests(_ch)} WHERE {w}", a, ct))[0];
    }

    public Task<List<JsonElement>> Series(string service, string name, string? env, DateTime from, DateTime to, int step, CancellationToken ct)
    {
        var a = new Dictionary<string, object>();
        var w = Operation(service, name, env, from, to, a);
        return _ch.Query($"SELECT toStartOfInterval(toDateTime(ts), INTERVAL {step} SECOND) AS t, count() AS n, countIf(status = 'error') AS f, quantilesTDigest(0.5, 0.95, 0.99)(duration_ms) AS q FROM {Thinning.Requests(_ch)} WHERE {w} GROUP BY t ORDER BY t", a, ct);
    }

    /// <summary>Sürelerin zamana dağılımı. Satır numarası b: süre 2^(b/2) ile 2^((b+1)/2) ms arasındadır; hızlı ve yavaş istekler aynı resme sığar.</summary>
    public Task<List<JsonElement>> Heat(string service, string name, string? env, DateTime from, DateTime to, int step, CancellationToken ct)
    {
        var a = new Dictionary<string, object>();
        var w = Operation(service, name, env, from, to, a);
        return _ch.Query($"SELECT toStartOfInterval(toDateTime(ts), INTERVAL {step} SECOND) AS t, toInt32(least(44, greatest(-7, floor(log2(greatest(duration_ms, 0.01)) * 2)))) AS b, count() AS n, countIf(status = 'error') AS f FROM {Thinning.Requests(_ch)} WHERE {w} GROUP BY t, b ORDER BY t, b", a, ct);
    }

    public Task<List<JsonElement>> Metrics(DateTime from, DateTime to, CancellationToken ct)
    {
        var a = new Dictionary<string, object> { ["from"] = from, ["to"] = to };
        return _ch.Query($"SELECT name, anyLast(kind) AS kind, anyLast(unit) AS unit, arraySort(groupUniqArray(50)(toString(service))) AS services, max(ts) AS last_seen FROM {_ch.Db}.metrics WHERE {InRange} AND {_scope.Sql(a)} GROUP BY name ORDER BY name LIMIT 3000", a, ct);
    }

    /// <summary>Metriğin ayrılabileceği alanlar ve en sık değerleri; son ölçümlerden okunur.</summary>
    public async Task<object> Labels(string name, DateTime from, DateTime to, CancellationToken ct)
    {
        var a = new Dictionary<string, object> { ["from"] = from, ["to"] = to, ["n"] = name };
        var rows = await _ch.Query($"""
            SELECT kv.1 AS k, kv.2 AS v, count() AS n FROM (
              SELECT arrayJoin(arrayConcat([('service', CAST(service AS String)), ('env', CAST(env AS String)), ('host', CAST(host AS String))], arrayMap((x, y) -> (CAST(x AS String), y), mapKeys(attrs), mapValues(attrs)))) AS kv
              FROM (SELECT service, env, host, attrs FROM {_ch.Db}.metrics WHERE {InRange} AND name = {"{n:String}"} AND {_scope.Sql(a)} LIMIT 20000)
            ) WHERE v != '' GROUP BY k, v ORDER BY n DESC LIMIT 20 BY k LIMIT 1000
            """, a, ct);
        return rows.GroupBy(r => Str(r, "k")).Select(g => new { name = g.Key, values = g.Select(r => Str(r, "v")) });
    }

    // ---- karşılaştırma

    private const int Sample = 20_000;

    public async Task<object> Compare(CompareRequest r, CancellationToken ct)
    {
        var logs = r.Source == "logs";
        if (r.Source is not ("logs" or "traces")) throw new ArgumentException("compare_source");
        if (r.Pick is not ("errors" or "slow" or "query") || r.Pick == "query" && (!logs || string.IsNullOrWhiteSpace(r.PickQuery))) throw new ArgumentException("compare_pick");
        if (r.SlowMs is { } given && !(given is >= 0 and < 1e12)) throw new ArgumentException("compare_slow");
        var (from, to) = TimeArg.Range(r.From, r.To);
        var a = new Dictionary<string, object> { ["from"] = from, ["to"] = to };
        var table = $"{_ch.Db}.{(logs ? "logs" : "spans")}";
        var w = $"{InRange} AND {_scope.Sql(a)}";
        if (logs) w += $" AND ({QueryLang.Compile(r.Query, a).Sql})";
        else
        {
            w += $" AND {Entry}";
            if (!string.IsNullOrEmpty(r.Operation)) { a["o"] = r.Operation; w += " AND name = {o:String}"; }
            if (!string.IsNullOrWhiteSpace(r.Query)) { a["t"] = r.Query.Trim(); w += " AND (positionCaseInsensitiveUTF8(name, {t:String}) > 0 OR arrayExists(v -> positionCaseInsensitiveUTF8(v, {t:String}) > 0, mapValues(attrs)))"; }
        }

        if (!string.IsNullOrEmpty(r.Service)) { a["s"] = r.Service; w += " AND service = {s:String}"; }
        if (!string.IsNullOrEmpty(r.Env)) { a["e"] = r.Env; w += " AND env = {e:String}"; }
        if (r.Pick == "slow" && logs) w += " AND isFinite(duration_ms)";
        double? slow = null;
        if (r.Pick == "slow")
        {
            slow = r.SlowMs is > 0 and var ms ? ms : (await _ch.Query($"SELECT quantileTDigest(0.95)(duration_ms) AS x FROM {table} WHERE {w}", a, ct)) is [var one] ? Num(one, "x") : 0;
            a["ms"] = slow;
        }

        var pick = r.Pick switch { "errors" => logs ? "level IN ('error', 'fatal')" : "status = 'error'", "slow" => "duration_ms >= {ms:Float64}", _ => QueryLang.Compile(r.PickQuery, a, logs).Sql };
        var count = (await _ch.Query($"SELECT countIf(z) AS a, countIf(NOT z) AS b FROM (SELECT ({pick}) AS z FROM {table} WHERE {w})", a, ct))[0];
        double picked = Num(count, "a"), rest = Num(count, "b");
        if (picked == 0 || rest == 0) return new { from, to, picked, rest, slowMs = slow, differences = Array.Empty<Difference>() };

        // Her gruptan eşit büyüklükte, aralığın tamamına yayılan örnek: numaranın özetine göre seçilir
        long ka = Math.Max(1, (long)Math.Ceiling(picked / Sample)), kb = Math.Max(1, (long)Math.Ceiling(rest / Sample));
        var hash = logs ? "intHash64(id)" : "cityHash64(span_id)";
        string[] columns = logs ? ["project", "service", "env", "host", "version", "source_file"] : ["project", "service", "env", "host", "version", "name"];
        a["ea"] = picked / ka; a["eb"] = rest / kb;
        var rows = await _ch.Query($$"""
            SELECT kv.1 AS k, kv.2 AS v, countIf(z) AS a, countIf(NOT z) AS b FROM (
              SELECT z, arrayJoin(arrayConcat([('', ''), {{string.Join(", ", columns.Select(c => $"('{c}', CAST({c} AS String))"))}}], arrayFilter(x -> length(x.2) BETWEEN 1 AND 150, arrayMap((x, y) -> (CAST(x AS String), y), mapKeys(attrs), mapValues(attrs))))) AS kv
              FROM (SELECT {{string.Join(", ", columns)}}, attrs, ({{pick}}) AS z, {{hash}} AS h FROM {{table}} WHERE {{w}} AND if({{pick}}, h % {{ka}} = 0, h % {{kb}} = 0))
            ) GROUP BY k, v HAVING k = '' OR a + b >= 5 ORDER BY k = '' DESC, abs(a / {ea:Float64} - b / {eb:Float64}) DESC LIMIT 6 BY k LIMIT 400
            """, a, ct, 30);
        return new { from, to, picked, rest, slowMs = slow, differences = Rank(rows) };
    }

    /// <summary>Alanları en çok ayrışan değerine göre sıralar. Payı neredeyse aynı olan değerler ve alanlar düşer.</summary>
    internal static List<Difference> Rank(List<JsonElement> rows)
    {
        var all = rows.FirstOrDefault(r => Str(r, "k").Length == 0);
        if (all.ValueKind != JsonValueKind.Object) return [];
        double a = Math.Max(1, Num(all, "a")), b = Math.Max(1, Num(all, "b"));
        return [.. rows.Where(r => Str(r, "k").Length > 0).GroupBy(r => Str(r, "k"))
            .Select(g => new Difference(g.Key, [.. g.Select(r => new DifferentValue(g.Key == "project" ? Project.Shown(Str(r, "v")) : Str(r, "v"), Math.Round(Num(r, "a") / a, 4), Math.Round(Num(r, "b") / b, 4))).Where(v => Math.Abs(v.Picked - v.Rest) >= 0.03).OrderByDescending(v => Math.Abs(v.Picked - v.Rest)).ThenByDescending(v => v.Picked).Take(5)]))
            .Where(d => d.Values.Count > 0).OrderByDescending(d => Math.Abs(d.Values[0].Picked - d.Values[0].Rest)).ThenBy(d => d.Field, StringComparer.Ordinal).Take(25)];
    }
}

public static class ApmEndpoints
{
    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api").Need(Perm.Logs);
        static ApmQueries Q(HttpContext c, ClickHouse ch) => new(ch, c.Reads());

        api.MapGet("/map", async (HttpContext c, ClickHouse ch, MetaStore m, string? env, string? from, string? to, CancellationToken ct) =>
        {
            var (f, t) = TimeArg.Range(from, to);
            return Results.Json(await CallMap.Read(ch, m, c.Reads(), env, f, t, 200, ct));
        });
        api.MapGet("/operation", async (HttpContext c, ClickHouse ch, string service, string name, string? env, string? from, string? to, CancellationToken ct) =>
        {
            var (f, t) = TimeArg.Range(from, to);
            var q = Q(c, ch);
            var step = Step(t - f, 60);
            Task<JsonElement> now = q.Total(service, name, env, f, t, ct), before = q.Total(service, name, env, f - (t - f), f, ct);
            Task<List<JsonElement>> series = q.Series(service, name, env, f, t, step, ct), heat = q.Heat(service, name, env, f, t, step, ct);
            return Results.Json(new { from = f, to = t, step, total = await now, before = await before, series = await series, heat = await heat });
        });
        // Yayından önceki ve sonraki eşit uzunlukta iki aralık; yayın yeniyse ikisi de kısalır
        api.MapGet("/operation/deploy", async (HttpContext c, ClickHouse ch, string service, string name, DateTime at, string? env, int? hours, CancellationToken ct) =>
        {
            var when = at.ToUniversalTime();
            var span = DateTime.UtcNow - when;
            if (span <= TimeSpan.Zero) throw new ArgumentException("deploy_time");
            var most = TimeSpan.FromHours(Math.Clamp(hours ?? 24, 1, 168));
            if (span > most) span = most;
            var q = Q(c, ch);
            Task<JsonElement> before = q.Total(service, name, env, when - span, when, ct), after = q.Total(service, name, env, when, when + span, ct);
            return Results.Json(new { seconds = span.TotalSeconds, before = await before, after = await after });
        });
        api.MapGet("/metrics/names", async (HttpContext c, ClickHouse ch, string? from, string? to, CancellationToken ct) => { var (f, t) = TimeArg.Range(from, to); return Results.Json(await Q(c, ch).Metrics(f, t, ct)); });
        api.MapGet("/metrics/labels", async (HttpContext c, ClickHouse ch, string name, string? from, string? to, CancellationToken ct) => { var (f, t) = TimeArg.Range(from, to); return Results.Json(await Q(c, ch).Labels(name, f, t, ct)); });
        api.MapPost("/compare", async (HttpContext c, ClickHouse ch, CompareRequest r, CancellationToken ct) => Results.Json(await Q(c, ch).Compare(r, ct)));
    }
}
