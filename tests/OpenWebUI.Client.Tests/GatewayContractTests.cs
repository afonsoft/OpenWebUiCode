using System.Text.Json;
using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Client.Tests;

/// <summary>Contratos Slack do gateway serializados pelo client.</summary>
[TestFixture]
public class GatewayContractTests
{
    private static readonly JsonSerializerOptions CamelCase = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    [Test]
    public void SlackContracts_Preservam_SigningSecret_E_VerificationSecretRef()
    {
        var create = new GatewayChannelCreatePayload(
            "slack", "xoxb-test", null, "m1", null, "signing-test");
        var update = new GatewayChannelUpdatePayload(
            null, null, null, null, null, null, "signing-new");

        var createJson = JsonSerializer.Serialize(create, CamelCase);
        var updateJson = JsonSerializer.Serialize(update, CamelCase);
        const string responseJson = """
            {"id":"ch1","platform":"slack","secretRef":"GATEWAY_BOT_X","webhookSecret":"wh","toolsPolicy":"strict","defaultModelId":"m1","personaId":null,"enabled":true,"createdAt":1,"webhookUrl":"/api/v1/gateway/slack/ch1","setWebhookHint":null,"verificationSecretRef":"GATEWAY_SIGN_X"}
            """;
        var response = JsonSerializer.Deserialize<GatewayChannelResponse>(
            responseJson, CamelCase);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(create.SigningSecret, Is.EqualTo("signing-test"));
            Assert.That(update.SigningSecret, Is.EqualTo("signing-new"));
            Assert.That(createJson, Does.Contain("\"signingSecret\":\"signing-test\""));
            Assert.That(updateJson, Does.Contain("\"signingSecret\":\"signing-new\""));
            Assert.That(response?.VerificationSecretRef, Is.EqualTo("GATEWAY_SIGN_X"));
        }
    }

    [Test]
    public void TeamsContracts_Preservam_Credenciais_Entra_No_Payload()
    {
        var create = new GatewayChannelCreatePayload(
            "teams", string.Empty, null, "m1", null, null,
            "11111111-1111-1111-1111-111111111111",
            "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb", "client-secret-test");
        var update = new GatewayChannelUpdatePayload(
            null, null, null, null, null, null, null,
            "11111111-1111-1111-1111-111111111111",
            "botframework.com", "client-secret-new");

        var createJson = JsonSerializer.Serialize(create, CamelCase);
        var updateJson = JsonSerializer.Serialize(update, CamelCase);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(create.TeamsAppId, Is.EqualTo("11111111-1111-1111-1111-111111111111"));
            Assert.That(create.TeamsTenantId, Is.EqualTo("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"));
            Assert.That(create.TeamsClientSecret, Is.EqualTo("client-secret-test"));
            Assert.That(update.TeamsAppId, Is.EqualTo("11111111-1111-1111-1111-111111111111"));
            Assert.That(update.TeamsTenantId, Is.EqualTo("botframework.com"));
            Assert.That(update.TeamsClientSecret, Is.EqualTo("client-secret-new"));
            Assert.That(createJson, Does.Contain("teamsAppId").And.Contains("11111111-1111-1111-1111-111111111111"));
            Assert.That(createJson, Does.Contain("teamsTenantId").And.Contains("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"));
            Assert.That(createJson, Does.Contain("teamsClientSecret").And.Contains("client-secret-test"));
            Assert.That(updateJson, Does.Contain("teamsTenantId").And.Contains("botframework.com"));
            Assert.That(updateJson, Does.Contain("teamsClientSecret").And.Contains("client-secret-new"));
        }
    }
}
