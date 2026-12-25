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
/// <param name="Silenced">Bakım zamanının adı; doluysa bildirim yalnızca kaydedildi, gönderilmedi.</param>
/// <param name="AckWithin">Bu kadar dakikada üstlenilmezse ikinci kanala gider; 0: üstlenme beklenmez.</param>
/// <param name="Ai">Yeni hatada AI'ın kısa açıklaması; ayar kapalıysa boştur.</param>
/// <param name="Problem">Sunucu sorunlarında: database, queue, rejected, channel.</param>
public sealed record NoticeData(string Rule, string Kind, string Service = "", string Env = "", string Query = "", double Count = 0, double Threshold = 0, int Minutes = 0, NoticePattern[]? Patterns = null, string Sample = "", string Problem = "", string Host = "", string Detail = "", DateTime? From = null, DateTime? To = null, string[]? Channels = null, string Project = "", string Metric = "", string Agg = "", string Unit = "", string For = "", string Silenced = "", int AckWithin = 0, string Ai = "");

/// <param name="Kind">alert ya da system</param>
/// <param name="Status">firing, resolved ya da event (tek seferlik)</param>
public sealed record Notice(string Id, DateTime Ts, string RuleId, string Kind, string Status, NoticeData Data);

/// <summary>Bir kişinin zili: nereye kadar okudu, tek tek neleri okudu, nereye kadar sildi. Kayıtlar ortaktır; başkasının listesi ve uyarı geçmişi değişmez.</summary>
public sealed record Seen(DateTime Read, string[] Ids, DateTime Cleared)
{
    public DateTime Since => Read > Cleared ? Read : Cleared;
}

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
            try { await _ch.Execute($"INSERT INTO {_ch.Db}.notices (id, ts, rule, kind, status, project, service, data) FORMAT JSONEachRow\n{row}"); Done(n); }
            catch (Exception e) when (e is ClickHouseException or HttpRequestException or TaskCanceledException) { _log.LogWarning("Notice waits for the database: {Error}", e.Message.Split('\n')[0]); while (_waiting.Count > 500) _waiting.TryDequeue(out _); return; }
        }
    }

    /// <summary>Aynı anda iki yazan olabilir: baştaki artık başka bildirimse çıkarılmaz, yoksa yazılmadan düşerdi.</summary>
    private void Done(Notice n) { lock (_waiting) if (_waiting.TryPeek(out var head) && ReferenceEquals(head, n)) _waiting.TryDequeue(out _); }

    public async Task<List<object>> List(string[] kinds, Scope scope, string me, DateTime? before, int limit, Duty duty, CancellationToken ct, Seen? seen = null)
    {
        var a = new Dictionary<string, object> { ["k"] = kinds, ["me"] = me, ["b"] = before ?? DateTime.UtcNow.AddMinutes(1) };
        if (seen is not null) a["c"] = seen.Cleared;
        var rows = await _ch.Query($"SELECT id, ts, rule, kind, status, data FROM {_ch.Db}.notices FINAL WHERE kind IN {{k:Array(String)}} AND {scope.Sql(a)} AND {ForMe} AND ts < {{b:DateTime64(3, 'UTC')}}{(seen is null ? "" : " AND ts > {c:DateTime64(3, 'UTC')}")} ORDER BY ts DESC, id DESC LIMIT {Math.Clamp(limit, 1, 200)}", a, ct);
        var state = await duty.States([.. rows.Select(r => LogQueries.Str(r, "id"))], ct);
        var over = new HashSet<string>();
        // Yeniden eskiye gidilir: sonradan düzelen uyarı üstlenilmeyi beklemez
        bool Waits(JsonElement r) { var d = Read(LogQueries.Str(r, "data")); var k = $"{LogQueries.Str(r, "rule")}|{d.Problem}|{d.Host}"; if (LogQueries.Str(r, "status") != "resolved") return d.AckWithin > 0 && !over.Contains(k); over.Add(k); return false; }
        bool Fresh(JsonElement r) => seen is not null && LogQueries.Str(r, "status") != "resolved" && LogQueries.Time(r, "ts") > seen.Read && !seen.Ids.Contains(LogQueries.Str(r, "id"));
        return rows.Select(r => (object)new { fresh = Fresh(r), waits = Waits(r), ack = state.GetValueOrDefault(LogQueries.Str(r, "id")) is { } s ? new { s.By, s.At, s.Escalated, s.EscalatedAt } : null, id = LogQueries.Str(r, "id"), ts = r.GetProperty("ts"), rule = LogQueries.Str(r, "rule"), kind = LogQueries.Str(r, "kind"), status = LogQueries.Str(r, "status"), data = JsonSerializer.Deserialize<JsonElement>(LogQueries.Str(r, "data")) }).ToList();
    }

    public async Task<long> Unread(string[] kinds, Scope scope, string me, Seen seen, CancellationToken ct)
    {
        var a = new Dictionary<string, object> { ["k"] = kinds, ["me"] = me, ["s"] = seen.Since, ["r"] = seen.Ids.ToList() };
        return (long)LogQueries.Num((await _ch.Query($"SELECT count() AS n FROM {_ch.Db}.notices FINAL WHERE kind IN {{k:Array(String)}} AND {scope.Sql(a)} AND {ForMe} AND status != 'resolved' AND JSONExtractString(data, 'silenced') = '' AND ts > {{s:DateTime64(3, 'UTC')}} AND NOT has({{r:Array(String)}}, id)", a, ct))[0], "n");
    }

    internal static NoticeData Read(string data) => JsonSerializer.Deserialize<NoticeData>(data, Web)!;

    /// <param name="me">null: kişiye özel bildirimlere bakılmaz.</param>
    public async Task<Notice?> One(string id, string[] kinds, Scope scope, string? me, CancellationToken ct)
    {
        var a = new Dictionary<string, object> { ["i"] = id, ["k"] = kinds, ["me"] = me ?? "" };
        var r = await _ch.Query($"SELECT id, ts, rule, kind, status, data FROM {_ch.Db}.notices WHERE id = {{i:String}} AND kind IN {{k:Array(String)}} AND {scope.Sql(a)} AND {ForMe} LIMIT 1", a, ct);
        return r.Count == 0 ? null : new(id, LogQueries.Time(r[0], "ts"), LogQueries.Str(r[0], "rule"), LogQueries.Str(r[0], "kind"), LogQueries.Str(r[0], "status"), Read(LogQueries.Str(r[0], "data")));
    }

    /// <summary>Makine uyarıları makine başına ayrı açılır; ötekilerde kural tek parçadır.</summary>
    internal const string Part = "if(JSONExtractString(data, 'kind') = 'host', concat(JSONExtractString(data, 'problem'), '|', JSONExtractString(data, 'host')), '')";

    /// <summary>Kural başına son durum ve zamanı. Bir makinesi bile sorunluysa kural açıktır.</summary>
    public async Task<Dictionary<string, (string Status, DateTime Ts)>> States(CancellationToken ct) =>
        (await _ch.Query($"SELECT rule, {Part} AS part, argMax(status, ts) AS s, max(ts) AS last FROM {_ch.Db}.notices WHERE rule != '' GROUP BY rule, part", null, ct)).GroupBy(r => LogQueries.Str(r, "rule")).ToDictionary(g => g.Key, g =>
        {
            var last = g.MaxBy(r => LogQueries.Time(r, "last"));
            var hosts = LogQueries.Str(last, "part").Length > 0;
            return (hosts && g.Any(r => LogQueries.Str(r, "part").Length > 0 && LogQueries.Str(r, "s") == "firing") ? "firing" : LogQueries.Str(last, "s"), LogQueries.Time(last, "last"));
        });

    /// <summary>Bu sunucunun açık kalmış sorunları ve bakımda kaldığı için gönderilmemiş olanlar.</summary>
    public async Task<List<(string Problem, bool Silenced)>> Open(string rule, string host, CancellationToken ct)
    {
        await Flush();
        var rows = await _ch.Query($"SELECT JSONExtractString(data, 'problem') AS p, argMax(status, ts) AS s, argMax(JSONExtractString(data, 'silenced'), ts) AS q FROM {_ch.Db}.notices WHERE rule = {{r:String}} AND kind = 'system' AND status != 'event' AND JSONExtractString(data, 'host') = {{h:String}} GROUP BY p HAVING s = 'firing'", new Dictionary<string, object> { ["r"] = rule, ["h"] = host }, ct);
        return [.. rows.Select(r => (LogQueries.Str(r, "p"), LogQueries.Str(r, "q").Length > 0))];
    }

    /// <summary>Son bildirimlerde geçen kalıplar; aynı hata için ikinci kez haber verilmez.</summary>
    public async Task<HashSet<string>> Told(string rule, DateTime since, CancellationToken ct)
    {
        var rows = await _ch.Query($"SELECT data FROM {_ch.Db}.notices WHERE rule = {{r:String}} AND ts > {{s:DateTime64(3, 'UTC')}}", new Dictionary<string, object> { ["r"] = rule, ["s"] = since }, ct);
        return [.. rows.Select(r => JsonSerializer.Deserialize<NoticeData>(LogQueries.Str(r, "data"), Web)!).SelectMany(d => (d.Patterns ?? []).Select(p => $"{d.Project}|{d.Env}|{d.Service}|{p.Id}"))];
    }
}
