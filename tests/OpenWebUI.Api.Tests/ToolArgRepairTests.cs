using NUnit.Framework;
using OpenWebUI.Infrastructure.ChatTools;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261123-tool-arg-repair: reparo determinístico de
/// function.arguments — JSON truncado, vírgula sobrando, fence de
/// markdown e required ausente com default no schema.
/// </summary>
[TestFixture]
public sealed class ToolArgRepairTests
{
    [Test]
    public void JsonValido_NaoRepara()
    {
        var original = """{"path":"/tmp/a.txt","n":42}""";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolArgRepair.TryRepair(original, out var repaired), Is.False);
            Assert.That(repaired, Is.EqualTo(original));
        }
    }

    [Test]
    public void JsonTruncado_FechaEstruturas()
    {
        // Output cortado pelo limite de tokens do modelo.
        var broken = """{"path":"/tmp/a.txt","content":"abc""";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolArgRepair.TryRepair(broken, out var repaired), Is.True);
            Assert.That(repaired, Is.EqualTo("""{"path":"/tmp/a.txt","content":"abc"}"""));
        }
    }

    [Test]
    public void StringAberta_FechaAspasEEstrutura()
    {
        var broken = """{"content":"linha incompleta""";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolArgRepair.TryRepair(broken, out var repaired), Is.True);
            Assert.That(System.Text.Json.JsonDocument.Parse(repaired)
                .RootElement.GetProperty("content").GetString(),
                Is.EqualTo("linha incompleta"));
        }
    }

    [Test]
    public void VirgulaSobrando_Removida()
    {
        var broken = """{"a":1,"b":[1,2,],}""";
        Assert.That(ToolArgRepair.TryRepair(broken, out var repaired), Is.True);
        var doc = System.Text.Json.JsonDocument.Parse(repaired);
        // Branch extraída: whitespace entre a vírgula e o closer também
        // caracteriza trailing comma.
        Assert.That(ToolArgRepair.TryRepair(
            """{"c":[1,2  ,  ]}""", out var spaced), Is.True);
        var docSpaced = System.Text.Json.JsonDocument.Parse(spaced);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(doc.RootElement.GetProperty("a").GetInt32(), Is.EqualTo(1));
            Assert.That(doc.RootElement.GetProperty("b").GetArrayLength(), Is.EqualTo(2));
            Assert.That(docSpaced.RootElement.GetProperty("c").GetArrayLength(), Is.EqualTo(2));
        }
    }

    [Test]
    public void FenceMarkdown_Removido()
    {
        var fenced = "```json\n{\"path\":\"/x\"}\n```";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolArgRepair.TryRepair(fenced, out var repaired), Is.True);
            Assert.That(repaired, Is.EqualTo("""{"path":"/x"}"""));
        }
    }

    [Test]
    public void Irrecuperavel_RetornaFalse()
    {
        Assert.That(ToolArgRepair.TryRepair("isto não é json {{{", out _), Is.False);
    }

    [Test]
    public void RequiredComDefault_Preenchido()
    {
        const string spec = """
            {"type":"object","required":["cmd"],"properties":{
              "cmd":{"type":"string","default":"ls"},
              "timeout":{"type":"number"}}}
            """;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                ToolArgRepair.ApplySchemaDefaults("{}", spec, out var result), Is.True);
            Assert.That(result, Does.Contain("\"cmd\":\"ls\""));
        }
    }

    [Test]
    public void RequiredSemDefault_FalhaSemInventarValor()
    {
        const string spec = """
            {"type":"object","required":["path"],"properties":{
              "path":{"type":"string"}}}
            """;
        Assert.That(ToolArgRepair.ApplySchemaDefaults("{}", spec, out _), Is.False);
    }

    [Test]
    public void SpecCompleto_EncontraParametersAninhado()
    {
        const string spec = """
            {"type":"function","function":{"name":"exec","parameters":{
              "type":"object","required":["cmd"],
              "properties":{"cmd":{"type":"string","default":"ls"}}}}}
            """;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                    ToolArgRepair.ApplySchemaDefaults("{}", spec, out var result), Is.True);
            Assert.That(result, Does.Contain("\"cmd\":\"ls\""));
        }
    }

    [Test]
    public void RequiredJaPresente_NaoSobrescreve()
    {
        const string spec = """
            {"type":"object","required":["cmd"],"properties":{
              "cmd":{"type":"string","default":"ls"}}}
            """;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolArgRepair.ApplySchemaDefaults(
                    """{"cmd":"pwd"}""", spec, out var result), Is.True);
            Assert.That(result, Does.Contain("\"cmd\":\"pwd\""));
        }
    }

    [Test]
    public void ArgumentosNulos_ViramObjetoVazioSemReparo()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolArgRepair.TryRepair(null, out var repaired), Is.False);
            Assert.That(repaired, Is.EqualTo("{}"));
            Assert.That(ToolArgRepair.TryRepair("   ", out var repaired2), Is.False);
            Assert.That(repaired2, Is.EqualTo("{}"));
        }
    }

    [Test]
    public void AcimaDoTamanhoMaximo_NaoRepara()
    {
        // JSON truncado gigante (>256KB) — não vale tentar reparar.
        var broken = "{\"content\":\"" + new string('x', 260 * 1024);
        Assert.That(ToolArgRepair.TryRepair(broken, out _), Is.False);
    }

    [Test]
    public void FenceSemQuebraDeLinha_NaoRepara()
    {
        // "```" sem '\n' depois — StripFence devolve o original.
        Assert.That(ToolArgRepair.TryRepair("```{\"a\":1", out _), Is.False);
    }

    [Test]
    public void VirgulaDentroDeString_NaoRemovida()
    {
        // A vírgula está dentro de string — só o truncamento é reparado.
        var broken = """{"a":"texto, com virgula""";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolArgRepair.TryRepair(broken, out var repaired), Is.True);
            Assert.That(System.Text.Json.JsonDocument.Parse(repaired)
                .RootElement.GetProperty("a").GetString(),
                Is.EqualTo("texto, com virgula"));
        }
    }

    [Test]
    public void EscapeDeBarraAntesDaVirgula_NaoCorrompeString()
    {
        // String terminando em escape de barra seguida de vírgula sobrando.
        var broken = """{"a":"c:\\",}""";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolArgRepair.TryRepair(broken, out var repaired), Is.True);
            Assert.That(System.Text.Json.JsonDocument.Parse(repaired)
                .RootElement.GetProperty("a").GetString(), Is.EqualTo("c:\\"));
        }
    }

    [Test]
    public void VirgulaNoFinalDoInput_NaoRepara()
    {
        // Vírgula sem nada depois (EOF) — não é trailing comma removível.
        Assert.That(ToolArgRepair.TryRepair("""{"a":1,""", out _), Is.False);
    }

    [Test]
    public void EscapeDeBarraEmStringAberta_FechaAposEscapeCompleto()
    {
        // String aberta terminando em escape completo de barra (\\) — o
        // scanner consome o par escaped e o fechamento sintético é válido.
        var broken = """{"a":"x\\""";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolArgRepair.TryRepair(broken, out var repaired), Is.True);
            Assert.That(System.Text.Json.JsonDocument.Parse(repaired)
                .RootElement.GetProperty("a").GetString(), Is.EqualTo("x\\"));
        }
    }

    [Test]
    public void FechamentoMismatch_NaoDesempilhaENaoRepara()
    {
        // ']' não casa com o '{' no topo da pilha — o closer errado fica no
        // texto e o resultado continua inválido (não há reparo seguro).
        Assert.That(ToolArgRepair.TryRepair("""{"a":1]""", out _), Is.False);
    }

    [Test]
    public void FenceSemFechamento_NaoRepara()
    {
        // "```json\n{…" sem fence de fechamento — LastIndexOf acha o próprio
        // fence de abertura (end <= start) e o original é devolvido.
        Assert.That(ToolArgRepair.TryRepair("```json\n{\"a\":1", out _), Is.False);
    }

    [Test]
    public void ArgsLiteralNull_ViraObjetoVazioComDefaults()
    {
        const string spec = """
            {"type":"object","required":["cmd"],"properties":{
              "cmd":{"type":"string","default":"ls"}}}
            """;
        // "null" parseia para JsonNode null — o fallback ?? new JsonObject()
        // recebe os defaults normalmente, sem falhar.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolArgRepair.ApplySchemaDefaults("null", spec, out var result), Is.True);
            Assert.That(result, Does.Contain("\"cmd\":\"ls\""));
        }
    }

    [Test]
    public void SchemaNaoObjeto_RetornaTrueSemAlterar()
    {
        // parametersJson parseia para não-objeto (número) — schema null.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolArgRepair.ApplySchemaDefaults("{}", "5", out var result), Is.True);
            Assert.That(result, Is.EqualTo("{}"));
        }
    }

    [Test]
    public void ParametersNaRaiz_Encontrado()
    {
        // Forma {"parameters":{…}} (sem envelope function).
        const string spec = """
            {"parameters":{"type":"object","required":["cmd"],
              "properties":{"cmd":{"type":"string","default":"ls"}}}}
            """;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolArgRepair.ApplySchemaDefaults("{}", spec, out var result), Is.True);
            Assert.That(result, Does.Contain("\"cmd\":\"ls\""));
        }
    }

    [Test]
    public void RequiredNaoString_Ignorado()
    {
        // Entrada null/numérica no array required — pulada sem falhar.
        const string spec = """
            {"type":"object","required":[null,42],"properties":{}}
            """;
        Assert.That(ToolArgRepair.ApplySchemaDefaults("{}", spec, out _), Is.True);
    }

    [Test]
    public void RequiredAusenteDasProperties_RetornaFalse()
    {
        // Required declarado mas sem entrada alguma em properties —
        // null-propagation cai no else: required sem default → falha.
        const string spec = """
            {"type":"object","required":["cmd"],"properties":{"outro":{"type":"string"}}}
            """;
        Assert.That(ToolArgRepair.ApplySchemaDefaults("{}", spec, out _), Is.False);
    }

    [Test]
    public void SchemaSemRequiredOuProperties_SemAlteracao()
    {
        const string spec = """{"type":"object"}""";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolArgRepair.ApplySchemaDefaults("""{"a":1}""", spec, out var result), Is.True);
            Assert.That(result, Is.EqualTo("""{"a":1}"""));
        }
    }
}
