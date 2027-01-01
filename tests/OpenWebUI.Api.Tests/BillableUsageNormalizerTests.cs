using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261229-fusion-dynamic-routing RF-008: normalização billable
/// provider-specific pinada pelas regras documentadas dos contratos.
/// </summary>
[TestFixture]
public sealed class BillableUsageNormalizerTests
{
    [Test]
    public void OpenAiShaped_CacheNuncaResomadoAoInput()
    {
        // OpenAI: cached_tokens é subconjunto de prompt_tokens — o input
        // billable é o prompt reportado, sem re-somar cache.
        var usage = new ProviderUsage(100, 40, CachedTokens: 60);
        var (input, output) = BillableUsageNormalizer.OpenAiShaped(usage);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(input, Is.EqualTo(100));
            Assert.That(output, Is.EqualTo(40));
        }
    }

    [Test]
    public void Anthropic_InputSomaTresBuckets()
    {
        // Anthropic Messages: input_tokens exclui cache_read/cache_creation —
        // o total billable de input é a soma das três buckets.
        var usage = new ProviderUsage(10, 20, CachedTokens: 70, CacheWriteTokens: 12);
        var (input, output) = BillableUsageNormalizer.Anthropic(usage);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(input, Is.EqualTo(92));
            Assert.That(output, Is.EqualTo(20),
                "output_tokens já é o total billable inclusivo");
        }
    }

    [Test]
    public void Anthropic_SemCache_InputIgualReportado()
    {
        var usage = new ProviderUsage(50, 20);
        var (input, _) = BillableUsageNormalizer.Anthropic(usage);
        Assert.That(input, Is.EqualTo(50));
    }

    [Test]
    public void Gemini_ThoughtsBillableEntramNoOutput()
    {
        // Gemini separa thoughts billable de candidates — o output billable
        // soma os dois; cached é subconjunto do prompt e não re-soma.
        var usage = new ProviderUsage(100, 30, ReasoningTokens: 25, CachedTokens: 40);
        var (input, output) = BillableUsageNormalizer.Gemini(usage);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(input, Is.EqualTo(100));
            Assert.That(output, Is.EqualTo(55));
        }
    }

    [Test]
    public void Gemini_SemThoughts_OutputIgualCandidates()
    {
        var usage = new ProviderUsage(100, 30);
        var (_, output) = BillableUsageNormalizer.Gemini(usage);
        Assert.That(output, Is.EqualTo(30));
    }
}
