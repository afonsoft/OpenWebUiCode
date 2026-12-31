using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Cobre os caminhos das runs/notificações que os testes principais não
/// tocam (SPEC-20261007-chat-detached-runs + notifications): rota de
/// pipeline inexistente, loop de tools sem provider, webhooks CRUD+test,
/// sweep de runs órfãs, stop de run finalizada e envio real do
/// <c>WebPushSender</c> contra um push service mock (HttpListener).
/// </summary>
[TestFixture, IsolateEnvironment]
public class RunCoverageTests
{
    private static readonly string[] ActionCandidateCandidatecountCostpolicyArray = [ "action", "candidate", "candidateCount", "costPolicy", "failureClass", "kind", "maxAttemptsPerCandidate", "maxConsecutiveTimeoutsPerCandidate", "nextCandidate", "nextPosition", "position", "qualityPolicy", "requestTimeoutSeconds", "retryable", "runId", "sideEffectFree", "streamIdleTimeoutSeconds", "type", ];
    private static readonly int[] ConstantArray = [ 3, 0, 0, 0 ];

    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;
    private string _mockBase = null!;
    private HttpListener _mock = null!;
    private CancellationTokenSource _mockCts = null!;
    private readonly ConcurrentQueue<string> _received = new();
    private readonly ConcurrentQueue<string[]> _completionToolNames = new();
    private readonly ConcurrentQueue<string?> _completionModels = new();
    private readonly ConcurrentQueue<string> _completionBodies = new();

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-cov-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", $"Data Source={_dbPath}");
        // Falha upstream resolve na 1ª tentativa — sem isso a cadeia
        // fusion/chain gastaria 6 retries (delays de até 10s) por posição.
        Environment.SetEnvironmentVariable("Providers__MaxAttempts", "1");
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();
        _mockBase = StartMock();

        var admin = await SignUpAsync("Admin", "admin@cov.local");
        UseToken(admin.Token);
        var config = AdminConfig.Default with { DefaultUserRole = "user" };
        var updated = await _client.PostAsJsonAsync("/api/v1/auths/admin/config", config);
        Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await updated.Content.ReadAsStringAsync());
        _client.DefaultRequestHeaders.Authorization = null;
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
            _received.Enqueue($"{ctx.Request.HttpMethod} {ctx.Request.Url!.AbsolutePath} {body[..Math.Min(body.Length, 120)]}");

            var path = ctx.Request.Url!.AbsolutePath;
            if (path == "/v1/chat/completions")
            {
                await ServeChatCompletionsAsync(ctx, body, ct);
                continue;
            }
            if (path == "/v1/models")
            {
                await WriteJsonAsync(ctx, 200,
                    "{\"data\":[{\"id\":\"gpt-mock\"},{\"id\":\"gpt-mock-2\"},"
                    + "{\"id\":\"gpt-mock-3\"},{\"id\":\"gpt-mock-bad\"}]}", ct);
                continue;
            }
            if (path == "/pipes/models")
            {
                await WriteJsonAsync(ctx, 200, "[{\"id\":\"covpipe\",\"name\":\"Cov Pipe\"}]", ct);
                continue;
            }
            if (path == "/pipes/chat/completions")
            {
                await ServeSseAsync(ctx, "resposta do pipe", ct);
                continue;
            }
            if (path == "/tool/x")
            {
                await WriteJsonAsync(ctx, 200, "{\"ok\":true,\"value\":42}", ct);
                continue;
            }

            // Webhook e push service: 201 = entregue.
            await WriteJsonAsync(ctx, 201, "{}", ct);
        }
    }

    /// <summary>Delay artificial nas completions stream (teste de attach ao vivo).</summary>
    private volatile int _chatDelayMs;

    /// <summary>Status/corpo forçado de erro nas completions (teste de erro
    /// upstream real exibido na run). 0 = desligado.</summary>
    private volatile int _chatFailStatus;
    private volatile string? _chatFailBody;

    /// <summary>Token de modelo que falha com 429 simulado — a request cujo
    /// campo <c>model</c> contém o token recebe erro de provedor (teste do
    /// fallback de cadeia fusion/chain, SPEC-20261110). null = desligado.</summary>
    private volatile string? _chatFailModel;
    private volatile int _chatFailModelStatus = 429;
    private static readonly string[] Expected = ["gpt-mock-bad", "gpt-mock-2"];

    private static string? TryReadModel(string body)
    {
        try
        {
            return JsonDocument.Parse(body).RootElement
                .TryGetProperty("model", out var m) ? m.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Completion OpenAI-compatível: stream → SSE; não-stream → loop de tools.</summary>
    private static string[] ExtractToolNames(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("tools", out var tools)
                || tools.ValueKind != JsonValueKind.Array)
            {
                return [];
            }
            return tools.EnumerateArray()
                .Select(t => t.TryGetProperty("function", out var fn)
                    && fn.TryGetProperty("name", out var name)
                        ? name.GetString() ?? string.Empty
                        : string.Empty)
                .Where(name => name.Length > 0)
                .ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private async Task ServeChatCompletionsAsync(
        HttpListenerContext ctx, string body, CancellationToken ct)
    {
        _completionToolNames.Enqueue(ExtractToolNames(body));
        _completionModels.Enqueue(TryReadModel(body));
        _completionBodies.Enqueue(body);
        if (_chatFailModel is { } failToken
            && TryReadModel(body) is { } calledModel
            && calledModel.Contains(failToken, StringComparison.Ordinal))
        {
            await WriteJsonAsync(ctx, _chatFailModelStatus,
                "{\"error\":{\"message\":\"rate limit simulado\"}}", ct);
            return;
        }
        if (_chatFailStatus > 0)
        {
            await WriteJsonAsync(ctx, _chatFailStatus,
                _chatFailBody ?? "{}", ct);
            return;
        }
        if (body.Contains("\"stream\":true", StringComparison.Ordinal))
        {
            if (_chatDelayMs > 0)
            {
                await Task.Delay(_chatDelayMs, ct);
            }
            // Loop de tools streamed (SPEC-20261008-modes-streaming): o
            // pedido com tools e sem role=tool devolve a call em chunk;
            // com role=tool já é a resposta final.
            if (body.Contains("\"tools\"", StringComparison.Ordinal))
            {
                if (body.Contains("\"role\":\"tool\"", StringComparison.Ordinal))
                {
                    await ServeSseAsync(ctx, "resposta via tool", ct);
                }
                else
                {
                    await ServeSseToolCallAsync(ctx, ct);
                }
                return;
            }
            await ServeSseAsync(ctx, "resposta mock openai", ct);
            return;
        }

        // Loop de tools: pedido já contém uma mensagem role=tool → resposta final;
        // senão devolve uma tool_call para a tool "x".
        var json = body.Contains("\"role\":\"tool\"", StringComparison.Ordinal)
            ? "{\"choices\":[{\"message\":{\"content\":\"resposta via tool\"}}]}"
            : "{\"choices\":[{\"message\":{\"content\":\"\","
                + "\"tool_calls\":[{\"id\":\"call_1\",\"type\":\"function\","
                + "\"function\":{\"name\":\"x\",\"arguments\":\"{}\"}}]}}]}";
        await WriteJsonAsync(ctx, 200, json, ct);
    }

    /// <summary>SSE OpenAI com uma tool_call completa num único chunk.</summary>
    private static async Task ServeSseToolCallAsync(
        HttpListenerContext ctx, CancellationToken ct)
    {
        var payload =
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,"
            + "\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"x\","
            + "\"arguments\":\"{}\"}}]}}]}\n\n"
            + "data: {\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n"
            + "data: [DONE]\n\n";
        var bytes = Encoding.UTF8.GetBytes(payload);
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "text/event-stream";
        await ctx.Response.OutputStream.WriteAsync(bytes, ct);
        ctx.Response.Close();
    }

    private static async Task ServeSseAsync(
        HttpListenerContext ctx, string content, CancellationToken ct)
    {
        var payload =
            $"data: {{\"choices\":[{{\"index\":0,\"delta\":{{\"content\":\"{content}\"}}}}]}}\n\n"
            + "data: {\"choices\":[{\"index\":0,\"delta\":{}}],\"finish_reason\":\"stop\"}\n\n"
            + "data: [DONE]\n\n";
        var bytes = Encoding.UTF8.GetBytes(payload);
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "text/event-stream";
        await ctx.Response.OutputStream.WriteAsync(bytes, ct);
        ctx.Response.Close();
    }

    private static async Task WriteJsonAsync(
        HttpListenerContext ctx, int status, string json, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        await ctx.Response.OutputStream.WriteAsync(bytes, ct);
        ctx.Response.Close();
    }

    private async Task<AuthResponse> SignUpAsync(string name, string email)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/auths/signup", new SignUpRequest(name, email, "senha123"));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private void UseToken(string token) =>
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

    private async Task<ChatResponse> CriarChatAsync()
    {
        var created = await _client.PostAsJsonAsync(
            "/api/v1/chats/", new ChatUpsertRequest("Chat cov", ["llama3"], []));
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<ChatResponse>())!;
    }

    private async Task<ChatRunResponse> EnfileirarAsync(
        string chatId, string content, string model = "llama3",
        IReadOnlyList<string>? toolIds = null, string? command = null,
        string? commandArgs = null)
    {
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chatId}/messages",
            new EnqueueChatRunRequest(content, model, ToolIds: toolIds,
                Command: command, CommandArgs: commandArgs));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
            await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ChatRunResponse>())!;
    }

    private async Task<ChatRunResponse> AguardarFinalAsync(string chatId, string runId)
    {
        var limite = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < limite)
        {
            var run = await _client.GetFromJsonAsync<ChatRunResponse>(
                $"/api/v1/chats/{chatId}/runs/{runId}");
            Assert.That(run, Is.Not.Null);
            if (run!.Status is not ("queued" or "running"))
            {
                return run;
            }
            await Task.Delay(150);
        }
        Assert.Fail($"Run {runId} não finalizou em 60s.");
        return null!;
    }

    // ---- Runs: caminhos do executor ----

    [Test]
    public async Task Pipeline_PipeInexistente_RunFalhaComErro()
    {
        var auth = await SignUpAsync("Pipe", "pipe@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();

        var run = await EnfileirarAsync(chat.Id, "oi", model: "pipeline:naoexiste");
        var final = await AguardarFinalAsync(chat.Id, run.Id);
        Assert.That(final.Status, Is.EqualTo("completed"),
            "pipe inexistente deve encerrar a run sem travar o executor");

        // O erro sai no stream de attach (replay do backlog).
        using var response = await _client.GetAsync(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/stream?lastSeq=0");
        var body = await response.Content.ReadAsStringAsync();
        Assert.That(body, Does.Contain("naoexiste"));
    }

    [Test]
    public async Task Run_ProviderBogus_FalhaNaExecucao()
    {
        // Model com connection inválida: ResolveProviderAsync lança e o
        // catch-all do executor fecha a run como failed (caminho do meio).
        var auth = await SignUpAsync("Bogus", $"bogus-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();
        var run = await ExecutarDiretoAsync(chat.Id, auth.User.Id,
            "{\"model\":\"llama3\",\"connection\":\"bogus\","
            + "\"messages\":[{\"role\":\"user\",\"content\":\"oi\"}]}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(run.Status, Is.EqualTo(ChatRunStatus.Failed));
            Assert.That(run.Error, Is.Not.Null.And.Not.Empty);
        }
    }

    [Test]
    public async Task Executor_RunFalhada_PersisteErroComoMensagemDoChat()
    {
        // Falha invisível (incidente 2026-11-07 — provider sem créditos):
        // a run morria e nenhuma mensagem ia para o chat — a UI
        // recarregada parecia "travada". Agora a falha é persistida
        // como bloco do assistant.
        var auth = await SignUpAsync("FailVis", $"failvis-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();
        var run = await ExecutarDiretoAsync(chat.Id, auth.User.Id,
            "{\"model\":\"llama3\",\"connection\":\"bogus\","
            + "\"messages\":[{\"role\":\"user\",\"content\":\"oi\"}]}");

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var assistant = await db.ChatMessages
            .Where(m => m.ChatId == chat.Id && m.Role == "assistant")
            .ToListAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(run.Status, Is.EqualTo(ChatRunStatus.Failed));
            Assert.That(assistant, Has.Count.EqualTo(1));
            Assert.That(assistant[0].Content, Does.Contain("⚠️"));
            Assert.That(assistant[0].Content, Does.Contain(run.Error!));
        }
    }

    [Test]
    public async Task Executor_ProviderErroHttp_RunErrorCarregaDetalheUpstream()
    {
        // Incidente 2026-11-07: o chat mostrava só "falhou após N
        // tentativa(s)" — o motivo real do gateway (pool esgotado, quota,
        // modelo inválido) ficava invisível. O erro persistido agora leva
        // o status e o error.message do corpo upstream.
        await ConfigurarOpenAiMockAsync();
        var auth = await SignUpAsync("ErrDetail", $"errdetail-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();

        _chatFailStatus = 400;
        _chatFailBody = "{\"error\":{\"message\":\"combo exhausted: "
            + "cheaperinference 400 quota, kilocode 402 payment_required\"}}";
        ChatRun run;
        try
        {
            run = await ExecutarDiretoAsync(chat.Id, auth.User.Id,
                "{\"model\":\"gpt-mock\","
                + "\"messages\":[{\"role\":\"user\",\"content\":\"oi\"}]}");
        }
        finally
        {
            _chatFailStatus = 0;
            _chatFailBody = null;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(run.Status, Is.EqualTo(ChatRunStatus.Failed));
            Assert.That(run.Error, Does.Contain("400"));
            Assert.That(run.Error, Does.Contain("cheaperinference 400 quota"));
        }
    }

    // Covers SPEC-20261225-prompt-budget-enforcement RF-006/AC-05:
    // overflow mandatório fecha a run com erro tipado não-retryable.
    [Test]
    public async Task Executor_PromptBudgetMandatoryOverflow_ErroTipadoNaoRetryable()
    {
        var auth = await SignUpAsync("PBOverflow", $"pboverflow-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();
        using var scope = _factory.Services.CreateScope();
        var config = scope.ServiceProvider.GetRequiredService<ConfigService>();
        await config.SetAsync("context_window:llama3:tokens", 32_000L);
        await config.SetAsync("prompt_budget:max_share_percent", 5);
        await config.SetAsync("prompt_budget:conversation_reserve_tokens", 32_768);

        ChatRunResponse run;
        try
        {
            run = await EnfileirarAsync(chat.Id, "oi");
            run = await AguardarFinalAsync(chat.Id, run.Id);
        }
        finally
        {
            await config.SetAsync<long?>("context_window:llama3:tokens", null);
            await config.SetAsync<int?>("prompt_budget:max_share_percent", null);
            await config.SetAsync<int?>("prompt_budget:conversation_reserve_tokens", null);
        }

        using var response = await _client.GetAsync(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/stream?lastSeq=0");
        var body = await response.Content.ReadAsStringAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(run.Status, Is.EqualTo("failed"));
            Assert.That(run.Error, Does.Not.Contain("oi"));
            Assert.That(body, Does.Contain(
                "\"errorCode\":\"prompt_budget_mandatory_overflow\""));
            Assert.That(body, Does.Contain("\"errorRetryable\":false"));
        }
    }

    [Test]
    public void UpstreamErrorDetail_ExcecaoNaoHttp_RetornaVazio()
    {
        Assert.That(
            UpstreamErrorFormatter.For(
                new InvalidOperationException("x")),
            Is.EqualTo(string.Empty));
    }

    // RF-004: context-overflow exaure a compactação → a cadeia fusion/
    // adaptive avança para o próximo candidato (janela maior pode caber)
    // em vez de encerrar a run no primeiro modelo do pool.
    [Test]
    public void IsProviderFailure_ContextOverflow_ElegivelParaFallback()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(OpenWebUI.Api.Runs.ChatRunExecutor.IsProviderFailure(
                new InvalidOperationException(
                    "context-overflow: o provedor rejeitou o contexto")),
                Is.True);
            Assert.That(OpenWebUI.Api.Runs.ChatRunExecutor.IsProviderFailure(
                new InvalidOperationException("bug interno qualquer")),
                Is.False);
        }
    }

    [Test]
    public void UpstreamErrorDetail_SemCorpo_SoStatus()
    {
        var detail = UpstreamErrorFormatter.For(
            new ProviderHttpException(
                HttpStatusCode.BadGateway, null, null));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(detail, Does.Contain("502"));
            Assert.That(detail, Does.Not.Contain("—"));
        }
    }

    [Test]
    public void UpstreamErrorDetail_EnvelopeErrorMessage_ExtraiMensagem()
    {
        var detail = UpstreamErrorFormatter.For(
            new ProviderHttpException(
                HttpStatusCode.BadRequest, null,
                "{\"error\":{\"message\":\"combo exhausted: cheaperinference 400\"}}"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(detail, Does.Contain("400"));
            Assert.That(detail, Does.Contain("combo exhausted: cheaperinference 400"));
        }
    }

    [Test]
    public void UpstreamErrorDetail_MessageTopLevel_ExtraiMensagem()
    {
        var detail = UpstreamErrorFormatter.For(
            new ProviderHttpException(
                HttpStatusCode.PaymentRequired, null,
                "{\"message\":\"payment required\"}"));

        Assert.That(detail, Does.Contain("payment required"));
    }

    [Test]
    public void UpstreamErrorDetail_CorpoNaoJson_RecorteBrutoNormalizado()
    {
        var detail = UpstreamErrorFormatter.For(
            new ProviderHttpException(
                HttpStatusCode.InternalServerError, null,
                "upstream\n\tfora   do ar"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(detail, Does.Contain("500"));
            Assert.That(detail, Does.Contain("upstream fora do ar"));
        }
    }

    [Test]
    public void UpstreamErrorDetail_SnippetLongo_TruncaEm300()
    {
        var detail = UpstreamErrorFormatter.For(
            new ProviderHttpException(
                HttpStatusCode.BadGateway, null, new string('a', 400)));

        Assert.That(detail, Has.Length.LessThanOrEqualTo(360));
        Assert.That(detail, Does.EndWith("…"));
    }

    [Test]
    public void UpstreamErrorDetail_CorpoSoEspacos_SoStatus()
    {
        var detail = UpstreamErrorFormatter.For(
            new ProviderHttpException(
                HttpStatusCode.BadGateway, null, "   \n  "));

        Assert.That(detail, Does.Not.Contain("—"));
    }

    [Test]
    public void UpstreamErrorDetail_JsonSemMessage_RecorteBruto()
    {
        var detail = UpstreamErrorFormatter.For(
            new ProviderHttpException(
                HttpStatusCode.BadGateway, null, "{\"code\":42}"));

        Assert.That(detail, Does.Contain("{\"code\":42}"));
    }

    [Test]
    public async Task Executor_ParamsAgentInexistente_SegueParaProvider()
    {
        // Regressão do refactor S3776 (ApplyCommandOverridesAsync): params.agent
        // sem definição não interrompe a run — segue até falhar no provider.
        var auth = await SignUpAsync("AgentOv", $"agentov-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();
        var run = await ExecutarDiretoAsync(chat.Id, auth.User.Id,
            "{\"model\":\"llama3\",\"connection\":\"bogus\","
            + "\"params\":{\"agent\":\"agente-que-nao-existe\"},"
            + "\"messages\":[{\"role\":\"user\",\"content\":\"oi\"}]}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(run.Status, Is.EqualTo(ChatRunStatus.Failed));
            Assert.That(run.Error, Is.Not.Null.And.Not.Empty);
        }
    }

    [Test]
    public async Task Executor_ParamsModePlan_RunFalhaNoProvider()
    {
        // Regressão do refactor S3776 (ResolveRunPreludeAsync +
        // ApplyCommandOverridesAsync): params.mode=plan é aceito no
        // prelúdio e a run segue até falhar no provider inexistente.
        var auth = await SignUpAsync("ModePlan", $"modeplan-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();
        var run = await ExecutarDiretoAsync(chat.Id, auth.User.Id,
            "{\"model\":\"llama3\",\"connection\":\"bogus\","
            + "\"params\":{\"mode\":\"plan\"},"
            + "\"messages\":[{\"role\":\"user\",\"content\":\"oi\"}]}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(run.Status, Is.EqualTo(ChatRunStatus.Failed));
            Assert.That(run.Error, Is.Not.Null.And.Not.Empty);
        }
    }

    [Test]
    public async Task Stop_RunFinalizada_RetornaConflito()
    {
        var auth = await SignUpAsync("Stop", "stop@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();
        var run = await EnfileirarAsync(chat.Id, "oi");
        await AguardarFinalAsync(chat.Id, run.Id);

        var stop = await _client.PostAsync($"/api/v1/chats/{chat.Id}/runs/{run.Id}/stop", null);
        Assert.That(stop.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
    }

    // ---- Executor: wiring da compactação 3-tier (SPEC-20261102) ----

    /// <summary>Semeia configs de compactação num scope curto.</summary>
    private async Task SeedCompactionAsync(string chatId, int threshold,
        double? spawnRatio, int tailMessages, object? pending)
    {
        using var scope = _factory.Services.CreateScope();
        var cfg = scope.ServiceProvider
            .GetRequiredService<OpenWebUI.Infrastructure.Services.ConfigService>();
        await cfg.SetAsync("compaction:threshold", threshold);
        await cfg.SetAsync("compaction:tail_messages", tailMessages);
        if (spawnRatio is not null)
        {
            await cfg.SetAsync("compaction:spawn_ratio", spawnRatio.Value);
        }
        if (pending is not null)
        {
            await cfg.SetAsync($"chat:{chatId}:compaction:pending", pending);
        }
    }

    /// <summary>Restaura as configs globais de compactação (vazam entre
    /// testes do fixture se ficarem).</summary>
    private async Task ResetCompactionAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var cfg = scope.ServiceProvider
            .GetRequiredService<OpenWebUI.Infrastructure.Services.ConfigService>();
        await cfg.SetAsync<int?>("compaction:threshold", null);
        await cfg.SetAsync<int?>("compaction:tail_messages", null);
        await cfg.SetAsync<double?>("compaction:spawn_ratio", null);
    }

    private static string MsgsJson(int count) =>
        string.Join(",", Enumerable.Range(0, count)
            .Select(i => $"{{\"role\":\"user\",\"content\":\"m{i:00}xx\"}}"));

    // RF-003/004/010: pendente semeado + histórico ≥ hard — aplica na
    // fronteira, registra hard-wait e cai na compactação síncrona; a
    // janela sai compactada (fase "compacting") antes do provider falhar.
    [Test]
    public async Task Executor_Compactacao_PendenteEHardWait_Eventos()
    {
        var auth = await SignUpAsync("CompHW", $"comphw-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();
        await SeedCompactionAsync(chat.Id, threshold: 100, spawnRatio: null,
            tailMessages: 2, pending: new
            {
                state = new { cutoff = 5, summary = "PENDENTE SEMEADO" },
                spawnedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                estimateTokens = 40,
            });
        try
        {
            var run = await ExecutarDiretoAsync(chat.Id, auth.User.Id,
                "{\"model\":\"llama3\",\"connection\":\"bogus\","
                + $"\"messages\":[{MsgsJson(40)}]}}");
            Assert.That(run.Status, Is.EqualTo(ChatRunStatus.Failed));

            using var scope = _factory.Services.CreateScope();
            var cfg = scope.ServiceProvider
                .GetRequiredService<OpenWebUI.Infrastructure.Services.ConfigService>();
            // Pendente consumido e estado de compactação persistido.
            var pend = await cfg.GetAsync<JsonElement?>(
                $"chat:{chat.Id}:compaction:pending", null, CancellationToken.None);
            var state = await cfg.GetAsync<JsonElement?>(
                $"chat:{chat.Id}:compaction", null, CancellationToken.None);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var notePayloads = await db.ChatRunEvents.AsNoTracking()
                .Where(e => e.RunId == run.Id && e.Type == RunEventWriter.Types.Note)
                .Select(e => e.PayloadJson)
                .ToListAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(pend, Is.Null);
                Assert.That(state, Is.Not.Null);
                Assert.That(notePayloads, Has.Some.Contains("compaction_applied"));
                Assert.That(notePayloads, Has.Some.Contains("compaction_hard_wait"));
            }
        }
        finally
        {
            await ResetCompactionAsync();
        }
    }

    // RF-002/010: histórico na banda [spawn, hard) — o spawn dispara em
    // background sem bloquear o turno (evento compaction_spawned).
    [Test]
    public async Task Executor_Compactacao_Spawn_Evento()
    {
        var auth = await SignUpAsync("CompSp", $"compsp-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();
        // Banda [0.5*200, 200): 35 msgs * ~5 chars = ~175 chars dentro.
        await SeedCompactionAsync(chat.Id, threshold: 200, spawnRatio: 0.5,
            tailMessages: 2, pending: null);
        try
        {
            var run = await ExecutarDiretoAsync(chat.Id, auth.User.Id,
                "{\"model\":\"llama3\",\"connection\":\"bogus\","
                + $"\"messages\":[{MsgsJson(35)}]}}");
            Assert.That(run.Status, Is.EqualTo(ChatRunStatus.Failed));
        }
        finally
        {
            await ResetCompactionAsync();
        }
    }

    // ---- Webhooks ----

    [Test]
    public async Task Webhook_CrudETest_Completos()
    {
        var auth = await SignUpAsync("Hook", "hook@cov.local");
        UseToken(auth.Token);

        var save = await _client.PostAsJsonAsync("/api/v1/notifications/webhook",
            new NotificationWebhookRequest($"{_mockBase}/hook", ["run.completed"]));
        Assert.That(save.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await save.Content.ReadAsStringAsync());

        // Upsert: mesmo webhook atualizado com novos eventos.
        var update = await _client.PostAsJsonAsync("/api/v1/notifications/webhook",
            new NotificationWebhookRequest($"{_mockBase}/hook", ["run.completed", "run.failed"], false));
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var get = await _client.GetAsync("/api/v1/notifications/webhook");
        Assert.That(get.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        // Dispara o teste — o NotificationService faz POST assinado no mock.
        var test = await _client.PostAsync("/api/v1/notifications/webhook/test", null);
        Assert.That(test.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var result = await test.Content.ReadFromJsonAsync<WebhookTestResponse>();
        Assert.That(result!.Ok, Is.True, $"status {result.StatusCode}");
        var limite = DateTime.UtcNow.AddSeconds(10);
        while (_received.IsEmpty && DateTime.UtcNow < limite)
        {
            await Task.Delay(100);
        }
        Assert.That(_received.Any(r => r.Contains("/hook")), Is.True, "webhook não chegou no mock");

        var del = await _client.DeleteAsync("/api/v1/notifications/webhook");
        Assert.That(del.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var depois = await _client.GetAsync("/api/v1/notifications/webhook");
        Assert.That(depois.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task Webhook_Admin_GlobalERestricoes()
    {
        var auth = await SignUpAsync("HookAdmin", $"hookadmin-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);

        // Usuário comum → 403 no escopo admin.
        var forbidden = await _client.PostAsJsonAsync("/api/v1/notifications/admin/webhook",
            new NotificationWebhookRequest($"{_mockBase}/global", ["x"]));
        Assert.That(forbidden.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

        // Re-login como o admin criado no setup (primeiro signup = admin).
        var admin = await _client.PostAsJsonAsync("/api/v1/auths/signin",
            new SignInRequest("admin@cov.local", "senha123"));
        Assert.That(admin.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var adminAuth = await admin.Content.ReadFromJsonAsync<AuthResponse>();

        UseToken(adminAuth!.Token);
        var save = await _client.PostAsJsonAsync("/api/v1/notifications/admin/webhook",
            new NotificationWebhookRequest($"{_mockBase}/global", ["run.completed"]));
        Assert.That(save.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await save.Content.ReadAsStringAsync());
        var del = await _client.DeleteAsync("/api/v1/notifications/admin/webhook");
        Assert.That(del.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        // Validações: URL inválida, webhook inexistente.
        var bad = await _client.PostAsJsonAsync("/api/v1/notifications/webhook",
            new NotificationWebhookRequest("notaurl", ["x"]));
        Assert.That(bad.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var inexistente = await _client.DeleteAsync("/api/v1/notifications/admin/webhook");
        Assert.That(inexistente.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    // ---- Web Push real (sender + VAPID gerado/persistido) ----

    [Test]
    public async Task WebPush_SenderReal_MockRecebeEntrega()
    {
        var auth = await SignUpAsync("PushReal", $"pushreal-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);

        // Chaves válidas (EC P-256 + auth de 16 bytes, base64url) geradas em build.
        var endpoint = $"{_mockBase}/push/{Guid.NewGuid():N}";
        var sub = await _client.PostAsJsonAsync("/api/v1/notifications/push/subscriptions",
            new PushSubscriptionRequest(endpoint,
                new PushSubscriptionKeys(
                    "BMJSvet1XxjmdWY2-z17oRIgoIBYnx5x0OowCwqn_gMushfv21DFZYdnC_-8G3AI4lyimQJHoVqZS-p0hPrEAWg",
                    "WOb6rGjrpzlZZnvkDhkg6A"),
                "nunit"));
        Assert.That(sub.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await sub.Content.ReadAsStringAsync());

        // VAPID key é gerada e persistida na primeira chamada; a segunda reusa.
        var k1 = await _client.GetFromJsonAsync<VapidPublicKeyResponse>(
            "/api/v1/notifications/push/vapid-key");
        var k2 = await _client.GetFromJsonAsync<VapidPublicKeyResponse>(
            "/api/v1/notifications/push/vapid-key");
        Assert.That(k1!.PublicKey, Is.EqualTo(k2!.PublicKey));

        var chat = await CriarChatAsync();
        var run = await EnfileirarAsync(chat.Id, "notifica");
        var final = await AguardarFinalAsync(chat.Id, run.Id);
        // O push dispara em qualquer desfecho terminal (completed ou failed).
        Assert.That(final.Status, Is.AnyOf("completed", "failed"));

        var limite = DateTime.UtcNow.AddSeconds(15);
        while (!_received.Any(r => r.Contains("/push/")) && DateTime.UtcNow < limite)
        {
            await Task.Delay(200);
        }
        Assert.That(_received.Any(r => r.StartsWith("POST /push/", StringComparison.Ordinal)),
            Is.True, "push não chegou no mock");
    }

    [Test]
    public async Task PushSubscription_Delete_SemEndpoint_400()
    {
        var auth = await SignUpAsync("PushDel", $"pushdel-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var del = await _client.DeleteAsync("/api/v1/notifications/push/subscriptions");
        Assert.That(del.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    // ---- Dispatcher: sweep de runs órfãs no boot ----

    [Test]
    public async Task Dispatcher_Boot_MarcaRunOrfaComoInterrompida()
    {
        var auth = await SignUpAsync("Orpha", $"orpha-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();

        // Semeia uma run "running" direto no banco — como se o servidor
        // tivesse caído no meio da execução.
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ChatRuns.Add(new ChatRun
            {
                ChatId = chat.Id,
                UserId = auth.User.Id,
                Model = "llama3",
                Status = ChatRunStatus.Running,
                RequestJson = "{\"model\":\"llama3\",\"messages\":[]}",
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                StartedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            });
            await db.SaveChangesAsync();
        }
        var orfaId = await DbChatRunIdAsync(chat.Id);

        // Um segundo host sobre o MESMO banco executa o sweep no boot.
        using var factory2 = new WebApplicationFactory<Program>();
        _ = factory2.Server; // força o boot (dispatcher + sweep)
        using var client2 = factory2.CreateClient();
        client2.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", auth.Token);

        var limite = DateTime.UtcNow.AddSeconds(30);
        ChatRunResponse? run = null;
        while (DateTime.UtcNow < limite)
        {
            run = await _client.GetFromJsonAsync<ChatRunResponse>(
                $"/api/v1/chats/{chat.Id}/runs/{orfaId}");
            if (run!.Status == "interrupted")
            {
                break;
            }
            await Task.Delay(200);
        }
        Assert.That(run!.Status, Is.EqualTo("interrupted"));
    }

    // ---- Caminho de sucesso (provider OpenAI-compatível mockado) ----

    private async Task ConfigurarOpenAiMockAsync()
    {
        var admin = await _client.PostAsJsonAsync("/api/v1/auths/signin",
            new SignInRequest("admin@cov.local", "senha123"));
        var adminAuth = await admin.Content.ReadFromJsonAsync<AuthResponse>();
        UseToken(adminAuth!.Token);
        var conn = await _client.PostAsJsonAsync("/api/v1/configs/connections",
            new ConnectionsConfig([], [$"{_mockBase}/v1"], ["sk-cov"]));
        Assert.That(conn.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await conn.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task Run_Sucesso_Streaming_PersisteAssistant()
    {
        await ConfigurarOpenAiMockAsync();
        var auth = await SignUpAsync("Ok", $"ok-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();

        var run = await EnfileirarAsync(chat.Id, "oi", model: "gpt-mock");
        var final = await AguardarFinalAsync(chat.Id, run.Id);
        Assert.That(final.Status, Is.EqualTo("completed"), final.Error);

        // Replay do backlog: o attach de uma run finalizada devolve tudo.
        using var stream = await _client.GetAsync(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/stream?lastSeq=0");
        var body = await stream.Content.ReadAsStringAsync();
        Assert.That(body, Does.Contain("resposta mock openai"));
        Assert.That(body, Does.Contain("[DONE]"));

        // Mensagem persistida no chat.
        var chatAfter = await _client.GetFromJsonAsync<ChatResponse>($"/api/v1/chats/{chat.Id}");
        Assert.That(chatAfter!.Messages.Any(
            m => m.Role == "assistant" && m.Content.Contains("resposta mock openai")), Is.True);
    }

    [Test]
    public async Task Run_AttachAoVivo_RecebeEventosLive()
    {
        await ConfigurarOpenAiMockAsync();
        var auth = await SignUpAsync("Live", $"live-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();

        _chatDelayMs = 1200;
        try
        {
            var run = await EnfileirarAsync(chat.Id, "oi", model: "gpt-mock");

            // Attach enquanto a run ainda executa → caminho de assinante vivo.
            using var stream = await _client.GetAsync(
                $"/api/v1/chats/{chat.Id}/runs/{run.Id}/stream?lastSeq=0");
            var body = await stream.Content.ReadAsStringAsync();
            Assert.That(body, Does.Contain("resposta mock openai"));

            var final = await AguardarFinalAsync(chat.Id, run.Id);
            Assert.That(final.Status, Is.EqualTo("completed"));
        }
        finally
        {
            _chatDelayMs = 0;
        }
    }

    [Test]
    public async Task Run_Tools_LoopExecuta_AteRespostaFinal()
    {
        await ConfigurarOpenAiMockAsync();
        var auth = await SignUpAsync("Loop", $"loop-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var spec = "{\"type\":\"function\",\"function\":{\"name\":\"x\"}}";
        var toolResponse = await _client.PostAsJsonAsync("/api/v1/tools/",
            new ToolUpsertRequest("X", "x", spec, $"{_mockBase}/tool/x"));
        Assert.That(toolResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var tool = await toolResponse.Content.ReadFromJsonAsync<ToolResponse>();

        var chat = await CriarChatAsync();
        var run = await EnfileirarAsync(chat.Id, "usa tool", model: "gpt-mock",
            toolIds: [tool!.Id]);
        var final = await AguardarFinalAsync(chat.Id, run.Id);
        Assert.That(final.Status, Is.EqualTo("completed"), final.Error);

        // O provider pediu a tool e o executor chamou o endpoint mockado.
        var limite = DateTime.UtcNow.AddSeconds(10);
        while (!_received.Any(r => r.StartsWith("POST /tool/x")) && DateTime.UtcNow < limite)
        {
            await Task.Delay(100);
        }
        Assert.That(_received.Any(r => r.StartsWith("POST /tool/x")), Is.True);

        using var stream = await _client.GetAsync(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/stream?lastSeq=0");
        var body = await stream.Content.ReadAsStringAsync();
        Assert.That(body, Does.Contain("resposta via tool"));
    }

    [Test]
    public async Task Pipeline_Sucesso_StreamingCompleto()
    {
        await ConfigurarOpenAiMockAsync();
        var auth = await SignUpAsync("PipeOk", $"pipeok-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);

        // Precisa de admin para registrar o servidor de pipelines.
        var admin = await _client.PostAsJsonAsync("/api/v1/auths/signin",
            new SignInRequest("admin@cov.local", "senha123"));
        var adminAuth = await admin.Content.ReadFromJsonAsync<AuthResponse>();
        UseToken(adminAuth!.Token);
        var server = await _client.PostAsJsonAsync("/api/v1/pipelines/",
            new PipelineServerRequest("covpipes", $"{_mockBase}/pipes", null));
        Assert.That(server.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await server.Content.ReadAsStringAsync());

        UseToken(auth.Token);
        var chat = await CriarChatAsync();
        var run = await EnfileirarAsync(chat.Id, "oi", model: "pipeline:covpipe");
        var final = await AguardarFinalAsync(chat.Id, run.Id);
        Assert.That(final.Status, Is.EqualTo("completed"), final.Error);

        using var stream = await _client.GetAsync(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/stream?lastSeq=0");
        var body = await stream.Content.ReadAsStringAsync();
        Assert.That(body, Does.Contain("resposta do pipe"));
    }

    [Test]
    public async Task Arena_SemEntry_CompletaComErroNoStream()
    {
        var auth = await SignUpAsync("Arena", $"arena-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();
        var run = await EnfileirarAsync(chat.Id, "oi", model: "arena:ghost");
        var final = await AguardarFinalAsync(chat.Id, run.Id);
        Assert.That(final.Status, Is.EqualTo("completed"));
    }

    // ---- Cadeia fusion/chain (SPEC-20261110 fusion-fallback-chain) ----

    // Leader 1 falha no provider (429 simulado) → a run avança para o
    // Leader 2 ANTES do sidekick (ordem declarada) e completa nele.
    [Test]
    public async Task Fusion_LeaderFalha_AvancaParaLeader2ECompleta()
    {
        await ConfigurarOpenAiMockAsync();
        var auth = await SignUpAsync("Fus", $"fus-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();

        _chatFailModel = "gpt-mock-bad";
        try
        {
            var run = await EnfileirarAsync(chat.Id, "oi",
                model: "fusion:gpt-mock-bad,gpt-mock-2>gpt-mock");
            var final = await AguardarFinalAsync(chat.Id, run.Id);
            Assert.That(final.Status, Is.EqualTo("completed"), final.Error);

            using var stream = await _client.GetAsync(
                $"/api/v1/chats/{chat.Id}/runs/{run.Id}/stream?lastSeq=0");
            var body = await stream.Content.ReadAsStringAsync();
            Assert.That(body, Does.Contain("Fallback 2/3: gpt-mock-2"));
            Assert.That(body, Does.Contain("\"kind\":\"fusion\""));
            Assert.That(body, Does.Contain("advance_candidate"));
            // O fusion injeta as tools de orquestração → o mock responde
            // tool_call e o loop fecha com a resposta pós-tool.
            Assert.That(body, Does.Contain("resposta via tool"));

            using var scope = _factory.Services.CreateScope();
            var config = scope.ServiceProvider
                .GetRequiredService<ConfigService>();
            using (Assert.EnterMultipleScope())
            {
                // fusion.active registra a posição que venceu; fusion.sidekick
                // herda a cadeia dos filhos (sidekicks → leaders, formato chain:).
                Assert.That(await config.GetAsync<string?>(
                    $"r:{run.Id}:fusion.active", null, CancellationToken.None),
                    Is.EqualTo("gpt-mock-2"));
                Assert.That(await config.GetAsync<string?>(
                    $"r:{run.Id}:fusion.sidekick", null, CancellationToken.None),
                    Is.EqualTo(
                        "chain:gpt-mock,gpt-mock-bad,gpt-mock-2"));
            }
        }
        finally
        {
            _chatFailModel = null;
        }
    }

    [Test]
    public async Task Fusion_CommandBuiltinReadOnly_NaoAmpliaContratoDeTools()
    {
        // `/security-review` tem contrato read-only do agente builtin: mesmo
        // quando o modelo é fusion, o executor não pode acrescentar tools de
        // team/todo fora dessa allowlist.
        await ConfigurarOpenAiMockAsync();
        var auth = await SignUpAsync("FusSec", $"fussec-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();
        _completionToolNames.Clear();

        var run = await EnfileirarAsync(chat.Id, "x",
            model: "fusion:gpt-mock-2>gpt-mock",
            command: "security-review", commandArgs: "quick o diff atual");
        var final = await AguardarFinalAsync(chat.Id, run.Id);
        Assert.That(final.Status, Is.EqualTo("completed"), final.Error);

        var toolNames = _completionToolNames.FirstOrDefault(names => names.Length > 0);
        Assert.That(toolNames, Is.Not.Null, "completion inicial não anunciou tools");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(toolNames, Does.Contain("builtin_delegate_task"));
            Assert.That(toolNames, Does.Contain("builtin_review_context"));
            Assert.That(toolNames, Does.Not.Contain("builtin_team_task"));
            Assert.That(toolNames, Does.Not.Contain("builtin_team_message"));
            Assert.That(toolNames, Does.Not.Contain("builtin_team_status"));
            Assert.That(toolNames, Does.Not.Contain("builtin_agent_catalog"));
            Assert.That(toolNames, Does.Not.Contain("builtin_todo_write"));
        }
    }

    // Toda a cadeia falha → a run termina failed com erro de provedor.
    [Test]
    public async Task Fusion_CadeiaEsgotada_RunFalha()
    {
        await ConfigurarOpenAiMockAsync();
        var auth = await SignUpAsync("FusAll", $"fusall-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();

        _chatFailModel = "gpt-mock";
        try
        {
            var run = await EnfileirarAsync(chat.Id, "oi",
                model: "fusion:gpt-mock-bad>gpt-mock-3");
            var final = await AguardarFinalAsync(chat.Id, run.Id);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(final.Status, Is.EqualTo("failed"));
                Assert.That(final.Error, Is.Not.Null.And.Not.Empty);
            }

            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var payloads = await db.ChatRunEvents.AsNoTracking()
                .Where(e => e.RunId == run.Id && e.Type == "routing_decision")
                .OrderBy(e => e.Seq)
                .Select(e => e.PayloadJson)
                .ToListAsync();
            Assert.That(payloads, Has.Count.EqualTo(4));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(payloads[1], Does.Contain("advance_candidate"));
                Assert.That(payloads[1], Does.Contain("\"sideEffectFree\":true"),
                    "avanço só acontece sem side-effects de tool na posição que falhou");
                Assert.That(payloads[3], Does.Contain("exhausted"));
            }
        }
        finally
        {
            _chatFailModel = null;
        }
    }

    // Candidato fora do catálogo: a ref é rejeitada antes de qualquer
    // chamada upstream — validação server-side contra id forjado.
    [Test]
    public async Task Fusion_CandidatoForaDoCatalogo_RunFalha()
    {
        await ConfigurarOpenAiMockAsync();
        var auth = await SignUpAsync("FusCat", $"fuscat-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();

        var run = await EnfileirarAsync(chat.Id, "oi",
            model: "fusion:gpt-mock,fora-do-catalogo>gpt-mock-2");
        var final = await AguardarFinalAsync(chat.Id, run.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.EqualTo("failed"));
            Assert.That(final.Error, Does.Contain("model_not_in_catalog"));
        }
    }

    // SPEC-20261224-delegate-model-effort-overrides RF-004: refs compostas
    // não podem atravessar o tier herdado — todas as folhas são verificadas
    // antes do provider, inclusive chain: que reescreve candidatos por tentativa.
    [Test]
    public async Task CompositeRefs_FolhaAcimaDoTierHerdado_FalhamAntesDoProvider()
    {
        await ConfigurarOpenAiMockAsync();
        var auth = await SignUpAsync("CompBudget", $"compbudget-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ModelEntries.Add(new ModelEntry
            {
                Id = "gpt-mock-2", Name = "gpt-mock-2", UserId = "public",
                IsActive = true,
                MetaJson = """{"cost":{"input":30,"output":60}}""",
            });
            await db.SaveChangesAsync();
        }

        foreach (var model in new[]
        {
            "chain:gpt-mock,gpt-mock-2",
            "fusion:gpt-mock>gpt-mock-2",
            "adaptive:gpt-mock,gpt-mock-2",
        })
        {
            var chat = await CriarChatAsync();
            var completionsBefore = CompletionRequestCount();
            var requestJson = $$"""{"model":"{{model}}","messages":[{"role":"user","content":"oi"}]}""";
            var run = await ExecutarDiretoAsync(
                chat.Id, auth.User.Id, requestJson,
                runModel: model, inheritedMaxTier: 0);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(run.Status, Is.EqualTo(ChatRunStatus.Failed), model);
                Assert.That(run.Error, Does.Contain("no_model_in_tier"), model);
                Assert.That(run.Error, Does.Contain("gpt-mock-2"), model);
                Assert.That(CompletionRequestCount(), Is.EqualTo(completionsBefore), model);
            }
        }
    }

    private int CompletionRequestCount() =>
        _received.Count(entry => entry.StartsWith(
            "POST /v1/chat/completions ", StringComparison.Ordinal));

    // chain:{m1,m2} sem orquestração: avança por falha de provedor e
    // completa na segunda posição.
    [Test]
    public async Task Chain_RefAvanca_ECompleta()
    {
        await ConfigurarOpenAiMockAsync();
        var auth = await SignUpAsync("Chn", $"chn-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();

        _chatFailModel = "gpt-mock-bad";
        _completionModels.Clear();
        try
        {
            var run = await EnfileirarAsync(chat.Id, "oi",
                model: "chain:gpt-mock-bad,gpt-mock-2");
            var final = await AguardarFinalAsync(chat.Id, run.Id);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(final.Status, Is.EqualTo("completed"), final.Error);
                // Covers RF-004/AC-006: o provider recebe o candidato concreto
                // de cada tentativa — nunca o ref chain nem o modelo que falhou.
                Assert.That(_completionModels.ToArray(),
                    Is.EqualTo(Expected));
            }

            using var stream = await _client.GetAsync(
                $"/api/v1/chats/{chat.Id}/runs/{run.Id}/stream?lastSeq=0");
            var body = await stream.Content.ReadAsStringAsync();
            Assert.That(body, Does.Contain("Fallback 2/2: gpt-mock-2"));
            Assert.That(body, Does.Contain("resposta mock openai"));
            Assert.That(body, Does.Contain("event: routing_decision"));
            Assert.That(body, Does.Contain("start_candidate"));
            Assert.That(body, Does.Contain("advance_candidate"));
            Assert.That(body, Does.Contain("\"failureClass\":\"http_429\""));
            Assert.That(body, Does.Contain("\"costPolicy\":\"budget_tier_gate\""));
            Assert.That(body, Does.Contain("\"qualityPolicy\":\"declared_order\""));

            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var actions = await db.ChatRunEvents.AsNoTracking()
                .Where(e => e.RunId == run.Id && e.Type == "routing_decision")
                .OrderBy(e => e.Seq)
                .Select(e => e.PayloadJson)
                .ToListAsync();
            Assert.That(actions, Has.Count.EqualTo(3));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(actions[0], Does.Contain("start_candidate"));
                Assert.That(actions[1], Does.Contain("advance_candidate"));
                Assert.That(actions[2], Does.Contain("start_candidate"));
            }
        }
        finally
        {
            _chatFailModel = null;
        }
    }

    // Covers SPEC-20261225-typed-routing-fallback RF-004: depois do fallback,
    // o candidato ativo reentra na serialização do provider com reasoning e
    // structured-output resolvidos pelo perfil desse candidato, não do que falhou.
    [Test]
    public async Task Chain_FallbackRecomputaReasoningEStructuredDoCandidato()
    {
        await ConfigurarOpenAiMockAsync();
        var auth = await SignUpAsync("Recompute", $"recompute-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();
        const string schema = """
            {"type":"object","properties":{"summary":{"type":"string"}},"required":["summary"],"additionalProperties":false}
            """;
        using var badProfile = JsonDocument.Parse(
            """{"reasoningEfforts":["low"],"structuredOutput":"unsupported"}""");
        using var goodProfile = JsonDocument.Parse(
            """{"reasoningEfforts":["low","high"],"structuredOutput":"provider-native-json-schema"}""");
        using var scope = _factory.Services.CreateScope();
        var config = scope.ServiceProvider.GetRequiredService<ConfigService>();
        await config.SetAsync(ModelExecutionProfileResolver.OverrideKey,
            new Dictionary<string, JsonElement>
            {
                ["gpt-mock-bad"] = badProfile.RootElement.Clone(),
                ["gpt-mock-2"] = goodProfile.RootElement.Clone(),
            });
        _chatFailModel = "gpt-mock-bad";
        _chatFailModelStatus = 429;
        _completionBodies.Clear();

        ChatRun run;
        try
        {
            run = await ExecutarDiretoAsync(chat.Id, auth.User.Id,
                "{\"model\":\"chain:gpt-mock-bad,gpt-mock-2\",\"stream\":true,"
                + "\"params\":{\"reasoning_effort\":\"high\"},"
                + "\"messages\":[{\"role\":\"user\",\"content\":\"oi\"}]}",
                configureRun: r =>
                    StructuredOutput.AttachContract(
                        r, new StructuredOutputContract(
                            schema, StructuredOutput.Permissive)));
        }
        finally
        {
            _chatFailModel = null;
            _chatFailModelStatus = 429;
            await config.SetAsync(ModelExecutionProfileResolver.OverrideKey,
                new Dictionary<string, JsonElement>());
        }

        var bodies = _completionBodies.ToArray()
            .Where(body => TryReadModel(body) is "gpt-mock-bad" or "gpt-mock-2")
            .TakeLast(2).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(run.Status, Is.EqualTo(ChatRunStatus.Completed), run.Error);
            Assert.That(bodies, Has.Length.EqualTo(2));
        }
        using var first = JsonDocument.Parse(bodies[0]);
        using var second = JsonDocument.Parse(bodies[1]);
        var firstReasoning = first.RootElement.GetProperty("reasoning_effort").GetString();
        var firstHasResponseFormat = first.RootElement.TryGetProperty("response_format", out _);
        var secondReasoning = second.RootElement.GetProperty("reasoning_effort").GetString();
        var secondResponseFormat = second.RootElement.GetProperty("response_format")
            .GetProperty("type").GetString();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(TryReadModel(bodies[0]), Is.EqualTo("gpt-mock-bad"));
            Assert.That(firstReasoning, Is.EqualTo("low"));
            Assert.That(firstHasResponseFormat, Is.False);
            Assert.That(TryReadModel(bodies[1]), Is.EqualTo("gpt-mock-2"));
            Assert.That(secondReasoning, Is.EqualTo("high"));
            Assert.That(secondResponseFormat, Is.EqualTo("json_schema"));
        }
    }

    // Covers RF-003/AC-001: HTTP 400 é permanente e não queima o próximo
    // candidato da chain apenas porque existe fallback declarado.
    [Test]
    public async Task Chain_FalhaPermanente400_NaoAvancaParaFallback()
    {
        await ConfigurarOpenAiMockAsync();
        var auth = await SignUpAsync("Chn4", $"chn4-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();

        _chatFailModel = "gpt-mock-bad";
        _chatFailModelStatus = 400;
        try
        {
            var run = await EnfileirarAsync(chat.Id, "oi",
                model: "chain:gpt-mock-bad,gpt-mock-2");
            var final = await AguardarFinalAsync(chat.Id, run.Id);
            Assert.That(final.Status, Is.EqualTo("failed"), final.Error);

            using var stream = await _client.GetAsync(
                $"/api/v1/chats/{chat.Id}/runs/{run.Id}/stream?lastSeq=0");
            var body = await stream.Content.ReadAsStringAsync();
            Assert.That(body, Does.Not.Contain("Fallback 2/2: gpt-mock-2"));
            Assert.That(body, Does.Contain("permanent_failure"));
            Assert.That(body, Does.Contain("\"failureClass\":\"invalid_request\""));

            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var payloads = await db.ChatRunEvents.AsNoTracking()
                .Where(e => e.RunId == run.Id && e.Type == "routing_decision")
                .OrderBy(e => e.Seq)
                .Select(e => e.PayloadJson)
                .ToListAsync();
            Assert.That(payloads, Has.Count.EqualTo(2));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(payloads[0], Does.Contain("start_candidate"));
                Assert.That(payloads[1], Does.Contain("permanent_failure"));
            }

            Assert.That(payloads[1], Does.Not.Contain("rate limit simulado"));
            using var routingEvent = JsonDocument.Parse(payloads[1]);
            Assert.That(routingEvent.RootElement.EnumerateObject()
                    .Select(p => p.Name).Order().ToArray(),
                Is.EqualTo(ActionCandidateCandidatecountCostpolicyArray));
        }
        finally
        {
            _chatFailModel = null;
            _chatFailModelStatus = 429;
        }
    }

    // ---- Pool adaptive (SPEC-20261110 adaptive-model-pool) ----

    // Preferido (M1) falha no provider → a run avança para M2 e
    // completa; a posição que venceu vira sticky e a que falhou
    // acumula reputação negativa nos kvs do chat.
    [Test]
    public async Task Adaptive_PreferidoFalha_AvancaCompletaEGravaEstado()
    {
        await ConfigurarOpenAiMockAsync();
        var auth = await SignUpAsync("Adp", $"adp-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();

        _chatFailModel = "gpt-mock-bad";
        try
        {
            var run = await EnfileirarAsync(chat.Id, "oi",
                model: "adaptive:gpt-mock-bad,gpt-mock-2");
            var final = await AguardarFinalAsync(chat.Id, run.Id);
            Assert.That(final.Status, Is.EqualTo("completed"), final.Error);

            using var stream = await _client.GetAsync(
                $"/api/v1/chats/{chat.Id}/runs/{run.Id}/stream?lastSeq=0");
            var body = await stream.Content.ReadAsStringAsync();
            Assert.That(body, Does.Contain("Fallback 2/2: gpt-mock-2"));
            Assert.That(body, Does.Contain("resposta mock openai"));
            Assert.That(body, Does.Contain("\"kind\":\"adaptive\""));
            Assert.That(body, Does.Contain("advance_candidate"));

            using var scope = _factory.Services.CreateScope();
            var config = scope.ServiceProvider
                .GetRequiredService<ConfigService>();
            using (Assert.EnterMultipleScope())
            {
                // Posição que venceu vira o sticky do chat; a que falhou
                // acumula falha consecutiva no índice 0.
                Assert.That(await config.GetAsync<string?>(
                    $"r:{run.Id}:adaptive.active", null, CancellationToken.None),
                    Is.EqualTo("gpt-mock-2"));
                Assert.That(await config.GetAsync(
                    $"c:{chat.Id}:adaptive.sticky", 0, CancellationToken.None),
                    Is.EqualTo(1));
                Assert.That(await config.GetAsync(
                    $"c:{chat.Id}:adaptive.fails", new int[4],
                    CancellationToken.None),
                    Is.EqualTo([1, 0, 0, 0]));
            }
        }
        finally
        {
            _chatFailModel = null;
        }
    }

    // Preferido queimado (fails[0] >= K) → a run começa direto no
    // sticky, sem tentar M1; a fase publicada explica o start.
    [Test]
    public async Task Adaptive_PreferidoQueimado_IniciaNoSticky()
    {
        await ConfigurarOpenAiMockAsync();
        var auth = await SignUpAsync("AdpS", $"adps-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();

        using (var scope = _factory.Services.CreateScope())
        {
            var config = scope.ServiceProvider
                .GetRequiredService<ConfigService>();
            await config.SetAsync(
                $"c:{chat.Id}:adaptive.fails", ConstantArray,
                CancellationToken.None);
            await config.SetAsync(
                $"c:{chat.Id}:adaptive.sticky", 1, CancellationToken.None);
        }

        var run = await EnfileirarAsync(chat.Id, "oi",
            model: "adaptive:gpt-mock-bad,gpt-mock-2");
        var final = await AguardarFinalAsync(chat.Id, run.Id);
        Assert.That(final.Status, Is.EqualTo("completed"), final.Error);

        using var stream = await _client.GetAsync(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/stream?lastSeq=0");
        var body = await stream.Content.ReadAsStringAsync();
        Assert.That(body, Does.Contain("Sticky: iniciando em gpt-mock-2"));
        // gpt-mock-bad nunca foi chamado — não houve fallback intra-run.
        Assert.That(body, Does.Not.Contain("Fallback"));
    }

    // Candidato fora do catálogo: a ref é rejeitada antes de qualquer
    // chamada upstream — validação server-side contra id forjado.
    [Test]
    public async Task Adaptive_CandidatoForaDoCatalogo_RunFalha()
    {
        await ConfigurarOpenAiMockAsync();
        var auth = await SignUpAsync("AdpC", $"adpc-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();

        var run = await EnfileirarAsync(chat.Id, "oi",
            model: "adaptive:gpt-mock,fora-do-catalogo");
        var final = await AguardarFinalAsync(chat.Id, run.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.EqualTo("failed"));
            Assert.That(final.Error, Does.Contain("model_not_in_catalog"));
        }
    }

    // ---- Executor direto: falhas antes do provider ----

    private async Task<ChatRun> ExecutarDiretoAsync(
        string chatId, string userId, string requestJson,
        string? runModel = null, int? inheritedMaxTier = null,
        Action<ChatRun>? configureRun = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var run = new ChatRun
        {
            ChatId = chatId,
            UserId = userId,
            Model = runModel ?? "llama3",
            Status = ChatRunStatus.Running,
            RequestJson = requestJson,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            StartedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        configureRun?.Invoke(run);
        db.ChatRuns.Add(run);
        await db.SaveChangesAsync();
        if (inheritedMaxTier is not null)
        {
            var config = scope.ServiceProvider.GetRequiredService<ConfigService>();
            await config.SetAsync(
                $"r:{run.Id}:agent.maxtier", inheritedMaxTier.Value,
                CancellationToken.None);
        }

        var executor = scope.ServiceProvider
            .GetRequiredService<OpenWebUI.Api.Runs.ChatRunExecutor>();
        await executor.ExecuteAsync(run, CancellationToken.None);
        return run;
    }

    [Test]
    public async Task Executor_RequestJsonInvalido_FalhaAntesDeExecutar()
    {
        var auth = await SignUpAsync("BadJson", $"badjson-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();
        var run = await ExecutarDiretoAsync(chat.Id, "qualquer", "nao-e-json{");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(run.Status, Is.EqualTo(ChatRunStatus.Failed));
            Assert.That(run.Error, Does.Contain("inválido"));
        }
    }

    [Test]
    public async Task Executor_UsuarioInexistente_FalhaAntesDeExecutar()
    {
        var auth = await SignUpAsync("NoUser", $"nouser-{Guid.NewGuid():N}@cov.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();
        var run = await ExecutarDiretoAsync(chat.Id, "user-que-nao-existe",
            "{\"model\":\"llama3\",\"messages\":[]}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(run.Status, Is.EqualTo(ChatRunStatus.Failed));
            Assert.That(run.Error, Does.Contain("não encontrado"));
        }
    }

    // ---- Broadcaster unitário (backlog trim, closed, subscribe vivo) ----

    [Test]
    public async Task Broadcaster_RunFechada_DescartaPublishEReplayaBacklog()
    {
        var broadcaster = new OpenWebUI.Infrastructure.Services.ChatRunBroadcaster();
        broadcaster.Publish("r", "data: a");
        broadcaster.Complete("r");
        broadcaster.Publish("r", "data: b"); // cai fora — stream fechada
        broadcaster.Complete("inexistente"); // no-op

        var eventos = new List<OpenWebUI.Infrastructure.Services.ChatRunBroadcaster.RunEvent>();
        await foreach (var e in broadcaster.SubscribeAsync("r"))
        {
            eventos.Add(e);
        }
        Assert.That(eventos, Has.Count.EqualTo(1));
        Assert.That(eventos[0].Payload, Is.EqualTo("data: a"));
    }

    [Test]
    public async Task Broadcaster_SubscribeVivo_RecebePublishEEncerra()
    {
        var broadcaster = new OpenWebUI.Infrastructure.Services.ChatRunBroadcaster();
        var eventos = new List<OpenWebUI.Infrastructure.Services.ChatRunBroadcaster.RunEvent>();

        var leitura = Task.Run(async () =>
        {
            await foreach (var e in broadcaster.SubscribeAsync("r"))
            {
                eventos.Add(e);
            }
        });

        // Garante a inscrição antes de publicar.
        await Task.Delay(50);
        broadcaster.Publish("r", "data: live");
        broadcaster.Complete("r");

        await leitura.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(eventos.Select(e => e.Payload), Does.Contain("data: live"));
    }

    [Test]
    public void Broadcaster_GetEventsSince_FiltraBacklogERefleteClosed()
    {
        // Polling-fallback (SPEC-20261110): o endpoint /events usa o mesmo
        // backlog do SSE — seq > lastSeq, flag Closed quando a run fecha.
        var broadcaster = new OpenWebUI.Infrastructure.Services.ChatRunBroadcaster();
        broadcaster.Publish("r", "data: a");
        broadcaster.Publish("r", "data: b");

        var (primeira, aberta1) = broadcaster.GetEventsSince("r", 0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(primeira.Select(e => e.Payload),
                Is.EqualTo(["data: a", "data: b"]));
            Assert.That(aberta1, Is.False);
        }

        var (resto, _) = broadcaster.GetEventsSince("r", primeira[^1].Seq);
        Assert.That(resto, Is.Empty);

        broadcaster.Complete("r");
        var (_, fechada) = broadcaster.GetEventsSince("r", 0);
        Assert.That(fechada, Is.True);

        // Run sem stream (nenhum publish / backlog descartado): vazio+aberto.
        var (vazio, closedVazio) = broadcaster.GetEventsSince("outra", 0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(vazio, Is.Empty);
            Assert.That(closedVazio, Is.False);
        }
    }

    private async Task<string> DbChatRunIdAsync(string chatId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var run = await db.ChatRuns.OrderByDescending(r => r.CreatedAt)
            .FirstOrDefaultAsync(r => r.ChatId == chatId);
        return run!.Id;
    }
}
