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

/// <summary>
/// Semântica canônica de stop compartilhada pelo endpoint REST e pelo
/// messaging gateway: queued/paused-not-started usa transição condicional
/// no banco; running/paused usa o cancellation token do dispatcher.
/// </summary>
public sealed class ChatRunControlService(
    AppDbContext db,
    ChatRunDispatcher dispatcher,
    RunEventWriter events)
{
    /// <summary>Aplica o stop canônico à run informada.</summary>
    public async Task<ChatRunStopResult> StopAsync(
        ChatRun run, CancellationToken ct)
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
                    "user", "user_stop", CancellationToken.None);
                run.Status = ChatRunStatus.Stopped;
                run.CompletedAt = now;
                return ChatRunStopResult.Stopped;
            }
            await db.Entry(run).ReloadAsync(ct);
        }

        if (run.Status is ChatRunStatus.Running or ChatRunStatus.Paused)
        {
            dispatcher.TryStop(run.Id);
            return ChatRunStopResult.StopRequested;
        }
        return ChatRunStopResult.AlreadyFinished;
    }
}
