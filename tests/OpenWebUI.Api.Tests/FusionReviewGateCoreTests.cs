using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Api.Runs;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261229-fusion-dynamic-routing RF-007: núcleo do turn-end guard
/// de Fusion — evidência estrutural de revisão (eventos duráveis, nunca
/// prosa), escalada para leader e bloqueio terminal sem leader compatível.
/// </summary>
[TestFixture]
public class FusionReviewGateCoreTests
{
    private string _dbPath = null!;
    private AppDbContext _db = null!;
    private ConfigService _config = null!;
    private RunEventWriter _events = null!;

    [SetUp]
    public void SetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"owui-reviewgate-{Guid.NewGuid():N}.db");
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);
        _db.Database.EnsureCreated();
        _config = new ConfigService(_db, TestCache.Create());
        _events = new RunEventWriter(_db, NullLogger<RunEventWriter>.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        _db.Dispose();
        if (File.Exists(_dbPath))
        {
            TestInfra.DeleteDb(_dbPath);
        }
    }

    private const string ChainRef = "fusion:auto/l1>auto/s1";

    private static ChatRun NewRun(string model, string? fusionRouter = "balanced")
    {
        var paramsJson = fusionRouter is null
            ? ""
            : $",\"params\":{{\"fusionRouter\":\"{fusionRouter}\"}}";
        return new ChatRun
        {
            Id = $"run-{Guid.NewGuid():N}",
            ChatId = "chat-1",
            UserId = "u1",
            Model = model,
            Status = ChatRunStatus.Running,
            RequestJson = "{\"model\":\"" + model + "\""
                + ",\"messages\":[{\"role\":\"user\",\"content\":\"implementa\"}]"
                + paramsJson + "}",
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
    }

    private async Task SeedEventAsync(ChatRun run, long seq, string type, string payload)
    {
        _db.ChatRunEvents.Add(new ChatRunEvent
        {
            RunId = run.Id, Seq = seq, Type = type, PayloadJson = payload,
        });
        await _db.SaveChangesAsync();
    }

    private async Task SeedRoutingStateAsync(ChatRun run, string activeLeaf, string role)
    {
        var state = new FusionRoutingState(
            FusionRoutingState.CurrentVersion, activeLeaf, role, 0,
            DynamicPosition: 0, CooldownUntilRound: null,
            RoundsSinceLastSwitch: 99,
            FailureCounts: new Dictionary<string, int>(),
            ChainFingerprint: FusionRoutingStateStore.Fingerprint(
                FusionModelRef.EffectiveChain(["auto/l1"], ["auto/s1"])));
        await _config.SetAsync($"r:{run.Id}:routing.active",
            FusionRoutingStateStore.Serialize(state), ct: CancellationToken.None);
        await _config.SetAsync($"r:{run.Id}:fusion.active",
            activeLeaf, ct: CancellationToken.None);
    }

    [Test]
    public async Task RunNaoFusion_AvaliacaoNull()
    {
        var run = NewRun("plain-model");
        var snap = await ChatRunExecutor.EvaluateFusionReviewCoreAsync(
            _config, _db, run, "/tmp", CancellationToken.None);
        Assert.That(snap, Is.Null);
    }

    [Test]
    public async Task FusionSemEventos_SemPendencia()
    {
        var run = NewRun(ChainRef);
        var snap = await ChatRunExecutor.EvaluateFusionReviewCoreAsync(
            _config, _db, run, "/tmp", CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(snap, Is.Not.Null);
            Assert.That(snap!.Pending, Is.Empty);
            Assert.That(snap.DirectMutationUnverified, Is.False);
        }
    }

    [Test]
    public async Task RelatorioMutanteSemRevisao_FicaPendente()
    {
        var run = NewRun(ChainRef);
        await SeedEventAsync(run, 1, "fusion_child_work",
            """{"childRunId":"child-1","mutating":true,"mutatingCalls":2,"toolCalls":4}""");
        var snap = await ChatRunExecutor.EvaluateFusionReviewCoreAsync(
            _config, _db, run, "/tmp", CancellationToken.None);
        Assert.That(snap!.Pending, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task LeituraAposRelatorio_ContaComoRevisao()
    {
        var run = NewRun(ChainRef);
        await SeedEventAsync(run, 1, "fusion_child_work",
            """{"childRunId":"child-1","mutating":true}""");
        await SeedEventAsync(run, 2, "tool_call",
            """{"name":"file_read","args":"{\"path\":\"a.cs\"}"}""");
        var snap = await ChatRunExecutor.EvaluateFusionReviewCoreAsync(
            _config, _db, run, "/tmp", CancellationToken.None);
        Assert.That(snap!.Pending, Is.Empty);
    }

    [Test]
    public async Task MutacaoDiretaSemVerificacao_Sinalizada()
    {
        var run = NewRun(ChainRef);
        await SeedEventAsync(run, 1, "tool_call",
            """{"name":"file_write","args":"{\"path\":\"a.cs\"}"}""");
        var snap = await ChatRunExecutor.EvaluateFusionReviewCoreAsync(
            _config, _db, run, "/tmp", CancellationToken.None);
        Assert.That(snap!.DirectMutationUnverified, Is.True);
    }

    [Test]
    public async Task MutacaoDiretaSeguidaDeShell_Verificada()
    {
        var run = NewRun(ChainRef);
        await SeedEventAsync(run, 1, "tool_call",
            """{"name":"file_write","args":"{\"path\":\"a.cs\"}"}""");
        await SeedEventAsync(run, 2, "tool_call",
            """{"name":"shell_exec","args":"{\"command\":\"dotnet test\"}"}""");
        var snap = await ChatRunExecutor.EvaluateFusionReviewCoreAsync(
            _config, _db, run, "/tmp", CancellationToken.None);
        Assert.That(snap!.DirectMutationUnverified, Is.False);
    }

    [Test]
    public async Task LeafRoleVemDoEstadoDeRoteamento()
    {
        var run = NewRun(ChainRef);
        await SeedRoutingStateAsync(run, "auto/s1", "sidekick");
        var snap = await ChatRunExecutor.EvaluateFusionReviewCoreAsync(
            _config, _db, run, "/tmp", CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(snap!.LeafIsSidekick, Is.True);
            Assert.That(snap.LeafIsLeader, Is.False);
        }
    }

    [Test]
    public async Task TerminalBlock_SemFlag_RetornaNull()
    {
        var run = NewRun(ChainRef);
        await SeedEventAsync(run, 1, "fusion_child_work",
            """{"childRunId":"child-1","mutating":true}""");
        var block = await ChatRunExecutor.FusionReviewTerminalBlockCoreAsync(
            _config, _db, run, "/tmp", CancellationToken.None);
        Assert.That(block, Is.Null, "sem nudge entregue o gate nunca engatou");
    }

    [Test]
    public async Task TerminalBlock_LeaderPermiteFinalizacao()
    {
        var run = NewRun(ChainRef);
        await SeedEventAsync(run, 1, "fusion_child_work",
            """{"childRunId":"child-1","mutating":true}""");
        await SeedRoutingStateAsync(run, "auto/l1", "leader");
        await _config.SetAsync($"r:{run.Id}:fusion.reviewpending", true, CancellationToken.None);
        var block = await ChatRunExecutor.FusionReviewTerminalBlockCoreAsync(
            _config, _db, run, "/tmp", CancellationToken.None);
        Assert.That(block, Is.Null,
            "finalização posterior ao nudge é permitida com leaf leader");
    }

    [Test]
    public async Task TerminalBlock_SidekickComPendencia_Bloqueia()
    {
        var run = NewRun(ChainRef);
        await SeedEventAsync(run, 1, "fusion_child_work",
            """{"childRunId":"child-1","mutating":true}""");
        await SeedRoutingStateAsync(run, "auto/s1", "sidekick");
        await _config.SetAsync($"r:{run.Id}:fusion.reviewpending", true, CancellationToken.None);
        var block = await ChatRunExecutor.FusionReviewTerminalBlockCoreAsync(
            _config, _db, run, "/tmp", CancellationToken.None);
        Assert.That(block, Does.Contain("fusion_review_gate"),
            "sem leader na rodada de revisão a run falha com erro estrutural");
    }

    [Test]
    public async Task TerminalBlock_RevisaoFeita_LiberaMesmoSidekick()
    {
        var run = NewRun(ChainRef);
        await SeedEventAsync(run, 1, "fusion_child_work",
            """{"childRunId":"child-1","mutating":true}""");
        await SeedEventAsync(run, 2, "tool_call",
            """{"name":"shell_exec","args":"{\"command\":\"dotnet test\"}"}""");
        await SeedRoutingStateAsync(run, "auto/s1", "sidekick");
        await _config.SetAsync($"r:{run.Id}:fusion.reviewpending", true, CancellationToken.None);
        var block = await ChatRunExecutor.FusionReviewTerminalBlockCoreAsync(
            _config, _db, run, "/tmp", CancellationToken.None);
        Assert.That(block, Is.Null, "evidência estrutural de revisão resolve a pendência");
    }

    [Test]
    public async Task Seam_ComReviewPending_EscalaParaLeader()
    {
        var run = NewRun(ChainRef);
        await SeedEventAsync(run, 1, "fusion_child_work",
            """{"childRunId":"child-1","mutating":true}""");
        await SeedRoutingStateAsync(run, "auto/s1", "sidekick");
        await _config.SetAsync($"r:{run.Id}:fusion.reviewpending", true, CancellationToken.None);

        var decision = await ChatRunExecutor.EvaluateFusionRoutingSeamCoreAsync(
            _config, _db, _events, run,
            new Completions.ChatPipeline.RoutingSeamContext(
                3, "auto/s1", "round"),
            CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision, Is.Not.Null);
            Assert.That(decision!.NewModel, Is.EqualTo("auto/l1"),
                "o router planeja retorno ao leader compatível antes da revisão");
        }
    }

    [Test]
    public async Task Seam_SemReviewPending_NaoEscala()
    {
        var run = NewRun(ChainRef);
        await SeedEventAsync(run, 1, "fusion_child_work",
            """{"childRunId":"child-1","mutating":true}""");
        await SeedRoutingStateAsync(run, "auto/s1", "sidekick");

        var decision = await ChatRunExecutor.EvaluateFusionRoutingSeamCoreAsync(
            _config, _db, _events, run,
            new Completions.ChatPipeline.RoutingSeamContext(
                3, "auto/s1", "round"),
            CancellationToken.None);

        Assert.That(decision, Is.Null,
            "sem o nudge entregue o sidekick segue trabalhando — "
            + "a escalada é da rodada de revisão, não do consumo do relatório");
    }

    [Test]
    public async Task ComputeReviewSignals_RelatorioIncompleto_Sinaliza()
    {
        var run = NewRun(ChainRef);
        await SeedEventAsync(run, 1, "note",
            """{"note":"report_contract_status=incomplete","childRunId":"child-1"}""");
        var (mutating, incomplete) = await ChatRunExecutor.ComputeReviewSignalsAsync(
            _db, run, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(incomplete, Is.True);
            Assert.That(mutating, Is.False);
        }
    }

    [Test]
    public async Task StreakSequenciaMecanica_ViaEventos()
    {
        var run = NewRun(ChainRef);
        await SeedEventAsync(run, 1, "tool_call", """{"name":"file_read","args":"{}"}""");
        await SeedEventAsync(run, 2, "tool_call", """{"name":"file_edit","args":"{}"}""");
        await SeedEventAsync(run, 3, "tool_call", """{"name":"shell_exec","args":"{}"}""");
        var streak = await ChatRunExecutor.ComputeDirectMechanicalStreakAsync(
            _db, run, CancellationToken.None);
        Assert.That(streak, Is.EqualTo(3));
    }

    [Test]
    public async Task StreakComDelegacaoNoMeio_ContaSoCauda()
    {
        var run = NewRun(ChainRef);
        await SeedEventAsync(run, 1, "tool_call", """{"name":"file_edit","args":"{}"}""");
        await SeedEventAsync(run, 2, "tool_call", """{"name":"delegate_task","args":"{}"}""");
        await SeedEventAsync(run, 3, "tool_call", """{"name":"shell_exec","args":"{}"}""");
        var streak = await ChatRunExecutor.ComputeDirectMechanicalStreakAsync(
            _db, run, CancellationToken.None);
        Assert.That(streak, Is.EqualTo(1));
    }

    [Test]
    public async Task Nudge_RelatorioPendente_EntregueUmaVezPorFilho()
    {
        var run = NewRun(ChainRef);
        await SeedRoutingStateAsync(run, "auto/l1", "leader");
        await SeedEventAsync(run, 1, "fusion_child_work",
            """{"childRunId":"child-1","mutating":true}""");

        var nudge = await ChatRunExecutor.FusionReviewGuardNudgeCoreAsync(
            _config, _db, _events, run, "/tmp", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(nudge, Is.Not.Null);
            Assert.That(nudge, Does.Contain("child-1"));
            Assert.That(nudge, Does.Contain("[fusion_router]"));
        }

        // flags estruturais persistidos
        Assert.That(await _config.GetAsync<bool>(
            $"r:{run.Id}:fusion.reviewpending", false, CancellationToken.None), Is.True);
        var nudged = await _config.GetAsync<string[]?>(
            $"r:{run.Id}:fusion.reviewnudges", null, CancellationToken.None);
        Assert.That(nudged, Does.Contain("child-1"));

        // evento durável appendado
        var evt = await _db.ChatRunEvents
            .Where(e => e.RunId == run.Id && e.Type == "fusion_review_gate")
            .ToListAsync();
        Assert.That(evt, Has.Count.EqualTo(1));

        // segunda vez para o MESMO filho: cap — sem nudge
        var second = await ChatRunExecutor.FusionReviewGuardNudgeCoreAsync(
            _config, _db, _events, run, "/tmp", CancellationToken.None);
        Assert.That(second, Is.Null);
    }

    [Test]
    public async Task Nudge_SemPendencia_Null()
    {
        var run = NewRun(ChainRef);
        await SeedRoutingStateAsync(run, "auto/l1", "leader");
        var nudge = await ChatRunExecutor.FusionReviewGuardNudgeCoreAsync(
            _config, _db, _events, run, "/tmp", CancellationToken.None);
        Assert.That(nudge, Is.Null);
    }

    [Test]
    public async Task Nudge_RunNaoFusion_Null()
    {
        var run = NewRun("plain-model");
        var nudge = await ChatRunExecutor.FusionReviewGuardNudgeCoreAsync(
            _config, _db, _events, run, "/tmp", CancellationToken.None);
        Assert.That(nudge, Is.Null);
    }

    [Test]
    public async Task Nudge_MutacaoDiretaEmQuality_ComLeafLeader_AcionaTokenDirect()
    {
        var run = NewRun(ChainRef, fusionRouter: "quality");
        await SeedRoutingStateAsync(run, "auto/l1", "leader");
        await SeedEventAsync(run, 1, "tool_call",
            """{"name":"file_write","args":"{\"path\":\"a.cs\"}"}""");

        var nudge = await ChatRunExecutor.FusionReviewGuardNudgeCoreAsync(
            _config, _db, _events, run, "/tmp", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(nudge, Is.Not.Null);
            Assert.That(nudge, Does.Contain("direct mutating work"));
        }
        var nudged = await _config.GetAsync<string[]?>(
            $"r:{run.Id}:fusion.reviewnudges", null, CancellationToken.None);
        Assert.That(nudged, Does.Contain("direct"));
    }

    [Test]
    public async Task Nudge_DoisFilhos_MensagemListaAmbos()
    {
        var run = NewRun(ChainRef);
        await SeedRoutingStateAsync(run, "auto/l1", "leader");
        await SeedEventAsync(run, 1, "fusion_child_work",
            """{"childRunId":"child-a","mutating":true}""");
        await SeedEventAsync(run, 2, "fusion_child_work",
            """{"childRunId":"child-b","mutating":true}""");

        var nudge = await ChatRunExecutor.FusionReviewGuardNudgeCoreAsync(
            _config, _db, _events, run, "/tmp", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(nudge, Does.Contain("child-a"));
            Assert.That(nudge, Does.Contain("child-b"));
        }
    }
}
