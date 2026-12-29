using System.Text.Json;
using Microsoft.AspNetCore.Http;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>Operadores declarativos e fail-closed do registry de providers externos.</summary>
[TestFixture]
public class ExternalWebhookProviderServiceTests
{
    private static readonly JsonSerializerOptions CachedJsonSerializerOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);

    [Test]
    public void EvaluateFilters_InContainsExists_AplicamAndPorCampo()
    {
        using var doc = JsonDocument.Parse("""
        {
          "action": "update",
          "data": {
            "title": "Corrigir login do bot",
            "assignee": { "displayName": "Ada" },
            "team": { "key": "ENG" }
          }
        }
        """);
        var filters = JsonSerializer.Serialize(
            new Dictionary<string, AutomationHookFilterRule>
            {
                ["action"] = new(In: ["create", "update"]),
                ["data.title"] = new(Contains: "login"),
                ["data.assignee.displayName"] = new(Exists: true),
            }, CachedJsonSerializerOptions);

        Assert.That(ExternalWebhookProviderService.EvaluateFilters(
            "linear", filters, doc.RootElement), Is.True);
    }

    [Test]
    public void EvaluateFilters_QualquerRegraNaoAtendida_Filtra()
    {
        using var doc = JsonDocument.Parse("""{"action":"update","data":{"title":"x","team":{"key":"ENG"}}}""");
        var filters = JsonSerializer.Serialize(
            new Dictionary<string, AutomationHookFilterRule>
            {
                ["action"] = new(In: ["create"]),
                ["data.team.key"] = new(Eq: "ENG"),
            }, CachedJsonSerializerOptions);

        Assert.That(ExternalWebhookProviderService.EvaluateFilters(
            "linear", filters, doc.RootElement), Is.False);
    }

    [Test]
    public void VerifySignature_LinearEPagerDuty_ValidamHexTimingSafe()
    {
        const string secret = "secret";
        const string body = """{"ok":true}""";
        var signature = Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(secret),
            System.Text.Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
        var linear = new DefaultHttpContext().Request;
        linear.Headers["Linear-Signature"] = signature.ToUpperInvariant();
        var pager = new DefaultHttpContext().Request;
        pager.Headers["X-PagerDuty-Signature"] = $"v1=deadbeef, v1={signature}";

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ExternalWebhookProviderService.VerifySignature(
                "linear", secret, body, linear), Is.True);
            Assert.That(ExternalWebhookProviderService.VerifySignature(
                "pagerduty", secret, body, pager), Is.True);
            linear.Headers["Linear-Signature"] = "00";
            Assert.That(ExternalWebhookProviderService.VerifySignature(
                "linear", secret, body, linear), Is.False);
        }
    }

    [Test]
    public void ExtractMetadata_PayloadsSemMetadataObrigatoria_FalhamSemVazarPayload()
    {
        var request = new DefaultHttpContext().Request;
        request.Headers["Linear-Event"] = "Issue";

        var linear = ExternalWebhookProviderService.ExtractMetadata(
            "linear", request, """{"type":"Issue","data":{}}""");
        request.Headers["Linear-Delivery"] = "delivery-1";
        request.Headers.Remove("Linear-Event");
        var missingEvent = ExternalWebhookProviderService.ExtractMetadata(
            "linear", request, """{"type":"Issue","data":{}}""");
        var pager = ExternalWebhookProviderService.ExtractMetadata(
            "pagerduty", request, """{"event":{"id":"evt-only"}}""");
        var invalid = ExternalWebhookProviderService.ExtractMetadata(
            "jira", request, """{"broken""");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(linear.Success, Is.False);
            Assert.That(missingEvent.Success, Is.False);
            Assert.That(pager.Success, Is.False);
            Assert.That(invalid.Success, Is.False);
            Assert.That(linear.Error, Does.Not.Contain("Issue"));
        }
    }

    [Test]
    public void ExtractMetadata_MetadataGigante_RejeitaFailClosed()
    {
        var longValue = new string('x', 201);
        var body = "{\"event\":{\"id\":\"" + longValue
            + "\",\"event_type\":\"incident.triggered\"}}";

        var result = ExternalWebhookProviderService.ExtractMetadata(
            "pagerduty", new DefaultHttpContext().Request, body);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.Error, Is.EqualTo("metadata do webhook excede o limite"));
        }
    }

    [Test]
    public void EvaluateFilters_JsonCorrompidoOuProviderDesconhecido_FiltraFailClosed()
    {
        using var doc = JsonDocument.Parse("""{"action":"create"}""");

        var invalidJson = ExternalWebhookProviderService.EvaluateFilters(
            "linear", "not-json", doc.RootElement);
        var unknownProvider = ExternalWebhookProviderService.EvaluateFilters(
            "unknown", null, doc.RootElement);
        var withoutFilters = ExternalWebhookProviderService.EvaluateFilters(
            "linear", null, doc.RootElement);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(invalidJson, Is.False);
            Assert.That(unknownProvider, Is.False);
            Assert.That(withoutFilters, Is.True);
        }
    }

    [Test]
    public void RenderDefaultTemplate_CamposAusentes_UsaPlaceholderNeutro()
    {
        using var doc = JsonDocument.Parse("""{"webhookEvent":"jira:issue_created","issue":{"key":"ENG-1"}}""");

        var rendered = ExternalWebhookProviderService.RenderDefaultTemplate(
            "jira", doc.RootElement, "hook:test");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rendered, Does.Contain("Project: -"));
            Assert.That(rendered, Does.Contain("Assignee: -"));
            Assert.That(rendered, Does.Contain("ENG-1"));
        }
    }

    [Test]
    public void RenderDefaultTemplate_MuitosLabels_MantemCapsEProveniencia()
    {
        var labels = string.Join(',', Enumerable.Range(0, 100)
            .Select(i => $$"""{"name":"label-{{i}}-xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx"}"""));
        using var doc = JsonDocument.Parse($$"""
        {
          "type": "Issue",
          "action": "create",
          "data": {
            "identifier": "ENG-1",
            "title": "x",
            "state": { "name": "Todo" },
            "priority": 1,
            "labels": [{{labels}}],
            "assignee": { "displayName": "Ada" },
            "url": "https://linear.example/ENG-1"
          }
        }
        """);

        var rendered = ExternalWebhookProviderService.RenderDefaultTemplate(
            "linear", doc.RootElement, "hook:test");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rendered, Has.Length.LessThanOrEqualTo(
                WebhookPromptTemplate.MaxRenderedChars));
            Assert.That(rendered, Does.Contain("<untrusted_input"));
            Assert.That(rendered, Does.Contain("</untrusted_input>"));
        }
    }

    [Test]
    public void ExtractLinear_TimestampForaDoRangeUnix_RejeitaSemExcecao()
    {
        var request = new DefaultHttpContext().Request;
        request.Headers["Linear-Event"] = "Issue";
        request.Headers["Linear-Delivery"] = "delivery-1";
        const string body = """{"type":"Issue","webhookTimestamp":9223372036854775807,"data":{}}""";

        var result = ExternalWebhookProviderService.ExtractMetadata(
            "linear", request, body);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.AuthenticationFailure, Is.True);
        }
    }

    [Test]
    public void EvaluateFilters_ContainsNaoAtendidoEExistsFalse_SaoRespeitados()
    {
        using var doc = JsonDocument.Parse("""{"action":"update","data":{"title":"x","team":{"key":"ENG"}}}""");
        static string Filters(string path, AutomationHookFilterRule rule) =>
            JsonSerializer.Serialize(
                new Dictionary<string, AutomationHookFilterRule> { [path] = rule },
                CachedJsonSerializerOptions);

        var containsMiss = ExternalWebhookProviderService.EvaluateFilters(
            "linear", Filters("data.title", new(Contains: "login")),
            doc.RootElement);
        var absentField = ExternalWebhookProviderService.EvaluateFilters(
            "linear", Filters("data.assignee.displayName", new(Exists: false)),
            doc.RootElement);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(containsMiss, Is.False);
            Assert.That(absentField, Is.True);
        }
    }

    [Test]
    public void EvaluateFilters_CampoAusenteComComparador_FiltraSemErro()
    {
        using var doc = JsonDocument.Parse("""{"action":"create","data":{"team":{"key":"ENG"}}}""");
        var filters = JsonSerializer.Serialize(
            new Dictionary<string, AutomationHookFilterRule>
            {
                ["data.assignee.displayName"] = new(Eq: "Ada"),
            }, CachedJsonSerializerOptions);

        Assert.That(ExternalWebhookProviderService.EvaluateFilters(
            "linear", filters, doc.RootElement), Is.False);
    }

    [Test]
    public void ValidateConfiguration_CapsDeFiltros_SaoFailClosed()
    {
        static Dictionary<string, AutomationHookFilterRule> One(
            string path, AutomationHookFilterRule rule) =>
            new() { [path] = rule };
        var tooMany = Enumerable.Range(0, 21)
            .ToDictionary(i => i == 0 ? "action" : $"type{i}",
                _ => new AutomationHookFilterRule(Eq: "x"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ExternalWebhookProviderService.ValidateConfiguration(
                "linear", null, null,
                new Dictionary<string, AutomationHookFilterRule>()), Is.Not.Null);
            Assert.That(ExternalWebhookProviderService.ValidateConfiguration(
                "linear", null, null, tooMany), Is.Not.Null);
            Assert.That(ExternalWebhookProviderService.ValidateConfiguration(
                "linear", null, null,
                One("action", new(Eq: string.Empty))), Is.Not.Null);
            Assert.That(ExternalWebhookProviderService.ValidateConfiguration(
                "linear", null, null,
                One("action", new(Eq: new string('x', 201)))), Is.Not.Null);
            Assert.That(ExternalWebhookProviderService.ValidateConfiguration(
                "linear", null, null,
                One("action", new(Contains: new string('x', 201)))), Is.Not.Null);
            Assert.That(ExternalWebhookProviderService.ValidateConfiguration(
                "linear", null, null,
                One("action", new(In: []))), Is.Not.Null);
            Assert.That(ExternalWebhookProviderService.ValidateConfiguration(
                "linear", null, null,
                One("action", new(In: [" "]))), Is.Not.Null);
            Assert.That(ExternalWebhookProviderService.ValidateConfiguration(
                "linear", null, null,
                One("action", new(In: Enumerable.Range(0, 21).Select(i => i.ToString()).ToArray()))),
                Is.Not.Null);
        }
    }

    [Test]
    public void EffectiveTemplateKey_DefaultOverrideEProviderLegado_SaoDeterministicos()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ExternalWebhookProviderService.EffectiveTemplateKey(
                "linear", null, null), Is.EqualTo("linear.issue.default"));
            Assert.That(ExternalWebhookProviderService.EffectiveTemplateKey(
                "linear", " linear.issue.v1 ", null), Is.EqualTo("linear.issue.v1"));
            Assert.That(ExternalWebhookProviderService.EffectiveTemplateKey(
                "linear", null, "{{data.title}}"), Is.Null);
            Assert.That(ExternalWebhookProviderService.EffectiveTemplateKey(
                "github", null, null), Is.Null);
        }
    }

    [Test]
    public void VerifySignature_HeadersAusentesOuSemV1_Falham()
    {
        var request = new DefaultHttpContext().Request;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ExternalWebhookProviderService.VerifySignature(
                "linear", "secret", "{}", request), Is.False);
            Assert.That(ExternalWebhookProviderService.VerifySignature(
                "pagerduty", "secret", "{}", request), Is.False);
            request.Headers["X-PagerDuty-Signature"] = "v2=abc,other";
            Assert.That(ExternalWebhookProviderService.VerifySignature(
                "pagerduty", "secret", "{}", request), Is.False);
        }
    }

    [Test]
    public void ExtractLinear_TimestampStringValidoEFuturoForaDaTolerancia()
    {
        var request = new DefaultHttpContext().Request;
        request.Headers["Linear-Event"] = "Issue";
        request.Headers["Linear-Delivery"] = "delivery-1";
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var valid = "{\"type\":\"Issue\",\"webhookTimestamp\":\"" + now + "\",\"data\":{}}";
        var futureMs = DateTimeOffset.UtcNow.AddMinutes(6).ToUnixTimeMilliseconds();
        var future = "{\"type\":\"Issue\",\"webhookTimestamp\":" + futureMs + ",\"data\":{}}";

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ExternalWebhookProviderService.ExtractMetadata(
                "linear", request, valid).Success, Is.True);
            var stale = ExternalWebhookProviderService.ExtractMetadata(
                "linear", request, future);
            Assert.That(stale.Success, Is.False);
            Assert.That(stale.AuthenticationFailure, Is.True);
        }
    }

    [Test]
    public void ValidateConfiguration_RejeitaOperadoresVaziosEConflitoDeTemplate()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ExternalWebhookProviderService.ValidateConfiguration(
                "linear", null, null,
                new Dictionary<string, AutomationHookFilterRule>
                {
                    ["action"] = new(),
                }), Is.Not.Null);
            Assert.That(ExternalWebhookProviderService.ValidateConfiguration(
                "linear", "linear.issue.default", "{{data.title}}", null), Is.Not.Null);
            Assert.That(ExternalWebhookProviderService.ValidateConfiguration(
                "github", "linear.issue.default", null, null), Is.Not.Null);
            Assert.That(ExternalWebhookProviderService.ValidateConfiguration(
                "linear", "linear.issue.v1", null, null), Is.Null);
            Assert.That(ExternalWebhookProviderService.ValidateConfiguration(
                "linear", "linear.issue.v2", null, null), Is.Not.Null);
        }
    }
}
