using NUnit.Framework;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Testes puros do controlador determinístico de roteamento Fusion
/// (SPEC-20261229 RF-001/RF-002/RF-003) — matriz de modos, vetos,
/// cooldown/histerese, precedência conservadora e seleção de candidato
/// filho, sem provider nem banco.
/// </summary>
[TestFixture]
public class FusionDynamicRoutingTests
{
    private static readonly ModelRoutingPlan FusionPlan = new(
        ModelRoutingKind.Fusion,
        [
            new RoutingCandidate("leader-model", "leader", 0),
            new RoutingCandidate("leader-2", "leader", 1),
            new RoutingCandidate("sidekick-model", "sidekick", 2),
            new RoutingCandidate("sidekick-2", "sidekick", 3),
        ],
        RoutingChildInheritance.SidekicksThenLeadersChain,
        HasStickyProbe: false,
        AdaptiveStickyThreshold: null,
        AdaptiveProbeIntervalSeconds: null,
        CostPolicy: "standard",
        QualityPolicy: "standard",
        MaxAttemptsPerCandidate: 2,
        MaxConsecutiveTimeoutsPerCandidate: 2,
        RequestTimeoutSeconds: null,
        StreamIdleTimeoutSeconds: null);

    private static FusionRoutingSignals Signals(
        FusionTaskClass taskClass = FusionTaskClass.Mechanical,
        FusionRiskClass risk = FusionRiskClass.Low,
        FusionComplexity complexity = FusionComplexity.Low,
        FusionConfidence confidence = FusionConfidence.High,
        bool struggle = false,
        string? currentLeaf = null,
        string? currentLeafRole = null,
        int roundsSinceLastSwitch = 99,
        bool boundarySafe = true,
        bool cacheAffinity = false,
        bool mutatingUnreviewed = false,
        bool reportIncomplete = false) =>
        new(
            taskClass, risk, complexity, confidence,
            Struggle: struggle,
            ContextPressure: false,
            CacheOpportunity: false,
            CacheAffinity: cacheAffinity,
            DelegationActive: false,
            ReportIncomplete: reportIncomplete,
            MutatingWorkUnreviewed: mutatingUnreviewed,
            BudgetUsedPct: null,
            RequiredCapabilities: new HashSet<string>(),
            CurrentLeaf: currentLeaf,
            CurrentLeafRole: currentLeafRole,
            ProviderRound: 5,
            RoundsSinceLastSwitch: roundsSinceLastSwitch,
            SideEffectFree: true,
            BoundarySafe: boundarySafe);

    // ---------------------------------------------------------------
    // RF-003 — kill-switch / modo off
    // ---------------------------------------------------------------

    [Test]
    public void Off_ShortCircuits_ReturnsNull()
    {
        var decision = FusionRoutingController.Evaluate(
            FusionPlan, Signals(), FusionRouterMode.Off,
            FusionRoutingTriggers.RoundBoundary, FusionRoutingBoundaries.RoundBoundary);
        Assert.That(decision, Is.Null);
    }

    [Test]
    public void EmptyPlan_ReturnsNull()
    {
        var empty = FusionPlan with { Candidates = [] };
        var decision = FusionRoutingController.Evaluate(
            empty, Signals(), FusionRouterMode.Balanced,
            FusionRoutingTriggers.RoundBoundary, FusionRoutingBoundaries.RoundBoundary);
        Assert.That(decision, Is.Null);
    }

    // ---------------------------------------------------------------
    // RF-004 — seleção de candidato filho (delegate_dispatch)
    // ---------------------------------------------------------------

    [Test]
    public void Delegate_LowRiskMechanical_PicksFirstSidekick()
    {
        var decision = FusionRoutingController.Evaluate(
            FusionPlan, Signals(taskClass: FusionTaskClass.Mechanical, risk: FusionRiskClass.Low),
            FusionRouterMode.Balanced,
            FusionRoutingTriggers.DelegateDispatch, FusionRoutingBoundaries.Dispatch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision, Is.Not.Null);
            Assert.That(decision!.Action, Is.EqualTo(FusionRoutingAction.SelectChildCandidate));
            Assert.That(decision.NextCandidate, Is.EqualTo("sidekick-model"));
            Assert.That(decision.NextCandidateRole, Is.EqualTo("sidekick"));
            Assert.That(decision.ReasonCodes, Does.Contain(FusionRoutingReasonCodes.MechanicalTask));
        }
    }

    [Test]
    public void Delegate_UnknownOrLowConfidence_PicksLeaderConservatively()
    {
        var lowConfidence = FusionRoutingController.Evaluate(
            FusionPlan, Signals(taskClass: FusionTaskClass.Unknown, confidence: FusionConfidence.Low),
            FusionRouterMode.Economy,
            FusionRoutingTriggers.DelegateDispatch, FusionRoutingBoundaries.Dispatch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lowConfidence!.NextCandidate, Is.EqualTo("leader-model"));
            Assert.That(lowConfidence.ReasonCodes, Does.Contain(FusionRoutingReasonCodes.LowConfidence));
        }
    }

    [Test]
    public void Delegate_HighRisk_PicksLeaderEvenInEconomy()
    {
        var decision = FusionRoutingController.Evaluate(
            FusionPlan, Signals(taskClass: FusionTaskClass.FeatureImplementation, risk: FusionRiskClass.High),
            FusionRouterMode.Economy,
            FusionRoutingTriggers.DelegateDispatch, FusionRoutingBoundaries.Dispatch);

        Assert.That(decision!.NextCandidate, Is.EqualTo("leader-model"));
    }

    [Test]
    public void Delegate_SecuritySensitive_PicksLeaderWithSecurityReason()
    {
        var decision = FusionRoutingController.Evaluate(
            FusionPlan, Signals(taskClass: FusionTaskClass.SecuritySensitive, risk: FusionRiskClass.Medium),
            FusionRouterMode.Economy,
            FusionRoutingTriggers.DelegateDispatch, FusionRoutingBoundaries.Dispatch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision!.NextCandidate, Is.EqualTo("leader-model"));
            Assert.That(decision.ReasonCodes, Does.Contain(FusionRoutingReasonCodes.SecuritySensitive));
        }
    }

    [Test]
    public void Delegate_ExplicitOverride_HoldsWithOverrideReason()
    {
        var decision = FusionRoutingController.Evaluate(
            FusionPlan, Signals(), FusionRouterMode.Balanced,
            FusionRoutingTriggers.ExplicitOverride, FusionRoutingBoundaries.Dispatch,
            explicitOverride: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision!.Action, Is.EqualTo(FusionRoutingAction.Hold));
            Assert.That(decision.ReasonCodes, Does.Contain(FusionRoutingReasonCodes.ExplicitModelOverride));
        }
    }

    [Test]
    public void Delegate_WellDelimitedFeature_PicksSidekickInBalanced_NotInQuality()
    {
        var signals = Signals(
            taskClass: FusionTaskClass.FeatureImplementation,
            risk: FusionRiskClass.Medium, complexity: FusionComplexity.Medium,
            confidence: FusionConfidence.Medium);

        var balanced = FusionRoutingController.Evaluate(
            FusionPlan, signals, FusionRouterMode.Balanced,
            FusionRoutingTriggers.DelegateDispatch, FusionRoutingBoundaries.Dispatch);
        var quality = FusionRoutingController.Evaluate(
            FusionPlan, signals, FusionRouterMode.Quality,
            FusionRoutingTriggers.DelegateDispatch, FusionRoutingBoundaries.Dispatch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(balanced!.NextCandidate, Is.EqualTo("sidekick-model"));
            Assert.That(quality!.NextCandidate, Is.EqualTo("leader-model"));
        }
    }

    [Test]
    public void Delegate_ExplorationLowRisk_PicksSidekickExceptInQuality()
    {
        var signals = Signals(taskClass: FusionTaskClass.Exploration, risk: FusionRiskClass.Low);
        var economy = FusionRoutingController.Evaluate(
            FusionPlan, signals, FusionRouterMode.Economy,
            FusionRoutingTriggers.DelegateDispatch, FusionRoutingBoundaries.Dispatch);
        var quality = FusionRoutingController.Evaluate(
            FusionPlan, signals, FusionRouterMode.Quality,
            FusionRoutingTriggers.DelegateDispatch, FusionRoutingBoundaries.Dispatch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(economy!.NextCandidate, Is.EqualTo("sidekick-model"));
            Assert.That(quality!.NextCandidate, Is.EqualTo("leader-model"));
        }
    }

    [Test]
    public void Delegate_EligibilityFilter_RespectsVetoedCandidates()
    {
        // Sidekick primário vetado por capability — cai no segundo sidekick.
        var eligible = new HashSet<string> { "leader-model", "sidekick-2" };
        var decision = FusionRoutingController.Evaluate(
            FusionPlan, Signals(taskClass: FusionTaskClass.Verification, risk: FusionRiskClass.Low),
            FusionRouterMode.Balanced,
            FusionRoutingTriggers.DelegateDispatch, FusionRoutingBoundaries.Dispatch,
            eligibleModels: eligible);

        Assert.That(decision!.NextCandidate, Is.EqualTo("sidekick-2"));
    }

    [Test]
    public void Delegate_NoLeaderEligible_FallsBackToFirstEligible()
    {
        var eligible = new HashSet<string> { "sidekick-model" };
        var decision = FusionRoutingController.Evaluate(
            FusionPlan, Signals(taskClass: FusionTaskClass.SecuritySensitive, risk: FusionRiskClass.High),
            FusionRouterMode.Balanced,
            FusionRoutingTriggers.DelegateDispatch, FusionRoutingBoundaries.Dispatch,
            eligibleModels: eligible);

        Assert.That(decision!.NextCandidate, Is.EqualTo("sidekick-model"));
    }

    // ---------------------------------------------------------------
    // RF-005 — switching mid-session
    // ---------------------------------------------------------------

    [Test]
    public void Switch_UnsafeBoundary_AlwaysHolds()
    {
        var decision = FusionRoutingController.Evaluate(
            FusionPlan,
            Signals(risk: FusionRiskClass.Critical, currentLeaf: "sidekick-model",
                currentLeafRole: "sidekick", boundarySafe: false),
            FusionRouterMode.Quality,
            FusionRoutingTriggers.RoundBoundary, FusionRoutingBoundaries.RoundBoundary);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision!.Action, Is.EqualTo(FusionRoutingAction.Hold));
            Assert.That(decision.BoundarySafe, Is.False);
        }
    }

    [Test]
    public void Switch_CriticalRiskInQuality_EscalatesToLeaderAtRoundBoundary()
    {
        var decision = FusionRoutingController.Evaluate(
            FusionPlan,
            Signals(taskClass: FusionTaskClass.FeatureImplementation, risk: FusionRiskClass.Critical,
                currentLeaf: "sidekick-model", currentLeafRole: "sidekick"),
            FusionRouterMode.Quality,
            FusionRoutingTriggers.RoundBoundary, FusionRoutingBoundaries.RoundBoundary);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision!.Action, Is.EqualTo(FusionRoutingAction.SwitchCandidate));
            Assert.That(decision.NextCandidate, Is.EqualTo("leader-model"));
            Assert.That(decision.Candidate, Is.EqualTo("sidekick-model"));
            Assert.That(decision.CachePolicy, Is.EqualTo(FusionCachePolicy.RoundBoundaryAllowed));
        }
    }

    [Test]
    public void Switch_CapabilityGapTrigger_EscalatesEvenInEconomy()
    {
        var decision = FusionRoutingController.Evaluate(
            FusionPlan,
            Signals(currentLeaf: "sidekick-model", currentLeafRole: "sidekick"),
            FusionRouterMode.Economy,
            FusionRoutingTriggers.CapabilityGap, FusionRoutingBoundaries.RoundBoundary);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision!.Action, Is.EqualTo(FusionRoutingAction.SwitchCandidate));
            Assert.That(decision.NextCandidate, Is.EqualTo("leader-model"));
            Assert.That(decision.ReasonCodes, Does.Contain(FusionRoutingReasonCodes.CapabilityGap));
        }
    }

    [Test]
    public void Switch_CriticalEscalation_BreaksCooldown()
    {
        var decision = FusionRoutingController.Evaluate(
            FusionPlan,
            Signals(risk: FusionRiskClass.Critical, currentLeaf: "sidekick-model",
                currentLeafRole: "sidekick", roundsSinceLastSwitch: 0),
            FusionRouterMode.Balanced,
            FusionRoutingTriggers.RoundBoundary, FusionRoutingBoundaries.RoundBoundary);

        Assert.That(decision!.Action, Is.EqualTo(FusionRoutingAction.SwitchCandidate));
    }

    [Test]
    public void Switch_AlreadyLeader_NeverEscalatesFurther()
    {
        var decision = FusionRoutingController.Evaluate(
            FusionPlan,
            Signals(risk: FusionRiskClass.Critical, currentLeaf: "leader-model", currentLeafRole: "leader"),
            FusionRouterMode.Quality,
            FusionRoutingTriggers.RoundBoundary, FusionRoutingBoundaries.RoundBoundary);

        Assert.That(decision!.Action, Is.Not.EqualTo(FusionRoutingAction.SwitchCandidate));
    }

    [Test]
    public void Downgrade_LowRiskMechanical_InCompaction_BalancedAllows()
    {
        var decision = FusionRoutingController.Evaluate(
            FusionPlan,
            Signals(taskClass: FusionTaskClass.Mechanical, risk: FusionRiskClass.Low,
                currentLeaf: "leader-model", currentLeafRole: "leader"),
            FusionRouterMode.Balanced,
            FusionRoutingTriggers.CompactionApplied, FusionRoutingBoundaries.Compaction);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision!.Action, Is.EqualTo(FusionRoutingAction.SwitchCandidate));
            Assert.That(decision.NextCandidate, Is.EqualTo("sidekick-model"));
            Assert.That(decision.CachePolicy, Is.EqualTo(FusionCachePolicy.CompactionRequired));
        }
    }

    [Test]
    public void Downgrade_AtRoundBoundary_NeverHappens()
    {
        var decision = FusionRoutingController.Evaluate(
            FusionPlan,
            Signals(taskClass: FusionTaskClass.Mechanical, risk: FusionRiskClass.Low,
                currentLeaf: "leader-model", currentLeafRole: "leader"),
            FusionRouterMode.Economy,
            FusionRoutingTriggers.RoundBoundary, FusionRoutingBoundaries.RoundBoundary);

        Assert.That(decision!.Action, Is.Not.EqualTo(FusionRoutingAction.SwitchCandidate));
    }

    [Test]
    public void Downgrade_InQualityMode_Prohibited()
    {
        var decision = FusionRoutingController.Evaluate(
            FusionPlan,
            Signals(taskClass: FusionTaskClass.Mechanical, risk: FusionRiskClass.Low,
                currentLeaf: "leader-model", currentLeafRole: "leader"),
            FusionRouterMode.Quality,
            FusionRoutingTriggers.CompactionApplied, FusionRoutingBoundaries.Compaction);

        Assert.That(decision!.Action, Is.Not.EqualTo(FusionRoutingAction.SwitchCandidate));
    }

    [Test]
    public void Downgrade_LowConfidence_NeverSwitches()
    {
        var decision = FusionRoutingController.Evaluate(
            FusionPlan,
            Signals(taskClass: FusionTaskClass.Mechanical, risk: FusionRiskClass.Low,
                confidence: FusionConfidence.Low,
                currentLeaf: "leader-model", currentLeafRole: "leader"),
            FusionRouterMode.Economy,
            FusionRoutingTriggers.CompactionApplied, FusionRoutingBoundaries.Compaction);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision!.Action, Is.EqualTo(FusionRoutingAction.Hold));
            Assert.That(decision.ReasonCodes, Does.Contain(FusionRoutingReasonCodes.LowConfidence));
        }
    }

    [Test]
    public void Downgrade_WithinHysteresisAfterUpgrade_Holds()
    {
        var decision = FusionRoutingController.Evaluate(
            FusionPlan,
            Signals(taskClass: FusionTaskClass.Mechanical, risk: FusionRiskClass.Low,
                currentLeaf: "leader-model", currentLeafRole: "leader"),
            FusionRouterMode.Economy,
            FusionRoutingTriggers.CompactionApplied, FusionRoutingBoundaries.Compaction,
            roundsSinceLastUpgrade: 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision!.Action, Is.EqualTo(FusionRoutingAction.Hold));
            Assert.That(decision.ReasonCodes, Does.Contain(FusionRoutingReasonCodes.CooldownActive));
        }
    }

    [Test]
    public void Downgrade_WithinSwitchCooldown_Holds()
    {
        var decision = FusionRoutingController.Evaluate(
            FusionPlan,
            Signals(taskClass: FusionTaskClass.Mechanical, risk: FusionRiskClass.Low,
                currentLeaf: "leader-model", currentLeafRole: "leader",
                roundsSinceLastSwitch: 1),
            FusionRouterMode.Balanced,
            FusionRoutingTriggers.CompactionApplied, FusionRoutingBoundaries.Compaction);

        Assert.That(decision!.Action, Is.EqualTo(FusionRoutingAction.Hold));
    }

    [Test]
    public void Downgrade_CacheAffinity_KeepsCurrentLeaf()
    {
        var decision = FusionRoutingController.Evaluate(
            FusionPlan,
            Signals(taskClass: FusionTaskClass.Mechanical, risk: FusionRiskClass.Low,
                currentLeaf: "leader-model", currentLeafRole: "leader", cacheAffinity: true),
            FusionRouterMode.Balanced,
            FusionRoutingTriggers.CompactionApplied, FusionRoutingBoundaries.Compaction);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision!.Action, Is.EqualTo(FusionRoutingAction.KeepCandidate));
            Assert.That(decision.ReasonCodes, Does.Contain(FusionRoutingReasonCodes.CacheAffinity));
        }
    }

    [Test]
    public void Downgrade_Struggle_NeverDowngrades()
    {
        var decision = FusionRoutingController.Evaluate(
            FusionPlan,
            Signals(taskClass: FusionTaskClass.Mechanical, risk: FusionRiskClass.Low, struggle: true,
                currentLeaf: "leader-model", currentLeafRole: "leader"),
            FusionRouterMode.Economy,
            FusionRoutingTriggers.CompactionApplied, FusionRoutingBoundaries.Compaction);

        Assert.That(decision!.Action, Is.Not.EqualTo(FusionRoutingAction.SwitchCandidate));
    }

    [Test]
    public void Switch_PositionsTrackDeclaredIndex()
    {
        var decision = FusionRoutingController.Evaluate(
            FusionPlan,
            Signals(risk: FusionRiskClass.Critical, currentLeaf: "sidekick-model", currentLeafRole: "sidekick"),
            FusionRouterMode.Quality,
            FusionRoutingTriggers.RoundBoundary, FusionRoutingBoundaries.RoundBoundary);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision!.NextPosition, Is.EqualTo(0));
            Assert.That(decision.Position, Is.EqualTo(2));
        }
    }

    // ---------------------------------------------------------------
    // RF-007 — turn-end guard de revisão
    // ---------------------------------------------------------------

    [Test]
    public void TurnEnd_MutatingUnreviewed_RequiresLeaderReview()
    {
        var decision = FusionRoutingController.Evaluate(
            FusionPlan,
            Signals(currentLeaf: "leader-model", currentLeafRole: "leader", mutatingUnreviewed: true),
            FusionRouterMode.Balanced,
            FusionRoutingTriggers.TurnEnd, FusionRoutingBoundaries.TurnEnd);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision!.Action, Is.EqualTo(FusionRoutingAction.RequireLeaderReview));
            Assert.That(decision.ReasonCodes, Does.Contain(FusionRoutingReasonCodes.UnreviewedMutatingWork));
        }
    }

    [Test]
    public void TurnEnd_SidekickLeaf_PlansReturnToLeader()
    {
        var decision = FusionRoutingController.Evaluate(
            FusionPlan,
            Signals(currentLeaf: "sidekick-model", currentLeafRole: "sidekick",
                mutatingUnreviewed: true, reportIncomplete: true),
            FusionRouterMode.Economy,
            FusionRoutingTriggers.TurnEnd, FusionRoutingBoundaries.TurnEnd);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision!.Action, Is.EqualTo(FusionRoutingAction.RequireLeaderReview));
            Assert.That(decision.NextCandidate, Is.EqualTo("leader-model"));
            Assert.That(decision.ReasonCodes, Does.Contain(FusionRoutingReasonCodes.ReportIncomplete));
        }
    }

    [Test]
    public void TurnEnd_NoMutatingWork_KeepsCandidate()
    {
        var decision = FusionRoutingController.Evaluate(
            FusionPlan,
            Signals(currentLeaf: "leader-model", currentLeafRole: "leader"),
            FusionRouterMode.Balanced,
            FusionRoutingTriggers.TurnEnd, FusionRoutingBoundaries.TurnEnd);

        Assert.That(decision!.Action, Is.EqualTo(FusionRoutingAction.KeepCandidate));
    }

    // ---------------------------------------------------------------
    // RF-007 — recomendação advisory de delegação
    // ---------------------------------------------------------------

    [Test]
    public void DelegationAdvice_StreakAboveThreshold_Recommends()
    {
        var decision = FusionRoutingController.EvaluateDelegationAdvice(
            FusionPlan, FusionRouterMode.Balanced,
            leaderMechanicalStreak: 3, adviceThreshold: 3,
            FusionRoutingBoundaries.RoundBoundary, sidekickAvailable: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision, Is.Not.Null);
            Assert.That(decision!.Action, Is.EqualTo(FusionRoutingAction.RecommendDelegation));
            Assert.That(decision.ReasonCodes, Does.Contain(FusionRoutingReasonCodes.LeaderMicromanagement));
        }
    }

    [Test]
    public void DelegationAdvice_BelowThresholdOrNoSidekick_OrQualityMode_Null()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FusionRoutingController.EvaluateDelegationAdvice(
                FusionPlan, FusionRouterMode.Balanced, 2, 3,
                FusionRoutingBoundaries.RoundBoundary, sidekickAvailable: true), Is.Null);
            Assert.That(FusionRoutingController.EvaluateDelegationAdvice(
                FusionPlan, FusionRouterMode.Balanced, 5, 3,
                FusionRoutingBoundaries.RoundBoundary, sidekickAvailable: false), Is.Null);
            Assert.That(FusionRoutingController.EvaluateDelegationAdvice(
                FusionPlan, FusionRouterMode.Quality, 5, 3,
                FusionRoutingBoundaries.RoundBoundary, sidekickAvailable: true), Is.Null);
            Assert.That(FusionRoutingController.EvaluateDelegationAdvice(
                FusionPlan, FusionRouterMode.Off, 5, 3,
                FusionRoutingBoundaries.RoundBoundary, sidekickAvailable: true), Is.Null);
        }
    }

    // ---------------------------------------------------------------
    // Vocabulário fechado de reason codes
    // ---------------------------------------------------------------

    [Test]
    public void ReasonCodes_VocabularyIsClosedAndSnakeCase()
    {
        foreach (var code in FusionRoutingReasonCodes.All)
        {
            Assert.That(code, Does.Match("^[a-z][a-z0-9_]*$"), $"code {code} fora do snake_case");
        }
        Assert.That(FusionRoutingReasonCodes.All, Has.Count.EqualTo(27));
    }

    /// <summary>
    /// Pina cada constante do vocabulário fechado da SPEC no conjunto
    /// <see cref="FusionRoutingReasonCodes.All"/> — a cobertura integral é
    /// parte do contrato (novos códigos exigem atualização da SPEC).
    /// </summary>
    [Test]
    public void ReasonCodes_EverySpecConstantIsInAll()
    {
        string[] specConstants =
        [
            FusionRoutingReasonCodes.MechanicalTask,
            FusionRoutingReasonCodes.VerificationTask,
            FusionRoutingReasonCodes.ExplorationTask,
            FusionRoutingReasonCodes.FeatureImplementation,
            FusionRoutingReasonCodes.UiVerification,
            FusionRoutingReasonCodes.DataAnalysis,
            FusionRoutingReasonCodes.SecuritySensitive,
            FusionRoutingReasonCodes.CorrectnessCritical,
            FusionRoutingReasonCodes.AmbiguousRequirements,
            FusionRoutingReasonCodes.HighComplexity,
            FusionRoutingReasonCodes.LowComplexity,
            FusionRoutingReasonCodes.RepeatedToolFailure,
            FusionRoutingReasonCodes.RepeatedTestFailure,
            FusionRoutingReasonCodes.NoProgressLoop,
            FusionRoutingReasonCodes.CapabilityGap,
            FusionRoutingReasonCodes.ContextPressure,
            FusionRoutingReasonCodes.CacheOpportunity,
            FusionRoutingReasonCodes.CacheAffinity,
            FusionRoutingReasonCodes.BudgetPressure,
            FusionRoutingReasonCodes.ReportIncomplete,
            FusionRoutingReasonCodes.UnreviewedMutatingWork,
            FusionRoutingReasonCodes.LeaderMicromanagement,
            FusionRoutingReasonCodes.ExplicitModelOverride,
            FusionRoutingReasonCodes.CooldownActive,
            FusionRoutingReasonCodes.LowConfidence,
            FusionRoutingReasonCodes.BudgetTierVeto,
            FusionRoutingReasonCodes.PermissionVeto,
        ];
        foreach (var constant in specConstants)
        {
            Assert.That(FusionRoutingReasonCodes.All, Does.Contain(constant),
                $"constante {constant} da SPEC fora do conjunto fechado");
        }
    }

    [Test]
    public void Decision_NeverPicksOutsidePlan()
    {
        // Mesmo com sinais extremos, o candidato escolhido pertence ao plano.
        var decision = FusionRoutingController.Evaluate(
            FusionPlan,
            Signals(risk: FusionRiskClass.Critical, currentLeaf: "sidekick-model", currentLeafRole: "sidekick"),
            FusionRouterMode.Quality,
            FusionRoutingTriggers.RoundBoundary, FusionRoutingBoundaries.RoundBoundary);

        Assert.That(
            FusionPlan.Candidates.Select(c => c.ModelId),
            Does.Contain(decision!.NextCandidate));
    }
}
