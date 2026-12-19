using System.Text.Json;

using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// <c>builtin think</c> — espaço de raciocínio privado do agente
/// (SPEC-20261128-think-goal-tools, inspiração Devin/opencode): o modelo
/// escreve um pensamento que volta como tool result — fica no histórico
/// e no feed de atividade, externalizando a linha de análise sem sair do
/// transcript. Não muta nada; nunca exige aprovação.
/// </summary>
public sealed class ThinkBuiltinTool : IBuiltinChatTool
{
    /// <summary>Cap do pensamento (evita dumps inteiros no histórico).</summary>
    private const int MaxThoughtChars = 2000;

    /// <inheritdoc />
    public string Name => "think";

    /// <inheritdoc />
    public string Description =>
        "Record a private reasoning note before acting — use it to analyze "
            + "the request, weigh options, or sanity-check a plan before "
            + "touching anything. The note stays in the run's history.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "thought": {
              "type": "string",
              "description": "The reasoning note to record."
            }
          },
          "required": ["thought"]
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Read;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var thought = args.TryGetProperty("thought", out var t)
            ? t.GetString()?.Trim()
            : null;
        if (string.IsNullOrEmpty(thought))
        {
            return Task.FromResult(new BuiltinToolResult(
                "Parâmetro 'thought' é obrigatório."));
        }
        if (thought.Length > MaxThoughtChars)
        {
            thought = thought[..MaxThoughtChars] + "…";
        }
        return Task.FromResult(new BuiltinToolResult(
            $"Nota registrada ({thought.Length} chars).",
            new { thought }));
    }
}

/// <summary>
/// <c>builtin goal</c> — objetivo executável da run
/// (SPEC-20261219-goal-executable): <c>set</c> grava uma condição ativa,
/// <c>complete</c> exige evidência concreta e <c>status</c> apenas lê.
/// O executor usa esse estado para interceptar paradas precoces com
/// limite e auditoria durável. O formato legado <c>{goal}</c> continua
/// equivalente a <c>action=set</c>.
/// </summary>
public sealed class GoalBuiltinTool(
    ConfigService config, RunEventWriter events) : IBuiltinChatTool
{
    /// <summary>Cap do objetivo.</summary>
    private const int MaxGoalChars = 300;

    /// <summary>Cap da evidência de conclusão.</summary>
    private const int MaxEvidenceChars = 1000;

    /// <summary>Teto absoluto de continuações por objetivo.</summary>
    private const int MaxContinuationCeiling = 5;

    /// <summary>Default de continuações quando o modelo não informa.</summary>
    private const int DefaultMaxContinuations = 3;

    /// <inheritdoc />
    public string Name => "goal";

    /// <inheritdoc />
    public string Description =>
        "Declare and manage the run's executable objective. Use action=set "
            + "with a concrete goal before long work; the run may continue "
            + "past early stop attempts until the limited continuation "
            + "budget is exhausted. Use action=complete with concrete "
            + "evidence when the objective is satisfied, or action=status "
            + "to inspect it.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "action": {
              "type": "string",
              "enum": ["set", "complete", "status"],
              "description": "Operation; omitted defaults to set for the legacy {goal} form.",
              "default": "set"
            },
            "goal": {
              "type": "string",
              "description": "Current objective, one concrete sentence (required for set)."
            },
            "evidence": {
              "type": "string",
              "description": "Concrete evidence required for complete."
            },
            "maxContinuations": {
              "type": "integer",
              "description": "Optional continuation budget, clamped to 1-5 (default 3).",
              "default": 3
            }
          }
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Read;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(context.RunId))
        {
            return new BuiltinToolResult(
                "goal executável exige uma run ativa.",
                Refused: true,
                RefuseReason: "run context required");
        }

        var action = args.TryGetProperty("action", out var actionEl)
            && actionEl.ValueKind == JsonValueKind.String
                ? actionEl.GetString()?.Trim().ToLowerInvariant()
                : null;
        action ??= "set";
        return action switch
        {
            "set" => await SetAsync(args, context, ct),
            "complete" => await CompleteAsync(args, context, ct),
            "status" => await StatusAsync(context, ct),
            _ => new BuiltinToolResult(
                $"Ação de goal inválida '{action}' — use set, complete ou status."),
        };
    }

    /// <summary>Grava/reinicia o objetivo ativo da run.</summary>
    private async Task<BuiltinToolResult> SetAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var goal = args.TryGetProperty("goal", out var g)
            && g.ValueKind == JsonValueKind.String
                ? g.GetString()?.Trim()
                : null;
        if (string.IsNullOrEmpty(goal))
        {
            return new BuiltinToolResult(
                "Parâmetro 'goal' é obrigatório para action=set.");
        }
        if (goal.Length > MaxGoalChars)
        {
            goal = goal[..MaxGoalChars] + "…";
        }

        var max = DefaultMaxContinuations;
        if (args.TryGetProperty("maxContinuations", out var maxEl)
            && maxEl.ValueKind == JsonValueKind.Number
            && maxEl.TryGetInt32(out var requested))
        {
            max = Math.Clamp(requested, 1, MaxContinuationCeiling);
        }

        var key = GoalExecutionState.KeyFor(context.RunId!);
        var previous = await config.GetAsync<GoalExecutionState?>(key, null, ct);
        var state = new GoalExecutionState(
            goal, "active", previous?.Continuations ?? 0, max, null,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        await config.SetAsync(key, state, ct);
        await events.AppendAsync(context.RunId!, RunEventWriter.Types.Goal,
            new
            {
                transition = "active",
                goal,
                continuations = state.Continuations,
                maxContinuations = max,
                updatedAt = state.UpdatedAt,
            }, ct);
        return new BuiltinToolResult(
            $"Objetivo ativo definido: {goal}",
            new { state });
    }

    /// <summary>Conclui o objetivo ativo somente com evidência explícita.</summary>
    private async Task<BuiltinToolResult> CompleteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var key = GoalExecutionState.KeyFor(context.RunId!);
        var state = await config.GetAsync<GoalExecutionState?>(key, null, ct);
        if (state is null || state.Status != "active")
        {
            return new BuiltinToolResult(
                "Nenhum objetivo ativo para concluir nesta run.");
        }
        var evidence = args.TryGetProperty("evidence", out var e)
            && e.ValueKind == JsonValueKind.String
                ? e.GetString()?.Trim()
                : null;
        if (string.IsNullOrEmpty(evidence))
        {
            return new BuiltinToolResult(
                "Parâmetro 'evidence' é obrigatório para action=complete.");
        }
        if (evidence.Length > MaxEvidenceChars)
        {
            evidence = evidence[..MaxEvidenceChars] + "…";
        }

        var completed = state with
        {
            Status = "completed",
            Evidence = evidence,
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        await config.SetAsync(key, completed, ct);
        await events.AppendAsync(context.RunId!, RunEventWriter.Types.Goal,
            new
            {
                transition = "completed",
                completed.Goal,
                completed.Continuations,
                completed.MaxContinuations,
                evidence,
                updatedAt = completed.UpdatedAt,
            }, ct);
        return new BuiltinToolResult(
            $"Objetivo concluído com evidência: {state.Goal}",
            new { state = completed });
    }

    /// <summary>Consulta o estado sem gravar nem auditar uma transição.</summary>
    private async Task<BuiltinToolResult> StatusAsync(
        BuiltinToolContext context, CancellationToken ct)
    {
        var state = await config.GetAsync<GoalExecutionState?>(
            GoalExecutionState.KeyFor(context.RunId!), null, ct);
        if (state is null)
        {
            return new BuiltinToolResult(
                "Nenhum objetivo executável nesta run.",
                new { status = "none" });
        }
        return new BuiltinToolResult(
            $"Objetivo {state.Status}: {state.Goal}",
            new { state });
    }
}
