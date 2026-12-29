using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>Normalizador leniente de resultados <c>tools/call</c> MCP:
/// texto conciso para o modelo e inventário estruturado bounded sem copiar
/// bytes/base64/URIs/nomes de resources.</summary>
internal static class McpToolResultNormalizer
{
    private const string ImageContentType = "image";
    private const string AudioContentType = "audio";
    private const string ResourceContentType = "resource";
    private const string UnknownMetadataValue = "unknown";
    private const string MimeTypePropertyName = "mimeType";

    private const int MaxStructuredContentChars = 16 * 1024;
    private const int MaxContentBlockMetadata = 64;

    internal static string SerializeResult(LenientCallToolResult result)
    {
        var parts = new List<string>();
        foreach (var block in result.Content)
        {
            parts.Add(block.Type switch
            {
                "text" => block.Text ?? string.Empty,
                ImageContentType => BinaryPlaceholder(
                    ImageContentType, block.MimeType, DecodedByteCount(block.Data)),
                AudioContentType => BinaryPlaceholder(
                    AudioContentType, block.MimeType, DecodedByteCount(block.Data)),
                ResourceContentType => EmbeddedResourceText(block),
                "resource_link" => ResourceLinkText(block),
                "tool_use" => "[tool_use content]",
                "tool_result" => "[tool_result content]",
                _ => $"[{block.Type} content]",
            });
        }
        if (parts.Count == 0 && result.HasStructuredContent)
        {
            parts.Add(result.StructuredContent.GetRawText());
        }
        return string.Join("\n", parts);
    }

    internal static LenientCallToolResult ParseResult(JsonElement raw)
    {
        var content = new List<LenientContentBlock>();
        var hasStructuredContent = false;
        JsonElement structuredContent = default;
        var isError = false;

        if (raw.ValueKind == JsonValueKind.Object)
        {
            if (raw.TryGetProperty("content", out var contentElement)
                && contentElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var blockElement in contentElement.EnumerateArray())
                {
                    if (blockElement.ValueKind == JsonValueKind.Object)
                    {
                        content.Add(ParseContentBlock(blockElement));
                    }
                }
            }
            if (raw.TryGetProperty("structuredContent", out var structured))
            {
                hasStructuredContent = true;
                structuredContent = structured.Clone();
            }
            if (raw.TryGetProperty("isError", out var errorElement)
                && errorElement.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                isError = errorElement.GetBoolean();
            }
        }

        return new LenientCallToolResult(
            content, hasStructuredContent, structuredContent, isError);
    }

    private static LenientContentBlock ParseContentBlock(JsonElement block)
    {
        var type = GetString(block, "type") ?? UnknownMetadataValue;
        string? text = null;
        string? mimeType = null;
        string? data = null;
        string? resourceText = null;
        string? resourceBlob = null;
        string? resourceMimeType = null;
        string? resourceUri = null;
        string? resourceName = null;
        long? resourceSize = null;

        switch (type)
        {
            case "text":
                text = GetString(block, "text");
                break;
            case ImageContentType:
            case AudioContentType:
                mimeType = GetString(block, MimeTypePropertyName);
                data = GetString(block, "data");
                break;
            case ResourceContentType:
                if (block.TryGetProperty(ResourceContentType, out var resource)
                    && resource.ValueKind == JsonValueKind.Object)
                {
                    resourceUri = GetString(resource, "uri");
                    resourceMimeType = GetString(resource, MimeTypePropertyName);
                    resourceText = GetString(resource, "text");
                    resourceBlob = GetString(resource, "blob");
                }
                break;
            case "resource_link":
                resourceUri = GetString(block, "uri");
                resourceName = GetString(block, "name");
                mimeType = GetString(block, MimeTypePropertyName);
                if (block.TryGetProperty("size", out var size)
                    && size.ValueKind == JsonValueKind.Number
                    && size.TryGetInt64(out var sizeValue))
                {
                    resourceSize = sizeValue;
                }
                break;
        }

        return new LenientContentBlock(
            type, text, mimeType, data, resourceText, resourceBlob,
            resourceMimeType, resourceUri, resourceName, resourceSize);
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>Texto conciso de um resource embutido; texto permanece útil
    /// ao modelo e blob vira placeholder de tipo/tamanho.</summary>
    private static string EmbeddedResourceText(LenientContentBlock embedded)
    {
        if (embedded.ResourceText is not null)
        {
            return embedded.ResourceText;
        }
        return embedded.ResourceBlob is not null
            ? BinaryPlaceholder(
                ResourceContentType, embedded.ResourceMimeType, DecodedByteCount(embedded.ResourceBlob))
            : "[resource content]";
    }

    /// <summary>Resource links preservam o URI porque ele é a continuação
    /// necessária para uma leitura posterior via <c>read_resource</c>.</summary>
    private static string ResourceLinkText(LenientContentBlock link)
    {
        var label = string.IsNullOrWhiteSpace(link.ResourceName) ? link.ResourceUri : link.ResourceName;
        var mime = string.IsNullOrWhiteSpace(link.MimeType) ? UnknownMetadataValue : link.MimeType;
        return $"[resource link: {label} <{link.ResourceUri}> — {mime}]";
    }

    /// <summary>Placeholder compacto de conteúdo binário; byte count usa os
    /// bytes decodificados e simplesmente é omitido quando o payload é opaco.</summary>
    private static string BinaryPlaceholder(string type, string? mimeType, int? bytes)
    {
        var mime = string.IsNullOrWhiteSpace(mimeType) ? UnknownMetadataValue : mimeType;
        return bytes is { } count
            ? $"[{type} {mime} — {count} bytes]"
            : $"[{type} {mime}]";
    }

    private static int? DecodedByteCount(string? base64)
    {
        if (string.IsNullOrEmpty(base64))
        {
            return null;
        }
        try
        {
            return Convert.FromBase64String(base64).Length;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Payload estruturado aditivo e bounded do resultado MCP. O
    /// inventário preserva tipo/MIME/tamanhos sem copiar conteúdo, data,
    /// base64, URIs, nomes ou descrições.</summary>
    internal static JsonElement? StructuredPayload(LenientCallToolResult result)
    {
        try
        {
            if (result.Content.Count == 0 && !result.HasStructuredContent)
            {
                return null;
            }

            var blocks = new JsonArray();
            foreach (var block in result.Content.Take(MaxContentBlockMetadata))
            {
                blocks.Add(ContentBlockMetadata(block));
            }

            var mcp = new JsonObject
            {
                ["contentBlocks"] = blocks,
                ["contentBlocksOmitted"] = Math.Max(
                    0, result.Content.Count - MaxContentBlockMetadata),
            };
            if (result.HasStructuredContent)
            {
                var raw = result.StructuredContent.GetRawText();
                mcp["structuredContentChars"] = raw.Length;
                var omitted = raw.Length > MaxStructuredContentChars;
                mcp["structuredContentOmitted"] = omitted;
                if (!omitted)
                {
                    mcp["structuredContent"] = JsonNode.Parse(raw);
                }
            }

            return JsonSerializer.SerializeToElement(new JsonObject
            {
                ["mcp"] = mcp,
            });
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException
            or NotSupportedException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    private static JsonObject ContentBlockMetadata(LenientContentBlock block)
    {
        var node = new JsonObject
        {
            ["type"] = block.Type,
        };
        switch (block.Type)
        {
            case "text":
                node["textChars"] = block.Text?.Length ?? 0;
                break;
            case ImageContentType:
            case AudioContentType:
                AddMimeAndBytes(node, block.MimeType, "dataBytes",
                    DecodedByteCount(block.Data));
                break;
            case ResourceContentType:
                AddEmbeddedResourceMetadata(node, block);
                break;
            case "resource_link":
                if (!string.IsNullOrWhiteSpace(block.MimeType))
                {
                    node[MimeTypePropertyName] = block.MimeType;
                }
                if (block.ResourceSize is { } size)
                {
                    node["sizeBytes"] = size;
                }
                break;
        }
        return node;
    }

    private static void AddEmbeddedResourceMetadata(
        JsonObject node, LenientContentBlock embedded)
    {
        if (embedded.ResourceText is not null)
        {
            node["resourceKind"] = "text";
            if (!string.IsNullOrWhiteSpace(embedded.ResourceMimeType))
            {
                node[MimeTypePropertyName] = embedded.ResourceMimeType;
            }
            node["textChars"] = embedded.ResourceText.Length;
            return;
        }
        if (embedded.ResourceBlob is not null)
        {
            node["resourceKind"] = "blob";
            AddMimeAndBytes(node, embedded.ResourceMimeType, "blobBytes",
                DecodedByteCount(embedded.ResourceBlob));
            return;
        }
        node["resourceKind"] = UnknownMetadataValue;
    }

    private static void AddMimeAndBytes(
        JsonObject node, string? mimeType, string bytesName, int? bytes)
    {
        if (!string.IsNullOrWhiteSpace(mimeType))
        {
            node[MimeTypePropertyName] = mimeType;
        }
        if (bytes is { } count)
        {
            node[bytesName] = count;
        }
    }
}

/// <summary>Resultado MCP leniente: os campos necessários ao runtime são
/// lidos diretamente do JSON, sem exigir que todo bloco seja conhecido.</summary>
internal sealed record LenientCallToolResult(
    IReadOnlyList<LenientContentBlock> Content,
    bool HasStructuredContent,
    JsonElement StructuredContent,
    bool IsError);

/// <summary>Bloco MCP reduzido aos campos permitidos para texto/metadata.</summary>
internal sealed record LenientContentBlock(
    string Type,
    string? Text,
    string? MimeType,
    string? Data,
    string? ResourceText,
    string? ResourceBlob,
    string? ResourceMimeType,
    string? ResourceUri,
    string? ResourceName,
    long? ResourceSize);
