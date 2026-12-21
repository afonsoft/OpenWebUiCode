using Microsoft.EntityFrameworkCore;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Application.Interfaces;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Api.Runs;

/// <summary>
/// Implementação da fachada de controle de runs do messaging gateway:
/// consulta runs do chat, usa o gate canônico de perguntas e aplica stop
/// com as mesmas transições condicionais do endpoint REST.
/// </summary>
public sealed class GatewayRunControl(
    AppDbContext db,
    ChatRunApprovals approvals,
    ChatRunDispatcher dispatcher) : IGatewayRunControl
{
    private static readonly string[] ActiveStatuses =
    [
        ChatRunStatus.Queued, ChatRunStatus.Running, ChatRunStatus.Paused,
    ];

    /// <inheritdoc />
    public async Task<GatewayRunSnapshot?> GetSnapshotAsync(
        string chatId, CancellationToken ct)
    {
        var run = await ActiveRunQuery(chatId)
            .OrderByDescending(r => r.CreatedAt)
            .FirstOrDefaultAsync(ct)
            ?? await db.ChatRuns.AsNoTracking()
                .Where(r => r.ChatId == chatId)
                .OrderByDescending(r => r.CreatedAt)
                .FirstOrDefaultAsync(ct);
        if (run is null)
        {
            return null;
        }
        var asked = approvals.PendingAsked(run.Id);
        return new GatewayRunSnapshot(
            run.Id, run.Status, run.Model, IsActive(run.Status),
            asked is RunApprovalAskedEvent,
            asked is RunQuestionAskedEvent);
    }

    /// <inheritdoc />
    public async Task<GatewayRunControlResult> StopActiveAsync(
        string chatId, CancellationToken ct)
    {
        var run = await ActiveRunQuery(chatId)
            .OrderByDescending(r => r.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (run is null)
        {
            return new GatewayRunControlResult(
                false, "Nenhuma run ativa nesta conversa.");
        }

        if (run is { Status: ChatRunStatus.Queued }
            or { Status: ChatRunStatus.Paused, StartedAt: null })
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var stopped = await db.ChatRuns
                .Where(r => r.Id == run.Id
                    && (r.Status == ChatRunStatus.Queued
                        || (r.Status == ChatRunStatus.Paused && r.StartedAt == null)))
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, ChatRunStatus.Stopped)
                    .SetProperty(r => r.CompletedAt, now), ct);
            if (stopped == 1)
            {
                return new GatewayRunControlResult(true, "Run interrompida.");
            }
            await db.Entry(run).ReloadAsync(ct);
        }

        if (run.Status is ChatRunStatus.Running or ChatRunStatus.Paused)
        {
            dispatcher.TryStop(run.Id);
            return new GatewayRunControlResult(
                true, "Interrupção da run solicitada.");
        }
        return new GatewayRunControlResult(
            false, $"A run já está finalizada ({run.Status}).");
    }

    /// <inheritdoc />
    public async Task<GatewayRunControlResult> RespondPendingQuestionAsync(
        string chatId, string answer, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            return new GatewayRunControlResult(
                false, "Use: respond <resposta>");
        }
        if (answer.Length > 2048)
        {
            return new GatewayRunControlResult(
                false, "A resposta deve ter até 2KB.");
        }
        var run = await ActiveRunQuery(chatId)
            .OrderByDescending(r => r.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (run is null)
        {
            return new GatewayRunControlResult(
                false, "Nenhuma run ativa nesta conversa.");
        }

        switch (approvals.PendingAsked(run.Id))
        {
            case RunQuestionAskedEvent question:
                return approvals.Resolve(
                    run.Id, run.ChatId, question.CallId,
                    approved: true, remember: false, answer.Trim())
                    ? new GatewayRunControlResult(true, "Resposta enviada para a run.")
                    : new GatewayRunControlResult(
                        false, "A pergunta não está mais pendente.");
            case RunApprovalAskedEvent:
                return new GatewayRunControlResult(
                    false,
                    "Há uma aprovação pendente; por segurança, decida na web UI.");
            default:
                return new GatewayRunControlResult(
                    false, "Nenhuma pergunta pendente nesta conversa.");
        }
    }

    private IQueryable<ChatRun> ActiveRunQuery(string chatId) =>
        db.ChatRuns.Where(r => r.ChatId == chatId
            && ActiveStatuses.Contains(r.Status));

    private static bool IsActive(string status) =>
        ActiveStatuses.Contains(status);
}
