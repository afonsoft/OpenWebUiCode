using System.Text;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>Índice compacto de memórias/wiki curadas no repositório.</summary>
public static class RepoFileIndexService
{
    /// <summary>Cap total injetado no prompt.</summary>
    public const int MaxChars = 800;

    /// <summary>Máximo de arquivos indexados.</summary>
    public const int MaxFiles = 20;

    private static readonly string[] Roots =
    [
        ".agents/memory", ".claude/memory", ".agents/wiki", ".claude/wiki",
    ];

    /// <summary>Monta índice caminho + primeira linha, sem despejar conteúdo.</summary>
    public static string? Build(string workdir)
    {
        if (string.IsNullOrWhiteSpace(workdir) || !Directory.Exists(workdir))
        {
            return null;
        }
        var rootPath = Path.GetFullPath(workdir);
        if (IsReparsePoint(rootPath))
        {
            return null;
        }
        var files = new List<string>();
        foreach (var root in Roots)
        {
            var dir = Path.Join(workdir, root.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(dir) || HasReparsePointInPath(rootPath, dir))
            {
                continue;
            }
            try
            {
                files.AddRange(Directory.EnumerateFiles(dir, "*.md", new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        AttributesToSkip = FileAttributes.ReparsePoint,
                    }));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        var sb = new StringBuilder();
        var count = 0;
        foreach (var file in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            if (count >= MaxFiles || sb.Length >= MaxChars)
            {
                break;
            }
            if (HasReparsePointInPath(rootPath, file))
            {
                continue;
            }
            string firstLine;
            try
            {
                firstLine = File.ReadLines(file)
                    .Select(l => l.Trim().TrimStart('#').Trim())
                    .FirstOrDefault(l => l.Length > 0) ?? "(sem título)";
            }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            var rel = Path.GetRelativePath(workdir, file)
                .Replace(Path.DirectorySeparatorChar, '/');
            sb.Append("- ").Append(rel).Append(" — ").Append(firstLine).Append('\n');
            count++;
        }
        if (sb.Length > MaxChars)
        {
            sb.Length = MaxChars;
        }
        return sb.Length == 0 ? null : sb.ToString();
    }

    /// <summary>
    /// True quando o próprio path ou qualquer ancestral dentro do checkout é
    /// symlink/reparse point. Repos clonados podem conter links hostis; checar
    /// só o diretório raiz não impede .agents/memory -> /fora/do/checkout.
    /// </summary>
    internal static bool HasReparsePointInPath(string root, string path)
    {
        var fullRoot = Path.GetFullPath(root);
        var fullPath = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(fullRoot, fullPath);
        if (Path.IsPathRooted(relative)
            || relative == ".."
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
        {
            return true;
        }
        if (IsReparsePoint(fullRoot))
        {
            return true;
        }
        if (relative == ".")
        {
            return false;
        }

        var current = fullRoot;
        foreach (var segment in relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Join(current, segment);
            if (IsReparsePoint(current))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
        }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }
}
