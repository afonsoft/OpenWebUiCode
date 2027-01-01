using System.Text.Json;
using System.Text.Json.Serialization;

using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Plano estrutural herdado por runs filhas
/// (SPEC-20261229-fusion-dynamic-routing RF-004 — fatia F1): a
/// composição fusion do pai (ou a ref fusion explícita do próprio
/// filho) vira o documento <c>r:{run}:fusion.plan</c> persistido antes
/// do enqueue — candidatos com model/role/declaredIndex/source. O
/// roteador dinâmico (F2+) reordena/seleciona sobre este plano; chains
/// antigas e refs manuais entram por fallback de parse da ref do pai
/// (<c>source=legacy</c>) — compatibilidade sem migration.
/// </summary>
public static class FusionChildPlanBuilder
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Fonte: ref fusion explícita do próprio filho.</summary>
    public const string SourceExplicit = "explicit";

    /// <summary>Fonte: composição herdada do plano do pai.</summary>
    public const string SourceInherited = "inherited";

    /// <summary>Fonte: parse da ref fusion do pai sem plano kv (legado).</summary>
    public const string SourceLegacy = "legacy";

    /// <summary>
    /// Resolve o documento do filho: ref fusion explícita do filho vence
    /// (source=explicit); sem ela, o plano kv do pai é reemitido filtrado
    /// (source=inherited); sem plano kv, a ref fusion do pai é parseada
    /// direto (source=legacy — chains antigas/manuais). Sem composição
    /// em nenhum caminho → null (runs plain não carregam plano).
    /// </summary>
    public static FusionChildPlanDocument? Build(
        string? childModel, string? parentRunModel, string? parentPlanJson)
    {
        if (FusionModelRef.TryParseChain(childModel, out var childLeaders, out var childSidekicks)
            && childLeaders.Count > 0 && childSidekicks.Count > 0)
        {
            return FromChains(childLeaders, childSidekicks, SourceExplicit);
        }

        if (parentPlanJson is not null
            && TryDeserialize(parentPlanJson, out var parentPlan)
            && parentPlan!.Candidates.Count > 0)
        {
            return new FusionChildPlanDocument(
                FusionChildPlanDocument.CurrentVersion,
                parentPlan.Candidates
                    .Select(c => c with { Source = SourceInherited })
                    .ToList());
        }

        if (FusionModelRef.TryParseChain(parentRunModel, out var parentLeaders, out var parentSidekicks)
            && parentLeaders.Count > 0 && parentSidekicks.Count > 0)
        {
            return FromChains(parentLeaders, parentSidekicks, SourceLegacy);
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
                || parsed.Candidates is null)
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

    private static FusionChildPlanDocument FromChains(
        IReadOnlyList<string> leaders, IReadOnlyList<string> sidekicks, string source)
    {
        var candidates = new List<FusionChildPlanCandidate>(leaders.Count + sidekicks.Count);
        for (var i = 0; i < leaders.Count; i++)
        {
            candidates.Add(new FusionChildPlanCandidate(leaders[i], "leader", i, source));
        }
        for (var i = 0; i < sidekicks.Count; i++)
        {
            candidates.Add(new FusionChildPlanCandidate(sidekicks[i], "sidekick", i, source));
        }
        return new FusionChildPlanDocument(FusionChildPlanDocument.CurrentVersion, candidates);
    }
}
