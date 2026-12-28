using System.Text.Json;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>Resultado textual de um transporte de tool com contabilidade
/// explícita do cap aplicado ao texto final visível ao modelo.</summary>
/// <param name="Text">Texto final retornado ao modelo.</param>
/// <param name="OutputTruncated">Se o texto final foi cortado pelo cap do transporte.</param>
/// <param name="OriginalOutputChars">Tamanho em chars antes do corte, quando conhecido.</param>
/// <param name="ErrorCode">Código machine-readable opcional de erro comprovado.</param>
/// <param name="ErrorRetryable">Se o erro classificado admite nova tentativa conservadora.</param>
/// <param name="Result">Payload estruturado aditivo opcional do transporte.</param>
public sealed record ToolTextOutcome(
    string Text,
    bool OutputTruncated,
    int? OriginalOutputChars,
    string? ErrorCode = null,
    bool ErrorRetryable = false,
    JsonElement? Result = null)
{
    /// <summary>Marca um erro/resultado curto como comprovadamente não truncado.</summary>
    public static ToolTextOutcome Complete(
        string text, string? errorCode = null, bool errorRetryable = false,
        JsonElement? result = null) =>
        new(text, false, null, errorCode, errorRetryable, result);

    /// <summary>Aplica um cap de chars ao texto final e preserva o tamanho original conhecido.</summary>
    public static ToolTextOutcome Bounded(
        string text, int maxChars, string? errorCode = null, bool errorRetryable = false,
        JsonElement? result = null)
    {
        var truncated = text.Length > maxChars;
        return new(
            truncated ? text[..maxChars] : text,
            truncated,
            truncated ? text.Length : null,
            errorCode,
            errorRetryable,
            result);
    }
}
