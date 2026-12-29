using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Tools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>Testes do loop de revisão de artifacts (SPEC-20261128-artifact-review-loop).</summary>
[TestFixture, IsolateEnvironment]
public class RunArtifactTests
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = TestInfra.NewDbPath("openwebui-artifacts");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", $"Data Source={_dbPath}");
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();
        var admin = await SignUpAsync("ArtifactAdmin", "artifact-admin@test.local", "senha123");
        UseToken(admin.Token);
        var config = AdminConfig.Default with { DefaultUserRole = "user" };
        var updated = await _client.PostAsJsonAsync("/api/v1/auths/admin/config", config);
        Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _client.Dispose();
        _factory.Dispose();
        TestInfra.DeleteDb(_dbPath);
    }

    private async Task<AuthResponse> SignUpAsync(string name, string email, string password)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/auths/signup", new SignUpRequest(name, email, password));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private void UseToken(string token) =>
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

    private async Task<ChatResponse> CriarChatAsync()
    {
        var created = await _client.PostAsJsonAsync(
            "/api/v1/chats/", new ChatUpsertRequest("Artifacts", [], [
                new ChatMessageModel("m1", "user", "oi", null, 1),
            ]));
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        return (await created.Content.ReadFromJsonAsync<ChatResponse>())!;
    }

    private async Task<(RunArtifact Artifact, string RunId)> CriarArtifactAsync(
        string userId, string chatId, string content = "# Plano\n\nPasso 1", bool runAlive = true)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var run = new ChatRun
        {
            ChatId = chatId,
            UserId = userId,
            Model = "mock",
            Status = runAlive ? ChatRunStatus.Running : ChatRunStatus.Completed,
            RequestJson = "{}",
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        db.ChatRuns.Add(run);
        await db.SaveChangesAsync();
        var service = new RunArtifactService(db);
        var artifact = await service.UpsertAsync(
            userId, chatId, run.Id, $"plan:{chatId}", "plan", "Plano de teste",
            content, "plans/teste.md", "resumo", new { test = true }, CancellationToken.None);
        return (artifact, run.Id);
    }

    [Test]
    public async Task Endpoints_SemToken_Retornam401()
    {
        _client.DefaultRequestHeaders.Authorization = null;

        using (Assert.EnterMultipleScope())
        {
            Assert.That((await _client.GetAsync("/api/v1/chats/x/artifacts")).StatusCode,
                Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That((await _client.GetAsync("/api/v1/artifacts/x")).StatusCode,
                Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That((await _client.PostAsJsonAsync("/api/v1/artifacts/x/comments", new { content = "oi" })).StatusCode,
                Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That((await _client.PostAsJsonAsync("/api/v1/artifacts/x/status", new { status = "approved" })).StatusCode,
                Is.EqualTo(HttpStatusCode.Unauthorized));
        }
    }

    [Test]
    public async Task Versionamento_SubstituiSemApagarHistorico_EListaSoVersaoAtiva()
    {
        var auth = await SignUpAsync("ArtifactVersion", "artifact-version@test.local", "senha123");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();
        var (artifact, _) = await CriarArtifactAsync(auth.User.Id, chat.Id);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var service = new RunArtifactService(db);
            await service.UpsertAsync(auth.User.Id, chat.Id, artifact.RunId,
                artifact.ArtifactKey, "plan", "Plano v2", "# v2", null, "resumo v2",
                null, CancellationToken.None);
        }

        var list = await _client.GetFromJsonAsync<List<JsonElement>>(
            $"/api/v1/chats/{chat.Id}/artifacts?runId={artifact.RunId}");
        Assert.That(list, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(list![0].GetProperty("version").GetInt32(), Is.EqualTo(2));
            Assert.That(list[0].GetProperty("title").GetString(), Is.EqualTo("Plano v2"));
        }

        using var verify = _factory.Services.CreateScope();
        var total = await verify.ServiceProvider.GetRequiredService<AppDbContext>()
            .RunArtifacts.CountAsync(a => a.ChatId == chat.Id);
        var superseded = await verify.ServiceProvider.GetRequiredService<AppDbContext>()
            .RunArtifacts.CountAsync(a => a.ChatId == chat.Id
                && a.Status == RunArtifactStatus.Superseded);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(total, Is.EqualTo(2), "histórico não pode ser apagado");
            Assert.That(superseded, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Detalhe_SanitizaHtmlETruncaConteudoGrande()
    {
        var auth = await SignUpAsync("ArtifactSanitize", "artifact-sanitize@test.local", "senha123");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();
        var malicious = "<script>alert(1)</script># Título\n[click](javascript:alert(1))\n"
            + new string('x', RunArtifactService.MaxEndpointContentChars + 100);
        var (artifact, _) = await CriarArtifactAsync(auth.User.Id, chat.Id, malicious);

        var detail = await _client.GetFromJsonAsync<JsonElement>($"/api/v1/artifacts/{artifact.Id}");
        var content = detail.GetProperty("content").GetString()!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(detail.GetProperty("contentTruncated").GetBoolean(), Is.True);
            Assert.That(content, Does.Not.Contain("<script"));
            Assert.That(content, Does.Contain("blocked:alert"));
            Assert.That(content, Has.Length.LessThan(RunArtifactService.MaxInlineContentChars));
        }
    }

    [Test]
    public async Task Review_AprovaComComentario_EEnfileiraFeedbackNaRunAtiva()
    {
        var auth = await SignUpAsync("ArtifactReview", "artifact-review@test.local", "senha123");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();
        var (artifact, runId) = await CriarArtifactAsync(auth.User.Id, chat.Id, runAlive: true);

        var invalid = await _client.PostAsJsonAsync(
            $"/api/v1/artifacts/{artifact.Id}/status", new { status = "reject" });
        Assert.That(invalid.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var approved = await _client.PostAsJsonAsync(
            $"/api/v1/artifacts/{artifact.Id}/status",
            new { status = "approved", comment = "Aprovado com ajuste" });
        Assert.That(approved.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.RunArtifacts.SingleAsync(a => a.Id == artifact.Id);
        var steer = await db.ChatRunSteers.SingleAsync(s => s.RunId == runId);
        var comment = await db.RunArtifactComments.SingleAsync(c => c.ArtifactId == artifact.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stored.Status, Is.EqualTo(RunArtifactStatus.Approved));
            Assert.That(stored.ReviewedByUserId, Is.EqualTo(auth.User.Id));
            Assert.That(steer.Content, Does.Contain("artifact_feedback"));
            Assert.That(steer.Content, Does.Contain("Aprovado com ajuste"));
            Assert.That(steer.Status, Is.EqualTo("pending"));
            Assert.That(comment.Status, Is.EqualTo(RunArtifactStatus.Approved));
        }
    }

    [Test]
    public async Task Review_RunFinalizada_NaoEnfileiraSteerMasGuardaHistorico()
    {
        var auth = await SignUpAsync("ArtifactTerminal", "artifact-terminal@test.local", "senha123");
        UseToken(auth.Token);
        var chat = await CriarChatAsync();
        var (artifact, runId) = await CriarArtifactAsync(auth.User.Id, chat.Id, runAlive: false);

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/artifacts/{artifact.Id}/status",
            new { status = "rejected", comment = "Refazer" });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await db.ChatRunSteers.CountAsync(s => s.RunId == runId), Is.Zero);
            Assert.That(await db.RunArtifactComments.CountAsync(c => c.ArtifactId == artifact.Id), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task EscopoPorDono_OutroUsuarioRecebe404()
    {
        var owner = await SignUpAsync("ArtifactOwner", "artifact-owner@test.local", "senha123");
        UseToken(owner.Token);
        var chat = await CriarChatAsync();
        var (artifact, _) = await CriarArtifactAsync(owner.User.Id, chat.Id);

        var intruder = await SignUpAsync("ArtifactIntruder", "artifact-intruder@test.local", "senha123");
        UseToken(intruder.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((await _client.GetAsync($"/api/v1/artifacts/{artifact.Id}")).StatusCode,
                Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That((await _client.GetAsync($"/api/v1/chats/{chat.Id}/artifacts")).StatusCode,
                Is.EqualTo(HttpStatusCode.NotFound));
        }
    }

    [Test]
    public async Task WritePlan_ComArtifactService_CriaVersaoDePlano()
    {
        var dbPath = TestInfra.NewDbPath("openwebui-writeplan-artifact");
        var workspace = Path.Join(Path.GetTempPath(), $"owui-plan-artifact-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite($"Data Source={dbPath}").Options;
            await using var db = new AppDbContext(options);
            await db.Database.MigrateAsync();
            db.Users.Add(new User { Id = "u1", Name = "u", Email = "u@test.local", PasswordHash = "x", Role = "user", CreatedAt = 1, UpdatedAt = 1 });
            db.Chats.Add(new Chat { Id = "c1", UserId = "u1", Title = "t", CreatedAt = 1, UpdatedAt = 1 });
            await db.SaveChangesAsync();
            var tool = new WritePlanBuiltinTool(new RunArtifactService(db));
            var args = JsonDocument.Parse("""
                {"content":"# Teste\n\n## Summary\nok\n\n## Implementation Steps\n1\n\n## Files to Modify\nx\n\n## Verification\nteste\n\n## Risks\nnenhum","title":"Plano artifact"}
                """).RootElement;
            var context = new BuiltinToolContext("u1", "c1", "r1", workspace, workspace);

            var result = await tool.ExecuteAsync(args, context, CancellationToken.None);

            Assert.That(result.Refused, Is.False);
            var artifact = await db.RunArtifacts.SingleAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(artifact.Type, Is.EqualTo("plan"));
                Assert.That(artifact.Version, Is.EqualTo(1));
                Assert.That(artifact.RunId, Is.EqualTo("r1"));
                Assert.That(result.Result, Is.Not.Null);
            }
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
            TestInfra.DeleteDb(dbPath);
        }
    }
}
