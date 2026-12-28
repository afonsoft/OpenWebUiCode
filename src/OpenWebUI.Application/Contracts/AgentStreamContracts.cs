using System.Text.Json;

namespace OpenWebUI.Application.Contracts;

/// <summary>Classificação canônica interna do motivo de parada do provider.</summary>
public enum ProviderFinishKind
{
    /// <summary>Provider não reportou motivo terminal.</summary>
    None,
    /// <summary>Término normal de texto/turno.</summary>
    Stop,
    /// <summary>Término por teto de output/tokens.</summary>
    Length,
    /// <summary>Turno terminou para executar tool calls.</summary>
    ToolCalls,
    /// <summary>Conteúdo bloqueado por filtro/segurança do provider.</summary>
    ContentFilter,
    /// <summary>Interação cancelada pelo provider ou pela plataforma.</summary>
    Cancelled,
    /// <summary>Interação terminou em erro reportado pelo provider.</summary>
    Error,
    /// <summary>Token terminal não mapeado pelo contrato interno.</summary>
    Unknown,
}

/// <summary>Classificação estrutural segura de uma tool call recebida do provider.</summary>
public enum ToolCallParseKind
{
    /// <summary>Arguments são JSON parseável ou seguem a compatibilidade de vazio.</summary>
    Valid,
    /// <summary>Arguments não são JSON parseável e não há truncamento de output.</summary>
    InvalidJson,
    /// <summary>Completion terminou por teto de output; arguments podem estar incompletos.</summary>
    OutputTruncated,
    /// <summary>Fragmento de tool call sem nome utilizável.</summary>
    MissingName,
}

/// <summary>
/// Costura interna de normalização de streams de provider. Os métodos usam
/// apenas fatos estruturais seguros e nunca preservam arguments/content em
/// metadata de classificação.
/// </summary>
public static class AgentStreamContract
{
    /// <summary>
    /// Normaliza o motivo terminal bruto do provider sem sobrescrevê-lo. O
    /// matching é exato: tokens desconhecidos nunca viram length por substring.
    /// </summary>
    public static ProviderFinishKind NormalizeFinishReason(string? finishReason) =>
        finishReason switch
        {
            null or "" => ProviderFinishKind.None,
            "stop" or "end_turn" or "stop_sequence" or "STOP" or "completed"
                => ProviderFinishKind.Stop,
            "length" or "max_tokens" or "MAX_TOKENS" => ProviderFinishKind.Length,
            "tool_calls" or "tool_use" or "requires_action" => ProviderFinishKind.ToolCalls,
            "content_filter" or "SAFETY" or "RECITATION" => ProviderFinishKind.ContentFilter,
            "cancelled" or "canceled" => ProviderFinishKind.Cancelled,
            "error" or "failed" => ProviderFinishKind.Error,
            _ => ProviderFinishKind.Unknown,
        };

    /// <summary>
    /// Classifica uma tool call por nome, arguments e flag de truncamento.
    /// Arguments vazios seguem a compatibilidade histórica com <c>{}</c>.
    /// </summary>
    public static ToolCallParseKind ClassifyToolCallParse(
        string? name, string? argumentsJson, bool outputTruncated)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return ToolCallParseKind.MissingName;
        }
        if (outputTruncated)
        {
            return ToolCallParseKind.OutputTruncated;
        }
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return ToolCallParseKind.Valid;
        }
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            return ToolCallParseKind.Valid;
        }
        catch (JsonException)
        {
            return ToolCallParseKind.InvalidJson;
        }
    }
}
