using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Cobre SPEC-20261227-agentic-observability RF-001..003: endpoint admin de
/// observabilidade operacional das runs agentic — contagens agregadas por
/// status/tipo/dia, admin-only, nunca conteúdo de payload.
/// </summary>
[TestFixture, IsolateEnvironment]
public sealed class AgenticAnalyticsTests
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;
    private string _adminToken = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-agentic-analytics-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", $"Data Source={_dbPath}");
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();

        var admin = await SignUpAsync("Admin", "admin@agentic.local", "senha123");
        _adminToken = admin.Token;
        UseToken(_adminToken);
        await _client.PostAsJsonAsync("/api/v1/auths/admin/config",
            AdminConfig.Default with { DefaultUserRole = "user" });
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

    private async Task<AuthResponse> SignUpAsync(string name, string email, string password)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/auths/signup", new SignUpRequest(name, email, password));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private void UseToken(string token) =>
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

    private async Task SeedRunsAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (await db.ChatRuns.AnyAsync(r => r.Id == "ar-1"))
        {
            return;
        }
        var ownerId = await db.Users.Select(u => u.Id).FirstAsync();
        db.Chats.Add(new Chat { Id = "chat-seed", UserId = ownerId });
        await db.SaveChangesAsync();
        foreach (var (id, status) in new[]
        {
            ("ar-1", "completed"), ("ar-2", "failed"), ("ar-3", "running"),
        })
        {
            db.ChatRuns.Add(new ChatRun
            {
                Id = id,
                ChatId = "chat-seed",
                UserId = ownerId,
                Model = "m",
                Status = status,
                RequestJson = "{}",
                CreatedAt = now,
            });
        }
        var secretMarker = "payload-super-secreto-nao-pode-vazar";
        var events = new[]
        {
            ("ar-1", 1L, "approval_gate_opened"),
            ("ar-1", 2L, "tool_call"),
            ("ar-1", 3L, "tool_result"),
            ("ar-1", 4L, "compaction_applied"),
            ("ar-2", 1L, "tool_call"),
            ("ar-2", 2L, "prompt_injection_probe"),
            ("ar-3", 1L, "approval_gate_opened"),
        };
        foreach (var (runId, seq, type) in events)
        {
            db.ChatRunEvents.Add(new ChatRunEvent
            {
                RunId = runId,
                Seq = seq,
                Type = type,
                PayloadJson = $$"""{"note":"{{secretMarker}}"}""",
                CreatedAt = now,
            });
        }
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task Agentic_UsuarioComum_Retorna403()
    {
        var user = await SignUpAsync("User", "user@agentic.local", "senha123");
        UseToken(user.Token);

        var response = await _client.GetAsync("/api/v1/analytics/agentic");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task Agentic_Admin_ContagensExatasSemVazamento()
    {
        await SeedRunsAsync();
        UseToken(_adminToken);

        var response = await _client.GetAsync("/api/v1/analytics/agentic?days=7");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var body = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(body).RootElement;

        using (Assert.EnterMultipleScope())
        {
            var byStatus = json.GetProperty("runsByStatus");
            Assert.That(byStatus.GetProperty("completed").GetInt32(), Is.EqualTo(1));
            Assert.That(byStatus.GetProperty("failed").GetInt32(), Is.EqualTo(1));
            Assert.That(byStatus.GetProperty("running").GetInt32(), Is.EqualTo(1));

            var byType = json.GetProperty("eventsByType");
            Assert.That(byType.GetProperty("approval_gate_opened").GetInt32(), Is.EqualTo(2));
            Assert.That(byType.GetProperty("tool_call").GetInt32(), Is.EqualTo(2));
            Assert.That(byType.GetProperty("compaction_applied").GetInt32(), Is.EqualTo(1));

            Assert.That(json.GetProperty("approvalGatesOpened").GetInt32(), Is.EqualTo(2));
            Assert.That(json.GetProperty("compactions").GetProperty("applied").GetInt32(), Is.EqualTo(1));
            Assert.That(json.GetProperty("securityProbes").GetProperty("promptInjection").GetInt32(), Is.EqualTo(1));
        }
        // RF-003: nenhuma substring de payload semeado aparece na resposta.
        Assert.That(body, Does.Not.Contain("payload-super-secreto-nao-pode-vazar"));
    }
}
