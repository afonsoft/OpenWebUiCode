using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Api.Completions;
using OpenWebUI.Api.Runs;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261229-fusion-dynamic-routing RF-005 (fatia G2): núcleo da seam
/// de routing no executor — ativação, escalada/downgrade com persistência
/// de estado, hold por inconsistência/cooldown e veto com aprovação
/// pendente.
/// </summary>
[TestFixture]
public class FusionRoutingSeamCoreTests
{
    private static FusionRoutingState DeserializeState(string? json)
    {
        Assert.That(json, Is.Not.Null);
        if (!FusionRoutingStateStore.TryDeserialize(json!, out var parsed))
        {
            Assert.Fail("routing state json inválido no seed do teste");
        }
        return parsed;
    }

    private string _dbPath = null!;
    private AppDbContext _db = null!;
    private ConfigService _config = null!;
    private RunEventWriter _events = null!;

    [SetUp]
    public void SetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"owui-seamcore-{Guid.NewGuid():N}.db");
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

    private static ChatRun NewRun(string model, string prompt,
        string? fusionRouter = null)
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
                + ",\"messages\":[{\"role\":\"user\",\"content\":\"" + prompt + "\"}]"
                + paramsJson + "}",
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
    }

    private async Task SeedRoutingStateAsync(ChatRun run, string activeLeaf,
        string role = "leader", int declaredIndex = 0, int roundsSinceSwitch = 99)
    {
        var state = new FusionRoutingState(
            FusionRoutingState.CurrentVersion, activeLeaf, role, declaredIndex,
            DynamicPosition: declaredIndex, CooldownUntilRound: null,
            RoundsSinceLastSwitch: roundsSinceSwitch,
            FailureCounts: new Dictionary<string, int>(),
            ChainFingerprint: FusionRoutingStateStore.Fingerprint(
                FusionModelRef.EffectiveChain(["auto/l1"], ["auto/s1"])));
        await _config.SetAsync($"r:{run.Id}:routing.active",
            FusionRoutingStateStore.Serialize(state), ct: CancellationToken.None);
        await _config.SetAsync($"r:{run.Id}:fusion.active",
            activeLeaf, ct: CancellationToken.None);
    }

    private static ChatPipeline.RoutingSeamContext Ctx(int round = 3,
        string boundary = FusionRoutingBoundaries.RoundBoundary,
        bool hasToolJournal = false) =>
        new(round, "auto/l1", boundary, hasToolJournal);

    // Chain usada nos cenários: um leader + um sidekick.
    private const string ChainRef = "fusion:auto/l1>auto/s1";

    [Test]
    public async Task RunNaoFusion_RetornaNull()
    {
        var run = NewRun("plain-model", "qualquer");
        var decision = await ChatRunExecutor.EvaluateFusionRoutingSeamCoreAsync(
            _config, _db, _events, run, Ctx(), CancellationToken.None);
        Assert.That(decision, Is.Null);
    }

    [Test]
    public async Task FusionSemEstadoInicializado_RetornaNull()
    {
        var run = NewRun(ChainRef, "corrige o login de autenticação");
        var decision = await ChatRunExecutor.EvaluateFusionRoutingSeamCoreAsync(
            _config, _db, _events, run, Ctx(), CancellationToken.None);
        Assert.That(decision, Is.Null,
            "ausência do plano/estado significa comportamento estático legado");
    }

    [Test]
    public async Task RiscoAltoEmSidekick_EscalaParaLeaderComPersistencia()
    {
        var run = NewRun(ChainRef, "corrige a vulnerabilidade de autenticação");
        // Leaf ativo é o sidekick — risco alto deve escalar para o leader.
        await SeedRoutingStateAsync(run, "auto/s1", role: "sidekick", declaredIndex: 1);
        await _config.SetAsync($"r:{run.Id}:fusion.active", "auto/s1", ct: CancellationToken.None);

        var decision = await ChatRunExecutor.EvaluateFusionRoutingSeamCoreAsync(
            _config, _db, _events, run, Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision, Is.Not.Null);
            Assert.That(decision!.NewModel, Is.EqualTo("auto/l1"));
        }

        var stateJson = await _config.GetAsync<string?>(
            $"r:{run.Id}:routing.active", null, CancellationToken.None);
        Assert.That(stateJson, Is.Not.Null);
        var updated = DeserializeState(stateJson);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated.ActiveLeaf, Is.EqualTo("auto/l1"));
            Assert.That(updated.RoundsSinceLastSwitch, Is.EqualTo(0),
                "troca zera a histerese");
        }

        var mirror = await _config.GetAsync<string?>(
            $"r:{run.Id}:fusion.active", null, CancellationToken.None);
        Assert.That(mirror, Is.EqualTo("auto/l1"), "espelho de compatibilidade segue o leaf");

        var events = await _db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id && e.Type == RunEventWriter.Types.RoutingDecision)
            .ToListAsync();
        Assert.That(events, Has.Count.EqualTo(1));
        Assert.That(events[0].PayloadJson, Does.Contain("SwitchCandidate"));
    }

    [Test]
    public async Task EspelhoDivergente_HoldSemTroca()
    {
        var run = NewRun(ChainRef, "corrige a vulnerabilidade de autenticação");
        await SeedRoutingStateAsync(run, "auto/s1", role: "sidekick", declaredIndex: 1);
        // Espelho diverge do estado autoritativo — recovery inconsistente.
        await _config.SetAsync($"r:{run.Id}:fusion.active", "auto/l1", ct: CancellationToken.None);

        var decision = await ChatRunExecutor.EvaluateFusionRoutingSeamCoreAsync(
            _config, _db, _events, run, Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision, Is.Null, "divergência nunca troca silenciosamente");
        }
        var events = await _db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id && e.Type == RunEventWriter.Types.RoutingDecision)
            .ToListAsync();
        Assert.That(events, Has.Count.EqualTo(1));
        Assert.That(events[0].PayloadJson, Does.Contain("inconsistent_recovery"));
    }

    [Test]
    public async Task ModoOffExplicito_RetornaNull()
    {
        var run = NewRun(ChainRef, "corrige a vulnerabilidade de autenticação",
            fusionRouter: "off");
        await SeedRoutingStateAsync(run, "auto/s1", role: "sidekick", declaredIndex: 1);

        var decision = await ChatRunExecutor.EvaluateFusionRoutingSeamCoreAsync(
            _config, _db, _events, run, Ctx(), CancellationToken.None);
        Assert.That(decision, Is.Null);
    }

    [Test]
    public async Task SemEscalada_MantemLeafEHistereseEnvelhece()
    {
        var run = NewRun(ChainRef, "implementa a feature de relatórios");
        await SeedRoutingStateAsync(run, "auto/l1", roundsSinceSwitch: 5);

        var before = await _config.GetAsync<string?>(
            $"r:{run.Id}:routing.active", null, CancellationToken.None);
        var prior = DeserializeState(before);

        var decision = await ChatRunExecutor.EvaluateFusionRoutingSeamCoreAsync(
            _config, _db, _events, run, Ctx(), CancellationToken.None);

        Assert.That(decision, Is.Null);
        var after = await _config.GetAsync<string?>(
            $"r:{run.Id}:routing.active", null, CancellationToken.None);
        var ticked = DeserializeState(after);
        Assert.That(ticked.RoundsSinceLastSwitch,
            Is.EqualTo(prior.RoundsSinceLastSwitch + 1),
            "rounds desde a última troca envelhecem a cada rodada avaliada");
    }

    [Test]
    public async Task AprovacaoPendente_NuncaTroca()
    {
        var run = NewRun(ChainRef, "corrige a vulnerabilidade de autenticação");
        await SeedRoutingStateAsync(run, "auto/s1", role: "sidekick", declaredIndex: 1);
        _db.Users.Add(new User
        {
            Id = "u1", Email = "u1@x.test", Name = "u1",
            PasswordHash = "x", Role = "user",
        });
        _db.Chats.Add(new Chat { Id = "chat-1", UserId = "u1" });
        _db.ChatRuns.Add(run);
        await _db.SaveChangesAsync();
        // Gate aberto sem decisão — aprovação pendente estrutural.
        _db.ChatRunEvents.Add(new ChatRunEvent
        {
            RunId = run.Id,
            Seq = 1,
            Type = RunEventWriter.Types.ApprovalGateOpened,
            PayloadJson = @"{""callId"":""c1"",""gate"":""tool"",""toolName"":""shell"",""argPattern"":""*"",""canRemember"":true,""asked"":{""callId"":""c1"",""toolName"":""shell"",""kind"":""exec"",""argsPreview"":""{}"",""canRemember"":true},""planPath"":null,""sessionPlanPath"":null}",
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        });
        await _db.SaveChangesAsync();

        var decision = await ChatRunExecutor.EvaluateFusionRoutingSeamCoreAsync(
            _config, _db, _events, run, Ctx(), CancellationToken.None);
        Assert.That(decision, Is.Null, "switch proibido durante aprovação pendente");
    }

    // RF-006: leaf com evidência positiva de ausência de suporte a tools
    // não pode herdar um journal com tool calls — hold telemetrado com
    // capability_gap, estado não troca, nunca descarte silencioso.
    [Test]
    public async Task JournalAtivo_LeafSemSuporteATools_HoldCapabilityGap()
    {
        var run = NewRun(ChainRef, "corrige a vulnerabilidade de autenticação");
        await SeedRoutingStateAsync(run, "auto/s1", role: "sidekick", declaredIndex: 1);
        await _config.SetAsync(ModelExecutionProfileResolver.OverrideKey,
            new Dictionary<string, JsonElement>
            {
                ["auto/l1"] = JsonDocument.Parse(
                    """{"supportsTools":false}""").RootElement.Clone(),
            }, ct: CancellationToken.None);

        var decision = await ChatRunExecutor.EvaluateFusionRoutingSeamCoreAsync(
            _config, _db, _events, run, Ctx(hasToolJournal: true), CancellationToken.None);

        Assert.That(decision, Is.Null,
            "a troca é vetada — journal seria descartado pelo leaf novo");

        var stateJson = await _config.GetAsync<string?>(
            $"r:{run.Id}:routing.active", null, CancellationToken.None);
        Assert.That(stateJson, Is.Not.Null);
        var updated = DeserializeState(stateJson);
        Assert.That(updated.ActiveLeaf, Is.EqualTo("auto/s1"),
            "estado não troca para o leaf incompatível");

        var events = await _db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id && e.Type == RunEventWriter.Types.RoutingDecision)
            .ToListAsync();
        Assert.That(events, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(events[0].PayloadJson, Does.Contain("capability_gap"));
            Assert.That(events[0].PayloadJson, Does.Contain("Hold"));
        }
    }

    // RF-006: sem journal de tools na conversa, a restrição de
    // compatibilidade não se aplica — a escalada acontece normalmente.
    [Test]
    public async Task SemJournal_LeafSemSuporteATools_TrocaNormalmente()
    {
        var run = NewRun(ChainRef, "corrige a vulnerabilidade de autenticação");
        await SeedRoutingStateAsync(run, "auto/s1", role: "sidekick", declaredIndex: 1);
        await _config.SetAsync(ModelExecutionProfileResolver.OverrideKey,
            new Dictionary<string, JsonElement>
            {
                ["auto/l1"] = JsonDocument.Parse(
                    """{"supportsTools":false}""").RootElement.Clone(),
            }, ct: CancellationToken.None);

        var decision = await ChatRunExecutor.EvaluateFusionRoutingSeamCoreAsync(
            _config, _db, _events, run, Ctx(hasToolJournal: false), CancellationToken.None);

        Assert.That(decision, Is.Not.Null);
        Assert.That(decision!.NewModel, Is.EqualTo("auto/l1"));
    }

    // RF-006: leaf sem evidência curada (unknown) nunca é vetado — vetar o
    // desconhecido paralisaria o roteador dinâmico.
    [Test]
    public async Task JournalAtivo_LeafDesconhecido_TrocaNormalmente()
    {
        var run = NewRun(ChainRef, "corrige a vulnerabilidade de autenticação");
        await SeedRoutingStateAsync(run, "auto/s1", role: "sidekick", declaredIndex: 1);

        var decision = await ChatRunExecutor.EvaluateFusionRoutingSeamCoreAsync(
            _config, _db, _events, run, Ctx(hasToolJournal: true), CancellationToken.None);

        Assert.That(decision, Is.Not.Null);
        Assert.That(decision!.NewModel, Is.EqualTo("auto/l1"));
    }

    // RF-006: o prompt de orquestração é role-based e estável — não pode
    // afirmar que o leaf inicial é permanentemente o Leader nem carregar
    // identidade de modelo que fique falsa após switch.
    [Test]
    public void FusionPrompt_RoleBased_SemIdentidadeDeLeafQueFicaFalsa()
    {
        var prompt = ChatRunExecutor.FusionPrompt("auto/s1, auto/s2");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(prompt, Does.Contain("Leader role"));
            Assert.That(prompt, Does.Contain("[fusion_router]"),
                "o prompt anuncia a nota estrutural de troca de leaf");
            Assert.That(prompt, Does.Contain("persistent"),
                "RF-007: o prompt orienta sidekick persistente por workstream");
            Assert.That(prompt, Does.Not.Contain("You are the Leader"),
                "identidade permanente de leaf ficaria falsa após switch");
            Assert.That(prompt, Does.Not.Contain("auto/l1"),
                "o prompt não carrega identidade do leaf inicial");
        }
    }
}
