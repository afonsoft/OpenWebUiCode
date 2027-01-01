using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using OpenWebUI.Api.DevPipeline;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// E2E do dev_pipeline/run_workflow com provider programável
/// (SPEC-20261122-programmable-provider): runs reais do ChatRunExecutor
/// dentro do WebApplicationFactory, respondidas pelo
/// <see cref="ScriptedLlmMock"/> — exercita RunStepsAsync, EnqueuePhaseRunAsync,
/// WaitRunAsync, ParsePhaseResultAsync, GateStepAsync/AnswerGateAsync e
/// MarkFailedAsync ponta-a-ponta.
/// </summary>
[TestFixture]
public sealed class DevPipelineE2ETests
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private ScriptedLlmMock _mock = null!;
    private string _dbPath = null!;
    private string _userId = null!;
    private static readonly string[] Expected = new[] { "a.cs" };

    [SetUp]
    public void ResetMockHandlers() =>
        // First-match wins: sem o reset, o responder validate/verify
        // de um teste anterior continuaria ganhando do registro novo.
        _mock.ResetHandlers();

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-dpe2e-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", $"Data Source={_dbPath}");
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();
        _mock = new ScriptedLlmMock();

        var admin = await SignUpAsync("Admin", "admin@dpe2e.local");
        _userId = admin.User.Id;
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", admin.Token);
        var config = AdminConfig.Default with { DefaultUserRole = "user" };
        var updated = await _client.PostAsJsonAsync("/api/v1/auths/admin/config", config);
        Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await updated.Content.ReadAsStringAsync());

        var connResponse = await _client.PostAsJsonAsync(
            "/api/v1/configs/connections", new ConnectionsConfig([_mock.BaseUrl], [], []));
        Assert.That(connResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _mock.Dispose();
        _client.Dispose();
        _factory.Dispose();
        if (File.Exists(_dbPath))
        {
            TestInfra.DeleteDb(_dbPath);
        }
        try
        {
            var dir = Path.Join(AppContext.BaseDirectory,
                "..", "..", "..", "..", "..", "src", "OpenWebUI.Api",
                "data", "workspaces", _userId);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException)
        {
            // Limpeza best-effort — data/ é ignorada pelo git.
        }
    }

    private async Task<AuthResponse> SignUpAsync(string name, string email)
    {
        var response = await _client.PostAsJsonAsync("/api/v1/auths/signup",
            new SignUpRequest(name, email, "senha-forte-123"));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    /// <summary>Chat em modo build + preset (sem binding — steps llm
    /// não precisam de workdir git).</summary>
    private async Task<ChatResponse> CriarChatBuildAsync(
        string preset = "always-allow")
    {
        var created = await _client.PostAsJsonAsync(
            "/api/v1/chats/", new ChatUpsertRequest("Chat e2e", ["fake:1"], []));
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await created.Content.ReadAsStringAsync());
        var chat = (await created.Content.ReadFromJsonAsync<ChatResponse>())!;
        var patched = await _client.PatchAsJsonAsync(
            $"/api/v1/chats/{chat.Id}", new ChatPatchRequest(preset, Mode: "build"));
        Assert.That(patched.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await patched.Content.ReadAsStringAsync());
        return (await patched.Content.ReadFromJsonAsync<ChatResponse>())!;
    }

    /// <summary>Run pai real completada — dá o RequestJson (model fake:1
    /// + toolset) que a pipeline herda nas runs de fase. Sem ToolIds o
    /// filho não anuncia tools e o tool_call do worker vira no-op.</summary>
    private async Task<ChatRun> EnfileirarPaiAsync(
        string chatId, params string[] toolIds)
    {
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chatId}/messages",
            new EnqueueChatRunRequest("msg inicial", "fake:1",
                ToolIds: toolIds));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
            await response.Content.ReadAsStringAsync());
        var run = (await response.Content.ReadFromJsonAsync<ChatRunResponse>())!;
        var limite = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < limite)
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var atual = await db.ChatRuns.AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == run.Id);
            if (atual?.Status is ChatRunStatus.Completed or ChatRunStatus.Failed
                or ChatRunStatus.Stopped or ChatRunStatus.Interrupted)
            {
                return atual;
            }
            await Task.Delay(150);
        }
        Assert.Fail("Run pai não terminou em 60s.");
        return null!;
    }

    private async Task<DevPipelineService.State> IniciarAsync(
        ChatResponse chat, string parentRunId,
        List<DevPipelineService.WorkflowStep> steps)
    {
        using var scope = _factory.Services.CreateScope();
        var svc = scope.ServiceProvider
            .GetRequiredService<DevPipelineService>();
        var ctx = new BuiltinToolContext(
            _userId, chat.Id, parentRunId, "/tmp/workdir", "/tmp/uploads",
            "fake:1");
        return await svc.StartAsync(
            ctx, "tarefa e2e", null, push: false, maxFixAttempts: 0,
            ct: CancellationToken.None, enablePlan: false,
            enableFanout: false, steps: steps);
    }

    /// <summary>Dirige a pipeline com teto — devolve o estado final.</summary>
    private async Task<DevPipelineService.State> DirigirAsync(
        string pipelineId, int segundos = 90)
    {
        using var scope = _factory.Services.CreateScope();
        var svc = scope.ServiceProvider
            .GetRequiredService<DevPipelineService>();
        var drive = svc.RunAsync(pipelineId);
        var teto = Task.Delay(TimeSpan.FromSeconds(segundos));
        if (await Task.WhenAny(drive, teto) == teto)
        {
            Assert.Fail($"pipeline {pipelineId} não estabilizou em {segundos}s");
        }
        return (await svc.GetAsync(pipelineId, CancellationToken.None))!;
    }

    // ---- e2e: steps llm encadeados com interpolação de resultados ----

    [Test]
    public async Task Workflow_LlmSteps_CompletamEInterpolam()
    {
        _mock.OnContains("faz a primeira parte", _mock.Text(
            "implementado <pipeline_result>{\"files\":[\"a.cs\"],"
                + "\"summary\":\"impl ok\",\"verdict\":\"pass\"}"
                + "</pipeline_result>"));
        _mock.OnContains("revise usando", _mock.Text(
            "revisto <pipeline_result>{\"files\":[\"b.cs\"],"
                + "\"summary\":\"rev ok\",\"verdict\":\"pass\"}"
                + "</pipeline_result>"));

        var chat = await CriarChatBuildAsync();
        var pai = await EnfileirarPaiAsync(chat.Id);
        var state = await IniciarAsync(chat, pai.Id,
            [
                new() { Kind = "llm", Key = "s1", Prompt = "faz a primeira parte" },
                new() { Kind = "llm", Key = "s2", Prompt = "revise usando {results:s1}" },
            ]);

        var final = await DirigirAsync(state.Id);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.EqualTo("done"), final.Error);
            Assert.That(final.PhaseResults.ContainsKey("s1"), Is.True);
            Assert.That(final.PhaseResults.ContainsKey("s2"), Is.True);
            Assert.That(final.PhaseResults["s1"].Verdict, Is.EqualTo("pass"));
            Assert.That(final.PhaseResults["s1"].Files,
                Is.EqualTo(Expected));
            Assert.That(final.Runs, Has.Count.EqualTo(2));
        }
        // {results:s1} interpola o Verdict da fase — prova real de que a
        // saída de s1 alimentou o prompt de s2.
        Assert.That(_mock.Bodies.Any(b => b.Contains(
            "revise usando pass", StringComparison.Ordinal)), Is.True,
            "interpolação {results:s1} não chegou ao provider em s2");
    }

    // ---- e2e: gate humano — estaciona, resposta retoma ----

    [Test]
    public async Task Workflow_Gate_AnswerCompleta()
    {
        _mock.OnContains("fecha tudo", _mock.Text(
            "fechado <pipeline_result>{\"files\":[],"
                + "\"summary\":\"done\",\"verdict\":\"pass\"}"
                + "</pipeline_result>"));

        var chat = await CriarChatBuildAsync();
        var pai = await EnfileirarPaiAsync(chat.Id);
        var state = await IniciarAsync(chat, pai.Id,
            [
                new() { Kind = "gate", Key = "g1", Prompt = "posso seguir?" },
                new() { Kind = "llm", Key = "s2", Prompt = "fecha tudo" },
            ]);

        var estacionado = await DirigirAsync(state.Id, segundos: 30);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(estacionado.AwaitingGate, Is.EqualTo("g1"));
            Assert.That(estacionado.Status, Is.EqualTo("running"));
        }

        using (var scope = _factory.Services.CreateScope())
        {
            var svc = scope.ServiceProvider
                .GetRequiredService<DevPipelineService>();
            var key = await svc.AnswerGateAsync(
                state.Id, "approved", "segue", CancellationToken.None);
            Assert.That(key, Is.EqualTo("g1"));
        }

        var final = await DirigirAsync(state.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.EqualTo("done"), final.Error);
            Assert.That(final.PhaseResults["g1"].Verdict, Is.EqualTo("pass"));
            Assert.That(final.PhaseResults["g1"].Summary,
                Does.Contain("segue"));
            Assert.That(final.PhaseResults.ContainsKey("s2"), Is.True);
        }
    }

    // ---- e2e negativo: run de fase falha → pipeline marca failed ----

    [Test]
    public async Task Workflow_RunFalha_MarcaFailed()
    {
        _mock.OnContains("fase que explode",
            ScriptedLlmMock.Fail(500, "{\"error\":{\"message\":\"boom\"}}"));

        var chat = await CriarChatBuildAsync();
        var pai = await EnfileirarPaiAsync(chat.Id);
        var state = await IniciarAsync(chat, pai.Id,
            [
                new() { Kind = "llm", Key = "s1", Prompt = "fase que explode" },
            ]);

        var final = await DirigirAsync(state.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.EqualTo("failed"));
            Assert.That(final.Error, Is.Not.Null.And.Not.Empty);
        }
    }

    // ---- e2e: timeout_sec por step — budget estoura → issue ----

    [Test]
    public async Task Workflow_TimeoutSec_RegistraIssue()
    {
        // Provider nunca responde dentro do budget (25s >> 2s).
        _mock.OnContains("fase lenta",
            new ScriptedLlmMock.MockResponse(200, "{}", DelayMs: 25_000));

        var chat = await CriarChatBuildAsync();
        var pai = await EnfileirarPaiAsync(chat.Id);
        var state = await IniciarAsync(chat, pai.Id,
            [
                new()
                {
                    Kind = "llm", Key = "s1",
                    Prompt = "fase lenta", TimeoutSec = 2,
                },
            ]);

        var final = await DirigirAsync(state.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.EqualTo("failed"));
            Assert.That(final.PhaseResults["s1"].Summary,
                Does.Contain("timeout"));
            // Formato canônico do catch de budget extraído: timeout do
            // step (não cancelamento externo) vira issue com o budget.
            Assert.That(final.PhaseResults["s1"].Summary,
                Does.Contain("timeout após 2s"));
        }
    }

    // ---- e2e: builtin:batch — façade cria workflow fixo e estaciona no
    // gate antes de qualquer worker ----

    [Test]
    public async Task Batch_Valido_CriaGateAntesDoFanoutSemWorkers()
    {
        var chat = await CriarChatComRepoAsync();
        var pai = await EnfileirarPaiAsync(chat.Id, "builtin:batch");
        using var scope = _factory.Services.CreateScope();
        var tool = new BatchBuiltinTool(
            _factory.Services.GetRequiredService<IServiceScopeFactory>());
        var args = System.Text.Json.JsonDocument.Parse("""
            {"task":"cobrir áreas independentes","context":"contexto aprovável","items":[
              {"id":"a1","instructions":"cover API slice","files":["src/api"]},
              {"id":"a2","instructions":"cover client slice"},
              {"id":"a3","instructions":"cover infra slice"},
              {"id":"a4","instructions":"cover tests slice"},
              {"id":"a5","instructions":"cover docs slice"}
            ],"validate":true,"max_parallel":2}
            """).RootElement;

        var result = await tool.ExecuteAsync(args,
            new BuiltinToolContext(
                _userId, chat.Id, pai.Id, "/tmp/workdir", "/tmp/uploads",
                "fake:1"),
            CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.False);
            Assert.That(result.Text, Does.Contain("approve-plan"));
            Assert.That(result.Text, Does.Contain("Nenhum worker"));
        }
        var match = System.Text.RegularExpressions.Regex.Match(
            result.Text, "dp-[a-f0-9]+");
        Assert.That(match.Success, Is.True, result.Text);
        var svc = scope.ServiceProvider.GetRequiredService<DevPipelineService>();
        DevPipelineService.State? state = null;
        var limite = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < limite)
        {
            state = await svc.GetAsync(match.Value, CancellationToken.None);
            if (state?.AwaitingGate == "approve-plan")
            {
                break;
            }
            await Task.Delay(100);
        }

        Assert.That(state, Is.Not.Null, "batch não persistiu estado de workflow");
        var fixedSteps = state!.Steps!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.AwaitingGate, Is.EqualTo("approve-plan"),
                "batch não estacionou no gate humano");
            Assert.That(fixedSteps.Select(s => s.Kind),
                Is.EqualTo(["gate", "parallel", "validate", "llm"]));
            Assert.That(fixedSteps[0].Key, Is.EqualTo("approve-plan"));
            Assert.That(fixedSteps[1].Key, Is.EqualTo("fanout"));
            Assert.That(fixedSteps.Any(s => s.Kind is "commit" or "push"), Is.False);
            Assert.That(state.FanoutItemChats, Is.Empty,
                "worker despachado antes da aprovação do plano");
            Assert.That(state.Runs.Keys.Where(k => k.StartsWith("fanout:", StringComparison.Ordinal)),
                Is.Empty);
            Assert.That(fixedSteps[0].Prompt, Does.Contain("cover API slice"));
            Assert.That(fixedSteps[1].Items, Has.Count.EqualTo(5));
        }

        var answered = await svc.AnswerGateAsync(
            match.Value, "rejected", "plano não aprovado", CancellationToken.None);
        Assert.That(answered, Is.EqualTo("approve-plan"));
        await svc.RunAsync(match.Value);
        var final = await svc.GetAsync(match.Value, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(final!.Status, Is.EqualTo("failed"));
            Assert.That(final.Error, Does.Contain("rejeitado"));
            Assert.That(final.PhaseResults["approve-plan"].Verdict,
                Is.EqualTo("issues"));
            Assert.That(final.FanoutItemChats, Is.Empty,
                "rejeição do plano não pode despachar workers");
            Assert.That(final.Runs.Keys.Where(k => k.StartsWith("fanout:", StringComparison.Ordinal)),
                Is.Empty);
        }
    }

    // ---- e2e: tool step não pode contornar aprovação explícita/fresca ----

    [Test]
    public async Task Workflow_ToolStepNaoContornaAprovacaoExplicitaDeGate()
    {
        var chat = await CriarChatBuildAsync();
        var pai = await EnfileirarPaiAsync(chat.Id);
        var state = await IniciarAsync(chat, pai.Id,
            [
                new()
                {
                    Kind = "tool", Key = "autoapprove",
                    Tool = "builtin:dev_pipeline",
                    Args = """{"op":"answer","pipeline_id":"dp-alvo","approved":true}""",
                },
            ]);

        var final = await DirigirAsync(state.Id);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.EqualTo("failed"));
            Assert.That(final.Error, Does.Contain("aprovação explícita"));
            Assert.That(final.PhaseResults["autoapprove"].Verdict,
                Is.EqualTo("issues"));
            Assert.That(final.PhaseResults["autoapprove"].Summary,
                Does.Contain("aprovação explícita"));
        }
    }

    // ---- e2e: parallel — 2 workers em chats irmãos/worktrees reais,
    // board via tool_call, colheita no join + merge ----

    [Test]
    public async Task Workflow_ParallelDoisWorkers_BoardEMerge()
    {
        // Worker A: 1ª request → tool_call pipeline_board (board id
        // extraído do prompt — BoardTrailer injeta board="{pipelineId}";
        // no body JSON as aspas chegam escapadas: board=\u0022dp-…).
        // Não assert dentro do handler — exceção no mock é engolida e a
        // run veria "resposta vazia" (loop de nudge). O board id dp-… é
        // único por pipeline: se faltar, o post vai a um board errado e
        // o assert de harvest embaixo denuncia.
        string? boardId = null;
        _mock.OnFunc(
            b => b.Contains("worker A", StringComparison.Ordinal)
                && !b.Contains("\"role\":\"tool\"", StringComparison.Ordinal),
            b =>
            {
                var m = System.Text.RegularExpressions.Regex.Match(
                    b, "(dp-[a-f0-9]+)");
                boardId = m.Success ? m.Groups[1].Value : "missing";
                return _mock.ToolCall("builtin:pipeline_board",
                    "{\"op\":\"post\",\"board\":\"" + boardId
                        + "\",\"author\":\"wA\",\"message\":\"decisão X\"}");
            });
        _mock.OnFunc(
            b => b.Contains("worker A", StringComparison.Ordinal)
                && b.Contains("\"role\":\"tool\"", StringComparison.Ordinal),
            _ => _mock.Text(
                "A ok <pipeline_result>{\"files\":[\"a.txt\"],"
                    + "\"summary\":\"A feito\",\"verdict\":\"pass\"}"
                    + "</pipeline_result>"));
        _mock.OnContains("worker B", _mock.Text(
            "B ok <pipeline_result>{\"files\":[\"b.txt\"],"
                + "\"summary\":\"B feito\",\"verdict\":\"pass\"}"
                + "</pipeline_result>"));

        var chat = await CriarChatComRepoAsync();
        var pai = await EnfileirarPaiAsync(chat.Id,
            "builtin:pipeline_board");
        var state = await IniciarAsync(chat, pai.Id,
            [
                new()
                {
                    Kind = "parallel", Key = "p1",
                    Items =
                    [
                        new("wA", "worker A: implementa a parte A"),
                        new("wB", "worker B: implementa a parte B"),
                    ],
                },
            ]);

        var final = await DirigirAsync(state.Id, segundos: 120);
        var keys = string.Join(",", final.PhaseResults.Keys);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.EqualTo("done"),
                $"error={final.Error}; keys={keys}");
            Assert.That(final.PhaseResults.Keys, Does.Contain("p1:wA"));
            Assert.That(final.PhaseResults.Keys, Does.Contain("p1:wB"));
            // Runs por item registradas na preparação extraída da wave:
            // chave composta step:item aponta a tentativa enfileirada.
            Assert.That(final.Runs.Keys, Does.Contain("p1:wA"));
            Assert.That(final.Runs.Keys, Does.Contain("p1:wB"));
            Assert.That(final.PhaseResults["p1:wA"].Verdict,
                Is.EqualTo("pass"));
            Assert.That(final.PhaseResults["p1:wB"].Verdict,
                Is.EqualTo("pass"));
            Assert.That(boardId, Is.Not.Null.And.Not.EqualTo("missing"),
                "prompt do worker sem board id injetado");
            // HarvestBoardAsync: post do worker A colhido no join.
            Assert.That(final.PhaseResults.ContainsKey("p1:board"), Is.True,
                "board não colhido no join do parallel");
            Assert.That(final.PhaseResults["p1:board"].Summary,
                Does.Contain("decisão X"));
            // SPEC-20261219-batch-guided RF-003: o step paralelo grava um
            // resumo agregado determinístico para a fase final/workflow report.
            Assert.That(final.PhaseResults.Keys, Does.Contain("p1"),
                "parallel não gravou PhaseResult agregado do step");
            Assert.That(final.PhaseResults["p1"].Verdict, Is.EqualTo("pass"));
            Assert.That(final.PhaseResults["p1"].Summary,
                Does.Contain("2 worker").And.Contain("wA").And.Contain("wB"));
            Assert.That(final.PhaseResults["p1"].Files,
                Is.EquivalentTo(["a.txt", "b.txt"]));
        }
    }

    [Test]
    public async Task PipelinePadrao_ComFanout_VerificaEConclui()
    {
        _mock.OnContains("fanout-alpha-cobertura", _mock.Text(
            "alpha ok <pipeline_result>{\"files\":[\"alpha.txt\"],"
                + "\"summary\":\"alpha feito\",\"verdict\":\"pass\"}"
                + "</pipeline_result>"));
        _mock.OnContains("fanout-beta-cobertura", _mock.Text(
            "beta ok <pipeline_result>{\"files\":[\"beta.txt\"],"
                + "\"summary\":\"beta feito\",\"verdict\":\"pass\"}"
                + "</pipeline_result>"));
        _mock.OnContains("VERIFICA", _mock.Text(
            "limpo <pipeline_result>{\"verdict\":\"pass\",\"issues\":[],"
                + "\"summary\":\"verify ok\"}</pipeline_result>"));
        _mock.OnContains("TESTES]", _mock.Text(
            "testes ok <pipeline_result>{\"files\":[\"alpha-test.cs\"],"
                + "\"summary\":\"tests ok\",\"verdict\":\"pass\"}"
                + "</pipeline_result>"));
        _mock.OnContains("PLANO]", _mock.Text(
            "plano <pipeline_result>{\"plan\":\"dois itens independentes\","
                + "\"items\":["
                + "{\"id\":\"fa\",\"title\":\"fanout-alpha-cobertura\",\"files\":[\"alpha.txt\"],\"independent\":true},"
                + "{\"id\":\"fb\",\"title\":\"fanout-beta-cobertura\",\"files\":[\"beta.txt\"],\"independent\":true}],"
                + "\"summary\":\"plano ok\"}</pipeline_result>"));

        var chat = await CriarChatComRepoAsync();
        var pai = await EnfileirarPaiAsync(chat.Id);
        using var scope = _factory.Services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<DevPipelineService>();
        var state = await svc.StartAsync(
            new BuiltinToolContext(
                _userId, chat.Id, pai.Id, "/tmp/workdir", "/tmp/uploads", "fake:1"),
            "tarefa fanout cobertura", null, push: false, maxFixAttempts: 0,
            ct: CancellationToken.None, enablePlan: true, enableFanout: true,
            steps: null);

        var final = await DirigirAsync(state.Id, segundos: 150);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.EqualTo("done"), final.Error);
            Assert.That(final.Runs.Keys, Does.Contain("plan"));
            Assert.That(final.Runs.Keys, Does.Contain("implement:fa"));
            Assert.That(final.Runs.Keys, Does.Contain("implement:fb"));
            // Fan-out substitui a run implement sequencial — branch do
            // driver extraído: ≥2 independentes com binding não enfileira
            // a fase implement única.
            Assert.That(final.Runs.Keys, Does.Not.Contain("implement"));
            Assert.That(final.Runs.Keys, Does.Contain("test"));
            Assert.That(final.Runs.Keys, Does.Contain("verify"));
            Assert.That(final.Runs.Keys, Does.Not.Contain("implement-rest"));
            Assert.That(final.PhaseResults["verify"].Verdict, Is.EqualTo("pass"));
            // Cauda do DriveValidatePhaseAsync extraído: validação limpa
            // grava o summary no estado antes de seguir para commit.
            Assert.That(final.ValidationOutput, Is.Not.Null);
            // Dispatch extraído (PrepareFanoutWorkersAsync): cada item
            // ganha chat irmão registrado no estado para merge/resume.
            Assert.That(final.FanoutItemChats.Keys, Does.Contain("implement:fa"));
            Assert.That(final.FanoutItemChats.Keys, Does.Contain("implement:fb"));
            Assert.That(final.FanoutItemChats["implement:fa"],
                Is.Not.EqualTo(final.FanoutItemChats["implement:fb"]),
                "cada worker do fan-out tem chat irmão próprio");
        }
    }

    [Test]
    public async Task ValidateFalhaNaPrimeira_LoopDeCorrecaoFechaComVerifyIssues()
    {
        // Cobertura dos branches do loop validate-fix-verify extraído:
        // validate exit 1 na primeira passada (fail-once.js cria marker),
        // passa após o fix; verify reporta issues uma vez e limpa na
        // segunda passada — pipeline conclui com FixAttempts=2.
        var chat = await CriarChatComRepoAsync();
        var repoDir = RepoDir();
        var markerPath = Path.Join(Path.GetTempPath(),
            $"validate-passed-{Guid.NewGuid():N}.marker");
        await File.WriteAllTextAsync(Path.Join(repoDir, "package.json"),
            "{\"name\":\"valtest\",\"private\":true,\"scripts\":"
                + "{\"test\":\"node fail-once.js\"}}");
        var markerJs = markerPath.Replace("\\", "/").Replace("'", "");
        await File.WriteAllTextAsync(Path.Join(repoDir, "fail-once.js"),
            "const fs=require('fs');"
                + $"if(fs.existsSync('{markerJs}'))process.exit(0);"
                + $"fs.writeFileSync('{markerJs}','1');"
                + "console.error('falha proposital da primeira validacao');"
                + "process.exit(1);");
        // O workdir de validate é worktree/clone do estado COMMITADO do
        // repo — os arquivos seed precisam entrar num commit para existir lá.
        Git(repoDir, "add -A");
        Git(repoDir, "-c user.email=t@t -c user.name=t commit -m seed");

        _mock.OnContains("fanout-alpha-validacao", _mock.Text(
            "alpha ok <pipeline_result>{\"files\":[\"alpha.txt\"],"
                + "\"summary\":\"alpha feito\",\"verdict\":\"pass\"}"
                + "</pipeline_result>"));
        _mock.OnContains("fanout-beta-validacao", _mock.Text(
            "beta ok <pipeline_result>{\"files\":[\"beta.txt\"],"
                + "\"summary\":\"beta feito\",\"verdict\":\"pass\"}"
                + "</pipeline_result>"));
        _mock.OnContains("TESTES]", _mock.Text(
            "testes ok <pipeline_result>{\"files\":[\"alpha-test.cs\"],"
                + "\"summary\":\"tests ok\",\"verdict\":\"pass\"}"
                + "</pipeline_result>"));
        _mock.OnContains("PLANO]", _mock.Text(
            "plano <pipeline_result>{\"plan\":\"dois itens\",\"items\":["
                + "{\"id\":\"fa\",\"title\":\"fanout-alpha-validacao\",\"files\":[\"alpha.txt\"],\"independent\":true},"
                + "{\"id\":\"fb\",\"title\":\"fanout-beta-validacao\",\"files\":[\"beta.txt\"],\"independent\":true}],"
                + "\"summary\":\"plano ok\"}</pipeline_result>"));
        // Sequência por última ocorrência no body: a conversa acumula
        // entre fases da pipeline, então o prompt da fase corrente é a
        // última ocorrência do marker — responder conforme a fase real.
        var fixSeen = 0;
        var verifyCalls = 0;
        _mock.OnFunc(
            b => b.Contains("VERIFICA") || b.Contains("Corrija a causa raiz"),
            b =>
            {
                var isVerify = b.LastIndexOf("VERIFICA", StringComparison.Ordinal)
                    > b.LastIndexOf("Corrija a causa raiz", StringComparison.Ordinal);
                if (!isVerify)
                {
                    Interlocked.Increment(ref fixSeen);
                    return _mock.Text("corrigi <pipeline_result>{\"files\":[\"alpha.txt\"],"
                        + "\"summary\":\"Observação; causa; correção; verificação\","
                        + "\"verdict\":\"pass\"}</pipeline_result>");
                }
                Interlocked.Increment(ref verifyCalls);
                return verifyCalls == 1
                    ? _mock.Text("verifiquei <pipeline_result>{\"verdict\":\"issues\","
                        + "\"issues\":[\"falta tratar erro\"],\"summary\":\"achou issue\"}"
                        + "</pipeline_result>")
                    : _mock.Text("limpo <pipeline_result>{\"verdict\":\"pass\",\"issues\":[],"
                        + "\"summary\":\"verify ok\"}</pipeline_result>");
            });

        var pai = await EnfileirarPaiAsync(chat.Id);
        DevPipelineService.State final;
        try
        {
            using var scope = _factory.Services.CreateScope();
            var svc = scope.ServiceProvider.GetRequiredService<DevPipelineService>();
            var state = await svc.StartAsync(
                new BuiltinToolContext(
                    _userId, chat.Id, pai.Id, "/tmp/workdir", "/tmp/uploads", "fake:1"),
                "tarefa validacao cobertura", null, push: false, maxFixAttempts: 2,
                ct: CancellationToken.None, enablePlan: true, enableFanout: true,
                steps: null);

            final = await DirigirAsync(state.Id, segundos: 180);
        }
        finally
        {
            // Isolamento: o repo a__b é compartilhado entre os testes da
            // fixture — remove os seeds e commita a remoção para que o
            // HEAD checkout dos próximos testes não detecte stack algum.
            foreach (var f in new[] { "package.json", "fail-once.js" })
            {
                var fp = Path.Join(repoDir, f);
                if (File.Exists(fp))
                {
                    File.Delete(fp);
                }
            }
            if (File.Exists(markerPath))
            {
                File.Delete(markerPath);
            }
            Git(repoDir, "add -A");
            Git(repoDir, "-c user.email=t@t -c user.name=t "
                + "commit --allow-empty -m cleanup");
        }

        using (Assert.EnterMultipleScope())
        {
            var dbg = $"error={final.Error}; verifyCalls={verifyCalls}; "
                + $"verifySummary={final.PhaseResults.GetValueOrDefault("verify")?.Summary}; "
                + $"validationOutput={final.ValidationOutput}; "
                + $"keys={string.Join(",", final.Runs.Keys)}";
            Assert.That(final.Status, Is.EqualTo("done"), dbg);
            Assert.That(final.FixAttempts, Is.EqualTo(2),
                "um fix da validação + um fix do verify — " + dbg);
            Assert.That(final.Runs.Keys, Does.Contain("fix1"));
            Assert.That(final.Runs.Keys, Does.Contain("fix2"));
            Assert.That(final.ValidationOutput, Is.Not.Null);
            Assert.That(final.PhaseResults["verify"].Verdict, Is.EqualTo("pass"));
            Assert.That(verifyCalls, Is.GreaterThanOrEqualTo(2));
        }
    }

    [Test]
    public async Task ValidateSempreFalha_EsgotaFixes_PipelineFalha()
    {
        // Epílogo terminal do loop: validate falha mesmo após os fixes —
        // pipeline fecha failed com o resumo da validação no erro.
        var chat = await CriarChatComRepoAsync();
        var repoDir = RepoDir();
        try
        {
            await File.WriteAllTextAsync(Path.Join(repoDir, "package.json"),
                "{\"name\":\"valfail\",\"private\":true,\"scripts\":"
                    + "{\"test\":\"node fail-always.js\"}}");
            await File.WriteAllTextAsync(Path.Join(repoDir, "fail-always.js"),
                "console.error('sempre falha');process.exit(1);");
            Git(repoDir, "add -A");
            Git(repoDir, "-c user.email=t@t -c user.name=t commit -m seed");

            _mock.OnContains("fanout-alpha-valfail", _mock.Text(
                "alpha ok <pipeline_result>{\"files\":[\"alpha.txt\"],"
                    + "\"summary\":\"alpha feito\",\"verdict\":\"pass\"}"
                    + "</pipeline_result>"));
            _mock.OnContains("fanout-beta-valfail", _mock.Text(
                "beta ok <pipeline_result>{\"files\":[\"beta.txt\"],"
                    + "\"summary\":\"beta feito\",\"verdict\":\"pass\"}"
                    + "</pipeline_result>"));
            _mock.OnFunc(b => b.Contains("Corrija a causa raiz"), _ =>
                _mock.Text("corrigi <pipeline_result>{\"files\":[\"alpha.txt\"],"
                    + "\"summary\":\"Observação; causa; correção; verificação\","
                    + "\"verdict\":\"pass\"}</pipeline_result>"));
            _mock.OnContains("TESTES]", _mock.Text(
                "testes ok <pipeline_result>{\"files\":[\"alpha-test.cs\"],"
                    + "\"summary\":\"tests ok\",\"verdict\":\"pass\"}"
                    + "</pipeline_result>"));
            _mock.OnContains("PLANO]", _mock.Text(
                "plano <pipeline_result>{\"plan\":\"dois itens\",\"items\":["
                    + "{\"id\":\"fa\",\"title\":\"fanout-alpha-valfail\",\"files\":[\"alpha.txt\"],\"independent\":true},"
                    + "{\"id\":\"fb\",\"title\":\"fanout-beta-valfail\",\"files\":[\"beta.txt\"],\"independent\":true}],"
                    + "\"summary\":\"plano ok\"}</pipeline_result>"));

            var pai = await EnfileirarPaiAsync(chat.Id);
            using var scope = _factory.Services.CreateScope();
            var svc = scope.ServiceProvider.GetRequiredService<DevPipelineService>();
            var state = await svc.StartAsync(
                new BuiltinToolContext(
                    _userId, chat.Id, pai.Id, "/tmp/workdir", "/tmp/uploads", "fake:1"),
                "tarefa validacao sempre falha", null, push: false, maxFixAttempts: 1,
                ct: CancellationToken.None, enablePlan: true, enableFanout: true,
                steps: null);

            var final = await DirigirAsync(state.Id, segundos: 180);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(final.Status, Is.EqualTo("failed"));
                Assert.That(final.Error, Does.Contain("validação falhou após"),
                    final.Error);
                Assert.That(final.FixAttempts, Is.EqualTo(1));
                Assert.That(final.Runs.Keys, Does.Contain("fix1"));
            }
        }
        finally
        {
            foreach (var f in new[] { "package.json", "fail-always.js" })
            {
                var fp = Path.Join(repoDir, f);
                if (File.Exists(fp))
                {
                    File.Delete(fp);
                }
            }
            Git(repoDir, "add -A");
            Git(repoDir, "-c user.email=t@t -c user.name=t "
                + "commit --allow-empty -m cleanup");
        }
    }

    [Test]
    public async Task VerifyComIssues_SemFixesRestantes_PipelineFalha()
    {
        // Epílogo terminal do verify: issues reportadas sem budget de
        // correção — pipeline fecha failed com os issues no erro.
        var chat = await CriarChatComRepoAsync();
        _mock.OnContains("fanout-alpha-verissue", _mock.Text(
            "alpha ok <pipeline_result>{\"files\":[\"alpha.txt\"],"
                + "\"summary\":\"alpha feito\",\"verdict\":\"pass\"}"
                + "</pipeline_result>"));
        _mock.OnContains("fanout-beta-verissue", _mock.Text(
            "beta ok <pipeline_result>{\"files\":[\"beta.txt\"],"
                + "\"summary\":\"beta feito\",\"verdict\":\"pass\"}"
                + "</pipeline_result>"));
        _mock.OnContains("TESTES]", _mock.Text(
            "testes ok <pipeline_result>{\"files\":[\"alpha-test.cs\"],"
                + "\"summary\":\"tests ok\",\"verdict\":\"pass\"}"
                + "</pipeline_result>"));
        _mock.OnContains("PLANO]", _mock.Text(
            "plano <pipeline_result>{\"plan\":\"dois itens\",\"items\":["
                + "{\"id\":\"fa\",\"title\":\"fanout-alpha-verissue\",\"files\":[\"alpha.txt\"],\"independent\":true},"
                + "{\"id\":\"fb\",\"title\":\"fanout-beta-verissue\",\"files\":[\"beta.txt\"],\"independent\":true}],"
                + "\"summary\":\"plano ok\"}</pipeline_result>"));
        _mock.OnFunc(b => b.Contains("VERIFICA"), _ =>
            _mock.Text("verifiquei <pipeline_result>{\"verdict\":\"issues\","
                + "\"issues\":[\"falta tratar erro\"],\"summary\":\"achou issue\"}"
                + "</pipeline_result>"));

        var pai = await EnfileirarPaiAsync(chat.Id);
        using var scope = _factory.Services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<DevPipelineService>();
        var state = await svc.StartAsync(
            new BuiltinToolContext(
                _userId, chat.Id, pai.Id, "/tmp/workdir", "/tmp/uploads", "fake:1"),
            "tarefa verify issues cobertura", null, push: false, maxFixAttempts: 0,
            ct: CancellationToken.None, enablePlan: true, enableFanout: true,
            steps: null);

        var final = await DirigirAsync(state.Id, segundos: 180);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.EqualTo("failed"));
            Assert.That(final.Error,
                Does.Contain("verificação read-only apontou issues"), final.Error);
            Assert.That(final.PhaseResults["verify"].Verdict, Is.EqualTo("issues"));
        }
    }

    [Test]
    public async Task ReplaceOrExhaustStall_BudgetEsgotado_DevolveNullSemSubstituir()
    {
        // Branch de esgotamento do stall-retry extraído: com budget zerado
        // a troca nem tenta — devolve null sem tocar scopes/dispatcher.
        using var scope = _factory.Services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<DevPipelineService>();
        var state = new DevPipelineService.State
        {
            Id = "dp-stall", UserId = _userId, ParentChatId = "c1",
            ParentRunId = "r1", Task = "t", EnablePlan = false,
            EnableFanout = false, MaxFanout = 1, CreatedAt = 1, UpdatedAt = 1,
        } with { MaxStallRetries = 0 };

        var replaced = await svc.ReplaceOrExhaustStallAsync(
            state, "implement", "run-inexistente", "prompt",
            "implement:api", CancellationToken.None, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(replaced, Is.Null);
            Assert.That(state.StallRetries, Is.EqualTo(0),
                "budget esgotado não incrementa contadores");
        }
    }

    [Test]
    public async Task ReplaceOrExhaustStall_ComBudget_SubstituiERegistraStallKey()
    {
        // Branch de substituição do stall-retry: com budget disponível a
        // run travada é substituída — novo runId registrado sob a chave
        // -stallN e budget da key consumido (SPEC-20261123).
        var chat = await CriarChatBuildAsync();
        using var scope = _factory.Services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<DevPipelineService>();
        var state = new DevPipelineService.State
        {
            Id = "dp-stall2", UserId = _userId, ParentChatId = chat.Id,
            ParentRunId = "r1", Task = "t", EnablePlan = false,
            EnableFanout = false, MaxFanout = 1, CreatedAt = 1, UpdatedAt = 1,
            ChildChatId = chat.Id,
        } with { MaxStallRetries = 1 };

        var newRunId = await svc.ReplaceOrExhaustStallAsync(
            state, "implement", "run-inexistente", "prompt base",
            "implement:api", CancellationToken.None, chat.Id);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(newRunId, Is.Not.Null.And.Not.EqualTo("run-inexistente"));
            Assert.That(state.Runs.Keys, Does.Contain("implement:api-stall1"));
            Assert.That(state.Runs["implement:api-stall1"], Is.EqualTo(newRunId));
            Assert.That(state.StallRetriesByKey["implement:api"], Is.EqualTo(1));
            Assert.That(state.StallRetries, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task WaitRun_SemHeartbeat_SubstituiPelaStallKeyEConclui()
    {
        // Branch de detecção de stall end-to-end: run Running com heartbeat
        // velho é detectada após 2 polls, substituída consumindo o budget da
        // key e a espera segue na substituta até concluir.
        var chat = await CriarChatBuildAsync();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var svc = scope.ServiceProvider.GetRequiredService<DevPipelineService>();
        var old = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 1000;
        var stalledRun = new ChatRun
        {
            ChatId = chat.Id, UserId = _userId, Model = "fake:1",
            Status = ChatRunStatus.Running, RequestJson = "{}",
            CreatedAt = old, StartedAt = old, HeartbeatAt = old,
        };
        db.ChatRuns.Add(stalledRun);
        await db.SaveChangesAsync();
        var state = new DevPipelineService.State
        {
            Id = "dp-waitstall", UserId = _userId, ParentChatId = chat.Id,
            ParentRunId = "r1", Task = "t", EnablePlan = false,
            EnableFanout = false, MaxFanout = 1, CreatedAt = 1, UpdatedAt = 1,
            ChildChatId = chat.Id,
        } with { MaxStallRetries = 1 };

        var (status, error) = await svc.WaitRunAsync(
            stalledRun.Id, state, "implement", "prompt fase",
            CancellationToken.None, "implement:api", chat.Id);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status, Is.EqualTo(ChatRunStatus.Completed),
                $"error={error}");
            Assert.That(state.StallRetries, Is.EqualTo(1));
            Assert.That(state.Runs.Keys, Does.Contain("implement:api-stall1"));
        }
    }

    /// <summary>Chat build com binding de repo GIT REAL em
    /// <c>data/workspaces/{user}/repos/a__b</c> — habilita worktrees por
    /// chat irmão (fan-out/parallel).</summary>
    private async Task<ChatResponse> CriarChatComRepoAsync()
    {
        var chat = await CriarChatBuildAsync();
        var repoDir = RepoDir();
        Directory.CreateDirectory(repoDir);
        Git(repoDir, "init -b main");
        Git(repoDir, "-c user.email=t@t -c user.name=t "
            + "commit --allow-empty -m init");
        using var scope = _factory.Services.CreateScope();
        var config = scope.ServiceProvider
            .GetRequiredService<ConfigService>();
        await config.SetAsync($"chat:{chat.Id}:workspace.repo",
            new WorkspaceRepoBinding("a/b", "main", "repos/a__b",
                null, null),
            default);
        return chat;
    }

    private string RepoDir() => Path.Join(AppContext.BaseDirectory,
        "..", "..", "..", "..", "..", "src", "OpenWebUI.Api", "data",
        "workspaces", _userId, "repos", "a__b");

    private static void Git(string workdir, string args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git", args)
        {
            WorkingDirectory = workdir,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        using var p = System.Diagnostics.Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(p.WaitForExitAsync().Wait(TimeSpan.FromSeconds(15)),
                    Is.True, $"git {args} travou");
            Assert.That(p.ExitCode, Is.Zero, $"git {args}: {err}");
        }
    }
}
