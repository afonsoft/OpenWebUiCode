using OpenWebUI.Application.Contracts;
using OpenWebUI.Client.Services;

namespace OpenWebUI.Client.Tests;

/// <summary>
/// SPEC-20261218-slash-conversation RF-001/RF-002/RF-003: parsing e
/// construção determinística dos requests efêmeros de /ask e /btw.
/// </summary>
[TestFixture]
public sealed class SlashConversationCommandsTests
{
    [Test]
    public void Registry_ExpoeAskEBtwComoConversation()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SlashConversationCommands.Items.Select(i => i.Command),
                Is.EqualTo((string[])["ask", "btw"]));
            Assert.That(SlashConversationCommands.Items.Select(i => i.Source).Distinct(),
                Is.EqualTo((string[])["conversation"]));
            Assert.That(SlashConversationCommands.ParseCommand("/ask qual é o resumo?"), Is.EqualTo("ask"));
            Assert.That(SlashConversationCommands.ParseCommand("/btw pergunta lateral"), Is.EqualTo("btw"));
            Assert.That(SlashConversationCommands.ParseCommand("/asked não"), Is.Null);
            Assert.That(SlashConversationCommands.ParseCommand("ask sem barra"), Is.Null);
            Assert.That(SlashConversationCommands.ParseCommand("  /ask indentado"), Is.Null);
        }
    }

    [Test]
    public void BuildRequest_Ask_UsaHistoricoRecenteLimitadoSemTools()
    {
        var history = Enumerable.Range(1, 15)
            .Select(i => new ChatCompletionMessage(
                i % 2 == 0 ? "assistant" : "user",
                $"m{i}-" + new string('x', 3000)))
            .ToList();

        var request = SlashConversationCommands.BuildRequest(
            "ask", "gpt-test", "qual é o resumo?", history);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.Model, Is.EqualTo("gpt-test"));
            Assert.That(request.Stream, Is.True);
            Assert.That(request.ToolIds, Is.Null);
            Assert.That(request.WebSearch, Is.Null);
            Assert.That(request.Messages.First().Role, Is.EqualTo("system"));
            Assert.That(request.Messages.Last().Role, Is.EqualTo("user"));
            Assert.That(request.Messages.Last().Content, Is.EqualTo("qual é o resumo?"));
            Assert.That(request.Messages.Count - 2, Is.LessThanOrEqualTo(12),
                "system + no máximo 12 histórico + pergunta");
            Assert.That(request.Messages.Skip(1).Take(request.Messages.Count - 2)
                .Sum(m => m.Content.Length), Is.LessThanOrEqualTo(24_000));
            Assert.That(request.Messages.Any(m => m.Content.StartsWith("m15-")), Is.True,
                "mensagem mais recente entra");
            Assert.That(request.Messages.Any(m => m.Content.StartsWith("m1-")), Is.False,
                "mensagens antigas saem pelo budget");
        }
    }

    [Test]
    public void BuildRequest_Ask_IgnoraSystemDoTranscriptLocal()
    {
        var history = new[]
        {
            new ChatCompletionMessage("system", "nota interna"),
            new ChatCompletionMessage("user", "contexto"),
            new ChatCompletionMessage("assistant", ""),
        };

        var request = SlashConversationCommands.BuildRequest(
            "ask", "gpt-test", "pergunta", history);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.Messages.Count(m => m.Role == "system"), Is.EqualTo(1),
                "apenas o system guardrail do /ask");
            Assert.That(request.Messages.Any(m => m.Content == "contexto"), Is.True);
            Assert.That(request.Messages.Any(m => m.Content == string.Empty), Is.False);
        }
    }

    [Test]
    public void BuildRequest_Btw_NaoIncluiHistorico()
    {
        var history = new[]
        {
            new ChatCompletionMessage("user", "segredo do contexto principal"),
            new ChatCompletionMessage("assistant", "resposta anterior"),
        };

        var request = SlashConversationCommands.BuildRequest(
            "btw", "gpt-test", "pergunta lateral", history);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.ToolIds, Is.Null);
            Assert.That(request.Messages, Has.Count.EqualTo(2));
            Assert.That(request.Messages[0].Role, Is.EqualTo("system"));
            Assert.That(request.Messages[1].Role, Is.EqualTo("user"));
            Assert.That(request.Messages[1].Content, Is.EqualTo("pergunta lateral"));
            Assert.That(request.Messages.Any(m => m.Content.Contains("segredo")), Is.False);
        }
    }
}
