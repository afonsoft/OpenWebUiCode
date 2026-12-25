using NUnit.Framework;

using OpenWebUI.Api.Runs;
using OpenWebUI.Infrastructure.Context;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261225-context-window-coordinator RF-007/AC-08: concessão de
/// extend_context só é consumida dentro da janela dura do modelo.
/// </summary>
[TestFixture]
public sealed class ContextExtensionGuardTests
{
    private static ContextWindowPlan Plan(int allowance) => new(
        "m1", 100_000, true, 0, 0, 0, 4_000, 8_000,
        80_000, allowance);

    // Covers RF-007/AC-08: abaixo do allowance consome a concessão existente.
    [Test]
    public void Guarda_AbaixoDaJanelaDura_ConsomeConcessao()
    {
        var budget = new ExtendContextBudget();
        Assert.That(budget.Request("r1"), Is.EqualTo(ExtendContextBudget.Status.Granted));

        var consumed = ContextExtensionGuard.TryConsumeWithinWindow(
            budget, "r1", estimateTokens: 999, Plan(allowance: 1_000));

        Assert.Multiple(() =>
        {
            Assert.That(consumed, Is.True);
            Assert.That(budget.Pending("r1"), Is.EqualTo(0));
        });
    }

    // Covers RF-007/AC-08: no limite duro não consome — a compactação normal segue.
    [Test]
    public void Guarda_NoLimiteDaJanelaDura_NaoConsomeConcessao()
    {
        var budget = new ExtendContextBudget();
        Assert.That(budget.Request("r1"), Is.EqualTo(ExtendContextBudget.Status.Granted));

        var consumed = ContextExtensionGuard.TryConsumeWithinWindow(
            budget, "r1", estimateTokens: 1_000, Plan(allowance: 1_000));

        Assert.Multiple(() =>
        {
            Assert.That(consumed, Is.False);
            Assert.That(budget.Pending("r1"), Is.EqualTo(1));
        });
    }

    // Covers RF-007: sem concessão prévia não há skip de compactação.
    [Test]
    public void Guarda_SemConcessao_NaoConsome()
    {
        var budget = new ExtendContextBudget();

        Assert.That(ContextExtensionGuard.TryConsumeWithinWindow(
            budget, "r1", estimateTokens: 1, Plan(allowance: 1_000)), Is.False);
    }
}
