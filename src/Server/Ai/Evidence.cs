using System.Globalization;
using System.Text;
using System.Text.Json;
using LogServer.Access;
using LogServer.Apm;
using LogServer.Hosts;
using LogServer.Monitors;
using LogServer.Query;
using LogServer.Sources;
using LogServer.Storage;
using static LogServer.Ai.IncidentPacketBuilder;
using static LogServer.Query.LogQueries;

namespace LogServer.Ai;

/// <summary>İncelenen şey: bir log satırı, bir istek, bir hata ya da bir zaman aralığı.</summary>
public sealed record Subject(DateTime? From = null, DateTime? To = null, string? Service = null, string? Env = null, string? Project = null, string? Pattern = null, string? Trace = null, string? Log = null);

/// <param name="Id">logs, trace, calls, servers, monitors, alerts, deploys, metrics ya da code</param>
/// <param name="State">found: dikkat çeken bir şey var. none: bakıldı, olağan dışı bir şey yok. missing: böyle bir veri gelmiyor. failed: okunamadı.</param>
/// <param name="Note">missing ve failed için neden (arayüzün çevirdiği kod).</param>
public sealed record EvidencePart(string Id, string State, string Text, string Note = "");

/// <param name="Start">Sorunun başladığı an; önce ve sonra buna göre karşılaştırılır.</param>
/// <param name="Commit">Hatayı veren sürümün commit'i; bilinmiyorsa boş.</param>
public sealed record EvidenceSet(DateTime From, DateTime To, DateTime Start, string Project, string Service, string Pattern, string Title, string Commit, List<EvidencePart> Parts)
{
    public override string ToString() => string.Join("\n\n", Parts.Where(p => p.Text.Length > 0).Select(p => p.Text.TrimEnd()));
}

/// <summary>
/// Bir sorun için eldeki bütün verileri sabit kurallarla tek metinde toplar: loglar, istek, servisler arası çağrılar, sunucular,
/// yoklamalar, uyarılar, deploy'lar, metrikler ve kaynak kod. Bir kaynağın okunamaması öbürlerini durdurmaz; eksik olan da yazılır.
/// </summary>
public sealed class Evidence(LogQueries logs, IncidentPacketBuilder packets, ClickHouse ch, MetaStore meta, HostStore hosts, Clocks clocks, Watches watches, CheckStore checks, CodeLinks links, CodeReader reader, Stacks stacks, Commits commits, ILogger<Evidence> log, IHttpContextAccessor http)
{
    private const int Around = 30;
    private readonly LogQueries _logs = logs;
    private readonly IncidentPacketBuilder _packets = packets;
    private readonly ClickHouse _ch = ch;
    private readonly MetaStore _meta = meta;
    private readonly HostStore _hosts = hosts;
    private readonly Clocks _clocks = clocks;
    private readonly Watches _watches = watches;
    private readonly CheckStore _checks = checks;
    private readonly CodeLinks _links = links;
    private readonly CodeReader _reader = reader;
    private readonly Stacks _stacks = stacks;
    private readonly Commits _commits = commits;
    private readonly ILogger<Evidence> _log = log;
    private readonly HttpContext _http = http.HttpContext!;

    private sealed record Focus(string Project, string Service, string Env, JsonElement? Sample, JsonElement? Pattern, string Trace, DateTime Start, bool Known);
    private sealed record Near(DateTime Before, DateTime From, DateTime To);

    public async Task<EvidenceSet> Collect(Subject s, CancellationToken ct, int budget = 14_000)
    {
        var now = DateTime.UtcNow;
        var f = await Find(s, now, ct);
        // Tek bir hata seçildiyse sayfadaki geniş aralığa değil, sorunun başladığı ana bakılır
        var (from, to) = f is null ? (s.From, s.To) : (f.Start.AddMinutes(-30), Min(now, f.Start.AddHours(2)));
        var (packet, data) = await _packets.Build(new(from, to, f is null ? s.Service : null, s.Env, null, Math.Clamp(budget / 4, 1200, 4000), s.Project), ct);
        DateTime start = Time(data, "from"), end = Time(data, "to");
        f ??= Top(data, s);
        var begins = f?.Start ?? start;
        var near = f is { Known: true } ? new Near(begins.AddMinutes(-190), begins.AddMinutes(-10), Min(now, begins.AddMinutes(20))) : new Near(Time(data, "baseFrom"), start, end);
        var place = f ?? new Focus(Project.Stored(s.Project ?? ""), s.Service ?? "", s.Env ?? "", null, null, "", begins, false);
        var commit = place.Sample is { } x ? await _stacks.Commit(x, ct) : "";
        var each = budget - budget / 4;
        var parts = new List<EvidencePart> { new("logs", data.GetProperty("patterns").GetArrayLength() > 0 || f is not null ? "found" : "none", packet + Error(f, each / 5)) };
        parts.AddRange(await Task.WhenAll(
            Part("trace", () => Trace(place, each / 6, ct)),
            Part("calls", () => Calls(place, near, each / 9, ct)),
            Part("servers", () => Servers(place, near, each / 7, ct)),
            Part("monitors", () => Monitors(place, near, each / 12, ct)),
            Part("alerts", () => Alerts(place, near, each / 14, ct)),
            Part("deploys", () => Deploys(place, begins, each / 9, ct)),
            Part("metrics", () => Metrics(place, near, each / 14, ct)),
            Part("code", () => Code(place, commit, begins, each / 3, ct))));
        return new(start, end, begins, place.Project, place.Service, place.Pattern is { } p ? Str(p, "pattern_id") : place.Sample is { } y ? Str(y, "pattern_id") : "", Title(place), commit, parts);
    }

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
    private static string Title(Focus f) => One(f.Pattern is { } p ? Str(p, "template") : f.Sample is { } x ? Str(x, "message") : "", 200);
    private static string At(DateTime t) => t.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    private static string N(double v) => v.ToString(Math.Abs(v) >= 100 ? "0" : "0.##", CultureInfo.InvariantCulture);
    private static string P(double v) => v.ToString("0%", CultureInfo.InvariantCulture);

    private async Task<EvidencePart> Part(string id, Func<Task<EvidencePart>> read)
    {
        try { return await read(); }
        catch (CodeException e) { return new(id, "failed", $"## Source code\nThe repository could not be read ({e.Message}).", e.Message); }
        catch (Exception e) when (e is ClickHouseException or HttpRequestException or JsonException)
        {
            _log.LogWarning("Evidence part {Part} could not be read: {Error}", id, e.Message.Split('\n')[0]);
            return new(id, "failed", $"## {id}\nThis data could not be read. Treat it as unknown, not as healthy.", "read");
        }
    }

    // ---- neye bakılıyor

    private async Task<Focus?> Find(Subject s, DateTime now, CancellationToken ct)
    {
        JsonElement? sample = null;
        string trace = "", project = Project.Stored(s.Project ?? ""), service = s.Service ?? "", env = s.Env ?? "";
        DateTime? at = null;
        if (!string.IsNullOrEmpty(s.Log))
        {
            if (!ulong.TryParse(s.Log, out var id) || await _logs.Get(id, ct) is not { } x) throw new KeyNotFoundException();
            sample = x;
        }
        else if (!string.IsNullOrEmpty(s.Trace))
        {
            var (rows, spans) = (await _logs.Trace(s.Trace, 500, ct), await _logs.Spans(s.Trace, 1000, ct));
            if (rows.Count == 0 && spans.Count == 0) throw new KeyNotFoundException();
            static bool Bad(JsonElement r) => Str(r, "level") is "error" or "fatal";
            sample = rows.Where(r => Str(r, "exception").Length > 0).Concat(rows.Where(Bad)).Select(r => (JsonElement?)r).FirstOrDefault();
            trace = s.Trace;
            if (sample is null)
            {
                // Hata en içteki adımda başlar, dışarıya doğru yayılır
                var step = spans.Where(x => Str(x, "status") == "error").OrderBy(x => Num(x, "duration_ms")).Concat(spans.OrderByDescending(x => Num(x, "duration_ms"))).Concat(rows).First();
                (project, service, env, at) = (Str(step, "project"), Str(step, "service"), Str(step, "env"), Time(step, "ts"));
            }
        }
        else if (!string.IsNullOrEmpty(s.Pattern))
        {
            if (!ulong.TryParse(s.Pattern, out var id)) throw new KeyNotFoundException();
            var own = string.IsNullOrEmpty(s.Project) ? null : project;
            sample = (await _logs.Samples(id, s.Service, now.AddDays(-14), now, 1, ct, own)).Concat(await _logs.Samples(id, s.Service, now.AddDays(-400), now, 1, ct, own)).Select(x => (JsonElement?)x).FirstOrDefault() ?? throw new KeyNotFoundException();
        }
        else return null;

        JsonElement? pattern = null;
        if (sample is { } e)
        {
            (project, service, env, at) = (Str(e, "project"), Str(e, "service"), Str(e, "env"), Time(e, "ts"));
            if (trace.Length == 0) trace = Str(e, "trace_id");
            if (ulong.TryParse(Str(e, "pattern_id"), out var id)) pattern = (await _logs.Pattern(id, ct)).Where(p => Str(p, "project") == project && Str(p, "service") == service).OrderByDescending(p => Str(p, "env") == env).Select(p => (JsonElement?)p).FirstOrDefault();
        }

        var first = pattern is { } q ? Time(q, "first_seen") : at!.Value;
        // Çok eski bir hatada başlangıcın ölçümleri silinmiştir; en son görüldüğü ana bakılır
        return new(project, service, env, sample, pattern, trace, first > now.AddDays(-14) && first <= at!.Value ? first : at!.Value, true);
    }

    /// <summary>Aralık incelenirken öne çıkan hata: paketin en şüphelisi.</summary>
    private static Focus? Top(JsonElement data, Subject s)
    {
        foreach (var x in data.GetProperty("patterns").EnumerateArray())
        {
            var p = x.GetProperty("pattern");
            var fresh = x.GetProperty("isNew").GetBoolean();
            var sample = x.GetProperty("sample") is { ValueKind: JsonValueKind.Object } o ? o : (JsonElement?)null;
            return new(Str(p, "project"), Str(p, "service"), Str(p, "env") is { Length: > 0 } e ? e : s.Env ?? "", sample, p, sample is { } y ? Str(y, "trace_id") : "", fresh ? Time(p, "first_seen") : Time(data, "from"), fresh);
        }

        return null;
    }

    private static string Error(Focus? f, int budget)
    {
        if (f?.Sample is not { } x) return "";
        var w = new PacketWriter(budget);
        w.Line("\n## The error in question, one sample in full");
        if (f.Pattern is { } p) w.Line($"pattern_id {Str(p, "pattern_id")}, first seen {T(Time(p, "first_seen"))}{(Str(p, "first_version").Length > 0 ? " in version " + Str(p, "first_version") : "")}, last seen {T(Time(p, "last_seen"))}, seen {Str(p, "total")} times in all");
        w.Line($"log id {Str(x, "id")} at {T(Time(x, "ts"))} [{Str(x, "level")}] {Svc(x)} env={Str(x, "env")} host={Str(x, "host")} version={Str(x, "version")} commit={Str(x, "commit")} trace={Str(x, "trace_id")}");
        w.Line("message: " + Cut(Str(x, "message"), 1500));
        if (Str(x, "exception") is { Length: > 0 } stack) w.Line("exception:\n" + Cut(stack, 5000));
        var attrs = x.GetProperty("attrs").EnumerateObject().Take(40).Select(a => $"  {a.Name} = {One(a.Value.GetString() ?? "", 200)}");
        foreach (var a in attrs) if (!w.Try(a)) break;
        return w.ToString();
    }

    private static string Cut(string s, int n) => s.Length <= n ? s : s[..n] + $"…(+{s.Length - n} chars)";

    // ---- istek ve çağrılar

    private async Task<EvidencePart> Trace(Focus f, int budget, CancellationToken ct)
    {
        if (f.Trace.Length == 0) return new("trace", "missing", "## The failing request\nThe error carries no trace id, so the path of the request is unknown.", "no_trace");
        var (spans, rows) = (await _logs.Spans(f.Trace, 1000, ct), await _logs.Trace(f.Trace, 200, ct));
        var w = new PacketWriter(budget);
        w.Line($"## The failing request (trace {f.Trace})");
        if (spans.Count > 0) { foreach (var l in SpanTree.Text(spans, 40).Split('\n')) if (!w.Try(l)) break; }
        else w.Line("(no spans; only log lines carry this trace id)");
        if (rows.Count > 1)
        {
            var t0 = Time(rows[0], "ts");
            w.Line("Its log lines (+ms, service, level, id, message):");
            var some = rows.Count <= 25 ? rows : rows.Where((x, i) => i < 5 || Str(x, "level") is "warn" or "error" or "fatal" || i >= rows.Count - 3).Take(25).ToList();
            foreach (var x in some) if (!w.Try($"+{(Time(x, "ts") - t0).TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture)} {Svc(x)} {Str(x, "level")} {Str(x, "id")} {One(Str(x, "message"), 200)}")) break;
        }

        return new("trace", spans.Count > 0 || rows.Count > 1 ? "found" : "none", w.ToString());
    }

    private async Task<EvidencePart> Calls(Focus f, Near n, int budget, CancellationToken ct)
    {
        const string Head = "## Calls between services (window vs before): who calls whom";
        var env = f.Env.Length > 0 ? f.Env : null;
        var (now, before) = (CallMap.Graph(_ch, _logs.Scope, env, n.From, n.To, 400, ct), CallMap.Graph(_ch, _logs.Scope, env, n.Before, n.From, 400, ct));
        var (nodes, edges, _) = await now;
        var old = (await before).Edges.ToDictionary(e => (e.From, e.To));
        if (edges.Count == 0 && old.Count == 0) return new("calls", "missing", Head + "\nNo traces come in, so calls between services are unknown.", "no_traces");
        var names = nodes.Concat((await before).Nodes).DistinctBy(x => x.Id).ToDictionary(x => x.Id, x => x.Kind == "service" ? $"{(x.Project.Length > 0 ? x.Project + "/" : "")}{x.Name}" : x.Kind == "hidden" ? "a service you may not see" : $"{x.Name} ({x.Kind}{(x.System.Length > 0 ? " " + x.System : "")})");
        var me = $"service|{f.Project}|{f.Service}";
        static double Share(MapEdge e) => e.Count == 0 ? 0 : (double)e.Errors / e.Count;
        double hoursNow = Math.Max(0.05, (n.To - n.From).TotalHours), hoursOld = Math.Max(0.05, (n.From - n.Before).TotalHours);
        // Servisin kendi çağrıları hep yazılır; başkalarınınki yalnızca bozulduysa
        bool Worse(MapEdge e) => old.GetValueOrDefault((e.From, e.To)) is var o && (Share(e) > 0.02 && Share(e) > 2 * (o is null ? 0 : Share(o)) || e.Q is { Length: 3 } q && o?.Q is { Length: 3 } p && q[1] > 100 && q[1] > 2 * p[1]);
        var w = new PacketWriter(budget);
        w.Line(Head);
        w.Line("from -> to: calls/h, errors, p95 ms");
        var any = false;
        foreach (var e in edges.Where(e => e.From == me || e.To == me || Worse(e)).OrderByDescending(Worse).ThenByDescending(e => e.From == me).ThenByDescending(e => e.Count).Take(25))
        {
            var o = old.GetValueOrDefault((e.From, e.To));
            any |= Worse(e);
            if (!w.Try($"- {names.GetValueOrDefault(e.From, e.From)} -> {names.GetValueOrDefault(e.To, e.To)}: {N(e.Count / hoursNow)}/h, {P(Share(e))} errors, p95 {(e.Q is { Length: 3 } q ? N(q[1]) : "?")} (before {(o is null ? "no calls" : $"{N(o.Count / hoursOld)}/h, {P(Share(o))} errors, p95 {(o.Q is { Length: 3 } p ? N(p[1]) : "?")}")}){(Worse(e) ? " WORSE" : "")}")) break;
        }

        foreach (var o in old.Values.Where(o => (o.From == me || o.To == me) && o.Count >= 10 && !edges.Any(e => e.From == o.From && e.To == o.To)).Take(5)) { any = true; w.Try($"- {names.GetValueOrDefault(o.From, o.From)} -> {names.GetValueOrDefault(o.To, o.To)}: STOPPED, no calls in the window ({N(o.Count / hoursOld)}/h before)"); }
        return new("calls", any ? "found" : "none", w.ToString());
    }

    // ---- sunucular

    private async Task<EvidencePart> Servers(Focus f, Near n, int budget, CancellationToken ct)
    {
        const string Head = "## Servers and containers";
        var a = new Dictionary<string, object> { ["from"] = n.From, ["to"] = n.To, ["p"] = f.Project, ["s"] = f.Service };
        var used = f.Service.Length == 0 ? [] : (await _ch.Query($"SELECT host, count() AS n FROM {_ch.Db}.logs WHERE ts >= {{from:DateTime64(9, 'UTC')}} AND ts < {{to:DateTime64(9, 'UTC')}} AND project = {{p:String}} AND service = {{s:String}} AND host != '' AND {_logs.Scope.Sql(a)} GROUP BY host ORDER BY n DESC LIMIT 10", a, ct)).Select(r => Str(r, "host")).ToList();
        if (f.Sample is { } x && Str(x, "host") is { Length: > 0 } h && !used.Contains(h)) used.Insert(0, h);
        var (all, boxes) = (await _hosts.Hosts(_logs.Scope, ct), await _hosts.Containers(_logs.Scope, null, n.Before, ct));
        // Paket yanlış saatleri zaten yazar; burada bu servisin makineleri, geç gönderdiği kesinleşenler de dahil
        var clocks = (await _clocks.Read(_logs.Scope, n.From, n.To, ct)).Where(c => c.Kind == "all" || used.Contains(c.Host) || c.Host.Length == 0 && c.Service == f.Service).Take(3).Select(c => "- CLOCK " + HostText.Clock(c)).ToList();
        if (all.Count == 0) return clocks.Count > 0 ? new("servers", "found", $"{Head}\n{string.Join('\n', clocks)}\nNo server sends its CPU, memory and disk, so the rest of their state is unknown.") : new("servers", "missing", Head + "\nNo server sends its CPU, memory and disk, so the state of the machines is unknown.", "no_agent");
        // Kapsayıcıdaki uygulama loguna makine adı olarak kapsayıcının kimliğini yazar
        var mine = boxes.Where(b => used.Any(u => b.HostName == u || b.Id.Length > 0 && u.StartsWith(b.Id, StringComparison.Ordinal)) || f.Service.Length > 0 && (b.Service == f.Service || b.Name == f.Service)).Take(4).ToList();
        var on = all.Where(m => used.Contains(m.Name) || mine.Any(b => b.Host == m.Name && b.Project == m.Project)).ToList();
        var guess = on.Count == 0;
        if (guess) on = all; // servisin makinesi bilinmiyor: yalnızca olağan dışı olanlar yazılır
        var odd = (await _hosts.Unusual(_logs.Scope, [.. on.Select(m => m.Name)], n.From.AddMinutes(-10), n.To, ct)).ToList();
        var w = new PacketWriter(budget);
        w.Line(Head + $" ({At(n.From)} .. {At(n.To)} UTC against {At(n.Before)} .. {At(n.From)})");
        if (guess) w.Line(f.Service.Length > 0 ? $"Which machine runs {f.Service} is not known; only machines with something unusual are listed." : "Only machines with something unusual are listed.");
        foreach (var c in clocks) w.Try(c);
        foreach (var o in odd) w.Try("- UNUSUAL " + HostText.Line(o));
        var rows = guess ? on.Where(m => !m.Up || odd.Any(o => o.Host == m.Name && o.Project == m.Project)).Take(3).ToList() : on.Take(3).ToList();
        foreach (var m in rows)
        {
            var c = (await _hosts.Series(_logs.Scope.Within(m.Project), m.Name, "", n.Before, n.To, ct)).Curves;
            var cpu = Told(Line(c, HostSql.Cpu), n, P);
            var share = Line(c, HostSql.MemoryShare);
            if (share.Count == 0 && m.MemoryLimit is > 0 and var limit) share = [.. Line(c, HostSql.Memory, "used").Select(v => (v.T, v.V / limit, v.High / limit))];
            w.Try($"- server {m.Name}: {(m.Up ? "up now" : $"DOWN, last heard from {At(m.Seen)}")}{(m.Uptime is { } up ? $", running for {N(up / 3600)} h" : "")}; CPU {cpu}; memory {Told(share, n, P)}{(m.Load is { } load ? $"; load {N(load)} on {N(m.Cores ?? 0)} cores now" : "")}{(m.Disks.Length > 0 ? "; disk now " + string.Join(", ", m.Disks.Take(3).Select(d => $"{d.Item} {P(d.Used)}")) : "")}");
        }

        foreach (var b in mine)
        {
            var c = (await _hosts.Series(_logs.Scope.Within(b.Project), b.Host, b.Name, n.Before, n.To, ct)).Curves;
            var memory = Line(c, HostSql.BoxMemory);
            var starts = Line(c, HostSql.BoxRestarts);
            w.Try($"- container {b.Name} on {b.Host} ({One(b.Image, 80)}): {b.State}{(b.Health.Length > 0 ? ", " + b.Health : "")}{(b.Uptime is { } up ? $", running for {N(up / 3600)} h" : "")}; CPU {Told(Line(c, HostSql.BoxCpu), n, v => N(v) + " cores")}; memory {(b.MemoryLimit is > 0 and var most ? Told([.. memory.Select(v => (v.T, v.V / most, v.High / most))], n, P) + $" of its {N(most / (1 << 20))} MB limit" : Told(memory, n, v => N(v / (1 << 20)) + " MB") + ", no limit")}{(starts.Count > 1 && starts[^1].High > starts[0].V ? $"; RESTARTED {N(starts[^1].High - starts[0].V)} times" : "")}");
        }

        if (odd.Count == 0) w.Try("Nothing unusual was found on these machines (disk, memory and CPU under 90%, no restart).");
        return new("servers", odd.Count + clocks.Count > 0 || rows.Any(m => !m.Up) ? "found" : "none", w.ToString());
    }

    private static List<(DateTime T, double V, double High)> Line(List<HostStore.Curve> all, string metric, string part = "") => all.Where(c => c.Metric == metric && c.Part == part).SelectMany(c => c.Points).Where(p => p[0] is not null && p[1] is not null).Select(p => (DateTimeOffset.FromUnixTimeMilliseconds((long)p[0]!.Value).UtcDateTime, p[1]!.Value, p[2] ?? p[1]!.Value)).OrderBy(p => p.UtcDateTime).ToList();
    private static string Told(List<(DateTime T, double V, double High)> l, Near n, Func<double, string> say)
    {
        var (old, now) = (l.Where(x => x.T < n.From).ToList(), l.Where(x => x.T >= n.From).ToList());
        if (now.Count == 0) return "unknown in the window";
        var top = now.MaxBy(x => x.High);
        return $"{(old.Count > 0 ? say(old.Average(x => x.V)) + " before, " : "")}{say(now.Average(x => x.V))} in the window, highest {say(top.High)} at {top.T:HH:mm}";
    }

    // ---- yoklamalar ve uyarılar

    private async Task<EvidencePart> Monitors(Focus f, Near n, int budget, CancellationToken ct)
    {
        const string Head = "## Uptime checks and scheduled jobs";
        await _watches.Fresh(30, ct);
        var all = _watches.All.Where(m => m.Enabled && _logs.Scope.Allows(m.Project, m.Service)).ToList();
        if (all.Count == 0) return new("monitors", "missing", Head + "\nNothing is monitored from outside.", "no_monitor");
        var ids = all.Select(m => m.Id).ToList();
        var (states, past) = (await _checks.States(all, ct), await _checks.Incidents(ids, n.Before, ct));
        var names = all.ToDictionary(m => m.Id);
        var hit = past.Where(i => i.Started <= n.To.AddMinutes(30) && (i.Ended is null || i.Ended >= n.From.AddMinutes(-30))).OrderByDescending(i => names[i.MonitorId].Service == f.Service).ThenBy(i => i.Started).ToList();
        var bad = states.Values.Where(s => s.Bad && !hit.Any(i => i.MonitorId == s.Id)).ToList();
        string About(string id) => names[id] is var m ? $"{m.Name} ({m.Kind}{(m.Service.Length > 0 ? ", service " + m.Service : "")})" : "";
        var w = new PacketWriter(budget);
        w.Line(Head);
        foreach (var i in hit.Take(12)) if (!w.Try($"- {About(i.MonitorId)}: failing from {T(i.Started)} to {(i.Ended is { } end ? T(end) : "now")}{(i.Problem.Length > 0 ? ", " + One(i.Problem, 160) : "")}")) break;
        foreach (var s in bad.Take(8)) if (!w.Try($"- {About(s.Id)}: {s.State} now{(s.Since is { } since ? ", since " + T(since) : "")}")) break;
        var fine = all.Count - hit.Select(i => i.MonitorId).Concat(bad.Select(s => s.Id)).Distinct().Count();
        w.Try($"{fine} of {all.Count} had no failure around that time.");
        return new("monitors", hit.Count + bad.Count > 0 ? "found" : "none", w.ToString());
    }

    private async Task<EvidencePart> Alerts(Focus f, Near n, int budget, CancellationToken ct)
    {
        const string Head = "## Alerts around that time";
        var a = new Dictionary<string, object> { ["from"] = n.From.AddMinutes(-30), ["to"] = n.To.AddMinutes(30) };
        var rows = await _ch.Query($"SELECT ts, status, project, service, data FROM {_ch.Db}.notices FINAL WHERE kind = 'alert' AND status IN ('firing', 'resolved') AND JSONExtractString(data, 'for') = '' AND ts >= {{from:DateTime64(3, 'UTC')}} AND ts < {{to:DateTime64(3, 'UTC')}} AND {_logs.Scope.Sql(a)} ORDER BY ts LIMIT 60", a, ct);
        var w = new PacketWriter(budget);
        w.Line(Head);
        foreach (var r in rows.OrderByDescending(r => Str(r, "service") == f.Service).Take(20).OrderBy(r => Time(r, "ts")))
        {
            var d = JsonSerializer.Deserialize<JsonElement>(Str(r, "data"));
            var value = Num(d, "threshold") > 0 ? $" {N(Num(d, "count"))} (limit {N(Num(d, "threshold"))})" : "";
            if (!w.Try($"- {T(Time(r, "ts"))} {Str(r, "status")}: {One(Str(d, "rule"), 120)} [{Str(d, "kind")}]{(Str(d, "service").Length > 0 ? " " + Svc(r) : "")}{(Str(d, "host").Length > 0 ? " on " + Str(d, "host") : "")}{(Str(d, "metric").Length > 0 ? " " + Str(d, "metric") : "")}{value}")) break;
        }

        if (rows.Count == 0) w.Line("(none)");
        return new("alerts", rows.Any(r => Str(r, "status") == "firing") ? "found" : "none", w.ToString());
    }

    // ---- deploy ve metrik

    private async Task<EvidencePart> Deploys(Focus f, DateTime start, int budget, CancellationToken ct)
    {
        const string Head = "## Deploys before the problem";
        var all = (await _logs.Deploys(start.AddDays(-14), start.AddMinutes(30), null, ct)).Where(d => f.Service.Length == 0 || d.Project == f.Project && d.Service == f.Service || d.Time > start.AddHours(-6)).ToList();
        if (all.Count == 0) return new("deploys", "none", Head + "\nNo deploy was seen in the 14 days before it (deploys are known from the version in the log lines or from a deploy hook).");
        var w = new PacketWriter(budget);
        w.Line(Head);
        foreach (var d in all.OrderByDescending(d => d.Project == f.Project && d.Service == f.Service).ThenByDescending(d => d.Time).Take(6))
        {
            var ago = start - d.Time;
            if (!w.Try($"- {T(d.Time)} {(d.Project.Length > 0 ? d.Project + "/" : "")}{d.Service} {d.Env} {d.PreviousVersion} -> {d.Version}{(d.Commit.Length > 0 ? " commit " + d.Commit : "")}, {(ago < TimeSpan.Zero ? $"{N(-ago.TotalMinutes)} min AFTER the start" : ago.TotalHours < 2 ? $"{N(ago.TotalMinutes)} min before the start" : $"{N(ago.TotalHours)} h before the start")}")) break;
            if (d.Project == f.Project && d.Service == f.Service) foreach (var c in (await _commits.Between(d, ct)).Take(10)) if (!w.Try($"    commit {c.Sha[..Math.Min(12, c.Sha.Length)]} {c.Author}: {One(c.Message, 120)} [{string.Join(", ", c.Files.Take(4))}{(c.Files.Length > 4 ? $" +{c.Files.Length - 4}" : "")}]")) break;
        }

        return new("deploys", all.Any(d => (start - d.Time).Duration() < TimeSpan.FromHours(24)) ? "found" : "none", w.ToString());
    }

    private async Task<EvidencePart> Metrics(Focus f, Near n, int budget, CancellationToken ct)
    {
        const string Head = "## Metrics of the application that changed (average per point; counters per minute)";
        if (f.Service.Length == 0) return new("metrics", "none", "");
        var mine = _logs.Within(Project.Shown(f.Project));
        var names = (await mine.MetricNames(n.From, n.To, ct)).Where(m => Str(m, "service") == f.Service && !Str(m, "name").StartsWith("system.", StringComparison.Ordinal) && !Str(m, "name").StartsWith("container.", StringComparison.Ordinal)).Select(m => (Name: Str(m, "name"), Unit: Str(m, "unit"))).Take(36).ToList();
        if (names.Count == 0) return new("metrics", "missing", "## Metrics of the application\nThe application sends no metrics of its own.", "no_metrics");
        var found = new List<(string Text, double Change)>();
        foreach (var some in names.Chunk(6))
            foreach (var (m, line) in await Task.WhenAll(some.Select(async m => (m, await mine.Metric(m.Name, f.Service, n.Before, n.To, ct)))))
            {
                var (old, now) = (line.Where(p => Time(p, "t") < n.From).Select(p => Num(p, "value")).ToList(), line.Where(p => Time(p, "t") >= n.From).Select(p => Num(p, "value")).ToList());
                if (old.Count < 3 || now.Count == 0) continue;
                double b = old.Average(), c = now.Average(), base_ = Math.Max(Math.Abs(b), Math.Abs(old.Max()) / 10);
                var change = Math.Abs(c - b) / Math.Max(base_, 1e-9);
                // Kendi olağan oynaması içinde kalan değişiklik yazılmaz
                if (change >= 0.5 && (c > old.Max() || c < old.Min() || change >= 2)) found.Add(($"- {m.Name}{(m.Unit.Length > 0 ? $" ({m.Unit})" : "")}: {N(b)} before, {N(c)} in the window, highest {N(now.Max())}", change));
            }

        var w = new PacketWriter(budget);
        w.Line(Head);
        foreach (var x in found.OrderByDescending(x => x.Change).Take(12)) if (!w.Try(x.Text)) break;
        if (found.Count == 0) w.Line($"(none of {names.Count} changed noticeably)");
        return new("metrics", found.Count > 0 ? "found" : "none", w.ToString());
    }

    // ---- kod

    /// <summary>Bu kişinin AI aracılığıyla okuyabileceği depo; okunamıyorsa nedeni.</summary>
    public async Task<(Repo? Repo, string Why)> CodeOf(string project, string service, CancellationToken ct)
    {
        var who = _http.Actor();
        if (!who.Can(Perm.Ai) || !who.Scope(Perm.Ai).Allows(project, service) || !_logs.Scope.Allows(project, service)) return (null, "code_scope");
        var r = CodeLinks.For(await _links.All(ct), project, service);
        return r is null || !CodeReader.Supports(r.Kind) ? (null, "code_no_repo") : r.Ai ? (r, "") : (null, "code_off");
    }

    private async Task<EvidencePart> Code(Focus f, string commit, DateTime start, int budget, CancellationToken ct)
    {
        const string Head = "## Source code";
        if (f.Service.Length == 0) return new("code", "none", "");
        var (repo, why) = await CodeOf(f.Project, f.Service, ct);
        if (repo is null) return new("code", "missing", Head + (why == "code_off" ? "\nThe repository of this service is linked, but reading it with AI is switched off." : "\nNo repository is linked to this service, so its code cannot be read."), why);
        var frames = f.Sample is { } x && Str(x, "exception").Length > 0 ? (await _stacks.Read(x, ct, [])).Frames.Where(q => q.Own && q.File.Length > 0 && q.Line > 0).ToList() : [];
        if (frames.Count == 0 && (f.Sample ?? f.Pattern) is { } y && Str(y, "source_file").Length > 0) frames = [new("", Str(y, "source_file"), (int)Num(y, "source_line"), 0, Str(y, "source_function"), true)];
        var (_, branch) = await _reader.About(repo, ct);
        var w = new PacketWriter(budget);
        w.Line($"{Head} (repository of {f.Service}, {(commit.Length > 0 ? $"running commit {commit}" : "the running commit is unknown")}, branch {branch})");
        if (frames.Count == 0) { w.Line("The error does not say where in the code it happened. Use find_code_files and read_code to look."); return new("code", "found", w.ToString()); }
        var read = new List<(string Path, string At)>();
        foreach (var g in frames.GroupBy(q => q.File).Take(4))
        {
            var (file, near) = await _reader.Find(repo, g.Key, commit, ct);
            if (file is null) { w.Try(near.Count > 0 ? $"\n{g.Key}: several files have this name, which one is meant is not known: {string.Join(", ", near)}" : $"\n{g.Key}: not found in the repository"); continue; }
            read.Add((file.Path, file.At));
            w.Try($"\n### {file.Path} at {(file.Running ? "the running commit" : $"{file.At}, NOT necessarily the running version, so line numbers may be off")}; the stack names line {string.Join(", ", g.Select(q => q.Line).Distinct().Take(4))}{(g.First().Function.Length > 0 ? $" in {g.First().Function}" : "")}");
            w.Try(Lines(file.Text, g.Select(q => q.Line).Distinct().Take(4), read.Count == 1 ? Around : Around / 2));
        }

        if (read.Count == 0) return new("code", "failed", w.ToString(), "code_not_found");
        await Changes(repo, f, frames, read[0], start, w, ct);
        return new("code", "found", w.ToString());
    }

    /// <summary>Hatadan önce bu dosyalara dokunan commit'lerin farkı.</summary>
    private async Task Changes(Repo repo, Focus f, List<Frame> frames, (string Path, string At) file, DateTime start, PacketWriter w, CancellationToken ct)
    {
        var shas = new List<string>();
        var deploy = (await _logs.Deploys(start.AddDays(-14), start.AddMinutes(30), f.Service, ct)).FirstOrDefault(d => d.Project == f.Project);
        if (deploy is not null) shas.AddRange((await _commits.Suspects(deploy, frames, ct)).Take(2).Select(s => s.Sha));
        try
        {
            // Deploy haberi bağlı değilse dosyanın kendi geçmişine bakılır
            var past = await _reader.History(repo, file.Path, file.At, 5, ct);
            if (past.Count > 0) w.Try($"\nLast commits that changed {file.Path}:\n" + string.Join('\n', past.Select(c => $"- {c.Sha[..Math.Min(12, c.Sha.Length)]} {T(c.At)} {c.Author}: {One(c.Message, 120)}")));
            shas.AddRange(past.Where(c => c.At < start.AddHours(1) && c.At > start.AddDays(-14)).Take(1).Select(c => c.Sha));
            foreach (var sha in shas.Distinct().Take(2))
            {
                var c = await _reader.Commit(repo, sha, ct);
                w.Try($"\n### What commit {c.Sha[..Math.Min(12, c.Sha.Length)]} changed ({T(c.At)}, {c.Author}: {One(c.Message, 160)}), {c.Files.Count + c.More} files");
                foreach (var x in c.Files.OrderByDescending(x => x.Path == file.Path).ThenByDescending(x => frames.Any(q => q.File.Replace('\\', '/').EndsWith("/" + x.Path.Split('/')[^1], StringComparison.OrdinalIgnoreCase))).Take(4)) w.Try($"--- {x.Path}\n{First(x.Diff, 90)}");
            }
        }
        catch (CodeException e) { w.Try($"(the history could not be read: {e.Message})"); }
    }

    internal static string First(string s, int lines) => s.Split('\n') is { } l && l.Length > lines ? string.Join('\n', l.Take(lines)) + $"\n(+{l.Length - lines} lines)" : s;

    /// <summary>Verilen satırların çevresi, numaralı. "&gt;" stack'in gösterdiği satırdır.</summary>
    internal static string Lines(string text, IEnumerable<int> at, int around)
    {
        var all = text.Split('\n');
        var marks = at.Where(l => l >= 1 && l <= all.Length).ToHashSet();
        if (marks.Count == 0) return "(the file has no such line; it is another version)";
        var sb = new StringBuilder();
        var last = 0;
        for (var i = 1; i <= all.Length; i++)
        {
            if (!marks.Any(m => Math.Abs(m - i) <= around)) continue;
            if (last > 0 && i > last + 1) sb.Append("   ...\n");
            sb.Append(Row(i, all[i - 1], marks.Contains(i)));
            last = i;
        }

        return sb.ToString().TrimEnd('\n');
    }

    internal static string Row(int n, string line, bool mark = false) => $"{(mark ? '>' : ' ')}{n}| {(line.Length > 400 ? line[..400] + "…" : line)}\n";
}
