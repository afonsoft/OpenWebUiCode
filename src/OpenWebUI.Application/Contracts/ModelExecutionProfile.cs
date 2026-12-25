using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenWebUI.Application.Contracts;

/// <summary>
/// Conversor JSON dos enums do perfil de execução para a forma estável
/// kebab-case/minúscula usada na fronteira serializada.
/// </summary>
/// <typeparam name="TEnum">Enum convertido.</typeparam>
public sealed class ExecutionProfileEnumJsonConverter<TEnum> : JsonConverter<TEnum>
    where TEnum : struct, Enum
{
    /// <inheritdoc />
    public override TEnum Read(
        ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("execution profile enum must be a string");
        }
        var normalized = Normalize(reader.GetString());
        foreach (var name in Enum.GetNames<TEnum>())
        {
            if (Normalize(name) == normalized)
            {
                return Enum.Parse<TEnum>(name);
            }
        }
        throw new JsonException("unknown execution profile enum value");
    }

    /// <inheritdoc />
    public override void Write(
        Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options) =>
        writer.WriteStringValue(ToBoundaryName(value.ToString()));

    private static string Normalize(string? value) =>
        (value ?? string.Empty).Trim().ToLowerInvariant()
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal);

    private static string ToBoundaryName(string name)
    {
        var builder = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c) && i > 0 && char.IsLower(name[i - 1]))
            {
                builder.Append('-');
            }
            builder.Append(char.ToLowerInvariant(c));
        }
        return builder.ToString();
    }
}


/// <summary>Modo de prompt-cache efetivo do modelo/gateway.</summary>
[JsonConverter(typeof(ExecutionProfileEnumJsonConverter<PromptCacheMode>))]
public enum PromptCacheMode
{
    /// <summary>Capacidade desconhecida; fallback conservador de migração pode aplicar.</summary>
    Unknown,
    /// <summary>Cache explicitamente desabilitado.</summary>
    Disabled,
    /// <summary>O cliente pode/controla marcadores locais de cache quando o protocolo os suporta.</summary>
    ClientControlled,
    /// <summary>O provider/gateway gerencia o cache; marcadores locais devem ser omitidos.</summary>
    ProviderManaged,
}

/// <summary>Modo de structured output suportado pelo modelo/gateway.</summary>
[JsonConverter(typeof(ExecutionProfileEnumJsonConverter<StructuredOutputMode>))]
public enum StructuredOutputMode
{
    /// <summary>Sem suporte conhecido; falha fechada.</summary>
    Unsupported,
    /// <summary>JSON Schema nativo do provider.</summary>
    ProviderNativeJsonSchema,
    /// <summary>Modo JSON genérico nativo do provider, sem schema completo.</summary>
    ProviderNativeJsonObject,
    /// <summary>Somente validação local/corretiva após a resposta.</summary>
    LocalValidationOnly,
}

/// <summary>Nível normalizado de esforço de raciocínio.</summary>
[JsonConverter(typeof(ExecutionProfileEnumJsonConverter<ReasoningEffort>))]
public enum ReasoningEffort
{
    /// <summary>Raciocínio desligado.</summary>
    None,
    /// <summary>Esforço baixo.</summary>
    Low,
    /// <summary>Esforço médio.</summary>
    Medium,
    /// <summary>Esforço alto.</summary>
    High,
    /// <summary>Esforço extra-alto.</summary>
    XHigh,
    /// <summary>Esforço máximo exposto pelo provider.</summary>
    Max,
}

/// <summary>
/// Perfil efetivo de execução de um modelo. Valores booleanos desconhecidos
/// falham fechados; limites numéricos desconhecidos permanecem null.
/// </summary>
/// <param name="ConnectionId">Identificador lógico da conexão quando conhecido.</param>
/// <param name="ModelId">Id base do modelo resolvido.</param>
/// <param name="ProtocolFamily">Família/protocolo do provider.</param>
/// <param name="ContextWindowTokens">Janela de contexto reportada/configurada; null = desconhecida.</param>
/// <param name="MaxOutputTokens">Limite de saída reportado/configurado; null = desconhecido.</param>
/// <param name="SupportsTools">Suporte a tool calling.</param>
/// <param name="SupportsParallelToolCalls">Suporte a tool calls paralelas.</param>
/// <param name="SupportsStreaming">Suporte a streaming.</param>
/// <param name="SupportsVision">Suporte a entrada de imagem/visão.</param>
/// <param name="SupportsAudioInput">Suporte a entrada de áudio.</param>
/// <param name="SupportsAudioOutput">Suporte a saída de áudio.</param>
/// <param name="SupportsDocuments">Suporte a documentos/entrada de arquivos.</param>
/// <param name="ReasoningEfforts">Níveis normalizados suportados.</param>
/// <param name="StructuredOutput">Modo de structured output.</param>
/// <param name="PromptCache">Modo de prompt-cache.</param>
/// <param name="SupportsProviderNativeCompaction">Suporte nativo de compactação pelo provider.</param>
/// <param name="CapabilitySource">Camada mais alta que contribuiu: override/reported/catalog/inferred/unknown.</param>
/// <param name="StructuredOutputSource">Camada que contribuiu especificamente o modo de structured output.</param>
public sealed record ModelExecutionProfile(
    string ConnectionId,
    string ModelId,
    string ProtocolFamily,
    int? ContextWindowTokens,
    int? MaxOutputTokens,
    bool SupportsTools,
    bool SupportsParallelToolCalls,
    bool SupportsStreaming,
    bool SupportsVision,
    bool SupportsAudioInput,
    bool SupportsAudioOutput,
    bool SupportsDocuments,
    IReadOnlySet<ReasoningEffort> ReasoningEfforts,
    StructuredOutputMode StructuredOutput,
    PromptCacheMode PromptCache,
    bool SupportsProviderNativeCompaction,
    string CapabilitySource,
    [property: JsonIgnore] string StructuredOutputSource = "unknown");
