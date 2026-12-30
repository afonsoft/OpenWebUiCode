using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.SystemPrompt;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Carrega instruções hierárquicas/path-scoped sob demanda. Regras com
/// frontmatter <c>paths:</c> e <c>AGENTS.md</c>/<c>CLAUDE.md</c> de
/// subdiretórios são injetadas quando uma tool de workspace toca um path
/// correspondente, evitando contexto eager irrelevante em monorepos.
/// </summary>
public sealed class HierarchicalContextService(ConfigService? config = null)
{
    /// <summary>Cap de caracteres lidos de cada arquivo de instrução.</summary>
    private const int MaxInstructionFileChars = 4 * 1024;

    /// <summary>Cap total do bloco lazy adicionado a um output.</summary>
    public const int MaxInjectionChars = 8 * 1024;

    private const string InstructionFileMaxCharsKey =
        "prompt_budget:instruction_file_max_chars";
    private const string LazyInstructionCharsKey =
        "prompt_budget:lazy_instruction_chars";

    private static readonly TimeSpan GlobMatchTimeout = TimeSpan.FromMilliseconds(100);
    private static readonly ConcurrentDictionary<string, Regex> GlobCache = new();
    private readonly ConcurrentDictionary<string, byte> _injectedFiles =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _configLock = new(1, 1);

    /// <summary>
    /// Extrai os padrões de um frontmatter YAML simples <c>paths:</c>.
    /// Suporta lista YAML e forma inline/scalar separada por vírgula.
    /// </summary>
    /// <param name="content">Conteúdo markdown da regra.</param>
    /// <returns>Padrões declarados ou lista vazia.</returns>
    /// <summary>Consome uma linha de item da lista YAML <c>paths:</c>;
    /// devolve true quando a linha foi tratada como parte da lista. Ao sair
    /// da lista (linha sem '-'), marca <paramref name="inPathsList"/> como
    /// false e devolve false para a linha ser reprocessada.</summary>
    private static bool ConsumePathsListItem(
        string trimmed, List<string> result, ref bool inPathsList)
    {
        if (!inPathsList)
        {
            return false;
        }
        if (trimmed.Length == 0)
        {
            return true;
        }
        if (trimmed.StartsWith('-'))
        {
            AddPattern(result, trimmed[1..].Trim());
            return true;
        }
        inPathsList = false;
        return false;
    }

    public static IReadOnlyList<string> ParsePathScopes(string content)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "---")
        {
            return [];
        }

        var result = new List<string>();
        var inPathsList = false;
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();
            if (trimmed == "---")
            {
                break;
            }

            if (ConsumePathsListItem(trimmed, result, ref inPathsList))
            {
                continue;
            }

            if (!trimmed.StartsWith("paths:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var rest = trimmed["paths:".Length..].Trim();
            if (rest.Length == 0)
            {
                inPathsList = true;
                continue;
            }

            foreach (var item in SplitInlinePatterns(rest))
            {
                AddPattern(result, item);
            }
        }

        return result;
    }

    /// <summary>
    /// Compara um glob relativo POSIX com um path relativo POSIX. <c>*</c> e
    /// <c>?</c> não cruzam diretórios; <c>**</c> cruza. Pattern sem slash casa
    /// basename em qualquer profundidade. Comparação é case-insensitive.
    /// </summary>
    /// <param name="pattern">Glob declarado na regra.</param>
    /// <param name="relativePath">Path relativo ao workspace.</param>
    public static bool GlobMatches(string pattern, string relativePath)
    {
        var normalizedPattern = NormalizePosix(pattern).TrimStart('/');
        var normalizedPath = NormalizePosix(relativePath).TrimStart('/');
        if (normalizedPattern.Length == 0 || normalizedPath.Length == 0)
        {
            return false;
        }

        if (normalizedPattern.EndsWith('/'))
        {
            normalizedPattern += "**";
        }

        var regex = GlobCache.GetOrAdd(normalizedPattern, CompileGlob);
        try
        {
            return regex.IsMatch(normalizedPath);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Extrai paths candidatos dos argumentos de uma tool: <c>path</c>,
    /// <c>paths</c> (strings ou objetos com <c>path</c>) e headers de patch
    /// apply-patch.
    /// </summary>
    /// <param name="args">Argumentos JSON da tool.</param>
    public static IReadOnlyList<string> ExtractCandidatePaths(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var result = new List<string>();
        foreach (var prop in args.EnumerateObject())
        {
            if (prop.NameEquals("path") && prop.Value.ValueKind == JsonValueKind.String)
            {
                AddPath(result, prop.Value.GetString());
            }
            else if (prop.NameEquals("paths"))
            {
                ExtractPathsArray(result, prop.Value);
            }
            else if (prop.NameEquals("patch") && prop.Value.ValueKind == JsonValueKind.String)
            {
                foreach (var patchPath in ExtractPatchPaths(prop.Value.GetString()))
                {
                    AddPath(result, patchPath);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Monta o bloco de instruções lazy para os paths tocados, com dedupe por
    /// executor/run e caps previsíveis. Paths fora do workspace, pseudo-paths
    /// e erros de IO são ignorados.
    /// </summary>
    /// <param name="workspace">Raiz confinada do workspace.</param>
    /// <param name="rawPaths">Paths extraídos dos argumentos da tool.</param>
    /// <param name="ct">Cancelamento da tool chamadora.</param>
    /// <returns>Bloco XML-like ou null quando não há instrução nova.</returns>
    public async Task<string?> BuildInjectionAsync(
        string workspace, IEnumerable<string?> rawPaths, CancellationToken ct = default)
    {
        var normalized = new List<NormalizedWorkspacePath>();
        var normalizedSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in rawPaths.Select(p => NormalizeInside(workspace, p)))
        {
            if (path is not null && normalizedSeen.Add(path.FullPath))
            {
                normalized.Add(path);
            }
        }
        if (normalized.Count == 0)
        {
            return null;
        }

        var (fileChars, aggregateChars) = await BudgetCharsAsync(ct);
        var candidates = await CollectInstructionCandidatesAsync(
            normalized, workspace, fileChars, ct);
        if (candidates.Count == 0)
        {
            return null;
        }

        var sections = await BuildInstructionSectionsAsync(
            candidates, workspace, fileChars, ct);
        if (sections.Count == 0)
        {
            return null;
        }

        var allocation = PromptBudgeter.Allocate(
            sections, aggregateChars, accountTierSeparators: true);
        var sectionsByKey = sections.ToDictionary(s => (s.Order, s.SectionIndex));
        var parts = allocation.Sections
            .Select(decision => PromptBudgetMaterializer.Materialize(
                sectionsByKey[(decision.Order, decision.SectionIndex)], decision))
            .Where(part => !string.IsNullOrEmpty(part))
            .ToList();
        if (parts.Count == 0)
        {
            return null;
        }

        return "<path_scoped_instructions>\n"
            + string.Join("\n\n", parts)
            + "\n</path_scoped_instructions>";
    }

    /// <summary>Coleta os arquivos de instrução candidatos — hierarquia de
    /// diretórios e regras com paths escopados — com dedupe case-insensitive.</summary>
    private async Task<List<string>> CollectInstructionCandidatesAsync(
        List<NormalizedWorkspacePath> normalized, string workspace,
        int fileChars, CancellationToken ct)
    {
        var candidates = new List<string>();
        var candidateSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddCandidate(string file)
        {
            if (candidateSeen.Add(Path.GetFullPath(file)))
            {
                candidates.Add(file);
            }
        }

        foreach (var path in normalized)
        {
            foreach (var file in HierarchicalInstructionFiles(workspace, path.FullPath))
            {
                AddCandidate(file);
            }
        }

        foreach (var path in normalized)
        {
            foreach (var file in await MatchingScopedRulesAsync(
                workspace, path.RelativePath, fileChars, ct))
            {
                AddCandidate(file);
            }
        }
        return candidates;
    }

    /// <summary>Lê os arquivos candidatos (dedupe por path já injetado) e
    /// monta as seções orçamentadas do bloco de instruções lazy.</summary>
    private async Task<List<PromptBudgetSection>> BuildInstructionSectionsAsync(
        List<string> candidates, string workspace, int fileChars, CancellationToken ct)
    {
        var sections = new List<PromptBudgetSection>();
        foreach (var file in candidates)
        {
            var full = Path.GetFullPath(file);
            if (!_injectedFiles.TryAdd(full, 0))
            {
                continue;
            }

            var readFile = await TryReadLimitedAsync(full, fileChars, ct);
            if (!readFile.Success || string.IsNullOrWhiteSpace(readFile.Content))
            {
                continue;
            }

            var rel = Path.GetRelativePath(Path.GetFullPath(workspace), full)
                .Replace(Path.DirectorySeparatorChar, '/');
            var truncationSuffix = readFile.Truncated ? "\n[…truncated]" : string.Empty;
            var block = "--- " + rel + " ---\n"
                + readFile.Content.Trim()
                + truncationSuffix;
            var blockCap = fileChars + rel.Length
                + "---  ---\n".Length + truncationSuffix.Length;
            sections.Add(new PromptBudgetSection(
                "lazy-workspace-instruction", sections.Count, 0,
                PromptPriority.WorkspaceInstruction,
                PromptTrustLevel.WorkspaceUntrusted,
                PromptCacheTier.Dynamic, 0, blockCap,
                PromptEvictionPolicy.TruncateTail, false, block));
        }
        return sections;
    }

    /// <summary>Resolve caps por chamada, preservando defaults compatíveis e clamps seguros.</summary>
    private async Task<(int FileChars, int AggregateChars)> BudgetCharsAsync(
        CancellationToken ct)
    {
        if (config is null)
        {
            return (MaxInstructionFileChars, MaxInjectionChars);
        }

        await _configLock.WaitAsync(ct);
        try
        {
            var fileChars = await config.GetAsync(
                InstructionFileMaxCharsKey, MaxInstructionFileChars, ct);
            var aggregateChars = await config.GetAsync(
                LazyInstructionCharsKey, MaxInjectionChars, ct);
            return (Math.Clamp(fileChars, 512, 32_768),
                Math.Clamp(aggregateChars, 1_024, 65_536));
        }
        finally
        {
            _configLock.Release();
        }
    }

    private sealed record NormalizedWorkspacePath(string FullPath, string RelativePath);

    private static NormalizedWorkspacePath? NormalizeInside(string workspace, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Contains("://", StringComparison.Ordinal))
        {
            return null;
        }

        var input = raw.Trim();
        if (input.StartsWith('~') || input.StartsWith('$'))
        {
            return null;
        }

        try
        {
            string relative;
            var root = Path.GetFullPath(workspace);
            if (Path.IsPathRooted(input))
            {
                var absolute = Path.GetFullPath(input);
                if (!CommandRiskClassifier.PathInside(root, absolute))
                {
                    return null;
                }
                relative = Path.GetRelativePath(root, absolute);
            }
            else
            {
                relative = input;
            }

            var full = WorkspaceFiles.ResolveInsideFinal(workspace, relative, out _);
            if (full is null || !CommandRiskClassifier.PathInside(root, full))
            {
                return null;
            }

            var rel = Path.GetRelativePath(root, full).Replace(Path.DirectorySeparatorChar, '/');
            return rel == "." ? null : new NormalizedWorkspacePath(full, rel);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>Sobe a cadeia de diretórios a partir de <paramref name="start"/>
    /// enquanto cada nível permanecer dentro da raiz confinada.</summary>
    private static List<DirectoryInfo> WalkDirectoriesInside(string root, DirectoryInfo start)
    {
        var dirs = new List<DirectoryInfo>();
        for (var current = start;
             current is not null
             && current.FullName.Length > root.Length
             && CommandRiskClassifier.PathInside(root, current.FullName);
             current = current.Parent)
        {
            dirs.Add(current);
        }
        return dirs;
    }

    private static IEnumerable<string> HierarchicalInstructionFiles(string workspace, string fullPath)
    {
        var root = Path.GetFullPath(workspace)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var isDirectory = Directory.Exists(fullPath);
        var start = isDirectory
            ? new DirectoryInfo(fullPath)
            : new DirectoryInfo(Path.GetDirectoryName(fullPath) ?? root);
        var dirs = WalkDirectoriesInside(root, start);

        foreach (var dir in dirs)
        {
            foreach (var name in (string[])["AGENTS.md", "CLAUDE.md"])
            {
                var candidate = Path.Join(dir.FullName, name);
                if (IsRegularNonLinkFile(candidate))
                {
                    yield return candidate;
                }
            }
        }
    }

    private static async Task<List<string>> MatchingScopedRulesAsync(
        string workspace, string relativePath, int fileChars, CancellationToken ct)
    {
        var matches = new List<string>();
        foreach (var relDir in (string[])[".cursor/rules", ".claude/rules"])
        {
            var dir = WorkspaceFiles.ResolveInsideFinal(workspace, relDir, out _);
            if (dir is null || !Directory.Exists(dir))
            {
                continue;
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*.md")
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

            foreach (var file in files)
            {
                if (!IsRegularNonLinkFile(file))
                {
                    continue;
                }

                var read = await TryReadLimitedAsync(file, fileChars, ct);
                if (!read.Success)
                {
                    continue;
                }

                var scopes = ParsePathScopes(read.Content);
                if (scopes.Count > 0 && scopes.Any(p => GlobMatches(p, relativePath)))
                {
                    matches.Add(file);
                }
            }
        }

        return matches;
    }

    private static bool IsRegularNonLinkFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info is { Exists: true, LinkTarget: null };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static async Task<LimitedFileRead> TryReadLimitedAsync(
        string path, int maxChars, CancellationToken ct)
    {
        try
        {
            using var reader = new StreamReader(path);
            var buffer = new char[maxChars + 1];
            var read = 0;
            while (read < buffer.Length)
            {
                var count = await reader.ReadAsync(buffer.AsMemory(read, buffer.Length - read), ct);
                if (count == 0)
                {
                    break;
                }
                read += count;
            }

            return new LimitedFileRead(
                true,
                new string(buffer, 0, Math.Min(read, maxChars)),
                read > maxChars);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return LimitedFileRead.Failure;
        }
    }

    private sealed record LimitedFileRead(bool Success, string Content, bool Truncated)
    {
        public static LimitedFileRead Failure { get; } = new(false, string.Empty, false);
    }

    private static void ExtractPathsArray(List<string> result, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            AddPath(result, value.GetString());
            return;
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                AddPath(result, item.GetString());
            }
            else if (item.ValueKind == JsonValueKind.Object
                     && item.TryGetProperty("path", out var path)
                     && path.ValueKind == JsonValueKind.String)
            {
                AddPath(result, path.GetString());
            }
        }
    }

    private static IEnumerable<string> ExtractPatchPaths(string? patch)
    {
        if (string.IsNullOrWhiteSpace(patch))
        {
            yield break;
        }

        foreach (var line in patch.Replace("\r\n", "\n").Split('\n'))
        {
            foreach (var prefix in (string[])
                     [
                         "*** Add File:", "*** Update File:", "*** Delete File:", "*** Move to:",
                     ])
            {
                if (line.StartsWith(prefix, StringComparison.Ordinal))
                {
                    var path = line[prefix.Length..].Trim();
                    if (path.Length > 0)
                    {
                        yield return path;
                    }
                }
            }
        }
    }

    private static void AddPath(List<string> result, string? path)
    {
        if (!string.IsNullOrWhiteSpace(path)
            && !result.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            result.Add(path);
        }
    }

    private static IEnumerable<string> SplitInlinePatterns(string raw)
    {
        var value = raw.Trim();
        if (value.StartsWith('[') && value.EndsWith(']'))
        {
            value = value[1..^1];
        }

        return value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static void AddPattern(List<string> result, string? pattern)
    {
        var normalized = pattern?.Trim().Trim('"', '\'');
        if (!string.IsNullOrWhiteSpace(normalized)
            && !result.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            result.Add(normalized);
        }
    }

    private static string NormalizePosix(string value) =>
        value.Replace('\\', '/').Replace("./", string.Empty, StringComparison.Ordinal);

    private static Regex CompileGlob(string pattern)
    {
        var sb = new StringBuilder("^");
        if (!pattern.Contains('/'))
        {
            sb.Append("(?:.*/)?");
        }

        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '*')
            {
                if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                {
                    if (i + 2 < pattern.Length && pattern[i + 2] == '/')
                    {
                        sb.Append("(?:.*/)?");
                        i += 2;
                    }
                    else
                    {
                        sb.Append(".*");
                        i++;
                    }
                }
                else
                {
                    sb.Append("[^/]*");
                }
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }

        var body = sb.ToString();
        if (pattern.EndsWith("/**", StringComparison.Ordinal)
            && body.EndsWith("/.*", StringComparison.Ordinal))
        {
            body = body[..^3] + "(?:/.*)?";
        }

        return new Regex(
            body + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            GlobMatchTimeout);
    }
}
