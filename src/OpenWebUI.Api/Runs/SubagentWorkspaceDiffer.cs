using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Api.Runs;

/// <summary>Evento estrutural do stream do workspace (SPEC-20261228 §5.2).</summary>
public sealed record WorkspaceStreamEvent(string Type, object Payload);

/// <summary>
/// Diff puro entre dois snapshots consecutivos do workspace — fonte dos
/// eventos estruturais do stream (SPEC-20261228-subagent-parallel-workspace
/// §5.2): created/status/progress/input/artifact/consolidation. Nunca emite
/// content delta de transcript nem tool output.
/// </summary>
public static class SubagentWorkspaceDiffer
{
    /// <summary>Calcula os eventos estruturais entre duas projeções — na
    /// ordem estável dos itens do snapshot mais novo.</summary>
    public static IReadOnlyList<WorkspaceStreamEvent> Diff(
        SubagentWorkspaceSnapshot? previous, SubagentWorkspaceSnapshot next)
    {
        var events = new List<WorkspaceStreamEvent>();
        var before = previous?.Items.ToDictionary(i => i.ChatId)
            ?? new Dictionary<string, SubagentWorkspaceItem>();

        foreach (var item in next.Items)
        {
            if (!before.TryGetValue(item.ChatId, out var old))
            {
                events.Add(new WorkspaceStreamEvent("subagent_created", new
                {
                    chatId = item.ChatId,
                    runId = item.RunId,
                    parentRunId = item.ParentRunId,
                    order = item.Order,
                    title = item.Title,
                    targetScope = item.TargetScope,
                    status = StatusName(item.Status),
                }));
                DiffPendencias(events, null, item);
                continue;
            }

            if (old.Status != item.Status || old.CoarseStatus != item.CoarseStatus)
            {
                events.Add(new WorkspaceStreamEvent("subagent_status_changed", new
                {
                    chatId = item.ChatId,
                    runId = item.RunId,
                    status = StatusName(item.Status),
                    coarseStatus = item.CoarseStatus,
                    phase = item.Phase,
                    currentStepLabel = item.CurrentStepLabel,
                    activeElapsedSeconds = item.ActiveElapsedSeconds,
                }));
            }
            else if (old.Phase != item.Phase
                || old.CurrentStepLabel != item.CurrentStepLabel
                || old.Step != item.Step
                || old.MaxSteps != item.MaxSteps)
            {
                events.Add(new WorkspaceStreamEvent("subagent_progress", new
                {
                    chatId = item.ChatId,
                    runId = item.RunId,
                    phase = item.Phase,
                    label = item.CurrentStepLabel,
                    step = item.Step,
                    maxSteps = item.MaxSteps,
                }));
            }

            DiffPendencias(events, old, item);
            DiffArtifacts(events, item, old);
        }

        if (previous is null || previous.AggregateStatus != next.AggregateStatus)
        {
            events.Add(new WorkspaceStreamEvent("consolidation_updated", new
            {
                aggregateStatus = AggregateName(next.AggregateStatus),
                total = next.Items.Count,
                needsAttention = next.Items.Count(i => i.Status
                    is SubagentCanonicalStatus.AwaitingInput
                    or SubagentCanonicalStatus.Error
                    or SubagentCanonicalStatus.Interrupted),
                finished = next.Items.Count(i =>
                    i.Status == SubagentCanonicalStatus.Finished),
            }));
        }

        return events;
    }

    /// <summary>Evento inicial de attach — snapshot completo (§5.2).</summary>
    public static WorkspaceStreamEvent SnapshotEvent(SubagentWorkspaceSnapshot snapshot) =>
        new("workspace_snapshot", snapshot);

    private static void DiffPendencias(
        List<WorkspaceStreamEvent> events,
        SubagentWorkspaceItem? old, SubagentWorkspaceItem item)
    {
        EmitInput(events, item.ChatId, item.RunId, "approval",
            old?.HasPendingApproval ?? false, item.HasPendingApproval,
            item.PendingApprovalCallId);
        EmitInput(events, item.ChatId, item.RunId, "question",
            old?.HasPendingQuestion ?? false, item.HasPendingQuestion,
            item.PendingQuestionCallId);
    }

    private static void EmitInput(
        List<WorkspaceStreamEvent> events, string chatId, string? runId,
        string kind, bool was, bool isNow, string? callId)
    {
        if (was == isNow)
        {
            return;
        }
        events.Add(new WorkspaceStreamEvent(
            isNow ? "subagent_input_pending" : "subagent_input_resolved",
            new { chatId, runId, kind, callId = callId ?? string.Empty }));
    }

    private static void DiffArtifacts(
        List<WorkspaceStreamEvent> events,
        SubagentWorkspaceItem item, SubagentWorkspaceItem old)
    {
        var before = old.Artifacts.ToDictionary(a => a.Id);
        foreach (var artifact in item.Artifacts)
        {
            if (before.TryGetValue(artifact.Id, out var oldArtifact)
                && oldArtifact.Status == artifact.Status
                && oldArtifact.Version == artifact.Version)
            {
                continue;
            }
            events.Add(new WorkspaceStreamEvent("subagent_artifact_changed", new
            {
                chatId = item.ChatId,
                runId = item.RunId,
                artifactId = artifact.Id,
                type = artifact.Type,
                title = artifact.Title,
                status = artifact.Status,
                version = artifact.Version,
            }));
        }
    }

    /// <summary>Nome camelCase do estado canônico no wire (SPEC §4).</summary>
    public static string StatusName(SubagentCanonicalStatus status) => status switch
    {
        SubagentCanonicalStatus.Loading => "loading",
        SubagentCanonicalStatus.Waiting => "waiting",
        SubagentCanonicalStatus.Deciding => "deciding",
        SubagentCanonicalStatus.Running => "running",
        SubagentCanonicalStatus.AwaitingInput => "awaiting_input",
        SubagentCanonicalStatus.Paused => "paused",
        SubagentCanonicalStatus.Finished => "finished",
        SubagentCanonicalStatus.Error => "error",
        SubagentCanonicalStatus.Cancelled => "cancelled",
        SubagentCanonicalStatus.Interrupted => "interrupted",
        _ => "loading",
    };

    private static string AggregateName(SubagentAggregateStatus status) => status switch
    {
        SubagentAggregateStatus.None => "none",
        SubagentAggregateStatus.Active => "active",
        SubagentAggregateStatus.NeedsAttention => "needs_attention",
        SubagentAggregateStatus.Completed => "completed",
        SubagentAggregateStatus.CompletedWithErrors => "completed_with_errors",
        _ => "none",
    };
}
