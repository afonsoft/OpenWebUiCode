namespace OpenWebUI.Application.Contracts;

/// <summary>Sugestão read-only de regra de permissão estreita derivada de
/// aprovações manuais repetidas.</summary>
/// <param name="Action">Ação avaliada pelo runtime de permissões.</param>
/// <param name="Resource">Recurso glob sugerido, no formato usado pelo runtime.</param>
/// <param name="Effect">Efeito sugerido — sempre <c>allow</c> na v1.</param>
/// <param name="Tool">Tool cujas decisões fundamentam a sugestão.</param>
/// <param name="ArgPattern">Padrão estrutural da tool associado às decisões.</param>
/// <param name="ApprovalCount">Quantidade de aprovações manuais agregadas.</param>
/// <param name="DistinctWorkdirs">Quantidade de workdirs observados.</param>
/// <param name="FirstSeenAt">Primeira decisão da janela, em epoch seconds.</param>
/// <param name="LastSeenAt">Última decisão da janela, em epoch seconds.</param>
public sealed record PermissionPromptSuggestion(
    string Action,
    string Resource,
    string Effect,
    string Tool,
    string ArgPattern,
    int ApprovalCount,
    int DistinctWorkdirs,
    long FirstSeenAt,
    long LastSeenAt);

/// <summary>Resposta do endpoint de sugestões para reduzir prompts de permissão.</summary>
/// <param name="Days">Janela analisada em dias.</param>
/// <param name="InspectedDecisions">Decisões aprovadas parseadas na janela.</param>
/// <param name="Suggestions">Sugestões conservadoras, já limitadas e ordenadas.</param>
public sealed record PermissionPromptSuggestionsResponse(
    int Days,
    int InspectedDecisions,
    IReadOnlyList<PermissionPromptSuggestion> Suggestions);
