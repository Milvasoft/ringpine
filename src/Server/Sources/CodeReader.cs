using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LogServer.Access;
using static LogServer.Query.LogQueries;

namespace LogServer.Sources;

/// <summary>Koda ulaşılamadı. İleti, arayüzün çevirdiği bir koddur.</summary>
public sealed class CodeException(string code) : ArgumentException(code);

/// <param name="At">Okunan commit ya da dal.</param>
/// <param name="Running">Çalışan sürümün commit'i okundu; değilse dalın son hali okunmuştur ve satırlar kaymış olabilir.</param>
public sealed record CodeFile(string Path, string Text, string At, bool Running);
public sealed record CodeChange(string Path, string Diff);
/// <param name="More">Listede olmayan değişmiş dosya sayısı.</param>
public sealed record CodeCommit(string Sha, string Author, string Message, DateTime At, List<CodeChange> Files, int More = 0);

/// <summary>
/// Depodan yalnızca okur: dosya, dosya listesi, commit. Hiçbir isteği yazma yapmaz, anahtar deponun kendi sunucusundan başka yere gitmez.
/// İçerik olduğu gibi döner; dışarı verecek olan maskeler. Sır taşıyan dosyalar hiç okunmaz.
/// </summary>
public sealed partial class CodeReader(Protector protector)
{
    private const int MaxFile = 512 << 10, MaxAnswer = 12 << 20, MaxPages = 60, MaxPaths = 100_000, MaxKept = 200;
    private static readonly TimeSpan Keep = TimeSpan.FromMinutes(10);
    private readonly Protector _protector = protector;
    private readonly ConcurrentDictionary<string, (DateTime Until, object Value)> _kept = new();

    [GeneratedRegex("^[0-9a-fA-F]{7,64}$")] private static partial Regex Sha();
    [GeneratedRegex(@"(^|/)(\.env(\.(?!example$|sample$|template$|dist$)[^/]*)?|\.envrc|\.npmrc|\.pypirc|\.netrc|\.pgpass|\.htpasswd|\.git-credentials|id_(rsa|dsa|ecdsa|ed25519)|credentials(\.[^/]*)?|secrets?(\.[^/]*)?\.(json|ya?ml|toml|ini|xml|env|properties|txt)|appsettings\.(?!development\.)[^/]+\.json|service-?account[^/]*\.json|[^/]*\.(pem|key|pfx|p12|p8|jks|keystore|ppk|kdbx|tfvars|tfstate|mobileprovision))$|(^|/)(\.ssh|\.aws|\.gnupg|\.kube)/", RegexOptions.IgnoreCase)] private static partial Regex Secret();

    /// <summary>Çoğunlukla sır taşıyan dosya. Anahtar izin verse de okunmaz.</summary>
    public static bool Hidden(string path) => Secret().IsMatch(path);
    public static bool IsCommit(string s) => Sha().IsMatch(s);
    public static bool Supports(string kind) => kind is "github" or "gitlab" or "bitbucket" or "azure";

    // ---- istekler

    private static string Origin(Repo r) => new Uri(r.Url).GetLeftPart(UriPartial.Authority);
    private static string[] Parts(Repo r) => new Uri(r.Url).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
    private static string E(string s) => Uri.EscapeDataString(s);
    private static string Path(string s) => string.Join('/', s.Split('/').Select(E));

    /// <summary>Deponun okuma arayüzünün kökü. Adres bir depo göstermiyorsa hata verir.</summary>
    internal static string Api(Repo r)
    {
        var p = Parts(r);
        var origin = Origin(r);
        var host = new Uri(r.Url).Host;
        switch (r.Kind)
        {
            case "github" when p.Length == 2: return (host == "github.com" ? "https://api.github.com" : origin + "/api/v3") + $"/repos/{E(p[0])}/{E(p[1])}";
            case "gitlab" when p.Length >= 2: return $"{origin}/api/v4/projects/{E(string.Join('/', p))}";
            case "bitbucket" when p.Length == 2: return (host == "bitbucket.org" ? "https://api.bitbucket.org" : origin) + $"/2.0/repositories/{E(p[0])}/{E(p[1])}";
            case "azure" when System.Array.IndexOf(p, "_git") is >= 0 and var i && i + 1 < p.Length:
                // Projeyle aynı adı taşıyan deponun kısa adresinde proje yazmaz
                var head = p[..i].Where(x => !x.Equals("DefaultCollection", StringComparison.OrdinalIgnoreCase)).ToList();
                if (head.Count == (host.EndsWith(".visualstudio.com", StringComparison.OrdinalIgnoreCase) ? 0 : 1)) head.Add(p[i + 1]);
                return $"{origin}/{string.Join('/', head.Select(E))}/_apis/git/repositories/{E(p[i + 1])}";
            default: throw new CodeException("code_repo_address");
        }
    }

    private HttpRequestMessage Request(Repo r, string url, bool raw)
    {
        var q = new HttpRequestMessage(HttpMethod.Get, url);
        q.Headers.UserAgent.ParseAdd(Settings.Brand);
        q.Headers.Accept.ParseAdd(r.Kind == "github" ? raw ? "application/vnd.github.raw+json" : "application/vnd.github+json" : raw ? r.Kind == "azure" ? "application/octet-stream" : "*/*" : "application/json");
        var token = _protector.Reveal(r.Token);
        if (token.Length == 0) return q;
        if (r.Kind == "gitlab") q.Headers.Add("PRIVATE-TOKEN", token);
        else if (r.Kind == "azure" || r.Kind == "bitbucket" && token.Contains(':')) q.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(r.Kind == "azure" ? ":" + token : token)));
        else q.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return q;
    }

    private async Task<byte[]> Get(Repo r, string url, CancellationToken ct, bool raw = false, int max = MaxAnswer)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        for (var again = false; ; again = true) try
        {
            using var q = Request(r, url, raw);
            using var a = await Outbound.Http.SendAsync(q, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            var n = (int)a.StatusCode;
            if (n == 429 || n == 403 && a.Headers.TryGetValues("X-RateLimit-Remaining", out var left) && left.FirstOrDefault() == "0") throw new CodeException("code_rate");
            // Azure DevOps geçersiz anahtarda giriş sayfasını gönderir. GitHub ve GitLab, görülemeyen depoya "yok" der
            if (n is 401 or 403 or 203 or 302) throw new CodeException("code_auth");
            if (n is 404 or 410 or 400 or 422 or 301 or 307 or 308) throw new CodeException("code_missing");
            if (n is < 200 or > 299) throw new CodeException("code_down");
            if (a.Content.Headers.ContentLength > max) throw new CodeException("code_too_large");
            await using var s = await a.Content.ReadAsStreamAsync(limit.Token);
            using var m = new MemoryStream();
            var b = new byte[64 << 10];
            for (int k; (k = await s.ReadAsync(b, limit.Token)) > 0;) { if (m.Length + k > max) throw new CodeException("code_too_large"); m.Write(b, 0, k); }
            return m.ToArray();
        }
        // Boşta bekleyen bağlantıyı karşı taraf kapatmış olabilir; yalnızca okunduğu için bir kez daha sormak zararsızdır
        catch (Exception e) when (!again && !limit.IsCancellationRequested && (e is IOException || e is HttpRequestException && !e.Message.Contains("address_not_allowed", StringComparison.Ordinal))) { }
        catch (HttpRequestException e) { throw new CodeException(e.Message.Contains("address_not_allowed", StringComparison.Ordinal) ? "address_not_allowed" : "code_down"); }
        catch (Exception e) when (e is IOException || e is OperationCanceledException && !ct.IsCancellationRequested) { throw new CodeException("code_down"); }
    }

    private async Task<JsonElement> Json(Repo r, string url, CancellationToken ct)
    {
        try { return JsonSerializer.Deserialize<JsonElement>(await Get(r, url, ct)); }
        catch (JsonException) { throw new CodeException("code_answer"); }
    }

    private async Task<T> Kept<T>(Repo r, string what, Func<Task<T>> read) where T : class
    {
        // Anahtar değişince eskisiyle okunan geçerli sayılmaz
        var key = $"{r.Kind}|{r.Url}|{r.Token}|{what}";
        var now = DateTime.UtcNow;
        if (_kept.TryGetValue(key, out var x) && x.Until > now) return (T)x.Value;
        var v = await read();
        if (_kept.Count >= MaxKept) foreach (var k in _kept.OrderBy(k => k.Value.Until).Take(MaxKept / 4)) _kept.TryRemove(k.Key, out _);
        _kept[key] = (now + Keep, v);
        return v;
    }

    private static IEnumerable<JsonElement> Array(JsonElement e, string? name = null) => (name is null ? e : e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var x) ? x : default) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : [];
    private static JsonElement At(JsonElement e, params string[] names) { foreach (var n in names) { if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(n, out e)) return default; } return e; }
    private static string S(JsonElement e, params string[] names) => At(e, names) is { ValueKind: JsonValueKind.String } v ? v.GetString()! : "";
    private static DateTime When(string s) => DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : default;

    // ---- depo

    /// <summary>Deponun adı ve okunacak dal: ayarda yazan, yoksa deponun ana dalı.</summary>
    public async Task<(string Name, string Branch)> About(Repo r, CancellationToken ct)
    {
        var x = await Kept(r, "about", async () => { var d = await Json(r, Api(r) + (r.Kind == "azure" ? "?api-version=6.0" : ""), ct); return d.ValueKind == JsonValueKind.Object ? (object)d : throw new CodeException("code_answer"); });
        var e = (JsonElement)x;
        var name = S(e, r.Kind switch { "gitlab" => "path_with_namespace", "azure" => "name", _ => "full_name" });
        var main = r.Kind switch { "bitbucket" => S(e, "mainbranch", "name"), "azure" => S(e, "defaultBranch").Replace("refs/heads/", "", StringComparison.Ordinal), _ => S(e, "default_branch") };
        return (name, r.Branch.Length > 0 ? r.Branch : main.Length > 0 ? main : "main");
    }

    /// <summary>Okunabildiğini dener: depo, dal ve dosya listesi.</summary>
    public async Task<(string Name, string Branch, int Files)> Test(Repo r, CancellationToken ct)
    {
        var (name, branch) = await About(r, ct);
        return (name, branch, (await Tree(r, branch, ct)).Paths.Count);
    }

    private static string AzureAt(string at, string name = "versionDescriptor") => $"{name}.version={E(at)}&{name}.versionType={(IsCommit(at) ? "commit" : "branch")}";

    /// <summary>Bitbucket adında / olan dalı adreste kabul etmez, commit'i ister.</summary>
    private async Task<string> Place(Repo r, string at, CancellationToken ct) =>
        r.Kind != "bitbucket" || IsCommit(at) ? at : await Kept(r, "branch|" + at, async () => S(await Json(r, $"{Api(r)}/refs/branches/{Path(at)}", ct), "target", "hash") is { Length: > 0 } h ? h : throw new CodeException("code_missing"));

    public sealed record Listing(List<string> Paths, bool Cut);

    /// <summary>O andaki bütün dosyaların yolu.</summary>
    public Task<Listing> Tree(Repo r, string at, CancellationToken ct) => Kept(r, "tree|" + at, async () =>
    {
        var api = Api(r);
        var all = new List<string>();
        switch (r.Kind)
        {
            case "github":
                var g = await Json(r, $"{api}/git/trees/{E(at)}?recursive=1", ct);
                all.AddRange(Array(g, "tree").Where(x => S(x, "type") == "blob").Select(x => S(x, "path")));
                return new Listing(Some(all), At(g, "truncated").ValueKind == JsonValueKind.True || all.Count > MaxPaths);
            case "azure":
                all.AddRange(Array(await Json(r, $"{api}/items?recursionLevel=Full&{AzureAt(at)}&api-version=6.0", ct), "value").Where(x => S(x, "gitObjectType") == "blob").Select(x => S(x, "path").TrimStart('/')));
                return new Listing(Some(all), all.Count > MaxPaths);
            case "gitlab":
                for (var page = 1; page <= MaxPages; page += 6)
                {
                    var some = await Task.WhenAll(Enumerable.Range(page, 6).Select(p => Json(r, $"{api}/repository/tree?recursive=true&per_page=100&page={p}&ref={E(at)}", ct)));
                    all.AddRange(some.SelectMany(x => Array(x)).Where(x => S(x, "type") == "blob").Select(x => S(x, "path")));
                    if (some.Any(x => Array(x).Count() < 100)) return new Listing(all, false);
                }

                return new Listing(all, true);
            default:
                var next = $"{api}/src/{E(await Place(r, at, ct))}/?max_depth=30&pagelen=100";
                for (var page = 0; page < MaxPages; page++)
                {
                    var b = await Json(r, next, ct);
                    all.AddRange(Array(b, "values").Where(x => S(x, "type") == "commit_file").Select(x => S(x, "path")));
                    next = S(b, "next");
                    // Sonraki sayfanın adresi yanıttan gelir; anahtar başka sunucuya gitmesin
                    if (next.Length == 0) return new Listing(all, false);
                    if (!next.StartsWith(api + "/", StringComparison.Ordinal)) break;
                }

                return new Listing(all, true);
        }

        static List<string> Some(List<string> l) => l.Count > MaxPaths ? l[..MaxPaths] : l;
    });

    /// <summary>Yolu depodaki hali olan dosyanın içeriği.</summary>
    public Task<string> Read(Repo r, string path, string at, CancellationToken ct)
    {
        path = path.Trim().TrimStart('/');
        if (path.Length is 0 or > 500 || path.Any(char.IsControl) || path.Split('/').Any(x => x is "" or "." or "..")) throw new CodeException("code_missing");
        if (Hidden(path)) throw new CodeException("code_hidden");
        return Kept(r, $"file|{at}|{path}", async () =>
        {
            var api = Api(r);
            var url = r.Kind switch
            {
                "github" => $"{api}/contents/{Path(path)}?ref={E(at)}",
                "gitlab" => $"{api}/repository/files/{E(path)}/raw?ref={E(at)}",
                "azure" => $"{api}/items?path={E("/" + path)}&{AzureAt(at)}&api-version=6.0",
                _ => $"{api}/src/{E(await Place(r, at, ct))}/{Path(path)}",
            };
            var b = await Get(r, url, ct, raw: true, MaxFile);
            if (b.AsSpan(0, Math.Min(b.Length, 8000)).Contains((byte)0)) throw new CodeException("code_binary");
            return Encoding.UTF8.GetString(b).Replace("\r\n", "\n"); // baştaki BOM kalır: yama dosyanın ilk satırına uymalı
        });
    }

    /// <summary>Stack'teki yolun depodaki dosyası. Emin olunamıyorsa null ve benzerleri döner; yanlış dosya, dosya olmamasından kötüdür.</summary>
    internal static (string? Path, List<string> Near) Match(Repo r, string file, IReadOnlyCollection<string> paths)
    {
        if (CodeLinks.InRepo(r, file) is { } own && paths.FirstOrDefault(p => p.Equals(own, StringComparison.OrdinalIgnoreCase)) is { } exact) return (exact, []);
        var f = file.Replace('\\', '/');
        if (f.IndexOf("://", StringComparison.Ordinal) is >= 0 and var i) f = f[(i + 3)..].Split('?')[0];
        var want = f.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(x => x != ".").Reverse().ToArray();
        if (want.Length == 0) return (null, []);
        // Sondan kaç klasör tutuyor? Yalnızca dosya adı tutuyorsa o ad depoda tek olmalıdır
        var found = paths.Where(p => p.EndsWith(want[0], StringComparison.OrdinalIgnoreCase)).Select(p => (Path: p, Same: p.Split('/').Reverse().Zip(want).TakeWhile(x => x.First.Equals(x.Second, StringComparison.OrdinalIgnoreCase)).Count())).Where(x => x.Same > 0).ToList();
        if (found.Count == 0) return (null, []);
        var best = found.Max(x => x.Same);
        var top = found.Where(x => x.Same == best).Select(x => x.Path).ToList();
        return top.Count == 1 ? (top[0], []) : (null, [.. top.Take(8)]);
    }

    /// <summary>
    /// Stack'te ya da modelin sorusunda geçen dosya. Önce çalışan sürümün commit'inde, o bilinmiyorsa ya da depoda yoksa dalda aranır.
    /// </summary>
    public async Task<(CodeFile? File, List<string> Near)> Find(Repo r, string file, string commit, CancellationToken ct)
    {
        if (Hidden(file)) throw new CodeException("code_hidden");
        var (_, branch) = await About(r, ct);
        CodeException? why = null;
        foreach (var at in new[] { commit, branch }.Where(x => x.Length > 0 && (x == branch || IsCommit(x))).Distinct())
        {
            try
            {
                var (path, near) = Match(r, file, (await Tree(r, at, ct)).Paths);
                if (path is null) return (null, near);
                return (new(path, await Read(r, path, at, ct), at, at == commit), []);
            }
            // Commit depoda yoksa (zorla gönderilmiş, silinmiş) dalın son hali okunur
            catch (CodeException e) when (at != branch && e.Message is "code_missing" or "code_answer") { why = e; }
        }

        throw why ?? new CodeException("code_missing");
    }

    // ---- commit'ler

    public Task<CodeCommit> Commit(Repo r, string sha, CancellationToken ct)
    {
        if (!IsCommit(sha)) throw new CodeException("code_missing");
        return Kept(r, "commit|" + sha, async () =>
        {
            var api = Api(r);
            switch (r.Kind)
            {
                case "github":
                    var g = await Json(r, $"{api}/commits/{sha}?per_page=100", ct);
                    return new CodeCommit(S(g, "sha"), S(g, "commit", "author", "name"), S(g, "commit", "message"), When(S(g, "commit", "author", "date")),
                        [.. Array(g, "files").Select(f => Change(S(f, "filename"), S(f, "patch") is { Length: > 0 } p ? p : $"({S(f, "status")}; the diff is not shown)"))]);
                case "gitlab":
                    var l = Json(r, $"{api}/repository/commits/{sha}", ct);
                    var files = await Json(r, $"{api}/repository/commits/{sha}/diff?per_page=100", ct);
                    var c = await l;
                    return new CodeCommit(S(c, "id"), S(c, "author_name"), S(c, "message"), When(S(c, "authored_date")), [.. Array(files).Select(f => Change(S(f, "new_path"), S(f, "diff")))]);
                case "bitbucket":
                    var b = await Json(r, $"{api}/commit/{sha}", ct);
                    return new CodeCommit(S(b, "hash"), S(b, "author", "raw").Split('<')[0].Trim(), S(b, "message"), When(S(b, "date")), Split(Encoding.UTF8.GetString(await Get(r, $"{api}/diff/{sha}", ct, raw: true, 4 << 20))));
                default:
                    var a = await Json(r, $"{api}/commits/{sha}?api-version=6.0", ct);
                    var parent = Array(a, "parents").Select(x => x.GetString() ?? "").FirstOrDefault() ?? "";
                    var changed = Array(await Json(r, $"{api}/commits/{sha}/changes?top=100&api-version=6.0", ct), "changes").Where(x => S(x, "item", "gitObjectType") == "blob").Select(x => (Path: S(x, "item", "path").TrimStart('/'), Kind: S(x, "changeType"), Old: S(x, "sourceServerItem").TrimStart('/'))).ToList();
                    // Azure DevOps farkı vermez; iki hali okunup burada çıkarılır
                    var diffs = await Task.WhenAll(changed.Take(12).Select(async f =>
                    {
                        if (Hidden(f.Path)) return Change(f.Path, "");
                        try
                        {
                            var before = f.Kind.Contains("add") || parent.Length == 0 ? "" : await Read(r, f.Old.Length > 0 ? f.Old : f.Path, parent, ct);
                            return Change(f.Path, LineDiff.Unified(before, f.Kind.Contains("delete") ? "" : await Read(r, f.Path, sha, ct), f.Path));
                        }
                        catch (CodeException e) { return Change(f.Path, $"({e.Message})"); }
                    }));
                    return new CodeCommit(S(a, "commitId"), S(a, "author", "name"), S(a, "comment"), When(S(a, "author", "date")), [.. diffs], changed.Count - diffs.Length);
            }
        });
    }

    private static CodeChange Change(string path, string diff) => new(path, Hidden(path) ? "(not shown: this kind of file usually holds secrets)" : diff.Replace("\r\n", "\n"));

    /// <summary>Tek metin halindeki farkı dosyalarına ayırır.</summary>
    internal static List<CodeChange> Split(string diff) => [.. ("\n" + diff.Replace("\r\n", "\n")).Split("\ndiff --git ", StringSplitOptions.None).Skip(1).Select(x =>
    {
        var head = x.Split('\n')[0];
        var path = head.LastIndexOf(" b/", StringComparison.Ordinal) is >= 0 and var i ? head[(i + 3)..] : head;
        var at = x.IndexOf("\n@@", StringComparison.Ordinal);
        return Change(path, at < 0 ? "" : x[(at + 1)..]);
    })];

    /// <summary>Bir dosyayı en son değiştiren commit'ler; dosyaları okunmaz.</summary>
    public Task<List<CodeCommit>> History(Repo r, string path, string at, int limit, CancellationToken ct) => Kept(r, $"history|{at}|{limit}|{path}", async () =>
    {
        var api = Api(r);
        switch (r.Kind)
        {
            case "github": return Array(await Json(r, $"{api}/commits?sha={E(at)}&path={E(path)}&per_page={limit}", ct)).Select(g => new CodeCommit(S(g, "sha"), S(g, "commit", "author", "name"), S(g, "commit", "message"), When(S(g, "commit", "author", "date")), [])).ToList();
            case "gitlab": return Array(await Json(r, $"{api}/repository/commits?ref_name={E(at)}&path={E(path)}&per_page={limit}", ct)).Select(c => new CodeCommit(S(c, "id"), S(c, "author_name"), S(c, "message"), When(S(c, "authored_date")), [])).ToList();
            case "bitbucket": return Array(await Json(r, $"{api}/commits/{E(await Place(r, at, ct))}?path={E(path)}&pagelen={limit}", ct), "values").Select(b => new CodeCommit(S(b, "hash"), S(b, "author", "raw").Split('<')[0].Trim(), S(b, "message"), When(S(b, "date")), [])).ToList();
            default: return Array(await Json(r, $"{api}/commits?searchCriteria.itemPath={E("/" + path)}&{AzureAt(at, "searchCriteria.itemVersion")}&searchCriteria.$top={limit}&api-version=6.0", ct), "value").Select(a => new CodeCommit(S(a, "commitId"), S(a, "author", "name"), S(a, "comment"), When(S(a, "author", "date")), [])).ToList();
        }
    });
}
