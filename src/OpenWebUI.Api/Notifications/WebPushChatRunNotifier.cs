using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Api.Hubs;
using OpenWebUI.Application.Interfaces;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Api.Notifications;

/// <summary>
/// <see cref="IChatRunNotifier"/> via Web Push
/// (SPEC-20261007-chat-notifications RF-004): entrega <c>run.completed</c>
/// às subscriptions do dono da run — o único caminho que alcança um navegador
/// totalmente fechado (service worker). O envio é pulado quando o usuário já
/// tem conexão SignalR ativa (a aba aberta recebe pelo hub, sem custo de
/// push service). Subscriptions mortas (404/410) são removidas (RFC 8030 §7.3).
/// O payload nunca carrega o conteúdo integral — só título do chat + trecho.
/// </summary>
public sealed partial class WebPushChatRunNotifier(
    AppDbContext db,
    IWebPushSender sender,
    ILogger<WebPushChatRunNotifier> logger) : IChatRunNotifier
{
    /// <summary>
    /// Processa a conclusão da execução de forma assíncrona.
    /// </summary>
    public async Task RunCompletedAsync(ChatRunFinished run, CancellationToken cancellationToken)
    {
        var title = await db.Chats.AsNoTracking()
            .Where(c => c.Id == run.ChatId)
            .Select(c => c.Title)
            .FirstOrDefaultAsync(cancellationToken);
        var link = $"/c/{Uri.EscapeDataString(run.ChatId)}";
        var snippet = Snippet(run.PartialContent);

        // D3 (SPEC-20261009-notification-feed): o evento que dispara push
        // também vira linha do feed in-app — gravado antes dos early-returns
        // porque o feed não depende de aba fechada nem de subscription.
        // Best-effort: falha aqui não pode derrubar o push nem a run.
        try
        {
            db.Notifications.Add(new Notification
            {
                UserId = run.UserId,
                Kind = $"run.{run.Status}",
                Title = title ?? "Chat",
                Body = snippet ?? Snippet(run.Error),
                Link = link,
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            });
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException ex)
        {
            OnFeedPersistFailed(run.RunId, ex);
        }
        catch (InvalidOperationException ex)
        {
            OnFeedPersistFailed(run.RunId, ex);
        }

        // Com aba aberta o hub já entrega run.completed — push só quando o
        // usuário está desconectado (aba fechada/background).
        if (ChatHub.ConnectedUserIds().Contains(run.UserId, StringComparer.Ordinal))
        {
            return;
        }

        var subs = await db.ChatPushSubscriptions
            .Where(s => s.UserId == run.UserId)
            .ToListAsync(cancellationToken);
        if (subs.Count == 0)
        {
            return;
        }

        var payload = JsonSerializer.Serialize(new
        {
            runId = run.RunId,
            chatId = run.ChatId,
            title,
            status = run.Status,
            snippet,
            url = link,
        });

        foreach (var sub in subs)
        {
            var result = await sender.SendAsync(
                sub.Endpoint, sub.P256dh, sub.Auth, payload, cancellationToken);
            if (result.Sent)
            {
                continue;
            }

            if (result.HttpStatus is 404 or 410)
            {
                LogDeadSubscriptionRemoved(logger, sub.Id, result.HttpStatus);
                db.ChatPushSubscriptions.Remove(sub);
            }
            else
            {
                logger.LogWarning(
                    "Envio web push falhou para subscription {Id}: {Error} ({Status})",
                    sub.Id, result.Error, result.HttpStatus);
            }
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Subscription push morta removida: {Id} ({Status})")]
    private static partial void LogDeadSubscriptionRemoved(
        ILogger logger, string id, int? status);

    /// <summary>Falha do feed nunca derruba o push nem a run: limpa o
    /// tracker para não envenenar os SaveChanges seguintes no mesmo contexto.
    /// Exceções fora de EF propagam para o catch do dispatcher.</summary>
    private void OnFeedPersistFailed(string runId, Exception ex)
    {
        db.ChangeTracker.Clear();
        logger.LogWarning(ex, "Falha ao gravar notificação in-app da run {RunId}.", runId);
    }

    /// <summary>
    /// Retorna trecho de o item.
    /// </summary>
    private static string? Snippet(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        var trimmed = content.Trim();
        return trimmed.Length <= 160 ? trimmed : trimmed[..157] + "...";
    }
}
