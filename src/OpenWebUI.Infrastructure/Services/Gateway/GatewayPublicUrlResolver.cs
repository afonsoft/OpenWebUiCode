using Microsoft.Extensions.Configuration;

namespace OpenWebUI.Infrastructure.Services.Gateway;

/// <summary>
/// Resolve a URL pública canônica do deployment para links enviados por
/// gateways. A configuração precisa ser HTTP(S) absoluta, sem user-info,
/// query ou fragment; quando ausente/inválida, links são omitidos.
/// </summary>
public sealed class GatewayPublicUrlResolver(IConfiguration config)
{
    /// <summary>Retorna o link canônico `/c/{chatId}` ou null quando indisponível.</summary>
    public string? ChatUrl(string chatId)
    {
        if (BaseUrl() is not { } baseUrl)
        {
            return null;
        }
        return $"{baseUrl}/c/{Uri.EscapeDataString(chatId)}";
    }

    /// <summary>Base pública validada, sem trailing slash; null quando inválida.</summary>
    private string? BaseUrl()
    {
        var raw = config["WEBUI_PUBLIC_URL"]
            ?? config["Webui:PublicUrl"];
        if (string.IsNullOrWhiteSpace(raw)
            || !Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            return null;
        }
        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }
}
