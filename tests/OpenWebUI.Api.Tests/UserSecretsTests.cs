using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261017-agent-secrets-env: store de secrets em 2 níveis com
/// override user→global, validação de nomes reservados, injeção de env e
/// scrub literal nos processos (shell/jobs/PTY).
/// </summary>
[TestFixture, IsolateEnvironment]
public class UserSecretsTests
{
    private static readonly string[] ExpectedServerScope = ["server"];
    private static readonly string[][] ForbiddenServerScopes = [["server"], ["server", "shell"]];
    private static readonly string[] ExpectedEvalScope = ["eval"];
    private static readonly string[] ExpectedTerminalScmScopes = ["terminal", "scm"];

    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;
    private AuthResponse _admin = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-secrets-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", $"Data Source={_dbPath}");
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();

        _admin = await SignUpAsync("ROOT", "root@sec.local");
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

    // ---------------- API user/admin + override ----------------

    [Test]
    public async Task Secrets_Crud_EOverrideUserGlobal()
    {
        var user = await SignUpAsync("SUSR", "susr@sec.local");

        // Admin define o global; usuário vê como source=global.
        UseToken(_admin.Token);
        var put = await _client.PutAsJsonAsync(
            "/api/v1/configs/secrets/SONAR_TOKEN", new SecretUpsertRequest("sqp_global"));
        Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await put.Content.ReadAsStringAsync());

        UseToken(user.Token);
        var list = await _client.GetFromJsonAsync<List<SecretEntryResponse>>("/api/v1/secrets");
        var entry = list!.Single(s => s.Name == "SONAR_TOKEN");
        Assert.That(entry.Source, Is.EqualTo("global"));

        // Override do usuário vence; remoção do override restaura o global.
        await _client.PutAsJsonAsync(
            "/api/v1/secrets/SONAR_TOKEN", new SecretUpsertRequest("sqp_user"));
        list = await _client.GetFromJsonAsync<List<SecretEntryResponse>>("/api/v1/secrets");
        Assert.That(list!.Single(s => s.Name == "SONAR_TOKEN").Source, Is.EqualTo("user"));

        await _client.DeleteAsync("/api/v1/secrets/SONAR_TOKEN");
        list = await _client.GetFromJsonAsync<List<SecretEntryResponse>>("/api/v1/secrets");
        Assert.That(list!.Single(s => s.Name == "SONAR_TOKEN").Source, Is.EqualTo("global"));

        // Valor nunca aparece na listagem.
        var raw = await (await _client.GetAsync("/api/v1/secrets")).Content.ReadAsStringAsync();
        Assert.That(raw, Does.Not.Contain("sqp_global").And.Not.Contain("sqp_user"));
    }


    [Test]
    public async Task Secrets_ScopesCrud_PreservaEmUpdateSemScopes()
    {
        var user = await SignUpAsync("SSCP", "sscp@sec.local");
        UseToken(user.Token);

        var put = await _client.PutAsJsonAsync(
            "/api/v1/secrets/EVAL_TOKEN",
            new SecretUpsertRequest("valor123", ["eval"]));
        Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await put.Content.ReadAsStringAsync());

        var list = await _client.GetFromJsonAsync<List<SecretEntryResponse>>("/api/v1/secrets");
        Assert.That(list!.Single(s => s.Name == "EVAL_TOKEN").Scopes,
            Is.EqualTo(ExpectedEvalScope));

        put = await _client.PutAsJsonAsync(
            "/api/v1/secrets/EVAL_TOKEN", new SecretUpsertRequest("valor456"));
        Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        list = await _client.GetFromJsonAsync<List<SecretEntryResponse>>("/api/v1/secrets");
        Assert.That(list!.Single(s => s.Name == "EVAL_TOKEN").Scopes,
            Is.EqualTo(ExpectedEvalScope), "client antigo sem scopes preserva o conjunto");

        var raw = await (await _client.GetAsync("/api/v1/secrets")).Content.ReadAsStringAsync();
        Assert.That(raw, Does.Not.Contain("valor123").And.Not.Contain("valor456"));
    }


    [Test]
    public async Task Secrets_AdminScopesCrud_NormalizaNaListagemGlobal()
    {
        UseToken(_admin.Token);
        var put = await _client.PutAsJsonAsync(
            "/api/v1/configs/secrets/ADMIN_SCOPED",
            new SecretUpsertRequest("valor123", [" SCM ", "terminal"]));
        Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await put.Content.ReadAsStringAsync());

        var list = await _client.GetFromJsonAsync<List<SecretEntryResponse>>(
            "/api/v1/configs/secrets");
        Assert.That(list!.Single(s => s.Name == "ADMIN_SCOPED").Scopes,
            Is.EqualTo(ExpectedTerminalScmScopes));

        await _client.DeleteAsync("/api/v1/configs/secrets/ADMIN_SCOPED");
    }

    [Test]
    public async Task Secrets_ScopesInvalidos_400SemGravar()
    {
        var user = await SignUpAsync("SSCI", "ssci@sec.local");
        UseToken(user.Token);

        foreach (var scopes in new[]
        {
            new[] { "host" }, new[] { "shell", "SHELL" }, Array.Empty<string>(),
            new[] { "shell", null! }, new[] { "   " },
        })
        {
            var resp = await _client.PutAsJsonAsync(
                "/api/v1/secrets/BAD_SCOPE",
                new SecretUpsertRequest("valor123", scopes));
            Assert.That(resp.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest),
                string.Join(',', scopes));
        }

        var list = await _client.GetFromJsonAsync<List<SecretEntryResponse>>("/api/v1/secrets");
        Assert.That(list!.Any(s => s.Name == "BAD_SCOPE"), Is.False);
    }

    [Test]
    public async Task Secrets_ServerScopeEhInterno_APIRejeitaMasListaMetadataSemValor()
    {
        var user = await SignUpAsync("SSRV", "ssrv@sec.local");
        UseToken(user.Token);

        foreach (var scopes in ForbiddenServerScopes)
        {
            var resp = await _client.PutAsJsonAsync(
                "/api/v1/secrets/USER_SERVER",
                new SecretUpsertRequest("user-controlled-server-secret", scopes));
            Assert.That(resp.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest),
                string.Join(',', scopes));
        }

        const string managed = "managed-server-secret-123";
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var secrets = scope.ServiceProvider.GetRequiredService<UserSecretsService>();
            Assert.That(await secrets.SetUserAsync(
                user.User.Id, "GATEWAY_BOT_MANAGED", managed,
                ["server"], CancellationToken.None), Is.Null);
        }

        var list = await _client.GetFromJsonAsync<List<SecretEntryResponse>>("/api/v1/secrets");
        var entry = list!.Single(s => s.Name == "GATEWAY_BOT_MANAGED");
        Assert.That(entry.Scopes, Is.EqualTo(ExpectedServerScope));
        var raw = await (await _client.GetAsync("/api/v1/secrets")).Content.ReadAsStringAsync();
        Assert.That(raw, Does.Not.Contain(managed));
    }

    [Test]
    public async Task Secrets_NomesReservados_EInvalidos_400()
    {
        var user = await SignUpAsync("SBAD", "sbad@sec.local");
        UseToken(user.Token);

        foreach (var name in new[] { "GITHUB_TOKEN", "GH_TOKEN", "GIT_ASKPASS",
                                     "PATH", "HOME", "LD_PRELOAD", "1BAD", "COM ESPACO" })
        {
            var resp = await _client.PutAsJsonAsync(
                $"/api/v1/secrets/{Uri.EscapeDataString(name)}",
                new SecretUpsertRequest("valor123"));
            Assert.That(resp.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest),
                $"{name} devia ser rejeitado");
        }
    }

    [Test]
    public async Task Secrets_IsolamentoEntreUsuarios()
    {
        var a = await SignUpAsync("SUSA", "susa@sec.local");
        var b = await SignUpAsync("SUSB", "susb@sec.local");

        UseToken(a.Token);
        await _client.PutAsJsonAsync(
            "/api/v1/secrets/MY_KEY", new SecretUpsertRequest("aaa12345"));

        UseToken(b.Token);
        var list = await _client.GetFromJsonAsync<List<SecretEntryResponse>>("/api/v1/secrets");
        Assert.That(list!.Any(s => s.Name == "MY_KEY"), Is.False,
            "secret de outro usuário não vaza na listagem");
    }

    [Test]
    public async Task Secrets_Global_ExigeAdmin()
    {
        var user = await SignUpAsync("SNAD", "snad@sec.local");
        UseToken(user.Token);

        var resp = await _client.PutAsJsonAsync(
            "/api/v1/configs/secrets/X", new SecretUpsertRequest("v1234"));
        Assert.That(resp.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        var del = await _client.DeleteAsync("/api/v1/configs/secrets/X");
        Assert.That(del.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    // ---------------- Hardening: reencrypt + auditoria ----------------

    [Test]
    public async Task Secrets_Reencrypt_ExigeAdminMigraLegadoEPreservaResolucao()
    {
        var user = await SignUpAsync("SRENC", "srenc@sec.local");
        const string legacy = "legado-reencrypt-123";
        const string current = "atual-reencrypt-456";
        var key = $"u:{user.User.Id}:secrets";

        await using (var seedScope = _factory.Services.CreateAsyncScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ConfigEntries.Add(new ConfigEntry
            {
                Key = key,
                ValueJson = "{\"LEGACY_REENC\":{\"value\":\"" + legacy + "\",\"createdAt\":1,\"updatedAt\":1}}",
                UpdatedAt = 1,
            });
            await db.SaveChangesAsync();
        }

        UseToken(user.Token);
        var forbidden = await _client.PostAsync("/api/v1/configs/secrets/reencrypt", null);
        Assert.That(forbidden.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

        UseToken(_admin.Token);
        var response = await _client.PostAsync("/api/v1/configs/secrets/reencrypt", null);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadAsStringAsync();
        using (var doc = JsonDocument.Parse(body))
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(doc.RootElement.GetProperty("migrated").GetInt32(),
                            Is.GreaterThanOrEqualTo(1));
                Assert.That(doc.RootElement.GetProperty("failed").GetInt32(), Is.Zero);
            }
        }

        UseToken(user.Token);
        var put = await _client.PutAsJsonAsync(
            "/api/v1/secrets/CURRENT_REENC", new SecretUpsertRequest(current));
        Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await put.Content.ReadAsStringAsync());

        string rawBefore;
        await using (var verifyScope = _factory.Services.CreateAsyncScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            rawBefore = await db.ConfigEntries.AsNoTracking()
                .Where(e => e.Key == key)
                .Select(e => e.ValueJson)
                .SingleAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(rawBefore, Does.Not.Contain(legacy));
                Assert.That(rawBefore, Does.Not.Contain(current));
            }
        }

        UseToken(_admin.Token);
        var second = await _client.PostAsync("/api/v1/configs/secrets/reencrypt", null);
        Assert.That(second.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await second.Content.ReadAsStringAsync());
        using (var doc = JsonDocument.Parse(await second.Content.ReadAsStringAsync()))
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(doc.RootElement.GetProperty("migrated").GetInt32(), Is.Zero);
                Assert.That(doc.RootElement.GetProperty("reencrypted").GetInt32(),
                    Is.GreaterThanOrEqualTo(2));
                Assert.That(doc.RootElement.GetProperty("failed").GetInt32(), Is.EqualTo(0));
            }
        }

        await using (var verifyScope = _factory.Services.CreateAsyncScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var rawAfter = await db.ConfigEntries.AsNoTracking()
                .Where(e => e.Key == key)
                .Select(e => e.ValueJson)
                .SingleAsync();
            Assert.That(rawAfter, Is.Not.EqualTo(rawBefore));

            var maintenanceEvents = await db.SecretAccessAudits.AsNoTracking()
                .Where(a => a.Action == "reencrypt" && a.Surface == "maintenance")
                .ToListAsync();
            Assert.That(maintenanceEvents, Is.Not.Empty);
            Assert.That(maintenanceEvents[0].Count, Is.GreaterThanOrEqualTo(1));

            var secrets = verifyScope.ServiceProvider.GetRequiredService<UserSecretsService>();
            var resolved = await secrets.ResolveValuesAsync(user.User.Id, CancellationToken.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(resolved["LEGACY_REENC"], Is.EqualTo(legacy));
                Assert.That(resolved["CURRENT_REENC"], Is.EqualTo(current));
            }
        }
    }

    [Test]
    public async Task Secrets_AuditEndpoints_RegistramInjecaoSemNomesOuValores()
    {
        var user = await SignUpAsync("SAUDT", "saudt@sec.local");
        const string plaintext = "audit-plaintext-123";

        UseToken(user.Token);
        var put = await _client.PutAsJsonAsync(
            "/api/v1/secrets/AUDIT_TOKEN", new SecretUpsertRequest(plaintext));
        Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await put.Content.ReadAsStringAsync());

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var envService = scope.ServiceProvider.GetRequiredService<AgentSecretsEnvService>();
            var env = await envService.BuildAsync(
                user.User.Id, UserSecretsService.ShellScope, CancellationToken.None);
            Assert.That(env.Vars["AUDIT_TOKEN"], Is.EqualTo(plaintext));
        }

        var own = await _client.GetAsync("/api/v1/secrets/audit");
        Assert.That(own.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await own.Content.ReadAsStringAsync());
        var ownBody = await own.Content.ReadAsStringAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ownBody, Does.Not.Contain(plaintext));
            Assert.That(ownBody, Does.Not.Contain("AUDIT_TOKEN"));
        }
        var ownItems = await own.Content.ReadFromJsonAsync<List<SecretAccessAuditResponse>>();
        var item = ownItems?.FirstOrDefault(e => e.Surface == UserSecretsService.ShellScope);
        Assert.That(item, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(item!.Id, Is.Not.Empty);
            Assert.That(item.UserId, Is.EqualTo(user.User.Id));
            Assert.That(item.Level, Is.EqualTo("merged"));
            Assert.That(item.Action, Is.EqualTo("inject"));
            Assert.That(item.Count, Is.GreaterThanOrEqualTo(1));
            Assert.That(item.CreatedAt, Is.GreaterThan(0));
        }

        var forbidden = await _client.GetAsync("/api/v1/configs/secrets/audit");
        Assert.That(forbidden.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

        UseToken(_admin.Token);
        var admin = await _client.GetAsync("/api/v1/configs/secrets/audit");
        Assert.That(admin.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await admin.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task Secrets_AuditEndpoints_ExpoeMetadataServerResolveSemValor()
    {
        var user = await SignUpAsync("SRVAUDT", "srvaudt@sec.local");
        const string plaintext = "server-audit-plaintext-123";
        const string secretRef = "HOOK_SIGN_AUDIT01";

        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var secrets = scope.ServiceProvider.GetRequiredService<UserSecretsService>();
            var error = await secrets.SetUserAsync(
                user.User.Id, secretRef, plaintext,
                [UserSecretsService.ServerScope], CancellationToken.None);
            Assert.That(error, Is.Null);
            var resolver = scope.ServiceProvider.GetRequiredService<ServerSecretResolver>();
            Assert.That(await resolver.ResolveAsync(
                ServerSecretConsumers.AutomationHook, user.User.Id, secretRef,
                CancellationToken.None), Is.EqualTo(plaintext));
        }

        UseToken(user.Token);
        var own = await _client.GetAsync("/api/v1/secrets/audit");
        Assert.That(own.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await own.Content.ReadAsStringAsync());
        var body = await own.Content.ReadAsStringAsync();
        Assert.That(body, Does.Not.Contain(plaintext));
        var items = await own.Content.ReadFromJsonAsync<List<SecretAccessAuditResponse>>();
        var audit = items?.FirstOrDefault(e => e.Action == "server-resolve");
        Assert.That(audit, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(audit!.Consumer, Is.EqualTo(ServerSecretConsumers.AutomationHook));
            Assert.That(audit.SecretRef, Is.EqualTo(secretRef));
            Assert.That(audit.Result, Is.EqualTo("resolved"));
        }
    }

    // ---------------- Env + scrub ----------------

    /// <summary>RF-005/007: env injetada no processo e literal mascarado na saída.</summary>
    [Test]
    public async Task Env_Injetada_EScrubNaSaida()
    {
        var dir = Path.Join(Path.GetTempPath(), $"owui-env-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var env = new Dictionary<string, string> { ["SONAR_TOKEN"] = "sqp_secreto" };
            var outcome = await ChatProcessRunner.RunAsync(
                "echo tok=$SONAR_TOKEN", dir, TimeSpan.FromSeconds(10),
                new ChatProcessRunner.RunOptions(Env: env, SecretsToScrub: env.Values.ToList()));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(outcome.ExitCode, Is.Zero);
                Assert.That(outcome.Output, Does.Contain($"tok={SecretScrubber.Redacted}"));
            }

            Assert.That(outcome.Output, Does.Not.Contain("sqp_secreto"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>RF-005: PAT resolve → vars gerenciadas + askpass; scrub cobre o PAT.</summary>
    [Test]
    public async Task Env_PatGithub_ViraManagedVars()
    {
        var user = await SignUpAsync("SGH", "sgh@sec.local");
        await using var scope = _factory.Services.CreateAsyncScope();
        var config = scope.ServiceProvider.GetRequiredService<ConfigService>();
        await config.SetAsync($"u:{user.User.Id}:github.token",
            "ghp_teste0123456789abcdef0123456789abcdef", CancellationToken.None);

        var envService = scope.ServiceProvider.GetRequiredService<AgentSecretsEnvService>();
        var env = await envService.BuildAsync(user.User.Id, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(env.Vars["GITHUB_TOKEN"], Does.StartWith("ghp_teste"));
            Assert.That(env.Vars["GH_TOKEN"], Is.EqualTo(env.Vars["GITHUB_TOKEN"]));
            Assert.That(env.Vars["GIT_TERMINAL_PROMPT"], Is.EqualTo("0"));
            Assert.That(env.Vars["GIT_ASKPASS"], Does.EndWith("git-askpass.sh"));
            Assert.That(env.SecretsToScrub, Does.Contain(env.Vars["GITHUB_TOKEN"]));
        }

        // O script existe, é executável e NÃO contém o token literal.
        var script = File.ReadAllText(env.Vars["GIT_ASKPASS"]);
        Assert.That(script, Does.Contain("GITHUB_TOKEN"));
        Assert.That(script, Does.Not.Contain("ghp_teste"));
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(env.Vars["GIT_ASKPASS"]);
            Assert.That(mode.HasFlag(UnixFileMode.UserExecute), Is.True);
        }

        // Secret de nome reservado não pode existir — managed vence por construção.
        await config.SetAsync($"u:{user.User.Id}:github.token", (string?)null,
            CancellationToken.None);
        var envSemPat = await envService.BuildAsync(user.User.Id, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(envSemPat.Vars.ContainsKey("GITHUB_TOKEN"), Is.False);
            Assert.That(File.Exists(env.Vars["GIT_ASKPASS"]), Is.False,
                "PAT removido → askpass limpo");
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
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
}
