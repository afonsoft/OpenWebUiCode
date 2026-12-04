using System.Text.Json;
using NUnit.Framework;
using OpenWebUI.Infrastructure.ChatTools;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261204-structured-subagent-output: parser/validator local do
/// subconjunto JSON Schema usado pelo contrato de subagentes.
/// </summary>
[TestFixture]
public class StructuredSubagentOutputTests
{
    private const string ObjectSchema = """
        {
          "type": "object",
          "properties": {
            "summary": { "type": "string" },
            "files": {
              "type": "array",
              "items": { "type": "string" }
            },
            "risk": { "enum": ["low", "medium", "high"] }
          },
          "required": ["summary", "files"],
          "additionalProperties": false
        }
        """;

    // RF-003/AC-01: JSON puro compatível valida e produz saída canônica.
    [Test]
    public void Validate_JsonPuroCompativel_RetornaValido()
    {
        var result = StructuredOutput.Validate(
            """{"summary":"ok","files":["a.cs"],"risk":"low"}""",
            ObjectSchema);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsValid, Is.True, result.Error);
            Assert.That(result.CanonicalJson, Does.Contain("\"summary\":\"ok\""));
            Assert.That(result.Output.HasValue, Is.True);
        });
    }

    // RF-003: a resposta final precisa ser somente JSON — Markdown/prosa não
    // é aceita nem mesmo quando contém JSON embutido.
    [TestCase("```json\n{\"summary\":\"ok\",\"files\":[]}\n```")]
    [TestCase("Aqui está: {\"summary\":\"ok\",\"files\":[]}")]
    [TestCase("not json")]
    public void Validate_ComMarkdownOuProsa_RetornaInvalido(string content)
    {
        var result = StructuredOutput.Validate(content, ObjectSchema);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.Error, Does.Contain("JSON"));
        });
    }

    // RF-003/AC-04: required ausente é erro objetivo com path da propriedade.
    [Test]
    public void Validate_RequiredAusente_RetornaErroObjetivo()
    {
        var result = StructuredOutput.Validate(
            """{"files":[]}""", ObjectSchema);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.Error, Does.Contain("summary"));
            Assert.That(result.Error, Does.Contain("required"));
        });
    }

    // RF-003: additionalProperties=false rejeita chaves desconhecidas.
    [Test]
    public void Validate_AdditionalPropertiesFalse_RejeitaChaveExtra()
    {
        var result = StructuredOutput.Validate(
            """{"summary":"ok","files":[],"extra":1}""", ObjectSchema);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.Error, Does.Contain("extra"));
        });
    }

    // RF-003: items/enum são validados recursivamente.
    [Test]
    public void Validate_ItemEEnumInvalidos_RetornamErro()
    {
        var badItem = StructuredOutput.Validate(
            """{"summary":"ok","files":["a",2]}""", ObjectSchema);
        var badEnum = StructuredOutput.Validate(
            """{"summary":"ok","files":[],"risk":"fatal"}""", ObjectSchema);

        Assert.Multiple(() =>
        {
            Assert.That(badItem.IsValid, Is.False);
            Assert.That(badItem.Error, Does.Contain("files[1]"));
            Assert.That(badEnum.IsValid, Is.False);
            Assert.That(badEnum.Error, Does.Contain("risk"));
        });
    }

    // RF-003: nullable e composições anyOf/oneOf fazem parte do subset.
    [Test]
    public void Validate_NullableAnyOfOneOf_SeguemOSubconjunto()
    {
        const string schema = """
            {
              "type": "object",
              "properties": {
                "value": {
                  "nullable": true,
                  "anyOf": [
                    { "type": "string" },
                    { "type": "integer" }
                  ]
                },
                "kind": {
                  "oneOf": [
                    { "enum": ["a"] },
                    { "enum": ["b"] }
                  ]
                }
              },
              "required": ["value", "kind"]
            }
            """;

        Assert.That(StructuredOutput.Validate(
            """{"value":null,"kind":"a"}""", schema).IsValid, Is.True);
        Assert.That(StructuredOutput.Validate(
            """{"value":true,"kind":"a"}""", schema).IsValid, Is.False);
        Assert.That(StructuredOutput.Validate(
            """{"value":"x","kind":"c"}""", schema).IsValid, Is.False);
    }

    // RF-001/AC-05: keyword fora do subset é rejeitada antes da delegação.
    [Test]
    public void TryReadContract_SchemaForaDoSubset_RetornaErroAntesDaRun()
    {
        var args = JsonDocument.Parse("""
            {
              "output_schema": {
                "type": "string",
                "minLength": 3
              }
            }
            """).RootElement;

        var ok = StructuredOutput.TryReadContract(args, out var contract, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(ok, Is.False);
            Assert.That(contract, Is.Null);
            Assert.That(error, Does.Contain("minLength"));
            Assert.That(error, Does.Contain("subconjunto"));
        });
    }

    // RF-001: schema_mode inválido ou sem schema nunca é ignorado.
    [Test]
    public void TryReadContract_SchemaModeInvalido_RetornaErro()
    {
        var invalid = JsonDocument.Parse("""
            {"output_schema":{"type":"object"},"schema_mode":"loose"}
            """).RootElement;
        var withoutSchema = JsonDocument.Parse("""
            {"schema_mode":"strict"}
            """).RootElement;

        Assert.Multiple(() =>
        {
            Assert.That(StructuredOutput.TryReadContract(
                invalid, out _, out var error1), Is.False);
            Assert.That(error1, Does.Contain("schema_mode"));
            Assert.That(StructuredOutput.TryReadContract(
                withoutSchema, out _, out var error2), Is.False);
            Assert.That(error2, Does.Contain("output_schema"));
        });
    }

    // RF-002: o contrato anexado ao prompt exige JSON puro e inclui o schema.
    [Test]
    public void PromptContract_ExigeJsonPuroEIncluiSchema()
    {
        var prompt = StructuredOutput.BuildPromptContract(ObjectSchema);

        Assert.Multiple(() =>
        {
            Assert.That(prompt, Does.Contain("only JSON"));
            Assert.That(prompt, Does.Contain("no Markdown"));
            Assert.That(prompt, Does.Contain("\"required\""));
        });
    }
}
