using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Controlador determinístico de roteamento dinâmico Fusion
/// (SPEC-20261229-fusion-dynamic-routing RF-001/RF-002/RF-003): combina
/// o <see cref="ModelRoutingPlan"/> tipado, sinais estruturais e o modo
/// efetivo do usuário em decisões auditáveis. Puro — sem provider, rede
/// ou banco; toda a matriz de política é testável em memória.
///
/// Princípios invariantes:
/// - nunca escolhe candidato fora de <c>plan.Candidates</c>;
/// - a ordem declarada pelo usuário é a ordenação de preferência dentro
///   de cada papel — o roteador não infere força/preço/especialidade;
/// - confiança <c>low</c> nunca causa downgrade/switch;
/// - vetos de segurança (fronteira, side effects, tier/permissão)
///   prevalecem sobre qualquer incentivo de economia;
/// - escalada high/critical/capability-gap pode furar cooldown, mas
///   nunca a exigência de fronteira segura.
/// </summary>
public static class FusionRoutingController
{
    /// <summary>Máximo de 1 switch não crítico a cada 2 rounds de provider (RF-002).</summary>
    public const int SwitchCooldownRounds = 2;

    /// <summary>Janela de histerese: nenhum downgrade nos 3 rounds seguintes a um upgrade (RF-002).</summary>
    public const int DowngradeHysteresisAfterUpgradeRounds = 3;

    /// <summary>
    /// Avalia a decisão de roteamento para um trigger/boundary. Retorna
    /// null quando o modo é <see cref="FusionRouterMode.Off"/> ou o plano
    /// não é Fusion/chain herdada — short-circuit antes de classificar
    /// (RF-003): o comportamento observável é o Fusion estático atual.
    /// </summary>
    /// <param name="plan">Plano tipado da run (fonte dos candidatos).</param>
    /// <param name="signals">Sinais estruturais do classificador leve.</param>
    /// <param name="mode">Modo efetivo já resolvido pela precedência.</param>
    /// <param name="trigger">Trigger canônico (vocabulário <see cref="FusionRoutingTriggers"/>).</param>
    /// <param name="boundary">Boundary canônica (<see cref="FusionRoutingBoundaries"/>).</param>
    /// <param name="eligibleModels">
    /// Candidatos compatíveis após filtro de capability/tier/permissão —
    /// o filtro acontece fora (fail-closed no resolver); null = todos os
    /// candidatos do plano são elegíveis.
    /// </param>
    /// <param name="explicitOverride">
    /// Dispatch com <c>model</c> explícito ou agent com modelo/papel
    /// resolvível — o roteador nunca sobrescreve: vira hold telemetrado
    /// com <c>explicit_model_override</c> (RF-004).
    /// </param>
    /// <param name="roundsSinceLastUpgrade">
    /// Rounds desde o último upgrade (leader-ward switch) nesta run —
    /// alimenta a histerese de downgrade. <c>int.MaxValue</c> quando
    /// nunca houve upgrade.
    /// </param>
    public static FusionRoutingDecision? Evaluate(
        ModelRoutingPlan plan,
        FusionRoutingSignals signals,
        FusionRouterMode mode,
        string trigger,
        string boundary,
        IReadOnlySet<string>? eligibleModels = null,
        bool explicitOverride = false,
        int roundsSinceLastUpgrade = int.MaxValue)
    {
        if (mode is FusionRouterMode.Off || plan.Candidates.Count == 0)
        {
            return null;
        }

        var eligible = EligibleCandidates(plan, eligibleModels);
        if (eligible.Count == 0)
        {
            return null;
        }

        return trigger switch
        {
            FusionRoutingTriggers.DelegateDispatch or FusionRoutingTriggers.ChildResume
                or FusionRoutingTriggers.ExplicitOverride =>
                EvaluateChildCandidate(plan, signals, mode, trigger, boundary, eligible,
                    explicitOverride || trigger is FusionRoutingTriggers.ExplicitOverride),
            FusionRoutingTriggers.TurnEnd =>
                EvaluateTurnEnd(plan, signals, mode, trigger, boundary, eligible),
            _ => EvaluateSwitch(plan, signals, mode, trigger, boundary, eligible, roundsSinceLastUpgrade),
        };
    }

    /// <summary>
    /// Recomendação advisory de delegação (RF-007): quando o Leader executa
    /// trabalho mecânico/mutante recorrente sem delegar, o sistema pode
    /// injetar nota <c>[fusion_router]</c> — nunca enforcement. Capado
    /// externamente a 1 nudge a cada 4 rounds.
    /// </summary>
    public static FusionRoutingDecision? EvaluateDelegationAdvice(
        ModelRoutingPlan plan,
        FusionRouterMode mode,
        int leaderMechanicalStreak,
        int adviceThreshold,
        string boundary,
        bool sidekickAvailable)
    {
        if (mode is FusionRouterMode.Off or FusionRouterMode.Quality
            || !sidekickAvailable
            || leaderMechanicalStreak < adviceThreshold)
        {
            return null;
        }

        // O nudge aponta o alvo da delegação recomendada — o sidekick do
        // plano, quando identificável; sem ele a recomendação é genérica.
        var sidekickTarget = plan.Candidates.FirstOrDefault(IsSidekick);
        return new FusionRoutingDecision(
            FusionRoutingAction.RecommendDelegation,
            FusionRoutingTriggers.RoundBoundary,
            boundary,
            mode,
            FusionDecisionSource.Deterministic,
            FusionConfidence.High,
            [FusionRoutingReasonCodes.LeaderMicromanagement, FusionRoutingReasonCodes.MechanicalTask],
            Candidate: null,
            NextCandidate: sidekickTarget?.ModelId,
            CandidateRole: null,
            NextCandidateRole: sidekickTarget is null ? null : "sidekick",
            Position: null,
            NextPosition: null,
            DeclaredIndex: null,
            NextDeclaredIndex: null,
            SideEffectFree: true,
            BoundarySafe: true,
            FusionCachePolicy.NotApplicable,
            CooldownActive: false);
    }

    // ------------------------------------------------------------------
    // RF-004 — seleção do candidato inicial de run filha delegada
    // ------------------------------------------------------------------

    private static FusionRoutingDecision EvaluateChildCandidate(
        ModelRoutingPlan plan,
        FusionRoutingSignals signals,
        FusionRouterMode mode,
        string trigger,
        string boundary,
        IReadOnlyList<RoutingCandidate> eligible,
        bool explicitOverride)
    {
        if (explicitOverride)
        {
            return Hold(trigger, boundary, mode, FusionConfidence.High,
                [FusionRoutingReasonCodes.ExplicitModelOverride],
                signals, FusionCachePolicy.NotApplicable, cooldownActive: false,
                current: signals.CurrentLeaf);
        }

        var leader = eligible.FirstOrDefault(IsLeader);
        var sidekick = eligible.FirstOrDefault(IsSidekick);

        // Precedência conservadora (RF-004): baixa confiança, unknown,
        // sinais contraditórios ou risco alto nunca iniciam em sidekick —
        // somente evidência positiva de trabalho bem delimitado/low-risk.
        var conservative = ConservativeReasons(signals);
        RoutingCandidate? chosen;
        List<string> reasons;

        if (conservative.Count > 0)
        {
            chosen = leader ?? eligible[0];
            reasons = conservative;
        }
        else if (IsSidekickSafeWork(signals, mode))
        {
            chosen = sidekick ?? leader ?? eligible[0];
            reasons = PositiveReasons(signals);
        }
        else
        {
            chosen = leader ?? eligible[0];
            reasons = PositiveReasons(signals);
            if (!reasons.Contains(FusionRoutingReasonCodes.AmbiguousRequirements))
            {
                reasons.Add(FusionRoutingReasonCodes.AmbiguousRequirements);
            }
        }

        var position = IndexOfCandidate(plan, chosen);
        return new FusionRoutingDecision(
            FusionRoutingAction.SelectChildCandidate,
            trigger,
            boundary,
            mode,
            FusionDecisionSource.Deterministic,
            signals.ClassificationConfidence,
            reasons,
            Candidate: null,
            NextCandidate: chosen.ModelId,
            CandidateRole: null,
            NextCandidateRole: chosen.Role,
            Position: null,
            NextPosition: position >= 0 ? position : null,
            DeclaredIndex: null,
            NextDeclaredIndex: position >= 0 ? position : null,
            signals.SideEffectFree,
            signals.BoundarySafe,
            FusionCachePolicy.NotApplicable,
            CooldownActive: false);
    }

    /// <summary>Razões conservadoras que forçam leader na delegação.</summary>
    private static List<string> ConservativeReasons(FusionRoutingSignals signals)
    {
        var reasons = new List<string>();
        if (signals.ClassificationConfidence is FusionConfidence.Low)
        {
            reasons.Add(FusionRoutingReasonCodes.LowConfidence);
        }
        if (signals.TaskClass is FusionTaskClass.Unknown)
        {
            reasons.Add(FusionRoutingReasonCodes.AmbiguousRequirements);
        }
        if (signals.RiskClass is FusionRiskClass.High or FusionRiskClass.Critical)
        {
            reasons.Add(signals.TaskClass is FusionTaskClass.SecuritySensitive
                ? FusionRoutingReasonCodes.SecuritySensitive
                : signals.TaskClass is FusionTaskClass.CorrectnessCritical
                    ? FusionRoutingReasonCodes.CorrectnessCritical
                    : FusionRoutingReasonCodes.HighComplexity);
        }
        if (signals.TaskClass is FusionTaskClass.SecuritySensitive)
        {
            AddOnce(reasons, FusionRoutingReasonCodes.SecuritySensitive);
        }
        if (signals.TaskClass is FusionTaskClass.CorrectnessCritical)
        {
            AddOnce(reasons, FusionRoutingReasonCodes.CorrectnessCritical);
        }
        if (signals.TaskClass is FusionTaskClass.DataAnalysis or FusionTaskClass.UserDialogue)
        {
            AddOnce(reasons, FusionRoutingReasonCodes.AmbiguousRequirements);
        }
        if (signals.TaskClass is FusionTaskClass.Debugging && signals.Struggle)
        {
            AddOnce(reasons, FusionRoutingReasonCodes.RepeatedToolFailure);
        }
        return reasons;
    }

    /// <summary>
    /// Evidência positiva de trabalho sidekick-safe (RF-004): verification/
    /// mechanical/exploration low-risk em qualquer modo; feature bem
    /// delimitada low/medium em balanced/economy; em quality só trabalho
    /// claramente mecânico/verificação com confiança não-baixa.
    /// </summary>
    private static bool IsSidekickSafeWork(FusionRoutingSignals signals, FusionRouterMode mode)
    {
        if (signals.ClassificationConfidence is FusionConfidence.Low)
        {
            return false;
        }
        if (signals.RiskClass is FusionRiskClass.High or FusionRiskClass.Critical)
        {
            return false;
        }

        var clearlyMechanical = signals.TaskClass is FusionTaskClass.Mechanical or FusionTaskClass.Verification;
        if (mode is FusionRouterMode.Quality)
        {
            return clearlyMechanical && signals.RiskClass is FusionRiskClass.Low;
        }

        if (clearlyMechanical || signals.TaskClass is FusionTaskClass.Exploration)
        {
            return signals.RiskClass is FusionRiskClass.Low;
        }

        // Feature implementation bem delimitada: complexity baixa/média,
        // risco low/medium e confiança ao menos medium — só balanced/economy.
        return signals.TaskClass is FusionTaskClass.FeatureImplementation
            && signals.Complexity is FusionComplexity.Low or FusionComplexity.Medium
            && signals.RiskClass is FusionRiskClass.Low or FusionRiskClass.Medium
            && signals.ClassificationConfidence is FusionConfidence.Medium or FusionConfidence.High;
    }

    private static List<string> PositiveReasons(FusionRoutingSignals signals)
    {
        var reasons = new List<string>();
        var taskReason = signals.TaskClass switch
        {
            FusionTaskClass.Mechanical => FusionRoutingReasonCodes.MechanicalTask,
            FusionTaskClass.Verification => FusionRoutingReasonCodes.VerificationTask,
            FusionTaskClass.Exploration => FusionRoutingReasonCodes.ExplorationTask,
            FusionTaskClass.FeatureImplementation => FusionRoutingReasonCodes.FeatureImplementation,
            FusionTaskClass.UiVerification => FusionRoutingReasonCodes.UiVerification,
            FusionTaskClass.DataAnalysis => FusionRoutingReasonCodes.DataAnalysis,
            FusionTaskClass.Debugging => FusionRoutingReasonCodes.RepeatedToolFailure,
            _ => FusionRoutingReasonCodes.AmbiguousRequirements,
        };
        reasons.Add(taskReason);
        reasons.Add(signals.Complexity is FusionComplexity.Low
            ? FusionRoutingReasonCodes.LowComplexity
            : signals.Complexity is FusionComplexity.High or FusionComplexity.Unknown
                ? FusionRoutingReasonCodes.HighComplexity
                : FusionRoutingReasonCodes.LowComplexity);
        return reasons;
    }

    // ------------------------------------------------------------------
    // RF-005 — switching mid-session em fronteira segura
    // ------------------------------------------------------------------

    private static FusionRoutingDecision EvaluateSwitch(
        ModelRoutingPlan plan,
        FusionRoutingSignals signals,
        FusionRouterMode mode,
        string trigger,
        string boundary,
        IReadOnlyList<RoutingCandidate> eligible,
        int roundsSinceLastUpgrade)
    {
        var current = ResolveCurrent(plan, signals);
        var currentIsLeader = current is not null && IsLeader(current);

        // Fronteira insegura: nenhuma troca — hold telemetrado, nunca switch.
        if (!signals.BoundarySafe)
        {
            return Hold(trigger, boundary, mode, signals.ClassificationConfidence,
                [FusionRoutingReasonCodes.CooldownActive],
                signals, FusionCachePolicy.NotApplicable, cooldownActive: true,
                current: current?.ModelId);
        }

        // 1. Escalada — precedência sobre economia (RF-002 regra 2).
        var escalation = EscalationReasons(signals, mode);
        if (trigger is FusionRoutingTriggers.CapabilityGap)
        {
            AddOnce(escalation, FusionRoutingReasonCodes.CapabilityGap);
        }
        if (escalation.Count > 0 && !currentIsLeader)
        {
            var target = eligible.FirstOrDefault(IsLeader);
            if (target is not null && target.ModelId != current?.ModelId)
            {
                var critical = escalation.Contains(FusionRoutingReasonCodes.SecuritySensitive)
                    || escalation.Contains(FusionRoutingReasonCodes.CorrectnessCritical)
                    || escalation.Contains(FusionRoutingReasonCodes.CapabilityGap)
                    || signals.RiskClass is FusionRiskClass.High or FusionRiskClass.Critical;
                var cooldownActive = IsCooldownActive(signals, critical);
                if (cooldownActive)
                {
                    return Hold(trigger, boundary, mode, signals.ClassificationConfidence,
                        [FusionRoutingReasonCodes.CooldownActive, .. escalation],
                        signals, FusionCachePolicy.NotApplicable, cooldownActive: true,
                        current: current?.ModelId);
                }
                return Switch(plan, signals, mode, trigger, boundary, current, target,
                    escalation, EscalationCachePolicy(mode));
            }
        }

        // 2. Downgrade — só evidência positiva, nunca confiança low.
        if (!currentIsLeader || current is null)
        {
            return KeepOrHold(plan, signals, mode, trigger, boundary, current);
        }

        var downgrade = DowngradeAllowed(signals, mode, boundary, roundsSinceLastUpgrade);
        if (downgrade.Allowed)
        {
            // Cache affinity (RF-001): manter o leaf atual quando já é
            // compatível e nenhum requisito de escalada existe.
            if (signals.CacheAffinity)
            {
                return KeepOrHold(plan, signals, mode, trigger, boundary, current,
                    FusionRoutingReasonCodes.CacheAffinity);
            }
            var target = eligible.FirstOrDefault(IsSidekick);
            if (target is not null)
            {
                // Downgrade nunca é escalada crítica — cooldown é a janela
                // pura de rounds desde a última troca.
                var cooldownActive = signals.RoundsSinceLastSwitch < SwitchCooldownRounds;
                if (cooldownActive)
                {
                    return Hold(trigger, boundary, mode, signals.ClassificationConfidence,
                        [FusionRoutingReasonCodes.CooldownActive],
                        signals, FusionCachePolicy.NotApplicable, cooldownActive: true,
                        current: current.ModelId);
                }
                return Switch(plan, signals, mode, trigger, boundary, current, target,
                    downgrade.Reasons, FusionCachePolicy.CompactionRequired);
            }
        }
        else if (downgrade.BlockedByHysteresis)
        {
            return Hold(trigger, boundary, mode, signals.ClassificationConfidence,
                [FusionRoutingReasonCodes.CooldownActive, .. downgrade.Reasons],
                signals, FusionCachePolicy.NotApplicable, cooldownActive: true,
                current: current.ModelId);
        }

        return KeepOrHold(plan, signals, mode, trigger, boundary, current);
    }

    /// <summary>Razões de escalada por modo — matrix RF-003.</summary>
    private static List<string> EscalationReasons(FusionRoutingSignals signals, FusionRouterMode mode)
    {
        var reasons = new List<string>();
        var highRisk = signals.RiskClass is FusionRiskClass.High or FusionRiskClass.Critical;
        var severe = highRisk
            || signals.TaskClass is FusionTaskClass.SecuritySensitive or FusionTaskClass.CorrectnessCritical;

        if (severe)
        {
            reasons.Add(signals.TaskClass is FusionTaskClass.SecuritySensitive
                ? FusionRoutingReasonCodes.SecuritySensitive
                : signals.TaskClass is FusionTaskClass.CorrectnessCritical
                    ? FusionRoutingReasonCodes.CorrectnessCritical
                    : FusionRoutingReasonCodes.HighComplexity);
        }
        if (signals.Struggle)
        {
            // quality: primeiro sinal; balanced: struggle repetido; economy:
            // só high/critical/gap/falha repetida — struggle entra como falha repetida.
            AddOnce(reasons, FusionRoutingReasonCodes.RepeatedTestFailure);
        }
        return mode switch
        {
            // quality: imediata ao primeiro sinal high/critical.
            FusionRouterMode.Quality => severe ? reasons : [],
            // balanced/economy: escalada em high/critical, capability gap ou
            // falha repetida; economy é ainda mais restrita (não escala por
            // struggle leve sem risco alto).
            FusionRouterMode.Balanced => severe || signals.Struggle ? reasons : [],
            FusionRouterMode.Economy => severe ? reasons : [],
            _ => [],
        };
    }

    private static FusionCachePolicy EscalationCachePolicy(FusionRouterMode mode) => mode switch
    {
        FusionRouterMode.Quality => FusionCachePolicy.RoundBoundaryAllowed,
        FusionRouterMode.Balanced => FusionCachePolicy.CompactionPreferred,
        _ => FusionCachePolicy.CompactionRequired,
    };

    /// <summary>
    /// Downgrade por modo (matriz RF-003): quality proíbe; balanced só
    /// low-risk mechanical/verification em compaction; economy low/medium
    /// mechanical/verification/exploration em compaction.
    /// </summary>
    private static (bool Allowed, bool BlockedByHysteresis, List<string> Reasons) DowngradeAllowed(
        FusionRoutingSignals signals, FusionRouterMode mode, string boundary, int roundsSinceLastUpgrade)
    {
        var reasons = PositiveReasons(signals);
        if (mode is not (FusionRouterMode.Balanced or FusionRouterMode.Economy))
        {
            return (false, false, reasons);
        }
        // Histerese: nenhum downgrade nos 3 rounds seguintes a um upgrade,
        // salvo veto crítico de budget/compatibilidade (não é o caso aqui).
        if (roundsSinceLastUpgrade < DowngradeHysteresisAfterUpgradeRounds)
        {
            return (false, true, reasons);
        }
        // Downgrade só em compaction, nunca em round boundary.
        if (boundary is not (FusionRoutingBoundaries.Compaction or FusionRoutingBoundaries.OverflowCompaction))
        {
            return (false, false, reasons);
        }
        if (signals.ClassificationConfidence is FusionConfidence.Low
            || signals.TaskClass is FusionTaskClass.Unknown
            || signals.Struggle)
        {
            return (false, false, reasons);
        }

        var positiveClass = signals.TaskClass is FusionTaskClass.Mechanical or FusionTaskClass.Verification
            || (mode is FusionRouterMode.Economy && signals.TaskClass is FusionTaskClass.Exploration);
        if (!positiveClass)
        {
            return (false, false, reasons);
        }

        var riskOk = mode is FusionRouterMode.Economy
            ? signals.RiskClass is FusionRiskClass.Low or FusionRiskClass.Medium
            : signals.RiskClass is FusionRiskClass.Low;
        return (riskOk, false, reasons);
    }

    private static bool IsCooldownActive(FusionRoutingSignals signals, bool criticalEscalation)
    {
        // Escalada crítica fura cooldown, mas nunca fronteira segura.
        if (criticalEscalation)
        {
            return false;
        }
        return signals.RoundsSinceLastSwitch < SwitchCooldownRounds;
    }

    // ------------------------------------------------------------------
    // RF-007 — turn-end guard de revisão do Leader
    // ------------------------------------------------------------------

    private static FusionRoutingDecision EvaluateTurnEnd(
        ModelRoutingPlan plan,
        FusionRoutingSignals signals,
        FusionRouterMode mode,
        string trigger,
        string boundary,
        IReadOnlyList<RoutingCandidate> eligible)
    {
        if (!signals.MutatingWorkUnreviewed)
        {
            var current = ResolveCurrent(plan, signals);
            return new FusionRoutingDecision(
                FusionRoutingAction.KeepCandidate,
                trigger, boundary, mode,
                FusionDecisionSource.Deterministic,
                signals.ClassificationConfidence,
                [],
                current?.ModelId, null, current?.Role, null,
                PositionOf(plan, current), null, PositionOf(plan, current), null,
                signals.SideEffectFree, signals.BoundarySafe,
                FusionCachePolicy.NotApplicable, CooldownActive: false);
        }

        var reasons = new List<string> { FusionRoutingReasonCodes.UnreviewedMutatingWork };
        if (signals.ReportIncomplete)
        {
            reasons.Add(FusionRoutingReasonCodes.ReportIncomplete);
        }

        // Se o leaf ativo está rebaixado para sidekick, a revisão exige
        // retorno a leader compatível — prosa de sidekick não satisfaz o gate.
        var current2 = ResolveCurrent(plan, signals);
        string? next = null;
        string? nextRole = null;
        int? nextPos = null;
        if (current2 is not null && !IsLeader(current2))
        {
            var leader = eligible.FirstOrDefault(IsLeader);
            if (leader is not null)
            {
                next = leader.ModelId;
                nextRole = leader.Role;
                nextPos = IndexOfCandidate(plan, leader);
            }
        }

        return new FusionRoutingDecision(
            FusionRoutingAction.RequireLeaderReview,
            trigger, boundary, mode,
            FusionDecisionSource.Deterministic,
            FusionConfidence.High,
            reasons,
            current2?.ModelId, next, current2?.Role, nextRole,
            PositionOf(plan, current2), nextPos, PositionOf(plan, current2), nextPos,
            signals.SideEffectFree, signals.BoundarySafe,
            FusionCachePolicy.NotApplicable, CooldownActive: false);
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static FusionRoutingDecision KeepOrHold(
        ModelRoutingPlan plan,
        FusionRoutingSignals signals,
        FusionRouterMode mode,
        string trigger,
        string boundary,
        RoutingCandidate? current,
        string? extraReason = null)
    {
        var reasons = extraReason is null ? new List<string>() : new List<string> { extraReason };
        var lowConfidence = signals.ClassificationConfidence is FusionConfidence.Low;
        if (lowConfidence)
        {
            AddOnce(reasons, FusionRoutingReasonCodes.LowConfidence);
        }
        return new FusionRoutingDecision(
            lowConfidence ? FusionRoutingAction.Hold : FusionRoutingAction.KeepCandidate,
            trigger, boundary, mode,
            FusionDecisionSource.Deterministic,
            signals.ClassificationConfidence,
            reasons,
            current?.ModelId, null, current?.Role, null,
            PositionOf(plan, current), null, PositionOf(plan, current), null,
            signals.SideEffectFree, signals.BoundarySafe,
            FusionCachePolicy.NotApplicable, CooldownActive: false);
    }

    private static FusionRoutingDecision Hold(
        string trigger,
        string boundary,
        FusionRouterMode mode,
        FusionConfidence confidence,
        IReadOnlyList<string> reasons,
        FusionRoutingSignals signals,
        FusionCachePolicy cachePolicy,
        bool cooldownActive,
        string? current)
    {
        return new FusionRoutingDecision(
            FusionRoutingAction.Hold,
            trigger, boundary, mode,
            FusionDecisionSource.Deterministic,
            confidence,
            reasons,
            current, null, null, null,
            null, null, null, null,
            signals.SideEffectFree, signals.BoundarySafe,
            cachePolicy, cooldownActive);
    }

    private static FusionRoutingDecision Switch(
        ModelRoutingPlan plan,
        FusionRoutingSignals signals,
        FusionRouterMode mode,
        string trigger,
        string boundary,
        RoutingCandidate? current,
        RoutingCandidate target,
        IReadOnlyList<string> reasons,
        FusionCachePolicy cachePolicy)
    {
        var position = IndexOfCandidate(plan, target);
        return new FusionRoutingDecision(
            FusionRoutingAction.SwitchCandidate,
            trigger, boundary, mode,
            FusionDecisionSource.Deterministic,
            signals.ClassificationConfidence,
            reasons,
            current?.ModelId, target.ModelId, current?.Role, target.Role,
            PositionOf(plan, current), position >= 0 ? position : null,
            PositionOf(plan, current), position >= 0 ? position : null,
            signals.SideEffectFree, signals.BoundarySafe,
            cachePolicy, CooldownActive: false);
    }

    private static RoutingCandidate? ResolveCurrent(ModelRoutingPlan plan, FusionRoutingSignals signals)
    {
        if (signals.CurrentLeaf is null)
        {
            return plan.Candidates.Count > 0 ? plan.Candidates[0] : null;
        }
        return plan.Candidates.FirstOrDefault(c => string.Equals(c.ModelId, signals.CurrentLeaf, StringComparison.Ordinal));
    }

    private static int? PositionOf(ModelRoutingPlan plan, RoutingCandidate? candidate)
    {
        if (candidate is null)
        {
            return null;
        }
        var index = IndexOfCandidate(plan, candidate);
        return index >= 0 ? index : null;
    }

    private static int IndexOfCandidate(ModelRoutingPlan plan, RoutingCandidate candidate)
    {
        for (var i = 0; i < plan.Candidates.Count; i++)
        {
            if (ReferenceEquals(plan.Candidates[i], candidate)
                || string.Equals(plan.Candidates[i].ModelId, candidate.ModelId, StringComparison.Ordinal))
            {
                return i;
            }
        }
        return -1;
    }

    private static IReadOnlyList<RoutingCandidate> EligibleCandidates(
        ModelRoutingPlan plan, IReadOnlySet<string>? eligibleModels)
    {
        // O veto de capability/tier/permissão é fail-closed e acontece fora;
        // aqui a decisão nunca escolhe candidato fora do plano (RF-001).
        if (eligibleModels is null)
        {
            return plan.Candidates;
        }
        return [.. plan.Candidates.Where(c => eligibleModels.Contains(c.ModelId))];
    }

    private static bool IsLeader(RoutingCandidate candidate) =>
        string.Equals(candidate.Role, "leader", StringComparison.OrdinalIgnoreCase);

    private static bool IsSidekick(RoutingCandidate candidate) =>
        string.Equals(candidate.Role, "sidekick", StringComparison.OrdinalIgnoreCase);

    private static void AddOnce(List<string> reasons, string reason)
    {
        if (!reasons.Contains(reason))
        {
            reasons.Add(reason);
        }
    }
}
