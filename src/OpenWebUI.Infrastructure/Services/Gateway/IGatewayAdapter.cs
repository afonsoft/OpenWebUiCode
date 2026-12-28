using OpenWebUI.Domain;

namespace OpenWebUI.Infrastructure.Services.Gateway;

/// <summary>Mensagem normalizada de um update inbound da plataforma.</summary>
/// <param name="ExternalChatId">Chat/conversa na plataforma (ex.: chat.id).</param>
/// <param name="ExternalUserId">Usuário remetente na plataforma (ex.: from.id).</param>
/// <param name="ExternalName">Nome/username de exibição, quando presente.</param>
/// <param name="Text">Texto da mensagem (v1: texto; anexos viram link).</param>
/// <param name="MessageId">Id da mensagem/update na plataforma (dedup/auditoria).</param>
/// <param name="EventId">Id externo do evento entregue pela plataforma, quando existir.</param>
/// <param name="ThreadId">Thread raiz da resposta, quando a plataforma usa threads.</param>
/// <param name="IsDirectMessage">True quando a conversa é direta com o bot.</param>
/// <param name="ServiceUrl">Endpoint regional Bot Connector recebido na Activity, quando aplicável.</param>
public sealed record GatewayInboundMessage(
    string ExternalChatId, string ExternalUserId, string? ExternalName,
    string Text, string? MessageId, string? EventId = null,
    string? ThreadId = null, bool IsDirectMessage = true,
    string? ServiceUrl = null);

/// <summary>Destino normalizado de uma resposta da plataforma.</summary>
/// <param name="ExternalChatId">Chat/conversa na plataforma.</param>
/// <param name="ThreadId">Thread raiz, quando aplicável.</param>
/// <param name="ServiceUrl">Endpoint regional Bot Connector persistido do inbound, quando aplicável.</param>
public sealed record GatewayReplyTarget(
    string ExternalChatId, string? ThreadId = null, string? ServiceUrl = null);

/// <summary>Resultado de um envio para a plataforma.</summary>
/// <param name="Ok">True quando todos os chunks foram aceitos.</param>
/// <param name="Error">Erro resumido (≤200 chars), quando falho.</param>
public sealed record GatewaySendResult(bool Ok, string? Error);

/// <summary>
/// Contrato de adapter de plataforma do messaging gateway
/// (SPEC-20261023-messaging-gateway A): verificação de assinatura,
/// parse do update inbound e envio de resposta.
/// </summary>
public interface IGatewayAdapter
{
    /// <summary>Plataforma atendida (<see cref="GatewayPlatforms"/>).</summary>
    string Platform { get; }

    /// <summary>Header HTTP que carrega a assinatura/segredo de verificação.</summary>
    string SignatureHeader { get; }

    /// <summary>Header HTTP de timestamp da assinatura, quando a plataforma exige.</summary>
    string? TimestampHeader { get; }

    /// <summary>
    /// Valida a assinatura/segredo da chamada inbound — executada antes de
    /// qualquer processamento. Comparação em tempo constante.
    /// </summary>
    /// <param name="channel">Canal resolvido pelo token do endpoint.</param>
    /// <param name="signatureValue">Valor do header <see cref="SignatureHeader"/>.</param>
    /// <param name="timestampValue">Valor do header <see cref="TimestampHeader"/>.</param>
    /// <param name="verificationSecret">Segredo de verificação resolvido do vault.</param>
    /// <param name="rawBody">Corpo cru (para plataformas com HMAC do corpo).</param>
    Task<bool> VerifySignatureAsync(
        GatewayChannel channel, string? signatureValue, string? timestampValue,
        string? verificationSecret, string rawBody);

    /// <summary>
    /// Extrai challenge de verificação de endpoint da plataforma; null quando
    /// o payload não é um handshake suportado.
    /// </summary>
    string? ParseUrlVerificationChallenge(string rawBody);

    /// <summary>
    /// Traduz o corpo do update da plataforma em
    /// <see cref="GatewayInboundMessage"/>; null = update não é mensagem de
    /// texto elegível (filtrado, sem side-effect).
    /// </summary>
    GatewayInboundMessage? ParseInbound(string rawBody);

    /// <summary>
    /// Envia texto ao destino pela API da plataforma — chunked no limite dela
    /// com fallback para texto puro quando o markup falha.
    /// </summary>
    Task<GatewaySendResult> SendReplyAsync(
        GatewayChannel channel, GatewayReplyTarget target, string text,
        string botToken, CancellationToken ct);
}
