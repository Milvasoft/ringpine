using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LogServer.Prom;

/// <summary>PromQL ifadesi okunamadı ya da çalıştırılamaz. İleti kullanıcıya gösterilir.</summary>
public sealed class PromException(string message) : ArgumentException(message);

public enum PromType { Scalar, Vector, Matrix, String }

public abstract record Node(PromType Type);
public sealed record Num(double Value) : Node(PromType.Scalar);
public sealed record Str(string Value) : Node(PromType.String);
public sealed record Neg(Node Of) : Node(Of.Type);
public sealed record Matcher(string Name, string Op, string Value)
{
    private readonly Regex? _re = Op is "=~" or "!~" ? Pattern(Value) : null;
    // Prometheus deseni bütün değere uygular. Geri izlemesiz motor, kötü yazılmış desenle sunucuyu kilitletmez
    private static Regex Pattern(string v) { try { return new("^(?:" + v + ")$", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | RegexOptions.Singleline); } catch (Exception e) when (e is ArgumentException or NotSupportedException) { throw new PromException($"invalid regular expression \"{v}\""); } }
    public bool Is(string v) => Op switch { "=" => v == Value, "!=" => v != Value, "=~" => _re!.IsMatch(v), _ => !_re!.IsMatch(v) };
}

/// <summary>Seçici. Range 0 ise anlık. At: sabitlenen zaman (ms); Edge: "start" ya da "end".</summary>
public sealed record Select(string Name, Matcher[] Matchers, long Range, long Offset, long? At, string? Edge) : Node(Range > 0 ? PromType.Matrix : PromType.Vector)
{
    /// <summary>Yürütme başında dolar.</summary>
    internal List<Series> Data = [];
    /// <summary>Ölçümler veritabanında bu uzunluktaki dilimlere toplandıysa sıfırdan büyüktür; o zaman her değer bir dilimin sonucudur.</summary>
    internal long Slice;
}
/// <summary>Alt sorgu: <c>ifade[1h:5m]</c>. Step 0 ise varsayılan adım.</summary>
public sealed record Sub(Node Of, long Range, long Step, long Offset, long? At, string? Edge) : Node(PromType.Matrix);
public sealed record Call(string Name, Node[] Args, PromType Returns) : Node(Returns);
public sealed record Agg(string Op, Node Of, Node? Param, string[] Labels, bool Without) : Node(PromType.Vector);
public sealed record Bin(string Op, Node L, Node R, bool Bool, bool On, string[] Labels, string Group, string[] Include) : Node(L.Type == PromType.Scalar && R.Type == PromType.Scalar ? PromType.Scalar : PromType.Vector);

/// <summary>PromQL ayrıştırıcısı. Desteklenmeyen: yerel histogramlar.</summary>
public sealed class PromParser
{
    private static readonly string[] Aggregates = ["sum", "avg", "min", "max", "count", "group", "stddev", "stdvar", "topk", "bottomk", "quantile", "count_values"];
    private static readonly HashSet<string> Words = ["bool", "on", "ignoring", "group_left", "group_right", "by", "without", "offset", "and", "or", "unless", "atan2"];

    // v: anlık vektör, m: aralık, s: sayı, t: metin; ? isteğe bağlı, * tekrar
    private static readonly Dictionary<string, (string Args, PromType Returns)> Functions = Build();
    private static Dictionary<string, (string, PromType)> Build()
    {
        var f = new Dictionary<string, (string, PromType)>(StringComparer.Ordinal);
        foreach (var n in "abs ceil floor exp ln log2 log10 sqrt sgn sort sort_desc timestamp absent acos acosh asin asinh atan atanh cos cosh sin sinh tan tanh deg rad".Split(' ')) f[n] = ("v", PromType.Vector);
        foreach (var n in "rate irate increase increase_exact delta idelta deriv changes resets avg_over_time min_over_time max_over_time sum_over_time count_over_time last_over_time first_over_time stddev_over_time stdvar_over_time present_over_time absent_over_time mad_over_time".Split(' ')) f[n] = ("m", PromType.Vector);
        foreach (var n in "minute hour day_of_week day_of_month day_of_year days_in_month month year".Split(' ')) f[n] = ("v?", PromType.Vector);
        f["round"] = ("vs?", PromType.Vector); f["clamp"] = ("vss", PromType.Vector); f["clamp_min"] = f["clamp_max"] = ("vs", PromType.Vector);
        f["predict_linear"] = ("ms", PromType.Vector); f["quantile_over_time"] = ("sm", PromType.Vector); f["histogram_quantile"] = ("sv", PromType.Vector);
        f["label_replace"] = ("vtttt", PromType.Vector); f["label_join"] = ("vttt*", PromType.Vector); f["sort_by_label"] = f["sort_by_label_desc"] = ("vt*", PromType.Vector);
        f["scalar"] = ("v", PromType.Scalar); f["vector"] = ("s", PromType.Vector); f["time"] = f["pi"] = ("", PromType.Scalar);
        return f;
    }

    private enum K { End, Id, Num, Str, Dur, Op }
    private readonly record struct Token(K Kind, string Text, int At);
    private readonly string _s;
    private readonly List<Token> _t = [];
    private int _i, _depth;

    private PromParser(string s) { _s = s; Scan(); }

    public static Node Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new PromException("the query is empty");
        if (text.Length > 10_000) throw new PromException("the query is too long");
        var p = new PromParser(text);
        var n = p.Expr(0);
        if (p.Now.Kind != K.End) throw p.Fail($"unexpected \"{p.Now.Text}\"");
        return n;
    }

    /// <summary>series, labels ve değer uçlarındaki match[] yalnızca seçici olabilir.</summary>
    public static Select Only(string text) => Parse(text) is Select { Range: 0, Offset: 0, At: null, Edge: null } s ? s : throw new PromException("match[] must be a series selector");

    private Token Now => _t[_i];
    private PromException Fail(string why) => new($"parse error at char {Now.At + 1}: {why}");

    private void Scan()
    {
        var i = 0;
        var brackets = 0;
        while (i < _s.Length)
        {
            var c = _s[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '#') { while (i < _s.Length && _s[i] != '\n') i++; continue; }
            var at = i;
            if (c is '"' or '\'' or '`') { _t.Add(new(K.Str, Text(ref i), at)); continue; }
            if (char.IsAsciiDigit(c) || c == '.' && i + 1 < _s.Length && char.IsAsciiDigit(_s[i + 1]))
            {
                if (c == '0' && i + 1 < _s.Length && _s[i + 1] is 'x' or 'X') { i += 2; while (i < _s.Length && char.IsAsciiHexDigit(_s[i])) i++; _t.Add(new(K.Num, _s[at..i], at)); continue; }
                while (i < _s.Length && (char.IsAsciiDigit(_s[i]) || _s[i] == '.')) i++;
                if (i < _s.Length && "smhdwy".Contains(_s[i]))
                {
                    while (i < _s.Length && char.IsAsciiLetterOrDigit(_s[i])) i++;
                    _t.Add(new(K.Dur, _s[at..i], at));
                    continue;
                }
                if (i < _s.Length && _s[i] is 'e' or 'E') { i++; if (i < _s.Length && _s[i] is '+' or '-') i++; while (i < _s.Length && char.IsAsciiDigit(_s[i])) i++; }
                _t.Add(new(K.Num, _s[at..i], at));
                continue;
            }
            // Köşeli ayraç içindeki ":" alt sorgunun ayracıdır, ad değildir
            if (char.IsAsciiLetter(c) || c == '_' || c == ':' && brackets == 0) { while (i < _s.Length && (char.IsAsciiLetterOrDigit(_s[i]) || _s[i] == '_' || _s[i] == ':' && brackets == 0)) i++; _t.Add(new(K.Id, _s[at..i], at)); continue; }
            var two = i + 1 < _s.Length ? _s.Substring(i, 2) : "";
            if (two is "==" or "!=" or ">=" or "<=" or "=~" or "!~") { i += 2; _t.Add(new(K.Op, two, at)); continue; }
            if (!"+-*/%^()[]{},=<>@:".Contains(c)) throw new PromException($"parse error at char {i + 1}: unexpected character '{c}'");
            if (c == '[') brackets++; else if (c == ']') brackets--;
            i++;
            _t.Add(new(K.Op, c.ToString(), at));
        }
        _t.Add(new(K.End, "end of query", _s.Length));
    }

    private string Text(ref int i)
    {
        var from = i;
        var q = _s[i++];
        var sb = new StringBuilder();
        while (true)
        {
            if (i >= _s.Length) throw new PromException($"parse error at char {from + 1}: the text is not closed");
            var c = _s[i++];
            if (c == q) return sb.ToString();
            if (c != '\\' || q == '`') { sb.Append(c); continue; }
            if (i >= _s.Length) continue;
            c = _s[i++];
            if (c is 'x' or 'u')
            {
                var n = c == 'x' ? 2 : 4;
                if (i + n > _s.Length || !int.TryParse(_s.AsSpan(i, n), NumberStyles.HexNumber, null, out var code)) throw new PromException($"parse error at char {i}: invalid escape");
                sb.Append((char)code); i += n;
            }
            else sb.Append(c switch { 'n' => '\n', 't' => '\t', 'r' => '\r', '\\' or '"' or '\'' => c, _ => throw new PromException($"parse error at char {i}: unknown escape \\{c}") });
        }
    }

    private bool Take(string text) { if (Now.Kind is K.Op or K.Id && Now.Text == text) { _i++; return true; } return false; }
    private bool Word(string w) { if (Now.Kind == K.Id && Now.Text.Equals(w, StringComparison.OrdinalIgnoreCase)) { _i++; return true; } return false; }
    private void Need(string text) { if (!Take(text)) throw Fail($"expected \"{text}\" but found \"{Now.Text}\""); }

    private static int Rank(string op) => op switch { "or" => 1, "and" or "unless" => 2, "==" or "!=" or ">" or "<" or ">=" or "<=" => 3, "+" or "-" => 4, "*" or "/" or "%" or "atan2" => 5, "^" => 6, _ => 0 };

    private Node Expr(int min)
    {
        if (++_depth > 200) throw new PromException("the query is nested too deeply");
        var left = Unary();
        while (true)
        {
            var op = Now.Kind is K.Op or K.Id ? Now.Kind == K.Id ? Now.Text.ToLowerInvariant() : Now.Text : "";
            var rank = Rank(op);
            if (rank == 0 || rank <= min) break;
            _i++;
            bool isBool = false, on = false;
            string[] labels = [], include = [];
            var group = "";
            if (Word("bool")) { if (rank != 3) throw Fail("bool belongs to a comparison"); isBool = true; }
            if (Word("on")) { on = true; labels = Names(); } else if (Word("ignoring")) labels = Names();
            if (Word("group_left")) group = "left"; else if (Word("group_right")) group = "right";
            if (group.Length > 0) { if (rank <= 2) throw Fail("grouping is not possible with and, or, unless"); if (Now.Text == "(" ) include = Names(); }
            var right = Expr(op == "^" ? rank - 1 : rank); // üs alma sağdan bağlanır
            if (left.Type is PromType.Matrix or PromType.String || right.Type is PromType.Matrix or PromType.String) throw Fail($"\"{op}\" needs numbers or instant vectors");
            var numbers = left.Type == PromType.Scalar && right.Type == PromType.Scalar;
            if (rank <= 2 && (left.Type == PromType.Scalar || right.Type == PromType.Scalar)) throw Fail($"\"{op}\" needs two instant vectors");
            if (numbers && rank == 3 && !isBool) throw Fail("a comparison of two numbers needs bool");
            left = new Bin(op, left, right, isBool, on, labels, group, include);
        }
        _depth--;
        return left;
    }

    private Node Unary()
    {
        if (Take("-")) { var n = Expr(5); return n is Num x ? new Num(-x.Value) : n.Type is PromType.Scalar or PromType.Vector ? new Neg(n) : throw Fail("only numbers and instant vectors can be negative"); }
        return Take("+") ? Expr(5) : Suffix(Primary());
    }

    private Node Primary()
    {
        var t = Now;
        switch (t.Kind)
        {
            case K.Num: _i++; return new Num(t.Text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Convert.ToInt64(t.Text, 16) : double.TryParse(t.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : throw Fail("invalid number"));
            case K.Dur: _i++; return new Num(Duration(t.Text) / 1000.0);
            case K.Str: _i++; return new Str(t.Text);
            case K.Op when t.Text == "(": { _i++; var n = Expr(0); Need(")"); return n; }
            case K.Op when t.Text == "{": return Selector(null);
            case K.Id: break;
            default: throw Fail($"unexpected \"{t.Text}\"");
        }

        _i++;
        var lower = t.Text.ToLowerInvariant();
        if (lower is "inf" or "nan" && Now.Text != "(") return new Num(lower == "nan" ? double.NaN : double.PositiveInfinity);
        if (Aggregates.Contains(lower) && (Now.Text == "(" || Now.Kind == K.Id && Now.Text.ToLowerInvariant() is "by" or "without")) return Aggregate(lower);
        if (Now.Kind == K.Op && Now.Text == "(")
        {
            if (!Functions.TryGetValue(t.Text, out var f)) throw new PromException($"parse error at char {t.At + 1}: unknown function \"{t.Text}\"");
            var args = Args();
            Check(t.Text, f.Args, args);
            return new Call(t.Text, args, f.Returns);
        }
        if (Words.Contains(lower)) throw new PromException($"parse error at char {t.At + 1}: unexpected \"{t.Text}\"");
        return Selector(t.Text);
    }

    private Node[] Args()
    {
        Need("(");
        var l = new List<Node>();
        while (!Take(")")) { l.Add(Expr(0)); if (!Take(",") && Now.Text != ")") throw Fail($"expected \",\" or \")\" but found \"{Now.Text}\""); }
        return [.. l];
    }

    private void Check(string name, string spec, Node[] args)
    {
        var kinds = new List<PromType>();
        var need = 0;
        bool repeat = false;
        foreach (var c in spec)
            if (c == '?') need--; else if (c == '*') { repeat = true; need--; } else { kinds.Add(c switch { 'v' => PromType.Vector, 'm' => PromType.Matrix, 's' => PromType.Scalar, _ => PromType.String }); need++; }
        if (args.Length < need || args.Length > kinds.Count && !repeat) throw Fail($"wrong number of arguments for {name}()");
        for (var i = 0; i < args.Length; i++)
        {
            var want = kinds[Math.Min(i, kinds.Count - 1)];
            if (args[i].Type != want) throw Fail($"argument {i + 1} of {name}() must be {want switch { PromType.Matrix => "a range, like metric[5m]", PromType.Vector => "an instant vector", PromType.Scalar => "a number", _ => "a text" }}");
        }
    }

    private Agg Aggregate(string op)
    {
        string[]? labels = null;
        var without = false;
        void Clause() { if (Word("by")) labels = Names(); else if (Word("without")) { without = true; labels = Names(); } }
        Clause();
        var a = Args();
        if (labels is null) Clause();
        var param = op is "topk" or "bottomk" or "quantile" or "count_values";
        if (a.Length != (param ? 2 : 1)) throw Fail($"wrong number of arguments for {op}()");
        if (a[^1].Type != PromType.Vector) throw Fail($"{op}() needs an instant vector");
        if (param && a[0].Type != (op == "count_values" ? PromType.String : PromType.Scalar)) throw Fail($"wrong first argument for {op}()");
        return new(op, a[^1], param ? a[0] : null, labels ?? [], without);
    }

    private string[] Names()
    {
        Need("(");
        var l = new List<string>();
        while (!Take(")")) { if (Now.Kind is not (K.Id or K.Str)) throw Fail("expected a label name"); l.Add(_t[_i++].Text); if (!Take(",") && Now.Text != ")") throw Fail("expected \",\" or \")\""); }
        return [.. l.Distinct()];
    }

    private Select Selector(string? name)
    {
        var m = new List<Matcher>();
        if (Now.Kind == K.Op && Take("{"))
            while (!Take("}"))
            {
                var label = Now;
                if (label.Kind is not (K.Id or K.Str)) throw Fail("expected a label name");
                _i++;
                if (label.Kind == K.Str && Now.Text is "," or "}") { if (name is not null) throw Fail("the metric name is given twice"); name = label.Text; Take(","); continue; }
                var op = Now.Text;
                if (op is not ("=" or "!=" or "=~" or "!~")) throw Fail("expected =, !=, =~ or !~");
                _i++;
                if (Now.Kind != K.Str) throw Fail("a label value is written in quotes");
                m.Add(new(label.Text, op, _t[_i++].Text));
                if (!Take(",") && Now.Text != "}") throw Fail("expected \",\" or \"}\"");
            }
        if (name is null && m.Find(x => x is { Name: "__name__", Op: "=" }) is { } n) { name = n.Value; m.Remove(n); }
        // Prometheus gibi: her seriye uyan boş seçici reddedilir
        if (string.IsNullOrEmpty(name) && m.TrueForAll(x => x.Is(""))) throw Fail("a selector needs a name or at least one label that is not empty");
        return new(name ?? "", [.. m], 0, 0, null, null);
    }

    private Node Suffix(Node n)
    {
        while (Now.Kind is K.Op or K.Id)
        {
            if (Now.Kind == K.Op && Take("["))
            {
                var range = Span();
                if (Take(":"))
                {
                    var step = Now.Text == "]" ? 0 : Span();
                    Need("]");
                    if (n.Type is not (PromType.Vector or PromType.Scalar)) throw Fail("a subquery needs an instant vector");
                    n = new Sub(n, range, step, 0, null, null);
                }
                else { Need("]"); n = n is Select { Range: 0, Offset: 0, At: null, Edge: null } s ? new Select(s.Name, s.Matchers, range, 0, null, null) : throw Fail("a range belongs directly after a selector"); }
                if (range <= 0) throw Fail("the range must be longer than zero");
            }
            else if (Word("offset"))
            {
                var back = Take("-");
                var o = Span();
                if (back) o = -o;
                n = n switch { Select s => s with { Offset = o }, Sub s => s with { Offset = o }, _ => throw Fail("offset belongs after a selector") };
            }
            else if (Now.Kind == K.Op && Take("@"))
            {
                long? at = null;
                string? edge = null;
                if (Now.Kind == K.Id && Now.Text is "start" or "end") { edge = _t[_i++].Text; Need("("); Need(")"); }
                else { var minus = Take("-"); if (Now.Kind != K.Num) throw Fail("@ needs a time in seconds"); at = (long)(double.Parse(_t[_i++].Text, CultureInfo.InvariantCulture) * (minus ? -1000 : 1000)); }
                n = n switch { Select s => s with { At = at, Edge = edge }, Sub s => s with { At = at, Edge = edge }, _ => throw Fail("@ belongs after a selector") };
            }
            else break;
        }
        return n;
    }

    private long Span()
    {
        if (Now.Kind == K.Dur) return Duration(_t[_i++].Text);
        if (Now.Kind == K.Num) return (long)(double.Parse(_t[_i++].Text, CultureInfo.InvariantCulture) * 1000);
        throw Fail("expected a duration such as 5m");
    }

    /// <summary>"1h30m" gibi süreyi milisaniyeye çevirir.</summary>
    public static long Duration(string s)
    {
        if (!Regex.IsMatch(s, @"^(\d+(ms|s|m|h|d|w|y))+$")) throw new PromException($"\"{s}\" is not a duration such as 5m or 1h30m");
        double ms = 0;
        foreach (Match m in Regex.Matches(s, @"(\d+)(ms|s|m|h|d|w|y)"))
            ms += double.Parse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture) * m.Groups[2].Value switch { "ms" => 1, "s" => 1000, "m" => 60_000, "h" => 3_600_000, "d" => 86_400_000, "w" => 604_800_000, _ => 31_536_000_000 };
        return ms <= 3.2e12 ? (long)ms : throw new PromException($"\"{s}\" is too long");
    }
}
