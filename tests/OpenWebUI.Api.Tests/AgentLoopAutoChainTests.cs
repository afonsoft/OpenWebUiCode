using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261019-run-autonomy-continue RF-002/RF-004: run em modo
/// <c>build</c> + preset <c>always-allow</c> que bate o teto de steps
/// (<c>u:{id}:agentLoop.maxRounds</c>) com trabalho pendente cria uma run
/// filha (<c>ParentRunId</c> + <c>meta.autoChain {index,of}</c>) sem input
/// do usuário — limitada por <c>agentLoop.maxAutoChain</c>. Sem chain em
/// <c>autoChain=false</c>, preset≠always-allow ou modo≠build. O mock
/// (HttpListener) faz de Ollama: emite <c>builtin:todo_write</c>/
/// <c>builtin:file_read</c> até a última mensagem ser role=tool.
/// </summary>
[TestFixture, IsolateEnvironment]
[NonParallelizable]
public class AgentLoopAutoChainTests
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;
    private string _mockBase = null!;
    private string _userId = null!;
    private HttpListener _mock = null!;
    private CancellationTokenSource _mockCts = null!;

    private const int LargeHttpOutputChars = 60_000;

    /// <summary>Tool call emitido enquanto a última mensagem não é role=tool.</summary>
    private volatile string _emit = "todo_write";

    /// <summary>Quantas requests não-advisor ainda emitem <c>todo_write</c> no modo todo_then_read.</summary>
    private volatile int _todoEmitsLeft = 0;

    /// <summary>Delay one-shot (ms) aplicado à próxima request /api/chat.</summary>
    private volatile int _firstDelayMs = 0;

    /// <summary>Quantas respostas truncadas ainda serão emitidas no modo length_burst.</summary>
    private volatile int _lengthResponsesLeft;

    /// <summary>Quando true, a correção estruturada fake devolve JSON válido.</summary>
    private volatile bool _structuredCorrectionValid = true;

    /// <summary>Hits recebidos pelo endpoint fake de tool HTTP customizada.</summary>
    private int _customToolHits;

    /// <summary>Bodies recebidos pelo mock em <c>/api/chat</c> (inspeção de notas).</summary>
    private readonly ConcurrentBag<string> _bodies = new();

    private static int CountRoleToolMessages(string body)
    {
        var count = 0;
        var searchAt = 0;
        while ((searchAt = body.IndexOf(
            "\"role\":\"tool\"", searchAt, StringComparison.Ordinal)) >= 0)
        {
            count++;
            searchAt += 10;
        }
        return count;
    }

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-chain-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", $"Data Source={_dbPath}");
        var previousDeferred = Environment.GetEnvironmentVariable("BuiltinTools__Deferred");
        try
        {
            Environment.SetEnvironmentVariable("BuiltinTools__Deferred", "file_list,lsp_rename");
            _factory = new WebApplicationFactory<Program>();
            _client = _factory.CreateClient();
        }
        finally
        {
            Environment.SetEnvironmentVariable("BuiltinTools__Deferred", previousDeferred);
        }
        _mockBase = StartMock();

        var admin = await SignUpAsync("Admin", "admin@chain.local");
        _userId = admin.User.Id;
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", admin.Token);
        var config = AdminConfig.Default with { DefaultUserRole = "user" };
        var updated = await _client.PostAsJsonAsync("/api/v1/auths/admin/config", config);
        Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await updated.Content.ReadAsStringAsync());

        var connResponse = await _client.PostAsJsonAsync(
            "/api/v1/configs/connections", new ConnectionsConfig([_mockBase], [], []));
        Assert.That(connResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _mockCts.Cancel();
        _mock.Stop();
        _client.Dispose();
        _factory.Dispose();
        if (File.Exists(_dbPath))
        {
            TestInfra.DeleteDb(_dbPath);
        }
        try
        {
            var dir = Path.Join(AppContext.BaseDirectory, "..", "..", "..", "..",
                "..", "src", "OpenWebUI.Api", "data", "workspaces", _userId);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException)
        {
            // Limpeza best-effort — data/ é ignorada pelo git.
        }
    }

    private string StartMock()
    {
        var random = new Random();
        var port = 0;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            port = random.Next(40000, 60000);
            _mock = new HttpListener();
            _mock.Prefixes.Add($"http://localhost:{port}/");
            try
            {
                _mock.Start();
                break;
            }
            catch (HttpListenerException)
            {
                _mock.Close();
            }
        }
        if (!_mock.IsListening)
        {
            throw new InvalidOperationException("Nenhuma porta livre para o mock.");
        }
        _mockCts = new CancellationTokenSource();
        _ = Task.Run(() => MockLoopAsync(_mockCts.Token));
        return $"http://localhost:{port}";
    }

    private async Task MockLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _mock.GetContextAsync();
            }
            catch (HttpListenerException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            string body = string.Empty;
            if (ctx.Request.HasEntityBody)
            {
                using var reader = new StreamReader(ctx.Request.InputStream);
                body = await reader.ReadToEndAsync(ct);
            }

            var path = ctx.Request.Url!.AbsolutePath;
            string json;
            if (path == "/tool-hit")
            {
                Interlocked.Increment(ref _customToolHits);
                json = "{\"ok\":true}";
            }
            else if (path == "/tool-hit-big")
            {
                Interlocked.Increment(ref _customToolHits);
                json = new string('x', LargeHttpOutputChars);
            }
            else if (path == "/api/tags")
            {
                json = "{\"models\":[{\"model\":\"fake:1\",\"name\":\"fake:1\"},{\"model\":\"qwen3:1\",\"name\":\"qwen3:1\"},{\"model\":\"qwen3-object:1\",\"name\":\"qwen3-object:1\"}]}";
            }
            else if (path == "/api/chat")
            {
                _bodies.Add(body);
                // Delay one-shot: garante janela para o teste inserir a
                // steer antes da primeira fronteira de round.
                var delay = Interlocked.Exchange(ref _firstDelayMs, 0);
                if (delay > 0)
                {
                    await Task.Delay(delay, ct);
                }
                // Revisões do RunAdvisorService levam o system prompt
                // "run advisor watching…" — respondidas com texto numa
                // única request (não consomem os emits da run).
                if (body.Contains("run advisor watching", StringComparison.Ordinal))
                {
                    json = "{\"message\":{\"role\":\"assistant\",\"content\":\"resposta final\"}}";
                }
                else if (body.Contains("action_to_classify", StringComparison.Ordinal))
                {
                    json = "{\"message\":{\"role\":\"assistant\",\"content\":\"{\\\"decision\\\":\\\"deny\\\",\\\"reason\\\":\\\"perigoso\\\"}\"},\"done\":true}";
                }
                else if (body.Contains(
                    "previous final answer did not satisfy",
                    StringComparison.Ordinal))
                {
                    json = _structuredCorrectionValid
                        ? """{"message":{"role":"assistant","content":"{\"summary\":\"corrigido\"}"},"done":true}"""
                        : """{"message":{"role":"assistant","content":"ainda prosa"},"done":true}""";
                }
                else if (_emit == "structured_valid")
                {
                    json = """{"message":{"role":"assistant","content":"{\"summary\":\"valido\"}"},"done":true}""";
                }
                else if (_emit == "length_burst")
                {
                    // Resposta NDJSON truncada seguida de resposta final:
                    // exercita o wiring durável do executor sem tool calls.
                    var lengthLeft = Interlocked.Decrement(ref _lengthResponsesLeft);
                    json = lengthLeft >= 0
                        ? "{\"message\":{\"role\":\"assistant\",\"content\":\"parte truncada\"},\"done\":true,\"done_reason\":\"length\"}"
                        : "{\"message\":{\"role\":\"assistant\",\"content\":\" final\"},\"done\":true,\"done_reason\":\"stop\"}";
                }
                else if (_emit == "length_tool_truncated")
                {
                    // A resposta truncada não é um crédito consumível: requests
                    // concorrentes do harness/advisor não podem esgotar o modo
                    // antes da run alvo. Depois da observação corretiva (role=tool),
                    // o mock encerra em texto.
                    json = CountRoleToolMessages(body) == 0
                        ? """{"message":{"role":"assistant","content":"","tool_calls":[{"id":"call-trunc","function":{"name":"builtin:file_write","arguments":"{\"path\":\"a.txt\",\"content\":\"abc"}}]},"done":true,"done_reason":"length"}"""
                        : """{"message":{"role":"assistant","content":"recuperado"},"done":true,"done_reason":"stop"}""";
                }
                else if (_emit == "deferred_reissue")
                {
                    // Blind call → observação de schema-load → reemissão da
                    // mesma chamada; só depois da segunda tool_result o mock
                    // encerra em texto.
                    var toolResults = CountRoleToolMessages(body);
                    json = toolResults < 2
                        ? """{"message":{"role":"assistant","content":"","tool_calls":[{"id":"call-list","function":{"name":"builtin:file_list","arguments":{}}}]}}"""
                        : """{"message":{"role":"assistant","content":"reemitiu e concluiu"},"done":true,"done_reason":"stop"}""";
                }
                else if (_emit == "deferred_malformed")
                {
                    json = CountRoleToolMessages(body) == 0
                        ? """{"message":{"role":"assistant","content":"","tool_calls":[{"id":"call-bad","function":{"name":"builtin:file_list","arguments":"{\"path\":"}}]}}"""
                        : """{"message":{"role":"assistant","content":"malformado observado"},"done":true,"done_reason":"stop"}""";
                }
                else if (_emit == "deferred_invalid_args")
                {
                    json = CountRoleToolMessages(body) == 0
                        ? """{"message":{"role":"assistant","content":"","tool_calls":[{"id":"call-invalid","function":{"name":"builtin:lsp_rename","arguments":{}}}]}}"""
                        : """{"message":{"role":"assistant","content":"validação observada"},"done":true,"done_reason":"stop"}""";
                }
                else if (_emit == "deferred_reissue_invalid")
                {
                    // Primeira blind call válida carrega file_list; a reemissão
                    // propositalmente viola o schema já carregado e deve bater
                    // na validação central antes de executar.
                    var toolResults = CountRoleToolMessages(body);
                    json = toolResults switch
                    {
                        0 => """{"message":{"role":"assistant","content":"","tool_calls":[{"id":"call-load-list","function":{"name":"builtin:file_list","arguments":{}}}]}}""",
                        1 => """{"message":{"role":"assistant","content":"","tool_calls":[{"id":"call-invalid-list","function":{"name":"builtin:file_list","arguments":{"path":42}}}]}}""",
                        _ => """{"message":{"role":"assistant","content":"validação central observada"},"done":true,"done_reason":"stop"}""",
                    };
                }
                else if (_emit == "schema_invalid_shell")
                {
                    json = CountRoleToolMessages(body) == 0
                        ? """{"message":{"role":"assistant","content":"","tool_calls":[{"id":"call-schema-shell","function":{"name":"builtin:shell_exec","arguments":{"command":"printf schema-invalid > schema-invalid.txt","background":"true"}}}]}}"""
                        : """{"message":{"role":"assistant","content":"schema shell observado"},"done":true,"done_reason":"stop"}""";
                }
                else if (_emit == "schema_double_encoded_write")
                {
                    json = CountRoleToolMessages(body) == 0
                        ? """{"message":{"role":"assistant","content":"","tool_calls":[{"id":"call-schema-encoded","function":{"name":"builtin:file_write","arguments":"{\"path\":\"double-encoded-valid.txt\",\"content\":\"ok\"}"}}]}}"""
                        : """{"message":{"role":"assistant","content":"double-encoded observado"},"done":true,"done_reason":"stop"}""";
                }
                else if (_emit == "schema_invalid_custom")
                {
                    json = CountRoleToolMessages(body) == 0
                        ? """{"message":{"role":"assistant","content":"","tool_calls":[{"id":"call-schema-custom","function":{"name":"schema_custom","arguments":{}}}]}}"""
                        : """{"message":{"role":"assistant","content":"schema custom observado"},"done":true,"done_reason":"stop"}""";
                }
                else if (_emit == "schema_valid_custom_big")
                {
                    json = CountRoleToolMessages(body) == 0
                        ? """{"message":{"role":"assistant","content":"","tool_calls":[{"id":"call-schema-custom-big","function":{"name":"schema_custom","arguments":{"query":"grande"}}}]}}"""
                        : """{"message":{"role":"assistant","content":"schema custom grande observado"},"done":true,"done_reason":"stop"}""";
                }
                else
                {
                    // Emite tool_call enquanto houver tools anunciadas e a
                    // última mensagem não for o resultado de uma tool —
                    // depois, texto. No último round (lastStep) o pipeline
                    // remove as tools → texto → HitStepCap. No modo
                    // "todo_then_read" só as primeiras requests emitem
                    // todo_write (evita o reset do budget de nudges).
                    var hasTools = body.Contains("\"tools\"", StringComparison.Ordinal);
                    var lastRole = body.LastIndexOf("\"role\":\"", StringComparison.Ordinal);
                    // A nota efêmera <context_usage> (SPEC-20261102 RF-008)
                    // senta no fim do request — a mensagem efetiva é a
                    // anterior a ela. No JSON ela chega escapada como
                    // \<context_usage\> — "context_usage" basta.
                    if (lastRole >= 0
                        && body.AsSpan(lastRole).StartsWith(
                            "\"role\":\"system\"", StringComparison.Ordinal)
                        && body.Contains("context_usage", StringComparison.Ordinal))
                    {
                        lastRole = body.LastIndexOf(
                            "\"role\":\"", lastRole - 1, StringComparison.Ordinal);
                    }
                    var lastIsTool = lastRole >= 0
                        && body.AsSpan(lastRole).StartsWith(
                            "\"role\":\"tool\"", StringComparison.Ordinal);
                    var emit = _emit;
                    if (hasTools && !lastIsTool
                        && _emit is "goal_flow" or "goal_never_complete")
                    {
                        emit = _emit == "goal_never_complete"
                            ? "goal_set"
                            : body.Contains("Stop attempt intercepted",
                                StringComparison.Ordinal)
                                ? "goal_complete"
                                : "goal_set";
                    }
                    if (hasTools && !lastIsTool
                        && _emit is "todo_then_read" or "nc_then_read")
                    {
                        var first = Interlocked.Decrement(ref _todoEmitsLeft) >= 0;
                        emit = _emit == "todo_then_read"
                            ? (first ? "todo_write" : "file_read")
                            : (first ? "new_context" : "file_read");
                    }
                    json = hasTools && !lastIsTool
                        ? emit switch
                        {
                            "file_read" => "{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"call-fr\",\"function\":{\"name\":\"builtin:file_read\",\"arguments\":{\"path\":\"x.txt\"}}}]}}",
                            "new_context" => "{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"call-nc\",\"function\":{\"name\":\"builtin:new_context\",\"arguments\":{}}}]}}",
                            "ask_senha" => "{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"call-ask\",\"function\":{\"name\":\"builtin:ask_user\",\"arguments\":{\"question\":\"Qual a senha do sudo?\"}}}]}}",
                            "ask_plain" => "{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"call-ask\",\"function\":{\"name\":\"builtin:ask_user\",\"arguments\":{\"question\":\"Posso seguir com a tarefa?\"}}}]}}",
                            "eval_create" => "{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"call-eval\",\"function\":{\"name\":\"builtin:eval_harness\",\"arguments\":{\"op\":\"create_run\",\"datasetId\":\"eval-ds-security\",\"modelId\":\"fake:1\",\"k\":1}}}]}}",
                            "delivery_push" => "{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"call-delivery-push\",\"function\":{\"name\":\"builtin:delivery_scm\",\"arguments\":{\"action\":\"push\"}}}]}}",
                            "dev_pipeline_answer" => "{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"call-gate\",\"function\":{\"name\":\"builtin:dev_pipeline\",\"arguments\":{\"op\":\"answer\",\"pipeline_id\":\"dp-security\",\"approved\":true}}}]}}",
                            "goal_set" => "{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"call-goal-set\",\"function\":{\"name\":\"builtin:goal\",\"arguments\":{\"action\":\"set\",\"goal\":\"concluir a entrega\",\"maxContinuations\":2}}}]}}",
                            "goal_complete" => "{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"call-goal-complete\",\"function\":{\"name\":\"builtin:goal\",\"arguments\":{\"action\":\"complete\",\"evidence\":\"entrega validada\"}}}]}}",
                            "file_write_smart" => "{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"call-smart\",\"function\":{\"name\":\"builtin:file_write\",\"arguments\":{\"path\":\"smart.txt\",\"content\":\"x\"}}}]}}",
                            "file_write_external" => "{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"call-external\",\"function\":{\"name\":\"builtin:file_write\",\"arguments\":{\"path\":\"/tmp/owui-gate-external-denied.txt\",\"content\":\"x\"}}}]}}",
                            _ => "{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"call-todo\",\"function\":{\"name\":\"builtin:todo_write\",\"arguments\":{\"todos\":[{\"content\":\"tarefa pendente\",\"status\":\"pending\"}]}}}]}}",
                        }
                        : "{\"message\":{\"role\":\"assistant\",\"content\":\"resposta final\"}}";
                }
            }
            else
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                continue;
            }

            var bytes = Encoding.UTF8.GetBytes(json);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(bytes, ct);
            ctx.Response.Close();
        }
    }

    private async Task<AuthResponse> SignUpAsync(string name, string email)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/auths/signup", new SignUpRequest(name, email, "senha123"));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    /// <summary>Chat em modo build + preset informado (binding fake de repo).</summary>
    private async Task<ChatResponse> CriarChatBuildAsync(string preset = "always-allow")
    {
        var created = await _client.PostAsJsonAsync(
            "/api/v1/chats/", new ChatUpsertRequest("Chat chain", ["fake:1"], []));
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await created.Content.ReadAsStringAsync());
        var chat = (await created.Content.ReadFromJsonAsync<ChatResponse>())!;

        using (var scope = _factory.Services.CreateScope())
        {
            var config = scope.ServiceProvider.GetRequiredService<ConfigService>();
            await config.SetAsync(
                $"chat:{chat.Id}:workspace.repo",
                new WorkspaceRepoBinding("a/b", "main", "repos/a__b", null, null),
                default);
        }
        var patched = await _client.PatchAsJsonAsync(
            $"/api/v1/chats/{chat.Id}", new ChatPatchRequest(preset, Mode: "build"));
        Assert.That(patched.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await patched.Content.ReadAsStringAsync());
        return (await patched.Content.ReadFromJsonAsync<ChatResponse>())!;
    }

    /// <summary>Chat em modo build sem binding — trabalha no scratch da conversa.</summary>
    private async Task<ChatResponse> CriarChatBuildSemRepoAsync(string preset = "always-allow")
    {
        var created = await _client.PostAsJsonAsync(
            "/api/v1/chats/", new ChatUpsertRequest("Chat gate taxonomy", ["fake:1"], []));
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await created.Content.ReadAsStringAsync());
        var chat = (await created.Content.ReadFromJsonAsync<ChatResponse>())!;
        var patched = await _client.PatchAsJsonAsync(
            $"/api/v1/chats/{chat.Id}", new ChatPatchRequest(preset, Mode: "build"));
        Assert.That(patched.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await patched.Content.ReadAsStringAsync());
        return (await patched.Content.ReadFromJsonAsync<ChatResponse>())!;
    }

    /// <summary>Payload durável do único tool_result da run.</summary>
    private async Task<string> ToolResultPayloadAsync(string runId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == runId && e.Type == RunEventWriter.Types.ToolResult)
            .OrderBy(e => e.Seq)
            .Select(e => e.PayloadJson)
            .SingleAsync();
    }

    /// <summary>Asserção comum da taxonomia segura no envelope.</summary>
    private static void AssertRuntimeError(
        string payloadJson, string expectedCode, bool expectedRetryable = false)
    {
        using var doc = JsonDocument.Parse(payloadJson);
        var error = doc.RootElement.GetProperty("result")
            .GetProperty("runtime").GetProperty("error");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error.EnumerateObject().Select(p => p.Name).ToArray(),
                Is.EquivalentTo(["code", "retryable"]));
            Assert.That(error.GetProperty("code").GetString(), Is.EqualTo(expectedCode));
            Assert.That(error.GetProperty("retryable").GetBoolean(),
                Is.EqualTo(expectedRetryable));
        }
    }

    /// <summary>Resolve o workdir real da conversa sem materializar repo fake.</summary>
    private async Task<string> WorkdirDoChatAsync(string chatId)
    {
        using var scope = _factory.Services.CreateScope();
        var repos = scope.ServiceProvider.GetRequiredService<WorkspaceRepoService>();
        return await repos.ResolveWorkdirAsync(_userId, chatId, CancellationToken.None);
    }

    /// <summary>Define os overrides do loop do agente do usuário autenticado.</summary>
    private async Task SetAgentLoopAsync(int? maxRounds, bool? autoChain, int? maxAutoChain)
    {
        var put = await _client.PutAsJsonAsync("/api/v1/configs/user/agent-loop",
            new AgentLoopPrefs(maxRounds, autoChain, maxAutoChain));
        Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await put.Content.ReadAsStringAsync());
    }

    private Task<ChatRunResponse> EnfileirarStructuredAsync(
        string chatId, string schemaMode,
        string schemaMarker = "structured-contract-e2e", params string[] toolIds) =>
        EnfileirarStructuredModelAsync(
            chatId, schemaMode, "fake:1", schemaMarker, toolIds);

    private async Task<ChatRunResponse> EnfileirarStructuredModelAsync(
        string chatId, string schemaMode, string model,
        string schemaMarker = "structured-contract-e2e", params string[] toolIds)
    {
        using var schemaDoc = JsonDocument.Parse(
            """{"type":"object","description":"schema-marker","properties":{"summary":{"type":"string"}},"required":["summary"],"additionalProperties":false}"""
                .Replace("schema-marker", schemaMarker, StringComparison.Ordinal));
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chatId}/messages",
            new EnqueueChatRunRequest(
                "implemente tudo", model,
                ToolIds: toolIds,
                OutputSchema: schemaDoc.RootElement.Clone(),
                SchemaMode: schemaMode));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
            await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ChatRunResponse>())!;
    }

    private Task<ChatRunResponse> EnfileirarAsync(string chatId, params string[] toolIds) =>
        EnfileirarModeloAsync(chatId, "fake:1", requestParams: null, toolIds: toolIds);

    private async Task<ChatRunResponse> EnfileirarModeloAsync(
        string chatId, string model,
        IReadOnlyDictionary<string, object>? requestParams = null,
        params string[] toolIds)
    {
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chatId}/messages",
            new EnqueueChatRunRequest("implemente tudo", model,
                ToolIds: toolIds, Params: requestParams));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
            await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ChatRunResponse>())!;
    }

    private string WorkspaceRootPath() =>
        Path.Join(AppContext.BaseDirectory, "..", "..", "..", "..",
            "..", "src", "OpenWebUI.Api", "data", "workspaces", _userId);

    private async Task<string> SeedCustomSchemaToolAsync(string path = "/tool-hit")
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var tool = new Tool
        {
            UserId = _userId,
            Name = "schema custom",
            SpecJson = """{"type":"function","function":{"name":"schema_custom","parameters":{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}}}""",
            Url = $"{_mockBase}{path}",
            Enabled = true,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Tools.Add(tool);
        await db.SaveChangesAsync();
        return tool.Id;
    }

    /// <summary>Aguarda a run e toda a prole encadeada chegarem a estado terminal.</summary>
    private async Task<List<ChatRun>> AguardarRunsDoChatAsync(string chatId, int minimo)
    {
        var limite = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < limite)
        {
            List<ChatRun> runs;
            using (var scope = _factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                runs = await db.ChatRuns.AsNoTracking()
                    .Where(r => r.ChatId == chatId)
                    .OrderBy(r => r.CreatedAt)
                    .ToListAsync();
            }
            if (runs.Count >= minimo
                && runs.All(r => r.Status is
                    ChatRunStatus.Completed or ChatRunStatus.Failed
                        or ChatRunStatus.Stopped or ChatRunStatus.Interrupted
                        or ChatRunStatus.Paused))
            {
                return runs;
            }
            await Task.Delay(200);
        }
        Assert.Fail($"Runs do chat {chatId} não estabilizaram em 90s.");
        return null!;
    }




    // Covers SPEC-20261225-run-structured-output RF-003/RF-004/RF-006/AC-03:
    // JSON final válido emite evento estruturado durável/live antes do terminal.
    [Test]
    public async Task StructuredOutput_Valido_EmiteEventoAntesDoTerminal()
    {
        _emit = "structured_valid";
        var chat = await CriarChatBuildSemRepoAsync();

        var run = await EnfileirarStructuredAsync(chat.Id, "strict");
        await AguardarRunsDoChatAsync(chat.Id, 1);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var events = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id)
            .OrderBy(e => e.Seq)
            .Select(e => new { e.Seq, e.Type, e.PayloadJson })
            .ToListAsync();
        var structured = events.SingleOrDefault(e => e.Type == "structured_output");
        Assert.That(structured, Is.Not.Null, "evento structured_output não encontrado");
        var terminalSeq = events.Where(e => e.Type == RunEventWriter.Types.RunState
                && e.PayloadJson.Contains("\"to\":\"completed\"", StringComparison.Ordinal))
            .Select(e => (int?)e.Seq).FirstOrDefault();
        bool valid;
        bool corrected;
        string? summary;
        string? providerMode;
        using (var payload = JsonDocument.Parse(structured!.PayloadJson))
        {
            valid = payload.RootElement.GetProperty("valid").GetBoolean();
            corrected = payload.RootElement.GetProperty("corrected").GetBoolean();
            summary = payload.RootElement.GetProperty("output")
                .GetProperty("summary").GetString();
            providerMode = payload.RootElement.GetProperty("providerMode").GetString();
        }
        var polling = await _client.GetFromJsonAsync<RunEventsResponse>(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/events");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid, Is.True);
            Assert.That(corrected, Is.False);
            Assert.That(summary, Is.EqualTo("valido"));
            Assert.That(providerMode, Is.EqualTo("local_fallback"));
            Assert.That(terminalSeq, Is.Not.Null);
            Assert.That(structured.Seq, Is.LessThan(terminalSeq!.Value));
            Assert.That(events.Where(e => e.Type == RunEventWriter.Types.Snapshot)
                .Select(e => e.PayloadJson),
                Has.Some.Contains("Structured output contract"));
            Assert.That(events.Where(e => e.Type == RunEventWriter.Types.Snapshot)
                .Select(e => e.PayloadJson),
                Has.Some.Contains("structured-contract-e2e"));
            Assert.That(polling!.Events.Select(e => e.Payload),
                Has.Some.Contains("event: structured_output"));
            Assert.That(_bodies, Has.Some.Contains("Structured output contract"));
            Assert.That(_bodies, Has.Some.Contains("structured-contract-e2e"));
        }
    }

    // Covers SPEC-20261225-structured-output-negotiation RF-004/RF-006/AC:
    // modelo Ollama com capacidade de catálogo recebe format schema e a
    // telemetria identifica modo nativo sem vazar schema/output.
    [Test]
    public async Task StructuredOutput_OllamaNativo_EmiteFormatSchemaEMetadataHonesta()
    {
        _emit = "structured_valid";
        var chat = await CriarChatBuildSemRepoAsync();

        var run = await EnfileirarStructuredModelAsync(
            chat.Id, "strict", "qwen3:1");
        await AguardarRunsDoChatAsync(chat.Id, 1);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var structured = await db.ChatRunEvents.AsNoTracking()
            .SingleAsync(e => e.RunId == run.Id && e.Type == "structured_output");
        string? providerMode;
        string? validationMode;
        string? negotiationReason;
        string? capabilitySource;
        using (var payload = JsonDocument.Parse(structured.PayloadJson))
        {
            providerMode = payload.RootElement.GetProperty("providerMode").GetString();
            validationMode = payload.RootElement.GetProperty("validationMode").GetString();
            negotiationReason = payload.RootElement.GetProperty("negotiationReason").GetString();
            capabilitySource = payload.RootElement.GetProperty("capabilitySource").GetString();
        }
        var runBodies = _bodies.Where(b => b.Contains(
            "structured-contract-e2e", StringComparison.Ordinal)).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(runBodies, Is.Not.Empty);
            Assert.That(runBodies[0], Does.Contain("\"format\":{\"type\":\"object\""));
            Assert.That(providerMode, Is.EqualTo("provider_native_json_schema"));
            Assert.That(validationMode, Is.EqualTo("local"));
            Assert.That(negotiationReason, Is.EqualTo("compatible"));
            Assert.That(capabilitySource, Is.EqualTo("catalog"));
            Assert.That(negotiationReason, Does.Not.Contain("summary"));
            Assert.That(capabilitySource, Does.Not.Contain("summary"));
        }
    }

    // Covers SPEC-20261225-structured-output-negotiation RF-003/RF-006/AC:
    // override object-only é enforcement fraco documentado e metadata honesta.
    [Test]
    public async Task StructuredOutput_OllamaObjectMode_EmiteFormatJsonEMetadataHonesta()
    {
        _emit = "structured_valid";
        using (var scope = _factory.Services.CreateScope())
        {
            var config = scope.ServiceProvider.GetRequiredService<ConfigService>();
            await config.SetAsync(ModelExecutionProfileResolver.OverrideKey,
                new Dictionary<string, JsonElement>
                {
                    ["ollama:qwen3-object:1"] = JsonSerializer.SerializeToElement(
                        new { structuredOutput = "provider-native-json-object" }),
                });
        }
        var chat = await CriarChatBuildSemRepoAsync();

        var run = await EnfileirarStructuredModelAsync(
            chat.Id, "strict", "qwen3-object:1", "structured-contract-object-mode");
        await AguardarRunsDoChatAsync(chat.Id, 1);

        using var dbScope = _factory.Services.CreateScope();
        var db = dbScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var structured = await db.ChatRunEvents.AsNoTracking()
            .SingleAsync(e => e.RunId == run.Id && e.Type == "structured_output");
        string? providerMode;
        string? capabilitySource;
        using (var payload = JsonDocument.Parse(structured.PayloadJson))
        {
            providerMode = payload.RootElement.GetProperty("providerMode").GetString();
            capabilitySource = payload.RootElement.GetProperty("capabilitySource").GetString();
        }
        var runBodies = _bodies.Where(b => b.Contains(
            "structured-contract-object-mode", StringComparison.Ordinal)).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(runBodies, Is.Not.Empty);
            Assert.That(runBodies[0], Does.Contain("\"format\":\"json\""));
            Assert.That(providerMode, Is.EqualTo("provider_native_json_object"));
            Assert.That(capabilitySource, Is.EqualTo("override"));
        }
    }

    // Covers SPEC-20261225-structured-output-negotiation RF-006/AC: correção
    // strict preserva os campos internos e reaplica enforcement nativo.
    [Test]
    public async Task StructuredOutput_CorrecaoOllamaNativa_PreservaFormatSchema()
    {
        _emit = "plain_invalid";
        _structuredCorrectionValid = true;
        var chat = await CriarChatBuildSemRepoAsync();

        await EnfileirarStructuredModelAsync(
            chat.Id, "strict", "qwen3:1", "structured-contract-native-correction");
        await AguardarRunsDoChatAsync(chat.Id, 1);

        var correctionBodies = _bodies.Where(b => b.Contains(
                "previous final answer did not satisfy", StringComparison.Ordinal)
            && b.Contains("structured-contract-native-correction", StringComparison.Ordinal))
            .ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(correctionBodies, Has.Length.EqualTo(1));
            Assert.That(correctionBodies[0], Does.Contain("\"format\":{\"type\":\"object\""));
        }
    }

    // Covers SPEC-20261225-run-structured-output RF-005/AC-04/AC-07: strict
    // inválido faz uma correção sem tools e o JSON corrigido vira final.
    [Test]
    public async Task StructuredOutput_StrictInvalido_CorrigeUmaVezSemTools()
    {
        _emit = "file_read";
        _structuredCorrectionValid = true;
        var chat = await CriarChatBuildSemRepoAsync();

        var run = await EnfileirarStructuredAsync(
            chat.Id, "strict", "structured-contract-strict-tool", "builtin:file_read");
        await AguardarRunsDoChatAsync(chat.Id, 1);

        var correctionBodies = _bodies.Where(b => b.Contains(
                "previous final answer did not satisfy", StringComparison.Ordinal)
            && b.Contains("structured-contract-strict-tool", StringComparison.Ordinal))
            .ToArray();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var finished = await db.ChatRuns.AsNoTracking().SingleAsync(r => r.Id == run.Id);
        var structured = await db.ChatRunEvents.AsNoTracking()
            .SingleAsync(e => e.RunId == run.Id && e.Type == "structured_output");
        var toolResults = await db.ChatRunEvents.AsNoTracking()
            .CountAsync(e => e.RunId == run.Id
                && e.Type == RunEventWriter.Types.ToolResult);
        bool corrected;
        string? summary;
        using (var payload = JsonDocument.Parse(structured.PayloadJson))
        {
            corrected = payload.RootElement.GetProperty("corrected").GetBoolean();
            summary = payload.RootElement.GetProperty("output")
                .GetProperty("summary").GetString();
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(correctionBodies, Has.Length.EqualTo(1));
            Assert.That(correctionBodies[0], Does.Not.Contain("\"tools\""));
            Assert.That(toolResults, Is.EqualTo(1));
            Assert.That(corrected, Is.True);
            Assert.That(summary, Is.EqualTo("corrigido"));
            Assert.That(finished.PartialContent, Does.Contain("corrigido"));
            Assert.That(finished.PartialContent, Does.Not.Contain("resposta final"));
        }
    }

    // Covers SPEC-20261225-run-structured-output RF-005/AC-05: falha persistente
    // não vira structured_output nem falha a run.
    [Test]
    public async Task StructuredOutput_StrictInvalidoPersistente_EmiteErroSemFalharRun()
    {
        _emit = "plain_invalid";
        _structuredCorrectionValid = false;
        var chat = await CriarChatBuildSemRepoAsync();

        var run = await EnfileirarStructuredAsync(
            chat.Id, "strict", "structured-contract-persistent");
        await AguardarRunsDoChatAsync(chat.Id, 1);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var finished = await db.ChatRuns.AsNoTracking().SingleAsync(r => r.Id == run.Id);
        var error = await db.ChatRunEvents.AsNoTracking()
            .SingleAsync(e => e.RunId == run.Id && e.Type == "structured_output_error");
        var correctionCount = _bodies.Count(b => b.Contains(
                "previous final answer did not satisfy", StringComparison.Ordinal)
            && b.Contains("structured-contract-persistent", StringComparison.Ordinal));
        bool valid;
        bool corrected;
        bool hasOutput;
        string? errorCode;
        using (var payload = JsonDocument.Parse(error.PayloadJson))
        {
            valid = payload.RootElement.GetProperty("valid").GetBoolean();
            corrected = payload.RootElement.GetProperty("corrected").GetBoolean();
            hasOutput = payload.RootElement.TryGetProperty("output", out _);
            errorCode = payload.RootElement.GetProperty("error").GetString();
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(correctionCount, Is.EqualTo(1));
            Assert.That(valid, Is.False);
            Assert.That(corrected, Is.True);
            Assert.That(hasOutput, Is.False);
            Assert.That(errorCode, Is.EqualTo("structured_output_validation_failed"));
            Assert.That(error.PayloadJson, Does.Not.Contain("resposta final"));
            Assert.That(error.PayloadJson, Does.Not.Contain("implemente tudo"));
            Assert.That(finished.Status, Is.EqualTo(ChatRunStatus.Completed));
        }
    }


    // Covers SPEC-20261225-run-structured-output AC-01/RF-001: sem schema o
    // caminho legado não ganha contrato oculto nem eventos estruturados.
    [Test]
    public async Task StructuredOutput_SemSchema_MantemCaminhoLegado()
    {
        _emit = "plain_invalid";
        var chat = await CriarChatBuildSemRepoAsync();

        const string userMarker = "implemente sem schema structured-test";
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/messages",
            new EnqueueChatRunRequest(userMarker, "fake:1"));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
            await response.Content.ReadAsStringAsync());
        var run = (await response.Content.ReadFromJsonAsync<ChatRunResponse>())!;
        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        var final = runs.Single(r => r.Id == run.Id);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var events = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id)
            .ToListAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.EqualTo(ChatRunStatus.Completed));
            Assert.That(events.Any(e => e.Type is
                "structured_output" or "structured_output_error"), Is.False);
            Assert.That(events.Where(e => e.Type == RunEventWriter.Types.Snapshot)
                .Select(e => e.PayloadJson),
                Has.None.Contains("Structured output contract"));
            Assert.That(_bodies.Where(b => b.Contains(userMarker, StringComparison.Ordinal)),
                Is.Not.Empty);
            Assert.That(_bodies.Where(b => b.Contains(userMarker, StringComparison.Ordinal)),
                Has.None.Contains("Structured output contract"));
        }
    }

    // Covers SPEC-20261225-run-structured-output RF-004/AC-06: permissive
    // inválido não gasta correção e devolve prosa best-effort + diagnóstico.
    [Test]
    public async Task StructuredOutput_PermissiveInvalido_NaoCorrigeEEmiteDiagnostico()
    {
        _emit = "plain_invalid";
        _structuredCorrectionValid = true;
        var chat = await CriarChatBuildSemRepoAsync();

        var run = await EnfileirarStructuredAsync(
            chat.Id, "permissive", "structured-contract-permissive");
        await AguardarRunsDoChatAsync(chat.Id, 1);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var finished = await db.ChatRuns.AsNoTracking().SingleAsync(r => r.Id == run.Id);
        var error = await db.ChatRunEvents.AsNoTracking()
            .SingleAsync(e => e.RunId == run.Id && e.Type == "structured_output_error");
        var correctionCount = _bodies.Count(b => b.Contains(
                "previous final answer did not satisfy", StringComparison.Ordinal)
            && b.Contains("structured-contract-permissive", StringComparison.Ordinal));
        bool corrected;
        string? validationError;
        using (var payload = JsonDocument.Parse(error.PayloadJson))
        {
            corrected = payload.RootElement.GetProperty("corrected").GetBoolean();
            validationError = payload.RootElement.GetProperty("validationError").GetString();
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(correctionCount, Is.Zero);
            Assert.That(corrected, Is.False);
            Assert.That(validationError, Does.Contain("JSON"));
            Assert.That(error.PayloadJson, Does.Not.Contain("resposta final"));
            Assert.That(error.PayloadJson, Does.Not.Contain("implemente tudo"));
            Assert.That(finished.Status, Is.EqualTo(ChatRunStatus.Completed));
            Assert.That(finished.PartialContent, Does.Contain("resposta final"));
        }
    }

    // Covers SPEC-20261225-context-window-coordinator RF-005/AC-07/AC-10:
    // evento durável de spawn carrega plano/causas numéricas sem conteúdo.
    [Test]
    public async Task SpawnEvent_ComCoordenador_TelemetriaNumericaSemConteudo()
    {
        _emit = "file_read";
        await SetAgentLoopAsync(maxRounds: null, autoChain: false, maxAutoChain: 0);
        using var scope = _factory.Services.CreateScope();
        var config = scope.ServiceProvider.GetRequiredService<ConfigService>();
        await config.SetAsync("context_window:fake:spawn:tokens", 64_000L);
        await config.SetAsync("context_window:safety_margin_percent", 0);
        try
        {
            var chat = await CriarChatBuildSemRepoAsync();
            var response = await _client.PostAsJsonAsync(
                $"/api/v1/chats/{chat.Id}/messages",
                new EnqueueChatRunRequest(
                    "SENSITIVE-SPAWN-" + new string('x', 160_000),
                    "fake:spawn", ToolIds: ["builtin:file_read"]));
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
                await response.Content.ReadAsStringAsync());
            await AguardarRunsDoChatAsync(chat.Id, 1);

            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var payloads = await db.ChatRunEvents.AsNoTracking()
                .Where(e => e.Type == RunEventWriter.Types.Note)
                .OrderBy(e => e.Seq)
                .Select(e => e.PayloadJson)
                .ToListAsync();
            string? payloadJson = null;
            foreach (var candidate in payloads)
            {
                using var probe = JsonDocument.Parse(candidate);
                if (probe.RootElement.TryGetProperty("status", out var st)
                    && st.GetString() == "compaction_spawned")
                {
                    payloadJson = candidate;
                    break;
                }
            }
            Assert.That(payloadJson, Is.Not.Null, "evento compaction_spawned não encontrado");
            int effectiveBudget;
            int contextWindow;
            bool modelWindowKnown;
            string?[] causes;
            using (var payload = JsonDocument.Parse(payloadJson!))
            {
                var root = payload.RootElement;
                effectiveBudget = root.GetProperty("effectiveHistoryBudgetTokens").GetInt32();
                contextWindow = root.GetProperty("contextWindowTokens").GetInt32();
                modelWindowKnown = root.GetProperty("modelWindowKnown").GetBoolean();
                causes = root.GetProperty("pressureCauses").EnumerateArray()
                    .Select(e => e.GetString()).ToArray();
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(effectiveBudget, Is.EqualTo(47_616));
                Assert.That(contextWindow, Is.EqualTo(64_000));
                Assert.That(modelWindowKnown, Is.True);
                Assert.That(causes, Does.Contain("history"));
                Assert.That(payloadJson, Does.Not.Contain("SENSITIVE-SPAWN"));
            }
        }
        finally
        {
            await config.SetAsync("context_window:safety_margin_percent", 8);
        }
    }

    // Covers SPEC-20261225-context-window-coordinator RF-006/AC-05:
    // run composta chain:a,b usa o modelo ativo na nota <context_usage>,
    // não a referência composta persistida em run.Model.
    [Test]
    public async Task ContextUsage_Chain_UsaModeloAtivoNaJanela()
    {
        _emit = "file_read";
        await SetAgentLoopAsync(maxRounds: null, autoChain: false, maxAutoChain: 0);
        using (var scope = _factory.Services.CreateScope())
        {
            var config = scope.ServiceProvider.GetRequiredService<ConfigService>();
            await config.SetAsync("context_window:fake:window:tokens", 64_000L);
            // O max_tokens=inteiro da janela é proposital para forçar o
            // mínimo da nota; o enforcement do system prompt é desligado
            // para isolar este teste do contrato fail-closed.
            await config.SetAsync("prompt_budget:enabled", false);
        }
        var chat = await CriarChatBuildSemRepoAsync();

        await EnfileirarModeloAsync(
            chat.Id, "chain:fake:window,fake:window",
            new Dictionary<string, object> { ["max_tokens"] = 64_000 },
            "builtin:file_read");
        await AguardarRunsDoChatAsync(chat.Id, 1);

        var body = _bodies.FirstOrDefault(b =>
            b.Contains("\"model\":\"fake:window\"", StringComparison.Ordinal)
            && b.Contains("context_usage", StringComparison.Ordinal));
        Assert.That(body, Is.Not.Null, "request ao provider com context_usage não observada");
        Assert.That(body, Does.Contain("of 1k tokens used"));
    }

    [Test]
    public async Task Envelope_TodoWrite_AdicionaRuntimeSemPerderTasks()
    {
        // Covers RF-001/RF-002/RF-003/AC-01: resultado builtin preserva
        // tasks e ganha runtime correlacionado ao callId da tool_call.
        _emit = "todo_write";
        await SetAgentLoopAsync(maxRounds: null, autoChain: false, maxAutoChain: 0);
        var chat = await CriarChatBuildAsync();

        var run = await EnfileirarAsync(chat.Id, "builtin:todo_write");
        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        Assert.That(runs.Single(r => r.Id == run.Id).Status,
            Is.EqualTo(ChatRunStatus.Completed));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var payloadJson = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id && e.Type == RunEventWriter.Types.ToolResult)
            .OrderBy(e => e.Seq)
            .Select(e => e.PayloadJson)
            .FirstAsync();
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var payload = payloadDoc.RootElement;
        var result = payload.GetProperty("result");
        var runtime = result.GetProperty("runtime");
        var output = payload.GetProperty("output").GetString()!;
        var outputInfo = runtime.GetProperty("output");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payload.GetProperty("callId").GetString(), Is.EqualTo("call-todo"));
            Assert.That(result.GetProperty("tasks").GetArrayLength(), Is.EqualTo(1));
            Assert.That(runtime.GetProperty("schemaVersion").GetInt32(), Is.EqualTo(1));
            Assert.That(runtime.GetProperty("invocationId").GetString(),
                Does.Match("^inv-[0-9a-f]{32}$"));
            Assert.That(runtime.GetProperty("providerCallId").GetString(), Is.EqualTo("call-todo"));
            Assert.That(runtime.GetProperty("tool").GetString(), Is.EqualTo("builtin:todo_write"));
            Assert.That(runtime.GetProperty("status").GetString(), Is.EqualTo("success"));
            Assert.That(runtime.GetProperty("wallTimeMs").GetInt64(), Is.GreaterThanOrEqualTo(0));
            Assert.That(outputInfo.GetProperty("chars").GetInt32(), Is.EqualTo(output.Length));
            Assert.That(outputInfo.GetProperty("bytes").GetInt32(),
                Is.EqualTo(Encoding.UTF8.GetByteCount(output)));
            Assert.That(outputInfo.GetProperty("truncated").GetBoolean(), Is.False);
            Assert.That(outputInfo.GetProperty("truncationKnown").GetBoolean(), Is.True);
        }
    }

    // Covers SPEC-20261225-prompt-manifest-telemetry AC-04 e wiring durável:
    // uma run real grava manifesto estrutural e cache unknown do provider mock.
    [Test]
    public async Task PromptManifestTelemetry_RunBasica_EventosDuraveisSemConteudo()
    {
        _emit = "todo_write";
        await SetAgentLoopAsync(maxRounds: null, autoChain: false, maxAutoChain: 0);
        var chat = await CriarChatBuildAsync();

        var run = await EnfileirarAsync(chat.Id, "builtin:todo_write");
        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        Assert.That(runs.Single(r => r.Id == run.Id).Status,
            Is.EqualTo(ChatRunStatus.Completed));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var manifestJson = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id
                && e.Type == RunEventWriter.Types.PromptManifest)
            .Select(e => e.PayloadJson)
            .SingleAsync();
        var cachePayloads = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id
                && e.Type == RunEventWriter.Types.PromptCacheTelemetry)
            .OrderBy(e => e.Seq)
            .Select(e => e.PayloadJson)
            .ToListAsync();

        using var manifestDoc = JsonDocument.Parse(manifestJson);
        var manifest = manifestDoc.RootElement;
        var manifestVersion = manifest.GetProperty("version").GetInt32();
        var budgetStatus = manifest.GetProperty("budget")
            .GetProperty("status").GetString();
        var tokenEstimator = manifest.GetProperty("system")
            .GetProperty("tokenEstimator").GetString();
        var sectionCount = manifest.GetProperty("sections").GetArrayLength();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(manifestVersion, Is.EqualTo(2));
            Assert.That(budgetStatus, Is.EqualTo("ok"));
            Assert.That(tokenEstimator, Is.EqualTo("chars_div_4_ceiling"));
            Assert.That(sectionCount, Is.GreaterThan(0));
            Assert.That(cachePayloads, Is.Not.Empty);
            Assert.That(manifestJson, Does.Not.Contain("implemente tudo"));
        }
        foreach (var cacheJson in cachePayloads)
        {
            using var cacheDoc = JsonDocument.Parse(cacheJson);
            var cache = cacheDoc.RootElement;
            var outcome = cache.GetProperty("outcome").GetString();
            var cacheReadKind = cache.GetProperty("cacheReadInputTokens").ValueKind;
            var cacheWriteKind = cache.GetProperty("cacheCreationInputTokens").ValueKind;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(outcome, Is.EqualTo("unknown"));
                Assert.That(cacheReadKind, Is.EqualTo(JsonValueKind.Null));
                Assert.That(cacheWriteKind, Is.EqualTo(JsonValueKind.Null));
            }
        }
    }

    [Test]
    public async Task Envelope_ToolHttpGrande_RegistraRecoveryCentralSemCopiarConteudo()
    {
        // Covers RF-004/RF-005/RF-007/AC-05/AC-09 e a recovery central:
        // HTTP acima do budget central reporta truncamento conhecido,
        // originalChars e handle opaco sem copiar output no metadata.
        _emit = "schema_valid_custom_big";
        await SetAgentLoopAsync(maxRounds: null, autoChain: false, maxAutoChain: 0);
        var chat = await CriarChatBuildAsync();
        var toolId = await SeedCustomSchemaToolAsync("/tool-hit-big");

        var run = await EnfileirarAsync(chat.Id, toolId);
        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        Assert.That(runs.Single(r => r.Id == run.Id).Status,
            Is.EqualTo(ChatRunStatus.Completed));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var payloadJson = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id && e.Type == RunEventWriter.Types.ToolResult)
            .OrderBy(e => e.Seq)
            .Select(e => e.PayloadJson)
            .SingleAsync();
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var payload = payloadDoc.RootElement;
        var output = payload.GetProperty("output").GetString()!;
        var result = payload.GetProperty("result");
        var outputInfo = result.GetProperty("runtime").GetProperty("output");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(output, Does.StartWith("xxxx"));
            Assert.That(outputInfo.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(outputInfo.GetProperty("truncationKnown").GetBoolean(), Is.True);
            Assert.That(outputInfo.GetProperty("originalChars").GetInt32(),
                Is.EqualTo(LargeHttpOutputChars));
            Assert.That(outputInfo.GetProperty("outputHandle").GetString(),
                Does.Match("^tool-output://[0-9a-f]{32}$"));
            Assert.That(output, Does.Contain("output completo: tool-output://"));
            Assert.That(outputInfo.GetProperty("chars").GetInt32(), Is.EqualTo(output.Length));
            Assert.That(result.GetRawText(), Does.Not.Contain("xxxx"));
            Assert.That(result.GetRawText(), Does.Not.Contain("grande"));
        }
    }

    [Test]
    public async Task Envelope_FlagDesligada_PreservaFormatoLegado()
    {
        // Covers RF-006/AC-07: rollback por usuário remove apenas o envelope
        // aditivo; campos legados continuam disponíveis.
        _emit = "todo_write";
        await SetAgentLoopAsync(maxRounds: null, autoChain: false, maxAutoChain: 0);
        var chat = await CriarChatBuildAsync();
        using (var configScope = _factory.Services.CreateScope())
        {
            var config = configScope.ServiceProvider.GetRequiredService<ConfigService>();
            await config.SetAsync($"u:{_userId}:agentRuntime.unifiedEnvelope", false, default);
        }

        try
        {
            var run = await EnfileirarAsync(chat.Id, "builtin:todo_write");
            var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
            Assert.That(runs.Single(r => r.Id == run.Id).Status,
                Is.EqualTo(ChatRunStatus.Completed));

            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var payloadJson = await db.ChatRunEvents.AsNoTracking()
                .Where(e => e.RunId == run.Id && e.Type == RunEventWriter.Types.ToolResult)
                .OrderBy(e => e.Seq)
                .Select(e => e.PayloadJson)
                .FirstAsync();
            using var payloadDoc = JsonDocument.Parse(payloadJson);
            var result = payloadDoc.RootElement.GetProperty("result");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.GetProperty("tasks").GetArrayLength(), Is.EqualTo(1));
                Assert.That(result.TryGetProperty("runtime", out _), Is.False);
            }
        }
        finally
        {
            using var configScope = _factory.Services.CreateScope();
            var config = configScope.ServiceProvider.GetRequiredService<ConfigService>();
            await config.SetAsync($"u:{_userId}:agentRuntime.unifiedEnvelope", true, default);
        }
    }

    [Test]
    public async Task Envelope_WallTime_NaoIncluiEsperaDeAprovacao()
    {
        // Covers RF-003/AC-04: o cronômetro sequencial começa depois do
        // gate; uma espera longa de aprovação não entra em wallTimeMs.
        _emit = "schema_double_encoded_write";
        await SetAgentLoopAsync(maxRounds: null, autoChain: false, maxAutoChain: 0);
        var chat = await CriarChatBuildAsync("approve-mutations");
        var approvals = _factory.Services.GetRequiredService<Runs.ChatRunApprovals>();

        var run = await EnfileirarAsync(chat.Id, "builtin:file_write");
        var limite = DateTime.UtcNow.AddSeconds(15);
        while (!approvals.PendingChatIds().Contains(chat.Id))
        {
            Assert.That(DateTime.UtcNow, Is.LessThan(limite),
                "file_write mutável deve aguardar aprovação em approve-mutations.");
            await Task.Delay(150);
        }
        await Task.Delay(2200);
        var decision = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/approvals/call-schema-encoded",
            new RunApprovalDecisionRequest("approve", Remember: false));
        Assert.That(decision.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await decision.Content.ReadAsStringAsync());
        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        Assert.That(runs.Single(r => r.Id == run.Id).Status,
            Is.EqualTo(ChatRunStatus.Completed));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var payloadJson = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id && e.Type == RunEventWriter.Types.ToolResult)
            .OrderBy(e => e.Seq)
            .Select(e => e.PayloadJson)
            .FirstAsync();
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var wallTime = payloadDoc.RootElement
            .GetProperty("result").GetProperty("runtime")
            .GetProperty("wallTimeMs").GetInt64();
        Assert.That(wallTime, Is.LessThan(2000),
            "o elapsed do resultado não pode incluir a espera de aprovação.");
    }

    [Test]
    public async Task DeferredBlindCall_CarregaSchemaEReexecutaNaReemissao()
    {
        // Covers RF-001/RF-002/AC-01/AC-05: blind call em tool deferida não
        // executa; carrega schema, emite retry estruturado e a reemissão
        // passa pelo fluxo normal.
        _emit = "deferred_reissue";
        await SetAgentLoopAsync(maxRounds: null, autoChain: false, maxAutoChain: 0);
        var chat = await CriarChatBuildAsync();

        var run = await EnfileirarAsync(chat.Id, "builtin:file_list");
        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        Assert.That(runs.Single(r => r.Id == run.Id).Status,
            Is.EqualTo(ChatRunStatus.Completed));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var events = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id && e.Type == RunEventWriter.Types.ToolResult)
            .OrderBy(e => e.Seq)
            .ToListAsync();
        Assert.That(events, Has.Count.GreaterThanOrEqualTo(2),
            "primeira observação de schema-load + resultado da chamada reemitida");
        using var firstDoc = JsonDocument.Parse(events[0].PayloadJson);
        var first = firstDoc.RootElement;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.GetProperty("output").GetString(),
                Does.Contain("foi carregada"));
            Assert.That(first.TryGetProperty("result", out var result), Is.True);
            Assert.That(result.GetProperty("retryToolCall").GetBoolean(), Is.True);
            Assert.That(result.GetProperty("schemaLoaded").GetBoolean(), Is.True);
            Assert.That(result.GetProperty("reason").GetString(),
                Is.EqualTo("deferred_tool_schema_loaded"));
            Assert.That(events[0].PayloadJson, Does.Not.Contain("\"arguments\""));
            // A reemissão passa pelo gate de segurança estrutural e executa
            // de fato: o segundo evento é o resultado real da file_list.
            using var secondDoc = JsonDocument.Parse(events[1].PayloadJson);
            Assert.That(secondDoc.RootElement.GetProperty("output").GetString(),
                Does.Not.Contain("foi carregada"),
                "segundo evento é a execução reemitida, não outro schema-load");
        }
    }

    [Test]
    public async Task DeferredBlindCall_JsonMalformado_NaoCarregaNemExecuta()
    {
        // Covers RF-004/AC-04: malformed JSON continua fail-closed no
        // interceptor existente, sem promover schema nem executar a tool.
        _emit = "deferred_malformed";
        await SetAgentLoopAsync(maxRounds: null, autoChain: false, maxAutoChain: 0);
        var chat = await CriarChatBuildAsync();

        var run = await EnfileirarAsync(chat.Id, "builtin:file_list");
        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        Assert.That(runs.Single(r => r.Id == run.Id).Status,
            Is.EqualTo(ChatRunStatus.Completed));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var events = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id && e.Type == RunEventWriter.Types.ToolResult)
            .OrderBy(e => e.Seq)
            .ToListAsync();
        Assert.That(events, Has.Count.EqualTo(1));
        using var payloadDoc = JsonDocument.Parse(events[0].PayloadJson);
        var payload = payloadDoc.RootElement;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payload.GetProperty("output").GetString(),
                Does.Contain("arguments JSON inválidos"));
            var result = payload.GetProperty("result");
            Assert.That(result.TryGetProperty("retryToolCall", out _), Is.False,
                "malformed JSON não pode promover schema nem reemissão.");
            Assert.That(result.GetProperty("runtime").GetProperty("status").GetString(),
                Is.EqualTo("denied"));
        }
    }

    [Test]
    public async Task DeferredBlindCall_ArgumentsViolamSchema_NaoExecuta()
    {
        // Covers RF-003/AC-03: arguments sintaticamente válidos mas inválidos
        // para o schema retornam validationError sem executar a tool.
        _emit = "deferred_invalid_args";
        await SetAgentLoopAsync(maxRounds: null, autoChain: false, maxAutoChain: 0);
        var chat = await CriarChatBuildAsync();

        var run = await EnfileirarAsync(chat.Id, "builtin:lsp_rename");
        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        Assert.That(runs.Single(r => r.Id == run.Id).Status,
            Is.EqualTo(ChatRunStatus.Completed));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var events = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id && e.Type == RunEventWriter.Types.ToolResult)
            .OrderBy(e => e.Seq)
            .ToListAsync();
        Assert.That(events, Has.Count.EqualTo(1));
        using var payloadDoc = JsonDocument.Parse(events[0].PayloadJson);
        var payload = payloadDoc.RootElement;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payload.GetProperty("output").GetString(),
                Does.Contain("arguments inválidos"));
            var result = payload.GetProperty("result");
            Assert.That(result.GetProperty("retryToolCall").GetBoolean(), Is.False);
            Assert.That(result.GetProperty("schemaLoaded").GetBoolean(), Is.True);
            Assert.That(result.GetProperty("validationError").GetBoolean(), Is.True);
            Assert.That(result.GetProperty("reason").GetString(),
                Is.EqualTo("deferred_tool_arguments_invalid"));
        }
    }

    [Test]
    public async Task DeferredReemitida_ArgumentsViolamSchema_NaoExecuta()
    {
        // Covers RF-005/AC-05: a primeira blind call carrega o schema; a
        // reemissão inválida passa pela validação central e não executa.
        _emit = "deferred_reissue_invalid";
        await SetAgentLoopAsync(maxRounds: null, autoChain: false, maxAutoChain: 0);
        var chat = await CriarChatBuildAsync();

        var run = await EnfileirarAsync(chat.Id, "builtin:file_list");
        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        Assert.That(runs.Single(r => r.Id == run.Id).Status,
            Is.EqualTo(ChatRunStatus.Completed));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var events = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id && e.Type == RunEventWriter.Types.ToolResult)
            .OrderBy(e => e.Seq)
            .ToListAsync();
        Assert.That(events, Has.Count.EqualTo(2));
        using var firstDoc = JsonDocument.Parse(events[0].PayloadJson);
        using var secondDoc = JsonDocument.Parse(events[1].PayloadJson);
        var firstResult = firstDoc.RootElement.GetProperty("result");
        var second = secondDoc.RootElement;
        var secondResult = second.GetProperty("result");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstResult.GetProperty("reason").GetString(),
                Is.EqualTo("deferred_tool_schema_loaded"));
            Assert.That(second.GetProperty("output").GetString(),
                Does.Contain("não foi executada"));
            Assert.That(secondResult.GetProperty("validationError").GetBoolean(), Is.True);
            Assert.That(secondResult.GetProperty("retryable").GetBoolean(), Is.True);
            Assert.That(secondResult.GetProperty("reason").GetString(),
                Is.EqualTo("tool_arguments_invalid"));
            // O envelope runtime carrega identificadores hex aleatórios
            // seguros; a proibição é vazar raw arguments nos campos semânticos.
            var payloadSemRuntime = JsonNode.Parse(events[1].PayloadJson)!;
            payloadSemRuntime["result"]!.AsObject().Remove("runtime");
            Assert.That(payloadSemRuntime.ToJsonString(), Does.Not.Contain("42"));
        }
    }

    [Test]
    public async Task SchemaValidation_ShellInvalido_NaoExecutaNemPedeAprovacao()
    {
        // Covers RF-001/RF-003/RF-004/AC-01: background string viola o schema
        // boolean; a chamada mutável não pode executar nem virar approval.
        _emit = "schema_invalid_shell";
        await SetAgentLoopAsync(maxRounds: null, autoChain: false, maxAutoChain: 0);
        var chat = await CriarChatBuildAsync("approve-mutations");
        var target = Path.Join(WorkspaceRootPath(), "schema-invalid.txt");
        if (File.Exists(target))
        {
            File.Delete(target);
        }

        var run = await EnfileirarAsync(chat.Id, "builtin:shell_exec");
        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(runs.Single(r => r.Id == run.Id).Status,
                    Is.EqualTo(ChatRunStatus.Completed));
            Assert.That(File.Exists(target), Is.False,
                "schema inválido não pode alcançar o processo/shell");
        }

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var events = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id && e.Type == RunEventWriter.Types.ToolResult)
            .OrderBy(e => e.Seq)
            .ToListAsync();
        Assert.That(events, Has.Count.EqualTo(1));
        using var payloadDoc = JsonDocument.Parse(events[0].PayloadJson);
        var payload = payloadDoc.RootElement;
        var result = payload.GetProperty("result");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payload.GetProperty("output").GetString(),
                Does.Contain("não foi executada"));
            Assert.That(result.GetProperty("validationError").GetBoolean(), Is.True);
            Assert.That(result.GetProperty("retryable").GetBoolean(), Is.True);
            Assert.That(result.GetProperty("reason").GetString(),
                Is.EqualTo("tool_arguments_invalid"));
            Assert.That(events[0].PayloadJson, Does.Not.Contain("printf"));
            Assert.That(events[0].PayloadJson, Does.Not.Contain("schema-invalid.txt"));
        }
    }

    [Test]
    public async Task SchemaValidation_BuiltinDoubleEncodedValido_ExecutaComoAntes()
    {
        // Covers RF-002/AC-03: a validação usa a mesma normalização bounded
        // da execução para arguments builtin double-encoded.
        _emit = "schema_double_encoded_write";
        await SetAgentLoopAsync(maxRounds: null, autoChain: false, maxAutoChain: 0);
        var chat = await CriarChatBuildAsync();
        var target = Path.Join(WorkspaceRootPath(), "double-encoded-valid.txt");
        if (File.Exists(target))
        {
            File.Delete(target);
        }

        var run = await EnfileirarAsync(chat.Id, "builtin:file_write");
        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(runs.Single(r => r.Id == run.Id).Status,
                    Is.EqualTo(ChatRunStatus.Completed));
            Assert.That(File.Exists(target), Is.True);
            Assert.That(await File.ReadAllTextAsync(target), Is.EqualTo("ok"));
        }
    }

    [Test]
    public async Task SchemaValidation_ToolHttpInvalida_NaoDespachaTransporte()
    {
        // Covers RF-001/RF-004/AC-04: schema de tool HTTP customizada é
        // enforced antes de qualquer dispatch de rede.
        _emit = "schema_invalid_custom";
        Interlocked.Exchange(ref _customToolHits, 0);
        await SetAgentLoopAsync(maxRounds: null, autoChain: false, maxAutoChain: 0);
        var toolId = await SeedCustomSchemaToolAsync();
        var chat = await CriarChatBuildAsync();

        var run = await EnfileirarAsync(chat.Id, toolId);
        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(runs.Single(r => r.Id == run.Id).Status,
                    Is.EqualTo(ChatRunStatus.Completed));
            Assert.That(_customToolHits, Is.Zero,
                "schema inválido não pode chegar ao endpoint HTTP da tool");
        }

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var payloadJson = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id && e.Type == RunEventWriter.Types.ToolResult)
            .OrderBy(e => e.Seq)
            .Select(e => e.PayloadJson)
            .SingleAsync();
        using var payloadDoc = JsonDocument.Parse(payloadJson);
        var result = payloadDoc.RootElement.GetProperty("result");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GetProperty("validationError").GetBoolean(), Is.True);
            Assert.That(result.GetProperty("retryable").GetBoolean(), Is.True);
            Assert.That(result.GetProperty("reason").GetString(),
                Is.EqualTo("tool_arguments_invalid"));
        }
    }

    [Test]
    public async Task OutputTruncation_ExecutorGravaEventosDuraveisSemConteudo()
    {
        // Covers RF-002/AC executor: continuar/exaurir vira evento durável
        // tipado com metadata e sem copiar o texto truncado.
        _emit = "length_burst";
        _lengthResponsesLeft = 4;
        await SetAgentLoopAsync(maxRounds: null, autoChain: false, maxAutoChain: 0);
        var chat = await CriarChatBuildAsync();

        var run = await EnfileirarAsync(chat.Id, "builtin:file_read");
        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        Assert.That(runs.Single(r => r.Id == run.Id).Status,
            Is.EqualTo(ChatRunStatus.Failed));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var events = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id
                && (e.Type == RunEventWriter.Types.OutputTruncationContinued
                    || e.Type == RunEventWriter.Types.OutputTruncationExhausted))
            .OrderBy(e => e.Seq)
            .ToListAsync();
        string[] expectedTypes =
        [
            RunEventWriter.Types.OutputTruncationContinued,
            RunEventWriter.Types.OutputTruncationContinued,
            RunEventWriter.Types.OutputTruncationContinued,
            RunEventWriter.Types.OutputTruncationExhausted,
        ];
        Assert.That(events.Select(e => e.Type).ToList(), Is.EqualTo(expectedTypes));
        using var firstPayload = JsonDocument.Parse(events[0].PayloadJson);
        using var exhaustedPayload = JsonDocument.Parse(events[3].PayloadJson);
        var first = firstPayload.RootElement;
        var exhausted = exhaustedPayload.RootElement;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.GetProperty("round").GetInt32(), Is.EqualTo(1));
            Assert.That(first.GetProperty("continuation").GetInt32(), Is.EqualTo(1));
            Assert.That(first.GetProperty("maxContinuations").GetInt32(), Is.EqualTo(3));
            Assert.That(first.GetProperty("finishReason").GetString(), Is.EqualTo("length"));
            Assert.That(first.GetProperty("contentChars").GetInt32(), Is.EqualTo(14));
            Assert.That(exhausted.GetProperty("round").GetInt32(), Is.EqualTo(4));
            Assert.That(exhausted.GetProperty("continuation").GetInt32(), Is.EqualTo(3));
            Assert.That(events.Select(e => e.PayloadJson),
                Has.None.Contains("parte truncada"));
        }
    }

    [Test]
    public async Task OutputTruncatedToolCall_ExecutorVetaSemVazarArgsECompleta()
    {
        // Covers RF-001/RF-003 integração: finish=length com arguments
        // parciais chega ao interceptor, vira veto corretivo durável e a run
        // continua sem executar a escrita potencialmente incompleta.
        _emit = "length_tool_truncated";
        await SetAgentLoopAsync(maxRounds: null, autoChain: false, maxAutoChain: 0);
        var chat = await CriarChatBuildAsync();

        var run = await EnfileirarAsync(chat.Id, "builtin:file_write");
        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        Assert.That(runs.Single(r => r.Id == run.Id).Status,
            Is.EqualTo(ChatRunStatus.Completed));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var vetoes = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id
                && e.Type == RunEventWriter.Types.InterceptorVeto)
            .OrderBy(e => e.Seq)
            .ToListAsync();

        Assert.That(vetoes, Has.Count.EqualTo(1));
        using var payloadDoc = JsonDocument.Parse(vetoes[0].PayloadJson);
        var reason = payloadDoc.RootElement.GetProperty("reason").GetString();
        var results = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id
                && e.Type == RunEventWriter.Types.ToolResult)
            .OrderBy(e => e.Seq)
            .ToListAsync();
        Assert.That(results, Has.Count.EqualTo(1));
        using var resultDoc = JsonDocument.Parse(results[0].PayloadJson);
        var error = resultDoc.RootElement.GetProperty("result")
            .GetProperty("runtime").GetProperty("error");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reason, Does.Contain("output_truncated_tool_call"));
            Assert.That(reason, Does.Not.Contain("abc"));
            Assert.That(reason, Does.Not.Contain("a.txt"));
            Assert.That(vetoes[0].PayloadJson, Does.Not.Contain("\"content\":\"abc"));
            // Covers RF-002/AC-02: veto de interceptor ganha código seguro.
            Assert.That(error.EnumerateObject().Select(p => p.Name).ToArray(),
                Is.EquivalentTo(["code", "retryable"]));
            Assert.That(error.GetProperty("code").GetString(),
                Is.EqualTo("interceptor_denied"));
            Assert.That(error.GetProperty("retryable").GetBoolean(), Is.False);
        }
    }

    // ---- RF-002: chain dispara, herda e é limitada por maxAutoChain ----

    [Test]
    public async Task AutoChain_CapComPendencias_CriaFilhasAteOLimite()
    {
        _emit = "todo_write";
        await SetAgentLoopAsync(maxRounds: 2, autoChain: true, maxAutoChain: 2);
        var chat = await CriarChatBuildAsync();

        var run = await EnfileirarAsync(chat.Id, "builtin:todo_write");
        var runs = await AguardarRunsDoChatAsync(chat.Id, 3);

        // Parent + 2 filhas (index 1 e 2); a chain para em maxAutoChain=2.
        Assert.That(runs, Has.Count.EqualTo(3));
        Assert.That(runs.All(r => r.Status == ChatRunStatus.Completed), Is.True);

        var filha1 = runs.Single(r => r.ParentRunId == run.Id);
        var filha2 = runs.Single(r => r.ParentRunId == filha1.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(filha1.MetaJson, Does.Contain("\"index\":1").And.Contain("\"of\":2"),
                "filha 1 sem meta de chain");
            Assert.That(filha2.MetaJson, Does.Contain("\"index\":2").And.Contain("\"of\":2"));
            // Prompt sintético vive no RequestJson da filha — nunca no chat.
            Assert.That(filha1.RequestJson,
                Does.Contain("limite de passos com trabalho ainda"));
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var userMsgs = await db.ChatMessages.AsNoTracking()
                .CountAsync(m => m.ChatId == chat.Id && m.Role == "user");
            Assert.That(userMsgs, Is.EqualTo(1),
                "a continuação sintética não pode virar mensagem user do chat");
        }
    }

    [Test]
    public async Task AutoChain_Desligada_NaoEncadeia()
    {
        _emit = "todo_write";
        await SetAgentLoopAsync(maxRounds: 2, autoChain: false, maxAutoChain: 3);
        var chat = await CriarChatBuildAsync();

        await EnfileirarAsync(chat.Id, "builtin:todo_write");
        await AguardarRunsDoChatAsync(chat.Id, 1);
        await Task.Delay(1500); // janela para uma filha indevida aparecer
        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        Assert.That(runs, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AutoChain_PresetOuModoErrados_NaoEncadeia()
    {
        _emit = "todo_write";
        await SetAgentLoopAsync(maxRounds: 2, autoChain: true, maxAutoChain: 3);

        // build mas preset ≠ always-allow → gate de aprovação não é o dono
        // declarando autonomia plena.
        var chatApprove = await CriarChatBuildAsync("approve-mutations");
        await EnfileirarAsync(chatApprove.Id, "builtin:todo_write");
        var runsA = await AguardarRunsDoChatAsync(chatApprove.Id, 1);
        await Task.Delay(1500);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                    (await AguardarRunsDoChatAsync(chatApprove.Id, 1)), Has.Count.EqualTo(1));
            Assert.That(runsA[0].Status, Is.EqualTo(ChatRunStatus.Completed));
        }

        // always-allow mas modo chat → chain é privilégio do modo build.
        var created = await _client.PostAsJsonAsync(
            "/api/v1/chats/", new ChatUpsertRequest("Chat modo", ["fake:1"], []));
        var chatMode = (await created.Content.ReadFromJsonAsync<ChatResponse>())!;
        var patched = await _client.PatchAsJsonAsync(
            $"/api/v1/chats/{chatMode.Id}", new ChatPatchRequest("always-allow"));
        Assert.That(patched.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await EnfileirarAsync(chatMode.Id, "builtin:todo_write");
        await AguardarRunsDoChatAsync(chatMode.Id, 1);
        await Task.Delay(1500);
        Assert.That(
            (await AguardarRunsDoChatAsync(chatMode.Id, 1)), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task AutoChain_SemTodoList_FallbackBuildEncadeia()
    {
        // PendingTodos == -1: o modelo nunca escreveu a lista — em build +
        // always-allow o encerramento por cap ainda assim continua (fallback
        // autônomo do SPEC RF-002).
        _emit = "file_read";
        await SetAgentLoopAsync(maxRounds: 2, autoChain: true, maxAutoChain: 1);
        var chat = await CriarChatBuildAsync();

        var run = await EnfileirarAsync(chat.Id, "builtin:file_read");
        var runs = await AguardarRunsDoChatAsync(chat.Id, 2);

        Assert.That(runs, Has.Count.EqualTo(2));
        var filha = runs.Single(r => r.ParentRunId == run.Id);
        Assert.That(filha.MetaJson, Does.Contain("\"index\":1").And.Contain("\"of\":1"));
    }

    // ---- RF-004: endpoint de settings do usuário ----

    [Test]
    public async Task AgentLoopEndpoint_GetPutValidaELimpaOverride()
    {
        // Overrides de testes anteriores são do mesmo usuário — limpa antes
        // de conferir os defaults efetivos.
        await SetAgentLoopAsync(null, null, null);
        var inicial = await _client.GetFromJsonAsync<AgentLoopResponse>(
            "/api/v1/configs/user/agent-loop");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(inicial!.MaxRounds, Is.EqualTo(99999));
            Assert.That(inicial.AutoChain, Is.True);
            Assert.That(inicial.MaxAutoChain, Is.EqualTo(3));
            Assert.That(inicial.User.MaxRounds, Is.Null);
        }

        // PUT persiste a camada do usuário; efetivo a reflete.
        var put = await _client.PutAsJsonAsync("/api/v1/configs/user/agent-loop",
            new AgentLoopPrefs(50, false, 5));
        Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var depois = await put.Content.ReadFromJsonAsync<AgentLoopResponse>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(depois!.MaxRounds, Is.EqualTo(50));
            Assert.That(depois.AutoChain, Is.False);
            Assert.That(depois.MaxAutoChain, Is.EqualTo(5));
            Assert.That(depois.User.MaxRounds, Is.EqualTo(50));
        }

        // Validação de faixa.
        var ruim = await _client.PutAsJsonAsync("/api/v1/configs/user/agent-loop",
            new AgentLoopPrefs(0, null, 99));
        Assert.That(ruim.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        // Null limpa o override → efetivo volta ao default global.
        var limpa = await _client.PutAsJsonAsync("/api/v1/configs/user/agent-loop",
            new AgentLoopPrefs(null, null, null));
        Assert.That(limpa.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var herdado = await limpa.Content.ReadFromJsonAsync<AgentLoopResponse>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(herdado!.MaxRounds, Is.EqualTo(99999));
            Assert.That(herdado.User.MaxRounds, Is.Null);
        }
    }

    // ---- cobertura das fronteiras de round: steer, advisor, new_context ----

    /// <summary>
    /// Steer pendente é promovido na fronteira de round: vira mensagem user
    /// persistida no chat e entra no histórico enviado ao modelo.
    /// </summary>
    [Test]
    public async Task Steer_Pendente_PromovidoNaFronteira()
    {
        _bodies.Clear();
        _emit = "todo_then_read";
        _todoEmitsLeft = 1; // 1 todo pendente → ≤3 nudges → run termina
        await SetAgentLoopAsync(null, null, null);
        var chat = await CriarChatBuildAsync();
        _firstDelayMs = 1500; // janela para inserir a steer antes da fronteira
        var run = await EnfileirarAsync(chat.Id, "builtin:todo_write", "builtin:file_read");

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ChatRunSteers.Add(new ChatRunSteer
            {
                RunId = run.Id, ChatId = chat.Id,
                Content = "faz tambem o relatorio",
                Mode = "steer", Status = "pending",
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            });
            await db.SaveChangesAsync();
        }

        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        Assert.That(runs.Single().Status, Is.EqualTo(ChatRunStatus.Completed));

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var steer = await db.ChatRunSteers.AsNoTracking()
                .SingleAsync(s => s.RunId == run.Id);
            Assert.That(steer.Status, Is.EqualTo("promoted"));
            var persistida = await db.ChatMessages.AsNoTracking()
                .AnyAsync(m => m.ChatId == chat.Id
                    && m.Role == "user" && m.Content.Contains("relatorio"));
            Assert.That(persistida, Is.True);
        }
        // O steer entra no histórico do próximo round.
        Assert.That(_bodies.Any(b => b.Contains("faz tambem o relatorio")), Is.True);
    }

    /// <summary>
    /// Com <c>Chat.AdvisorEnabled</c>, o kick no início da run dispara o
    /// revisor (RunAdvisorService) — o conselho vira nota
    /// <c>[advisor]</c> drenada no histórico de um round seguinte.
    /// </summary>
    [Test]
    public async Task Advisor_ChatHabilitado_ConselhoViraNota()
    {
        _bodies.Clear();
        _emit = "todo_then_read";
        _todoEmitsLeft = 1; // pendências → nudges → várias fronteiras
        await SetAgentLoopAsync(null, null, null);
        var chat = await CriarChatBuildAsync();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var entity = await db.Chats.SingleAsync(c => c.Id == chat.Id);
            entity.AdvisorEnabled = true;
            await db.SaveChangesAsync();
        }

        await EnfileirarAsync(chat.Id, "builtin:todo_write", "builtin:file_read");
        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(runs.Single().Status, Is.EqualTo(ChatRunStatus.Completed));

            // O mock atende a revisão do advisor com texto → conselho "resposta
            // final" → nota [advisor] injetada num round posterior.
            Assert.That(_bodies.Any(b => b.Contains("[advisor]")), Is.True);
        }
    }

    /// <summary>
    /// <c>builtin:new_context</c> agenda a compactação: na fronteira o
    /// executor consome o pedido, roda <c>MaybeCompactAsync(force)</c> e
    /// devolve a nota <c>[contexto] Nova janela aplicada</c> ao modelo.
    /// </summary>
    [Test]
    public async Task NewContext_ToolAgendaCompactacaoNaFronteira()
    {
        _bodies.Clear();
        _emit = "nc_then_read";
        _todoEmitsLeft = 1; // 1 new_context só — re-agendar em loop trava a run
        await SetAgentLoopAsync(null, null, null);
        // Tail mínimo para a compactação forçada ter o que cortar.
        using (var scope = _factory.Services.CreateScope())
        {
            var config = scope.ServiceProvider.GetRequiredService<ConfigService>();
            await config.SetAsync("compaction:tail_messages", 0, default);
            await config.SetAsync("compaction:tail_chars", 0, default);
        }
        var chat = await CriarChatBuildAsync();

        // O histórico persistido precisa de ≥2 mensagens para o SplitIndex
        // cortar — semeia uma 2ª mensagem user ANTES da run (sem corrida).
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var entity = await db.Chats.Include(c => c.Messages)
                .SingleAsync(c => c.Id == chat.Id);
            var leaf = entity.Messages.OrderByDescending(m => m.Position).FirstOrDefault();
            var msg = new ChatMessage
            {
                ChatId = chat.Id,
                Role = "user",
                Content = "contexto anterior",
                Position = leaf is null ? 0 : leaf.Position + 1,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                ParentId = leaf?.Id,
            };
            entity.Messages.Add(msg);
            entity.LeafMessageId = msg.Id;
            await db.SaveChangesAsync();
        }

        await EnfileirarAsync(chat.Id,
            "builtin:new_context", "builtin:todo_write", "builtin:file_read");
        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(runs.Single().Status, Is.EqualTo(ChatRunStatus.Completed));

            Assert.That(_bodies.Any(b => b.Contains("Nova janela aplicada")), Is.True);
        }
    }

    // ---- Devin Review sweep (PRs #458/#459): gates, herança e ask_user ----

    /// <summary>
    /// Devin #459: run que bate o cap SEM trabalho real (sem tool calls e
    /// sem lista de tarefas — resposta de texto puro no único round) não
    /// pode encadear. O fallback <c>PendingTodos == -1</c> só vale quando a
    /// run executou tools.
    /// </summary>
    [Test]
    public async Task AutoChain_CapSemTrabalho_NaoEncadeia()
    {
        _emit = "file_read";
        // maxRounds=1 → round único já é lastStep (tools removidas) →
        // HitStepCap com PendingTodos=-1 e ToolMessages vazio.
        await SetAgentLoopAsync(maxRounds: 1, autoChain: true, maxAutoChain: 3);
        var chat = await CriarChatBuildAsync();

        await EnfileirarAsync(chat.Id, "builtin:file_read");
        await AguardarRunsDoChatAsync(chat.Id, 1);
        await Task.Delay(2000); // janela para uma filha indevida aparecer
        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);

        Assert.That(runs, Has.Count.EqualTo(1));
        Assert.That(runs[0].Status, Is.EqualTo(ChatRunStatus.Completed));
    }

    /// <summary>
    /// Devin #459: continuação auto-chain é do MESMO chat — o marcador
    /// "Subtarefa concluída" só faz sentido em chat pai de subtarefa
    /// delegada; no próprio chat contaminaria o histórico.
    /// </summary>
    [Test]
    public async Task AutoChain_NaoGravaMarcadorNoProprioChat()
    {
        _emit = "todo_write";
        await SetAgentLoopAsync(maxRounds: 2, autoChain: true, maxAutoChain: 1);
        var chat = await CriarChatBuildAsync();

        await EnfileirarAsync(chat.Id, "builtin:todo_write");
        var runs = await AguardarRunsDoChatAsync(chat.Id, 2);
        Assert.That(runs.Count(r => r.ParentRunId is not null), Is.EqualTo(1));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var marcadores = await db.ChatMessages.AsNoTracking()
            .Where(m => m.ChatId == chat.Id && m.Role == "assistant"
                && m.Content.Contains("Subtarefa concluída"))
            .CountAsync();
        Assert.That(marcadores, Is.Zero);
    }

    /// <summary>
    /// Devin #458: constraints por-run do agente precisam ser copiados
    /// para a filha — sem a herança ela cai no teto global e perde o
    /// contrato de delegação/tools da execução original.
    /// </summary>
    [Test]
    public async Task AutoChain_FilhaHerdaConstraintsDoAgente()
    {
        _emit = "todo_write";
        await SetAgentLoopAsync(maxRounds: 2, autoChain: true, maxAutoChain: 1);
        var chat = await CriarChatBuildAsync();

        // Delay one-shot no 1º /api/chat: abre janela para gravar a chave
        // agent.steps ANTES de a run completar — a cópia p/ a filha ocorre
        // no momento da chain, depois de 2 rounds completos.
        _firstDelayMs = 2000;
        var run = await EnfileirarAsync(chat.Id, "builtin:todo_write");
        using (var scope = _factory.Services.CreateScope())
        {
            var config = scope.ServiceProvider.GetRequiredService<ConfigService>();
            await config.SetAsync($"r:{run.Id}:agent.steps", 7);
            await config.SetAsync($"r:{run.Id}:agent.stricttools", true);
            await config.SetAsync($"r:{run.Id}:agent.spawns", "security-appsec");
            await config.SetAsync($"r:{run.Id}:agent.depth", 1);
            await config.SetAsync($"r:{run.Id}:agent.fork", true);
            await config.SetAsync($"r:{run.Id}:agent.maxtier", 2);
        }
        var runs = await AguardarRunsDoChatAsync(chat.Id, 2);
        var filha = runs.Single(r => r.ParentRunId == run.Id);

        using (var scope = _factory.Services.CreateScope())
        {
            var config = scope.ServiceProvider.GetRequiredService<ConfigService>();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(await config.GetAsync<int?>(
                    $"r:{filha.Id}:agent.steps", null), Is.EqualTo(7));
                Assert.That(await config.GetAsync<bool?>(
                    $"r:{filha.Id}:agent.stricttools", null), Is.True);
                Assert.That(await config.GetAsync<string?>(
                    $"r:{filha.Id}:agent.spawns", null),
                    Is.EqualTo("security-appsec"));
                Assert.That(await config.GetAsync<int?>(
                    $"r:{filha.Id}:agent.depth", null), Is.EqualTo(1));
                Assert.That(await config.GetAsync<bool?>(
                    $"r:{filha.Id}:agent.fork", null), Is.True);
                Assert.That(await config.GetAsync<int?>(
                    $"r:{filha.Id}:agent.maxtier", null), Is.EqualTo(2));
            }
        }
    }

    /// <summary>
    /// Devin #458: pergunta livre que pede dado só-do-dono (senha) NÃO
    /// recebe a resposta autônoma genérica em always-allow — bloqueia em
    /// aprovação até o usuário responder.
    /// </summary>
    [Test]
    public async Task AskUser_SenhaEmAlwaysAllow_VaiAoUsuario()
    {
        _emit = "ask_senha";
        await SetAgentLoopAsync(null, null, null);
        var chat = await CriarChatBuildAsync();
        var approvals = _factory.Services.GetRequiredService<OpenWebUI.Api.Runs.ChatRunApprovals>();

        var run = await EnfileirarAsync(chat.Id, "builtin:ask_user");

        // A pergunta tem de aparecer como pendência do chat (question_asked).
        var limite = DateTime.UtcNow.AddSeconds(60);
        while (!approvals.PendingChatIds().Contains(chat.Id))
        {
            Assert.That(DateTime.UtcNow, Is.LessThan(limite),
                "ask_user com senha nunca chegou ao usuário em always-allow.");
            await Task.Delay(200);
        }

        // Responde como o dono faria — a run destrava e conclui.
        Assert.That(approvals.Resolve(run.Id, chat.Id, "call-ask",
            approved: true, remember: false, message: "s3cr3t"), Is.True);
        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        Assert.That(runs[0].Status, Is.EqualTo(ChatRunStatus.Completed));
    }

    /// <summary>
    /// Devin #458 (contrapartida): pergunta livre sem dado do dono segue
    /// respondida autonomamente — a run não trava e o resultado da tool
    /// carrega a diretriz autônoma.
    /// </summary>
    [Test]
    public async Task AskUser_PerguntaComum_RespostaAutonoma()
    {
        _emit = "ask_plain";
        await SetAgentLoopAsync(null, null, null);
        var chat = await CriarChatBuildAsync();

        await EnfileirarAsync(chat.Id, "builtin:ask_user");
        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(runs[0].Status, Is.EqualTo(ChatRunStatus.Completed));
            // O body é JSON escapado (System.Text.Json escapa não-ASCII) —
            // substring ASCII da AutonomousAnswer: "…decida pela melhor…".
            Assert.That(_bodies.Any(b => b.Contains("decida pela melhor")), Is.True,
                "A resposta autônoma deveria ter voltado ao modelo como tool result.");
        }
    }

    /// <summary>
    /// SEC eval-builder: mesmo em always-allow, agendar uma avaliação paga
    /// exige aprovação explícita do dono — ask_user pode ser auto-respondido
    /// nesse preset e não prova consentimento de gasto.
    /// </summary>
    [Test]
    public async Task EvalHarness_CreateRunEmAlwaysAllow_ExigeAprovacaoExplicita()
    {
        _emit = "eval_create";
        await SetAgentLoopAsync(null, null, null);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (!await db.EvalDatasets.AnyAsync(d => d.Id == "eval-ds-security"))
            {
                db.EvalDatasets.Add(new EvalDataset
                {
                    Id = "eval-ds-security", UserId = _userId,
                    Name = "security", CreatedAt = 1,
                });
                db.EvalCases.AddRange(
                    new EvalCase
                    {
                        DatasetId = "eval-ds-security", Prompt = "case", CreatedAt = 1,
                    },
                    new EvalCase
                    {
                        DatasetId = "eval-ds-security", Prompt = "case2", CreatedAt = 2,
                    },
                    new EvalCase
                    {
                        DatasetId = "eval-ds-security", Prompt = "case3", CreatedAt = 3,
                    });
                await db.SaveChangesAsync();
            }
        }
        var chat = await CriarChatBuildAsync();
        var approvals = _factory.Services.GetRequiredService<Runs.ChatRunApprovals>();

        var run = await EnfileirarAsync(chat.Id, "builtin:eval_harness");

        var limite = DateTime.UtcNow.AddSeconds(15);
        while (!approvals.PendingChatIds().Contains(chat.Id))
        {
            Assert.That(DateTime.UtcNow, Is.LessThan(limite),
                "create_run de eval não pode executar sem aprovação explícita em always-allow.");
            await Task.Delay(200);
        }
        var asked = approvals.PendingAsked(run.Id) as RunApprovalAskedEvent;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(asked?.ArgsPreview, Does.Contain("3 cases × k=1 = 3"),
                "o dono precisa ver o volume cobrável antes de aprovar.");
            Assert.That(asked?.CanRemember, Is.False,
                "execução cobrável não pode virar grant por um clique.");
        }
        var decision = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/approvals/call-eval",
            new RunApprovalDecisionRequest("approve", Remember: true));
        Assert.That(decision.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await decision.Content.ReadAsStringAsync());
        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        Assert.That(runs[0].Status, Is.EqualTo(ChatRunStatus.Completed));

        var second = await EnfileirarAsync(chat.Id, "builtin:eval_harness");
        limite = DateTime.UtcNow.AddSeconds(5);
        while (!approvals.PendingChatIds().Contains(chat.Id))
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var status = await db.ChatRuns.AsNoTracking()
                .Where(r => r.Id == second.Id)
                .Select(r => r.Status)
                .SingleAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(status, Is.Not.EqualTo(ChatRunStatus.Completed),
                            "remember de uma aprovação paga não pode liberar repetições sem novo consentimento.");
                Assert.That(DateTime.UtcNow, Is.LessThan(limite),
                    "a repetição de create_run deveria pedir nova aprovação explícita.");
            }

            await Task.Delay(200);
        }
        Assert.That(approvals.Resolve(second.Id, chat.Id, "call-eval",
            approved: false, remember: false, message: null), Is.True);
    }

    /// <summary>
    /// SEC batch-guided: mesmo em always-allow, resolver um gate humano de
    /// workflow exige aprovação explícita/fresca do dono — o agente não pode
    /// auto-responder approve e liberar fan-out sem consentimento.
    /// </summary>
    [Test]
    public async Task DevPipelineAnswerEmAlwaysAllow_ExigeAprovacaoExplicita()
    {
        _emit = "dev_pipeline_answer";
        await SetAgentLoopAsync(null, null, null);
        var chat = await CriarChatBuildAsync();
        var approvals = _factory.Services.GetRequiredService<Runs.ChatRunApprovals>();

        var run = await EnfileirarAsync(chat.Id, "builtin:dev_pipeline");

        var limite = DateTime.UtcNow.AddSeconds(15);
        while (!approvals.PendingChatIds().Contains(chat.Id))
        {
            Assert.That(DateTime.UtcNow, Is.LessThan(limite),
                "answer de gate não pode executar sem aprovação explícita em always-allow.");
            await Task.Delay(200);
        }
        var asked = approvals.PendingAsked(run.Id) as RunApprovalAskedEvent;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(asked?.ArgsPreview, Does.Contain("dp-security"));
            Assert.That(asked?.ArgsPreview, Does.Contain("approve workflow gate"));
            Assert.That(asked?.CanRemember, Is.False,
                "decisão de gate não pode virar grant por um clique.");
        }

        var decision = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/approvals/call-gate",
            new RunApprovalDecisionRequest("approve", Remember: true));
        Assert.That(decision.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await decision.Content.ReadAsStringAsync());
        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        Assert.That(runs[0].Status, Is.EqualTo(ChatRunStatus.Completed));
    }

    /// <summary>SPEC-20261219-goal-executable RF-002: end_turn com
    /// objetivo ativo é interceptado; quando a tool complete grava
    /// evidência, a run finalmente pode parar.</summary>
    [Test]
    public async Task GoalAtivo_InterceptaEndTurnAteCompleteComEvidencia()
    {
        _emit = "goal_flow";
        await SetAgentLoopAsync(null, null, null);
        var chat = await CriarChatBuildAsync();
        var run = await EnfileirarAsync(chat.Id, "builtin:goal");

        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        Assert.That(runs[0].Status, Is.EqualTo(ChatRunStatus.Completed));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var payloads = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id && e.Type == RunEventWriter.Types.Goal)
            .OrderBy(e => e.Seq)
            .Select(e => e.PayloadJson)
            .ToListAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payloads, Has.Some.Contains("\"transition\":\"active\""));
            Assert.That(payloads, Has.Some.Contains("\"transition\":\"continuation\""));
            Assert.That(payloads, Has.Some.Contains("\"transition\":\"completed\""));
            Assert.That(payloads, Has.None.Contains("\"transition\":\"limit_reached\""));
            Assert.That(_bodies.Any(b => b.Contains(
                "Stop attempt intercepted", StringComparison.Ordinal)), Is.True,
                "a instrução de continuação auditável precisa chegar ao modelo.");
        }
    }

    /// <summary>SPEC-20261219-goal-executable RF-002/RF-003: redefinir a
    /// meta não reinicia o orçamento; no limite a run para e o evento
    /// limit_reached fica auditado.</summary>
    [Test]
    public async Task GoalSemComplete_AtingeLimiteAuditadoSemLoopInfinito()
    {
        _emit = "goal_never_complete";
        await SetAgentLoopAsync(null, null, null);
        var chat = await CriarChatBuildAsync();
        var run = await EnfileirarAsync(chat.Id, "builtin:goal");

        var runs = await AguardarRunsDoChatAsync(chat.Id, 1);
        Assert.That(runs[0].Status, Is.EqualTo(ChatRunStatus.Completed));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var payloads = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id && e.Type == RunEventWriter.Types.Goal)
            .OrderBy(e => e.Seq)
            .Select(e => e.PayloadJson)
            .ToListAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payloads.Count(p => p.Contains(
                "\"transition\":\"continuation\"")), Is.EqualTo(2));
            Assert.That(payloads.Count(p => p.Contains(
                "\"transition\":\"limit_reached\"")), Is.EqualTo(1));
        }
    }

    /// <summary>
    /// SEC ship/steward: uma regra permanente allow não pode substituir a
    /// decisão fresca exigida para push externo — deny/ask continuam valendo,
    /// mas allow vira apenas pré-configuração inerte para essa capability.
    /// </summary>
    [Test]
    public async Task DeliveryScm_PushComRegraAllow_ExigeAprovacaoFresca()
    {
        _emit = "delivery_push";
        await SetAgentLoopAsync(null, null, null);
        string ruleId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rule = new UserPermissionRule
            {
                UserId = _userId,
                Action = "delivery_scm",
                Resource = "delivery_scm:*",
                Effect = "allow",
                Position = 1,
                CreatedAt = 1,
            };
            db.UserPermissionRules.Add(rule);
            await db.SaveChangesAsync();
            ruleId = rule.Id;
        }

        try
        {
            var chat = await CriarChatBuildAsync();
            var approvals = _factory.Services.GetRequiredService<Runs.ChatRunApprovals>();
            var run = await EnfileirarAsync(chat.Id, "builtin:delivery_scm");

            var limite = DateTime.UtcNow.AddSeconds(8);
            while (!approvals.PendingChatIds().Contains(chat.Id))
            {
                using var scope = _factory.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var status = await db.ChatRuns.AsNoTracking()
                    .Where(r => r.Id == run.Id)
                    .Select(r => r.Status)
                    .SingleAsync();
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(status, Is.Not.EqualTo(ChatRunStatus.Completed),
                                    "regra permanente allow não pode publicar push sem decisão fresca.");
                    Assert.That(DateTime.UtcNow, Is.LessThan(limite),
                        "delivery_scm push deveria pedir aprovação explícita fresca.");
                }

                await Task.Delay(200);
            }

            var asked = approvals.PendingAsked(run.Id) as RunApprovalAskedEvent;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(asked?.ArgsPreview, Does.Contain("delivery_scm push"));
                Assert.That(approvals.Resolve(run.Id, chat.Id, "call-delivery-push",
                    approved: false, remember: false, message: null), Is.True);
            }
        }
        finally
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rule = await db.UserPermissionRules.FindAsync(ruleId);
            if (rule is not null)
            {
                db.UserPermissionRules.Remove(rule);
                await db.SaveChangesAsync();
            }
        }
    }

    /// <summary>Regressão: override "prompt" do dono não pode estacionar
    /// a run em always-allow — o preset é automático de verdade (só
    /// negações duras seguem vencendo). Antes do fix a run ficava em
    /// awaiting_approval e o AguardarRuns falhava no timeout.</summary>
    [Test]
    public async Task AlwaysAllow_OverridePrompt_NaoEstaciona()
    {
        _emit = "todo_write";
        await SetAgentLoopAsync(maxRounds: 2, autoChain: false,
            maxAutoChain: 0);
        using (var scope = _factory.Services.CreateScope())
        {
            var overrides = scope.ServiceProvider
                .GetRequiredService<ToolApprovalOverrideService>();
            await overrides.MergeAsync(_userId,
                new Dictionary<string, string?>
                    { ["todo_write"] = "prompt" },
                CancellationToken.None);
        }
        try
        {
            var chat = await CriarChatBuildAsync();
            await EnfileirarAsync(chat.Id, "builtin:todo_write");
            var runs = await AguardarRunsDoChatAsync(chat.Id, 1);

            Assert.That(runs[0].Status,
                Is.EqualTo(ChatRunStatus.Completed),
                "always-allow com override prompt não pode pedir "
                    + "aprovação — o preset decide.");
        }
        finally
        {
            using var scope = _factory.Services.CreateScope();
            var overrides = scope.ServiceProvider
                .GetRequiredService<ToolApprovalOverrideService>();
            await overrides.MergeAsync(_userId,
                new Dictionary<string, string?>
                    { ["todo_write"] = null },
                CancellationToken.None);
        }
    }

    [Test]
    public async Task HookPreToolUse_BloqueiaCall_ExpoeTaxonomiaNoEnvelope()
    {
        // Covers RF-002/AC-01: hook PreToolUse com block vira código seguro.
        _emit = "todo_write";
        await SetAgentLoopAsync(maxRounds: 2, autoChain: false, maxAutoChain: 0);
        var chat = await CriarChatBuildSemRepoAsync();
        var workdir = await WorkdirDoChatAsync(chat.Id);
        var hookDir = Path.Join(workdir, ".openwebui");
        var hookFile = Path.Join(hookDir, "hooks.json");
        Directory.CreateDirectory(hookDir);
        await File.WriteAllTextAsync(hookFile,
            "{\"hooks\":{\"PreToolUse\":[{\"matcher\":\"todo_write\",\"hooks\":[{\"type\":\"command\",\"command\":\"printf hook-block >&2; exit 2\",\"timeout\":5}]}]}}");
        string? hash = null;
        try
        {
            var hooksResponse = await _client.GetAsync(
                $"/api/v1/workspace/repo/hooks?chatId={Uri.EscapeDataString(chat.Id)}");
            var hooksBody = await hooksResponse.Content.ReadAsStringAsync();
            Assert.That(hooksResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK),
                hooksBody);
            using var hooksDoc = JsonDocument.Parse(hooksBody);
            hash = hooksDoc.RootElement.EnumerateArray().Single()
                .GetProperty("trustHash").GetString();
            var trust = await _client.PostAsJsonAsync(
                $"/api/v1/workspace/repo/hooks/trust?chatId={Uri.EscapeDataString(chat.Id)}",
                new { hashes = new[] { hash } });
            Assert.That(trust.StatusCode, Is.EqualTo(HttpStatusCode.OK),
                await trust.Content.ReadAsStringAsync());

            var run = await EnfileirarAsync(chat.Id, "builtin:todo_write");
            await AguardarRunsDoChatAsync(chat.Id, 1);

            AssertRuntimeError(await ToolResultPayloadAsync(run.Id), "hook_denied");
        }
        finally
        {
            if (hash is not null)
            {
                await _client.DeleteAsync(
                    $"/api/v1/workspace/repo/hooks/trust/{hash}?chatId={Uri.EscapeDataString(chat.Id)}");
            }
            if (File.Exists(hookFile))
            {
                File.Delete(hookFile);
            }
        }
    }

    [Test]
    public async Task AdminPolicy_TodoWriteDeny_ExpoeTaxonomiaNoEnvelope()
    {
        // Covers RF-003/AC-03: hard deny admin tem código seguro.
        _emit = "todo_write";
        await SetAgentLoopAsync(maxRounds: 2, autoChain: false, maxAutoChain: 0);
        string policyId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var policy = new AdminPolicyStatement
            {
                Action = PolicyService.ActionToolUse,
                Resource = "builtin:todo_write",
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            };
            db.AdminPolicyStatements.Add(policy);
            await db.SaveChangesAsync();
            policyId = policy.Id;
        }
        try
        {
            var chat = await CriarChatBuildSemRepoAsync();
            var run = await EnfileirarAsync(chat.Id, "builtin:todo_write");
            await AguardarRunsDoChatAsync(chat.Id, 1);

            AssertRuntimeError(await ToolResultPayloadAsync(run.Id), "admin_policy_denied");
        }
        finally
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var policy = await db.AdminPolicyStatements.FindAsync(policyId);
            if (policy is not null)
            {
                db.AdminPolicyStatements.Remove(policy);
                await db.SaveChangesAsync();
            }
        }
    }

    [Test]
    public async Task PermissionRule_TodoWriteDeny_ExpoeTaxonomiaNoEnvelope()
    {
        // Covers RF-003/AC-05: regra ordenada deny tem código seguro.
        _emit = "todo_write";
        await SetAgentLoopAsync(maxRounds: 2, autoChain: false, maxAutoChain: 0);
        string ruleId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rule = new UserPermissionRule
            {
                UserId = _userId,
                Action = "todo_write",
                Resource = "builtin:todo_write",
                Effect = "deny",
                Position = 1,
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            };
            db.UserPermissionRules.Add(rule);
            await db.SaveChangesAsync();
            ruleId = rule.Id;
        }
        try
        {
            var chat = await CriarChatBuildSemRepoAsync();
            var run = await EnfileirarAsync(chat.Id, "builtin:todo_write");
            await AguardarRunsDoChatAsync(chat.Id, 1);

            AssertRuntimeError(await ToolResultPayloadAsync(run.Id), "permission_rule_denied");
        }
        finally
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rule = await db.UserPermissionRules.FindAsync(ruleId);
            if (rule is not null)
            {
                db.UserPermissionRules.Remove(rule);
                await db.SaveChangesAsync();
            }
        }
    }

    [Test]
    public async Task ExternalDirectory_Deny_ExpoeTaxonomiaSemVazarPath()
    {
        // Covers RF-003/AC-06: boundary externo deny tem código seguro sem path.
        _emit = "file_write_external";
        await SetAgentLoopAsync(maxRounds: 2, autoChain: false, maxAutoChain: 0);
        string ruleId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rule = new UserPermissionRule
            {
                UserId = _userId,
                Action = "external_directory",
                Resource = "/tmp/owui-gate-external-denied.txt",
                Effect = "deny",
                Position = 1,
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            };
            db.UserPermissionRules.Add(rule);
            await db.SaveChangesAsync();
            ruleId = rule.Id;
        }
        try
        {
            var chat = await CriarChatBuildSemRepoAsync();
            var run = await EnfileirarAsync(chat.Id, "builtin:file_write");
            await AguardarRunsDoChatAsync(chat.Id, 1);

            var payload = await ToolResultPayloadAsync(run.Id);
            AssertRuntimeError(payload, "external_directory_denied");
            using var doc = JsonDocument.Parse(payload);
            var error = doc.RootElement.GetProperty("result")
                .GetProperty("runtime").GetProperty("error");
            Assert.That(error.GetRawText(),
                Does.Not.Contain("owui-gate-external-denied"));
        }
        finally
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rule = await db.UserPermissionRules.FindAsync(ruleId);
            if (rule is not null)
            {
                db.UserPermissionRules.Remove(rule);
                await db.SaveChangesAsync();
            }
        }
    }

    [Test]
    public async Task SavedApproval_Deny_ExpoeTaxonomiaNoEnvelope()
    {
        // Covers RF-003/AC-07: rejeição durável salva tem código seguro.
        _emit = "todo_write";
        await SetAgentLoopAsync(maxRounds: 2, autoChain: false, maxAutoChain: 0);
        var chat = await CriarChatBuildSemRepoAsync();
        var workdir = await WorkdirDoChatAsync(chat.Id);
        string approvalId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var saved = new SavedApproval
            {
                UserId = _userId,
                Workdir = workdir,
                Tool = "builtin:todo_write",
                ArgPattern = "*",
                Decision = "deny",
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            };
            db.SavedApprovals.Add(saved);
            await db.SaveChangesAsync();
            approvalId = saved.Id;
        }
        try
        {
            var run = await EnfileirarAsync(chat.Id, "builtin:todo_write");
            await AguardarRunsDoChatAsync(chat.Id, 1);

            AssertRuntimeError(await ToolResultPayloadAsync(run.Id), "saved_approval_denied");
        }
        finally
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var saved = await db.SavedApprovals.FindAsync(approvalId);
            if (saved is not null)
            {
                db.SavedApprovals.Remove(saved);
                await db.SaveChangesAsync();
            }
        }
    }

    [Test]
    public async Task SmartJudge_Deny_ExpoeTaxonomiaSemVazarReason()
    {
        // Covers RF-001/AC-01: verdict smart deny vira código seguro.
        _emit = "file_write_smart";
        await SetAgentLoopAsync(maxRounds: 2, autoChain: false, maxAutoChain: 0);
        var chat = await CriarChatBuildSemRepoAsync(preset: "smart");
        var run = await EnfileirarAsync(chat.Id, "builtin:file_write");
        await AguardarRunsDoChatAsync(chat.Id, 1);

        var payload = await ToolResultPayloadAsync(run.Id);
        AssertRuntimeError(payload, "smart_permission_denied");
        using var doc = JsonDocument.Parse(payload);
        var error = doc.RootElement.GetProperty("result")
            .GetProperty("runtime").GetProperty("error");
        Assert.That(error.GetRawText(), Does.Not.Contain("perigoso"));
    }
}
