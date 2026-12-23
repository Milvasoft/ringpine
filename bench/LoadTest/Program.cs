// Yük üretir ve kaybı ölçer. Her satırın sırası bellidir; sunucunun "aldım" dediği her satır veritabanında tam bir kez olmalıdır.
//   LoadTest URL ANAHTAR SATIR [işçi=8] [parti=1000] [satır/sn sınırı=0] [ch=http://…?user=…&password=…] [db=logs]
// Gönderim hatasında SDK'lar gibi davranır: aynı partiyi, sunucunun söylediği süre kadar bekleyip yeniden yollar.
using System.Buffers; using System.Diagnostics; using System.Globalization; using System.IO.Compression; using System.Net.Http.Headers; using System.Text;
var url = args[0].TrimEnd('/'); var key = args[1]; long rows = long.Parse(args[2], CultureInfo.InvariantCulture);
int workers = args.Length > 3 ? int.Parse(args[3]) : 8, batch = args.Length > 4 ? int.Parse(args[4]) : 1000, rate = args.Length > 5 ? int.Parse(args[5]) : 0;
var ch = args.Length > 6 ? args[6] : null; var db = args.Length > 7 ? args[7] : "logs";
var run = "load-" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString("x");
using var http = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = workers, ConnectTimeout = TimeSpan.FromSeconds(3) }) { Timeout = TimeSpan.FromSeconds(60) };
long next = 0, bytes = 0, busy = 0, broken = 0, accepted = 0; var latency = new List<double>(); var sw = Stopwatch.StartNew();
string[] services = ["gateway", "checkout", "orders", "inventory", "payment", "shipping", "catalog", "auth"], paths = ["/checkout", "/products", "/login", "/orders", "/cart"];
await Task.WhenAll(Enumerable.Range(0, workers).Select(w => Task.Run(async () =>
{
    var r = new Random(w); var ms = new MemoryStream(); var mine = new List<double>();
    while (true)
    {
        var from = Interlocked.Add(ref next, batch) - batch; if (from >= rows) break;
        var to = Math.Min(from + batch, rows);
        if (rate > 0) { var due = from / (double)rate * 1000 - sw.ElapsedMilliseconds; if (due > 1) await Task.Delay((int)due); }
        ms.SetLength(0);
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, true)) using (var o = new StreamWriter(gz, new UTF8Encoding(false), 65536))
            for (var i = from; i < to; i++) Line(o, r, i);
        Interlocked.Add(ref bytes, ms.Length); var id = Guid.NewGuid().ToString("N");
        for (var wait = 250; ; wait = Math.Min(wait * 2, 4000))
        {
            var t = Stopwatch.GetTimestamp();
            try
            {
                using var c = new ByteArrayContent(ms.GetBuffer(), 0, (int)ms.Length); c.Headers.ContentEncoding.Add("gzip"); c.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.serilog.clef");
                using var q = new HttpRequestMessage(HttpMethod.Post, url + "/ingest") { Content = c }; q.Headers.Add("X-Api-Key", key); q.Headers.Add("X-Batch-Id", id);
                using var a = await http.SendAsync(q);
                if (a.IsSuccessStatusCode) { mine.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds); Interlocked.Add(ref accepted, to - from); break; }
                if ((int)a.StatusCode is not (429 or 503)) throw new InvalidOperationException($"{(int)a.StatusCode} {await a.Content.ReadAsStringAsync()}");
                Interlocked.Increment(ref busy); wait = Math.Max(wait, (int)(a.Headers.RetryAfter?.Delta?.TotalMilliseconds ?? 0));
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException) { Interlocked.Increment(ref broken); }
            await Task.Delay(wait);
        }
    }
    lock (latency) latency.AddRange(mine);
})));
var s = sw.Elapsed.TotalSeconds; latency.Sort(); double P(double p) => latency.Count == 0 ? 0 : latency[(int)(p * (latency.Count - 1))];
Console.WriteLine($"{run}: {accepted:N0} satır, {s:F1} sn, {accepted / s:N0} satır/sn, {bytes / 1e6:F0} MB gzip | cevap p50 {P(.5):F0} ms, p99 {P(.99):F0} ms, en çok {P(1):F0} ms | meşgul (429/503) {busy}, kopan bağlantı {broken}");
if (ch is null) return 0;
for (var wait = Stopwatch.StartNew(); ; await Task.Delay(1000))
{
    string text;
    try { using var a = await http.PostAsync(ch, new StringContent($"SELECT count(), uniqExact(attrs['Seq']) FROM {db}.logs WHERE attrs['Run'] = '{run}'")); text = await a.Content.ReadAsStringAsync(); if (!a.IsSuccessStatusCode) text = "0\t0"; } catch (HttpRequestException) { text = "0\t0"; }
    var n = text.Trim().Split('\t').Select(x => long.Parse(x, CultureInfo.InvariantCulture)).ToArray();
    if (n[1] < rows && wait.Elapsed < TimeSpan.FromMinutes(5)) continue;
    var ok = n[0] == rows && n[1] == rows;
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} veritabanında {n[0]:N0} satır, {n[1]:N0} farklı; gönderimin bitişinden {wait.Elapsed.TotalSeconds:F0} sn sonra. Kayıp {rows - n[1]:N0}, çift {n[0] - n[1]:N0}");
    return ok ? 0 : 1;
}

void Line(StreamWriter o, Random r, long i)
{
    var svc = services[r.Next(services.Length)]; var k = r.Next(100);
    o.Write("{\"@t\":\""); o.Write(DateTime.UtcNow.ToString("O")); o.Write("\",\"Service\":\""); o.Write(svc); o.Write("\",\"Env\":\"prod\",\"Host\":\""); o.Write(svc); o.Write('-'); o.Write(r.Next(1, 9)); o.Write("\",\"Version\":\"1.4.2\",\"@tr\":\""); o.Write(r.NextInt64().ToString("x16")); o.Write(r.NextInt64().ToString("x16")); o.Write("\",\"Run\":\""); o.Write(run); o.Write("\",\"Seq\":"); o.Write(i);
    if (k < 60) { o.Write(",\"@mt\":\"HTTP {Method} {Path} responded {StatusCode} in {Elapsed} ms\",\"Method\":\"GET\",\"Path\":\""); o.Write(paths[r.Next(paths.Length)]); o.Write("\",\"StatusCode\":200,\"Elapsed\":"); o.Write(r.Next(5, 900)); }
    else if (k < 85) { o.Write(",\"@m\":\"Reserved "); o.Write(r.Next(9)); o.Write(" items for order "); o.Write(r.Next(1000000)); o.Write(" of user"); o.Write(r.Next(5000)); o.Write("@example.com\""); }
    else if (k < 97) { o.Write(",\"@mt\":\"Order {OrderId} saved\",\"OrderId\":"); o.Write(r.Next(1000000)); }
    else { o.Write(",\"@l\":\"Error\",\"@mt\":\"Bank {Bank} did not answer\",\"Bank\":\"north\",\"@x\":\"System.TimeoutException: The operation has timed out.\\n   at Shop.Payment.BankClient.Charge(Order o) in /src/Payment/BankClient.cs:line 77\\n   at Shop.Payment.Endpoint.Handle(Request r) in /src/Payment/Endpoint.cs:line 21\""); }
    o.Write("}\n");
}
