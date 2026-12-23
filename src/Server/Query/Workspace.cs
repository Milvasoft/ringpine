using System.Globalization;
using System.Text.Json;
using LogServer.Access;
using LogServer.Storage;
using Microsoft.AspNetCore.Http.Features;

namespace LogServer.Query;

/// <summary>Kayıtlı arama. Paylaşılmadıysa yalnızca sahibi görür.</summary>
/// <param name="Page">logs ya da patterns</param>
/// <param name="Params">Sayfanın adres çubuğundaki süzgeçleri.</param>
public sealed record SavedSearch(string Id, string Name, string Page, string Params, bool Shared, string Owner, string OwnerName, DateTime Updated);

/// <param name="Kind">lines, bars, number, top ya da text</param>
/// <param name="W">12 sütunda genişlik.</param>
/// <param name="H">Satır yüksekliği: 1 küçük, 2 orta, 3 büyük.</param>
public sealed record Widget(string Id, string Title, string Kind, Measure Measure, int W, int H, int Limit = 8, string Unit = "", string Text = "");

/// <summary>Pano. Herkes görür; içindeki sayılar bakan kişinin okuyabildiği loglardan hesaplanır.</summary>
public sealed record Dashboard(string Id, string Name, string Description, Widget[] Widgets, string By, DateTime Updated);

/// <summary>Kişilerin kaydettikleri: aramalar ve panolar. Ayrıca logları dosya olarak indirme.</summary>
public static class Workspace
{
    public sealed record SearchRequest(string? Name, string? Page, string? Params, bool Shared);
    public sealed record DashboardRequest(string? Name, string? Description, Widget[]? Widgets, DateTime? Seen);
    public sealed record DataRequest(string? Kind, Measure Measure, string? From, string? To, int Limit = 8, int Buckets = 60);

    public static void Map(WebApplication app)
    {
        Searches(app);
        Dashboards(app);
        app.MapGet("/api/export", Export).Need(Perm.Export);
    }

    private static void Searches(WebApplication app)
    {
        static async Task<List<SavedSearch>> All(MetaStore m, CancellationToken ct) => (await m.List("search", ct)).Select(x => x.Value.Deserialize<SavedSearch>()!).ToList();
        // Paylaşılan aramayı sahibi ya da ayarları yönetebilen biri değiştirir
        static async Task<SavedSearch> Mine(HttpContext c, MetaStore m, string id, CancellationToken ct) => (await All(m, ct)).FirstOrDefault(x => x.Id == id && (x.Owner == c.Me().Id || x.Shared && c.Actor().Can(Perm.Settings))) ?? throw new KeyNotFoundException();
        var api = app.MapGroup("/api/searches").Need(Perm.Logs);
        api.MapGet("", async (HttpContext c, MetaStore m, CancellationToken ct) => Results.Json((await All(m, ct)).Where(x => x.Shared || x.Owner == c.Actor().User?.Id).OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).Select(x => new { x.Id, x.Name, x.Page, x.Params, x.Shared, x.OwnerName, x.Updated, mine = x.Owner == c.Actor().User?.Id, editable = x.Owner == c.Actor().User?.Id || c.Actor().User is not null && c.Actor().Can(Perm.Settings) })));
        api.MapPost("", async (HttpContext c, MetaStore m, SearchRequest r, CancellationToken ct) =>
        {
            var u = c.Me();
            if ((await All(m, ct)).Count(x => x.Owner == u.Id) >= 200) throw new ArgumentException("too_many");
            var x = Build(new(Guid.NewGuid().ToString("N")[..12], "", "", "", false, u.Id, c.Actor().Name, default), r);
            await m.Put("search", x.Id, JsonSerializer.Serialize(x), ct);
            return Results.Json(new { x.Id }, statusCode: 201);
        });
        api.MapPut("/{id}", async (HttpContext c, MetaStore m, string id, SearchRequest r, CancellationToken ct) => { await m.Put("search", id, JsonSerializer.Serialize(Build(await Mine(c, m, id, ct), r)), ct); return Results.NoContent(); });
        api.MapDelete("/{id}", async (HttpContext c, MetaStore m, string id, CancellationToken ct) => { await Mine(c, m, id, ct); await m.Put("search", id, "{}", ct, deleted: true); return Results.NoContent(); });
    }

    private static void Dashboards(WebApplication app)
    {
        static async Task<Dashboard> One(MetaStore m, string id, CancellationToken ct) => await m.Get("dashboard", id, ct) is { } v ? v.Deserialize<Dashboard>()! : throw new KeyNotFoundException();
        var read = app.MapGroup("/api/dashboards").Need(Perm.Logs);
        read.MapGet("", async (MetaStore m, CancellationToken ct) => Results.Json((await m.List("dashboard", ct)).Select(x => x.Value.Deserialize<Dashboard>()!).OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).Select(x => new { x.Id, x.Name, x.Description, widgets = x.Widgets.Length, x.By, x.Updated })));
        read.MapGet("/{id}", async (MetaStore m, string id, CancellationToken ct) => Results.Json(await One(m, id, ct)));
        read.MapPost("/data", Data);

        var write = app.MapGroup("/api/dashboards").Need(Perm.Dashboards);
        write.MapPost("", async (HttpContext c, MetaStore m, Activity log, DashboardRequest r, CancellationToken ct) =>
        {
            var d = Build(Guid.NewGuid().ToString("N")[..12], c.Actor().Name, r);
            await m.Put("dashboard", d.Id, JsonSerializer.Serialize(d), ct);
            await log.Add(c, "dashboard.create", d.Name);
            return Results.Json(new { d.Id }, statusCode: 201);
        });
        write.MapPut("/{id}", async (HttpContext c, MetaStore m, Activity log, string id, DashboardRequest r, CancellationToken ct) =>
        {
            var old = await One(m, id, ct);
            // İki kişi aynı anda düzenlerse ikincisi ilkinin değişikliğini sessizce ezmesin
            if (r.Seen is { } s && Math.Abs((s.ToUniversalTime() - old.Updated).TotalMilliseconds) > 1) return Results.Json(new { error = "dashboard_changed" }, statusCode: 409);
            var d = Build(id, c.Actor().Name, r);
            await m.Put("dashboard", id, JsonSerializer.Serialize(d), ct);
            await log.Add(c, "dashboard.update", d.Name);
            return Results.Json(new { d.Updated });
        });
        write.MapDelete("/{id}", async (HttpContext c, MetaStore m, Activity log, string id, CancellationToken ct) => { var d = await One(m, id, ct); await m.Put("dashboard", id, "{}", ct, deleted: true); await log.Add(c, "dashboard.delete", d.Name); return Results.NoContent(); });
    }

    internal static SavedSearch Build(SavedSearch old, SearchRequest r)
    {
        if (r.Page is not ("logs" or "patterns")) throw new ArgumentException("page_invalid");
        return old with { Name = AccessEndpoints.Required(AccessEndpoints.Text(r.Name, 80), "name_required"), Page = r.Page, Params = AccessEndpoints.Text(r.Params, 4000).TrimStart('?'), Shared = r.Shared, Updated = DateTime.UtcNow };
    }

    private static string Lines(string? v, int max) { v = v?.Trim() ?? ""; return v.Length <= max && !v.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')) ? v : throw new ArgumentException("text_invalid"); }
    internal static Dashboard Build(string id, string by, DashboardRequest r)
    {
        var w = r.Widgets ?? [];
        if (w.Length > 40) throw new ArgumentException("too_many");
        return new(id, AccessEndpoints.Required(AccessEndpoints.Text(r.Name, 80), "name_required"), AccessEndpoints.Text(r.Description, 300), [.. w.Select(x =>
        {
            var id = string.IsNullOrWhiteSpace(x.Id) || x.Id.Length > 40 ? Guid.NewGuid().ToString("N")[..12] : x.Id;
            if (x.Kind == "text") return new Widget(id, AccessEndpoints.Text(x.Title, 120), x.Kind, new(), Math.Clamp(x.W, 2, 12), Math.Clamp(x.H, 1, 3), 1, "", Lines(x.Text, 4000));
            if (x.Kind is not ("lines" or "bars" or "number" or "top")) throw new ArgumentException("widget_kind");
            if (x.Kind == "top" && string.IsNullOrWhiteSpace(x.Measure?.Group)) throw new ArgumentException("widget_group");
            return new Widget(id, AccessEndpoints.Text(x.Title, 120), x.Kind, (x.Measure ?? throw new ArgumentException("measure_source")).Checked(), Math.Clamp(x.W, 2, 12), Math.Clamp(x.H, 1, 3), Math.Clamp(x.Limit, 1, 50), AccessEndpoints.Text(x.Unit, 20));
        })], by, DateTime.UtcNow);
    }

    private static async Task<IResult> Data(HttpContext c, ClickHouse ch, DataRequest r, CancellationToken ct)
    {
        var (f, t) = TimeArg.Range(r.From, r.To);
        var m = r.Measure.Checked();
        var q = new Measures(ch, c.Reads());
        var limit = Math.Clamp(r.Limit, 1, 50);
        switch (r.Kind)
        {
            case "number":
                var now = q.Value(m, f, t, ct);
                var before = q.Value(m, f - (t - f), f, ct);
                return Results.Json(new { value = await now, before = await before });
            case "top":
                if (m.Group.Length == 0) throw new ArgumentException("widget_group");
                return Results.Json(new { rows = (await q.Top(m, f, t, limit, ct)).Select(x => new { name = x.Name, value = x.Value }) });
            default:
                var step = LogQueries.Step(t - f, r.Buckets);
                var lines = await q.Series(m, f, t, step, Math.Min(limit, 12), ct);
                return Results.Json(new { from = f, to = t, step, series = lines.Select(l => new { name = l.Name == Measures.Other ? null : l.Name, other = l.Name == Measures.Other, points = l.Points.Select(p => new object[] { p.T, p.V }) }) });
        }
    }

    private static async Task Export(HttpContext c, ClickHouse ch, Activity log, string? query, string? from, string? to, string? format, int? limit, CancellationToken ct)
    {
        if (format is not ("csv" or "ndjson")) throw new ArgumentException("format must be csv or ndjson");
        var (f, t) = TimeArg.Range(from, to);
        var n = Math.Clamp(limit ?? 100_000, 1, 1_000_000);
        var a = new Dictionary<string, object> { ["from"] = f, ["to"] = t };
        // İndirme yetkisi okuma yetkisinden dar olabilir; ikisi birden aranır
        var scope = c.Actor().Scope(Perm.Export);
        if (c.Items["project"] is string p) scope = scope.Within(p);
        var where = $"ts >= {{from:DateTime64(9, 'UTC')}} AND ts < {{to:DateTime64(9, 'UTC')}} AND {scope.Sql(a)} AND {c.Reads().Sql(a)} AND ({QueryLang.Compile(query, a).Sql})";
        var rows = $"SELECT {LogQueries.RowColumns} FROM {ch.Db}.logs WHERE {where} ORDER BY ts DESC, id DESC LIMIT {n}";
        // Tablo programı "=", "+", "-" ya da "@" ile başlayan hücreyi formül diye çalıştırır; başına tırnak konur
        static string Safe(string x) => $"if(match({x}, '^[=+\\\\-@\\\\t\\\\r]'), concat('''', {x}), {x})";
        string[] text = ["service", "env", "host", "version", "message", "exception_type", "exception", "trace_id", "span_id", "source_file", "source_function"];
        var sql = format == "csv"
            ? $"SELECT formatDateTime(ts, '%Y-%m-%dT%H:%i:%S.%fZ', 'UTC') AS `time`, level AS `level`, if(project = '', 'default', project) AS `project`, {string.Join(", ", text.Select(x => $"{Safe(x)} AS `{x}`"))}, source_line AS `source_line`, if(isFinite(duration_ms), toString(duration_ms), '') AS `duration_ms`, toJSONString(attrs) AS `attributes`, toString(id) AS `id` FROM ({rows}) SETTINGS prefer_column_name_to_alias = 1 FORMAT CSVWithNames"
            : $"SELECT * REPLACE (if(project = '', 'default', project) AS project) FROM ({rows}) SETTINGS prefer_column_name_to_alias = 1 FORMAT JSONEachRow";
        await log.Add(c, "logs.export", string.IsNullOrWhiteSpace(query) ? "*" : query, $"{format}, {f:yyyy-MM-dd HH:mm} – {t:yyyy-MM-dd HH:mm}");
        try
        {
            await ch.Stream(sql, a, c.Response.Body, 600, async () =>
            {
                c.Response.ContentType = format == "csv" ? "text/csv; charset=utf-8" : "application/x-ndjson";
                c.Response.Headers.ContentDisposition = string.Create(CultureInfo.InvariantCulture, $"attachment; filename=\"{Settings.Brand.ToLowerInvariant()}-{DateTime.UtcNow:yyyyMMdd-HHmmss}.{format}\"");
                c.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
                if (format == "csv") await c.Response.Body.WriteAsync("\uFEFF"u8.ToArray(), ct); // Excel Türkçe karakterleri bununla tanır
            }, ct);
        }
        // Başlamış yanıt hata koduna çevrilemez; bağlantı kesilir ki eksik dosya tam sanılmasın
        catch (Exception e) when (c.Response.HasStarted && e is not OperationCanceledException) { c.Abort(); }
    }
}
