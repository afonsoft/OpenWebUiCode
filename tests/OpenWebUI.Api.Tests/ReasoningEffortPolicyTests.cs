using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261225-reasoning-baseline RF-001: decisão pura de esforço
/// normalizado, independente do transporte do provider.
/// </summary>
[TestFixture]
public class ReasoningEffortPolicyTests
{
    [Test]
    public void Normalize_CaseInsensitive_Exato()
    {
        // Covers AC-01: effort em caixa mista normaliza para o valor canônico.
        var decision = ReasoningEffortPolicy.Normalize(
            " HIGH ", Profile(ReasoningEffort.Low, ReasoningEffort.Medium, ReasoningEffort.High),
            exactOnly: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Status, Is.EqualTo(ReasoningEffortDecisionStatus.Exact));
            Assert.That(decision.Effective, Is.EqualTo(ReasoningEffort.High));
            Assert.That(decision.CanonicalValue, Is.EqualTo("high"));
        }
    }


    [Test]
    public void Normalize_XHighSemSuporte_DegradaHigh()
    {
        // Covers AC-02: xhigh degrada para o nível positivo suportado mais próximo abaixo.
        var decision = ReasoningEffortPolicy.Normalize(
            "xhigh", Profile(ReasoningEffort.Low, ReasoningEffort.Medium, ReasoningEffort.High),
            exactOnly: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Status, Is.EqualTo(ReasoningEffortDecisionStatus.Degraded));
            Assert.That(decision.Requested, Is.EqualTo(ReasoningEffort.XHigh));
            Assert.That(decision.Effective, Is.EqualTo(ReasoningEffort.High));
            Assert.That(decision.Reason, Is.EqualTo("nearest_lower"));
        }
    }

    [Test]
    public void Normalize_XHighSemSuporteExactOnly_Omite()
    {
        // Covers AC-03: exact-only não degrada — omite o controle.
        var decision = ReasoningEffortPolicy.Normalize(
            "xhigh", Profile(ReasoningEffort.Low, ReasoningEffort.Medium, ReasoningEffort.High),
            exactOnly: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Status, Is.EqualTo(ReasoningEffortDecisionStatus.Dropped));
            Assert.That(decision.Effective, Is.Null);
            Assert.That(decision.Reason, Is.EqualTo("unsupported"));
        }
    }

    [Test]
    public void Normalize_Invalido_OmiteSemFabricar()
    {
        // Covers AC-04: valor inválido nunca é serializado.
        var decision = ReasoningEffortPolicy.Normalize(
            "turbo", Profile(ReasoningEffort.High), exactOnly: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Status, Is.EqualTo(ReasoningEffortDecisionStatus.Invalid));
            Assert.That(decision.Effective, Is.Null);
            Assert.That(decision.CanonicalValue, Is.Null);
        }
    }

    [Test]
    public void Normalize_PerfilVazio_EhUnknown()
    {
        // Covers RF-001: perfil sem evidência não fabrica suporte.
        var decision = ReasoningEffortPolicy.Normalize(
            "low", Profile(), exactOnly: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Status, Is.EqualTo(ReasoningEffortDecisionStatus.Dropped));
            Assert.That(decision.Reason, Is.EqualTo("unknown"));
        }
    }

    [Test]
    public void Normalize_NoneNaoUpgradeParaPositivo()
    {
        // Covers RF-001: none nunca vira um nível positivo por degradação.
        var decision = ReasoningEffortPolicy.Normalize(
            "none", Profile(ReasoningEffort.Low), exactOnly: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Status, Is.EqualTo(ReasoningEffortDecisionStatus.Dropped));
            Assert.That(decision.Effective, Is.Null);
        }
    }

    private static ModelExecutionProfile Profile(params ReasoningEffort[] efforts) =>
        new("conn", "model", "openai", null, null, true, true, true,
            false, false, false, false, efforts.ToHashSet(),
            StructuredOutputMode.Unsupported, PromptCacheMode.Unknown,
            false, "override");
}
