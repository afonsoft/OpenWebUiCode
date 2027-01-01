using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Application.Interfaces;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// <c>builtin:delegate_task</c> — delega uma subtarefa a uma run filha
/// (SPEC-20261007-chat-agent-parity RF-016, padrão <c>task</c> do opencode /
/// child session do Devin): cria um chat próprio do usuário com o prompt
/// delegado, enfileira a run (histórico isolado herdando modelo, tools —
/// menos o próprio delegate, para impedir recursão — e preset do chat pai)
/// e aguarda o término até <see cref="TimeoutSeconds"/>; o resultado volta
/// ao transcript do pai como tool_result com o link do chat filho.
/// Um chat separado é necessário: o dispatcher serializa runs por chat —
/// um filho no mesmo chat só executaria depois que o pai terminasse,
/// enquanto o pai o aguarda (deadlock).
/// <para>
/// SPEC-20261010-async-delegate: <c>wait=false</c> retorna imediatamente
/// com <c>childRunId</c> — a run filha continua server-side e o pai
/// colhe o resultado depois via <c>builtin:run_result</c> (paralelismo
/// real entre subtarefas). A profundidade é derivada da cadeia
/// <see cref="ChatRun.ParentRunId"/>: runs com profundidade ≥
/// <see cref="MaxDepth"/> perdem a tool <c>delegate_task</c> (sub-agents
/// encadeados até 3 níveis, estilo opencode-web).
/// </para>
/// </summary>
public sealed class DelegateTaskBuiltinTool(
    IServiceScopeFactory scopeFactory,
    IChatRunDispatcher dispatcher,
    RunEventWriter? events = null) : IBuiltinChatTool
{
    private const string SubagentFresh = "fresh";
    /// <summary>Tempo máximo de espera pela run filha (SPEC: 5min).</summary>
    private const int TimeoutSeconds = 300;

    /// <summary>Teto do transcript do pai injetado no fork
    /// (SPEC-20261103-subagent-fork RF-001): os mais recentes ganham o
    /// orçamento — summaries de compactação sempre entram.</summary>
    private const int MaxForkTranscriptChars = 60_000;

    /// <summary>Intervalo entre polls de status da run filha.</summary>
    private const int PollMs = 1500;

    /// <summary>
    /// Profundidade máxima da cadeia de delegação (SPEC-20261010-async-delegate):
    /// depth 0 = run raiz; filhos a partir de <see cref="MaxDepth"/> não herdam
    /// a tool <c>delegate_task</c>. Derivada caminhando <see cref="ChatRun.ParentRunId"/>
    /// — sem coluna nova no schema.
    /// </summary>
    private const int MaxDepth = SubagentIsolationMatrix.MaxDepth;

    /// <summary>Caps de entrada/saída.</summary>
    private const int MaxPromptChars = 4000;
    private const int MaxContextChars = 2000;
    private const int MaxResultChars = 6000;
    private const int MaxTitleChars = 60;

    /// <inheritdoc />
    public string Name => "delegate_task";

    /// <inheritdoc />
    /// <remarks>
    /// Auto-parallel (plano P1.15, omp <c>auto-parallel</c>): calls
    /// <c>delegate_task</c> contíguas num round executam em paralelo
    /// (cap <c>BuiltinTools:MaxParallel</c>) — cada filha roda em run
    /// própria e isolada; o merge é sequencial na ordem das calls.
    /// </remarks>
    public bool SafeInParallel => true;

    /// <inheritdoc />
    public string Description =>
        "Delegate to a child agent — call for parallel work. "
            + "Never delegate understanding: include file paths, line numbers "
            + "and what to change — don't write 'based on your findings'. "
            + "Set wait=false to run in background and collect later via "
            + "builtin_run_result. subagent_type='fork' inherits this "
            + "conversation's context (its tool output still stays out of "
            + "your transcript); 'fork-background' is fork + wait=false.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "prompt": {
              "type": "string",
              "description": "Complete, self-contained instruction for the subtask (the child cannot see this conversation)."
            },
            "context": {
              "type": "string",
              "description": "Optional extra context (paths, decisions, constraints) appended to the prompt."
            },
            "output_schema": {
              "type": "object",
              "description": "Optional JSON Schema object for the child final answer. The child is instructed to return only JSON; the result is validated and exposed as structured_output."
            },
            "schema_mode": {
              "type": "string",
              "enum": ["permissive", "strict"],
              "description": "permissive (default): after one failed corrective retry, return the original text with a structured warning. strict: return an objective validation error instead."
            },
            "model": {
              "type": "string",
              "description": "Optional per-dispatch model ref overriding inheritance for this child run. fusion:/chain:/adaptive: refs are accepted."
            },
            "effort": {
              "type": "string",
              "description": "Optional per-dispatch reasoning effort: low, medium, high, xhigh or max. Applies only when the effective plain model exposes that effort through model-variant capability metadata."
            },
            "wait": {
              "type": "boolean",
              "description": "true (default): block until the child finishes. false: return childRunId immediately — collect later with builtin_run_result."
            },
            "repo": {
              "type": "string",
              "description": "Optional 'owner/repo' slug — bind the child chat to this repo instead of inheriting the parent's binding (sub-agent on another repository)."
            },
            "branch": {
              "type": "string",
              "description": "Optional branch for 'repo' (default 'main')."
            },
            "clone_url": {
              "type": "string",
              "description": "Optional clone URL override for 'repo' (default https://github.com/<repo>.git)."
            },
            "persona": {
              "type": "string",
              "description": "Optional persona: name or id of an active workspace Skill whose instructions become the sub-agent's system prompt (e.g. 'reviewer', 'tester')."
            },
            "agent": {
              "type": "string",
              "description": "Optional declarative agent name (see builtin_agent_catalog): applies its system prompt, model and tool allowlist to the child run. 'ext:{id}' delegates to an external agent CLI (claude, codex, devin, gemini, opencode) instead of a child run."
            },
            "merge": {
              "type": "boolean",
              "description": "true: auto-merge the child's worktree into the workspace when it completes (wait=true only; with wait=false the parent reviews via builtin_worktree_diff and merges via builtin_worktree_merge)."
            },
            "team": {
              "type": "boolean",
              "description": "true: the child joins the caller's agent team (durable roster via builtin_team_status/team_task/team_message). Creates the team on first use."
            },
            "resume_chat_id": {
              "type": "string",
              "description": "Resume an existing child chat (continuable sub-agent) instead of creating a new one — the prompt is appended and a new run enqueued there."
            },
            "persistent": {
              "type": "boolean",
              "description": "true: reuse one child chat across dispatches of this parent run — the sidekick keeps memory between handoffs (requires/ generates sidekick_id; serialized per sidekick). Not valid for ext:* agents."
            },
            "sidekick_id": {
              "type": "string",
              "description": "Stable id of the persistent sidekick within this parent run (auto-generated when persistent:true and omitted)."
            },
            "subagent_type": {
              "type": "string",
              "enum": ["fresh", "fork", "fork-background"],
              "description": "fresh (default): zero-context child. fork: the child inherits this conversation's transcript minus tool output — multi-step work that continues your reasoning. fork-background: fork + wait=false. Not valid with persistent/resume_chat_id/ext:*. Forks cannot create forks — a fork calling fork gets denied."
            }
          },
          "required": ["prompt"]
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
        var (validated, validationError) = ValidateDelegationArgs(args);
        if (validationError is not null)
        {
            return validationError;
        }
        var (prompt, modelArg, effortArg, fullPrompt, subagentType, outputContract) = validated!;

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        // SPEC-20261010-delegate-persona: persona = slug (Name ou Id) de uma
        // Skill ativa do usuário — o conteúdo vira system prompt do filho.
        var (personaSkill, personaError) = await ResolvePersonaAsync(db, context, args, ct);
        if (personaError is not null)
        {
            return personaError;
        }

        // SPEC-20261014-agent-definitions RF-003: `agent` referencia uma
        // definição declarativa do catálogo (built-in < admin < user <
        // workspace opt-in). Sub-agentes só podem delegar para nomes da
        // sua allowlist `spawns` (kv gravada no nascimento da run).
        var config = scope.ServiceProvider.GetRequiredService<ConfigService>();
        var agentName = ReadString(args, "agent", 200)?.Trim();

        // SPEC-20261016-external-agent-registry RF-005: agent:"ext:{id}"
        // executa o CLI externo headless (confined ao workdir, tier Exec já
        // coberto pelo gate da tool) — sem run filha.
        if (agentName?.StartsWith("ext:", StringComparison.OrdinalIgnoreCase) == true)
        {
            return await RunExternalAgentDispatchAsync(
                new ExtAgentDispatch(scope, config, context, agentName,
                    modelArg, effortArg, subagentType, fullPrompt), ct);
        }

        return await RouteDispatchAsync(
            new DispatchRoute(args, scope, db, config, context, agentName,
                personaSkill, prompt, fullPrompt, subagentType,
                outputContract), ct);
    }

    /// <summary>RF-005 external-agent-registry: valida as restrições de
    /// agentes ext:* (sem model/effort nem fork, gate de spawns) e executa
    /// o CLI externo headless confinado ao workdir.</summary>
    private sealed record ExtAgentDispatch(
        IServiceScope Scope, ConfigService Config, BuiltinToolContext Context,
        string AgentName, string? ModelArg, string? EffortArg,
        string SubagentType, string FullPrompt);

    private static async Task<BuiltinToolResult> RunExternalAgentDispatchAsync(
        ExtAgentDispatch input, CancellationToken ct)
    {
        var (scope, config, context, agentName, modelArg, effortArg,
            subagentType, fullPrompt) = input;
        if (modelArg is not null || effortArg is not null)
        {
            return new BuiltinToolResult(
                "delegate_override_ext_unsupported: model/effort não se "
                    + "aplicam a agentes ext:* porque não há run filha.");
        }
        if (subagentType != SubagentFresh)
        {
            return new BuiltinToolResult(
                "subagent_type 'fork' não se aplica a agentes ext:* "
                    + "(não há run filha para herdar contexto).");
        }
        var (gateError, allowedCsv) = await CheckSpawnGateAsync(
            config, context, agentName, ct);
        if (gateError is not null)
        {
            return gateError;
        }
        if (!SpawnAllows(allowedCsv, agentName))
        {
            return new BuiltinToolResult(
                $"Este sub-agente só pode delegar para: {allowedCsv}. "
                    + $"'{agentName}' não está na allowlist spawns.");
        }
        return await RunExternalAgentAsync(
            scope, agentName["ext:".Length..], fullPrompt, context, ct);
    }

    /// <summary>Valida e normaliza os argumentos escalar/contrato da
    /// delegação antes de qualquer chat/run filho ser criado.</summary>
    private static (DelegationArgs? Args, BuiltinToolResult? Error) ValidateDelegationArgs(
        JsonElement args)
    {
        var prompt = ReadString(args, "prompt", MaxPromptChars);
        if (string.IsNullOrWhiteSpace(prompt))
        {
            return (null, new BuiltinToolResult("Parâmetro 'prompt' é obrigatório."));
        }

        var modelArg = ReadString(args, "model", MaxModelRefChars + 1);
        if (modelArg is not null && !IsValidDirectModelRef(modelArg))
        {
            return (null, new BuiltinToolResult(
                "delegate_model_invalid: model deve ser uma ref sem "
                    + "whitespace/control, sem prefixo role: e com até 256 chars."));
        }

        var rawEffort = ReadString(args, "effort", int.MaxValue);
        string? effortArg = null;
        if (rawEffort is not null)
        {
            effortArg = rawEffort.Trim().ToLowerInvariant();
            if (!ValidEfforts.Contains(effortArg))
            {
                return (null, new BuiltinToolResult(
                    "delegate_effort_invalid: effort inválido — use "
                        + "low, medium, high, xhigh ou max."));
            }
        }

        var fullPrompt = BuildFullPrompt(args, prompt);

        // SPEC-20261204-structured-subagent-output RF-001/RF-002: schema
        // inválido falha antes de criar qualquer chat/run filho; schema
        // válido vira contrato explícito no prompt e no MetaJson da run.
        if (!StructuredOutput.TryReadContract(args, out var outputContract, out var schemaError))
        {
            return (null, new BuiltinToolResult(schemaError!));
        }
        if (outputContract is not null)
        {
            fullPrompt += StructuredOutput.BuildPromptContract(outputContract.SchemaJson);
        }

        // SPEC-20261103-subagent-fork RF-001: `subagent_type` escolhe o
        // modo do filho — fresh (default, comportamento atual), fork
        // (herda o transcript do pai) ou fork-background (fork + wait=false).
        var subagentType = ReadString(args, "subagent_type", 30)
            ?.Trim().ToLowerInvariant() ?? SubagentFresh;
        if (!SubagentIsolationMatrix.IsPublicSpawnType(subagentType))
        {
            return (null, new BuiltinToolResult(
                $"subagent_type '{subagentType}' inválido — use "
                    + "fresh, fork ou fork-background."));
        }

        return (new DelegationArgs(
            prompt, modelArg, effortArg, fullPrompt, subagentType, outputContract), null);
    }

    private sealed record DelegationArgs(
        string Prompt, string? ModelArg, string? EffortArg, string FullPrompt,
        string SubagentType, StructuredOutputContract? OutputContract);

    /// <summary>
    /// Constrói completo prompt.
    /// </summary>
    private static string BuildFullPrompt(JsonElement args, string prompt)
    {
        var extra = ReadString(args, "context", MaxContextChars);
        return string.IsNullOrWhiteSpace(extra)
            ? prompt
            : $"{prompt}\n\nContexto adicional:\n{extra}";
    }

    /// <summary>Gate de spawn → resolução do agente → run pai → rota de
    /// dispatch (sidekick persistente, resume ou one-shot).</summary>
    private async Task<BuiltinToolResult> RouteDispatchAsync(
        DispatchRoute r, CancellationToken ct)
    {
        var (gateError, allowedCsv) = await CheckSpawnGateAsync(
            r.Config, r.Context, r.AgentName, ct);
        if (gateError is not null)
        {
            return gateError;
        }

        var (agent, agentError) = await ResolveAgentAsync(
            r.Scope, r.Context, r.AgentName, allowedCsv, r.PersonaSkill, ct);
        if (agentError is not null)
        {
            return agentError;
        }

        var parentRun = r.Context.RunId is { } parentId
            ? await r.Db.ChatRuns.AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == parentId, ct)
            : null;
        if (parentRun is null)
        {
            return new BuiltinToolResult(
                "delegate_task só pode ser chamada dentro de uma run de chat.");
        }

        var flags = ParseDispatchFlags(r.Args);

        if (allowedCsv is not null && flags.ResumeChatId is not null)
        {
            // `resume` reusa o ToolIdsJson do chat alvo; numa run com
            // allowlist spawns isso descartaria a allowlist do agente
            // declarado. Sidekicks persistentes continuam disponíveis —
            // o primeiro dispatch deles passa pelo filtro do agente.
            return new BuiltinToolResult(
                "resume_chat_id não é permitido em uma run com allowlist "
                    + $"spawns ({allowedCsv}) — use persistent:true ou um "
                    + "novo dispatch com o agente declarado.");
        }

        var forkGuard = await CheckForkGuardAsync(r, flags, ct);
        if (forkGuard is not null)
        {
            return forkGuard;
        }

        if (flags.Persistent)
        {
            return await PersistentSidekickDispatchAsync(
                new SidekickDispatch(r.Args, r.Config, agent, r.PersonaSkill,
                    r.Prompt, r.FullPrompt, flags.WaitExplicit, flags.AutoMerge,
                    flags.JoinTeam, r.Scope, r.Db, r.Context, parentRun), ct);
        }
        if (flags.ResumeChatId is not null)
        {
            return await ResumeInExistingChatAsync(
                new ResumeRequest(r.Args, r.Scope, r.Db, r.Context, parentRun,
                    flags.ResumeChatId, r.FullPrompt, flags.WaitExplicit ?? true,
                    flags.JoinTeam, r.OutputContract), ct);
        }

        var dispatch = await CreateDispatchAsync(
            new DispatchRequest(r.Args, r.Config, agent, r.FullPrompt,
                flags.WaitExplicit, flags.AutoMerge, flags.JoinTeam,
                r.PersonaSkill?.Content, r.Prompt, r.SubagentType,
                flags.Persistent),
            r.Scope, r.Db, r.Context, parentRun, ct);
        return dispatch.Result;
    }

    /// <summary>Flags booleanos de dispatch lidos dos args (S3776).</summary>
    private sealed record DispatchFlags(
        bool? WaitExplicit, bool AutoMerge, bool JoinTeam,
        string? ResumeChatId, bool Persistent);

    /// <summary>Extrai wait/merge/team/resume_chat_id/persistent dos args.</summary>
    private static DispatchFlags ParseDispatchFlags(JsonElement args)
    {
        var waitExplicit = args.TryGetProperty("wait", out var waitEl)
            ? waitEl.ValueKind == JsonValueKind.True
            : (bool?)null;
        var autoMerge = args.TryGetProperty("merge", out var mergeEl)
            && mergeEl.ValueKind == JsonValueKind.True;
        // SPEC-20261021-harness-seams RF-E1: `team` junta o filho ao team
        // do chamador (roster durável); `resume_chat_id` reutiliza um chat
        // filho existente — subagente continuável em vez de one-shot.
        var joinTeam = args.TryGetProperty("team", out var teamEl)
            && teamEl.ValueKind == JsonValueKind.True;
        var resumeChatId = args.TryGetProperty("resume_chat_id", out var resumeEl)
            && resumeEl.ValueKind == JsonValueKind.String
                ? resumeEl.GetString() : null;
        // SPEC-20261031-sidekick-orchestration RF-002: `persistent:true`
        // reutiliza o chat filho do sidekick entre dispatches do mesmo pai.
        var persistent = args.TryGetProperty("persistent", out var persEl)
            && persEl.ValueKind == JsonValueKind.True;
        return new DispatchFlags(
            waitExplicit, autoMerge, joinTeam, resumeChatId, persistent);
    }

    /// <summary>SPEC-20261103-subagent-fork RF-003/RF-005: flag global
    /// desligada → denial claro; run nascida de fork não cria outro fork;
    /// fork não combina com persistent/resume (S3776).</summary>
    private static async Task<BuiltinToolResult?> CheckForkGuardAsync(
        DispatchRoute r, DispatchFlags flags, CancellationToken ct)
    {
        var profile = SubagentIsolationMatrix.Get(r.SubagentType);
        if (profile.ContextInheritance != "filtered-parent-transcript")
        {
            return null;
        }
        if (!await r.Config.GetAsync("agent:subagent_fork", true, ct))
        {
            return new BuiltinToolResult(
                "subagent_type 'fork' está desabilitado "
                    + "(agent:subagent_fork=false).");
        }
        if (!profile.CanSpawnSameKind
            && await r.Config.GetAsync<bool?>(
                $"r:{r.Context.RunId}:agent.fork", null, ct) == true)
        {
            return new BuiltinToolResult(
                "forks cannot create forks — execute directly; "
                    + "do not re-delegate.");
        }
        if (flags.Persistent || flags.ResumeChatId is not null)
        {
            return new BuiltinToolResult(
                "subagent_type 'fork' não combina com 'persistent' "
                    + "nem 'resume_chat_id'.");
        }
        return null;
    }

    /// <summary>Parâmetros do roteamento de dispatch (S3776/S107).</summary>
    private sealed record DispatchRoute(
        JsonElement Args, IServiceScope Scope, AppDbContext Db,
        ConfigService Config, BuiltinToolContext Context, string? AgentName,
        Skill? PersonaSkill, string Prompt, string FullPrompt,
        string SubagentType, StructuredOutputContract? OutputContract);

    /// <summary>Parâmetros do dispatch do sidekick (S107).</summary>
    private sealed record SidekickDispatch(
        JsonElement Args, ConfigService Config, AgentDefinition? Agent,
        Skill? PersonaSkill, string Prompt, string FullPrompt,
        bool? WaitExplicit, bool AutoMerge, bool JoinTeam,
        IServiceScope Scope, AppDbContext Db, BuiltinToolContext Context,
        ChatRun ParentRun);

    /// <summary>Parâmetros da criação do chat filho (S107).</summary>
    private sealed record ChildChatSpec(
        AppDbContext Db, BuiltinToolContext Context, AgentDefinition? Agent,
        string ChildModel, IReadOnlyList<string>? ChildToolIds,
        string? SystemPrompt, string Preset, string Prompt,
        string FullPrompt, bool JoinTeam, long Now);

    /// <summary>
    /// Caminho do sidekick persistente (SPEC-20261031-sidekick-orchestration
    /// RF-002): kv do pai resolve o chat filho entre dispatches e o
    /// semáforo serializa dispatches concorrentes do mesmo sidekick.
    /// </summary>
    private async Task<BuiltinToolResult> PersistentSidekickDispatchAsync(
        SidekickDispatch d, CancellationToken ct)
    {
        var (args, config, agent, personaSkill, prompt, fullPrompt,
            waitExplicit, autoMerge, joinTeam, scope, db, context,
            parentRun) = d;
        var sidekickId = ReadString(args, "sidekick_id", 100)?.Trim();
        if (string.IsNullOrEmpty(sidekickId))
        {
            sidekickId = $"sk-{Guid.NewGuid():N}"[..20];
        }
        var gate2 = SidekickGate.For(context.RunId!, sidekickId);
        await gate2.WaitAsync(ct);
        try
        {
            var kvKey = $"r:{context.RunId}:sidekick:{sidekickId}";
            var existingChat = await config.GetAsync<string?>(kvKey, null, ct);
            if (existingChat is not null)
            {
                StructuredOutput.TryReadContract(args, out var outputContract, out _);
                return await ResumeInExistingChatAsync(
                    new ResumeRequest(args, scope, db, context, parentRun,
                        existingChat, fullPrompt, waitExplicit ?? true,
                        joinTeam, outputContract), ct);
            }
            var created = await CreateDispatchAsync(
                new DispatchRequest(args, config, agent, fullPrompt,
                    waitExplicit, autoMerge, joinTeam,
                    personaSkill?.Content, prompt, SubagentFresh, Persistent: true),
                scope, db, context, parentRun, ct);
            if (created.ChatId is { } createdChatId)
            {
                await config.SetAsync(kvKey, createdChatId, ct);
            }
            return created.Result;
        }
        finally
        {
            gate2.Release();
        }
    }

    /// <summary>
    /// Dispatch one-shot de uma run filha (extraído do fluxo principal para
    /// o caminho persistente do sidekick criar o primeiro handoff).
    /// Devolve o tool result + o chatId criado (para persistência do
    /// sidekick no kv do pai).
    /// </summary>
    private async Task<(BuiltinToolResult Result, string? ChatId)>
        CreateDispatchAsync(
            DispatchRequest input, IServiceScope scope, AppDbContext db,
            BuiltinToolContext context, ChatRun parentRun, CancellationToken ct)
    {
        var (args, config, agent, fullPrompt, waitExplicit, autoMerge,
            joinTeam, personaPrompt, prompt, subagentType, persistent) = input;
        var effectiveProfile = SubagentIsolationMatrix.Get(
            persistent ? "persistent" : subagentType);
        var isFork = effectiveProfile.ContextInheritance == "filtered-parent-transcript";
        // Profundidade da cadeia pai (depth 0 = raiz). Runs de profundidade
        // ≥ MaxDepth perdem a tool delegate_task — o filho não pode delegar
        // além do limite (SPEC-20261010-async-delegate).
        var childDepth = await DepthOfAsync(db, parentRun, ct) + 1;
        var plan = PlanChildTools(scope, parentRun, agent, childDepth);

        // RF-003: modelo do filho — `model:` explícito > `role:` (cadeia do
        // papel) > modelo do pai. Com teto de tier herdado (SPEC-20261023
        // run-cost-budgets RF-004) a resolução de `role:` escolhe o melhor
        // candidato ≤ teto; nenhum elegível → erro no_model_in_tier, nunca
        // upgrade silencioso.
        var parentMaxTier = await config.GetAsync<int?>(
            $"r:{parentRun.Id}:agent.maxtier", null, ct);
        var directModel = ReadString(args, "model", MaxModelRefChars + 1)?.Trim();
        var requestedEffort = ReadString(args, "effort", int.MaxValue)?.Trim().ToLowerInvariant();
        var (childModel, modelError, routingDecision) = await ResolveChildModelAsync(
            scope, agent, parentRun, context, parentMaxTier,
            directModel, requestedEffort, fullPrompt, ct);
        if (modelError is not null)
        {
            return (modelError, null);
        }

        // `blocking` do agente é o default de wait (o arg explícito vence);
        // `fork-background` (SPEC-20261103) equivale a wait=false.
        var wait = waitExplicit
            ?? (effectiveProfile.BackgroundPermissionConstraints ? false : agent?.Blocking)
            ?? true;

        // RF-001 `skills`: slugs de skills pessoais ativas autoload —
        // conteúdo concatenado ao system prompt do agente.
        var systemPrompt = agent is null ? personaPrompt
            : await ComposeSystemPromptAsync(db, context, agent, ct);

        var preset = context.ChatId is { } chatId
            ? await db.Chats.AsNoTracking()
                .Where(c => c.Id == chatId)
                .Select(c => c.ApprovalPreset)
                .FirstOrDefaultAsync(ct) ?? "approve-mutations"
            : "approve-mutations";

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var childChat = await CreateChildChatAsync(
            new ChildChatSpec(db, context, agent, childModel!, plan.ToolIds,
                systemPrompt, preset, prompt, fullPrompt, joinTeam, now), ct);

        // SPEC-20261103-subagent-fork RF-001/RF-004: `fork` injeta o
        // transcript do pai (sem tool-output nem notas efêmeras) entre o
        // system e o prompt — o filho continua o raciocínio em vez de
        // nascer fresh.
        var forkPrefix = isFork
            ? await BuildForkPrefixAsync(db, context, parentRun, ct)
            : [];
        var childRequest = new ChatCompletionRequest(
            childModel!,
            [
                .. systemPrompt is null
                    ? Array.Empty<ChatCompletionMessage>()
                    : new[] { new ChatCompletionMessage("system", systemPrompt) },
                .. forkPrefix,
                new ChatCompletionMessage("user", fullPrompt),
            ],
            Stream: true,
            ToolIds: plan.ToolIds);
        var childRun = new ChatRun
        {
            ChatId = childChat.Id,
            UserId = context.UserId,
            Model = childModel!,
            RequestJson = JsonSerializer.Serialize(childRequest, JsonOptions),
            ParentRunId = parentRun.Id,
            CreatedAt = now,
        };
        AttachDelegationOverrides(childRun, directModel, requestedEffort, childModel!);
        AttachSubagentIsolation(childRun, effectiveProfile, joinTeam);
        if (StructuredOutput.TryReadContract(args, out var outputContract, out _)
            && outputContract is not null)
        {
            StructuredOutput.AttachContract(childRun, outputContract);
        }
        db.ChatRuns.Add(childRun);
        await db.SaveChangesAsync(ct);

        // RF-003: constraints de delegação do filho — allowlist spawns +
        // profundidade residual ficam em kv para enforcement no delegate
        // dele (spawns ∪ maxDepth; enforcement por-hop, não transitivo).
        await PersistChildConstraintsAsync(
            config, agent, childRun, plan, parentMaxTier, ct);

        // SPEC-20261229-fusion-dynamic-routing RF-004 (fatia F1): plano
        // estrutural fusion herdado — composição do pai (ou ref explícita
        // do filho) persistida antes do enqueue; se a persistência falhar
        // o dispatch falha junto (o roteador não pode operar sem plano).
        var parentPlanJson = await config.GetAsync<string?>(
            $"r:{parentRun.Id}:fusion.plan", null, ct);
        var parentRouterMode = ResolveParentRouterMode(parentRun);
        var childPlan = FusionChildPlanBuilder.Build(
            directModel ?? (agent?.Model is { Length: > 0 } agentModelForPlan
                    && FusionModelRef.IsFusion(agentModelForPlan)
                ? agentModelForPlan
                : null),
            parentRun.Model, parentPlanJson, parentRouterMode);
        if (childPlan is not null)
        {
            try
            {
                await config.SetAsync(
                    $"r:{childRun.Id}:fusion.plan",
                    FusionChildPlanBuilder.Serialize(childPlan), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                childRun.Status = ChatRunStatus.Failed;
                childRun.Error = "fusion_plan_persist_failed: não foi possível "
                    + "persistir o plano estrutural da delegação.";
                await db.SaveChangesAsync(ct);
                return (new BuiltinToolResult(childRun.Error), childChat.Id);
            }
        }

        // RF-004 telemetria: a decisão de seleção do candidato inicial
        // (ou o hold de explicit override quando o roteador está ativo)
        // fica auditável em kv — trigger/reasons/confidence/mode, nunca
        // conteúdo do prompt.
        if (routingDecision is not null)
        {
            await config.SetAsync(
                $"r:{childRun.Id}:routing.select_child",
                JsonSerializer.Serialize(new
                {
                    action = routingDecision.Action.ToString(),
                    trigger = routingDecision.Trigger,
                    boundary = routingDecision.Boundary,
                    mode = routingDecision.Mode.ToString(),
                    confidence = routingDecision.Confidence.ToString(),
                    reasonCodes = routingDecision.ReasonCodes,
                    candidate = routingDecision.NextCandidate,
                    candidateRole = routingDecision.NextCandidateRole,
                }, JsonOptions), ct);
        }
        else if (directModel is not null || agent?.Model is not null)
        {
            var parentMode = ResolveParentRouterMode(parentRun);
            if (parentMode is not FusionRouterMode.Off
                && FusionRoutingDefaults.IsEnabled(
                    scope.ServiceProvider.GetService<IConfiguration>()))
            {
                var parentPlanCheck = await config.GetAsync<string?>(
                    $"r:{parentRun.Id}:fusion.plan", null, ct);
                if (parentPlanCheck is not null || FusionModelRef.IsFusion(parentRun.Model))
                {
                    await config.SetAsync(
                        $"r:{childRun.Id}:routing.select_child",
                        JsonSerializer.Serialize(new
                        {
                            action = nameof(FusionRoutingAction.Hold),
                            trigger = FusionRoutingTriggers.ExplicitOverride,
                            boundary = FusionRoutingBoundaries.Dispatch,
                            mode = parentMode.ToString(),
                            confidence = nameof(FusionConfidence.High),
                            reasonCodes = new[] { FusionRoutingReasonCodes.ExplicitModelOverride },
                            candidate = (string?)null,
                            candidateRole = (string?)null,
                        }, JsonOptions), ct);
                }
            }
        }

        // RF-003 (SPEC-20261103): run nascida de fork carrega a marca —
        // o delegate_task dela nega fork-in-fork ("forks cannot create
        // forks — execute directly").
        if (isFork)
        {
            await config.SetAsync($"r:{childRun.Id}:agent.fork", true, ct);
        }

        // SPEC-20261201-chat-delete-cascade: o filho marca
        // workspace.parent e trabalha no MESMO workspace do pai — a
        // resolução de workdir sobe a cadeia (worktree do pai ou
        // scratch da raiz).
        var repos = scope.ServiceProvider.GetRequiredService<WorkspaceRepoService>();
        await InheritWorkspaceAsync(repos, context, childChat, ct);

        var repoError = await BindTargetRepoAsync(scope, context, args, childChat, ct);
        if (repoError is not null)
        {
            var fromStatus = childRun.Status;
            childRun.Status = ChatRunStatus.Failed;
            childRun.Error = repoError;
            await db.SaveChangesAsync(ct);
            var runStates = scope.ServiceProvider.GetService<RunEventWriter>();
            if (runStates is not null)
            {
                await runStates.AppendRunStateAsync(
                    childRun.Id, fromStatus, ChatRunStatus.Failed,
                    "system", "delegate_bind_failure", CancellationToken.None);
            }
            return (new BuiltinToolResult(repoError), childChat.Id);
        }

        dispatcher.Enqueue(childRun.Id);

        // RF-006 (SPEC-20261103): telemetria do fork na run pai.
        var forkSpawnedAt = DateTimeOffset.UtcNow;
        if (isFork && events is not null && context.RunId is { } parentRunId)
        {
            await events.AppendAsync(parentRunId, RunEventWriter.Types.Note,
                new
                {
                    status = "fork_spawned",
                    parent_run = parentRun.Id,
                    mode = subagentType,
                }, ct);
        }

        var link = $"/c/{childChat.Id}";
        if (!wait)
        {
            // wait=false: devolve já — o pai segue o turno e colhe o
            // resultado depois via builtin:run_result (paralelismo real).
            return (new BuiltinToolResult(
                $"Subtarefa delegada em background — run filha {childRun.Id} "
                    + $"(chat filho: {link}). Chame builtin_run_result com "
                    + $"run_id={childRun.Id} para colher o resultado.",
                new
                {
                    childChatId = childChat.Id,
                    childRunId = childRun.Id,
                    status = "queued",
                }), childChat.Id);
        }

        var waitResult = await WaitForChildAsync(
            new ChildWait(db, scope, context, childChat, childRun,
                autoMerge, link, dispatcher, events), ct);
        if (isFork && events is not null && context.RunId is { } doneRunId)
        {
            await events.AppendAsync(doneRunId, RunEventWriter.Types.Note,
                new
                {
                    status = "fork_completed",
                    duration_ms = (long)(DateTimeOffset.UtcNow
                        - forkSpawnedAt).TotalMilliseconds,
                    output_tokens = await ForkOutputTokensAsync(
                        db, childRun.Id, ct),
                }, ct);
        }
        return (waitResult, childChat.Id);
    }

    /// <summary>
    /// Anexa metadata estrutural da matriz de isolamento à run filha
    /// preservando metadata existente; metadata malformada é substituída por
    /// um objeto novo para não impedir o dispatch (SPEC-20261226 RF-003).
    /// </summary>
    private static void AttachSubagentIsolation(
        ChatRun run, SubagentIsolationProfile profile, bool teamOverlay)
    {
        run.MetaJson = SubagentIsolationMatrix.MergeMetadataJson(
            run.MetaJson, profile, teamOverlay);
    }

    /// <summary>Completion tokens da run filha via
    /// <see cref="ChatRun.MetaJson"/> (<c>usage.completionTokens</c>) —
    /// null quando o provider não reporta.</summary>
    private static async Task<int?> ForkOutputTokensAsync(
        AppDbContext db, string childRunId, CancellationToken ct)
    {
        var meta = await db.ChatRuns.AsNoTracking()
            .Where(r => r.Id == childRunId)
            .Select(r => r.MetaJson)
            .FirstOrDefaultAsync(ct);
        if (meta is null)
        {
            return null;
        }
        try
        {
            return JsonDocument.Parse(meta).RootElement
                .TryGetProperty("usage", out var u)
                && u.TryGetProperty("completionTokens", out var tok)
                && tok.ValueKind == JsonValueKind.Number
                    ? tok.GetInt32() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Prefixo de contexto do fork (SPEC-20261103 RF-001/RF-004):
    /// <c>[fork of {runId}]</c> + transcript do chat pai filtrado —
    /// <c>user</c>/<c>assistant</c> (texto) e marcadores
    /// <c>compaction</c> (o resumo corrente sobrevive); <c>tool</c> e
    /// notas efêmeras (<c>&lt;context_usage&gt;</c>, turn reminders)
    /// ficam de fora. Os mais recentes ganham o orçamento
    /// <see cref="MaxForkTranscriptChars"/>; summaries sempre entram.
    /// </summary>
    private static async Task<List<ChatCompletionMessage>> BuildForkPrefixAsync(
        AppDbContext db, BuiltinToolContext context,
        ChatRun parentRun, CancellationToken ct)
    {
        var prefix = new List<ChatCompletionMessage>
        {
            new("user",
                $"[fork of {parentRun.Id}] contexto herdado do pai — "
                    + "If you ARE the fork, execute directly; "
                    + "do not re-delegate forks."),
        };
        if (context.ChatId is null)
        {
            return prefix; // Edge case: transcript vazio → contexto mínimo.
        }
        var msgs = await db.ChatMessages.AsNoTracking()
            .Where(m => m.ChatId == context.ChatId)
            .OrderBy(m => m.Position)
            .Select(m => new { m.Role, m.Content })
            .ToListAsync(ct);
        var kept = msgs.Where(m =>
            m.Role is "user" or "assistant" or "compaction"
            && !string.IsNullOrWhiteSpace(m.Content)
            && !m.Content.StartsWith("<context_usage", StringComparison.Ordinal)
            && !m.Content.StartsWith("turn_reminder", StringComparison.Ordinal))
            .ToList();
        var summaries = kept.Where(m => m.Role == "compaction").ToList();
        var rest = kept.Where(m => m.Role != "compaction").ToList();
        var budget = MaxForkTranscriptChars;
        var tail = new List<(string Role, string Content)>();
        for (var i = rest.Count - 1; i >= 0 && budget > 0; i--)
        {
            var m = rest[i];
            budget -= m.Content.Length;
            tail.Insert(0, (m.Role, m.Content));
        }
        foreach (var m in summaries.Concat(tail.Select(t =>
            new { t.Role, t.Content })))
        {
            prefix.Add(new ChatCompletionMessage(
                m.Role == "assistant" ? "assistant" : "user", m.Content));
        }
        return prefix;
    }

    /// <summary>
    /// Semáforo por sidekick (SPEC-20261031-sidekick-orchestration RF-002):
    /// serializa dispatches concorrentes no mesmo sidekick_id do pai.
    /// </summary>
    /// <summary>Argumentos do caminho de dispatch (extração p/ S107).</summary>
    private sealed record DispatchRequest(
        JsonElement Args, ConfigService Config, AgentDefinition? Agent,
        string FullPrompt, bool? WaitExplicit, bool AutoMerge, bool JoinTeam,
        string? PersonaPrompt, string Prompt, string SubagentType,
        bool Persistent);

    private static class SidekickGate
    {
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<
            string, SemaphoreSlim> Gates = new();

        /// <summary>Semáforo do par (run-pai, sidekick).</summary>
        public static SemaphoreSlim For(string parentRunId, string sidekickId) =>
            Gates.GetOrAdd($"{parentRunId}:{sidekickId}", _ => new SemaphoreSlim(1, 1));
    }


    /// <summary>
    /// Gate de delegação: depth residual esgotado bloqueia sempre; run de
    /// agente com allowlist <c>spawns</c> exige <c>agent</c> explícito.
    /// Devolve o csv da allowlist para a validação seguinte.
    /// </summary>
    private static async Task<(BuiltinToolResult? Error, string? AllowedCsv)>
        CheckSpawnGateAsync(
            ConfigService config, BuiltinToolContext context,
            string? agentName, CancellationToken ct)
    {
        var allowedCsv = await config.GetAsync<string?>(
            $"r:{context.RunId}:agent.spawns", null, ct);
        var callerDepth = await config.GetAsync<int?>(
            $"r:{context.RunId}:agent.depth", null, ct);
        if (callerDepth == 0)
        {
            // Run nascida de agente sem profundidade residual — a tool só
            // existe se vazou por toolIds explícitos; bloqueia sempre.
            return (new BuiltinToolResult(
                "Este sub-agente não pode delegar (maxDepth esgotado)."), allowedCsv);
        }
        if (agentName is null && allowedCsv is not null)
        {
            // Run nascida de agente com spawns: delegação livre bypassaria a
            // allowlist — o filho tem que referenciar um nome permitido.
            return (new BuiltinToolResult(
                "Este sub-agente só pode delegar via parâmetro 'agent' "
                    + $"para: {allowedCsv}."), allowedCsv);
        }
        return (null, allowedCsv);
    }

    /// <summary>
    /// Resolve a definição do agente pedido — existência no catálogo,
    /// presença na allowlist <c>spawns</c> e exclusividade com persona.
    /// </summary>
    private static async Task<(AgentDefinition? Agent, BuiltinToolResult? Error)>
        ResolveAgentAsync(
            IServiceScope scope, BuiltinToolContext context,
            string? agentName, string? allowedCsv, Skill? personaSkill,
            CancellationToken ct)
    {
        if (agentName is null)
        {
            return (null, null);
        }
        var agents = scope.ServiceProvider
            .GetRequiredService<AgentDefinitionService>();
        var agent = await agents.FindAsync(
            context.UserId, context.WorkspacePath, agentName, ct);
        if (agent is null)
        {
            var catalog = await agents.ListAsync(
                context.UserId, context.WorkspacePath, ct);
            return (null, new BuiltinToolResult(
                $"Agente '{agentName}' não encontrado. Disponíveis: "
                + (catalog.Count == 0
                    ? "(nenhum)"
                    : string.Join(", ", catalog.Keys.Order()))));
        }

        if (!SpawnAllows(allowedCsv, agent.Name))
        {
            return (null, new BuiltinToolResult(
                $"Este sub-agente só pode delegar para: {allowedCsv}. "
                    + $"'{agent.Name}' não está na allowlist spawns."));
        }

        if (personaSkill is not null)
        {
            return (null, new BuiltinToolResult(
                "Use 'agent' OU 'persona' — os dois definem o system "
                    + "prompt do filho e não se combinam."));
        }
        return (agent, null);
    }

    private static bool SpawnAllows(string? allowedCsv, string name) =>
        allowedCsv is null
        || allowedCsv.Split(',', StringSplitOptions.RemoveEmptyEntries
                | StringSplitOptions.TrimEntries)
            .Contains(name, StringComparer.OrdinalIgnoreCase);

    /// <summary>Plano de tools/profundidade do filho calculado por
    /// <see cref="PlanChildTools"/>.</summary>
    private sealed record ChildToolPlan(
        IReadOnlyList<string>? ToolIds, int SpawnDepth, bool CanSpawn);

    /// <summary>RF-003: o agente filtra o conjunto herdado — allowlist ∩
    /// tools do pai (nunca amplia o preset do chat); ausente = só tools
    /// Read-tier; ["*"] = herda integral.</summary>
    private static IReadOnlyList<string>? ApplyAgentToolFilter(
        IServiceScope scope, AgentDefinition? agent,
        IReadOnlyList<string>? childToolIds)
    {
        if (agent is null)
        {
            return childToolIds;
        }
        var registry = scope.ServiceProvider
            .GetRequiredService<BuiltinToolRegistry>();
        if (agent.Tools is null)
        {
            return childToolIds?.Where(id =>
                    registry.TierOfName(StripPrefix(id)) == ApprovalTier.Read)
                .ToList();
        }
        if (!agent.Tools.Contains("*"))
        {
            return childToolIds?.Where(id => agent.Tools.Contains(
                    StripPrefix(id), StringComparer.OrdinalIgnoreCase))
                .ToList();
        }
        return childToolIds; // ["*"]: sem restrição — passa integral.
    }

    /// <summary>
    /// Herança de tools do pai ∩ allowlist do agente, com
    /// <c>delegate_task</c> removida ao atingir <see cref="MaxDepth"/> ou
    /// sem capacidade de spawn — e readicionada quando <c>spawns</c>
    /// declarado a implica (mas a explicita a excluía intencionalmente).
    /// </summary>
    private ChildToolPlan PlanChildTools(
        IServiceScope scope, ChatRun parentRun, AgentDefinition? agent,
        int childDepth)
    {
        // Herda tools do pai; exclui o próprio delegate apenas quando o
        // filho atingiria o teto de profundidade.
        IReadOnlyList<string>? childToolIds = null;
        var parentHadDelegate = false;
        try
        {
            var parentRequest = JsonSerializer.Deserialize<ChatCompletionRequest>(
                parentRun.RequestJson, JsonOptions);
            parentHadDelegate = parentRequest?.ToolIds?.Any(id =>
                id.Equals($"{BuiltinToolRegistry.IdPrefix}{Name}",
                    StringComparison.OrdinalIgnoreCase)) == true;
            childToolIds = parentRequest?.ToolIds
                ?.Where(id => childDepth < MaxDepth
                    || !id.Equals(
                        $"{BuiltinToolRegistry.IdPrefix}{Name}",
                        StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        catch (JsonException)
        {
            // RequestJson corrompido: delega sem tools, nunca falha por isso.
        }

        // RF-003: o agente filtra o conjunto herdado — allowlist ∩ tools do
        // pai (nunca amplia o preset do chat); ausente = só tools Read-tier;
        // ["*"] = herda integral. `spawns` vazio ou depth residual esgotado
        // também removem delegate_task do filho.
        childToolIds = ApplyAgentToolFilter(scope, agent, childToolIds);
        // Depth residual do filho: min(maxDepth do agente, teto global) —
        // gravado como kv para enforcement quando ele próprio delegar.
        var spawnDepth = agent is null ? 0
            : Math.Min(agent.MaxDepth, MaxDepth - childDepth);
        var canSpawn = agent?.Spawns.Count > 0 && spawnDepth > 0;
        if (canSpawn && parentHadDelegate && childToolIds is List<string> mutable
            && (agent!.Tools is null || agent.Tools.Contains("*"))
            && !mutable.Contains($"{BuiltinToolRegistry.IdPrefix}{Name}",
                StringComparer.OrdinalIgnoreCase))
        {
            // `spawns` declarado implica a tool de delegação — readiciona
            // porque o pai a tinha (a allowlist Read-tier a teria filtrado).
            // Tools explícita sem delegate_task é exclusão intencional: honra.
            mutable.Add($"{BuiltinToolRegistry.IdPrefix}{Name}");
        }
        if (!canSpawn)
        {
            childToolIds = childToolIds?.Where(id =>
                    !id.Equals($"{BuiltinToolRegistry.IdPrefix}{Name}",
                        StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        return new ChildToolPlan(childToolIds, spawnDepth, canSpawn);
    }

    /// <summary>
    /// Modelo do filho — <c>model:</c> explícito &gt; <c>role:</c> (resolvido
    /// dentro do teto de tier herdado) &gt; modelo do pai.
    /// </summary>
    /// <summary>
    /// RF-004 (fatia F2): seleção dinâmica do candidato inicial da run
    /// filha — classifica a subtarefa pelo prompt estrutural, avalia com
    /// o controlador determinístico e reordena a cadeia herdada dentro
    /// dos limites do risco (high/critical/security/correctness-critical
    /// restringe o fallback a leaders; sem leader elegível o dispatch
    /// falha com erro estrutural em vez de degradar silenciosamente).
    /// Sem composição fusion ou com roteador off/kill-switch → null e o
    /// default estático vigente permanece.
    /// </summary>
    private static async Task<(string? Model, BuiltinToolResult? Error, FusionRoutingDecision? Decision)>
        TryRouteChildCandidateAsync(
            IServiceScope scope, ChatRun parentRun,
            string? dispatchPrompt, CancellationToken ct)
    {
        var configService = scope.ServiceProvider.GetRequiredService<ConfigService>();
        var configuration = scope.ServiceProvider.GetService<IConfiguration>();
        var mode = ResolveParentRouterMode(parentRun);
        if (mode is FusionRouterMode.Off || !FusionRoutingDefaults.IsEnabled(configuration))
        {
            return (null, null, null);
        }

        var parentPlanJson = await configService.GetAsync<string?>(
            $"r:{parentRun.Id}:fusion.plan", null, ct);
        var composition = FusionChildPlanBuilder.Build(
            null, parentRun.Model, parentPlanJson, mode);
        if (composition is null)
        {
            return (null, null, null);
        }

        var (taskClass, risk, confidence) = FusionSignalsClassifier
            .ClassifyDispatchPrompt(dispatchPrompt);
        var candidates = composition.Candidates
            .Select(c => new RoutingCandidate(c.Model, c.Role, c.DeclaredIndex))
            .ToList();
        var firstSidekickId = candidates.FirstOrDefault(c => c.Role == "sidekick")?.ModelId;
        var firstLeaderId = candidates.FirstOrDefault(c => c.Role == "leader")?.ModelId;
        var currentDefault = firstSidekickId ?? firstLeaderId;
        if (currentDefault is null)
        {
            return (null, null, null);
        }
        var signals = new FusionRoutingSignals(
            taskClass, risk, FusionComplexity.Unknown, confidence,
            Struggle: false,
            ContextPressure: false,
            CacheOpportunity: false,
            CacheAffinity: false,
            DelegationActive: true,
            ReportIncomplete: false,
            MutatingWorkUnreviewed: false,
            BudgetUsedPct: null,
            RequiredCapabilities: new HashSet<string>(),
            CurrentLeaf: currentDefault,
            CurrentLeafRole: firstSidekickId is not null ? "sidekick" : "leader",
            ProviderRound: 0,
            RoundsSinceLastSwitch: int.MaxValue,
            SideEffectFree: true,
            BoundarySafe: true);

        var plan = new ModelRoutingPlan(
            ModelRoutingKind.Fusion, candidates,
            RoutingChildInheritance.SidekicksThenLeadersChain,
            HasStickyProbe: false,
            AdaptiveStickyThreshold: null,
            AdaptiveProbeIntervalSeconds: null,
            CostPolicy: "budget_tier_gate",
            QualityPolicy: "declared_order",
            MaxAttemptsPerCandidate: 1,
            MaxConsecutiveTimeoutsPerCandidate: 1,
            RequestTimeoutSeconds: null,
            StreamIdleTimeoutSeconds: null);
        var decision = FusionRoutingController.Evaluate(
            plan, signals, mode,
            FusionRoutingTriggers.DelegateDispatch,
            FusionRoutingBoundaries.Dispatch,
            explicitOverride: false);
        if (decision is null)
        {
            return (null, null, null);
        }

        // Cadeia reordenada: escolhido primeiro; high/critical restrito a
        // leaders (sem downgrade automático para sidekick — a run falha
        // em vez disso, RF-004); low/medium mantém sidekicks→leaders.
        var chosen = decision.NextCandidate ?? currentDefault;
        var chosenRole = decision.NextCandidateRole
            ?? candidates.FirstOrDefault(c => c.ModelId == chosen)?.Role
            ?? "sidekick";
        var restrictToLeaders = risk is FusionRiskClass.High or FusionRiskClass.Critical
            || taskClass is FusionTaskClass.SecuritySensitive or FusionTaskClass.CorrectnessCritical;
        var ordered = new List<string> { chosen };
        if (restrictToLeaders)
        {
            if (chosenRole != "leader")
            {
                // O controlador é conservador e não deveria escolher
                // sidekick para risco alto — estado inválido: fail-closed.
                return (null, new BuiltinToolResult(
                    "invalid_routing_state: escolha inconsistente com o risco classificado."), null);
            }
            ordered.AddRange(candidates
                .Where(c => c.Role == "leader" && c.ModelId != chosen)
                .Select(c => c.ModelId));
            if (ordered.Count == 0 || firstLeaderId is null)
            {
                return (null, new BuiltinToolResult(
                    "capability_gap: nenhum candidato leader disponível para o risco classificado."), null);
            }
        }
        else
        {
            ordered.AddRange(candidates
                .Where(c => c.Role == "sidekick" && c.ModelId != chosen)
                .Select(c => c.ModelId));
            ordered.AddRange(candidates
                .Where(c => c.Role == "leader" && c.ModelId != chosen)
                .Select(c => c.ModelId));
        }
        ordered = ordered.Distinct().ToList();

        var reordered = ordered.Count == 1
            ? ordered[0]
            : ChainModelRef.Format(ordered);
        return (reordered, null, decision);
    }

    /// <summary>Modo efetivo do roteador no dispatch: params.fusionRouter
    /// persistido no request da run pai vence; sem ele o default da SPEC —
    /// balanced para refs explicitamente fusion:, off nas demais.</summary>
    private static FusionRouterMode ResolveParentRouterMode(ChatRun parentRun)
    {
        string? explicitMode = null;
        try
        {
            using var doc = JsonDocument.Parse(parentRun.RequestJson);
            if (doc.RootElement.TryGetProperty("params", out var prms)
                && prms.ValueKind == JsonValueKind.Object
                && prms.TryGetProperty("fusionRouter", out var fr)
                && fr.ValueKind == JsonValueKind.String)
            {
                explicitMode = fr.GetString();
            }
        }
        catch (JsonException)
        {
            // RequestJson malformado — cai no default da ref.
        }
        return FusionRoutingDefaults.ResolveEffectiveMode(
            explicitMode, parentRun.Model, configuration: null);
    }

    private static async Task<(string? Model, BuiltinToolResult? Error, FusionRoutingDecision? Decision)>
        ResolveChildModelAsync(
            IServiceScope scope, AgentDefinition? agent, ChatRun parentRun,
            BuiltinToolContext context, int? parentMaxTier,
            string? directModel, string? requestedEffort, string? dispatchPrompt,
            CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(directModel))
        {
            var (m, e) = await ApplyEffortOverrideAsync(
                scope, directModel, requestedEffort, context.UserId, ct);
            return (m, e, null);
        }
        if (agent?.Model is not { Length: > 0 } agentModel)
        {
            // SPEC-20261106 adaptive-fusion: sub-agentes de uma run fusion
            // rodam no Sidekick do par por default (kv gravada pelo
            // executor); `model:`/`agent:` explícito continua vencendo.
            // SPEC-20261110: a kv pode carregar uma ref chain:{…} — os
            // filhos herdam a cadeia de fallback (sidekicks → leaders).
            // SPEC-20261110 adaptive-model-pool: filhos de uma run
            // adaptive herdam o ref inteiro — cada chat-filho desenvolve
            // reputação/sticky próprios no pool.
            if (AdaptiveModelRef.IsAdaptive(parentRun.Model))
            {
                var (m, e) = await ApplyEffortOverrideAsync(
                    scope, parentRun.Model, requestedEffort, context.UserId, ct);
                return (m, e, null);
            }
            var config = scope.ServiceProvider.GetRequiredService<ConfigService>();
            var sidekick = await config.GetAsync<string?>(
                $"r:{parentRun.Id}:fusion.sidekick", null, ct);
            var inherited = sidekick ?? FusionModelRef.LeaderOrSelf(parentRun.Model);

            // SPEC-20261229-fusion-dynamic-routing RF-004 (fatia F2): sem
            // override explícito e com composição fusion no pai, o roteador
            // classifica a subtarefa e escolhe o candidato inicial —
            // reordenando a cadeia herdada dentro dos limites do risco.
            var routed = await TryRouteChildCandidateAsync(
                scope, parentRun, dispatchPrompt, ct);
            if (routed.Error is not null)
            {
                return (null, routed.Error, null);
            }
            var (appliedModel, appliedError) = await ApplyEffortOverrideAsync(
                scope, routed.Model ?? inherited, requestedEffort, context.UserId, ct);
            return (appliedModel, appliedError, routed.Decision);
        }
        if (!agentModel.StartsWith(RolePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var (m, e) = await ApplyEffortOverrideAsync(
                scope, agentModel, requestedEffort, context.UserId, ct);
            return (m, e, null);
        }
        var resolved = await scope.ServiceProvider
            .GetRequiredService<ModelRoleResolver>()
            .ResolveForTierAsync(
                agentModel[RolePrefix.Length..], context.UserId,
                FusionModelRef.LeaderOrSelf(parentRun.Model), parentMaxTier, ct);
        if (resolved is null)
        {
            return (null, new BuiltinToolResult(
                $"no_model_in_tier: nenhum modelo do papel "
                + $"'{agentModel[RolePrefix.Length..]}' cabe no tier "
                + $"máximo {parentMaxTier} herdado da run pai."), null);
        }
        var (rm, re) = await ApplyEffortOverrideAsync(
            scope, resolved, requestedEffort, context.UserId, ct);
        return (rm, re, null);
    }

    /// <summary>
    /// Aplica o override de effort como <c>model#effort</c> somente quando a
    /// variante é suportada pela metadata do modelo; refs compostas ficam
    /// fora desta fatia em vez de receber aplicação parcial por folha.
    /// </summary>
    private static async Task<(string? Model, BuiltinToolResult? Error)>
        ApplyEffortOverrideAsync(
            IServiceScope scope, string model, string? effort,
            string userId, CancellationToken ct)
    {
        if (effort is null)
        {
            return (model, null);
        }
        if (FusionModelRef.IsFusion(model) || ChainModelRef.IsChain(model)
            || AdaptiveModelRef.IsAdaptive(model))
        {
            return (null, new BuiltinToolResult(
                "delegate_effort_composite_unsupported: effort não se aplica "
                    + "a refs fusion/chain/adaptive nesta fatia."));
        }

        var (baseRef, existingVariant) = ModelVariantService.Split(model);
        if (existingVariant is not null)
        {
            if (string.Equals(existingVariant, effort, StringComparison.Ordinal))
            {
                return (model, null);
            }
            return (null, new BuiltinToolResult(
                $"delegate_model_effort_conflict: '{model}' já usa "
                    + $"variant '{existingVariant}', conflitando com effort '{effort}'."));
        }

        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        // A resolução existente de variants considera entries ativas
        // owner/public e depois aplica AccessGrantsJson da entry. Seguir
        // outra regra habilitaria uma variant que a pipeline descartaria.
        var user = await db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null)
        {
            return (null, new BuiltinToolResult(
                $"delegate_effort_unsupported: modelo '{baseRef}' não declara "
                    + $"suporte a effort '{effort}'."));
        }
        // Validar o ref efetivo completo pelo resolver compartilhado impede
        // tanto direct-shadows-alias quanto uma entry literal "foo#high"
        // que sombrearia o alias "foo" na execução.
        var effectiveModel = $"{baseRef}#{effort}";
        var executable = await ExecutableModelResolver.ResolveAsync(
            db, user, effectiveModel, ct);
        var supported = executable is not null
            && ModelVariantService.ListVariantIds(executable.MetaJson)
                .Any(id => string.Equals(id, effort, StringComparison.Ordinal));
        if (!supported)
        {
            return (null, new BuiltinToolResult(
                $"delegate_effort_unsupported: modelo '{baseRef}' não declara "
                    + $"suporte a effort '{effort}'."));
        }
        return (effectiveModel, null);
    }

    /// <summary>
    /// Cria o chat filho com system/user iniciais — e o junta ao team da
    /// raiz quando <c>team:true</c> (leader na primeira delegação).
    /// </summary>
    private static async Task<Chat> CreateChildChatAsync(
        ChildChatSpec s, CancellationToken ct)
    {
        var (db, context, agent, childModel, childToolIds, systemPrompt,
            preset, prompt, fullPrompt, joinTeam, now) = s;
        var title = prompt.Length > MaxTitleChars
            ? prompt[..MaxTitleChars] + "…"
            : prompt;
        var childChat = new Chat
        {
            UserId = context.UserId,
            Title = agent is null ? $"delegado: {title}" : $"agent:{agent.Name}: {title}",
            ParentChatId = context.ChatId,
            ModelsJson = JsonSerializer.Serialize(new[] { childModel }),
            ToolIdsJson = JsonSerializer.Serialize(childToolIds ?? []),
            ApprovalPreset = preset,
            // Subtarefa é workspace-capable por natureza — o modo efetivo
            // cai para chat se o filho ficar sem binding (SPEC-15).
            Mode = PermissionRuleset.BuildMode,
            CreatedAt = now,
            UpdatedAt = now,
        };
        if (systemPrompt is not null)
        {
            childChat.Messages.Add(new ChatMessage
            {
                ChatId = childChat.Id,
                Role = "system",
                Content = systemPrompt,
                Position = 0,
                Timestamp = now,
            });
        }
        childChat.Messages.Add(new ChatMessage
        {
            ChatId = childChat.Id,
            Role = "user",
            Content = fullPrompt,
            Position = systemPrompt is null ? 0 : 1,
            Timestamp = now,
        });
        db.Chats.Add(childChat);

        // RF-E1: team:true — a raiz do chamador ganha TeamId próprio +
        // leader na primeira delegação; o filho entra como member.
        if (joinTeam && context.ChatId is { } parentChatIdForTeam)
        {
            var parentChat = await db.Chats
                .FirstOrDefaultAsync(c => c.Id == parentChatIdForTeam, ct);
            if (parentChat is not null)
            {
                childChat.TeamId = await TeamService.EnsureRootTeamAsync(
                    db, parentChat, ct);
                childChat.TeamRole = "member";
            }
        }
        return childChat;
    }

    /// <summary>
    /// Persiste os constraints kv da run filha — allowlist spawns, depth
    /// residual (0 quando não pode delegar), teto de steps e tier de custo
    /// herdado (a cadeia só afunila, nunca alarga).
    /// </summary>
    private static async Task PersistChildConstraintsAsync(
        ConfigService config, AgentDefinition? agent, ChatRun childRun,
        ChildToolPlan plan, int? parentMaxTier, CancellationToken ct)
    {
        if (agent is not null && plan.CanSpawn)
        {
            await config.SetAsync(
                $"r:{childRun.Id}:agent.spawns", string.Join(",", agent.Spawns), ct);
            await config.SetAsync(
                $"r:{childRun.Id}:agent.depth", plan.SpawnDepth, ct);
        }
        else if (agent is not null)
        {
            // Filho sem capacidade de spawn: ainda marca depth 0 — se a tool
            // delegate_task vazar para ele (toolIds explicitamente pedidos),
            // o enforcement bloqueia.
            await config.SetAsync($"r:{childRun.Id}:agent.depth", 0, ct);
        }

        // Todo agente com conjunto restringido de tools (explícito ou o
        // default filtrado a Read) é strict: fusion não pode reabrir
        // orquestração excluída só porque o override trocou o modelo.
        if (agent is not null && agent.Tools?.Contains("*") != true)
        {
            await config.SetAsync($"r:{childRun.Id}:agent.stricttools", true, ct);
        }

        // Contrato strict do pai atravessa a delegação: sem isso um modelo
        // fusion herdado reabriria tools de orquestração fora da allowlist
        // explícita da run original.
        if (childRun.ParentRunId is { } parentRunId
            && await config.GetAsync<bool?>(
                $"r:{parentRunId}:agent.stricttools", null, ct) == true)
        {
            await config.SetAsync($"r:{childRun.Id}:agent.stricttools", true, ct);
        }

        // Teto de steps do agente (SPEC-20261016-agent-steps-usage RF-001):
        // kv da sub-run — o executor resolve min(steps, agentLoop.maxRounds).
        if (agent?.Steps is { } agentSteps)
        {
            await config.SetAsync($"r:{childRun.Id}:agent.steps", agentSteps, ct);
        }

        // Tier de custo herdado (SPEC-20261023-run-cost-budgets RF-004):
        // o gate do executor do filho aplica min(inherited, policy) — a
        // cadeia só afunila, nunca alarga.
        if (parentMaxTier is { } inheritedTier)
        {
            await config.SetAsync(
                $"r:{childRun.Id}:agent.maxtier", inheritedTier, ct);
        }
    }

    /// <summary>
    /// Herança de workspace (SPEC-20261201-chat-delete-cascade): o filho
    /// marca <c>workspace.parent</c> — a resolução de workdir sobe a
    /// cadeia e o subagente trabalha no MESMO workspace do chat pai
    /// (worktree compartilhado quando o pai tem binding; scratch da raiz
    /// quando não tem). O <c>repo:</c> explícito
    /// (<see cref="BindTargetRepoAsync"/>, executado depois) cria binding
    /// próprio do filho, que precede a cadeia.
    /// </summary>
    private static async Task InheritWorkspaceAsync(
        WorkspaceRepoService repos, BuiltinToolContext context,
        Chat childChat, CancellationToken ct)
    {
        if (context.ChatId is { } parentChatId)
        {
            await repos.SetScratchParentAsync(childChat.Id, parentChatId, ct);
        }
    }

    /// <summary>
    /// Persona opcional (SPEC-20261010-delegate-persona): slug (Name ou Id)
    /// de uma Skill ativa do usuário. Erro listando as ativas quando o
    /// slug não existe.
    /// </summary>
    private static async Task<(Skill? Skill, BuiltinToolResult? Error)> ResolvePersonaAsync(
        AppDbContext db, BuiltinToolContext context, JsonElement args, CancellationToken ct)
    {
        if (ReadString(args, "persona", 200) is not { Length: > 0 } persona)
        {
            return (null, null);
        }

        var skill = await db.Skills.AsNoTracking()
            .FirstOrDefaultAsync(s => s.UserId == context.UserId && s.IsActive
                && (s.Name == persona || s.Id == persona), ct);
        if (skill is not null)
        {
            return (skill, null);
        }

        var available = await db.Skills.AsNoTracking()
            .Where(s => s.UserId == context.UserId && s.IsActive)
            .Select(s => s.Name).ToListAsync(ct);
        return (null, new BuiltinToolResult(
            $"Persona '{persona}' não encontrada. Skills ativas: "
            + (available.Count == 0 ? "(nenhuma)" : string.Join(", ", available))));
    }

    /// <summary>
    /// SPEC-20261010-delegate-repo-target: `repo` explícito sobrescreve a
    /// herança — o chat filho é vinculado ao repo alvo (checkout
    /// compartilhado por slug). Retorna mensagem de erro pronta ou null.
    /// </summary>
    private static async Task<string?> BindTargetRepoAsync(
        IServiceScope scope, BuiltinToolContext context, JsonElement args,
        Chat childChat, CancellationToken ct)
    {
        if (ReadString(args, "repo", 200) is not { Length: > 0 } targetRepo)
        {
            return null;
        }

        var targetBranch = ReadString(args, "branch", 200);
        if (string.IsNullOrWhiteSpace(targetBranch))
        {
            targetBranch = "main";
        }
        var cloneUrl = ReadString(args, "clone_url", 2000);
        if (string.IsNullOrWhiteSpace(cloneUrl))
        {
            cloneUrl = $"https://github.com/{targetRepo.Trim()}.git";
        }
        var repos = scope.ServiceProvider.GetRequiredService<WorkspaceRepoService>();
        var token = await scope.ServiceProvider
            .GetRequiredService<GitHubService>()
            .GetTokenAsync(context.UserId, ct);
        var (repoBinding, repoError) = await repos.OpenChatAsync(
            context.UserId, childChat.Id, targetRepo.Trim(),
            targetBranch.Trim(), cloneUrl, token, ct);
        return repoBinding is null
            ? $"Falha ao preparar o repo '{targetRepo}' para a subtarefa: {repoError}"
            : null;
    }

    /// <summary>
    /// wait=true: faz polling da run filha até status terminal ou o
    /// timeout de <see cref="TimeoutSeconds"/> — o resultado inclui a
    /// nota de auto-merge quando habilitado.
    /// </summary>
    /// <summary>
    /// RF-E1 <c>resume_chat_id</c>: nova run num chat filho existente —
    /// subagente continuável que vê o próprio histórico. Alvo tem que ser
    /// do mesmo usuário e (quando <c>JoinTeam</c>) entra no
    /// team do chamador.
    /// </summary>
    private sealed record ResumeRequest(
        JsonElement Args, IServiceScope Scope, AppDbContext Db,
        BuiltinToolContext Context, ChatRun ParentRun, string ResumeChatId,
        string FullPrompt, bool Wait, bool JoinTeam,
        StructuredOutputContract? OutputContract);

    /// <summary>
    /// Retoma in existing conversa de forma assíncrona.
    /// </summary>
    private async Task<BuiltinToolResult> ResumeInExistingChatAsync(
        ResumeRequest r, CancellationToken ct)
    {
        var scope = r.Scope; var db = r.Db; var context = r.Context;
        var parentRun = r.ParentRun; var resumeChatId = r.ResumeChatId;
        var fullPrompt = r.FullPrompt; var wait = r.Wait;
        var joinTeam = r.JoinTeam;
        if (resumeChatId == context.ChatId)
        {
            return new BuiltinToolResult(
                "resume_chat_id não pode ser o próprio chat da run.");
        }
        var target = await db.Chats.Include(c => c.Messages)
            .FirstOrDefaultAsync(
                c => c.Id == resumeChatId && c.UserId == context.UserId, ct);
        if (target is null)
        {
            return new BuiltinToolResult(
                $"resume_chat_id '{resumeChatId}' não encontrado.");
        }
        var hasLiveRun = await db.ChatRuns.AnyAsync(
            candidate => candidate.ChatId == target.Id
                && (candidate.Status == ChatRunStatus.Queued
                    || candidate.Status == ChatRunStatus.Running
                    || candidate.Status == ChatRunStatus.Paused), ct);
        if (hasLiveRun)
        {
            return new BuiltinToolResult(
                $"O chat {resumeChatId} já tem uma run ativa — envie a "
                    + "mensagem via builtin_team_message em vez de resumir.");
        }

        var directModel = ReadString(r.Args, "model", MaxModelRefChars + 1)?.Trim();
        var requestedEffort = ReadString(r.Args, "effort", int.MaxValue)?.Trim().ToLowerInvariant();
        // SPEC-20261229-fusion-dynamic-routing RF-004 (fatia F3) — correção
        // do persistent sidekick resume: sem override explícito o default é
        // o primeiro modelo/cadeia persistida no ModelsJson do chat filho,
        // NÃO a ref fusion do pai (o filho desenvolve leaf próprio entre
        // handoffs). O override explícito continua vencendo.
        var chatDeclared = FirstDeclaredModel(target.ModelsJson);
        var model = chatDeclared ?? parentRun.Model;
        string? affinityLeaf = null;
        var configResume = scope.ServiceProvider.GetRequiredService<ConfigService>();
        if (directModel is not null || requestedEffort is not null)
        {
            var (resolvedModel, modelError) = await ApplyEffortOverrideAsync(
                scope, directModel ?? parentRun.Model, requestedEffort,
                context.UserId, ct);
            if (modelError is not null)
            {
                return modelError;
            }
            model = resolvedModel!;
        }
        else
        {
            // Warm-cache affinity (RF-004): o último leaf dinâmico do chat
            // (kv c:{chat}:routing.lastLeaf) vence a preferência declarada
            // entre sidekicks quando continua válido/compatível e o novo
            // handoff não exige escalada por risco/complexidade/struggle/
            // capability — manutenção registra cache_affinity; a escalada
            // registra os códigos estruturais da causa.
            affinityLeaf = await ResolveWarmAffinityLeafAsync(
                configResume, target, fullPrompt, model, ct);
            if (affinityLeaf is not null)
            {
                model = affinityLeaf;
            }
        }

        await JoinResumeTeamAsync(db, context, target, joinTeam, ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        AppendResumeMessage(target, fullPrompt, now);

        var toolIds = JsonSerializer.Deserialize<List<string>>(
            target.ToolIdsJson, JsonOptions);
        var childRun = new ChatRun
        {
            ChatId = target.Id,
            UserId = context.UserId,
            Model = model,
            RequestJson = JsonSerializer.Serialize(
                new ChatCompletionRequest(
                    model,
                    [new ChatCompletionMessage("user", fullPrompt)],
                    Stream: true, ToolIds: toolIds),
                JsonOptions),
            ParentRunId = parentRun.Id,
            CreatedAt = now,
        };
        AttachDelegationOverrides(childRun, directModel, requestedEffort, model);
        var config = scope.ServiceProvider.GetRequiredService<ConfigService>();
        // Continuações são runs filhas da delegação: constraints restritivas
        // do pai atravessam o resume para que trocar o modelo não alargue
        // tier nem reabra tools em refs fusion.
        if (await config.GetAsync<bool?>(
                $"r:{parentRun.Id}:agent.stricttools", null, ct) == true)
        {
            await config.SetAsync($"r:{childRun.Id}:agent.stricttools", true, ct);
        }
        if (await config.GetAsync<int?>(
                $"r:{parentRun.Id}:agent.maxtier", null, ct) is { } inheritedTier)
        {
            await config.SetAsync($"r:{childRun.Id}:agent.maxtier", inheritedTier, ct);
        }
        if (r.OutputContract is not null)
        {
            StructuredOutput.AttachContract(childRun, r.OutputContract);
        }
        // RF-004 telemetria do resume + atualização do leaf dinâmico do
        // chat: o leaf efetivo deste handoff vira o último conhecido —
        // switch/conclusão do executor atualizam nas fatias G. Manutenção
        // por affinity registra cache_affinity; seleção nova registra o
        // trigger child_resume.
        var leafAtual = ChainModelRef.TryParse(model, out var modelChain)
            ? modelChain[0]
            : model;
        await config.SetAsync($"c:{target.Id}:routing.lastLeaf", leafAtual, ct);
        if (directModel is null)
        {
            await config.SetAsync(
                $"r:{childRun.Id}:routing.select_child",
                JsonSerializer.Serialize(new
                {
                    action = nameof(FusionRoutingAction.SelectChildCandidate),
                    trigger = FusionRoutingTriggers.ChildResume,
                    boundary = FusionRoutingBoundaries.Dispatch,
                    confidence = nameof(FusionConfidence.Medium),
                    reasonCodes = affinityLeaf is not null
                        ? new[] { FusionRoutingReasonCodes.CacheAffinity }
                        : Array.Empty<string>(),
                    candidate = leafAtual,
                }, JsonOptions), ct);
        }
        db.ChatRuns.Add(childRun);
        await db.SaveChangesAsync(ct);
        dispatcher.Enqueue(childRun.Id);

        var link = $"/c/{target.Id}";
        if (!wait)
        {
            return new BuiltinToolResult(
                $"Subagente retomado em background — run {childRun.Id} no "
                    + $"chat {link}. Chame builtin_run_result com "
                    + $"run_id={childRun.Id} para colher o resultado.",
                new
                {
                    childChatId = target.Id,
                    childRunId = childRun.Id,
                    status = "queued",
                });
        }
        return await WaitForChildAsync(
            new ChildWait(db, scope, context, target, childRun,
                AutoMerge: false, link, dispatcher, events), ct);
    }

    /// <summary>Primeiro modelo declarado no ModelsJson do chat (array
    /// JSON) — null quando vazio/malformado.</summary>
    private static string? FirstDeclaredModel(string? modelsJson)
    {
        if (string.IsNullOrWhiteSpace(modelsJson))
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(modelsJson);
            return doc.RootElement.ValueKind == JsonValueKind.Array
                && doc.RootElement.GetArrayLength() > 0
                && doc.RootElement[0].ValueKind == JsonValueKind.String
                    ? doc.RootElement[0].GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Warm affinity do resume (RF-004): devolve o leaf persistido em
    /// <c>c:{chat}:routing.lastLeaf</c> quando ele continua compatível
    /// com a cadeia default e o handoff não exige escalada — caso
    /// contrário null (o default declarado ou a escalada decide).
    /// </summary>
    private static async Task<string?> ResolveWarmAffinityLeafAsync(
        ConfigService config, Chat target, string? fullPrompt,
        string defaultModel, CancellationToken ct)
    {
        var lastLeaf = await config.GetAsync<string?>(
            $"c:{target.Id}:routing.lastLeaf", null, ct);
        if (string.IsNullOrWhiteSpace(lastLeaf))
        {
            return null;
        }
        // Escalada obrigatória: risco high/critical ou sensível no novo
        // handoff invalida a affinity — o default/roteamento decide.
        var (_, risk, _) = FusionSignalsClassifier.ClassifyDispatchPrompt(fullPrompt);
        if (risk is FusionRiskClass.High or FusionRiskClass.Critical)
        {
            return null;
        }
        // Compatibilidade: o leaf precisa fazer parte da cadeia default
        // (ou ser ela mesma) — leaf de composição antiga não é válido.
        if (ChainModelRef.TryParse(defaultModel, out var chain))
        {
            return chain.Contains(lastLeaf, StringComparer.Ordinal)
                ? defaultModel.StartsWith(lastLeaf + ",", StringComparison.Ordinal)
                    || string.Equals(defaultModel, lastLeaf, StringComparison.Ordinal)
                        ? defaultModel
                        : ChainModelRef.Format(
                            [lastLeaf, .. chain.Where(c => c != lastLeaf)])
                : null;
        }
        return string.Equals(defaultModel, lastLeaf, StringComparison.Ordinal)
            ? defaultModel
            : null;
    }

    /// <summary>
    /// Team do resume: junta ao team da raiz do chamador quando pedido ou
    /// mantém o TeamId existente — o alvo entra como member.
    /// </summary>
    private static async Task JoinResumeTeamAsync(
        AppDbContext db, BuiltinToolContext context, Chat target,
        bool joinTeam, CancellationToken ct)
    {
        if (!joinTeam && target.TeamId is null)
        {
            return;
        }
        var teamId = target.TeamId;
        if (joinTeam && teamId is null && context.ChatId is { } pcid)
        {
            var parentChat = await db.Chats
                .FirstOrDefaultAsync(c => c.Id == pcid, ct);
            if (parentChat is not null)
            {
                teamId = await TeamService.EnsureRootTeamAsync(
                    db, parentChat, ct);
            }
        }
        if (teamId is not null && target.TeamId is null)
        {
            target.TeamId = teamId;
            target.TeamRole = "member";
        }
    }

    /// <summary>Append da mensagem de resume no topo da árvore do alvo.</summary>
    private static void AppendResumeMessage(
        Chat target, string fullPrompt, long now)
    {
        var userMsg = new ChatMessage
        {
            ChatId = target.Id,
            Role = "user",
            Content = fullPrompt,
            Position = target.Messages.Count == 0
                ? 0 : target.Messages.Max(m => m.Position) + 1,
            Timestamp = now,
            ParentId = BranchService.ResolveLeaf(target)?.Id,
        };
        target.Messages.Add(userMsg);
        target.LeafMessageId = userMsg.Id;
        target.UpdatedAt = now;
    }

    private sealed record ChildWait(
        AppDbContext Db, IServiceScope Scope, BuiltinToolContext Context,
        Chat ChildChat, ChatRun ChildRun, bool AutoMerge, string Link,
        IChatRunDispatcher Dispatcher, RunEventWriter? Events);

    /// <summary>
    /// Aguarda for child de forma assíncrona.
    /// </summary>
    private static async Task<BuiltinToolResult> WaitForChildAsync(
        ChildWait w, CancellationToken ct)
    {
        var db = w.Db; var scope = w.Scope; var context = w.Context;
        var childChat = w.ChildChat; var initialRun = w.ChildRun;
        var autoMerge = w.AutoMerge; var link = w.Link;
        var currentRun = initialRun;
        string? firstInvalidOutput = null;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(TimeoutSeconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(PollMs, ct);
            var currentRunId = currentRun.Id;
            var status = await db.ChatRuns.AsNoTracking()
                .Where(r => r.Id == currentRunId)
                .Select(r => new { r.Status, r.PartialContent, r.Error, r.MetaJson })
                .FirstOrDefaultAsync(ct);
            if (status is null || status.Status
                    is ChatRunStatus.Queued or ChatRunStatus.Running or ChatRunStatus.Paused)
            {
                continue;
            }

            var contract = StructuredOutput.ReadContract(status.MetaJson);
            if (status.Status == ChatRunStatus.Completed && contract is not null)
            {
                var validation = StructuredOutput.Validate(
                    status.PartialContent, contract.SchemaJson);
                if (validation.IsValid)
                {
                    var validResult = new Dictionary<string, object?>
                    {
                        ["childChatId"] = childChat.Id,
                        ["childRunId"] = initialRun.Id,
                        ["outputRunId"] = currentRun.Id,
                        ["status"] = status.Status,
                        ["structured_output"] = validation.Output,
                        ["validation_status"] = "valid",
                        ["validation_error"] = null,
                        ["schema_mode"] = contract.Mode,
                    };
                    var canonicalJson = validation.CanonicalJson ?? "{}";
                    AddOutputAccounting(validResult, canonicalJson);
                    return new BuiltinToolResult(
                        $"{Truncate(canonicalJson, MaxResultChars)}\n\n"
                            + $"(subtarefa concluída com structured output validado — chat filho: {link})"
                            + await AutoMergeNoteAsync(
                                autoMerge, scope, context, childChat, initialRun, ct),
                        validResult);
                }

                firstInvalidOutput ??= status.PartialContent ?? string.Empty;
                if (contract.Attempt == 0)
                {
                    var retry = await StructuredOutput.GetOrCreateRetryAsync(
                        db, w.Dispatcher, currentRun.Id, validation.Error!, ct,
                        w.Events);
                    if (retry is not null)
                    {
                        currentRun = retry;
                        continue;
                    }
                }

                var invalidResult = new Dictionary<string, object?>
                {
                    ["childChatId"] = childChat.Id,
                    ["childRunId"] = initialRun.Id,
                    ["outputRunId"] = currentRun.Id,
                    ["status"] = status.Status,
                    ["structured_output"] = null,
                    ["validation_status"] = "invalid",
                    ["validation_error"] = validation.Error,
                    ["schema_mode"] = contract.Mode,
                };
                string invalidText;
                if (contract.Mode == StructuredOutput.Strict)
                {
                    invalidText = $"Structured output validation failed: {validation.Error}"
                        + $" — chat filho: {link}";
                }
                else
                {
                    AddOutputAccounting(invalidResult, firstInvalidOutput);
                    invalidText = $"{Truncate(firstInvalidOutput, MaxResultChars)}\n\n"
                        + $"⚠️ structured output validation failed: {validation.Error}"
                        + $" — chat filho: {link}";
                }
                return new BuiltinToolResult(
                    invalidText + await AutoMergeNoteAsync(
                        autoMerge, scope, context, childChat, initialRun, ct),
                    invalidResult);
            }

            var result = new Dictionary<string, object?>
            {
                ["childChatId"] = childChat.Id,
                ["childRunId"] = initialRun.Id,
                ["status"] = status.Status,
            };
            if (status.Status == ChatRunStatus.Completed)
            {
                AddOutputAccounting(result, status.PartialContent ?? "(sem conteúdo)");
            }

            // RF-007: validação estrutural do contrato de relatório em
            // waits síncronos — seções mínimas ausentes significam que o
            // relatório não pode ser tratado como plenamente confiável;
            // o aviso é estrutural no resultado e telemetrado, nunca
            // reescrito nem re-executado automaticamente nesta fatia.
            string? reportWarning = null;
            if (status.Status == ChatRunStatus.Completed)
            {
                // RF-007: classificação estrutural do trabalho do filho pelo
                // journal durável de tool calls — edições/escritas e
                // comandos mutantes definem a exigência de revisão do
                // turn-end guard, nunca a prosa do relatório. O workspace
                // de referência é o do contexto do pai — a classificação
                // de risco de comandos é heurística de intenção, não
                // resolução exata de paths do filho.
                var childToolCalls = new List<(string Name, string? Args)>();
                foreach (var payload in await w.Db.ChatRunEvents
                    .Where(e => e.RunId == initialRun.Id && e.Type == "tool_call")
                    .OrderBy(e => e.Seq)
                    .Select(e => e.PayloadJson)
                    .ToListAsync(CancellationToken.None))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(payload);
                        childToolCalls.Add((
                            doc.RootElement.TryGetProperty("name", out var n)
                                ? n.GetString() ?? string.Empty : string.Empty,
                            doc.RootElement.TryGetProperty("args", out var a)
                                ? a.GetString() : null));
                    }
                    catch (JsonException)
                    {
                        // Evento corrompido não contribui evidência.
                    }
                }
                var work = FusionChildWorkClassifier.Classify(
                    childToolCalls, context.WorkspacePath);
                result["child_work_mutating"] = work.HasMutatingWork;
                result["child_work_mutating_calls"] = work.MutatingCalls;
                result["child_work_tool_calls"] = work.ToolCalls;
                if (w.Events is not null)
                {
                    await w.Events.AppendAsync(context.RunId!, "fusion_child_work",
                        new
                        {
                            childRunId = initialRun.Id,
                            mutating = work.HasMutatingWork,
                            mutatingCalls = work.MutatingCalls,
                            toolCalls = work.ToolCalls,
                        }, CancellationToken.None);
                }

                var missing = FusionReportContract.MissingSections(
                    status.PartialContent);
                var complete = missing.Count == 0;
                result["report_contract_status"] = complete ? "complete" : "incomplete";
                if (!complete)
                {
                    result["report_contract_missing"] = missing;
                    reportWarning = "\n\n⚠️ report_contract_status=incomplete"
                        + $" — seções ausentes: {string.Join(", ", missing)}";
                    if (w.Events is not null)
                    {
                        await w.Events.AppendAsync(context.RunId!, "note",
                            new
                            {
                                note = "report_contract_status=incomplete",
                                childRunId = initialRun.Id,
                                missing,
                            }, CancellationToken.None);
                    }
                }
            }

            return status.Status switch
            {
                ChatRunStatus.Completed => new BuiltinToolResult(
                    $"{Truncate(status.PartialContent ?? "(sem conteúdo)", MaxResultChars)}\n\n"
                        + $"(subtarefa concluída — chat filho: {link})"
                        + (reportWarning ?? string.Empty)
                        + await AutoMergeNoteAsync(
                            autoMerge, scope, context, childChat, initialRun, ct),
                    result),
                _ => new BuiltinToolResult(
                    $"Subtarefa terminou como '{status.Status}'"
                        + (status.Error is { } e ? $": {Truncate(e, 500)}" : string.Empty)
                        + $" — chat filho: {link}",
                    result),
            };
        }

        return new BuiltinToolResult(
            $"Subtarefa ainda em andamento após {TimeoutSeconds}s — continua em "
                + $"background; acompanhe o resultado no chat filho: {link}",
            new { childChatId = childChat.Id, childRunId = initialRun.Id, status = "running" });
    }

    /// <summary>
    /// Profundidade da run na cadeia <see cref="ChatRun.ParentRunId"/>
    /// (0 = raiz). Limita o walk a <see cref="MaxDepth"/> — ciclos ou
    /// correntes longas não custam mais que MaxDepth lookups.
    /// </summary>
    private static async Task<int> DepthOfAsync(
        AppDbContext db, ChatRun run, CancellationToken ct)
    {
        var depth = 0;
        var cursor = run.ParentRunId;
        while (cursor is not null && depth < MaxDepth)
        {
            depth++;
            var parentRunId = cursor;
            cursor = await db.ChatRuns.AsNoTracking()
                .Where(r => r.Id == parentRunId)
                .Select(r => r.ParentRunId)
                .FirstOrDefaultAsync(ct);
        }
        return depth;
    }

    /// <summary>
    /// Auto-merge opt-in (SPEC-20261010-worktree-review, <c>merge=true</c>
    /// + <c>wait=true</c>): depois da run filha completar, aplica o diff do
    /// worktree dela no workdir do chat filho. Conflitos nunca são
    /// forçados — voltam listados na nota e o worktree permanece.
    /// </summary>
    private static async Task<string> AutoMergeNoteAsync(
        bool enabled,
        IServiceScope scope,
        BuiltinToolContext context,
        Chat childChat,
        ChatRun childRun,
        CancellationToken ct)
    {
        if (!enabled)
        {
            return string.Empty;
        }
        try
        {
            var worktrees = scope.ServiceProvider
                .GetRequiredService<WorktreeService>();
            var worktree = worktrees.ResolveIsolated(context.UserId, childRun.Id);
            if (worktree is null)
            {
                return "\n\n(merge: a run filha não isolou worktree — nada a aplicar)";
            }
            var repos = scope.ServiceProvider
                .GetRequiredService<WorkspaceRepoService>();
            var mainWorkdir = await repos.ResolveWorkdirAsync(
                context.UserId, childChat.Id, ct);
            var merge = await worktrees.MergeAsync(mainWorkdir, worktree, ct);
            return merge.Merged
                ? $"\n\n(merge: {merge.Applied.Count} arquivo(s) aplicados no workspace)"
                : $"\n\n(merge: PARCIAL — {merge.Conflicts.Count} conflito(s) não "
                    + "aplicados; worktree preservado p/ correção manual: "
                    + string.Join("; ", merge.Conflicts) + ")";
        }
        catch (Exception ex)
        {
            return $"\n\n(merge: falhou — {ex.Message}; worktree preservado)";
        }
    }

    /// <summary>
    /// RF-001 `skills`: system prompt do agente = corpo do arquivo +
    /// conteúdo das skills pessoais ativas cujos slugs estão em
    /// <see cref="AgentDefinition.Skills"/> (mesma resolução do persona —
    /// Skill por Name ou Id, IsActive).
    /// </summary>
    private static async Task<string> ComposeSystemPromptAsync(
        AppDbContext db, BuiltinToolContext context, AgentDefinition agent,
        CancellationToken ct)
    {
        var sb = new System.Text.StringBuilder(agent.SystemPrompt);
        if (agent.Skills.Count > 0)
        {
            var userSkills = await db.Skills.AsNoTracking()
                .Where(s => s.UserId == context.UserId && s.IsActive)
                .ToListAsync(ct);
            var skills = userSkills
                .Where(s => agent.Skills.Contains(s.Name, StringComparer.OrdinalIgnoreCase)
                    || agent.Skills.Contains(s.Id, StringComparer.OrdinalIgnoreCase))
                .OrderBy(s => s.Name, StringComparer.Ordinal);
            foreach (var skill in skills)
            {
                sb.Append("\n\n<skill name=\"").Append(skill.Name).Append("\">\n")
                    .Append(skill.Content).Append("\n</skill>");
            }
        }
        return sb.ToString();
    }

    /// <summary>Nome sem o prefixo <c>builtin:</c>/<c>builtin_</c> do id.</summary>
    private static string StripPrefix(string toolId)
    {
        return PermissionRuleset.BuiltinName(toolId);
    }

    private const int MaxModelRefChars = 256;
    private const string RolePrefix = "role:";

    private static readonly HashSet<string> ValidEfforts =
        new(StringComparer.Ordinal) { "low", "medium", "high", "xhigh", "max" };

    /// <summary>Valida a sintaxe de refs simples/compostas sem resolver folhas.</summary>
    private static bool HasValidModelRefSyntax(string model)
    {
        if (FusionModelRef.IsFusion(model))
        {
            return FusionModelRef.TryParseChain(model, out _, out _);
        }
        if (ChainModelRef.IsChain(model))
        {
            return ChainModelRef.TryParse(model, out _);
        }
        if (AdaptiveModelRef.IsAdaptive(model))
        {
            return AdaptiveModelRef.TryParse(model, out _);
        }
        return true;
    }

    /// <summary>
    /// Valida refs passadas diretamente pelo modelo chamador sem restringir
    /// refs legadas herdadas, que podem conter nomes históricos com espaços.
    /// </summary>
    private static bool IsValidDirectModelRef(string model)
        => model.Length is > 0 and <= MaxModelRefChars
            && !model.StartsWith(RolePrefix, StringComparison.OrdinalIgnoreCase)
            && model.All(c => !char.IsWhiteSpace(c) && !char.IsControl(c))
            && HasValidModelRefSyntax(model);

    /// <summary>
    /// Anexa metadata auditável de overrides de delegação preservando as
    /// demais chaves de <see cref="ChatRun.MetaJson"/>.
    /// </summary>
    private static void AttachDelegationOverrides(
        ChatRun run, string? requestedModel, string? requestedEffort,
        string effectiveModel)
    {
        if (requestedModel is null && requestedEffort is null)
        {
            return;
        }
        JsonObject meta;
        try
        {
            meta = string.IsNullOrWhiteSpace(run.MetaJson)
                ? []
                : JsonNode.Parse(run.MetaJson) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            meta = [];
        }
        var overrides = new JsonObject
        {
            ["effectiveModel"] = effectiveModel,
        };
        if (requestedModel is not null)
        {
            overrides["requestedModel"] = requestedModel;
        }
        if (requestedEffort is not null)
        {
            overrides["requestedEffort"] = requestedEffort;
        }
        meta["delegationOverrides"] = overrides;
        run.MetaJson = meta.ToJsonString();
    }

    /// <summary>
    /// Lê uma cadeia de caracteres da fonte atual.
    /// </summary>
    private static string? ReadString(JsonElement args, string field, int max)
    {
        if (!args.TryGetProperty(field, out var el) || el.ValueKind != JsonValueKind.String
            || el.GetString() is not { } s)
        {
            return null;
        }
        return s.Length > max ? s[..max] : s;
    }

    /// <summary>agent:"ext:{id}" — executa o CLI externo headless
    /// confinado ao workdir (RF-005 external-agent-registry).</summary>
    private static async Task<BuiltinToolResult> RunExternalAgentAsync(
        IServiceScope scope, string extId, string fullPrompt,
        BuiltinToolContext context, CancellationToken ct)
    {
        var external = scope.ServiceProvider
            .GetRequiredService<ExternalAgentService>();
        var extResult = await external.RunDelegateAsync(
            extId, fullPrompt, context.WorkspacePath, context.UserId, ct);
        return new BuiltinToolResult(extResult.Result);
    }

    /// <summary>
    /// Reduz o conteúdo ao limite configurado, preservando o trecho mais relevante.
    /// </summary>
    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";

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

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);
}
