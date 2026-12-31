using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

[TestFixture]
public sealed class StructuredOutputNegotiationPolicyTests
{
    private const string SchemaCompativelOpenAi = """
        {"type":"object","properties":{"summary":{"type":"string"}},"required":["summary"],"additionalProperties":false}
        """;

    [Test]
    public void OpenAi_SchemaCompativel_UsaJsonSchemaNativo()
    {
        var decision = StructuredOutputNegotiationPolicy.Negotiate(
            SchemaCompativelOpenAi, ProviderTypes.OpenAi,
            StructuredOutputMode.ProviderNativeJsonSchema, "catalog");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ExecutionMode, Is.EqualTo(StructuredOutputMode.ProviderNativeJsonSchema));
            Assert.That(decision.ProviderMode, Is.EqualTo("provider_native_json_schema"));
            Assert.That(decision.Reason, Is.EqualTo("compatible"));
            Assert.That(decision.CapabilitySource, Is.EqualTo("catalog"));
        }
    }

    [Test]
    public void OpenAi_ObjetoSemFechamentoEstrito_DegradaParaJsonObject()
    {
        var decision = StructuredOutputNegotiationPolicy.Negotiate(
            """{"type":"object","properties":{"summary":{"type":"string"}},"required":["summary"]}""",
            ProviderTypes.OpenAi,
            StructuredOutputMode.ProviderNativeJsonSchema, "catalog");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ExecutionMode, Is.EqualTo(StructuredOutputMode.ProviderNativeJsonObject));
            Assert.That(decision.ProviderMode, Is.EqualTo("provider_native_json_object"));
            Assert.That(decision.Reason, Is.EqualTo("schema_feature_unsupported"));
        }
    }

    [Test]
    public void Anthropic_SchemaIncompativel_CaiParaValidacaoLocal()
    {
        var decision = StructuredOutputNegotiationPolicy.Negotiate(
            """{"type":"object","properties":{"summary":{"type":"string"}},"required":["summary"]}""",
            ProviderTypes.Anthropic,
            StructuredOutputMode.ProviderNativeJsonSchema, "catalog");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ExecutionMode, Is.Null);
            Assert.That(decision.ProviderMode, Is.EqualTo("local_fallback"));
            Assert.That(decision.Reason, Is.EqualTo("schema_feature_unsupported"));
        }
    }

    [Test]
    public void OpenAi_OneOf_DegradaSemReescreverSchema()
    {
        var decision = StructuredOutputNegotiationPolicy.Negotiate(
            """{"type":"object","properties":{"value":{"oneOf":[{"type":"string"},{"type":"number"}]}},"required":["value"],"additionalProperties":false}""",
            ProviderTypes.OpenAi,
            StructuredOutputMode.ProviderNativeJsonSchema, "catalog");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ExecutionMode, Is.EqualTo(StructuredOutputMode.ProviderNativeJsonObject));
            Assert.That(decision.Reason, Is.EqualTo("schema_feature_unsupported"));
        }
    }

    [Test]
    public void Gemini_AdditionalProperties_DegradaPorqueProviderIgnoraKeyword()
    {
        var decision = StructuredOutputNegotiationPolicy.Negotiate(
            SchemaCompativelOpenAi,
            ProviderTypes.Google,
            StructuredOutputMode.ProviderNativeJsonSchema, "catalog");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ExecutionMode, Is.EqualTo(StructuredOutputMode.ProviderNativeJsonObject));
            Assert.That(decision.ProviderMode, Is.EqualTo("provider_native_json_object"));
            Assert.That(decision.Reason, Is.EqualTo("schema_feature_unsupported"));
        }
    }

    [Test]
    public void Ollama_SchemaConservador_UsaSchemaNativo()
    {
        var decision = StructuredOutputNegotiationPolicy.Negotiate(
            SchemaCompativelOpenAi,
            ProviderTypes.Ollama,
            StructuredOutputMode.ProviderNativeJsonSchema, "catalog");

        Assert.That(decision.ExecutionMode, Is.EqualTo(StructuredOutputMode.ProviderNativeJsonSchema));
    }

    [Test]
    public void OpenAi_CapabilityObject_UsaMesmoQuandoSchemaIncompativel()
    {
        var decision = StructuredOutputNegotiationPolicy.Negotiate(
            """{"type":"object","properties":{"value":{"nullable":true,"type":"string"}}}""",
            ProviderTypes.OpenAi,
            StructuredOutputMode.ProviderNativeJsonObject, "override");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ExecutionMode, Is.EqualTo(StructuredOutputMode.ProviderNativeJsonObject));
            Assert.That(decision.Reason, Is.EqualTo("compatible"));
            Assert.That(decision.CapabilitySource, Is.EqualTo("override"));
        }
    }

    [Test]
    public void Anthropic_CapabilityObject_CaiParaLocalPorqueNaoHaJsonObjectMode()
    {
        var decision = StructuredOutputNegotiationPolicy.Negotiate(
            SchemaCompativelOpenAi,
            ProviderTypes.Anthropic,
            StructuredOutputMode.ProviderNativeJsonObject, "override");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ExecutionMode, Is.Null);
            Assert.That(decision.ProviderMode, Is.EqualTo("local_fallback"));
            Assert.That(decision.Reason, Is.EqualTo("provider_transport_unsupported"));
        }
    }

    [Test]
    public void OpenAi_FilhoNaoObjeto_DegradaSemExcecao()
    {
        var decision = StructuredOutputNegotiationPolicy.Negotiate(
            """{"type":"object","properties":{"value":true},"required":["value"],"additionalProperties":false}""",
            ProviderTypes.OpenAi,
            StructuredOutputMode.ProviderNativeJsonSchema, "catalog");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ExecutionMode, Is.EqualTo(StructuredOutputMode.ProviderNativeJsonObject));
            Assert.That(decision.Reason, Is.EqualTo("schema_feature_unsupported"));
        }
    }

    [Test]
    public void OpenAi_AdditionalPropertiesTrue_DegradaPorqueProviderExigeObjetoFechado()
    {
        var decision = StructuredOutputNegotiationPolicy.Negotiate(
            """{"type":"object","properties":{"summary":{"type":"string"}},"required":["summary"],"additionalProperties":true}""",
            ProviderTypes.OpenAi,
            StructuredOutputMode.ProviderNativeJsonSchema, "catalog");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ExecutionMode, Is.EqualTo(StructuredOutputMode.ProviderNativeJsonObject));
            Assert.That(decision.Reason, Is.EqualTo("schema_feature_unsupported"));
        }
    }

    [Test]
    public void OpenAi_PropriedadeForaDeRequired_DegradaPorqueStrictExigeTudoObrigatorio()
    {
        var decision = StructuredOutputNegotiationPolicy.Negotiate(
            """{"type":"object","properties":{"summary":{"type":"string"},"extra":{"type":"string"}},"required":["summary"],"additionalProperties":false}""",
            ProviderTypes.OpenAi,
            StructuredOutputMode.ProviderNativeJsonSchema, "catalog");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ExecutionMode, Is.EqualTo(StructuredOutputMode.ProviderNativeJsonObject));
            Assert.That(decision.Reason, Is.EqualTo("schema_feature_unsupported"));
        }
    }

    [Test]
    public void Anthropic_AnyOfComKeywordsEstruturais_CaiParaValidacaoLocal()
    {
        var decision = StructuredOutputNegotiationPolicy.Negotiate(
            """{"type":"object","properties":{"value":{"type":"string"}},"required":["value"],"additionalProperties":false,"anyOf":[{"type":"object"}]}""",
            ProviderTypes.Anthropic,
            StructuredOutputMode.ProviderNativeJsonSchema, "catalog");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ExecutionMode, Is.Null);
            Assert.That(decision.ProviderMode, Is.EqualTo("local_fallback"));
            Assert.That(decision.Reason, Is.EqualTo("schema_feature_unsupported"));
        }
    }

    /// <summary>Covers branch recursiva extraída: alternativa de anyOf
    /// com filho incompatível degrada para validação local.</summary>
    [Test]
    public void OpenAi_AnyOfComFilhoIncompativel_DegradaPorRecursao()
    {
        var decision = StructuredOutputNegotiationPolicy.Negotiate(
            """{"type":"object","properties":{"summary":{"type":"string"}},"required":["summary"],"additionalProperties":false,"anyOf":[{"oneOf":[{"type":"string"}]}]}""",
            ProviderTypes.OpenAi,
            StructuredOutputMode.ProviderNativeJsonSchema, "catalog");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Reason, Is.EqualTo("schema_feature_unsupported"));
            Assert.That(decision.ExecutionMode, Is.Not.EqualTo(StructuredOutputMode.ProviderNativeJsonSchema));
        }
    }
    [Test]
    public void SchemaNaoObjetoNaRaiz_NaoUsaSchemaNativo()
    {
        var decision = StructuredOutputNegotiationPolicy.Negotiate(
            """{"type":"array","items":{"type":"string"}}""",
            ProviderTypes.OpenAi,
            StructuredOutputMode.ProviderNativeJsonSchema, "catalog");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ExecutionMode, Is.EqualTo(StructuredOutputMode.ProviderNativeJsonObject));
            Assert.That(decision.Reason, Is.EqualTo("non_object_root"));
        }
    }

    [Test]
    public void ItemsEmTupla_DegradaPorqueTupleValidationEstaForaDoSubconjunto()
    {
        var decision = StructuredOutputNegotiationPolicy.Negotiate(
            """{"type":"object","properties":{"pair":{"type":"array","items":[{"type":"string"},{"type":"number"}]}},"required":["pair"],"additionalProperties":false}""",
            ProviderTypes.OpenAi,
            StructuredOutputMode.ProviderNativeJsonSchema, "catalog");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ExecutionMode, Is.EqualTo(StructuredOutputMode.ProviderNativeJsonObject));
            Assert.That(decision.Reason, Is.EqualTo("schema_feature_unsupported"));
        }
    }

    [Test]
    public void SchemaInvalido_CaiParaLocalSemExceção()
    {
        var decision = StructuredOutputNegotiationPolicy.Negotiate(
            "{inválido",
            ProviderTypes.OpenAi,
            StructuredOutputMode.ProviderNativeJsonSchema, "catalog");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ExecutionMode, Is.Null);
            Assert.That(decision.ProviderMode, Is.EqualTo("local_fallback"));
            Assert.That(decision.Reason, Is.EqualTo("invalid_schema"));
        }
    }

    [Test]
    public void CapabilityAusente_CaiParaLocal()
    {
        var decision = StructuredOutputNegotiationPolicy.Negotiate(
            SchemaCompativelOpenAi,
            ProviderTypes.OpenAi,
            StructuredOutputMode.Unsupported, "unknown");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ExecutionMode, Is.Null);
            Assert.That(decision.ProviderMode, Is.EqualTo("local_fallback"));
            Assert.That(decision.Reason, Is.EqualTo("unsupported_capability"));
        }
    }
}
