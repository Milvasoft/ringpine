using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using LogServer.Access;
using LogServer.Query;
using LogServer.Storage;

namespace LogServer.Alerts;

public sealed record NoticePattern(string Id, string Template, long Count, string Version, string ExceptionType);

/// <param name="Project">Boş: hazır proje, "*": birden çok projeyi ilgilendiren bildirim.</param>
/// <param name="Unit">Metriğin birimi; sayaçlarda sonunda "/min" olur.</param>
/// <param name="For">Doluysa yalnızca bu kullanıcı görür.</param>
/// <param name="Problem">Sunucu sorunlarında: database, queue, rejected, channel.</param>
public sealed record NoticeData(string Rule, string Kind, string Service = "", string Env = "", string Query = "", double Count = 0, double Threshold = 0, int Minutes = 0, NoticePattern[]? Patterns = null, string Sample = "", string Problem = "", string Host = "", string Detail = "", DateTime? From = null, DateTime? To = null, string[]? Channels = null, string Project = "", string Metric = "", string Agg = "", string Unit = "", string For = "");

/// <param name="Kind">alert ya da system</param>
/// <param name="Status">firing, resolved ya da event (tek seferlik)</param>
public sealed record Notice(string Id, DateTime Ts, string RuleId, string Kind, string Status, NoticeData Data);

/// <summary>Bildirim kayıtları. Veritabanı kapalıyken bellekte bekler, açılınca yazılır.</summary>
public sealed class Notices(ClickHouse ch, ILogger<Notices> log)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { Encoder = Json.Relaxed.Encoder };
    private readonly ClickHouse _ch = ch;
    private readonly ILogger<Notices> _log = log;
    private const string ForMe = "JSONExtractString(data, 'for') IN ('', {me:String})";
    private readonly ConcurrentQueue<Notice> _waiting = new();

    public async Task Add(Notice n) { _waiting.Enqueue(n); await Flush(); }

    public async Task Flush()
    {
        while (_waiting.TryPeek(out var n))
        {
            var row = JsonSerializer.Serialize(new { id = n.Id, ts = n.Ts.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture), rule = n.RuleId, kind = n.Kind, status = n.Status, project = n.Kind == "system" ? "*" : n.Data.Project, service = n.Data.Service, data = JsonSerializer.Serialize(n.Data, Web) }, Json.Relaxed);
            try { await _ch.Execute($"INSERT INTO {_ch.Db}.notices (id, ts, rule, kind, status, project, service, data) FORMAT JSONEachRow\n{row}"); _waiting.TryDequeue(out _); }
            catch (Exception e) when (e is ClickHouseException or HttpRequestException or TaskCanceledException) { _log.LogWarning("Notice waits for the database: {Error}", e.Message.Split('\n')[0]); while (_waiting.Count > 500) _waiting.TryDequeue(out _); return; }
        }
    }

    public async Task<List<object>> List(string[] kinds, Scope scope, string me, DateTime? before, int limit, CancellationToken ct)
    {
        var a = new Dictionary<string, object> { ["k"] = kinds, ["me"] = me, ["b"] = before ?? DateTime.UtcNow.AddMinutes(1) };
        var rows = await _ch.Query($"SELECT id, ts, rule, kind, status, data FROM {_ch.Db}.notices FINAL WHERE kind IN {{k:Array(String)}} AND {scope.Sql(a)} AND {ForMe} AND ts < {{b:DateTime64(3, 'UTC')}} ORDER BY ts DESC, id DESC LIMIT {Math.Clamp(limit, 1, 200)}", a, ct);
        return rows.Select(r => (object)new { id = LogQueries.Str(r, "id"), ts = r.GetProperty("ts"), rule = LogQueries.Str(r, "rule"), kind = LogQueries.Str(r, "kind"), status = LogQueries.Str(r, "status"), data = JsonSerializer.Deserialize<JsonElement>(LogQueries.Str(r, "data")) }).ToList();
    }

    public async Task<long> Unread(string[] kinds, Scope scope, string me, DateTime since, CancellationToken ct)
    {
        var a = new Dictionary<string, object> { ["k"] = kinds, ["me"] = me, ["s"] = since };
        return (long)LogQueries.Num((await _ch.Query($"SELECT count() AS n FROM {_ch.Db}.notices FINAL WHERE kind IN {{k:Array(String)}} AND {scope.Sql(a)} AND {ForMe} AND status != 'resolved' AND ts > {{s:DateTime64(3, 'UTC')}}", a, ct))[0], "n");
    }

    /// <summary>Kural başına son durum ve zamanı.</summary>
    public async Task<Dictionary<string, (string Status, DateTime Ts)>> States(CancellationToken ct) =>
        (await _ch.Query($"SELECT rule, argMax(status, ts) AS s, max(ts) AS last FROM {_ch.Db}.notices WHERE rule != '' GROUP BY rule", null, ct)).ToDictionary(r => LogQueries.Str(r, "rule"), r => (LogQueries.Str(r, "s"), LogQueries.Time(r, "last")));

    /// <summary>Son bildirimlerde geçen kalıplar; aynı hata için ikinci kez haber verilmez.</summary>
    public async Task<HashSet<string>> Told(string rule, DateTime since, CancellationToken ct)
    {
        var rows = await _ch.Query($"SELECT data FROM {_ch.Db}.notices WHERE rule = {{r:String}} AND ts > {{s:DateTime64(3, 'UTC')}}", new Dictionary<string, object> { ["r"] = rule, ["s"] = since }, ct);
        return [.. rows.Select(r => JsonSerializer.Deserialize<NoticeData>(LogQueries.Str(r, "data"), Web)!).SelectMany(d => (d.Patterns ?? []).Select(p => $"{d.Project}|{d.Env}|{d.Service}|{p.Id}"))];
    }
}
