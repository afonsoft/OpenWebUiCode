using System.Text.Json;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools;

/// <summary>Observação gerada para uma blind call em tool deferida.</summary>
/// <param name="Output">Texto retornado ao modelo sem executar a tool.</param>
/// <param name="Result">Metadata estruturada aditiva para tool_result.</param>
public sealed record DeferredToolReissueOutcome(
    string Output, JsonElement? Result = null);

/// <summary>
/// Protocolo de reemissão para chamadas diretas a tools deferidas: carrega
/// o schema já permitido na run, valida os arguments quando possível e
/// devolve uma observação corretiva sem executar a tool.
/// </summary>
public static class DeferredToolReissue
{
    /// <summary>
    /// Cria a observação de blind call quando <paramref name="tool"/> ainda
    /// está deferida; null quando o protocolo não se aplica.
    /// </summary>
    /// <param name="state">Estado deferred por run.</param>
    /// <param name="runId">Run dona do escopo.</param>
    /// <param name="tool">Tool encontrada no conjunto permitido.</param>
    /// <param name="callName">Nome da function chamada pelo modelo.</param>
    /// <param name="argumentsJson">Arguments brutos da chamada.</param>
    public static DeferredToolReissueOutcome? TryCreate(
        DeferredToolState state, string runId, Tool tool,
        string callName, string argumentsJson)
    {
        if (!state.IsDeferredOnly(runId, tool))
        {
            return null;
        }
        if (!IsJson(argumentsJson))
        {
            return new DeferredToolReissueOutcome(
                $"Erro: arguments da tool '{callName}' são JSON malformado. "
                + "Corrija o JSON e tente novamente; a tool não foi executada.");
        }

        var functionName = ToolExecutor.FunctionName(tool) ?? tool.Name;
        var loaded = state.Load(runId, functionName);
        if (loaded is null)
        {
            return new DeferredToolReissueOutcome(
                $"Erro: a tool '{callName}' não está carregada nesta run "
                + "— chame builtin_tool_search com uma query para carregar "
                + "o schema antes de usar.");
        }

        if (!ToolSchemaValidator.TryValidateArguments(
                argumentsJson, loaded.SpecJson, out var validationError))
        {
            return new DeferredToolReissueOutcome(
                $"Erro: arguments inválidos para '{callName}' após carregar "
                + $"o schema: {validationError}. Corrija os arguments e "
                + "reemita a chamada; a tool não foi executada.",
                JsonSerializer.SerializeToElement(new
                {
                    retryToolCall = false,
                    schemaLoaded = true,
                    validationError = true,
                    reason = "deferred_tool_arguments_invalid",
                }));
        }

        return new DeferredToolReissueOutcome(
            $"A tool '{callName}' foi carregada nesta run. Reemita a mesma "
            + "chamada agora; ela passará pelas permissões e pela execução "
            + "normais. Não chame builtin_tool_search novamente.",
            JsonSerializer.SerializeToElement(new
            {
                retryToolCall = true,
                schemaLoaded = true,
                reason = "deferred_tool_schema_loaded",
            }));
    }

    /// <summary>
    /// Verifica se o texto é um documento JSON sintaticamente válido.
    /// </summary>
    private static bool IsJson(string json)
    {
        try
        {
            JsonDocument.Parse(json).Dispose();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
