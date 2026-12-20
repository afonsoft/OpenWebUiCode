using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Pipeline automatizado de PR review (SPEC-20261220-automated-pr-review):
/// configuração explícita, parsing seguro de pull_request, execução read-only,
/// artifacts versionados e publicação idempotente.
/// </summary>
[TestFixture, IsolateEnvironment]
public class AutomationHookPrReviewTests
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(),
            $"openwebui-prreview-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default",
            $"Data Source={_dbPath}");
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();
        var admin = await SignUpAsync("Admin", "admin@prreview.local");
        UseToken(admin.Token);
        var updated = await _client.PostAsJsonAsync(
            "/api/v1/auths/admin/config", AdminConfig.Default with { DefaultUserRole = "user" });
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

    /// <summary>Covers RF-001: pipeline pr-review válido persiste metadados explícitos.</summary>
    [Test]
    public async Task PrReview_Create_Valido_PersistePipelineModeloELabels()
    {
        var auth = await SignUpAsync("R", $"r-{Guid.NewGuid():N}@prreview.local");
        UseToken(auth.Token);

        var created = await _client.PostAsJsonAsync("/api/v1/hooks",
            new AutomationHookCreateRequest(
                "pr review", ChatId: null, Secret: "segredo", Provider: "github",
                RepoSlug: "owner/repo", Pipeline: "pr-review",
                ModelId: "openai:gpt-test", Labels: ["ready-for-review"]));

        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await created.Content.ReadAsStringAsync());
        var hook = await created.Content.ReadFromJsonAsync<AutomationHookResponse>();
        Assert.Multiple(() =>
        {
            Assert.That(hook?.Pipeline, Is.EqualTo("pr-review"));
            Assert.That(hook?.ModelId, Is.EqualTo("openai:gpt-test"));
            Assert.That(hook?.Labels, Is.EqualTo(new[] { "ready-for-review" }));
        });
    }


    /// <summary>Covers RF-001: configurações inválidas falham com 400 e não persistem hook.</summary>
    [Test]
    public async Task PrReview_Create_Invalido_Retorna400SemPersistir()
    {
        var auth = await SignUpAsync("I", $"i-{Guid.NewGuid():N}@prreview.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync("chat existente", ["llama3"]);

        AutomationHookCreateRequest Valid() => new(
            "pr review", ChatId: null, Secret: "segredo", Provider: "github",
            RepoSlug: "owner/repo", Pipeline: "pr-review",
            ModelId: "openai:gpt-test");
        AutomationHookCreateRequest[] invalidos =
        [
            Valid() with { Pipeline = "outra" },
            Valid() with { Secret = null },
            Valid() with { Provider = "generic" },
            Valid() with { RepoSlug = "repo-sem-owner" },
            Valid() with { ModelId = null },
            Valid() with { ChatId = chat.Id },
            Valid() with { Events = ["push"] },
            Valid() with { PromptTemplate = "{{pull_request.title}}" },
            Valid() with { PersonaId = "persona" },
            Valid() with { AgentMode = "build" },
            Valid() with { Labels = [""] },
        ];

        foreach (var request in invalidos)
        {
            var response = await _client.PostAsJsonAsync("/api/v1/hooks", request);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest),
                $"{request}: {await response.Content.ReadAsStringAsync()}");
        }

        var hooks = await _client.GetFromJsonAsync<List<AutomationHookResponse>>("/api/v1/hooks");
        Assert.That(hooks!.Count(h => h.Pipeline == "pr-review"), Is.EqualTo(0));
    }

    private async Task<AuthResponse> SignUpAsync(string name, string email)
    {
        var resp = await _client.PostAsJsonAsync("/api/v1/auths/signup",
            new SignUpRequest(name, email, "senha123"));
        Assert.That(resp.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<AuthResponse>())!;
    }


    private async Task<ChatResponse> CriarChatAsync(string title, string[] models)
    {
        var resp = await _client.PostAsJsonAsync("/api/v1/chats/",
            new ChatUpsertRequest(title, models, []));
        Assert.That(resp.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<ChatResponse>())!;
    }

    private void UseToken(string token) =>
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", token);
}
