using System.Text.Json;
using LogServer.Storage;

namespace LogServer.Access;

/// <summary>İşlem kaydı. Yazılamazsa isteği düşürmez ama sunucu loguna yazar.</summary>
public sealed class Activity(ClickHouse ch, ILogger<Activity> log)
{
    private readonly ClickHouse _ch = ch;
    private readonly ILogger<Activity> _log = log;

    public Task Add(HttpContext c, string action, string target = "", string detail = "") => Add(c.Actor().Id, c.Actor().Name, Ip(c), action, target, detail, true);

    public async Task Add(string actor, string name, string ip, string action, string target, string detail, bool ok)
    {
        var row = JsonSerializer.Serialize(new { actor, actor_name = Cut(name), action, target = Cut(target), detail = Cut(detail), ip, ok = ok ? 1 : 0 }, Json.Relaxed);
        try { await _ch.Execute($"INSERT INTO {_ch.Db}.activity (actor, actor_name, action, target, detail, ip, ok) FORMAT JSONEachRow\n{row}"); }
        catch (Exception e) when (e is ClickHouseException or HttpRequestException or TaskCanceledException) { _log.LogWarning("Activity was not recorded: {Action} by {Actor}: {Error}", action, name, e.Message.Split('\n')[0]); }
    }

    public Task<List<JsonElement>> List(string? actor, string? action, DateTime? before, int limit, CancellationToken ct) =>
        _ch.Query($"SELECT ts, actor, actor_name, action, target, detail, ip, ok FROM {_ch.Db}.activity WHERE ts < {{b:DateTime64(3, 'UTC')}} AND ({{a:String}} = '' OR actor = {{a:String}}) AND ({{x:String}} = '' OR startsWith(action, {{x:String}})) ORDER BY ts DESC LIMIT {Math.Clamp(limit, 1, 500)}",
            new Dictionary<string, object> { ["b"] = before ?? DateTime.UtcNow.AddMinutes(1), ["a"] = actor ?? "", ["x"] = action ?? "" }, ct);

    public static string Ip(HttpContext c) => c.Connection.RemoteIpAddress is { } a ? (a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).ToString() : "";
    private static string Cut(string s) => s.Length > 500 ? s[..500] : s;
}
