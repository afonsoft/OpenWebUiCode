using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;

namespace OpenWebUI.Infrastructure.Services.Gateway;

/// <summary>
/// Adapter Slack do messaging gateway (SPEC-20261221-slack-gateway):
/// verificação HMAC-SHA256 com timestamp, handshake
/// <c>url_verification</c>, parse de <c>app_mention</c>/<c>message.im</c>
/// e envio por <c>chat.postMessage</c> com thread/chunking.
/// </summary>
public sealed class SlackAdapter(IHttpClientFactory httpFactory) : IGatewayAdapter
{
    /// <summary>Host fixo da Slack Web API — validado pelo <see cref="SsrfGuard"/> antes do envio.</summary>
    private const string ApiHost = "slack.com";

    /// <summary>Limite recomendado de chars por mensagem Slack antes de chunking.</summary>
    private const int MaxMessageChars = 4000;

    /// <summary>Janela máxima aceita do timestamp Slack, em segundos.</summary>
    private const int MaxTimestampSkewSeconds = 300;

    /// <inheritdoc />
    public string Platform => GatewayPlatforms.Slack;

    /// <inheritdoc />
    public string SignatureHeader => "X-Slack-Signature";

    /// <inheritdoc />
    public string TimestampHeader => "X-Slack-Request-Timestamp";

    /// <inheritdoc />
    public Task<bool> VerifySignatureAsync(
        GatewayChannel channel, string? signatureValue, string? timestampValue,
        string? verificationSecret, string rawBody)
    {
        if (string.IsNullOrWhiteSpace(verificationSecret)
            || string.IsNullOrWhiteSpace(signatureValue)
            || !signatureValue.StartsWith("v0=", StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(timestampValue)
            || !long.TryParse(timestampValue, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var timestamp))
        {
            return Task.FromResult(false);
        }
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (Math.Abs(now - timestamp) > MaxTimestampSkewSeconds)
        {
            return Task.FromResult(false);
        }

        using var hmac = new HMACSHA256(
            Encoding.UTF8.GetBytes(verificationSecret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(
            $"v0:{timestampValue}:{rawBody}"));
        var expected = "v0=" + Convert.ToHexString(hash).ToLowerInvariant();
        var actual = "v0=" + signatureValue[3..].ToLowerInvariant();
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var actualBytes = Encoding.UTF8.GetBytes(actual);
        return Task.FromResult(expectedBytes.Length == actualBytes.Length
            && CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes));
    }

    /// <inheritdoc />
    public string? ParseUrlVerificationChallenge(string rawBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;
            return ReadString(root, "type") == "url_verification"
                ? ReadString(root, "challenge")
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public GatewayInboundMessage? ParseInbound(string rawBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;
            if (ReadString(root, "type") != "event_callback"
                || !root.TryGetProperty("event", out var evt)
                || evt.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var type = ReadString(evt, "type");
            var isMention = type == "app_mention";
            var isDirect = type == "message"
                && ReadString(evt, "channel_type") == "im";
            if (!isMention && !isDirect)
            {
                return null;
            }
            if (evt.TryGetProperty("bot_id", out _)
                || evt.TryGetProperty("subtype", out _))
            {
                return null;
            }

            var teamId = ReadString(root, "team_id");
            var userId = ReadString(evt, "user");
            var channelId = ReadString(evt, "channel");
            var ts = ReadString(evt, "ts");
            var eventId = ReadString(root, "event_id");
            var text = ReadString(evt, "text");
            if (teamId is null || userId is null || channelId is null
                || ts is null || eventId is null || text is null)
            {
                return null;
            }
            if (isMention)
            {
                text = StripLeadingBotMention(text);
            }
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            var threadId = isMention
                ? ReadString(evt, "thread_ts") ?? ts
                : null;
            return new GatewayInboundMessage(
                channelId, $"{teamId}:{userId}", null, text, ts,
                eventId, threadId, isDirect);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<GatewaySendResult> SendReplyAsync(
        GatewayChannel channel, GatewayReplyTarget target, string text,
        string botToken, CancellationToken ct)
    {
        if (await SsrfGuard.IsBlockedAsync(ApiHost, allowLoopback: false, ct))
        {
            return new GatewaySendResult(false, "ssrf: host da API bloqueado");
        }

        var client = httpFactory.CreateClient("gateway");
        var chunks = TelegramAdapter.Chunk(text, MaxMessageChars);
        string? lastError = null;
        foreach (var chunk in chunks)
        {
            var (ok, error) = await SendChunkAsync(
                client, target, chunk, botToken, ct);
            if (!ok)
            {
                lastError = error;
                break;
            }
        }
        return lastError is null
            ? new GatewaySendResult(true, null)
            : new GatewaySendResult(false, ScrubError(lastError, botToken));
    }

    /// <summary>Envia um chunk pelo método chat.postMessage.</summary>
    private static async Task<(bool Ok, string? Error)> SendChunkAsync(
        HttpClient client, GatewayReplyTarget target, string chunk,
        string botToken, CancellationToken ct)
    {
        try
        {
            var payload = new Dictionary<string, object?>
            {
                ["channel"] = target.ExternalChatId,
                ["text"] = chunk,
            };
            if (target.ThreadId is { Length: > 0 } threadId)
            {
                payload["thread_ts"] = threadId;
            }

            using var request = new HttpRequestMessage(
                HttpMethod.Post, $"https://{ApiHost}/api/chat.postMessage");
            request.Content = JsonContent.Create(payload);
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer", botToken);
            using var response = await client.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                return (false,
                    $"slack {(int)response.StatusCode}: {Truncate(body)}");
            }
            if (SlackOk(body))
            {
                return (true, null);
            }
            return (false, $"slack: {ExtractSlackError(body)}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (false, $"slack send: {ex.Message}");
        }
    }

    private static string ScrubError(string error, string secret) =>
        SecretScrubber.Scrub(error, [secret]) ?? error;

    /// <summary>Interpreta o envelope ok=true da Slack Web API.</summary>
    private static bool SlackOk(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("ok", out var ok)
                && ok.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Extrai erro curto do envelope Slack sem refletir payload grande.</summary>
    private static string ExtractSlackError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return ReadString(doc.RootElement, "error") ?? "resposta inválida";
        }
        catch (JsonException)
        {
            return Truncate(body);
        }
    }

    /// <summary>Remove apenas a menção inicial do bot preservando menções humanas posteriores.</summary>
    private static string StripLeadingBotMention(string text)
    {
        var trimmed = text.TrimStart();
        if (!trimmed.StartsWith("<@", StringComparison.Ordinal))
        {
            return trimmed;
        }
        var close = trimmed.IndexOf('>', StringComparison.Ordinal);
        if (close <= 2)
        {
            return trimmed;
        }
        var id = trimmed[2..close];
        return id.All(char.IsLetterOrDigit)
            ? trimmed[(close + 1)..].TrimStart()
            : trimmed;
    }

    /// <summary>Lê string JSON obrigatoriamente não vazia.</summary>
    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: > 0 } text
            ? text
            : null;

    /// <summary>Trunca corpo de erro antes de auditoria.</summary>
    private static string Truncate(string body) =>
        body.Length <= 200 ? body : body[..200];
}
