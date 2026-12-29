using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Runs;

/// <summary>Structural projection of a child/team run for lifecycle control.</summary>
public sealed record SubagentLifecycleItem(
    string RunId,
    string ChatId,
    string? ParentRunId,
    string Status,
    string Lifecycle,
    long CreatedAt,
    long? StartedAt,
    long? CompletedAt,
    string? TeamId,
    string? TeamRole,
    string? IsolationKind);


/// <summary>Structural outcome of a lifecycle mutation/message operation.</summary>
public sealed record SubagentLifecycleActionResult(
    string Outcome,
    string RunId,
    string ChatId,
    string? ArtifactId = null);

/// <summary>
/// Owner/lineage/team-scoped lifecycle queries and transitions for delegated
/// subagent runs. Projections and telemetry are structural only: no prompt,
/// transcript, message content, command, URL, secret, or tool output is copied.
/// </summary>
public sealed class SubagentLifecycleService(
    AppDbContext db,
    ChatRunControlService runControl,
    RunEventWriter events)
{
    private const int MaxLineageHops = 16;
    private const int MaxGenerationDepth = 8;
    private const string SystemActor = "system";
    private static readonly HashSet<string> IsolationKinds = new(StringComparer.Ordinal)
    {
        "fresh", "fork", "fork-background", "persistent", "external", "team",
    };

    /// <summary>
    /// Lists runs visible to the caller through descendant lineage or the
    /// explicit same-team overlay, in deterministic bounded order.
    /// </summary>
    public async Task<IReadOnlyList<SubagentLifecycleItem>> ListAsync(
        string userId, string? callerRunId, string? callerChatId,
        string scope, int? limit, CancellationToken ct)
    {
        var effectiveLimit = NormalizeLimit(limit);
        if (string.IsNullOrWhiteSpace(callerRunId) || string.IsNullOrWhiteSpace(callerChatId))
        {
            return [];
        }
        return scope == "team"
            ? await ListTeamAsync(userId, callerChatId, effectiveLimit, ct)
            : await ListChildrenAsync(userId, callerRunId, effectiveLimit, ct);
    }

    /// <summary>Returns the authorized structural projection of one target run.</summary>
    public async Task<SubagentLifecycleItem?> StatusAsync(
        string userId, string? callerRunId, string? callerChatId,
        string targetRunId, CancellationToken ct)
    {
        var target = await LoadAuthorizedRunAsync(
            userId, callerRunId, callerChatId, targetRunId, ct);
        return target is null ? null : await ProjectAsync(target, ct);
    }

    /// <summary>
    /// Loads a target only when it belongs to the caller's descendant tree or
    /// explicit team. Missing and forbidden targets intentionally collapse to
    /// null so callers do not leak existence across scope boundaries.
    /// </summary>
    private async Task<ChatRun?> LoadAuthorizedRunAsync(
        string userId, string? callerRunId, string? callerChatId,
        string targetRunId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(callerRunId)
            || string.IsNullOrWhiteSpace(callerChatId)
            || string.IsNullOrWhiteSpace(targetRunId)
            || targetRunId == callerRunId)
        {
            return null;
        }
        var target = await db.ChatRuns
            .FirstOrDefaultAsync(r => r.Id == targetRunId && r.UserId == userId, ct);
        if (target is null)
        {
            return null;
        }
        if (await IsDescendantAsync(target, callerRunId, ct))
        {
            return target;
        }
        var callerTeam = await ExplicitTeamIdAsync(db, callerChatId, ct);
        var targetTeam = await ExplicitTeamIdAsync(db, target.ChatId, ct);
        return callerTeam is not null && callerTeam == targetTeam ? target : null;
    }

    private async Task<IReadOnlyList<SubagentLifecycleItem>> ListChildrenAsync(
        string userId, string callerRunId, int limit, CancellationToken ct)
    {
        var results = new List<ChatRun>();
        var frontier = new List<string> { callerRunId };
        var seen = new HashSet<string>(StringComparer.Ordinal) { callerRunId };
        for (var depth = 0;
            depth < MaxGenerationDepth && frontier.Count > 0 && results.Count < limit;
            depth++)
        {
            var currentFrontier = frontier.ToArray();
            var generation = await db.ChatRuns.AsNoTracking()
                .Where(r => r.UserId == userId
                    && r.ParentRunId != null
                    && currentFrontier.Contains(r.ParentRunId))
                .ToListAsync(ct);
            generation = generation
                .OrderBy(r => r.CreatedAt)
                .ThenBy(r => r.Id, StringComparer.Ordinal)
                .ToList();
            frontier = [];
            foreach (var child in generation)
            {
                if (!seen.Add(child.Id))
                {
                    continue;
                }
                frontier.Add(child.Id);
                if (results.Count < limit)
                {
                    results.Add(child);
                }
            }
        }
        return await ProjectAsync(results, ct);
    }

    /// <summary>
    /// Returns the explicit team roster id stamped on the chat itself. Unlike
    /// <see cref="TeamService.ResolveTeamIdAsync"/>, this deliberately does not
    /// infer membership through unrelated child chats: lifecycle control may
    /// cross lineage only through explicit team enrollment.
    /// </summary>
    private static async Task<string?> ExplicitTeamIdAsync(
        AppDbContext db, string chatId, CancellationToken ct) =>
        await db.Chats.AsNoTracking()
            .Where(c => c.Id == chatId)
            .Select(c => c.TeamId)
            .FirstOrDefaultAsync(ct);

    private async Task<IReadOnlyList<SubagentLifecycleItem>> ListTeamAsync(
        string userId, string callerChatId, int limit, CancellationToken ct)
    {
        var teamId = await ExplicitTeamIdAsync(db, callerChatId, ct);
        if (teamId is null)
        {
            return [];
        }
        var members = await db.Chats.AsNoTracking()
            .Where(c => c.UserId == userId && (c.TeamId == teamId || c.Id == teamId))
            .Select(c => new { c.Id, c.TeamId, c.TeamRole })
            .ToListAsync(ct);
        var chatIds = members.Select(m => m.Id).ToList();
        var runs = await db.ChatRuns.AsNoTracking()
            .Where(r => r.UserId == userId && chatIds.Contains(r.ChatId))
            .OrderBy(r => r.CreatedAt)
            .ThenBy(r => r.Id)
            .Take(limit)
            .ToListAsync(ct);
        return await ProjectAsync(runs, ct);
    }


    /// <summary>
    /// Delivers a bounded lifecycle message as steer/queue for an active run,
    /// or as durable chat input for an interrupted child. The returned artifact
    /// id is structural; message content is never copied into the result.
    /// </summary>
    public async Task<SubagentLifecycleActionResult?> MessageAsync(
        string userId, string? callerRunId, string? callerChatId,
        string targetRunId, string message, CancellationToken ct)
    {
        var target = await LoadAuthorizedRunAsync(
            userId, callerRunId, callerChatId, targetRunId, ct);
        if (target is null)
        {
            return null;
        }

        var bounded = message.Length > 4000 ? message[..4000] : message;
        var content = $"subagent {callerChatId}: {bounded}";
        string outcome;
        string? artifactId = null;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (target.Status is ChatRunStatus.Queued or ChatRunStatus.Running or ChatRunStatus.Paused)
        {
            var mode = target.Status == ChatRunStatus.Running ? "steer" : "queue";
            var steer = new ChatRunSteer
            {
                RunId = target.Id,
                ChatId = target.ChatId,
                Content = content,
                Mode = mode,
                Status = "pending",
                Timestamp = now,
            };
            db.ChatRunSteers.Add(steer);
            artifactId = steer.Id;
            outcome = mode;
        }
        else if (target.Status == ChatRunStatus.Interrupted)
        {
            var targetChat = await db.Chats.FirstOrDefaultAsync(
                c => c.Id == target.ChatId && c.UserId == userId, ct);
            if (targetChat is null)
            {
                return null;
            }
            var leaf = await db.ChatMessages.AsNoTracking()
                .Where(m => m.ChatId == target.ChatId)
                .OrderByDescending(m => m.Position)
                .Select(m => new { m.Id, m.Position })
                .FirstOrDefaultAsync(ct);
            var durable = new ChatMessage
            {
                ChatId = target.ChatId,
                Role = "user",
                Content = content,
                Position = (leaf?.Position ?? -1) + 1,
                Timestamp = now,
                ParentId = targetChat.LeafMessageId ?? leaf?.Id,
            };
            db.ChatMessages.Add(durable);
            targetChat.LeafMessageId = durable.Id;
            targetChat.UpdatedAt = now;
            artifactId = durable.Id;
            outcome = "durable";
        }
        else
        {
            outcome = "not_deliverable";
        }

        if (outcome != "not_deliverable")
        {
            await db.SaveChangesAsync(ct);
        }
        await AppendLifecycleEventAsync(
            target, "message", outcome, "subagent_message", ct);
        return new SubagentLifecycleActionResult(
            outcome, target.Id, target.ChatId, artifactId);
    }


    /// <summary>
    /// Parks active direct children when their parent reached an interrupted
    /// terminal state. Normal completion intentionally does not park detached
    /// background children delegated with wait=false.
    /// </summary>
    public async Task<IReadOnlyList<SubagentLifecycleActionResult>> ParkActiveChildrenAsync(
        string parentRunId, CancellationToken ct)
    {
        var parentStatus = await db.ChatRuns.AsNoTracking()
            .Where(r => r.Id == parentRunId)
            .Select(r => r.Status)
            .FirstOrDefaultAsync(ct);
        if (parentStatus is not (ChatRunStatus.Failed or ChatRunStatus.Stopped))
        {
            return [];
        }

        var children = await db.ChatRuns
            .Where(r => r.ParentRunId == parentRunId
                && (r.Status == ChatRunStatus.Queued || r.Status == ChatRunStatus.Running))
            .OrderBy(r => r.CreatedAt)
            .ThenBy(r => r.Id)
            .ToListAsync(ct);
        var results = new List<SubagentLifecycleActionResult>(children.Count);
        foreach (var child in children)
        {
            var pause = await runControl.PauseAsync(
                child, ct, actor: SystemActor, reason: "parent_interrupted");
            var outcome = pause switch
            {
                ChatRunPauseResult.Paused => "paused",
                ChatRunPauseResult.Conflict => "conflict",
                _ => "invalid_state",
            };
            if (outcome == "paused")
            {
                await AppendLifecycleEventAsync(
                    child, "park", outcome, "parent_interrupted", ct);
            }
            results.Add(new SubagentLifecycleActionResult(
                outcome, child.Id, child.ChatId));
        }
        return results;
    }

    /// <summary>Cancels an authorized active child through canonical stop semantics.</summary>
    public async Task<SubagentLifecycleActionResult?> CancelAsync(
        string userId, string? callerRunId, string? callerChatId,
        string targetRunId, CancellationToken ct)
    {
        var target = await LoadAuthorizedRunAsync(
            userId, callerRunId, callerChatId, targetRunId, ct);
        if (target is null)
        {
            return null;
        }
        if (IsTerminalLike(target.Status))
        {
            return new SubagentLifecycleActionResult(
                "already_terminal", target.Id, target.ChatId);
        }

        var stop = await runControl.StopAsync(
            target, ct, actor: SystemActor, reason: "subagent_cancel");
        var outcome = stop switch
        {
            ChatRunStopResult.Stopped => "stopped",
            ChatRunStopResult.StopRequested => "stop_requested",
            _ => "already_terminal",
        };
        await AppendLifecycleEventAsync(
            target, "cancel", outcome, "subagent_cancel", ct);
        return new SubagentLifecycleActionResult(outcome, target.Id, target.ChatId);
    }

    /// <summary>Resumes an authorized paused child through canonical semantics.</summary>
    public async Task<SubagentLifecycleActionResult?> ResumeAsync(
        string userId, string? callerRunId, string? callerChatId,
        string targetRunId, CancellationToken ct)
    {
        var target = await LoadAuthorizedRunAsync(
            userId, callerRunId, callerChatId, targetRunId, ct);
        if (target is null)
        {
            return null;
        }
        if (target.Status is ChatRunStatus.Queued or ChatRunStatus.Running)
        {
            return new SubagentLifecycleActionResult(
                "already_active", target.Id, target.ChatId);
        }
        if (target.Status is ChatRunStatus.Completed or ChatRunStatus.Failed or ChatRunStatus.Stopped)
        {
            return new SubagentLifecycleActionResult(
                "terminal", target.Id, target.ChatId);
        }

        var resume = await runControl.ResumeAsync(
            target, ct, actor: SystemActor, reason: "subagent_resume");
        var outcome = resume switch
        {
            ChatRunResumeResult.Queued => "queued",
            ChatRunResumeResult.Running => "running",
            ChatRunResumeResult.Conflict => "conflict",
            _ => "invalid_state",
        };
        if (outcome is "queued" or "running")
        {
            await AppendLifecycleEventAsync(
                target, "resume", outcome, "subagent_resume", ct);
        }
        return new SubagentLifecycleActionResult(outcome, target.Id, target.ChatId);
    }

    private async Task AppendLifecycleEventAsync(
        ChatRun target, string operation, string outcome,
        string reason, CancellationToken ct)
    {
        await events.AppendAsync(target.Id, "subagent_lifecycle", new
        {
            operation,
            outcome,
            actor = SystemActor,
            reason,
            runId = target.Id,
            chatId = target.ChatId,
            parentRunId = target.ParentRunId,
            correlationId = target.Id,
        }, ct);
    }

    private static bool IsTerminalLike(string status) =>
        status is ChatRunStatus.Completed or ChatRunStatus.Failed
            or ChatRunStatus.Stopped or ChatRunStatus.Interrupted;

    private async Task<bool> IsDescendantAsync(
        ChatRun target, string callerRunId, CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { target.Id };
        var cursor = target.ParentRunId;
        for (var hop = 0; hop < MaxLineageHops && cursor is not null; hop++)
        {
            if (cursor == callerRunId)
            {
                return true;
            }
            if (!seen.Add(cursor))
            {
                return false;
            }
            var currentCursor = cursor;
            cursor = await db.ChatRuns.AsNoTracking()
                .Where(r => r.Id == currentCursor)
                .Select(r => r.ParentRunId)
                .FirstOrDefaultAsync(ct);
        }
        return false;
    }

    private async Task<IReadOnlyList<SubagentLifecycleItem>> ProjectAsync(
        IReadOnlyList<ChatRun> runs, CancellationToken ct)
    {
        var chatIds = runs.Select(r => r.ChatId).Distinct(StringComparer.Ordinal).ToList();
        var chats = await db.Chats.AsNoTracking()
            .Where(c => chatIds.Contains(c.Id))
            .Select(c => new { c.Id, c.TeamId, c.TeamRole })
            .ToListAsync(ct);
        var byChat = chats.ToDictionary(c => c.Id, StringComparer.Ordinal);
        return runs.Select(run =>
        {
            byChat.TryGetValue(run.ChatId, out var chat);
            return Projection(run, chat?.TeamId, chat?.TeamRole);
        }).ToList();
    }

    private async Task<SubagentLifecycleItem> ProjectAsync(
        ChatRun run, CancellationToken ct)
    {
        var chat = await db.Chats.AsNoTracking()
            .Where(c => c.Id == run.ChatId)
            .Select(c => new { c.TeamId, c.TeamRole })
            .FirstOrDefaultAsync(ct);
        return Projection(run, chat?.TeamId, chat?.TeamRole);
    }

    private static SubagentLifecycleItem Projection(
        ChatRun run, string? teamId, string? teamRole) => new(
            run.Id,
            run.ChatId,
            run.ParentRunId,
            run.Status,
            LifecycleOf(run.Status),
            run.CreatedAt,
            run.StartedAt,
            run.CompletedAt,
            teamId,
            teamRole,
            IsolationKindOf(run.MetaJson));

    private static string LifecycleOf(string status) => status switch
    {
        ChatRunStatus.Queued => "queued",
        ChatRunStatus.Running => "running",
        ChatRunStatus.Paused => "paused",
        _ => "terminal",
    };

    private static string? IsolationKindOf(string? metaJson)
    {
        if (string.IsNullOrWhiteSpace(metaJson))
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(metaJson);
            if (!doc.RootElement.TryGetProperty("subagentIsolation", out var iso)
                || !iso.TryGetProperty("kind", out var kind)
                || kind.ValueKind != JsonValueKind.String)
            {
                return null;
            }
            var value = kind.GetString();
            return value is not null && IsolationKinds.Contains(value) ? value : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int NormalizeLimit(int? limit) =>
        Math.Clamp(limit ?? 20, 1, 50);
}
