using System.Net;
using LogServer.Access;

namespace LogServer.Access
{
    /// <summary>Bütün kullanıcılar için geçerli giriş kuralları ve işlem kaydının ayrıca gönderileceği yer.</summary>
    /// <param name="SecondStep">Kimden ikinci adım (doğrulama uygulaması ya da geçiş anahtarı) istenir: boş, everyone ya da roles.</param>
    /// <param name="SessionHours">Oturumun ömrü; kısaltılınca açık oturumlara da uygulanır.</param>
    /// <param name="Networks">Arayüze girilebilen ağlar (CIDR). Boşsa her yer. Anahtarla gelen istekleri ilgilendirmez.</param>
    /// <param name="ForwardUrl">Korunmuş webhook adresi; boşsa işlem kaydı gönderilmez.</param>
    public sealed record SecurityPolicy(string SecondStep = "", string[]? Roles = null, int MinPassword = SecurityPolicy.ShortestPassword, int SessionHours = SecurityPolicy.LongestSession, string[]? Networks = null, string ForwardUrl = "", string ForwardSecret = "")
    {
        public const int ShortestPassword = 10, LongestSession = Storage.MetaStore.SessionDays * 24;

        /// <summary>"10.0.0.7" ve "10.1.2.3/8" gibi yazımları da kabul eder, ağın kendisine çevirir.</summary>
        public static bool TryNetwork(string? v, out IPNetwork net)
        {
            net = default;
            var parts = (v ?? "").Trim().Split('/');
            if (parts.Length > 2 || !IPAddress.TryParse(parts[0], out var a) || parts[0].Contains('%')) return false;
            // Eski yazım: "10.1" IPAddress için 10.0.0.1 demektir; yanlış ağ açılmasın
            if (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && parts[0].Split('.').Length != 4) return false;
            if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
            var b = a.GetAddressBytes();
            var bits = b.Length * 8;
            if (parts.Length == 2 && (!int.TryParse(parts[1], System.Globalization.NumberStyles.None, null, out bits) || bits > b.Length * 8)) return false;
            for (var i = 0; i < b.Length; i++) b[i] &= (byte)(0xff00 >> Math.Clamp(bits - i * 8, 0, 8));
            net = new(new IPAddress(b), bits);
            return true;
        }

        private IPNetwork[]? _nets;
        public bool Allows(IPAddress? a)
        {
            if (Networks is not { Length: > 0 } n) return true;
            if (a is null) return false;
            if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
            foreach (var x in _nets ??= [.. n.Select(v => TryNetwork(v, out var net) ? net : (IPNetwork?)null).OfType<IPNetwork>()]) if (x.Contains(a)) return true;
            return false;
        }
    }
}

namespace LogServer.Storage
{
    /// <summary>Giriş kurallarının ve dizin bağlantılarının okunması.</summary>
    public sealed partial class MetaStore
    {
        public SecurityPolicy Security => _snap?.Security ?? new();
        public IReadOnlyList<ScimProvider> Scim => _snap?.Scim ?? [];
        public TimeSpan SessionLife => TimeSpan.FromHours(Math.Clamp(Security.SessionHours, 1, SecurityPolicy.LongestSession));

        public bool HasOwnPassword(User u) => u.Password.Length > 0 || (u.Id == FirstUser && FixedPassword);
        /// <summary>Kendi parolasıyla girebilen hesaplar için geçerlidir; SSO ve LDAP'ta ikinci adımı sağlayıcı ister.</summary>
        public bool RequiresSecondStep(User u) => !_s.PolicyOff && HasOwnPassword(u) && Security switch { { SecondStep: "everyone" } => true, { SecondStep: "roles", Roles: { } r } => r.Any(u.Roles.Contains), _ => false };
        /// <summary>İkinci adım zorunlu ama henüz kurulmamış: kurana kadar başka bir şey yapamaz.</summary>
        public bool MissesSecondStep(User u) => u.Totp.Length == 0 && u.Passkeys is not { Length: > 0 } && RequiresSecondStep(u);
        public bool NetworkAllowed(IPAddress? a) => _s.PolicyOff || Security.Allows(a);

        /// <summary>Ayar dosyası anahtarı. Yalnızca bunu kabul ettiğini söyleyen uçlarda sorulur; başka yerde bu anahtar geçersizdir.</summary>
        public Actor? ConfigActor(string secret) => Find(secret) is { Scope: "config" } k ? new("key:" + k.Id, k.Name, Perm.All.ToHashSet(), null, [new(Perm.All.ToHashSet(), null)]) : null;

        /// <summary>İçe aktarmanın denemesi: kayıtlar uygulanmış gibi görünen, veritabanına yazmayan kopya.</summary>
        internal MetaStore Preview() => new(_ch, _s, _log) { _snap = _snap };
        internal void Assume(string kind, string id, object? value)
        {
            List<T> With<T>(List<T>? l, Func<T, string> key) => [.. (l ?? []).Where(x => key(x) != id), .. value is T v ? new[] { v } : []];
            if (_snap is not { } s) return;
            _snap = kind switch { "project" => s with { Projects = With(s.Projects, x => x.Id) }, "role" => s with { Roles = With(s.Roles, x => x.Id) }, "channel" => s with { Channels = With(s.Channels, x => x.Id) }, "rule" => s with { Rules = With(s.Rules, x => x.Id) }, _ => s };
        }
    }
}
