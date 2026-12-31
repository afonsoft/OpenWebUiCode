using System.Text.Json;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// <c>builtin:agent_validate</c> — valida o projeto do workdir
/// (SPEC-20261121-dev-pipeline RF-002): detecta o stack e roda a suíte de
/// testes canônica (<c>dotnet test</c>, <c>npm test</c>, <c>pytest</c>,
/// <c>go test</c>, <c>cargo test</c>) ou o <c>command</c> explícito, e
/// devolve evidência estruturada (exit code + git status) — a mesma
/// evidência que o gate de entrega e o orquestrador procuram na run.
/// Comando customizado passa pelo <see cref="CommandRiskClassifier"/>;
/// os detectados são constantes internas. Mutável → gate de aprovação.
/// </summary>
public sealed class AgentValidateBuiltinTool : IBuiltinChatTool
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(300);

    /// <inheritdoc />
    public string Name => "agent_validate";

    /// <inheritdoc />
    public string Description =>
        "Validate the project — auto-detects the stack and runs its test "
            + "suite (dotnet test / npm test / pytest / go test / cargo test) "
            + "plus git status. Run it before committing: the returned "
            + "exit code and uncommitted count are the delivery evidence.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "command": {
              "type": "string",
              "description": "Optional validation command override (default: auto-detected suite for the workspace stack)."
            },
            "timeout_seconds": {
              "type": "integer",
              "description": "Timeout (default 300, max 600).",
              "default": 300
            }
          }
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Exec;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct) =>
        ExecuteValidationAsync(args, context, ct, allowCustomCommand: true);


    /// <summary>Resolve o comando de validação: customizado é recusado
    /// na façade restrita e passa pelo classifier de risco; ausente cai
    /// na suíte auto-detectada do workspace — sem stack reconhecido é
    /// erro orientativo. Devolve o erro pronto ou o comando resolvido.</summary>
    private static (string? Command, bool Detected, BuiltinToolResult? Error)
        ResolveCommand(
            JsonElement args, BuiltinToolContext context, bool allowCustomCommand)
    {
        var command = args.TryGetProperty("command", out var c)
            && c.ValueKind == JsonValueKind.String
                ? c.GetString()?.Trim()
                : null;
        if (command is not null && !allowCustomCommand)
        {
            return (null, false, new BuiltinToolResult(
                "delivery_validate não aceita comando customizado — use apenas "
                    + "a suíte auto-detectada do workspace.",
                new { validated = false, refused = true },
                Refused: true,
                RefuseReason: "custom validation command unavailable",
                ErrorCode: "custom_validation_command_denied"));
        }
        var detected = command is null;
        command ??= ProjectValidation.Detect(context.WorkspacePath);
        if (string.IsNullOrWhiteSpace(command))
        {
            var suffix = allowCustomCommand
                ? "Passe o comando de validação explicitamente em 'command'."
                : "Não há suíte auto-detectada disponível para validar.";
            return (null, detected, new BuiltinToolResult(
                "Nenhum stack reconhecido no workdir (sem *.sln*/*.csproj, "
                    + "package.json, pytest/pyproject, go.mod ou Cargo.toml). "
                    + suffix,
                new { validated = false, detected = false }));
        }

        // Comando customizado segue a mesma política do shell_exec — os
        // detectados são constantes internas e dispensam o classifier.
        if (!detected)
        {
            var assessment = CommandRiskClassifier.Classify(
                command, context.WorkspacePath);
            if (!assessment.Allowed)
            {
                return (null, false, new BuiltinToolResult(
                    $"Comando negado: {assessment.Reason}",
                    new { validated = false, refused = true },
                    Refused: true, RefuseReason: assessment.Reason,
                    ErrorCode: "shell_command_denied"));
            }
        }
        return (command, detected, null);
    }

    /// <summary>
    /// Núcleo compartilhado com a façade restrita de entrega. Quando
    /// <paramref name="allowCustomCommand"/> é falso, qualquer propriedade
    /// <c>command</c> falha fechada antes de chegar ao runner — o schema
    /// restrito não é a única barreira contra prompt injection.
    /// </summary>
    internal static async Task<BuiltinToolResult> ExecuteValidationAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct,
        bool allowCustomCommand)
    {
        var (command, _, resolutionError) =
            ResolveCommand(args, context, allowCustomCommand);
        if (resolutionError is not null)
        {
            return resolutionError;
        }

        var timeout = DefaultTimeout;
        if (args.TryGetProperty("timeout_seconds", out var t)
            && t.TryGetInt32(out var secs))
        {
            timeout = TimeSpan.FromSeconds(
                Math.Clamp(secs, 1, (int)ProjectValidation.MaxTimeout.TotalSeconds));
        }

        var result = await ProjectValidation.RunAsync(
            context.WorkspacePath, command!, timeout, ct);
        var outcome = result.Outcome;
        var gitLine = result.GitPorcelain is null
            ? "git: workdir não é repositório git"
            : $"git: {(result.Uncommitted == 0 ? "tree limpa" : $"{result.Uncommitted} arquivo(s) não commitado(s)")}";
        var status = outcome.TimedOut
            ? $"timeout após {(int)timeout.TotalSeconds}s"
            : $"exit {outcome.ExitCode}";
        var text = $"[validate] {command} → {status} ({(result.Passed ? "passed" : "FAILED")})"
            + $"\n{gitLine}\n{outcome.Output}";
        if (outcome.Truncated)
        {
            text += "\n[saída truncada em 16KB]";
        }

        return new BuiltinToolResult(text, new
        {
            validated = result.Passed,
            command,
            exitCode = outcome.ExitCode,
            timedOut = outcome.TimedOut,
            gitClean = result.GitPorcelain is not null && result.Uncommitted == 0,
            uncommitted = result.Uncommitted,
        });
    }
}
