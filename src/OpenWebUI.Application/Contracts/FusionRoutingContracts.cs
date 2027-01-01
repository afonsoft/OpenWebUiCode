namespace OpenWebUI.Application.Contracts;

/// <summary>
/// Contratos do roteador dinâmico Fusion (SPEC-20261229-fusion-dynamic-routing
/// RF-001/RF-002/RF-003): vocabulário fechado e tipado compartilhado por
/// executor, delegate tool e telemetria. Nenhum contrato carrega conteúdo
/// de prompt, transcript, argumentos ou payload de provider — apenas
/// códigos estruturais.
/// </summary>
public enum FusionRouterMode
{
    /// <summary>Roteador desligado — comportamento estático atual + fallback técnico.</summary>
    Off,

    /// <summary>Agressiva: delega/downgrade amplos em compaction; escalada só high/critical/gap.</summary>
    Economy,

    /// <summary>Default para refs explicitamente fusion: equilíbrio custo/qualidade.</summary>
    Balanced,

    /// <summary>Conservadora: downgrade proibido, escalada imediata em high/critical.</summary>
    Quality,
}

/// <summary>Ações canônicas de roteamento (RF-001).</summary>
public enum FusionRoutingAction
{
    /// <summary>Manter o candidato atual.</summary>
    KeepCandidate,

    /// <summary>Escolher o candidato inicial de uma run filha delegada (enforcement server-side).</summary>
    SelectChildCandidate,

    /// <summary>Recomendação advisory ao Leader para delegar trabalho mecânico.</summary>
    RecommendDelegation,

    /// <summary>Trocar o leaf ativo da mesma run na próxima fronteira segura (enforcement).</summary>
    SwitchCandidate,

    /// <summary>Exigir passada de revisão do Leader antes da finalização (turn-end guard).</summary>
    RequireLeaderReview,

    /// <summary>Nenhuma ação — baixa confiança, cooldown ou veto de segurança.</summary>
    Hold,
}

/// <summary>Classe estrutural do trabalho (RF-002) — nunca inferida de nome/preço de modelo.</summary>
public enum FusionTaskClass
{
    Mechanical,
    Verification,
    Exploration,
    Debugging,
    FeatureImplementation,
    UiVerification,
    DataAnalysis,
    SecuritySensitive,
    CorrectnessCritical,
    UserDialogue,
    Unknown,
}

/// <summary>Classe de risco do trabalho.</summary>
public enum FusionRiskClass
{
    Low,
    Medium,
    High,
    Critical,
}

/// <summary>Origem da decisão — separa recomendação determinística de veto e LLM.</summary>
public enum FusionDecisionSource
{
    Deterministic,
    LlmAssisted,
    PolicyVeto,
}

/// <summary>Confiança da classificação/decisão. Low nunca causa downgrade/switch.</summary>
public enum FusionConfidence
{
    Low,
    Medium,
    High,
}

/// <summary>Complexidade estrutural estimada. Unknown nunca vira Low por ausência de evidência.</summary>
public enum FusionComplexity
{
    Low,
    Medium,
    High,
    Unknown,
}

/// <summary>Política de cache canônica da decisão de switch (RF-001).</summary>
public enum FusionCachePolicy
{
    /// <summary>Só trocar em compaction.</summary>
    CompactionRequired,

    /// <summary>Preferir compaction; round boundary permitida quando o modo autoriza.</summary>
    CompactionPreferred,

    /// <summary>Round boundary explícita.</summary>
    RoundBoundaryAllowed,

    /// <summary>Não se aplica (sem switch).</summary>
    NotApplicable,
}

/// <summary>
/// Sinais estruturais da run/tarefa (RF-002) — saída do classificador leve.
/// Apenas códigos/contadores estruturais; nunca conteúdo sensível.
/// </summary>
public sealed record FusionRoutingSignals(
    FusionTaskClass TaskClass,
    FusionRiskClass RiskClass,
    FusionComplexity Complexity,
    FusionConfidence ClassificationConfidence,
    bool Struggle,
    bool ContextPressure,
    bool CacheOpportunity,
    bool CacheAffinity,
    bool DelegationActive,
    bool ReportIncomplete,
    bool MutatingWorkUnreviewed,
    double? BudgetUsedPct,
    IReadOnlySet<string> RequiredCapabilities,
    string? CurrentLeaf,
    string? CurrentLeafRole,
    int ProviderRound,
    int RoundsSinceLastSwitch,
    bool SideEffectFree,
    bool BoundarySafe);

/// <summary>
/// Decisão tipada e auditável do roteador (RF-001). Toda decisão carrega
/// trigger, boundary, modo, fonte, confiança, reason codes fechados,
/// candidatos/posições e flags de segurança do journal/fronteira.
/// </summary>
public sealed record FusionRoutingDecision(
    FusionRoutingAction Action,
    string Trigger,
    string Boundary,
    FusionRouterMode Mode,
    FusionDecisionSource Source,
    FusionConfidence Confidence,
    IReadOnlyList<string> ReasonCodes,
    string? Candidate,
    string? NextCandidate,
    string? CandidateRole,
    string? NextCandidateRole,
    int? Position,
    int? NextPosition,
    int? DeclaredIndex,
    int? NextDeclaredIndex,
    bool SideEffectFree,
    bool BoundarySafe,
    FusionCachePolicy CachePolicy,
    bool CooldownActive);

/// <summary>
/// Vocabulário fechado de reason codes (RF-001) — snake_case; novos
/// códigos exigem atualização da SPEC. Centralizado aqui para o
/// controlador e a telemetria compartilharem o mesmo conjunto.
/// </summary>
public static class FusionRoutingReasonCodes
{
    public const string MechanicalTask = "mechanical_task";
    public const string VerificationTask = "verification_task";
    public const string ExplorationTask = "exploration_task";
    public const string FeatureImplementation = "feature_implementation";
    public const string UiVerification = "ui_verification";
    public const string DataAnalysis = "data_analysis";
    public const string SecuritySensitive = "security_sensitive";
    public const string CorrectnessCritical = "correctness_critical";
    public const string AmbiguousRequirements = "ambiguous_requirements";
    public const string HighComplexity = "high_complexity";
    public const string LowComplexity = "low_complexity";
    public const string RepeatedToolFailure = "repeated_tool_failure";
    public const string RepeatedTestFailure = "repeated_test_failure";
    public const string NoProgressLoop = "no_progress_loop";
    public const string CapabilityGap = "capability_gap";
    public const string ContextPressure = "context_pressure";
    public const string CacheOpportunity = "cache_opportunity";
    public const string CacheAffinity = "cache_affinity";
    public const string BudgetPressure = "budget_pressure";
    public const string ReportIncomplete = "report_incomplete";
    public const string UnreviewedMutatingWork = "unreviewed_mutating_work";
    public const string LeaderMicromanagement = "leader_micromanagement";
    public const string ExplicitModelOverride = "explicit_model_override";
    public const string CooldownActive = "cooldown_active";
    public const string LowConfidence = "low_confidence";
    public const string BudgetTierVeto = "budget_tier_veto";
    public const string PermissionVeto = "permission_veto";
    public const string InconsistentRecovery = "inconsistent_recovery";

    /// <summary>Conjunto fechado para validação de telemetria/saída LLM.</summary>
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        MechanicalTask, VerificationTask, ExplorationTask, FeatureImplementation,
        UiVerification, DataAnalysis, SecuritySensitive, CorrectnessCritical,
        AmbiguousRequirements, HighComplexity, LowComplexity, RepeatedToolFailure,
        RepeatedTestFailure, NoProgressLoop, CapabilityGap, ContextPressure,
        CacheOpportunity, CacheAffinity, BudgetPressure, ReportIncomplete,
        UnreviewedMutatingWork, LeaderMicromanagement, ExplicitModelOverride,
        CooldownActive, LowConfidence, BudgetTierVeto, PermissionVeto,
    };
}

/// <summary>Triggers canônicos de decisão (RF-001).</summary>
public static class FusionRoutingTriggers
{
    public const string RunStart = "run_start";
    public const string DelegateDispatch = "delegate_dispatch";
    public const string ChildResume = "child_resume";
    public const string RoundBoundary = "round_boundary";
    public const string UserSteer = "user_steer";
    public const string CompactionApplied = "compaction_applied";
    public const string OverflowCompaction = "overflow_compaction";
    public const string RepeatedToolFailure = "repeated_tool_failure";
    public const string VerificationFailure = "verification_failure";
    public const string DelegationReport = "delegation_report";
    public const string TurnEnd = "turn_end";
    public const string BudgetPressure = "budget_pressure";
    public const string CapabilityGap = "capability_gap";
    public const string ExplicitOverride = "explicit_override";
}

/// <summary>Boundaries canônicas onde decisões podem ser aplicadas (RF-001).</summary>
public static class FusionRoutingBoundaries
{
    public const string RunStart = "run_start";
    public const string Dispatch = "dispatch";
    public const string RoundBoundary = "round_boundary";
    public const string Compaction = "compaction";
    public const string OverflowCompaction = "overflow_compaction";
    public const string TurnEnd = "turn_end";
    public const string Recovery = "recovery";
}

/// <summary>Candidato do plano estrutural herdado por runs filhas
/// (SPEC-20261229-fusion-dynamic-routing RF-004): composição fusion do
/// pai persistida no kv <c>r:{run}:fusion.plan</c> antes do enqueue.</summary>
/// <param name="Model">Id do modelo folha.</param>
/// <param name="Role">leader ou sidekick (roles fechados).</param>
/// <param name="DeclaredIndex">Posição dentro do papel na ref declarada.</param>
public sealed record FusionChildPlanCandidate(
    string Model, string Role, int DeclaredIndex);

/// <summary>Documento persistido no kv <c>r:{run}:fusion.plan</c> —
/// shape fechado da SPEC: <c>{source, routerMode, candidates}</c>.
/// Ausência do plano em chains antigas/manuais significa comportamento
/// estático legado (não há fallback de parse para elas).</summary>
/// <param name="Version">Versão do documento.</param>
/// <param name="Source"><c>inherited_fusion</c> (composição do pai,
/// incluindo delegações aninhadas) ou <c>explicit_fusion</c> (ref
/// fusion explícita do próprio filho) — vocabulário fechado.</param>
/// <param name="RouterMode">Modo efetivo do roteador no dispatch
/// (off|economy|balanced|quality, lowercase snake da SPEC).</param>
/// <param name="Candidates">Candidatos ordenados leaders→sidekicks.</param>
public sealed record FusionChildPlanDocument(
    int Version, string Source, string RouterMode,
    IReadOnlyList<FusionChildPlanCandidate> Candidates)
{
    /// <summary>Versão corrente do documento.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Fonte: composição herdada da cadeia de delegação.</summary>
    public const string SourceInheritedFusion = "inherited_fusion";

    /// <summary>Fonte: ref fusion explícita do próprio filho.</summary>
    public const string SourceExplicitFusion = "explicit_fusion";
}

/// <summary>Estado de roteamento compartilhado de uma execução
/// (SPEC-20261229-fusion-dynamic-routing RF-005/RF-006 — fatia G1):
/// leaf ativo, papel, posição dinâmica/declarada, cooldown e contadores
/// por leaf. Persistido no kv autoritativo <c>r:{run}:routing.active</c>
/// — o espelho legado <c>fusion.active</c> continua sendo escrito para
/// compatibilidade, e divergência entre os dois é estado inconsistente
/// (recovery fail-closed em hold).</summary>
/// <param name="Version">Versão do documento.</param>
/// <param name="ActiveLeaf">Leaf efetivo corrente.</param>
/// <param name="Role">leader ou sidekick.</param>
/// <param name="DeclaredIndex">Posição do leaf na cadeia declarada.</param>
/// <param name="DynamicPosition">Posição dinâmica corrente na cadeia
/// reordenada pelo roteador (inclui switches mid-session).</param>
/// <param name="CooldownUntilRound">Round até quando switches não
/// críticos estão bloqueados (null = sem cooldown).</param>
/// <param name="RoundsSinceLastSwitch">Rounds desde o último switch —
/// histerese de downgrade.</param>
/// <param name="FailureCounts">Contadores de falha técnica por leaf.</param>
/// <param name="ChainFingerprint">Fingerprint da composição — divergência
/// com a cadeia declarada invalida o estado.</param>
public sealed record FusionRoutingState(
    int Version,
    string ActiveLeaf,
    string Role,
    int DeclaredIndex,
    int DynamicPosition,
    int? CooldownUntilRound,
    int RoundsSinceLastSwitch,
    IReadOnlyDictionary<string, int> FailureCounts,
    string ChainFingerprint)
{
    /// <summary>Versão corrente do documento.</summary>
    public const int CurrentVersion = 1;
}
