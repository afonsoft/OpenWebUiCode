namespace OpenWebUI.Infrastructure.SystemPrompt;

/// <summary>
/// Materializa uma decisão de orçamento em texto de prompt. O resultado é
/// usado apenas na composição; metadata/telemetria continuam recebendo
/// somente os campos estruturais de <see cref="PromptSectionAllocation"/>.
/// </summary>
public static class PromptBudgetMaterializer
{
    /// <summary>
    /// Produz o texto final de uma seção, ou <c>null</c> quando ela deve ser omitida.
    /// </summary>
    public static string? Materialize(
        PromptBudgetSection section, PromptSectionAllocation allocation)
    {
        if (allocation.AllocatedChars <= 0
            || allocation.Decision is PromptAllocationDecision.Omitted
                or PromptAllocationDecision.MandatoryOverflow)
        {
            return null;
        }
        if (allocation.Decision is PromptAllocationDecision.Included)
        {
            return section.Content;
        }

        var source = allocation.Decision is PromptAllocationDecision.DegradedToCatalogOnly
            && section.CatalogContent is { Length: > 0 } catalog
                ? catalog
                : section.Content;
        return allocation.Decision switch
        {
            PromptAllocationDecision.TruncatedMiddle =>
                TruncateMiddle(source, allocation.AllocatedChars),
            _ => TruncateTail(source, allocation.AllocatedChars),
        };
    }

    /// <summary>Trunca cauda sem dividir par surrogate nem terminar dentro de uma tag.</summary>
    private static string TruncateTail(string content, int chars)
    {
        if (content.Length <= chars)
        {
            return content;
        }
        var cut = PreferLineBoundary(content, SafeCut(content, chars));
        return content[..cut];
    }

    /// <summary>Truncamento de miolo determinístico, com marcador compacto quando há espaço.</summary>
    private static string TruncateMiddle(string content, int chars)
    {
        if (content.Length <= chars)
        {
            return content;
        }
        if (chars <= 3)
        {
            return content[..SafeCut(content, chars)];
        }
        const string marker = "\n…\n";
        var available = chars - marker.Length;
        var headChars = (available + 1) / 2;
        var tailChars = available / 2;
        var head = content[..SafeCut(content, headChars)];
        var tail = "";
        if (tailChars > 0)
        {
            var tailStart = content.Length - tailChars;
            if (tailStart < content.Length && char.IsLowSurrogate(content[tailStart]))
            {
                tailStart++;
            }
            tail = content[tailStart..];
        }
        return head + marker + tail;
    }

    /// <summary>Prefere boundary de linha recente quando isso não desperdiça metade do espaço.</summary>
    private static int PreferLineBoundary(string content, int cut)
    {
        if (cut <= 0)
        {
            return cut;
        }
        var newline = content.LastIndexOf('\n', cut - 1);
        return newline >= cut / 2 ? newline : cut;
    }

    /// <summary>Ajusta o corte para não dividir surrogate pair nem tag angle-bracket.</summary>
    private static int SafeCut(string content, int chars)
    {
        var cut = Math.Clamp(chars, 0, content.Length);
        if (cut > 0 && cut < content.Length && char.IsHighSurrogate(content[cut - 1]))
        {
            cut--;
        }
        var open = content.LastIndexOf('<', Math.Max(0, cut - 1));
        var close = content.LastIndexOf('>', Math.Max(0, cut - 1));
        if (open > close)
        {
            cut = open;
        }
        return cut;
    }
}
