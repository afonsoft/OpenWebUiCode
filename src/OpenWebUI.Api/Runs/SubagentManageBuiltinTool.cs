using System.Text.Json;
using OpenWebUI.Infrastructure.ChatTools;

namespace OpenWebUI.Api.Runs;

/// <summary>
/// <c>builtin:subagent_manage</c> — normalized lifecycle control plane for
/// delegated child runs. Read operations are scoped projections; mutations use
/// canonical pause/resume/stop semantics and never broaden the child's original
/// permission/tool/model envelope.
/// </summary>
public sealed class SubagentManageBuiltinTool(
    SubagentLifecycleService lifecycle) : IBuiltinChatTool
{
    /// <inheritdoc />
    public string Name => "subagent_manage";

    /// <inheritdoc />
    public string Description =>
        "Manage delegated subagent runs by stable run id: list children/team "
            + "members, inspect status, message, cancel, or resume. Targets "
            + "must be descendants of this run or explicit members of the same team.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "operation": {
              "type": "string",
              "enum": ["list", "status", "message", "cancel", "resume"],
              "description": "Lifecycle operation to perform."
            },
            "run_id": {
              "type": "string",
              "description": "Target child run id for status/message/cancel/resume."
            },
            "message": {
              "type": "string",
              "description": "Message for the child when operation=message (max 4000 chars)."
            },
            "scope": {
              "type": "string",
              "enum": ["children", "team"],
              "description": "List scope; default children."
            },
            "limit": {
              "type": "integer",
              "minimum": 1,
              "maximum": 50,
              "description": "Maximum list entries; default 20, hard cap 50."
            }
          },
          "required": ["operation"]
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Write;

    /// <summary>
    /// Returns true only for operations that are pure reads. The executor uses
    /// this narrow gate to let list/status run without an approval prompt;
    /// malformed JSON and all mutations stay in the normal approval pipeline.
    /// </summary>
    public static bool IsReadOnlyOperation(string argumentsJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            return doc.RootElement.TryGetProperty("operation", out var operation)
                && operation.ValueKind == JsonValueKind.String
                && operation.GetString()?.Trim().ToLowerInvariant()
                    is "list" or "status";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var operation = ReadString(args, "operation")?.Trim().ToLowerInvariant();
        if (operation is not ("list" or "status" or "message" or "cancel" or "resume"))
        {
            return InvalidArgs("'operation' deve ser list, status, message, cancel ou resume.");
        }

        var scope = ReadString(args, "scope")?.Trim().ToLowerInvariant() ?? "children";
        if (scope is not ("children" or "team"))
        {
            return InvalidArgs("'scope' deve ser children ou team.");
        }
        int? limit = null;
        if (args.TryGetProperty("limit", out var limitEl)
            && limitEl.ValueKind == JsonValueKind.Number
            && limitEl.TryGetInt32(out var parsedLimit))
        {
            limit = parsedLimit;
        }

        return operation switch
        {
            "list" => await ListAsync(context, scope, limit, ct),
            "status" => await StatusAsync(args, context, ct),
            "message" => await MessageAsync(args, context, ct),
            "cancel" => await CancelAsync(args, context, ct),
            _ => await ResumeAsync(args, context, ct),
        };
    }

    private async Task<BuiltinToolResult> ListAsync(
        BuiltinToolContext context, string scope, int? limit, CancellationToken ct)
    {
        var items = await lifecycle.ListAsync(
            context.UserId, context.RunId, context.ChatId, scope, limit, ct);
        return new BuiltinToolResult(
            $"{items.Count} run(s) de subagente no escopo {scope}.",
            new
            {
                operation = "list",
                outcome = "ok",
                scope,
                count = items.Count,
                items = items.Select(PayloadOf).ToList(),
            });
    }

    private async Task<BuiltinToolResult> StatusAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        if (!TryReadTarget(args, out var runId))
        {
            return InvalidArgs("'run_id' é obrigatório para status.");
        }
        var item = await lifecycle.StatusAsync(
            context.UserId, context.RunId, context.ChatId, runId, ct);
        return item is null
            ? Forbidden("status")
            : new BuiltinToolResult(
                $"Run {item.RunId}: {item.Lifecycle}.",
                new { operation = "status", outcome = "ok", item = PayloadOf(item) });
    }

    private async Task<BuiltinToolResult> MessageAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        if (!TryReadTarget(args, out var runId))
        {
            return InvalidArgs("'run_id' é obrigatório para message.");
        }
        var message = ReadString(args, "message");
        if (string.IsNullOrWhiteSpace(message))
        {
            return InvalidArgs("'message' é obrigatório para message.");
        }
        var result = await lifecycle.MessageAsync(
            context.UserId, context.RunId, context.ChatId, runId, message, ct);
        return result is null
            ? Forbidden("message")
            : MutationResult("message", result, "Mensagem lifecycle processada.");
    }

    private async Task<BuiltinToolResult> CancelAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        if (!TryReadTarget(args, out var runId))
        {
            return InvalidArgs("'run_id' é obrigatório para cancel.");
        }
        var result = await lifecycle.CancelAsync(
            context.UserId, context.RunId, context.ChatId, runId, ct);
        return result is null
            ? Forbidden("cancel")
            : MutationResult("cancel", result, "Cancelamento lifecycle processado.");
    }

    private async Task<BuiltinToolResult> ResumeAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        if (!TryReadTarget(args, out var runId))
        {
            return InvalidArgs("'run_id' é obrigatório para resume.");
        }
        var result = await lifecycle.ResumeAsync(
            context.UserId, context.RunId, context.ChatId, runId, ct);
        return result is null
            ? Forbidden("resume")
            : MutationResult("resume", result, "Resume lifecycle processado.");
    }

    private static object PayloadOf(SubagentLifecycleItem item) => new
    {
        RunId = item.RunId,
        ChatId = item.ChatId,
        ParentRunId = item.ParentRunId,
        Status = item.Status,
        Lifecycle = item.Lifecycle,
        CreatedAt = item.CreatedAt,
        StartedAt = item.StartedAt,
        CompletedAt = item.CompletedAt,
        TeamId = item.TeamId,
        TeamRole = item.TeamRole,
        IsolationKind = item.IsolationKind,
    };

    private static BuiltinToolResult MutationResult(
        string operation, SubagentLifecycleActionResult result, string text) =>
        new(text, new
        {
            operation,
            outcome = result.Outcome,
            runId = result.RunId,
            chatId = result.ChatId,
            artifactId = result.ArtifactId,
        });

    private static bool TryReadTarget(JsonElement args, out string runId)
    {
        runId = ReadString(args, "run_id")?.Trim() ?? string.Empty;
        return runId.Length > 0;
    }

    private static string? ReadString(JsonElement args, string property) =>
        args.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static BuiltinToolResult InvalidArgs(string text) =>
        new(text, new { outcome = "invalid_args" },
            Refused: true, RefuseReason: "invalid_args",
            ErrorCode: "subagent_invalid_args", ErrorRetryable: false);

    private static BuiltinToolResult Forbidden(string operation) =>
        new("Run alvo não encontrada ou fora do escopo autorizado deste subagente.",
            new { operation, outcome = "forbidden" },
            Refused: true, RefuseReason: "forbidden",
            ErrorCode: "subagent_forbidden", ErrorRetryable: false);
}
