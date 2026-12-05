using System.Text.Json;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// <c>builtin task-tracker</c> — atualiza a lista de tarefas da run
/// (SPEC-20261007-chat-agent-parity RF-010): o plano de trabalho do
/// agente vira um snapshot emitido como evento SSE <c>tasks</c> (o
/// executor republica o array <c>tasks</c> do payload estruturado) e fica
/// visível no card da tool/painel. Estado interno da run — sem aprovação.
/// </summary>
public sealed class TodoWriteBuiltinTool : IBuiltinChatTool
{
    /// <summary>Cap de itens por lista.</summary>
    private const int MaxItems = 50;

    /// <summary>Cap de caracteres por item.</summary>
    private const int MaxContentChars = 300;

    /// <inheritdoc />
    public string Name => "todo_write";

    /// <inheritdoc />
    public string Description =>
        "Manage the run's task list — REQUIRED for every multi-step task: "
            + "break work into steps up front, keep exactly one in_progress, "
            + "mark items completed as they finish, rewrite when plans change.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "todos": {
              "type": "array",
              "description": "Complete snapshot of the list, in order.",
              "items": {
                "type": "object",
                "properties": {
                  "id": { "type": "string", "description": "Stable id (auto 't1', 't2', ... if omitted)." },
                  "content": { "type": "string", "description": "Task description." },
                  "status": {
                    "type": "string",
                    "enum": ["pending", "in_progress", "completed"],
                    "description": "Current state."
                  }
                },
                "required": ["content", "status"]
              }
            }
          },
          "required": ["todos"]
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Read;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        if (!args.TryGetProperty("todos", out var todosEl)
            || todosEl.ValueKind != JsonValueKind.Array)
        {
            return Task.FromResult(new BuiltinToolResult(
                "Parâmetro 'todos' (array) é obrigatório."));
        }

        var parsed = ParseTodos(todosEl);
        if (parsed.Error is not null)
        {
            return Task.FromResult(new BuiltinToolResult(parsed.Error));
        }

        var text = $"Plano atualizado: {parsed.Items!.Count} tarefa(s) — "
            + $"{parsed.Done} concluída(s), {parsed.Doing} em andamento.";
        // A próxima tarefa pendente volta no resultado: o modelo vê na hora
        // o que falta e encadeia a continuação sem precisar de intervenção
        // do usuário ("vai para a próxima tarefa" manual).
        if (parsed.NextPending is not null)
        {
            text += $" Próxima tarefa: {parsed.NextPending} — continue sem interrupção.";
        }
        return Task.FromResult(new BuiltinToolResult(
            text, new { tasks = parsed.Items }));
    }

    /// <summary>Normaliza e valida os itens do plano: ids sintéticos
    /// <c>t{n}</c>, cap por item, truncamento de content e contadores
    /// por status.</summary>
    private static ParsedTodos ParseTodos(JsonElement todosEl)
    {
        var items = new List<object>();
        string? nextPendingContent = null;
        var done = 0;
        var doing = 0;
        var i = 0;
        foreach (var el in todosEl.EnumerateArray())
        {
            if (items.Count >= MaxItems)
            {
                break;
            }

            var (norm, error) = ParseTodoItem(el, ref i);
            if (error is not null)
            {
                return new ParsedTodos(null, 0, 0, null, error);
            }
            if (norm is null)
            {
                continue;
            }
            var (id, content, status) = norm.Value;

            if (status == "completed")
            {
                done++;
            }
            else if (status == "in_progress")
            {
                doing++;
            }

            if (status is "pending" or "in_progress" && nextPendingContent is null)
            {
                nextPendingContent = content;
            }

            items.Add(new { id, content, status });
        }
        return new ParsedTodos(items, done, doing, nextPendingContent, null);
    }

    /// <summary>Normaliza um item: valida content/status, id sintético
    /// <c>t{n}</c> quando ausente, truncamento de content. <c>null</c> em
    /// não-objeto (skip); <c>Error</c> em item inválido.</summary>
    private static ((string Id, string Content, string Status)? Norm, string? Error)
        ParseTodoItem(JsonElement el, ref int seq)
    {
        if (el.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }
        var content = el.TryGetProperty("content", out var c) ? c.GetString() : null;
        var status = el.TryGetProperty("status", out var s) ? s.GetString() : null;
        if (string.IsNullOrWhiteSpace(content)
            || status is not ("pending" or "in_progress" or "completed"))
        {
            return (null,
                "Todo item exige 'content' e 'status' ∈ pending|in_progress|completed.");
        }
        var id = el.TryGetProperty("id", out var idEl) && !string.IsNullOrWhiteSpace(idEl.GetString())
            ? idEl.GetString()!
            : $"t{++seq}";
        if (content.Length > MaxContentChars)
        {
            content = content[..MaxContentChars] + "…";
        }
        return ((id, content, status), null);
    }

    private sealed record ParsedTodos(
        List<object>? Items, int Done, int Doing,
        string? NextPending, string? Error);
}
