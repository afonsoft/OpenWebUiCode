using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace OpenWebUI.Api.Completions;

/// <summary>Perfil pequeno e composicional de prompt por família/modelo.</summary>
public sealed record ModelPromptProfile(
    string Id,
    string DisplayName,
    string? Provider,
    string? ModelPattern,
    int Priority,
    IReadOnlyList<string> Modules);

/// <summary>
/// Resolve variantes opt-in de prompt por modelo (SPEC-20261128-model-prompt-variants).
/// Perfis são heurísticas públicas/conservadoras, não cópia de prompts proprietários.
/// </summary>
public static class ModelPromptProfiles
{
    /// <summary>Feature flag global das variantes.</summary>
    public const string EnabledKey = "OpenWebUI:PromptVariants:Enabled";
    /// <summary>Override explícito de perfil.</summary>
    public const string ExplicitKey = "OpenWebUI:PromptProfile";
    /// <summary>Providers separados por ';' ou ',' para os quais variants ficam desativadas.</summary>
    public const string DisabledProvidersKey = "OpenWebUI:PromptVariants:DisabledProviders";

    /// <summary>Catálogo determinístico inicial: strong tool-use e fallback conservador.</summary>
    public static readonly IReadOnlyList<ModelPromptProfile> Catalog =
    [
        new("strong-tools", "Strong tool-use", null,
            "(^|/)(gpt-5|o[34]|claude-(opus|sonnet)|gemini-2\\.5|qwen3-coder|deepseek-v3)",
            100, ["model-strong-tools.md"]),
        new("conservative", "Conservative fallback", null, ".*",
            0, ["model-conservative.md"]),
    ];

    /// <summary>Fallback conservador usado quando não há match específico.</summary>
    public static ModelPromptProfile Fallback => Catalog[^1];

    /// <summary>
    /// Resolve por override explícito, depois por provider/modelo, com fallback
    /// conservador. Master flag desligada devolve null — composição byte-equivalente.
    /// </summary>
    public static ModelPromptProfile? Resolve(
        string? provider, string? model, IConfiguration config)
    {
        if (!config.GetValue(EnabledKey, false))
        {
            return null;
        }
        var effectiveProvider = Normalize(provider) ?? ProviderFromModel(model);
        if (effectiveProvider is not null && IsDisabledProvider(config, effectiveProvider))
        {
            return null;
        }

        var explicitId = Normalize(config[ExplicitKey]);
        if (explicitId is not null)
        {
            return Catalog.FirstOrDefault(p =>
                string.Equals(p.Id, explicitId, StringComparison.OrdinalIgnoreCase)) ?? Fallback;
        }

        var haystack = $"{effectiveProvider}/{Normalize(model) ?? string.Empty}";
        return Catalog
            .Where(p => p.Provider is null
                || string.Equals(p.Provider, effectiveProvider, StringComparison.OrdinalIgnoreCase))
            .Where(p => p.ModelPattern is not null
                && Regex.IsMatch(haystack, p.ModelPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    RegexDefaults.MatchTimeout))
            .OrderByDescending(p => p.Priority)
            .ThenBy(p => p.Id, StringComparer.Ordinal)
            .FirstOrDefault() ?? Fallback;
    }

    /// <summary>
    /// Verifica se desabilitado provedor atende à condição esperada.
    /// </summary>
    private static bool IsDisabledProvider(IConfiguration config, string provider)
    {
        var raw = config[DisabledProvidersKey];
        return raw?.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(p => string.Equals(p, provider, StringComparison.OrdinalIgnoreCase)) == true;
    }

    /// <summary>
    /// Retorna os dados de provedor from modelo.
    /// </summary>
    private static string? ProviderFromModel(string? model)
    {
        var normalized = Normalize(model);
        var slash = normalized?.IndexOf('/') ?? -1;
        return slash > 0 ? normalized![..slash] : null;
    }

    /// <summary>
    /// Normaliza o valor informado.
    /// </summary>
    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();
}
