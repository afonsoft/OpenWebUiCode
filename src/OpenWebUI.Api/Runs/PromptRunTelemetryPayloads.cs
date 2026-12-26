using System.Text;
using OpenWebUI.Infrastructure.Services;
using OpenWebUI.Infrastructure.SystemPrompt;

namespace OpenWebUI.Api.Runs;

/// <summary>
/// Payloads internos dos eventos de medição de prompt/cache. Eles carregam
/// apenas metadata estrutural, contadores e hashes — nunca conteúdo do prompt,
/// do usuário ou do provider.
/// </summary>
internal static class PromptRunTelemetryPayloads
{
    /// <summary>Constrói o payload versionado do manifesto de composição.</summary>
    public static object Manifest(PromptCompositionDiagnostics diagnostics) => new
    {
        version = 2,
        budget = new
        {
            chars = diagnostics.BudgetChars,
            status = diagnostics.BudgetStatus is { } status
                ? MachineName(status)
                : "unknown",
            originalChars = diagnostics.OriginalChars,
            allocatedChars = diagnostics.AllocatedChars,
            enforced = diagnostics.BudgetEnforced,
            contextWindowTokens = diagnostics.BudgetContextWindowTokens,
            modelWindowKnown = diagnostics.BudgetModelWindowKnown,
            toolSchemaTokens = diagnostics.BudgetToolSchemaTokens,
            mediaTokens = diagnostics.BudgetMediaTokens,
            outputReserveTokens = diagnostics.BudgetOutputReserveTokens,
            safetyMarginTokens = diagnostics.BudgetSafetyMarginTokens,
            conversationReserveTokens = diagnostics.BudgetConversationReserveTokens,
            maxSharePercent = diagnostics.BudgetMaxSharePercent,
        },
        system = new
        {
            stableChars = diagnostics.StableChars,
            dynamicChars = diagnostics.DynamicChars,
            totalChars = diagnostics.TotalSystemChars,
            estimatedTokens = diagnostics.EstimatedSystemPromptTokens,
            tokenEstimator = diagnostics.TokenEstimator,
            stablePrefixHash = diagnostics.StablePrefixHash,
            dynamicSuffixHash = diagnostics.DynamicSuffixHash,
        },
        sections = diagnostics.Sections.Select(s => new
        {
            contributorId = s.ContributorId,
            cacheTier = MachineName(s.CacheTier),
            trust = MachineName(s.Trust),
            priority = MachineName(s.Priority),
            chars = s.OriginalChars,
            allocatedChars = s.AllocatedChars,
            estimatedTokens = ContextTokens.Estimate(s.OriginalChars),
            hash = s.ContentHash,
            allocationDecision = MachineName(s.Decision),
            allocationReason = MachineName(s.Reason),
            truncationReason = s.Decision is PromptAllocationDecision.TruncatedTail
                or PromptAllocationDecision.TruncatedMiddle
                    ? MachineName(s.Reason)
                    : null,
        }).ToList(),
    };

    /// <summary>Constrói telemetria exata de cache de um step do provider.</summary>
    public static object CacheTelemetry(int round, ProviderUsage? usage)
    {
        var reported = usage is not null
            && (usage.CachedTokens is not null || usage.CacheWriteTokens is not null);
        return new
        {
            round,
            outcome = reported ? "reported" : "unknown",
            cacheReadInputTokens = usage?.CachedTokens,
            cacheCreationInputTokens = usage?.CacheWriteTokens,
        };
    }

    private static string MachineName<T>(T value) where T : struct, Enum
    {
        var name = value.ToString();
        var builder = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            if (i > 0 && char.IsUpper(name[i]))
            {
                builder.Append('_');
            }
            builder.Append(char.ToLowerInvariant(name[i]));
        }
        return builder.ToString();
    }
}
