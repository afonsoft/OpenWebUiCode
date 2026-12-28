using System.Text.Json;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Runs;

/// <summary>
/// Tradução pura entre o form neutro de elicitation MCP e os itens do gate
/// canônico de perguntas (SPEC-20261227-mcp-elicitation-bridge RF-002):
/// enum/boolean viram opções clicáveis, texto/número ficam livres e o
/// texto não-confiável do server é apenas carregado aqui — scrub/truncate
/// acontece no publisher, igual ao ask_user. Também extrai as respostas
/// cruas alinhadas por índice a partir da mensagem do dono (JSON de form
/// multi ou texto solto de pergunta única).
/// </summary>
internal static class McpElicitationQuestionMapper
{
    /// <summary>
    /// Monta os itens do gate: um por campo, na ordem estável do schema.
    /// A mensagem não-confiável do server é prefixada à primeira pergunta
    /// para dar contexto sem inventar superfície nova de UI.
    /// </summary>
    public static List<RunQuestionItem> ToItems(McpElicitationForm form)
    {
        var items = new List<RunQuestionItem>(form.Fields.Count);
        for (var i = 0; i < form.Fields.Count; i++)
        {
            var field = form.Fields[i];
            var label = !string.IsNullOrWhiteSpace(field.Title) ? field.Title! : field.Name;
            if (!string.IsNullOrWhiteSpace(field.Description))
            {
                label += " — " + field.Description;
            }
            if (i == 0)
            {
                // O nome do server dá contexto de confiança sobre QUEM pede
                // os dados — texto de registro local, não do server.
                label = $"[{form.ServerName}] " + label;
                if (!string.IsNullOrWhiteSpace(form.Message))
                {
                    label = form.Message + "\n\n" + label;
                }
            }
            var options = field.Kind is McpElicitationFieldKind.Choice or McpElicitationFieldKind.Boolean
                ? field.Choices?.ToArray() ?? []
                : [];
            items.Add(new RunQuestionItem(
                label, field.Name, options, Multiple: false, Required: field.Required));
        }
        return items;
    }

    /// <summary>
    /// Sanitiza o payload vivo do gate: opções e headers também são texto
    /// não-confiável do server MCP (não só a pergunta), então recebem o
    /// mesmo scrub/truncate antes de ir ao SSE/bus — sem cap de contagem
    /// de opções (restrição só do payload durável).
    /// </summary>
    public static IReadOnlyList<RunQuestionItem> SanitizeItems(
        IReadOnlyList<RunQuestionItem> items, Func<string, string> scrub, int textChars)
    {
        string Bound(string value)
        {
            var scrubbed = scrub(value);
            return scrubbed.Length <= textChars ? scrubbed : scrubbed[..textChars];
        }
        return items.Select(item => item with
        {
            Question = Bound(item.Question),
            Header = item.Header is null ? null : Bound(item.Header),
            Options = item.Options.Select(Bound).ToArray(),
        }).ToArray();
    }

    /// <summary>
    /// Extrai as respostas cruas por índice: form multi chega como JSON
    /// <c>{answers:[...]}</c> (string/null por posição — arrays não existem
    /// nesta fatia porque multi-select é recusado antes); pergunta única
    /// chega como texto solto e é a resposta do único campo.
    /// </summary>
    public static bool TryExtractAnswers(string message, int count, out string?[] answers)
    {
        answers = new string?[count];
        try
        {
            using var doc = JsonDocument.Parse(message);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("answers", out var array))
            {
                // Envelope estruturado é estrito: contagem divergente ou
                // item não-string/null é violação de contrato — nunca cai
                // no fallback de texto livre fingindo ser resposta válida.
                if (array.ValueKind != JsonValueKind.Array
                    || array.GetArrayLength() != count)
                {
                    return false;
                }
                var i = 0;
                foreach (var item in array.EnumerateArray())
                {
                    switch (item.ValueKind)
                    {
                        case JsonValueKind.String:
                            answers[i++] = item.GetString();
                            break;
                        case JsonValueKind.Null:
                            answers[i++] = null;
                            break;
                        default:
                            return false;
                    }
                }
                return true;
            }
        }
        catch (JsonException)
        {
            // Cai no caminho de texto solto abaixo.
        }
        if (count == 1 && !string.IsNullOrWhiteSpace(message))
        {
            answers[0] = message;
            return true;
        }
        return false;
    }
}
