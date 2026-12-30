using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenWebUI.Infrastructure.Sandbox;

namespace OpenWebUI.Infrastructure.ChatTools;

/// <summary>
/// Executor de hooks <c>command</c> (SPEC-20261031-lifecycle-hooks
/// RF-001): o payload do evento vai no stdin (JSON), a decisão vem no
/// stdout/exit code — <c>0</c> = aplica decisão do JSON, <c>2</c> =
/// block com stderr como reason, demais códigos/JSON inválido/timeout =
/// erro não-bloqueante. Ambiente mínimo <c>OPENWEBUI_*</c>, sem secrets;
/// cwd = workspace da run.
/// </summary>
public sealed partial class CommandHookRunner(ILogger<CommandHookRunner>? log = null)
{
    /// <summary>Shell usado para o comando (testável).</summary>
    /// <summary>Seam de teste para o shell do comando.</summary>
    internal static Func<string, string, string, ProcessStartInfo> ShellOf { get; set; } =
        (cmd, cwd, args) =>
        {
            var psi = new ProcessStartInfo("/bin/sh")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = cwd,
            };

            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(cmd);
            return psi;
        };

    /// <summary>Seam de teste para localizar o binário bwrap.</summary>
    internal static Func<string?> BwrapResolver { get; set; } =
        BwrapBuilder.FindBwrap;

    /// <summary>Resultado bruto de um processo de hook.</summary>
    public sealed record RawResult(
        int ExitCode, string Stdout, string Stderr, bool TimedOut,
        bool UsedSandbox = false, string? SandboxMode = null,
        bool StartFailed = false);

    /// <summary>
    /// Executa o hook: stdin = payload JSON; devolve o
    /// <see cref="HookOutcome"/> do processo (nunca lança — falha é
    /// não-bloqueante).
    /// </summary>
    public async Task<HookOutcome> RunAsync(
        HookDefinition hook, JsonElement payload, string cwd,
        string? sessionId, string? promptId, CancellationToken ct,
        SandboxScope? sandboxScope = null)
    {
        var raw = await ExecAsync(hook, payload, cwd, sessionId, promptId, ct,
            sandboxScope);
        if (raw.TimedOut)
        {
            if (log is not null)
            {
                LogHookTimeout(log, hook.Source, hook.TimeoutSeconds);
            }
            return HookOutcome.ApproveNone with
            {
                Sandboxed = raw.UsedSandbox,
                SandboxMode = raw.SandboxMode,
            };
        }
        if (raw.ExitCode == 2)
        {
            return new HookOutcome(HookDecision.Block,
                string.IsNullOrWhiteSpace(raw.Stderr) ? "blocked by hook" : raw.Stderr.Trim(),
                hook.Source, null, [], raw.UsedSandbox, raw.SandboxMode);
        }
        if (raw.ExitCode != 0)
        {
            log?.LogWarning("Hook {Source} exit {Code}: {Err} — não-bloqueante.",
                hook.Source, raw.ExitCode, raw.Stderr.Trim());
            return HookOutcome.ApproveNone with
            {
                Sandboxed = raw.UsedSandbox,
                SandboxMode = raw.SandboxMode,
            };
        }
        return ParseStdout(raw.Stdout, hook, log) with
        {
            Sandboxed = raw.UsedSandbox,
            SandboxMode = raw.SandboxMode,
        };
    }

        [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Hook {Source} fechou stdin antes do write.")]
    private static partial void LogHookStdinClosed(
        ILogger logger, Exception exception, string source);

[LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Hook {Source} timeout após {TimeoutSeconds}s — ignorado.")]
    private static partial void LogHookTimeout(
        ILogger logger, string source, int timeoutSeconds);

    /// <summary>Roda o processo coletando stdout/stderr com timeout.</summary>
    public async Task<RawResult> ExecAsync(
        HookDefinition hook, JsonElement payload, string cwd,
        string? sessionId, string? promptId, CancellationToken ct,
        SandboxScope? sandboxScope = null)
    {
        var env = HookEnvironment(cwd, sessionId, promptId);
        if (sandboxScope is not null && BwrapResolver() is { } bwrap)
        {
            SandboxProxyServer? proxy = null;
            RawResult sandboxed;
            try
            {
                int? proxyPort = null;
                var effectiveScope = sandboxScope;
                if (sandboxScope.NetworkEnabled)
                {
                    try
                    {
                        proxy = SandboxProxyServer.Start(sandboxScope.AllowedDomains);
                        proxyPort = proxy.Port;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Igual ao sandbox das tools: proxy indisponível não
                        // vira rede livre; cai para --unshare-net.
                        log?.LogWarning(ex,
                            "Hook {Source}: proxy do sandbox indisponível — rede desligada.",
                            hook.Source);
                        effectiveScope = sandboxScope with { NetworkEnabled = false };
                    }
                }
                var sandboxPsi = BwrapBuilder.Build(bwrap, hook.Command, cwd,
                    effectiveScope, proxyPort, env, clearEnvironment: true);
                // O launcher também não herda a env do servidor; as variáveis
                // mínimas entram dentro do namespace via --setenv.
                sandboxPsi.Environment.Clear();
                sandboxed = await ExecProcessAsync(sandboxPsi, hook, payload,
                    ct, usedSandbox: true, sandboxMode: "sandboxed");
            }
            finally
            {
                if (proxy is not null)
                {
                    await proxy.DisposeAsync();
                }
            }
            if (!sandboxed.StartFailed)
            {
                return sandboxed;
            }

            log?.LogWarning(
                "Hook {Source}: bwrap falhou ao iniciar ({Error}) — fallback sem confinamento.",
                hook.Source, sandboxed.Stderr);
            var fallbackPsi = DirectStartInfo(hook, cwd, env);
            return await ExecProcessAsync(fallbackPsi, hook, payload,
                ct, usedSandbox: false, sandboxMode: "spawn-fallback");
        }

        if (sandboxScope is not null)
        {
            log?.LogWarning(
                "Hook {Source}: bwrap indisponível — executando sem confinamento.",
                hook.Source);
        }
        var psi = DirectStartInfo(hook, cwd, env);
        return await ExecProcessAsync(psi, hook, payload, ct,
            usedSandbox: false, sandboxMode: sandboxScope is null ? null : "degraded");
    }

    /// <summary>Shell direto com a env mínima do hook.</summary>
    private static ProcessStartInfo DirectStartInfo(
        HookDefinition hook, string cwd, IReadOnlyDictionary<string, string> env)
    {
        var psi = ShellOf(hook.Command, cwd, hook.Command);
        // SPEC-20261217-agent-boundary-hardening RF-001: hooks não herdam
        // a env do servidor. O PATH é fixo porque até variáveis aparentemente
        // operacionais podem carregar configuração controlada pelo repositório
        // ou valores sensíveis em instalações self-hosted.
        psi.Environment.Clear();
        foreach (var (key, value) in env)
        {
            psi.Environment[key] = value;
        }
        return psi;
    }

    /// <summary>Executa um psi já montado preservando stdout/stderr separados.</summary>
    private async Task<RawResult> ExecProcessAsync(
        ProcessStartInfo psi, HookDefinition hook, JsonElement payload,
        CancellationToken ct, bool usedSandbox, string? sandboxMode)
    {
        Process? proc;
        try
        {
            proc = Process.Start(psi);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new RawResult(-1, "", ex.Message, TimedOut: false,
                usedSandbox, sandboxMode, StartFailed: true);
        }
        if (proc is null)
        {
            return new RawResult(-1, "", "processo não iniciou", TimedOut: false,
                usedSandbox, sandboxMode, StartFailed: true);
        }

        try
        {
            using (proc)
            {
                try
                {
                    await proc.StandardInput.WriteAsync(payload.GetRawText());
                    proc.StandardInput.Close();
                }
                catch (IOException ex)
                {
                    // Comando que não lê stdin pode sair antes do write —
                    // broken pipe não é falha do hook.
                    if (log is not null)
                    {
                        LogHookStdinClosed(log, ex, hook.Source);
                    }
                }
                var stdout = proc.StandardOutput.ReadToEndAsync(ct);
                var stderr = proc.StandardError.ReadToEndAsync(ct);
                using var timeout = new CancellationTokenSource(
                    TimeSpan.FromSeconds(hook.TimeoutSeconds));
                using var linked = CancellationTokenSource
                    .CreateLinkedTokenSource(ct, timeout.Token);
                try
                {
                    await proc.WaitForExitAsync(linked.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    try { proc.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) { /* processo já encerrou */ }
                    return new RawResult(-1, "", "timeout", TimedOut: true,
                        usedSandbox, sandboxMode);
                }
                return new RawResult(
                    proc.ExitCode, await stdout, await stderr, TimedOut: false,
                    usedSandbox, sandboxMode);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.LogWarning(ex, "Hook {Source} falhou durante a execução.", hook.Source);
            return new RawResult(-1, "", ex.Message, TimedOut: false,
                usedSandbox, sandboxMode);
        }
    }

    /// <summary>Ambiente mínimo do hook, dentro ou fora do sandbox.</summary>
    private static Dictionary<string, string> HookEnvironment(
        string cwd, string? sessionId, string? promptId)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PATH"] = "/usr/local/bin:/usr/bin:/bin",
            ["OPENWEBUI_PROJECT_DIR"] = cwd,
        };
        if (sessionId is not null)
        {
            env["OPENWEBUI_SESSION_ID"] = sessionId;
        }
        if (promptId is not null)
        {
            env["OPENWEBUI_PROMPT_ID"] = promptId;
        }
        return env;
    }

    /// <summary>Interpreta o stdout JSON do hook (exit 0).</summary>
    internal static HookOutcome ParseStdout(
        string stdout, HookDefinition hook, ILogger? log)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return HookOutcome.ApproveNone;
        }
        try
        {
            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            var decision = Str(root, "decision")?.ToLowerInvariant();
            var specific = root.TryGetProperty("hookSpecificOutput", out var hso)
                && hso.ValueKind == JsonValueKind.Object
                    ? hso
                    : (JsonElement?)null;
            var updated = specific is { } s
                && s.TryGetProperty("updatedInput", out var u)
                && u.ValueKind == JsonValueKind.Object
                    ? u.GetRawText()
                    : null;
            var contexts = new List<string>();
            if (specific is { } sp
                && sp.TryGetProperty("additionalContext", out var ac)
                && ac.ValueKind == JsonValueKind.String
                && ac.GetString() is { Length: > 0 } ctx)
            {
                contexts.Add(ctx);
            }
            var reason = Str(root, "reason");
            return decision switch
            {
                "block" => new HookOutcome(HookDecision.Block,
                    reason, hook.Source, updated, contexts),
                "ask" => new HookOutcome(HookDecision.Ask,
                    reason, hook.Source, updated, contexts),
                _ => new HookOutcome(HookDecision.Approve,
                    reason, null, updated, contexts),
            };
        }
        catch (JsonException ex)
        {
            log?.LogWarning(ex, "Hook {Source}: stdout não-JSON — não-bloqueante.",
                hook.Source);
            return HookOutcome.ApproveNone;
        }
    }

    /// <summary>
    /// Converte o valor para texto.
    /// </summary>
    private static string? Str(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}
