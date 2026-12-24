using System.Globalization;
using System.Text.Json;
using LogServer.Access;
using LogServer.Query;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Alerts;

/// <summary>Düzenli özet. Her zaman gönderim saatinden geriye tam bir gün ya da hafta anlatılır.</summary>
/// <param name="Day">Haftalıkta gün: 0 pazar, 6 cumartesi.</param>
/// <param name="Time">Gece yarısından dakika olarak gönderim saati.</param>
/// <param name="Language">Boşsa bildirimlerin genel dili.</param>
/// <param name="Since">Bundan önceki saatler geriye dönük gönderilmez.</param>
public sealed record Report(string Id, string Name, bool Enabled, bool Weekly, int Day, int Time, string Zone, string? Project, string[] Services, string Env, string[] Channels, string Language, DateTime Since)
{
    public Scope Scope => Project is null && Services.Length == 0 ? Scope.All : new([new(Project ?? "*", Services)]);

    /// <summary>Şu ana kadarki son gönderim saati.</summary>
    public DateTime Slot(DateTime now) => Slot(now, Zones.Find(Zone), 0);
    public DateTime Next(DateTime now) => Slot(now, Zones.Find(Zone), 1);

    internal DateTime Slot(DateTime now, TimeZoneInfo z, int ahead)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(now, DateTimeKind.Utc), z);
        var at = local.Date.AddMinutes(Time);
        if (at > local) at = at.AddDays(-1);
        if (Weekly) while ((int)at.DayOfWeek != Day) at = at.AddDays(-1);
        // Saat değişiminde atlanan saat ileri kayar; daha gelmemişse sıradaki sayılmaz, yoksa özet erken ve eksik giderdi
        if (Zones.Utc(at, z, first: true) > now) at = at.AddDays(Weekly ? -7 : -1);
        return Zones.Utc(at.AddDays(ahead * (Weekly ? 7 : 1)), z, first: true);
    }
}

public sealed record ReportRow(string Text, string Value, string Note = "", string Url = "");
/// <param name="Empty">Satır yoksa yazılan cümle.</param>
public sealed record ReportSection(string Title, ReportRow[] Rows, string Empty);
/// <param name="Change">Önceki döneme göre yüzde; karşılaştırma yoksa null.</param>
public sealed record ReportTotal(string Name, string Value, string Note);
public sealed record ReportContent(string Title, string Period, ReportTotal[] Totals, ReportSection[] Sections, string Url);

public sealed class Reports(MetaStore meta, ClickHouse ch, Issues issues, Sender sender, ILogger<Reports> log)
{
    private const int Shown = 5;
    private readonly MetaStore _meta = meta;
    private readonly ClickHouse _ch = ch;
    private readonly Issues _issues = issues;
    private readonly Sender _sender = sender;
    private readonly ILogger<Reports> _log = log;

    public async Task<List<Report>> All(CancellationToken ct)
    {
        // Silinmiş kanal raporda var gibi görünmesin
        var there = (await _meta.List("channel", ct)).Select(x => x.Key).ToHashSet();
        return [.. (await _meta.List("report", ct)).Select(x => x.Value.Deserialize<Report>()!).Select(r => r with { Channels = [.. r.Channels.Where(there.Contains)] }).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase)];
    }
    private sealed record Stat(DateTime Slot, DateTime Time, string Error = "");

    /// <summary>Kirayı alan sunucuda çalışır. Kapalı kalınan sürede kaçan özet 12 saate kadar sonradan gönderilir.</summary>
    public async Task Run(Func<Task<bool>> keep, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        Dictionary<string, Stat>? done = null;
        foreach (var r in (await All(ct)).Where(r => r.Enabled))
        {
            DateTime slot;
            try { slot = r.Slot(now); } catch (ArgumentException) { continue; } // saat dilimi bu sunucuda yok
            if (slot <= r.Since || now - slot > TimeSpan.FromHours(12)) continue;
            done ??= (await _meta.List("rpstat", ct)).ToDictionary(x => x.Key, x => x.Value.Deserialize<Stat>()!);
            if (done.TryGetValue(r.Id, out var s) && s.Slot >= slot) continue;
            if (!await keep()) return;
            var error = "";
            Outgoing? o = null;
            try { o = Message(r, await Build(r, slot, ct)); }
            catch (ClickHouseException e) when (e.TimedOut || e.OutOfMemory) { error = "too_heavy"; _log.LogWarning("Report {Report} was too heavy", r.Name); }
            // Önce yazılır: yarıda kalırsa özet eksik kalır ama iki kez gitmez
            await _meta.Put("rpstat", r.Id, JsonSerializer.Serialize(new Stat(slot, DateTime.UtcNow, error)), ct);
            if (o is not null) _sender.Send(o, r.Channels);
        }
    }

    private static string L(string language, string en, string tr, string zh, string fr) => language switch { "tr" => tr, "zh" => zh, "fr" => fr, _ => en };

    internal static string Count(double v, string language) => v.ToString("#,0", CultureInfo.InvariantCulture).Replace(",", language switch { "tr" => ".", "fr" => "\u202f", _ => "," });

    internal static string Change(double now, double before, string language)
    {
        if (before <= 0) return now <= 0 ? "" : L(language, "nothing in the period before", "önceki dönemde hiç yok", "上一周期没有", "rien sur la période précédente");
        var p = Math.Round((now - before) * 100 / before);
        if (p == 0) return L(language, "about the same as before", "öncekiyle aynı düzeyde", "与上一周期基本持平", "stable par rapport à la période précédente");
        var n = Count(Math.Abs(p), language);
        return p > 0 ? L(language, $"{n}% more than before", $"öncekinden %{n} fazla", $"比上一周期增加 {n}%", $"{n} % de plus qu’avant") : L(language, $"{n}% less than before", $"öncekinden %{n} az", $"比上一周期减少 {n}%", $"{n} % de moins qu’avant");
    }

    internal static string Took(double ms, string language) => ms >= 1000 ? (ms / 1000).ToString("0.##", CultureInfo.InvariantCulture) + L(language, " s", " sn", " 秒", " s") : ms.ToString("0", CultureInfo.InvariantCulture) + (language == "zh" ? " 毫秒" : " ms");

    public async Task<ReportContent> Build(Report r, DateTime to, CancellationToken ct)
    {
        var g = _meta.General;
        var lang = r.Language.Length > 0 ? r.Language : g.Language;
        var from = to.AddDays(r.Weekly ? -7 : -1);
        var before = from.AddDays(r.Weekly ? -7 : -1);
        var q = new LogQueries(_ch, r.Scope);
        var a = new Dictionary<string, object> { ["b"] = before, ["f"] = from, ["t"] = to };
        var where = $"minute >= toStartOfMinute({{b:DateTime64(3, 'UTC')}}) AND minute < {{t:DateTime64(3, 'UTC')}} AND {r.Scope.Sql(a)}";
        if (r.Env.Length > 0) { a["env"] = r.Env; where += " AND env = {env:String}"; }
        const string Now = "minute >= toStartOfMinute({f:DateTime64(3, 'UTC')})", Bad = "level IN ('error', 'fatal')";
        var totals = _ch.Query($"SELECT sumIf(count, {Now}) AS n, sumIf(count, NOT ({Now})) AS nb, sumIf(count, {Bad} AND {Now}) AS e, sumIf(count, {Bad} AND NOT ({Now})) AS eb FROM {_ch.Db}.pattern_minutes WHERE {where}", a, ct);
        var slow = _ch.Query($"SELECT project, service, sumIf(count, {Now}) AS n, toFloat64(quantilesTDigestMergeIf(0.5, 0.95, 0.99)(q, {Now})[2]) AS p, sumIf(count, NOT ({Now})) AS nb, toFloat64(quantilesTDigestMergeIf(0.5, 0.95, 0.99)(q, NOT ({Now}))[2]) AS pb FROM {_ch.Db}.durations WHERE {where} GROUP BY project, service HAVING n >= 10 ORDER BY p DESC LIMIT {Shown}", a, ct);
        var fresh = q.Patterns(from, to, before, from, null, r.Env, "error", 200, "change", ct);
        var often = q.Patterns(from, to, before, from, null, r.Env, "error", 50, "count", ct);
        var t = (await totals)[0];
        var (news, _) = await _issues.WithoutIgnored([.. (await fresh).Where(p => Num(p, "is_new") > 0)], ct);
        // Servisin geçmişi dönemden kısaysa hangi hatanın yeni olduğu bilinemez; "yeni hata yok" demek yanlış olurdu
        var young = news.Count == 0 && (await fresh).Any(p => Num(p, "no_history") > 0);
        var (most, _) = await _issues.WithoutIgnored(await often, ct);
        var many = _meta.Projects.Count > 1 && r.Project is null;
        string Place(JsonElement p) => (many ? Project.Shown(Str(p, "project")) + "/" : "") + Str(p, "service") + (Str(p, "env") is { Length: > 0 } e && r.Env.Length == 0 ? $" ({e})" : "");
        static string Text(JsonElement p) { var v = (Str(p, "exception_type") is { Length: > 0 } x && !Str(p, "template").Contains(x, StringComparison.Ordinal) ? x + ": " : "") + Str(p, "template").ReplaceLineEndings(" "); return v.Length > 200 ? v[..200] + "…" : v; }
        string Link(JsonElement p) => g.PublicUrl.Length == 0 ? "" : $"{g.PublicUrl}/patterns/{Str(p, "pattern_id")}?project={Uri.EscapeDataString(Project.Shown(Str(p, "project")))}";
        ReportRow[] sluggish = [.. (await slow).Select(s => new ReportRow(Place(s), Took(Num(s, "p"), lang), Num(s, "nb") >= 10 ? Change(Num(s, "p"), Num(s, "pb"), lang) : ""))];
        var zone = Zones.Find(r.Zone);
        string At(DateTime v) => TimeZoneInfo.ConvertTimeFromUtc(v, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        var newCount = young ? "–" : news.Count >= 200 ? "200+" : Count(news.Count, lang);
        return new(
            $"{(r.Weekly ? L(lang, "Weekly report", "Haftalık özet", "每周报告", "Rapport hebdomadaire") : L(lang, "Daily report", "Günlük özet", "每日报告", "Rapport quotidien"))}: {r.Name}",
            $"{At(from)} – {At(to)} ({(r.Zone.Length > 0 ? r.Zone : "UTC")})",
            [
                new(L(lang, "Log lines", "Log satırı", "日志行数", "Lignes de log"), Count(Num(t, "n"), lang), Change(Num(t, "n"), Num(t, "nb"), lang)),
                new(L(lang, "Errors", "Hata", "错误数", "Erreurs"), Count(Num(t, "e"), lang), Change(Num(t, "e"), Num(t, "eb"), lang)),
                new(L(lang, "New errors", "Yeni hata", "新错误", "Nouvelles erreurs"), newCount, news.Count > 0 ? L(lang, "never seen before", "daha önce hiç görülmedi", "此前从未出现", "jamais vues auparavant") : ""),
            ],
            [
                new(L(lang, "New errors", "Yeni hatalar", "新错误", "Nouvelles erreurs"), [.. news.OrderByDescending(p => Num(p, "count")).Take(Shown).Select(p => new ReportRow(Text(p), Count(Num(p, "count"), lang), Place(p), Link(p)))], young ? L(lang, "There is not enough history yet to tell which errors are new.", "Hangi hataların yeni olduğunu söyleyecek kadar geçmiş henüz yok.", "历史数据还不够，暂时无法判断哪些错误是新的。", "L’historique est encore trop court pour savoir quelles erreurs sont nouvelles.") : L(lang, "No new errors.", "Yeni hata yok.", "没有新错误。", "Aucune nouvelle erreur.")),
                new(L(lang, "Most frequent errors", "En sık hatalar", "最常见的错误", "Erreurs les plus fréquentes"), [.. most.Take(Shown).Select(p => new ReportRow(Text(p), Count(Num(p, "count"), lang), $"{Place(p)}{(Num(p, "is_new") > 0 ? "" : ", " + Change(Num(p, "count"), Num(p, "before"), lang)).TrimEnd(',', ' ')}", Link(p)))], L(lang, "No errors.", "Hata yok.", "没有错误。", "Aucune erreur.")),
                new(L(lang, "Slowest services (95th percentile)", "En yavaş servisler (yüzde 95'lik süre)", "最慢的服务（第 95 百分位）", "Services les plus lents (95e centile)"), sluggish, L(lang, "No durations were measured.", "Süre ölçülmedi.", "没有耗时数据。", "Aucune durée mesurée.")),
            ],
            g.PublicUrl.Length == 0 ? "" : $"{g.PublicUrl}/patterns?from={from:yyyy-MM-ddTHH:mm:ssZ}&to={to:yyyy-MM-ddTHH:mm:ssZ}{(r.Project is null ? "" : "&project=" + Uri.EscapeDataString(Project.Shown(r.Project)))}{(r.Services.Length == 1 && !r.Services[0].EndsWith('*') ? "&service=" + Uri.EscapeDataString(r.Services[0]) : "")}");
    }

    internal Outgoing Message(Report r, ReportContent c)
    {
        var lang = r.Language.Length > 0 ? r.Language : _meta.General.Language;
        return Message(r.Name, lang, c);
    }

    internal static Outgoing Message(string name, string lang, ReportContent c)
    {
        static string H(string v) => System.Net.WebUtility.HtmlEncode(v);
        var open = L(lang, $"Open in {Settings.Brand}", $"{Settings.Brand}'da aç", $"在 {Settings.Brand} 中打开", $"Ouvrir dans {Settings.Brand}");
        List<string> lines = [c.Period, .. c.Totals.Select(t => $"{t.Name}: {t.Value}{(t.Note.Length > 0 ? $" ({t.Note})" : "")}")];
        foreach (var s in c.Sections)
        {
            lines.Add("");
            lines.Add(s.Title + ":");
            if (s.Rows.Length == 0) lines.Add(s.Empty);
            foreach (var x in s.Rows) lines.Add($"• {x.Value} · {x.Text}{(x.Note.Length > 0 ? $" · {x.Note}" : "")}");
        }

        const string Dim = "color:#666;font-size:13px";
        var html = $"<div style=\"font:15px/1.5 -apple-system,Segoe UI,Roboto,sans-serif;color:#171717;max-width:680px\"><h2 style=\"font-size:19px;margin:0 0 4px\">{H(c.Title)}</h2><p style=\"margin:0 0 20px;{Dim}\">{H(c.Period)}</p><table role=\"presentation\" style=\"width:100%;border-collapse:collapse;margin:0 0 8px\"><tr>"
            + string.Concat(c.Totals.Select(t => $"<td style=\"width:33%;vertical-align:top;padding:12px 14px;background:#f4f4f4;border-right:6px solid #fff\"><div style=\"{Dim}\">{H(t.Name)}</div><div style=\"font-size:22px;font-weight:600\">{H(t.Value)}</div><div style=\"{Dim}\">{H(t.Note)}</div></td>")) + "</tr></table>"
            + string.Concat(c.Sections.Select(s => $"<h3 style=\"font-size:15px;margin:24px 0 6px\">{H(s.Title)}</h3>" + (s.Rows.Length == 0 ? $"<p style=\"margin:0;{Dim}\">{H(s.Empty)}</p>" : "<table style=\"width:100%;border-collapse:collapse\">" + string.Concat(s.Rows.Select(x => $"<tr><td style=\"padding:8px 12px 8px 0;border-top:1px solid #eee;word-break:break-word\">{(x.Url.Length > 0 ? $"<a href=\"{H(x.Url)}\" style=\"color:#0e6a4c;text-decoration:none\">{H(x.Text)}</a>" : H(x.Text))}<div style=\"{Dim}\">{H(x.Note)}</div></td><td style=\"padding:8px 0;border-top:1px solid #eee;text-align:right;vertical-align:top;white-space:nowrap;font-weight:600\">{H(x.Value)}</td></tr>")) + "</table>")))
            + (c.Url.Length > 0 ? $"<p style=\"margin:24px 0 0\"><a href=\"{H(c.Url)}\" style=\"color:#0e6a4c\">{H(open)}</a></p>" : "") + "</div>";
        return new($"[{Settings.Brand}] {c.Title}", [.. lines], c.Url, open, new(Guid.NewGuid().ToString("N"), DateTime.UtcNow, "", "report", "event", new(name, "report")), Html: html);
    }

    public sealed record ReportRequest(string? Name, bool Enabled, bool Weekly, int Day, int Time, string? Zone, string? Project, string[]? Services, string? Env, string[]? Channels, string? Language);

    private static bool Owns(HttpContext c, Report r) => c.Actor().Can(Perm.Alerts) && c.Actor().Scope(Perm.Alerts).Covers(r.Scope) && c.Actor().Scope(Perm.Logs).Covers(r.Scope);

    internal static Report Build(HttpContext c, MetaStore m, string id, ReportRequest r, Report? old, bool preview = false)
    {
        var name = AccessEndpoints.Text(r.Name, 100);
        if (!preview) AccessEndpoints.Required(name, "name_required");
        if (r.Day is < 0 or > 6 || r.Time is < 0 or > 1439) throw new ArgumentException("notify_time");
        Zones.Find(r.Zone);
        if (r.Language is not (null or "" or "en" or "tr" or "zh" or "fr")) throw new ArgumentException("notify_language");
        var project = string.IsNullOrEmpty(r.Project) ? null : Project.Stored(r.Project);
        if (project is not null && m.Projects.All(p => p.Id != project)) throw new ArgumentException("project_unknown");
        // PagerDuty olay açar; özet için uygun değildir
        var channels = AlertEndpoints.Usable(m, r.Channels, project).Where(v => m.Channels.Any(x => x.Id == v && x.Kind != "pagerduty")).ToArray();
        if (!preview && channels.Length == 0) throw new ArgumentException("notify_report_to");
        var services = (r.Services ?? []).Select(v => AccessEndpoints.Text(v, 200)).Where(v => v.Length > 0).Distinct().Take(100).ToArray();
        var x = new Report(id, name.Length > 0 ? name : "–", r.Enabled, r.Weekly, r.Weekly ? r.Day : 0, r.Time, r.Zone ?? "UTC", project, services, AccessEndpoints.Text(r.Env, 200), channels, r.Language ?? "", DateTime.UtcNow);
        // Saati değişmeyen düzenleme sıradaki gönderimi atlatmaz
        if (old is not null && old.Enabled && old.Weekly == x.Weekly && old.Day == x.Day && old.Time == x.Time && old.Zone == x.Zone) x = x with { Since = old.Since };
        return Owns(c, x) ? x : throw new ArgumentException("out_of_scope");
    }

    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/reports").Need(Perm.Alerts);
        g.MapGet("", async (HttpContext c, Reports x, MetaStore m, CancellationToken ct) =>
        {
            var last = (await m.List("rpstat", ct)).ToDictionary(v => v.Key, v => v.Value);
            var now = DateTime.UtcNow;
            DateTime? Next(Report r) { try { return r.Enabled ? r.Next(now) : null; } catch (ArgumentException) { return null; } }
            return Results.Json((await x.All(ct)).Where(r => Owns(c, r)).Select(r => new { r.Id, r.Name, r.Enabled, r.Weekly, r.Day, r.Time, r.Zone, project = r.Project is null ? null : Project.Shown(r.Project), r.Services, r.Env, r.Channels, r.Language, next = Next(r), last = last.TryGetValue(r.Id, out var s) ? new { time = s.GetProperty("Time"), error = s.GetProperty("Error") } : null }));
        });
        g.MapPost("", async (HttpContext c, Reports x, MetaStore m, Activity log, ReportRequest r, CancellationToken ct) => { var y = Build(c, m, Guid.NewGuid().ToString("N")[..12], r, null); if ((await x.All(ct)).Count >= 200) throw new ArgumentException("notify_too_many"); await m.Put("report", y.Id, JsonSerializer.Serialize(y), ct); await log.Add(c, "report.create", y.Name); return Results.Json(new { y.Id }, statusCode: 201); });
        g.MapPut("/{id}", async (HttpContext c, Reports x, MetaStore m, Activity log, string id, ReportRequest r, CancellationToken ct) => { var old = (await x.All(ct)).FirstOrDefault(v => v.Id == id && Owns(c, v)) ?? throw new KeyNotFoundException(); var y = Build(c, m, id, r, old); await m.Put("report", id, JsonSerializer.Serialize(y), ct); await log.Add(c, "report.update", y.Name, y.Enabled == old.Enabled ? "" : y.Enabled ? "enabled" : "disabled"); return Results.NoContent(); });
        g.MapDelete("/{id}", async (HttpContext c, Reports x, MetaStore m, Activity log, string id, CancellationToken ct) => { var old = (await x.All(ct)).FirstOrDefault(v => v.Id == id && Owns(c, v)) ?? throw new KeyNotFoundException(); await m.Put("report", id, "{}", ct, deleted: true); await m.Put("rpstat", id, "{}", ct, deleted: true); await log.Add(c, "report.delete", old.Name); return Results.NoContent(); });
        // Önizleme ve "şimdi gönder" şu ana kadarki bir günü ya da haftayı anlatır
        g.MapPost("/preview", async (HttpContext c, Reports x, MetaStore m, ReportRequest r, CancellationToken ct) => Results.Json(await x.Build(Build(c, m, "", r, null, preview: true), DateTime.UtcNow, ct)));
        g.MapPost("/{id}/send", async (HttpContext c, Reports x, Activity log, string id, CancellationToken ct) =>
        {
            var r = (await x.All(ct)).FirstOrDefault(v => v.Id == id && Owns(c, v)) ?? throw new KeyNotFoundException();
            var o = x.Message(r, await x.Build(r, DateTime.UtcNow, ct));
            await log.Add(c, "report.send", r.Name);
            var to = x._meta.Channels.Where(v => v.Enabled && r.Channels.Contains(v.Id)).ToList();
            var errors = await Task.WhenAll(to.Select(async v => (v.Name, Error: await x._sender.Try(v, o))));
            return Results.Json(new { sent = errors.Where(e => e.Error.Length == 0).Select(e => e.Name), failed = errors.Where(e => e.Error.Length > 0).Select(e => new { name = e.Name, error = e.Error }) });
        });
    }
}
