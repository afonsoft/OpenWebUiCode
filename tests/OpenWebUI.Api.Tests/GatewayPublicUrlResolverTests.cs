using Microsoft.Extensions.Configuration;
using OpenWebUI.Infrastructure.Services.Gateway;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Resolver da URL pública canônica do gateway
/// (SPEC-20261221-gateway-commands-approvals RF-006): só HTTP(S) absoluto,
/// sem user-info/query/fragment; configuração inválida é omitida.
/// </summary>
[TestFixture]
public class GatewayPublicUrlResolverTests
{
    /// <summary>Covers RF-006/AC-006: URL válida compõe link canônico da conversa.</summary>
    [Test]
    public void Url_Valida_Compoem_Link_Do_Chat()
    {
        var resolver = Resolver("https://chat.example.com/");

        Assert.That(resolver.ChatUrl("abc-123"),
            Is.EqualTo("https://chat.example.com/c/abc-123"));
    }

    /// <summary>Covers RF-006/AC-006: variantes inválidas não produzem link.</summary>
    [TestCase("http://user:pass@example.com")]
    [TestCase("https://example.com/path?q=1")]
    [TestCase("https://example.com/#frag")]
    [TestCase("ftp://example.com")]
    [TestCase("example.com")]
    [TestCase("")]
    public void Url_Invalida_Omite_Link(string configured)
    {
        var resolver = Resolver(configured);

        Assert.That(resolver.ChatUrl("abc"), Is.Null);
    }

    /// <summary>Covers RF-006: sem configuração não falha comandos/notificações.</summary>
    [Test]
    public void Url_Ausente_Omite_Link()
    {
        var resolver = Resolver(null);

        Assert.That(resolver.ChatUrl("abc"), Is.Null);
    }

    private static GatewayPublicUrlResolver Resolver(string? value)
    {
        var values = value is null
            ? new Dictionary<string, string?>()
            : new Dictionary<string, string?> { ["WEBUI_PUBLIC_URL"] = value };
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
        return new GatewayPublicUrlResolver(config);
    }
}
