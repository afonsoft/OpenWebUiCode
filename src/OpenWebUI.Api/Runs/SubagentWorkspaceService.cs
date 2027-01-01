using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Runs;

/// <summary>
/// Projeção owner-scoped do workspace de sub-agentes
/// (SPEC-20261228-subagent-parallel-workspace RF-011): snapshot consolidado
/// dos filhos diretos do chat pai com a máquina de estados canônica — nunca
/// carrega transcript, prompt ou argumentos brutos.
/// </summary>
public static class SubagentWorkspaceService
{
    private const int MaxArtifactsPerItem = 5;
    private const int SummaryPreviewChars = 200;

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private sealed record ChildRow(string Id, string Title, long CreatedAt);

    /// <summary>
    /// Monta o snapshot do workspace. Retorna null quando o chat não existe
    /// ou pertence a outro usuário — o endpoint converte em 404
    /// indistinguível (INV-005).
    /// </summary>
    public static async Task<SubagentWorkspaceSnapshot?> BuildSnapshotAsync(
        AppDbContext db, string userId, string chatId, CancellationToken ct)
    {
        if (!await db.Chats.AsNoTracking()
                .AnyAsync(c => c.Id == chatId && c.UserId == userId, ct))
        {
            return null;
        }

        var children = await db.Chats.AsNoTracking()
            .Where(c => c.ParentChatId == chatId && c.UserId == userId)
            .OrderBy(c => c.CreatedAt)
            .Select(c => new ChildRow(c.Id, c.Title, c.CreatedAt))
            .ToListAsync(ct);
        if (children.Count == 0)
        {
            return new SubagentWorkspaceSnapshot(
                chatId, SubagentAggregateStatus.None, [], 0);
        }

        // Última run de cada filho — duas queries: max CreatedAt por chat,
        // depois as rows correspondentes.
        var childIds = children.Select(c => c.Id).ToList();
        var latestKeys = await db.ChatRuns.AsNoTracking()
            .Where(r => childIds.Contains(r.ChatId))
            .GroupBy(r => r.ChatId)
            .Select(g => new { ChatId = g.Key, CreatedAt = g.Max(r => r.CreatedAt) })
            .ToListAsync(ct);
        var latestRuns = await db.ChatRuns.AsNoTracking()
            .Where(r => childIds.Contains(r.ChatId))
            .ToListAsync(ct);
        var runByChat = latestKeys
            .Select(k => latestRuns
                .Where(r => r.ChatId == k.ChatId && r.CreatedAt == k.CreatedAt)
                .OrderByDescending(r => r.Id, StringComparer.Ordinal)
                .FirstOrDefault())
            .Where(r => r is not null)
            .Cast<ChatRun>()
            .GroupBy(r => r.ChatId)
            .ToDictionary(g => g.Key, g => g.First());

        var runIds = runByChat.Values.Select(r => r.Id).ToList();

        // Último evento de fase por run (uma query, agrupado em memória).
        var phaseByRun = await LatestPhaseByRunAsync(db, runIds, ct);

        // Pendências de approval/question por run não terminal — mesma
        // varredura durável da reidratação (ApprovalGateRecovery).
        var pendingByRun = await PendingGatesByRunAsync(db, runByChat.Values, ct);

        // Artifacts recentes por run — sem conteúdo, ordenados por UpdatedAt.
        var artifactsByRun = await RecentArtifactsByRunAsync(db, runIds, ct);

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var items = new List<SubagentWorkspaceItem>(children.Count);
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            runByChat.TryGetValue(child.Id, out var run);
            pendingByRun.TryGetValue(run?.Id ?? string.Empty, out var gates);
            gates ??= [];
            var hasApproval = gates.Any(g => g.Gate == "tool");
            var hasQuestion = gates.Any(g => g.Gate != "tool");
            phaseByRun.TryGetValue(run?.Id ?? string.Empty, out var phase);

            var status = SubagentStateProjector.Project(
                run?.Status, phase?.Phase, hasApproval, hasQuestion);
            items.Add(new SubagentWorkspaceItem(
                child.Id,
                run?.Id,
                run?.ParentRunId,
                i,
                child.Title,
                TargetScope: string.Empty,
                AgentName: ReadMetaString(run?.MetaJson, "agent"),
                IsolationKind: ReadMetaString(run?.MetaJson, "isolation.kind")
                    ?? ReadMetaString(run?.MetaJson, "kind"),
                status,
                run?.Status ?? string.Empty,
                phase?.Phase,
                child.CreatedAt,
                run?.StartedAt,
                run?.CompletedAt,
                ActiveElapsedSeconds(run, status, now),
                phase?.Label,
                phase?.Step,
                phase?.MaxSteps,
                SummaryPreview(run, status),
                hasApproval,
                hasQuestion,
                artifactsByRun.GetValueOrDefault(run?.Id ?? string.Empty, []),
                UnreadCount: 0,
                PendingApprovalCallId: gates.FirstOrDefault(g => g.Gate == "tool")?.CallId,
                PendingQuestionCallId: gates.FirstOrDefault(g => g.Gate != "tool")?.CallId));
        }

        var aggregate = SubagentStateProjector.Aggregate(
            [.. items.Select(i => i.Status)]);
        return new SubagentWorkspaceSnapshot(chatId, aggregate, items, now);
    }

    /// <summary>Cronômetro aproximado: terminal congela em CompletedAt;
    /// ativo conta desde StartedAt. A contagem exata com pausas (INV-004)
    /// depende de replay de eventos e chega com o stream estrutural.</summary>
    private static long ActiveElapsedSeconds(
        ChatRun? run, SubagentCanonicalStatus status, long now)
    {
        if (run?.StartedAt is not { } started)
        {
            return 0;
        }
        var end = SubagentStateProjector.IsTerminal(status) && run.CompletedAt is { } c
            ? c
            : now;
        return Math.Max(0, end - started);
    }

    /// <summary>Preview seguro: erro amigável em estados de falha; nunca
    /// transcript/prompt bruto (RF-011 — summaries sanitizados apenas).</summary>
    private static string? SummaryPreview(ChatRun? run, SubagentCanonicalStatus status)
    {
        if (run?.Error is not { Length: > 0 } error)
        {
            return null;
        }
        return status is SubagentCanonicalStatus.Error or SubagentCanonicalStatus.Interrupted
            ? error.Length <= SummaryPreviewChars ? error : error[..SummaryPreviewChars]
            : null;
    }

    /// <summary>Leitura tolerante de uma chave string no MetaJson da run —
    /// metadata corrompida nunca quebra a projeção.</summary>
    private static string? ReadMetaString(string? metaJson, string key)
    {
        if (string.IsNullOrWhiteSpace(metaJson))
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(metaJson);
            var current = doc.RootElement;
            foreach (var part in key.Split('.'))
            {
                if (!current.TryGetProperty(part, out var next))
                {
                    return null;
                }
                current = next;
            }
            return current.ValueKind == JsonValueKind.String
                ? current.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record PhaseRow(string Phase, string? Label, int? Step, int? MaxSteps);

    private static async Task<Dictionary<string, PhaseRow>> LatestPhaseByRunAsync(
        AppDbContext db, IReadOnlyList<string> runIds, CancellationToken ct)
    {
        if (runIds.Count == 0)
        {
            return [];
        }
        var events = await db.ChatRunEvents.AsNoTracking()
            .Where(e => runIds.Contains(e.RunId) && e.Type == RunEventWriter.Types.Phase)
            .OrderBy(e => e.Seq)
            .Select(e => new { e.RunId, e.Seq, e.PayloadJson })
            .ToListAsync(ct);
        var result = new Dictionary<string, PhaseRow>();
        foreach (var group in events.GroupBy(e => e.RunId))
        {
            var latest = group.OrderByDescending(e => e.Seq).First();
            if (TryParsePhase(latest.PayloadJson) is { } row)
            {
                result[group.Key] = row;
            }
        }
        return result;
    }

    private static PhaseRow? TryParsePhase(string payloadJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("phase", out var p) || p.GetString() is not { } phase)
            {
                return null;
            }
            return new PhaseRow(
                phase,
                root.TryGetProperty("label", out var l) ? l.GetString() : null,
                root.TryGetProperty("step", out var s) && s.TryGetInt32(out var si) ? si : null,
                root.TryGetProperty("maxSteps", out var m) && m.TryGetInt32(out var mi) ? mi : null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<Dictionary<string, IReadOnlyList<ApprovalGateOpen>>> PendingGatesByRunAsync(
        AppDbContext db, IEnumerable<ChatRun> runs, CancellationToken ct)
    {
        var activeIds = runs
            .Where(r => r.Status is ChatRunStatus.Queued or ChatRunStatus.Running
                or ChatRunStatus.Paused)
            .Select(r => r.Id)
            .ToList();
        if (activeIds.Count == 0)
        {
            return [];
        }
        var events = await db.ChatRunEvents.AsNoTracking()
            .Where(e => activeIds.Contains(e.RunId)
                && (e.Type == RunEventWriter.Types.ApprovalGateOpened
                    || e.Type == PermissionPromptSuggestionService.ApprovalDecisionType
                    || e.Type == RunEventWriter.Types.ToolExecutionStarted
                    || e.Type == RunEventWriter.Types.ToolResult))
            .OrderBy(e => e.Seq)
            .ToListAsync(ct);
        return events.GroupBy(e => e.RunId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<ApprovalGateOpen>)ApprovalGateRecovery.PendingGates(g));
    }

    private static async Task<Dictionary<string, IReadOnlyList<RunArtifactListItem>>> RecentArtifactsByRunAsync(
        AppDbContext db, IReadOnlyList<string> runIds, CancellationToken ct)
    {
        if (runIds.Count == 0)
        {
            return [];
        }
        var artifacts = await db.RunArtifacts.AsNoTracking()
            .Where(a => runIds.Contains(a.RunId) && a.Status != RunArtifactStatus.Superseded)
            .OrderByDescending(a => a.UpdatedAt)
            .Select(a => new RunArtifactListItem(
                a.Id, a.ChatId, a.RunId, a.Type, a.Title, a.Status, a.Version,
                a.ContentRef, a.Summary, a.MetadataJson, a.CreatedAt, a.UpdatedAt, 0))
            .ToListAsync(ct);
        return artifacts.GroupBy(a => a.RunId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<RunArtifactListItem>)[.. g.Take(MaxArtifactsPerItem)]);
    }
}
