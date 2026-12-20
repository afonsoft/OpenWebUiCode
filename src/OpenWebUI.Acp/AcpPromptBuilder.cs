using System.Text;
using System.Text.Json;

namespace OpenWebUI.Acp;

/// <summary>Erro de validação de params ACP — mapeado para JSON-RPC -32602.</summary>
internal sealed class AcpInvalidParamsException(string message) : Exception(message);

/// <summary>
/// Monta o prompt textual interno a partir dos blocos baseline do ACP v1
/// (<c>text</c> e <c>resource_link</c>). Blocos ricos não anunciados são
/// rejeitados explicitamente em vez de ignorados.
/// </summary>
internal static class AcpPromptBuilder
{
    private const int MaxResources = 8;
    private const int MaxResourceChars = 200_000;
    private const long MaxLocalFileBytes = 256 * 1024;
    internal const int ClientReadLineLimit = 2_000;

    /// <summary>Constrói o prompt de forma assíncrona.</summary>
    public static async Task<string> BuildAsync(
        JsonElement prompt,
        string sessionId,
        bool canReadTextFile,
        Func<string, string, CancellationToken, Task<string?>> readTextFileAsync,
        CancellationToken ct)
    {
        if (prompt.ValueKind != JsonValueKind.Array)
        {
            throw new AcpInvalidParamsException("prompt deve ser um array de content blocks");
        }

        var output = new StringBuilder();
        var resources = 0;
        var resourceChars = 0;
        foreach (var block in prompt.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (block.ValueKind != JsonValueKind.Object
                || !block.TryGetProperty("type", out var typeNode)
                || typeNode.ValueKind != JsonValueKind.String)
            {
                throw new AcpInvalidParamsException("content block inválido: type é obrigatório");
            }

            var type = typeNode.GetString();
            switch (type)
            {
                case "text":
                    AppendTextBlock(output, block);
                    break;
                case "resource_link":
                    if (resources >= MaxResources || resourceChars >= MaxResourceChars)
                    {
                        continue;
                    }
                    var used = await AppendResourceLinkAsync(
                        output, block, sessionId, canReadTextFile,
                        readTextFileAsync, ct);
                    resources += used ? 1 : 0;
                    resourceChars = Math.Min(MaxResourceChars, resourceChars + output.Length);
                    break;
                case "image":
                case "audio":
                case "resource":
                    throw new AcpInvalidParamsException(
                        $"content block '{type}' não suportado neste agente");
                default:
                    throw new AcpInvalidParamsException(
                        $"content block '{type}' desconhecido ou não suportado");
            }
        }

        if (output.Length == 0)
        {
            throw new AcpInvalidParamsException("prompt não pode ser vazio");
        }
        return output.ToString();
    }

    private static void AppendTextBlock(StringBuilder output, JsonElement block)
    {
        if (!block.TryGetProperty("text", out var text)
            || text.ValueKind != JsonValueKind.String)
        {
            throw new AcpInvalidParamsException("text content block exige text string");
        }
        AppendSeparated(output, text.GetString() ?? string.Empty);
    }

    private static async Task<bool> AppendResourceLinkAsync(
        StringBuilder output,
        JsonElement block,
        string sessionId,
        bool canReadTextFile,
        Func<string, string, CancellationToken, Task<string?>> readTextFileAsync,
        CancellationToken ct)
    {
        var name = StringProp(block, "name");
        var uri = StringProp(block, "uri");
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(uri))
        {
            throw new AcpInvalidParamsException("resource_link exige name e uri");
        }

        var title = StringProp(block, "title") ?? name;
        string? content = null;
        var path = LocalPath(uri);
        if (path is not null)
        {
            if (canReadTextFile)
            {
                try
                {
                    content = await readTextFileAsync(sessionId, path, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    content = null;
                }
            }
            if (!canReadTextFile)
            {
                content ??= await TryReadLocalFileAsync(path, ct);
            }
        }

        AppendSeparated(output, content is null
            ? $"[Resource link: {title} — {uri}]"
            : $"[Resource: {title} — {uri}]\n```\n{TrimResource(content)}\n```");
        return true;
    }

    private static string TrimResource(string content) =>
        content.Length <= MaxResourceChars ? content : content[..MaxResourceChars];

    private static async Task<string?> TryReadLocalFileAsync(
        string path, CancellationToken ct)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > MaxLocalFileBytes)
            {
                return null;
            }
            var text = await File.ReadAllTextAsync(path, ct);
            return text.Contains('\0', StringComparison.Ordinal) ? null : text;
        }
        catch (Exception) when (ct is not { IsCancellationRequested: true })
        {
            return null;
        }
    }

    private static string? LocalPath(string uri)
    {
        if (uri.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var local = new Uri(uri).LocalPath;
                return WindowsDrivePath(local) ?? local;
            }
            catch (UriFormatException)
            {
                return null;
            }
        }
        if (Path.IsPathRooted(uri) || WindowsDrivePath(uri) is not null)
        {
            return uri;
        }
        return null;
    }

    private static string? WindowsDrivePath(string path) =>
        path.Length >= 3
        && char.IsLetter(path[0])
        && path[1] == ':'
        && path[2] is '\\' or '/'
            ? path
            : path.Length >= 4
                && path[0] == '/'
                && char.IsLetter(path[1])
                && path[2] == ':'
                && path[3] is '\\' or '/'
                ? path[1..]
                : null;

    private static string? StringProp(JsonElement root, string name) =>
        root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static void AppendSeparated(StringBuilder output, string text)
    {
        if (output.Length > 0)
        {
            output.Append("\n\n");
        }
        output.Append(text);
    }
}
