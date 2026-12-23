namespace LogServer.Access;

/// <summary>Yetkiler. Roller bunlardan oluşur; her uç bunlardan birini ister.</summary>
public static class Perm
{
    public const string Logs = "logs.read", Ai = "ai.use", Fixes = "fixes.write", Deploys = "deploys.write", Alerts = "alerts.write", Keys = "keys.manage", System = "system.read", Activity = "activity.read", Settings = "settings.manage", Users = "users.manage";
    public static readonly string[] All = [Logs, Ai, Fixes, Deploys, Alerts, Keys, System, Activity, Settings, Users];
    public static readonly HashSet<string> ReadKey = [Logs, System, Fixes, Deploys], IngestKey = [Deploys];
}

/// <summary>Ucun istediği yetki. Boşsa oturum açmış olmak yeter; hiç yoksa uç kapalıdır.</summary>
public sealed record Need(string? Permission);

/// <param name="Password">"tuz.özet"; yalnızca SSO ile giren kullanıcıda boştur.</param>
/// <param name="Stamp">Oturum damgası: değişince kullanıcının bütün oturumları geçersiz olur.</param>
/// <param name="Links">SSO bağları: "sağlayıcı|kimlik".</param>
/// <param name="Totp">Doğrulama uygulamasının anahtarı (korunmuş); boşsa iki adımlı giriş kapalıdır.</param>
public sealed record User(string Id, string UserName, string Name, string Email, string[] Roles, string Password, bool Active, string Stamp, DateTime Created, string[] Links, bool MustChange = false, string Totp = "", string[]? Recovery = null, string[]? Hide = null);

public sealed record Role(string Id, string Name, string Description, string[] Permissions)
{
    public static readonly Role[] Defaults =
    [
        new("admin", "Admin", "", Perm.All),
        new("member", "Member", "", [Perm.Logs, Perm.Ai, Perm.Fixes, Perm.Deploys, Perm.Alerts, Perm.System]),
        new("viewer", "Viewer", "", [Perm.Logs]),
    ];
}

public sealed record GroupRole(string Group, string Role);

/// <summary>Dış kimlik sağlayıcı. LDAP'ta Authority sunucu adresi, ClientId bağlanan hesap, Secret onun parolasıdır.</summary>
/// <param name="Domains">Boş değilse yalnızca bu e-posta alan adları girebilir.</param>
/// <param name="Map">Boş değilse roller her girişte gruplara göre yeniden yazılır.</param>
public sealed record SsoProvider(string Id, string Kind, string Name, bool Enabled, string Authority, string ClientId, string Secret, string Scopes, string GroupsClaim, bool AutoCreate, string DefaultRole, string[] Domains, GroupRole[] Map, string BaseDn = "", string UserFilter = "");

/// <summary>İsteği yapan: oturum açmış kullanıcı ya da API anahtarı.</summary>
public sealed record Actor(string Id, string Name, IReadOnlySet<string> Permissions, User? User)
{
    public bool Can(string p) => Permissions.Contains(p);
}

public static class AccessExtensions
{
    public static T Need<T>(this T b, string? permission) where T : IEndpointConventionBuilder { b.WithMetadata(new Need(permission)); return b; }
    public static Actor Actor(this HttpContext c) => (Actor)c.Items["actor"]!;
    public static User Me(this HttpContext c) => c.Actor().User ?? throw new ArgumentException("users_only");
}
