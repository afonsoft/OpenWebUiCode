using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;

namespace OpenWebUI.Infrastructure.SystemPrompt;

/// <summary>
/// Contexto compartilhado dos contribuidores de system prompt
/// (SPEC-20261021-harness-seams RF-B1): carrega os inputs do request mais
/// estado mutável que contribuidores podem ajustar (modelo resolvido,
/// parâmetros mesclados, modelo custom encontrado). Factories memoizadas
/// expõem o binding/workdir do workspace sem repetir a consulta.
/// Vive em Infrastructure porque referencia entidades de Domain —
/// Application não referencia Domain neste codebase.
/// </summary>
public sealed class PromptContext
{
    /// <summary>Request de completion original.</summary>
    public required ChatCompletionRequest Request { get; init; }

    /// <summary>Dono da conversa (isolamento de dados).</summary>
    public required User User { get; init; }

    /// <summary>Chat da run, quando numa conversa persistida.</summary>
    public string? ChatId { get; init; }

    /// <summary>Modo efetivo do agente (<c>chat</c>|<c>plan</c>|<c>build</c>).</summary>
    public string? AgentMode { get; init; }

    /// <summary>Cancelamento do request.</summary>
    public required CancellationToken Ct { get; init; }

    /// <summary>
    /// Texto do último user message — base para RAG/referências/web search.
    /// </summary>
    public required string LastUserText { get; init; }

    /// <summary>
    /// Modelo efetivo — contribuidores podem redirecionar (modelo custom
    /// aponta para o base).
    /// </summary>
    public required string Model { get; set; }

    /// <summary>
    /// Parâmetros efetivos — contribuidores podem mesclar (params do
    /// modelo custom).
    /// </summary>
    public Dictionary<string, object>? Parameters { get; set; }

    /// <summary>Modelo custom resolvido (setado pelo contributor dono).</summary>
    public ModelEntry? CustomModel { get; set; }

    /// <summary>Perfil pequeno de prompt aplicado à família/modelo, quando variants estão ativas.</summary>
    public string? PromptProfileId { get; set; }

    /// <summary>Headers extras resolvidos por variant (SPEC-20261018-model-variants).</summary>
    public Dictionary<string, string>? ExtraHeaders { get; set; }

    /// <summary>Overlay de body resolvido por variant.</summary>
    public System.Text.Json.Nodes.JsonObject? ExtraBody { get; set; }

    /// <summary><c>anthropic</c> → injeta cache_control ephemeral no payload.</summary>
    public string? CacheFormat { get; set; }

    /// <summary>
    /// Aliases de referências anexadas via menções <c>ref:alias</c>
    /// (SPEC-20261018-references) — populado pelo MentionsContributor e
    /// propagado ao <c>BuiltinToolContext.AttachedRefs</c>.
    /// </summary>
    public HashSet<string> AttachedRefs { get; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Cache interno por request para contributors memoizarem dados
    /// carregados uma vez (por exemplo, corpo completo e fallback de catálogo).</summary>
    public Dictionary<object, object?> Items { get; } = new();

    /// <summary>Factory memoizada do binding do workspace (chat → usuário).</summary>
    public Func<CancellationToken, Task<WorkspaceRepoBinding?>>? BindingFactory { get; init; }

    /// <summary>Factory memoizada do workdir efetivo.</summary>
    public Func<CancellationToken, Task<string>>? WorkdirFactory { get; init; }

    private Task<WorkspaceRepoBinding?>? _bindingTask;
    private Task<string>? _workdirTask;

    /// <summary>Binding resolvido uma vez por request (memoizado).</summary>
    public Task<WorkspaceRepoBinding?> GetRepoBindingAsync() =>
        _bindingTask ??= BindingFactory?.Invoke(Ct) ?? Task.FromResult<WorkspaceRepoBinding?>(null);

    /// <summary>Workdir resolvido uma vez por request (memoizado).</summary>
    public Task<string> GetWorkdirAsync() =>
        _workdirTask ??= WorkdirFactory?.Invoke(Ct) ?? Task.FromResult(string.Empty);
}

/// <summary>
/// Contribuidor de seção do system prompt
/// (SPEC-20261021-harness-seams RF-B1): cada bloco do antigo
/// <c>systemParts</c> virou um contributor com <see cref="Order"/> fixo —
/// o composer itera por ordem crescente e concatena as seções na mesma
/// posição de antes. Registrado via DI
/// (<see cref="System.Collections.Generic.IEnumerable{T}"/>); exceção de
/// um contributor é tolerada pelo composer (seção omitida + LogWarning).
/// </summary>
/// <summary>
/// Tier de cache do contributor (SPEC-20261103-agent-prompt-cache RF-001):
/// <see cref="PromptCacheTier.Static"/> (default) vai para o prefixo
/// cacheável; <see cref="PromptCacheTier.Dynamic"/> sai depois do
/// breakpoint — mudanças nele não invalidam o bloco estático.
/// </summary>
public enum PromptCacheTier
{
    /// <summary>Conteúdo estável entre chamadas — entra no prefixo cacheável.</summary>
    Static = 0,

    /// <summary>Conteúdo por-request (modo, data, reminders) — após o breakpoint.</summary>
    Dynamic = 1,
}

/// <summary>
/// Fallback compacto opcional para contributors cuja política é
/// <see cref="PromptEvictionPolicy.DegradeToCatalogOnly"/>. A lista retornada
/// é alinhada por índice à lista de <see cref="ISystemPromptContributor.ContributeAsync"/>:
/// cada item é o catálogo da seção completa correspondente; null/vazio = sem fallback.
/// </summary>
public interface ISystemPromptCatalogFallbackContributor : ISystemPromptContributor
{
    /// <summary>Produz fallbacks compactos alinhados às seções completas.</summary>
    /// <param name="ctx">Contexto do request.</param>
    /// <returns>Catálogos alinhados por índice; itens null/vazios são omitidos.</returns>
    Task<IReadOnlyList<string?>> ContributeCatalogAsync(PromptContext ctx);
}

public interface ISystemPromptContributor
{
    /// <summary>Posição na concatenação (menor primeiro).</summary>
    int Order { get; }

    /// <summary>
    /// Tier de cache (SPEC-20261103-agent-prompt-cache RF-001) —
    /// default <see cref="PromptCacheTier.Static"/>.
    /// </summary>
    PromptCacheTier CacheTier => PromptCacheTier.Static;

    /// <summary>
    /// Identidade estável usada em decisões/manifestos de orçamento. O default
    /// por nome de tipo preserva compatibilidade; contributors centrais usam
    /// ids kebab-case explícitos.
    /// </summary>
    string ContributorId => GetType().Name;

    /// <summary>Prioridade estrutural de orçamento; default é heurística opcional.</summary>
    PromptPriority Priority => PromptPriority.OptionalHeuristics;

    /// <summary>Confiança estrutural da origem; default é conteúdo do sistema.</summary>
    PromptTrustLevel Trust => PromptTrustLevel.System;

    /// <summary>Mínimo de caracteres que a truncagem precisa preservar.</summary>
    int MinChars => 0;

    /// <summary>Máximo de caracteres admitido para este contributor.</summary>
    int MaxChars => int.MaxValue;

    /// <summary>Política de remoção/truncagem quando o orçamento for insuficiente.</summary>
    PromptEvictionPolicy Eviction => PromptEvictionPolicy.OmitWholeSection;

    /// <summary>Se true, a seção é invariante e excesso de orçamento falha fechado.</summary>
    bool Mandatory => false;

    /// <summary>
    /// Produz as seções de system prompt do contributor (0..N strings;
    /// entram na ordem retornada). Pode ajustar <see cref="PromptContext.Model"/>,
    /// <see cref="PromptContext.Parameters"/> e slots compartilhados.
    /// </summary>
    /// <param name="ctx">Contexto do request.</param>
    /// <returns>Seções a concatenar; lista vazia = contributor não se aplica.</returns>
    Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx);
}
