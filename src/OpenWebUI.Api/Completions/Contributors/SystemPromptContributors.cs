using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Api.Endpoints;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.SystemPrompt;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Completions.Contributors;

/// <summary>
/// Contribuidores de system prompt (SPEC-20261021-harness-seams RF-B2):
/// cada bloco do antigo <c>systemParts</c> do EnrichRequestAsync virou um
/// contributor com <see cref="ISystemPromptContributor.Order"/> fixo —
/// a concatenação preserva a ordem histórica byte a byte (teste golden).
/// </summary>
public static class SystemPromptContributors
{
    /// <summary>
    /// Conjunto default na ordem histórica — usado por testes e por hosts
    /// que montam contributors manualmente (DI resolve via
    /// <see cref="IEnumerable{ISystemPromptContributor}"/>).
    /// </summary>
    public sealed record ContributorDeps(
        AppDbContext Db, ConfigService Config, RagService Rag,
        WebSearchService WebSearch, WorkspaceRepoService Repos,
        AgentDefinitionService Agents, IConfiguration Configuration,
        InstinctService? Instincts = null);

    /// <summary>
    /// Retorna valor padrão de o item.
    /// </summary>
    public static IReadOnlyList<ISystemPromptContributor> Default(
        ContributorDeps d) =>
    [
        new BaseAgentContributor(),
        new GenContextContributor(d.Db),
        new AlwaysAllowContributor(d.Db),
        new TokenOptimizationContributor(
            new TokenOptimizationService(d.Config, d.Configuration)),
        new SddWorkflowContributor(d.Configuration),
        new CustomModelContributor(d.Db),
        new ModelSkillsContributor(d.Db),
        new FileContextContributor(d.Db, d.Rag),
        new WebSearchContributor(d.WebSearch),
        new MemoriesContributor(d.Db, d.Config),
        new RepoBindingContributor(),
        new AgentMemoryContributor(d.Db, d.Config),
        .. (IEnumerable<ISystemPromptContributor>)(d.Instincts is null
            ? []
            : [new InstinctContributor(d.Instincts, d.Config)]),
        new DelegationPolicyContributor(d.Agents, d.Db),
        new MentionsContributor(),
        new AgentModeContributor(),
    ];
}

/// <summary>Bloco 0: prompt base do assistente (sempre presente).</summary>
public sealed class BaseAgentContributor : ISystemPromptContributor
{
    /// <inheritdoc />
    public int Order => 0;

    /// <inheritdoc />
    public string ContributorId => "base-agent";

    /// <inheritdoc />
    public PromptPriority Priority => PromptPriority.SafetyInvariant;

    /// <inheritdoc />
    public PromptEvictionPolicy Eviction => PromptEvictionPolicy.NeverEvict;

    /// <inheritdoc />
    public bool Mandatory => true;

    /// <summary>
    /// Contribui com contexto para o prompt do sistema de forma assíncrona.
    /// </summary>
    public Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx) =>
        Task.FromResult<IReadOnlyList<string>>([ChatPipeline.DefaultSystemPrompt]);
}

/// <summary>
/// Bloco 0.1: diretiva do preset always-allow
/// (SPEC-20261019-run-autonomy-continue RF-003) — sem ela o modelo encerra
/// o turno perguntando permissão mesmo com o gate auto-aprovado.
/// </summary>
public sealed class AlwaysAllowContributor(AppDbContext db) : ISystemPromptContributor
{
    /// <inheritdoc />
    public int Order => 10;

    /// <inheritdoc />
    public string ContributorId => "always-allow-contract";

    /// <inheritdoc />
    public PromptPriority Priority => PromptPriority.ActiveTaskContract;

    /// <inheritdoc />
    public OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier CacheTier =>
        OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier.Dynamic;

    /// <summary>
    /// Contribui com contexto para o prompt do sistema de forma assíncrona.
    /// </summary>
    public async Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx)
    {
        if (ctx.ChatId is null
            || await db.Chats.AsNoTracking()
                .Where(c => c.Id == ctx.ChatId)
                .Select(c => c.ApprovalPreset)
                .FirstOrDefaultAsync(ctx.Ct) != "always-allow")
        {
            return [];
        }

        return
        [
            "User approvals are set to always-allow: tool permissions are "
                + "auto-granted — do not ask for confirmation before acting. "
                + "Exceptions: tools the owner explicitly marked "
                + "always-ask still require confirmation, and ask for inputs "
                + "only the user can provide (a decision, a secret, or a "
                + "genuinely destructive step).",
        ];
    }
}

/// <summary>
/// Bloco 0.2: instruções curtas das otimizações locais de token
/// (SPEC-20261210-token-optimization). O texto não presume que RTK/Caveman
/// estejam instalados; o runtime falha aberto quando ausentes.
/// </summary>
public sealed class TokenOptimizationContributor(TokenOptimizationService optimizer)
    : ISystemPromptContributor
{
    /// <inheritdoc />
    public int Order => 12;

    /// <inheritdoc />
    public string ContributorId => "token-optimization";

    /// <inheritdoc />
    public PromptEvictionPolicy Eviction => PromptEvictionPolicy.TruncateTail;

    /// <inheritdoc />
    public OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier CacheTier =>
        OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier.Dynamic;

    /// <summary>
    /// Contribui com contexto para o prompt do sistema de forma assíncrona.
    /// </summary>
    public async Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx)
    {
        var config = await optimizer.GetConfigAsync(ctx.Ct);
        if (!config.Enabled || (!config.Rtk && !config.Caveman))
        {
            return [];
        }

        var text = "Token optimization is enabled. Keep answers concise and "
            + "information-dense without omitting exact code, commands, paths, "
            + "errors, caveats, or safety-critical details.";
        if (config.Rtk)
        {
            text += " shell_exec may rewrite commands through rtk; use "
                + "`rtk bypass <command>` only when the command must execute "
                + "without rtk filtering.";
        }
        if (config.Caveman)
        {
            text += " Large shell outputs may be compressed by caveman; when "
                + "a recovery handle is shown, run `caveman retrieve <handle>` "
                + "only if the omitted exact bytes are needed.";
        }
        return [text];
    }
}

/// <summary>
/// Bloco 0.5: ciclo de vida SDD (SPEC-20261023-sdd-orchestrator-prompts
/// cap. B) — emitido quando o workdir contém <c>.specs/</c> ou
/// <c>docs/specs/</c> (detecção <c>auto</c>), ou sempre com
/// <c>Agent:Sdd=on</c>; <c>off</c> desliga. Ensina convenção SPEC/RF/AC,
/// modo entrevista e modo execução TDD.
/// </summary>
public sealed class SddWorkflowContributor(IConfiguration cfg)
    : ISystemPromptContributor
{
    /// <inheritdoc />
    public int Order => 15;

    /// <inheritdoc />
    public string ContributorId => "sdd-workflow";

    /// <inheritdoc />
    public PromptPriority Priority => PromptPriority.ToolingDoctrine;

    /// <inheritdoc />
    public PromptEvictionPolicy Eviction => PromptEvictionPolicy.TruncateMiddle;

    private const string Block =
        "Spec-driven development (SDD) applies in this workspace: "
            + ".specs/SPEC-*.md files are the source of truth for planned "
            + "work — requirements RF-###, acceptance criteria AC-##. "
            + "Lifecycle: Draft → Approved → In implementation → Completed; "
            + "completed SPECs archive under docs/specs/ and the Ticket "
            + "field links a GitHub issue whose label mirrors progress. "
            + "Manage SPECs via builtin_specs (list/show/transition). Two "
            + "modes: (1) Spec-writing — when the request is ambiguous or "
            + "lacks a SPEC, interview the user in rounds (design-tree "
            + "frontier questions), never guess; mark undecided points "
            + "[A DEFINIR] and do not implement — deliver the SPEC. "
            + "(2) Execution — when a SPEC is Approved: deliver it on a "
            + "work branch (create feature/{slug} first if HEAD is a "
            + "protected branch — never commit on it), implement in TDD "
            + "slices (red→green→refactor), tag each test with the "
            + "requirement it covers (\"# Covers RF-001\"), revalidate the "
            + "suite per slice, never pause for permission between slices "
            + "of an approved SPEC, close the cycle alone "
            + "(commit→push→'gh pr create --fill') and move to the next "
            + "Approved SPEC in the queue; keep SPEC/issue status in sync.";

    /// <summary>
    /// Contribui com contexto para o prompt do sistema de forma assíncrona.
    /// </summary>
    public async Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx)
    {
        var mode = cfg["Agent:Sdd"] ?? "auto";
        if (mode.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }
        if (mode.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            var workdir = await ctx.GetWorkdirAsync();
            if (!Path.IsPathRooted(workdir) || !HasSpecSurface(workdir))
            {
                return [];
            }
        }
        return [Block];
    }

    /// <summary>Superfície SDD: <c>.specs/</c> com ao menos uma
    /// <c>SPEC-*.md</c>, ou <c>docs/specs/</c> com arquivos arquivados.</summary>
    private static bool HasSpecSurface(string workdir) =>
        ContainsSpecFile(Path.Combine(workdir, ".specs"))
            || ContainsSpecFile(Path.Combine(workdir, "docs", "specs"));

    /// <summary>
    /// Verifica se spec arquivo está presente.
    /// </summary>
    private static bool ContainsSpecFile(string dir) =>
        Directory.Exists(dir)
            && Directory.EnumerateFiles(dir, "SPEC-*.md",
                SearchOption.TopDirectoryOnly).Any();
}

/// <summary>
/// Bloco 1: modelo personalizado do workspace — redireciona para o base,
/// mescla params e injeta o system prompt custom. Seta
/// <see cref="PromptContext.CustomModel"/> para os contributors seguintes.
/// </summary>
public sealed class CustomModelContributor(AppDbContext db) : ISystemPromptContributor
{
    /// <inheritdoc />
    public int Order => 20;

    /// <inheritdoc />
    public string ContributorId => "custom-model-instruction";

    /// <inheritdoc />
    public PromptPriority Priority => PromptPriority.UserInstruction;

    /// <inheritdoc />
    public PromptTrustLevel Trust => PromptTrustLevel.User;

    /// <inheritdoc />
    public PromptEvictionPolicy Eviction => PromptEvictionPolicy.TruncateTail;

    /// <inheritdoc />
    public OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier CacheTier =>
        OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier.Dynamic;

    /// <summary>
    /// Contribui com contexto para o prompt do sistema de forma assíncrona.
    /// </summary>
    public async Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx)
    {
        // SPEC-20261018-model-variants RF-001: "model#variant" → resolve
        // o modelo base e aplica a variant (settings > params do modelo).
        var (baseRef, variantId) = ModelVariantService.Split(ctx.Model);
        var customModel = await ExecutableModelResolver.ResolveAsync(
            db, ctx.User, ctx.Model, ctx.Ct);

        ctx.CustomModel = customModel;
        if (customModel is null)
        {
            // Modelo provider com "#variant" não declarada → o sufixo não
            // é um id de provider válido; envia o base (variant ignorada).
            if (variantId is not null)
            {
                ctx.Model = baseRef;
            }
            return [];
        }

        ApplyModelAndVariant(ctx, customModel, baseRef, variantId);
        MergeCustomParams(ctx, customModel.ParamsJson);

        return string.IsNullOrWhiteSpace(customModel.SystemPrompt)
            ? []
            : [customModel.SystemPrompt];
    }

    /// <summary>Model id servido + variant (RF-001).</summary>
    private static void ApplyModelAndVariant(
        PromptContext ctx, ModelEntry customModel, string baseRef, string? variantId)
    {
        if (!string.IsNullOrWhiteSpace(customModel.BaseModelId))
        {
            ctx.Model = customModel.BaseModelId;
        }
        else if (variantId is not null)
        {
            // Sem BaseModelId o id servido é o do próprio entry — tira o
            // sufixo #variant antes de enviar ao provider.
            ctx.Model = customModel.Id;
        }

        if (variantId is not null)
        {
            var variant = ModelVariantService.Resolve(
                customModel.MetaJson, variantId);
            if (variant is null)
            {
                throw new ModelVariantException(
                    $"unknown variant '{variantId}' para o modelo '{baseRef}'.");
            }
            ApplyVariant(ctx, variant);
        }
    }

    /// <summary>Mescla ParamsJson do modelo (perde para persona/request).</summary>
    private static void MergeCustomParams(PromptContext ctx, string? paramsJson)
    {
        if (string.IsNullOrWhiteSpace(paramsJson))
        {
            return;
        }
        try
        {
            var customParams = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                paramsJson);
            if (customParams is not null)
            {
                ctx.Parameters ??= [];
                foreach (var (key, value) in customParams)
                {
                    ctx.Parameters.TryAdd(key, value);
                }
            }
        }
        catch (JsonException)
        {
            // Payload auxiliar malformado — segue sem ele.
        }
    }

    /// <summary>Settings da variant vencem params do modelo (merge profundo).</summary>
    private static void ApplyVariant(PromptContext ctx, ModelVariant variant)
    {
        if (variant.Settings is not null)
        {
            ctx.Parameters ??= [];
            foreach (var (key, value) in variant.Settings)
            {
                // TryAdd: params do request/persona já semeados vencem a
                // variant; params do modelo (TryAdd abaixo) perdem para ela —
                // ordem provider < model < variant < persona/command (RF-001).
                ctx.Parameters.TryAdd(key, value is null
                    ? null!
                    : JsonSerializer.Deserialize<JsonElement>(
                        value.ToJsonString()));
            }
        }
        if (variant.Headers is { Count: > 0 } headers)
        {
            ctx.ExtraHeaders = headers.ToDictionary(
                kv => kv.Key, kv => kv.Value?.GetValue<string>() ?? string.Empty,
                StringComparer.OrdinalIgnoreCase);
        }
        if (variant.Body is not null)
        {
            ctx.ExtraBody = (JsonObject)variant.Body.DeepClone();
        }
        ctx.CacheFormat = variant.CacheFormat;
    }
}

/// <summary>
/// Bloco 1.5: skills anexadas ao modelo custom (MetaJson.skill_ids) —
/// conteúdo das skills ativas vira seções de prompt.
/// </summary>
public sealed class ModelSkillsContributor(AppDbContext db)
    : ISystemPromptCatalogFallbackContributor
{
    /// <inheritdoc />
    public int Order => 30;

    /// <inheritdoc />
    public string ContributorId => "model-skills";

    /// <inheritdoc />
    public PromptPriority Priority => PromptPriority.MemoryAndSkills;

    /// <inheritdoc />
    public PromptTrustLevel Trust => PromptTrustLevel.WorkspaceUntrusted;

    /// <inheritdoc />
    public PromptEvictionPolicy Eviction => PromptEvictionPolicy.DegradeToCatalogOnly;

    /// <inheritdoc />
    public OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier CacheTier =>
        OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier.Dynamic;

    /// <summary>
    /// Contribui com contexto para o prompt do sistema de forma assíncrona.
    /// </summary>
    public async Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx)
    {
        var skills = await LoadAttachedSkillsAsync(ctx);
        return skills.Select(s => s.Content)
            .Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string?>> ContributeCatalogAsync(PromptContext ctx)
    {
        var skills = await LoadAttachedSkillsAsync(ctx);
        return skills.Select(s =>
        {
            var description = string.IsNullOrWhiteSpace(s.Description)
                ? "(sem descrição)" : s.Description!.Replace('\n', ' ');
            return (string?)$"## Skill: {s.Name}\n- {s.Name} — {description}";
        }).ToList();
    }

    /// <summary>Carrega skills ativas anexadas ao modelo.</summary>
    private async Task<List<(string Name, string? Description, string Content)>>
        LoadAttachedSkillsAsync(PromptContext ctx)
    {
        if (ctx.Items.TryGetValue(typeof(ModelSkillsContributor), out var cached)
            && cached is List<(string Name, string? Description, string Content)> memoized)
        {
            return memoized;
        }
        if (ctx.CustomModel?.MetaJson is null)
        {
            return [];
        }

        try
        {
            using var meta = JsonDocument.Parse(ctx.CustomModel.MetaJson);
            if (!meta.RootElement.TryGetProperty("skill_ids", out var skillIds)
                || skillIds.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var ids = skillIds.EnumerateArray()
                .Select(e => e.GetString()).Where(s => s is not null)
                .Select(s => s!).ToList();
            var rows = await db.Skills.AsNoTracking()
                .Where(s => ids.Contains(s.Id) && s.IsActive)
                .Select(s => new { s.Id, s.Name, s.Description, s.Content })
                .ToListAsync(ctx.Ct);
            var skills = rows
                .Select(s => (s.Name, s.Description, s.Content))
                .Where(s => !string.IsNullOrWhiteSpace(s.Content))
                .ToList();
            ctx.Items[typeof(ModelSkillsContributor)] = skills;
            return skills;
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

/// <summary>
/// Bloco 2: contexto de arquivos/referências (anexos + #arquivo/#coleção)
/// — top-K por similaridade com embeddings; fallback de texto integral.
/// </summary>
public sealed class FileContextContributor(AppDbContext db, RagService rag)
    : ISystemPromptContributor
{
    /// <inheritdoc />
    public int Order => 40;

    /// <inheritdoc />
    public string ContributorId => "file-context";

    /// <inheritdoc />
    public PromptPriority Priority => PromptPriority.ProjectContext;

    /// <inheritdoc />
    public PromptTrustLevel Trust => PromptTrustLevel.External;

    /// <inheritdoc />
    public PromptEvictionPolicy Eviction => PromptEvictionPolicy.TruncateTail;

    /// <inheritdoc />
    public OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier CacheTier =>
        OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier.Dynamic;

    /// <summary>
    /// Contribui com contexto para o prompt do sistema de forma assíncrona.
    /// </summary>
    public async Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx)
    {
        var referenced = await ChatPipeline.ResolveReferenceFileIdsAsync(
            ctx.LastUserText, ctx.User.Id, db, ctx.Ct);
        // attachments-v2: FileIds do request viram blocos <file> na
        // mensagem do usuário (ChatPipeline §4.6) — o contributor fica só
        // com as referências "#nome" resolvidas via RAG.
        var scopedFileIds = referenced.Distinct().ToList();
        if (scopedFileIds.Count == 0)
        {
            return [];
        }

        var fileContext = ctx.LastUserText.Length > 0
            ? await rag.RetrieveAsync(ctx.User.Id, ctx.LastUserText, scopedFileIds, ctx.Ct)
            : null;
        fileContext ??= await FileEndpoints.BuildFileContextAsync(
            scopedFileIds, ctx.User.Id, db, ctx.Ct);
        return string.IsNullOrEmpty(fileContext) ? [] : [fileContext];
    }
}

/// <summary>Bloco 2.5: resultados de busca web como contexto com fontes.</summary>
public sealed class WebSearchContributor(WebSearchService webSearch)
    : ISystemPromptContributor
{
    /// <inheritdoc />
    public int Order => 50;

    /// <inheritdoc />
    public string ContributorId => "web-search-context";

    /// <inheritdoc />
    public PromptPriority Priority => PromptPriority.ProjectContext;

    /// <inheritdoc />
    public PromptTrustLevel Trust => PromptTrustLevel.External;

    /// <inheritdoc />
    public OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier CacheTier =>
        OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier.Dynamic;

    /// <summary>
    /// Contribui com contexto para o prompt do sistema de forma assíncrona.
    /// </summary>
    public async Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx)
    {
        if (ctx.Request.WebSearch != true || ctx.LastUserText.Length == 0)
        {
            return [];
        }

        try
        {
            var results = await webSearch.SearchAsync(ctx.LastUserText, count: 5, ctx.Ct);
            if (results is not { Count: > 0 })
            {
                return [];
            }

            var lines = results.Select((r, i) =>
                $"[{i + 1}] {r.Title}\nURL: {r.Url}\n{r.Snippet}");
            return
            [
                "Resultados da busca web (use-os para responder e cite as fontes como [n]):\n"
                    + string.Join("\n\n", lines),
            ];
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return [];
        }
    }
}

/// <summary>Bloco 3: memórias persistentes do usuário (admin flag on).</summary>
public sealed class MemoriesContributor(AppDbContext db, ConfigService config)
    : ISystemPromptContributor
{
    /// <inheritdoc />
    public int Order => 60;

    /// <inheritdoc />
    public string ContributorId => "memories";

    /// <inheritdoc />
    public PromptPriority Priority => PromptPriority.MemoryAndSkills;

    /// <inheritdoc />
    public PromptTrustLevel Trust => PromptTrustLevel.User;

    /// <inheritdoc />
    public PromptEvictionPolicy Eviction => PromptEvictionPolicy.TruncateTail;

    /// <inheritdoc />
    public OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier CacheTier =>
        OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier.Dynamic;

    /// <summary>
    /// Contribui com contexto para o prompt do sistema de forma assíncrona.
    /// </summary>
    public async Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx)
    {
        var adminConfig = await config.GetAdminConfigAsync(ctx.Ct);
        if (!adminConfig.EnableMemories)
        {
            return [];
        }

        var memories = await db.Memories.AsNoTracking()
            .Where(m => m.UserId == ctx.User.Id)
            .Select(m => m.Content)
            .ToListAsync(ctx.Ct);
        return memories.Count == 0
            ? []
            : ["Memórias do usuário:\n" + string.Join("\n", memories.Select(m => $"- {m}"))];
    }
}

/// <summary>
/// Bloco 3.5: binding do workspace + instruções do projeto (AGENTS.md →
/// CLAUDE.md → .cursor/rules → README, cap 32KB) num bloco marcado.
/// </summary>
public sealed class RepoBindingContributor : ISystemPromptContributor
{
    /// <inheritdoc />
    public int Order => 70;

    /// <inheritdoc />
    public string ContributorId => "repo-binding-orientation";

    /// <inheritdoc />
    public PromptPriority Priority => PromptPriority.WorkspaceInstruction;

    /// <inheritdoc />
    public PromptTrustLevel Trust => PromptTrustLevel.WorkspaceTrusted;

    /// <inheritdoc />
    public PromptEvictionPolicy Eviction => PromptEvictionPolicy.TruncateTail;

    /// <summary>
    /// Contribui com contexto para o prompt do sistema de forma assíncrona.
    /// </summary>
    public async Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx)
    {
        var repoBinding = await ctx.GetRepoBindingAsync();
        if (repoBinding is null)
        {
            return [];
        }

        var parts = new List<string>
        {
            $"Repositório vinculado ao workspace: {repoBinding.Repo} " +
                $"(branch '{repoBinding.Branch}'). As tools de arquivo e shell " +
                "operam dentro do checkout desse repositório — a raiz do " +
                "workspace é a raiz do repo.",
        };

        var workdir = await ctx.GetWorkdirAsync();
        foreach (var entry in SkillDiscoveryService.LoadProjectInstructionFiles(workdir))
        {
            var source = System.Security.SecurityElement.Escape(entry.RelativePath);
            parts.Add(
                $"<project_instructions source=\"{source}\">\n" +
                entry.Content +
                (entry.Truncated ? "\n[…truncated]" : string.Empty) +
                "\n</project_instructions>");
        }

        return parts;
    }
}

/// <summary>
/// Bloco 3.5a: memórias duráveis do agente (SPEC-20261010-agent-memory +
/// memsync em camadas) — 12 mais recentes, globais + do repo bound, cap
/// ~1800 chars, em bloco <c>&lt;agent_memory&gt;</c> com ressalva
/// não-autoritativa.
/// </summary>
public sealed class AgentMemoryContributor(AppDbContext db, ConfigService config)
    : ISystemPromptContributor
{
    /// <inheritdoc />
    public int Order => 80;

    /// <inheritdoc />
    public string ContributorId => "agent-memory";

    /// <inheritdoc />
    public PromptPriority Priority => PromptPriority.MemoryAndSkills;

    /// <inheritdoc />
    public PromptTrustLevel Trust => PromptTrustLevel.User;

    /// <inheritdoc />
    public PromptEvictionPolicy Eviction => PromptEvictionPolicy.TruncateTail;

    /// <inheritdoc />
    public OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier CacheTier =>
        OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier.Dynamic;

    /// <summary>
    /// Contribui com contexto para o prompt do sistema de forma assíncrona.
    /// </summary>
    public async Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx)
    {
        var memAdminOff = await config.GetAsync<bool?>(
            "memsync.enabled", null, ctx.Ct) == false;
        var memEnabled = !memAdminOff
            && (await config.GetAsync<bool?>(
                    $"u:{ctx.User.Id}:memsync.enabled", null, ctx.Ct)
                ?? await config.GetAsync("memsync.enabled", true, ctx.Ct));
        if (!memEnabled)
        {
            return [];
        }

        var repoBinding = await ctx.GetRepoBindingAsync();
        var boundRepoSlug = repoBinding?.Repo.ToLowerInvariant();
        var memories = await db.AgentMemories.AsNoTracking()
            .Where(m => m.UserId == ctx.User.Id
                && (m.Scope == "global"
                    || (boundRepoSlug != null && m.RepoSlug == boundRepoSlug)))
            .OrderByDescending(m => m.UpdatedAt)
            .Take(12)
            .Select(m => new { m.Title, m.Scope, m.RepoSlug, m.Content })
            .ToListAsync(ctx.Ct);
        if (memories.Count == 0)
        {
            return [];
        }

        var lines = memories.Select(m =>
            $"- [{m.Scope}{(m.RepoSlug is not null ? $" {m.RepoSlug}" : "")}] "
            + $"{m.Title}: {m.Content}");
        var block = "<agent_memory>\n(memórias derivadas de sessões "
            + "anteriores — heurísticas, podem estar desatualizadas)\n"
            + string.Join("\n", lines) + "\n</agent_memory>";
        return [block.Length <= 1800 ? block : block[..1800] + "\n…\n</agent_memory>"];
    }
}

/// <summary>
/// Bloco 3.5c: política de delegação (SPEC-20261023 cap. C) — emitida
/// quando há agentes declarativos no catálogo ou o chat pertence a um
/// team; orienta "delegue ao especialista" (leader fatia/revisa, members
/// executam).
/// </summary>
public sealed class DelegationPolicyContributor(
    AgentDefinitionService agents, AppDbContext db)
    : ISystemPromptContributor
{
    /// <inheritdoc />
    public int Order => 85;

    /// <inheritdoc />
    public string ContributorId => "delegation-policy";

    /// <inheritdoc />
    public PromptPriority Priority => PromptPriority.ToolingDoctrine;

    /// <inheritdoc />
    public PromptEvictionPolicy Eviction => PromptEvictionPolicy.TruncateMiddle;

    /// <inheritdoc />
    public OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier CacheTier =>
        OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier.Dynamic;

    /// <summary>
    /// Contribui com contexto para o prompt do sistema de forma assíncrona.
    /// </summary>
    public async Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx)
    {
        var workdir = await ctx.GetWorkdirAsync();
        var catalog = await agents.ListAsync(
            ctx.User.Id, workdir.Length > 0 ? workdir : null, ctx.Ct);
        var inTeam = ctx.ChatId is not null
            && await db.Chats.AsNoTracking()
                .Where(c => c.Id == ctx.ChatId)
                .Select(c => c.TeamId)
                .FirstOrDefaultAsync(ctx.Ct) is not null;
        if (catalog.Count == 0 && !inTeam)
        {
            return [];
        }

        return
        [
            "Specialist delegation: for multi-slice or specialized work "
                + "prefer builtin_delegate_task with an agent or persona "
                + "matching the task type — query builtin_agent_catalog "
                + "before choosing. As leader you plan, slice, assign and "
                + "review; members execute. Use team:true + resume_chat_id "
                + "for continuity across runs.",
            // SPEC-20261031-sidekick-orchestration RF-003/RF-006: handoff
            // disciplinado + retenção do lead.
            "Handoff protocol (delegate_task): write each handoff with "
                + "## Goal, ## Frozen inputs (results you already derived, "
                + "with paths/values — the sidekick must not re-derive them), "
                + "## Exact commands (verbatim), ## Done criteria and "
                + "## Report contract. Carry code, not prose: exact snippet "
                + "beats description. Consolidate related tasks in one brief.",
            "Lead retention — never delegate: judgment calls, queries to "
                + "shared systems (the exact query text is yours), "
                + "correctness-critical work (data analysis/evals), complex "
                + "rendered UI, conversation with the user, and the diff "
                + "review before landing. A sidekick blocked 2-3 times or by "
                + "environment/credentials hands back with evidence.",
            "Sidekick report contract: every delegate result should arrive "
                + "as ## Done / ## Evidence (paths + commands + relevant "
                + "output) / ## Deviations / ## Pending — standalone. If a "
                + "section is missing, ask the sidekick for the complement "
                + "before acting on the result.",
        ];
    }
}

/// <summary>
/// Bloco 3.5a+: disciplina de loop do agente
/// (SPEC-20261031-agent-prompt-pack RF-007) — regras de delegação e
/// verify-once, sempre emitidas (mesmo sem catálogo de especialistas;
/// valem para o tool-call loop comum).
/// </summary>
public sealed class AgentDisciplineContributor : ISystemPromptContributor
{
    /// <inheritdoc />
    public int Order => 86;

    /// <inheritdoc />
    public string ContributorId => "agent-discipline";

    /// <inheritdoc />
    public PromptPriority Priority => PromptPriority.ToolingDoctrine;

    /// <inheritdoc />
    public PromptEvictionPolicy Eviction => PromptEvictionPolicy.TruncateMiddle;

    /// <summary>
    /// Contribui com contexto para o prompt do sistema de forma assíncrona.
    /// </summary>
    public Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx) =>
        Task.FromResult<IReadOnlyList<string>>(
        [
            "Disciplina de delegação: ao delegar (builtin_delegate_task) "
                + "escreva instruções completas e autossuficientes — o "
                + "executor não vê esta conversa; inclua arquivos, "
                + "contexto e critério de pronto. Nunca delegue trabalho "
                + "que você pode fazer num único tool call.",
            "Verify-once: após cada ação com efeito (edição, execução, "
                + "escrita), verifique o resultado UMA vez no próximo "
                + "passo e siga em frente — não re-verifique o mesmo "
                + "estado em loops; se algo falhou duas vezes, mude de "
                + "abordagem em vez de tentar de novo igual.",
        ]);
}

/// <summary>
/// Bloco 3.5b: menções @path do composer — cada chip vira
/// <c>&lt;file path="…"&gt;</c> (cap 16KB/arquivo, 64KB total; fora do
/// jail é descartado em silêncio). Chips <c>ref:alias</c> anexam a
/// referência nomeada: descrição + listing (cap 2000) viram bloco
/// <c>&lt;reference&gt;</c> e o alias entra em
/// <see cref="PromptContext.AttachedRefs"/> (RF-002/RF-003).
/// </summary>
public sealed class MentionsContributor(ReferenceService? refs = null)
    : ISystemPromptContributor
{
    /// <inheritdoc />
    public int Order => 90;

    /// <inheritdoc />
    public string ContributorId => "mentions-context";

    /// <inheritdoc />
    public PromptPriority Priority => PromptPriority.ProjectContext;

    /// <inheritdoc />
    public PromptTrustLevel Trust => PromptTrustLevel.User;

    /// <inheritdoc />
    public PromptEvictionPolicy Eviction => PromptEvictionPolicy.TruncateTail;

    /// <inheritdoc />
    public OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier CacheTier =>
        OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier.Dynamic;

    /// <summary>
    /// Contribui com contexto para o prompt do sistema de forma assíncrona.
    /// </summary>
    public async Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx)
    {
        if (ctx.Request.MentionPaths is not { Count: > 0 } mentionPaths)
        {
            return [];
        }

        var filePaths = mentionPaths
            .Where(p => !ReferenceService.TrySplitRef(p, out _, out _))
            .ToList();
        var sections = new List<string>();

        if (refs is not null)
        {
            foreach (var raw in mentionPaths)
            {
                if (await TryAttachRefAsync(raw, ctx) is { } block)
                {
                    sections.Add(block);
                }
            }
        }

        if (filePaths.Count > 0)
        {
            var mentionWorkdir = await ctx.GetWorkdirAsync();
            var mentions = await WorkspaceMentionContext.BuildAsync(
                mentionWorkdir, filePaths, ctx.Ct);
            if (!string.IsNullOrEmpty(mentions))
            {
                sections.Add(mentions);
            }
        }

        return sections;
    }

    /// <summary>
    /// Menção <c>ref:alias</c> → bloco <c>&lt;reference&gt;</c> com
    /// descrição + listing capado; marca o alias em
    /// <see cref="PromptContext.AttachedRefs"/>. Null quando a menção
    /// não é ref ou o alias não resolve (drop silencioso).
    /// </summary>
    private async Task<string?> TryAttachRefAsync(string raw, PromptContext ctx)
    {
        if (!ReferenceService.TrySplitRef(raw, out var alias, out _))
        {
            return null;
        }
        var resolved = await refs!.ResolveAsync(ctx.User.Id, alias, ctx.Ct);
        if (resolved is null)
        {
            return null; // alias inexistente/inacessível — drop silencioso
        }

        ctx.AttachedRefs.Add(alias);
        var tree = await ReferenceService.ListTreeAsync(resolved, ctx.Ct);
        var block = new StringBuilder($"<reference alias=\"{alias}\">");
        if (!string.IsNullOrWhiteSpace(resolved.Entry.Description))
        {
            block.Append('\n').Append(resolved.Entry.Description.Trim());
        }
        if (resolved.Warning is not null)
        {
            block.Append("\n[aviso] ").Append(resolved.Warning);
        }
        block.Append("\nLeitura via ref://").Append(alias)
            .Append("/caminho (somente-leitura). Arquivos:\n");
        foreach (var p in tree)
        {
            block.Append("- ").Append(p).Append('\n');
        }
        if (tree.Count >= ReferenceService.MaxListingPaths)
        {
            block.Append($"[… truncado em {ReferenceService.MaxListingPaths} paths]");
        }
        return block.Append("</reference>").ToString();
    }
}

/// <summary>
/// Bloco 3.6: diretiva do modo do agente — plan (leitura livre, execução
/// via preset, escrita só de planos/SPECs + plan_exit, com template SDD),
/// chat (workspace scratch da conversa) ou build (loop de entrega
/// implementar → testar → revalidar → commit+push+PR).
/// </summary>
public sealed class AgentModeContributor : ISystemPromptContributor
{
    /// <inheritdoc />
    public int Order => 100;

    /// <inheritdoc />
    public string ContributorId => "agent-mode";

    /// <inheritdoc />
    public PromptPriority Priority => PromptPriority.ActiveTaskContract;

    /// <inheritdoc />
    public PromptEvictionPolicy Eviction => PromptEvictionPolicy.NeverEvict;

    /// <inheritdoc />
    public bool Mandatory => true;

    /// <inheritdoc />
    public OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier CacheTier =>
        OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier.Dynamic;

    /// <summary>
    /// Contribui com contexto para o prompt do sistema de forma assíncrona.
    /// </summary>
    public Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx)
    {
        if (PermissionRuleset.Normalize(ctx.AgentMode) == PermissionRuleset.PlanMode)
        {
            return Task.FromResult<IReadOnlyList<string>>(
            [
                // SPEC-20261030-plan-exec-analysis: o plan deixou de ser
                // somente-leitura — exec anunciada via preset (build/testes/
                // git para análise) e escrita restrita a artefatos de
                // planejamento (SPECs/planos em markdown).
                "Modo PLAN ativo: você está em modo de planejamento — o foco é "
                    + "analisar e produzir a SPEC, não implementar. Leitura do "
                    + "workspace é livre; builds, testes e comandos git "
                    + "(status/diff/log/clone/commit das SPECs) rodam via "
                    + "shell_exec mediante aprovação do usuário; a única "
                    + "escrita permitida é de documentos de planejamento em "
                    + "markdown (*.md, .openwebui/plans/, .specs/, docs/specs/). "
                    + "NÃO edite código-fonte nem faça mutações fora desse "
                    + "escopo. "
                    + PlanSpecTemplate.Prompt
                    + " Produza o plano DETALHADO — itens ordenados, "
                    + "arquivos-alvo e critério de aceite por item. "
                    + "Quando o usuário sinalizar aprovação do plano "
                    + "(por texto — 'aprovado', 'pode implementar', 'ok', "
                    + "'vai' — ou pelo botão), chame builtin_plan_exit "
                    + "IMEDIATAMENTE: é a única transição para o modo "
                    + "build, onde a execução acontece. Nunca comece a "
                    + "implementar sem ela (Status = Approved).",
            ]);
        }

        if (PermissionRuleset.Normalize(ctx.AgentMode) == PermissionRuleset.ChatMode)
        {
            return Task.FromResult<IReadOnlyList<string>>(
            [
                // SPEC-20261027-scratch-workspace: a conversa tem pasta
                // própria (workspaces/{u}/scratch/{chat}) — file/shell
                // tools a usam quando o pedido exige, via preset de
                // aprovação. Sem convite a explorar: resposta direta.
                "Modo CHAT ativo: responda de forma direta ao pedido. Caso "
                    + "ele exija ler ou criar arquivos, a conversa tem uma "
                    + "pasta de trabalho própria — tools de arquivo/shell "
                    + "operam nela mediante aprovação do usuário. Se o "
                    + "pedido pedir planejamento ou uma SPEC, chame "
                    + "builtin_mode_switch com mode='plan'; se pedir "
                    + "implementação/codificação direta, mode='build' — a "
                    + "troca é instantânea e você já prossegue no novo "
                    + "modo.",
            ]);
        }

        // Modo BUILD: sem o bloco o agente parava a cada etapa pedindo
        // permissão para commit/push/PR (incidente: usuário precisou pedir
        // 4× e o agente devolveu um link "crie o PR" em vez de abri-lo).
        // O mesmo chat mostrou: testes nunca executados (só build) com
        // declaração de "validado", commit parcial e turnos encerrados
        // listando próximos passos — as cláusulas extras cobrem isso.
        return Task.FromResult<IReadOnlyList<string>>(
        [
            "Modo BUILD ativo: execute o trabalho de ponta a ponta, um item "
                + "de cada vez — para cada tarefa: implemente, escreva ou "
                + "ajuste os testes do que implementou e revalide com "
                + "build + testes antes de seguir para o próximo item; "
                + "nunca avance com validação quebrada nem pule a etapa de "
                + "testes, e nunca declare nada 'implementado/validado' "
                + "sem a saída real do comando — afirmar não é validar. "
                + "Não encerre o turno com itens pendentes na lista de "
                + "tarefas: 'próximos passos' se implementa, não se lista. "
                + "Ao terminar a entrega, feche o ciclo sozinho: revise "
                + "git status — se a branch corrente for protegida "
                + "(main/master), crie primeiro uma branch de trabalho "
                + "com 'git checkout -b feature/{slug}' (nunca commite "
                + "direto nela) — depois commite TODAS as alterações da "
                + "tarefa (commit parcial é entrega quebrada), faça push "
                + "com 'git push -u origin HEAD' e abra o PR com "
                + "'gh pr create --fill' (GH_TOKEN já está na env) para "
                + "o usuário revisar — nunca entregue apenas um link "
                + "'crie o PR' nem delegue a etapa final; feito isso, "
                + "siga para a próxima tarefa da fila sem pedir "
                + "confirmação. Para tarefas multi-etapa use "
                + "builtin_dev_pipeline (orquestra implement→test→validate→"
                + "commit→push→PR no servidor); para validação pontual use "
                + "builtin_agent_validate. Merge na branch protegida segue "
                + "exigindo aprovação humana.",
        ]);
    }
}

/// <summary>
/// Índice leve das tools deferidas (SPEC-20261031-tool-search-deferred
/// RF-002): com deferral ativo o system prompt mostra "## Available on
/// demand" com uma linha por tool em vez do schema completo. Sem tools
/// deferidas o contributor não emite nada — prompt idêntico ao atual.
/// </summary>
public sealed class DeferredToolIndexContributor(
    DeferredToolState state)
    : ISystemPromptContributor
{
    /// <inheritdoc />
    public int Order => 84;

    /// <inheritdoc />
    public string ContributorId => "deferred-tool-index";

    /// <inheritdoc />
    public PromptPriority Priority => PromptPriority.ToolingDoctrine;

    /// <summary>
    /// Contribui com contexto para o prompt do sistema de forma assíncrona.
    /// </summary>
    public Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx)
    {
        if (ctx.ChatId is not { } chatId || !state.IsActive(chatId))
        {
            return Task.FromResult<IReadOnlyList<string>>([]);
        }
        var block = ToolIndexService.BuildIndex(state.Deferred(chatId));
        return Task.FromResult<IReadOnlyList<string>>(
            block is null ? [] : [block]);
    }
}

/// <summary>
/// System prompt do wizard de geração
/// (SPEC-20261027-context-gen-wizard RF-004): quando a run traz
/// <c>Params["gen_context"]</c>, injeta o prompt restritivo construído
/// pelo <see cref="PromptBuilderService"/> a partir do contexto salvo —
/// validado de novo na borda e sempre limitado ao dono da run (nunca
/// vaza contexto de outro usuário).
/// </summary>
public sealed class GenContextContributor(AppDbContext db)
    : ISystemPromptContributor
{
    /// <inheritdoc />
    public int Order => 5;

    /// <inheritdoc />
    public string ContributorId => "generation-context";

    /// <inheritdoc />
    public PromptPriority Priority => PromptPriority.ActiveTaskContract;

    /// <inheritdoc />
    public PromptTrustLevel Trust => PromptTrustLevel.User;

    /// <inheritdoc />
    public OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier CacheTier =>
        OpenWebUI.Infrastructure.SystemPrompt.PromptCacheTier.Dynamic;

    /// <summary>
    /// Contribui com contexto para o prompt do sistema de forma assíncrona.
    /// </summary>
    public async Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx)
    {
        if (ctx.Request.Params?.TryGetValue("gen_context", out var raw) != true)
        {
            return [];
        }

        var ctxId = raw switch
        {
            string s => s,
            JsonElement el when el.ValueKind == JsonValueKind.String => el.GetString(),
            _ => null,
        };
        if (string.IsNullOrWhiteSpace(ctxId))
        {
            return [];
        }

        var entry = await db.GenerationContexts.AsNoTracking()
            .FirstOrDefaultAsync(
                g => g.Id == ctxId && g.UserId == ctx.User.Id, ctx.Ct);
        if (entry is null
            || !GenContextValidator.TryParse(entry.Json, out var gen, out _))
        {
            return [];
        }

        return [PromptBuilderService.BuildSystemPrompt(gen!)];
    }
}
