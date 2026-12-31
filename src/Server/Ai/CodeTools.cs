using System.ComponentModel;
using System.Text;
using LogServer.Access;
using LogServer.Query;
using LogServer.Sources;
using ModelContextProtocol.Server;
using static LogServer.Ai.IncidentPacketBuilder;

namespace LogServer.Ai;

/// <summary>Bütün verileri birleştiren kanıt ve depodan kod okuyan araçlar. Hepsi yalnızca okur.</summary>
public sealed partial class McpTools
{
    /// <summary>Kod okuyanlar: AI yetkisi olmayan anahtara ve kodu açık deposu olmayan sunucuda sohbete hiç gösterilmez.</summary>
    public static readonly HashSet<string> Coding = ["find_code_files", "read_code", "read_commit", "code_history"];
    private const string OfService = "Service whose linked repository is read";
    private Evidence Evidence => _http.RequestServices.GetRequiredService<Evidence>();
    private CodeReader Reader => _http.RequestServices.GetRequiredService<CodeReader>();

    [McpServerTool(Name = "get_full_evidence", ReadOnly = true), Description("Everything known about one problem in one text: logs, the failing request, calls between services, CPU/memory/disk and wrong clocks of the servers and containers, uptime checks, alerts, deploys and commits, changed metrics and the source code at the failing line. Give one of pattern_id, trace_id, log_id, or a time window. Larger than get_incident_packet; use it to find a root cause.")]
    public Task<string> FullEvidence(string? pattern_id = null, string? trace_id = null, string? log_id = null, [Description("e.g. 2h, 1d or ISO UTC; only without an id")] string? from = null, string? to = null, string? service = null, string? env = null, int max_tokens = 10_000, [Description(InProject)] string? project = null, CancellationToken ct = default) =>
        Run(async () =>
        {
            var now = DateTime.UtcNow;
            try { return Untrusted + "\n" + await Evidence.Collect(new(TimeArg.Parse(from, now), TimeArg.Parse(to, now), service, env, project, pattern_id, trace_id, log_id), ct, Math.Clamp(max_tokens, 3000, 20_000)); }
            catch (KeyNotFoundException) { throw new ArgumentException("nothing was found with this id"); }
        });

    [McpServerTool(Name = "find_code_files", ReadOnly = true), Description("Paths of files in the repository of a service that contain the given text. Use it to find the file of a class before read_code.")]
    public Task<string> CodeFiles([Description(OfService)] string service, [Description("Part of a path or file name")] string name, int limit = 40, [Description(InProject)] string? project = null, CancellationToken ct = default) =>
        Run(async () =>
        {
            var r = await Repository(project, service, ct);
            var (_, branch) = await Reader.About(r, ct);
            var (paths, cut) = await Reader.Tree(r, branch, ct);
            limit = Math.Clamp(limit, 1, 200);
            var found = paths.Where(p => p.Contains(name.Trim(), StringComparison.OrdinalIgnoreCase)).OrderBy(p => p.Length).ToList();
            return found.Count == 0 ? "No file has this in its path." + (cut ? " The repository is very large and only a part of it was listed." : "") : string.Join('\n', found.Take(limit)) + (found.Count > limit ? $"\n({found.Count - limit} more)" : "");
        });

    [McpServerTool(Name = "read_code", ReadOnly = true), Description("Lines of a source file from the repository of a service, with line numbers. Accepts a path of the repository or a path from a stack trace. Without commit the branch is read; give the running commit for line numbers that match the stack.")]
    public Task<string> ReadCode([Description(OfService)] string service, string path, int from_line = 1, int to_line = 200, [Description("Commit id, optional")] string? commit = null, [Description(InProject)] string? project = null, CancellationToken ct = default) =>
        Run(async () =>
        {
            var r = await Repository(project, service, ct);
            var (f, near) = await Reader.Find(r, path, commit ?? "", ct);
            if (f is null) return near.Count > 0 ? "Several files match, give the full path:\n" + string.Join('\n', near) : "No such file. Use find_code_files.";
            var all = f.Text.Split('\n');
            from_line = Math.Clamp(from_line, 1, Math.Max(1, all.Length));
            to_line = Math.Min(all.Length, Math.Clamp(to_line, from_line, from_line + 399));
            var sb = new StringBuilder($"{f.Path} at {f.At}, lines {from_line}-{to_line} of {all.Length}\n");
            for (var i = from_line; i <= to_line; i++) sb.Append(Ai.Evidence.Row(i, all[i - 1]));
            return sb.ToString();
        });

    [McpServerTool(Name = "read_commit", ReadOnly = true), Description("Author, message and diff of one commit in the repository of a service; optionally only files whose path contains the given text.")]
    public Task<string> ReadCommit([Description(OfService)] string service, string commit, string? path = null, [Description(InProject)] string? project = null, CancellationToken ct = default) =>
        Run(async () =>
        {
            var c = await Reader.Commit(await Repository(project, service, ct), commit, ct);
            var files = c.Files.Where(x => string.IsNullOrEmpty(path) || x.Path.Contains(path, StringComparison.OrdinalIgnoreCase)).ToList();
            var w = new PacketWriter(6000);
            w.Line($"commit {c.Sha}, {c.Author}, {T(c.At)} UTC\n{Limit(c.Message, 1000)}\n{c.Files.Count + c.More} files changed");
            var n = files.TakeWhile(x => w.Try($"--- {x.Path}\n{Ai.Evidence.First(x.Diff, 200)}")).Count();
            if (n < files.Count) w.Force($"(not shown: {string.Join(", ", files.Skip(n).Take(30).Select(x => x.Path))}; name one with path)");
            return w.ToString();
        });

    [McpServerTool(Name = "code_history", ReadOnly = true), Description("The last commits that changed a file in the repository of a service, newest first.")]
    public Task<string> CodeHistory([Description(OfService)] string service, string path, int limit = 10, [Description(InProject)] string? project = null, CancellationToken ct = default) =>
        Run(async () =>
        {
            var r = await Repository(project, service, ct);
            var (f, near) = await Reader.Find(r, path, "", ct);
            if (f is null) return near.Count > 0 ? "Several files match, give the full path:\n" + string.Join('\n', near) : "No such file. Use find_code_files.";
            return f.Path + "\n" + string.Join('\n', (await Reader.History(r, f.Path, f.At, Math.Clamp(limit, 1, 50), ct)).Select(c => $"{c.Sha[..Math.Min(12, c.Sha.Length)]} {T(c.At)} {c.Author}: {One(c.Message, 160)}"));
        });

    private async Task<Repo> Repository(string? project, string service, CancellationToken ct)
    {
        // Proje yazılmadıysa servis hangi projedeyse o; aynı ad iki projede varsa yazılması istenir
        if (service.Split('/') is [{ Length: > 0 } p, { Length: > 0 } s] && string.IsNullOrEmpty(project) && _meta.Projects.Any(x => x.Id == p)) (project, service) = (p, s);
        if (string.IsNullOrEmpty(project))
        {
            var now = DateTime.UtcNow;
            var where = (await _logs.Services(now.AddDays(-14), now, ct)).Where(x => LogQueries.Str(x, "service") == service).Select(x => LogQueries.Str(x, "project")).Distinct().ToList();
            if (where.Count > 1) throw new ArgumentException("this service is in several projects; give project");
            project = where.Count == 1 ? where[0] : "";
        }

        var (repo, why) = await Evidence.CodeOf(Access.Project.Stored(project), service, ct);
        return repo ?? throw new ArgumentException(why switch { "code_no_repo" => "no repository is linked to this service", "code_off" => "reading the code of this service with AI is switched off", _ => "this key may not read the code of this service" });
    }
}
