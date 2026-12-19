namespace OpenWebUI.Infrastructure.ChatTools;

/// <summary>
/// Estado executável de um objetivo declarado para uma run
/// (SPEC-20261219-goal-executable). Persistido em ConfigService sob
/// <c>r:{runId}:goal.state</c>; vale somente para a run dona da chave.
/// </summary>
/// <param name="Goal">Condição objetiva declarada.</param>
/// <param name="Status"><c>active</c>, <c>completed</c> ou <c>limit_reached</c>.</param>
/// <param name="Continuations">Paradas já interceptadas pelo gate.</param>
/// <param name="MaxContinuations">Teto de continuações permitido.</param>
/// <param name="Evidence">Evidência registrada na conclusão.</param>
/// <param name="UpdatedAt">Última transição (epoch seconds).</param>
public sealed record GoalExecutionState(
    string Goal,
    string Status,
    int Continuations,
    int MaxContinuations,
    string? Evidence,
    long UpdatedAt)
{
    /// <summary>Chave kv do estado da run.</summary>
    public static string KeyFor(string runId) => $"r:{runId}:goal.state";
}
