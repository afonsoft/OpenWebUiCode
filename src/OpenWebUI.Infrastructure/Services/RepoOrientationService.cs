using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using OpenWebUI.Infrastructure.ChatTools;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Orientação compacta do repositório (SPEC-20261128-repo-orientation-map):
/// mapa heurístico token-budgeted gerado do workspace com cache incremental
/// em memória. A primeira versão evita tree-sitter/LSP obrigatório — usa
/// estrutura, nomes de arquivos e assinaturas extraídas por regex com
/// degrade honesto <c>heuristic</c>.
/// </summary>
public sealed class RepoOrientationService
{
    /// <summary>Budget default do mapa injetado/retornado.</summary>
    public const int DefaultBudgetChars = 3600;
    /// <summary>Cap de leitura por arquivo para extração de símbolos.</summary>
    public const int MaxFactsFileBytes = 256 * 1024;
    /// <summary>Cap de arquivos considerados na varredura.</summary>
    public const int MaxScannedFiles = 500;

    private static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".razor", ".csproj", ".sln", ".slnx", ".ts", ".tsx", ".js", ".jsx",
        ".py", ".java", ".go", ".rs", ".rb", ".php", ".cpp", ".c", ".h", ".hpp",
        ".md", ".json", ".yaml", ".yml",
    };

    private static readonly HashSet<string> ImportantNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "README.md", "AGENTS.md", "CLAUDE.md", "GEMINI.md", "Program.cs",
        "OpenWebUI.slnx", "package.json", "pyproject.toml", "go.mod", "Cargo.toml",
    };

    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "bin", "obj", "node_modules", "dist", "build", "coverage",
        "TestResults", ".vs", ".idea", ".venv", "venv", "__pycache__",
    };

    private static readonly Regex SymbolLine = new(
        @"^\s*(?:public\s+|export\s+|internal\s+|open\s+|final\s+|static\s+|async\s+|pub\s+|sealed\s+|abstract\s+|partial\s+|readonly\s+)*"
        + @"(?:class|interface|record|struct|enum|func|function|def|pub\s+fn|fn)\s+"
        + @"[A-Za-z_][A-Za-z0-9_]*[^\r\n{]*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private readonly ConcurrentDictionary<string, WorkspaceState> _states =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Snapshot renderizado do mapa.</summary>
    public sealed record Snapshot(
        string Map, string Mode, int FilesScanned, int FilesExtracted,
        int Symbols, int EstimatedTokens, long GenerationMs, string Cache, bool Truncated);

    private sealed record FileFacts(
        long MtimeTicks, long Size, string Rel, int Depth,
        int Importance, List<string> Symbols);

    private sealed class WorkspaceState
    {
        public object Gate { get; } = new();
        public Dictionary<string, FileFacts> Facts { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string Fingerprint { get; set; } = string.Empty;
        public Dictionary<int, Snapshot> Maps { get; } = [];
        public int LastExtracted { get; set; }
        public int LastScanned { get; set; }
    }

    /// <summary>
    /// Gera ou reutiliza o snapshot do workspace. A varredura de metadata é
    /// barata; o conteúdo só é relido quando mtime+size mudam. O mapa final é
    /// cacheado por fingerprint+budget.
    /// </summary>
    public Snapshot GetSnapshot(string workspace, int budgetChars = DefaultBudgetChars, bool forceRefresh = false)
    {
        if (string.IsNullOrWhiteSpace(workspace) || !Directory.Exists(workspace))
        {
            return new Snapshot("Workspace indisponível para repo map.", "heuristic",
                0, 0, 0, 0, 0, "miss", false);
        }
        var root = Path.GetFullPath(workspace);
        if (RepoFileIndexService.HasReparsePointInPath(root, root))
        {
            return new Snapshot("Workspace indisponível para repo map.", "heuristic",
                0, 0, 0, 0, 0, "miss", false);
        }
        var budget = Math.Clamp(budgetChars, 800, 12_000);
        var sw = Stopwatch.StartNew();
        var state = _states.GetOrAdd(root, _ => new WorkspaceState());
        lock (state.Gate)
        {
            var scan = Scan(root, state, forceRefresh);
            if (!forceRefresh
                && state.Maps.TryGetValue(budget, out var cached)
                && cached.Cache == "hit")
            {
                return cached with
                {
                    FilesScanned = scan.Scanned,
                    FilesExtracted = scan.Extracted,
                    GenerationMs = sw.ElapsedMilliseconds,
                };
            }

            var snapshot = Render(root, state, budget, scan) with
            {
                GenerationMs = sw.ElapsedMilliseconds,
            };
            state.Maps.Clear();
            state.Maps[budget] = snapshot with { Cache = "hit" };
            return snapshot;
        }
    }

    /// <summary>Invalida o estado cacheado de um workspace.</summary>
    public void Invalidate(string workspace)
    {
        if (!string.IsNullOrWhiteSpace(workspace))
        {
            _states.TryRemove(Path.GetFullPath(workspace), out _);
        }
    }

    /// <summary>
    /// Verifica os itens disponíveis.
    /// </summary>
    private static (int Scanned, int Extracted) Scan(
        string root, WorkspaceState state, bool forceRefresh)
    {
        if (forceRefresh)
        {
            state.Facts.Clear();
            state.Maps.Clear();
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scanned = 0;
        var extracted = 0;
        foreach (var file in EnumerateWorkspaceFiles(root).Take(MaxScannedFiles))
        {
            var rel = WorkspaceFiles.RelativeOf(root, file);
            if (!Eligible(rel))
            {
                continue;
            }
            if (!TryGetInfo(file, out var info))
            {
                continue;
            }
            scanned++;
            seen.Add(rel);
            if (IsUnchanged(state, rel, info))
            {
                continue;
            }
            var facts = ExtractFacts(root, info, rel);
            if (facts is not null)
            {
                state.Facts[rel] = facts;
                extracted++;
            }
        }
        foreach (var gone in state.Facts.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            state.Facts.Remove(gone);
        }
        var fingerprint = string.Join('|', state.Facts.Values
            .OrderBy(f => f.Rel, StringComparer.OrdinalIgnoreCase)
            .Select(f => $"{f.Rel}:{f.Size}:{f.MtimeTicks}"));
        if (!string.Equals(state.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            state.Fingerprint = fingerprint;
            state.Maps.Clear();
        }
        state.LastScanned = scanned;
        state.LastExtracted = extracted;
        return (scanned, extracted);
    }


    /// <summary>Stat defensivo do arquivo: path inválido/protegido, não
    /// existente, vazio ou acima do cap de bytes não entra no scan.</summary>
    private static bool TryGetInfo(string file, out FileInfo info)
    {
        try { info = new FileInfo(file); }
        catch (Exception)
        {
            info = null!;
            return false;
        }
        if (!info.Exists || info.Length is 0 or > MaxFactsFileBytes)
        {
            return false;
        }
        return true;
    }

    /// <summary>Fatos frescos quando mtime e tamanho batem com o cache —
    /// dispensa re-extração cara de símbolos.</summary>
    private static bool IsUnchanged(WorkspaceState state, string rel, FileInfo info) =>
        state.Facts.TryGetValue(rel, out var old)
            && old.MtimeTicks == info.LastWriteTimeUtc.Ticks
            && old.Size == info.Length;

    /// <summary>Classifica uma entrada do workspace: reparse points nunca
    /// são seguidos (conteúdo não confiável), diretórios elegíveis descem
    /// até 8 níveis na pilha e arquivos comuns rendem ao enumerador.</summary>
    private static bool IsFileEntry(
        string entry, int depth, Stack<(string Dir, int Depth)> pending)
    {
        var name = Path.GetFileName(entry);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(entry); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        // Checkouts são conteúdo não confiável: nunca seguir symlink,
        // junction ou outro reparse point para fora do workspace.
        if (attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return false;
        }
        if (!attributes.HasFlag(FileAttributes.Directory))
        {
            return true;
        }
        if (depth < 8 && !SkipDirs.Contains(name))
        {
            pending.Push((entry, depth + 1));
        }
        return false;
    }

    /// <summary>Enumeração própria: poda diretórios pesados antes de gastar o
    /// cap de arquivos — WorkspaceFiles.EnumerateFiles só poda .git.</summary>
    private static IEnumerable<string> EnumerateWorkspaceFiles(string root)
    {
        Stack<(string Dir, int Depth)> pending = new();
        pending.Push((root, 0));
        while (pending.Count > 0)
        {
            var (dir, depth) = pending.Pop();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(dir); }
            catch (Exception) { continue; }
            foreach (var entry in entries)
            {
                if (IsFileEntry(entry, depth, pending))
                {
                    yield return entry;
                }
            }
        }
    }

    /// <summary>
    /// Verifica a condição associada a eligible.
    /// </summary>
    private static bool Eligible(string rel)
    {
        if (SecretPathGuard.IsSecretPath(rel))
        {
            return false;
        }
        var parts = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(p => SkipDirs.Contains(p)))
        {
            return false;
        }
        var name = parts[^1];
        return ImportantNames.Contains(name) || SourceExtensions.Contains(Path.GetExtension(name));
    }

    /// <summary>
    /// Extrai facts.
    /// </summary>
    private static FileFacts? ExtractFacts(string root, FileInfo info, string rel)
    {
        string[] lines;
        try { lines = File.ReadAllLines(info.FullName); }
        catch (Exception) { return null; }
        List<string> symbols = [];
        foreach (var line in lines.Take(500))
        {
            var match = SymbolLine.Match(line);
            if (!match.Success)
            {
                continue;
            }
            var signature = match.Value.Trim();
            if (signature.Length > 130)
            {
                signature = signature[..130] + "…";
            }
            if (!symbols.Contains(signature, StringComparer.Ordinal))
            {
                symbols.Add(signature);
            }
            if (symbols.Count >= 8)
            {
                break;
            }
        }
        var name = Path.GetFileName(rel);
        var depth = rel.Count(c => c == '/');
        var importance = (ImportantNames.Contains(name) ? 30 : 0)
            + (name.Equals("Program.cs", StringComparison.OrdinalIgnoreCase) ? 15 : 0)
            + (rel.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ? 18 : 0)
            + symbols.Count * 2 - depth;
        return new FileFacts(info.LastWriteTimeUtc.Ticks, info.Length, rel, depth,
            importance, symbols);
    }

    /// <summary>
    /// Renderiza a operação.
    /// </summary>
    private static Snapshot Render(
        string root, WorkspaceState state, int budget, (int Scanned, int Extracted) scan)
    {
        var facts = state.Facts.Values
            .OrderByDescending(f => f.Importance)
            .ThenBy(f => f.Rel, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var dirs = facts
            .GroupBy(f => f.Rel.Contains('/') ? f.Rel[..f.Rel.IndexOf('/')] : ".")
            .OrderByDescending(g => g.Count())
            .Take(8)
            .Select(g => $"{(g.Key == "." ? "." : g.Key + "/")} ({g.Count()})")
            .ToList();

        List<string> lines =
        [
            "<repo_orientation>",
            "Compact heuristic repository map. Use it to choose what to read first; verify details with file/search tools before editing.",
            $"Files indexed: {state.Facts.Count}; directories: {string.Join(", ", dirs)}",
        ];
        foreach (var fact in facts.Take(18))
        {
            var symbols = fact.Symbols.Count == 0
                ? string.Empty
                : " — " + string.Join("; ", fact.Symbols.Take(4));
            lines.Add($"- `{fact.Rel}`{symbols}");
        }
        lines.Add("</repo_orientation>");

        const string truncationLine = "[repo map truncated to budget]";
        var sb = new StringBuilder();
        var truncated = false;
        foreach (var line in lines)
        {
            if (sb.Length + line.Length + truncationLine.Length + 2 > budget)
            {
                truncated = true;
                break;
            }
            sb.AppendLine(line);
        }
        if (truncated && sb.Length + truncationLine.Length + 1 <= budget)
        {
            sb.AppendLine(truncationLine);
        }
        var map = sb.ToString().TrimEnd();
        return new Snapshot(map, "heuristic", scan.Scanned, scan.Extracted,
            facts.Sum(f => f.Symbols.Count), Math.Max(1, map.Length / 4),
            0, "miss", truncated);
    }
}
