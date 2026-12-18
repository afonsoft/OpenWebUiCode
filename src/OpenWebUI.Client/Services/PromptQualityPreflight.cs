namespace OpenWebUI.Client.Services;

/// <summary>
/// SPEC-20261218-prompt-quality-preflight: heurística client-side
/// determinística para detectar pedidos curtos/imperativos provavelmente
/// vagos. Não usa LLM, rede ou regex; serve apenas para exibir uma sugestão
/// opcional — nunca para bloquear ou reescrever o envio.
/// </summary>
public static class PromptQualityPreflight
{
    private const int MinLength = 8;
    private const int MaxLength = 180;

    private static readonly HashSet<string> ImperativeVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "corrija", "corrige", "corrigir", "arruma", "arrume", "arrumar",
        "conserta", "conserte", "consertar", "implementa", "implemente",
        "implementar", "melhora", "melhore", "melhorar", "faça", "faz",
        "fazer", "crie", "cria", "criar", "ajusta", "ajuste", "ajustar",
        "fix", "implement", "improve", "refactor", "update", "create",
        "add", "make", "change",
    };

    private static readonly string[] FileExtensions =
    [
        ".cs", ".razor", ".py", ".js", ".ts", ".tsx", ".jsx", ".json",
        ".md", ".yml", ".yaml", ".xml", ".sql", ".sh", ".css", ".html",
    ];

    private static readonly string[] ConcreteMarkers =
    [
        "http://", "https://", "www.", "exception", "stack trace",
        "traceback", "error", "erro", "falha", "build", "teste", "test",
        "ci", "coverage", "cobertura",
    ];

    private static readonly string[] StructureMarkers =
    [
        "objetivo:", "objective:", "arquivos:", "files:", "validação:",
        "validation:", "entregável:", "deliverable:", "restrições:",
        "constraints:", "acceptance criteria", "critérios de aceite",
    ];

    /// <summary>Avalia se o composer deve mostrar a sugestão opcional.</summary>
    public static bool ShouldSuggest(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }
        var text = input.Trim();
        if (text.Length is < MinLength or > MaxLength
            || text[0] == '/'
            || text.Contains('\n')
            || text.Contains('\r')
            || HasConcreteEvidence(text)
            || HasStructure(text))
        {
            return false;
        }

        var first = FirstToken(text);
        return ImperativeVerbs.Contains(first);
    }

    private static string FirstToken(string text)
    {
        var end = text.IndexOfAny([' ', '\t']);
        var token = end < 0 ? text : text[..end];
        return token.Trim(',', '.', '!', '?', ':', ';');
    }

    private static bool HasConcreteEvidence(string text)
    {
        if (text.Any(char.IsDigit)
            || text.Contains('/', StringComparison.Ordinal)
            || text.Contains('\\', StringComparison.Ordinal))
        {
            return true;
        }
        foreach (var extension in FileExtensions)
        {
            if (text.Contains(extension, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        foreach (var marker in ConcreteMarkers)
        {
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasStructure(string text)
    {
        foreach (var marker in StructureMarkers)
        {
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
