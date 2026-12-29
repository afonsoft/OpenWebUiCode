using System.Text.Json;

using OpenWebUI.Infrastructure.ChatTools;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261226-subagent-isolation-matrix RF-001/RF-004: pin da matriz
/// formal de isolamento/herança de subagents.
/// </summary>
[TestFixture]
public class SubagentIsolationMatrixTests
{
    /// <summary>Covers RF-001: a matriz cobre os três tipos públicos de
    /// spawn e os três perfis/aspectos formais sem compartilhamento oculto
    /// de transcript.</summary>
    [Test]
    public void Matriz_CobreSeisPerfisComSemanticaDeterministica()
    {
        Assert.That(SubagentIsolationMatrix.Profiles.Keys, Is.EquivalentTo(
            ["fresh", "fork", "fork-background", "persistent", "external", "team"]));

        var fresh = SubagentIsolationMatrix.Get("fresh");
        var fork = SubagentIsolationMatrix.Get("fork");
        var forkBackground = SubagentIsolationMatrix.Get("fork-background");
        var persistent = SubagentIsolationMatrix.Get("persistent");
        var external = SubagentIsolationMatrix.Get("external");
        var team = SubagentIsolationMatrix.Get("team");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fresh.ContextInheritance, Is.EqualTo("explicit-only"));
            Assert.That(fresh.FiltersInheritedToolOutput, Is.False);
            Assert.That(fresh.CanSpawnSameKind, Is.True);

            Assert.That(fork.ContextInheritance, Is.EqualTo("filtered-parent-transcript"));
            Assert.That(fork.FiltersInheritedToolOutput, Is.True);
            Assert.That(fork.CanSpawnSameKind, Is.False);
            Assert.That(forkBackground.ContextInheritance,
                Is.EqualTo("filtered-parent-transcript"));
            Assert.That(forkBackground.BackgroundPermissionConstraints, Is.True);
            Assert.That(forkBackground.CanSpawnSameKind, Is.False);

            Assert.That(persistent.ContextInheritance, Is.EqualTo("scoped-stable-memory"));
            Assert.That(persistent.StableScopedMemory, Is.True);
            Assert.That(persistent.RuntimeIsolation,
                Is.EqualTo("resumable-child-run-same-server"));

            Assert.That(external.ContextInheritance,
                Is.EqualTo("explicit-serialized-only"));
            Assert.That(external.ToolPermissionEnvelope,
                Is.EqualTo("delegate-exec-gate-no-child-tool-inheritance"));
            Assert.That(external.WorkspaceIsolation,
                Is.EqualTo("selected-workdir-cwd-no-os-sandbox"));
            Assert.That(external.SecretIsolation,
                Is.EqualTo("host-process-environment-only"));
            Assert.That(external.MaxDepth, Is.Zero);

            Assert.That(team.ContextInheritance, Is.EqualTo("explicit-shared-state"));
            Assert.That(team.ExplicitTeamSharedState, Is.True);
        }
    }

    /// <summary>Covers RF-001/RF-004: todos os perfis declaram envelope de
    /// tools, workspace, runtime, secrets, custo, modelo/esforço, depth e
    /// paralelismo sem texto livre de prompt/transcript.</summary>
    [Test]
    public void Matriz_TodosPerfisDeclaramBoundaryOperacional()
    {
        foreach (var (kind, profile) in SubagentIsolationMatrix.Profiles)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(profile.Kind, Is.EqualTo(kind));
                Assert.That(profile.ToolPermissionEnvelope, Is.Not.Empty);
                Assert.That(profile.WorkspaceIsolation, Is.Not.Empty);
                Assert.That(profile.RuntimeIsolation, Is.Not.Empty);
                Assert.That(profile.SecretIsolation, Is.Not.Empty);
                Assert.That(profile.CostInheritance, Is.Not.Empty);
                Assert.That(profile.ModelEffortInheritance, Is.Not.Empty);
                Assert.That(profile.MaxDepth, Is.InRange(0, 3));
            }
        }
    }

    /// <summary>Covers RF-002: apenas fresh/fork/fork-background são tipos
    /// públicos do schema de delegate_task; persistent/external/team são
    /// perfis derivados/aspectos, não valores aceitos em subagent_type.</summary>
    [Test]
    public void TiposPublicos_ApenasFreshForkEForkBackground()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SubagentIsolationMatrix.IsPublicSpawnType("fresh"), Is.True);
            Assert.That(SubagentIsolationMatrix.IsPublicSpawnType("fork"), Is.True);
            Assert.That(SubagentIsolationMatrix.IsPublicSpawnType("fork-background"), Is.True);
            Assert.That(SubagentIsolationMatrix.IsPublicSpawnType("persistent"), Is.False);
            Assert.That(SubagentIsolationMatrix.IsPublicSpawnType("external"), Is.False);
            Assert.That(SubagentIsolationMatrix.IsPublicSpawnType("team"), Is.False);
            Assert.That(SubagentIsolationMatrix.IsPublicSpawnType("weird"), Is.False);
        }
    }

    /// <summary>Covers RF-003 edge case: merge de metadata estrutural
    /// preserva chaves existentes e metadata malformada não bloqueia o
    /// dispatch — o objeto novo continua bounded.</summary>
    [Test]
    public void MetadataMerge_PreservaChavesEToleraJsonMalformado()
    {
        var fresh = SubagentIsolationMatrix.Get("fresh");
        var merged = SubagentIsolationMatrix.MergeMetadataJson(
            """{"existing":true}""", fresh, teamOverlay: false);
        bool existing;
        int depthCeiling;
        using (var doc = JsonDocument.Parse(merged))
        {
            existing = doc.RootElement.GetProperty("existing").GetBoolean();
            depthCeiling = doc.RootElement.GetProperty("subagentIsolation")
                .GetProperty("depthCeiling").GetInt32();
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(existing, Is.True);
            Assert.That(depthCeiling, Is.EqualTo(3));
        }

        var malformed = SubagentIsolationMatrix.MergeMetadataJson(
            "{not-json", fresh, teamOverlay: true);
        string? kind;
        string? teamSharedState;
        bool preservedExisting;
        using (var malformedDoc = JsonDocument.Parse(malformed))
        {
            var iso = malformedDoc.RootElement.GetProperty("subagentIsolation");
            kind = iso.GetProperty("kind").GetString();
            teamSharedState = iso.GetProperty("teamSharedState").GetString();
            preservedExisting = malformedDoc.RootElement.TryGetProperty("existing", out _);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(kind, Is.EqualTo("fresh"));
            Assert.That(teamSharedState, Is.EqualTo("explicit-task-inbox-roster"));
            Assert.That(preservedExisting, Is.False);
        }
    }

    /// <summary>Covers RF-003: a projeção gravada na run é bounded e usa
    /// somente identificadores estruturais previsíveis — nenhum campo livre
    /// de prompt, transcript, comando, URL, output ou args.</summary>
    [Test]
    public void Metadata_EstruturalBoundedSemTextoLivre()
    {
        var json = SubagentIsolationMatrix.MergeMetadataJson(
            null, SubagentIsolationMatrix.Get("fork-background"), teamOverlay: true);
        using var doc = JsonDocument.Parse(json);
        var iso = doc.RootElement.GetProperty("subagentIsolation");
        var expectedKeys = new[]
        {
            "kind", "contextInheritance", "filtersInheritedToolOutput",
            "stableScopedMemory", "backgroundPermissionConstraints",
            "canSpawnSameKind", "teamSharedState", "toolPermissionEnvelope",
            "workspaceIsolation", "runtimeIsolation", "secretIsolation",
            "costInheritance", "modelEffortInheritance", "depthCeiling",
            "parallelSafe",
        };
        Assert.That(iso.EnumerateObject().Select(p => p.Name),
            Is.EquivalentTo(expectedKeys));
        foreach (var property in iso.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String)
            {
                var value = property.Value.GetString()!;
                Assert.That(value, Has.Length.LessThanOrEqualTo(80));
                Assert.That(value, Does.Match("^[a-z0-9-]+$"));
            }
        }
    }

    /// <summary>Covers RF-001: todos os campos dos perfis são exatos e
    /// test-pinned — uma mudança de política exige atualização consciente da
    /// matriz e deste contrato.</summary>
    [Test]
    public void Matriz_PerfisExatosSaoPinados()
    {
        var expected = new Dictionary<string, SubagentIsolationProfile>
        {
            ["fresh"] = new(
                "fresh", "explicit-only", false, false, false, true, false,
                "parent-intersection-agent-allowlist",
                "shared-parent-or-explicit-repo", "child-run-same-server",
                "same-owner-agent-env-scope", "inherited-ceiling-narrows-only",
                "direct-override-agent-or-parent", 3, true),
            ["fork"] = new(
                "fork", "filtered-parent-transcript", true, false, false,
                false, false, "parent-intersection-agent-allowlist",
                "shared-parent-or-explicit-repo", "child-run-same-server",
                "same-owner-agent-env-scope", "inherited-ceiling-narrows-only",
                "direct-override-agent-or-parent", 3, true),
            ["fork-background"] = new(
                "fork-background", "filtered-parent-transcript", true, false,
                true, false, false, "parent-intersection-agent-allowlist",
                "shared-parent-or-explicit-repo", "child-run-same-server",
                "same-owner-agent-env-scope", "inherited-ceiling-narrows-only",
                "direct-override-agent-or-parent", 3, true),
            ["persistent"] = new(
                "persistent", "scoped-stable-memory", false, true, false,
                true, false, "parent-intersection-agent-allowlist",
                "shared-parent-or-explicit-repo",
                "resumable-child-run-same-server",
                "same-owner-agent-env-scope", "inherited-ceiling-narrows-only",
                "direct-override-agent-or-parent", 3, true),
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
                "same-owner-agent-env-scope", "underlying-spawn-cost-policy",
                "underlying-spawn-model-policy", 3, true),
        };

        foreach (var (kind, profile) in expected)
        {
            Assert.That(SubagentIsolationMatrix.Get(kind), Is.EqualTo(profile),
                $"perfil {kind}");
        }
    }

    /// <summary>Covers RF-001 edge case: lookup desconhecido falha de forma
    /// explícita em vez de inventar uma política permissiva.</summary>
    [Test]
    public void Lookup_PerfilDesconhecido_FalhaExplicito()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => SubagentIsolationMatrix.Get("unknown"));
    }

}
