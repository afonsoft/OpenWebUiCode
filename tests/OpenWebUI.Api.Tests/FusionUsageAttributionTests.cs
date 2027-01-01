using System.Text.Json;
using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261229-fusion-dynamic-routing RF-008 (fatia I1): atribuição de
/// uso por leaf/step — campos aditivos modelId/cachedTokens/cacheWriteTokens
/// com compatibilidade retroativa de snapshots antigos.
/// </summary>
[TestFixture]
public sealed class FusionUsageAttributionTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Test]
    public void SnapshotAntigo_SemCamposNovos_DeserializaComNulls()
    {
        // Formato pré-RF-008: apenas os 4 contadores originais.
        const string legacy = """{"step":2,"promptTokens":10,"completionTokens":5,"reasoningTokens":null}""";
        var usage = JsonSerializer.Deserialize<StepUsage>(legacy, Web);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(usage, Is.Not.Null);
            Assert.That(usage!.PromptTokens, Is.EqualTo(10));
            Assert.That(usage.ModelId, Is.Null);
            Assert.That(usage.CachedTokens, Is.Null);
            Assert.That(usage.CacheWriteTokens, Is.Null);
        }
    }

    [Test]
    public void CamposNovos_SobrevivemAoRoundtrip()
    {
        var original = new StepUsage(3, 100, 40, 8,
            ModelId: "anthropic/claude-sonnet-4#high",
            CachedTokens: 70, CacheWriteTokens: 12);
        var json = JsonSerializer.Serialize(original, Web);
        var back = JsonSerializer.Deserialize<StepUsage>(json, Web);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(back!.ModelId, Is.EqualTo("anthropic/claude-sonnet-4#high"),
                "variante exata do candidato preservada");
            Assert.That(back.CachedTokens, Is.EqualTo(70));
            Assert.That(back.CacheWriteTokens, Is.EqualTo(12));
            Assert.That(back.PromptTokens, Is.EqualTo(100),
                "contadores crus nunca substituídos");
        }
    }

    [Test]
    public void CheckpointAntigo_ComListaDeStepsLegacy_Deserializa()
    {
        const string legacy = """
            {"round":2,"messages":[],"toolMessages":[],"stepCount":2,
             "stepUsages":[{"step":1,"promptTokens":5,"completionTokens":2,"reasoningTokens":null}],
             "emptyRounds":0,"lengthContinuations":0,"continuedAnswer":"","pendingTodos":0}
            """;
        var cp = JsonSerializer.Deserialize<RunLoopCheckpoint>(legacy, Web);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cp, Is.Not.Null);
            Assert.That(cp!.StepUsages, Has.Count.EqualTo(1));
            Assert.That(cp.StepUsages[0].ModelId, Is.Null);
        }
    }
}
