using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LogServer.Access;
using LogServer.Ingest;
using LogServer.Query;
using LogServer.Storage;
using static LogServer.Query.LogQueries;

namespace LogServer.Sources;

/// <summary>Stack'in bir satırı. File boşsa satır bir yer göstermiyordur (hata cümlesi, "Caused by").</summary>
/// <param name="Own">Uygulamanın kendi satırı; kütüphane değil.</param>
/// <param name="From">Context'in ilk satırının numarası.</param>
public sealed record Frame(string Text, string File = "", int Line = 0, int Column = 0, string Function = "", bool Own = false, bool Mapped = false, int From = 0, string[]? Context = null, string Url = "");

/// <param name="Hit">Hatanın çıktığı satırın sırası; bilinmiyorsa -1.</param>
/// <param name="Hint">Özgün kod neden gösterilemiyor: no_version, no_map ya da boş.</param>
public sealed record Stack(Frame[] Frames, int Hit, bool Mapped, string Hint);

/// <summary>Kaydedilmiş bir stack'i okunur hale getirir: haritası yüklenmiş JavaScript satırları özgün dosyaya çevrilir, satırlar koda bağlanır.</summary>
public sealed partial class Stacks(SourceMaps maps, CodeLinks links, MetaStore meta, Sentry.Symbols symbols)
{
    private const int MaxLines = 200, MaxMapped = 60;
    private readonly SourceMaps _maps = maps;
    private readonly CodeLinks _links = links;
    private readonly MetaStore _meta = meta;
    private readonly Sentry.Symbols _symbols = symbols;

    // \d başka alfabelerin rakamlarına da uyar, int.Parse onları okuyamaz; satır log metninden geldiği için [0-9] yazılır
    [GeneratedRegex(@"^\s*at (?:async )?(?<fn>\S.*?) \((?<file>.+):(?<line>[0-9]{1,9}):(?<col>[0-9]{1,9})\)\s*$")] private static partial Regex V8();
    [GeneratedRegex(@"^\s*at (?:async )?(?<fn>)(?<file>\S+):(?<line>[0-9]{1,9}):(?<col>[0-9]{1,9})\s*$")] private static partial Regex V8Bare();
    [GeneratedRegex(@"^\s*(?<fn>[^@\s]*)@(?<file>\S+):(?<line>[0-9]{1,9}):(?<col>[0-9]{1,9})\s*$")] private static partial Regex Gecko();
    [GeneratedRegex(@"^\s*at (?<fn>.+?) in (?<file>.+?):line (?<line>[0-9]{1,9})\s*$")] private static partial Regex DotNet();
    [GeneratedRegex(@"^\s*at (?<fn>[\w.$<>/@-]+)\((?<file>[\w$-]+\.(?:java|kt|scala|groovy)):(?<line>[0-9]{1,9})\)")] private static partial Regex Java();
    [GeneratedRegex(@"^\s*File ""(?<file>[^""]+)"", line (?<line>[0-9]{1,9})(?:, in (?<fn>.+))?$")] private static partial Regex Python();
    [GeneratedRegex(@"^#[0-9]+ (?<file>[^\s(]+\.php)\((?<line>[0-9]{1,9})\): (?<fn>[^\n(]+)")] private static partial Regex Php();
    [GeneratedRegex(@"^\s*(?:from |at )?(?<file>[^\s:()]+\.(?:go|rb|rs)):(?<line>[0-9]{1,9})(?::in [`'](?<fn>[^']+)')?")] private static partial Regex Plain();

    /// <summary>Metindeki yerler. JavaScript satırlarında sütun da vardır; harita yalnız onlara uygulanır.</summary>
    internal static List<Frame> Parse(string stack)
    {
        var l = new List<Frame>();
        foreach (var raw in stack.Replace("\r", "").TrimEnd().Split('\n'))
        {
            var text = raw.Length > 2000 ? raw[..2000] : raw;
            var f = new Frame(text);
            // Desenlerin süresi satır uzunluğunun karesiyle artar; uzun satır yer sayılmaz
            var line = text.TrimEnd();
            if (l.Count < MaxLines && line.Length < 800)
                foreach (var rx in (Regex[])[DotNet(), V8(), V8Bare(), Java(), Python(), Php(), Plain(), Gecko()])
                {
                    var m = rx.Match(line);
                    if (!m.Success) continue;
                    var fn = m.Groups["fn"].Value.Trim();
                    var file = m.Groups["file"].Value;
                    if (file is "native" or "<anonymous>" or "eval") break;
                    // Java yalnız dosya adını yazar; klasör sınıfın paketidir
                    if (rx == Java() && fn.LastIndexOf('/') is var s && (fn = fn[(s + 1)..]).Split('.') is { Length: > 2 } p) file = string.Join('/', p[..^2]) + "/" + file;
                    f = f with { File = file, Line = int.Parse(m.Groups["line"].Value), Column = m.Groups["col"] is { Success: true } c ? int.Parse(c.Value) : 0, Function = fn, Own = !StackParser.Foreign(fn, file) };
                    break;
                }
            l.Add(f);
            if (l.Count >= 1000) break;
        }

        return l;
    }

    public async Task<Stack> Read(JsonElement log, CancellationToken ct, List<Repo>? repos = null)
    {
        string Attr(string name) => log.TryGetProperty("attrs", out var a) && a.ValueKind == JsonValueKind.Object ? Str(a, name) : "";
        var project = Str(log, "project");
        var service = Str(log, "service");
        var (frames, hint) = await Original(project, service, Str(log, "version"), Str(log, "exception"), Attr("debug_ids"), Attr("proguard_uuid"), ct);
        if (CodeLinks.For(repos ?? await _links.All(ct), project, service) is { } repo)
        {
            var commit = await Commit(log, ct);
            for (var i = 0; i < frames.Count; i++) if (frames[i] is { File.Length: > 0, Own: true } f) frames[i] = f with { Url = CodeLinks.Link(repo, f.File, f.Line, commit) };
        }

        return new([.. frames], Hit(frames, log), frames.Any(f => f.Mapped), hint);
    }

    /// <summary>Yeni gelen bir çökmenin yerini ve adını, sembolü yüklenmişse, özgün koda göre yazar.</summary>
    public async Task Place(LogEvent e, string project, string service, CancellationToken ct)
    {
        string Attr(string name) => e.Attributes.Find(a => a.Key == name).Value ?? "";
        var (frames, _) = await Original(project, service, e.Version, e.Exception, Attr("debug_ids"), Attr("proguard_uuid"), ct);
        if (Attr("proguard_uuid").Length > 0 && e.ExceptionType.Length > 0 && frames.Count > 0 && frames[0].File.Length == 0 && !frames[0].Text.StartsWith(e.ExceptionType, StringComparison.Ordinal) && frames[0].Text.Split(':')[0] is { Length: > 0 and < 300 } type && !type.Contains(' ')) e.ExceptionType = type;
        if (frames.Find(f => f.Mapped && f.Own) is not { } hit) return;
        (e.Placed, e.SourceFile, e.SourceLine, e.SourceFunction) = (true, hit.File, (uint)hit.Line, hit.Function);
    }

    private async Task<(List<Frame> Frames, string Hint)> Original(string project, string service, string version, string stack, string debugIds, string proguard, CancellationToken ct)
    {
        var (frames, missing) = await _symbols.Resolve(project, proguard, Parse(stack), ct);
        var hint = missing ? "no_symbols" : "";
        Dictionary<string, string>? ids = null;
        if (debugIds.Length > 0) try { ids = JsonSerializer.Deserialize<Dictionary<string, string>>(debugIds); } catch (JsonException) { }
        var js = frames.Select((f, i) => (f, i)).Where(x => x.f.Column > 0).Take(MaxMapped).ToList();
        if (js.Count > 0)
        {
            var (any, found) = await _maps.Resolve(project, service, version, [.. js.Select(x => (x.f.File, x.f.Line, x.f.Column))], ct, ids);
            for (var k = 0; k < js.Count; k++)
                if (found[k] is { } o)
                    frames[js[k].i] = js[k].f with { File = o.File, Line = o.Line, Column = o.Column, Own = !o.Library, Mapped = true, From = o.From, Context = o.Context, Function = Named(js[k].f.Function, k + 1 < js.Count && js[k + 1].i == js[k].i + 1 ? found[k + 1]?.Name : null) };
            // Yalnızca küçültülmüş görünen koda ipucu verilir; Node'un kendi dosyaları zaten okunur
            if (!any && js.Any(x => x.f.Own && !x.f.File.EndsWith(".ts", StringComparison.Ordinal) && !x.f.File.EndsWith(".tsx", StringComparison.Ordinal) && (x.f.File.StartsWith("http", StringComparison.Ordinal) || x.f.File.StartsWith("app:///", StringComparison.Ordinal) || x.f.Line < 20 && x.f.Column > 300))) hint = version.Length == 0 ? "no_version" : "no_map";
        }

        return (frames, hint);
    }

    /// <summary>Logun commit'i; yazmıyorsa o sürümün bildirilen deploy kaydındaki.</summary>
    private async Task<string> Commit(JsonElement log, CancellationToken ct)
    {
        if (Str(log, "commit") is { Length: > 0 } c) return c;
        if (Str(log, "version") is not { Length: > 0 } v) return "";
        var project = Str(log, "project");
        var key = $"{(project.Length > 0 ? project + "/" : "")}{Str(log, "service")}|";
        foreach (var env in new[] { Str(log, "env"), "" }.Distinct())
            if (await _meta.Get("deploy", $"{key}{env}|{v}", ct) is { } d && d.Deserialize<Deploy>(Json.Relaxed) is { Commit.Length: > 0 } x) return x.Commit;
        return "";
    }

    private static int Hit(List<Frame> frames, JsonElement log)
    {
        // Python'da en içteki satır sondadır
        if (frames.Any(f => f.Text.StartsWith("Traceback (most recent call last)", StringComparison.Ordinal))) return frames.FindLastIndex(f => f.Own && f.File.Length > 0);
        var line = (int)Num(log, "source_line");
        var file = Str(log, "source_file").Replace('\\', '/');
        var name = file[(file.LastIndexOf('/') + 1)..];
        if (name.Length > 0 && line > 0 && frames.FindIndex(f => f.Line == line && f.File.Replace('\\', '/').EndsWith(name, StringComparison.Ordinal)) is >= 0 and var i) return i;
        return frames.FindIndex(f => f.Own && f.File.Length > 0);
    }

    /// <summary>Küçültülmüş ad yerine, bir dıştaki satırın çağırdığı ad: haritada o yerin adı bu işlevdir.</summary>
    internal static string Named(string function, string? called)
    {
        var bare = function[(function.LastIndexOf('.') + 1)..].TrimEnd(']');
        return called is { Length: > 0 } && (bare.Length <= 2 || bare == "<anonymous>") ? called : function;
    }

    /// <summary>Özgün yerlerle yeniden yazılmış stack metni; hiçbir satır çevrilmediyse aynısı.</summary>
    public static string Text(Stack s) => string.Join('\n', s.Frames.Select(f => f.Mapped ? $"    at {(f.Function.Length > 0 ? f.Function + " " : "")}({f.File}:{f.Line}{(f.Column > 0 ? $":{f.Column}" : "")})" : f.Text));

    /// <summary>Hatanın çıktığı yerin birkaç kaynak satırı: "41| ..." ve hatalı satırın başında ">".</summary>
    public static string Lines(Frame f, int around = 2)
    {
        if (f.Context is not { Length: > 0 } c) return "";
        var sb = new StringBuilder();
        for (var i = 0; i < c.Length; i++) if (Math.Abs(f.From + i - f.Line) <= around) sb.Append(sb.Length > 0 ? "\n" : "").Append(f.From + i == f.Line ? '>' : ' ').Append(f.From + i).Append("| ").Append(c[i].Length > 160 ? c[i][..160] : c[i]);
        return sb.ToString();
    }

    /// <summary>
    /// Olay paketi için: örneğin ve kalıbın kod yerini özgün dosyaya çevirir, "code_url" ve "code_lines" ekler. Olmazsa satırlar olduğu gibi kalır.
    /// </summary>
    /// <param name="code">Kapalıysa kaynak satırları ve depo adresi eklenmez; paylaşılan paket böyle hazırlanır.</param>
    /// <param name="other">Kalıptan, verilen sürümlerden birine ait bir örnek. En yeni örneğin sürümüne harita yüklenmemişse sorulur.</param>
    public async Task Improve(List<JsonElement> patterns, List<JsonElement>[] samples, CancellationToken ct, bool code = true, Func<JsonElement, List<string>, Task<List<JsonElement>>>? other = null)
    {
        if (!samples.Any(s => s.Count > 0 && Str(s[0], "exception").Length > 0)) return;
        var repos = await _links.All(ct);
        for (var i = 0; i < samples.Length && i < patterns.Count; i++)
        {
            if (samples[i].Count == 0 || Str(samples[i][0], "exception").Length == 0) continue;
            var s = await Read(samples[i][0], ct, repos);
            var version = "";
            // İki sürüm birlikte çalışırken en yeni örnek haritasız olandan gelebilir; haritası olan sürümden örnek varsa yer ondan okunur
            if (s.Hint.Length > 0 && !s.Mapped && other is not null && await _maps.Versions(Str(samples[i][0], "project"), Str(samples[i][0], "service"), ct) is { Count: > 0 } known
                && (await other(patterns[i], known)).FirstOrDefault() is { ValueKind: JsonValueKind.Object } x && await Read(x, ct, repos) is { Mapped: true } y) (samples[i][0], s, version) = (x, y, Str(x, "version"));
            var hit = s.Hit >= 0 ? s.Frames[s.Hit] : null;
            // Yer hep uygulamanın ilk satırıdır; haritayla kütüphane olduğu anlaşılan satır atlanır
            if (s.Mapped && hit is not { Mapped: true, Own: true }) hit = s.Frames.FirstOrDefault(f => f.Mapped && f.Own) ?? hit;
            if (hit is null || !s.Mapped && hit.Url.Length == 0) continue;
            var lines = code ? Lines(hit) : "";
            if (!code) hit = hit with { Url = "" };
            samples[i][0] = With(samples[i][0], s.Mapped ? Text(s) : null, hit, lines);
            patterns[i] = With(patterns[i], null, hit, lines, version);
        }
    }

    private static JsonElement With(JsonElement row, string? exception, Frame hit, string lines, string version = "")
    {
        var o = JsonObject.Create(row)!;
        if (exception is not null) o["exception"] = exception;
        if (hit.Mapped) { o["source_file"] = hit.File; o["source_line"] = hit.Line; o["source_function"] = hit.Function; }
        if (hit.Url.Length > 0) o["code_url"] = hit.Url;
        if (lines.Length > 0) o["code_lines"] = lines;
        if (version.Length > 0) o["code_version"] = version;
        return JsonSerializer.SerializeToElement(o, Json.Relaxed);
    }

    public static void Map(WebApplication app) =>
        app.MapGet("/api/logs/{id}/stack", async (LogQueries q, Stacks x, ulong id, CancellationToken ct) => await q.Get(id, ct) is { } r ? Results.Json(await x.Read(r, ct)) : Results.NotFound()).Need(Perm.Logs);
}
