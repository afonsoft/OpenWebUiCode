namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// Fallbacks determinísticos do <c>file_edit</c>: depois do exact-first,
/// tenta correspondência por linhas com trim e depois âncoras de bloco.
/// </summary>
internal static class ResilientEditMatcher
{
    /// <summary>Resultado da procura: match único, erro de ambiguidade ou ausência.</summary>
    internal sealed record FallbackResult(FallbackMatch? Match, string? Error);

    /// <summary>Span textual do match e as linhas correspondentes usadas no reindent.</summary>
    internal sealed record FallbackMatch(
        int Start,
        int End,
        string Strategy,
        IReadOnlyList<int> SearchLineIndexes,
        IReadOnlyList<int> FileLineIndexes);

    private readonly record struct FileLine(int Start, int End, int NextStart, string Text);

    /// <summary>Procura fallback único; exact match é responsabilidade do chamador.</summary>
    public static FallbackResult Find(string text, string search, string path)
    {
        if (search.Length == 0)
        {
            return new FallbackResult(null, null);
        }

        var fileLines = SplitLines(text);
        var searchLines = LogicalLines(search);
        var includeTrailingNewline = search.EndsWith('\n') || search.EndsWith('\r');
        var trimmed = FindLineTrimmed(fileLines, searchLines, includeTrailingNewline);
        if (trimmed.Count == 1)
        {
            return new FallbackResult(trimmed[0], null);
        }
        if (trimmed.Count > 1)
        {
            return new FallbackResult(null,
                "'old_string' não encontrado exatamente e fallback line_trimmed é ambíguo "
                + $"({trimmed.Count} regiões candidatas) em '{path}' — inclua mais contexto.");
        }

        var anchored = FindBlockAnchored(fileLines, searchLines, includeTrailingNewline);
        if (anchored.Count == 1)
        {
            return new FallbackResult(anchored[0], null);
        }
        if (anchored.Count > 1)
        {
            return new FallbackResult(null,
                "'old_string' não encontrado exatamente e fallback block_anchor é ambíguo "
                + $"({anchored.Count} regiões candidatas) em '{path}' — inclua mais contexto.");
        }

        return new FallbackResult(null, null);
    }

    /// <summary>
    /// Reaplica no replacement os deltas de indentação observados entre a busca e o
    /// texto real, linha a linha quando há correspondência estrutural 1:1.
    /// </summary>
    public static string PreserveIndentation(
        string text, string search, string replacement, FallbackMatch match)
    {
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var replacementLines = LogicalLinesPreserveTerminal(replacement);
        if (replacementLines.Length == 0)
        {
            return replacement;
        }

        var searchLines = LogicalLines(search);
        var fileLines = SplitLines(text);
        var replacementNonEmpty = replacementLines
            .Select((line, index) => (line, index))
            .Where(x => x.line.Trim().Length > 0)
            .ToList();
        if (replacementNonEmpty.Count == 0 || match.SearchLineIndexes.Count == 0)
        {
            return NormalizeNewlines(replacement, newline);
        }

        var indexed = replacementNonEmpty.Count == match.SearchLineIndexes.Count;
        for (var ordinal = 0; ordinal < replacementNonEmpty.Count; ordinal++)
        {
            var mapped = indexed ? ordinal : 0;
            var searchIndex = match.SearchLineIndexes[mapped];
            var fileIndex = match.FileLineIndexes[mapped];
            if (searchIndex >= searchLines.Length || fileIndex >= fileLines.Count)
            {
                continue;
            }

            var searchIndent = LeadingWhitespace(searchLines[searchIndex]);
            var fileIndent = LeadingWhitespace(fileLines[fileIndex].Text);
            if (!fileIndent.StartsWith(searchIndent, StringComparison.Ordinal))
            {
                continue;
            }

            var delta = fileIndent[searchIndent.Length..];
            if (delta.Length == 0)
            {
                continue;
            }

            var replacementIndex = replacementNonEmpty[ordinal].index;
            replacementLines[replacementIndex] = delta + replacementLines[replacementIndex];
        }

        return string.Join(newline, replacementLines);
    }

    /// <summary>
    /// Localiza linha trimmed.
    /// </summary>
    private static List<FallbackMatch> FindLineTrimmed(
        IReadOnlyList<FileLine> fileLines, string[] searchLines, bool includeTrailingNewline)
    {
        var matches = new List<FallbackMatch>();
        if (searchLines.Length == 0 || fileLines.Count < searchLines.Length)
        {
            return matches;
        }

        for (var start = 0; start <= fileLines.Count - searchLines.Length; start++)
        {
            var equal = true;
            for (var offset = 0; offset < searchLines.Length; offset++)
            {
                if (!string.Equals(fileLines[start + offset].Text.Trim(), searchLines[offset].Trim(),
                    StringComparison.Ordinal))
                {
                    equal = false;
                    break;
                }
            }
            if (!equal)
            {
                continue;
            }

            matches.Add(CreateMatch(fileLines, start, start + searchLines.Length - 1,
                "line_trimmed", searchLines, includeTrailingNewline));
        }

        return matches;
    }

    /// <summary>
    /// Localiza block anchored.
    /// </summary>
    private static List<FallbackMatch> FindBlockAnchored(
        IReadOnlyList<FileLine> fileLines, string[] searchLines, bool includeTrailingNewline)
    {
        var matches = new List<FallbackMatch>();
        var searchNonEmpty = searchLines
            .Select((line, index) => (trimmed: line.Trim(), index))
            .Where(x => x.trimmed.Length > 0)
            .ToList();
        if (searchNonEmpty.Count < 2)
        {
            return matches;
        }

        var firstAnchor = searchNonEmpty[0];
        var lastAnchor = searchNonEmpty[^1];
        var nextLastAnchor = new int[fileLines.Count];
        var next = -1;
        for (var i = fileLines.Count - 1; i >= 0; i--)
        {
            if (string.Equals(fileLines[i].Text.Trim(), lastAnchor.trimmed, StringComparison.Ordinal))
            {
                next = i;
            }
            nextLastAnchor[i] = next;
        }

        for (var start = 0; start < fileLines.Count; start++)
        {
            if (!string.Equals(fileLines[start].Text.Trim(), firstAnchor.trimmed, StringComparison.Ordinal)
                || start + 1 >= fileLines.Count)
            {
                continue;
            }

            var end = nextLastAnchor[start + 1];
            if (end < 0)
            {
                continue;
            }

            var actualNonEmpty = Enumerable.Range(start, end - start + 1)
                .Where(i => fileLines[i].Text.Trim().Length > 0)
                .ToList();
            var structurallyEqual = actualNonEmpty.Count == searchNonEmpty.Count
                && actualNonEmpty.Select((lineIndex, ordinal) => (lineIndex, ordinal))
                    .All(x => string.Equals(fileLines[x.lineIndex].Text.Trim(),
                        searchNonEmpty[x.ordinal].trimmed, StringComparison.Ordinal));
            if (structurallyEqual)
            {
                matches.Add(new FallbackMatch(
                    fileLines[start].Start,
                    MatchEnd(fileLines[end], includeTrailingNewline),
                    "block_anchor",
                    searchNonEmpty.Select(x => x.index).ToArray(),
                    actualNonEmpty));
            }
        }

        return matches;
    }

    /// <summary>
    /// Cria match.
    /// </summary>
    private static FallbackMatch CreateMatch(
        IReadOnlyList<FileLine> fileLines, int start, int end, string strategy,
        string[] searchLines, bool includeTrailingNewline)
    {
        var searchIndexes = searchLines
            .Select((line, index) => (line, index))
            .Where(x => x.line.Trim().Length > 0)
            .Select(x => x.index)
            .ToArray();
        return new FallbackMatch(
            fileLines[start].Start,
            MatchEnd(fileLines[end], includeTrailingNewline),
            strategy,
            searchIndexes,
            searchIndexes.Select(i => start + i).ToArray());
    }

    /// <summary>
    /// Retorna os dados de match end.
    /// </summary>
    private static int MatchEnd(FileLine line, bool includeTrailingNewline) =>
        includeTrailingNewline ? line.NextStart : line.End;

    /// <summary>
    /// Retorna os dados de lógico linhas.
    /// </summary>
    private static string[] LogicalLines(string value)
    {
        var lines = LogicalLinesPreserveTerminal(value);
        return lines.Length > 0 && lines[^1].Length == 0 ? lines[..^1] : lines;
    }

    /// <summary>
    /// Retorna os dados de lógico linhas preserve terminal.
    /// </summary>
    private static string[] LogicalLinesPreserveTerminal(string value) =>
        value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

    /// <summary>
    /// Normaliza newlines.
    /// </summary>
    private static string NormalizeNewlines(string value, string newline) =>
        string.Join(newline, LogicalLinesPreserveTerminal(value));

    /// <summary>
    /// Retorna os dados de leading espaço em branco.
    /// </summary>
    private static string LeadingWhitespace(string value)
    {
        var length = 0;
        while (length < value.Length && (value[length] == ' ' || value[length] == '\t'))
        {
            length++;
        }
        return value[..length];
    }

    /// <summary>
    /// Divide linhas.
    /// </summary>
    private static List<FileLine> SplitLines(string text)
    {
        var lines = new List<FileLine>();
        var start = 0;
        while (start < text.Length)
        {
            var newline = text.IndexOf('\n', start);
            var nextStart = newline < 0 ? text.Length : newline + 1;
            var end = newline < 0 ? text.Length : newline;
            if (end > start && text[end - 1] == '\r')
            {
                end--;
            }
            lines.Add(new FileLine(start, end, nextStart, text[start..end]));
            start = nextStart;
        }
        return lines;
    }
}
