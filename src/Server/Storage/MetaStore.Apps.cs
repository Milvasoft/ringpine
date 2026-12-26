using System.Text;
using System.Text.Json;
using LogServer.Access;
using Microsoft.AspNetCore.WebUtilities;

namespace LogServer.Storage;

public sealed partial class MetaStore
{
    /// <summary>İmzalı, adreste ve başlıkta olduğu gibi yazılabilen değer. Türü imzanın içindedir: biri ötekinin yerine geçmez.</summary>
    public string Ticket(string kind, string v) => WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(v)) + "." + Mac($"ticket:{kind}:{v}");
    public string? Opened(string kind, string? s)
    {
        if (_snap is null || s is not { Length: > 0 and < 4000 } || s.Split('.') is not [var body, var mac]) return null;
        try { var v = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(body)); return Same(mac, Mac($"ticket:{kind}:{v}")) ? v : null; }
        catch (FormatException) { return null; }
    }

    /// <summary>Kişinin bağlantılarını o anki parolasına ve oturum damgasına bağlar.</summary>
    public string AppStamp(User u) => Mac($"app:{u.Id}:{u.Stamp}{(u.Id == FirstUser && FixedPassword ? Hash(_s.AdminPassword) : "")}")[..32];
    public User? AppUser(ConnectedApp a) => a.Used + Apps.Idle > DateTime.UtcNow && Users.FirstOrDefault(u => u.Id == a.User) is { Active: true } u && AppStamp(u) == a.Stamp ? u : null;
    public IReadOnlyList<ConnectedApp> AppsOf(User u) => [.. (_snap?.Apps ?? []).Where(a => a.User == u.Id && AppUser(a) is not null).OrderByDescending(a => a.Used)];

    private static readonly HashSet<string> OnlyLooks = [Perm.Logs, Perm.Export, Perm.System];

    /// <summary>Bağlı uygulamanın jetonu. Başka sunucuda az önce açılan bağlantı burada henüz yoksa bir kez veritabanına bakılır.</summary>
    public async Task<Actor?> AppActor(string token, CancellationToken ct)
    {
        if (Opened("app_access", Apps.Bare(token))?.Split('|') is not [var id, var exp] || long.Parse(exp, System.Globalization.CultureInfo.InvariantCulture) <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return null;
        var a = _snap?.Apps?.FirstOrDefault(x => x.Id == id);
        if (a is null)
        {
            try { a = Apps.Load(await Get(Apps.Kind, id, ct)); }
            catch (Exception e) when (e is ClickHouseException or HttpRequestException or TaskCanceledException or JsonException) { return null; }
        }

        if (a is null || AppUser(a) is not { } u) return null;
        var me = ActorOf(u);
        var name = $"{me.Name} ({a.Name})";
        if (a.Access == "control") return me with { Name = name, Key = true, Owner = u };
        // Yalnızca bakan uygulama kişinin gördüğünü görür, onun adına hiçbir şey yazamaz
        Grant[] grants = [.. me.Grants.Select(g => new Grant(g.Permissions.Where(OnlyLooks.Contains).ToHashSet(), g.Limits))];
        return new("app:" + a.Id, name, me.Permissions.Where(OnlyLooks.Contains).ToHashSet(), null, grants) { Owner = u };
    }
}
