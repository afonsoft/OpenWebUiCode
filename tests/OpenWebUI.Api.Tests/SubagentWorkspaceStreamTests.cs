using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Api.Runs;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Cobertura do diff estrutural e do stream SSE do workspace
/// (SPEC-20261228-subagent-parallel-workspace §5.2).
/// </summary>
[TestFixture, IsolateEnvironment]
public class SubagentWorkspaceStreamTests
{
    private static SubagentWorkspaceItem Item(
        string chatId, SubagentCanonicalStatus status,
        string? phase = null, string? label = null,
        int? step = null, int? maxSteps = null,
        bool approval = false, bool question = false,
        string? approvalCallId = null, string? questionCallId = null,
        IReadOnlyList<RunArtifactListItem>? artifacts = null) =>
        new(chatId, "run-" + chatId, "parent", 0, "t", string.Empty, null, null,
            status, "running", phase, 1, 2, null, 0, label, step, maxSteps, null,
            approval, question, artifacts ?? [], 0, approvalCallId, questionCallId);

    private static SubagentWorkspaceSnapshot Snapshot(
        SubagentAggregateStatus aggregate, params SubagentWorkspaceItem[] items) =>
        new("chat-pai", aggregate, items, 1);

    [Test]
    public void Diff_FilhoNovoEmiteSubagentCreated()
    {
        var antes = Snapshot(SubagentAggregateStatus.None);
        var depois = Snapshot(SubagentAggregateStatus.Active,
            Item("c1", SubagentCanonicalStatus.Waiting));

        var events = SubagentWorkspaceDiffer.Diff(antes, depois);

        var created = events.Single(e => e.Type == "subagent_created");
        Assert.That(created.Payload.ToString(), Does.Contain("c1"));
        // Primeira consolidação também é emitida (aggregate mudou de none).
        Assert.That(events.Any(e => e.Type == "consolidation_updated"), Is.True);
    }

    [Test]
    public void Diff_MudancaDeStatusEmiteStatusChanged_NaoProgress()
    {
        var antes = Snapshot(SubagentAggregateStatus.Active,
            Item("c1", SubagentCanonicalStatus.Deciding));
        var depois = Snapshot(SubagentAggregateStatus.Active,
            Item("c1", SubagentCanonicalStatus.Running, phase: "running_tool"));

        var events = SubagentWorkspaceDiffer.Diff(antes, depois);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(events.Any(e => e.Type == "subagent_status_changed"), Is.True);
            // Mudança de status já carrega a fase — progresso não duplica.
            Assert.That(events.Any(e => e.Type == "subagent_progress"), Is.False);
        }
    }

    [Test]
    public void Diff_MesmoStatusComPassoNovoEmiteProgress()
    {
        var antes = Snapshot(SubagentAggregateStatus.Active,
            Item("c1", SubagentCanonicalStatus.Running, phase: "running_tool", step: 1));
        var depois = Snapshot(SubagentAggregateStatus.Active,
            Item("c1", SubagentCanonicalStatus.Running, phase: "running_tool", step: 2));

        var events = SubagentWorkspaceDiffer.Diff(antes, depois);

        var progress = events.SingleOrDefault(e => e.Type == "subagent_progress");
        Assert.That(progress, Is.Not.Null);
    }

    [Test]
    public void Diff_SemMudancaNaoEmiteNada()
    {
        var antes = Snapshot(SubagentAggregateStatus.Active,
            Item("c1", SubagentCanonicalStatus.Running, phase: "p", step: 1));
        var depois = Snapshot(SubagentAggregateStatus.Active,
            Item("c1", SubagentCanonicalStatus.Running, phase: "p", step: 1));

        Assert.That(SubagentWorkspaceDiffer.Diff(antes, depois), Is.Empty);
    }

    [Test]
    public void Diff_PendenciaNovaEResolvidaEmitemInputEvents()
    {
        var antes = Snapshot(SubagentAggregateStatus.Active,
            Item("c1", SubagentCanonicalStatus.Running));
        var pendente = Snapshot(SubagentAggregateStatus.NeedsAttention,
            Item("c1", SubagentCanonicalStatus.AwaitingInput,
                approval: true, approvalCallId: "call-1"));

        var abertura = SubagentWorkspaceDiffer.Diff(antes, pendente);
        var evt = abertura.Single(e => e.Type == "subagent_input_pending");
        Assert.That(evt.Payload.ToString(), Does.Contain("call-1"));

        var resolvido = Snapshot(SubagentAggregateStatus.Active,
            Item("c1", SubagentCanonicalStatus.Running));
        var fechamento = SubagentWorkspaceDiffer.Diff(pendente, resolvido);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fechamento.Any(e => e.Type == "subagent_input_resolved"), Is.True);
            Assert.That(fechamento.Any(e => e.Type == "subagent_input_pending"), Is.False);
        }
    }

    [Test]
    public void Diff_ArtifactNovoOuAlteradoEmiteArtifactChanged()
    {
        var artifact = new RunArtifactListItem(
            "a1", "c1", "run-c1", "report", "relatorio", "draft", 1,
            null, "s", "{}", 1, 2, 0);
        var artifactV2 = artifact with { Version = 2, Status = "approved" };

        var sem = Snapshot(SubagentAggregateStatus.Active,
            Item("c1", SubagentCanonicalStatus.Running));
        var com = Snapshot(SubagentAggregateStatus.Active,
            Item("c1", SubagentCanonicalStatus.Running, artifacts: [artifact]));

        var inclusao = SubagentWorkspaceDiffer.Diff(sem, com);
        Assert.That(inclusao.Count(e => e.Type == "subagent_artifact_changed"), Is.EqualTo(1));

        var alterado = Snapshot(SubagentAggregateStatus.Active,
            Item("c1", SubagentCanonicalStatus.Running, artifacts: [artifactV2]));
        var mudanca = SubagentWorkspaceDiffer.Diff(com, alterado);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mudanca.Count(e => e.Type == "subagent_artifact_changed"), Is.EqualTo(1));
            // Sem mudança de artifact → silêncio (não polui o stream).
            Assert.That(SubagentWorkspaceDiffer.Diff(com, com)
                .Any(e => e.Type == "subagent_artifact_changed"), Is.False);
        }
    }

    [Test]
    public void Diff_AgregadoEstavelNaoReemiteConsolidation()
    {
        var antes = Snapshot(SubagentAggregateStatus.Active,
            Item("c1", SubagentCanonicalStatus.Running, phase: "x"));
        var depois = Snapshot(SubagentAggregateStatus.Active,
            Item("c1", SubagentCanonicalStatus.Running, phase: "y"));

        var events = SubagentWorkspaceDiffer.Diff(antes, depois);
        Assert.That(events.Any(e => e.Type == "consolidation_updated"), Is.False);
    }

    [Test]
    public void StatusName_SegueTabelaSnakeCaseDaSpec()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SubagentWorkspaceDiffer.StatusName(SubagentCanonicalStatus.AwaitingInput),
                Is.EqualTo("awaiting_input"));
            Assert.That(SubagentWorkspaceDiffer.StatusName(SubagentCanonicalStatus.Finished),
                Is.EqualTo("finished"));
            Assert.That(SubagentWorkspaceDiffer.StatusName(SubagentCanonicalStatus.Interrupted),
                Is.EqualTo("interrupted"));
        }
    }
}

/// <summary>Teste de integração do endpoint SSE do workspace.</summary>
[TestFixture, IsolateEnvironment]
public class SubagentWorkspaceStreamEndpointTests
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-wsse-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", $"Data Source={_dbPath}");
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();
        var admin = await SignUpAsync("Admin", "admin@wsse.local");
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

    [Test]
    public async Task Stream_ChatDeOutroUsuario_Retorna404()
    {
        var dono = await SignUpAsync("DonoSse", "donosse@wsse.local");
        UseToken(dono.Token);
        var criado = await _client.PostAsJsonAsync(
            "/api/v1/chats/", new ChatUpsertRequest("pai-sse", ["llama3"], []));
        var pai = (await criado.Content.ReadFromJsonAsync<ChatResponse>())!;

        var intruso = await SignUpAsync("IntrusoSse", "intrusosse@wsse.local");
        UseToken(intruso.Token);
        var response = await _client.GetAsync(
            $"/api/v1/chats/{pai.Id}/subagents/events");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task Stream_PrimeiroEventoEhWorkspaceSnapshot()
    {
        var auth = await SignUpAsync("Sse", "sse@wsse.local");
        UseToken(auth.Token);
        var criado = await _client.PostAsJsonAsync(
            "/api/v1/chats/", new ChatUpsertRequest("pai-sse-2", ["llama3"], []));
        var pai = (await criado.Content.ReadFromJsonAsync<ChatResponse>())!;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"/api/v1/chats/{pai.Id}/subagents/events");
        using var response = await _client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Content.Headers.ContentType?.MediaType,
            Is.EqualTo("text/event-stream"));

        using var streamReader = new StreamReader(
            await response.Content.ReadAsStreamAsync(cts.Token));
        var linhas = new List<string>();
        // Lê até achar o evento workspace_snapshot com seu data.
        while (linhas.Count < 200 && !cts.IsCancellationRequested)
        {
            var linha = await streamReader.ReadLineAsync(cts.Token);
            if (linha is null)
            {
                break;
            }
            linhas.Add(linha);
            if (linha.StartsWith("data:", StringComparison.Ordinal)
                && linhas.Any(l => l == "event: workspace_snapshot"))
            {
                break;
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(linhas, Does.Contain("event: workspace_snapshot"));
            var data = linhas.FirstOrDefault(l =>
                l.StartsWith("data:", StringComparison.Ordinal)
                && l.Contains("aggregateStatus"));
            Assert.That(data, Is.Not.Null, "snapshot data ausente");
        }
    }

    // Covers SPEC-20261228-subagent-parallel-workspace RF-003: mudança
    // real no estado (filho novo aparece no banco) é observada pelo
    // watcher e publicada no stream como subagent_created — exercita o
    // loop poll+diff, o differ no caminho quente e o pump SSE.
    [Test]
    public async Task Stream_FilhoNovoEmExecucao_EmiteSubagentCreated()
    {
        var auth = await SignUpAsync("SseWatch", "ssewatch@wsse.local");
        UseToken(auth.Token);
        var criado = await _client.PostAsJsonAsync(
            "/api/v1/chats/", new ChatUpsertRequest("pai-sse-watch", ["llama3"], []));
        var pai = (await criado.Content.ReadFromJsonAsync<ChatResponse>())!;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"/api/v1/chats/{pai.Id}/subagents/events");
        using var response = await _client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        using var streamReader = new StreamReader(
            await response.Content.ReadAsStreamAsync(cts.Token));

        // Drena o snapshot inicial antes de semear o filho.
        var snapshotSeen = false;
        while (!cts.IsCancellationRequested)
        {
            var linha = await streamReader.ReadLineAsync(cts.Token);
            if (linha is null)
            {
                break;
            }
            if (linha == "event: workspace_snapshot")
            {
                snapshotSeen = true;
                await streamReader.ReadLineAsync(cts.Token);
                break;
            }
        }
        Assert.That(snapshotSeen, Is.True);

        // Semeia filho com run em execução — o watcher (poll 1s) deve
        // observar a mudança e difundir subagent_created.
        var filhoId = Guid.NewGuid().ToString();
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            db.Chats.Add(new Chat
            {
                Id = filhoId,
                UserId = auth.User.Id,
                Title = "filho-watch",
                ParentChatId = pai.Id,
                CreatedAt = now,
            });
            db.ChatRuns.Add(new ChatRun
            {
                Id = Guid.NewGuid().ToString(),
                ChatId = filhoId,
                UserId = auth.User.Id,
                Model = "llama3",
                RequestJson = "{}",
                Status = "running",
                CreatedAt = now,
                StartedAt = now,
            });
            await db.SaveChangesAsync(cts.Token);
        }

        var eventos = new List<string>();
        var criadoVisto = false;
        while (!cts.IsCancellationRequested && !criadoVisto)
        {
            var linha = await streamReader.ReadLineAsync(cts.Token);
            if (linha is null)
            {
                break;
            }
            if (linha.StartsWith("event:", StringComparison.Ordinal))
            {
                eventos.Add(linha);
                if (linha == "event: subagent_created")
                {
                    criadoVisto = true;
                }
            }
        }
        Assert.That(criadoVisto, Is.True,
            $"esperava subagent_created; eventos vistos: {string.Join(", ", eventos)}");
    }
}
