namespace LogServer.Access;

/// <summary>Yetkiler. Roller bunlardan oluşur; her uç bunlardan birini ister.</summary>
public static class Perm
{
    public const string Logs = "logs.read", Ai = "ai.use", Fixes = "fixes.write", Deploys = "deploys.write", Alerts = "alerts.write", Keys = "keys.manage", System = "system.read", Activity = "activity.read", Settings = "settings.manage", Users = "users.manage", Projects = "projects.manage", Export = "logs.export", Delete = "logs.delete", Dashboards = "dashboards.write", Share = "logs.share";
    public static readonly string[] All = [Logs, Export, Share, Ai, Fixes, Deploys, Alerts, Dashboards, Keys, Delete, System, Activity, Projects, Settings, Users];
    /// <summary>Sunucunun bütününü ilgilendirenler: proje ya da servisle sınırlı bir role verilemez.</summary>
    public static readonly HashSet<string> Whole = [System, Activity, Settings, Users, Projects, Delete];
    public static readonly HashSet<string> ReadKey = [Logs, Export, System, Fixes, Deploys], IngestKey = [Deploys];
}

/// <summary>Ucun istediği yetki. Boşsa oturum açmış olmak yeter; hiç yoksa uç kapalıdır.</summary>
public sealed record Need(string? Permission);
/// <summary>Ayar dosyası anahtarını da kabul eden uç.</summary>
public sealed record ConfigKeyAllowed;
/// <summary>Kişinin kendi hesabını ve başkalarının girişini ilgilendiren uç: anahtarla yapılamaz, oturum ister.</summary>
public sealed record PersonOnly;

/// <param name="Password">"tuz.özet"; yalnızca SSO ile giren kullanıcıda boştur.</param>
/// <param name="Stamp">Oturum damgası: değişince kullanıcının bütün oturumları geçersiz olur.</param>
/// <param name="Links">SSO bağları: "sağlayıcı|kimlik".</param>
/// <param name="Totp">Doğrulama uygulamasının anahtarı (korunmuş); boşsa iki adımlı giriş kapalıdır.</param>
/// <param name="Scim">Hesabı bir dizin yönetiyorsa "bağlantı|dış kimlik"; rolleri o dizinin gruplarından gelir.</param>
public sealed record User(string Id, string UserName, string Name, string Email, string[] Roles, string Password, bool Active, string Stamp, DateTime Created, string[] Links, bool MustChange = false, string Totp = "", string[]? Recovery = null, string[]? Hide = null, Passkey[]? Passkeys = null, string Scim = "");

/// <param name="Limits">Boş (null) ise bütün loglar; doluysa yetkiler yalnızca yazılan proje ve servislerde geçer.</param>
public sealed record Role(string Id, string Name, string Description, string[] Permissions, Limit[]? Limits = null)
{
    public static readonly Role[] Defaults =
    [
        new("admin", "Admin", "", Perm.All),
        new("member", "Member", "", [Perm.Logs, Perm.Export, Perm.Share, Perm.Ai, Perm.Fixes, Perm.Deploys, Perm.Alerts, Perm.Dashboards, Perm.System]),
        new("viewer", "Viewer", "", [Perm.Logs]),
    ];
}

/// <summary>Açık oturum. Numarası çerezdedir; kayıt silinince çerez geçersiz olur.</summary>
/// <param name="Stamp">Açıldığı andaki oturum damgası; kullanıcınınki değiştiyse oturum kapanmıştır.</param>
public sealed record Session(string Id, string UserId, string Stamp, DateTime Created, DateTime Until, DateTime Used, string Ip, string Agent, string How);

public sealed record GroupRole(string Group, string Role);

/// <summary>Dış kimlik sağlayıcı. SAML'de Authority bilgi dosyasının adresi, Metadata dosyanın kendisidir (biri dolu olur). LDAP'ta Authority sunucu adresi, ClientId bağlanan hesap, Secret onun parolasıdır.</summary>
/// <param name="Domains">Boş değilse yalnızca bu e-posta alan adları girebilir.</param>
/// <param name="Map">Boş değilse roller her girişte gruplara göre yeniden yazılır.</param>
public sealed record SsoProvider(string Id, string Kind, string Name, bool Enabled, string Authority, string ClientId, string Secret, string Scopes, string GroupsClaim, bool AutoCreate, string DefaultRole, string[] Domains, GroupRole[] Map, string BaseDn = "", string UserFilter = "", string Metadata = "");

/// <summary>Bir rolün ya da anahtarın verdiği yetkiler ve geçerli oldukları yer.</summary>
public sealed record Grant(IReadOnlySet<string> Permissions, Limit[]? Limits);

/// <summary>İsteği yapan: oturum açmış kullanıcı ya da API anahtarı.</summary>
public sealed record Actor(string Id, string Name, IReadOnlySet<string> Permissions, User? User, Grant[] Grants)
{
    /// <summary>Kişinin kendisi değil, onun adına çalışan yönetim anahtarı.</summary>
    public bool Key { get; init; }
    /// <summary>Bağlı uygulama kimin adına çalışıyor? Ağ ve iki adımlı giriş kuralları onun için de geçerlidir.</summary>
    public User? Owner { get; init; }
    public bool Can(string p) => Permissions.Contains(p);
    /// <summary>Yetkinin geçerli olduğu projeler ve servisler: onu veren rollerin toplamı.</summary>
    public Scope Scope(string p)
    {
        var g = Grants.Where(x => x.Permissions.Contains(p)).ToList();
        return g.Any(x => x.Limits is null) ? Access.Scope.All : new([.. g.SelectMany(x => x.Limits!)]);
    }
}

public static class AccessExtensions
{
    public static T Need<T>(this T b, string? permission) where T : IEndpointConventionBuilder { b.WithMetadata(new Need(permission)); return b; }
    public static Actor Actor(this HttpContext c) => (Actor)c.Items["actor"]!;
    /// <summary>Okunabilen loglar: yetkinin kapsamı, istekte proje seçildiyse onunla daraltılmış hali.</summary>
    public static Scope Reads(this HttpContext c) => (Scope)c.Items["scope"]!;
    /// <summary>Yazılacak kaydın projesi: istekte yazan, yoksa kişinin erişebildiği tek proje, o da yoksa hazır proje.</summary>
    public static string ProjectFor(this HttpContext c, string permission, string? given = null)
    {
        if (!string.IsNullOrEmpty(given)) return Project.Stored(given);
        if (c.Items["project"] is string p) return p;
        var own = c.Actor().Scope(permission).Limits?.Select(l => l.Project).Distinct().ToList();
        return own is [not "*"] ? own[0] : "";
    }
    /// <summary>Kişi bu yetkiyi bu proje ve serviste kullanabilir mi?</summary>
    public static void Require(this HttpContext c, string permission, string project, string service) { if (!c.Actor().Scope(permission).Allows(project, service)) throw new ArgumentException("out_of_scope"); }
    public static User Me(this HttpContext c) => c.Actor().User ?? throw new ArgumentException("users_only");
}
