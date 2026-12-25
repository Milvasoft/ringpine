using System.Buffers.Binary;
using System.Text;
using LogServer.Access;
using LogServer.Storage;

namespace LogServer.Prom;

/// <summary>
/// PromQL seçicilerini veritabanından okur. Etiketler gönderilen özniteliklerdir; service, env ve host sütunları yalnızca
/// öznitelikte karşılığı yoksa eklenir, böylece Prometheus'tan gelen seri geldiği etiketlerle görünür.
/// OpenTelemetry histogramı ad_sum ve ad_count olarak iki seridir; delta sayaçlar okunan aralığın başından toplanır.
/// </summary>
public sealed class PromStore(ClickHouse ch, Scope scope)
{
    public const int MaxSamples = 10_000_000;
    private readonly ClickHouse _ch = ch;
    private readonly Scope _scope = scope;

    /// <summary>İfadeyi hesaplar. Adım 0 ise tek an.</summary>
    public async Task<(PromType Type, List<Series> Rows)> Run(string? text, long start, long end, long step, long lookback, CancellationToken ct)
    {
        var n = PromParser.Parse(text);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var engine = new PromEngine(start, end, step, lookback, limit.Token);
            await Load(n, engine, start, end, step, limit.Token);
            return await Task.Run<(PromType, List<Series>)>(() =>
            {
                if (step > 0) return n.Type is PromType.Vector or PromType.Scalar ? (PromType.Matrix, engine.Range(n)) : throw new PromException("a range query needs a number or an instant vector");
                return n switch
                {
                    { Type: PromType.Scalar } => (PromType.Scalar, [new(Labels.None, [start], [engine.Scalar(n, start)])]),
                    { Type: PromType.Matrix } => (PromType.Matrix, engine.Matrix(n, start)),
                    { Type: PromType.String } => throw new PromException("the query is only a text"),
                    _ => (PromType.Vector, [.. engine.Vector(n, start).Select(s => new Series(s.Labels, [start], [s.V]))]),
                };
            }, limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new PromException("the query took longer than 30 seconds; use a shorter time or a longer step"); }
    }

    private async Task Load(Node n, PromEngine engine, long start, long end, long step, CancellationToken ct)
    {
        var seen = new Dictionary<string, Task<List<Series>>>();
        var left = new Budget();
        var last = step > 0 ? LastOnly(n) : [];
        var sliced = Sliced(n, step);
        var wait = new List<(Select Of, Task<List<Series>> Rows)>();
        foreach (var (of, from, to) in engine.Needs(n))
        {
            // Yalnızca son değere bakılıyorsa her adımın son ölçümü yeter; sonuç değişmez
            var grid = last.Contains(of) && of is { At: null, Edge: null } ? step : 0;
            var by = sliced.GetValueOrDefault(of);
            var key = $"{by}|{of.Slice}|{(of.Slice > 0 ? of.Offset : 0)}|{from}|{to}|{(grid > 0 ? of.Offset : 0)}|{grid}|{of.Name}|{string.Join('|', of.Matchers.Select(m => $"{m.Name.Length}{m.Name}{m.Op}{m.Value.Length}:{m.Value}"))}";
            if (!seen.TryGetValue(key, out var rows)) seen[key] = rows = by is null ? Read(of, from, to, grid, start - of.Offset, left, ct)
                : Slices(of, by, from, to, (of.At ?? (of.Edge == "end" ? end : start)) - of.Offset, left, ct);
            wait.Add((of, rows));
        }

        await Task.WhenAll(seen.Values);
        foreach (var (of, rows) in wait) of.Data = await rows;
    }

    private static HashSet<Select> LastOnly(Node n)
    {
        var l = new HashSet<Select>(ReferenceEqualityComparer.Instance);
        void Walk(Node x)
        {
            switch (x)
            {
                case Select { Range: 0 } s: l.Add(s); break;
                case Call { Name: "last_over_time", Args: [Select s] }: l.Add(s); break;
                case Call c: foreach (var a in c.Args) Walk(a); break;
                case Neg g: Walk(g.Of); break;
                case Agg a: Walk(a.Of); if (a.Param is { } p) Walk(p); break;
                case Bin b: Walk(b.L); Walk(b.R); break;
            }
        }
        Walk(n); // alt sorgunun adımı başkadır, içine bakılmaz
        return l;
    }

    /// <summary>Pencereleri veritabanında toplanacak seçiciler ve işlevleri.</summary>
    private static Dictionary<Select, string> Sliced(Node n, long step)
    {
        var l = new Dictionary<Select, string>(ReferenceEqualityComparer.Instance);
        void Walk(Node x)
        {
            switch (x)
            {
                case Call { Args: [Select { Range: > 0 } s] } c when PromEngine.Slice(c.Name, s, step) is > 0 and var size: s.Slice = size; l[s] = c.Name; break;
                case Call c: foreach (var a in c.Args) Walk(a); break;
                case Neg g: Walk(g.Of); break;
                case Agg a: Walk(a.Of); if (a.Param is { } p) Walk(p); break;
                case Bin b: Walk(b.L); Walk(b.R); break;
            }
        }
        Walk(n); // alt sorgunun adımı başkadır, içine bakılmaz
        return l;
    }

    /// <summary>
    /// Uzun pencereyi veritabanına toplatır: k. dilim (zero + (k-1) * boy, zero + k * boy] aralığıdır. Delta sayaçlar ve histogramlar
    /// okunurken biriktirildiği için onlar ölçüm ölçüm gelir; her biri tek ölçümlük dilim sayılır.
    /// </summary>
    private async Task<List<Series>> Slices(Select of, string f, long from, long to, long zero, Budget left, CancellationToken ct)
    {
        const string Rest = "('delta', 'histogram', 'histogram_delta')";
        // Kahan toplamı sonsuzda NaN verir; en küçük ve en büyük, NaN'ı ancak başka değer yoksa sonuç sayar
        var value = f switch
        {
            "min_over_time" => "if(countIf(NOT isNaN(value)) = 0, nan, minIf(value, NOT isNaN(value)))",
            "max_over_time" => "if(countIf(NOT isNaN(value)) = 0, nan, maxIf(value, NOT isNaN(value)))",
            "sum_over_time" or "avg_over_time" => "if(isFinite(sum(value)), sumKahan(value), sum(value))",
            _ => "toFloat64(0)",
        };
        var a = new Dictionary<string, object> { ["from"] = from, ["to"] = to, ["size"] = of.Slice, ["zero"] = zero };
        var where = Where(of, a);
        var sql = $"SELECT {Id}, arraySort(x -> x.1, groupArray(({{zero:Int64}} + k * {{size:Int64}}, v, c))) FROM (SELECT {Id}, toInt64(ceil((toUnixTimestamp64Milli(ts) - {{zero:Int64}}) / {{size:Int64}})) AS k, {value} AS v, toFloat64(count()) AS c "
            + $"FROM {_ch.Db}.metrics WHERE {where} AND kind NOT IN {Rest} GROUP BY {Id}, k) GROUP BY {Id} LIMIT {PromEngine.MaxSeries + 1}";
        var got = new Dictionary<Labels, Series>();
        var single = Read(of, from, to, 0, 0, left, ct, $" AND kind IN {Rest}");
        await Fetch(sql, a, left, (id, t, v, c) => { foreach (var (labels, _) in Names(id)) if (Fits(of, labels)) Add(got, new(labels, t, v) { N = c }); }, ct);
        foreach (var s in await single) Add(got, s with { N = [.. s.T.Select(_ => 1.0)] });
        return [.. got.Values];
    }

    private sealed class Budget { public long Used; public void Take(long n) { if (Interlocked.Add(ref Used, n) > MaxSamples) throw new PromException($"the query reads more than {MaxSamples:N0} samples; use a shorter time or more labels"); } }

    private async Task<List<Series>> Read(Select of, long from, long to, long grid, long zero, Budget left, CancellationToken ct, string only = "")
    {
        var a = new Dictionary<string, object> { ["from"] = from, ["to"] = to, ["grid"] = grid, ["zero"] = zero };
        var where = Where(of, a) + only;
        // Izgara: k. adımda görülen son ölçüm, (k-1, k] aralığındakilerin sonuncusudur
        var samples = grid > 0
            ? $"SELECT {Id}, max(ts) AS at, argMax(value, ts) AS v, argMax(count, ts) AS c FROM {_ch.Db}.metrics WHERE {where} GROUP BY {Id}, ceil((toUnixTimestamp64Milli(ts) - {{zero:Int64}}) / {{grid:Int64}}), if(kind IN ('delta', 'histogram_delta'), ts, toDateTime64(0, 3, 'UTC'))"
            : $"SELECT {Id}, ts AS at, value AS v, count AS c FROM {_ch.Db}.metrics WHERE {where}";
        var sql = $"SELECT {Id}, arraySort(x -> x.1, groupArray((toUnixTimestamp64Milli(at), v, toFloat64(c)))) FROM ({samples}) GROUP BY {Id} LIMIT {PromEngine.MaxSeries + 1}";
        var got = new Dictionary<Labels, Series>();
        await Fetch(sql, a, left, (id, t, v, c) =>
        {
            if (id.Kind.EndsWith("delta", StringComparison.Ordinal)) for (var i = 1; i < t.Length; i++) { v[i] += v[i - 1]; c[i] += c[i - 1]; }
            foreach (var (labels, count) in Names(id))
                if (Fits(of, labels)) Add(got, new(labels, t, count ? c : v));
        }, ct);
        return [.. got.Values];
    }

    private async Task Fetch(string sql, Dictionary<string, object> a, Budget left, Action<Row, long[], double[], double[]> each, CancellationToken ct)
    {
        var rows = 0;
        await _ch.Binary(sql, a, 30, async s =>
        {
            var r = new Binary(s, ct);
            while (await r.More())
            {
                if (++rows > PromEngine.MaxSeries) throw new PromException($"the selector matches more than {PromEngine.MaxSeries} series; add labels");
                var id = await Identity(r);
                var n = (int)await r.Varint();
                left.Take(n);
                var t = new long[n];
                double[] v = new double[n], c = new double[n];
                for (var i = 0; i < n; i++) { t[i] = await r.Long(); v[i] = BitConverter.Int64BitsToDouble(await r.Long()); c[i] = BitConverter.Int64BitsToDouble(await r.Long()); }
                each(id, t, v, c);
            }
        }, ct);
    }

    private static void Add(Dictionary<Labels, Series> got, Series s)
    {
        if (!got.TryGetValue(s.Labels, out var old)) { got[s.Labels] = s; return; }
        long[] t = [.. old.T, .. s.T];
        double[] v = [.. old.V, .. s.V], n = [.. old.N ?? [], .. s.N ?? []];
        var order = Enumerable.Range(0, t.Length).OrderBy(i => t[i]).ToArray();
        got[s.Labels] = new(s.Labels, [.. order.Select(i => t[i])], [.. order.Select(i => v[i])]) { N = s.N is null ? null : [.. order.Select(i => n[i])] };
    }

    /// <summary>Seçiciye uyan serilerin etiketleri.</summary>
    public async Task<List<Labels>> Find(IReadOnlyList<Select> any, long from, long to, CancellationToken ct)
    {
        var r = new HashSet<Labels>();
        foreach (var of in any.Count > 0 ? any : [new Select("", [], 0, 0, null, null)])
        {
            var a = new Dictionary<string, object> { ["from"] = from - 1, ["to"] = to };
            var sql = $"SELECT {Id} FROM {_ch.Db}.metrics WHERE {Where(of, a)} GROUP BY {Id} LIMIT 50000";
            await _ch.Binary(sql, a, 20, async s =>
            {
                var b = new Binary(s, ct);
                while (await b.More()) foreach (var (l, _) in Names(await Identity(b))) if (Fits(of, l)) r.Add(l);
            }, ct);
        }

        return [.. r.OrderBy(l => l.ToString(), StringComparer.Ordinal)];
    }

    // ---- satır kimliği ve etiketler

    private const string Id = "project, name, service, env, host, kind, attrs";
    private readonly record struct Row(string Project, string Name, string Service, string Env, string Host, string Kind, List<KeyValuePair<string, string>> Attrs);

    private static async Task<Row> Identity(Binary r)
    {
        string p = await r.Text(), n = await r.Text(), s = await r.Text(), e = await r.Text(), h = await r.Text(), k = await r.Text();
        var l = new List<KeyValuePair<string, string>>();
        for (var i = await r.Varint(); i > 0; i--) { var key = await r.Text(); l.Add(new(key, await r.Text())); }
        return new(p, n, s, e, h, k, l);
    }

    /// <summary>Kapsam tek projeyse etiketi yazmak gereksizdir.</summary>
    private bool Many => _scope.Limits is not { } l || l.Any(x => x.Project == "*") || l.Select(x => x.Project).Distinct().Count() > 1;

    private IEnumerable<(Labels Labels, bool Count)> Names(Row r)
    {
        var l = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in r.Attrs) if (k != "__name__") l[k] = v;
        void Own(string label, string other, string value) { if (value.Length > 0 && !l.ContainsKey(label) && l.GetValueOrDefault(other) != value) l[label] = value; }
        Own("service", "job", r.Service); Own("env", "environment", r.Env); Own("host", "instance", r.Host);
        if (Many)
        {
            if (l.Remove("project", out var mine)) l["exported_project"] = mine;
            l["project"] = Project.Shown(r.Project);
        }

        if (!r.Kind.StartsWith("histogram", StringComparison.Ordinal)) { l["__name__"] = r.Name; yield return (new(l), false); yield break; }
        l["__name__"] = r.Name + "_sum"; yield return (new(l), false);
        l["__name__"] = r.Name + "_count"; yield return (new(l), true);
    }

    private static bool Fits(Select of, Labels l) => (of.Name.Length == 0 || l["__name__"] == of.Name) && Array.TrueForAll(of.Matchers, m => m.Is(l[m.Name]));

    /// <summary>Veritabanında elenebilen kısım. Kesin eleme <see cref="Fits"/> ile yapılır; burası hiçbir uyan seriyi atmamalıdır.</summary>
    private string Where(Select of, Dictionary<string, object> a)
    {
        string P(object v, string type = "String") { var n = "p" + a.Count; a[n] = v; return $"{{{n}:{type}}}"; }
        var w = new List<string> { "ts > fromUnixTimestamp64Milli({from:Int64}, 'UTC')", "ts <= fromUnixTimestamp64Milli({to:Int64}, 'UTC')", _scope.Sql(a) };
        if (of.Name.Length > 0)
            w.Add(of.Name.EndsWith("_sum", StringComparison.Ordinal) || of.Name.EndsWith("_count", StringComparison.Ordinal) ? $"name IN {P(new[] { of.Name, of.Name[..of.Name.LastIndexOf('_')] }, "Array(String)")}" : $"name = {P(of.Name)}");
        foreach (var m in of.Matchers)
        {
            if (m.Name is "project" or "exported_project") continue;
            string Test(string x) => m.Op switch { "=" => $"{x} = {P(m.Value)}", "!=" => $"{x} != {P(m.Value)}", "=~" => $"match({x}, {P("^(?:" + m.Value + ")$")})", _ => $"NOT match({x}, {P("^(?:" + m.Value + ")$")})" };
            if (m.Name == "__name__") { if (m.Op is "=" or "=~") w.Add($"({Test("name")} OR kind IN ('histogram', 'histogram_delta'))"); }
            else if (m.Name is not ("service" or "env" or "host")) w.Add(Test($"attrs[{P(m.Name)}]"));
            else if (m.Op is "=" or "=~" && !m.Is("")) w.Add($"({Test($"attrs[{P(m.Name)}]")} OR {Test(m.Name)})");
        }
        return string.Join(" AND ", w);
    }
}

/// <summary>ClickHouse'un RowBinary akışını okur.</summary>
internal sealed class Binary(Stream s, CancellationToken ct)
{
    private readonly Stream _s = s;
    private readonly CancellationToken _ct = ct;
    private byte[] _b = new byte[1 << 16];
    private int _at, _end;

    private async ValueTask Fill(int n)
    {
        if (_b.Length < n) { var big = new byte[Math.Max(n, _b.Length * 2)]; Buffer.BlockCopy(_b, _at, big, 0, _end - _at); _b = big; }
        else Buffer.BlockCopy(_b, _at, _b, 0, _end - _at);
        _end -= _at; _at = 0;
        while (_end < n) { var got = await _s.ReadAsync(_b.AsMemory(_end), _ct); if (got == 0) throw new IOException("the database answer was cut"); _end += got; }
    }

    public async ValueTask<bool> More() { if (_at < _end) return true; _at = _end = 0; _end = await _s.ReadAsync(_b, _ct); return _end > 0; }
    public ValueTask<long> Long() { if (_end - _at < 8) return Slow(); var v = BinaryPrimitives.ReadInt64LittleEndian(_b.AsSpan(_at)); _at += 8; return new(v); }
    private async ValueTask<long> Slow() { await Fill(8); var v = BinaryPrimitives.ReadInt64LittleEndian(_b.AsSpan(_at)); _at += 8; return v; }
    public async ValueTask<long> Varint() { long v = 0; for (var shift = 0; shift < 63; shift += 7) { if (_at == _end) await Fill(1); var x = _b[_at++]; v |= (long)(x & 0x7f) << shift; if (x < 0x80) return v; } throw new IOException("bad length"); }
    public async ValueTask<string> Text() { var n = (int)await Varint(); if (_end - _at < n) await Fill(n); var v = Encoding.UTF8.GetString(_b, _at, n); _at += n; return v; }
}
