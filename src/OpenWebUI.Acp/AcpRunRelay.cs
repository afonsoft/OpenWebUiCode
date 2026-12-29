using System.Text.Json;

namespace OpenWebUI.Acp;

/// <summary>
/// Relay da stream/backlog de uma run OpenWebUiCode para notifications ACP.
/// O backend continua sendo o executor; esta classe só consome eventos,
/// aciona a ponte de aprovação e determina o estado terminal.
/// </summary>
internal static class AcpRunRelay
{
    private const string FailedStatus = "failed";

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>Faz relay de uma run até seu estado terminal.</summary>
    public static async Task<AcpRelayResult> RelayAsync(
        HttpClient http,
        Action<object> send,
        Func<AcpApprovalAsked, CancellationToken, Task<bool>> approvalAsync,
        string sessionId,
        string runId,
        CancellationToken ct,
        Func<AcpQuestionAsked, CancellationToken, Task>? questionAsync = null)
    {
        var state = new RelayState();

        async Task ProcessTranslationAsync(AcpRunTranslation translation)
        {
            if (translation.ToolCallId is { Length: > 0 } createdId)
            {
                state.PendingTools.Add(createdId);
            }

            if (translation is { ToolResultCallId: { Length: > 0 } resultId, ToolResultDenied: false }
                && state.PendingTools.Contains(resultId)
                && state.InProgressTools.Add(resultId))
            {
                send(AcpRunTranslator.ToolCallStatusNotification(
                    sessionId, resultId, "in_progress"));
            }

            foreach (var notification in translation.Notifications)
            {
                send(notification);
            }

            if (translation.Approval is { } approval
                && state.ApprovalsInFlight.Add(approval.CallId))
            {
                try
                {
                    var approved = await approvalAsync(approval, ct);
                    if (approved)
                    {
                        state.InProgressTools.Add(approval.CallId);
                        send(AcpRunTranslator.ToolCallStatusNotification(
                            sessionId, approval.CallId, "in_progress"));
                    }
                    else
                    {
                        send(AcpRunTranslator.ToolCallStatusNotification(
                            sessionId, approval.CallId, FailedStatus));
                    }
                }
                finally
                {
                    state.ApprovalsInFlight.Remove(approval.CallId);
                    state.ApprovalsRequested.Add(approval.CallId);
                }
            }

            if (translation.Question is { } question
                && questionAsync is not null
                && state.QuestionsInFlight.Add(question.CallId))
            {
                try
                {
                    await questionAsync(question, ct);
                }
                finally
                {
                    state.QuestionsInFlight.Remove(question.CallId);
                    state.QuestionsRequested.Add(question.CallId);
                }
            }

            if (translation.TerminalStatus is not null)
            {
                state.TerminalStatus = translation.TerminalStatus;
            }
            if (translation.Error is not null)
            {
                state.Error = translation.Error;
            }
        }

        async Task ProcessDataAsync(string? eventName, string data)
        {
            var translation = AcpRunTranslator.Translate(eventName, data, sessionId);
            await ProcessTranslationAsync(translation);
        }

        var streamFailed = false;
        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"/api/v1/chats/{Uri.EscapeDataString(sessionId)}/runs/{Uri.EscapeDataString(runId)}/stream");
            using var response = await http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream);
            string? eventName = null;
            int? eventSeq = null;
            while (state.TerminalStatus is null
                && state.Error is null
                && await reader.ReadLineAsync(ct) is { } line)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line) || line.StartsWith(':'))
                {
                    continue;
                }
                if (line.StartsWith("id:", StringComparison.Ordinal))
                {
                    eventSeq = int.TryParse(line["id:".Length..].Trim(), out var seq)
                        ? seq
                        : null;
                    continue;
                }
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
                if (data == "[DONE]")
                {
                    break;
                }
                await ProcessDataAsync(eventName, data);
                if (eventSeq is { } processedSeq)
                {
                    state.LastSeq = Math.Max(state.LastSeq, processedSeq);
                }
                eventSeq = null;
                eventName = null;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            streamFailed = true;
        }

        while (state.TerminalStatus is null && state.Error is null)
        {
            ct.ThrowIfCancellationRequested();
            JsonElement root;
            try
            {
                using var response = await http.GetAsync(
                    $"/api/v1/chats/{Uri.EscapeDataString(sessionId)}/runs/{Uri.EscapeDataString(runId)}/events?lastSeq={state.LastSeq}",
                    ct);
                response.EnsureSuccessStatusCode();
                await using var content = await response.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(content, cancellationToken: ct);
                root = doc.RootElement.Clone();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (!streamFailed)
                {
                    throw;
                }
                throw new InvalidOperationException(
                    $"stream da run indisponível e polling falhou: {ex.Message}", ex);
            }

            if (root.TryGetProperty("events", out var events)
                && events.ValueKind == JsonValueKind.Array)
            {
                var ordered = events.EnumerateArray()
                    .OrderBy(e => e.TryGetProperty("seq", out var seq)
                        && seq.ValueKind == JsonValueKind.Number
                        ? seq.GetInt32()
                        : 0)
                    .ToArray();
                foreach (var item in ordered)
                {
                    if (item.TryGetProperty("seq", out var seqNode)
                        && seqNode.ValueKind == JsonValueKind.Number)
                    {
                        state.LastSeq = Math.Max(state.LastSeq, seqNode.GetInt32());
                    }
                    if (!item.TryGetProperty("payload", out var payloadNode)
                        || payloadNode.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }
                    foreach (var (eventName, data) in AcpRunTranslator.ParseEventBlock(
                        payloadNode.GetString() ?? string.Empty))
                    {
                        await ProcessDataAsync(eventName, data);
                    }
                }
            }

            if (root.TryGetProperty("pendingApproval", out var pending)
                && pending.ValueKind == JsonValueKind.Object)
            {
                var approvalTranslation = AcpRunTranslator.Translate(
                    "approval_asked", pending.GetRawText(), sessionId);
                if (approvalTranslation.Approval is { } pendingApproval
                    && !state.ApprovalsRequested.Contains(pendingApproval.CallId)
                    && !state.ApprovalsInFlight.Contains(pendingApproval.CallId))
                {
                    await ProcessTranslationAsync(approvalTranslation);
                }
            }

            if (questionAsync is not null
                && root.TryGetProperty("pendingQuestion", out var pendingQuestionNode)
                && pendingQuestionNode.ValueKind == JsonValueKind.Object)
            {
                var pendingCallId = pendingQuestionNode.TryGetProperty("callId", out var cid)
                    && cid.ValueKind == JsonValueKind.String
                    ? cid.GetString()
                    : null;
                // Dedup por callId cobre também a degradação (sem record de
                // pergunta): a nota visível não pode repetir a cada poll.
                if (pendingCallId is not null
                    && !state.QuestionsRequested.Contains(pendingCallId)
                    && !state.QuestionsInFlight.Contains(pendingCallId))
                {
                    var questionTranslation = AcpRunTranslator.Translate(
                        "question_asked", pendingQuestionNode.GetRawText(), sessionId);
                    if (questionTranslation.Question is null)
                    {
                        state.QuestionsInFlight.Add(pendingCallId);
                        try
                        {
                            await ProcessTranslationAsync(questionTranslation);
                        }
                        finally
                        {
                            state.QuestionsInFlight.Remove(pendingCallId);
                            state.QuestionsRequested.Add(pendingCallId);
                        }
                    }
                    else
                    {
                        await ProcessTranslationAsync(questionTranslation);
                    }
                }
            }

            if (root.TryGetProperty("status", out var statusNode)
                && statusNode.ValueKind == JsonValueKind.String
                && statusNode.GetString() is "completed" or "stopped" or FailedStatus or "interrupted")
            {
                state.TerminalStatus = statusNode.GetString() == "interrupted"
                    ? FailedStatus
                    : statusNode.GetString();
            }
            if (root.TryGetProperty("error", out var errorNode)
                && errorNode.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(errorNode.GetString()))
            {
                state.Error = AcpRunTranslator.SanitizeError(errorNode.GetString()!);
            }
            if (state.TerminalStatus is not null || state.Error is not null)
            {
                break;
            }
            await Task.Delay(PollInterval, ct);
        }

        if (state.Error is not null)
        {
            return new AcpRelayResult(FailedStatus, state.Error);
        }
        return new AcpRelayResult(state.TerminalStatus ?? FailedStatus, null);
    }

    private sealed class RelayState
    {
        public int LastSeq { get; set; }
        public string? TerminalStatus { get; set; }
        public string? Error { get; set; }
        public HashSet<string> PendingTools { get; } = new(StringComparer.Ordinal);
        public HashSet<string> InProgressTools { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ApprovalsInFlight { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ApprovalsRequested { get; } = new(StringComparer.Ordinal);
        public HashSet<string> QuestionsInFlight { get; } = new(StringComparer.Ordinal);
        public HashSet<string> QuestionsRequested { get; } = new(StringComparer.Ordinal);
    }
}
