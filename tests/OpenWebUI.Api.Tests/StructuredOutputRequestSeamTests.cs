using System.Text.Json;
using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Api.Tests;

[TestFixture]
public sealed class StructuredOutputRequestSeamTests
{
    [Test]
    public void Desserializacao_NaoLigaCamposInternosDeStructuredOutput()
    {
        const string json = """
            {
              "model":"fake:1",
              "messages":[{"role":"user","content":"oi"}],
              "structuredOutputSchemaJson":"{\"type\":\"object\"}",
              "structuredOutputSchemaMode":"strict",
              "structuredOutputExecutionMode":"provider-native-json-schema"
            }
            """;

        var request = JsonSerializer.Deserialize<ChatCompletionRequest>(json);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request, Is.Not.Null);
            Assert.That(request!.StructuredOutputSchemaJson, Is.Null);
            Assert.That(request.StructuredOutputSchemaMode, Is.Null);
            Assert.That(request.StructuredOutputExecutionMode, Is.Null);
        }
    }

    [Test]
    public void Serializacao_NaoPersisteCamposInternosDeStructuredOutput()
    {
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")],
            StructuredOutputSchemaJson: """{"type":"object"}""",
            StructuredOutputSchemaMode: "strict",
            StructuredOutputExecutionMode: StructuredOutputMode.ProviderNativeJsonSchema);

        var json = JsonSerializer.Serialize(request);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(json, Does.Not.Contain("structuredOutputSchemaJson"));
            Assert.That(json, Does.Not.Contain("structuredOutputSchemaMode"));
            Assert.That(json, Does.Not.Contain("structuredOutputExecutionMode"));
            Assert.That(json, Does.Not.Contain("\"type\":\"object\""));
        }
    }

    [Test]
    public void WithCopy_PreservaCamposInternosEmMemoria()
    {
        var original = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")],
            StructuredOutputSchemaJson: """{"type":"object"}""",
            StructuredOutputSchemaMode: "strict",
            StructuredOutputExecutionMode: StructuredOutputMode.ProviderNativeJsonSchema);

        var copy = original with { Model = "fake:2" };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(copy.StructuredOutputSchemaJson, Is.EqualTo(original.StructuredOutputSchemaJson));
            Assert.That(copy.StructuredOutputSchemaMode, Is.EqualTo("strict"));
            Assert.That(copy.StructuredOutputExecutionMode,
                Is.EqualTo(StructuredOutputMode.ProviderNativeJsonSchema));
        }
    }
}
