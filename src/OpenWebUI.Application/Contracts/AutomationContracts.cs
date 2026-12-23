namespace OpenWebUI.Application.Contracts;

/// <summary>Automação exibida na lista do usuário.</summary>
/// <param name="ActionKind">prompt | skill | mcp | reminder | webhook | run (RF-001).</param>
/// <param name="TimeZoneId">Fuso IANA de daily/weekly/cron (SPEC-20261115-scheduler-advanced).</param>
/// <param name="CronExpression">Expressão cron quando ScheduleKind = cron.</param>
/// <param name="ApprovalPreset">Preset de aprovação do chat em ActionKind = run.</param>
/// <param name="ActionJson">Payload da ação (skill/mcp/reminder/webhook).</param>
/// <param name="PermissionMode">default | auto | bypass — futuro gate de tools.</param>
/// <param name="ChatId">Chat reutilizado nas execuções; nulo cria chat novo.</param>
public sealed record AutomationResponse(
    string Id,
    string Name,
    string Prompt,
    string ModelId,
    string ScheduleKind,
    int IntervalMinutes,
    string? TimeOfDay,
    int? Weekday,
    bool Enabled,
    long? NextRunAt,
    long CreatedAt,
    long UpdatedAt,
    string ActionKind = "prompt",
    string? ActionJson = null,
    string PermissionMode = "default",
    string? ChatId = null,
    string? MisfirePolicy = null,
    int ConsecutiveFailures = 0,
    string? TimeZoneId = null,
    string? CronExpression = null,
    string? ApprovalPreset = null);

/// <summary>Criação/atualização de automação.</summary>
/// <param name="ScheduleKind">interval | daily | weekly | once | cron.</param>
/// <param name="IntervalMinutes">Minutos entre execuções (kind=interval, mín. 1).</param>
/// <param name="TimeOfDay">"HH:mm" no fuso de <paramref name="TimeZoneId"/> (kind=daily/weekly).</param>
/// <param name="Weekday">0-6 domingo..sábado (kind=weekly).</param>
/// <param name="TimeZoneId">Fuso IANA (daily/weekly/cron); default "UTC".</param>
/// <param name="CronExpression">Expressão cron (kind=cron, validada via Cronos).</param>
/// <param name="ApprovalPreset">allow-readonly | approve-mutations | always-allow (kind=run).</param>
/// <param name="RunAt">Execução única em epoch seconds UTC (kind=once).</param>
/// <param name="InMinutes">Execução única daqui a N minutos (kind=once, alternativa a RunAt).</param>
/// <param name="ActionKind">prompt | skill | mcp | reminder | webhook; default "prompt".</param>
/// <param name="ActionJson">Payload validado por ActionKind (skill/mcp/reminder/webhook).</param>
/// <param name="PermissionMode">default | auto | bypass.</param>
/// <param name="ChatId">Chat a reutilizar nas execuções.</param>
public sealed record AutomationUpsertRequest(
    string Name,
    string Prompt,
    string ModelId,
    string ScheduleKind,
    int? IntervalMinutes,
    string? TimeOfDay,
    int? Weekday,
    bool? Enabled,
    long? RunAt = null,
    int? InMinutes = null,
    string? ActionKind = null,
    string? ActionJson = null,
    string? PermissionMode = null,
    string? ChatId = null,
    string? MisfirePolicy = null,
    string? TimeZoneId = null,
    string? CronExpression = null,
    string? ApprovalPreset = null);

/// <summary>Execução registrada de uma automação.</summary>
/// <param name="ActionKind">Tipo de ação executada.</param>
/// <param name="Output">Saída capada (4 KiB) do caller (mcp/webhook/reminder).</param>
/// <param name="RunId">ChatRun enfileirada quando ActionKind = run.</param>
public sealed record AutomationRunResponse(
    string Id,
    string AutomationId,
    string AutomationName,
    string Status,
    string? Error,
    string? ChatId,
    long StartedAt,
    long FinishedAt,
    string ActionKind = "prompt",
    string? Output = null,
    bool Missed = false,
    string? RunId = null);

/// <summary>Estatísticas de execução de uma automação (RF-001 observability).</summary>
/// <param name="SuccessRate">% de runs ok nas últimas 20 (0-100).</param>
/// <param name="Runs">Últimas 10 runs, mais novas primeiro.</param>
public sealed record AutomationStatsResponse(
    int Total,
    int Ok,
    int Failed,
    double SuccessRate,
    long? LastRunAt,
    string? LastError,
    int ConsecutiveFailures,
    List<AutomationRunResponse> Runs);

/// <summary>
/// Nível de saúde da automação no badge da UI (RF-002): vermelho quando
/// a taxa de sucesso das últimas 20 runs &lt;70%, ≥3 falhas consecutivas
/// ou desabilitada pelo circuit breaker; amarelo entre 70-90% ou 1-2
/// falhas seguidas; verde no restante.
/// </summary>
public static class AutomationHealth
{
    /// <summary>Devolve <c>ok</c> | <c>warn</c> | <c>bad</c>.</summary>
    public static string Level(
        bool enabled, int consecutiveFailures, AutomationStatsResponse? stats)
    {
        if ((!enabled && consecutiveFailures >= 5) || consecutiveFailures >= 3)
        {
            return "bad";
        }
        if (consecutiveFailures >= 1)
        {
            return "warn";
        }
        if (stats is null || stats.Total == 0 || stats.SuccessRate >= 90)
        {
            return "ok";
        }
        return stats.SuccessRate >= 70 ? "warn" : "bad";
    }
}

/// <summary>Regra declarativa de filtro de webhook para um campo de payload.</summary>
/// <param name="Eq">Igualdade ordinal de string.</param>
/// <param name="In">Conjunto aceito de valores de string.</param>
/// <param name="Contains">Substring ordinal exigida em valor de string.</param>
/// <param name="Exists">Exigência de presença/ausência do campo.</param>
public sealed record AutomationHookFilterRule(
    string? Eq = null,
    string[]? In = null,
    string? Contains = null,
    bool? Exists = null);

/// <summary>Webhook de automação vinculado a um chat (RF-021); <c>SecurityReview</c>
/// indica se a pipeline <c>pr-review</c> inclui a camada dedicada de segurança.
/// <c>Provider</c>, <c>TemplateKey</c> e <c>Filters</c> descrevem a configuração
/// first-class sem expor o signing secret.</summary>
public sealed record AutomationHookResponse(
    string Id,
    string Name,
    string ChatId,
    bool Enabled,
    long CreatedAt,
    long? LastFiredAt,
    string Url,
    string? Pipeline = null,
    string? ModelId = null,
    string[]? Labels = null,
    bool SecurityReview = false,
    string? Provider = null,
    string? TemplateKey = null,
    Dictionary<string, AutomationHookFilterRule>? Filters = null,
    bool InlineComments = false,
    int? InlineMaxPerReview = null,
    int? InlineMaxPerFile = null);

/// <summary>
/// Criação de webhook de automação; ChatId nulo cria um chat novo.
/// Campos v2 (SPEC-20261021-harness-seams RF-D1): <c>Secret</c> liga a
/// verificação HMAC-SHA256; <c>Provider</c> =
/// generic|github|jira|linear|pagerduty; <c>Events</c> = filtro de tipos de
/// evento; <c>TemplateKey</c>/<c>Filters</c> =
/// template/filtros first-class de providers externos; <c>PromptTemplate</c> =
/// texto com placeholders <c>{{campo.path}}</c> do payload. Em
/// <c>pipeline=pr-review</c>, <c>SecurityReview</c> habilita a camada dedicada
/// de segurança na mesma run read-only e <c>InlineComments</c> habilita a
/// publicação opt-in de review comments formais restritos a COMMENT; caps inline
/// configuráveis ficam limitados aos tetos seguros.
/// </summary>
public sealed record AutomationHookCreateRequest(
    string Name,
    string? ChatId,
    string? Secret = null,
    string? Provider = null,
    string[]? Events = null,
    string? PromptTemplate = null,
    string? RepoSlug = null,
    string? PersonaId = null,
    string? AgentMode = null,
    string? Pipeline = null,
    string? ModelId = null,
    string[]? Labels = null,
    bool SecurityReview = false,
    string? TemplateKey = null,
    Dictionary<string, AutomationHookFilterRule>? Filters = null,
    bool InlineComments = false,
    int? InlineMaxPerReview = null,
    int? InlineMaxPerFile = null);

/// <summary>
/// Substituição completa da configuração de inline comments de um hook
/// <c>pr-review</c> existente. <c>InlineComments</c> é obrigatório; caps nulos
/// usam os defaults seguros e são limpos quando inline é desabilitado.
/// </summary>
public sealed record AutomationHookInlineCommentsUpdateRequest(
    bool? InlineComments,
    int? InlineMaxPerReview = null,
    int? InlineMaxPerFile = null);

/// <summary>Entrega registrada de um disparo de webhook (RF-D2).</summary>
public sealed record AutomationHookDeliveryResponse(
    string Id,
    string? DeliveryKey,
    string? EventType,
    long ReceivedAt,
    string Status,
    string? RunId,
    string? Error,
    string? SecurityWarning,
    string? PayloadMetaJson = null);

/// <summary>Resposta do disparo de webhook (run enfileirada).</summary>
public sealed record AutomationHookFireResponse(string RunId, string ChatId, string Status);

/// <summary>Configuração da integração n8n (admin).</summary>
public sealed record N8nConfigResponse(bool Configured, string? BaseUrl, bool HasApiKey);

/// <summary>Atualização da configuração n8n; campos nulos mantêm o valor atual.</summary>
public sealed record N8nConfigUpdateRequest(string? BaseUrl, string? ApiKey);

/// <summary>Workflow do n8n exposto pela API pública.</summary>
public sealed record N8nWorkflowResponse(string Id, string Name, bool Active);
