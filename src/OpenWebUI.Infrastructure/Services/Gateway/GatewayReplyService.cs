using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OpenWebUI.Application.Interfaces;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Infrastructure.Services.Gateway;

/// <summary>
/// Entrega a resposta final de runs de gateway de volta à plataforma
/// (SPEC-20261023-messaging-gateway E/RF-004): implementa
/// <see cref="IChatRunNotifier"/> — em run terminal cujo chat pertence a
/// uma <see cref="GatewaySession"/>, envia o conteúdo final do assistente
/// pelo adapter do canal (chunking + fallback do adapter) e audita a
/// entrega <c>out</c>. Best-effort: falha vira delivery <c>failed</c>,
/// nunca derruba o dispatcher.
/// </summary>
public sealed class GatewayReplyService(
    AppDbContext db,
    IEnumerable<IGatewayAdapter> adapters,
    GatewayInboundService inbound,
    ILogger<GatewayReplyService> logger) : IChatRunNotifier
{
    /// <summary>
    /// Processa a conclusão da execução de forma assíncrona.
    /// </summary>
    public async Task RunCompletedAsync(
        ChatRunFinished run, CancellationToken cancellationToken)
    {
        var session = await db.GatewaySessions.AsNoTracking()
            .FirstOrDefaultAsync(s => s.ChatId == run.ChatId, cancellationToken);
        if (session is null)
        {
            return;
        }
        var peer = await db.GatewayPeers.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == session.PeerId, cancellationToken);
        var channel = peer is null ? null
            : await db.GatewayChannels.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == peer.ChannelId,
                    cancellationToken);
        var adapter = channel is null ? null
            : adapters.FirstOrDefault(a => a.Platform == channel.Platform);
        if (peer is null || channel is null || adapter is null)
        {
            return;
        }
        // Peer bloqueado/canal desligado após o enqueue → não entrega.
        if (peer.Blocked || !channel.Enabled)
        {
            await inbound.AuditAsync(
                new GatewayInboundService.AuditInfo(
                    channel.Id, peer.Id, "out", "skipped",
                    null, run.RunId, null, null), cancellationToken);
            return;
        }

        // Erro genérico ao peer externo — run.Error detalha internals
        // (provider, paths, modelo) e não sai da superfície interna.
        var text = run.Status == ChatRunStatus.Completed
            ? run.PartialContent
              ?? await LastAssistantTextAsync(run.ChatId, cancellationToken)
            : $"A execução terminou com status '{run.Status}'.";
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var botToken = await inbound.ResolveBotTokenAsync(channel, cancellationToken);
        if (botToken is null)
        {
            await inbound.AuditAsync(
                new GatewayInboundService.AuditInfo(
                    channel.Id, peer.Id, "out", "failed",
                    null, run.RunId, null,
                    "secretRef do bot não resolvido"), cancellationToken);
            return;
        }
        var metaJson = await db.ChatRuns.AsNoTracking()
            .Where(r => r.Id == run.RunId)
            .Select(r => r.MetaJson)
            .FirstOrDefaultAsync(cancellationToken);
        var hasGatewayTarget = TryResolveGatewayTarget(metaJson, out var gatewayTarget);
        if ((channel.Platform is GatewayPlatforms.Slack or GatewayPlatforms.Teams) && !hasGatewayTarget)
        {
            await inbound.AuditAsync(
                new GatewayInboundService.AuditInfo(
                    channel.Id, peer.Id, "out", "skipped",
                    null, run.RunId, null,
                    "run sem destino gateway"), cancellationToken);
            return;
        }
        var target = hasGatewayTarget
            ? gatewayTarget!
            : new GatewayReplyTarget(peer.ExternalChatId);
        var send = await adapter.SendReplyAsync(
            channel, target, text, botToken, cancellationToken);
        if (!send.Ok)
        {
            logger.LogWarning(
                "Gateway reply falhou (canal {Channel}, run {Run}): {Error}",
                channel.Id, run.RunId, send.Error);
        }
        await inbound.AuditAsync(
            new GatewayInboundService.AuditInfo(
                channel.Id, peer.Id, "out",
                send.Ok ? "ok" : "failed", null, run.RunId,
                text.Length <= 200 ? text : text[..200],
                send.Error), cancellationToken);
    }

    /// <summary>Extrai o destino persistido no MetaJson da run, quando íntegro.</summary>
    private static bool TryResolveGatewayTarget(
        string? metaJson, out GatewayReplyTarget? target)
    {
        target = null;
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
            var chatId = gateway.TryGetProperty("externalChatId", out var external)
                && external.ValueKind == JsonValueKind.String
                    ? external.GetString() : null;
            var threadId = gateway.TryGetProperty("threadId", out var thread)
                && thread.ValueKind == JsonValueKind.String
                    ? thread.GetString() : null;
            var serviceUrl = gateway.TryGetProperty("serviceUrl", out var service)
                && service.ValueKind == JsonValueKind.String
                    ? service.GetString() : null;
            if (string.IsNullOrWhiteSpace(chatId))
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

    /// <summary>
    /// Executa a operação assíncrona de último assistant texto.
    /// </summary>
    private async Task<string?> LastAssistantTextAsync(
        string chatId, CancellationToken ct) =>
        await db.ChatMessages.AsNoTracking()
            .Where(m => m.ChatId == chatId && m.Role == "assistant")
            .OrderByDescending(m => m.Position)
            .Select(m => m.Content)
            .FirstOrDefaultAsync(ct);
}
