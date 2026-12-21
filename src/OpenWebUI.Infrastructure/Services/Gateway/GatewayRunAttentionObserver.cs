using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenWebUI.Application.Interfaces;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Infrastructure.Services.Gateway;

/// <summary>
/// Observer best-effort que avisa peers gateway quando uma run originada
/// no gateway pede pergunta/aprovação. A notificação é sanitizada e nunca
/// inclui args, paths, stack traces ou internals; aprovações de tool
/// apontam para a decisão autenticada na web UI.
/// </summary>
public sealed class GatewayRunAttentionObserver(
    IServiceScopeFactory scopes,
    ILogger<GatewayRunAttentionObserver> logger) : IAgentRunObserver
{
    private const int PreviewChars = 500;

    /// <inheritdoc />
    public async Task OnRunEventAsync(AgentRunEvent e, CancellationToken ct)
    {
        if (e.Type is not ("run.approval_asked" or "run.question_asked")
            || e.ChatId is null)
        {
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var db = services.GetRequiredService<AppDbContext>();
            var runMeta = await db.ChatRuns.AsNoTracking()
                .Where(r => r.Id == e.RunId && r.ChatId == e.ChatId)
                .Select(r => r.MetaJson)
                .FirstOrDefaultAsync(ct);
            if (!TryGatewayTarget(runMeta, out var platform, out var target))
            {
                return;
            }
            var session = await db.GatewaySessions.AsNoTracking()
                .FirstOrDefaultAsync(s => s.ChatId == e.ChatId, ct);
            var peer = session is null ? null
                : await db.GatewayPeers.AsNoTracking()
                    .FirstOrDefaultAsync(p => p.Id == session.PeerId, ct);
            var channel = peer is null ? null
                : await db.GatewayChannels.AsNoTracking()
                    .FirstOrDefaultAsync(c => c.Id == peer.ChannelId, ct);
            var adapter = channel is null ? null
                : services.GetServices<IGatewayAdapter>()
                    .FirstOrDefault(a => a.Platform == channel.Platform);
            if (peer is null || channel is null || adapter is null
                || peer.Blocked || !channel.Enabled
                || channel.Platform != platform)
            {
                return;
            }

            var inbound = services.GetRequiredService<GatewayInboundService>();
            var botToken = await inbound.ResolveBotTokenAsync(channel, ct);
            if (botToken is null)
            {
                await inbound.AuditAsync(new GatewayInboundService.AuditInfo(
                    channel.Id, peer.Id, "out", "notification",
                    null, e.RunId, null, "secretRef do bot não resolvido"), ct);
                return;
            }

            var resolver = services.GetRequiredService<GatewayPublicUrlResolver>();
            var text = NotificationText(e, resolver.ChatUrl(e.ChatId));
            if (text is null)
            {
                return;
            }
            var send = await adapter.SendReplyAsync(
                channel, target, text, botToken, ct);
            if (!send.Ok)
            {
                logger.LogWarning(
                    "Gateway attention falhou (canal {Channel}, run {Run}): {Error}",
                    channel.Id, e.RunId, send.Error);
            }
            await inbound.AuditAsync(new GatewayInboundService.AuditInfo(
                channel.Id, peer.Id, "out", "notification",
                null, e.RunId,
                text.Length <= 200 ? text : text[..200], send.Error), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex,
                "Gateway attention observer falhou para run {RunId}.", e.RunId);
        }
    }

    /// <summary>Monta o texto externo apenas com campos seguros do payload.</summary>
    private static string? NotificationText(AgentRunEvent e, string? chatUrl)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.PayloadJson);
            var root = doc.RootElement;
            string text;
            if (e.Type == "run.question_asked")
            {
                var question = root.TryGetProperty("question", out var q)
                    && q.ValueKind == JsonValueKind.String
                        ? Sanitize(q.GetString()) : null;
                if (question is null)
                {
                    return null;
                }
                text = "A run está aguardando sua resposta:\n\n"
                    + question
                    + "\n\nResponda com: respond <resposta>";
            }
            else
            {
                var tool = root.TryGetProperty("toolName", out var t)
                    && t.ValueKind == JsonValueKind.String
                        ? Sanitize(t.GetString()) : "tool";
                text = $"A run está aguardando aprovação da tool {tool}. "
                    + "Por segurança, decida na web UI.";
            }
            return chatUrl is null ? text : text + "\n\nAbrir conversa: " + chatUrl;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Extrai destino somente quando o MetaJson gateway está íntegro.</summary>
    private static bool TryGatewayTarget(
        string? metaJson, out string? platform, out GatewayReplyTarget target)
    {
        platform = null;
        target = new GatewayReplyTarget(string.Empty);
        if (metaJson is null)
        {
            return false;
        }
        try
        {
            using var doc = JsonDocument.Parse(metaJson);
            if (!doc.RootElement.TryGetProperty("gateway", out var gateway))
            {
                return false;
            }
            platform = ReadString(gateway, "platform");
            var chatId = ReadString(gateway, "externalChatId");
            var threadId = ReadString(gateway, "threadId");
            var serviceUrl = ReadString(gateway, "serviceUrl");
            if (string.IsNullOrWhiteSpace(platform)
                || string.IsNullOrWhiteSpace(chatId))
            {
                return false;
            }
            target = new GatewayReplyTarget(chatId, threadId, serviceUrl);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ReadString(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var el)
        && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static string? Sanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        var chars = value.Where(c => !char.IsControl(c)
            || c is '\n' or '\r' or '\t').ToArray();
        var clean = new string(chars).Trim();
        return clean.Length <= PreviewChars ? clean : clean[..PreviewChars];
    }
}
