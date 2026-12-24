using LogServer.Access;
using LogServer.Query;
using LogServer.Storage;

namespace LogServer.Sentry;

/// <summary>Uygulama açılışlarından çökmesiz oturum ve çökmesiz kullanıcı oranları: servis, sürüm ve zamana göre.</summary>
public static class AppHealth
{
    private const string Counts = "sum(x.total) AS sessions, sum(x.crashed) AS crashed, sum(x.abnormal) AS abnormal, sum(x.errored) AS errored, uniqExactIf(x.user, x.user != '') AS users, uniqExactIf(x.user, x.user != '' AND x.crashed > 0) AS crashed_users, max(x.started) AS last";

    public sealed record Report(List<System.Text.Json.JsonElement> Apps, List<System.Text.Json.JsonElement> Versions, List<System.Text.Json.JsonElement> Series, int Step, DateTime From, DateTime To);

    public static async Task<Report> Read(ClickHouse ch, Scope scope, DateTime from, DateTime to, string? service, string? env, CancellationToken ct)
    {
        var a = new Dictionary<string, object> { ["from"] = from, ["to"] = to };
        var where = $"started >= {{from:DateTime64(3, 'UTC')}} AND started < {{to:DateTime64(3, 'UTC')}} AND {scope.Sql(a)}";
        if (!string.IsNullOrEmpty(service)) { a["service"] = service; where += " AND service = {service:String}"; }
        if (!string.IsNullOrEmpty(env)) { a["env"] = env; where += " AND env = {env:String}"; }
        // En çok 60 nokta; aralığa göre yuvarlak adım
        var step = new[] { 60, 300, 900, 1800, 3600, 7200, 21600, 43200, 86400, 604800 }.FirstOrDefault(s => (to - from).TotalSeconds / s <= 60, 2592000);
        var rows = $"(SELECT * FROM {ch.Db}.app_sessions AS s FINAL WHERE {where}) AS x";
        var apps = ch.Query($"SELECT project, service, {Counts} FROM {rows} GROUP BY project, service ORDER BY sessions DESC LIMIT 200", a, ct);
        var versions = ch.Query($"SELECT project, service, version, min(x.started) AS first, {Counts} FROM {rows} GROUP BY project, service, version ORDER BY sessions DESC LIMIT 20 BY project, service", a, ct);
        var series = ch.Query($"SELECT project, service, toStartOfInterval(x.started, INTERVAL {step} SECOND, 'UTC') AS t, sum(x.total) AS sessions, sum(x.crashed) AS crashed FROM {rows} GROUP BY project, service, t ORDER BY t", a, ct);
        return new(await apps, await versions, await series, step, from, to);
    }

    public static void Map(WebApplication app) =>
        app.MapGet("/api/app-health", async (HttpContext c, ClickHouse ch, string? from, string? to, string? service, string? env, CancellationToken ct) =>
        {
            var (f, t) = TimeArg.Range(from ?? "24h", to);
            return Results.Json(await Read(ch, c.Reads(), f, t, service, env, ct));
        }).Need(Perm.Logs);
}
