using System.Collections.Concurrent;
using System.Text.Json;
using LogServer.Access;
using LogServer.Query;
using LogServer.Storage;

namespace LogServer.Alerts;

/// <summary>Saat dilimleri. Bilinmeyen ad açıkça reddedilir; sessizce UTC sayılsa bakım saatleri kayardı.</summary>
public static class Zones
{
    public static TimeZoneInfo Find(string? id)
    {
        if (string.IsNullOrEmpty(id) || id == "UTC") return TimeZoneInfo.Utc;
        return id.Length <= 60 && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var z) ? z : throw new ArgumentException("notify_zone");
    }

    public static DateTime Local(DateTime utc, string id) => TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Find(id));
    /// <summary>Yerel saat UTC'ye; yaz saatine geçişte atlanan saat bir saat ileri alınır.</summary>
    /// <param name="first">Kış saatine geçişte iki kez yaşanan saatin ilki; false: ikincisi.</param>
    public static DateTime Utc(DateTime local, TimeZoneInfo z, bool first = false)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (first && z.IsAmbiguousTime(local)) return DateTime.SpecifyKind(local - z.GetAmbiguousTimeOffsets(local).Max(), DateTimeKind.Utc);
        return TimeZoneInfo.ConvertTimeToUtc(z.IsInvalidTime(local) ? local.AddHours(1) : local, z);
    }
}

/// <summary>Bakım zamanı: seçilen kuralların ya da servislerin uyarıları kaydedilir ama gönderilmez.</summary>
/// <param name="Rules">Boşsa bütün kurallar.</param>
/// <param name="Project">null: bütün projeler.</param>
/// <param name="Services">Boşsa projenin bütün servisleri; "odeme-*" gibi ön ek olabilir.</param>
/// <param name="Weekly">false: From ile To arası bir kez. true: Days günlerinde Start dakikasından başlayıp Minutes sürer.</param>
/// <param name="Days">0 pazar, 6 cumartesi.</param>
public sealed record Silence(string Id, string Name, bool Enabled, string[] Rules, string? Project, string[] Services, bool Weekly, DateTime? From, DateTime? To, int[] Days, int Start, int Minutes, string Zone, string By = "")
{
    public bool Everywhere => Project is null && Services.Length == 0;
    public Scope Scope => Everywhere ? Scope.All : new([new(Project ?? "*", Services)]);

    /// <summary>Şu an sürüyorsa bitiş zamanı.</summary>
    public DateTime? Until(DateTime now)
    {
        if (!Enabled) return null;
        if (!Weekly) return From <= now && now < To ? To : null;
        TimeZoneInfo z;
        try { z = Zones.Find(Zone); } catch (ArgumentException) { return null; }
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(now, DateTimeKind.Utc), z);
        for (var back = 0; back <= 1; back++) // gece yarısını aşan bakım dünden başlamış olabilir
        {
            var day = local.Date.AddDays(-back);
            if (!Days.Contains((int)day.DayOfWeek)) continue;
            // UTC'de karşılaştırılır: saat geri alınınca yerel saat aynı aralığa iki kez girer ve arada bakım bitmiş görünürdü
            var start = day.AddMinutes(Start);
            var begin = Zones.Utc(start, z, first: true);
            // Başlangıcı saat değişiminde atlandıysa bakım kısalmasın
            var end = z.IsInvalidTime(start) ? begin.AddMinutes(Minutes) : Zones.Utc(start.AddMinutes(Minutes), z);
            if (begin <= now && now < end) return end;
        }

        return null;
    }

    public bool Covers(Rule r, NoticeData d) => (Rules.Length == 0 || Rules.Contains(r.Id)) && (Everywhere || r.Kind != "system" && Scope.Allows(d.Project, d.Service));
}

/// <summary>Üstlenilmeyi bekleyen bildirim. Süresi dolunca ikinci kanallara gider.</summary>
public sealed record Waiting(Notice Notice, DateTime Due, string[] Channels, int Minutes);

/// <param name="At">Üstlenildiği zaman; boşsa henüz üstlenilmedi.</param>
/// <param name="Escalated">İkinci bildirimin gittiği kanalların adları.</param>
public sealed record NoticeState(string By = "", DateTime? At = null, string[]? Escalated = null, DateTime? EscalatedAt = null);

/// <summary>Nöbet: bakım zamanları, üstlenme ve üstlenilmeyen uyarının ikinci kanala taşınması.</summary>
public sealed class Duty(MetaStore meta, ClickHouse ch, Notices notices, Sender sender, ILogger<Duty> log)
{
    private readonly MetaStore _meta = meta;
    private readonly ClickHouse _ch = ch;
    private readonly Notices _notices = notices;
    private readonly Sender _sender = sender;
    private readonly ILogger<Duty> _log = log;
    private IReadOnlyList<Silence> _silences = [];
    // Veritabanı kapalıyken doğan uyarılar burada bekler; açılınca ortak kayda geçer
    private readonly ConcurrentDictionary<string, Waiting> _local = new();
    private readonly ConcurrentDictionary<string, string[]> _raised = new();

    private static bool Down(Exception e) => e is ClickHouseException or HttpRequestException or TaskCanceledException;

    /// <summary>Veritabanı kapalıysa son bilinen liste.</summary>
    public async Task<IReadOnlyList<Silence>> Silences(CancellationToken ct = default)
    {
        try { _silences = [.. (await _meta.List("silence", ct)).Select(x => x.Value.Deserialize<Silence>()!)]; }
        catch (Exception e) when (Down(e) && !ct.IsCancellationRequested) { /* eldeki liste */ }
        return _silences;
    }

    public async Task<Silence?> Silent(Rule r, NoticeData d) { var now = DateTime.UtcNow; return (await Silences()).FirstOrDefault(s => s.Until(now) is not null && s.Covers(r, d)); }

    /// <summary>Bildirimi kaydeder, bakımda değilse yollar ve üstlenme süresini başlatır. Bakımda kaldıysa true döner.</summary>
    public async Task<bool> Tell(Rule r, Notice n)
    {
        var quiet = (await Silent(r, n.Data))?.Name;
        // Açılışı gönderilmiş uyarının kapanışı bakımda da gider, yoksa karşı tarafta sonsuza dek açık kalır; açılışı gönderilmemiş olanınki hiç gitmez
        var to = r.Channels;
        if (n.Status == "resolved")
        {
            (var id, quiet) = await Opening(n);
            // İkinci kanala taşınmış uyarının kapanışı oraya da gider
            if (_raised.TryRemove(Same(n), out var raised) || id.Length > 0 && await Raised(id) && (raised = r.Escalate?.Channels) is not null) to = [.. to.Union(raised)];
        }

        var wait = quiet is null && n.Status != "resolved" && r.Escalate is { } e && _meta.Channels.Any(c => c.Enabled && e.Channels.Contains(c.Id)) ? e : null;
        n = n with { Data = n.Data with { Silenced = quiet ?? "", AckWithin = wait?.Minutes ?? 0, Channels = quiet is null ? n.Data.Channels : [] } };
        await _notices.Add(n);
        if (quiet is null) _sender.Send(Linked(Sender.Render(n, _meta.General), n), to);
        if (n.Status == "resolved") await Settle(n);
        else if (wait is not null) await Keep(new(n, DateTime.UtcNow.AddMinutes(wait.Minutes), wait.Channels, wait.Minutes));
        return quiet is not null;
    }

    private static string Same(Notice n) => $"{n.RuleId}|{n.Data.Problem}|{n.Data.Host}";

    private async Task<bool> Raised(string id)
    {
        try { return (await State(id, default)).Escalated is { Length: > 0 }; }
        catch (Exception e) when (Down(e)) { return false; }
    }

    /// <summary>Kapanan uyarının açılışı ve gönderilmediyse nedeni olan bakım.</summary>
    private async Task<(string Id, string? Quiet)> Opening(Notice n)
    {
        try
        {
            // Veritabanı kapalıyken doğan açılış hâlâ bellekte olabilir
            await _notices.Flush();
            var r = await _ch.Query($"SELECT argMax(id, ts) AS i, argMax(data, ts) AS d FROM {_ch.Db}.notices WHERE rule = {{r:String}} AND status = 'firing' AND JSONExtractString(data, 'problem') = {{p:String}} AND JSONExtractString(data, 'host') = {{h:String}}", new Dictionary<string, object> { ["r"] = n.RuleId, ["p"] = n.Data.Problem, ["h"] = n.Data.Host }, default);
            return r.Count > 0 && LogQueries.Str(r[0], "d") is { Length: > 0 } d ? (LogQueries.Str(r[0], "i"), Notices.Read(d).Silenced is { Length: > 0 } q ? q : null) : ("", null);
        }
        catch (Exception e) when (Down(e)) { return ("", null); }
    }

    private async Task Keep(Waiting w)
    {
        _local[w.Notice.Id] = w;
        try { await _meta.Put("escalate", w.Notice.Id, JsonSerializer.Serialize(w)); _local.TryRemove(w.Notice.Id, out _); }
        catch (Exception e) when (Down(e)) { /* Local() yeniden dener */ }
    }

    /// <summary>Düzelen uyarı artık beklemez.</summary>
    private async Task Settle(Notice n)
    {
        bool Mine(Waiting w) => w.Notice.Status == "firing" && Same(w.Notice) == Same(n);
        foreach (var (id, w) in _local) if (Mine(w)) _local.TryRemove(id, out _);
        try { foreach (var (id, v) in await _meta.List("escalate")) if (Mine(v.Deserialize<Waiting>()!)) await _meta.Put("escalate", id, "{}", deleted: true); }
        catch (Exception e) when (Down(e)) { _log.LogWarning("A settled alert could not be removed from the waiting list: {Error}", e.Message.Split('\n')[0]); }
    }

    /// <summary>Her sunucuda çalışır: yazılamamış bekleyenleri yazar; veritabanı hâlâ kapalıysa süresi dolanı kendisi taşır.</summary>
    public async Task Local()
    {
        foreach (var (id, w) in _local)
        {
            await Keep(w);
            if (_local.ContainsKey(id) && w.Due <= DateTime.UtcNow && _local.TryRemove(id, out _)) { Escalate(w); _raised[Same(w.Notice)] = w.Channels; }
        }
    }

    /// <summary>Kirayı alan sunucuda çalışır.</summary>
    public async Task Due(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        foreach (var (id, v) in await _meta.List("escalate", ct))
        {
            var w = v.Deserialize<Waiting>()!;
            if (w.Due > now) continue;
            var rule = _meta.Rules.FirstOrDefault(r => r.Id == w.Notice.RuleId && r.Enabled);
            var state = await State(id, ct);
            if (rule is not null && !rule.Muted && state.At is null && await Silent(rule, w.Notice.Data) is not null) continue; // bakım bitince bakılır
            // Önce silinir: silinemezse gönderilmez, böylece aynı uyarı her turda yeniden gitmez
            await _meta.Put("escalate", id, "{}", ct, deleted: true);
            // Yeniden okunur: bu arada üstlenildiyse hem gönderilmez hem üstlenme silinmez
            if (rule is null || rule.Muted || (state = await State(id, ct)).At is not null) continue;
            await _meta.Put("ack", id, JsonSerializer.Serialize(state with { Escalated = Escalate(w), EscalatedAt = now }), ct);
        }
    }

    private string[] Escalate(Waiting w)
    {
        var g = _meta.General;
        var o = Linked(Sender.Render(w.Notice, g), w.Notice);
        var head = L(g, $"Nobody has acknowledged this for {w.Minutes} minutes.", $"Bu uyarıyı {w.Minutes} dakikadır kimse üstlenmedi.", $"此告警已 {w.Minutes} 分钟无人确认。", $"Personne n’a pris en charge cette alerte depuis {w.Minutes} minutes.");
        _sender.Send(o with { Lines = [head, .. o.Lines] }, w.Channels);
        _log.LogInformation("Alert {Rule} was escalated", w.Notice.Data.Rule);
        return [.. _meta.Channels.Where(c => c.Enabled && w.Channels.Contains(c.Id)).Select(c => c.Name)];
    }

    /// <summary>Bakımda başlayıp bakım bittiğinde hâlâ süren eşik uyarılarını o zaman bildirir. Sunucu sorunlarını, bellekte tutan sunucunun kendisi yeniden söyler.</summary>
    public async Task AfterSilence(CancellationToken ct)
    {
        var rows = await _ch.Query($"SELECT rule, argMax(status, ts) AS s, argMax(data, ts) AS d FROM {_ch.Db}.notices WHERE rule != '' AND kind = 'alert' GROUP BY rule, {Notices.Part} HAVING s = 'firing' AND JSONExtractString(d, 'silenced') != ''", null, ct);
        foreach (var x in rows)
        {
            if (_meta.Rules.FirstOrDefault(r => r.Id == LogQueries.Str(x, "rule") && r.Enabled && !r.Muted) is not { } rule) continue;
            var d = Notices.Read(LogQueries.Str(x, "d"));
            if (d.Kind == "host" != (rule.Kind == "host")) continue; // kural sonradan başka türe çevrilmiş
            if (await Silent(rule, d) is not null) continue;
            await Tell(rule, new(Guid.NewGuid().ToString("N"), DateTime.UtcNow, rule.Id, "alert", "firing", d with { Silenced = "", Channels = [.. _meta.Channels.Where(c => c.Enabled && rule.Channels.Contains(c.Id)).Select(c => c.Name)] }));
        }
    }

    /// <summary>Bildirimlerin kendisi 90 günde silinir; durumları da onlarla gider.</summary>
    public async Task Sweep(CancellationToken ct)
    {
        foreach (var r in await _ch.Query($"SELECT key FROM {_ch.Db}.meta FINAL WHERE deleted = 0 AND kind = 'ack' AND updated < now() - INTERVAL 91 DAY LIMIT 1000", null, ct)) await _meta.Put("ack", LogQueries.Str(r, "key"), "{}", ct, deleted: true);
    }

    // ---- üstlenme
    private async Task<NoticeState> State(string id, CancellationToken ct) => await _meta.Get("ack", id, ct) is { } v ? v.Deserialize<NoticeState>()! : new();

    public async Task<Dictionary<string, NoticeState>> States(IReadOnlyCollection<string> ids, CancellationToken ct) =>
        ids.Count == 0 ? [] : (await _ch.Query($"SELECT key, value FROM {_ch.Db}.meta FINAL WHERE deleted = 0 AND kind = 'ack' AND key IN {{k:Array(String)}}", new Dictionary<string, object> { ["k"] = ids.ToList() }, ct)).ToDictionary(r => LogQueries.Str(r, "key"), r => JsonSerializer.Deserialize<NoticeState>(LogQueries.Str(r, "value"))!);

    public async Task<NoticeState> Acknowledge(string id, string by, CancellationToken ct)
    {
        var s = await State(id, ct);
        _local.TryRemove(id, out _);
        if (s.At is null) await _meta.Put("ack", id, JsonSerializer.Serialize(s = s with { By = by, At = DateTime.UtcNow }), ct);
        await _meta.Put("escalate", id, "{}", ct, deleted: true);
        return s;
    }

    private static string L(General g, string en, string tr, string zh, string fr) => g.Language switch { "tr" => tr, "zh" => zh, "fr" => fr, _ => en };

    /// <summary>Üstlenme beklenen bildirime imzalı bağlantı ekler. Bağlantı 7 gün geçerlidir.</summary>
    private Outgoing Linked(Outgoing o, Notice n)
    {
        var g = _meta.General;
        if (n.Data.AckWithin == 0 || g.PublicUrl.Length == 0) return o;
        return o with { Ack = $"{g.PublicUrl}/ack?t={Uri.EscapeDataString(_meta.Seal($"ack|{n.Id}|{DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds()}"))}", AckText = L(g, "Acknowledge", "Üstlen", "确认处理", "Prendre en charge") };
    }

    private string? Opened(string? t) => t is { Length: < 500 } && _meta.Unseal(t)?.Split('|') is ["ack", var id, var exp] && long.TryParse(exp, out var e) && e > DateTimeOffset.UtcNow.ToUnixTimeSeconds() ? id : null;

    /// <summary>Bağlantıyı açmak tek başına üstlenmez: posta süzgeçleri ve sohbet önizlemeleri bağlantıları kendiliğinden açar.</summary>
    private IResult Page(string title, string text, string? token)
    {
        static string H(string v) => System.Net.WebUtility.HtmlEncode(v);
        var g = _meta.General;
        var form = token is null ? g.PublicUrl.Length > 0 ? $"<a href=\"{H(g.PublicUrl)}/alerts\">{H(L(g, "Open the alerts", "Uyarıları aç", "打开告警页面", "Ouvrir les alertes"))}</a>" : "" : $"<form method=\"post\" action=\"/ack?t={H(Uri.EscapeDataString(token))}\"><button>{H(L(g, "Acknowledge", "Üstlen", "确认处理", "Prendre en charge"))}</button></form>";
        return Results.Content($$"""
            <!doctype html><html lang="{{(g.Language == "zh" ? "zh-Hans" : g.Language)}}"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta name="robots" content="noindex"><title>{{H(title)}}</title>
            <style>:root{color-scheme:light dark}body{margin:0;min-height:100vh;display:grid;place-items:center;font:16px/1.5 system-ui,sans-serif;background:light-dark(#f4f4f4,#171717);color:light-dark(#171717,#ededed)}main{box-sizing:border-box;width:min(460px,calc(100vw - 32px));padding:28px;border-radius:14px;background:light-dark(#fff,#222)}h1{font-size:19px;line-height:1.35;margin:0 0 8px;overflow-wrap:anywhere}p{margin:0 0 20px;color:light-dark(#555,#aaa)}button{font:inherit;font-weight:550;width:100%;padding:12px;border:0;border-radius:9px;background:#0e6a4c;color:#fff;cursor:pointer}a{color:light-dark(#0e6a4c,#5cc59c)}:focus-visible{outline:2px solid light-dark(#0e6a4c,#5cc59c);outline-offset:3px}</style></head>
            <body><main><h1>{{H(title)}}</h1><p>{{H(text)}}</p>{{form}}</main></body></html>
            """, "text/html; charset=utf-8");
    }

    public static void Map(WebApplication app)
    {
        app.MapPost("/api/notices/{id}/ack", async (HttpContext c, Duty d, Notices n, Activity log, string id, CancellationToken ct) =>
        {
            var x = await n.One(id, AlertEndpoints.Kinds(c.Actor()), c.Actor().Scope(Perm.Fixes), c.Actor().Id, ct) ?? throw new KeyNotFoundException();
            if (x.Status == "resolved") throw new ArgumentException("notify_ack_none");
            var s = await d.Acknowledge(id, c.Actor().Name, ct);
            await log.Add(c, "notice.ack", x.Data.Rule);
            return Results.Json(new { s.By, s.At });
        }).Need(Perm.Fixes);

        app.MapGet("/ack", async (Duty d, Notices n, string? t, CancellationToken ct) => await d.Link(n, null, t, null, ct));
        app.MapPost("/ack", async (HttpContext c, Duty d, Notices n, Activity log, string? t, CancellationToken ct) => await d.Link(n, log, t, Activity.Ip(c), ct));

        app.MapGet("/api/silences", async (HttpContext c, Duty d, MetaStore m, CancellationToken ct) =>
        {
            var now = DateTime.UtcNow;
            return Results.Json((await d.Silences(ct)).Where(s => Edits(c, m, s) || c.Actor().Scope(Perm.Logs).Covers(s.Scope)).OrderByDescending(s => s.Until(now) is not null).ThenBy(s => s.Name).Select(s => new { mine = Edits(c, m, s), s.Id, s.Name, s.Enabled, rules = s.Rules.Where(r => m.Rules.Any(x => x.Id == r)), project = s.Project is null ? null : Project.Shown(s.Project), s.Services, s.Weekly, s.From, s.To, s.Days, s.Start, s.Minutes, s.Zone, s.By, until = s.Until(now), over = !s.Weekly && s.To <= now }));
        }).Need(Perm.Logs);
        var g = app.MapGroup("/api/silences").Need(Perm.Alerts);
        g.MapPost("", async (HttpContext c, Duty d, MetaStore m, Activity log, SilenceRequest r, CancellationToken ct) => { var x = Build(c, m, Guid.NewGuid().ToString("N")[..12], r, null); if ((await d.Silences(ct)).Count >= 200) throw new ArgumentException("notify_too_many"); await d.Save(x, ct); await log.Add(c, "silence.create", x.Name); return Results.Json(new { x.Id }, statusCode: 201); });
        g.MapPut("/{id}", async (HttpContext c, Duty d, MetaStore m, Activity log, string id, SilenceRequest r, CancellationToken ct) => { var old = (await d.Silences(ct)).FirstOrDefault(s => s.Id == id && Edits(c, m, s)) ?? throw new KeyNotFoundException(); var x = Build(c, m, id, r, old); await d.Save(x, ct); await log.Add(c, "silence.update", x.Name, x.Enabled == old.Enabled ? "" : x.Enabled ? "enabled" : "disabled"); return Results.NoContent(); });
        g.MapDelete("/{id}", async (HttpContext c, Duty d, MetaStore m, Activity log, string id, CancellationToken ct) => { var x = (await d.Silences(ct)).FirstOrDefault(s => s.Id == id && Edits(c, m, s)) ?? throw new KeyNotFoundException(); await m.Put("silence", id, "{}", ct, deleted: true); await d.Silences(ct); await log.Add(c, "silence.delete", x.Name); return Results.NoContent(); });
    }

    private async Task<IResult> Link(Notices n, Activity? log, string? t, string? ip, CancellationToken ct)
    {
        var g = _meta.General;
        try
        {
            if (!_meta.Ready || Opened(t) is not { } id || await n.One(id, ["alert", "system"], Scope.All, null, ct) is not { } x) return Page(L(g, "This link no longer works", "Bu bağlantı artık geçerli değil", "此链接已失效", "Ce lien n’est plus valable"), L(g, "Links work for 7 days. You can still acknowledge the alert on the alerts page.", "Bağlantılar 7 gün geçerlidir. Uyarıyı uyarılar sayfasından yine de üstlenebilirsin.", "链接有效期为 7 天。您仍可在告警页面中确认。", "Les liens sont valables 7 jours. Vous pouvez toujours prendre en charge l’alerte depuis la page des alertes."), null);
            var title = Sender.Render(x, g).Title;
            var s = await State(id, ct);
            if (s.At is null && log is null) return Page(title, L(g, "Acknowledge it to tell the others that you are looking at it. It will not be sent on.", "Üstlenirsen diğerleri ilgilendiğini bilir ve uyarı başka kanala taşınmaz.", "确认后，其他人会知道您正在处理，告警不会再升级。", "Prenez-la en charge pour signaler que vous vous en occupez. Elle ne sera pas transmise plus loin."), t);
            if (s.At is null)
            {
                s = await Acknowledge(id, "", ct);
                await log!.Add("", "", ip!, "notice.ack", x.Data.Rule, "link", true);
            }

            return Page(title, s.By.Length > 0 ? L(g, $"{s.By} has acknowledged this alert.", $"Bu uyarıyı {s.By} üstlendi.", $"{s.By} 已确认此告警。", $"{s.By} a pris en charge cette alerte.") : L(g, "This alert is acknowledged.", "Bu uyarı üstlenildi.", "此告警已确认。", "Cette alerte est prise en charge."), null);
        }
        catch (Exception e) when (Down(e) && !ct.IsCancellationRequested) { return Page(L(g, "The database is not reachable", "Veritabanına ulaşılamıyor", "无法连接数据库", "La base de données est injoignable"), L(g, "Try the link again in a few minutes.", "Bağlantıyı birkaç dakika sonra yeniden dene.", "请几分钟后重试此链接。", "Réessayez dans quelques minutes."), null); }
    }

    private async Task Save(Silence s, CancellationToken ct) { await _meta.Put("silence", s.Id, JsonSerializer.Serialize(s), ct); await Silences(ct); }

    public sealed record SilenceRequest(string? Name, bool Enabled, string[]? Rules, string? Project, string[]? Services, bool Weekly, DateTime? From, DateTime? To, int[]? Days, int Start, int Minutes, string? Zone);

    /// <summary>Kural seçildiyse o kuralları, seçilmediyse susturduğu yerin tamamını yönetebilen değiştirebilir.</summary>
    private static bool Edits(HttpContext c, MetaStore m, Silence s) => c.Actor().Can(Perm.Alerts) && (s.Rules.Length > 0 ? m.Rules.Where(r => s.Rules.Contains(r.Id)).All(r => AlertEndpoints.Owns(c, r)) : c.Actor().Scope(Perm.Alerts).Covers(s.Scope) && (!s.Everywhere || c.Actor().Can(Perm.System)));

    private static Silence Build(HttpContext c, MetaStore m, string id, SilenceRequest r, Silence? old)
    {
        var name = AccessEndpoints.Required(AccessEndpoints.Text(r.Name, 100), "name_required");
        var rules = (r.Rules ?? []).Where(v => m.Rules.Any(x => x.Id == v)).Distinct().ToArray();
        if (r.Rules is { Length: > 0 } && rules.Length == 0) throw new ArgumentException("notify_rules");
        var project = string.IsNullOrEmpty(r.Project) ? null : Project.Stored(r.Project);
        if (project is not null && m.Projects.All(p => p.Id != project)) throw new ArgumentException("project_unknown");
        var services = (r.Services ?? []).Select(v => AccessEndpoints.Text(v, 200)).Where(v => v.Length > 0).Distinct().Take(100).ToArray();
        DateTime? from = r.Weekly ? null : r.From?.ToUniversalTime(), to = r.Weekly ? null : r.To?.ToUniversalTime();
        if (!r.Weekly && (from is null || to is null || to <= from || to > DateTime.UtcNow.AddDays(366) || to <= DateTime.UtcNow && to != old?.To)) throw new ArgumentException("notify_period");
        var days = r.Weekly ? (r.Days ?? []).Where(d => d is >= 0 and <= 6).Distinct().Order().ToArray() : [];
        if (r.Weekly && (days.Length == 0 || r.Start is < 0 or > 1439 || r.Minutes is < 5 or > 1440)) throw new ArgumentException("notify_week");
        Zones.Find(r.Zone);
        var x = new Silence(id, name, r.Enabled, rules, project, services, r.Weekly, from, to, days, r.Weekly ? r.Start : 0, r.Weekly ? r.Minutes : 0, r.Zone ?? "UTC", c.Actor().Name);
        return Edits(c, m, x) ? x : throw new ArgumentException("out_of_scope");
    }
}
