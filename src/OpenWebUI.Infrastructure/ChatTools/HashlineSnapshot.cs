using System.Security.Cryptography;
using System.Text;

namespace OpenWebUI.Infrastructure.ChatTools;

/// <summary>
/// Snapshot curto e estável do conteúdo textual completo de um arquivo
/// (SPEC-20261205-hashline-editing RF-001): normaliza quebras de linha antes
/// do SHA-256 para que CRLF/LF representem a mesma base lógica.
/// </summary>
public static class HashlineSnapshot
{
    /// <summary>Tamanho do identificador exibido/aceito pelas tools.</summary>
    public const int Length = 10;

    /// <summary>Calcula o snapshot SHA-256 truncado do conteúdo textual.</summary>
    public static string Compute(string text)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(bytes).ToLowerInvariant()[..Length];
    }

    /// <summary>Compara snapshots aceitando maiúsculas/minúsculas.</summary>
    public static bool Matches(string? expected, string actual) =>
        !string.IsNullOrWhiteSpace(expected)
        && string.Equals(expected.Trim(), actual, StringComparison.OrdinalIgnoreCase);

    /// <summary>Linhas lógicas no estilo File.ReadAllLines: newline final não cria linha vazia.</summary>
    public static string[] LogicalLines(string text)
    {
        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        if (normalized.Length == 0)
        {
            return [];
        }
        var lines = normalized.Split('\n');
        return normalized.EndsWith('\n') ? lines[..^1] : lines;
    }

    /// <summary>Preserva o estilo dominante de newline do arquivo.</summary>
    public static string NewlineOf(string text) =>
        text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
}
