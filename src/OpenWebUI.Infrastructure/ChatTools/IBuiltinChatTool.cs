using System.Text.Json;

namespace OpenWebUI.Infrastructure.ChatTools;

/// <summary>
/// Resultado de uma tool built-in: texto para o modelo no papel
/// <c>role=tool</c> e um payload JSON estruturado emitido como
/// <c>tool_result.result</c> no SSE — o cliente usa para renderização rica
/// (ex.: <c>{"imagePath": ...}</c> vira <c>&lt;img&gt;</c> inline no transcript;
/// <c>{"jobId": ...}</c> vira chip de job).
/// </summary>
/// <param name="Text">Texto retornado ao modelo.</param>
/// <param name="Result">Payload estruturado (null = só texto).</param>
/// <param name="Refused">Se a tool se recusou a executar por política.</param>
/// <param name="RefuseReason">Motivo da recusa.</param>
/// <param name="ErrorCode">Código seguro opcional da recusa/erro, sem texto livre.</param>
/// <param name="ErrorRetryable">Se a mesma invocation pode ser repetida com chance de sucesso.</param>
public sealed record BuiltinToolResult(
    string Text,
    object? Result = null,
    bool Refused = false,
    string? RefuseReason = null,
    string? ErrorCode = null,
    bool ErrorRetryable = false);

/// <summary>
/// Tier de aprovação declarado por tool (SPEC-20261013-approval-tiers
/// RF-001): <see cref="Read"/> executa livre em qualquer preset;
/// <see cref="Write"/> altera estado confinado; <see cref="Exec"/>
/// executa código/ação arbitrária. Tools novas devem declarar o tier
/// correto — quando em dúvida, <see cref="Exec"/> (fail-closed).
/// </summary>
public enum ApprovalTier
{
    /// <summary>Somente leitura — nunca passa pelo gate.</summary>
    Read = 0,

    /// <summary>Mutação confinada (workspace, dados do app).</summary>
    Write = 1,

    /// <summary>Código/comando/ação externa arbitrária.</summary>
    Exec = 2,
}

/// <summary>
/// Contrato opcional para operações que exigem aprovação explícita do dono
/// mesmo em presets autônomos — usado para gasto cobrável/ações externas que
/// não podem ser inferidas de uma resposta auto-pick do <c>ask_user</c>.
/// </summary>
public interface IBuiltinExplicitApprovalTool
{
    /// <summary>Se estes argumentos exigem aprovação explícita do dono.</summary>
    bool RequiresExplicitApproval(JsonElement args);

    /// <summary>
    /// Se uma regra/override/aprovação durável previamente configurada pelo
    /// dono pode autorizar esta operação sem nova decisão. O default preserva
    /// o modelo de permissions-v2; capabilities externas de entrega podem
    /// recusar pré-autorização para garantir consentimento fresco por push/PR.
    /// </summary>
    bool AllowsDurablePreauthorization => true;

    /// <summary>Resumo estrutural seguro para o prompt de aprovação; null usa só os args.</summary>
    Task<string?> DescribeExplicitApprovalAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct);
}

/// <summary>
/// Tool built-in do chat (SPEC-20261007-chat-agent-tools): implementação em
/// processo registrada com id <c>builtin:{name}</c>, despatched pelo
/// <see cref="Services.ToolExecutor"/> quando a URL do Tool é
/// <c>builtin://{name}</c>. Cada tool declara <see cref="ParametersJson"/>
/// (schema JSON que vai ao provider) e <see cref="RequiresApproval"/> (mutável
/// → gate do preset de tool safety).
/// </summary>
public interface IBuiltinChatTool
{
    /// <summary>Nome da função exposto ao modelo (anunciado como <c>builtin_{Name}</c>).</summary>
    string Name { get; }

    /// <summary>Descrição exposta ao modelo.</summary>
    string Description { get; }

    /// <summary>JSON Schema dos parâmetros (campo <c>parameters</c> do spec).</summary>
    string ParametersJson { get; }

    /// <summary>Tier de aprovação declarado (SPEC-20261013-approval-tiers).</summary>
    ApprovalTier Tier { get; }

    /// <summary>
    /// Se a execução tem efeitos colaterais e exige aprovação —
    /// derivado do <see cref="Tier"/> (mutável = tier != <see cref="ApprovalTier.Read"/>).
    /// </summary>
    bool RequiresApproval => Tier != ApprovalTier.Read;

    /// <summary>
    /// Se a tool é pura de leitura e pode executar concorrente com outras
    /// paralelizáveis no mesmo round (SPEC-20261016-parallel-tool-calls
    /// RF-001). Default conservador <c>false</c>: <see cref="Tier"/> Read
    /// não basta — tools sem gate mas com efeito (task tracker, ask_user,
    /// generate_*) continuam sequenciais. Tools externas (HTTP/MCP/python)
    /// nunca paralelizam nesta fase.
    /// </summary>
    bool SafeInParallel => false;

    /// <summary>
    /// Executa a tool com os argumentos do modelo no contexto da run.
    /// </summary>
    /// <param name="args">Documento JSON dos argumentos do tool call.</param>
    /// <param name="context">Dono/chat/run/workspace.</param>
    /// <param name="ct">Token de cancelamento da run.</param>
    /// <returns>Texto para o modelo + payload estruturado para o cliente.</returns>
    Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct);
}
