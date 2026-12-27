using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools;

/// <summary>
/// Contexto de execução das tools built-in
/// (SPEC-20261007-chat-agent-tools): quem chamou, em qual chat/run e o
/// diretório de trabalho confinado (<c>data/workspaces/{userId}</c>).
/// Construído no endpoint/executor — nunca por a tool.
/// </summary>
/// <param name="UserId">Dono da conversa (isolamento).</param>
/// <param name="ChatId">Chat da run, quando conhecido.</param>
/// <param name="RunId">Run ativa, quando dentro do dispatcher.</param>
/// <param name="WorkspacePath">Diretório de trabalho do usuário.</param>
/// <param name="UploadDir">Diretório de uploads do usuário (imagens geradas).</param>
/// <param name="Model">
/// Modelo da run — usado por tools que chamam provider (ex.:
/// context_compact sumariza com ele; SPEC-20261020-context-snapshots RF-008).
/// </param>
/// <param name="AttachedRefs">
/// Aliases de referências anexadas via <c>@alias</c> no composer
/// (SPEC-20261018-references RF-003) — tools <c>ref://</c> só resolvem
/// aliases presentes aqui; subagent herda o conjunto do chat pai.
/// </param>
/// <param name="EditWatcher">Watcher de edições externas no workdir
/// (SPEC-20261124-devin-parity-batch2 RF-002) — criado por run pelo
/// executor; o pipeline marca escritas das tools e drena o resto
/// como nota <c>&lt;user_edits&gt;</c>.</param>
/// <param name="InvocationId">Identidade canônica da invocação lógica,
/// presente apenas no snapshot imutável por call — nunca no contexto base da run.</param>
/// <param name="ProviderCallId">Id original da chamada emitido pelo provider,
/// preservado só para correlação; não é a identidade canônica da invocação.</param>
/// <param name="ElicitationBridge">Ponte de elicitation MCP viva apenas em
/// execuções mediadas por run (SPEC-20261227-mcp-elicitation-bridge RF-001):
/// construída pelo executor com o gate canônico da run; null em qualquer
/// outro caller — e então a capacidade elicitation nem é anunciada.</param>
public sealed record BuiltinToolContext(
    string UserId,
    string? ChatId,
    string? RunId,
    string WorkspacePath,
    string UploadDir,
    string? Model = null,
    IReadOnlyList<string>? AttachedRefs = null,
    WorkspaceEditWatcher? EditWatcher = null,
    string? InvocationId = null,
    string? ProviderCallId = null,
    IMcpElicitationBridge? ElicitationBridge = null);
