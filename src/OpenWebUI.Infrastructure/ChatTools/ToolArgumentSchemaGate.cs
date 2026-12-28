using System.Text.Json;
using OpenWebUI.Domain;

namespace OpenWebUI.Infrastructure.ChatTools;

/// <summary>Rejeição estruturada de arguments que violam o schema anunciado.</summary>
/// <param name="Output">Texto corretivo visível ao modelo, sem raw arguments.</param>
/// <param name="Result">Metadata estruturada aditiva do tool_result.</param>
public sealed record ToolArgumentSchemaRejection(string Output, JsonElement Result);

/// <summary>
/// Fronteira compartilhada de validação de arguments emitidos pelo modelo.
/// Valida o JSON efetivo contra o schema da tool sem executar transporte e
/// sem expor valores de arguments no feedback estruturado.
/// </summary>
public static class ToolArgumentSchemaGate
{
    /// <summary>
    /// Valida <paramref name="argumentsJson"/> contra <paramref name="tool"/> quando
    /// há schema utilizável. Retorna null quando a call pode seguir o fluxo normal.
    /// </summary>
    /// <param name="tool">Tool resolvida para a chamada.</param>
    /// <param name="callName">Nome da function chamada pelo modelo.</param>
    /// <param name="argumentsJson">JSON efetivo de arguments após reparo/rewrite aplicável.</param>
    public static ToolArgumentSchemaRejection? Evaluate(
        Tool tool, string callName, string argumentsJson)
    {
        if (!TryValidationJson(tool, argumentsJson, out var validationJson))
        {
            return Reject(callName, null);
        }

        return ToolSchemaValidator.TryValidateArguments(
            validationJson, tool.SpecJson, out var validationError)
            ? null
            : Reject(callName, validationError);
    }

    private static ToolArgumentSchemaRejection Reject(string callName, string? validationError)
    {
        var detail = string.IsNullOrWhiteSpace(validationError)
            ? string.Empty
            : $" ({validationError})";
        return new ToolArgumentSchemaRejection(
            $"Erro: arguments da tool '{callName}' não correspondem ao schema "
            + $"anunciado{detail}. A tool não foi executada. Corrija os "
            + "arguments e reemita a chamada.",
            JsonSerializer.SerializeToElement(new
            {
                validationError = true,
                retryable = true,
                reason = "tool_arguments_invalid",
            }));
    }

    private static bool TryValidationJson(
        Tool tool, string argumentsJson, out string validationJson)
    {
        validationJson = string.Empty;
        try
        {
            if (!string.IsNullOrEmpty(tool.Url)
                && tool.Url.StartsWith(
                    BuiltinToolRegistry.UrlPrefix, StringComparison.OrdinalIgnoreCase))
            {
                validationJson = BuiltinToolRegistry
                    .NormalizeArgs(argumentsJson).GetRawText();
                return true;
            }

            var raw = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson;
            using var doc = JsonDocument.Parse(raw);
            validationJson = doc.RootElement.GetRawText();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
