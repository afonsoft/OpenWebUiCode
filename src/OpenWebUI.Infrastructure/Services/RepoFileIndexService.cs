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
        var files = new List<string>();
        foreach (var root in Roots)
        {
            var dir = Path.Join(workdir, root.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(dir) || IsReparsePoint(dir))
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

    private static bool IsReparsePoint(string path) =>
        File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
}
