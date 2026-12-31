using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;
using ITfoxtec.Identity.Saml2.Cryptography;
using LogServer.Access;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;

namespace Server.Tests;

/// <summary>Şifreli SAML kimlik bildirimi. Cevaplar burada, sağlayıcının yapacağı gibi imzalanıp şifrelenir.</summary>
public sealed partial class AccessReviewTests
{
    private const string Xenc = "http://www.w3.org/2001/04/xmlenc#", Xenc11 = "http://www.w3.org/2009/xmlenc11#", Gcm256 = Xenc11 + "aes256-gcm", Oaep = Xenc + "rsa-oaep-mgf1p";
    private static readonly X509Certificate2 Idp = Certificate(), Stranger = Certificate();

    private static X509Certificate2 Certificate()
    {
        using var rsa = RSA.Create(2048);
        using var c = new CertificateRequest("CN=test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(c.Export(X509ContentType.Pkcs12), null);
    }

    private async Task<(Copy At, X509Certificate2 Key)> SamlServer()
    {
        var idp = $"""<md:EntityDescriptor xmlns:md="urn:oasis:names:tc:SAML:2.0:metadata" entityID="https://idp.example.com"><md:IDPSSODescriptor protocolSupportEnumeration="urn:oasis:names:tc:SAML:2.0:protocol"><md:KeyDescriptor use="signing"><ds:KeyInfo xmlns:ds="http://www.w3.org/2000/09/xmldsig#"><ds:X509Data><ds:X509Certificate>{Convert.ToBase64String(Idp.RawData)}</ds:X509Certificate></ds:X509Data></ds:KeyInfo></md:KeyDescriptor><md:SingleSignOnService Binding="urn:oasis:names:tc:SAML:2.0:bindings:HTTP-Redirect" Location="https://idp.example.com/sso"/></md:IDPSSODescriptor></md:EntityDescriptor>""";
        _db.Set("sso", "s1", new SsoProvider("s1", "saml", "Company", true, "", "", "", "", "", true, "viewer", [], []) { Metadata = idp });
        var a = await Server();
        return (a, await a.Saml.Key.Get(default));
    }

    private static XmlDocument Response(string email = "jane@example.com", int assertions = 1)
    {
        string now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"), until = DateTime.UtcNow.AddMinutes(5).ToString("yyyy-MM-ddTHH:mm:ssZ"), before = DateTime.UtcNow.AddMinutes(-1).ToString("yyyy-MM-ddTHH:mm:ssZ");
        const string at = "http://localhost:5000/api/auth/saml";
        var d = new XmlDocument { PreserveWhitespace = true };
        d.LoadXml($"""<samlp:Response xmlns:samlp="urn:oasis:names:tc:SAML:2.0:protocol" xmlns:saml="urn:oasis:names:tc:SAML:2.0:assertion" ID="_r1" Version="2.0" IssueInstant="{now}" Destination="{at}/acs" InResponseTo="_q1"><saml:Issuer>https://idp.example.com</saml:Issuer><samlp:Status><samlp:StatusCode Value="urn:oasis:names:tc:SAML:2.0:status:Success"/></samlp:Status>{string.Concat(Enumerable.Range(1, assertions).Select(i => $"""<saml:Assertion ID="_a{i}" Version="2.0" IssueInstant="{now}"><saml:Issuer>https://idp.example.com</saml:Issuer><saml:Subject><saml:NameID Format="urn:oasis:names:tc:SAML:1.1:nameid-format:emailAddress">{email}</saml:NameID><saml:SubjectConfirmation Method="urn:oasis:names:tc:SAML:2.0:cm:bearer"><saml:SubjectConfirmationData NotOnOrAfter="{until}" Recipient="{at}/acs" InResponseTo="_q1"/></saml:SubjectConfirmation></saml:Subject><saml:Conditions NotBefore="{before}" NotOnOrAfter="{until}"><saml:AudienceRestriction><saml:Audience>{at}/metadata</saml:Audience></saml:AudienceRestriction></saml:Conditions><saml:AuthnStatement AuthnInstant="{now}"><saml:AuthnContext><saml:AuthnContextClassRef>urn:oasis:names:tc:SAML:2.0:ac:classes:Password</saml:AuthnContextClassRef></saml:AuthnContext></saml:AuthnStatement></saml:Assertion>"""))}</samlp:Response>""");
        return d;
    }

    private static List<XmlElement> Assertions(XmlDocument d) => [.. d.DocumentElement!.ChildNodes.OfType<XmlElement>().Where(e => e.LocalName == "Assertion")];

    private static void Sign(XmlElement e, X509Certificate2 with)
    {
        var s = new SignedXml(e) { SigningKey = with.GetRSAPrivateKey() };
        s.SignedInfo!.CanonicalizationMethod = SignedXml.XmlDsigExcC14NTransformUrl; s.SignedInfo.SignatureMethod = SignedXml.XmlDsigRSASHA256Url;
        var r = new Reference("#" + e.GetAttribute("ID")) { DigestMethod = SignedXml.XmlDsigSHA256Url };
        r.AddTransform(new XmlDsigEnvelopedSignatureTransform()); r.AddTransform(new XmlDsigExcC14NTransform());
        s.AddReference(r); s.ComputeSignature();
        e.InsertAfter(e.OwnerDocument.ImportNode(s.GetXml(), true), e.ChildNodes.OfType<XmlElement>().First(x => x.LocalName == "Issuer"));
    }

    private static void Encrypt(XmlDocument d, X509Certificate2 to, string data = Gcm256, string key = Oaep)
    {
        foreach (var a in Assertions(d))
        {
            var box = d.CreateElement("saml", "EncryptedAssertion", "urn:oasis:names:tc:SAML:2.0:assertion");
            box.AppendChild(d.ImportNode(new Saml2EncryptedXml(to.GetRSAPublicKey()).EncryptAassertion(a, data, key), true));
            d.DocumentElement!.ReplaceChild(box, a);
        }
    }

    /// <summary>Giriş kabul edildiyse boş, yoksa nedeni.</summary>
    private static async Task<string> Post(Copy at, string xml)
    {
        var c = at.Request();
        c.Request.Method = "POST"; c.Request.ContentType = "application/x-www-form-urlencoded";
        c.Request.Form = new FormCollection(new Dictionary<string, StringValues> { ["SAMLResponse"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(xml)), ["RelayState"] = "s1" });
        try { await at.Saml.Receive(c, default); }
        catch (SsoException e) { Assert.Equal("sso_failed", e.Code); Assert.DoesNotContain("saml-answer", c.Response.Headers.SetCookie.ToString()); return e.Message; }
        Assert.Contains("saml-answer", c.Response.Headers.SetCookie.ToString());
        return "";
    }

    private const string Closed = "the encrypted assertion could not be opened";

    [Theory]
    [InlineData(Gcm256, Oaep)]
    [InlineData(Xenc11 + "aes128-gcm", Xenc11 + "rsa-oaep")]
    [InlineData(Xenc + "aes256-cbc", Oaep)]
    [InlineData(Xenc + "aes128-cbc", Xenc11 + "rsa-oaep")]
    public async Task Encrypted_assertion_signs_in(string data, string key)
    {
        var (at, own) = await SamlServer();
        var inner = Response(); Sign(Assertions(inner)[0], Idp); Encrypt(inner, own, data, key);
        Assert.Equal("", await Post(at, inner.OuterXml));
        var outer = Response(); Encrypt(outer, own, data, key); Sign(outer.DocumentElement!, Idp);
        Assert.Equal("", await Post(at, outer.OuterXml));
        var both = Response(); Sign(Assertions(both)[0], Idp); Encrypt(both, own, data, key); Sign(both.DocumentElement!, Idp);
        Assert.Equal("", await Post(at, both.OuterXml));
    }

    [Fact]
    public async Task Plain_assertion_still_signs_in()
    {
        var (at, _) = await SamlServer();
        var d = Response(); Sign(Assertions(d)[0], Idp);
        Assert.Equal("", await Post(at, d.OuterXml));
        Assert.NotEqual("", await Post(at, Response().OuterXml));
    }

    [Theory]
    [InlineData(Xenc + "aes256-cbc", Xenc + "rsa-1_5", "encryption method is not accepted")]
    [InlineData(Xenc + "aes192-cbc", Oaep, "encryption method is not accepted")]
    public async Task Other_methods_are_refused(string data, string key, string why)
    {
        var (at, own) = await SamlServer();
        var d = Response(); Sign(Assertions(d)[0], Idp); Encrypt(d, own, data, key);
        Assert.StartsWith(why, await Post(at, d.OuterXml));
    }

    [Fact]
    public async Task Encryption_does_not_replace_the_signature()
    {
        var (at, own) = await SamlServer();
        // Sertifika herkese açıktır: şifrelemeyi herkes yapabilir, imzalamayı yalnızca sağlayıcı
        var bare = Response(); Encrypt(bare, own);
        Assert.Contains("Signature", await Post(at, bare.OuterXml));
        var foreign = Response(); Sign(Assertions(foreign)[0], Stranger); Encrypt(foreign, own);
        Assert.Contains("Signature", await Post(at, foreign.OuterXml));
        var changed = Response(); Sign(Assertions(changed)[0], Idp); changed.LoadXml(changed.OuterXml.Replace("jane@", "boss@")); Encrypt(changed, own);
        Assert.Contains("Signature", await Post(at, changed.OuterXml));
        // Zarf imzalıyken içeriği değiştirmek de geçmez
        var swapped = Response(); Encrypt(swapped, own); Sign(swapped.DocumentElement!, Idp);
        var other = Response("boss@example.com"); Encrypt(other, own);
        XmlElement Box(XmlDocument x) => x.DocumentElement!.ChildNodes.OfType<XmlElement>().First(e => e.LocalName == "EncryptedAssertion");
        swapped.DocumentElement!.ReplaceChild(swapped.ImportNode(Box(other), true), Box(swapped));
        Assert.Contains("Signature", await Post(at, swapped.OuterXml));
    }

    [Theory]
    [InlineData(Gcm256)]
    [InlineData(Xenc + "aes256-cbc")]
    public async Task What_cannot_be_opened_always_gives_the_same_answer(string data)
    {
        var (at, own) = await SamlServer();
        var wrong = Response(); Sign(Assertions(wrong)[0], Idp); Encrypt(wrong, Stranger, data);
        Assert.Equal(Closed, await Post(at, wrong.OuterXml));
        for (var part = 0; part < 2; part++) // 0: anahtar, 1: içerik
        {
            var d = Response(); Sign(Assertions(d)[0], Idp); Encrypt(d, own, data);
            var v = d.GetElementsByTagName("CipherValue", Xenc)[part]!;
            var b = Convert.FromBase64String(v.InnerText); b[^1] ^= 1; b[^20] ^= 1; v.InnerText = Convert.ToBase64String(b);
            Assert.Equal(Closed, await Post(at, d.OuterXml));
        }
    }

    [Fact]
    public async Task Only_one_assertion_and_nothing_else_is_encrypted()
    {
        var (at, own) = await SamlServer();
        var two = Response(assertions: 2); foreach (var a in Assertions(two)) Sign(a, Idp); Encrypt(two, own);
        Assert.Contains("exactly one", await Post(at, two.OuterXml));

        // İmzalı ve şifreli bildirimin yanına düz, imzasız bir bildirim konur
        var mixed = Response(); Sign(Assertions(mixed)[0], Idp); Encrypt(mixed, own);
        mixed.DocumentElement!.AppendChild(mixed.ImportNode(Assertions(Response("boss@example.com"))[0], true));
        Assert.NotEqual("", await Post(at, mixed.OuterXml));

        // Şifreli bölüm başka yere taşınır, yerine imzasız bildirim konur
        var moved = Response(); Sign(Assertions(moved)[0], Idp); Encrypt(moved, own);
        var box = moved.DocumentElement!.ChildNodes.OfType<XmlElement>().First(e => e.LocalName == "EncryptedAssertion");
        var ext = moved.CreateElement("samlp", "Extensions", "urn:oasis:names:tc:SAML:2.0:protocol"); ext.AppendChild(box);
        moved.DocumentElement.AppendChild(ext); moved.DocumentElement.AppendChild(moved.ImportNode(Assertions(Response("boss@example.com"))[0], true));
        Assert.Contains("exactly one", await Post(at, moved.OuterXml));

        var outside = Response(); Sign(Assertions(outside)[0], Idp); Encrypt(outside, own);
        var value = (XmlElement)outside.GetElementsByTagName("CipherValue", Xenc)[1]!;
        var link = outside.CreateElement("e", "CipherReference", Xenc); link.SetAttribute("URI", "http://127.0.0.1:1/x");
        value.ParentNode!.ReplaceChild(link, value);
        Assert.Contains("in the response itself", await Post(at, outside.OuterXml));
    }

    [Fact]
    public async Task The_key_is_made_once_and_only_its_certificate_is_shown()
    {
        var (at, own) = await SamlServer();
        var file = await at.Saml.Metadata(at.Request(), default);
        Assert.Contains("use=\"encryption\"", file); Assert.Contains(Convert.ToBase64String(own.RawData), file);
        Assert.StartsWith("-----BEGIN CERTIFICATE-----", await at.Saml.Certificate(default));
        // Başka kopya ve yeniden başlayan sunucu aynı anahtarı kullanır
        Assert.Equal(own.Thumbprint, (await (await Server()).Saml.Key.Get(default)).Thumbprint);
        Assert.StartsWith("enc1:", at.Meta.SamlKey);
    }
}
