using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Api.Runs;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Endpoints;

/// <summary>
/// Rotas de runs de chat desacopladas (SPEC-20261007-chat-detached-runs),
/// mapeadas sob o grupo <c>/api/v1/chats</c>:
/// envio de mensagem → run em background; attach SSE com replay por
/// <c>lastSeq</c>; stop; listagem. A geração sobrevive a reload/fechamento
/// da aba — o cliente anexa ao stream quando volta.
/// </summary>
public static class ChatRunEndpoints
{
    private const string RunNotFoundMessage = "Run não encontrada.";
    private const string ChatNotFoundMessage = "Chat não encontrado.";
    /// <summary>Mapeia as rotas de runs dentro do grupo de chats.</summary>
    public static void MapChatRunEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/runs", ListAllRunsAsync);
        group.MapPost("/{id}/messages", EnqueueMessageAsync);
        group.MapGet("/{id}/runs", ListRunsAsync);
        group.MapGet("/{id}/runs/active", GetActiveRunAsync);
        group.MapGet("/{id}/runs/{runId}", GetRunAsync);
        group.MapGet("/{id}/runs/{runId}/audit", GetRunAuditAsync);
        group.MapGet("/{id}/runs/{runId}/stream", StreamRunAsync);
        group.MapGet("/{id}/runs/{runId}/events", GetRunEventsAsync);
        group.MapPost("/{id}/runs/{runId}/stop", StopRunAsync);
        group.MapPost("/{id}/runs/{runId}/retry", RetryRunAsync);
        group.MapPost("/{id}/runs/{runId}/pause", PauseRunAsync);
        group.MapPost("/{id}/runs/{runId}/resume", ResumeRunAsync);
        group.MapPost("/{id}/runs/{runId}/approvals/{callId}", DecideApprovalAsync);
        group.MapPost("/{id}/runs/{runId}/steer", SteerRunAsync);
        // SPEC-20261031-sidekick-orchestration RF-007: promover dispatch
        // background↔foreground — aprovações passam a ir ao usuário (fg)
        // ou não-aprovadas são auto-negadas (bg).
        group.MapPost("/{id}/runs/{runId}/foreground",
            (string id, string runId, HttpContext h, AppDbContext d, CancellationToken c) =>
                SwitchForegroundAsync(id, runId, h, d, foreground: true, c));
        group.MapPost("/{id}/runs/{runId}/background",
            (string id, string runId, HttpContext h, AppDbContext d, CancellationToken c) =>
                SwitchForegroundAsync(id, runId, h, d, foreground: false, c));
        // Roster do agent team (SPEC-20261021-harness-seams RF-E1).
        group.MapGet("/{id}/team", GetTeamAsync);
        group.MapGet("/{id}/runs/{runId}/diff", GetRunDiffAsync);
        // Histórico de listas de tarefas (SPEC-20261128-task-history):
        // scope=workdir agrega todas as runs do mesmo workspace.
        group.MapGet("/{id}/task-lists", ListTaskListsAsync);
    }

    /// <summary>
    /// Resolve tools de um command agent: a allowlist explícita de um agente
    /// builtin é o contrato da run; fora do builtin a seleção explícita do
    /// usuário mantém a precedência histórica. Sem allowlist (ou wildcard),
    /// a seleção do usuário segue valendo. Aliases bare estilo Claude
    /// (<c>file_read</c>) viram ids executáveis <c>builtin:file_read</c>.
    /// </summary>
    private static IReadOnlyList<string>? ResolveCommandAgentToolIds(
        BuiltinToolRegistry builtins, IReadOnlyList<string>? agentTools,
        IReadOnlyList<string>? requestedToolIds, bool enforceAgentContract)
    {
        if (agentTools is null || agentTools.Contains("*"))
        {
            return requestedToolIds;
        }

        if (!enforceAgentContract && requestedToolIds is not null)
        {
            return requestedToolIds;
        }

        // Tools de agente builtin são o contrato do command: a seleção persistente
        // do usuário nunca amplia o conjunto (ex.: /review read-only) e a versão
        // antiga dessa seleção não remove builtins read-only introduzidos depois.
        List<string> normalized = [];
        foreach (var raw in agentTools)
        {
            var bare = PermissionRuleset.BuiltinName(raw);
            normalized.Add(builtins.TierOfName(bare) is not null
                ? $"{BuiltinToolRegistry.IdPrefix}{bare}"
                : raw);
        }
        return [.. normalized.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// Acrescenta tools read-only declaradas por um command builtin confiável.
    /// O contrato é aditivo: preserva a seleção do usuário, nunca amplia um
    /// agente com allowlist explícita (ex.: review/ship/steward restritos) e
    /// não concede capabilities de escrita/execução a partir de metadata.
    /// </summary>
    private static IReadOnlyList<string>? AddRequiredCommandTools(
        BuiltinToolRegistry builtins, RepoEntry? entry,
        IReadOnlyList<string>? toolIds, bool hasExplicitAgentContract)
    {
        if (entry?.RequiredTools is not { Count: > 0 } required
            || entry.Scope != "builtin"
            || hasExplicitAgentContract)
        {
            return toolIds;
        }

        List<string> result = toolIds is null ? [] : [.. toolIds];
        foreach (var raw in required)
        {
            var bare = PermissionRuleset.BuiltinName(raw);
            if (builtins.TierOfName(bare) is not ApprovalTier.Read)
            {
                continue;
            }
            var executable = $"{BuiltinToolRegistry.IdPrefix}{bare}";
            if (!result.Any(id => string.Equals(id, executable, StringComparison.OrdinalIgnoreCase)
                || string.Equals(id, bare, StringComparison.OrdinalIgnoreCase)))
            {
                result.Add(executable);
            }
        }
        return result;
    }

    /// <summary>
    /// Persiste a mensagem do usuário, cria a run queued e enfileira no
    /// dispatcher. Responde 202 + snapshot da run (o cliente abre o attach).
    /// </summary>
    /// <summary>SPEC-20261122-mode-transitions RF-004: texto começando com um
    /// slash de modo (/plan, /build, /code, /chat) troca o modo do chat —
    /// cobre clientes que digitam o comando sem usar o picker.</summary>
    private static async Task<EnqueueChatRunRequest> ApplyModeSlashAsync(
        EnqueueRunDeps deps, Chat chat, EnqueueChatRunRequest request, CancellationToken ct)
    {
        if (TryModeSlash(request.Content) is not { } modeSlash)
        {
            return request;
        }
        if (!string.Equals(chat.Mode, modeSlash.Target, StringComparison.Ordinal))
        {
            chat.Mode = modeSlash.Target;
            _ = await ChatModeTransitions.ApplyEntryPresetAsync(
                deps.Config, chat, modeSlash.Target, ct);
        }
        return request with { Content = modeSlash.Remainder };
    }

    /// <summary>Constraints de delegação/steps do agente do command — mesmo
    /// contrato kv que delegate_task usa para sub-runs. O contrato explícito
    /// de um agente builtin (ex.: /review e /security-review read-only)
    /// também limita os acréscimos posteriores do executor — Fusion não pode
    /// reabrir a run para team/todo só porque o modelo escolhido é fusion:*.</summary>
    private static async Task ApplyCommandAgentConstraintsAsync(
        EnqueueRunDeps deps, ChatRun run, AgentDefinition cad, CancellationToken ct)
    {
        if (cad.Source == "builtin" && cad.Tools is not null
            && !cad.Tools.Contains("*"))
        {
            await deps.Config.SetAsync(
                $"r:{run.Id}:agent.stricttools", true, ct);
        }
        await deps.Config.SetAsync(
            $"r:{run.Id}:agent.spawns", string.Join(",", cad.Spawns), ct);
        await deps.Config.SetAsync($"r:{run.Id}:agent.depth", cad.MaxDepth, ct);
        if (cad.Steps is { } steps)
        {
            await deps.Config.SetAsync($"r:{run.Id}:agent.steps", steps, ct);
        }
    }

    /// <summary>Enfileira mensagem + run — reusado pelo JSON-RPC runs.start.</summary>
    /// <summary>Validações de entrada do enqueue: usuário autenticado
    /// e model obrigatório — devolve o IResult de erro ou null.</summary>
    private static IResult? ValidateEnqueueBasics(
        User? user, EnqueueChatRunRequest request)
    {
        if (user is null)
        {
            return Results.Unauthorized();
        }
        if (string.IsNullOrWhiteSpace(request.Model))
        {
            return Results.BadRequest(new { detail = "model é obrigatório." });
        }
        return null;
    }

    internal static async Task<IResult> EnqueueMessageAsync(
        string id,
        EnqueueChatRunRequest request,
        HttpContext http,
        [AsParameters] EnqueueRunDeps deps,
        CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, deps.Db, ct);
        if (ValidateEnqueueBasics(user, request) is { } basicsFail)
        {
            return basicsFail;
        }
        if (!StructuredOutput.TryReadRunContract(
                request.OutputSchema, request.SchemaMode,
                out var outputContract, out _))
        {
            return Results.BadRequest(new
            {
                detail = "output_schema_invalid",
                error_code = "output_schema_invalid",
            });
        }

        var chat = await deps.Db.Chats.Include(c => c.Messages)
            .FirstOrDefaultAsync(c => c.Id == id && c.UserId == user!.Id, ct);
        if (chat is null)
        {
            return Results.NotFound(new { detail = ChatNotFoundMessage });
        }

        // UserPromptSubmit (SPEC-20261031-lifecycle-hooks RF-005): hooks
        // do repo vinculado rodam antes da mensagem entrar na fila —
        // block rejeita com a reason; additionalContext injeta nota.
        var (hookedRequest, hookFail) = await ApplyPromptSubmitHooksAsync(
            deps, user!, chat, request, ct);
        if (hookFail is not null)
        {
            return hookFail;
        }
        request = hookedRequest;

        // SPEC-20261122-mode-transitions RF-004: texto começando com um
        // slash de modo (/plan, /build, /code, /chat) troca o modo do
        // chat — cobre clientes que digitam o comando sem usar o picker.
        request = await ApplyModeSlashAsync(deps, chat, request, ct);

        // SPEC-20261016-commands-v2 RF-003/RF-004: submit via command — o
        // servidor expande o template (a mensagem persistida mostra o texto
        // final) e aplica overrides de agent/mode/model declarados no
        // frontmatter. Erros de validação voltam 400; command ausente, 404.
        var (command, cmdFail) = await ExpandCommandAsync(deps, user!, chat, request, ct);
        if (cmdFail is not null)
        {
            return cmdFail;
        }
        if (command is not null)
        {
            request = command.Request;
        }
        var commandAgentDef = command?.AgentDef;

        // Ramificação atômica (RF-004): ativa o alvo como leaf — resumindo o
        // ramo abandonado — antes de pendurar a nova mensagem nele.
        if (request.ForkFromMessageId is not null
            && !await deps.Branches.ActivateLeafAsync(
                chat, request.ForkFromMessageId, request.Model, ct))
        {
            return Results.NotFound(new { detail = "Mensagem de origem não encontrada." });
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // SPEC-20261013-chat-media-attachments RF-003: metadados dos anexos
        // do envio (somente arquivos do dono) viram FilesJson da mensagem.
        var attached = await ResolveAttachmentsAsync(deps, user!, request, ct);

        if (PersistUserMessage(chat, request, attached, now) is { } msgFail)
        {
            return msgFail;
        }

        // RF-003/005 (SPEC-20261213-loop-context-hygiene): qualquer
        // mensagem real do usuário retoma loops pausados por no-change
        // ou erro — retomada registrada como nota de sistema no chat.
        await ResumePausedLoopsAsync(deps, chat, http, ct);

        // Histórico reconstruído no servidor — a fonte da verdade é o banco.
        // O caminho ativo (leaf→raiz, RF-002) substitui a ordenação global por
        // Position: fora dele, mensagens de outros ramos nunca chegam ao modelo.
        // Boundaries fechadas (SPEC-20261013-agent-context-management RF-002)
        // filtram o contexto: mensagens cobertas permanecem persistidas, mas
        // não voltam ao modelo — o marcador "compaction" carrega o report.
        // FileIds por mensagem (do FilesJson) alimentam a resolução
        // preguiçosa de imagens na pipeline (RF-006 media-attachments).
        var completionRequest = await BuildRunCompletionRequestAsync(
            deps, chat, request, command, ct);

        // SPEC-20261229-fusion-dynamic-routing RF-003: fusionRouter só
        // aceita o vocabulário canônico — validação aqui, depois do merge
        // de params do command e antes de persistir a run, com resposta
        // genérica (o valor enviado nunca volta no erro).
        var fusionRouterValue = completionRequest.Params is { } reqParams
            && reqParams.TryGetValue("fusionRouter", out var fusionRouterRaw)
                ? fusionRouterRaw switch
                {
                    string str => str,
                    JsonElement { ValueKind: JsonValueKind.String } el => el.GetString(),
                    _ => null,
                }
                : null;
        if (fusionRouterValue is not null
            && fusionRouterValue is not ("off" or "economy" or "balanced" or "quality"))
        {
            return Results.Json(
                new { detail = "fusion_router_invalid" },
                statusCode: 400);
        }

        // Gate pré-run (SPEC-20261023-run-cost-budgets RF-002/004): mês
        // estourado ou modelo fora do tier → 429 com error_code, antes de
        // criar a run (o executor repete o check — defesa em profundidade
        // para os demais caminhos de enqueue).
        var gate = await deps.Budgets.CheckStartAsync(user!.Id, request.Model, ct);
        if (!gate.Allowed)
        {
            return Results.Json(
                new { detail = gate.Detail, error_code = gate.Code },
                statusCode: 429);
        }

        var run = new ChatRun
        {
            ChatId = chat.Id,
            UserId = user.Id,
            Model = request.Model,
            RequestJson = JsonSerializer.Serialize(completionRequest, JsonOptions),
            CreatedAt = now,
        };
        if (outputContract is not null)
        {
            StructuredOutput.AttachContract(run, outputContract);
        }
        deps.Db.ChatRuns.Add(run);
        await deps.Db.SaveChangesAsync(ct);

        // Constraints de delegação/steps do agente do command — mesmo
        // contrato kv que delegate_task usa para sub-runs.
        if (commandAgentDef is { } cad)
        {
            await ApplyCommandAgentConstraintsAsync(deps, run, cad, ct);
        }

        if (!deps.Dispatcher.Enqueue(run.Id))
        {
            // Fila cheia: o dispatcher já marcou a run failed — devolve
            // 429 para o cliente poder tentar de novo depois.
            return Results.Json(
                new { detail = "Fila de runs cheia — tente novamente em instantes." },
                statusCode: 429);
        }
        return Results.Accepted(value: ToResponse(run));
    }

    /// <summary>Montagem do request de completion da run: caminho
    /// ativo leaf→raiz (RF-002) filtrado por boundaries fechadas
    /// (SPEC-20261013 RF-002 — o marcador compaction carrega o report),
    /// FileIds preguiçosos (RF-006) e resolução de tools/overrides do
    /// command (o executor resolve mode/agent por run — chat intocado).
    /// </summary>
    private static async Task<ChatCompletionRequest> BuildRunCompletionRequestAsync(
        EnqueueRunDeps deps, Chat chat, EnqueueChatRunRequest request,
        ExpandedCommand? command, CancellationToken ct)
    {
        var commandAgentDef = command?.AgentDef;
        var commandMode = command?.Mode;
        var commandSubagent = command?.Subagent == true;
        var path = BranchService.WalkPath(chat);
        var visible = await deps.Boundaries.FilterAsync(chat.Id, path, ct);
        var history = visible
            .Select(m => new ChatCompletionMessage(
                m.Role, m.Content, m.ToolCallId, m.ToolCallsJson,
                FileIds: ParseFileIds(m.FilesJson)))
            .ToList();
        // Overrides do command viram marcadores no request serializado —
        // o executor resolve mode/agent/subagent por run (chat intocado).
        var runParams = MergeCommandParams(
            request.Params, commandMode, commandAgentDef, commandSubagent);

        var runToolIds = AddRequiredCommandTools(
            deps.Builtins, command?.Entry,
            ResolveCommandAgentToolIds(
                deps.Builtins, commandAgentDef?.Tools, request.ToolIds,
                commandAgentDef?.Source == "builtin"),
            commandAgentDef?.Tools is { } agentTools && !agentTools.Contains("*"));

        var completionRequest = new ChatCompletionRequest(
            request.Model, history, Stream: true,
            FileIds: request.FileIds, Params: runParams,
            ToolIds: runToolIds,
            WebSearch: request.WebSearch,
            MentionPaths: request.MentionPaths);

        return completionRequest;
    }

    /// <summary>Retomada automática de loops pausados do chat: a pausa
    /// é marcada em config (<c>loop:{id}:paused</c>) — expirados não
    /// voltam sozinhos, só pausados.</summary>
    private static async Task ResumePausedLoopsAsync(
        EnqueueRunDeps deps, Chat chat, HttpContext http, CancellationToken ct)
    {
        var paused = await deps.Db.Automations
            .Where(a => a.ChatId == chat.Id && a.IsSessionLoop && !a.Enabled)
            .ToListAsync(ct);
        foreach (var loop in paused)
        {
            if (await deps.Config.GetAsync<string?>(
                    $"loop:{loop.Id}:paused", null, ct) is not { } reason)
            {
                continue;
            }
            await OpenWebUI.Infrastructure.Services.LoopService.ResumeLoopAsync(
                deps.Db, loop, ct);
            await deps.Config.DeleteByPrefixAsync($"loop:{loop.Id}:paused", ct);
            await deps.Config.SetAsync($"loop:{loop.Id}:streak", 0, ct);
            if (http.RequestServices
                    .GetService(typeof(OpenWebUI.Infrastructure.Services.LoopService))
                is OpenWebUI.Infrastructure.Services.LoopService loops)
            {
                await loops.PersistSystemMessageAsync(chat,
                    $"Loop {loop.Id[..8]} retomado automaticamente "
                        + $"(pausado por {(reason == "error" ? "falhas" : "falta de novidade")}).", ct);
            }
        }
    }

    /// <summary>Slash de modo digitado (RF-004): <c>/plan</c>,
    /// <c>/build</c>, <c>/code</c> (alias de build) e <c>/chat</c> seguidos
    /// de espaço/fim trocam o modo; o restante vira o conteúdo — vazio,
    /// uma diretiva mínima para a run não ficar sem mensagem.</summary>
    internal static (string Target, string Remainder)? TryModeSlash(
        string? content)
    {
        if (content is null || !content.StartsWith('/'))
        {
            return null;
        }
        var space = content.IndexOf(' ');
        var word = content[1..(space < 0 ? content.Length : space)]
            .ToLowerInvariant();
        var mapped = word switch
        {
            "plan" or "build" or "chat" => word,
            "code" => "build",
            _ => null,
        };
        if (mapped is null)
        {
            return null;
        }
        var rest = space < 0 ? string.Empty : content[(space + 1)..].Trim();
        return (mapped, rest.Length > 0
            ? rest
            : $"(o usuário ativou o modo {mapped} via /{word} — prossiga "
                + "neste modo.)");
    }

    /// <summary>Hooks <c>UserPromptSubmit</c> do repo vinculado (RF-005):
    /// block → 400 com a reason; additionalContext anexa nota ao content.</summary>
    private static async Task<(EnqueueChatRunRequest Request, IResult? Failure)>
        ApplyPromptSubmitHooksAsync(EnqueueRunDeps deps, User user, Chat chat,
            EnqueueChatRunRequest request, CancellationToken ct)
    {
        var promptWorkdir = await deps.Repos.ResolveWorkdirAsync(
            user.Id, chat.Id, ct);
        var promptRun = new ChatRun { Id = chat.Id, ChatId = chat.Id,
            UserId = user.Id, Model = request.Model };
        var promptHook = await deps.Hooks.RunAsync("UserPromptSubmit",
            promptWorkdir, promptRun, null,
            new { prompt = request.Content }, ct);
        if (promptHook.Decision is HookDecision.Block)
        {
            return (request, Results.BadRequest(new
            {
                detail = promptHook.Reason ?? "Mensagem bloqueada por hook.",
            }));
        }
        if (promptHook.AdditionalContexts.Count > 0
            && !string.IsNullOrWhiteSpace(request.Content))
        {
            request = request with
            {
                Content = request.Content + "\n\n"
                    + string.Join("\n", promptHook.AdditionalContexts),
            };
        }
        return (request, null);
    }

    /// <summary>Persiste a mensagem do usuário como nova leaf do ramo ativo
    /// (o cliente não reenvia o chat inteiro). Sem conteúdo novo, a run
    /// regenera sobre o histórico — que precisa terminar em msg do usuário.</summary>
    private static IResult? PersistUserMessage(
        Chat chat, EnqueueChatRunRequest request,
        List<ChatMessageFileModel>? attached, long now)
    {
        if (!string.IsNullOrWhiteSpace(request.Content))
        {
            var nextPosition = chat.Messages.Count == 0
                ? 0
                : chat.Messages.Max(m => m.Position) + 1;
            var message = new ChatMessage
            {
                ChatId = chat.Id,
                Role = "user",
                Content = request.Content,
                Position = nextPosition,
                Timestamp = now,
                FilesJson = attached is null
                    ? null
                    : JsonSerializer.Serialize(attached, JsonOptions),
                ParentId = BranchService.ResolveLeaf(chat)?.Id,
            };
            chat.Messages.Add(message);
            chat.LeafMessageId = message.Id;
            chat.UpdatedAt = now;
            return null;
        }
        if (BranchService.WalkPath(chat).LastOrDefault()?.Role != "user")
        {
            return Results.BadRequest(
                new { detail = "Histórico não termina em mensagem do usuário." });
        }
        return null;
    }

    /// <summary>Command expandido + overrides resolvidos (RF-003/RF-004).</summary>
    private sealed record ExpandedCommand(
        EnqueueChatRunRequest Request, AgentDefinition? AgentDef,
        string? Mode, bool Subagent, RepoEntry Entry);

    /// <summary>Submit via command: expande o template e resolve os overrides
    /// de agent/mode/model do frontmatter. Erros → 400/404.</summary>
    private static async Task<(ExpandedCommand? Command, IResult? Fail)> ExpandCommandAsync(
        EnqueueRunDeps deps, User user, Chat chat,
        EnqueueChatRunRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Command))
        {
            return (null, null);
        }
        var workdir = await deps.Repos.ResolveWorkdirAsync(user.Id, chat.Id, ct);
        var (expanded, cmdError) = await deps.Commands.ExpandAsync(
            user.Id, workdir, request.Command, request.CommandArgs, ct);
        if (expanded is null)
        {
            return (null, cmdError is null
                ? Results.NotFound(new
                    { detail = $"Command '{request.Command}' não encontrado." })
                : Results.BadRequest(new { detail = cmdError }));
        }
        if (cmdError is not null)
        {
            return (null, Results.BadRequest(new { detail = cmdError }));
        }

        var agentDef = expanded.Agent is { } agentName
            ? await deps.AgentDefs.FindAsync(user.Id, workdir, agentName, ct)
            : null;
        return (new ExpandedCommand(
            request with
            {
                Content = expanded.Prompt,
                Model = expanded.Model ?? agentDef?.Model ?? request.Model,
            },
            agentDef, expanded.Mode, expanded.Subagent, expanded.Entry), null);
    }

    /// <summary>Metadados dos anexos do envio — só arquivos do dono (RF-003).</summary>
    private static async Task<List<ChatMessageFileModel>?> ResolveAttachmentsAsync(
        EnqueueRunDeps deps, User user,
        EnqueueChatRunRequest request, CancellationToken ct)
    {
        if (request.FileIds is not { Count: > 0 })
        {
            return null;
        }
        var owned = await deps.Db.Files.AsNoTracking()
            .Where(f => request.FileIds.Contains(f.Id) && f.UserId == user.Id)
            .ToListAsync(ct);
        var byId = owned.ToDictionary(f => f.Id);
        var attached = request.FileIds
            .Where(byId.ContainsKey)
            .Select(fid =>
            {
                var f = byId[fid];
                return ChatMessageFileModel.Of(
                    f.Id, f.Filename, f.ContentType, f.Size);
            })
            .ToList();
        return attached.Count == 0 ? null : attached;
    }

    /// <summary>Mescla os overrides do command nos params serializados da run.</summary>
    private static IReadOnlyDictionary<string, object>? MergeCommandParams(
        IReadOnlyDictionary<string, object>? runParams, string? commandMode,
        AgentDefinition? commandAgentDef, bool commandSubagent)
    {
        if (commandMode is null && commandAgentDef is null && !commandSubagent)
        {
            return runParams;
        }
        var p = runParams is null
            ? new Dictionary<string, object>()
            : new Dictionary<string, object>(runParams);
        if (commandMode is not null)
        {
            p["mode"] = commandMode;
        }
        if (commandAgentDef is not null)
        {
            p["agent"] = commandAgentDef.Name;
        }
        if (commandSubagent)
        {
            p["subagent"] = true;
        }
        return p;
    }

    /// <summary>Lista as runs mais recentes do chat (máx. 20).</summary>
    private static async Task<IResult> ListRunsAsync(
        string id, HttpContext http, AppDbContext db, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var runs = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ChatId == id && r.UserId == user.Id)
            .OrderByDescending(r => r.CreatedAt)
            .Take(20)
            .ToListAsync(ct);
        return Results.Ok(runs.Select(ToResponse));
    }

    /// <summary>
    /// Último snapshot de tarefas por run (SPEC-20261128-task-history).
    /// <c>?scope=workdir</c> agrega as runs de todos os chats que
    /// compartilham o workdir resolvido deste chat.
    /// </summary>
    private static async Task<IResult> ListTaskListsAsync(
        string id, string? scope, HttpContext http, AppDbContext db,
        WorkspaceRepoService repos, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var chat = await db.Chats.AsNoTracking()
            .Where(c => c.Id == id && c.UserId == user.Id)
            .Select(c => new { c.Id })
            .FirstOrDefaultAsync(ct);
        if (chat is null)
        {
            return Results.NotFound(new { detail = ChatNotFoundMessage });
        }

        IQueryable<ChatTaskList> query = db.ChatTaskLists.AsNoTracking()
            .Where(t => t.UserId == user.Id);
        if (string.Equals(scope, "workdir", StringComparison.OrdinalIgnoreCase))
        {
            var workdir = await repos.ResolveWorkdirAsync(user.Id, id, ct);
            query = query.Where(t => t.Workdir == workdir);
        }
        else
        {
            query = query.Where(t => t.ChatId == id);
        }

        var rows = await query
            .OrderByDescending(t => t.CreatedAt)
            .Take(500)
            .ToListAsync(ct);

        // Último snapshot por run (maior Seq dentro do grupo mais recente).
        var latest = rows
            .GroupBy(t => t.RunId)
            .Select(g => g.OrderByDescending(t => t.CreatedAt)
                          .ThenByDescending(t => t.Seq)
                          .First())
            .OrderByDescending(t => t.CreatedAt)
            .Take(50)
            .ToList();

        var runIds = latest.Select(t => t.RunId).Distinct().ToList();
        var metas = await db.ChatRuns.AsNoTracking()
            .Where(r => runIds.Contains(r.Id))
            .Select(r => new { r.Id, r.Status, r.Model })
            .ToListAsync(ct);
        var chatIds = latest.Select(t => t.ChatId).Distinct().ToList();
        var titles = await db.Chats.AsNoTracking()
            .Where(c => chatIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Title })
            .ToListAsync(ct);

        var result = latest.Select(t =>
        {
            var meta = metas.FirstOrDefault(m => m.Id == t.RunId);
            var title = titles.FirstOrDefault(c => c.Id == t.ChatId)?.Title;
            IReadOnlyList<RunTaskItem> items = [];
            try
            {
                items = JsonSerializer
                    .Deserialize<List<RunTaskItem>>(t.ItemsJson, JsonOptions) ?? [];
            }
            catch (JsonException)
            {
                // Snapshot corrompido não derruba o histórico.
            }
            return new ChatTaskListEntry(
                t.RunId, t.ChatId, title,
                meta?.Status ?? "unknown", meta?.Model ?? string.Empty,
                t.CreatedAt, items);
        }).ToList();

        return Results.Ok(result);
    }

    /// <summary>
    /// Lista consolidada das runs do usuário (SPEC-20261010-parallel-runs-console):
    /// todas as chats em uma visão só — status, chat, vínculo pai/filha
    /// (sub-agents) — pro console de runs paralelas da sidebar.
    /// </summary>
    private static async Task<IResult> ListAllRunsAsync(
        HttpContext http, AppDbContext db, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var rows = await db.ChatRuns.AsNoTracking()
            .Where(r => r.UserId == user.Id)
            .OrderByDescending(r => r.CreatedAt)
            .Take(50)
            .Join(db.Chats.AsNoTracking(),
                r => r.ChatId, c => c.Id,
                (r, c) => new ParallelRunResponse(
                    r.Id, r.ChatId, c.Title, r.Status, r.Model,
                    r.CreatedAt, r.StartedAt, r.CompletedAt,
                    r.ParentRunId, c.ParentChatId))
            .ToListAsync(ct);
        return Results.Ok(rows);
    }

    /// <summary>Retorna a run ativa (queued/running) do chat, ou null.</summary>
    private static async Task<IResult> GetActiveRunAsync(
        string id, HttpContext http, AppDbContext db, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var run = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ChatId == id && r.UserId == user.Id
                && (r.Status == ChatRunStatus.Queued || r.Status == ChatRunStatus.Running
                    || r.Status == ChatRunStatus.Paused))
            .OrderByDescending(r => r.CreatedAt)
            .FirstOrDefaultAsync(ct);
        return run is null ? Results.Ok() : Results.Ok(ToResponse(run));
    }

    /// <summary>
    /// Snapshot de uma run (status + conteúdo parcial + aprovação/pergunta
    /// pendente — o polling-fallback do cliente usa isso quando o attach
    /// SSE morre antes do primeiro evento atrás de proxies corporativos).
    /// </summary>
    private static async Task<IResult> GetRunAsync(
        string id, string runId, HttpContext http, AppDbContext db,
        ChatRunApprovals approvals, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var run = await db.ChatRuns.AsNoTracking()
            .FirstOrDefaultAsync(
                r => r.Id == runId && r.ChatId == id && r.UserId == user.Id, ct);
        if (run is null)
        {
            return Results.NotFound(new { detail = RunNotFoundMessage });
        }
        await RehydratePendingApprovalGatesAsync(run, db, approvals, null, ct);
        var asked = approvals.PendingAsked(runId);
        return Results.Ok(ToResponse(run) with
        {
            PendingApproval = asked as RunApprovalAskedEvent,
            PendingQuestion = asked as RunQuestionAskedEvent,
        });
    }

    /// <summary>
    /// Exportação de auditoria estrutural por run
    /// (SPEC-20261218-otel-audit-minimal RF-005): usa somente os eventos
    /// duráveis já persistidos/mascarados — nenhum conteúdo novo é capturado.
    /// Dono ou admin; ausência de acesso é indistinguível de run inexistente.
    /// </summary>
    private static async Task<IResult> GetRunAuditAsync(
        string id, string runId, HttpContext http, AppDbContext db,
        CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var isAdmin = user.Role == UserRoles.Admin;
        var run = await db.ChatRuns.AsNoTracking()
            .FirstOrDefaultAsync(
                r => r.Id == runId && r.ChatId == id
                    && (isAdmin || r.UserId == user.Id), ct);
        if (run is null)
        {
            return Results.NotFound(new { detail = RunNotFoundMessage });
        }

        var events = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id)
            .OrderBy(e => e.Seq)
            .ToListAsync(ct);
        return Results.Ok(new RunAuditResponse(
            new RunAuditRunMetadata(
                run.Id, run.ChatId, run.UserId, run.Status, run.Model,
                run.CreatedAt, run.StartedAt, run.CompletedAt, run.Error),
            events.Select(e => new RunAuditEvent(
                e.Seq, e.Type, e.CreatedAt, ParseAuditPayload(
                    e.PayloadJson,
                    redactDecisionMessage: isAdmin && run.UserId != user.Id
                        && e.Type == PermissionPromptSuggestionService.ApprovalDecisionType)))
                .ToList()));
    }

    /// <summary>Converte payload persistido em JSON sem executar nem alterar conteúdo.</summary>
    private static JsonElement ParseAuditPayload(
        string payloadJson, bool redactDecisionMessage = false)
    {
        try
        {
            if (!redactDecisionMessage)
            {
                using var doc = JsonDocument.Parse(payloadJson);
                return doc.RootElement.Clone();
            }
            var node = JsonNode.Parse(payloadJson);
            if (node is JsonObject obj && obj.ContainsKey("message"))
            {
                obj["message"] = SecretScrubber.Redacted;
            }
            return node is null
                ? JsonSerializer.SerializeToElement(payloadJson)
                : JsonSerializer.SerializeToElement(node);
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(payloadJson);
        }
    }

    /// <summary>
    /// Polling-fallback do attach (SPEC-20261110-run-stream-polling-
    /// fallback): o mesmo backlog seq-numerado do SSE em JSON curto —
    /// atravessa proxies corporativos que derrubam/bufferizam o stream.
    /// Devolve eventos com seq &gt; <c>lastSeq</c> + status, erro,
    /// <see cref="ChatRun.PartialContent"/> e aprovação/pergunta pendente.
    /// </summary>
    /// <summary>Path + query do polling/attach de eventos da run.</summary>
    internal sealed record RunEventsQuery(string Id, string RunId, int? LastSeq);

    /// <summary>
    /// Obtém os dados de execução eventos de forma assíncrona.
    /// </summary>
    private static async Task<IResult> GetRunEventsAsync(
        [AsParameters] RunEventsQuery q,
        HttpContext http,
        AppDbContext db,
        ChatRunBroadcaster broadcaster,
        ChatRunApprovals approvals,
        CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var run = await db.ChatRuns.AsNoTracking()
            .FirstOrDefaultAsync(
                r => r.Id == q.RunId && r.ChatId == q.Id && r.UserId == user.Id, ct);
        if (run is null)
        {
            return Results.NotFound(new { detail = RunNotFoundMessage });
        }

        var since = q.LastSeq ?? 0;
        var (events, closed) = broadcaster.GetEventsSince(q.RunId, since);
        await RehydratePendingApprovalGatesAsync(run, db, approvals, null, ct);
        var asked = approvals.PendingAsked(q.RunId);
        return Results.Ok(new RunEventsResponse(
            run.Status, closed,
            events.Count > 0 ? events[^1].Seq : since,
            run.PartialContent, run.Error,
            events.Select(e => new RunEventItem(e.Seq, e.Payload)).ToList(),
            asked as RunApprovalAskedEvent,
            asked as RunQuestionAskedEvent));
    }

    /// <summary>
    /// Attach SSE: replay do backlog com seq &gt; <c>lastSeq</c> e depois o
    /// stream vivo até a run fechar. Cada evento sai como
    /// <c>id: {seq}\n{payload}\n\n</c> — o cliente resume por Last-Event-ID.
    /// </summary>
    private static async Task StreamRunAsync(
        string id,
        string runId,
        HttpContext http,
        AppDbContext db,
        ChatRunBroadcaster broadcaster,
        int? lastSeq,
        CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            http.Response.StatusCode = 401;
            return;
        }

        var run = await db.ChatRuns.AsNoTracking()
            .FirstOrDefaultAsync(
                r => r.Id == runId && r.ChatId == id && r.UserId == user.Id, ct);
        if (run is null)
        {
            http.Response.StatusCode = 404;
            return;
        }

        // Last-Event-ID do SSE também conta como checkpoint de replay.
        var since = lastSeq ?? 0;
        if (since == 0
            && http.Request.Headers.TryGetValue("Last-Event-ID", out var lastEventId)
            && int.TryParse(lastEventId, out var parsed))
        {
            since = parsed;
        }

        http.Response.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers.Connection = "keep-alive";
        // Sem isso nginx/traefik bufferizam o SSE — eventos de tool só chegam
        // no fim da run (o usuário "só vê depois de refresh").
        http.Response.Headers["X-Accel-Buffering"] = "no";

        // UTF8Encoding(false): sem BOM — o BOM saía como caractere
        // invisível na primeira linha do SSE.
        await using var writer = new StreamWriter(
            http.Response.Body, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        try
        {
            // Padding inicial (~2KB de comentário): proxies corporativos que
            // bufferizam o corpo só começam a repassar bytes após um
            // threshold — sem isso attach + replay ficam presos no buffer e
            // o watchdog do cliente mata a conexão antes do 1º evento.
            await writer.WriteLineAsync($": pad {new string('x', 2048)}");
            await writer.WriteLineAsync();
            await writer.FlushAsync(ct);

            // Heartbeat `: hb` a cada 10s sem evento: proxies/balanceadores
            // derrubam ou bufferizam SSE ocioso — o comentário mantém o pipe
            // vivo e o cliente re-arma o watchdog de stall (45s ⇒ ~4 beats
            // perdidos antes de re-anexar). Sem heartbeat a UI congela no
            // meio da run e "só atualiza no refresh".
            await using var enumerator = broadcaster
                .SubscribeAsync(runId, since, ct)
                .GetAsyncEnumerator(ct);
            await PumpRunEventsAsync(writer, enumerator, ct);
        }
        catch (OperationCanceledException)
        {
            // Cliente desconectou — normal: a run continua no dispatcher.
        }
        catch (IOException)
        {
            // Disconnect no meio de um write (cliente matou o socket) —
            // idem: a run segue no dispatcher, só o attach morreu.
        }
    }

    /// <summary>Merge do replay/live do broadcaster com o heartbeat
    /// <c>: hb</c> (10s) num único loop <c>WhenAny</c> — escreve cada
    /// evento com <c>id: seq</c> para replay via Last-Event-ID.</summary>
    private static async Task PumpRunEventsAsync(
        StreamWriter writer,
        IAsyncEnumerator<ChatRunBroadcaster.RunEvent> enumerator,
        CancellationToken ct)
    {
        // ValueTask é consumo único — materializa em Task via helpers que
        // o aguardam exatamente uma vez (S5034) antes do WhenAny.
        // PeriodicTimer aceita um único wait pendente: o tick é criado
        // uma vez e só re-armado depois de completar.
        var moveNext = AwaitMoveNextAsync(enumerator);
        var moveNextConsumed = false;
        try
        {
            using var heartbeat = new PeriodicTimer(TimeSpan.FromSeconds(10));
            var tick = AwaitTickAsync(heartbeat, ct);
            while (true)
            {
                var winner = await Task.WhenAny(moveNext, tick);
                if (winner == tick)
                {
                    await tick; // relança OperationCanceledException no disconnect
                    await writer.WriteLineAsync(": hb");
                    await writer.WriteLineAsync();
                    await writer.FlushAsync(ct);
                    tick = AwaitTickAsync(heartbeat, ct);
                    continue;
                }

                moveNextConsumed = true;
                if (!await moveNext)
                {
                    break;
                }
                var evt = enumerator.Current;
                await writer.WriteLineAsync($"id: {evt.Seq}");
                await writer.WriteLineAsync(evt.Payload);
                await writer.WriteLineAsync();
                await writer.FlushAsync(ct);
                moveNext = AwaitMoveNextAsync(enumerator);
                moveNextConsumed = false;
            }
        }
        finally
        {
            // Drena o MoveNext pendente (se ainda não consumido) antes do
            // DisposeAsync do enumerador: dispose com chamada em voo
            // lançava NotSupportedException — um unhandled exception no
            // Kestrel a cada disconnect/stall do cliente.
            if (!moveNextConsumed)
            {
                try
                {
                    await moveNext;
                }
                catch
                {
                    // O wait já completou (cancelado/erro) — só o dreno importa.
                }
            }
        }
    }

    /// <summary>Consome o <see cref="ValueTask{T}"/> de
    /// <see cref="IAsyncEnumerator{T}.MoveNextAsync"/> exatamente uma
    /// vez (S5034) e o expõe como <see cref="Task{T}"/> para o
    /// <see cref="Task.WhenAny(Task[])"/>.</summary>
    private static async Task<bool> AwaitMoveNextAsync(
        IAsyncEnumerator<ChatRunBroadcaster.RunEvent> enumerator) =>
        await enumerator.MoveNextAsync();

    /// <summary>Idem para <see cref="PeriodicTimer.WaitForNextTickAsync(CancellationToken)"/>.</summary>
    private static async Task<bool> AwaitTickAsync(
        PeriodicTimer timer, CancellationToken ct) =>
        await timer.WaitForNextTickAsync(ct);

    /// <summary>Pede a interrupção de uma run ativa.</summary>
    /// <summary>
    /// RF-007 sidekick-orchestration: foreground = preset
    /// <c>approve-mutations</c> (aprovações interativas ao dono);
    /// background = <c>allow-readonly</c> (mutações não aprovadas são
    /// auto-negadas — a run segue autônoma). Atua sobre o chat da run
    /// filha (dispatch), só pelo dono.
    /// </summary>
    private static async Task<IResult> SwitchForegroundAsync(
        string id, string runId, HttpContext http, AppDbContext db,
        bool foreground, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        var run = await db.ChatRuns.AsNoTracking()
            .FirstOrDefaultAsync(
                r => r.Id == runId && r.ChatId == id && r.UserId == user.Id, ct);
        if (run is null)
        {
            return Results.NotFound(new { detail = RunNotFoundMessage });
        }
        var chat = await db.Chats.FirstOrDefaultAsync(c => c.Id == id, ct);
        if (chat is null)
        {
            return Results.NotFound(new { detail = "Chat não encontrado." });
        }
        chat.ApprovalPreset = foreground ? "approve-mutations" : "allow-readonly";
        await db.SaveChangesAsync(ct);
        return Results.Ok(new
        {
            runId,
            mode = foreground ? "foreground" : "background",
            approvalPreset = chat.ApprovalPreset,
        });
    }


    /// <summary>
    /// Interrompe execução de forma assíncrona.
    /// </summary>
    private static async Task<IResult> StopRunAsync(
        string id,
        string runId,
        HttpContext http,
        AppDbContext db,
        ChatRunControlService runControl,
        CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var run = await db.ChatRuns
            .FirstOrDefaultAsync(
                r => r.Id == runId && r.ChatId == id && r.UserId == user.Id, ct);
        if (run is null)
        {
            return Results.NotFound(new { detail = RunNotFoundMessage });
        }

        var stop = await runControl.StopAsync(run, ct);
        return stop == ChatRunStopResult.AlreadyFinished
            ? Results.Conflict(new { detail = $"Run já finalizada ({run.Status})." })
            : Results.Ok(ToResponse(run));
    }

    /// <summary>
    /// Injeta uma mensagem durável na run viva (SPEC-20261010-steer-queue):
    /// <c>mode=steer</c> (default) é promovida na próxima fronteira de rodada
    /// do tool loop; <c>mode=queue</c> só quando a run ficaria ociosa. 202 —
    /// a promoção é assíncrona pelo executor.
    /// </summary>
    private static async Task<IResult> SteerRunAsync(
        string id,
        string runId,
        SteerRunRequest request,
        HttpContext http,
        AppDbContext db,
        CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        if (string.IsNullOrWhiteSpace(request.Message))
        {
            return Results.BadRequest(new { detail = "Mensagem vazia." });
        }
        var mode = request.Mode is "queue" ? "queue" : "steer";

        var run = await db.ChatRuns
            .FirstOrDefaultAsync(
                r => r.Id == runId && r.ChatId == id && r.UserId == user.Id, ct);
        if (run is null)
        {
            return Results.NotFound(new { detail = RunNotFoundMessage });
        }
        if (run.Status is not (ChatRunStatus.Queued or ChatRunStatus.Running
            or ChatRunStatus.Paused))
        {
            return Results.Conflict(new { detail = $"Run já finalizada ({run.Status})." });
        }

        db.ChatRunSteers.Add(new ChatRunSteer
        {
            RunId = run.Id, ChatId = id, Content = request.Message.Trim(),
            Mode = mode, Status = "pending",
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        });
        await db.SaveChangesAsync(ct);
        return Results.Accepted();
    }

    /// <summary>
    /// RF-E1 harness-seams: roster do team do chat — membros, roles, runs
    /// vivas e a task list compartilhada. 404 quando o chat não pertence a
    /// um team.
    /// </summary>
    private static async Task<IResult> GetTeamAsync(
        string id, HttpContext http, AppDbContext db, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var owned = await db.Chats.AsNoTracking()
            .AnyAsync(c => c.Id == id && c.UserId == user.Id, ct);
        if (!owned)
        {
            return Results.NotFound(new { detail = ChatNotFoundMessage });
        }

        var teamId = await TeamService.ResolveTeamIdAsync(db, id, ct);
        if (teamId is null)
        {
            return Results.NotFound(
                new { detail = "Chat não pertence a um agent team." });
        }

        var status = await TeamService.BuildStatusAsync(db, teamId, ct);
        return status is null
            ? Results.NotFound(new { detail = "Team não encontrado." })
            : Results.Ok(status);
    }

    /// <summary>
    /// Suspende uma run ativa (RF-013 chat-agent-parity): queued → vira
    /// paused e o dispatcher pula; running → drena o gate de pausa e o
    /// executor bloqueia no próximo checkpoint. A transição usa
    /// ExecuteUpdate condicional para não correr com o flip queued→running.
    /// </summary>
    private static async Task<IResult> PauseRunAsync(
        string id,
        string runId,
        HttpContext http,
        AppDbContext db,
        ChatRunControlService runControl,
        ChatRunBroadcaster broadcaster,
        CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var run = await db.ChatRuns
            .FirstOrDefaultAsync(
                r => r.Id == runId && r.ChatId == id && r.UserId == user.Id, ct);
        if (run is null)
        {
            return Results.NotFound(new { detail = RunNotFoundMessage });
        }
        var pause = await runControl.PauseAsync(run, ct);
        if (pause == ChatRunPauseResult.InvalidState)
        {
            return Results.Conflict(
                new { detail = $"Run não está ativa ({run.Status})." });
        }
        if (pause == ChatRunPauseResult.Conflict)
        {
            return Results.Conflict(
                new { detail = "Run mudou de estado durante a pausa." });
        }

        broadcaster.Publish(run.Id,
            $"event: status\ndata: {JsonSerializer.Serialize(new RunPhaseEvent("paused", null), JsonOptions)}");
        return Results.Ok(ToResponse(run));
    }

    /// <summary>
    /// Retoma uma run pausada (RF-013): nunca iniciada (StartedAt null)
    /// volta pra fila do dispatcher; já em execução libera o gate — o
    /// executor sai do checkpoint e continua de onde parou.
    /// </summary>
    private static async Task<IResult> ResumeRunAsync(
        string id,
        string runId,
        HttpContext http,
        [AsParameters] ResumeRunDeps deps,
        CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, deps.Db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var run = await deps.Db.ChatRuns
            .FirstOrDefaultAsync(
                r => r.Id == runId && r.ChatId == id && r.UserId == user.Id, ct);
        if (run is null)
        {
            return Results.NotFound(new { detail = RunNotFoundMessage });
        }
        var resume = await deps.RunControl.ResumeAsync(run, ct);
        if (resume == ChatRunResumeResult.InvalidState)
        {
            return Results.Conflict(
                new { detail = $"Run não está pausada ({run.Status})." });
        }
        if (resume == ChatRunResumeResult.Conflict)
        {
            return Results.Conflict(
                new { detail = "Run mudou de estado durante o resume." });
        }

        if (resume == ChatRunResumeResult.Running)
        {
            deps.Broadcaster.Publish(run.Id,
                $"event: status\ndata: {JsonSerializer.Serialize(new RunPhaseEvent("resumed", null), JsonOptions)}");
        }
        return Results.Ok(ToResponse(run));
    }

    /// <summary>
    /// Decisão do dono sobre uma aprovação de tool pendente
    /// (SPEC-20261007-chat-tool-streaming RF-003): <c>approve</c> | <c>deny</c>
    /// + <c>remember</c> opcional (válido só nesta conversa, em memória).
    /// 404 quando a call não está pendente; 410 quando a run já finalizou.
    /// </summary>
    /// <summary>Validações de entrada da decisão de aprovação: usuário
    /// autenticado, decision approve|deny e message com cap de 2KB.</summary>
    private static IResult? ValidateDecisionInput(
        User? user, RunApprovalDecisionRequest request)
    {
        if (user is null)
        {
            return Results.Unauthorized();
        }
        if (request.Decision is not ("approve" or "deny"))
        {
            return Results.BadRequest(new { detail = "decision deve ser approve|deny." });
        }
        if (request.Message is { Length: > 2048 })
        {
            return Results.BadRequest(new { detail = "message deve ter até 2KB." });
        }
        return null;
    }

    /// <summary>Guarda de estado da run para decidir aprovação: 404 sem
    /// run; 410 quando já finalizou (decisão tardia não se aplica).</summary>
    private static IResult? ValidateRunState(ChatRun? run)
    {
        if (run is null)
        {
            return Results.NotFound(new { detail = RunNotFoundMessage });
        }
        if (run.Status is not (ChatRunStatus.Queued or ChatRunStatus.Running
            or ChatRunStatus.Paused))
        {
            return Results.Json(
                new { detail = $"Run já finalizada ({run.Status})." },
                statusCode: StatusCodes.Status410Gone);
        }
        return null;
    }

    private static async Task<IResult> DecideApprovalAsync(
        string id,
        string runId,
        string callId,
        RunApprovalDecisionRequest request,
        HttpContext http,
        [AsParameters] ApprovalDeps deps,
        CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, deps.Db, ct);
        if (ValidateDecisionInput(user, request) is { } inputFail)
        {
            return inputFail;
        }

        var run = await deps.Db.ChatRuns.AsNoTracking()
            .FirstOrDefaultAsync(
                r => r.Id == runId && r.ChatId == id && r.UserId == user!.Id, ct);
        if (ValidateRunState(run) is { } stateFail)
        {
            return stateFail;
        }

        var approved = request.Decision == "approve";
        await RehydratePendingApprovalGatesAsync(
            run!, deps.Db, deps.Approvals, callId, ct);
        var pending = await deps.Approvals.PendingInfoAsync(run!.Id, callId);
        var canRemember = pending?.CanRemember != false;
        var effectiveRemember = request.Remember && canRemember;
        var effectiveRememberPersist = request.RememberPersist && canRemember;
        // "Sempre para esta tool" (SPEC-20261013-approval-tiers RF-004):
        // grava override persistente allow para o usuário, além do
        // remember da sessão resolvido abaixo.
        if (approved && effectiveRememberPersist && pending is { } persistInfo)
        {
            await deps.ToolOverrides.MergeAsync(user!.Id,
                new Dictionary<string, string?>
                { [PermissionRuleset.BuiltinName(persistInfo.ToolName)] = "allow" }, ct);
        }
        // "Sempre" (SPEC-20261018-permissions-v2 RF-002): grava a
        // SavedApproval durável por (userId, workdir, tool, argPattern) —
        // approve → allow, deny → deny (rejeição durável revogável).
        if (effectiveRemember)
        {
            await PersistSavedApprovalAsync(deps, user!, run, callId, approved, ct);
        }
        // A mensagem vai mesmo em approve: no ask_user a resposta do dono
        // é justamente decision=approve + message (RF-005); numa aprovação
        // comum, message em approve é ignorada pelo gate.
        // Resolve o workdir antes de consumir a pendência, ainda com o ct da
        // request; o append pós-resolve usa None para uma desconexão do
        // cliente não transformar uma decisão já aplicada em erro sem auditoria.
        string? decisionWorkdir = null;
        if (pending is not null)
        {
            try
            {
                decisionWorkdir = await deps.Repos.ResolveWorkdirAsync(
                    user!.Id, run.ChatId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A auditoria é best-effort como os demais eventos duráveis:
                // falha ao materializar/resolver workspace não pode impedir
                // uma decisão de segurança já solicitada pelo runtime.
                deps.Logger.LogWarning(ex,
                    "Workdir da aprovação {CallId} na run {RunId} não resolveu.",
                    callId, run.Id);
                decisionWorkdir = null;
            }
        }
        if (!deps.Approvals.Resolve(
                run.Id, run.ChatId, callId, approved, effectiveRemember,
                request.Message))
        {
            return Results.NotFound(new { detail = "Aprovação não está pendente." });
        }

        // SPEC-20261218-fewer-permission-prompts RF-001: só depois de uma
        // pendência real ser resolvida, persistimos metadados estruturais da
        // decisão. Arguments/conteúdo nunca entram no payload — o evento é a
        // base read-only das sugestões de regras estreitas.
        if (pending is { } info)
        {
            var tool = PermissionRuleset.BuiltinName(info.ToolName);
            var action = PermissionRuleEvaluator.ActionOf(info.ToolName);
            var payload = new Dictionary<string, object?>
            {
                ["callId"] = callId,
                ["tool"] = tool,
                ["argPattern"] = info.ArgPattern,
                ["approved"] = approved,
                ["remember"] = effectiveRemember,
                ["rememberPersist"] = effectiveRememberPersist,
                ["workdir"] = decisionWorkdir,
                ["action"] = action,
                ["resource"] = $"{tool}:{info.ArgPattern}",
            };
            // RF-003 SPEC-20261226: somente gates cujo output semântico é a
            // resposta precisam persistir message; aprovação comum continua
            // estrutural e sem nota do dono.
            if (info.Gate is "ask_user" or "plan_exit")
            {
                payload["message"] = request.Message;
            }
            await deps.Events.AppendAsync(
                run.Id,
                PermissionPromptSuggestionService.ApprovalDecisionType,
                payload, CancellationToken.None);
        }
        return Results.Ok(new StatusResponse(true));
    }

    /// <summary>
    /// Reidrata pendências ainda abertas a partir dos eventos duráveis após
    /// perda de memória do processo. O parser conservador falha fechado:
    /// fatos legados/corrompidos ou já fechados nunca viram pendência.
    /// </summary>
    private static async Task RehydratePendingApprovalGatesAsync(
        ChatRun run, AppDbContext db, ChatRunApprovals approvals,
        string? callId, CancellationToken ct)
    {
        if (run.Status is not (ChatRunStatus.Queued or ChatRunStatus.Running
            or ChatRunStatus.Paused))
        {
            return;
        }
        if (approvals.HasRehydrationScan(run.Id))
        {
            return;
        }
        var durableEvents = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id
                && (e.Type == RunEventWriter.Types.ApprovalGateOpened
                    || e.Type == PermissionPromptSuggestionService.ApprovalDecisionType
                    || e.Type == RunEventWriter.Types.ToolExecutionStarted
                    || e.Type == RunEventWriter.Types.ToolResult))
            .OrderBy(e => e.Seq)
            .ToListAsync(ct);
        IEnumerable<ApprovalGateOpen> gates = callId is null
            ? ApprovalGateRecovery.PendingGates(durableEvents)
            : ApprovalGateRecovery.PendingGate(durableEvents, callId) is { } one
                ? [one]
                : [];
        foreach (var gate in gates)
        {
            if (ApprovalGateRecovery.AskedPayload(gate) is not { } asked)
            {
                continue;
            }
            approvals.TryRehydrate(
                run.Id, run.ChatId, gate.CallId, gate.ToolName,
                gate.ArgPattern, asked,
                gate.CanRemember, gate.Gate, gate.CreatedAt);
        }
        approvals.MarkRehydrationScan(run.Id);
    }

    /// <summary>RF-002 "Sempre": upsert da SavedApproval durável por
    /// (userId, workdir, tool, argPattern) — approve → allow, deny → deny.</summary>
    private static async Task PersistSavedApprovalAsync(
        ApprovalDeps deps, User user, ChatRun run, string callId,
        bool approved, CancellationToken ct)
    {
        var pending = await deps.Approvals.PendingInfoAsync(run.Id, callId);
        if (pending is not { } info)
        {
            return;
        }
        var workdir = await deps.Repos.ResolveWorkdirAsync(
            user.Id, run.ChatId, ct);
        var existing = await deps.Db.SavedApprovals
            .FirstOrDefaultAsync(s => s.UserId == user.Id
                && s.Workdir == workdir && s.Tool == info.ToolName
                && s.ArgPattern == info.ArgPattern, ct);
        if (existing is null)
        {
            deps.Db.SavedApprovals.Add(new SavedApproval
            {
                UserId = user.Id,
                Workdir = workdir,
                Tool = info.ToolName,
                ArgPattern = info.ArgPattern,
                Decision = approved ? "allow" : "deny",
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            });
        }
        else
        {
            existing.Decision = approved ? "allow" : "deny";
        }
        await deps.Db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Snapshot git do workspace do chat (RF-018): branch, numstat
    /// agregado e unified diff de <c>HEAD</c> — alimenta a git bar do
    /// header e a aba Changes do painel. <c>Git=false</c> quando o
    /// workdir não é repo (ou git ausente) — o cliente cai pro agregado
    /// de diffs das tools <c>file_*</c>.
    /// </summary>
    private static async Task<IResult> GetRunDiffAsync(
        string id,
        string runId,
        HttpContext http,
        [AsParameters] RunDiffDeps deps,
        CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, deps.Db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var exists = await deps.Db.ChatRuns.AsNoTracking()
            .AnyAsync(r => r.Id == runId && r.ChatId == id && r.UserId == user.Id, ct);
        if (!exists)
        {
            return Results.NotFound(new { detail = RunNotFoundMessage });
        }

        // Com repo vinculado o snapshot sai do checkout do repo; numa run
        // isolada (Workspace:RunIsolation=worktree, E16 S9) sai do worktree.
        // A base do diff é a branch do binding (origin/{branch}) — cobre
        // commits do agente + working tree (SPEC-20261017 RF-001).
        var (binding, _) = await deps.Repos.ResolveBindingAsync(user.Id, id, ct);
        var baseRef = binding is not null ? $"origin/{binding.Branch}" : null;
        var mainWorkdir = await deps.Repos.ResolveWorkdirAsync(user.Id, id, ct);
        var isolated = deps.Worktrees.ResolveIsolated(user.Id, runId);
        var workdir = isolated ?? mainWorkdir;
        var info = await WorkspaceGitService.GetInfoAsync(workdir, ct, baseRef);
        return Results.Ok(new WorkspaceGitResponse(
            info.IsRepo, info.Branch, info.Added, info.Removed,
            info.Files.Select(f => new WorkspaceGitFileResponse(
                f.Path, f.Added, f.Removed, f.Status, f.OldPath)).ToList(),
            info.Diff, info.DiffTruncated,
            Worktree: isolated is not null,
            BaseRef: info.BaseRef, BaseSha: info.BaseSha));
    }

    /// <summary>
    /// Converte o modelo interno no contrato de resposta.
    /// </summary>
    private static ChatRunResponse ToResponse(ChatRun run) => new(
        run.Id, run.ChatId, run.Status, run.Model,
        run.PartialContent, run.Error,
        run.CreatedAt, run.StartedAt, run.CompletedAt, run.ParentRunId,
        ParseMeta(run.MetaJson));

    /// <summary>MetaJson → elemento (null quando ausente/corrompido).</summary>
    private static JsonElement? ParseMeta(string? metaJson)
    {
        if (string.IsNullOrEmpty(metaJson))
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<JsonElement>(metaJson, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Ids de anexo persistidos na mensagem (FilesJson → FileIds; null/ausente → null).</summary>
    private static List<string>? ParseFileIds(string? filesJson)
    {
        if (string.IsNullOrEmpty(filesJson))
        {
            return null;
        }
        try
        {
            var files = JsonSerializer.Deserialize<List<ChatMessageFileModel>>(
                filesJson, JsonOptions);
            return files is { Count: > 0 } ? files.Select(f => f.Id).ToList() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Bundle DI do enqueue de run — compartilhado com o JSON-RPC
    /// <c>runs.start</c> (S107).</summary>
    /// <summary>
    /// Retry de run terminal (SPEC-20261228-subagent-parallel-workspace
    /// §5.5): permitido apenas em failed/stopped/interrupted — cria nova
    /// run na mesma chat com o mesmo ParentRunId da original, preservando
    /// model/tools/schema/params do request original e reconstruindo as
    /// mensagens do histórico atual da child chat (caminho leaf→raiz
    /// filtrado por boundaries). <c>retryOfRunId</c> fica derivável na
    /// metadata estrutural da nova run.
    /// </summary>
    private static async Task<IResult> RetryRunAsync(
        string id, string runId, HttpContext http,
        [AsParameters] EnqueueRunDeps deps, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, deps.Db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var chat = await deps.Db.Chats.Include(c => c.Messages)
            .FirstOrDefaultAsync(c => c.Id == id && c.UserId == user.Id, ct);
        if (chat is null)
        {
            return Results.NotFound(new { detail = ChatNotFoundMessage });
        }

        var original = await deps.Db.ChatRuns
            .FirstOrDefaultAsync(r => r.Id == runId && r.ChatId == id, ct);
        if (original is null)
        {
            return Results.NotFound(new { detail = "Run não encontrada." });
        }
        if (original.Status is not (ChatRunStatus.Failed
            or ChatRunStatus.Stopped or ChatRunStatus.Interrupted))
        {
            // Run não terminal: retry de run viva duplicaria trabalho —
            // 409 com o estado atual para o cliente decidir (§5.5).
            return Results.Conflict(new
            {
                detail = "Retry só é permitido em run terminal (failed/stopped/interrupted).",
                error_code = "run_not_terminal",
                status = original.Status,
            });
        }

        // Retry concorrente inválido: já existe run ativa nesta chat —
        // duas execuções paralelas na mesma child corromperiam o histórico.
        var hasActive = await deps.Db.ChatRuns.AnyAsync(
            r => r.ChatId == id && r.Id != original.Id
                && (r.Status == ChatRunStatus.Queued
                    || r.Status == ChatRunStatus.Running
                    || r.Status == ChatRunStatus.Paused), ct);
        if (hasActive)
        {
            return Results.Conflict(new
            {
                detail = "Já existe uma run ativa nesta chat.",
                error_code = "run_active_conflict",
            });
        }

        // Gate de budget — mesma defesa do enqueue normal (RF-002/004).
        var gate = await deps.Budgets.CheckStartAsync(user.Id, original.Model, ct);
        if (!gate.Allowed)
        {
            return Results.Json(
                new { detail = gate.Detail, error_code = gate.Code },
                statusCode: 429);
        }

        // Mensagens reconstruídas do histórico ATUAL da child (§5.5) —
        // params/tools/schema vêm do request original, que é a fonte dos
        // constraints por-run (sem ampliar permissões).
        var completionRequest = await RebuildRetryCompletionRequestAsync(deps, chat, original, ct);

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var run = new ChatRun
        {
            ChatId = chat.Id,
            UserId = user.Id,
            Model = original.Model,
            RequestJson = completionRequest,
            ParentRunId = original.ParentRunId,
            CreatedAt = now,
            // Metadata estrutural: copia o contrato de output (schema) e as
            // constraints de isolamento da original — nunca usage obsoleto —
            // e registra a linhagem retryOfRunId.
            MetaJson = BuildRetryMetaJson(original),
        };
        deps.Db.ChatRuns.Add(run);
        await deps.Db.SaveChangesAsync(ct);

        if (!deps.Dispatcher.Enqueue(run.Id))
        {
            return Results.Json(
                new { detail = "Fila de runs cheia — tente novamente em instantes." },
                statusCode: 429);
        }
        return Results.Accepted(value: ToResponse(run));
    }

    /// <summary>Reconstrói o completion request do retry: mensagens do
    /// histórico atual (leaf→raiz filtrado por boundaries), demais campos
    /// preservados do RequestJson original — tolerante a payload
    /// corrompido (cai no mínimo model+histórico).</summary>
    private static async Task<string> RebuildRetryCompletionRequestAsync(
        EnqueueRunDeps deps, Chat chat, ChatRun original, CancellationToken ct)
    {
        var path = BranchService.WalkPath(chat);
        var visible = await deps.Boundaries.FilterAsync(chat.Id, path, ct);
        var history = visible
            .Select(m => new ChatCompletionMessage(
                m.Role, m.Content, m.ToolCallId, m.ToolCallsJson,
                FileIds: ParseFileIds(m.FilesJson)))
            .ToList();

        ChatCompletionRequest? previous = null;
        try
        {
            previous = JsonSerializer.Deserialize<ChatCompletionRequest>(
                original.RequestJson, JsonOptions);
        }
        catch (JsonException)
        {
            // RequestJson corrompido — cai no mínimo abaixo.
        }
        var rebuilt = previous is null
            ? new ChatCompletionRequest(original.Model, history, Stream: true)
            : previous with { Messages = history };
        return JsonSerializer.Serialize(rebuilt, JsonOptions);
    }

    /// <summary>Metadata estrutural da run de retry: contrato de output e
    /// isolamento copiados da original (sem usage), mais retryOfRunId.</summary>
    private static string BuildRetryMetaJson(ChatRun original)
    {
        var meta = new Dictionary<string, object?>
        {
            ["retryOfRunId"] = original.Id,
        };
        try
        {
            if (!string.IsNullOrWhiteSpace(original.MetaJson))
            {
                using var doc = JsonDocument.Parse(original.MetaJson);
                // Chaves reais do MetaJson: contrato de output
                // (StructuredOutput) + matriz de isolamento do subagente.
                foreach (var key in new[] { "structuredOutputContract", "subagentIsolation" })
                {
                    if (doc.RootElement.TryGetProperty(key, out var value))
                    {
                        meta[key] = JsonSerializer.Deserialize<object>(
                            value.GetRawText(), JsonOptions);
                    }
                }
            }
        }
        catch (JsonException)
        {
            // MetaJson corrompido não bloqueia o retry — a linhagem basta.
        }
        return JsonSerializer.Serialize(meta, JsonOptions);
    }

    internal sealed record EnqueueRunDeps(
        AppDbContext Db, ChatRunDispatcher Dispatcher,
        ContextBoundaryService Boundaries, BranchService Branches,
        WorkspaceRepoService Repos, RepoCommandService Commands,
        AgentDefinitionService AgentDefs, ConfigService Config,
        BuiltinToolRegistry Builtins,
        BudgetPolicyService Budgets, LifecycleHookService Hooks);

    /// <summary>Bundle DI do resume de run (S107).</summary>
    internal sealed record ResumeRunDeps(
        AppDbContext Db, ChatRunControlService RunControl,
        ChatRunBroadcaster Broadcaster);

    /// <summary>Bundle DI da decisão de aprovação (S107).</summary>
    internal sealed record ApprovalDeps(
        AppDbContext Db, ChatRunApprovals Approvals,
        ToolApprovalOverrideService ToolOverrides,
        WorkspaceRepoService Repos, RunEventWriter Events,
        ILogger<Program> Logger);

    /// <summary>Bundle DI do diff da run (S107).</summary>
    internal sealed record RunDiffDeps(
        AppDbContext Db, WorkspaceRepoService Repos,
        WorktreeService Worktrees);
}
