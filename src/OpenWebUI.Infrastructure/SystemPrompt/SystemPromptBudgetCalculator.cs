namespace OpenWebUI.Infrastructure.SystemPrompt;

/// <summary>
/// Calcula o budget estrutural de system prompt em caracteres a partir das
/// reservas numéricas da janela. Não copia conteúdo de prompt nem usa
/// tokenizer de provider; a conversão usa o estimador determinístico
/// <c>ceil(chars / 4)</c>, portanto tokens × 4 = caracteres permitidos.
/// </summary>
public static class SystemPromptBudgetCalculator
{
    /// <summary>Share máximo default da janela atribuído ao system prompt.</summary>
    public const int DefaultMaxSharePercent = 25;

    /// <summary>Reserva mínima default de histórico/conversa.</summary>
    public const int DefaultConversationReserveTokens = 4_096;

    /// <summary>Reserva conservadora default de mídia quando há anexos.</summary>
    public const int DefaultMediaReserveTokens = 4_096;

    /// <summary>
    /// Calcula o budget de caracteres como o menor entre o share máximo da
    /// janela e o espaço restante depois das reservas estruturais.
    /// </summary>
    /// <returns>Budget positivo em caracteres.</returns>
    public static int CalculateChars(
        int contextWindowTokens,
        int maxSharePercent,
        int toolSchemaTokens,
        int mediaReserveTokens,
        int outputReserveTokens,
        int safetyMarginTokens,
        int conversationReserveTokens)
    {
        var shareTokens = (int)((long)contextWindowTokens
            * Math.Clamp(maxSharePercent, 5, 75) / 100);
        var residualTokens = (long)contextWindowTokens
            - Math.Max(0, toolSchemaTokens)
            - Math.Max(0, mediaReserveTokens)
            - Math.Max(0, outputReserveTokens)
            - Math.Max(0, safetyMarginTokens)
            - Math.Max(0, conversationReserveTokens);
        var budgetTokens = Math.Max(1L, Math.Min(shareTokens, residualTokens));
        return (int)Math.Min(int.MaxValue, budgetTokens * 4L);
    }
}
