using System.Security.Cryptography;
using System.Text;

namespace OpenWebUI.Infrastructure.SystemPrompt;

/// <summary>
/// Allocator determinístico de seções de system prompt. Calcula decisões e
/// metadata estrutural/hash sem copiar conteúdo; a materialização das decisões
/// é responsabilidade da composição que consome o resultado.
/// </summary>
public static class PromptBudgeter
{
    /// <summary>
    /// Aloca seções em um orçamento de caracteres. O resultado é ordenado
    /// deterministicamente e contém apenas metadata estrutural/hash.
    /// </summary>
    /// <param name="sections">Seções de entrada.</param>
    /// <param name="budgetChars">Orçamento total positivo em caracteres.</param>
    /// <param name="accountTierSeparators">Quando true, reserva os separadores
    /// interseções do join de cada cache tier sem copiar conteúdo.</param>
    /// <returns>Decisões tipadas de alocação.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Orçamento não positivo.</exception>
    /// <exception cref="ArgumentException">Metadata de seção inconsistente.</exception>
    public static PromptBudgetResult Allocate(
        IEnumerable<PromptBudgetSection> sections, int budgetChars,
        bool accountTierSeparators = false)
    {
        if (budgetChars <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(budgetChars), budgetChars, "budget deve ser positivo.");
        }
        ArgumentNullException.ThrowIfNull(sections);

        var ordered = sections
            .OrderBy(s => (int)s.Priority)
            .ThenBy(s => (int)s.Trust)
            .ThenBy(s => s.Order)
            .ThenBy(s => s.ContributorId, StringComparer.Ordinal)
            .ThenBy(s => s.SectionIndex)
            .ToList();
        foreach (var section in ordered)
        {
            ValidateSection(section);
        }

        var frame = new AllocationFrame(accountTierSeparators);
        var states = ordered.Select(s => new AllocationState(
            s, IsMandatory(s) ? s.Content.Length : 0)).ToList();
        MarkCanonicalDuplicates(states);
        var mandatory = states.Select(s => s.Section).Where(IsMandatory).ToList();
        var mandatoryChars = mandatory.Sum(s => (long)s.Content.Length);
        var mandatorySeparators = accountTierSeparators
            ? mandatory.Where(s => s.Content.Length > 0)
                .GroupBy(s => s.CacheTier)
                .Sum(group => Math.Max(0, group.Count() - 1) * 2)
            : 0;
        if (mandatoryChars + mandatorySeparators > budgetChars
            || mandatory.Any(s => s.Content.Length > s.MaxChars))
        {
            return OverflowResult(states, budgetChars);
        }

        foreach (var section in mandatory.Where(s => s.Content.Length > 0))
        {
            frame.MarkUsed(section.CacheTier);
        }
        var remaining = budgetChars
            - mandatory.Sum(s => s.Content.Length) - mandatorySeparators;

        AllocateMinimums(states, frame, ref remaining);
        ExpandOptionalSections(states, frame, ref remaining);

        var allocations = states.Select(ToAllocation).ToList();
        return new PromptBudgetResult(
            PromptBudgetStatus.Ok,
            budgetChars,
            ordered.Sum(s => (long)s.Content.Length),
            allocations.Sum(a => (long)a.AllocatedChars),
            allocations);
    }

    private static bool IsMandatory(PromptBudgetSection section) =>
        section.Mandatory || section.Eviction is PromptEvictionPolicy.NeverEvict;

    private static void ValidateSection(PromptBudgetSection section)
    {
        if (string.IsNullOrWhiteSpace(section.ContributorId))
        {
            throw new ArgumentException("ContributorId é obrigatório.", nameof(section));
        }
        if (section.MinChars < 0 || section.MaxChars < 0)
        {
            throw new ArgumentException("MinChars/MaxChars não podem ser negativos.", nameof(section));
        }
        if (section.MinChars > section.MaxChars)
        {
            throw new ArgumentException("MinChars não pode exceder MaxChars.", nameof(section));
        }
        ArgumentNullException.ThrowIfNull(section.Content);
    }

    private static PromptBudgetResult OverflowResult(
        IReadOnlyList<AllocationState> states, int budgetChars)
    {
        var allocations = states.Select(state => new PromptSectionAllocation(
            state.Section.ContributorId,
            state.Section.Order,
            state.Section.SectionIndex,
            state.Section.Priority,
            state.Section.Trust,
            state.Section.CacheTier,
            IsMandatory(state.Section) ? PromptAllocationDecision.MandatoryOverflow
                : PromptAllocationDecision.Omitted,
            state.Reason ?? PromptAllocationReason.MandatoryOverflow,
            state.Section.Content.Length,
            0,
            Hash(state.Section.Content))).ToList();
        return new PromptBudgetResult(
            PromptBudgetStatus.MandatoryOverflow,
            budgetChars,
            states.Sum(s => (long)s.Section.Content.Length),
            0,
            allocations);
    }

    /// <summary>Marca duplicatas dinâmicas canônicas sem copiar conteúdo para metadata.</summary>
    private static void MarkCanonicalDuplicates(List<AllocationState> states)
    {
        var groups = new Dictionary<string, List<AllocationState>>(StringComparer.Ordinal);
        foreach (var state in states.Where(s =>
            s.Section.CacheTier is PromptCacheTier.Dynamic))
        {
            var canonical = CanonicalizeContent(state.Section.Content);
            if (canonical.Length == 0)
            {
                continue;
            }
            if (!groups.TryGetValue(canonical, out var group))
            {
                group = [];
                groups.Add(canonical, group);
            }
            group.Add(state);
        }

        foreach (var group in groups.Values.Where(g => g.Count > 1))
        {
            var survivor = group.FirstOrDefault(s => IsMandatory(s.Section)) ?? group[0];
            foreach (var state in group)
            {
                if (!ReferenceEquals(state, survivor) && !IsMandatory(state.Section))
                {
                    state.Omitted = true;
                    state.Reason = PromptAllocationReason.DuplicateContext;
                }
            }
        }
    }

    private static string CanonicalizeContent(string content) =>
        content.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();

    private static void AllocateMinimums(
        List<AllocationState> states, AllocationFrame frame, ref int remaining)
    {
        foreach (var state in states.Where(s => !s.Omitted && !IsMandatory(s.Section)
            && s.Section.Eviction is PromptEvictionPolicy.TruncateTail
                or PromptEvictionPolicy.TruncateMiddle))
        {
            var limit = Limit(state.Section);
            if (state.Section.MinChars > limit)
            {
                state.Omitted = true;
                state.Reason = PromptAllocationReason.MinimumAboveMaximum;
                continue;
            }
            var minimum = state.Section.MinChars;
            if (minimum == 0)
            {
                continue;
            }
            if (remaining < frame.Cost(state, minimum))
            {
                state.Omitted = true;
                state.Reason = PromptAllocationReason.BudgetExhausted;
                continue;
            }
            frame.Allocate(state, minimum, ref remaining);
        }
    }

    private static void ExpandOptionalSections(
        List<AllocationState> states, AllocationFrame frame, ref int remaining)
    {
        foreach (var state in states.Where(s => !IsMandatory(s.Section) && !s.Omitted))
        {
            var section = state.Section;
            if (section.Eviction is PromptEvictionPolicy.OmitWholeSection
                or PromptEvictionPolicy.DegradeToCatalogOnly)
            {
                ExpandWholeOrDegrade(state, frame, ref remaining);
                continue;
            }

            var target = Limit(section);
            var additional = target - state.Allocated;
            if (additional <= 0)
            {
                continue;
            }
            var separator = frame.SeparatorCost(state);
            var available = Math.Max(0, remaining - separator);
            var grant = Math.Min(additional, available);
            var prospective = state.Allocated + grant;
            if (grant > 0 && prospective >= section.MinChars)
            {
                frame.Allocate(state, prospective, ref remaining);
            }
            if (state.Allocated == 0)
            {
                state.Omitted = true;
                state.Reason = PromptAllocationReason.BudgetExhausted;
            }
        }
    }

    private static void ExpandWholeOrDegrade(
        AllocationState state, AllocationFrame frame, ref int remaining)
    {
        var section = state.Section;
        var required = section.Content.Length;
        var degraded = section.Eviction is PromptEvictionPolicy.DegradeToCatalogOnly;
        if (section.MaxChars < required)
        {
            if (degraded && TryAllocateCatalog(state, frame, ref remaining))
            {
                return;
            }
            state.Omitted = true;
            state.Reason = degraded
                ? PromptAllocationReason.SemanticFallbackUnavailable
                : PromptAllocationReason.WholeSectionRequired;
            return;
        }
        if (remaining < frame.Cost(state, required))
        {
            if (degraded && TryAllocateCatalog(state, frame, ref remaining))
            {
                return;
            }
            state.Omitted = true;
            state.Reason = degraded
                ? PromptAllocationReason.SemanticFallbackUnavailable
                : PromptAllocationReason.BudgetExhausted;
            return;
        }
        frame.Allocate(state, required, ref remaining);
    }

    /// <summary>Aloca fallback de catálogo somente quando ele cabe inteiro;
    /// fallback parcial poderia fabricar metadata incompleta.</summary>
    private static bool TryAllocateCatalog(
        AllocationState state, AllocationFrame frame, ref int remaining)
    {
        var catalog = state.Section.CatalogContent;
        if (string.IsNullOrEmpty(catalog)
            || catalog.Length > state.Section.MaxChars
            || catalog.Length < state.Section.MinChars
            || remaining < frame.Cost(state, catalog.Length))
        {
            return false;
        }
        frame.Allocate(state, catalog.Length, ref remaining);
        state.UsesCatalog = true;
        state.Reason = PromptAllocationReason.CatalogFallback;
        return true;
    }

    private static int Limit(PromptBudgetSection section) =>
        Math.Min(section.Content.Length, section.MaxChars);

    private static PromptSectionAllocation ToAllocation(AllocationState state)
    {
        var section = state.Section;
        var included = !state.UsesCatalog
            && state.Allocated == section.Content.Length
            && section.Content.Length <= section.MaxChars;
        PromptAllocationDecision decision;
        if (included)
        {
            decision = PromptAllocationDecision.Included;
        }
        else if (state is { UsesCatalog: true, Allocated: > 0 })
        {
            decision = PromptAllocationDecision.DegradedToCatalogOnly;
        }
        else if (state.Allocated > 0)
        {
            decision = section.Eviction is PromptEvictionPolicy.TruncateMiddle
                ? PromptAllocationDecision.TruncatedMiddle
                : PromptAllocationDecision.TruncatedTail;
        }
        else if (IsMandatory(section))
        {
            decision = PromptAllocationDecision.MandatoryOverflow;
        }
        else
        {
            decision = PromptAllocationDecision.Omitted;
        }
        var reason = included
            ? PromptAllocationReason.Included
            : state.Reason ?? PromptAllocationReason.BudgetExhausted;
        return new PromptSectionAllocation(
            section.ContributorId,
            section.Order,
            section.SectionIndex,
            section.Priority,
            section.Trust,
            section.CacheTier,
            decision,
            reason,
            section.Content.Length,
            state.Allocated,
            Hash(section.Content));
    }

    private static string Hash(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)))
            .ToLowerInvariant();

    private sealed class AllocationFrame(bool accountTierSeparators)
    {
        private readonly HashSet<PromptCacheTier> _usedTiers = [];

        public void MarkUsed(PromptCacheTier tier)
        {
            if (accountTierSeparators)
            {
                _usedTiers.Add(tier);
            }
        }

        public int SeparatorCost(AllocationState state) =>
            accountTierSeparators
                && state.Allocated == 0
                && _usedTiers.Contains(state.Section.CacheTier)
                    ? 2
                    : 0;

        public int Cost(AllocationState state, int totalAllocatedChars)
        {
            var additional = totalAllocatedChars - state.Allocated;
            return additional + (totalAllocatedChars > 0 ? SeparatorCost(state) : 0);
        }

        public void Allocate(
            AllocationState state, int totalAllocatedChars, ref int remaining)
        {
            var additional = totalAllocatedChars - state.Allocated;
            var separator = totalAllocatedChars > 0 ? SeparatorCost(state) : 0;
            state.Allocated = totalAllocatedChars;
            remaining -= additional + separator;
            if (totalAllocatedChars > 0)
            {
                MarkUsed(state.Section.CacheTier);
            }
        }
    }

    private sealed class AllocationState(PromptBudgetSection section, int allocated)
    {
        public PromptBudgetSection Section { get; } = section;
        public int Allocated { get; set; } = allocated;
        public bool Omitted { get; set; }
        public bool UsesCatalog { get; set; }
        public PromptAllocationReason? Reason { get; set; }
    }
}
