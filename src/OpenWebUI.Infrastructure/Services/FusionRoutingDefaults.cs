using Microsoft.Extensions.Configuration;

using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Resolução do modo efetivo do roteador Fusion
/// (SPEC-20261229-fusion-dynamic-routing RF-003): a chave interna
/// <c>params.fusionRouter</c> (off|economy|balanced|quality) tem
/// precedência; sem ela, o default <c>balanced</c> vale apenas para
/// refs explicitamente <c>fusion:</c> — qualquer outra ref fica
/// <c>off</c> (opt-in). O kill-switch <c>fusion.routing.enabled</c>
/// (config ou env <c>FUSION_ROUTING_ENABLED</c>) desliga o roteador
/// inteiro: com ele desligado o modo efetivo é sempre <c>off</c>,
/// independente do que o usuário pediu.
/// </summary>
public static class FusionRoutingDefaults
{
    /// <summary>Chave de configuração do kill-switch.</summary>
    public const string EnabledConfigKey = "fusion.routing.enabled";

    /// <summary>Variável de ambiente equivalente ao kill-switch.</summary>
    private const string EnabledEnvVar = "FUSION_ROUTING_ENABLED";

    /// <summary>Prefixo de ref que opta pelo roteador Fusion.</summary>
    private const string FusionRefPrefix = "fusion:";

    /// <summary>Kill-switch ligado por default — só valores explicitamente
    /// falsos ("false"/"0", case-insensitive) desligam.</summary>
    public static bool IsEnabled(IConfiguration? configuration)
    {
        var raw = Environment.GetEnvironmentVariable(EnabledEnvVar)
            ?? configuration?[EnabledConfigKey];
        return raw is null
            || !(string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase)
                || raw == "0");
    }

    /// <summary>Modo efetivo: kill-switch desligado → sempre off; valor
    /// explícito válido em params vence; ref fusion: → balanced; demais
    /// refs → off.</summary>
    public static FusionRouterMode ResolveEffectiveMode(
        string? explicitValue, string? modelRef, IConfiguration? configuration)
    {
        if (!IsEnabled(configuration))
        {
            return FusionRouterMode.Off;
        }
        if (Enum.TryParse<FusionRouterMode>(explicitValue, ignoreCase: true, out var parsed)
            && string.Equals(explicitValue, parsed.ToString(), StringComparison.OrdinalIgnoreCase))
        {
            return parsed;
        }
        return modelRef is not null
            && modelRef.StartsWith(FusionRefPrefix, StringComparison.Ordinal)
                ? FusionRouterMode.Balanced
                : FusionRouterMode.Off;
    }

    /// <summary>Teto de ações mecânicas/mutantes diretas e consecutivas do
    /// Leader antes da recomendação de delegação (RF-007) — default 3,
    /// configurável por <c>fusion.routing.delegationAdviceThreshold</c> ou
    /// env <c>FUSION_ROUTING_DELEGATION_ADVICE_THRESHOLD</c>.</summary>
    public static int DelegationAdviceThreshold(IConfiguration? configuration)
    {
        var raw = Environment.GetEnvironmentVariable(
                "FUSION_ROUTING_DELEGATION_ADVICE_THRESHOLD")
            ?? configuration?["fusion.routing.delegationAdviceThreshold"];
        return int.TryParse(raw, out var parsed) && parsed > 0 ? parsed : 3;
    }
}
