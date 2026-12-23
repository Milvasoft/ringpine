using System.Security.Cryptography;
using System.Text;

namespace LogServer.Access;

/// <summary>Veritabanına yazılan sırları (SSO, kanal, AI anahtarı) SECRET_KEY verilmişse şifreler. Verilmemişse olduğu gibi yazar.</summary>
public sealed class Protector(Settings s, ILogger<Protector> log)
{
    private const string Mark = "enc1:";
    private readonly byte[]? _key = s.SecretKey.Length > 0 ? SHA256.HashData(Encoding.UTF8.GetBytes(s.SecretKey)) : null;
    private readonly ILogger<Protector> _log = log;

    public bool Encrypts => _key is not null;

    public string Protect(string v)
    {
        if (v.Length == 0 || _key is null) return v;
        byte[] nonce = RandomNumberGenerator.GetBytes(12), plain = Encoding.UTF8.GetBytes(v), cipher = new byte[plain.Length], tag = new byte[16];
        using var aes = new AesGcm(_key, 16);
        aes.Encrypt(nonce, plain, cipher, tag);
        return Mark + Convert.ToBase64String([.. nonce, .. tag, .. cipher]);
    }

    /// <summary>Anahtar değişmiş ya da kaldırılmışsa boş döner: sır yeniden girilmelidir.</summary>
    public string Reveal(string? v)
    {
        if (v is null || !v.StartsWith(Mark, StringComparison.Ordinal)) return v ?? "";
        try
        {
            if (_key is null) throw new CryptographicException("no key");
            var b = Convert.FromBase64String(v[Mark.Length..]);
            var plain = new byte[b.Length - 28];
            using var aes = new AesGcm(_key, 16);
            aes.Decrypt(b.AsSpan(0, 12), b.AsSpan(28), b.AsSpan(12, 16), plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException) { _log.LogWarning("A stored secret cannot be read. Was {Prefix}SECRET_KEY changed?", Settings.Prefix); return ""; }
    }
}
