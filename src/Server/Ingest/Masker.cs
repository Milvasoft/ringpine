using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace LogServer.Ingest;

/// <summary>
/// Sırları ve kişisel verileri diske yazılmadan önce takma ada çevirir. Aynı değer hep aynı takma adı alır
/// (sunucuya özel anahtarla HMAC), böylece "aynı kullanıcı mı" sorusu yine cevaplanır.
/// Desenle maskeleme tam koruma değildir; bilinmeyen biçimdeki bir sır geçebilir.
/// </summary>
public sealed partial class Masker(byte[] key, bool maskPersonal = true)
{
    private readonly byte[] _key = key;
    private readonly bool _maskPersonal = maskPersonal;
    private long _count;

    public long MaskedCount => Interlocked.Read(ref _count);

    private static readonly SearchValues<string> Triggers = SearchValues.Create(["password", "passwd", "pwd", "secret", "token", "apikey", "api_key", "api-key", "authorization", "bearer", "private key", "eyJ", "AKIA", "ASIA", "ghp_", "gho_", "github_pat_", "sk-", "sk_live", "xox", "AIza", "glpat-", "://", "accountkey", "sharedaccess"], StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z ]*PRIVATE KEY-----|$)")] private static partial Regex PrivateKey();
    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}(?:\.[A-Za-z0-9_-]*)?")] private static partial Regex Jwt();
    [GeneratedRegex(@"\b(?:AKIA|ASIA)[A-Z0-9]{16}\b|\b(?:ghp|gho|ghs|ghu)_[A-Za-z0-9]{20,}|\bgithub_pat_[A-Za-z0-9_]{20,}|\bsk[-_][A-Za-z0-9_-]{16,}|\bxox[abprs]-[A-Za-z0-9-]{10,}|\bAIza[A-Za-z0-9_-]{30,}|\bglpat-[A-Za-z0-9_-]{16,}")] private static partial Regex KnownKeys();
    [GeneratedRegex(@"(\b(?:bearer|basic)\s+)([A-Za-z0-9._~+/=-]{8,})", RegexOptions.IgnoreCase)] private static partial Regex Bearer();
    [GeneratedRegex(@"(://[^/\s:@]*:)([^/\s@]+)(@)")] private static partial Regex UrlCredential();
    [GeneratedRegex(@"((?<!<)(?:password|passwd|pwd|secret|client_secret|access_?token|refresh_?token|id_?token|auth_?token|api[_-]?key|account_?key|shared_?access_?key|token)[""']?\s*(?:=|:|\bis\b)\s*[""']?)([^\s""',;&}\])<]{3,})", RegexOptions.IgnoreCase)] private static partial Regex Assignment();
    [GeneratedRegex(@"[A-Za-z0-9._%+-]{1,64}@[A-Za-z0-9-]{1,63}(?:\.[A-Za-z0-9-]{1,63})*\.[A-Za-z]{2,24}\b")] private static partial Regex Email();
    [GeneratedRegex(@"(?<![\w.-])(?:\d[ -]?){12,18}\d(?![\w-])")] private static partial Regex Card();
    [GeneratedRegex(@"\b[A-Z]{2}\d{2}(?: ?[A-Z0-9]{4}){3,7}(?: ?[A-Z0-9]{1,3})?\b")] private static partial Regex Iban();
    [GeneratedRegex(@"(?<![\w.-])[1-9]\d{10}(?![\w-])")] private static partial Regex Tckn();
    [GeneratedRegex(@"(?<![\w.])\+\d{1,3}[ -]?\(?\d{3}\)?[ -]?\d{3}[ -]?\d{2}[ -]?\d{2}(?!\w)")] private static partial Regex Phone();

    public void Mask(LogEvent e)
    {
        e.Message = Text(e.Message);
        if (e.Exception.Length > 0) e.Exception = Text(e.Exception);
        for (var i = 0; i < e.Attributes.Count; i++)
        {
            var a = e.Attributes[i];
            if (IsSecretKey(a.Key)) { e.Attributes[i] = new(a.Key, Custom("secret", a.Value)); continue; }
            var v = Text(a.Value);
            if (!ReferenceEquals(v, a.Value)) e.Attributes[i] = new(a.Key, v);
        }
    }

    /// <summary>Değeri maskeler. Değişen bir şey yoksa aynı dizeyi döndürür.</summary>
    public string Text(string s) => Text(s, _maskPersonal);

    /// <summary>
    /// Çıkışta ikinci geçiş. Kart ve kimlik numarası aranmaz: girişte maskelenmişlerdir, burada ise kayıt ve kalıp numaraları onlara benzer.
    /// </summary>
    public string Output(string s) { s = Text(s, false); return _maskPersonal && s.Contains('@') ? Email().Replace(s, m => Alias("email", m.Value.ToLowerInvariant())) : s; }

    private string Text(string s, bool personal)
    {
        if (s.Length < 6) return s;
        var span = s.AsSpan();
        if (span.ContainsAny(Triggers))
        {
            s = PrivateKey().Replace(s, m => Alias("private-key", m.Value));
            s = Jwt().Replace(s, m => Alias("jwt", m.Value));
            s = KnownKeys().Replace(s, m => Alias("key", m.Value));
            s = Bearer().Replace(s, m => m.Groups[1].Value + Alias("secret", m.Groups[2].Value));
            s = UrlCredential().Replace(s, m => m.Groups[1].Value + Alias("secret", m.Groups[2].Value) + m.Groups[3].Value);
            s = Assignment().Replace(s, m => IsHarmless(m.Groups[2].ValueSpan) || NotSecret().IsMatch(s.AsSpan(m.Index)) ? m.Value : m.Groups[1].Value + Alias("secret", m.Groups[2].Value));
        }

        if (!personal) return s;
        if (s.Contains('@')) s = Email().Replace(s, m => Alias("email", m.Value.ToLowerInvariant()));
        if (DigitCount(s) < 11) return s;
        s = Card().Replace(s, m => IsCard(m.ValueSpan) ? Alias("card", m.Value) : m.Value);
        s = Iban().Replace(s, m => IbanValid(m.Value) ? Alias("iban", m.Value) : m.Value);
        s = Tckn().Replace(s, m => TcknValid(m.ValueSpan) ? Alias("tckn", m.Value) : m.Value);
        if (s.Contains('+')) s = Phone().Replace(s, m => Alias("phone", m.Value));
        return s;
    }

    /// <summary>Alan adıyla ya da yöneticinin yazdığı kuralla gizleme. Yalnızca gerçek bir takma ad ("&lt;email:1a2b3c4d&gt;") yeniden gizlenmez; "&lt;" ile başlayan başka değer gizlenir.</summary>
    public string Custom(string kind, string value) => value.Length == 0 || Aliased().IsMatch(value) ? value : value[0] == '<' ? Alias(kind, " " + value) : Alias(kind, value);
    [GeneratedRegex(@"^<[a-z0-9-]{1,20}:[0-9a-f]{8}>\z")] private static partial Regex Aliased();

    private string Alias(string kind, string value)
    {
        if (value.Length > 0 && value[0] == '<') return value; // zaten maskelenmiş
        Interlocked.Increment(ref _count);
        Span<byte> hash = stackalloc byte[32];
        HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(value), hash);
        return $"<{kind}:{Convert.ToHexStringLower(hash[..4])}>";
    }

    internal static bool IsSecretKey(string key)
    {
        var k = key.AsSpan();
        var dot = k.LastIndexOf('.');
        if (dot >= 0) k = k[(dot + 1)..];
        ReadOnlySpan<string> exact = ["authorization", "cookie", "set-cookie", "password", "passwd", "pwd", "secret", "token", "apikey", "api_key", "api-key", "x-api-key", "credential", "credentials", "connectionstring", "connection_string"];
        foreach (var x in exact) if (k.Equals(x, StringComparison.OrdinalIgnoreCase)) return true;
        ReadOnlySpan<string> suffix = ["password", "secret", "accesstoken", "access_token", "refreshtoken", "refresh_token", "authtoken", "auth_token", "privatekey", "private_key", "apikey", "api_key"];
        foreach (var x in suffix) if (k.EndsWith(x, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// Dil modellerinin sözcük numarası (<c>token: 128247 '&lt;/s&gt;'</c>) ve boş değerin ardından gelen alan (<c>password: version:false</c>).
    /// Yalnızca bu iki biçim: çıplak bir sayı tek kullanımlık şifre olabilir, o yüzden gizlenmeye devam eder.
    /// </summary>
    [GeneratedRegex(@"^(?:token:\s*\d{1,7}\s+'|\w+:\s*[A-Za-z]\w*:(?:true|false|null)\b(?![^\s,;}\])]))", RegexOptions.IgnoreCase)] private static partial Regex NotSecret();

    // "token: null", "password is required" gibi cümleler sır değildir
    private static bool IsHarmless(ReadOnlySpan<char> v) => v.Length > 0 && v[0] is '<' or '{' or '*' || v.Equals("null", StringComparison.OrdinalIgnoreCase) || v.Equals("undefined", StringComparison.OrdinalIgnoreCase) || v.Equals("required", StringComparison.OrdinalIgnoreCase) || v.Equals("invalid", StringComparison.OrdinalIgnoreCase) || v.Equals("missing", StringComparison.OrdinalIgnoreCase) || v.Equals("expired", StringComparison.OrdinalIgnoreCase) || v.Equals("not", StringComparison.OrdinalIgnoreCase) || v.Equals("true", StringComparison.OrdinalIgnoreCase) || v.Equals("false", StringComparison.OrdinalIgnoreCase);

    private static int DigitCount(ReadOnlySpan<char> s) { var n = 0; foreach (var c in s) if (char.IsAsciiDigit(c) && ++n >= 11) break; return n; }

    /// <summary>Kart ağlarının önek ve uzunluğu da tutmalı; yoksa her on uzun numaradan biri yanlışlıkla kart sayılır.</summary>
    internal static bool IsCard(ReadOnlySpan<char> s)
    {
        Span<char> d = stackalloc char[24];
        var n = 0;
        foreach (var c in s) if (char.IsAsciiDigit(c)) { if (n == d.Length) return false; d[n++] = c; }
        if (n is < 13 or > 19) return false;
        int p2 = (d[0] - '0') * 10 + d[1] - '0', p4 = p2 * 100 + (d[2] - '0') * 10 + d[3] - '0';
        var known = d[0] == '4' ? n is 13 or 16 or 19
            : p2 is >= 51 and <= 55 || p4 is >= 2221 and <= 2720 || p4 == 9792 || p2 == 35 ? n == 16
            : p2 is 34 or 37 ? n == 15
            : p2 is 30 or 36 or 38 ? n == 14
            : p4 == 6011 || p2 is 62 or 64 or 65 ? n >= 16 : p2 is 50 or 56 or 57 or 58 or 60 or 63 or 67 && n is 16 or 18 or 19;
        return known && Luhn(d[..n]);
    }

    private static bool Luhn(ReadOnlySpan<char> s)
    {
        int sum = 0, n = 0;
        for (var i = s.Length - 1; i >= 0; i--) { if (!char.IsAsciiDigit(s[i])) continue; var d = s[i] - '0'; if (n++ % 2 == 1) { d *= 2; if (d > 9) d -= 9; } sum += d; }
        return n is >= 13 and <= 19 && sum % 10 == 0 && sum > 0;
    }

    private static bool IbanValid(string s)
    {
        var t = s.Replace(" ", "");
        if (t.Length is < 15 or > 34) return false;
        var mod = 0;
        for (var i = 0; i < t.Length; i++) { var c = t[(i + 4) % t.Length]; mod = char.IsAsciiDigit(c) ? (mod * 10 + c - '0') % 97 : (mod * 100 + c - 'A' + 10) % 97; }
        return mod == 1;
    }

    private static bool TcknValid(ReadOnlySpan<char> s)
    {
        int odd = 0, even = 0, all = 0;
        for (var i = 0; i < 9; i++) if (i % 2 == 0) odd += s[i] - '0'; else even += s[i] - '0';
        if ((((odd * 7 - even) % 10) + 10) % 10 != s[9] - '0') return false;
        for (var i = 0; i < 10; i++) all += s[i] - '0';
        return all % 10 == s[10] - '0';
    }
}
