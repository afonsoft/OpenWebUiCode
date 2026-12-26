using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenWebUI.Infrastructure.ChatTools;

/// <summary>
/// Matriz formal e imutável de isolamento/herança de subagents
/// (SPEC-20261226-subagent-isolation-matrix RF-001/RF-004). Os valores são
/// identificadores estruturais curtos — nunca prompt, transcript,
/// argumentos, comandos, URLs, output ou secrets.
/// </summary>
public static class SubagentIsolationMatrix
{
    /// <summary>Teto global da cadeia de delegação: depth 0 é a run raiz.</summary>
    public const int MaxDepth = 3;

    private const string InternalTools = "parent-intersection-agent-allowlist";
    private const string InternalWorkspace = "shared-parent-or-explicit-repo";
    private const string InternalRuntime = "child-run-same-server";
    private const string InternalSecrets = "same-owner-agent-env-scope";
    private const string InternalCost = "inherited-ceiling-narrows-only";
    private const string InternalModelEffort = "direct-override-agent-or-parent";

    private static readonly FrozenDictionary<string, SubagentIsolationProfile> Matrix =
        new Dictionary<string, SubagentIsolationProfile>(StringComparer.Ordinal)
        {
            ["fresh"] = new(
                "fresh", "explicit-only", false, false, false, true, false,
                InternalTools, InternalWorkspace, InternalRuntime,
                InternalSecrets, InternalCost, InternalModelEffort,
                MaxDepth, true),
            ["fork"] = new(
                "fork", "filtered-parent-transcript", true, false, false,
                false, false, InternalTools, InternalWorkspace,
                InternalRuntime, InternalSecrets, InternalCost,
                InternalModelEffort, MaxDepth, true),
            ["fork-background"] = new(
                "fork-background", "filtered-parent-transcript", true, false,
                true, false, false, InternalTools, InternalWorkspace,
                InternalRuntime, InternalSecrets, InternalCost,
                InternalModelEffort, MaxDepth, true),
            ["persistent"] = new(
                "persistent", "scoped-stable-memory", false, true, false,
                true, false, InternalTools, InternalWorkspace,
                "resumable-child-run-same-server", InternalSecrets,
                InternalCost, InternalModelEffort, MaxDepth, true),
            ["external"] = new(
                "external", "explicit-serialized-only", false, false, false,
                false, false, "delegate-exec-gate-no-child-tool-inheritance",
                "selected-workdir-cwd-no-os-sandbox", "external-cli-process",
                "host-process-environment-only",
                "external-cli-outside-run-cost-ledger",
                "external-cli-controlled", 0, true),
            ["team"] = new(
                "team", "explicit-shared-state", false, false, false,
                true, true, "underlying-spawn-policy",
                "underlying-spawn-workspace", "underlying-spawn-runtime",
                InternalSecrets, "underlying-spawn-cost-policy",
                "underlying-spawn-model-policy", MaxDepth, true),
        }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Perfis imutáveis indexados por nome estrutural.</summary>
    public static IReadOnlyDictionary<string, SubagentIsolationProfile> Profiles => Matrix;

    /// <summary>Devolve o perfil obrigatório de um nome conhecido.</summary>
    /// <param name="kind">Nome estrutural do perfil.</param>
    /// <returns>O perfil imutável correspondente.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Perfil desconhecido.</exception>
    public static SubagentIsolationProfile Get(string kind) =>
        Matrix.TryGetValue(kind, out var profile)
            ? profile
            : throw new ArgumentOutOfRangeException(
                nameof(kind), kind, "Unknown subagent isolation profile.");

    /// <summary>Indica se o valor é aceito pelo schema público
    /// <c>subagent_type</c> de <c>delegate_task</c>.</summary>
    /// <param name="value">Valor vindo dos argumentos da tool.</param>
    public static bool IsPublicSpawnType(string value) =>
        value is "fresh" or "fork" or "fork-background";

    /// <summary>
    /// Faz merge de metadata estrutural em JSON existente. JSON malformado é
    /// tratado como objeto vazio para que recovery/legacy nunca bloqueie um
    /// dispatch; chaves existentes válidas são preservadas.
    /// </summary>
    /// <param name="existingMetadata">JSON de metadata pré-existente opcional.</param>
    /// <param name="profile">Perfil efetivo da run filha.</param>
    /// <param name="teamOverlay">Se o dispatch explicitamente juntou o filho ao team.</param>
    /// <returns>JSON estrutural serializado.</returns>
    public static string MergeMetadataJson(
        string? existingMetadata, SubagentIsolationProfile profile, bool teamOverlay)
    {
        JsonObject meta;
        try
        {
            meta = string.IsNullOrWhiteSpace(existingMetadata)
                ? []
                : JsonNode.Parse(existingMetadata) as JsonObject ?? [];
        }
        catch (JsonException)
        {
            meta = [];
        }
        meta["subagentIsolation"] = MetadataFor(profile, teamOverlay);
        return meta.ToJsonString();
    }

    /// <summary>
    /// Projeta metadata estrutural bounded para <c>ChatRun.MetaJson</c>.
    /// A projeção contém somente identificadores e booleanos da matriz —
    /// nunca conteúdo do prompt/transcript, comandos, URLs, outputs,
    /// argumentos ou secrets.
    /// </summary>
    /// <param name="profile">Perfil efetivo da run filha.</param>
    /// <param name="teamOverlay">Se o dispatch explicitamente juntou o filho ao team.</param>
    /// <returns>Objeto estrutural pronto para serialização.</returns>
    private static JsonObject MetadataFor(
        SubagentIsolationProfile profile, bool teamOverlay) => new()
        {
            ["kind"] = profile.Kind,
            ["contextInheritance"] = profile.ContextInheritance,
            ["filtersInheritedToolOutput"] = profile.FiltersInheritedToolOutput,
            ["stableScopedMemory"] = profile.StableScopedMemory,
            ["backgroundPermissionConstraints"] = profile.BackgroundPermissionConstraints,
            ["canSpawnSameKind"] = profile.CanSpawnSameKind,
            ["teamSharedState"] = teamOverlay
                ? "explicit-task-inbox-roster"
                : "none",
            ["toolPermissionEnvelope"] = profile.ToolPermissionEnvelope,
            ["workspaceIsolation"] = profile.WorkspaceIsolation,
            ["runtimeIsolation"] = profile.RuntimeIsolation,
            ["secretIsolation"] = profile.SecretIsolation,
            ["costInheritance"] = profile.CostInheritance,
            ["modelEffortInheritance"] = profile.ModelEffortInheritance,
            ["depthCeiling"] = profile.MaxDepth,
            ["parallelSafe"] = profile.ParallelSafe,
        };
}

/// <summary>
/// Perfil imutável de isolamento/herança de um subagente. Todos os campos
/// textuais são identificadores estruturais bounded, não texto livre.
/// </summary>
/// <param name="Kind">Nome estrutural do perfil.</param>
/// <param name="ContextInheritance">Modo de herança de contexto.</param>
/// <param name="FiltersInheritedToolOutput">Se transcript herdado filtra tool output.</param>
/// <param name="StableScopedMemory">Se identidade/memória estável existe no escopo do pai/team.</param>
/// <param name="BackgroundPermissionConstraints">Se constraints de background se aplicam.</param>
/// <param name="CanSpawnSameKind">Se o perfil permite recursão do mesmo tipo dentro da política.</param>
/// <param name="ExplicitTeamSharedState">Se o perfil representa overlay explícito de estado compartilhado.</param>
/// <param name="ToolPermissionEnvelope">Envelope de herança de tools/permissões.</param>
/// <param name="WorkspaceIsolation">Modo de isolamento de workspace/worktree.</param>
/// <param name="RuntimeIsolation">Postura de runtime/execução.</param>
/// <param name="SecretIsolation">Postura de herança de ambiente/secrets.</param>
/// <param name="CostInheritance">Postura de herança de teto/custo.</param>
/// <param name="ModelEffortInheritance">Postura de herança de modelo/esforço.</param>
/// <param name="MaxDepth">Teto de profundidade da política.</param>
/// <param name="ParallelSafe">Se dispatches independentes podem executar em paralelo.</param>
public sealed record SubagentIsolationProfile(
    string Kind,
    string ContextInheritance,
    bool FiltersInheritedToolOutput,
    bool StableScopedMemory,
    bool BackgroundPermissionConstraints,
    bool CanSpawnSameKind,
    bool ExplicitTeamSharedState,
    string ToolPermissionEnvelope,
    string WorkspaceIsolation,
    string RuntimeIsolation,
    string SecretIsolation,
    string CostInheritance,
    string ModelEffortInheritance,
    int MaxDepth,
    bool ParallelSafe);
