using System.Text.Json;
using System.Text.Json.Nodes;
using LogServer.Access;
using LogServer.Alerts;
using LogServer.Ingest;
using LogServer.Query;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Sources;

/// <summary>Bir hatanın geçmişi: yorumlar ve durum değişiklikleri. Bir de tek hata sayılan kalıplar.</summary>
public sealed class IssueLog(ClickHouse ch, MetaStore meta)
{
    private const int MaxGroup = 50;
    private readonly ClickHouse _ch = ch;
    private readonly MetaStore _meta = meta;

    /// <param name="Kind">comment, resolved, ignored, open, assigned, unassigned, regressed, merged ya da split</param>
    public async Task Add(string issue, string kind, string actor, string name, string text = "", string? id = null, bool deleted = false, CancellationToken ct = default)
    {
        var k = issue.Split('|', 3);
        // Servis adında "|" olabilir; kalıp numarasında olamaz
        var at = issue.LastIndexOf('|');
        var row = JsonSerializer.Serialize(new { project = k[0], service = issue[(k[0].Length + 1)..at], pattern = issue[(at + 1)..], id = id ?? Guid.NewGuid().ToString("N"), at = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture), kind, actor, actor_name = name, text, deleted = deleted ? 1 : 0 }, Json.Relaxed);
        await _ch.Execute($"INSERT INTO {_ch.Db}.issue_events (project, service, pattern, id, at, kind, actor, actor_name, text, deleted) FORMAT JSONEachRow\n{row}", ct);
    }

    public Task<List<JsonElement>> List(IEnumerable<string> patterns, Scope scope, CancellationToken ct)
    {
        var a = new Dictionary<string, object> { ["p"] = patterns.ToList() };
        return _ch.Query($"SELECT project, service, pattern, id, at, kind, actor, actor_name, text FROM {_ch.Db}.issue_events FINAL WHERE deleted = 0 AND pattern IN {{p:Array(String)}} AND {scope.Sql(a)} ORDER BY at DESC LIMIT 300", a, ct);
    }

    /// <summary>Birleştirilmiş kalıplar: üye → ana kalıp. Anahtarlar Issue.Key biçimindedir.</summary>
    public async Task<Dictionary<string, string>> Groups(CancellationToken ct) => (await _meta.List("merge", ct)).ToDictionary(x => x.Key, x => x.Value.GetString()!);
    public static List<string> Members(Dictionary<string, string> groups, string key)
    {
        var root = groups.GetValueOrDefault(key, key);
        return [root, .. groups.Where(g => g.Value == root && g.Key != root).Select(g => g.Key)];
    }

    /// <summary>Aynı hataya bağlı satırları tek satıra indirir: sayılar ve grafik toplanır, "merged" kaç kalıp olduğunu söyler.</summary>
    internal static List<JsonObject> Fold(List<JsonObject> rows, Dictionary<string, string> groups)
    {
        if (groups.Count == 0) return rows;
        static string Key(JsonObject o) => $"{o["project"]}|{o["service"]}|{o["pattern_id"]}";
        static double N(JsonObject o, string f) => double.TryParse(o[f]?.ToString(), System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0;
        var made = new List<JsonObject>();
        foreach (var g in rows.GroupBy(r => (Root: groups.GetValueOrDefault(Key(r), Key(r)), Env: r["env"]?.ToString())))
        {
            var l = g.ToList();
            var main = l.FirstOrDefault(r => Key(r) == g.Key.Root) ?? l[0];
            made.Add(main);
            if (l.Count == 1) continue;
            foreach (var f in new[] { "count", "before", "expected", "total" }) if (main.ContainsKey(f)) main[f] = l.Sum(r => N(r, f)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (var f in new[] { "is_new", "no_history" }) if (main.ContainsKey(f)) main[f] = l.All(r => N(r, f) > 0) ? 1 : 0;
            if (main.ContainsKey("last_seen")) main["last_seen"] = l.Max(r => r["last_seen"]?.ToString());
            if (main.ContainsKey("first_seen"))
            {
                var old = l.MinBy(r => r["first_seen"]?.ToString(), StringComparer.Ordinal)!;
                foreach (var f in new[] { "first_seen", "first_version", "first_commit" }) if (main.ContainsKey(f)) main[f] = old[f]?.DeepClone();
            }
            if (main["trend"] is JsonArray t && l.All(r => r["trend"] is JsonArray x && x.Count == t.Count)) main["trend"] = new JsonArray([.. Enumerable.Range(0, t.Count).Select(i => (JsonNode)l.Sum(r => double.Parse(r["trend"]![i]!.ToString(), System.Globalization.CultureInfo.InvariantCulture)))]);
            main["merged"] = l.Count;
        }

        return made;
    }

    /// <summary>İlk <paramref name="most"/> hatanın bütün satırları: aynı hataya bağlı satır sınırın dışında kalıp sayıdan düşmesin.</summary>
    internal static List<JsonElement> Page(List<JsonElement> rows, Dictionary<string, string> groups, int most)
    {
        if (groups.Count == 0) return [.. rows.Take(most)];
        var kept = new HashSet<(string, string)>();
        return [.. rows.Where(r => (groups.GetValueOrDefault(Issue.KeyOf(r), Issue.KeyOf(r)), Str(r, "env")) is var k && (kept.Contains(k) || kept.Count < most && kept.Add(k)))];
    }

    /// <summary>Birleşince yer değiştiren kalıplar: seçilenlerin gruplarındaki diğerleri de gelir.</summary>
    internal static List<string> Moved(Dictionary<string, string> groups, string root, IEnumerable<string> others) => [.. others.SelectMany(o => Members(groups, o)).Distinct().Except(Members(groups, root))];

    public async Task Merge(string root, List<string> others, Dictionary<string, string> groups, CancellationToken ct)
    {
        root = groups.GetValueOrDefault(root, root);
        var all = others.SelectMany(o => Members(groups, o)).Distinct().Where(k => k != root).ToList();
        if (Members(groups, root).Union(all).Count() > MaxGroup) throw new ArgumentException("merge_many");
        foreach (var k in all) await _meta.Put("merge", k, JsonSerializer.Serialize(root, Json.Relaxed), ct);
    }

    /// <summary>Kalıbı gruptan çıkarır. Ana kalıp çıkarılırsa kalanların ilki ana olur.</summary>
    public async Task Split(string key, Dictionary<string, string> groups, CancellationToken ct)
    {
        var rest = Members(groups, key).Where(k => k != key).ToList();
        if (rest.Count == 0) throw new ArgumentException("merge_none");
        if (groups.ContainsKey(key)) { await _meta.Put("merge", key, "\"\"", ct, deleted: true); return; }
        await _meta.Put("merge", rest[0], "\"\"", ct, deleted: true);
        foreach (var k in rest.Skip(1)) await _meta.Put("merge", k, JsonSerializer.Serialize(rest[0], Json.Relaxed), ct);
    }
}

/// <summary>Hata sayfasının ayrıntısı: geçmiş, dağılım, kaç kişi, şüpheli commit'ler.</summary>
public static class IssueDetail
{
    public sealed record CommentRequest(string? Project, string Service, string PatternId, string? Text, string[]? Mentions = null);
    public sealed record MergeRequest(Issues.Item Into, Issues.Item[] Items);

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/issues/{pattern}/detail", Detail).Need(Perm.Logs);
        app.MapPost("/api/issues/comments", async (HttpContext c, ClickHouse ch, MetaStore m, IssueLog history, Notices notices, Pipeline p, Activity log, CommentRequest r, CancellationToken ct) =>
        {
            var text = (r.Text ?? "").Trim();
            if (text.Length is 0 or > 4000 || text.Any(x => char.IsControl(x) && x is not ('\n' or '\t' or '\r'))) throw new ArgumentException("comment_invalid");
            var (key, pattern) = await Find(c, ch, new(r.Project, r.Service, r.PatternId), ct);
            var project = Str(pattern, "project");
            var people = (r.Mentions ?? []).Distinct().Take(21).Select(id => m.Users.FirstOrDefault(u => u.Id == id && u.Active) ?? throw new ArgumentException("person_unknown")).ToList();
            if (people.Count > 20) throw new ArgumentException("comment_mentions");
            // Göremeyeceği bir hatadan haber verilen kişi, hatanın metnini bildirimden öğrenirdi
            if (people.Any(u => !m.ActorOf(u).Scope(Perm.Logs).Allows(project, r.Service))) throw new ArgumentException("person_no_access");
            text = p.Masker.Output(text);
            await history.Add(key, "comment", c.Actor().Id, c.Actor().Name, text, ct: ct);
            foreach (var u in people.Where(u => u.Id != c.Actor().User?.Id))
                await notices.Add(new(Guid.NewGuid().ToString("N"), DateTime.UtcNow, "", "alert", "event", new("", "mentioned", r.Service, Patterns: [new(r.PatternId, Str(pattern, "template"), (long)Num(pattern, "total"), Str(pattern, "first_version"), Str(pattern, "exception_type"))], Sample: text.Length > 300 ? text[..300] : text, Project: project, Detail: c.Actor().Name, For: u.Id)));
            await log.Add(c, "issue.comment", $"{r.Service} {r.PatternId}");
            return Results.StatusCode(201);
        }).Need(Perm.Fixes);
        // Yorumu yalnızca yazan siler; ayar yetkisi olan da kaldırabilir
        app.MapDelete("/api/issues/comments/{id}", async (HttpContext c, ClickHouse ch, IssueLog history, Activity log, string id, string pattern, CancellationToken ct) =>
        {
            var x = (await history.List([pattern], c.Actor().Scope(Perm.Fixes), ct)).FirstOrDefault(e => Str(e, "id") == id && Str(e, "kind") == "comment");
            if (x.ValueKind != JsonValueKind.Object) throw new KeyNotFoundException();
            if (Str(x, "actor") != c.Actor().Id && !c.Actor().Can(Perm.Settings)) throw new ArgumentException("comment_not_yours");
            await history.Add($"{Str(x, "project")}|{Str(x, "service")}|{Str(x, "pattern")}", "comment", Str(x, "actor"), "", "", id, deleted: true, ct);
            await log.Add(c, "issue.comment-delete", $"{Str(x, "service")} {pattern}");
            return Results.NoContent();
        }).Need(Perm.Fixes);
        app.MapPost("/api/issues/merge", async (HttpContext c, ClickHouse ch, MetaStore m, Issues issues, IssueLog history, Activity log, MergeRequest r, CancellationToken ct) =>
        {
            if (r.Items is not { Length: > 0 and <= 50 } || r.Into is null) throw new ArgumentException("items_invalid");
            var (root, main) = await Find(c, ch, r.Into, ct);
            var others = new List<(string Key, JsonElement P)>();
            foreach (var i in r.Items) others.Add(await Find(c, ch, i, ct));
            others = [.. others.Where(o => o.Key != root).DistinctBy(o => o.Key)];
            if (others.Count == 0) throw new ArgumentException("items_invalid");
            if (others.Any(o => Str(o.P, "project") != Str(main, "project"))) throw new ArgumentException("merge_project");
            var groups = await history.Groups(ct);
            await history.Merge(root, [.. others.Select(o => o.Key)], groups, ct);
            // Grubun durumu tektir: ana kalıbınki, seçilmese de grubuyla birlikte gelen bütün kalıplara yazılır
            var all = await issues.All(ct);
            var state = all.GetValueOrDefault(root);
            foreach (var key in IssueLog.Moved(groups, root, others.Select(o => o.Key)))
            {
                if (state is null) { await m.Put("issue", key, "{}", ct, deleted: true); continue; }
                var service = key[(key.IndexOf('|') + 1)..key.LastIndexOf('|')];
                var template = others.FirstOrDefault(o => o.Key == key) is { Key: not null } o ? Str(o.P, "template") : all.GetValueOrDefault(key)?.Template ?? "";
                // "Sonraki sürüm" her servisin kendi sürümlerine göredir; başka servisinki yazılırsa hata hemen geri gelmiş sayılırdı
                var versions = state.Versions is null || service == state.Service ? state.Versions : await issues.Known(state.Project, service, ct);
                await m.Put("issue", key, JsonSerializer.Serialize(state with { Service = service, Pattern = key[(key.LastIndexOf('|') + 1)..], Versions = versions, Template = template.Length > 300 ? template[..300] : template }), ct);
            }

            foreach (var (_, p) in others)
            {
                await history.Add(root, "merged", c.Actor().Id, c.Actor().Name, Str(p, "template") is { Length: > 200 } x ? x[..200] : Str(p, "template"), ct: ct);
            }

            await log.Add(c, "issue.merge", $"{r.Into.Service} {r.Into.PatternId}", $"{others.Count}");
            return Results.NoContent();
        }).Need(Perm.Fixes);
        app.MapPost("/api/issues/split", async (HttpContext c, ClickHouse ch, IssueLog history, Activity log, Issues.Item r, CancellationToken ct) =>
        {
            var (key, p) = await Find(c, ch, r, ct);
            await history.Split(key, await history.Groups(ct), ct);
            await history.Add(key, "split", c.Actor().Id, c.Actor().Name, "", ct: ct);
            await log.Add(c, "issue.split", $"{r.Service} {r.PatternId}");
            return Results.NoContent();
        }).Need(Perm.Fixes);
    }

    /// <summary>Kalıbı, kişinin değiştirebildiği yerde arar.</summary>
    private static async Task<(string Key, JsonElement Pattern)> Find(HttpContext c, ClickHouse ch, Issues.Item i, CancellationToken ct)
    {
        var project = string.IsNullOrEmpty(i.Project) ? c.Items["project"] as string ?? "" : Project.Stored(i.Project);
        c.Require(Perm.Fixes, project, i.Service);
        if (!ulong.TryParse(i.PatternId, out var id)) throw new ArgumentException("pattern_id must be a number");
        var p = (await new LogQueries(ch, c.Actor().Scope(Perm.Fixes)).Within(Project.Shown(project)).Pattern(id, ct)).FirstOrDefault(x => Str(x, "service") == i.Service);
        return p.ValueKind == JsonValueKind.Object ? ($"{project}|{i.Service}|{id}", p) : throw new KeyNotFoundException();
    }

    private static async Task<IResult> Detail(HttpContext c, LogQueries q, ClickHouse ch, IssueLog history, Stacks stacks, Commits commits, ulong pattern, string? from, string? to, CancellationToken ct)
    {
        var own = await q.Pattern(pattern, ct);
        if (own.Count == 0) return Results.NotFound();
        var (f, t) = TimeArg.Range(from, to, "24h");
        var groups = await history.Groups(ct);
        var keys = own.Select(Issue.KeyOf).SelectMany(k => IssueLog.Members(groups, k)).Distinct().ToList();
        // Gruptaki diğer kalıplar; kişinin göremediği servistekiler hiç gelmez
        var rows = own.ToList();
        foreach (var id in keys.Select(k => k[(k.LastIndexOf('|') + 1)..]).Distinct().Where(i => i != $"{pattern}").Take(50)) rows.AddRange((await q.Pattern(ulong.Parse(id), ct)).Where(p => keys.Contains(Issue.KeyOf(p))));
        var ids = rows.Select(p => Str(p, "pattern_id")).Distinct().ToList();

        Dictionary<string, object> Args() => new() { ["p"] = ids, ["k"] = keys, ["from"] = f, ["to"] = t };
        // Aynı kalıp numarası gruba girmeyen bir serviste de olabilir; o zaman anahtarın tamamına bakılır
        var In = "pattern_id IN (SELECT toUInt64(arrayJoin({p:Array(String)})))" + (keys.Count > own.Select(Issue.KeyOf).Distinct().Count() ? " AND concat(project, '|', service, '|', toString(pattern_id)) IN {k:Array(String)}" : "");
        const string When = "ts >= {from:DateTime64(9, 'UTC')} AND ts < {to:DateTime64(9, 'UTC')}";
        var a = Args(); var mine = q.Scope.Sql(a);
        var events = history.List(ids, q.Scope, ct);
        var versions = ch.Query($"SELECT version, sum(count) AS n, min(minute) AS first, max(minute) AS last FROM {ch.Db}.pattern_minutes WHERE {In} AND {mine} GROUP BY version ORDER BY first DESC LIMIT 30", a, ct);
        var services = ch.Query($"SELECT project, service, env, sum(count) AS n FROM {ch.Db}.pattern_minutes WHERE minute >= toStartOfMinute({{from:DateTime64(9, 'UTC')}}) AND minute < {{to:DateTime64(9, 'UTC')}} AND {In} AND {mine} GROUP BY project, service, env ORDER BY n DESC LIMIT 30", a, ct);
        var hosts = ch.Query($"SELECT host, count() AS n FROM {ch.Db}.logs WHERE {When} AND {In} AND {mine} GROUP BY host ORDER BY n DESC LIMIT 10", a, ct);
        // Kimlik alanı değişik yazılır: UserId, user_id, user.id, enduser.id
        const string Bare = "lower(replaceRegexpAll(toString(k), '[._-]', ''))";
        var people = ch.Query($"SELECT uniqIf(u, u != '') AS users, uniqIf(s, s != '') AS sessions FROM (SELECT mapValues(mapFilter((k, v) -> v != '' AND {Bare} IN ('userid', 'enduserid', 'usrid'), attrs))[1] AS u, mapValues(mapFilter((k, v) -> v != '' AND {Bare} = 'sessionid', attrs))[1] AS s FROM {ch.Db}.logs WHERE {When} AND {In} AND {mine})", a, ct);

        var first = rows.MinBy(p => Time(p, "first_seen"));
        var since = Time(first, "first_seen");
        var names = rows.Select(p => (Str(p, "project"), Str(p, "service"))).ToHashSet();
        var deploys = (await q.Deploys(since.AddHours(-1), DateTime.UtcNow.AddMinutes(1), null, ct)).Where(d => names.Contains((d.Project, d.Service))).ToList();
        // Son örneğin stack'i: kod yeri ve şüpheli commit'ler ondan çıkar
        var sample = (await q.Samples(pattern, null, Time(own.MaxBy(p => Time(p, "last_seen")), "last_seen").AddHours(-6), DateTime.UtcNow.AddMinutes(1), 1, ct)).FirstOrDefault();
        var stack = sample.ValueKind == JsonValueKind.Object ? await stacks.Read(sample, ct) : null;
        var hit = stack is { Hit: >= 0 } ? stack.Frames[stack.Hit] : null;
        var origin = deploys.Where(d => d.Project == Str(first, "project") && d.Service == Str(first, "service") && d.Version.Length > 0 && d.Version == Str(first, "first_version")).MinBy(d => d.Time);
        var suspects = origin is null ? [] : await commits.Suspects(origin, stack?.Frames ?? [new("", Str(first, "source_file"), (int)Num(first, "source_line"), Own: true)], ct);

        var seen = await versions;
        var timeline = (await events).Where(e => keys.Contains($"{Str(e, "project")}|{Str(e, "service")}|{Str(e, "pattern")}")).Select(e => new { id = Str(e, "id"), at = Time(e, "at"), kind = Str(e, "kind"), by = Str(e, "actor_name"), text = Str(e, "text"), service = Str(e, "service"), pattern = Str(e, "pattern"), mine = Str(e, "actor") == c.Actor().Id }).ToList();
        timeline.Add(new { id = "first", at = since, kind = "first_seen", by = "", text = Str(first, "first_version"), service = Str(first, "service"), pattern = "", mine = false });
        timeline.AddRange(deploys.OrderByDescending(d => d.Time).Take(15).Select(d => new { id = $"d{d.Service}{d.Env}{d.Version}", at = d.Time, kind = "deploy", by = "", text = $"{d.Version}{(d.Env.Length > 0 ? " · " + d.Env : "")}", service = d.Service, pattern = "", mine = false }));
        timeline.AddRange(seen.Where(v => Str(v, "version").Length > 0 && Str(v, "version") != Str(first, "first_version") && deploys.All(d => d.Version != Str(v, "version"))).Take(15).Select(v => new { id = "v" + Str(v, "version"), at = Time(v, "first"), kind = "version", by = "", text = Str(v, "version"), service = "", pattern = "", mine = false }));
        var who = (await people).FirstOrDefault();
        return Results.Json(new
        {
            members = rows.GroupBy(Issue.KeyOf).Where(g => keys.Contains(g.Key)).Select(g => new { project = Str(g.First(), "project"), service = Str(g.First(), "service"), pattern_id = Str(g.First(), "pattern_id"), template = Str(g.First(), "template"), total = g.Sum(p => Num(p, "total")), last_seen = g.Max(p => Time(p, "last_seen")), main = !groups.ContainsKey(g.Key) }).OrderByDescending(x => x.main).ThenByDescending(x => x.total),
            timeline = timeline.OrderByDescending(e => e.at), versions = seen, services = await services, hosts = await hosts,
            users = (long)Num(who, "users"), sessions = (long)Num(who, "sessions"), suspects,
            code = hit is null ? null : new { hit.File, hit.Line, hit.Function, hit.Url, hit.Mapped },
        });
    }
}
