using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Api.Runs;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261227-chaos-resume-matrix RF-001..003: matriz consolidada de
/// chaos/resume — morte simulada do processo em cada fronteira de
/// persistência, com invariantes transversais pinadas em cada célula:
/// exactly-once de efeitos, append-only dos eventos, ausência de zumbi.
/// O harness replica o de RunRecoveryTests (mock Ollama via HttpListener,
/// runs "mortas" semeadas, sweep explícito); cada célula é independente.
/// </summary>
[TestFixture, IsolateEnvironment]
public class ChaosResumeMatrixTests
{
    private static readonly string[] C1Array = new[] { "c1" };

    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;
    private string _mockBase = null!;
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
            $"openwebui-chaos-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable(
            "ConnectionStrings__Default", $"Data Source={_dbPath}");
        Environment.SetEnvironmentVariable("ChatRuns__WatchdogSeconds", "0");
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();
        _mockBase = StartMock();

        var admin = await SignUpAsync("Admin", "admin@chaos.local");
        _adminId = admin.User.Id;
        UseToken(admin.Token);
        var updated = await _client.PostAsJsonAsync(
            "/api/v1/auths/admin/config",
            AdminConfig.Default with { DefaultUserRole = "user" });
        Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK));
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
                _mock = null!;
            }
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
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private void UseToken(string token) =>
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", token);

    private async Task<ChatResponse> CriarChatAsync()
    {
        var created = await _client.PostAsJsonAsync(
            "/api/v1/chats/", new ChatUpsertRequest("Chat chaos", ["fake:1"], []));
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var chat = (await created.Content.ReadFromJsonAsync<ChatResponse>())!;

        using var scope = _factory.Services.CreateScope();
        var config = scope.ServiceProvider.GetRequiredService<ConfigService>();
        await config.SetAsync(
            $"chat:{chat.Id}:workspace.repo",
            new WorkspaceRepoBinding("a/b", "main", "repos/a__b"),
            CancellationToken.None);
        var patch = await _client.PatchAsJsonAsync(
            $"/api/v1/chats/{chat.Id}", new ChatPatchRequest(null, Mode: "build"));
        Assert.That(patch.StatusCode, Is.EqualTo(HttpStatusCode.OK));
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

    private async Task<ChatRun> SemearRunMortaAsync(string chatId, string? toolId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var agora = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var run = new ChatRun
        {
            ChatId = chatId,
            UserId = _adminId,
            Model = "fake:1",
            Status = ChatRunStatus.Running,
            RequestJson = JsonSerializer.Serialize(new ChatCompletionRequest(
                "fake:1",
                [new ChatCompletionMessage("user", "oi")],
                ToolIds: toolId is null ? null : [toolId]), JsonOptions),
            OwnerInstance = "instancia-morta",
            HeartbeatAt = agora - 3600,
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

    private async Task<ChatRunResponse> AguardarFinalAsync(
        string chatId, string runId, int timeoutSeconds = 60)
    {
        var limite = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < limite)
        {
            var run = await _client.GetFromJsonAsync<ChatRunResponse>(
                $"/api/v1/chats/{chatId}/runs/{runId}");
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

    private static ChatCompletionMessage AssistantComCall(string callId) =>
        new("assistant", "",
            ToolCallsJson: "[{\"id\":\"" + callId + "\",\"type\":\"function\","
                + "\"function\":{\"name\":\"eco\",\"arguments\":\"{}\"}}]");

    /// <summary>
    /// Invariante transversal da matriz: eventos são append-only — os fatos
    /// semeados antes da "morte" permanecem byte-idênticos e os seqs
    /// continuam estritamente crescentes após o resume.
    /// </summary>
    private async Task AssertaAppendOnlyAsync(
        string runId, IReadOnlyList<(int Seq, string Type, string Payload)> semeados)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var eventos = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == runId)
            .OrderBy(e => e.Seq)
            .ToListAsync();
        var seqs = eventos.Select(e => e.Seq).ToList();
        Assert.That(seqs, Is.Ordered, "seqs fora de ordem após resume");
        Assert.That(seqs.Distinct().Count(), Is.EqualTo(seqs.Count),
            "seq duplicado — violação de append-only");
        foreach (var (seq, type, payload) in semeados)
        {
            var original = eventos.Single(e => e.Seq == seq);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(original.Type, Is.EqualTo(type));
                Assert.That(original.PayloadJson, Is.EqualTo(payload),
                    $"evento semeado seq={seq} foi reescrito — append-only violado");
            }
        }
    }

    private static (int, string, string)[] CenaOrfa(
        ChatCompletionMessage assistant) =>
    [
        (1, RunEventWriter.Types.Snapshot, SnapshotJson(2,
            [new ChatCompletionMessage("user", "oi")], [], 1)),
        (2, RunEventWriter.Types.StepFinished,
            JsonSerializer.Serialize(new { round = 2, calls = Value }, JsonOptions)),
        (3, RunEventWriter.Types.MessagesAdded,
            JsonSerializer.Serialize(new { messages = new[] { assistant }, toolMessages = new[] { assistant } }, JsonOptions)),
        (4, RunEventWriter.Types.ToolCall,
            JsonSerializer.Serialize(new { id = "c1", name = "eco" }, JsonOptions)),
        (5, RunEventWriter.Types.ToolResult,
            JsonSerializer.Serialize(new { callId = "c1", output = "resultado-eco" }, JsonOptions)),
        (6, RunEventWriter.Types.ToolCall,
            JsonSerializer.Serialize(new { id = "c2", name = "eco" }, JsonOptions)),
    ];

    /// <summary>Célula 1 — morte pós-resultado parcial: zero re-execução
    /// de efeito já persistido, órfã liquidada com resultado sintético.</summary>
    [Test]
    public async Task Celula_MortePosResultadoParcial_ZeroReexecucao()
    {
        var chat = await CriarChatAsync();
        var toolId = await CriarToolAsync();
        var run = await SemearRunMortaAsync(chat.Id, toolId);
        var hitsAntes = Volatile.Read(ref _ecoHits);
        var cena = CenaOrfa(AssistantComCall("c1"));
        await SemearEventosAsync(run.Id, cena);

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None);

        var final = await AguardarFinalAsync(chat.Id, run.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.EqualTo("completed"),
                $"célula 1 não concluiu: {final.Status}");
            Assert.That(Volatile.Read(ref _ecoHits), Is.EqualTo(hitsAntes),
                "efeito persistido foi re-executado — exactly-once violado");
        }
        await AssertaAppendOnlyAsync(run.Id, cena);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var toolMsgs = await db.ChatMessages.AsNoTracking()
            .Where(m => m.ChatId == chat.Id && m.Role == "tool")
            .ToListAsync();
        Assert.That(toolMsgs.Any(m => m.ToolCallId == "c2"
            && m.Content.Contains("\"interrupted\":true")), Is.True,
            "órfã não liquidada com resultado sintético honesto");
    }

    /// <summary>Célula 2 — morte pré-execução com aprovação durável:
    /// exactly-once da execução aprovada (1 hit, nunca 2).</summary>
    [Test]
    public async Task Celula_MortePreExecucaoAprovada_ExactlyOnce()
    {
        var chat = await CriarChatAsync();
        var toolId = await CriarToolAsync(requiresApproval: true);
        var run = await SemearRunMortaAsync(chat.Id, toolId);
        var assistant = AssistantComCall("c1");
        var hitsAntes = Volatile.Read(ref _ecoHits);
        (int, string, string)[] cena =
        [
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
                JsonSerializer.Serialize(new { callId = "c1", approved = true }, JsonOptions)),
        ];
        await SemearEventosAsync(run.Id, cena);

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None);

        var final = await AguardarFinalAsync(chat.Id, run.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.EqualTo("completed"),
                $"célula 2 não concluiu: {final.Status}");
            Assert.That(Volatile.Read(ref _ecoHits) - hitsAntes, Is.EqualTo(1),
                "execução aprovada não foi exactly-once");
        }
        await AssertaAppendOnlyAsync(run.Id, cena);
    }

    /// <summary>Célula 3 — morte pré-execução com negação durável:
    /// zero execução de efeito e resultado honesto de bloqueio.</summary>
    [Test]
    public async Task Celula_MortePreExecucaoNegada_ZeroExecucao()
    {
        var chat = await CriarChatAsync();
        var toolId = await CriarToolAsync(requiresApproval: true);
        var run = await SemearRunMortaAsync(chat.Id, toolId);
        var assistant = AssistantComCall("c1");
        var hitsAntes = Volatile.Read(ref _ecoHits);
        (int, string, string)[] cena =
        [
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
                JsonSerializer.Serialize(new { callId = "c1", approved = false }, JsonOptions)),
        ];
        await SemearEventosAsync(run.Id, cena);

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None);

        var final = await AguardarFinalAsync(chat.Id, run.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Volatile.Read(ref _ecoHits), Is.EqualTo(hitsAntes),
                "call negada executou efeito — violação de segurança");
            Assert.That(final.Status, Is.EqualTo("completed"),
                $"célula 3 não terminou honestamente: {final.Status}");
        }
        await AssertaAppendOnlyAsync(run.Id, cena);
    }

    /// <summary>Célula 4 — invariante zumbi: run morta nunca permanece
    /// `running` após o sweep — ou retoma para terminal ou falha com
    /// motivo estrutural, nunca silêncio.</summary>
    [Test]
    public async Task Celula_Zumbi_RunMortaNaoPermaneceRunning()
    {
        var chat = await CriarChatAsync();
        var toolId = await CriarToolAsync();
        var run = await SemearRunMortaAsync(chat.Id, toolId);
        var assistant = AssistantComCall("c1");
        (int, string, string)[] cena =
        [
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
        ];
        await SemearEventosAsync(run.Id, cena);

        var dispatcher = _factory.Services.GetRequiredService<ChatRunDispatcher>();
        await dispatcher.SweepOrphansAsync(CancellationToken.None);

        var final = await AguardarFinalAsync(chat.Id, run.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.Not.EqualTo("running")
                .And.Not.EqualTo("queued"), "run zumbi detectada");
            Assert.That(final.Status, Is.EqualTo("completed"),
                $"retomada deveria concluir esta cena: {final.Status}");
        }

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var terminal = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id && e.Type == "run_state")
            .OrderByDescending(e => e.Seq)
            .Select(e => e.PayloadJson)
            .FirstAsync();
        using var doc = JsonDocument.Parse(terminal);
        Assert.That(doc.RootElement.GetProperty("to").GetString(),
            Is.EqualTo("completed"), "transição terminal ausente/dishonesta");
    }
}
