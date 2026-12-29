using Microsoft.Extensions.Configuration;
using OpenWebUI.Api.Completions;
using OpenWebUI.Api.Completions.Contributors;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.SystemPrompt;

namespace OpenWebUI.Api.Tests;

/// <summary>Testes da resolução/composição de prompt variants.</summary>
[TestFixture]
public sealed class ModelPromptVariantTests
{
    private static IConfiguration Cfg(params KeyValuePair<string, string?>[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static IConfiguration Enabled(params KeyValuePair<string, string?>[] extra) =>
        Cfg([new KeyValuePair<string, string?>(ModelPromptProfiles.EnabledKey, "true"), .. extra]);

    private static PromptContext Ctx(string model) => new()
    {
        Request = new ChatCompletionRequest(
            model, [new ChatCompletionMessage("user", "oi")], Stream: true),
        User = new User { Id = "u1", Name = "U", Email = "u@c.local" },
        LastUserText = "oi",
        Model = model,
        Ct = CancellationToken.None,
    };

    // Covers RF-009/AC: desligado preserva comportamento anterior.
    [Test]
    public void Resolve_FlagDesligada_RetornaNull()
    {
        var profile = ModelPromptProfiles.Resolve("openai", "gpt-5", Cfg());
        Assert.That(profile, Is.Null);
    }

    private static readonly string[] expected = new[] { "model-strong-tools.md" };

    // Covers RF-007: heurística strong tool-use para modelos capazes.
    [Test]
    public void Resolve_ModeloStrong_RetornaStrongTools()
    {
        var profile = ModelPromptProfiles.Resolve("openai", "gpt-5", Enabled());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(profile!.Id, Is.EqualTo("strong-tools"));
            Assert.That(profile.Modules, Is.EqualTo(expected));
        }
    }

    // Covers RF-001/AC: override explícito vence heurística.
    [Test]
    public void Resolve_OverrideExplicito_TemPrecedencia()
    {
        var profile = ModelPromptProfiles.Resolve(
            "openai", "gpt-5", Enabled(new KeyValuePair<string, string?>(ModelPromptProfiles.ExplicitKey, "conservative")));
        Assert.That(profile!.Id, Is.EqualTo("conservative"));
    }

    // Covers RF-001/AC: fallback conservador sem match específico.
    [Test]
    public void Resolve_SemMatch_UsaFallbackConservador()
    {
        var profile = ModelPromptProfiles.Resolve("local", "modelo-x", Enabled());
        Assert.That(profile!.Id, Is.EqualTo("conservative"));
    }

    // Covers RF-006: disable por provider.
    [Test]
    public void Resolve_ProviderDesativado_RetornaNull()
    {
        var profile = ModelPromptProfiles.Resolve(
            "openai", "gpt-5", Enabled(new KeyValuePair<string, string?>(ModelPromptProfiles.DisabledProvidersKey, "openai;azure")));
        Assert.That(profile, Is.Null);
    }

    // Covers RF-002/004/008: contribuidor é estático, compõe uma vez e não duplica safety core.
    [Test]
    public async Task Contributor_CompoeBlocoStaticSemDuplicarSafety()
    {
        var ctx = Ctx("anthropic/claude-sonnet-4");
        var contributor = new ModelPromptVariantContributor(Enabled());
        var sections = await contributor.ContributeAsync(ctx);
        var text = string.Join("\n", sections);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(((ISystemPromptContributor)contributor).CacheTier, Is.EqualTo(PromptCacheTier.Static));
            Assert.That(ctx.PromptProfileId, Is.EqualTo("strong-tools"));
            Assert.That(sections, Has.Count.EqualTo(1));
            Assert.That(text, Does.Contain("parallel"));
            Assert.That(text, Does.Not.Contain("<untrusted_input>"));
            Assert.That(text, Does.Contain("Do not weaken"));
        }
    }

    // Covers AC: variants desativadas não emitem seção nem metadata de perfil.
    [Test]
    public async Task Contributor_Desativado_NaoEmiteNada()
    {
        var ctx = Ctx("gpt-5");
        var sections = await new ModelPromptVariantContributor(Cfg()).ContributeAsync(ctx);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sections, Is.Empty);
            Assert.That(ctx.PromptProfileId, Is.Null);
        }
    }
}
