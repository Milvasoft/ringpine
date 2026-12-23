using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using LogServer.Access;
using static LogServer.Query.LogQueries;

namespace LogServer.Trackers;

/// <summary>Hataların kayda dönüştüğü iş takip aracı.</summary>
/// <param name="Kind">github, gitlab, jira ya da azure</param>
/// <param name="Url">Kendi sunucusunun adresi; github ve gitlab'da boşsa ortak hizmet. Azure DevOps'ta kuruluşu da içerir.</param>
/// <param name="Project">github/gitlab: sahip/depo. jira: proje kısaltması. azure: proje adı.</param>
/// <param name="UserName">Jira Cloud'da e-posta; boşsa anahtar "Bearer" olarak gönderilir.</param>
/// <param name="Type">Jira ve Azure DevOps'ta kayıt türü.</param>
/// <param name="Sync">Oradaki kayıt kapanınca buradaki hata da çözüldü sayılır.</param>
/// <param name="For">Yalnızca bu projenin hataları için; null: hepsi.</param>
public sealed record Tracker(string Id, string Kind, string Name, bool Enabled, string Url, string Project, string Secret, string UserName, string Type, string[] Labels, bool Sync, string? For = null);

/// <param name="State">open, closed ya da gone (oradaki kayıt silinmiş)</param>
public sealed record IssueLink(string Tracker, string Kind, string Name, string Ref, string Url, string Title, string Project, string Service, string Pattern, string By, DateTime Created, string State = "open")
{
    public string Key => $"{Project}|{Service}|{Pattern}|{Tracker}";
    public string Label => Kind == "jira" ? Ref : "#" + Ref;
}

/// <param name="status">0: yanıt alınamadı.</param>
public sealed class TrackerException(int status, string message) : ArgumentException(message) { public int Status { get; } = status; }

/// <summary>Dört aracın ortak işlemleri: bağlantıyı dene, kayıt aç, kaydın kapanıp kapanmadığına bak.</summary>
public static partial class TrackerClient
{
    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")] private static partial Regex GitHubRepo();
    [GeneratedRegex(@"^([0-9]+|[A-Za-z0-9_.-]+(/[A-Za-z0-9_.-]+)+)$")] private static partial Regex GitLabProject();
    [GeneratedRegex("^[A-Z][A-Z0-9_]{1,49}$")] private static partial Regex JiraKey();
    [GeneratedRegex(@"\*\*(.+?)\*\*")] private static partial Regex Bold();
    [GeneratedRegex(@"https?://[^\s<>""']+")] private static partial Regex Address();
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string CheckedProject(string kind, string v)
    {
        v = v.Trim('/');
        if (kind == "jira") v = v.ToUpperInvariant();
        var ok = kind switch { "github" => GitHubRepo().IsMatch(v), "gitlab" => GitLabProject().IsMatch(v), "jira" => JiraKey().IsMatch(v), _ => v.Length is > 0 and <= 64 && v.IndexOfAny(['/', '\\', '?', '#', '%']) < 0 };
        return ok ? v : throw new ArgumentException("notify_repo_" + kind);
    }

    internal static string Api(Tracker t) => t.Kind switch
    {
        "github" => t.Url.Length == 0 || t.Url is "https://github.com" or "https://api.github.com" ? "https://api.github.com" : t.Url + "/api/v3",
        "gitlab" => (t.Url.Length == 0 ? "https://gitlab.com" : t.Url) + "/api/v4/projects/" + Uri.EscapeDataString(t.Project),
        "jira" => t.Url + "/rest/api/2",
        _ => t.Url + "/" + Uri.EscapeDataString(t.Project) + "/_apis",
    };

    internal static HttpRequestMessage Request(Tracker t, string secret, HttpMethod method, string path, object? body = null)
    {
        var q = new HttpRequestMessage(method, path.StartsWith("http", StringComparison.Ordinal) ? path : Api(t) + path);
        q.Headers.UserAgent.ParseAdd(Settings.Brand);
        q.Headers.Accept.ParseAdd(t.Kind == "github" ? "application/vnd.github+json" : "application/json");
        if (t.Kind == "gitlab") q.Headers.Add("PRIVATE-TOKEN", secret);
        else if (t.Kind == "azure" || t.UserName.Length > 0) q.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{(t.Kind == "azure" ? "" : t.UserName)}:{secret}")));
        else q.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        if (body is not null) q.Content = new StringContent(JsonSerializer.Serialize(body, Web), Encoding.UTF8, t.Kind == "azure" ? "application/json-patch+json" : "application/json");
        return q;
    }

    private static async Task<JsonElement> Send(HttpRequestMessage q, CancellationToken ct)
    {
        using (q)
        {
            HttpStatusCode code;
            string text;
            try
            {
                using var r = await Outbound.Http.SendAsync(q, ct);
                (code, text) = (r.StatusCode, await r.Content.ReadAsStringAsync(ct));
            }
            catch (Exception e) when (e is HttpRequestException or IOException || e is TaskCanceledException && !ct.IsCancellationRequested) { throw new TrackerException(0, e is TaskCanceledException ? "timeout" : e.Message.Contains("address_not_allowed") ? "address_not_allowed" : "notify_tracker_down"); }
            catch (InvalidOperationException) { throw new TrackerException(200, "notify_tracker_answer"); } // bilinmeyen karakter kümesi
            JsonElement d = default;
            try { d = JsonSerializer.Deserialize<JsonElement>(text); } catch (JsonException) { /* aşağıda ele alınır */ }
            var n = (int)code;
            // Azure DevOps geçersiz anahtarda hata yerine giriş sayfasını gönderir
            if (n is 401 or 403 or 302 or 203) throw new TrackerException(n == 403 && Reason(d).Contains("rate limit", StringComparison.OrdinalIgnoreCase) ? 429 : 401, n == 403 && Reason(d) is { Length: > 0 } why ? $"HTTP 403 {why}" : "notify_tracker_auth");
            if (n is 404 or 410) throw new TrackerException(n, "notify_tracker_missing");
            if (n is < 200 or > 299) throw new TrackerException(n, $"HTTP {n} {Reason(d)}".Trim());
            return d.ValueKind == JsonValueKind.Object ? d : throw new TrackerException(n, "notify_tracker_answer");
        }
    }

    /// <summary>Hata cevabının okunur kısmı: dört aracın alan adları farklıdır.</summary>
    internal static string Reason(JsonElement d)
    {
        if (d.ValueKind != JsonValueKind.Object) return "";
        var parts = new List<string>();
        void Add(JsonElement v, string name = "")
        {
            if (parts.Count >= 5) return;
            if (v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s) parts.Add(name.Length > 0 ? $"{name}: {s}" : s);
            else if (v.ValueKind == JsonValueKind.Array) foreach (var x in v.EnumerateArray()) Add(x, name);
            else if (v.ValueKind == JsonValueKind.Object && v.TryGetProperty("field", out var f)) Add(v.TryGetProperty("message", out var m) ? m : v.TryGetProperty("code", out var c) ? c : f, f.ToString());
            else if (v.ValueKind == JsonValueKind.Object) foreach (var p in v.EnumerateObject()) Add(p.Value, p.Name);
        }

        foreach (var k in (string[])["message", "error", "errorMessages", "errors"]) if (d.TryGetProperty(k, out var v)) Add(v);
        var all = string.Join("; ", parts).ReplaceLineEndings(" ");
        return all.Length > 200 ? all[..200] + "…" : all;
    }

    /// <summary>Bağlantı doğruysa projenin adı döner.</summary>
    public static async Task<string> Test(Tracker t, string secret, CancellationToken ct)
    {
        var d = await Send(Request(t, secret, HttpMethod.Get, t.Kind switch { "github" => "/repos/" + t.Project, "gitlab" => "", "jira" => "/project/" + t.Project, _ => $"{t.Url}/_apis/projects/{Uri.EscapeDataString(t.Project)}?api-version=6.0" }), ct);
        if (t.Kind == "github" && d.TryGetProperty("has_issues", out var h) && h.ValueKind == JsonValueKind.False) throw new TrackerException(400, "notify_tracker_no_issues");
        return Str(d, t.Kind switch { "github" => "full_name", "gitlab" => "name_with_namespace", _ => "name" });
    }

    internal static HttpRequestMessage NewIssue(Tracker t, string secret, string title, string body)
    {
        var text = Format(body, t.Kind);
        switch (t.Kind)
        {
            case "github": return Request(t, secret, HttpMethod.Post, $"/repos/{t.Project}/issues", new { title, body = text, labels = t.Labels });
            case "gitlab": return Request(t, secret, HttpMethod.Post, "/issues", new { title, description = text, labels = string.Join(',', t.Labels) });
            case "jira": return Request(t, secret, HttpMethod.Post, "/issue", new { fields = new { project = new { key = t.Project }, summary = title, description = text, issuetype = new { name = t.Type }, labels = t.Labels.Select(l => l.Replace(' ', '-')) } });
            default:
                // "Bug" türünde açıklama alanı gösterilmez, yerinde "Repro Steps" vardır
                var ops = new List<object> { Field("System.Title", title), Field(t.Type.Equals("Bug", StringComparison.OrdinalIgnoreCase) ? "Microsoft.VSTS.TCM.ReproSteps" : "System.Description", text) };
                if (t.Labels.Length > 0) ops.Add(Field("System.Tags", string.Join("; ", t.Labels)));
                return Request(t, secret, HttpMethod.Post, $"/wit/workitems/${Uri.EscapeDataString(t.Type)}?api-version=6.0", ops);
        }

        static object Field(string name, string value) => new { op = "add", path = "/fields/" + name, value };
    }

    public static async Task<(string Ref, string Url)> Create(Tracker t, string secret, string title, string body, CancellationToken ct)
    {
        var d = await Send(NewIssue(t, secret, title, body), ct);
        var (id, url) = t.Kind switch
        {
            "github" => (Str(d, "number"), Str(d, "html_url")),
            "gitlab" => (Str(d, "iid"), Str(d, "web_url")),
            "jira" => (Str(d, "key"), $"{t.Url}/browse/{Str(d, "key")}"),
            _ => (Str(d, "id"), d.TryGetProperty("_links", out var l) && l.TryGetProperty("html", out var h) ? Str(h, "href") : $"{t.Url}/{Uri.EscapeDataString(t.Project)}/_workitems/edit/{Str(d, "id")}"),
        };
        // Bağlantı arayüzde tıklanır: yalnızca web adresi kabul edilir
        if (id.Length is 0 or > 100 || url.Length > 1000 || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) throw new TrackerException(200, "notify_tracker_answer");
        return (id, url);
    }

    public static async Task<bool> Closed(Tracker t, string secret, string id, CancellationToken ct)
    {
        id = Uri.EscapeDataString(id);
        var d = await Send(Request(t, secret, HttpMethod.Get, t.Kind switch { "github" => $"/repos/{t.Project}/issues/{id}", "gitlab" => $"/issues/{id}", "jira" => $"/issue/{id}?fields=status", _ => $"/wit/workitems/{id}?api-version=6.0" }), ct);
        return IsClosed(t.Kind, d);
    }

    internal static bool IsClosed(string kind, JsonElement d)
    {
        static JsonElement At(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;
        if (kind is "github" or "gitlab") return Str(d, "state") == "closed";
        var f = At(d, "fields");
        if (kind == "jira") return At(At(At(f, "status"), "statusCategory"), "key") is { ValueKind: JsonValueKind.String } k && k.GetString() == "done";
        return f.ValueKind == JsonValueKind.Object && (Str(f, "System.State") is "Closed" or "Done" or "Completed" or "Removed" || Str(f, "Microsoft.VSTS.Common.ClosedDate").Length > 0);
    }

    /// <summary>Kullanıcının gördüğü metin Markdown'dır (kalın yazı ve kod bloğu); Jira kendi işaretlerini, Azure DevOps HTML ister.</summary>
    internal static string Format(string body, string kind)
    {
        body = body.ReplaceLineEndings("\n");
        if (kind is "github" or "gitlab") return body;
        var html = kind == "azure";
        static string H(string v) => WebUtility.HtmlEncode(v);
        var b = new StringBuilder();
        var code = false;
        foreach (var line in body.Split('\n'))
        {
            if (line.StartsWith("```", StringComparison.Ordinal)) { b.Append(html ? code ? "</pre>" : "<pre>" : "{noformat}\n"); code = !code; continue; }
            if (html) b.Append(code ? H(line) + "\n" : Address().Replace(Bold().Replace(H(line), "<b>$1</b>"), m => $"<a href=\"{m.Value}\">{m.Value}</a>") + "<br>");
            // Logdaki süslü ayraç bloğu erken kapatamasın; "[~kişi]" ve "!resim!" de işaret sayılmasın
            else b.Append(code ? line.Replace("{noformat}", "{ noformat }") : Bold().Replace(line.Replace("{", "\\{").Replace("[", "\\[").Replace("!", "\\!"), "*$1*")).Append('\n');
        }

        if (code) b.Append(html ? "</pre>" : "{noformat}");
        return b.ToString().TrimEnd('\n');
    }
}
