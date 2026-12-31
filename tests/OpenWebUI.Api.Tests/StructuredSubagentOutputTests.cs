using System.Text;
using System.Text.Json;
using NUnit.Framework;
using OpenWebUI.Domain;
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

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.True, result.Error);
            Assert.That(result.CanonicalJson, Does.Contain("\"summary\":\"ok\""));
            Assert.That(result.Output.HasValue, Is.True);
        }
    }

    // RF-003: a resposta final precisa ser somente JSON — Markdown/prosa não
    // é aceita nem mesmo quando contém JSON embutido.
    [TestCase("```json\n{\"summary\":\"ok\",\"files\":[]}\n```")]
    [TestCase("Aqui está: {\"summary\":\"ok\",\"files\":[]}")]
    [TestCase("not json")]
    public void Validate_ComMarkdownOuProsa_RetornaInvalido(string content)
    {
        var result = StructuredOutput.Validate(content, ObjectSchema);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.Error, Does.Contain("JSON"));
        }
    }

    // RF-003/AC-04: required ausente é erro objetivo com path da propriedade.
    [Test]
    public void Validate_RequiredAusente_RetornaErroObjetivo()
    {
        var result = StructuredOutput.Validate(
            """{"files":[]}""", ObjectSchema);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.Error, Does.Contain("summary"));
            Assert.That(result.Error, Does.Contain("required"));
        }
    }

    // RF-003: additionalProperties=false rejeita chaves desconhecidas.
    [Test]
    public void Validate_AdditionalPropertiesFalse_RejeitaChaveExtra()
    {
        var result = StructuredOutput.Validate(
            """{"summary":"ok","files":[],"extra":1}""", ObjectSchema);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.Error, Does.Contain("extra"));
        }
    }

    /// <summary>Covers branch recursiva extraída: additionalProperties
    /// como schema objeto valida o valor de cada chave extra.</summary>
    [Test]
    public void Validate_AdditionalPropertiesSchemaObjeto_ValidaValorExtra()
    {
        const string schema = """
            {
              "type": "object",
              "properties": { "summary": { "type": "string" } },
              "additionalProperties": { "type": "string" }
            }
            """;

        var valido = StructuredOutput.Validate(
            """{"summary":"ok","extra":"texto"}""", schema);
        var invalido = StructuredOutput.Validate(
            """{"summary":"ok","extra":42}""", schema);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(valido.IsValid, Is.True, valido.Error);
            Assert.That(invalido.IsValid, Is.False);
            Assert.That(invalido.Error, Does.Contain("extra"));
        }
    }
    // RF-003: items/enum são validados recursivamente.
    [Test]
    public void Validate_ItemEEnumInvalidos_RetornamErro()
    {
        var badItem = StructuredOutput.Validate(
            """{"summary":"ok","files":["a",2]}""", ObjectSchema);
        var badEnum = StructuredOutput.Validate(
            """{"summary":"ok","files":[],"risk":"fatal"}""", ObjectSchema);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(badItem.IsValid, Is.False);
            Assert.That(badItem.Error, Does.Contain("files[1]"));
            Assert.That(badEnum.IsValid, Is.False);
            Assert.That(badEnum.Error, Does.Contain("risk"));
        }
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
        using (Assert.EnterMultipleScope())
        {
            Assert.That(StructuredOutput.Validate(
                """{"value":null,"kind":"a"}""", schema).IsValid, Is.True);
            Assert.That(StructuredOutput.Validate(
                """{"value":true,"kind":"a"}""", schema).IsValid, Is.False);
            Assert.That(StructuredOutput.Validate(
                """{"value":"x","kind":"c"}""", schema).IsValid, Is.False);
        }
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

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ok, Is.False);
            Assert.That(contract, Is.Null);
            Assert.That(error, Does.Contain("minLength"));
            Assert.That(error, Does.Contain("subconjunto"));
        }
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

        using (Assert.EnterMultipleScope())
        {
            Assert.That(StructuredOutput.TryReadContract(
                invalid, out _, out var error1), Is.False);
            Assert.That(error1, Does.Contain("schema_mode"));
            Assert.That(StructuredOutput.TryReadContract(
                withoutSchema, out _, out var error2), Is.False);
            Assert.That(error2, Does.Contain("output_schema"));
        }
    }

    // RF-002: o contrato anexado ao prompt exige JSON puro e inclui o schema.
    [Test]
    public void PromptContract_ExigeJsonPuroEIncluiSchema()
    {
        var prompt = StructuredOutput.BuildPromptContract(ObjectSchema);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(prompt, Does.Contain("only JSON"));
            Assert.That(prompt, Does.Contain("no Markdown"));
            Assert.That(prompt, Does.Contain("\"required\""));
        }
    }
    [Test]
    public void TryReadContract_SubsetInvalidoEmCadaKeyword_RetornaErro()
    {
        string[] invalidSchemas =
        [
            """{"type":"weird"}""",
            """{"type":[]}""",
            """{"type":[1]}""",
            """{"type":["string","weird"]}""",
            """{"type":"string","nullable":"yes"}""",
            """{"type":"object","required":"name"}""",
            """{"type":"object","required":[1]}""",
            """{"enum":{}}""",
            """{"enum":[]}""",
            """{"type":"object","properties":[]}""",
            """{"type":"object","properties":{"name":true}}""",
            """{"type":"array","items":true}""",
            """{"type":"object","additionalProperties":42}""",
            """{"type":"object","additionalProperties":{"type":"weird"}}""",
            """{"anyOf":{}}""",
            """{"anyOf":[]}""",
            """{"anyOf":[true]}""",
            """{"oneOf":{}}""",
        ];

        foreach (var schema in invalidSchemas)
        {
            using var doc = JsonDocument.Parse("{\"output_schema\":" + schema + "}");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(StructuredOutput.TryReadContract(doc.RootElement, out _, out var error),
                            Is.False, schema);
                Assert.That(error, Is.Not.Null.And.Not.Empty, schema);
            }
        }
    }


    // Covers SPEC-20261225-run-structured-output RF-002/AC-02: schemas
    // oversized são rejeitados antes de qualquer efeito colateral.
    [Test]
    public void TryReadContract_SchemaAcimaDoLimite_RetornaErroSeguro()
    {
        var oversized = "{\"type\":\"object\",\"description\":\""
            + new string('x', 17_000) + "\"}";
        using var doc = JsonDocument.Parse(
            "{\"output_schema\":" + oversized + "}");

        var isValid = StructuredOutput.TryReadContract(
            doc.RootElement, out _, out var error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(isValid, Is.False);
            Assert.That(error, Does.Contain("16_384"));
            Assert.That(error, Does.Not.Contain(new string('x', 100)));
        }
    }

    // Covers SPEC-20261225-run-structured-output RF-002: profundidade
    // excessiva é rejeitada sem recursão/remota.
    [Test]
    public void TryReadContract_ProfundidadeExcessiva_RetornaErroSeguro()
    {
        var schema = new StringBuilder("{\"type\":\"object\",\"additionalProperties\":");
        for (var depth = 0; depth < 33; depth++)
        {
            schema.Append("{\"type\":\"object\",\"additionalProperties\":");
        }
        schema.Append("true");
        for (var depth = 0; depth < 33; depth++)
        {
            schema.Append('}');
        }
        schema.Append('}');
        using var doc = JsonDocument.Parse(
            "{\"output_schema\":" + schema + "}");

        var isValid = StructuredOutput.TryReadContract(
            doc.RootElement, out _, out var error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(isValid, Is.False);
            Assert.That(error, Does.Contain("profundidade"));
        }
    }

    [Test]
    public void TryReadContract_FormasValidasDoSubset_SaoAceitas()
    {
        string[] validSchemas =
        [
            """{"type":["string","null"]}""",
            """{"type":"object","additionalProperties":true}""",
            """{"type":"object","additionalProperties":{"type":"integer"}}""",
            """{"anyOf":[{"type":"string"},{"type":"integer"}]}""",
            """{"oneOf":[{"type":"string"},{"type":"integer"}]}""",
        ];

        foreach (var schema in validSchemas)
        {
            using var doc = JsonDocument.Parse("{\"output_schema\":" + schema + "}");
            Assert.That(StructuredOutput.TryReadContract(doc.RootElement, out _, out var error),
                Is.True, schema + " — " + error);
        }
    }

    [Test]
    public void TryReadContract_SchemaRootOuModeNaoString_RetornaErro()
    {
        using var schemaRoot = JsonDocument.Parse("""{"output_schema":true}""");
        using var mode = JsonDocument.Parse("""{"output_schema":{"type":"object"},"schema_mode":1}""");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(StructuredOutput.TryReadContract(schemaRoot.RootElement, out _, out var error1), Is.False);
            Assert.That(error1, Does.Contain("objeto JSON Schema"));
            Assert.That(StructuredOutput.TryReadContract(mode.RootElement, out _, out var error2), Is.False);
            Assert.That(error2, Does.Contain("schema_mode"));
        }
    }

    [Test]
    public void Validate_TiposPrimitivosEAceitosCompostos_SeguemSchema()
    {
        const string schema = """
            {
              "type": "object",
              "properties": {
                "obj": { "type": "object" },
                "arr": { "type": "array" },
                "str": { "type": "string" },
                "num": { "type": "number" },
                "int": { "type": "integer" },
                "bool": { "type": "boolean" },
                "nul": { "type": "null" },
                "either": { "type": ["string", "integer"] }
              }
            }
            """;
        var valid = StructuredOutput.Validate(
            """{"obj":{},"arr":[],"str":"x","num":1.5,"int":2.0,"bool":false,"nul":null,"either":"x"}""",
            schema);
        var invalid = StructuredOutput.Validate(
            """{"obj":[],"arr":{},"str":1,"num":"x","int":2.5,"bool":"x","nul":0,"either":true}""",
            schema);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid.IsValid, Is.True, valid.Error);
            Assert.That(invalid.IsValid, Is.False);
            Assert.That(invalid.Error, Does.Contain("int"));
        }
    }

    [Test]
    public void Validate_AdditionalPropertiesObject_ValidaExtrasEPulaDeclaradas()
    {
        const string schema = """
            {
              "type": "object",
              "properties": { "known": { "type": "string" } },
              "additionalProperties": { "type": "integer" }
            }
            """;
        var valid = StructuredOutput.Validate("""{"known":"x","extra":2}""", schema);
        var invalid = StructuredOutput.Validate("""{"known":"x","extra":"bad"}""", schema);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid.IsValid, Is.True, valid.Error);
            Assert.That(invalid.IsValid, Is.False);
            Assert.That(invalid.Error, Does.Contain("extra"));
        }
    }

    [Test]
    public void Validate_EnumProfundoComparaObjetosArraysENumeros()
    {
        const string schema = """
            {
              "enum": [
                { "a": [1, "x", true], "b": 2.0 },
                "fallback"
              ]
            }
            """;
        var valid = StructuredOutput.Validate(
            """{"b":2.00,"a":[1,"x",true]}""", schema);
        var wrongShape = StructuredOutput.Validate(
            """{"b":2.00,"a":[1,"x"]}""", schema);
        var fallback = StructuredOutputValidateFallback(schema);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid.IsValid, Is.True, valid.Error);
            Assert.That(wrongShape.IsValid, Is.False);
            Assert.That(fallback, Is.True);
        }

        static bool StructuredOutputValidateFallback(string schema) =>
            StructuredOutput.Validate("\"fallback\"", schema).IsValid;
    }

    /// <summary>Valor que não satisfaz nenhum subschema de anyOf gera erro
    /// objetivo com o nome da composição — cobre a cardinalidade zero do
    /// helper extraído (S3776 slice).</summary>
    [Test]
    public void Validate_AnyOfSemMatches_ErroObjetivo()
    {
        const string schema = """
            {
              "anyOf": [
                { "type": "string" },
                { "type": "integer" }
              ]
            }
            """;
        var result = StructuredOutput.Validate("true", schema);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.Error, Does.Contain("anyOf"));
        }
    }

    [Test]
    public void Validate_OneOfComMultiplosMatches_Erro()
    {
        const string schema = """
            {
              "oneOf": [
                { "type": "string" },
                { "type": "string" }
              ]
            }
            """;
        var result = StructuredOutput.Validate("\"x\"", schema);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.Error, Does.Contain("oneOf"));
        }
    }

    [Test]
    public void Validate_OutputVazio_RetornaJsonAusente()
    {
        var result = StructuredOutput.Validate(null, ObjectSchema);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.Error, Does.Contain("output vazio"));
        }
    }

    [Test]
    public void ReadContract_MetaCorrompidoOuInvalido_RetornaNull()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(StructuredOutput.ReadContract("not-json"), Is.Null);
            Assert.That(StructuredOutput.ReadContract("[]"), Is.Null);
            Assert.That(StructuredOutput.ReadContract("""{"structuredOutput":{"schema":{}}}"""), Is.Null);
        }
    }

    [Test]
    public void AttachRetryRunId_SemContratoOuMetaCorrompido_NaoAlteraRun()
    {
        var semContrato = new ChatRun { MetaJson = """{"outra":1}""" };
        StructuredOutput.AttachRetryRunId(semContrato, "retry");
        Assert.That(semContrato.MetaJson, Does.Not.Contain("retryRunId"));

        var corrompido = new ChatRun { MetaJson = "not-json" };
        StructuredOutput.AttachContract(corrompido,
            new StructuredOutputContract(ObjectSchema, StructuredOutput.Permissive, 0, null, null));
        Assert.That(corrompido.MetaJson, Does.Contain("schema"));
    }

    [Test]
    public void Validate_NullableNullEDescricaoDeTipos_SeguemSchema()
    {
        var nullable = StructuredOutput.Validate("null",
            """{"type":"string","nullable":true}""");
        var nullInvalido = StructuredOutput.Validate("null",
            """{"type":"string"}""");
        var booleanoInvalido = StructuredOutput.Validate("false",
            """{"type":"string"}""");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(nullable.IsValid, Is.True, nullable.Error);
            Assert.That(nullInvalido.Error, Does.Contain("null"));
            Assert.That(booleanoInvalido.Error, Does.Contain("boolean"));
        }
    }

    [Test]
    public void Validate_EnumNumeroGrandeEObjetosComContagemDiferente_ComparamCorretamente()
    {
        var numero = StructuredOutput.Validate("1e999",
            """{"enum":[1e999]}""");
        var objeto = StructuredOutput.Validate("""{"a":1,"b":2}""",
            """{"enum":[{"a":1}]}""");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(numero.IsValid, Is.True, numero.Error);
            Assert.That(objeto.IsValid, Is.False);
        }
    }

    [Test]
    public void BuildCorrectionPrompt_OutputLongoTruncaEmDoisMil()
    {
        var prompt = StructuredOutput.BuildCorrectionPrompt(
            ObjectSchema, "erro", new string('x', 2_100));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(prompt, Does.Contain("…"));
            Assert.That(prompt, Has.Length.LessThan(4_000));
        }
    }


    // Covers SPEC-20261225-run-structured-output RF-001: modo sem schema é
    // rejeitado antes de mutação com diagnóstico interno estrutural seguro.
    [Test]
    public void TryReadRunContract_ModoSemSchema_RetornaErroSeguro()
    {
        var isValid = StructuredOutput.TryReadRunContract(
            null, "strict", out var contract, out var error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isValid, Is.False);
            Assert.That(contract, Is.Null);
            Assert.That(error, Does.Contain("schema_mode"));
            Assert.That(error, Does.Not.Contain("strict"));
        }
    }

    // Covers SPEC-20261225-run-structured-output RF-001: o modo direto da
    // run aceita somente permissive/strict.
    [Test]
    public void TryReadRunContract_ModoInvalido_RetornaErroSeguro()
    {
        using var doc = JsonDocument.Parse("{}");
        var isValid = StructuredOutput.TryReadRunContract(
            doc.RootElement, "exact", out var contract, out var error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isValid, Is.False);
            Assert.That(contract, Is.Null);
            Assert.That(error, Does.Contain("permissive"));
            Assert.That(error, Does.Contain("strict"));
            Assert.That(error, Does.Not.Contain("exact"));
        }
    }

    // Covers SPEC-20261225-run-structured-output RF-002/RF-006: diagnostics
    // permanecem bounded mesmo com paths estruturais muito longos.
    [Test]
    public void Validate_PathMuitoLongo_ErroPermaneceBounded()
    {
        var longName = new string('p', 2_000);
        var schema = """{"type":"object","properties":{"LONG":{"type":"string"}},"required":["LONG"]}"""
            .Replace("LONG", longName, StringComparison.Ordinal);
        var result = StructuredOutput.Validate("{}", schema);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.Error, Is.Not.Null);
            Assert.That(result.Error!, Has.Length.LessThanOrEqualTo(1_001));
        }
    }

    // Covers SPEC-20261225-run-structured-output RF-002/AC-09: erro de parse
    // é posicional/estrutural e não copia fragmentos do output sensível.
    [Test]
    public void Validate_JsonInvalido_ErroPosicionalNaoExpoeConteudo()
    {
        var result = StructuredOutput.Validate(
            "segredo-invalido", ObjectSchema);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsValid, Is.False);
            Assert.That(result.Error, Does.Contain("output não é JSON válido"));
            Assert.That(result.Error, Does.Contain("linha"));
            Assert.That(result.Error, Does.Contain("byte"));
            Assert.That(result.Error, Does.Not.Contain("segredo"));
            Assert.That(result.Error, Does.Not.Contain("'"));
        }
    }


}
