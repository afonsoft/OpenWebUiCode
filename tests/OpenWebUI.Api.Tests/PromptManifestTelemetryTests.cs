using System.Text.Json;
using OpenWebUI.Api.Runs;
using OpenWebUI.Infrastructure.Services;
using OpenWebUI.Infrastructure.SystemPrompt;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261225-prompt-manifest-telemetry: contrato interno/versionado dos
/// eventos duráveis, sem conteúdo nem cache usage fabricado.
/// </summary>
[TestFixture]
public class PromptManifestTelemetryTests
{
    private const string EstimatorName = "chars_div_4_ceiling";
    // Covers RF-003/AC-03: manifesto serializa só metadata estrutural/hash.
    [Test]
    public void ManifestPayload_SecaoSensivel_EstruturalSemVazarConteudo()
    {
        const string sentinel = "SEGREDO-SENTINELA-NUNCA-COPIAR";
        var diagnostics = new PromptCompositionDiagnostics(
            BudgetChars: 32 * 1024,
            BudgetStatus: PromptBudgetStatus.Ok,
            OriginalChars: 10,
            AllocatedChars: 4,
            Sections:
            [
                new PromptSectionAllocation(
                    "secret-contributor", 0, 0,
                    PromptPriority.MemoryAndSkills, PromptTrustLevel.WorkspaceUntrusted,
                    PromptCacheTier.Dynamic, PromptAllocationDecision.TruncatedTail,
                    PromptAllocationReason.BudgetExhausted, 10, 4,
                    "39237827424411a63b11f929ab87077f2b11764fd2d777865847fa2cfe8006d5"),
            ],
            StableChars: 0,
            DynamicChars: 10,
            TotalSystemChars: 10,
            EstimatedSystemPromptTokens: 3,
            TokenEstimator: EstimatorName,
            StablePrefixHash: null,
            DynamicSuffixHash: "39237827424411a63b11f929ab87077f2b11764fd2d777865847fa2cfe8006d5");

        var payload = PromptRunTelemetryPayloads.Manifest(diagnostics);
        var serialized = JsonSerializer.Serialize(payload);
        using var doc = JsonDocument.Parse(serialized);
        var root = doc.RootElement;
        var section = root.GetProperty("sections")[0];
        var version = root.GetProperty("version").GetInt32();
        var tokenEstimator = root.GetProperty("system")
            .GetProperty("tokenEstimator").GetString();
        var contributorId = section.GetProperty("contributorId").GetString();
        var cacheTier = section.GetProperty("cacheTier").GetString();
        var trust = section.GetProperty("trust").GetString();
        var priority = section.GetProperty("priority").GetString();
        var chars = section.GetProperty("chars").GetInt32();
        var allocatedChars = section.GetProperty("allocatedChars").GetInt32();
        var estimatedTokens = section.GetProperty("estimatedTokens").GetInt32();
        var allocationDecision = section.GetProperty("allocationDecision").GetString();
        var allocationReason = section.GetProperty("allocationReason").GetString();
        var truncationReason = section.GetProperty("truncationReason").GetString();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(version, Is.EqualTo(2));
            Assert.That(tokenEstimator, Is.EqualTo("chars_div_4_ceiling"));
            Assert.That(contributorId, Is.EqualTo("secret-contributor"));
            Assert.That(cacheTier, Is.EqualTo("dynamic"));
            Assert.That(trust, Is.EqualTo("workspace_untrusted"));
            Assert.That(priority, Is.EqualTo("memory_and_skills"));
            Assert.That(chars, Is.EqualTo(10));
            Assert.That(allocatedChars, Is.EqualTo(4));
            Assert.That(estimatedTokens, Is.EqualTo(3));
            Assert.That(allocationDecision, Is.EqualTo("truncated_tail"));
            Assert.That(allocationReason, Is.EqualTo("budget_exhausted"));
            Assert.That(truncationReason, Is.EqualTo("budget_exhausted"));
            Assert.That(serialized, Does.Not.Contain(sentinel));
        }
    }

    // Covers SPEC-20261225-prompt-budget-enforcement RF-006: manifesto
    // expõe modo/input numérico do budget sem conteúdo de prompt.
    [Test]
    public void ManifestPayload_BudgetModelAware_EstruturalSemVazarConteudo()
    {
        const string sentinel = "CONTEUDO-SENSIVEL-NUNCA-COPIAR";
        var diagnostics = new PromptCompositionDiagnostics(
            BudgetChars: 4_608,
            BudgetStatus: PromptBudgetStatus.Ok,
            OriginalChars: 4_608,
            AllocatedChars: 4_608,
            Sections: [],
            StableChars: 0,
            DynamicChars: 4_608,
            TotalSystemChars: 4_608,
            EstimatedSystemPromptTokens: 1_152,
            TokenEstimator: EstimatorName,
            StablePrefixHash: null,
            DynamicSuffixHash: null,
            BudgetEnforced: true,
            BudgetContextWindowTokens: 32_000,
            BudgetModelWindowKnown: true,
            BudgetToolSchemaTokens: 4_096,
            BudgetMediaTokens: 16_000,
            BudgetOutputReserveTokens: 4_096,
            BudgetSafetyMarginTokens: 2_560,
            BudgetConversationReserveTokens: 4_096,
            BudgetMaxSharePercent: 25);

        var serialized = JsonSerializer.Serialize(
            PromptRunTelemetryPayloads.Manifest(diagnostics));
        using var doc = JsonDocument.Parse(serialized);
        var budget = doc.RootElement.GetProperty("budget");
        var version = doc.RootElement.GetProperty("version").GetInt32();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(version, Is.EqualTo(2));
            Assert.That(budget.GetProperty("enforced").GetBoolean(), Is.True);
            Assert.That(budget.GetProperty("contextWindowTokens").GetInt32(), Is.EqualTo(32_000));
            Assert.That(budget.GetProperty("modelWindowKnown").GetBoolean(), Is.True);
            Assert.That(budget.GetProperty("toolSchemaTokens").GetInt32(), Is.EqualTo(4_096));
            Assert.That(budget.GetProperty("mediaTokens").GetInt32(), Is.EqualTo(16_000));
            Assert.That(budget.GetProperty("outputReserveTokens").GetInt32(), Is.EqualTo(4_096));
            Assert.That(budget.GetProperty("safetyMarginTokens").GetInt32(), Is.EqualTo(2_560));
            Assert.That(budget.GetProperty("conversationReserveTokens").GetInt32(), Is.EqualTo(4_096));
            Assert.That(budget.GetProperty("maxSharePercent").GetInt32(), Is.EqualTo(25));
            Assert.That(serialized, Does.Not.Contain(sentinel));
        }
    }

    // Covers RF-004/AC-04: ausência de usage/cache é unknown, nunca zero.
    [Test]
    public void CachePayload_SemUsage_UnknownSemZeros()
    {
        var payload = PromptRunTelemetryPayloads.CacheTelemetry(round: 2, usage: null);
        var serialized = JsonSerializer.Serialize(payload);
        using var doc = JsonDocument.Parse(serialized);
        var root = doc.RootElement;
        var round = root.GetProperty("round").GetInt32();
        var outcome = root.GetProperty("outcome").GetString();
        var cacheReadKind = root.GetProperty("cacheReadInputTokens").ValueKind;
        var cacheWriteKind = root.GetProperty("cacheCreationInputTokens").ValueKind;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(round, Is.EqualTo(2));
            Assert.That(outcome, Is.EqualTo("unknown"));
            Assert.That(cacheReadKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(cacheWriteKind, Is.EqualTo(JsonValueKind.Null));
        }
    }

    // Covers RF-004 edge case: uma única direção reportada já é outcome
    // reported; a direção ausente permanece null.
    [Test]
    public void CachePayload_SomenteLeituraReportada_MantemEscritaNull()
    {
        var usage = new ProviderUsage(100, 20, CachedTokens: 11);

        var payload = PromptRunTelemetryPayloads.CacheTelemetry(round: 4, usage);
        var serialized = JsonSerializer.Serialize(payload);
        using var doc = JsonDocument.Parse(serialized);
        var root = doc.RootElement;
        var outcome = root.GetProperty("outcome").GetString();
        var cacheRead = root.GetProperty("cacheReadInputTokens").GetInt32();
        var cacheWriteKind = root.GetProperty("cacheCreationInputTokens").ValueKind;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.EqualTo("reported"));
            Assert.That(cacheRead, Is.EqualTo(11));
            Assert.That(cacheWriteKind, Is.EqualTo(JsonValueKind.Null));
        }
    }

    // Covers RF-004/AC-05: valores reportados pelo provider são copiados exatos.
    [Test]
    public void CachePayload_ComCacheReportado_CopiaValoresExatos()
    {
        var usage = new ProviderUsage(100, 20,
            ReasoningTokens: 3, CachedTokens: 7, CacheWriteTokens: 5);

        var payload = PromptRunTelemetryPayloads.CacheTelemetry(round: 3, usage);
        var serialized = JsonSerializer.Serialize(payload);
        using var doc = JsonDocument.Parse(serialized);
        var root = doc.RootElement;
        var round = root.GetProperty("round").GetInt32();
        var outcome = root.GetProperty("outcome").GetString();
        var cacheRead = root.GetProperty("cacheReadInputTokens").GetInt32();
        var cacheWrite = root.GetProperty("cacheCreationInputTokens").GetInt32();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(round, Is.EqualTo(3));
            Assert.That(outcome, Is.EqualTo("reported"));
            Assert.That(cacheRead, Is.EqualTo(7));
            Assert.That(cacheWrite, Is.EqualTo(5));
        }
    }
}
