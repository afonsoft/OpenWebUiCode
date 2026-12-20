using OpenWebUI.Api.Runs;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Contrato estruturado e publicação do pipeline automatizado de PR review
/// (SPEC-20261220-automated-pr-review RF-005/006/007/008).
/// </summary>
[TestFixture]
public class PrReviewRunNotifierTests
{
    /// <summary>Covers RF-005: JSON strict vira objeto validado com findings estruturados.</summary>
    [Test]
    public void Parser_JsonValido_RetornaFindingsEstruturados()
    {
        var result = PrReviewOutputParser.Parse("""
        {
          "summary": "Duas regressões verificadas.",
          "findings": [{
            "severity": "high", "path": "src/A.cs", "line": 42,
            "lens": "correctness", "title": "Null no caminho feliz",
            "evidence": "value pode ser null", "impact": "500 no save",
            "recommendation": "valide antes", "regression": true
          }],
          "coverage": "diff completo",
          "residualRisk": "sem teste de concorrência"
        }
        """);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True, result.Error);
            Assert.That(result.Output?.Summary, Does.Contain("Duas regressões"));
            Assert.That(result.Output?.Findings, Has.Count.EqualTo(1));
            Assert.That(result.Output?.Findings[0].Severity, Is.EqualTo("high"));
            Assert.That(result.Output?.Findings[0].Regression, Is.True);
        });
    }

    /// <summary>Covers RF-005: texto fora do JSON, severity inválida e campos obrigatórios falham.</summary>
    [Test]
    public void Parser_ConteudoForaDoSchema_FalhaAuditavel()
    {
        Assert.That(PrReviewOutputParser.Parse("olha o json: {}").Success, Is.False);
        Assert.That(PrReviewOutputParser.Parse("""
        {"summary":"x","findings":[],"coverage":"c","residualRisk":"r"} trailing
        """).Success, Is.False);
        Assert.That(PrReviewOutputParser.Parse("""
        {"summary":"x","findings":[{"severity":"critical","path":"a","line":1,"lens":"l","title":"t","evidence":"e","impact":"i","recommendation":"r","regression":true}],"coverage":"c","residualRisk":"r"}
        """).Success, Is.False);
        Assert.That(PrReviewOutputParser.Parse("""
        {"summary":"x","findings":[],"coverage":"c"}
        """).Success, Is.False);
    }

    /// <summary>Covers RF-005: fence única é aceita, mas fence malformada/conteúdo extra falha.</summary>
    [Test]
    public void Parser_FenceJsonUnica_AceitaSemTextoAdicional()
    {
        var valid = PrReviewOutputParser.Parse("""
        ```json
        {"summary":"x","findings":[],"coverage":"c","residualRisk":"r"}
        ```
        """);
        Assert.That(valid.Success, Is.True, valid.Error);
        Assert.That(PrReviewOutputParser.Parse("""
        ```json
        {"summary":"x","findings":[],"coverage":"c","residualRisk":"r"}
        ```
        comentário extra
        """).Success, Is.False);
    }
}
