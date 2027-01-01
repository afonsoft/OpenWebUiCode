using NUnit.Framework;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261229-fusion-dynamic-routing RF-007: evidência estrutural de
/// revisão — nunca prosa — no turn-end guard de Fusion.
/// </summary>
[TestFixture]
public sealed class FusionReviewGateTests
{
    private static (long, string, bool) Work(long seq, string child, bool mutating = true) =>
        (seq, child, mutating);

    private static (long, string) Call(long seq, string name) => (seq, name);

    [Test]
    public void RelatorioMutanteSemAtividadePosterior_FicaPendente()
    {
        var pending = FusionReviewGate.ComputePending(
            [Work(10, "child-1")], [Call(5, "file_read")]);
        Assert.That(pending, Has.Count.EqualTo(1));
    }

    [Test]
    public void LeituraPosterior_ContaComoRevisao()
    {
        var pending = FusionReviewGate.ComputePending(
            [Work(10, "child-1")], [Call(11, "file_read")]);
        Assert.That(pending, Is.Empty);
    }

    [Test]
    public void TesteOuValidacaoPosterior_ContaComoRevisao()
    {
        var pending = FusionReviewGate.ComputePending(
            [Work(10, "child-1")], [Call(12, "shell_exec")]);
        Assert.That(pending, Is.Empty);
    }

    [Test]
    public void NovaDelegacao_NuncaContaComoRevisao()
    {
        var pending = FusionReviewGate.ComputePending(
            [Work(10, "child-1")], [Call(11, "delegate_task")]);
        Assert.That(pending, Has.Count.EqualTo(1));
    }

    [Test]
    public void RelatorioNaoMutante_NuncaDispara()
    {
        var pending = FusionReviewGate.ComputePending(
            [Work(10, "child-1", mutating: false)], []);
        Assert.That(pending, Is.Empty);
    }

    [Test]
    public void AtividadeAnteriorAoConsumo_NaoConta()
    {
        var pending = FusionReviewGate.ComputePending(
            [Work(10, "child-1")], [Call(9, "file_read")]);
        Assert.That(pending, Has.Count.EqualTo(1));
    }

    [Test]
    public void DoisRelatorios_RevisaoCobreSoOAnterior()
    {
        var pending = FusionReviewGate.ComputePending(
            [Work(10, "child-1"), Work(20, "child-2")],
            [Call(15, "file_read")]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pending, Has.Count.EqualTo(1));
            Assert.That(pending[0].ChildRunId, Is.EqualTo("child-2"));
        }
    }

    [Test]
    public void MutacaoDiretaSemVerificacao_Pendente()
    {
        Assert.That(FusionReviewGate.HasUnverifiedDirectMutation(
            [(5, "file_write", true)]), Is.True);
    }

    [Test]
    public void MutacaoSeguidaDeTeste_Verificada()
    {
        Assert.That(FusionReviewGate.HasUnverifiedDirectMutation(
            [(5, "file_write", true), (6, "shell_exec", false)]), Is.False);
    }

    [Test]
    public void MutacaoSeguidaDeMutacao_NaoVerifica()
    {
        Assert.That(FusionReviewGate.HasUnverifiedDirectMutation(
            [(5, "file_write", true), (6, "file_edit", true)]), Is.True);
    }

    [Test]
    public void MutacaoSeguidaSoDeDelegacao_NaoVerifica()
    {
        Assert.That(FusionReviewGate.HasUnverifiedDirectMutation(
            [(5, "file_write", true), (6, "delegate_task", false)]), Is.True);
    }

    [Test]
    public void Streak_SequenciaMecanicaDireta_Conta()
    {
        var streak = FusionReviewGate.ComputeDirectMechanicalStreak(
            [(1, "file_read"), (2, "file_edit"), (3, "shell_exec")]);
        Assert.That(streak, Is.EqualTo(3));
    }

    [Test]
    public void Streak_DelegacaoEncerraSequencia()
    {
        var streak = FusionReviewGate.ComputeDirectMechanicalStreak(
            [(1, "file_edit"), (2, "delegate_task"), (3, "file_read")]);
        Assert.That(streak, Is.EqualTo(1));
    }

    [Test]
    public void Streak_ToolNaoMecanicaEncerra()
    {
        var streak = FusionReviewGate.ComputeDirectMechanicalStreak(
            [(1, "file_edit"), (2, "memory_write")]);
        Assert.That(streak, Is.EqualTo(0));
    }

    [Test]
    public void Streak_SemEventos_Zero()
    {
        Assert.That(FusionReviewGate.ComputeDirectMechanicalStreak([]), Is.EqualTo(0));
    }
}
