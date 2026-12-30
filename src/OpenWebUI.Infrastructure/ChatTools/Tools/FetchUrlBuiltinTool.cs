using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// <c>builtin:fetch_url</c> — baixa uma URL pública e devolve texto
/// (SPEC-20261007-chat-agent-tools RF-005). Guard SSRF: só http/https,
/// e o host resolvido — inclusive cada hop de redirect — não pode ser
/// loopback, RFC1918, link-local ou reservado; redirect HTTPS→HTTP é
/// bloqueado como downgrade de TLS. HTML vira texto
/// (script/style cortados, tags de bloco viram quebra de linha, resto é
/// stripado, entidades decodadas) e a saída é
/// truncada com segredos mascarados.
/// </summary>
public sealed partial class FetchUrlBuiltinTool(IHttpClientFactory httpFactory) : IBuiltinChatTool
{
    private const int MaxOutputChars = 8_000;
    private const int MaxRedirects = 5;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    /// <inheritdoc />
    public string Name => "fetch_url";

    /// <inheritdoc />
    public string Description =>
        "Fetch a URL — ALWAYS call when the user shares a link.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "url": { "type": "string", "description": "http(s) URL to fetch." },
            "max_chars": { "type": "integer", "description": "Maximum characters returned.", "default": 8000 }
          },
          "required": ["url"]
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Read;
    /// <inheritdoc />
    public bool SafeInParallel => true;


    /// <summary>Baixa a URL seguindo redirects com enforcement por hop:
    /// limite de redirects, destino http(s) absoluto, sem downgrade de TLS
    /// e ssrf-guard revalidado a cada hop. Devolve o erro tipado de recusa
    /// ou o corpo decodificado com status/uri final/content-type.</summary>
    private static async Task<(BuiltinToolResult? Error, int Status, Uri? FinalUri,
            string? ContentType, string? Body)> FetchWithRedirectsAsync(
        HttpClient client, Uri uri, CancellationToken ct)
    {
        try
        {
            var currentUri = uri;
            var redirects = 0;
            while (true)
            {
                using var response = await client.GetAsync(currentUri, ct);
                if (IsRedirect(response.StatusCode) && response.Headers.Location is { } location)
                {
                    if (redirects >= MaxRedirects)
                    {
                        return (new BuiltinToolResult(
                            $"Limite de {MaxRedirects} redirects excedido.",
                            Refused: true,
                            RefuseReason: "redirect-limit", ErrorCode: "redirect_limit_denied"),
                            0, null, null, null);
                    }
                    var nextUri = ResolveRedirect(currentUri, location);
                    if (nextUri is null || nextUri.Scheme is not ("http" or "https"))
                    {
                        return (new BuiltinToolResult(
                            "Redirect inválido — destino não é uma URL http(s) absoluta.",
                            Refused: true,
                            RefuseReason: "invalid-redirect", ErrorCode: "invalid_redirect_denied"),
                            0, null, null, null);
                    }
                    if (currentUri.Scheme == "https" && nextUri.Scheme == "http")
                    {
                        return (new BuiltinToolResult(
                            "Redirect HTTPS para HTTP bloqueado — downgrade de TLS não é permitido.",
                            Refused: true,
                            RefuseReason: "tls-downgrade", ErrorCode: "tls_downgrade_denied"),
                            0, null, null, null);
                    }
                    if (await SsrfGuard.IsBlockedAsync(nextUri.Host, allowLoopback: false, ct))
                    {
                        return (new BuiltinToolResult(
                            $"Host '{nextUri.Host}' resolve para endereço privado/loopback — bloqueado.",
                            Refused: true,
                            RefuseReason: "ssrf-guard", ErrorCode: "ssrf_guard_denied"),
                            0, null, null, null);
                    }
                    currentUri = nextUri;
                    redirects++;
                    continue;
                }

                var status = (int)response.StatusCode;
                var contentType = response.Content.Headers.ContentType?.MediaType;
                var bytes = await response.Content.ReadAsByteArrayAsync(ct);
                var charset = response.Content.Headers.ContentType?.CharSet;
                var encoding = ResolveEncoding(charset);
                return (null, status, currentUri, contentType, encoding.GetString(bytes));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (new BuiltinToolResult($"Falha ao baixar a URL: {ex.Message}"),
                0, null, null, null);
        }
    }

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var raw = args.TryGetProperty("url", out var u) ? u.GetString() : null;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            return new BuiltinToolResult("URL inválida — use http(s) absoluta.");
        }

        if (await SsrfGuard.IsBlockedAsync(uri.Host, allowLoopback: false, ct))
        {
            return new BuiltinToolResult(
                $"Host '{uri.Host}' resolve para endereço privado/loopback — bloqueado.",
                Refused: true,
                RefuseReason: "ssrf-guard", ErrorCode: "ssrf_guard_denied");
        }

        var maxChars = args.TryGetProperty("max_chars", out var m) && m.TryGetInt32(out var mc)
            ? Math.Clamp(mc, 500, 24_000)
            : MaxOutputChars;

        var client = httpFactory.CreateClient(nameof(FetchUrlBuiltinTool));
        client.Timeout = Timeout;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("OpenWebUI-Chat/1.0");

        var (fetchError, status, finalUri, contentType, body) =
            await FetchWithRedirectsAsync(client, uri, ct);
        if (fetchError is not null)
        {
            return fetchError;
        }

        var text = contentType?.Contains("html", StringComparison.OrdinalIgnoreCase) == true
            ? HtmlToText(body!)
            : body!;

        var originalOutputChars = text.Length;
        var truncated = false;
        if (text.Length > maxChars)
        {
            text = text[..maxChars];
            truncated = true;
        }

        var scrubbed = SecretScrubber.Scrub(text) ?? string.Empty;
        var result = $"[HTTP {status} — {contentType ?? "text"}]\n{scrubbed}";
        if (truncated)
        {
            result += $"\n[truncado em {maxChars} chars]";
        }

        var metadata = new Dictionary<string, object?>
        {
            ["status"] = status,
            ["contentType"] = contentType,
            ["url"] = finalUri!.ToString(),
            ["truncated"] = truncated,
        };
        if (truncated)
        {
            metadata["originalOutputChars"] = originalOutputChars;
        }
        return new BuiltinToolResult(result, metadata);
    }

    /// <summary>Identifica respostas de redirect que exigem validação explícita do próximo hop.</summary>
    private static bool IsRedirect(HttpStatusCode status) =>
        status is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    /// <summary>Resolve location relativo/absoluto sem aceitar formato inválido.</summary>
    private static Uri? ResolveRedirect(Uri currentUri, Uri location) =>
        Uri.TryCreate(currentUri, location, out var resolved) ? resolved : null;

    /// <summary>
    /// Resolve encoding.
    /// </summary>
    private static Encoding ResolveEncoding(string? charset)
    {
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try
            {
                return Encoding.GetEncoding(charset.Trim('"'));
            }
            catch (ArgumentException) { /* charset desconhecido → UTF-8 */ }
        }

        return Encoding.UTF8;
    }

    /// <summary>
    /// HTML → texto: corta script/style/noscript/template, vira quebra de
    /// linha em tags de bloco, stripa o resto e decoda entidades.
    /// </summary>
    internal static string HtmlToText(string html)
    {
        var text = DropBlocksRegex().Replace(html, " ");
        text = BlockToNewlineRegex().Replace(text, "\n");
        text = AnyTagRegex().Replace(text, string.Empty);
        text = WebUtility.HtmlDecode(text);
        text = CollapseWhitespaceRegex().Replace(text, " ");
        text = CollapseNewlinesRegex().Replace(text, "\n\n");
        return text.Trim();
    }

    /// <summary>
    /// Retorna a expressão regular usada para drop blocks.
    /// </summary>
    [GeneratedRegex(
        @"<(script|style|noscript|template|svg|head)[\s>][\s\S]*?</\1\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex DropBlocksRegex();

    /// <summary>
    /// Retorna a expressão regular usada para block to newline.
    /// </summary>
    [GeneratedRegex(
        @"</?(p|div|br|hr|li|ul|ol|tr|table|section|article|header|footer|h[1-6]|blockquote|pre|form|figure|figcaption|nav|aside|main|dl|dt|dd)[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BlockToNewlineRegex();

    /// <summary>
    /// Retorna a expressão regular usada para algum item tag.
    /// </summary>
    [GeneratedRegex(@"<[^>]+>", RegexOptions.Compiled)]
    private static partial Regex AnyTagRegex();

    /// <summary>
    /// Retorna a expressão regular usada para collapse espaço em branco.
    /// </summary>
    [GeneratedRegex(@"[^\S\n]+", RegexOptions.Compiled)]
    private static partial Regex CollapseWhitespaceRegex();

    /// <summary>
    /// Retorna a expressão regular usada para collapse newlines.
    /// </summary>
    [GeneratedRegex(@"\n{3,}", RegexOptions.Compiled)]
    private static partial Regex CollapseNewlinesRegex();
}
