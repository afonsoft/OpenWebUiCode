using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Testes HTTP dos endpoints do comando <c>/loop</c>: autenticação,
/// ownership do chat, fallback de modelo do chat e roundtrip create/list.
/// </summary>
[TestFixture, IsolateEnvironment]
[NonParallelizable]
public class LoopEndpointsTests
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;
    private int _userSeq;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = TestInfra.NewDbPath("openwebui-loopendpoints");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", $"Data Source={_dbPath}");
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();

        var admin = await SignUpAsync("Admin");
        UseToken(admin.Token);
        var configResponse = await _client.PostAsJsonAsync("/api/v1/auths/admin/config",
            AdminConfig.Default with { DefaultUserRole = "user" });
        Assert.That(configResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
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

    private async Task<AuthResponse> SignUpAsync(string prefix)
    {
        var seq = Interlocked.Increment(ref _userSeq);
        var response = await _client.PostAsJsonAsync("/api/v1/auths/signup",
            new SignUpRequest($"{prefix}{seq}", $"{prefix.ToLowerInvariant()}{seq}@loop.local", "senha123"));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private void UseToken(string token) =>
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

    private async Task<(AuthResponse User, ChatResponse Chat)> CreateUserAndChatAsync(
        string prefix, string[]? models = null)
    {
        var user = await SignUpAsync(prefix);
        UseToken(user.Token);
        var response = await _client.PostAsJsonAsync("/api/v1/chats",
            new ChatUpsertRequest("chat loop", models ?? ["fake:1"], []));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        return (user, (await response.Content.ReadFromJsonAsync<ChatResponse>())!);
    }

    [Test]
    public async Task LoopEndpoints_SemAutenticacao_RetornamUnauthorized()
    {
        _client.DefaultRequestHeaders.Authorization = null;

        var post = await _client.PostAsJsonAsync("/api/v1/chats/c1/loop",
            new LoopHandleRequest("list", "fake:1"));
        var get = await _client.GetAsync("/api/v1/chats/c1/loops");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(post.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(get.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        }
    }

    [Test]
    public async Task LoopEndpoints_ChatInexistente_RetornamNotFound()
    {
        var user = await SignUpAsync("NoChat");
        UseToken(user.Token);

        var post = await _client.PostAsJsonAsync("/api/v1/chats/inexistente/loop",
            new LoopHandleRequest("list", "fake:1"));
        var get = await _client.GetAsync("/api/v1/chats/inexistente/loops");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(post.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(get.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        }
    }

    [Test]
    public async Task PostLoop_SemModeloNaRequisicaoUsaModeloDoChat_EGetLoopsLista()
    {
        var (_, chat) = await CreateUserAndChatAsync("LoopUser");

        var created = await _client.PostAsJsonAsync($"/api/v1/chats/{chat.Id}/loop",
            new LoopHandleRequest("5m verificar deploy"));
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var outcome = await created.Content.ReadFromJsonAsync<LoopHandleResponse>();
        Assert.That(outcome, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome!.Kind, Is.EqualTo("created"));
            Assert.That(outcome.IntervalMinutes, Is.EqualTo(5));
            Assert.That(outcome.LoopId, Is.Not.Null.And.Not.Empty);
        }

        var list = await _client.GetAsync($"/api/v1/chats/{chat.Id}/loops");
        Assert.That(list.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var loops = await list.Content.ReadFromJsonAsync<List<LoopItemResponse>>();
        Assert.That(loops, Is.Not.Null.And.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(loops![0].Id, Is.EqualTo(outcome.LoopId));
            Assert.That(loops[0].ShortId, Has.Length.EqualTo(8));
            Assert.That(loops[0].IntervalMinutes, Is.EqualTo(5));
            Assert.That(loops[0].Iterations, Is.Zero);
            Assert.That(loops[0].Enabled, Is.True);
        }
    }

    [Test]
    public async Task PostLoop_SemModeloDisponivel_RetornaBadRequest()
    {
        var (_, chat) = await CreateUserAndChatAsync("NoModel", []);

        var response = await _client.PostAsJsonAsync($"/api/v1/chats/{chat.Id}/loop",
            new LoopHandleRequest("5m verificar deploy"));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task PostLoop_ComModeloExplicito_NaoDependeDoModeloDoChat()
    {
        var (_, chat) = await CreateUserAndChatAsync("ExplicitModel", []);

        var response = await _client.PostAsJsonAsync($"/api/v1/chats/{chat.Id}/loop",
            new LoopHandleRequest("5m verificar deploy", "fake:explicit"));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var outcome = await response.Content.ReadFromJsonAsync<LoopHandleResponse>();
        Assert.That(outcome?.Kind, Is.EqualTo("created"));
    }

    [Test]
    public async Task PostLoopList_RetornaLoopsNoPayload_EGetLoopsTruncaPromptLongo()
    {
        var (_, chat) = await CreateUserAndChatAsync("ListPayload");
        var longPrompt = new string('x', 80);
        var created = await _client.PostAsJsonAsync($"/api/v1/chats/{chat.Id}/loop",
            new LoopHandleRequest($"5m {longPrompt}"));
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var listedResponse = await _client.PostAsJsonAsync($"/api/v1/chats/{chat.Id}/loop",
            new LoopHandleRequest("list"));
        Assert.That(listedResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var listed = await listedResponse.Content.ReadFromJsonAsync<LoopHandleResponse>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(listed?.Kind, Is.EqualTo("listed"));
            Assert.That(listed?.Loops, Is.Not.Null.And.Count.EqualTo(1));
        }

        var get = await _client.GetAsync($"/api/v1/chats/{chat.Id}/loops");
        var loops = await get.Content.ReadFromJsonAsync<List<LoopItemResponse>>();
        Assert.That(loops, Is.Not.Null.And.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(loops![0].Prompt, Has.Length.EqualTo(61));
            Assert.That(loops[0].Prompt, Does.EndWith("…"));
        }
    }
}
