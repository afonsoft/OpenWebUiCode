namespace OpenWebUI.Infrastructure.Services;

/// <summary>Resultado textual de um transporte de tool com contabilidade
/// explícita do cap aplicado ao texto final visível ao modelo.</summary>
/// <param name="Text">Texto final retornado ao modelo.</param>
/// <param name="OutputTruncated">Se o texto final foi cortado pelo cap do transporte.</param>
/// <param name="OriginalOutputChars">Tamanho em chars antes do corte, quando conhecido.</param>
public sealed record ToolTextOutcome(
    string Text,
    bool OutputTruncated,
    int? OriginalOutputChars)
{
    /// <summary>Marca um erro/resultado curto como comprovadamente não truncado.</summary>
    public static ToolTextOutcome Complete(string text) => new(text, false, null);

    /// <summary>Aplica um cap de chars ao texto final e preserva o tamanho original conhecido.</summary>
    public static ToolTextOutcome Bounded(string text, int maxChars)
    {
        var truncated = text.Length > maxChars;
        return new(
            truncated ? text[..maxChars] : text,
            truncated,
            truncated ? text.Length : null);
    }
}
