using System.Text.Json;
using LogServer.Access;
using LogServer.Ingest;
using LogServer.Query;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Apm;

/// <summary>Haritadaki kutu.</summary>
/// <param name="Kind">service, db, queue, external ya da hidden (kişinin göremediği servis).</param>
public sealed record MapNode(string Id, string Kind, string Name, string Project, string System, long Count, long Errors, double[]? Q);
public sealed record MapEdge(string From, string To, long Count, long Errors, double[]? Q);

/// <summary>
/// Kim kimi çağırıyor. Adımlar dakikada bir eşleştirilip özet tabloya yazılır, harita yalnızca özeti okur: yüz milyonlarca adımda da hızlı açılır.
/// Sunucu birden fazlaysa kirayı alan yazar. Aynı dakika yeniden yazılabilir; okurken dakikanın son yazılışı geçerlidir.
/// </summary>
public sealed class CallMap(ClickHouse ch, MetaStore meta, Bootstrap boot, ILogger<CallMap> log) : BackgroundService
{
    /// <param name="Done">Buraya kadar yazıldı.</param>
    /// <param name="Settled">Buraya kadar ikinci kez yazıldı: geç gelen adımlar da sayıldı.</param>
    /// <param name="Back">Kurulumdan önceki izler geriye doğru buraya kadar yazıldı.</param>
    public sealed record State(DateTime Done, DateTime Settled, DateTime Back);
    private readonly ClickHouse _ch = ch;
    private readonly MetaStore _meta = meta;
    private readonly Bootstrap _boot = boot;
    private readonly ILogger<CallMap> _log = log;
    private static readonly TimeSpan Late = TimeSpan.FromMinutes(10), History = TimeSpan.FromHours(24), Window = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            await _boot.SchemaReady.WaitAsync(stop);
            while (true)
            {
                try { if (_boot.Works && _meta.Ready && await _meta.Lease("calls", TimeSpan.FromMinutes(3), stop)) await Step(DateTime.UtcNow, stop); }
                catch (Exception e) when (!stop.IsCancellationRequested && e is ClickHouseException or HttpRequestException or IOException or TaskCanceledException or JsonException) { _log.LogWarning("The service map could not be updated, will retry: {Error}", e.Message.Split('\n')[0]); }
                await Task.Delay(TimeSpan.FromSeconds(20), stop);
            }
        }
        catch (OperationCanceledException) { }
    }

    public static async Task<State?> Progress(MetaStore meta, CancellationToken ct) => await meta.Get("state", "calls", ct) is { } v ? v.Deserialize<State>() : null;

    /// <summary>Sıradaki pencereler: önce yeni dakikalar, sonra geç gelenler için ikinci yazış, en son geçmiş. Hepsi bitince boş döner.</summary>
    internal static (DateTime From, DateTime To, State Next)? Plan(State? s, DateTime now)
    {
        static DateTime Floor(DateTime t) => new(t.Ticks - t.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);
        var end = Floor(now.AddSeconds(-30));
        s ??= new(end.AddHours(-1), end.AddHours(-1), end.AddHours(-1));
        if (s.Done < end - History) s = new(end - History, end - History, end - History);
        if (s.Done < end)
        {
            var to = s.Done.AddMinutes(10) < end ? s.Done.AddMinutes(10) : end;
            return (s.Done, to, s with { Done = to, Settled = to <= end - Late && s.Settled >= s.Done ? to : s.Settled });
        }

        if (s.Settled < end - Late)
        {
            var to = s.Settled.AddMinutes(10) < end - Late ? s.Settled.AddMinutes(10) : end - Late;
            return (s.Settled, to, s with { Settled = to });
        }

        if (s.Back > end - History) { var from = s.Back.AddMinutes(-10); return (from, s.Back, s with { Back = from }); }
        return null;
    }

    private async Task Step(DateTime now, CancellationToken ct)
    {
        var s = await Progress(_meta, ct);
        var end = Environment.TickCount64 + 60_000;
        while (Environment.TickCount64 < end && Plan(s, now) is { } p && await _meta.Lease("calls", TimeSpan.FromMinutes(3), ct))
        {
            await Write(p.From, p.To, ct);
            s = p.Next;
            await _meta.Put("state", "calls", JsonSerializer.Serialize(s), ct);
        }

        if (now < _nextLook || Plan(s, now) is not null) return;
        _nextLook = now.AddMinutes(2);
        await Rewrite(now, end, ct);
    }

    /// <summary>Çok geç gelen adımlar (ağı kesilen sunucu, geriye dönük aktarım): yazıldıktan sonra adım sayısı artan pencereler yeniden yazılır.</summary>
    /// <param name="From">Sayımın başladığı an; bundan sonraki pencerelerden listede olmayanlar boştu.</param>
    /// <param name="Counts">Pencerenin başlangıcı (Unix saniyesi) → görülen adım sayısı.</param>
    public sealed record Seen(DateTime From, DateTime To, Dictionary<long, long> Counts);
    private DateTime _nextLook;

    private async Task Rewrite(DateTime now, long end, CancellationToken ct)
    {
        var to = new DateTime((now - Late).Ticks / Window.Ticks * Window.Ticks, DateTimeKind.Utc);
        var rows = await _ch.Query($"SELECT toUnixTimestamp(toStartOfInterval(ts, INTERVAL 10 MINUTE, 'UTC')) AS w, count() AS n FROM {(_ch.Shards > 1 ? _ch.Db + "_all" : _ch.Db)}.spans WHERE ts >= {{from:DateTime64(9, 'UTC')}} AND ts < {{to:DateTime64(9, 'UTC')}} GROUP BY w",
            new Dictionary<string, object> { ["from"] = to - History, ["to"] = to }, ct);
        var counts = rows.ToDictionary(r => (long)LogQueries.Num(r, "w"), r => (long)LogQueries.Num(r, "n"));
        var seen = await _meta.Get("state", "calls-seen", ct) is { } v ? v.Deserialize<Seen>() : null;
        // İzleri seyreltilmiş saat yeniden sayılmaz: kalan izler çağrıların yalnızca bir bölümüdür
        var thinned = await _meta.Get("job", "thin", ct) is { } j ? new DateTimeOffset(j.GetProperty("Hour").GetDateTime().ToUniversalTime().AddHours(1)).ToUnixTimeSeconds() : 0;
        foreach (var w in Grown(seen, counts, to).Where(w => w >= thinned))
        {
            if (Environment.TickCount64 > end || !await _meta.Lease("calls", TimeSpan.FromMinutes(3), ct)) { counts[w] = seen?.Counts.GetValueOrDefault(w) ?? 0; continue; } // sonraki turda
            var from = DateTimeOffset.FromUnixTimeSeconds(w).UtcDateTime;
            await Write(from, from + Window, ct);
        }

        await _meta.Put("state", "calls-seen", JsonSerializer.Serialize(new Seen(to - History, to, counts)), ct);
    }

    /// <summary>
    /// Son bakıştan beri büyüyen pencereler, yeniden eskiye. Yeni dolan tek pencere az önce iki kez yazıldığı için atlanır.
    /// İlk bakışta ya da uzun aradan sonra pencerenin yazıldığı anda kaç adım olduğu bilinmez (boşken yazılmış olabilir); hepsi bir kez daha yazılır.
    /// </summary>
    internal static List<long> Grown(Seen? seen, Dictionary<long, long> now, DateTime to)
    {
        static long Unix(DateTime t) => new DateTimeOffset(t).ToUnixTimeSeconds();
        if (seen is null) return [.. now.Keys.OrderDescending()];
        var away = to - seen.To > Window;
        return [.. now.Where(x => x.Key >= Unix(seen.From) && (x.Key < Unix(seen.To) ? x.Value > seen.Counts.GetValueOrDefault(x.Key) : away)).Select(x => x.Key).OrderDescending()];
    }

    private async Task Write(DateTime from, DateTime to, CancellationToken ct)
    {
        try
        {
            await _ch.Execute(Sql(_ch.Db, _ch.Shards > 1), ct, "&max_execution_time=60&max_memory_usage=2000000000&max_bytes_before_external_group_by=800000000&max_bytes_before_external_sort=800000000&priority=4&insert_deduplicate=0" + (_ch.Shards > 1 ? "&distributed_product_mode=global&load_balancing=in_order" : ""),
                new Dictionary<string, object> { ["from"] = from, ["to"] = to, ["made"] = DateTime.UtcNow });
        }
        catch (ClickHouseException e) when (e.TimedOut || e.OutOfMemory)
        {
            // Çok yoğun dakika tek başına denenir; o da sığmazsa atlanır, harita o dakikasız sürer
            if ((to - from).TotalMinutes <= 1) { _log.LogWarning("The service map skips {Minute}: too many spans", from); return; }
            for (var m = from; m < to; m = m.AddMinutes(1)) await Write(m, m.AddMinutes(1), ct);
        }
    }

    private static string First(params string[] keys) => "multiIf(" + string.Concat(keys.Select(k => $"attrs['{k}'] != '', attrs['{k}'], ")) + "'')";

    /// <summary>
    /// Çağıran adım, karşı tarafın "server" adımıyla eşleşirse servisten servise çağrıdır. Eşleşmezse karşı taraf iz göndermiyordur; adı öznitelikten okunur.
    /// Kuyruktan geçen iş iki parçadır: yazan servis → kuyruk ve kuyruk → okuyan servis.
    /// </summary>
    internal static string Sql(string db, bool shards)
    {
        var spans = (shards ? db + "_all" : db) + ".spans";
        const string In = "ts >= {from:DateTime64(9, 'UTC')} AND ts < {to:DateTime64(9, 'UTC')}";
        const string Place = "toStartOfMinute(ts) AS m, toString(project) AS p, toString(env) AS e, toString(service) AS s";
        var system = $"substring({First("db.system.name", "db.system", "messaging.system")}, 1, 60)";
        var queue = $"substring({First("messaging.destination.name", "messaging.destination", "server.address", "net.peer.name", "messaging.system")}, 1, 200)";
        var dbName = First("db.namespace", "db.name", "server.address", "net.peer.name", "db.system.name", "db.system");
        var other = $"multiIf(attrs['peer.service'] != '', attrs['peer.service'], attrs['server.address'] != '', attrs['server.address'], attrs['net.peer.name'] != '', attrs['net.peer.name'], attrs['http.host'] != '', attrs['http.host'], domain({First("url.full", "http.url")}))";
        return $"""
            INSERT INTO {db}.call_minutes (minute, project, env, service, dir, kind, peer, peer_project, system, count, errors, q, made)
            SELECT m, p, e, s, d, k, x, xp, y, count() AS n, countIf(bad) AS f, quantilesTDigestState(0.5, 0.95, 0.99)(ms) AS qs, {"{made:DateTime64(9, 'UTC')}"} AS w
            FROM (
              SELECT {Place}, 'self' AS d, '' AS k, '' AS x, '' AS xp, '' AS y, status = 'error' AS bad, duration_ms AS ms
              FROM {spans} WHERE {In} AND (parent_id = '' OR kind IN ('server', 'consumer'))
              UNION ALL
              SELECT {Place}, 'in' AS d, 'queue' AS k, {queue} AS x, '' AS xp, {system} AS y, status = 'error' AS bad, duration_ms AS ms
              FROM {spans} WHERE {In} AND attrs['messaging.system'] != '' AND (kind = 'consumer' OR kind = 'client' AND (attrs['messaging.operation.type'] IN ('receive', 'process') OR attrs['messaging.operation'] IN ('receive', 'process')))
              UNION ALL
              SELECT c.m AS m, c.p AS p, c.e AS e, c.s AS s, 'out' AS d, multiIf(c.k = 'queue', 'queue', r.rs != '', 'service', c.k) AS k, if(c.k != 'queue' AND r.rs != '', r.rs, c.x) AS x, if(c.k != 'queue', r.rp, '') AS xp, if(c.k != 'queue' AND r.rs != '', '', c.y) AS y, c.bad AS bad, c.ms AS ms
              FROM (
                SELECT {Place}, trace_id AS t, span_id AS i, multiIf(attrs['messaging.system'] != '', 'queue', attrs['db.system.name'] != '' OR attrs['db.system'] != '', 'db', 'external') AS k,
                       multiIf(k = 'queue', {queue}, k = 'db', substring({dbName}, 1, 200), substring({other}, 1, 200)) AS x, {system} AS y, status = 'error' AS bad, duration_ms AS ms
                FROM {spans} WHERE {In} AND kind IN ('client', 'producer') AND NOT (attrs['messaging.system'] != '' AND (attrs['messaging.operation.type'] IN ('receive', 'process', 'settle') OR attrs['messaging.operation'] IN ('receive', 'process', 'settle')))
              ) AS c
              {(shards ? "GLOBAL " : "")}ANY LEFT JOIN (
                SELECT trace_id AS t, parent_id AS i, toString(service) AS rs, toString(project) AS rp FROM {spans}
                WHERE ts >= {"{from:DateTime64(9, 'UTC')}"} - INTERVAL 1 MINUTE AND ts < {"{to:DateTime64(9, 'UTC')}"} + INTERVAL 2 MINUTE AND kind IN ('server', 'consumer') AND parent_id != ''
              ) AS r ON c.t = r.t AND c.i = r.i
            )
            GROUP BY m, p, e, s, d, k, x, xp, y ORDER BY d = 'self' DESC, n DESC LIMIT 100 BY m, p, e, s
            """;
    }

    // ---- okuma

    /// <summary>Yalnız kişinin görebildiği servislerden çıkan ve onlara giren çağrılar.</summary>
    public static async Task<object> Read(ClickHouse ch, MetaStore meta, Scope scope, string? env, DateTime from, DateTime to, int limit, CancellationToken ct)
    {
        var graph = Graph(ch, scope, env, from, to, limit, ct);
        var state = await Progress(meta, ct);
        var (nodes, links, more) = await graph;
        var start = state is null ? to : from > state.Back ? from : state.Back;
        var until = state is null || state.Done > to ? to : state.Done;
        return new { from, to, until, since = start, seconds = Math.Max(60, (until - start).TotalSeconds), nodes, edges = links, more };
    }

    public static async Task<(List<MapNode> Nodes, List<MapEdge> Edges, int More)> Graph(ClickHouse ch, Scope scope, string? env, DateTime from, DateTime to, int limit, CancellationToken ct)
    {
        var a = new Dictionary<string, object> { ["from"] = from, ["to"] = to };
        const string In = "minute >= toStartOfMinute({from:DateTime64(9, 'UTC')}) AND minute < {to:DateTime64(9, 'UTC')}";
        var w = $"{In} AND (minute, made) IN (SELECT minute, max(made) FROM {ch.Db}.call_minutes WHERE {In} GROUP BY minute) AND {scope.Sql(a)}";
        if (!string.IsNullOrEmpty(env)) { a["e"] = env; w += " AND env = {e:String}"; }
        const string Sum = "sum(count) AS n, sum(errors) AS f, quantilesTDigestMerge(0.5, 0.95, 0.99)(q) AS d";
        var edges = ch.Query($"SELECT project, service, dir, kind, peer, peer_project, system, {Sum} FROM {ch.Db}.call_minutes WHERE {w} GROUP BY project, service, dir, kind, peer, peer_project, system ORDER BY n DESC LIMIT 5000", a, ct);
        // Birden çok servisin kullandığı deponun kendi yüzdeliği, çağıranlarınkinden hesaplanamaz
        var shared = ch.Query($"SELECT kind, peer, system, {Sum} FROM {ch.Db}.call_minutes WHERE {w} AND dir != 'self' AND kind != 'service' GROUP BY kind, peer, system ORDER BY n DESC LIMIT 2000", a, ct);
        return Build(await edges, await shared, scope, limit);
    }

    private static string Id(string kind, string project, string name, string system) => kind == "service" ? $"service|{project}|{name}" : $"{kind}|{system}|{name}";
    private static double[]? Q(JsonElement e) => e.TryGetProperty("d", out var v) && v.ValueKind == JsonValueKind.Array && v.EnumerateArray().All(x => x.ValueKind == JsonValueKind.Number) ? [.. v.EnumerateArray().Select(x => Math.Round(x.GetDouble(), 2))] : null;

    internal static (List<MapNode> Nodes, List<MapEdge> Edges, int More) Build(List<JsonElement> rows, List<JsonElement> shared, Scope scope, int limit)
    {
        var nodes = new Dictionary<string, MapNode>();
        var edges = new List<MapEdge>();
        foreach (var r in rows.Where(r => Str(r, "dir") == "self")) nodes[Id("service", Str(r, "project"), Str(r, "service"), "")] = new(Id("service", Str(r, "project"), Str(r, "service"), ""), "service", Str(r, "service"), Str(r, "project"), "", (long)Num(r, "n"), (long)Num(r, "f"), Q(r));
        foreach (var r in shared) { var id = Id(Str(r, "kind"), "", Str(r, "peer"), Str(r, "system")); nodes[id] = new(id, Str(r, "kind"), Str(r, "peer"), "", Str(r, "system"), (long)Num(r, "n"), (long)Num(r, "f"), Q(r)); }
        var hidden = new Dictionary<string, (long N, long F, double[]? Q)>();
        foreach (var r in rows.Where(r => Str(r, "dir") != "self"))
        {
            var (kind, peer, project) = (Str(r, "kind"), Str(r, "peer"), Str(r, "peer_project"));
            var mine = Id("service", Str(r, "project"), Str(r, "service"), "");
            // Adım göndermeye yeni başlamış ya da yalnızca çağrı yapan servis
            nodes.TryAdd(mine, new(mine, "service", Str(r, "service"), Str(r, "project"), "", 0, 0, null));
            var (n, f) = ((long)Num(r, "n"), (long)Num(r, "f"));
            if (kind == "service" && !scope.Allows(project, peer))
            {
                // Göremediği servisin adı da söylenmez; hepsi tek kutudur
                var h = hidden.GetValueOrDefault(mine);
                hidden[mine] = (h.N + n, h.F + f, h.N == 0 ? Q(r) : null);
                continue;
            }

            var id = Id(kind, project, peer, Str(r, "system"));
            if (kind == "service") nodes.TryAdd(id, new(id, "service", peer, project, "", 0, 0, null));
            else if (!nodes.ContainsKey(id)) continue;
            edges.Add(Str(r, "dir") == "in" ? new(id, mine, n, f, Q(r)) : new(mine, id, n, f, Q(r)));
        }

        if (hidden.Count > 0)
        {
            nodes["hidden"] = new("hidden", "hidden", "", "", "", hidden.Values.Sum(h => h.N), hidden.Values.Sum(h => h.F), null);
            edges.AddRange(hidden.Select(h => new MapEdge(h.Key, "hidden", h.Value.N, h.Value.F, h.Value.Q)));
        }

        var kept = nodes.Values.OrderByDescending(n => n.Kind == "service").ThenByDescending(n => n.Count).Take(limit).ToList();
        var ids = kept.Select(n => n.Id).ToHashSet();
        return (kept, [.. edges.Where(e => ids.Contains(e.From) && ids.Contains(e.To))], nodes.Count - kept.Count);
    }
}
