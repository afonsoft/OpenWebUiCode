using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace OpenWebUI.Infrastructure.ChatTools;

/// <summary>Resultado estrutural de uma ação de debugging.</summary>
internal sealed record DebugActionOutcome(
    string State,
    bool SessionReused,
    int? ThreadId,
    int? FrameId,
    object? Data,
    string? Error = null,
    string? Warning = null);

/// <summary>Processo do adapter e recursos auxiliares do confinamento.</summary>
internal sealed record DebugLaunch(
    System.Diagnostics.ProcessStartInfo StartInfo,
    IAsyncDisposable? Companion = null,
    string? Warning = null);

/// <summary>Breakpoints enviados antes de configurationDone.</summary>
internal sealed record DebugInitialBreakpoints(
    string Path, IReadOnlyList<Dictionary<string, object?>> Breakpoints);

/// <summary>Lifecycle efêmero de sessões Debug Adapter Protocol.</summary>
public sealed class DebugSessionService : IAsyncDisposable
{
    /// <summary>Resolve o request kind do launch: explícito validado, ou
    /// inferido — com program é launch, sem é attach (SPEC-DAP).</summary>
    internal static string ResolveRequestKind(
        Dictionary<string, JsonElement> launchArguments)
    {
        string requestKind;
        if (launchArguments.TryGetValue("request", out var requestEl)
            && requestEl.ValueKind == JsonValueKind.String)
        {
            requestKind = requestEl.GetString() ?? "launch";
        }
        else
        {
            requestKind = launchArguments.ContainsKey("program") ? "launch" : "attach";
        }
        if (requestKind is not ("launch" or "attach"))
        {
            throw new InvalidOperationException("launch.request deve ser 'launch' ou 'attach'");
        }
        return requestKind;
    }

    private const int DefaultMaxSessions = 16;
    private const string ErrorState = "error";
    private const string TerminatedState = "terminated";
    private static readonly TimeSpan IdleTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(10);
    private readonly TimeSpan _requestTimeout;
    private readonly int _maxSessions;
    private readonly ConcurrentDictionary<string, DebugSession> _sessions = new();
    private readonly CancellationTokenSource _cleanupCts = new();
    private readonly Task _cleanupLoop;
    private bool _disposed;

    /// <summary>Inicia cleanup periódico de sessões idle.</summary>
    public DebugSessionService(TimeSpan? requestTimeout = null, int maxSessions = DefaultMaxSessions)
    {
        _requestTimeout = requestTimeout ?? DefaultRequestTimeout;
        _maxSessions = Math.Max(1, maxSessions);
        _cleanupLoop = Task.Run(CleanupLoopAsync, _cleanupCts.Token);
    }

    /// <summary>
    /// Gera a chave de for.
    /// </summary>
    internal static string KeyFor(
        string userId, string? chatId, string? runId, string workspacePath, string sessionName)
    {
        var owner = runId is not null ? $"run:{runId}"
            : chatId is not null ? $"chat:{chatId}"
            : $"user:{userId}";
        return string.Join('\n', userId, owner, Path.GetFullPath(workspacePath), sessionName);
    }

    /// <summary>
    /// Inicia a operação de forma assíncrona.
    /// </summary>
    internal async Task<DebugActionOutcome> StartAsync(
        string key, Func<CancellationToken, Task<DebugLaunch>> launchFactory,
        JsonElement launch, CancellationToken ct,
        DebugInitialBreakpoints? initialBreakpoints = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        CleanupIdle();
        var session = _sessions.GetOrAdd(key, _ => new DebugSession(_requestTimeout));
        await session.Gate.WaitAsync(ct);
        try
        {
            if (session.IsAlive)
            {
                return session.Outcome(null, sessionReused: true);
            }
            await session.StopAsync();
            var processLaunch = await launchFactory(ct);
            await session.StartAsync(processLaunch, launch, ct, initialBreakpoints);
            EnforceCap(key);
            var data = session.Warning is null ? null : new { warning = session.Warning };
            return session.Outcome(data, sessionReused: false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await session.StopAsync();
            throw;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or JsonException or System.ComponentModel.Win32Exception)
        {
            await session.StopAsync();
            return new DebugActionOutcome(ErrorState, false, null, null, null, ex.Message);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    internal async Task<DebugActionOutcome> ExecuteAsync(
        string key, Func<DebugSession, CancellationToken, Task<object?>> action,
        CancellationToken ct, bool allowTerminal = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_sessions.TryGetValue(key, out var session))
        {
            return new DebugActionOutcome(ErrorState, false, null, null, null, "sessão de debug inexistente ou encerrada");
        }
        await session.Gate.WaitAsync(ct);
        try
        {
            if (!session.IsAlive && !(allowTerminal && session.IsTerminal))
            {
                await session.StopAsync();
                if (!session.IsTerminal)
                {
                    _sessions.TryRemove(key, out _);
                }
                return new DebugActionOutcome(ErrorState, false, null, null, null, "adaptador DAP encerrado");
            }
            var data = await action(session, ct);
            session.Touch();
            return session.Outcome(data, sessionReused: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or JsonException)
        {
            if (!session.IsAlive)
            {
                await session.StopAsync();
                if (!session.IsTerminal)
                {
                    _sessions.TryRemove(key, out _);
                }
            }
            return new DebugActionOutcome(ErrorState, true, session.ThreadId, session.FrameId, null, ex.Message);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    /// <summary>
    /// Interrompe a operação de forma assíncrona.
    /// </summary>
    internal async Task<DebugActionOutcome> StopAsync(string key, CancellationToken ct)
    {
        if (!_sessions.TryRemove(key, out var session))
        {
            return new DebugActionOutcome(TerminatedState, false, null, null, null);
        }
        await session.Gate.WaitAsync(ct);
        try
        {
            var outcome = session.Outcome(null, sessionReused: true) with { State = TerminatedState };
            await session.StopAsync();
            return outcome;
        }
        finally
        {
            session.Gate.Release();
        }
    }

    /// <summary>
    /// Limpa ocioso.
    /// </summary>
    private void CleanupIdle()
    {
        var cutoff = DateTimeOffset.UtcNow - IdleTtl;
        foreach (var (key, session) in _sessions)
        {
            if (session.LastUsed < cutoff && _sessions.TryRemove(key, out var removed))
            {
                _ = DisposeWhenFreeAsync(removed);
            }
        }
    }

    /// <summary>
    /// Aplica o limite de sessões ou recursos.
    /// </summary>
    private void EnforceCap(string currentKey)
    {
        var currentUser = currentKey.Split('\n')[0];
        while (_sessions.Count > _maxSessions)
        {
            // Nunca escolhe a sessão de outro usuário como vítima do limite
            // global; sem candidato do próprio usuário, o cap vira pressão de
            // recursos auditável em vez de um canal cross-user de interrupção.
            var victim = _sessions
                .Where(x => x.Key.Split('\n')[0] == currentUser && x.Key != currentKey)
                .OrderBy(x => x.Value.LastUsed)
                .FirstOrDefault();
            if (victim.Key is null || !_sessions.TryRemove(victim.Key, out var removed))
            {
                return;
            }
            _ = DisposeWhenFreeAsync(removed);
        }
    }

    /// <summary>
    /// Descarta o recurso assim que ele ficar livre.
    /// </summary>
    private static async Task DisposeWhenFreeAsync(DebugSession session)
    {
        try
        {
            await session.Gate.WaitAsync();
            try
            {
                await session.StopAsync();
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
                CleanupIdle();
            }
        }
        catch (OperationCanceledException) when (_cleanupCts.IsCancellationRequested)
        {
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
        try { await _cleanupLoop; } catch (OperationCanceledException) { }
        _cleanupCts.Dispose();
        foreach (var session in _sessions.Values)
        {
            await session.StopAsync();
        }
        _sessions.Clear();
    }

    internal sealed class DebugSession(TimeSpan requestTimeout) : IAsyncDisposable
    {
        private readonly StringBuilder _output = new();
        private DapClient? _client;
        private IAsyncDisposable? _companion;
        private TaskCompletionSource<bool> _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _terminated;

        public SemaphoreSlim Gate { get; } = new(1, 1);
        public DateTimeOffset LastUsed { get; private set; } = DateTimeOffset.UtcNow;
        public bool IsAlive => _client?.IsAlive == true && _terminated == 0;
        public bool IsTerminal => State is TerminatedState or "exited" || _terminated != 0;
        public int? ThreadId { get; internal set; }
        public int? FrameId { get; internal set; }
        public string State { get; private set; } = "initializing";
        public string? Warning { get; private set; }
        public TimeSpan Timeout => requestTimeout;

        /// <summary>
        /// Atualiza o timestamp de a operação.
        /// </summary>
        public void Touch() => LastUsed = DateTimeOffset.UtcNow;

        /// <summary>Kind do request DAP: explícito via launch.request,
        /// senão inferido — program presente é launch, ausente é attach.
        /// Valida que o valor final é launch|attach.</summary>
        /// <summary>
        /// Inicia a operação de forma assíncrona.
        /// </summary>
        public async Task StartAsync(DebugLaunch processLaunch, JsonElement launch, CancellationToken ct, DebugInitialBreakpoints? initialBreakpoints = null)
        {
            _companion = processLaunch.Companion;
            Warning = processLaunch.Warning;
            DapClient client;
            try
            {
                client = new DapClient(processLaunch.StartInfo);
            }
            catch
            {
                if (_companion is not null)
                {
                    await _companion.DisposeAsync();
                    _companion = null;
                }
                throw;
            }
            client.EventReceived += OnEvent;
            _client = client;
            _terminated = 0;
            _initialized = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            State = "initializing";
            var initialize = await client.RequestAsync("initialize", new
            {
                clientID = "openwebui-dotnet",
                clientName = "OpenWebUI Code",
                adapterID = "generic",
                linesStartAt1 = true,
                columnsStartAt1 = true,
                pathFormat = "path",
                supportsVariableType = true,
                supportsEvaluateForHovers = false,
            }, requestTimeout, ct);
            var launchArguments = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(launch.GetRawText())
                ?? new Dictionary<string, JsonElement>();
            var requestKind = ResolveRequestKind(launchArguments);
            launchArguments.Remove("request");
            var launchResponse = client.RequestAsync(requestKind, launchArguments, requestTimeout, ct);
            if (initialize.TryGetProperty("body", out var capabilities)
                && capabilities.TryGetProperty("supportsConfigurationDoneRequest", out var supported)
                && supported.GetBoolean())
            {
                if (initialBreakpoints is not null)
                {
                    await _initialized.Task.WaitAsync(requestTimeout, ct);
                    await client.RequestAsync("setBreakpoints", new
                    {
                        source = new { path = initialBreakpoints.Path },
                        breakpoints = initialBreakpoints.Breakpoints,
                    }, requestTimeout, ct);
                }
                else
                {
                    try
                    {
                        var ready = await Task.WhenAny(_initialized.Task, launchResponse)
                            .WaitAsync(TimeSpan.FromSeconds(2), ct);
                        if (ready == launchResponse)
                        {
                            await launchResponse;
                        }
                    }
                    catch (TimeoutException)
                    {
                    }
                }
                await client.RequestAsync("configurationDone", null, requestTimeout, ct);
            }
            await launchResponse;
            if (State == "initializing")
            {
                State = "running";
            }
            Touch();
        }

        /// <summary>
        /// Obtém o cliente da sessão de depuração de forma assíncrona.
        /// </summary>
        public async Task<DapClient> ClientAsync()
        {
            await Task.CompletedTask;
            return _client ?? throw new InvalidOperationException("sessão DAP não iniciada");
        }

        /// <summary>
        /// Retorna resultado de o item.
        /// </summary>
        public DebugActionOutcome Outcome(object? data, bool sessionReused) =>
            new(State, sessionReused, ThreadId, FrameId, data, Warning: Warning);

        /// <summary>
        /// Exige thread de forma assíncrona.
        /// </summary>
        public async Task<int> RequireThreadAsync(DapClient client, CancellationToken ct)
        {
            if (ThreadId is not null)
            {
                return ThreadId.Value;
            }
            var response = await client.RequestAsync("threads", null, requestTimeout, ct);
            if (response.TryGetProperty("body", out var body)
                && body.TryGetProperty("threads", out var threads)
                && threads.GetArrayLength() > 0)
            {
                ThreadId = threads[0].GetProperty("id").GetInt32();
                return ThreadId.Value;
            }
            throw new InvalidOperationException("adapter não retornou threads");
        }

        /// <summary>
        /// Marca running.
        /// </summary>
        public void MarkRunning()
        {
            State = "running";
            FrameId = null;
        }

        /// <summary>
        /// Acrescenta saída.
        /// </summary>
        public void AppendOutput(string text)
        {
            lock (_output)
            {
                if (_output.Length < 64_000)
                {
                    _output.Append(text);
                }
            }
        }

        /// <summary>
        /// Lê os dados de saída.
        /// </summary>
        public string ReadOutput()
        {
            lock (_output)
            {
                var text = _output.ToString();
                _output.Clear();
                return text;
            }
        }

        /// <summary>
        /// Processa o evento de evento.
        /// </summary>
        private void OnEvent(JsonElement evt)
        {
            if (!evt.TryGetProperty("event", out var name))
            {
                return;
            }
            switch (name.GetString())
            {
                case "initialized":
                    _initialized.TrySetResult(true);
                    break;
                case "stopped":
                    State = "stopped";
                    if (evt.TryGetProperty("body", out var stopped)
                        && stopped.TryGetProperty("threadId", out var thread))
                    {
                        ThreadId = thread.GetInt32();
                    }
                    FrameId = null;
                    break;
                case "continued":
                    State = "running";
                    break;
                case TerminatedState:
                    State = TerminatedState;
                    Interlocked.Exchange(ref _terminated, 1);
                    break;
                case "exited":
                    State = "exited";
                    Interlocked.Exchange(ref _terminated, 1);
                    break;
                case "output":
                    if (evt.TryGetProperty("body", out var body)
                        && body.TryGetProperty("output", out var output))
                    {
                        AppendOutput(output.GetString() ?? string.Empty);
                    }
                    break;
            }
        }

        /// <summary>
        /// Interrompe a operação de forma assíncrona.
        /// </summary>
        public async Task StopAsync()
        {
            var client = _client;
            _client = null;
            if (client is null)
            {
                return;
            }
            try
            {
                if (client.IsAlive)
                {
                    await client.RequestAsync("disconnect", new { terminateDebuggee = true },
                        TimeSpan.FromSeconds(2), CancellationToken.None);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or OperationCanceledException)
            {
            }
            await client.DisposeAsync();
            if (_companion is not null)
            {
                await _companion.DisposeAsync();
                _companion = null;
            }
            Warning = null;
        }

        /// <summary>
        /// Libera os recursos assíncronos utilizados pela instância.
        /// </summary>
        public async ValueTask DisposeAsync() => await StopAsync();
    }
}
