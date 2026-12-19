using System.Text.Json;
namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// <c>builtin:delivery_validate</c> — validação restrita dos agentes de
/// entrega: executa apenas a suíte auto-detectada do workspace. Ao contrário
/// de <c>agent_validate</c>, não expõe override textual de comando, evitando
/// que instruções de repositório/PR transformem validação em shell arbitrário.
/// Mutável → gate de aprovação.
/// </summary>
public sealed class DeliveryValidateBuiltinTool : IBuiltinChatTool
{
    /// <inheritdoc />
    public string Name => "delivery_validate";

    /// <inheritdoc />
    public string Description =>
        "Validate the project using only the auto-detected workspace test "
            + "suite, plus git status. Unlike agent_validate, this restricted "
            + "facade accepts no custom command text.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "timeout_seconds": {
              "type": "integer",
              "description": "Timeout (default 300, max 600).",
              "default": 300
            }
          }
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Exec;

    /// <summary>Executa a validação auto-detectada, sem override de comando.</summary>
    public Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct) =>
        AgentValidateBuiltinTool.ExecuteValidationAsync(
            args, context, ct, allowCustomCommand: false);
}
