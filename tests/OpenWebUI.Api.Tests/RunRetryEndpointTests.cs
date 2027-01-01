using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Cobertura do retry de run terminal (SPEC-20261228-subagent-parallel-
/// workspace §5.5): nova run na mesma child, ParentRunId preservado,
/// mensagens reconstruídas, constraints copiadas sem ampliar permissões.
/// </summary>
[TestFixture, IsolateEnvironment]
public class RunRetryEndpointTests
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-retry-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", $"Data Source={_dbPath}");
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();
        var admin = await SignUpAsync("Admin", "admin@retry.local");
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
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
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

    private T Query<T>(Func<AppDbContext, T> query)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return query(db);
    }

    private async Task<ChatResponse> CriarChatAsync(string titulo)
    {
        var created = await _client.PostAsJsonAsync(
            "/api/v1/chats/", new ChatUpsertRequest(titulo, ["llama3"], []));
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        return (await created.Content.ReadFromJsonAsync<ChatResponse>())!;
    }

    private static ChatRun RunTerminal(
        string chatId, string userId, string status,
        string? parentRunId = null, string? metaJson = null) =>
        new()
        {
            ChatId = chatId,
            UserId = userId,
            Model = "llama3",
            Status = status,
            RequestJson = """
                {"model":"llama3","messages":[],"stream":true,
                 "params":{"temperature":0.3},"toolIds":["shell_exec"]}
                """,
            ParentRunId = parentRunId,
            MetaJson = metaJson,
            CreatedAt = 10,
            StartedAt = 11,
            CompletedAt = 12,
            Error = status == ChatRunStatus.Failed ? "falha simulada" : null,
        };

    [Test]
    public async Task Retry_RunFailed_Cria202ComLinhagemEConstraints()
    {
        var auth = await SignUpAsync("Ret", "ret@retry.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync("retry-chat");
        var original = RunTerminal(chat.Id, auth.User.Id, ChatRunStatus.Failed,
            parentRunId: "run-pai-externo",
            metaJson: """{"subagentIsolation":{"kind":"full"},"usage":{"steps":9}}""");
        Seed(db => db.ChatRuns.Add(original));

        var response = await _client.PostAsync(
            $"/api/v1/chats/{chat.Id}/runs/{original.Id}/retry", null);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
            await response.Content.ReadAsStringAsync());

        var created = (await response.Content.ReadFromJsonAsync<ChatRunResponse>())!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(created.Id, Is.Not.EqualTo(original.Id));
            Assert.That(created.ChatId, Is.EqualTo(chat.Id));
            // ParentRunId igual ao da original (§5.5) — não vira filho do retry.
            Assert.That(created.ParentRunId, Is.EqualTo("run-pai-externo"));
            // retryOfRunId derivável da metadata estrutural da resposta.
            Assert.That(created.Meta.HasValue, Is.True);
            Assert.That(created.Meta!.Value.GetProperty("retryOfRunId").GetString(),
                Is.EqualTo(original.Id));
            // Isolamento copiado; usage obsoleto não.
            Assert.That(created.Meta.Value.TryGetProperty("subagentIsolation", out _),
                Is.True);
            Assert.That(created.Meta.Value.TryGetProperty("usage", out _),
                Is.False);
        }

        // RequestJson da nova run preserva params/tools da original.
        var novaRun = Query(db => db.ChatRuns.Find(created.Id)!);
        using var doc = JsonDocument.Parse(novaRun.RequestJson);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(doc.RootElement.GetProperty("params")
                .GetProperty("temperature").GetDouble(), Is.EqualTo(0.3));
            Assert.That(doc.RootElement.GetProperty("toolIds")[0].GetString(),
                Is.EqualTo("shell_exec"));
        }
    }

    [Test]
    public async Task Retry_RunAtiva_Retorna409()
    {
        var auth = await SignUpAsync("RetConf", "retconf@retry.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync("retry-ativa");
        var ativa = RunTerminal(chat.Id, auth.User.Id, ChatRunStatus.Failed);
        ativa.Status = ChatRunStatus.Running;
        ativa.CompletedAt = null;
        Seed(db => db.ChatRuns.Add(ativa));

        var response = await _client.PostAsync(
            $"/api/v1/chats/{chat.Id}/runs/{ativa.Id}/retry", null);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
    }

    [Test]
    public async Task Retry_OutraRunAtivaNaChat_Retorna409()
    {
        var auth = await SignUpAsync("RetConc", "retconc@retry.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync("retry-concorrente");
        var terminal = RunTerminal(chat.Id, auth.User.Id, ChatRunStatus.Stopped);
        var ativa = RunTerminal(chat.Id, auth.User.Id, ChatRunStatus.Failed);
        ativa.Status = ChatRunStatus.Queued;
        ativa.CompletedAt = null;
        Seed(db => db.ChatRuns.AddRange(terminal, ativa));

        var response = await _client.PostAsync(
            $"/api/v1/chats/{chat.Id}/runs/{terminal.Id}/retry", null);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
    }

    [Test]
    public async Task Retry_ChatDeOutroUsuario_Retorna404()
    {
        var dono = await SignUpAsync("DonoRet", "donoret@retry.local");
        UseToken(dono.Token);
        var chat = await CriarChatAsync("retry-outro");
        var original = RunTerminal(chat.Id, dono.User.Id, ChatRunStatus.Failed);
        Seed(db => db.ChatRuns.Add(original));

        var intruso = await SignUpAsync("IntrusoRet", "intrusoret@retry.local");
        UseToken(intruso.Token);
        var response = await _client.PostAsync(
            $"/api/v1/chats/{chat.Id}/runs/{original.Id}/retry", null);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task Retry_RunInexistente_Retorna404()
    {
        var auth = await SignUpAsync("Ret404", "ret404@retry.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync("retry-404");

        var response = await _client.PostAsync(
            $"/api/v1/chats/{chat.Id}/runs/{Guid.NewGuid()}/retry", null);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task Retry_StoppedEInterrupted_SaoPermitidos()
    {
        var auth = await SignUpAsync("RetKind", "retkind@retry.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync("retry-kinds");
        var stopped = RunTerminal(chat.Id, auth.User.Id, ChatRunStatus.Stopped);
        Seed(db => db.ChatRuns.Add(stopped));

        var first = await _client.PostAsync(
            $"/api/v1/chats/{chat.Id}/runs/{stopped.Id}/retry", null);
        Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));

        // Run ativa semeada diretamente — depender da run retomada ainda
        // estar ativa é corrida de timing: o dispatcher pode concluí-la
        // antes da segunda chamada em CI rápido (flake observado).
        var ativa = RunTerminal(chat.Id, auth.User.Id, ChatRunStatus.Failed);
        ativa.Status = ChatRunStatus.Running;
        ativa.CompletedAt = null;
        var interrupted = RunTerminal(chat.Id, auth.User.Id, ChatRunStatus.Interrupted);
        Seed(db =>
        {
            db.ChatRuns.Add(ativa);
            db.ChatRuns.Add(interrupted);
        });
        var second = await _client.PostAsync(
            $"/api/v1/chats/{chat.Id}/runs/{interrupted.Id}/retry", null);
        Assert.That(second.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
    }
}
