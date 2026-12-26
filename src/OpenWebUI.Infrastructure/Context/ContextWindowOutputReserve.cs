using System.Text.Json;
using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Infrastructure.Context;

/// <summary>Reserva de saída explícita em <c>max_tokens</c>; valores
/// ausentes/inválidos caem no default conservador do coordenador.</summary>
public static class ContextWindowOutputReserve
{
    /// <summary>Extrai apenas o valor numérico positivo de <c>max_tokens</c>.</summary>
    public static int? FromRequest(ChatCompletionRequest request)
    {
        if (request.Params is null
            || !request.Params.TryGetValue("max_tokens", out var raw))
        {
            return null;
        }
        return raw switch
        {
            int i when i > 0 => i,
            long l when l > 0 && l <= int.MaxValue => (int)l,
            JsonElement { ValueKind: JsonValueKind.Number } el
                when el.TryGetInt32(out var parsed) && parsed > 0 => parsed,
            string text when int.TryParse(text, out var parsed) && parsed > 0 => parsed,
            _ => null,
        };
    }
}
