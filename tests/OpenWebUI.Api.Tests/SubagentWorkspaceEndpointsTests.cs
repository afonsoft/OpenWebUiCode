using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Api.Endpoints;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Cobertura do endpoint de snapshot do workspace paralelo
/// (SPEC-20261228-subagent-parallel-workspace RF-011): owner-scoped,
/// mapeamento da máquina de estados, pendências e artifacts recentes.
/// </summary>
[TestFixture, IsolateEnvironment]
public class SubagentWorkspaceEndpointsTests
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-ws-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", $"Data Source={_dbPath}");
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();
        var admin = await SignUpAsync("Admin", "admin@ws.local");
        UseToken(admin.Token);
        var config = AdminConfig.Default with { DefaultUserRole = "user" };
        var updated = await _client.PostAsJsonAsync("/api/v1/auths/admin/config", config);
        Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        _client.DefaultRequestHeaders.Authorization = null;
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _client.Dispose();
        _factory.Dispose();
        if (File.Exists(_dbPath))
        {
            TestInfra.DeleteDb(_dbPath);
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
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

    private void Seed(Action<AppDbContext> seed)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        seed(db);
        db.SaveChanges();
    }

    private static Chat ChatPai(string userId, string? id = null) =>
        new() { Id = id ?? Guid.NewGuid().ToString(), UserId = userId, Title = "pai" };

    private static Chat ChatFilho(string userId, string parentId, string title, long createdAt) =>
        new()
        {
            UserId = userId,
            Title = title,
            ParentChatId = parentId,
            CreatedAt = createdAt,
        };

    private static ChatRun Run(string chatId, string userId, string status, long createdAt) =>
        new()
        {
            ChatId = chatId,
            UserId = userId,
            Model = "llama3",
            RequestJson = "{}",
            Status = status,
            CreatedAt = createdAt,
            StartedAt = createdAt + 1,
        };

    [Test]
    public async Task Workspace_SemAutenticacao_Retorna401()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        var response = await _client.GetAsync(
            $"/api/v1/chats/{Guid.NewGuid()}/subagents/workspace");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task Workspace_ChatDeOutroUsuario_Retorna404Indistinguivel()
    {
        var dono = await SignUpAsync("Dono", "dono@ws.local");
        var pai = ChatPai(dono.User.Id);
        Seed(db => db.Chats.Add(pai));

        var intruso = await SignUpAsync("Intruso", "intruso@ws.local");
        UseToken(intruso.Token);
        var response = await _client.GetAsync(
            $"/api/v1/chats/{pai.Id}/subagents/workspace");
        // INV-005: 404 indistinguível — mesmo shape de chat inexistente.
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        var inexistente = await _client.GetAsync(
            $"/api/v1/chats/{Guid.NewGuid()}/subagents/workspace");
        Assert.That(inexistente.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task Workspace_SemFilhos_AgregadoNone()
    {
        var auth = await SignUpAsync("Solo", "solo@ws.local");
        UseToken(auth.Token);
        var pai = ChatPai(auth.User.Id);
        Seed(db => db.Chats.Add(pai));

        var snapshot = await _client.GetFromJsonAsync<SubagentWorkspaceSnapshot>(
            $"/api/v1/chats/{pai.Id}/subagents/workspace");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshot, Is.Not.Null);
            Assert.That(snapshot!.AggregateStatus, Is.EqualTo(SubagentAggregateStatus.None));
            Assert.That(snapshot.Items, Is.Empty);
        }
    }

    [Test]
    public async Task Workspace_MapeiaEstadosCanonicosPorFilho()
    {
        var auth = await SignUpAsync("Map", "map@ws.local");
        UseToken(auth.Token);
        var pai = ChatPai(auth.User.Id);
        var filhoQueued = ChatFilho(auth.User.Id, pai.Id, "queued", 10);
        var filhoTool = ChatFilho(auth.User.Id, pai.Id, "tool", 20);
        var filhoDone = ChatFilho(auth.User.Id, pai.Id, "done", 30);
        var runQueued = Run(filhoQueued.Id, auth.User.Id, ChatRunStatus.Queued, 11);
        var runTool = Run(filhoTool.Id, auth.User.Id, ChatRunStatus.Running, 21);
        var runDone = Run(filhoDone.Id, auth.User.Id, ChatRunStatus.Completed, 31);
        runDone.CompletedAt = 40;

        Seed(db =>
        {
            db.Chats.AddRange(pai, filhoQueued, filhoTool, filhoDone);
            db.ChatRuns.AddRange(runQueued, runTool, runDone);
            db.ChatRunEvents.Add(new ChatRunEvent
            {
                RunId = runTool.Id,
                Seq = 1,
                Type = RunEventWriter.Types.Phase,
                PayloadJson = """{"phase":"running_tool","label":"shell_exec","step":2,"maxSteps":9}""",
            });
        });

        var snapshot = await _client.GetFromJsonAsync<SubagentWorkspaceSnapshot>(
            $"/api/v1/chats/{pai.Id}/subagents/workspace");
        Assert.That(snapshot, Is.Not.Null);
        var items = snapshot!.Items.OrderBy(i => i.Order).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(items, Has.Count.EqualTo(3));
            Assert.That(items[0].Status, Is.EqualTo(SubagentCanonicalStatus.Waiting));
            // Forma completa do contrato de wire (RF-011 §5.1).
            Assert.That(items[0].ChatId, Is.EqualTo(filhoQueued.Id));
            Assert.That(items[0].RunId, Is.EqualTo(runQueued.Id));
            Assert.That(items[0].TargetScope, Is.EqualTo(string.Empty));
            Assert.That(items[0].CoarseStatus, Is.EqualTo(ChatRunStatus.Queued));
            Assert.That(items[0].CreatedAt, Is.EqualTo(10));
            Assert.That(items[0].StartedAt, Is.EqualTo(12));
            Assert.That(items[0].CompletedAt, Is.Null);
            Assert.That(items[0].UnreadCount, Is.EqualTo(0));
            Assert.That(items[2].CompletedAt, Is.EqualTo(40));
            Assert.That(items[1].Status, Is.EqualTo(SubagentCanonicalStatus.Running));
            Assert.That(items[1].Phase, Is.EqualTo("running_tool"));
            Assert.That(items[1].CurrentStepLabel, Is.EqualTo("shell_exec"));
            Assert.That(items[1].Step, Is.EqualTo(2));
            Assert.That(items[1].MaxSteps, Is.EqualTo(9));
            Assert.That(items[2].Status, Is.EqualTo(SubagentCanonicalStatus.Finished));
            // INV-002: nem tudo terminou → agregado ativo.
            Assert.That(snapshot.AggregateStatus, Is.EqualTo(SubagentAggregateStatus.Active));
        }
    }

    [Test]
    public async Task Workspace_GateDeAprovacaoPendente_AwaitingInputENeedsAttention()
    {
        var auth = await SignUpAsync("Gate", "gate@ws.local");
        UseToken(auth.Token);
        var pai = ChatPai(auth.User.Id);
        var filho = ChatFilho(auth.User.Id, pai.Id, "gated", 10);
        var run = Run(filho.Id, auth.User.Id, ChatRunStatus.Running, 11);
        run.ParentRunId = "run-pai";
        run.MetaJson = """{"agent":"code-reviewer","isolation":{"kind":"full"}}""";

        Seed(db =>
        {
            db.Chats.AddRange(pai, filho);
            db.ChatRuns.Add(run);
            db.ChatRunEvents.Add(new ChatRunEvent
            {
                RunId = run.Id,
                Seq = 1,
                Type = RunEventWriter.Types.ApprovalGateOpened,
                PayloadJson = """
                    {
                      "callId": "c1", "gate": "tool", "toolName": "shell_exec",
                      "argPattern": "*", "canRemember": true,
                      "asked": {"callId": "c1", "toolName": "shell_exec", "kind": "approval"}
                    }
                    """,
            });
        });

        var snapshot = await _client.GetFromJsonAsync<SubagentWorkspaceSnapshot>(
            $"/api/v1/chats/{pai.Id}/subagents/workspace");
        Assert.That(snapshot, Is.Not.Null);
        var item = snapshot!.Items.Single();
        using (Assert.EnterMultipleScope())
        {
            // INV-003: pendência de aprovação → awaiting_input + needs_attention.
            Assert.That(item.Status, Is.EqualTo(SubagentCanonicalStatus.AwaitingInput));
            Assert.That(item.HasPendingApproval, Is.True);
            Assert.That(item.HasPendingQuestion, Is.False);
            Assert.That(snapshot.AggregateStatus, Is.EqualTo(SubagentAggregateStatus.NeedsAttention));
            Assert.That(item.AgentName, Is.EqualTo("code-reviewer"));
            Assert.That(item.IsolationKind, Is.EqualTo("full"));
            Assert.That(item.ParentRunId, Is.EqualTo("run-pai"));
        }
    }

    [Test]
    public async Task Workspace_GateFechadoPorToolExecution_NaoFicaPendente()
    {
        var auth = await SignUpAsync("GateClose", "gateclose@ws.local");
        UseToken(auth.Token);
        var pai = ChatPai(auth.User.Id);
        var filho = ChatFilho(auth.User.Id, pai.Id, "gated", 10);
        var run = Run(filho.Id, auth.User.Id, ChatRunStatus.Running, 11);

        Seed(db =>
        {
            db.Chats.AddRange(pai, filho);
            db.ChatRuns.Add(run);
            db.ChatRunEvents.AddRange(
                new ChatRunEvent
                {
                    RunId = run.Id,
                    Seq = 1,
                    Type = RunEventWriter.Types.ApprovalGateOpened,
                    PayloadJson = """
                        {
                          "callId": "c1", "gate": "tool", "toolName": "shell_exec",
                          "argPattern": "*", "canRemember": true,
                          "asked": {"callId": "c1", "toolName": "shell_exec", "kind": "approval"}
                        }
                        """,
                },
                new ChatRunEvent
                {
                    RunId = run.Id,
                    Seq = 2,
                    Type = RunEventWriter.Types.ToolExecutionStarted,
                    PayloadJson = """{"callId":"c1"}""",
                });
        });

        var snapshot = await _client.GetFromJsonAsync<SubagentWorkspaceSnapshot>(
            $"/api/v1/chats/{pai.Id}/subagents/workspace");
        var item = snapshot!.Items.Single();
        using (Assert.EnterMultipleScope())
        {
            // Gate fechado pela execução → run segue running (sem pendência).
            Assert.That(item.HasPendingApproval, Is.False);
            Assert.That(item.Status, Is.EqualTo(SubagentCanonicalStatus.Deciding));
        }
    }

    [Test]
    public async Task Workspace_ErroExpoeSummaryPreviewSanitizado()
    {
        var auth = await SignUpAsync("Err", "err@ws.local");
        UseToken(auth.Token);
        var pai = ChatPai(auth.User.Id);
        var filho = ChatFilho(auth.User.Id, pai.Id, "falho", 10);
        var run = Run(filho.Id, auth.User.Id, ChatRunStatus.Failed, 11);
        run.Error = new string('x', 300);
        run.CompletedAt = 15;

        Seed(db =>
        {
            db.Chats.AddRange(pai, filho);
            db.ChatRuns.Add(run);
        });

        var snapshot = await _client.GetFromJsonAsync<SubagentWorkspaceSnapshot>(
            $"/api/v1/chats/{pai.Id}/subagents/workspace");
        var item = snapshot!.Items.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Status, Is.EqualTo(SubagentCanonicalStatus.Error));
            // Preview truncado — nunca transcript/prompt (RF-011).
            Assert.That(item.SummaryPreview, Has.Length.EqualTo(200));
            // Todos terminais com erro → completed_with_errors (INV-002).
            Assert.That(snapshot!.AggregateStatus,
                Is.EqualTo(SubagentAggregateStatus.CompletedWithErrors));
            // Terminal: cronômetro congelado em CompletedAt - StartedAt.
            Assert.That(item.ActiveElapsedSeconds, Is.EqualTo(15 - 12));
        }
    }

    [Test]
    public async Task Workspace_ArtifactsRecentes_LimitadosACincoOrdenadosPorUpdatedAt()
    {
        var auth = await SignUpAsync("Art", "art@ws.local");
        UseToken(auth.Token);
        var pai = ChatPai(auth.User.Id);
        var filho = ChatFilho(auth.User.Id, pai.Id, "artifex", 10);
        var run = Run(filho.Id, auth.User.Id, ChatRunStatus.Completed, 11);
        run.CompletedAt = 12;

        Seed(db =>
        {
            db.Chats.AddRange(pai, filho);
            db.ChatRuns.Add(run);
            for (var i = 0; i < 7; i++)
            {
                db.RunArtifacts.Add(new RunArtifact
                {
                    ChatId = filho.Id,
                    RunId = run.Id,
                    UserId = auth.User.Id,
                    ArtifactKey = $"k{i}",
                    Type = "report",
                    Title = $"artifact-{i}",
                    Status = RunArtifactStatus.Draft,
                    Version = 1,
                    Summary = $"s{i}",
                    MetadataJson = "{}",
                    CreatedAt = 100,
                    UpdatedAt = 100 + i,
                });
            }
        });

        var snapshot = await _client.GetFromJsonAsync<SubagentWorkspaceSnapshot>(
            $"/api/v1/chats/{pai.Id}/subagents/workspace");
        var item = snapshot!.Items.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(item.Artifacts, Has.Count.EqualTo(5));
            // Ordenados por UpdatedAt desc — mais recentes primeiro.
            Assert.That(item.Artifacts.Select(a => a.Title),
                Is.EqualTo(new[] { "artifact-6", "artifact-5", "artifact-4", "artifact-3", "artifact-2" }));
            // Todos finalizados sem erro → completed (INV-002).
            Assert.That(snapshot!.AggregateStatus, Is.EqualTo(SubagentAggregateStatus.Completed));
        }
    }
}
