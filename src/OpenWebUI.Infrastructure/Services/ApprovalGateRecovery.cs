using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>Fato durável sanitizado de um gate de aprovação/pergunta aberto.</summary>
public sealed record ApprovalGateOpen(
    string CallId,
    string Gate,
    string ToolName,
    string ArgPattern,
    bool CanRemember,
    JsonElement Asked,
    string? PlanPath,
    string? SessionPlanPath,
    long Seq,
    long CreatedAt);

/// <summary>
/// Parser conservador de <c>approval_gate_opened</c>. Payload incompleto,
/// gate desconhecido ou artifact inválido nunca vira pendência recuperável.
/// </summary>
public static class ApprovalGateRecovery
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    /// <summary>Último fato de gate aberto íntegro da call, mesmo que já decidido/fechado.</summary>
    public static ApprovalGateOpen? LatestGate(
        IEnumerable<ChatRunEvent> events, string callId)
    {
        foreach (var ev in events
            .Where(e => e.Type == RunEventWriter.Types.ApprovalGateOpened)
            .OrderByDescending(e => e.Seq))
        {
            if (Parse(ev.PayloadJson) is { } gate)
            {
                if (gate.CallId == callId)
                {
                    return gate with { Seq = ev.Seq, CreatedAt = ev.CreatedAt };
                }
                continue;
            }
            // Um fato mais novo corrompido não pode ser descartado em favor
            // de um fato antigo: quando o callId é legível e coincide — ou
            // quando o JSON está tão corrompido que nem a atribuição é
            // comprovável — a recuperação falha fechado.
            if (ReadCallId(ev.PayloadJson) is not { } corruptCallId
                || corruptCallId == callId)
            {
                return null;
            }
        }
        return null;
    }

    /// <summary>Fato aberto que ainda representa uma pendência real da call.</summary>
    public static ApprovalGateOpen? PendingGate(
        IEnumerable<ChatRunEvent> events, string callId)
    {
        var materialized = events.ToList();
        var gate = LatestGate(materialized, callId);
        if (gate is null || !HasValidArtifact(gate))
        {
            return null;
        }
        foreach (var ev in materialized.Where(e => e.Seq > gate.Seq))
        {
            if (ev.Type is not (RunEventWriter.Types.ToolExecutionStarted
                or RunEventWriter.Types.ToolResult
                or PermissionPromptSuggestionService.ApprovalDecisionType))
            {
                continue;
            }
            // Evento de fechamento sem callId legível pode esconder a
            // fronteira desta call; atribuição ambígua falha fechado.
            if (ReadCallId(ev.PayloadJson) is not { } closingCallId
                || closingCallId == callId)
            {
                return null;
            }
        }
        return gate;
    }

    /// <summary>Gates ainda pendentes na run, ordenados pelo seq de abertura.</summary>
    public static IReadOnlyList<ApprovalGateOpen> PendingGates(
        IEnumerable<ChatRunEvent> events)
    {
        var materialized = events.ToList();
        return materialized
            .Where(e => e.Type == RunEventWriter.Types.ApprovalGateOpened)
            .Select(e => Parse(e.PayloadJson)?.CallId)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Select(id => PendingGate(materialized, id))
            .OfType<ApprovalGateOpen>()
            .OrderBy(g => g.Seq)
            .ToList();
    }

    /// <summary>Payload asked tipado para projeção/pendência; null quando inválido.</summary>
    public static object? AskedPayload(ApprovalGateOpen gate)
    {
        try
        {
            var json = gate.Asked.GetRawText();
            return gate.Gate == "tool"
                ? JsonSerializer.Deserialize<RunApprovalAskedEvent>(json, JsonOptions)
                : JsonSerializer.Deserialize<RunQuestionAskedEvent>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Artifact de plan_exit íntegro; outros gates não exigem artifact.</summary>
    public static bool HasValidArtifact(ApprovalGateOpen gate) =>
        gate.Gate != "plan_exit" || IsValidPlanPath(gate.PlanPath);

    /// <summary>Valida path relativo do artifact de plano dentro de .openwebui/plans.</summary>
    private static bool IsValidPlanPath(string? path) =>
        path is not null
        && path.StartsWith(".openwebui/plans/", StringComparison.Ordinal)
        && path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
        && path.Length > ".openwebui/plans/".Length
        && !path.Contains("..", StringComparison.Ordinal)
        && !path.Contains('\\', StringComparison.Ordinal)
        && !path.Any(char.IsControl);

    private static ApprovalGateOpen? Parse(string payloadJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryString(root, "callId", out var callId)
                || !TryString(root, "gate", out var gate)
                || gate is not ("tool" or "ask_user" or "plan_exit")
                || !TryString(root, "toolName", out var toolName)
                || !TryString(root, "argPattern", out var argPattern)
                || !root.TryGetProperty("canRemember", out var canRememberElement)
                || canRememberElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !root.TryGetProperty("asked", out var asked)
                || asked.ValueKind != JsonValueKind.Object
                || !HasValidAskedPayload(gate, callId, toolName, asked))
            {
                return null;
            }
            var planPath = OptionalString(root, "planPath");
            var sessionPlanPath = OptionalString(root, "sessionPlanPath");
            if (sessionPlanPath is not null && !IsSafeRelativePath(sessionPlanPath))
            {
                return null;
            }
            return new ApprovalGateOpen(
                callId, gate, toolName, argPattern,
                canRememberElement.GetBoolean(), asked.Clone(),
                planPath, sessionPlanPath, 0, 0);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool HasValidAskedPayload(
        string gate, string callId, string toolName, JsonElement asked)
    {
        if (!TryString(asked, "callId", out var askedCallId)
            || askedCallId != callId)
        {
            return false;
        }
        if (gate == "tool")
        {
            return TryString(asked, "toolName", out var askedToolName)
                && string.Equals(askedToolName, toolName, StringComparison.OrdinalIgnoreCase)
                && TryString(asked, "kind", out _);
        }
        var validToolMetadata = !asked.TryGetProperty("tool", out var askedTool)
            || askedTool.ValueKind == JsonValueKind.Null
            || (askedTool.ValueKind == JsonValueKind.String
                && string.Equals(askedTool.GetString(), toolName,
                    StringComparison.OrdinalIgnoreCase));
        return validToolMetadata
            && TryString(asked, "question", out _)
            && asked.TryGetProperty("options", out var options)
            && options.ValueKind == JsonValueKind.Array
            && asked.TryGetProperty("multiple", out var multiple)
            && multiple.ValueKind is JsonValueKind.True or JsonValueKind.False;
    }

    private static bool IsSafeRelativePath(string path) =>
        !Path.IsPathRooted(path)
        && !path.Contains("..", StringComparison.Ordinal)
        && !path.Contains('\\', StringComparison.Ordinal)
        && !path.Any(char.IsControl);

    private static bool TryString(
        JsonElement root, string name, [NotNullWhen(true)] out string? value)
    {
        value = root.TryGetProperty(name, out var element)
            && element.ValueKind == JsonValueKind.String
                ? element.GetString()
                : null;
        return !string.IsNullOrWhiteSpace(value);
    }

    private static string? OptionalString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var element)
        && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;

    private static string? ReadCallId(string payloadJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("callId", out var idElement)
                && idElement.ValueKind == JsonValueKind.String
                    ? idElement.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
