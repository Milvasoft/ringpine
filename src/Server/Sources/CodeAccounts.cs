using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LogServer.Access;
using LogServer.Alerts;
using LogServer.Ingest;
using LogServer.Query;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Sources;

/// <summary>Bir kez bağlanan git hesabı: organizasyon, grup ya da çalışma alanı. Depolar anahtarı buradan alır.</summary>
/// <param name="Token">Salt okuma anahtarı (korunmuş). Dışarıya hiç verilmez.</param>
/// <param name="Expires">Anahtarın biteceği gün; yazılmadıysa null.</param>
public sealed record CodeAccount(string Id, string Name, string Kind, string Url, string Token, DateTime? Expires, DateTime Created, string By);
/// <summary>Hesabın son okunuşu. Hata olursa önceki depo listesi durur.</summary>
public sealed record AccountState(DateTime Time, string Error, HostRepo[] Repos, bool Warned = false);
/// <summary>Bu pipeline başarıyla bitince hangi servisler deploy edilmiş sayılır.</summary>
/// <param name="Url">Pipeline'ın deposu.</param>
/// <param name="Branch">Boşsa bütün dallar sayılır.</param>
public sealed record PipelineRule(string Url, string Pipeline, string Project, string[] Services, string Env, string Branch, bool On)
{
    public string Key => $"{Url}|{Pipeline}";
}
/// <summary>Bir servisin loglarda görülen hali.</summary>
public sealed record SeenService(string Project, string Service, string[] Envs, string Commit);

/// <summary>Adlardan servis, depo ve pipeline eşleştirme. Yalnızca öneri üretir; kaydı kişi onaylar.</summary>
public static class CodeMatch
{
    public const double Enough = .5, Gap = .08;
    private static readonly HashSet<string> Plain = ["api", "apis", "app", "apps", "web", "backend", "back", "end", "frontend", "front", "server", "service", "services", "svc", "ui", "client", "worker", "workers", "core", "repo", "main", "test", "prod", "dev", "staging", "src", "the"];

    internal static HashSet<string> Words(string s, bool camel)
    {
        var b = new StringBuilder();
        for (var i = 0; i < s.Length; i++)
        {
            if (!char.IsLetterOrDigit(s[i])) { b.Append(' '); continue; }
            if (camel && i > 0 && char.IsUpper(s[i]) && (char.IsLower(s[i - 1]) || i + 1 < s.Length && char.IsUpper(s[i - 1]) && char.IsLower(s[i + 1]))) b.Append(' ');
            b.Append(char.ToLowerInvariant(s[i]));
        }

        return [.. b.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => w switch { "backend" or "server" => "api", "frontend" or "ui" or "webapp" => "web", _ => w })];
    }

    private static double Weight(IEnumerable<string> words) => words.Sum(w => Plain.Contains(w) ? .25 : 1);

    private static double Same(HashSet<string> a, HashSet<string> b)
    {
        var both = a.Intersect(b).ToList();
        if (both.Any(w => !Plain.Contains(w))) return Weight(both) / Weight(a.Union(b));
        // "shop-hub" ile "shophub": ayırıcı farkı ad farkı değildir
        static string Joined(HashSet<string> x) => string.Concat(x.Where(w => !Plain.Contains(w)));
        return Joined(a) is { Length: > 2 } j && j == Joined(b) ? .9 : 0;
    }

    /// <summary>0 ile 1 arası; ayırt edici hiçbir sözcük ortak değilse 0.</summary>
    public static double Score(string service, HostRepo r)
    {
        var best = 0.0;
        foreach (var a in new[] { Named(service, false), Named(service, true) })
            foreach (var camel in new[] { false, true })
            {
                // Projenin ayırt edici sözcükleri depoya katılır; "ShopApp" projesindeki "App" katılmaz
                var own = Words(r.Name, camel);
                best = Math.Max(best, Math.Max(Same(a, own), Same(a, [.. own, .. Words(r.Group.Split('/')[^1], camel).Where(w => !Plain.Contains(w))])));
            }

        var (mine, its) = (Role(Named(service, true)), Role(Words(r.Name, true)));
        return best == 0 || mine.Length == 0 || its.Length == 0 ? best : mine == its ? Math.Min(1, best + .1) : best * .6;
    }

    /// <summary>Servis adındaki ortam ve sıra numarası depoyu anlatmaz: "shop-worker-test-01" shop-worker'dır.</summary>
    private static HashSet<string> Named(string service, bool camel)
    {
        var all = Words(service, camel);
        var left = all.Where(w => !Trial.Contains(w) && !Live.Contains(w) && !w.All(char.IsAsciiDigit)).ToHashSet();
        return left.Count > 0 ? left : all;
    }

    private static string Role(HashSet<string> w) => w.Overlaps(["worker", "workers"]) ? "worker" : w.Overlaps(["web", "app", "client"]) ? "web" : w.Contains("api") ? "api" : "";

    /// <summary>En uygun depolar. İlki ancak diğerlerinden belirgin biçimde iyiyse önerilir.</summary>
    public static (HostRepo? Sure, List<HostRepo> Near) Best(string service, IEnumerable<HostRepo> repos)
    {
        var l = repos.Select(r => (Repo: r, Score: Score(service, r))).Where(x => x.Score > 0).OrderByDescending(x => x.Score).ThenBy(x => x.Repo.Name.Length).ToList();
        var sure = l.Count > 0 && l[0].Score >= Enough && (l.Count == 1 || l[0].Score - l[1].Score >= Gap) ? l[0].Repo : null;
        return (sure, [.. l.Take(5).Select(x => x.Repo)]);
    }

    private static readonly HashSet<string> Live = ["prod", "prd", "production", "live", "canli", "canlı", "master"], Trial = ["test", "tst", "staging", "stage", "stg", "dev", "development", "uat", "qa", "preprod"], Ship = ["deploy", "deployment", "release", "publish", "cd", "ship", "yayin", "yayın"];
    /// <summary>Yalnızca derleyen ve paket yayınlayan pipeline'ların sözcükleri: ikisi de sunucuya bir şey kurmaz.</summary>
    private static readonly HashSet<string> Checks = ["ci", "build", "lint", "check", "checks"], Package = ["nuget", "npm", "pypi", "maven", "package", "packages", "sdk"];
    private static int Side(string s) { var w = Words(s, true); return w.Overlaps(Trial) ? -1 : w.Overlaps(Live) ? 1 : 0; }

    /// <summary>Pipeline'ın deploy ettiği servisler, ortam ve deploy sayılıp sayılmayacağı.</summary>
    /// <param name="alone">Deponun tek pipeline'ı mı?</param>
    public static (string[] Services, string Env, bool On) Suggest(string pipeline, bool alone, IReadOnlyList<SeenService> services)
    {
        var words = Words(pipeline, true);
        words.UnionWith(Words(pipeline, false));
        // Yalnızca bir servise özgü sözcük geçiyorsa pipeline o servisindir: "Deploy web" web'i deploy eder
        var sets = services.Select(s => Words(s.Service, false)).ToList();
        var own = services.Where((_, i) => sets[i].Any(w => words.Contains(w) && !sets.Where((_, k) => k != i).Any(o => o.Contains(w)))).ToArray();
        var mine = own.Length > 0 && services.Count > 1 ? own : [.. services];
        var envs = mine.SelectMany(s => s.Envs).Where(e => e.Length > 0).Distinct().ToArray();
        var side = Side(pipeline);
        var fit = side == 0 ? envs : [.. envs.Where(e => Side(e) == side)];
        var env = fit.Length == 1 ? fit[0] : "";
        // Pipeline adı "prod" derken bu sunucuya yalnızca test logu geliyorsa deploy burada görünmemeli
        var other = side != 0 && envs.Length > 0 && envs.All(e => Side(e) == -side);
        // CI ve CD ayrıysa ikisi birden her deploy'u iki kez yazardı; "CI - Build & Test"teki test de ortam değildir
        var ships = words.Overlaps(["deploy", "deployment", "cd"]);
        if (!ships && (words.Overlaps(Package) || !alone && words.Overlaps(Checks))) other = true;
        return ([.. mine.Select(s => s.Service).Take(20)], env, !other && (alone || side != 0 || words.Overlaps(Ship)));
    }
}

/// <summary>Bağlı git hesapları, depo listeleri, eşleştirme önerileri ve pipeline'lardan deploy kaydı.</summary>
public sealed class CodeAccounts(ClickHouse ch, MetaStore meta, CodeLinks links, CodeReader reader, Commits commits, Pipeline pipe, AlertWorker alerts, Settings settings, ILogger<CodeAccounts> log)
{
    private readonly ClickHouse _ch = ch;
    private readonly MetaStore _meta = meta;
    private readonly CodeLinks _links = links;
    private readonly CodeReader _reader = reader;
    private readonly Commits _commits = commits;
    private readonly Pipeline _pipe = pipe;
    private readonly AlertWorker _alerts = alerts;
    private readonly Settings _s = settings;
    private readonly ILogger<CodeAccounts> _log = log;
    // Commit'in depoda olup olmadığı değişmez; aynı soru git sunucusuna yeniden gitmesin
    private readonly ConcurrentDictionary<string, bool> _has = new();
    private readonly ConcurrentDictionary<string, DateTime> _polled = new();

    public Task<List<CodeAccount>> All(CancellationToken ct) => CodeLinks.Accounts(_meta, ct);
    public async Task<Dictionary<string, AccountState>> States(CancellationToken ct) => (await _meta.List("account_state", ct)).ToDictionary(x => x.Key, x => x.Value.Deserialize<AccountState>()!);
    public async Task<List<PipelineRule>> Rules(CancellationToken ct) => [.. (await _meta.List("pipeline_rule", ct)).Select(x => x.Value.Deserialize<PipelineRule>()!)];
    /// <summary>Kaydı olmayan kural anahtarı da güvenle kullanılabilsin diye özetlenir.</summary>
    private static string Id(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..32];
    internal static Repo As(CodeAccount a, string url) => new("", "", a.Kind, url, "", "", [], a.Token) { Account = a.Id };

    /// <summary>Depo listesini yeniden okur. Okunamazsa eski liste kalır ve sorun bir kez bildirilir.</summary>
    public async Task<AccountState> Refresh(CodeAccount a, CancellationToken ct)
    {
        var old = (await _meta.Get("account_state", a.Id, ct))?.Deserialize<AccountState>();
        AccountState s;
        try { s = new(DateTime.UtcNow, "", [.. await _reader.Repositories(As(a, a.Url), ct)], old?.Warned ?? false); }
        catch (CodeException e)
        {
            s = new(DateTime.UtcNow, e.Message, old?.Repos ?? [], old?.Warned ?? false);
            if (e.Message == "code_auth" && old is { Error: not "code_auth" }) await _alerts.Trouble("code_account", a.Name);
        }

        await Keep(a.Id, s, ct);
        return s;
    }

    private Task Keep(string id, AccountState s, CancellationToken ct) => _meta.Put("account_state", id, JsonSerializer.Serialize(s), ct);

    /// <summary>Son 30 günde log yollayan servisler; varsa en son görülen commit'iyle.</summary>
    public async Task<List<SeenService>> Services(CancellationToken ct)
    {
        var r = await _ch.Query($$"""
            SELECT m.project AS project, m.service AS service, m.envs AS envs, v.commit AS commit FROM
              (SELECT project, service, groupUniqArray(20)(env) AS envs, sum(count) AS total FROM {{_ch.Db}}.pattern_minutes WHERE minute > now() - INTERVAL 30 DAY AND service != '' GROUP BY project, service) AS m
              LEFT JOIN (SELECT project, service, argMax(c, seen) AS commit FROM (SELECT project, service, version, max(last_seen) AS seen, if(max(x.commit) != '', max(x.commit), version) AS c FROM {{_ch.Db}}.versions AS x GROUP BY project, service, version) GROUP BY project, service) AS v USING (project, service)
            ORDER BY m.total DESC LIMIT 1000
            """, null, ct);
        return [.. r.Select(x => new SeenService(Str(x, "project"), Str(x, "service"), [.. x.GetProperty("envs").EnumerateArray().Select(e => e.GetString()!).Order()], Str(x, "commit") is var c && CodeReader.IsCommit(c) ? c.ToLowerInvariant() : ""))];
    }

    public sealed record Match(string Project, string Service, string Url, string By, string[] Near);

    /// <summary>Deposu olmayan servisler için öneriler. Önce commit'e, bulunamazsa ada bakılır.</summary>
    /// <returns>More: süre doldu, kalan commit'ler sonraki istekte aranır.</returns>
    public async Task<(List<Match> Matches, List<(CodeAccount Account, HostRepo Repo)> Repos, bool More)> Matches(CancellationToken ct)
    {
        var states = await States(ct);
        var repos = (await All(ct)).SelectMany(a => (states.GetValueOrDefault(a.Id)?.Repos ?? []).Select(r => (Account: a, Repo: r))).DistinctBy(x => x.Repo.Url).ToList();
        if (repos.Count == 0) return ([], repos, false);
        var known = await _links.All(ct);
        var skip = (await _meta.List("repo_none", ct)).Select(x => x.Key).ToHashSet();
        var open = (await Services(ct)).Where(s => CodeLinks.For(known, s.Project, s.Service) is null && !skip.Contains($"{s.Project}|{s.Service}")).ToList();
        var by = repos.ToDictionary(x => x.Repo.Url);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(12));
        var found = new ConcurrentDictionary<string, string>();
        var more = false;
        try
        {
            await Parallel.ForEachAsync(open.Where(s => s.Commit.Length > 0).DistinctBy(s => s.Commit), new ParallelOptions { MaxDegreeOfParallelism = 6, CancellationToken = limit.Token }, async (s, stop) =>
            {
                // Adı yakın olandan başlanır; doğru depo çoğunlukla ilk sorudadır
                foreach (var (a, r) in repos.OrderByDescending(x => CodeMatch.Score(s.Service, x.Repo)).Take(300))
                {
                    var key = $"{s.Commit}|{r.Url}";
                    if (!_has.TryGetValue(key, out var yes))
                    {
                        try { yes = await _reader.Has(As(a, r.Url), s.Commit, stop); }
                        catch (CodeException e) when (e.Message == "code_rate") { return; }
                        catch (CodeException) { continue; }
                        if (_has.Count > 200_000) _has.Clear();
                        _has[key] = yes;
                    }

                    if (yes) { found[s.Commit] = r.Url; return; }
                }
            });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { more = true; }

        var all = repos.Select(x => x.Repo).ToList();
        return ([.. open.Select(s =>
        {
            var (sure, near) = CodeMatch.Best(s.Service, all);
            return found.TryGetValue(s.Commit, out var url) ? new Match(s.Project, s.Service, url, "commit", []) : new Match(s.Project, s.Service, sure?.Url ?? "", sure is null ? "" : "name", [.. near.Select(r => r.Url)]);
        })], repos, more);
    }

    public sealed record Line(string Url, string Pipeline, string Project, string[] Services, string Env, string Branch, bool On, bool Saved, HostRun? Last);

    /// <summary>Hesaplardan bağlanmış depoların pipeline'ları: kayıtlı kurallar ve kuralı olmayanlar için öneriler.</summary>
    public async Task<(List<Line> Lines, Dictionary<string, string> Errors)> Pipelines(CancellationToken ct)
    {
        var rules = (await Rules(ct)).ToDictionary(r => r.Key);
        var seen = (await Services(ct)).ToDictionary(s => (s.Project, s.Service));
        var lines = new ConcurrentBag<Line>();
        var errors = new ConcurrentDictionary<string, string>();
        await Parallel.ForEachAsync((await _links.All(ct)).Where(r => r.Account.Length > 0).GroupBy(r => r.Url), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (g, stop) =>
        {
            List<HostRun> runs = [];
            try { runs = await _reader.Runs(g.First(), stop); }
            catch (CodeException e) { errors[g.Key] = e.Message; }
            var names = runs.GroupBy(r => r.Pipeline).ToDictionary(x => x.Key, x => x.MaxBy(r => r.At));
            var services = g.Where(r => r.Service.Length > 0).Select(r => seen.GetValueOrDefault((r.Project, r.Service)) ?? new(r.Project, r.Service, [], "")).ToList();
            foreach (var name in names.Keys.Union(rules.Values.Where(r => r.Url == g.Key).Select(r => r.Pipeline)))
            {
                var last = names.GetValueOrDefault(name);
                if (rules.TryGetValue($"{g.Key}|{name}", out var rule)) { lines.Add(new(rule.Url, name, rule.Project, rule.Services, rule.Env, rule.Branch, rule.On, true, last)); continue; }
                // Kural tek projeye yazar; servisleri birden çok projedeyse ilki önerilir
                foreach (var p in services.GroupBy(s => s.Project).Take(1))
                {
                    var (mine, env, on) = CodeMatch.Suggest(name, names.Count == 1, [.. p]);
                    lines.Add(new(g.Key, name, p.Key, mine, env, last?.Branch is { Length: > 0 } b && names.Count == 1 ? b : "", on, false, last));
                }
            }
        });
        return ([.. lines.OrderBy(l => l.Url).ThenBy(l => l.Pipeline)], new(errors));
    }

    /// <summary>Kuralı olan depoların yeni çalışmalarını deploy olarak yazar.</summary>
    /// <param name="force">Sıklık sınırına bakmadan şimdi okur.</param>
    public async Task<int> Poll(CancellationToken ct, bool force = false)
    {
        var rules = (await Rules(ct)).Where(r => r.On).GroupBy(r => r.Url).ToList();
        if (rules.Count == 0) return 0;
        var repos = (await _links.All(ct)).Where(r => r.Account.Length > 0).GroupBy(r => r.Url).ToDictionary(g => g.Key, g => g.First());
        // Çok depoda git sunucusunun saatlik sınırı dolmasın: saatte en çok 900 istek
        var wait = TimeSpan.FromSeconds(Math.Max(_s.AlertSeconds * 4 - 5, rules.Count * 4));
        var due = rules.Where(g => repos.ContainsKey(g.Key) && (force || !_polled.TryGetValue(g.Key, out var t) || DateTime.UtcNow - t >= wait)).ToList();
        var read = new ConcurrentDictionary<string, List<HostRun>>();
        await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (g, stop) =>
        {
            _polled[g.Key] = DateTime.UtcNow;
            try { read[g.Key] = await _reader.Runs(repos[g.Key], stop); }
            catch (CodeException e) { _log.LogWarning("The pipelines of {Repo} could not be read: {Error}", g.Key, e.Message); }
        });
        var saved = 0;
        foreach (var g in due)
        {
            if (!read.TryGetValue(g.Key, out var runs)) continue;
            var repo = repos[g.Key];
            foreach (var rule in g)
            {
                var mine = runs.Where(r => r.Pipeline == rule.Pipeline && (rule.Branch.Length == 0 || r.Branch == rule.Branch)).OrderBy(r => r.At).ToList();
                if (mine.Count == 0) continue;
                var id = Id(rule.Key);
                var before = (await _meta.Get("pipeline_seen", id, ct))?.Deserialize<string[]>();
                // İlk okuyuşta yalnızca şu an çalışan sürüm yazılır, geçmiş deploy'lar değil
                var fresh = before is null ? mine[^1..] : mine.Where(r => !before.Contains(r.Id)).ToList();
                if (fresh.Count == 0) continue;
                var from = new Hook("account", "", repo.Kind, rule.Project, rule.Services, rule.Env, "", "", false, "", true, default, "");
                foreach (var run in fresh)
                {
                    var release = new DeployHooks.Release(run.Commit[..7].ToLowerInvariant(), run.Commit.ToLowerInvariant(), rule.Env, run.Url, _pipe.Masker.Output(run.Message), run.At);
                    var made = new List<Deploy>();
                    foreach (var service in rule.Services) made.Add(await DeployHooks.Save(_meta, _commits, from, service, release, ct));
                    await _meta.Run(made.Select(d => d with { Time = run.At }), ct);
                    saved += made.Count;
                }

                await _meta.Put("pipeline_seen", id, JsonSerializer.Serialize(mine.Select(r => r.Id).Reverse().Concat(before ?? []).Distinct().Take(200)), ct);
            }
        }

        return saved;
    }

    /// <summary>Saatte bir depo listesi; anahtar bitmeden yedi gün önce bir kez uyarı.</summary>
    public async Task Look(CancellationToken ct)
    {
        var states = await States(ct);
        foreach (var a in await All(ct))
        {
            var s = states.GetValueOrDefault(a.Id);
            if (s is null || DateTime.UtcNow - s.Time > TimeSpan.FromHours(1)) s = await Refresh(a, ct);
            if (a.Expires is not { } end || s.Warned || end - DateTime.UtcNow > TimeSpan.FromDays(7)) continue;
            await _alerts.Trouble("code_token", $"{a.Name} ({end:yyyy-MM-dd})");
            await Keep(a.Id, s with { Warned = true }, ct);
        }
    }

    // ---- uçlar

    public sealed record AccountRequest(string? Name, string? Kind, string? Url, string? Token = null, int? Days = null);
    public sealed record LinkRequest(LinkItem[]? Links, bool? Ai = null);
    /// <param name="Url">Boşsa servisin deposu yoktur ve bir daha sorulmaz.</param>
    public sealed record LinkItem(string? Project, string? Service, string? Url);
    public sealed record RulesRequest(PipelineRule[]? Rules);

    private static string Token(string? s) => (s ?? "").Trim() is { Length: > 0 and <= 4000 } t && !t.Any(char.IsControl) ? t : throw new ArgumentException("account_token");
    private static DateTime? End(int? days) => days is null or 0 ? null : days is > 0 and <= 3660 ? DateTime.UtcNow.AddDays(days.Value) : throw new ArgumentException("account_days");
    private static CodeAccount Read(AccountRequest r, Protector p, string by)
    {
        if (!CodeReader.Supports(r.Kind ?? "")) throw new ArgumentException("repo_kind");
        var url = CodeReader.AccountUrl(r.Kind!, r.Url);
        var name = AccessEndpoints.Text(r.Name, 80);
        return new(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)), name.Length > 0 ? name : new Uri(url).AbsolutePath.Trim('/') is { Length: > 0 } n ? Uri.UnescapeDataString(n) : new Uri(url).Host, r.Kind!, url, p.Protect(Token(r.Token)), End(r.Days), DateTime.UtcNow, by);
    }

    public static void Map(WebApplication app)
    {
        static async Task<CodeAccount> One(MetaStore m, string id, CancellationToken ct) => (await m.Get("account", id, ct))?.Deserialize<CodeAccount>() ?? throw new KeyNotFoundException();
        static object Shown(CodeAccount a, AccountState? s, int linked) => new { a.Id, a.Name, a.Kind, a.Url, a.Expires, a.Created, a.By, repos = s?.Repos.Length ?? 0, linked, read = s?.Time, error = s?.Error ?? "" };

        app.MapGet("/api/settings/accounts", async (CodeAccounts x, CodeLinks links, CancellationToken ct) =>
        {
            var states = await x.States(ct);
            var used = (await links.All(ct)).CountBy(r => r.Account).ToDictionary();
            return Results.Json((await x.All(ct)).OrderBy(a => a.Name).Select(a => Shown(a, states.GetValueOrDefault(a.Id), used.GetValueOrDefault(a.Id))));
        }).Need(Perm.Settings);
        app.MapPost("/api/settings/accounts", async (HttpContext c, CodeAccounts x, MetaStore m, Protector p, Activity log, AccountRequest r, CancellationToken ct) =>
        {
            var a = Read(r, p, c.Actor().Name);
            var all = await x.All(ct);
            if (all.Count >= 50) throw new ArgumentException("account_many");
            if (all.Any(o => o.Url.Equals(a.Url, StringComparison.OrdinalIgnoreCase))) throw new ArgumentException("account_twice");
            // Okunamayan hesap kaydedilmez: yanlış anahtar hemen görünür
            var repos = await x._reader.Repositories(As(a, a.Url), ct);
            if (repos.Count == 0) throw new CodeException("account_empty");
            await m.Put("account", a.Id, JsonSerializer.Serialize(a), ct);
            var s = new AccountState(DateTime.UtcNow, "", [.. repos]);
            await x.Keep(a.Id, s, ct);
            await log.Add(c, "account.create", a.Name, a.Url);
            return Results.Json(Shown(a, s, 0), statusCode: 201);
        }).Need(Perm.Settings);
        app.MapPut("/api/settings/accounts/{id}", async (HttpContext c, CodeAccounts x, MetaStore m, Protector p, Activity log, string id, AccountRequest r, CancellationToken ct) =>
        {
            var old = await One(m, id, ct);
            var a = old with { Name = r.Name is null ? old.Name : AccessEndpoints.Required(AccessEndpoints.Text(r.Name, 80), "name_required"), Token = r.Token is null ? old.Token : p.Protect(Token(r.Token)), Expires = r.Days is null ? r.Token is null ? old.Expires : null : End(r.Days) };
            if (r.Token is not null) await x._reader.Repositories(As(a, a.Url), ct);
            await m.Put("account", id, JsonSerializer.Serialize(a), ct);
            if (a.Expires != old.Expires && (await m.Get("account_state", id, ct))?.Deserialize<AccountState>() is { Warned: true } s) await x.Keep(id, s with { Warned = false }, ct);
            if (r.Token is not null) await x.Refresh(a, ct);
            await log.Add(c, "account.update", a.Name, r.Token is null ? "" : "new token");
            return Results.NoContent();
        }).Need(Perm.Settings);
        app.MapPost("/api/settings/accounts/{id}/refresh", async (CodeAccounts x, MetaStore m, string id, CancellationToken ct) => { var s = await x.Refresh(await One(m, id, ct), ct); return Results.Json(new { repos = s.Repos.Length, error = s.Error }); }).Need(Perm.Settings);
        app.MapDelete("/api/settings/accounts/{id}", async (HttpContext c, CodeAccounts x, MetaStore m, Activity log, string id, CancellationToken ct) =>
        {
            var a = await One(m, id, ct);
            // Adresler kalır, satır bağlantıları çalışır; anahtar gittiği için kod artık okunamaz
            var mine = (await m.List("repo", ct)).Select(v => v.Value.Deserialize<Repo>()!).Where(r => r.Account == id).ToList();
            var urls = mine.Select(r => r.Url).ToHashSet();
            await m.PutAll([.. mine.Select(r => ("repo", r.Key, JsonSerializer.Serialize(r with { Account = "", Ai = false }), false)), .. (await x.Rules(ct)).Where(r => urls.Contains(r.Url)).SelectMany(r => new[] { ("pipeline_rule", Id(r.Key), "{}", true), ("pipeline_seen", Id(r.Key), "[]", true) }), ("account", id, "{}", true), ("account_state", id, "{}", true)], ct);
            await log.Add(c, "account.delete", a.Name, a.Url);
            return Results.NoContent();
        }).Need(Perm.Settings);

        app.MapGet("/api/settings/repos/matches", async (CodeAccounts x, MetaStore m, CancellationToken ct) =>
        {
            var (matches, repos, more) = await x.Matches(ct);
            return Results.Json(new { services = matches.OrderBy(s => s.By switch { "commit" => 0, "name" => 1, _ => 2 }).ThenBy(s => s.Service).Select(s => new { project = Project.Shown(s.Project), s.Service, s.Url, s.By, s.Near }), repos = repos.Select(r => new { r.Repo.Url, r.Repo.Name, r.Repo.Group, r.Repo.Branch, account = r.Account.Id }), more, ignored = (await m.List("repo_none", ct)).Count });
        }).Need(Perm.Settings);
        app.MapPost("/api/settings/repos/links", async (HttpContext c, CodeAccounts x, MetaStore m, Activity log, LinkRequest r, CancellationToken ct) =>
        {
            if (r.Links is not { Length: > 0 and <= 1000 } items) throw new ArgumentException("links_empty");
            var states = await x.States(ct);
            var repos = (await x.All(ct)).SelectMany(a => (states.GetValueOrDefault(a.Id)?.Repos ?? []).Select(h => (Account: a, Repo: h))).DistinctBy(h => h.Repo.Url).ToDictionary(h => h.Repo.Url);
            var old = (await m.List("repo", ct)).Select(v => v.Value.Deserialize<Repo>()!).ToDictionary(o => o.Key);
            var rows = new List<(string, string, string, bool)>();
            foreach (var i in items)
            {
                var service = AccessEndpoints.Text(i.Service, 200);
                var key = $"{CodeLinks.Known(m, i.Project)}|{service}";
                if (string.IsNullOrEmpty(i.Url)) { AccessEndpoints.Required(service, "links_empty"); rows.Add(("repo_none", key, "{}", false)); continue; }
                if (!repos.TryGetValue(i.Url, out var h)) throw new ArgumentException("link_unknown");
                var before = old.GetValueOrDefault(key);
                rows.Add(("repo", key, JsonSerializer.Serialize(new Repo(CodeLinks.Known(m, i.Project), service, h.Account.Kind, h.Repo.Url, h.Repo.Branch, "", before?.Paths ?? [], "", r.Ai ?? before?.Ai ?? false) { Account = h.Account.Id }), false));
            }

            await m.PutAll(rows, ct);
            var linked = rows.Count(v => v.Item1 == "repo");
            await log.Add(c, "repo.link", $"{linked}", string.Join(", ", items.Where(i => !string.IsNullOrEmpty(i.Url)).Select(i => i.Service).Take(30)) + (r.Ai == true ? "; AI may read the code" : ""));
            return Results.Json(new { linked, ignored = rows.Count - linked });
        }).Need(Perm.Settings);
        app.MapDelete("/api/settings/repos/ignored", async (MetaStore m, CancellationToken ct) => { var l = await m.List("repo_none", ct); await m.PutAll(l.Select(v => ("repo_none", v.Key, "{}", true)), ct); return Results.Json(new { restored = l.Count }); }).Need(Perm.Settings);

        app.MapGet("/api/settings/pipelines", async (CodeAccounts x, CancellationToken ct) =>
        {
            var (lines, errors) = await x.Pipelines(ct);
            return Results.Json(new { pipelines = lines.Select(l => new { l.Url, l.Pipeline, project = Project.Shown(l.Project), l.Services, l.Env, l.Branch, l.On, l.Saved, last = l.Last is { } r ? new { time = r.At, r.Branch, commit = r.Commit, r.Url } : null }), errors });
        }).Need(Perm.Settings);
        app.MapPut("/api/settings/pipelines", async (HttpContext c, CodeAccounts x, CodeLinks links, MetaStore m, Activity log, RulesRequest r, CancellationToken ct) =>
        {
            if (r.Rules is not { Length: > 0 and <= 1000 } l) throw new ArgumentException("rules_empty");
            var urls = (await links.All(ct)).Where(v => v.Account.Length > 0).Select(v => v.Url).ToHashSet();
            var rules = l.Select(v => new PipelineRule(urls.Contains(v.Url ?? "") ? v.Url! : throw new ArgumentException("link_unknown"), AccessEndpoints.Required(AccessEndpoints.Text(v.Pipeline, 200), "hook_pipelines"), CodeLinks.Known(m, v.Project),
                (v.Services ?? []).Select(s => AccessEndpoints.Text(s, 200)).Where(s => s.Length > 0).Distinct().ToArray() is { Length: <= 20 } s && (s.Length > 0 || !v.On) ? s : throw new ArgumentException("hook_services"), AccessEndpoints.Text(v.Env, 100), AccessEndpoints.Text(v.Branch, 200), v.On)).ToList();
            await m.PutAll(rules.Select(v => ("pipeline_rule", Id(v.Key), JsonSerializer.Serialize(v), false)), ct);
            await log.Add(c, "pipeline.update", $"{rules.Count(v => v.On)}", string.Join(", ", rules.Where(v => v.On).Select(v => v.Pipeline).Take(30)));
            var deploys = await x.Poll(ct, force: true);
            return Results.Json(new { rules = rules.Count, deploys });
        }).Need(Perm.Settings);
    }
}

public sealed class CodeAccountWorker(CodeAccounts accounts, MetaStore meta, Bootstrap boot, Settings settings, ILogger<CodeAccountWorker> log) : BackgroundService
{
    private readonly CodeAccounts _accounts = accounts;
    private readonly MetaStore _meta = meta;
    private readonly Bootstrap _boot = boot;
    private readonly Settings _s = settings;
    private readonly ILogger<CodeAccountWorker> _log = log;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try
        {
            await _boot.SchemaReady.WaitAsync(stop);
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(_s.AlertSeconds), stop);
                try { if (_boot.Works && !_meta.Paused && (await _accounts.All(stop)).Count > 0 && await _meta.Lease("accounts", TimeSpan.FromMinutes(5), stop)) { await _accounts.Look(stop); await _accounts.Poll(stop); } }
                catch (Exception e) when (!stop.IsCancellationRequested && e is ClickHouseException or HttpRequestException or TaskCanceledException or JsonException or ArgumentException) { _log.LogWarning("The git accounts could not be read, will retry: {Error}", e.Message.Split('\n')[0]); }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }
}
