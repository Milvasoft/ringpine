using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LogServer;
using LogServer.Access;
using LogServer.Ai;
using LogServer.Query;
using LogServer.Sources;
using LogServer.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Server.Tests;

public class SourcesTests
{
    private const string B64 = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    private static string Vlq(params int[] v)
    {
        var b = new StringBuilder();
        foreach (var n in v) { var x = n < 0 ? (-n << 1) | 1 : n << 1; do { var d = x & 31; x >>= 5; b.Append(B64[x > 0 ? d | 32 : d]); } while (x > 0); }
        return b.ToString();
    }

    // İkinci satır: 0. sütun cart.ts 1:1, 40. sütun cart.ts 5:3 (total), 90. sütun kütüphane
    private static readonly string Mappings = $";{Vlq(0, 0, 0, 0)},{Vlq(40, 0, 4, 2, 0)},{Vlq(50, 1, -4, -2)}";
    private static byte[] MapFile(string extra = "") => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { version = 3, sources = new[] { "webpack://shop/./src/cart.ts", "../node_modules/lib/index.js" }, names = new[] { "total" }, sourcesContent = new[] { "one\ntwo\nthree\nfour\n  return items.sum\nsix\nseven\neight\nnine", null }, mappings = Mappings })[..^1] + extra + "}");

    [Fact]
    public void Sources_map_finds_file_line_name_and_code()
    {
        Assert.Null(SourceMap.Check(MapFile()));
        var r = SourceMap.Find(MapFile(), [(2, 45), (2, 1), (2, 95), (9, 1)]);
        Assert.Equal((5, 3, "total", false), (r[0]!.Line, r[0]!.Column, r[0]!.Name, r[0]!.Library));
        Assert.EndsWith("src/cart.ts", r[0]!.File);
        Assert.Equal(2, r[0]!.From);
        Assert.Equal("  return items.sum", r[0]!.Context[5 - r[0]!.From]);
        Assert.Equal(1, r[1]!.Line);
        Assert.True(r[2]!.Library);
        Assert.Empty(r[2]!.Context);
    }

    [Fact]
    public void Sources_map_in_sections_and_with_a_guard_line()
    {
        var inner = Encoding.UTF8.GetString(MapFile());
        var file = Encoding.UTF8.GetBytes(")]}'\n{\"version\":3,\"sections\":[{\"offset\":{\"line\":0,\"column\":0},\"map\":" + inner + "},{\"offset\":{\"line\":10,\"column\":0},\"map\":" + inner + "}]}");
        Assert.Null(SourceMap.Check(file));
        var r = SourceMap.Find(file, [(12, 45), (2, 45)]);
        Assert.Equal(5, r[0]!.Line);
        Assert.Equal(5, r[1]!.Line);
    }

    [Theory]
    [InlineData("{}", "sourcemap_version")]
    [InlineData("{\"version\":2}", "sourcemap_version")]
    [InlineData("{\"version\":3}", "sourcemap_invalid")]
    [InlineData("var a = 1", "sourcemap_invalid")]
    [InlineData("[1]", "sourcemap_version")]
    public void Sources_bad_maps_are_refused(string text, string code) => Assert.Equal(code, SourceMap.Check(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public void Sources_damaged_mappings_never_throw()
    {
        foreach (var m in new[] { "!!!!", "gggggggggggggggggggggg", ",,;;;A", "zzzzzzzzzzzzzzzzzzzzzzzzzzzzA", Vlq(0, 99, 5, 5), Vlq(0, 0, -9, 0) })
            Assert.Null(SourceMap.Find(Encoding.UTF8.GetBytes("{\"version\":3,\"sources\":[\"a.ts\"],\"names\":[],\"mappings\":\"" + m + "\"}"), [(1, 500)])[0]);
    }

    [Fact]
    public void Sources_uploaded_name_is_matched_by_the_end_of_the_address()
    {
        Assert.Equal("assets/a.js", SourceMaps.Name("./assets/a.js.map"));
        Assert.Equal("a.js", SourceMaps.Match(["a.js", "b.js"], "https://shop.example.com/a.js?v=3"));
        Assert.Equal("assets/a.js", SourceMaps.Match(["a.js", "assets/a.js"], "https://shop.example.com/assets/a.js"));
        Assert.Equal("dist/assets/a.js", SourceMaps.Match(["dist/assets/a.js", "x.js"], "https://shop.example.com/assets/a.js"));
        Assert.Null(SourceMaps.Match(["one/index.js", "two/index.js"], "https://shop.example.com/three/index.js"));
        Assert.Throws<ArgumentException>(() => SourceMaps.Name(""));
    }

    [Fact]
    public void Sources_stack_lines_of_each_language()
    {
        var f = Stacks.Parse("TypeError: x is undefined\n    at t (https://shop.example.com/assets/a.js:2:45)\n    at https://shop.example.com/assets/a.js:2:1\nrun@https://shop.example.com/b.js:1:9\n   at Shop.Cart.Total() in /app/Cart.cs:line 42\n\tat com.shop.Cart.total(Cart.java:17)\n  File \"/app/cart.py\", line 8, in total\n    at Array.map (<anonymous>)");
        Assert.Equal("", f[0].File);
        Assert.Equal(("https://shop.example.com/assets/a.js", 2, 45, "t"), (f[1].File, f[1].Line, f[1].Column, f[1].Function));
        Assert.Equal(("https://shop.example.com/assets/a.js", 2, 1), (f[2].File, f[2].Line, f[2].Column));
        Assert.Equal(("run", 9), (f[3].Function, f[3].Column));
        Assert.Equal(("/app/Cart.cs", 42, true), (f[4].File, f[4].Line, f[4].Own));
        Assert.Equal(("com/shop/Cart.java", 17), (f[5].File, f[5].Line));
        Assert.Equal(("/app/cart.py", 8, "total"), (f[6].File, f[6].Line, f[6].Function));
        Assert.Equal("", f[7].File);
        Assert.Equal("total", Stacks.Named("t", "total"));
        Assert.Equal("Cart.total", Stacks.Named("Cart.total", "other"));
    }

    private static Repo R(string kind, string url = "https://git.example.com/shop", string template = "", params PathRule[] paths) => new("", "", kind, url, "", template, paths);

    [Fact]
    public void Sources_links_to_the_line_at_the_commit()
    {
        var rule = new PathRule("/app/", "src/Shop/");
        Assert.Equal("https://git.example.com/shop/blob/abc1234/src/Shop/Cart.cs#L42", CodeLinks.Link(R("github", paths: rule), "/app/Cart.cs", 42, "abc1234"));
        Assert.Equal("https://git.example.com/shop/-/blob/main/src/a%20b.ts#L1", CodeLinks.Link(R("gitlab"), "./src/a b.ts", 1, ""));
        Assert.Contains("version=GCabc1234&line=3", CodeLinks.Link(R("azure"), "src/a.ts", 3, "abc1234"));
        Assert.Equal("https://x.example.com/a.ts?l=3&c=abc1234", CodeLinks.Link(R("custom", "", "https://x.example.com/{path}?l={line}&c={commit}"), "a.ts", 3, "abc1234"));
        // Kuralı olmayan tam yol, üst klasör ve bozuk commit
        Assert.Equal("", CodeLinks.Link(R("github"), "/srv/Cart.cs", 42, "abc1234"));
        Assert.Equal("", CodeLinks.Link(R("github"), "../../secret", 1, "abc1234"));
        Assert.Equal("", CodeLinks.Link(R("github"), "https://evil.example.com/a.js", 1, "abc1234"));
        Assert.Contains("/blob/main/", CodeLinks.Link(R("github"), "a.ts", 1, "x\" onclick=\"y"));
    }

    [Theory]
    [InlineData("custom", "javascript:alert(1)//{path}", "repo_template")]
    [InlineData("custom", "https://{path}/x", "repo_template")]
    [InlineData("custom", "https://x.example.com/a", "repo_template")]
    [InlineData("svn", "", "repo_kind")]
    public void Sources_bad_repositories_are_refused(string kind, string template, string code) =>
        Assert.Equal(code, Assert.Throws<ArgumentException>(() => CodeLinks.Read(new(null, "", kind, "", "", template, null), "")).Message);

    [Theory]
    [InlineData("github", "https://github.com/a/shop", "https://api.github.com/repos/a/shop")]
    [InlineData("github", "https://git.example.com/a/shop", "https://git.example.com/api/v3/repos/a/shop")]
    [InlineData("gitlab", "https://gitlab.com/a/b/shop", "https://gitlab.com/api/v4/projects/a%2Fb%2Fshop")]
    [InlineData("bitbucket", "https://bitbucket.org/a/shop", "https://api.bitbucket.org/2.0/repositories/a/shop")]
    [InlineData("azure", "https://dev.azure.com/org/my%20app/_git/shop", "https://dev.azure.com/org/my%20app/_apis/git/repositories/shop")]
    [InlineData("azure", "https://dev.azure.com/org/_git/shop", "https://dev.azure.com/org/shop/_apis/git/repositories/shop")]
    public void Code_address_of_the_reading_interface(string kind, string url, string api) => Assert.Equal(api, CodeReader.Api(R(kind, url)));

    [Fact]
    public void Code_only_an_address_of_a_repository_is_read() => Assert.Equal("code_repo_address", Assert.Throws<CodeException>(() => CodeReader.Api(R("github", "https://github.com/a"))).Message);

    [Theory]
    [InlineData(".env", true)]
    [InlineData("api/.env.production", true)]
    [InlineData("api/.env.example", false)]
    [InlineData("src/appsettings.Production.json", true)]
    [InlineData("src/appsettings.Development.json", false)]
    [InlineData("deploy/server.pem", true)]
    [InlineData(".ssh/config", true)]
    [InlineData("src/Keys/KeyService.cs", false)]
    [InlineData("src/Environment.cs", false)]
    public void Code_files_with_secrets_stay_closed(string path, bool hidden) => Assert.Equal(hidden, CodeReader.Hidden(path));

    [Fact]
    public void Code_file_of_a_stack_line_is_found_without_guessing()
    {
        string[] paths = ["src/Shop/Cart.cs", "tests/Shop/Cart.cs", "src/Api/Start.cs", "a/Same.cs", "b/Same.cs"];
        string? Of(string file) => CodeReader.Match(R("github"), file, paths).Path;
        Assert.Equal("src/Shop/Cart.cs", Of("/build/agent/src/Shop/Cart.cs"));
        Assert.Equal("src/Shop/Cart.cs", Of(@"C:\build\src\Shop\Cart.cs"));
        Assert.Equal("src/Api/Start.cs", Of("Start.cs"));
        Assert.Null(Of("Same.cs"));
        Assert.Equal(2, CodeReader.Match(R("github"), "Same.cs", paths).Near.Count);
        Assert.Null(Of("Other.cs"));
    }

    [Fact]
    public void Code_a_saved_token_stays_with_its_repository()
    {
        var old = R("github", "https://git.example.com/a/shop") with { Token = "kept", Ai = true };
        CodeLinks.RepoRequest Ask(string url, string? token) => new(null, "", "github", url, "", "", null, token);
        Assert.Equal("kept", CodeLinks.Read(Ask("https://git.example.com/a/shop", null), "", old).Token);
        Assert.Equal("", CodeLinks.Read(Ask("https://git.example.com/a/shop", ""), "", old).Token);
        Assert.Equal("repo_token_again", Assert.Throws<ArgumentException>(() => CodeLinks.Read(Ask("https://evil.example.com/a/shop", null), "", old)).Message);
        Assert.False(CodeLinks.Read(Ask("https://git.example.com/a/shop", null), "").Ai);
    }

    [Fact]
    public void Code_difference_is_written_as_git_reads_it()
    {
        Assert.Equal("", LineDiff.Unified("a\n", "a\n", "f"));
        Assert.Equal("--- a/f\n+++ b/f\n@@ -1,3 +1,3 @@\n a\n-b\n+x\n c\n", LineDiff.Unified("a\nb\nc\n", "a\nx\nc\n", "f"));
        Assert.Contains("\\ No newline at end of file", LineDiff.Unified("a", "b", "f"));
        var far = string.Concat(Enumerable.Range(1, 40).Select(i => i + "\n"));
        Assert.Equal(2, LineDiff.Unified(far, far.Replace("\n5\n", "\nx\n").Replace("\n30\n", "\ny\n"), "f").Split("\n@@ ").Length - 1);
    }

    private static Hook H(string kind, string env = "", string workflow = "") => new("1", "shop", kind, "", ["api"], env, "", workflow, true, "", true, DateTime.UtcNow, "");
    private static DeployHooks.Result Event(Hook h, string kind, string json) { using var d = JsonDocument.Parse(json); return DeployHooks.Read(h, kind, d.RootElement); }
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";

    [Fact]
    public void Sources_github_events_become_deploys()
    {
        var r = Event(H("github", "prod"), "release", "{\"action\":\"published\",\"release\":{\"tag_name\":\"v1.4.2\",\"target_commitish\":\"main\",\"name\":\"Spring\",\"html_url\":\"https://github.com/a/b/releases/1\",\"published_at\":\"2026-01-02T03:04:05Z\"}}").Release!;
        Assert.Equal(("1.4.2", "", "prod", "Spring", new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)), (r.Version, r.Commit, r.Env, r.Message, r.Time));
        Assert.Null(Event(H("github"), "release", "{\"action\":\"created\",\"release\":{\"tag_name\":\"v1\"}}").Release);
        var status = "{\"deployment_status\":{\"state\":\"STATE\",\"log_url\":\"javascript:1\"},\"deployment\":{\"sha\":\"" + Sha + "\",\"ref\":\"main\",\"environment\":\"staging\"}}";
        r = Event(H("github"), "deployment_status", status.Replace("STATE", "success")).Release!;
        Assert.Equal(("0123456", Sha, "staging", ""), (r.Version, r.Commit, r.Env, r.Url));
        Assert.Null(Event(H("github"), "deployment_status", status.Replace("STATE", "pending")).Release);
        var run = "{\"action\":\"completed\",\"workflow_run\":{\"name\":\"Deploy\",\"conclusion\":\"success\",\"head_branch\":\"main\",\"head_sha\":\"" + Sha + "\"},\"repository\":{\"default_branch\":\"main\"}}";
        Assert.NotNull(Event(H("github", workflow: "deploy"), "workflow_run", run).Release);
        Assert.Null(Event(H("github"), "workflow_run", run).Release);
        Assert.Null(Event(H("github", workflow: "deploy"), "workflow_run", run.Replace("\"head_branch\":\"main\"", "\"head_branch\":\"x\"")).Release);
    }

    [Fact]
    public void Sources_pushes_carry_commits_and_odd_bodies_do_not_throw()
    {
        var push = "{\"object_kind\":\"push\",\"ref\":\"refs/heads/main\",\"commits\":[{\"id\":\"" + Sha + "\",\"message\":\"Fix cart\\n\\nmore\",\"timestamp\":\"2026-01-02T03:04:05Z\",\"url\":\"https://x.example.com/c\",\"author\":{\"name\":\"Dev\"},\"added\":[\"a.ts\"],\"modified\":[\"b.ts\",\"a.ts\"],\"removed\":[]}]}";
        foreach (var h in new[] { H("github"), H("gitlab") })
        {
            var r = Event(h, "push", push);
            Assert.Equal("main", r.Branch);
            var c = Assert.Single(r.Commits!);
            Assert.Equal(("Fix cart", "Dev"), (c.Message, c.Author));
            Assert.Equal(["a.ts", "b.ts"], c.Files);
        }

        foreach (var kind in new[] { "push", "release", "deployment", "deployment_status", "workflow_run" })
            foreach (var body in new[] { "{}", "[]", "1", "{\"release\":5,\"commits\":[1,{\"id\":3}],\"ref\":\"refs/heads/x\",\"action\":\"published\"}" }) Assert.Null(Event(H("github", workflow: "x"), kind, body).Release);
        Assert.Equal("1.0", Event(H("gitlab"), "", "{\"object_kind\":\"release\",\"action\":\"create\",\"tag\":\"v1.0\",\"commit\":{\"id\":\"" + Sha + "\"}}").Release!.Version);
    }

    [Fact]
    public void Sources_azure_builds_become_deploys_of_the_listed_services()
    {
        var h = H("azure", "prod") with { Pipelines = new() { ["Deploy API"] = ["api", "worker"] } };
        var build = "{\"eventType\":\"build.complete\",\"resource\":{\"buildNumber\":\"20260102.1\",\"status\":\"completed\",\"result\":\"succeeded\",\"reason\":\"individualCI\",\"definition\":{\"name\":\"deploy api\"},\"sourceBranch\":\"refs/heads/main\",\"sourceVersion\":\"" + Sha + "\",\"startTime\":\"2026-01-02T03:04:05Z\",\"_links\":{\"web\":{\"href\":\"https://dev.azure.com/a/b\"}},\"triggerInfo\":{\"ci.message\":\"Fix cart\\nmore\"}}}";
        var r = Event(h, "", build);
        Assert.Equal(("0123456", Sha, "prod", "Fix cart", new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc)), (r.Release!.Version, r.Release.Commit, r.Release.Env, r.Release.Message, r.Release.Time));
        Assert.Equal(["api", "worker"], r.Services!);
        Assert.Equal(("pipeline not listed", "Tests"), (Event(h, "", build.Replace("deploy api", "Tests")).Note, Event(h, "", build.Replace("deploy api", "Tests")).Pipeline));
        foreach (var bad in new[] { "failed", "partiallySucceeded", "canceled" }) Assert.Null(Event(h, "", build.Replace("succeeded", bad)).Release);
        Assert.Null(Event(h, "", build.Replace("individualCI", "pullRequest")).Release);
        Assert.Null(Event(h with { Branch = "release" }, "", build).Release);
        Assert.NotNull(Event(h with { Branch = "main" }, "", build).Release);
        Assert.Equal("20260102.1", Event(h, "", build.Replace(Sha, "")).Release!.Version);
        // Kaynak sürümü 1.0
        Assert.Equal(Sha, Event(h, "", "{\"eventType\":\"build.complete\",\"resource\":{\"status\":\"succeeded\",\"definition\":{\"name\":\"Deploy API\"},\"sourceGetVersion\":\"LG:refs/heads/main:" + Sha + "\"}}").Release!.Commit);
        foreach (var odd in new[] { "{}", "[]", "1", "{\"eventType\":\"build.complete\"}", "{\"eventType\":\"build.complete\",\"resource\":[1]}" }) Assert.Null(Event(h, "", odd).Release);
    }

    [Fact]
    public void Sources_signatures_are_checked()
    {
        var body = "{}"u8.ToArray();
        var h = new HeaderDictionary { ["X-Hub-Signature-256"] = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData("s3cret"u8, body)), ["X-Gitlab-Token"] = "s3cret" };
        Assert.True(DeployHooks.Signed("github", "s3cret", h, body));
        Assert.False(DeployHooks.Signed("github", "s3cret", h, "{ }"u8));
        Assert.False(DeployHooks.Signed("github", "other", h, body));
        Assert.True(DeployHooks.Signed("gitlab", "s3cret", h, body));
        Assert.False(DeployHooks.Signed("gitlab", "other", h, body));
        Assert.False(DeployHooks.Signed("gitlab", "", new HeaderDictionary(), body));
        Assert.False(DeployHooks.Signed("github", "s3cret", new HeaderDictionary(), body));
        static HeaderDictionary Basic(string s) => new() { ["Authorization"] = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(s)) };
        Assert.True(DeployHooks.Signed("azure", "s3cret", Basic("any:s3cret"), body));
        Assert.True(DeployHooks.Signed("azure", "s3cret", Basic(":s3cret"), body));
        foreach (var bad in new[] { "any:other", "s3cret", "any:s3cret:x", "" }) Assert.False(DeployHooks.Signed("azure", "s3cret", Basic(bad), body));
        Assert.False(DeployHooks.Signed("azure", "s3cret", new HeaderDictionary { ["Authorization"] = "Basic %%%" }, body));
        Assert.False(DeployHooks.Signed("azure", "s3cret", new HeaderDictionary { ["Authorization"] = "Bearer s3cret" }, body));
    }

    [Fact]
    public void Sources_commit_that_changed_the_failing_file_is_first()
    {
        Commit C(string sha, params string[] files) => new(sha, "", "", "", DateTime.UtcNow, files);
        Frame[] stack = [new("", "/app/src/Cart.cs", 4, Own: true), new("", "/app/src/Api.cs", 9, Own: true), new("", "/lib/Http.cs", 1)];
        var r = Commits.Rank([C("docs", "README.md"), C("api", "src/Api.cs"), C("cart", "src/Cart.cs"), C("name", "tests/Cart.cs"), C("lib", "Http.cs")], stack);
        Assert.Equal(["cart", "api", "name"], r.Select(x => x.Sha));
        Assert.Equal(["src/Cart.cs"], r[0].Files);
    }

    [Fact]
    public void Sources_merged_errors_are_one_row()
    {
        static JsonObject P(string id, int count, string first, string env = "prod") => new() { ["project"] = "", ["service"] = "api", ["pattern_id"] = id, ["env"] = env, ["count"] = $"{count}", ["is_new"] = 1, ["first_seen"] = first, ["last_seen"] = first, ["trend"] = new JsonArray(1, count) };
        var groups = new Dictionary<string, string> { ["|api|2"] = "|api|1", ["|api|3"] = "|api|1" };
        var r = IssueLog.Fold([P("2", 5, "2026-01-01"), P("1", 3, "2026-01-02"), P("9", 1, "2026-01-02"), P("2", 7, "2026-01-01", "test")], groups);
        Assert.Equal(3, r.Count);
        Assert.Equal(("1", "8", "2026-01-01", 2), ((string)r[0]["pattern_id"]!, (string)r[0]["count"]!, (string)r[0]["first_seen"]!, (int)r[0]["merged"]!));
        Assert.Equal("[2,8]", r[0]["trend"]!.ToJsonString());
        Assert.False(r[1].ContainsKey("merged"));
        Assert.Equal(["|api|1", "|api|2", "|api|3"], IssueLog.Members(groups, "|api|3"));
        Assert.Equal(["|api|9"], IssueLog.Members(groups, "|api|9"));
    }

    [Fact]
    public void Sources_shared_page_escapes_everything_from_the_log()
    {
        var x = "<script>alert(1)</script>";
        var w = Share.Words.For("de, tr;q=0.5");
        Assert.Equal("tr", w.Code);
        Assert.Equal("en", Share.Words.For("xx").Code);
        var log = JsonSerializer.SerializeToElement(new { log = new { ts = "2026-01-02 03:04:05.000", level = "error", message = x, service = x, attrs = new Dictionary<string, string> { [x] = x } }, stack = x });
        Assert.DoesNotContain("<script", Share.Log(w, log, ""));
        var incident = JsonSerializer.SerializeToElement(new { text = x, from = "2026-01-02 03:04:05.000", to = "2026-01-02 03:04:05.000", patterns = new[] { new { level = x, service = x, template = x, count = x, first = "2026-01-02 03:04:05.000", version = x, file = x, line = x, function = x } } });
        Assert.DoesNotContain("<script", Share.Incident(w, incident, ""));
        Assert.Equal(64, Share.Hash("a").Length);
    }

    /// <summary>Veritabanı yerine geçer: sorguya ve parametrelerine bakıp satırları döndürür.</summary>
    private static async Task<T> With<T>(Func<string, System.Collections.Specialized.NameValueCollection, object[]> answer, Func<ClickHouse, Settings, Task<T>> run)
    {
        var port = 0;
        HttpListener l = new();
        for (var i = 0; i < 20 && !l.IsListening; i++) { port = Random.Shared.Next(20000, 60000); l = new(); l.Prefixes.Add($"http://127.0.0.1:{port}/"); try { l.Start(); } catch (HttpListenerException) { } }
        _ = Task.Run(async () =>
        {
            while (l.IsListening)
            {
                HttpListenerContext c;
                try { c = await l.GetContextAsync(); } catch (Exception e) when (e is HttpListenerException or ObjectDisposedException) { return; }
                using var r = new StreamReader(c.Request.InputStream);
                var rows = answer(await r.ReadToEndAsync(), c.Request.QueryString);
                c.Response.KeepAlive = false;
                await c.Response.OutputStream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(new { data = rows }));
                c.Response.Close();
            }
        });
        var s = new Settings { ClickHouseUrl = $"http://127.0.0.1:{port}" };
        try { return await run(new ClickHouse(s), s); }
        finally { l.Close(); }
    }

    private static string Packed(byte[] map)
    {
        using var m = new MemoryStream();
        using (var z = new BrotliStream(m, CompressionLevel.Fastest, true)) z.Write(map);
        return Convert.ToBase64String(m.ToArray());
    }

    // "web" servisinin yalnızca 1.0 sürümünün haritası var. 2. satırın 80. sütunu, 40. sütundaki işlevi adıyla çağırır
    private static object[] Uploaded(string sql, System.Collections.Specialized.NameValueCollection q)
    {
        var map = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(MapFile()).Replace(Mappings, $";{Vlq(0, 0, 0, 0)},{Vlq(40, 0, 4, 2)},{Vlq(40, 0, 2, -2, 0)}"));
        if (!sql.Contains(".source_maps")) return [];
        if (sql.Contains("GROUP BY version")) return [new { version = "1.0", last = "2026-01-02T03:04:05.000Z" }];
        if (q["param_v"] != "1.0") return [];
        return sql.Contains("GROUP BY file") ? [new { file = "assets/a.js", made = "2026-01-02 03:04:05.000" }] : [new { parts = 1, data = Packed(map) }];
    }

    private static JsonElement Broken(string version) => JsonSerializer.SerializeToElement(new { project = "", service = "web", version, exception = "TypeError: x\n    at t (https://shop.example.com/assets/a.js:2:45)\n    at o (https://shop.example.com/assets/a.js:2:85)" });
    private static Stacks Reader(ClickHouse ch, Settings s) { var m = new MetaStore(ch, s, NullLogger<MetaStore>.Instance); return new(new SourceMaps(ch, m, s, NullLogger<SourceMaps>.Instance), new CodeLinks(m), m, new LogServer.Sentry.Symbols(ch, s, NullLogger<LogServer.Sentry.Symbols>.Instance)); }

    [Fact]
    public async Task Sources_minified_name_comes_from_the_line_that_calls_it()
    {
        var s = await With(Uploaded, (ch, x) => Reader(ch, x).Read(Broken("1.0"), default));
        var hit = s.Frames[s.Hit];
        Assert.Equal((5, 3, "total", true), (hit.Line, hit.Column, hit.Function, hit.Own));
        Assert.EndsWith("src/cart.ts", hit.File);
        // Dıştaki satırı çağıran yok: adı uydurulmaz
        Assert.Equal("o", s.Frames[2].Function);
    }

    [Theory]
    [InlineData("2.0", "1.0", "1.0")]
    [InlineData("1.0", null, "")]
    [InlineData("2.0", null, null)]
    public async Task Sources_packet_reads_the_place_from_a_version_that_has_a_map(string newest, string? older, string? read)
    {
        List<JsonElement> patterns = [JsonSerializer.SerializeToElement(new { service = "web", source_file = "https://shop.example.com/assets/a.js", source_line = 2, source_function = "t" })];
        List<JsonElement>[] samples = [[Broken(newest)]];
        await With(Uploaded, async (ch, x) => { await Reader(ch, x).Improve(patterns, samples, default, true, (_, v) => { Assert.Equal(["1.0"], v); return Task.FromResult<List<JsonElement>>(older is null ? [] : [Broken(older)]); }); return 0; });
        if (read is null) { Assert.Equal("t", LogQueries.Str(patterns[0], "source_function")); return; }
        Assert.EndsWith("src/cart.ts:5 total", IncidentPacketBuilder.Code(patterns[0]));
        Assert.Contains("return items.sum", LogQueries.Str(patterns[0], "code_lines"));
        Assert.Equal(read, LogQueries.Str(patterns[0], "code_version"));
    }

    [Fact]
    public async Task Sources_old_maps_expire_unless_they_are_still_read()
    {
        var gone = new List<string>();
        await With((sql, q) =>
        {
            lock (gone) if (sql.StartsWith("ALTER TABLE", StringComparison.Ordinal)) gone.Add(q["param_v"]!);
            if (sql.Contains("HAVING last <")) return [new { project = "", service = "web", version = "old", last = "2026-01-02T03:04:05.000Z" }, new { project = "", service = "web", version = "used", last = "2026-01-02T03:04:05.000Z" }];
            return sql.Contains(".meta FINAL") && q["param_n"] == "|web|used" ? [new { value = JsonSerializer.Serialize(DateTime.UtcNow) }] : [];
        }, async (ch, s) => { await new SourceMaps(ch, new MetaStore(ch, s, NullLogger<MetaStore>.Instance), s, NullLogger<SourceMaps>.Instance).Expire(default); return 0; });
        Assert.Equal(["old"], gone);
    }

    private sealed class Slow : MemoryStream
    {
        public override bool CanRead => true;
        public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default) { await Task.Delay(Timeout.Infinite, ct); return 0; }
    }

    [Fact]
    public async Task Sources_damaged_and_endless_uploads_are_refused()
    {
        var s = new Settings();
        var ch = new ClickHouse(s);
        var x = new SourceMaps(ch, new MetaStore(ch, s, NullLogger<MetaStore>.Instance), s, NullLogger<SourceMaps>.Instance) { BodyTime = TimeSpan.FromMilliseconds(50) };
        async Task<string> Fail(Stream b) => (await Assert.ThrowsAsync<ArgumentException>(() => x.Add("", "web", "1", "a.js", b, default))).Message;
        Assert.Equal("sourcemap_invalid", await Fail(new BrotliStream(new MemoryStream([.. Enumerable.Repeat((byte)0xFF, 500)]), CompressionMode.Decompress)));
        Assert.Equal("sourcemap_invalid", await Fail(new GZipStream(new MemoryStream([.. Enumerable.Repeat((byte)0xFF, 500)]), CompressionMode.Decompress)));
        Assert.Equal("sourcemap_busy", await Fail(new Slow()));
    }

    [Fact]
    public void Sources_map_of_millions_of_values_is_refused() =>
        Assert.Equal("sourcemap_large", SourceMap.Check(Encoding.UTF8.GetBytes("{\"version\":3,\"sources\":[],\"mappings\":\"\",\"x\":[" + string.Concat(Enumerable.Repeat("0,", 5_000_001)) + "0]}")));

    [Fact]
    public void Sources_line_zero_does_not_hide_the_first_line()
    {
        var r = SourceMap.Find(Encoding.UTF8.GetBytes("{\"version\":3,\"sources\":[\"a.ts\"],\"names\":[],\"mappings\":\"" + Vlq(0, 0, 0, 0) + "\"}"), [(0, 5), (1, 5)]);
        Assert.Null(r[0]);
        Assert.Equal(1, r[1]!.Line);
    }

    [Fact]
    public void Sources_digits_of_other_alphabets_do_not_throw()
    {
        const string n = "\u0661\u0662";
        foreach (var line in new[] { $"    at t (a.js:{n}:{n})", $"    at a.js:{n}:{n}", $"t@a.js:{n}:{n}", $"   at A.B() in /a.cs:line {n}", $"\tat com.a.B.c(B.java:{n})", $"  File \"a.py\", line {n}, in x", $"#0 a.php({n}): x", $"a.go:{n}" })
            Assert.Equal(0, Assert.Single(Stacks.Parse(line)).Line);
    }

    [Theory]
    [InlineData("/app", "services/x/", "/app/a.cs", "services/x/a.cs")]
    [InlineData("/app/", "src", "/app/a.cs", "src/a.cs")]
    [InlineData("/app", "", "/app/a.cs", "a.cs")]
    [InlineData("/app", "src", "/application/a.cs", null)]
    [InlineData("C:\\build", "src", "C:\\build\\a.cs", "src/a.cs")]
    public void Sources_path_rule_ends_at_a_folder(string from, string to, string file, string? path) => Assert.Equal(path, CodeLinks.InRepo(R("github", paths: new PathRule(from, to)), file));

    [Fact]
    public void Sources_gitlab_time_and_repeated_pushes()
    {
        var r = Event(H("gitlab"), "", "{\"object_kind\":\"release\",\"action\":\"create\",\"tag\":\"v1.0\",\"released_at\":\"2026-01-02 03:04:05 UTC\"}").Release!;
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), r.Time);
        Commit C(string sha) => new(sha, "", "", "", DateTime.UtcNow, []);
        Assert.Equal(["b", "c"], Commits.Unknown([C("a"), C("b"), C("b"), C("c")], ["a"]).Select(x => x.Sha));
    }

    [Fact]
    public void Sources_shared_packet_has_no_address_and_stays_in_the_shared_service()
    {
        var d = new Deploy("api", "", "1.1", "", "1.0", "", DateTime.UtcNow, "github", "https://github.com/a/shop/actions/1", "", []);
        Assert.Equal("", IncidentPacketBuilder.Address(d, false));
        Assert.Contains("actions/1", IncidentPacketBuilder.Address(d, true));

        Scope all = Scope.All, api = new([new("", ["api"])]), web = new([new("", ["web"])]);
        Assert.Same(all, Share.Narrow(all, all, "*", ""));
        var one = Share.Narrow(api, all, "", "api")!;
        Assert.True(one.Allows("", "api"));
        Assert.False(one.Allows("", "web"));
        Assert.Null(Share.Narrow(api, all, "", "web"));
        Assert.Null(Share.Narrow(api, all, "*", "api"));
        Assert.Null(Share.Narrow(api, web, "", "api"));
    }

    [Fact]
    public void Sources_merged_errors_are_not_cut_by_the_limit_and_move_together()
    {
        static JsonElement P(string id, string env = "") => JsonSerializer.SerializeToElement(new { project = "", service = "api", pattern_id = id, env });
        var groups = new Dictionary<string, string> { ["|api|2"] = "|api|1", ["|api|5"] = "|api|4" };
        Assert.Equal(["1", "3", "2"], IssueLog.Page([P("1"), P("3"), P("2"), P("9")], groups, 2).Select(p => LogQueries.Str(p, "pattern_id")));
        Assert.Equal(["1", "3"], IssueLog.Page([P("1"), P("3"), P("2")], [], 2).Select(p => LogQueries.Str(p, "pattern_id")));
        // 5 seçildi: grubunun anası 4 de gelir; zaten içeride olan 2 yer değiştirmez
        Assert.Equal(["|api|4", "|api|5"], IssueLog.Moved(groups, "|api|1", ["|api|5", "|api|2"]));

        JsonObject Row(string id, string first, string version) => new() { ["project"] = "", ["service"] = "api", ["pattern_id"] = id, ["env"] = "", ["count"] = "1", ["first_seen"] = first, ["first_version"] = version };
        Assert.Equal("1.0", (string)Assert.Single(IssueLog.Fold([Row("1", "2026-01-02", "2.0"), Row("2", "2026-01-01", "1.0")], groups))["first_version"]!);
    }

    [Fact]
    public void Sources_hostile_stack_is_read_quickly()
    {
        static string Fill(string head, string part, string tail) => head + string.Concat(Enumerable.Repeat(part, (790 - head.Length - tail.Length) / part.Length)) + tail;
        string[] lines = [Fill("    at a", " (", "x"), Fill("    at a", " (:1:1", "x"), Fill("    at a (", ":1", "x"), Fill("   at a", " in b:line 1", "x"), Fill("   at a in b:line 1", " ", "x"), Fill("  File \"a\", line 1, in x", " ", "y"), Fill("  File \"a\", line 1, in x", " y", " \u0001y"), Fill("", " ", "x"), Fill("a@", ":1", "x"), Fill("a.go", ".go", "x"), Fill("#0 a", ".php", "("), Fill("    at a.b", ".java", "(")];
        var slow = new List<string>();
        foreach (var l in lines)
        {
            var w = System.Diagnostics.Stopwatch.StartNew();
            Stacks.Parse(string.Join('\n', Enumerable.Repeat(l, 1000)));
            if (w.ElapsedMilliseconds > 3000) slow.Add($"{w.ElapsedMilliseconds} ms: {l[..30]}");
        }

        Assert.Empty(slow);
    }
}
