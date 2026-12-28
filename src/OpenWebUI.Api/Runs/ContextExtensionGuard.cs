using OpenWebUI.Infrastructure.Context;

namespace OpenWebUI.Api.Runs;

/// <summary>Guarda interna do extend_context contra a janela dura do modelo.</summary>
internal static class ContextExtensionGuard
{
    /// <summary>Consome a concessão somente quando a estimativa atual ainda
    /// cabe na janela dura depois das reservas medidas; a margem de segurança
    /// pode ser consumida nessa emergência, mas a janela estimada não.</summary>
    public static bool TryConsumeWithinWindow(
        ExtendContextBudget budget, string runId,
        int estimateTokens, ContextWindowPlan plan)
    {
        var hardCap = plan.HardInWindowAllowanceTokens;
        if (budget.Pending(runId) <= 0 || estimateTokens >= hardCap)
        {
            return false;
        }
        return budget.TryConsume(runId);
    }
}
