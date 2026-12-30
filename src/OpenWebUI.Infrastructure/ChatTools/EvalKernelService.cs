using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenWebUI.Infrastructure.Sandbox;

namespace OpenWebUI.Infrastructure.ChatTools;

/// <summary>Resultado estruturado de uma chamada bridge Python→tool.</summary>
public sealed record EvalKernelBridgeResult(
    bool Ok,
    string? Text = null,
    object? Result = null,
    bool Refused = false,
    string? Error = null);

/// <summary>Auditoria mínima de uma chamada bridge executada pela célula.</summary>
public sealed record EvalKernelBridgeAudit(
    string Name, bool Ok, long DurationMs, bool Refused);

/// <summary>Resultado de uma célula do kernel persistente.</summary>
public sealed record EvalKernelRunResult(
    string KernelId,
    string Status,
    string Stdout,
    string Stderr,
    string? Error,
    string? ErrorType,
    bool TimedOut,
    bool Truncated,
    int BridgeCalls,
    IReadOnlyList<EvalKernelBridgeAudit> Bridge,
    long DurationMs);

/// <summary>Diagnóstico best-effort de falhas não fatais durante cleanup de kernels.</summary>
internal static class EvalKernelCleanupDiagnostics
{
    private static int _count;

    /// <summary>Quantidade de falhas de cleanup registradas no processo.</summary>
    internal static int Count => Volatile.Read(ref _count);

    /// <summary>Registra a falha sem alterar a semântica best-effort do cleanup.</summary>
    internal static void Record(string operation, Exception exception)
    {
        Interlocked.Increment(ref _count);
        Trace.WriteLine($"eval-kernel cleanup '{operation}': {exception.GetType().Name}: {exception.Message}");
    }

    /// <summary>Zera o contador entre testes.</summary>
    internal static void ResetCountForTests() => Interlocked.Exchange(ref _count, 0);
}

/// <summary>Configuração de sandbox efetiva para novos processos kernel.</summary>
public sealed record EvalKernelLaunchOptions(
    string SessionKey, Sandbox.SandboxScope Scope);

/// <summary>Estado de um kernel persistente.</summary>
public sealed record EvalKernelStatus(
    string KernelId, bool Exists, bool Alive, int Cells, double IdleSeconds);

/// <summary>
/// Serviço de kernels Python persistentes por usuário+run/chat+workdir
/// (SPEC-20261205-persistent-eval-kernel): um processo supervisor por escopo,
/// protocolo NDJSON em stdin/stdout, execução sequencial por kernel, timeout e
/// cancelamento com kill da árvore. O supervisor redireciona stdout/stderr da
/// célula para buffers limitados; as linhas reais dos pipes são reservadas ao
/// protocolo. A bridge Python <c>tool(name,args)</c> volta ao host por NDJSON
/// e é executada pela tool chamadora, que aplica a allowlist.
/// </summary>
public sealed class EvalKernelService : IDisposable
{
    private static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(15);
    private readonly ConcurrentDictionary<string, Kernel> _kernels = new(StringComparer.Ordinal);

    /// <summary>Callback host da bridge — implementado pela tool com allowlist/contexto.</summary>
    public delegate Task<EvalKernelBridgeResult> BridgeCallback(
        string name, string argumentsJson, CancellationToken ct);

    /// <summary>Executa uma célula Python no kernel do escopo, criando-o se necessário.</summary>
    public async Task<EvalKernelRunResult> RunAsync(
        BuiltinToolContext context,
        string code,
        TimeSpan timeout,
        IReadOnlyDictionary<string, string>? env,
        IReadOnlyCollection<string>? secretsToScrub,
        BridgeCallback bridge,
        CancellationToken ct,
        EvalKernelLaunchOptions? launch = null)
    {
        PruneIdle();
        var key = ScopeKey(context);
        var kernel = _kernels.GetOrAdd(key,
            _ => new Kernel(key, context.WorkspacePath, env, launch));
        return await kernel.RunAsync(code, timeout, env, secretsToScrub, bridge, ct);
    }

    /// <summary>Remove e mata o kernel do escopo. A próxima run recria com estado limpo.</summary>
    public Task<bool> ResetAsync(BuiltinToolContext context, CancellationToken ct)
    {
        PruneIdle();
        var removed = _kernels.TryRemove(ScopeKey(context), out var kernel);
        kernel?.Dispose();
        return Task.FromResult(removed);
    }

    /// <summary>Inspeciona o estado atual sem criar kernel.</summary>
    public Task<EvalKernelStatus> StatusAsync(BuiltinToolContext context, CancellationToken ct)
    {
        PruneIdle();
        var key = ScopeKey(context);
        if (!_kernels.TryGetValue(key, out var kernel))
        {
            return Task.FromResult(new EvalKernelStatus(key, false, false, 0, 0));
        }
        return Task.FromResult(kernel.Status());
    }

    /// <summary>Mata kernels ociosos. Chamado nas operações — suficiente para evitar acúmulo em runs ativas.</summary>
    private void PruneIdle()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, kernel) in _kernels)
        {
            if (now - kernel.LastUsed <= IdleLimit)
            {
                continue;
            }
            if (_kernels.TryRemove(key, out var removed))
            {
                removed.Dispose();
            }
        }
    }

    /// <summary>
    /// Gera a chave de escopo do kernel de eval.
    /// </summary>
    private static string ScopeKey(BuiltinToolContext context)
    {
        var scope = context.RunId is { Length: > 0 } run ? $"run:{run}" : $"chat:{context.ChatId ?? "-"}";
        var material = string.Join('\n', context.UserId, scope,
            Path.GetFullPath(context.WorkspacePath));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)))
            .ToLowerInvariant()[..16];
    }

    /// <summary>
    /// Libera os recursos utilizados pela instância.
    /// </summary>
    public void Dispose()
    {
        foreach (var kernel in _kernels.Values)
        {
            kernel.Dispose();
        }
        _kernels.Clear();
    }

    private sealed class Kernel : IDisposable
    {
        private readonly string _workspace;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly StringBuilder _processStderr = new();
        private readonly EvalKernelLaunchOptions? _launch;
        private IReadOnlyDictionary<string, string>? _env;
        private Process? _process;
        private SandboxProxyServer? _proxy;
        private int _cells;
        private bool _dead;

        /// <summary>
        /// Inicializa uma nova instância da classe Kernel.
        /// </summary>
        public Kernel(string id, string workspace, IReadOnlyDictionary<string, string>? env,
            EvalKernelLaunchOptions? launch)
        {
            Id = id;
            _workspace = workspace;
            _env = CopyEnv(env);
            _launch = launch;
            LastUsed = DateTimeOffset.UtcNow;
        }

        public string Id { get; }
        public DateTimeOffset LastUsed { get; private set; }

        /// <summary>
        /// Obtém o status de operação.
        /// </summary>
        public EvalKernelStatus Status() => new(
            Id, true, !_dead && _process is { HasExited: false }, _cells,
            (DateTimeOffset.UtcNow - LastUsed).TotalSeconds);

        /// <summary>
        /// Executa a operação principal de forma assíncrona.
        /// </summary>
        public async Task<EvalKernelRunResult> RunAsync(
            string code, TimeSpan timeout, IReadOnlyDictionary<string, string>? env,
            IReadOnlyCollection<string>? secretsToScrub,
            BridgeCallback bridge, CancellationToken ct)
        {
            await _gate.WaitAsync(ct);
            try
            {
                LastUsed = DateTimeOffset.UtcNow;
                var started = Stopwatch.GetTimestamp();
                if (!EnvEquals(_env, env))
                {
                    Kill();
                    _env = CopyEnv(env);
                }
                await EnsureStartedAsync(ct);
                if (_process is null || _dead)
                {
                    return ErrorResult("kernel_unavailable", "Kernel Python não pôde iniciar.", started);
                }

                var cellId = Guid.NewGuid().ToString("N");
                var command = JsonSerializer.Serialize(new { type = "run", id = cellId, code });
                var audits = new List<EvalKernelBridgeAudit>();
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(timeout);
                try
                {
                    await _process.StandardInput.WriteLineAsync(command);
                    await _process.StandardInput.FlushAsync(ct);

                    while (true)
                    {
                        var line = await _process.StandardOutput.ReadLineAsync(timeoutCts.Token);
                        if (line is null)
                        {
                            _dead = true;
                            return ErrorResult("kernel_dead",
                                "Kernel Python terminou inesperadamente." + ProcessStderrSuffix(), started);
                        }

                        if (await HandleProtocolLineAsync(
                                line, cellId, bridge, audits, secretsToScrub, started, ct)
                            is { } runResult)
                        {
                            return runResult;
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    Kill();
                    throw;
                }
                catch (OperationCanceledException)
                {
                    Kill();
                    return new EvalKernelRunResult(
                        Id, "timeout", string.Empty, Scrub(ProcessStderrSnapshot(), secretsToScrub),
                        $"timeout após {(int)timeout.TotalSeconds}s", "TimeoutError", true, false,
                        audits.Count, audits, ElapsedMs(started));
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
                {
                    _dead = true;
                    return ErrorResult("kernel_io_error", Scrub(ex.Message, secretsToScrub), started);
                }
            }
            finally
            {
                LastUsed = DateTimeOffset.UtcNow;
                _gate.Release();
            }
        }

        /// <summary>
        /// Processa bridge de forma assíncrona.
        /// </summary>
        /// <summary>Processa uma linha do protocolo do kernel: executa callbacks
        /// de bridge, ignora linhas fora do protocolo ou de outras células e
        /// monta o resultado quando a linha é o result da célula corrente.</summary>
        private async Task<EvalKernelRunResult?> HandleProtocolLineAsync(
            string line, string cellId, BridgeCallback bridge,
            List<EvalKernelBridgeAudit> audits,
            IReadOnlyCollection<string>? secretsToScrub, long started,
            CancellationToken ct)
        {
            JsonDocument? doc;
            try
            {
                doc = JsonDocument.Parse(line);
            }
            catch (JsonException)
            {
                return null; // linha fora do protocolo não derruba a API.
            }

            using (doc)
            {
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var typeEl)
                    ? typeEl.GetString() : null;
                if (type == "bridge")
                {
                    await HandleBridgeAsync(root, bridge, audits, ct);
                    return null;
                }
                if (type != "result"
                    || !root.TryGetProperty("id", out var idEl)
                    || idEl.GetString() != cellId)
                {
                    return null;
                }

                _cells++;
                LastUsed = DateTimeOffset.UtcNow;
                var stdout = Scrub(ReadString(root, "stdout"), secretsToScrub);
                var stderr = Scrub(ReadString(root, "stderr"), secretsToScrub);
                var error = Scrub(ReadNullableString(root, "error"), secretsToScrub);
                var truncated = ReadBool(root, "truncated");
                var status = ReadString(root, "status");
                return new EvalKernelRunResult(
                    Id, status, stdout, stderr, error,
                    ReadNullableString(root, "errorType"), false, truncated,
                    audits.Count, audits, ElapsedMs(started));
            }
        }

        private async Task HandleBridgeAsync(
            JsonElement root, BridgeCallback bridge, List<EvalKernelBridgeAudit> audits, CancellationToken ct)
        {
            if (_process is null)
            {
                return;
            }
            var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
            var name = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? string.Empty : string.Empty;
            var args = root.TryGetProperty("args", out var argsEl) ? argsEl.GetRawText() : "{}";
            var started = Stopwatch.GetTimestamp();
            EvalKernelBridgeResult result;
            try
            {
                result = await bridge(name, args, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result = new EvalKernelBridgeResult(false, Error: ex.Message);
            }
            string response;
            try
            {
                response = result.Ok
                    ? JsonSerializer.Serialize(new
                    {
                        type = "bridge_result", id, ok = true,
                        payload = new { text = result.Text, result = result.Result, refused = result.Refused },
                    })
                    : JsonSerializer.Serialize(new
                    {
                        type = "bridge_result", id, ok = false,
                        error = result.Error ?? "bridge call failed",
                    });
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                result = result with
                {
                    Ok = false,
                    Error = "bridge result serialization failed: " + ex.GetType().Name,
                };
                response = JsonSerializer.Serialize(new
                {
                    type = "bridge_result", id, ok = false,
                    error = result.Error,
                });
            }
            audits.Add(new EvalKernelBridgeAudit(name, result.Ok, ElapsedMs(started), result.Refused));
            await _process.StandardInput.WriteLineAsync(response);
            await _process.StandardInput.FlushAsync(ct);
        }

        /// <summary>
        /// Copia as variáveis para que mutações do caller não alterem o processo já configurado.
        /// </summary>
        private static IReadOnlyDictionary<string, string>? CopyEnv(
            IReadOnlyDictionary<string, string>? env)
        {
            if (env is null)
            {
                return null;
            }
            var copy = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in env)
            {
                copy[key] = value;
            }
            return copy;
        }

        /// <summary>
        /// Compara variáveis por conteúdo; null e vazio significam ambos ausência de env customizada.
        /// </summary>
        private static bool EnvEquals(
            IReadOnlyDictionary<string, string>? left,
            IReadOnlyDictionary<string, string>? right)
        {
            if (left is null || left.Count == 0)
            {
                return right is null || right.Count == 0;
            }
            if (right is null || left.Count != right.Count)
            {
                return false;
            }
            foreach (var (key, value) in left)
            {
                if (!right.TryGetValue(key, out var other)
                    || !string.Equals(value, other, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Garante que started de forma assíncrona.
        /// </summary>
        private async Task EnsureStartedAsync(CancellationToken ct)
        {
            if (!_dead && _process is { HasExited: false })
            {
                return;
            }
            DisposeProcess();
            _dead = false;
            lock (_processStderr)
            {
                _processStderr.Clear();
            }
            var psi = CreateProcessStartInfo();

            try
            {
                _process = Process.Start(psi);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
                or InvalidOperationException or PlatformNotSupportedException)
            {
                _dead = true;
                AppendProcessStderr(ex.Message);
                return;
            }
            if (_process is null)
            {
                _dead = true;
                AppendProcessStderr("python3 não iniciou");
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    AppendProcessStderr(await _process.StandardError.ReadToEndAsync(ct));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Cancelamento externo já encerra o kernel no caminho principal.
                }
                catch (Exception ex) when (_dead || _process.HasExited)
                {
                    EvalKernelCleanupDiagnostics.Record("stderr-reader", ex);
                }
            }, ct);

            using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startupCts.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                var ready = await _process.StandardOutput.ReadLineAsync(startupCts.Token);
                if (ready is null || !ready.Contains("\"ready\"", StringComparison.Ordinal))
                {
                    _dead = true;
                    Kill();
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                _dead = true;
                Kill();
            }
        }

        /// <summary>
        /// Cria um resultado de erro padronizado.
        /// </summary>
        private EvalKernelRunResult ErrorResult(string type, string message, long started) => new(
            Id, "error", string.Empty, string.Empty, message, type, false, false,
            0, [], ElapsedMs(started));

        /// <summary>
        /// Acrescenta processo stderr.
        /// </summary>
        private void AppendProcessStderr(string value)
        {
            lock (_processStderr)
            {
                _processStderr.Append(value);
            }
        }

        /// <summary>
        /// Executa a operação de stderr snapshot.
        /// </summary>
        private string ProcessStderrSnapshot()
        {
            lock (_processStderr)
            {
                return _processStderr.ToString();
            }
        }

        /// <summary>
        /// Executa a operação de stderr suffix.
        /// </summary>
        private string ProcessStderrSuffix()
        {
            var stderr = ProcessStderrSnapshot().Trim();
            return stderr.Length == 0 ? string.Empty : " stderr: " + stderr[..Math.Min(500, stderr.Length)];
        }

        /// <summary>
        /// Cria processo start info.
        /// </summary>
        private ProcessStartInfo CreateProcessStartInfo()
        {
            static ProcessStartInfo Direct(string workspace, IReadOnlyDictionary<string, string>? env)
            {
                var direct = new ProcessStartInfo
                {
                    FileName = "python3",
                    WorkingDirectory = workspace,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                direct.ArgumentList.Add("-u");
                direct.ArgumentList.Add("-c");
                direct.ArgumentList.Add(SupervisorSource);
                if (env is not null)
                {
                    foreach (var (key, value) in env)
                    {
                        direct.Environment[key] = value;
                    }
                }
                return direct;
            }

            if (_launch?.Scope is not { } scope || scope.IsExcluded("eval_kernel"))
            {
                return Direct(_workspace, _env);
            }
            var bwrap = BwrapBuilder.FindBwrap();
            if (bwrap is null)
            {
                AppendProcessStderr("[sandbox] bwrap indisponível — execução sem confinamento.");
                return Direct(_workspace, _env);
            }
            int? proxyPort = null;
            if (scope.NetworkEnabled)
            {
                DisposeProxy();
                _proxy = SandboxProxyServer.Start(scope.AllowedDomains);
                proxyPort = _proxy.Port;
            }
            var command = "python3 -u -c " + ShellQuote(SupervisorSource);
            return BwrapBuilder.Build(
                bwrap, command, _workspace, scope, proxyPort, _env);
        }

        /// <summary>
        /// Escapa um valor para uso seguro em comando shell.
        /// </summary>
        private static string ShellQuote(string value) =>
            "'" + value.Replace("'", "'\''", StringComparison.Ordinal) + "'";

        /// <summary>
        /// Encerra o proxy de rede descartável.
        /// </summary>
        private void DisposeProxy()
        {
            if (_proxy is null)
            {
                return;
            }
            _ = _proxy.DisposeAsync();
            _proxy = null;
        }

        /// <summary>
        /// Interrompe a operação.
        /// </summary>
        private void Kill()
        {
            _dead = true;
            if (_process is null)
            {
                return;
            }
            try
            {
                if (!_process.HasExited)
                {
                    KillRecordedTree(_process);
                }
            }
            catch (InvalidOperationException ex) { EvalKernelCleanupDiagnostics.Record("kernel-kill", ex); }
            catch (System.ComponentModel.Win32Exception ex) { EvalKernelCleanupDiagnostics.Record("kernel-kill", ex); }
            catch (NotSupportedException ex) { EvalKernelCleanupDiagnostics.Record("kernel-kill", ex); }
        }

        /// <summary>
        /// Mata root e descendentes observados no Linux. Kill(entireProcessTree)
        /// pode perder netos por corrida de fork/reparenting; aqui fotografamos
        /// a árvore em /proc antes do root morrer e matamos cada pid registrado.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Baixo nível dependente de corrida/OS; comportamento externo coberto pelos testes de timeout/cancelamento.")]
        private static void KillRecordedTree(Process root)
        {
            var pids = OperatingSystem.IsLinux()
                ? TreePids(root.Id)
                : [];
            try
            {
                root.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException ex) { EvalKernelCleanupDiagnostics.Record("root-kill", ex); }
            catch (System.ComponentModel.Win32Exception ex) { EvalKernelCleanupDiagnostics.Record("root-kill", ex); }
            KillChildProcesses(pids, root.Id);
        }

        /// <summary>Mata cada pid registrado da árvore, exceto o root já morto;
        /// falhas individuais são registradas sem abortar os demais.</summary>
        [ExcludeFromCodeCoverage(Justification = "Baixo nível dependente de corrida/OS; comportamento externo coberto pelos testes de timeout/cancelamento.")]
        private static void KillChildProcesses(IReadOnlyList<int> pids, int rootId)
        {
            const string childKillOperation = "child-kill";
            foreach (var pid in pids.OrderDescending())
            {
                if (pid == rootId)
                {
                    continue;
                }
                try
                {
                    using var child = Process.GetProcessById(pid);
                    if (!child.HasExited)
                    {
                        child.Kill();
                    }
                }
                catch (ArgumentException ex) { EvalKernelCleanupDiagnostics.Record(childKillOperation, ex); }
                catch (InvalidOperationException ex) { EvalKernelCleanupDiagnostics.Record(childKillOperation, ex); }
                catch (System.ComponentModel.Win32Exception ex) { EvalKernelCleanupDiagnostics.Record(childKillOperation, ex); }
                catch (NotSupportedException ex) { EvalKernelCleanupDiagnostics.Record(childKillOperation, ex); }
            }
        }

        /// <summary>Lê o ppid de um diretório /proc/&lt;pid&gt; a partir do campo
        /// após o fechamento do comm em <c>stat</c>; devolve false para formato
        /// inesperado ou falha de leitura (processo efêmero).</summary>
        [ExcludeFromCodeCoverage(Justification = "Varredura de /proc dependente de plataforma e corrida de processos efêmeros.")]
        private static bool TryReadPpid(string dir, out int ppid)
        {
            ppid = 0;
            try
            {
                var stat = File.ReadAllText(Path.Join(dir, "stat"));
                var close = stat.LastIndexOf(')');
                if (close < 0 || close + 2 >= stat.Length)
                {
                    return false;
                }
                var fields = stat[(close + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                return fields.Length >= 2 && int.TryParse(fields[1], out ppid);
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        /// <summary>
        /// Obtém os identificadores de processo da árvore informada.
        /// </summary>
        [ExcludeFromCodeCoverage(Justification = "Varredura de /proc dependente de plataforma e corrida de processos efêmeros.")]
        private static IReadOnlyList<int> TreePids(int rootPid)
        {
            var children = new Dictionary<int, List<int>>();
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(dir), out var pid))
                {
                    continue;
                }
                if (!TryReadPpid(dir, out var ppid))
                {
                    continue;
                }
                if (!children.TryGetValue(ppid, out var list))
                {
                    list = [];
                    children[ppid] = list;
                }
                list.Add(pid);
            }

            var result = new List<int> { rootPid };
            var queue = new Queue<int>();
            queue.Enqueue(rootPid);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                if (!children.TryGetValue(current, out var list))
                {
                    continue;
                }
                foreach (var child in list)
                {
                    result.Add(child);
                    queue.Enqueue(child);
                }
            }
            return result;
        }

        /// <summary>
        /// Encerra e libera o processo informado.
        /// </summary>
        private void DisposeProcess()
        {
            if (_process is not null)
            {
                Kill();
                _process.Dispose();
                _process = null;
            }
            DisposeProxy();
        }

        /// <summary>
        /// Libera os recursos utilizados pela instância.
        /// </summary>
        public void Dispose() => DisposeProcess();

        /// <summary>
        /// Calcula o tempo decorrido em milissegundos.
        /// </summary>
        private static long ElapsedMs(long started) =>
            (long)((Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency);

        /// <summary>
        /// Lê uma cadeia de caracteres da fonte atual.
        /// </summary>
        private static string ReadString(JsonElement root, string name) =>
            root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
                ? el.GetString() ?? string.Empty : string.Empty;

        /// <summary>
        /// Lê os dados de nullable cadeia de caracteres.
        /// </summary>
        private static string? ReadNullableString(JsonElement root, string name) =>
            root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
                ? el.GetString() : null;

        /// <summary>
        /// Lê os dados de valor booleano.
        /// </summary>
        private static bool ReadBool(JsonElement root, string name) =>
            root.TryGetProperty(name, out var el) && el.ValueKind is JsonValueKind.True;

        /// <summary>
        /// Remove dados sensíveis de a operação.
        /// </summary>
        private static string Scrub(string? text, IEnumerable<string>? literals) =>
            SecretScrubber.Scrub(text, literals) ?? string.Empty;
    }

    /// <summary>Supervisor Python embutido. As linhas stdout do processo são protocolo NDJSON.</summary>
    private const string SupervisorSource = """
import sys
import os
import json
import tempfile
import traceback

# fd duplicado do pipe real: stdout da célula é redirecionado no nível
# de arquivo (fd 1/2), então o protocolo NDJSON continua isolado mesmo
# se a célula usar os.write/subprocessos em vez de sys.stdout.
_proto = os.fdopen(os.dup(1), "w", encoding="utf-8")
_bridge_seq = 0


def send(obj):
    _proto.write(json.dumps(obj, ensure_ascii=False, separators=(",", ":")) + "\n")
    _proto.flush()


class CapWriter:
    def __init__(self, cap=16000):
        self.parts = []
        self.size = 0
        self.cap = cap
        self.truncated = False

    def write(self, value):
        text = str(value)
        remaining = self.cap - self.size
        if remaining > 0:
            piece = text[:remaining]
            self.parts.append(piece)
            self.size += len(piece)
        if len(text) > remaining:
            self.truncated = True
        return len(text)

    def flush(self):
        return None

    def getvalue(self):
        return "".join(self.parts)


def make_globals():
    scope = {"__name__": "__main__"}

    def tool(name, args=None):
        global _bridge_seq
        _bridge_seq += 1
        call_id = "b" + str(_bridge_seq)
        send({"type": "bridge", "id": call_id, "name": name, "args": args or {}})
        line = sys.stdin.readline()
        if not line:
            raise RuntimeError("bridge host closed")
        try:
            response = json.loads(line)
        except Exception as exc:
            raise RuntimeError("invalid bridge response") from exc
        if not response.get("ok"):
            raise RuntimeError(str(response.get("error") or "bridge call failed"))
        return response.get("payload")

    scope["tool"] = tool
    return scope


_scope = make_globals()
send({"type": "ready"})

for _line in sys.stdin:
    try:
        message = json.loads(_line)
    except Exception:
        send({"type": "protocol_error", "error": "invalid json"})
        continue
    if message.get("type") == "reset":
        _scope = make_globals()
        send({"type": "reset", "id": message.get("id")})
        continue
    if message.get("type") != "run":
        send({"type": "protocol_error", "error": "unknown message"})
        continue

    out = CapWriter()
    err = CapWriter()
    old_out, old_err = sys.stdout, sys.stderr
    sys.stdout, sys.stderr = out, err
    raw_out = tempfile.TemporaryFile(mode="w+b")
    raw_err = tempfile.TemporaryFile(mode="w+b")
    saved_out = os.dup(1)
    saved_err = os.dup(2)
    os.dup2(raw_out.fileno(), 1)
    os.dup2(raw_err.fileno(), 2)
    status = "ok"
    error = None
    error_type = None
    try:
        exec(compile(message.get("code") or "", "<eval_kernel_cell>", "exec"), _scope)
    except BaseException as exc:
        status = "error"
        error_type = type(exc).__name__
        error = "".join(traceback.format_exception(type(exc), exc, exc.__traceback__, limit=8))
    finally:
        try:
            sys.stdout.flush()
            sys.stderr.flush()
        except Exception:
            pass
        os.dup2(saved_out, 1)
        os.dup2(saved_err, 2)
        os.close(saved_out)
        os.close(saved_err)
        sys.stdout, sys.stderr = old_out, old_err

    def raw_text(handle):
        handle.flush()
        handle.seek(0)
        data = handle.read(16001)
        truncated = len(data) > 16000
        handle.close()
        return data[:16000].decode("utf-8", errors="replace"), truncated

    stdout_raw, out_raw_truncated = raw_text(raw_out)
    stderr_raw, err_raw_truncated = raw_text(raw_err)
    stdout = out.getvalue() + stdout_raw
    stderr = err.getvalue() + stderr_raw

    send({
        "type": "result",
        "id": message.get("id"),
        "status": status,
        "stdout": stdout,
        "stderr": stderr,
        "error": error,
        "errorType": error_type,
        "truncated": bool(out.truncated or err.truncated or out_raw_truncated or err_raw_truncated),
    })
""";
}
