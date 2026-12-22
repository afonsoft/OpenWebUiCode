using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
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
    private const string OpenIdMetadataAddress =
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

            if (isGroup)
            {
                if (!TryFindBotMention(root, recipientId, out var mentionText)
                    || string.IsNullOrWhiteSpace(mentionText)
                    || !text.TrimStart().StartsWith(mentionText, StringComparison.Ordinal))
                {
                    return null;
                }
                text = text.TrimStart()[mentionText.Length..].TrimStart();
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
    public async Task<GatewaySendResult> SendReplyAsync(
        GatewayChannel channel, GatewayReplyTarget target, string text,
        string botToken, CancellationToken ct)
    {
        if (!TryParseCredentials(botToken, out var credentials))
        {
            return new GatewaySendResult(false, "teams: credenciais inválidas");
        }
        if (!TryCreateActivitiesUri(target, out var activitiesUri)
            || await SsrfGuard.IsBlockedAsync(
                activitiesUri.Host, allowLoopback: false, ct)
            || await SsrfGuard.IsBlockedAsync(
                "login.microsoftonline.com", allowLoopback: false, ct))
        {
            return new GatewaySendResult(false, "ssrf: host da API bloqueado");
        }

        var client = _httpFactory.CreateClient("gateway");
        var (token, tokenError) = await GetConnectorTokenAsync(
            client, credentials, ct);
        if (token is null)
        {
            return new GatewaySendResult(false, tokenError);
        }

        string? lastError = null;
        foreach (var chunk in TelegramAdapter.Chunk(text, MaxMessageChars))
        {
            var (ok, error) = await SendChunkAsync(
                client, activitiesUri, chunk, token, ct);
            if (!ok)
            {
                lastError = error;
                break;
            }
        }
        return lastError is null
            ? new GatewaySendResult(true, null)
            : new GatewaySendResult(false, lastError);
    }

    private sealed record TeamsCredentials(
        string AppId, string TenantId, string ClientSecret);

    private static bool TryParseCredentials(
        string botToken, out TeamsCredentials credentials)
    {
        credentials = new TeamsCredentials(string.Empty, string.Empty, string.Empty);
        try
        {
            using var doc = JsonDocument.Parse(botToken);
            var root = doc.RootElement;
            var appId = ReadString(root, "appId");
            var tenantId = ReadString(root, "tenantId");
            var clientSecret = ReadString(root, "clientSecret");
            if (!Guid.TryParse(appId, out _)
                || string.IsNullOrWhiteSpace(tenantId)
                || !tenantId.All(c => char.IsLetterOrDigit(c) || c is '.' or '-')
                || string.IsNullOrWhiteSpace(clientSecret))
            {
                return false;
            }
            credentials = new TeamsCredentials(appId, tenantId, clientSecret);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryCreateActivitiesUri(
        GatewayReplyTarget target, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(target.ServiceUrl)
            || !Uri.TryCreate(target.ServiceUrl.Trim(), UriKind.Absolute, out var serviceUri)
            || serviceUri.Scheme != "https"
            || !string.IsNullOrEmpty(serviceUri.UserInfo)
            || !string.IsNullOrEmpty(serviceUri.Query)
            || !string.IsNullOrEmpty(serviceUri.Fragment)
            || !IsAllowedServiceHost(serviceUri.Host))
        {
            return false;
        }
        var baseUrl = target.ServiceUrl.Trim().TrimEnd('/');
        var path = $"{baseUrl}/v3/conversations/{Uri.EscapeDataString(target.ExternalChatId)}/activities";
        if (!string.IsNullOrWhiteSpace(target.ThreadId))
        {
            path += "/" + Uri.EscapeDataString(target.ThreadId);
        }
        return Uri.TryCreate(path, UriKind.Absolute, out uri!);
    }

    private static bool IsAllowedServiceHost(string host) =>
        host.Equals("smba.trafficmanager.net", StringComparison.OrdinalIgnoreCase)
        || host.Equals("smba.infra.gcc.teams.microsoft.com", StringComparison.OrdinalIgnoreCase)
        || host.Equals("smba.infra.gov.teams.microsoft.us", StringComparison.OrdinalIgnoreCase)
        || host.Equals("smba.infra.dod.teams.microsoft.us", StringComparison.OrdinalIgnoreCase);

    private static async Task<(string? Token, string? Error)> GetConnectorTokenAsync(
        HttpClient client, TeamsCredentials credentials, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"https://login.microsoftonline.com/{Uri.EscapeDataString(credentials.TenantId)}/oauth2/v2.0/token");
            request.Content = new FormUrlEncodedContent(
                new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = credentials.AppId,
                    ["client_secret"] = credentials.ClientSecret,
                    ["scope"] = TokenScope,
                });
            using var response = await client.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                return (null, ScrubError(
                    $"teams token {(int)response.StatusCode}: {Truncate(body)}",
                    credentials.ClientSecret));
            }
            using var doc = JsonDocument.Parse(body);
            var token = ReadString(doc.RootElement, "access_token");
            return token is null
                ? (null, "teams token: resposta inválida")
                : (token, null);
        }
        catch (Exception ex) when (ex is HttpRequestException
            or TaskCanceledException or JsonException)
        {
            return (null, ScrubError(
                $"teams token: {ex.Message}", credentials.ClientSecret));
        }
    }

    private static async Task<(bool Ok, string? Error)> SendChunkAsync(
        HttpClient client, Uri activitiesUri, string chunk,
        string connectorToken, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, activitiesUri);
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer", connectorToken);
            request.Content = JsonContent.Create(new Dictionary<string, object?>
            {
                ["type"] = "message",
                ["text"] = chunk,
            });
            using var response = await client.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
            {
                return (true, null);
            }
            var body = await response.Content.ReadAsStringAsync(ct);
            return (false, ScrubError(
                $"teams {(int)response.StatusCode}: {Truncate(body)}",
                connectorToken));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (false, ScrubError(
                $"teams send: {ex.Message}", connectorToken));
        }
    }

    private static string ScrubError(string error, string secret) =>
        SecretScrubber.Scrub(error, [secret]) ?? error;

    private static string Truncate(string value) =>
        value.Length <= 200 ? value : value[..200];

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
