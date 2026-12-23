using System.Text.Json;
using System.Text.Json.Nodes;
using LogServer.Access;
using LogServer.Alerts;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Query;

/// <summary>Bir hata kalıbının takibi. Kaydı olmayan kalıp açıktır ve kimseye atanmamıştır. Ortamlar (prod, test) aynı kaydı paylaşır.</summary>
/// <param name="Status">open, resolved ya da ignored</param>
/// <param name="Until">Yok sayma bu zamanda biter; boşsa süresizdir.</param>
/// <param name="Versions">"Sonraki sürümde çözüldü" denirse o anda bilinen sürümler: hata yalnızca başka bir sürümde görülürse geri gelmiş sayılır.</param>
/// <param name="Regressed">Çözüldükten sonra yeniden görüldüğü zaman.</param>
public sealed record Issue(string Project, string Service, string Pattern, string Status, DateTime Changed, string By, DateTime? Until = null, string Assignee = "", string[]? Versions = null, DateTime? Regressed = null, string Template = "")
{
    public string Key => $"{Project}|{Service}|{Pattern}";
    public string State(DateTime now) => Status == "ignored" && Until <= now ? "open" : Status;
    public static string KeyOf(JsonElement p) => $"{Str(p, "project")}|{Str(p, "service")}|{Str(p, "pattern_id")}";
}

public sealed class Issues(ClickHouse ch, MetaStore meta, Notices notices, LogServer.Sources.IssueLog history)
{
    private readonly LogServer.Sources.IssueLog _history = history;
    private readonly ClickHouse _ch = ch;
    private readonly MetaStore _meta = meta;
    private readonly Notices _notices = notices;

    public async Task<Dictionary<string, Issue>> All(CancellationToken ct) => (await _meta.List("issue", ct)).ToDictionary(x => x.Key, x => x.Value.Deserialize<Issue>()!);

    /// <summary>Yok sayılan kalıpları ayırır; paket, uyarı ve AI araçları bunları göstermez.</summary>
    public async Task<(List<JsonElement> Kept, int Ignored)> WithoutIgnored(List<JsonElement> patterns, CancellationToken ct)
    {
        var all = await All(ct);
        var now = DateTime.UtcNow;
        var kept = patterns.Where(p => all.GetValueOrDefault(Issue.KeyOf(p))?.State(now) != "ignored").ToList();
        return (kept, patterns.Count - kept.Count);
    }

    public sealed record Item(string? Project, string Service, string PatternId);
    /// <param name="Status">Boşsa durum değişmez.</param>
    /// <param name="Next">resolved ile: ancak yeni bir sürümde görülürse geri gelmiş sayılır.</param>
    /// <param name="Assignee">null: değişmez; boş: atama kalkar.</param>
    public sealed record Change(Item[] Items, string? Status = null, DateTime? Until = null, bool Next = false, string? Assignee = null);

    public async Task<int> Apply(Actor who, string? inProject, Change r, CancellationToken ct)
    {
        if (r.Items is not { Length: > 0 and <= 200 }) throw new ArgumentException("items_invalid");
        if (r.Status is not (null or "open" or "resolved" or "ignored")) throw new ArgumentException("status_invalid");
        if (r.Status is null && r.Assignee is null) throw new ArgumentException("status_invalid");
        if (r.Until is { } u && u.ToUniversalTime() <= DateTime.UtcNow) throw new ArgumentException("until_invalid");
        var person = string.IsNullOrEmpty(r.Assignee) ? null : _meta.Users.FirstOrDefault(x => x.Id == r.Assignee && x.Active) ?? throw new ArgumentException("person_unknown");
        var q = new LogQueries(_ch, who.Scope(Perm.Fixes));
        var all = await All(ct);
        var now = DateTime.UtcNow;
        var changed = new List<(Issue Issue, JsonElement Pattern)>();
        // Birleştirilmiş kalıpların durumu birliktedir; "also" istekte yazmayan üyelerdir, görülemeyen ya da silinmiş olanı atlanır
        var groups = await _history.Groups(ct);
        string InProject(Item i) => string.IsNullOrEmpty(i.Project) ? inProject ?? "" : Project.Stored(i.Project);
        var asked = r.Items.Select(i => $"{InProject(i)}|{i.Service}|{i.PatternId}").ToHashSet();
        var also = asked.SelectMany(k => LogServer.Sources.IssueLog.Members(groups, k)).Where(k => !asked.Contains(k)).Distinct().Select(k => new Item(Project.Shown(k[..k.IndexOf('|')]), k[(k.IndexOf('|') + 1)..k.LastIndexOf('|')], k[(k.LastIndexOf('|') + 1)..])).ToHashSet();
        foreach (var i in r.Items.Concat(also))
        {
            var project = InProject(i);
            if (also.Contains(i) && !q.Scope.Allows(project, i.Service)) continue;
            if (!q.Scope.Allows(project, i.Service)) throw new ArgumentException("out_of_scope");
            if (person is not null && !_meta.ActorOf(person).Scope(Perm.Logs).Allows(project, i.Service)) throw new ArgumentException("person_no_access");
            if (!ulong.TryParse(i.PatternId, out var id)) throw new ArgumentException("pattern_id must be a number");
            var p = (await q.Within(Project.Shown(project)).Pattern(id, ct)).FirstOrDefault(x => Str(x, "service") == i.Service);
            if (p.ValueKind != JsonValueKind.Object && also.Contains(i)) continue;
            if (p.ValueKind != JsonValueKind.Object) throw new KeyNotFoundException();
            var old = all.GetValueOrDefault($"{project}|{i.Service}|{i.PatternId}") ?? new Issue(project, i.Service, i.PatternId, "open", now, who.Name);
            var x = old with { Changed = now, By = who.Name, Template = Str(p, "template") is { Length: > 300 } t ? t[..300] : Str(p, "template") };
            if (r.Status is not null) x = x with { Status = r.Status, Until = r.Status == "ignored" ? r.Until?.ToUniversalTime() : null, Regressed = null, Versions = r.Status == "resolved" && r.Next ? await Known(project, i.Service, ct) : null };
            if (r.Assignee is not null) x = x with { Assignee = person?.Id ?? "" };
            changed.Add((x, p));
        }

        foreach (var (x, _) in changed)
        {
            // Açık ve atanmamış olan zaten varsayılan durumdur, kaydı tutulmaz
            if (x is { Status: "open", Assignee: "" }) await _meta.Put("issue", x.Key, "{}", ct, deleted: true);
            else await _meta.Put("issue", x.Key, JsonSerializer.Serialize(x), ct);
            // Grubun geçmişi tek satır olsun: yalnızca istekte yazan kalıba işlenir
            if (!asked.Contains(x.Key)) continue;
            if (r.Status is not null) await _history.Add(x.Key, r.Status, who.Id, who.Name, r.Status == "resolved" && r.Next ? "next" : x.Until is { } end ? end.ToString("O") : "", ct: ct);
            if (r.Assignee is not null) await _history.Add(x.Key, person is null ? "unassigned" : "assigned", who.Id, who.Name, person is null ? "" : person.Name.Length > 0 ? person.Name : person.UserName, ct: ct);
        }

        if (person is not null && person.Id != who.User?.Id)
            foreach (var g in changed.GroupBy(c => (c.Issue.Project, c.Issue.Service)))
                await _notices.Add(new(Guid.NewGuid().ToString("N"), DateTime.UtcNow, "", "alert", "event", new("", "assigned", g.Key.Service, Patterns: [.. g.Select(c => View(c.Pattern))], Project: g.Key.Project, Detail: who.Name, For: person.Id)));
        return changed.Count;
    }

    private static NoticePattern View(JsonElement p) => new(Str(p, "pattern_id"), Str(p, "template"), (long)Num(p, "total"), Str(p, "first_version"), Str(p, "exception_type"));

    internal async Task<string[]> Known(string project, string service, CancellationToken ct) =>
        [.. (await _ch.Query($"SELECT DISTINCT version AS v FROM {_ch.Db}.versions WHERE project = {{p:String}} AND service = {{s:String}}", new Dictionary<string, object> { ["p"] = project, ["s"] = service }, ct)).Select(x => Str(x, "v"))];

    /// <summary>Çözüldü denen hata yeniden görüldüyse kaydı açar ve döndürür.</summary>
    public async Task<List<(Issue Issue, NoticePattern Pattern)>> Reopen(CancellationToken ct)
    {
        var done = (await All(ct)).Values.Where(i => i.Status == "resolved").ToList();
        var back = new List<(Issue, NoticePattern)>();
        foreach (var part in done.Chunk(500))
        {
            var a = new Dictionary<string, object> { ["p"] = part.Select(i => i.Pattern).Distinct().ToList(), ["since"] = part.Min(i => i.Changed) };
            var seen = (await _ch.Query($"SELECT project, service, pattern_id, anyLast(template) AS template, anyLast(exception_type) AS exception_type, max(x.last_seen) AS last_seen, sum(x.total) AS total FROM {_ch.Db}.patterns AS x WHERE pattern_id IN (SELECT toUInt64(arrayJoin({{p:Array(String)}}))) GROUP BY project, service, pattern_id HAVING last_seen > {{since:DateTime64(3, 'UTC')}}", a, ct)).ToDictionary(Issue.KeyOf);
            if (seen.Count == 0) continue;
            var versions = (await _ch.Query($"SELECT project, service, pattern_id, version, max(minute) AS last FROM {_ch.Db}.pattern_minutes WHERE minute >= toStartOfMinute({{since:DateTime64(3, 'UTC')}}) AND pattern_id IN (SELECT toUInt64(arrayJoin({{p:Array(String)}}))) GROUP BY project, service, pattern_id, version", a, ct)).ToLookup(Issue.KeyOf);
            foreach (var i in part)
            {
                if (!seen.TryGetValue(i.Key, out var p) || Time(p, "last_seen") <= i.Changed) continue;
                var fresh = versions[i.Key].Where(v => Time(v, "last").AddMinutes(1) > i.Changed).Select(v => Str(v, "version")).ToList();
                if (i.Versions is { } known && fresh.All(v => v.Length == 0 || known.Contains(v))) continue;
                var open = i with { Status = "open", Regressed = DateTime.UtcNow, Versions = null };
                await _meta.Put("issue", i.Key, JsonSerializer.Serialize(open), ct);
                back.Add((open, new(i.Pattern, Str(p, "template"), (long)Num(p, "total"), fresh.LastOrDefault(v => v.Length > 0) ?? "", Str(p, "exception_type"))));
            }
        }

        if (back.Count == 0) return back;
        var groups = await _history.Groups(ct);
        foreach (var (i, p) in back)
        {
            await _history.Add(i.Key, "regressed", "", "", p.Version, ct: ct);
            // Biri geri geldiyse aynı hata sayılan diğerleri de açılır
            foreach (var k in LogServer.Sources.IssueLog.Members(groups, i.Key))
                if (done.FirstOrDefault(d => d.Key == k) is { } other && back.All(b => b.Item1.Key != k)) await _meta.Put("issue", k, JsonSerializer.Serialize(other with { Status = "open", Regressed = i.Regressed, Versions = null }), ct);
        }

        return back;
    }

    /// <summary>Kalıp satırlarına takip bilgisini ekler.</summary>
    public JsonObject Attach(JsonObject row, Issue? i, DateTime now)
    {
        if (i is null || i.State(now) == "open" && i.Assignee.Length == 0 && i.Regressed is null) return row;
        row["issue"] = JsonSerializer.SerializeToNode(new { status = i.State(now), i.Until, i.Assignee, assigneeName = _meta.Users.FirstOrDefault(u => u.Id == i.Assignee) is { } u ? u.Name.Length > 0 ? u.Name : u.UserName : "", i.By, i.Changed, i.Regressed, next = i.Versions is not null }, Json.Relaxed);
        return row;
    }

    public static void Map(WebApplication app)
    {
        app.MapPut("/api/issues", async (HttpContext c, Issues x, Activity log, Change r, CancellationToken ct) =>
        {
            var n = await x.Apply(c.Actor(), c.Items["project"] as string, r, ct);
            await log.Add(c, "issue.update", r.Items.Length == 1 ? $"{r.Items[0].Service} {r.Items[0].PatternId}" : $"{n}", string.Join(", ", new[] { r.Status ?? "", r.Assignee is null ? "" : r.Assignee.Length == 0 ? "unassigned" : "assigned" }.Where(v => v.Length > 0)));
            return Results.NoContent();
        }).Need(Perm.Fixes);
        // Atama listesi: kullanıcı yönetimi yetkisi istemez, yalnızca ad döner
        app.MapGet("/api/people", (HttpContext c, MetaStore m) => Results.Json(m.Users.Where(u => u.Active && m.ActorOf(u).Can(Perm.Logs)).Select(u => new { u.Id, name = u.Name.Length > 0 ? u.Name : u.UserName, me = u.Id == c.Actor().User?.Id }).OrderBy(u => u.name))).Need(Perm.Fixes);
    }
}
