using System.Text.Json;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// <c>builtin loop_pace</c> — decisão de pacing de um loop dinâmico
/// (SPEC-20261213-loop-dynamic-pacing RF-002): ao final de uma iteração
/// de <c>/loop</c> sem intervalo fixo, o agente escolhe o delay da
/// próxima (1–60 min) com o motivo — espera curta enquanto build/PR
/// está ativo, longa quando nada pendente. A decisão fica em config
/// (<c>loop:{automationId}:pace</c>) e o scheduler a consome no tick
/// seguinte para rearmar a automação. Fora de uma iteração de loop
/// dinâmico a tool é no-op com explicação.
/// </summary>
public sealed class LoopPaceBuiltinTool(ConfigService config) : IBuiltinChatTool
{
    /// <inheritdoc />
    public string Name => "loop_pace";

    /// <inheritdoc />
    public string Description =>
        "Schedule the next iteration of a dynamic /loop: choose the delay "
            + "in minutes (1-60) based on what you observed — short while a "
            + "build/PR is active, longer when nothing is pending — plus the "
            + "reason. Call once at the END of a loop iteration.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "minutes": {
              "type": "integer",
              "description": "Delay until the next iteration (1-60 minutes)."
            },
            "reason": {
              "type": "string",
              "description": "Why this delay was chosen (shown to the user)."
            }
          },
          "required": ["minutes", "reason"]
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Read;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var minutes = args.TryGetProperty("minutes", out var m)
            && m.ValueKind == JsonValueKind.Number
            ? Math.Clamp(m.GetInt32(), 1, 60)
            : 10;
        var reason = args.TryGetProperty("reason", out var r)
            && r.ValueKind == JsonValueKind.String
            ? r.GetString() ?? string.Empty
            : string.Empty;
        if (reason.Length > 300)
        {
            reason = reason[..300];
        }

        if (context.RunId is null
            || await config.GetAsync<string?>($"r:{context.RunId}:loop", null, ct) is not { } automationId)
        {
            return new BuiltinToolResult(
                "Esta run não é uma iteração de loop dinâmico — loop_pace ignorado.");
        }

        var payload = JsonSerializer.Serialize(new
        {
            minutes,
            reason,
            at = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        });
        await config.SetAsync($"loop:{automationId}:pace", payload, ct);
        return new BuiltinToolResult(
            $"Próxima iteração em {minutes} min — {reason}",
            new { minutes, reason });
    }
}
