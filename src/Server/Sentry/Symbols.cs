using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LogServer.Access;
using LogServer.Ingest;
using LogServer.Query;
using LogServer.Sources;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Sentry;

/// <summary>
/// iOS ve Android derlemelerinin sembolleri. Yüklenen dosya bir kez çözülür ve küçük bloklar halinde saklanır; bir çökmeyi okumak
/// için yalnızca geçtiği bloklar gelir. Dosyanın kendisi tutulmaz.
/// </summary>
public sealed partial class Symbols(ClickHouse ch, Settings settings, ILogger<Symbols> log)
{
    private const int BlockRows = 1500, BatchBytes = 4 << 20;
    /// <summary>Bilgi satırı: hepsi yazıldıktan sonra eklenir, listede yalnız bunlar görünür.</summary>
    private const string About = "#";
    private readonly ClickHouse _ch = ch;
    private readonly Settings _s = settings;
    private readonly ILogger<Symbols> _log = log;

    public sealed record File(string Id, string Name, string Kind, string Arch, long Size, long Places, string Sha);

    public async Task<bool> Has(string project, string sha, CancellationToken ct) =>
        (await _ch.Query($"SELECT 1 AS x FROM {_ch.Db}.symbols WHERE project = {{p:String}} AND block = '#' AND position(data, {{sha:String}}) > 0 LIMIT 1", new Dictionary<string, object> { ["p"] = project, ["sha"] = sha }, ct)).Count > 0;

    /// <summary>Dosyayı çözer ve yazar. Tanınmayan dosya için hata verir.</summary>
    public async Task<List<File>> Add(string project, string name, string sha, string path, CancellationToken ct)
    {
        var size = new FileInfo(path).Length;
        var short_ = name[(name.Replace('\\', '/').LastIndexOf('/') + 1)..];
        if (ProguardId().Match(name) is { Success: true } g)
        {
            var f = new File(Events.DebugId(g.Groups[1].Value), "mapping.txt", "proguard", "", size, 0, sha);
            using var text = new StreamReader(path);
            var n = await Write(project, f, Proguard.Classes(text).Select(c => (c.Name, 0UL, c.Data)), ct);
            if (n == 0) throw new InvalidDataException("the mapping file has no classes");
            return [await Done(project, f with { Places = n }, ct)];
        }

        using var file = new Mapped(path);
        var all = new List<File>();
        foreach (var o in ObjectFile.Read(file.Memory))
        {
            if (o.Id.Length == 0) throw new InvalidDataException("the file has no build id");
            var (blocks, places) = Blocks(o, ct);
            if (places == 0) continue;
            var f = new File(o.Id, short_, o.Kind, o.Arch, size, places, sha);
            await Write(project, f, blocks, ct);
            all.Add(await Done(project, f, ct));
        }

        return all.Count > 0 ? all : throw new InvalidDataException("no debug information in the file");
    }

    [GeneratedRegex(@"proguard/([0-9a-fA-F-]{32,36})\.txt$")] private static partial Regex ProguardId();

    private async Task<File> Done(string project, File f, CancellationToken ct)
    {
        await Write(project, f, [(About, 0UL, JsonSerializer.Serialize(f, Json.Relaxed))], ct);
        _log.LogInformation("Stored the symbols of {Name} {Arch}: {Places} places", f.Name, f.Arch, f.Places);
        return f;
    }

    private async Task<long> Write(string project, File f, IEnumerable<(string Block, ulong Start, string Data)> blocks, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var created = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);
        long n = 0;
        async Task Send()
        {
            if (sb.Length == 0) return;
            await _ch.Execute($"INSERT INTO {_ch.Db}.symbols (project, id, block, start, data, created) FORMAT JSONEachRow\n{sb}", ct);
            sb.Clear();
        }

        foreach (var (block, start, data) in blocks)
        {
            sb.Append(JsonSerializer.Serialize(new { project, id = f.Id, block, start, data, created }, Json.Relaxed)).Append('\n');
            n++;
            if (sb.Length > BatchBytes) await Send();
        }

        await Send();
        return n;
    }

    /// <summary>Adrese göre sıralı bloklar: {"s": metinler, "r": [[uzaklık, işlev, dosya, satır, (çağıran) işlev, dosya, satır…]…]}. Yalnız uzaklık yazılı satır, kodu olmayan aradır.</summary>
    internal static (IEnumerable<(string, ulong, string)> Blocks, int Places) Blocks(ObjectFile o, CancellationToken ct)
    {
        var d = Dwarf.Read(o, ct);
        var places = d.Places;
        places.Sort((a, b) => a.At != b.At ? a.At.CompareTo(b.At) : a.Node.CompareTo(b.Node));
        // Kaydı olmayan kod için (sistem kütüphanesinden gömülenler, C dosyaları) en azından işlev adı
        var names = new List<string>();
        var extra = new List<(ulong At, int Node)>();
        int Under(ulong at) { int lo = 0, hi = places.Count; while (lo < hi) { var mid = (lo + hi) / 2; if (places[mid].At <= at) lo = mid + 1; else hi = mid; } return lo - 1; }
        o.Symbols.Sort((a, b) => a.At.CompareTo(b.At));
        for (var i = 0; i < o.Symbols.Count; i++)
        {
            var (at, size, name) = o.Symbols[i];
            if (at < o.Base || i > 0 && o.Symbols[i - 1].At == at || Under(at) is >= 0 and var u && places[u].Node >= 0) continue;
            extra.Add((at, -2 - names.Count));
            names.Add(name);
            if (size > 0 && (i + 1 == o.Symbols.Count || o.Symbols[i + 1].At > at + size) && Under(at + size) == Under(at)) extra.Add((at + size, -1));
        }

        if (extra.Count > 0) { places.AddRange(extra); places.Sort((a, b) => a.At != b.At ? a.At.CompareTo(b.At) : (a.Node == -1 ? 0 : a.Node < 0 ? 1 : 2).CompareTo(b.Node == -1 ? 0 : b.Node < 0 ? 1 : 2)); }
        var from = places.FindIndex(p => p.At >= o.Base);
        return (Pack(), from < 0 ? 0 : places.Count - from);

        IEnumerable<(string, ulong, string)> Pack()
        {
            if (from < 0) yield break;
            var known = new Dictionary<uint, string>();
            for (var i = from; i < places.Count; i += BlockRows)
            {
                ct.ThrowIfCancellationRequested();
                var strings = new Dictionary<string, int>();
                int Id(string s) { if (!strings.TryGetValue(s, out var n)) strings[s] = n = strings.Count; return n; }
                var start = places[i].At - o.Base;
                var sb = new StringBuilder("\"r\":[");
                for (var k = i; k < Math.Min(i + BlockRows, places.Count); k++)
                {
                    sb.Append(k > i ? ",[" : "[").Append(places[k].At - o.Base - start);
                    var node = places[k].Node;
                    if (node <= -2) sb.Append(',').Append(Id(names[-2 - node])).Append(',').Append(Id("")).Append(",0");
                    for (var n = node; n >= 0; n = d.Nodes[n].Parent)
                    {
                        var x = d.Nodes[n];
                        if (!known.TryGetValue(x.Function, out var fn)) known[x.Function] = fn = d.NameOf(x.Function);
                        sb.Append(',').Append(Id(fn)).Append(',').Append(Id(x.File >= 0 ? d.Files[x.File] : "")).Append(',').Append(x.Line);
                    }

                    sb.Append(']');
                }

                yield return ("", start, $"{{\"s\":{JsonSerializer.Serialize(strings.Keys, Json.Relaxed)},{sb}]}}");
            }
        }
    }

    internal static List<(string Function, string File, int Line)> Look(string data, ulong offset)
    {
        using var d = JsonDocument.Parse(data);
        JsonElement hit = default;
        foreach (var r in d.RootElement.GetProperty("r").EnumerateArray()) { if (r[0].GetUInt64() > offset) break; hit = r; }
        var list = new List<(string, string, int)>();
        if (hit.ValueKind != JsonValueKind.Array) return list;
        var s = d.RootElement.GetProperty("s");
        for (var i = 1; i + 2 < hit.GetArrayLength(); i += 3) list.Add((s[hit[i].GetInt32()].GetString()!, s[hit[i + 1].GetInt32()].GetString()!, hit[i + 2].GetInt32()));
        return list;
    }

    // ---- Çökmeyi okuma

    [GeneratedRegex(@"^\s*at (?<fn>.+) \((?<image>[^()\[\]]*) \[(?<id>[0-9a-f]{32,40})\]\+0x(?<at>[0-9a-f]{1,16})\)(?: in .*)?$")] private static partial Regex Native();
    [GeneratedRegex(@"^\s*at (?<class>[\w.$-]+)\.(?<fn>[\w$<>-]+)\((?<file>[^():]*)(?::(?<line>[0-9]{1,9}))?\)\s*$")] private static partial Regex Java();
    [GeneratedRegex(@"^(?<head>(?:Caused by: )?)(?<class>[\w$]+(?:\.[\w$]+)*)(?<rest>:.*|)$")] private static partial Regex Title();

    /// <summary>Bilinen satırları gerçek adlarıyla değiştirir. İkinci değer: okunamayan ve sembolü yüklenmemiş satır var mı.</summary>
    public async Task<(List<Frame> Frames, bool Missing)> Resolve(string project, string proguard, List<Frame> frames, CancellationToken ct)
    {
        var native = frames.Select((f, i) => (M: f.Text.Length < 800 && f.Text.Contains("]+0x", StringComparison.Ordinal) ? Native().Match(f.Text) : Match.Empty, i)).Where(x => x.M.Success).Take(120).ToDictionary(x => x.i, x => (Id: x.M.Groups["id"].Value, At: ulong.Parse(x.M.Groups["at"].Value, NumberStyles.HexNumber), Bare: x.M.Groups["fn"].Value.Contains("+0x", StringComparison.Ordinal), Image: x.M.Groups["image"].Value));
        var java = proguard.Length == 0 ? [] : frames.Select((f, i) => (M: f.Text.Length < 800 ? Java().Match(f.Text) is { Success: true } j ? j : Title().Match(f.Text) : Match.Empty, i)).Where(x => x.M.Success).Take(250).ToDictionary(x => x.i, x => x.M);
        if (native.Count == 0 && java.Count == 0) return (frames, false);

        var data = new Dictionary<int, List<(string Function, string File, int Line)>>();
        await Task.WhenAll(native.Values.GroupBy(x => x.Id).Take(30).Select(async g =>
        {
            var at = g.Select(x => x.At).Distinct().ToArray();
            var a = new Dictionary<string, object> { ["p"] = project, ["id"] = g.Key };
            var starts = (await _ch.Query($"SELECT {string.Join(", ", at.Select((x, i) => $"maxIf(start, start <= {x}) AS m{i}, countIf(start <= {x}) AS n{i}"))} FROM {_ch.Db}.symbols WHERE project = {{p:String}} AND id = {{id:String}} AND block = ''", a, ct))[0];
            var want = at.Select((x, i) => (x, Start: ulong.Parse(Str(starts, $"m{i}"), CultureInfo.InvariantCulture), Any: Str(starts, $"n{i}") != "0")).Where(x => x.Any).ToList();
            if (want.Count == 0) return;
            var blocks = (await _ch.Query($"SELECT toString(start) AS s, data FROM {_ch.Db}.symbols FINAL WHERE project = {{p:String}} AND id = {{id:String}} AND block = '' AND start IN ({string.Join(',', want.Select(x => x.Start).Distinct())})", a, ct)).ToDictionary(r => Str(r, "s"), r => Str(r, "data"));
            foreach (var w in want)
            {
                if (!blocks.TryGetValue(w.Start.ToString(CultureInfo.InvariantCulture), out var block)) continue;
                var hit = Look(block, w.x - w.Start);
                if (hit.Count > 0) lock (data) foreach (var (i, n) in native) if (n.Id == g.Key && n.At == w.x) data[i] = hit;
            }
        }));
        var classes = new Dictionary<string, string>();
        if (java.Count > 0)
        {
            var wanted = java.Values.Select(m => m.Groups["class"].Value).Distinct().ToArray();
            foreach (var r in await _ch.Query($"SELECT block, data FROM {_ch.Db}.symbols FINAL WHERE project = {{p:String}} AND id = {{id:String}} AND block IN ({string.Join(',', wanted.Select((_, i) => $"{{c{i}:String}}"))})", new Dictionary<string, object>(wanted.Select((w, i) => KeyValuePair.Create($"c{i}", (object)w))) { ["p"] = project, ["id"] = proguard }, ct)) classes[Str(r, "block")] = Str(r, "data");
        }

        var to = new List<Frame>();
        for (var i = 0; i < frames.Count; i++)
        {
            var text = frames[i].Text;
            if (data.TryGetValue(i, out var hit))
                foreach (var (fn, file, line) in hit) { var name = fn.Length > 0 ? fn : native[i].Image; to.Add(new(hit.Count == 1 ? text : $"    at {name} ({native[i].Image})", file, line, 0, name, file.Length > 0 && !StackParser.Foreign(name, file), true)); }
            else if (java.TryGetValue(i, out var m) && classes.TryGetValue(m.Groups["class"].Value, out var c))
            {
                if (m.Groups["fn"].Success)
                {
                    var found = Proguard.Find(c, m.Groups["fn"].Value, m.Groups["line"].Success ? int.Parse(m.Groups["line"].Value) : 0);
                    foreach (var (fn, file, line) in found) to.Add(new(found.Count == 1 ? text : $"    at {fn}({file[(file.LastIndexOf('/') + 1)..]}:{line})", file, line, 0, fn, !StackParser.Foreign(fn, file), true));
                }
                else to.Add(frames[i] with { Text = m.Groups["head"].Value + Proguard.Real(c) + m.Groups["rest"].Value });
            }
            else to.Add(frames[i]);
        }

        // Telefonun kendi kütüphanelerinin sembolü olmaz; hiçbiri çözülmediyse uygulamanınki eksiktir
        return (to, java.Count > 0 && classes.Count == 0 || data.Count == 0 && native.Values.Any(n => n.Bare));
    }

    // ---- Liste

    public async Task<List<(string Project, File File, DateTime Created)>> List(Scope scope, CancellationToken ct)
    {
        // Sembollerin servisi yoktur: yalnız projenin tamamını görebilen listeler
        var projects = scope.Limits?.Where(l => l.Services.Length == 0).Select(l => l.Project).ToHashSet();
        return [.. (await _ch.Query($"SELECT project, data, s.created AS at FROM {_ch.Db}.symbols AS s FINAL WHERE block = '#' ORDER BY at DESC LIMIT 1000", null, ct))
            .Where(r => projects is null || projects.Contains("*") || projects.Contains(Str(r, "project"))).Select(r => (Str(r, "project"), JsonSerializer.Deserialize<File>(Str(r, "data"), Json.Relaxed)!, Time(r, "at")))];
    }

    public Task Remove(string project, string id, CancellationToken ct) => _ch.Execute($"ALTER TABLE {_ch.Db}.symbols DELETE WHERE project = {{p:String}} AND id = {{id:String}}", ct, "&mutations_sync=1", new Dictionary<string, object> { ["p"] = project, ["id"] = id });

    public async Task Expire(CancellationToken ct)
    {
        var a = new Dictionary<string, object> { ["limit"] = DateTime.UtcNow.AddDays(-_s.SymbolDays) };
        if ((await _ch.Query($"SELECT 1 AS x FROM {_ch.Db}.symbols WHERE created < {{limit:DateTime64(3, 'UTC')}} LIMIT 1", a, ct)).Count > 0)
            await _ch.Execute($"ALTER TABLE {_ch.Db}.symbols DELETE WHERE created < {{limit:DateTime64(3, 'UTC')}}", ct, "", a);
    }

    public static void Map(WebApplication app)
    {
        app.MapGet("/api/symbols", async (HttpContext c, Symbols x, Settings s, CancellationToken ct) => Results.Json(new
        {
            days = s.SymbolDays,
            files = (await x.List(c.Items["project"] is string p ? c.Actor().Scope(Perm.Deploys).Within(p) : c.Actor().Scope(Perm.Deploys), ct)).Select(r => new { project = Project.Shown(r.Project), r.File.Id, r.File.Name, r.File.Kind, r.File.Arch, r.File.Size, r.Created }),
        })).Need(Perm.Deploys).Need(Perm.Logs);
        app.MapDelete("/api/symbols/{id}", async (HttpContext c, Symbols x, Activity log, string id, CancellationToken ct) =>
        {
            var project = c.ProjectFor(Perm.Deploys);
            c.Require(Perm.Deploys, project, "");
            await x.Remove(project, id, ct);
            await log.Add(c, "symbols.delete", id);
            return Results.NoContent();
        }).Need(Perm.Deploys).Need(Perm.Logs);
    }
}
