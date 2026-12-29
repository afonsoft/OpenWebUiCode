using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;
using Microsoft.AspNetCore.Mvc.Testing;
using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Testes da slice enterprise-sso (SAML 2.0): metadata do SP, redirect
/// SP-initiated ao IdP e ACS validando assertions assinadas (fixture com
/// certificado self-signed gerado em teste) — JIT user + JWT + 401 quando
/// a assinatura/issuer/audiência não confere.
/// </summary>
[TestFixture, IsolateEnvironment]
[NonParallelizable]
public class SamlTests
{
    private const string IdpEntityId = "https://idp.test/entity";
    private const string AcsAudience = "http://localhost/saml/acs";

    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _admin = null!;
    private HttpClient _anon = null!;
    private string _dbPath = null!;
    private X509Certificate2 _idpCert = null!;
    private X509Certificate2 _rogueCert = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-saml-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", $"Data Source={_dbPath}");
        _factory = new WebApplicationFactory<Program>();
        _admin = _factory.CreateClient();
        _anon = _factory.CreateClient(
            new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var admin = await SignUpAsync("Admin", "admin@saml.local", "senha123");
        _admin.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", admin.Token);
        await _admin.PostAsJsonAsync("/api/v1/auths/admin/config",
            AdminConfig.Default with { DefaultUserRole = "user" });

        _idpCert = NewCert("cn=idp-test", IdpRsaKey);
        _rogueCert = NewCert("cn=rogue", RogueRsaKey);

        var cfg = await _admin.PostAsJsonAsync("/api/v1/configs/saml",
            new SamlConfigRequest(
                Enabled: true,
                IdpSsoUrl: "https://idp.test/sso",
                IdpEntityId: IdpEntityId,
                IdpCert: _idpCert.ExportCertificatePem(),
                SpEntityId: null,
                RoleAttribute: null));
        cfg.EnsureSuccessStatusCode();
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _idpCert.Dispose();
        _rogueCert.Dispose();
        IdpRsaKey.Dispose();
        RogueRsaKey.Dispose();
        _anon.Dispose();
        _admin.Dispose();
        _factory.Dispose();
        if (File.Exists(_dbPath))
        {
            TestInfra.DeleteDb(_dbPath);
        }
    }

    private async Task<(string Token, string UserId)> SignUpAsync(
        string name, string email, string password)
    {
        using var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/v1/auths/signup",
            new { name, email, password });
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<AuthResponse>();
        return (auth!.Token, auth.User.Id);
    }

    // Cada certificado precisa da própria chave: compartilhar uma RSA faz o
    // cert "rogue" assinar com a mesma chave do IdP — a assinatura passa na
    // validação e T04 deixa de testar o que deveria.
    private static readonly RSA IdpRsaKey = RSA.Create(2048);
    private static readonly RSA RogueRsaKey = RSA.Create(2048);

    private static X509Certificate2 NewCert(string cn, RSA key) =>
        new CertificateRequest(cn, key, HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1),
                DateTimeOffset.UtcNow.AddYears(1));

    /// <summary>GET /saml/metadata retorna EntityDescriptor do SP.</summary>
    [Test]
    public async Task T01_Metadata_RetornaEntityDescriptor()
    {
        var response = await _anon.GetAsync("/saml/metadata");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var xml = await response.Content.ReadAsStringAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(xml, Does.Contain("EntityDescriptor"));
            Assert.That(xml, Does.Contain("/saml/acs"));
            Assert.That(xml, Does.Contain("WantAssertionsSigned=\"true\""));
        }
    }

    /// <summary>GET /saml/login redireciona ao IdP com SAMLRequest encodado.</summary>
    [Test]
    public async Task T02_Login_RedirecionaAoIdp()
    {
        var response = await _anon.GetAsync("/saml/login");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
        var location = response.Headers.Location!.ToString();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(location, Does.StartWith("https://idp.test/sso"));
            Assert.That(location, Does.Contain("SAMLRequest="));
        }
    }

    /// <summary>Assertion assinada pelo IdP autentica e emite JWT (JIT user).</summary>
    [Test]
    public async Task T03_Acs_AssertionValida_CriaUsuarioEEmeiteJwt()
    {
        var samlResponse = BuildSignedResponse(
            _idpCert, email: "samluser@saml.local", nameId: "samluser@saml.local",
            audience: AcsAudience);
        var response = await PostAcsAsync(samlResponse);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
        var location = response.Headers.Location!.ToString();
        Assert.That(location, Does.StartWith("/?oauth_token="));

        var token = Uri.UnescapeDataString(location["/?oauth_token=".Length..]);
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", token);
        var me = await client.GetFromJsonAsync<UserResponse>("/api/v1/auths/");
        Assert.That(me!.Email, Is.EqualTo("samluser@saml.local"));
    }

    /// <summary>Assertion assinada por certificado desconhecido é rejeitada.</summary>
    [Test]
    public async Task T04_Acs_AssinaturaInvalida_Retorna401()
    {
        var samlResponse = BuildSignedResponse(
            _rogueCert, email: "rogue@saml.local", nameId: "rogue@saml.local",
            audience: AcsAudience);
        var response = await PostAcsAsync(samlResponse);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    /// <summary>Assertion com issuer divergente do configurado é rejeitada.</summary>
    [Test]
    public async Task T05_Acs_IssuerDivergente_Retorna401()
    {
        var samlResponse = BuildSignedResponse(
            _idpCert, email: "x@saml.local", nameId: "x@saml.local",
            audience: AcsAudience, issuer: "https://outro-idp.test/entity");
        var response = await PostAcsAsync(samlResponse);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    /// <summary>Assertion com audience incorreta é rejeitada.</summary>
    [Test]
    public async Task T06_Acs_AudienceIncorreta_Retorna401()
    {
        var samlResponse = BuildSignedResponse(
            _idpCert, email: "x@saml.local", nameId: "x@saml.local",
            audience: "https://outra-app.test/acs");
        var response = await PostAcsAsync(samlResponse);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    /// <summary>Assertion forjada não assinada antes da assertion assinada é rejeitada.</summary>
    [Test]
    public async Task T07_Acs_AssertionForjadaAntesDaAssinada_Retorna401()
    {
        var samlResponse = BuildSignatureWrappingResponse(
            forgedEmail: "attacker@saml.local",
            signedEmail: "legit@saml.local",
            audience: AcsAudience);
        var response = await PostAcsAsync(samlResponse);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    /// <summary>Assinatura válida referenciando outro elemento não autentica a assertion.</summary>
    [Test]
    public async Task T08_Acs_AssinaturaComReferenciaExterna_Retorna401()
    {
        var samlResponse = BuildSignedResponse(
            _idpCert, email: "x@saml.local", nameId: "x@saml.local",
            audience: AcsAudience, foreignReferenceId: "_evidence");
        var response = await PostAcsAsync(samlResponse);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    /// <summary>Response assinada, mas fora do schema SAML, é rejeitada antes de autenticar.</summary>
    [Test]
    public async Task T10_Acs_ResponseForaDoSchema_Retorna401()
    {
        var validResponse = BuildSignedResponse(
            _idpCert, email: "schema@saml.local", nameId: "schema@saml.local",
            audience: AcsAudience);
        var xml = Encoding.UTF8.GetString(Convert.FromBase64String(validResponse));
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(xml);
        var unexpected = doc.CreateElement("t", "Unexpected", "urn:openwebui:saml-tests");
        unexpected.InnerText = "schema violation outside the signed assertion";
        doc.DocumentElement!.AppendChild(unexpected);
        var samlResponse = Convert.ToBase64String(Encoding.UTF8.GetBytes(doc.OuterXml));

        var response = await PostAcsAsync(samlResponse);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    /// <summary>Response sem o Status obrigatório do protocolo SAML é rejeitada pelo schema.</summary>
    [Test]
    public async Task T13_Acs_ResponseSemStatus_Retorna401()
    {
        var validResponse = BuildSignedResponse(
            _idpCert, email: "status@saml.local", nameId: "status@saml.local",
            audience: AcsAudience);
        var xml = Encoding.UTF8.GetString(Convert.FromBase64String(validResponse));
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(xml);
        const string protocolNs = "urn:oasis:names:tc:SAML:2.0:protocol";
        var status = doc.GetElementsByTagName("Status", protocolNs)
            .OfType<XmlElement>().Single();
        doc.DocumentElement!.RemoveChild(status);
        var samlResponse = Convert.ToBase64String(Encoding.UTF8.GetBytes(doc.OuterXml));

        var response = await PostAcsAsync(samlResponse);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    /// <summary>Assertion válida embrulhada em raiz que não é samlp:Response é rejeitada.</summary>
    [Test]
    public async Task T11_Acs_AssertionEmRaizEstranha_Retorna401()
    {
        var validResponse = BuildSignedResponse(
            _idpCert, email: "root@saml.local", nameId: "root@saml.local",
            audience: AcsAudience);
        var xml = Encoding.UTF8.GetString(Convert.FromBase64String(validResponse));
        const string assertionStart = "<saml:Assertion";
        const string assertionEnd = "</saml:Assertion>";
        var start = xml.IndexOf(assertionStart, StringComparison.Ordinal);
        var end = xml.IndexOf(assertionEnd, StringComparison.Ordinal) + assertionEnd.Length;
        var assertionXml = xml[start..end];
        var wrappedXml = $"""
            <t:Wrapper xmlns:t="urn:openwebui:saml-tests"
                xmlns:saml="urn:oasis:names:tc:SAML:2.0:assertion">
              {assertionXml}
            </t:Wrapper>
            """;
        var samlResponse = Convert.ToBase64String(Encoding.UTF8.GetBytes(wrappedXml));

        var response = await PostAcsAsync(samlResponse);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    /// <summary>Assertion válida escondida em Extensions não é tratada como assertion da response.</summary>
    [Test]
    public async Task T12_Acs_AssertionEmExtensions_Retorna401()
    {
        var validResponse = BuildSignedResponse(
            _idpCert, email: "extensions@saml.local", nameId: "extensions@saml.local",
            audience: AcsAudience);
        var xml = Encoding.UTF8.GetString(Convert.FromBase64String(validResponse));
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(xml);
        const string assertionNs = "urn:oasis:names:tc:SAML:2.0:assertion";
        const string protocolNs = "urn:oasis:names:tc:SAML:2.0:protocol";
        var assertion = doc.GetElementsByTagName("Assertion", assertionNs)
            .OfType<XmlElement>().Single();
        doc.DocumentElement!.RemoveChild(assertion);
        var extensions = doc.CreateElement("samlp", "Extensions", protocolNs);
        extensions.AppendChild(assertion);
        var status = doc.GetElementsByTagName("Status", protocolNs)
            .OfType<XmlElement>().Single();
        doc.DocumentElement.InsertBefore(extensions, status);
        var samlResponse = Convert.ToBase64String(Encoding.UTF8.GetBytes(doc.OuterXml));

        var response = await PostAcsAsync(samlResponse);

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    /// <summary>SAML desabilitado → endpoints retornam 404.</summary>
    [Test]
    public async Task T09_Desabilitado_EndpointsRetornam404()
    {
        await _admin.PostAsJsonAsync("/api/v1/configs/saml",
            new SamlConfigRequest(false, null, null, null, null, null));
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That((await _anon.GetAsync("/saml/login")).StatusCode,
                    Is.EqualTo(HttpStatusCode.NotFound));
                Assert.That((await _anon.GetAsync("/saml/metadata")).StatusCode,
                    Is.EqualTo(HttpStatusCode.NotFound));
            }
        }
        finally
        {
            await _admin.PostAsJsonAsync("/api/v1/configs/saml",
                new SamlConfigRequest(true, null, null, null, null, null));
        }
    }

    private async Task<HttpResponseMessage> PostAcsAsync(string samlResponseBase64)
    {
        using var content = new FormUrlEncodedContent(
            new Dictionary<string, string> { ["SAMLResponse"] = samlResponseBase64 });
        return await _anon.PostAsync("/saml/acs", content);
    }

    /// <summary>Monta uma resposta com assertion forjada antes da assertion assinada legítima.</summary>
    private string BuildSignatureWrappingResponse(
        string forgedEmail, string signedEmail, string audience)
    {
        var signedResponse = BuildSignedResponse(
            _idpCert, email: signedEmail, nameId: signedEmail, audience: audience);
        var xml = Encoding.UTF8.GetString(Convert.FromBase64String(signedResponse));
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(xml);

        var signedAssertion = doc.GetElementsByTagName(
            "Assertion", "urn:oasis:names:tc:SAML:2.0:assertion")
            .OfType<XmlElement>().Single();
        var now = DateTime.UtcNow;
        var forgedXml = $"""
            <saml:Assertion xmlns:saml="urn:oasis:names:tc:SAML:2.0:assertion"
                ID="_f{Guid.NewGuid():N}" Version="2.0"
                IssueInstant="{now:yyyy-MM-dd'T'HH:mm:ss'Z'}">
              <saml:Issuer>{IdpEntityId}</saml:Issuer>
              <saml:Subject>
                <saml:NameID Format="urn:oasis:names:tc:SAML:1.1:nameid-format:emailAddress">{forgedEmail}</saml:NameID>
              </saml:Subject>
              <saml:Conditions
                  NotBefore="{now.AddMinutes(-5):yyyy-MM-dd'T'HH:mm:ss'Z'}"
                  NotOnOrAfter="{now.AddMinutes(5):yyyy-MM-dd'T'HH:mm:ss'Z'}">
                <saml:AudienceRestriction>
                  <saml:Audience>{audience}</saml:Audience>
                </saml:AudienceRestriction>
              </saml:Conditions>
              <saml:AttributeStatement>
                <saml:Attribute Name="email">
                  <saml:AttributeValue>{forgedEmail}</saml:AttributeValue>
                </saml:Attribute>
                <saml:Attribute Name="name">
                  <saml:AttributeValue>Atacante SAML</saml:AttributeValue>
                </saml:Attribute>
              </saml:AttributeStatement>
            </saml:Assertion>
            """;
        var forgedFragment = doc.CreateDocumentFragment();
        forgedFragment.InnerXml = forgedXml;
        doc.DocumentElement!.InsertBefore(forgedFragment, signedAssertion);

        return Convert.ToBase64String(Encoding.UTF8.GetBytes(doc.OuterXml));
    }

    /// <summary>Monta uma SAMLResponse com Assertion assinada (enveloped signature).</summary>
    private static string BuildSignedResponse(
        X509Certificate2 cert, string email, string nameId,
        string audience, string? issuer = null, string? foreignReferenceId = null)
    {
        issuer ??= IdpEntityId;
        var now = DateTime.UtcNow;
        var assertionId = $"_a{Guid.NewGuid():N}";
        var xml = $"""
            <samlp:Response xmlns:samlp="urn:oasis:names:tc:SAML:2.0:protocol"
                xmlns:saml="urn:oasis:names:tc:SAML:2.0:assertion"
                ID="_r{Guid.NewGuid():N}" Version="2.0"
                IssueInstant="{now:yyyy-MM-dd'T'HH:mm:ss'Z'}"
                Destination="http://localhost/saml/acs">
              <saml:Issuer>{issuer}</saml:Issuer>
              <samlp:Status>
                <samlp:StatusCode Value="urn:oasis:names:tc:SAML:2.0:status:Success"/>
              </samlp:Status>
              <saml:Assertion ID="{assertionId}" Version="2.0"
                  IssueInstant="{now:yyyy-MM-dd'T'HH:mm:ss'Z'}">
                <saml:Issuer>{issuer}</saml:Issuer>
                <saml:Subject>
                  <saml:NameID Format="urn:oasis:names:tc:SAML:1.1:nameid-format:emailAddress">{nameId}</saml:NameID>
                </saml:Subject>
                <saml:Conditions
                    NotBefore="{now.AddMinutes(-5):yyyy-MM-dd'T'HH:mm:ss'Z'}"
                    NotOnOrAfter="{now.AddMinutes(5):yyyy-MM-dd'T'HH:mm:ss'Z'}">
                  <saml:AudienceRestriction>
                    <saml:Audience>{audience}</saml:Audience>
                  </saml:AudienceRestriction>
                </saml:Conditions>
                <saml:AttributeStatement>
                  <saml:Attribute Name="email">
                    <saml:AttributeValue>{email}</saml:AttributeValue>
                  </saml:Attribute>
                  <saml:Attribute Name="name">
                    <saml:AttributeValue>Usuário SAML</saml:AttributeValue>
                  </saml:Attribute>
                </saml:AttributeStatement>
              </saml:Assertion>
            </samlp:Response>
            """;

        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(xml);
        var assertion = (XmlElement)doc.GetElementsByTagName(
            "Assertion", "urn:oasis:names:tc:SAML:2.0:assertion")[0]!;

        var signingTarget = assertion;
        if (foreignReferenceId is not null)
        {
            var evidence = doc.CreateElement("t", "Evidence", "urn:openwebui:saml-tests");
            evidence.SetAttribute("ID", foreignReferenceId);
            evidence.InnerText = "signed outside the assertion";
            doc.DocumentElement!.InsertBefore(evidence, assertion);
            signingTarget = evidence;
        }

        var signedXml = new SignedXml(doc)
        {
            SigningKey = cert.GetRSAPrivateKey(),
        };
        signedXml.SignedInfo!.CanonicalizationMethod =
            SignedXml.XmlDsigExcC14NTransformUrl;
        var reference = new Reference($"#{signingTarget.GetAttribute("ID")}");
        reference.AddTransform(new XmlDsigEnvelopedSignatureTransform());
        reference.AddTransform(new XmlDsigExcC14NTransform());
        signedXml.AddReference(reference);
        var keyInfo = new KeyInfo();
        keyInfo.AddClause(new KeyInfoX509Data(cert));
        signedXml.KeyInfo = keyInfo;
        signedXml.ComputeSignature();
        var signature = doc.ImportNode(signedXml.GetXml(), true);
        var issuerElement = assertion.GetElementsByTagName(
            "Issuer", "urn:oasis:names:tc:SAML:2.0:assertion")[0]!;
        assertion.InsertAfter(signature, issuerElement);

        return Convert.ToBase64String(Encoding.UTF8.GetBytes(doc.OuterXml));
    }
}
