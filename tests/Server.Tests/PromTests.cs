using System.Text;
using System.Text.Json;
using LogServer.Ingest;
using LogServer.Prom;
using LogServer.Storage;

namespace Server.Tests;

/// <summary>Beklenen sayılar Prometheus'un tanımından elle hesaplandı.</summary>
public class PromTests
{
    private const long T0 = 1_800_000_000_000;
    private static Labels L(string name, params string[] kv) => new(Enumerable.Range(0, kv.Length / 2).Select(i => new KeyValuePair<string, string>(kv[i * 2], kv[i * 2 + 1])).Append(new("__name__", name)));
    /// <summary>T0'dan başlayan, dakikada bir ölçüm.</summary>
    private static Series Each(Labels l, params double[] v) => new(l, [.. v.Select((_, i) => T0 + i * 60_000L)], v);

    private static readonly Series[] Data =
    [
        Each(L("http_requests_total", "app", "shop", "code", "200", "le", ""), 0, 60, 120, 180, 240, 300),
        Each(L("http_requests_total", "app", "shop", "code", "500"), 0, 6, 12, 3, 9, 15), // 12'den sonra yeniden başladı
        Each(L("http_requests_total", "app", "blog", "code", "200"), 100, 100, 100, 100, 100, 100),
        Each(L("mem_used", "app", "shop"), 10, 20, 30, 40, 50, 60),
        Each(L("mem_used", "app", "blog"), 5, 5, 5, 5, 5, 5),
        Each(L("mem_limit", "app", "shop"), 100, 100, 100, 100, 100, 100),
        Each(L("mem_limit", "app", "blog"), 10, 10, 10, 10, 10, 10),
        Each(L("team", "app", "shop", "owner", "ada"), 1, 1, 1, 1, 1, 1),
        Each(L("lat_bucket", "le", "0.1"), 0, 0, 0, 0, 0, 50),
        Each(L("lat_bucket", "le", "0.5"), 0, 0, 0, 0, 0, 90),
        Each(L("lat_bucket", "le", "+Inf"), 0, 0, 0, 0, 0, 100),
    ];

    private static void Fill(Node n, PromEngine e, long at, long end)
    {
        foreach (var (s, from, to) in e.Needs(n))
            s.Data = [.. Data.Where(d => (s.Name.Length == 0 || d.Labels["__name__"] == s.Name) && s.Matchers.All(m => m.Is(d.Labels[m.Name])))
                .Select(d => { var keep = Enumerable.Range(0, d.T.Length).Where(i => d.T[i] > from && d.T[i] <= to).ToArray(); return new Series(d.Labels, [.. keep.Select(i => d.T[i])], [.. keep.Select(i => d.V[i])]); }).Where(d => d.T.Length > 0)];
        _ = (at, end);
    }

    /// <summary>Beşinci dakikadaki sonuç: "etiketler değer" satırları.</summary>
    private static string At(string q, int seconds = 300)
    {
        var n = PromParser.Parse(q);
        var t = T0 + seconds * 1000L;
        var e = new PromEngine(t, t, 0, 300_000, default);
        Fill(n, e, t, t);
        if (n.Type == PromType.Scalar) return Show(e.Scalar(n, t));
        return string.Join("; ", e.Vector(n, t).Select(s => $"{s.Labels} {Show(s.V)}").Order(StringComparer.Ordinal));
    }
    private static string Show(double v) => double.IsFinite(v) ? Math.Round(v, 6).ToString(System.Globalization.CultureInfo.InvariantCulture) : PromEngine.Text(v);

    [Theory]
    [InlineData("1 + 2 * 3", "7")]
    [InlineData("2 ^ 3 ^ 2", "512")]
    [InlineData("-2 ^ 2", "-4")]
    [InlineData("7 % 4 - 10 / 4", "0.5")]
    [InlineData("-7 % 4", "-3")]
    [InlineData("1 > bool 2", "0")]
    [InlineData("1h30m", "5400")]
    [InlineData("0x1F + 1e3", "1031")]
    [InlineData("1 / 0", "+Inf")]
    [InlineData("time()", "1800000300")]
    [InlineData("scalar(mem_used{app=\"shop\"})", "60")]
    [InlineData("scalar(mem_used)", "NaN")]
    public void Prom_numbers(string q, string want) => Assert.Equal(want, At(q));

    [Theory]
    [InlineData("mem_used", "mem_used{app=\"blog\"} 5; mem_used{app=\"shop\"} 60")]
    [InlineData("mem_used{app!=\"blog\"}", "mem_used{app=\"shop\"} 60")]
    [InlineData("mem_used{app=~\"s.*\"}", "mem_used{app=\"shop\"} 60")]
    [InlineData("mem_used{app=~\"s\"}", "")] // desen bütün değere uygulanır
    [InlineData("mem_used{app!~\"s.*\"}", "mem_used{app=\"blog\"} 5")]
    [InlineData("mem_used{gone=\"\", app=\"shop\"}", "mem_used{app=\"shop\"} 60")]
    [InlineData("{__name__=~\"mem_.*\", app=\"shop\"}", "mem_limit{app=\"shop\"} 100; mem_used{app=\"shop\"} 60")]
    [InlineData("{\"mem_used\", app=\"shop\"}", "mem_used{app=\"shop\"} 60")]
    [InlineData("mem_used{app=\"shop\"} offset 2m", "mem_used{app=\"shop\"} 40")]
    [InlineData("mem_used{app=\"shop\"} @ 1800000060", "mem_used{app=\"shop\"} 20")]
    [InlineData("nothing", "")]
    public void Prom_selectors(string q, string want) => Assert.Equal(want, At(q));

    [Theory]
    // Pencere (0, 300]: ölçümler 60..300 s, artış 240; baştaki 60 s boşluk 1.1 aralıktan küçük, tamamı eklenir
    [InlineData("rate(http_requests_total{app=\"shop\",code=\"200\"}[5m])", "{app=\"shop\", code=\"200\"} 1")]
    [InlineData("increase(http_requests_total{app=\"shop\",code=\"200\"}[5m])", "{app=\"shop\", code=\"200\"} 300")]
    // 6,12,3,9,15: fark 9 + yeniden başlama 12 = 21; baş boşluğu 240*6/21 = 68.57 > 60, 21*300/240 = 26.25
    [InlineData("increase(http_requests_total{code=\"500\"}[5m])", "{app=\"shop\", code=\"500\"} 26.25")]
    [InlineData("irate(http_requests_total{code=\"500\"}[5m])", "{app=\"shop\", code=\"500\"} 0.1")]
    [InlineData("resets(http_requests_total{code=\"500\"}[10m])", "{app=\"shop\", code=\"500\"} 1")]
    [InlineData("changes(http_requests_total{app=\"blog\"}[10m])", "{app=\"blog\", code=\"200\"} 0")]
    [InlineData("rate(http_requests_total{app=\"shop\",code=\"200\"}[1m])", "")] // tek ölçümden hız çıkmaz
    [InlineData("delta(mem_used{app=\"shop\"}[5m])", "{app=\"shop\"} 50")]
    [InlineData("idelta(mem_used{app=\"shop\"}[5m])", "{app=\"shop\"} 10")]
    [InlineData("deriv(mem_used{app=\"shop\"}[5m]) * 60", "{app=\"shop\"} 10")]
    [InlineData("predict_linear(mem_used{app=\"shop\"}[5m], 240)", "{app=\"shop\"} 100")]
    [InlineData("deriv(mem_used[5m]) and (count_over_time(mem_used[5m]) > 5)", "")]
    [InlineData("count_over_time(mem_used{app=\"shop\"}[5m])", "{app=\"shop\"} 5")]
    [InlineData("sum_over_time(mem_used{app=\"shop\"}[3m])", "{app=\"shop\"} 150")]
    [InlineData("avg_over_time(mem_used{app=\"shop\"}[3m])", "{app=\"shop\"} 50")]
    [InlineData("min_over_time(mem_used{app=\"shop\"}[3m])", "{app=\"shop\"} 40")]
    [InlineData("max_over_time(mem_used{app=\"shop\"}[3m])", "{app=\"shop\"} 60")]
    [InlineData("last_over_time(mem_used{app=\"shop\"}[3m])", "mem_used{app=\"shop\"} 60")]
    [InlineData("quantile_over_time(0.5, mem_used{app=\"shop\"}[3m])", "{app=\"shop\"} 50")]
    [InlineData("stddev_over_time(mem_used{app=\"shop\"}[3m])", "{app=\"shop\"} 8.164966")]
    [InlineData("max_over_time(mem_used{app=\"shop\"}[3m:1m])", "{app=\"shop\"} 60")]
    [InlineData("max_over_time(sum(mem_used)[3m:1m])", "{} 65")]
    [InlineData("absent(nothing{app=\"x\", b=~\"y\"})", "{app=\"x\"} 1")]
    [InlineData("absent(mem_used)", "")]
    [InlineData("absent_over_time(nothing[5m])", "{} 1")]
    public void Prom_over_time(string q, string want) => Assert.Equal(want, At(q));

    [Theory]
    [InlineData("sum(mem_used)", "{} 65")]
    [InlineData("sum by (app) (http_requests_total)", "{app=\"blog\"} 100; {app=\"shop\"} 315")]
    [InlineData("sum(http_requests_total) by (app)", "{app=\"blog\"} 100; {app=\"shop\"} 315")]
    [InlineData("max without (code) (http_requests_total)", "{app=\"blog\"} 100; {app=\"shop\"} 300")]
    [InlineData("count(http_requests_total) by (__name__)", "http_requests_total{} 3")]
    [InlineData("avg(mem_used)", "{} 32.5")]
    [InlineData("stddev(mem_used)", "{} 27.5")]
    [InlineData("quantile(0.5, mem_used)", "{} 32.5")]
    [InlineData("topk(1, http_requests_total)", "http_requests_total{app=\"shop\", code=\"200\"} 300")]
    [InlineData("bottomk(1, mem_used)", "mem_used{app=\"blog\"} 5")]
    [InlineData("count_values(\"v\", mem_limit)", "{v=\"10\"} 1; {v=\"100\"} 1")]
    [InlineData("mem_used / mem_limit", "{app=\"blog\"} 0.5; {app=\"shop\"} 0.6")]
    [InlineData("mem_used / mem_limit > 0.55", "{app=\"shop\"} 0.6")]
    [InlineData("mem_used > 10", "mem_used{app=\"shop\"} 60")]
    [InlineData("10 < mem_used", "mem_used{app=\"shop\"} 60")]
    [InlineData("mem_used > bool 10", "{app=\"blog\"} 0; {app=\"shop\"} 1")]
    [InlineData("-mem_used", "{app=\"blog\"} -5; {app=\"shop\"} -60")]
    [InlineData("mem_used unless team", "mem_used{app=\"blog\"} 5; mem_used{app=\"shop\"} 60")]
    [InlineData("mem_used unless on(app) team", "mem_used{app=\"blog\"} 5")]
    [InlineData("mem_used and on(app) team", "mem_used{app=\"shop\"} 60")]
    [InlineData("mem_used{app=\"shop\"} or mem_limit", "mem_limit{app=\"blog\"} 10; mem_used{app=\"shop\"} 60")]
    [InlineData("http_requests_total * on(app) group_left(owner) team", "{app=\"shop\", code=\"200\", owner=\"ada\"} 300; {app=\"shop\", code=\"500\", owner=\"ada\"} 15")]
    [InlineData("histogram_quantile(0.9, lat_bucket)", "{} 0.5")]
    [InlineData("histogram_quantile(0.7, lat_bucket)", "{} 0.3")]
    [InlineData("histogram_quantile(0.99, lat_bucket)", "{} 0.5")]
    [InlineData("label_replace(mem_used{app=\"shop\"}, \"x\", \"$1!\", \"app\", \"(s.).*\")", "mem_used{app=\"shop\", x=\"sh!\"} 60")]
    [InlineData("label_join(mem_used{app=\"shop\"}, \"x\", \"-\", \"app\", \"app\")", "mem_used{app=\"shop\", x=\"shop-shop\"} 60")]
    [InlineData("clamp_max(mem_used, 6)", "{app=\"blog\"} 5; {app=\"shop\"} 6")]
    [InlineData("year(vector(1800000000))", "{} 2027")]
    public void Prom_vectors(string q, string want) => Assert.Equal(want, At(q));

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{a=\"\"}")]
    [InlineData("sum(")]
    [InlineData("rate(x)")]
    [InlineData("x[5m] + 1")]
    [InlineData("nope(x)")]
    [InlineData("x{a=b}")]
    [InlineData("x{a=~\"(\"}")]
    [InlineData("1 > 2")]
    [InlineData("x and 1")]
    [InlineData("x[5x]")]
    [InlineData("x offset")]
    [InlineData("\"a")]
    [InlineData("x y")]
    public void Prom_bad_queries_say_why(string q) => Assert.NotEmpty(Assert.Throws<PromException>(() => PromParser.Parse(q)).Message);

    [Fact]
    public void Prom_ambiguous_match_is_refused() => Assert.Contains("several series", Assert.Throws<PromException>(() => At("mem_used * on(app) http_requests_total")).Message);

    [Fact]
    public void Prom_deep_nesting_does_not_crash() => Assert.Throws<PromException>(() => PromParser.Parse(new string('(', 5000) + "1" + new string(')', 4000)));

    [Fact]
    public void Prom_range_leaves_holes_where_there_is_no_value()
    {
        var n = PromParser.Parse("mem_used{app=\"shop\"} > 25");
        var e = new PromEngine(T0, T0 + 900_000, 60_000, 120_000, default);
        Fill(n, e, T0, T0);
        var s = Assert.Single(e.Range(n));
        Assert.Equal([30, 40, 50, 60, 60], s.V); // son ölçüm iki dakikadan eskiyince seri biter
        Assert.Equal(T0 + 120_000, s.T[0]);
    }

    private static JsonElement[] Rows(string text) => [.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement)];

    [Fact]
    public void Prom_text_format_is_read()
    {
        var (rows, n) = Prometheus.Text(Encoding.UTF8.GetBytes("""
            # HELP http_requests_total Requests, "all" of them
            # TYPE http_requests_total counter
            http_requests_total{method="post",path="C:\\a\"b\nc",} 1027 1395066363000
            # TYPE temp gauge
            temp -1.5e3
            no_type_total 3
            up{job="api",instance="h:1",env="prod"} 1
            odd NaN
            {"dotted.name", x="1"} 7
            ex_bucket{le="+Inf"} 5 # {trace_id="a"} 0.5
            """.Replace("\r", "")), new("k", "k", "shop"), false);
        var r = Rows(rows);
        Assert.Equal(7 - 1, n);
        Assert.Equal("C:\\a\"b\nc", r[0].GetProperty("attrs").GetProperty("path").GetString());
        Assert.Equal("2014-03-17 14:26:03.000", r[0].GetProperty("ts").GetString());
        Assert.Equal("counter", r[0].GetProperty("kind").GetString());
        Assert.Equal("shop", r[0].GetProperty("project").GetString());
        Assert.Equal(("gauge", -1500d), (r[1].GetProperty("kind").GetString(), r[1].GetProperty("value").GetDouble()));
        Assert.Equal("counter", r[2].GetProperty("kind").GetString());
        Assert.Equal(("api", "h:1", "prod"), (r[3].GetProperty("service").GetString(), r[3].GetProperty("host").GetString(), r[3].GetProperty("env").GetString()));
        Assert.Equal("dotted.name", r[4].GetProperty("name").GetString());
        Assert.Equal(5, r[5].GetProperty("value").GetDouble());
    }

    [Theory]
    [InlineData("a{b=\"c\" 1")]
    [InlineData("a")]
    [InlineData("a{b=c} 1")]
    [InlineData("a x")]
    public void Prom_text_names_the_bad_line(string line) => Assert.Contains("line 2", Assert.Throws<BadPayloadException>(() => Prometheus.Text(Encoding.UTF8.GetBytes("ok 1\n" + line), new("k", "k"), false)).Message);
}

public class ThinningTests
{
    private static DateTime At(int h, int m) => new(2026, 5, 31, h, m, 0, DateTimeKind.Utc);

    [Fact]
    public void An_hour_is_judged_half_an_hour_after_it_ends()
    {
        // Kuralın açıldığı yarım saate dokunulmaz
        Assert.Null(Thinning.Due(At(9, 20), null, At(11, 29)));
        Assert.Equal(At(10, 0), Thinning.Due(At(9, 20), null, At(11, 30)));
        Assert.Null(Thinning.Due(At(9, 20), At(10, 0), At(12, 29)));
        Assert.Equal(At(11, 0), Thinning.Due(At(9, 20), At(10, 0), At(23, 0)));
        // Kural kapatılıp yeniden açıldıysa aradaki saatler atlanır
        Assert.Equal(At(15, 0), Thinning.Due(At(14, 5), At(10, 0), At(23, 0)));
    }

    private static Thinning.Piece P(string table, int day, string project, double bytes) => new(table, At(0, 0).AddDays(day - 31), project, bytes);

    [Fact]
    public void The_largest_project_gives_first_and_ordinary_traces_go_before_logs()
    {
        Thinning.Piece[] all = [P("logs", 20, "loud", 50), P("spans-", 20, "loud", 10), P("spans", 20, "loud", 5), P("logs", 21, "loud", 50), P("logs", 10, "quiet", 30), P("logs", 31, "loud", 100)];
        Assert.Equal([all[1]], Thinning.Give(all, 8, new Dictionary<string, double>(), At(0, 0)));
        Assert.Equal([all[1], all[2], all[0]], Thinning.Give(all, 60, new Dictionary<string, double>(), At(0, 0)));
        // Bugün silinmez; büyük projenin verecek eskisi kalmayınca sıra diğerine gelir
        Assert.Equal([all[1], all[2], all[0], all[3], all[4]], Thinning.Give(all, 1000, new Dictionary<string, double>(), At(0, 0)));
        Assert.Equal([all[4]], Thinning.Give(all, 0, new Dictionary<string, double> { ["quiet"] = 10 }, At(0, 0)));
        Assert.Empty(Thinning.Give(all, 0, new Dictionary<string, double> { ["quiet"] = 40 }, At(0, 0)));
    }
}

public class ExactIncreaseTests
{
    /// <summary>Ölçümler dakikada bir, sorgu son ölçümün anında; önek "|" pencereden önceki son ölçümden sonra gelir.</summary>
    [Theory]
    [InlineData("", "3 5 5 9", 9)] // sıfırdan doğmuş
    [InlineData("", "4", 4)] // tek ölçüm: ilk hata o anda gelmiştir
    [InlineData("", "5000 5002 5002 5009", 9)] // çalışan sayaç sonradan görülmüş
    [InlineData("104", "110 110 111 115 120", 16)]
    [InlineData("100", "110 2 4 4 6", 16)] // sayaç sıfırlandı
    [InlineData("7", "7 7 7 7 7", 0)]
    public void Exact_increase(string before, string inside, double want)
    {
        double[] Of(string s) => [.. s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(double.Parse)];
        double[] a = Of(before), b = Of(inside);
        const long end = 1_800_000_000_000;
        long[] t = [.. a.Concat(b).Select((_, i) => end - (a.Length + b.Length - 1 - i) * 60_000L)];
        Assert.Equal([want], Ask("increase_exact(x[5m])", end, t, [.. a, .. b]));
    }

    [Fact]
    public void Exact_increase_starts_from_the_last_sample_even_after_a_silence()
    {
        const long end = 1_800_000_000_000;
        Assert.Equal([10d], Ask("increase_exact(x[5m])", end, [end - 45 * 60_000, end - 60_000, end], [12, 20, 22]));
    }

    private static double[] Ask(string q, long end, long[] t, double[] v)
    {
        var n = PromParser.Parse(q);
        var e = new PromEngine(end, end, 0, 300_000, default);
        foreach (var (s, from, to) in e.Needs(n))
        {
            var keep = Enumerable.Range(0, t.Length).Where(i => t[i] > from && t[i] <= to).ToArray();
            s.Data = [new Series(new([new("__name__", "x")]), [.. keep.Select(i => t[i])], [.. keep.Select(i => v[i])])];
        }
        return [.. e.Vector(n, end).Select(s => s.V)];
    }

    [Fact]
    public void A_series_has_the_same_id_whatever_the_order_of_its_labels()
    {
        ulong Id(params string[] l) => LogServer.Ingest.SeriesLimit.Id("m", "s", "", "h", l.Chunk(2).ToDictionary(x => x[0], x => x[1]));
        Assert.Equal(Id("a", "1", "b", "2"), Id("b", "2", "a", "1"));
        Assert.NotEqual(Id("a", "1"), Id("a", "2"));
    }

    [Theory]
    [InlineData("sum_over_time(x[30d])", 0, 2_592_000)] // tek an: bütün pencere tek dilim
    [InlineData("sum_over_time(x[1d])", 3600, 3600)]
    [InlineData("max_over_time(x[1h])", 86400, 3600)]
    [InlineData("avg_over_time(x[90m])", 3600, 1800)]
    [InlineData("sum_over_time(x[1h])", 60, 0)] // dilim ölçümden seyrek değil
    [InlineData("sum_over_time(x[1h] @ end())", 60, 3600)]
    [InlineData("rate(x[1d])", 3600, 0)]
    [InlineData("quantile_over_time(0.5, x[1d])", 3600, 0)]
    public void Long_windows_are_cut_into_whole_slices(string q, int step, int seconds)
    {
        var c = (Call)PromParser.Parse(q);
        Assert.Equal(seconds * 1000L, PromEngine.Slice(c.Name, (Select)c.Args[^1], step * 1000L));
    }
}
