using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Compactação estrutural de iterações de loop no contexto enviado ao
/// modelo (SPEC-20261213-loop-context-hygiene RF-001): iterações
/// anteriores à última colapsam num resumo de 1 linha (timestamp +
/// verdict), mantendo a íntegra no histórico persistido/visível ao
/// usuário. Evita que loops longos estourem a janela de contexto —
/// o problema documentado do <c>/loop</c> no Claude Code.
/// </summary>
public static class LoopContextCompactor
{
    /// <summary>Cap do verdict de uma iteração compactada.</summary>
    public const int VerdictMaxChars = 80;

    /// <summary>
    /// Compacta as iterações de loop em <paramref name="messages"/>:
    /// um bloco de iteração começa numa mensagem user cujo conteúdo é
    /// exatamente o <paramref name="loopPrompt"/> (ou o prefixo oculto
    /// <c>[loop ...] prompt</c>) e cobre as mensagens seguintes até a
    /// próxima user que não seja de iteração. A <b>última</b> iteração
    /// permanece íntegra; as anteriores viram uma linha
    /// <c>[loop compactado] verdict</c> role system. Mensagens fora de
    /// iterações (interações do usuário) nunca são tocadas.
    /// </summary>
    public static List<ChatCompletionMessage> Compact(
        IReadOnlyList<ChatCompletionMessage> messages, string loopPrompt)
    {
        // Índices das user messages que abrem iteração.
        var iterationStarts = new List<int>();
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i].Role == "user" && IsIterationPrompt(messages[i].Content, loopPrompt))
            {
                iterationStarts.Add(i);
            }
        }
        if (iterationStarts.Count <= 1)
        {
            return [.. messages];
        }

        // Blocos a compactar: todas as iterações menos a última — cada
        // uma vai do start até a mensagem anterior ao próximo start (ou
        // até antes da última iteração).
        var result = new List<ChatCompletionMessage>();
        var cursor = 0;
        for (var iter = 0; iter < iterationStarts.Count - 1; iter++)
        {
            var start = iterationStarts[iter];
            var end = iterationStarts[iter + 1]; // exclusivo
            // Copia o que há antes do bloco (interações do usuário etc.).
            for (var i = cursor; i < start; i++)
            {
                result.Add(messages[i]);
            }
            result.Add(new ChatCompletionMessage(
                "system", CompactLine(messages, start, end)));
            cursor = end;
        }
        for (var i = cursor; i < messages.Count; i++)
        {
            result.Add(messages[i]);
        }
        return result;
    }

    /// <summary>User message abre iteração quando é o prompt puro ou o
    /// prefixo oculto <c>[loop xxxxxxxx — iteração agendada] prompt</c>.</summary>
    internal static bool IsIterationPrompt(string? content, string loopPrompt)
    {
        if (string.IsNullOrEmpty(content))
        {
            return false;
        }
        if (content == loopPrompt)
        {
            return true;
        }
        return content.StartsWith("[loop ", StringComparison.Ordinal)
            && content.EndsWith(loopPrompt, StringComparison.Ordinal);
    }

    /// <summary>Linha-resumo da iteração: verdict = início da última
    /// resposta do assistente no bloco (ou marcador sem resposta).</summary>
    private static string CompactLine(
        IReadOnlyList<ChatCompletionMessage> messages, int start, int end)
    {
        var verdict = "(sem resposta)";
        for (var i = end - 1; i >= start; i--)
        {
            if (messages[i].Role == "assistant"
                && !string.IsNullOrWhiteSpace(messages[i].Content))
            {
                var content = messages[i].Content!.Replace('\n', ' ').Trim();
                verdict = content.Length <= VerdictMaxChars
                    ? content
                    : content[..VerdictMaxChars] + "…";
                break;
            }
        }
        return $"[loop compactado] iteração anterior — {verdict}";
    }
}
