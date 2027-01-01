using System.Collections.Immutable;
using OpenWebUI.Api.Runs;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Testes puros da sequência role-aware de fallback técnico
/// (SPEC-20261229-fusion-dynamic-routing RF-005/G4): ordem declarada por
/// role, exclusão de esgotados, leadersOnly em trabalho crítico e
/// equivalência linear quando nunca houve dynamic switch.
/// </summary>
[TestFixture]
public class FusionRoleAwareFallbackTests
{
    private static readonly string[] Leaders = ["l1", "l2"];
    private static readonly string[] Sidekicks = ["s1", "s2"];

    // Chain efetiva: l1(0), l2(1), s1(2), s2(3).

    [Test]
    public void SemSwitch_LeaderInicialFalha_EquivalenteALinear()
    {
        // l1 falha: próximo é l2 (mesmo role, ordem declarada) — igual à
        // ordem linear da ref leaders→sidekicks.
        var seq = ChatRunExecutor.ComputeRoleAwareFallbackSequence(
            Leaders, Sidekicks, "l1", ImmutableDictionary<string, int>.Empty, leadersOnly: false);
        Assert.That(seq, Is.EqualTo((int[])[1, 2, 3]));
    }

    [Test]
    public void SemSwitch_SegundoLeaderFalha_CaiParaSidekicksNaOrdem()
    {
        var falhas = new Dictionary<string, int> { ["l1"] = 1 };
        var seq = ChatRunExecutor.ComputeRoleAwareFallbackSequence(
            Leaders, Sidekicks, "l2", falhas, leadersOnly: false);
        // l1 esgotado fica de fora; restam os sidekicks na ordem declarada.
        Assert.That(seq, Is.EqualTo((int[])[2, 3]));
    }

    // Exemplo obrigatório da SPEC: run low/medium rebaixada para s1 — se s1
    // falha tecnicamente, s2 e depois leaders não esgotados são elegíveis,
    // mesmo aparecendo antes de s1 na ref original.
    [Test]
    public void RebaixadoParaSidekick_FalhaDoSidekick_S2AntesDeLeaders()
    {
        var seq = ChatRunExecutor.ComputeRoleAwareFallbackSequence(
            Leaders, Sidekicks, "s1", ImmutableDictionary<string, int>.Empty, leadersOnly: false);
        Assert.That(seq, Is.EqualTo((int[])[3, 0, 1]),
            "mesmo role primeiro (s2), depois leaders não esgotados");
    }

    [Test]
    public void LeafEsgotado_NuncaVoltaParaSequencia()
    {
        var falhas = new Dictionary<string, int> { ["s2"] = 2, ["l1"] = 1 };
        var seq = ChatRunExecutor.ComputeRoleAwareFallbackSequence(
            Leaders, Sidekicks, "s1", falhas, leadersOnly: false);
        Assert.That(seq, Is.EqualTo((int[])[1]),
            "s2 e l1 esgotados — só l2 resta");
    }

    [Test]
    public void TrabalhoCritico_NuncaCaiParaSidekick()
    {
        var seq = ChatRunExecutor.ComputeRoleAwareFallbackSequence(
            Leaders, Sidekicks, "l1", ImmutableDictionary<string, int>.Empty, leadersOnly: true);
        Assert.That(seq, Is.EqualTo((int[])[1]),
            "sequência high/critical só inclui leaders");
    }

    [Test]
    public void TrabalhoCritico_LeaderEsgotado_SequenciaVazia()
    {
        var falhas = new Dictionary<string, int> { ["l2"] = 1 };
        var seq = ChatRunExecutor.ComputeRoleAwareFallbackSequence(
            Leaders, Sidekicks, "l1", falhas, leadersOnly: true);
        Assert.That(seq, Is.Empty,
            "sem leader compatível restante a run esgota — nunca downgrade");
    }

    [Test]
    public void LeafAtualElegivelMesmoSemFalhaRegistrada_EExcluido()
    {
        // O leaf corrente acabou de falhar — mesmo antes do registro ele
        // não pode ser o próximo candidato.
        var seq = ChatRunExecutor.ComputeRoleAwareFallbackSequence(
            Leaders, Sidekicks, "l2", ImmutableDictionary<string, int>.Empty, leadersOnly: false);
        Assert.That(seq, Does.Not.Contain(1));
    }
}
