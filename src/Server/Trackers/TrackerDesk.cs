using System.Collections.Concurrent;
using Stopwatch = System.Diagnostics.Stopwatch;
using System.Globalization;
using System.Text;
using System.Text.Json;
using LogServer.Access;
using LogServer.Alerts;
using LogServer.Query;
using LogServer.Sources;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Trackers;

/// <summary>Hatadan iş takip kaydı açar, bağlantısını saklar ve kapanan kaydın hatasını çözüldü sayar.</summary>
public sealed class TrackerDesk(MetaStore meta, ClickHouse ch, Protector protector, Activity activity, IssueLog history, Settings settings, ILogger<TrackerDesk> log)
{
    public const int PerRound = 50;
    private readonly MetaStore _meta = meta;
    private readonly ClickHouse _ch = ch;
    private readonly Protector _protector = protector;
    private readonly Activity _activity = activity;
    private readonly IssueLog _history = history;
    private readonly ILogger<TrackerDesk> _log = log;
    private readonly ConcurrentDictionary<string, bool> _busy = new();
    // Kirayı alan sunucunun nerede kaldığı; kaybolursa baştan başlanır
    private readonly Dictionary<string, string> _at = [];
    private readonly Dictionary<string, DateTime> _rest = [];
    /// <summary>Kapanan kayıtlara bakma aralığı: varsayılan ayarla 5 dakika.</summary>
    public TimeSpan Every { get; } = TimeSpan.FromSeconds(Math.Clamp(settings.AlertSeconds * 10, 10, 300));

    public async Task<List<Tracker>> All(CancellationToken ct) => [.. (await _meta.List("tracker", ct)).Select(x => x.Value.Deserialize<Tracker>()!).OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)];
    private async Task<List<IssueLink>> Links(CancellationToken ct) => [.. (await _meta.List("link", ct)).Select(x => x.Value.Deserialize<IssueLink>()!)];

    // ---- kapananlar
    public async Task Poll(Func<Task<bool>> keep, CancellationToken ct)
    {
        var all = (await All(ct)).Where(t => t.Enabled && t.Sync).ToList();
        if (all.Count == 0) return;
        var links = (await Links(ct)).Where(l => l.State == "open").ToLookup(l => l.Tracker);
        var time = Stopwatch.StartNew();
        foreach (var t in all)
        {
            if (_rest.TryGetValue(t.Id, out var until) && until > DateTime.UtcNow) continue;
            var list = links[t.Id].OrderBy(l => l.Key, StringComparer.Ordinal).ToList();
            var after = _at.GetValueOrDefault(t.Id, "");
            var next = list.Where(l => string.CompareOrdinal(l.Key, after) > 0).Concat(list.Where(l => string.CompareOrdinal(l.Key, after) <= 0)).Take(PerRound).ToList();
            if (next.Count == 0) continue;
            var error = "";
            var secret = _protector.Reveal(t.Secret);
            foreach (var l in next)
            {
                if (time.Elapsed > TimeSpan.FromMinutes(3) || !await keep()) return;
                try
                {
                    if (await TrackerClient.Closed(t, secret, l.Ref, ct)) await Close(l, ct);
                    _at[t.Id] = l.Key;
                }
                catch (TrackerException e) when (e.Status is 404 or 410) { _at[t.Id] = l.Key; await _meta.Put("link", l.Key, JsonSerializer.Serialize(l with { State = "gone" }), ct); }
                catch (TrackerException e)
                {
                    // Anahtar geçersizse ya da sınır aşıldıysa ısrar edilmez
                    error = e.Message;
                    // Hep hata veren tek kayıt arkasındakileri sonsuza dek bekletmesin
                    if (e.Status is not (0 or 401 or 429)) _at[t.Id] = l.Key;
                    _rest[t.Id] = DateTime.UtcNow.AddMinutes(e.Status is 401 or 429 ? 30 : 5);
                    _log.LogWarning("Tracker {Tracker} could not be read: {Error}", t.Name, e.Message);
                    break;
                }
            }

            await _meta.Put("trstat", t.Id, JsonSerializer.Serialize(new { time = DateTime.UtcNow, error }, Json.Relaxed), ct);
        }
    }

    private async Task Close(IssueLink l, CancellationToken ct)
    {
        // Bağ en son kapanır: arada veritabanı düşerse sonraki tur çözülmeyi yeniden dener
        Task Shut() => _meta.Put("link", l.Key, JsonSerializer.Serialize(l with { State = "closed" }), ct);
        var key = $"{l.Project}|{l.Service}|{l.Pattern}";
        var old = await _meta.Get("issue", key, ct) is { } v ? v.Deserialize<Issue>()! : new Issue(l.Project, l.Service, l.Pattern, "open", DateTime.UtcNow, "", Template: l.Title);
        if (old.Status == "resolved") { await Shut(); return; }
        // Aynı hata sayılan kalıplar birlikte kapanır
        foreach (var k in IssueLog.Members(await _history.Groups(ct), key))
        {
            var parts = (k.IndexOf('|'), k.LastIndexOf('|'));
            var i = k == key ? old : await _meta.Get("issue", k, ct) is { } o ? o.Deserialize<Issue>()! : new Issue(k[..parts.Item1], k[(parts.Item1 + 1)..parts.Item2], k[(parts.Item2 + 1)..], "open", DateTime.UtcNow, "");
            await _meta.Put("issue", k, JsonSerializer.Serialize(i with { Status = "resolved", Until = null, Changed = DateTime.UtcNow, By = $"{l.Name} {l.Label}", Regressed = null, Versions = null }), ct);
        }

        await Shut();
        await _history.Add(key, "resolved", "", $"{l.Name} {l.Label}", ct: ct);
        await _activity.Add("", l.Name, "", "issue.update", $"{l.Service} {l.Pattern}", $"resolved, {l.Label} closed", true);
    }

    // ---- kayıt açma
    public sealed record IssueRequest(string? Project, string? Service, string? PatternId, string? Title, string? Body);

    private static string L(General g, string en, string tr, string zh, string fr) => g.Language switch { "tr" => tr, "zh" => zh, "fr" => fr, _ => en };

    /// <summary>Hazır başlık ve metin. Veritabanındaki satırlar girişte maskelenmiştir; burada yalnızca onlar kullanılır.</summary>
    public async Task<object> Draft(LogQueries q, string project, string service, ulong id, CancellationToken ct)
    {
        var rows = (await q.Pattern(id, ct)).Where(x => Str(x, "service") == service).ToList();
        if (rows.Count == 0) throw new KeyNotFoundException();
        var p = rows[0];
        var last = rows.Max(r => Time(r, "last_seen"));
        var sample = (await q.Samples(id, service, last.AddHours(-1), last.AddMinutes(1), 1, ct, project)).FirstOrDefault();
        return Compose(_meta.General, project, service, rows, sample.ValueKind == JsonValueKind.Object ? sample : null, id);
    }

    internal static object Compose(General g, string project, string service, List<JsonElement> rows, JsonElement? sample, ulong id)
    {
        var p = rows[0];
        var first = rows.MinBy(r => Time(r, "first_seen"));
        string type = Str(p, "exception_type"), template = Str(p, "template").ReplaceLineEndings(" ");
        var title = $"[{service}] {(type.Length > 0 && !template.Contains(type, StringComparison.Ordinal) ? type + ": " : "")}{template}";
        static string At(DateTime t) => t.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
        static string Ver(string v) => v.Length > 0 ? $" ({v})" : "";
        var b = new StringBuilder();
        void Row(string name, string value, bool ours = false) { if (value.Length > 0) b.Append("**").Append(name).Append(":** ").Append(ours ? value : Literal(value)).Append("  \n"); }
        // Log metni işaret olarak okunmaz: "@herkes", resim, "/close" gibi komutlar karşı tarafta çalışmasın
        b.Append("```\n").Append(Cut(template, 1000).Replace("```", "'''")).Append("\n```\n\n");
        Row(L(g, "Service", "Servis", "服务", "Service"), service + (string.Join(", ", rows.Select(r => Str(r, "env")).Where(e => e.Length > 0).Distinct()) is { Length: > 0 } env ? $" ({env})" : ""));
        if (project.Length > 0) Row(L(g, "Project", "Proje", "项目", "Projet"), project);
        Row(L(g, "Seen", "Görülme", "出现次数", "Occurrences"), rows.Sum(r => Num(r, "total")).ToString("0", CultureInfo.InvariantCulture));
        Row(L(g, "First seen", "İlk görülme", "首次出现", "Première apparition"), At(Time(first, "first_seen")) + Ver(Str(first, "first_version")));
        Row(L(g, "Last seen", "Son görülme", "最近出现", "Dernière apparition"), At(rows.Max(r => Time(r, "last_seen"))) + (sample is { } s ? Ver(Str(s, "version")) : ""));
        if (Str(p, "source_file") is { Length: > 0 } file) Row(L(g, "Source", "Kaynak", "源代码", "Source"), $"{file}{(Num(p, "source_line") > 0 ? ":" + Str(p, "source_line") : "")} {Str(p, "source_function")}".Trim());
        if (g.PublicUrl.Length > 0) Row(Settings.Brand, $"{g.PublicUrl}/patterns/{id}?project={Uri.EscapeDataString(Project.Shown(project))}", ours: true);
        var stack = sample is { } x ? Str(x, "exception") is { Length: > 0 } e ? e : Str(x, "message") : "";
        if (stack.Length > 0) b.Append("\n```\n").Append(Cut(stack.ReplaceLineEndings("\n"), 6000).Replace("```", "'''")).Append("\n```\n");
        return new { title = Cut(title, 200), body = b.ToString().TrimEnd() };
    }

    private static string Cut(string v, int max) => v.Length > max ? v[..(max - 1)] + "…" : v;
    private static string Literal(string v) => v.IndexOfAny(['@', '#', '!', '[', '<', '*', '`', '~', '\n', '\r']) < 0 && !v.Contains("://") ? v : "`" + v.ReplaceLineEndings(" ").Replace('`', '\'') + "`";

    private async Task<IssueLink> Create(HttpContext c, string id, IssueRequest r, CancellationToken ct)
    {
        string project = Project.Stored(r.Project ?? ""), service = r.Service ?? "";
        c.Require(Perm.Fixes, project, service);
        var t = (await All(ct)).FirstOrDefault(x => x.Id == id && x.Enabled && (x.For is null || x.For == project)) ?? throw new KeyNotFoundException();
        var title = AccessEndpoints.Required(AccessEndpoints.Text(r.Title, 250), "notify_title");
        var body = r.Body?.Trim() ?? "";
        if (body.Length > 30_000) throw new ArgumentException("text_invalid");
        if (!ulong.TryParse(r.PatternId, out var pattern)) throw new ArgumentException("pattern_id must be a number");
        if (!(await new LogQueries(_ch, c.Actor().Scope(Perm.Fixes)).Within(Project.Shown(project)).Pattern(pattern, ct)).Any(x => Str(x, "service") == service)) throw new KeyNotFoundException();
        var link = new IssueLink(t.Id, t.Kind, t.Name, "", "", title, project, service, pattern.ToString(CultureInfo.InvariantCulture), c.Actor().Name, DateTime.UtcNow);
        // Çift tıklama iki kayıt açmasın
        if (!_busy.TryAdd(link.Key, true)) throw new ArgumentException("notify_linked");
        try
        {
            if (await _meta.Get("link", link.Key, ct) is { } had && had.Deserialize<IssueLink>()!.State == "open") throw new ArgumentException("notify_linked");
            // Tarayıcı vazgeçse de yarıda kesilmez: karşıda açılan kaydın bağlantısı kaybolmasın
            var (number, url) = await TrackerClient.Create(t, _protector.Reveal(t.Secret), title, body, CancellationToken.None);
            link = link with { Ref = number, Url = url };
            await _meta.Put("link", link.Key, JsonSerializer.Serialize(link), CancellationToken.None);
            return link;
        }
        finally { _busy.TryRemove(link.Key, out _); }
    }

    // ---- ayarlar
    public sealed record TrackerRequest(string? Kind, string? Name, bool Enabled, string? Url, string? Project, string? Secret, string? UserName, string? Type, string[]? Labels, bool Sync, string? For);

    private Tracker Build(Tracker? old, TrackerRequest r)
    {
        var kind = old?.Kind ?? r.Kind;
        if (kind is not ("github" or "gitlab" or "jira" or "azure")) throw new ArgumentException("notify_tracker_kind");
        var name = AccessEndpoints.Required(AccessEndpoints.Text(r.Name, 60), "name_required");
        var url = string.IsNullOrWhiteSpace(r.Url) && kind is ("github" or "gitlab") ? "" : Outbound.Url(r.Url, "tracker");
        if (url.Contains('?') || url.Contains('#')) throw new ArgumentException("tracker_url_invalid");
        if (kind == "azure" && url == "https://dev.azure.com") throw new ArgumentException("notify_azure_url");
        var user = kind == "jira" ? AccessEndpoints.Text(r.UserName, 200) : "";
        if (user.Contains(':')) throw new ArgumentException("text_invalid");
        var given = r.Secret?.Trim() ?? "";
        if (given.Length > 1000 || given.Any(ch => ch is < '!' or > '~')) throw new ArgumentException("text_invalid");
        if (given.Length == 0 && (old?.Secret ?? "").Length == 0) throw new ArgumentException("notify_token");
        // Adres değişirse kayıtlı anahtar yeni sunucuya gönderilmez
        if (given.Length == 0 && old!.Url != url) throw new ArgumentException("secret_again");
        var type = kind is "jira" or "azure" ? AccessEndpoints.Text(r.Type, 60) is { Length: > 0 } x ? x : "Bug" : "";
        var labels = (r.Labels ?? []).Select(v => AccessEndpoints.Text(v, 60).Replace(",", "").Replace(";", "")).Where(v => v.Length > 0).Distinct().Take(10).ToArray();
        var only = string.IsNullOrEmpty(r.For) ? null : Project.Stored(r.For);
        if (only is not null && _meta.Projects.All(p => p.Id != only)) throw new ArgumentException("project_unknown");
        return new(old?.Id ?? Guid.NewGuid().ToString("N")[..12], kind, name, r.Enabled, url, TrackerClient.CheckedProject(kind, AccessEndpoints.Text(r.Project, 200)), given.Length > 0 ? _protector.Protect(given) : old!.Secret, user, type, labels, r.Sync, only);
    }

    public static void Map(WebApplication app)
    {
        // Kayıt açabilen kişi yalnızca adları görür
        app.MapGet("/api/trackers/options", async (HttpContext c, TrackerDesk x, CancellationToken ct) => { var s = c.Actor().Scope(Perm.Fixes); return Results.Json((await x.All(ct)).Where(t => t.Enabled && (t.For is null || s.Limits is null || s.Limits.Any(l => l.Project == "*" || l.Project == t.For))).Select(t => new { t.Id, t.Name, t.Kind, t.Project, @for = t.For is null ? null : Project.Shown(t.For) })); }).Need(Perm.Fixes);
        app.MapGet("/api/trackers/draft", async (HttpContext c, TrackerDesk x, ClickHouse db, string? project, string? service, ulong pattern, CancellationToken ct) =>
        {
            var p = Project.Stored(project ?? "");
            c.Require(Perm.Logs, p, service ?? "");
            return Results.Json(await x.Draft(new LogQueries(db, c.Actor().Scope(Perm.Logs).Within(p)), p, service ?? "", pattern, ct));
        }).Need(Perm.Fixes);
        app.MapGet("/api/trackers/links", async (HttpContext c, TrackerDesk x, ulong pattern, CancellationToken ct) => Results.Json((await x.Links(ct)).Where(l => l.Pattern == pattern.ToString(CultureInfo.InvariantCulture) && c.Reads().Allows(l.Project, l.Service)).OrderByDescending(l => l.Created).Select(l => new { l.Tracker, l.Kind, l.Name, l.Label, l.Url, l.Title, project = Project.Shown(l.Project), l.Service, l.By, l.Created, l.State }))).Need(Perm.Logs);
        app.MapPost("/api/trackers/{id}/issues", async (HttpContext c, TrackerDesk x, Activity log, string id, IssueRequest r, CancellationToken ct) =>
        {
            var l = await x.Create(c, id, r, ct);
            await log.Add(c, "issue.create", $"{l.Service} {l.Pattern}", $"{l.Name} {l.Label}");
            return Results.Json(new { l.Label, l.Url }, statusCode: 201);
        }).Need(Perm.Fixes);
        // Yalnızca buradaki bağ kalkar, karşıdaki kayda dokunulmaz
        app.MapDelete("/api/trackers/{id}/issues", async (HttpContext c, TrackerDesk x, MetaStore m, Activity log, string id, string? project, string? service, ulong pattern, CancellationToken ct) =>
        {
            var p = Project.Stored(project ?? "");
            c.Require(Perm.Fixes, p, service ?? "");
            var key = $"{p}|{service}|{pattern}|{id}";
            if (await m.Get("link", key, ct) is not { } v) throw new KeyNotFoundException();
            await m.Put("link", key, "{}", ct, deleted: true);
            await log.Add(c, "issue.unlink", $"{service} {pattern}", v.Deserialize<IssueLink>()!.Label);
            return Results.NoContent();
        }).Need(Perm.Fixes);

        app.MapGet("/api/trackers", async (TrackerDesk x, MetaStore m, CancellationToken ct) =>
        {
            var last = (await m.List("trstat", ct)).ToDictionary(v => v.Key, v => v.Value);
            var links = (await x.Links(ct)).ToLookup(l => l.Tracker);
            return Results.Json((await x.All(ct)).Select(t => new { t.Id, t.Kind, t.Name, t.Enabled, t.Url, t.Project, hasSecret = t.Secret.Length > 0, t.UserName, t.Type, t.Labels, t.Sync, @for = t.For is null ? null : Project.Shown(t.For), issues = links[t.Id].Count(), open = links[t.Id].Count(l => l.State == "open"), last = last.TryGetValue(t.Id, out var s) ? s : (object?)null }));
        }).Need(Perm.Settings);
        var g = app.MapGroup("/api/trackers").Need(Perm.Settings);
        g.MapPost("", async (HttpContext c, TrackerDesk x, MetaStore m, Activity log, TrackerRequest r, CancellationToken ct) => { var t = x.Build(null, r); if ((await x.All(ct)).Count >= 100) throw new ArgumentException("notify_too_many"); await m.Put("tracker", t.Id, JsonSerializer.Serialize(t), ct); await log.Add(c, "tracker.create", t.Name, t.Kind); return Results.Json(new { t.Id }, statusCode: 201); });
        g.MapPut("/{id}", async (HttpContext c, TrackerDesk x, MetaStore m, Activity log, string id, TrackerRequest r, CancellationToken ct) => { var t = x.Build((await x.All(ct)).FirstOrDefault(v => v.Id == id) ?? throw new KeyNotFoundException(), r); await m.Put("tracker", id, JsonSerializer.Serialize(t), ct); await m.Put("trstat", id, "{}", ct, deleted: true); await log.Add(c, "tracker.update", t.Name, t.Enabled ? "" : "disabled"); return Results.NoContent(); });
        g.MapDelete("/{id}", async (HttpContext c, TrackerDesk x, MetaStore m, Activity log, string id, CancellationToken ct) => { var t = (await x.All(ct)).FirstOrDefault(v => v.Id == id) ?? throw new KeyNotFoundException(); await m.Put("tracker", id, "{}", ct, deleted: true); await log.Add(c, "tracker.delete", t.Name); return Results.NoContent(); });
        g.MapPost("/test", async (HttpContext c, TrackerDesk x, Activity log, string? id, TrackerRequest r, CancellationToken ct) =>
        {
            var t = x.Build((await x.All(ct)).FirstOrDefault(v => v.Id == id), r);
            await log.Add(c, "tracker.test", t.Name, t.Kind);
            try { return Results.Json(new { error = "", name = await TrackerClient.Test(t, x._protector.Reveal(t.Secret), ct) }); }
            catch (TrackerException e) { return Results.Json(new { error = e.Message, name = "" }); }
        });
    }
}
