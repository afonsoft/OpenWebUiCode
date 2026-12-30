using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Api.Completions;
using OpenWebUI.Api.Completions.Contributors;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;
using OpenWebUI.Infrastructure.SystemPrompt;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261103-agent-prompt-cache: split estático/dinâmico do system
/// prompt (RF-001), cache_control no bloco estático (RF-002), prefixo
/// determinístico (RF-003) e flag <c>prompt_cache:enabled</c> (RF-005).
/// </summary>
[TestFixture]
public class AgentPromptCacheTests
{
    private string _dbPath = null!;
    private AppDbContext _db = null!;
    private ConfigService _config = null!;

    [SetUp]
    public void SetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"owui-apc-{Guid.NewGuid():N}.db");
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);
        _db.Database.EnsureCreated();
        _config = new ConfigService(_db, TestCache.Create());
    }

    [TearDown]
    public void TearDown()
    {
        _db.Dispose();
        if (File.Exists(_dbPath))
        {
            TestInfra.DeleteDb(_dbPath);
        }
    }

    private sealed class StubContributor(
        int order, string content,
        PromptCacheTier tier = PromptCacheTier.Static) : ISystemPromptContributor
    {
        public int Order => order;
        public PromptCacheTier CacheTier => tier;
        public Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx) =>
            Task.FromResult<IReadOnlyList<string>>([content]);
    }

    private sealed class ThrowingMetadataContributor(string content) : ISystemPromptContributor
    {
        public int Order => 0;
        public string ContributorId => throw new InvalidOperationException("metadata boom");
        public Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx) =>
            Task.FromResult<IReadOnlyList<string>>([content]);
    }

    private sealed class EmptyContributor : ISystemPromptContributor
    {
        public int Order => 0;
        public Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    private sealed class InvalidMetadataContributor(string content) : ISystemPromptContributor
    {
        public int Order => 0;
        public string ContributorId => "";
        public Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx) =>
            Task.FromResult<IReadOnlyList<string>>([content]);
    }


    // Covers SPEC-20261225-prompt-budget-enforcement RF-006: com rollback
    // desligado, o prompt permanece byte-idêntico e a telemetria shadow segue.
    [Test]
    public async Task ShadowBudget_RollbackDesligado_NaoAlteraConteudo()
    {
        await _config.SetAsync("context_window:fake:1:tokens", 32_000L);
        await _config.SetAsync("prompt_budget:max_share_percent", 5);
        await _config.SetAsync("prompt_budget:enabled", false);
        var content = new string('X', 40 * 1024);
        var logger = new ListLogger();
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")]);

        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario,
            Deps(new StubContributor(0, content)),
            default, log: logger);

        var systems = effective.Messages.Where(m => m.Role == "system").ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(systems, Has.Count.EqualTo(1));
            Assert.That(systems[0].Content, Is.EqualTo(content));
            Assert.That(logger.Messages.Any(m =>
                m.Contains("prompt_budget_shadow", StringComparison.Ordinal)), Is.True);
            Assert.That(logger.Messages.Any(m => m.Contains(content, StringComparison.Ordinal)),
                Is.False);
        }
    }


    // Covers SPEC-20261225-prompt-budgeter-shadow RF-004: falha de metadata
    // shadow não pode omitir nem alterar a seção já produzida pelo contributor.
    [Test]
    public async Task ShadowBudget_MetadataQuebrada_PromptPermanece()
    {
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")]);

        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario,
            Deps(new ThrowingMetadataContributor("BODY")),
            default, log: new ListLogger());

        var systems = effective.Messages.Where(m => m.Role == "system").ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(systems, Has.Count.EqualTo(1));
            Assert.That(systems[0].Content, Is.EqualTo("BODY"));
        }
    }

    // Covers SPEC-20261225-prompt-manifest-telemetry AC-01/AC-02/AC-03:
    // diagnostics medem fingerprint/alocação sem copiar conteúdo nem mudar o prompt.
    [Test]
    public async Task ManifestDiagnostics_StaticDynamic_HashSemVazarConteudo()
    {
        PromptCompositionDiagnostics? diagnostics = null;
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")]);

        var deps = Deps(new StubContributor(0, "STATIC"),
            new StubContributor(1, "DYNAMIC", PromptCacheTier.Dynamic));
        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario, deps,
            default, compositionDiagnostics: d => diagnostics = d);
        PromptCompositionDiagnostics? repeatedDiagnostics = null;
        await ChatPipeline.EnrichRequestAsync(
            request, Usuario, deps,
            default, compositionDiagnostics: d => repeatedDiagnostics = d);

        var systems = effective.Messages.Where(m => m.Role == "system").ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(systems, Has.Count.EqualTo(2));
            Assert.That(systems[0].Content, Is.EqualTo("STATIC"));
            Assert.That(systems[1].Content, Is.EqualTo("DYNAMIC"));
            Assert.That(diagnostics, Is.Not.Null);
            Assert.That(diagnostics!.BudgetStatus, Is.EqualTo(PromptBudgetStatus.Ok));
            Assert.That(diagnostics.OriginalChars, Is.EqualTo(13));
            Assert.That(diagnostics.AllocatedChars, Is.EqualTo(13));
            Assert.That(diagnostics.StableChars, Is.EqualTo(6));
            Assert.That(diagnostics.DynamicChars, Is.EqualTo(7));
            Assert.That(diagnostics.TotalSystemChars, Is.EqualTo(13));
            Assert.That(diagnostics.EstimatedSystemPromptTokens, Is.EqualTo(4));
            Assert.That(diagnostics.TokenEstimator, Is.EqualTo("chars_div_4_ceiling"));
            Assert.That(diagnostics.StablePrefixHash, Is.EqualTo(Sha256Hex("STATIC")));
            Assert.That(diagnostics.DynamicSuffixHash, Is.EqualTo(Sha256Hex("DYNAMIC")));
            Assert.That(diagnostics.Sections, Has.Count.EqualTo(2));
        }
        var serialized = System.Text.Json.JsonSerializer.Serialize(diagnostics);
        var repeatedSerialized = System.Text.Json.JsonSerializer.Serialize(repeatedDiagnostics);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repeatedSerialized, Is.EqualTo(serialized));
            Assert.That(serialized, Does.Not.Contain("STATIC"));
            Assert.That(serialized, Does.Not.Contain("DYNAMIC"));
        }
    }

    // Covers SPEC-20261225-prompt-manifest-telemetry AC-07: metadata inválida
    // vira budget unknown/unavailable sem alterar a composição.
    [Test]
    public async Task ManifestDiagnostics_MetadataInvalida_BudgetUnknownPromptPreservado()
    {
        PromptCompositionDiagnostics? diagnostics = null;
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")]);

        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario,
            Deps(new InvalidMetadataContributor("BODY")),
            default, compositionDiagnostics: d => diagnostics = d);

        var systems = effective.Messages.Where(m => m.Role == "system").ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(systems, Has.Count.EqualTo(1));
            Assert.That(systems[0].Content, Is.EqualTo("BODY"));
            Assert.That(diagnostics, Is.Not.Null);
            Assert.That(diagnostics!.BudgetStatus, Is.Null);
            Assert.That(diagnostics.OriginalChars, Is.Null);
            Assert.That(diagnostics.AllocatedChars, Is.Null);
            Assert.That(diagnostics.Sections, Is.Empty);
        }
    }

    // Covers SPEC-20261225-prompt-manifest-telemetry edge cases: sem
    // contributors/static, todo o sistema final é dynamic fingerprint.
    [Test]
    public async Task ManifestDiagnostics_SemStatic_SistemaERequestViramDynamic()
    {
        PromptCompositionDiagnostics? diagnostics = null;
        var request = new ChatCompletionRequest(
            "fake:1",
            [
                new ChatCompletionMessage("system", "REQ"),
                new ChatCompletionMessage("user", "oi"),
            ]);

        await ChatPipeline.EnrichRequestAsync(
            request, Usuario,
            Deps(new StubContributor(1, "DYN", PromptCacheTier.Dynamic)),
            default, compositionDiagnostics: d => diagnostics = d);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(diagnostics, Is.Not.Null);
            Assert.That(diagnostics!.StableChars, Is.Zero);
            Assert.That(diagnostics.StablePrefixHash, Is.Null);
            Assert.That(diagnostics.DynamicChars, Is.EqualTo(8));
            Assert.That(diagnostics.DynamicSuffixHash,
                Is.EqualTo(Sha256Hex("DYN\n\nREQ")));
        }
    }

    // Covers SPEC-20261225-prompt-manifest-telemetry edge case: sem blocos
    // system, fingerprint é null/zero — nunca hash de string vazia fabricado.
    [Test]
    public async Task ManifestDiagnostics_SemSystem_HashesNulosEZero()
    {
        PromptCompositionDiagnostics? diagnostics = null;
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")]);

        await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(new EmptyContributor()), default,
            compositionDiagnostics: d => diagnostics = d);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(diagnostics, Is.Not.Null);
            Assert.That(diagnostics!.StableChars, Is.Zero);
            Assert.That(diagnostics.DynamicChars, Is.Zero);
            Assert.That(diagnostics.TotalSystemChars, Is.Zero);
            Assert.That(diagnostics.EstimatedSystemPromptTokens, Is.Zero);
            Assert.That(diagnostics.StablePrefixHash, Is.Null);
            Assert.That(diagnostics.DynamicSuffixHash, Is.Null);
        }
    }

    private static string Sha256Hex(string content) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    // Covers telemetria prompt_profile/prompt_block: perfil resolvido e bloco
    // estático emitem logs estruturados com logger não-nulo.
    [Test]
    public async Task Enrich_ComPromptProfile_EmiteTelemetriaDePerfil()
    {
        var variantConfig = new ConfigurationBuilder().AddInMemoryCollection(
            [new KeyValuePair<string, string?>(ModelPromptProfiles.EnabledKey, "true")]).Build();
        var logger = new ListLogger();
        var request = new ChatCompletionRequest(
            "gpt-5", [new ChatCompletionMessage("user", "oi")]);

        await ChatPipeline.EnrichRequestAsync(
            request, Usuario,
            Deps(new ModelPromptVariantContributor(variantConfig)),
            CancellationToken.None, log: logger);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(logger.Messages.Any(m =>
                m.Contains("prompt_profile=strong-tools", StringComparison.Ordinal)), Is.True,
                "perfil resolvido não logado: " + string.Join(" | ", logger.Messages));
            Assert.That(logger.Messages.Any(m =>
                m.Contains("prompt_block sha256=", StringComparison.Ordinal)), Is.True,
                "hash do bloco estático não logado");
        }
    }

    private sealed class ListLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    private static readonly User Usuario = new() { Id = "u1", Name = "U", Email = "u@x" };

    private ChatPipeline.EnrichDeps Deps(params ISystemPromptContributor[] c) =>
        new(_db, _config, null!, null!, null!, c);

    // Covers RF-001: split produz duas mensagens system — estático primeiro.
    [Test]
    public async Task Split_StaticAntesDoDinamico()
    {
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")]);
        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario,
            Deps(new StubContributor(0, "STATIC"),
                 new StubContributor(1, "DYNAMIC", PromptCacheTier.Dynamic)),
            CancellationToken.None);

        var systems = effective.Messages.Where(m => m.Role == "system").ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(systems, Has.Count.EqualTo(2));
            Assert.That(systems[0].Content, Is.EqualTo("STATIC"));
            Assert.That(systems[1].Content, Is.EqualTo("DYNAMIC"));
        }
    }

    // Covers RF-001: system do request vai ao bloco dinâmico (não invalida o prefixo).
    [Test]
    public async Task Split_RequestSystem_NoBlocoDinamico()
    {
        var request = new ChatCompletionRequest(
            "fake:1",
            [new ChatCompletionMessage("system", "REQ-SYS"),
             new ChatCompletionMessage("user", "oi")]);
        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario,
            Deps(new StubContributor(0, "STATIC"),
                 new StubContributor(1, "DYNAMIC", PromptCacheTier.Dynamic)),
            CancellationToken.None);

        var systems = effective.Messages.Where(m => m.Role == "system").ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(systems, Has.Count.EqualTo(2));
            Assert.That(systems[0].Content, Is.EqualTo("STATIC"));
            Assert.That(systems[1].Content, Does.Contain("REQ-SYS")
                .And.Contain("DYNAMIC"));
        }
    }

    // Covers RF-003: o bloco estático é prefixo determinístico entre builds.
    [Test]
    public async Task PrefixoEstatico_Deterministico()
    {
        ChatCompletionRequest Req() => new(
            "fake:1", [new ChatCompletionMessage("user", "oi")]);
        ISystemPromptContributor[] c =
        [
            new StubContributor(0, "STATIC-A"),
            new StubContributor(1, "STATIC-B"),
            new StubContributor(2, "DYN", PromptCacheTier.Dynamic),
        ];
        var a = await ChatPipeline.EnrichRequestAsync(Req(), Usuario, Deps(c), CancellationToken.None);
        var b = await ChatPipeline.EnrichRequestAsync(Req(), Usuario, Deps(c), CancellationToken.None);

        var sa = a.Messages.First(m => m.Role == "system").Content;
        var sb = b.Messages.First(m => m.Role == "system").Content;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sa, Is.EqualTo(sb));
            Assert.That(sa, Does.Contain("STATIC-A").And.Contain("STATIC-B"));
        }
    }

    // Covers RF-006: contribuidor dinâmico (ex.: <context_usage>) fica fora do estático.
    [Test]
    public async Task ContextUsage_ForaDoBlocoEstatico()
    {
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")]);
        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario,
            Deps(new StubContributor(0, "STATIC"),
                 new StubContributor(99, "<context_usage>1k</context_usage>",
                     PromptCacheTier.Dynamic)),
            CancellationToken.None);

        var systems = effective.Messages.Where(m => m.Role == "system").ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(systems[0].Content, Does.Not.Contain("context_usage"));
            Assert.That(systems[^1].Content, Does.Contain("context_usage"));
        }
    }

    // Covers RF-005: prompt_cache:enabled=false zera o CacheFormat.
    [Test]
    public async Task FlagOff_CacheFormatNull()
    {
        await _config.SetAsync("prompt_cache:enabled", false);
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")],
            Stream: false, CacheFormat: "anthropic");
        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(new StubContributor(0, "S")), CancellationToken.None);
        Assert.That(effective.CacheFormat, Is.Null);
    }

    // Covers RF-001: sem contribuidores o prompt base vai ao bloco
    // estático (fallback headless — nunca some).
    [Test]
    public async Task Split_SemContribuidores_PromptBaseNoEstatico()
    {
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")]);
        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(), CancellationToken.None);

        var systems = effective.Messages.Where(m => m.Role == "system").ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(systems, Has.Count.EqualTo(1));
            Assert.That(systems[0].Content, Is.Not.Null.And.Not.Empty);
        }
    }

    // Covers RF-001: os contributors por-request reais declaram tier
    // Dynamic — regressão contra tier errado num contribuidor ruidoso.
    [Test]
    public void CacheTier_ContribuidoresPorRequest_SaoDinamicos()
    {
        // Deps null! são seguras: só a propriedade de metadado é lida.
        ISystemPromptContributor[] dinamicos =
        [
            new WebSearchContributor(null!),
            new AgentMemoryContributor(_db, _config),
            new MentionsContributor(),
            new GenContextContributor(_db),
        ];
        foreach (var c in dinamicos)
        {
            Assert.That(c.CacheTier, Is.EqualTo(PromptCacheTier.Dynamic),
                c.GetType().Name);
        }
    }

    // ---------- provider: cache_control por bloco ----------

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public string? LastBody;
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            LastBody = request.Content is null
                ? null : await request.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"content":[{"type":"text","text":"ok"}],"stop_reason":"end_turn"}""",
                    Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class StubFactory(HttpMessageHandler h) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(h);
    }

    private async Task<(ProviderService Svc, CaptureHandler H)> NewAnthropicAsync()
    {
        await _config.SetAsync("connections", new ConnectionsConfig(
            [], [], [], Providers:
            [new ProviderConnection("anthropic", "http://as.test", "k")]));
        var h = new CaptureHandler();
        return (new ProviderService(new StubFactory(h), _config,
            NullLogger<ProviderService>.Instance, TestCache.Create(),
            new ConfigurationBuilder().Build()), h);
    }

    // Covers RF-002: dois blocos system → só o estático (bloco 0) recebe cache_control.
    [Test]
    public async Task Anthropic_SoBlocoEstatico_Cacheado()
    {
        var (svc, h) = await NewAnthropicAsync();
        await svc.CompleteAsync(
            new ChatCompletionRequest("claude",
                [new ChatCompletionMessage("system", "STATIC"),
                 new ChatCompletionMessage("system", "DYNAMIC"),
                 new ChatCompletionMessage("user", "oi")],
                Stream: false, Connection: "anthropic", CacheFormat: "anthropic"),
            ct: CancellationToken.None);

        var system = JsonNode.Parse(h.LastBody!)!["system"]!.AsArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(system, Has.Count.EqualTo(2));
            Assert.That(system[0]!["cache_control"]!["type"]!.GetValue<string>(),
                Is.EqualTo("ephemeral"));
            Assert.That(system[0]!["text"]!.GetValue<string>(), Is.EqualTo("STATIC"));
            Assert.That(system[1]!["text"]!.GetValue<string>(), Is.EqualTo("DYNAMIC"));
            Assert.That(system[1]!["cache_control"], Is.Null);
        }
    }

    // Covers RF-002 (regressão): um único bloco system → marcado como antes.
    [Test]
    public async Task Anthropic_BlocoUnico_Marcado()
    {
        var (svc, h) = await NewAnthropicAsync();
        await svc.CompleteAsync(
            new ChatCompletionRequest("claude",
                [new ChatCompletionMessage("system", "STATIC"),
                 new ChatCompletionMessage("user", "oi")],
                Stream: false, Connection: "anthropic", CacheFormat: "anthropic"),
            ct: CancellationToken.None);

        var system = JsonNode.Parse(h.LastBody!)!["system"]!.AsArray();
        Assert.That(system[0]!["cache_control"]!["type"]!.GetValue<string>(),
            Is.EqualTo("ephemeral"));
    }
}
