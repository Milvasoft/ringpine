using LogServer.Access;
using LogServer.Query;
using LogServer.Storage;
using MimeKit;

namespace LogServer.Alerts;

/// <summary>Zil, uyarı kuralları ve bildirim kanalları.</summary>
public static class AlertEndpoints
{
    public sealed record RuleRequest(string? Name, string? Kind, bool Enabled, string? Query, string? Service, string? Env, double Threshold, int Minutes, string[]? Channels, string? Project = null, Measure? Measure = null, Escalation? Escalate = null, Monitors.AnomalySetting? Anomaly = null, Hosts.HostRule? Host = null);
    public sealed record ChannelRequest(string? Kind, string? Name, bool Enabled, string? Target, string? Secret, string? Host, int Port, string? UserName, string? From, string? Security);

    public sealed record MuteRequest(DateTime? Until);

    internal static string[] Kinds(Actor a) => [.. new[] { "alert", "system" }.Where(k => (k != "system" || a.Can(Perm.System)) && a.User?.Hide?.Contains(k) != true)];

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/notices", async (HttpContext c, Notices n, Duty d, DateTime? before, int? limit, CancellationToken ct) => Results.Json(await n.List(Kinds(c.Actor()), c.Actor().Scope(Perm.Logs), c.Actor().Id, before?.ToUniversalTime(), limit ?? 50, d, ct))).Need(Perm.Logs);
        app.MapGet("/api/notices/unread", async (HttpContext c, Notices n, MetaStore m, CancellationToken ct) => Results.Json(new { count = await n.Unread(Kinds(c.Actor()), c.Actor().Scope(Perm.Logs), c.Me().Id, await ReadAt(m, c.Me(), ct), ct), since = await ReadAt(m, c.Me(), ct) })).Need(Perm.Logs);
        app.MapPost("/api/notices/read", async (HttpContext c, MetaStore m, CancellationToken ct) => { await m.Put("read", c.Me().Id, $"\"{DateTime.UtcNow:O}\"", ct); return Results.NoContent(); }).Need(Perm.Logs);

        app.MapGet("/api/rules", async (HttpContext c, MetaStore m, Notices n, CancellationToken ct) => { var s = await n.States(ct); return Results.Json(m.Rules.Where(r => Watches(c.Actor().Scope(Perm.Logs), r)).Select(r => new { mine = Owns(c, r), project = r.Project is null ? null : Project.Shown(r.Project), r.MutedUntil, r.Measure, r.Id, r.Name, r.Kind, r.Enabled, r.Query, r.Service, r.Env, r.Threshold, r.Minutes, r.Channels, r.Escalate, r.Anomaly, r.Host, status = s.GetValueOrDefault(r.Id).Status, last = s.TryGetValue(r.Id, out var x) ? x.Ts : (DateTime?)null })); }).Need(Perm.Logs);
        var rules = app.MapGroup("/api/rules").Need(Perm.Alerts);
        rules.MapPost("", async (HttpContext c, MetaStore m, Activity log, RuleRequest r, CancellationToken ct) => { var x = Build(c, m, Guid.NewGuid().ToString("N")[..12], r); await m.Save("rule", x.Id, x, ct); await log.Add(c, "rule.create", x.Name, x.Kind); return Results.Json(new { x.Id }, statusCode: 201); });
        rules.MapPut("/{id}", async (HttpContext c, MetaStore m, Activity log, string id, RuleRequest r, CancellationToken ct) => { var old = m.Rules.FirstOrDefault(x => x.Id == id && Owns(c, x)) ?? throw new KeyNotFoundException(); var x = Build(c, m, id, r) with { MutedUntil = old.MutedUntil }; await m.Save("rule", id, x, ct); await log.Add(c, "rule.update", x.Name, x.Enabled == old.Enabled ? "" : x.Enabled ? "enabled" : "disabled"); return Results.NoContent(); });
        rules.MapDelete("/{id}", async (HttpContext c, MetaStore m, Activity log, string id, CancellationToken ct) => { var x = m.Rules.FirstOrDefault(r => r.Id == id && Owns(c, r)) ?? throw new KeyNotFoundException(); await m.Delete("rule", id, ct); await log.Add(c, "rule.delete", x.Name); return Results.NoContent(); });
        rules.MapPut("/{id}/mute", async (HttpContext c, MetaStore m, Activity log, string id, MuteRequest r, CancellationToken ct) =>
        {
            var x = m.Rules.FirstOrDefault(v => v.Id == id && Owns(c, v)) ?? throw new KeyNotFoundException();
            if (r.Until is { } u && (u.ToUniversalTime() <= DateTime.UtcNow || u.ToUniversalTime() > DateTime.UtcNow.AddDays(366))) throw new ArgumentException("until_invalid");
            await m.Save("rule", id, x with { MutedUntil = r.Until?.ToUniversalTime() }, ct);
            await log.Add(c, "rule.mute", x.Name, r.Until is { } w ? $"{w.ToUniversalTime():yyyy-MM-dd HH:mm} UTC" : "off");
            return Results.NoContent();
        });
        // Eşik seçerken yol gösterir: şu anki sayı ve son bir gündeki en yüksek/en düşük pencere
        rules.MapPost("/preview", async (HttpContext c, MetaStore m, ClickHouse db, Hosts.HostWatch hosts, RuleRequest r, CancellationToken ct) =>
        {
            var x = Build(c, m, "", r with { Name = "-" });
            if (!c.Actor().Scope(Perm.Logs).Covers(x.Scope)) throw new ArgumentException("out_of_scope");
            if (x.Kind == "host") return Results.Json(await hosts.Preview(x, ct));
            if (x.Kind == "anomaly") return Results.Json(await Monitors.Anomalies.Preview(db, x, ct));
            var q = new LogQueries(db, x.Scope);
            var now = DateTime.UtcNow;
            if (x.Measure is { } measure)
            {
                // Bir günün pencere büyüklüğündeki dilimleri; bütün dilimlerin tek sorguda çıkması için adım pencere kadardır
                var ms = new Measures(db, x.Scope);
                var day = (await ms.Series(measure, now.AddDays(-1), now, x.Minutes * 60, 1, ct)).SelectMany(l => l.Points).Select(p => p.V).ToList();
                return Results.Json(new { now = await ms.Value(measure, now.AddMinutes(-x.Minutes), now, ct), min = day.Count > 0 ? day.Min() : (double?)null, max = day.Count > 0 ? day.Max() : (double?)null });
            }

            var (n, _) = await q.Count(x.Query, now.AddMinutes(-x.Minutes), now, ct);
            var (min, max) = await q.Extremes(x.Query, x.Minutes, ct);
            return Results.Json(new { now = n, min, max });
        });

        app.MapGet("/api/channels", async (HttpContext c, MetaStore m, CancellationToken ct) =>
        {
            if (!c.Actor().Can(Perm.Settings)) return Results.Json(m.Channels.Select(x => new { x.Id, x.Name, x.Kind, x.Enabled }));
            var last = (await m.List("chstat", ct)).ToDictionary(x => x.Key, x => x.Value);
            var prot = c.RequestServices.GetRequiredService<Protector>();
            // Webhook adresleri sırdır, yalnızca sunucu adı gösterilir
            return Results.Json(m.Channels.Select(x => new { x.Id, x.Name, x.Kind, x.Enabled, target = x.Kind is "email" or "telegram" or "pagerduty" ? x.Target : "", hint = x.Kind is "email" or "telegram" or "pagerduty" ? "" : Uri.TryCreate(prot.Reveal(x.Target), UriKind.Absolute, out var u) ? u.Host : "", hasSecret = x.Secret.Length > 0, x.Host, x.Port, x.UserName, x.From, x.Security, last = last.TryGetValue(x.Id, out var l) ? l : (object?)null, rules = m.Rules.Count(r => r.Channels.Contains(x.Id) || r.Escalate?.Channels.Contains(x.Id) == true) }));
        }).Need(Perm.Alerts);
        var ch = app.MapGroup("/api/channels").Need(Perm.Settings);
        ch.MapPost("", async (HttpContext c, MetaStore m, Protector p, Activity log, ChannelRequest r, CancellationToken ct) => { var x = Build(p, null, r); await m.Save("channel", x.Id, x, ct); await log.Add(c, "channel.create", x.Name, x.Kind); return Results.Json(new { x.Id }, statusCode: 201); });
        ch.MapPut("/{id}", async (HttpContext c, MetaStore m, Protector p, Activity log, string id, ChannelRequest r, CancellationToken ct) => { var x = Build(p, m.Channels.FirstOrDefault(v => v.Id == id) ?? throw new KeyNotFoundException(), r); await m.Save("channel", id, x, ct); await log.Add(c, "channel.update", x.Name, x.Enabled ? "" : "disabled"); return Results.NoContent(); });
        ch.MapDelete("/{id}", async (HttpContext c, MetaStore m, Activity log, string id, CancellationToken ct) =>
        {
            var x = m.Channels.FirstOrDefault(v => v.Id == id) ?? throw new KeyNotFoundException();
            foreach (var r in m.Rules.Where(r => r.Channels.Contains(id) || r.Escalate?.Channels.Contains(id) == true).ToList()) await m.Put("rule", r.Id, System.Text.Json.JsonSerializer.Serialize(r with { Channels = [.. r.Channels.Where(v => v != id)], Escalate = r.Escalate?.Channels.Any(v => v != id) == true ? r.Escalate with { Channels = [.. r.Escalate.Channels.Where(v => v != id)] } : null }), ct);
            await m.Delete("channel", id, ct);
            await log.Add(c, "channel.delete", x.Name);
            return Results.NoContent();
        });
        ch.MapPost("/test", async (HttpContext c, MetaStore m, Protector p, Sender s, Activity log, string? id, ChannelRequest r) =>
        {
            var x = Build(p, m.Channels.FirstOrDefault(v => v.Id == id), r);
            await log.Add(c, "channel.test", x.Name, x.Kind);
            return Results.Json(new { error = await s.Try(x, Sender.Render(new("test", DateTime.UtcNow, "", "system", "event", new(x.Name, "test")), m.General)) });
        });
    }

    private static async Task<DateTime> ReadAt(MetaStore m, User u, CancellationToken ct) => await m.Get("read", u.Id, ct) is { } v && v.TryGetDateTime(out var t) ? t.ToUniversalTime() : u.Created;

    /// <summary>Kişi kuralın baktığı her yeri görebiliyorsa değiştirebilir.</summary>
    internal static bool Owns(HttpContext c, Rule r) => c.Actor().Can(Perm.Alerts) && c.Actor().Scope(Perm.Alerts).Covers(r.Scope) && (r.Kind != "system" || c.Actor().Can(Perm.System));
    /// <summary>Kural listesinde görünür mü: bütün projelere bakan "yeni hata" kuralı herkese bildirim üretir, o yüzden herkes görür.</summary>
    private static bool Watches(Scope reads, Rule r) => reads.Covers(r.Scope) || r is { Kind: "new_error", Project: null };

    internal static Rule Build(HttpContext c, MetaStore m, string id, RuleRequest r)
    {
        if (r.Kind is not ("new_error" or "above" or "below" or "metric_above" or "metric_below" or "anomaly" or "host" or "system")) throw new ArgumentException("kind must be new_error, above, below, metric_above, metric_below, anomaly, host or system");
        if (r.Kind == "system" && m.Rules.Any(x => x.Id != id && x.Kind == "system")) throw new ArgumentException("rule_system_one");
        var odd = r.Kind == "anomaly";
        var count = r.Kind is "above" or "below" || odd && r.Measure is null;
        var metric = r.Kind is "metric_above" or "metric_below" || odd && !count;
        var measure = metric ? (r.Measure ?? throw new ArgumentException("measure_source")).Checked() with { Group = "", Service = "" } : null;
        if (measure is { Source: "logs" }) throw new ArgumentException("measure_source");
        if (!double.IsFinite(r.Threshold)) throw new ArgumentException("rule_threshold");
        var query = count ? AccessEndpoints.Text(r.Query, 2000) : "";
        QueryLang.Compile(query, []); // yazım hatası varsa konumuyla döner
        if ((count || metric) && r.Minutes is < 1 or > 1440) throw new ArgumentException("rule_minutes");
        var anomaly = odd ? Monitors.Anomalies.Checked(r.Anomaly, query, measure, r.Minutes) : null;
        if (r.Kind == "above" && r.Threshold < 0 || r.Kind == "below" && r.Threshold < 1) throw new ArgumentException("rule_threshold");
        var host = r.Kind == "host" ? Hosts.HostRule.Checked(r.Host, r.Threshold, r.Minutes) : null;
        var project = r.Kind == "system" || string.IsNullOrEmpty(r.Project) ? null : Project.Stored(r.Project);
        if (project is not null && m.Projects.All(p => p.Id != project)) throw new ArgumentException("project_unknown");
        var x = new Rule(id, AccessEndpoints.Required(AccessEndpoints.Text(r.Name, 100), "name_required"), r.Kind, r.Enabled, query, r.Kind is not ("system" or "host") ? AccessEndpoints.Text(r.Service, 200) : "", r.Kind == "new_error" ? AccessEndpoints.Text(r.Env, 200) : "", count || metric || host?.What is "disk" or "memory" or "cpu" ? r.Threshold : 0, count || metric || host is not null ? r.Minutes : 5, [.. (r.Channels ?? []).Where(v => m.Channels.Any(y => y.Id == v)).Distinct()], project, measure, Escalate: Second(m, r.Escalate), Anomaly: anomaly, Host: host);
        return Owns(c, x) ? x : throw new ArgumentException("out_of_scope");
    }

    private static Escalation? Second(MetaStore m, Escalation? e)
    {
        if (e is null) return null;
        var to = (e.Channels ?? []).Where(v => m.Channels.Any(c => c.Id == v)).Distinct().ToArray();
        if (to.Length == 0) throw new ArgumentException("notify_escalate_to");
        return e.Minutes is >= 1 and <= 1440 ? new(e.Minutes, to) : throw new ArgumentException("rule_minutes");
    }

    internal static Channel Build(Protector p, Channel? old, ChannelRequest r)
    {
        var kind = old?.Kind ?? r.Kind;
        if (kind is not ("email" or "slack" or "teams" or "gchat" or "telegram" or "webhook" or "pagerduty" or "discord" or "mattermost" or "ntfy")) throw new ArgumentException("unknown channel kind");
        var name = AccessEndpoints.Required(AccessEndpoints.Text(r.Name, 60), "name_required");
        var id = old?.Id ?? Guid.NewGuid().ToString("N")[..12];
        var given = r.Secret?.Trim() ?? "";
        if (given.Length > 1000) throw new ArgumentException("text_invalid");
        if (MoreChannels.Kinds.Contains(kind)) return MoreChannels.Build(p, old, kind, id, name, given, r);
        if (kind == "email")
        {
            var to = (r.Target ?? "").Split([',', ';', '\n', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (to.Length is 0 or > 50 || to.Append(r.From?.Trim() ?? "").Any(a => !MailboxAddress.TryParse(a, out var x) || !x.Address.Contains('@'))) throw new ArgumentException("email_invalid");
            var host = AccessEndpoints.Text(r.Host, 200);
            if (Uri.CheckHostName(host) == UriHostNameType.Unknown || r.Port is < 1 or > 65535) throw new ArgumentException("smtp_invalid");
            var user = AccessEndpoints.Text(r.UserName, 200);
            var security = r.Security is "ssl" or "none" ? r.Security : "starttls";
            if (security == "none" && user.Length > 0) throw new ArgumentException("smtp_plain"); // parola şifresiz bağlantıdan gitmez
            // Sunucu değişirse kayıtlı parola yeni sunucuya gönderilmez
            var secret = user.Length == 0 ? "" : given.Length > 0 ? p.Protect(given) : old is null || old.Host == host ? old?.Secret ?? "" : throw new ArgumentException("secret_again");
            return new(id, kind, name, r.Enabled, string.Join(", ", to), secret, host, r.Port, user, r.From!.Trim(), security);
        }

        if (kind == "telegram")
        {
            var token = given.Length > 0 ? given : p.Reveal(old?.Secret);
            if (!System.Text.RegularExpressions.Regex.IsMatch(token, "^[0-9]+:[A-Za-z0-9_-]{20,}$")) throw new ArgumentException("telegram_token");
            return new(id, kind, name, r.Enabled, AccessEndpoints.Required(AccessEndpoints.Text(r.Target, 100), "telegram_chat"), given.Length > 0 ? p.Protect(given) : old!.Secret);
        }

        var url = string.IsNullOrWhiteSpace(r.Target) && old is not null ? old.Target : p.Protect(Outbound.Url(r.Target, "channel", kind == "webhook" ? ["https", "http"] : ["https"]));
        // Adres başka sunucuya dönerse kayıtlı imza anahtarıyla orası için imza üretilmez
        if (kind == "webhook" && given.Length == 0 && old is { Secret.Length: > 0 } && (!Uri.TryCreate(p.Reveal(old.Target), UriKind.Absolute, out var was) || new Uri(p.Reveal(url)) is var now && (was.Scheme, was.Authority) != (now.Scheme, now.Authority))) throw new ArgumentException("secret_again");
        return new(id, kind, name, r.Enabled, url, kind != "webhook" ? "" : given.Length > 0 ? p.Protect(given) : old?.Secret ?? "");
    }
}
