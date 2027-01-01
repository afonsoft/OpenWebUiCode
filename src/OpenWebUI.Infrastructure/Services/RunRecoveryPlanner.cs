using System.Text.Json;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Reconstrução de estado de uma run a partir dos eventos duráveis
/// (SPEC-20261016-run-recovery RF-003/004): o último <c>snapshot</c> é a
/// base; eventos posteriores são re-aplicados (<c>step_finished</c> abre o
/// conjunto de calls do round, <c>messages_added</c> repõe mensagens,
/// <c>tool_result</c> repõe resultados). Calls completas que não cruzaram
/// a fronteira <c>tool_execution_started</c> voltam como pendentes de
/// pré-execução; calls iniciadas/legadas/incompletas recebem resultado
/// sintético <c>interrupted/server restarted</c> e nunca são re-executadas.
/// </summary>
public static class RunRecoveryPlanner
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    /// <summary>Resultado sintético de tool call órfã (RF-004).</summary>
    public const string InterruptedToolResult =
        "{\"interrupted\":true,\"error\":\"server restarted\"}";

    private sealed record SnapshotPayload(
        int Round,
        List<ChatCompletionMessage>? Messages,
        List<ChatCompletionMessage>? ToolMessages,
        int StepCount,
        List<StepUsage>? StepUsages,
        int EmptyRounds,
        int LengthContinuations,
        string? ContinuedAnswer,
        int PendingTodos = -1,
        // RF-006: aditivo — snapshots antigos sem o campo desserializam
        // com null e o leaf continua sendo resolvido pelo kv autoritativo.
        string? ActiveLeaf = null);

    private sealed record StepFinishedPayload(
        int Round,
        List<string>? Calls,
        List<JsonElement>? CallDetails = null);

    private sealed record MessagesAddedPayload(
        List<ChatCompletionMessage>? Messages,
        List<ChatCompletionMessage>? ToolMessages);

    private sealed record ToolResultPayload(
        string? CallId,
        string? Output);

    /// <summary>
    /// Replay dos eventos (ordenados por <see cref="ChatRunEvent.Seq"/>).
    /// Retorna null quando não há snapshot válido — a run cai no legado.
    /// </summary>
    public static RunResumePlan? Replay(IReadOnlyList<ChatRunEvent> events)
    {
        var snapshot = events.LastOrDefault(
            e => e.Type == RunEventWriter.Types.Snapshot);
        if (snapshot is null)
        {
            return null;
        }

        var baseState = TryRead<SnapshotPayload>(snapshot.PayloadJson);
        if (baseState?.Messages is null)
        {
            return null;
        }

        var state = new ReplayState(baseState);
        var lastSeq = snapshot.Seq;
        foreach (var ev in events.Where(e => e.Seq > snapshot.Seq))
        {
            lastSeq = ev.Seq;
            ApplyEvent(ev, state);
        }

        var recovered = new List<RecoveredToolCall>();
        var unfinished = new List<PendingToolCallState>();
        foreach (var pending in state.PendingCalls)
        {
            if (!state.ExecutionBoundaryCompromised && IsRecoverable(pending, events))
            {
                recovered.Add(new RecoveredToolCall(
                    pending.Id, pending.Name!, pending.ArgumentsJson!));
            }
            else
            {
                unfinished.Add(pending);
            }
        }

        // RF-004: calls iniciadas, legadas ou sem metadata completa nunca
        // são re-executadas; fecha com resultado sintético interrupted.
        var synthetics = unfinished
            .Select(pending => new ChatCompletionMessage(
                "tool", InterruptedToolResult, ToolCallId: pending.Id))
            .ToList();
        state.Messages.AddRange(synthetics);
        state.ToolMessages.AddRange(synthetics);

        // Snapshot do topo do round R captura o estado pré-round: se o
        // completion de R terminou (step_finished), as mensagens já foram
        // re-aplicadas. Com calls pré-execução recuperáveis, o loop entra
        // no próprio round para completá-las antes do próximo completion;
        // sem elas, segue no round seguinte ao último step_finished.
        var resumeRound = state.LastFinishedRound is { } finishedRound
            ? recovered.Count > 0 ? finishedRound : finishedRound + 1
            : Math.Max(baseState.Round, 0);

        return new RunResumePlan(
            resumeRound,
            state.Messages,
            state.ToolMessages,
            baseState.StepCount,
            (baseState.StepUsages ?? []).ToList(),
            baseState.EmptyRounds,
            baseState.LengthContinuations,
            baseState.ContinuedAnswer ?? string.Empty,
            synthetics.Count,
            lastSeq,
            baseState.PendingTodos,
            recovered,
            baseState.ActiveLeaf);
    }

    private static bool IsRecoverable(
        PendingToolCallState pending, IReadOnlyList<ChatRunEvent> events)
    {
        if (pending is not
            {
                ExecutionStarted: false,
                Unrecoverable: false,
                OutputTruncated: false,
                Name: { Length: > 0 } name,
                ArgumentsJson: not null,
            })
        {
            return false;
        }
        return !IsAnswerBearingGate(name)
            || HasValidAnswerGate(events, pending.Id, name);
    }

    /// <summary>ask_user/plan_exit carregam a decisão como output semântico.
    /// Eles só são recuperáveis quando o fato durável do gate comprova o tipo
    /// esperado — e, no plan_exit, um artifact estrutural válido que evita
    /// reescrever o plano.</summary>
    private static bool HasValidAnswerGate(
        IReadOnlyList<ChatRunEvent> events, string callId, string toolName)
    {
        var expectedGate = toolName.Contains("plan_exit", StringComparison.OrdinalIgnoreCase)
            ? "plan_exit"
            : "ask_user";
        return ApprovalGateRecovery.LatestGate(events, callId) is { } gate
            && gate.Gate == expectedGate
            && string.Equals(gate.ToolName, toolName, StringComparison.OrdinalIgnoreCase)
            && ApprovalGateRecovery.HasValidArtifact(gate);
    }

    private static bool IsAnswerBearingGate(string name) =>
        name.Contains("ask_user", StringComparison.OrdinalIgnoreCase)
        || name.Contains("plan_exit", StringComparison.OrdinalIgnoreCase);

    /// <summary>Estado mutável acumulado pelo replay pós-snapshot.</summary>
    private sealed class ReplayState(SnapshotPayload baseState)
    {
        public List<ChatCompletionMessage> Messages { get; } =
            baseState.Messages!.ToList();
        public List<ChatCompletionMessage> ToolMessages { get; } =
            (baseState.ToolMessages ?? []).ToList();
        public List<PendingToolCallState> PendingCalls { get; } = [];
        public HashSet<string> StartedCallIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ResultCallIds { get; } = new(StringComparer.Ordinal);
        public bool ExecutionBoundaryCompromised { get; set; }
        public int? LastFinishedRound { get; set; }
    }

    private sealed class PendingToolCallState(string id, bool? outputTruncated)
    {
        public string Id { get; } = id;
        public bool? OutputTruncated { get; } = outputTruncated;
        public string? Name { get; set; }
        public string? ArgumentsJson { get; set; }
        public int MetadataMentions { get; set; }
        public bool ExecutionStarted { get; set; }
        public bool Unrecoverable { get; set; }
    }

    /// <summary>Aplica um evento pós-snapshot ao estado do replay.</summary>
    private static void ApplyEvent(ChatRunEvent ev, ReplayState state)
    {
        switch (ev.Type)
        {
            case RunEventWriter.Types.StepFinished:
                if (TryRead<StepFinishedPayload>(ev.PayloadJson) is { } finished)
                {
                    state.LastFinishedRound = finished.Round;
                    ApplyStepFinished(finished, state);
                }
                break;
            case RunEventWriter.Types.MessagesAdded:
                if (TryRead<MessagesAddedPayload>(ev.PayloadJson) is { } added)
                {
                    state.Messages.AddRange(added.Messages ?? []);
                    state.ToolMessages.AddRange(added.ToolMessages ?? []);
                    ApplyToolCallMetadata(added.Messages ?? [], state);
                }
                break;
            case RunEventWriter.Types.ToolExecutionStarted:
                if (ReadCallId(ev.PayloadJson) is { } startedId)
                {
                    state.StartedCallIds.Add(startedId);
                    foreach (var pending in state.PendingCalls.Where(
                        p => p.Id == startedId))
                    {
                        pending.ExecutionStarted = true;
                    }
                }
                else
                {
                    // Payload corrompido pode esconder a fronteira real de uma
                    // call mutável; neste delta nenhuma recuperação é segura.
                    state.ExecutionBoundaryCompromised = true;
                }
                break;
            case RunEventWriter.Types.ToolResult:
                if (TryRead<ToolResultPayload>(ev.PayloadJson) is { CallId: { } callId } result)
                {
                    state.ResultCallIds.Add(callId);
                    var tool = new ChatCompletionMessage(
                        "tool", result.Output ?? string.Empty,
                        ToolCallId: callId);
                    state.Messages.Add(tool);
                    state.ToolMessages.Add(tool);
                    state.PendingCalls.RemoveAll(p => p.Id == callId);
                }
                break;
        }
    }

    private static void ApplyStepFinished(
        StepFinishedPayload finished, ReplayState state)
    {
        var details = (finished.CallDetails ?? [])
            .Select(ReadStepFinishedCall)
            .Where(d => d.Id is { Length: > 0 })
            .GroupBy(d => d.Id!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        var ids = new List<string>();
        if (finished.Calls is { Count: > 0 })
        {
            ids.AddRange(finished.Calls.Where(id => !string.IsNullOrWhiteSpace(id)));
        }
        foreach (var id in ids)
        {
            if (state.ResultCallIds.Contains(id))
            {
                continue;
            }
            if (state.PendingCalls.Any(p => p.Id == id))
            {
                // Ids duplicados tornam a fronteira ambígua; conservadoramente
                // cai no resultado sintético em vez de arriscar side effect.
                state.PendingCalls.First(p => p.Id == id).Unrecoverable = true;
                continue;
            }
            state.PendingCalls.Add(new PendingToolCallState(
                id, details.TryGetValue(id, out var detail)
                    ? detail.OutputTruncated
                    : null)
            {
                ExecutionStarted = state.StartedCallIds.Contains(id),
            });
        }
    }

    private static (string? Id, bool? OutputTruncated) ReadStepFinishedCall(
        JsonElement detail)
    {
        if (detail.ValueKind != JsonValueKind.Object)
        {
            return (null, null);
        }
        var id = detail.TryGetProperty("id", out var idElement)
            && idElement.ValueKind == JsonValueKind.String
                ? idElement.GetString()
                : null;
        bool? outputTruncated = detail.TryGetProperty("outputTruncated", out var truncatedElement)
            && truncatedElement.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? truncatedElement.GetBoolean()
                : null;
        return (id, outputTruncated);
    }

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

    private static void ApplyToolCallMetadata(
        IReadOnlyList<ChatCompletionMessage> messages, ReplayState state)
    {
        if (state.PendingCalls.Count == 0)
        {
            return;
        }
        foreach (var message in messages)
        {
            if (string.IsNullOrWhiteSpace(message.ToolCallsJson))
            {
                continue;
            }
            foreach (var call in ParseToolCalls(message.ToolCallsJson))
            {
                foreach (var pending in state.PendingCalls.Where(
                    p => p.Id == call.Id))
                {
                    pending.MetadataMentions++;
                    if (pending.MetadataMentions > 1)
                    {
                        pending.Unrecoverable = true;
                        continue;
                    }
                    pending.Name = call.Name;
                    pending.ArgumentsJson = call.ArgumentsJson;
                }
            }
        }
    }

    private sealed record ParsedProviderCall(
        string Id, string Name, string ArgumentsJson);

    private static List<ParsedProviderCall> ParseToolCalls(string toolCallsJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(toolCallsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }
            var calls = new List<ParsedProviderCall>();
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                if (!element.TryGetProperty("id", out var idElement)
                    || idElement.ValueKind != JsonValueKind.String
                    || !element.TryGetProperty("function", out var function)
                    || function.ValueKind != JsonValueKind.Object
                    || !function.TryGetProperty("name", out var nameElement)
                    || nameElement.ValueKind != JsonValueKind.String
                    || !function.TryGetProperty("arguments", out var arguments))
                {
                    continue;
                }
                var argumentsJson = arguments.ValueKind switch
                {
                    JsonValueKind.String => arguments.GetString(),
                    JsonValueKind.Object or JsonValueKind.Array => arguments.GetRawText(),
                    _ => null,
                };
                if (idElement.GetString() is { Length: > 0 } id
                    && nameElement.GetString() is { Length: > 0 } name
                    && argumentsJson is not null)
                {
                    calls.Add(new ParsedProviderCall(id, name, argumentsJson));
                }
            }
            return calls;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Serializa o checkpoint do loop para o payload do snapshot.</summary>
    public static string SerializeCheckpoint(RunLoopCheckpoint checkpoint) =>
        JsonSerializer.Serialize(new SnapshotPayload(
            checkpoint.Round,
            checkpoint.Messages.ToList(),
            checkpoint.ToolMessages.ToList(),
            checkpoint.StepCount,
            checkpoint.StepUsages.ToList(),
            checkpoint.EmptyRounds,
            checkpoint.LengthContinuations,
            checkpoint.ContinuedAnswer,
            checkpoint.PendingTodos,
            checkpoint.ActiveLeaf), JsonOptions);

    /// <summary>
    /// Tenta executar leitura e indica se a operação foi bem-sucedida.
    /// </summary>
    private static T? TryRead<T>(string json) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
