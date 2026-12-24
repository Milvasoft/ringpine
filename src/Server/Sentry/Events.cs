using System.Globalization;
using System.Text;
using System.Text.Json;
using LogServer.Ingest;
using static LogServer.Sentry.Envelope;

namespace LogServer.Sentry;

/// <summary>Bir Sentry olayını loga çevirir. Stack, her dilin kendi yazımıyla metne dökülür; böylece okuma, kaynak haritası ve kod bağlantısı diğer loglarla aynı yoldan geçer.</summary>
internal static class Events
{
    private const int MaxFrames = 250, MaxCauses = 10, MaxCrumbs = 7600;

    public static LogEvent Read(JsonElement x, TimeSpan drift, bool feedback)
    {
        var e = new LogEvent { Timestamp = Time(At(x, "timestamp"), drift), TimeKnown = true, LevelKnown = true, Env = S(x, "environment"), Host = S(x, "server_name"), TraceId = S(x, "contexts", "trace", "trace_id"), SpanId = S(x, "contexts", "trace", "span_id") };
        Release(e, S(x, "release"));
        foreach (var (k, v) in Pairs(At(x, "tags")))
            if (k is "service" or "service.name" && e.Service == "unknown") e.Service = v; else Add(e, k, v);

        var platform = S(x, "platform");
        var errors = Items(x, "exception").Take(MaxCauses).ToList();
        var last = errors.Count > 0 ? errors[^1] : default;
        // captureMessage da yer göstermek için türsüz bir hata ekler
        var type = Type(last, platform);
        var said = At(x, "logentry") is { ValueKind: JsonValueKind.Object } entry ? entry : At(x, "message");
        e.Message = said.ValueKind == JsonValueKind.Object ? S(said, "formatted") is { Length: > 0 } f ? f : S(said, "message") : Text(said);
        if (said.ValueKind == JsonValueKind.Object && S(said, "message") is { Length: > 0 } t && t != e.Message) e.Template = t;
        if (e.Message.Length == 0) e.Message = S(last, "value") is { Length: > 0 } v ? v : type;
        if (feedback)
        {
            e.Message = S(x, "contexts", "feedback", "message");
            e.Template = "User feedback";
            Add(e, "feedback", "true");
            Add(e, "user.email", S(x, "contexts", "feedback", "contact_email"));
            Add(e, "user.name", S(x, "contexts", "feedback", "name"));
            Add(e, "associated_event_id", S(x, "contexts", "feedback", "associated_event_id"));
            Add(e, "http.url", S(x, "contexts", "feedback", "url"));
        }

        e.Level = S(x, "level") is { Length: > 0 } l ? LogEvent.NormalizeLevel(l == "log" ? "info" : l) : feedback ? "info" : "error";
        if (e.Message.Length == 0) e.Message = "(no message)";
        e.ExceptionType = type;
        Stack(e, x, errors, platform);
        if (At(last, "mechanism", "handled") is { ValueKind: JsonValueKind.True or JsonValueKind.False } handled) Add(e, "handled", Text(handled));
        Add(e, "mechanism", S(last, "mechanism", "type") is "generic" ? "" : S(last, "mechanism", "type"));
        if (At(x, "fingerprint") is { ValueKind: JsonValueKind.Array } fp && fp.EnumerateArray().Select(Text).ToArray() is { Length: > 0 } parts && !parts.All(p => p.Replace(" ", "") == "{{default}}"))
            e.Group = Cut(string.Join('\n', parts), 1000);
        Context(e, x);
        Crumbs(e, x, drift);
        return e;
    }

    private static IEnumerable<(string, string)> Pairs(JsonElement tags)
    {
        if (tags.ValueKind == JsonValueKind.Object) foreach (var p in tags.EnumerateObject()) yield return (p.Name, Text(p.Value));
        if (tags.ValueKind == JsonValueKind.Array) foreach (var p in tags.EnumerateArray()) if (p.ValueKind == JsonValueKind.Array && p.GetArrayLength() == 2) yield return (Text(p[0]), Text(p[1]));
    }

    /// <summary>Java'da paket ayrı alandadır; kısaltılmış adın gerçeği ancak ikisi birlikte bulunur.</summary>
    private static string Type(JsonElement error, string platform) => platform is "java" or "android" && S(error, "module") is { Length: > 0 } m && S(error, "type") is { Length: > 0 } t ? $"{m}.{t}" : S(error, "type");

    // ---- Stack

    private static void Stack(LogEvent e, JsonElement x, List<JsonElement> errors, string platform)
    {
        var images = Images(x);
        var sb = new StringBuilder();
        var python = platform == "python";
        // Zincirde en içteki neden başta gelir. Python'da öyle yazılır, diğer dillerde en dıştaki hata başa geçer
        var order = python ? errors : Enumerable.Reverse(errors).ToList();
        for (var i = 0; i < order.Count; i++)
        {
            var frames = Frames(order[i]);
            if (frames.Count == 0 && errors.Count == 1) frames = Thread(x);
            var title = Type(order[i], platform) is { Length: > 0 } t ? $"{t}: {S(order[i], "value")}" : "";
            if (python)
            {
                if (i > 0) sb.Append("\nThe above exception was the direct cause of the following exception:\n\n");
                sb.Append("Traceback (most recent call last):\n");
                Write(sb, frames, platform, images);
                sb.Append(title).Append('\n');
            }
            else
            {
                if (title.Length > 0) sb.Append(i > 0 ? "Caused by: " : "").Append(title).Append('\n');
                Write(sb, frames, platform, images);
            }

            if (i == (python ? order.Count - 1 : 0)) Place(e, frames, platform, images);
        }

        if (errors.Count == 0 && (Frames(x) is { Count: > 0 } own ? own : Thread(x)) is { Count: > 0 } only) { Write(sb, only, platform, images); Place(e, only, platform, images); }
        e.Exception = sb.ToString().TrimEnd();

        // Harita, dosyaya ve derlemeye özgü kimlikle bulunur; sürüm adı hiç yazılmasa da çalışır
        var used = images.Where(i => i.Type == "sourcemap" && i.File.Length > 0 && e.Exception.Contains(i.File, StringComparison.Ordinal)).Take(40).GroupBy(i => i.File).ToDictionary(g => g.Key, g => g.First().Id);
        if (used.Count > 0) Add(e, "debug_ids", JsonSerializer.Serialize(used, Json.Relaxed));
        Add(e, "proguard_uuid", images.FirstOrDefault(i => i.Type == "proguard")?.Id ?? "");
    }

    private static List<JsonElement> Frames(JsonElement x) => At(x, "stacktrace", "frames") is { ValueKind: JsonValueKind.Array } a ? [.. a.EnumerateArray().Where(f => f.ValueKind == JsonValueKind.Object).TakeLast(MaxFrames)] : [];

    /// <summary>Çöken ya da o an çalışan iş parçacığı.</summary>
    private static List<JsonElement> Thread(JsonElement x)
    {
        var all = Items(x, "threads").ToList();
        foreach (var flag in new[] { "crashed", "current" }) foreach (var t in all) if (S(t, flag) == "true" && Frames(t) is { Count: > 0 } f) return f;
        return all.Count == 1 ? Frames(all[0]) : [];
    }

    internal sealed record Image(string Type, string Id, string File, ulong Start, ulong Size, string Arch);

    private static List<Image> Images(JsonElement x) =>
        [.. Items(At(x, "debug_meta"), "images").Take(2000).Select(i => new Image(S(i, "type"), DebugId(S(i, "debug_id") is { Length: > 0 } d ? d : S(i, "uuid")), S(i, "code_file") is { Length: > 0 } c ? c : S(i, "name"), Hex(S(i, "image_addr")), (ulong)Number(i, "image_size"), S(i, "arch"))).Where(i => i.Id.Length > 0)];

    /// <summary>Kimlik küçük harf ve tiresizdir; sondaki yaş hanesi varsa korunur.</summary>
    internal static string DebugId(string id) => id.Length <= 60 && id.All(c => char.IsAsciiHexDigit(c) || c == '-') ? id.Replace("-", "").ToLowerInvariant() : "";
    private static ulong Hex(string s) => s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? ulong.TryParse(s.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h) ? h : 0 : ulong.TryParse(s, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static string Kind(JsonElement f, string platform) => S(f, "platform") is { Length: > 0 } own ? own : platform;
    private static bool Js(string kind) => kind is "javascript" or "node";

    private static void Write(StringBuilder sb, List<JsonElement> frames, string platform, List<Image> images)
    {
        // Sentry'de en içteki satır sondadır; Python dışında tersine yazılır
        for (var i = 0; i < frames.Count; i++) sb.Append(One(platform == "python" ? frames[i] : frames[^(i + 1)], platform, images, i == 0).ReplaceLineEndings(" ")).Append('\n');
    }

    private static (string File, int Line, int Column, string Function) Parts(JsonElement f) =>
        (S(f, "abs_path") is { Length: > 0 } a && (a.Contains("://", StringComparison.Ordinal) || S(f, "filename").Length == 0) ? a : S(f, "filename"), (int)Math.Clamp(Number(f, "lineno"), 0, 999_999_999), (int)Math.Clamp(Number(f, "colno"), 0, 999_999_999), S(f, "function"));

    private static string One(JsonElement f, string platform, List<Image> images, bool first)
    {
        var kind = Kind(f, platform);
        var (file, line, column, fn) = Parts(f);
        if (Js(kind)) return $"    at {(fn is "" or "?" ? "<anonymous>" : fn)} ({(file.Length > 0 ? file : "native")}{(line > 0 ? $":{line}:{Math.Max(column, 1)}" : "")})";
        if (kind is "java" or "android") return $"    at {S(f, "module")}{(S(f, "module").Length > 0 ? "." : "")}{fn}({(S(f, "native") == "true" ? "Native Method" : file.Length > 0 ? file + (line > 0 ? $":{line}" : "") : line > 0 ? $"Unknown Source:{line}" : "Unknown Source")})";
        if (kind == "python") return $"  File \"{file}\", line {line}, in {(fn.Length > 0 ? fn : "<module>")}" + (S(f, "context_line").Trim() is { Length: > 0 } code ? " | " + Cut(code, 200) : "");
        if (Native(f, images, first) is { } n) return $"    at {(Named(fn) ? fn : $"{n.Name}+0x{n.Offset:x}")} ({n.Name} [{n.Image.Id}]+0x{n.Offset:x}){(line > 0 ? $" in {file}:line {line}" : "")}";
        var name = kind == "csharp" && S(f, "module") is { Length: > 0 } m && !fn.StartsWith(m, StringComparison.Ordinal) ? $"{m}.{fn}" : fn;
        return $"    at {(name.Length > 0 ? name : S(f, "instruction_addr") is { Length: > 0 } addr ? addr : "?")}{(file.Length > 0 ? $" in {file}{(line > 0 ? $":line {line}" : "")}" : S(f, "package") is { Length: > 0 } p ? $" ({p[(p.LastIndexOf('/') + 1)..]})" : "")}";
    }

    private static bool Named(string fn) => fn.Length > 0 && fn is not ("<redacted>" or "<unknown>" or "?");

    /// <summary>Çağıran satırlarda kayıtlı adres, çağrıdan sonraki komuttur; bir geri gidilmezse sonraki satır görünür.</summary>
    private static (Image Image, ulong Offset, string Name)? Native(JsonElement f, List<Image> images, bool first)
    {
        var at = Hex(S(f, "instruction_addr"));
        if (at == 0) return null;
        var i = images.Find(i => i.Start > 0 && at >= i.Start && (i.Size == 0 ? Hex(S(f, "image_addr")) == i.Start : at < i.Start + i.Size));
        if (i is null) return null;
        if (at > i.Start && S(f, "adjust_instruction_addr") is var a && (a == "true" || a.Length == 0 && !first)) at--;
        return (i, at - i.Start, i.File[(i.File.LastIndexOf('/') + 1)..]);
    }

    /// <summary>Hatanın çıktığı yer: uygulamanın kendi satırlarından en içteki. Hangisinin uygulamaya ait olduğunu istemci bildirir.</summary>
    private static void Place(LogEvent e, List<JsonElement> frames, string platform, List<Image> images)
    {
        var own = frames.FindLast(f => S(f, "in_app") == "true");
        if (own.ValueKind != JsonValueKind.Object)
        {
            if (frames.All(f => S(f, "in_app").Length == 0)) return; // bildirmediyse metinden bulunur
            own = frames[^1];
        }

        var kind = Kind(own, platform);
        var (file, line, _, fn) = Parts(own);
        e.Placed = true;
        e.SourceFile = file;
        e.SourceLine = (uint)line;
        e.SourceFunction = kind is "java" or "android" && S(own, "module") is { Length: > 0 } m ? $"{m}.{fn}" : Named(fn) ? fn : Native(own, images, own.Equals(frames[^1])) is { } n ? $"{n.Name}+0x{n.Offset:x}" : "";
    }

    // ---- Cihaz, kullanıcı, istek

    private static readonly HashSet<string> Noise = new(StringComparer.Ordinal)
    {
        "device.boot_time", "device.id", "device.name", "device.cpu_description", "device.processor_frequency", "device.processor_count", "device.archs", "device.external_storage_size", "device.external_free_storage", "device.screen_density", "device.screen_dpi",
        "device.screen_height_pixels", "device.screen_width_pixels", "device.family", "device.model_id", "app.app_id", "app.app_start_time", "app.app_identifier", "app.app_name", "app.view_names", "app.permissions", "os.raw_description", "os.kernel_version", "runtime.raw_description",
    };

    private static void Context(LogEvent e, JsonElement x)
    {
        var user = At(x, "user");
        Add(e, "user.id", S(user, "id"));
        Add(e, "user.email", S(user, "email"));
        Add(e, "user.name", S(user, "username"));
        Add(e, "transaction", S(x, "transaction"));
        Add(e, "dist", S(x, "dist"));
        Add(e, "http.url", S(x, "request", "url").Split('?')[0]);
        Add(e, "http.method", S(x, "request", "method"));
        Add(e, "user_agent", S(x, "request", "headers", "User-Agent"));
        if (At(x, "contexts") is { ValueKind: JsonValueKind.Object } all)
            foreach (var c in all.EnumerateObject())
            {
                if (c.Value.ValueKind != JsonValueKind.Object || c.Name is "trace" or "feedback" or "culture" or "cloud_resource" or "replay" or "profile") continue;
                foreach (var p in c.Value.EnumerateObject())
                {
                    var name = $"{c.Name}.{(c.Name == "app" && p.Name.StartsWith("app_", StringComparison.Ordinal) && p.Name != "app_id" ? p.Name[4..] : p.Name)}";
                    if (p.Name != "type" && !Noise.Contains($"{c.Name}.{p.Name}")) Add(e, name, Cut(Text(p.Value), 1000));
                }
            }

        if (At(x, "extra") is { ValueKind: JsonValueKind.Object } extra) foreach (var p in extra.EnumerateObject()) Add(e, p.Name, Text(p.Value));
        Add(e, "event_id", S(x, "event_id"));
        Add(e, "sdk", $"{S(x, "sdk", "name")} {S(x, "sdk", "version")}".Trim());
    }

    /// <summary>Hatadan önceki adımlar tek alanda, eskiden yeniye durur. Alan sınırına sığmazsa en eskiler atılır.</summary>
    private static void Crumbs(LogEvent e, JsonElement x, TimeSpan drift)
    {
        var list = new List<string>();
        var size = 2;
        foreach (var b in Items(x, "breadcrumbs").Reverse().Take(100))
        {
            var data = At(b, "data");
            var step = new Dictionary<string, object> { ["t"] = new DateTimeOffset(Time(At(b, "timestamp"), drift)).ToUnixTimeMilliseconds() };
            void Put(string k, string v, int n) { if (v.Length > 0) step[k] = Cut(v, n); }
            Put("c", S(b, "category") is { Length: > 0 } c ? c : S(b, "type"), 60);
            Put("l", S(b, "level") is "info" or "log" or "debug" ? "" : S(b, "level"), 10);
            Put("m", S(b, "message"), 300);
            if (data.ValueKind == JsonValueKind.Object)
            {
                Put("d", S(data, "url") is { Length: > 0 } url ? $"{S(data, "method")} {url.Split('?')[0]} {S(data, "status_code")}".Trim()
                    : S(data, "to") is { Length: > 0 } to ? $"{S(data, "from")} → {to}".Trim() : S(b, "category") == "console" ? "" : data.EnumerateObject().Any() ? Text(data) : "", 300);
            }

            if (step.Count == 1) continue;
            var json = JsonSerializer.Serialize(step, Json.Relaxed);
            if ((size += json.Length + 1) > MaxCrumbs) break;
            list.Add(json);
        }

        list.Reverse();
        // Öznitelik sayısı sınırına takılıp atılmasın diye başa konur
        if (list.Count > 0) e.Attributes.Insert(0, new("breadcrumbs", $"[{string.Join(',', list)}]"));
    }
}
