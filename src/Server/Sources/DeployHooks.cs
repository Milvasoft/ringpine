using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LogServer.Access;
using LogServer.Ingest;
using LogServer.Query;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Sources;

/// <summary>GitHub, GitLab ya da Azure DevOps'tan gelen haberleri deploy kaydına çeviren adres.</summary>
/// <param name="Services">Bu depodan çıkan servisler; her deploy hepsine yazılır.</param>
/// <param name="Env">Boşsa haberdeki ortam adı kullanılır.</param>
/// <param name="Branch">İş akışı haberlerinde yalnızca bu dal sayılır; boşsa deponun ana dalı.</param>
/// <param name="Workflow">Yalnızca bu adı taşıyan iş akışı; boşsa iş akışları deploy sayılmaz, çünkü çoğu yalnızca testtir.</param>
/// <param name="DropV">"v1.2.0" etiketi "1.2.0" sürümü olarak yazılır.</param>
/// <param name="Pipelines">Azure DevOps: hangi pipeline hangi servisleri çıkarır. Listede olmayan pipeline sayılmaz.</param>
public sealed record Hook(string Id, string Name, string Kind, string Project, string[] Services, string Env, string Branch, string Workflow, bool DropV, string Secret, bool Enabled, DateTime Created, string By, Dictionary<string, string[]>? Pipelines = null);

public sealed record Commit(string Sha, string Author, string Message, string Url, DateTime At, string[] Files);
public sealed record Suspected(string Sha, string Author, string Message, string Url, DateTime At, string[] Files, double Score);

/// <summary>Haberlerle gelen commit'ler. Hangi commit'in hangi dosyayı değiştirdiği yalnızca buradan bilinir.</summary>
public sealed class Commits(ClickHouse ch, MetaStore meta, CodeLinks links)
{
    private readonly ClickHouse _ch = ch;
    private readonly MetaStore _meta = meta;
    private readonly CodeLinks _links = links;

    public async Task Add(string hook, string branch, List<Commit> list, CancellationToken ct)
    {
        // Yeniden yollanan haber eski commit'leri en sona taşırdı; bilinen commit ilk geldiği sırada kalır
        if (list.Count > 0) list = Unknown(list, (await _ch.Query($"SELECT DISTINCT sha FROM {_ch.Db}.commits WHERE hook = {{h:String}} AND branch = {{b:String}} AND sha IN {{s:Array(String)}}", new Dictionary<string, object> { ["h"] = hook, ["b"] = branch, ["s"] = list.Select(c => c.Sha).ToList() }, ct)).Select(r => Str(r, "sha")));
        if (list.Count == 0) return;
        // Sıra, geliş sırasıdır: commit saati yazanın bilgisayarına aittir ve geriye gidebilir
        var seq = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;
        var rows = string.Join('\n', list.Select((c, i) => JsonSerializer.Serialize(new { hook, branch, sha = c.Sha, author = c.Author, message = c.Message, url = c.Url, at = c.At.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture), seq = seq + i, files = c.Files }, Json.Relaxed)));
        await _ch.Execute($"INSERT INTO {_ch.Db}.commits (hook, branch, sha, author, message, url, at, seq, files) FORMAT JSONEachRow\n{rows}", ct);
    }

    internal static List<Commit> Unknown(List<Commit> list, IEnumerable<string> known) { var k = known.ToHashSet(); return [.. list.Where(c => k.Add(c.Sha))]; }

    /// <summary>Bir deploy ile öncekinin arasındaki commit'ler, yeniden eskiye.</summary>
    public async Task<List<Commit>> Between(Deploy d, CancellationToken ct)
    {
        var hooks = (await DeployHooks.All(_meta, ct)).Where(h => h.Project == d.Project && h.Services.Contains(d.Service)).Select(h => h.Id).ToList();
        if (hooks.Count == 0) return [];
        async Task<(long Seq, string Hook, string Branch)?> Place(string sha)
        {
            if (sha.Length < 7) return null;
            var r = await _ch.Query($"SELECT seq, hook, branch FROM {_ch.Db}.commits FINAL WHERE hook IN {{h:Array(String)}} AND startsWith(sha, {{s:String}}) ORDER BY seq DESC LIMIT 1", new Dictionary<string, object> { ["h"] = hooks, ["s"] = sha.ToLowerInvariant() }, ct);
            return r.Count == 0 ? null : ((long)long.Parse(Str(r[0], "seq")), Str(r[0], "hook"), Str(r[0], "branch"));
        }

        var last = await Place(d.Commit);
        if (d.Commit.Length > 0 && last is null) return []; // bu commit hiç bildirilmedi; tahmin edilmez
        var first = await Place(d.PreviousCommit);
        var a = new Dictionary<string, object> { ["h"] = last is { } l ? [l.Hook] : hooks, ["b"] = last?.Branch ?? "", ["to"] = last?.Seq ?? new DateTimeOffset(d.Time).ToUnixTimeMilliseconds() * 1000, ["from"] = first is { } p && (last is null || p.Hook == last.Value.Hook) ? p.Seq : new DateTimeOffset(d.Time.AddDays(-14)).ToUnixTimeMilliseconds() * 1000 };
        return [.. (await _ch.Query($"SELECT sha, author, message, url, at, files FROM {_ch.Db}.commits FINAL WHERE hook IN {{h:Array(String)}} AND ({{b:String}} = '' OR branch = {{b:String}}) AND seq <= {{to:UInt64}} AND seq > {{from:UInt64}} ORDER BY seq DESC LIMIT 300", a, ct))
            .Select(r => new Commit(Str(r, "sha"), Str(r, "author"), Str(r, "message"), Str(r, "url"), Time(r, "at"), [.. r.GetProperty("files").EnumerateArray().Select(f => f.GetString()!)]))];
    }

    public async Task<List<Suspected>> Suspects(Deploy d, IReadOnlyList<Frame> frames, CancellationToken ct)
    {
        var r = Rank(await Between(d, ct), frames);
        if (r.Count == 0 || r.All(x => x.Url.Length > 0)) return r;
        var repo = CodeLinks.For(await _links.All(ct), d.Project, d.Service);
        return [.. r.Select(x => x.Url.Length > 0 ? x : x with { Url = CodeLinks.Commit(repo, x.Sha) })];
    }

    /// <summary>Değiştirdiği dosya stack'te geçen commit'ler; hataya yakın satır ve tam yol daha çok sayılır.</summary>
    internal static List<Suspected> Rank(List<Commit> commits, IReadOnlyList<Frame> frames)
    {
        var at = frames.Where(f => f.Own && f.File.Length > 0).Select(f => f.File.Replace('\\', '/').TrimStart('/')).Distinct().Take(15).ToList();
        var r = new List<Suspected>();
        foreach (var c in commits)
        {
            double score = 0;
            var files = new List<string>();
            foreach (var f in c.Files)
            {
                var best = 0.0;
                for (var i = 0; i < at.Count; i++) best = Math.Max(best, Same(at[i], f) / (1 + i * 0.4));
                if (best > 0) { score += best; files.Add(f); }
            }

            if (score > 0) r.Add(new(c.Sha, c.Author, c.Message, c.Url, c.At, [.. files.Take(5)], Math.Round(score, 2)));
        }

        // Eşit puanda son commit önce gelir; liste zaten yeniden eskiye
        return [.. r.OrderByDescending(x => x.Score).Take(5)];
    }

    /// <summary>3: biri diğerinin sonu; 1: yalnızca dosya adı aynı.</summary>
    private static double Same(string a, string b)
    {
        static bool End(string x, string y) => x.EndsWith("/" + y, StringComparison.OrdinalIgnoreCase);
        if (a.Equals(b, StringComparison.OrdinalIgnoreCase) || a.Contains('/') && End(b, a) || b.Contains('/') && End(a, b)) return 3;
        return Path.GetFileName(a).Equals(Path.GetFileName(b), StringComparison.OrdinalIgnoreCase) ? 1 : 0;
    }

    /// <summary>Olay paketindeki yeni hatalara şüpheli commit'leri ekler.</summary>
    public async Task Improve(List<JsonElement> patterns, List<JsonElement>[] samples, List<Deploy> deploys, CancellationToken ct)
    {
        if (deploys.Count == 0 || (await DeployHooks.All(_meta, ct)).Count == 0) return;
        for (var i = 0; i < samples.Length && i < patterns.Count; i++)
        {
            var p = patterns[i];
            if (Num(p, "is_new") == 0 || deploys.FirstOrDefault(d => d.Project == Str(p, "project") && d.Service == Str(p, "service") && d.Version == Str(p, "first_version")) is not { } d) continue;
            List<Frame> frames = [new("", Str(p, "source_file"), (int)Num(p, "source_line"), Own: true), .. samples[i].Count > 0 ? Stacks.Parse(Str(samples[i][0], "exception")).Where(f => f.Own) : []];
            var found = await Suspects(d, frames, ct);
            if (found.Count == 0) continue;
            var o = JsonObject.Create(p)!;
            o["suspects"] = JsonSerializer.SerializeToNode(found.Take(3).Select(x => new { sha = x.Sha, author = x.Author, message = x.Message, url = x.Url, at = x.At, files = x.Files }), Json.Relaxed);
            patterns[i] = JsonSerializer.SerializeToElement(o, Json.Relaxed);
        }
    }
}

public static class DeployHooks
{
    private const int MaxBody = 12 << 20;
    // İmza ancak gövde okununca denetlenir; kimliği belirsiz istekler belleği dolduramasın
    private static readonly SemaphoreSlim Reading = new(4, 4);

    public static async Task<List<Hook>> All(MetaStore m, CancellationToken ct) => [.. (await m.List("hook", ct)).Select(x => x.Value.Deserialize<Hook>()!)];

    public sealed record Release(string Version, string Commit, string Env, string Url, string Message, DateTime Time);
    /// <param name="Note">Haberin sonucu: deploy, commits, ping ya da neden sayılmadığı.</param>
    internal sealed record Result(string Note, Release? Release = null, List<Commit>? Commits = null, string Branch = "", string[]? Services = null, string Pipeline = "");

    private static JsonElement At(JsonElement e, params string[] path) { foreach (var p in path) if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(p, out e)) return default; return e; }
    private static string S(JsonElement e, params string[] path) => At(e, path) is { ValueKind: JsonValueKind.String } v ? v.GetString()! : "";
    private static string Cut(string s, int n) { s = s.Split('\n')[0].Trim(); return s.Length > n ? s[..n] : s; }
    private static string Web(string s) => s.Length <= 1000 && Uri.TryCreate(s, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? s : "";
    private static string Sha(string s) => s.Length is >= 7 and <= 64 && s.All(char.IsAsciiHexDigit) ? s.ToLowerInvariant() : "";
    // GitLab "2026-01-02 03:04:05 UTC" yazar
    private static DateTime When(string s) => DateTime.TryParse(s.EndsWith(" UTC", StringComparison.Ordinal) ? s[..^4] + "Z" : s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) && t <= DateTime.UtcNow.AddMinutes(5) ? t : DateTime.UtcNow;

    internal static Result Read(Hook h, string kind, JsonElement b)
    {
        string Version(string v) => Cut(h.DropV && v.Length > 1 && v[0] is 'v' or 'V' && char.IsAsciiDigit(v[1]) ? v[1..] : v, 200);
        static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;
        List<Commit> Pushed() => [.. At(b, "commits") is { ValueKind: JsonValueKind.Array } l ? l.EnumerateArray().Take(300).Select(c => new Commit(Sha(S(c, "id")), Cut(S(c, "author", "name"), 120), Cut(S(c, "message"), 300), Web(S(c, "url")), When(S(c, "timestamp")),
            [.. new[] { "added", "modified", "removed" }.SelectMany(k => At(c, k) is { ValueKind: JsonValueKind.Array } f ? f.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!) : []).Where(x => x.Length is > 0 and <= 500).Distinct().Take(1000)])).Where(c => c.Sha.Length > 0) : []];
        static string Branch(string r) => r.StartsWith("refs/heads/", StringComparison.Ordinal) ? r[11..] : "";
        Result Push() => Branch(S(b, "ref")) is { Length: > 0 } br ? new("commits", Commits: Pushed(), Branch: br) : new("tag");
        Result Made(Release r) => r.Version.Length == 0 ? new("no version") : new("deploy", r);

        if (h.Kind == "github")
            switch (kind)
            {
                case "ping": return new("ping");
                case "push": return Push();
                case "release":
                    if (S(b, "action") != "published" || At(b, "release", "draft").ValueKind == JsonValueKind.True) return new("release not published");
                    return Made(new(Version(S(b, "release", "tag_name")), Sha(S(b, "release", "target_commitish")), h.Env, Web(S(b, "release", "html_url")), Cut(S(b, "release", "name"), 300), When(S(b, "release", "published_at"))));
                case "deployment":
                case "deployment_status":
                    // "deployment" yalnızca başladığını söyler; başarısız olabilir
                    if (kind == "deployment" || S(b, "deployment_status", "state") != "success") return new("deployment not finished");
                    var sha = Sha(S(b, "deployment", "sha"));
                    var name = S(b, "deployment", "ref");
                    // ref bir dal da olabilir; o zaman sürüm commit'in kısasıdır
                    return Made(new(name.Any(char.IsAsciiDigit) && name.Contains('.') ? Version(name) : Short(sha), sha, h.Env.Length > 0 ? h.Env : Cut(S(b, "deployment", "environment"), 100), Web(S(b, "deployment_status", "log_url")), Cut(S(b, "deployment", "description"), 300), When(S(b, kind, "created_at"))));
                case "workflow_run":
                    var run = At(b, "workflow_run");
                    if (h.Workflow.Length == 0 || !S(run, "name").Equals(h.Workflow, StringComparison.OrdinalIgnoreCase)) return new("other workflow");
                    if (S(b, "action") != "completed" || S(run, "conclusion") != "success") return new("workflow did not succeed");
                    if (S(run, "head_branch") != (h.Branch.Length > 0 ? h.Branch : S(b, "repository", "default_branch"))) return new("other branch");
                    return Made(new(Short(Sha(S(run, "head_sha"))), Sha(S(run, "head_sha")), h.Env, Web(S(run, "html_url")), Cut(S(run, "head_commit", "message"), 300), When(S(run, "updated_at"))));
                default: return new("not used");
            }

        if (h.Kind == "azure")
        {
            if (S(b, "eventType") != "build.complete") return new("not used");
            var build = At(b, "resource");
            var name = Cut(S(build, "definition", "name"), 200);
            if ((h.Pipelines ?? []).FirstOrDefault(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value is not { } services) return new("pipeline not listed", Pipeline: name);
            // Kaynak sürümü 1.0 sonucu "status" alanına, 2.0 "result" alanına yazar
            if ((S(build, "result") is { Length: > 0 } done ? done : S(build, "status")) != "succeeded") return new("workflow did not succeed", Pipeline: name);
            if (S(build, "reason") == "pullRequest" || h.Branch.Length > 0 && Branch(S(build, "sourceBranch")) != h.Branch) return new("other branch", Pipeline: name);
            var commit = Sha(S(build, "sourceVersion") is { Length: > 0 } sv ? sv : S(build, "sourceGetVersion").Split(':')[^1]);
            // Yeni kapsayıcı pipeline bitmeden çalışmaya başlar; başlangıç saati alınmazsa ilk hataları deploy'dan önce görünürdü
            return Made(new(commit.Length > 0 ? Short(commit) : Version(S(build, "buildNumber")), commit, h.Env, Web(S(build, "_links", "web", "href")), Cut(S(build, "triggerInfo", "ci.message"), 300), When(S(build, "startTime")))) with { Services = services, Pipeline = name };
        }

        switch (S(b, "object_kind"))
        {
            case "push": return Push();
            case "release":
                if (S(b, "action") != "create") return new("release not published");
                return Made(new(Version(S(b, "tag")), Sha(S(b, "commit", "id")), h.Env, Web(S(b, "url")), Cut(S(b, "name"), 300), When(S(b, "released_at"))));
            case "deployment":
                if (S(b, "status") != "success") return new("deployment not finished");
                var url = S(b, "commit_url");
                var full = Sha(url[(url.LastIndexOf('/') + 1)..]) is { Length: > 0 } x ? x : Sha(S(b, "short_sha"));
                var r = S(b, "ref");
                return Made(new(r.Any(char.IsAsciiDigit) && r.Contains('.') ? Version(r) : Short(full), full, h.Env.Length > 0 ? h.Env : Cut(S(b, "environment"), 100), Web(S(b, "deployable_url")), Cut(S(b, "commit_title"), 300), DateTime.UtcNow));
            case "pipeline":
                // GitLab'da iş akışı adı yoktur; "Workflow" doluysa ana daldaki başarılı pipeline deploy sayılır
                if (h.Workflow.Length == 0) return new("other workflow");
                if (S(b, "object_attributes", "status") != "success") return new("workflow did not succeed");
                if (S(b, "object_attributes", "name") is { Length: > 0 } pn && !pn.Equals(h.Workflow, StringComparison.OrdinalIgnoreCase)) return new("other workflow");
                if (S(b, "object_attributes", "ref") != (h.Branch.Length > 0 ? h.Branch : S(b, "project", "default_branch"))) return new("other branch");
                return Made(new(Short(Sha(S(b, "object_attributes", "sha"))), Sha(S(b, "object_attributes", "sha")), h.Env, Web(S(b, "object_attributes", "url")), Cut(S(b, "commit", "title"), 300), DateTime.UtcNow));
            default: return new("not used");
        }
    }

    internal static bool Signed(string kind, string secret, IHeaderDictionary headers, ReadOnlySpan<byte> body)
    {
        if (secret.Length == 0) return false;
        bool Is(string token) => CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(token)), SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
        if (kind == "gitlab") return Is(headers["X-Gitlab-Token"].ToString());
        // Azure DevOps gövdeyi imzalamaz; sır, temel kimlik doğrulamanın parolasıdır. Kullanıcı adına bakılmaz
        if (kind == "azure") return headers.Authorization.ToString() is var a && a.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase) && Decoded(a[6..]) is { } user && user.IndexOf(':') is >= 0 and var at && Is(user[(at + 1)..]);
        var given = headers["X-Hub-Signature-256"].ToString();
        return given.Length == 71 && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(given.ToLowerInvariant()), Encoding.ASCII.GetBytes("sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body))));
    }

    private static string? Decoded(string s) { var b = new byte[s.Length]; return Convert.TryFromBase64String(s.Trim(), b, out var n) ? Encoding.UTF8.GetString(b, 0, n) : null; }

    /// <summary>GitHub, ayarı değiştirilmemişse gövdeyi form alanı olarak yollar: payload=...</summary>
    private static ReadOnlyMemory<byte> Payload(HttpRequest r, ReadOnlyMemory<byte> body)
    {
        if (r.ContentType?.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) != true) return body;
        var s = Encoding.UTF8.GetString(body.Span).Split('&').FirstOrDefault(x => x.StartsWith("payload=", StringComparison.Ordinal)) ?? "";
        return s.Length == 0 ? body : Encoding.UTF8.GetBytes(Uri.UnescapeDataString(s[8..].Replace('+', ' ')));
    }

    private static async Task<IResult> Receive(HttpContext c, MetaStore m, Protector protector, Commits commits, Pipeline pipe, ILogger<Hook> log, string id, CancellationToken ct)
    {
        if (id.Length != 24 || !id.All(char.IsAsciiHexDigitLower) || await m.Get("hook", id, ct) is not { } v || v.Deserialize<Hook>() is not { Enabled: true } h) return Results.NotFound();
        if (c.Request.ContentLength > MaxBody) return Results.StatusCode(413);
        if (!await Reading.WaitAsync(TimeSpan.FromSeconds(5), ct)) return Results.StatusCode(503);
        try
        {
            using var raw = new PooledWriter(65536);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(60)); // gövdeyi damla damla yollayan dört istek kapıyı kapatmasın
            while (await c.Request.Body.ReadAsync(raw.GetMemory(16384), limit.Token) is > 0 and var n) { raw.Advance(n); if (raw.WrittenMemory.Length > MaxBody) return Results.StatusCode(413); }
            if (!Signed(h.Kind, protector.Reveal(h.Secret), c.Request.Headers, raw.WrittenMemory.Span)) { log.LogWarning("A deploy webhook call to {Name} had a wrong signature", h.Name); return Results.Json(new { error = "signature" }, statusCode: 401); }
            Result r;
            try { using var d = JsonDocument.Parse(Payload(c.Request, raw.WrittenMemory), new() { MaxDepth = 64 }); r = Read(h, c.Request.Headers["X-GitHub-Event"].ToString(), d.RootElement); }
            catch (JsonException) { throw new ArgumentException("the body is not JSON"); }
            if (r.Commits is { Count: > 0 } l) await commits.Add(h.Id, r.Branch, [.. l.Select(x => x with { Message = pipe.Masker.Output(x.Message) })], ct);
            if (r.Release is { } e)
            {
                var saved = new List<Deploy>();
                foreach (var service in r.Services ?? h.Services) saved.Add(await Save(m, commits, h, service, e with { Message = pipe.Masker.Output(e.Message) }, ct));
                // Eski bir sürüme dönülmüş olabilir: kaydın saati ilk deploy'unki kalır, çalışan sürüm yine de değişir
                await m.Run(saved.Select(d => d with { Time = e.Time }), ct);
            }
            await m.Put("hook_last", h.Id, JsonSerializer.Serialize(new { time = DateTime.UtcNow, note = r.Note, version = r.Release?.Version ?? "", commits = r.Commits?.Count ?? 0, pipeline = r.Pipeline }), ct);
            return Results.Json(new { result = r.Note, version = r.Release?.Version, commits = r.Commits?.Count, pipeline = r.Pipeline.Length > 0 ? r.Pipeline : null, services = r.Services });
        }
        finally { Reading.Release(); }
    }

    internal static async Task<Deploy> Save(MetaStore m, Commits commits, Hook h, string service, Release e, CancellationToken ct)
    {
        var before = (await m.List("deploy", ct)).Select(x => x.Value.Deserialize<Deploy>(Json.Relaxed)!).Where(x => x.Project == h.Project && x.Service == service && x.Env == e.Env).ToList();
        // Aynı sürüm hem release hem deployment haberiyle gelebilir; ilk saat ve dolu alanlar korunur
        var same = before.FirstOrDefault(x => x.Version == e.Version);
        var last = before.Where(x => x.Version != e.Version && x.Time < e.Time).MaxBy(x => x.Time);
        static string Or(string a, string? b) => a.Length > 0 ? a : b ?? "";
        var d = new Deploy(service, e.Env, e.Version, Or(e.Commit, same?.Commit), Or(same?.PreviousVersion ?? "", last?.Version), Or(same?.PreviousCommit ?? "", last?.Commit), same?.Time ?? e.Time, h.Kind, Or(e.Url, same?.Url), Or(e.Message, same?.Message), same?.Files ?? [], h.Project);
        var files = (await commits.Between(d, ct)).SelectMany(x => x.Files).Distinct().Take(300).ToArray();
        if (files.Length > 0) d = d with { Files = files };
        await m.Put("deploy", $"{(d.Project.Length > 0 ? d.Project + "/" : "")}{service}|{d.Env}|{d.Version}", JsonSerializer.Serialize(d, Json.Relaxed), ct);
        return d;
    }

    public sealed record HookRequest(string? Name, string? Kind, string? Project, string[]? Services, string? Env, string? Branch, string? Workflow, bool DropV = true, bool Enabled = true, bool NewSecret = false, Dictionary<string, string[]>? Pipelines = null);
    private static Hook Checked(MetaStore m, HookRequest r, Hook old)
    {
        static string[] Names(string[]? l) => (l ?? []).Select(x => AccessEndpoints.Text(x, 200)).Where(x => x.Length > 0).Distinct().ToArray() is { Length: > 0 and <= 20 } n ? n : throw new ArgumentException("hook_services");
        Dictionary<string, string[]>? pipelines = null;
        if (old.Kind == "azure")
        {
            pipelines = new(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in r.Pipelines ?? []) if (!pipelines.TryAdd(AccessEndpoints.Required(AccessEndpoints.Text(k, 200), "hook_pipelines"), Names(v))) throw new ArgumentException("hook_pipelines");
            if (pipelines.Count is 0 or > 200) throw new ArgumentException("hook_pipelines");
        }

        var services = pipelines is null ? Names(r.Services) : [.. pipelines.Values.SelectMany(x => x).Distinct()];
        return old with { Pipelines = pipelines, Name = AccessEndpoints.Required(AccessEndpoints.Text(r.Name, 80), "name_required"), Project = CodeLinks.Known(m, r.Project), Services = services, Env = AccessEndpoints.Text(r.Env, 100), Branch = AccessEndpoints.Text(r.Branch, 200), Workflow = AccessEndpoints.Text(r.Workflow, 200), DropV = r.DropV, Enabled = r.Enabled };
    }

    public static void Map(WebApplication app)
    {
        app.MapPost("/hooks/deploy/{id}", Receive);
        static string NewSecret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        app.MapGet("/api/settings/hooks", async (HttpContext c, MetaStore m, Sso sso, CancellationToken ct) =>
        {
            var last = (await m.List("hook_last", ct)).ToDictionary(x => x.Key, x => x.Value);
            return Results.Json((await All(m, ct)).OrderBy(h => h.Name).Select(h => new { h.Id, h.Name, h.Kind, project = Project.Shown(h.Project), h.Services, h.Pipelines, h.Env, h.Branch, h.Workflow, h.DropV, h.Enabled, h.Created, h.By, url = $"{sso.PublicUrl(c)}/hooks/deploy/{h.Id}", last = last.TryGetValue(h.Id, out var l) ? l : (JsonElement?)null }));
        }).Need(Perm.Settings);
        // Sır yalnızca burada, bir kez gösterilir
        app.MapPost("/api/settings/hooks", async (HttpContext c, MetaStore m, Sso sso, Protector p, Activity log, HookRequest r, CancellationToken ct) =>
        {
            if (r.Kind is not ("github" or "gitlab" or "azure")) throw new ArgumentException("hook_kind");
            if ((await All(m, ct)).Count >= 200) throw new ArgumentException("hook_many");
            var secret = NewSecret();
            var h = Checked(m, r, new(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12)), "", r.Kind, "", [], "", "", "", true, p.Protect(secret), true, DateTime.UtcNow, c.Actor().Name));
            await m.Put("hook", h.Id, JsonSerializer.Serialize(h), ct);
            await log.Add(c, "hook.create", h.Name, h.Kind);
            return Results.Json(new { h.Id, url = $"{sso.PublicUrl(c)}/hooks/deploy/{h.Id}", secret }, statusCode: 201);
        }).Need(Perm.Settings);
        app.MapPut("/api/settings/hooks/{id}", async (HttpContext c, MetaStore m, Sso sso, Protector p, Activity log, string id, HookRequest r, CancellationToken ct) =>
        {
            var h = Checked(m, r, (await m.Get("hook", id, ct))?.Deserialize<Hook>() ?? throw new KeyNotFoundException());
            var secret = r.NewSecret ? NewSecret() : null;
            if (secret is not null) h = h with { Secret = p.Protect(secret) };
            await m.Put("hook", id, JsonSerializer.Serialize(h), ct);
            await log.Add(c, "hook.update", h.Name, r.NewSecret ? "new secret" : "");
            return Results.Json(new { h.Id, url = $"{sso.PublicUrl(c)}/hooks/deploy/{h.Id}", secret });
        }).Need(Perm.Settings);
        app.MapDelete("/api/settings/hooks/{id}", async (HttpContext c, MetaStore m, Activity log, string id, CancellationToken ct) =>
        {
            var h = (await m.Get("hook", id, ct))?.Deserialize<Hook>() ?? throw new KeyNotFoundException();
            await m.Put("hook", id, "{}", ct, deleted: true);
            await m.Put("hook_last", id, "{}", ct, deleted: true);
            await log.Add(c, "hook.delete", h.Name);
            return Results.NoContent();
        }).Need(Perm.Settings);
    }
}
