using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using LogServer.Ingest;

namespace LogServer.Query;

/// <summary>
/// Aynı arama dilinin bellekteki karşılığı: kabul edilen satıra, veritabanına yazılmadan önce sorulur. Sözcükleri ayıran kod ve alan adları ortaktır,
/// sonuçlar SQL'dekiyle aynı kurallara göre çıkar. Kalıp ve kayıt numarası henüz verilmediği için sorulamaz.
/// </summary>
public sealed partial class QueryLang
{
    /// <summary>Arama dilindeki adın sütunu; sütun değilse null.</summary>
    internal static string? Column(string name) => Fields.GetValueOrDefault(name);

    /// <param name="stack">Doğruysa koşul, hata izinden çıkarılan alanlara bakar; önce onlar doldurulmalıdır.</param>
    public static Func<LogEvent, bool>? Match(string? query, out bool stack)
    {
        stack = false;
        if (string.IsNullOrWhiteSpace(query)) return null;
        if (query.Length > 4000) throw new QuerySyntaxException("query is too long", 4000);
        var q = new QueryLang(query, [], true);
        var f = q.MOr();
        if (q.Cur.Type != T.End) throw new QuerySyntaxException($"unexpected '{q.Cur.Text}'", q.Cur.Pos);
        stack = q._stack;
        return f;
    }

    private bool _stack;

    private Func<LogEvent, bool> MOr()
    {
        if (++_depth > 50) throw new QuerySyntaxException("query is nested too deeply", Cur.Pos);
        var a = MAnd();
        while (Is("or") || Cur is { Type: T.Op, Text: "||" or "|" }) { _i++; var (l, r) = (a, MAnd()); a = e => l(e) || r(e); }
        _depth--;
        return a;
    }

    private Func<LogEvent, bool> MAnd()
    {
        var a = MNot();
        while (true)
        {
            if (Is("and") || Cur is { Type: T.Op, Text: "&&" or "&" }) _i++;
            else if (Cur.Type is T.End or T.R or T.Comma || Is("or") || Cur is { Type: T.Op, Text: "||" or "|" }) return a;
            var (l, r) = (a, MNot());
            a = e => l(e) && r(e);
        }
    }

    private Func<LogEvent, bool> MNot()
    {
        if ((Is("not") && _t[_i + 1].Type is not (T.End or T.Op)) || Cur is { Type: T.Op, Text: "!" })
        {
            if (++_depth > 200) throw new QuerySyntaxException("query is nested too deeply", Cur.Pos);
            _i++;
            var x = MNot();
            _depth--;
            return e => !x(e);
        }

        return MPrimary();
    }

    private Func<LogEvent, bool> MPrimary()
    {
        var t = Cur;
        switch (t.Type)
        {
            case T.L:
                {
                    _i++;
                    var e = MOr();
                    if (Cur.Type != T.R) throw new QuerySyntaxException("missing closing parenthesis", t.Pos);
                    _i++;
                    return e;
                }
            case T.Str: _i++; return Cur.Type == T.Op && IsCompare(Cur.Text) ? MCompare(t.Text, t.Pos) : MText(t.Text);
            case T.Word:
                _i++;
                if (t.Text.Equals("has", StringComparison.OrdinalIgnoreCase) && Cur.Type == T.L) return MHas();
                if (Cur.Type == T.Op && IsCompare(Cur.Text) || ((Is("like") || Is("in") || Is("not")) && FieldName().IsMatch(t.Text) && IsWordOperator())) return MCompare(t.Text, t.Pos);
                if (!t.Text.Contains('*')) return MText(t.Text);
                var like = Pattern("%" + Escape(t.Text).Replace('*', '%') + "%");
                return e => like(e.Message) || like(e.Exception);
            default: throw new QuerySyntaxException(t.Type == T.End ? "query ends unexpectedly" : $"unexpected '{t.Text}'", t.Pos);
        }
    }

    private Func<LogEvent, bool> MHas()
    {
        _i++;
        var f = Cur;
        if (f.Type is not (T.Word or T.Str)) throw new QuerySyntaxException("has() needs a field name", f.Pos);
        _i++;
        if (Cur.Type != T.R) throw new QuerySyntaxException("missing closing parenthesis", f.Pos);
        _i++;
        if (!Fields.TryGetValue(f.Text, out var col)) { var name = f.Text; return e => Attribute(e, name) is not null; }
        if (col == "duration_ms") return e => !double.IsNaN(e.DurationMs);
        if (col == "source_line") { _stack = true; return e => e.SourceLine != 0; }
        var x = Read(col, f);
        return e => x(e).Length > 0;
    }

    private Func<LogEvent, bool> MCompare(string name, int pos)
    {
        if (!FieldName().IsMatch(name)) throw new QuerySyntaxException($"'{name}' is not a field name", pos);
        var negate = false;
        if (Is("not")) { negate = true; _i++; }
        var op = Cur.Text.ToLowerInvariant();
        _i++;
        var field = new Tok(T.Word, name, pos);
        Func<LogEvent, bool> f;
        if (op == "in")
        {
            _i++;
            var any = new List<Func<LogEvent, bool>>();
            while (Cur.Type is T.Word or T.Str) { any.Add(MOne(field, "=", Cur.Text)); _i++; if (Cur.Type == T.Comma) _i++; else break; }
            if (Cur.Type != T.R || any.Count == 0) throw new QuerySyntaxException("expected a list like (a, b)", Cur.Pos);
            _i++;
            var list = any.ToArray();
            f = e => { foreach (var x in list) if (x(e)) return true; return false; };
        }
        else
        {
            if (Cur.Type is not (T.Word or T.Str)) throw new QuerySyntaxException($"expected a value after '{op}'", Cur.Pos);
            f = MOne(field, op, Cur.Text);
            _i++;
        }

        return negate ? e => !f(e) : f;
    }

    private Func<LogEvent, bool> MOne(Tok field, string op, string v)
    {
        var name = field.Text;
        var col = Fields.GetValueOrDefault(name);
        if (col is "duration_ms" or "source_line")
        {
            if (!double.TryParse(v, CultureInfo.InvariantCulture, out var want) || op is "like" or "~") throw new QuerySyntaxException($"'{name}' needs a number", field.Pos);
            if (col == "source_line") { _stack = true; return e => Holds(op, ((double)e.SourceLine).CompareTo(want)); }
            // Ölçülmemiş süre (NaN) hiçbir sayıyla sıralanmaz
            return e => double.IsNaN(e.DurationMs) ? op == "!=" : Holds(op, e.DurationMs.CompareTo(want));
        }

        var x = col is null ? (Func<LogEvent, string>)(e => Attribute(e, name) ?? "") : Read(col, field);
        if (op is ("=" or "!=") && v.Contains('*')) { var like = Pattern(Escape(v).Replace('*', '%')); return op == "=" ? e => like(x(e)) : e => !like(x(e)); }
        if (op is "like" or "~") { var like = Pattern(op == "~" ? "%" + Escape(v) + "%" : v); return e => like(x(e)); }
        if (col == "level")
        {
            var i = Array.IndexOf(Levels, LogEvent.NormalizeLevel(v));
            return e => Holds(op, Array.IndexOf(Levels, e.Level).CompareTo(i));
        }

        if (op is "=" or "!=")
        {
            if (col == "project") v = Access.Project.Stored(v);
            return op == "=" ? e => x(e) == v : e => x(e) != v;
        }

        if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return e => double.TryParse(x(e), NumberStyles.Float, CultureInfo.InvariantCulture, out var y) && !double.IsNaN(y) && !double.IsNaN(n) && Holds(op, y.CompareTo(n));
        return e => x(e) is { Length: > 0 } s && Holds(op, string.CompareOrdinal(s, v));
    }

    private static bool Holds(string op, int c) => op switch { "=" => c == 0, "!=" => c != 0, ">" => c > 0, ">=" => c >= 0, "<" => c < 0, _ => c <= 0 };
    private static string Escape(string v) => v.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private Func<LogEvent, string> Read(string col, Tok at)
    {
        switch (col)
        {
            case "level": return e => e.Level;
            case "service": return e => e.Service;
            case "project": return e => e.Project;
            case "env": return e => e.Env;
            case "host": return e => e.Host;
            case "version": return e => e.Version;
            case "commit": return e => e.Commit;
            case "message": return e => e.Message;
            case "template": return e => e.Template.Length > 0 ? e.Template : PatternExtractor.Normalize(e.Message);
            case "trace_id": return e => e.TraceId;
            case "span_id": return e => e.SpanId;
            case "exception": return e => e.Exception;
            case "exception_type": _stack = true; return e => e.ExceptionType;
            case "source_file": _stack = true; return e => e.SourceFile;
            case "source_function": _stack = true; return e => e.SourceFunction;
            default: throw new QuerySyntaxException($"'{at.Text}' is not known yet while a line is accepted", at.Pos);
        }
    }

    internal static string? Attribute(LogEvent e, string name)
    {
        foreach (var a in e.Attributes) if (a.Key == name) return a.Value;
        return null;
    }

    private static Func<LogEvent, bool> MText(string text)
    {
        var tokens = Tokens(text).ToArray();
        if (tokens.Length == 0) return e => e.Message.Contains(text, StringComparison.Ordinal) || e.Exception.Contains(text, StringComparison.Ordinal);
        var one = tokens.Length == 1 && tokens[0].Length == text.Length;
        bool In(string s, bool lower)
        {
            var how = lower ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!one && !s.Contains(text, how)) return false;
            foreach (var w in tokens) if (!HasToken(s, w, how)) return false;
            return true;
        }

        return e =>
        {
            if (In(e.Message, true) || (e.Exception.Length > 0 && In(e.Exception, true))) return true;
            foreach (var a in e.Attributes) if (In(a.Value, false)) return true;
            return false;
        };
    }

    /// <summary>Kelime, <see cref="Tokens"/> ile aynı sınırlarla geçiyor mu? "time" kelimesi "timeout" içinde bulunmaz.</summary>
    private static bool HasToken(string s, string w, StringComparison how)
    {
        static bool Word(char c) => char.IsAsciiLetterOrDigit(c) || c >= 0x80;
        for (var i = 0; i <= s.Length - w.Length && (i = s.IndexOf(w, i, how)) >= 0; i++)
            if ((i == 0 || !Word(s[i - 1])) && (i + w.Length == s.Length || !Word(s[i + w.Length]))) return true;
        return false;
    }

    /// <summary>ILIKE deseni. Çoğu kullanım "içinde geçiyor" olduğu için o durumda düzenli ifade kurulmaz.</summary>
    private static Func<string, bool> Pattern(string like)
    {
        var parts = new StringBuilder("^");
        var plain = new StringBuilder();
        var wild = 0;
        for (var i = 0; i < like.Length; i++)
        {
            var c = like[i];
            if (c == '\\' && i + 1 < like.Length && like[i + 1] is '%' or '_' or '\\') c = like[++i];
            else if (c is '%' or '_') { parts.Append(c == '%' ? ".*" : "."); if (c == '_' || (i > 0 && i < like.Length - 1)) wild++; continue; }
            parts.Append(Regex.Escape(c.ToString()));
            plain.Append(c);
        }

        if (wild == 0 && like.Length > 1 && like[0] == '%' && like[^1] == '%' && !like.EndsWith("\\%", StringComparison.Ordinal)) { var text = plain.ToString(); return s => s.Contains(text, StringComparison.OrdinalIgnoreCase); }
        var r = new Regex(parts.Append(@"\z").ToString(), RegexOptions.NonBacktracking | RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
        Warm(r);
        return s => r.IsMatch(s);
    }

    private static readonly Lazy<string> Engine = new(() => new Regex("(?<a>b+)c", RegexOptions.NonBacktracking | RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant).Replace("a bbc bc", m => m.Groups["a"].Value));

    /// <summary>
    /// Düzenli ifade motorunun ilk çalışması, derlenme yüzünden, tek başına 50 ms sürebilir. Bu süre ilk satırdan düşülseydi süre sınırı aşılmış sayılır
    /// ve kural o satıra (gizleme kuralı da) uygulanmazdı; bu yüzden desen, satır gelmeden bir kez çalıştırılır.
    /// </summary>
    internal static void Warm(Regex r)
    {
        _ = Engine.Value;
        try { r.IsMatch("a 1"); } catch (RegexMatchTimeoutException) { }
    }
}
