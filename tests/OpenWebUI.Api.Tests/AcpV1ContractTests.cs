using System.Net;
using System.Text;
using System.Text.Json;
using OpenWebUI.Acp;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261220-acp-v1-completion: contrato golden do ACP v1 —
/// negociação, demux JSON-RPC, tradução SSE real, permissões e cancelamento.
/// </summary>
[TestFixture]
public class AcpV1ContractTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static JsonElement Frame(string json) =>
        JsonDocument.Parse(json).RootElement.Clone();

    private static JsonElement Wire(object msg) =>
        JsonDocument.Parse(JsonSerializer.Serialize(msg, JsonOptions)).RootElement.Clone();

    private static AcpHost NewHost(
        ScriptHttpHandler handler, List<object> sent, string? token = "tok") =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://acp.test") },
            token, sent.Add);

    private static async Task WaitForAsync(Func<bool> predicate, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(4);
        while (!predicate() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
        Assert.That(predicate(), Is.True, $"timed out aguardando {what}");
    }

    private static HttpResponseMessage JsonResponse(
        string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

    private static string RpcResult(string resultJson) =>
        $$"""{"jsonrpc":"2.0","id":1,"result":{{resultJson}}}""";

    private static string EventsResponse(
        string status, bool closed, int lastSeq, params string[] payloads)
    {
        var events = payloads.Select((payload, i) => new
        {
            seq = i + 1,
            payload,
        }).ToArray();
        return JsonSerializer.Serialize(new
        {
            status,
            closed,
            lastSeq,
            partialContent = (string?)null,
            error = (string?)null,
            events,
            pendingApproval = (object?)null,
            pendingQuestion = (object?)null,
        }, JsonOptions);
    }

    /// <summary>initialize v1 responde a matriz exata de capabilities suportadas.</summary>
    [Test]
    public async Task Initialize_V1_CapabilitiesHonestas()
    {
        var handler = new ScriptHttpHandler((_, _, _) =>
            Task.FromResult(JsonResponse("{}")));
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1,"clientCapabilities":{"fs":{"readTextFile":true}}}}"""));

        Assert.That(sent, Has.Count.EqualTo(1));
        var result = Wire(sent[0]);
        var caps = result.GetProperty("result").GetProperty("agentCapabilities");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GetProperty("id").GetInt32(), Is.EqualTo(1));
            Assert.That(result.GetProperty("result").GetProperty("protocolVersion").GetInt32(), Is.EqualTo(1));
            Assert.That(caps.GetProperty("loadSession").GetBoolean(), Is.False);
            Assert.That(caps.GetProperty("promptCapabilities").GetProperty("image").GetBoolean(), Is.False);
            Assert.That(caps.GetProperty("promptCapabilities").GetProperty("audio").GetBoolean(), Is.False);
            Assert.That(caps.GetProperty("promptCapabilities").GetProperty("embeddedContext").GetBoolean(), Is.False);
            Assert.That(caps.GetProperty("mcpCapabilities").GetProperty("http").GetBoolean(), Is.False);
            Assert.That(caps.GetProperty("mcpCapabilities").GetProperty("sse").GetBoolean(), Is.False);
            Assert.That(caps.GetProperty("sessionCapabilities").GetProperty("close").ValueKind, Is.EqualTo(JsonValueKind.Object));
            Assert.That(caps.GetProperty("auth").GetProperty("status").ValueKind, Is.EqualTo(JsonValueKind.Object));
            Assert.That(caps.GetProperty("sessionCapabilities").TryGetProperty("list", out _), Is.False);
            Assert.That(caps.GetProperty("sessionCapabilities").TryGetProperty("resume", out _), Is.False);
            Assert.That(result.GetProperty("result").GetProperty("authMethods").GetArrayLength(), Is.Zero);
        }
    }

    /// <summary>Cliente v2+ recebe a maior versão suportada pelo agente: v1.</summary>
    [Test]
    public async Task Initialize_ClienteV2_NegociaV1()
    {
        var handler = new ScriptHttpHandler((_, _, _) =>
            Task.FromResult(JsonResponse("{}")));
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"id":"neg","method":"initialize","params":{"protocolVersion":2,"clientCapabilities":{}}}"""));

        var result = Wire(sent[0]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GetProperty("id").GetString(), Is.EqualTo("neg"));
            Assert.That(result.GetProperty("result").GetProperty("protocolVersion").GetInt32(), Is.EqualTo(1));
        }
    }

    /// <summary>initialize tolera draft sem params e rejeita protocolVersion fora de uint16.</summary>
    [Test]
    public async Task Initialize_ParamsAusenteEVersaoInvalida()
    {
        var handler = new ScriptHttpHandler((_, _, _) =>
            Task.FromResult(JsonResponse("{}")));
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame("""{"id":"legacy","method":"initialize"}"""));
        await host.HandleMessageAsync(Frame("""{"id":"bad","method":"initialize","params":{"protocolVersion":1.5}}"""));
        await host.HandleMessageAsync(Frame("""{"id":"bad2","method":"initialize","params":{"protocolVersion":65536}}"""));

        var legacy = Wire(sent[0]);
        var fractional = Wire(sent[1]);
        var overflow = Wire(sent[2]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(legacy.GetProperty("result").GetProperty("protocolVersion").GetInt32(), Is.EqualTo(1));
            Assert.That(fractional.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32602));
            Assert.That(overflow.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32602));
        }
    }

    /// <summary>OPENWEBUI_ACP_TOKEN é credencial de arranque: initialize não falha,
    /// mas métodos de sessão sem token retornam -32000.</summary>
    [Test]
    public async Task SessionNew_SemToken_RetornaAuthRequired()
    {
        var handler = new ScriptHttpHandler((_, _, _) =>
            Task.FromResult(JsonResponse("{}")));
        var sent = new List<object>();
        var host = NewHost(handler, sent, token: null);

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"initialize","params":{"protocolVersion":1}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":2,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));

        var error = Wire(sent[1]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32000));
            Assert.That(handler.Requests, Is.Empty);
        }
    }

    /// <summary>session/new valida cwd absoluto e rejeita MCP dinâmico explicitamente.</summary>
    [Test]
    public async Task SessionNew_ValidaCwdEMcpServers()
    {
        var handler = new ScriptHttpHandler((_, _, _) =>
            Task.FromResult(JsonResponse(RpcResult("{\"chatId\":\"chat-1\"}"))));
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"session/new","params":{"cwd":"relative","mcpServers":[]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":2,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[{"name":"fs","command":"/bin/x","args":[],"env":[]}]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":3,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));

        var invalidCwd = Wire(sent[0]);
        var invalidMcp = Wire(sent[1]);
        var ok = Wire(sent[2]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(invalidCwd.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32602));
            Assert.That(invalidMcp.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32602));
            Assert.That(invalidMcp.GetProperty("error").GetProperty("message").GetString(), Does.Contain("mcpServers"));
            Assert.That(ok.GetProperty("result").GetProperty("sessionId").GetString(), Is.EqualTo("chat-1"));
            Assert.That(handler.Requests, Has.Count.EqualTo(1));
        }
    }

    /// <summary>auth/status reporta somente a credencial de arranque, sem enrollment interativo.</summary>
    [Test]
    public async Task AuthStatus_ComESemToken()
    {
        var handler = new ScriptHttpHandler((_, _, _) =>
            Task.FromResult(JsonResponse("{}")));
        var sent = new List<object>();
        var authenticated = NewHost(handler, sent, token: "tok");
        var unauthenticated = NewHost(handler, sent, token: null);

        await authenticated.HandleMessageAsync(Frame("""{"id":"a","method":"auth/status"}"""));
        await unauthenticated.HandleMessageAsync(Frame("""{"id":"u","method":"auth/status"}"""));
        // Branch default do DispatchMethodAsync extraído: método
        // desconhecido com id recebe -32601 Method not found.
        await authenticated.HandleMessageAsync(Frame("""{"id":"x","method":"nao/existe"}"""));

        var first = Wire(sent[0]).GetProperty("result");
        var second = Wire(sent[1]).GetProperty("result");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.GetProperty("state").GetString(), Is.EqualTo("authenticated"));
            Assert.That(first.GetProperty("accounts").GetArrayLength(), Is.Zero);
            Assert.That(second.GetProperty("state").GetString(), Is.EqualTo("unauthenticated"));
            Assert.That(second.GetProperty("accounts").GetArrayLength(), Is.Zero);
            var unknown = Wire(sent[2]).GetProperty("error");
            Assert.That(unknown.GetProperty("code").GetInt32(), Is.EqualTo(-32601));
        }
    }

    /// <summary>session/close remove o estado e impede prompts seguintes na sessão fechada.</summary>
    [Test]
    public async Task SessionClose_RemoveEstadoEPromptPosteriorFalha()
    {
        var handler = new ScriptHttpHandler((_, _, _) =>
            Task.FromResult(JsonResponse(RpcResult("{\"chatId\":\"chat-1\"}"))));
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":2,"method":"session/close","params":{"sessionId":"chat-1"}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":3,"method":"session/prompt","params":{"sessionId":"chat-1","prompt":[{"type":"text","text":"x"}]}}"""));

        var close = Wire(sent[1]);
        var prompt = Wire(sent[2]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(close.GetProperty("id").GetInt32(), Is.EqualTo(2));
            Assert.That(close.GetProperty("result").ValueKind, Is.EqualTo(JsonValueKind.Object));
            Assert.That(prompt.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32602));
        }
    }

    /// <summary>session/close com prompt ativo equivale a cancelamento lógico e libera o estado.</summary>
    [Test]
    public async Task SessionClose_ComPromptAtivo_CancelaTurno()
    {
        var runStartSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new ScriptHttpHandler((req, body, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/rpc" && body?.Contains("chats.create") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"chatId\":\"chat-1\"}")));
            }
            if (path == "/api/v1/rpc" && body?.Contains("runs.start") == true)
            {
                runStartSeen.TrySetResult();
                return Task.Run(async () =>
                {
                    await Task.Delay(100, ct);
                    return JsonResponse(RpcResult("{\"runId\":\"run-1\"}"));
                }, ct);
            }
            if (path.EndsWith("/stop", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}"));
            }
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":2,"method":"session/prompt","params":{"sessionId":"chat-1","model":"gpt-test","prompt":[{"type":"text","text":"execute"}]}}"""));
        await runStartSeen.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await host.HandleMessageAsync(Frame(
            """{"id":4,"method":"session/close","params":{"sessionId":"chat-1"}}"""));
        await host.WaitForBackgroundAsync();

        var close = sent.Select(Wire).First(f =>
            f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
            && id.GetInt32() == 4);
        var prompt = sent.Select(Wire).Last(f =>
            f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
            && id.GetInt32() == 2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(close.GetProperty("result").ValueKind, Is.EqualTo(JsonValueKind.Object));
            Assert.That(prompt.GetProperty("result").GetProperty("stopReason").GetString(), Is.EqualTo("cancelled"));
            Assert.That(handler.Requests.Any(r => r.Url.EndsWith("/runs/run-1/stop", StringComparison.Ordinal)), Is.True);
        }
    }

    /// <summary>Segundo prompt na mesma sessão recebe -32002 enquanto o primeiro está ativo.</summary>
    [Test]
    public async Task PromptConcorrente_MesmaSessao_RetornaSessionBusy()
    {
        var handler = new ScriptHttpHandler((req, body, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/rpc" && body?.Contains("chats.create") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"chatId\":\"chat-1\"}")));
            }
            if (path == "/api/v1/rpc" && body?.Contains("runs.start") == true)
            {
                return Task.Run(async () =>
                {
                    await Task.Delay(150, ct);
                    return JsonResponse(RpcResult("{\"runId\":\"run-1\"}"));
                }, ct);
            }
            if (path.EndsWith("/stop", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}"));
            }
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":2,"method":"session/prompt","params":{"sessionId":"chat-1","model":"gpt-test","prompt":[{"type":"text","text":"one"}]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":3,"method":"session/prompt","params":{"sessionId":"chat-1","model":"gpt-test","prompt":[{"type":"text","text":"two"}]}}"""));

        var busy = Wire(sent.Last(f =>
        {
            var wire = Wire(f);
            return wire.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
                && id.GetInt32() == 3;
        }));
        Assert.That(busy.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32002));

        await host.HandleMessageAsync(Frame(
            """{"method":"session/cancel","params":{"sessionId":"chat-1"}}"""));
        await host.WaitForBackgroundAsync();
    }

    /// <summary>Response client→agent não é despachada como método desconhecido.</summary>
    [Test]
    public async Task ResponseSemMethod_EhDemuxNaoErro()
    {
        var handler = new ScriptHttpHandler((_, _, _) =>
            Task.FromResult(JsonResponse("{}")));
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"jsonrpc":"2.0","id":"desconhecido","result":{}}"""));

        Assert.That(sent, Is.Empty);
    }

    /// <summary>Requests desconhecidas recebem -32601; notifications desconhecidas são ignoradas.</summary>
    [Test]
    public async Task Demux_MetodoDesconhecidoEFramesInvalidos()
    {
        var handler = new ScriptHttpHandler((_, _, _) =>
            Task.FromResult(JsonResponse("{}")));
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame("""{"id":1,"method":"session/list","params":{}}"""));
        await host.HandleMessageAsync(Frame("""{"method":"cliente/desconhecido","params":{}}"""));
        await host.HandleMessageAsync(Frame("""["not","object"]"""));

        Assert.That(sent, Has.Count.EqualTo(2));
        var unknown = Wire(sent[0]);
        var invalid = Wire(sent[1]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(unknown.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32601));
            Assert.That(invalid.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32600));
        }
    }

    /// <summary>Chunk OpenAI real vira agent_message_chunk + agent_thought_chunk.</summary>
    [Test]
    public void Translator_ChunkOpenAI_TextoEReasoning()
    {
        var translation = AcpRunTranslator.Translate(null,
            """{"choices":[{"delta":{"content":"resposta","reasoning_content":"pensando"}}]}""",
            "sess-1");

        Assert.That(translation.Notifications, Has.Count.EqualTo(2));
        var thought = Wire(translation.Notifications[0]);
        var message = Wire(translation.Notifications[1]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(thought.GetProperty("method").GetString(), Is.EqualTo("session/update"));
            Assert.That(thought.GetProperty("params").GetProperty("sessionId").GetString(), Is.EqualTo("sess-1"));
            Assert.That(thought.GetProperty("params").GetProperty("update").GetProperty("sessionUpdate").GetString(), Is.EqualTo("agent_thought_chunk"));
            Assert.That(thought.GetProperty("params").GetProperty("update").GetProperty("content").GetProperty("text").GetString(), Is.EqualTo("pensando"));
            Assert.That(message.GetProperty("params").GetProperty("update").GetProperty("sessionUpdate").GetString(), Is.EqualTo("agent_message_chunk"));
            Assert.That(message.GetProperty("params").GetProperty("update").GetProperty("content").GetProperty("type").GetString(), Is.EqualTo("text"));
            Assert.That(message.GetProperty("params").GetProperty("update").GetProperty("content").GetProperty("text").GetString(), Is.EqualTo("resposta"));
        }
    }

    /// <summary>Formato alternativo reasoning_details também vira agent_thought_chunk.</summary>
    [Test]
    public void Translator_ReasoningDetails_ViraAgentThoughtChunk()
    {
        var translation = AcpRunTranslator.Translate(null,
            """{"choices":[{"delta":{"reasoning_details":[{"type":"reasoning.text","text":"pensando-detalhado"}]}}]}""",
            "sess-1");

        var update = Wire(translation.Notifications[0])
            .GetProperty("params").GetProperty("update");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(update.GetProperty("sessionUpdate").GetString(), Is.EqualTo("agent_thought_chunk"));
            Assert.That(update.GetProperty("content").GetProperty("text").GetString(), Is.EqualTo("pensando-detalhado"));
        }
    }

    /// <summary>Status terminal interrupted do backend é falha sanitizada, nunca end_turn nem loop infinito.</summary>
    [Test]
    public void Translator_StatusInterrupted_ViraFailed()
    {
        var translation = AcpRunTranslator.Translate("status",
            """{"status":"interrupted","error":"processo reiniciado"}""",
            "sess-1");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(translation.TerminalStatus, Is.EqualTo("failed"));
            Assert.That(translation.Error, Is.EqualTo("processo reiniciado"));
        }
    }

    /// <summary>Toda response de erro JSON-RPC passa pelo sanitizador de padrões óbvios de secret.</summary>
    [Test]
    public void ReplyError_SanitizaBearerESk()
    {
        var handler = new ScriptHttpHandler((_, _, _) =>
            Task.FromResult(JsonResponse("{}")));
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        host.ReplyError(null, -32603, "falha com Bearer abcdef123456 e sk-abcdef123456789");

        var wire = Wire(sent[0]).GetRawText();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(wire, Does.Not.Contain("Bearer abcdef123456"));
            Assert.That(wire, Does.Not.Contain("sk-abcdef123456789"));
            Assert.That(wire, Does.Contain("***"));
        }
    }

    /// <summary>Erro terminal propagado ao cliente não carrega padrões óbvios de secret.</summary>
    [Test]
    public void Translator_ErroTerminal_SanitizaBearerESk()
    {
        var translation = AcpRunTranslator.Translate(null,
            """{"error":"falha com Bearer abcdef123456 e sk-abcdef123456789"}""",
            "sess-1");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(translation.Error, Does.Not.Contain("abcdef123456"));
            Assert.That(translation.Error, Does.Not.Contain("sk-abcdef123456789"));
            Assert.That(translation.Error, Does.Contain("***"));
        }
    }

    /// <summary>tool_call real vira frame ACP completo com kind/status/enums válidos.</summary>
    [Test]
    public void Translator_ToolCall_FrameGolden()
    {
        var translation = AcpRunTranslator.Translate("tool_call",
            """{"id":"call-1","name":"shell","argsPreview":"{\"cmd\":\"ls\"}"}""",
            "sess-1");

        Assert.That(translation.Notifications, Has.Count.EqualTo(1));
        var update = Wire(translation.Notifications[0])
            .GetProperty("params").GetProperty("update");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(update.GetProperty("sessionUpdate").GetString(), Is.EqualTo("tool_call"));
            Assert.That(update.GetProperty("toolCallId").GetString(), Is.EqualTo("call-1"));
            Assert.That(update.GetProperty("name").GetString(), Is.EqualTo("shell"));
            Assert.That(update.GetProperty("kind").GetString(), Is.EqualTo("execute"));
            Assert.That(update.GetProperty("status").GetString(), Is.EqualTo("pending"));
            Assert.That(update.GetProperty("content").GetArrayLength(), Is.Zero);
            Assert.That(update.GetProperty("locations").GetArrayLength(), Is.Zero);
            Assert.That(update.GetProperty("rawInput").GetProperty("cmd").GetString(), Is.EqualTo("ls"));
        }
    }

    /// <summary>argsPreview truncado/malformado é omitido de rawInput sem quebrar o frame.</summary>
    [Test]
    public void Translator_ToolCall_ArgsPreviewInvalido_OmiteRawInput()
    {
        var translation = AcpRunTranslator.Translate("tool_call",
            """{"id":"call-raw","name":"shell","argsPreview":"{\"cmd\":\"ls" }""",
            "sess-1");

        var update = Wire(translation.Notifications[0])
            .GetProperty("params").GetProperty("update");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(update.GetProperty("toolCallId").GetString(), Is.EqualTo("call-raw"));
            Assert.That(update.TryGetProperty("rawInput", out _), Is.False);
        }
    }

    /// <summary>tool_result real vira tool_call_update completed/failed com preview textual.</summary>
    [Test]
    public void Translator_ToolResult_FrameGolden()
    {
        var translation = AcpRunTranslator.Translate("tool_result",
            """{"id":"call-1","name":"shell","ok":true,"preview":"saída"}""",
            "sess-1");

        var update = Wire(translation.Notifications[0])
            .GetProperty("params").GetProperty("update");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(update.GetProperty("sessionUpdate").GetString(), Is.EqualTo("tool_call_update"));
            Assert.That(update.GetProperty("toolCallId").GetString(), Is.EqualTo("call-1"));
            Assert.That(update.GetProperty("status").GetString(), Is.EqualTo("completed"));
            Assert.That(update.GetProperty("content")[0].GetProperty("type").GetString(), Is.EqualTo("content"));
            Assert.That(update.GetProperty("content")[0].GetProperty("content").GetProperty("text").GetString(), Is.EqualTo("saída"));
        }
    }

    /// <summary>Snapshot de tasks do executor vira plan completo, substituível pelo cliente.</summary>
    [Test]
    public void Translator_Tasks_ViraPlan()
    {
        var translation = AcpRunTranslator.Translate("tasks",
            """{"tasks":[{"id":"1","content":"Implementar","status":"in_progress"},{"id":"2","content":"Validar","status":"pending"}]}""",
            "sess-1");

        var update = Wire(translation.Notifications[0])
            .GetProperty("params").GetProperty("update");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(update.GetProperty("sessionUpdate").GetString(), Is.EqualTo("plan"));
            Assert.That(update.GetProperty("entries").GetArrayLength(), Is.EqualTo(2));
            Assert.That(update.GetProperty("entries")[0].GetProperty("content").GetString(), Is.EqualTo("Implementar"));
            Assert.That(update.GetProperty("entries")[0].GetProperty("priority").GetString(), Is.EqualTo("medium"));
            Assert.That(update.GetProperty("entries")[0].GetProperty("status").GetString(), Is.EqualTo("in_progress"));
        }
    }

    /// <summary>resource_link de arquivo usa fs/read_text_file quando o cliente anuncia a capability.</summary>
    [Test]
    public async Task PromptBuilder_ResourceLink_UsaFsDoCliente()
    {
        var prompt = Frame(
            """[{"type":"text","text":"resuma"},{"type":"resource_link","name":"a.cs","uri":"file:///tmp/a.cs"}]""");
        string? askedPath = null;
        string? askedSession = null;

        var text = await AcpPromptBuilder.BuildAsync(
            prompt, "sess-1", canReadTextFile: true,
            (session, path, _) =>
            {
                askedSession = session;
                askedPath = path;
                return Task.FromResult<string?>("CONTEUDO-DO-ARQUIVO");
            },
            CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(askedSession, Is.EqualTo("sess-1"));
            Assert.That(askedPath, Is.EqualTo("/tmp/a.cs"));
            Assert.That(text, Does.Contain("resuma"));
            Assert.That(text, Does.Contain("CONTEUDO-DO-ARQUIVO"));
            Assert.That(text, Does.Contain("file:///tmp/a.cs"));
        }
    }

    /// <summary>Quando o cliente anuncia fs mas falha/recusa a leitura, o adaptador
    /// degrada para referência — não contorna a decisão do cliente lendo o arquivo local.</summary>
    [Test]
    public async Task PromptBuilder_FsDoClienteFalha_NaoLeArquivoLocalComoBypass()
    {
        var path = Path.Join(Path.GetTempPath(), $"acp-fs-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(path, "CONTEUDO-LOCAL-PROIBIDO");
        try
        {
            var prompt = Frame(
                "[{\"type\":\"resource_link\",\"name\":\"a.txt\",\"uri\":\"file://" + path + "\"}]");

            var text = await AcpPromptBuilder.BuildAsync(
                prompt, "sess-1", canReadTextFile: true,
                (_, _, _) => Task.FromResult<string?>(null),
                CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(text, Does.Contain("[Resource link: a.txt"));
                Assert.That(text, Does.Not.Contain("CONTEUDO-LOCAL-PROIBIDO"));
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Sem capability fs, arquivo inacessível degrada para referência ao URI sem falhar o prompt.</summary>
    [Test]
    public async Task PromptBuilder_ResourceLinkInacessivel_ViraReferencia()
    {
        var missing = Path.Join(Path.GetTempPath(), $"acp-missing-{Guid.NewGuid():N}.txt");
        var prompt = Frame(
            "[{\"type\":\"resource_link\",\"name\":\"missing.txt\",\"uri\":\"file://" + missing + "\"}]");

        var text = await AcpPromptBuilder.BuildAsync(
            prompt, "sess-1", canReadTextFile: false,
            (_, _, _) => Task.FromResult<string?>(null),
            CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(text, Does.Contain("[Resource link: missing.txt"));
            Assert.That(text, Does.Contain(missing));
        }
    }

    /// <summary>Sem override de modelo no _meta, o adaptador resolve o primeiro
    /// modelo efetivo do catálogo em vez de enviar o sentinel literal "default".</summary>
    [Test]
    public async Task PromptSemModelo_ResolvePrimeiroModeloDoCatalogo()
    {
        string? startBody = null;
        const string sse = "event: status\ndata: {\"status\":\"completed\"}\n\n";
        var handler = new ScriptHttpHandler((req, body, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/models/base")
            {
                return Task.FromResult(JsonResponse(
                    """{"data":[{"id":"gpt-test","name":"GPT Test","provider":"openai"}]}"""));
            }
            if (path == "/api/v1/rpc" && body?.Contains("chats.create") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"chatId\":\"chat-1\"}")));
            }
            if (path == "/api/v1/rpc" && body?.Contains("runs.start") == true)
            {
                startBody = body;
                return Task.FromResult(JsonResponse(RpcResult("{\"runId\":\"run-1\"}")));
            }
            if (path.EndsWith("/stream", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                });
            }
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"initialize","params":{"protocolVersion":1}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":2,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":3,"method":"session/prompt","params":{"sessionId":"chat-1","prompt":[{"type":"text","text":"hello"}]}}"""));
        await host.WaitForBackgroundAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(handler.Requests.Any(r => r.Url.EndsWith("/api/v1/models/base", StringComparison.Ordinal)), Is.True);
            Assert.That(startBody, Does.Contain("\\\"model\\\":\\\"gpt-test\\\"").Or.Contains("\"model\":\"gpt-test\""));
            Assert.That(startBody, Does.Not.Contain("\"model\":\"default\""));
        }
    }

    /// <summary>Integração host↔cliente: resource_link file com capability fs emite
    /// fs/read_text_file e usa o conteúdo retornado no runs.start.</summary>
    [Test]
    public async Task PromptIntegrado_ResourceLink_UsaFsReadTextFile()
    {
        string? startBody = null;
        const string sse = "event: status\ndata: {\"status\":\"completed\"}\n\n";
        var handler = new ScriptHttpHandler((req, body, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/rpc" && body?.Contains("chats.create") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"chatId\":\"chat-1\"}")));
            }
            if (path == "/api/v1/rpc" && body?.Contains("runs.start") == true)
            {
                startBody = body;
                return Task.FromResult(JsonResponse(RpcResult("{\"runId\":\"run-1\"}")));
            }
            if (path.EndsWith("/stream", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                });
            }
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"initialize","params":{"protocolVersion":1,"clientCapabilities":{"fs":{"readTextFile":true}}}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":2,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":3,"method":"session/prompt","params":{"sessionId":"chat-1","model":"gpt-test","prompt":[{"type":"text","text":"resuma"},{"type":"resource_link","name":"a.cs","uri":"file:///tmp/a.cs"}]}}"""));
        await WaitForAsync(() => sent.Select(Wire).Any(f =>
            f.TryGetProperty("method", out var m) && m.GetString() == "fs/read_text_file"),
            "fs/read_text_file");
        var readRequest = sent.Select(Wire).First(f =>
            f.TryGetProperty("method", out var m) && m.GetString() == "fs/read_text_file");
        var readId = readRequest.GetProperty("id").GetString();

        await host.HandleMessageAsync(Frame(
            "{\"jsonrpc\":\"2.0\",\"id\":" + JsonSerializer.Serialize(readId)
            + ",\"result\":{\"content\":\"CONTEUDO-VIA-FS\"}}"));
        await host.WaitForBackgroundAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(readRequest.GetProperty("params").GetProperty("sessionId").GetString(), Is.EqualTo("chat-1"));
            Assert.That(readRequest.GetProperty("params").GetProperty("path").GetString(), Is.EqualTo("/tmp/a.cs"));
            Assert.That(startBody, Does.Contain("CONTEUDO-VIA-FS"));
        }
    }

    /// <summary>Bloco não anunciado (image) é erro de params, nunca ignorado silenciosamente.</summary>
    [Test]
    public async Task PromptBuilder_Image_RejeitaInvalidParams()
    {
        var prompt = Frame("""[{"type":"image","data":"x","mimeType":"image/png"}]""");

        var ex = await Assert.ThrowsAsync<AcpInvalidParamsException>(async () =>
            await AcpPromptBuilder.BuildAsync(prompt, "sess-1", false,
                (_, _, _) => Task.FromResult<string?>(null), CancellationToken.None));
        Assert.That(ex!.Message, Does.Contain("image"));
    }

    /// <summary>Relay do SSE real: tool pending → in_progress → completed e status terminal completed.</summary>
    [Test]
    public async Task Relay_SseReal_ToolLifecycleECompleted()
    {
        const string sse =
            "id: 1\n" +
            "event: tool_call\n" +
            "data: {\"id\":\"c1\",\"name\":\"shell\",\"argsPreview\":\"{\\\"cmd\\\":\\\"ls\\\"}\"}\n\n" +
            "id: 2\n" +
            "event: tool_result\n" +
            "data: {\"id\":\"c1\",\"name\":\"shell\",\"ok\":true,\"preview\":\"done\"}\n\n" +
            "id: 3\n" +
            "event: status\n" +
            "data: {\"status\":\"completed\"}\n\n" +
            "data: [DONE]\n\n";
        var handler = new ScriptHttpHandler((_, _, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            }));
        using var client = new HttpClient(handler);
        client.BaseAddress = new Uri("http://acp.test");
        var sent = new List<object>();

        var result = await AcpRunRelay.RelayAsync(
            client, sent.Add, (_, _) => Task.FromResult(true),
            "sess-1", "run-1", CancellationToken.None);

        var statuses = sent
            .Select(Wire)
            .Select(f => f.GetProperty("params").GetProperty("update"))
            .Where(u => u.TryGetProperty("toolCallId", out _))
            .Select(u => u.GetProperty("status").GetString())
            .ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo("completed"));
            Assert.That(statuses, Is.EqualTo(["pending", "in_progress", "completed"]));
        }
    }

    /// <summary>canRemember ausente é fail-closed: sem variants always no pedido de permissão.</summary>
    [Test]
    public void Translator_ApprovalSemCanRemember_NaoPermiteRemember()
    {
        var translation = AcpRunTranslator.Translate("approval_asked",
            """{"callId":"c1","toolName":"shell","kind":"python","argsPreview":"{}"}""",
            "sess-1");

        Assert.That(translation.Approval?.CanRemember, Is.False);
    }

    /// <summary>Erro terminal da run é resultado interno failed — nunca stopReason "error".</summary>
    [Test]
    public async Task Relay_ErroTerminal_RetornaFailed()
    {
        const string sse = "data: {\"error\":\"falha do provider\"}\n\ndata: [DONE]\n\n";
        var handler = new ScriptHttpHandler((_, _, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            }));
        using var client = new HttpClient(handler);
        client.BaseAddress = new Uri("http://acp.test");

        var result = await AcpRunRelay.RelayAsync(
            client, _ => { }, (_, _) => Task.FromResult(true),
            "sess-1", "run-1", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo("failed"));
            Assert.That(result.Error, Does.Contain("falha do provider"));
        }
    }

    /// <summary>Aprovação negada no relay vira tool_call_update failed explícito.</summary>
    [Test]
    public async Task Relay_AprovacaoNegada_NotificaToolFailed()
    {
        const string sse =
            "event: approval_asked\n" +
            "data: {\"callId\":\"c-deny\",\"toolName\":\"shell\",\"kind\":\"python\",\"argsPreview\":\"{}\",\"canRemember\":false}\n\n" +
            "event: status\n" +
            "data: {\"status\":\"completed\"}\n\n" +
            "data: [DONE]\n\n";
        var handler = new ScriptHttpHandler((_, _, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            }));
        using var client = new HttpClient(handler);
        client.BaseAddress = new Uri("http://acp.test");
        var sent = new List<object>();

        var result = await AcpRunRelay.RelayAsync(
            client, sent.Add, (_, _) => Task.FromResult(false),
            "sess-1", "run-1", CancellationToken.None);

        var failed = sent.Select(Wire).Any(f =>
            f.TryGetProperty("params", out var p)
            && p.TryGetProperty("update", out var update)
            && update.TryGetProperty("toolCallId", out var callId)
            && callId.GetString() == "c-deny"
            && update.TryGetProperty("status", out var status)
            && status.GetString() == "failed");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo("completed"));
            Assert.That(failed, Is.True);
        }
    }

    /// <summary>Seq do SSE só avança depois do payload processado — um corte entre
    /// id e data não pode perder evento no fallback.</summary>
    [Test]
    public async Task Relay_CorteEntreIdEData_NaoPerdeEventoNoFallback()
    {
        var toolPayload = "event: tool_call\ndata: {\"id\":\"c-lost\",\"name\":\"shell\",\"argsPreview\":\"{}\"}";
        var handler = new ScriptHttpHandler((req, _, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/stream", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("id: 1\n", Encoding.UTF8, "text/event-stream"),
                });
            }

            var query = req.RequestUri!.Query;
            var events = query.Contains("lastSeq=0", StringComparison.Ordinal)
                ? EventsResponse("completed", true, 1, toolPayload)
                : EventsResponse("completed", true, 1);
            return Task.FromResult(JsonResponse(events));
        });
        using var client = new HttpClient(handler);
        client.BaseAddress = new Uri("http://acp.test");
        var sent = new List<object>();

        var result = await AcpRunRelay.RelayAsync(
            client, sent.Add, (_, _) => Task.FromResult(true),
            "sess-1", "run-1", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo("completed"));
            Assert.That(sent.Select(Wire).Any(f =>
                f.GetProperty("params").GetProperty("update")
                    .GetProperty("toolCallId").GetString() == "c-lost"), Is.True);
        }
    }

    /// <summary>Stream quebrado cai no polling durável e usa lastSeq para não duplicar eventos.</summary>
    [Test]
    public async Task Relay_FallbackPolling_TraduzBacklogETermina()
    {
        var polls = 0;
        var firstPayload = "event: tool_call\ndata: {\"id\":\"c1\",\"name\":\"shell\",\"argsPreview\":\"{}\"}";
        var handler = new ScriptHttpHandler((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/stream", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}", HttpStatusCode.InternalServerError));
            }
            polls++;
            return Task.FromResult(JsonResponse(polls == 1
                ? EventsResponse("running", false, 1, firstPayload)
                : EventsResponse("completed", true, 1)));
        });
        using var client = new HttpClient(handler);
        client.BaseAddress = new Uri("http://acp.test");
        var sent = new List<object>();

        var result = await AcpRunRelay.RelayAsync(
            client, sent.Add, (_, _) => Task.FromResult(true),
            "sess-1", "run-1", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo("completed"));
            Assert.That(polls, Is.GreaterThanOrEqualTo(2));
            Assert.That(sent, Has.Count.EqualTo(1));
        }
    }

    /// <summary>Polling durável processa pendingApproval/pendingQuestion uma única
    /// vez por callId — dedup cobre polls repetidos antes do estado terminal.</summary>
    [Test]
    public async Task Relay_FallbackPolling_PendenciasProcessadasUmaVez()
    {
        var polls = 0;
        var approvalCalls = 0;
        var questionCalls = 0;
        const string pending =
            ",\"pendingApproval\":{\"callId\":\"c-pend\",\"toolName\":\"shell\",\"kind\":\"python\",\"argsPreview\":\"{}\",\"canRemember\":false}" +
            ",\"pendingQuestion\":{\"callId\":\"q-pend\",\"question\":\"confirma?\",\"options\":[\"sim\",\"não\"]}";
        var handler = new ScriptHttpHandler((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/stream", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}", HttpStatusCode.InternalServerError));
            }
            polls++;
            var status = polls == 1 ? "running" : "completed";
            var body = $$"""{"status":"{{status}}","closed":false,"lastSeq":0,"events":[]{{pending}}}""";
            return Task.FromResult(JsonResponse(body));
        });
        using var client = new HttpClient(handler);
        client.BaseAddress = new Uri("http://acp.test");

        var result = await AcpRunRelay.RelayAsync(
            client, _ => { },
            (_, _) =>
            {
                approvalCalls++;
                return Task.FromResult(true);
            },
            "sess-1", "run-1", CancellationToken.None,
            questionAsync: (_, _) =>
            {
                questionCalls++;
                return Task.CompletedTask;
            });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo("completed"));
            Assert.That(polls, Is.GreaterThanOrEqualTo(2));
            Assert.That(approvalCalls, Is.EqualTo(1));
            Assert.That(questionCalls, Is.EqualTo(1));
        }
    }

    /// <summary>approval_asked vira session/request_permission oficial; allow-always
    /// vira approve+remember no backend e o turno termina end_turn.</summary>
    [Test]
    public async Task PermissionFlow_AllowAlways_PostAprovaComRemember()
    {
        var eventsCalls = 0;
        var approvalPosts = 0;
        var toolPayload = "event: tool_call\ndata: {\"id\":\"c1\",\"name\":\"shell\",\"argsPreview\":\"{\\\"cmd\\\":\\\"rm x\\\"}\"}";
        var approvalPayload = "event: approval_asked\ndata: {\"callId\":\"c1\",\"toolName\":\"shell\",\"kind\":\"python\",\"argsPreview\":\"{\\\"cmd\\\":\\\"rm x\\\"}\",\"canRemember\":true}";
        var handler = new ScriptHttpHandler((req, body, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/rpc" && body?.Contains("chats.create") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"chatId\":\"chat-1\"}")));
            }
            if (path == "/api/v1/rpc" && body?.Contains("runs.start") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"runId\":\"run-1\"}")));
            }
            if (path.EndsWith("/stream", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}", HttpStatusCode.InternalServerError));
            }
            if (path.EndsWith("/events", StringComparison.Ordinal))
            {
                eventsCalls++;
                return Task.FromResult(JsonResponse(eventsCalls == 1
                    ? EventsResponse("running", false, 2, toolPayload, approvalPayload)
                    : EventsResponse("completed", true, 2)));
            }
            if (path.EndsWith("/approvals/c1", StringComparison.Ordinal))
            {
                approvalPosts++;
                return Task.FromResult(JsonResponse("{}"));
            }
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"initialize","params":{"protocolVersion":1,"clientCapabilities":{}}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":2,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":3,"method":"session/prompt","params":{"sessionId":"chat-1","model":"gpt-test","prompt":[{"type":"text","text":"execute"}]}}"""));

        await WaitForAsync(() => sent.Select(Wire).Any(f =>
            f.TryGetProperty("method", out var m) && m.GetString() == "session/request_permission"),
            "session/request_permission");
        var permission = sent.Select(Wire).First(f =>
            f.TryGetProperty("method", out var m) && m.GetString() == "session/request_permission");
        var permissionId = permission.GetProperty("id").GetString();
        var permissionParams = permission.GetProperty("params");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(permissionParams.GetProperty("sessionId").GetString(), Is.EqualTo("chat-1"));
            Assert.That(permissionParams.GetProperty("toolCall").GetProperty("toolCallId").GetString(), Is.EqualTo("c1"));
            Assert.That(permissionParams.GetProperty("toolCall").GetProperty("title").GetString(), Is.EqualTo("shell"));
            Assert.That(permissionParams.GetProperty("toolCall").GetProperty("name").GetString(), Is.EqualTo("shell"));
            Assert.That(permissionParams.GetProperty("toolCall").GetProperty("kind").GetString(), Is.EqualTo("execute"));
            Assert.That(permissionParams.GetProperty("toolCall").GetProperty("status").GetString(), Is.EqualTo("pending"));
            Assert.That(permissionParams.GetProperty("toolCall").GetProperty("rawInput").GetProperty("cmd").GetString(), Is.EqualTo("rm x"));
            Assert.That(permissionParams.GetProperty("options").GetArrayLength(), Is.EqualTo(4));
            Assert.That(permissionParams.GetProperty("options")[0].GetProperty("optionId").GetString(), Is.EqualTo("allow-once"));
            Assert.That(permissionParams.GetProperty("options")[0].GetProperty("kind").GetString(), Is.EqualTo("allow_once"));
            Assert.That(permissionParams.GetProperty("options")[1].GetProperty("optionId").GetString(), Is.EqualTo("allow-always"));
            Assert.That(permissionParams.GetProperty("options")[1].GetProperty("kind").GetString(), Is.EqualTo("allow_always"));
            Assert.That(permissionParams.GetProperty("options")[2].GetProperty("optionId").GetString(), Is.EqualTo("reject-once"));
            Assert.That(permissionParams.GetProperty("options")[2].GetProperty("kind").GetString(), Is.EqualTo("reject_once"));
            Assert.That(permissionParams.GetProperty("options")[3].GetProperty("optionId").GetString(), Is.EqualTo("reject-always"));
            Assert.That(permissionParams.GetProperty("options")[3].GetProperty("kind").GetString(), Is.EqualTo("reject_always"));
        }

        await host.HandleMessageAsync(Frame(
            "{\"jsonrpc\":\"2.0\",\"id\":" + JsonSerializer.Serialize(permissionId)
            + ",\"result\":{\"outcome\":{\"outcome\":\"selected\",\"optionId\":\"allow-always\"}}}"));
        await host.WaitForBackgroundAsync();

        var final = sent.Select(Wire).Last(f =>
            f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
            && id.GetInt32() == 3);
        var approvalRequest = handler.Requests.Last(r => r.Url.EndsWith("/approvals/c1", StringComparison.Ordinal));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(approvalPosts, Is.EqualTo(1));
            Assert.That(approvalRequest.Body, Does.Contain("\"decision\":\"approve\""));
            Assert.That(approvalRequest.Body, Does.Contain("\"remember\":true"));
            Assert.That(final.GetProperty("result").GetProperty("stopReason").GetString(), Is.EqualTo("end_turn"));
        }
    }

    /// <summary>Sem resposta do cliente dentro do timeout a decisão é fail-closed:
    /// deny best-effort, nunca approve, e o turno continua até o terminal backend.</summary>
    [Test]
    public async Task PermissionFlow_TimeoutSemResposta_NuncaAprova()
    {
        var eventsCalls = 0;
        var approvalPayload = "event: approval_asked\ndata: {\"callId\":\"c-timeout\",\"toolName\":\"shell\",\"kind\":\"python\",\"argsPreview\":\"{}\",\"canRemember\":true}";
        var handler = new ScriptHttpHandler((req, body, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/rpc" && body?.Contains("chats.create") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"chatId\":\"chat-1\"}")));
            }
            if (path == "/api/v1/rpc" && body?.Contains("runs.start") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"runId\":\"run-1\"}")));
            }
            if (path.EndsWith("/stream", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}", HttpStatusCode.InternalServerError));
            }
            if (path.EndsWith("/events", StringComparison.Ordinal))
            {
                eventsCalls++;
                return Task.FromResult(JsonResponse(eventsCalls == 1
                    ? EventsResponse("running", false, 1, approvalPayload)
                    : EventsResponse("completed", true, 1)));
            }
            if (path.EndsWith("/approvals/c-timeout", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}"));
            }
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });
        var sent = new List<object>();
        var host = new AcpHost(
            new HttpClient(handler) { BaseAddress = new Uri("http://acp.test") },
            "tok", sent.Add, permissionTimeout: TimeSpan.FromMilliseconds(100));

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"initialize","params":{"protocolVersion":1}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":2,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":3,"method":"session/prompt","params":{"sessionId":"chat-1","model":"gpt-test","prompt":[{"type":"text","text":"execute"}]}}"""));
        await WaitForAsync(() => sent.Select(Wire).Any(f =>
            f.TryGetProperty("method", out var m) && m.GetString() == "session/request_permission"),
            "session/request_permission");
        await host.WaitForBackgroundAsync();

        var approvalBody = handler.Requests
            .Where(r => r.Url.EndsWith("/approvals/c-timeout", StringComparison.Ordinal))
            .Select(r => r.Body).LastOrDefault() ?? string.Empty;
        var final = sent.Select(Wire).Last(f =>
            f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
            && id.GetInt32() == 3);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(approvalBody, Does.Contain("\"decision\":\"deny\""));
            Assert.That(approvalBody, Does.Not.Contain("\"decision\":\"approve\""));
            Assert.That(final.GetProperty("result").GetProperty("stopReason").GetString(), Is.EqualTo("end_turn"));
        }
    }

    /// <summary>Um optionId fora das opções oferecidas não pode virar aprovação —
    /// resposta inválida/maliciosa é fail-closed e vira deny best-effort.</summary>
    [Test]
    public async Task PermissionFlow_OptionNaoOferecida_NuncaAprova()
    {
        var eventsCalls = 0;
        var approvalPayload = "event: approval_asked\ndata: {\"callId\":\"c-evil\",\"toolName\":\"shell\",\"kind\":\"python\",\"argsPreview\":\"{}\",\"canRemember\":false}";
        var handler = new ScriptHttpHandler((req, body, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/rpc" && body?.Contains("chats.create") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"chatId\":\"chat-1\"}")));
            }
            if (path == "/api/v1/rpc" && body?.Contains("runs.start") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"runId\":\"run-1\"}")));
            }
            if (path.EndsWith("/stream", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}", HttpStatusCode.InternalServerError));
            }
            if (path.EndsWith("/events", StringComparison.Ordinal))
            {
                eventsCalls++;
                return Task.FromResult(JsonResponse(eventsCalls == 1
                    ? EventsResponse("running", false, 1, approvalPayload)
                    : EventsResponse("completed", true, 1)));
            }
            if (path.EndsWith("/approvals/c-evil", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}"));
            }
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"initialize","params":{"protocolVersion":1}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":2,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":3,"method":"session/prompt","params":{"sessionId":"chat-1","model":"gpt-test","prompt":[{"type":"text","text":"execute"}]}}"""));
        await WaitForAsync(() => sent.Select(Wire).Any(f =>
            f.TryGetProperty("method", out var m) && m.GetString() == "session/request_permission"),
            "session/request_permission");
        var permissionId = sent.Select(Wire).First(f =>
            f.TryGetProperty("method", out var m) && m.GetString() == "session/request_permission")
            .GetProperty("id").GetString();

        await host.HandleMessageAsync(Frame(
            "{\"jsonrpc\":\"2.0\",\"id\":" + JsonSerializer.Serialize(permissionId)
            + ",\"result\":{\"outcome\":{\"outcome\":\"selected\",\"optionId\":\"allow-always\"}}}"));
        await host.WaitForBackgroundAsync();

        var approvalBody = handler.Requests
            .Where(r => r.Url.EndsWith("/approvals/c-evil", StringComparison.Ordinal))
            .Select(r => r.Body).LastOrDefault() ?? string.Empty;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(approvalBody, Does.Contain("\"decision\":\"deny\""));
            Assert.That(approvalBody, Does.Not.Contain("\"decision\":\"approve\""));
        }
    }

    /// <summary>_meta é reservado pelo ACP: não pode virar canal implícito de seleção de modelo.</summary>
    [Test]
    public async Task Prompt_MetaModel_EhIgnoradoEResolveCatalogo()
    {
        var handler = new ScriptHttpHandler((req, body, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/rpc" && body?.Contains("chats.create") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"chatId\":\"chat-1\"}")));
            }
            if (path == "/api/v1/models/base")
            {
                return Task.FromResult(JsonResponse("{\"data\":[{\"id\":\"catalog-model\"}]}"));
            }
            if (path == "/api/v1/rpc" && body?.Contains("runs.start") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"runId\":\"run-1\"}")));
            }
            if (path.EndsWith("/stream", StringComparison.Ordinal))
            {
                const string sse = "event: status\ndata: {\"status\":\"completed\"}\n\n";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                });
            }
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":2,"method":"session/prompt","params":{"sessionId":"chat-1","_meta":{"model":"meta-model"},"prompt":[{"type":"text","text":"oi"}]}}"""));
        await host.WaitForBackgroundAsync();

        var start = handler.Requests.Last(r => r.Body.Contains("runs.start", StringComparison.Ordinal));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(start.Body, Does.Contain("\"model\":\"catalog-model\""));
            Assert.That(start.Body, Does.Not.Contain("meta-model"));
        }
    }

    /// <summary>Cancel antes do runId não abandona a run: quando o start responde,
    /// o adaptador para o runId recém-criado antes de responder cancelled.</summary>
    [Test]
    public async Task Cancelamento_AntesDoRunId_ParaRunQuandoStartCompleta()
    {
        var runStartSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new ScriptHttpHandler((req, body, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/rpc" && body?.Contains("chats.create") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"chatId\":\"chat-1\"}")));
            }
            if (path == "/api/v1/rpc" && body?.Contains("runs.start") == true)
            {
                runStartSeen.TrySetResult();
                return Task.Run(async () =>
                {
                    await Task.Delay(120, ct);
                    return JsonResponse(RpcResult("{\"runId\":\"run-late\"}"));
                }, ct);
            }
            if (path.EndsWith("/stop", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}"));
            }
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"initialize","params":{"protocolVersion":1}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":2,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":3,"method":"session/prompt","params":{"sessionId":"chat-1","model":"gpt-test","prompt":[{"type":"text","text":"execute"}]}}"""));
        await runStartSeen.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await host.HandleMessageAsync(Frame(
            """{"method":"session/cancel","params":{"sessionId":"chat-1"}}"""));
        await host.WaitForBackgroundAsync();

        var final = sent.Select(Wire).Last(f =>
            f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
            && id.GetInt32() == 3);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(handler.Requests.Any(r =>
                r.Method == "POST" && r.Url.EndsWith("/runs/run-late/stop", StringComparison.Ordinal)), Is.True);
            Assert.That(final.GetProperty("result").GetProperty("stopReason").GetString(), Is.EqualTo("cancelled"));
        }
    }

    /// <summary>Run failed vira erro JSON-RPC -32603; nunca uma PromptResponse
    /// com stopReason fora do enum ACP.</summary>
    [Test]
    public async Task Prompt_RunFailed_RetornaErroSemStopReasonError()
    {
        const string sse = "data: {\"error\":\"falha sanitizada do provider\"}\n\n";
        var handler = new ScriptHttpHandler((req, body, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/rpc" && body?.Contains("chats.create") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"chatId\":\"chat-1\"}")));
            }
            if (path == "/api/v1/rpc" && body?.Contains("runs.start") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"runId\":\"run-1\"}")));
            }
            if (path.EndsWith("/stream", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                });
            }
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"initialize","params":{"protocolVersion":1}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":2,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":3,"method":"session/prompt","params":{"sessionId":"chat-1","model":"gpt-test","prompt":[{"type":"text","text":"execute"}]}}"""));
        await host.WaitForBackgroundAsync();

        var final = sent.Select(Wire).Last(f =>
            f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
            && id.GetInt32() == 3);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.GetProperty("error").GetProperty("code").GetInt32(), Is.EqualTo(-32603));
            Assert.That(final.GetProperty("error").GetProperty("message").GetString(), Does.Contain("falha sanitizada"));
            Assert.That(final.TryGetProperty("result", out _), Is.False);
            Assert.That(final.GetRawText(), Does.Not.Contain("stopReason"));
        }
    }

    /// <summary>Depois de session/cancel, mesmo uma falha não-cancellation do transporte
    /// não pode transformar a response original em erro: o contrato terminal é cancelled.</summary>
    [Test]
    public async Task Cancelamento_ComFalhaDeTransporte_RetornaCancelled()
    {
        var eventsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new ScriptHttpHandler((req, body, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/rpc" && body?.Contains("chats.create") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"chatId\":\"chat-1\"}")));
            }
            if (path == "/api/v1/rpc" && body?.Contains("runs.start") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"runId\":\"run-1\"}")));
            }
            if (path.EndsWith("/stream", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}", HttpStatusCode.InternalServerError));
            }
            if (path.EndsWith("/events", StringComparison.Ordinal))
            {
                eventsStarted.TrySetResult();
                return Task.Run(async () =>
                {
                    await Task.Delay(120, ct);
                    return JsonResponse("{}", HttpStatusCode.InternalServerError);
                }, ct);
            }
            if (path.EndsWith("/stop", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}"));
            }
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"initialize","params":{"protocolVersion":1}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":2,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":3,"method":"session/prompt","params":{"sessionId":"chat-1","model":"gpt-test","prompt":[{"type":"text","text":"execute"}]}}"""));
        await eventsStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await host.HandleMessageAsync(Frame(
            """{"method":"session/cancel","params":{"sessionId":"chat-1"}}"""));
        await host.WaitForBackgroundAsync();

        var final = sent.Select(Wire).Last(f =>
            f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
            && id.GetInt32() == 3);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.TryGetProperty("result", out var result), Is.True);
            Assert.That(result.GetProperty("stopReason").GetString(), Is.EqualTo("cancelled"));
        }
    }

    /// <summary>Shutdown em EOF/desconexão para a run ativa best-effort e nunca aprova nada.</summary>
    [Test]
    public async Task Shutdown_ComRunAtiva_ChamaStopBestEffort()
    {
        var eventsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new ScriptHttpHandler((req, body, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/rpc" && body?.Contains("chats.create") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"chatId\":\"chat-1\"}")));
            }
            if (path == "/api/v1/rpc" && body?.Contains("runs.start") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"runId\":\"run-1\"}")));
            }
            if (path.EndsWith("/stream", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}", HttpStatusCode.InternalServerError));
            }
            if (path.EndsWith("/events", StringComparison.Ordinal))
            {
                eventsStarted.TrySetResult();
                return Task.Run(async () =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    return JsonResponse("{}");
                }, ct);
            }
            if (path.EndsWith("/stop", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}"));
            }
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"initialize","params":{"protocolVersion":1}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":2,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":3,"method":"session/prompt","params":{"sessionId":"chat-1","model":"gpt-test","prompt":[{"type":"text","text":"execute"}]}}"""));
        await eventsStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await host.ShutdownAsync();

        Assert.That(handler.Requests.Any(r =>
            r.Method == "POST" && r.Url.EndsWith("/runs/run-1/stop", StringComparison.Ordinal)), Is.True);
    }

    /// <summary>$/cancel_request com o id da request de prompt ativa equivale a session/cancel.</summary>
    [Test]
    public async Task CancelRequestDoPrompt_CancelaTurnoAtivo()
    {
        var runStartSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new ScriptHttpHandler((req, body, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/rpc" && body?.Contains("chats.create") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"chatId\":\"chat-1\"}")));
            }
            if (path == "/api/v1/rpc" && body?.Contains("runs.start") == true)
            {
                runStartSeen.TrySetResult();
                return Task.Run(async () =>
                {
                    await Task.Delay(100, ct);
                    return JsonResponse(RpcResult("{\"runId\":\"run-1\"}"));
                }, ct);
            }
            if (path.EndsWith("/stop", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}"));
            }
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":3,"method":"session/prompt","params":{"sessionId":"chat-1","model":"gpt-test","prompt":[{"type":"text","text":"execute"}]}}"""));
        await runStartSeen.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await host.HandleMessageAsync(Frame(
            """{"method":"$/cancel_request","params":{"requestId":3}}"""));
        await host.WaitForBackgroundAsync();

        var final = sent.Select(Wire).Last(f =>
            f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
            && id.GetInt32() == 3);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.GetProperty("result").GetProperty("stopReason").GetString(), Is.EqualTo("cancelled"));
            Assert.That(handler.Requests.Any(r => r.Url.EndsWith("/runs/run-1/stop", StringComparison.Ordinal)), Is.True);
        }
    }

    /// <summary>Cancelamento durante permissão é fail-closed: stop + deny best-effort,
    /// e a response original do prompt é cancelled.</summary>
    [Test]
    public async Task Cancelamento_DurantePermissao_NuncaAprovaERespondeCancelled()
    {
        var eventsCalls = 0;
        var toolPayload = "event: tool_call\ndata: {\"id\":\"c1\",\"name\":\"shell\",\"argsPreview\":\"{}\"}";
        var approvalPayload = "event: approval_asked\ndata: {\"callId\":\"c1\",\"toolName\":\"shell\",\"kind\":\"python\",\"argsPreview\":\"{}\",\"canRemember\":true}";
        var handler = new ScriptHttpHandler((req, body, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/rpc" && body?.Contains("chats.create") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"chatId\":\"chat-1\"}")));
            }
            if (path == "/api/v1/rpc" && body?.Contains("runs.start") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"runId\":\"run-1\"}")));
            }
            if (path.EndsWith("/stream", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}", HttpStatusCode.InternalServerError));
            }
            if (path.EndsWith("/events", StringComparison.Ordinal))
            {
                eventsCalls++;
                return Task.FromResult(JsonResponse(eventsCalls == 1
                    ? EventsResponse("running", false, 2, toolPayload, approvalPayload)
                    : EventsResponse("stopped", true, 2)));
            }
            if (path.EndsWith("/stop", StringComparison.Ordinal)
                || path.EndsWith("/approvals/c1", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}"));
            }
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"initialize","params":{"protocolVersion":1,"clientCapabilities":{}}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":2,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":3,"method":"session/prompt","params":{"sessionId":"chat-1","model":"gpt-test","prompt":[{"type":"text","text":"execute"}]}}"""));
        await WaitForAsync(() => sent.Select(Wire).Any(f =>
            f.TryGetProperty("method", out var m) && m.GetString() == "session/request_permission"),
            "session/request_permission");
        var permissionId = sent.Select(Wire).First(f =>
            f.TryGetProperty("method", out var m) && m.GetString() == "session/request_permission")
            .GetProperty("id").GetString();

        await host.HandleMessageAsync(Frame(
            """{"jsonrpc":"2.0","method":"session/cancel","params":{"sessionId":"chat-1"}}"""));
        await host.WaitForBackgroundAsync();

        var final = sent.Select(Wire).Last(f =>
            f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
            && id.GetInt32() == 3);
        var stopRequested = handler.Requests.Any(r => r.Url.EndsWith("/stop", StringComparison.Ordinal));
        var approvalBody = handler.Requests
            .Where(r => r.Url.EndsWith("/approvals/c1", StringComparison.Ordinal))
            .Select(r => r.Body).LastOrDefault() ?? string.Empty;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stopRequested, Is.True);
            Assert.That(approvalBody, Does.Contain("\"decision\":\"deny\""));
            Assert.That(approvalBody, Does.Not.Contain("\"decision\":\"approve\""));
            Assert.That(final.GetProperty("result").GetProperty("stopReason").GetString(), Is.EqualTo("cancelled"));
            var cancelRequestIds = sent.Select(Wire)
                .Where(f => f.TryGetProperty("method", out var m) && m.GetString() == "$/cancel_request")
                .Select(f => f.GetProperty("params").GetProperty("requestId").GetString())
                .ToArray();
            Assert.That(cancelRequestIds, Is.Not.Empty);
            Assert.That(cancelRequestIds, Is.All.EqualTo(permissionId));
        }
    }

    /// <summary>Frame inválido com method presente não pode completar um pedido de permissão.</summary>
    [Test]
    public async Task PermissionFlow_ResponseComMethodNaoCompletaPedido()
    {
        var eventsCalls = 0;
        var approvalPayload = "event: approval_asked\ndata: {\"callId\":\"c-shape\",\"toolName\":\"shell\",\"kind\":\"python\",\"argsPreview\":\"{}\",\"canRemember\":false}";
        var handler = new ScriptHttpHandler((req, body, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/rpc" && body?.Contains("chats.create") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"chatId\":\"chat-1\"}")));
            }
            if (path == "/api/v1/rpc" && body?.Contains("runs.start") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"runId\":\"run-1\"}")));
            }
            if (path.EndsWith("/stream", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}", HttpStatusCode.InternalServerError));
            }
            if (path.EndsWith("/events", StringComparison.Ordinal))
            {
                eventsCalls++;
                return Task.FromResult(JsonResponse(eventsCalls == 1
                    ? EventsResponse("running", false, 1, approvalPayload)
                    : EventsResponse("completed", true, 1)));
            }
            if (path.EndsWith("/approvals/c-shape", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}"));
            }
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"initialize","params":{"protocolVersion":1}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":2,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":3,"method":"session/prompt","params":{"sessionId":"chat-1","model":"gpt-test","prompt":[{"type":"text","text":"execute"}]}}"""));
        await WaitForAsync(() => sent.Select(Wire).Any(f =>
            f.TryGetProperty("method", out var m) && m.GetString() == "session/request_permission"),
            "session/request_permission");
        var permissionId = sent.Select(Wire).First(f =>
            f.TryGetProperty("method", out var m) && m.GetString() == "session/request_permission")
            .GetProperty("id").GetString();

        await host.HandleMessageAsync(Frame(
            "{\"jsonrpc\":\"2.0\",\"method\":null,\"id\":" + JsonSerializer.Serialize(permissionId)
            + ",\"result\":{\"outcome\":{\"outcome\":\"selected\",\"optionId\":\"allow-once\"}}}"));
        await host.HandleMessageAsync(Frame(
            "{\"id\":" + JsonSerializer.Serialize(permissionId)
            + ",\"result\":{\"outcome\":{\"outcome\":\"selected\",\"optionId\":\"allow-once\"}}}"));
        await host.HandleMessageAsync(Frame(
            "{\"jsonrpc\":\"2.0\",\"id\":" + JsonSerializer.Serialize(permissionId)
            + ",\"result\":{\"outcome\":{\"outcome\":\"selected\",\"optionId\":\"reject-once\"}}}"));
        await host.WaitForBackgroundAsync();

        var approvalBody = handler.Requests
            .Where(r => r.Url.EndsWith("/approvals/c-shape", StringComparison.Ordinal))
            .Select(r => r.Body).LastOrDefault() ?? string.Empty;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(approvalBody, Does.Contain("\"decision\":\"deny\""));
            Assert.That(approvalBody, Does.Not.Contain("\"decision\":\"approve\""));
        }
    }

    /// <summary>Cancelamento depois da resposta do cliente impede que uma aprovação ainda seja encaminhada.</summary>
    [Test]
    public async Task PermissionFlow_CancelamentoAposResposta_NaoEncaminhaApprove()
    {
        var eventsCalls = 0;
        var approvalPostStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var approvalTransportCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var approvalPayload = "event: approval_asked\ndata: {\"callId\":\"c-race\",\"toolName\":\"shell\",\"kind\":\"python\",\"argsPreview\":\"{}\",\"canRemember\":false}";
        var handler = new ScriptHttpHandler((req, body, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/rpc" && body?.Contains("chats.create") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"chatId\":\"chat-1\"}")));
            }
            if (path == "/api/v1/rpc" && body?.Contains("runs.start") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"runId\":\"run-1\"}")));
            }
            if (path.EndsWith("/stream", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}", HttpStatusCode.InternalServerError));
            }
            if (path.EndsWith("/events", StringComparison.Ordinal))
            {
                eventsCalls++;
                return Task.FromResult(JsonResponse(eventsCalls == 1
                    ? EventsResponse("running", false, 1, approvalPayload)
                    : EventsResponse("stopped", true, 1)));
            }
            if (path.EndsWith("/stop", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}"));
            }
            if (path.EndsWith("/approvals/c-race", StringComparison.Ordinal))
            {
                approvalPostStarted.TrySetResult();
                return Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        approvalTransportCancelled.TrySetResult();
                        throw;
                    }
                    return JsonResponse("{}");
                }, ct);
            }
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"initialize","params":{"protocolVersion":1}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":2,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":3,"method":"session/prompt","params":{"sessionId":"chat-1","model":"gpt-test","prompt":[{"type":"text","text":"execute"}]}}"""));
        await WaitForAsync(() => sent.Select(Wire).Any(f =>
            f.TryGetProperty("method", out var m) && m.GetString() == "session/request_permission"),
            "session/request_permission");
        var permissionId = sent.Select(Wire).First(f =>
            f.TryGetProperty("method", out var m) && m.GetString() == "session/request_permission")
            .GetProperty("id").GetString();

        await host.HandleMessageAsync(Frame(
            "{\"jsonrpc\":\"2.0\",\"id\":" + JsonSerializer.Serialize(permissionId)
            + ",\"result\":{\"outcome\":{\"outcome\":\"selected\",\"optionId\":\"allow-once\"}}}"));
        await WaitForAsync(() => approvalPostStarted.Task.IsCompletedSuccessfully, "POST de aprovação");
        await host.HandleMessageAsync(Frame(
            """{"jsonrpc":"2.0","method":"session/cancel","params":{"sessionId":"chat-1"}}"""));
        await WaitForAsync(() => approvalTransportCancelled.Task.IsCompletedSuccessfully,
            "cancelamento do transporte da aprovação");
        await host.WaitForBackgroundAsync();

        var final = sent.Select(Wire).Last(f =>
            f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
            && id.GetInt32() == 3);
        Assert.That(final.GetProperty("result").GetProperty("stopReason").GetString(), Is.EqualTo("cancelled"));
    }

    private sealed class ScriptHttpHandler(
        Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(
                request.Method.Method,
                request.RequestUri?.ToString() ?? string.Empty,
                body ?? string.Empty));
            return await handler(request, body, cancellationToken);
        }
    }

    private sealed record RecordedRequest(string Method, string Url, string Body);

    /// <summary>RF-001: question_asked single-select vira request_permission com
    /// uma opção por resposta + cancel; a seleção volta como approve+message.</summary>
    [Test]
    public async Task QuestionFlow_SelecionaResposta_PostAprovaComMessage()
    {
        var eventsCalls = 0;
        string? approvalBody = null;
        var questionPayload = "event: question_asked\ndata: {\"callId\":\"q1\",\"question\":\"Escolha a cor\",\"options\":[\"red\",\"blue\"],\"multiple\":false,\"tool\":\"builtin:ask_user\"}";
        var handler = new ScriptHttpHandler((req, body, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/rpc" && body?.Contains("chats.create") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"chatId\":\"chat-1\"}")));
            }
            if (path == "/api/v1/rpc" && body?.Contains("runs.start") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"runId\":\"run-1\"}")));
            }
            if (path.EndsWith("/stream", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}", HttpStatusCode.InternalServerError));
            }
            if (path.EndsWith("/events", StringComparison.Ordinal))
            {
                eventsCalls++;
                return Task.FromResult(JsonResponse(eventsCalls == 1
                    ? EventsResponse("running", false, 2, questionPayload)
                    : EventsResponse("completed", true, 2)));
            }
            if (path.EndsWith("/approvals/q1", StringComparison.Ordinal))
            {
                approvalBody = body;
                return Task.FromResult(JsonResponse("{}"));
            }
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"initialize","params":{"protocolVersion":1,"clientCapabilities":{}}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":2,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":3,"method":"session/prompt","params":{"sessionId":"chat-1","model":"gpt-test","prompt":[{"type":"text","text":"pergunta"}]}}"""));

        await WaitForAsync(() => sent.Select(Wire).Any(f =>
            f.TryGetProperty("method", out var m) && m.GetString() == "session/request_permission"),
            "session/request_permission");
        var permission = sent.Select(Wire).First(f =>
            f.TryGetProperty("method", out var m) && m.GetString() == "session/request_permission");
        var permissionParams = permission.GetProperty("params");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(permissionParams.GetProperty("toolCall").GetProperty("toolCallId").GetString(), Is.EqualTo("q1"));
            Assert.That(permissionParams.GetProperty("toolCall").GetProperty("title").GetString(), Is.EqualTo("Escolha a cor"));
            var options = permissionParams.GetProperty("options");
            Assert.That(options.GetArrayLength(), Is.EqualTo(3), "2 respostas + cancel");
            Assert.That(options[0].GetProperty("optionId").GetString(), Is.EqualTo("answer-0"));
            Assert.That(options[0].GetProperty("name").GetString(), Is.EqualTo("red"));
            Assert.That(options[1].GetProperty("optionId").GetString(), Is.EqualTo("answer-1"));
            Assert.That(options[2].GetProperty("optionId").GetString(), Is.EqualTo("cancel-question"));
            Assert.That(options[2].GetProperty("kind").GetString(), Is.EqualTo("reject_once"));
        }

        var permissionId = permission.GetProperty("id");
        await host.HandleMessageAsync(Frame(
            "{\"jsonrpc\":\"2.0\",\"id\":" + JsonSerializer.Serialize(permissionId)
            + ",\"result\":{\"outcome\":{\"outcome\":\"selected\",\"optionId\":\"answer-1\"}}}"));
        await host.WaitForBackgroundAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(approvalBody, Is.Not.Null, "resposta postada no endpoint canônico");
            Assert.That(approvalBody, Does.Contain("\"decision\":\"approve\""));
            Assert.That(approvalBody, Does.Contain("\"message\":\"blue\""));
            Assert.That(approvalBody, Does.Contain("\"remember\":false"));
        }
    }

    /// <summary>RF-001: cancelamento da pergunta vira deny — nunca resposta fabricada.</summary>
    [Test]
    public async Task QuestionFlow_Cancela_PostDenySemMessage()
    {
        var eventsCalls = 0;
        string? approvalBody = null;
        var questionPayload = "event: question_asked\ndata: {\"callId\":\"q9\",\"question\":\"Escolha\",\"options\":[\"a\"],\"multiple\":false}";
        var handler = new ScriptHttpHandler((req, body, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/rpc" && body?.Contains("chats.create") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"chatId\":\"chat-1\"}")));
            }
            if (path == "/api/v1/rpc" && body?.Contains("runs.start") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"runId\":\"run-1\"}")));
            }
            if (path.EndsWith("/stream", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}", HttpStatusCode.InternalServerError));
            }
            if (path.EndsWith("/events", StringComparison.Ordinal))
            {
                eventsCalls++;
                return Task.FromResult(JsonResponse(eventsCalls == 1
                    ? EventsResponse("running", false, 2, questionPayload)
                    : EventsResponse("completed", true, 2)));
            }
            if (path.EndsWith("/approvals/q9", StringComparison.Ordinal))
            {
                approvalBody = body;
                return Task.FromResult(JsonResponse("{}"));
            }
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"initialize","params":{"protocolVersion":1,"clientCapabilities":{}}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":2,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":3,"method":"session/prompt","params":{"sessionId":"chat-1","model":"gpt-test","prompt":[{"type":"text","text":"pergunta"}]}}"""));

        await WaitForAsync(() => sent.Select(Wire).Any(f =>
            f.TryGetProperty("method", out var m) && m.GetString() == "session/request_permission"),
            "session/request_permission");
        var permission = sent.Select(Wire).First(f =>
            f.TryGetProperty("method", out var m) && m.GetString() == "session/request_permission");
        var permissionId = permission.GetProperty("id");
        await host.HandleMessageAsync(Frame(
            "{\"jsonrpc\":\"2.0\",\"id\":" + JsonSerializer.Serialize(permissionId)
            + ",\"result\":{\"outcome\":{\"outcome\":\"selected\",\"optionId\":\"cancel-question\"}}}"));
        await host.WaitForBackgroundAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(approvalBody, Is.Not.Null);
            Assert.That(approvalBody, Does.Contain("\"decision\":\"deny\""));
            Assert.That(approvalBody, Does.Not.Contain("\"blue\""));
        }
    }

    private static async Task<(string? ApprovalBody, List<object> Sent)> ExecutaFluxoPerguntaAsync(
        string outcomeJson)
    {
        var eventsCalls = 0;
        string? approvalBody = null;
        var questionPayload = "event: question_asked\ndata: {\"callId\":\"qx\",\"question\":\"Escolha\",\"options\":[\"a\",\"b\"],\"multiple\":false}";
        var handler = new ScriptHttpHandler((req, body, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/rpc" && body?.Contains("chats.create") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"chatId\":\"chat-1\"}")));
            }
            if (path == "/api/v1/rpc" && body?.Contains("runs.start") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"runId\":\"run-1\"}")));
            }
            if (path.EndsWith("/stream", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}", HttpStatusCode.InternalServerError));
            }
            if (path.EndsWith("/events", StringComparison.Ordinal))
            {
                eventsCalls++;
                return Task.FromResult(JsonResponse(eventsCalls == 1
                    ? EventsResponse("running", false, 2, questionPayload)
                    : EventsResponse("completed", true, 2)));
            }
            if (path.EndsWith("/approvals/qx", StringComparison.Ordinal))
            {
                approvalBody = body;
                return Task.FromResult(JsonResponse("{}"));
            }
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"initialize","params":{"protocolVersion":1,"clientCapabilities":{}}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":2,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":3,"method":"session/prompt","params":{"sessionId":"chat-1","model":"gpt-test","prompt":[{"type":"text","text":"pergunta"}]}}"""));

        await WaitForAsync(() => sent.Select(Wire).Any(f =>
            f.TryGetProperty("method", out var m) && m.GetString() == "session/request_permission"),
            "session/request_permission");
        var permission = sent.Select(Wire).First(f =>
            f.TryGetProperty("method", out var m) && m.GetString() == "session/request_permission");
        var permissionId = permission.GetProperty("id");
        await host.HandleMessageAsync(Frame(
            "{\"jsonrpc\":\"2.0\",\"id\":" + JsonSerializer.Serialize(permissionId)
            + ",\"result\":" + outcomeJson + "}"));
        await host.WaitForBackgroundAsync();
        return (approvalBody, sent);
    }

    /// <summary>RF-001: outcome com índice fora do range das opções não é resposta
    /// válida — vira deny, nunca approve fabricado.</summary>
    [Test]
    public async Task QuestionFlow_IndiceForaDoRange_PostDeny()
    {
        var (approvalBody, _) = await ExecutaFluxoPerguntaAsync(
            "{\"outcome\":{\"outcome\":\"selected\",\"optionId\":\"answer-9\"}}");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(approvalBody, Is.Not.Null);
            Assert.That(approvalBody, Does.Contain("\"decision\":\"deny\""));
        }
    }

    /// <summary>RF-001: outcome malformado (sem optionId) também vira deny —
    /// a cadeia de validação estrita não admite ambiguidade.</summary>
    [Test]
    public async Task QuestionFlow_OutcomeSemOptionId_PostDeny()
    {
        var (approvalBody, _) = await ExecutaFluxoPerguntaAsync(
            "{\"outcome\":{\"outcome\":\"selected\"}}");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(approvalBody, Is.Not.Null);
            Assert.That(approvalBody, Does.Contain("\"decision\":\"deny\""));
        }
    }

    /// <summary>RF-002: pergunta de texto livre degrada em nota visível — nenhum
    /// request_permission é fabricado para forma que o ACP v1 não representa.</summary>
    [Test]
    public async Task QuestionFlow_TextoLivre_DegradaSemPermissao()
    {
        var questionPayload = "event: question_asked\ndata: {\"callId\":\"qf\",\"question\":\"Descreva o objetivo\",\"options\":[],\"multiple\":false}";
        var handler = new ScriptHttpHandler((req, body, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/rpc" && body?.Contains("chats.create") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"chatId\":\"chat-1\"}")));
            }
            if (path == "/api/v1/rpc" && body?.Contains("runs.start") == true)
            {
                return Task.FromResult(JsonResponse(RpcResult("{\"runId\":\"run-1\"}")));
            }
            if (path.EndsWith("/stream", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("{}", HttpStatusCode.InternalServerError));
            }
            if (path.EndsWith("/events", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(EventsResponse("completed", true, 2, questionPayload)));
            }
            return Task.FromResult(JsonResponse("{}", HttpStatusCode.NotFound));
        });
        var sent = new List<object>();
        var host = NewHost(handler, sent);

        await host.HandleMessageAsync(Frame(
            """{"id":1,"method":"initialize","params":{"protocolVersion":1,"clientCapabilities":{}}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":2,"method":"session/new","params":{"cwd":"/tmp/proj","mcpServers":[]}}"""));
        await host.HandleMessageAsync(Frame(
            """{"id":3,"method":"session/prompt","params":{"sessionId":"chat-1","model":"gpt-test","prompt":[{"type":"text","text":"pergunta"}]}}"""));
        await host.WaitForBackgroundAsync();

        var frames = sent.Select(Wire).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(frames.Any(f =>
                f.TryGetProperty("method", out var m) && m.GetString() == "session/request_permission"),
                Is.False, "texto livre nunca vira permissão fabricada");
            Assert.That(frames.Any(f =>
                f.TryGetProperty("method", out var m) && m.GetString() == "session/update"
                && f.ToString().Contains("web UI")),
                Is.True, "nota de degradação visível");
        }
    }

}
