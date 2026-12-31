using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenWebUI.Api.Runs;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Cobertura do SPEC-20261016-run-recovery: eventos duráveis por run,
/// retomada de runs stale com snapshot (RF-003), liquidação de tool calls
/// órfãs com resultado sintético (RF-004), ownership por heartbeat
/// (RF-005) e meta resumedCount/lastSeq (RF-006). O mock local
/// (HttpListener) faz de Ollama — histórico com tool_call_id devolve a
/// resposta final.
/// </summary>
[TestFixture, IsolateEnvironment]
public class RunRecoveryTests
{
    private static readonly string[] C1Array = [ "c1" ];
    private static readonly string[] C1C1Array = [ "c1", "c1" ];
    private static readonly string[] C1C2C3Array = [ "c1", "c2", "c3" ];
    private static readonly string[] XArray = [ "x" ];

    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;
    private string _mockBase = null!;
    private string _adminToken = null!;
    private string _adminId = null!;
    private HttpListener _mock = null!;
    private CancellationTokenSource _mockCts = null!;
    private int _ecoHits;
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);
    private static readonly string[] Value = [ "c1", "c2" ];

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(),
            $"openwebui-recovery-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable(
            "ConnectionStrings__Default", $"Data Source={_dbPath}");
        // Watchdog em background desligado (SPEC-20261124): os testes
        // chamam SweepOrphansAsync explicitamente — o tick real tornaria
        // os cenários stale semeados não-determinísticos.
        Environment.SetEnvironmentVariable("ChatRuns__WatchdogSeconds", "0");
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();
        _mockBase = StartMock();

        var admin = await SignUpAsync("Admin", "admin@recovery.local");
        _adminToken = admin.Token;
        _adminId = admin.User.Id;
        UseToken(admin.Token);
        var config = AdminConfig.Default with { DefaultUserRole = "user" };
        var updated = await _client.PostAsJsonAsync(
            "/api/v1/auths/admin/config", config);
        Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await updated.Content.ReadAsStringAsync());

        var connections = new ConnectionsConfig([_mockBase], [], []);
        var connResponse = await _client.PostAsJsonAsync(
            "/api/v1/configs/connections", connections);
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
            if (path == "/api/tags")
            {
                json = "{\"models\":[{\"model\":\"fake:1\",\"name\":\"fake:1\"}]}";
            }
            else if (path == "/api/chat")
            {
                // Histórico reconstruído já traz role=tool → resposta final;
                // sem tool_call_id o modelo "pede" a tool eco (round 0).
                json = body.Contains("\"tool_call_id\"", StringComparison.Ordinal)
                    ? "{\"message\":{\"role\":\"assistant\",\"content\":\"resposta pós-tool\"},"
                        + "\"done\":true,\"prompt_eval_count\":10,\"eval_count\":5}"
                    : "{\"message\":{\"role\":\"assistant\",\"content\":\"resposta final\"},"
                        + "\"done\":true,\"prompt_eval_count\":10,\"eval_count\":5}";
            }
            else if (path == "/tool/eco")
            {
                Interlocked.Increment(ref _ecoHits);
                json = "resultado-eco";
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

    private void UseToken(string token) =>
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", token);

    private async Task<ChatResponse> CriarChatAsync()
    {
        var created = await _client.PostAsJsonAsync(
            "/api/v1/chats/", new ChatUpsertRequest("Chat recovery", ["fake:1"], []));
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await created.Content.ReadAsStringAsync());
        var chat = (await created.Content.ReadFromJsonAsync<ChatResponse>())!;

        using var scope = _factory.Services.CreateScope();
        var config = scope.ServiceProvider.GetRequiredService<ConfigService>();
        await config.SetAsync(
            $"chat:{chat.Id}:workspace.repo",
            new WorkspaceRepoBinding("a/b", "main", "repos/a__b", null, null),
            default);
        var patch = await _client.PatchAsJsonAsync(
            $"/api/v1/chats/{chat.Id}", new ChatPatchRequest(null, Mode: "build"));
        Assert.That(patch.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await patch.Content.ReadAsStringAsync());
        return chat;
    }

    private async Task<string> CriarToolAsync(bool requiresApproval = false)
    {
        var spec = "{\"type\":\"function\",\"function\":{\"name\":\"eco\","
            + "\"description\":\"Eco de teste\",\"parameters\":{\"type\":\"object\","
            + "\"properties\":{\"texto\":{\"type\":\"string\"}}}}}";
        var response = await _client.PostAsJsonAsync("/api/v1/tools/",
            new ToolUpsertRequest("Eco", "eco", spec, $"{_mockBase}/tool/eco",
            RequiresApproval: requiresApproval));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var tool = await response.Content.ReadFromJsonAsync<ToolResponse>();
        return tool!.Id;
    }

    /// <summary>
    /// Semeia uma run "morta": status running, dono inexistente e
    /// heartbeat velho — o sweep deve reivindicá-la como órfã.
    /// </summary>
    private async Task<ChatRun> SemearRunMortaAsync(
        string chatId, string? toolId, string status = ChatRunStatus.Running,
        string owner = "instancia-morta", int heartbeatAgeSeconds = 3600)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var agora = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var run = new ChatRun
        {
            ChatId = chatId,
            UserId = _adminId,
            Model = "fake:1",
            Status = status,
            RequestJson = JsonSerializer.Serialize(new ChatCompletionRequest(
                "fake:1",
                [new ChatCompletionMessage("user", "oi")],
                ToolIds: toolId is null ? null : [toolId]), JsonOptions),
            OwnerInstance = owner,
            HeartbeatAt = heartbeatAgeSeconds < 0
                ? null : agora - heartbeatAgeSeconds,
            StartedAt = agora - 3600,
            CreatedAt = agora - 3600,
        };
        db.ChatRuns.Add(run);
        await db.SaveChangesAsync();
        return run;
    }

    private async Task SemearEventosAsync(
        string runId, params (int Seq, string Type, string Payload)[] eventos)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var agora = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var (seq, type, payload) in eventos)
        {
            db.ChatRunEvents.Add(new ChatRunEvent
            {
                RunId = runId, Seq = seq, Type = type,
                PayloadJson = payload, CreatedAt = agora,
            });
        }
        await db.SaveChangesAsync();
    }

    private async Task<ChatRun> CarregarRunAsync(string runId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return (await db.ChatRuns.AsNoTracking()
            .FirstAsync(r => r.Id == runId));
    }

    private async Task AtualizarRunAsync(string runId, Action<ChatRun> mutate)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var run = await db.ChatRuns.FirstAsync(r => r.Id == runId);
        mutate(run);
        await db.SaveChangesAsync();
    }

    private async Task<ChatRunResponse> AguardarFinalAsync(
        string chatId, string runId, int timeoutSeconds = 60)
    {
        var limite = DateTime.UtcNow.AddSeconds(timeoutSeconds);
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
        Assert.Fail($"Run {runId} não finalizou em {timeoutSeconds}s.");
        return null!;
    }

    private static string SnapshotJson(
        int round, IReadOnlyList<ChatCompletionMessage> messages,
        IReadOnlyList<ChatCompletionMessage> toolMessages, int stepCount) =>
        RunRecoveryPlanner.SerializeCheckpoint(new RunLoopCheckpoint(
            round, messages, toolMessages, stepCount, [], 0, 0, ""));

    /// <summary>Covers RF-002/AC-03: GET/polling projeta gate durável mesmo
    /// quando a memória do processo foi perdida.</summary>
    [Test]
    public async Task GetRun_GateDuravelSemMemoria_ProjetaPendencia()
    {
        UseToken(_adminToken);
        var chat = await CriarChatAsync();
        var run = await SemearRunMortaAsync(chat.Id, null,
            owner: "instancia-restart", heartbeatAgeSeconds: 5);
        var asked = new RunApprovalAskedEvent("call-rehydrate", "eco", "http", null);
        var payload = JsonSerializer.Serialize(new
        {
            callId = "call-rehydrate",
            gate = "tool",
            toolName = "eco",
            argPattern = "*",
            canRemember = true,
            asked,
        }, JsonOptions);
        await SemearEventosAsync(run.Id,
            (1, RunEventWriter.Types.ApprovalGateOpened, payload));

        var response = await _client.GetFromJsonAsync<ChatRunResponse>(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}");

        Assert.That(response, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response!.PendingApproval, Is.Not.Null,
                    "gate durável íntegro não foi projetado após perda de memória");
            Assert.That(response.PendingApproval!.CallId, Is.EqualTo("call-rehydrate"));
        }
    }

    /// <summary>Covers RF-002/AC-02: endpoint de decisão reidrata a pendência
    /// cross-process, aplica a decisão e grava auditoria exatamente uma vez.</summary>
    [Test]
    public async Task DecideApproval_GateDuravelSemMemoria_ReidrataEDecide()
    {
        UseToken(_adminToken);
        var chat = await CriarChatAsync();
        var run = await SemearRunMortaAsync(chat.Id, null,
            owner: "instancia-restart", heartbeatAgeSeconds: 5);
        var asked = new RunApprovalAskedEvent("call-decide", "eco", "http", null);
        var payload = JsonSerializer.Serialize(new
        {
            callId = "call-decide",
            gate = "tool",
            toolName = "eco",
            argPattern = "*",
            canRemember = true,
            asked,
        }, JsonOptions);
        await SemearEventosAsync(run.Id,
            (1, RunEventWriter.Types.ApprovalGateOpened, payload));

        var decision = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/approvals/call-decide",
            new RunApprovalDecisionRequest("approve"));

        Assert.That(decision.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await decision.Content.ReadAsStringAsync());
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var decisions = db.ChatRunEvents.Where(e => e.RunId == run.Id
            && e.Type == PermissionPromptSuggestionService.ApprovalDecisionType).ToList();
        Assert.That(decisions, Has.Count.EqualTo(1));
        Assert.That(decisions[0].PayloadJson, Does.Contain("\"approved\":true"));
    }

    // ---- RF-003/004: retomada com liquidação de órfãs ----

    [Test]
    public async Task Resume_SnapshotComOrfa_RetomaEFechaCallSemResultado()
    {
        var chat = await CriarChatAsync();
        var toolId = await CriarToolAsync();
        var run = await SemearRunMortaAsync(chat.Id, toolId);

        // Round 2 morreu depois de despachar duas calls: c1 teve resultado,
        // c2 ficou órfã → retomada no round 3 com resultado sintético.
        var assistant = new ChatCompletionMessage("assistant", "",
            ToolCallsJson: "[{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"eco\",\"arguments\":\"{}\"}},"
                + "{\"id\":\"c2\",\"type\":\"function\",\"function\":{\"name\":\"eco\",\"arguments\":\"{}\"}}]");
        await SemearEventosAsync(run.Id,
            (1, RunEventWriter.Types.Snapshot, SnapshotJson(2,
                [new ChatCompletionMessage("system", "sys"),
                 new ChatCompletionMessage("user", "oi")],
                [], 1)),
            (2, RunEventWriter.Types.StepFinished,
                JsonSerializer.Serialize(new { round = 2, calls = Value }, JsonOptions)),
            (3, RunEventWriter.Types.MessagesAdded,
                JsonSerializer.Serialize(new { messages = new[] { assistant }, toolMessages = new[] { assistant } }, JsonOptions)),
            (4, RunEventWriter.Types.ToolCall,
                JsonSerializer.Serialize(new { id = "c1", name = "eco" }, JsonOptions)),
            (5, RunEventWriter.Types.ToolResult,
                JsonSerializer.Serialize(new { callId = "c1", output = "resultado-eco" }, JsonOptions)),
            (6, RunEventWriter.Types.ToolCall,
                JsonSerializer.Serialize(new { id = "c2", name = "eco" }, JsonOptions)));

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None);

        var final = await AguardarFinalAsync(chat.Id, run.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.EqualTo("completed"),
                    $"run retomada não concluiu: {final.Status}");
            Assert.That(final.Meta?.TryGetProperty("resumedCount", out var rc) == true
                && rc.GetInt32() == 1, Is.True, "meta.resumedCount ausente");
            Assert.That(final.Meta?.TryGetProperty("lastSeq", out _), Is.True,
                "meta.lastSeq ausente");
        }

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var mensagens = await db.ChatMessages.AsNoTracking()
            .Where(m => m.ChatId == chat.Id)
            .OrderBy(m => m.Position)
            .ToListAsync();
        var maxSeq = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id)
            .Select(e => (long?)e.Seq)
            .MaxAsync();
        Assert.That(final.Meta!.Value.GetProperty("lastSeq").GetInt64(), Is.EqualTo(maxSeq),
            "eventos terminais aditivos não podem deixar meta.lastSeq para trás");
        var terminalPayload = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id && e.Seq == maxSeq)
            .Select(e => new { e.Type, e.PayloadJson })
            .SingleAsync();
        Assert.That(terminalPayload.Type, Is.EqualTo("run_state"));
        string? terminalTo;
        string? terminalActor;
        string? terminalReason;
        using (var terminalDoc = JsonDocument.Parse(terminalPayload.PayloadJson))
        {
            terminalTo = terminalDoc.RootElement.GetProperty("to").GetString();
            terminalActor = terminalDoc.RootElement.GetProperty("actor").GetString();
            terminalReason = terminalDoc.RootElement.GetProperty("reason").GetString();
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(terminalTo, Is.EqualTo("completed"));
            Assert.That(terminalActor, Is.EqualTo("system"));
            Assert.That(terminalReason, Is.EqualTo("executor_completed"));
            Assert.That(terminalPayload.PayloadJson,
                Does.Not.Contain("resposta pós-tool"));
        }
        var statePayloads = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id && e.Type == "run_state")
            .Select(e => e.PayloadJson)
            .ToListAsync();
        var claimActor = statePayloads.Select(payload =>
            {
                using var doc = JsonDocument.Parse(payload);
                var root = doc.RootElement;
                return root.GetProperty("reason").GetString() == "dispatcher_claim"
                    ? root.GetProperty("actor").GetString()
                    : null;
            })
            .FirstOrDefault(actor => actor is not null);
        Assert.That(claimActor, Is.EqualTo("system"));
        var toolMsgs = mensagens.Where(m => m.Role == "tool").ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(toolMsgs.Any(m => m.ToolCallId == "c1" && m.Content == "resultado-eco"),
                    Is.True, "tool result real de c1 não foi persistido");
            Assert.That(toolMsgs.Any(m => m.ToolCallId == "c2"
                    && m.Content.Contains("\"interrupted\":true")
                    && m.Content.Contains("server restarted")),
                Is.True, "c2 órfã não ganhou resultado sintético");
            Assert.That(mensagens.Any(m => m.Role == "assistant"
                    && m.Content == "resposta pós-tool"), Is.True);
        }
    }

    [Test]
    public async Task Resume_CallPreExecucaoCompleta_ExecutaSemResultadoSintetico()
    {
        // SPEC-20261226-preexecution-tool-resume RF-002/003: call que não
        // cruzou execution_started volta ao fluxo normal e executa de
        // verdade; só uma iniciada continuaria com interrupted sintético.
        var chat = await CriarChatAsync();
        var toolId = await CriarToolAsync();
        var run = await SemearRunMortaAsync(chat.Id, toolId);
        var assistant = new ChatCompletionMessage("assistant", "",
            ToolCallsJson: "[{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"eco\",\"arguments\":\"{}\"}}]");
        await SemearEventosAsync(run.Id,
            (1, RunEventWriter.Types.Snapshot, SnapshotJson(2,
                [new ChatCompletionMessage("system", "sys"),
                 new ChatCompletionMessage("user", "oi")],
                [], 1)),
            (2, RunEventWriter.Types.StepFinished,
                JsonSerializer.Serialize(new
                {
                    round = 2,
                    calls = C1Array,
                    callDetails = new[] { new { id = "c1", outputTruncated = false } },
                }, JsonOptions)),
            (3, RunEventWriter.Types.MessagesAdded,
                JsonSerializer.Serialize(new { messages = new[] { assistant }, toolMessages = new[] { assistant } }, JsonOptions)),
            (4, RunEventWriter.Types.ToolCall,
                JsonSerializer.Serialize(new { id = "c1", name = "eco" }, JsonOptions)));

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None);

        var final = await AguardarFinalAsync(chat.Id, run.Id);
        Assert.That(final.Status, Is.EqualTo("completed"),
            $"run com call pré-execução não concluiu: {final.Status}");

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var toolMsgs = await db.ChatMessages.AsNoTracking()
            .Where(m => m.ChatId == chat.Id && m.Role == "tool")
            .ToListAsync();
        var started = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id
                && e.Type == RunEventWriter.Types.ToolExecutionStarted)
            .ToListAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(toolMsgs.Any(m => m.ToolCallId == "c1"
                    && m.Content.Contains("resultado-eco")), Is.True,
                "call recuperada não executou a tool real");
            Assert.That(toolMsgs.Any(m => m.ToolCallId == "c1"
                    && m.Content.Contains("interrupted")), Is.False,
                "call recuperada não pode receber interrupted sintético");
            Assert.That(started, Has.Count.EqualTo(1),
                "execução recuperada deve gravar uma nova fronteira estrutural");
        }
    }

    [Test]
    public async Task Resume_ApprovalAprovadaDuravel_ExecutaSemNovaPergunta()
    {
        // SPEC-20261226-preexecution-tool-resume RF-004: decisão approved
        // durável da mesma call é honrada na retomada; sem ela a tool
        // requiresApproval ficaria aguardando uma nova decisão.
        var chat = await CriarChatAsync();
        var toolId = await CriarToolAsync(requiresApproval: true);
        var run = await SemearRunMortaAsync(chat.Id, toolId);
        var assistant = new ChatCompletionMessage("assistant", "",
            ToolCallsJson: "[{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"eco\",\"arguments\":\"{}\"}}]");
        var hitsBefore = Volatile.Read(ref _ecoHits);
        await SemearEventosAsync(run.Id,
            (1, RunEventWriter.Types.Snapshot, SnapshotJson(2,
                [new ChatCompletionMessage("user", "oi")], [], 1)),
            (2, RunEventWriter.Types.StepFinished,
                JsonSerializer.Serialize(new
                {
                    round = 2,
                    calls = C1Array,
                    callDetails = new[] { new { id = "c1", outputTruncated = false } },
                }, JsonOptions)),
            (3, RunEventWriter.Types.MessagesAdded,
                JsonSerializer.Serialize(new { messages = new[] { assistant }, toolMessages = new[] { assistant } }, JsonOptions)),
            (4, PermissionPromptSuggestionService.ApprovalDecisionType,
                JsonSerializer.Serialize(new { callId = "c1", approved = true }, JsonOptions)));

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None);

        var final = await AguardarFinalAsync(chat.Id, run.Id);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var toolMsgs = await db.ChatMessages.AsNoTracking()
            .Where(m => m.ChatId == chat.Id && m.Role == "tool")
            .ToListAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.EqualTo("completed"),
                $"approval durável não destravou a retomada: {final.Status}");
            Assert.That(Volatile.Read(ref _ecoHits), Is.GreaterThan(hitsBefore),
                "approval durável não executou a tool aprovada");
            Assert.That(toolMsgs.Any(m => m.ToolCallId == "c1"
                && m.Content.Contains("resultado-eco")), Is.True);
            Assert.That(toolMsgs.Any(m => m.ToolCallId == "c1"
                && m.Content.Contains("approval_required")), Is.False);
        }
    }

    [Test]
    public async Task Resume_ApprovalNegadaDuravel_BloqueiaSemExecutar()
    {
        // SPEC-20261226-preexecution-tool-resume RF-004: denied durável
        // produz resultado seguro estruturado e nunca executa side effect.
        var chat = await CriarChatAsync();
        var toolId = await CriarToolAsync(requiresApproval: true);
        var run = await SemearRunMortaAsync(chat.Id, toolId);
        var assistant = new ChatCompletionMessage("assistant", "",
            ToolCallsJson: "[{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"eco\",\"arguments\":\"{}\"}}]");
        var hitsBefore = Volatile.Read(ref _ecoHits);
        await SemearEventosAsync(run.Id,
            (1, RunEventWriter.Types.Snapshot, SnapshotJson(2,
                [new ChatCompletionMessage("user", "oi")], [], 1)),
            (2, RunEventWriter.Types.StepFinished,
                JsonSerializer.Serialize(new
                {
                    round = 2,
                    calls = C1Array,
                    callDetails = new[] { new { id = "c1", outputTruncated = false } },
                }, JsonOptions)),
            (3, RunEventWriter.Types.MessagesAdded,
                JsonSerializer.Serialize(new { messages = new[] { assistant }, toolMessages = new[] { assistant } }, JsonOptions)),
            (4, PermissionPromptSuggestionService.ApprovalDecisionType,
                JsonSerializer.Serialize(new { callId = "c1", approved = false }, JsonOptions)));

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None);

        var final = await AguardarFinalAsync(chat.Id, run.Id);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var toolMsgs = await db.ChatMessages.AsNoTracking()
            .Where(m => m.ChatId == chat.Id && m.Role == "tool")
            .ToListAsync();
        var startedCount = await db.ChatRunEvents.AsNoTracking()
            .CountAsync(e => e.RunId == run.Id
                && e.Type == RunEventWriter.Types.ToolExecutionStarted);
        var toolResultPayload = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id
                && e.Type == RunEventWriter.Types.ToolResult)
            .OrderByDescending(e => e.Seq)
            .Select(e => e.PayloadJson)
            .FirstAsync();
        string? denialCode;
        using (var doc = JsonDocument.Parse(toolResultPayload))
        {
            denialCode = doc.RootElement.GetProperty("result")
                .GetProperty("errorCode").GetString();
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.EqualTo("completed"),
                $"denied durável não concluiu com erro estruturado: {final.Status}");
            Assert.That(Volatile.Read(ref _ecoHits), Is.EqualTo(hitsBefore),
                "approval negada executou side effect");
            Assert.That(startedCount, Is.Zero,
                "approval negada cruzou a fronteira de execução");
            Assert.That(toolMsgs.Any(m => m.ToolCallId == "c1"
                && m.Content.Contains("execução negada")), Is.True);
            Assert.That(denialCode, Is.EqualTo("approval_denied"));
        }
    }

    [Test]
    public async Task Resume_ApprovalSemDecisaoDuravel_ReperguntaAntesDeExecutar()
    {
        // SPEC-20261226-preexecution-tool-resume RF-004: sem approval_decision
        // íntegra a call volta ao gate e pergunta de novo — nunca assume allow.
        var chat = await CriarChatAsync();
        var toolId = await CriarToolAsync(requiresApproval: true);
        var run = await SemearRunMortaAsync(chat.Id, toolId);
        var assistant = new ChatCompletionMessage("assistant", "",
            ToolCallsJson: "[{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"eco\",\"arguments\":\"{}\"}}]");
        var hitsBefore = Volatile.Read(ref _ecoHits);
        await SemearEventosAsync(run.Id,
            (1, RunEventWriter.Types.Snapshot, SnapshotJson(2,
                [new ChatCompletionMessage("user", "oi")], [], 1)),
            (2, RunEventWriter.Types.StepFinished,
                JsonSerializer.Serialize(new
                {
                    round = 2,
                    calls = C1Array,
                    callDetails = new[] { new { id = "c1", outputTruncated = false } },
                }, JsonOptions)),
            (3, RunEventWriter.Types.MessagesAdded,
                JsonSerializer.Serialize(new { messages = new[] { assistant }, toolMessages = new[] { assistant } }, JsonOptions)));

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None);
        var approvalsSvc = _factory.Services.GetRequiredService<ChatRunApprovals>();
        var reasked = false;
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (approvalsSvc.IsPending(run.Id, "c1"))
            {
                reasked = true;
                break;
            }
            await Task.Delay(100);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reasked, Is.True,
                    "sem decisão durável a aprovação não voltou a ficar pendente");
            Assert.That(Volatile.Read(ref _ecoHits), Is.EqualTo(hitsBefore),
                "tool executou antes da nova decisão do dono");

            Assert.That(approvalsSvc.Resolve(
                run.Id, chat.Id, "c1", approved: true, remember: false), Is.True);
        }

        var final = await AguardarFinalAsync(chat.Id, run.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.EqualTo("completed"));
            Assert.That(Volatile.Read(ref _ecoHits), Is.GreaterThan(hitsBefore),
                "aprovação reemitida não executou a tool");
        }
    }

    [Test]
    public async Task Resume_SemStepFinished_RefazRoundDoSnapshot()
    {
        var chat = await CriarChatAsync();
        var toolId = await CriarToolAsync();
        var run = await SemearRunMortaAsync(chat.Id, toolId);

        // Morte durante o completion do round 0: snapshot existe mas o
        // texto parcial é descartado — o loop refaz o round.
        await SemearEventosAsync(run.Id,
            (1, RunEventWriter.Types.Snapshot, SnapshotJson(0,
                [new ChatCompletionMessage("user", "oi")], [], 0)),
            (2, RunEventWriter.Types.StepStarted,
                JsonSerializer.Serialize(new { round = 1 }, JsonOptions)),
            (3, RunEventWriter.Types.ContentDelta,
                JsonSerializer.Serialize(new { delta = "texto parcial perdido" }, JsonOptions)));

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None);

        var final = await AguardarFinalAsync(chat.Id, run.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.EqualTo("completed"));
            Assert.That(final.Meta?.TryGetProperty("resumedCount", out var rc) == true
                && rc.GetInt32() == 1, Is.True);
        }

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var assistant = await db.ChatMessages.AsNoTracking()
            .Where(m => m.ChatId == chat.Id && m.Role == "assistant")
            .ToListAsync();
        // Round refeito do zero: o mock responde com tool call de novo…
        // e o pós-tool fecha a run — o delta parcial nunca aparece.
        Assert.That(assistant.Any(m => m.Content.Contains("texto parcial perdido")),
            Is.False, "delta do round morto vazou para o resultado");
    }

    [Test]
    public async Task Resume_DoisRestarts_ResumedCountAcumula()
    {
        var chat = await CriarChatAsync();
        var toolId = await CriarToolAsync();
        var run = await SemearRunMortaAsync(chat.Id, toolId);
        await SemearEventosAsync(run.Id,
            (1, RunEventWriter.Types.Snapshot, SnapshotJson(0,
                [new ChatCompletionMessage("user", "oi")], [], 0)));

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None);
        var primeiro = await AguardarFinalAsync(chat.Id, run.Id);
        Assert.That(primeiro.Status, Is.EqualTo("completed"));

        // Segundo restart: a run volta a running com dono morto — a trilha
        // de eventos da primeira execução segue válida para replay.
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var tracked = await db.ChatRuns.FirstAsync(r => r.Id == run.Id);
            tracked.Status = ChatRunStatus.Running;
            tracked.CompletedAt = null;
            tracked.OwnerInstance = "outra-instancia-morta";
            tracked.HeartbeatAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 3600;
            await db.SaveChangesAsync();
        }
        await dispatcher.SweepOrphansAsync(CancellationToken.None);
        var segundo = await AguardarFinalAsync(chat.Id, run.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(segundo.Status, Is.EqualTo("completed"));
            Assert.That(segundo.Meta?.TryGetProperty("resumedCount", out var rc) == true
                && rc.GetInt32() == 2, Is.True,
                $"resumedCount deveria ser 2, meta={segundo.Meta}");
        }
    }

    // ---- RF-003/005: sweep — legado, dono vivo, pausada, corrupto ----

    [Test]
    public async Task Sweep_RunningSemEventos_ViraInterrupted()
    {
        var chat = await CriarChatAsync();
        var run = await SemearRunMortaAsync(chat.Id, null);

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None);

        var atual = await CarregarRunAsync(run.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(atual.Status, Is.EqualTo(ChatRunStatus.Interrupted));
            Assert.That(atual.Error, Is.Not.Null.And.Not.Empty);
        }

        // SPEC-20261224-run-state-transition-instrumentation RF-002: a
        // interrupção do watchdog deixa transição durável sem texto de erro.
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var payload = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id && e.Type == "run_state")
            .OrderByDescending(e => e.Seq)
            .Select(e => e.PayloadJson)
            .FirstOrDefaultAsync();
        Assert.That(payload, Is.Not.Null);
        using var doc = JsonDocument.Parse(payload!);
        var watchdogFrom = doc.RootElement.GetProperty("from").GetString();
        var watchdogTo = doc.RootElement.GetProperty("to").GetString();
        var watchdogActor = doc.RootElement.GetProperty("actor").GetString();
        var watchdogReason = doc.RootElement.GetProperty("reason").GetString();
        var watchdogCorrelation = doc.RootElement.GetProperty("correlationId").GetString();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(watchdogFrom, Is.EqualTo("running"));
            Assert.That(watchdogTo, Is.EqualTo("interrupted"));
            Assert.That(watchdogActor, Is.EqualTo("system"));
            Assert.That(watchdogReason, Is.EqualTo("watchdog_orphan"));
            Assert.That(watchdogCorrelation, Is.EqualTo(run.Id));
            Assert.That(payload, Does.Not.Contain("Servidor reiniciado"));
        }
    }

    [Test]
    public async Task Sweep_HeartbeatFrescoDeOutroDono_NaoRoubaRun()
    {
        var chat = await CriarChatAsync();
        var run = await SemearRunMortaAsync(
            chat.Id, null, owner: "instancia-viva", heartbeatAgeSeconds: 5);
        await SemearEventosAsync(run.Id,
            (1, RunEventWriter.Types.Snapshot, SnapshotJson(0,
                [new ChatCompletionMessage("user", "oi")], [], 0)));

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None);

        var atual = await CarregarRunAsync(run.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(atual.Status, Is.EqualTo(ChatRunStatus.Running));
            Assert.That(atual.OwnerInstance, Is.EqualTo("instancia-viva"));
        }
    }

    [Test]
    public async Task Sweep_Pausada_NaoToca()
    {
        var chat = await CriarChatAsync();
        var run = await SemearRunMortaAsync(
            chat.Id, null, status: ChatRunStatus.Paused);
        await SemearEventosAsync(run.Id,
            (1, RunEventWriter.Types.Snapshot, SnapshotJson(0,
                [new ChatCompletionMessage("user", "oi")], [], 0)));

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None);

        var atual = await CarregarRunAsync(run.Id);
        Assert.That(atual.Status, Is.EqualTo(ChatRunStatus.Paused));
    }

    [Test]
    public async Task Resume_SnapshotCorrompido_ViraInterrupted()
    {
        var chat = await CriarChatAsync();
        var run = await SemearRunMortaAsync(chat.Id, null);
        await SemearEventosAsync(run.Id,
            (1, RunEventWriter.Types.Snapshot, "{isto nao é json válido"));

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None);

        var final = await AguardarFinalAsync(chat.Id, run.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.EqualTo("interrupted"));
            Assert.That(final.Error, Does.Contain("corrompido"));
        }
    }

    /// <summary>Covers RF-003/RF-004/AC-06: decisão aprovada durável de
    /// ask_user vira o output semântico uma única vez, sem nova pergunta.</summary>
    [Test]
    public async Task Sweep_AskUserComDecisaoDuravel_UsaRespostaSemReperguntar()
    {
        UseToken(_adminToken);
        var chat = await CriarChatAsync();
        var run = await SemearRunMortaAsync(chat.Id, "builtin:ask_user");
        var eventos = EventosAskUserGate("q1", (true, "prod"));
        await SemearEventosAsync(run.Id, eventos.ToArray());

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None);
        var final = await AguardarFinalAsync(chat.Id, run.Id, timeoutSeconds: 12);

        Assert.That(final.Status, Is.EqualTo("completed"), final.Error);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var result = db.ChatRunEvents
            .Where(e => e.RunId == run.Id && e.Type == RunEventWriter.Types.ToolResult)
            .AsEnumerable()
            .FirstOrDefault(e => e.PayloadJson.Contains("\"callId\":\"q1\""));
        var reopened = db.ChatRunEvents.Count(e => e.RunId == run.Id
            && e.Type == RunEventWriter.Types.ApprovalGateOpened && e.Seq > 4);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.Not.Null, "decisão durável não virou tool_result");
            Assert.That(result!.PayloadJson, Does.Contain("prod"));
            Assert.That(result.PayloadJson, Does.Not.Contain("interrupted"));
            Assert.That(reopened, Is.Zero, "gate foi perguntado de novo");
        }
    }

    /// <summary>Covers RF-004/AC-07: decisão durável negada/vazia de
    /// ask_user segue o output normal de recusa, sem efeito externo.</summary>
    [Test]
    public async Task Sweep_AskUserComDecisaoNegada_UsaRecusaSemReperguntar()
    {
        UseToken(_adminToken);
        var chat = await CriarChatAsync();
        var run = await SemearRunMortaAsync(chat.Id, "builtin:ask_user");
        var eventos = EventosAskUserGate("qdeny", (false, null));
        await SemearEventosAsync(run.Id, eventos.ToArray());

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None);
        var final = await AguardarFinalAsync(chat.Id, run.Id, timeoutSeconds: 12);

        Assert.That(final.Status, Is.EqualTo("completed"), final.Error);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var result = db.ChatRunEvents
            .Where(e => e.RunId == run.Id && e.Type == RunEventWriter.Types.ToolResult)
            .AsEnumerable()
            .FirstOrDefault(e => e.PayloadJson.Contains("\"callId\":\"qdeny\""));
        var reopened = db.ChatRunEvents.Count(e => e.RunId == run.Id
            && e.Type == RunEventWriter.Types.ApprovalGateOpened && e.Seq > 4);
        Assert.That(result, Is.Not.Null, "recusa durável não virou tool_result");
        using var resultPayload = JsonDocument.Parse(result!.PayloadJson);
        var output = resultPayload.RootElement.GetProperty("output").GetString();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(output, Is.EqualTo("O usuário não respondeu."));
            Assert.That(reopened, Is.Zero, "gate negado foi perguntado de novo");
        }
    }

    /// <summary>Covers RF-004/AC-08: sem decisão durável o ask_user volta a
    /// perguntar/anexar antes de continuar; a projeção não espera o worker.</summary>
    [Test]
    public async Task Sweep_AskUserSemDecisao_ReprojetaPerguntaEContinuaAposResposta()
    {
        UseToken(_adminToken);
        var chat = await CriarChatAsync();
        // O modo build entra em smart por default; este cenário testa o gate
        // humano, então fixa um preset conservador para eliminar a corrida
        // entre a reidratação da pendência e o auto-pick do preset.
        var preset = await _client.PatchAsJsonAsync(
            $"/api/v1/chats/{chat.Id}", new ChatPatchRequest("approve-mutations"));
        Assert.That(preset.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await preset.Content.ReadAsStringAsync());
        var run = await SemearRunMortaAsync(chat.Id, "builtin:ask_user");
        var eventos = EventosAskUserGate("q2");
        await SemearEventosAsync(run.Id, eventos.ToArray());

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None);
        ChatRunResponse? projected = null;
        var limite = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < limite && projected?.PendingQuestion is null)
        {
            projected = await _client.GetFromJsonAsync<ChatRunResponse>(
                $"/api/v1/chats/{chat.Id}/runs/{run.Id}");
            if (projected?.PendingQuestion is null)
            {
                await Task.Delay(100);
            }
        }
        Assert.That(projected?.PendingQuestion?.CallId, Is.EqualTo("q2"),
            "gate durável não foi projetado/reaberto após restart");

        var decision = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/approvals/q2",
            new RunApprovalDecisionRequest("approve", Message: "prod"));
        Assert.That(decision.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await decision.Content.ReadAsStringAsync());
        var final = await AguardarFinalAsync(chat.Id, run.Id, timeoutSeconds: 12);

        Assert.That(final.Status, Is.EqualTo("completed"), final.Error);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var result = db.ChatRunEvents
            .Where(e => e.RunId == run.Id && e.Type == RunEventWriter.Types.ToolResult)
            .AsEnumerable()
            .FirstOrDefault(e => e.PayloadJson.Contains("\"callId\":\"q2\""));
        Assert.That(result, Is.Not.Null, "resposta do gate não virou tool_result");
        Assert.That(result!.PayloadJson, Does.Contain("prod"));
    }

    /// <summary>Covers RF-004/AC-09: plan_exit aprovado antes do restart usa
    /// metadata do artifact e não reescreve o arquivo do plano.</summary>
    [Test]
    public async Task Sweep_PlanExitComDecisaoDuravel_NaoReescrevePlano()
    {
        UseToken(_adminToken);
        var chat = await CriarChatAsync();
        var patch = await _client.PatchAsJsonAsync(
            $"/api/v1/chats/{chat.Id}", new ChatPatchRequest(null, Mode: "plan"));
        Assert.That(patch.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await patch.Content.ReadAsStringAsync());
        var run = await SemearRunMortaAsync(chat.Id, "builtin:plan_exit");
        using (var scope = _factory.Services.CreateScope())
        {
            var repos = scope.ServiceProvider.GetRequiredService<WorkspaceRepoService>();
            var workdir = await repos.ResolveWorkdirAsync(_adminId, chat.Id, default);
            var full = Path.Join(workdir, ".openwebui", "plans", $"{run.Id}.md");
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, "PLANO-ORIGINAL-NAO-REESCREVER");
        }
        var planPath = $".openwebui/plans/{run.Id}.md";
        var argumentsJson = JsonSerializer.Serialize(new
        {
            title = "Plano",
            plan = "# SPEC\n\n## Metadata\n\n teste\n\n## User Story\n\nteste\n\n## Scope\n\nteste\n\n## Requirements\n\nRF-001 teste\n\n## Acceptance Criteria\n\n- critério\n\n## Task Plan\n\n- tarefa\n\n## Definition of Done\n\n- verde",
        }, JsonOptions);
        var toolCallsJson = JsonSerializer.Serialize(new[]
        {
            new
            {
                id = "p1", type = "function",
                function = new { name = "builtin:plan_exit", arguments = argumentsJson },
            },
        }, JsonOptions);
        var assistant = new ChatCompletionMessage("assistant", "",
            ToolCallsJson: toolCallsJson);
        var eventos = EventosBaseCall("p1", assistant)
            .Select(e => ((int)e.Seq, e.Type, e.PayloadJson)).ToList();
        eventos.Add((4, RunEventWriter.Types.ApprovalGateOpened,
            JsonSerializer.Serialize(new
            {
                callId = "p1",
                gate = "plan_exit",
                toolName = "builtin:plan_exit",
                argPattern = "*",
                canRemember = false,
                asked = new RunQuestionAskedEvent(
                    "p1", "Executar este plano?", ["Executar o plano"], false),
                planPath,
                sessionPlanPath = (string?)null,
            }, JsonOptions)));
        eventos.Add((5, PermissionPromptSuggestionService.ApprovalDecisionType,
            JsonSerializer.Serialize(new
            {
                callId = "p1",
                approved = true,
                message = "Executar o plano",
            }, JsonOptions)));
        await SemearEventosAsync(run.Id, eventos.ToArray());

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None);
        var final = await AguardarFinalAsync(chat.Id, run.Id, timeoutSeconds: 12);

        Assert.That(final.Status, Is.EqualTo("completed"), final.Error);
        using var verifyScope = _factory.Services.CreateScope();
        var reposVerify = verifyScope.ServiceProvider
            .GetRequiredService<WorkspaceRepoService>();
        var workdirVerify = await reposVerify.ResolveWorkdirAsync(
            _adminId, chat.Id, default);
        var fullVerify = Path.Join(
            workdirVerify, ".openwebui", "plans", $"{run.Id}.md");
        var content = await File.ReadAllTextAsync(fullVerify);
        var reloadedChat = await _client.GetFromJsonAsync<ChatResponse>(
            $"/api/v1/chats/{chat.Id}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(content, Is.EqualTo("PLANO-ORIGINAL-NAO-REESCREVER"),
                "recovery reescreveu o artifact em vez de reusar metadata");
            Assert.That(reloadedChat?.Mode, Is.EqualTo("build"));
        }
    }

    // ---- P2: ciclo completo pause → resume → restart ----

    [Test]
    public async Task PauseResume_EntaoRestart_SweepRetomaAteCompletar()
    {
        var chat = await CriarChatAsync();
        var run = await SemearRunMortaAsync(chat.Id, null);
        await SemearEventosAsync(run.Id,
            (1, RunEventWriter.Types.Snapshot, SnapshotJson(0,
                [new ChatCompletionMessage("user", "oi")], [], 0)));

        // Pausa via endpoint enquanto a run está running.
        var pause = await _client.PostAsync(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/pause", null);
        Assert.That(pause.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await pause.Content.ReadAsStringAsync());

        // Restart 1: sweep não toca run pausada.
        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None);
        Assert.That((await CarregarRunAsync(run.Id)).Status,
            Is.EqualTo(ChatRunStatus.Paused));

        // Resume via endpoint: run já iniciada volta a running (o gate de
        // pausa em memória não existe neste "processo", então nada executa).
        var resume = await _client.PostAsync(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/resume", null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resume.StatusCode, Is.EqualTo(HttpStatusCode.OK),
                    await resume.Content.ReadAsStringAsync());
            Assert.That((await CarregarRunAsync(run.Id)).Status,
                Is.EqualTo(ChatRunStatus.Running));
        }

        // Restart 2: dono morto + heartbeat velho → sweep reivindica,
        // faz replay do snapshot e conclui com o mock.
        await dispatcher.SweepOrphansAsync(CancellationToken.None);
        var final = await AguardarFinalAsync(chat.Id, run.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.EqualTo("completed"),
                    $"run pausada→resumida→restarting não concluiu: {final.Status}");
            Assert.That(final.Meta?.TryGetProperty("resumedCount", out var rc) == true
                && rc.GetInt32() == 1, Is.True,
                $"resumedCount deveria ser 1, meta={final.Meta}");
        }
    }

    // ---- RunRecoveryPlanner (unitário) ----

    [Test]
    public void Replay_SemSnapshot_RetornaNull()
    {
        var events = new List<ChatRunEvent>
        {
            new() { RunId = "r", Seq = 1, Type = RunEventWriter.Types.Phase,
                PayloadJson = "{}" },
        };
        Assert.That(RunRecoveryPlanner.Replay(events), Is.Null);
    }

    [Test]
    public void Replay_OrfaSemToolCall_DeduzDoStepFinished()
    {
        // A call foi registrada pelo step_finished mas nem despachou —
        // não é "executada", ainda assim ganha resultado sintético.
        var baseMsgs = new List<ChatCompletionMessage>
        {
            new("user", "oi"),
        };
        var events = new List<ChatRunEvent>
        {
            new() { RunId = "r", Seq = 1, Type = RunEventWriter.Types.Snapshot,
                PayloadJson = SnapshotJson(1, baseMsgs, [], 0) },
            new() { RunId = "r", Seq = 2, Type = RunEventWriter.Types.StepFinished,
                PayloadJson = JsonSerializer.Serialize(
                    new { round = 1, calls = XArray }, JsonOptions) },
        };
        var plan = RunRecoveryPlanner.Replay(events)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.Round, Is.EqualTo(2));
            Assert.That(plan.RecoveredTools, Is.EqualTo(1));
            Assert.That(plan.Messages.Last().ToolCallId, Is.EqualTo("x"));
            Assert.That(plan.Messages.Last().Content,
                Does.Contain("interrupted"));
        }
    }

    [Test]
    public void Replay_CallPreExecucaoCompleta_ERestauradaComoPendente()
    {
        // SPEC-20261226-preexecution-tool-resume RF-002: call completa sem
        // execution_started não virou side effect — pode voltar ao gate.
        var assistant = new ChatCompletionMessage("assistant", "",
            ToolCallsJson: "[{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"eco\",\"arguments\":\"{\\\"texto\\\":\\\"oi\\\"}\"}}]");
        var events = new List<ChatRunEvent>
        {
            new() { RunId = "r", Seq = 1, Type = RunEventWriter.Types.Snapshot,
                PayloadJson = SnapshotJson(1, [new ChatCompletionMessage("user", "oi")], [], 0) },
            new() { RunId = "r", Seq = 2, Type = RunEventWriter.Types.StepFinished,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    round = 1,
                    calls = C1Array,
                    callDetails = new[] { new { id = "c1", outputTruncated = false } },
                }, JsonOptions) },
            new() { RunId = "r", Seq = 3, Type = RunEventWriter.Types.MessagesAdded,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    messages = new[] { assistant },
                    toolMessages = new[] { assistant },
                }, JsonOptions) },
        };

        var plan = RunRecoveryPlanner.Replay(events)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.Round, Is.EqualTo(1));
            Assert.That(plan.RecoveredTools, Is.Zero);
            Assert.That(plan.PendingToolCalls, Has.Count.EqualTo(1));
            Assert.That(plan.PendingToolCalls![0].Id, Is.EqualTo("c1"));
            Assert.That(plan.PendingToolCalls[0].Name, Is.EqualTo("eco"));
            Assert.That(plan.PendingToolCalls[0].ArgumentsJson,
                Is.EqualTo("{\"texto\":\"oi\"}"));
            Assert.That(plan.Messages.Any(m => m.ToolCallId == "c1"), Is.False,
                "call recuperável não pode ganhar resultado sintético");
        }
    }

    /// <summary>Covers RF-004/AC-08: ask_user completo antes da execução e
    /// com gate durável íntegro volta ao gate em vez de virar interrupted.</summary>
    [Test]
    public void Replay_AskUserComGateDuravel_VoltaComoPendente()
    {
        var argumentsJson = JsonSerializer.Serialize(
            new { question = "Ambiente?" }, JsonOptions);
        var toolCallsJson = JsonSerializer.Serialize(new[]
        {
            new
            {
                id = "q1", type = "function",
                function = new { name = "builtin:ask_user", arguments = argumentsJson },
            },
        }, JsonOptions);
        var assistant = new ChatCompletionMessage("assistant", "",
            ToolCallsJson: toolCallsJson);
        var events = EventosBaseCall("q1", assistant).ToList();
        events.Add(new ChatRunEvent
        {
            RunId = "r", Seq = 4, Type = RunEventWriter.Types.ApprovalGateOpened,
            PayloadJson = JsonSerializer.Serialize(new
            {
                callId = "q1",
                gate = "ask_user",
                toolName = "builtin:ask_user",
                argPattern = "*",
                canRemember = false,
                asked = new RunQuestionAskedEvent(
                    "q1", "Ambiente?", ["prod"], false, Tool: "builtin:ask_user"),
            }, JsonOptions),
        });

        events.Add(new ChatRunEvent
        {
            RunId = "r", Seq = 5,
            Type = PermissionPromptSuggestionService.ApprovalDecisionType,
            PayloadJson = JsonSerializer.Serialize(new
            {
                callId = "q1", approved = true, message = "prod",
            }, JsonOptions),
        });
        var plan = RunRecoveryPlanner.Replay(events)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.PendingToolCalls!.Select(c => c.Id),
                Is.EqualTo(["q1"]));
            Assert.That(plan.RecoveredTools, Is.Zero);
            Assert.That(plan.Messages.Any(m => m.ToolCallId == "q1"), Is.False);
        }
    }

    /// <summary>Covers RF-004 edge: sem gate durável o comportamento legado
    /// conservador de ask_user permanece interrupted.</summary>
    [Test]
    public void Replay_AskUserSemGateDuravel_SegueInterrompido()
    {
        var argumentsJson = JsonSerializer.Serialize(
            new { question = "Ambiente?" }, JsonOptions);
        var toolCallsJson = JsonSerializer.Serialize(new[]
        {
            new
            {
                id = "q1", type = "function",
                function = new { name = "builtin:ask_user", arguments = argumentsJson },
            },
        }, JsonOptions);
        var assistant = new ChatCompletionMessage("assistant", "",
            ToolCallsJson: toolCallsJson);
        var plan = RunRecoveryPlanner.Replay(EventosBaseCall("q1", assistant).ToList())!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.PendingToolCalls, Is.Empty);
            Assert.That(plan.RecoveredTools, Is.EqualTo(1));
            Assert.That(plan.Messages.Last().Content, Does.Contain("interrupted"));
        }
    }

    /// <summary>Covers RF-004/AC-10: plan_exit só volta quando o artifact
    /// estrutural durável é válido; metadata inválida permanece conservadora.</summary>
    [Test]
    public void Replay_PlanExit_ValidaArtifactOuCaiConservador()
    {
        foreach (var (path, esperadoPendente) in new (string? Path, bool Expected)[]
        {
            (".openwebui/plans/run-1.md", true),
            (null, false),
            ("../plan.md", false),
        })
        {
            var argumentsJson = JsonSerializer.Serialize(
                new { plan = "## Objetivo\nexecutar" }, JsonOptions);
            var toolCallsJson = JsonSerializer.Serialize(new[]
            {
                new
                {
                    id = "p1", type = "function",
                    function = new { name = "builtin:plan_exit", arguments = argumentsJson },
                },
            }, JsonOptions);
            var assistant = new ChatCompletionMessage("assistant", "",
                ToolCallsJson: toolCallsJson);
            var events = EventosBaseCall("p1", assistant).ToList();
            events.Add(new ChatRunEvent
            {
                RunId = "r", Seq = 4, Type = RunEventWriter.Types.ApprovalGateOpened,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    callId = "p1",
                    gate = "plan_exit",
                    toolName = "builtin:plan_exit",
                    argPattern = "*",
                    canRemember = false,
                    asked = new RunQuestionAskedEvent(
                        "p1", "Executar este plano?", ["Executar o plano"], false),
                    planPath = path,
                    sessionPlanPath = (string?)null,
                }, JsonOptions),
            });

            var plan = RunRecoveryPlanner.Replay(events)!;

            Assert.That(plan.PendingToolCalls!.Any(c => c.Id == "p1"),
                Is.EqualTo(esperadoPendente), $"path={path ?? "<null>"}");
        }
    }

    static IEnumerable<ChatRunEvent> EventosBaseCall(
        string callId, ChatCompletionMessage assistant)
    {
        yield return new ChatRunEvent
        {
            RunId = "r", Seq = 1, Type = RunEventWriter.Types.Snapshot,
            PayloadJson = SnapshotJson(1, [new ChatCompletionMessage("user", "oi")], [], 0),
        };
        yield return new ChatRunEvent
        {
            RunId = "r", Seq = 2, Type = RunEventWriter.Types.StepFinished,
            PayloadJson = JsonSerializer.Serialize(new
            {
                round = 1,
                calls = new[] { callId },
                callDetails = new[] { new { id = callId, outputTruncated = false } },
            }, JsonOptions),
        };
        yield return new ChatRunEvent
        {
            RunId = "r", Seq = 3, Type = RunEventWriter.Types.MessagesAdded,
            PayloadJson = JsonSerializer.Serialize(new
            {
                messages = new[] { assistant }, toolMessages = new[] { assistant },
            }, JsonOptions),
        };
    }

    /// <summary>Seed completo de uma pergunta ask_user aberta antes do
    /// restart, com decisão durável opcional já respondida pelo dono.</summary>
    static List<(int Seq, string Type, string PayloadJson)> EventosAskUserGate(
        string callId, (bool Approved, string? Message)? decision = null)
    {
        var argumentsJson = JsonSerializer.Serialize(
            new { question = "Ambiente?" }, JsonOptions);
        var toolCallsJson = JsonSerializer.Serialize(new[]
        {
            new
            {
                id = callId, type = "function",
                function = new { name = "builtin:ask_user", arguments = argumentsJson },
            },
        }, JsonOptions);
        var assistant = new ChatCompletionMessage("assistant", "",
            ToolCallsJson: toolCallsJson);
        var eventos = EventosBaseCall(callId, assistant)
            .Select(e => ((int)e.Seq, e.Type, e.PayloadJson)).ToList();
        eventos.Add((4, RunEventWriter.Types.ApprovalGateOpened,
            JsonSerializer.Serialize(new
            {
                callId,
                gate = "ask_user",
                toolName = "builtin:ask_user",
                argPattern = "*",
                canRemember = false,
                asked = new RunQuestionAskedEvent(
                    callId, "Ambiente?", ["prod"], false, Tool: "builtin:ask_user"),
            }, JsonOptions)));
        if (decision is { } answered)
        {
            eventos.Add((5, PermissionPromptSuggestionService.ApprovalDecisionType,
                JsonSerializer.Serialize(new
                {
                    callId,
                    approved = answered.Approved,
                    message = answered.Message,
                }, JsonOptions)));
        }
        return eventos;
    }

    [Test]
    public void Replay_CallComExecutionStarted_NaoReexecuta()
    {
        // SPEC-20261226-preexecution-tool-resume RF-001/002: execution_started
        // é a fronteira de side effect — sem result ela permanece interrupted.
        var assistant = new ChatCompletionMessage("assistant", "",
            ToolCallsJson: "[{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"eco\",\"arguments\":\"{}\"}}]");
        var events = new List<ChatRunEvent>
        {
            new() { RunId = "r", Seq = 1, Type = RunEventWriter.Types.Snapshot,
                PayloadJson = SnapshotJson(1, [new ChatCompletionMessage("user", "oi")], [], 0) },
            new() { RunId = "r", Seq = 2, Type = RunEventWriter.Types.StepFinished,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    round = 1,
                    calls = C1Array,
                    callDetails = new[] { new { id = "c1", outputTruncated = false } },
                }, JsonOptions) },
            new() { RunId = "r", Seq = 3, Type = RunEventWriter.Types.MessagesAdded,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    messages = new[] { assistant },
                    toolMessages = new[] { assistant },
                }, JsonOptions) },
            new() { RunId = "r", Seq = 4, Type = RunEventWriter.Types.ToolExecutionStarted,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    callId = "c1", invocationId = "inv-" + new string('a', 32), tool = "eco",
                }, JsonOptions) },
        };

        var plan = RunRecoveryPlanner.Replay(events)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.Round, Is.EqualTo(2));
            Assert.That(plan.RecoveredTools, Is.EqualTo(1));
            Assert.That(plan.PendingToolCalls, Is.Empty);
            Assert.That(plan.Messages.Last().ToolCallId, Is.EqualTo("c1"));
            Assert.That(plan.Messages.Last().Content, Does.Contain("interrupted"));
        }
    }

    [Test]
    public void Replay_ToolCallsJsonMalformedo_CaiEmInterrompidoSemThrow()
    {
        // SPEC-20261226-preexecution-tool-resume RF-005 edge: sem arguments
        // íntegros no histórico já persistido, não há como reconstruir a
        // call com segurança — fallback conservador.
        var assistant = new ChatCompletionMessage(
            "assistant", "", ToolCallsJson: "{ json quebrado");
        var events = new List<ChatRunEvent>
        {
            new() { RunId = "r", Seq = 1, Type = RunEventWriter.Types.Snapshot,
                PayloadJson = SnapshotJson(1, [new ChatCompletionMessage("user", "oi")], [], 0) },
            new() { RunId = "r", Seq = 2, Type = RunEventWriter.Types.StepFinished,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    round = 1,
                    calls = C1Array,
                    callDetails = new[] { new { id = "c1", outputTruncated = false } },
                }, JsonOptions) },
            new() { RunId = "r", Seq = 3, Type = RunEventWriter.Types.MessagesAdded,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    messages = new[] { assistant }, toolMessages = new[] { assistant },
                }, JsonOptions) },
        };

        var plan = RunRecoveryPlanner.Replay(events)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.PendingToolCalls, Is.Empty);
            Assert.That(plan.RecoveredTools, Is.EqualTo(1));
            Assert.That(plan.Messages.Any(m => m.ToolCallId == "c1"
                && m.Content.Contains("interrupted")), Is.True);
        }
    }

    [Test]
    public void Replay_IdDuplicado_NaoReexecutaPorAmbiguidade()
    {
        // SPEC-20261226-preexecution-tool-resume edge: id repetido torna a
        // fronteira started/result ambígua; vence a opção sem side effect.
        const string callsJson = "["
            + "{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"eco\",\"arguments\":\"{}\"}},"
            + "{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"eco\",\"arguments\":\"{}\"}}]";
        var assistant = new ChatCompletionMessage(
            "assistant", "", ToolCallsJson: callsJson);
        var events = new List<ChatRunEvent>
        {
            new() { RunId = "r", Seq = 1, Type = RunEventWriter.Types.Snapshot,
                PayloadJson = SnapshotJson(1, [new ChatCompletionMessage("user", "oi")], [], 0) },
            new() { RunId = "r", Seq = 2, Type = RunEventWriter.Types.StepFinished,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    round = 1,
                    calls = C1C1Array,
                    callDetails = new[]
                    {
                        new { id = "c1", outputTruncated = false },
                        new { id = "c1", outputTruncated = false },
                    },
                }, JsonOptions) },
            new() { RunId = "r", Seq = 3, Type = RunEventWriter.Types.MessagesAdded,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    messages = new[] { assistant }, toolMessages = new[] { assistant },
                }, JsonOptions) },
        };

        var plan = RunRecoveryPlanner.Replay(events)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.PendingToolCalls, Is.Empty);
            Assert.That(plan.RecoveredTools, Is.EqualTo(1));
            Assert.That(plan.Messages.Count(m => m.ToolCallId == "c1"
                && m.Content.Contains("interrupted")), Is.EqualTo(1));
        }
    }

    [Test]
    public void Replay_ParaleloParcial_SeparaIniciadaDaPreExecucao()
    {
        // SPEC-20261226-preexecution-tool-resume RF-002 edge: resultado
        // persistido permanece, iniciada sem resultado vira interrupted e
        // ainda-não-iniciada volta como pendente.
        const string callsJson = "["
            + "{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"eco\",\"arguments\":\"{}\"}},"
            + "{\"id\":\"c2\",\"type\":\"function\",\"function\":{\"name\":\"eco\",\"arguments\":\"{}\"}},"
            + "{\"id\":\"c3\",\"type\":\"function\",\"function\":{\"name\":\"eco\",\"arguments\":\"{}\"}}]";
        var assistant = new ChatCompletionMessage(
            "assistant", "", ToolCallsJson: callsJson);
        var details = new[]
        {
            new { id = "c1", outputTruncated = false },
            new { id = "c2", outputTruncated = false },
            new { id = "c3", outputTruncated = false },
        };
        var events = new List<ChatRunEvent>
        {
            new() { RunId = "r", Seq = 1, Type = RunEventWriter.Types.Snapshot,
                PayloadJson = SnapshotJson(1, [new ChatCompletionMessage("user", "oi")], [], 0) },
            new() { RunId = "r", Seq = 2, Type = RunEventWriter.Types.StepFinished,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    round = 1, calls = C1C2C3Array, callDetails = details,
                }, JsonOptions) },
            new() { RunId = "r", Seq = 3, Type = RunEventWriter.Types.MessagesAdded,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    messages = new[] { assistant }, toolMessages = new[] { assistant },
                }, JsonOptions) },
            new() { RunId = "r", Seq = 4, Type = RunEventWriter.Types.ToolExecutionStarted,
                PayloadJson = JsonSerializer.Serialize(new { callId = "c1" }, JsonOptions) },
            new() { RunId = "r", Seq = 5, Type = RunEventWriter.Types.ToolResult,
                PayloadJson = JsonSerializer.Serialize(new { callId = "c1", output = "ok" }, JsonOptions) },
            new() { RunId = "r", Seq = 6, Type = RunEventWriter.Types.ToolExecutionStarted,
                PayloadJson = JsonSerializer.Serialize(new { callId = "c2" }, JsonOptions) },
        };

        var plan = RunRecoveryPlanner.Replay(events)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.Round, Is.EqualTo(1));
            Assert.That(plan.RecoveredTools, Is.EqualTo(1));
            Assert.That(plan.PendingToolCalls!.Select(c => c.Id),
                Is.EqualTo(["c3"]));
            Assert.That(plan.Messages.Count(m =>
                m is { ToolCallId: "c1", Content: "ok" }), Is.EqualTo(1));
            Assert.That(plan.Messages.Count(m => m.ToolCallId == "c2"
                && m.Content.Contains("interrupted")), Is.EqualTo(1));
            Assert.That(plan.Messages.Any(m => m.ToolCallId == "c3"), Is.False);
        }
    }

    [Test]
    public void Replay_ExecutionStartedForaDeOrdem_NaoReexecuta()
    {
        // Defesa contra trilha corrompida: mesmo que o evento started apareça
        // antes do step_finished por corrupção/ordem inconsistente, o id já
        // cruzou a fronteira e nunca pode voltar para execução.
        const string callsJson = "["
            + "{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"eco\",\"arguments\":\"{}\"}}]";
        var assistant = new ChatCompletionMessage(
            "assistant", "", ToolCallsJson: callsJson);
        var events = new List<ChatRunEvent>
        {
            new() { RunId = "r", Seq = 1, Type = RunEventWriter.Types.Snapshot,
                PayloadJson = SnapshotJson(1, [new ChatCompletionMessage("user", "oi")], [], 0) },
            new() { RunId = "r", Seq = 2, Type = RunEventWriter.Types.ToolExecutionStarted,
                PayloadJson = JsonSerializer.Serialize(new { callId = "c1" }, JsonOptions) },
            new() { RunId = "r", Seq = 3, Type = RunEventWriter.Types.StepFinished,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    round = 1,
                    calls = C1Array,
                    callDetails = new[] { new { id = "c1", outputTruncated = false } },
                }, JsonOptions) },
            new() { RunId = "r", Seq = 4, Type = RunEventWriter.Types.MessagesAdded,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    messages = new[] { assistant }, toolMessages = new[] { assistant },
                }, JsonOptions) },
        };

        var plan = RunRecoveryPlanner.Replay(events)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.PendingToolCalls, Is.Empty);
            Assert.That(plan.RecoveredTools, Is.EqualTo(1));
            Assert.That(plan.Messages.Any(m => m.ToolCallId == "c1"
                && m.Content.Contains("interrupted")), Is.True);
        }
    }

    [Test]
    public void Replay_ToolResultForaDeOrdem_NaoReexecuta()
    {
        // Um resultado já existente para o id liquida a call mesmo quando a
        // trilha corrompida o ordena antes do step_finished; reexecutar seria
        // pior que preservar o resultado durável.
        const string callsJson = "["
            + "{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"eco\",\"arguments\":\"{}\"}}]";
        var assistant = new ChatCompletionMessage(
            "assistant", "", ToolCallsJson: callsJson);
        var events = new List<ChatRunEvent>
        {
            new() { RunId = "r", Seq = 1, Type = RunEventWriter.Types.Snapshot,
                PayloadJson = SnapshotJson(1, [new ChatCompletionMessage("user", "oi")], [], 0) },
            new() { RunId = "r", Seq = 2, Type = RunEventWriter.Types.ToolResult,
                PayloadJson = JsonSerializer.Serialize(new { callId = "c1", output = "ok" }, JsonOptions) },
            new() { RunId = "r", Seq = 3, Type = RunEventWriter.Types.StepFinished,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    round = 1,
                    calls = C1Array,
                    callDetails = new[] { new { id = "c1", outputTruncated = false } },
                }, JsonOptions) },
            new() { RunId = "r", Seq = 4, Type = RunEventWriter.Types.MessagesAdded,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    messages = new[] { assistant }, toolMessages = new[] { assistant },
                }, JsonOptions) },
        };

        var plan = RunRecoveryPlanner.Replay(events)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.PendingToolCalls, Is.Empty);
            Assert.That(plan.RecoveredTools, Is.Zero);
            Assert.That(plan.Messages.Count(m =>
                m is { ToolCallId: "c1", Content: "ok" }), Is.EqualTo(1));
        }
    }

    [Test]
    public void Replay_ExecutionStartedMalformedo_NaoReexecutaNada()
    {
        // Um marker started corrompido pode esconder a fronteira real de uma
        // call mutável. Na dúvida, nenhuma call pendente do delta é recuperada.
        const string callsJson = "["
            + "{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"eco\",\"arguments\":\"{}\"}}]";
        var assistant = new ChatCompletionMessage(
            "assistant", "", ToolCallsJson: callsJson);
        var events = new List<ChatRunEvent>
        {
            new() { RunId = "r", Seq = 1, Type = RunEventWriter.Types.Snapshot,
                PayloadJson = SnapshotJson(1, [new ChatCompletionMessage("user", "oi")], [], 0) },
            new() { RunId = "r", Seq = 2, Type = RunEventWriter.Types.StepFinished,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    round = 1,
                    calls = C1Array,
                    callDetails = new[] { new { id = "c1", outputTruncated = false } },
                }, JsonOptions) },
            new() { RunId = "r", Seq = 3, Type = RunEventWriter.Types.MessagesAdded,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    messages = new[] { assistant }, toolMessages = new[] { assistant },
                }, JsonOptions) },
            new() { RunId = "r", Seq = 4, Type = RunEventWriter.Types.ToolExecutionStarted,
                PayloadJson = "not-json" },
        };

        var plan = RunRecoveryPlanner.Replay(events)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.PendingToolCalls, Is.Empty);
            Assert.That(plan.RecoveredTools, Is.EqualTo(1));
            Assert.That(plan.Messages.Any(m => m.ToolCallId == "c1"
                && m.Content.Contains("interrupted")), Is.True);
        }
    }

    [Test]
    public void Replay_MetadataDuplicadaMesmoId_NaoReexecutaPorAmbiguidade()
    {
        // A mesma call id não pode aparecer em dois assistant ToolCallsJson
        // com argumentos distintos; escolher um deles reexecutaria uma ação
        // que pode não ser a despachada.
        const string callsJsonA = "["
            + "{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"eco\",\"arguments\":\"{\\\"a\\\":1}\"}}]";
        const string callsJsonB = "["
            + "{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"eco\",\"arguments\":\"{\\\"a\\\":2}\"}}]";
        var assistantA = new ChatCompletionMessage(
            "assistant", "", ToolCallsJson: callsJsonA);
        var assistantB = new ChatCompletionMessage(
            "assistant", "", ToolCallsJson: callsJsonB);
        var events = new List<ChatRunEvent>
        {
            new() { RunId = "r", Seq = 1, Type = RunEventWriter.Types.Snapshot,
                PayloadJson = SnapshotJson(1, [new ChatCompletionMessage("user", "oi")], [], 0) },
            new() { RunId = "r", Seq = 2, Type = RunEventWriter.Types.StepFinished,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    round = 1,
                    calls = C1Array,
                    callDetails = new[] { new { id = "c1", outputTruncated = false } },
                }, JsonOptions) },
            new() { RunId = "r", Seq = 3, Type = RunEventWriter.Types.MessagesAdded,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    messages = new[] { assistantA }, toolMessages = new[] { assistantA },
                }, JsonOptions) },
            new() { RunId = "r", Seq = 4, Type = RunEventWriter.Types.MessagesAdded,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    messages = new[] { assistantB }, toolMessages = new[] { assistantB },
                }, JsonOptions) },
        };

        var plan = RunRecoveryPlanner.Replay(events)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.PendingToolCalls, Is.Empty);
            Assert.That(plan.RecoveredTools, Is.EqualTo(1));
            Assert.That(plan.Messages.Any(m => m.ToolCallId == "c1"
                && m.Content.Contains("interrupted")), Is.True);
        }
    }

    [Test]
    public void Replay_CallApenasEmDetails_CaiEmInterrompido()
    {
        // callDetails complementa calls com outputTruncated, mas não substitui
        // a ordem provider-facing de calls; metadata sem essa ordem é legado/
        // inconsistente e não volta para execução.
        const string callsJson = "["
            + "{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"eco\",\"arguments\":\"{}\"}}]";
        var assistant = new ChatCompletionMessage(
            "assistant", "", ToolCallsJson: callsJson);
        var events = new List<ChatRunEvent>
        {
            new() { RunId = "r", Seq = 1, Type = RunEventWriter.Types.Snapshot,
                PayloadJson = SnapshotJson(1, [new ChatCompletionMessage("user", "oi")], [], 0) },
            new() { RunId = "r", Seq = 2, Type = RunEventWriter.Types.StepFinished,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    round = 1,
                    callDetails = new[] { new { id = "c1", outputTruncated = false } },
                }, JsonOptions) },
            new() { RunId = "r", Seq = 3, Type = RunEventWriter.Types.MessagesAdded,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    messages = new[] { assistant }, toolMessages = new[] { assistant },
                }, JsonOptions) },
        };

        var plan = RunRecoveryPlanner.Replay(events)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.PendingToolCalls, Is.Empty);
            Assert.That(plan.RecoveredTools, Is.Zero);
        }
    }

    [Test]
    public void Replay_OutputTruncatedOuGateComResposta_NaoReexecuta()
    {
        // SPEC-20261226-preexecution-tool-resume RF-002/AC: output truncado
        // e gates cujo output é a resposta do dono ficam no fallback seguro.
        const string callsJson = "["
            + "{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"eco\",\"arguments\":\"{}\"}},"
            + "{\"id\":\"c2\",\"type\":\"function\",\"function\":{\"name\":\"builtin:ask_user\",\"arguments\":\"{}\"}}]";
        var assistant = new ChatCompletionMessage(
            "assistant", "", ToolCallsJson: callsJson);
        var events = new List<ChatRunEvent>
        {
            new() { RunId = "r", Seq = 1, Type = RunEventWriter.Types.Snapshot,
                PayloadJson = SnapshotJson(1, [new ChatCompletionMessage("user", "oi")], [], 0) },
            new() { RunId = "r", Seq = 2, Type = RunEventWriter.Types.StepFinished,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    round = 1,
                    calls = Value,
                    callDetails = new[]
                    {
                        new { id = "c1", outputTruncated = true },
                        new { id = "c2", outputTruncated = false },
                    },
                }, JsonOptions) },
            new() { RunId = "r", Seq = 3, Type = RunEventWriter.Types.MessagesAdded,
                PayloadJson = JsonSerializer.Serialize(new
                {
                    messages = new[] { assistant }, toolMessages = new[] { assistant },
                }, JsonOptions) },
        };

        var plan = RunRecoveryPlanner.Replay(events)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.Round, Is.EqualTo(2));
            Assert.That(plan.RecoveredTools, Is.EqualTo(2));
            Assert.That(plan.PendingToolCalls, Is.Empty);
            Assert.That(plan.Messages.Count(m =>
                m.Content.Contains("interrupted")), Is.EqualTo(2));
        }
    }

    [Test]
    public void Replay_RespostaFinalNaoPersistida_RetomaAposUltimoStep()
    {
        var events = new List<ChatRunEvent>
        {
            new() { RunId = "r", Seq = 1, Type = RunEventWriter.Types.Snapshot,
                PayloadJson = SnapshotJson(3, [new ChatCompletionMessage("user", "oi")], [], 3) },
            new() { RunId = "r", Seq = 2, Type = RunEventWriter.Types.StepFinished,
                PayloadJson = JsonSerializer.Serialize(
                    new { round = 3, calls = Array.Empty<string>() }, JsonOptions) },
        };
        var plan = RunRecoveryPlanner.Replay(events)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.Round, Is.EqualTo(4));
            Assert.That(plan.RecoveredTools, Is.Zero);
        }
    }

    // ---- SPEC-20261124: watchdog periódico (sweep com includeQueued:false) ----

    [Test]
    public async Task Watchdog_Periodico_NaoReenfileiraQueued()
    {
        var chat = await CriarChatAsync();
        var run = await SemearRunMortaAsync(chat.Id, null,
            status: ChatRunStatus.Queued);

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None, includeQueued: false);

        // Se o modo periódico re-enfileirasse, um worker a executaria e
        // o status sairia de queued. Sem enqueue manual, ela fica parada.
        await Task.Delay(800);
        var atual = await CarregarRunAsync(run.Id);
        Assert.That(atual.Status, Is.EqualTo(ChatRunStatus.Queued));
    }

    [Test]
    public async Task Watchdog_RunLocalAtiva_StopEnaoReenfileira()
    {
        var chat = await CriarChatAsync();
        var run = await SemearRunMortaAsync(chat.Id, null,
            owner: ChatRunDispatcher.CurrentInstanceId);

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        using var cts = dispatcher.RegisterRunCancelForTest(run.Id);
        try
        {
            await dispatcher.SweepOrphansAsync(CancellationToken.None, includeQueued: false);

            Assert.That(cts.IsCancellationRequested, Is.True,
                "run stale ainda ativa neste processo devia levar TryStop");
            // Sem executor real atrás do cts, o status fica Running — o
            // ponto é não ter sido reivindicada p/ requeue (isso faria um
            // segundo worker rodá-la em dobro).
            var atual = await CarregarRunAsync(run.Id);
            Assert.That(atual.Status, Is.EqualTo(ChatRunStatus.Running));
        }
        finally
        {
            dispatcher.UnregisterRunCancelForTest(run.Id);
        }
    }

    [Test]
    public async Task Watchdog_RunLocalZumbi_InterruptAposNTicks()
    {
        var chat = await CriarChatAsync();
        var run = await SemearRunMortaAsync(chat.Id, null,
            owner: ChatRunDispatcher.CurrentInstanceId);

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        using var cts = dispatcher.RegisterRunCancelForTest(run.Id);
        try
        {
            // Default WatchdogInterruptAfter=3: dois stops, no 3º tick
            // com a run ainda stale → interrupted forçado.
            for (var i = 0; i < 3; i++)
            {
                await dispatcher.SweepOrphansAsync(
                    CancellationToken.None, includeQueued: false);
            }

            var atual = await CarregarRunAsync(run.Id);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(atual.Status, Is.EqualTo(ChatRunStatus.Interrupted));
                Assert.That(atual.Error, Does.Contain("Watchdog"));
                // Branch do interrupt forçado extraído: a mutação marca
                // CompletedAt para observadores não verem a run como viva.
                Assert.That(atual.CompletedAt, Is.Not.Null);
            }
        }
        finally
        {
            dispatcher.UnregisterRunCancelForTest(run.Id);
        }
    }

    [Test]
    public async Task Watchdog_StaleDonoMorto_ResumivelReivindicada()
    {
        var chat = await CriarChatAsync();
        var run = await SemearRunMortaAsync(chat.Id, null);
        await SemearEventosAsync(run.Id,
            (1, RunEventWriter.Types.Snapshot, SnapshotJson(1,
                [new ChatCompletionMessage("system", "sys"),
                 new ChatCompletionMessage("user", "oi")], [], 0)));

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None, includeQueued: false);

        // Mesmo caminho do boot: reivindica + requeue + retomada conclui
        // com o mock respondendo o final.
        var final = await AguardarFinalAsync(chat.Id, run.Id);
        Assert.That(final.Status, Is.EqualTo("completed"),
            $"run stale de dono morto não retomou via watchdog: {final.Status}");
    }

    [Test]
    public async Task Watchdog_LoopReal_TickPeriodicoMarcaZumbi()
    {
        // Loop de verdade (não o sweep manual): dispatcher próprio com
        // intervalo de 1s e interrupt no 1º tick — cobre WatchdogLoopAsync
        // (delay → sweep → repete) end-to-end.
        var chat = await CriarChatAsync();
        var run = await SemearRunMortaAsync(chat.Id, null,
            owner: ChatRunDispatcher.CurrentInstanceId);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ChatRuns:WatchdogSeconds"] = "1",
                ["ChatRuns:WatchdogInterruptAfter"] = "1",
                ["ChatRuns:ResumeStaleSeconds"] = "1",
            })
            .Build();
        var services = _factory.Services;
        var dispatcher = new ChatRunDispatcher(
            services.GetRequiredService<IServiceScopeFactory>(),
            services.GetRequiredService<ChatRunBroadcaster>(),
            services.GetRequiredService<ChatJobService>(),
            services.GetRequiredService<ChatRunPauses>(),
            services.GetRequiredService<WorktreeService>(),
            config,
            services.GetRequiredService<ILogger<ChatRunDispatcher>>());
        dispatcher.RegisterRunCancelForTest(run.Id);
        await dispatcher.StartAsync(CancellationToken.None);
        try
        {
            var atual = run;
            for (var i = 0; i < 25
                && atual.Status == ChatRunStatus.Running; i++)
            {
                await Task.Delay(400);
                atual = await CarregarRunAsync(run.Id);
            }
            Assert.That(atual.Status, Is.EqualTo(ChatRunStatus.Interrupted),
                "watchdog a 1s devia marcar a run zumbi no 1º tick");
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }
    }

    [Test]
    public void TryStop_SemRegistro_OuDisposed_Comporta()
    {
        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        Assert.That(dispatcher.TryStop("run-inexistente"), Is.False);

        using var cts = dispatcher.RegisterRunCancelForTest("run-descartada");
        cts.Dispose();
        Assert.That(dispatcher.TryStop("run-descartada"), Is.True,
            "cts já descartado = run saindo — stop conta como entregue");
        dispatcher.UnregisterRunCancelForTest("run-descartada");

        using var cts2 = dispatcher.RegisterRunCancelForTest("run-ativa2");
        dispatcher.UnregisterRunCancelForTest("run-ativa2");
        Assert.That(dispatcher.TryStop("run-ativa2"), Is.False,
            "unregister remove o cancel — TryStop volta a false");
    }

    [Test]
    public async Task Watchdog_PausadaENaoStale_SkippedSemTocar()
    {
        var chat = await CriarChatAsync();
        var pausada = await SemearRunMortaAsync(chat.Id, null,
            status: ChatRunStatus.Paused);
        var viva = await SemearRunMortaAsync(chat.Id, null);
        // Heartbeat fresco: viva de verdade — não pode ser tocada.
        await AtualizarRunAsync(viva.Id, r =>
        {
            r.HeartbeatAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            r.OwnerInstance = "outra-instancia";
        });

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None, includeQueued: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((await CarregarRunAsync(pausada.Id)).Status,
                Is.EqualTo(ChatRunStatus.Paused));
            Assert.That((await CarregarRunAsync(viva.Id)).Status,
                Is.EqualTo(ChatRunStatus.Running));
        }
    }

    [Test]
    public async Task Watchdog_HeartbeatVolta_SightingsZeram()
    {
        // interruptAfter=3 via env? Não — o fixture usa os defaults.
        // Cenário: tick1 stale (stop, seen=1) → heartbeat fresco →
        // tick2 stale de novo (seen volta a 1, não a 2) — o contador
        // reseta quando a run sai do radar, então 2 ticks stale NÃO
        // consecutivos não escalam.
        var chat = await CriarChatAsync();
        var run = await SemearRunMortaAsync(chat.Id, null,
            owner: ChatRunDispatcher.CurrentInstanceId);
        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        using var cts = dispatcher.RegisterRunCancelForTest(run.Id);
        try
        {
            await dispatcher.SweepOrphansAsync(CancellationToken.None, includeQueued: false);
            Assert.That(cts.IsCancellationRequested, Is.True);

            await AtualizarRunAsync(run.Id, r =>
                r.HeartbeatAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await dispatcher.SweepOrphansAsync(CancellationToken.None, includeQueued: false);

            await AtualizarRunAsync(run.Id, r => r.HeartbeatAt = 1);
            await dispatcher.SweepOrphansAsync(CancellationToken.None, includeQueued: false);

            // seen resetou no tick do meio → só 1 sighting consecutivo
            // (default interruptAfter=3) → ainda Running, não interrupted.
            Assert.That((await CarregarRunAsync(run.Id)).Status,
                Is.EqualTo(ChatRunStatus.Running));
        }
        finally
        {
            dispatcher.UnregisterRunCancelForTest(run.Id);
        }
    }
}
