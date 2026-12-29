using OpenWebUI.Client.Services;

namespace OpenWebUI.Client.Tests;

/// <summary>
/// SPEC-20261218-prompt-quality-preflight RF-001: heurística client-side
/// determinística para pedidos curtos/imperativos provavelmente vagos.
/// </summary>
[TestFixture]
public sealed class PromptQualityPreflightTests
{
    [TestCase("corrija o bug")]
    [TestCase("arruma isso")]
    [TestCase("implemente a feature")]
    [TestCase("melhore o sistema")]
    [TestCase("faça a integração")]
    [TestCase("fix the bug")]
    [TestCase("implement auth")]
    [TestCase("improve performance")]
    [TestCase("CORRIJA o bug")]
    public void ShouldSuggest_PedidoImperativoVago_RetornaTrue(string input)
    {
        Assert.That(PromptQualityPreflight.ShouldSuggest(input), Is.True);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    [TestCase("fix bug")]
    [TestCase("corrija o bug\nArquivos: src/Auth.cs")]
    [TestCase("/verify corrija o bug")]
    [TestCase("como faço deploy?")]
    public void ShouldSuggest_EntradasForaDaFaixa_RetornaFalse(string? input)
    {
        Assert.That(PromptQualityPreflight.ShouldSuggest(input), Is.False);
    }

    [Test]
    public void ShouldSuggest_PedidoLongoDetalhado_RetornaFalse()
    {
        var input = "melhore " + new string('x', 220);

        Assert.That(PromptQualityPreflight.ShouldSuggest(input), Is.False);
    }

    [TestCase("corrija NullReferenceException em src/Auth.cs")]
    [TestCase("corrija o erro CS1002 no build")]
    [TestCase("fix https://example.com/issue/123")]
    [TestCase("implemente a validação em ChatView.razor")]
    [TestCase("melhore o teste CoverageGate")]
    [TestCase("refatore src/OpenWebUI.Api/Runs/ChatRunExecutor.cs")]
    [TestCase("corrija o bug 1234")]
    [TestCase("objetivo: corrija o bug")]
    [TestCase("validation: dotnet test")]
    public void ShouldSuggest_ComEvidenciaConcretaOuEstrutura_RetornaFalse(string input)
    {
        Assert.That(PromptQualityPreflight.ShouldSuggest(input), Is.False);
    }

    [Test]
    public void ShouldSuggest_NaoUsaRegexCatastroficaEmInputLongo()
    {
        var input = "implemente " + new string('a', 100_000);
        var started = DateTimeOffset.UtcNow;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(PromptQualityPreflight.ShouldSuggest(input), Is.False);
            Assert.That(DateTimeOffset.UtcNow - started, Is.LessThan(TimeSpan.FromMilliseconds(100)));
        }
    }
}
