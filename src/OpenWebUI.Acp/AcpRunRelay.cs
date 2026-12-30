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
        var context = new RelayContext(http, send, approvalAsync, sessionId, runId, ct, questionAsync);
        await context.RunAsync();

        if (context.State.Error is not null)
        {
            return new AcpRelayResult(FailedStatus, context.State.Error);
        }
        return new AcpRelayResult(context.State.TerminalStatus ?? FailedStatus, null);
    }

    private sealed class RelayContext(
        HttpClient http,
        Action<object> send,
        Func<AcpApprovalAsked, CancellationToken, Task<bool>> approvalAsync,
        string sessionId,
        string runId,
        CancellationToken ct,
        Func<AcpQuestionAsked, CancellationToken, Task>? questionAsync)
    {
        public RelayState State { get; } = new();

        private bool _streamFailed;

        public async Task RunAsync()
        {
            await ReadStreamAsync();
            await PollUntilTerminalAsync();
        }

        private async Task ProcessTranslationAsync(AcpRunTranslation translation)
        {
            if (translation.ToolCallId is { Length: > 0 } createdId)
            {
                State.PendingTools.Add(createdId);
            }

            if (translation is { ToolResultCallId: { Length: > 0 } resultId, ToolResultDenied: false }
                && State.PendingTools.Contains(resultId)
                && State.InProgressTools.Add(resultId))
            {
                send(AcpRunTranslator.ToolCallStatusNotification(
                    sessionId, resultId, "in_progress"));
            }

            foreach (var notification in translation.Notifications)
            {
                send(notification);
            }

            if (translation.Approval is { } approval
                && State.ApprovalsInFlight.Add(approval.CallId))
            {
                try
                {
                    var approved = await approvalAsync(approval, ct);
                    if (approved)
                    {
                        State.InProgressTools.Add(approval.CallId);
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
                    State.ApprovalsInFlight.Remove(approval.CallId);
                    State.ApprovalsRequested.Add(approval.CallId);
                }
            }

            if (translation.Question is { } question
                && questionAsync is not null
                && State.QuestionsInFlight.Add(question.CallId))
            {
                try
                {
                    await questionAsync(question, ct);
                }
                finally
                {
                    State.QuestionsInFlight.Remove(question.CallId);
                    State.QuestionsRequested.Add(question.CallId);
                }
            }

            if (translation.TerminalStatus is not null)
            {
                State.TerminalStatus = translation.TerminalStatus;
            }
            if (translation.Error is not null)
            {
                State.Error = translation.Error;
            }
        }

        private async Task ProcessDataAsync(string? eventName, string data)
        {
            var translation = AcpRunTranslator.Translate(eventName, data, sessionId);
            await ProcessTranslationAsync(translation);
        }

        private async Task ReadStreamAsync()
        {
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
                while (State.TerminalStatus is null
                    && State.Error is null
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
                        State.LastSeq = Math.Max(State.LastSeq, processedSeq);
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
                _streamFailed = true;
            }
        }

        private async Task PollUntilTerminalAsync()
        {
            while (State.TerminalStatus is null && State.Error is null)
            {
                ct.ThrowIfCancellationRequested();
                var root = await FetchEventsRootAsync();
                await ProcessPollEventsAsync(root);
                await ProcessPendingApprovalAsync(root);
                await ProcessPendingQuestionAsync(root);
                ApplyTerminalState(root);
                if (State.TerminalStatus is not null || State.Error is not null)
                {
                    break;
                }
                await Task.Delay(PollInterval, ct);
            }
        }

        private async Task<JsonElement> FetchEventsRootAsync()
        {
            try
            {
                using var response = await http.GetAsync(
                    $"/api/v1/chats/{Uri.EscapeDataString(sessionId)}/runs/{Uri.EscapeDataString(runId)}/events?lastSeq={State.LastSeq}",
                    ct);
                response.EnsureSuccessStatusCode();
                await using var content = await response.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(content, cancellationToken: ct);
                return doc.RootElement.Clone();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (!_streamFailed)
                {
                    throw;
                }
                throw new InvalidOperationException(
                    $"stream da run indisponível e polling falhou: {ex.Message}", ex);
            }
        }

        private async Task ProcessPollEventsAsync(JsonElement root)
        {
            if (!root.TryGetProperty("events", out var events)
                || events.ValueKind != JsonValueKind.Array)
            {
                return;
            }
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
                    State.LastSeq = Math.Max(State.LastSeq, seqNode.GetInt32());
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

        private async Task ProcessPendingApprovalAsync(JsonElement root)
        {
            if (!root.TryGetProperty("pendingApproval", out var pending)
                || pending.ValueKind != JsonValueKind.Object)
            {
                return;
            }
            var approvalTranslation = AcpRunTranslator.Translate(
                "approval_asked", pending.GetRawText(), sessionId);
            if (approvalTranslation.Approval is { } pendingApproval
                && !State.ApprovalsRequested.Contains(pendingApproval.CallId)
                && !State.ApprovalsInFlight.Contains(pendingApproval.CallId))
            {
                await ProcessTranslationAsync(approvalTranslation);
            }
        }

        private async Task ProcessPendingQuestionAsync(JsonElement root)
        {
            if (questionAsync is null
                || !root.TryGetProperty("pendingQuestion", out var pendingQuestionNode)
                || pendingQuestionNode.ValueKind != JsonValueKind.Object)
            {
                return;
            }
            var pendingCallId = pendingQuestionNode.TryGetProperty("callId", out var cid)
                && cid.ValueKind == JsonValueKind.String
                ? cid.GetString()
                : null;
            // Dedup por callId cobre também a degradação (sem record de
            // pergunta): a nota visível não pode repetir a cada poll.
            if (pendingCallId is null
                || State.QuestionsRequested.Contains(pendingCallId)
                || State.QuestionsInFlight.Contains(pendingCallId))
            {
                return;
            }
            var questionTranslation = AcpRunTranslator.Translate(
                "question_asked", pendingQuestionNode.GetRawText(), sessionId);
            if (questionTranslation.Question is null)
            {
                State.QuestionsInFlight.Add(pendingCallId);
                try
                {
                    await ProcessTranslationAsync(questionTranslation);
                }
                finally
                {
                    State.QuestionsInFlight.Remove(pendingCallId);
                    State.QuestionsRequested.Add(pendingCallId);
                }
            }
            else
            {
                await ProcessTranslationAsync(questionTranslation);
            }
        }

        private void ApplyTerminalState(JsonElement root)
        {
            if (root.TryGetProperty("status", out var statusNode)
                && statusNode.ValueKind == JsonValueKind.String
                && statusNode.GetString() is "completed" or "stopped" or FailedStatus or "interrupted")
            {
                State.TerminalStatus = statusNode.GetString() == "interrupted"
                    ? FailedStatus
                    : statusNode.GetString();
            }
            if (root.TryGetProperty("error", out var errorNode)
                && errorNode.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(errorNode.GetString()))
            {
                State.Error = AcpRunTranslator.SanitizeError(errorNode.GetString()!);
            }
        }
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
