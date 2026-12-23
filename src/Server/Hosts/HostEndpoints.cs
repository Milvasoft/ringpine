using LogServer.Access;
using LogServer.Query;
using LogServer.Storage;

namespace LogServer.Hosts;

/// <summary>Sunucular sayfası: liste, tek makine, kapsayıcılar ve loglardan makineye geçiş.</summary>
public static class HostEndpoints
{
    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api/hosts").Need(Perm.Logs);
        api.MapGet("", async (HttpContext c, HostStore s, CancellationToken ct) => Results.Json((await s.Hosts(c.Reads(), ct)).Select(h => Shown(h))));
        api.MapGet("/one", async (HttpContext c, HostStore s, string? host, CancellationToken ct) => Results.Json(Shown(await Find(c, s, host, ct), all: true)));
        api.MapGet("/containers", async (HttpContext c, HostStore s, string? host, CancellationToken ct) =>
            Results.Json((await s.Containers(c.Reads(), Name(host), DateTime.UtcNow.AddDays(-1), ct)).Select(x => new { project = Project.Shown(x.Project), x.Host, x.Name, x.Service, x.Image, x.State, x.Health, x.Running, x.Seen, x.Cpu, x.Memory, x.MemoryLimit, x.Receive, x.Transmit, x.Uptime, x.Restarts, x.Id })));
        api.MapGet("/series", async (HttpContext c, HostStore s, string? host, string? container, string? from, string? to, CancellationToken ct) =>
        {
            var (f, t) = TimeArg.Range(from, to, "1h");
            var (step, curves) = await s.Series(c.Reads(), Name(host), container is { Length: > 300 } ? throw new ArgumentException("text_invalid") : container ?? "", f, t, ct);
            return Results.Json(new { from = f, to = t, step, series = curves });
        });
        api.MapGet("/services", async (HttpContext c, HostStore s, string? host, string? from, string? to, CancellationToken ct) =>
        {
            var (f, t) = TimeArg.Range(from, to, "1h");
            var boxes = await s.Containers(c.Reads(), Name(host), DateTime.UtcNow.AddDays(-1), ct);
            return Results.Json((await s.Services(c.Reads(), Name(host), boxes, f, t, ct)).Select(x => new { project = Project.Shown(x.Project), x.Service, x.Lines, x.Errors }));
        });
        // Log ayrıntısı ve olay sayfası: o andaki makine olağan dışı değilse boş döner
        api.MapGet("/at", async (HttpContext c, HostStore s, string? host, string? at, string? from, string? to, CancellationToken ct) =>
        {
            var names = (host ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (names.Length == 0) return Results.Json(Array.Empty<object>());
            var (f, t) = at is null ? TimeArg.Range(from, to, "1h") : (TimeArg.Parse(at, DateTime.UtcNow) ?? throw new ArgumentException("time_invalid")) is var m ? (m.AddMinutes(-10), m.AddMinutes(1)) : default;
            return Results.Json((await s.Unusual(c.Reads(), names, f, t, ct)).Select(x => new { project = Project.Shown(x.Project), x.Host, x.Items }));
        });
        api.MapDelete("", async (HttpContext c, HostStore s, Activity log, string? host, CancellationToken ct) =>
        {
            var h = await Find(c, s, host, ct);
            // Ölçümleri kapsamı dar biri herkesin listesinden kaldıramasın
            if (!c.Actor().Scope(Perm.Settings).Covers(new([new(h.Project, [])]))) throw new ArgumentException("out_of_scope");
            if (h.Up) throw new ArgumentException("host_up");
            await s.Forget(h.Project, h.Name, ct);
            await log.Add(c, "host.remove", h.Name);
            return Results.NoContent();
        }).Need(Perm.Settings);
    }

    private static string Name(string? v) => v is { Length: > 0 and <= 300 } ? v : throw new ArgumentException("name_required");
    /// <summary>İki projede aynı adla görünen makinede en son haber geleni; proje verildiyse zaten yalnızca oradaki görülür.</summary>
    private static async Task<HostRow> Find(HttpContext c, HostStore s, string? host, CancellationToken ct) => (await s.Hosts(c.Reads(), ct, Name(host))).MaxBy(h => h.Seen) ?? throw new KeyNotFoundException();
    private static object Shown(HostRow h, bool all = false) => new { project = Project.Shown(h.Project), h.Name, h.Seen, h.Up, h.Cpu, h.Memory, h.MemoryBytes, h.MemoryLimit, h.Swap, h.Load, h.Cores, h.Receive, h.Transmit, h.Temperature, h.Uptime, disks = all ? h.Disks : h.Disks.Take(1), diskCount = h.Disks.Length, h.Containers, h.Stopped, h.Agent, h.Os, h.OsType, h.Arch };
}
