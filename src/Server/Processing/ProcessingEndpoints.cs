using System.Text.Json;
using LogServer.Access;
using LogServer.Ingest;
using LogServer.Query;
using LogServer.Storage;

namespace LogServer.Processing;

/// <summary>İşleme kuralları: liste, sıra, açma kapama, kaydetme ve gerçek satırlarla önizleme.</summary>
public static class ProcessingEndpoints
{
    public sealed record RuleRequest(string? Name, bool Enabled, string? Kind, string? Project, string? Service, string? Env, string[]? Levels, string? Query, string? Method, string? Field, string? To, string? Pattern, double Keep, string[]? Fields);
    public sealed record OrderRequest(string[]? Ids);
    public sealed record EnabledRequest(bool Enabled);
    public sealed record Change(string Field, string? Before, string? After);

    private const int Sample = 200, Shown = 20;
    // Sıra ve sayı kontrolü ile kayıt arasına başka bir kayıt girmesin
    private static readonly SemaphoreSlim One = new(1, 1);

    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/processing").Need(Perm.Settings);
        g.MapGet("", async (MetaStore m, ClickHouse ch, CancellationToken ct) =>
        {
            var n = (await ch.Query($"SELECT rule, sum(matched) AS matched, sum(dropped) AS dropped, sum(failed) AS failed, max(day) AS last FROM {ch.Db}.processing WHERE day > today() - 7 GROUP BY rule", null, ct)).ToDictionary(r => LogQueries.Str(r, "rule"));
            double N(string id, string k) => n.TryGetValue(id, out var r) ? LogQueries.Num(r, k) : 0;
            return Results.Json(new
            {
                rules = Sorted(m).Select(r => new { r.Id, r.Name, r.Enabled, r.Kind, project = r.Project is null ? null : Project.Shown(r.Project), r.Service, r.Env, levels = r.Levels ?? [], r.Query, r.Method, r.Field, r.To, r.Pattern, r.Keep, fields = r.Fields ?? [], matched = N(r.Id, "matched"), dropped = N(r.Id, "dropped"), failed = N(r.Id, "failed") }),
                patterns = Grok.Patterns.Select(p => new { p.Name, p.Example }),
            });
        });
        g.MapPost("", (HttpContext c, MetaStore m, Activity log, RuleRequest r, CancellationToken ct) => Alone(async () =>
        {
            await m.Refresh(ct);
            if (m.Processing.Count >= ProcessingRule.Max) throw new ArgumentException("processing_too_many");
            var x = Build(m, Guid.NewGuid().ToString("N")[..12], r, m.Processing.Select(p => p.Order).DefaultIfEmpty(0).Max() + 1);
            await m.Save("processing", x.Id, x, ct);
            await log.Add(c, "processing.create", x.Name, About(x));
            return Results.Json(new { x.Id }, statusCode: 201);
        }, ct));
        g.MapPut("/order", (HttpContext c, MetaStore m, Activity log, OrderRequest r, CancellationToken ct) => Alone(async () =>
        {
            await m.Refresh(ct);
            var ids = r.Ids ?? [];
            // Liste bu arada değiştiyse eksik sıra yazılmaz
            if (ids.Distinct().Count() != ids.Length || !ids.ToHashSet().SetEquals(m.Processing.Select(x => x.Id))) return Results.Json(new { error = "processing_changed" }, statusCode: 409);
            var moved = 0;
            foreach (var x in m.Processing) { var i = Array.IndexOf(ids, x.Id) + 1; if (x.Order == i) continue; moved++; await m.Put("processing", x.Id, JsonSerializer.Serialize(x with { Order = i }), ct); }
            if (moved > 0) { await m.Refresh(ct); await log.Add(c, "processing.order", "", string.Join(", ", Sorted(m).Select(x => x.Name))); }
            return Results.NoContent();
        }, ct));
        g.MapPut("/{id}", (HttpContext c, MetaStore m, Activity log, string id, RuleRequest r, CancellationToken ct) => Alone(async () =>
        {
            var x = Build(m, id, r, Find(m, id).Order);
            await m.Save("processing", id, x, ct);
            await log.Add(c, "processing.update", x.Name, About(x));
            return Results.NoContent();
        }, ct));
        g.MapPut("/{id}/enabled", (HttpContext c, MetaStore m, Activity log, string id, EnabledRequest r, CancellationToken ct) => Alone(async () =>
        {
            var x = Find(m, id) with { Enabled = r.Enabled };
            await m.Save("processing", id, x, ct);
            await log.Add(c, r.Enabled ? "processing.enable" : "processing.disable", x.Name);
            return Results.NoContent();
        }, ct));
        g.MapDelete("/{id}", (HttpContext c, MetaStore m, Activity log, string id, CancellationToken ct) => Alone(async () =>
        {
            var x = Find(m, id);
            await m.Delete("processing", id, ct);
            await log.Add(c, "processing.delete", x.Name, About(x));
            return Results.NoContent();
        }, ct));
        g.MapPost("/preview", async (HttpContext c, MetaStore m, ClickHouse ch, Settings s, RuleRequest r, CancellationToken ct) => Results.Json(await Preview(Build(m, "", r with { Name = "-" }, 0), new(ch, r.Project is { Length: > 0 } p ? c.Actor().Scope(Perm.Logs).Within(Project.Stored(p)) : c.Actor().Scope(Perm.Logs)), new(m.MaskKeyBytes, s.MaskPersonal), s.MaxAttributes, ct)));
    }

    private static async Task<IResult> Alone(Func<Task<IResult>> f, CancellationToken ct) { await One.WaitAsync(ct); try { return await f(); } finally { One.Release(); } }
    private static IEnumerable<ProcessingRule> Sorted(MetaStore m) => m.Processing.OrderBy(r => r.Order).ThenBy(r => r.Id, StringComparer.Ordinal);
    private static ProcessingRule Find(MetaStore m, string id) => m.Processing.FirstOrDefault(r => r.Id == id) ?? throw new KeyNotFoundException();
    private static string About(ProcessingRule r) => r.Kind == "drop" ? $"drop, keep {r.Keep}%" : r.Method.Length > 0 ? $"{r.Kind}: {r.Method}" : r.Kind;

    private static ProcessingRule Build(MetaStore m, string id, RuleRequest r, int order)
    {
        var project = string.IsNullOrEmpty(r.Project) ? null : Project.Stored(r.Project);
        if (project is not null && m.Projects.All(p => p.Id != project)) throw new ArgumentException("project_unknown");
        return new ProcessingRule(id, r.Name ?? "", r.Enabled, order, r.Kind ?? "", project, r.Service ?? "", r.Env ?? "", r.Levels, r.Query ?? "", r.Method ?? "", r.Field ?? "", r.To ?? "", r.Pattern ?? "", r.Keep, r.Fields).Checked();
    }

    /// <summary>Kaydedilmemiş kuralı, koşula uyan son satırlarda dener. Yalnızca kişinin okuyabildiği satırlara bakar, hiçbir şey yazmaz.</summary>
    private static async Task<object> Preview(ProcessingRule rule, LogQueries q, Masker masker, int maxAttributes, CancellationToken ct)
    {
        var where = new List<string>();
        static string Quote(string v) => "\"" + v.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        // Sondaki yıldız arama dilinde de ön ek demektir; ortadaki yıldız kuralda düz karakterdir, son sözü kuralın kendisi söyler
        if (rule.Service.Length > 0) where.Add("service = " + Quote(rule.Service));
        if (rule.Env.Length > 0) where.Add("env = " + Quote(rule.Env));
        if (rule.Levels is { Length: > 0 } l) where.Add($"level in ({string.Join(", ", l)})");
        if (rule.Query.Length > 0) where.Add($"({rule.Query})");
        var now = DateTime.UtcNow;
        var found = await q.Search(string.Join(" and ", where), now.AddDays(-1), now.AddMinutes(1), Sample, null, ct, 8);
        var run = new Compiled(rule, live: false);
        int matched = 0, dropped = 0, failed = 0, other = 0;
        var rows = new List<object>();
        var budget = Environment.TickCount64 + 5000;
        var seen = 0;
        foreach (var row in found.Rows)
        {
            if (Environment.TickCount64 > budget) break;
            seen++;
            var e = Read(row);
            var before = Fields(e);
            Dictionary<string, string>? labels = null;
            var o = run.Apply(e, masker, maxAttributes, (r, x) => labels = (r.Fields ?? []).ToDictionary(f => f, f => Lines.Get(x, f) ?? ""));
            if (o == Outcome.Matched || o == Outcome.Dropped) matched++;
            if (o == Outcome.Dropped) dropped++;
            if (o == Outcome.Failed) failed++;
            if (o == Outcome.None) other++;
            // Kuralın değiştirdiği satırlar önce gelir; uymayanlardan yalnızca birkaçı gösterilir
            if (rows.Count >= Shown || o == Outcome.None && other > 5) continue;
            masker.Mask(e);
            var after = Fields(e);
            var changes = o == Outcome.Matched ? before.Keys.Union(after.Keys).Where(k => before.GetValueOrDefault(k) != after.GetValueOrDefault(k)).Select(k => new Change(k, before.GetValueOrDefault(k), after.GetValueOrDefault(k))).ToList() : [];
            rows.Add(new { id = LogQueries.Str(row, "id"), ts = LogQueries.Str(row, "ts"), level = before["level"], service = before["service"], message = Cut(before.GetValueOrDefault("message") ?? "", 1000), outcome = o.ToString().ToLowerInvariant(), changes = changes.Select(x => new Change(x.Field, x.Before is null ? null : Cut(x.Before, 1000), x.After is null ? null : Cut(x.After, 1000))), labels });
        }

        return new { scanned = seen, matched, dropped, failed, partial = found.Partial, rows };
    }

    private static string Cut(string s, int n) => s.Length > n ? s[..n] + "…" : s;

    private static LogEvent Read(JsonElement r)
    {
        string S(string k) => LogQueries.Str(r, k);
        var e = new LogEvent
        {
            Id = ulong.TryParse(S("id"), out var id) ? id : 1, Timestamp = LogQueries.Time(r, "ts"), Level = S("level"), Project = S("project"), Service = S("service"), Env = S("env"), Host = S("host"), Version = S("version"), Commit = S("commit"),
            Message = S("message"), Template = S("template"), TraceId = S("trace_id"), SpanId = S("span_id"), ExceptionType = S("exception_type"), Exception = S("exception"), SourceFile = S("source_file"), SourceLine = (uint)LogQueries.Num(r, "source_line"), SourceFunction = S("source_function"),
            DurationMs = S("duration_ms") is { Length: > 0 } d && double.TryParse(d, System.Globalization.CultureInfo.InvariantCulture, out var ms) ? ms : double.NaN,
        };
        if (r.TryGetProperty("attrs", out var attrs) && attrs.ValueKind == JsonValueKind.Object) foreach (var a in attrs.EnumerateObject()) e.Attributes.Add(new(a.Name, a.Value.ToString()));
        return e;
    }

    private static readonly string[] Columns = ["level", "service", "env", "host", "version", "commit", "message", "trace_id", "span_id", "exception", "exception_type", "duration_ms"];
    private static Dictionary<string, string> Fields(LogEvent e)
    {
        var d = new Dictionary<string, string>();
        foreach (var c in Columns) if (Lines.Get(e, c) is { } v) d[c] = v;
        foreach (var a in e.Attributes) d.TryAdd(a.Key, a.Value);
        return d;
    }
}
