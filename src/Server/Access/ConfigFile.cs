using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using LogServer.Alerts;
using LogServer.Monitors;
using LogServer.Processing;
using LogServer.Query;
using LogServer.Storage;
using Microsoft.AspNetCore.Mvc;

namespace LogServer.Access;

/// <summary>Bir kaydın dosyadaki hâli ve saklanan hâli.</summary>
/// <param name="View">Sır içermez; sırların yerinde ${...} yer tutucuları durur.</param>
public sealed record ConfigItem(string Id, string Name, JsonObject View, object Value);

/// <summary>Kaydı kuranın bildiği her şey. Meta, dosyanın önceki bölümleri uygulanmış gibi görünür.</summary>
public sealed record ConfigContext(HttpContext Http, MetaStore Meta, Protector Protector);

/// <summary>Dosyaya giren bir kayıt türü.</summary>
/// <param name="Name">Dosyadaki bölüm.</param>
/// <param name="Record">meta tablosundaki tür.</param>
/// <param name="Permission">Bu türü değiştirmek için gereken yetki; bütün projelerde geçerli olmalıdır.</param>
/// <param name="Most">Sunucuda bu türden en çok kaç kayıt olabilir.</param>
/// <param name="Keep">Silinemeyecek kayıt için hata kodu, silinebilen için null.</param>
public sealed record ConfigKind(string Name, string Record, string Permission, bool Single, string[] Secrets,
    Func<ConfigContext, CancellationToken, Task<List<ConfigItem>>> Load, Func<ConfigContext, string, ConfigItem?, JsonObject, ConfigItem> Build, Func<ConfigContext, ClickHouse, ConfigItem, CancellationToken, Task<string?>>? Keep = null, int Most = ConfigFile.MostItems)
{
    internal static readonly JsonSerializerOptions Read = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 32 };
    internal static readonly JsonSerializerOptions Write = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, IgnoreReadOnlyProperties = true, Encoder = Json.Relaxed.Encoder };

    /// <summary>
    /// Saklanan kayıt T, isteği R olan tür. Dosyada istek biçimi durur: arayüzün gönderdiğiyle aynı denetimlerden geçer,
    /// saklanan kayıttaki geçici alanlar (susturma, sahip, tarih) dosyaya girmez.
    /// </summary>
    public static ConfigKind Of<T, R>(string name, string record, string permission, Func<ConfigContext, CancellationToken, Task<IEnumerable<T>>> load, Func<T, string> id, Func<T, string> label,
        Func<ConfigContext, string, T?, R, T> build, Action<T, JsonObject>? tidy = null, bool single = false, string[]? secrets = null, Func<ConfigContext, ClickHouse, T, CancellationToken, Task<string?>>? keep = null, int most = ConfigFile.MostItems) where T : class where R : class
    {
        ConfigItem Item(T x)
        {
            // Saklanandaki fazla alanlar istek biçimine çevrilirken düşer
            var v = JsonSerializer.SerializeToNode(JsonSerializer.Deserialize<R>(JsonSerializer.Serialize(x, Write), Write), Write)!.AsObject();
            v.Remove("id");
            tidy?.Invoke(x, v);
            if (!single) v.Insert(0, "id", id(x));
            return new(id(x), label(x), v, x);
        }

        return new(name, record, permission, single, secrets ?? [], async (c, ct) => [.. (await load(c, ct)).Select(Item).OrderBy(x => x.Id, StringComparer.Ordinal)],
            (c, key, old, body) => Item(build(c, key, (T?)old?.Value, body.Deserialize<R>(Read) ?? throw new ArgumentException("file_item"))), keep is null ? null : (c, ch, x, ct) => keep(c, ch, (T)x.Value, ct), most);
    }
}

/// <summary>
/// Dosyaya girebilen türlerin listesi ve sırası. Yeni bir tür eklemek için buraya bir satır yeter; başkasına bakan tür, baktığından sonra gelir.
/// </summary>
public static class ConfigKinds
{
    private static Task<IEnumerable<T>> Now<T>(IEnumerable<T> x) => Task.FromResult(x);
    private static async Task<IEnumerable<T>> Stored<T>(ConfigContext c, string kind, CancellationToken ct) => (await c.Meta.List(kind, ct)).Select(x => x.Value.Deserialize<T>()!);
    private static void Shown(JsonObject v) { if (v["project"]?.GetValue<string>() is { } p) v["project"] = Project.Shown(p); }
    private static string? Known(MetaStore m, string? project) => string.IsNullOrEmpty(project) ? null : m.Projects.FirstOrDefault(p => p.Id == Project.Stored(project))?.Id ?? throw new ArgumentException("project_unknown");
    /// <summary>Arayüzde bilinmeyen kanal sessizce düşer; dosyada bu bir yazım hatasıdır.</summary>
    private static void Channels(MetaStore m, IEnumerable<string>? ids, string? project) { var at = string.IsNullOrEmpty(project) ? null : Project.Stored(project); if (ids?.Any(x => m.Channels.All(c => c.Id != x || !AlertEndpoints.Fits(m, c, at))) == true) throw new ArgumentException("file_channel_unknown"); }
    private static string Slot(string id, string field) => $"${{channel.{id}.{field}}}";

    /// <summary>Kontrolün dosyaya yazılabilen alanları. Buraya eklenmemiş bir alanı dolu olan kontrol (parola, başlık, gövde gibi) dosyaya hiç girmez: sır sızmasın, alanı eksik bir kontrol de kurulmasın.</summary>
    private static readonly string[] Open = [.. new[] { "url", "method", "expect", "contains", "timeout", "every", "certDays", "anyCert", "jsonPath", "jsonValue", "record", "resolver" }.Where(f => typeof(MonitorEndpoints.UptimeRequest).GetProperties().Any(p => p.Name.Equals(f, StringComparison.OrdinalIgnoreCase)))];
    internal static JsonObject? Check(Target t)
    {
        var v = JsonSerializer.SerializeToNode(t, ConfigKind.Write)!.AsObject();
        foreach (var (k, x) in v.ToList())
        {
            if (Open.Contains(k)) continue;
            if (x is not null && x.ToJsonString() is not ("\"\"" or "false" or "0" or "[]" or "{}")) return null;
            v.Remove(k);
        }

        return v;
    }

    public static readonly ConfigKind[] All =
    [
        ConfigKind.Of<Project, ApiEndpoints.ProjectRequest>("projects", "project", Perm.Projects, (c, _) => Now(c.Meta.Projects), p => Project.Shown(p.Id), p => p.Name,
            (_, id, old, r) => Project.IdFormat().IsMatch(id) ? new(Project.Stored(id), AccessEndpoints.Required(AccessEndpoints.Text(r.Name, 80), "name_required"), AccessEndpoints.Text(r.Description, 300), old?.Created ?? DateTime.UtcNow) : throw new ArgumentException("project_id_invalid"),
            keep: async (c, ch, p, ct) => c.Meta.Keys.Any(k => k.Project == p.Id) || c.Meta.Roles.Any(r => r.Limits?.Any(l => l.Project == p.Id) == true) || c.Meta.Rules.Any(r => r.Project == p.Id) || c.Meta.Channels.Any(x => x.Project == p.Id) || await Watches.Uses(c.Meta, p.Id, ct) ? "project_used"
                : (await ch.Query($"SELECT 1 AS x FROM {ch.Db}.logs WHERE project = {{p:String}} LIMIT 1", new Dictionary<string, object> { ["p"] = p.Id }, ct)).Count > 0 ? "project_has_logs" : null),
        ConfigKind.Of<Channel, AlertEndpoints.ChannelRequest>("channels", "channel", Perm.Settings, (c, _) => Now(c.Meta.Channels), x => x.Id, x => x.Name,
            (c, id, old, r) => old is not null && r.Kind != old.Kind ? throw new ArgumentException("file_channel_kind") 
                // Dosyadaki boş değer "yer tutucu duruyor, kayıtlıyı koru" demektir; hiç yazılmamış alan ise silinmiştir
                : AlertEndpoints.Build(c.Http, c.Meta, c.Protector, old, r with { Headers = r.Headers is null ? "" : r.Headers.Length == 0 ? null : r.Headers, Body = r.Body is null ? "" : r.Body.Length == 0 ? null : r.Body }) with { Id = id },
            (x, v) =>
            {
                // Webhook adresini bilen herkes oraya yazabilir; adres de sır sayılır
                if (x.Kind is not ("email" or "telegram" or "pagerduty" or "notifike")) v["target"] = Slot(x.Id, "target");
                if (x.Secret.Length > 0) v["secret"] = Slot(x.Id, "secret"); else v.Remove("secret");
                if (x.Headers.Length > 0) v["headers"] = Slot(x.Id, "headers"); else v.Remove("headers");
                // Bazı hizmetler anahtarı gövdede ister
                if (x.Body.Length > 0) v["body"] = Slot(x.Id, "body"); else v.Remove("body");
                if (x.Kind != "email") foreach (var k in new[] { "host", "port", "userName", "from", "security" }) v.Remove(k);
                if (x.Kind != "notifike") foreach (var k in new[] { "via", "to" }) v.Remove(k);
                if (x.Template.Length == 0) v.Remove("template");
                Shown(v);
            }, secrets: ["target", "secret", "headers", "body"]),
        ConfigKind.Of<Role, AccessEndpoints.RoleRequest>("roles", "role", Perm.Users, (c, _) => Now(c.Meta.Roles.Where(r => r.Id != "admin")), r => r.Id, r => r.Name,
            (c, id, old, r) =>
            {
                if (id == "admin") throw new ArgumentException("role_admin");
                if (r.Permissions?.FirstOrDefault(p => !Perm.All.Contains(p)) is not null) throw new ArgumentException("file_permission_unknown");
                if (old is not null) AccessEndpoints.Grantable(c.Http, [AccessEndpoints.Of(old)]);
                return AccessEndpoints.BuildRole(c.Http, c.Meta, id, r);
            },
            (_, v) => { foreach (var l in v["limits"]?.AsArray() ?? []) Shown(l!.AsObject()); },
            keep: (c, _, r, _) => Task.FromResult(!AccessEndpoints.MayGrant(c.Http, AccessEndpoints.Of(r)) ? "more_than_you" : c.Meta.RoleUsed(r.Id) ? "role_used" : null)),
        ConfigKind.Of<ProcessingRule, ProcessingRule>("processing", "processing", Perm.Settings, (c, _) => Now(c.Meta.Processing), x => x.Id, x => x.Name,
            (c, id, _, r) => (r with { Id = id, Project = Known(c.Meta, r.Project) }).Checked(), (_, v) => Shown(v), most: ProcessingRule.Max),
        ConfigKind.Of<Rule, AlertEndpoints.RuleRequest>("rules", "rule", Perm.Alerts, (c, _) => Now([.. c.Meta.Rules.Select(x => x.Kind == "new_error" ? x with { Threshold = 0 } : x)]) /* eski kurulumun hazır kuralında 1 yazar, anlamı yoktur */, x => x.Id, x => x.Name,
            (c, id, old, r) => { Channels(c.Meta, r.Channels, r.Project); Channels(c.Meta, r.Escalate?.Channels, r.Project); return AlertEndpoints.Build(c.Http, c.Meta, id, r) with { MutedUntil = old?.MutedUntil }; }, (_, v) => Shown(v)),
        // Haber bekleyen işler dosyaya girmez: adresleri tek kez gösterilen bir sırdır, dosyadan kurulan bir işe kimse ulaşamaz
        ConfigKind.Of<Watch, MonitorEndpoints.UptimeRequest>("uptime", Watches.Kind, Perm.Settings, async (c, ct) => (await Stored<Watch>(c, Watches.Kind, ct)).Where(x => x.Target is { } t && Check(t) is not null), x => x.Id, x => x.Name,
            (c, id, old, r) =>
            {
                Channels(c.Meta, r.Channels, r.Project ?? Project.DefaultName);
                if (old is not null && r.Kind is not null && r.Kind != old.Kind) throw new ArgumentException("file_check_kind");
                return MonitorEndpoints.Build(c.Http, c.Meta, old, string.IsNullOrEmpty(r.Url) ? r with { Url = old?.Target?.Url } : r) with { Id = id };
            },
            (x, v) =>
            {
                Shown(v);
                foreach (var (k, y) in Check(x.Target!)!) v[k] = y?.DeepClone();
                // Adresin sorgu kısmında anahtar taşınabilir
                if (x.Target!.Url.Contains('?')) v["url"] = $"${{uptime.{x.Id}.url}}";
            }, secrets: ["url"], most: MonitorEndpoints.MaxUptime),
        ConfigKind.Of<Slo, MonitorEndpoints.SloRequest>("slos", Watches.SloKind, Perm.Alerts, (c, ct) => Stored<Slo>(c, Watches.SloKind, ct), x => x.Id, x => x.Name,
            (c, id, old, r) => { Channels(c.Meta, r.Channels, r.Project ?? Project.DefaultName); return MonitorEndpoints.Build(c.Http, c.Meta, old, r) with { Id = id }; }, (_, v) => Shown(v), most: MonitorEndpoints.MaxSlos),
        ConfigKind.Of<Report, Reports.ReportRequest>("reports", "report", Perm.Alerts, (c, ct) => Stored<Report>(c, "report", ct), x => x.Id, x => x.Name,
            (c, id, old, r) => { Channels(c.Meta, r.Channels, r.Project); return Reports.Build(c.Http, c.Meta, id, r, old); }, (_, v) => Shown(v), most: 200),
        ConfigKind.Of<Dashboard, Workspace.DashboardRequest>("dashboards", "dashboard", Perm.Dashboards, (c, ct) => Stored<Dashboard>(c, "dashboard", ct), x => x.Id, x => x.Name,
            (c, id, _, r) => r.Widgets?.Any(w => string.IsNullOrWhiteSpace(w.Id)) == true ? throw new ArgumentException("file_widget_id") : Workspace.Build(id, c.Http.Actor().Name, r)),
        // Kişiye özel aramalar dosyaya girmez
        ConfigKind.Of<SavedSearch, Workspace.SearchRequest>("searches", "search", Perm.Settings, async (c, ct) => (await Stored<SavedSearch>(c, "search", ct)).Where(x => x.Shared), x => x.Id, x => x.Name,
            (c, id, old, r) => Workspace.Build(old ?? new(id, "", "", "", true, c.Http.Actor().User?.Id ?? "", c.Http.Actor().Name, default), r with { Shared = true }), (_, v) => v.Remove("shared")),
        ConfigKind.Of<Retention, RetentionEndpoints.PolicyRequest>("retention", "setting", Perm.Settings, (c, _) => Now<Retention>([c.Meta.Retention]), _ => "retention", _ => "", (c, _, _, r) => RetentionEndpoints.Build(c.Meta, r),
            (_, v) => { foreach (var k in new[] { "rules", "traces", "caps" }) foreach (var l in v[k]?.AsArray() ?? []) Shown(l!.AsObject()); }, single: true),
    ];
}

/// <summary>Ayarların tek dosya hâlinde alınıp verilmesi: arayüzden elle ya da sürüm denetimindeki bir dosyadan otomatik.</summary>
public static partial class ConfigFile
{
    public const int Version = 1, MostItems = 1000;
    [GeneratedRegex("^[A-Za-z0-9_-]{1,40}$")] private static partial Regex IdFormat();
    [GeneratedRegex(@"^\$\{([A-Za-z0-9._-]{1,120})\}$")] private static partial Regex Slot();
    private static readonly SemaphoreSlim One = new(1, 1);

    /// <param name="Secrets">Yer tutucuların değerleri: "channel.abc.secret" → değer.</param>
    /// <param name="Remove">Dosyanın bir bölümünde olmayan kayıtlar silinsin. Dosyada hiç olmayan bölüme dokunulmaz.</param>
    /// <param name="Apply">false: yalnızca ne değişeceği söylenir.</param>
    /// <param name="Seen">Denemenin döndürdüğü özet; arada bir şey değiştiyse uygulanmaz.</param>
    public sealed record FileRequest(JsonObject? File, Dictionary<string, string>? Secrets = null, bool Remove = false, bool Apply = false, string? Seen = null);
    public sealed record KeyRequest(string? Name, int? Days);
    public sealed record FieldChange(string Name, JsonNode? Before, JsonNode? After);
    /// <param name="Action">add, change, remove, same ya da extra (dosyada yok, sunucuda var ve bırakılıyor)</param>
    public sealed record Change(string Kind, string Id, string Name, string Action, List<FieldChange> Fields, string? Error = null);
    /// <param name="State">given: değeri istekte var. kept: sunucudaki değer korunuyor. missing: verilmeden uygulanamaz.</param>
    public sealed record Placeholder(string Name, string Kind, string Item, string State);
    public sealed record Plan(List<Change> Changes, List<Placeholder> Placeholders, List<(ConfigKind Kind, ConfigItem Item, bool Remove)> Writes)
    {
        public int Errors => Changes.Count(c => c.Error is not null);
        public string Stamp => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(Changes, ConfigKind.Write)))[..24];
        public object View(bool applied) => new { applied, stamp = Stamp, errors = Errors, added = Of("add"), changed = Of("change"), removed = Of("remove"), same = Of("same"), changes = Changes.Where(c => c.Action != "same" || c.Error is not null), placeholders = Placeholders };
        private int Of(string a) => Changes.Count(c => c.Action == a && c.Error is null);
    }

    private static bool May(HttpContext c, ConfigKind k) => c.Actor().Can(k.Permission) && c.Actor().Scope(k.Permission).Limits is null;

    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/settings/file").Need(Perm.Settings);
        g.MapGet("", async (HttpContext c, MetaStore m, Protector p, Activity log, string? kinds, CancellationToken ct) =>
        {
            var asked = kinds?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (asked?.Any(x => ConfigKinds.All.All(k => k.Name != x)) == true) throw new ArgumentException("file_section");
            var file = await Export(new(c, m, p), [.. ConfigKinds.All.Where(k => asked?.Contains(k.Name) ?? true)], ct);
            await log.Add(c, "settings.export", string.Join(", ", ConfigKinds.All.Where(k => file.ContainsKey(k.Name)).Select(k => k.Name)));
            c.Response.Headers.ContentDisposition = $"attachment; filename=\"{Settings.Brand.ToLowerInvariant()}-settings.json\"";
            return Results.Text(file.ToJsonString(new(ConfigKind.Write) { WriteIndented = true }) + "\n", "application/json");
        }).WithMetadata(new ConfigKeyAllowed());
        g.MapGet("/kinds", async (HttpContext c, MetaStore m, Protector p, CancellationToken ct) =>
        {
            var l = new List<object>();
            foreach (var k in ConfigKinds.All) l.Add(new { k.Name, allowed = May(c, k), count = May(c, k) ? (await k.Load(new(c, m, p), ct)).Count : 0 });
            return Results.Json(l);
        });
        g.MapPost("", async (HttpContext c, MetaStore m, Protector p, ClickHouse ch, Watches watches, Activity log, FileRequest r, CancellationToken ct) =>
        {
            await One.WaitAsync(ct);
            try
            {
                await m.Refresh(ct); // başka kopyada yapılan değişiklik de karşılaştırılsın
                var plan = await Compare(new(c, m.Preview(), p), ch, r, ct);
                if (!r.Apply) return Results.Json(plan.View(false));
                if (plan.Errors > 0) return Results.Json(new { error = "file_errors", plan = plan.View(false) }, statusCode: 422);
                if (r.Seen is { Length: > 0 } s && s != plan.Stamp) return Results.Json(new { error = "file_changed", plan = plan.View(false) }, statusCode: 409);
                await m.PutAll(plan.Writes.Select(x => (x.Kind.Record, x.Item.Id, x.Remove ? "{}" : JsonSerializer.Serialize(x.Item.Value, x.Item.Value.GetType()), x.Remove)), ct);
                await m.Refresh(ct);
                await watches.Fresh(0, ct);
                foreach (var k in plan.Changes.Where(x => x.Action is "add" or "change" or "remove").GroupBy(x => x.Kind))
                {
                    var what = string.Join("; ", k.GroupBy(x => x.Action).Select(a => a.Key + ": " + string.Join(", ", a.Select(x => x.Name.Length > 0 ? x.Name : x.Id))));
                    await log.Add(c, "settings.import", k.Key, what.Length > 2000 ? what[..2000] + "…" : what);
                }

                return Results.Json(plan.View(true));
            }
            finally { One.Release(); }
        }).WithMetadata(new ConfigKeyAllowed(), new RequestSizeLimitAttribute(8 << 20));
        // Bu anahtar rolleri de yazabildiği için ancak her şeye yetkili biri oluşturabilir
        g.MapPost("/key", async (HttpContext c, MetaStore m, Activity log, KeyRequest r, CancellationToken ct) =>
        {
            c.Me();
            if (Perm.All.Any(p => !c.Actor().Can(p) || c.Actor().Scope(p).Limits is not null)) return Results.Json(new { error = "file_key_admin" }, statusCode: 403);
            if (r.Days is < 1 or > 3650) throw new ArgumentException("days_invalid");
            var (made, secret) = await m.CreateKey(new("", AccessEndpoints.Required(AccessEndpoints.Text(r.Name, 80), "name_required"), "config", "", "", default, c.Actor().Name, r.Days is { } d ? DateTime.UtcNow.AddDays(d) : null), ct);
            await log.Add(c, "key.create", made.Name, "config");
            return Results.Json(new { made.Id, made.Name, made.Expires, secret }, statusCode: 201);
        }).WithMetadata(new PersonOnly());
    }

    internal static async Task<JsonObject> Export(ConfigContext c, ConfigKind[] kinds, CancellationToken ct)
    {
        var file = new JsonObject { ["version"] = Version };
        var slots = new JsonArray();
        var skipped = new JsonArray();
        foreach (var k in kinds)
        {
            if (!May(c.Http, k)) { skipped.Add(k.Name); continue; }
            var items = await k.Load(c, ct);
            file[k.Name] = k.Single ? items[0].View : new JsonArray([.. items.Select(x => x.View)]);
            foreach (var x in items) foreach (var f in k.Secrets) if (x.View[f]?.GetValue<string>() is { } v && Slot().Match(v) is { Success: true } s) slots.Add(s.Groups[1].Value);
        }

        if (slots.Count > 0) file["placeholders"] = slots;
        if (skipped.Count > 0) file["skipped"] = skipped;
        return file;
    }

    /// <summary>Dosyayı sunucudakiyle karşılaştırır. Hiçbir şey yazmaz; bütün denetimler burada yapılır.</summary>
    internal static async Task<Plan> Compare(ConfigContext c, ClickHouse ch, FileRequest r, CancellationToken ct)
    {
        var file = r.File ?? throw new ArgumentException("file_format");
        if (file["version"] is not JsonValue v || !v.TryGetValue<int>(out var version) || version != Version) throw new ArgumentException("file_version");
        if (file.Any(x => x.Key is not ("version" or "placeholders" or "skipped" or "$schema") && ConfigKinds.All.All(k => k.Name != x.Key))) throw new ArgumentException("file_section");
        var plan = new Plan([], [], []);
        var now = new Dictionary<string, List<ConfigItem>>();
        var given = new Dictionary<string, List<(string Id, JsonObject? Body)>>();
        foreach (var k in ConfigKinds.All.Where(k => file[k.Name] is not null))
        {
            if (!May(c.Http, k)) { plan.Changes.Add(new(k.Name, "", "", "same", [], "file_forbidden")); continue; }
            now[k.Name] = await k.Load(c, ct);
            if (k.Single) { given[k.Name] = [(now[k.Name][0].Id, file[k.Name] as JsonObject)]; continue; }
            if (file[k.Name] is not JsonArray list) throw new ArgumentException("file_format");
            if (list.Count > MostItems) throw new ArgumentException("file_too_many");
            given[k.Name] = [.. list.Select(x => ((x as JsonObject)?["id"] is JsonValue i && i.TryGetValue<string>(out var id) ? id : "", x as JsonObject))];
        }

        // Silinecekler önce düşer: aynı adla yeni bir rol ya da ikinci bir sunucu kuralı yerine geçebilsin
        var gone = new List<(ConfigKind Kind, ConfigItem Item)>();
        foreach (var k in ConfigKinds.All.Reverse().Where(k => now.ContainsKey(k.Name) && !k.Single))
        {
            var ids = given[k.Name].Select(x => x.Id).ToHashSet();
            foreach (var x in now[k.Name].Where(x => !ids.Contains(x.Id)))
            {
                // Hazır roller ve hazır proje her sunucuda vardır; dosyada yazılmamaları silinmeleri demek değildir
                if (!r.Remove || x.Value is Project { Id: "" } || x.Value is Role role && Role.Defaults.Any(d => d.Id == role.Id)) { plan.Changes.Add(new(k.Name, x.Id, x.Name, "extra", [])); continue; }
                gone.Add((k, x));
                c.Meta.Assume(k.Record, x.Id, null);
            }
        }

        foreach (var k in ConfigKinds.All.Where(k => now.ContainsKey(k.Name)))
        {
            var seen = new HashSet<string>();
            foreach (var (id, body) in given[k.Name])
            {
                var old = now[k.Name].FirstOrDefault(x => x.Id == id);
                var name = body?["name"] is JsonValue n && n.TryGetValue<string>(out var s) ? s : old?.Name ?? "";
                void Bad(string e) => plan.Changes.Add(new(k.Name, id, name, old is null ? "add" : "change", [], e));
                if (body is null) { Bad("file_item"); continue; }
                if (!IdFormat().IsMatch(id)) { Bad("file_id"); continue; }
                if (!seen.Add(id)) { Bad("file_twice"); continue; }
                var item = body.DeepClone().AsObject();
                if (!k.Single) item.Remove("id");
                // Yazılmamış "enabled" kapalı demek olmasın
                if (k.Name is "channels" or "rules" or "processing" or "uptime" or "slos" or "reports" && !item.Any(x => x.Key.Equals("enabled", StringComparison.OrdinalIgnoreCase))) item["enabled"] = true;
                var missing = false;
                foreach (var f in k.Secrets)
                {
                    if (item[f] is not JsonValue sv || !sv.TryGetValue<string>(out var text) || Slot().Match(text) is not { Success: true } slot) continue;
                    var key = slot.Groups[1].Value;
                    // Kayıtlı değer ancak kaydın kendi yer tutucusunda korunur; başka ad yazılmışsa değeri istenir
                    var kept = old?.View[f]?.GetValue<string>() == text;
                    var value = r.Secrets?.GetValueOrDefault(key);
                    plan.Placeholders.Add(new(key, k.Name, id, value is { Length: > 0 } ? "given" : kept ? "kept" : "missing"));
                    if (value is { Length: > 0 }) item[f] = value;
                    else if (kept) item[f] = "";
                    else missing = true;
                }

                if (missing)
                {
                    Bad("file_secret_missing");
                    // Kurallar bu kanalı bulamadı diye ayrıca hata vermesin
                    if (k.Record == "channel") c.Meta.Assume("channel", id, new Channel(id, "webhook", name, false, "", ""));
                    continue;
                }

                try
                {
                    var next = k.Build(c, id, old, item);
                    if (k.Record == "search" && old is null && await c.Meta.Get("search", id, ct) is not null) { Bad("file_private"); continue; }
                    if (k.Record == Watches.Kind && old is null && await c.Meta.Get(Watches.Kind, id, ct) is not null) { Bad("file_id_used"); continue; }
                    c.Meta.Assume(k.Record, k.Record == "project" ? Project.Stored(id) : id, next.Value);
                    var fields = Fields(old?.View, next.View);
                    if (old?.Value is Channel a && next.Value is Channel b) foreach (var (field, was, now_) in new[] { ("target", a.Target, b.Target), ("secret", a.Secret, b.Secret), ("headers", a.Headers, b.Headers), ("body", a.Body, b.Body) }) if (fields.All(x => x.Name != field) && c.Protector.Reveal(was) != c.Protector.Reveal(now_)) fields.Add(new(field, null, null));
                    if (old?.Value is Watch { Target: { } was2 } && next.Value is Watch { Target: { } now2 } && was2.Url != now2.Url && fields.All(x => x.Name != "url")) fields.Add(new("url", null, null));
                    plan.Changes.Add(new(k.Name, id, next.Name, old is null ? "add" : fields.Count > 0 ? "change" : "same", fields));
                    if (old is null || fields.Count > 0) plan.Writes.Add((k, next, false));
                }
                catch (QuerySyntaxException) { Bad("file_query"); }
                catch (ArgumentException e) { Bad(e.Message); }
                catch (JsonException e) { Bad("file_field:" + (e.Path is { Length: > 2 } path ? path[2..] : Unknown(e.Message))); }
            }
        }

        foreach (var k in ConfigKinds.All.Where(k => now.ContainsKey(k.Name) && !k.Single))
        {
            var left = now[k.Name].Select(x => x.Id).Except(gone.Where(x => x.Kind == k).Select(x => x.Item.Id)).Union(given[k.Name].Select(x => x.Id)).Count();
            if (left > k.Most) plan.Changes.Add(new(k.Name, "", "", "add", [], k.Name == "processing" ? "processing_too_many" : "file_limit"));
        }

        foreach (var (k, x) in gone)
        {
            plan.Changes.Add(new(k.Name, x.Id, x.Name, "remove", [], k.Keep is null ? null : await k.Keep(c, ch, x, ct)));
            plan.Writes.Add((k, x, true));
        }

        return plan;
    }

    private static string Unknown(string message) => message.Split('\'') is [_, var name, ..] ? name : "";

    internal static List<FieldChange> Fields(JsonObject? a, JsonObject b)
    {
        var l = new List<FieldChange>();
        if (a is null) return l;
        foreach (var k in a.Select(x => x.Key).Union(b.Select(x => x.Key))) if (!JsonNode.DeepEquals(a[k], b[k])) l.Add(new(k, a[k]?.DeepClone(), b[k]?.DeepClone()));
        return l;
    }
}
