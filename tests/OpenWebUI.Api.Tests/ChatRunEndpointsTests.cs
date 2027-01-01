using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Application.Interfaces;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Cobertura das rotas de runs desacopladas (SPEC-20261007-chat-detached-runs):
/// enqueue persiste a mensagem do usuário, isolamento por usuário, attach SSE
/// com replay e stop. Sem provider configurado a run vai a <c>failed</c> — o que
/// já prova que o dispatcher executou em background sem a conexão do cliente.
/// </summary>
[TestFixture, IsolateEnvironment]
public class ChatRunEndpointsTests
{
    private static readonly JsonSerializerOptions CachedJsonSerializerOptions = new() { PropertyNameCaseInsensitive = true };
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-runs-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", $"Data Source={_dbPath}");
        // Sem provider real nos testes deste fixture: as runs usam o Ollama
        // default (localhost:11434) e falham por transporte. Uma tentativa só
        // mantém o comportamento de falha rápida — sem o backoff de ~35s da
        // política de resiliência (SPEC-20261016-provider-resilience).
        Environment.SetEnvironmentVariable("Providers__MaxAttempts", "1");
        Environment.SetEnvironmentVariable("Providers__MaxConsecutiveTimeouts", "1");
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();

        // O primeiro usuário vira admin e habilita "user" como papel padrão —
        // sem isso os signups seguintes ficam pendentes e a API devolve 401.
        var admin = await SignUpAsync("Admin", "admin@runs.local");
        UseToken(admin.Token);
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
        Environment.SetEnvironmentVariable("Providers__MaxAttempts", null);
        Environment.SetEnvironmentVariable("Providers__MaxConsecutiveTimeouts", null);
        if (File.Exists(_dbPath))
        {
            TestInfra.DeleteDb(_dbPath);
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

    private async Task<ChatResponse> CriarChatAsync(List<ChatMessageModel> mensagens)
    {
        var created = await _client.PostAsJsonAsync(
            "/api/v1/chats/", new ChatUpsertRequest("Chat runs", ["llama3"], mensagens));
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<ChatResponse>())!;
    }

    private async Task<ChatRunResponse> EnfileirarAsync(
        string chatId, string? content, string model = "llama3")
    {
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chatId}/messages",
            new EnqueueChatRunRequest(content, model));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
            await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ChatRunResponse>())!;
    }

    private async Task<ChatRunResponse> AguardarFinalAsync(string chatId, string runId)
    {
        var limite = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < limite)
        {
            var run = await _client.GetFromJsonAsync<ChatRunResponse>(
                $"/api/v1/chats/{chatId}/runs/{runId}");
            Assert.That(run, Is.Not.Null);
            if (run!.Status is not ("queued" or "running"))
            {
                return run;
            }

            await Task.Delay(150);
        }

        Assert.Fail($"Run {runId} não finalizou em 60s.");
        return null!;
    }


    [Test]
    public async Task SubRun_Terminal_AnexaMarcadorNoChatPai()
    {
        // Run filha (ParentRunId) ao chegar em status terminal anexa uma
        // mensagem "Subtarefa concluída" no chat pai
        // (SPEC-20261010-subrun-parent-notify).
        var auth = await SignUpAsync("PN", "pn@runs.local");
        UseToken(auth.Token);
        var pai = await CriarChatAsync([]);
        var filho = await CriarChatAsync([]);

        string childRunId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var parentRun = new ChatRun
            {
                ChatId = pai.Id, UserId = auth.User.Id, Model = "llama3",
                RequestJson = "{}", Status = ChatRunStatus.Completed,
                CreatedAt = 1, CompletedAt = 2,
            };
            var childRun = new ChatRun
            {
                ChatId = filho.Id, UserId = auth.User.Id, Model = "llama3",
                RequestJson = "{}", ParentRunId = parentRun.Id, CreatedAt = 3,
            };
            db.ChatRuns.AddRange(parentRun, childRun);
            db.SaveChanges();
            childRunId = childRun.Id;
            scope.ServiceProvider.GetRequiredService<IChatRunDispatcher>()
                .Enqueue(childRunId);
        }

        // A run filha executa (request vazio → failed rápido) e a notificação
        // ao pai sai no término — polling até o marcador aparecer.
        var limite = DateTime.UtcNow.AddSeconds(60);
        ChatResponse? detalhe = null;
        while (DateTime.UtcNow < limite)
        {
            detalhe = await _client.GetFromJsonAsync<ChatResponse>(
                $"/api/v1/chats/{pai.Id}");
            if (detalhe!.Messages.Any(m =>
                    m.Content.Contains("Subtarefa concluída")))
            {
                break;
            }
            await Task.Delay(300);
        }
        Assert.That(detalhe!.Messages.Any(m =>
                m.Content.Contains("Subtarefa concluída")), Is.True,
            "chat pai sem marcador de sub-session concluída");
    }

    [Test]
    public async Task RunsConsole_ListaConsolidadaDeTodasAsRunsDoUsuario()
    {
        // GET /api/v1/chats/runs devolve as runs de TODOS os chats do
        // usuário numa visão só (SPEC-20261010-parallel-runs-console) —
        // título do chat + status, isolado por usuário.
        var auth = await SignUpAsync("RC", "rc@runs.local");
        UseToken(auth.Token);
        var c1 = await CriarChatAsync([]);
        var c2 = await CriarChatAsync([]);
        var r1 = await EnfileirarAsync(c1.Id, "a");
        var r2 = await EnfileirarAsync(c2.Id, "b");

        var runs = await _client.GetFromJsonAsync<List<ParallelRunResponse>>(
            "/api/v1/chats/runs");
        Assert.That(runs, Is.Not.Null);
        var mine = runs!.Where(r => r.Id == r1.Id || r.Id == r2.Id).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mine, Has.Count.EqualTo(2), "faltou run na lista consolidada");
            Assert.That(mine.All(r => r.ChatTitle == "Chat runs"), Is.True);
            Assert.That(mine.Any(r => r.ChatId == c1.Id && r.Id == r1.Id), Is.True);
            Assert.That(mine.Any(r => r.ChatId == c2.Id && r.Id == r2.Id), Is.True);
        }

        // Isolamento: outro usuário não vê as runs do primeiro.
        var outro = await SignUpAsync("RC2", "rc2@runs.local");
        UseToken(outro.Token);
        var runsOutro = await _client.GetFromJsonAsync<List<ParallelRunResponse>>(
            "/api/v1/chats/runs");
        Assert.That(runsOutro!.Any(r => r.Id == r1.Id || r.Id == r2.Id), Is.False);
    }


    // Covers SPEC-20261225-run-structured-output RF-001/AC-02: schema
    // inválido falha antes de persistir mensagem ou criar run.
    [Test]
    public async Task OutputSchema_Invalido_Retorna400SemEfeitos()
    {
        var user = await SignUpAsync("Schema Inv", "schema-inv@runs.local");
        UseToken(user.Token);
        var chat = await CriarChatAsync([]);
        using var schemaDoc = JsonDocument.Parse(
            """{"$ref":"https://example.invalid/schema.json"}""");

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/messages",
            new EnqueueChatRunRequest(
                "oi", "llama3",
                OutputSchema: schemaDoc.RootElement.Clone(),
                SchemaMode: "strict"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        }
        var body = await response.Content.ReadAsStringAsync();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var messageCount = await db.ChatMessages.CountAsync(m => m.ChatId == chat.Id);
        var runCount = await db.ChatRuns.CountAsync(r => r.ChatId == chat.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(body, Does.Contain("output_schema_invalid"));
            Assert.That(body, Does.Not.Contain("example.invalid"));
            Assert.That(messageCount, Is.Zero);
            Assert.That(runCount, Is.Zero);
        }
    }


    // Covers SPEC-20261229-fusion-dynamic-routing RF-003: fusionRouter
    // inválido falha com 400 genérico antes de persistir mensagem ou criar
    // a run — o valor válido (off|economy|balanced|quality) passa pelo
    // gate de validação e segue o fluxo normal de enqueue.
    [Test]
    public async Task FusionRouter_Invalido_Retorna400SemEfeitos()
    {
        var user = await SignUpAsync("Fusion Inv", "fusion-inv@runs.local");
        UseToken(user.Token);
        var chat = await CriarChatAsync([]);
        var invalid = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/messages",
            new EnqueueChatRunRequest(
                "oi", "llama3",
                Params: new Dictionary<string, object> { ["fusionRouter"] = "ultra" }));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var messageCount = await db.ChatMessages.CountAsync(m => m.ChatId == chat.Id);
        var runCount = await db.ChatRuns.CountAsync(r => r.ChatId == chat.Id);
        var body = await invalid.Content.ReadAsStringAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(invalid.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(body, Does.Contain("fusion_router_invalid"));
            Assert.That(body, Does.Not.Contain("ultra"));
            Assert.That(messageCount, Is.Zero);
            Assert.That(runCount, Is.Zero);
        }
    }

    // Valores canônicos passam pelo gate; a run é criada com o valor
    // persistido em ParamsJson (o executor/consultas leem de lá).
    [Test]
    public async Task FusionRouter_ValorCanonico_EnfileiraNormal()
    {
        var user = await SignUpAsync("Fusion Ok", "fusion-ok@runs.local");
        UseToken(user.Token);
        var chat = await CriarChatAsync([]);

        foreach (var mode in new[] { "off", "economy", "balanced", "quality" })
        {
            var response = await _client.PostAsJsonAsync(
                $"/api/v1/chats/{chat.Id}/messages",
                new EnqueueChatRunRequest(
                    "oi", "llama3",
                    Params: new Dictionary<string, object> { ["fusionRouter"] = mode }));
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted), mode);
        }

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var runCount = await db.ChatRuns.CountAsync(r => r.ChatId == chat.Id);
        Assert.That(runCount, Is.EqualTo(4));
    }

    // Covers SPEC-20261225-run-structured-output RF-001: schemaMode sem
    // schema ou mode fora do contrato falha antes de criar a run.
    [Test]
    public async Task OutputSchema_ModeSemSchemaOuInvalido_Retorna400()
    {
        var user = await SignUpAsync("Schema Mode", "schema-mode@runs.local");
        UseToken(user.Token);
        var chat = await CriarChatAsync([]);
        using var schemaDoc = JsonDocument.Parse("""{"type":"object"}""");

        var withoutSchema = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/messages",
            new EnqueueChatRunRequest("oi", "llama3", SchemaMode: "strict"));
        var invalidMode = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/messages",
            new EnqueueChatRunRequest(
                "oi", "llama3",
                OutputSchema: schemaDoc.RootElement.Clone(),
                SchemaMode: "loose"));

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var messageCount = await db.ChatMessages.CountAsync(m => m.ChatId == chat.Id);
        var runCount = await db.ChatRuns.CountAsync(r => r.ChatId == chat.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(withoutSchema.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(invalidMode.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(messageCount, Is.Zero);
            Assert.That(runCount, Is.Zero);
        }
    }

    // Covers SPEC-20261225-run-structured-output RF-001: contrato válido é
    // persistido em metadata sem alterar a mensagem visível do usuário.
    [Test]
    public async Task OutputSchema_Valido_AnexaContratoSemAlterarMensagem()
    {
        var user = await SignUpAsync("Schema Ok", "schema-ok@runs.local");
        UseToken(user.Token);
        var chat = await CriarChatAsync([]);
        using var schemaDoc = JsonDocument.Parse(
            """{"type":"object","properties":{"summary":{"type":"string"}},"required":["summary"]}""");

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/messages",
            new EnqueueChatRunRequest(
                "resuma", "llama3",
                OutputSchema: schemaDoc.RootElement.Clone(),
                SchemaMode: "strict"));

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
            await response.Content.ReadAsStringAsync());
        var run = (await response.Content.ReadFromJsonAsync<ChatRunResponse>())!;
        Assert.That(run.Meta.HasValue, Is.True);
        var contract = run.Meta!.Value.GetProperty("structuredOutputContract");
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var message = await db.ChatMessages.SingleAsync(m => m.ChatId == chat.Id && m.Role == "user");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(contract.GetProperty("mode").GetString(), Is.EqualTo("strict"));
            Assert.That(contract.GetProperty("schema").GetProperty("type").GetString(), Is.EqualTo("object"));
            Assert.That(message.Content, Is.EqualTo("resuma"));
            Assert.That(message.Content, Does.Not.Contain("Structured output contract"));
        }
    }

    [Test]
    public async Task Enqueue_PersisteMensagemDoUsuarioEDespachaRun()
    {
        var auth = await SignUpAsync("RunA", "runa@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync([]);

        var run = await EnfileirarAsync(chat.Id, "olá");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(run.ChatId, Is.EqualTo(chat.Id));
            Assert.That(run.Status, Is.AnyOf("queued", "running", "failed"));
        }

        // A mensagem do usuário foi persistida no servidor no enqueue.
        var detalhe = await _client.GetFromJsonAsync<ChatResponse>($"/api/v1/chats/{chat.Id}");
        Assert.That(detalhe!.Messages.Select(m => (m.Role, m.Content)),
            Contains.Item(("user", "olá")));

        // Montagem do request extraída: o histórico reconstruído no servidor
        // (não o enviado pelo cliente) vai serializado na run.
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.ChatRuns.AsNoTracking()
                .FirstAsync(r => r.Id == run.Id);
            // System.Text.Json escapa non-ASCII (olá → ol\u00E1).
            Assert.That(row.RequestJson, Does.Contain("ol\\u00E1"),
                "histórico montado no servidor carrega a mensagem do usuário");
            Assert.That(row.RequestJson, Does.Contain("\"role\":\"user\""));
        }

        // Sem provider configurado o dispatcher leva a run a failed — prova que
        // a execução aconteceu em background, independente da conexão do cliente.
        var final = await AguardarFinalAsync(chat.Id, run.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.EqualTo("failed"));
            Assert.That(final.Error, Is.Not.Null.And.Not.Empty);
            Assert.That(final.CompletedAt, Is.Not.Null);
        }
    }

    [Test]
    public async Task Enqueue_SemContent_ExigeHistoricoTerminandoEmUsuario()
    {
        var auth = await SignUpAsync("RunB", "runb@runs.local");
        UseToken(auth.Token);

        // Histórico termina em assistant → regeneração rejeitada.
        var chat = await CriarChatAsync([
            new ChatMessageModel("m1", "user", "pergunta", null, 100),
            new ChatMessageModel("m2", "assistant", "resposta", "llama3", 101),
        ]);
        var bad = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/messages", new EnqueueChatRunRequest(null, "llama3"));
        Assert.That(bad.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        // Histórico terminando em user → aceita e enfileira.
        var chatOk = await CriarChatAsync([
            new ChatMessageModel("m1", "user", "pergunta", null, 100),
        ]);
        var ok = await EnfileirarAsync(chatOk.Id, null);
        Assert.That(ok.Status, Is.AnyOf("queued", "running", "failed"));
        await AguardarFinalAsync(chatOk.Id, ok.Id);
    }

    [Test]
    public async Task Runs_IsolamentoPorUsuario()
    {
        var dono = await SignUpAsync("RunC", "runc@runs.local");
        UseToken(dono.Token);
        var chat = await CriarChatAsync([]);
        var run = await EnfileirarAsync(chat.Id, "segredo");

        var outro = await SignUpAsync("RunD", "rund@runs.local");
        UseToken(outro.Token);

        var get = await _client.GetAsync($"/api/v1/chats/{chat.Id}/runs/{run.Id}");
        var list = await _client.GetFromJsonAsync<List<ChatRunResponse>>(
            $"/api/v1/chats/{chat.Id}/runs");
        var stream = await _client.GetAsync($"/api/v1/chats/{chat.Id}/runs/{run.Id}/stream");
        var stop = await _client.PostAsync($"/api/v1/chats/{chat.Id}/runs/{run.Id}/stop", null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(get.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(list, Is.Empty);
            Assert.That(stream.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(stop.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        }
    }

    [Test]
    public async Task ChatInexistente_RotasDeRun_Retornam404ComDetalhe()
    {
        var auth = await SignUpAsync("Run404", "run404@runs.local");
        UseToken(auth.Token);
        const string missing = "chat-que-nao-existe";

        var enqueue = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{missing}/messages",
            new EnqueueChatRunRequest("oi", "llama3"));
        var taskLists = await _client.GetAsync(
            $"/api/v1/chats/{missing}/task-lists");
        var team = await _client.GetAsync(
            $"/api/v1/chats/{missing}/team");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(enqueue.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(taskLists.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(team.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            foreach (var response in new[] { enqueue, taskLists, team })
            {
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.That(json.RootElement.GetProperty("detail").GetString(),
                    Is.EqualTo("Chat não encontrado."));
            }
        }
    }

    [Test]
    public async Task Stop_RunEnfileiradaOuRodando_Finaliza()
    {
        var auth = await SignUpAsync("RunE", "rune@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync([]);
        var run = await EnfileirarAsync(chat.Id, "stop me");

        var stop = await _client.PostAsync(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/stop", null);

        // Se a run ainda estava queued/running → 200; se já falhou (sem provider) → 409.
        Assert.That(stop.StatusCode,
            Is.AnyOf(HttpStatusCode.OK, HttpStatusCode.Conflict));

        var final = await AguardarFinalAsync(chat.Id, run.Id);
        Assert.That(final.Status, Is.AnyOf("stopped", "failed"));

        // Run já finalizada → stop devolve 409.
        var again = await _client.PostAsync(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/stop", null);
        Assert.That(again.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
    }

    [Test]
    public async Task Stream_RunFinalizada_RetornaEFecha()
    {
        var auth = await SignUpAsync("RunF", "runf@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync([]);
        var run = await EnfileirarAsync(chat.Id, "conteúdo");
        var final = await AguardarFinalAsync(chat.Id, run.Id);
        Assert.That(final.Status, Is.EqualTo("failed"));

        // Attach a run finalizada: o backlog (erro + DONE) sai e o stream fecha.
        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"/api/v1/chats/{chat.Id}/runs/{run.Id}/stream");
        using var response = await _client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Content.Headers.ContentType?.MediaType,
                Is.EqualTo("text/event-stream"));
        }

        var body = await response.Content.ReadAsStringAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(body, Does.Contain("id: "));
            Assert.That(body, Does.Contain("data: [DONE]"));
        }
    }

    [Test]
    public async Task Stream_Abre_ComPaddingComentario_AntiBuffer()
    {
        // SPEC-20261030 (proxy-resilience): o attach abre com ~2KB de
        // comentário `: pad …` — proxies corporativos que bufferizam o corpo
        // só liberam bytes após um threshold; sem o pad o replay morre no
        // buffer e o watchdog do cliente mata o attach antes do 1º evento.
        var auth = await SignUpAsync("RunH", "runh@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync([]);
        var run = await EnfileirarAsync(chat.Id, "pad");
        await AguardarFinalAsync(chat.Id, run.Id);

        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"/api/v1/chats/{chat.Id}/runs/{run.Id}/stream");
        using var response = await _client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var body = await response.Content.ReadAsStringAsync();
        Assert.That(body, Does.StartWith(": pad "));
    }

    [Test]
    public async Task RunsActive_SemRunEmAndamento_RetornaVazio()
    {
        var auth = await SignUpAsync("RunG", "rung@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync([]);

        var response = await _client.GetAsync($"/api/v1/chats/{chat.Id}/runs/active");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await response.Content.ReadAsStringAsync(), Is.Empty.Or.EqualTo("null"));
        }
    }

    [Test]
    public async Task Events_RunFinalizada_DevolveBacklogEStatus()
    {
        // Polling-fallback (SPEC-20261110): o backlog SSE sai em JSON curto —
        // eventos com seq ordenado + status terminal da run.
        var auth = await SignUpAsync("RunI", "runi@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync([]);
        var run = await EnfileirarAsync(chat.Id, "conteúdo");
        var final = await AguardarFinalAsync(chat.Id, run.Id);
        Assert.That(final.Status, Is.EqualTo("failed"));

        var resp = await _client.GetFromJsonAsync<RunEventsResponse>(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/events?lastSeq=0");
        Assert.That(resp, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resp!.Status, Is.EqualTo("failed"));
            Assert.That(resp.Error, Is.Not.Null.And.Not.Empty);
            Assert.That(resp.Events, Is.Not.Empty);
            Assert.That(resp.LastSeq, Is.EqualTo(resp.Events[^1].Seq));
            // Seq estritamente crescente — o cliente resume por lastSeq.
            Assert.That(resp.Events.Select(e => e.Seq),
                Is.Ordered.Ascending.And.Unique);
        }

        // lastSeq no fim do backlog → resposta vazia, sem duplicar.
        var vazio = await _client.GetFromJsonAsync<RunEventsResponse>(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/events?lastSeq={resp.LastSeq}");
        Assert.That(vazio!.Events, Is.Empty);
    }

    [Test]
    public async Task Events_IsolamentoENaoEncontrado()
    {
        var dono = await SignUpAsync("RunJ", "runj@runs.local");
        UseToken(dono.Token);
        var chat = await CriarChatAsync([]);
        var run = await EnfileirarAsync(chat.Id, "segredo");

        var outro = await SignUpAsync("RunK", "runk@runs.local");
        UseToken(outro.Token);
        var alheio = await _client.GetAsync(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/events");
        var inexistente = await _client.GetAsync(
            $"/api/v1/chats/{chat.Id}/runs/run-que-nao-existe/events");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(alheio.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(inexistente.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        }
    }

    [Test]
    public async Task Steer_RunViva_PersisteInboxDuravel()
    {
        // SPEC-20261010-steer-queue: POST em run viva grava linha pending.
        // Run seeded direto (running) — enfileirar de verdade tornaria o teste
        // flaky: o provider mock pode finalizar a run antes do POST chegar.
        var auth = await SignUpAsync("SteerA", "steera@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync(
            [new ChatMessageModel("m1", "user", "oi", null, 100)]);

        var runId = Guid.NewGuid().ToString();
        using (var seed = _factory.Services.CreateScope())
        {
            var seedDb = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            seedDb.ChatRuns.Add(new ChatRun
            {
                Id = runId,
                ChatId = chat.Id,
                UserId = auth.User.Id,
                Model = "llama3",
                Status = ChatRunStatus.Running,
                RequestJson = "{}",
            });
            await seedDb.SaveChangesAsync();
        }

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/runs/{runId}/steer",
            new SteerRunRequest("também faz X", "steer"));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
            await response.Content.ReadAsStringAsync());

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = await db.ChatRunSteers
            .Where(s => s.RunId == runId)
            .SingleOrDefaultAsync();
        Assert.That(row, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(row!.Mode, Is.EqualTo("steer"));
            Assert.That(row.Content, Is.EqualTo("também faz X"));
        }
    }

    [Test]
    public async Task Steer_RunFinalizada_Conflict()
    {
        var auth = await SignUpAsync("SteerB", "steerb@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync(
            [new ChatMessageModel("m1", "user", "oi", null, 100)]);
        var run = await EnfileirarAsync(chat.Id, null);
        await AguardarFinalAsync(chat.Id, run.Id);

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/steer",
            new SteerRunRequest("tarde demais"));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
    }

    [Test]
    public async Task Steer_MensagemVazia_BadRequest()
    {
        var auth = await SignUpAsync("SteerC", "steerc@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync(
            [new ChatMessageModel("m1", "user", "oi", null, 100)]);
        var run = await EnfileirarAsync(chat.Id, null);

        var response = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/steer",
            new SteerRunRequest("   "));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task Steer_RunDeOutroUsuario_NotFound()
    {
        var dono = await SignUpAsync("SteerD1", "steerd1@runs.local");
        UseToken(dono.Token);
        var chat = await CriarChatAsync(
            [new ChatMessageModel("m1", "user", "oi", null, 100)]);
        var run = await EnfileirarAsync(chat.Id, null);

        var outro = await SignUpAsync("SteerD2", "steerd2@runs.local");
        UseToken(outro.Token);
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/runs/{run.Id}/steer",
            new SteerRunRequest("alheio"));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task QueueSteer_RunTerminadaForaDoLoop_ViraRunFilha()
    {
        // Regressão: steers mode=queue pendentes quando a run termina por um
        // caminho que não passa pelo "ficaria ociosa" do tool loop (teto de
        // steps, veto de budget, falha) morriam órfãs e eram expurgadas —
        // a fila prometia "enviar quando a tarefa concluir" e descartava
        // a mensagem em silêncio.
        var auth = await SignUpAsync("QueueDrain1", "queued1@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync(
            [new ChatMessageModel("m1", "user", "oi", null, 100)]);

        var runId = $"run-{Guid.NewGuid():N}";
        using (var seed = _factory.Services.CreateScope())
        {
            var seedDb = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            seedDb.ChatRuns.Add(new ChatRun
            {
                Id = runId, ChatId = chat.Id, UserId = auth.User.Id,
                Model = "llama3", Status = ChatRunStatus.Failed,
                RequestJson = """{"model":"llama3","messages":[]}""",
                CreatedAt = 1,
            });
            seedDb.ChatRunSteers.Add(new ChatRunSteer
            {
                RunId = runId, ChatId = chat.Id, Content = "faz Y depois",
                Mode = "queue", Status = "pending", Timestamp = 10,
            });
            await seedDb.SaveChangesAsync();
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var executor = scope.ServiceProvider
                .GetRequiredService<Runs.ChatRunExecutor>();
            var run = await db.ChatRuns.FindAsync(runId);
            await executor.DrainQueuedSteersAsync(run!);
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var steer = await db.ChatRunSteers.SingleAsync(s => s.RunId == runId);
            Assert.That(steer.Status, Is.EqualTo("promoted"));

            var contents = await db.Chats.Where(c => c.Id == chat.Id)
                .SelectMany(c => c.Messages)
                .Select(m => new { m.Role, m.Content })
                .ToListAsync();
            Assert.That(
                contents.Any(m => m.Role == "user" && m.Content == "faz Y depois"),
                Is.True, "o conteúdo queued devia virar mensagem user no chat");

            var child = await db.ChatRuns
                .Where(r => r.ParentRunId == runId)
                .SingleOrDefaultAsync();
            Assert.That(child, Is.Not.Null,
                "o drain devia enfileirar uma run filha respondendo ao queued");
        }
    }

    [Test]
    public async Task QueueSteer_RunFilhaHerdaConstraintsDoAgente()
    {
        // Continuação de uma run de command agent é a mesma execução
        // lógica: stricttools/spawns/depth/steps não podem sumir no drain —
        // sem stricttools o fusion reabriria o contrato read-only.
        var auth = await SignUpAsync("QueueDrain3", "queued3@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync(
            [new ChatMessageModel("m1", "user", "oi", null, 100)]);

        var runId = $"run-{Guid.NewGuid():N}";
        using (var seed = _factory.Services.CreateScope())
        {
            var seedDb = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            seedDb.ChatRuns.Add(new ChatRun
            {
                Id = runId, ChatId = chat.Id, UserId = auth.User.Id,
                Model = "fusion:gpt-mock-2>gpt-mock", Status = ChatRunStatus.Failed,
                RequestJson = """{"model":"fusion:gpt-mock-2>gpt-mock","messages":[]}""",
                CreatedAt = 1,
            });
            seedDb.ChatRunSteers.Add(new ChatRunSteer
            {
                RunId = runId, ChatId = chat.Id, Content = "continua",
                Mode = "queue", Status = "pending", Timestamp = 10,
            });
            await seedDb.SaveChangesAsync();
            var config = seed.ServiceProvider.GetRequiredService<ConfigService>();
            await config.SetAsync($"r:{runId}:agent.stricttools", true, CancellationToken.None);
            await config.SetAsync($"r:{runId}:agent.spawns", "security-appsec", CancellationToken.None);
            await config.SetAsync($"r:{runId}:agent.depth", 1, CancellationToken.None);
            await config.SetAsync($"r:{runId}:agent.steps", 5, CancellationToken.None);
            await config.SetAsync($"r:{runId}:agent.fork", true, CancellationToken.None);
            await config.SetAsync($"r:{runId}:agent.maxtier", 2, CancellationToken.None);
        }

        string childId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var executor = scope.ServiceProvider
                .GetRequiredService<Runs.ChatRunExecutor>();
            var run = await db.ChatRuns.FindAsync(runId);
            await executor.DrainQueuedSteersAsync(run!);
            childId = (await db.ChatRuns.SingleAsync(r => r.ParentRunId == runId)).Id;
        }

        using var check = _factory.Services.CreateScope();
        var checkConfig = check.ServiceProvider.GetRequiredService<ConfigService>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await checkConfig.GetAsync<bool?>(
                $"r:{childId}:agent.stricttools", null, CancellationToken.None), Is.True);
            Assert.That(await checkConfig.GetAsync<string?>(
                $"r:{childId}:agent.spawns", null, CancellationToken.None),
                Is.EqualTo("security-appsec"));
            Assert.That(await checkConfig.GetAsync<int?>(
                $"r:{childId}:agent.depth", null, CancellationToken.None), Is.EqualTo(1));
            Assert.That(await checkConfig.GetAsync<int?>(
                $"r:{childId}:agent.steps", null, CancellationToken.None), Is.EqualTo(5));
            Assert.That(await checkConfig.GetAsync<bool?>(
                $"r:{childId}:agent.fork", null, CancellationToken.None), Is.True);
            Assert.That(await checkConfig.GetAsync<int?>(
                $"r:{childId}:agent.maxtier", null, CancellationToken.None), Is.EqualTo(2));
        }
    }

    [Test]
    public async Task QueueSteer_RunFilhaSoPersisteDepoisDasConstraints()
    {
        // A filha só pode virar row recuperável depois que as constraints do
        // agente já existem — caso contrário um restart na janela reenfileira
        // o prompt/modelo do agente sem stricttools/spawns.
        var auth = await SignUpAsync("QueueDrain4", "queued4@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync(
            [new ChatMessageModel("m1", "user", "oi", null, 100)]);
        const string runId = "run-constraint-order";

        using (var seed = _factory.Services.CreateScope())
        {
            var seedDb = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            seedDb.ChatRuns.Add(new ChatRun
            {
                Id = runId, ChatId = chat.Id, UserId = auth.User.Id,
                Model = "llama3", Status = ChatRunStatus.Failed,
                RequestJson = """{"model":"llama3","messages":[]}""",
                CreatedAt = 1,
            });
            seedDb.ChatRunSteers.Add(new ChatRunSteer
            {
                RunId = runId, ChatId = chat.Id, Content = "continua",
                Mode = "queue", Status = "pending", Timestamp = 10,
            });
            await seedDb.SaveChangesAsync();
            var config = seed.ServiceProvider.GetRequiredService<ConfigService>();
            await config.SetAsync($"r:{runId}:agent.steps", 5, CancellationToken.None);
            await seedDb.Database.ExecuteSqlRawAsync(
                """
                CREATE TRIGGER require_child_agent_constraints
                BEFORE INSERT ON ChatRuns
                WHEN NEW.ParentRunId = 'run-constraint-order'
                  AND NOT EXISTS (
                    SELECT 1 FROM ConfigEntries
                    WHERE Key = 'r:' || NEW.Id || ':agent.steps'
                  )
                BEGIN
                    SELECT RAISE(FAIL, 'missing child constraints');
                END
                """);
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var executor = scope.ServiceProvider
                .GetRequiredService<Runs.ChatRunExecutor>();
            var run = await db.ChatRuns.FindAsync(runId);
            await executor.DrainQueuedSteersAsync(run!);
        }

        using var check = _factory.Services.CreateScope();
        var checkDb = check.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.That(await checkDb.ChatRuns.CountAsync(r => r.ParentRunId == runId),
            Is.EqualTo(1));
    }

    [Test]
    public async Task QueueSteer_RunStopped_ViraCancelledSemRunFilha()
    {
        // Halt explícito é absoluto: run stopped não dispara run nova — o
        // steer pending é marcado cancelled em vez de ficar órfão pra sempre.
        var auth = await SignUpAsync("QueueDrain2", "queued2@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync(
            [new ChatMessageModel("m1", "user", "oi", null, 100)]);

        var runId = $"run-{Guid.NewGuid():N}";
        using (var seed = _factory.Services.CreateScope())
        {
            var seedDb = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            seedDb.ChatRuns.Add(new ChatRun
            {
                Id = runId, ChatId = chat.Id, UserId = auth.User.Id,
                Model = "llama3", Status = ChatRunStatus.Stopped,
                RequestJson = """{"model":"llama3","messages":[]}""",
                CreatedAt = 1,
            });
            seedDb.ChatRunSteers.Add(new ChatRunSteer
            {
                RunId = runId, ChatId = chat.Id, Content = "não roda",
                Mode = "queue", Status = "pending", Timestamp = 10,
            });
            await seedDb.SaveChangesAsync();
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var executor = scope.ServiceProvider
                .GetRequiredService<Runs.ChatRunExecutor>();
            var run = await db.ChatRuns.FindAsync(runId);
            await executor.DrainQueuedSteersAsync(run!);
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var steer = await db.ChatRunSteers.SingleAsync(s => s.RunId == runId);
            Assert.That(steer.Status, Is.EqualTo("cancelled"));
            var childCount = await db.ChatRuns
                .CountAsync(r => r.ParentRunId == runId);
            Assert.That(childCount, Is.Zero);
        }
    }

    /// <summary>Seed de run num status arbitrário sem passar pelo dispatcher.</summary>
    private async Task<string> SeedRunAsync(
        string chatId, string userId, string status)
    {
        var runId = $"run-{Guid.NewGuid():N}";
        using var seed = _factory.Services.CreateScope();
        var db = seed.ServiceProvider.GetRequiredService<AppDbContext>();
        db.ChatRuns.Add(new ChatRun
        {
            Id = runId, ChatId = chatId, UserId = userId,
            Model = "llama3", Status = status, RequestJson = "{}",
            CreatedAt = 1,
            StartedAt = status == ChatRunStatus.Queued ? null : 2,
        });
        await db.SaveChangesAsync();
        return runId;
    }

    [Test]
    public async Task PauseResume_EstadosEIsolamento()
    {
        var auth = await SignUpAsync("PR1", "pr1@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync(
            [new ChatMessageModel("m1", "user", "oi", null, 100)]);

        // Run inexistente → 404 em ambos.
        var pause404 = await _client.PostAsync(
            $"/api/v1/chats/{chat.Id}/runs/nope/pause", null);
        var resume404 = await _client.PostAsync(
            $"/api/v1/chats/{chat.Id}/runs/nope/resume", null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pause404.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(resume404.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        }

        // Run finalizada → pausar/resumir conflitam.
        var done = await SeedRunAsync(chat.Id, auth.User.Id, ChatRunStatus.Completed);
        var pauseDone = await _client.PostAsync(
            $"/api/v1/chats/{chat.Id}/runs/{done}/pause", null);
        var resumeDone = await _client.PostAsync(
            $"/api/v1/chats/{chat.Id}/runs/{done}/resume", null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pauseDone.StatusCode,
                Is.AnyOf(HttpStatusCode.Conflict, HttpStatusCode.BadRequest));
            Assert.That(resumeDone.StatusCode,
                Is.AnyOf(HttpStatusCode.Conflict, HttpStatusCode.BadRequest));
        }

        // Run queued → pause 200; paused (nunca iniciou) → resume volta a queued.
        var queued = await SeedRunAsync(chat.Id, auth.User.Id, ChatRunStatus.Queued);
        var pause = await _client.PostAsync(
            $"/api/v1/chats/{chat.Id}/runs/{queued}/pause", null);
        Assert.That(pause.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await pause.Content.ReadAsStringAsync());
        var pausedBody = await pause.Content
            .ReadFromJsonAsync<ChatRunResponse>();
        Assert.That(pausedBody!.Status, Is.EqualTo("paused"));

        // Resume de run que nunca iniciou → volta a queued (re-enfileira;
        // o dispatcher falha a run "{}" rápido — sem provider).
        var resume = await _client.PostAsync(
            $"/api/v1/chats/{chat.Id}/runs/{queued}/resume", null);
        Assert.That(resume.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await resume.Content.ReadAsStringAsync());

        // SPEC-20261224-run-state-transition-instrumentation RF-001/RF-002:
        // pause/resume vencedores deixam trilha durável estrutural e ordenada.
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var payloads = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == queued && e.Type == "run_state")
            .OrderBy(e => e.Seq)
            .Select(e => e.PayloadJson)
            .ToListAsync();
        Assert.That(payloads, Has.Count.GreaterThanOrEqualTo(2));
        using var pauseEvent = JsonDocument.Parse(payloads[0]);
        using var resumeEvent = JsonDocument.Parse(payloads[1]);
        var losingTransitions = await db.ChatRunEvents.CountAsync(e =>
            e.RunId == done && e.Type == "run_state");
        var pauseFrom = pauseEvent.RootElement.GetProperty("from").GetString();
        var pauseTo = pauseEvent.RootElement.GetProperty("to").GetString();
        var pauseActor = pauseEvent.RootElement.GetProperty("actor").GetString();
        var pauseReason = pauseEvent.RootElement.GetProperty("reason").GetString();
        var pauseCorrelation = pauseEvent.RootElement.GetProperty("correlationId").GetString();
        var resumeFrom = resumeEvent.RootElement.GetProperty("from").GetString();
        var resumeTo = resumeEvent.RootElement.GetProperty("to").GetString();
        var resumeActor = resumeEvent.RootElement.GetProperty("actor").GetString();
        var resumeReason = resumeEvent.RootElement.GetProperty("reason").GetString();
        var resumeCorrelation = resumeEvent.RootElement.GetProperty("correlationId").GetString();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pauseFrom, Is.EqualTo("queued"));
            Assert.That(pauseTo, Is.EqualTo("paused"));
            Assert.That(pauseActor, Is.EqualTo("user"));
            Assert.That(pauseReason, Is.EqualTo("user_pause"));
            Assert.That(pauseCorrelation, Is.EqualTo(queued));
            Assert.That(resumeFrom, Is.EqualTo("paused"));
            Assert.That(resumeTo, Is.EqualTo("queued"));
            Assert.That(resumeActor, Is.EqualTo("user"));
            Assert.That(resumeReason, Is.EqualTo("user_resume"));
            Assert.That(resumeCorrelation, Is.EqualTo(queued));
            Assert.That(losingTransitions,
                Is.Zero, "pause/resume perdedores não podem fabricar transição");
        }
    }

    [Test]
    public async Task DecideApproval_ValidacoesEStatus()
    {
        var auth = await SignUpAsync("DA1", "da1@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync(
            [new ChatMessageModel("m1", "user", "oi", null, 100)]);
        var runId = await SeedRunAsync(chat.Id, auth.User.Id, ChatRunStatus.Running);

        // Decision inválida → 400.
        var badDecision = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/runs/{runId}/approvals/c1",
            new { decision = "talvez" });
        Assert.That(badDecision.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        // Mensagem acima de 2KB → 400.
        var tooLong = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/runs/{runId}/approvals/c1",
            new { decision = "deny", message = new string('x', 2100) });
        Assert.That(tooLong.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        // Run inexistente → 404 (decision válida para passar do primeiro gate).
        var notFound = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/runs/nope/approvals/c1",
            new { decision = "approve" });
        Assert.That(notFound.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        // Run finalizada → 410 Gone.
        var done = await SeedRunAsync(chat.Id, auth.User.Id, ChatRunStatus.Failed);
        var gone = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/runs/{done}/approvals/c1",
            new { decision = "approve" });
        Assert.That((int)gone.StatusCode, Is.EqualTo(410));

        // Chat de outro usuário → 404 mesmo com run viva.
        var outro = await SignUpAsync("DA2", "da2@runs.local");
        UseToken(outro.Token);
        var alien = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/runs/{runId}/approvals/c1",
            new { decision = "approve" });
        Assert.That(alien.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        // SPEC-20261218-fewer-permission-prompts RF-001: validação, run
        // finalizada/inexistente ou call não pendente nunca geram auditoria.
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.That(db.ChatRunEvents.Count(e =>
            (e.RunId == runId || e.RunId == done)
            && e.Type == PermissionPromptSuggestionService.ApprovalDecisionType),
            Is.Zero);
    }

    [Test]
    public async Task RunDiff_RunInexistente_NotFound()
    {
        var auth = await SignUpAsync("RD1", "rd1@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync([]);

        var diff = await _client.GetAsync(
            $"/api/v1/chats/{chat.Id}/runs/nope/diff");
        Assert.That(diff.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        // Run sem worktree vinculado → resposta de erro/vazio, nunca 500.
        var runId = await SeedRunAsync(chat.Id, auth.User.Id, ChatRunStatus.Running);
        var noTree = await _client.GetAsync(
            $"/api/v1/chats/{chat.Id}/runs/{runId}/diff");
        Assert.That((int)noTree.StatusCode, Is.LessThan(500));
    }

    // ---------- commands-v2: enqueue via Command/CommandArgs ----------

    [Test]
    public async Task Enqueue_ComandoInexistente_404()
    {
        var auth = await SignUpAsync("CX", "cx@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync([]);

        var res = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/messages",
            new EnqueueChatRunRequest("oi", "llama3", Command: "zz-inexistente"));
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task Enqueue_ComandoAgentInvalido_400()
    {
        var auth = await SignUpAsync("CY", "cy@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync([]);
        var cmdDir = Path.Join(TestHomeIsolation.Home, ".agents", "commands");
        Directory.CreateDirectory(cmdDir);
        File.WriteAllText(Path.Join(cmdDir, "zz-badagent.md"),
            "---\nagent: zz-fantasma\n---\ncorpo\n");
        SkillDiscoveryService.Invalidate("");
        try
        {
            var res = await _client.PostAsJsonAsync(
                $"/api/v1/chats/{chat.Id}/messages",
                new EnqueueChatRunRequest("oi", "llama3", Command: "zz-badagent"));
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest),
                await res.Content.ReadAsStringAsync());
        }
        finally
        {
            File.Delete(Path.Join(cmdDir, "zz-badagent.md"));
            SkillDiscoveryService.Invalidate("");
        }
    }

    [Test]
    public async Task Enqueue_ComCommand_ExpandePromptNoServidor()
    {
        var auth = await SignUpAsync("CZ", "cz@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync([]);
        var cmdDir = Path.Join(TestHomeIsolation.Home, ".agents", "commands");
        Directory.CreateDirectory(cmdDir);
        File.WriteAllText(Path.Join(cmdDir, "zz-fix.md"),
            "---\nagent: build\n---\nCorrija $ARGUMENTS\n");
        SkillDiscoveryService.Invalidate("");
        try
        {
            var res = await _client.PostAsJsonAsync(
                $"/api/v1/chats/{chat.Id}/messages",
                new EnqueueChatRunRequest(
                    "texto ignorado", "llama3",
                    Command: "zz-fix", CommandArgs: "o bug"));
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
                await res.Content.ReadAsStringAsync());

            // O servidor expande o template — a mensagem persistida mostra
            // o texto final, não o content enviado pelo cliente.
            var detalhe = await _client.GetFromJsonAsync<ChatResponse>(
                $"/api/v1/chats/{chat.Id}");
            var userMsg = detalhe!.Messages.LastOrDefault(m => m.Role == "user");
            Assert.That(userMsg?.Content, Is.EqualTo("Corrija o bug"));
        }
        finally
        {
            File.Delete(Path.Join(cmdDir, "zz-fix.md"));
            SkillDiscoveryService.Invalidate("");
        }
    }

    [Test]
    public async Task Enqueue_ComAgentSteps_GravaConstraintsEmKv()
    {
        var auth = await SignUpAsync("CS", "cs2@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync([]);
        var cmdDir = Path.Join(TestHomeIsolation.Home, ".agents", "commands");
        var agentDir = Path.Join(TestInfra.IsolatedHome, ".agents", "agents");
        Directory.CreateDirectory(cmdDir);
        Directory.CreateDirectory(agentDir);
        File.WriteAllText(Path.Join(cmdDir, "zz-steps.md"),
            "---\nagent: zz-steps\n---\nRode $ARGUMENTS\n");
        File.WriteAllText(Path.Join(agentDir, "zz-steps.agent.md"),
            "---\nname: zz-steps\ndescription: t\nsteps: 7\nmaxDepth: 2\nspawns: [filho-a]\n---\nVocê é um agente.\n");
        SkillDiscoveryService.Invalidate("");
        try
        {
            var res = await _client.PostAsJsonAsync(
                $"/api/v1/chats/{chat.Id}/messages",
                new EnqueueChatRunRequest(
                    "x", "llama3", Command: "zz-steps", CommandArgs: "tarefa y"));
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
                await res.Content.ReadAsStringAsync());
            var mae = (await res.Content
                .ReadFromJsonAsync<ChatRunResponse>())!;

            using var scope = _factory.Services.CreateScope();
            var config = scope.ServiceProvider
                .GetRequiredService<ConfigService>();
            var steps = await config.GetAsync<int?>(
                $"r:{mae.Id}:agent.steps", null, CancellationToken.None);
            // Constraints do helper extraído (S3776 slice): spawns/depth
            // também entram no contrato kv da run.
            var depth = await config.GetAsync<int?>(
                $"r:{mae.Id}:agent.depth", null, CancellationToken.None);
            var spawns = await config.GetAsync<string?>(
                $"r:{mae.Id}:agent.spawns", null, CancellationToken.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(steps, Is.EqualTo(7));
                Assert.That(depth, Is.EqualTo(2));
                Assert.That(spawns, Is.EqualTo("filho-a"));
            }
        }
        finally
        {
            File.Delete(Path.Join(cmdDir, "zz-steps.md"));
            File.Delete(Path.Join(agentDir, "zz-steps.agent.md"));
            SkillDiscoveryService.Invalidate("");
        }
    }

    [Test]
    public async Task Enqueue_ComSubagent_SpawnaRunFilha()
    {
        var auth = await SignUpAsync("CS", "cs@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync([]);
        var cmdDir = Path.Join(TestHomeIsolation.Home, ".agents", "commands");
        Directory.CreateDirectory(cmdDir);
        File.WriteAllText(Path.Join(cmdDir, "zz-sub.md"),
            "---\nsubagent: true\n---\nFaça $ARGUMENTS\n");
        SkillDiscoveryService.Invalidate("");
        try
        {
            var res = await _client.PostAsJsonAsync(
                $"/api/v1/chats/{chat.Id}/messages",
                new EnqueueChatRunRequest(
                    "x", "llama3", Command: "zz-sub", CommandArgs: "tarefa y"));
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
                await res.Content.ReadAsStringAsync());
            var mae = (await res.Content
                .ReadFromJsonAsync<ChatRunResponse>())!;

            // A run-mãe só enfileira a filha e completa (sem provider).
            var final = await AguardarFinalAsync(chat.Id, mae.Id);
            Assert.That(final.Status, Is.EqualTo(ChatRunStatus.Completed));

            // Chat filho "cmd-subagent:" + run filha com ParentRunId da mãe.
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var filho = await db.Chats.AsNoTracking()
                .FirstOrDefaultAsync(c => c.ParentChatId == chat.Id);
            Assert.That(filho, Is.Not.Null);
            Assert.That(filho!.Title, Does.StartWith("cmd-subagent:"));
            var filha = await db.ChatRuns.AsNoTracking()
                .FirstOrDefaultAsync(r => r.ParentRunId == mae.Id);
            Assert.That(filha, Is.Not.Null);
        }
        finally
        {
            File.Delete(Path.Join(cmdDir, "zz-sub.md"));
            SkillDiscoveryService.Invalidate("");
        }
    }

    [Test]
    public async Task Enqueue_ComAgentDefToolsBare_SerializaIdsBuiltinResolviveis()
    {
        var auth = await SignUpAsync("CT", "ct@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync([]);
        var cmdDir = Path.Join(TestHomeIsolation.Home, ".agents", "commands");
        var agentDir = Path.Join(TestInfra.IsolatedHome, ".agents", "agents");
        Directory.CreateDirectory(cmdDir);
        Directory.CreateDirectory(agentDir);
        await File.WriteAllTextAsync(Path.Join(agentDir, "zz-tools.agent.md"),
            "---\nname: zz-tools\ndescription: helper\ntools: [file_read, review_context]\n---\nPrompt do helper.");
        await File.WriteAllTextAsync(Path.Join(cmdDir, "zz-tools.md"),
            "---\nagent: zz-tools\n---\nRode $ARGUMENTS\n");
        SkillDiscoveryService.Invalidate("");
        try
        {
            var res = await _client.PostAsJsonAsync(
                $"/api/v1/chats/{chat.Id}/messages",
                new EnqueueChatRunRequest(
                    "x", "llama3", Command: "zz-tools", CommandArgs: "isto"));
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
                await res.Content.ReadAsStringAsync());
            var run = (await res.Content
                .ReadFromJsonAsync<ChatRunResponse>())!;

            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var stored = await db.ChatRuns.AsNoTracking()
                .Where(r => r.Id == run.Id)
                .Select(r => r.RequestJson)
                .SingleAsync();
            using var json = JsonDocument.Parse(stored);
            List<string?> toolIds = [.. json.RootElement.GetProperty("toolIds")
                .EnumerateArray().Select(e => e.GetString())];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(toolIds, Does.Contain("builtin:file_read"));
                Assert.That(toolIds, Does.Contain("builtin:review_context"));
                Assert.That(toolIds, Does.Not.Contain("file_read"));
                Assert.That(toolIds, Does.Not.Contain("review_context"));
            }
        }
        finally
        {
            File.Delete(Path.Join(cmdDir, "zz-tools.md"));
            File.Delete(Path.Join(agentDir, "zz-tools.agent.md"));
            SkillDiscoveryService.Invalidate("");
        }
    }

    [Test]
    public async Task Enqueue_ComAgentDefToolsForaDeBuiltin_SelecaoDoUsuarioVence()
    {
        var auth = await SignUpAsync("CI", "ci@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync([]);
        var cmdDir = Path.Join(TestHomeIsolation.Home, ".agents", "commands");
        var agentDir = Path.Join(TestInfra.IsolatedHome, ".agents", "agents");
        Directory.CreateDirectory(cmdDir);
        Directory.CreateDirectory(agentDir);
        await File.WriteAllTextAsync(Path.Join(agentDir, "zz-readonly.agent.md"),
            "---\nname: zz-readonly\ndescription: helper\ntools: [file_read]\n---\nPrompt do helper.");
        await File.WriteAllTextAsync(Path.Join(cmdDir, "zz-readonly.md"),
            "---\nagent: zz-readonly\n---\nRode $ARGUMENTS\n");
        SkillDiscoveryService.Invalidate("");
        try
        {
            var res = await _client.PostAsJsonAsync(
                $"/api/v1/chats/{chat.Id}/messages",
                new EnqueueChatRunRequest(
                    "x", "llama3", ToolIds: ["builtin:file_write"],
                    Command: "zz-readonly", CommandArgs: "isto"));
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
                await res.Content.ReadAsStringAsync());
            var run = (await res.Content
                .ReadFromJsonAsync<ChatRunResponse>())!;

            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var stored = await db.ChatRuns.AsNoTracking()
                .Where(r => r.Id == run.Id)
                .Select(r => r.RequestJson)
                .SingleAsync();
            using var json = JsonDocument.Parse(stored);
            List<string?> toolIds = [.. json.RootElement.GetProperty("toolIds")
                .EnumerateArray().Select(e => e.GetString())];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(toolIds, Does.Contain("builtin:file_write"));
                Assert.That(toolIds, Does.Not.Contain("builtin:file_read"));
            }
        }
        finally
        {
            File.Delete(Path.Join(cmdDir, "zz-readonly.md"));
            File.Delete(Path.Join(agentDir, "zz-readonly.agent.md"));
            SkillDiscoveryService.Invalidate("");
        }
    }

    [Test]
    public async Task Enqueue_BuiltinReview_RestrictsToOrchestratorReadOnlyTools()
    {
        var auth = await SignUpAsync("RV", "rv@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync([]);

        var res = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/messages",
            new EnqueueChatRunRequest(
                "x", "llama3", ToolIds: ["builtin:file_write"],
                Command: "review", CommandArgs: "standard o diff"));
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
            await res.Content.ReadAsStringAsync());
        var run = (await res.Content
            .ReadFromJsonAsync<ChatRunResponse>())!;

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.ChatRuns.AsNoTracking()
            .Where(r => r.Id == run.Id)
            .Select(r => r.RequestJson)
            .SingleAsync();
        var request = JsonSerializer.Deserialize<ChatCompletionRequest>(stored,
            CachedJsonSerializerOptions)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.ToolIds, Does.Contain("builtin:review_context"));
            Assert.That(request.ToolIds, Does.Contain("builtin:delegate_task"));
            Assert.That(request.ToolIds, Does.Not.Contain("builtin:file_write"));
            Assert.That(request.ToolIds, Does.Not.Contain("builtin:file_edit"));
            Assert.That(request.ToolIds, Does.Not.Contain("builtin:shell_exec"));
        }
    }

    [Test]
    public async Task Enqueue_BuiltinSecurityReview_RestrictsToOrchestratorReadOnlyTools()
    {
        var auth = await SignUpAsync("SR", "sr@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync([]);

        var res = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/messages",
            new EnqueueChatRunRequest(
                "x", "llama3", ToolIds: ["builtin:file_write", "builtin:shell_exec"],
                Command: "security-review", CommandArgs: "standard o diff"));
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
            await res.Content.ReadAsStringAsync());
        var run = (await res.Content
            .ReadFromJsonAsync<ChatRunResponse>())!;

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.ChatRuns.AsNoTracking()
            .Where(r => r.Id == run.Id)
            .Select(r => r.RequestJson)
            .SingleAsync();
        var request = JsonSerializer.Deserialize<ChatCompletionRequest>(stored,
            CachedJsonSerializerOptions)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.ToolIds, Does.Contain("builtin:review_context"));
            Assert.That(request.ToolIds, Does.Contain("builtin:delegate_task"));
            Assert.That(request.ToolIds, Does.Not.Contain("builtin:file_write"));
            Assert.That(request.ToolIds, Does.Not.Contain("builtin:file_edit"));
            Assert.That(request.ToolIds, Does.Not.Contain("builtin:shell_exec"));
            Assert.That(request.ToolIds, Does.Not.Contain("builtin:apply_patch"));
        }
    }

    [Test]
    public async Task Enqueue_BuiltinEvalBuilder_RestrictsToControlledEvalTools()
    {
        var auth = await SignUpAsync("EB", "eb@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync([]);

        var res = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/messages",
            new EnqueueChatRunRequest(
                "x", "llama3", ToolIds: ["builtin:file_write", "builtin:shell_exec"],
                Command: "eval-builder", CommandArgs: "PRs recentes"));
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
            await res.Content.ReadAsStringAsync());
        var run = (await res.Content
            .ReadFromJsonAsync<ChatRunResponse>())!;

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.ChatRuns.AsNoTracking()
            .Where(r => r.Id == run.Id)
            .Select(r => r.RequestJson)
            .SingleAsync();
        var request = JsonSerializer.Deserialize<ChatCompletionRequest>(stored,
            CachedJsonSerializerOptions)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.ToolIds, Does.Contain("builtin:eval_harness"));
            Assert.That(request.ToolIds, Does.Contain("builtin:ask_user"));
            Assert.That(request.ToolIds, Does.Contain("builtin:review_context"));
            Assert.That(request.ToolIds, Does.Not.Contain("builtin:file_write"));
            Assert.That(request.ToolIds, Does.Not.Contain("builtin:file_edit"));
            Assert.That(request.ToolIds, Does.Not.Contain("builtin:apply_patch"));
            Assert.That(request.ToolIds, Does.Not.Contain("builtin:shell_exec"));
            Assert.That(request.ToolIds, Does.Not.Contain("builtin:delegate_task"));
        }
    }


    [Test]
    public async Task Enqueue_BuiltinGoal_AdicionaGoalSemRestringirToolsEscolhidas()
    {
        var auth = await SignUpAsync("GO", "go@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync([]);

        var res = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/messages",
            new EnqueueChatRunRequest(
                "x", "llama3", ToolIds: ["builtin:shell_exec"],
                Command: "goal", CommandArgs: "deixar build verde"));
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
            await res.Content.ReadAsStringAsync());
        var run = (await res.Content
            .ReadFromJsonAsync<ChatRunResponse>())!;

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.ChatRuns.AsNoTracking()
            .Where(r => r.Id == run.Id)
            .Select(r => r.RequestJson)
            .SingleAsync();
        var request = JsonSerializer.Deserialize<ChatCompletionRequest>(stored,
            CachedJsonSerializerOptions)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.ToolIds, Does.Contain("builtin:goal"));
            Assert.That(request.ToolIds, Does.Contain("builtin:shell_exec"),
                "required-tools do command é aditivo — não pode virar uma allowlist restritiva.");
        }
    }

    [Test]
    public async Task Enqueue_BuiltinShipSteward_RestrictsToApprovalFirstScmTools()
    {
        var auth = await SignUpAsync("SS", "ss@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync([]);

        var shipRes = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/messages",
            new EnqueueChatRunRequest(
                "x", "llama3", ToolIds: ["builtin:shell_exec"],
                Command: "ship", CommandArgs: "entregar a mudança"));
        Assert.That(shipRes.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
            await shipRes.Content.ReadAsStringAsync());
        var shipRun = (await shipRes.Content
            .ReadFromJsonAsync<ChatRunResponse>())!;

        var stewardRes = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chat.Id}/messages",
            new EnqueueChatRunRequest(
                "x", "llama3", ToolIds: ["builtin:shell_exec", "builtin:delegate_task"],
                Command: "steward", CommandArgs: "PR 945"));
        Assert.That(stewardRes.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
            await stewardRes.Content.ReadAsStringAsync());
        var stewardRun = (await stewardRes.Content
            .ReadFromJsonAsync<ChatRunResponse>())!;

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.ChatRuns.AsNoTracking()
            .Where(r => r.Id == shipRun.Id || r.Id == stewardRun.Id)
            .Select(r => new { r.Id, r.RequestJson })
            .ToListAsync();
        var requests = stored.ToDictionary(
            r => r.Id,
            r => JsonSerializer.Deserialize<ChatCompletionRequest>(r.RequestJson,
                CachedJsonSerializerOptions)!);

        var ship = requests[shipRun.Id];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ship.ToolIds, Does.Contain("builtin:delivery_scm"));
            Assert.That(ship.ToolIds, Does.Contain("builtin:delivery_validate"));
            Assert.That(ship.ToolIds, Does.Contain("builtin:ask_user"));
            Assert.That(ship.ToolIds, Does.Not.Contain("builtin:shell_exec"));
            Assert.That(ship.ToolIds, Does.Not.Contain("builtin:file_write"));
            Assert.That(ship.ToolIds, Does.Not.Contain("builtin:file_edit"));
            Assert.That(ship.ToolIds, Does.Not.Contain("builtin:apply_patch"));
            Assert.That(ship.ToolIds, Does.Not.Contain("builtin:delegate_task"));
        }

        var steward = requests[stewardRun.Id];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(steward.ToolIds, Does.Contain("builtin:delivery_scm"));
            Assert.That(steward.ToolIds, Does.Contain("builtin:delivery_validate"));
            Assert.That(steward.ToolIds, Does.Contain("builtin:file_write"));
            Assert.That(steward.ToolIds, Does.Contain("builtin:file_edit"));
            Assert.That(steward.ToolIds, Does.Contain("builtin:apply_patch"));
            Assert.That(steward.ToolIds, Does.Contain("builtin:gh_comment"));
            Assert.That(steward.ToolIds, Does.Not.Contain("builtin:shell_exec"));
            Assert.That(steward.ToolIds, Does.Not.Contain("builtin:delegate_task"));
        }
    }

    [Test]
    public async Task Enqueue_ComAgentDef_AplicaOverrideDeAgente()
    {
        var auth = await SignUpAsync("CA", "ca@runs.local");
        UseToken(auth.Token);
        var chat = await CriarChatAsync([]);
        var cmdDir = Path.Join(TestHomeIsolation.Home, ".agents", "commands");
        var agentDir = Path.Join(TestInfra.IsolatedHome, ".agents", "agents");
        Directory.CreateDirectory(cmdDir);
        Directory.CreateDirectory(agentDir);
        File.WriteAllText(Path.Join(agentDir, "zz-helper.agent.md"),
            "---\nname: zz-helper\ndescription: helper\n---\nPrompt do helper.");
        File.WriteAllText(Path.Join(cmdDir, "zz-agent.md"),
            "---\nagent: zz-helper\n---\nRode $ARGUMENTS\n");
        SkillDiscoveryService.Invalidate("");
        try
        {
            var res = await _client.PostAsJsonAsync(
                $"/api/v1/chats/{chat.Id}/messages",
                new EnqueueChatRunRequest(
                    "x", "llama3", Command: "zz-agent", CommandArgs: "isto"));
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
                await res.Content.ReadAsStringAsync());
            var run = (await res.Content
                .ReadFromJsonAsync<ChatRunResponse>())!;

            // O executor resolve o agente declarado e falha só no provider.
            var final = await AguardarFinalAsync(chat.Id, run.Id);
            Assert.That(final.Status, Is.EqualTo(ChatRunStatus.Failed));
        }
        finally
        {
            File.Delete(Path.Join(cmdDir, "zz-agent.md"));
            File.Delete(Path.Join(agentDir, "zz-helper.agent.md"));
            SkillDiscoveryService.Invalidate("");
        }
    }
}
