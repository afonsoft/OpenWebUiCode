using OpenWebUI.Application.Contracts;
using OpenWebUI.Api.Runs;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Covers SPEC-20261227-mcp-elicitation-bridge RF-002: tradução pura entre
/// o form neutro de elicitation e os itens/answers do gate canônico.
/// </summary>
[TestFixture]
public class McpElicitationQuestionMapperTests
{
    private static McpElicitationForm Form(params McpElicitationField[] fields) =>
        new("srv", "server pediu dados", fields);

    private static McpElicitationField Text(string name, bool required = false) =>
        new(name, McpElicitationFieldKind.Text, null, null, required);

    // Enum e boolean viram opções clicáveis; texto/número ficam livres.
    [Test]
    public void ToItems_EnumEBooleanViramOpcoes()
    {
        var items = McpElicitationQuestionMapper.ToItems(Form(
            new McpElicitationField("cor", McpElicitationFieldKind.Choice,
                "Cor", null, true, Choices: ["red", "blue"]),
            new McpElicitationField("ok", McpElicitationFieldKind.Boolean,
                null, null, true, Choices: ["true", "false"]),
            Text("livre")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(string.Join(",", items[0].Options), Is.EqualTo("red,blue"));
            Assert.That(string.Join(",", items[1].Options), Is.EqualTo("true,false"));
            Assert.That(items[2].Options, Is.Empty);
            Assert.That(items[0].Required, Is.True);
            Assert.That(items[2].Required, Is.False);
            Assert.That(items.All(i => !i.Multiple), Is.True);
        }
    }

    // A mensagem não-confiável do server é prefixada só à primeira pergunta;
    // título cai no texto e o nome vai para o header.
    [Test]
    public void ToItems_MensagemDoServerPrefixadaNaPrimeiraPergunta()
    {
        var items = McpElicitationQuestionMapper.ToItems(Form(
            new McpElicitationField("nome", McpElicitationFieldKind.Text,
                "Seu nome", "como aparece no cadastro", true),
            Text("extra")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(items[0].Question, Does.StartWith("server pediu dados\n\n"));
            Assert.That(items[0].Question, Does.Contain("Seu nome"));
            Assert.That(items[0].Question, Does.Contain("como aparece no cadastro"));
            Assert.That(items[1].Question, Does.Not.Contain("server pediu dados"));
            Assert.That(items[0].Header, Is.EqualTo("nome"));
        }
    }

    // Form multi: answers JSON alinhados por índice, null nas posições puladas.
    [Test]
    public void TryExtractAnswers_FormMultiJsonAlinhado()
    {
        var ok = McpElicitationQuestionMapper.TryExtractAnswers(
            """{"answers":["afonso",null,"red"]}""", 3, out var answers);

        Assert.That(ok, Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(answers[0], Is.EqualTo("afonso"));
            Assert.That(answers[1], Is.Null);
            Assert.That(answers[2], Is.EqualTo("red"));
        }
    }

    // Pergunta única chega como texto solto — é a resposta do único campo.
    [Test]
    public void TryExtractAnswers_PerguntaUnicaTextoSolto()
    {
        var ok = McpElicitationQuestionMapper.TryExtractAnswers(
            "resposta livre do dono", 1, out var answers);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ok, Is.True);
            Assert.That(answers[0], Is.EqualTo("resposta livre do dono"));
        }
    }

    // Fora do contrato (array multi-select, tamanho errado, texto solto em
    // form multi) não vira resposta — nunca conteúdo malformado ao server.
    [TestCase("""{"answers":[["a","b"],null]}""", 2, "array multi-select")]
    [TestCase("""{"answers":["só-um"]}""", 2, "tamanho errado")]
    [TestCase("texto solto", 2, "texto solto em form multi")]
    public void TryExtractAnswers_ForaDoContratoFalha(string message, int count, string cenario)
    {
        var ok = McpElicitationQuestionMapper.TryExtractAnswers(message, count, out _);
        Assert.That(ok, Is.False, cenario);
    }

    // RF-002/SEC: sanitização live trata opções e headers como texto
    // não-confiável do server — scrub aplicado em tudo, tamanho bounded.
    [Test]
    public void SanitizeItems_OpcoesEHeadersRecebemScrubEBound()
    {
        var items = new List<RunQuestionItem>
        {
            new("pergunta sk-abcdefgh1234", "header sk-abcdefgh1234",
                ["opção sk-abcdefgh1234"], false, true),
            new(new string('x', 100), null, [new string('y', 100)], false, false),
        };

        var sanitized = McpElicitationQuestionMapper.SanitizeItems(
            items, v => v.Replace("sk-abcdefgh1234", "sk-***"), 40);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sanitized[0].Question, Does.Not.Contain("sk-abcdefgh1234"));
            Assert.That(sanitized[0].Header, Does.Not.Contain("sk-abcdefgh1234"));
            Assert.That(sanitized[0].Options[0], Does.Not.Contain("sk-abcdefgh1234"));
            Assert.That(sanitized[1].Question, Has.Length.EqualTo(40));
            Assert.That(sanitized[1].Options[0], Has.Length.EqualTo(40));
            Assert.That(sanitized[1].Header, Is.Null);
            Assert.That(sanitized[0].Required, Is.True,
                "flags estruturais não são tocadas");
        }
    }
}
