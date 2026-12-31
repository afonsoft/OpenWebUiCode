using OpenWebUI.Api.Runs;

namespace OpenWebUI.Api.Tests;

/// <summary>Extração estruturada dos campos inline do output machine-readable.</summary>
[TestFixture]
public class PrReviewOutputParserInlineTests
{
    /// <summary>Covers RF-002: side/confidence/fingerprint válidos são preservados sem parse livre de markdown.</summary>
    [Test]
    public void Parse_CamposInlineValidos_PreservaEstrutura()
    {
        const string output = """
        {"summary":"ok","findings":[{"severity":"high","path":"src/A.cs","line":11,
        "lens":"correctness","title":"t","evidence":"e","impact":"i",
        "recommendation":"r","regression":true,"side":"RIGHT",
        "confidence":"high","fingerprint":"fp-valid-1","body":"body text"}],
        "coverage":"c","residualRisk":"r"}
        """;

        var parsed = PrReviewOutputParser.Parse(output);
        var finding = parsed.Output!.Findings.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed.Success, Is.True, parsed.Error);
            Assert.That(finding.Side, Is.EqualTo("RIGHT"));
            Assert.That(finding.Confidence, Is.EqualTo("high"));
            Assert.That(finding.Fingerprint, Is.EqualTo("fp-valid-1"));
            Assert.That(finding.Body, Is.EqualTo("body text"));
        }
    }

    /// <summary>Covers RF-002 edge: campos inline ausentes ou com tipo inválido não invalidam o output inteiro.</summary>
    [Test]
    public void Parse_CamposInlineInvalidosFicamNulosParaContagemDeElegibilidade()
    {
        const string output = """
        {"summary":"ok","findings":[{"severity":"high","path":"src/A.cs","line":11,
        "lens":"correctness","title":"t","evidence":"e","impact":"i",
        "recommendation":"r","regression":true,"side":1,
        "confidence":false,"fingerprint":null,"body":1}],
        "coverage":"c","residualRisk":"r"}
        """;

        var parsed = PrReviewOutputParser.Parse(output);
        var finding = parsed.Output!.Findings.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed.Success, Is.True, parsed.Error);
            Assert.That(finding.Side, Is.Null);
            Assert.That(finding.Confidence, Is.Null);
            Assert.That(finding.Fingerprint, Is.Null);
            Assert.That(finding.Body, Is.Null);
        }
    }

    /// <summary>Branches do TryParseFinding extraído: severity fora do
    /// vocabulário, line negativa e regression não-booleano invalidam o
    /// output inteiro (schema estrito).</summary>
    [Test]
    public void Parse_FindingForaDoSchema_FalhaOutputInteiro()
    {
        const string head = "{\"summary\":\"ok\",\"findings\":[";
        const string tail = "],\"coverage\":\"c\",\"residualRisk\":\"r\"}";
        const string valid = "{\"severity\":\"high\",\"path\":\"a.cs\","
            + "\"line\":1,\"lens\":\"l\",\"title\":\"t\","
            + "\"evidence\":\"e\",\"impact\":\"i\","
            + "\"recommendation\":\"r\",\"regression\":false}";

        var badSeverity = head + valid.Replace("high", "critical") + tail;
        var negLine = head + valid.Replace("1", "-9") + tail;
        var badRegression = head + valid.Replace("false", "1") + tail;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PrReviewOutputParser.Parse(badSeverity).Error,
                Does.Contain("fora do schema"));
            Assert.That(PrReviewOutputParser.Parse(negLine).Error,
                Does.Contain("fora do schema"));
            Assert.That(PrReviewOutputParser.Parse(badRegression).Error,
                Does.Contain("fora do schema"));
        }
    }
}
