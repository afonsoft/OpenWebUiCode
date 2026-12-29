using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests.Providers;

/// <summary>
/// SPEC-20261225-structured-output-negotiation RF-004/RF-005: contrato
/// interno de run vira o formato nativo documentado de cada provider e
/// vence chaves manuais conflitantes; sem contrato o passthrough permanece.
/// </summary>
[TestFixture, IsolateEnvironment, NonParallelizable]
public sealed class StructuredOutputProviderTests
{
    private const string SchemaFechado = """
        {"type":"object","properties":{"summary":{"type":"string"}},"required":["summary"],"additionalProperties":false}
        """;
    private const string SchemaAberto = """
        {"type":"object","properties":{"summary":{"type":"string"}},"required":["summary"]}
        """;

    private string _dbPath = null!;
    private AppDbContext _db = null!;
    private ConfigService _config = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-structured-provider-{Guid.NewGuid():N}.db");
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
    public async Task SetUp() =>
        await _config.SetAsync(ModelExecutionProfileResolver.OverrideKey,
            new Dictionary<string, JsonElement>());

    private ProviderService NewService(StubHttpHandler handler) =>
        new(new StubHttpFactory(handler), _config,
            NullLogger<ProviderService>.Instance,
            TestCache.Create(), new ConfigurationBuilder().Build(),
            executionProfiles: new ModelExecutionProfileResolver(_config));

    private static ChatCompletionRequest Req(
        string model, string? connection, string? schema = null,
        Dictionary<string, object>? parameters = null,
        JsonObject? extraBody = null) =>
        new(model, [new ChatCompletionMessage("user", "oi")],
            Stream: false, Connection: connection, Params: parameters,
            ExtraBody: extraBody,
            StructuredOutputSchemaJson: schema,
            StructuredOutputSchemaMode: schema is null ? null : "strict");

    private static JsonNode Body(StubHttpHandler http) =>
        JsonNode.Parse(http.Requests[^1].Body)!;

    private static void EnqueueOpenAiOk(StubHttpHandler http) =>
        http.Enqueue(HttpStatusCode.OK,
            "{\"choices\":[{\"message\":{\"content\":\"{}\"}}]}");

    [Test]
    public async Task OpenAi_SchemaCompativel_EmiteResponseFormatJsonSchema()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            [], ["https://openai.test"], ["k"]));
        EnqueueOpenAiOk(http);

        await NewService(http).CompleteAsync(Req(
            "gpt-5-mini", "openai", SchemaFechado));

        var format = Body(http)["response_format"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(format?["type"]?.GetValue<string>(), Is.EqualTo("json_schema"));
            Assert.That(format?["json_schema"]?["name"]?.GetValue<string>(), Is.EqualTo("run_output"));
            Assert.That(format?["json_schema"]?["strict"]?.GetValue<bool>(), Is.True);
            Assert.That(format?["json_schema"]?["schema"]?["type"]?.GetValue<string>(), Is.EqualTo("object"));
        }
    }

    [Test]
    public async Task OpenAi_SchemaIncompativel_DegradaParaJsonObject()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            [], ["https://openai.test"], ["k"]));
        EnqueueOpenAiOk(http);

        await NewService(http).CompleteAsync(Req(
            "gpt-5-mini", "openai", SchemaAberto));

        var format = Body(http)["response_format"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(format?["type"]?.GetValue<string>(), Is.EqualTo("json_object"));
            Assert.That(format?["json_schema"], Is.Null);
        }
    }

    [Test]
    public async Task OpenAi_ModeloObjectOnly_EmiteJsonObject()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            [], ["https://openai.test"], ["k"]));
        EnqueueOpenAiOk(http);

        await NewService(http).CompleteAsync(Req(
            "gpt-4-turbo", "openai", SchemaFechado));

        Assert.That(Body(http)["response_format"]?["type"]?.GetValue<string>(),
            Is.EqualTo("json_object"));
    }

    [Test]
    public async Task OpenAi_ModeloSemSuporte_NaoEmiteResponseFormat()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            [], ["https://openai.test"], ["k"]));
        EnqueueOpenAiOk(http);

        await NewService(http).CompleteAsync(Req(
            "o1-preview", "openai", SchemaFechado));

        Assert.That(Body(http)["response_format"], Is.Null);
    }

    [Test]
    public async Task OpenAi_ContratoVenceParametroEOverlayConflitantes()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            [], ["https://openai.test"], ["k"]));
        EnqueueOpenAiOk(http);

        await NewService(http).CompleteAsync(Req(
            "gpt-5-mini", "openai", SchemaFechado,
            parameters: new() { ["response_format"] = new JsonObject { ["type"] = "text" } },
            extraBody: new JsonObject
            {
                ["response_format"] = new JsonObject { ["type"] = "text" },
            }));

        Assert.That(Body(http)["response_format"]?["type"]?.GetValue<string>(),
            Is.EqualTo("json_schema"));
    }

    [Test]
    public async Task OpenAi_SemContrato_PassthroughManualPermanece()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            [], ["https://openai.test"], ["k"]));
        EnqueueOpenAiOk(http);

        await NewService(http).CompleteAsync(Req(
            "gpt-5-mini", "openai", schema: null,
            parameters: new() { ["response_format"] = new JsonObject { ["type"] = "json_object" } }));

        Assert.That(Body(http)["response_format"]?["type"]?.GetValue<string>(),
            Is.EqualTo("json_object"));
    }

    [Test]
    public async Task Ollama_SchemaCompativel_EmiteFormatComoObjetoSchema()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            ["http://localhost:11434"], [], []));
        http.Enqueue(HttpStatusCode.OK,
            "{\"message\":{\"content\":\"{}\"},\"done\":true}\n");

        await NewService(http).CompleteAsync(Req(
            "qwen3:8b", "ollama", SchemaFechado));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Body(http)["format"]?["type"]?.GetValue<string>(), Is.EqualTo("object"));
            Assert.That(Body(http)["format"]?["properties"]?["summary"], Is.Not.Null);
        }
    }

    [Test]
    public async Task OllamaCloud_CatalogoNaoUsado_NaoEmiteFormat()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            ["https://ollama.com"], [], []));
        http.Enqueue(HttpStatusCode.OK,
            "{\"message\":{\"content\":\"{}\"},\"done\":true}\n");

        await NewService(http).CompleteAsync(Req(
            "qwen3:8b", "ollama", SchemaFechado));

        Assert.That(Body(http)["format"], Is.Null);
    }

    [Test]
    public async Task OllamaModeloCloud_CatalogoNaoUsado_NaoEmiteFormat()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            ["http://localhost:11434"], [], []));
        http.Enqueue(HttpStatusCode.OK,
            "{\"message\":{\"content\":\"{}\"},\"done\":true}\n");

        await NewService(http).CompleteAsync(Req(
            "qwen3:cloud", "ollama", SchemaFechado));

        Assert.That(Body(http)["format"], Is.Null);
    }

    [Test]
    public async Task Ollama_ReportadoSemStructuredOutput_FonteDoModoPermaneceCatalogo()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            ["http://localhost:11434"], [], []));
        http.Enqueue(HttpStatusCode.OK,
            "{\"models\":[{\"name\":\"qwen3:8b\",\"capabilities\":[\"tools\",\"thinking\"]}]}");

        var decision = await NewService(http).NegotiateStructuredOutputAsync(
            Req("qwen3:8b", null, SchemaFechado));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.ExecutionMode,
                Is.EqualTo(StructuredOutputMode.ProviderNativeJsonSchema));
            Assert.That(decision.CapabilitySource, Is.EqualTo("catalog"));
        }
    }

    [Test]
    public async Task GeminiGenerateContent_SchemaCompativel_EmiteMimeTypeESchema()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            [], [], [], Providers: [new ProviderConnection("google", "https://goog.test", "gk")]));
        http.Enqueue(HttpStatusCode.OK,
            "{\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"{}\"}]},\"finishReason\":\"STOP\"}]}");

        await NewService(http).CompleteAsync(Req(
            "gemini-2.5-flash", "google", SchemaAberto));

        var config = Body(http)["generationConfig"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(config?["responseMimeType"]?.GetValue<string>(), Is.EqualTo("application/json"));
            Assert.That(config?["responseSchema"]?["type"]?.GetValue<string>(), Is.EqualTo("object"));
        }
    }

    [Test]
    public async Task GeminiGenerateContent_AdditionalProperties_DegradaParaJsonObject()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            [], [], [], Providers: [new ProviderConnection("google", "https://goog.test", "gk")]));
        http.Enqueue(HttpStatusCode.OK,
            "{\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"{}\"}]},\"finishReason\":\"STOP\"}]}");

        await NewService(http).CompleteAsync(Req(
            "gemini-2.5-flash", "google", SchemaFechado));

        var config = Body(http)["generationConfig"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(config?["responseMimeType"]?.GetValue<string>(), Is.EqualTo("application/json"));
            Assert.That(config?["responseSchema"], Is.Null);
        }
    }

    [Test]
    public async Task GeminiInteractions_SchemaCompativel_EmiteResponseFormatDocumentado()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            [], [], [], Providers: [new ProviderConnection(
                "google", "https://goog.test", "gk",
                Settings: new JsonObject { ["interactions_api"] = true })]));
        http.Enqueue(HttpStatusCode.OK,
            "{\"id\":\"v1_x\",\"status\":\"completed\",\"object\":\"interaction\"," +
            "\"model\":\"gemini-2.5-flash\",\"steps\":[{\"type\":\"model_output\"," +
            "\"content\":[{\"type\":\"text\",\"text\":\"{}\"}]}]}");

        await NewService(http).CompleteAsync(Req(
            "gemini-2.5-flash", "google", SchemaAberto));

        var format = Body(http)["response_format"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(format?["type"]?.GetValue<string>(), Is.EqualTo("text"));
            Assert.That(format?["mime_type"]?.GetValue<string>(), Is.EqualTo("application/json"));
            Assert.That(format?["schema"]?["type"]?.GetValue<string>(), Is.EqualTo("object"));
        }
    }

    [Test]
    public async Task Anthropic_SchemaCompativel_EmiteOutputConfigEVersionNova()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            [], [], [], Providers: [new ProviderConnection("anthropic", "https://anthropic.test", "ak")]));
        http.Enqueue(HttpStatusCode.OK,
            "{\"content\":[{\"type\":\"text\",\"text\":\"{}\"}],\"stop_reason\":\"end_turn\"}");

        await NewService(http).CompleteAsync(Req(
            "claude-sonnet-4-5", "anthropic", SchemaFechado));

        var format = Body(http)["output_config"]?["format"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(format?["type"]?.GetValue<string>(), Is.EqualTo("json_schema"));
            Assert.That(format?["schema"]?["type"]?.GetValue<string>(), Is.EqualTo("object"));
            Assert.That(http.Requests[^1].Headers["anthropic-version"], Is.EqualTo("2026-10-21"));
        }
    }

    [Test]
    public async Task Anthropic_SemContrato_MantemVersionAntiga()
    {
        var http = new StubHttpHandler();
        await _config.SetAsync("connections", new ConnectionsConfig(
            [], [], [], Providers: [new ProviderConnection("anthropic", "https://anthropic.test", "ak")]));
        http.Enqueue(HttpStatusCode.OK,
            "{\"content\":[{\"type\":\"text\",\"text\":\"ok\"}],\"stop_reason\":\"end_turn\"}");

        await NewService(http).CompleteAsync(Req(
            "claude-sonnet-4-5", "anthropic"));

        Assert.That(http.Requests[^1].Headers["anthropic-version"], Is.EqualTo("2023-06-01"));
    }
}
