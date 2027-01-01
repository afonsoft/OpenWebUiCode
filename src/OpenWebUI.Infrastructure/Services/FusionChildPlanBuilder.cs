using System.Text.Json;
using System.Text.Json.Serialization;

using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Plano estrutural herdado por runs filhas
/// (SPEC-20261229-fusion-dynamic-routing RF-004 — fatia F1): a
/// composição fusion vira o documento <c>r:{run}:fusion.plan</c>
/// persistido antes do enqueue — shape fechado
/// <c>{source, routerMode, candidates:[{model,role,declaredIndex}]}</c>.
/// Precedência: ref fusion explícita do filho (<c>explicit_fusion</c>)
/// &gt; plano kv do pai reemitido (<c>inherited_fusion</c>, cobre
/// delegações aninhadas) &gt; ref fusion do pai (<c>inherited_fusion</c>).
/// Chains antigas/manuais sem composição fusion não recebem plano —
/// comportamento estático legado preservado por ausência. O roteador
/// dinâmico (F2+) reordena/seleciona sobre este plano.
/// </summary>
public static class FusionChildPlanBuilder
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Resolve o documento do filho. <paramref name="routerMode"/> é o
    /// modo efetivo resolvido no dispatch (params explícito &gt; default
    /// da ref fusion &gt; off) — viaja no plano para recovery/telemetria
    /// da filha não dependerem de re-resolução.
    /// </summary>
    public static FusionChildPlanDocument? Build(
        string? childModel, string? parentRunModel, string? parentPlanJson,
        FusionRouterMode routerMode)
    {
        var modeName = ModeName(routerMode);
        if (FusionModelRef.TryParseChain(childModel, out var childLeaders, out var childSidekicks)
            && childLeaders.Count > 0 && childSidekicks.Count > 0)
        {
            return FromChains(
                childLeaders, childSidekicks,
                FusionChildPlanDocument.SourceExplicitFusion, modeName);
        }

        if (parentPlanJson is not null
            && TryDeserialize(parentPlanJson, out var parentPlan)
            && parentPlan!.Candidates.Count > 0)
        {
            // O modo é da composição: herda o routerMode do plano do pai
            // em vez de re-resolver — a run filha tem modelo folha e a
            // re-resolução cairia em off, desligando o roteador nas
            // delegações aninhadas silenciosamente.
            return new FusionChildPlanDocument(
                FusionChildPlanDocument.CurrentVersion,
                FusionChildPlanDocument.SourceInheritedFusion,
                parentPlan.RouterMode,
                parentPlan.Candidates);
        }

        if (FusionModelRef.TryParseChain(parentRunModel, out var parentLeaders, out var parentSidekicks)
            && parentLeaders.Count > 0 && parentSidekicks.Count > 0)
        {
            return FromChains(
                parentLeaders, parentSidekicks,
                FusionChildPlanDocument.SourceInheritedFusion, modeName);
        }

        return null;
    }

    /// <summary>Serialização camelCase compacta do documento.</summary>
    public static string Serialize(FusionChildPlanDocument document) =>
        JsonSerializer.Serialize(document, JsonOptions);

    /// <summary>Parse tolerante — documento malformado ou versão
    /// desconhecida falha sem throw (o caller decide o fallback).</summary>
    public static bool TryDeserialize(string json, out FusionChildPlanDocument? document)
    {
        document = null;
        try
        {
            var parsed = JsonSerializer.Deserialize<FusionChildPlanDocument>(json, JsonOptions);
            if (parsed is null || parsed.Version != FusionChildPlanDocument.CurrentVersion
                || parsed.Candidates is null
                || parsed.Source is not (FusionChildPlanDocument.SourceInheritedFusion
                    or FusionChildPlanDocument.SourceExplicitFusion))
            {
                return false;
            }
            document = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Nome snake_case do modo no vocabulário da SPEC.</summary>
    public static string ModeName(FusionRouterMode mode) => mode switch
    {
        FusionRouterMode.Off => "off",
        FusionRouterMode.Economy => "economy",
        FusionRouterMode.Balanced => "balanced",
        FusionRouterMode.Quality => "quality",
        _ => "off",
    };

    private static FusionChildPlanDocument FromChains(
        IReadOnlyList<string> leaders, IReadOnlyList<string> sidekicks,
        string source, string modeName)
    {
        var candidates = new List<FusionChildPlanCandidate>(leaders.Count + sidekicks.Count);
        for (var i = 0; i < leaders.Count; i++)
        {
            candidates.Add(new FusionChildPlanCandidate(leaders[i], "leader", i));
        }
        for (var i = 0; i < sidekicks.Count; i++)
        {
            candidates.Add(new FusionChildPlanCandidate(sidekicks[i], "sidekick", i));
        }
        return new FusionChildPlanDocument(
            FusionChildPlanDocument.CurrentVersion, source, modeName, candidates);
    }
}
