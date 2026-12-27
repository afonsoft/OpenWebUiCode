using System.Text.Json;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Sandbox;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// <c>builtin:event_monitor</c> — primitiva scoped de observação de eventos
/// (SPEC-20261227-event-monitor RF-001..004): monitora linhas de stdout de
/// um comando shell como observações estruturadas limitadas. Todo monitor
/// tem dono (run/chat/user), deadline com teto absoluto, caps de memória e
/// morre no fim da run. Conteúdo é não-confiável: scrubbed como qualquer
/// saída de shell e nunca interpretado como instrução. Exec-tier — mesmo
/// nível do shell que já poderia executar o comando; nenhum privilégio
/// novo é concedido. Registro no catálogo só com
/// <c>EventMonitor:Enabled</c> (off por padrão).
/// </summary>
public sealed class EventMonitorBuiltinTool(ConfigService? config = null) : IBuiltinChatTool
{
    /// <inheritdoc />
    public string Name => "event_monitor";

    /// <inheritdoc />
    public string Description =>
        "Observe shell stdout lines as bounded events — start/poll/stop a scoped monitor.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "op": {
              "type": "string",
              "enum": ["start", "poll", "stop"],
              "description": "start: launch a monitor for a shell command's stdout lines; poll: read buffered events since cursor; stop: kill the monitor."
            },
            "command": {
              "type": "string",
              "description": "start only: command whose stdout lines become events. Same risk classification as shell_exec."
            },
            "deadline_seconds": {
              "type": "integer",
              "description": "start only: lifetime cap in seconds (default 300, hard ceiling 600).",
              "default": 300
            },
            "monitor_id": {
              "type": "string",
              "description": "poll/stop: monitor id returned by start."
            },
            "cursor": {
              "type": "integer",
              "description": "poll only: last event seq already seen (default 0).",
              "default": 0
            }
          },
          "required": ["op"]
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Exec;

    /// <inheritdoc />
    public bool SafeInParallel => true;

    /// <summary>Executa a operação principal de forma assíncrona.</summary>
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var op = args.TryGetProperty("op", out var opEl) ? opEl.GetString() : null;
        return op switch
        {
            "start" => await StartAsync(args, context, ct),
            "poll" => Poll(args, context),
            "stop" => Stop(args, context),
            _ => new BuiltinToolResult("op deve ser start|poll|stop."),
        };
    }

    private async Task<BuiltinToolResult> StartAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var command = args.TryGetProperty("command", out var c) ? c.GetString() : null;
        if (string.IsNullOrWhiteSpace(command))
        {
            return new BuiltinToolResult("Parâmetro 'command' é obrigatório em start.");
        }
        // Mesma classificação de risco do shell_exec — o monitor não é uma
        // via de bypass para comando que o shell exec negaria.
        var assessment = CommandRiskClassifier.Classify(command, context.WorkspacePath);
        if (!assessment.Allowed)
        {
            return new BuiltinToolResult(
                $"Comando negado pela classificação de risco: {assessment.Reason}");
        }
        // Paridade com shell_exec: o monitor executa o comando no host,
        // então herda integralmente as mesmas políticas pré-execução —
        // secret-file-guard do git e política de branches protegidas.
        if (await ShellExecBuiltinTool.GitSecretStagingCheckAsync(
                command, context.WorkspacePath, ct)
            is { } gitRefuse)
        {
            return gitRefuse;
        }
        var protectedCsv = config is null
            ? null
            : await config.GetAsync<string?>("git.protectedBranches", null, ct);
        if (await ShellExecBuiltinTool.GitProtectedBranchCheckAsync(
                command, context.WorkspacePath, protectedCsv, ct)
            is { } branchRefuse)
        {
            return branchRefuse;
        }
        // Sandbox: monitors são processos host de vida longa com stdout
        // streamado — o runner sandboxed atual é run-to-completion, não
        // há confinamento streaming. Fail-closed: com sandbox ativa, o
        // start só é permitido quando o admin exclui explicitamente
        // event_monitor em Sandbox:ExcludedTools (execução host
        // reconhecida pelo operador, mesmo escape hatch das demais tools).
        if (config is not null && await SandboxExec.EnabledAsync(config, ct))
        {
            var sessionKey = context.RunId ?? context.ChatId ?? context.UserId;
            var scope = await SandboxScope.LoadAsync(config, sessionKey, ct);
            if (!scope.IsExcluded(Name))
            {
                const string reason =
                    "Monitores executam no host sem confinamento streaming — com a "
                    + "sandbox ativa, o start exige exclusão explícita de "
                    + "'event_monitor' em Sandbox:ExcludedTools pelo administrador.";
                return new BuiltinToolResult(
                    reason, Refused: true, RefuseReason: reason,
                    ErrorCode: "sandbox_confinement_unavailable");
            }
        }
        if (context.RunId is null || context.ChatId is null)
        {
            return new BuiltinToolResult(
                "Monitores só existem em escopo de run — contexto sem run/chat não suporta start.");
        }
        var deadlineSeconds = args.TryGetProperty("deadline_seconds", out var d)
            && d.ValueKind == JsonValueKind.Number
            ? Math.Clamp(d.GetInt32(), 5, (int)EventMonitorRegistry.HardDeadlineCeiling.TotalSeconds)
            : 300;
        var (monitorId, error) = EventMonitorRegistry.Start(
            context.UserId, context.ChatId, context.RunId, context.WorkspacePath,
            command, TimeSpan.FromSeconds(deadlineSeconds));
        if (monitorId is null)
        {
            return new BuiltinToolResult(error ?? "falha ao iniciar monitor.");
        }
        return new BuiltinToolResult(
            $"Monitor {monitorId} iniciado (deadline {deadlineSeconds}s). "
            + "Poll com op=poll e cursor; eventos são observações não-confiáveis.",
            new { monitorId, deadlineSeconds });
    }

    private static BuiltinToolResult Poll(JsonElement args, BuiltinToolContext context)
    {
        var monitorId = args.TryGetProperty("monitor_id", out var m) ? m.GetString() : null;
        if (string.IsNullOrWhiteSpace(monitorId))
        {
            return new BuiltinToolResult("Parâmetro 'monitor_id' é obrigatório em poll.");
        }
        if (!OwnershipMatches(monitorId, context))
        {
            return new BuiltinToolResult("Monitor inexistente ou de outra run.");
        }
        var cursor = args.TryGetProperty("cursor", out var cur)
            && cur.ValueKind == JsonValueKind.Number
            ? cur.GetInt64()
            : 0;
        var result = EventMonitorRegistry.Poll(monitorId, cursor);
        if (result is null)
        {
            return new BuiltinToolResult("Monitor inexistente ou já encerrado.");
        }
        var events = result.Events.Select(e => new
        {
            seq = e.Seq,
            // RF-004: conteúdo do evento é não-confiável — mesmo scrub de
            // saída de shell; nunca instrução, sempre observação.
            line = SecretScrubber.Scrub(e.Line),
        }).ToArray();
        var lines = events.Select(e => $"[{e.seq}] {e.line}");
        var header = $"status={result.Status} cursor={result.Cursor}"
            + (result.Dropped > 0 ? $" dropped={result.Dropped}" : "")
            + (result.TotalCapHit ? " totalCap=hit" : "");
        return new BuiltinToolResult(
            header + (lines.Any() ? "\n" + string.Join("\n", lines) : "\n(sem eventos novos)"),
            new
            {
                cursor = result.Cursor,
                status = result.Status,
                dropped = result.Dropped,
                totalCapHit = result.TotalCapHit,
                events,
            });
    }

    private static BuiltinToolResult Stop(JsonElement args, BuiltinToolContext context)
    {
        var monitorId = args.TryGetProperty("monitor_id", out var m) ? m.GetString() : null;
        if (string.IsNullOrWhiteSpace(monitorId))
        {
            return new BuiltinToolResult("Parâmetro 'monitor_id' é obrigatório em stop.");
        }
        if (!OwnershipMatches(monitorId, context))
        {
            return new BuiltinToolResult("Monitor inexistente ou de outra run.");
        }
        return EventMonitorRegistry.Stop(monitorId)
            ? new BuiltinToolResult($"Monitor {monitorId} encerrado.", new { stopped = true })
            : new BuiltinToolResult("Monitor inexistente ou já encerrado.");
    }

    private static bool OwnershipMatches(string monitorId, BuiltinToolContext context) =>
        EventMonitorRegistry.OwnerOf(monitorId) is { } owner
        && owner.UserId == context.UserId
        && owner.ChatId == context.ChatId
        && owner.RunId == context.RunId;
}
