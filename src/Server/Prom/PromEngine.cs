using System.Globalization;
using System.Text.RegularExpressions;

namespace LogServer.Prom;

/// <summary>Bir serinin etiketleri; ada göre sıralı. Ad, "__name__" etiketidir.</summary>
public sealed class Labels : IEquatable<Labels>
{
    public static readonly Labels None = new([]);
    public KeyValuePair<string, string>[] All { get; }
    private readonly int _hash;

    public Labels(IEnumerable<KeyValuePair<string, string>> all)
    {
        // Boş etiket, olmayan etiketle aynıdır
        All = [.. all.Where(l => l.Value.Length > 0).OrderBy(l => l.Key, StringComparer.Ordinal)];
        var h = new HashCode();
        foreach (var (k, v) in All) { h.Add(k, StringComparer.Ordinal); h.Add(v, StringComparer.Ordinal); }
        _hash = h.ToHashCode();
    }

    public string this[string name] { get { foreach (var l in All) if (l.Key == name) return l.Value; return ""; } }
    public Labels Keep(string[] names) => new(All.Where(l => names.Contains(l.Key)));
    public Labels Drop(string[] names) => new(All.Where(l => l.Key != "__name__" && !names.Contains(l.Key)));
    public Labels Unnamed => All.Length > 0 && Array.Exists(All, l => l.Key == "__name__") ? new(All.Where(l => l.Key != "__name__")) : this;
    public Labels With(string name, string value) => new(All.Where(l => l.Key != name).Append(new(name, value)));
    public bool Equals(Labels? o)
    {
        if (o is null || o._hash != _hash || o.All.Length != All.Length) return false;
        for (var i = 0; i < All.Length; i++) if (All[i].Key != o.All[i].Key || All[i].Value != o.All[i].Value) return false;
        return true;
    }
    public override bool Equals(object? o) => Equals(o as Labels);
    public override int GetHashCode() => _hash;
    public override string ToString() => this["__name__"] + "{" + string.Join(", ", All.Where(l => l.Key != "__name__").Select(l => $"{l.Key}=\"{l.Value}\"")) + "}";
}

/// <summary>Zamana göre sıralı ölçümler. T milisaniyedir.</summary>
public sealed record Series(Labels Labels, long[] T, double[] V)
{
    /// <summary>Veritabanında toplanmışsa her değerin arkasındaki ölçüm sayısı.</summary>
    internal double[]? N;
}
public readonly record struct Sample(Labels Labels, double V);

/// <summary>PromQL ifadesini bellekteki seriler üzerinde hesaplar. Sonuçlar Prometheus 3 ile aynı kuralları izler.</summary>
public sealed class PromEngine(long start, long end, long step, long lookback, CancellationToken ct)
{
    public const int MaxPoints = 11_000, MaxSeries = 20_000;
    private readonly long _start = start, _end = end, _step = step, _lookback = lookback;
    private readonly CancellationToken _ct = ct;
    private readonly Dictionary<Labels, Labels> _unnamed = [];
    private long _work;

    // ---- hangi zaman aralığı okunmalı

    /// <summary>İfadedeki her seçici için okunacak aralık (başı hariç, sonu dahil).</summary>
    public IEnumerable<(Select Of, long From, long To)> Needs(Node n) => Needs(n, _start, _end);

    private IEnumerable<(Select, long, long)> Needs(Node n, long from, long to)
    {
        switch (n)
        {
            case Select s:
                if (Fixed(s.At, s.Edge) is { } at) from = to = at;
                return [(s, from - s.Offset - (s.Range > 0 ? s.Range : _lookback), to - s.Offset)];
            case Sub s:
                if (Fixed(s.At, s.Edge) is { } pin) from = to = pin;
                return Needs(s.Of, from - s.Offset - s.Range, to - s.Offset);
            case Neg x: return Needs(x.Of, from, to);
            case Call { Name: "increase_exact" } c: return Needs(c.Args[0], from, to).Select(x => (x.Item1, x.Item2 - Before, x.Item3));
            case Call c: return c.Args.SelectMany(a => Needs(a, from, to));
            case Agg a: return a.Param is null ? Needs(a.Of, from, to) : Needs(a.Of, from, to).Concat(Needs(a.Param, from, to));
            case Bin b: return Needs(b.L, from, to).Concat(Needs(b.R, from, to));
            default: return [];
        }
    }

    /// <summary>increase_exact, pencereden önceki son ölçümü en çok bu kadar geride arar.</summary>
    private const long Before = 3_600_000;

    private long? Fixed(long? at, string? edge) => at ?? edge switch { "start" => _start, "end" => _end, _ => null };

    // ---- değerlendirme

    public double Scalar(Node n, long t) => n switch
    {
        Num x => x.Value,
        Neg x => -Scalar(x.Of, t),
        Bin b => Math2(b.Op, Scalar(b.L, t), Scalar(b.R, t)),
        Call { Name: "time" } => t / 1000.0,
        Call { Name: "pi" } => Math.PI,
        Call { Name: "scalar" } c => Vector(c.Args[0], t) is [var only] ? only.V : double.NaN,
        _ => throw new PromException("a number is needed here"),
    };

    public List<Sample> Vector(Node n, long t)
    {
        _ct.ThrowIfCancellationRequested();
        switch (n)
        {
            case Select s: return Instant(s, t);
            case Neg x: return [.. Vector(x.Of, t).Select(v => new Sample(Bare(v.Labels), -v.V))];
            case Agg a: return Aggregate(a, t);
            case Bin b: return Binary(b, t);
            case Call c: return Function(c, t);
            default: throw new PromException("an instant vector is needed here");
        }
    }

    private Labels Bare(Labels l) => _unnamed.TryGetValue(l, out var u) ? u : _unnamed[l] = l.Unnamed;

    private void Work(long n) { if ((_work += n) > 400_000_000) throw new PromException("the query reads too many samples; use a shorter time, a longer step or more labels"); }

    private List<Sample> Instant(Select s, long t)
    {
        t = (Fixed(s.At, s.Edge) ?? t) - s.Offset;
        var r = new List<Sample>(s.Data.Count);
        Work(s.Data.Count);
        foreach (var x in s.Data) { var i = Last(x.T, t); if (i >= 0 && x.T[i] > t - _lookback) r.Add(new(x.Labels, x.V[i])); }
        return r;
    }

    /// <summary>t anında ya da öncesindeki son ölçümün yeri; yoksa -1.</summary>
    private static int Last(long[] times, long t) { var i = Array.BinarySearch(times, t); if (i < 0) return ~i - 1; while (i + 1 < times.Length && times[i + 1] == t) i++; return i; }

    private readonly record struct Window(Labels Labels, long[] T, double[] V, int From, int To, double[]? Counts = null) { public int N => To - From + 1; }

    /// <summary>Aralık seçicinin ya da alt sorgunun pencereleri. Pencerenin başı hariç, sonu dahildir.</summary>
    private (List<Window> Of, long From, long To) Windows(Node n, long t)
    {
        if (n is Select s)
        {
            var to = (Fixed(s.At, s.Edge) ?? t) - s.Offset;
            var from = to - s.Range;
            var l = new List<Window>(s.Data.Count);
            foreach (var x in s.Data) { int a = Last(x.T, from) + 1, b = Last(x.T, to); if (b >= a) { l.Add(new(x.Labels, x.T, x.V, a, b, x.N)); Work(b - a + 1); } }
            return (l, from, to);
        }

        var q = (Sub)n;
        var end = (Fixed(q.At, q.Edge) ?? t) - q.Offset;
        var begin = end - q.Range;
        var every = q.Step > 0 ? q.Step : _step > 0 ? _step : 60_000;
        if (q.Range / every > MaxPoints) throw new PromException("the subquery has too many steps");
        var got = new Dictionary<Labels, (List<long> T, List<double> V)>();
        for (var x = (long)Math.Floor((double)begin / every) * every + every; x <= end; x += every)
            foreach (var v in q.Of.Type == PromType.Scalar ? [new Sample(Labels.None, Scalar(q.Of, x))] : Vector(q.Of, x))
            {
                if (!got.TryGetValue(v.Labels, out var p)) got[v.Labels] = p = ([], []);
                p.T.Add(x); p.V.Add(v.V);
            }
        return ([.. got.Select(g => new Window(g.Key, [.. g.Value.T], [.. g.Value.V], 0, g.Value.T.Count - 1))], begin, end);
    }

    // ---- işlevler

    private List<Sample> Function(Call c, long t)
    {
        var a = c.Args;
        List<Sample> Each(Func<double, double> f) => [.. Vector(a[0], t).Select(v => new Sample(Bare(v.Labels), f(v.V)))];
        List<Sample> Date(Func<DateTime, double> f)
        {
            double At(double s) => double.IsFinite(s) && Math.Abs(s) < 2e11 ? f(DateTime.UnixEpoch.AddSeconds(s)) : double.NaN;
            return a.Length == 0 ? [new(Labels.None, At(t / 1000.0))] : Each(At);
        }

        switch (c.Name)
        {
            case "abs": return Each(Math.Abs);
            case "ceil": return Each(Math.Ceiling);
            case "floor": return Each(Math.Floor);
            case "exp": return Each(Math.Exp);
            case "ln": return Each(Math.Log);
            case "log2": return Each(Math.Log2);
            case "log10": return Each(Math.Log10);
            case "sqrt": return Each(Math.Sqrt);
            case "sgn": return Each(v => double.IsNaN(v) ? v : Math.Sign(v));
            case "acos": return Each(Math.Acos);
            case "acosh": return Each(Math.Acosh);
            case "asin": return Each(Math.Asin);
            case "asinh": return Each(Math.Asinh);
            case "atan": return Each(Math.Atan);
            case "atanh": return Each(Math.Atanh);
            case "cos": return Each(Math.Cos);
            case "cosh": return Each(Math.Cosh);
            case "sin": return Each(Math.Sin);
            case "sinh": return Each(Math.Sinh);
            case "tan": return Each(Math.Tan);
            case "tanh": return Each(Math.Tanh);
            case "deg": return Each(v => v * 180 / Math.PI);
            case "rad": return Each(v => v * Math.PI / 180);
            case "round": { var near = a.Length > 1 ? Scalar(a[1], t) : 1; return Each(v => Math.Floor(v / near + 0.5) * near); }
            case "clamp": { double lo = Scalar(a[1], t), hi = Scalar(a[2], t); return lo > hi ? [] : Each(v => Math.Max(lo, Math.Min(hi, v))); }
            case "clamp_min": { var lo = Scalar(a[1], t); return Each(v => Math.Max(lo, v)); }
            case "clamp_max": { var hi = Scalar(a[1], t); return Each(v => Math.Min(hi, v)); }
            case "minute": return Date(d => d.Minute);
            case "hour": return Date(d => d.Hour);
            case "day_of_week": return Date(d => (int)d.DayOfWeek);
            case "day_of_month": return Date(d => d.Day);
            case "day_of_year": return Date(d => d.DayOfYear);
            case "days_in_month": return Date(d => DateTime.DaysInMonth(d.Year, d.Month));
            case "month": return Date(d => d.Month);
            case "year": return Date(d => d.Year);
            case "vector": return [new(Labels.None, Scalar(a[0], t))];
            case "sort": return [.. Vector(a[0], t).OrderBy(v => double.IsNaN(v.V)).ThenBy(v => v.V)];
            case "sort_desc": return [.. Vector(a[0], t).OrderBy(v => double.IsNaN(v.V)).ThenByDescending(v => v.V)];
            case "sort_by_label" or "sort_by_label_desc":
            {
                var names = a.Skip(1).Select(x => ((Str)x).Value).ToArray();
                var by = Comparer<Sample>.Create((x, y) => { foreach (var n in names) { var d = string.CompareOrdinal(x.Labels[n], y.Labels[n]); if (d != 0) return d; } return 0; });
                var v = Vector(a[0], t);
                return [.. c.Name == "sort_by_label" ? v.Order(by) : v.OrderDescending(by)];
            }
            case "timestamp":
                if (a[0] is not Select s) return [.. Vector(a[0], t).Select(v => new Sample(Bare(v.Labels), t / 1000.0))];
                var at = (Fixed(s.At, s.Edge) ?? t) - s.Offset;
                return [.. s.Data.Select(x => (x, i: Last(x.T, at))).Where(x => x.i >= 0 && x.x.T[x.i] > at - _lookback).Select(x => new Sample(Bare(x.x.Labels), x.x.T[x.i] / 1000.0))];
            case "absent": return Vector(a[0], t).Count > 0 ? [] : [new(Absent(a[0]), 1)];
            case "absent_over_time": return Windows(a[0], t).Of.Count > 0 ? [] : [new(Absent(a[0]), 1)];
            case "histogram_quantile": return Histogram(Scalar(a[0], t), Vector(a[1], t));
            case "label_replace": return Replace(a, t);
            case "label_join":
            {
                string to = Name(a[1]), sep = ((Str)a[2]).Value;
                var from = a.Skip(3).Select(x => ((Str)x).Value).ToArray();
                return Unique(Vector(a[0], t).Select(v => new Sample(v.Labels.With(to, string.Join(sep, from.Select(f => v.Labels[f]))), v.V)));
            }
        }

        // Kalanlar aralık üzerinde çalışır
        var range = a[^1].Type == PromType.Matrix ? a[^1] : a[0];
        var (windows, start, end) = Windows(range, t);
        var extra = c.Name == "quantile_over_time" ? Scalar(a[0], t) : c.Name == "predict_linear" ? Scalar(a[1], t) : 0;
        var r = new List<Sample>(windows.Count);
        foreach (var w in windows)
            if ((w.Counts is null ? Over(c.Name, w, start, end, extra, t) : Sliced(c.Name, w)) is { } v) r.Add(new(c.Name is "last_over_time" or "first_over_time" ? w.Labels : Bare(w.Labels), v));
        return Unique(r);
    }

    private static string Name(Node n) { var s = ((Str)n).Value; return Regex.IsMatch(s, "^[a-zA-Z_][a-zA-Z0-9_]*$") ? s : throw new PromException($"\"{s}\" is not a label name"); }

    private List<Sample> Replace(Node[] a, long t)
    {
        string to = Name(a[1]), with = ((Str)a[2]).Value, from = ((Str)a[3]).Value, pattern = ((Str)a[4]).Value;
        Regex re;
        try { re = new("^(?:" + pattern + ")$", RegexOptions.NonBacktracking | RegexOptions.Singleline); } catch (Exception e) when (e is ArgumentException or NotSupportedException) { throw new PromException($"invalid regular expression \"{pattern}\""); }
        return Unique(Vector(a[0], t).Select(v => re.Match(v.Labels[from]) is { Success: true } m ? new Sample(v.Labels.With(to, m.Result(with)), v.V) : v));
    }

    private static List<Sample> Unique(IEnumerable<Sample> all)
    {
        var l = all.ToList();
        return l.Count < 2 || l.Select(v => v.Labels).Distinct().Count() == l.Count ? l : throw new PromException("the result would hold the same labels more than once");
    }

    private static Labels Absent(Node n) => (n as Select)?.Matchers is not { } m ? Labels.None
        : new(m.GroupBy(x => x.Name).Where(g => g.Count() == 1 && g.First().Op == "=").Select(g => new KeyValuePair<string, string>(g.Key, g.First().Value)));

    /// <summary>
    /// Pencereleri veritabanında toplanabilen işlevler için dilim boyu: her pencere tam sayıda dilimden oluşur. Kısa dilimde
    /// toplamak bir şey kazandırmaz; o zaman ve toplanamayan işlevlerde 0.
    /// </summary>
    internal static long Slice(string f, Select s, long step)
    {
        if (f is not ("sum_over_time" or "count_over_time" or "avg_over_time" or "min_over_time" or "max_over_time" or "present_over_time")) return 0;
        var size = s.Range;
        if (s.At is null && s.Edge is null) for (var rest = step; rest > 0;) (size, rest) = (rest, size % rest);
        return size >= 300_000 ? size : 0;
    }

    private static double Sliced(string f, Window w)
    {
        ReadOnlySpan<double> v = w.V.AsSpan(w.From, w.N), n = w.Counts.AsSpan(w.From, w.N);
        switch (f)
        {
            case "sum_over_time": return Sum(v);
            case "count_over_time": return Sum(n);
            case "avg_over_time": return Sum(v) / Sum(n);
            case "present_over_time": return 1;
            default: return Over(f, w, 0, 0, 0, 0)!.Value; // en küçük ve en büyük, dilimlerin en küçüğü ve en büyüğüdür
        }
    }

    private static double? Over(string f, Window w, long start, long end, double extra, long t)
    {
        var v = w.V.AsSpan(w.From, w.N);
        var ts = w.T.AsSpan(w.From, w.N);
        switch (f)
        {
            case "count_over_time": return v.Length;
            case "present_over_time": return 1;
            case "last_over_time": return v[^1];
            case "first_over_time": return v[0];
            case "sum_over_time": return Sum(v);
            case "avg_over_time": return Sum(v) / v.Length;
            case "min_over_time": { var m = v[0]; foreach (var x in v) if (x < m || double.IsNaN(m)) m = x; return m; }
            case "max_over_time": { var m = v[0]; foreach (var x in v) if (x > m || double.IsNaN(m)) m = x; return m; }
            case "stdvar_over_time": return Variance(v);
            case "stddev_over_time": return Math.Sqrt(Variance(v));
            case "quantile_over_time": return Quantile(extra, v.ToArray());
            case "mad_over_time": { var m = Quantile(0.5, v.ToArray()); return Quantile(0.5, [.. v.ToArray().Select(x => Math.Abs(x - m))]); }
            case "changes": { var n = 0; for (var i = 1; i < v.Length; i++) if (v[i] != v[i - 1] && !(double.IsNaN(v[i]) && double.IsNaN(v[i - 1]))) n++; return n; }
            case "resets": { var n = 0; for (var i = 1; i < v.Length; i++) if (v[i] < v[i - 1]) n++; return n; }
            case "deriv": return v.Length < 2 ? null : Line(ts, v, ts[0]).Slope;
            case "predict_linear": { if (v.Length < 2) return null; var (k, b) = Line(ts, v, t); return b + k * extra; }
            case "irate" or "idelta":
            {
                if (v.Length < 2) return null;
                var gap = ts[^1] - ts[^2];
                if (gap == 0) return null;
                return f == "idelta" ? v[^1] - v[^2] : (v[^1] < v[^2] ? v[^1] : v[^1] - v[^2]) / (gap / 1000.0);
            }
            case "increase_exact":
            {
                // Uçlara uzatma yok: sonuç, sayacın gerçekten arttığı kadardır. Pencereden önceki son ölçümden başlanır
                double from;
                if (w.From > 0 && w.T[w.From - 1] > start - Before) from = w.V[w.From - 1];
                else
                {
                    // Seri bu pencerede doğdu. İlk değeri sonraki adıma göre küçükse sıfırdan başlamıştır, büyükse sayaç zaten çalışıyordu
                    var step = v.Length > 1 && v[1] != v[0] ? Math.Abs(v[1] - v[0]) : 10;
                    from = Math.Abs(v[0]) < 10 * (step + 1) ? 0 : v[0];
                }

                var d = v[^1] - from;
                for (var (i, last) = (0, from); i < v.Length; last = v[i++]) if (v[i] < last) d += last;
                return d;
            }
            case "rate" or "increase" or "delta":
            {
                if (v.Length < 2 || ts[^1] == ts[0]) return null;
                var counter = f != "delta";
                var d = v[^1] - v[0];
                if (counter) for (var i = 1; i < v.Length; i++) if (v[i] < v[i - 1]) d += v[i - 1];
                // Pencere ölçümlerin arasına düşer; Prometheus uçlardaki boşluğu ortalama aralığın yarısını aşmadan tamamlar
                double head = (ts[0] - start) / 1000.0, tail = (end - ts[^1]) / 1000.0, seen = (ts[^1] - ts[0]) / 1000.0, gap = seen / (v.Length - 1);
                if (head >= gap * 1.1) head = gap / 2;
                if (counter && d > 0 && v[0] >= 0) head = Math.Min(head, seen * (v[0] / d));
                if (tail >= gap * 1.1) tail = gap / 2;
                d *= (seen + head + tail) / seen;
                return f == "rate" ? d / ((end - start) / 1000.0) : d;
            }
            default: throw new PromException($"unknown function \"{f}\"");
        }
    }

    // Kahan toplamı: çok ölçümde küçük değerler kaybolmaz
    private static double Sum(ReadOnlySpan<double> v) { double s = 0, c = 0; foreach (var x in v) { var n = s + x; if (double.IsFinite(n)) c += Math.Abs(s) >= Math.Abs(x) ? s - n + x : x - n + s; s = n; } return s + c; }
    private static double Variance(ReadOnlySpan<double> v) { double mean = 0, sum = 0; var n = 0; foreach (var x in v) { n++; var d = x - mean; mean += d / n; sum += d * (x - mean); } return sum / n; }

    private static double Quantile(double q, double[] v)
    {
        if (v.Length == 0 || double.IsNaN(q)) return double.NaN;
        if (q < 0) return double.NegativeInfinity;
        if (q > 1) return double.PositiveInfinity;
        Array.Sort(v);
        var rank = q * (v.Length - 1);
        int lo = (int)Math.Floor(rank), hi = Math.Min(lo + 1, v.Length - 1);
        return v[lo] * (1 - (rank - lo)) + v[hi] * (rank - lo);
    }

    private static (double Slope, double At) Line(ReadOnlySpan<long> ts, ReadOnlySpan<double> v, long zero)
    {
        double n = v.Length, x = 0, y = 0, xy = 0, xx = 0;
        var same = true;
        for (var i = 0; i < v.Length; i++) { var s = (ts[i] - zero) / 1000.0; if (v[i] != v[0]) same = false; x += s; y += v[i]; xy += s * v[i]; xx += s * s; }
        if (same) return double.IsInfinity(v[0]) ? (double.NaN, double.NaN) : (0, v[0]);
        double cov = xy - x * y / n, var = xx - x * x / n, k = cov / var;
        return (k, y / n - k * x / n);
    }

    private static List<Sample> Histogram(double q, List<Sample> all)
    {
        var r = new List<Sample>();
        foreach (var g in all.Where(s => s.Labels["le"].Length > 0).GroupBy(s => s.Labels.Drop(["le"])))
        {
            var b = g.Select(s => (Le: s.Labels["le"] is "+Inf" or "Inf" ? double.PositiveInfinity : double.TryParse(s.Labels["le"], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ? x : double.NaN, s.V)).Where(x => !double.IsNaN(x.Le)).OrderBy(x => x.Le).ToList();
            r.Add(new(g.Key, Bucket(q, b)));
        }
        return r;
    }

    private static double Bucket(double q, List<(double Le, double V)> b)
    {
        if (double.IsNaN(q)) return double.NaN;
        if (q < 0) return double.NegativeInfinity;
        if (q > 1) return double.PositiveInfinity;
        if (b.Count < 2 || !double.IsPositiveInfinity(b[^1].Le)) return double.NaN;
        // Kovalar birikimlidir; ayrı ayrı okunan sayaçların küçük geri adımı düzeltilir
        for (var i = 1; i < b.Count; i++) if (b[i].V < b[i - 1].V) b[i] = (b[i].Le, b[i - 1].V);
        var total = b[^1].V;
        if (total == 0 || double.IsNaN(total)) return double.NaN;
        var rank = q * total;
        var at = b.FindIndex(x => x.V >= rank);
        if (at == b.Count - 1) return b[^2].Le;
        if (at == 0 && b[0].Le <= 0) return b[0].Le;
        double from = 0, before = 0;
        if (at > 0) (from, before) = b[at - 1];
        var count = b[at].V - before;
        return count == 0 ? b[at].Le : from + (b[at].Le - from) * ((rank - before) / count);
    }

    // ---- gruplama

    private List<Sample> Aggregate(Agg a, long t)
    {
        var all = Vector(a.Of, t);
        if (all.Count == 0) return [];
        var param = a.Param is { Type: PromType.Scalar } p ? Scalar(p, t) : 0;
        var groups = all.GroupBy(s => a.Without ? s.Labels.Drop(a.Labels) : a.Labels.Length == 0 ? Labels.None : s.Labels.Keep(a.Labels));
        if (a.Op is "topk" or "bottomk")
        {
            var k = double.IsNaN(param) || param < 1 ? 0 : (int)Math.Min(param, int.MaxValue);
            return [.. groups.SelectMany(g => (a.Op == "topk" ? g.OrderBy(s => double.IsNaN(s.V)).ThenByDescending(s => s.V) : g.OrderBy(s => double.IsNaN(s.V)).ThenBy(s => s.V)).Take(k))];
        }

        if (a.Op == "count_values")
        {
            var name = Name(a.Param!);
            return Unique(groups.SelectMany(g => g.GroupBy(s => Text(s.V)).Select(x => new Sample(g.Key.With(name, x.Key), x.Count()))));
        }

        return [.. groups.Select(g =>
        {
            var v = g.Select(s => s.V).ToArray();
            return new Sample(g.Key, a.Op switch
            {
                "sum" => Sum(v),
                "avg" => Sum(v) / v.Length,
                "min" => v.Aggregate((x, y) => y < x || double.IsNaN(x) ? y : x),
                "max" => v.Aggregate((x, y) => y > x || double.IsNaN(x) ? y : x),
                "count" => v.Length,
                "group" => 1,
                "stdvar" => Variance(v),
                "stddev" => Math.Sqrt(Variance(v)),
                _ => Quantile(param, v),
            });
        })];
    }

    // ---- ikili işlemler

    private static bool Compares(string op) => op is "==" or "!=" or ">" or "<" or ">=" or "<=";

    private static double Math2(string op, double x, double y) => op switch
    {
        "+" => x + y, "-" => x - y, "*" => x * y, "/" => x / y, "%" => x % y, "^" => Math.Pow(x, y), "atan2" => Math.Atan2(x, y),
        "==" => x == y ? 1 : 0, "!=" => x != y ? 1 : 0, ">" => x > y ? 1 : 0, "<" => x < y ? 1 : 0, ">=" => x >= y ? 1 : 0, "<=" => x <= y ? 1 : 0,
        _ => throw new PromException($"unknown operator {op}"),
    };

    private List<Sample> Binary(Bin b, long t)
    {
        var compares = Compares(b.Op);
        if (b.L.Type == PromType.Scalar || b.R.Type == PromType.Scalar)
        {
            var left = b.L.Type == PromType.Scalar;
            var n = Scalar(left ? b.L : b.R, t);
            var r = new List<Sample>();
            foreach (var s in Vector(left ? b.R : b.L, t))
            {
                var v = left ? Math2(b.Op, n, s.V) : Math2(b.Op, s.V, n);
                // bool yazılmamış karşılaştırma süzgeçtir: uyan serinin kendi değeri kalır
                if (!compares || b.Bool) r.Add(new(Bare(s.Labels), v)); else if (v == 1) r.Add(s);
            }
            return r;
        }

        List<Sample> l = Vector(b.L, t), rr = Vector(b.R, t);
        Labels Key(Labels x) => b.On ? x.Keep(b.Labels) : x.Drop(b.Labels);
        if (b.Op is "and" or "or" or "unless")
        {
            var keys = (b.Op == "or" ? l : rr).Select(s => Key(s.Labels)).ToHashSet();
            return b.Op switch { "and" => [.. l.Where(s => keys.Contains(Key(s.Labels)))], "unless" => [.. l.Where(s => !keys.Contains(Key(s.Labels)))], _ => [.. l, .. rr.Where(s => !keys.Contains(Key(s.Labels)))] };
        }

        var swap = b.Group == "right";
        var (many, one) = swap ? (rr, l) : (l, rr);
        var ones = new Dictionary<Labels, Sample>();
        foreach (var s in one) if (!ones.TryAdd(Key(s.Labels), s)) { if (many.Any(m => Key(m.Labels).Equals(Key(s.Labels)))) throw new PromException($"several series match on the {(swap ? "left" : "right")} side for {Key(s.Labels)}; use on(), ignoring() or an aggregation"); }
        var seen = new HashSet<Labels>();
        var res = new List<Sample>();
        foreach (var m in many)
        {
            var key = Key(m.Labels);
            if (!ones.TryGetValue(key, out var o)) continue;
            var v = swap ? Math2(b.Op, o.V, m.V) : Math2(b.Op, m.V, o.V);
            var keep = !compares || b.Bool || v == 1;
            Labels labels;
            if (b.Group.Length == 0)
            {
                if (!seen.Add(key)) throw new PromException($"several series match on the left side for {key}; use group_left() or an aggregation");
                labels = b.On ? m.Labels.Keep(b.Labels) : compares && !b.Bool ? new(m.Labels.All.Where(l => !b.Labels.Contains(l.Key))) : m.Labels.Drop(b.Labels);
            }
            else
            {
                labels = compares && !b.Bool ? m.Labels : Bare(m.Labels);
                foreach (var i in b.Include) labels = labels.With(i, o.Labels[i]);
                if (keep && !seen.Add(labels)) throw new PromException("grouping gives the same labels more than once");
            }
            if (keep) res.Add(new(labels, compares && !b.Bool ? swap ? o.V : m.V : v));
        }
        return res;
    }

    /// <summary>Anlık sorguda yazılan aralık seçicinin ham ölçümleri.</summary>
    public List<Series> Matrix(Node n, long t) => [.. Windows(n, t).Of.Select(w => new Series(w.Labels, w.T[w.From..(w.To + 1)], w.V[w.From..(w.To + 1)]))];

    // ---- bütün aralık

    /// <summary>Her adımı hesaplar; sonuç seri seri döner.</summary>
    public List<Series> Range(Node n)
    {
        var got = new Dictionary<Labels, (List<long> T, List<double> V)>();
        for (var t = _start; t <= _end; t += _step)
            foreach (var s in n.Type == PromType.Scalar ? [new Sample(Labels.None, Scalar(n, t))] : Vector(n, t))
            {
                if (!got.TryGetValue(s.Labels, out var p))
                {
                    if (got.Count >= MaxSeries) throw new PromException($"the result has more than {MaxSeries} series; add labels or an aggregation");
                    got[s.Labels] = p = ([], []);
                }
                if (p.T.Count > 0 && p.T[^1] == t) throw new PromException("the result would hold the same labels more than once");
                p.T.Add(t); p.V.Add(s.V);
            }
        return [.. got.Select(g => new Series(g.Key, [.. g.Value.T], [.. g.Value.V])).OrderBy(s => s.Labels.ToString(), StringComparer.Ordinal)];
    }

    /// <summary>Prometheus'un yazdığı biçimde sayı.</summary>
    public static string Text(double v) => double.IsNaN(v) ? "NaN" : double.IsPositiveInfinity(v) ? "+Inf" : double.IsNegativeInfinity(v) ? "-Inf" : v == 0 ? "0" : v.ToString("R", CultureInfo.InvariantCulture);
}
