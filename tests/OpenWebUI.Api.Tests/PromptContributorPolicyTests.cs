using OpenWebUI.Api.Completions.Contributors;
using OpenWebUI.Infrastructure.SystemPrompt;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261225-prompt-budgeter-shadow RF-001: política estrutural dos
/// contributors, sem copiar conteúdo para metadata.
/// </summary>
[TestFixture]
public class PromptContributorPolicyTests
{
    private sealed class StubContributor : ISystemPromptContributor
    {
        public int Order => 0;
        public Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    // Covers RF-001/AC-06: defaults explícitos e seguros para contributors sem override.
    [Test]
    public void Defaults_ContributorSemOverride_SaoSeguros()
    {
        ISystemPromptContributor contributor = new StubContributor();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(contributor.ContributorId, Is.EqualTo(nameof(StubContributor)));
            Assert.That(contributor.Priority, Is.EqualTo(PromptPriority.OptionalHeuristics));
            Assert.That(contributor.Trust, Is.EqualTo(PromptTrustLevel.System));
            Assert.That(contributor.MinChars, Is.Zero);
            Assert.That(contributor.MaxChars, Is.EqualTo(int.MaxValue));
            Assert.That(contributor.Eviction, Is.EqualTo(PromptEvictionPolicy.OmitWholeSection));
            Assert.That(contributor.Mandatory, Is.False);
        }
    }


    // Covers RF-001/AC-06: nenhum contributor de produção fica dependente
    // de id implícito por nome de tipo; ids estáveis são explícitos.
    [Test]
    public void Mappings_ContributorsDeProducao_TemIdsExplicitos()
    {
        var contributorTypes = typeof(BaseAgentContributor).Assembly.GetTypes()
            .Where(t => t is { IsInterface: false, IsAbstract: false }
                && typeof(ISystemPromptContributor).IsAssignableFrom(t)
                && t.Namespace == "OpenWebUI.Api.Completions.Contributors")
            .ToList();
        var missing = contributorTypes
            .Where(t => t.GetProperty(nameof(ISystemPromptContributor.ContributorId))
                ?.DeclaringType != t)
            .Select(t => t.Name)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.That(missing, Is.Empty);
    }


    // Covers RF-001: os níveis do blueprint mantêm os ordinais explícitos.
    [Test]
    public void Contract_NiveisBlueprint_MantemOrdinais()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int)PromptTrustLevel.Admin, Is.EqualTo(10));
            Assert.That((int)PromptPriority.WorkspaceInstruction, Is.EqualTo(30));
        }
    }

    // Covers RF-001/AC-06: metadata estrutural é acessível em todos os
    // contributors de produção sem executar a contribuição de conteúdo.
    [Test]
    public void Mappings_ContributorsDeProducao_TemMetadataEstruturalAcessivel()
    {
        var contributorTypes = typeof(BaseAgentContributor).Assembly.GetTypes()
            .Where(t => t is { IsInterface: false, IsAbstract: false }
                && typeof(ISystemPromptContributor).IsAssignableFrom(t)
                && t.Namespace == "OpenWebUI.Api.Completions.Contributors")
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();

        using (Assert.EnterMultipleScope())
        {
            foreach (var type in contributorTypes)
            {
                ISystemPromptContributor contributor = InstantiateMetadataOnly(type);
                _ = contributor.Priority;
                _ = contributor.Trust;
                _ = contributor.CacheTier;
                _ = contributor.Eviction;
                _ = contributor.Mandatory;
                Assert.That(contributor.ContributorId, Is.Not.Null.And.Not.Empty, type.Name);
                Assert.That(contributor.MinChars, Is.LessThanOrEqualTo(contributor.MaxChars),
                    type.Name);
            }
        }
    }

    private static ISystemPromptContributor InstantiateMetadataOnly(Type type)
    {
        var constructor = type.GetConstructors()
            .OrderByDescending(c => c.GetParameters().Length)
            .First();
        var args = constructor.GetParameters()
            .Select(p => p.HasDefaultValue
                ? p.DefaultValue
                : p.ParameterType.IsValueType
                    ? Activator.CreateInstance(p.ParameterType)
                    : null)
            .ToArray();
        return (ISystemPromptContributor)constructor.Invoke(args);
    }

    // Covers RF-001/AC-06: prompt base é invariante obrigatória.
    [Test]
    public void BaseAgent_Metadata_EhSafetyInvariantObrigatoria()
    {
        ISystemPromptContributor contributor = new BaseAgentContributor();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(contributor.ContributorId, Is.EqualTo("base-agent"));
            Assert.That(contributor.Priority, Is.EqualTo(PromptPriority.SafetyInvariant));
            Assert.That(contributor.Trust, Is.EqualTo(PromptTrustLevel.System));
            Assert.That(contributor.Eviction, Is.EqualTo(PromptEvictionPolicy.NeverEvict));
            Assert.That(contributor.Mandatory, Is.True);
        }
    }


    // Covers RF-001/AC-06: instincts são contexto não revisado e degradável.
    [Test]
    public void Instincts_Metadata_EhMemoriaNaoConfiavelDegradavel()
    {
        ISystemPromptContributor contributor = new InstinctContributor(null!, null!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(contributor.ContributorId, Is.EqualTo("learned-instincts"));
            Assert.That(contributor.Priority, Is.EqualTo(PromptPriority.MemoryAndSkills));
            Assert.That(contributor.Trust, Is.EqualTo(PromptTrustLevel.WorkspaceUntrusted));
            Assert.That(contributor.Eviction,
                Is.EqualTo(PromptEvictionPolicy.DegradeToCatalogOnly));
            Assert.That(contributor.MaxChars, Is.EqualTo(InstinctContributor.MaxBlockChars));
        }
    }

    // Covers RF-001/AC-06: contrato de modo é invariante obrigatória por permissões.
    [Test]
    public void AgentMode_Metadata_EhContratoAtivoObrigatorio()
    {
        ISystemPromptContributor contributor = new AgentModeContributor();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(contributor.ContributorId, Is.EqualTo("agent-mode"));
            Assert.That(contributor.Priority, Is.EqualTo(PromptPriority.ActiveTaskContract));
            Assert.That(contributor.Trust, Is.EqualTo(PromptTrustLevel.System));
            Assert.That(contributor.Eviction, Is.EqualTo(PromptEvictionPolicy.NeverEvict));
            Assert.That(contributor.Mandatory, Is.True);
        }
    }
}
