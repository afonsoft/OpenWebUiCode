using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261225-provider-cache-profiles RF-001/RF-002/RF-003: resolver
/// local de perfis de execução e decisão explícita de prompt-cache.
/// </summary>
[TestFixture]
public sealed class ModelExecutionProfileResolverTests
{
    private static readonly JsonSerializerOptions CachedJsonSerializerOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    private string _dbPath = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"owui-exec-profile-{Guid.NewGuid():N}.db");
    }

    [TearDown]
    public void TearDown()
    {
        if (File.Exists(_dbPath))
        {
            File.Delete(_dbPath);
        }
    }

    private async Task<(ModelExecutionProfileResolver Resolver, ConfigService Config)> NewResolverAsync()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);
        await db.Database.EnsureCreatedAsync();
        var config = new ConfigService(db, TestCache.Create());
        return (new ModelExecutionProfileResolver(config), config);
    }

    private static JsonElement Entry(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    // Covers RF-001/AC-11: campos ausentes permanecem conservadores; limites
    // desconhecidos ficam null em vez de zero fabricado.
    [Test]
    public async Task Resolve_SemCamadas_RetornaConservadorDesconhecido()
    {
        var (resolver, _) = await NewResolverAsync();

        var profile = await resolver.ResolveAsync(
            "custom", "modelo-desconhecido", reported: null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(profile.ConnectionId, Is.EqualTo("custom"));
            Assert.That(profile.ModelId, Is.EqualTo("modelo-desconhecido"));
            Assert.That(profile.ProtocolFamily, Is.EqualTo("custom"));
            Assert.That(profile.CapabilitySource, Is.EqualTo("unknown"));
            Assert.That(profile.PromptCache, Is.EqualTo(PromptCacheMode.Unknown));
            Assert.That(profile.StructuredOutput, Is.EqualTo(StructuredOutputMode.Unsupported));
            Assert.That(profile.ContextWindowTokens, Is.Null);
            Assert.That(profile.MaxOutputTokens, Is.Null);
            Assert.That(profile.SupportsTools, Is.False);
            Assert.That(profile.SupportsStreaming, Is.False);
            Assert.That(profile.SupportsAudioInput, Is.False);
            Assert.That(profile.SupportsAudioOutput, Is.False);
            Assert.That(profile.SupportsDocuments, Is.False);
            Assert.That(profile.SupportsProviderNativeCompaction, Is.False);
            Assert.That(profile.ReasoningEfforts, Is.Empty);
        }
    }

    // Covers RF-002/AC-08: override parcial só altera cache e preserva
    // capacidades curadas de camada inferior.
    [Test]
    public async Task Resolve_OverrideParcial_PreservaCatalogoInferior()
    {
        var (resolver, config) = await NewResolverAsync();
        await config.SetAsync(ModelExecutionProfileResolver.OverrideKey,
            new Dictionary<string, JsonElement>
            {
                ["anthropic:claude-sonnet-4*"] = Entry(
                    """{"promptCacheMode":"provider-managed"}"""),
            });

        var profile = await resolver.ResolveAsync(
            "anthropic", "claude-sonnet-4-5", reported: null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(profile.PromptCache, Is.EqualTo(PromptCacheMode.ProviderManaged));
            Assert.That(profile.CapabilitySource, Is.EqualTo("override"));
            Assert.That(profile.SupportsTools, Is.True);
            Assert.That(profile.SupportsVision, Is.True);
        }
    }

    // Covers RF-002: capacidades reportadas pelo provider têm precedência
    // sobre o catálogo curado para os booleanos derivados de capability.
    [Test]
    public async Task Resolve_ReportadoPeloProvider_VenceCatalogoParaCapabilities()
    {
        var (resolver, _) = await NewResolverAsync();

        var profile = await resolver.ResolveAsync(
            "anthropic", "claude-sonnet-4-5", reported: ["tools"], CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(profile.CapabilitySource, Is.EqualTo("reported"));
            Assert.That(profile.SupportsTools, Is.True);
            Assert.That(profile.SupportsVision, Is.False);
        }
    }


    // Covers SPEC-20261225-reasoning-baseline RF-002: quando o provider
    // reporta uma lista de capabilities sem `thinking`, essa camada mais alta
    // também limpa o reasoning inferido pelo catálogo — ausência reportada
    // não pode virar suporte fabricado.
    [Test]
    public async Task Resolve_ReportadoSemThinking_LimpaReasoningDoCatalogo()
    {
        var (resolver, _) = await NewResolverAsync();

        var profile = await resolver.ResolveAsync(
            "anthropic", "claude-sonnet-4-5", reported: ["tools"], CancellationToken.None);

        Assert.That(profile.ReasoningEfforts, Is.Empty);
    }

    // Covers RF-002/AC-07: enum inválido do override não vira verdade
    // autoritativa; sem camada inferior de cache o modo permanece unknown.
    [Test]
    public async Task Resolve_EnumInvalido_NaoSobrescreveCamadaInferior()
    {
        var (resolver, config) = await NewResolverAsync();
        await config.SetAsync(ModelExecutionProfileResolver.OverrideKey,
            new Dictionary<string, JsonElement>
            {
                ["anthropic:claude-sonnet-4*"] = Entry(
                    """{"promptCacheMode":"quero-cache"}"""),
            });

        var profile = await resolver.ResolveAsync(
            "anthropic", "claude-sonnet-4-5", reported: null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(profile.PromptCache, Is.EqualTo(PromptCacheMode.Unknown));
            Assert.That(profile.CapabilitySource, Is.EqualTo("catalog"));
        }
    }

    // Covers RF-002: regra específica vence glob menos específico.
    [Test]
    public async Task Resolve_OverrideMaisEspecifico_VenceGlobGenerico()
    {
        var (resolver, config) = await NewResolverAsync();
        await config.SetAsync(ModelExecutionProfileResolver.OverrideKey,
            new Dictionary<string, JsonElement>
            {
                ["anthropic:*"] = Entry("""{"promptCacheMode":"provider-managed"}"""),
                ["anthropic:claude-sonnet-4*"] = Entry("""{"promptCacheMode":"client-controlled"}"""),
            });

        var profile = await resolver.ResolveAsync(
            "anthropic", "claude-sonnet-4-5", reported: null, CancellationToken.None);

        Assert.That(profile.PromptCache, Is.EqualTo(PromptCacheMode.ClientControlled));
    }

    // Covers RF-002: bare model com ':' no próprio id continua casando o id
    // completo quando o prefixo não é o provider resolvido.
    [Test]
    public async Task Resolve_BareModeloComDoisPontos_CasaModeloCompleto()
    {
        var (resolver, config) = await NewResolverAsync();
        await config.SetAsync(ModelExecutionProfileResolver.OverrideKey,
            new Dictionary<string, JsonElement>
            {
                ["llama3.1:8b"] = Entry("""{"promptCacheMode":"client-controlled"}"""),
            });

        var profile = await resolver.ResolveAsync(
            "ollama", "llama3.1:8b", reported: null, CancellationToken.None);

        Assert.That(profile.PromptCache, Is.EqualTo(PromptCacheMode.ClientControlled));
    }

    // Covers RF-003: a decisão pura de cache é explícita e o fallback por
    // URL só existe quando o modo é desconhecido.
    [TestCase(PromptCacheMode.ClientControlled, true, true)]
    [TestCase(PromptCacheMode.ClientControlled, false, true)]
    [TestCase(PromptCacheMode.ProviderManaged, true, false)]
    [TestCase(PromptCacheMode.ProviderManaged, false, false)]
    [TestCase(PromptCacheMode.Disabled, true, false)]
    [TestCase(PromptCacheMode.Disabled, false, false)]
    [TestCase(PromptCacheMode.Unknown, true, false)]
    [TestCase(PromptCacheMode.Unknown, false, true)]
    public void CacheDecision_ModoExplicitoOuFallbackLegacy(
        PromptCacheMode mode, bool legacyGatewayManaged, bool expected)
    {
        var profile = Profile(mode);

        Assert.That(
            ModelExecutionProfileResolver.AllowsLocalCache(profile, legacyGatewayManaged),
            Is.EqualTo(expected));
    }


    // Covers SPEC-20261225-reasoning-baseline RF-002/AC-10: capability
    // `thinking` sem níveis explícitos implica só baseline conservador low,
    // nunca xhigh/max fabricados.
    [Test]
    public async Task Resolve_ReportedThinking_ImplicaApenasLowConservador()
    {
        var (resolver, _) = await NewResolverAsync();

        var profile = await resolver.ResolveAsync(
            "custom", "modelo-thinking", reported: ["thinking"], CancellationToken.None);

        Assert.That(profile.ReasoningEfforts, Is.EquivalentTo([ReasoningEffort.Low]));
    }

    // Covers SPEC-20261225-reasoning-baseline RF-002: famílias thinking
    // curadas trazem níveis conservadores explícitos do catálogo.
    [Test]
    public async Task Resolve_CatalogoThinkingCarregaNiveisConservadores()
    {
        var (resolver, _) = await NewResolverAsync();

        var openAi = await resolver.ResolveAsync(
            "openai", "gpt-5-mini", reported: null, CancellationToken.None);
        var anthropic = await resolver.ResolveAsync(
            "anthropic", "claude-sonnet-4-5", reported: null, CancellationToken.None);
        var gemini = await resolver.ResolveAsync(
            "google", "gemini-2.5-flash", reported: null, CancellationToken.None);
        var ollama = await resolver.ResolveAsync(
            "ollama", "qwen3:8b", reported: null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(openAi.ReasoningEfforts, Is.EquivalentTo(
                [ReasoningEffort.Low, ReasoningEffort.Medium, ReasoningEffort.High]));
            Assert.That(anthropic.ReasoningEfforts, Is.EquivalentTo(
                [ReasoningEffort.Low, ReasoningEffort.Medium, ReasoningEffort.High]));
            Assert.That(gemini.ReasoningEfforts, Is.EquivalentTo(
                [ReasoningEffort.Low, ReasoningEffort.Medium, ReasoningEffort.High]));
            Assert.That(ollama.ReasoningEfforts, Is.EquivalentTo([ReasoningEffort.Low]));
        }
    }

    // Covers SPEC-20261225-reasoning-baseline RF-002: override explícito de
    // reasoning continua vencendo a inferência conservadora de `thinking`.
    [Test]
    public async Task Resolve_OverrideReasoning_VenceThinkingInferido()
    {
        var (resolver, config) = await NewResolverAsync();
        await config.SetAsync(ModelExecutionProfileResolver.OverrideKey,
            new Dictionary<string, JsonElement>
            {
                ["openai:gpt-5-mini"] = Entry("""{"reasoningEfforts":["low","medium","high","xhigh"]}"""),
            });

        var profile = await resolver.ResolveAsync(
            "openai", "gpt-5-mini", reported: null, CancellationToken.None);

        Assert.That(profile.ReasoningEfforts, Is.EquivalentTo(
            [ReasoningEffort.Low, ReasoningEffort.Medium, ReasoningEffort.High, ReasoningEffort.XHigh]));
    }

    // Covers RF-002: reasoning/structured parseados no override usam a forma
    // serializada kebab-case e permanecem apenas metadata nesta fatia.
    [Test]
    public async Task Resolve_OverrideNormalizado_CarregaReasoningEStructured()
    {
        var (resolver, config) = await NewResolverAsync();
        await config.SetAsync(ModelExecutionProfileResolver.OverrideKey,
            new Dictionary<string, JsonElement>
            {
                ["modelo-x"] = Entry("""
                    {"reasoningEfforts":["none","low","high","xhigh","max"],
                     "structuredOutput":"local-validation-only",
                     "supportsStreaming":true,
                     "supportsParallelToolCalls":true}
                    """),
            });

        var profile = await resolver.ResolveAsync(
            "openai", "modelo-x", reported: null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(profile.ReasoningEfforts, Is.EquivalentTo(
            [
                ReasoningEffort.None, ReasoningEffort.Low, ReasoningEffort.High,
                ReasoningEffort.XHigh, ReasoningEffort.Max,
            ]));
            Assert.That(profile.StructuredOutput,
                Is.EqualTo(StructuredOutputMode.LocalValidationOnly));
            Assert.That(profile.SupportsStreaming, Is.True);
            Assert.That(profile.SupportsParallelToolCalls, Is.True);
        }
    }

    // Covers SPEC-20261225-structured-output-negotiation RF-003: catálogo
    // conservador distingue schema nativo, JSON object fraco e ausência
    // desconhecida (sem inventar suporte em o1-preview).
    [Test]
    public async Task Resolve_CatalogoStructuredOutput_CarregaModosConservadores()
    {
        var (resolver, _) = await NewResolverAsync();

        var gpt5 = await resolver.ResolveAsync(
            "openai", "gpt-5-mini", reported: null, CancellationToken.None);
        var turbo = await resolver.ResolveAsync(
            "openai", "gpt-4-turbo", reported: null, CancellationToken.None);
        var legado = await resolver.ResolveAsync(
            "openai", "gpt-3.5-turbo", reported: null, CancellationToken.None);
        var preview = await resolver.ResolveAsync(
            "openai", "o1-preview", reported: null, CancellationToken.None);
        var anthropic = await resolver.ResolveAsync(
            "anthropic", "claude-sonnet-4-5", reported: null, CancellationToken.None);
        var gemini = await resolver.ResolveAsync(
            "google", "gemini-2.5-flash", reported: null, CancellationToken.None);
        var ollama = await resolver.ResolveAsync(
            "ollama", "qwen3:8b", reported: null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(gpt5.StructuredOutput,
                Is.EqualTo(StructuredOutputMode.ProviderNativeJsonSchema));
            Assert.That(turbo.StructuredOutput,
                Is.EqualTo(StructuredOutputMode.ProviderNativeJsonObject));
            Assert.That(legado.StructuredOutput,
                Is.EqualTo(StructuredOutputMode.ProviderNativeJsonObject));
            Assert.That(preview.StructuredOutput,
                Is.EqualTo(StructuredOutputMode.Unsupported));
            Assert.That(anthropic.StructuredOutput,
                Is.EqualTo(StructuredOutputMode.ProviderNativeJsonSchema));
            Assert.That(gemini.StructuredOutput,
                Is.EqualTo(StructuredOutputMode.ProviderNativeJsonSchema));
            Assert.That(ollama.StructuredOutput,
                Is.EqualTo(StructuredOutputMode.ProviderNativeJsonSchema));
        }
    }

    // Covers RF-001: contrato serializado usa strings kebab-case estáveis,
    // não ordinais nem nomes PascalCase do CLR.
    [Test]
    public void Serialize_ContratoUsaKebabCase()
    {
        var profile = Profile(PromptCacheMode.ClientControlled) with
        {
            StructuredOutput = StructuredOutputMode.ProviderNativeJsonSchema,
            ReasoningEfforts = new HashSet<ReasoningEffort> { ReasoningEffort.XHigh },
        };

        var json = JsonSerializer.Serialize(profile,
            CachedJsonSerializerOptions);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(json, Does.Contain("\"promptCache\":\"client-controlled\""));
            Assert.That(json, Does.Contain("\"structuredOutput\":\"provider-native-json-schema\""));
            Assert.That(json, Does.Contain("\"xhigh\""));
            Assert.That(json, Does.Not.Contain("ClientControlled"));
            Assert.That(json, Does.Not.Contain("structuredOutputSource"));
        }
    }

    // Covers RF-002: bare model exato é mais específico que glob de provider.
    [Test]
    public async Task Resolve_BareModeloExato_VenceGlobDeProvider()
    {
        var (resolver, config) = await NewResolverAsync();
        await config.SetAsync(ModelExecutionProfileResolver.OverrideKey,
            new Dictionary<string, JsonElement>
            {
                ["anthropic:*"] = Entry("""{"promptCacheMode":"provider-managed"}"""),
                ["claude-sonnet-4-5"] = Entry("""{"promptCacheMode":"client-controlled"}"""),
            });

        var profile = await resolver.ResolveAsync(
            "anthropic", "claude-sonnet-4-5", reported: null, CancellationToken.None);

        Assert.That(profile.PromptCache, Is.EqualTo(PromptCacheMode.ClientControlled));
    }

    private static ModelExecutionProfile Profile(PromptCacheMode mode) =>
        new(
            ConnectionId: "test",
            ModelId: "modelo",
            ProtocolFamily: "anthropic",
            ContextWindowTokens: null,
            MaxOutputTokens: null,
            SupportsTools: false,
            SupportsParallelToolCalls: false,
            SupportsStreaming: false,
            SupportsVision: false,
            SupportsAudioInput: false,
            SupportsAudioOutput: false,
            SupportsDocuments: false,
            ReasoningEfforts: new HashSet<ReasoningEffort>(),
            StructuredOutput: StructuredOutputMode.Unsupported,
            PromptCache: mode,
            SupportsProviderNativeCompaction: false,
            CapabilitySource: "test");
}
