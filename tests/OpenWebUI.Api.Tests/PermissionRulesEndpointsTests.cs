using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Testes BDD dos endpoints <c>/api/v1/permissions/rules</c> e
/// <c>/api/v1/permissions/approvals</c>: CRUD isolado por usuário,
/// validação de regra e revogação de aprovações duráveis.
/// </summary>
[TestFixture, IsolateEnvironment]
[NonParallelizable]
public class PermissionRulesEndpointsTests
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = TestInfra.NewDbPath("permission-rules-e2e");
        Environment.SetEnvironmentVariable(
            "ConnectionStrings__Default", $"Data Source={_dbPath}");
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();

        var adminToken = await SignUpAsync("admin@rules.local");
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", adminToken.Token);
        var updated = await _client.PostAsJsonAsync(
            "/api/v1/auths/admin/config",
            AdminConfig.Default with { DefaultUserRole = "user" });
        Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        _client.DefaultRequestHeaders.Authorization = null;
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _client.Dispose();
        _factory.Dispose();
        TestInfra.DeleteDb(_dbPath);
    }

    private async Task<AuthResponse> SignUpAsync(string email)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/auths/signup", new SignUpRequest("User", email, "senha123"));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private void UseToken(string? token) =>
        _client.DefaultRequestHeaders.Authorization = token is null
            ? null
            : new AuthenticationHeaderValue("Bearer", token);

    private static object RulePayload(
        string action, string resource, string effect, int? position = null) => new
    {
        action,
        resource,
        effect,
        position,
    };

    private AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}")
            .Options;
        return new AppDbContext(options);
    }

    [Test]
    public async Task Rules_RequerAutenticacao()
    {
        UseToken(null);
        var response = await _client.GetAsync("/api/v1/permissions/rules");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task Rules_CicloDeVida_ComCriacaoListagemAtualizacaoERemocao()
    {
        var user = await SignUpAsync("lifecycle@rules.local");
        UseToken(user.Token);

        var createdResponse = await _client.PostAsJsonAsync(
            "/api/v1/permissions/rules", RulePayload("read", "file_read:*", "allow"));
        Assert.That(createdResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var created = await createdResponse.Content.ReadFromJsonAsync<JsonElement>();
        var id = created.GetProperty("id").GetString();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(id, Is.Not.Null.And.Not.Empty);
            Assert.That(created.GetProperty("action").GetString(), Is.EqualTo("read"));
            Assert.That(created.GetProperty("position").GetInt32(), Is.EqualTo(1));
        }

        var list = await _client.GetFromJsonAsync<JsonElement[]>("/api/v1/permissions/rules");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(list, Is.Not.Null);
            Assert.That(list!, Has.Length.EqualTo(1));
            Assert.That(list![0].GetProperty("resource").GetString(), Is.EqualTo("file_read:*"));
        }

        var updatedResponse = await _client.PutAsJsonAsync(
            $"/api/v1/permissions/rules/{id}",
            RulePayload("edit", "file_write:src/**", "ask", 7));
        Assert.That(updatedResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var updated = await updatedResponse.Content.ReadFromJsonAsync<JsonElement>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated.GetProperty("action").GetString(), Is.EqualTo("edit"));
            Assert.That(updated.GetProperty("resource").GetString(), Is.EqualTo("file_write:src/**"));
            Assert.That(updated.GetProperty("effect").GetString(), Is.EqualTo("ask"));
            Assert.That(updated.GetProperty("position").GetInt32(), Is.EqualTo(7));
        }

        var deleted = await _client.DeleteAsync($"/api/v1/permissions/rules/{id}");
        Assert.That(deleted.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        var afterDelete = await _client.GetFromJsonAsync<JsonElement[]>("/api/v1/permissions/rules");
        Assert.That(afterDelete, Is.Empty);
    }

    [Test]
    public async Task Rules_ValidacaoRejeitaActionInvalida()
    {
        var user = await SignUpAsync("invalid@rules.local");
        UseToken(user.Token);

        var response = await _client.PostAsJsonAsync(
            "/api/v1/permissions/rules", RulePayload("acao-invalida", "*", "allow"));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task Rules_UpdateEDeleteDeOutroUsuario_RetornamNotFound()
    {
        var owner = await SignUpAsync("owner@rules.local");
        var other = await SignUpAsync("other@rules.local");

        UseToken(owner.Token);
        var createdResponse = await _client.PostAsJsonAsync(
            "/api/v1/permissions/rules", RulePayload("shell", "shell_exec:ls*", "allow"));
        var created = await createdResponse.Content.ReadFromJsonAsync<JsonElement>();
        var id = created.GetProperty("id").GetString();

        UseToken(other.Token);
        var update = await _client.PutAsJsonAsync(
            $"/api/v1/permissions/rules/{id}", RulePayload("shell", "shell_exec:*", "deny"));
        var delete = await _client.DeleteAsync($"/api/v1/permissions/rules/{id}");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        }
    }

    [Test]
    public async Task Approvals_ListagemERevogacao_SaoIsoladasPorUsuario()
    {
        var user = await SignUpAsync("approvals@rules.local");
        await using (var db = CreateContext())
        {
            db.SavedApprovals.AddRange(
                new SavedApproval
                {
                    UserId = user.User.Id,
                    Workdir = "/repo",
                    Tool = "shell_exec",
                    ArgPattern = "git status*",
                    Decision = "allow",
                    CreatedAt = 10,
                },
                new SavedApproval
                {
                    UserId = user.User.Id,
                    Workdir = "/repo",
                    Tool = "file_write",
                    ArgPattern = "src/**",
                    Decision = "allow",
                    CreatedAt = 20,
                },
                new SavedApproval
                {
                    UserId = "outro-usuario",
                    Workdir = "/repo",
                    Tool = "shell_exec",
                    ArgPattern = "rm *",
                    Decision = "allow",
                    CreatedAt = 30,
                });
            await db.SaveChangesAsync();
        }

        UseToken(user.Token);
        var list = await _client.GetFromJsonAsync<JsonElement[]>("/api/v1/permissions/approvals");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(list, Is.Not.Null);
            Assert.That(list!, Has.Length.EqualTo(2));
            Assert.That(list![0].GetProperty("createdAt").GetInt64(), Is.EqualTo(20));
            Assert.That(list[1].GetProperty("createdAt").GetInt64(), Is.EqualTo(10));
            Assert.That(list.All(x => x.GetProperty("tool").GetString() != "shell_exec" ||
                x.GetProperty("argPattern").GetString() != "rm *"), Is.True);
        }

        var id = list![0].GetProperty("id").GetString();
        var deleted = await _client.DeleteAsync($"/api/v1/permissions/approvals/{id}");
        Assert.That(deleted.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));

        var afterDelete = await _client.GetFromJsonAsync<JsonElement[]>("/api/v1/permissions/approvals");
        Assert.That(afterDelete, Has.Length.EqualTo(1));

        var missing = await _client.DeleteAsync($"/api/v1/permissions/approvals/{id}");
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }
    private static string ApprovalDecisionPayload(
        string tool, string argPattern, string action, string resource,
        string workdir = "/repo") =>
        JsonSerializer.Serialize(new
        {
            callId = "call-1",
            tool,
            argPattern,
            approved = true,
            remember = false,
            rememberPersist = false,
            workdir,
            action,
            resource,
        });

    private async Task<ChatResponse> CreateChatAsync()
    {
        var created = await _client.PostAsJsonAsync(
            "/api/v1/chats/", new ChatUpsertRequest("Permissões", ["llama3"], []));
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        return (await created.Content.ReadFromJsonAsync<ChatResponse>())!;
    }

    private async Task SeedApprovalDecisionsAsync(
        string chatId, string runId, string userId, long firstAt, int count)
    {
        await using var db = CreateContext();
        db.ChatRuns.Add(new ChatRun
        {
            Id = runId,
            ChatId = chatId,
            UserId = userId,
            Model = "llama3",
            Status = ChatRunStatus.Completed,
            RequestJson = "{}",
            CreatedAt = firstAt,
        });
        for (var i = 0; i < count; i++)
        {
            db.ChatRunEvents.Add(new ChatRunEvent
            {
                RunId = runId,
                Seq = i + 1,
                Type = "approval_decision",
                PayloadJson = ApprovalDecisionPayload(
                    "file_write", "write:src/**", "edit", "file_write:write:src/**"),
                CreatedAt = firstAt + i,
            });
        }
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task PromptSuggestions_RequerAutenticacao()
    {
        UseToken(null);
        var response = await _client.GetAsync("/api/v1/permissions/prompt-suggestions");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task PromptSuggestions_NaoAutenticadoComQueryInvalida_RetornaUnauthorized()
    {
        UseToken(null);

        var response = await _client.GetAsync(
            "/api/v1/permissions/prompt-suggestions?days=0&limit=99");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task PromptSuggestions_AgrupaApenasDecisoesDoUsuarioAutenticado()
    {
        var user = await SignUpAsync("suggest@rules.local");
        var other = await SignUpAsync("other-suggest@rules.local");
        UseToken(user.Token);
        var chat = await CreateChatAsync();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await SeedApprovalDecisionsAsync(chat.Id, chat.Id + "-run", user.User.Id, now - 10, 3);
        await SeedApprovalDecisionsAsync(chat.Id, chat.Id + "-other-run", other.User.Id, now - 10, 4);
        await SeedApprovalDecisionsAsync(chat.Id, chat.Id + "-old-run", user.User.Id,
            now - (31L * 24 * 60 * 60), 4);

        var response = await _client.GetAsync("/api/v1/permissions/prompt-suggestions");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await response.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var suggestions = doc.RootElement.GetProperty("suggestions");
        var days = doc.RootElement.GetProperty("days").GetInt32();
        var inspected = doc.RootElement.GetProperty("inspectedDecisions").GetInt32();
        var count = suggestions.GetArrayLength();
        var approvalCount = suggestions[0].GetProperty("approvalCount").GetInt32();
        var resource = suggestions[0].GetProperty("resource").GetString();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(days, Is.EqualTo(30));
            Assert.That(inspected, Is.EqualTo(3));
            Assert.That(count, Is.EqualTo(1));
            Assert.That(approvalCount, Is.EqualTo(3));
            Assert.That(resource, Is.EqualTo("file_write:write:src/**"));
        }
    }

    [TestCase(0, 10)]
    [TestCase(91, 10)]
    [TestCase(30, 0)]
    [TestCase(30, 21)]
    public async Task PromptSuggestions_ValidaJanelaELimite(int days, int limit)
    {
        var user = await SignUpAsync($"validation-{days}-{limit}@rules.local");
        UseToken(user.Token);

        var response = await _client.GetAsync(
            $"/api/v1/permissions/prompt-suggestions?days={days}&limit={limit}");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

}
