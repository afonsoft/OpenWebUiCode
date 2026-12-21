using System.IdentityModel.Tokens.Jwt;
using System.Security.Cryptography;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Services.Gateway;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Adapter Teams do gateway (SPEC-20261221-teams-gateway RF-002/RF-003):
/// validação JWT Bot Framework e parse normalizado de Activities.
/// </summary>
[TestFixture]
public class TeamsAdapterTests
{
    private const string AppId = "11111111-1111-1111-1111-111111111111";
    private const string ServiceUrl = "https://smba.trafficmanager.net/amer/";

    [Test]
    public async Task VerifySignature_Aceita_Jwt_BotFramework_Valido()
    {
        // Covers RF-002: JWT assinado pelo metadata oficial, issuer/audience/serviceUrl corretos.
        using var rsa = RSA.Create(2048);
        var adapter = NewAdapter(rsa);
        var token = CreateToken(rsa, AppId, ServiceUrl);
        var activity = $$"""{"type":"message","serviceUrl":"{{ServiceUrl}}"}""";

        var ok = await adapter.VerifySignatureAsync(
            Channel(), "Bearer " + token, null, AppId, activity);

        Assert.That(ok, Is.True);
    }

    [Test]
    public void ParseInbound_Dm_Normaliza_Activity_Com_ServiceUrl()
    {
        // Covers RF-003: DM pessoal vira mensagem gateway com ids estáveis e serviceUrl.
        using var rsa = RSA.Create(2048);
        var adapter = NewAdapter(rsa);
        const string activity = """
            {"type":"message","id":"act-1","serviceUrl":"https://smba.trafficmanager.net/amer/","channelId":"msteams","text":"olá","from":{"id":"29:user","aadObjectId":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","name":"Ana"},"recipient":{"id":"28:bot","name":"Bot"},"conversation":{"id":"19:chat","conversationType":"personal"},"channelData":{"tenant":{"id":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"}}}
            """;

        var msg = adapter.ParseInbound(activity);

        Assert.That(msg, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(msg!.ExternalChatId, Is.EqualTo("19:chat"));
            Assert.That(msg.ExternalUserId,
                Is.EqualTo("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb:aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"));
            Assert.That(msg.ExternalName, Is.EqualTo("Ana"));
            Assert.That(msg.Text, Is.EqualTo("olá"));
            Assert.That(msg.MessageId, Is.EqualTo("act-1"));
            Assert.That(msg.EventId, Is.EqualTo("act-1"));
            Assert.That(msg.ThreadId, Is.Null);
            Assert.That(msg.IsDirectMessage, Is.True);
            Assert.That(msg.ServiceUrl, Is.EqualTo(ServiceUrl));
        });
    }

    private static TeamsAdapter NewAdapter(RSA rsa)
    {
        var key = new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = "teams-test" };
        var config = new OpenIdConnectConfiguration
        {
            Issuer = "https://api.botframework.com",
        };
        config.SigningKeys.Add(key);
        return new TeamsAdapter(new StubFactory(), new StaticConfig(config));
    }

    private static string CreateToken(
        RSA rsa, string audience, string serviceUrl,
        string issuer = "https://api.botframework.com", DateTime? expires = null)
    {
        var key = new RsaSecurityKey(rsa) { KeyId = "teams-test" };
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Expires = expires ?? DateTime.UtcNow.AddMinutes(10),
            SigningCredentials = new SigningCredentials(
                key, SecurityAlgorithms.RsaSha256),
            Claims = new Dictionary<string, object>
            {
                ["serviceurl"] = serviceUrl,
            },
        };
        return new JwtSecurityTokenHandler().CreateEncodedJwt(descriptor);
    }

    private static GatewayChannel Channel() => new()
    {
        Id = "channel-1",
        OwnerUserId = "owner-1",
        Platform = "teams",
    };

    private sealed class StaticConfig(OpenIdConnectConfiguration config)
        : IConfigurationManager<OpenIdConnectConfiguration>
    {
        public Task<OpenIdConnectConfiguration> GetConfigurationAsync(
            CancellationToken cancel) => Task.FromResult(config);

        public void RequestRefresh()
        {
        }
    }

    private sealed class StubFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
