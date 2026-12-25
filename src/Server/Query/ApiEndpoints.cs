using System.Text.Json;
using LogServer.Access;
using LogServer.Ai;
using LogServer.Ingest;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Query;

/// <summary>Arayüzün ve betiklerin kullandığı JSON API.</summary>
public static class ApiEndpoints
{
    public sealed record DeployRequest(string? Service, string? Version, string? Env, string? Commit, string? PreviousVersion, string? PreviousCommit, DateTime? Time, string? Url, string? Message, string[]? Files, string? Project = null);
    public sealed record ResolutionRequest(string PatternId, string Cause, string Fix, string? Commit);
    public sealed record KeyRequest(string? Name, string? Scope, int? Days = null, string? Project = null, string? Service = null, int PerMinute = 0, int DailyMb = 0, string[]? Projects = null);

    public static void Map(WebApplication app)
    {
        // Okuma uçları tek yetkiye bağlıdır; yazanlar kendi yetkisini ister
        var api = app.MapGroup("/api").Need(Perm.Logs);
        var free = app.MapGroup("/api");

        api.MapGet("/search", async (LogQueries q, string? query, string? from, string? to, int? limit, string? cursor, CancellationToken ct) =>
        {
            var (f, t) = TimeArg.Range(from, to);
            var r = await q.Search(query, f, t, limit ?? 100, cursor, ct);
            return Results.Json(new { rows = r.Rows, cursor = r.Cursor, partial = r.Partial, searchedFrom = r.SearchedFrom });
        });
        api.MapGet("/histogram", async (LogQueries q, string? query, string? from, string? to, int? buckets, CancellationToken ct) =>
        {
            var (f, t) = TimeArg.Range(from, to);
            return Results.Json(new { from = f, to = t, step = Step(t - f, buckets ?? 80), rows = await q.Histogram(query, f, t, buckets ?? 80, ct) });
        });
        api.MapGet("/group", async (LogQueries q, string field, string? query, string? from, string? to, int? limit, CancellationToken ct) =>
        {
            var (f, t) = TimeArg.Range(from, to);
            return Results.Json(await q.GroupBy(query, field, f, t, Math.Clamp(limit ?? 20, 1, 500), ct));
        });
        api.MapGet("/groups", async (LogQueries q, DiskQueue queue, string fields, string? query, string? from, string? to, int? limit, string? order, bool? settle, CancellationToken ct) =>
        {
            var names = fields.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (names.Length is 0 or > 8 || names.Any(n => n.Length > 200) || order is not (null or "count" or "last")) throw new ArgumentException("fields needs 1 to 8 names; order is count or last");
            // Alınmış ama henüz veritabanına yazılmamış satırlar da sayılsın diye kuyruğun bu ana kadarki kısmı beklenir
            var settled = settle != true || await queue.Settle(TimeSpan.FromSeconds(20), ct);
            var (f, t) = TimeArg.Range(from, to);
            var most = Math.Clamp(limit ?? 100, 1, 10_000);
            var rows = await q.Groups(query, names, f, t, most + 1, order == "last", ct);
            return Results.Json(new
            {
                settled, more = rows.Count > most,
                groups = rows.Take(most).Select(r => new { values = names.Zip(r.GetProperty("v").EnumerateArray(), (k, v) => (k, v: v.GetString()!)).DistinctBy(x => x.k).ToDictionary(x => x.k, x => x.k == "project" ? Project.Shown(x.v) : x.v), count = (long)LogQueries.Num(r, "n"), first = LogQueries.Str(r, "a"), last = LogQueries.Str(r, "b"), lastNs = LogQueries.Str(r, "ns") }),
            });
        });
        api.MapGet("/fields", async (LogQueries q, string? from, string? to, CancellationToken ct) => { var (f, t) = TimeArg.Range(from, to); return Results.Json(await q.AttributeKeys(f, t, ct)); });
        api.MapGet("/tail", Tail);
        api.MapGet("/logs/{id}", async (LogQueries q, ulong id, CancellationToken ct) => await q.Get(id, ct) is { } r ? Results.Json(r) : Results.NotFound());
        api.MapGet("/logs/{id}/context", async (LogQueries q, ulong id, int? each, CancellationToken ct) => await q.Get(id, ct) is { } r ? Results.Json(await q.Context(r, Math.Clamp(each ?? 25, 1, 200), ct)) : Results.NotFound());
        api.MapGet("/traces/{id}", async (LogQueries q, string id, CancellationToken ct) => Results.Json(await q.Trace(id, 1000, ct)));

        api.MapGet("/traces", async (LogQueries q, string? service, string? operation, string? query, bool? errors, double? minMs, double? maxMs, string? sort, string? calls, string? from, string? to, int? limit, CancellationToken ct) =>
        {
            var (f, t) = TimeArg.Range(from, to);
            return Results.Json(await q.Traces(service, operation, query, errors == true, minMs ?? 0, sort == "slow", f, t, Math.Clamp(limit ?? 50, 1, 1000), ct, calls, maxMs ?? 0));
        });
        api.MapGet("/traces/{id}/spans", async (HttpContext c, LogQueries q, string id, int? limit, CancellationToken ct) =>
        {
            var most = Math.Clamp(limit ?? 2000, 1, 5000);
            var l = await q.Spans(id, most + 1, ct);
            if (l.Count > most) { l.RemoveAt(most); c.Response.Headers["X-More"] = "true"; }
            return Results.Json(l);
        });
        api.MapGet("/operations", async (LogQueries q, string? service, string? from, string? to, CancellationToken ct) => { var (f, t) = TimeArg.Range(from, to); return Results.Json(await q.Operations(service, f, t, ct)); });

        api.MapGet("/patterns", async (HttpContext c, LogQueries q, Issues issues, LogServer.Sources.IssueLog history, string? state, string? from, string? to, string? service, string? env, string? level, string? sort, int? limit, CancellationToken ct) =>
        {
            var (f, t) = TimeArg.Range(from, to);
            var most = Math.Clamp(limit ?? 200, 1, 1000);
            var groups = await history.Groups(ct);
            var rows = await q.Patterns(f, t, f - (t - f), f, service, env, level, state is null && groups.Count == 0 ? most : 1000, sort ?? "score", ct);
            var all = await issues.All(ct);
            var now = DateTime.UtcNow;
            // state: open, resolved, ignored, mine (bana atananlar); boşsa hepsi
            if (state is not null) rows = rows.Where(p => all.GetValueOrDefault(Issue.KeyOf(p)) is var i && (state == "mine" ? i is not null && i.Assignee == c.Actor().Id : (i?.State(now) ?? "open") == state)).ToList();
            rows = LogServer.Sources.IssueLog.Page(rows, groups, most);
            var made = LogServer.Sources.IssueLog.Fold([.. (await q.WithTrend(rows, f - (t - f), f, t, ct)).Zip(rows, (o, p) => issues.Attach(o, all.GetValueOrDefault(Issue.KeyOf(p)), now))], groups);
            // Birleşince büyüyen sayı sırayı değiştirir
            return Results.Json(sort == "count" && groups.Count > 0 ? [.. made.OrderByDescending(o => double.Parse(o["count"]!.ToString(), System.Globalization.CultureInfo.InvariantCulture))] : made);
        });
        api.MapGet("/patterns/{id}", async (LogQueries all, Issues issues, MetaStore m, ulong id, string? service, string? within, string? from, string? to, CancellationToken ct) =>
        {
            var q = all.Within(within);
            var p = await q.Pattern(id, ct);
            if (p.Count == 0) return Results.NotFound();
            var (f, t) = TimeArg.Range(from, to, "24h");
            var samples = q.Samples(id, service, f, t, 20, ct);
            var histogram = q.Histogram($"pattern = {id}", f, t, 80, ct);
            var res = (await m.List("resolution", ct)).Select(r => r.Value).Where(q.Sees).ToList();
            var match = IncidentPacketBuilder.Similar(p, res.Select(r => ("", r)).ToList()).Select(x => new { resolution = x.Item1, why = x.Item2 });
            var tracked = await issues.All(ct);
            return Results.Json(new { patterns = p.Select(x => issues.Attach(System.Text.Json.Nodes.JsonObject.Create(x)!, tracked.GetValueOrDefault(Issue.KeyOf(x)), DateTime.UtcNow)), samples = await samples, histogram = await histogram, from = f, to = t, step = Step(t - f, 80), resolutions = match });
        });

        api.MapGet("/services", async (LogQueries q, string? from, string? to, CancellationToken ct) => { var (f, t) = TimeArg.Range(from, to); return Results.Json(await q.Services(f, t, ct)); });
        api.MapGet("/series", async (LogQueries q, string service, string? env, string? from, string? to, CancellationToken ct) =>
        {
            var (f, t) = TimeArg.Range(from, to);
            var r = await q.Series(service, env, f, t, ct);
            return Results.Json(new { from = f, to = t, step = r.Step, counts = r.Counts, durations = r.Durations });
        });
        api.MapGet("/metrics", async (LogQueries q, string? from, string? to, CancellationToken ct) => { var (f, t) = TimeArg.Range(from, to); return Results.Json(await q.MetricNames(f, t, ct)); });
        api.MapGet("/metrics/series", async (LogQueries q, string name, string service, string? from, string? to, CancellationToken ct) => { var (f, t) = TimeArg.Range(from, to); return Results.Json(new { from = f, to = t, step = Step(t - f, 90), rows = await q.Metric(name, service, f, t, ct) }); });

        api.MapGet("/deploys", async (LogQueries q, string? service, string? from, string? to, CancellationToken ct) => { var (f, t) = TimeArg.Range(from, to, "14d"); return Results.Json(await q.Deploys(f, t, service, ct)); });
        free.MapPost("/deploys", async (HttpContext c, MetaStore m, DeployRequest r, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(r.Service) || string.IsNullOrWhiteSpace(r.Version)) throw new ArgumentException("service and version are required");
            var d = new Deploy(r.Service.Trim(), r.Env ?? "", r.Version.Trim(), r.Commit ?? "", r.PreviousVersion ?? "", r.PreviousCommit ?? "", (r.Time ?? DateTime.UtcNow).ToUniversalTime(), "api", r.Url ?? "", r.Message ?? "", (r.Files ?? []).Take(300).ToArray(), c.ProjectFor(Perm.Deploys, r.Project));
            c.Require(Perm.Deploys, d.Project, d.Service);
            await m.Put("deploy", $"{(d.Project.Length > 0 ? d.Project + "/" : "")}{d.Service}|{d.Env}|{d.Version}", JsonSerializer.Serialize(d, Json.Relaxed), ct);
            await m.Run([d], ct);
            return Results.Json(d, statusCode: 201);
        }).Need(Perm.Deploys);

        api.MapGet("/incident", async (IncidentPacketBuilder b, Pipeline p, string? from, string? to, string? service, string? env, string? version, int? maxTokens, CancellationToken ct) =>
        {
            var now = DateTime.UtcNow;
            var (text, data) = await b.Build(new(TimeArg.Parse(from, now), TimeArg.Parse(to, now), service, env, version, maxTokens), ct);
            return Results.Json(new { text = p.Masker.Output(text), data });
        });
        api.MapGet("/resolutions", async (LogQueries q, MetaStore m, CancellationToken ct) => Results.Json((await m.List("resolution", ct)).Select(r => r.Value).Where(q.Sees)));
        free.MapPost("/resolutions", async (HttpContext c, ClickHouse ch, MetaStore m, Pipeline p, Activity log, ResolutionRequest r, CancellationToken ct) => { var id = await Resolutions.Save(new LogQueries(ch, c.Actor().Scope(Perm.Fixes)).Within(c.Items["project"] as string is { } x ? Project.Shown(x) : null), m, p.Masker, r.PatternId, r.Cause, r.Fix, r.Commit ?? "", c.Actor().Name, ct); await log.Add(c, "fix.create", r.PatternId); return Results.Json(new { id }, statusCode: 201); }).Need(Perm.Fixes);
        free.MapDelete("/resolutions/{id}", async (HttpContext c, MetaStore m, Activity log, string id, CancellationToken ct) => { if (await m.Get("resolution", id, ct) is not { } r) return Results.NotFound(); c.Require(Perm.Fixes, Str(r, "project"), Str(r, "service")); await m.Put("resolution", id, "{}", ct, deleted: true); await log.Add(c, "fix.delete", id); return Results.NoContent(); }).Need(Perm.Fixes);

        Keys(free);
        Projects(free);
        free.MapGet("/system", System_).Need(Perm.System);
    }

    /// <summary>Anahtarın geçtiği yer. Kimse kendi kapsamından geniş anahtar oluşturamaz, göremez ve silemez.</summary>
    private static Scope Of(ApiKey k) => k.Scope is "config" or "control" || k.Scope == "read" && k.Project is null && k.Service.Length == 0 ? Scope.All : k.Projects is { Length: > 0 } many ? new([new(k.Project ?? "", k.Service.Length > 0 ? [k.Service] : []), .. many.Select(p => new Limit(p, k.Service.Length > 0 ? [k.Service] : []))]) : new([new(k.Scope == "read" ? k.Project ?? "*" : k.Project ?? "", k.Service.Length > 0 ? [k.Service] : [])]);

    private static void Keys(RouteGroupBuilder free)
    {
        static object View(ApiKey k, long today = 0, (long Lines, long Bytes) month = default, string? secret = null) => new { k.Id, k.Name, k.Scope, k.Hint, k.Created, k.By, k.Expires, project = k.Project is null ? k.Scope is "read" or "control" ? null : Project.DefaultName : Project.Shown(k.Project), projects = k.Projects?.Select(Project.Shown), k.Service, k.PerMinute, k.DailyMb, bytesToday = today, lines = month.Lines, bytes = month.Bytes, secret };
        static (int, int) Quota(KeyRequest r) => r.PerMinute is < 0 or > 100_000_000 || r.DailyMb is < 0 or > 100_000_000 ? throw new ArgumentException("quota_invalid") : (r.PerMinute, r.DailyMb);
        static string[]? Many(MetaStore m, string[]? ids)
        {
            if (ids is not { Length: > 0 }) return null;
            if (ids.Contains("*")) return ["*"];
            var l = ids.Select(Project.Stored).Distinct().ToArray();
            return l.Length > 500 || l.Any(id => m.Projects.All(p => p.Id != id)) ? throw new ArgumentException("project_unknown") : l;
        }
        free.MapGet("/keys", async (HttpContext c, MetaStore m, Usage u, CancellationToken ct) =>
        {
            var month = await u.Month(ct);
            var mine = c.Actor().Scope(Perm.Keys);
            return Results.Json(m.Keys.Where(k => mine.Covers(Of(k)) || k.Scope == "control" && k.User == c.Actor().User?.Id).Select(k => View(k, u.Today(k.Id), month.GetValueOrDefault(k.Id))));
        }).Need(Perm.Keys);
        free.MapPost("/keys", async (HttpContext c, MetaStore m, Activity log, KeyRequest r, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Length > 80 || r.Scope is not ("ingest" or "read" or "control")) throw new ArgumentException("name and scope (ingest, read or control) are required");
            // Anahtar anahtar doğurmaz: yönetim anahtarını yalnızca oturum açmış kişi, kendi adına açar
            var own = r.Scope == "control";
            if (own && (c.Actor().Key || c.Actor().User is null)) throw new ArgumentException("users_only");
            if (r.Days is < 1 or > 3650) throw new ArgumentException("days must be between 1 and 3650");
            var (perMinute, dailyMb) = r.Scope == "ingest" ? Quota(r) : (0, 0);
            var project = own || r.Scope == "read" && string.IsNullOrEmpty(r.Project) ? null : c.ProjectFor(Perm.Keys, r.Project);
            if (project is not null && m.Projects.All(p => p.Id != project)) throw new ArgumentException("project_unknown");
            var k = new ApiKey("", r.Name.Trim(), r.Scope, "", "", default, c.Actor().Name, r.Days is { } d ? DateTime.UtcNow.AddDays(d) : null, project, own ? "" : AccessEndpoints.Text(r.Service, 200), perMinute, dailyMb, own ? c.Actor().User!.Id : "", r.Scope == "ingest" ? Many(m, r.Projects) : null);
            if (!own && !c.Actor().Scope(Perm.Keys).Covers(Of(k))) throw new ArgumentException("out_of_scope");
            var (made, secret) = await m.CreateKey(k, ct);
            await log.Add(c, "key.create", made.Name, string.Join(" ", new[] { made.Scope, made.Project ?? "", made.Projects is { } more ? "projects: " + string.Join(",", more.Select(Project.Shown)) : "", made.Service }.Where(x => x.Length > 0)));
            return Results.Json(View(made, secret: secret), statusCode: 201);
        }).Need(Perm.Keys);
        ApiKey Mine(HttpContext c, MetaStore m, string id) => m.Keys.FirstOrDefault(x => x.Id == id && (c.Actor().Scope(Perm.Keys).Covers(Of(x)) || x.Scope == "control" && x.User == c.Actor().User?.Id)) ?? throw new KeyNotFoundException();
        // Ad ve sınırlar sonradan değişebilir; yer ve kapsam değişmez, çünkü anahtar zaten dağıtılmıştır
        free.MapPut("/keys/{id}", async (HttpContext c, MetaStore m, Activity log, string id, KeyRequest r, CancellationToken ct) =>
        {
            var k = Mine(c, m, id);
            var (perMinute, dailyMb) = k.Scope == "ingest" ? Quota(r) : (0, 0);
            await m.Save("key", id, k with { Name = AccessEndpoints.Required(AccessEndpoints.Text(r.Name, 80), "name_required"), PerMinute = perMinute, DailyMb = dailyMb }, ct);
            await log.Add(c, "key.update", k.Name, k.Scope == "ingest" ? $"{perMinute}/min {dailyMb} MB/day" : "");
            return Results.NoContent();
        }).Need(Perm.Keys);
        free.MapDelete("/keys/{id}", async (HttpContext c, MetaStore m, Activity log, string id, CancellationToken ct) => { var k = Mine(c, m, id); await m.DeleteKey(id, ct); await log.Add(c, "key.delete", k.Name); return Results.NoContent(); }).Need(Perm.Keys);
    }

    public sealed record ProjectRequest(string? Id, string? Name, string? Description);
    private static void Projects(RouteGroupBuilder free)
    {
        // Seçim listesi: kişi yalnızca loglarını okuyabildiği ya da anahtarını yönetebildiği projeleri görür
        free.MapGet("/projects", (HttpContext c, MetaStore m) =>
        {
            var limits = c.Actor().Grants.Select(g => g.Limits).ToList();
            return Results.Json(m.Projects.Where(p => limits.Any(l => l is null || l.Any(x => x.Project == "*" || x.Project == p.Id))).Select(p => new { id = Project.Shown(p.Id), p.Name, p.Description, p.Created, isDefault = p.Id.Length == 0, keys = m.Keys.Count(k => (k.Project ?? (k.Scope == "read" ? "*" : "")) == p.Id), roles = m.Roles.Count(r => r.Limits?.Any(l => l.Project == p.Id) == true) }));
        }).Need(null);
        free.MapPost("/projects", async (HttpContext c, MetaStore m, Activity log, ProjectRequest r, CancellationToken ct) =>
        {
            var id = r.Id?.Trim().ToLowerInvariant() ?? "";
            if (!Project.IdFormat().IsMatch(id)) throw new ArgumentException("project_id_invalid");
            if (id == Project.DefaultName || m.Projects.Any(p => p.Id == id)) throw new ArgumentException("project_exists");
            await m.Save("project", id, new Project(id, AccessEndpoints.Required(AccessEndpoints.Text(r.Name, 80), "name_required"), AccessEndpoints.Text(r.Description, 300), DateTime.UtcNow), ct);
            await log.Add(c, "project.create", id);
            return Results.Json(new { id }, statusCode: 201);
        }).Need(Perm.Projects);
        free.MapPut("/projects/{id}", async (HttpContext c, MetaStore m, Activity log, string id, ProjectRequest r, CancellationToken ct) =>
        {
            var p = m.Projects.FirstOrDefault(x => x.Id == Project.Stored(id)) ?? throw new KeyNotFoundException();
            await m.Save("project", id, p with { Name = AccessEndpoints.Required(AccessEndpoints.Text(r.Name, 80), "name_required"), Description = AccessEndpoints.Text(r.Description, 300) }, ct);
            await log.Add(c, "project.update", id);
            return Results.NoContent();
        }).Need(Perm.Projects);
        // Kullanılan ya da içinde log duran proje silinmez: loglar sahipsiz kalmasın
        free.MapDelete("/projects/{id}", async (HttpContext c, ClickHouse ch, MetaStore m, Activity log, string id, CancellationToken ct) =>
        {
            if (id == Project.DefaultName) throw new ArgumentException("project_default");
            var p = m.Projects.FirstOrDefault(x => x.Id == id) ?? throw new KeyNotFoundException();
            if (m.Keys.Any(k => k.Project == id) || m.Roles.Any(r => r.Limits?.Any(l => l.Project == id) == true) || m.Rules.Any(r => r.Project == id) || m.Channels.Any(x => x.Project == id)) throw new ArgumentException("project_used");
            if (await LogServer.Monitors.Watches.Uses(m, id, ct)) throw new ArgumentException("project_used");
            if ((await ch.Query($"SELECT 1 AS x FROM {ch.Db}.logs WHERE project = {{p:String}} LIMIT 1", new Dictionary<string, object> { ["p"] = id }, ct)).Count > 0) throw new ArgumentException("project_has_logs");
            await m.Delete("project", id, ct);
            await log.Add(c, "project.delete", p.Name);
            return Results.NoContent();
        }).Need(Perm.Projects);
    }

    private static async Task<IResult> System_(LogQueries q, MetaStore m, IngestStats st, DiskQueue dq, SpanQueue sq, Pipeline p, Bootstrap b, Settings s, ClickHouse ch, CancellationToken ct)
    {
        List<LogQueries.TableSize> storage = [];
        if (b.DatabaseUp) try { storage = await q.Storage(ct); } catch (Exception e) when (e is ClickHouseException or HttpRequestException) { }
        return Results.Json(new
        {
            version = typeof(Settings).Assembly.GetName().Version!.ToString(3), database = b.DatabaseUp, started = st.Started, role = s.Role, retentionDays = m.Retention.Days, maskPersonal = s.MaskPersonal,
            ingest = new { st.Accepted, st.AcceptedBytes, st.Shipped, st.Spans, st.RejectedBusy, st.RejectedBad, st.RejectedAuth, st.RejectedQuota, st.RejectedSeries, st.RejectedByDb, st.Truncated, st.ClockSkew, st.Repeated, st.ShipErrors, st.LastShipError, lastShipped = st.LastShipped == DateTime.MinValue ? (DateTime?)null : st.LastShipped, masked = p.Masked, patternOverflow = p.PatternOverflow },
            hosts = ch.Cluster ? ch.Hosts.Select(h => new { h.Name, shard = h.Shard + 1, replica = h.Replica + 1, h.State, h.Error }) : null,
            queue = new { rows = dq.Rows, bytes = dq.Bytes, max = s.QueueMaxBytes, full = dq.Full(0) }, spanQueue = new { rows = sq.Queue.Rows, bytes = sq.Queue.Bytes }, storage,
        });
    }

    /// <summary>Canlı akış (SSE). Sunucu veritabanını yoklar, böylece giriş ve sorgu ayrı makinelerdeyken de çalışır. Saniyede en çok 200 satır gönderir, fazlasını sayar.</summary>
    private static async Task Tail(HttpContext c, LogQueries q, Readers readers, Settings s, string? query)
    {
        var ct = c.RequestAborted;
        QueryLang.Compile(query, []);
        c.Response.ContentType = "text/event-stream";
        c.Response.Headers.CacheControl = "no-cache";
        c.Response.Headers["X-Accel-Buffering"] = "no";
        c.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
        // Numara giriş zamanını taşır; 10 saniyelik örtüşme, paralel yazımda geç inen satırı yakalar
        static ulong At(DateTimeOffset t) => (ulong)(t.ToUnixTimeMilliseconds() - 1_700_000_000_000) << 24;
        var sent = new HashSet<ulong>();
        var after = At(DateTimeOffset.UtcNow.AddSeconds(-2).AddMilliseconds(-s.FlushQuietMs)); // kimse bakmazken bekletilen satırlar da görünsün
        while (!ct.IsCancellationRequested)
        {
            const int max = 200;
            readers.Seen();
            var rows = await q.Tail(query, after, max * 5, ct);
            var fresh = rows.Where(r => sent.Add(ulong.Parse(Str(r, "id")))).ToList();
            var skipped = Math.Max(0, fresh.Count - max);
            if (fresh.Count > 0) await c.Response.WriteAsync($"data: {JsonSerializer.Serialize(new { rows = fresh.Take(max).Reverse(), skipped }, Json.Relaxed)}\n\n", ct);
            else await c.Response.WriteAsync(": ping\n\n", ct);
            await c.Response.Body.FlushAsync(ct);
            var next = At(DateTimeOffset.UtcNow.AddSeconds(-10));
            if (next > after) { after = next; sent.RemoveWhere(i => i <= next); }
            await Task.Delay(1000, ct);
        }
    }
}
