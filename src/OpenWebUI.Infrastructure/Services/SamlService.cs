using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;
using System.Xml.Schema;
using System.IO.Compression;
using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Login SAML 2.0 SP-initiated (HTTP-POST binding): monta o AuthnRequest,
/// expõe o metadata do SP e valida assertions do IdP (assinatura via
/// <see cref="SignedXml"/>, issuer, janela de validade e audience).
/// Não usa biblioteca externa — o BCL cobre XML-DSig; o XML é parseado
/// com resolução de entidades proibida (anti-XXE).
/// </summary>
public class SamlService(ConfigService config)
{
    private const string Saml2Ns = "urn:oasis:names:tc:SAML:2.0:assertion";
    private const string Saml2PNs = "urn:oasis:names:tc:SAML:2.0:protocol";
    private static readonly XmlSchemaSet SamlSchemas = LoadSamlSchemas();

    /// <summary>Configuração SAML efetiva (valores de config `saml.*`).</summary>
    public async Task<SamlSettings> GetSettingsAsync(CancellationToken ct = default) =>
        new(
            await config.GetAsync("saml.enabled", false, ct),
            await config.GetAsync("saml.idp_sso_url", string.Empty, ct),
            await config.GetAsync("saml.idp_entity_id", string.Empty, ct),
            await config.GetAsync("saml.idp_cert", string.Empty, ct),
            await config.GetAsync("saml.sp_entity_id", string.Empty, ct),
            await config.GetAsync("saml.role_attribute", string.Empty, ct));

    /// <summary>EntityDescriptor do SP (sem chave — AuthnRequests não assinados).</summary>
    public static string BuildMetadata(SamlSettings settings, string entityId, string acsUrl) =>
        $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <md:EntityDescriptor xmlns:md="urn:oasis:names:tc:SAML:2.0:metadata" entityID="{Escape(entityId)}">
          <md:SPSSODescriptor protocolSupportEnumeration="urn:oasis:names:tc:SAML:2.0:protocol"
              AuthnRequestsSigned="false" WantAssertionsSigned="true">
            <md:NameIDFormat>urn:oasis:names:tc:SAML:1.1:nameid-format:emailAddress</md:NameIDFormat>
            <md:AssertionConsumerService Binding="urn:oasis:names:tc:SAML:2.0:bindings:HTTP-POST"
                Location="{Escape(acsUrl)}" index="0" isDefault="true"/>
          </md:SPSSODescriptor>
        </md:EntityDescriptor>
        """;

    /// <summary>Monta o redirect SP-initiated (AuthnRequest DEFLATE + Base64 + URL-encoded).</summary>
    public static string BuildLoginRedirect(SamlSettings settings, string entityId, string acsUrl)
    {
        var authnRequest = $"""
            <samlp:AuthnRequest xmlns:samlp="urn:oasis:names:tc:SAML:2.0:protocol"
                xmlns:saml="urn:oasis:names:tc:SAML:2.0:assertion"
                ID="_{Guid.NewGuid():N}" Version="2.0"
                IssueInstant="{DateTime.UtcNow:yyyy-MM-dd'T'HH:mm:ss'Z'}"
                AssertionConsumerServiceURL="{Escape(acsUrl)}"
                ProtocolBinding="urn:oasis:names:tc:SAML:2.0:bindings:HTTP-POST">
              <saml:Issuer>{Escape(entityId)}</saml:Issuer>
            </samlp:AuthnRequest>
            """;
        var bytes = Encoding.UTF8.GetBytes(authnRequest);
        using var buffer = new MemoryStream();
        using (var deflate = new DeflateStream(buffer, CompressionMode.Compress, leaveOpen: true))
        {
            deflate.Write(bytes);
        }

        var encoded = Uri.EscapeDataString(Convert.ToBase64String(buffer.ToArray()));
        var separator = settings.IdpSsoUrl.Contains('?') ? '&' : '?';
        return $"{settings.IdpSsoUrl}{separator}SAMLRequest={encoded}";
    }

    /// <summary>
    /// Valida uma SAMLResponse (Base64 do POST /acs): assinatura, issuer,
    /// janela NotBefore/NotOnOrAfter e audience. Retorna o usuário extraído
    /// ou null quando qualquer validação falha.
    /// </summary>
    /// <param name="samlResponseBase64">Valor do campo SAMLResponse.</param>
    /// <param name="settings">Configuração SAML.</param>
    /// <param name="expectedAudience">URI esperado em AudienceRestriction (ACS URL ou entity id).</param>
    public static SamlAssertion? ValidateResponse(
        string samlResponseBase64, SamlSettings settings, string expectedAudience)
    {
        XmlDocument doc;
        try
        {
            var xml = Encoding.UTF8.GetString(Convert.FromBase64String(samlResponseBase64));
            doc = LoadSecureXml(xml);
        }
        catch (FormatException)
        {
            return null;
        }
        catch (XmlException)
        {
            return null;
        }
        catch (XmlSchemaException)
        {
            return null;
        }

        var responseElement = doc.DocumentElement;
        if (responseElement?.LocalName != "Response"
            || responseElement.NamespaceURI != Saml2PNs)
        {
            return null;
        }

        var assertions = responseElement.ChildNodes.OfType<XmlElement>()
            .Where(element => element is { LocalName: "Assertion", NamespaceURI: Saml2Ns })
            .ToList();
        if (assertions.Count != 1)
        {
            return null;
        }
        var assertion = assertions[0];

        // 1. A assertion consumida precisa estar diretamente assinada pelo IdP.
        if (!ValidateAssertionSignature(assertion, settings.IdpCert))
        {
            return null;
        }

        // 2. Issuer
        var issuer = assertion.GetElementsByTagName("Issuer", Saml2Ns)
            .OfType<XmlElement>().FirstOrDefault()?.InnerText;
        if (!string.IsNullOrEmpty(settings.IdpEntityId)
            && !string.Equals(issuer, settings.IdpEntityId, StringComparison.Ordinal))
        {
            return null;
        }

        // 3. Janela de validade + audience
        if (!ValidateConditions(assertion, settings, expectedAudience))
        {
            return null;
        }

        var nameId = assertion.GetElementsByTagName("NameID", Saml2Ns)
            .OfType<XmlElement>().FirstOrDefault()?.InnerText;
        if (string.IsNullOrWhiteSpace(nameId))
        {
            return null;
        }

        var attributes = ReadAttributes(assertion);

        var email = FirstValue(attributes, "email", "mail", "emailaddress",
            "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress") ?? nameId;
        var displayName = FirstValue(attributes, "name", "displayname", "displayName",
            "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name");
        var role = string.IsNullOrEmpty(settings.RoleAttribute)
            ? null : FirstValue(attributes, settings.RoleAttribute);

        return new SamlAssertion(nameId, email, displayName, role);
    }

    /// <summary>Janela NotBefore/NotOnOrAfter (±1min skew) + AudienceRestriction.</summary>
    private static bool ValidateConditions(
        XmlElement assertion, SamlSettings settings, string expectedAudience)
    {
        var conditions = assertion.GetElementsByTagName("Conditions", Saml2Ns)
            .OfType<XmlElement>().FirstOrDefault();
        if (conditions is null)
        {
            return true;
        }
        var now = DateTime.UtcNow;
        var notBefore = ParseInstant(conditions.GetAttribute("NotBefore"));
        var notOnOrAfter = ParseInstant(conditions.GetAttribute("NotOnOrAfter"));
        if ((notBefore is not null && now < notBefore.Value.AddMinutes(-1))
            || (notOnOrAfter is not null && now >= notOnOrAfter.Value.AddMinutes(1)))
        {
            return false;
        }

        var audiences = conditions.GetElementsByTagName("Audience", Saml2Ns)
            .OfType<XmlElement>().Select(e => e.InnerText).ToList();
        return audiences.Count == 0
            || audiences.Any(a => string.Equals(
                a, expectedAudience, StringComparison.OrdinalIgnoreCase)
                || string.Equals(a, settings.SpEntityId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>AttributeStatement → dicionário Name→primeiro AttributeValue.</summary>
    private static Dictionary<string, string> ReadAttributes(XmlElement assertion)
    {
        var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var attr in assertion.GetElementsByTagName("Attribute", Saml2Ns).OfType<XmlElement>())
        {
            var name = attr.GetAttribute("Name");
            var value = attr.GetElementsByTagName("AttributeValue", Saml2Ns)
                .OfType<XmlElement>().FirstOrDefault()?.InnerText;
            if (!string.IsNullOrEmpty(name) && value is not null)
            {
                attributes[name] = value;
            }
        }
        return attributes;
    }

    /// <summary>
    /// Valida a assinatura enveloped da própria assertion consumida, amarrando
    /// o Reference URI ao ID dela para impedir XML Signature Wrapping.
    /// </summary>
    private static bool ValidateAssertionSignature(XmlElement assertion, string certPem)
    {
        if (string.IsNullOrWhiteSpace(certPem))
        {
            return false;
        }

        X509Certificate2 cert;
        try
        {
            cert = certPem.Contains("BEGIN CERTIFICATE")
                ? X509Certificate2.CreateFromPem(certPem)
                : X509CertificateLoader.LoadCertificate(Convert.FromBase64String(certPem));
        }
        catch (System.Security.Cryptography.CryptographicException) { return false; }
        catch (FormatException) { return false; }

        var signatures = assertion.ChildNodes.OfType<XmlElement>()
            .Where(element => element is { LocalName: "Signature", NamespaceURI: SignedXml.XmlDsigNamespaceUrl })
            .ToList();
        var assertionId = assertion.GetAttribute("ID");
        if (signatures.Count != 1 || string.IsNullOrEmpty(assertionId)
            || !IsUniqueAssertionId(assertion, assertionId))
        {
            return false;
        }

        try
        {
            var signedXml = new SignedXml(assertion.OwnerDocument);
            signedXml.LoadXml(signatures[0]);
            if (signedXml.SignedInfo is null
                || !IsAllowedCanonicalizationMethod(signedXml.SignedInfo.CanonicalizationMethod)
                || signedXml.SignedInfo.References.Count != 1
                || signedXml.SignedInfo.References[0] is not Reference reference
                || !string.Equals(reference.Uri, $"#{assertionId}", StringComparison.Ordinal)
                || !HasOnlySafeReferenceTransforms(reference))
            {
                return false;
            }

            return signedXml.CheckSignature(cert, verifySignatureOnly: true);
        }
        catch (System.Security.Cryptography.CryptographicException) { return false; }
        catch (System.Xml.XmlException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>Garante que o Reference URI não resolve para outro elemento com ID repetido.</summary>
    private static bool IsUniqueAssertionId(XmlElement assertion, string assertionId)
    {
        var elements = assertion.OwnerDocument.SelectNodes("//*")
            ?.OfType<XmlElement>() ?? Enumerable.Empty<XmlElement>();
        var matches = elements.Where(element =>
            element.GetAttribute("ID") == assertionId
            || element.GetAttribute("Id") == assertionId
            || element.GetAttribute("id") == assertionId).ToList();
        return matches.Count == 1 && ReferenceEquals(matches[0], assertion);
    }

    /// <summary>Permite apenas canonicalização XML-DSig sem execução/ seleção arbitrária.</summary>
    private static bool IsAllowedCanonicalizationMethod(string algorithm) =>
        algorithm == SignedXml.XmlDsigC14NTransformUrl
        || algorithm == SignedXml.XmlDsigExcC14NTransformUrl
        || algorithm == SignedXml.XmlDsigC14NWithCommentsTransformUrl
        || algorithm == SignedXml.XmlDsigExcC14NWithCommentsTransformUrl;

    /// <summary>Restringe transforms ao enveloped signature e canonicalização C14N/ExcC14N.</summary>
    private static bool HasOnlySafeReferenceTransforms(Reference reference)
    {
        var algorithms = new List<string>();
        for (var index = 0; index < reference.TransformChain.Count; index++)
        {
            var algorithm = reference.TransformChain[index].Algorithm;
            if (algorithm is null)
            {
                return false;
            }
            algorithms.Add(algorithm);
        }
        return algorithms.Count is >= 1 and <= 2
            && algorithms.Contains(SignedXml.XmlDsigEnvelopedSignatureTransformUrl)
            && algorithms.All(IsAllowedReferenceTransform);
    }

    /// <summary>Verifica se o transform da referência é envelope removível ou canonicalização segura.</summary>
    private static bool IsAllowedReferenceTransform(string algorithm) =>
        algorithm == SignedXml.XmlDsigEnvelopedSignatureTransformUrl
        || IsAllowedCanonicalizationMethod(algorithm);

    /// <summary>
    /// Compila os XSDs oficiais SAML/XMLSig/XMLEnc embutidos; nenhum schema é
    /// resolvido da rede ou do documento validado.
    /// </summary>
    private static XmlSchemaSet LoadSamlSchemas()
    {
        var assembly = typeof(SamlService).Assembly;
        var schemas = new XmlSchemaSet { XmlResolver = null };
        AddSchema(assembly, schemas, "xmldsig-core-schema.xsd");
        AddSchema(assembly, schemas, "xenc-schema.xsd");
        AddSchema(assembly, schemas, "saml-schema-assertion-2.0.xsd");
        AddSchema(assembly, schemas, "saml-schema-protocol-2.0.xsd");
        schemas.Compile();
        return schemas;
    }

    private static void AddSchema(System.Reflection.Assembly assembly, XmlSchemaSet schemas, string fileName)
    {
        var resourceName = assembly.GetManifestResourceNames()
            .SingleOrDefault(name => name.EndsWith(fileName, StringComparison.Ordinal));
        if (resourceName is null)
        {
            throw new InvalidOperationException($"Schema SAML embutido não encontrado: {fileName}");
        }
        using var stream = assembly.GetManifestResourceStream(resourceName)!;
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
        };
        using var reader = XmlReader.Create(stream, settings);
        schemas.Add(null, reader);
    }

    /// <summary>
    /// Carrega secure XML.
    /// </summary>
    private static XmlDocument LoadSecureXml(string xml)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
        };
        settings.ValidationType = ValidationType.Schema;
        settings.Schemas = SamlSchemas;
        var doc = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        doc.Load(reader);
        return doc;
    }

    /// <summary>
    /// Analisa os dados de instant.
    /// </summary>
    private static DateTime? ParseInstant(string value) =>
        DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed.ToUniversalTime() : null;

    /// <summary>
    /// Seleciona o primeiro item de valor.
    /// </summary>
    private static string? FirstValue(Dictionary<string, string> attrs, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (attrs.TryGetValue(key, out var value))
            {
                return value;
            }
        }

        return null;
    }

    /// <summary>
    /// Escapa a operação.
    /// </summary>
    private static string Escape(string value) =>
        value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
            .Replace("\"", "&quot;");
}

/// <summary>Configuração SAML resolvida do config.</summary>
public sealed record SamlSettings(
    bool Enabled, string IdpSsoUrl, string IdpEntityId, string IdpCert,
    string SpEntityId, string RoleAttribute);

/// <summary>Dados extraídos de uma assertion SAML válida.</summary>
public sealed record SamlAssertion(
    string NameId, string Email, string? DisplayName, string? Role);
