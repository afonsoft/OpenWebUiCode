using System.Text.Json;
using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>Resultado estrutural da negociação provider-native de structured output.</summary>
/// <param name="ExecutionMode">Modo provider-native efetivo; null significa fallback local.</param>
/// <param name="ProviderMode">Valor seguro publicado na telemetria da run.</param>
/// <param name="Reason">Razão estrutural bounded, sem conteúdo do schema.</param>
/// <param name="CapabilitySource">Camada de proveniência do perfil resolvido.</param>
public sealed record StructuredOutputNegotiation(
    StructuredOutputMode? ExecutionMode,
    string ProviderMode,
    string Reason,
    string CapabilitySource);

/// <summary>
/// Política pura de negociação de structured output. Não busca referências,
/// não reescreve schemas e degrada explicitamente quando o provider não pode
/// preservar a semântica do subconjunto local.
/// </summary>
public static class StructuredOutputNegotiationPolicy
{
    /// <summary>Modo nativo com JSON Schema publicado na telemetria.</summary>
    public const string ProviderModeJsonSchema = "provider_native_json_schema";
    /// <summary>Modo nativo fraco de objeto JSON publicado na telemetria.</summary>
    public const string ProviderModeJsonObject = "provider_native_json_object";
    /// <summary>Fallback local publicado na telemetria (spelling histórico).</summary>
    public const string ProviderModeLocalFallback = "local_fallback";

    /// <summary>Negocia o modo mais forte honesto para um schema já bounded.</summary>
    /// <param name="schemaJson">Schema JSON validado pelo subconjunto local.</param>
    /// <param name="provider">Família efetiva do provider.</param>
    /// <param name="capability">Capacidade resolvida do perfil.</param>
    /// <param name="capabilitySource">Proveniência da capacidade.</param>
    /// <param name="transportAvailable">False quando a conexão/modelo concreto não suporta structured output apesar da família (ex.: Ollama Cloud).</param>
    public static StructuredOutputNegotiation Negotiate(
        string? schemaJson,
        string provider,
        StructuredOutputMode capability,
        string capabilitySource,
        bool transportAvailable = true)
    {
        if (string.IsNullOrWhiteSpace(schemaJson))
        {
            return Local("missing_schema", capabilitySource);
        }

        JsonDocument? document = null;
        try
        {
            document = JsonDocument.Parse(schemaJson);
        }
        catch (JsonException)
        {
            return Local("invalid_schema", capabilitySource);
        }

        using (document)
        {
            var incompatibility = SchemaModeIncompatibility(document.RootElement, provider);
            return capability switch
            {
                StructuredOutputMode.ProviderNativeJsonSchema
                    when !transportAvailable || !SupportsSchemaTransport(provider)
                    => Local("provider_transport_unsupported", capabilitySource),
                StructuredOutputMode.ProviderNativeJsonSchema
                    when incompatibility is null
                    => new StructuredOutputNegotiation(
                        StructuredOutputMode.ProviderNativeJsonSchema,
                        ProviderModeJsonSchema, "compatible", capabilitySource),
                StructuredOutputMode.ProviderNativeJsonSchema
                    when transportAvailable && SupportsObjectTransport(provider)
                    => new StructuredOutputNegotiation(
                        StructuredOutputMode.ProviderNativeJsonObject,
                        ProviderModeJsonObject,
                        incompatibility ?? "schema_feature_unsupported",
                        capabilitySource),
                StructuredOutputMode.ProviderNativeJsonSchema
                    => Local(incompatibility ?? "schema_feature_unsupported", capabilitySource),
                StructuredOutputMode.ProviderNativeJsonObject
                    when transportAvailable && SupportsObjectTransport(provider)
                    => new StructuredOutputNegotiation(
                        StructuredOutputMode.ProviderNativeJsonObject,
                        ProviderModeJsonObject, "compatible", capabilitySource),
                StructuredOutputMode.ProviderNativeJsonObject
                    => Local("provider_transport_unsupported", capabilitySource),
                StructuredOutputMode.LocalValidationOnly
                    => Local("local_validation_only", capabilitySource),
                _ => Local("unsupported_capability", capabilitySource),
            };
        }

        static StructuredOutputNegotiation Local(string reason, string source) =>
            new(null, ProviderModeLocalFallback, reason, source);
    }

    /// <summary>O transporte tem modo documentado de JSON Schema nativo?</summary>
    public static bool SupportsSchemaTransport(string provider) =>
        provider is ProviderTypes.OpenAi or ProviderTypes.Anthropic
            or ProviderTypes.Google or ProviderTypes.Ollama;

    /// <summary>O transporte tem modo documentado de objeto JSON genérico?</summary>
    public static bool SupportsObjectTransport(string provider) =>
        provider is ProviderTypes.OpenAi or ProviderTypes.Google
            or ProviderTypes.Ollama;

    private static string? SchemaModeIncompatibility(JsonElement root, string provider)
    {
        if (!IsExactObjectType(root))
        {
            return "non_object_root";
        }
        return ValidateNode(root, provider);
    }

    private static string? ValidateNode(JsonElement schema, string provider)
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return "schema_feature_unsupported";
        }

        foreach (var property in schema.EnumerateObject())
        {
            if (property.Name is "oneOf" or "nullable" or "default" or "examples")
            {
                return "schema_feature_unsupported";
            }
        }

        if (schema.TryGetProperty("additionalProperties", out var additional))
        {
            if (provider == ProviderTypes.Google
                || additional.ValueKind == JsonValueKind.Object)
            {
                return "schema_feature_unsupported";
            }
            if ((provider == ProviderTypes.OpenAi || provider == ProviderTypes.Anthropic)
                && additional.ValueKind != JsonValueKind.False)
            {
                return "schema_feature_unsupported";
            }
        }

        if ((provider == ProviderTypes.OpenAi || provider == ProviderTypes.Anthropic)
            && IsObjectSchema(schema)
            && (!schema.TryGetProperty("additionalProperties", out var closed)
                || closed.ValueKind != JsonValueKind.False))
        {
            return "schema_feature_unsupported";
        }

        if (provider == ProviderTypes.OpenAi
            && IsObjectSchema(schema)
            && !AllPropertiesRequired(schema))
        {
            return "schema_feature_unsupported";
        }

        if (provider == ProviderTypes.Anthropic
            && schema.TryGetProperty("anyOf", out _)
            && HasStructuralKeywordAlongsideAnyOf(schema))
        {
            return "schema_feature_unsupported";
        }

        if (schema.TryGetProperty("properties", out var properties)
            && properties.ValueKind == JsonValueKind.Object)
        {
            foreach (var child in properties.EnumerateObject())
            {
                if (ValidateNode(child.Value, provider) is { } error)
                {
                    return error;
                }
            }
        }
        if (schema.TryGetProperty("items", out var items))
        {
            if (items.ValueKind != JsonValueKind.Object)
            {
                return "schema_feature_unsupported";
            }
            if (ValidateNode(items, provider) is { } itemError)
            {
                return itemError;
            }
        }
        if (schema.TryGetProperty("anyOf", out var anyOf)
            && anyOf.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in anyOf.EnumerateArray())
            {
                if (ValidateNode(child, provider) is { } error)
                {
                    return error;
                }
            }
        }
        return null;
    }

    private static bool IsExactObjectType(JsonElement schema) =>
        schema.TryGetProperty("type", out var type)
        && type.ValueKind == JsonValueKind.String
        && type.GetString() == "object";

    private static bool IsObjectSchema(JsonElement schema)
    {
        if (schema.TryGetProperty("properties", out _))
        {
            return true;
        }
        if (!schema.TryGetProperty("type", out var type))
        {
            return false;
        }
        if (type.ValueKind == JsonValueKind.String)
        {
            return type.GetString() == "object";
        }
        return type.ValueKind == JsonValueKind.Array
            && type.EnumerateArray().Any(item => item.GetString() == "object");
    }

    private static bool AllPropertiesRequired(JsonElement schema)
    {
        if (!schema.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object)
        {
            return true;
        }
        var required = schema.TryGetProperty("required", out var requiredEl)
            && requiredEl.ValueKind == JsonValueKind.Array
                ? requiredEl.EnumerateArray()
                    .Select(item => item.GetString())
                    .Where(item => item is not null)
                    .Cast<string>()
                    .ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
        return properties.EnumerateObject().All(property => required.Contains(property.Name));
    }

    private static bool HasStructuralKeywordAlongsideAnyOf(JsonElement schema) =>
        schema.EnumerateObject().Any(property => property.Name is
            "type" or "properties" or "items" or "required" or "additionalProperties");
}
