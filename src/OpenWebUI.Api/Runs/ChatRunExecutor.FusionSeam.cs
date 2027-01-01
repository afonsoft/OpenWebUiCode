using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Api.Completions;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Runs;

/// <summary>
/// SPEC-20261229-fusion-dynamic-routing RF-005 (fatia G2): avaliação de
/// routing dinâmico na seam tipada do tool loop. O pipeline é o único ponto
/// de mutação do request; este lado executa a leitura de estado, a
/// classificação, a avaliação do controlador determinístico, a persistência
/// do estado/telemetria e devolve a decisão a aplicar.
/// </summary>
public sealed partial class ChatRunExecutor
{
    /// <summary>Avalia a seam de routing para a run: null quando a run não é
    /// Fusion dinâmica, o modo efetivo é off, o estado está inconsistente ou
    /// a decisão é manter o leaf. A troca devolvida já está persistida no
    /// estado autoritativo e telemetrada — o pipeline aplica a mutação.</summary>
    private async Task<ChatPipeline.RoutingSeamDecision?> EvaluateFusionRoutingSeamAsync(
        ChatRun run, ChatPipeline.RoutingSeamContext context, CancellationToken ct)
    {
        var decision = await EvaluateFusionRoutingSeamCoreAsync(
            config, db, runEvents, run, context, ct);
        await MaybeEnqueueDelegationAdviceAsync(run, context, ct);
        return decision;
    }

    /// <summary>RF-007: recomendação de delegação — 3+ ações mecânicas/
    /// mutantes diretas e consecutivas do Leader (default configurável)
    /// injetam uma nota [fusion_router] no round seguinte, no máximo uma
    /// vez a cada 4 rounds. Consultivo: não delega automaticamente, não
    /// amplia permissões e não dispara em modo off/quality, sem sidekick
    /// disponível ou com o leaf ativo já rebaixado.</summary>
    private async Task MaybeEnqueueDelegationAdviceAsync(
        ChatRun run, ChatPipeline.RoutingSeamContext context, CancellationToken ct)
    {
        if (!FusionModelRef.IsFusion(run.Model)
            || !FusionModelRef.TryParseChain(run.Model, out var leaders, out var sidekicks)
            || sidekicks.Count == 0)
        {
            return;
        }
        var mode = ResolveRunRouterMode(run);
        if (mode is FusionRouterMode.Off or FusionRouterMode.Quality)
        {
            return;
        }
        var stateJson = await config.GetAsync<string>(
            $"r:{run.Id}:routing.active", null, ct);
        if (stateJson is not null
            && FusionRoutingStateStore.TryDeserialize(stateJson, out var st)
            && !string.Equals(st.Role, "leader", StringComparison.Ordinal))
        {
            return;
        }
        var lastRound = await config.GetAsync<int>(
            $"r:{run.Id}:fusion.advice.lastround", -4, ct);
        if (context.Round - lastRound < 4)
        {
            return;
        }

        var streak = await ComputeDirectMechanicalStreakAsync(db, run, ct);
        var advice = FusionRoutingController.EvaluateDelegationAdvice(
            BuildRoutingPlan(leaders, sidekicks), mode, streak,
            FusionRoutingDefaults.DelegationAdviceThreshold(cfg),
            context.Boundary, sidekickAvailable: true);
        if (advice is null)
        {
            return;
        }
        await config.SetAsync($"r:{run.Id}:fusion.advice.lastround",
            context.Round, CancellationToken.None);
        await runEvents.AppendAsync(run.Id, "routing_decision",
            new { status = "delegation_advice", streak, round = context.Round }, ct);
        lock (_contextNotes)
        {
            _contextNotes.Enqueue(new ChatCompletionMessage(RoleSystem,
                "[fusion_router] delegation advice: you executed " + streak
                + " consecutive mechanical/mutating actions directly. Consider "
                + "delegating mechanical or recurring verification work to a "
                + "persistent sidekick (persistent:true with a stable "
                + "sidekick_id) and keeping the leader for review and decisions."));
        }
    }

    /// <summary>Sequência mecânica direta da run a partir dos eventos
    /// duráveis — núcleo estático testável.</summary>
    internal static async Task<int> ComputeDirectMechanicalStreakAsync(
        AppDbContext db, ChatRun run, CancellationToken ct)
    {
        var rows = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id && e.Type == "tool_call")
            .OrderBy(e => e.Seq)
            .Select(e => new { e.Seq, e.PayloadJson })
            .ToListAsync(ct);
        var calls = new List<(long Seq, string Name)>();
        foreach (var row in rows)
        {
            try
            {
                using var doc = JsonDocument.Parse(row.PayloadJson);
                if (doc.RootElement.TryGetProperty("name", out var n)
                    && n.GetString() is { } name)
                {
                    calls.Add((row.Seq, name));
                }
            }
            catch (JsonException)
            {
                // Payload corrompido não contribui para a sequência.
            }
        }
        return FusionReviewGate.ComputeDirectMechanicalStreak(calls);
    }

    /// <summary>Núcleo estático e testável da seam — as dependências são
    /// explícitas para permitir teste focado sem montar o executor.</summary>
    internal static async Task<ChatPipeline.RoutingSeamDecision?> EvaluateFusionRoutingSeamCoreAsync(
        ConfigService config, AppDbContext db, RunEventWriter runEvents,
        ChatRun run, ChatPipeline.RoutingSeamContext context, CancellationToken ct)
    {
        if (!FusionModelRef.IsFusion(run.Model)
            || !FusionModelRef.TryParseChain(run.Model, out var leaders, out var sidekicks)
            || leaders.Count + sidekicks.Count < 2
            || !FusionRoutingDefaults.IsEnabled(configuration: null))
        {
            return null;
        }
        var mode = ResolveRunRouterMode(run);
        if (mode is FusionRouterMode.Off)
        {
            return null;
        }

        var stateJson = await config.GetAsync<string>(
            $"r:{run.Id}:routing.active", null, ct);
        if (stateJson is null
            || !FusionRoutingStateStore.TryDeserialize(stateJson, out var routingState))
        {
            // Sem estado inicializado (run pré-G1 ou chain manual): ausência
            // do plano significa comportamento estático legado — não roteia.
            return null;
        }
        var mirror = await config.GetAsync<string>(
            $"r:{run.Id}:fusion.active", null, ct);
        if (!FusionRoutingStateStore.IsConsistent(routingState, mirror,
                FusionModelRef.EffectiveChain(leaders, sidekicks)))
        {
            // Divergência espelho/estado ou fingerprint da chain — recovery
            // inconsistente: hold telemetrado, nunca escolha silenciosa.
            await AppendRoutingTelemetryAsync(runEvents, run, context, null,
                FusionRoutingAction.Hold, routingState.ActiveLeaf, null,
                [FusionRoutingReasonCodes.InconsistentRecovery], mode, ct);
            return null;
        }

        // Nunca trocar com aprovação pendente (RF-005) — a rodada que
        // depende do gate ainda não fechou.
        if (await HasPendingApprovalAsync(db, run, ct))
        {
            return null;
        }

        var (taskClass, risk, confidence) = ClassifyRunPrompt(run);
        var failures = routingState.FailureCounts.TryGetValue(
            routingState.ActiveLeaf, out var leafFailures) ? leafFailures : 0;
        // RF-007: evidência estrutural real dos eventos duráveis — trabalho
        // mutante de filho sem engajamento posterior do leader e relatório
        // incompleto alimentam a escalada de revisão (trigger turn_end).
        var (mutatingUnreviewed, reportIncomplete) =
            await ComputeReviewSignalsAsync(db, run, ct);
        var reviewEscalation = await config.GetAsync<bool>(
            $"r:{run.Id}:fusion.reviewpending", false, ct);
        var signals = new FusionRoutingSignals(
            taskClass, risk, FusionComplexity.Unknown, confidence,
            Struggle: failures > 0,
            ContextPressure: context.Boundary is FusionRoutingBoundaries.Compaction,
            CacheOpportunity: false,
            CacheAffinity: false,
            DelegationActive: false,
            ReportIncomplete: reportIncomplete,
            MutatingWorkUnreviewed: mutatingUnreviewed,
            BudgetUsedPct: null,
            RequiredCapabilities: new HashSet<string>(),
            CurrentLeaf: routingState.ActiveLeaf,
            CurrentLeafRole: routingState.Role,
            ProviderRound: context.Round,
            RoundsSinceLastSwitch: routingState.RoundsSinceLastSwitch,
            SideEffectFree: true,
            BoundarySafe: true);

        var trigger = context.Boundary is FusionRoutingBoundaries.Compaction
            ? FusionRoutingTriggers.OverflowCompaction
            : reviewEscalation
                ? FusionRoutingTriggers.TurnEnd
                : FusionRoutingTriggers.RoundBoundary;
        var plan = BuildRoutingPlan(leaders, sidekicks);
        // RF-005: candidatos com falha técnica registrada nesta run ficam
        // fora dos elegíveis — sem isso a escalada por struggle voltaria
        // para o leaf que acabou de falhar (oscilação A→B→A).
        var eligible = FusionModelRef.EffectiveChain(leaders, sidekicks)
            .Where(leaf => !routingState.FailureCounts.TryGetValue(leaf, out var n) || n == 0)
            .ToHashSet(StringComparer.Ordinal);
        // Histerese aproximada: rounds desde a última troca cobre o caso de
        // upgrade — trocas são raras e o erro é no sentido conservador.
        var decision = FusionRoutingController.Evaluate(
            plan, signals, mode, trigger, context.Boundary,
            eligibleModels: eligible, explicitOverride: false,
            roundsSinceLastUpgrade: routingState.RoundsSinceLastSwitch);

        // Tick da histerese acontece em toda rodada avaliada, independente
        // da decisão — rounds desde a última troca envelhecem sempre.
        var ticked = FusionRoutingStateStore.TickRound(routingState);

        if (decision is null
            || decision.Action is FusionRoutingAction.KeepCandidate)
        {
            await config.SetAsync($"r:{run.Id}:routing.active",
                FusionRoutingStateStore.Serialize(ticked), CancellationToken.None);
            return null;
        }

        if (decision.Action is FusionRoutingAction.SwitchCandidate
                or FusionRoutingAction.RequireLeaderReview
            && decision.NextCandidate is { Length: > 0 } nextLeaf
            && !string.Equals(nextLeaf, routingState.ActiveLeaf, StringComparison.Ordinal))
        {
            // RF-006: antes de trocar de leaf, valida que o journal de tool
            // calls/results atual pode ser carregado pelo novo leaf sem
            // perda semântica. Todos os providers deste backend serializam
            // pelo mesmo pipeline OpenAI-shaped, então o vetor real de
            // perda é capacidade: leaf com evidência positiva de ausência
            // de suporte a tools não pode herdar um journal com chamadas
            // ativas — hold telemetrado com capability_gap, nunca descarte
            // silencioso. Evidência inferida/desconhecida não bloqueia:
            // vetar o desconhecido paralisaria o roteador; o operador
            // fecha casos concretos via override models:execution-profiles.
            if (context.HasToolJournal
                && await HasPositiveNoToolsEvidenceAsync(config, nextLeaf, ct))
            {
                await config.SetAsync($"r:{run.Id}:routing.active",
                    FusionRoutingStateStore.Serialize(ticked), CancellationToken.None);
                await AppendRoutingTelemetryAsync(runEvents, run, context, decision,
                    FusionRoutingAction.Hold, routingState.ActiveLeaf, null,
                    [FusionRoutingReasonCodes.CapabilityGap], mode, ct);
                return null;
            }
            var chain = FusionModelRef.EffectiveChain(leaders, sidekicks);
            var declaredIdx = -1;
            for (var i = 0; i < chain.Count; i++)
            {
                if (string.Equals(chain[i], nextLeaf, StringComparison.Ordinal))
                {
                    declaredIdx = i;
                    break;
                }
            }
            var position = chain.Count > 0 && declaredIdx >= 0 ? declaredIdx : 0;
            var switched = FusionRoutingStateStore.Switch(
                ticked, nextLeaf,
                decision.NextCandidateRole ?? routingState.Role,
                declaredIdx >= 0 ? declaredIdx : routingState.DeclaredIndex,
                position,
                cooldownUntilRound: context.Round
                    + FusionRoutingController.SwitchCooldownRounds);
            var serialized = FusionRoutingStateStore.Serialize(switched);
            await config.SetAsync($"r:{run.Id}:routing.active",
                serialized, CancellationToken.None);
            // Espelho de compatibilidade — leitores antigos seguem o leaf.
            await config.SetAsync($"r:{run.Id}:fusion.active",
                nextLeaf, CancellationToken.None);
            await AppendRoutingTelemetryAsync(runEvents, run, context, decision,
                decision.Action, routingState.ActiveLeaf, nextLeaf,
                decision.ReasonCodes, mode, ct);
            return new ChatPipeline.RoutingSeamDecision(nextLeaf);
        }

        // Hold (cooldown, confiança baixa, evidência insuficiente): o estado
        // tickado persiste e a decisão é telemetrada — nunca troca.
        await config.SetAsync($"r:{run.Id}:routing.active",
            FusionRoutingStateStore.Serialize(ticked), CancellationToken.None);
        if (decision.Action is FusionRoutingAction.Hold
            && decision.ReasonCodes.Any(rc => rc
                is not (FusionRoutingReasonCodes.LowConfidence
                    or FusionRoutingReasonCodes.CooldownActive)))
        {
            // Holds rotineiros (nada a fazer nesta rodada) não viram evento —
            // a telemetria registra escalada com evidência bloqueada por
            // cooldown/confiança, não o equivalente a "keep" de cada round.
            await AppendRoutingTelemetryAsync(runEvents, run, context, decision,
                decision.Action, routingState.ActiveLeaf, null,
                decision.ReasonCodes, mode, ct);
        }
        return null;
    }

    /// <summary>Evidência positiva (catálogo/override/inferência com fatos,
    /// nunca provenance unknown) de que o leaf não suporta tool calls.</summary>
    private static async Task<bool> HasPositiveNoToolsEvidenceAsync(
        ConfigService config, string leaf, CancellationToken ct)
    {
        // Capacidade é em geral intrínseca ao modelo — resolve pelas
        // famílias conhecidas para aproveitar catálogo/overrides sem saber
        // a conexão exata do leaf. Evidência positiva de ausência em
        // qualquer família já veta; unknown nunca vira veto.
        var resolver = new ModelExecutionProfileResolver(config);
        foreach (var family in new[]
        {
            ProviderTypes.OpenAi, ProviderTypes.Ollama,
            ProviderTypes.Anthropic, ProviderTypes.Google,
        })
        {
            var profile = await resolver.ResolveAsync(family, leaf, reported: null, ct);
            // Evidência positiva exige camada que avaliou capacidades de
            // verdade: catálogo curado (lista exaustiva), override do
            // operador ou report do provider. Inferência nunca carrega
            // fato de tools — tratar como evidência vetaria todo modelo
            // desconhecido e paralisaria o roteador.
            if (!profile.SupportsTools
                && profile.CapabilitySource is "catalog" or "override" or "reported")
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Modo efetivo do roteador da run — params.fusionRouter do
    /// request original com fallback para o default da ref (mesmo padrão do
    /// delegate; o kill-switch é consultado na entrada da seam).</summary>
    private static FusionRouterMode ResolveRunRouterMode(ChatRun run)
    {
        string? explicitMode = null;
        try
        {
            using var doc = JsonDocument.Parse(run.RequestJson);
            if (doc.RootElement.TryGetProperty("params", out var prms)
                && prms.ValueKind == JsonValueKind.Object
                && prms.TryGetProperty("fusionRouter", out var fr)
                && fr.ValueKind == JsonValueKind.String)
            {
                explicitMode = fr.GetString();
            }
        }
        catch (JsonException)
        {
            // RequestJson malformado — cai no default da ref.
        }
        return FusionRoutingDefaults.ResolveEffectiveMode(
            explicitMode, run.Model, configuration: null);
    }

    /// <summary>Classificação determinística do primeiro prompt user da
    /// run — estável por definição, então rodadas seguintes reutilizam o
    /// mesmo resultado sem custo extra.</summary>
    private static (FusionTaskClass, FusionRiskClass, FusionConfidence) ClassifyRunPrompt(
        ChatRun run)
    {
        try
        {
            using var doc = JsonDocument.Parse(run.RequestJson);
            if (doc.RootElement.TryGetProperty("messages", out var msgs)
                && msgs.ValueKind == JsonValueKind.Array)
            {
                foreach (var msg in msgs.EnumerateArray())
                {
                    if (msg.TryGetProperty("role", out var role)
                        && role.GetString() is "user"
                        && msg.TryGetProperty("content", out var content)
                        && content.ValueKind == JsonValueKind.String)
                    {
                        return FusionSignalsClassifier.ClassifyDispatchPrompt(
                            content.GetString());
                    }
                }
            }
        }
        catch (JsonException)
        {
            // RequestJson malformado — classificação desconhecida (conservador).
        }
        return (FusionTaskClass.Unknown, FusionRiskClass.Medium, FusionConfidence.Low);
    }

    /// <summary>Aprovação pendente estrutural: algum gate aberto sem
    /// decisão registrada nos eventos duráveis da run.</summary>
    private static async Task<bool> HasPendingApprovalAsync(AppDbContext db, ChatRun run, CancellationToken ct)
    {
        var events = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id
                && (e.Type == RunEventWriter.Types.ApprovalGateOpened
                    || e.Type == PermissionPromptSuggestionService.ApprovalDecisionType
                    || e.Type == RunEventWriter.Types.ToolExecutionStarted
                    || e.Type == RunEventWriter.Types.ToolResult))
            .OrderBy(e => e.Seq)
            .ToListAsync(ct);
        return ApprovalGateRecovery.PendingGates(events).Count > 0;
    }

    /// <summary>Sequência role-aware de fallback técnico após dynamic
    /// switch (RF-005/G4): candidatos não esgotados do mesmo role do leaf
    /// atual primeiro, na ordem declarada, depois o outro role; trabalho
    /// high/critical nunca cai para sidekick. Posições são índices da
    /// chain efetiva (leaders → sidekicks). Para uma run sem switch o
    /// resultado coincide com a ordem linear — unificação sem regressão.</summary>
    internal static List<int> ComputeRoleAwareFallbackSequence(
        IReadOnlyList<string> leaders, IReadOnlyList<string> sidekicks,
        string currentLeaf, IReadOnlyDictionary<string, int> failureCounts,
        bool leadersOnly)
    {
        var chain = FusionModelRef.EffectiveChain(leaders, sidekicks);
        var sequence = new List<int>();

        bool Eligible(string leaf) =>
            !string.Equals(leaf, currentLeaf, StringComparison.Ordinal)
            && (!failureCounts.TryGetValue(leaf, out var n) || n == 0);

        void AddRole(IReadOnlyList<string> roleChain)
        {
            foreach (var leaf in roleChain)
            {
                if (!Eligible(leaf))
                {
                    continue;
                }
                for (var i = 0; i < chain.Count; i++)
                {
                    if (string.Equals(chain[i], leaf, StringComparison.Ordinal))
                    {
                        sequence.Add(i);
                        break;
                    }
                }
            }
        }

        var currentIsLeader = leaders.Contains(currentLeaf, StringComparer.Ordinal);
        if (leadersOnly)
        {
            // Trabalho high/critical/security/correctness: a sequência
            // nunca inclui downgrade para sidekick.
            AddRole(leaders);
            return sequence;
        }
        if (currentIsLeader)
        {
            AddRole(leaders);
            AddRole(sidekicks);
        }
        else
        {
            AddRole(sidekicks);
            AddRole(leaders);
        }
        return sequence;
    }

    /// <summary>Plano de candidatos da chain Fusion da run — leaders e
    /// sidekicks na ordem declarada, mesma política do dispatch (F2).</summary>
    private static ModelRoutingPlan BuildRoutingPlan(
        IReadOnlyList<string> leaders, IReadOnlyList<string> sidekicks)
    {
        var candidates = new List<RoutingCandidate>();
        var idx = 0;
        foreach (var leader in leaders)
        {
            candidates.Add(new RoutingCandidate(leader, "leader", idx++));
        }
        foreach (var sidekick in sidekicks)
        {
            candidates.Add(new RoutingCandidate(sidekick, "sidekick", idx++));
        }
        return new ModelRoutingPlan(
            ModelRoutingKind.Fusion,
            candidates,
            RoutingChildInheritance.SidekicksThenLeadersChain,
            HasStickyProbe: false,
            AdaptiveStickyThreshold: null,
            AdaptiveProbeIntervalSeconds: null,
            CostPolicy: "budget_tier_gate",
            QualityPolicy: "declared_order",
            MaxAttemptsPerCandidate: 1,
            MaxConsecutiveTimeoutsPerCandidate: 1,
            RequestTimeoutSeconds: null,
            StreamIdleTimeoutSeconds: null);
    }

    /// <summary>Telemetria estrutural da decisão — nunca inclui conteúdo
    /// de prompt, apenas vocabulário fechado do contrato.</summary>
    private static async Task AppendRoutingTelemetryAsync(
        RunEventWriter runEvents,
        ChatRun run, ChatPipeline.RoutingSeamContext context,
        FusionRoutingDecision? decision, FusionRoutingAction action,
        string candidate, string? nextCandidate, IReadOnlyList<string> reasonCodes,
        FusionRouterMode mode, CancellationToken ct)
    {
        await runEvents.AppendAsync(run.Id, RunEventWriter.Types.RoutingDecision,
            new
            {
                action = action.ToString(),
                trigger = decision?.Trigger
                    ?? (context.Boundary is FusionRoutingBoundaries.Compaction
                        ? FusionRoutingTriggers.OverflowCompaction
                        : FusionRoutingTriggers.RoundBoundary),
                boundary = context.Boundary,
                mode = mode.ToString(),
                source = nameof(FusionDecisionSource.Deterministic),
                confidence = decision?.Confidence.ToString(),
                reasonCodes,
                candidate,
                nextCandidate,
                candidateRole = decision?.CandidateRole,
                nextCandidateRole = decision?.NextCandidateRole,
                round = context.Round,
                cachePolicy = decision?.CachePolicy.ToString(),
                cooldownActive = decision?.CooldownActive ?? false,
            }, ct);
    }
}
