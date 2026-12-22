using System.Text.Json;

namespace OpenWebUI.Infrastructure.ChatTools;

/// <summary>
/// Valida arguments de tool contra o schema JSON anunciado no spec, usando
/// o subset local já suportado pelo validador de structured output. Schema
/// ausente ou malformado significa apenas que a validação local não está
/// disponível; nunca inventa defaults nem altera os arguments.
/// </summary>
public static class ToolSchemaValidator
{
    /// <summary>
    /// Valida <paramref name="argumentsJson"/> contra
    /// <c>function.parameters</c>/<c>parameters</c> de <paramref name="specJson"/>.
    /// </summary>
    /// <param name="argumentsJson">Arguments JSON sintaticamente válidos.</param>
    /// <param name="specJson">Spec completo da tool ou objeto com parameters.</param>
    /// <param name="error">Erro curto de validação quando retorna false.</param>
    /// <returns>True quando válido ou quando não há schema local utilizável.</returns>
    public static bool TryValidateArguments(
        string argumentsJson, string? specJson, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(specJson))
        {
            return true;
        }

        string parametersJson;
        try
        {
            using var specDoc = JsonDocument.Parse(specJson);
            var root = specDoc.RootElement;
            JsonElement parameters;
            if (root.TryGetProperty("function", out var function)
                && function.ValueKind == JsonValueKind.Object
                && function.TryGetProperty("parameters", out var nested))
            {
                parameters = nested;
            }
            else if (!root.TryGetProperty("parameters", out parameters))
            {
                return true;
            }
            if (parameters.ValueKind != JsonValueKind.Object)
            {
                return true;
            }
            parametersJson = parameters.GetRawText();
        }
        catch (JsonException)
        {
            return true;
        }

        var validation = StructuredOutput.Validate(argumentsJson, parametersJson);
        if (validation.IsValid)
        {
            return true;
        }
        error = validation.Error ?? "arguments não correspondem ao schema";
        return false;
    }
}
