using System.Text.Json;
using OpenWebUI.Infrastructure.ChatTools;

namespace OpenWebUI.Api.DevPipeline;

/// <summary>
/// <c>builtin:dev_pipeline</c> — dispara o pipeline orquestrado de
/// desenvolvimento (SPEC-20261121-dev-pipeline RF-003): o servidor
/// encadeia <c>implement → test → validate → commit</c> em chat filho —
/// validação e commit são determinísticos (não dependem do modelo). Ops:
/// <c>start</c> cria e dispara em background; <c>status</c> lê o kv;
/// <c>resume</c> re-dá marcha numa pipeline interrompida por restart.
/// </summary>
public sealed class DevPipelineBuiltinTool(
    IServiceScopeFactory scopes) : IBuiltinChatTool, IBuiltinExplicitApprovalTool
{
    private const string PipelineIdArg = "pipeline_id";

    /// <inheritdoc />
    public string Name => "dev_pipeline";

    /// <inheritdoc />
    public string Description =>
        "Orchestrate a development pipeline on this repo — the server runs "
            + "child-agent phases implement → test, then validates "
            + "(deterministic test suite) and commits (deterministic git) "
            + "for you, reporting back to this chat when done. op='start' "
            + "launches in background; 'status'/'resume' inspect or "
            + "re-drive a pipeline by pipeline_id; 'answer' resolves a "
            + "workflow gate step parked for human approval "
            + "(approved=true|false + answer text; answer requires a fresh "
            + "explicit owner approval, even in autonomous presets).";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "op": {
              "type": "string",
              "enum": ["start", "status", "resume", "answer"],
              "description": "'start' (default) launches a new pipeline; 'status' reads its state; 'resume' re-drives an interrupted one; 'answer' resolves a parked workflow gate."
            },
            "task": {
              "type": "string",
              "description": "What to implement — self-contained (files, behavior, constraints); required for op=start."
            },
            "context": {
              "type": "string",
              "description": "Optional extra context appended to the implement-phase prompt."
            },
            "push": {
              "type": "boolean",
              "description": "true: after committing, also 'git push -u origin HEAD'. Default false (commit only).",
              "default": false
            },
            "max_fix_attempts": {
              "type": "integer",
              "description": "LLM fix runs allowed after a failed validation or verify issues (default 1).",
              "default": 1
            },
            "plan": {
              "type": "boolean",
              "description": "true (default): a plan phase decomposes the task before implement — planner→worker split.",
              "default": true
            },
            "fanout": {
              "type": "boolean",
              "description": "true (default): items the plan marks independent run in parallel — one worker chat + isolated worktree each, merged into the child workspace before test/validate/commit. Requires a repo binding; scratch chats implement sequentially.",
              "default": true
            },
            "worker_model": {
              "type": "string",
              "description": "Optional model ref for the plan/implement/test/verify phases — typically the cheaper worker model. chain:/fusion: refs are accepted. When omitted and this run is fusion:{leader}>{sidekick}, workers default to the sidekick chain and plan to the leader."
            },
            "fix_model": {
              "type": "string",
              "description": "Optional model ref for the fix phase — typically the stronger diagnoser. When omitted and this run is fusion, fix defaults to the leader."
            },
            "pipeline_id": {
              "type": "string",
              "description": "Pipeline id (returned by op=start) — required for status/resume/answer."
            },
            "approved": {
              "type": "boolean",
              "description": "op=answer: true (default) approves the pending gate; false rejects it.",
              "default": true
            },
            "answer": {
              "type": "string",
              "description": "op=answer: free-text decision/rationale recorded on the gate result."
            }
          }
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Exec;

    /// <inheritdoc />
    public bool AllowsDurablePreauthorization => false;

    /// <inheritdoc />
    public bool RequiresExplicitApproval(JsonElement args) =>
        string.Equals(ReadString(args, "op"), "answer",
            StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public Task<string?> DescribeExplicitApprovalAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        if (!RequiresExplicitApproval(args))
        {
            return Task.FromResult<string?>(null);
        }
        var pipelineId = ReadString(args, PipelineIdArg) ?? "(unknown)";
        pipelineId = pipelineId.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (pipelineId.Length > 64)
        {
            pipelineId = pipelineId[..64];
        }
        var (approved, _) = ReadApproved(args);
        var decision = approved ? "approve" : "reject";
        return Task.FromResult<string?>(
            $"dev_pipeline answer: {decision} workflow gate for {pipelineId}.");
    }

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var op = ReadString(args, "op")?.ToLowerInvariant() ?? "start";
        return op switch
        {
            "start" => await StartAsync(args, context, ct),
            "status" => await StatusAsync(args, ct),
            "resume" => await ResumeAsync(args, ct),
            "answer" => await AnswerAsync(args, ct),
            _ => new BuiltinToolResult(
                $"op '{op}' inválido — use start, status ou resume."),
        };
    }

    /// <summary>Cria kv + chat filho e dispara o runner em background.</summary>
    private async Task<BuiltinToolResult> StartAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var task = ReadString(args, "task");
        if (string.IsNullOrWhiteSpace(task))
        {
            return new BuiltinToolResult(
                "Parâmetro 'task' é obrigatório em op=start — descreva o que "
                    + "implementar de forma auto-contida.");
        }
        var push = args.TryGetProperty("push", out var p)
            && p.ValueKind == JsonValueKind.True;
        var maxFix = args.TryGetProperty("max_fix_attempts", out var m)
            && m.TryGetInt32(out var n) ? n : 1;
        var plan = !args.TryGetProperty("plan", out var pl)
            || pl.ValueKind != JsonValueKind.False;
        var fanout = !args.TryGetProperty("fanout", out var fo)
            || fo.ValueKind != JsonValueKind.False;

        DevPipelineService.State state;
        using (var scope = scopes.CreateScope())
        {
            var service = scope.ServiceProvider
                .GetRequiredService<DevPipelineService>();
            state = await service.StartAsync(
                context, task, ReadString(args, "context"), push, maxFix, ct,
                enablePlan: plan,
                workerModel: ReadString(args, "worker_model"),
                fixModel: ReadString(args, "fix_model"),
                enableFanout: fanout);
        }

        // Runner em background: escopos próprios por fase — seguro para
        // sobreviver ao retorno da tool e ao fim da run pai.
        _ = Task.Run(async () =>
        {
            using var s = scopes.CreateScope();
            await s.ServiceProvider.GetRequiredService<DevPipelineService>()
                .RunAsync(state.Id);
        }, CancellationToken.None);

        var link = $"/c/{state.ChildChatId}";
        return new BuiltinToolResult(
            $"Pipeline {state.Id} iniciada em background — fases "
                + "implement → test → validate → commit rodam no chat filho "
                + $"{link}; o resultado volta neste chat ao concluir. "
                + $"Acompanhe com dev_pipeline op=status pipeline_id={state.Id}.",
            new
            {
                pipelineId = state.Id,
                childChatId = state.ChildChatId,
                status = "running",
            });
    }

    /// <summary>Lê o kv e devolve o estado corrente da pipeline.</summary>
    private async Task<BuiltinToolResult> StatusAsync(
        JsonElement args, CancellationToken ct)
    {
        var id = ReadString(args, PipelineIdArg);
        if (string.IsNullOrWhiteSpace(id))
        {
            return new BuiltinToolResult(
                "Parâmetro 'pipeline_id' é obrigatório em op=status.");
        }
        using var scope = scopes.CreateScope();
        var state = await scope.ServiceProvider
            .GetRequiredService<DevPipelineService>().GetAsync(id, ct);
        return state is null
            ? new BuiltinToolResult($"Pipeline '{id}' não encontrada.")
            : new BuiltinToolResult(
                $"Pipeline {id}: status={state.Status}, fase={state.Phase}, "
                    + $"runs=[{string.Join(", ", state.Runs.Keys)}]"
                    + (state.ValidationOutput is { } v ? $", validação={v}" : "")
                    + (state.CommitSha is { } s ? $", commit={s}" : "")
                    + (state.AwaitingGate is { } g
                        ? $", GATE pendente='{g}' (op=answer)" : "")
                    + (state.Error is { } e ? $", erro={e}" : "")
                    + $" — chat /c/{state.ChildChatId}",
                new
                {
                    pipelineId = id,
                    state.Status,
                    state.Phase,
                    runs = state.Runs,
                    validation = state.ValidationOutput,
                    commit = state.CommitSha,
                    awaitingGate = state.AwaitingGate,
                    error = state.Error,
                });
    }

    /// <summary>Re-dispara pipeline 'running' sem run ativa (restart do
    /// app matou o runner — o kv sobrevive).</summary>
    private async Task<BuiltinToolResult> ResumeAsync(
        JsonElement args, CancellationToken ct)
    {
        var id = ReadString(args, PipelineIdArg);
        if (string.IsNullOrWhiteSpace(id))
        {
            return new BuiltinToolResult(
                "Parâmetro 'pipeline_id' é obrigatório em op=resume.");
        }
        using var scope = scopes.CreateScope();
        var service = scope.ServiceProvider
            .GetRequiredService<DevPipelineService>();
        var state = await service.GetAsync(id, ct);
        if (state is null)
        {
            return new BuiltinToolResult($"Pipeline '{id}' não encontrada.");
        }
        if (state.Status != "running")
        {
            return new BuiltinToolResult(
                $"Pipeline {id} está '{state.Status}' — nada a retomar.",
                new { pipelineId = id, state.Status });
        }

        _ = Task.Run(async () =>
        {
            using var s = scopes.CreateScope();
            await s.ServiceProvider.GetRequiredService<DevPipelineService>()
                .RunAsync(state.Id);
        }, CancellationToken.None);
        return new BuiltinToolResult(
            $"Pipeline {id} re-disparada a partir da fase '{state.Phase}'.",
            new { pipelineId = id, resumed = true, state.Phase });
    }

    /// <summary>Resolve um gate estacionado (SPEC-20261124-workflow-v2):
    /// grava a resposta no estado e re-dispara o runner — o workflow
    /// segue do step seguinte ao gate.</summary>
    private async Task<BuiltinToolResult> AnswerAsync(
        JsonElement args, CancellationToken ct)
    {
        var id = ReadString(args, PipelineIdArg);
        if (string.IsNullOrWhiteSpace(id))
        {
            return new BuiltinToolResult(
                "Parâmetro 'pipeline_id' é obrigatório em op=answer.");
        }
        var (approved, approvedError) = ReadApproved(args);
        if (approvedError is not null)
        {
            return new BuiltinToolResult(approvedError);
        }
        using var scope = scopes.CreateScope();
        var service = scope.ServiceProvider
            .GetRequiredService<DevPipelineService>();
        var gate = await service.AnswerGateAsync(id,
            approved ? "approved" : "rejected",
            ReadString(args, "answer"), ct);
        if (gate is null)
        {
            return new BuiltinToolResult($"Pipeline '{id}' não encontrada.");
        }
        if (gate.Length == 0)
        {
            return new BuiltinToolResult(
                $"Pipeline {id} não tem gate pendente — nada a responder.");
        }
        _ = Task.Run(async () =>
        {
            using var s = scopes.CreateScope();
            await s.ServiceProvider.GetRequiredService<DevPipelineService>()
                .RunAsync(id);
        }, CancellationToken.None);
        return new BuiltinToolResult(
            $"Gate '{gate}' da pipeline {id} respondido "
                + $"({(approved ? "approved" : "rejected")}) — workflow "
                + "retomando.",
            new { pipelineId = id, gate, approved });
    }

    /// <summary>Lê <c>approved</c> fail-closed: tipo errado vira erro
    /// controlado em vez de aprovação acidental. Ausência mantém o default
    /// documentado (<c>true</c>).</summary>
    internal static (bool Approved, string? Error) ReadApproved(JsonElement args)
    {
        if (!args.TryGetProperty("approved", out var el))
        {
            return (true, null);
        }
        return el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? (el.GetBoolean(), null)
            : (false, "Parâmetro 'approved' precisa ser boolean.");
    }

    /// <summary>
    /// Lê uma cadeia de caracteres da fonte atual.
    /// </summary>
    private static string? ReadString(JsonElement args, string name) =>
        args.TryGetProperty(name, out var el)
            && el.ValueKind == JsonValueKind.String
                ? el.GetString()?.Trim()
                : null;
}
