using System.Text.Json;
using OpenWebUI.Acp;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Testes unitários das ramificações puras do tradutor ACP — mantêm o contrato
/// de degradação silenciosa e a classificação de tools estáveis.
/// </summary>
[TestFixture]
public class AcpTranslatorCoverageTests
{
    private static JsonElement Wire(object msg) =>
        JsonDocument.Parse(JsonSerializer.Serialize(msg)).RootElement.Clone();

    /// <summary>A classificação ACP cobre todas as famílias de nomes suportadas.</summary>
    [TestCase("shell", "execute")]
    [TestCase("bash", "execute")]
    [TestCase("execute", "execute")]
    [TestCase("terminal", "execute")]
    [TestCase("python", "execute")]
    [TestCase("delete_file", "delete")]
    [TestCase("remove_file", "delete")]
    [TestCase("move_file", "move")]
    [TestCase("rename_file", "move")]
    [TestCase("write_file", "edit")]
    [TestCase("edit_file", "edit")]
    [TestCase("patch_file", "edit")]
    [TestCase("read_file", "read")]
    [TestCase("file_get", "read")]
    [TestCase("open_file", "read")]
    [TestCase("search_code", "search")]
    [TestCase("grep_code", "search")]
    [TestCase("find_file", "search")]
    [TestCase("fetch_url", "fetch")]
    [TestCase("browser_navigate", "fetch")]
    [TestCase("http_get", "fetch")]
    [TestCase("think", "think")]
    [TestCase("plan", "think")]
    [TestCase("custom_tool", "other")]
    public void ToolKindFor_FamiliasConhecidas(string toolName, string expected)
    {
        Assert.That(AcpRunTranslator.ToolKindFor(toolName), Is.EqualTo(expected));
    }

    /// <summary>Payloads inválidos ou desconhecidos degradam para tradução vazia.</summary>
    [Test]
    public void Translate_PayloadInvalidoOuDesconhecido_RetornaVazio()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(AcpRunTranslator.Translate(null, "não-json", "s").Notifications, Is.Empty);
            Assert.That(AcpRunTranslator.Translate(null, "[]", "s").Notifications, Is.Empty);
            Assert.That(AcpRunTranslator.Translate("evento_desconhecido", "{}", "s").Notifications, Is.Empty);
        }
    }

    /// <summary>Chunks sem choices/delta útil não emitem atualização de conteúdo.</summary>
    [Test]
    public void Translate_ChunksIncompletos_NaoEmitemConteudo()
    {
        string[] payloads =
        [
            "{}",
            """{"choices":{}}""",
            """{"choices":[]}""",
            """{"choices":[{}]}""",
            """{"choices":[{"delta":"texto"}]}""",
            """{"choices":[{"delta":{"content":""}}]}""",
        ];

        foreach (var payload in payloads)
        {
            Assert.That(AcpRunTranslator.Translate(null, payload, "s").Notifications,
                Is.Empty, payload);
        }
    }

    /// <summary>Todas as formas de reasoning suportadas produzem pensamento quando têm texto.</summary>
    [Test]
    public void Translate_FormasDeReasoning_UsamPrimeiroTextoDisponivel()
    {
        var direct = AcpRunTranslator.Translate(null,
            """{"choices":[{"delta":{"reasoning":"direto"}}]}""", "s");
        var fallback = AcpRunTranslator.Translate(null,
            """{"choices":[{"delta":{"reasoning":"","reasoning_content":"fallback"}}]}""", "s");
        var details = AcpRunTranslator.Translate(null,
            """{"choices":[{"delta":{"reasoning_details":["x",{},{"text":""},{"text":"detalhe"}]}}]}""", "s");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(direct.Notifications, Has.Count.EqualTo(1), "reasoning direto");
            Assert.That(fallback.Notifications, Has.Count.EqualTo(1), "reasoning_content fallback");
            Assert.That(details.Notifications, Has.Count.EqualTo(1), "reasoning_details fallback");
            Assert.That(Wire(direct.Notifications[0]).GetProperty("params").GetProperty("update")
                .GetProperty("content").GetProperty("text").GetString(), Is.EqualTo("direto"));
            Assert.That(Wire(fallback.Notifications[0]).GetProperty("params").GetProperty("update")
                .GetProperty("content").GetProperty("text").GetString(), Is.EqualTo("fallback"));
            Assert.That(Wire(details.Notifications[0]).GetProperty("params").GetProperty("update")
                .GetProperty("content").GetProperty("text").GetString(), Is.EqualTo("detalhe"));
        }
    }

    /// <summary>Reasoning presente sem texto útil não emite agent_thought_chunk.</summary>
    [Test]
    public void Translate_ReasoningSemTexto_NaoEmitePensamento()
    {
        var translation = AcpRunTranslator.Translate(null,
            """{"choices":[{"delta":{"reasoning":{},"reasoning_content":1,"reasoning_details":[{"text":2}]}}]}""",
            "s");

        Assert.That(translation.Notifications, Is.Empty);
    }

    /// <summary>Erros OpenAI em string, objeto ou valor JSON são convertidos sem vazar formato interno.</summary>
    [Test]
    public void Translate_FormatosDeErroOpenAI_SaoNormalizados()
    {
        var message = AcpRunTranslator.Translate(null,
            """{"error":{"message":"falha objeto"}}""", "s");
        var numeric = AcpRunTranslator.Translate(null,
            """{"error":123}""", "s");
        var nullError = AcpRunTranslator.Translate(null,
            """{"error":null}""", "s");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(message.Error, Is.EqualTo("falha objeto"));
            Assert.That(numeric.Error, Is.EqualTo("123"));
            Assert.That(nullError.Error, Is.EqualTo("run failed"));
        }
    }

    /// <summary>Tasks aceita array raiz e objeto, ignorando itens não-objeto e normalizando status.</summary>
    [Test]
    public void Translate_Tasks_FormasAlternativas_NormalizamPlan()
    {
        var rootArray = AcpRunTranslator.Translate("tasks",
            """[{"content":"feito","status":"completed"},"x",{"content":"desconhecido","status":"outro"}]""",
            "s");
        var invalid = AcpRunTranslator.Translate("tasks", """{"tasks":{}}""", "s");

        var entries = Wire(rootArray.Notifications[0]).GetProperty("params")
            .GetProperty("update").GetProperty("entries");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(entries.GetArrayLength(), Is.EqualTo(2));
            Assert.That(entries[0].GetProperty("status").GetString(), Is.EqualTo("completed"));
            Assert.That(entries[1].GetProperty("status").GetString(), Is.EqualTo("pending"));
            Assert.That(invalid.Notifications, Is.Empty);
        }
    }

    /// <summary>Advisor sem texto é ignorado; advisor com texto vira pensamento.</summary>
    [Test]
    public void Translate_Advisor_TextoOpcional()
    {
        var empty = AcpRunTranslator.Translate("advisor", """{"text":"  "}""", "s");
        var text = AcpRunTranslator.Translate("advisor", """{"text":"orientação"}""", "s");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(empty.Notifications, Is.Empty);
            Assert.That(Wire(text.Notifications[0]).GetProperty("params").GetProperty("update")
                .GetProperty("sessionUpdate").GetString(), Is.EqualTo("agent_thought_chunk"));
        }
    }

    /// <summary>Somente status terminais conhecidos geram término; demais são ignorados.</summary>
    [Test]
    public void Translate_Status_MapeiaSomenteTerminais()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(AcpRunTranslator.Translate("status", """{"status":"completed"}""", "s").TerminalStatus,
                Is.EqualTo("completed"));
            Assert.That(AcpRunTranslator.Translate("status", """{"status":"stopped"}""", "s").TerminalStatus,
                Is.EqualTo("stopped"));
            Assert.That(AcpRunTranslator.Translate("status", """{"status":"failed"}""", "s").TerminalStatus,
                Is.EqualTo("failed"));
            Assert.That(AcpRunTranslator.Translate("status", """{"status":"running"}""", "s").TerminalStatus,
                Is.Null);
        }
    }

    /// <summary>tool_call/tool_result toleram campos ausentes e mantêm defaults explícitos.</summary>
    [Test]
    public void Translate_ToolFrames_CamposAusentesUsamDefaults()
    {
        var call = AcpRunTranslator.Translate("tool_call", "{}", "s");
        var result = AcpRunTranslator.Translate("tool_result", "{}", "s");

        var callUpdate = Wire(call.Notifications[0]).GetProperty("params").GetProperty("update");
        var resultUpdate = Wire(result.Notifications[0]).GetProperty("params").GetProperty("update");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(callUpdate.GetProperty("sessionUpdate").GetString(), Is.EqualTo("tool_call"));
            Assert.That(callUpdate.GetProperty("toolCallId").GetString(), Is.Empty);
            Assert.That(callUpdate.GetProperty("name").GetString(), Is.EqualTo("tool"));
            Assert.That(callUpdate.TryGetProperty("rawInput", out _), Is.False);
            Assert.That(resultUpdate.GetProperty("sessionUpdate").GetString(), Is.EqualTo("tool_call_update"));
            Assert.That(resultUpdate.GetProperty("toolCallId").GetString(), Is.Empty);
            Assert.That(resultUpdate.GetProperty("name").GetString(), Is.EqualTo("tool"));
            Assert.That(resultUpdate.GetProperty("status").GetString(), Is.EqualTo("failed"));
            Assert.That(resultUpdate.TryGetProperty("content", out _), Is.False);
        }
    }

    /// <summary>tool_result denied sempre falha mesmo quando ok é verdadeiro.</summary>
    [Test]
    public void Translate_ToolResultDenied_SempreFailed()
    {
        var translation = AcpRunTranslator.Translate("tool_result",
            """{"id":"c","name":"shell","ok":true,"denied":true,"preview":""}""", "s");

        var update = Wire(translation.Notifications[0]).GetProperty("params").GetProperty("update");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(update.GetProperty("status").GetString(), Is.EqualTo("failed"));
            Assert.That(translation.ToolResultDenied, Is.True);
        }
    }

    /// <summary>approval_asked usa defaults seguros quando campos opcionais estão ausentes.</summary>
    [Test]
    public void Translate_ApprovalCamposAusentes_UsaDefaults()
    {
        var translation = AcpRunTranslator.Translate("approval_asked", "{}", "s");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(translation.Approval?.CallId, Is.Empty);
            Assert.That(translation.Approval?.ToolName, Is.EqualTo("tool"));
            Assert.That(translation.Approval?.Kind, Is.EqualTo("http"));
            Assert.That(translation.Approval?.CanRemember, Is.False);
        }
    }

    /// <summary>TryParseJson só aceita texto JSON iniciado por objeto/array.</summary>
    [Test]
    public void TryParseJson_EntradasInvalidas_RetornamNull()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(AcpRunTranslator.TryParseJson(null), Is.Null);
            Assert.That(AcpRunTranslator.TryParseJson("  "), Is.Null);
            Assert.That(AcpRunTranslator.TryParseJson("123"), Is.Null);
            Assert.That(AcpRunTranslator.TryParseJson("{truncado"), Is.Null);
            Assert.That(AcpRunTranslator.TryParseJson("[]"), Is.Not.Null);
        }
    }

    /// <summary>ParseEventBlock ignora linhas auxiliares, payload vazio e marcador DONE.</summary>
    [Test]
    public void ParseEventBlock_FiltraLinhasSemPayload()
    {
        var events = AcpRunTranslator.ParseEventBlock(
            "event: status\r\ndata: \r\ndata: [DONE]\r\n: comentário\r\nevent: status\r\ndata: {\"status\":\"completed\"}\r\n")
            .ToArray();

        Assert.That(events, Has.Length.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(events[0].EventName, Is.EqualTo("status"));
            Assert.That(events[0].Data, Is.EqualTo("{\"status\":\"completed\"}"));
        }
    }

    /// <summary>Erros sem padrão de secret passam inalterados pelo sanitizador.</summary>
    [Test]
    public void SanitizeError_SemSecret_PreservaTexto()
    {
        Assert.That(AcpRunTranslator.SanitizeError("falha comum"), Is.EqualTo("falha comum"));
    }

    /// <summary>RF-001: pergunta single-select com opções vira record de roundtrip.</summary>
    [Test]
    public void Translate_QuestionSingleSelect_ViraRoundtrip()
    {
        var payload = """{"callId":"q1","question":"Escolha a cor","options":["red","blue"],"multiple":false,"tool":"builtin:ask_user"}""";

        var result = AcpRunTranslator.Translate("question_asked", payload, "s");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Question, Is.Not.Null);
            Assert.That(result.Question!.CallId, Is.EqualTo("q1"));
            Assert.That(result.Question.Question, Is.EqualTo("Escolha a cor"));
            Assert.That(result.Question.Options, Is.EqualTo((string[])["red", "blue"]));
            Assert.That(result.Question.Tool, Is.EqualTo("builtin:ask_user"));
            Assert.That(result.Notifications, Is.Empty,
                "roundtrip não emite nota de degradação");
        }
    }

    /// <summary>RF-001: form de item único usa o item efetivo como fonte.</summary>
    [Test]
    public void Translate_QuestionFormItemUnico_ViraRoundtrip()
    {
        var payload = """{"callId":"q2","question":"top","options":[],"multiple":false,"questions":[{"question":"Qual?","header":null,"options":["a","b"],"multiple":false,"required":true}]}""";

        var result = AcpRunTranslator.Translate("question_asked", payload, "s");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Question, Is.Not.Null);
            Assert.That(result.Question!.Question, Is.EqualTo("Qual?"));
            Assert.That(result.Question.Options, Is.EqualTo((string[])["a", "b"]));
        }
    }

    /// <summary>RF-002: formas não representáveis degradam em nota visível, nunca permissão fabricada.</summary>
    [TestCase("""{"callId":"q3","question":"Texto livre?","options":[],"multiple":false}""", "texto livre")]
    [TestCase("""{"callId":"q4","question":"Multi?","options":["a","b"],"multiple":true}""", "multi")]
    [TestCase("""{"callId":"q5","question":"Form?","options":[],"multiple":false,"questions":[{"question":"p1","header":null,"options":["a"],"multiple":false,"required":true},{"question":"p2","header":null,"options":["b"],"multiple":false,"required":true}]}""", "formulário")]
    public void Translate_QuestionNaoRepresentavel_DegradaComNota(string payload, string cenario)
    {
        var result = AcpRunTranslator.Translate("question_asked", payload, "s");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Question, Is.Null, cenario);
            Assert.That(result.Notifications, Has.Count.EqualTo(1), cenario);
            var json = JsonSerializer.Serialize(result.Notifications[0]);
            Assert.That(json, Does.Contain("web UI"), cenario);
        }
    }

    /// <summary>RF-003: auto-aprovação vira nota de transparência no update da tool call.</summary>
    [Test]
    public void Translate_ApprovalAutoGranted_EmiteNota()
    {
        var payload = """{"callId":"c1","tool":"shell","signature":"sig","source":"rule"}""";

        var result = AcpRunTranslator.Translate("approval_auto_granted", payload, "s");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Notifications, Has.Count.EqualTo(1));
            var json = JsonSerializer.Serialize(result.Notifications[0]);
            Assert.That(json, Does.Contain("auto-approved"));
            Assert.That(json, Does.Contain("c1"));
            Assert.That(json, Does.Not.Contain("sig"),
                "assinatura da regra não é copiada");
        }
    }
}
