namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// SPEC-20261229-fusion-dynamic-routing RF-008: normalização provider-specific
/// de uso billable. Regras pinadas pela SPEC e pela documentação oficial dos
/// contratos vigentes:
/// - OpenAI-shaped/Ollama: cached tokens são subconjunto do prompt total —
///   input billable é o prompt reportado, sem re-somar cache; output é o
///   completion reportado (reasoning incluso no contrato).
/// - Anthropic Messages: input_tokens EXCLUI cache_read/cache_creation —
///   input billable é a soma das três buckets; output_tokens já é o total.
/// - Gemini: cached é subconjunto do prompt; thoughts billable são separados
///   de candidates — output billable soma os dois quando reportados.
/// Sobreposição não comprovada degrada para null (cobertura parcial) em vez
/// de arriscar dupla contagem. Os contadores crus nunca são substituídos.
/// </summary>
public static class BillableUsageNormalizer
{
    /// <summary>Contrato OpenAI-shaped/Ollama: input billable = prompt
    /// reportado; output billable = completion reportado.</summary>
    public static (int? Input, int? Output) OpenAiShaped(ProviderUsage usage) =>
        (usage.PromptTokens, usage.CompletionTokens);

    /// <summary>Contrato Anthropic Messages: input billable = input_tokens
    /// + cache_read + cache_creation; output = output_tokens.</summary>
    public static (int? Input, int? Output) Anthropic(ProviderUsage usage) =>
        (usage.PromptTokens
            + (usage.CachedTokens ?? 0)
            + (usage.CacheWriteTokens ?? 0),
         usage.CompletionTokens);

    /// <summary>Contrato Gemini: input billable = prompt reportado (cached
    /// é subconjunto); output billable = candidates + thoughts quando o
    /// provider os separa — thoughts billable nunca são perdidos.</summary>
    public static (int? Input, int? Output) Gemini(ProviderUsage usage) =>
        (usage.PromptTokens,
         usage.CompletionTokens + (usage.ReasoningTokens ?? 0));
}
