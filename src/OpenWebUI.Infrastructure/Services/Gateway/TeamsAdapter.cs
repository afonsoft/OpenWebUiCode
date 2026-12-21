using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;

namespace OpenWebUI.Infrastructure.Services.Gateway;

/// <summary>
/// Adapter Teams/Bot Framework do messaging gateway
/// (SPEC-20261221-teams-gateway): validação JWT inbound da plataforma,
/// parse de Activities e envio pela REST API do serviceUrl usando
/// client credentials Microsoft Entra.
/// </summary>
public sealed class TeamsAdapter : IGatewayAdapter
{
    /// <summary>Metadata OpenID oficial do Bot Framework.</summary>
    public const string OpenIdMetadataAddress =
        "https://login.botframework.com/v1/.well-known/openidconfiguration";

    private const string Issuer = "https://api.botframework.com";
    private const string TokenScope = "https://api.botframework.com/.default";
    private const int MaxMessageChars = 4000;

    private readonly IHttpClientFactory _httpFactory;
    private readonly IConfigurationManager<OpenIdConnectConfiguration> _openIdConfig;

    /// <summary>Inicializa o adapter Teams com metadata OpenID cacheada.</summary>
    public TeamsAdapter(
        IHttpClientFactory httpFactory,
        IConfigurationManager<OpenIdConnectConfiguration>? openIdConfig = null)
    {
        _httpFactory = httpFactory;
        _openIdConfig = openIdConfig ?? new ConfigurationManager<OpenIdConnectConfiguration>(
            OpenIdMetadataAddress,
            new OpenIdConnectConfigurationRetriever(),
            new HttpDocumentRetriever(httpFactory.CreateClient("gateway")));
    }

    /// <inheritdoc />
    public string Platform => GatewayPlatforms.Teams;

    /// <inheritdoc />
    public string SignatureHeader => "Authorization";

    /// <inheritdoc />
    public string? TimestampHeader => null;

    /// <inheritdoc />
    public async Task<bool> VerifySignatureAsync(
        GatewayChannel channel, string? signatureValue, string? timestampValue,
        string? verificationSecret, string rawBody)
    {
        if (string.IsNullOrWhiteSpace(verificationSecret)
            || string.IsNullOrWhiteSpace(signatureValue)
            || !signatureValue.StartsWith("Bearer ", StringComparison.Ordinal)
            || ReadServiceUrl(rawBody) is not { } serviceUrl)
        {
            return false;
        }
        var jwt = signatureValue["Bearer ".Length..].Trim();
        if (jwt.Length == 0)
        {
            return false;
        }

        try
        {
            var config = await _openIdConfig.GetConfigurationAsync(CancellationToken.None);
            var validation = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = Issuer,
                ValidateAudience = true,
                ValidAudience = verificationSecret.Trim(),
                ValidateLifetime = true,
                RequireExpirationTime = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKeys = config.SigningKeys,
                ClockSkew = TimeSpan.FromMinutes(5),
            };
            var principal = new JwtSecurityTokenHandler().ValidateToken(
                jwt, validation, out _);
            var claim = principal.Claims.FirstOrDefault(c =>
                string.Equals(c.Type, "serviceurl", StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Type, "serviceUrl", StringComparison.OrdinalIgnoreCase));
            return claim is not null
                && SameServiceUrl(claim.Value, serviceUrl);
        }
        catch (Exception ex) when (ex is SecurityTokenException
            or ArgumentException or InvalidOperationException or JsonException
            or HttpRequestException or TaskCanceledException or IOException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public string? ParseUrlVerificationChallenge(string rawBody) => null;

    /// <inheritdoc />
    public GatewayInboundMessage? ParseInbound(string rawBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            var root = doc.RootElement;
            if (ReadString(root, "type") != "message"
                || ReadString(root, "channelId") != "msteams"
                || !root.TryGetProperty("conversation", out var conversation)
                || conversation.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("from", out var from)
                || from.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("recipient", out var recipient)
                || recipient.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var activityId = ReadString(root, "id");
            var serviceUrl = ReadString(root, "serviceUrl");
            var conversationId = ReadString(conversation, "id");
            var text = ReadString(root, "text");
            var fromId = ReadString(from, "id");
            var recipientId = ReadString(recipient, "id");
            if (activityId is null || serviceUrl is null || conversationId is null
                || text is null || fromId is null || recipientId is null
                || fromId == recipientId)
            {
                return null;
            }

            var conversationType = ReadString(conversation, "conversationType");
            var isDirect = conversationType == "personal";
            var isGroup = conversationType is "channel" or "groupChat";
            if (!isDirect && !isGroup)
            {
                return null;
            }

            string? mentionText = null;
            if (isGroup)
            {
                if (!TryFindBotMention(root, recipientId, out mentionText))
                {
                    return null;
                }
                text = StripMention(text, mentionText);
            }
            if (string.IsNullOrWhiteSpace(text))
            {
                return null;
            }

            var aadUserId = ReadString(from, "aadObjectId") ?? fromId;
            var tenantId = ReadTenantId(root);
            var externalUserId = tenantId is null
                ? aadUserId
                : $"{tenantId}:{aadUserId}";
            return new GatewayInboundMessage(
                conversationId, externalUserId, ReadString(from, "name"),
                text.Trim(), activityId, activityId,
                isDirect ? null : ReadString(root, "replyToId") ?? activityId,
                isDirect, serviceUrl);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public Task<GatewaySendResult> SendReplyAsync(
        GatewayChannel channel, GatewayReplyTarget target, string text,
        string botToken, CancellationToken ct) =>
        Task.FromResult(new GatewaySendResult(false, "teams send não implementado"));

    private static bool TryFindBotMention(
        JsonElement root, string recipientId, out string? mentionText)
    {
        mentionText = null;
        if (!root.TryGetProperty("entities", out var entities)
            || entities.ValueKind != JsonValueKind.Array)
        {
            return false;
        }
        foreach (var entity in entities.EnumerateArray())
        {
            if (ReadString(entity, "type") != "mention"
                || !entity.TryGetProperty("mentioned", out var mentioned)
                || mentioned.ValueKind != JsonValueKind.Object
                || ReadString(mentioned, "id") != recipientId)
            {
                continue;
            }
            mentionText = ReadString(entity, "text");
            return true;
        }
        return false;
    }

    private static string StripMention(string text, string? mentionText)
    {
        if (string.IsNullOrWhiteSpace(mentionText))
        {
            return text.Trim();
        }
        return text.Replace(mentionText, " ", StringComparison.Ordinal).Trim();
    }

    private static string? ReadTenantId(JsonElement root)
    {
        if (!root.TryGetProperty("channelData", out var channelData)
            || channelData.ValueKind != JsonValueKind.Object
            || !channelData.TryGetProperty("tenant", out var tenant)
            || tenant.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        return ReadString(tenant, "id");
    }

    private static string? ReadString(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var el)
        && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static string? ReadServiceUrl(string rawBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            return doc.RootElement.TryGetProperty("serviceUrl", out var el)
                && el.ValueKind == JsonValueKind.String
                    ? el.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool SameServiceUrl(string left, string right) =>
        string.Equals(NormalizeServiceUrl(left), NormalizeServiceUrl(right),
            StringComparison.OrdinalIgnoreCase);

    private static string NormalizeServiceUrl(string value) =>
        value.Trim().TrimEnd('/');
}
