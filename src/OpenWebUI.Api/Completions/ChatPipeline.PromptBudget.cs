using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Context;
using OpenWebUI.Infrastructure.Services;
using OpenWebUI.Infrastructure.SystemPrompt;

namespace OpenWebUI.Api.Completions;

public static partial class ChatPipeline
{
    [LoggerMessage(Level = LogLevel.Debug,
        Message = "Prompt contributor {Type} catalog fallback falhou — fallback omitido.")]
    private static partial void LogCatalogFallbackFailed(ILogger logger, Exception exception, string type);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "prompt_budget_shadow status={Status} sections={Sections} originalChars={OriginalChars} allocatedChars={AllocatedChars} truncated={Truncated} omitted={Omitted} degraded={Degraded}")]
    private static partial void LogPromptBudgetShadow(ILogger logger, PromptBudgetStatus status, int sections,
        long originalChars, long allocatedChars, int truncated, int omitted, int degraded);

    /// <summary>
    /// SPEC-20261021-harness-seams RF-B1/B2: as seções do system prompt
    /// são produzidas por ISystemPromptContributor ordenados — mesma
    /// ordem/conteúdo do systemParts hardcoded original (paridade
    /// verificada pelo teste golden). Um contributor que lança exceção é
    /// pulado com LogWarning — mesma tolerância dos blocos inline.
    /// </summary>
    private sealed record CollectedPromptSection(
        PromptBudgetSection Section, bool Budgeted);

    private sealed record PromptBudgetInput(
        int BudgetChars,
        bool Enabled,
        int ContextWindowTokens,
        bool ModelWindowKnown,
        int ToolSchemaTokens,
        int MediaTokens,
        int OutputReserveTokens,
        int SafetyMarginTokens,
        int ConversationReserveTokens,
        int MaxSharePercent);

    /// <summary>Coleta as seções de um contributor com isolamento de falhas:
    /// erro na contribuição omite a seção; metadata inválida deixa a seção
    /// entrar sem enforcement (comportamento shadow/unavailable documentado).</summary>
    private static async Task CollectContributorSectionsAsync(
        ISystemPromptContributor contributor, PromptContext pctx, ILogger? log,
        List<CollectedPromptSection> entries)
    {
        IReadOnlyList<string>? sections;
        try
        {
            sections = await contributor.ContributeAsync(pctx);
        }
        catch (Exception ex) when (ex is not OperationCanceledException
            and not ModelVariantException)
        {
            log?.LogWarning(ex,
                "Prompt contributor {Type} falhou — seção omitida.",
                contributor.GetType().Name);
            return;
        }
        if (sections is not { Count: > 0 })
        {
            return;
        }

        try
        {
            var catalogs = await CatalogFallbacksAsync(contributor, pctx, log);
            for (var index = 0; index < sections.Count; index++)
            {
                entries.Add(new CollectedPromptSection(new PromptBudgetSection(
                    contributor.ContributorId,
                    contributor.Order,
                    index,
                    contributor.Priority,
                    contributor.Trust,
                    contributor.CacheTier,
                    contributor.MinChars,
                    contributor.MaxChars,
                    contributor.Eviction,
                    contributor.Mandatory,
                    sections[index],
                    index < catalogs.Count ? catalogs[index] : null), true));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException
            and not ModelVariantException)
        {
            // Metadata inválida não derruba a composição: a seção já
            // produzida entra sem enforcement, preservando o comportamento
            // shadow/unavailable documentado.
            log?.LogWarning(ex,
                "Prompt contributor {Type} metadata inválida — seção sem enforcement.",
                contributor.GetType().Name);
            for (var index = 0; index < sections.Count; index++)
            {
                entries.Add(new CollectedPromptSection(new PromptBudgetSection(
                    contributor.GetType().Name, contributor.Order, index,
                    PromptPriority.OptionalHeuristics, PromptTrustLevel.System,
                    contributor.CacheTier, 0, int.MaxValue,
                    PromptEvictionPolicy.OmitWholeSection, false,
                    sections[index]), false));
            }
        }
    }

    private static async Task<(List<string> Static, List<string> Dynamic,
            PromptBudgetResult? Budget, PromptBudgetInput BudgetInput)>
        CollectSystemPartsAsync(
        PromptContext pctx,
        EnrichDeps deps, ILogger? log)
    {
        var entries = new List<CollectedPromptSection>();
        var orderedContributors = deps.PromptContributors.OrderBy(c => c.Order).ToList();
        if (orderedContributors.Count == 0)
        {
            // Sem DI (host headless mínimo/teste avulso): pelo menos o
            // prompt base nunca pode sumir.
            entries.Add(new CollectedPromptSection(new PromptBudgetSection(
                "base-agent-fallback", 0, 0,
                PromptPriority.SafetyInvariant, PromptTrustLevel.System,
                PromptCacheTier.Static, 0, int.MaxValue,
                PromptEvictionPolicy.NeverEvict, true, DefaultSystemPrompt), true));
        }
        foreach (var contributor in orderedContributors)
        {
            await CollectContributorSectionsAsync(contributor, pctx, log, entries);
        }

        // O system do request é instrução de usuário e não pode ser um bypass
        // ilimitado do budget. Ele continua emitido depois dos dynamic parts.
        var requestSystem = pctx.Request.Messages
            .FirstOrDefault(m => m.Role == "system")?.Content;
        if (requestSystem is { Length: > 0 })
        {
            entries.Add(new CollectedPromptSection(new PromptBudgetSection(
                "request-system-instruction", 21, 0,
                PromptPriority.UserInstruction, PromptTrustLevel.User,
                PromptCacheTier.Dynamic, 0, int.MaxValue,
                PromptEvictionPolicy.TruncateTail, false, requestSystem), true));
        }

        var budgetInput = await ResolvePromptBudgetCharsAsync(pctx, deps);
        var budget = EvaluatePromptBudget(
            entries.Where(e => e.Budgeted).Select(e => e.Section).ToList(),
            budgetInput.BudgetChars, log);
        var enforce = await deps.Config.GetAsync(
            "prompt_budget:enabled", true, pctx.Ct);
        budgetInput = budgetInput with { Enabled = enforce && budget is not null };
        if (!enforce || budget is null)
        {
            return (MaterializeUnenforced(entries, PromptCacheTier.Static),
                MaterializeUnenforced(entries, PromptCacheTier.Dynamic),
                budget, budgetInput);
        }
        if (budget.Status is PromptBudgetStatus.MandatoryOverflow)
        {
            throw new PromptBudgetException(budget);
        }

        return (MaterializeEnforced(entries, budget, PromptCacheTier.Static),
            MaterializeEnforced(entries, budget, PromptCacheTier.Dynamic),
            budget, budgetInput);
    }

    /// <summary>Busca fallbacks alinhados sem permitir que falha de fallback omita o corpo completo.</summary>
    private static async Task<IReadOnlyList<string?>> CatalogFallbacksAsync(
        ISystemPromptContributor contributor,
        PromptContext pctx,
        ILogger? log)
    {
        if (contributor.Eviction is not PromptEvictionPolicy.DegradeToCatalogOnly
            || contributor is not ISystemPromptCatalogFallbackContributor fallback)
        {
            return [];
        }
        try
        {
            return await fallback.ContributeCatalogAsync(pctx);
        }
        catch (Exception ex) when (ex is not OperationCanceledException
            and not ModelVariantException)
        {
            if (log is not null)
            {
                var typeName = contributor.GetType().Name;
                LogCatalogFallbackFailed(log, ex, typeName);
            }
            return [];
        }
    }

    /// <summary>Reconstrói a composição antiga byte-a-byte quando enforcement está desligado/indisponível.</summary>
    private static List<string> MaterializeUnenforced(
        IEnumerable<CollectedPromptSection> entries, PromptCacheTier tier) =>
        entries.Where(e => e.Section.CacheTier == tier)
            .Select(e => e.Section.Content)
            .ToList();

    /// <summary>Aplica as decisões sem reordenar os tiers estático/dinâmico.</summary>
    private static List<string> MaterializeEnforced(
        IEnumerable<CollectedPromptSection> entries,
        PromptBudgetResult budget,
        PromptCacheTier tier)
    {
        var allocations = budget.Sections.ToDictionary(
            a => (a.ContributorId, a.Order, a.SectionIndex));
        var parts = new List<string>();
        foreach (var entry in entries.Where(e => e.Section.CacheTier == tier))
        {
            var materialized = !entry.Budgeted || !allocations.TryGetValue(
                    (entry.Section.ContributorId, entry.Section.Order,
                        entry.Section.SectionIndex), out var allocation)
                ? entry.Section.Content
                : PromptBudgetMaterializer.Materialize(entry.Section, allocation);
            if (!string.IsNullOrEmpty(materialized))
            {
                parts.Add(materialized);
            }
        }
        return parts;
    }

    /// <summary>Resolve o budget model-aware com reserves numéricas; nunca lê conteúdo.</summary>
    private static async Task<PromptBudgetInput> ResolvePromptBudgetCharsAsync(
        PromptContext pctx, EnrichDeps deps)
    {
        var hasMedia = pctx.Request.FileIds is { Count: > 0 }
            || pctx.Request.Messages.Any(m =>
                m.FileIds is { Count: > 0 } || m.Images is { Count: > 0 });
        var mediaFloor = hasMedia
            ? Math.Clamp(await deps.Config.GetAsync(
                "prompt_budget:media_reserve_tokens",
                SystemPromptBudgetCalculator.DefaultMediaReserveTokens, pctx.Ct),
                0, 32_768)
            : 0;
        var measuredMedia = hasMedia
            ? await ContextCompactionService.EstimateWindowMediaTokensAsync(
                deps.Db, MediaMeasurementMessages(pctx.Request),
                pctx.User.Id, pctx.Ct)
            : 0;
        var mediaReserve = Math.Max(mediaFloor, measuredMedia);
        var toolSchemaTokens = pctx.Request.Tools is { } tools
            ? ContextTokens.Estimate(tools.Sum(tool => tool.GetRawText().Length))
            : (int?)null;
        var measurement = new ContextWindowMeasurement(
            SystemPromptTokens: 0,
            ToolSchemaTokens: toolSchemaTokens,
            MediaTokens: mediaReserve,
            OutputReserveTokens: ContextWindowOutputReserve.FromRequest(pctx.Request));
        var plan = await new ContextWindowCoordinator(deps.Config)
            .PlanAsync(pctx.Model, measurement, pctx.Ct);
        var share = Math.Clamp(await deps.Config.GetAsync(
            "prompt_budget:max_share_percent",
            SystemPromptBudgetCalculator.DefaultMaxSharePercent, pctx.Ct), 5, 75);
        var conversationReserve = Math.Clamp(await deps.Config.GetAsync(
            "prompt_budget:conversation_reserve_tokens",
            SystemPromptBudgetCalculator.DefaultConversationReserveTokens, pctx.Ct),
            1_024, 32_768);
        var budgetChars = SystemPromptBudgetCalculator.CalculateChars(
            plan.ContextWindowTokens,
            share,
            plan.ToolSchemaTokens,
            plan.MediaTokens,
            plan.OutputReserveTokens,
            plan.SafetyMarginTokens,
            conversationReserve);
        return new PromptBudgetInput(
            budgetChars,
            true,
            plan.ContextWindowTokens,
            plan.ModelWindowKnown,
            plan.ToolSchemaTokens,
            plan.MediaTokens,
            plan.OutputReserveTokens,
            plan.SafetyMarginTokens,
            conversationReserve,
            share);
    }

    /// <summary>Projeta FileIds do request no dono lógico só para medição,
    /// sem mutar nem emitir essas mensagens.</summary>
    private static IReadOnlyList<ChatCompletionMessage> MediaMeasurementMessages(
        ChatCompletionRequest request)
    {
        if (request.FileIds is not { Count: > 0 } requestIds)
        {
            return request.Messages;
        }
        var messages = request.Messages.ToList();
        var distinctRequestIds = requestIds
            .Distinct(StringComparer.Ordinal).ToArray();
        var lastUser = messages.FindLastIndex(m => m.Role == "user");
        if (lastUser < 0)
        {
            messages.Add(new ChatCompletionMessage(
                "user", "", FileIds: distinctRequestIds));
            return messages;
        }
        var merged = (messages[lastUser].FileIds ?? [])
            .Concat(distinctRequestIds)
            .Distinct(StringComparer.Ordinal).ToArray();
        messages[lastUser] = messages[lastUser] with { FileIds = merged };
        return messages;
    }

    /// <summary>Avalia o budget e emite só telemetria agregada, sem copiar conteúdo.</summary>
    private static PromptBudgetResult? EvaluatePromptBudget(
        IReadOnlyList<PromptBudgetSection> sections,
        int budgetChars,
        ILogger? log)
    {
        if (sections.Count == 0)
        {
            return null;
        }
        try
        {
            var result = PromptBudgeter.Allocate(
                sections, budgetChars, accountTierSeparators: true);
            if (log is not null && log.IsEnabled(LogLevel.Debug))
            {
                LogPromptBudgetShadow(log, result.Status, result.Sections.Count,
                    result.OriginalChars, result.AllocatedChars,
                    result.Sections.Count(s => s.Decision
                        is PromptAllocationDecision.TruncatedTail
                        or PromptAllocationDecision.TruncatedMiddle),
                    result.Sections.Count(s => s.Decision is PromptAllocationDecision.Omitted),
                    result.Sections.Count(s => s.Decision
                        is PromptAllocationDecision.DegradedToCatalogOnly));
            }
            return result;
        }
        catch (ArgumentException ex)
        {
            // Metadata inválida de um contributor não pode mudar o prompt nem
            // derrubar o request em modo shadow.
            log?.LogWarning(ex, "prompt_budget_shadow invalid_metadata");
            return null;
        }
    }

}
