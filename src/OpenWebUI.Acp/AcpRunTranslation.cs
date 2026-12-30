using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenWebUI.Acp;

/// <summary>Pedido de aprovação canônico da run, antes da tradução para
/// <c>session/request_permission</c>.</summary>
internal sealed record AcpApprovalAsked(
    string CallId, string ToolName, string Kind, string? ArgsPreview,
    bool CanRemember);

/// <summary>Pergunta canônica da run traduzível para
/// <c>session/request_permission</c> (SPEC-20261227-acp-run-events):
/// single-select com opções. Formas não representáveis no ACP v1
/// (multi-pergunta, multi-select, texto livre) degradam em nota visível —
/// nunca viram permissão fabricada.</summary>
internal sealed record AcpQuestionAsked(
    string CallId, string Question, IReadOnlyList<string> Options, string? Tool);

/// <summary>Resultado da tradução de uma linha <c>data:</c> da run.</summary>
internal sealed record AcpRunTranslation(
    IReadOnlyList<object> Notifications,
    AcpApprovalAsked? Approval = null,
    AcpQuestionAsked? Question = null,
    string? TerminalStatus = null,
    string? Error = null,
    string? ToolCallId = null,
    string? ToolResultCallId = null,
    bool ToolResultDenied = false);

/// <summary>Resultado terminal do relay de uma run.</summary>
internal sealed record AcpRelayResult(string Status, string? Error);

/// <summary>
/// Tradutor puro dos eventos canônicos do backend para notifications
/// <c>session/update</c> do ACP v1. Não executa ferramentas nem implementa
/// loop agêntico — apenas converte o contrato já emitido pelo executor.
/// </summary>
internal static class AcpRunTranslator
{
    private const string SessionUpdateProperty = "sessionUpdate";
    private const string ContentProperty = "content";
    private const string StatusProperty = "status";
    private const string CompletedStatus = "completed";

    /// <summary>Traduz um payload de dados SSE.</summary>
    public static AcpRunTranslation Translate(
        string? eventName, string payload, string sessionId)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object && eventName != "tasks")
            {
                return Empty;
            }

            return eventName switch
            {
                "tool_call" => TranslateToolCall(root, sessionId),
                "tool_result" => TranslateToolResult(root, sessionId),
                "approval_asked" => TranslateApproval(root),
                "question_asked" => TranslateQuestion(root, sessionId),
                "approval_auto_granted" => TranslateAutoGranted(root, sessionId),
                "tasks" => TranslateTasks(root, sessionId),
                "advisor" => TranslateAdvisor(root, sessionId),
                StatusProperty => TranslateStatus(root),
                null => TranslateOpenAiChunk(root, sessionId),
                _ => Empty,
            };
        }
        catch (JsonException)
        {
            return Empty;
        }
        catch (InvalidOperationException)
        {
            return Empty;
        }
    }

    private static readonly AcpRunTranslation Empty = new([]);

    /// <summary>Quebra um bloco durável do backlog em pares event/data.</summary>
    public static IEnumerable<(string? EventName, string Data)> ParseEventBlock(
        string payload)
    {
        string? eventName = null;
        foreach (var rawLine in payload.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                eventName = line["event:".Length..].Trim();
                continue;
            }
            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }
            var data = line["data:".Length..].Trim();
            if (data.Length > 0 && data != "[DONE]")
            {
                yield return (eventName, data);
            }
            eventName = null;
        }
    }

    /// <summary>Notification <c>session/update</c> comum.</summary>
    private static object SessionUpdate(
        string sessionId, IReadOnlyDictionary<string, object?> update) =>
        new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "session/update",
            ["params"] = new Dictionary<string, object?>
            {
                ["sessionId"] = sessionId,
                ["update"] = update,
            },
        };

    /// <summary>Update simples de status de uma tool call.</summary>
    public static object ToolCallStatusNotification(
        string sessionId, string toolCallId, string status) =>
        SessionUpdate(sessionId, new Dictionary<string, object?>
        {
            [SessionUpdateProperty] = "tool_call_update",
            ["toolCallId"] = toolCallId,
            [StatusProperty] = status,
        });

    /// <summary>Classificação ACP aproximada a partir do nome da tool.</summary>
    public static string ToolKindFor(string toolName)
    {
        var name = toolName.ToLowerInvariant();
        if (IsExecuteKind(name))
        {
            return "execute";
        }
        if (IsDeleteKind(name))
        {
            return "delete";
        }
        if (IsMoveKind(name))
        {
            return "move";
        }
        if (IsEditKind(name))
        {
            return "edit";
        }
        if (IsReadKind(name))
        {
            return "read";
        }
        if (IsSearchKind(name))
        {
            return "search";
        }
        if (IsFetchKind(name))
        {
            return "fetch";
        }
        if (IsThinkKind(name))
        {
            return "think";
        }
        return "other";
    }

    private static bool IsExecuteKind(string name) =>
        name.Contains("shell") || name.Contains("bash") || name.Contains("execute")
            || name.Contains("terminal") || name.Contains("python");

    private static bool IsDeleteKind(string name) =>
        name.Contains("delete") || name.Contains("remove");

    private static bool IsMoveKind(string name) =>
        name.Contains("move") || name.Contains("rename");

    private static bool IsEditKind(string name) =>
        name.Contains("write") || name.Contains("edit") || name.Contains("patch");

    private static bool IsReadKind(string name) =>
        name.Contains("read") || name.Contains("file_get") || name.Contains("open");

    private static bool IsSearchKind(string name) =>
        name.Contains("search") || name.Contains("grep") || name.Contains("find");

    private static bool IsFetchKind(string name) =>
        name.Contains("fetch") || name.Contains("browser") || name.Contains("http");

    private static bool IsThinkKind(string name) =>
        name.Contains("think") || name.Contains("plan");

    /// <summary>Tenta interpretar um preview como JSON; devolve null quando truncado/malformado.</summary>
    public static JsonElement? TryParseJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)
            || text[0] is not ('{' or '['))
        {
            return null;
        }
        try
        {
            return JsonDocument.Parse(text).RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Remove padrões óbvios de credencial antes de expor erro ao cliente ACP.</summary>
    internal static string SanitizeError(string error)
    {
        if (!error.Contains("Bearer", StringComparison.Ordinal)
            && !error.Contains("sk-", StringComparison.Ordinal))
        {
            return error;
        }
        return SecretPattern.Replace(error, match =>
            match.Value.StartsWith("Bearer", StringComparison.Ordinal)
                ? "Bearer ***"
                : match.Value[..3] + "***");
    }

    private static readonly Regex SecretPattern = new(
        @"Bearer\s+[^\s""']+|sk-[A-Za-z0-9_-]{8,}",
        RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static AcpRunTranslation TranslateOpenAiChunk(
        JsonElement root, string sessionId)
    {
        if (root.TryGetProperty("error", out var errorNode))
        {
            return new AcpRunTranslation(
                [], Error: SanitizeError(JsonText(errorNode) ?? "run failed"));
        }

        if (!root.TryGetProperty("choices", out var choices)
            || choices.ValueKind != JsonValueKind.Array
            || choices.GetArrayLength() == 0)
        {
            return Empty;
        }

        var first = choices[0];
        if (!first.TryGetProperty("delta", out var delta)
            || delta.ValueKind != JsonValueKind.Object)
        {
            return Empty;
        }

        List<object> notifications = [];
        var reasoning = ExtractReasoning(delta);
        if (!string.IsNullOrEmpty(reasoning))
        {
            notifications.Add(ContentChunk(sessionId, "agent_thought_chunk", reasoning));
        }
        if (delta.TryGetProperty(ContentProperty, out var content)
            && content.ValueKind == JsonValueKind.String
            && content.GetString() is { Length: > 0 } text)
        {
            notifications.Add(ContentChunk(sessionId, "agent_message_chunk", text));
        }
        return new AcpRunTranslation(notifications);
    }

    private static AcpRunTranslation TranslateToolCall(
        JsonElement root, string sessionId)
    {
        var id = StringProp(root, "id") ?? string.Empty;
        var name = StringProp(root, "name") ?? "tool";
        var argsPreview = StringProp(root, "argsPreview");
        var update = new Dictionary<string, object?>
        {
            [SessionUpdateProperty] = "tool_call",
            ["toolCallId"] = id,
            ["title"] = name,
            ["name"] = name,
            ["kind"] = ToolKindFor(name),
            [StatusProperty] = "pending",
            [ContentProperty] = Array.Empty<object>(),
            ["locations"] = Array.Empty<object>(),
        };
        if (TryParseJson(argsPreview) is { } rawInput)
        {
            update["rawInput"] = rawInput;
        }
        return new AcpRunTranslation(
            [SessionUpdate(sessionId, update)], ToolCallId: id);
    }

    private static AcpRunTranslation TranslateToolResult(
        JsonElement root, string sessionId)
    {
        var id = StringProp(root, "id") ?? string.Empty;
        var name = StringProp(root, "name") ?? "tool";
        var ok = BoolProp(root, "ok");
        var denied = BoolProp(root, "denied");
        var preview = StringProp(root, "preview");
        var update = new Dictionary<string, object?>
        {
            [SessionUpdateProperty] = "tool_call_update",
            ["toolCallId"] = id,
            ["name"] = name,
            [StatusProperty] = ok && !denied ? CompletedStatus : "failed",
        };
        if (!string.IsNullOrEmpty(preview))
        {
            update[ContentProperty] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["type"] = ContentProperty,
                    [ContentProperty] = TextContent(preview),
                },
            };
        }
        return new AcpRunTranslation(
            [SessionUpdate(sessionId, update)],
            ToolResultCallId: id,
            ToolResultDenied: denied);
    }

    private static AcpRunTranslation TranslateApproval(JsonElement root)
    {
        var asked = new AcpApprovalAsked(
            StringProp(root, "callId") ?? string.Empty,
            StringProp(root, "toolName") ?? "tool",
            StringProp(root, "kind") ?? "http",
            StringProp(root, "argsPreview"),
            BoolProp(root, "canRemember"));
        return new AcpRunTranslation([], Approval: asked);
    }

    private static AcpRunTranslation TranslateQuestion(
        JsonElement root, string sessionId)
    {
        var callId = StringProp(root, "callId") ?? string.Empty;
        var tool = StringProp(root, "tool");
        string? questionText = StringProp(root, "question");
        var options = StringArrayProp(root, "options");
        var multiple = BoolProp(root, "multiple");
        var formItemCount = 0;
        if (root.TryGetProperty("questions", out var items)
            && items.ValueKind == JsonValueKind.Array)
        {
            formItemCount = items.GetArrayLength();
            if (formItemCount == 1 && items[0].ValueKind == JsonValueKind.Object)
            {
                var item = items[0];
                questionText = StringProp(item, "question") ?? questionText;
                options = StringArrayProp(item, "options");
                multiple = BoolProp(item, "multiple");
            }
        }

        var roundtrippable = !multiple
            && formItemCount <= 1
            && options is { Length: > 0 }
            && !string.IsNullOrWhiteSpace(questionText);
        if (roundtrippable)
        {
            return new AcpRunTranslation(
                [], Question: new AcpQuestionAsked(
                    callId, questionText!, options!, tool));
        }

        // RF-002: degradação honesta — ACP v1 não tem captura de texto
        // livre nem multi-seleção; a nota orienta o usuário sem fabricar
        // resposta e o timeout canônico da run segue valendo.
        var reason = multiple || formItemCount > 1
            ? "pergunta em formulário/multi-seleção"
            : "pergunta de texto livre";
        return new AcpRunTranslation(
            [ContentChunk(sessionId, "agent_message_chunk",
                $"[interactive question pending — {reason}; answer it in the OpenWebUI web UI or the run times out]")]);
    }

    private static AcpRunTranslation TranslateAutoGranted(
        JsonElement root, string sessionId)
    {
        // RF-003: auto-aprovação por regra lembrada/preset nunca fica
        // invisível — vira nota no update da tool call. A assinatura da
        // regra não é copiada (superfície de dados desnecessária).
        var id = StringProp(root, "callId") ?? string.Empty;
        var tool = StringProp(root, "tool") ?? "tool";
        var source = StringProp(root, "source") ?? "rule";
        var update = new Dictionary<string, object?>
        {
            [SessionUpdateProperty] = "tool_call_update",
            ["toolCallId"] = id,
            [ContentProperty] = new object[]
            {
                new Dictionary<string, object?>
                {
                    ["type"] = ContentProperty,
                    [ContentProperty] = TextContent(
                        $"auto-approved via remembered {source}: {tool}"),
                },
            },
        };
        return new AcpRunTranslation([SessionUpdate(sessionId, update)]);
    }

    private static string[]? StringArrayProp(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var node)
            || node.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        var values = new List<string>();
        foreach (var item in node.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                return null;
            }
            values.Add(item.GetString() ?? string.Empty);
        }
        return values.Count > 0 ? [.. values] : null;
    }

    private static AcpRunTranslation TranslateTasks(
        JsonElement root, string sessionId)
    {
        JsonElement arr = default;
        var found = false;
        if (root.ValueKind == JsonValueKind.Array)
        {
            arr = root;
            found = true;
        }
        else if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("tasks", out var tasks)
            && tasks.ValueKind == JsonValueKind.Array)
        {
            arr = tasks;
            found = true;
        }
        if (!found)
        {
            return Empty;
        }

        var entries = new List<object>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }
            var status = StringProp(item, StatusProperty) switch
            {
                "in_progress" => "in_progress",
                CompletedStatus => CompletedStatus,
                _ => "pending",
            };
            entries.Add(new Dictionary<string, object?>
            {
                [ContentProperty] = StringProp(item, ContentProperty) ?? string.Empty,
                ["priority"] = "medium",
                [StatusProperty] = status,
            });
        }
        return new AcpRunTranslation(
        [
            SessionUpdate(sessionId, new Dictionary<string, object?>
            {
                [SessionUpdateProperty] = "plan",
                ["entries"] = entries,
            }),
        ]);
    }

    private static AcpRunTranslation TranslateAdvisor(
        JsonElement root, string sessionId)
    {
        var text = StringProp(root, "text");
        return string.IsNullOrWhiteSpace(text)
            ? Empty
            : new AcpRunTranslation([ContentChunk(sessionId, "agent_thought_chunk", text)]);
    }

    private static AcpRunTranslation TranslateStatus(JsonElement root)
    {
        var status = StringProp(root, StatusProperty);
        if (status == "interrupted")
        {
            return new AcpRunTranslation(
                [],
                TerminalStatus: "failed",
                Error: SanitizeError(StringProp(root, "error") ?? "run interrupted"));
        }
        return status is CompletedStatus or "stopped" or "failed"
            ? new AcpRunTranslation([], TerminalStatus: status)
            : Empty;
    }

    private static object ContentChunk(
        string sessionId, string updateKind, string text) =>
        SessionUpdate(sessionId, new Dictionary<string, object?>
        {
            [SessionUpdateProperty] = updateKind,
            [ContentProperty] = TextContent(text),
        });

    private static object TextContent(string text) =>
        new Dictionary<string, object?>
        {
            ["type"] = "text",
            ["text"] = text,
        };

    private static string? ExtractReasoning(JsonElement delta)
    {
        if (delta.TryGetProperty("reasoning", out var reasoning)
            && reasoning.ValueKind == JsonValueKind.String
            && !string.IsNullOrEmpty(reasoning.GetString()))
        {
            return reasoning.GetString();
        }
        if (delta.TryGetProperty("reasoning_content", out var reasoningContent)
            && reasoningContent.ValueKind == JsonValueKind.String
            && !string.IsNullOrEmpty(reasoningContent.GetString()))
        {
            return reasoningContent.GetString();
        }
        if (delta.TryGetProperty("reasoning_details", out var details)
            && details.ValueKind == JsonValueKind.Array)
        {
            foreach (var detail in details.EnumerateArray())
            {
                if (detail.ValueKind == JsonValueKind.Object
                    && detail.TryGetProperty("text", out var text)
                    && text.ValueKind == JsonValueKind.String
                    && !string.IsNullOrEmpty(text.GetString()))
                {
                    return text.GetString();
                }
            }
        }
        return null;
    }

    private static string? StringProp(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(name, out var prop)
        && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static bool BoolProp(
        JsonElement root, string name, bool defaultValue = false) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(name, out var prop)
        && prop.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? prop.GetBoolean()
            : defaultValue;

    private static string? JsonText(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Object when element.TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.String => message.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => element.GetRawText(),
        };
}
