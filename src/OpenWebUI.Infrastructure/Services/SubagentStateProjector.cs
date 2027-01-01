using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Máquina de estados canônica de sub-agentes
/// (SPEC-20261228-subagent-parallel-workspace RF-006) — projeção pura e
/// determinística, sem I/O: mesma entrada produz mesmo estado em qualquer
/// superfície (sidebar, resumo, painéis, API).
/// </summary>
public static class SubagentStateProjector
{
    /// <summary>Fases que indicam execução de tool em curso.</summary>
    private static readonly HashSet<string> ToolExecutionPhases = new(
        StringComparer.OrdinalIgnoreCase) { "running_tool", "retrying" };

    /// <summary>
    /// Projeta o estado canônico. Precedência obrigatória:
    /// terminal &gt; awaiting_input &gt; paused &gt; waiting &gt;
    /// running/deciding &gt; loading.
    /// </summary>
    /// <param name="runStatus"><see cref="ChatRunStatus"/> da run ativa ou
    /// null quando ainda não há run projetada.</param>
    /// <param name="phase">Fase corrente do tool loop, se conhecida.</param>
    /// <param name="hasPendingApproval">Approval gate pendente reidratado
    /// ou vivo.</param>
    /// <param name="hasPendingQuestion">Pergunta pendente reidratada ou
    /// viva.</param>
    public static SubagentCanonicalStatus Project(
        string? runStatus, string? phase,
        bool hasPendingApproval, bool hasPendingQuestion)
    {
        // Terminal primeiro — mesmo que uma pendência órfã exista, a run
        // terminada não aceita mais input (INV de precedência da SPEC).
        switch (runStatus)
        {
            case ChatRunStatus.Completed: return SubagentCanonicalStatus.Finished;
            case ChatRunStatus.Failed: return SubagentCanonicalStatus.Error;
            case ChatRunStatus.Stopped: return SubagentCanonicalStatus.Cancelled;
            case ChatRunStatus.Interrupted: return SubagentCanonicalStatus.Interrupted;
        }

        if (hasPendingApproval || hasPendingQuestion)
        {
            return SubagentCanonicalStatus.AwaitingInput;
        }

        switch (runStatus)
        {
            case ChatRunStatus.Paused: return SubagentCanonicalStatus.Paused;
            case ChatRunStatus.Queued: return SubagentCanonicalStatus.Waiting;
            case ChatRunStatus.Running:
                return phase is not null && ToolExecutionPhases.Contains(phase)
                    ? SubagentCanonicalStatus.Running
                    : SubagentCanonicalStatus.Deciding;
            default:
                // Sem run projetada (null) ou status desconhecido — o
                // workspace exibe skeleton de inicialização.
                return SubagentCanonicalStatus.Loading;
        }
    }

    /// <summary>Estados terminais — congelam cronômetro (INV-004).</summary>
    public static bool IsTerminal(SubagentCanonicalStatus status) =>
        status is SubagentCanonicalStatus.Finished
            or SubagentCanonicalStatus.Error
            or SubagentCanonicalStatus.Cancelled
            or SubagentCanonicalStatus.Interrupted;

    /// <summary>Cronômetro ativo só incrementa em deciding/running
    /// (INV-004).</summary>
    public static bool IsTimerActive(SubagentCanonicalStatus status) =>
        status is SubagentCanonicalStatus.Deciding
            or SubagentCanonicalStatus.Running;

    /// <summary>
    /// Agrega o workspace (INV-002/003): needs_attention se ao menos um
    /// awaiting_input/error/interrupted; completed só quando todos finished;
    /// completed_with_errors quando todos terminais com ao menos um
    /// error/cancelled/interrupted; senão active.
    /// </summary>
    public static SubagentAggregateStatus Aggregate(
        IReadOnlyList<SubagentCanonicalStatus> states)
    {
        if (states.Count == 0)
        {
            return SubagentAggregateStatus.None;
        }
        // INV-002 antes de INV-003: quando todos já estão terminais o
        // workspace fechou — completed/completed_with_errors, mesmo havendo
        // error/interrupted (o needs_attention só se aplica enquanto há
        // trabalho em curso; SPEC linha 628: "#2 termina error e #1/#3
        // terminam finished → completed_with_errors").
        if (states.All(IsTerminal))
        {
            return states.All(s => s is SubagentCanonicalStatus.Finished)
                ? SubagentAggregateStatus.Completed
                : SubagentAggregateStatus.CompletedWithErrors;
        }
        if (states.Any(s => s is SubagentCanonicalStatus.AwaitingInput
            or SubagentCanonicalStatus.Error
            or SubagentCanonicalStatus.Interrupted))
        {
            return SubagentAggregateStatus.NeedsAttention;
        }
        return SubagentAggregateStatus.Active;
    }
}

/// <summary>
/// Redutor com ordenação por seq (INV-007): para um mesmo run, evento com
/// seq mais antigo que o último aplicado é descartado — nunca sobrescreve
/// estado mais novo.
/// </summary>
public sealed class SubagentStatusReducer
{
    private readonly Dictionary<string, long> _lastSeqByRun = new();
    private readonly Dictionary<string, SubagentCanonicalStatus> _statusByRun = new();

    /// <summary>Aplica um evento de mudança de estado. Retorna true quando
    /// o evento foi aplicado; false quando descartado como fora de ordem.
    /// </summary>
    public bool Apply(string runId, long seq, SubagentCanonicalStatus status)
    {
        if (_lastSeqByRun.TryGetValue(runId, out var last) && seq < last)
        {
            return false;
        }
        _lastSeqByRun[runId] = seq;
        _statusByRun[runId] = status;
        return true;
    }

    /// <summary>Estado atual projetado de um run, se houver.</summary>
    public SubagentCanonicalStatus? StatusOf(string runId) =>
        _statusByRun.TryGetValue(runId, out var s) ? s : null;

    /// <summary>Reinicia o estado de um run (ressincronização por snapshot).
    /// </summary>
    public void Reset(string runId)
    {
        _lastSeqByRun.Remove(runId);
        _statusByRun.Remove(runId);
    }
}
