using System.Text.Json;

namespace LogServer.Sources;

/// <summary>Bir hesaptaki depo.</summary>
/// <param name="Group">Azure DevOps projesi, GitHub sahibi, GitLab grubu ya da Bitbucket çalışma alanı.</param>
public sealed record HostRepo(string Name, string Group, string Url, string Branch);
/// <summary>Başarıyla bitmiş bir pipeline çalışması.</summary>
public sealed record HostRun(string Id, string Pipeline, string Branch, string Commit, string Url, string Message, DateTime At);

/// <summary>Hesabın tamamına sorulanlar: depoları, commit'in hangi depoda olduğu ve pipeline çalışmaları.</summary>
public sealed partial class CodeReader
{
    private const int MaxRepos = 5000;

    /// <summary>Yazılan adresin hesap kısmı. Yalnızca ad yazılırsa sunucunun bilinen adresi kullanılır.</summary>
    internal static string AccountUrl(string kind, string? text)
    {
        var s = (text ?? "").Trim().TrimEnd('/');
        if (s.Length > 0 && !s.Contains("://", StringComparison.Ordinal))
            s = (s.Split('/')[0].Contains('.') ? "https://" : kind switch { "github" => "https://github.com/", "gitlab" => "https://gitlab.com/", "bitbucket" => "https://bitbucket.org/", _ => "https://dev.azure.com/" }) + s;
        var u = new Uri(Access.Outbound.Url(s, "account"));
        if (u.Query.Length > 0 || u.Fragment.Length > 0) throw new ArgumentException("account_url_invalid");
        var p = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // Tarayıcıdan kopyalanan adres çoğunlukla bir projeye ya da depoya aittir; fazlası atılır
        var take = kind switch
        {
            "azure" when u.Host.EndsWith(".visualstudio.com", StringComparison.OrdinalIgnoreCase) => 0,
            "azure" when !u.Host.Equals("dev.azure.com", StringComparison.OrdinalIgnoreCase) => System.Array.IndexOf(p, "_git") is >= 0 and var i ? Math.Max(1, i - 1) : p.Length,
            "gitlab" => System.Array.IndexOf(p, "-") is >= 0 and var i ? i : p.Length,
            _ => 1,
        };
        if (kind == "gitlab" && p is ["groups", ..]) { p = p[1..]; take = Math.Max(0, take - 1); }
        if (p.Length < take || take == 0 && kind != "azure") throw new ArgumentException("account_url_invalid");
        return u.GetLeftPart(UriPartial.Authority) + string.Concat(p.Take(take).Select(x => "/" + x));
    }

    /// <summary>Hesabın okunabilen bütün depoları. Arşivlenmiş ve kapatılmış olanlar gelmez.</summary>
    /// <param name="r">Adresi hesabın adresi olan, anahtarı dolu kayıt.</param>
    public async Task<List<HostRepo>> Repositories(Repo r, CancellationToken ct)
    {
        var origin = Origin(r);
        var p = Parts(r);
        var all = new List<HostRepo>();
        static bool Yes(JsonElement e, string name) => At(e, name).ValueKind == JsonValueKind.True;
        // Adresler yanıttan alınmaz, addan kurulur: anahtar yalnızca bu sunucuya gider
        string Web(string full) => origin + "/" + string.Join('/', full.Split('/').Select(E));
        switch (r.Kind)
        {
            case "azure":
                foreach (var x in Array(await Json(r, $"{r.Url}/_apis/git/repositories?api-version=6.0", ct), "value"))
                    if (!Yes(x, "isDisabled") && S(x, "project", "name") is { Length: > 0 } project && S(x, "name") is { Length: > 0 } name)
                        all.Add(new(name, project, $"{r.Url}/{E(project)}/_git/{E(name)}", S(x, "defaultBranch").Replace("refs/heads/", "", StringComparison.Ordinal)));
                break;
            case "github":
                var root = new Uri(r.Url).Host == "github.com" ? "https://api.github.com" : origin + "/api/v3";
                async Task Pages(string url, bool mine)
                {
                    for (var page = 1; page <= MaxRepos / 100; page++)
                    {
                        var some = Array(await Json(r, $"{url}per_page=100&page={page}", ct)).ToList();
                        all.AddRange(some.Where(x => !Yes(x, "archived") && !Yes(x, "disabled") && (!mine || S(x, "owner", "login").Equals(p[0], StringComparison.OrdinalIgnoreCase))).Select(x => new HostRepo(S(x, "name"), S(x, "owner", "login"), Web(S(x, "full_name")), S(x, "default_branch"))));
                        if (some.Count < 100) return;
                    }
                }

                try { await Pages($"{root}/orgs/{E(p[0])}/repos?", false); }
                // Kuruluş değil, kişi: gizli depoları yalnızca kendi anahtarı görür
                catch (CodeException e) when (e.Message == "code_missing") { await (r.Token.Length > 0 ? Pages($"{root}/user/repos?affiliation=owner,collaborator&", true) : Pages($"{root}/users/{E(p[0])}/repos?", false)); }
                break;
            case "gitlab":
                async Task Groups(string url)
                {
                    for (var page = 1; page <= MaxRepos / 100; page++)
                    {
                        var some = Array(await Json(r, $"{url}archived=false&per_page=100&page={page}", ct)).ToList();
                        all.AddRange(some.Select(x => (Full: S(x, "path_with_namespace"), Branch: S(x, "default_branch"))).Where(x => x.Full.Contains('/')).Select(x => new HostRepo(x.Full[(x.Full.LastIndexOf('/') + 1)..], x.Full[..x.Full.LastIndexOf('/')], Web(x.Full), x.Branch)));
                        if (some.Count < 100) return;
                    }
                }

                var who = E(string.Join('/', p));
                try { await Groups($"{origin}/api/v4/groups/{who}/projects?include_subgroups=true&"); }
                catch (CodeException e) when (e.Message == "code_missing") { await Groups($"{origin}/api/v4/users/{who}/projects?"); }
                break;
            case "bitbucket":
                var api = $"{(new Uri(r.Url).Host == "bitbucket.org" ? "https://api.bitbucket.org" : origin)}/2.0/repositories/{E(p[0])}";
                var next = api + "?pagelen=100";
                while (next.Length > 0 && all.Count < MaxRepos && next.StartsWith(api + "?", StringComparison.Ordinal))
                {
                    var b = await Json(r, next, ct);
                    all.AddRange(Array(b, "values").Where(x => S(x, "full_name").Contains('/')).Select(x => new HostRepo(S(x, "full_name").Split('/')[^1], p[0], Web(S(x, "full_name")), S(x, "mainbranch", "name"))));
                    next = S(b, "next");
                }

                break;
            default: throw new CodeException("repo_kind");
        }

        return [.. all.Where(x => x.Name.Length > 0).DistinctBy(x => x.Url).OrderBy(x => x.Group, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Take(MaxRepos)];
    }

    /// <summary>Bu commit depoda var mı? Azure DevOps kısaltılmış commit'i tanımaz.</summary>
    public async Task<bool> Has(Repo r, string sha, CancellationToken ct)
    {
        if (!IsCommit(sha) || r.Kind == "azure" && sha.Length < 40) return false;
        var url = r.Kind switch { "gitlab" => $"{Api(r)}/repository/commits/{sha}", "bitbucket" => $"{Api(r)}/commit/{sha}", "azure" => $"{Api(r)}/commits/{sha}?api-version=6.0", _ => $"{Api(r)}/commits/{sha}" };
        try { return S(await Json(r, url, ct), r.Kind switch { "gitlab" => "id", "bitbucket" => "hash", "azure" => "commitId", _ => "sha" }).StartsWith(sha, StringComparison.OrdinalIgnoreCase); }
        catch (CodeException e) when (e.Message is "code_missing" or "code_too_large") { return false; }
    }

    /// <summary>Deponun son başarılı pipeline çalışmaları, yeniden eskiye. Birleştirme istekleri gelmez.</summary>
    public async Task<List<HostRun>> Runs(Repo r, CancellationToken ct)
    {
        var api = Api(r);
        string Site(string s) => s.Length <= 1000 && Uri.TryCreate(s, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? s : "";
        static string Line(string s) { s = s.Split('\n')[0].Trim(); return s.Length > 300 ? s[..300] : s; }
        static string Num(JsonElement e, string name) => At(e, name) is { ValueKind: JsonValueKind.Number } v ? v.GetRawText() : S(e, name);
        try
        {
            IEnumerable<HostRun> l;
            switch (r.Kind)
            {
                case "azure":
                    var id = S((JsonElement)await Kept(r, "about", async () => (object)await Json(r, api + "?api-version=6.0", ct)), "id");
                    if (id.Length == 0) throw new CodeException("code_answer");
                    l = Array(await Json(r, $"{api[..api.IndexOf("/_apis/", StringComparison.Ordinal)]}/_apis/build/builds?repositoryId={E(id)}&repositoryType=TfsGit&statusFilter=completed&resultFilter=succeeded&queryOrder=finishTimeDescending&$top=50&api-version=6.0", ct), "value")
                        .Where(x => S(x, "reason") != "pullRequest" && !S(x, "sourceBranch").StartsWith("refs/pull/", StringComparison.Ordinal))
                        // Yeni kapsayıcı pipeline bitmeden çalışmaya başlar; başlangıç saati alınmazsa ilk hataları deploy'dan önce görünürdü
                        .Select(x => new HostRun(Num(x, "id"), S(x, "definition", "name"), S(x, "sourceBranch").Replace("refs/heads/", "", StringComparison.Ordinal), S(x, "sourceVersion"), Site(S(x, "_links", "web", "href")), Line(S(x, "triggerInfo", "ci.message")), When(S(x, "startTime"))));
                    break;
                case "github":
                    l = Array(await Json(r, $"{api}/actions/runs?status=success&exclude_pull_requests=true&per_page=50", ct), "workflow_runs").Where(x => !S(x, "event").StartsWith("pull_request", StringComparison.Ordinal))
                        .Select(x => new HostRun(Num(x, "id"), S(x, "name"), S(x, "head_branch"), S(x, "head_sha"), Site(S(x, "html_url")), Line(S(x, "display_title")), When(S(x, "run_started_at"))));
                    break;
                case "gitlab":
                    l = Array(await Json(r, $"{api}/pipelines?status=success&per_page=50", ct)).Where(x => S(x, "source") != "merge_request_event")
                        .Select(x => new HostRun(Num(x, "id"), S(x, "name") is { Length: > 0 } n ? n : "pipeline", S(x, "ref"), S(x, "sha"), Site(S(x, "web_url")), "", When(S(x, "created_at"))));
                    break;
                default:
                    l = Array(await Json(r, $"{api}/pipelines/?sort=-created_on&pagelen=50", ct), "values").Where(x => S(x, "state", "result", "name") == "SUCCESSFUL" && S(x, "target", "type") != "pipeline_pullrequest_target")
                        .Select(x => new HostRun(Num(x, "build_number"), S(x, "target", "selector", "pattern") is { Length: > 0 } n ? n : "pipeline", S(x, "target", "ref_name"), S(x, "target", "commit", "hash"), $"{r.Url}/pipelines/results/{Num(x, "build_number")}", "", When(S(x, "created_on"))));
                    break;
            }

            return [.. l.Where(x => x.Id.Length > 0 && x.Pipeline.Length is > 0 and <= 200 && IsCommit(x.Commit) && x.At != default)];
        }
        // Kodu okuyan anahtar pipeline'ları göremeyebilir; "anahtar geçersiz" demek yanıltırdı
        catch (CodeException e) when (e.Message == "code_auth") { throw new CodeException("code_builds"); }
    }
}
