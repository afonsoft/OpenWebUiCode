using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.ChatTools;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// E2E da API de lifecycle hooks (SPEC-20261217-hook-trust): status de trust,
/// approve/revoke por hash, auto-trust do PUT admin e gate admin do dry-run.
/// </summary>
[TestFixture, IsolateEnvironment]
[NonParallelizable]
public class HookEndpointsTests
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = string.Empty;
    private string _dataRoot = string.Empty;
    private string _homeRoot = string.Empty;
    private Func<string> _previousHomeResolver = null!;
    private AuthResponse _admin = null!;
    private AuthResponse _user = null!;
    private static readonly string[] value = new[] { "not-a-hash" };

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-hooks-e2e-{Guid.NewGuid():N}.db");
        _dataRoot = Path.Join(Path.GetTempPath(), $"openwebui-hooks-data-{Guid.NewGuid():N}");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", $"Data Source={_dbPath}");
        Environment.SetEnvironmentVariable("DATA_ROOT", _dataRoot);
        _homeRoot = Path.Join(Path.GetTempPath(), $"openwebui-hooks-home-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_homeRoot);
        _previousHomeResolver = LifecycleHookService.HomeResolver;
        LifecycleHookService.HomeResolver = () => _homeRoot;
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();

        _admin = await SignUpAsync("Admin Hooks", "admin@hooks.local");
        UseToken(_admin.Token);
        var config = AdminConfig.Default with { DefaultUserRole = "user" };
        var updated = await _client.PostAsJsonAsync("/api/v1/auths/admin/config", config);
        Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await updated.Content.ReadAsStringAsync());
        _user = await SignUpAsync("User Hooks", "user@hooks.local");
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        LifecycleHookService.HomeResolver = _previousHomeResolver;
        TestInfra.DeleteDb(_dbPath);
        if (Directory.Exists(_homeRoot))
        {
            Directory.Delete(_homeRoot, recursive: true);
        }
        if (Directory.Exists(_dataRoot))
        {
            Directory.Delete(_dataRoot, recursive: true);
        }
    }

    private async Task<AuthResponse> SignUpAsync(string name, string email)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/auths/signup", new { name, email, password = "senha123" });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private void UseToken(string? token) =>
        _client.DefaultRequestHeaders.Authorization =
            token is null ? null : new AuthenticationHeaderValue("Bearer", token);

    private async Task<string> CreateChatAsync()
    {
        List<ChatMessageModel> msgs = [new("m1", "user", "oi", null, 1)];
        var created = await _client.PostAsJsonAsync(
            "/api/v1/chats/", new ChatUpsertRequest("hooks", [], msgs));
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<ChatResponse>())!.Id;
    }

    private static async Task WriteHook(string workdir, string command)
    {
        var dir = Path.Combine(workdir, ".openwebui");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "hooks.json"),
            "{\"hooks\":{\"PreToolUse\":[{\"matcher\":\"shell_.*\",\"hooks\":[{\"type\":\"command\",\"command\":"
            + JsonSerializer.Serialize(command)
            + ",\"timeout\":30}]}]}}");
    }

    private static async Task<JsonElement[]> GetHooksAsync(HttpClient client, string chatId)
    {
        var response = await client.GetAsync(
            $"/api/v1/workspace/repo/hooks?chatId={Uri.EscapeDataString(chatId)}");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await response.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToArray();
    }

    [Test]
    public async Task TrustEndpoint_AprovaERevogaHashDoHookResolvido()
    {
        UseToken(_user.Token);
        var chatId = await CreateChatAsync();
        var workdir = Path.Combine(_dataRoot, "workspaces", _user.User.Id, "scratch", chatId);
        await WriteHook(workdir, "echo trusted");

        var hooks = await GetHooksAsync(_client, chatId);
        Assert.That(hooks, Has.Length.EqualTo(1));
        var hook = hooks[0];
        var hash = hook.GetProperty("trustHash").GetString()!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(hash, Has.Length.EqualTo(64));
            Assert.That(hook.GetProperty("trusted").GetBoolean(), Is.False);
            Assert.That(hook.GetProperty("trustScope").GetString(),
                Does.StartWith("path:"));
            Assert.That(hook.GetProperty("userConfig").GetBoolean(), Is.False);
        }

        var approved = await _client.PostAsJsonAsync(
            $"/api/v1/workspace/repo/hooks/trust?chatId={Uri.EscapeDataString(chatId)}",
            new { hashes = new[] { hash } });
        Assert.That(approved.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await approved.Content.ReadAsStringAsync());
        hooks = await GetHooksAsync(_client, chatId);
        Assert.That(hooks[0].GetProperty("trusted").GetBoolean(), Is.True);

        var revoked = await _client.DeleteAsync(
            $"/api/v1/workspace/repo/hooks/trust/{hash.ToUpperInvariant()}?chatId={Uri.EscapeDataString(chatId)}");
        Assert.That(revoked.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await revoked.Content.ReadAsStringAsync());
        hooks = await GetHooksAsync(_client, chatId);
        Assert.That(hooks[0].GetProperty("trusted").GetBoolean(), Is.False);
    }

    [Test]
    public async Task HooksGet_OcultaHooksDaContaServidorParaNaoAdmin()
    {
        var configDir = Path.Combine(_homeRoot, ".config", "openwebui");
        var file = Path.Combine(configDir, "hooks.json");
        Directory.CreateDirectory(configDir);
        await File.WriteAllTextAsync(file, """
            {"hooks":{"PreToolUse":[{"matcher":"shell_.*","hooks":[
              {"type":"command","command":"echo operator-only","timeout":30}]}]}}
            """);
        try
        {
            UseToken(_user.Token);
            var userChat = await CreateChatAsync();
            var workdir = Path.Combine(_dataRoot, "workspaces", _user.User.Id, "scratch", userChat);
            await WriteHook(workdir, "echo workspace-visible");

            var userHooks = await GetHooksAsync(_client, userChat);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(userHooks.Any(h =>
                    h.GetProperty("command").GetString() == "echo workspace-visible"), Is.True);
                Assert.That(userHooks.Any(h =>
                    h.GetProperty("command").GetString() == "echo operator-only"), Is.False);
                Assert.That(userHooks.Any(h =>
                    h.GetProperty("userConfig").GetBoolean()), Is.False);
            }

            UseToken(_admin.Token);
            var adminChat = await CreateChatAsync();
            var adminHooks = await GetHooksAsync(_client, adminChat);
            Assert.That(adminHooks.Any(h =>
                h.GetProperty("command").GetString() == "echo operator-only"), Is.True);
        }
        finally
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    [Test]
    public async Task HooksGet_SymlinkParaConfigServidor_NaoExpoeConteudo()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("symlink requer privilégio no Windows");
        }
        var configDir = Path.Combine(_homeRoot, ".config", "openwebui");
        var file = Path.Combine(configDir, "hooks.json");
        Directory.CreateDirectory(configDir);
        await File.WriteAllTextAsync(file, """
            {"hooks":{"PreToolUse":[{"matcher":"shell_.*","hooks":[
              {"type":"command","command":"echo operator-only","timeout":30}]}]}}
            """);
        try
        {
            UseToken(_user.Token);
            var chatId = await CreateChatAsync();
            var workdir = Path.Combine(_dataRoot, "workspaces", _user.User.Id, "scratch", chatId);
            var hookDir = Path.Combine(workdir, ".openwebui");
            Directory.CreateDirectory(hookDir);
            File.CreateSymbolicLink(Path.Combine(hookDir, "hooks.json"), file);

            var hooks = await GetHooksAsync(_client, chatId);

            Assert.That(hooks.Any(h =>
                h.GetProperty("command").GetString() == "echo operator-only"), Is.False);
        }
        finally
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    [Test]
    public async Task TrustEndpoint_HashInvalidoOuDesconhecido_FalhaSemAlterar()
    {
        UseToken(_user.Token);
        var chatId = await CreateChatAsync();
        var workdir = Path.Combine(_dataRoot, "workspaces", _user.User.Id, "scratch", chatId);
        await WriteHook(workdir, "echo known");

        var invalid = await _client.PostAsJsonAsync(
            $"/api/v1/workspace/repo/hooks/trust?chatId={Uri.EscapeDataString(chatId)}",
            new { hashes = value });
        Assert.That(invalid.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var unknown = new string('a', 64);
        var missing = await _client.PostAsJsonAsync(
            $"/api/v1/workspace/repo/hooks/trust?chatId={Uri.EscapeDataString(chatId)}",
            new { hashes = new[] { unknown } });
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task TrustEndpoint_RevogaGrantMesmoDepoisDoHookSumir()
    {
        UseToken(_user.Token);
        var chatId = await CreateChatAsync();
        var workdir = Path.Combine(_dataRoot, "workspaces", _user.User.Id, "scratch", chatId);
        await WriteHook(workdir, "echo removable");
        var hooks = await GetHooksAsync(_client, chatId);
        var hash = hooks[0].GetProperty("trustHash").GetString()!;
        var approved = await _client.PostAsJsonAsync(
            $"/api/v1/workspace/repo/hooks/trust?chatId={Uri.EscapeDataString(chatId)}",
            new { hashes = new[] { hash } });
        Assert.That(approved.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        File.Delete(Path.Combine(workdir, ".openwebui", "hooks.json"));
        var revoked = await _client.DeleteAsync(
            $"/api/v1/workspace/repo/hooks/trust/{hash}?chatId={Uri.EscapeDataString(chatId)}");
        Assert.That(revoked.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await revoked.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task PutHooks_Admin_AutoAprovaHooksGravados()
    {
        UseToken(_admin.Token);
        var chatId = await CreateChatAsync();
        var body = """
            {"hooks":{"PreToolUse":[{"matcher":"shell_.*","hooks":[
              {"type":"command","command":"echo admin","timeout":30}]}]}}
            """;

        var put = await _client.PutAsJsonAsync(
            $"/api/v1/workspace/repo/hooks?chatId={Uri.EscapeDataString(chatId)}",
            JsonDocument.Parse(body).RootElement);
        Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await put.Content.ReadAsStringAsync());

        var hooks = await GetHooksAsync(_client, chatId);
        Assert.That(hooks, Has.Length.EqualTo(1));
        Assert.That(hooks[0].GetProperty("trusted").GetBoolean(), Is.True);
    }

    [Test]
    public async Task TrustEndpoint_PayloadsInvalidos_Retornam400()
    {
        UseToken(_user.Token);
        var chatId = await CreateChatAsync();
        var url = $"/api/v1/workspace/repo/hooks/trust?chatId={Uri.EscapeDataString(chatId)}";

        object[] nonStringHashes = [1];
        var missing = await _client.PostAsJsonAsync(url, new { });
        var nonString = await _client.PostAsJsonAsync(url, new { hashes = nonStringHashes });
        var invalidDelete = await _client.DeleteAsync(
            $"/api/v1/workspace/repo/hooks/trust/not-a-hash?chatId={Uri.EscapeDataString(chatId)}");
        var missingDelete = await _client.DeleteAsync(
            $"/api/v1/workspace/repo/hooks/trust/{new string('b', 64)}?chatId={Uri.EscapeDataString(chatId)}");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(nonString.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(invalidDelete.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(missingDelete.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        }
    }

    [Test]
    public async Task PutHooks_UsuarioComum_Recebe403()
    {
        UseToken(_user.Token);
        var chatId = await CreateChatAsync();
        var response = await _client.PutAsJsonAsync(
            $"/api/v1/workspace/repo/hooks?chatId={Uri.EscapeDataString(chatId)}",
            new { hooks = new { } });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task TestHook_UsuarioComum_Recebe403()
    {
        UseToken(_user.Token);
        var response = await _client.PostAsJsonAsync(
            "/api/v1/workspace/repo/hooks/test",
            new { command = "echo nope", payload = new { } });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }
}
