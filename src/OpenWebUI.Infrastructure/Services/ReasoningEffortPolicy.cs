using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>Resultado da decisão de normalização de reasoning effort.</summary>
public enum ReasoningEffortDecisionStatus
{
    /// <summary>O esforço pedido é suportado exatamente.</summary>
    Exact,
    /// <summary>O esforço pedido foi reduzido para o nível suportado mais próximo abaixo.</summary>
    Degraded,
    /// <summary>O esforço pedido não pôde ser representado e foi omitido.</summary>
    Dropped,
    /// <summary>O valor pedido não é um esforço canônico válido.</summary>
    Invalid,
}

/// <summary>Decisão pura de reasoning effort antes da serialização no provider.</summary>
/// <param name="Status">Classificação da decisão.</param>
/// <param name="Requested">Esforço canônico pedido quando parseável.</param>
/// <param name="Effective">Esforço efetivo a serializar, ou null quando omitido.</param>
/// <param name="Reason">Razão estrutural segura (`exact`, `nearest_lower`, `unsupported`, `unknown`, `invalid`).</param>
/// <param name="CanonicalValue">Forma canônica minúscula do esforço efetivo, ou null.</param>
public sealed record ReasoningEffortDecision(
    ReasoningEffortDecisionStatus Status,
    ReasoningEffort? Requested,
    ReasoningEffort? Effective,
    string Reason,
    string? CanonicalValue);

/// <summary>
/// Política pura de normalização de reasoning effort (SPEC-20261225-reasoning-baseline):
/// valores canônicos são comparados ao perfil efetivo e degradam para o nível
/// positivo suportado mais próximo abaixo, salvo modo exact-only.
/// </summary>
public static class ReasoningEffortPolicy
{
    /// <summary>Normaliza um esforço pedido contra o perfil efetivo.</summary>
    /// <param name="raw">Valor bruto vindo de params internos.</param>
    /// <param name="profile">Perfil de execução resolvido.</param>
    /// <param name="exactOnly">Quando true, não degrada para nível inferior.</param>
    public static ReasoningEffortDecision Normalize(
        string? raw, ModelExecutionProfile profile, bool exactOnly)
    {
        if (!TryParse(raw, out var requested))
        {
            return new ReasoningEffortDecision(
                ReasoningEffortDecisionStatus.Invalid,
                null, null, "invalid", null);
        }
        if (profile.ReasoningEfforts.Contains(requested))
        {
            return new ReasoningEffortDecision(
                ReasoningEffortDecisionStatus.Exact,
                requested, requested, "exact", Canonical(requested));
        }
        if (!exactOnly && requested != ReasoningEffort.None)
        {
            var lower = profile.ReasoningEfforts
                .Where(e => e != ReasoningEffort.None && e < requested)
                .OrderByDescending(e => e)
                .FirstOrDefault();
            if (lower != default)
            {
                return new ReasoningEffortDecision(
                    ReasoningEffortDecisionStatus.Degraded,
                    requested, lower, "nearest_lower", Canonical(lower));
            }
        }
        return new ReasoningEffortDecision(
            ReasoningEffortDecisionStatus.Dropped,
            requested, null,
            profile.ReasoningEfforts.Count == 0 ? "unknown" : "unsupported", null);
    }

    /// <summary>Converte o enum para a forma canônica da fronteira.</summary>
    public static string Canonical(ReasoningEffort effort) => effort switch
    {
        ReasoningEffort.None => "none",
        ReasoningEffort.Low => "low",
        ReasoningEffort.Medium => "medium",
        ReasoningEffort.High => "high",
        ReasoningEffort.XHigh => "xhigh",
        ReasoningEffort.Max => "max",
        _ => "unknown",
    };

    /// <summary>Tenta interpretar um esforço canônico tolerando caixa/espaços.</summary>
    public static bool TryParse(string? raw, out ReasoningEffort effort)
    {
        effort = (raw ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "none" => ReasoningEffort.None,
            "low" => ReasoningEffort.Low,
            "medium" => ReasoningEffort.Medium,
            "high" => ReasoningEffort.High,
            "xhigh" or "x-high" or "x_high" => ReasoningEffort.XHigh,
            "max" => ReasoningEffort.Max,
            _ => (ReasoningEffort)(-1),
        };
        return Enum.IsDefined(effort);
    }
}
