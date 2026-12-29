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
    private const string OperationList = "list";
    private const string OperationStatus = "status";
    private const string OperationMessage = "message";
    private const string OperationCancel = "cancel";
    private const string OperationResume = "resume";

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
                    is OperationList or OperationStatus;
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
        if (operation is not (OperationList or OperationStatus or OperationMessage or OperationCancel or OperationResume))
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
            OperationList => await ListAsync(context, scope, limit, ct),
            OperationStatus => await StatusAsync(args, context, ct),
            OperationMessage => await MessageAsync(args, context, ct),
            OperationCancel => await CancelAsync(args, context, ct),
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
                operation = OperationList,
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
            ? Forbidden(OperationStatus)
            : new BuiltinToolResult(
                $"Run {item.RunId}: {item.Lifecycle}.",
                new { operation = OperationStatus, outcome = "ok", item = PayloadOf(item) });
    }

    private async Task<BuiltinToolResult> MessageAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        if (!TryReadTarget(args, out var runId))
        {
            return InvalidArgs("'run_id' é obrigatório para message.");
        }
        var message = ReadString(args, OperationMessage);
        if (string.IsNullOrWhiteSpace(message))
        {
            return InvalidArgs("'message' é obrigatório para message.");
        }
        var result = await lifecycle.MessageAsync(
            context.UserId, context.RunId, context.ChatId, runId, message, ct);
        return result is null
            ? Forbidden(OperationMessage)
            : MutationResult(OperationMessage, result, "Mensagem lifecycle processada.");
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
            ? Forbidden(OperationCancel)
            : MutationResult(OperationCancel, result, "Cancelamento lifecycle processado.");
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
            ? Forbidden(OperationResume)
            : MutationResult(OperationResume, result, "Resume lifecycle processado.");
    }

    private static object PayloadOf(SubagentLifecycleItem item) => new
    {
        item.RunId,
        item.ChatId,
        item.ParentRunId,
        item.Status,
        item.Lifecycle,
        item.CreatedAt,
        item.StartedAt,
        item.CompletedAt,
        item.TeamId,
        item.TeamRole,
        item.IsolationKind,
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
