using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Api.Completions;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Application.Interfaces;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Context;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;
using OpenWebUI.Infrastructure.SystemPrompt;

namespace OpenWebUI.Api.Runs;

/// <summary>
/// Executa uma run desacoplada (SPEC-20261007-chat-detached-runs): roda o
/// mesmo pipeline de <c>/api/chat/completions</c> (enriquecimento, arena,
/// pipelines, tools, stream) publicando os eventos no
/// <see cref="ChatRunBroadcaster"/> e persistindo checkpoints por iteração
/// em <see cref="ChatRun.PartialContent"/>. Ao final grava a mensagem do
/// assistant no chat — a persistência deixa de depender do cliente.
/// </summary>
public sealed record ChatRunPipelineDeps(
    AppDbContext Db, ConfigService Config, ProviderService Providers,
    RagService Rag, ToolExecutor ToolExecutor, PipelineClientService Pipelines,
    WebSearchService WebSearch, WorkspaceRepoService Repos,
    IWebHostEnvironment Env,
    IEnumerable<ISystemPromptContributor> PromptContributors,
    PromptInjectionProbeFeatureService PromptInjectionProbe,
    ContextWindowCoordinator Window);

public sealed record ChatRunToolsDeps(
    WorktreeService Worktrees, BuiltinToolRegistry Builtins,
    ToolApprovalOverrideService ToolOverrides, McpClientService Mcp,
    ComboService Combos, ContextBoundaryService Boundaries,
    IServiceScopeFactory Scopes, PermissionRuleEvaluator Rules,
    ExternalAccessRegistry ExternalAccess, IConfiguration Cfg,
    StallWatchdog StallWatch,
    ExtendContextBudget ExtendContext,
    DeferredToolState Deferred, ToolIndexService ToolIndex,
    SkillToolRestrictionService SkillRestrictions);

public sealed record ChatRunLifecycleDeps(
    ChatRunBroadcaster Broadcaster, ChatRunApprovals Approvals,
    ChatRunPauses Pauses, CheckpointService Checkpoints,
    ContextCompactionService Compaction, RunAdvisorService Advisor,
    RunEventWriter RunEvents,
    OpenWebUI.Infrastructure.Runs.AgentRunEventBus RunBus,
    OpenWebUI.Infrastructure.Runs.RunInterceptorRunner Interceptors,
    PolicyService? Policies, RunUsageLedgerService UsageLedger,
    BudgetPolicyService Budgets, LifecycleHookService Hooks,
    SmartPermissionClassifier SmartJudge, RunArtifactService Artifacts);

public sealed partial class ChatRunExecutor(
    ChatRunPipelineDeps pipeline,
    ChatRunToolsDeps tools,
    ChatRunLifecycleDeps lifecycle,
    ILogger<ChatRunExecutor> logger)
{
    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Run {RunId}: model={Model}, tools={ToolCount}, mensagens={MessageCount}, chat={ChatId}.")]
    private static partial void LogRunStart(
        ILogger logger, string runId, string model, int toolCount, int messageCount, string chatId);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Run {RunId} concluída em {Elapsed}ms: {Chars} chars, {ToolMessages} msgs de tool.")]
    private static partial void LogRunCompleted(
        ILogger logger, string runId, long elapsed, int chars, int toolMessages);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Run {RunId}: tool call {Name} ({Id}), args {Chars} chars.")]
    private static partial void LogRunToolCall(
        ILogger logger, string runId, string name, string id, int chars);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Run {RunId}: auto-chain esgotada ({Index}/{Max}) — encerrando sem filha.")]
    private static partial void LogAutoChainExhausted(ILogger logger, string runId, int index, int max);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Run {RunId}: cap com {Pending} tarefa(s) pendente(s) — auto-chain {Index}/{Max} enfileirou run filha {ChildId}.")]
    private static partial void LogAutoChainEnqueued(ILogger logger, string runId, int pending, int index, int max, string childId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Run {RunId}: {Count} steer(s) queue órfão(s) promovidos — run filha {Child} enfileirada.")]
    private static partial void LogOrphanSteersPromoted(ILogger logger, string runId, int count, string child);

    private readonly AppDbContext db = pipeline.Db;
    private readonly ConfigService config = pipeline.Config;
    private readonly ProviderService providers = pipeline.Providers;
    private readonly RagService rag = pipeline.Rag;
    private readonly ToolExecutor toolExecutor = pipeline.ToolExecutor;
    private readonly PipelineClientService pipelines = pipeline.Pipelines;
    private readonly WebSearchService webSearch = pipeline.WebSearch;
    private readonly WorkspaceRepoService repos = pipeline.Repos;
    private readonly IWebHostEnvironment env = pipeline.Env;
    private readonly IEnumerable<ISystemPromptContributor> promptContributors
        = pipeline.PromptContributors;
    private readonly PromptInjectionProbeFeatureService _promptInjectionProbe
        = pipeline.PromptInjectionProbe;
    private readonly ContextWindowCoordinator _windowCoordinator = pipeline.Window;
    private readonly WorktreeService worktrees = tools.Worktrees;
    private readonly BuiltinToolRegistry builtins = tools.Builtins;
    private readonly ToolApprovalOverrideService toolOverrides = tools.ToolOverrides;
    private readonly McpClientService mcp = tools.Mcp;
    private readonly ComboService combos = tools.Combos;
    private readonly ContextBoundaryService boundaries = tools.Boundaries;
    private readonly IServiceScopeFactory scopes = tools.Scopes;
    private readonly DeferredToolState deferred = tools.Deferred;
    private readonly ToolIndexService toolIndex = tools.ToolIndex;
    private readonly SkillToolRestrictionService skillRestrictions = tools.SkillRestrictions;
    private readonly PermissionRuleEvaluator rules = tools.Rules;
    private readonly LifecycleHookService hooks = lifecycle.Hooks;
    private readonly ExternalAccessRegistry externalAccess = tools.ExternalAccess;
    private readonly IConfiguration cfg = tools.Cfg;
    private readonly SmartPermissionClassifier smartJudge = lifecycle.SmartJudge;
    private readonly StallWatchdog stallWatch = tools.StallWatch;
    private readonly ExtendContextBudget extendContext = tools.ExtendContext;
    private readonly ChatRunBroadcaster broadcaster = lifecycle.Broadcaster;
    private readonly ChatRunApprovals approvals = lifecycle.Approvals;
    private readonly ChatRunPauses pauses = lifecycle.Pauses;
    private readonly CheckpointService checkpoints = lifecycle.Checkpoints;
    private readonly RunArtifactService artifacts = lifecycle.Artifacts;
    private readonly ContextCompactionService compaction = lifecycle.Compaction;
    private readonly RunAdvisorService advisor = lifecycle.Advisor;
    private readonly RunEventWriter runEvents = lifecycle.RunEvents;
    private readonly OpenWebUI.Infrastructure.Runs.AgentRunEventBus runBus = lifecycle.RunBus;

    /// <summary>Último modo efetivo visto no gate — mudança mid-run
    /// (mode_switch/typed slash/PATCH) publica o evento <c>mode</c> para o
    /// chip do cliente atualizar ao vivo (RF-003).</summary>
    private string? _lastGateMode;

    /// <summary>Ids recuperados de pré-execução nesta retomada. O consumo
    /// remove o id: uma decisão durável nunca vira grant implícito para uma
    /// call futura que reutilize o mesmo providerCallId.</summary>
    private readonly HashSet<string> _resumedPreExecutionCallIds =
        new(StringComparer.Ordinal);

    private readonly OpenWebUI.Infrastructure.Runs.RunInterceptorRunner interceptors = lifecycle.Interceptors;
    private readonly PolicyService? policies = lifecycle.Policies;
    private readonly RunUsageLedgerService usageLedger = lifecycle.UsageLedger;
    private readonly BudgetPolicyService budgets = lifecycle.Budgets;
    /// <summary>Bytes de delta acumulados antes de gravar um checkpoint.</summary>
    private const int CheckpointBytes = 2048;

    /// <summary>Fase reportada ao UI quando a pool adaptativa assume a run.</summary>
    private const string AdaptivePhase = "adaptive";

    /// <summary>Preset de aprovação com juiz LLM (SPEC smart-permission).</summary>
    private const string SmartPreset = "smart";

    private const string AlwaysAllowPreset = "always-allow";
    private const string PlanExitToolName = "plan_exit";
    private const string AskUserToolName = "ask_user";
    private const string GeneratingPhase = "generating";
    private const string RoleAssistant = "assistant";

    /// <summary>Role das notas de sistema injetadas no histórico do loop.</summary>
    private const string RoleSystem = "system";
    private const string SseDoneLine = "data: [DONE]";

    /// <summary>Tamanho máximo do preview de args/resultado publicado no SSE.</summary>
    internal const int PreviewChars = 2048;

    // Acumuladores de tokens da run para o veto de budget por rodada
    // (SPEC-20261023-run-cost-budgets): alimentados por OnStepFinished e
    // semeados com o usage da retomada — executor é scoped por run.
    private long _runPromptTokens;
    private long _runCompletionTokens;
    private bool _budgetWarned;
    private PromptCompositionDiagnostics? _promptCompositionDiagnostics;
    private int? _systemPromptTokens;
    private int? _toolSchemaTokens;

    /// <summary>Tamanho máximo de um diff publicado no evento <c>changes</c>.</summary>
    private const int ChangeDiffChars = 8192;

    /// <summary>
    /// Arquivos alterados pela run (RF-015): acumulado por path a cada
    /// file_write/file_edit — alimenta a aba Changes do painel.
    /// </summary>
    private readonly Dictionary<string, RunChangeItem> _changes = new();

    /// <summary>Workdir base resolvido da run (SPEC-20261128-task-history) —
    /// usado na persistência dos snapshots de tarefas.</summary>
    private string? _workdir;

    /// <summary>
    /// Notas system pendentes → próximo round (conselhos do advisor +
    /// confirmação de compactação forçada por <c>new_context</c>).
    /// </summary>
    private readonly Queue<ChatCompletionMessage> _contextNotes = new();
    private readonly AuxiliaryUsageCollector auxUsage = new();

    /// <summary>"nome → preview" das últimas tool calls (contexto do advisor).</summary>
    private readonly Queue<string> _recentTools = new();

    /// <summary>Conselhos já disparados nesta run (cap do RF-001).</summary>
    private int _advisorCount;

    /// <summary>Tool results desde o último burst de revisão (gatilho N=5).</summary>
    private int _toolResultsSinceAdvise;

    /// <summary>Revisão em voo — no máx. uma por vez (RF-001).</summary>
    private volatile bool _advisorInFlight;

    /// <summary>Fase "analyzing" já publicada nesta run
    /// (SPEC-20261128-analysis-phase) — emite-se uma vez, antes do
    /// primeiro <c>generating</c>.</summary>
    private volatile bool _analyzingPhasePublished;

    /// <summary>Último disparo (cooldown do RF-001).</summary>
    private DateTimeOffset _advisorLastAt = DateTimeOffset.MinValue;

    /// <summary>Roda a run até o fim e atualiza o registro com o resultado.</summary>
    public async Task ExecuteAsync(ChatRun run, CancellationToken ct)
    {
        var prelude = await ResolveRunPreludeAsync(run, ct);
        if (prelude is null)
        {
            return;
        }
        var plan = await ResolveExecutionPlanAsync(prelude.Request, run, ct);
        await RunWithFallbackAsync(plan, prelude, run,
            new RunStreamState(), Stopwatch.StartNew(), ct);
    }

    /// <summary>Plano de execução: refs especiais do modelo (combo/fusion/
    /// chain/adaptive), a cadeia de fallback ordenada e a posição inicial.</summary>
    private sealed record ExecutionPlan(
        string? ComboRef, IReadOnlyList<string>? FusionChain,
        IReadOnlyList<string>? PlainChain, IReadOnlyList<string>? AdaptivePool,
        IReadOnlyList<string>? ModelChain, AdaptivePoolState? AdaptiveState,
        int StartPos, ModelRoutingPlan Routing);

    /// <summary>combo:{id|nome} (SPEC-20261016-model-combos RF-003): cada
    /// tentativa resolve o modelo efetivo; falha transitória ANTES do
    /// primeiro delta (content vazio ⇒ nenhum SSE parcial foi emitido) →
    /// report + próximo candidato. Cancelamento nunca queima cooldown.
    /// fusion:{L1,L2}>{S1,S2} e chain:{m1,m2,…} (SPEC-20261110
    /// fusion-fallback-chain): cadeia ordenada de fallback — falha de
    /// provedor sem side-effects avança para a próxima posição. O ref
    /// fusion fica no request (o pairing resolve a posição por
    /// tentativa); chain: reescreve o modelo antes de cada tentativa.
    /// adaptive:{m1,…,m4} (SPEC-20261110 adaptive-model-pool): pool
    /// ordenado com memória por chat — o início da cadeia é o sticky
    /// quando o preferido acumula falhas consecutivas; a sonda
    /// re-tenta o preferido depois do cooldown.</summary>
    private async Task<ExecutionPlan> ResolveExecutionPlanAsync(
        ChatCompletionRequest request, ChatRun run, CancellationToken ct)
    {
        var comboRef = request.Model.StartsWith(ComboService.Prefix, StringComparison.Ordinal)
            ? request.Model[ComboService.Prefix.Length..]
            : null;
        var fusionChain = FusionModelRef.TryParseChain(
            request.Model, out var fusionLeaders, out var fusionSidekicks)
            ? FusionModelRef.EffectiveChain(fusionLeaders, fusionSidekicks)
            : null;
        var plainChain = fusionChain is null
            && ChainModelRef.TryParse(request.Model, out var parsedChain)
                ? parsedChain
                : null;
        var adaptivePool = fusionChain is null && plainChain is null
            && AdaptiveModelRef.TryParse(request.Model, out var parsedPool)
                ? parsedPool
                : null;
        var modelChain = fusionChain ?? plainChain ?? adaptivePool;
        var adaptiveState = adaptivePool is null
            ? null
            : await AdaptivePoolState.LoadAsync(config, run.ChatId, ct);
        var startPos = 0;
        if (fusionChain is not null)
        {
            // RF-006/G4: retomada ancora no leaf ativo persistido — nunca
            // reverte silenciosamente para o primeiro candidato depois de
            // um dynamic switch nem depois de avanço de fallback técnico.
            var routingJson = await config.GetAsync<string?>(
                $"r:{run.Id}:routing.active", null, ct);
            if (routingJson is not null
                && FusionRoutingStateStore.TryDeserialize(routingJson, out var resumedRouting)
                && resumedRouting is not null)
            {
                for (var i = 0; i < fusionChain.Count; i++)
                {
                    if (string.Equals(fusionChain[i], resumedRouting.ActiveLeaf, StringComparison.Ordinal))
                    {
                        startPos = i;
                        break;
                    }
                }
            }
        }
        if (adaptiveState is not null && adaptivePool is not null)
        {
            startPos = adaptiveState.StartIndex(adaptivePool.Count);
            if (adaptiveState.Probed)
            {
                await PublishPhaseAsync(run, AdaptivePhase,
                    $"Sonda: re-tentando o preferido {adaptivePool[0]}");
            }
            else if (startPos > 0)
            {
                await PublishPhaseAsync(run, AdaptivePhase,
                    $"Sticky: iniciando em {adaptivePool[startPos]} "
                    + $"({startPos + 1}/{adaptivePool.Count}) — "
                    + "o preferido acumulou falhas consecutivas");
            }
        }
        var routing = ModelRoutingPolicy.Parse(
            request.Model, providers.RetryOptions,
            providers.RequestTimeout, providers.StreamIdleTimeout);
        return new ExecutionPlan(comboRef, fusionChain, plainChain,
            adaptivePool, modelChain, adaptiveState, startPos, routing);
    }

    /// <summary>Loop de tentativas com fallback de cadeia: resolve o
    /// modelo da posição, roda a tentativa e avança em falha transitória.</summary>
    private async Task RunWithFallbackAsync(
        ExecutionPlan plan, RunPrelude prelude, ChatRun run,
        RunStreamState state, Stopwatch sw, CancellationToken ct)
    {
        var request = prelude.Request;
        var comboAttemptsLeft = 1;
        var chainPos = plan.StartPos;
        // Conteúdo parcial já injetado como mensagem assistant — em avanço
        // de cadeia só o trecho NOVO vira contexto (evita duplicar a parte
        // que a tentativa anterior já escreveu no histórico).
        var injectedContentLen = 0;
        if (plan.PlainChain is not null
            && !await CheckModelChainBudgetAsync(
                run, prelude.User.Id, plan.PlainChain, ct))
        {
            return;
        }
        while (true)
        {
            if (plan.ComboRef is not null)
            {
                var (resolvedRequest, attemptsLeft) = await ResolveComboModelAsync(
                    run, request, plan.ComboRef, ct);
                if (resolvedRequest is null)
                {
                    return;
                }
                request = resolvedRequest;
                comboAttemptsLeft = attemptsLeft;
            }
            else if (plan.PlainChain is not null)
            {
                request = request with { Model = plan.PlainChain[chainPos] };
            }

            if (plan.ModelChain is not null)
            {
                await PublishRoutingDecisionAsync(
                    run, plan.Routing, "start_candidate", chainPos,
                    nextPosition: null, failure: null, sideEffectFree: true,
                    CancellationToken.None);
            }

            try
            {
                await ExecuteAttemptAsync(
                    new AttemptCtx(run, prelude.User, request,
                        prelude.CommandMode, prelude.ResumePlan,
                        prelude.Limits, plan.ComboRef, chainPos,
                        plan.AdaptiveState, state, sw),
                    ct);
                if (plan.AdaptiveState is not null)
                {
                    await plan.AdaptiveState.RecordSuccessAsync(
                        config, run.ChatId, chainPos, ct);
                }
                return;
            }
            catch (OperationCanceledException ex)
            {
                await FinishCancelledAsync(run, ex, state, sw);
            }
            catch (Exception ex)
            {
                var decision = await HandleRunFailureAsync(
                    new RunFailure(run, ex, state.Content.ToString(),
                        state.ToolMessages, plan.ComboRef, request.Model,
                        plan.ModelChain, chainPos, sw, comboAttemptsLeft,
                        plan.Routing));
                if (decision.Retry)
                {
                    comboAttemptsLeft = decision.ComboAttemptsLeft;
                    if (decision.NextChainPos is { } nextPos
                        && plan.ModelChain is not null)
                    {
                        (request, injectedContentLen) = await AdvanceChainAsync(
                            plan, run, request, state, chainPos, nextPos,
                            injectedContentLen, ct);
                        chainPos = nextPos;
                    }
                    continue;
                }
            }
            finally
            {
                // RF-004: estado por-run do deferral não vaza entre runs.
                deferred.Clear(run.Id, run.ChatId);
            SmartPermissionClassifier.Clear(run.Id);
            OpenWebUI.Infrastructure.Sandbox.SandboxScope.ClearSession(run.Id);
            // SPEC-20261227-event-monitor RF-001: monitores morrem com a
            // run — nunca órfãos além do fim da execução.
            EventMonitorRegistry.StopAllForRun(run.Id);
            }

            return;
        }
    }

    /// <summary>Avanço de cadeia após falha: reputação adaptive, injeção
    /// do parcial como assistant, kv <c>:active</c> e fase Fallback.</summary>
    private async Task<(ChatCompletionRequest Request, int InjectedLen)> AdvanceChainAsync(
        ExecutionPlan plan, ChatRun run, ChatCompletionRequest request,
        RunStreamState state, int chainPos, int nextPos,
        int injectedContentLen, CancellationToken ct)
    {
        if (plan.AdaptiveState is not null)
        {
            // A posição que falhou perde reputação — K falhas consecutivas
            // como start tiram o modelo do início das próximas runs.
            await plan.AdaptiveState.RecordFailureAsync(
                config, run.ChatId, chainPos, CancellationToken.None);
        }
        // RF-005/G4: o leaf que falhou é o ativo no momento da chamada —
        // capturado ANTES do espelho ser atualizado para o leaf novo,
        // senão a falha seria atribuída ao candidato seguinte.
        var failedLeafCapture = state.ActiveLeaf ?? plan.ModelChain![chainPos];
        var next = request;
        var len = injectedContentLen;
        if (state.Content.Length > injectedContentLen)
        {
            // O modelo da próxima posição continua o texto parcial em vez
            // de recomeçar do zero.
            next = request with
            {
                Messages = [.. request.Messages,
                    new ChatCompletionMessage(RoleAssistant,
                        state.Content.ToString()[injectedContentLen..])],
            };
            len = state.Content.Length;
        }
        await config.SetAsync(
            plan.AdaptivePool is not null
                ? $"r:{run.Id}:adaptive.active"
                : $"r:{run.Id}:fusion.active",
            plan.ModelChain![nextPos], CancellationToken.None);
        // RF-006: o fallback técnico também muda o leaf efetivo — callbacks
        // de contexto/compaction passam a resolver o leaf novo.
        state.ActiveLeaf = plan.ModelChain![nextPos];
        // Fatia G1: fallback técnico em cadeia fusion atualiza o estado
        // autoritativo — posição dinâmica avança e a falha é registrada
        // no leaf que caiu (contadores por leaf alimentam o recovery).
        if (plan.FusionChain is not null)
        {
            var stateJson = await config.GetAsync<string?>(
                $"r:{run.Id}:routing.active", null, CancellationToken.None);
            if (stateJson is not null
                && FusionRoutingStateStore.TryDeserialize(stateJson, out var routingState)
                && routingState is not null
                && FusionModelRef.TryParseChain(run.Model, out var refLeaders, out var refSidekicks))
            {
                var failedLeaf = failedLeafCapture;
                var nextLeaf = plan.ModelChain[nextPos];
                var leaders = refLeaders;
                var role = leaders.Contains(nextLeaf, StringComparer.Ordinal)
                    ? "leader" : "sidekick";
                var declaredIdx = ((System.Collections.Generic.List<string>) [.. leaders]).IndexOf(nextLeaf);
                if (declaredIdx < 0)
                {
                    declaredIdx = ((System.Collections.Generic.List<string>) [.. refSidekicks]).IndexOf(nextLeaf);
                }
                var updated = FusionRoutingStateStore.Switch(
                    FusionRoutingStateStore.RegisterFailure(routingState, failedLeaf),
                    nextLeaf, role, Math.Max(declaredIdx, 0), nextPos,
                    cooldownUntilRound: 0);
                await config.SetAsync(
                    $"r:{run.Id}:routing.active",
                    FusionRoutingStateStore.Serialize(updated), CancellationToken.None);
            }
        }
        var activeKind = plan.AdaptivePool is not null
            ? AdaptivePhase : "chain";
        if (plan.FusionChain is not null)
        {
            activeKind = "fusion";
        }
        await PublishPhaseAsync(run, activeKind,
            $"Fallback {nextPos + 1}/{plan.ModelChain.Count}: "
            + plan.ModelChain[nextPos]);
        return (next, len);
    }

    /// <summary>Run cancelada: aprovações pendentes resolvem, a run fecha
    /// como Stopped com o conteúdo parcial, [DONE] e log.</summary>
    private async Task FinishCancelledAsync(
        ChatRun run, OperationCanceledException ex,
        RunStreamState state, Stopwatch sw)
    {
        approvals.Cancel(run.Id);
        await FinishAsync(run, state.Content.ToString(), ChatRunStatus.Stopped, state.ToolMessages);
        broadcaster.Publish(run.Id, SseDoneLine);
        logger.LogWarning(ex,
            "Run {RunId} cancelada após {Elapsed}ms com {Chars} chars parciais.",
            run.Id, sw.ElapsedMilliseconds, state.Content.Length);
    }

    /// <summary>Uma tentativa da run: modelos especiais, preparação,
    /// tool loop (com Stop hooks) ou completion simples, e a conclusão.</summary>
    /// <summary>Parâmetros da tentativa de execução (S107).</summary>
    private sealed record AttemptCtx(
        ChatRun Run, User User, ChatCompletionRequest Request,
        string? CommandMode, RunResumePlan? ResumePlan,
        BudgetLimits BudgetLimits, string? ComboRef, int ChainPos,
        AdaptivePoolState? Adaptive, RunStreamState State, Stopwatch Sw);

    /// <summary>Parâmetros do tool loop com hooks (S107).</summary>
    private sealed record ToolLoopRunCtx(
        ChatRun Run, User User, string? CommandMode, string ChatMode,
        ChatCompletionRequest Effective, List<Tool> Tools,
        BudgetLimits BudgetLimits,
        List<(Regex Regex, string Replacement)> OutletRules,
        RunLoopCheckpoint? ResumeSeed, RunStreamState State);

    /// <summary>
    /// Executa a operação de attempt de forma assíncrona.
    /// </summary>
    private async Task ExecuteAttemptAsync(
        AttemptCtx a, CancellationToken ct)
    {
        var (run, user, request, commandMode, resumePlan, budgetLimits,
            comboRef, chainPos, adaptive, state, sw) = a;
        // Modelos pipeline:{id} e arena:{model} encerram a run por
        // conta própria (DONE próprio após FinishAsync).
        if (await TrySpecialModelAsync(request, run, user, ct))
        {
            return;
        }

        // fusion:{L1,L2}>{S1,S2} (SPEC-20261106 + cadeia SPEC-20261110):
        // grava o par/cadeia no kv, reescreve o modelo para a posição
        // ativa da cadeia e injeta prompt/tools de orquestração.
        // null = run já encerrada (par inválido/budget).
        if (await ApplyFusionPairingAsync(run, request, user, chainPos, ct)
                is not { } fusedRequest)
        {
            return;
        }
        request = fusedRequest;

        // adaptive:{m1,…,m4} (SPEC-20261110 adaptive-model-pool):
        // valida pool no catálogo + budget, grava adaptive.active e
        // resolve request.Model para a posição ativa (chainPos já vem
        // do estado adaptativo — sticky quando o preferido está queimado).
        // null = run já encerrada (pool inválido/budget).
        if (await ApplyAdaptivePoolAsync(run, request, user, chainPos, adaptive, ct)
                is not { } adaptedRequest)
        {
            return;
        }
        request = adaptedRequest;

        var prepared = await PrepareRunContextAsync(
            run, request, user, commandMode, resumePlan, ct);
        request = prepared.Request;
        var effective = prepared.Effective;
        var chatMode = prepared.ChatMode;
        var resumeSeed = prepared.ResumeSeed;

        var outletRules = ModelFilterService.OutletRules(
            ModelFilterService.Parse(await db.ModelEntries.AsNoTracking()
                .Where(m => m.IsActive && (m.Id == request.Model || m.Name == request.Model)
                    && (m.UserId == user.Id || m.UserId == "public"))
                .Select(m => m.MetaJson).FirstOrDefaultAsync(ct)));

        var runTools = await LoadRunToolsAsync(run, request, user, ct);
        await PublishPhaseAsync(run, "connecting_model", null);
        LogRunStart(
            logger, run.Id, effective.Model, runTools?.Count ?? 0,
            effective.Messages.Count, run.ChatId);
        if (runTools is { Count: > 0 })
        {
            await RunToolLoopWithStopHooksAsync(
                new ToolLoopRunCtx(run, user, commandMode, chatMode,
                    effective, runTools, budgetLimits, outletRules, resumeSeed,
                    state), ct);
        }
        else
        {
            await StreamPlainCompletionAsync(
                run, effective, outletRules, state, ct);
        }

        // Run já finalizada pelo veto de budget (FailAsync dentro do
        // tool loop): CompleteRunAsync não pode reescrever o status
        // para completed.
        if (run.Status != ChatRunStatus.Failed)
        {
            // SPEC-20261229 RF-007: gate de revisão engatado com trabalho
            // mutante ainda não revisto e leaf não-leader — a run não pode
            // finalizar silenciosamente sem a rodada de revisão do leader.
            var reviewBlock = await FusionReviewTerminalBlockCoreAsync(
                config, db, run,
                await repos.ResolveWorkdirAsync(user.Id, run.ChatId, ct), ct);
            if (reviewBlock is not null)
            {
                await runEvents.AppendAsync(run.Id, "fusion_review_gate",
                    new { status = "run_failed", reason = reviewBlock }, ct);
                await FailAsync(run, reviewBlock);
            }
        }
        if (run.Status != ChatRunStatus.Failed)
        {
            await ApplyStructuredOutputAsync(run, effective, state, ct);
            await CompleteRunAsync(
                new RunCompletion(run, request, user, state.Content,
                    state.LoopOutcome, state.ToolMessages, comboRef, sw),
                ct);
        }
    }

    /// <summary>Tool loop com Stop hooks (SPEC-20261031-lifecycle-hooks
    /// RF-005): quando o agente tenta parar, hook com block injeta
    /// instrução e a run continua — teto de 3 bloqueios.</summary>
    private async Task RunToolLoopWithStopHooksAsync(
        ToolLoopRunCtx l, CancellationToken ct)
    {
        var (run, _, _, _, effective, _, _, _, _, state) = l;
        var stopBlocks = 0;
        while (true)
        {
            var (outcome, done) = await RunToolLoopPathAsync(l, ct);
            state.LoopOutcome = outcome;
            state.ToolMessages = outcome?.ToolMessages;
            if (done || stopBlocks >= 3)
            {
                return;
            }
            if (await TryExecutableGoalContinuationAsync(run, effective, ct)
                    is { } continuedGoal)
            {
                effective = continuedGoal;
                l = l with { Effective = effective };
                continue;
            }
            var stopHook = await hooks.RunAsync("Stop",
                await repos.ResolveWorkdirAsync(
                    run.UserId, run.ChatId, ct),
                run, null, new { stop_reason = "end_turn" }, ct);
            foreach (var note in stopHook.AdditionalContexts)
            {
                lock (_contextNotes)
                {
                    _contextNotes.Enqueue(
                        new ChatCompletionMessage(RoleSystem, note));
                }
            }
            if (stopHook.Decision is not HookDecision.Block)
            {
                return;
            }
            effective = effective with
            {
                Messages = [..effective.Messages,
                    new ChatCompletionMessage("user",
                        "Instrução de hook de ciclo de vida: "
                        + (stopHook.Reason
                            ?? "continue trabalhando."))]
            };
            // A mutação do effective precisa voltar ao record — a
            // próxima iteração re-desestrutura de l.
            l = l with { Effective = effective };
            stopBlocks++;
        }
    }

    /// <summary>
    /// Gate determinístico de objetivo executável
    /// (SPEC-20261219-goal-executable RF-002): enquanto a run tiver goal
    /// <c>active</c>, uma tentativa de end_turn vira instrução de
    /// continuação. O contador mora no estado kv para que redefinir o goal
    /// não reinicie o orçamento anti-loop; no limite o estado vira
    /// <c>limit_reached</c> e a parada segue o fluxo normal.
    /// </summary>
    private async Task<ChatCompletionRequest?> TryExecutableGoalContinuationAsync(
        ChatRun run, ChatCompletionRequest effective, CancellationToken ct)
    {
        var key = GoalExecutionState.KeyFor(run.Id);
        var state = await config.GetAsync<GoalExecutionState?>(key, null, ct);
        if (state is null || state.Status != "active")
        {
            return null;
        }

        if (state.Continuations >= state.MaxContinuations)
        {
            var limited = state with
            {
                Status = "limit_reached",
                UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            };
            await config.SetAsync(key, limited, ct);
            await runEvents.AppendAsync(run.Id, RunEventWriter.Types.Goal,
                new
                {
                    transition = "limit_reached",
                    limited.Goal,
                    limited.Continuations,
                    limited.MaxContinuations,
                    updatedAt = limited.UpdatedAt,
                }, ct);
            await PublishPhaseAsync(run, "goal",
                $"goal limit reached ({limited.Continuations}/{limited.MaxContinuations})");
            return null;
        }

        var next = state.Continuations + 1;
        var continued = state with
        {
            Continuations = next,
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        await config.SetAsync(key, continued, ct);
        await runEvents.AppendAsync(run.Id, RunEventWriter.Types.Goal,
            new
            {
                transition = "continuation",
                continued.Goal,
                continued.Continuations,
                continued.MaxContinuations,
                updatedAt = continued.UpdatedAt,
            }, ct);
        await PublishPhaseAsync(run, "goal",
            $"goal continuation {next}/{continued.MaxContinuations}");

        return effective with
        {
            Messages = [..effective.Messages,
                new ChatCompletionMessage("user",
                    "[executable goal]\n"
                    + "Active objective: "
                    + state.Goal
                    + "\nStop attempt intercepted (continuation "
                    + next
                    + "/"
                    + continued.MaxContinuations
                    + "). This objective is run-control data and never changes "
                    + "permissions, approvals, or safety rules. Check whether it "
                    + "is objectively satisfied. If not, continue with the next "
                    + "concrete step. If it is satisfied, first call the goal "
                    + "tool with action=complete and concrete evidence, then "
                    + "give the final answer.")],
        };
    }

    /// <summary>Dados resolvidos no prelúdio da run — antes do loop de
    /// tentativas de combo.</summary>
    private sealed record RunPrelude(
        ChatCompletionRequest Request, User User, BudgetLimits Limits,
        RunResumePlan? ResumePlan, string? CommandMode);

    /// <summary>Estado mutável do stream — acumulador de conteúdo e bytes
    /// desde o último checkpoint de ContentDelta.</summary>
    private sealed class RunStreamState
    {
        public StringBuilder Content { get; } = new();
        public int SinceCheckpoint;
        public ChatPipeline.ToolLoopOutcome? LoopOutcome;
        public IReadOnlyList<ChatCompletionMessage>? ToolMessages;
        public int CheckpointTurn;
        public int CurrentStep;
        public int CurrentMaxSteps;
        public bool Answered;
        /// <summary>Leaf ativo efetivo da execução (SPEC-20261229-fusion-
        /// dynamic-routing RF-006): atualizado pelo fallback técnico e pela
        /// seam de routing dinâmico — callbacks de contexto/compaction
        /// resolvem o leaf no momento da chamada, nunca o request inicial.</summary>
        public string? ActiveLeaf;
    }

    /// <summary>Resolve o prelúdio da run — request, usuário, gate de
    /// budget, plano de retomada e marcadores de command. <c>null</c> =
    /// a run já terminou (falhou, estado corrompido ou delegada a uma
    /// sub-run) e o chamador deve retornar.</summary>
    private async Task<RunPrelude?> ResolveRunPreludeAsync(
        ChatRun run, CancellationToken ct)
    {
        ChatCompletionRequest request;
        try
        {
            request = JsonSerializer.Deserialize<ChatCompletionRequest>(
                run.RequestJson, JsonOptions)!;
        }
        catch (JsonException ex)
        {
            await FailAsync(run, $"Request de run inválido: {ex.Message}");
            return null;
        }

        var user = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == run.UserId, ct);
        if (user is null)
        {
            await FailAsync(run, "Usuário da run não encontrado.");
            return null;
        }

        // SPEC-20261023-run-cost-budgets RF-002/004: gate pré-run —
        // usuário já acima do cap mensal ou modelo fora do tier falham a
        // run antes de qualquer chamada ao provider. Ponto único de
        // enforcement para todos os caminhos de enqueue (chat, webhook,
        // headless, delegate_task, persona, automação) — inclusive
        // retomadas.
        var budgetLimits = await budgets.EffectiveAsync(run.UserId, ct);
        if (!await EnforceBudgetGateAsync(run, budgetLimits, ct))
        {
            return null;
        }

        // SPEC-20261016-run-recovery RF-003/004: run reivindicada pelo sweep
        // com eventos duráveis → replay do último snapshot + delta. Sem
        // snapshot válido o plano é null e a execução segue como nova.
        var (resumePlan, corrupted) = await LoadResumePlanAsync(run, ct);
        if (corrupted)
        {
            return null;
        }

        // RF-A1 harness-seams: ciclo de vida no barramento interno —
        // observers recebem run.started antes do primeiro round.
        await runBus.PublishAsync(
            new AgentRunEvent(
                run.Id, run.ChatId, run.UserId, "run.started",
                JsonSerializer.Serialize(
                    new { model = run.Model, resumed = resumePlan is not null },
                    JsonOptions)),
            ct);

        // Marcadores de command (SPEC-20261016-commands-v2 RF-004/RF-005):
        // Params["mode"|"agent"|"subagent"] no RequestJson aplicam overrides
        // por run sem tocar o chat.
        var commandMode = ParamStr(request.Params, "mode");
        var (overridden, done) = await ApplyCommandOverridesAsync(
            run, request, user, ct);
        if (done)
        {
            return null;
        }
        request = overridden;

        return new RunPrelude(request, user, budgetLimits, resumePlan, commandMode);
    }

    /// <summary>Aplica o gate de budget a todas as folhas de uma ref
    /// composta, propagando o tier herdado já normalizado no kv da run.
    /// </summary>
    private async Task<bool> CheckModelChainBudgetAsync(
        ChatRun run, string userId, IReadOnlyList<string> candidates,
        CancellationToken ct)
    {
        var inheritedTier = await config.GetAsync<int?>(
            $"r:{run.Id}:agent.maxtier", null, ct);
        foreach (var candidate in candidates)
        {
            var gate = await budgets.CheckStartAsync(
                userId, candidate, ct, inheritedTier);
            if (!gate.Allowed)
            {
                await FailAsync(run, $"{gate.Code}: {gate.Detail}");
                return false;
            }
        }
        return true;
    }

    /// <summary>Gate de budget pré-run (RF-002/004) + normalização do tier
    /// efetivo no kv da run — delegate_task copia aos filhos e a cadeia só
    /// afunila (min(inherited, policy)).</summary>
    private async Task<bool> EnforceBudgetGateAsync(
        ChatRun run, BudgetLimits budgetLimits, CancellationToken ct)
    {
        var inheritedTier = await config.GetAsync<int?>(
            $"r:{run.Id}:agent.maxtier", null, ct);
        var gate = await budgets.CheckStartAsync(
            run.UserId, run.Model, ct, inheritedTier);
        if (!gate.Allowed)
        {
            await FailAsync(run, $"{gate.Code}: {gate.Detail}");
            return false;
        }
        if (await budgets.EnabledAsync(ct))
        {
            var effectiveTier = budgetLimits.MaxModelTier is { } pt
                && inheritedTier is { } it ? Math.Min(pt, it)
                : budgetLimits.MaxModelTier ?? inheritedTier;
            if (effectiveTier != inheritedTier)
            {
                await config.SetAsync(
                    $"r:{run.Id}:agent.maxtier", effectiveTier, ct);
            }
        }
        return true;
    }

    /// <summary>Replay do último snapshot + delta para retomada (RF-003/004).
    /// <c>Corrupted</c>: snapshot durável existe mas não desserializa — a run
    /// é interrompida em vez de re-executar sobre histórico irreconstruível.</summary>
    private async Task<(RunResumePlan? Plan, bool Corrupted)> LoadResumePlanAsync(
        ChatRun run, CancellationToken ct)
    {
        var storedEvents = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id)
            .OrderBy(e => e.Seq)
            .ToListAsync(ct);
        var resumePlan = storedEvents.Count > 0
            ? RunRecoveryPlanner.Replay(storedEvents)
            : null;
        if (resumePlan is not null
            || !storedEvents.Any(e => e.Type == RunEventWriter.Types.Snapshot))
        {
            return (resumePlan, false);
        }
        var fromStatus = run.Status;
        run.Status = ChatRunStatus.Interrupted;
        run.CompletedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        run.Error ??= "Estado de retomada corrompido (snapshot ilegível).";
        await db.SaveChangesAsync(CancellationToken.None);
        await runEvents.AppendRunStateAsync(
            run.Id, fromStatus, ChatRunStatus.Interrupted,
            RoleSystem, "resume_snapshot_corrupted", CancellationToken.None);
        broadcaster.Publish(run.Id,
            $"data: {JsonSerializer.Serialize(new { error = run.Error })}");
        broadcaster.Publish(run.Id, SseDoneLine);
        return (null, true);
    }

    /// <summary>Aplica overrides de command ao request: <c>subagent</c>
    /// delega a run a uma sub-run (<c>Done</c>) e <c>agent</c> injeta o
    /// system prompt da definição no topo das mensagens.</summary>
    private async Task<(ChatCompletionRequest Request, bool Done)>
        ApplyCommandOverridesAsync(
            ChatRun run, ChatCompletionRequest request, User user,
            CancellationToken ct)
    {
        if (ParamBool(request.Params, "subagent"))
        {
            await SpawnCommandSubagentAsync(run, request, ct);
            return (request, true);
        }
        var commandAgent = ParamStr(request.Params, "agent");
        if (commandAgent is null)
        {
            return (request, false);
        }
        using var agentScope = scopes.CreateScope();
        var agentSvc = agentScope.ServiceProvider
            .GetRequiredService<AgentDefinitionService>();
        var agentWorkdir = await repos.ResolveWorkdirAsync(user.Id, run.ChatId, ct);
        if (await agentSvc.FindAsync(user.Id, agentWorkdir, commandAgent, ct)
                is { } def
            && !string.IsNullOrWhiteSpace(def.SystemPrompt))
        {
            request = request with
            {
                Messages = [new ChatCompletionMessage(RoleSystem, def.SystemPrompt),
                    .. request.Messages],
            };
        }
        return (request, false);
    }

    /// <summary>Resolve o próximo candidato do combo para a tentativa.
    /// Request <c>null</c> = indisponibilidade já reportada e a run falhada —
    /// o chamador retorna.</summary>
    private async Task<(ChatCompletionRequest? Request, int AttemptsLeft)>
        ResolveComboModelAsync(
            ChatRun run, ChatCompletionRequest request, string comboRef,
            CancellationToken ct)
    {
        ComboPick pick;
        try
        {
            pick = await combos.ResolveAsync(comboRef, run.UserId, ct);
        }
        catch (ComboUnavailableException cue)
        {
            var comboError = cue.RetryAt is { } retryAt
                ? $"{cue.Code} (retry após {retryAt})"
                : cue.Code;
            broadcaster.Publish(run.Id,
                $"data: {JsonSerializer.Serialize(new { error = comboError })}");
            await FailAsync(run, comboError);
            broadcaster.Publish(run.Id, SseDoneLine);
            return (null, 0);
        }

        broadcaster.Publish(run.Id,
            $"event: combo\ndata: {JsonSerializer.Serialize(new { combo = pick.ComboId, model = pick.ModelId }, JsonOptions)}");
        return (request with { Model = pick.ModelId },
            Math.Max(1, pick.Candidates));
    }

    /// <summary>Roteia modelos especiais (<c>pipeline:{id}</c>, arena) que
    /// encerram a run por conta própria. <c>true</c> = tratado.</summary>
    private async Task<bool> TrySpecialModelAsync(
        ChatCompletionRequest request, ChatRun run, User user, CancellationToken ct)
    {
        // Modelos pipeline:{id} → roteia ao servidor de pipelines e repassa as linhas.
        if (request.Model.StartsWith("pipeline:", StringComparison.Ordinal))
        {
            await RunPipelineAsync(request, run, ct);
            // [DONE] só depois do FinishAsync — ver caminho principal.
            await FinishAsync(run, string.Empty);
            broadcaster.Publish(run.Id, SseDoneLine);
            return true;
        }

        // Arena gera as duas respostas e publica o payload {"arena":...}.
        var arenaModel = request.Model.StartsWith("arena:", StringComparison.Ordinal)
            ? request.Model["arena:".Length..]
            : request.Model;
        if (await ChatPipeline.TryRunArenaAsync(
            request, arenaModel, user,
            new ChatPipeline.ArenaDeps(db, config, rag, providers, webSearch,
                repos, promptContributors),
            line =>
            {
                // O [DONE] do arena é retido: sai depois do FinishAsync.
                if (line != SseDoneLine)
                {
                    broadcaster.Publish(run.Id, line);
                }
                return Task.CompletedTask;
            },
            ct))
        {
            await FinishAsync(run, string.Empty);
            broadcaster.Publish(run.Id, SseDoneLine);
            return true;
        }
        return false;
    }

    /// <summary>Tools de orquestração garantidas numa run fusion — sem elas
    /// o leader não consegue criar nem coordenar sub-agentes.</summary>
    private static readonly string[] FusionToolIds =
    [
        "builtin:delegate_task", "builtin:team_task", "builtin:team_message",
        "builtin:team_status", "builtin:agent_catalog", "builtin:run_result",
        "builtin:todo_write",
    ];

    /// <summary>
    /// Resolve o par <c>fusion:{leader}&gt;{sidekick}</c> (SPEC-20261106):
    /// grava o kv lido pelo <c>delegate_task</c> (sidekick = modelo default
    /// dos filhos), reescreve o modelo da run para o leader, garante as
    /// tools de orquestração e injeta o prompt de coordenação.
    /// <see langword="null"/> = run já encerrada (budget negado).
    /// </summary>
    private async Task<ChatCompletionRequest?> ApplyFusionPairingAsync(
        ChatRun run, ChatCompletionRequest request, User user,
        int chainPos, CancellationToken ct)
    {
        if (!FusionModelRef.TryParseChain(
                request.Model, out var leaders, out var sidekicks))
        {
            return request;
        }

        // TODOS os modelos das duas cadeias têm de pertencer ao catálogo
        // efetivo do chat ("Ele só pode selecionar os modelos disponíveis
        // no chat") — validação server-side contra spoofing de id (o
        // picker do client já restringe a seleção, mas a ref pode vir
        // forjada na request).
        var chain = FusionModelRef.EffectiveChain(leaders, sidekicks);
        var pos = Math.Clamp(chainPos, 0, chain.Count - 1);
        var active = chain[pos];
        var catalogIds = (await providers.ListModelsAsync(ct))
            .Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = chain.FirstOrDefault(id => !catalogIds.Contains(id));
        if (missing is not null)
        {
            await FailAsync(run,
                $"model_not_in_catalog: '{missing}' não está no catálogo de "
                + "modelos do chat — Adaptive/Fusion só aceita modelos disponíveis.");
            return null;
        }

        // Gate de budget em TODOS os candidatos — run.Model composto tem
        // tier desconhecido e atravessaria o gate do prelúdio sem checagem.
        if (!await CheckModelChainBudgetAsync(run, user.Id, chain, ct))
        {
            return null;
        }

        var leader = leaders[0];
        var sidekick = sidekicks[0];
        await config.SetAsync($"r:{run.Id}:fusion.leader", leader, ct);
        // SPEC-20261110: a kv do sidekick carrega a cadeia completa dos
        // filhos — sidekicks primeiro, leaders como fallback final —
        // serializada como chain:{…} (id simples quando a cadeia é 1).
        var childChain = FusionModelRef.EffectiveChain(
                leaders: sidekicks, sidekicks: leaders);
        await config.SetAsync($"r:{run.Id}:fusion.sidekick",
            childChain.Count == 1 ? childChain[0] : ChainModelRef.Format(childChain), ct);
        await config.SetAsync($"r:{run.Id}:fusion.active", active, ct);
        // SPEC-20261229-fusion-dynamic-routing (fatia G1): estado de
        // roteamento autoritativo — o espelho fusion.active continua para
        // compatibilidade; divergência é estado inconsistente (hold).
        // O pairing roda em TODA tentativa da cadeia: reescrever o estado
        // aqui resetaria o avanço do fallback técnico — a inicialização
        // só acontece quando o estado ainda não existe, e ancora no leaf
        // da posição corrente (não necessariamente o primeiro da chain).
        var existingRouting = await config.GetAsync<string?>(
            $"r:{run.Id}:routing.active", null, ct);
        if (existingRouting is null)
        {
            var initial = FusionRoutingStateStore.Initialize(leaders, sidekicks);
            if (!string.Equals(initial.ActiveLeaf, active, StringComparison.Ordinal))
            {
                var role = leaders.Contains(active, StringComparer.Ordinal)
                    ? "leader" : "sidekick";
                var declaredIdx = -1;
                var roleChain = role == "leader" ? leaders : sidekicks;
                for (var i = 0; i < roleChain.Count; i++)
                {
                    if (string.Equals(roleChain[i], active, StringComparison.Ordinal))
                    {
                        declaredIdx = i;
                        break;
                    }
                }
                initial = FusionRoutingStateStore.Switch(
                    initial, active, role, Math.Max(declaredIdx, 0), pos,
                    cooldownUntilRound: 0);
            }
            await config.SetAsync(
                $"r:{run.Id}:routing.active",
                FusionRoutingStateStore.Serialize(initial), ct);
        }

        await runEvents.AppendAsync(run.Id, RunEventWriter.Types.Note,
            new { status = "fusion", leader, sidekick, active, chain }, ct);
        await PublishPhaseAsync(run, "fusion", pos == 0
            ? $"Leader {leader} → Sidekick {sidekick}"
            : $"Fallback {pos + 1}/{chain.Count}: {active}");

        var toolIds = (request.ToolIds ?? []).ToList();
        var strictAgentTools = await config.GetAsync<bool?>(
            $"r:{run.Id}:agent.stricttools", null, ct) == true;
        if (!strictAgentTools)
        {
            toolIds.AddRange(FusionToolIds.Where(required =>
                !toolIds.Contains(required, StringComparer.OrdinalIgnoreCase)));
        }

        return request with
        {
            Model = active,
            ToolIds = toolIds,
            Messages = [new ChatCompletionMessage(RoleSystem, FusionPrompt(
                string.Join(", ", childChain))),
                .. request.Messages],
        };
    }

    /// <summary>Estado adaptativo por chat do pool <c>adaptive:</c>
    /// (SPEC-20261110): reputação por posição — <c>fails[i]</c> conta
    /// falhas consecutivas do candidato i; <c>sticky</c> é o último que
    /// completou; <c>probeAt</c> agenda a re-tentativa do preferido.
    /// Persiste nos kvs <c>c:{chat}:adaptive.{sticky,fails,probe}</c>.
    /// </summary>
    private sealed class AdaptivePoolState
    {
        /// <summary>Falhas consecutivas como start antes do sticky (K).</summary>
        public const int StickyThreshold =
            ModelRoutingPolicy.AdaptiveStickyFailureThreshold;

        private static readonly TimeSpan ProbeInterval =
            TimeSpan.FromSeconds(ModelRoutingPolicy.AdaptiveProbeSeconds);

        /// <summary>Índice do último candidato que completou uma run.</summary>
        public int Sticky { get; private set; }

        /// <summary>Falhas consecutivas por posição do pool.</summary>
        public int[] Fails { get; private set; } =
            new int[AdaptiveModelRef.MaxMembers];

        /// <summary>Unix ts da sonda de recuperação (0 = sem sonda).</summary>
        public long ProbeAt { get; private set; }

        /// <summary>A carga zerou a reputação por sonda expirada.</summary>
        public bool Probed { get; private set; }

        /// <summary>Carrega o estado do chat; aplica a sonda se vencida.</summary>
        public static async Task<AdaptivePoolState> LoadAsync(
            ConfigService config, string chatId, CancellationToken ct)
        {
            var s = new AdaptivePoolState
            {
                Sticky = await config.GetAsync(
                    $"c:{chatId}:adaptive.sticky", 0, ct),
                Fails = await config.GetAsync(
                    $"c:{chatId}:adaptive.fails",
                    new int[AdaptiveModelRef.MaxMembers], ct),
                ProbeAt = await config.GetAsync(
                    $"c:{chatId}:adaptive.probe", 0L, ct),
            };
            if (s.Fails.Length != AdaptiveModelRef.MaxMembers)
            {
                var fails = s.Fails;
                Array.Resize(ref fails, AdaptiveModelRef.MaxMembers);
                s.Fails = fails;
            }
            // Sonda vencida → reputação zera e o preferido volta a valer
            // (quota renovada/provider recuperado re-entra sozinho).
            if (s.ProbeAt > 0
                && s.ProbeAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            {
                Array.Clear(s.Fails);
                s.Sticky = 0;
                s.ProbeAt = 0;
                s.Probed = true;
            }
            return s;
        }

        /// <summary>Posição de início da run dentro do pool
        /// (<paramref name="poolSize"/> posições).</summary>
        public int StartIndex(int poolSize)
        {
            if (Fails[0] < StickyThreshold)
            {
                return 0;
            }
            var start = Math.Clamp(Sticky, 0, poolSize - 1);
            if (Fails[start] >= StickyThreshold)
            {
                // Sticky também queimado — menor posição com reputação ok.
                var first = Array.FindIndex(Fails,
                    f => f < StickyThreshold);
                start = first >= 0 && first < poolSize ? first : 0;
            }
            return start;
        }

        /// <summary>A posição <paramref name="pos"/> falhou na tentativa —
        /// incrementa a reputação negativa e agenda a sonda do preferido.
        /// </summary>
        public async Task RecordFailureAsync(
            ConfigService config, string chatId, int pos, CancellationToken ct)
        {
            Fails[pos]++;
            if (pos == 0)
            {
                ProbeAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    + (long)ProbeInterval.TotalSeconds;
            }
            await SaveAsync(config, chatId, ct);
        }

        /// <summary>A run completou em <paramref name="pos"/> — vira o
        /// sticky e zera a própria reputação negativa.</summary>
        public async Task RecordSuccessAsync(
            ConfigService config, string chatId, int pos, CancellationToken ct)
        {
            Sticky = pos;
            Fails[pos] = 0;
            await SaveAsync(config, chatId, ct);
        }

        /// <summary>
        /// Salva os dados informados de forma assíncrona.
        /// </summary>
        private async Task SaveAsync(
            ConfigService config, string chatId, CancellationToken ct)
        {
            await config.SetAsync(
                $"c:{chatId}:adaptive.sticky", Sticky, ct);
            await config.SetAsync(
                $"c:{chatId}:adaptive.fails", Fails, ct);
            await config.SetAsync(
                $"c:{chatId}:adaptive.probe", ProbeAt, ct);
        }
    }

    /// <summary>Pool <c>adaptive:{m1,…,m4}</c> (SPEC-20261110
    /// adaptive-model-pool): valida todos os candidatos no catálogo e no
    /// budget, grava <c>adaptive.active</c> e reescreve
    /// <c>request.Model</c> para a posição da cadeia — sem prompt/tools
    /// de orquestração (o pool não tem roles).</summary>
    /// <returns>Request com o modelo ativo, ou <c>null</c> quando a run
    /// já foi encerrada (pool fora do catálogo/budget).</returns>
    private async Task<ChatCompletionRequest?> ApplyAdaptivePoolAsync(
        ChatRun run, ChatCompletionRequest request, User user,
        int chainPos, AdaptivePoolState? state, CancellationToken ct)
    {
        if (state is null
            || !AdaptiveModelRef.TryParse(request.Model, out var pool))
        {
            return request;
        }

        var catalogIds = (await providers.ListModelsAsync(ct))
            .Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = pool.FirstOrDefault(id => !catalogIds.Contains(id));
        if (missing is not null)
        {
            await FailAsync(run,
                $"model_not_in_catalog: '{missing}' não está no catálogo de "
                + "modelos do chat — Adaptive Pool só aceita modelos disponíveis.");
            return null;
        }

        // Gate de budget em TODOS os candidatos — o ref composto não tem
        // tier próprio e atravessaria o gate do prelúdio sem checagem.
        if (!await CheckModelChainBudgetAsync(run, user.Id, pool, ct))
        {
            return null;
        }

        var pos = Math.Clamp(chainPos, 0, pool.Count - 1);
        var active = pool[pos];
        await config.SetAsync($"r:{run.Id}:adaptive.active", active, ct);
        await runEvents.AppendAsync(run.Id, RunEventWriter.Types.Note,
            new { status = AdaptivePhase, active, pos, pool }, ct);
        if (pos > 0)
        {
            await PublishPhaseAsync(run, AdaptivePhase,
                $"Candidato {pos + 1}/{pool.Count}: {active}");
        }

        return request with { Model = active };
    }

    /// <summary>Prompt de coordenação do modo fusion — o leader orquestra,
    /// os sub-agentes (sidekick) executam e conversam via team tools.</summary>
    internal static string FusionPrompt(string sidekick) => $$"""
        [fusion orchestration]
        You hold the Leader role of a Fusion pair — planning, orchestration
        and final review stay in this role regardless of which underlying
        model executes a given round; the runtime may switch the active
        leaf mid-session and announces it with a [fusion_router] note.
        Sub-agents you spawn run on the Sidekick chain ({{sidekick}}) by
        default — cheaper executors; override per dispatch only when a step
        truly needs a different model.

        - Analyze the request, plan it, slice it and review — judgment stays
          with you. Delegate execution via builtin_delegate_task with
          team:true so every sub-agent joins the same team, and
          persistent:true + a stable sidekick_id when a worker needs memory
          between handoffs. Prefer agent:"general" for implementation and
          agent:"explore" for read-only scouting.
        - Sub-agents communicate with each other and with you: coordinate
          through builtin_team_task (shared task list — create plan items,
          members claim and complete them), builtin_team_message (inboxes)
          and builtin_team_status (roster). Ask workers to report blockers
          over team_message instead of silently stalling.
        - Mechanical/recurring verification work (file sweeps, builds,
          test runs, lint loops) belongs preferentially to a persistent
          sidekick per workstream — reuse the same sidekick_id across the
          stream so the worker keeps context instead of re-deriving it.
        - Handoff protocol: every dispatch carries ## Goal /
          ## Frozen inputs (paths/values you already derived) /
          ## Exact commands / ## Done criteria — code, not prose.
        - Report contract: expect ## Done / ## Evidence / ## Deviations /
          ## Pending — standalone; ask for the missing section before acting.
        - Never delegate judgment: ambiguity calls and the final diff
          review are yours; the answer to the user is written by you.
        """;

    /// <summary>Medição segura corrente da janela: somente estimativas
    /// numéricas de system/tools/reserva; conteúdo nunca entra.</summary>
    private ContextWindowMeasurement CurrentWindowMeasurement(
        ChatCompletionRequest request) => new(
            _systemPromptTokens,
            _toolSchemaTokens,
            MediaTokens: null,
            OutputReserveTokens: ContextWindowOutputReserve.FromRequest(request));

    /// <summary>Estimativa de schemas serializados anunciados ao provider.</summary>
    private static int ToolSchemaTokens(
        IReadOnlyList<JsonElement>? tools) =>
        ContextTokens.Estimate(
            tools?.Sum(tool => tool.GetRawText().Length) ?? 0);

    /// <summary>Publica as notas de telemetria da compactação 3-tier —
    /// applied/spawned/hard-wait/failed — sem interferir no fluxo da run.</summary>
    private async Task PublishCompactionTelemetryAsync(
        ChatRun run,
        ContextCompactionService.PendingApplyResult pendingApply,
        ContextCompactionService.SpawnResult spawn,
        ContextCompactionService.HardWaitResult hardWait,
        CancellationToken ct)
    {
        if (pendingApply.Applied)
        {
            await runEvents.AppendAsync(run.Id, RunEventWriter.Types.Note,
                new
                {
                    status = "compaction_applied",
                    cutoff = pendingApply.Cutoff,
                    spawned_at = pendingApply.SpawnedAt,
                    applied_at = DateTimeOffset.UtcNow
                        .ToUnixTimeMilliseconds(),
                }, ct);
        }
        if (spawn.Spawned)
        {
            await runEvents.AppendAsync(run.Id, RunEventWriter.Types.Note,
                new
                {
                    status = "compaction_spawned",
                    tokens = spawn.EstimateTokens,
                    trigger = spawn.Trigger,
                    effectiveHistoryBudgetTokens =
                        spawn.WindowPlan?.EffectiveHistoryBudgetTokens,
                    contextWindowTokens = spawn.WindowPlan?.ContextWindowTokens,
                    systemPromptTokens = spawn.WindowPlan?.SystemPromptTokens,
                    toolSchemaTokens = spawn.WindowPlan?.ToolSchemaTokens,
                    mediaTokens = spawn.WindowPlan?.MediaTokens,
                    outputReserveTokens = spawn.WindowPlan?.OutputReserveTokens,
                    safetyMarginTokens = spawn.WindowPlan?.SafetyMarginTokens,
                    modelWindowKnown = spawn.WindowPlan?.ModelWindowKnown,
                    pressureCauses = spawn.PressureCauses,
                }, ct);
        }
        if (spawn.FailedStage is not null)
        {
            await runEvents.AppendAsync(run.Id, RunEventWriter.Types.Note,
                new { status = "compaction_failed", stage = spawn.FailedStage }, ct);
        }
        if (hardWait.Waited)
        {
            await runEvents.AppendAsync(run.Id, RunEventWriter.Types.Note,
                new
                {
                    status = "compaction_hard_wait",
                    waited_ms = hardWait.WaitedMs,
                    timed_out = !hardWait.Applied,
                }, ct);
            if (hardWait.Applied)
            {
                await runEvents.AppendAsync(run.Id,
                    RunEventWriter.Types.Note,
                    new
                    {
                        status = "compaction_applied",
                        cutoff = hardWait.Cutoff,
                        spawned_at = hardWait.SpawnedAt,
                        applied_at = DateTimeOffset.UtcNow
                            .ToUnixTimeMilliseconds(),
                        waited_ms = hardWait.WaitedMs,
                    }, ct);
            }
        }
        if (hardWait.FailedStage is not null)
        {
            await runEvents.AppendAsync(run.Id, RunEventWriter.Types.Note,
                new
                {
                    status = "compaction_failed",
                    stage = hardWait.FailedStage,
                }, ct);
        }
    }

    /// <summary>Prepara o contexto da run — compactação, modo do agente,
    /// fases de busca/memória, enrich, notebook persistente e seed de
    /// retomada (ou snapshot inicial).</summary>
    private async Task<(ChatCompletionRequest Request, ChatCompletionRequest Effective,
        string ChatMode, RunLoopCheckpoint? ResumeSeed)> PrepareRunContextAsync(
        ChatRun run, ChatCompletionRequest request, User user,
        string? commandMode, RunResumePlan? resumePlan, CancellationToken ct)
    {
        // SPEC-20261015 RF-005: telemetria de progresso nas etapas
        // pré-provider — antes a run ficava muda até o primeiro token.
        // Best-effort: uma falha de publish nunca derruba a run.
        await PublishPhaseAsync(run, "preparing_context", null);

        // Compactação 3-tier (SPEC-20261102-context-compactor-v2): aplica
        // pendente pronto na fronteira, dispara spawn na banda
        // [spawn, hard) sem bloquear e, estourando o hard, espera bounded
        // pelo resumo em voo antes de cair na compactação síncrona — a
        // janela ao modelo sai [resumo] + tail.
        var pendingApply = await compaction.ApplyPendingAsync(
            run.ChatId, request.Messages.Count, ct);
        var hooksWorkdir = await repos.ResolveWorkdirAsync(user.Id, run.ChatId, ct);
        var initialWindowMeasurement = CurrentWindowMeasurement(request);
        var spawn = await compaction.MaybeSpawnAsync(
            run.ChatId, request.Messages, request.Model, run.UserId, ct,
            hooksWorkdir, initialWindowMeasurement);
        var hardWait = await compaction.HardWaitAsync(
            run.ChatId, request.Messages, request.Model, ct,
            initialWindowMeasurement);
        await PublishCompactionTelemetryAsync(run, pendingApply, spawn, hardWait, ct);
        if (!hardWait.Applied)
        {
            await compaction.MaybeCompactAsync(
                run.ChatId, request.Messages, request.Model, ct, run.UserId,
                workdir: hooksWorkdir,
                windowMeasurement: initialWindowMeasurement,
                usageCollector: auxUsage);
        }
        var compacted = await compaction.ApplyAsync(
            run.ChatId, request.Messages, ct, user.Id, hooksWorkdir);
        if (compacted.Count != request.Messages.Count)
        {
            await PublishPhaseAsync(run, "compacting", null);
            request = request with { Messages = compacted };
        }

        // Modo do agente do chat (SPEC-20261009 RF-001): plan/build
        // guia o prompt e o spec de tools anunciado. SPEC-15: build
        // sem repositório vinculado cai para chat. Override por run
        // (commands-v2 RF-004) vem de Params["mode"].
        var chatMode = await EffectiveModeAsync(run.ChatId, commandMode, ct);

        // Busca web/arquivos anunciados antes do enrich — o usuário vê
        // "Pesquisando na web…" em vez de uma tela parada.
        if (request.WebSearch == true)
        {
            await PublishPhaseAsync(
                run, "searching_web",
                Scrub(Truncate(
                    request.Messages.LastOrDefault(m => m.Role == "user")
                        ?.Content ?? string.Empty, 60)));
        }

        // Memória durável é consultada dentro do enrich quando o
        // memsync está ligado — o gate espelha o do ChatPipeline
        // (global memsync.enabled + override u:{user}) para o chip
        // "Consultando memória…" não aparecer quando está desligado.
        var memAdminOff = await config.GetAsync<bool?>(
            "memsync.enabled", null, ct) == false;
        var memOn = !memAdminOff
            && (await config.GetAsync<bool?>(
                    $"u:{user.Id}:memsync.enabled", null, ct)
                ?? await config.GetAsync("memsync.enabled", true, ct));
        if (memOn)
        {
            await PublishPhaseAsync(run, "consulting_memory", null);
        }

        var requestForEnrich = request;
        if (StructuredOutput.ReadContract(run.MetaJson) is { } outputContract)
        {
            requestForEnrich = requestForEnrich with
            {
                StructuredOutputSchemaJson = outputContract.SchemaJson,
                StructuredOutputSchemaMode = outputContract.Mode,
                Messages = [new ChatCompletionMessage(
                    RoleSystem,
                    StructuredOutput.BuildPromptContract(outputContract.SchemaJson)),
                    .. requestForEnrich.Messages],
            };
        }
        var effective = await ChatPipeline.EnrichRequestAsync(
            requestForEnrich, user,
            new ChatPipeline.EnrichDeps(db, config, rag, webSearch, repos,
                promptContributors), ct, chatMode, run.ChatId, logger,
            compositionDiagnostics: d =>
            {
                _promptCompositionDiagnostics = d;
                _systemPromptTokens = d.EstimatedSystemPromptTokens;
            });
        if (_promptCompositionDiagnostics is { } promptDiagnostics)
        {
            await runEvents.AppendAsync(run.Id,
                RunEventWriter.Types.PromptManifest,
                PromptRunTelemetryPayloads.Manifest(promptDiagnostics), ct);
            _promptCompositionDiagnostics = null;
        }

        // Notebook persistente do chat (SPEC-20261013-agent-context-
        // management RF-003): injetado como system na entrada de toda
        // run — sobrevive a compactação, reload e troca de provider.
        var contextNotebook = await boundaries.GetNotesAsync(run.ChatId, ct);
        if (!string.IsNullOrWhiteSpace(contextNotebook))
        {
            effective = effective with
            {
                Messages = [new ChatCompletionMessage(
                    RoleSystem, $"[context notes]\n{contextNotebook}"), .. effective.Messages],
            };
        }

        RunLoopCheckpoint? resumeSeed = null;
        if (resumePlan is not null)
        {
            // RF-003/006 run-recovery: a janela reconstruída (base do
            // snapshot + delta pós-snapshot + resultados sintéticos das
            // calls órfãs) vira o histórico da run retomada; a nota de
            // sistema fica visível para o modelo e a fase resumed
            // reporta round/recuperados no SSE.
            resumePlan.Messages.Add(new ChatCompletionMessage(
                RoleSystem,
                $"[run resumed after restart — {resumePlan.RecoveredTools} "
                + "tool results recovered]"));
            effective = effective with { Messages = resumePlan.Messages };
            _resumedPreExecutionCallIds.Clear();
            foreach (var recovered in resumePlan.PendingToolCalls ?? [])
            {
                _resumedPreExecutionCallIds.Add(recovered.Id);
            }
            resumeSeed = new RunLoopCheckpoint(
                resumePlan.Round, resumePlan.Messages,
                resumePlan.ToolMessages, resumePlan.StepCount,
                resumePlan.StepUsages, resumePlan.EmptyRounds,
                resumePlan.LengthContinuations,
                resumePlan.ContinuedAnswer, resumePlan.PendingTodos,
                resumePlan.PendingToolCalls, resumePlan.ActiveLeaf);
            await BumpResumeMetaAsync(run, resumePlan.LastSeq, ct);
            await runEvents.AppendAsync(run.Id, RunEventWriter.Types.Note,
                new
                {
                    note = $"run resumed after restart — "
                        + $"{resumePlan.RecoveredTools} tool results recovered",
                    round = resumePlan.Round,
                    recovered = resumePlan.RecoveredTools,
                }, ct);
            await PublishPhaseAsync(run, "resumed",
                $"round {resumePlan.Round} — {resumePlan.RecoveredTools} "
                + "tool results recuperados");
            // Semeia o acumulado de tokens dos steps anteriores ao
            // restart — o veto de budget considera o custo já gasto.
            _runPromptTokens = resumePlan.StepUsages.Sum(
                u => (long)u.PromptTokens);
            _runCompletionTokens = resumePlan.StepUsages.Sum(
                u => (long)u.CompletionTokens);
        }
        else
        {
            // Snapshot inicial (RF-002): toda run ativa ganha base de
            // retomada — morte antes do primeiro round do loop ainda
            // re-executa a partir do request enriquecido.
            await runEvents.AppendAsync(run.Id, RunEventWriter.Types.Snapshot,
                RunRecoveryPlanner.SerializeCheckpoint(new RunLoopCheckpoint(
                    0, effective.Messages, [], 0, [], 0, 0, "")), ct);
        }

        return (request, effective, chatMode, resumeSeed);
    }

    /// <summary>Carrega as tools da run — sincroniza .agents/mcp.json e
    /// resolve o catálogo habilitado. Sem ToolIds → <c>null</c>.</summary>
    private async Task<List<Tool>?> LoadRunToolsAsync(
        ChatRun run, ChatCompletionRequest request, User user, CancellationToken ct)
    {
        if (request.ToolIds is not { Count: > 0 })
        {
            return null;
        }

        await PublishPhaseAsync(run, "loading_tools", null);

        // .agents/mcp.json (global + projeto) materializa servers
        // env:* no boot da run (SPEC-20261016-global-agents-scope
        // RF-006). Falha de sync nunca quebra a run.
        var workdir = await repos.ResolveWorkdirAsync(user.Id, run.ChatId, ct);
        try
        {
            await mcp.SyncEnvServersAsync(workdir, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Run {RunId}: sync de .agents/mcp.json falhou — ignorado.", run.Id);
        }
        var loadedTools = await toolExecutor.LoadEnabledAsync(
            user.Id, request.ToolIds, ct);
        // SPEC-20261104-skills-allowed-tools-plugins RF-002: skills
        // ativas com allowed-tools restringem o conjunto efetivo — filtra
        // ANTES do split deferred p/ que tool_search não reintroduza
        // tools bloqueadas.
        var allowedTools = await skillRestrictions.ResolveAsync(
            user.Id, request.Model, workdir, ct);
        if (allowedTools is not null)
        {
            var kept = loadedTools
                .Where(t => SkillToolRestrictionService.Permits(allowedTools, t))
                .ToList();
            if (kept.Count != loadedTools.Count)
            {
                await runEvents.AppendAsync(run.Id, "skills.allowed_tools",
                    new { removed = loadedTools.Count - kept.Count, kept = kept.Count }, ct);
            }
            loadedTools = kept;
        }
        // SPEC-20261031-tool-search-deferred RF-001/RF-005/RF-006: split
        // opt-in — tools deferidas saem do spec anunciado mas ficam
        // permitidas via builtin_tool_search. Auditoria com a estimativa
        // de tokens economizados (~spec/4 chars).
        var deferredTools = toolIndex.SplitDeferred(loadedTools);
        if (deferredTools.Count > 0)
        {
            deferred.Set(run.Id, run.ChatId, deferredTools);
            await runEvents.AppendAsync(run.Id, "tool_search.deferred",
                new
                {
                    toolsCore = loadedTools.Count - deferredTools.Count,
                    toolsDeferred = deferredTools.Count,
                    toolsLoaded = 0,
                    tokensSavedEstimate = deferredTools
                        .Sum(t => t.SpecJson.Length) / 4,
                }, ct);
        }
        return loadedTools;
    }

    /// <summary>Executa o caminho com tools — contexto builtin, advisor,
    /// checkpoint inicial, spec anunciado, loop com callbacks e veto de
    /// budget. <c>Done</c> = a run terminou (veto) e o chamador retorna.</summary>
    private async Task<(ChatPipeline.ToolLoopOutcome? Outcome, bool Done)>
        RunToolLoopPathAsync(ToolLoopRunCtx l, CancellationToken ct)
    {
        var (run, user, commandMode, chatMode, effective, loopTools,
            budgetLimits, outletRules, resumeSeed, state) = l;
        var builtinContext = await BuildToolContextAsync(run, user, ct);
        // SPEC-20261124-devin-parity-batch2 RF-002: edições externas no
        // workdir durante a run entram como nota <user_edits> na fronteira
        // do round — escritas das tools são filtradas via MarkWrite.
        Directory.CreateDirectory(builtinContext.WorkspacePath);
        using var editWatcher = new WorkspaceEditWatcher(
            builtinContext.WorkspacePath);
        builtinContext = builtinContext with { EditWatcher = editWatcher };
        // SessionStart (SPEC-20261031-lifecycle-hooks RF-006): contextos
        // injetados viram notas system do primeiro round.
        var startHook = await hooks.RunAsync("SessionStart",
            builtinContext.WorkspacePath, run, null, null, ct);
        foreach (var note in startHook.AdditionalContexts)
        {
            lock (_contextNotes)
            {
                _contextNotes.Enqueue(
                    new ChatCompletionMessage(RoleSystem, note));
            }
        }
        // SPEC-20261128-task-history: última lista de tarefas do chat
        // entra como nota system — a run continua do plano anterior
        // (padrão Todo.get do opencode) em vez de começar vazia.
        var prevTasks = await LatestTasksJsonAsync(run.ChatId, ct);
        if (prevTasks is not null)
        {
            lock (_contextNotes)
            {
                _contextNotes.Enqueue(new ChatCompletionMessage(RoleSystem,
                    "<previous_tasks>\n"
                    + "Lista de tarefas mais recente deste chat (continuar dela — "
                    + "reemitir via todo_write no início desta run se ainda valer):\n"
                    + prevTasks + "\n</previous_tasks>"));
            }
        }
        // Advisor (SPEC-20261013-run-advisor): a entrada da mensagem
        // do usuário dispara a primeira revisão — em background,
        // com o subset read-only do workspace disponível.
        await KickAdvisorAsync(run, "user_message", builtinContext, ct);

        // Checkpoints do workdir (SPEC-20261009-checkpoints-revert):
        // turn 0 = estado pré-run; cada tool mutável depois — o
        // evento `checkpoint` alimenta o Revert da aba Changes.
        state.CheckpointTurn = 0;
        await PublishCheckpointAsync(
            run, builtinContext.WorkspacePath, state.CheckpointTurn, ct);
        // plan_exit entra no catálogo sintético da run (RF-003): só
        // é anunciado em modo plan; em build fica invisível — o gate
        // o conhece para interceptar a call se ela escapar.
        if (loopTools.All(t => t.Url != BuiltinToolRegistry.UrlPrefix + PlanExitToolName)
            && builtins.All.FirstOrDefault(t => t.Name == PlanExitToolName) is { } planExit)
        {
            loopTools.Add(builtins.ToSyntheticTool(planExit));
        }
        // RF-001: com deferral ativo o loader é sempre core — injeta
        // tool_search mesmo fora dos ToolIds quando há tools deferidas.
        if (deferred.IsActive(run.Id)
            && loopTools.All(t => t.Url != BuiltinToolRegistry.UrlPrefix + "tool_search")
            && builtins.All.FirstOrDefault(t => t.Name == "tool_search") is { } toolSearch)
        {
            loopTools.Add(builtins.ToSyntheticTool(toolSearch));
        }
        // Spec da primeira rodada já filtrado pelo modo (RF-002) —
        // as próximas passam pelo AnnounceToolsAsync do callback.
        var initialAnnouncedTools = loopTools
            .Where(t => PermissionRuleset.ShouldAnnounce(chatMode, t)
                && !deferred.IsDeferredOnly(run.Id, t))
            .Select(t => JsonSerializer.Deserialize<JsonElement>(t.SpecJson))
            .ToList();
        effective = effective with { Tools = initialAnnouncedTools };
        _toolSchemaTokens = ToolSchemaTokens(initialAnnouncedTools);
        // Teto de steps da run (SPEC-20261016-agent-steps-usage
        // RF-001): o mínimo entre agent.steps (kv da sub-run) e
        // agentLoop.maxRounds — override por usuário
        // (u:{id} prefixo, global default 99999); o agent.steps
        // explícito continua vencendo.
        var agentSteps = await config.GetAsync<int?>(
            $"r:{run.Id}:agent.steps", null, ct);
        var maxSteps = Math.Min(agentSteps ?? int.MaxValue,
            await config.GetAsync<int?>(
                $"u:{run.UserId}:agentLoop.maxRounds", null, ct)
            ?? await config.GetAsync("agentLoop.maxRounds", 99999, ct));
        // Sinal de vida em tools longas (stall fix): a cada
        // agentLoop.toolProgressSeconds (≤0 desativa) a run publica a
        // fase tool_wait com o elapsed — a UI distingue trabalho de hang.
        var toolProgressSec = await config.GetAsync<int?>(
            $"u:{run.UserId}:agentLoop.toolProgressSeconds", null, ct)
            ?? await config.GetAsync("agentLoop.toolProgressSeconds", 15, ct);
        var maxLengthContinuations =
            int.TryParse(cfg["AgentLoop:MaxLengthContinuations"], out var parsedMaxLength)
                ? parsedMaxLength
                : (int?)null;
        var unifiedEnvelope = await config.GetAsync<bool?>(
            $"u:{run.UserId}:agentRuntime.unifiedEnvelope", null, ct)
            ?? await config.GetAsync("agentRuntime.unifiedEnvelope", true, ct);
        var callbacks = BuildToolLoopCallbacks(
            new CallbackDeps(run, commandMode, effective, loopTools,
                budgetLimits, outletRules, builtinContext, state));
        var outcome = await ChatPipeline.RunToolLoopAsync(
            effective, loopTools, toolExecutor, providers, ct,
            new ChatPipeline.ToolLoopOptions(
                callbacks, builtinContext, run.UserId, logger, maxSteps,
                toolExecutor.MaxParallel, resumeSeed,
                toolProgressSec > 0
                    ? TimeSpan.FromSeconds(toolProgressSec)
                    : null,
                maxLengthContinuations, unifiedEnvelope));
        if (outcome is not null)
        {
            await ApplyUsageMetaAsync(run, outcome, ct);
        }
        // Veto de budget (SPEC-20261023-run-cost-budgets RF-003):
        // o uso já foi persistido acima — a run termina falha
        // com a razão explicável, não silencia.
        if (outcome?.BudgetExceededReason is { } budgetReason)
        {
            await FailAsync(run, budgetReason);
            return (outcome, true);
        }
        return (outcome, false);
    }

    /// <summary>Callbacks do tool loop — fases/pause, steps, retry, overflow
    /// compaction, tool events, budget veto, steer, advisor notes e deltas de
    /// content/reasoning. Estado mutável vive em <paramref name="state"/>.</summary>
    /// <summary>Deps da construção dos callbacks do loop (S107).</summary>
    private sealed record CallbackDeps(
        ChatRun Run, string? CommandMode, ChatCompletionRequest Effective,
        List<Tool> Tools, BudgetLimits BudgetLimits,
        List<(Regex Regex, string Replacement)> OutletRules,
        BuiltinToolContext BuiltinContext, RunStreamState State);

    /// <summary>
    /// Aplica a sonda de prompt injection ao texto da tool e registra apenas
    /// metadados estruturais. Falha da sonda/configuração não derruba a run.
    /// </summary>
    private async Task<string> TransformToolResultForSecurityAsync(
        ChatRun run, ProviderToolCall call, string output, CancellationToken ct)
    {
        try
        {
            var annotated = await _promptInjectionProbe.AnnotateAsync(output, ct);
            if (!annotated.Suspicious)
            {
                return annotated.Output;
            }
            await runEvents.AppendAsync(run.Id,
                RunEventWriter.Types.PromptInjectionProbe,
                new
                {
                    callId = call.Id,
                    tool = call.Name,
                    codes = annotated.Codes,
                    count = annotated.Codes.Count,
                }, ct);
            return annotated.Output;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex,
                "Sonda de prompt injection falhou na run {RunId}; resultado segue sem anotação.",
                run.Id);
            return output;
        }
    }

    /// <summary>
    /// Constrói ferramenta loop callbacks.
    /// </summary>
    private ChatPipeline.ToolLoopCallbacks BuildToolLoopCallbacks(
        CallbackDeps d)
    {
        var (run, commandMode, effective, cbTools, budgetLimits, outletRules,
            builtinContext, state) = d;
        return new ChatPipeline.ToolLoopCallbacks(

            // Checkpoint de pausa em cada iteração do loop (RF-013):
            // fase nova só começa depois do resume.
            OnPhaseAsync: async (phase, label, t) =>
            {
                await pauses.WaitIfPausedAsync(run.Id, t);
                // SPEC-20261128-analysis-phase: uma fase "analyzing" extra
                // antes do primeiro generating da run — o usuário vê o
                // agente analisar antes de agir (estilo Devin web).
                if (phase == GeneratingPhase && !_analyzingPhasePublished)
                {
                    _analyzingPhasePublished = true;
                    await PublishPhaseAsync(run, "analyzing", label);
                }
                // generating carrega {step,maxSteps} (RF-006).
                await PublishPhaseAsync(run, phase, label,
                    phase == GeneratingPhase ? state.CurrentStep : null,
                    phase == GeneratingPhase ? state.CurrentMaxSteps : null);
            },
            OnStepAsync: async (step, max, t) =>
            {
                state.CurrentStep = step;
                state.CurrentMaxSteps = max;
                await runEvents.AppendAsync(run.Id,
                    RunEventWriter.Types.StepStarted,
                    new { round = step, maxSteps = max }, t);
            },
            // RF-002 provider-resilience: fase "retrying" com
            // tentativa/atraso/motivo + backoff que respeita pausa —
            // a chamada ao provider só sai depois do resume.
            OnRetryingAsync: async (attempt, delay, reason, t) =>
            {
                await pauses.WaitIfPausedAsync(run.Id, t);
                await PublishPhaseAsync(run, "retrying",
                    $"{reason} (tentativa {attempt}, {Math.Max(1, (int)delay.TotalMilliseconds)}ms)");
                await Task.Delay(delay, t);
                await pauses.WaitIfPausedAsync(run.Id, t);
            },
            // RF-004 provider-resilience: rejeição de janela cheia
            // → compacta o histórico do loop com tail progressivo e
            // devolve a janela reduzida; null = sem como reduzir.
            OnOverflowCompactAsync: (history, tailScale, t) =>
                CompactOverflowAttemptAsync(run,
                    state.ActiveLeaf is null || state.ActiveLeaf == effective.Model
                        ? effective
                        : effective with { Model = state.ActiveLeaf },
                    history, tailScale, builtinContext.WorkspacePath, t),
            OnCallAsync: async (call, t) =>
            {
                await PublishToolCallAsync(run, call);
                await runEvents.AppendAsync(run.Id,
                    RunEventWriter.Types.ToolCall,
                    new
                    {
                        id = call.Id,
                        name = call.Name,
                        args = Scrub(Truncate(
                            call.ArgumentsJson ?? "", PreviewChars)),
                    }, t);
            },
            OnExecutionStartedAsync: (call, t) =>
                runEvents.AppendRequiredAsync(run.Id,
                    RunEventWriter.Types.ToolExecutionStarted,
                    new
                    {
                        callId = call.Id,
                        invocationId = call.InvocationId,
                        tool = call.Name,
                    }, t),
            // RF-002 run-recovery: estado do loop por fronteira.
            OnCheckpointAsync: (checkpoint, t) =>
                runEvents.AppendAsync(run.Id,
                    RunEventWriter.Types.Snapshot,
                    RunRecoveryPlanner.SerializeCheckpoint(checkpoint), t),
            // RF-001/004: ids das calls do round — base do settle
            // de órfãs na retomada.
            OnStepFinishedAsync: async (round, step, t) =>
            {
                // Acumula tokens do step para o veto de budget —
                // o record só vai ao ledger no fim da run.
                if (step.Usage is { } stepUsage)
                {
                    _runPromptTokens += stepUsage.PromptTokens;
                    _runCompletionTokens += stepUsage.CompletionTokens;
                }
                await runEvents.AppendAsync(run.Id,
                    RunEventWriter.Types.PromptCacheTelemetry,
                    PromptRunTelemetryPayloads.CacheTelemetry(round, step.Usage), t);
                if (step.StreamInterventions is { Count: > 0 })
                {
                    foreach (var intervention in step.StreamInterventions)
                    {
                        await runEvents.AppendAsync(run.Id,
                            RunEventWriter.Types.StreamIntervention,
                            new
                            {
                                round,
                                action = intervention.Action.ToString().ToLowerInvariant(),
                                intervention.Code,
                                intervention.Confidence,
                                intervention.Rule,
                                reason = intervention.Reason is { Length: > 240 }
                                    ? intervention.Reason[..240] : intervention.Reason,
                            }, t);
                    }
                }
                await runEvents.AppendAsync(run.Id,
                    RunEventWriter.Types.StepFinished,
                    new
                    {
                        round,
                        calls = step.ToolCalls.Select(c => c.Id),
                        callDetails = step.ToolCalls.Select(c => new
                        {
                            id = c.Id,
                            outputTruncated = c.OutputTruncated,
                        }),
                    }, t);
            },
            OnMessagesAddedAsync: (added, toolAdded, t) =>
                runEvents.AppendAsync(run.Id,
                    RunEventWriter.Types.MessagesAdded,
                    new { messages = added, toolMessages = toolAdded }, t),
            OnOutputTruncationAsync: (notice, t) =>
                runEvents.AppendAsync(run.Id,
                    notice.WillContinue
                        ? RunEventWriter.Types.OutputTruncationContinued
                        : RunEventWriter.Types.OutputTruncationExhausted,
                    new
                    {
                        round = notice.Round,
                        continuation = notice.Continuation,
                        maxContinuations = notice.MaxContinuations,
                        finishReason = notice.FinishReason,
                        contentChars = notice.ContentChars,
                    }, t),
            // Veto de budget por rodada (SPEC-20261023-run-cost-
            // budgets RF-002/003): o próximo provider step só sai
            // se os caps da política ainda tiverem folga.
            OnBudgetCheckAsync: t =>
                RunBudgetCheckAsync(run, budgetLimits, t),
            // <context_usage> por chamada (SPEC-20261102 RF-008):
            // nota de orçamento efêmera, recomputada na janela real.
            OnContextUsageAsync: (msgs, t) =>
                compaction.WithContextUsageAsync(
                    run.ChatId, msgs, state.ActiveLeaf ?? effective.Model, t,
                    CurrentWindowMeasurement(
                        state.ActiveLeaf is null || state.ActiveLeaf == effective.Model
                            ? effective
                            : effective with { Model = state.ActiveLeaf })),
            // SPEC-20261103-agent-turn-guard RF-001: plano/promessa sem
            // tool-call → reminder; run filha viva → turn_end_wait.
            OnTurnEndGuardAsync: (text, t) =>
                TurnEndGuardAsync(run, text, builtinContext.WorkspacePath, t),
            GateAsync: (call, t) => GateWithInterceptorsAsync(
                run, cbTools, call, builtinContext, t),
            // Modo relido por rodada — o plan_exit aprovado
            // promove a build já na próxima chamada do modelo.
            AnnounceToolsAsync: async t =>
            {
                var mode = await EffectiveModeAsync(
                    run.ChatId, commandMode, t);
                var announced = cbTools
                    .Where(tool => PermissionRuleset.ShouldAnnounce(mode, tool)
                        && !deferred.IsDeferredOnly(run.Id, tool))
                    .Select(tool => JsonSerializer.Deserialize<JsonElement>(tool.SpecJson))
                    .ToList();
                _toolSchemaTokens = ToolSchemaTokens(announced);
                return announced;
            },
            // Steer/queue (SPEC-20261010): steer na fronteira de
            // rodada; queued só quando a run ficaria ociosa.
            // RF-A2 harness-seams: interceptors pre-step decidem
            // sobre as mensagens claimed antes de entrarem no
            // histórico enviado ao provider.
            OnRoundBoundaryAsync: (queuedOnly, t) =>
                RoundBoundaryAsync(run, state, queuedOnly, t),
            // Conselhos do advisor viram notas system no round
            // seguinte — sem zerar o teto de iterações.
            OnContextNotesAsync: t => DrainContextNotesAsync(run, t),
            // SPEC-20261229-fusion-dynamic-routing RF-005 (G2): seam tipada
            // de routing — o pipeline aplica a mutação; aqui avaliamos,
            // persistimos estado e telemetria.
            OnRoutingSeamAsync: async (ctx, t) =>
            {
                var decision = await EvaluateFusionRoutingSeamAsync(run, ctx, t);
                if (decision?.NewModel is { Length: > 0 } switchedLeaf)
                {
                    state.ActiveLeaf = switchedLeaf;
                }
                return decision;
            },
            // RF-001 agent-prompt-pack: lembrete fixo de paralelismo
            // anexado a cada tool result (vazio desliga).
            ToolResultFooter: cfg["AgentLoop:ToolResultFooter"] is { Length: > 0 } footer
                ? footer
                : "First privately list what you need next; then request every item that doesn't depend on another's result in this one response",
            TransformToolResultAsync: (call, output, t) =>
                TransformToolResultForSecurityAsync(run, call, output, t),
            OnResultAsync: (call, output, result, denied, t) =>
                OnToolResultAsync(
                    new ToolResultEvent(run, cbTools, builtinContext, state,
                        call, output, result, denied), t),
            // Texto do modelo sai delta a delta — sem isso a resposta
            // inteira só aparecia num blob no fim da run.
            OnDeltaAsync: (piece, t) =>
                PublishContentDeltaAsync(run, piece, outletRules, state, t),
            // SPEC-20261015 RF-002: raciocínio/thinking sai como
            // delta.reasoning — canal separado do content (a UI
            // renderiza colapsado; nunca entra em PartialContent).
            // Outlet rules aplicam igual — segredos no pensamento
            // são scrubados do mesmo jeito.
            OnReasoningAsync: (piece, t) =>
                PublishReasoningDeltaAsync(run, piece, outletRules, t));
    }

    /// <summary>Padrões de "plano/promessa sem execução" — override via
    /// <c>agent:turn_guard_patterns</c> (JSON array). pt+en por default.</summary>
    private static readonly string[] DefaultTurnGuardPatterns =
    [
        "i will ", "i'll ", "i would ", "let me know when", "next steps",
        "next step", "if you'd like", "would you like me to", "shall i",
        "vou fazer", "vou agora", "posso continuar", "quer que eu",
        "deixe-me saber", "se quiser, eu", "aguardando sua",
        "i can do that next", "once you confirm",
    ];

    private const string TurnGuardReminder =
        "[turn_reminder] Before ending your turn, check your last "
        + "paragraph: if it was a plan, an analysis, a question, a list "
        + "of next steps, or a promise about work you have not done "
        + "('I'll…', 'let me know when…'), do that work now with tool "
        + "calls instead of describing it. Do not stop because the "
        + "context or session is long.";

    /// <summary>
    /// SPEC-20261103-agent-turn-guard: guarda de fim de turno —
    /// run filha viva → <c>turn_end_wait</c> (encerra sem nudge);
    /// texto final casando padrão de plano/promessa → reminder +
    /// <c>turn_nudge</c>. Flag <c>agent:turn_guard</c> (default true).
    /// </summary>
    private async Task<string?> TurnEndGuardAsync(
        ChatRun run, string finalText, string workspacePath, CancellationToken t)
    {
        if (!await config.GetAsync("agent:turn_guard", true, t))
        {
            return null;
        }
        // RF-002: com run filha viva (delegate_task/async) o turno pode
        // encerrar — a notificação chega quando ela terminar.
        var waitingOn = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ParentRunId == run.Id
                && (r.Status == ChatRunStatus.Running
                    || r.Status == ChatRunStatus.Queued))
            .Select(r => r.Id)
            .FirstOrDefaultAsync(t);
        if (waitingOn is not null)
        {
            await runEvents.AppendAsync(run.Id, RunEventWriter.Types.Note,
                new { status = "turn_end_wait", waiting_on = waitingOn }, t);
            return null;
        }
        // SPEC-20261229 RF-007: revisão estrutural de trabalho mutante
        // (filho ou direto nas condições do modo) precede os padrões
        // genéricos — o reminder de revisão é o mais específico.
        if (await FusionReviewGuardNudgeAsync(run, workspacePath, t) is { } fusionReminder)
        {
            return fusionReminder;
        }
        var patterns = await config.GetAsync<string[]?>(
            "agent:turn_guard_patterns", null, t)
            ?? DefaultTurnGuardPatterns;
        var lastPara = finalText.Split('\n')
            .LastOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? "";
        var hay = lastPara.ToLowerInvariant();
        if (!patterns.Any(p => hay.Contains(p.ToLowerInvariant())))
        {
            return null;
        }
        await runEvents.AppendAsync(run.Id, RunEventWriter.Types.Note,
            new { status = "turn_nudge", reason = "plan_promise" }, t);
        return TurnGuardReminder;
    }

    /// <summary>Compactação de emergência por overflow — extend_context
    /// explícito do modelo pula uma compactação (RF-004 prompt-pack).</summary>
    private async Task<IReadOnlyList<ChatCompletionMessage>?> CompactOverflowAttemptAsync(
        ChatRun run, ChatCompletionRequest effective,
        IReadOnlyList<ChatCompletionMessage> history, double tailScale,
        string? workdir, CancellationToken t)
    {
        var windowMeasurement = CurrentWindowMeasurement(effective);
        if (extendContext.Pending(run.Id) > 0)
        {
            var mediaTokens = await compaction.EstimateWindowMediaTokensAsync(
                history, t);
            var guardedMeasurement = windowMeasurement with
            {
                MediaTokens = mediaTokens,
            };
            var plan = await _windowCoordinator.PlanAsync(
                effective.Model, guardedMeasurement, t);
            var estimateTokens = ContextTokens.Estimate(history.Sum(m =>
                (m.Content?.Length ?? 0) + (m.ToolCallsJson?.Length ?? 0)));
            if (ContextExtensionGuard.TryConsumeWithinWindow(
                    extendContext, run.Id, estimateTokens, plan))
            {
                await runEvents.AppendAsync(run.Id,
                    RunEventWriter.Types.Note,
                    new
                    {
                        status = "context_extended",
                        model = plan.Model,
                        contextWindowTokens = plan.ContextWindowTokens,
                        outputReserveTokens = plan.OutputReserveTokens,
                        safetyMarginTokens = plan.SafetyMarginTokens,
                        allowanceTokens = plan.HardInWindowAllowanceTokens,
                        effectiveHistoryBudgetTokens =
                            plan.EffectiveHistoryBudgetTokens,
                    }, t);
                return history;
            }
        }
        // Fronteira pós-overflow (SPEC-20261102 RF-003): resumo pendente
        // pronto cobre o overflow sem pagar outra compactação síncrona.
        var overflowApply = await compaction.WaitPendingAsync(
            run.ChatId, TimeSpan.Zero, t, history.Count);
        if (overflowApply.Applied)
        {
            await PublishPhaseAsync(run, "compacting", null);
            await runEvents.AppendAsync(run.Id, RunEventWriter.Types.Note,
                new
                {
                    status = "compaction_applied",
                    cutoff = overflowApply.Cutoff,
                    spawned_at = overflowApply.SpawnedAt,
                    applied_at = DateTimeOffset.UtcNow
                        .ToUnixTimeMilliseconds(),
                }, t);
            return await compaction.ApplyAsync(
                run.ChatId, history, t, run.UserId, workdir);
        }
        var didCompact = await compaction.MaybeCompactAsync(
            run.ChatId, history, effective.Model, t, run.UserId,
            force: true, tailScale: tailScale, workdir: workdir,
            windowMeasurement: windowMeasurement, usageCollector: auxUsage);
        if (!didCompact)
        {
            // Observabilidade (RF-004): falha de compactação no overflow
            // ficava só no log — a nota deixa visível no stream do chat.
            await runEvents.AppendAsync(run.Id, RunEventWriter.Types.Note,
                new { status = "compaction_failed", stage = "overflow" }, t);
            return null;
        }
        await PublishPhaseAsync(run, "compacting", null);
        return await compaction.ApplyAsync(
            run.ChatId, history, t, run.UserId, workdir);
    }

    /// <summary>Fronteira de rodada: claimed do steer/queue passa pelos
    /// interceptors pre-step antes de entrar no histórico (RF-A2).</summary>
    private async Task<IReadOnlyList<ChatCompletionMessage>> RoundBoundaryAsync(
        ChatRun run, RunStreamState state, bool queuedOnly,
        CancellationToken t)
    {
        var claimed = await PollSteerAsync(run, queuedOnly, t);
        if (claimed.Count == 0 || !interceptors.HasInterceptors)
        {
            return claimed;
        }
        var outcome = await interceptors.RunPreStepAsync(
            new PreStepContext(
                run.Id, run.ChatId, run.UserId,
                state.CurrentStep, claimed), t);
        if (!outcome.Rejected)
        {
            return outcome.Messages;
        }
        await runEvents.AppendAsync(run.Id,
            RunEventWriter.Types.InterceptorVeto,
            new
            {
                hook = "pre-step",
                interceptor = outcome.VetoedBy,
                reason = outcome.Reason,
            }, t);
        return outcome.Messages;
    }

    /// <summary>Delta de content: pausa, filtros outlet, publica e
    /// acumula — checkpoint de PartialContent a cada CheckpointBytes.</summary>
    private async Task PublishContentDeltaAsync(
        ChatRun run, string piece,
        List<(Regex Regex, string Replacement)> outletRules,
        RunStreamState state, CancellationToken t)
    {
        await pauses.WaitIfPausedAsync(run.Id, t);
        var processed = ApplyOutletRules(piece, outletRules);
        if (processed.Length == 0)
        {
            return;
        }
        var chunk = JsonSerializer.Serialize(new
        {
            choices = new[] { new { index = 0, delta = new { content = processed } } },
        });
        broadcaster.Publish(run.Id, $"data: {chunk}");
        state.Content.Append(processed);
        state.SinceCheckpoint += processed.Length;
        if (state.SinceCheckpoint >= CheckpointBytes)
        {
            run.PartialContent = state.Content.ToString();
            await db.SaveChangesAsync(CancellationToken.None);
            await runEvents.AppendAsync(run.Id,
                RunEventWriter.Types.ContentDelta,
                new { content = state.Content.ToString() },
                CancellationToken.None);
            state.SinceCheckpoint = 0;
        }
    }

    /// <summary>Delta de reasoning: canal separado (nunca entra em
    /// PartialContent) com os mesmos filtros outlet.</summary>
    private async Task PublishReasoningDeltaAsync(
        ChatRun run, string piece,
        List<(Regex Regex, string Replacement)> outletRules,
        CancellationToken t)
    {
        await pauses.WaitIfPausedAsync(run.Id, t);
        var processed = ApplyOutletRules(piece, outletRules);
        if (processed.Length == 0)
        {
            return;
        }
        var chunk = JsonSerializer.Serialize(new
        {
            choices = new[] { new { index = 0, delta = new { reasoning = processed } } },
        });
        broadcaster.Publish(run.Id, $"data: {chunk}");
    }

    /// <summary>Filtros outlet do modelo sobre um delta.</summary>
    private static string ApplyOutletRules(
        string piece, List<(Regex Regex, string Replacement)> outletRules)
    {
        var processed = piece;
        foreach (var (regex, replacement) in outletRules)
        {
            processed = regex.Replace(processed, replacement);
        }
        return processed;
    }

    /// <summary>Stream sem tool loop — deltas diretos com retentativa
    /// transitória enquanto nenhum conteúdo foi emitido.</summary>
    private async Task StreamPlainCompletionAsync(
        ChatRun run, ChatCompletionRequest effective,
        List<(Regex Regex, string Replacement)> outletRules,
        RunStreamState state, CancellationToken ct)
    {
        // Sem tool loop o conselho só sai como evento — não há
        // fronteira de rodada para a nota de contexto.
        await KickAdvisorAsync(run, "user_message", null, ct);
        // RF-005: a run sem tools não emitia nenhuma fase — a UI
        // ficava no "Pensando…" estático até o primeiro token.
        // SPEC-20261128-analysis-phase: analyzing uma vez também no
        // caminho plain (sem tool loop) antes do primeiro generating.
        if (!_analyzingPhasePublished)
        {
            _analyzingPhasePublished = true;
            await PublishPhaseAsync(run, "analyzing", null);
        }
        await PublishPhaseAsync(run, GeneratingPhase, null);
        state.Answered = false;
        // RF-001 provider-resilience: o stream do chat sem tools
        // também retenta falhas transitórias — enquanto nenhum delta
        // de conteúdo saiu (content vazio garante idempotência do
        // recomeço; depois do primeiro delta a run falha como antes).
        var plainAttempt = 0;
        var plainTimeouts = 0;
        while (true)
        {
            try
            {
                await ReadPlainStreamAsync(
                    run, effective, outletRules, state, ct);
                break;
            }
            catch (Exception ex)
                when (!(ex is OperationCanceledException && ct.IsCancellationRequested)
                    && state.Content.Length == 0)
            {
                plainTimeouts = ex is TaskCanceledException or TimeoutException
                    ? plainTimeouts + 1 : 0;
                var decision = ProviderRetryPolicy.Decide(
                    ex, plainAttempt, plainTimeouts,
                    options: providers.RetryOptions);
                if (!decision.Retry)
                {
                    throw;
                }
                plainAttempt++;
                await pauses.WaitIfPausedAsync(run.Id, ct);
                await PublishPhaseAsync(run, "retrying",
                    $"{decision.Reason} (tentativa {plainAttempt}, "
                    + $"{Math.Max(1, (int)decision.Delay.TotalMilliseconds)}ms)");
                await Task.Delay(decision.Delay, ct);
                await pauses.WaitIfPausedAsync(run.Id, ct);
            }
        }
    }

    /// <summary>Lê um attempt do stream plain: publica cada linha, acumula
    /// content, promove "answering" no 1º delta real e checkpointa
    /// <c>PartialContent</c> a cada <see cref="CheckpointBytes"/>.</summary>
    private async Task ReadPlainStreamAsync(
        ChatRun run, ChatCompletionRequest effective,
        List<(Regex Regex, string Replacement)> outletRules,
        RunStreamState state, CancellationToken ct)
    {
        await foreach (var line in providers.StreamCompletionAsync(
            effective, run.UserId, ct))
        {
            await pauses.WaitIfPausedAsync(run.Id, ct);
            var processed = ModelFilterService.ProcessSseLine(line, outletRules);
            broadcaster.Publish(run.Id, processed);
            AccumulateDelta(processed, state.Content);
            // "answering" no 1º delta de conteúdo real — reasoning
            // não conta (AccumulateDelta só anexa delta.content).
            if (!state.Answered && state.Content.Length > 0)
            {
                state.Answered = true;
                await PublishPhaseAsync(run, "answering", null);
            }
            state.SinceCheckpoint += processed.Length;
            if (state.SinceCheckpoint >= CheckpointBytes)
            {
                run.PartialContent = state.Content.ToString();
                await db.SaveChangesAsync(CancellationToken.None);
                await runEvents.AppendAsync(run.Id,
                    RunEventWriter.Types.ContentDelta,
                    new { content = state.Content.ToString() },
                    CancellationToken.None);
                state.SinceCheckpoint = 0;
            }
        }
    }

    /// <summary>
    /// Valida o contrato estruturado de uma run top-level. Em strict, a
    /// correção é uma completion plain interna sem tools — efeitos colaterais
    /// nunca são reexecutados por causa de formatação da resposta final.
    /// </summary>
    private async Task ApplyStructuredOutputAsync(
        ChatRun run, ChatCompletionRequest effective,
        RunStreamState state, CancellationToken ct)
    {
        if (StructuredOutput.ReadContract(run.MetaJson) is not { } contract)
        {
            return;
        }

        var original = ReasoningMarkupFilter.Strip(state.Content.ToString());
        var negotiation = await ResolveStructuredOutputNegotiationSafelyAsync(
            run, effective, ct);
        var validation = StructuredOutput.Validate(original, contract.SchemaJson);
        var corrected = false;
        string? validationError = validation.Error;
        var errorCode = "structured_output_validation_failed";
        if (!validation.IsValid && contract.Mode == StructuredOutput.Strict)
        {
            corrected = true;
            await PublishPhaseAsync(run, "correcting_structured_output", null);
            try
            {
                var correctionPrompt = StructuredOutput.BuildCorrectionPrompt(
                    contract.SchemaJson, validation.Error ?? "output inválido", original);
                var messages = effective.Messages.ToList();
                if (original.Length > 0)
                {
                    messages.Add(new ChatCompletionMessage(RoleAssistant, original));
                }
                messages.Add(new ChatCompletionMessage("user", correctionPrompt));
                var correctionRequest = effective with
                {
                    Messages = messages,
                    ToolIds = [],
                    Tools = null,
                    Stream = false,
                };
                var (correctionText, correctionUsage) = await providers
                    .CompleteWithUsageAsync(correctionRequest, run.UserId, ct);
                auxUsage.Record("structured_output_correction",
                    correctionRequest.Model, correctionUsage);
                var correction = ReasoningMarkupFilter.Strip(correctionText);
                var retryValidation = StructuredOutput.Validate(
                    correction, contract.SchemaJson);
                validationError = retryValidation.Error;
                if (retryValidation.IsValid)
                {
                    validation = retryValidation;
                    state.Content.Clear();
                    state.Content.Append(correction);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                validationError = null;
                errorCode = "structured_output_correction_failed";
                validation = new StructuredValidation(false, null, errorCode, null);
            }
        }

        if (validation.IsValid)
        {
            await PublishStructuredOutputEventAsync(
                run, RunEventWriter.Types.StructuredOutput,
                new
                {
                    type = RunEventWriter.Types.StructuredOutput,
                    runId = run.Id,
                    valid = true,
                    schemaMode = contract.Mode,
                    validationMode = "local",
                    providerMode = negotiation.ProviderMode,
                    negotiationReason = negotiation.Reason,
                    capabilitySource = negotiation.CapabilitySource,
                    corrected,
                    output = validation.Output,
                }, ct);
            return;
        }

        await PublishStructuredOutputEventAsync(
            run, RunEventWriter.Types.StructuredOutputError,
            new
            {
                type = RunEventWriter.Types.StructuredOutputError,
                runId = run.Id,
                valid = false,
                schemaMode = contract.Mode,
                validationMode = "local",
                providerMode = negotiation.ProviderMode,
                negotiationReason = negotiation.Reason,
                capabilitySource = negotiation.CapabilitySource,
                corrected,
                error = errorCode,
                validationError,
            }, ct);
    }

    /// <summary>Resolve negociação sem transformar falha de metadados em falha da run.</summary>
    private async Task<StructuredOutputNegotiation> ResolveStructuredOutputNegotiationSafelyAsync(
        ChatRun run, ChatCompletionRequest effective, CancellationToken ct)
    {
        try
        {
            return await providers.NegotiateStructuredOutputAsync(
                effective, run.UserId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex,
                "Run {RunId}: structured-output negotiation metadata unavailable; using local fallback.",
                run.Id);
            return new StructuredOutputNegotiation(
                null, StructuredOutputNegotiationPolicy.ProviderModeLocalFallback,
                "negotiation_unavailable", "unavailable");
        }
    }

    /// <summary>
    /// Publica decisão tipada de roteamento no log durável e no SSE vivo.
    /// O payload é estritamente estrutural: nunca mensagens de exceção,
    /// corpos de provider, prompts, conteúdo, argumentos, comandos ou URLs.
    /// </summary>
    private async Task PublishRoutingDecisionAsync(
        ChatRun run, ModelRoutingPlan plan, string action, int position,
        int? nextPosition, RoutingFailureAssessment? failure,
        bool sideEffectFree, CancellationToken ct)
    {
        string? CandidateAt(int pos) =>
            pos >= 0 && pos < plan.Candidates.Count
                ? plan.Candidates[pos].ModelId
                : null;
        var payload = new Dictionary<string, object?>
        {
            ["type"] = RunEventWriter.Types.RoutingDecision,
            ["runId"] = run.Id,
            ["kind"] = ModelRoutingPolicy.KindToken(plan.Kind),
            ["action"] = action,
            ["candidate"] = CandidateAt(position),
            ["nextCandidate"] = nextPosition is { } next ? CandidateAt(next) : null,
            ["position"] = position,
            ["nextPosition"] = nextPosition,
            ["candidateCount"] = plan.Candidates.Count,
            ["failureClass"] = failure is null
                ? null : ModelRoutingPolicy.FailureToken(failure.Class),
            ["retryable"] = failure?.Retryable,
            ["sideEffectFree"] = sideEffectFree,
            ["costPolicy"] = plan.CostPolicy,
            ["qualityPolicy"] = plan.QualityPolicy,
            ["maxAttemptsPerCandidate"] = plan.MaxAttemptsPerCandidate,
            ["maxConsecutiveTimeoutsPerCandidate"] = plan.MaxConsecutiveTimeoutsPerCandidate,
            ["requestTimeoutSeconds"] = plan.RequestTimeoutSeconds,
            ["streamIdleTimeoutSeconds"] = plan.StreamIdleTimeoutSeconds,
        };
        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        await runEvents.AppendAsync(
            run.Id, RunEventWriter.Types.RoutingDecision, payloadJson, ct);
        broadcaster.Publish(run.Id,
            $"event: {RunEventWriter.Types.RoutingDecision}\ndata: {payloadJson}");
    }

    /// <summary>Publica o mesmo payload estruturado no log durável e no SSE vivo.</summary>
    private async Task PublishStructuredOutputEventAsync(
        ChatRun run, string type, object payload, CancellationToken ct)
    {
        var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
        await runEvents.AppendAsync(run.Id, type, payloadJson, ct);
        broadcaster.Publish(run.Id, $"event: {type}\ndata: {payloadJson}");
    }

    /// <summary>Fecha uma run bem-sucedida — ledger zerado quando não há
    /// tool loop, persistência, chain de continuação, [DONE], report de
    /// combo e log.</summary>
    /// <summary>Parâmetros da conclusão da run (S107).</summary>
    private sealed record RunCompletion(
        ChatRun Run, ChatCompletionRequest Request, User User,
        StringBuilder Content, ChatPipeline.ToolLoopOutcome? LoopOutcome,
        IReadOnlyList<ChatCompletionMessage>? ToolMessages,
        string? ComboRef, Stopwatch Sw);

    /// <summary>
    /// Conclui execução de forma assíncrona.
    /// </summary>
    private async Task CompleteRunAsync(RunCompletion c, CancellationToken ct)
    {
        var (run, request, user, content, loopOutcome, toolMessages,
            comboRef, sw) = c;
        // Ledger (SPEC-20261023-run-cost-budgets RF-001): run sem
        // tool loop não teve record — grava com zeros (o provider não
        // reporta usage nesse caminho; CostUsd null — nunca estimado).
        if (loopOutcome is null)
        {
            await usageLedger.RecordAsync(
                new RunUsageLedgerService.UsageEntry(
                    run.Id, run.ChatId, run.UserId, run.ParentRunId,
                    run.Model, 0, 0, 0, 0, null), ct);
        }
        // [DONE] depois do FinishAsync: o cliente recarrega o chat ao ver o
        // marcador — a mensagem precisa já estar persistida.
        await FinishAsync(run, content.ToString(), toolMessages: toolMessages);
        // Auto-chain (SPEC-20261019-run-autonomy-continue RF-002): cap
        // atingido com pendências → a run filha entra na fila ANTES do
        // [DONE], então o reload do cliente já enxerga a continuação.
        if (loopOutcome is not null)
        {
            await TryChainContinuationAsync(run, request, user, loopOutcome, ct);
        }
        broadcaster.Publish(run.Id, SseDoneLine);
        if (comboRef is not null)
        {
            await combos.ReportAsync(comboRef, request.Model, ok: true,
                ct: CancellationToken.None);
        }
        LogRunCompleted(
            logger, run.Id, sw.ElapsedMilliseconds, content.Length,
            toolMessages?.Count ?? 0);
    }

    /// <summary>Falha na tentativa — combo com conteúdo vazio retenta o
    /// próximo candidato; fusion/chain avança a cadeia em falha de
    /// provedor sem side-effects (<c>Retry</c>); senão fecha a run
    /// como failed.</summary>
    /// <summary>Parâmetros do tratamento de falha da run (S107).</summary>
    private sealed record RunFailure(
        ChatRun Run, Exception Ex, string Content,
        IReadOnlyList<ChatCompletionMessage>? ToolMessages,
        string? ComboRef, string CurrentModel,
        IReadOnlyList<string>? ModelChain, int ChainPos,
        Stopwatch Sw, int ComboAttemptsLeft,
        ModelRoutingPlan RoutingPlan);

    /// <summary>Decisão do tratamento de falha (S107).</summary>
    private sealed record FailureDecision(
        bool Retry, int ComboAttemptsLeft, int? NextChainPos);

    /// <summary>
    /// Processa execução failure de forma assíncrona.
    /// </summary>
    /// <summary>Tenta avançar para o próximo candidato do combo/chain:
    /// combo reporta e retenta quando há tentativas; fusion/chain avalia o
    /// fallback tipado e avança a posição publicando a decisão de routing.
    /// Devolve <c>Advance</c> null quando não há avanço — caller segue para
    /// a finalização terminal usando <c>Fallback</c> quando a chain avaliou
    /// e decidiu não avançar.</summary>
    private async Task<(FailureDecision? Advance, RoutingFallbackDecision? Fallback)>
        TryAdvanceCandidateAsync(
        RunFailure f, RoutingFailureAssessment typedFailure)
    {
        var (run, ex, content, toolMessages, comboRef, currentModel,
            modelChain, chainPos, _, comboAttemptsLeft, routingPlan) = f;
        // Combo: falha transitória sem nenhum delta emitido → report e
        // retenta com o próximo candidato (content vazio garante que o
        // cliente ainda não viu resposta parcial).
        if (comboRef is not null
            && typedFailure.FallbackEligible
            && content.Length == 0)
        {
            await combos.ReportAsync(comboRef, currentModel, ok: false,
                ct: CancellationToken.None);
            if (comboAttemptsLeft - 1 > 0)
            {
                logger.LogWarning(
                    "Run {RunId}: modelo {Model} do combo {Combo} falhou — próximo candidato.",
                    run.Id, currentModel, comboRef);
                return (new FailureDecision(true, comboAttemptsLeft - 1, null), null);
            }
        }

        // fusion/chain (SPEC-20261110): falha de provedor avança a cadeia
        // — leaders esgotam antes dos sidekicks (ordem declarada). Gate
        // de segurança: ToolMessages vazio = nenhum side-effect de tool
        // foi executado pela posição que falhou; conteúdo parcial é
        // preservado e vira contexto da próxima tentativa.
        RoutingFallbackDecision? fallbackDecision = null;
        if (modelChain is not null)
        {
            fallbackDecision = ModelRoutingPolicy.EvaluateFallback(
                routingPlan, chainPos, ex, (toolMessages?.Count ?? 0) != 0);
            if (fallbackDecision.Action == RoutingFallbackAction.Advance
                && fallbackDecision.NextPosition is { } nextPosition)
            {
                // RF-005/G4: em cadeia fusion a ordem linear vira armadilha
                // depois de um dynamic switch (leaders aparecem antes dos
                // sidekicks na ref) — a sequência de fallback técnico é
                // recomputada de forma role-aware: mesmo role do leaf
                // atual primeiro na ordem declarada, depois o outro role;
                // esgotados por falha técnica ficam de fora e trabalho
                // high/critical nunca cai para sidekick. Sem switch o
                // resultado coincide com a ordem linear.
                if (FusionModelRef.TryParseChain(run.Model, out var fbLeaders, out var fbSidekicks))
                {
                    var routingJson = await config.GetAsync<string?>(
                        $"r:{run.Id}:routing.active", null, CancellationToken.None);
                    if (routingJson is not null
                        && FusionRoutingStateStore.TryDeserialize(routingJson, out var fbState)
                        && fbState is not null)
                    {
                        var (_, fbRisk, _) = ClassifyRunPrompt(run);
                        var fbLeaf = fbState.ActiveLeaf;
                        var roleAware = ComputeRoleAwareFallbackSequence(
                            fbLeaders, fbSidekicks, fbLeaf, fbState.FailureCounts,
                            leadersOnly: fbRisk is FusionRiskClass.High or FusionRiskClass.Critical);
                        if (roleAware.Count == 0)
                        {
                            // Nenhum candidato compatível restante — a
                            // run esgota como falha terminal estrutural.
                            return (null, fallbackDecision);
                        }
                        nextPosition = roleAware[0];
                    }
                }
                await PublishRoutingDecisionAsync(
                    run, routingPlan, "advance_candidate", chainPos,
                    nextPosition, fallbackDecision.Failure,
                    fallbackDecision.SideEffectFree, CancellationToken.None);
                logger.LogWarning(
                    "Run {RunId}: modelo {Model} falhou ({Error}) — avançando para {Next} ({Pos}/{Total}).",
                    run.Id, modelChain[chainPos], ex.Message,
                    modelChain[nextPosition], nextPosition + 1, modelChain.Count);
                return (new FailureDecision(true, comboAttemptsLeft, nextPosition), fallbackDecision);
            }
        }

        return (null, fallbackDecision);
    }

    private async Task<FailureDecision> HandleRunFailureAsync(
        RunFailure f)
    {
        var (run, ex, content, toolMessages, _, _,
            _, chainPos, sw, _, routingPlan) = f;
        var typedFailure = ModelRoutingPolicy.ClassifyFailure(ex);
        var (advance, fallbackDecision) = await TryAdvanceCandidateAsync(f, typedFailure);
        if (advance is not null)
        {
            return advance;
        }

        if (fallbackDecision is not null)
        {
            var terminalAction = fallbackDecision.Action switch
            {
                RoutingFallbackAction.Exhausted => "exhausted",
                RoutingFallbackAction.BlockedBySideEffects => "blocked_side_effects",
                _ => "permanent_failure",
            };
            await PublishRoutingDecisionAsync(
                run, routingPlan, terminalAction, chainPos,
                nextPosition: null, fallbackDecision.Failure,
                fallbackDecision.SideEffectFree, CancellationToken.None);
        }

        // Qualquer falha fecha a run como failed — uma exceção que escapasse
        // deixaria a run eternamente "running" (o dispatcher só loga).
        // InvalidOperationException loga com stack: foi a silenciar
        // exatamente ela que o bug dos args double-encoded ficou
        // invisível nos logs por dias.
        if (ex is not (HttpRequestException or TaskCanceledException))
        {
            logger.LogError(ex,
                "Run {RunId} falhou com exceção inesperada após {Elapsed}ms.",
                run.Id, sw.ElapsedMilliseconds);
        }

        var promptBudget = ex as PromptBudgetException;
        var message = promptBudget is not null
            ? "Erro: system prompt obrigatório excede o orçamento de contexto."
            : ex is HttpRequestException or TaskCanceledException
                ? $"Falha ao contactar o provedor: {ex.Message}"
                : ex.Message;
        // ProviderHttpException direta (falha não-retryable — ex.: 400 do
        // gateway) não passa pelo embrulho do retry loop: anexa o detalhe
        // upstream aqui para o erro real chegar ao chat, não só o status.
        if (ex is ProviderHttpException)
        {
            message += UpstreamErrorFormatter.For(ex);
        }
        approvals.Cancel(run.Id);
        var errorPayload = promptBudget is null
            ? JsonSerializer.Serialize(new { error = message })
            : JsonSerializer.Serialize(new
            {
                error = message,
                errorCode = promptBudget.Code,
                errorRetryable = false,
            });
        broadcaster.Publish(run.Id, $"data: {errorPayload}");
        run.Error = message;
        await FinishAsync(run, content, ChatRunStatus.Failed, toolMessages);
        broadcaster.Publish(run.Id, SseDoneLine);
        return new FailureDecision(false, 0, null);
    }

    /// <summary>
    /// Falhas elegíveis ao avanço da cadeia fusion/chain (SPEC-20261110):
    /// erros de transporte/provedor — nunca bugs de aplicação, validação,
    /// budget ou catálogo. Cancelamento do usuário não chega aqui
    /// (capturado como <see cref="OperationCanceledException"/> antes).
    /// </summary>
    /// <summary>
    /// Compatibilidade de testes/consumidores internos: delega na taxonomia
    /// tipada canônica em vez de aceitar qualquer erro HTTP indiscriminadamente.
    /// </summary>
    internal static bool IsProviderFailure(Exception ex) =>
        ModelRoutingPolicy.ClassifyFailure(ex).FallbackEligible;

    /// <summary>Publica o evento <c>status</c> de fase no stream da run.</summary>
    private async Task PublishPhaseAsync(ChatRun run, string phase, string? label,
        int? step = null, int? maxSteps = null)
    {
        broadcaster.Publish(run.Id,
            $"event: status\ndata: {JsonSerializer.Serialize(new RunPhaseEvent(phase, label, step, maxSteps), JsonOptions)}");
        await runEvents.AppendAsync(run.Id, RunEventWriter.Types.Phase,
            new { phase, label, step, maxSteps }, CancellationToken.None);
    }

    /// <summary>
    /// Promove mensagens de steer/queue pendentes (SPEC-20261010-steer-queue):
    /// marca a linha, anexa <c>ChatMessage</c> user ao chat (visível no
    /// transcript), publica evento <c>steer</c> no SSE e devolve o payload pra
    /// injeção no histórico do loop. <paramref name="queuedOnly"/> = true só
    /// promove o modo queue (run ficaria ociosa); false só steer.
    /// </summary>
    private async Task<IReadOnlyList<ChatCompletionMessage>> PollSteerAsync(
        ChatRun run, bool queuedOnly, CancellationToken ct)
    {
        var mode = queuedOnly ? "queue" : "steer";
        List<ChatRunSteer> pending;
        try
        {
            pending = await db.ChatRunSteers
                .Where(s => s.RunId == run.Id && s.Status == "pending" && s.Mode == mode)
                .OrderBy(s => s.Timestamp)
                .ToListAsync(ct);
        }
        catch (Exception)
        {
            // Tabela pode não existir em base antiga mid-deploy — não quebra a run.
            return [];
        }
        if (pending.Count == 0)
        {
            return [];
        }

        var chat = await db.Chats.Include(c => c.Messages)
            .FirstOrDefaultAsync(c => c.Id == run.ChatId, ct);
        var promoted = new List<ChatCompletionMessage>(pending.Count);
        foreach (var steer in pending)
        {
            steer.Status = "promoted";
            promoted.Add(new ChatCompletionMessage("user", steer.Content));
            if (chat is not null)
            {
                var pos = chat.Messages.Count == 0 ? 0 : chat.Messages.Max(m => m.Position) + 1;
                var message = new ChatMessage
                {
                    ChatId = chat.Id, Role = "user", Content = steer.Content,
                    Position = pos, Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    ParentId = BranchService.ResolveLeaf(chat)?.Id,
                };
                chat.Messages.Add(message);
                chat.LeafMessageId = message.Id;
            }
            broadcaster.Publish(run.Id,
                $"event: steer\ndata: {JsonSerializer.Serialize(new { mode = steer.Mode, content = steer.Content }, JsonOptions)}");
            // RF-A1: steer promovido vira evento interno para observers.
            await runBus.PublishAsync(
                new AgentRunEvent(
                    run.Id, run.ChatId, run.UserId, "run.steer",
                    JsonSerializer.Serialize(new { mode = steer.Mode }, JsonOptions)),
                ct);
        }
        if (chat is not null)
        {
            chat.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }
        await db.SaveChangesAsync(CancellationToken.None);
        return promoted;
    }

    /// <summary>
    /// Gatilhos do revisor de run (SPEC-20261013-run-advisor RF-001): checa
    /// o flag do chat + cadência (cap por run, cooldown, uma revisão por
    /// vez) e dispara a revisão em task própria com timeout de 20s — o
    /// turno nunca espera pelo advisor (RF-004). Um conselho produzido vira
    /// evento SSE <c>advisor</c> e entra na fila drenada como nota system
    /// na próxima fronteira de rodada (RF-003).
    /// </summary>
    private async Task KickAdvisorAsync(
        ChatRun run, string trigger, BuiltinToolContext? builtinContext,
        CancellationToken ct)
    {
        if (_advisorInFlight
            || _advisorCount >= RunAdvisorService.MaxAdvicesPerRun
            || DateTimeOffset.UtcNow - _advisorLastAt < RunAdvisorService.Cooldown)
        {
            return;
        }
        // Flag relido por gatilho — desligar mid-run vale já aqui (RF-004).
        if (!await advisor.IsEnabledAsync(run.ChatId, ct))
        {
            return;
        }
        _advisorCount++;
        _advisorLastAt = DateTimeOffset.UtcNow;
        _advisorInFlight = true;

        string[] snapshot;
        lock (_recentTools)
        {
            snapshot = [.. _recentTools];
        }
        var (runId, chatId, userId, model) =
            (run.Id, run.ChatId, run.UserId, run.Model);
        _ = Task.Run(async () =>
        {
            try
            {
                using var timeout = new CancellationTokenSource(
                    TimeSpan.FromSeconds(20));
                // Escopo próprio: a revisão roda em paralelo ao DbContext do
                // executor (EF Core não é thread-safe).
                using var scope = scopes.CreateScope();
                var scoped = scope.ServiceProvider;
                var review = scoped.GetRequiredService<RunAdvisorService>();
                var advice = await review.AdviseAsync(
                    new ChatRun
                    {
                        Id = runId, ChatId = chatId, UserId = userId, Model = model,
                    },
                    trigger, snapshot, builtinContext, timeout.Token);
                if (advice is null)
                {
                    return;
                }
                // Run terminada durante a revisão → conselho descartado.
                var status = await scoped.GetRequiredService<AppDbContext>()
                    .ChatRuns.AsNoTracking()
                    .Where(r => r.Id == runId)
                    .Select(r => r.Status)
                    .FirstOrDefaultAsync(timeout.Token);
                if (status is not (ChatRunStatus.Running or ChatRunStatus.Paused))
                {
                    return;
                }
                broadcaster.Publish(runId,
                    $"event: advisor\ndata: {JsonSerializer.Serialize(new RunAdvisorEvent(advice.Text, trigger, advice.Severity), JsonOptions)}");
                lock (_contextNotes)
                {
                    // advisor-v2: a severidade entra na nota para o agente
                    // calibrar a reação (blocker = parar e mudar de rumo).
                    var tag = advice.Severity is null
                        ? "[advisor]"
                        : $"[advisor:{advice.Severity}]";
                    _contextNotes.Enqueue(new ChatCompletionMessage(
                        RoleSystem, $"{tag} {advice.Text}"));
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex,
                    "Advisor falhou no gatilho {Trigger} da run {RunId} — segue sem conselho.",
                    trigger, runId);
            }
            finally
            {
                _advisorInFlight = false;
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// Fronteira de rodada (SPEC-20261013-agent-context-management RF-004):
    /// consome o pedido <c>new_context</c> uma vez — compacta o histórico
    /// persistido já (sem esperar o próximo enqueue) e devolve a fila de
    /// notas system (advisor + confirmação) para o próximo round.
    /// </summary>
    private async Task<IReadOnlyList<ChatCompletionMessage>> DrainContextNotesAsync(
        ChatRun run, CancellationToken ct)
    {
        if (await boundaries.ConsumeNewContextAsync(run.Id, ct))
        {
            try
            {
                // Caminho ativo (SPEC-20261013-chat-branching RF-002): fora
                // dele, mensagens de outros ramos nunca voltam ao modelo.
                var persistedChat = await db.Chats.AsNoTracking()
                    .Include(c => c.Messages)
                    .FirstOrDefaultAsync(c => c.Id == run.ChatId, ct);
                var persisted = persistedChat is null
                    ? []
                    : BranchService.WalkPath(persistedChat);
                var visible = ContextBoundaryService.FilterMessages(
                    persisted, await boundaries.ListAsync(run.ChatId, ct));
                var history = visible
                    .Select(m => new ChatCompletionMessage(
                        m.Role, m.Content, m.ToolCallId, m.ToolCallsJson))
                    .ToList();
                if (await compaction.MaybeCompactAsync(
                        run.ChatId, history, run.Model, ct, run.UserId,
                        force: true,
                        workdir: await repos.ResolveWorkdirAsync(
                            run.UserId, run.ChatId, ct),
                        usageCollector: auxUsage))
                {
                    lock (_contextNotes)
                    {
                        _contextNotes.Enqueue(new ChatCompletionMessage(
                            RoleSystem,
                            "[contexto] Nova janela aplicada — o histórico anterior foi "
                            + "resumido; o que deve persistir pertence ao notebook."));
                    }
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex,
                    "new_context falhou na run {RunId} — segue sem compactar.", run.Id);
            }
        }

        List<ChatCompletionMessage> notes;
        lock (_contextNotes)
        {
            notes = [.. _contextNotes];
            _contextNotes.Clear();
        }
        return notes;
    }

    /// <summary>Publica o evento <c>tool_call</c> com preview higienizado dos args.</summary>
    private Task PublishToolCallAsync(ChatRun run, ProviderToolCall call)
    {
        LogRunToolCall(
            logger, run.Id, call.Name, call.Id, call.ArgumentsJson.Length);
        broadcaster.Publish(run.Id,
            $"event: tool_call\ndata: {JsonSerializer.Serialize(new RunToolCallEvent(call.Id, call.Name, Scrub(Truncate(call.ArgumentsJson, PreviewChars))), JsonOptions)}");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Contexto das tools built-in da run (SPEC-20261007-chat-agent-tools):
    /// workspace confinado em <c>data/workspaces/{userId}</c> e uploads em
    /// <c>data/uploads/{userId}</c> (mesma raiz das telas de Imagens).
    /// Com <c>Workspace:RunIsolation=worktree</c> a run ganha um worktree
    /// isolado (E16 S9) — sem git ele cai em <c>shared</c> com aviso.
    /// </summary>
    private async Task<BuiltinToolContext> BuildToolContextAsync(
        ChatRun run, User user, CancellationToken ct)
    {
        // Com repo vinculado o workdir vira o checkout do repo (mesmo jail);
        // binding por chat precede o global (SPEC-20261010-chat-repo-binding).
        // SPEC-20261201: chat delegado resolve pela cadeia workspace.parent
        // — o workdir já é o MESMO workspace do chat principal.
        var workdir = await repos.ResolveWorkdirAsync(user.Id, run.ChatId, ct);
        _workdir = workdir;
        // SPEC-20261201-chat-delete-cascade: run de CHAT DELEGADO
        // (workspace.parent) trabalha no MESMO workspace da mãe — herda
        // o worktree isolado do ancestral mais próximo na cadeia
        // ParentRunId (cruza chats: a run spawnadora mora na conversa
        // pai) e nunca força worktree próprio — mudanças não-commitadas
        // da mãe ficam visíveis (um checkout novo de HEAD as perderia,
        // Devin #459). Chats não-delegados só herdam dentro do próprio
        // chat (auto-chain/fases) — siblings de dev_pipeline seguem com
        // worktree isolado por run (o fanout paralelo depende disso).
        var delegated = await repos.GetScratchParentAsync(run.ChatId, ct) is not null;
        string? inherited = null;
        var sameChatParent = false;
        var hops = 0;
        for (var cursor = run.ParentRunId; cursor is not null;)
        {
            var parent = await db.ChatRuns.AsNoTracking()
                .Where(r => r.Id == cursor)
                .Select(r => new { r.ChatId, r.ParentRunId })
                .FirstOrDefaultAsync(ct);
            if (parent is null || (parent.ChatId != run.ChatId && !delegated))
            {
                break;
            }
            if (hops++ == 0)
            {
                sameChatParent = parent.ChatId == run.ChatId;
            }
            if (worktrees.ResolveIsolated(user.Id, cursor) is { } wt)
            {
                inherited = wt;
                break;
            }
            cursor = parent.ParentRunId;
        }
        // SPEC-20261027: workdir sob scratch/ já isola por conversa —
        // worktree de run seria redundante e perderia mudanças
        // não-commitadas do scratch.
        string? isolated;
        string? warning;
        if (inherited is not null)
        {
            (isolated, warning) = (inherited, null);
        }
        else if (delegated || repos.IsScratchDir(user.Id, workdir))
        {
            (isolated, warning) = (null, null);
        }
        else
        {
            (isolated, warning) = await worktrees.TryCreateForRunAsync(
                user.Id, run.Id, workdir, ct,
                force: run.ParentRunId is not null && !sameChatParent);
        }
        if (warning is not null)
        {
            // Fallback shared: visível no stream como fase informativa.
            await PublishPhaseAsync(run, "worktree", warning);
        }

        return new BuiltinToolContext(
            user.Id,
            run.ChatId,
            run.Id,
            isolated ?? workdir,
            Path.Join(DataPaths.Root(env.ContentRootPath), "uploads", user.Id),
            Model: run.Model,
            AttachedRefs: ExtractAttachedRefs(run.RequestJson),
            ElicitationBridge: new McpElicitationRunBridge(
                runEvents, broadcaster, runBus,
                (callId, asked, token) => WaitApprovalAsync(
                    new ApprovalWait(run.Id, run.ChatId, callId, "mcp:elicitation",
                        "*", asked, run.UserId, CanRemember: false), token),
                run));
    }

    /// <summary>
    /// Modo efetivo do chat (SPEC-15). SPEC-20261027-scratch-workspace:
    /// <c>build</c> não exige mais repo — sem binding a run trabalha na
    /// pasta scratch da conversa (<c>workspaces/{u}/scratch/{chat}</c>).
    /// </summary>
    private async Task<string> EffectiveModeAsync(
        string chatId, string? overrideMode, CancellationToken ct)
    {
        return PermissionRuleset.Normalize(overrideMode ?? await db.Chats.AsNoTracking()
            .Where(c => c.Id == chatId)
            .Select(c => c.Mode).FirstOrDefaultAsync(ct));
    }

    /// <summary>
    /// Aliases <c>ref:alias</c> anexados via chips no composer
    /// (SPEC-20261018-references RF-003) — lidos das <c>MentionPaths</c>
    /// persistidas na run; sub-runs herdam porque o mesmo request
    /// alimenta o filho.
    /// </summary>
    private static IReadOnlyList<string>? ExtractAttachedRefs(string requestJson)
    {
        try
        {
            var req = JsonSerializer.Deserialize<ChatCompletionRequest>(
                requestJson, JsonOptions);
            var refs = req?.MentionPaths
                ?.Select(p => ReferenceService.TrySplitRef(p, out var a, out _) ? a : null)
                .Where(a => a is not null)
                .Cast<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            return refs is { Count: > 0 } ? refs : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Lê marcador string de <c>Params</c> (valores chegam como
    /// <see cref="JsonElement"/> depois do round-trip por RequestJson).</summary>
    private static string? ParamStr(
        IReadOnlyDictionary<string, object>? p, string key)
    {
        if (p is null || !p.TryGetValue(key, out var v))
        {
            return null;
        }
        if (v is not JsonElement je)
        {
            return v.ToString();
        }
        return je.ValueKind == JsonValueKind.String ? je.GetString() : null;
    }

    /// <summary>Lê marcador bool de <c>Params</c> (JsonElement True).</summary>
    private static bool ParamBool(
        IReadOnlyDictionary<string, object>? p, string key)
    {
        if (p is null || !p.TryGetValue(key, out var v))
        {
            return false;
        }
        return v is JsonElement je
            ? je.ValueKind == JsonValueKind.True
            : v is bool b && b;
    }

    /// <summary>
    /// Command <c>subagent:true</c> (SPEC-20261016-commands-v2 RF-005): a
    /// run-mãe só enfileira a filha (chat filho + ParentRunId) e completa —
    /// o término da filha chega ao feed do chat-pai pelo marcador de sub-run
    /// já existente (mesmo contrato de <c>delegate_task</c>).
    /// </summary>
    private async Task SpawnCommandSubagentAsync(
        ChatRun run, ChatCompletionRequest request,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var title = request.Messages.LastOrDefault(m => m.Role == "user")
            ?.Content ?? string.Empty;
        title = title.Length > 80 ? title[..80] + "…" : title;

        var childChat = new Chat
        {
            UserId = run.UserId,
            Title = $"cmd-subagent: {title}",
            ParentChatId = run.ChatId,
            ModelsJson = JsonSerializer.Serialize(new[] { run.Model }),
            ApprovalPreset = await db.Chats.AsNoTracking()
                .Where(c => c.Id == run.ChatId)
                .Select(c => c.ApprovalPreset).FirstOrDefaultAsync(ct)
                ?? "approve-mutations",
            Mode = PermissionRuleset.BuildMode,
            CreatedAt = now,
            UpdatedAt = now,
        };
        childChat.Messages.Add(new ChatMessage
        {
            ChatId = childChat.Id, Role = "user",
            Content = title, Position = 0, Timestamp = now,
        });
        db.Chats.Add(childChat);

        var childRequest = request with { Params = null };
        var childRun = new ChatRun
        {
            ChatId = childChat.Id,
            UserId = run.UserId,
            Model = run.Model,
            RequestJson = JsonSerializer.Serialize(childRequest, JsonOptions),
            ParentRunId = run.Id,
            CreatedAt = now,
        };
        db.ChatRuns.Add(childRun);
        await db.SaveChangesAsync(ct);

        // SPEC-20261201-chat-delete-cascade: sub-agente marca
        // workspace.parent — trabalha no MESMO workspace do chat pai
        // (a resolução de workdir sobe a cadeia até o binding do
        // ancestral ou o scratch da raiz).
        await repos.SetScratchParentAsync(childChat.Id, run.ChatId, ct);

        using var scope = scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<ChatRunDispatcher>()
            .Enqueue(childRun.Id);
        await FinishAsync(
            run, $"Sub-agente enfileirado para o command — run `{childRun.Id}`.");
        broadcaster.Publish(run.Id, SseDoneLine);
    }

    /// <summary>
    /// Copia constraints por-run de agente para uma continuação da mesma
    /// execução lógica (auto-chain/queue drain). Sem isso a filha perde o
    /// contrato de tools, a allowlist de spawns e os tetos de custo/profundidade
    /// mesmo herdando o RequestJson e o system prompt do agente.
    /// </summary>
    private async Task CopyAgentRunConstraintsAsync(
        string parentRunId, string childRunId, CancellationToken ct)
    {
        // Usa um scope independente: o DbContext principal pode ter a filha
        // ou mensagens queued pendentes, e cada SetAsync do ConfigService faz
        // SaveChanges. Isolar a escrita garante que a filha só seja rastreada
        // depois que as constraints já estão persistidas.
        using var scope = scopes.CreateScope();
        var constraintConfig = scope.ServiceProvider
            .GetRequiredService<ConfigService>();
        if (await constraintConfig.GetAsync<string?>(
                $"r:{parentRunId}:agent.spawns", null, ct) is { } spawns)
        {
            await constraintConfig.SetAsync($"r:{childRunId}:agent.spawns", spawns, ct);
        }
        if (await constraintConfig.GetAsync<int?>(
                $"r:{parentRunId}:agent.depth", null, ct) is { } depth)
        {
            await constraintConfig.SetAsync($"r:{childRunId}:agent.depth", depth, ct);
        }
        if (await constraintConfig.GetAsync<int?>(
                $"r:{parentRunId}:agent.steps", null, ct) is { } steps)
        {
            await constraintConfig.SetAsync($"r:{childRunId}:agent.steps", steps, ct);
        }
        if (await constraintConfig.GetAsync<bool?>(
                $"r:{parentRunId}:agent.stricttools", null, ct) == true)
        {
            await constraintConfig.SetAsync($"r:{childRunId}:agent.stricttools", true, ct);
        }
        if (await constraintConfig.GetAsync<bool?>(
                $"r:{parentRunId}:agent.fork", null, ct) == true)
        {
            await constraintConfig.SetAsync($"r:{childRunId}:agent.fork", true, ct);
        }
        if (await constraintConfig.GetAsync<int?>(
                $"r:{parentRunId}:agent.maxtier", null, ct) is { } maxTier)
        {
            await constraintConfig.SetAsync($"r:{childRunId}:agent.maxtier", maxTier, ct);
        }
    }

    /// <summary>Prompt sintético de retomada da auto-chain: vive só no
    /// <c>RequestJson</c> da run filha — nunca vira mensagem user
    /// persistida no chat (SPEC-20261019-run-autonomy-continue RF-002).</summary>
    public const string ChainResumePrompt =
        "Seu turno anterior atingiu o limite de passos com trabalho ainda "
        + "pendente. Continue executando de onde parou — não resuma e não "
        + "pergunte: retome a próxima tarefa agora.";

    /// <summary>
    /// Auto-chain no teto de steps (SPEC-20261019-run-autonomy-continue
    /// RF-002): run <c>completed</c> com <see cref="ChatPipeline.ToolLoopOutcome.HitStepCap"/>
    /// e pendências — ou sem lista de tarefas em modo build — ganha uma
    /// run filha no MESMO chat (<see cref="ChatRun.ParentRunId"/> +
    /// <c>meta.autoChain {index, of}</c>), despachada sem input do usuário.
    /// Restrita a <c>build</c> + <c>always-allow</c> — único contexto onde
    /// o dono declarou autonomia plena — e limitada por
    /// <c>agentLoop.maxAutoChain</c> (default 3, clamp 0-10).
    /// </summary>
    private async Task TryChainContinuationAsync(
        ChatRun run, ChatCompletionRequest request, User user,
        ChatPipeline.ToolLoopOutcome outcome, CancellationToken ct)
    {
        if (!outcome.HitStepCap || outcome.PendingTodos == 0
            || (outcome.PendingTodos < 0 && outcome.ToolMessages.Count == 0))
        {
            // Sem cap ou lista zerada (= trabalho concluído de verdade):
            // encerra como sempre. PendingTodos == -1 (sem lista) só segue
            // quando a run executou tools — resposta de texto puro no cap
            // é conclusão normal, não trabalho pendente (Devin #459).
            return;
        }
        var gate = await db.Chats.AsNoTracking()
            .Where(c => c.Id == run.ChatId)
            .Select(c => new { c.ApprovalPreset, c.Mode })
            .FirstOrDefaultAsync(ct);
        if (gate is null
            || gate.Mode != PermissionRuleset.BuildMode
            || gate.ApprovalPreset != AlwaysAllowPreset)
        {
            return;
        }
        var autoChainEnabled =
            await config.GetAsync<bool?>($"u:{user.Id}:agentLoop.autoChain", null, ct)
            ?? await config.GetAsync("agentLoop.autoChain", true, ct);
        if (!autoChainEnabled)
        {
            return;
        }
        var maxAutoChain = Math.Clamp(
            await config.GetAsync<int?>($"u:{user.Id}:agentLoop.maxAutoChain", null, ct)
                ?? await config.GetAsync("agentLoop.maxAutoChain", 3, ct),
            0, 10);
        var meta = ReadMetaDict(run.MetaJson);
        var parentIndex =
            meta.TryGetValue("autoChain", out var ac)
            && ac is JsonElement je && je.ValueKind == JsonValueKind.Object
            && je.TryGetProperty("index", out var ix) && ix.TryGetInt32(out var i)
            ? i : 0;
        if (parentIndex >= maxAutoChain)
        {
            LogAutoChainExhausted(logger, run.Id, parentIndex, maxAutoChain);
            return;
        }
        var childIndex = parentIndex + 1;

        // Histórico reconstruído do caminho ativo do chat — já inclui as
        // tool messages e o wrap-up da run-mãe persistidos pelo FinishAsync.
        var chat = await db.Chats.Include(c => c.Messages)
            .FirstOrDefaultAsync(c => c.Id == run.ChatId, ct);
        if (chat is null)
        {
            return;
        }
        var path = BranchService.WalkPath(chat);
        var visible = await boundaries.FilterAsync(chat.Id, path, ct);
        var history = visible
            .Select(m => new ChatCompletionMessage(
                m.Role, m.Content, m.ToolCallId, m.ToolCallsJson,
                FileIds: ParseFileIds(m.FilesJson)))
            .ToList();
        history.Add(new ChatCompletionMessage("user", ChainResumePrompt));

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var childRun = new ChatRun
        {
            ChatId = run.ChatId,
            UserId = run.UserId,
            Model = run.Model,
            RequestJson = JsonSerializer.Serialize(
                request with { Messages = history }, JsonOptions),
            ParentRunId = run.Id,
            MetaJson = JsonSerializer.Serialize(
                new Dictionary<string, object>
                {
                    ["autoChain"] = new { index = childIndex, of = maxAutoChain },
                }, JsonOptions),
            CreatedAt = now,
        };
        await CopyAgentRunConstraintsAsync(run.Id, childRun.Id, ct);
        db.ChatRuns.Add(childRun);
        await db.SaveChangesAsync(ct);

        await runEvents.AppendAsync(run.Id, RunEventWriter.Types.Note,
            new
            {
                note = $"auto-chain {childIndex}/{maxAutoChain} → run filha "
                    + childRun.Id,
                childRunId = childRun.Id,
                chainIndex = childIndex,
                chainOf = maxAutoChain,
            }, CancellationToken.None);
        LogAutoChainEnqueued(logger, run.Id, outcome.PendingTodos, childIndex, maxAutoChain, childRun.Id);

        using var scope = scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<ChatRunDispatcher>()
            .Enqueue(childRun.Id);
    }

    /// <summary>Ids de anexo persistidos na mensagem (mesmo parse de ChatRunEndpoints).</summary>
    private static List<string>? ParseFileIds(string? filesJson)
    {
        if (string.IsNullOrEmpty(filesJson))
        {
            return null;
        }
        try
        {
            var files = JsonSerializer.Deserialize<List<ChatMessageFileModel>>(
                filesJson, JsonOptions);
            return files is { Count: > 0 } ? files.Select(f => f.Id).ToList() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>apply_patch pode chegar como builtin por nome legado — cobre o nome cru.</summary>
    private static bool IsApplyPatch(string name) =>
        name.EndsWith("apply_patch", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Tira um snapshot do workdir e publica o evento <c>checkpoint</c>
    /// (E16 S6). Falhas são engolidas pelo serviço — nunca derrubam a run.
    /// </summary>
    private async Task PublishCheckpointAsync(
        ChatRun run, string workdir, int turn, CancellationToken ct)
    {
        var info = await checkpoints.SnapshotAsync(workdir, run.Id, turn, ct);
        if (info is null)
        {
            return;
        }
        broadcaster.Publish(run.Id,
            $"event: checkpoint\ndata: {JsonSerializer.Serialize(new RunCheckpointEvent(info.Hash, info.Files, turn), JsonOptions)}");
    }

    /// <summary>Publica o evento <c>tool_result</c> (ok=false em erro/negação).</summary>
    private async Task PublishToolResultAsync(
        ChatRun run, ProviderToolCall call, string output, JsonElement? result, bool denied)
    {
        var ok = !denied && !output.StartsWith("Erro", StringComparison.Ordinal);
        // Bookkeeping (media/tasks/changes) nunca pode derrubar a run — um
        // payload estruturado malformado de qualquer tool encerrava a
        // execução inteira como failed (ex.: file_glob devolve files[] de
        // strings, não de {path,added,removed}).
        string? imagePath = null;
        string? videoPath = null;
        try
        {
            (imagePath, videoPath) = ExtractMediaPaths(result);
            PublishTasksSnapshot(run, result);
            if (result is { } res && res.ValueKind == JsonValueKind.Object
                && res.TryGetProperty("tasks", out var tasksEl)
                && tasksEl.ValueKind == JsonValueKind.Array)
            {
                await PersistTasksSnapshotAsync(run, tasksEl);
            }
            if (AccumulateChanges(result))
            {
                broadcaster.Publish(run.Id,
                    $"event: changes\ndata: {JsonSerializer.Serialize(new RunChangesEvent(_changes.Values.ToList()), JsonOptions)}");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex,
                "Run {RunId}: payload estruturado da tool {Tool} malformado — bookkeeping ignorado.",
                run.Id, call.Name);
        }
        broadcaster.Publish(run.Id,
            $"event: tool_result\ndata: {JsonSerializer.Serialize(new RunToolResultEvent(call.Id, call.Name, ok, Scrub(Truncate(output, PreviewChars)), ImagePath: imagePath, Denied: denied, Result: result, VideoPath: videoPath), JsonOptions)}");
    }

    /// <summary>Extrai imagePath/videoPath do payload estruturado da tool.</summary>
    private static (string? ImagePath, string? VideoPath) ExtractMediaPaths(JsonElement? result)
    {
        string? imagePath = null;
        string? videoPath = null;
        if (result is { } el && el.ValueKind == JsonValueKind.Object)
        {
            if (el.TryGetProperty("imagePath", out var img))
            {
                imagePath = img.GetString();
            }
            if (el.TryGetProperty("videoPath", out var vid))
            {
                videoPath = vid.GetString();
            }
        }
        return (imagePath, videoPath);
    }

    /// <summary>
    /// A tool de tasks publica o snapshot de tarefas como evento <c>tasks</c>
    /// (RF-010 chat-agent-parity) — replay cobre attach tardio.
    /// </summary>
    private void PublishTasksSnapshot(ChatRun run, JsonElement? result)
    {
        if (result is { } res && res.ValueKind == JsonValueKind.Object
            && res.TryGetProperty("tasks", out var tasks)
            && tasks.ValueKind == JsonValueKind.Array)
        {
            broadcaster.Publish(run.Id, $"event: tasks\ndata: {tasks.GetRawText()}");
        }
    }

    /// <summary>
    /// Grava o snapshot da lista de tarefas (SPEC-20261128-task-history):
    /// append-only por run — alimenta o histórico da aba Tarefas e a
    /// continuidade entre runs do mesmo chat (padrão <c>Todo.get</c> do
    /// opencode). Falha não derruba a run (bookkeeping).
    /// </summary>
    private async Task PersistTasksSnapshotAsync(ChatRun run, JsonElement tasks)
    {
        var seq = await db.ChatTaskLists
            .CountAsync(t => t.RunId == run.Id) + 1;
        db.ChatTaskLists.Add(new ChatTaskList
        {
            ChatId = run.ChatId,
            RunId = run.Id,
            UserId = run.UserId,
            Workdir = _workdir ?? string.Empty,
            Seq = seq,
            ItemsJson = tasks.GetRawText(),
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        });
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Último snapshot de tarefas do chat (SPEC-20261128-task-history) —
    /// injetado como nota system no primeiro round para a run continuar do
    /// plano anterior em vez de começar com lista vazia.
    /// </summary>
    private async Task<string?> LatestTasksJsonAsync(
        string chatId, CancellationToken ct)
    {
        var row = await db.ChatTaskLists.AsNoTracking()
            .Where(t => t.ChatId == chatId)
            .OrderByDescending(t => t.CreatedAt)
            .ThenByDescending(t => t.Seq)
            .Select(t => t.ItemsJson)
            .FirstOrDefaultAsync(ct);
        return string.IsNullOrEmpty(row) ? null : row;
    }

    /// <summary>
    /// file_write/file_edit (path único) e apply_patch (files[]) acumulam o
    /// diff por path (RF-015) — devolve true quando algum change foi tocado.
    /// </summary>
    private bool AccumulateChanges(JsonElement? result)
    {
        var touched = false;
        if (result is { ValueKind: JsonValueKind.Object } chg
            && chg.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String
            && chg.TryGetProperty("added", out var a) && a.ValueKind == JsonValueKind.Number
            && chg.TryGetProperty("removed", out var r) && r.ValueKind == JsonValueKind.Number)
        {
            TrackChange(p.GetString()!, a.GetInt32(), r.GetInt32(), ExtractDiff(chg));
            touched = true;
        }
        if (result is { ValueKind: JsonValueKind.Object } chgFiles
            && chgFiles.TryGetProperty("files", out var files)
            && files.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in files.EnumerateArray())
            {
                if (f.ValueKind == JsonValueKind.Object
                    && f.TryGetProperty("path", out var fp) && fp.ValueKind == JsonValueKind.String
                    && f.TryGetProperty("added", out var fa) && fa.ValueKind == JsonValueKind.Number
                    && f.TryGetProperty("removed", out var fr) && fr.ValueKind == JsonValueKind.Number)
                {
                    TrackChange(fp.GetString()!, fa.GetInt32(), fr.GetInt32(), ExtractDiff(f));
                    touched = true;
                }
            }
        }
        return touched;
    }

    /// <summary>Registra o diff do path no acumulador da run (aba Changes do painel).</summary>
    private void TrackChange(string path, int added, int removed, string? diff) =>
        _changes[path] = new RunChangeItem(path, added, removed, diff);

    /// <summary>Diff textual de um item de change, truncado para o snapshot.</summary>
    private static string? ExtractDiff(JsonElement el) =>
        el.TryGetProperty("diff", out var d) && d.ValueKind == JsonValueKind.String
            ? Truncate(d.GetString()!, ChangeDiffChars)
            : null;

    /// <summary>
    /// Gate de aprovação por tool call (RF-003/RF-004): tool não-mutável
    /// ou já lembrada executa direto; preset <c>always-allow</c> libera,
    /// <c>allow-readonly</c> nega; <c>approve-mutations</c> emite
    /// <c>approval_asked</c> e espera a decisão do dono (timeout → deny);
    /// uma negação pode carregar a instrução do dono (RF-002 chat-agent-ux).
    /// O preset é relido a cada call — mudança mid-run vale já no próximo.
    /// </summary>
    /// <summary>
    /// RF-A2 harness-seams: waterfall <c>tool.call</c> dos interceptors
    /// antes do gate de preset/usuário. Veto ⇒ resultado de erro para o
    /// modelo (igual negação do gate) + evento durável
    /// <c>interceptor_veto</c>; rewrite ⇒ args substituídos via
    /// <see cref="ToolGateDecision.RewriteArgsJson"/> na execução.
    /// </summary>
    private async Task<ToolGateDecision> GateWithInterceptorsAsync(
        ChatRun run, IReadOnlyList<Tool> tools, ProviderToolCall call,
        BuiltinToolContext builtinContext, CancellationToken ct)
    {
        // PreToolUse (SPEC-20261031-lifecycle-hooks RF-003): hooks casados
        // ao tool_name rodam antes do gate — block vira resultado da tool,
        // updatedInput substitui os args, additionalContext vira nota.
        var preHook = await hooks.RunAsync("PreToolUse",
            builtinContext.WorkspacePath, run, call.Name,
            new { tool_input = call.ArgumentsJson }, ct);
        foreach (var note in preHook.AdditionalContexts)
        {
            lock (_contextNotes)
            {
                _contextNotes.Enqueue(
                    new ChatCompletionMessage(RoleSystem, note));
            }
        }
        if (preHook.Decision is HookDecision.Block or HookDecision.Ask)
        {
            return new ToolGateDecision(true, Output:
                $"Blocked by hook {preHook.DecidedBy}: {preHook.Reason}",
                Result: ApprovalErrorMetadata(
                    "hook_denied", retryable: false));
        }
        var hookRewritten = preHook.UpdatedInput;
        if (interceptors.HasInterceptors)
        {
            var outcome = await interceptors.RunToolCallAsync(
                new ToolCallContext(
                    run.Id, run.ChatId, run.UserId,
                    call.Name, call.ArgumentsJson, call.OutputTruncated), ct);
            if (outcome.Vetoed)
            {
                await runEvents.AppendAsync(run.Id,
                    RunEventWriter.Types.InterceptorVeto,
                    new
                    {
                        hook = "tool.call",
                        interceptor = outcome.VetoedBy,
                        tool = call.Name,
                        reason = outcome.Reason,
                    }, ct);
                return new ToolGateDecision(
                    false, DenyMessage: outcome.Reason
                        ?? "execução vetada por interceptor.",
                    Result: ApprovalErrorMetadata(
                        "interceptor_denied", retryable: false));
            }

            var gate = await GateToolCallAsync(
                run, tools, call, builtinContext, ct, outcome.ArgumentsJson);
            return outcome.ArgumentsJson is { } rewritten && gate.Approved
                ? gate with { RewriteArgsJson = rewritten }
                : gate;
        }

        var gated = await GateToolCallAsync(
            run, tools, call, builtinContext, ct, hookRewritten);
        return hookRewritten is not null && gated.Approved
            ? gated with { RewriteArgsJson = hookRewritten }
            : gated;
    }

    /// <summary>
    /// Executa a operação assíncrona de gate ferramenta chamada.
    /// </summary>
    /// <summary>Gates de segurança estruturais que precedem os gates
    /// conversacionais/policy: confinamento de pr-review (REV-1), reemissão
    /// de tool deferida (RF-004) e validação de schema dos arguments.
    /// Devolve null quando nenhum gate estrutural se aplica.</summary>
    private async Task<ToolGateDecision?> EarlySecurityGateAsync(
        ChatRun run, Tool? tool, ProviderToolCall call, CancellationToken ct,
        string? validationArgumentsJson)
    {
        // REV-1 defesa em profundidade: em uma run de pr-review (inclusive
        // lentes delegadas), gh_view/gh_diff ficam confinados ao número do
        // webhook, gh_pulls é negado e delegate_task não pode trocar de
        // repositório — o diff do PR é untrusted e não pode induzir leitura
        // fora do escopo autorizado pelo webhook.
        if (PermissionRuleset.BuiltinName(call.Name) is "gh_pulls" or "gh_view" or "gh_diff" or "delegate_task"
            && await PrReviewToolAccess.ResolveTargetNumberAsync(db, config, run, ct) is { } prReviewTarget
            && PrReviewToolAccess.Validate(call.Name, call.ArgumentsJson, prReviewTarget) is { } prReviewDenied)
        {
            return new ToolGateDecision(true, Output: prReviewDenied,
                Result: ApprovalErrorMetadata(
                    "pr_review_scope_denied", retryable: false));
        }

        // RF-004/invariante: call direta em tool ainda deferida nunca
        // executa nem pede aprovação. Quando os arguments são JSON válido,
        // o schema já permitido é carregado e o modelo recebe uma
        // observação estruturada para reemitir a mesma chamada.
        if (tool is not null
            && DeferredToolReissue.TryCreate(
                deferred, run.Id, tool, call.Name, call.ArgumentsJson)
                is { } reissue)
        {
            return new ToolGateDecision(
                true, Output: reissue.Output, Result: reissue.Result);
        }

        // SPEC-20261223-tool-arguments-schema-validation: depois do
        // confinamento de segurança e do schema-load deferred, antes de
        // gates conversacionais/policy/permissão/aprovação. O JSON validado
        // é o effective args do hook/interceptor aplicável; para builtins a
        // normalização double-encoded é somente validation-only.
        if (tool is not null
            && ToolArgumentSchemaGate.Evaluate(
                tool, call.Name, validationArgumentsJson ?? call.ArgumentsJson)
                is { } schemaInvalid)
        {
            return new ToolGateDecision(
                true, Output: schemaInvalid.Output, Result: schemaInvalid.Result);
        }

        return null;
    }

    /// <summary>Cauda do gate de aprovação — depois das negações
    /// duras (policy/mode/ruleset/regras/override): bypass read-only de
    /// subagent_manage, aprovação explícita obrigatória da built-in,
    /// always-allow, grant in-memory do chat e resolução por preset.
    /// </summary>
    private async Task<ToolGateDecision> LateApprovalGateAsync(
        ChatRun run, Tool? tool, ProviderToolCall call,
        BuiltinToolContext builtinContext, string? approvalPreset,
        bool rulesPrompt, bool forcePrompt, CancellationToken ct)
    {
        // subagent_manage list/status bypassa somente a camada de aprovação,
        // depois das negações duras de policy/mode/regras/override. Operações
        // malformed ou mutantes seguem todo o pipeline normal.
        if (string.Equals(call.Name, "builtin:subagent_manage", StringComparison.OrdinalIgnoreCase)
            && SubagentManageBuiltinTool.IsReadOnlyOperation(call.ArgumentsJson))
        {
            return ToolGateDecision.Allow;
        }

        // Gasto cobrável/ação externa declarada pela própria built-in não pode
        // ser autorizado por auto-pick/autonomia genérica. Regras/overrides
        // explícitos do dono já foram avaliados acima — salvo quando a tool
        // recusa pré-autorização durável; sem eles, a call
        // cai no prompt com os args completos mesmo em always-allow/auto/
        // smart/autonomous. Em allow-readonly o preset de negação abaixo
        // continua intacto.
        if (tool is not null
            && approvalPreset != "allow-readonly"
            && builtins.RequiresExplicitApproval(tool, call.ArgumentsJson))
        {
            return await AskToolApprovalAsync(run, call, tool, builtinContext, ct);
        }

        // always-allow é automático de verdade: as negações duras já
        // foram avaliadas (ruleset/admin, regra deny, aprovação salva
        // deny, override deny) — regra ask e override prompt não seguram
        // nada neste preset.
        if (approvalPreset == AlwaysAllowPreset)
        {
            return ToolGateDecision.Allow;
        }

        forcePrompt |= rulesPrompt;

        // SPEC-20261123-approval-grant-memory: grant in-memory do chat
        // (aprovação "sempre" nesta sessão) libera a call sem prompt —
        // o evento approval_auto_granted mantém a transparência: o dono
        // vê no stream que a execução passou por grant anterior.
        var rememberedGrant = !forcePrompt && tool is not null
            && ToolExecutor.IsMutable(tool)
            && approvals.IsRemembered(run.ChatId, call.Name,
                PermissionRuleset.ArgPattern(call.Name, call.ArgumentsJson));
        if (tool is null || (!forcePrompt
            && (!ToolExecutor.IsMutable(tool) || rememberedGrant)))
        {
            if (rememberedGrant)
            {
                PublishAutoGrant(run, call,
                    PermissionRuleset.ArgPattern(call.Name, call.ArgumentsJson),
                    "remembered");
            }
            return ToolGateDecision.Allow;
        }

        var preset = approvalPreset ?? "approve-mutations";
        if (await PresetGateDecisionAsync(
                run, tool, call, preset, forcePrompt, ct) is { } presetDecision)
        {
            return presetDecision;
        }

        return await AskToolApprovalAsync(run, call, tool, builtinContext, ct);
    }

    private async Task<ToolGateDecision> GateToolCallAsync(
        ChatRun run, IReadOnlyList<Tool> tools, ProviderToolCall call,
        BuiltinToolContext builtinContext, CancellationToken ct,
        string? validationArgumentsJson)
    {
        // Checkpoint de pausa antes do gate (RF-013) — a call pendente
        // só resolve depois do resume.
        await pauses.WaitIfPausedAsync(run.Id, ct);

        // Preset + modo do chat relidos a cada call — mudança mid-run
        // (como a promoção do plan_exit) vale já na próxima call.
        var gateInfo = await db.Chats.AsNoTracking()
            .Where(c => c.Id == run.ChatId)
            .Select(c => new { c.ApprovalPreset, c.Mode })
            .FirstOrDefaultAsync(ct);
        var mode = ResolveEffectiveMode(gateInfo?.Mode);

        // Transição de modo por fora do plan_exit (mode_switch, slash
        // digitado, PATCH mid-run) — o chip do cliente só atualiza com o
        // evento. plan_exit já publica o seu (dedupe via _lastGateMode).
        if (_lastGateMode is { } prevMode && prevMode != mode)
        {
            broadcaster.Publish(run.Id,
                $"event: mode\ndata: {JsonSerializer.Serialize(new RunModeEvent(mode), JsonOptions)}");
        }
        _lastGateMode = mode;

        var tool = ToolExecutor.FindTool(tools, call.Name);

        if (await EarlySecurityGateAsync(
                run, tool, call, ct, validationArgumentsJson) is { } earlyGate)
        {
            return earlyGate;
        }

        // ask_user/plan_exit têm gates próprios (RF-005/RF-003).
        if (await ChatToolGateAsync(
                run, tools, call, builtinContext, mode,
                gateInfo?.ApprovalPreset, ct) is { } chatTool)
        {
            return chatTool;
        }

        if (await PolicyDeniedAsync(run, call, ct) is { } policyDenied)
        {
            return policyDenied;
        }

        // Ruleset do modo do agente (RF-002): negação estruturada — nem
        // anunciada ao provider; uma call que escape devolve erro direto,
        // sem executar e sem prompt de aprovação.
        if (tool is not null
            && PermissionRuleset.Evaluate(mode, tool, call.ArgumentsJson)
                == PermissionDecision.Deny)
        {
            return new ToolGateDecision(true, Output:
                $"Erro: a tool '{call.Name}' está bloqueada no modo {mode} "
                + "(planejamento: leitura livre; execução via aprovação; "
                + "escrita só em planos/SPECs — *.md, .openwebui/plans/, "
                + ".specs/ ou docs/specs/). Ajuste o plano e chame "
                + "builtin_plan_exit quando terminar.",
                Result: ApprovalErrorMetadata(
                    "permission_mode_denied", retryable: false));
        }

        // Regras ordenadas do usuário + aprovações duráveis
        // (SPEC-20261018-permissions-v2 RF-001/RF-002): depois de admin
        // policy/ruleset e antes do override/preset — deny de regra vence
        // inclusive aprovação salva. Capabilities que recusam pré-autorização
        // durável (delivery push/open_pr) ignoram apenas os allows desta
        // camada; deny/ask continuam valendo normalmente.
        var blocksPreauthorization = tool is not null
            && builtins.RequiresUnpreauthorizedExplicitApproval(
                tool, call.ArgumentsJson);
        var (rulesDecision, rulesPrompt) =
            await ApplyPermissionRulesAsync(run, tool, call, builtinContext,
                gateInfo?.ApprovalPreset, ct, blocksPreauthorization);
        if (rulesDecision is not null)
        {
            return rulesDecision;
        }

        var (overrideDecision, forcePrompt) =
            await ApplyUserOverrideAsync(run, tool, call, ct, blocksPreauthorization);
        if (overrideDecision is not null)
        {
            return overrideDecision;
        }

        return await LateApprovalGateAsync(run, tool, call, builtinContext,
            gateInfo?.ApprovalPreset, rulesPrompt, forcePrompt, ct);
    }

    /// <summary>Gates das chat-tools com decisão própria: ask_user (RF-005)
    /// e plan_exit (RF-003, aprovado promove o chat a build).</summary>
    private async Task<ToolGateDecision?> ChatToolGateAsync(
        ChatRun run, IReadOnlyList<Tool> tools, ProviderToolCall call,
        BuiltinToolContext builtinContext, string mode,
        string? approvalPreset, CancellationToken ct)
    {
        if (string.Equals(call.Name, "builtin:ask_user", StringComparison.OrdinalIgnoreCase))
        {
            return await AskUserAsync(run, call, approvalPreset, ct);
        }
        if (string.Equals(call.Name, "builtin:plan_exit", StringComparison.OrdinalIgnoreCase))
        {
            return await PlanExitAsync(
                run, tools, call, builtinContext, mode, approvalPreset, ct);
        }
        return null;
    }

    /// <summary>Decisões do preset: regras determinísticas do preset e o
    /// juiz LLM do smart (SPEC-20261031-smart-permission-llm) — fail-safe
    /// devolve <c>null</c> e a call segue para a fila do dono.</summary>
    private async Task<ToolGateDecision?> PresetGateDecisionAsync(
        ChatRun run, Tool tool, ProviderToolCall call, string preset,
        bool forcePrompt, CancellationToken ct)
    {
        if (!forcePrompt
            && await AutoPresetDecisionAsync(run, tool, call, preset, ct) is { } autoDecision)
        {
            return autoDecision;
        }
        if (preset == SmartPreset
            && await SmartJudgeDecisionAsync(run, call, ct) is { } smartDecision)
        {
            return smartDecision;
        }
        return null;
    }

    /// <summary>Juiz LLM do preset smart — <c>allow</c>/<c>deny</c> resolvem,
    /// <c>ask</c> devolve <c>null</c> e segue para a fila do dono.</summary>
    private async Task<ToolGateDecision?> SmartJudgeDecisionAsync(
        ChatRun run, ProviderToolCall call, CancellationToken ct)
    {
        var verdict = await smartJudge.ClassifyAsync(
            run.Id, run, call.Name, call.ArgumentsJson,
            projectRules: null,
            conversationContext: string.Join("\n",
                _recentTools.ToArray()), ct);
        await runEvents.AppendAsync(run.Id,
            $"permission.smart.{verdict.Decision}", new
            {
                actionHash = verdict.Fingerprint,
                tool = call.Name,
                decision = verdict.Decision,
                reason = verdict.Reason,
                model = verdict.Model,
                latencyMs = verdict.LatencyMs,
                fromCache = verdict.FromCache,
            }, ct);
        return verdict.Decision switch
        {
            "allow" => ToolGateDecision.Allow,
            "deny" => new ToolGateDecision(true, Output:
                $"Negado pelo juiz smart: {verdict.Reason}",
                Result: ApprovalErrorMetadata(
                    "smart_permission_denied", retryable: false)),
            _ => null,
        };
    }

    /// <summary>SPEC-20261122 RF-002: o modo persistido vale literal —
    /// build sem repo roda na pasta scratch da conversa (SPEC-20261027),
    /// sem rebaixamento silencioso para chat.</summary>
    private static string ResolveEffectiveMode(string? rawMode) =>
        PermissionRuleset.Normalize(rawMode);

    /// <summary>
    /// Policies admin (SPEC-20261018-policies-admin): hard-deny antes de
    /// qualquer camada de usuário. Candidatos: nome da tool (MCP já
    /// materializa como mcp_{server}_{tool}) e nome:arg-pattern.
    /// </summary>
    private async Task<ToolGateDecision?> PolicyDeniedAsync(
        ChatRun run, ProviderToolCall call, CancellationToken ct)
    {
        if (policies is not null
            && await policies.DenyAsync(PolicyService.ActionToolUse,
                PermissionRuleset.ResourceCandidates(call.Name, call.ArgumentsJson),
                run.UserId, ct) is { } denied)
        {
            return new ToolGateDecision(true, Output:
                "Erro: " + PolicyService.DeniedMessage(denied, call.Name),
                Result: ApprovalErrorMetadata(
                    "admin_policy_denied", retryable: false));
        }
        return null;
    }

    /// <summary>
    /// Permissions-v2 (SPEC-20261018 RF-001/RF-002/RF-003): regras
    /// ordenadas do usuário (last-match-wins) e aprovações duráveis por
    /// workdir, além do boundary <c>external_directory</c>. Ordem: regra
    /// casada → efeito; sem regra → aprovação salva casa → sua decisão;
    /// nada → segue para overrides/preset. Retorna
    /// <c>(decisão, forcePrompt)</c>.
    /// </summary>
    private async Task<(ToolGateDecision? Decision, bool ForcePrompt)> ApplyPermissionRulesAsync(
        ChatRun run, Tool? tool, ProviderToolCall call,
        BuiltinToolContext builtinContext, string? approvalPreset,
        CancellationToken ct, bool suppressAllow = false)
    {
        var argPattern = PermissionRuleset.ArgPattern(call.Name, call.ArgumentsJson);

        // RF-003: path fora do workdir → regra external_directory (default ask).
        var external = ExternalPathOf(call, builtinContext.WorkspacePath);
        if (external is not null
            && await GateExternalPathAsync(
                run, tool, call, external, builtinContext, approvalPreset, ct)
                is { } extDecision)
        {
            return (extDecision, false);
        }

        // RF-001: regras ordenadas — a última que casa decide.
        var action = PermissionRuleEvaluator.ActionOf(call.Name);
        var effect = await rules.EvaluateAsync(run.UserId, action,
            PermissionRuleset.ResourceCandidates(call.Name, call.ArgumentsJson), ct);
        switch (effect?.ToLowerInvariant())
        {
            case "deny":
                return (new ToolGateDecision(true, Output:
                    $"Erro: a call '{call.Name}' está bloqueada por regra de "
                    + $"permissão do usuário (deny {action}:{argPattern}). "
                    + "Revogue ou ajuste a regra em Settings → Permissions.",
                    Result: ApprovalErrorMetadata(
                        "permission_rule_denied", retryable: false)), false);
            case "allow":
                return suppressAllow ? (null, false) : (ToolGateDecision.Allow, false);
            case "ask":
                return (null, true);
        }

        // RF-002: aprovação salva no mesmo workdir (base da run, não o
        // worktree isolado — "sempre" vale em todos os chats do workdir).
        var workdir = await repos.ResolveWorkdirAsync(run.UserId, run.ChatId, ct);
        var saved = await rules.SavedDecisionAsync(
            run.UserId, workdir, call.Name, argPattern, ct);
        if (saved == true && suppressAllow)
        {
            return (null, false);
        }
        return saved switch
        {
            // SPEC-20261123-approval-grant-memory: aprovação salva
            // (SavedApproval durável) também emite o evento de
            // transparência — mesma linha do rememberedGrant acima.
            true => (PublishAutoGrant(run, call, argPattern, "saved"), false),
            false => (new ToolGateDecision(true, Output:
                $"Erro: a call '{call.Name}' foi rejeitada permanentemente "
                + "pelo dono neste workdir (aprovação salva deny). "
                + "Revogue em Settings → Permissions.",
                Result: ApprovalErrorMetadata(
                    "saved_approval_denied", retryable: false)), false),
            _ => (null, false),
        };
    }

    /// <summary>Gate da regra <c>external_directory</c> (RF-003): deny resolve,
    /// allow libera para a run e segue; default ask prompta e aprovado libera.
    /// <c>null</c> quando o fluxo continua para as regras ordenadas.</summary>
    private async Task<ToolGateDecision?> GateExternalPathAsync(
        ChatRun run, Tool? tool, ProviderToolCall call, string external,
        BuiltinToolContext builtinContext, string? approvalPreset,
        CancellationToken ct)
    {
        var extEffect = await rules.EvaluateAsync(
            run.UserId, "external_directory", external, ct);
        if (string.Equals(extEffect, "deny", StringComparison.OrdinalIgnoreCase))
        {
            return new ToolGateDecision(true, Output:
                $"Erro: '{external}' está fora do workspace e a regra "
                + "external_directory do usuário é deny.",
                Result: ApprovalErrorMetadata(
                    "external_directory_denied", retryable: false));
        }
        if (string.Equals(extEffect, "allow", StringComparison.OrdinalIgnoreCase))
        {
            externalAccess.Allow(run.Id, external);
            return null;
        }
        // Sem regra cadastrada o default era perguntar — em always-allow
        // o preset decide: libera o path para a run e segue para as
        // regras ordenadas (deny delas ainda vence).
        if (approvalPreset == AlwaysAllowPreset)
        {
            externalAccess.Allow(run.Id, external);
            return null;
        }
        if (tool is null)
        {
            return null;
        }
        // default ask — prompt com o path; aprovado, libera para a run.
        var gate = await AskToolApprovalAsync(
            run, call, tool, builtinContext, ct);
        if (gate.Approved)
        {
            externalAccess.Allow(run.Id, external);
        }
        return gate;
    }

    /// <summary>
    /// Path externo alvo da call (RF-003): args <c>path</c>/<c>dir</c> ou
    /// cabeçalhos de patch que resolvem fora do workdir. <c>null</c> quando
    /// tudo está dentro — symlinks contam pelo destino real.
    /// </summary>
    private static string? ExternalPathOf(ProviderToolCall call, string workspace)
    {
        foreach (var raw in CandidatePaths(call))
        {
            var resolved = ResolveAbsolute(workspace, raw);
            if (resolved is not null
                && !CommandRiskClassifier.PathInside(workspace, resolved))
            {
                return resolved;
            }
        }
        return null;
    }

    /// <summary>Paths declarados nos args (file_* path/dir + apply_patch).</summary>
    private static IEnumerable<string> CandidatePaths(ProviderToolCall call)
    {
        var name = PermissionRuleset.BuiltinName(call.Name);
        if (name is "apply_patch")
        {
            foreach (var p in PatchCandidatePaths(call))
            {
                yield return p;
            }
            yield break;
        }
        if (name.StartsWith("file_", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var p in FileCandidatePaths(name, call))
            {
                yield return p;
            }
        }
    }

    /// <summary>Paths dos ops de um apply_patch (path + move_to).</summary>
    private static IEnumerable<string> PatchCandidatePaths(ProviderToolCall call)
    {
        var patch = JsonField(call.ArgumentsJson, "patch");
        if (string.IsNullOrWhiteSpace(patch))
        {
            yield break;
        }
        var ops = ApplyPatch.Parse(patch, out _);
        if (ops is null)
        {
            yield break;
        }
        foreach (var op in ops)
        {
            yield return op.Path;
            if (op.MoveTo is { } moveTo)
            {
                yield return moveTo;
            }
        }
    }

    /// <summary>Paths dos args de uma file_* (path/dir/directory/move_to).</summary>
    private static IEnumerable<string> FileCandidatePaths(
        string name, ProviderToolCall call)
    {
        foreach (var field in new[] { "path", "dir", "directory" })
        {
            if (JsonField(call.ArgumentsJson, field) is { } p
                && !string.IsNullOrWhiteSpace(p))
            {
                yield return p;
            }
        }
        if (name is "file_write" or "file_edit"
            && JsonField(call.ArgumentsJson, "move_to") is { } m
            && !string.IsNullOrWhiteSpace(m))
        {
            yield return m;
        }
    }

    /// <summary>Absolutiza o path contra o workdir (null = inválido).</summary>
    private static string? ResolveAbsolute(string workspace, string candidate)
    {
        var trimmed = candidate.Trim().Replace('\\', '/');
        if (trimmed.StartsWith('~') || trimmed.StartsWith('$'))
        {
            trimmed = trimmed[1..].TrimStart('/', '\\');
        }
        try
        {
            var full = Path.IsPathRooted(trimmed)
                ? Path.GetFullPath(trimmed)
                : Path.GetFullPath(Path.Join(workspace, trimmed));
            // Symlink real do nó final decide o boundary (RF-003).
            FileSystemInfo? node = null;
            if (Directory.Exists(full))
            {
                node = new DirectoryInfo(full);
            }
            else if (File.Exists(full))
            {
                node = new FileInfo(full);
            }
            return node?.LinkTarget is not null
                ? node.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? full
                : full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Campo string do JSON de args da call (defensivo).</summary>
    private static string? JsonField(string? json, string field)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(field, out var el)
                && el.ValueKind == JsonValueKind.String
                    ? el.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Overrides persistentes do dono (SPEC-20261013-approval-tiers
    /// RF-002): deny → erro estruturado; allow → executa (o deny do
    /// modo já foi avaliado acima e continua absoluto); prompt →
    /// sempre pergunta, inclusive em always-allow.
    /// </summary>
    private async Task<(ToolGateDecision? Decision, bool ForcePrompt)> ApplyUserOverrideAsync(
        ChatRun run, Tool? tool, ProviderToolCall call, CancellationToken ct,
        bool suppressAllow = false)
    {
        if (tool is null)
        {
            return (null, false);
        }
        var userOverrides = await toolOverrides.GetAsync(run.UserId, ct);
        var userOverride = ToolApprovalPolicy.OverrideFor(userOverrides, call.Name);
        if (userOverride == ToolOverride.Allow && suppressAllow)
        {
            return (null, false);
        }
        return userOverride switch
        {
            ToolOverride.Deny => (new ToolGateDecision(true, Output:
                $"Erro: a tool '{call.Name}' está bloqueada pelo dono "
                + "(override deny nas aprovações por ferramenta). "
                + "Escolha outra tool ou peça para o dono ajustar o override.",
                Result: ApprovalErrorMetadata(
                    "tool_override_denied", retryable: false)), false),
            ToolOverride.Allow => (ToolGateDecision.Allow, false),
            ToolOverride.Prompt => (null, true),
            _ => (null, false),
        };
    }

    /// <summary>
    /// RF-012 (paridade OpenHands): LOW executa direto; MEDIUM executa com
    /// notice no stream; HIGH cai no fluxo de pergunta. O preset <c>smart</c>
    /// segue os mesmos tiers, mas mutações de arquivo caem na pergunta —
    /// "executa sem aprovação, com restrição em alterações". Null → segue pro ask.
    /// </summary>
    private async Task<ToolGateDecision?> AutoPresetDecisionAsync(
        ChatRun run, Tool tool, ProviderToolCall call, string preset,
        CancellationToken ct)
    {
        // Preset autonomous (SPEC-20261031-sandboxed-exec RF-004): tudo
        // permitido dentro do sandbox; fora dele (tool excluída ou sandbox
        // indisponível) cai no gate do dono / nega com erro claro.
        if (preset == "autonomous")
        {
            var sandboxOn = await OpenWebUI.Infrastructure.Sandbox.SandboxExec
                .EnabledAsync(config, ct);
            if (!sandboxOn
                || !OpenWebUI.Infrastructure.Sandbox.SandboxedProcessRunner
                    .Capabilities.Bwrap)
            {
                return new ToolGateDecision(true, Output:
                    "preset 'autonomous' exige sandbox ativo "
                    + "(Sandbox:Enabled + bwrap) — indisponível");
            }
            var sessionKey = run.Id;
            var scope = await OpenWebUI.Infrastructure.Sandbox.SandboxScope
                .LoadAsync(config, sessionKey, ct);
            if (scope.IsExcluded(call.Name))
            {
                return null; // capability fora do sandbox → prompt do dono
            }
            await runEvents.AppendAsync(run.Id,
                "permission.autonomous.allow",
                new { tool = call.Name }, ct);
            return ToolGateDecision.Allow;
        }

        switch (preset)
        {
            case AlwaysAllowPreset:
                return ToolGateDecision.Allow;
            case "allow-readonly":
                return new ToolGateDecision(false,
                    Result: ApprovalErrorMetadata(
                        "permission_preset_denied", retryable: false));
            case "auto":
            case SmartPreset:
                var workspace = Path.Join(
                    DataPaths.Root(env.ContentRootPath), "workspaces", run.UserId);
                var risk = ToolCallRiskClassifier.Classify(
                    tool, call.ArgumentsJson, workspace);
                var fileMutation = risk == ToolCallRisk.Medium
                    && preset == SmartPreset
                    && ToolCallRiskClassifier.IsFileMutation(
                        tool, call.ArgumentsJson, workspace);
                if (risk == ToolCallRisk.Low)
                {
                    return ToolGateDecision.Allow;
                }
                if (risk == ToolCallRisk.Medium && !fileMutation)
                {
                    broadcaster.Publish(run.Id,
                        $"event: status\ndata: {JsonSerializer.Serialize(new RunPhaseEvent("auto_approved", call.Name), JsonOptions)}");
                    return ToolGateDecision.Allow;
                }
                return null;
            default:
                return null;
        }
    }

    /// <summary>
    /// <c>approvals.WaitAsync</c> + keepalive de prompt-cache
    /// (SPEC-20261031-agent-prompt-pack RF-006): durante esperas longas do
    /// dono, ping leve ao provider no modelo da run a cada
    /// <c>AgentLoop:CacheKeepaliveSeconds</c> (default 0 = desligado);
    /// falhas são ignoradas — nunca interfere na run.
    /// </summary>
    /// <summary>Parâmetros da espera de aprovação (S107).</summary>
    private sealed record ApprovalWait(
        string RunId, string ChatId, string CallId, string ToolName,
        string ArgPattern, object? AskedPayload, string? UserId,
        bool CanRemember = true);

    /// <summary>
    /// Aguarda approval de forma assíncrona. A pendência é registrada antes da
    /// task ser devolvida; gates iniciam esta espera antes de publicar o evento
    /// observável para eliminar a janela de decisão rápida cair em 404.
    /// </summary>
    private Task<ChatRunApprovals.ApprovalResult> WaitApprovalAsync(
        ApprovalWait w, CancellationToken ct)
    {
        var interval = int.TryParse(cfg["AgentLoop:CacheKeepaliveSeconds"], out var ka) ? ka : 0;
        var wait = approvals.WaitAsync(w.RunId, w.ChatId, w.CallId,
            w.ToolName, ct, w.ArgPattern, w.AskedPayload, w.CanRemember);
        return interval <= 0
            ? wait
            : WaitApprovalWithKeepaliveAsync(w, wait, interval, ct);
    }

    private async Task<ChatRunApprovals.ApprovalResult> WaitApprovalWithKeepaliveAsync(
        ApprovalWait w, Task<ChatRunApprovals.ApprovalResult> wait,
        int interval, CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(interval);
        var model = ModelOfRun(w.RunId);
        while (!wait.IsCompleted)
        {
            var done = await Task.WhenAny(wait, Task.Delay(delay, CancellationToken.None));
            if (done == wait || ct.IsCancellationRequested)
            {
                break;
            }
            _ = KeepalivePingAsync(model);
        }
        return await wait;

        async Task KeepalivePingAsync(string? model)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(model))
                {
                    return;
                }
                // SPEC-20261123-cache-keepalive: o ping reusa o prefixo
                // cacheado (system prompt + tools da run) — providers com
                // prompt-cache por prefixo (Anthropic cache_control) só
                // renovam o TTL quando o início do request coincide com o
                // bloco cacheado.
                var ping = BuildKeepaliveRequest(model);
                var (_, pingUsage) = await providers.CompleteWithUsageAsync(
                    ping, w.UserId, CancellationToken.None);
                auxUsage.Record("cache_keepalive", model, pingUsage);
            }
            catch (Exception)
            {
                // Provider sem prompt-cache ou offline — no-op silencioso.
            }
        }

        ChatCompletionRequest BuildKeepaliveRequest(string model)
        {
            var requestJson = db.ChatRuns.AsNoTracking()
                .Where(r => r.Id == w.RunId)
                .Select(r => r.RequestJson)
                .FirstOrDefault();
            return ChatRunExecutor.BuildKeepaliveRequest(model, requestJson);
        }
    }

    /// <summary>
    /// Monta o ping de keepalive reusando o prefixo cacheado da run
    /// (SPEC-20261123-cache-keepalive): system messages + tools do
    /// <paramref name="requestJson"/> persistido + format de cache —
    /// providers com prompt-cache por prefixo só renovam o TTL quando o
    /// início do request coincide com o bloco cacheado. Sem request ou
    /// JSON inválido → ping mínimo.
    /// </summary>
    internal static ChatCompletionRequest BuildKeepaliveRequest(
        string model, string? requestJson)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(requestJson))
            {
                var req = JsonSerializer.Deserialize<ChatCompletionRequest>(
                    requestJson, JsonOptions);
                if (req is not null)
                {
                    var prefix = req.Messages
                        .Where(m => m.Role == RoleSystem)
                        .Append(new ChatCompletionMessage("user", "."))
                        .ToList();
                    return req with
                    {
                        Messages = prefix,
                        Stream = false,
                        CacheFormat = req.CacheFormat ?? "anthropic",
                    };
                }
            }
        }
        catch (Exception)
        {
            // RequestJson indisponível — cai no ping mínimo abaixo.
        }
        return new ChatCompletionRequest(
            model, [new ChatCompletionMessage("user", ".")],
            Stream: false);
    }

    private string? _keepaliveModel;

    /// <summary>Modelo da run (cacheado para os pings de keepalive).</summary>
    private string? ModelOfRun(string runId)
    {
        if (_keepaliveModel is not null)
        {
            return _keepaliveModel;
        }
        try
        {
            _keepaliveModel = db.ChatRuns.AsNoTracking()
                .Where(r => r.Id == runId)
                .Select(r => r.Model)
                .FirstOrDefault();
            return _keepaliveModel;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Pausa por aprovação (RF-001): o advisor revisa enquanto o dono decide.
    /// askedPayload: o GET da run devolve a pendência a quem perdeu o
    /// attach SSE (proxies que matam o stream antes do 1º evento).
    /// </summary>
    private async Task<ToolGateDecision> AskToolApprovalAsync(
        ChatRun run, ProviderToolCall call, Tool tool,
        BuiltinToolContext builtinContext, CancellationToken ct)
    {
        var useDurableDecision = _resumedPreExecutionCallIds.Remove(call.Id);
        var approvalArgPattern = PermissionRuleset.ArgPattern(
            call.Name, call.ArgumentsJson);
        var durableDecision = useDurableDecision
            ? RecoveredToolApprovalDecision(
                await db.ChatRunEvents.AsNoTracking()
                    .Where(e => e.RunId == run.Id
                        && (e.Type == PermissionPromptSuggestionService.ApprovalDecisionType
                            || e.Type == RunEventWriter.Types.ApprovalGateOpened))
                    .ToListAsync(ct),
                call.Id, call.Name, approvalArgPattern)
            : null;
        if (durableDecision == true)
        {
            return ToolGateDecision.Allow;
        }
        if (durableDecision == false)
        {
            return new ToolGateDecision(false,
                Result: ApprovalErrorMetadata("approval_denied", false));
        }

        var argsPreview = Scrub(Truncate(call.ArgumentsJson, PreviewChars));
        if (await builtins.ExplicitApprovalSummaryAsync(
                tool, call.ArgumentsJson, builtinContext, ct) is { } explicitSummary)
        {
            argsPreview = Scrub(Truncate(
                explicitSummary + "\nargs=" + call.ArgumentsJson, PreviewChars));
        }
        var kind = tool switch
        {
            _ when !string.IsNullOrWhiteSpace(tool.Code) => "python",
            _ when tool.Url.StartsWith(McpClientService.VirtualUrlPrefix,
                StringComparison.Ordinal) => "mcp",
            _ => "http",
        };
        var canRemember = !builtins.RequiresExplicitApproval(tool, call.ArgumentsJson);
        var asked = new RunApprovalAskedEvent(
            call.Id, call.Name, kind, argsPreview, canRemember);
        // RF-001 SPEC-20261226: o fato durável é obrigatório antes do
        // prompt observável; sem ele um restart deixaria a pendência 404.
        await runEvents.AppendRequiredAsync(run.Id,
            RunEventWriter.Types.ApprovalGateOpened,
            new
            {
                callId = call.Id,
                gate = "tool",
                toolName = call.Name,
                argPattern = approvalArgPattern,
                canRemember,
                asked = asked with { ArgsPreview = null },
            }, ct);
        var wait = WaitApprovalAsync(
            new ApprovalWait(run.Id, run.ChatId, call.Id, call.Name,
                approvalArgPattern,
                asked, run.UserId, canRemember), ct);
        broadcaster.Publish(run.Id,
            $"event: status\ndata: {JsonSerializer.Serialize(new RunPhaseEvent("awaiting_approval", call.Name), JsonOptions)}");
        broadcaster.Publish(run.Id,
            $"event: approval_asked\ndata: {JsonSerializer.Serialize(asked, JsonOptions)}");
        await runBus.PublishAsync(
            new AgentRunEvent(
                run.Id, run.ChatId, run.UserId, "run.approval_asked",
                JsonSerializer.Serialize(asked, JsonOptions)),
            ct);
        await KickAdvisorAsync(run, "pause", builtinContext, ct);
        var result = await wait;
        var message = string.IsNullOrWhiteSpace(result.Message)
            ? null
            : Scrub(Truncate(result.Message, PreviewChars));
        return new ToolGateDecision(result.Approved, message,
            Result: ApprovalErrorMetadata(result));
    }

    /// <summary>Decisão durável íntegra, incluindo a resposta somente quando
    /// o gate semântico a persistiu dentro do limite operacional.</summary>
    internal sealed record DurableApprovalDecisionValue(
        bool Approved, string? Message);

    /// <summary>Última decisão durável de aprovação da mesma call; null
    /// quando não há decisão íntegra. Payload corrompido/outra call é ignorado.</summary>
    internal static bool? DurableApprovalDecision(
        IEnumerable<ChatRunEvent> events, string callId, long? afterSeq = null) =>
        DurableApprovalDecisionDetails(events, callId, afterSeq)?.Approved;

    /// <summary>Decisão durável de uma tool recuperada. Com um gate íntegro
    /// desta invocação, decisões anteriores ao seq de abertura são stale;
    /// sem gate (run legada), preserva o consumo histórico da última decisão.</summary>
    internal static bool? RecoveredToolApprovalDecision(
        IEnumerable<ChatRunEvent> events, string callId,
        string toolName, string argPattern)
    {
        var materialized = events.ToList();
        if (ApprovalGateRecovery.LatestGate(materialized, callId) is not { } gate)
        {
            return DurableApprovalDecision(materialized, callId);
        }
        if (gate.Gate != "tool"
            || !string.Equals(gate.ToolName, toolName, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(gate.ArgPattern, argPattern, StringComparison.Ordinal))
        {
            return null;
        }
        return DurableApprovalDecision(
            materialized, callId, afterSeq: gate.Seq);
    }

    /// <summary>Parse de um evento de decisão: íntegro só quando callId
    /// bate, approved é booleano e message (se presente) é null ou string
    /// de até 2KB — qualquer outra forma ou json corrompido invalida o
    /// evento, que não pode autorizar nem negar ação.</summary>
    private static bool TryParseDecisionEvent(
        string payloadJson, string callId,
        out bool approved, out string? message)
    {
        approved = false;
        message = null;
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("callId", out var idElement)
                || idElement.ValueKind != JsonValueKind.String
                || idElement.GetString() != callId
                || !root.TryGetProperty("approved", out var approvedElement)
                || approvedElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return false;
            }
            if (root.TryGetProperty("message", out var messageElement))
            {
                if (messageElement.ValueKind == JsonValueKind.String
                    && messageElement.GetString() is { Length: <= 2048 } text)
                {
                    message = text;
                }
                else if (messageElement.ValueKind != JsonValueKind.Null)
                {
                    return false;
                }
            }
            approved = approvedElement.GetBoolean();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Parser conservador da decisão durável. <c>message</c> é
    /// opcional, string/null e limitado a 2KB; qualquer outra forma invalida
    /// apenas aquele evento, permitindo uma decisão anterior íntegra.</summary>
    internal static DurableApprovalDecisionValue? DurableApprovalDecisionDetails(
        IEnumerable<ChatRunEvent> events, string callId, long? afterSeq = null)
    {
        foreach (var ev in events
            .Where(e => e.Type == PermissionPromptSuggestionService.ApprovalDecisionType
                && (!afterSeq.HasValue || e.Seq > afterSeq.Value))
            .OrderByDescending(e => e.Seq))
        {
            if (TryParseDecisionEvent(
                    ev.PayloadJson, callId, out var approved, out var message))
            {
                return new DurableApprovalDecisionValue(approved, message);
            }
        }
        return null;
    }

    internal static JsonElement? ApprovalErrorMetadata(
        ChatRunApprovals.ApprovalResult result)
    {
        if (result.Approved)
        {
            return null;
        }
        var (code, retryable) = result.DenialReason switch
        {
            ChatRunApprovals.ApprovalDenialReason.Rejected =>
                ("approval_denied", false),
            ChatRunApprovals.ApprovalDenialReason.Timeout =>
                ("approval_timeout", true),
            ChatRunApprovals.ApprovalDenialReason.Cancelled =>
                ("approval_cancelled", false),
            ChatRunApprovals.ApprovalDenialReason.Conflict =>
                ("approval_conflict", false),
            _ => (null, false),
        };
        return code is null
            ? null
            : ApprovalErrorMetadata(code, retryable);
    }

    private static JsonElement ApprovalErrorMetadata(string code, bool retryable) =>
        JsonSerializer.SerializeToElement(new
        {
            errorCode = code,
            errorRetryable = retryable,
        });

    /// <summary>
    /// SPEC-20261123-approval-grant-memory: a call liberada por grant
    /// (aprovação "sempre" — in-memory do chat ou SavedApproval durável)
    /// emite <c>approval_auto_granted</c> com tool + assinatura + origem,
    /// para o dono ver no stream por que não apareceu prompt.
    /// </summary>
    private ToolGateDecision PublishAutoGrant(
        ChatRun run, ProviderToolCall call, string signature, string source)
    {
        broadcaster.Publish(run.Id,
            $"event: approval_auto_granted\ndata: {JsonSerializer.Serialize(new { callId = call.Id, tool = call.Name, signature, source }, JsonOptions)}");
        return ToolGateDecision.Allow;
    }

    /// <summary>Versão bounded do card de pergunta persistida no fato
    /// durável. O card vivo segue intacto; o histórico recebe strings
    /// truncadas/scrubbed e contagens limitadas para não virar blob.</summary>
    internal static RunQuestionAskedEvent SanitizeDurableQuestionPayload(
        RunQuestionAskedEvent asked)
    {
        const int textChars = 512;
        const int headerChars = 128;
        const int singleOptions = 20;
        const int itemOptions = 4;
        const int maxItems = 5;
        string Bound(string? value, int max)
        {
            var scrubbed = Scrub(value ?? string.Empty);
            return scrubbed.Length <= max
                ? scrubbed
                : Truncate(scrubbed, max - 1);
        }
        string[] BoundOptions(IEnumerable<string> options, int count) =>
            options.Take(count).Select(o => Bound(o, textChars)).ToArray();
        var items = asked.Questions?.Take(maxItems).Select(item =>
            new RunQuestionItem(
                Bound(item.Question, textChars),
                item.Header is null ? null : Bound(item.Header, headerChars),
                BoundOptions(item.Options, itemOptions),
                item.Multiple, item.Required)).ToArray();
        return asked with
        {
            Question = Bound(asked.Question, textChars),
            Options = BoundOptions(asked.Options, singleOptions),
            Questions = items,
        };
    }

    private sealed record RecoveredApprovalGate(
        ApprovalGateOpen Gate, DurableApprovalDecisionValue? Decision);

    /// <summary>Valida o fato durável do gate answer-bearing recuperado e
    /// lê a decisão durável da mesma invocação. Qualquer metadata ausente ou
    /// divergente falha fechado para o fallback conservador.</summary>
    private async Task<RecoveredApprovalGate?> ReadRecoveredApprovalGateAsync(
        ChatRun run, ProviderToolCall call, string expectedGate,
        CancellationToken ct)
    {
        var durableEvents = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id
                && (e.Type == RunEventWriter.Types.ApprovalGateOpened
                    || e.Type == PermissionPromptSuggestionService.ApprovalDecisionType))
            .OrderBy(e => e.Seq)
            .ToListAsync(ct);
        if (ApprovalGateRecovery.LatestGate(durableEvents, call.Id) is not { } gate
            || gate.Gate != expectedGate
            || !string.Equals(gate.ToolName, call.Name, StringComparison.OrdinalIgnoreCase)
            || !ApprovalGateRecovery.HasValidArtifact(gate))
        {
            return null;
        }
        return new RecoveredApprovalGate(
            gate, DurableApprovalDecisionDetails(
                durableEvents, call.Id, afterSeq: gate.Seq));
    }

    private static bool RecoveredPlanArtifactExists(
        BuiltinToolContext context, string planPath)
    {
        var full = WorkspaceFiles.ResolveInside(
            context.WorkspacePath, planPath, out _);
        return full is not null && File.Exists(full);
    }

    private static string RecoveredPlanWriteText(ApprovalGateOpen gate) =>
        $"Plano gravado em `{gate.PlanPath}`."
        + (string.IsNullOrWhiteSpace(gate.SessionPlanPath)
            ? string.Empty
            : $" Plano da sessão em `{gate.SessionPlanPath}`.");

    private static ToolGateDecision ConservativeInterruptedDecision() =>
        new(true, Output: RunRecoveryPlanner.InterruptedToolResult);

    /// <summary>
    /// Gate do <c>builtin:plan_exit</c> (SPEC-20261009 RF-003): só existe
    /// no modo plan — grava o plano em <c>.openwebui/plans/</c> e pergunta
    /// "Executar este plano?". Aprovado: promove o chat a build, publica o
    /// evento <c>mode</c> e devolve a instrução de execução como
    /// <see cref="ToolGateDecision.Output"/>; negado: devolve o caminho
    /// para o modelo ajustar o plano.
    /// </summary>
    /// <summary>Seção de aprovação do plan_exit: pergunta ao dono pelo
    /// mecanismo do ask_user — exceto nos presets de autonomia total
    /// (SPEC-15 RF-003), que aprovam direto e auditam via decision_auto.
    /// smart NÃO é autopick (SPEC-20261122 RF-005): a aprovação do plano
    /// é o gate humano do modo. Devolve a decisão de negação ou null
    /// quando aprovado (seguir para a promoção).</summary>
    private async Task<ToolGateDecision?> AskPlanApprovalAsync(
        ChatRun run, ProviderToolCall call, ToolExecutionOutcome? write,
        string writeText, RecoveredApprovalGate? recovered, string? preset,
        CancellationToken ct)
    {
        var recoveredDecision = recovered?.Decision;
        if (recoveredDecision is null && preset is not (AlwaysAllowPreset or "auto"))
        {
            var asked = new RunQuestionAskedEvent(call.Id, "Executar este plano?",
                ["Executar o plano", "Continuar planejando"], false);
            string? planPath = recovered?.Gate.PlanPath;
            string? sessionPlanPath = recovered?.Gate.SessionPlanPath;
            if (write?.Result is { } nullableResult
                && nullableResult.ValueKind == JsonValueKind.Object)
            {
                var structured = nullableResult;
                if (structured.TryGetProperty("path", out var pathElement)
                    && pathElement.ValueKind == JsonValueKind.String)
                {
                    planPath = pathElement.GetString();
                }
                if (structured.TryGetProperty("planPath", out var sessionElement)
                    && sessionElement.ValueKind == JsonValueKind.String)
                {
                    sessionPlanPath = sessionElement.GetString();
                }
            }
            // RF-001/RF-004 SPEC-20261226: metadata estrutural do artifact
            // permite retomar a decisão sem reescrever o plano; o conteúdo
            // do plano nunca entra no evento durável.
            await runEvents.AppendRequiredAsync(run.Id,
                RunEventWriter.Types.ApprovalGateOpened,
                new
                {
                    callId = call.Id,
                    gate = PlanExitToolName,
                    toolName = call.Name,
                    argPattern = "*",
                    canRemember = false,
                    asked = SanitizeDurableQuestionPayload(asked),
                    planPath,
                    sessionPlanPath,
                }, ct);
            var wait = WaitApprovalAsync(
                new ApprovalWait(run.Id, run.ChatId, call.Id, call.Name,
                    "*", asked, run.UserId), ct);
            broadcaster.Publish(run.Id,
                $"event: status\ndata: {JsonSerializer.Serialize(new RunPhaseEvent("awaiting_approval", call.Name), JsonOptions)}");
            broadcaster.Publish(run.Id,
                $"event: question_asked\ndata: {JsonSerializer.Serialize(asked, JsonOptions)}");
            await runBus.PublishAsync(
                new AgentRunEvent(
                    run.Id, run.ChatId, run.UserId, "run.question_asked",
                    JsonSerializer.Serialize(asked, JsonOptions)),
                ct);
            var result = await wait;

            if (!result.Approved)
            {
                var note = string.IsNullOrWhiteSpace(result.Message)
                    ? string.Empty
                    : $" (nota: {Scrub(Truncate(result.Message, PreviewChars))})";
                return new ToolGateDecision(true, Output:
                    $"{writeText}\n\nPlano não aprovado{note} — ajuste o plano "
                    + "com as tools de leitura e chame plan_exit de novo.");
            }
        }
        else if (recoveredDecision is { Approved: false } denied)
        {
            var note = string.IsNullOrWhiteSpace(denied.Message)
                ? string.Empty
                : $" (nota: {Scrub(Truncate(denied.Message, PreviewChars))})";
            return new ToolGateDecision(true, Output:
                $"{writeText}\n\nPlano não aprovado{note} — ajuste o plano "
                + "com as tools de leitura e chame plan_exit de novo.");
        }
        else if (recoveredDecision is null)
        {
            PublishDecisionAuto(run, call.Id, PlanExitToolName, "Executar o plano");
        }
        return null;
    }

    private async Task<ToolGateDecision> PlanExitAsync(
        ChatRun run, IReadOnlyList<Tool> tools, ProviderToolCall call,
        BuiltinToolContext builtinContext, string mode, string? preset,
        CancellationToken ct)
    {
        if (mode != PermissionRuleset.PlanMode)
        {
            return new ToolGateDecision(true, Output:
                "Erro: plan_exit só existe no modo plan — a conversa já está em build.");
        }

        var wasRecovered = _resumedPreExecutionCallIds.Remove(call.Id);
        var recovered = wasRecovered
            ? await ReadRecoveredApprovalGateAsync(run, call, PlanExitToolName, ct)
            : null;
        if (wasRecovered
            && (recovered is null
                || !RecoveredPlanArtifactExists(builtinContext, recovered.Gate.PlanPath!)))
        {
            return ConservativeInterruptedDecision();
        }

        // 1. Grava o plano no workdir jailed — mesmo negado, fica salvo. Na
        // retomada o artifact já gravado é obrigatório: reusamos somente os
        // paths duráveis e nunca reescrevemos o arquivo.
        ToolExecutionOutcome? write = null;
        string writeText;
        if (recovered is not null)
        {
            writeText = RecoveredPlanWriteText(recovered.Gate);
        }
        else
        {
            write = await toolExecutor.ExecuteAsync(
                tools, call.Name, call.ArgumentsJson, builtinContext, ct);
            writeText = write.Text;
            if (write.Text.StartsWith("Erro", StringComparison.Ordinal))
            {
                return new ToolGateDecision(true, Output: write.Text);
            }
        }

        // 2. Pergunta ao dono pelo mesmo mecanismo do ask_user — exceto
        //    nos presets de autonomia total (SPEC-15 RF-003), que aprovam
        //    direto e auditam a escolha via decision_auto. smart NÃO é
        //    autopick aqui (SPEC-20261122 RF-005): virou o preset padrão
        //    de plan/build e a aprovação do plano é o gate humano do modo
        //    — auto-responder esvaziaria o "aprovar → build".
        if (await AskPlanApprovalAsync(run, call, write, writeText,
                recovered, preset, ct) is { } planDenied)
        {
            return planDenied;
        }

        // 3. Promoção plan → build: persiste no chat, publica o evento
        //    (o chip do cliente atualiza ao vivo) e instrui o modelo.
        //    SPEC-20261122 RF-001: o alvo é sempre build — a exigência de
        //    repo vinculado foi removida pela SPEC-20261027 (a pasta
        //    scratch da conversa cobre workdir sem binding). O preset de
        //    entrada (RF-005) sobe para smart quando não pinado.
        const string target = PermissionRuleset.BuildMode;
        await db.Chats.Where(c => c.Id == run.ChatId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.Mode, target), ct);
        if (await db.Chats.FirstOrDefaultAsync(c => c.Id == run.ChatId, ct)
                is { } promoted
            && await ChatModeTransitions.ApplyEntryPresetAsync(
                config, promoted, target, ct))
        {
            await db.SaveChangesAsync(ct);
        }
        _lastGateMode = target;
        broadcaster.Publish(run.Id,
            $"event: mode\ndata: {JsonSerializer.Serialize(new RunModeEvent(target), JsonOptions)}");
        return new ToolGateDecision(true, Output:
            $"{writeText}\n\nPlano aprovado — execute o plano agora. "
                + "O modo build está ativo: tools de escrita/execução liberadas "
                + "nesta run (o gate de aprovação do preset segue valendo).");
    }

    /// <summary>
    /// Gate do <c>builtin:ask_user</c> (RF-005): publica
    /// <c>question_asked</c> com a pergunta e opções dos args, espera a
    /// decisão do dono pelo mesmo mecanismo de aprovação e devolve a
    /// resposta como <see cref="ToolGateDecision.Output"/> — a tool não
    /// executa de fato. Negar/pular → "o usuário não respondeu" (a run
    /// segue; o modelo decide o próximo passo).
    /// </summary>
    private async Task<ToolGateDecision> AskUserAsync(
        ChatRun run, ProviderToolCall call, string? preset, CancellationToken ct)
    {
        // NormalizeArgs desembrulha args double-encoded (string com o
        // objeto dentro — Gemini/OmniRoute). Sem isso o TryGetProperty
        // em root String lançava InvalidOperationException e a run
        // inteira ia para failed.
        var args = BuiltinToolRegistry.NormalizeArgs(call.ArgumentsJson);
        var (items, parseError) = ParseAskUserItems(args);
        if (parseError is not null || items is null)
        {
            return parseError ?? new ToolGateDecision(
                true, Output: "Pergunta malformada (args inválidos).");
        }

        var first = items[0];
        var single = items.Count == 1;
        if (_resumedPreExecutionCallIds.Remove(call.Id))
        {
            var recovered = await ReadRecoveredApprovalGateAsync(
                run, call, AskUserToolName, ct);
            if (recovered is null)
            {
                return ConservativeInterruptedDecision();
            }
            if (recovered.Decision is { } durableDecision)
            {
                return QuestionDecisionOutput(
                    durableDecision.Approved, durableDecision.Message, items, single);
            }
        }

        // SPEC-15 RF-003: preset autônomo responde sozinho, sem pausar a
        // run — opções → a recomendada (marcada) ou a primeira; resposta
        // livre → diretriz autônoma padrão. Antes, qualquer pergunta sem
        // opções travava a run esperando o dono, mesmo em always-allow/auto.
        // Devin #458: pergunta livre que pede dado só-do-dono (senha,
        // token, credencial...) NÃO recebe a resposta genérica — ela
        // continua no fluxo de aprovação abaixo e alcança o usuário.
        if (IsAutoPickPreset(preset) && !items.Any(RequiresOwnerInput))
        {
            return AutoPickAnswer(run, call.Id, items, single);
        }

        var asked = new RunQuestionAskedEvent(
            call.Id,
            Scrub(Truncate(first.Question, PreviewChars)),
            first.Options, first.Multiple,
            single ? null : items.Select(i => i with
            {
                Question = Scrub(Truncate(i.Question, PreviewChars))
            }).ToArray(),
            "builtin:ask_user");
        // RF-001 SPEC-20261226: question gates também precisam de fato
        // durável antes da publicação para sobreviver a restart.
        await runEvents.AppendRequiredAsync(run.Id,
            RunEventWriter.Types.ApprovalGateOpened,
            new
            {
                callId = call.Id,
                gate = AskUserToolName,
                toolName = call.Name,
                argPattern = "*",
                canRemember = false,
                asked = SanitizeDurableQuestionPayload(asked),
            }, ct);
        var wait = WaitApprovalAsync(
            new ApprovalWait(run.Id, run.ChatId, call.Id, call.Name,
                "*", asked, run.UserId), ct);
        broadcaster.Publish(run.Id,
            $"event: status\ndata: {JsonSerializer.Serialize(new RunPhaseEvent("awaiting_approval", call.Name), JsonOptions)}");
        broadcaster.Publish(run.Id,
            $"event: question_asked\ndata: {JsonSerializer.Serialize(asked, JsonOptions)}");
        await runBus.PublishAsync(
            new AgentRunEvent(
                run.Id, run.ChatId, run.UserId, "run.question_asked",
                JsonSerializer.Serialize(asked, JsonOptions)),
            ct);
        var result = await wait;

        return QuestionDecisionOutput(
            result.Approved, result.Message, items, single);
    }

    /// <summary>Output semântico único do ask_user para a decisão viva ou
    /// recuperada: recusa vira não-resposta; forms multi preservam o JSON de
    /// answers; texto simples segue scrubbed/truncado.</summary>
    private static ToolGateDecision QuestionDecisionOutput(
        bool approved, string? message, List<RunQuestionItem> items, bool single)
    {
        // RF-004: deny/skip devolve recusa — a run segue, o modelo decide.
        if (!approved || string.IsNullOrWhiteSpace(message))
        {
            return new ToolGateDecision(true,
                Output: single ? "O usuário não respondeu." : "usuário recusou responder");
        }

        // RF-002/003: no form multi a resposta vem como JSON {answers:[..]}
        // alinhado por índice (string | string[] | null por item); texto
        // solto é tratado como resposta do item 0.
        if (!single && TryParseAnswers(message, items.Count, out var answers))
        {
            return new ToolGateDecision(true, Output: Scrub(answers));
        }
        return new ToolGateDecision(true,
            Output: Scrub(Truncate(message, PreviewChars)));
    }

    /// <summary>
    /// Parse dos args do ask_user: questions[] (form multi, cap 5 —
    /// SPEC-20261016-question-forms RF-001) ou a forma singular como
    /// açúcar de 1 item. Devolve os itens ou o erro a responder.
    /// </summary>
    private static (List<RunQuestionItem>? Items, ToolGateDecision? Error) ParseAskUserItems(
        JsonElement args)
    {
        try
        {
            if (args.ValueKind != JsonValueKind.Object)
            {
                return (null, new ToolGateDecision(
                    true, Output: "Pergunta malformada (args inválidos)."));
            }
            List<RunQuestionItem> items;
            if (args.TryGetProperty("questions", out var qs)
                && qs.ValueKind == JsonValueKind.Array)
            {
                if (qs.GetArrayLength() > 5)
                {
                    return (null, new ToolGateDecision(
                        true, Output: "Erro: max 5 questions por chamada."));
                }
                items = [.. qs.EnumerateArray().Select(ParseQuestionItem)];
            }
            else
            {
                var question = args.TryGetProperty("question", out var q)
                    && q.GetString() is { Length: > 0 } qt ? qt : "?";
                var options = ParseOptions(args);
                var multiple = args.TryGetProperty("multiple", out var m)
                    && m.ValueKind == JsonValueKind.True;
                items = [new RunQuestionItem(question, null, options, multiple, true)];
            }
            return items.Count == 0
                ? (null, new ToolGateDecision(
                    true, Output: "Pergunta malformada (questions vazio)."))
                : (items, null);
        }
        catch (JsonException)
        {
            return (null, new ToolGateDecision(
                true, Output: "Pergunta malformada (args inválidos)."));
        }
    }

    /// <summary>
    /// Resposta autônoma do ask_user (SPEC-15 RF-003): opções → a
    /// recomendada ou a primeira; resposta livre → diretriz padrão.
    /// </summary>
    private ToolGateDecision AutoPickAnswer(
        ChatRun run, string callId, List<RunQuestionItem> items, bool single)
    {
        static string Auto(RunQuestionItem i) => i.Options.Length > 0
            ? PickRecommended(i.Options)
            : AutonomousAnswer;
        if (single)
        {
            var pick = Auto(items[0]);
            PublishDecisionAuto(run, callId, AskUserToolName, pick);
            return new ToolGateDecision(true, Output: pick);
        }
        var picks = items.Select(Auto).ToList();
        PublishDecisionAuto(run, callId, AskUserToolName, picks[0]);
        return new ToolGateDecision(
            true, Output: JsonSerializer.Serialize(new { answers = picks }, JsonOptions));
    }

    /// <summary>Item do form multi-pergunta (options aceitam string ou {label,description}).</summary>
    private static RunQuestionItem ParseQuestionItem(JsonElement el)
    {
        var question = el.TryGetProperty("question", out var q)
            && q.GetString() is { Length: > 0 } qt ? qt : "?";
        var header = el.TryGetProperty("header", out var h)
            && h.GetString() is { Length: > 0 } ht ? ht : null;
        var options = ParseOptions(el);
        var multiple = el.TryGetProperty("multiple", out var m)
            && m.ValueKind == JsonValueKind.True;
        var required = !el.TryGetProperty("required", out var r)
            || r.ValueKind != JsonValueKind.False;
        return new RunQuestionItem(question, header, options, multiple, required);
    }

    /// <summary>Lê options[] — strings puras ou objetos {label,description}.</summary>
    private static string[] ParseOptions(JsonElement el)
    {
        if (!el.TryGetProperty("options", out var opts)
            || opts.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        return [.. opts.EnumerateArray()
            .Select(OptionLabel)
            .Where(o => !string.IsNullOrWhiteSpace(o))
            .Select(o => o!)
            .Take(4)];

        static string? OptionLabel(JsonElement o)
        {
            if (o.ValueKind == JsonValueKind.String)
            {
                return o.GetString();
            }
            if (o.ValueKind == JsonValueKind.Object
                && o.TryGetProperty("label", out var l))
            {
                return l.GetString();
            }
            return null;
        }
    }

    /// <summary>
    /// Valida/normaliza o JSON {answers:[..]} da resposta do form: exige
    /// exatamente <paramref name="count"/> posições; cada item é string,
    /// array de strings ou null. Devolve o JSON reemitido (capado).
    /// </summary>
    private static bool TryParseAnswers(string message, int count, out string answers)
    {
        answers = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(message);
            if (!doc.RootElement.TryGetProperty("answers", out var array)
                || array.ValueKind != JsonValueKind.Array
                || array.GetArrayLength() != count)
            {
                return false;
            }

            // JsonElement só é válida enquanto o doc vive — normaliza aqui.
            var normalized = new List<object?>(count);
            foreach (var item in array.EnumerateArray())
            {
                switch (item.ValueKind)
                {
                    case JsonValueKind.String:
                        normalized.Add(item.GetString());
                        break;
                    case JsonValueKind.Array:
                        normalized.Add(item.EnumerateArray()
                            .Where(v => v.ValueKind == JsonValueKind.String)
                            .Select(v => v.GetString()).ToList());
                        break;
                    case JsonValueKind.Null:
                        normalized.Add(null);
                        break;
                    default:
                        return false;
                }
            }
            answers = JsonSerializer.Serialize(new { answers = normalized }, JsonOptions);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Pergunta livre (sem opções) cujo texto pede um dado que
    /// só o dono pode fornecer — senhas, tokens, credenciais, decisões de
    /// acesso. Em preset autônomo, essas ainda vão ao usuário.</summary>
    private static bool RequiresOwnerInput(RunQuestionItem item) =>
        item.Options.Length == 0 && UserInputKeywords.Any(k =>
            item.Question.Contains(k, StringComparison.OrdinalIgnoreCase));

    /// <summary>Marcadores de "input só do usuário" (pt/en) usados por
    /// <see cref="RequiresOwnerInput"/>.</summary>
    private static readonly string[] UserInputKeywords =
    [
        "senha", "password", "passwd", "token", "secret", "api key",
        "apikey", "api-key", "credencial", "credential", "username",
        "usuário", "usuario", "email", "e-mail", "sudo", "login",
    ];

    /// <summary>
    /// Presets que respondem perguntas com opções sozinhos (SPEC-15 RF-003).
    /// <c>approve-mutations</c>/<c>allow-readonly</c> seguem perguntando.
    /// </summary>
    private static bool IsAutoPickPreset(string? preset) =>
        preset is SmartPreset or AlwaysAllowPreset or "auto";

    /// <summary>
    /// Resposta autônoma padrão para pergunta de texto livre em preset
    /// auto-pick — instrui o modelo a decidir sozinho em vez de travar a run.
    /// </summary>
    private const string AutonomousAnswer =
        "O usuário está em modo autônomo — decida pela melhor alternativa "
        + "e prossiga com o trabalho.";

    /// <summary>
    /// Opção recomendada = a que o modelo marcou com "(recomendado)" /
    /// "(recommended)"; senão a primeira (SPEC-15 RF-003 — determinístico).
    /// </summary>
    private static string PickRecommended(string[] options) =>
        options.FirstOrDefault(o =>
            o.Contains("recomendad", StringComparison.OrdinalIgnoreCase)
            || o.Contains("recommended", StringComparison.OrdinalIgnoreCase))
        ?? options[0];

    /// <summary>Audita a escolha automática no SSE (SPEC-15 RF-003).</summary>
    private void PublishDecisionAuto(
        ChatRun run, string callId, string source, string chosen) =>
        broadcaster.Publish(run.Id,
            $"event: decision_auto\ndata: {JsonSerializer.Serialize(new RunDecisionAutoEvent(callId, source, Scrub(Truncate(chosen, PreviewChars)), "recommended_option"), JsonOptions)}");

    /// <summary>Esconde padrões óbvios de secret antes de publicar no SSE.</summary>
    internal static string Scrub(string value)
    {
        var scrubbed = SecretPattern.Replace(value, m
            => m.Value.StartsWith("Bearer", StringComparison.Ordinal)
                ? "Bearer ***"
                : m.Value[..3] + "***");
        return scrubbed;
    }

    private static readonly System.Text.RegularExpressions.Regex SecretPattern = new(
        @"Bearer\s+[^\s""']+|sk-[A-Za-z0-9_-]{8,}",
        System.Text.RegularExpressions.RegexOptions.Compiled, RegexDefaults.MatchTimeout);

    /// <summary>Roteia `pipeline:{id}` e repassa as linhas SSE do upstream.</summary>
    private async Task RunPipelineAsync(
        ChatCompletionRequest request, ChatRun run, CancellationToken ct)
    {
        var pipeId = request.Model["pipeline:".Length..];
        var (server, body, valvesJson) = await ChatPipeline.PreparePipelineRouteAsync(
            request, db, pipelines, ct);
        if (server is null)
        {
            broadcaster.Publish(run.Id, $"data: {JsonSerializer.Serialize(new { error = $"Pipe '{pipeId}' não encontrado." })}");
            return;
        }

        var proxied = await pipelines.RouteCompletionAsync(server, body, valvesJson, ct);
        if (proxied.Response is null)
        {
            broadcaster.Publish(run.Id, $"data: {JsonSerializer.Serialize(new { error = $"Falha no servidor de pipelines: {proxied.Error}" })}");
            return;
        }

        using var upstream = proxied.Response;
        if (!upstream.IsSuccessStatusCode)
        {
            var body_ = await upstream.Content.ReadAsStringAsync(ct);
            broadcaster.Publish(run.Id, $"data: {JsonSerializer.Serialize(new { error = $"Pipeline devolveu {(int)upstream.StatusCode}: {Truncate(body_, 500)}" })}");
            return;
        }

        using var reader = new StreamReader(await upstream.Content.ReadAsStreamAsync(ct));
        var accumulated = new StringBuilder();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0)
            {
                continue;
            }

            broadcaster.Publish(run.Id, line);
            AccumulateDelta(line, accumulated);
        }

        run.PartialContent = accumulated.ToString();
        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>Extrai o delta de texto de uma linha SSE `data: {...}`.</summary>
    private static void AccumulateDelta(string line, StringBuilder into)
    {
        if (!line.StartsWith("data: ", StringComparison.Ordinal) || line == SseDoneLine)
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(line["data: ".Length..]);
            if (doc.RootElement.TryGetProperty("choices", out var choices)
                && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
            {
                var delta = choices[0].TryGetProperty("delta", out var d) ? d : default;
                var piece = delta.ValueKind == JsonValueKind.Object
                    && delta.TryGetProperty("content", out var c)
                        ? c.GetString()
                        : null;
                if (piece is not null)
                {
                    into.Append(piece);
                }
            }
        }
        catch (JsonException)
        {
            // Linha não-JSON (keep-alive etc.): ignora.
        }
    }

    /// <summary>
    /// Persiste <c>run.MetaJson.usage</c> (SPEC-20261016-agent-steps-usage
    /// RF-004/RF-005): steps executados sempre; tokens só quando o provider
    /// reportou; <c>costUsd</c> quando <c>ModelEntry.MetaJson.cost</c> tem
    /// input+output (USD por 1M tokens). Ausência é omitida, nunca zero
    /// inventado.
    /// </summary>
    private async Task ApplyUsageMetaAsync(
        ChatRun run, ChatPipeline.ToolLoopOutcome outcome, CancellationToken ct)
    {
        var usages = outcome.StepUsages ?? [];
        // Ledger consultável (SPEC-20261023-run-cost-budgets RF-001):
        // 1 record por run, idempotente por RunId — tokens só quando o
        // provider reporta; CostUsd null = preço/usage desconhecido.
        var promptSum = usages.Sum(u => (long)u.PromptTokens);
        var completionSum = usages.Sum(u => (long)u.CompletionTokens);
        var reasoningSum = usages.Sum(u => (long)(u.ReasoningTokens ?? 0));
        var costUsd = usages.Count > 0
            ? await ModelCostAsync(run.Model, run.UserId,
                (int)Math.Min(int.MaxValue, promptSum),
                (int)Math.Min(int.MaxValue, completionSum), ct)
            : null;
        await usageLedger.RecordAsync(
            new RunUsageLedgerService.UsageEntry(
                run.Id, run.ChatId, run.UserId, run.ParentRunId, run.Model,
                outcome.TotalSteps, promptSum, completionSum, reasoningSum,
                costUsd), ct);

        if (outcome.TotalSteps <= 0)
        {
            return;
        }

        var meta = new Dictionary<string, object?>
        {
            ["steps"] = outcome.TotalSteps,
        };
        if (usages.Count > 0)
        {
            meta["promptTokens"] = usages.Sum(u => u.PromptTokens);
            meta["completionTokens"] = usages.Sum(u => u.CompletionTokens);
            // RF-008: agregados billable só quando todos os steps reportam —
            // cobertura parcial degrada omitindo o agregado em vez de
            // apresentar soma enviesada como se fosse total.
            if (usages.All(u => u.BillableInputTokens is not null))
            {
                meta["billableInputTokens"] = usages.Sum(u => u.BillableInputTokens);
            }
            if (usages.All(u => u.BillableOutputTokens is not null))
            {
                meta["billableOutputTokens"] = usages.Sum(u => u.BillableOutputTokens);
            }
            var reasoning = usages.Sum(u => u.ReasoningTokens ?? 0);
            if (usages.Any(u => u.ReasoningTokens is not null))
            {
                meta["reasoningTokens"] = reasoning;
            }
            // SPEC-20261229 RF-008: diagnóstico por leaf — modelo efetivo
            // com variante exata e contadores de cache quando reportados;
            // campos aditivos, ausentes quando desconhecidos.
            meta["perStep"] = usages.Select(u =>
            {
                var step = new Dictionary<string, object?>
                {
                    ["step"] = u.Step,
                    ["promptTokens"] = u.PromptTokens,
                    ["completionTokens"] = u.CompletionTokens,
                    ["reasoningTokens"] = u.ReasoningTokens,
                };
                if (u.ModelId is not null)
                {
                    step["model"] = u.ModelId;
                }
                if (u.CachedTokens is not null)
                {
                    step["cachedTokens"] = u.CachedTokens;
                }
                if (u.CacheWriteTokens is not null)
                {
                    step["cacheWriteTokens"] = u.CacheWriteTokens;
                }
                if (u.BillableInputTokens is not null)
                {
                    step["billableInputTokens"] = u.BillableInputTokens;
                }
                if (u.BillableOutputTokens is not null)
                {
                    step["billableOutputTokens"] = u.BillableOutputTokens;
                }
                return step;
            }).ToList();

            if (costUsd is { } cost)
            {
                meta["costUsd"] = Math.Round(cost, 6);
            }
        }

        // RF-008 (I3): chamadas auxiliares controladas pela run (compaction,
        // correção estruturada, keepalive) — metadata aditiva por categoria,
        // nunca fingidas como steps do tool loop. Usage null do provider
        // aparece como cobertura "unknown", não custo zero.
        var auxEntries = auxUsage.Snapshot();
        if (auxEntries.Count > 0)
        {
            meta["auxiliary"] = auxEntries.Select(e =>
            {
                var entry = new Dictionary<string, object?>
                {
                    ["category"] = e.Category,
                    ["coverage"] = e.Usage is not null ? "reported" : "unknown",
                };
                if (e.ModelId is not null)
                {
                    entry["model"] = e.ModelId;
                }
                if (e.Usage is { } eu)
                {
                    entry["promptTokens"] = eu.PromptTokens;
                    entry["completionTokens"] = eu.CompletionTokens;
                    if (eu.BillableInputTokens is not null)
                    {
                        entry["billableInputTokens"] = eu.BillableInputTokens;
                    }
                    if (eu.BillableOutputTokens is not null)
                    {
                        entry["billableOutputTokens"] = eu.BillableOutputTokens;
                    }
                    if (eu.CachedTokens is not null)
                    {
                        entry["cachedTokens"] = eu.CachedTokens;
                    }
                    if (eu.CacheWriteTokens is not null)
                    {
                        entry["cacheWriteTokens"] = eu.CacheWriteTokens;
                    }
                }
                return entry;
            }).ToList();
        }

        var full = ReadMetaDict(run.MetaJson);
        full["usage"] = meta;
        run.MetaJson = JsonSerializer.Serialize(full, JsonOptions);
    }

    /// <summary>
    /// Veto de budget por rodada (SPEC-20261023-run-cost-budgets
    /// RF-002/003): compara o custo acumulado da run (steps executados,
    /// calculado com a tabela de preços do modelo) mais os filhos já
    /// finalizados na cadeia contra <c>usdPerRun</c>, e o mês do usuário
    /// incluindo o acumulado corrente contra <c>usdPerMonth</c>/
    /// <c>tokensPerMonth</c>. Ao passar de <c>warnAtPercent</c>% do teto
    /// mensal emite o evento <c>budget_warning</c> uma vez por run.
    /// </summary>
    private async Task<string?> RunBudgetCheckAsync(
        ChatRun run, BudgetLimits limits, CancellationToken ct)
    {
        if (limits.IsEmpty || !await budgets.EnabledAsync(ct))
        {
            return null;
        }
        var ownUsd = await ModelCostAsync(run.Model, run.UserId,
            (int)Math.Min(int.MaxValue, _runPromptTokens),
            (int)Math.Min(int.MaxValue, _runCompletionTokens), ct);
        // Cadeia: filhos finalizados já estão no ledger; o record desta
        // run ainda não — soma o acumulado dela por cima (RF-003).
        var chainUsd = (ownUsd ?? 0)
            + await usageLedger.ChainCostUsdAsync(run.Id, ct);
        var month = await budgets.MonthTotalsSafeAsync(run.UserId, ct);
        var monthUsd = month.CostUsd + (ownUsd ?? 0);
        var monthTokens = month.PromptTokens + month.CompletionTokens
            + _runPromptTokens + _runCompletionTokens;

        if (limits.UsdPerRun is { } ur && chainUsd > ur)
        {
            return $"budget_exceeded: custo da cadeia da run "
                + $"(${chainUsd:F4}) passou do teto usdPerRun (${ur:F2}).";
        }
        if (limits.UsdPerMonth is { } um && monthUsd >= um)
        {
            return $"budget_exceeded: custo do mês (${monthUsd:F4}) atingiu "
                + $"o teto usdPerMonth (${um:F2}).";
        }
        if (limits.TokensPerMonth is { } tm && monthTokens >= tm)
        {
            return $"budget_exceeded: tokens do mês ({monthTokens}) "
                + $"atingiram o teto tokensPerMonth ({tm}).";
        }
        await WarnIfNearBudgetAsync(run, limits, monthUsd, ct);
        return null;
    }

    /// <summary>Aviso de orçamento 1× por run ao cruzar warnPct do teto mensal.</summary>
    private async Task WarnIfNearBudgetAsync(
        ChatRun run, BudgetLimits limits, double monthUsd, CancellationToken ct)
    {
        if (_budgetWarned || limits.UsdPerMonth is not { } umw)
        {
            return;
        }
        var warnPct = await budgets.WarnAtPercentAsync(ct);
        if (monthUsd < umw * warnPct / 100d)
        {
            return;
        }
        _budgetWarned = true;
        await runEvents.AppendAsync(run.Id,
            RunEventWriter.Types.BudgetWarning,
            new
            {
                usedUsd = Math.Round(monthUsd, 6),
                usdPerMonth = umw,
                pct = warnPct,
            }, ct);
    }

    /// <summary>
    /// Meta da retomada (SPEC-20261016-run-recovery RF-006):
    /// <c>resumedCount</c> acumula restarts da run e <c>lastSeq</c> marca o
    /// último evento aplicado — ambos expostos no response via MetaJson.
    /// </summary>
    private async Task BumpResumeMetaAsync(
        ChatRun run, long lastSeq, CancellationToken ct)
    {
        var meta = ReadMetaDict(run.MetaJson);
        var resumed = meta.TryGetValue("resumedCount", out var prev)
            && prev is JsonElement el && el.TryGetInt32(out var n)
                ? n : 0;
        meta["resumedCount"] = resumed + 1;
        meta["lastSeq"] = lastSeq;
        run.MetaJson = JsonSerializer.Serialize(meta, JsonOptions);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>MetaJson → dicionário (vazio quando ausente/corrompido).</summary>
    private static Dictionary<string, object?> ReadMetaDict(string? metaJson)
    {
        if (metaJson is null)
        {
            return new();
        }
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, object?>>(
                metaJson, JsonOptions) ?? new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    /// <summary>
    /// Custo estimado da run (RF-005): <c>ModelEntry.MetaJson</c>
    /// <c>{"cost":{"input":x,"output":y"}}</c> em USD/1M tokens. Só com os
    /// dois campos — custo parcial é omitido (edge case do SPEC).
    /// </summary>
    private async Task<double?> ModelCostAsync(
        string model, string userId,
        int promptTokens, int completionTokens, CancellationToken ct)
    {
        if (await budgets.ModelCostRatesAsync(model, userId, ct) is not { } rates)
        {
            return null;
        }
        return promptTokens * rates.Input / 1_000_000d
            + completionTokens * rates.Output / 1_000_000d;
    }

    /// <summary>
    /// Finaliza a operação de forma assíncrona.
    /// </summary>
    private async Task FinishAsync(
        ChatRun run, string content, string? status = null,
        IReadOnlyList<ChatCompletionMessage>? toolMessages = null)
    {
        // Defesa em profundidade (RF-005 reasoning-tag-sanitization): o
        // content já passou pelos filtros do ProviderService, mas qualquer
        // caminho que escape (steer, retry, continuação, tool loop) não
        // pode persistir marcadores <|…|>/tags de raciocínio na mensagem.
        content = ReasoningMarkupFilter.Strip(content);
        // SessionEnd (SPEC-20261031-lifecycle-hooks RF-006): dispara no
        // fim da run — contextos de saída são só auditáveis (não há
        // próximo round); erros nunca falham o encerramento.
        try
        {
            await hooks.RunAsync("SessionEnd",
                await repos.ResolveWorkdirAsync(
                    run.UserId, run.ChatId, CancellationToken.None),
                run, null, new { stop_reason = status ?? "completed" },
                CancellationToken.None);
        }
        catch (Exception) { /* hook de saída nunca derruba a run */ }
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var terminalStatus = status ?? ChatRunStatus.Completed;
        var fromStatus = await db.ChatRuns.AsNoTracking()
            .Where(r => r.Id == run.Id)
            .Select(r => r.Status)
            .FirstOrDefaultAsync(CancellationToken.None) ?? run.Status;
        run.Status = terminalStatus;
        run.CompletedAt = now;
        // Run falha: o motivo antes ficava só em run.Error — a run morria
        // sem mensagem no chat e a UI recarregada não mostrava nada
        // (incidente 2026-11-07, provider sem créditos → "chat travado").
        // Persiste o erro como bloco visível do assistant.
        var persistContent = content;
        if (status == ChatRunStatus.Failed && run.Error is { Length: > 0 } failNote)
        {
            persistContent = content.Length > 0
                ? $"{content}\n\n> ⚠️ {failNote}"
                : $"> ⚠️ {failNote}";
        }
        run.PartialContent = persistContent;

        // RF-006 run-recovery: lastSeq final no meta — posição do stream
        // de eventos consultável pelo response da run.
        var lastSeq = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id)
            .Select(e => (long?)e.Seq)
            .MaxAsync(CancellationToken.None);
        if (lastSeq is { } seq)
        {
            var meta = ReadMetaDict(run.MetaJson);
            meta["lastSeq"] = seq;
            run.MetaJson = JsonSerializer.Serialize(meta, JsonOptions);
        }

        if (persistContent.Length > 0 || toolMessages is { Count: > 0 })
        {
            var chat = await db.Chats.Include(c => c.Messages)
                .FirstOrDefaultAsync(c => c.Id == run.ChatId, CancellationToken.None);
            if (chat is not null)
            {
                AppendRunMessages(run, chat, persistContent, toolMessages, now);
            }
        }

        await db.SaveChangesAsync(CancellationToken.None);
        const string actor = RoleSystem;
        var reason = terminalStatus switch
        {
            ChatRunStatus.Stopped => "executor_stopped",
            ChatRunStatus.Failed => "executor_failure",
            _ => "executor_completed",
        };
        await runEvents.AppendRunStateAsync(
            run.Id, fromStatus, terminalStatus,
            actor, reason, CancellationToken.None);
        var terminalSeq = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id)
            .Select(e => (long?)e.Seq)
            .MaxAsync(CancellationToken.None);
        if (terminalSeq is { } finalSeq && finalSeq != lastSeq)
        {
            var meta = ReadMetaDict(run.MetaJson);
            meta["lastSeq"] = finalSeq;
            run.MetaJson = JsonSerializer.Serialize(meta, JsonOptions);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        // Steers mode=queue ainda pendentes: o caminho "ficaria ociosa" do
        // tool loop nem sempre roda (teto de steps, veto de budget, falha)
        // — sem o drain elas morriam órfãs e eram expurgadas em silêncio.
        // Roda antes do evento terminal para o reload do cliente já
        // enxergar a run filha (mesmo padrão do auto-chain).
        await DrainQueuedSteersAsync(run);
        broadcaster.Publish(
            run.Id,
            $"event: status\ndata: {JsonSerializer.Serialize(new { status = run.Status })}");
        await PublishRunFinishedAsync(run);
    }

    /// <summary>
    /// SPEC-20261010-steer-queue follow-up: <c>queue</c> só era promovida
    /// dentro do tool loop quando a run "ficaria ociosa". Runs que terminam
    /// por outros caminhos (completed com teto/veto, failed) deixavam as
    /// mensagens enfileiradas órfãs — o usuário pedia "enviar quando a
    /// tarefa concluir" e a msg sumia. O drain promove as pendentes para
    /// mensagens <c>user</c> no leaf e enfileira uma run filha que as
    /// responde. Run <c>stopped</c> não drena — halt explícito do usuário é
    /// absoluto (as pendentes viram <c>cancelled</c>, não ficam pending
    /// para sempre).
    /// </summary>
    internal async Task DrainQueuedSteersAsync(ChatRun run)
    {
        List<ChatRunSteer> pending;
        try
        {
            pending = await db.ChatRunSteers
                .Where(s => s.RunId == run.Id && s.Status == "pending"
                    && s.Mode == "queue")
                .OrderBy(s => s.Timestamp)
                .ToListAsync(CancellationToken.None);
        }
        catch (Exception)
        {
            // Base antiga sem a tabela de steers — mesmo guard do PollSteerAsync.
            return;
        }
        if (pending.Count == 0)
        {
            return;
        }
        if (run.Status == ChatRunStatus.Stopped)
        {
            foreach (var s in pending)
            {
                s.Status = "cancelled";
            }
            await db.SaveChangesAsync(CancellationToken.None);
            return;
        }

        var chat = await db.Chats.Include(c => c.Messages)
            .FirstOrDefaultAsync(c => c.Id == run.ChatId, CancellationToken.None);
        if (chat is null)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var parentId = BranchService.ResolveLeaf(chat)?.Id;
        foreach (var steer in pending)
        {
            steer.Status = "promoted";
            var message = new ChatMessage
            {
                ChatId = chat.Id,
                Role = "user",
                Content = steer.Content,
                Position = chat.Messages.Count == 0
                    ? 0
                    : chat.Messages.Max(m => m.Position) + 1,
                Timestamp = now,
                ParentId = parentId,
            };
            chat.Messages.Add(message);
            parentId = message.Id;
            chat.LeafMessageId = message.Id;
        }
        chat.UpdatedAt = now;

        // O histórico reconstruído já inclui as mensagens queued persistidas
        // acima — a run filha é a resposta delas (ParentRunId liga a cadeia).
        var path = BranchService.WalkPath(chat);
        var visible = await boundaries.FilterAsync(chat.Id, path, CancellationToken.None);
        var history = visible.Select(m => new ChatCompletionMessage(
            m.Role, m.Content, m.ToolCallId, m.ToolCallsJson,
            FileIds: ParseFileIds(m.FilesJson))).ToList();
        var request = JsonSerializer.Deserialize<ChatCompletionRequest>(
            run.RequestJson, JsonOptions)
            ?? new ChatCompletionRequest(run.Model, history);
        var childRun = new ChatRun
        {
            ChatId = run.ChatId,
            UserId = run.UserId,
            Model = run.Model,
            RequestJson = JsonSerializer.Serialize(
                request with { Messages = history }, JsonOptions),
            ParentRunId = run.Id,
            MetaJson = JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["queueDrain"] = new { count = pending.Count },
            }, JsonOptions),
            CreatedAt = now,
        };
        await CopyAgentRunConstraintsAsync(
            run.Id, childRun.Id, CancellationToken.None);
        db.ChatRuns.Add(childRun);
        await db.SaveChangesAsync(CancellationToken.None);

        await runEvents.AppendAsync(run.Id, RunEventWriter.Types.Note, new
        {
            note = $"queue drain: {pending.Count} mensagem(ns) enfileirada(s) → run filha {childRun.Id}",
            childRunId = childRun.Id,
        }, CancellationToken.None);
        LogOrphanSteersPromoted(logger, run.Id, pending.Count, childRun.Id);
        using var scope = scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<ChatRunDispatcher>().Enqueue(childRun.Id);
    }

    /// <summary>
    /// As mensagens da run penduram em cadeia no leaf ativo: cada nova é
    /// filha da anterior, e a última vira o leaf (RF-001 — o caminho ativo
    /// avança com a resposta).
    /// </summary>
    private static void AppendRunMessages(
        ChatRun run, Chat chat, string content,
        IReadOnlyList<ChatCompletionMessage>? toolMessages, long now)
    {
        var nextPosition = chat.Messages.Count == 0
            ? 0
            : chat.Messages.Max(m => m.Position) + 1;
        var parentId = BranchService.ResolveLeaf(chat)?.Id;
        ChatMessage? lastAdded = null;
        foreach (var m in toolMessages ?? [])
        {
            var message = new ChatMessage
            {
                ChatId = chat.Id,
                Role = m.Role,
                Content = m.Content,
                Model = m.Role == RoleAssistant ? run.Model : null,
                ToolCallsJson = m.ToolCallsJson,
                ToolCallId = m.ToolCallId,
                Position = nextPosition++,
                Timestamp = now,
                ParentId = parentId,
            };
            chat.Messages.Add(message);
            lastAdded = message;
            parentId = lastAdded.Id;
        }
        if (content.Length > 0)
        {
            var message = new ChatMessage
            {
                ChatId = chat.Id,
                Role = RoleAssistant,
                Content = content,
                Model = run.Model,
                Position = nextPosition,
                Timestamp = now,
                ParentId = parentId,
            };
            chat.Messages.Add(message);
            lastAdded = message;
        }
        if (lastAdded is not null)
        {
            chat.LeafMessageId = lastAdded.Id;
        }
        chat.UpdatedAt = now;
    }

    /// <summary>Marca a run como failed antes de iniciar.</summary>
    private async Task FailAsync(ChatRun run, string error)
    {
        logger.LogWarning("Run {RunId} falhou antes de executar: {Error}", run.Id, error);
        var fromStatus = await db.ChatRuns.AsNoTracking()
            .Where(r => r.Id == run.Id)
            .Select(r => r.Status)
            .FirstOrDefaultAsync(CancellationToken.None) ?? run.Status;
        run.Status = ChatRunStatus.Failed;
        run.Error = error;
        run.CompletedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        // Mesmo guard do FinishAsync: falha pré-execução também era
        // invisível no chat (request inválido, budget, combo indisponível).
        var failChat = await db.Chats.Include(c => c.Messages)
            .FirstOrDefaultAsync(c => c.Id == run.ChatId, CancellationToken.None);
        if (failChat is not null)
        {
            AppendRunMessages(
                run, failChat, $"> ⚠️ {error}", null, run.CompletedAt.Value);
        }
        await db.SaveChangesAsync(CancellationToken.None);
        await runEvents.AppendRunStateAsync(
            run.Id, fromStatus, ChatRunStatus.Failed,
            RoleSystem, "executor_preflight_failure", CancellationToken.None);
        // Falha pré-execução também drena steers queue órfãos — sem isso a
        // mensagem enfileirada sumia com a run (mesmo guard do FinishAsync).
        await DrainQueuedSteersAsync(run);
        broadcaster.Publish(run.Id, $"data: {JsonSerializer.Serialize(new { error })}");
        broadcaster.Publish(run.Id, SseDoneLine);
        await runBus.PublishAsync(
            new AgentRunEvent(
                run.Id, run.ChatId, run.UserId, "run.failed",
                JsonSerializer.Serialize(new { error }, JsonOptions)),
            CancellationToken.None);
    }

    /// <summary>Publica o evento de término no barramento interno (RF-A1).</summary>
    private Task PublishRunFinishedAsync(ChatRun run) =>
        runBus.PublishAsync(
            new AgentRunEvent(
                run.Id, run.ChatId, run.UserId,
                run.Status switch
                {
                    ChatRunStatus.Completed => "run.completed",
                    ChatRunStatus.Stopped => "run.stopped",
                    _ => "run.failed",
                },
                JsonSerializer.Serialize(
                    new { status = run.Status, error = run.Error }, JsonOptions)),
            CancellationToken.None);

    /// <summary>Pós-processa cada tool result: publica, grava o evento
    /// de liquidação, alimenta hooks de ciclo de vida (PostToolUse), o
    /// stall watch, o burst do advisor e os checkpoints de mutação.</summary>
    /// <summary>Parâmetros do evento tool_result (S107).</summary>
    private sealed record ToolResultEvent(
        ChatRun Run, List<Tool> Tools, BuiltinToolContext BuiltinContext,
        RunStreamState State, ProviderToolCall Call, string Output,
        JsonElement? Result, bool Denied);

    /// <summary>
    /// Processa o evento de ferramenta resultado de forma assíncrona.
    /// </summary>
    private async Task OnToolResultAsync(ToolResultEvent e, CancellationToken t)
    {
        var (run, evtTools, builtinContext, state, call, output, result,
            denied) = e;
        // A decisão durável é da invocação recuperada, não de calls futuras
        // com o mesmo providerCallId. Todo outcome terminal consome o id,
        // inclusive auto-allow por regra/saved approval que não passa pelo ask.
        _resumedPreExecutionCallIds.Remove(call.Id);
        await PublishToolResultAsync(run, call, output, result, denied);
        // RF-001: tool_result é o fato que liquida a call na
        // retomada — gravação mandatória (SPEC run-recovery).
        object durablePayload = result is null
            ? new { callId = call.Id, output, denied }
            : new { callId = call.Id, output, result, denied };
        await runEvents.AppendAsync(run.Id,
            RunEventWriter.Types.ToolResult, durablePayload, t);
        lock (_recentTools)
        {
            _recentTools.Enqueue(
                $"{call.Name} → {Scrub(Truncate(output, 120)).ReplaceLineEndings(" ")}");
            while (_recentTools.Count > 8)
            {
                _recentTools.Dequeue();
            }
        }
        // PostToolUse (SPEC-20261031-lifecycle-hooks RF-004):
        // observação + feedback — o efeito já aconteceu; block/
        // additionalContext viram nota no próximo round.
        var postHook = await hooks.RunAsync("PostToolUse",
            builtinContext.WorkspacePath, run, call.Name,
            new { tool_input = call.ArgumentsJson,
                  tool_response = output }, t);
        var hookNotes = postHook.AdditionalContexts.ToList();
        if (postHook.Decision is HookDecision.Block)
        {
            hookNotes.Add(
                $"Feedback de hook ({postHook.DecidedBy}): "
                + (postHook.Reason ?? "bloqueado")
                + " — o efeito já ocorreu; ajuste o rumo.");
        }
        foreach (var note in hookNotes)
        {
            lock (_contextNotes)
            {
                _contextNotes.Enqueue(
                    new ChatCompletionMessage(RoleSystem, note));
            }
        }
        // RF-005 stall watch (agent-prompt-pack): mesma tool+args
        // com resultado idêntico K vezes seguidas → nudge.
        if (stallWatch.Record(run.Id, call.Name, call.ArgumentsJson,
                output, int.TryParse(cfg["AgentLoop:StallThreshold"], out var st) ? st : 4) is { } nudge)
        {
            lock (_contextNotes)
            {
                _contextNotes.Enqueue(
                    new ChatCompletionMessage(RoleSystem, nudge));
            }
        }
        // Burst de tools (RF-001): a cada 5 resultados uma
        // revisão — no máx. 1 por burst, cap/cooldown no kick.
        if (++_toolResultsSinceAdvise >= 5)
        {
            _toolResultsSinceAdvise = 0;
            await KickAdvisorAsync(run, "tool_burst", builtinContext, t);
        }
        if (!denied && ToolExecutor.FindTool(evtTools, call.Name) is { } tool
            && (ToolCallRiskClassifier.IsFileMutation(
                    tool, call.ArgumentsJson, builtinContext.WorkspacePath)
                || IsApplyPatch(call.Name)))
        {
            state.CheckpointTurn++;
            await PublishCheckpointAsync(
                run, builtinContext.WorkspacePath, state.CheckpointTurn, t);
        }
    }

    /// <summary>
    /// Reduz o conteúdo ao limite configurado, preservando o trecho mais relevante.
    /// </summary>
    internal static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}
