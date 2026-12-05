namespace OpenWebUI.Client.Services;

/// <summary>
/// Converte os argumentos das tools builtin de GitHub em um pseudocomando `gh`
/// legível no card de terminal. Não representa necessariamente a chamada de
/// API interna — é a forma canônica equivalente para o usuário entender a
/// operação sem ler JSON cru.
/// </summary>
public static class GitHubTerminalFormatter
{
    /// <summary>Pseudocomando da tool, ou null quando os args essenciais não existem.</summary>
    public static string? Command(string toolSuffix, string? argsJson)
    {
        var number = ToolArgsPreview.TryGetField(argsJson, "number");
        return toolSuffix switch
        {
            "gh_pulls" => "gh pr list --state open",
            "gh_view" when IsPositiveInteger(number) => $"gh pr view {number}",
            "gh_diff" when IsPositiveInteger(number) => $"gh pr diff {number}",
            "gh_comment" when IsPositiveInteger(number) => BuildCommentCommand(number!, argsJson),
            _ => null,
        };
    }

    /// <summary>
    /// Constrói comment comando.
    /// </summary>
    private static string BuildCommentCommand(string number, string? argsJson)
    {
        var body = ToolArgsPreview.TryGetField(argsJson, "body");
        return body is null
            ? $"gh pr comment {number}"
            : $"gh pr comment {number} --body {QuoteShell(body)}";
    }

    /// <summary>
    /// Verifica se positive integer atende à condição esperada.
    /// </summary>
    private static bool IsPositiveInteger(string? value) =>
        int.TryParse(value, out var number) && number > 0;

    /// <summary>Aspas simples de shell, preservando newlines reais dentro do texto.</summary>
    private static string QuoteShell(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
