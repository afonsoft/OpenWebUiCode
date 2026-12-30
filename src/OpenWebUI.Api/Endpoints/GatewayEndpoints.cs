using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;
using OpenWebUI.Infrastructure.Services.Gateway;

namespace OpenWebUI.Api.Endpoints;

/// <summary>
/// Messaging gateway (SPEC-20261023-messaging-gateway): CRUD autenticado de
/// canais/peers do dono + pareamento por código, e o endpoint público de
/// webhook <c>POST /api/v1/gateway/{platform}/{token}</c> — anônimo,
/// rate-limited e verificado por assinatura da plataforma (RF-001).
/// O token do endpoint é o próprio Id (GUID) do canal; segredos de bot
/// vivem no <c>UserSecretsService</c> via <c>secretRef</c>, nunca planos.
/// </summary>
public static class GatewayEndpoints
{
    private const int MaxPayloadBytes = 256 * 1024;
    /// <summary>Limite sempre ativo do webhook anônimo (30 req/min por IP).</summary>
    private static readonly RateLimitConfig WebhookRateLimit = new(true, 30, 60, 5, 300);

    /// <summary>Limite de tentativas de pair por usuário (10 a cada 10 min).</summary>
    private static readonly RateLimitConfig PairAttemptLimit = new(true, 10, 600, 5, 300);

    /// <summary>Mapeia o CRUD autenticado e o webhook público.</summary>
    public static IEndpointRouteBuilder MapGatewayEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/gateway").RequireAuthorization();

        group.MapGet("/channels", ListChannelsAsync);
        group.MapPost("/channels", CreateChannelAsync);
        group.MapPatch("/channels/{id}", UpdateChannelAsync);
        group.MapDelete("/channels/{id}", DeleteChannelAsync);
        group.MapGet("/channels/{id}/deliveries", ListDeliveriesAsync);
        group.MapGet("/peers", ListPeersAsync);
        group.MapPatch("/peers/{id}", UpdatePeerAsync);
        group.MapPost("/pair", PairAsync);

        // Webhook inbound — anônimo (token = segredo do endpoint), com
        // rate-limit por IP e assinatura verificada no service.
        app.MapPost("/api/v1/gateway/{platform}/{token}", InboundAsync)
            .AllowAnonymous();

        return app;
    }

    /// <summary>
    /// Lista os dados de canais de forma assíncrona.
    /// </summary>
    private static async Task<IResult> ListChannelsAsync(
        HttpContext http, AppDbContext db, CancellationToken ct)
    {
        var user = await CurrentUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        var channels = await db.GatewayChannels.AsNoTracking()
            .Where(c => c.OwnerUserId == user.Id)
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync(ct);
        return Results.Ok(channels.Select(ToResponse));
    }

    /// <summary>
    /// Cria canal de forma assíncrona.
    /// </summary>
    private static async Task<IResult> CreateChannelAsync(
        HttpContext http, AppDbContext db, UserSecretsService secrets,
        GatewayChannelCreateRequest? request, CancellationToken ct)
    {
        var user = await CurrentUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        if (request is null)
        {
            return Results.BadRequest(new { detail = "payload é obrigatório." });
        }
        var platform = (request.Platform ?? string.Empty).Trim().ToLowerInvariant();
        if (!GatewayPlatforms.IsSupported(platform))
        {
            return Results.BadRequest(
                new { detail = "platform deve ser 'telegram', 'slack' ou 'teams'." });
        }
        var isSlack = platform == GatewayPlatforms.Slack;
        var isTeams = platform == GatewayPlatforms.Teams;
        if (CreateValidationError(request, isSlack, isTeams) is { } validationError)
        {
            return Results.BadRequest(new { detail = validationError });
        }
        var policy = (request.ToolsPolicy ?? GatewayToolsPolicies.Restricted)
            .Trim().ToLowerInvariant();
        if (policy is not (GatewayToolsPolicies.Restricted or GatewayToolsPolicies.Standard))
        {
            return Results.BadRequest(
                new { detail = "toolsPolicy deve ser restricted|standard." });
        }

        var channel = new GatewayChannel
        {
            OwnerUserId = user.Id,
            Platform = platform,
            WebhookSecret = Guid.NewGuid().ToString("N"),
            ToolsPolicy = policy,
            DefaultModelId = string.IsNullOrWhiteSpace(request.DefaultModelId)
                ? null : request.DefaultModelId.Trim(),
            PersonaId = string.IsNullOrWhiteSpace(request.PersonaId)
                ? null : request.PersonaId.Trim(),
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        channel.SecretRef = $"GATEWAY_BOT_{channel.Id[..8].ToUpperInvariant()}";
        if (isSlack || isTeams)
        {
            channel.VerificationSecretRef =
                $"GATEWAY_SIGN_{channel.Id[..8].ToUpperInvariant()}";
        }
        var secretValue = isTeams
            ? JsonSerializer.Serialize(new
            {
                appId = request.TeamsAppId!.Trim(),
                tenantId = request.TeamsTenantId!.Trim(),
                clientSecret = request.TeamsClientSecret!.Trim(),
            })
            : request.BotToken!.Trim();
        var error = await secrets.SetUserServerAsync(
            user.Id, channel.SecretRef, secretValue, ct);
        if (error is not null)
        {
            return Results.BadRequest(new { detail = $"botToken: {error}" });
        }
        if (isSlack || isTeams)
        {
            var verificationValue = isSlack
                ? request.SigningSecret!.Trim()
                : request.TeamsAppId!.Trim();
            error = await secrets.SetUserServerAsync(
                user.Id, channel.VerificationSecretRef!,
                verificationValue, ct);
            if (error is not null)
            {
                await secrets.DeleteUserAsync(user.Id, channel.SecretRef, ct);
                return Results.BadRequest(new { detail = isSlack
                    ? $"signingSecret: {error}"
                    : $"teamsAppId: {error}" });
            }
        }
        db.GatewayChannels.Add(channel);
        await db.SaveChangesAsync(ct);
        return Results.Ok(ToResponse(channel));
    }

    /// <summary>
    /// Atualiza os dados de canal de forma assíncrona.
    /// </summary>
    private static async Task<IResult> UpdateChannelAsync(
        HttpContext http, AppDbContext db, UserSecretsService secrets,
        string id, GatewayChannelUpdateRequest? request, CancellationToken ct)
    {
        var user = await CurrentUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        var channel = await db.GatewayChannels.FirstOrDefaultAsync(
            c => c.Id == id && c.OwnerUserId == user.Id, ct);
        if (channel is null)
        {
            return Results.NotFound(new { detail = "canal não encontrado." });
        }
        if (ApplyFields(channel, request) is { } badRequest)
        {
            return badRequest;
        }
        if (request?.BotToken is { Length: > 0 } token)
        {
            var error = await secrets.SetUserServerAsync(
                user.Id, channel.SecretRef, token.Trim(), ct);
            if (error is not null)
            {
                return Results.BadRequest(new { detail = $"botToken: {error}" });
            }
        }
        if (request?.SigningSecret is not null)
        {
            if (channel.Platform != GatewayPlatforms.Slack)
            {
                return Results.BadRequest(new { detail = "signingSecret só é válido para slack." });
            }
            if (string.IsNullOrWhiteSpace(request.SigningSecret))
            {
                return Results.BadRequest(new { detail = "signingSecret não pode ser vazio." });
            }
        }
        if (request?.SigningSecret is { Length: > 0 } signingSecret)
        {
            channel.VerificationSecretRef ??=
                $"GATEWAY_SIGN_{channel.Id[..8].ToUpperInvariant()}";
            var error = await secrets.SetUserServerAsync(
                user.Id, channel.VerificationSecretRef, signingSecret.Trim(), ct);
            if (error is not null)
            {
                return Results.BadRequest(new { detail = $"signingSecret: {error}" });
            }
        }
        var teamsRotationRequested = request is not null
            && (request.TeamsAppId is not null
                || request.TeamsTenantId is not null
                || request.TeamsClientSecret is not null);
        if (teamsRotationRequested
            && await RotateTeamsCredentialsAsync(secrets, user.Id, channel, request!, ct)
                is { } rotationError)
        {
            return rotationError;
        }
        if (request?.RotateWebhookSecret == true)
        {
            channel.WebhookSecret = Guid.NewGuid().ToString("N");
        }
        await db.SaveChangesAsync(ct);
        return Results.Ok(ToResponse(channel));
    }

    /// <summary>Rotação das credenciais Teams no update: valida plataforma
    /// e os três campos, persiste o pacote criptografado no SecretRef e o
    /// appId de audiência no VerificationSecretRef. Devolve o erro HTTP ou
    /// null em caso de sucesso.</summary>
    private static async Task<IResult?> RotateTeamsCredentialsAsync(
        UserSecretsService secrets, string userId, GatewayChannel channel,
        GatewayChannelUpdateRequest request, CancellationToken ct)
    {
        if (channel.Platform != GatewayPlatforms.Teams)
        {
            return Results.BadRequest(
                new { detail = "credenciais Teams só são válidas para canais teams." });
        }
        if (TeamsValidationError(request.TeamsAppId,
            request.TeamsTenantId, request.TeamsClientSecret) is { } teamsError)
        {
            return Results.BadRequest(new { detail = teamsError });
        }
        var credential = JsonSerializer.Serialize(new
        {
            appId = request.TeamsAppId!.Trim(),
            tenantId = request.TeamsTenantId!.Trim(),
            clientSecret = request.TeamsClientSecret!.Trim(),
        });
        var credentialError = await secrets.SetUserServerAsync(
            userId, channel.SecretRef, credential, ct);
        if (credentialError is not null)
        {
            return Results.BadRequest(new { detail = $"teamsClientSecret: {credentialError}" });
        }
        channel.VerificationSecretRef ??=
            $"GATEWAY_VERIFY_{channel.Id[..8].ToUpperInvariant()}";
        var audienceError = await secrets.SetUserServerAsync(
            userId, channel.VerificationSecretRef, request.TeamsAppId.Trim(), ct);
        if (audienceError is not null)
        {
            return Results.BadRequest(new { detail = $"teamsAppId: {audienceError}" });
        }
        return null;
    }

    /// <summary>Validação cruzada do create por plataforma: botToken
    /// obrigatório fora de teams, signingSecret exigido/exclusivo de slack,
    /// credenciais teams exigidas/exclusivas de teams. Devolve o detail do
    /// erro ou null quando válido.</summary>
    private static string? CreateValidationError(
        GatewayChannelCreateRequest request, bool isSlack, bool isTeams)
    {
        if (!isTeams && string.IsNullOrWhiteSpace(request.BotToken))
        {
            return "botToken é obrigatório.";
        }
        if (isSlack && string.IsNullOrWhiteSpace(request.SigningSecret))
        {
            return "signingSecret é obrigatório para slack.";
        }
        if (!isSlack && request.SigningSecret is not null)
        {
            return "signingSecret só é válido para slack.";
        }
        if (isTeams && TeamsValidationError(request) is { } teamsError)
        {
            return teamsError;
        }
        if (!isTeams && (request.TeamsAppId is not null
            || request.TeamsTenantId is not null || request.TeamsClientSecret is not null))
        {
            return "credenciais teams só são válidas para teams.";
        }
        return null;
    }

    /// <summary>Valida os três campos obrigatórios do registro Teams.</summary>
    private static string? TeamsValidationError(GatewayChannelCreateRequest request) =>
        TeamsValidationError(request.TeamsAppId, request.TeamsTenantId, request.TeamsClientSecret);

    /// <summary>Valida o bundle completo de credenciais Teams.</summary>
    private static string? TeamsValidationError(
        string? teamsAppId, string? teamsTenantId, string? teamsClientSecret)
    {
        if (string.IsNullOrWhiteSpace(teamsAppId)
            || string.IsNullOrWhiteSpace(teamsTenantId)
            || string.IsNullOrWhiteSpace(teamsClientSecret))
        {
            return "teamsAppId, teamsTenantId e teamsClientSecret são obrigatórios para teams.";
        }
        if (!Guid.TryParse(teamsAppId.Trim(), out _))
        {
            return "teamsAppId deve ser um GUID válido.";
        }
        var tenant = teamsTenantId.Trim();
        if (!tenant.All(c => char.IsLetterOrDigit(c) || c is '.' or '-')
            || tenant.Length > 128)
        {
            return "teamsTenantId inválido.";
        }
        return null;
    }

    /// <summary>Aplica enabled/toolsPolicy/defaultModelId/personaId; devolve 400 em policy inválida.</summary>
    private static IResult? ApplyFields(
        GatewayChannel channel, GatewayChannelUpdateRequest? request)
    {
        if (request?.Enabled is { } enabled)
        {
            channel.Enabled = enabled;
        }
        if (request?.ToolsPolicy is { Length: > 0 } policy)
        {
            var normalized = policy.Trim().ToLowerInvariant();
            if (normalized is not (GatewayToolsPolicies.Restricted
                or GatewayToolsPolicies.Standard))
            {
                return Results.BadRequest(
                    new { detail = "toolsPolicy deve ser restricted|standard." });
            }
            channel.ToolsPolicy = normalized;
        }
        if (request?.DefaultModelId is { } model)
        {
            channel.DefaultModelId = string.IsNullOrWhiteSpace(model)
                ? null : model.Trim();
        }
        if (request?.PersonaId is { } persona)
        {
            channel.PersonaId = string.IsNullOrWhiteSpace(persona)
                ? null : persona.Trim();
        }
        return null;
    }

    /// <summary>
    /// Remove os dados de canal de forma assíncrona.
    /// </summary>
    private static async Task<IResult> DeleteChannelAsync(
        HttpContext http, AppDbContext db, UserSecretsService secrets,
        string id, CancellationToken ct)
    {
        var user = await CurrentUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        var channel = await db.GatewayChannels.FirstOrDefaultAsync(
            c => c.Id == id && c.OwnerUserId == user.Id, ct);
        if (channel is null)
        {
            return Results.NotFound(new { detail = "canal não encontrado." });
        }
        // Sem FKs na tabela — limpa dependents antes do canal e o segredo
        // do bot no vault do dono, para não deixar órfãos.
        var peerIds = db.GatewayPeers
            .Where(p => p.ChannelId == channel.Id).Select(p => p.Id);
        await db.GatewayDeliveries.Where(d => d.ChannelId == channel.Id)
            .ExecuteDeleteAsync(ct);
        await db.GatewayInboundEvents.Where(e => e.ChannelId == channel.Id)
            .ExecuteDeleteAsync(ct);
        await db.GatewaySessions.Where(s => peerIds.Contains(s.PeerId))
            .ExecuteDeleteAsync(ct);
        await db.GatewayPeers.Where(p => p.ChannelId == channel.Id)
            .ExecuteDeleteAsync(ct);
        await db.GatewayChannels.Where(c => c.Id == channel.Id)
            .ExecuteDeleteAsync(ct);
        if (channel.SecretRef is { Length: > 0 } secretRef)
        {
            await secrets.DeleteUserAsync(user.Id, secretRef, ct);
        }
        if (channel.VerificationSecretRef is { Length: > 0 } verificationSecretRef)
        {
            await secrets.DeleteUserAsync(user.Id, verificationSecretRef, ct);
        }
        return Results.Ok(new { deleted = true });
    }

    /// <summary>Auditoria in/out do canal — dono only.</summary>
    private static async Task<IResult> ListDeliveriesAsync(
        HttpContext http, AppDbContext db, string id, CancellationToken ct)
    {
        var user = await CurrentUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        var owns = await db.GatewayChannels.AsNoTracking()
            .AnyAsync(c => c.Id == id && c.OwnerUserId == user.Id, ct);
        if (!owns)
        {
            return Results.NotFound(new { detail = "canal não encontrado." });
        }
        var deliveries = await db.GatewayDeliveries.AsNoTracking()
            .Where(d => d.ChannelId == id)
            .OrderByDescending(d => d.CreatedAt)
            .Take(100)
            .ToListAsync(ct);
        return Results.Ok(deliveries);
    }

    /// <summary>
    /// Lista os dados de peers de forma assíncrona.
    /// </summary>
    private static async Task<IResult> ListPeersAsync(
        HttpContext http, AppDbContext db, string? channelId, CancellationToken ct)
    {
        var user = await CurrentUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        var channelIds = db.GatewayChannels.AsNoTracking()
            .Where(c => c.OwnerUserId == user.Id)
            .Select(c => c.Id);
        var query = db.GatewayPeers.AsNoTracking()
            .Where(p => channelIds.Contains(p.ChannelId));
        if (channelId is { Length: > 0 })
        {
            query = query.Where(p => p.ChannelId == channelId);
        }
        var peers = await query
            .OrderByDescending(p => p.CreatedAt)
            .Take(200)
            .ToListAsync(ct);
        return Results.Ok(peers.Select(p => new
        {
            p.Id, p.ChannelId, p.ExternalUserId, p.ExternalChatId,
            p.ExternalName, paired = p.PairedUserId != null, p.PairedAt,
            p.Blocked, p.CreatedAt,
        }));
    }

    /// <summary>
    /// Atualiza os dados de peer de forma assíncrona.
    /// </summary>
    private static async Task<IResult> UpdatePeerAsync(
        HttpContext http, AppDbContext db, string id,
        GatewayPeerUpdateRequest? request, CancellationToken ct)
    {
        var user = await CurrentUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        var peer = await db.GatewayPeers
            .Join(db.GatewayChannels, p => p.ChannelId, c => c.Id, (p, c) => new { p, c })
            .Where(x => x.p.Id == id && x.c.OwnerUserId == user.Id)
            .Select(x => x.p)
            .FirstOrDefaultAsync(ct);
        if (peer is null)
        {
            return Results.NotFound(new { detail = "peer não encontrado." });
        }
        if (request?.Blocked is { } blocked)
        {
            peer.Blocked = blocked;
            if (blocked)
            {
                peer.PairingCode = null;
                peer.PairingExpiresAt = null;
            }
        }
        if (request?.Unpair == true)
        {
            peer.PairedUserId = null;
            peer.PairedAt = null;
            peer.PairingRevoked = true;
            // A sessão é do dono anterior — remover para não reusar o chat
            // (contexto e sidebar) com outro usuário após re-pair.
            await db.GatewaySessions.Where(s => s.PeerId == peer.Id)
                .ExecuteDeleteAsync(ct);
        }
        await db.SaveChangesAsync(ct);
        return Results.Ok(new
        {
            peer.Id, paired = peer.PairedUserId != null, peer.Blocked,
        });
    }

    /// <summary>Vincula um código de pareamento ao usuário logado (RF-002).</summary>
    private static async Task<IResult> PairAsync(
        HttpContext http, AppDbContext db, GatewayPairingService pairing,
        RateLimitService limits,
        GatewayPairRequest? request, CancellationToken ct)
    {
        var user = await CurrentUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        var retry = limits.TryAcquire(
            $"gwpair:{user.Id}", PairAttemptLimit,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (retry is { } retryAfter)
        {
            http.Response.Headers.RetryAfter = retryAfter.ToString();
            return Results.Json(
                new { detail = "Tentativas esgotadas — aguarde." },
                statusCode: 429);
        }
        var code = (request?.Code ?? string.Empty).Trim();
        if (code.Length == 0)
        {
            return Results.BadRequest(new { detail = "code é obrigatório." });
        }
        var (result, peer) = await pairing.PairAsync(user.Id, code, ct);
        return result switch
        {
            GatewayPairResult.Ok => Results.Ok(new
            {
                paired = true,
                channel = peer!.ChannelId,
            }),
            GatewayPairResult.Expired => Results.BadRequest(
                new { detail = "código expirado — envie outra mensagem no bot." }),
            GatewayPairResult.Exhausted => Results.BadRequest(
                new { detail = "tentativas esgotadas — envie outra mensagem no bot." }),
            _ => Results.BadRequest(new { detail = "código inválido." }),
        };
    }

    /// <summary>
    /// Webhook inbound público (RF-001): rate-limit por IP, cap de payload
    /// e delegação ao <see cref="GatewayInboundService"/> — que verifica a
    /// assinatura antes de qualquer efeito. Resposta imediata.
    /// </summary>
    private static async Task<IResult> InboundAsync(
        HttpContext http, [AsParameters] GatewayDeps deps,
        string platform, string token, CancellationToken ct)
    {
        // Rate limit sempre ativo no webhook anônimo — não depende do
        // toggle global (default off): sem ele, requests rejeitados ainda
        // gravam auditoria e acionam envios de pareamento.
        var rateConfig = await deps.Config.GetAsync("ratelimit", RateLimitConfig.Default, ct);
        var effective = rateConfig.Enabled ? rateConfig : WebhookRateLimit;
        var key = $"gw:{http.Connection.RemoteIpAddress?.ToString() ?? "anon"}";
        var retryAfter = deps.Limits.TryAcquire(
            key, effective, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (retryAfter is { } retry)
        {
            http.Response.Headers.RetryAfter = retry.ToString();
            return Results.Json(
                new { detail = "Limite de chamadas excedido." },
                statusCode: 429);
        }

        // Cap antes da leitura: Content-Length honesto já rejeita sem
        // alocar; a leitura em si também é limitada (chunked/omitido).
        if (http.Request.ContentLength > MaxPayloadBytes)
        {
            return Results.Json(
                new { detail = "payload excede 256KB." }, statusCode: 413);
        }
        var raw = await ReadBoundedAsync(http.Request.Body, MaxPayloadBytes, ct);
        if (raw is null)
        {
            return Results.Json(
                new { detail = "payload excede 256KB." }, statusCode: 413);
        }

        var adapter = deps.Adapters.FirstOrDefault(a =>
            string.Equals(a.Platform, platform, StringComparison.OrdinalIgnoreCase));
        var adapterHeader = adapter is null ? null
            : http.Request.Headers[adapter.SignatureHeader].ToString();
        var timestampHeader = adapter?.TimestampHeader is null ? null
            : http.Request.Headers[adapter.TimestampHeader].ToString();
        var result = await deps.Inbound.HandleAsync(
            platform, token,
            string.IsNullOrEmpty(adapterHeader) ? null : adapterHeader,
            string.IsNullOrEmpty(timestampHeader) ? null : timestampHeader,
            raw, ct);
        if (result.Body is not null)
        {
            return Results.Text(
                result.Body, result.ContentType ?? "text/plain");
        }
        return result.StatusCode switch
        {
            200 => Results.Ok(new { }),
            401 => Results.Json(new { detail = result.Detail }, statusCode: 401),
            _ => Results.NotFound(new { detail = result.Detail ?? "não encontrado." }),
        };
    }

    /// <summary>Lê o corpo até <paramref name="maxChars"/>; null = excedeu.</summary>
    private static async Task<string?> ReadBoundedAsync(
        Stream body, int maxChars, CancellationToken ct)
    {
        using var reader = new StreamReader(body);
        var buffer = new char[maxChars + 1];
        var total = 0;
        int n;
        while (total <= maxChars
            && (n = await reader.ReadAsync(
                buffer.AsMemory(total, maxChars + 1 - total), ct)) > 0)
        {
            total += n;
        }
        return total > maxChars ? null : new string(buffer, 0, total);
    }

    /// <summary>
    /// Converte o modelo interno no contrato de resposta.
    /// </summary>
    private static object ToResponse(GatewayChannel c) => new
    {
        c.Id, c.Platform, c.SecretRef,
        verificationSecretRef = c.VerificationSecretRef,
        webhookSecret = c.WebhookSecret,
        c.ToolsPolicy, c.DefaultModelId, c.PersonaId, c.Enabled, c.CreatedAt,
        webhookUrl = $"/api/v1/gateway/{c.Platform}/{c.Id}",
        setWebhookHint = c.Platform == GatewayPlatforms.Telegram
            ? $"https://api.telegram.org/bot<TOKEN>/setWebhook"
              + $"?url=<BASE>/api/v1/gateway/{c.Platform}/{c.Id}"
              + $"&secret_token={c.WebhookSecret}"
            : c.Platform == GatewayPlatforms.Slack
                ? "Slack App → Event Subscriptions → Request URL: "
                  + $"<BASE>/api/v1/gateway/{c.Platform}/{c.Id}"
                  + "; events: app_mention, message.im; scopes: "
                  + "app_mentions:read, im:history, chat:write"
                : c.Platform == GatewayPlatforms.Teams
                    ? "Teams/Bot Framework → Configuration → Messaging endpoint: "
                      + $"<BASE>/api/v1/gateway/{c.Platform}/{c.Id}"
                      + "; registre o canal Microsoft Teams do bot com o Microsoft App ID informado"
                    : null,
    };

    /// <summary>
    /// Obtém o usuário autenticado atual de forma assíncrona.
    /// </summary>
    private static Task<User?> CurrentUserAsync(
        HttpContext http, AppDbContext db, CancellationToken ct) =>
        AuthEndpoints.FindUserAsync(http, db, ct);
}

/// <summary>Payload de criação de canal de gateway.</summary>
public sealed record GatewayChannelCreateRequest(
    string? Platform, string? BotToken, string? ToolsPolicy,
    string? DefaultModelId, string? PersonaId, string? SigningSecret,
    string? TeamsAppId, string? TeamsTenantId, string? TeamsClientSecret);

/// <summary>Payload de atualização de canal (campos opcionais).</summary>
public sealed record GatewayChannelUpdateRequest(
    bool? Enabled, string? ToolsPolicy, string? DefaultModelId,
    string? PersonaId, string? BotToken, bool? RotateWebhookSecret,
    string? SigningSecret, string? TeamsAppId, string? TeamsTenantId,
    string? TeamsClientSecret);

/// <summary>Payload de atualização de peer (block/unpair).</summary>
public sealed record GatewayPeerUpdateRequest(bool? Blocked, bool? Unpair);

/// <summary>Payload do pareamento por código.</summary>
public sealed record GatewayPairRequest(string? Code);

/// <summary>Bundle DI do inbound gateway (S107).</summary>
internal sealed record GatewayDeps(
    ConfigService Config, RateLimitService Limits,
    GatewayInboundService Inbound,
    IEnumerable<IGatewayAdapter> Adapters);
