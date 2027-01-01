using NUnit.Framework;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Testes puros do contrato estrutural de relatório de sidekick
/// (SPEC-20261229-fusion-dynamic-routing RF-007): seções mínimas,
/// tolerância de casing/espaçamento e rejeição de menção em prosa.
/// </summary>
[TestFixture]
public class FusionReportContractTests
{
    private const string Completo = """
        ## Done
        Implementado o endpoint e os testes.

        ## Evidence
        dotnet test: 12/12 verdes; diff em src/Foo.cs.

        ## Deviations
        Nenhum desvio do handoff.

        ## Pending
        Nada pendente.
        """;

    [Test]
    public void RelatorioCompleto_SemSecoesAusentes()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FusionReportContract.IsComplete(Completo), Is.True);
            Assert.That(FusionReportContract.MissingSections(Completo), Is.Empty);
        }
    }

    [Test]
    public void ConteudoVazioOuNulo_TodasAsSecoesAusentes()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FusionReportContract.MissingSections(null), Has.Count.EqualTo(4));
            Assert.That(FusionReportContract.MissingSections(""), Has.Count.EqualTo(4));
            Assert.That(FusionReportContract.MissingSections("   "), Has.Count.EqualTo(4));
        }
    }

    [Test]
    public void SecaoAusente_EListadaExplicitamente()
    {
        var semEvidence = Completo.Replace("## Evidence", "## Evidência");
        var missing = FusionReportContract.MissingSections(semEvidence);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(missing, Has.Count.EqualTo(1));
            Assert.That(missing[0], Is.EqualTo("## Evidence"));
            Assert.That(FusionReportContract.IsComplete(semEvidence), Is.False);
        }
    }

    [Test]
    public void ProsaLivre_NaoCompensaSecaoAusente()
    {
        // Relatório em prosa sem os cabeçalhos — mesmo mencionando as
        // palavras — não é plenamente confiável.
        const string prosa = "Done everything, evidence attached, no deviations, nothing pending.";
        Assert.That(FusionReportContract.IsComplete(prosa), Is.False);
    }

    [Test]
    public void MencaoEmProsaAoCabecalho_NaoContaComoSecao()
    {
        // A linha precisa SER o cabeçalho — menção no meio de prosa não vale.
        const string mencao = "I followed the ## Done criteria you gave me\n\n## Evidence\nx\n## Deviations\nx\n## Pending\nx";
        var missing = FusionReportContract.MissingSections(mencao);
        Assert.That(missing, Does.Contain("## Done"));
    }

    [Test]
    public void CasingDiferente_ETolerado()
    {
        var lower = Completo.Replace("## Done", "## done");
        Assert.That(FusionReportContract.IsComplete(lower), Is.True);
    }

    [Test]
    public void CabecalhoComSufixoDeTexto_ContaComoSecao()
    {
        // "## Done — resumo" é um cabeçalho válido com título estendido.
        var extended = Completo.Replace("## Done\n", "## Done — implementação\n");
        Assert.That(FusionReportContract.IsComplete(extended), Is.True);
    }
}
