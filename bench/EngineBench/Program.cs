// Aday log motorlarini ayni veriyle olcer: load (yazma), query (okuma), mixed (yazarken okuma).
// Kullanim: dotnet run -c Release -- <vl|ch> <load|query|mixed> [satir]
using System.Buffers; using System.Diagnostics; using System.Globalization; using System.Text; using System.Text.Json;
var engine = args[0]; var mode = args[1]; long rows = args.Length > 2 ? long.Parse(args[2]) : 10_000_000;
var vl = Environment.GetEnvironmentVariable("VL") ?? "http://ringpine-bench-vl:9428"; var ch = (Environment.GetEnvironmentVariable("CH") ?? "http://ringpine-bench-ch:8123") + "/?user=bench&password=bench";
var http = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = 32 }) { Timeout = TimeSpan.FromMinutes(5) };
var end = File.Exists("data/end") ? DateTime.Parse(File.ReadAllText("data/end"), null, DateTimeStyles.RoundtripKind) : DateTime.UtcNow;
if (mode == "load" && !File.Exists("data/end")) File.WriteAllText("data/end", end.ToString("O"));
string Iso(DateTime d) => d.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ"); string Sql(DateTime d) => $"toDateTime64('{d:yyyy-MM-dd HH:mm:ss}',9,'UTC')";
async Task<string> Post(string url, HttpContent c) { using var r = await http.PostAsync(url, c); var s = await r.Content.ReadAsStringAsync(); if (!r.IsSuccessStatusCode) throw new($"{(int)r.StatusCode} {s[..Math.Min(400, s.Length)]}"); return s; }
Task<string> Ch(string q) => Post(ch, new StringContent(q));
Task<string> Vl(string q) => Post(vl + "/select/logsql/query", new FormUrlEncodedContent([new("query", q)]));

async Task Load(long n, DateTime from, DateTime to, bool report)
{
    const int W = 6; int batch = engine == "ch" ? 50_000 : 20_000; long next = 0, bytes = 0; var sw = Stopwatch.StartNew();
    await Task.WhenAll(Enumerable.Range(0, W).Select(w => Task.Run(async () =>
    {
        var buf = new ArrayBufferWriter<byte>(32 << 20);
        while (true)
        {
            var s = Interlocked.Add(ref next, batch) - batch; if (s >= n) break; var e = Math.Min(s + batch, n); buf.ResetWrittenCount();
            Gen.Write(buf, s, e, n, from, to, engine == "ch"); Interlocked.Add(ref bytes, buf.WrittenCount);
            var c = new ReadOnlyMemoryContent(buf.WrittenMemory);
            if (engine == "ch") await Post(ch + "&date_time_input_format=best_effort&query=" + Uri.EscapeDataString("INSERT INTO logs FORMAT JSONEachRow"), c);
            else await Post(vl + "/insert/jsonline?_stream_fields=service,host,env&_time_field=ts&_msg_field=msg", c);
        }
    })));
    if (report) Console.WriteLine($"{engine} yazma: {n:N0} satir, {bytes / 1e9:F2} GB JSON, {sw.Elapsed.TotalSeconds:F1} sn, {n / sw.Elapsed.TotalSeconds:N0} satir/sn, {bytes / 1e6 / sw.Elapsed.TotalSeconds:F0} MB/sn");
}
async Task Queries()
{
    var a = end.AddHours(-24); var dep = end.AddHours(-1); var probe = rows / 2 / 6; var trace = Gen.Trace(probe); var t = $"_time:[{Iso(a)}, {Iso(end)}] ";
    var w = $"ts>={Sql(a)} AND ts<={Sql(end)}";
    (string, string, string)[] qs = [
      ("24s histogram (5dk, seviye)", t + "| stats by (_time:5m, level) count() n", $"SELECT toStartOfFiveMinutes(ts) b,level,count() FROM logs WHERE {w} GROUP BY b,level"),
      ("nadir kelime (tek siparis)", t + $"\"ORD-{Gen.Order(rows / 3)}\" | limit 100", $"SELECT * FROM logs WHERE {w} AND hasAllTokens(msg,['ORD','{Gen.Order(rows / 3)}']) LIMIT 100"),
      ("trace_id ile getir", t + $"trace_id:=\"{trace}\"", $"SELECT * FROM logs WHERE {w} AND trace_id='{trace}'"),
      ("ifade sayimi", t + "\"connection reset by peer\" | count() n", $"SELECT count() FROM logs WHERE {w} AND hasAllTokens(msg,['connection','reset','by','peer']) AND position(msg,'connection reset by peer')>0"),
      ("yaygin kelime sayimi", t + "timeout | count() n", $"SELECT count() FROM logs WHERE {w} AND hasToken(msg,'timeout')"),
      ("son 200 hata, tek servis", t + "{service=\"checkout\"} level:=error | sort by (_time desc) limit 200", $"SELECT * FROM logs WHERE {w} AND service='checkout' AND level='error' ORDER BY ts DESC LIMIT 200"),
      ("oznitelik suzme", t + "status_code:>=500 | stats by (service) count() n", $"SELECT service,count() FROM logs WHERE {w} AND toUInt16OrZero(attrs['status_code'])>=500 GROUP BY service"),
      ("deploy sonrasi yeni kaliplar", t + $"level:in(error,fatal) | stats by (tmpl) count() n, min(_time) f, max(_time) l | filter f:>=\"{Iso(dep)}\"", $"SELECT tmpl,count() n,min(ts) f,max(ts) FROM logs WHERE {w} AND level IN ('error','fatal') GROUP BY tmpl HAVING f>={Sql(dep)}"),
    ];
    foreach (var (name, lq, sq) in qs)
    {
        var ms = new List<double>(); var lines = 0; var first = "";
        for (var i = 0; i < 6; i++) { var sw = Stopwatch.StartNew(); var r = engine == "vl" ? await Vl(lq) : await Ch(sq + " FORMAT JSONEachRow"); ms.Add(sw.Elapsed.TotalMilliseconds); lines = r.Count(c => c == '\n'); first = r.Split('\n')[0]; }
        var cold = ms[0]; ms.RemoveAt(0); ms.Sort();
        Console.WriteLine($"  {name,-30} ilk {cold,7:F0} ms  ortanca {ms[2],7:F0} ms  {lines} satir  {(first.Length < 60 ? first : "")}");
    }
}
if (mode == "gen") { var sw = Stopwatch.StartNew(); var b = new ArrayBufferWriter<byte>(32 << 20); Gen.Write(b, 0, 200_000, rows, end.AddHours(-24), end, false); Console.WriteLine($"uretici tek cekirdek: {200_000 / sw.Elapsed.TotalSeconds:N0} satir/sn, {b.WrittenCount / 200_000} bayt/satir"); }
else if (mode == "load")
{
    if (engine == "ch")
    {
        await Ch("DROP TABLE IF EXISTS logs SYNC");
        await Ch("""
        CREATE TABLE logs (ts DateTime64(9,'UTC') CODEC(Delta(8),ZSTD(1)), service LowCardinality(String), env LowCardinality(String), host LowCardinality(String), level LowCardinality(String), tmpl UInt64 CODEC(ZSTD(1)), trace_id String CODEC(ZSTD(1)), msg String CODEC(ZSTD(1)), attrs Map(LowCardinality(String),String) CODEC(ZSTD(1)),
        INDEX i_trace trace_id TYPE bloom_filter(0.001) GRANULARITY 1, INDEX i_msg msg TYPE text(tokenizer=splitByNonAlpha))
        ENGINE=MergeTree PARTITION BY toDate(ts) ORDER BY (toStartOfFiveMinutes(ts),service,ts)
        """);
    }
    await Load(rows, end.AddHours(-24), end, true);
}
else if (mode == "query") await Queries();
else { using var cts = new CancellationTokenSource(); var bg = Load(rows / 2, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow, true); await Task.Delay(1500); await Queries(); Console.WriteLine("  yazma sorgu bitince suruyor muydu: " + !bg.IsCompleted); await bg; }

static class Gen
{
    static readonly string[] Svc = ["checkout", "payment", "catalog", "gateway", "identity", "inventory", "shipping", "notification", "search", "pricing", "reporting", "worker"];
    static readonly (string lvl, string msg)[] T = [
      ("info", "HTTP GET {p} responded {s} in {d} ms"), ("info", "HTTP POST {p} responded {s} in {d} ms"), ("info", "Order ORD-{o} created for user {u}"), ("info", "Payment for order ORD-{o} captured, amount {d}.90 TRY"),
      ("debug", "Cache hit for key product:{u}"), ("debug", "Executing DbCommand [Parameters=[@id='{u}'], CommandTimeout=30] SELECT id, name, price FROM products WHERE id = @id"), ("debug", "Published message OrderCreated {o} to exchange orders"),
      ("info", "User {u} signed in from 10.{a}.{b}.{c}"), ("info", "Stock for SKU-{u} updated from {a} to {b}"), ("info", "Consumer processed OrderCreated {o} in {d} ms"), ("debug", "Token validated for user {u}"), ("info", "Shipment {o} handed to carrier"),
      ("warn", "Slow query took {d} ms on table orders"), ("warn", "Retry {a} for payment provider call, timeout after {d} ms"), ("warn", "Rate limit close for tenant {u}: {a} of 100"),
      ("error", "Payment provider call failed for order ORD-{o}: connection reset by peer"), ("error", "Unhandled exception while processing order ORD-{o}\nSystem.NullReferenceException: Object reference not set to an instance of an object.\n   at Shop.Checkout.CartService.ApplyCoupon(Cart cart, String code) in /src/Checkout/CartService.cs:line 142\n   at Shop.Checkout.CheckoutHandler.Handle(CheckoutCommand cmd) in /src/Checkout/CheckoutHandler.cs:line 58"),
      ("error", "Deadlock found when trying to get lock for user {u}, transaction {o} rolled back"), ("fatal", "Out of memory while building report {o}") ];
    public const int NewTmpl = 99;
    static ulong Mix(ulong x) { x += 0x9E3779B97F4A7C15; x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9; x = (x ^ (x >> 27)) * 0x94D049BB133111EB; return x ^ (x >> 31); }
    public static string Trace(long group) => Mix((ulong)group * 7 + 1).ToString("x16") + Mix((ulong)group * 7 + 2).ToString("x16");
    public static long Order(long i) => 10_000_000 + (long)(Mix((ulong)i) % 90_000_000);
    public static void Write(ArrayBufferWriter<byte> buf, long s, long e, long n, DateTime from, DateTime to, bool nested)
    {
        using var j = new Utf8JsonWriter(buf, new JsonWriterOptions { SkipValidation = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }); var span = (to - from).Ticks; var sb = new StringBuilder(512);
        for (var i = s; i < e; i++)
        {
            var r = Mix((ulong)i); var k = (int)(r % 1000); var ti = k < 960 ? (int)(r >> 12) % 12 : k < 985 ? 12 + (int)(r >> 12 & 0xffff) % 3 : k < 999 ? 15 + (int)(r >> 12 & 0xffff) % 3 : 18; ti = Math.Abs(ti);
            var ts = from.AddTicks((long)((double)i / n * span)); ulong tid = (ulong)ti + 1; var (lvl, msg) = T[ti];
            if (i > n - n / 48 && r % 5000 == 7) { tid = NewTmpl; lvl = "error"; msg = "Coupon table missing column discount_v2 for order ORD-{o}"; }
            var svc = Svc[(r >> 40) % 12]; var st = lvl is "error" or "fatal" ? 500 + (int)(r >> 20) % 4 : r % 50 == 0 ? 404 : 200; st = Math.Abs(st); var dms = (r >> 24) % 900;
            sb.Clear().Append(msg).Replace("{p}", "/api/" + svc + "/" + (r >> 30) % 5000).Replace("{s}", st.ToString()).Replace("{d}", dms.ToString()).Replace("{o}", Order(i).ToString()).Replace("{u}", ((r >> 33) % 200_000).ToString()).Replace("{a}", ((r >> 8) % 256).ToString()).Replace("{b}", ((r >> 16) % 256).ToString()).Replace("{c}", ((r >> 24) % 256).ToString());
            j.WriteStartObject(); j.WriteString("ts"u8, ts.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ")); j.WriteString("service"u8, svc); j.WriteString("env"u8, "prod"); j.WriteString("host"u8, svc + "-" + (r >> 50) % 8); j.WriteString("level"u8, lvl); j.WriteNumber("tmpl"u8, tid); j.WriteString("trace_id"u8, Trace(i / 6)); j.WriteString("msg"u8, sb.ToString());
            if (nested) j.WriteStartObject("attrs"u8);
            j.WriteString("status_code"u8, st.ToString()); j.WriteString("duration_ms"u8, dms.ToString()); j.WriteString("user_id"u8, ((r >> 33) % 200_000).ToString()); j.WriteString("version"u8, "1.4." + (i > n - n / 24 ? 1 : 0)); j.WriteString("thread"u8, ((r >> 45) % 64).ToString());
            if (nested) j.WriteEndObject(); j.WriteEndObject(); j.Flush(); buf.Write("\n"u8); j.Reset();
        }
    }
}
