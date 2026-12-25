using System.Text.Json;
using System.Text.RegularExpressions;
using LogServer.Access;
using LogServer.Storage;

namespace LogServer.Sources;

/// <param name="From">Stack'teki yolun başı, ör. "/app/".</param>
/// <param name="To">Depoda onun yerine geçen, ör. "services/checkout/".</param>
public sealed record PathRule(string From, string To);

/// <param name="Service">Boşsa projenin kendi kaydı olmayan bütün servisleri.</param>
/// <param name="Kind">github, gitlab, bitbucket, azure ya da custom</param>
/// <param name="Branch">Commit bilinmiyorsa kullanılır.</param>
/// <param name="Template">Yalnızca custom: {path} {line} {commit} içeren adres.</param>
/// <param name="Token">Salt okuma anahtarı (korunmuş). Dışarıya hiç verilmez; herkese açık depoda boş olabilir.</param>
/// <param name="Ai">AI kodu okuyabilir. Kod seçilen sağlayıcıya gittiği için başta kapalıdır.</param>
public sealed record Repo(string Project, string Service, string Kind, string Url, string Branch, string Template, PathRule[] Paths, string Token = "", bool Ai = false)
{
    public string Key => $"{Project}|{Service}";
    /// <summary>Hesaptan bağlandıysa hesabın kimliği; anahtar o zaman hesaptan gelir ve burada durmaz.</summary>
    public string Account { get; init; } = "";
}

/// <summary>Stack satırlarından kaynak koda bağlantı.</summary>
public sealed partial class CodeLinks(MetaStore meta)
{
    private readonly MetaStore _meta = meta;

    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9_./+-]{0,199}$")] private static partial Regex Ref();
    [GeneratedRegex(@"^https?://[^/{}\s@]+/")] private static partial Regex Start();
    [GeneratedRegex(@"^[A-Za-z]:")] private static partial Regex Drive();

    internal static async Task<List<CodeAccount>> Accounts(MetaStore m, CancellationToken ct) => [.. (await m.List("account", ct)).Select(x => x.Value.Deserialize<CodeAccount>()!)];
    /// <summary>Bütün depo kayıtları. Hesaptan bağlanmış olanların anahtarı hesabınkidir.</summary>
    public async Task<List<Repo>> All(CancellationToken ct)
    {
        var all = (await _meta.List("repo", ct)).Select(x => x.Value.Deserialize<Repo>()!).ToList();
        if (!all.Exists(r => r.Account.Length > 0)) return all;
        var tokens = (await Accounts(_meta, ct)).ToDictionary(a => a.Id, a => a.Token);
        return [.. all.Select(r => r.Account.Length > 0 ? r with { Token = tokens.GetValueOrDefault(r.Account, "") } : r)];
    }

    public static Repo? For(List<Repo> all, string project, string service) => all.FirstOrDefault(r => r.Project == project && r.Service == service) ?? all.FirstOrDefault(r => r.Project == project && r.Service.Length == 0);

    /// <summary>Yolun depodaki karşılığı. Sunucudaki tam yol hiçbir kurala uymuyorsa null: yanlış bağlantı, bağlantı olmamasından kötüdür.</summary>
    internal static string? InRepo(Repo r, string file)
    {
        var path = file.Replace('\\', '/');
        if (path.StartsWith("file://", StringComparison.Ordinal)) path = path[7..];
        if (path.Contains("://", StringComparison.Ordinal)) return null;
        // Kural klasör sınırında uyar: "/app", "/application/a.cs" yoluna uygulanmaz
        var rule = r.Paths.Where(p => p.From.Replace('\\', '/') is var f && path.StartsWith(f, StringComparison.Ordinal) && (f.EndsWith('/') || path.Length > f.Length && path[f.Length] == '/')).MaxBy(p => p.From.Length);
        if (rule is not null) path = rule.To.Replace('\\', '/').TrimEnd('/') + "/" + path[rule.From.Length..].TrimStart('/');
        else if (path.StartsWith('/') || Drive().IsMatch(path)) return null;
        path = path.TrimStart('/');
        while (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        return path.Length is 0 or > 500 || path.Split('/').Any(x => x is ".." or "") || path.Any(char.IsControl) ? null : path;
    }

    public static string Link(Repo r, string file, int line, string commit)
    {
        if (InRepo(r, file) is not { } path || line < 1) return "";
        // Commit logdan gelir, güvenilmez: yalnızca bir git adına benziyorsa kullanılır
        var known = Ref().IsMatch(commit) && !commit.Contains("..", StringComparison.Ordinal);
        var at = known ? commit : r.Branch.Length > 0 ? r.Branch : "main";
        static string E(string s) => string.Join('/', s.Split('/').Select(Uri.EscapeDataString));
        return r.Kind switch
        {
            "github" => $"{r.Url}/blob/{E(at)}/{E(path)}#L{line}",
            "gitlab" => $"{r.Url}/-/blob/{E(at)}/{E(path)}#L{line}",
            "bitbucket" => $"{r.Url}/src/{E(at)}/{E(path)}#lines-{line}",
            "azure" => $"{r.Url}?path=/{E(path)}&version={(known ? "GC" : "GB")}{Uri.EscapeDataString(at)}&line={line}&lineEnd={line + 1}&lineStartColumn=1&lineEndColumn=1&_a=contents",
            _ => r.Template.Replace("{path}", E(path)).Replace("{line}", $"{line}").Replace("{commit}", E(at)),
        };
    }

    /// <summary>Bir commit'in sayfası; kendi şablonunda bilinmez.</summary>
    public static string Commit(Repo? r, string commit) => r is null || !Ref().IsMatch(commit) || commit.Contains("..", StringComparison.Ordinal) ? "" : r.Kind switch { "github" or "azure" => $"{r.Url}/commit/{commit}", "gitlab" => $"{r.Url}/-/commit/{commit}", "bitbucket" => $"{r.Url}/commits/{commit}", _ => "" };

    public sealed record RepoRequest(string? Project, string? Service, string? Kind, string? Url, string? Branch, string? Template, PathRule[]? Paths, string? Token = null, bool? Ai = null);
    internal static Repo Read(RepoRequest r, string project, Repo? old = null, Func<string, string>? protect = null)
    {
        if (r.Kind is not ("github" or "gitlab" or "bitbucket" or "azure" or "custom")) throw new ArgumentException("repo_kind");
        string url = "", template = "";
        if (r.Kind == "custom")
        {
            template = AccessEndpoints.Text(r.Template, 1000);
            if (!Start().IsMatch(template) || !template.Contains("{path}", StringComparison.Ordinal) || !Uri.TryCreate(template.Replace("{path}", "a").Replace("{line}", "1").Replace("{commit}", "a"), UriKind.Absolute, out _)) throw new ArgumentException("repo_template");
        }
        else
        {
            url = Outbound.Url(r.Url, "repo");
            if (url.EndsWith(".git", StringComparison.Ordinal)) url = url[..^4];
            if (url.Contains('?') || url.Contains('#')) throw new ArgumentException("repo_url_invalid");
        }

        var branch = AccessEndpoints.Text(r.Branch, 200);
        if (branch.Length > 0 && (!Ref().IsMatch(branch) || branch.Contains("..", StringComparison.Ordinal))) throw new ArgumentException("repo_branch");
        var paths = (r.Paths ?? []).Select(p => new PathRule(AccessEndpoints.Text(p.From, 300), AccessEndpoints.Text(p.To, 300))).Where(p => p.From.Length > 0).ToArray();
        if (paths.Length > 20) throw new ArgumentException("repo_paths");
        // Kayıtlı anahtar yalnızca verildiği depoya gider; adres değiştiyse yeniden yazılır. Boş yazılan anahtar silinir
        var token = "";
        if (CodeReader.Supports(r.Kind))
        {
            if (r.Token is null && old is { Token.Length: > 0 } && (old.Kind != r.Kind || old.Url != url)) throw new ArgumentException("repo_token_again");
            token = r.Token is null ? old?.Token ?? "" : r.Token.Trim();
            if (token.Length > 4000 || token.Any(char.IsControl)) throw new ArgumentException("repo_token");
            if (r.Token is not null && protect is not null) token = protect(token);
        }

        return new(project, AccessEndpoints.Text(r.Service, 200), r.Kind, url, branch, template, paths, token, CodeReader.Supports(r.Kind) && (r.Ai ?? old?.Ai ?? false));
    }

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/settings/repos", async (CodeLinks x, CancellationToken ct) => Results.Json((await x.All(ct)).OrderBy(r => r.Project).ThenBy(r => r.Service).Select(r => new { project = Project.Shown(r.Project), r.Service, r.Kind, r.Url, r.Branch, r.Template, r.Paths, hasToken = r.Token.Length > 0, r.Ai, r.Account }))).Need(Perm.Settings);
        app.MapPost("/api/settings/repos/test", async (MetaStore m, CodeReader reader, Protector p, RepoRequest r, CancellationToken ct) =>
        {
            var x = await Next(m, p, r, ct);
            if (x.Account.Length > 0) x = x with { Token = (await Accounts(m, ct)).FirstOrDefault(a => a.Id == x.Account)?.Token ?? "" };
            if (!CodeReader.Supports(x.Kind)) throw new ArgumentException("repo_kind");
            try { var (name, branch, files) = await reader.Test(x, ct); return Results.Json(new { ok = true, name, branch, files }); }
            catch (CodeException e) { return Results.Json(new { ok = false, error = e.Message }); }
        }).Need(Perm.Settings);
        app.MapPut("/api/settings/repos", async (HttpContext c, MetaStore m, Activity log, Protector p, RepoRequest r, CancellationToken ct) =>
        {
            var x = await Next(m, p, r, ct);
            await m.Put("repo", x.Key, JsonSerializer.Serialize(x), ct);
            await log.Add(c, "repo.update", x.Service.Length > 0 ? x.Service : Project.Shown(x.Project), (x.Kind == "custom" ? x.Template : x.Url) + (r.Token is null ? "" : x.Token.Length > 0 ? ", token" : ", token removed") + (x.Ai ? ", AI may read the code" : ""));
            return Results.NoContent();
        }).Need(Perm.Settings);
        app.MapDelete("/api/settings/repos", async (HttpContext c, MetaStore m, Activity log, string? inProject, string? service, CancellationToken ct) =>
        {
            var key = $"{Project.Stored(inProject ?? "")}|{service}";
            if (await m.Get("repo", key, ct) is null) return Results.NotFound();
            await m.Put("repo", key, "{}", ct, deleted: true);
            await log.Add(c, "repo.delete", string.IsNullOrEmpty(service) ? Project.Shown(Project.Stored(inProject ?? "")) : service);
            return Results.NoContent();
        }).Need(Perm.Settings);
    }

    /// <summary>Formdan gelen kaydın son hali; yazılmayan anahtar kayıtlı olandan alınır.</summary>
    private static async Task<Repo> Next(MetaStore m, Protector p, RepoRequest r, CancellationToken ct)
    {
        var project = Known(m, r.Project);
        var old = (await m.Get("repo", $"{project}|{AccessEndpoints.Text(r.Service, 200)}", ct))?.Deserialize<Repo>();
        var x = Read(r, project, old, p.Protect);
        // Hesabın anahtarı yalnızca hesabın deposuna gider; adres ya da anahtar değişince kayıt hesaptan ayrılır
        if (old is not { Account.Length: > 0 } || r.Token is not null) return x;
        if (x.Kind == old.Kind && x.Url == old.Url) return x with { Account = old.Account };
        // Yeni adres bağlı bir hesabın deposuysa kayıt o hesaba geçer; depolar hesabın kendi listesinden bilinir
        foreach (var s in await m.List("account_state", ct))
            if (s.Value.Deserialize<AccountState>() is { Repos: { } repos } && repos.Any(h => h.Url == x.Url) && (await Accounts(m, ct)).FirstOrDefault(a => a.Id == s.Key) is { } account) return x with { Account = account.Id, Kind = account.Kind };
        return x;
    }

    internal static string Known(MetaStore m, string? project) => Project.Stored(project ?? "") is var p && m.Projects.Any(x => x.Id == p) ? p : throw new ArgumentException("project_unknown");
}
