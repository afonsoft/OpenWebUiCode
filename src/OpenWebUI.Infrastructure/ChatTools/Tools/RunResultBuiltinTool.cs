using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Application.Interfaces;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// <c>builtin:run_result</c> — lê o status/resultado de uma run
/// (SPEC-20261010-async-delegate): companheira do
/// <c>delegate_task wait=false</c>, que devolve <c>childRunId</c> na hora
/// e deixa a colheita para depois. Owner-scoped: a leitura em si é
/// read-only; quando há contrato estruturado inválido, a retentativa
/// corretiva herda a autoridade da delegação original já aprovada.
/// Runs com <c>output_schema</c> aplicam o contrato estruturado na colheita
/// (SPEC-20261204), inclusive a única tentativa corretiva interna.
/// </summary>
public sealed class RunResultBuiltinTool(
    AppDbContext db, WorktreeService worktrees, IChatRunDispatcher dispatcher,
    RunEventWriter? events = null)
    : IBuiltinChatTool
{
    /// <summary>Cap de caracteres do conteúdo devolvido.</summary>
    private const int MaxResultChars = 6000;

    /// <inheritdoc />
    public string Name => "run_result";

    /// <inheritdoc />
    public string Description =>
        "Read a run's status and result — collect a delegated child run "
            + "(run_id from delegate_task wait=false).";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "run_id": {
              "type": "string",
              "description": "Run id to read (e.g. childRunId returned by delegate_task)."
            }
          },
          "required": ["run_id"]
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Read;
    /// <inheritdoc />
    public bool SafeInParallel => false;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var runId = args.TryGetProperty("run_id", out var el)
            && el.ValueKind == JsonValueKind.String
                ? el.GetString()
                : null;
        if (string.IsNullOrWhiteSpace(runId))
        {
            return new BuiltinToolResult("Parâmetro 'run_id' é obrigatório.");
        }

        var run = await LoadRunAsync(runId, context.UserId, ct);
        if (run is null)
        {
            return new BuiltinToolResult(
                $"Run '{runId}' não encontrada para este usuário.");
        }

        // SPEC-20261010-worktree-review: quando a run isolou um worktree,
        // o pai precisa saber que há mudanças a revisar
        // (builtin:worktree_diff) antes de mergear (builtin:worktree_merge).
        var worktree = worktrees.ResolveIsolated(context.UserId, run.Id);
        var hasChanges = worktree is not null
            && !string.IsNullOrWhiteSpace(
                await WorktreeService.DiffAsync(worktree, ct, stat: true));
        var reviewHint = hasChanges
            ? "\n\n[worktree isolado com mudanças pendentes — revise com "
                + "builtin_worktree_diff run_id=" + run.Id + " e mergeie com "
                + "builtin_worktree_merge]"
            : string.Empty;

        return StructuredOutput.ReadContract(run.MetaJson) is null
            ? LegacyResult(run, hasChanges, reviewHint)
            : await StructuredResultAsync(run, hasChanges, reviewHint, ct);
    }

    /// <summary>
    /// Carrega execução de forma assíncrona.
    /// </summary>
    private async Task<RunSnapshot?> LoadRunAsync(
        string runId, string userId, CancellationToken ct)
    {
        var run = await db.ChatRuns.AsNoTracking()
            .Where(r => r.Id == runId && r.UserId == userId)
            .Select(r => new
            {
                r.Id, r.ChatId, r.Status, r.PartialContent, r.Error, r.MetaJson,
            })
            .FirstOrDefaultAsync(ct);
        return run is null
            ? null
            : new RunSnapshot(run.Id, run.ChatId, run.Status,
                run.PartialContent, run.Error, run.MetaJson);
    }

    /// <summary>
    /// Cria o resultado de legacy.
    /// </summary>
    private static BuiltinToolResult LegacyResult(
        RunSnapshot run, bool hasChanges, string reviewHint)
    {
        var payload = new Dictionary<string, object?>
        {
            ["runId"] = run.Id,
            ["chatId"] = run.ChatId,
            ["status"] = run.Status,
            ["hasWorktreeChanges"] = hasChanges,
        };
        if (run.Status == ChatRunStatus.Completed)
        {
            AddOutputAccounting(payload, run.PartialContent ?? "(sem conteúdo)");
        }

        return run.Status switch
        {
            ChatRunStatus.Completed => new BuiltinToolResult(
                Truncate(run.PartialContent ?? "(sem conteúdo)", MaxResultChars)
                    + reviewHint,
                payload),
            ChatRunStatus.Failed or ChatRunStatus.Stopped => new BuiltinToolResult(
                $"Run terminou como '{run.Status}'"
                    + (run.Error is { } e ? $": {Truncate(e, 500)}" : string.Empty),
                payload),
            _ => new BuiltinToolResult(
                $"Run ainda '{run.Status}' — chame builtin_run_result novamente mais tarde.",
                payload),
        };
    }

    /// <summary>
    /// Cria o resultado de estruturado.
    /// </summary>
    private async Task<BuiltinToolResult> StructuredResultAsync(
        RunSnapshot initial, bool hasChanges, string reviewHint, CancellationToken ct)
    {
        var current = initial;
        string? firstInvalidOutput = null;
        string? firstValidationError = null;
        for (var hop = 0; hop < 4; hop++)
        {
            var contract = StructuredOutput.ReadContract(current.MetaJson);
            if (contract is null)
            {
                return LegacyResult(current, hasChanges, reviewHint);
            }
            if (ResultForNonCompleted(initial, current, hasChanges,
                    contract.RetryOf is null, contract.Mode) is { } early)
            {
                return early;
            }

            var validation = StructuredOutput.Validate(
                current.PartialContent, contract.SchemaJson);
            if (validation.IsValid)
            {
                var validPayload = Payload(initial, current, hasChanges,
                    validation.Output, "valid", null, contract.Mode);
                var canonicalJson = validation.CanonicalJson ?? "{}";
                AddOutputAccounting(validPayload, canonicalJson);
                return new BuiltinToolResult(
                    Truncate(canonicalJson, MaxResultChars)
                        + reviewHint,
                    validPayload);
            }

            firstInvalidOutput ??= current.PartialContent ?? string.Empty;
            firstValidationError ??= validation.Error;
            if (contract.Attempt == 0)
            {
                var retry = await StructuredOutput.GetOrCreateRetryAsync(
                    db, dispatcher, current.Id, validation.Error!, ct,
                    events);
                if (retry is not null)
                {
                    current = new RunSnapshot(
                        retry.Id, retry.ChatId, retry.Status,
                        retry.PartialContent, retry.Error, retry.MetaJson);
                    continue;
                }
            }

            return InvalidOutcome(initial, current, hasChanges, reviewHint,
                validation.Error!, firstInvalidOutput, contract.Mode);
        }

        var fallback = Payload(initial, current, hasChanges,
            null, "invalid", firstValidationError ?? "retry chain inválida", StructuredOutput.Permissive);
        return new BuiltinToolResult(
            $"Structured output validation failed: {firstValidationError}",
            fallback);
    }

    /// <summary>Resultado para run ainda não concluída: pendente/corrigindo
    /// quando em execução e indisponível quando terminou sem sucesso.
    /// Devolve null quando a run está Completed e segue para validação.</summary>
    private static BuiltinToolResult? ResultForNonCompleted(
        RunSnapshot initial, RunSnapshot current, bool hasChanges,
        bool isFirstAttempt, string mode)
    {
        if (current.Status is ChatRunStatus.Queued or ChatRunStatus.Running or ChatRunStatus.Paused)
        {
            var runningPayload = Payload(initial, current, hasChanges,
                null, isFirstAttempt ? "pending" : "correcting", null, mode);
            return new BuiltinToolResult(
                $"Run ainda '{current.Status}' — chame builtin_run_result novamente mais tarde.",
                runningPayload);
        }
        if (current.Status != ChatRunStatus.Completed)
        {
            var failedPayload = Payload(initial, current, hasChanges,
                null, "unavailable", current.Error, mode);
            return new BuiltinToolResult(
                $"Run terminou como '{current.Status}'"
                    + (current.Error is { } e ? $": {Truncate(e, 500)}" : string.Empty),
                failedPayload);
        }
        return null;
    }

    /// <summary>Resultado de output inválido: strict devolve só o erro de
    /// validação; permissive devolve o conteúdo truncado com aviso e
    /// contabilidade de cap.</summary>
    private static BuiltinToolResult InvalidOutcome(
        RunSnapshot initial, RunSnapshot current, bool hasChanges,
        string reviewHint, string validationError,
        string firstInvalidOutput, string mode)
    {
        var invalidPayload = Payload(initial, current, hasChanges,
            null, "invalid", validationError, mode);
        string invalidText;
        if (mode == StructuredOutput.Strict)
        {
            invalidText = $"Structured output validation failed: {validationError}";
        }
        else
        {
            AddOutputAccounting(invalidPayload, firstInvalidOutput);
            invalidText = $"{Truncate(firstInvalidOutput, MaxResultChars)}\n\n"
                + $"⚠️ structured output validation failed: {validationError}";
        }

        return new BuiltinToolResult(invalidText + reviewHint, invalidPayload);
    }

    /// <summary>
    /// Retorna o payload estruturado da colheita.
    /// </summary>
    private static Dictionary<string, object?> Payload(
        RunSnapshot original, RunSnapshot outputRun, bool hasChanges,
        object? structuredOutput, string validationStatus,
        string? validationError, string schemaMode) => new()
        {
            ["runId"] = original.Id,
            ["chatId"] = original.ChatId,
            ["status"] = outputRun.Status,
            ["outputRunId"] = outputRun.Id,
            ["hasWorktreeChanges"] = hasChanges,
            ["structured_output"] = structuredOutput,
            ["validation_status"] = validationStatus,
            ["validation_error"] = validationError,
            ["schema_mode"] = schemaMode,
        };

    /// <summary>
    /// Registra contabilidade do cap interno sem copiar o conteúdo.
    /// </summary>
    private static void AddOutputAccounting(
        IDictionary<string, object?> payload, string output)
    {
        var truncated = output.Length > MaxResultChars;
        payload["truncated"] = truncated;
        if (truncated)
        {
            payload["originalOutputChars"] = output.Length;
        }

        payload["partialResult"] = true;
    }

    private sealed record RunSnapshot(
        string Id, string ChatId, string Status,
        string? PartialContent, string? Error, string? MetaJson);

    /// <summary>
    /// Reduz o conteúdo ao limite configurado, preservando o trecho mais relevante.
    /// </summary>
    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";
}
