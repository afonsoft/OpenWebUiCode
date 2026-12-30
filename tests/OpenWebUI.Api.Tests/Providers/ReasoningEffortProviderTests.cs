using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests.Providers;

/// <summary>
/// SPEC-20261225-reasoning-baseline RF-003/RF-004: esforço normalizado
/// vira o knob nativo correto por provider e decisões degradadas/inválidas
/// não vazam como stringly-typed passthrough.
/// </summary>
[TestFixture, IsolateEnvironment, NonParallelizable]
public class ReasoningEffortProviderTests
{
    private string _dbPath = null!;
    private AppDbContext _db = null!;
    private ConfigService _config = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-reason-{Guid.NewGuid():N}.db");
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);
        await DatabaseMigrator.MigrateAsync(_db);
        _config = new ConfigService(_db, TestCache.Create());
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _db.Dispose();
        if (File.Exists(_dbPath))
        {
            TestInfra.DeleteDb(_dbPath);
        }
    }

    [SetUp]
    public async Task SetUp()
    {
        await _config.SetAsync("models:reasoning-exact-only", false);
        await _config.SetAsync(ModelExecutionProfileResolver.OverrideKey,
            new Dictionary<string, JsonElement>());
    }

    private ProviderService NewService(
        StubHttpHandler handler, ILogger<ProviderService>? logger = null) =>
        new(new StubHttpFactory(handler), _config,
            logger ?? NullLogger<ProviderService>.Instance,
            TestCache.Create(), new ConfigurationBuilder().Build(),
            executionProfiles: new ModelExecutionProfileResolver(_config));

    private Task SetTypedProvidersAsync(params ProviderConnection[] providers) =>
        _config.SetAsync("connections",
            new ConnectionsConfig([], [], [], Providers: providers));

    private static ChatCompletionRequest Req(
        string model, string connection, Dictionary<string, object> parameters,
        string content = "oi") =>
        new(model, [new ChatCompletionMessage("user", content)],
            Stream: false, Connection: connection, Params: parameters);

    private static JsonNode Body(StubHttpHandler http) =>
        JsonNode.Parse(http.Requests[^1].Body)!;

    /// <summary>Covers AC-01/RF-003: OpenAI-compatible recebe o valor
    /// canônico lowercase exato, não a grafia bruta.</summary>
    [Test]
    public async Task OpenAi_HighMisturado_SerializaCanonico()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            [], ["https://openai.test"], ["k"]));
        http.Enqueue(HttpStatusCode.OK,
            "{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}");

        await NewService(http).CompleteAsync(Req(
            "gpt-5-mini", "openai", new() { ["reasoning_effort"] = " HIGH " }));

        Assert.That(Body(http)["reasoning_effort"]?.GetValue<string>(), Is.EqualTo("high"));
    }

    /// <summary>Covers AC-02: xhigh sem suporte degrada para high quando
    /// exact-only está desligado.</summary>
    [Test]
    public async Task OpenAi_XHighSemSuporte_DegradaHigh()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            [], ["https://openai.test"], ["k"]));
        http.Enqueue(HttpStatusCode.OK,
            "{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}");

        await NewService(http).CompleteAsync(Req(
            "gpt-5-mini", "openai", new() { ["reasoning_effort"] = "xhigh" }));

        Assert.That(Body(http)["reasoning_effort"]?.GetValue<string>(), Is.EqualTo("high"));
    }

    /// <summary>Covers AC-03: exact-only omite esforço sem suporte exato.</summary>
    [Test]
    public async Task OpenAi_XHighExactOnly_OmiteControle()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("models:reasoning-exact-only", true);
        await _config.SetAsync("connections", new ConnectionsConfig(
            [], ["https://openai.test"], ["k"]));
        http.Enqueue(HttpStatusCode.OK,
            "{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}");

        await NewService(http).CompleteAsync(Req(
            "gpt-5-mini", "openai", new() { ["reasoning_effort"] = "xhigh" }));

        Assert.That(Body(http)["reasoning_effort"], Is.Null);
    }

    /// <summary>Covers AC-04: valor inválido nunca chega ao provider.</summary>
    [Test]
    public async Task OpenAi_Invalido_OmiteControle()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            [], ["https://openai.test"], ["k"]));
        http.Enqueue(HttpStatusCode.OK,
            "{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}");

        await NewService(http).CompleteAsync(Req(
            "gpt-5-mini", "openai", new() { ["reasoning_effort"] = "turbo" }));

        Assert.That(Body(http)["reasoning_effort"], Is.Null);
    }

    /// <summary>Covers AC-05/RF-003: Anthropic converte high para o budget
    /// canônico 4096 usando o contrato thinking já existente.</summary>
    [Test]
    public async Task Anthropic_High_ViraThinkingBudget4096()
    {
        var http = new StubHttpHandler();
        await SetTypedProvidersAsync(new ProviderConnection(
            "anthropic", "https://ant.test", "k"));
        http.Enqueue(HttpStatusCode.OK,
            "{\"id\":\"m\",\"type\":\"message\",\"role\":\"assistant\"," +
            "\"content\":[{\"type\":\"text\",\"text\":\"ok\"}]," +
            "\"stop_reason\":\"end_turn\",\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}");

        await NewService(http).CompleteAsync(Req(
            "claude-sonnet-4-5", "anthropic", new() { ["reasoning_effort"] = "high" }));

        var body = Body(http);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(body["thinking"]?["budget_tokens"]?.GetValue<int>(), Is.EqualTo(4096));
            Assert.That(body["reasoning_effort"], Is.Null);
        }
    }

    /// <summary>Covers AC-09/RF-003: reasoning normalizado vence um
    /// thinking_budget direto conflitante para não serializar intenção dupla.</summary>
    [Test]
    public async Task Anthropic_ConflitoComThinkingBudget_ReasoningNormalizadoVence()
    {
        var http = new StubHttpHandler();
        await SetTypedProvidersAsync(new ProviderConnection(
            "anthropic", "https://ant.test", "k"));
        http.Enqueue(HttpStatusCode.OK,
            "{\"id\":\"m\",\"type\":\"message\",\"role\":\"assistant\"," +
            "\"content\":[{\"type\":\"text\",\"text\":\"ok\"}]," +
            "\"stop_reason\":\"end_turn\",\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}");

        await NewService(http).CompleteAsync(Req(
            "claude-sonnet-4-5", "anthropic", new()
            {
                ["reasoning_effort"] = "high",
                ["thinking_budget"] = 8192,
            }));

        Assert.That(Body(http)["thinking"]?["budget_tokens"]?.GetValue<int>(), Is.EqualTo(4096));
    }

    /// <summary>Covers AC-11/RF-004: degradação emite telemetria estrutural
    /// sem copiar prompt, API key, URL do provider ou payload.</summary>
    [Test]
    public async Task TelemetriaDegradada_NaoVazaConteudoSensivel()
    {
        var http = new StubHttpHandler();
        var logger = new ListLogger();
        const string promptSecreto = "PROMPT_SECRETO_NAO_TELEMETRIA";
        const string apiKey = "api-key-nao-vazar";
        await SetTypedProvidersAsync(new ProviderConnection(
            "anthropic", "https://anthropic-credencial.test", apiKey));
        http.Enqueue(HttpStatusCode.OK,
            """
            {"id":"m","type":"message","role":"assistant",
            "content":[{"type":"text","text":"ok"}],
            "stop_reason":"end_turn","usage":{"input_tokens":1,"output_tokens":1}}
            """);

        await NewService(http, logger).CompleteAsync(Req(
            "claude-sonnet-4-5", "anthropic",
            new() { ["reasoning_effort"] = "xhigh" }, promptSecreto));

        var telemetry = string.Join('\n', logger.Messages);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(telemetry, Does.Contain("reasoning_effort_decision"));
            Assert.That(telemetry, Does.Contain("degraded"));
            Assert.That(telemetry, Does.Contain("xhigh"));
            Assert.That(telemetry, Does.Contain("high"));
            Assert.That(telemetry, Does.Not.Contain(promptSecreto));
            Assert.That(telemetry, Does.Not.Contain(apiKey));
            Assert.That(telemetry, Does.Not.Contain("anthropic-credencial.test"));
            Assert.That(telemetry, Does.Not.Contain("budget_tokens"));
        }
    }

    /// <summary>Covers AC-09 literal: reasoning_effort inválido/dropado não
    /// deixa um thinking_budget duplicado decidir no lugar — controle ambíguo
    /// falha fechado por omissão.</summary>
    [Test]
    public async Task Anthropic_InvalidoComThinkingBudget_OmiteFamiliaDeReasoning()
    {
        var http = new StubHttpHandler();
        await SetTypedProvidersAsync(new ProviderConnection(
            "anthropic", "https://ant.test", "k"));
        http.Enqueue(HttpStatusCode.OK,
            """
            {"id":"m","type":"message","role":"assistant",
            "content":[{"type":"text","text":"ok"}],
            "stop_reason":"end_turn","usage":{"input_tokens":1,"output_tokens":1}}
            """);

        await NewService(http).CompleteAsync(Req(
            "claude-sonnet-4-5", "anthropic", new()
            {
                ["reasoning_effort"] = "turbo",
                ["thinking_budget"] = 8192,
            }));

        var body = Body(http);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(body["thinking"], Is.Null);
            Assert.That(body["reasoning_effort"], Is.Null);
        }
    }


    /// <summary>Covers RF-003: o caminho streamed passa pela mesma
    /// normalização antes de montar o payload OpenAI-compatible.</summary>
    [Test]
    public async Task OpenAi_StreamTambemNormalizaEffort()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            [], ["https://openai.test"], ["k"]));
        http.Enqueue(HttpStatusCode.OK,
            "data: {\"choices\":[{\"delta\":{\"content\":\"ok\"}}]}\n\n" +
            "data: [DONE]\n\n");

        var request = Req("gpt-5-mini", "openai",
            new() { ["reasoning_effort"] = " XHIGH " });
        await foreach (var _ in NewService(http).StreamCompletionAsync(request))
        {
        }

        Assert.That(Body(http)["reasoning_effort"]?.GetValue<string>(), Is.EqualTo("high"));
    }

    /// <summary>Covers AC-06: Gemini generateContent converte medium para
    /// thinkingBudget canônico 2048.</summary>
    [Test]
    public async Task Gemini_Medium_ViraThinkingBudget2048()
    {
        var http = new StubHttpHandler();
        await SetTypedProvidersAsync(new ProviderConnection(
            "google", "https://goog.test", "gk"));
        http.Enqueue(HttpStatusCode.OK,
            "{\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"ok\"}]},\"finishReason\":\"STOP\"}]}");

        await NewService(http).CompleteAsync(Req(
            "gemini-2.5-flash", "google", new() { ["reasoning_effort"] = "medium" }));

        Assert.That(
            Body(http)["generationConfig"]?["thinkingConfig"]?["thinkingBudget"]?.GetValue<int>(),
            Is.EqualTo(2048));
    }

    /// <summary>Covers AC-07: Gemini Interactions usa thinking_level para
    /// esforço positivo normalizado.</summary>
    [Test]
    public async Task GeminiInteractions_Medium_ViraThinkingLevel()
    {
        var http = new StubHttpHandler();
        await SetTypedProvidersAsync(new ProviderConnection(
            "google", "https://goog.test", "gk",
            Settings: new JsonObject { ["interactions_api"] = true }));
        http.Enqueue(HttpStatusCode.OK,
            "{\"id\":\"v1_x\",\"status\":\"completed\",\"object\":\"interaction\"," +
            "\"model\":\"gemini-2.5-flash\",\"steps\":[{\"type\":\"model_output\"," +
            "\"content\":[{\"type\":\"text\",\"text\":\"ok\"}]}]}");

        await NewService(http).CompleteAsync(Req(
            "gemini-2.5-flash", "google", new() { ["reasoning_effort"] = "medium" }));

        var cfg = Body(http)["generation_config"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cfg?["thinking_level"]?.GetValue<string>(), Is.EqualTo("medium"));
            Assert.That(cfg?["reasoning_effort"], Is.Null);
        }
    }

    /// <summary>Covers RF-003: quando o perfil declara none explicitamente,
    /// OpenAI-compatible pode serializar none como desligamento positivo.</summary>
    [Test]
    public async Task OpenAi_NoneSuportado_SerializaNone()
    {
        var http = new StubHttpHandler();
        using var effortDoc = JsonDocument.Parse("""{"reasoningEfforts":["none","low"]}""");
        await _config.SetAsync(ModelExecutionProfileResolver.OverrideKey,
            new Dictionary<string, JsonElement>
            {
                ["openai:gpt-5-mini"] = effortDoc.RootElement.Clone(),
            });
        await _config.SetAsync("connections", new ConnectionsConfig(
            [], ["https://openai.test"], ["k"]));
        http.Enqueue(HttpStatusCode.OK,
            """{"choices":[{"message":{"content":"ok"}}]}""");

        await NewService(http).CompleteAsync(Req(
            "gpt-5-mini", "openai", new() { ["reasoning_effort"] = "none" }));

        Assert.That(Body(http)["reasoning_effort"]?.GetValue<string>(), Is.EqualTo("none"));
    }

    /// <summary>Covers RF-003: modelo catalogado sem thinking não recebe um
    /// controle de reasoning fabricado.</summary>
    [Test]
    public async Task Anthropic_ModeloSemThinking_OmiteControle()
    {
        var http = new StubHttpHandler();
        await SetTypedProvidersAsync(new ProviderConnection(
            "anthropic", "https://ant.test", "k"));
        http.Enqueue(HttpStatusCode.OK,
            """
            {"id":"m","type":"message","role":"assistant",
            "content":[{"type":"text","text":"ok"}],
            "stop_reason":"end_turn","usage":{"input_tokens":1,"output_tokens":1}}
            """);

        await NewService(http).CompleteAsync(Req(
            "claude-3-opus", "anthropic", new() { ["reasoning_effort"] = "high" }));

        var body = Body(http);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(body["thinking"], Is.Null);
            Assert.That(body["reasoning_effort"], Is.Null);
        }
    }

    /// <summary>Covers RF-003: thinking_budget direto sem reasoning_effort
    /// permanece um override nativo válido.</summary>
    [Test]
    public async Task Anthropic_ThinkingBudgetDiretoSemEffort_PreservaNativo()
    {
        var http = new StubHttpHandler();
        await SetTypedProvidersAsync(new ProviderConnection(
            "anthropic", "https://ant.test", "k"));
        http.Enqueue(HttpStatusCode.OK,
            """
            {"id":"m","type":"message","role":"assistant",
            "content":[{"type":"text","text":"ok"}],
            "stop_reason":"end_turn","usage":{"input_tokens":1,"output_tokens":1}}
            """);

        await NewService(http).CompleteAsync(Req(
            "claude-sonnet-4-5", "anthropic", new() { ["thinking_budget"] = 8192 }));

        Assert.That(Body(http)["thinking"]?["budget_tokens"]?.GetValue<int>(), Is.EqualTo(8192));
    }

    /// <summary>Covers RF-003: none suportado desliga explicitamente no
    /// Gemini generateContent via thinkingBudget zero.</summary>
    [Test]
    public async Task Gemini_NoneSuportado_ViraThinkingBudgetZero()
    {
        var http = new StubHttpHandler();
        using var effortDoc = JsonDocument.Parse("""{"reasoningEfforts":["none","low"]}""");
        await _config.SetAsync(ModelExecutionProfileResolver.OverrideKey,
            new Dictionary<string, JsonElement>
            {
                ["google:gemini-2.5-flash"] = effortDoc.RootElement.Clone(),
            });
        await SetTypedProvidersAsync(new ProviderConnection(
            "google", "https://goog.test", "gk"));
        http.Enqueue(HttpStatusCode.OK,
            """{"candidates":[{"content":{"role":"model","parts":[{"text":"ok"}]},"finishReason":"STOP"}]}""");

        await NewService(http).CompleteAsync(Req(
            "gemini-2.5-flash", "google", new() { ["reasoning_effort"] = "none" }));

        Assert.That(
            Body(http)["generationConfig"]?["thinkingConfig"]?["thinkingBudget"]?.GetValue<int>(),
            Is.Zero);
    }

    /// <summary>Covers RF-002/RF-003: capabilities reportadas pelo provider
    /// durante a resolução alimentam o baseline conservador — thinking vira
    /// apenas low, mas já permite degradar xhigh em vez de omitir.</summary>
    [Test]
    public async Task Ollama_CapabilityReportadaThinking_DegradaParaLow()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            ["https://ollama.test"], [], []));
        http.Enqueue(HttpStatusCode.OK,
            """{"models":[{"model":"custom-reasoner","name":"custom-reasoner","capabilities":["thinking"]}]}""");
        http.Enqueue(HttpStatusCode.OK,
            "{\"message\":{\"content\":\"ok\"},\"done\":true}\n");

        var request = new ChatCompletionRequest(
            "custom-reasoner", [new ChatCompletionMessage("user", "oi")],
            Stream: false, Params: new Dictionary<string, object>
            { ["reasoning_effort"] = "xhigh" });
        await NewService(http).CompleteAsync(request);

        Assert.That(Body(http)["think"]?.GetValue<bool>(), Is.True);
    }

    /// <summary>Covers AC-08: quando o operador declara none suportado,
    /// Ollama native desliga thinking explicitamente com think=false.</summary>
    [Test]
    public async Task Ollama_NoneSuportado_ViraThinkFalse()
    {
        var http = new StubHttpHandler();
        using var effortDoc = JsonDocument.Parse("""{"reasoningEfforts":["none","low"]}""");
        await _config.SetAsync(ModelExecutionProfileResolver.OverrideKey,
            new Dictionary<string, JsonElement>
            {
                ["ollama:qwen3:8b"] = effortDoc.RootElement.Clone(),
            });
        await _config.SetAsync("connections", new ConnectionsConfig(
            ["https://ollama.test"], [], []));
        http.Enqueue(HttpStatusCode.OK,
            "{\"message\":{\"content\":\"ok\"},\"done\":true}\n");

        await NewService(http).CompleteAsync(Req(
            "qwen3:8b", "ollama", new() { ["reasoning_effort"] = "none" }));

        var body = Body(http);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(body["think"]?.GetValue<bool>(), Is.False);
            Assert.That(body["reasoning_effort"], Is.Null);
        }
    }

    /// <summary>Covers RF-003/defesa em profundidade: mesmo se um caminho interno
    /// chegar ao serializer sem o resolver, valor inválido não vira think=true
    /// fabricado nem stringly-typed passthrough.</summary>
    [Test]
    public async Task Ollama_InvalidoSemResolver_OmiteControle()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            ["https://ollama.test"], [], []));
        http.Enqueue(HttpStatusCode.OK,
            "{\"message\":{\"content\":\"ok\"},\"done\":true}\n");
        var service = new ProviderService(
            new StubHttpFactory(http), _config,
            NullLogger<ProviderService>.Instance,
            TestCache.Create(), new ConfigurationBuilder().Build());

        await service.CompleteAsync(Req(
            "qwen3:8b", "ollama", new() { ["reasoning_effort"] = "turbo" }));

        var body = Body(http);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(body["think"], Is.Null);
            Assert.That(body["reasoning_effort"], Is.Null);
        }
    }

    /// <summary>Covers RF-003: no Ollama o reasoning canônico também vence
    /// um booleano nativo think conflitante, evitando controle duplo.</summary>
    [Test]
    public async Task Ollama_ConflitoComThink_ReasoningNormalizadoVence()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            ["https://ollama.test"], [], []));
        http.Enqueue(HttpStatusCode.OK,
            "{\"message\":{\"content\":\"ok\"},\"done\":true}\n");

        await NewService(http).CompleteAsync(Req(
            "qwen3:8b", "ollama", new()
            {
                ["reasoning_effort"] = "low",
                ["think"] = false,
            }));

        Assert.That(Body(http)["think"]?.GetValue<bool>(), Is.True);
    }

    /// <summary>Covers AC-08: Ollama native usa booleano think e remove o
    /// campo OpenAI-shaped reasoning_effort do wire.</summary>
    [Test]
    public async Task Ollama_Low_ViraThinkTrue()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            ["https://ollama.test"], [], []));
        http.Enqueue(HttpStatusCode.OK,
            "{\"message\":{\"content\":\"ok\"},\"done\":true}\n");

        await NewService(http).CompleteAsync(Req(
            "qwen3:8b", "ollama", new() { ["reasoning_effort"] = "low" }));

        var body = Body(http);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(body["think"]?.GetValue<bool>(), Is.True);
            Assert.That(body["reasoning_effort"], Is.Null);
        }
    }

    private sealed class ListLogger : ILogger<ProviderService>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
