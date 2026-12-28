namespace OpenWebUI.Infrastructure.SystemPrompt;

/// <summary>Prioridade de orçamento de uma seção de system prompt.</summary>
public enum PromptPriority
{
    /// <summary>Instruções de segurança/runtime que não podem ser removidas.</summary>
    SafetyInvariant = 0,
    /// <summary>Contrato ativo da tarefa/modo em execução.</summary>
    ActiveTaskContract = 10,
    /// <summary>Instrução explícita do usuário ou do modelo custom.</summary>
    UserInstruction = 20,
    /// <summary>Instrução de workspace hierárquica/confiável.</summary>
    WorkspaceInstruction = 30,
    /// <summary>Doutrina operacional de ferramentas.</summary>
    ToolingDoctrine = 40,
    /// <summary>Contexto estrutural do projeto/repositório.</summary>
    ProjectContext = 50,
    /// <summary>Memória, conhecimento e skills.</summary>
    MemoryAndSkills = 60,
    /// <summary>Orientação passiva de repositório/workspace.</summary>
    Orientation = 70,
    /// <summary>Heurísticas opcionais e otimizações.</summary>
    OptionalHeuristics = 80,
}

/// <summary>Nível de confiança da origem de uma seção.</summary>
public enum PromptTrustLevel
{
    /// <summary>Conteúdo produzido pelo runtime/sistema.</summary>
    System = 0,
    /// <summary>Conteúdo configurado por admin/organização.</summary>
    Admin = 10,
    /// <summary>Conteúdo explícito do usuário dono da conversa.</summary>
    User = 20,
    /// <summary>Workspace explicitamente confiável.</summary>
    WorkspaceTrusted = 30,
    /// <summary>Workspace não confiável ou ainda não revisado.</summary>
    WorkspaceUntrusted = 40,
    /// <summary>Conteúdo externo/ferramenta.</summary>
    External = 50,
}

/// <summary>Política de remoção quando o orçamento é insuficiente.</summary>
public enum PromptEvictionPolicy
{
    /// <summary>Nunca remover/truncar; excesso vira overflow tipado.</summary>
    NeverEvict,
    /// <summary>Incluir inteira ou omitir a seção.</summary>
    OmitWholeSection,
    /// <summary>Permitir truncamento ao final dentro do mínimo/máximo.</summary>
    TruncateTail,
    /// <summary>Permitir truncamento no meio dentro do mínimo/máximo.</summary>
    TruncateMiddle,
    /// <summary>Degradar para catálogo/resumo compacto alinhado quando o corpo completo não couber.</summary>
    DegradeToCatalogOnly,
}

/// <summary>Decisão estrutural de alocação de uma seção.</summary>
public enum PromptAllocationDecision
{
    /// <summary>Seção coube inteira.</summary>
    Included,
    /// <summary>Seção parcialmente alocada com truncamento de cauda.</summary>
    TruncatedTail,
    /// <summary>Seção parcialmente alocada com truncamento de miolo.</summary>
    TruncatedMiddle,
    /// <summary>Seção omitida pelo orçamento/política.</summary>
    Omitted,
    /// <summary>Seção degradada para catálogo/resumo compacto materializado.</summary>
    DegradedToCatalogOnly,
    /// <summary>Seção obrigatória excedeu o orçamento e falhou fechada.</summary>
    MandatoryOverflow,
}

/// <summary>Motivo estrutural da decisão, sem texto sensível.</summary>
public enum PromptAllocationReason
{
    /// <summary>Incluída dentro do orçamento.</summary>
    Included,
    /// <summary>Orçamento insuficiente.</summary>
    BudgetExhausted,
    /// <summary>Mínimo declarado maior que o máximo permitido/conteúdo disponível.</summary>
    MinimumAboveMaximum,
    /// <summary>Política exige seção inteira e ela não coube.</summary>
    WholeSectionRequired,
    /// <summary>Fallback compacto de catálogo ausente ou sem espaço suficiente.</summary>
    SemanticFallbackUnavailable,
    /// <summary>Fallback compacto de catálogo foi alocado no lugar do corpo completo.</summary>
    CatalogFallback,
    /// <summary>Seção omitida porque outra cópia dinâmica canônica idêntica sobreviveu.</summary>
    DuplicateContext,
    /// <summary>Seção obrigatória excedeu o orçamento.</summary>
    MandatoryOverflow,
}

/// <summary>Status agregado da alocação.</summary>
public enum PromptBudgetStatus
{
    /// <summary>Alocação viável dentro do orçamento.</summary>
    Ok,
    /// <summary>Conteúdo obrigatório excedeu o orçamento.</summary>
    MandatoryOverflow,
}

/// <summary>Seção de entrada do allocator. O conteúdo existe apenas na entrada;
/// os resultados nunca o copiam.</summary>
public sealed record PromptBudgetSection(
    string ContributorId,
    int Order,
    int SectionIndex,
    PromptPriority Priority,
    PromptTrustLevel Trust,
    PromptCacheTier CacheTier,
    int MinChars,
    int MaxChars,
    PromptEvictionPolicy Eviction,
    bool Mandatory,
    string Content,
    string? CatalogContent = null);

/// <summary>Metadata estrutural segura da decisão de uma seção.</summary>
public sealed record PromptSectionAllocation(
    string ContributorId,
    int Order,
    int SectionIndex,
    PromptPriority Priority,
    PromptTrustLevel Trust,
    PromptCacheTier CacheTier,
    PromptAllocationDecision Decision,
    PromptAllocationReason Reason,
    int OriginalChars,
    int AllocatedChars,
    string ContentHash);

/// <summary>Resultado agregado da alocação determinística.</summary>
public sealed record PromptBudgetResult(
    PromptBudgetStatus Status,
    int BudgetChars,
    long OriginalChars,
    long AllocatedChars,
    IReadOnlyList<PromptSectionAllocation> Sections);

/// <summary>Diagnóstico estrutural da composição de system prompt. Contém
/// apenas metadata segura: nunca o conteúdo das seções ou do prompt.</summary>
public sealed record PromptCompositionDiagnostics(
    int BudgetChars,
    PromptBudgetStatus? BudgetStatus,
    long? OriginalChars,
    long? AllocatedChars,
    IReadOnlyList<PromptSectionAllocation> Sections,
    int StableChars,
    int DynamicChars,
    int TotalSystemChars,
    int EstimatedSystemPromptTokens,
    string TokenEstimator,
    string? StablePrefixHash,
    string? DynamicSuffixHash,
    bool BudgetEnforced = false,
    int? BudgetContextWindowTokens = null,
    bool? BudgetModelWindowKnown = null,
    int? BudgetToolSchemaTokens = null,
    int? BudgetMediaTokens = null,
    int? BudgetOutputReserveTokens = null,
    int? BudgetSafetyMarginTokens = null,
    int? BudgetConversationReserveTokens = null,
    int? BudgetMaxSharePercent = null);
