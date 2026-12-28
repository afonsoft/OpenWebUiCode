namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Kind neutro de campo de elicitation MCP (SPEC-20261227-mcp-elicitation-
/// bridge RF-002/003): o subset primitivo suportado pela ponte. Tipos fora
/// dele (multi-select, nested, array, url mode) nem chegam aqui — o handler
/// recusa antes de qualquer interação.
/// </summary>
public enum McpElicitationFieldKind
{
    /// <summary>Texto livre (string schema).</summary>
    Text,

    /// <summary>Número (number/integer schema) — parse invariant na validação.</summary>
    Number,

    /// <summary>Booleano — renderizado como duas opções fixas.</summary>
    Boolean,

    /// <summary>Escolha única entre <see cref="McpElicitationField.Choices"/>.</summary>
    Choice,
}

/// <summary>
/// Um campo do form de elicitation já traduzido para o contrato neutro da
/// ponte — sem tipos do SDK MCP, para que a implementação da interação
/// (camada Api) não precise conhecer o protocolo. <paramref name="Title"/>/
/// <paramref name="Description"/> são texto não-confiável do server e
/// seguem o mesmo scrub/truncate do ask_user no consumidor.
/// </summary>
/// <param name="Name">Nome da propriedade no schema (chave do content).</param>
/// <param name="Kind">Kind neutro do campo.</param>
/// <param name="Title">Título não-confiável opcional.</param>
/// <param name="Description">Descrição não-confiável opcional.</param>
/// <param name="Required">Se o schema exige resposta não-vazia.</param>
/// <param name="Choices">Valores brutos permitidos quando <see cref="McpElicitationFieldKind.Choice"/>.</param>
/// <param name="MinLength">minLength do schema string, quando presente.</param>
/// <param name="MaxLength">maxLength do schema string, quando presente.</param>
/// <param name="Minimum">minimum do schema number/integer, quando presente.</param>
/// <param name="Maximum">maximum do schema number/integer, quando presente.</param>
public sealed record McpElicitationField(
    string Name,
    McpElicitationFieldKind Kind,
    string? Title,
    string? Description,
    bool Required,
    IReadOnlyList<string>? Choices = null,
    int? MinLength = null,
    int? MaxLength = null,
    double? Minimum = null,
    double? Maximum = null);

/// <summary>
/// Form de elicitation neutro: mensagem não-confiável do server mais os
/// campos suportados, em ordem estável (as respostas realinham por índice).
/// </summary>
/// <param name="ServerName">Nome do server MCP registrado (contexto da UI).</param>
/// <param name="Message">Mensagem não-confiável do server.</param>
/// <param name="Fields">Campos suportados (cap 5 — RF-003).</param>
public sealed record McpElicitationForm(
    string ServerName,
    string Message,
    IReadOnlyList<McpElicitationField> Fields);

/// <summary>Desfecho da interação do dono com o form de elicitation.</summary>
public enum McpElicitationReplyKind
{
    /// <summary>Dono respondeu — answers alinhados por índice aos fields.</summary>
    Answered,

    /// <summary>Dono recusou/pulou explicitamente.</summary>
    Declined,

    /// <summary>Cancelamento/timeout/interrupção — nunca afirmativo.</summary>
    Cancelled,
}

/// <summary>
/// Resposta crua da interação: <paramref name="Answers"/> são strings
/// alinhadas por índice a <see cref="McpElicitationForm.Fields"/> (null =
/// em branco). A validação contra o schema acontece na camada de protocolo
/// (Infrastructure) — a ponte só transporta o que o dono digitou/escolheu.
/// </summary>
public sealed record McpElicitationReply(
    McpElicitationReplyKind Kind,
    IReadOnlyList<string?>? Answers = null);

/// <summary>
/// Ponte de elicitation MCP → interação canônica do dono (RF-009 spec-04 /
/// SPEC-20261227). Implementada na camada Api pelo executor da run (que
/// detém o gate de perguntas) e carregada no contexto da execução — nunca
/// existe fora de uma execução mediada por run, então discovery/refresh/
/// callers não-run nunca anunciam a capacidade.
/// </summary>
public interface IMcpElicitationBridge
{
    /// <summary>
    /// Abre o gate de pergunta canônico para o form e espera a decisão do
    /// dono, com o mesmo teto de tempo das aprovações. Nunca lança por
    /// recusa/timeout/cancelamento — esses desfechos voltam como
    /// <see cref="McpElicitationReplyKind"/>.
    /// </summary>
    Task<McpElicitationReply> ElicitAsync(McpElicitationForm form, CancellationToken ct);
}
