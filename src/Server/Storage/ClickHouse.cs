using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace LogServer.Storage;

/// <summary>ClickHouse'un döndürdüğü hata. <see cref="Permanent"/> ise aynı veriyi yeniden göndermek işe yaramaz.</summary>
public sealed class ClickHouseException(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
    public bool Permanent => Code is 6 or 26 or 27 or 33 or 41 or 53 or 72 or 117 or 130 or 131;
    public bool TimedOut => Code is 159 or 160;
    public bool OutOfMemory => Code is 241;
}

/// <summary>ClickHouse HTTP istemcisi. Değerler her zaman parametre olarak gider, SQL metnine eklenmez.</summary>
public sealed class ClickHouse(Settings settings)
{
    private readonly Settings _s = settings;
    private readonly HttpClient _http = new(new SocketsHttpHandler { MaxConnectionsPerServer = 64, PooledConnectionLifetime = TimeSpan.FromMinutes(5), AutomaticDecompression = DecompressionMethods.GZip, ConnectTimeout = TimeSpan.FromSeconds(5) }) { Timeout = TimeSpan.FromMinutes(2) };

    public string Db => _s.Database;

    private HttpRequestMessage Request(string query, HttpContent content)
    {
        var r = new HttpRequestMessage(HttpMethod.Post, _s.ClickHouseUrl + "/?" + query) { Content = content };
        r.Headers.TryAddWithoutValidation("X-ClickHouse-User", _s.ClickHouseUser);
        if (_s.ClickHousePassword.Length > 0) r.Headers.TryAddWithoutValidation("X-ClickHouse-Key", _s.ClickHousePassword);
        return r;
    }

    private static async Task Check(HttpResponseMessage r, CancellationToken ct)
    {
        if (r.IsSuccessStatusCode) return;
        var body = await r.Content.ReadAsStringAsync(ct);
        var code = r.Headers.TryGetValues("X-ClickHouse-Exception-Code", out var h) && int.TryParse(h.First(), out var c) ? c : 0;
        throw new ClickHouseException(code, body.Length > 1000 ? body[..1000] : body);
    }

    public async Task Execute(string sql, CancellationToken ct = default, string extra = "", IReadOnlyDictionary<string, object>? args = null)
    {
        using var q = Request("wait_end_of_query=1" + extra + Args(args), new StringContent(sql));
        using var r = await _http.SendAsync(q, ct);
        await Check(r, ct);
    }

    /// <summary>Sorgular girişten ayrı sınırlarla çalışır: süre, bellek ve iş parçacığı tavanı vardır.</summary>
    public async Task<List<JsonElement>> Query(string sql, IReadOnlyDictionary<string, object>? args = null, CancellationToken ct = default, int seconds = 20)
    {
        var u = new StringBuilder("output_format_json_quote_64bit_integers=1&output_format_json_quote_denormals=0&date_time_output_format=iso&wait_end_of_query=1&enable_http_compression=1&readonly=2&cancel_http_readonly_queries_on_client_close=1");
        u.Append("&max_execution_time=").Append(seconds).Append("&max_memory_usage=2000000000&max_bytes_before_external_group_by=800000000&max_bytes_before_external_sort=800000000&priority=2");
        u.Append(Args(args));
        using var q = Request(u.ToString(), new StringContent(sql + " FORMAT JSON"));
        q.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
        using var r = await _http.SendAsync(q, HttpCompletionOption.ResponseHeadersRead, ct);
        await Check(r, ct);
        await using var s = await r.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(s, cancellationToken: ct);
        return doc.RootElement.GetProperty("data").EnumerateArray().Select(e => e.Clone()).ToList();
    }

    private static string Args(IReadOnlyDictionary<string, object>? args) => args is null ? "" : string.Concat(args.Select(a => $"&param_{a.Key}={Uri.EscapeDataString(Param(a.Value))}"));

    /// <summary>Büyük sonucu belleğe almadan karşıya aktarır. Akış ortasında çıkan hata, bağlantıyı yarıda keser.</summary>
    public async Task Stream(string sql, IReadOnlyDictionary<string, object> args, Stream to, int seconds, Func<Task> before, CancellationToken ct)
    {
        using var q = Request($"readonly=2&output_format_json_quote_64bit_integers=1&output_format_json_quote_denormals=0&date_time_output_format=iso&http_write_exception_in_output_format=0&max_execution_time={seconds}&max_memory_usage=2000000000&priority=3&cancel_http_readonly_queries_on_client_close=1" + Args(args), new StringContent(sql));
        using var r = await _http.SendAsync(q, HttpCompletionOption.ResponseHeadersRead, ct);
        await Check(r, ct);
        await before();
        await using var s = await r.Content.ReadAsStreamAsync(ct);
        await s.CopyToAsync(to, ct);
    }

    private static string Param(object v) => v switch
    {
        DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture),
        string s => s.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\0", "\\0"),
        IEnumerable<string> l => "[" + string.Join(',', l.Select(x => "'" + x.Replace("\\", "\\\\").Replace("'", "\\'").Replace("\t", "\\t").Replace("\n", "\\n").Replace("\r", "\\r") + "'")) + "]",
        IEnumerable<ulong> l => "[" + string.Join(',', l) + "]",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? "",
    };

    /// <summary>Bir partiyi tek blok olarak yazar. Aynı token ikinci kez gelirse ClickHouse onu yok sayar.</summary>
    public async Task Insert(string table, string columns, HttpContent rows, string token, CancellationToken ct)
    {
        var sql = Uri.EscapeDataString($"INSERT INTO {Db}.{table} ({columns}) FORMAT RowBinary");
        using var q = Request($"query={sql}&insert_deduplication_token={Uri.EscapeDataString(token)}&insert_deduplicate=1&deduplicate_blocks_in_dependent_materialized_views=1&async_insert=0&input_format_parallel_parsing=0&max_insert_block_size=20000000&max_partitions_per_insert_block=5000&wait_end_of_query=1&http_max_field_value_size=1048576", rows);
        using var r = await _http.SendAsync(q, ct);
        await Check(r, ct);
    }

    public async Task<bool> Ping(CancellationToken ct = default)
    {
        try { using var q = Request("query=SELECT%201", new StringContent("")); using var r = await _http.SendAsync(q, ct); return r.IsSuccessStatusCode; }
        catch (HttpRequestException) { return false; }
    }
}
