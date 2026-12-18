using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Client.Services;

/// <summary>
/// Registry e construção de requests dos slash conversation commands
/// (SPEC-20261218-slash-conversation): perguntas one-shot efêmeras que usam
/// completion direta sem tools e nunca viram mensagem/run persistente.
/// </summary>
public static class SlashConversationCommands
{
    private const int MaxContextMessages = 12;
    private const int MaxContextChars = 24_000;

    private const string AskSystemPrompt =
        "You are answering a one-shot /ask question. This request is read-only " +
        "and ephemeral: no workspace-mutating tools are available. Use only the " +
        "supplied recent conversation context; if evidence is missing, say what " +
        "is missing. Answer in the user's language.";

    private const string BtwSystemPrompt =
        "You are answering an ephemeral /btw side question outside the main " +
        "conversation. Be concise, do not assume unavailable conversation " +
        "context, and answer in the user's language.";

    /// <summary>Comandos de conversação efêmera da v1.</summary>
    public static IReadOnlyList<SlashItem> Items { get; } =
    [
        new("ask", "chat.cmd_slash_ask", "conversation"),
        new("btw", "chat.cmd_slash_btw", "conversation"),
    ];

    /// <summary>Extrai o comando quando o texto começa exatamente por ele.</summary>
    public static string? ParseCommand(string input)
    {
        var text = input.TrimStart();
        if (!text.StartsWith('/') || text.Length == 1)
        {
            return null;
        }
        var end = 1;
        while (end < text.Length && !char.IsWhiteSpace(text[end]))
        {
            end++;
        }
        var token = text[1..end];
        return Items.Any(i => string.Equals(i.Command, token, StringComparison.OrdinalIgnoreCase))
            ? token.ToLowerInvariant()
            : null;
    }

    /// <summary>
    /// Constrói o request efêmero. <c>/ask</c> recebe contexto recente
    /// limitado; <c>/btw</c> não recebe histórico. Nenhum request carrega
    /// ToolIds — a completion não tem capacidade de mutação de workspace.
    /// </summary>
    public static ChatCompletionRequest BuildRequest(
        string command,
        string model,
        string question,
        IEnumerable<ChatCompletionMessage>? history = null)
    {
        var normalized = command.ToLowerInvariant();
        var messages = normalized switch
        {
            "ask" => BuildAskMessages(question, history),
            "btw" =>
            [
                new ChatCompletionMessage("system", BtwSystemPrompt),
                new ChatCompletionMessage("user", question),
            ],
            _ => throw new ArgumentException($"slash conversation desconhecido: {command}", nameof(command)),
        };
        return new ChatCompletionRequest(model, messages, Stream: true);
    }

    private static List<ChatCompletionMessage> BuildAskMessages(
        string question, IEnumerable<ChatCompletionMessage>? history)
    {
        var selected = new List<ChatCompletionMessage>();
        var chars = 0;
        foreach (var message in (history ?? []).Reverse())
        {
            if (selected.Count >= MaxContextMessages)
            {
                break;
            }
            if (message.Role is not ("user" or "assistant")
                || string.IsNullOrWhiteSpace(message.Content))
            {
                continue;
            }
            if (chars + message.Content.Length > MaxContextChars)
            {
                break;
            }
            chars += message.Content.Length;
            selected.Insert(0, new ChatCompletionMessage(message.Role, message.Content));
        }

        return
        [
            new ChatCompletionMessage("system", AskSystemPrompt),
            ..selected,
            new ChatCompletionMessage("user", question),
        ];
    }
}
