namespace OpenWebUI.Application.Contracts;

/// <summary>Texto bruto após <c>/loop</c> no composer (SPEC-20261213-loop-command).</summary>
/// <param name="Text">Argumentos do comando — intervalo + prompt, "list" ou "cancel &lt;id&gt;".</param>
/// <param name="Model">Modelo corrente do composer — herda nas execuções do loop.</param>
public sealed record LoopHandleRequest(string Text, string? Model = null);

/// <summary>Resultado do processamento de um <c>/loop</c>.</summary>
/// <param name="Kind">created | listed | cancelled | maintenance | error.</param>
/// <param name="Detail">Texto humano do resultado (também persistido no chat).</param>
public sealed record LoopHandleResponse(
    string Kind,
    string Detail,
    string? LoopId = null,
    int? IntervalMinutes = null,
    IReadOnlyList<LoopItemResponse>? Loops = null);

/// <summary>Resumo de um loop de sessão para listagem.</summary>
public sealed record LoopItemResponse(
    string Id,
    string ShortId,
    int IntervalMinutes,
    string Prompt,
    long? NextRunAt,
    int Iterations,
    bool Enabled);
