namespace OpenWebUI.Infrastructure.SystemPrompt;

/// <summary>
/// Falha tipada de composição quando conteúdo mandatory/never-evict excede
/// o budget efetivo. Carrega apenas metadata estrutural — nunca conteúdo de prompt.
/// </summary>
public sealed class PromptBudgetException : InvalidOperationException
{
    /// <summary>Cria a falha tipada a partir do resultado estrutural do allocator.</summary>
    public PromptBudgetException(PromptBudgetResult result)
        : base("prompt budget mandatory overflow")
    {
        Status = result.Status;
        BudgetChars = result.BudgetChars;
        OriginalChars = result.OriginalChars;
        MandatorySections = result.Sections.Count(s =>
            s.Decision is PromptAllocationDecision.MandatoryOverflow);
    }

    /// <summary>Código estrutural estável da falha.</summary>
    public string Code => "prompt_budget_mandatory_overflow";

    /// <summary>Status agregado da alocação.</summary>
    public PromptBudgetStatus Status { get; }

    /// <summary>Budget efetivo em caracteres.</summary>
    public int BudgetChars { get; }

    /// <summary>Total original de caracteres das seções.</summary>
    public long OriginalChars { get; }

    /// <summary>Quantidade de seções mandatory em overflow.</summary>
    public int MandatorySections { get; }
}
