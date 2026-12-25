using OpenWebUI.Infrastructure.Context;

namespace OpenWebUI.Api.Runs;

/// <summary>Guarda interna do extend_context contra a janela dura do modelo.</summary>
internal static class ContextExtensionGuard
{
    /// <summary>Consome a concessão somente quando a estimativa atual ainda
    /// cabe na margem dura (janela − reserva de saída − safety margin).</summary>
    public static bool TryConsumeWithinWindow(
        ExtendContextBudget budget, string runId,
        int estimateTokens, ContextWindowPlan plan)
    {
        var hardCap = Math.Min(
            plan.HardInWindowAllowanceTokens,
            plan.EffectiveHistoryBudgetTokens);
        if (budget.Pending(runId) <= 0 || estimateTokens >= hardCap)
        {
            return false;
        }
        return budget.TryConsume(runId);
    }
}
