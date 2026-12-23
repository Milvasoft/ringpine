using System.Security.Cryptography;
using LogServer.Access;
using LogServer.Monitors;
using LogServer.Storage;

namespace LogServer.Status;

/// <summary>Durum sayfalarının yönetimi. Sayfayı ayar yetkisi olan kurar; olayları, sayfadaki yoklamaların hepsinde uyarı yetkisi olan yazar.</summary>
public static class StatusEndpoints
{
    public sealed record PartRequest(string? Key, string? Name, string? Monitor);
    public sealed record GroupRequest(string? Name, PartRequest[]? Parts);
    /// <param name="Password">null: değişmez, boş: kaldırılır.</param>
    public sealed record PageRequest(string? Name, string? Slug, string? Description, bool Published, string? Theme, string? Language, int Days, GroupRequest[]? Groups, string? Password, string? Host, bool Index, bool AutoIncidents, int AutoAfter, string? MailChannel);
    public sealed record IncidentRequest(string? Kind, string? Title, Affected[]? Affected, DateTime? From, DateTime? To, string? State, string? Text, bool Notify);
    public sealed record UpdateRequest(string? State, string? Text, bool Notify);
    public sealed record LogoRequest(string? Data);
    public sealed record RulesRequest(bool Enabled);
    private static readonly string[] States = ["investigating", "identified", "monitoring", "resolved"];

    public static void Map(WebApplication app)
    {
        var read = app.MapGroup("/api/status-pages").Need(Perm.Alerts);
        read.MapGet("", List);
        // Taslak da görülebilsin; dışarıya açık adresten verilmez
        read.MapGet("/{id}/preview", async (HttpContext c, StatusStore s, Watches w, StatusMail mail, string id, CancellationToken ct) =>
        {
            var p = await Page(c, s, w, id, ct);
            StatusSite.Head(c);
            if (await s.Get(p, ct) is not { } shot) throw new HttpRequestException("no state");
            var t = p.Language == "auto" ? StatusText.For(c.Request.Headers.AcceptLanguage.ToString()) : StatusText.Of(p.Language);
            return Results.Content(StatusHtml.Page(shot.View with { Logo = "" }, t, "/status/" + p.Slug, p.Theme, false, mail.Ready(p), false), "text/html; charset=utf-8");
        });
        read.MapPost("/{id}/incidents", async (HttpContext c, StatusStore s, Watches w, Activity log, string id, IncidentRequest r, CancellationToken ct) =>
        {
            var p = await Page(c, s, w, id, ct);
            var now = DateTime.UtcNow;
            var kind = r.Kind is "incident" or "maintenance" ? r.Kind : throw new ArgumentException("status_kind");
            var state = kind == "maintenance" ? "" : r.State is { } v && States.Contains(v) ? v : throw new ArgumentException("status_state");
            var x = Checked(p, new(NewId(), p.Id, kind, "", [], now, null, [new(NewId(), now, state, Words(r.Text), r.Notify, c.Actor().Name)]), r, now);
            if (state == "resolved") x = x with { To = x.To ?? now };
            if (!await Room(s, p, now, ct)) throw new ArgumentException("status_limit");
            await s.Save(x, ct);
            await log.Add(c, "statuspage.incident", x.Title, p.Name);
            return Results.Json(new { x.Id }, statusCode: 201);
        });
        read.MapPut("/{id}/incidents/{incident}", async (HttpContext c, StatusStore s, Watches w, Activity log, string id, string incident, IncidentRequest r, CancellationToken ct) =>
        {
            var x = await Change(c, s, w, id, incident, (p, old) => Checked(p, old, r, DateTime.UtcNow), ct);
            await log.Add(c, "statuspage.incident", x.Incident.Title, x.Page.Name);
            return Results.NoContent();
        });
        read.MapPost("/{id}/incidents/{incident}/updates", async (HttpContext c, StatusStore s, Watches w, Activity log, string id, string incident, UpdateRequest r, CancellationToken ct) =>
        {
            var x = await Change(c, s, w, id, incident, (_, old) =>
            {
                var now = DateTime.UtcNow;
                var state = old.Maintenance ? r.State == "done" ? "done" : "" : r.State is { } v && States.Contains(v) ? v : throw new ArgumentException("status_state");
                var text = Words(r.Text);
                if (text.Length == 0 && state.Length == 0) throw new ArgumentException("status_text");
                if (old.Updates.Length >= 100) throw new ArgumentException("status_updates");
                var next = old with { Updates = [.. old.Updates, new(NewId(), now, state, text, r.Notify, c.Actor().Name)] };
                if (old.Maintenance) return state == "done" ? next with { From = old.From < now ? old.From : now, To = old.To < now ? old.To : now } : next;
                return next with { To = state == "resolved" ? now : null };
            }, ct);
            await log.Add(c, "statuspage.update", x.Incident.Title, x.Page.Name);
            return Results.NoContent();
        });
        read.MapDelete("/{id}/incidents/{incident}", async (HttpContext c, StatusStore s, Watches w, Activity log, string id, string incident, CancellationToken ct) =>
        {
            var p = await Page(c, s, w, id, ct);
            var x = s.Incidents(p.Id).FirstOrDefault(i => i.Id == incident) ?? throw new KeyNotFoundException();
            await s.Forget(x, ct);
            await s.Delete(x, ct);
            await log.Add(c, "statuspage.incident_delete", x.Title, p.Name);
            return Results.NoContent();
        });

        var set = app.MapGroup("/api/status-pages").Need(Perm.Settings);
        set.MapPost("", async (HttpContext c, StatusStore s, Watches w, MetaStore m, Activity log, PageRequest r, CancellationToken ct) =>
        {
            await s.Load(ct);
            if (s.Pages.Count >= StatusStore.MaxPages) throw new ArgumentException("status_limit");
            var p = await Build(c, s, w, m, null, r, ct);
            await s.Save(p, ct);
            await log.Add(c, "statuspage.create", p.Name, "/status/" + p.Slug + (p.Published ? ", published" : ""));
            return Results.Json(new { p.Id }, statusCode: 201);
        });
        set.MapPut("/{id}", async (HttpContext c, StatusStore s, Watches w, MetaStore m, Activity log, string id, PageRequest r, CancellationToken ct) =>
        {
            var old = await Page(c, s, w, id, ct);
            var p = await Build(c, s, w, m, old, r, ct);
            await s.Save(p, ct);
            await log.Add(c, "statuspage.change", p.Name, p.Published == old.Published ? "" : p.Published ? "published" : "unpublished");
            return Results.NoContent();
        });
        set.MapDelete("/{id}", async (HttpContext c, StatusStore s, Watches w, Activity log, string id, CancellationToken ct) => { var p = await Page(c, s, w, id, ct); await s.Delete(p, ct); await log.Add(c, "statuspage.delete", p.Name); return Results.NoContent(); });
        set.MapPut("/{id}/logo", async (HttpContext c, StatusStore s, Watches w, Activity log, string id, LogoRequest r, CancellationToken ct) =>
        {
            var p = await Page(c, s, w, id, ct);
            if (r.Data is null || r.Data.Length > StatusStore.MaxLogo * 4 / 3 + 8) throw new ArgumentException("status_logo_size");
            byte[] b;
            try { b = Convert.FromBase64String(r.Data); } catch (FormatException) { throw new ArgumentException("status_logo_type"); }
            if (b.Length > StatusStore.MaxLogo) throw new ArgumentException("status_logo_size");
            if (StatusMath.ImageType(b) is null) throw new ArgumentException("status_logo_type");
            await s.SaveLogo(p.Id, b, ct);
            await s.Save(p with { LogoHash = Convert.ToHexStringLower(SHA256.HashData(b)) }, ct);
            await log.Add(c, "statuspage.logo", p.Name);
            return Results.NoContent();
        });
        set.MapDelete("/{id}/logo", async (HttpContext c, StatusStore s, Watches w, Activity log, string id, CancellationToken ct) => { var p = await Page(c, s, w, id, ct); await s.Save(p with { LogoHash = "" }, ct); await s.SaveLogo(p.Id, [], ct); await log.Add(c, "statuspage.logo", p.Name); return Results.NoContent(); });
        set.MapGet("/{id}/subscribers", async (HttpContext c, StatusStore s, Watches w, Protector protector, string id, CancellationToken ct) => { var p = await Page(c, s, w, id, ct); return Results.Json((await s.Subscribers(p.Id, ct)).Select(x => new { id = x.Key.Split(':')[1], email = protector.Reveal(x.Value.Email), x.Value.Language, x.Value.At }).OrderByDescending(x => x.At)); });
        set.MapDelete("/{id}/subscribers/{key}", async (HttpContext c, StatusStore s, Watches w, StatusMail mail, Activity log, string id, string key, CancellationToken ct) =>
        {
            var p = await Page(c, s, w, id, ct);
            if ((await s.Subscribers(p.Id, ct)).All(x => x.Key != p.Id + ":" + key)) throw new KeyNotFoundException();
            await mail.Remove(p.Id + ":" + key, ct);
            await log.Add(c, "statuspage.subscriber", p.Name);
            return Results.NoContent();
        });
        app.MapPut("/api/settings/status-pages", async (HttpContext c, StatusStore s, Activity log, RulesRequest r, CancellationToken ct) => { await s.Save(new StatusRules(r.Enabled), ct); await log.Add(c, "settings.status", r.Enabled ? "on" : "off"); return Results.NoContent(); }).Need(Perm.Settings);
    }

    private static string NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));

    /// <summary>Kişi, sayfadaki her yoklamada uyarı yetkisine sahip mi? Kapsamı sınırlı kişi başka projenin sayfasını görmez.</summary>
    internal static bool Allowed(Scope scope, StatusPage p, IEnumerable<Watch> all)
    {
        if (scope.Limits is null) return true;
        var known = all.ToDictionary(w => w.Id);
        return p.Parts.Any() && p.Parts.All(x => known.TryGetValue(x.Monitor, out var w) && scope.Allows(w.Project, w.Service));
    }

    private static async Task<StatusPage> Page(HttpContext c, StatusStore s, Watches w, string id, CancellationToken ct)
    {
        await s.Load(ct); await w.Fresh(5, ct);
        return s.ById(id) is { } p && Allowed(c.Actor().Scope(Perm.Alerts), p, w.All) || s.ById(id) is not null && c.Actor().Can(Perm.Settings) ? s.ById(id)! : throw new KeyNotFoundException();
    }

    private static async Task<IResult> List(HttpContext c, StatusStore s, Watches w, StatusMail mail, MetaStore m, CancellationToken ct)
    {
        await s.Load(ct); await w.Fresh(5, ct);
        var now = DateTime.UtcNow;
        var scope = c.Actor().Scope(Perm.Alerts);
        var admin = c.Actor().Can(Perm.Settings);
        var counts = admin ? await s.Counts(ct) : [];
        return Results.Json(new
        {
            enabled = s.Rules.Enabled, off = !s.Enabled && s.Rules.Enabled, publicUrl = m.General.PublicUrl,
            monitors = w.All.Where(x => scope.Allows(x.Project, x.Service)).OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).Select(x => new { x.Id, x.Name, x.Kind }),
            mail = admin ? m.Channels.Where(x => x is { Kind: "email", Enabled: true, Project: null }).Select(x => new { x.Id, x.Name }) : null,
            pages = s.Pages.Where(p => admin || Allowed(scope, p, w.All)).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).Select(p => new
            {
                p.Id, p.Name, p.Slug, p.Description, p.Published, p.Theme, p.Language, p.Days, p.Groups, locked = p.Password.Length > 0, p.Host, p.Index, p.AutoIncidents, p.AutoAfter, p.MailChannel, logo = p.LogoHash.Length > 0,
                address = s.Address(p), mailReady = mail.Ready(p), subscribers = counts.GetValueOrDefault(p.Id),
                incidents = s.Incidents(p.Id).OrderByDescending(i => i.Open(now)).ThenByDescending(i => i.From).Take(200).Select(i => new { i.Id, i.Kind, i.Title, i.Affected, i.From, i.To, state = i.State(now), open = i.Open(now), auto = i.Auto.Length > 0, updates = i.Updates.OrderByDescending(u => u.At).Select(u => new { u.Id, u.At, u.State, u.Text, u.Notify, u.By }) }),
            }),
        });
    }

    private static async Task<(StatusPage Page, Incident Incident)> Change(HttpContext c, StatusStore s, Watches w, string id, string incident, Func<StatusPage, Incident, Incident> f, CancellationToken ct)
    {
        var p = await Page(c, s, w, id, ct);
        await s.Writing.WaitAsync(ct);
        try
        {
            if (await s.Read(incident, ct) is not { } old || old.Page != p.Id) throw new KeyNotFoundException();
            var next = f(p, old);
            await s.Save(next, ct);
            return (p, next);
        }
        finally { s.Writing.Release(); }
    }

    /// <summary>Eski kayıtlar yer açar; sürenlere dokunulmaz. Yine de yer yoksa false.</summary>
    internal static async Task<bool> Room(StatusStore s, StatusPage p, DateTime now, CancellationToken ct)
    {
        var all = s.Incidents(p.Id).ToList();
        var ended = all.Where(i => i.To is { } t && t < now).OrderBy(i => i.To).ToList();
        foreach (var i in ended.Where((x, n) => x.To < now.AddDays(-400) || all.Count - n >= StatusStore.MaxIncidents)) await s.Delete(i, ct);
        return all.Count - ended.Count < StatusStore.MaxIncidents;
    }

    /// <summary>Satır sonlarını korur; denetim karakterlerini kabul etmez.</summary>
    internal static string Words(string? v, int max = 4000) { v = v?.Trim().ReplaceLineEndings("\n") ?? ""; return v.Length <= max && !v.Any(ch => char.IsControl(ch) && ch != '\n') ? v : throw new ArgumentException("text_invalid"); }
    private static DateTime Utc(DateTime d) => d.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : d.ToUniversalTime();

    internal static Incident Checked(StatusPage p, Incident old, IncidentRequest r, DateTime now)
    {
        var known = p.Parts.Select(x => x.Key).ToHashSet();
        var hit = (r.Affected ?? []).Where(a => a.Key is not null && known.Contains(a.Key)).DistinctBy(a => a.Key).Select(a => new Affected(a.Key, a.Impact == "down" ? "down" : "degraded")).ToArray();
        var from = r.From is { } f ? Utc(f) : old.From;
        var to = r.To is { } t ? Utc(t) : old.To;
        if (old.Maintenance) { if (to is null || to <= from || to - from > TimeSpan.FromDays(60) || from > now.AddDays(400)) throw new ArgumentException("status_time"); }
        else
        {
            if (from > now.AddMinutes(1)) throw new ArgumentException("status_future");
            // Bitişi yalnızca "çözüldü" güncellemesi koyar; çözülmüş olayda düzeltilebilir
            to = old.To is null ? null : to;
            if (to <= from || to > now.AddMinutes(1)) throw new ArgumentException("status_time");
        }
        return old with { Title = AccessEndpoints.Required(AccessEndpoints.Text(r.Title, 200), "status_title"), Affected = hit, From = from, To = to };
    }

    private static async Task<StatusPage> Build(HttpContext c, StatusStore s, Watches w, MetaStore m, StatusPage? old, PageRequest r, CancellationToken ct)
    {
        await w.Fresh(0, ct);
        var host = AccessEndpoints.Text(r.Host, 253).ToLowerInvariant();
        // Uygulamanın kendi adı verilirse yönetici dahil kimse arayüze giremez
        if (host.Length > 0 && (host == c.Request.Host.Host.ToLowerInvariant() || Uri.TryCreate(m.General.PublicUrl, UriKind.Absolute, out var u) && u.Host.Equals(host, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("status_host_own");
        var p = Shape(old, r with { Host = host }, Mine(c.Actor().Scope(Perm.Alerts), w.All));
        if (s.Pages.Any(x => x.Id != p.Id && x.Slug == p.Slug)) throw new ArgumentException("status_slug_used");
        if (host.Length > 0 && s.Pages.Any(x => x.Id != p.Id && x.Host == host)) throw new ArgumentException("status_host_used");
        if (p.MailChannel.Length > 0 && p.MailChannel != old?.MailChannel && m.Channels.All(x => x.Id != p.MailChannel || x.Kind != "email" || x.Project is not null)) throw new ArgumentException("status_mail");
        return p;
    }

    /// <summary>Sayfa yöneticisi de yalnızca görebildiği yoklamaları dışarıya açabilir.</summary>
    internal static HashSet<string> Mine(Scope scope, IEnumerable<Watch> all) => [.. all.Where(x => scope.Allows(x.Project, x.Service)).Select(x => x.Id)];

    internal static StatusPage Shape(StatusPage? old, PageRequest r, IReadOnlySet<string> monitors)
    {
        var name = AccessEndpoints.Required(AccessEndpoints.Text(r.Name, 100), "name_required");
        var slug = AccessEndpoints.Text(r.Slug, 60).ToLowerInvariant();
        if (!StatusMath.SlugFormat().IsMatch(slug)) throw new ArgumentException("status_slug");
        if (r.Host is { Length: > 0 } h && !StatusMath.HostFormat().IsMatch(h)) throw new ArgumentException("status_host");
        if (r.Theme is not ("auto" or "light" or "dark")) throw new ArgumentException("status_theme");
        if (r.Language is not ("auto" or "en" or "tr" or "zh" or "fr")) throw new ArgumentException("status_language");
        if (r.Days is not (30 or 60 or 90)) throw new ArgumentException("status_days");
        if (r.AutoAfter is < 0 or > 120) throw new ArgumentException("status_after");
        if (r.Password is { Length: > 0 and < 6 } or { Length: > 200 }) throw new ArgumentException("status_password");
        var groups = r.Groups ?? [];
        if (groups.Length > 30 || groups.Sum(g => g.Parts?.Length ?? 0) > StatusStore.MaxParts) throw new ArgumentException("status_parts");
        var before = old?.Parts.ToDictionary(x => x.Key) ?? [];
        var used = groups.SelectMany(g => g.Parts ?? []).Where(x => x.Key is not null && before.ContainsKey(x.Key)).Select(x => x.Key!).ToHashSet();
        var taken = new HashSet<string>();
        StatusPart Part(PartRequest x)
        {
            var label = AccessEndpoints.Required(AccessEndpoints.Text(x.Name, 100), "status_part_name");
            var monitor = x.Monitor ?? "";
            var known = x.Key is not null && before.ContainsKey(x.Key) && taken.Add(x.Key) ? before[x.Key] : null;
            // Silinmiş yoklama sayfada kalabilir; yenisi yalnızca var olanlardan seçilir
            if (monitor.Length > 0 && !monitors.Contains(monitor) && known?.Monitor != monitor) throw new ArgumentException("status_monitor");
            if (known is not null) return new(known.Key, label, monitor);
            var key = StatusMath.KeyOf(label, used);
            used.Add(key);
            return new(key, label, monitor);
        }
        return new(old?.Id ?? NewId(), name, slug, Words(r.Description, 1000), r.Published, r.Theme, r.Language, r.Days, [.. groups.Select(g => new StatusGroup(AccessEndpoints.Text(g.Name, 100), [.. (g.Parts ?? []).Select(Part)]))], old?.Created ?? DateTime.UtcNow,
            r.Password is null ? old?.Password ?? "" : r.Password.Length == 0 ? "" : MetaStore.HashPassword(r.Password), r.Host ?? "", r.Index, r.AutoIncidents, r.AutoAfter, r.MailChannel ?? "", old?.LogoHash ?? "");
    }
}
