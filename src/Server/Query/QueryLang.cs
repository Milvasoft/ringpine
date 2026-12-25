using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LogServer.Query;

/// <summary>Yazım hatası: konumuyla birlikte kullanıcıya gösterilir.</summary>
public sealed class QuerySyntaxException(string message, int position) : Exception(message) { public int Position { get; } = position; }

/// <summary>
/// Arama dili. Örnekler: <c>timeout</c>, <c>"connection reset"</c>, <c>level >= warn and service = checkout</c>,
/// <c>StatusCode >= 500</c>, <c>user.id in (4, 8)</c>, <c>has(OrderId)</c>, <c>not path like '%health%'</c>.
/// Değerler her zaman parametre olur; kullanıcı metni SQL'e hiç eklenmez.
/// </summary>
public sealed partial class QueryLang
{
    public sealed record Compiled(string Sql, bool SummaryOnly);

    private enum T { Word, Str, Op, L, R, Comma, End }
    private readonly record struct Tok(T Type, string Text, int Pos);

    public static readonly string[] Levels = ["trace", "debug", "info", "warn", "error", "fatal"];
    private static readonly Dictionary<string, string> Fields = new(StringComparer.OrdinalIgnoreCase)
    {
        ["level"] = "level", ["@l"] = "level", ["service"] = "service", ["project"] = "project", ["env"] = "env", ["environment"] = "env", ["host"] = "host", ["version"] = "version", ["commit"] = "commit",
        ["message"] = "message", ["@m"] = "message", ["template"] = "template", ["@mt"] = "template", ["trace"] = "trace_id", ["trace_id"] = "trace_id", ["traceid"] = "trace_id", ["@tr"] = "trace_id",
        ["span"] = "span_id", ["span_id"] = "span_id", ["exception"] = "exception", ["@x"] = "exception", ["exception_type"] = "exception_type", ["file"] = "source_file", ["function"] = "source_function",
        ["pattern"] = "pattern_id", ["pattern_id"] = "pattern_id", ["id"] = "id", ["line"] = "source_line", ["duration"] = "duration_ms", ["duration_ms"] = "duration_ms",
    };
    private static readonly HashSet<string> Numeric = ["pattern_id", "id", "source_line", "duration_ms"];
    private static readonly HashSet<string> Summary = ["level", "project", "service", "env", "version", "pattern_id"];

    [GeneratedRegex(@"^[\p{L}_@][\p{L}\p{N}_.\-@/]*$")] private static partial Regex FieldName();

    private readonly List<Tok> _t = [];
    private readonly Dictionary<string, object> _args;
    private readonly string _src;
    private int _i;
    private int _depth;
    private bool _summary = true;

    private readonly bool _logs;

    private QueryLang(string src, Dictionary<string, object> args, bool logs) { _src = src; _args = args; _logs = logs; Lex(); }

    /// <param name="logs">Log tablosu mu? Diğer tablolarda metin dizini yoktur.</param>
    public static Compiled Compile(string? query, Dictionary<string, object> args, bool logs = true)
    {
        if (string.IsNullOrWhiteSpace(query)) return new("1", true);
        if (query.Length > 4000) throw new QuerySyntaxException("query is too long", 4000);
        var q = new QueryLang(query, args, logs);
        var sql = q.Or();
        if (q.Cur.Type != T.End) throw new QuerySyntaxException($"unexpected '{q.Cur.Text}'", q.Cur.Pos);
        return new(sql, q._summary);
    }

    private Tok Cur => _t[_i];

    private void Lex()
    {
        var i = 0;
        while (i < _src.Length)
        {
            var c = _src[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            var p = i;
            if (c is '"' or '\'')
            {
                var sb = new StringBuilder();
                for (i++; ; i++)
                {
                    if (i >= _src.Length) throw new QuerySyntaxException("missing closing quote", p);
                    if (_src[i] == '\\' && i + 1 < _src.Length && _src[i + 1] is '\\' or '"' or '\'') { sb.Append(_src[++i]); continue; }
                    if (_src[i] == c) break;
                    sb.Append(_src[i]);
                }

                i++;
                _t.Add(new(T.Str, sb.ToString(), p));
                continue;
            }

            if (c == '(') { _t.Add(new(T.L, "(", p)); i++; continue; }
            if (c == ')') { _t.Add(new(T.R, ")", p)); i++; continue; }
            if (c == ',') { _t.Add(new(T.Comma, ",", p)); i++; continue; }
            if (c is '=' or '<' or '>' or '!' or ':' or '~' or '&' or '|')
            {
                var two = i + 1 < _src.Length ? _src.Substring(i, 2) : "";
                var op = two is ">=" or "<=" or "!=" or "<>" or "==" or "&&" or "||" ? two : c.ToString();
                i += op.Length;
                _t.Add(new(T.Op, op switch { "==" or ":" => "=", "<>" => "!=", _ => op }, p));
                continue;
            }

            while (i < _src.Length && !char.IsWhiteSpace(_src[i]) && _src[i] is not ('(' or ')' or '"' or ',' or '=' or '<' or '>' or '!' or '~' or '&' or '|'))
            {
                // alan:değer ayrımı; http://… ve 10:42 gibi metinler bölünmez
                if (_src[i] == ':' && FieldName().IsMatch(_src[p..i]) && i + 1 < _src.Length && _src[i + 1] != '/' && !char.IsWhiteSpace(_src[i + 1]) && !(char.IsUpper(_src[p]) && _src[i + 1] == ':')) break;
                i++;
            }

            if (i == p) i++;
            _t.Add(new(T.Word, _src[p..i], p));
        }

        _t.Add(new(T.End, "end of query", _src.Length));
    }

    private bool Is(string word) => Cur.Type == T.Word && Cur.Text.Equals(word, StringComparison.OrdinalIgnoreCase);

    private string Or()
    {
        if (++_depth > 50) throw new QuerySyntaxException("query is nested too deeply", Cur.Pos);
        var a = And();
        while (Is("or") || Cur is { Type: T.Op, Text: "||" or "|" }) { _i++; a = $"({a} OR {And()})"; }
        _depth--;
        return a;
    }

    private string And()
    {
        var a = Not();
        while (true)
        {
            if (Is("and") || Cur is { Type: T.Op, Text: "&&" or "&" }) { _i++; a = $"({a} AND {Not()})"; continue; }
            if (Cur.Type is T.End or T.R or T.Comma || Is("or") || Cur is { Type: T.Op, Text: "||" or "|" }) return a;
            a = $"({a} AND {Not()})"; // yan yana yazılan kelimeler "ve" sayılır
        }
    }

    private string Not()
    {
        if ((Is("not") && _t[_i + 1].Type is not (T.End or T.Op)) || Cur is { Type: T.Op, Text: "!" }) { _i++; return $"(NOT {Not()})"; }
        return Primary();
    }

    private string Primary()
    {
        var t = Cur;
        switch (t.Type)
        {
            case T.L:
                {
                    _i++;
                    var e = Or();
                    if (Cur.Type != T.R) throw new QuerySyntaxException("missing closing parenthesis", t.Pos);
                    _i++;
                    return e;
                }
            case T.Str: _i++; return Cur.Type == T.Op && IsCompare(Cur.Text) ? Compare(t.Text, t.Pos) : TextMatch(t.Text);
            case T.Word:
                _i++;
                if (t.Text.Equals("has", StringComparison.OrdinalIgnoreCase) && Cur.Type == T.L) return Has();
                if (Cur.Type == T.Op && IsCompare(Cur.Text) || ((Is("like") || Is("in") || Is("not")) && FieldName().IsMatch(t.Text) && IsWordOperator())) return Compare(t.Text, t.Pos);
                return t.Text.Contains('*') ? Wildcard(t.Text) : TextMatch(t.Text);
            default: throw new QuerySyntaxException(t.Type == T.End ? "query ends unexpectedly" : $"unexpected '{t.Text}'", t.Pos);
        }
    }

    /// <summary>"like" ve "in" ancak ardından değer geliyorsa işleçtir; "payment in progress" düz metindir.</summary>
    private bool IsWordOperator()
    {
        var k = Is("not") ? _i + 1 : _i;
        var w = _t[k];
        if (w.Type != T.Word) return false;
        var next = _t[Math.Min(k + 1, _t.Count - 1)].Type;
        return (w.Text.Equals("in", StringComparison.OrdinalIgnoreCase) && next == T.L) || (w.Text.Equals("like", StringComparison.OrdinalIgnoreCase) && next == T.Str);
    }

    private static bool IsCompare(string op) => op is "=" or "!=" or ">" or ">=" or "<" or "<=" or "~";

    private string P(object value, string type) { var n = "q" + _args.Count; _args[n] = value; return $"{{{n}:{type}}}"; }

    private string Has()
    {
        _i++;
        var f = Cur;
        if (f.Type is not (T.Word or T.Str)) throw new QuerySyntaxException("has() needs a field name", f.Pos);
        _i++;
        if (Cur.Type != T.R) throw new QuerySyntaxException("missing closing parenthesis", f.Pos);
        _i++;
        if (!Fields.TryGetValue(f.Text, out var col)) { _summary = false; return $"mapContains(attrs, {P(f.Text, "String")})"; }
        if (!Summary.Contains(col)) _summary = false;
        return col == "duration_ms" ? "NOT isNaN(duration_ms)" : Numeric.Contains(col) ? $"{col} != 0" : $"{col} != ''";
    }

    private string Compare(string name, int pos)
    {
        if (!FieldName().IsMatch(name)) throw new QuerySyntaxException($"'{name}' is not a field name", pos);
        var negate = false;
        if (Is("not")) { negate = true; _i++; }
        var op = Cur.Text.ToLowerInvariant();
        _i++;
        var known = Fields.TryGetValue(name, out var col);
        if (!known || !Summary.Contains(col!)) _summary = false;
        string sql;
        if (op == "in")
        {
            _i++;
            var vals = new List<string>();
            while (Cur.Type is T.Word or T.Str) { vals.Add(Cur.Text); _i++; if (Cur.Type == T.Comma) _i++; else break; }
            if (Cur.Type != T.R || vals.Count == 0) throw new QuerySyntaxException("expected a list like (a, b)", Cur.Pos);
            _i++;
            sql = "(" + string.Join(" OR ", vals.Select(v => One(name, known ? col : null, "=", v, pos))) + ")";
        }
        else
        {
            if (Cur.Type is not (T.Word or T.Str)) throw new QuerySyntaxException($"expected a value after '{op}'", Cur.Pos);
            var v = Cur.Text;
            _i++;
            sql = One(name, known ? col : null, op, v, pos);
        }

        return negate ? $"(NOT {sql})" : sql;
    }

    private string One(string name, string? col, string op, string v, int pos)
    {
        if (op is "=" or "!=" && v.Contains('*') && !Numeric.Contains(col ?? "")) { var like = Like(Expr(name, col), v.Replace("%", "\\%").Replace("_", "\\_").Replace('*', '%')); return op == "=" ? like : $"(NOT {like})"; }
        if (op is "like" or "~") return Like(Expr(name, col), op == "~" ? "%" + v.Replace("%", "\\%").Replace("_", "\\_") + "%" : v);
        if (col == "level")
        {
            var lv = Ingest.LogEvent.NormalizeLevel(v);
            if (op is "=" or "!=") return $"level {op} {P(lv, "String")}";
            var i = Array.IndexOf(Levels, lv);
            var set = Levels.Where((_, k) => op switch { ">" => k > i, ">=" => k >= i, "<" => k < i, _ => k <= i });
            return $"level IN {P(set.ToList(), "Array(String)")}";
        }

        if (col is not null && Numeric.Contains(col))
        {
            if (col is "pattern_id" or "id" ? !ulong.TryParse(v, out _) : !double.TryParse(v, CultureInfo.InvariantCulture, out _)) throw new QuerySyntaxException($"'{name}' needs a number", pos);
            return $"{col} {op} {P(v, col is "pattern_id" or "id" ? "UInt64" : "Float64")}";
        }

        if (op is "=" or "!=")
        {
            if (col == "project") v = Access.Project.Stored(v);
            if (col is not null) return $"{col} {op} {P(v, "String")}";
            var eq = $"attrs[{P(name, "String")}] = {P(v, "String")}";
            if (_logs)
            {
                // indeksle eleme
                var (words, numbers) = Split(Tokens(v));
                if (words.Count > 0) eq = $"hasAllTokens(mapValues(attrs), {P(words, "Array(String)")}) AND {eq}";
                if (numbers.Count > 0) eq = Hint(numbers) + eq;
                eq = $"({eq})";
            }

            return op == "=" ? eq : $"(NOT {eq})";
        }

        var x = Expr(name, col);
        return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? $"ifNull(toFloat64OrNull({x}) {op} {P(n, "Float64")}, 0)" : $"({x} != '' AND {x} {op} {P(v, "String")})";
    }

    private string Expr(string name, string? col) => col ?? $"attrs[{P(name, "String")}]";
    private string Like(string x, string pattern) => $"{x} ILIKE {P(pattern, "String")}";
    private string Wildcard(string w) { _summary = false; var p = P("%" + w.Replace("%", "\\%").Replace("_", "\\_").Replace('*', '%') + "%", "String"); return $"(message ILIKE {p} OR exception ILIKE {p})"; }

    /// <summary>Kelime araması indeksi kullanır; birden çok kelimeli tırnaklı metin ayrıca sırayla doğrulanır.</summary>
    private string TextMatch(string text)
    {
        _summary = false;
        var tokens = Tokens(text);
        if (tokens.Count == 0) { var lit = P(text, "String"); return $"(position(message, {lit}) > 0 OR position(exception, {lit}) > 0)"; }
        var (words, numbers) = Split(tokens);
        List<string> message = [], exception = [], attrs = [];
        if (words.Count > 0)
        {
            var lower = P(words.Select(t => t.ToLowerInvariant()).ToList(), "Array(String)");
            message.Add($"hasAllTokens(message, {lower})"); exception.Add($"hasAllTokens(exception, {lower})"); attrs.Add($"hasAllTokens(mapValues(attrs), {P(words, "Array(String)")})");
        }

        if (tokens.Count == 1 && tokens[0].Length == text.Length)
        {
            // Rakamlı kelime metin dizininde yoktur; hasAllTokens onu dizinde arar ve hiç bulamazdı
            if (numbers.Count > 0) { var one = P(numbers[0], "String"); message.Add($"hasTokenCaseInsensitive(message, {one})"); exception.Add($"hasTokenCaseInsensitive(exception, {one})"); attrs.Add($"arrayExists(x -> hasToken(x, {one}), mapValues(attrs))"); }
        }
        else
        {
            var phrase = P(text, "String");
            message.Add($"positionCaseInsensitiveUTF8(message, {phrase}) > 0"); exception.Add($"positionCaseInsensitiveUTF8(exception, {phrase}) > 0"); attrs.Add($"arrayExists(x -> position(x, {phrase}) > 0, mapValues(attrs))");
            // Sıra tutsa da baştaki ve sondaki sayı tam kelime olmalıdır: "retry 1", "retry 12" değildir
            foreach (var n in numbers.Distinct().Take(20)) { var one = P(n, "String"); message.Add($"hasTokenCaseInsensitive(message, {one})"); exception.Add($"hasTokenCaseInsensitive(exception, {one})"); attrs.Add($"arrayExists(x -> hasToken(x, {one}), mapValues(attrs))"); }
        }

        string All(List<string> l) => "(" + string.Join(" AND ", l) + ")";
        return $"({(_logs && numbers.Count > 0 ? Hint(numbers) : "")}({All(message)} OR {All(exception)} OR {All(attrs)}))";
    }

    private static (List<string> Words, List<string> Numbers) Split(List<string> tokens) => (tokens.FindAll(t => !t.Any(char.IsAsciiDigit)), tokens.FindAll(t => t.Any(char.IsAsciiDigit)));
    /// <summary>Rakamlı kelimelerin dizinine bakar; satırı kendisi elemez, asıl denetim yanındadır.</summary>
    private string Hint(List<string> numbers) => $"indexHint(hasAll({Storage.Schema.Numbers}, {P(numbers.Select(t => string.Concat(t.Select(c => char.IsAsciiLetterUpper(c) ? (char)(c | 32) : c))).ToList(), "Array(String)")})) AND ";

    /// <summary>ClickHouse splitByNonAlpha ile aynı kural: ASCII harf/rakam dışındaki ASCII karakterler ayırır, ASCII dışı harfler kelimede kalır.</summary>
    internal static List<string> Tokens(string s)
    {
        var l = new List<string>();
        var start = -1;
        for (var i = 0; i <= s.Length; i++)
        {
            var word = i < s.Length && (char.IsAsciiLetterOrDigit(s[i]) || s[i] >= 0x80);
            if (word && start < 0) start = i;
            else if (!word && start >= 0) { l.Add(s[start..i]); start = -1; }
        }

        return l.Distinct().Take(32).ToList();
    }
}
