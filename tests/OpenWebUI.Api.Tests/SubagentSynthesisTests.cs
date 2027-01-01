using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Api.Endpoints;
using OpenWebUI.Api.Runs;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Cobertura da síntese final consolidada (SPEC-20261228-subagent-
/// parallel-workspace RF-005/§5.6): idempotência por composição, prompt
/// bounded, fallback determinístico e endpoint de regeneração.
/// </summary>
[TestFixture]
public class SubagentSynthesisTests
{
    private static SubagentWorkspaceItem Item(
        string chatId, string? runId, SubagentCanonicalStatus status,
        string? summary = null, long? completedAt = 100) =>
        new(chatId, runId, "parent", 0, "titulo-" + chatId, string.Empty, null, null,
            status, "completed", null, 1, 2, completedAt, 0, null, null, null, summary,
            false, false, [], 0);

    private static SubagentWorkspaceSnapshot Snapshot(
        SubagentAggregateStatus aggregate, params SubagentWorkspaceItem[] items) =>
        new("pai", aggregate, items, 1);

    [Test]
    public void CompositionKey_DeterministicaEIndependenteDeOrdem()
    {
        var a = SubagentSynthesisService.CompositionKey([("r1", 10L), ("r2", 20L)]);
        var b = SubagentSynthesisService.CompositionKey([("r2", 20L), ("r1", 10L)]);
        var c = SubagentSynthesisService.CompositionKey([("r1", 10L), ("r2", 21L)]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(a, Is.EqualTo(b));
            Assert.That(a, Is.Not.EqualTo(c));
        }
    }

    [Test]
    public void BuildPrompt_ContemResumosEEstruturaMasNaoTranscript()
    {
        var snapshot = Snapshot(SubagentAggregateStatus.Completed,
            Item("c1", "r1", SubagentCanonicalStatus.Finished, summary: "fez X"),
            Item("c2", "r2", SubagentCanonicalStatus.Error, summary: "falhou em Y"));

        var prompt = SubagentSynthesisService.BuildPrompt(snapshot);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(prompt, Does.Contain("Visão geral"));
            Assert.That(prompt, Does.Contain("fez X"));
            Assert.That(prompt, Does.Contain("falhou em Y"));
            Assert.That(prompt, Does.Contain("error"));
        }
    }

    [Test]
    public void FallbackMarkdown_TemSecoesMinimasEDestacaPendencias()
    {
        var snapshot = Snapshot(SubagentAggregateStatus.CompletedWithErrors,
            Item("c1", "r1", SubagentCanonicalStatus.Finished),
            Item("c2", "r2", SubagentCanonicalStatus.Error, summary: "boom"));

        var md = SubagentSynthesisService.BuildFallbackMarkdown(snapshot);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(md, Does.Contain("## Visão geral"));
            Assert.That(md, Does.Contain("## Resultados por sub-agente"));
            Assert.That(md, Does.Contain("## Convergências"));
            Assert.That(md, Does.Contain("## Divergências"));
            Assert.That(md, Does.Contain("## Pendências e falhas"));
            Assert.That(md, Does.Contain("## Próximos passos"));
            Assert.That(md, Does.Contain("boom"));
            Assert.That(md, Does.Contain("Regenerar síntese"));
        }
    }

    [Test]
    public void FallbackMarkdown_SemFalhas_RegistraNenhumaPendencia()
    {
        var snapshot = Snapshot(SubagentAggregateStatus.Completed,
            Item("c1", "r1", SubagentCanonicalStatus.Finished));

        var md = SubagentSynthesisService.BuildFallbackMarkdown(snapshot);
        Assert.That(md, Does.Contain("Nenhuma pendência ou falha registrada."));
    }
}

/// <summary>Integração do endpoint de regeneração de síntese.</summary>
[TestFixture, IsolateEnvironment]
public class SubagentSynthesisEndpointTests
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-synth-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", $"Data Source={_dbPath}");
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();
        var admin = await SignUpAsync("Admin", "admin@synth.local");
        UseToken(admin.Token);
        var config = AdminConfig.Default with { DefaultUserRole = "user" };
        await _client.PostAsJsonAsync("/api/v1/auths/admin/config", config);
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

    private void SeedWorkspaceTerminal(string userId, string parentChatId)
    {
        Seed(db =>
        {
            var filho = new Chat
            {
                UserId = userId,
                Title = "filho-synth",
                ParentChatId = parentChatId,
                CreatedAt = 10,
            };
            db.Chats.Add(filho);
            db.ChatRuns.Add(new ChatRun
            {
                ChatId = filho.Id,
                UserId = userId,
                Model = "llama3",
                RequestJson = "{}",
                Status = ChatRunStatus.Completed,
                ParentRunId = "run-pai",
                CreatedAt = 11,
                StartedAt = 12,
                CompletedAt = 13,
            });
        });
    }

    [Test]
    public async Task Synthesis_ChatDeOutroUsuario_Retorna404()
    {
        var dono = await SignUpAsync("DonoSyn", "donosyn@synth.local");
        UseToken(dono.Token);
        var criado = await _client.PostAsJsonAsync(
            "/api/v1/chats/", new ChatUpsertRequest("pai-syn", ["llama3"], []));
        var pai = (await criado.Content.ReadFromJsonAsync<ChatResponse>())!;

        var intruso = await SignUpAsync("IntrusoSyn", "intrusosyn@synth.local");
        UseToken(intruso.Token);
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{pai.Id}/subagents/synthesis", new { force = true });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task Synthesis_WorkspaceTerminal_GeraArtifactComFallback()
    {
        var auth = await SignUpAsync("Syn", "syn@synth.local");
        UseToken(auth.Token);
        var criado = await _client.PostAsJsonAsync(
            "/api/v1/chats/", new ChatUpsertRequest("pai-syn-2", ["llama3"], []));
        var pai = (await criado.Content.ReadFromJsonAsync<ChatResponse>())!;
        SeedWorkspaceTerminal(auth.User.Id, pai.Id);

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{pai.Id}/subagents/synthesis", new { force = false });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
            await response.Content.ReadAsStringAsync());

        // A geração é assíncrona — sem provider configurado o caminho
        // exercitado é o fallback determinístico (RF-005): o artifact
        // aparece versionado no chat pai com as seções mínimas.
        RunArtifact? artifact = null;
        for (var i = 0; i < 40 && artifact is null; i++)
        {
            await Task.Delay(250);
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            artifact = db.RunArtifacts.FirstOrDefault(a =>
                a.ChatId == pai.Id
                && a.ArtifactKey == SubagentSynthesisService.ArtifactKeyValue);
        }

        Assert.That(artifact, Is.Not.Null, "artifact de síntese não foi criado");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(artifact!.Type, Is.EqualTo("subagent-synthesis"));
            Assert.That(artifact.RunId, Is.EqualTo("run-pai"));
            Assert.That(artifact.Content, Does.Contain("## Visão geral"));
            Assert.That(artifact.Content, Does.Contain("Regenerar síntese"));
            Assert.That(artifact.MetadataJson, Does.Contain("fallback"));
            Assert.That(artifact.MetadataJson, Does.Contain("compositionKey"));
        }
    }
}
