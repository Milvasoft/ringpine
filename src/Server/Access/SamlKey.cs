using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml;
using LogServer.Storage;

namespace LogServer.Access;

/// <summary>
/// Şifreli SAML kimlik bildirimleri için sunucunun kendi anahtar çifti. İlk gerektiğinde oluşur, veritabanında durur; dışarıya yalnızca sertifikası verilir.
/// </summary>
public sealed class SamlKey(MetaStore meta, Protector protector, ILogger<SamlKey> log) : IDisposable
{
    private const string Enc = "http://www.w3.org/2001/04/xmlenc#", Enc11 = "http://www.w3.org/2009/xmlenc11#", Assertion = "urn:oasis:names:tc:SAML:2.0:assertion";
    // RSA 1.5 bilerek yok: çözülüp çözülmediği anlaşılabilirse şifreli metin denenerek açılabilir
    private const string Oaep = Enc + "rsa-oaep-mgf1p", Oaep11 = Enc11 + "rsa-oaep";
    private static readonly string[] Data = [Enc11 + "aes256-gcm", Enc11 + "aes128-gcm", Enc + "aes256-cbc", Enc + "aes128-cbc"];
    private static readonly string[] Digests = ["http://www.w3.org/2000/09/xmldsig#sha1", Enc + "sha256"];

    private readonly MetaStore _meta = meta;
    private readonly Protector _protector = protector;
    private readonly ILogger<SamlKey> _log = log;
    private readonly SemaphoreSlim _one = new(1, 1);
    private volatile Tuple<string, X509Certificate2>? _open;

    /// <summary>Kayıtlı anahtar; yoksa ya da açılamıyorsa null.</summary>
    public X509Certificate2? Current
    {
        get
        {
            var raw = _meta.SamlKey;
            if (raw.Length == 0) return null;
            if (_open is { } o && o.Item1 == raw) return o.Item2;
            if (_protector.Reveal(raw) is not { Length: > 0 } plain) return null;
            try
            {
                var c = X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(plain), null, X509KeyStorageFlags.EphemeralKeySet);
                _open = new(raw, c);
                return c;
            }
            catch (Exception e) when (e is FormatException or CryptographicException) { _log.LogWarning("The key for encrypted SAML assertions could not be read: {Error}", e.Message); return null; }
        }
    }

    public async Task<X509Certificate2> Get(CancellationToken ct)
    {
        if (Current is { } known) return known;
        await _one.WaitAsync(ct);
        try
        {
            // Başka sunucu az önce oluşturmuş olabilir
            await _meta.Refresh(ct);
            if (Current is { } other) return other;
            using var rsa = RSA.Create(3072);
            var now = DateTimeOffset.UtcNow;
            using var c = new CertificateRequest("CN=Ringpine SAML encryption", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(now.AddDays(-1), now.AddYears(20));
            await _meta.Put("secret", "saml", _protector.Protect(Convert.ToBase64String(c.Export(X509ContentType.Pkcs12))), ct);
            await _meta.Refresh(ct);
            return Current ?? throw new InvalidOperationException("the key for encrypted SAML assertions could not be stored");
        }
        finally { _one.Release(); }
    }

    /// <summary>Sağlayıcıya verilen bilgi dosyasındaki bölüm: sertifika ve kabul edilen yöntemler, tercih sırasıyla.</summary>
    public static string Descriptor(X509Certificate2 c) =>
        $"""<md:KeyDescriptor use="encryption"><ds:KeyInfo xmlns:ds="http://www.w3.org/2000/09/xmldsig#"><ds:X509Data><ds:X509Certificate>{Convert.ToBase64String(c.RawData)}</ds:X509Certificate></ds:X509Data></ds:KeyInfo>{string.Concat(Data.Append(Oaep11).Append(Oaep).Select(m => $"<md:EncryptionMethod Algorithm=\"{m}\"/>"))}</md:KeyDescriptor>""";

    /// <summary>
    /// Cevap şifreliyse true döner. Çözmeye başlamadan yöntemlere bakılır: listede olmayan yöntem, dışarıdaki bir adresi gösteren içerik ve beklenmeyen yerdeki şifreli bölüm reddedilir.
    /// </summary>
    public static bool Check(string xml)
    {
        var d = new XmlDocument { XmlResolver = null, PreserveWhitespace = true };
        using (var r = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null })) d.Load(r);
        var inside = d.GetElementsByTagName("*").OfType<XmlElement>().Where(e => e.NamespaceURI == Enc).ToList();
        var boxes = d.DocumentElement!.ChildNodes.OfType<XmlElement>().Where(e => e.LocalName == "EncryptedAssertion" && e.NamespaceURI == Assertion).ToList();
        if (inside.Count == 0 && boxes.Count == 0) return false;
        static SsoException No(string why) => new("sso_failed", why);
        if (boxes.Count != 1) throw No("the response must have exactly one encrypted assertion");
        var data = inside.Where(e => e.LocalName == "EncryptedData").ToList();
        if (data.Count != 1 || data[0].ParentNode != boxes[0]) throw No("only the assertion may be encrypted");
        if (inside.Any(e => e.LocalName == "CipherReference")) throw No("encrypted content must be in the response itself");
        var keys = inside.Where(e => e.LocalName == "EncryptedKey").ToList();
        if (keys.Count is 0 or > 10) throw No("the encrypted assertion has no usable key");
        Method(data[0], Data);
        foreach (var k in keys) Method(k, [Oaep, Oaep11]);
        return true;

        static void Method(XmlElement e, string[] allowed)
        {
            var m = e.ChildNodes.OfType<XmlElement>().Where(x => x.LocalName == "EncryptionMethod" && x.NamespaceURI == Enc).ToList();
            var name = m.Count == 1 ? m[0].GetAttribute("Algorithm") : "";
            if (!allowed.Contains(name)) throw No("encryption method is not accepted: " + (name.Length is > 0 and < 100 ? name : "none"));
            if (m[0].ChildNodes.OfType<XmlElement>().Where(x => x.LocalName == "DigestMethod").Any(x => !Digests.Contains(x.GetAttribute("Algorithm")))) throw No("digest method of the encrypted key is not accepted");
        }
    }

    public void Dispose() => _one.Dispose();
}
