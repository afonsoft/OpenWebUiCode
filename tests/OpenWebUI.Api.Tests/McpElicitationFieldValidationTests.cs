using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Validação por campo das respostas de elicitation — restrições de
/// comprimento, faixa numérica e enum extraídas do content builder.
/// </summary>
[TestFixture]
public class McpElicitationFieldValidationTests
{
    private static McpElicitationField TextField(int? minLen = null, int? maxLen = null) =>
        new("nome", McpElicitationFieldKind.Text, null, null, true,
            MinLength: minLen, MaxLength: maxLen);

    private static McpElicitationField NumberField(double? min = null, double? max = null) =>
        new("valor", McpElicitationFieldKind.Number, null, null, true,
            Minimum: min, Maximum: max);

    [Test]
    public void Text_AbaixoDoMinLength_Rejeita()
    {
        var ok = McpElicitationHandler.TryBuildFieldValue(
            TextField(minLen: 3), "ab", out _);

        Assert.That(ok, Is.False);
    }

    [Test]
    public void Text_DentroDoComprimento_AceitaComoString()
    {
        var ok = McpElicitationHandler.TryBuildFieldValue(
            TextField(minLen: 2, maxLen: 4), "abc", out var typed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ok, Is.True);
            Assert.That(typed.GetString(), Is.EqualTo("abc"));
        }
    }

    [Test]
    public void Number_ForaDaFaixa_Rejeita()
    {
        var ok = McpElicitationHandler.TryBuildFieldValue(
            NumberField(min: 1, max: 10), "42", out _);

        Assert.That(ok, Is.False);
    }

    [Test]
    public void Number_NaoNumerico_Rejeita()
    {
        var ok = McpElicitationHandler.TryBuildFieldValue(
            NumberField(), "abc", out _);

        Assert.That(ok, Is.False);
    }

    [Test]
    public void Choice_ForaDoEnum_Rejeita()
    {
        var field = new McpElicitationField(
            "cor", McpElicitationFieldKind.Choice, null, null, true,
            Choices: ["red", "blue"]);

        var ok = McpElicitationHandler.TryBuildFieldValue(field, "green", out _);

        Assert.That(ok, Is.False);
    }
}
