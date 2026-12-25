using System.Security.Cryptography;
using System.Text;

namespace OpenWebUI.Infrastructure.SystemPrompt;

/// <summary>
/// Allocator determinístico de seções de system prompt. Nesta fase ele é
/// usado apenas em modo shadow: calcula decisões e metadata estrutural sem
/// reescrever nem reordenar o prompt enviado ao provider.
/// </summary>
public static class PromptBudgeter
{
    /// <summary>
    /// Aloca seções em um orçamento de caracteres. O resultado é ordenado
    /// deterministicamente e contém apenas metadata estrutural/hash.
    /// </summary>
    /// <param name="sections">Seções de entrada.</param>
    /// <param name="budgetChars">Orçamento total positivo em caracteres.</param>
    /// <returns>Decisões tipadas de alocação.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Orçamento não positivo.</exception>
    /// <exception cref="ArgumentException">Metadata de seção inconsistente.</exception>
    public static PromptBudgetResult Allocate(
        IEnumerable<PromptBudgetSection> sections, int budgetChars)
    {
        if (budgetChars <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(budgetChars), budgetChars, "budget deve ser positivo.");
        }
        ArgumentNullException.ThrowIfNull(sections);

        var ordered = sections
            .OrderBy(s => (int)s.Priority)
            .ThenBy(s => s.Order)
            .ThenBy(s => s.ContributorId, StringComparer.Ordinal)
            .ThenBy(s => s.SectionIndex)
            .ToList();
        foreach (var section in ordered)
        {
            ValidateSection(section);
        }

        var mandatory = ordered.Where(IsMandatory).ToList();
        var mandatoryChars = mandatory.Sum(s => (long)s.Content.Length);
        if (mandatoryChars > budgetChars
            || mandatory.Any(s => s.Content.Length > s.MaxChars))
        {
            return OverflowResult(ordered, budgetChars);
        }

        var states = ordered.Select(s => new AllocationState(
            s, IsMandatory(s) ? s.Content.Length : 0)).ToList();
        var remaining = budgetChars - mandatory.Sum(s => s.Content.Length);

        AllocateMinimums(states, ref remaining);
        ExpandOptionalSections(states, ref remaining);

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
        IReadOnlyList<PromptBudgetSection> ordered, int budgetChars)
    {
        var allocations = ordered.Select(s => new PromptSectionAllocation(
            s.ContributorId,
            s.Order,
            s.SectionIndex,
            s.Priority,
            s.Trust,
            s.CacheTier,
            IsMandatory(s) ? PromptAllocationDecision.MandatoryOverflow
                : PromptAllocationDecision.Omitted,
            PromptAllocationReason.MandatoryOverflow,
            s.Content.Length,
            0,
            Hash(s.Content))).ToList();
        return new PromptBudgetResult(
            PromptBudgetStatus.MandatoryOverflow,
            budgetChars,
            ordered.Sum(s => (long)s.Content.Length),
            0,
            allocations);
    }

    private static void AllocateMinimums(
        List<AllocationState> states, ref int remaining)
    {
        foreach (var state in states.Where(s => !IsMandatory(s.Section)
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
            if (remaining < minimum)
            {
                state.Omitted = true;
                state.Reason = PromptAllocationReason.BudgetExhausted;
                continue;
            }
            state.Allocated = minimum;
            remaining -= minimum;
        }
    }

    private static void ExpandOptionalSections(
        List<AllocationState> states, ref int remaining)
    {
        foreach (var state in states.Where(s => !IsMandatory(s.Section) && !s.Omitted))
        {
            var section = state.Section;
            if (section.Eviction is PromptEvictionPolicy.OmitWholeSection
                or PromptEvictionPolicy.DegradeToCatalogOnly)
            {
                ExpandWholeOrDegrade(state, ref remaining);
                continue;
            }

            var target = Limit(section);
            var additional = target - state.Allocated;
            if (additional <= 0)
            {
                continue;
            }
            var grant = Math.Min(additional, remaining);
            var prospective = state.Allocated + grant;
            if (prospective >= section.MinChars)
            {
                state.Allocated = prospective;
                remaining -= grant;
            }
            if (state.Allocated == 0)
            {
                state.Omitted = true;
                state.Reason = PromptAllocationReason.BudgetExhausted;
            }
        }
    }

    private static void ExpandWholeOrDegrade(
        AllocationState state, ref int remaining)
    {
        var section = state.Section;
        var required = section.Content.Length;
        var degraded = section.Eviction is PromptEvictionPolicy.DegradeToCatalogOnly;
        if (section.MaxChars < required)
        {
            state.Omitted = true;
            state.Reason = degraded
                ? PromptAllocationReason.SemanticFallbackUnavailable
                : PromptAllocationReason.WholeSectionRequired;
            return;
        }
        if (remaining < required)
        {
            state.Omitted = true;
            state.Reason = degraded
                ? PromptAllocationReason.SemanticFallbackUnavailable
                : PromptAllocationReason.BudgetExhausted;
            return;
        }
        state.Allocated = required;
        remaining -= required;
    }

    private static int Limit(PromptBudgetSection section) =>
        Math.Min(section.Content.Length, section.MaxChars);

    private static PromptSectionAllocation ToAllocation(AllocationState state)
    {
        var section = state.Section;
        var included = state.Allocated == section.Content.Length
            && section.Content.Length <= section.MaxChars;
        var decision = included
            ? PromptAllocationDecision.Included
            : state.Allocated > 0
                ? section.Eviction is PromptEvictionPolicy.TruncateMiddle
                    ? PromptAllocationDecision.TruncatedMiddle
                    : PromptAllocationDecision.TruncatedTail
                : section.Eviction is PromptEvictionPolicy.DegradeToCatalogOnly
                    ? PromptAllocationDecision.DegradedToCatalogOnly
                    : IsMandatory(section)
                        ? PromptAllocationDecision.MandatoryOverflow
                        : PromptAllocationDecision.Omitted;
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

    private sealed class AllocationState(PromptBudgetSection section, int allocated)
    {
        public PromptBudgetSection Section { get; } = section;
        public int Allocated { get; set; } = allocated;
        public bool Omitted { get; set; }
        public PromptAllocationReason? Reason { get; set; }
    }
}
