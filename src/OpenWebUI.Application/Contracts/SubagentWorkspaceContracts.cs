namespace OpenWebUI.Application.Contracts;

/// <summary>
/// Estados canônicos da máquina de sub-agentes
/// (SPEC-20261228-subagent-parallel-workspace RF-006): uma única projeção
/// alimenta sidebar, resumo consolidado, cabeçalhos de painel e APIs —
/// é proibido divergir entre superfícies para o mesmo run/seq.
/// </summary>
public enum SubagentCanonicalStatus
{
    /// <summary>Chat filho existe, mas ainda não há run projetada.</summary>
    Loading,

    /// <summary>Run <c>queued</c> — aguardando fila.</summary>
    Waiting,

    /// <summary>Run running sem pendência, fase analyzing/generating ou
    /// ainda desconhecida antes do primeiro tool.</summary>
    Deciding,

    /// <summary>Run running sem pendência, fase running_tool/retrying ou
    /// execução de tool em curso.</summary>
    Running,

    /// <summary>Approval/question pendente, independentemente da fase.</summary>
    AwaitingInput,

    /// <summary>Run paused sem approval/question pendente.</summary>
    Paused,

    /// <summary>Run completed (projeção visual — persistência permanece
    /// <c>completed</c>).</summary>
    Finished,

    /// <summary>Run failed.</summary>
    Error,

    /// <summary>Run stopped.</summary>
    Cancelled,

    /// <summary>Run interrupted.</summary>
    Interrupted,
}

/// <summary>Estado agregado do workspace (INV-002/INV-003).</summary>
public enum SubagentAggregateStatus
{
    /// <summary>Sem sub-agentes — workspace não deve ser exibido.</summary>
    None,

    /// <summary>Ao menos um sub-agente ativo e nenhum pedindo atenção.</summary>
    Active,

    /// <summary>Ao menos um em awaiting_input/error/interrupted,
    /// independentemente dos demais (INV-003).</summary>
    NeedsAttention,

    /// <summary>Todos terminais finished (INV-002).</summary>
    Completed,

    /// <summary>Todos terminais com ao menos um error/cancelled/interrupted
    /// (INV-002).</summary>
    CompletedWithErrors,
}

/// <summary>
/// Item da projeção de workspace — metadados estruturais de um sub-agente
/// direto do chat pai. Nunca carrega transcript/prompt/argumentos brutos.
/// </summary>
public sealed record SubagentWorkspaceItem(
    string ChatId,
    string? RunId,
    string? ParentRunId,
    int Order,
    string Title,
    string TargetScope,
    string? AgentName,
    string? IsolationKind,
    SubagentCanonicalStatus Status,
    string CoarseStatus,
    string? Phase,
    long CreatedAt,
    long? StartedAt,
    long? CompletedAt,
    long ActiveElapsedSeconds,
    string? CurrentStepLabel,
    int? Step,
    int? MaxSteps,
    string? SummaryPreview,
    bool HasPendingApproval,
    bool HasPendingQuestion,
    IReadOnlyList<RunArtifactListItem> Artifacts,
    int UnreadCount,
    string? PendingApprovalCallId = null,
    string? PendingQuestionCallId = null);

/// <summary>Snapshot consolidado do workspace de um chat pai.</summary>
public sealed record SubagentWorkspaceSnapshot(
    string ChatId,
    SubagentAggregateStatus AggregateStatus,
    IReadOnlyList<SubagentWorkspaceItem> Items,
    long Seq);
