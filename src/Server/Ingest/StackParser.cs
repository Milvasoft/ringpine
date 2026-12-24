using System.Text.RegularExpressions;

namespace LogServer.Ingest;

/// <summary>Yaygın dillerin stack trace'inden hata türünü ve uygulamaya ait ilk satırı (dosya, satır, metot) çıkarır.</summary>
public static partial class StackParser
{
    [GeneratedRegex(@"^\s*at (?<fn>.+?)(?: in (?<file>.+?):line (?<line>\d+))?\s*$", RegexOptions.Multiline)] private static partial Regex DotNet();
    [GeneratedRegex(@"^\s*at (?:async )?(?:(?<fn>[^\s(]+(?: \[as [^\]]+\])?) \()?(?<file>[^()\s]*?):(?<line>\d+):\d+\)?\s*$", RegexOptions.Multiline)] private static partial Regex Node();
    [GeneratedRegex(@"^\s*at (?<fn>[\w.$<>/@-]+)\((?<file>[\w$-]+\.(?:java|kt|scala|groovy)):(?<line>\d+)\)", RegexOptions.Multiline)] private static partial Regex Java();
    [GeneratedRegex(@"^\s*File ""(?<file>[^""]+)"", line (?<line>\d+), in (?<fn>.+?)\s*$", RegexOptions.Multiline)] private static partial Regex Python();
    [GeneratedRegex(@"^(?<fn>[^\s(][^\n]*?)\([^\n]*\)\r?\n\t(?<file>[^\s:]+\.go):(?<line>\d+)", RegexOptions.Multiline)] private static partial Regex Go();
    [GeneratedRegex(@"^#\d+ (?<file>[^\s(]+\.php)\((?<line>\d+)\): (?<fn>[^\n(]+)", RegexOptions.Multiline)] private static partial Regex Php();
    [GeneratedRegex(@"^\s*(?:from )?(?<file>[^\s:]+\.rb):(?<line>\d+):in [`'](?<fn>[^']+)'", RegexOptions.Multiline)] private static partial Regex Ruby();
    [GeneratedRegex(@"^\s*\d+: (?<fn>[^\n]+)\r?\n\s+at (?<file>[^\s:]+\.rs):(?<line>\d+)", RegexOptions.Multiline)] private static partial Regex Rust();
    [GeneratedRegex(@"^(?:(?:Unhandled exception|Uncaught|Exception in thread ""[^""]*"")[.:]? ?)?(?<t>[A-Za-z_][\w.$`\\]*(?:Exception|Error|Fault|Failure|Panic|Interrupt|Throwable|Timeout)\w*)\b", RegexOptions.Multiline)] private static partial Regex TypeName();

    private static readonly string[] Framework =
    [
        "System.", "Microsoft.", "MediatR.", "Serilog.", "Npgsql.", "Polly.", "Newtonsoft.", "Castle.", "Autofac.", "lambda_method",
        "java.", "javax.", "jakarta.", "jdk.", "sun.", "com.sun.", "org.springframework.", "org.apache.", "org.hibernate.", "io.netty.", "kotlin.", "kotlinx.", "reactor.",
        "runtime.", "net/http.", "main.main.func",
    ];

    private static readonly string[] FrameworkPaths = ["node_modules", "node:", "internal/", "site-packages", "dist-packages", "/lib/python", "\\lib\\", "<frozen", "/usr/local/go/", "/go/pkg/mod/", "/vendor/", "/gems/", "/rustc/", ".cargo/registry", "/usr/lib/"];

    private const int LongLine = 800;

    /// <summary>Çok uzun ve boş satırları atar: gerçek bir çağrı satırı bu kadar uzun olmaz, desenler ise böyle metinde satır boyunun karesi kadar sürer.</summary>
    private static string Readable(string text)
    {
        var s = text.AsSpan();
        var bad = false;
        foreach (var line in s.EnumerateLines()) if (line.Length > LongLine || line.IsWhiteSpace()) { bad = true; break; }
        if (!bad) return text;
        var b = new System.Text.StringBuilder(text.Length);
        foreach (var line in s.EnumerateLines()) if (line.Length <= LongLine && !line.IsWhiteSpace()) b.Append(line).Append('\n');
        return b.ToString();
    }

    public static void Fill(LogEvent e)
    {
        if (e.Exception.Length == 0) return;
        if (e.ExceptionType.Length == 0)
        {
            var m = TypeName().Match(e.Exception);
            // Python'da tür son satırdadır; zincirde en dıştaki hata alınır
            if (e.Exception.Contains("Traceback (most recent call last)", StringComparison.Ordinal)) for (var n = m; n.Success; n = n.NextMatch()) m = n;
            if (m.Success) e.ExceptionType = m.Groups["t"].Value;
            else if (e.Exception.Contains("panic:", StringComparison.Ordinal)) e.ExceptionType = "panic";
        }

        if (e.Placed || e.SourceFile.Length > 0 && e.SourceLine > 0) return;
        var f = Frame(Readable(e.Exception));
        if (f is null) return;
        e.SourceFile = Clean(f.Value.File);
        e.SourceLine = f.Value.Line;
        e.SourceFunction = f.Value.Function;
    }

    internal static (string File, uint Line, string Function)? Frame(string stack)
    {
        // Her dilin ayırt edici işaretine bakılır, sonra yalnızca o dilin deseni çalışır
        if (stack.Contains("Traceback (most recent call last)", StringComparison.Ordinal) || stack.Contains("  File \"", StringComparison.Ordinal)) return Pick(Python(), stack, last: true);
        if (stack.Contains(":line ", StringComparison.Ordinal)) return Pick(DotNet(), stack);
        if (stack.Contains(".java:", StringComparison.Ordinal) || stack.Contains(".kt:", StringComparison.Ordinal) || stack.Contains(".scala:", StringComparison.Ordinal)) return Pick(Java(), stack);
        if (stack.Contains(".go:", StringComparison.Ordinal)) return Pick(Go(), stack);
        if (stack.Contains(".php(", StringComparison.Ordinal)) return Pick(Php(), stack);
        if (stack.Contains(".rb:", StringComparison.Ordinal)) return Pick(Ruby(), stack);
        if (stack.Contains(".rs:", StringComparison.Ordinal)) return Pick(Rust(), stack);
        if (stack.Contains("    at ", StringComparison.Ordinal)) return Pick(Node(), stack) ?? Pick(DotNet(), stack);
        return Pick(DotNet(), stack);
    }

    private static (string, uint, string)? Pick(Regex rx, string stack, bool last = false)
    {
        (string, uint, string)? app = null, any = null;
        for (var m = rx.Match(stack); m.Success; m = m.NextMatch())
        {
            var fn = m.Groups["fn"].Value.Trim();
            var file = m.Groups["file"].Value;
            var par = fn.IndexOf('(');
            var item = (file, uint.TryParse(m.Groups["line"].Value, out var l) ? l : 0u, par > 0 ? fn[..par] : fn);
            if (last || any is null) any = item;
            if (Array.Exists(Framework, p => fn.StartsWith(p, StringComparison.Ordinal)) || Array.Exists(FrameworkPaths, p => file.Contains(p, StringComparison.Ordinal))) continue;
            if (!last) return item;
            app = item;
        }

        return app ?? any;
    }

    /// <summary>Satır uygulamanın değil, bir kütüphanenin mi?</summary>
    internal static bool Foreign(string fn, string file) => Array.Exists(Framework, p => fn.StartsWith(p, StringComparison.Ordinal)) || Array.Exists(FrameworkPaths, p => file.Contains(p, StringComparison.Ordinal));
    private static string Clean(string file) => file.StartsWith("file://", StringComparison.Ordinal) ? file[7..] : file;
}
