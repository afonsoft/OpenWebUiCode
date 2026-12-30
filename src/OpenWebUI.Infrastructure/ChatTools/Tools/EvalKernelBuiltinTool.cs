using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Sandbox;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// <c>builtin:eval_kernel</c> — kernel Python persistente por run/chat/workdir
/// (SPEC-20261205-persistent-eval-kernel). Mantém variáveis/imports entre
/// células, suporta reset/status e expõe bridge controlada
/// <c>tool(name,args)</c> somente para tools read-only da allowlist. Tier Exec:
/// passa pelo mesmo gate de aprovação das demais execuções arbitrárias.
/// </summary>
public sealed class EvalKernelBuiltinTool(
    EvalKernelService kernels,
    IServiceProvider? services = null,
    AgentSecretsEnvService? agentEnv = null,
    ConfigService? config = null) : IBuiltinChatTool
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxTimeout = TimeSpan.FromSeconds(300);
    private static readonly HashSet<string> BridgeAllowlist = new(StringComparer.Ordinal)
    {
        "file_read", "file_list", "file_glob", "code_search", "lsp_diagnostics",
    };

    /// <inheritdoc />
    public string Name => "eval_kernel";

    /// <inheritdoc />
    public string Description =>
        "Run Python in a persistent kernel — state survives between cells; tool(name,args) can call approved read-only agent tools.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "action": { "type": "string", "enum": ["run", "reset", "status"], "default": "run" },
            "code": { "type": "string", "description": "Python source for action=run." },
            "timeout_seconds": { "type": "integer", "description": "Cell timeout (max 300).", "default": 60 }
          },
          "required": ["action"]
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Exec;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var action = args.TryGetProperty("action", out var a) && a.ValueKind is JsonValueKind.String
            ? a.GetString() ?? "run" : "run";
        switch (action)
        {
            case "run":
                return await RunCellAsync(args, context, ct);
            case "reset":
                var removed = await kernels.ResetAsync(context, ct);
                return new BuiltinToolResult(
                    removed ? "eval kernel reset — estado anterior descartado." : "eval kernel reset — nenhum kernel existia.",
                    new { reset = true, existed = removed });
            case "status":
                var status = await kernels.StatusAsync(context, ct);
                return new BuiltinToolResult(
                    status.Exists
                        ? $"eval kernel {status.KernelId}: {(status.Alive ? "alive" : "dead")}, {status.Cells} cells."
                        : "eval kernel inexistente — action=run cria sob demanda.",
                    new
                    {
                        kernelId = status.KernelId,
                        exists = status.Exists,
                        alive = status.Alive,
                        cells = status.Cells,
                        idleSeconds = status.IdleSeconds,
                    });
            default:
                return new BuiltinToolResult($"action '{action}' inválida — use run, reset ou status.");
        }
    }

    /// <summary>Executa a célula Python com timeout clampado, env de segredos
    /// do escopo eval e, quando o sandbox está habilitado, launch options com
    /// o scope da sessão.</summary>
    private async Task<BuiltinToolResult> RunCellAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var code = args.TryGetProperty("code", out var c) && c.ValueKind is JsonValueKind.String
            ? c.GetString() : null;
        if (string.IsNullOrWhiteSpace(code))
        {
            return new BuiltinToolResult("Parâmetro 'code' é obrigatório para action=run.");
        }
        var timeout = DefaultTimeout;
        if (args.TryGetProperty("timeout_seconds", out var t) && t.TryGetInt32(out var secs))
        {
            timeout = TimeSpan.FromSeconds(Math.Clamp(secs, 1, (int)MaxTimeout.TotalSeconds));
        }
        var env = agentEnv is null
            ? AgentEnv.Empty
            : await agentEnv.BuildAsync(context.UserId, UserSecretsService.EvalScope, ct);
        EvalKernelLaunchOptions? launch = null;
        if (config is not null && await SandboxExec.EnabledAsync(config, ct))
        {
            var sessionKey = context.RunId ?? context.ChatId ?? context.UserId;
            launch = new EvalKernelLaunchOptions(
                sessionKey, await SandboxScope.LoadAsync(config, sessionKey, ct));
        }
        var outcome = await kernels.RunAsync(
            context, code, timeout, env.Vars, env.SecretsToScrub,
            (name, bridgeArgs, bridgeCt) => BridgeAsync(
                name, bridgeArgs, context, bridgeCt), ct, launch);
        return RunResult(outcome);
    }

    /// <summary>
    /// Conecta a operação de forma assíncrona.
    /// </summary>
    private async Task<EvalKernelBridgeResult> BridgeAsync(
        string name, string argumentsJson, BuiltinToolContext context, CancellationToken ct)
    {
        if (!BridgeAllowlist.Contains(name) || services is null)
        {
            return new EvalKernelBridgeResult(false, Refused: true,
                Error: $"bridge_tool_denied: '{name}' não está na allowlist read-only do eval kernel");
        }
        var registry = services.GetService<BuiltinToolRegistry>();
        if (registry is null)
        {
            return new EvalKernelBridgeResult(false, Error: "bridge unavailable: builtin registry não resolvido");
        }
        if (registry.TierOfName(name) is null)
        {
            return new EvalKernelBridgeResult(false,
                Error: $"bridge unavailable: tool '{name}' não registrada");
        }
        var tool = new Tool
        {
            Id = $"builtin:{name}",
            Name = $"builtin/{name}",
            Url = $"{BuiltinToolRegistry.UrlPrefix}{name}",
            RequiresApproval = false,
            Enabled = true,
        };
        var outcome = await registry.ExecuteAsync(tool, argumentsJson, context, ct);
        if (outcome is null)
        {
            return new EvalKernelBridgeResult(false, Error: $"bridge unavailable: tool '{name}' não registrada");
        }
        if (outcome.Refused)
        {
            return new EvalKernelBridgeResult(false, outcome.Text, outcome.Result, true,
                outcome.RefuseReason ?? outcome.Text);
        }
        return new EvalKernelBridgeResult(true, outcome.Text, outcome.Result, false);
    }

    /// <summary>
    /// Executa a operação de resultado.
    /// </summary>
    private static BuiltinToolResult RunResult(EvalKernelRunResult outcome)
    {
        var header = outcome.TimedOut
            ? "[eval_kernel — timeout]"
            : $"[eval_kernel — {outcome.Status}]";
        var text = header;
        if (outcome.Stdout.Length > 0)
        {
            text += "\nstdout:\n" + outcome.Stdout;
        }
        if (outcome.Stderr.Length > 0)
        {
            text += "\nstderr:\n" + outcome.Stderr;
        }
        if (outcome.Error is { Length: > 0 })
        {
            text += "\nerror:\n" + outcome.Error;
        }
        if (outcome.Truncated)
        {
            text += "\n[saída truncada pelo kernel]";
        }
        return new BuiltinToolResult(text, new
        {
            kernelId = outcome.KernelId,
            status = outcome.Status,
            stdout = outcome.Stdout,
            stderr = outcome.Stderr,
            error = outcome.Error,
            errorType = outcome.ErrorType,
            timedOut = outcome.TimedOut,
            truncated = outcome.Truncated,
            bridgeCalls = outcome.BridgeCalls,
            bridge = outcome.Bridge,
            durationMs = outcome.DurationMs,
        });
    }
}
