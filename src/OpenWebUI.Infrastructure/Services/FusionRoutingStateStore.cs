using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Store do estado de roteamento compartilhado
/// (SPEC-20261229-fusion-dynamic-routing — fatia G1): serialização,
/// fingerprint da composição e leitura tolerante do kv autoritativo
/// <c>r:{run}:routing.active</c>. Divergência com o espelho legado
/// <c>fusion.active</c> ou fingerprint inválido significam estado
/// inconsistente — o recovery trata como hold fail-closed (G4).
/// </summary>
public static class FusionRoutingStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Fingerprint estável da composição — sha256 curto dos ids
    /// ordenados na cadeia efetiva, separados por vírgula.</summary>
    public static string Fingerprint(IReadOnlyList<string> chain)
    {
        var bytes = SHA256.HashData(
            Encoding.UTF8.GetBytes(string.Join(',', chain)));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    /// <summary>Estado inicial da run: primeiro leaf da cadeia efetiva
    /// no papel declarado, contadores zerados, sem cooldown.</summary>
    public static FusionRoutingState Initialize(
        IReadOnlyList<string> leaders, IReadOnlyList<string> sidekicks)
    {
        var chain = FusionModelRef.EffectiveChain(leaders, sidekicks);
        var active = chain[0];
        var role = leaders.Contains(active, StringComparer.Ordinal)
            ? "leader" : "sidekick";
        var declaredIndex = role == "leader"
            ? IndexOf(leaders, active)
            : IndexOf(sidekicks, active);
        return new FusionRoutingState(
            FusionRoutingState.CurrentVersion,
            active, role, declaredIndex,
            DynamicPosition: 0,
            CooldownUntilRound: null,
            // Inicialização não é troca: o leaf inicial é o baseline declarado,
            // então a histerese nasce velha — valor alto em vez de 0 (que
            // significaria "acabou de trocar" e ativaria cooldown/histerese
            // espúrios nas primeiras rodadas da run).
            RoundsSinceLastSwitch: 999,
            FailureCounts: new Dictionary<string, int>(),
            ChainFingerprint: Fingerprint(chain));
    }

    /// <summary>Serialização camelCase compacta.</summary>
    public static string Serialize(FusionRoutingState state) =>
        JsonSerializer.Serialize(state, JsonOptions);

    /// <summary>Parse tolerante — versão desconhecida/malformado falha
    /// sem throw.</summary>
    public static bool TryDeserialize(string json, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out FusionRoutingState? state)
    {
        state = null;
        try
        {
            var parsed = JsonSerializer.Deserialize<FusionRoutingState>(json, JsonOptions);
            if (parsed is null || parsed.Version != FusionRoutingState.CurrentVersion
                || string.IsNullOrEmpty(parsed.ActiveLeaf))
            {
                return false;
            }
            state = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Transição de switch: leaf novo na posição dinâmica dada,
    /// cooldown aplicado e contador de histerese zerado.</summary>
    public static FusionRoutingState Switch(
        FusionRoutingState state, string newLeaf, string newRole,
        int newDeclaredIndex, int newDynamicPosition, int cooldownUntilRound)
    {
        var failures = new Dictionary<string, int>(state.FailureCounts);
        return state with
        {
            ActiveLeaf = newLeaf,
            Role = newRole,
            DeclaredIndex = newDeclaredIndex,
            DynamicPosition = newDynamicPosition,
            CooldownUntilRound = cooldownUntilRound,
            RoundsSinceLastSwitch = 0,
            FailureCounts = failures,
        };
    }

    /// <summary>Falha técnica registrada no leaf — contador por leaf
    /// alimenta a sequência role-aware de fallback (G4).</summary>
    public static FusionRoutingState RegisterFailure(
        FusionRoutingState state, string leaf)
    {
        var failures = new Dictionary<string, int>(state.FailureCounts);
        failures[leaf] = failures.TryGetValue(leaf, out var count) ? count + 1 : 1;
        return state with { FailureCounts = failures };
    }

    /// <summary>Tick de round sem switch — histerese avança e cooldown
    /// expira naturalmente ao passar do round limite.</summary>
    public static FusionRoutingState TickRound(FusionRoutingState state) =>
        state with { RoundsSinceLastSwitch = state.RoundsSinceLastSwitch + 1 };

    /// <summary>Estado consistente com o espelho legado e a composição?
    /// Divergência = recovery fail-closed (hold) — nunca segue com estado
    /// contraditório.</summary>
    public static bool IsConsistent(
        FusionRoutingState state, string? legacyMirrorActive,
        IReadOnlyList<string> chain) =>
        (legacyMirrorActive is null
            || string.Equals(state.ActiveLeaf, legacyMirrorActive, StringComparison.Ordinal))
        && string.Equals(state.ChainFingerprint, Fingerprint(chain), StringComparison.Ordinal);
    private static int IndexOf(IReadOnlyList<string> list, string value)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], value, StringComparison.Ordinal))
            {
                return i;
            }
        }
        return -1;
    }
}
