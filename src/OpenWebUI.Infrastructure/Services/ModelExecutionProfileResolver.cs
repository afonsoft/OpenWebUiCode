using System.Text.Json;
using System.Text.RegularExpressions;
using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Resolve perfis efetivos de execução de modelos sem probes de rede:
/// override operacional → capacidades reportadas → catálogo embedded →
/// inferência conservadora → desconhecido. Campos desconhecidos falham
/// fechados e provenance nunca promove inferência a verdade autoritativa.
/// </summary>
public sealed class ModelExecutionProfileResolver(ConfigService config)
{
    /// <summary>Chave kv dos overrides operacionais de perfil.</summary>
    public const string OverrideKey = "models:execution-profiles";

    private const string SourceOverride = "override";
    private const string SourceReported = "reported";
    private const string SourceCatalog = "catalog";
    private const string SourceInferred = "inferred";
    private const string SourceUnknown = "unknown";

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    private sealed record CatalogRule(string Provider, string Pattern, Layer Facts);

    private sealed record Layer(
        bool? SupportsTools = null,
        bool? SupportsParallelToolCalls = null,
        bool? SupportsStreaming = null,
        bool? SupportsVision = null,
        bool? SupportsAudioInput = null,
        bool? SupportsAudioOutput = null,
        bool? SupportsDocuments = null,
        int? ContextWindowTokens = null,
        int? MaxOutputTokens = null,
        HashSet<ReasoningEffort>? ReasoningEfforts = null,
        StructuredOutputMode? StructuredOutput = null,
        PromptCacheMode? PromptCache = null,
        bool? SupportsProviderNativeCompaction = null)
    {
        public bool HasFacts =>
            SupportsTools.HasValue || SupportsParallelToolCalls.HasValue
            || SupportsStreaming.HasValue || SupportsVision.HasValue
            || SupportsAudioInput.HasValue || SupportsAudioOutput.HasValue
            || SupportsDocuments.HasValue || ContextWindowTokens.HasValue
            || MaxOutputTokens.HasValue || ReasoningEfforts is not null
            || StructuredOutput.HasValue || PromptCache.HasValue
            || SupportsProviderNativeCompaction.HasValue;
    }

    private static readonly Lazy<List<CatalogRule>> Catalog = new(LoadCatalog);

    /// <summary>
    /// Resolve o perfil efetivo local de um modelo. Não faz probes nem
    /// serializa dados sensíveis; a provenance identifica apenas a camada.
    /// </summary>
    /// <param name="provider">Família/tipo do provider.</param>
    /// <param name="modelId">Id base do modelo, sem sufixo de variant.</param>
    /// <param name="reported">Capacidades reportadas pelo provider quando já disponíveis.</param>
    /// <param name="ct">Cancelamento.</param>
    /// <param name="connectionId">Id lógico da conexão quando conhecido.</param>
    public async Task<ModelExecutionProfile> ResolveAsync(
        string provider, string modelId, IReadOnlyList<string>? reported,
        CancellationToken ct, string? connectionId = null)
    {
        var merged = new Layer();
        var source = SourceUnknown;
        var structuredOutputSource = SourceUnknown;

        void Apply(Layer facts, string layerSource)
        {
            merged = Merge(merged, facts);
            if (facts.HasFacts)
            {
                source = layerSource;
            }
            if (facts.StructuredOutput.HasValue)
            {
                structuredOutputSource = layerSource;
            }
        }

        Apply(Infer(provider), SourceInferred);
        if (BestCatalogRule(provider, modelId) is { } catalog)
        {
            Apply(catalog.Facts, SourceCatalog);
        }
        if (reported is { Count: > 0 })
        {
            Apply(FromCapabilities(reported), SourceReported);
        }
        foreach (var facts in await OverrideLayersAsync(provider, modelId, ct))
        {
            Apply(facts, SourceOverride);
        }

        return new ModelExecutionProfile(
            connectionId ?? provider,
            modelId,
            provider,
            merged.ContextWindowTokens,
            merged.MaxOutputTokens,
            merged.SupportsTools ?? false,
            merged.SupportsParallelToolCalls ?? false,
            merged.SupportsStreaming ?? false,
            merged.SupportsVision ?? false,
            merged.SupportsAudioInput ?? false,
            merged.SupportsAudioOutput ?? false,
            merged.SupportsDocuments ?? false,
            merged.ReasoningEfforts ?? new HashSet<ReasoningEffort>(),
            merged.StructuredOutput ?? StructuredOutputMode.Unsupported,
            merged.PromptCache ?? PromptCacheMode.Unknown,
            merged.SupportsProviderNativeCompaction ?? false,
            source,
            structuredOutputSource);
    }

    /// <summary>
    /// Decisão pura de cache local: modo explícito sempre vence; somente
    /// <c>unknown</c> usa o fallback legado de URL OmniRoute.
    /// </summary>
    /// <param name="profile">Perfil efetivo resolvido.</param>
    /// <param name="legacyGatewayManaged">True quando a heurística legada de URL identifica gateway que gerencia cache.</param>
    public static bool AllowsLocalCache(
        ModelExecutionProfile profile, bool legacyGatewayManaged) =>
        profile.PromptCache switch
        {
            PromptCacheMode.ClientControlled => true,
            PromptCacheMode.ProviderManaged or PromptCacheMode.Disabled => false,
            _ => !legacyGatewayManaged,
        };

    private static Layer Merge(Layer lower, Layer upper) =>
        new(
            upper.SupportsTools ?? lower.SupportsTools,
            upper.SupportsParallelToolCalls ?? lower.SupportsParallelToolCalls,
            upper.SupportsStreaming ?? lower.SupportsStreaming,
            upper.SupportsVision ?? lower.SupportsVision,
            upper.SupportsAudioInput ?? lower.SupportsAudioInput,
            upper.SupportsAudioOutput ?? lower.SupportsAudioOutput,
            upper.SupportsDocuments ?? lower.SupportsDocuments,
            upper.ContextWindowTokens ?? lower.ContextWindowTokens,
            upper.MaxOutputTokens ?? lower.MaxOutputTokens,
            upper.ReasoningEfforts ?? lower.ReasoningEfforts,
            upper.StructuredOutput ?? lower.StructuredOutput,
            upper.PromptCache ?? lower.PromptCache,
            upper.SupportsProviderNativeCompaction ?? lower.SupportsProviderNativeCompaction);

    private async Task<List<Layer>> OverrideLayersAsync(
        string provider, string modelId, CancellationToken ct)
    {
        var overrides = await config.GetAsync(
            OverrideKey, new Dictionary<string, JsonElement>(), ct);
        return overrides
            .Where(kv => KeyMatches(kv.Key, provider, modelId))
            .OrderBy(kv => Specificity(kv.Key, provider))
            .Select(kv => ParseLayer(kv.Value))
            .Where(layer => layer.HasFacts)
            .ToList();
    }

    private static int Specificity(string key, string provider)
    {
        var wildcardPenalty = key.Count(c => c is '*' or '?') * 100;
        var colon = key.IndexOf(':');
        if (colon >= 0 && ProviderPatternMatches(key[..colon], provider))
        {
            var modelPattern = key[(colon + 1)..];
            var exactProvider = key[..colon].IndexOfAny(['*', '?']) < 0;
            var exactModel = modelPattern.IndexOfAny(['*', '?']) < 0;
            return (exactProvider, exactModel) switch
            {
                (true, true) => 30_000 + key.Length,
                (_, true) => 15_000 + key.Length - wildcardPenalty,
                _ => 5_000 + key.Length - wildcardPenalty,
            };
        }
        return wildcardPenalty == 0
            ? 10_000 + key.Length
            : key.Length - wildcardPenalty;
    }

    private static bool KeyMatches(string key, string provider, string modelId)
    {
        var colon = key.IndexOf(':');
        if (colon >= 0 && ProviderPatternMatches(key[..colon], provider))
        {
            return GlobMatches(key[(colon + 1)..], modelId);
        }
        return GlobMatches(key, modelId);
    }

    private static bool ProviderPatternMatches(string pattern, string provider) =>
        GlobMatches(pattern, provider);

    private static bool GlobMatches(string pattern, string value)
    {
        var regex = "^" + Regex.Escape(pattern)
            .Replace("\\*", ".*").Replace("\\?", ".") + "$";
        return Regex.IsMatch(value, regex, RegexOptions.IgnoreCase, RegexTimeout);
    }

    private static CatalogRule? BestCatalogRule(string provider, string modelId) =>
        Catalog.Value
            .Where(rule => string.Equals(rule.Provider, provider, StringComparison.OrdinalIgnoreCase)
                && GlobMatches(rule.Pattern, modelId))
            .OrderByDescending(rule => rule.Pattern.Length)
            .FirstOrDefault();

    private static Layer Infer(string provider) =>
        provider is ProviderTypes.OpenAi or ProviderTypes.Ollama
            or ProviderTypes.Anthropic or ProviderTypes.Google
            ? new Layer(SupportsStreaming: true)
            : new Layer();

    private static Layer FromCapabilities(IReadOnlyList<string> capabilities)
    {
        var caps = capabilities
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim().ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);
        return new Layer(
            SupportsTools: caps.Contains("tools"),
            SupportsVision: caps.Contains("vision"),
            SupportsAudioInput: caps.Contains("audio") || caps.Contains("audio_input"),
            SupportsAudioOutput: caps.Contains("audio_output"),
            SupportsDocuments: caps.Contains("documents") || caps.Contains("files"),
            ReasoningEfforts: caps.Contains("thinking")
                ? [ReasoningEffort.Low]
                : []);
    }

    private static List<CatalogRule> LoadCatalog()
    {
        try
        {
            var asm = typeof(ModelExecutionProfileResolver).Assembly;
            using var stream = asm.GetManifestResourceStream(
                "OpenWebUI.Infrastructure.Services.model-capabilities.json");
            if (stream is null)
            {
                return [];
            }
            using var doc = JsonDocument.Parse(stream);
            var rules = new List<CatalogRule>();
            if (!doc.RootElement.TryGetProperty("rules", out var arr))
            {
                return rules;
            }
            foreach (var el in arr.EnumerateArray())
            {
                var provider = el.GetProperty("provider").GetString() ?? string.Empty;
                var pattern = el.GetProperty("pattern").GetString() ?? string.Empty;
                if (provider.Length == 0 || pattern.Length == 0)
                {
                    continue;
                }
                var capabilities = el.TryGetProperty("capabilities", out var caps)
                    && caps.ValueKind == JsonValueKind.Array
                    ? caps.EnumerateArray().Select(c => c.GetString() ?? string.Empty).ToArray()
                    : [];
                var facts = Merge(FromCapabilities(capabilities), ParseLayer(el));
                rules.Add(new CatalogRule(provider, pattern, facts));
            }
            return rules;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException)
        {
            return [];
        }
    }

    private static Layer ParseLayer(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object)
        {
            return new Layer();
        }
        return new Layer(
            SupportsTools: Bool(el, "supportsTools"),
            SupportsParallelToolCalls: Bool(el, "supportsParallelToolCalls"),
            SupportsStreaming: Bool(el, "supportsStreaming"),
            SupportsVision: Bool(el, "supportsVision"),
            SupportsAudioInput: Bool(el, "supportsAudioInput"),
            SupportsAudioOutput: Bool(el, "supportsAudioOutput"),
            SupportsDocuments: Bool(el, "supportsDocuments"),
            ContextWindowTokens: PositiveInt(el, "contextWindowTokens"),
            MaxOutputTokens: PositiveInt(el, "maxOutputTokens"),
            ReasoningEfforts: ParseReasoningEfforts(el),
            StructuredOutput: ParseStructuredOutput(el),
            PromptCache: ParsePromptCache(el),
            SupportsProviderNativeCompaction: Bool(el, "supportsProviderNativeCompaction"));
    }

    private static bool? Bool(JsonElement el, string property) =>
        el.TryGetProperty(property, out var value)
        && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private static int? PositiveInt(JsonElement el, string property) =>
        el.TryGetProperty(property, out var value)
        && value.TryGetInt32(out var number) && number > 0
            ? number
            : null;

    private static HashSet<ReasoningEffort>? ParseReasoningEfforts(JsonElement el)
    {
        if (!el.TryGetProperty("reasoningEfforts", out var value)
            || value.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        var efforts = new HashSet<ReasoningEffort>();
        foreach (var item in value.EnumerateArray())
        {
            if (TryParseReasoningEffort(item.GetString(), out var effort))
            {
                efforts.Add(effort);
            }
        }
        return efforts.Count == 0 ? null : efforts;
    }

    private static StructuredOutputMode? ParseStructuredOutput(JsonElement el) =>
        el.TryGetProperty("structuredOutput", out var value)
        && TryParseStructuredOutput(value.GetString(), out var mode)
            ? mode
            : null;

    private static PromptCacheMode? ParsePromptCache(JsonElement el) =>
        el.TryGetProperty("promptCacheMode", out var value)
        && TryParsePromptCache(value.GetString(), out var mode)
            ? mode
            : null;

    private static string NormalizeEnum(string? value) =>
        (value ?? string.Empty).Trim().ToLowerInvariant()
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace("_", string.Empty, StringComparison.Ordinal);

    private static bool TryParsePromptCache(string? value, out PromptCacheMode mode)
    {
        mode = NormalizeEnum(value) switch
        {
            "unknown" => PromptCacheMode.Unknown,
            "disabled" => PromptCacheMode.Disabled,
            "clientcontrolled" => PromptCacheMode.ClientControlled,
            "providermanaged" => PromptCacheMode.ProviderManaged,
            _ => (PromptCacheMode)(-1),
        };
        return Enum.IsDefined(mode);
    }

    private static bool TryParseStructuredOutput(string? value, out StructuredOutputMode mode)
    {
        mode = NormalizeEnum(value) switch
        {
            "unsupported" => StructuredOutputMode.Unsupported,
            "providernativejsonschema" => StructuredOutputMode.ProviderNativeJsonSchema,
            "providernativejsonobject" => StructuredOutputMode.ProviderNativeJsonObject,
            "localvalidationonly" => StructuredOutputMode.LocalValidationOnly,
            _ => (StructuredOutputMode)(-1),
        };
        return Enum.IsDefined(mode);
    }

    private static bool TryParseReasoningEffort(string? value, out ReasoningEffort effort)
    {
        effort = NormalizeEnum(value) switch
        {
            "none" => ReasoningEffort.None,
            "low" => ReasoningEffort.Low,
            "medium" => ReasoningEffort.Medium,
            "high" => ReasoningEffort.High,
            "xhigh" => ReasoningEffort.XHigh,
            "max" => ReasoningEffort.Max,
            _ => (ReasoningEffort)(-1),
        };
        return Enum.IsDefined(effort);
    }
}
