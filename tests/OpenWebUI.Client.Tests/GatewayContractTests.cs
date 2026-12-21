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

        Assert.Multiple(() =>
        {
            Assert.That(create.SigningSecret, Is.EqualTo("signing-test"));
            Assert.That(update.SigningSecret, Is.EqualTo("signing-new"));
            Assert.That(createJson, Does.Contain("\"signingSecret\":\"signing-test\""));
            Assert.That(updateJson, Does.Contain("\"signingSecret\":\"signing-new\""));
            Assert.That(response?.VerificationSecretRef, Is.EqualTo("GATEWAY_SIGN_X"));
        });
    }
}
