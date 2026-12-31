using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Security.Claims;
using System.Text;
using System.ServiceModel.Security;
using System.Text.Json;
using System.Xml;
using ITfoxtec.Identity.Saml2;
using ITfoxtec.Identity.Saml2.Schemas;
using ITfoxtec.Identity.Saml2.Schemas.Metadata;
using LogServer.Storage;

namespace LogServer.Access;

/// <summary>
/// SAML 2.0 ile giriş. Yalnızca buradan başlatılan giriş kabul edilir: cevap, tarayıcıdaki imzalı çerezde duran istek numarasına ait olmalıdır.
/// Sağlayıcı cevabı başka siteden POST ettiği için o istekte çerezler gelmez; doğrulanan kimlik kısa ömürlü bir çereze konup aynı siteden ikinci adımda alınır.
/// </summary>
public sealed class Saml(MetaStore meta, Sso sso, SamlKey key, ILogger<Saml> log)
{
    private sealed record State(string Provider, string Request, string Return, string Link, DateTime Until);
    private sealed record Answer(string Provider, string Request, External Who, DateTime Until);
    private sealed record Idp(string Issuer, Uri SignOn, System.Security.Cryptography.X509Certificates.X509Certificate2[] Certificates, DateTime Read);

    public const string Root = "/api/auth/saml", MetadataPath = Root + "/metadata", AcsPath = Root + "/acs", FinishPath = Root + "/finish", CertificatePath = Root + "/certificate";
    private const string StateCookie = "saml", AnswerCookie = "saml-answer";
    private readonly MetaStore _meta = meta;
    private readonly Sso _sso = sso;
    private readonly SamlKey _key = key;
    internal SamlKey Key => _key;
    private readonly ILogger<Saml> _log = log;
    private readonly ConcurrentDictionary<string, Idp> _idps = new();

    private static CookieOptions Options(HttpContext c, int minutes) => new() { HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = c.Request.IsHttps, Path = Root, MaxAge = TimeSpan.FromMinutes(minutes) };
    private string Me(HttpContext c) => _sso.PublicUrl(c) + MetadataPath;

    // ---- sağlayıcının bilgileri

    private async Task<Idp> Read(SsoProvider p, bool fresh, CancellationToken ct)
    {
        var key = p.Id + "|" + p.Authority + "|" + p.Metadata.GetHashCode();
        if (!fresh && _idps.TryGetValue(key, out var hit) && hit.Read > DateTime.UtcNow.AddHours(-1)) return hit;
        var xml = p.Metadata;
        if (xml.Length == 0)
        {
            using var r = await Outbound.Http.GetAsync(p.Authority, HttpCompletionOption.ResponseHeadersRead, ct);
            r.EnsureSuccessStatusCode();
            if (r.Content.Headers.ContentLength > 2 << 20) throw new SsoException("sso_failed", "metadata is too large");
            await r.Content.LoadIntoBufferAsync(2 << 20, ct);
            xml = await r.Content.ReadAsStringAsync(ct);
        }

        var x = Parse(xml);
        if (_idps.Count > 100) _idps.Clear();
        return _idps[key] = x;
    }

    private static Idp Parse(string xml)
    {
        try
        {
            // Belge tanımı (DTD) içeren metin okunmaz: dış dosya çekme ve genişleme saldırıları buradan yapılır
            using (var probe = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null })) while (probe.Read()) { }
            var e = new EntityDescriptor().ReadIdPSsoDescriptor(xml);
            var idp = e.IdPSsoDescriptor ?? throw new SsoException("sso_failed", "this is not an identity provider's metadata");
            var on = idp.SingleSignOnServices.FirstOrDefault(s => s.Binding == ProtocolBindings.HttpRedirect)?.Location ?? throw new SsoException("sso_failed", "the provider has no HTTP-Redirect sign-in address");
            if (on.Scheme is not ("https" or "http")) throw new SsoException("sso_failed", "invalid sign-in address");
            var certs = idp.SigningCertificates.Where(x => x.NotAfter > DateTime.Now).ToArray();
            if (certs.Length == 0) throw new SsoException("sso_failed", "no valid signing certificate");
            return new(e.EntityId, on, certs, DateTime.UtcNow);
        }
        catch (Exception e) when (e is XmlException or FormatException or ArgumentException or InvalidOperationException or NullReferenceException or System.Security.Cryptography.CryptographicException or Saml2RequestException) { throw new SsoException("sso_failed", "metadata could not be read: " + e.Message.Split('\n')[0]); }
    }

    /// <summary>Boş dönerse ayarlar kullanılabilir.</summary>
    public async Task<string> Test(SsoProvider p, CancellationToken ct)
    {
        try { await Read(p, fresh: true, ct); return ""; }
        catch (Exception e) when (e is SsoException or HttpRequestException or IOException or InvalidOperationException or TaskCanceledException) { return e is TaskCanceledException ? "timeout" : (e.InnerException?.Message ?? e.Message).Split('\n')[0]; }
    }

    private Saml2Configuration Config(HttpContext c, Idp idp)
    {
        var g = new Saml2Configuration
        {
            Issuer = Me(c), AllowedIssuer = idp.Issuer, SingleSignOnDestination = idp.SignOn, AudienceRestricted = true,
            // İmza, sağlayıcının bilgi dosyasındaki sertifikayla karşılaştırılır; sertifikalar çoğunlukla kendinden imzalıdır, zincir aranmaz
            CertificateValidationMode = X509CertificateValidationMode.None, RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
        };
        g.AllowedAudienceUris.Add(g.Issuer);
        g.SignatureValidationCertificates.AddRange(idp.Certificates);
        return g;
    }

    /// <summary>Sağlayıcıya verilecek bilgi dosyası.</summary>
    public async Task<string> Metadata(HttpContext c, CancellationToken ct)
    {
        // Veritabanı kapalıysa dosya yine verilir; içinde sertifika görmeyen sağlayıcı şifrelemeden gönderir
        var key = "";
        try { key = SamlKey.Descriptor(await _key.Get(ct)); }
        catch (Exception e) when (e is HttpRequestException or ClickHouseException or InvalidOperationException) { _log.LogWarning("SAML metadata has no encryption certificate: {Error}", e.Message.Split('\n')[0]); }
        var id = System.Security.SecurityElement.Escape(Me(c));
        var acs = System.Security.SecurityElement.Escape(_sso.PublicUrl(c) + AcsPath);
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <md:EntityDescriptor xmlns:md="urn:oasis:names:tc:SAML:2.0:metadata" entityID="{id}"><md:SPSSODescriptor AuthnRequestsSigned="false" WantAssertionsSigned="true" protocolSupportEnumeration="urn:oasis:names:tc:SAML:2.0:protocol">{key}<md:NameIDFormat>urn:oasis:names:tc:SAML:2.0:nameid-format:persistent</md:NameIDFormat><md:NameIDFormat>urn:oasis:names:tc:SAML:1.1:nameid-format:emailAddress</md:NameIDFormat><md:AssertionConsumerService Binding="urn:oasis:names:tc:SAML:2.0:bindings:HTTP-POST" Location="{acs}" index="0" isDefault="true"/></md:SPSSODescriptor></md:EntityDescriptor>
            """;
    }

    /// <summary>Şifreleme sertifikası, bilgi dosyasını okumayan sağlayıcılar için.</summary>
    public async Task<string> Certificate(CancellationToken ct) => (await _key.Get(ct)).ExportCertificatePem() + "\n";

    // ---- giriş

    public async Task<string> Begin(HttpContext c, SsoProvider p, string? back, string link, CancellationToken ct)
    {
        var req = new Saml2AuthnRequest(Config(c, await Read(p, false, ct))) { AssertionConsumerServiceUrl = new Uri(_sso.PublicUrl(c) + AcsPath), ProtocolBinding = ProtocolBindings.HttpPost };
        var s = new State(p.Id, req.IdAsString, Sso.Local(back), link, DateTime.UtcNow.AddMinutes(10));
        c.Response.Cookies.Append(StateCookie, _meta.Seal(JsonSerializer.Serialize(s)), Options(c, 10));
        return new Saml2RedirectBinding { RelayState = p.Id }.Bind(req).RedirectLocation.OriginalString;
    }

    /// <summary>Sağlayıcının cevabını doğrular ve kimliği ikinci adıma bırakır.</summary>
    public async Task Receive(HttpContext c, CancellationToken ct)
    {
        if (!c.Request.HasFormContentType) throw new SsoException("sso_failed", "no form");
        var f = await c.Request.ReadFormAsync(ct);
        var p = _meta.Sso.FirstOrDefault(x => x.Id == f["RelayState"].ToString() && x is { Enabled: true, Kind: "saml" }) ?? throw new SsoException("sso_expired", "unknown RelayState");
        var form = new NameValueCollection { ["SAMLResponse"] = f["SAMLResponse"].ToString(), ["RelayState"] = p.Id };
        var idp = await Read(p, false, ct);
        Saml2AuthnResponse r;
        try { r = Verify(c, idp, form); }
        // Sağlayıcı sertifikasını yenilemiş olabilir; bilgi dosyası bir kez daha okunur, art arda gelen bozuk cevaplar her seferinde istek çıkarmaz
        catch (SsoException) when (p.Metadata.Length == 0 && idp.Read < DateTime.UtcNow.AddMinutes(-1)) { r = Verify(c, await Read(p, true, ct), form); }
        if (r.InResponseToAsString is not { Length: > 0 } request) throw new SsoException("sso_expired", "sign-in was not started here");
        // Yalnızca eşlenecek gruplar taşınır: yüzlerce grubu olan kişinin çerezi sınırı aşardı
        var who = Who(p, r);
        if (who.Groups is { } all) who = who with { Groups = [.. all.Where(g => p.Map.Any(m => m.Group.Equals(g, StringComparison.OrdinalIgnoreCase)))] };
        c.Response.Cookies.Append(AnswerCookie, _meta.Seal(JsonSerializer.Serialize(new Answer(p.Id, request, who, DateTime.UtcNow.AddMinutes(2)))), Options(c, 2));
    }

    private Saml2AuthnResponse Verify(HttpContext c, Idp idp, NameValueCollection form)
    {
        var q = new ITfoxtec.Identity.Saml2.Http.HttpRequest { Method = "POST", Form = form, QueryString = "", Query = [] };
        var secret = false;
        try
        {
            var b = new Saml2PostBinding();
            var g = Config(c, idp);
            if (secret = SamlKey.Check(Encoding.UTF8.GetString(Convert.FromBase64String(form["SAMLResponse"]!)))) g.DecryptionCertificates.Add(_key.Current ?? throw new SsoException("sso_failed", "this server has no key for encrypted assertions yet; its metadata creates one"));
            var r = new Saml2AuthnResponse(g);
            b.ReadSamlResponse(q, r);
            if (r.Status != Saml2StatusCodes.Success) throw new SsoException("sso_refused", $"{r.Status} {r.StatusMessage}");
            b.Unbind(q, r); // imza, yayıncı, hedef kitle ve süre burada denetlenir
            if (r.Destination is { } d && d.OriginalString != _sso.PublicUrl(c) + AcsPath) throw new SsoException("sso_failed", "the response was meant for another address");
            return r;
        }
        // Neden açılamadığı söylenmez: yanlış anahtar, bozuk dolgu ve bozuk içerik ayırt edilirse şifreli metin denenerek çözülebilir
        catch (Exception e) when (secret && e is AggregateException or System.Security.Cryptography.CryptographicException) { throw new SsoException("sso_failed", "the encrypted assertion could not be opened"); }
        catch (Exception e) when (e is not (SsoException or OutOfMemoryException)) { throw new SsoException("sso_failed", e.GetType().Name + ": " + e.Message.Split('\n')[0]); } // kitaplık bozuk içerikte türlü hatalar verir; hiçbiri giriş sayılmaz
    }

    public async Task<(User User, SsoProvider Provider, string Return)> Finish(HttpContext c, CancellationToken ct)
    {
        T? Take<T>(string name) where T : class { var v = _meta.Unseal(c.Request.Cookies[name]); c.Response.Cookies.Delete(name, new() { Path = Root }); return v is null ? null : JsonSerializer.Deserialize<T>(v); }
        var s = Take<State>(StateCookie);
        var a = Take<Answer>(AnswerCookie);
        if (s is null || a is null || s.Until < DateTime.UtcNow || a.Until < DateTime.UtcNow || s.Provider != a.Provider || s.Request != a.Request) throw new SsoException("sso_expired");
        var p = _meta.Sso.FirstOrDefault(x => x.Id == s.Provider && x is { Enabled: true, Kind: "saml" }) ?? throw new SsoException("sso_expired");
        return (await _sso.Provision(p, a.Who, s.Link, ct), p, s.Return);
    }

    // Sağlayıcılar aynı bilgiyi farklı adlarla gönderir: kısa ad, WS-Fed adresi ya da LDAP numarası
    private const string Ws = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/", Ms = "http://schemas.microsoft.com/ws/2008/06/identity/claims/";
    private static readonly string[] Email = ["email", "mail", "emailaddress", "user.email", Ws + "emailaddress", "urn:oid:0.9.2342.19200300.100.1.3", "urn:oid:1.2.840.113549.1.9.1"];
    private static readonly string[] Name = ["displayname", "name", "cn", "user.name", "http://schemas.microsoft.com/identity/claims/displayname", "urn:oid:2.16.840.1.113730.3.1.241", "urn:oid:2.5.4.3"];
    private static readonly string[] First = ["firstname", "givenname", "user.firstname", Ws + "givenname", "urn:oid:2.5.4.42"], Last = ["lastname", "surname", "sn", "user.lastname", Ws + "surname", "urn:oid:2.5.4.4"];
    private static readonly string[] Login = ["username", "uid", "preferred_username", "urn:oid:0.9.2342.19200300.100.1.1"], Groups = ["groups", "group", "memberof", "role", "roles", Ms + "groups", Ms + "role", "http://schemas.xmlsoap.org/claims/group"];

    private static External Who(SsoProvider p, Saml2AuthnResponse r)
    {
        var claims = r.ClaimsIdentity.Claims.Where(c => c.Type != ClaimTypes.NameIdentifier).ToList();
        string One(string[] names) => names.Select(n => claims.FirstOrDefault(c => c.Type.Equals(n, StringComparison.OrdinalIgnoreCase) && c.Value.Length > 0)?.Value).FirstOrDefault(v => v is not null) ?? "";
        var id = r.NameId?.Value ?? "";
        var email = One(Email) is { Length: > 0 } e ? e : id.Contains('@') ? id : "";
        // Geçici kimlik her girişte değişir; onunla hesap açılırsa kişi her seferinde yeni biri olurdu
        if (r.NameId?.Format?.OriginalString.EndsWith(":transient", StringComparison.Ordinal) == true) id = email.Length > 0 ? "email:" + email.ToLowerInvariant() : throw new SsoException("sso_failed", "the provider sends a temporary name id and no e-mail");
        var names = p.GroupsClaim.Length > 0 ? [p.GroupsClaim] : Groups;
        var groups = claims.Where(c => names.Contains(c.Type, StringComparer.OrdinalIgnoreCase)).Select(c => c.Value).Distinct().ToArray();
        var login = One(Login) is { Length: > 0 } l ? l : email.Length > 0 ? email : id;
        var full = One(Name) is { Length: > 0 } n ? n : (One(First) + " " + One(Last)).Trim();
        return new(id, login, full.Length > 0 ? full : login, email, true, groups);
    }
}
