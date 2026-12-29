using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace OpenWebUI.Infrastructure.ChatTools;

/// <summary>
/// Registry process-wide dos monitores de eventos com escopo de run
/// (SPEC-20261227-event-monitor RF-001/002): cada monitor é um processo
/// shell cujas linhas de stdout viram observações estruturadas limitadas.
/// O registry é estático porque o cleanup precisa ser alcançável pelo
/// finally do executor sem atravessar o grafo de DI — mesmo padrão do
/// SmartPermissionClassifier. Nenhum monitor sobrevive ao deadline nem ao
/// fim da run; a memória é sempre limitada pelos caps.
/// </summary>
public static class EventMonitorRegistry
{
    private const string RunningStatus = "running";

    private static readonly ConcurrentDictionary<string, MonitorState> Monitors = new(StringComparer.Ordinal);

    /// <summary>Teto absoluto de vida de um monitor (deadline máximo).</summary>
    public static readonly TimeSpan HardDeadlineCeiling = TimeSpan.FromMinutes(10);

    /// <summary>Máximo de monitores simultâneos por run.</summary>
    private const int MaxMonitorsPerRun = 4;

    /// <summary>Caps de observação — bytes por evento, eventos bufferizados e bytes totais.</summary>
    private const int MaxEventBytes = 2048;
    public const int MaxBufferedEvents = 200;
    private const int MaxTotalBytes = 64 * 1024;

    private sealed class MonitorState
    {
        public required string UserId { get; init; }
        public required string ChatId { get; init; }
        public required string RunId { get; init; }
        public required Process Process { get; init; }
        public required CancellationTokenSource Lifetime { get; init; }
        public readonly object Gate = new();
        public readonly List<(long Seq, string Line)> Buffer = [];
        public long NextSeq;
        public long Dropped;
        public int TotalBytes;
        public bool TotalCapHit;
        public string Status = RunningStatus;
    }

    /// <summary>Resultado de um poll: eventos desde o cursor + novo cursor + estado.</summary>
    public sealed record PollResult(
        IReadOnlyList<(long Seq, string Line)> Events,
        long Cursor, long Dropped, string Status, bool TotalCapHit);

    /// <summary>
    /// Inicia um monitor shell no workspace confinado. O processo morre no
    /// deadline, no stop explícito ou no fim da run — nunca órfão além do
    /// teto absoluto.
    /// </summary>
    public static (string? MonitorId, string? Error) Start(
        string userId, string chatId, string runId, string workspace,
        string command, TimeSpan deadline)
    {
        var activeForRun = Monitors.Values.Count(m =>
            m.RunId == runId && m.Status == RunningStatus);
        if (activeForRun >= MaxMonitorsPerRun)
        {
            return (null, $"limite de {MaxMonitorsPerRun} monitores simultâneos por run atingido.");
        }
        if (deadline > HardDeadlineCeiling)
        {
            deadline = HardDeadlineCeiling;
        }

        var id = "mon-" + Guid.NewGuid().ToString("N")[..12];
        var startInfo = new ProcessStartInfo
        {
            FileName = "/bin/sh",
            WorkingDirectory = workspace,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(command);

        Process process;
        try
        {
            process = Process.Start(startInfo)!;
        }
        catch (Exception ex)
        {
            return (null, $"falha ao iniciar monitor: {ex.Message}");
        }

        var state = new MonitorState
        {
            UserId = userId,
            ChatId = chatId,
            RunId = runId,
            Process = process,
            Lifetime = new CancellationTokenSource(deadline),
        };
        Monitors[id] = state;
        _ = Task.Run(() => ReadLoopAsync(state));
        _ = Task.Run(() => EnforceDeadlineAsync(state));
        return (id, null);
    }

    private static async Task ReadLoopAsync(MonitorState state)
    {
        try
        {
            while (!state.Lifetime.IsCancellationRequested
                && await state.Process.StandardOutput.ReadLineAsync(
                    state.Lifetime.Token).ConfigureAwait(false) is { } line)
            {
                AppendLine(state, line);
            }
            lock (state.Gate)
            {
                if (state.Status == RunningStatus)
                {
                    state.Status = "exited";
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Deadline/stop — o status terminal é marcado por quem cancelou.
        }
        catch (Exception)
        {
            lock (state.Gate)
            {
                if (state.Status == RunningStatus)
                {
                    state.Status = "exited";
                }
            }
        }
    }

    private static void AppendLine(MonitorState state, string line)
    {
        lock (state.Gate)
        {
            if (state.TotalCapHit)
            {
                return;
            }
            // Bytes são o orçamento real — chars acima do cap truncam com
            // marcador explícito, nunca buffer ilimitado.
            var bytes = Encoding.UTF8.GetByteCount(line);
            if (bytes > MaxEventBytes)
            {
                line = TruncateUtf8(line, MaxEventBytes) + "…[truncated]";
                bytes = Encoding.UTF8.GetByteCount(line);
            }
            if (state.TotalBytes + bytes > MaxTotalBytes)
            {
                state.TotalCapHit = true;
                state.Buffer.Add((++state.NextSeq, "[event monitor: total byte cap reached — further events dropped]"));
                KillQuietly(state);
                state.Status = "exited";
                return;
            }
            state.TotalBytes += bytes;
            state.Buffer.Add((++state.NextSeq, line));
            while (state.Buffer.Count > MaxBufferedEvents)
            {
                state.Buffer.RemoveAt(0);
                state.Dropped++;
            }
        }
    }

    private static string TruncateUtf8(string value, int maxBytes)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length <= maxBytes)
        {
            return value;
        }
        var sliced = bytes.AsSpan(0, maxBytes);
        // Recua até fronteira de char para não emitir sequência UTF-8 inválida.
        while (sliced.Length > 0 && (sliced[^1] & 0xC0) == 0x80)
        {
            sliced = sliced[..^1];
        }
        return Encoding.UTF8.GetString(sliced);
    }

    private static async Task EnforceDeadlineAsync(MonitorState state)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, state.Lifetime.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Esperado: o CTS é cancelado no deadline/stop.
        }
        lock (state.Gate)
        {
            if (state.Status == RunningStatus)
            {
                state.Status = "deadline";
            }
        }
        KillQuietly(state);
    }

    private static void KillQuietly(MonitorState state)
    {
        try
        {
            if (!state.Process.HasExited)
            {
                state.Process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception)
        {
            // Kill best-effort: processo pode já ter saído.
        }
    }

    /// <summary>Lê eventos depois de <paramref name="cursor"/> (seq exclusivo).</summary>
    public static PollResult? Poll(string monitorId, long cursor)
    {
        if (!Monitors.TryGetValue(monitorId, out var state))
        {
            return null;
        }
        lock (state.Gate)
        {
            var events = state.Buffer.Where(e => e.Seq > cursor).ToArray();
            return new PollResult(
                events,
                events.Length > 0 ? events[^1].Seq : cursor,
                state.Dropped, state.Status, state.TotalCapHit);
        }
    }

    /// <summary>Devolve os donos do monitor para validação de posse — null se inexistente.</summary>
    public static (string UserId, string ChatId, string RunId)? OwnerOf(string monitorId) =>
        Monitors.TryGetValue(monitorId, out var state)
            ? (state.UserId, state.ChatId, state.RunId)
            : null;

    /// <summary>Para um monitor e remove do registry.</summary>
    public static bool Stop(string monitorId)
    {
        if (!Monitors.TryRemove(monitorId, out var state))
        {
            return false;
        }
        lock (state.Gate)
        {
            if (state.Status == RunningStatus)
            {
                state.Status = "stopped";
            }
        }
        try { state.Lifetime.Cancel(); } catch (ObjectDisposedException) { }
        KillQuietly(state);
        try { state.Lifetime.Dispose(); }
        catch (Exception)
        {
            // Dispose best-effort no encerramento do monitor.
        }
        try { state.Process.Dispose(); }
        catch (Exception)
        {
            // Dispose best-effort no encerramento do monitor.
        }
        return true;
    }

    /// <summary>Para todos os monitores de uma run — chamado no finally do executor.</summary>
    public static void StopAllForRun(string runId)
    {
        foreach (var pair in Monitors)
        {
            if (pair.Value.RunId == runId)
            {
                Stop(pair.Key);
            }
        }
    }

    /// <summary>Somente testes: limpa tudo.</summary>
    internal static void ClearAll()
    {
        foreach (var key in Monitors.Keys)
        {
            Stop(key);
        }
    }
}
