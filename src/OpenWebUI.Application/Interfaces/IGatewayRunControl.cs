namespace OpenWebUI.Application.Interfaces;

/// <summary>Snapshot operacional sanitizado de uma run de gateway.</summary>
/// <param name="RunId">Identificador da run.</param>
/// <param name="Status">Status persistido da run.</param>
/// <param name="Model">Modelo solicitado.</param>
/// <param name="IsActive">True quando queued/running/paused.</param>
/// <param name="HasPendingApproval">Há aprovação de tool aguardando decisão.</param>
/// <param name="HasPendingQuestion">Há pergunta aguardando resposta.</param>
public sealed record GatewayRunSnapshot(
    string RunId, string Status, string Model, bool IsActive,
    bool HasPendingApproval, bool HasPendingQuestion);

/// <summary>Resultado sanitizado de uma operação de controle do gateway.</summary>
/// <param name="Ok">True quando a operação foi aplicada/aceita.</param>
/// <param name="Message">Mensagem operacional segura para o canal externo.</param>
public sealed record GatewayRunControlResult(bool Ok, string Message);

/// <summary>
/// Fachada de controle de runs para o messaging gateway. Implementada na
/// camada Api para que o gateway em Infrastructure não dependa de
/// approvals/dispatcher concretos.
/// </summary>
public interface IGatewayRunControl
{
    /// <summary>Retorna a run ativa mais recente do chat, ou a mais recente como contexto.</summary>
    Task<GatewayRunSnapshot?> GetSnapshotAsync(string chatId, CancellationToken ct);

    /// <summary>Pede a interrupção da run ativa mais recente do chat.</summary>
    Task<GatewayRunControlResult> StopActiveAsync(string chatId, CancellationToken ct);

    /// <summary>Responde uma pergunta pendente da run ativa; nunca resolve aprovação de tool.</summary>
    Task<GatewayRunControlResult> RespondPendingQuestionAsync(
        string chatId, string answer, CancellationToken ct);
}
