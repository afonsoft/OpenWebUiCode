using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Text;
using System.Security.Cryptography;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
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
        using (Assert.EnterMultipleScope())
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
        }
    }

    [Test]
    public void ParseInbound_MencaoEmCanal_RemoveSoBot_E_DefineThread()
    {
        // Covers RF-003: menção em canal remove a entidade do bot e preserva menções humanas.
        using var rsa = RSA.Create(2048);
        var adapter = NewAdapter(rsa);
        const string activity = """
            {"type":"message","id":"act-2","serviceUrl":"https://smba.trafficmanager.net/amer/","channelId":"msteams","text":"<at>Bot</at> status <at>Ana</at>","from":{"id":"29:user","aadObjectId":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","name":"Ana"},"recipient":{"id":"28:bot","name":"Bot"},"conversation":{"id":"19:channel","conversationType":"channel"},"channelData":{"tenant":{"id":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"}},"entities":[{"type":"mention","text":"<at>Bot</at>","mentioned":{"id":"28:bot","name":"Bot"}},{"type":"mention","text":"<at>Ana</at>","mentioned":{"id":"29:user","name":"Ana"}}]}
            """;

        var msg = adapter.ParseInbound(activity);

        Assert.That(msg, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(msg!.Text, Is.EqualTo("status <at>Ana</at>"));
            Assert.That(msg.ThreadId, Is.EqualTo("act-2"));
            Assert.That(msg.IsDirectMessage, Is.False);
        }
    }

    [Test]
    public void ParseInbound_Filtra_Mencao_Ao_Bot_Fora_Do_Inicio()
    {
        // Edge case SPEC: menção no meio não é invocação de canal na v1.
        using var rsa = RSA.Create(2048);
        var adapter = NewAdapter(rsa);
        const string activity = """
            {"type":"message","id":"act-mid","serviceUrl":"https://smba.trafficmanager.net/amer/","channelId":"msteams","text":"olá <at>Bot</at>","from":{"id":"29:user"},"recipient":{"id":"28:bot"},"conversation":{"id":"19:channel","conversationType":"channel"},"entities":[{"type":"mention","text":"<at>Bot</at>","mentioned":{"id":"28:bot","name":"Bot"}}]}
            """;

        Assert.That(adapter.ParseInbound(activity), Is.Null);
    }

    [Test]
    public void ParseInbound_Filtra_Tipos_Bot_Vazio_E_CanalSemMencao()
    {
        // Covers RF-003/AC: activities inelegíveis não viram mensagem nem side-effect.
        using var rsa = RSA.Create(2048);
        var adapter = NewAdapter(rsa);
        const string baseActivity = """
            {"type":"message","id":"act-3","serviceUrl":"https://smba.trafficmanager.net/amer/","channelId":"msteams","text":"olá","from":{"id":"29:user","aadObjectId":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"},"recipient":{"id":"28:bot"},"conversation":{"id":"19:chat","conversationType":"personal"}}
            """;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(adapter.ParseInbound(baseActivity.Replace("\"message\"", "\"invoke\"")), Is.Null);
            Assert.That(adapter.ParseInbound(baseActivity.Replace("olá", "   ")), Is.Null);
            Assert.That(adapter.ParseInbound(baseActivity.Replace("29:user", "28:bot")), Is.Null);
            Assert.That(adapter.ParseInbound(baseActivity.Replace("personal", "channel")), Is.Null);
            Assert.That(adapter.ParseInbound("not json"), Is.Null);
        }
    }

    [Test]
    public async Task VerifySignature_Rejeita_Audience_Issuer_Expirado_E_ServiceUrl_Divergente()
    {
        // Covers RF-002/AC: qualquer falha de autenticação é fail-closed.
        using var rsa = RSA.Create(2048);
        var adapter = NewAdapter(rsa);
        var activity = $$"""{"type":"message","serviceUrl":"{{ServiceUrl}}"}""";
        const string wrongService = """{"type":"message","serviceUrl":"https://evil.example/"}""";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await adapter.VerifySignatureAsync(Channel(), null, null, AppId, activity), Is.False);
            Assert.That(await adapter.VerifySignatureAsync(Channel(), "Bearer x", null, null, activity), Is.False);
            Assert.That(await adapter.VerifySignatureAsync(Channel(),
                "Bearer " + CreateToken(rsa, "wrong-app", ServiceUrl), null, AppId, activity), Is.False);
            Assert.That(await adapter.VerifySignatureAsync(Channel(),
                "Bearer " + CreateToken(rsa, AppId, ServiceUrl, issuer: "https://evil.example"), null, AppId, activity), Is.False);
            Assert.That(await adapter.VerifySignatureAsync(Channel(),
                "Bearer " + CreateToken(rsa, AppId, ServiceUrl, expires: DateTime.UtcNow.AddMinutes(-10)), null, AppId, activity), Is.False);
            Assert.That(await adapter.VerifySignatureAsync(Channel(),
                "Bearer " + CreateToken(rsa, AppId, ServiceUrl), null, AppId, wrongService), Is.False);
        }
    }

    [Test]
    public async Task SendReplyAsync_Usa_ClientCredentials_E_ReplyToId_No_ServiceUrl()
    {
        // Covers RF-004: reply Teams usa token Entra, serviceUrl da Activity e thread raiz.
        using var rsa = RSA.Create(2048);
        var handler = new CaptureHandler();
        var adapter = new TeamsAdapter(new Factory(handler), Config(rsa));
        var credentials = """{"appId":"11111111-1111-1111-1111-111111111111","tenantId":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb","clientSecret":"secret-test"}""";
        var target = new GatewayReplyTarget("19:chat", "act-1", ServiceUrl);

        var result = await adapter.SendReplyAsync(
            Channel(), target, "ola teams", credentials, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Ok, Is.True, result.Error);
            Assert.That(handler.Requests, Has.Count.EqualTo(2));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(handler.Requests[0].RequestUri!.Host,
                Is.EqualTo("login.microsoftonline.com"));
            Assert.That(handler.Requests[0].RequestUri!.AbsolutePath,
                Is.EqualTo("/bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb/oauth2/v2.0/token"));
            Assert.That(handler.Bodies[0], Does.Contain("scope=https%3A%2F%2Fapi.botframework.com%2F.default"));
            Assert.That(handler.Requests[1].RequestUri!.Host,
                Is.EqualTo("smba.trafficmanager.net"));
            Assert.That(handler.Requests[1].RequestUri!.AbsolutePath,
                Is.EqualTo("/amer/v3/conversations/19%3Achat/activities/act-1"));
            Assert.That(handler.Requests[1].Headers.Authorization?.Parameter,
                Is.EqualTo("connector-token"));
            Assert.That(handler.Bodies[1], Does.Contain("ola teams"));
        }
    }

    [Test]
    public async Task SendReplyAsync_Rejeita_ServiceUrl_Fora_Do_BotConnector()
    {
        using var rsa = RSA.Create(2048);
        var handler = new CaptureHandler();
        var adapter = new TeamsAdapter(new Factory(handler), Config(rsa));
        var target = new GatewayReplyTarget(
            "19:chat", "act-1", "https://evil.example/teams/");
        var credentials = """
            {"appId":"11111111-1111-1111-1111-111111111111","tenantId":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb","clientSecret":"secret"}
            """;

        var result = await adapter.SendReplyAsync(
            Channel(), target, "ola", credentials, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Ok, Is.False);
            Assert.That(result.Error, Does.Contain("ssrf"));
            Assert.That(handler.Requests, Is.Empty);
        }
    }

    [Test]
    public async Task VerifySignature_Rejeita_Bearer_Vazio_E_Activity_Malformada()
    {
        using var rsa = RSA.Create(2048);
        var adapter = NewAdapter(rsa);
        var token = CreateToken(rsa, AppId, ServiceUrl);
        var activity = $$"""{"type":"message","serviceUrl":"{{ServiceUrl}}"}""";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await adapter.VerifySignatureAsync(
                Channel(), "Bearer ", null, AppId, activity), Is.False);
            Assert.That(await adapter.VerifySignatureAsync(
                Channel(), "Bearer " + token, null, AppId, "not json"), Is.False);
        }
    }

    [Test]
    public void ParseInbound_Filtra_Conversa_NaoSuportada_E_Aceita_Pessoal_Sem_Tenant()
    {
        using var rsa = RSA.Create(2048);
        var adapter = NewAdapter(rsa);
        const string unsupported = """
            {"type":"message","id":"act-x","serviceUrl":"https://smba.trafficmanager.net/amer/","channelId":"msteams","text":"olá","from":{"id":"29:user"},"recipient":{"id":"28:bot"},"conversation":{"id":"19:x","conversationType":"meeting"}}
            """;
        const string personalWithoutTenant = """
            {"type":"message","id":"act-y","serviceUrl":"https://smba.trafficmanager.net/amer/","channelId":"msteams","text":"olá","from":{"id":"29:user"},"recipient":{"id":"28:bot"},"conversation":{"id":"19:chat","conversationType":"personal"}}
            """;

        Assert.That(adapter.ParseInbound(unsupported), Is.Null);
        var msg = adapter.ParseInbound(personalWithoutTenant);
        Assert.That(msg, Is.Not.Null);
        Assert.That(msg!.ExternalUserId, Is.EqualTo("29:user"));
    }

    [Test]
    public void ParseInbound_Filtra_Canal_Com_Entidades_Sem_Mencao_Do_Bot()
    {
        using var rsa = RSA.Create(2048);
        var adapter = NewAdapter(rsa);
        const string activity = """
            {"type":"message","id":"act-z","serviceUrl":"https://smba.trafficmanager.net/amer/","channelId":"msteams","text":"<at>Ana</at> olá","from":{"id":"29:user"},"recipient":{"id":"28:bot"},"conversation":{"id":"19:channel","conversationType":"channel"},"entities":[{"type":"mention","text":"<at>Ana</at>","mentioned":{"id":"29:user","name":"Ana"}}]}
            """;

        Assert.That(adapter.ParseInbound(activity), Is.Null);
    }

    [Test]
    public async Task SendReplyAsync_Rejeita_Credenciais_Malformadas()
    {
        using var rsa = RSA.Create(2048);
        var handler = new CaptureHandler();
        var adapter = new TeamsAdapter(new Factory(handler), Config(rsa));
        var target = new GatewayReplyTarget("19:chat", "act-1", ServiceUrl);

        var result = await adapter.SendReplyAsync(
            Channel(), target, "ola", "not-json", CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Ok, Is.False);
            Assert.That(result.Error, Does.Contain("credenciais inválidas"));
            Assert.That(handler.Requests, Is.Empty);
        }
    }

    [Test]
    public async Task SendReplyAsync_Retorna_Erro_Quando_Token_Falha()
    {
        using var rsa = RSA.Create(2048);
        var handler = new CaptureHandler
        {
            TokenStatus = HttpStatusCode.InternalServerError,
            TokenBody = new string('x', 250),
        };
        var adapter = new TeamsAdapter(new Factory(handler), Config(rsa));
        var target = new GatewayReplyTarget("19:chat", "act-1", ServiceUrl);

        var result = await adapter.SendReplyAsync(
            Channel(), target, "ola", ValidCredentials(), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Ok, Is.False);
            Assert.That(result.Error, Does.Contain("teams token 500"));
            Assert.That(handler.Requests, Has.Count.EqualTo(1));
        }
    }

    [Test]
    public async Task SendReplyAsync_ErroDaPlataforma_MascaraClientSecretServerOnly()
    {
        using var rsa = RSA.Create(2048);
        var handler = new CaptureHandler
        {
            TokenStatus = HttpStatusCode.InternalServerError,
            TokenBody = "client secret revogado: secret-test",
        };
        var adapter = new TeamsAdapter(new Factory(handler), Config(rsa));

        var result = await adapter.SendReplyAsync(
            Channel(), GatewayConnectorTarget(), "ola", ValidCredentials(),
            CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Ok, Is.False);
            Assert.That(result.Error, Does.Not.Contain("secret-test"));
            Assert.That(result.Error, Does.Contain(SecretScrubber.Redacted));
        }
    }

    [Test]
    public async Task SendReplyAsync_Retorna_Erro_Quando_Token_Vem_Invalido()
    {
        using var rsa = RSA.Create(2048);
        var handler = new CaptureHandler { TokenBody = "{}" };
        var adapter = new TeamsAdapter(new Factory(handler), Config(rsa));
        var target = GatewayConnectorTarget();

        var result = await adapter.SendReplyAsync(
            Channel(), target, "ola", ValidCredentials(), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Ok, Is.False);
            Assert.That(result.Error, Does.Contain("resposta inválida"));
        }
    }

    [Test]
    public async Task SendReplyAsync_Retorna_Erro_Quando_Conector_Falha()
    {
        using var rsa = RSA.Create(2048);
        var handler = new CaptureHandler
        {
            ConnectorStatus = HttpStatusCode.BadGateway,
            ConnectorBody = "bad gateway",
        };
        var adapter = new TeamsAdapter(new Factory(handler), Config(rsa));
        var target = GatewayConnectorTarget();

        var result = await adapter.SendReplyAsync(
            Channel(), target, "ola", ValidCredentials(), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Ok, Is.False);
            Assert.That(result.Error, Does.Contain("teams 502"));
            Assert.That(handler.Requests, Has.Count.EqualTo(2));
        }
    }

    private static GatewayReplyTarget GatewayConnectorTarget() =>
        new("19:chat", "act-1", ServiceUrl);

    private static string ValidCredentials() =>
        """{"appId":"11111111-1111-1111-1111-111111111111","tenantId":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb","clientSecret":"secret-test"}""";

    private static TeamsAdapter NewAdapter(RSA rsa) =>
        new(new StubFactory(), Config(rsa));

    private static StaticConfig Config(RSA rsa)
    {
        var key = new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = "teams-test" };
        var config = new OpenIdConnectConfiguration
        {
            Issuer = "https://api.botframework.com",
        };
        config.SigningKeys.Add(key);
        return new StaticConfig(config);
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
            NotBefore = DateTime.UtcNow.AddMinutes(-15),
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

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false);
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> Bodies { get; } = [];
        public HttpStatusCode TokenStatus { get; init; } = HttpStatusCode.OK;
        public string TokenBody { get; init; } =
            """{"token_type":"Bearer","expires_in":3600,"access_token":"connector-token"}""";
        public HttpStatusCode ConnectorStatus { get; init; } = HttpStatusCode.OK;
        public string ConnectorBody { get; init; } = "{}";

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken));
            Requests.Add(request);
            if (request.RequestUri!.Host == "login.microsoftonline.com")
            {
                return new HttpResponseMessage(TokenStatus)
                {
                    Content = new StringContent(
                        TokenBody, Encoding.UTF8, "application/json"),
                };
            }
            return new HttpResponseMessage(ConnectorStatus)
            {
                Content = new StringContent(ConnectorBody, Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class StubFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
