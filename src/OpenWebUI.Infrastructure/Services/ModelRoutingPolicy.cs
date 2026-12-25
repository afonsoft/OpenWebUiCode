using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>Família tipada da referência de roteamento.</summary>
public enum ModelRoutingKind
{
    /// <summary>Modelo simples de um candidato.</summary>
    Single,
    /// <summary>Orquestração fusion leader/sidekick.</summary>
    Fusion,
    /// <summary>Cadeia simples de fallback intra-run.</summary>
    Chain,
    /// <summary>Pool adaptativo com memória por chat.</summary>
    Adaptive,
}

/// <summary>Regra tipada de herança do modelo filho.</summary>
public enum RoutingChildInheritance
{
    /// <summary>Sem herança especial.</summary>
    None,
    /// <summary>Filhos herdam sidekicks primeiro e leaders como fallback final.</summary>
    SidekicksThenLeadersChain,
    /// <summary>Filhos preservam o pool adaptive completo.</summary>
    AdaptiveRef,
}

/// <summary>Candidato ordenado de uma política de roteamento.</summary>
/// <param name="ModelId">Id concreto do modelo candidato.</param>
/// <param name="Ordinal">Posição na ordem de fallback.</param>
/// <param name="Role">Papel estrutural (<c>leader</c>, <c>sidekick</c> ou <c>candidate</c>).</param>
/// <param name="QualityOrdinal">Ordinal de preferência declarado; nunca é um score inventado.</param>
public sealed record RoutingCandidate(
    string ModelId, int Ordinal, string Role, int QualityOrdinal);

/// <summary>Plano tipado de roteamento/fallback de uma referência de modelo.</summary>
/// <param name="Kind">Família da referência.</param>
/// <param name="Candidates">Candidatos ordenados.</param>
/// <param name="ChildInheritance">Regra de herança para runs filhas.</param>
/// <param name="HasStickyProbe">Se o plano usa sticky/probe adaptativo.</param>
/// <param name="AdaptiveStickyThreshold">Falhas consecutivas antes do sticky; null fora de adaptive.</param>
/// <param name="AdaptiveProbeIntervalSeconds">Intervalo da sonda do preferido; null fora de adaptive.</param>
/// <param name="CostPolicy">Nome estrutural da política de teto de custo.</param>
/// <param name="QualityPolicy">Nome estrutural da política de qualidade.</param>
/// <param name="MaxAttemptsPerCandidate">Tentativas do mesmo candidato antes de fallback.</param>
/// <param name="MaxConsecutiveTimeoutsPerCandidate">Timeouts consecutivos do mesmo candidato.</param>
/// <param name="RequestTimeoutSeconds">Timeout request→headers por candidato; null = sem teto explícito.</param>
/// <param name="StreamIdleTimeoutSeconds">Timeout de ociosidade do stream por candidato; null = sem teto explícito.</param>
public sealed record ModelRoutingPlan(
    ModelRoutingKind Kind,
    IReadOnlyList<RoutingCandidate> Candidates,
    RoutingChildInheritance ChildInheritance,
    bool HasStickyProbe,
    int? AdaptiveStickyThreshold,
    int? AdaptiveProbeIntervalSeconds,
    string CostPolicy,
    string QualityPolicy,
    int MaxAttemptsPerCandidate,
    int MaxConsecutiveTimeoutsPerCandidate,
    int? RequestTimeoutSeconds,
    int? StreamIdleTimeoutSeconds);

/// <summary>Classe estrutural de falha usada por retry e fallback.</summary>
public enum RoutingFailureClass
{
    /// <summary>Timeout de transporte/request.</summary>
    NetworkTimeout,
    /// <summary>Falha de transporte sem status HTTP.</summary>
    NetworkReset,
    /// <summary>HTTP 408.</summary>
    Http408,
    /// <summary>HTTP 409.</summary>
    Http409,
    /// <summary>HTTP 425.</summary>
    Http425,
    /// <summary>HTTP 429.</summary>
    Http429,
    /// <summary>HTTP 5xx.</summary>
    Http5xx,
    /// <summary>Provider explicitamente sobrecarregado.</summary>
    ProviderOverload,
    /// <summary>Quota/créditos do provider esgotados para o candidato atual.</summary>
    ProviderQuotaExhausted,
    /// <summary>Stream interrompido por erro do provider.</summary>
    StreamInterrupted,
    /// <summary>Rejeição por janela de contexto excedida.</summary>
    ContextOverflow,
    /// <summary>Falha de autenticação.</summary>
    Authentication,
    /// <summary>Falha de autorização/permissão de modelo.</summary>
    ModelPermission,
    /// <summary>Schema/request inválido ou modelo indisponível no provider.</summary>
    InvalidRequest,
    /// <summary>Resposta malformada após o parser falhar.</summary>
    MalformedProviderResponse,
    /// <summary>Cancelamento do usuário/infraestrutura.</summary>
    Cancellation,
    /// <summary>Falha permanente ou desconhecida sem outra classe segura.</summary>
    NonRetryable,
}

/// <summary>Avaliação tipada de uma exceção de provider/runtime.</summary>
/// <param name="Class">Classe estrutural.</param>
/// <param name="Retryable">Se o mesmo candidato pode gastar retry ordinário.</param>
/// <param name="FallbackEligible">Se pode avançar para outro candidato.</param>
/// <param name="Terminal">Se a falha é terminal para a cadeia.</param>
public sealed record RoutingFailureAssessment(
    RoutingFailureClass Class,
    bool Retryable,
    bool FallbackEligible,
    bool Terminal);

/// <summary>Ação tipada após uma falha de candidato.</summary>
public enum RoutingFallbackAction
{
    /// <summary>Avança para o próximo candidato.</summary>
    Advance,
    /// <summary>Cadeia esgotada após falha do último candidato.</summary>
    Exhausted,
    /// <summary>Falha terminal/permanente que não deve consumir fallback.</summary>
    PermanentFailure,
    /// <summary>Fallback bloqueado porque houve efeito colateral de tool.</summary>
    BlockedBySideEffects,
}

/// <summary>Decisão estrutural de fallback após uma falha.</summary>
/// <param name="Action">Ação decidida.</param>
/// <param name="Failure">Classificação tipada da exceção.</param>
/// <param name="Position">Posição do candidato que falhou.</param>
/// <param name="NextPosition">Posição seguinte quando <paramref name="Action"/> é Advance.</param>
/// <param name="CandidateCount">Total de candidatos do plano.</param>
/// <param name="SideEffectFree">Se a tentativa permanece livre de efeitos de tool.</param>
public sealed record RoutingFallbackDecision(
    RoutingFallbackAction Action,
    RoutingFailureAssessment Failure,
    int Position,
    int? NextPosition,
    int CandidateCount,
    bool SideEffectFree);

/// <summary>
/// Política pura de roteamento/fallback (SPEC-20261225-typed-routing-fallback).
/// Neste primeiro recorte ela torna explícitos os candidatos, a ordem de
/// qualidade declarada, a herança filha e os limites por candidato já aplicados
/// pelo executor/provider.
/// </summary>
public static class ModelRoutingPolicy
{
    /// <summary>Nome estrutural do teto de custo existente por tier/budget.</summary>
    public const string CostPolicyBudgetTierGate = "budget_tier_gate";

    /// <summary>Nome estrutural da qualidade pela ordem declarada.</summary>
    public const string QualityPolicyDeclaredOrder = "declared_order";

    /// <summary>Falhas consecutivas do preferido antes do sticky adaptativo.</summary>
    public const int AdaptiveStickyFailureThreshold = 3;

    /// <summary>Intervalo da sonda de recuperação do preferido adaptativo.</summary>
    public const int AdaptiveProbeSeconds = 30 * 60;

    /// <summary>Interpreta uma referência existente como plano tipado.</summary>
    public static ModelRoutingPlan Parse(
        string model,
        RetryPolicyOptions retryOptions,
        TimeSpan requestTimeout,
        TimeSpan streamIdleTimeout)
    {
        var kind = ModelRoutingKind.Single;
        var childInheritance = RoutingChildInheritance.None;
        var hasStickyProbe = false;
        IReadOnlyList<string> chain = [model];
        IReadOnlyList<string>? leaders = null;
        IReadOnlyList<string>? sidekicks = null;

        if (FusionModelRef.TryParseChain(model, out var fusionLeaders, out var fusionSidekicks))
        {
            kind = ModelRoutingKind.Fusion;
            childInheritance = RoutingChildInheritance.SidekicksThenLeadersChain;
            leaders = fusionLeaders;
            sidekicks = fusionSidekicks;
            chain = FusionModelRef.EffectiveChain(fusionLeaders, fusionSidekicks);
        }
        else if (ChainModelRef.TryParse(model, out var plainChain))
        {
            kind = ModelRoutingKind.Chain;
            chain = plainChain;
        }
        else if (AdaptiveModelRef.TryParse(model, out var adaptivePool))
        {
            kind = ModelRoutingKind.Adaptive;
            childInheritance = RoutingChildInheritance.AdaptiveRef;
            hasStickyProbe = true;
            chain = adaptivePool;
        }

        var candidates = chain.Select((id, index) => new RoutingCandidate(
            id, index, RoleOf(kind, id, leaders, sidekicks), index)).ToArray();
        return new ModelRoutingPlan(
            kind, candidates, childInheritance, hasStickyProbe,
            hasStickyProbe ? AdaptiveStickyFailureThreshold : null,
            hasStickyProbe ? AdaptiveProbeSeconds : null,
            CostPolicyBudgetTierGate, QualityPolicyDeclaredOrder,
            retryOptions.MaxAttempts, retryOptions.MaxConsecutiveTimeouts,
            TimeoutSeconds(requestTimeout), TimeoutSeconds(streamIdleTimeout));
    }

    /// <summary>Token estrutural snake_case da família de roteamento.</summary>
    public static string KindToken(ModelRoutingKind kind) => kind switch
    {
        ModelRoutingKind.Single => "single",
        ModelRoutingKind.Fusion => "fusion",
        ModelRoutingKind.Chain => "chain",
        ModelRoutingKind.Adaptive => "adaptive",
        _ => "unknown",
    };

    /// <summary>Token estrutural snake_case da classe de falha.</summary>
    public static string FailureToken(RoutingFailureClass failure) => failure switch
    {
        RoutingFailureClass.NetworkTimeout => "network_timeout",
        RoutingFailureClass.NetworkReset => "network_reset",
        RoutingFailureClass.Http408 => "http_408",
        RoutingFailureClass.Http409 => "http_409",
        RoutingFailureClass.Http425 => "http_425",
        RoutingFailureClass.Http429 => "http_429",
        RoutingFailureClass.Http5xx => "http_5xx",
        RoutingFailureClass.ProviderOverload => "provider_overload",
        RoutingFailureClass.ProviderQuotaExhausted => "provider_quota_exhausted",
        RoutingFailureClass.StreamInterrupted => "stream_interrupted",
        RoutingFailureClass.ContextOverflow => "context_overflow",
        RoutingFailureClass.Authentication => "authentication",
        RoutingFailureClass.ModelPermission => "model_permission",
        RoutingFailureClass.InvalidRequest => "invalid_request",
        RoutingFailureClass.MalformedProviderResponse => "malformed_provider_response",
        RoutingFailureClass.Cancellation => "cancellation",
        _ => "non_retryable",
    };

    /// <summary>
    /// Decide fallback entre candidatos depois que o orçamento de retry do
    /// candidato atual já foi esgotado. Efeitos colaterais de tool e
    /// cancelamento continuam bloqueadores absolutos.
    /// </summary>
    public static RoutingFallbackDecision EvaluateFallback(
        ModelRoutingPlan plan,
        int position,
        Exception exception,
        bool toolSideEffectsOccurred)
    {
        var failure = ClassifyFailure(exception);
        var hasNext = position + 1 < plan.Candidates.Count;
        var sideEffectFree = !toolSideEffectsOccurred;
        var action = failure.FallbackEligible switch
        {
            false => RoutingFallbackAction.PermanentFailure,
            true when !sideEffectFree => RoutingFallbackAction.BlockedBySideEffects,
            true when hasNext => RoutingFallbackAction.Advance,
            _ => RoutingFallbackAction.Exhausted,
        };
        return new RoutingFallbackDecision(
            action, failure, position,
            action == RoutingFallbackAction.Advance ? position + 1 : null,
            plan.Candidates.Count, sideEffectFree);
    }

    private static readonly Regex OverloadPattern = new(
        "overloaded|overloaded_error|capacity|temporarily unavailable",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(2));

    /// <summary>Classifica uma falha usando apenas tipo/status/sinal estrutural seguro.</summary>
    public static RoutingFailureAssessment ClassifyFailure(Exception ex)
    {
        if (ex is OperationCanceledException and not TaskCanceledException)
        {
            return TerminalAssessment(RoutingFailureClass.Cancellation);
        }
        if (ProviderRetryPolicy.IsContextOverflow(ex))
        {
            return new RoutingFailureAssessment(
                RoutingFailureClass.ContextOverflow,
                Retryable: false, FallbackEligible: true, Terminal: false);
        }
        if (ex is JsonException)
        {
            return TerminalAssessment(RoutingFailureClass.MalformedProviderResponse);
        }
        if (ex is ModelDisabledException)
        {
            return TerminalAssessment(RoutingFailureClass.ModelPermission);
        }
        if (ex is TaskCanceledException or TimeoutException)
        {
            return TransientAssessment(RoutingFailureClass.NetworkTimeout);
        }
        if (ex is IOException)
        {
            return TransientAssessment(RoutingFailureClass.NetworkReset);
        }
        if (ex is InvalidOperationException ioe)
        {
            return ioe.Message switch
            {
                var m when m.StartsWith("server-error:", StringComparison.Ordinal)
                    => TransientAssessment(RoutingFailureClass.Http5xx),
                var m when m.StartsWith("rate-limit:", StringComparison.Ordinal)
                    => TransientAssessment(RoutingFailureClass.Http429),
                var m when m.StartsWith("provider-timeout:", StringComparison.Ordinal)
                    => TransientAssessment(RoutingFailureClass.NetworkTimeout),
                var m when m.StartsWith("context-overflow:", StringComparison.Ordinal)
                    => new RoutingFailureAssessment(
                        RoutingFailureClass.ContextOverflow,
                        Retryable: false, FallbackEligible: true, Terminal: false),
                _ => TerminalAssessment(RoutingFailureClass.NonRetryable),
            };
        }
        if (ex is HttpRequestException http)
        {
            return ClassifyHttp(http);
        }
        return TerminalAssessment(RoutingFailureClass.NonRetryable);
    }

    private static RoutingFailureAssessment ClassifyHttp(HttpRequestException ex)
    {
        var status = ex.StatusCode;
        if (status is null)
        {
            return TransientAssessment(RoutingFailureClass.NetworkReset);
        }
        if (IsOverload(ex))
        {
            return TransientAssessment(RoutingFailureClass.ProviderOverload);
        }
        var numeric = (int)status.Value;
        var midStream = ex is ProviderHttpException { MidStream: true };
        if (numeric == 402)
        {
            return new RoutingFailureAssessment(
                RoutingFailureClass.ProviderQuotaExhausted,
                Retryable: false, FallbackEligible: true, Terminal: false);
        }
        if (numeric >= 500)
        {
            return TransientAssessment(midStream
                ? RoutingFailureClass.StreamInterrupted
                : RoutingFailureClass.Http5xx);
        }
        if (midStream && numeric is 408 or 409 or 425 or 429)
        {
            return TransientAssessment(RoutingFailureClass.StreamInterrupted);
        }
        return numeric switch
        {
            408 => TransientAssessment(RoutingFailureClass.Http408),
            409 => TransientAssessment(RoutingFailureClass.Http409),
            425 => TransientAssessment(RoutingFailureClass.Http425),
            429 => TransientAssessment(RoutingFailureClass.Http429),
            401 => TerminalAssessment(RoutingFailureClass.Authentication),
            403 => TerminalAssessment(RoutingFailureClass.ModelPermission),
            400 or 404 or 422 => TerminalAssessment(RoutingFailureClass.InvalidRequest),
            _ => TerminalAssessment(RoutingFailureClass.NonRetryable),
        };
    }

    private static bool IsOverload(HttpRequestException ex) =>
        ex is ProviderHttpException { Body: { } body, StatusCode: { } status }
        && ((int)status >= 500 || (int)status == 429)
        && OverloadPattern.IsMatch(body);

    private static RoutingFailureAssessment TransientAssessment(RoutingFailureClass kind) =>
        new(kind, Retryable: true, FallbackEligible: true, Terminal: false);

    private static RoutingFailureAssessment TerminalAssessment(RoutingFailureClass kind) =>
        new(kind, Retryable: false, FallbackEligible: false, Terminal: true);

    private static string RoleOf(
        ModelRoutingKind kind, string id,
        IReadOnlyList<string>? leaders, IReadOnlyList<string>? sidekicks)
    {
        if (kind != ModelRoutingKind.Fusion)
        {
            return "candidate";
        }
        if (leaders?.Contains(id, StringComparer.OrdinalIgnoreCase) == true)
        {
            return "leader";
        }
        return sidekicks?.Contains(id, StringComparer.OrdinalIgnoreCase) == true
            ? "sidekick"
            : "candidate";
    }

    private static int? TimeoutSeconds(TimeSpan value) =>
        value == Timeout.InfiniteTimeSpan ? null : (int)value.TotalSeconds;
}
