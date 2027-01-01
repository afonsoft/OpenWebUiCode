using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using System.Threading.Channels;
using OpenWebUI.Application.Contracts;
using RunArtifactStatus = OpenWebUI.Domain.RunArtifactStatus;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Api.Runs;

/// <summary>
/// Stream estrutural do workspace (SPEC-20261228-subagent-parallel-workspace
/// §5.2): watcher por chat pai que projeta o snapshot periodicamente e
/// publica os eventos estruturais derivados do diff — replay em memória
/// por seq monotônico (decisão aprovada: in-memory + snapshot autoritativo,
/// sem migration). Eventos nunca carregam content delta nem tool output.
/// </summary>
public sealed class SubagentWorkspaceStreamService
{
    /// <summary>Evento numerado pronto para o wire SSE.</summary>
    public sealed record WorkspaceEvent(int Seq, string Type, string PayloadJson);

    private sealed class WorkspaceStream
    {
        public readonly List<WorkspaceEvent> Backlog = [];
        public readonly List<Channel<WorkspaceEvent>> Subscribers = [];
        public int LastSeq;
        public bool WatcherRunning;
        public int IterationsSemAssinante;
        public SubagentWorkspaceSnapshot? LastSnapshot;
        public string? LastSynthesisStamp;
    }

    private const int MaxBacklog = 512;
    private const int PollMs = 1000;
    // Reattach rápido (refresh/navigation) não deve reiniciar o watcher —
    // tolera algumas iterações sem assinante antes de parar.
    private const int IteracoesGracaSemAssinante = 15;

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly SubagentSynthesisOrchestrator _synthesis;
    private readonly ConcurrentDictionary<string, WorkspaceStream> _streams = new();

    /// <summary>Inicializa o stream com a factory de escopos de banco.</summary>
    public SubagentWorkspaceStreamService(
        IServiceScopeFactory scopeFactory, SubagentSynthesisOrchestrator synthesis) =>
        (_scopeFactory, _synthesis) = (scopeFactory, synthesis);

    /// <summary>Seq atual do stream do chat (0 quando ainda não existe).</summary>
    public int CurrentSeq(string chatId) =>
        _streams.TryGetValue(chatId, out var stream) ? Volatile.Read(ref stream.LastSeq) : 0;

    /// <summary>
    /// Assina o stream estrutural do chat: dispara o watcher se necessário,
    /// entrega replay do backlog (<paramref name="since"/>) e os eventos
    /// vivos até o cancelamento.
    /// </summary>
    public async IAsyncEnumerable<WorkspaceEvent> SubscribeAsync(
        string chatId, int since,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var stream = _streams.GetOrAdd(chatId, _ => new WorkspaceStream());
        var channel = Channel.CreateUnbounded<WorkspaceEvent>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

        List<WorkspaceEvent> replay;
        lock (stream)
        {
            stream.Subscribers.Add(channel);
            stream.IterationsSemAssinante = 0;
            replay = [.. stream.Backlog.Where(e => e.Seq > since)];
            if (!stream.WatcherRunning)
            {
                stream.WatcherRunning = true;
                _ = Task.Run(() => WatchLoopAsync(chatId, stream), CancellationToken.None);
            }
        }

        try
        {
            foreach (var evt in replay)
            {
                yield return evt;
            }
            await foreach (var evt in channel.Reader.ReadAllAsync(ct))
            {
                if (evt.Seq > since)
                {
                    yield return evt;
                }
            }
        }
        finally
        {
            lock (stream)
            {
                stream.Subscribers.Remove(channel);
            }
        }
    }

    /// <summary>Loop do watcher: projeta, dife e publica até ficar sem
    /// assinantes além da graça de reattach.</summary>
    private async Task WatchLoopAsync(string chatId, WorkspaceStream stream)
    {
        try
        {
            while (true)
            {
                var subscriberCount = stream.Subscribers.Count;
                if (subscriberCount == 0
                    && ++stream.IterationsSemAssinante > IteracoesGracaSemAssinante)
                {
                    return;
                }
                if (subscriberCount > 0)
                {
                    stream.IterationsSemAssinante = 0;
                }

                SubagentWorkspaceSnapshot? snapshot = null;
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    // O endpoint já validou ownership; aqui projetamos sem
                    // userId — a projeção é por chatId e o watcher morre com
                    // os assinantes autenticados.
                    snapshot = await BuildSnapshotByChatIdAsync(db, chatId);
                }
                catch (Exception)
                {
                    // Falha transitória de projeção não derruba o stream —
                    // a próxima iteração tenta de novo e o heartbeat mantém
                    // o pipe vivo.
                }

                if (snapshot is not null)
                {
                    var events = SubagentWorkspaceDiffer.Diff(stream.LastSnapshot, snapshot);
                    stream.LastSnapshot = snapshot;
                    foreach (var evt in events)
                    {
                        Publish(stream, evt);
                    }

                    // RF-005: composição toda terminal dispara a síntese —
                    // idempotente por compositionKey, dedupe em voo no
                    // orquestrador.
                    if (snapshot.AggregateStatus is SubagentAggregateStatus.Completed
                        or SubagentAggregateStatus.CompletedWithErrors)
                    {
                        _synthesis.Trigger(chatId, force: false);
                    }

                    await PublishSynthesisChangeAsync(chatId, stream);
                }

                await Task.Delay(PollMs);
            }
        }
        finally
        {
            lock (stream)
            {
                stream.WatcherRunning = false;
            }
        }
    }

    private static async Task<SubagentWorkspaceSnapshot?> BuildSnapshotByChatIdAsync(
        AppDbContext db, string chatId)
    {
        var ownerId = await db.Chats.AsNoTracking()
            .Where(c => c.Id == chatId)
            .Select(c => c.UserId)
            .FirstOrDefaultAsync();
        return ownerId is null
            ? null
            : await SubagentWorkspaceService.BuildSnapshotAsync(
                db, ownerId, chatId, CancellationToken.None);
    }

    /// <summary>Emite <c>synthesis_updated</c> quando o artifact de síntese
    /// do chat pai muda de versão/status — markdown completo é buscado via
    /// endpoint de artifact, nunca pelo stream (§5.2).</summary>
    private async Task PublishSynthesisChangeAsync(string chatId, WorkspaceStream stream)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var artifact = await db.RunArtifacts.AsNoTracking()
                .Where(a => a.ChatId == chatId
                    && a.ArtifactKey == SubagentSynthesisService.ArtifactKeyValue
                    && a.Status != RunArtifactStatus.Superseded)
                .OrderByDescending(a => a.Version)
                .Select(a => new { a.Id, a.Version, a.Status, a.MetadataJson })
                .FirstOrDefaultAsync();
            var stamp = artifact is null
                ? null
                : $"{artifact.Id}:{artifact.Version}:{artifact.Status}";
            if (stamp == stream.LastSynthesisStamp)
            {
                return;
            }
            stream.LastSynthesisStamp = stamp;
            if (artifact is null)
            {
                return;
            }
            var status = artifact.MetadataJson.Contains("\"fallback\"", StringComparison.Ordinal)
                ? "fallback"
                : "ready";
            Publish(stream, new WorkspaceStreamEvent("synthesis_updated", new
            {
                status,
                artifactId = artifact.Id,
                version = artifact.Version,
                error = (string?)null,
            }));
        }
        catch (Exception)
        {
            // Falha transitória não derruba o watcher.
        }
    }

    private static void Publish(WorkspaceStream stream, WorkspaceStreamEvent evt)
    {
        WorkspaceEvent numbered;
        lock (stream)
        {
            numbered = new WorkspaceEvent(
                ++stream.LastSeq, evt.Type, JsonSerializer.Serialize(evt.Payload, JsonOptions));
            stream.Backlog.Add(numbered);
            if (stream.Backlog.Count > MaxBacklog)
            {
                stream.Backlog.RemoveRange(0, stream.Backlog.Count - MaxBacklog);
            }
        }
        Channel<WorkspaceEvent>[] subs;
        lock (stream)
        {
            subs = [.. stream.Subscribers];
        }
        foreach (var sub in subs)
        {
            sub.Writer.TryWrite(numbered);
        }
    }
}
