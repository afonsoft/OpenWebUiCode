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
            TokenEstimator: "chars_div_4_ceiling",
            StablePrefixHash: null,
            DynamicSuffixHash: "39237827424411a63b11f929ab87077f2b11764fd2d777865847fa2cfe8006d5");

        var payload = PromptRunTelemetryPayloads.Manifest(diagnostics);
        var serialized = JsonSerializer.Serialize(payload);
        using var doc = JsonDocument.Parse(serialized);
        var root = doc.RootElement;
        var section = root.GetProperty("sections")[0];

        Assert.Multiple(() =>
        {
            Assert.That(root.GetProperty("version").GetInt32(), Is.EqualTo(1));
            Assert.That(root.GetProperty("system").GetProperty("tokenEstimator").GetString(),
                Is.EqualTo("chars_div_4_ceiling"));
            Assert.That(section.GetProperty("contributorId").GetString(),
                Is.EqualTo("secret-contributor"));
            Assert.That(section.GetProperty("cacheTier").GetString(), Is.EqualTo("dynamic"));
            Assert.That(section.GetProperty("trust").GetString(),
                Is.EqualTo("workspace_untrusted"));
            Assert.That(section.GetProperty("priority").GetString(),
                Is.EqualTo("memory_and_skills"));
            Assert.That(section.GetProperty("chars").GetInt32(), Is.EqualTo(10));
            Assert.That(section.GetProperty("estimatedTokens").GetInt32(), Is.EqualTo(3));
            Assert.That(section.GetProperty("allocationDecision").GetString(),
                Is.EqualTo("truncated_tail"));
            Assert.That(section.GetProperty("allocationReason").GetString(),
                Is.EqualTo("budget_exhausted"));
            Assert.That(section.GetProperty("truncationReason").GetString(),
                Is.EqualTo("budget_exhausted"));
            Assert.That(serialized, Does.Not.Contain(sentinel));
        });
    }

    // Covers RF-004/AC-04: ausência de usage/cache é unknown, nunca zero.
    [Test]
    public void CachePayload_SemUsage_UnknownSemZeros()
    {
        var payload = PromptRunTelemetryPayloads.CacheTelemetry(round: 2, usage: null);
        var serialized = JsonSerializer.Serialize(payload);
        using var doc = JsonDocument.Parse(serialized);
        var root = doc.RootElement;

        Assert.Multiple(() =>
        {
            Assert.That(root.GetProperty("round").GetInt32(), Is.EqualTo(2));
            Assert.That(root.GetProperty("outcome").GetString(), Is.EqualTo("unknown"));
            Assert.That(root.GetProperty("cacheReadInputTokens").ValueKind,
                Is.EqualTo(JsonValueKind.Null));
            Assert.That(root.GetProperty("cacheCreationInputTokens").ValueKind,
                Is.EqualTo(JsonValueKind.Null));
        });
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

        Assert.Multiple(() =>
        {
            Assert.That(root.GetProperty("outcome").GetString(), Is.EqualTo("reported"));
            Assert.That(root.GetProperty("cacheReadInputTokens").GetInt32(), Is.EqualTo(11));
            Assert.That(root.GetProperty("cacheCreationInputTokens").ValueKind,
                Is.EqualTo(JsonValueKind.Null));
        });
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

        Assert.Multiple(() =>
        {
            Assert.That(root.GetProperty("round").GetInt32(), Is.EqualTo(3));
            Assert.That(root.GetProperty("outcome").GetString(), Is.EqualTo("reported"));
            Assert.That(root.GetProperty("cacheReadInputTokens").GetInt32(), Is.EqualTo(7));
            Assert.That(root.GetProperty("cacheCreationInputTokens").GetInt32(), Is.EqualTo(5));
        });
    }
}
