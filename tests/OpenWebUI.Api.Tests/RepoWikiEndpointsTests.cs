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

/// <summary>Testes REST de leitura, sugestão, aprovação e autorização da wiki.</summary>
[TestFixture, IsolateEnvironment]
public class RepoWikiEndpointsTests
{
    private static readonly JsonSerializerOptions CachedJsonSerializerOptions = new(JsonSerializerDefaults.Web);
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;
    private string _adminToken = null!;
    private string _userToken = null!;
    private string _userId = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = TestInfra.NewDbPath("openwebui-repowiki");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", $"Data Source={_dbPath}");
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();

        var admin = await SignUpAsync("Admin", "admin@wiki.local", "senha123");
        _adminToken = admin.Token;
        UseToken(_adminToken);
        Assert.That((await _client.PostAsJsonAsync("/api/v1/auths/admin/config",
            AdminConfig.Default with { DefaultUserRole = "user" })).StatusCode,
            Is.EqualTo(HttpStatusCode.OK));
        var user = await SignUpAsync("User", "user@wiki.local", "senha123");
        _userToken = user.Token;
        _userId = user.User.Id;
        _client.DefaultRequestHeaders.Authorization = null;

        await using var db = NewDb();
        db.ConfigEntries.Add(new ConfigEntry
        {
            Key = $"u:{_userId}:workspace.repo",
            ValueJson = JsonSerializer.Serialize(
                new WorkspaceRepoBinding("owner/repo", "main", "repos/owner__repo", IsRepoVerified: true),
                CachedJsonSerializerOptions),
            UpdatedAt = 1,
        });
        await db.SaveChangesAsync();
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _client.Dispose();
        _factory.Dispose();
        TestInfra.DeleteDb(_dbPath);
    }

    private AppDbContext NewDb() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseSqlite($"Data Source={_dbPath}").Options);

    private async Task<AuthResponse> SignUpAsync(string name, string email, string password)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/auths/signup", new SignUpRequest(name, email, password));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private void UseToken(string token) =>
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

    [Test]
    public async Task FluxoRestrito_SugestaoAprovadaViraPaginaDoRepo()
    {
        UseToken(_userToken);
        var create = await _client.PostAsJsonAsync(
            "/api/v1/repo-wiki/owner/repo/suggestions",
            new RepoWikiSuggestionRequest(
                "architecture", "Architecture", "architecture", "Resumo",
                "Conteúdo", "validado", ["README.md"]));
        Assert.That(create.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var suggestion = await create.Content.ReadFromJsonAsync<RepoWikiSuggestionResponse>();

        var duplicate = await _client.PostAsJsonAsync(
            "/api/v1/repo-wiki/owner/repo/suggestions",
            new RepoWikiSuggestionRequest(
                "architecture", "Architecture", "architecture", "Resumo",
                "Outro", "duplicada", []));
        Assert.That(duplicate.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));

        UseToken(_adminToken);
        var pending = await _client.GetFromJsonAsync<RepoWikiSuggestionsResponse>(
            "/api/v1/admin/repo-wiki/suggestions?status=pending&repo=owner/repo");
        Assert.That(pending!.Suggestions.Select(s => s.Id), Does.Contain(suggestion!.Id));

        var approve = await _client.PostAsync(
            $"/api/v1/admin/repo-wiki/suggestions/{suggestion.Id}/approve", null);
        Assert.That(approve.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        UseToken(_userToken);
        var page = await _client.GetAsync("/api/v1/repo-wiki/owner/repo/pages/architecture");
        Assert.That(page.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var body = await page.Content.ReadFromJsonAsync<RepoWikiPageResponse>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(body!.Repo, Is.EqualTo("owner/repo"));
            Assert.That(body.Content, Is.EqualTo("Conteúdo"));
        }
    }

    [Test]
    public async Task RepoWikiConfig_DefaultLigado_AdminAtualizaEFetchReflete()
    {
        UseToken(_adminToken);
        var initial = await _client.GetFromJsonAsync<RepoWikiFeatureConfig>(
            "/api/v1/configs/repo_wiki");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(initial!.Enabled, Is.True);
            Assert.That(initial.DeepWikiEnabled, Is.True);
        }

        var update = await _client.PostAsJsonAsync(
            "/api/v1/configs/repo_wiki", new RepoWikiFeatureConfig(false, false));
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var updated = await update.Content.ReadFromJsonAsync<RepoWikiFeatureConfig>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated!.Enabled, Is.False);
            Assert.That(updated.DeepWikiEnabled, Is.False);
        }
        await _client.PostAsJsonAsync(
            "/api/v1/configs/repo_wiki", new RepoWikiFeatureConfig(true, true));
    }

    [Test]
    public async Task MasterDesligada_EndpointsDeWikiRetornamNotFound()
    {
        // SPEC-20261212-repo-wiki RF-015: master off não expõe consulta,
        // sugestão ou refresh da wiki interna.
        UseToken(_adminToken);
        await _client.PostAsJsonAsync(
            "/api/v1/configs/repo_wiki", new RepoWikiFeatureConfig(false, true));
        try
        {
            UseToken(_userToken);
            using (Assert.EnterMultipleScope())
            {
                Assert.That((await _client.GetAsync("/api/v1/repo-wiki/owner/repo/pages")).StatusCode,
                            Is.EqualTo(HttpStatusCode.NotFound));
                Assert.That((await _client.PostAsJsonAsync(
                        "/api/v1/repo-wiki/owner/repo/suggestions",
                        new RepoWikiSuggestionRequest("x", "x", null, null, "x", null, []))).StatusCode,
                    Is.EqualTo(HttpStatusCode.NotFound));
                Assert.That((await _client.PostAsync(
                        "/api/v1/repo-wiki/owner/repo/refresh", null)).StatusCode,
                    Is.EqualTo(HttpStatusCode.NotFound));
            }
        }
        finally
        {
            UseToken(_adminToken);
            await _client.PostAsJsonAsync(
                "/api/v1/configs/repo_wiki", new RepoWikiFeatureConfig(true, true));
        }
    }

    [Test]
    public async Task Refresh_EnfileiraEDeduplicaJanelaRecente()
    {
        UseToken(_userToken);
        var first = await _client.PostAsync("/api/v1/repo-wiki/owner/repo/refresh", null);
        Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var body = await first.Content.ReadFromJsonAsync<RepoWikiRefreshResponse>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(body!.Repo, Is.EqualTo("owner/repo"));
            Assert.That(body.Queued, Is.True);
        }

        var duplicate = await _client.PostAsync("/api/v1/repo-wiki/owner/repo/refresh", null);
        Assert.That(duplicate.StatusCode, Is.EqualTo((HttpStatusCode)429));
    }

    [Test]
    public async Task UsuarioSemBinding_NaoAcessaRepo()
    {
        UseToken(_userToken);
        var response = await _client.GetAsync("/api/v1/repo-wiki/other/repo/pages");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task RepoInvalido_RetornaBadRequestEmVezDeForbidden()
    {
        // SPEC-20261212-repo-wiki edge cases: slug malformado é erro de input
        // explícito; 403 fica reservado para repo válido sem acesso.
        UseToken(_userToken);
        var response = await _client.GetAsync("/api/v1/repo-wiki/owner%21/repo/pages");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(json.RootElement.GetProperty("detail").GetString(),
            Is.EqualTo("Repo inválido — use owner/repo."));
    }
}
