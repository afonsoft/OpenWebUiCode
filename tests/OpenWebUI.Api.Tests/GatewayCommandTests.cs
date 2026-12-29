using OpenWebUI.Infrastructure.Services.Gateway;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Parser conservador de comandos do gateway (SPEC-20261221 RF-001):
/// somente sintaxe exata vira controle; texto natural permanece prompt.
/// </summary>
[TestFixture]
public class GatewayCommandTests
{
    [TestCase("status", GatewayCommandKind.Status)]
    [TestCase("  STATUS  ", GatewayCommandKind.Status)]
    [TestCase("stop", GatewayCommandKind.Stop)]
    [TestCase("cancel", GatewayCommandKind.Stop)]
    [TestCase(" CANCEL ", GatewayCommandKind.Stop)]
    public void Comandos_Exatos_Sao_Reconhecidos(
        string text, GatewayCommandKind expected)
    {
        var command = GatewayCommandParser.Parse(text);

        Assert.That(command, Is.Not.Null);
        Assert.That(command!.Kind, Is.EqualTo(expected));
    }

    [TestCase("respond minha resposta", "minha resposta")]
    [TestCase("RESPOND   resposta com espaços  ", "resposta com espaços")]
    public void Respond_Com_Texto_E_Reconhecido(string text, string expected)
    {
        var command = GatewayCommandParser.Parse(text);

        Assert.That(command, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(command!.Kind, Is.EqualTo(GatewayCommandKind.Respond));
            Assert.That(command.Answer, Is.EqualTo(expected));
        }
    }

    [TestCase("respond")]
    [TestCase("RESPOND   ")]
    public void Respond_Sem_Texto_E_Comando_Invalido(string text)
    {
        var command = GatewayCommandParser.Parse(text);

        Assert.That(command, Is.Not.Null);
        Assert.That(command!.Kind, Is.EqualTo(GatewayCommandKind.Invalid));
    }

    [TestCase("status do projeto")]
    [TestCase("stop now")]
    [TestCase("cancelar")]
    [TestCase("responda isso")]
    [TestCase("oi bot")]
    public void Texto_Natural_Nao_Vira_Comando(string text)
    {
        Assert.That(GatewayCommandParser.Parse(text), Is.Null);
    }
}
