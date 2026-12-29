using System.Text.Json.Nodes;
using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Serializa structured-output negociado nos formatos nativos bounded dos providers.
/// Nunca registra schema/output em logs e preserva passthrough manual fora de contratos de run.
/// </summary>
internal static class StructuredOutputWireFormatter
{
    private const string ResponseFormatKey = "response_format";
    private const string FormatKey = "format";

    /// <summary>Aplica o controle structured-output negociado depois de overlays,
    /// preservando passthrough manual quando não há contrato interno de run.</summary>
    internal static void Apply(
        JsonObject payload, ChatCompletionRequest request, string provider,
        bool googleInteractions = false)
    {
        if (string.IsNullOrWhiteSpace(request.StructuredOutputSchemaJson))
        {
            return;
        }

        JsonNode? schemaNode = null;
        if (request.StructuredOutputExecutionMode
            == StructuredOutputMode.ProviderNativeJsonSchema)
        {
            schemaNode = JsonNode.Parse(request.StructuredOutputSchemaJson);
        }

        switch (provider)
        {
            case ProviderTypes.OpenAi:
                payload.Remove(ResponseFormatKey);
                if (request.StructuredOutputExecutionMode
                    == StructuredOutputMode.ProviderNativeJsonSchema)
                {
                    payload[ResponseFormatKey] = new JsonObject
                    {
                        ["type"] = "json_schema",
                        ["json_schema"] = new JsonObject
                        {
                            ["name"] = "run_output",
                            ["schema"] = schemaNode,
                            ["strict"] = true,
                        },
                    };
                }
                else if (request.StructuredOutputExecutionMode
                    == StructuredOutputMode.ProviderNativeJsonObject)
                {
                    payload[ResponseFormatKey] = new JsonObject
                    {
                        ["type"] = "json_object",
                    };
                }
                break;
            case ProviderTypes.Ollama:
                payload.Remove(FormatKey);
                if (request.StructuredOutputExecutionMode
                    == StructuredOutputMode.ProviderNativeJsonSchema)
                {
                    payload[FormatKey] = schemaNode;
                }
                else if (request.StructuredOutputExecutionMode
                    == StructuredOutputMode.ProviderNativeJsonObject)
                {
                    payload[FormatKey] = "json";
                }
                break;
            case ProviderTypes.Anthropic:
                payload.Remove("output_config");
                if (request.StructuredOutputExecutionMode
                    == StructuredOutputMode.ProviderNativeJsonSchema)
                {
                    payload["output_config"] = new JsonObject
                    {
                        [FormatKey] = new JsonObject
                        {
                            ["type"] = "json_schema",
                            ["schema"] = schemaNode,
                        },
                    };
                }
                break;
            case ProviderTypes.Google when googleInteractions:
                payload.Remove(ResponseFormatKey);
                if (request.StructuredOutputExecutionMode
                    is StructuredOutputMode.ProviderNativeJsonSchema
                    or StructuredOutputMode.ProviderNativeJsonObject)
                {
                    var format = new JsonObject
                    {
                        ["type"] = "text",
                        ["mime_type"] = "application/json",
                    };
                    if (request.StructuredOutputExecutionMode
                        == StructuredOutputMode.ProviderNativeJsonSchema)
                    {
                        format["schema"] = schemaNode;
                    }
                    payload[ResponseFormatKey] = format;
                }
                break;
            case ProviderTypes.Google:
                var config = payload["generationConfig"] as JsonObject;
                config?.Remove("responseMimeType");
                config?.Remove("responseSchema");
                config?.Remove("responseJsonSchema");
                if (request.StructuredOutputExecutionMode
                    is StructuredOutputMode.ProviderNativeJsonSchema
                    or StructuredOutputMode.ProviderNativeJsonObject)
                {
                    config ??= new JsonObject();
                    config["responseMimeType"] = "application/json";
                    if (request.StructuredOutputExecutionMode
                        == StructuredOutputMode.ProviderNativeJsonSchema)
                    {
                        config["responseSchema"] = schemaNode;
                    }
                    payload["generationConfig"] = config;
                }
                break;
        }
    }
}
