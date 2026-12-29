using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace OpenWebUI.Infrastructure.ChatTools;

/// <summary>Resultado de um comando em shell persistente.</summary>
internal sealed record PersistentShellOutcome(
    int ExitCode,
    string Output,
    bool Truncated,
    bool TimedOut,
    bool ShellReused,
    bool ShellReset,
    bool ShellExited,
    IReadOnlyList<string> Warnings,
    string? CurrentDirectory,
    string? ChunkId,
    int? ChunkSequence,
    long? ShellWallTimeMs);

/// <summary>Processo e recursos auxiliares de uma sessão shell recém-criada.</summary>
internal sealed record PersistentShellLaunch(
    ProcessStartInfo StartInfo,
    IAsyncDisposable? Companion = null,
    Func<IReadOnlyList<string>>? DeniedDomains = null,
    string? Warning = null);

/// <summary>
/// Sessões shell vivas usadas pelo <c>shell_exec</c>
/// (SPEC-20261204-persistent-shell-sessions). Os processos são efêmeros,
/// ficam em memória e são serializados por sessão para preservar cwd,
/// variáveis exportadas e funções sem compartilhar estado entre usuários,
/// runs, workspaces ou sessões nomeadas.
/// </summary>
public sealed class PersistentShellService : IAsyncDisposable
{
    private const int MaxSessions = 64;
    private static readonly TimeSpan IdleTtl = TimeSpan.FromMinutes(30);

    private readonly ConcurrentDictionary<string, ShellSession> _sessions =
        new(StringComparer.Ordinal);
    private readonly object _mapSync = new();
    private readonly CancellationTokenSource _cleanupCts = new();
    private readonly Task _cleanupLoop;
    private bool _disposed;

    /// <summary>Inicia o reaper periódico de sessões idle.</summary>
    public PersistentShellService()
    {
        _cleanupLoop = Task.Run(CleanupLoopAsync, _cleanupCts.Token);
    }

    /// <summary>
    /// Executa um comando na sessão identificada por <paramref name="key"/>.
    /// A factory cria o processo já configurado (plain ou sandboxed) sempre
    /// que a sessão precisa nascer/recomeçar.
    /// </summary>
    internal async Task<PersistentShellOutcome> ExecuteAsync(
        string key,
        string command,
        string? sudoPassword,
        TimeSpan timeout,
        IReadOnlyDictionary<string, string>? env,
        IReadOnlyCollection<string>? secretsToScrub,
        Func<CancellationToken, Task<PersistentShellLaunch>> launchFactory,
        bool reset,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await CleanupIdleAsync(ct);

        while (true)
        {
            ShellSession session;
            lock (_mapSync)
            {
                session = _sessions.GetOrAdd(key, _ => new ShellSession());
            }
            await session.Gate.WaitAsync(ct);
            try
            {
                if (session.Retired)
                {
                    continue;
                }
                var wasAlive = session.IsAlive;
                var didReset = false;
                if (reset && wasAlive)
                {
                    await session.StopAsync();
                    wasAlive = false;
                    didReset = true;
                }
                else if (reset)
                {
                    didReset = true;
                }

                if (!session.IsAlive)
                {
                    try
                    {
                        await session.StartAsync(launchFactory, env, ct);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException
                        or System.ComponentModel.Win32Exception or IOException)
                    {
                        return Finish(-1,
                            $"Falha ao iniciar processo persistente: {ex.Message}",
                            false, false, didReset, true, [], secretsToScrub, null);
                    }
                }

                session.Touch();
                var outcome = await session.RunCommandAsync(
                    command, sudoPassword, timeout, ct);
                session.Touch();
                return Finish(outcome.ExitCode, outcome.Output, outcome.TimedOut,
                    wasAlive, didReset, outcome.ShellExited,
                    session.Warnings(), secretsToScrub, session.CurrentDirectory,
                    outcome.ChunkId, outcome.ChunkSequence, outcome.ShellWallTimeMs);
            }
            finally
            {
                session.Gate.Release();
                await EnforceCapAsync(key, ct);
            }
        }
    }

    /// <summary>Cwd rastreado da sessão cujo identificador começa com o prefixo base informado.</summary>
    internal string? CurrentDirectoryForBaseKey(string baseKey)
    {
        return _sessions
            .Where(x => x.Key == baseKey || x.Key.StartsWith(baseKey + "\n", StringComparison.Ordinal))
            .OrderByDescending(x => x.Value.LastUsed)
            .Select(x => x.Value.CurrentDirectory)
            .FirstOrDefault(x => !string.IsNullOrEmpty(x));
    }

    /// <summary>Monta o identificador estável da sessão.</summary>
    internal static string KeyFor(
        string userId, string? chatId, string? runId,
        string workspacePath, string sessionName)
    {
        var owner = runId is not null ? $"run:{runId}"
            : chatId is not null ? $"chat:{chatId}"
            : $"user:{userId}";
        return string.Join('\n',
            userId, owner, Path.GetFullPath(workspacePath), sessionName);
    }

    /// <summary>
    /// Finaliza a operação.
    /// </summary>
    private static PersistentShellOutcome Finish(
        int exitCode, string rawOutput, bool timedOut,
        bool shellReused, bool shellReset, bool shellExited,
        IReadOnlyList<string> warnings,
        IReadOnlyCollection<string>? secretsToScrub,
        string? currentDirectory,
        string? chunkId = null,
        int? chunkSequence = null,
        long? shellWallTimeMs = null)
    {
        var output = SecretScrubber.Scrub(rawOutput, secretsToScrub) ?? string.Empty;
        return new PersistentShellOutcome(
            exitCode, output, false, timedOut,
            shellReused, shellReset, shellExited, warnings, currentDirectory,
            chunkId, chunkSequence, shellWallTimeMs);
    }

    /// <summary>Invalida variantes antigas da mesma sessão lógica (ex.: env/secrets mudaram).</summary>
    internal async Task InvalidateVariantsAsync(
        string baseKey, string currentKey, CancellationToken ct)
    {
        var victims = _sessions
            .Where(x => x.Key != currentKey
                && x.Key.StartsWith(baseKey + "\n", StringComparison.Ordinal))
            .Select(x => x.Key)
            .ToList();
        foreach (var victim in victims)
        {
            if (_sessions.TryRemove(victim, out var removed))
            {
                removed.Retire();
                await DisposeIfIdleAsync(removed, ct);
            }
        }
    }

    /// <summary>
    /// Limpa ocioso de forma assíncrona.
    /// </summary>
    private async Task CleanupIdleAsync(CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow - IdleTtl;
        foreach (var (key, session) in _sessions)
        {
            if (session.LastUsed >= cutoff || session.Gate.CurrentCount == 0)
            {
                continue;
            }
            if (_sessions.TryRemove(key, out var removed))
            {
                removed.Retire();
                await DisposeIfIdleAsync(removed, ct);
            }
        }
    }

    /// <summary>
    /// Aplica o limite de sessões ou recursos de forma assíncrona.
    /// </summary>
    private async Task EnforceCapAsync(string currentKey, CancellationToken ct)
    {
        if (_sessions.Count <= MaxSessions)
        {
            return;
        }
        var victim = _sessions
            .Where(x => x.Key != currentKey && x.Value.Gate.CurrentCount > 0)
            .OrderBy(x => x.Value.LastUsed)
            .FirstOrDefault();
        if (victim.Key is not null
            && _sessions.TryRemove(victim.Key, out var removed))
        {
            removed.Retire();
            await DisposeIfIdleAsync(removed, ct);
        }
    }

    /// <summary>
    /// Descarta a sessão quando ela estiver ociosa.
    /// </summary>
    private static async Task DisposeIfIdleAsync(
        ShellSession session, CancellationToken ct)
    {
        if (!await session.Gate.WaitAsync(0, ct))
        {
            _ = DisposeWhenFreeAsync(session);
            return;
        }
        try
        {
            await session.DisposeAsync();
        }
        finally
        {
            session.Gate.Release();
        }
    }

    /// <summary>
    /// Descarta o recurso assim que ele ficar livre.
    /// </summary>
    private static async Task DisposeWhenFreeAsync(ShellSession session)
    {
        try
        {
            await session.Gate.WaitAsync();
            try
            {
                await session.DisposeAsync();
            }
            finally
            {
                session.Gate.Release();
            }
        }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Limpa loop de forma assíncrona.
    /// </summary>
    private async Task CleanupLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        try
        {
            while (await timer.WaitForNextTickAsync(_cleanupCts.Token))
            {
                await CleanupIdleAsync(_cleanupCts.Token);
            }
        }
        catch (OperationCanceledException) when (_cleanupCts.IsCancellationRequested)
        {
            // Shutdown normal do serviço.
        }
    }

    /// <summary>
    /// Libera os recursos assíncronos utilizados pela instância.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        await _cleanupCts.CancelAsync();
        try
        {
            await _cleanupLoop;
        }
        catch (OperationCanceledException) { }
        _cleanupCts.Dispose();
        foreach (var session in _sessions.Values)
        {
            await session.DisposeAsync();
        }
        _sessions.Clear();
    }

    private sealed class ShellSession : IAsyncDisposable
    {
        private const int MarkerScanTailChars = 8_192;
        private readonly object _outputSync = new();
        private readonly StringBuilder _output = new();
        private Process? _process;
        private IAsyncDisposable? _companion;
        private Func<IReadOnlyList<string>>? _deniedDomains;
        private string? _warning;
        private readonly string _generationId = Guid.NewGuid().ToString("N")[..12];
        private int _commandSequence;

        public SemaphoreSlim Gate { get; } = new(1, 1);
        public DateTimeOffset LastUsed { get; private set; } = DateTimeOffset.UtcNow;
        public bool Retired { get; private set; }
        public string? CurrentDirectory { get; private set; }

        /// <summary>
        /// Retira a operação.
        /// </summary>
        public void Retire() => Retired = true;

        public bool IsAlive
        {
            get
            {
                try
                {
                    return _process is { HasExited: false };
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// Atualiza o timestamp de a operação.
        /// </summary>
        public void Touch() => LastUsed = DateTimeOffset.UtcNow;

        /// <summary>
        /// Inicia a operação de forma assíncrona.
        /// </summary>
        public async Task StartAsync(
            Func<CancellationToken, Task<PersistentShellLaunch>> launchFactory,
            IReadOnlyDictionary<string, string>? env,
            CancellationToken ct)
        {
            await StopAsync();
            var launch = await launchFactory(ct);
            var psi = launch.StartInfo;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.UseShellExecute = false;
            if (env is not null)
            {
                foreach (var (key, value) in env)
                {
                    psi.Environment[key] = value;
                }
            }

            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            try
            {
                process.Start();
            }
            catch
            {
                if (launch.Companion is not null)
                {
                    await launch.Companion.DisposeAsync();
                }
                process.Dispose();
                throw;
            }

            _process = process;
            CurrentDirectory = string.IsNullOrEmpty(psi.WorkingDirectory) ? null : Path.GetFullPath(psi.WorkingDirectory);
            _companion = launch.Companion;
            _deniedDomains = launch.DeniedDomains;
            _warning = launch.Warning;
            ClearOutput();
            _ = Task.Run(() => ReadLoopAsync(process.StandardOutput), CancellationToken.None);
            _ = Task.Run(() => ReadLoopAsync(process.StandardError), CancellationToken.None);
            Touch();
        }

        /// <summary>
        /// Executa a operação de comando de forma assíncrona.
        /// </summary>
        public async Task<RawCommandOutcome> RunCommandAsync(
            string command, string? sudoPassword, TimeSpan timeout,
            CancellationToken ct)
        {
            var process = _process ?? throw new InvalidOperationException("shell não iniciado");
            var marker = "__OWUI_DONE_" + Guid.NewGuid().ToString("N");
            var chunkSequence = ++_commandSequence;
            var chunkId = $"chk-{_generationId}-{chunkSequence:0000}";
            var startedAt = Stopwatch.GetTimestamp();
            ClearOutput();

            RawCommandOutcome WithTelemetry(RawCommandOutcome outcome) => outcome with
            {
                ChunkId = chunkId,
                ChunkSequence = chunkSequence,
                ShellWallTimeMs = Math.Max(
                    0, (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds),
            };

            var script = BuildScript(command, sudoPassword, marker);
            try
            {
                await process.StandardInput.WriteAsync(script.AsMemory(), ct);
                await process.StandardInput.FlushAsync(ct);
            }
            catch (IOException) when (process.HasExited)
            {
                return WithTelemetry(new RawCommandOutcome(
                    process.ExitCode, ConsumeAllOutput(), false, true));
            }

            var deadline = DateTimeOffset.UtcNow + timeout;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    if (TryConsumeMarker(marker, out var marked))
                    {
                        return WithTelemetry(marked);
                    }
                    if (!IsAlive)
                    {
                        await Task.Delay(100, CancellationToken.None);
                        return WithTelemetry(new RawCommandOutcome(
                            SafeExitCode(process), ConsumeAllOutput(), false, true));
                    }
                    if (DateTimeOffset.UtcNow >= deadline)
                    {
                        KillProcessTree(process);
                        await Task.Delay(100, CancellationToken.None);
                        return WithTelemetry(new RawCommandOutcome(
                            -1, ConsumeAllOutput(), true, true));
                    }
                    await Task.Delay(40, CancellationToken.None);
                }
                ct.ThrowIfCancellationRequested();
                throw new UnreachableException();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Sem matar o shell, o comando cancelado continuaria gravando
                // no mesmo processo e misturando estado/saída da próxima call.
                KillProcessTree(process);
                throw;
            }
        }

        /// <summary>
        /// Retorna avisos de o item.
        /// </summary>
        public IReadOnlyList<string> Warnings()
        {
            var warnings = new List<string>();
            if (!string.IsNullOrEmpty(_warning))
            {
                warnings.Add(_warning);
            }
            if (_deniedDomains?.Invoke() is { Count: > 0 } denied)
            {
                warnings.Add("[sandbox] domínios bloqueados: "
                    + string.Join(", ", denied)
                    + " (evento sandbox.network.denied).");
            }
            return warnings;
        }

        /// <summary>
        /// Interrompe a operação de forma assíncrona.
        /// </summary>
        public async Task StopAsync()
        {
            var process = _process;
            _process = null;
            if (process is not null)
            {
                KillProcessTree(process);
                process.Dispose();
            }
            if (_companion is not null)
            {
                await _companion.DisposeAsync();
                _companion = null;
            }
            _deniedDomains = null;
            _warning = null;
            CurrentDirectory = null;
            ClearOutput();
        }

        /// <summary>
        /// Libera os recursos assíncronos utilizados pela instância.
        /// </summary>
        public async ValueTask DisposeAsync() => await StopAsync();

        /// <summary>
        /// Lê os dados de loop de forma assíncrona.
        /// </summary>
        private async Task ReadLoopAsync(StreamReader reader)
        {
            var chars = new char[1024];
            try
            {
                while (true)
                {
                    var read = await reader.ReadAsync(chars.AsMemory());
                    if (read <= 0)
                    {
                        return;
                    }
                    lock (_outputSync)
                    {
                        _output.Append(chars, 0, read);
                    }
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }

        /// <summary>
        /// Tenta executar consumo marcador e indica se a operação foi bem-sucedida.
        /// </summary>
        private bool TryConsumeMarker(
            string marker, out RawCommandOutcome outcome)
        {
            lock (_outputSync)
            {
                var scanLength = Math.Min(_output.Length, MarkerScanTailChars);
                var scanStart = _output.Length - scanLength;
                var tail = _output.ToString(scanStart, scanLength);
                var tailIndex = tail.IndexOf(marker, StringComparison.Ordinal);
                if (tailIndex < 0)
                {
                    outcome = default!;
                    return false;
                }
                var tailLineEnd = tail.IndexOf('\n', tailIndex);
                if (tailLineEnd < 0)
                {
                    outcome = default!;
                    return false;
                }
                var digitsAndCwd = tail[(tailIndex + marker.Length)..tailLineEnd];
                var markerIndex = scanStart + tailIndex;
                var lineEnd = scanStart + tailLineEnd;
                var separator = digitsAndCwd.IndexOf('|');
                var digits = separator >= 0 ? digitsAndCwd[..separator] : digitsAndCwd;
                if (!int.TryParse(digits, out var exitCode))
                {
                    outcome = default!;
                    return false;
                }
                if (separator >= 0 && separator + 1 < digitsAndCwd.Length)
                {
                    CurrentDirectory = digitsAndCwd[(separator + 1)..];
                }

                var output = _output.ToString(0, markerIndex);
                if (output.EndsWith('\n'))
                {
                    output = output[..^1];
                }
                _output.Remove(0, lineEnd + 1);
                outcome = new RawCommandOutcome(exitCode, output, false, false);
                return true;
            }
        }

        /// <summary>
        /// Consome todos saída.
        /// </summary>
        private string ConsumeAllOutput()
        {
            lock (_outputSync)
            {
                var text = _output.ToString();
                _output.Clear();
                return text;
            }
        }

        /// <summary>
        /// Limpa a saída acumulada da sessão.
        /// </summary>
        private void ClearOutput()
        {
            lock (_outputSync)
            {
                _output.Clear();
            }
        }

        /// <summary>
        /// Constrói script.
        /// </summary>
        private static string BuildScript(
            string command, string? sudoPassword, string marker)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(sudoPassword)
                && command.Contains("sudo", StringComparison.Ordinal))
            {
                // O redirecionamento do grupo esconde até o xtrace da linha
                // que contém a senha; stderr do sudo é um trade-off aceito
                // para não vazar a credencial numa sessão com `set -x`.
                sb.Append("{ command printf '%s\n' ")
                    .Append(ShellQuote(sudoPassword))
                    .Append(" | sudo -S -p '' -v; } 2>/dev/null\n");
            }
            var rcName = "__owui_rc_" + marker[^8..];
            sb.Append("if command printf '%s' ")
                .Append(ShellQuote(command))
                .Append(" | /bin/sh -n 2>&1\nthen\n");
            sb.Append("eval ")
                .Append(ShellQuote(command))
                .Append(" </dev/null 2>&1\n");
            sb.Append(rcName).Append("=$?\nelse\n")
                .Append(rcName).Append("=2\nfi\n");
                // /bin/pwd evita falsificação de $PWD contra os guardrails Git.
            sb.Append("command printf '\n")
                .Append(marker)
                .Append("%s|%s\n' \"$").Append(rcName)
                    .Append("\" \"$(/bin/pwd -P 2>/dev/null || command pwd)\"\n");
            sb.Append("unset ").Append(rcName).Append("\n");
            return sb.ToString();
        }

        /// <summary>
        /// Escapa um valor para uso seguro em comando shell.
        /// </summary>
        private static string ShellQuote(string value) =>
            "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

        /// <summary>
        /// Produz uma versão segura de exit código.
        /// </summary>
        private static int SafeExitCode(Process process)
        {
            try
            {
                return process.HasExited ? process.ExitCode : -1;
            }
            catch (InvalidOperationException)
            {
                return -1;
            }
        }

        /// <summary>
        /// Interrompe processo tree.
        /// </summary>
        private static void KillProcessTree(Process process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
            catch (NotSupportedException) { }
        }
    }

    private sealed record RawCommandOutcome(
        int ExitCode, string Output, bool TimedOut, bool ShellExited)
    {
        public string? ChunkId { get; init; }
        public int? ChunkSequence { get; init; }
        public long? ShellWallTimeMs { get; init; }
    }
}
