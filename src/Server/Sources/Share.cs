using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LogServer.Access;
using LogServer.Ai;
using LogServer.Ingest;
using LogServer.Query;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Sources;

/// <param name="MaxDays">Bir bağlantının en uzun ömrü.</param>
public sealed record Sharing(bool Enabled = false, int MaxDays = 30);

/// <summary>
/// Oturum açmadan görülen, süreli, salt okunur bağlantı. O andaki görüntü saklanır ve sayfa yalnızca ondan çizilir:
/// bağlantıyı alan kişi başka hiçbir kayda ulaşamaz. Anahtarın kendisi saklanmaz, yalnızca özeti durur.
/// </summary>
public static class Share
{
    private const int MaxBytes = 3 << 20;

    public static async Task<Sharing> Rules(MetaStore m, CancellationToken ct) => await m.Get("setting", "sharing", ct) is { } v ? v.Deserialize<Sharing>()! : new();
    internal static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(token)));

    public sealed record ShareRequest(string? Kind, string? Id = null, int Days = 7, string? From = null, string? To = null, string? Service = null, string? Env = null, string? Version = null);
    public sealed record SharingRequest(bool Enabled, int MaxDays);

    public static void Map(WebApplication app)
    {
        app.MapGet("/s/{token}", Page);
        app.MapPost("/api/shares", Create).Need(Perm.Share);
        app.MapGet("/api/shares", async (HttpContext c, ClickHouse ch, MetaStore m, CancellationToken ct) =>
        {
            var every = c.Actor().Can(Perm.Settings);
            var rows = await ch.Query($"SELECT id, kind, title, project, service, actor_name, created, expires FROM {ch.Db}.shares FINAL WHERE revoked = 0 AND expires > now64(3) AND ({{all:UInt8}} = 1 OR actor = {{me:String}}) ORDER BY created DESC LIMIT 500", new Dictionary<string, object> { ["all"] = every ? 1 : 0, ["me"] = c.Actor().Id }, ct);
            return Results.Json(new { rules = await Rules(m, ct), every, shares = rows.Select(r => new { id = Str(r, "id"), kind = Str(r, "kind"), title = Str(r, "title"), project = Str(r, "project"), service = Str(r, "service"), by = Str(r, "actor_name"), created = Time(r, "created"), expires = Time(r, "expires") }) });
        }).Need(Perm.Share);
        app.MapDelete("/api/shares/{id}", async (HttpContext c, ClickHouse ch, Activity log, string id, CancellationToken ct) =>
        {
            var r = (await ch.Query($"SELECT id, hash, kind, title, project, service, actor, actor_name, created, expires FROM {ch.Db}.shares FINAL WHERE id = {{id:String}} AND revoked = 0", new Dictionary<string, object> { ["id"] = id }, ct)).FirstOrDefault();
            if (r.ValueKind != JsonValueKind.Object || Str(r, "actor") != c.Actor().Id && !c.Actor().Can(Perm.Settings)) throw new KeyNotFoundException();
            await Write(ch, id, Str(r, "hash"), Str(r, "kind"), Str(r, "title"), Str(r, "project"), Str(r, "service"), Str(r, "actor"), Str(r, "actor_name"), Time(r, "created"), Time(r, "expires"), true, "", ct);
            await log.Add(c, "share.delete", Str(r, "title"));
            return Results.NoContent();
        }).Need(Perm.Share);
        app.MapPut("/api/settings/sharing", async (HttpContext c, MetaStore m, Activity log, SharingRequest r, CancellationToken ct) =>
        {
            if (r.MaxDays is < 1 or > 365) throw new ArgumentException("share_days");
            await m.Put("setting", "sharing", JsonSerializer.Serialize(new Sharing(r.Enabled, r.MaxDays)), ct);
            await log.Add(c, "settings.sharing", r.Enabled ? "on" : "off", $"{r.MaxDays}");
            return Results.NoContent();
        }).Need(Perm.Settings);
    }

    private static Task Write(ClickHouse ch, string id, string hash, string kind, string title, string project, string service, string actor, string name, DateTime created, DateTime expires, bool revoked, string data, CancellationToken ct)
    {
        static string D(DateTime d) => d.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
        var row = JsonSerializer.Serialize(new { id, hash, kind, title, project, service, actor, actor_name = name, created = D(created), expires = D(expires), revoked = revoked ? 1 : 0, data }, Json.Relaxed);
        return ch.Execute($"INSERT INTO {ch.Db}.shares (id, hash, kind, title, project, service, actor, actor_name, created, expires, revoked, data) FORMAT JSONEachRow\n{row}", ct);
    }

    /// <summary>Paylaşılan paketin okuyabileceği yer: okunan her yer paylaşılabiliyorsa hepsi, yoksa yalnızca istenen servis. null: paylaşılamaz.</summary>
    internal static Scope? Narrow(Scope may, Scope reads, string project, string service) =>
        may.Covers(reads) ? reads : service.Length > 0 && project != "*" && may.Allows(project, service) && reads.Allows(project, service) ? new([new(project, [service])]) : null;

    private static async Task<IResult> Create(HttpContext c, ClickHouse ch, MetaStore m, LogQueries q, Stacks stacks, Pipeline pipe, Sso sso, Activity log, ShareRequest r, CancellationToken ct)
    {
        var rules = await Rules(m, ct);
        if (!rules.Enabled) throw new ArgumentException("share_off");
        if (r.Days < 1 || r.Days > rules.MaxDays) throw new ArgumentException("share_days");
        var may = c.Actor().Scope(Perm.Share);
        string title, project, service, data;
        if (r.Kind == "log")
        {
            if (!ulong.TryParse(r.Id, out var id) || await q.Get(id, ct) is not { } row) throw new KeyNotFoundException();
            (project, service) = (Str(row, "project"), Str(row, "service"));
            if (!may.Allows(project, service)) throw new ArgumentException("out_of_scope");
            var s = await stacks.Read(row, ct);
            title = Str(row, "message");
            // Kaynak kodun kendisi ve depo adresi dışarı çıkmaz; yalnızca dosya ve satır
            data = JsonSerializer.Serialize(new { log = row, stack = Stacks.Text(s) }, Json.Relaxed);
        }
        else if (r.Kind == "incident")
        {
            (project, service) = (c.Items["project"] as string ?? "*", AccessEndpoints.Text(r.Service, 200));
            // İstek zinciri ve eski çözümler başka servisleri de anlatır; paket yalnızca paylaşılabilen yerden kurulur
            var packets = ActivatorUtilities.CreateInstance<IncidentPacketBuilder>(c.RequestServices, new LogQueries(ch, Narrow(may, c.Reads(), project, service) ?? throw new ArgumentException("out_of_scope")));
            var now = DateTime.UtcNow;
            var (text, d) = await packets.Build(new(TimeArg.Parse(r.From, now), TimeArg.Parse(r.To, now), r.Service, r.Env, r.Version, 6000, Code: false), ct);
            title = d.GetProperty("patterns") is var p && p.GetArrayLength() > 0 ? Str(p[0].GetProperty("pattern"), "template") : service;
            data = JsonSerializer.Serialize(new { text = pipe.Masker.Output(text), from = d.GetProperty("from"), to = d.GetProperty("to"), patterns = p.EnumerateArray().Take(20).Select(x => x.GetProperty("pattern")).Select(x => new { level = Str(x, "level"), service = Str(x, "service"), template = Str(x, "template"), count = Str(x, "count"), first = Str(x, "first_seen"), version = Str(x, "first_version"), file = Str(x, "source_file"), line = Str(x, "source_line"), function = Str(x, "source_function") }) }, Json.Relaxed);
        }
        else throw new ArgumentException("share_kind");

        if (Encoding.UTF8.GetByteCount(data) > MaxBytes) throw new ArgumentException("share_large");
        title = title.Split('\n')[0] is { Length: > 200 } t ? t[..200] : title.Split('\n')[0];
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        var share = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        var expires = DateTime.UtcNow.AddDays(r.Days);
        await Write(ch, share, Hash(token), r.Kind, title, project, service, c.Actor().Id, c.Actor().Name, DateTime.UtcNow, expires, false, data, ct);
        await log.Add(c, "share.create", title, $"{r.Kind}, {r.Days}d");
        return Results.Json(new { id = share, url = $"{sso.PublicUrl(c)}/s/{token}", expires }, statusCode: 201);
    }

    private static async Task Page(HttpContext c, ClickHouse ch, MetaStore m, string token, CancellationToken ct)
    {
        var h = c.Response.Headers;
        h["Content-Security-Policy"] = "default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'; sandbox";
        h["X-Robots-Tag"] = "noindex, nofollow, noarchive";
        h["Referrer-Policy"] = "no-referrer";
        h.CacheControl = "no-store";
        h["Cross-Origin-Resource-Policy"] = "same-origin";
        c.Response.ContentType = "text/html; charset=utf-8";
        var w = Words.For(c.Request.Headers.AcceptLanguage.ToString());
        JsonElement r = default;
        if (token.Length == 48 && token.All(char.IsAsciiHexDigitLower) && (await Rules(m, ct)).Enabled)
            r = (await ch.Query($"SELECT kind, title, created, expires, data FROM {ch.Db}.shares FINAL WHERE hash = {{h:String}} AND revoked = 0 AND expires > now64(3) LIMIT 1", new Dictionary<string, object> { ["h"] = Hash(token) }, ct)).FirstOrDefault();
        // Süresi dolan, kaldırılan ve hiç olmayan bağlantı aynı cevabı alır
        if (r.ValueKind != JsonValueKind.Object) { c.Response.StatusCode = 404; await c.Response.WriteAsync(Html(w, w.Gone, $"<h1>{E(w.Gone)}</h1><p class=\"soft\">{E(w.GoneText)}</p>"), ct); return; }
        var d = JsonSerializer.Deserialize<JsonElement>(Str(r, "data"));
        var note = $"<p class=\"soft\">{E(w.Frozen)} {E(When(Time(r, "created")))} · {E(w.Until)} {E(When(Time(r, "expires")))}</p>";
        await c.Response.WriteAsync(Html(w, Str(r, "title"), Str(r, "kind") == "log" ? Log(w, d, note) : Incident(w, d, note)), ct);
    }

    private static string E(string s) => WebUtility.HtmlEncode(s);
    private static string When(DateTime d) => d.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC";
    private static string Level(string l) => l is "error" or "fatal" ? "bad" : l == "warn" ? "warn" : "calm";

    internal static string Log(Words w, JsonElement d, string note)
    {
        var x = d.GetProperty("log");
        var b = new StringBuilder($"<p><span class=\"tag {Level(Str(x, "level"))}\">{E(Str(x, "level"))}</span></p><h1>{E(Str(x, "message"))}</h1>{note}<dl>");
        void Row(string k, string v) { if (v.Length > 0) b.Append($"<dt>{E(k)}</dt><dd>{E(v)}</dd>"); }
        Row(w.Time, When(Time(x, "ts")));
        foreach (var (k, name) in new[] { ("service", w.Service), ("env", w.Env), ("host", w.Host), ("version", w.Version), ("commit", "Commit"), ("trace_id", "TraceId"), ("exception_type", w.Error) }) Row(name, Str(x, k));
        b.Append("</dl>");
        if (Str(d, "stack") is { Length: > 0 } s) b.Append($"<h2>Stack trace</h2><pre>{E(s)}</pre>");
        var attrs = x.TryGetProperty("attrs", out var a) && a.ValueKind == JsonValueKind.Object ? a.EnumerateObject().ToList() : [];
        if (attrs.Count > 0) { b.Append($"<h2>{E(w.Properties)}</h2><dl>"); foreach (var p in attrs) Row(p.Name, p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : p.Value.GetRawText()); b.Append("</dl>"); }
        return b.ToString();
    }

    internal static string Incident(Words w, JsonElement d, string note)
    {
        var b = new StringBuilder($"<h1>{E(w.Incident)}</h1><p>{E(When(Time(d, "from")))} – {E(When(Time(d, "to")))}</p>{note}");
        foreach (var p in d.GetProperty("patterns").EnumerateArray())
        {
            b.Append($"<section><p><span class=\"tag {Level(Str(p, "level"))}\">{E(Str(p, "level"))}</span> <b>{E(Str(p, "service"))}</b> <span class=\"soft\">{E(Str(p, "version"))}</span></p><p class=\"mono\">{E(Str(p, "template"))}</p>");
            if (Str(p, "file").Length > 0) b.Append($"<p class=\"mono soft\">{E(Str(p, "file"))}:{E(Str(p, "line"))} {E(Str(p, "function"))}</p>");
            b.Append($"<p class=\"soft\">{E(w.Count)} {E(Str(p, "count"))} · {E(w.First)} {E(When(Time(p, "first")))}</p></section>");
        }

        return b.Append($"<h2>{E(w.Packet)}</h2><pre>{E(Str(d, "text"))}</pre>").ToString();
    }

    private static string Html(Words w, string title, string body) => $$$"""
        <!doctype html><html lang="{{{w.Code}}}"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta name="robots" content="noindex,nofollow"><meta name="color-scheme" content="light dark"><title>{{{E(title)}}} · {{{E(Settings.Brand)}}}</title><style>
        :root{--bg:#f6f6f6;--card:#fff;--soft:#666;--text:#1a1a1a;--fill:#efefef}@media(prefers-color-scheme:dark){:root{--bg:#141414;--card:#1d1d1d;--soft:#a3a3a3;--text:#ededed;--fill:#282828}}
        *{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--text);font:15px/1.55 system-ui,sans-serif}main{padding:clamp(16px,3vw,40px);display:grid;gap:14px;max-width:1400px;margin:auto}main>*{min-width:0;margin:0}
        h1{font-size:20px;line-height:1.35;overflow-wrap:anywhere}h2{font-size:15px;margin-top:10px}p{margin:0;overflow-wrap:anywhere}.soft{color:var(--soft)}.mono,pre,dd{font-family:ui-monospace,Consolas,monospace;font-size:13px}
        pre{background:var(--card);border-radius:12px;padding:16px;overflow:auto;white-space:pre-wrap;overflow-wrap:anywhere}dl{background:var(--card);border-radius:12px;padding:14px 16px;display:grid;grid-template-columns:minmax(90px,200px) 1fr;gap:8px 16px}dt{color:var(--soft);overflow-wrap:anywhere}dd{margin:0;overflow-wrap:anywhere;white-space:pre-wrap}
        section{background:var(--card);border-radius:12px;padding:14px 16px;display:grid;gap:4px}.tag{background:var(--fill);border-radius:6px;padding:2px 8px;font-size:13px}.bad{background:#c0362c;color:#fff}.warn{background:#8a5a00;color:#fff}
        </style></head><body><main>{{{body}}}</main></body></html>
        """;

    /// <summary>Sayfayı açanın oturumu yoktur; dil tarayıcısından okunur.</summary>
    internal sealed record Words(string Code, string Gone, string GoneText, string Frozen, string Until, string Time, string Service, string Env, string Host, string Version, string Error, string Properties, string Incident, string Count, string First, string Packet)
    {
        private static readonly Words En = new("en", "This link does not work", "It has expired, was removed, or was never valid. Ask the person who sent it for a new one.", "Read-only copy made at", "link works until", "Time", "Service", "Environment", "Host", "Version", "Error type", "Properties", "Incident", "Count", "First seen", "Full evidence");
        private static readonly Words[] Other =
        [
            new("tr", "Bu bağlantı çalışmıyor", "Süresi dolmuş, kaldırılmış ya da hiç var olmamış olabilir. Gönderen kişiden yenisini iste.", "Salt okunur kopya, alındığı an:", "bağlantının son günü:", "Zaman", "Servis", "Ortam", "Sunucu", "Sürüm", "Hata türü", "Özellikler", "Olay", "Sayı", "İlk görülme", "Bütün kanıtlar"),
            new("zh", "此链接无法使用", "链接已过期、已被移除或从未有效。请向发送者索取新链接。", "只读副本，生成于", "链接有效期至", "时间", "服务", "环境", "主机", "版本", "错误类型", "属性", "事件", "次数", "首次出现", "完整证据"),
            new("fr", "Ce lien ne fonctionne pas", "Il a expiré, a été supprimé ou n'a jamais été valide. Demandez-en un nouveau à la personne qui l'a envoyé.", "Copie en lecture seule créée le", "lien valable jusqu'au", "Heure", "Service", "Environnement", "Hôte", "Version", "Type d'erreur", "Propriétés", "Incident", "Nombre", "Première apparition", "Éléments complets"),
        ];
        public static Words For(string accept) => accept.Split(',').Select(x => x.Trim()).Select(x => x.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? En : Other.FirstOrDefault(o => x.StartsWith(o.Code, StringComparison.OrdinalIgnoreCase))).FirstOrDefault(x => x is not null) ?? En;
    }
}
