using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261218-otel-audit-minimal RF-005: exportação estrutural da
/// trilha durável de uma run para dono/admin, com isolamento de usuário.
/// </summary>
[TestFixture, IsolateEnvironment]
public class RunAuditEndpointsTests
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;
    private AuthResponse _admin = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-audit-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", $"Data Source={_dbPath}");
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();

        _admin = await SignUpAsync("Admin", "admin@audit.local");
        UseToken(_admin.Token);
        var config = AdminConfig.Default with { DefaultUserRole = "user" };
        var updated = await _client.PostAsJsonAsync("/api/v1/auths/admin/config", config);
        Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await updated.Content.ReadAsStringAsync());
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

    [Test]
    public async Task AuditExport_DonoRecebeMetadataEEventosOrdenados()
    {
        var owner = await SignUpAsync("AuditA", "audita@audit.local");
        UseToken(owner.Token);
        var chat = await CriarChatAsync();
        var run = await InsertRunWithEventsAsync(owner.User.Id, chat.Id);

        var response = await _client.GetAsync($"/api/v1/chats/{chat.Id}/runs/{run.Id}/audit");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await response.Content.ReadAsStringAsync());
        var audit = await response.Content.ReadFromJsonAsync<RunAuditResponse>();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(audit, Is.Not.Null);
            Assert.That(audit!.Run.Id, Is.EqualTo(run.Id));
            Assert.That(audit.Run.ChatId, Is.EqualTo(chat.Id));
            Assert.That(audit.Run.UserId, Is.EqualTo(owner.User.Id));
            Assert.That(audit.Run.Status, Is.EqualTo(ChatRunStatus.Completed));
            Assert.That(audit.Run.Model, Is.EqualTo("llama3"));
            Assert.That(audit.Run.CreatedAt, Is.EqualTo(10));
            Assert.That(audit.Run.StartedAt, Is.EqualTo(11));
            Assert.That(audit.Run.CompletedAt, Is.EqualTo(12));
            Assert.That(audit.Run.Error, Is.Null);
            Assert.That(audit.Events.Select(e => e.Seq), Is.EqualTo([1L, 2L]));
            Assert.That(audit.Events[0].Type, Is.EqualTo("step_started"));
            Assert.That(audit.Events[0].CreatedAt, Is.EqualTo(11));
            Assert.That(audit.Events[1].CreatedAt, Is.EqualTo(12));
            Assert.That(audit.Events[0].Payload.GetProperty("step").GetInt32(), Is.EqualTo(1));
            Assert.That(audit.Events[1].Payload.GetProperty("denied").GetBoolean(), Is.False);
        }
    }

    [Test]
    public async Task AuditExport_OutroUsuarioNaoAdmin_404()
    {
        var owner = await SignUpAsync("AuditB", "auditb@audit.local");
        UseToken(owner.Token);
        var chat = await CriarChatAsync();
        var run = await InsertRunWithEventsAsync(owner.User.Id, chat.Id);

        var other = await SignUpAsync("AuditC", "auditc@audit.local");
        UseToken(other.Token);
        var response = await _client.GetAsync($"/api/v1/chats/{chat.Id}/runs/{run.Id}/audit");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task AuditExport_AdminRecebeRunDeTerceiro()
    {
        var owner = await SignUpAsync("AuditD", "auditd@audit.local");
        UseToken(owner.Token);
        var chat = await CriarChatAsync();
        var run = await InsertRunWithEventsAsync(owner.User.Id, chat.Id);

        UseToken(_admin.Token);
        var response = await _client.GetAsync($"/api/v1/chats/{chat.Id}/runs/{run.Id}/audit");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await response.Content.ReadAsStringAsync());
        var audit = await response.Content.ReadFromJsonAsync<RunAuditResponse>();
        Assert.That(audit!.Run.Id, Is.EqualTo(run.Id));
    }

    /// <summary>Covers RF-005/security: admin pode auditar a estrutura da
    /// run de terceiro, mas resposta answer-bearing do dono é redigida —
    /// o valor só precisa existir no durável para recovery, não na exportação
    /// cross-user.</summary>
    [Test]
    public async Task AuditExport_AdminNaoDono_NaoRecebeMessageDeGate()
    {
        var owner = await SignUpAsync("AuditG", "auditg@audit.local");
        UseToken(owner.Token);
        var chat = await CriarChatAsync();
        var run = await InsertRunWithEventsAsync(owner.User.Id, chat.Id);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ChatRunEvents.Add(new ChatRunEvent
            {
                RunId = run.Id,
                Seq = 3,
                Type = PermissionPromptSuggestionService.ApprovalDecisionType,
                PayloadJson = """{"callId":"q1","approved":true,"message":"senha-do-dono"}""",
                CreatedAt = 13,
            });
            await db.SaveChangesAsync();
        }

        UseToken(_admin.Token);
        var audit = await _client.GetFromJsonAsync<RunAuditResponse>(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/audit");

        Assert.That(audit, Is.Not.Null);
        var decision = audit!.Events.Single(e => e.Seq == 3);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Payload.GetProperty("message").GetString(),
                Is.EqualTo(SecretScrubber.Redacted));
            Assert.That(decision.Payload.GetRawText(),
                Does.Not.Contain("senha-do-dono"));
        }

        UseToken(owner.Token);
        var ownerAudit = await _client.GetFromJsonAsync<RunAuditResponse>(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/audit");
        Assert.That(ownerAudit!.Events.Single(e => e.Seq == 3)
            .Payload.GetProperty("message").GetString(),
            Is.EqualTo("senha-do-dono"),
            "o dono mantém a própria resposta na exportação");
    }

    [Test]
    public async Task AuditExport_RunSemEventos_RetornaListaVazia()
    {
        var owner = await SignUpAsync("AuditE", "audite@audit.local");
        UseToken(owner.Token);
        var chat = await CriarChatAsync();
        string runId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var run = new ChatRun
            {
                ChatId = chat.Id,
                UserId = owner.User.Id,
                Model = "llama3",
                RequestJson = "{}",
                Status = ChatRunStatus.Stopped,
                CreatedAt = 30,
                CompletedAt = 31,
            };
            db.ChatRuns.Add(run);
            await db.SaveChangesAsync();
            runId = run.Id;
        }

        var audit = await _client.GetFromJsonAsync<RunAuditResponse>(
            $"/api/v1/chats/{chat.Id}/runs/{runId}/audit");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(audit!.Run.Status, Is.EqualTo(ChatRunStatus.Stopped));
            Assert.That(audit.Events, Is.Empty);
        }
    }


    [Test]
    public async Task AuditExport_EventoLegadoComPayloadInvalido_RetornaString()
    {
        var owner = await SignUpAsync("AuditF", "auditf@audit.local");
        UseToken(owner.Token);
        var chat = await CriarChatAsync();
        var run = await InsertRunWithEventsAsync(owner.User.Id, chat.Id);
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ChatRunEvents.Add(new ChatRunEvent
            {
                RunId = run.Id,
                Seq = 3,
                Type = "legacy",
                PayloadJson = "{broken",
                CreatedAt = 13,
            });
            await db.SaveChangesAsync();
        }

        var audit = await _client.GetFromJsonAsync<RunAuditResponse>(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/audit");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(audit!.Events.Select(e => e.Seq), Is.EqualTo([1L, 2L, 3L]));
            Assert.That(audit.Events[2].Payload.ValueKind, Is.EqualTo(System.Text.Json.JsonValueKind.String));
            Assert.That(audit.Events[2].Payload.GetString(), Is.EqualTo("{broken"));
        }
    }

    private async Task<ChatRun> InsertRunWithEventsAsync(string userId, string chatId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var run = new ChatRun
        {
            ChatId = chatId,
            UserId = userId,
            Model = "llama3",
            RequestJson = "{}",
            Status = ChatRunStatus.Completed,
            CreatedAt = 10,
            StartedAt = 11,
            CompletedAt = 12,
        };
        db.ChatRuns.Add(run);
        db.ChatRunEvents.AddRange(
            new ChatRunEvent
            {
                RunId = run.Id,
                Seq = 2,
                Type = "tool_result",
                PayloadJson = """{"denied":false}""",
                CreatedAt = 12,
            },
            new ChatRunEvent
            {
                RunId = run.Id,
                Seq = 1,
                Type = "step_started",
                PayloadJson = """{"step":1}""",
                CreatedAt = 11,
            });
        await db.SaveChangesAsync();
        return run;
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
            "/api/v1/chats/", new ChatUpsertRequest("Audit chat", ["llama3"], []));
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<ChatResponse>())!;
    }
}
