using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Plano estrutural herdado por runs filhas
/// (SPEC-20261229-fusion-dynamic-routing RF-004 — fatia F1): builder
/// puro do documento <c>r:{run}:fusion.plan</c>.
/// </summary>
[TestFixture]
public class FusionChildPlanTests
{
    [Test]
    public void Build_RefExplicitaDoFilho_VenceComoExplicit()
    {
        var plan = FusionChildPlanBuilder.Build(
            "fusion:auto/l1,auto/l2>auto/s1", "fusion:auto/p1>auto/p2", null,
            FusionRouterMode.Balanced)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.Candidates, Has.Count.EqualTo(3));
            Assert.That(plan.Candidates[0].Model, Is.EqualTo("auto/l1"));
            Assert.That(plan.Candidates[0].Role, Is.EqualTo("leader"));
            Assert.That(plan.Candidates[0].DeclaredIndex, Is.EqualTo(0));
            Assert.That(plan.Source, Is.EqualTo("explicit_fusion"));
            Assert.That(plan.RouterMode, Is.EqualTo("balanced"));
            Assert.That(plan.Candidates[1].DeclaredIndex, Is.EqualTo(1));
            Assert.That(plan.Candidates[2].Role, Is.EqualTo("sidekick"));
        }
    }

    // O routerMode é da composição — herdado do plano do pai mesmo
    /// quando o modo re-resolvido do filho seria off (modelo folha).
    [Test]
    public void Build_PlanoDoPai_ReemitidoComSourceInherited()
    {
        var pai = FusionChildPlanBuilder.Build(
            "fusion:auto/l1>auto/s1", null, null, FusionRouterMode.Economy)!;
        var json = FusionChildPlanBuilder.Serialize(pai);

        var filho = FusionChildPlanBuilder.Build(
            null, "fake:plain", json, FusionRouterMode.Off)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(filho.Candidates, Has.Count.EqualTo(2));
            Assert.That(filho.Source, Is.EqualTo("inherited_fusion"));
            Assert.That(filho.RouterMode, Is.EqualTo("economy"));
            Assert.That(filho.Candidates[0].Model, Is.EqualTo("auto/l1"));
            Assert.That(filho.Candidates[1].Role, Is.EqualTo("sidekick"));
        }
    }

    [Test]
    public void Build_RefFusionDoPaiSemPlano_HerdeComoInherited()
    {
        var plan = FusionChildPlanBuilder.Build(
            null, "fusion:auto/l1,auto/l2>auto/s1,auto/s2", null,
            FusionRouterMode.Balanced)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.Candidates, Has.Count.EqualTo(4));
            Assert.That(plan.Source, Is.EqualTo("inherited_fusion"));
            Assert.That(plan.Candidates.Select(c => c.Model),
                Is.EqualTo((string[])["auto/l1", "auto/l2", "auto/s1", "auto/s2"]));
        }
    }

    [Test]
    public void Build_SemComposicao_RetornaNull()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                FusionChildPlanBuilder.Build(null, "fake:1", null, FusionRouterMode.Off),
                Is.Null);
            Assert.That(
                FusionChildPlanBuilder.Build(null, null, null, FusionRouterMode.Off),
                Is.Null);
            Assert.That(
                FusionChildPlanBuilder.Build("fake:1", "fake:2", null, FusionRouterMode.Off),
                Is.Null);
            Assert.That(
                FusionChildPlanBuilder.Build(null, "fake:plain", "{invalid json", FusionRouterMode.Off),
                Is.Null);
        }
    }

    [Test]
    public void Roundtrip_SerializeParse_PreservaDocumento()
    {
        var plan = FusionChildPlanBuilder.Build(
            "fusion:auto/l1>auto/s1", null, null, FusionRouterMode.Quality)!;
        var json = FusionChildPlanBuilder.Serialize(plan);

        Assert.That(FusionChildPlanBuilder.TryDeserialize(json, out var parsed), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed!.Version, Is.EqualTo(FusionChildPlanDocument.CurrentVersion));
            Assert.That(parsed.Candidates, Has.Count.EqualTo(2));
            Assert.That(parsed.Candidates[0].Model, Is.EqualTo("auto/l1"));
            Assert.That(parsed.RouterMode, Is.EqualTo("quality"));
        }
        Assert.That(
            FusionChildPlanBuilder.TryDeserialize(
                """{"version":99,"candidates":[]}""", out _), Is.False);
        Assert.That(
            FusionChildPlanBuilder.TryDeserialize(
                """{"version":1,"source":"legacy","candidates":[]}""", out _), Is.False);
    }
}
