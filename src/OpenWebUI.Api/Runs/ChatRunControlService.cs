using Microsoft.EntityFrameworkCore;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Runs;

/// <summary>Resultado canônico da operação de stop de uma run.</summary>
public enum ChatRunStopResult
{
    /// <summary>Run ainda não iniciada foi marcada como stopped.</summary>
    Stopped,

    /// <summary>Run viva recebeu pedido de interrupção graciosa.</summary>
    StopRequested,

    /// <summary>Run já estava em estado terminal.</summary>
    AlreadyFinished,
}


/// <summary>Resultado canônico da operação de pausa de uma run.</summary>
public enum ChatRunPauseResult
{
    /// <summary>Run ativa foi marcada como paused.</summary>
    Paused,

    /// <summary>Run não estava em estado pausável.</summary>
    InvalidState,

    /// <summary>A run mudou de estado durante a transição condicional.</summary>
    Conflict,
}

/// <summary>Resultado canônico da operação de resume de uma run.</summary>
public enum ChatRunResumeResult
{
    /// <summary>Run nunca iniciada voltou para a fila.</summary>
    Queued,

    /// <summary>Run já iniciada voltou para running.</summary>
    Running,

    /// <summary>Run não estava pausada.</summary>
    InvalidState,

    /// <summary>A run mudou de estado durante a transição condicional.</summary>
    Conflict,
}

/// <summary>
/// Semântica canônica de stop compartilhada pelo endpoint REST e pelo
/// messaging gateway: queued/paused-not-started usa transição condicional
/// no banco; running/paused usa o cancellation token do dispatcher.
/// </summary>
public sealed class ChatRunControlService(
    AppDbContext db,
    ISubagentRunControl runControl,
    RunEventWriter events)
{
    /// <summary>Aplica o stop canônico à run informada.</summary>
    public async Task<ChatRunStopResult> StopAsync(
        ChatRun run, CancellationToken ct,
        string actor = "user", string reason = "user_stop")
    {
        if (run is { Status: ChatRunStatus.Queued }
            or { Status: ChatRunStatus.Paused, StartedAt: null })
        {
            // Ainda não iniciou: cancela direto. O update é condicional para
            // resolver a corrida com a reivindicação atômica do dispatcher —
            // se o worker vencer, a run segue pelo fluxo de stop gracioso.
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
                var fromStatus = run.Status;
                await events.AppendRunStateAsync(
                    run.Id, fromStatus, ChatRunStatus.Stopped,
                    actor, reason, CancellationToken.None);
                run.Status = ChatRunStatus.Stopped;
                run.CompletedAt = now;
                return ChatRunStopResult.Stopped;
            }
            await db.Entry(run).ReloadAsync(ct);
        }

        if (run.Status is ChatRunStatus.Running or ChatRunStatus.Paused)
        {
            _ = runControl.TryStop(run.Id);
            return ChatRunStopResult.StopRequested;
        }
        return ChatRunStopResult.AlreadyFinished;
    }
    /// <summary>Aplica a pausa canônica à run informada.</summary>
    public async Task<ChatRunPauseResult> PauseAsync(
        ChatRun run, CancellationToken ct,
        string actor = "user", string reason = "user_pause")
    {
        if (run.Status is not (ChatRunStatus.Queued or ChatRunStatus.Running))
        {
            return ChatRunPauseResult.InvalidState;
        }

        var flipped = await db.ChatRuns
            .Where(r => r.Id == run.Id && r.Status == run.Status)
            .ExecuteUpdateAsync(
                s => s.SetProperty(r => r.Status, ChatRunStatus.Paused), ct);
        if (flipped == 0)
        {
            return ChatRunPauseResult.Conflict;
        }

        if (run.Status == ChatRunStatus.Running)
        {
            runControl.Pause(run.Id);
        }
        var fromStatus = run.Status;
        await events.AppendRunStateAsync(
            run.Id, fromStatus, ChatRunStatus.Paused,
            actor, reason, CancellationToken.None);
        run.Status = ChatRunStatus.Paused;
        return ChatRunPauseResult.Paused;
    }

    /// <summary>Aplica o resume canônico à run informada.</summary>
    public async Task<ChatRunResumeResult> ResumeAsync(
        ChatRun run, CancellationToken ct,
        string actor = "user", string reason = "user_resume")
    {
        if (run.Status != ChatRunStatus.Paused)
        {
            return ChatRunResumeResult.InvalidState;
        }

        var wasQueued = run.StartedAt is null;
        var next = wasQueued ? ChatRunStatus.Queued : ChatRunStatus.Running;
        var flipped = await db.ChatRuns
            .Where(r => r.Id == run.Id && r.Status == ChatRunStatus.Paused)
            .ExecuteUpdateAsync(
                s => s.SetProperty(r => r.Status, next), ct);
        if (flipped == 0)
        {
            return ChatRunResumeResult.Conflict;
        }

        await events.AppendRunStateAsync(
            run.Id, ChatRunStatus.Paused, next,
            actor, reason, CancellationToken.None);
        run.Status = next;
        if (wasQueued)
        {
            _ = runControl.Enqueue(run.Id);
            return ChatRunResumeResult.Queued;
        }

        runControl.Resume(run.Id);
        return ChatRunResumeResult.Running;
    }

}
