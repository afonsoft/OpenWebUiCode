using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.Context;

/// <summary>Medições numéricas seguras usadas no plano de janela. Nunca
/// carrega conteúdo de prompt, tools, arquivos, URLs ou payloads.</summary>
/// <param name="SystemPromptTokens">Estimativa do system prompt; null usa reserva compatível.</param>
/// <param name="ToolSchemaTokens">Estimativa dos schemas de tools; null usa reserva compatível.</param>
/// <param name="MediaTokens">Estimativa de mídia/anexos; null usa zero.</param>
/// <param name="OutputReserveTokens">Reserva de saída; null usa o default operacional.</param>
public sealed record ContextWindowMeasurement(
    int? SystemPromptTokens = null,
    int? ToolSchemaTokens = null,
    int? MediaTokens = null,
    int? OutputReserveTokens = null);

/// <summary>Plano estrutural da janela de contexto para uma decisão de
/// compactação. Todos os tokens são estimativas determinísticas.</summary>
public sealed record ContextWindowPlan(
    string Model,
    int ContextWindowTokens,
    bool ModelWindowKnown,
    int SystemPromptTokens,
    int ToolSchemaTokens,
    int MediaTokens,
    int OutputReserveTokens,
    int SafetyMarginTokens,
    int EffectiveHistoryBudgetTokens,
    int HardInWindowAllowanceTokens);

/// <summary>
/// Coordenador central de janela de contexto
/// (SPEC-20261225-context-window-coordinator): resolve a janela dura do
/// modelo ativo e calcula o budget efetivo de histórico subtraindo
/// system prompt, schemas de tools, mídia, reserva de saída e margem de
/// segurança. É apenas numérico/determinístico — não copia conteúdo.
/// </summary>
public sealed class ContextWindowCoordinator(ConfigService config)
{
    /// <summary>Janela conservadora para modelo sem override exato.</summary>
    private const int DefaultContextWindowTokens = 128_000;
    /// <summary>Reserva compatível de system prompt antes da medição real.</summary>
    public const int DefaultSystemPromptReserveTokens = 8_192;
    /// <summary>Reserva compatível de schemas de tools antes da medição real.</summary>
    public const int DefaultToolSchemaReserveTokens = 4_096;
    /// <summary>Reserva default de saída quando o request não informa max_tokens.</summary>
    private const int DefaultOutputReserveTokens = 4_096;
    /// <summary>Budget mínimo para manter uma janela de histórico utilizável.</summary>
    private const int MinimumEffectiveHistoryBudgetTokens = 1_024;

    /// <summary>
    /// Calcula o plano da janela para o modelo ativo. A leitura é por
    /// chamada para que fallback de modelo recompute a decisão seguinte.
    /// </summary>
    public async Task<ContextWindowPlan> PlanAsync(
        string model, ContextWindowMeasurement? measurement = null,
        CancellationToken ct = default)
    {
        var exact = await config.GetAsync<long?>(
            $"context_window:{model}:tokens", null, ct);
        var modelWindowKnown = exact is > 0;
        long configured;
        if (modelWindowKnown)
        {
            configured = exact!.Value;
        }
        else
        {
            var defaultWindow = await config.GetAsync<long?>(
                "context_window:default_tokens", null, ct);
            configured = defaultWindow is > 0
                ? defaultWindow.Value
                : DefaultContextWindowTokens;
        }
        var window = (int)Math.Clamp(configured, 32_000L, 1_000_000L);

        var marginPercent = Math.Clamp(
            await config.GetAsync("context_window:safety_margin_percent", 8, ct),
            0, 25);
        var safety = (int)((long)window * marginPercent / 100);
        var system = NonNegative(measurement?.SystemPromptTokens,
            DefaultSystemPromptReserveTokens);
        var tools = NonNegative(measurement?.ToolSchemaTokens,
            DefaultToolSchemaReserveTokens);
        var media = NonNegative(measurement?.MediaTokens, 0);
        var suppliedOutput = measurement?.OutputReserveTokens;
        var output = Math.Clamp(
            suppliedOutput is > 0
                ? suppliedOutput.Value
                : DefaultOutputReserveTokens,
            512, 64_000);

        var unbounded = (long)window - system - tools - media - output - safety;
        var effective = (int)Math.Clamp(
            unbounded, MinimumEffectiveHistoryBudgetTokens, window);
        var allowance = (int)Math.Max(
            0L, (long)window - system - tools - media - output);
        return new ContextWindowPlan(
            model, window, modelWindowKnown, system, tools, media,
            output, safety, effective, allowance);
    }

    /// <summary>Normaliza medições negativas para zero e preserva o default em null.</summary>
    private static int NonNegative(int? value, int fallback) =>
        value is null ? fallback : Math.Max(0, value.Value);
}
