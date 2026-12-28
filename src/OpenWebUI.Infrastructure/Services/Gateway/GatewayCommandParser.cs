namespace OpenWebUI.Infrastructure.Services.Gateway;

/// <summary>Tipo de comando operacional reconhecido no gateway.</summary>
public enum GatewayCommandKind
{
    /// <summary>Sintaxe de comando reconhecida, porém inválida/incompleta.</summary>
    Invalid,

    /// <summary>Consultar estado da conversa/run.</summary>
    Status,

    /// <summary>Interromper a run ativa.</summary>
    Stop,

    /// <summary>Responder uma pergunta pendente.</summary>
    Respond,
}

/// <summary>Comando operacional normalizado do gateway.</summary>
/// <param name="Kind">Tipo do comando.</param>
/// <param name="Answer">Texto da resposta quando <see cref="GatewayCommandKind.Respond"/>.</param>
public sealed record GatewayCommand(GatewayCommandKind Kind, string? Answer = null);

/// <summary>
/// Parser conservador de comandos inline do gateway: reconhece apenas a
/// sintaxe exata documentada para não capturar prompts naturais.
/// </summary>
public static class GatewayCommandParser
{
    /// <summary>Converte texto inbound em comando ou null quando é prompt normal.</summary>
    public static GatewayCommand? Parse(string? text)
    {
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }
        if (trimmed.Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            return new GatewayCommand(GatewayCommandKind.Status);
        }
        if (trimmed.Equals("stop", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("cancel", StringComparison.OrdinalIgnoreCase))
        {
            return new GatewayCommand(GatewayCommandKind.Stop);
        }
        if (trimmed.Equals("respond", StringComparison.OrdinalIgnoreCase))
        {
            return new GatewayCommand(GatewayCommandKind.Invalid);
        }
        const string prefix = "respond ";
        if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var answer = trimmed[prefix.Length..].Trim();
            return answer.Length == 0
                ? new GatewayCommand(GatewayCommandKind.Invalid)
                : new GatewayCommand(GatewayCommandKind.Respond, answer);
        }
        return null;
    }
}
