using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenWebUI.Infrastructure.ChatTools;

/// <summary>
/// Adaptador legado do envelope aditivo de tool_result. Preserva o payload
/// estruturado existente e adiciona apenas identidade, status, tempo e
/// contadores — nunca copia output, arguments ou conteúdo sensível.
/// </summary>
public static class ToolResultRuntimeEnvelope
{
    /// <summary>Versão inicial do contrato aditivo <c>runtime</c>.</summary>
    private const int SchemaVersion = 1;

    /// <summary>
    /// Aplica o envelope versionado ao resultado legado. Objetos preservam
    /// suas propriedades no nível raiz; primitivos/arrays são preservados em
    /// <c>value</c> porque o contrato exige um objeto estruturado.
    /// </summary>
    /// <param name="result">Payload estruturado legado opcional.</param>
    /// <param name="invocationId">Id exato da tool call emitida pelo provider.</param>
    /// <param name="tool">Nome exato da function chamada pelo modelo.</param>
    /// <param name="status">Status normalizado mínimo da execução.</param>
    /// <param name="wallTimeMs">Tempo de execução da tool em milissegundos.</param>
    /// <param name="output">Texto final visível ao modelo, usado só para contagem.</param>
    /// <param name="outputTruncated">Truncamento comprovado pelo transporte; null quando desconhecido.</param>
    /// <param name="originalOutputChars">Tamanho original conhecido antes do corte.</param>
    /// <param name="providerCallId">Id opcional emitido pelo provider, projetado só quando seguro.</param>
    public static JsonElement Apply(
        JsonElement? result,
        string invocationId,
        string tool,
        string status,
        long wallTimeMs,
        string output,
        bool? outputTruncated = null,
        int? originalOutputChars = null,
        string? providerCallId = null)
    {
        JsonObject node;
        if (result is { ValueKind: JsonValueKind.Object } objectResult)
        {
            node = JsonObject.Create(objectResult)!;
        }
        else
        {
            node = new JsonObject();
            if (result is { } legacy)
            {
                node["value"] = JsonNode.Parse(legacy.GetRawText());
            }
        }

        var declaredTruncated = TryBool(node, "truncated");
        var effectiveTruncated = outputTruncated ?? declaredTruncated;
        var outputInfo = new JsonObject
        {
            ["chars"] = output.Length,
            ["bytes"] = Encoding.UTF8.GetByteCount(output),
            ["truncated"] = effectiveTruncated.HasValue
                ? JsonValue.Create(effectiveTruncated.Value)
                : null,
            ["truncationKnown"] = effectiveTruncated.HasValue,
        };
        if (originalOutputChars is >= 0)
        {
            outputInfo["originalChars"] = originalOutputChars.Value;
        }

        CopyString(node, outputInfo, "outputPath");
        CopyString(node, outputInfo, "outputHandle");
        CopyInteger(node, outputInfo, "totalLines");
        CopyInteger(node, outputInfo, "totalBytes");
        var runtime = new JsonObject
        {
            ["schemaVersion"] = SchemaVersion,
            ["invocationId"] = invocationId,
            ["tool"] = tool,
            ["status"] = status,
            ["wallTimeMs"] = Math.Max(0, wallTimeMs),
            ["output"] = outputInfo,
        };
        if (SafeTelemetryValue(providerCallId) is { } safeProviderCallId)
        {
            runtime["providerCallId"] = safeProviderCallId;
        }
        if (ErrorInfo(node) is { } error)
        {
            runtime["error"] = error;
        }
        if (ShellInfo(node) is { } shell)
        {
            runtime["shell"] = shell;
        }

        node["runtime"] = runtime;
        return JsonSerializer.SerializeToElement(node);
    }

    private static JsonObject? ShellInfo(JsonObject node)
    {
        if (SafeTelemetryString(node, "shellMode") is not { } mode
            || mode is not ("persistent" or "one-shot"))
        {
            return null;
        }

        var shell = new JsonObject
        {
            ["mode"] = mode,
        };
        CopyTelemetryString(node, shell, "sessionId", "sessionId");
        CopyTelemetryString(node, shell, "chunkId", "chunkId");
        CopyTelemetryNumber(node, shell, "chunkSequence", "chunkSequence");
        CopyTelemetryNumber(node, shell, "shellWallTimeMs", "wallTimeMs");
        return shell;
    }

    private static void CopyTelemetryString(
        JsonObject source, JsonObject target, string sourceName, string targetName)
    {
        if (SafeTelemetryString(source, sourceName) is { } value)
        {
            target[targetName] = value;
        }
    }

    private static string? SafeTelemetryString(JsonObject source, string name)
    {
        return source[name] is JsonValue value
            && value.TryGetValue<string>(out var text)
                ? SafeTelemetryValue(text)
                : null;
    }

    private static string? SafeTelemetryValue(string? text)
    {
        return text is { Length: > 0 and <= 128 }
            && text.All(c => char.IsLower(c) || char.IsDigit(c) || c is '-' or '_')
                ? text
                : null;
    }

    private static void CopyTelemetryNumber(
        JsonObject source, JsonObject target, string sourceName, string targetName)
    {
        if (source[sourceName] is JsonValue value
            && value.TryGetValue<long>(out var number)
            && number >= 0)
        {
            target[targetName] = number;
        }
    }

    private static JsonObject? ErrorInfo(JsonObject node)
    {
        string? code;
        bool retryable;
        if (TryBool(node, "validationError") == true)
        {
            code = SafeErrorCode(node, "reason");
            retryable = TryBool(node, "retryable") == true;
        }
        else
        {
            code = SafeErrorCode(node, "errorCode");
            retryable = TryBool(node, "errorRetryable") == true;
        }

        return code is null
            ? null
            : new JsonObject
            {
                ["code"] = code,
                ["retryable"] = retryable,
            };
    }

    private static string? SafeErrorCode(JsonObject node, string name)
    {
        if (node[name] is not JsonValue value
            || !value.TryGetValue<string>(out var code)
            || code.Length is 0 or > 128
            || code.Any(c => !(char.IsLower(c) || char.IsDigit(c) || c == '_')))
        {
            return null;
        }

        return code;
    }

    private static bool? TryBool(JsonObject node, string name)
    {
        return node[name] is JsonValue value
            && value.TryGetValue<bool>(out var boolean)
            ? boolean
            : null;
    }

    private static void CopyString(JsonObject source, JsonObject target, string name)
    {
        if (source[name] is JsonValue value
            && value.TryGetValue<string>(out var text))
        {
            target[name] = text;
        }
    }

    private static void CopyInteger(JsonObject source, JsonObject target, string name)
    {
        if (source[name] is JsonValue value
            && value.TryGetValue<long>(out var number))
        {
            target[name] = number;
        }
    }
}
