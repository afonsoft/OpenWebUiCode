using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Estado de roteamento compartilhado (SPEC-20261229-fusion-dynamic-routing
/// — fatia G1): inicialização, transições de switch, contadores por leaf,
/// fingerprint e consistência com o espelho legado.
/// </summary>
[TestFixture]
public class FusionRoutingStateTests
{
    private static readonly string[] Leaders = ["auto/l1", "auto/l2"];
    private static readonly string[] Sidekicks = ["auto/s1"];

    [Test]
    public void Initialize_PrimeiroLeafDaCadeiaEhOLeaderPrincipal()
    {
        var state = FusionRoutingStateStore.Initialize(Leaders, Sidekicks);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.ActiveLeaf, Is.EqualTo("auto/l1"));
            Assert.That(state.Role, Is.EqualTo("leader"));
            Assert.That(state.DeclaredIndex, Is.EqualTo(0));
            Assert.That(state.DynamicPosition, Is.EqualTo(0));
            Assert.That(state.CooldownUntilRound, Is.Null);
            Assert.That(state.FailureCounts, Is.Empty);
            Assert.That(state.ChainFingerprint, Has.Length.EqualTo(16));
        }
    }

    [Test]
    public void Roundtrip_SerializeParse_PreservaEstado()
    {
        var state = FusionRoutingStateStore.Initialize(Leaders, Sidekicks);
        var json = FusionRoutingStateStore.Serialize(state);

        Assert.That(FusionRoutingStateStore.TryDeserialize(json, out var parsed), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed!.ActiveLeaf, Is.EqualTo(state.ActiveLeaf));
            Assert.That(parsed.ChainFingerprint, Is.EqualTo(state.ChainFingerprint));
        }
        Assert.That(FusionRoutingStateStore.TryDeserialize("{invalid", out _), Is.False);
        Assert.That(
            FusionRoutingStateStore.TryDeserialize("""{"version":99}""", out _), Is.False);
    }

    [Test]
    public void Switch_LeafNovo_ZeraHistereseEAplicaCooldown()
    {
        var state = FusionRoutingStateStore.TickRound(
            FusionRoutingStateStore.TickRound(
                FusionRoutingStateStore.Initialize(Leaders, Sidekicks)));

        var switched = FusionRoutingStateStore.Switch(
            state, "auto/s1", "sidekick", 0, 2, cooldownUntilRound: 5);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(switched.ActiveLeaf, Is.EqualTo("auto/s1"));
            Assert.That(switched.Role, Is.EqualTo("sidekick"));
            Assert.That(switched.RoundsSinceLastSwitch, Is.EqualTo(0));
            Assert.That(switched.CooldownUntilRound, Is.EqualTo(5));
            Assert.That(switched.DynamicPosition, Is.EqualTo(2));
        }
    }

    [Test]
    public void RegisterFailure_ContadoresPorLeaf_Acumulam()
    {
        var state = FusionRoutingStateStore.Initialize(Leaders, Sidekicks);
        state = FusionRoutingStateStore.RegisterFailure(state, "auto/l1");
        state = FusionRoutingStateStore.RegisterFailure(state, "auto/l1");
        state = FusionRoutingStateStore.RegisterFailure(state, "auto/l2");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.FailureCounts["auto/l1"], Is.EqualTo(2));
            Assert.That(state.FailureCounts["auto/l2"], Is.EqualTo(1));
        }
    }

    [Test]
    public void IsConsistent_EspelhoDivergenteOuFingerprintInvalido_Reprova()
    {
        var chain = FusionModelRef.EffectiveChain(Leaders, Sidekicks);
        var state = FusionRoutingStateStore.Initialize(Leaders, Sidekicks);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FusionRoutingStateStore.IsConsistent(state, "auto/l1", chain), Is.True);
            Assert.That(FusionRoutingStateStore.IsConsistent(state, null, chain), Is.True);
            Assert.That(FusionRoutingStateStore.IsConsistent(state, "auto/l2", chain), Is.False);
            Assert.That(
                FusionRoutingStateStore.IsConsistent(state, "auto/l1", ["auto/outro"]),
                Is.False);
        }
    }

    [Test]
    public void TickRound_AvançaHistereseSemTocarCooldown()
    {
        var state = FusionRoutingStateStore.Initialize(Leaders, Sidekicks);
        var ticked = FusionRoutingStateStore.TickRound(state);
        Assert.That(ticked.RoundsSinceLastSwitch,
            Is.EqualTo(state.RoundsSinceLastSwitch + 1));
    }
}
