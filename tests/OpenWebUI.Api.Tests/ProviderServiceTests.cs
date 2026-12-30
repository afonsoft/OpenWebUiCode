using Microsoft.Extensions.Caching.Hybrid;
using System.ComponentModel;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Api.Completions;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Tools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>Cobertura de branches do ProviderService: múltiplas URLs, dedup, erros do provider, timeout, roteamento e payloads de borda.</summary>
[TestFixture, IsolateEnvironment]
public class ProviderServiceTests
{
    private static readonly string[] AArray = new[] { "a" };
    private static readonly string[] BuiltinT1BuiltinT2Array = new[] { "builtin_t1", "builtin_t2" };
    private static readonly string[] C1Array = new[] { "c1" };
    private static readonly double[] ConstantArray = new[] { 0.7, 0.5, 0.35 };
    private static readonly double[] ConstantArray2 = new[] { 0.7, 0.5 };
    private static readonly int[] ConstantArray3 = new[] { 1, 2 };
    private static readonly string[] DataChoicesDeltaContDataDoneArray = new[] { "data: {\"choices\":[{\"delta\":{\"content\":\"x\"}}]}", "data: [DONE]", };
    private static readonly string[] Dsml0Dsml1Dsml2Array = new[] { "dsml_0", "dsml_1", "dsml_2" };
    private static readonly string[] F1F2F3Array = new[] { "f1", "f2", "f3" };
    private static readonly string[] G1Array = new[] { "g1" };
    private static readonly string[] Gpt1Gpt2Array = new[] { "gpt-1", "gpt-2" };
    private static readonly string[] HmmArray = new[] { "hmm" };
    private static readonly string[] HmmArray2 = new[] { "hmm " };
    private static readonly string[] M1Array = new[] { "m1" };
    private static readonly string[] OiArray = new[] { "oi" };
    private static readonly string[] OkArray = new[] { "ok" };
    private static readonly string[] OkS1OkS2MutM1OkS3Array = new[] { "ok-s1", "ok-s2", "mut-m1", "ok-s3", "ok-s4" };
    private static readonly string[] OkT1OkT2OkT3Array = new[] { "ok-t1", "ok-t2", "ok-t3" };
    private static readonly string[] OlMundoArray = new[] { "Olá, ", "mundo!" };
    private static readonly string[] ParteRestoArray = new[] { "parte", " resto" };
    private static readonly string[] PensandoArray = new[] { "pensando " };
    private static readonly string[] PensandoMaisDetalheArray = new[] { "pensando ", "mais ", "detalhe " };
    private static readonly string[] RespArray = new[] { "resp" };
    private static readonly string[] RespostaArray = new[] { "resposta" };
    private static readonly string[] ServererrorArray = new[] { "ServerError" };
    private static readonly string[] ToolAToolBArray = new[] { "tool_a", "tool_b" };
    private static readonly string[] UserAssistantUserArray = new[] { "user", "assistant", "user" };
    private static readonly string[] UserModelUserArray = new[] { "user", "model", "user" };
    private static readonly string[] VouChamarArray = new[] { "vou chamar" };
    private static readonly string[] VouVerArray = new[] { "vou", " ver" };

    private string _dbPath = null!;
    private AppDbContext _db = null!;
    private HybridCache _cache = null!;
    private ConfigService _config = null!;
    private HttpListener _mock = null!;
    private CancellationTokenSource _mockCts = null!;
    private string _mockUrl = null!;
    private TimeSpan? _clientTimeout;
    private readonly ConcurrentQueue<RecordedRequest> _requests = new();
    private readonly ConcurrentDictionary<string, (int Status, string Body, int DelayMs)> _routes = new();
    private readonly ConcurrentDictionary<string, ConcurrentQueue<(int Status, string Body, int DelayMs)>> _routeQueues = new();
    // Headers extras por rota (ex.: Retry-After) — aplicados a qualquer
    // resposta do path, seja da fila ou da rota fixa.
    private readonly ConcurrentDictionary<string, Dictionary<string, string>> _routeHeaders = new();

    private sealed record RecordedRequest(
        string Path, string? Authorization, string Body,
        string? XApiKey = null, string? XGoogApiKey = null, string? AnthropicVersion = null);

    private sealed class FakeHttpClientFactory(TimeSpan? timeout) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient();
            if (timeout is not null)
            {
                client.Timeout = timeout.Value;
            }

            return client;
        }
    }

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-provider-{Guid.NewGuid():N}.db");
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);
        await DatabaseMigrator.MigrateAsync(_db);
        _cache = TestCache.Create();
        _config = new ConfigService(_db, _cache);
        _mockUrl = StartMock();
    }

    [SetUp]
    public void SetUp()
    {
        _routes.Clear();
        _routeQueues.Clear();
        _routeHeaders.Clear();
        _requests.Clear();
        _clientTimeout = null;
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _mockCts.Cancel();
        _mock.Stop();
                _db.Dispose();
        if (File.Exists(_dbPath))
        {
            TestInfra.DeleteDb(_dbPath);
        }
    }

    private ProviderService NewService() =>
        NewService(new ConfigurationBuilder().Build());

    private ProviderService NewService(IConfiguration cfg) =>
        new(new FakeHttpClientFactory(_clientTimeout), _config,
            NullLogger<ProviderService>.Instance,
            // Cache novo por serviço: o cache de modelos (TTL 60s) é chaveado
            // pelo fingerprint das conexões — compartilhar entre testes faz um
            // teste ler a resposta em cache de outro.
            TestCache.Create(), cfg);

    private Task SetConnectionsAsync(
        IReadOnlyList<string> ollama, IReadOnlyList<string> openAi, IReadOnlyList<string> keys) =>
        _config.SetAsync("connections", new ConnectionsConfig(ollama, openAi, keys));

    private static ChatCompletionRequest Req(string model, string? connection = null) =>
        new(model, [new ChatCompletionMessage("user", "oi")], Stream: false, Connection: connection);

    private static async Task<List<string>> DrainAsync(IAsyncEnumerable<string> lines)
    {
        var result = new List<string>();
        await foreach (var line in lines)
        {
            result.Add(line);
        }

        return result;
    }

    private string StartMock()
    {
        var random = new Random();
        var port = 0;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            port = random.Next(40000, 60000);
            _mock = new HttpListener();
            _mock.Prefixes.Add($"http://localhost:{port}/");
            try
            {
                _mock.Start();
                break;
            }
            catch (HttpListenerException)
            {
                _mock.Close();
            }
        }
        if (!_mock.IsListening)
        {
            throw new InvalidOperationException("Nenhuma porta livre para o mock.");
        }
        _mockCts = new CancellationTokenSource();
        _ = Task.Run(() => MockLoopAsync(_mockCts.Token));
        return $"http://localhost:{port}";
    }

    private async Task MockLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _mock.GetContextAsync().WaitAsync(ct);
            }
            catch (HttpListenerException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (OperationCanceledException)
            {
                return;
            }

            // Cada requisição responde em task própria para que uma rota
            // lenta (timeout) não serialize as demais.
            _ = Task.Run(() => RespondAsync(ctx, ct), ct);
        }
    }

    private async Task RespondAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        try
        {
            var path = ctx.Request.Url!.AbsolutePath;
            string body;
            if (ctx.Request.HasEntityBody)
            {
                using var reader = new StreamReader(ctx.Request.InputStream);
                body = await reader.ReadToEndAsync(ct);
            }
            else
            {
                body = string.Empty;
            }
            _requests.Enqueue(new RecordedRequest(
                path, ctx.Request.Headers["Authorization"], body,
                ctx.Request.Headers["x-api-key"],
                ctx.Request.Headers["x-goog-api-key"],
                ctx.Request.Headers["anthropic-version"]));

            // Rotas enfileiradas respondem em sequência (uma por request) —
            // usadas por testes de multi-round; sem fila, cai na rota fixa.
            (int status, string payload, int delayMs) routeValue;
            if (_routeQueues.TryGetValue(path, out var queue)
                && queue.TryDequeue(out var next))
            {
                routeValue = next;
            }
            else
            {
                routeValue = _routes.TryGetValue(path, out var route)
                    ? route : (404, "{}", 0);
            }
            var (status, payload, delayMs) = routeValue;
            var bytes = Encoding.UTF8.GetBytes(payload);
            // Status -1: chunked, escreve o payload parcial já, segura a
            // conexão por delayMs e aborta — stream morto no meio dos deltas
            // (o timeout do client dispara com o ReadLineAsync pendente).
            if (status == -1)
            {
                ctx.Response.ContentType = "text/event-stream";
                ctx.Response.SendChunked = true;
                await ctx.Response.OutputStream.WriteAsync(bytes, ct);
                await ctx.Response.OutputStream.FlushAsync(ct);
                await Task.Delay(Math.Max(250, delayMs), ct);
                try { ctx.Response.Abort(); } catch (ObjectDisposedException) { }
                return;
            }
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, ct);
            }
            ctx.Response.StatusCode = status;
            if (_routeHeaders.TryGetValue(path, out var extraHeaders))
            {
                foreach (var (name, value) in extraHeaders)
                {
                    ctx.Response.Headers[name] = value;
                }
            }
            // Payload SSE (`data:`/`event:`) sai como text/event-stream:
            // o stream OpenAI+tools só entra no caminho streamed com esse
            // content-type — os demais parsers não olham o header.
            ctx.Response.ContentType =
                payload.StartsWith("data:") || payload.StartsWith("event:")
                || payload.Contains("\ndata:")
                    ? "text/event-stream"
                    : "application/json";
            await ctx.Response.OutputStream.WriteAsync(bytes, ct);
            ctx.Response.Close();
        }
        catch (HttpListenerException) { /* cliente desconectou — ignora */ }
        catch (IOException) { /* cliente desconectou — ignora */ }
        catch (ObjectDisposedException) { /* listener parou */ }
    }

    [Test]
    public async Task ListModels_OllamaMultiplasUrls_DedupIgnoraVaziasEForaDoAr()
    {
        _routes["/api/tags"] = (200,
            "{\"models\":[" +
            "{\"model\":\"m1\",\"name\":\"M1\"}," +
            "{\"name\":\"m2\"}," +              // id cai para o campo name
            "{\"model\":\"\",\"name\":\"x\"}," + // id vazio: ignorado
            "{\"size\":1}]}", 0);               // sem id: ignorado
        // Segunda URL é o mesmo mock com barra final: todos os modelos viram duplicatas.
        await SetConnectionsAsync(
            [_mockUrl, _mockUrl + "/", "   ", "http://localhost:1"], [], []);

        var models = await NewService().ListModelsAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(models.Select(m => m.Id), Is.EqualTo(Expected));
            Assert.That(models[0].Name, Is.EqualTo("M1"));
            Assert.That(models[0].Provider, Is.EqualTo("ollama"));
            Assert.That(models[0].OwnedBy, Is.EqualTo("ollama"));
            Assert.That(models[1].Name, Is.EqualTo("m2"));
            // A URL em branco e a fora do ar não geraram erro.
            Assert.That(
                _requests.Count(r => r.Path == "/api/tags"), Is.EqualTo(2));
        }
    }

    [Test]
    public async Task ListModels_OpenAiMultiplasUrls_ChavesPorIndiceOwnedByEDedup()
    {
        _routes["/models"] = (200,
            "{\"data\":[" +
            "{\"id\":\"gpt-1\",\"owned_by\":\"org\"}," +
            "{\"id\":\"\"}," +                    // id vazio: ignorado
            "{\"id\":\"gpt-1\"}," +               // duplicata entre URLs: ignorada
            "{\"id\":\"gpt-2\"}]}", 0);           // sem owned_by → OwnedBy null
        // Só uma chave para duas URLs: a segunda sai sem Authorization.
        await SetConnectionsAsync([], [_mockUrl, _mockUrl, "   "], ["sk-a"]);

        var models = await NewService().ListModelsAsync();

        var calls = _requests.Where(r => r.Path == "/models").ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(models.Select(m => m.Id), Is.EqualTo(Gpt1Gpt2Array));
            Assert.That(models[0].Provider, Is.EqualTo("openai"));
            Assert.That(models[0].OwnedBy, Is.EqualTo("org"));
            Assert.That(models[1].OwnedBy, Is.Null);
            Assert.That(calls, Has.Count.EqualTo(2));
            Assert.That(calls[0].Authorization, Is.EqualTo("Bearer sk-a"));
            Assert.That(calls[1].Authorization, Is.Null);
        }
    }

    [Test]
    public async Task ListModels_Providers500_RetornaVazio()
    {
        _routes["/api/tags"] = (500, "{}", 0);
        _routes["/models"] = (500, "{}", 0);
        await SetConnectionsAsync([_mockUrl], [_mockUrl], []);

        var models = await NewService().ListModelsAsync();

        Assert.That(models, Is.Empty);
    }

    [Test]
    public async Task ListModels_JsonInvalido_PropagaJsonException()
    {
        // Objeto sem a chave "models": cai no ?? [] e não gera modelo.
        _routes["/api/tags"] = (200, "{}", 0);
        // JSON malformado no provider OpenAI: JsonException não é capturada.
        _routes["/models"] = (200, "isso-nao-e-json", 0);
        await SetConnectionsAsync([_mockUrl], [_mockUrl], []);

        // JsonNode.Parse lança JsonReaderException (interna, deriva de JsonException).
        await Assert.CatchAsync<JsonException>(async () => await NewService().ListModelsAsync());
    }

    [Test]
    public async Task ListModels_RaizNaoObjeto_RetornaVazio()
    {
        // Raiz JsonArray/JsonValue fora do shape esperado (gateway/proxy):
        // SPEC-20261019 — indexador defensivo degrada para lista vazia em
        // vez de InvalidOperationException.
        _routes["/api/tags"] = (200, "[]", 0);
        await SetConnectionsAsync([_mockUrl], [], []);

        var models = await NewService().ListModelsAsync();

        Assert.That(models, Is.Empty);
    }

    [Test]
    public async Task ListModels_OpenAiLento_TimeoutIgnorado()
    {
        _routes["/api/tags"] = (200, "{\"models\":[{\"model\":\"m1\",\"name\":\"m1\"}]}", 0);
        _routes["/models"] = (200, "{\"data\":[]}", 10_000); // nunca responde a tempo
        _clientTimeout = TimeSpan.FromMilliseconds(200);
        await SetConnectionsAsync([_mockUrl], [_mockUrl], []);

        var models = await NewService().ListModelsAsync();

        // TaskCanceledException do timeout é engolida: só o Ollama respondeu.
        Assert.That(models.Select(m => m.Id), Is.EqualTo(M1Array));
    }

    [Test]
    public async Task Complete_ModeloOllama_RetornaConteudo_EStringVaziaSemContent()
    {
        _routes["/api/tags"] = (200, "{\"models\":[{\"model\":\"m1\",\"name\":\"m1\"}]}", 0);
        _routes["/api/chat"] = (200, "{\"message\":{\"content\":\"resposta ok\"},\"done\":true}", 0);
        await SetConnectionsAsync([_mockUrl], [], []);
        var svc = NewService();

        var text = await svc.CompleteAsync(Req("m1"));
        Assert.That(text, Is.EqualTo("resposta ok"));

        // Resposta sem message.content cai no ?? string.Empty.
        _routes["/api/chat"] = (200, "{\"done\":true}", 0);
        var empty = await svc.CompleteAsync(Req("m1"));
        Assert.That(empty, Is.EqualTo(string.Empty));
    }

    [Test]
    public async Task Complete_ModeloForaDoOllama_RoteiaParaOpenAiComApiKey()
    {
        _routes["/api/tags"] = (200, "{\"models\":[{\"model\":\"m1\",\"name\":\"m1\"}]}", 0);
        _routes["/chat/completions"] = (200,
            "{\"choices\":[{\"message\":{\"content\":\"oi openai\"}}]}", 0);
        await SetConnectionsAsync([_mockUrl], [_mockUrl], ["sk-b"]);

        var text = await NewService().CompleteAsync(Req("gpt-9"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(text, Is.EqualTo("oi openai"));
            // "gpt-9" não está no Ollama e há URL OpenAI → provider openai.
            Assert.That(
                _requests.Last(r => r.Path == "/chat/completions").Authorization,
                Is.EqualTo("Bearer sk-b"));
        }
    }

    [Test]
    public async Task Resolve_ConexaoExplicita_PulaResolucaoPorModelo()
    {
        _routes["/api/tags"] = (200, "{\"models\":[{\"model\":\"m1\",\"name\":\"m1\"}]}", 0);
        _routes["/chat/completions"] = (200,
            "{\"choices\":[{\"message\":{\"content\":\"oi openai\"}}]}", 0);
        await SetConnectionsAsync([_mockUrl], [_mockUrl], []);

        // m1 existe no Ollama, mas Connection="openai" manda direto pro OpenAI.
        var text = await NewService().CompleteAsync(Req("m1", connection: "openai"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(text, Is.EqualTo("oi openai"));
            // A resolução não consultou a listagem de modelos.
            Assert.That(_requests.Any(r => r.Path == "/api/tags"), Is.False);
        }
    }

    [Test]
    public async Task Resolve_ConexaoInvalida_LancaInvalidOperation()
    {
        await SetConnectionsAsync([_mockUrl], [_mockUrl], []);
        var svc = NewService();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await svc.CompleteAsync(Req("m1", connection: "bogus")));
        Assert.That(ex!.Message, Does.Contain("m1"));

        // O mesmo switch lança ao enumerar o stream.
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await DrainAsync(svc.StreamCompletionAsync(Req("m1", connection: "bogus"))));

        // OpenAI só com URL em branco: FirstOpenAiConnection não acha nenhuma.
        await SetConnectionsAsync([], ["   "], []);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await svc.CompleteAsync(Req("g", connection: "openai")));
    }

    [Test]
    public async Task Resolve_SemNenhumProvider_LancaSemUrlOllama()
    {
        await SetConnectionsAsync([], [], []);
        var svc = NewService();

        // Modelo desconhecido sem OpenAI cai no ramo "ollama" sem URL → lança.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await svc.CompleteAsync(Req("qualquer")));
        Assert.That(ex!.Message, Does.Contain("Ollama"));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await DrainAsync(svc.StreamCompletionAsync(Req("qualquer"))));

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await svc.CompleteWithToolsAsync(Req("qualquer")));
    }

    [Test]
    public async Task Complete_Provider500_PropagaHttpRequestException()
    {
        _routes["/api/chat"] = (500, "{}", 0);
        _routes["/chat/completions"] = (500, "{}", 0);
        await SetConnectionsAsync([_mockUrl], [_mockUrl], []);
        var svc = NewService();

        using (Assert.EnterMultipleScope())
        {
            // ProviderHttpException é HttpRequestException — InstanceOf por
            // ser o tipo concreto lançado desde provider-resilience.
            await Assert.ThatAsync(
                async () => await svc.CompleteAsync(Req("m1", connection: "ollama")),
                Throws.InstanceOf<HttpRequestException>());
            await Assert.ThatAsync(
                async () => await svc.CompleteAsync(Req("g", connection: "openai")),
                Throws.InstanceOf<HttpRequestException>());
            await Assert.ThatAsync(
                async () => await svc.CompleteWithToolsAsync(Req("m1", connection: "ollama")),
                Throws.InstanceOf<HttpRequestException>());
            await Assert.ThatAsync(
                async () => await DrainAsync(svc.StreamCompletionAsync(Req("g", connection: "openai"))),
                Throws.InstanceOf<HttpRequestException>());
        }
    }

    [Test]
    public async Task Stream_Ollama_PulaLinhasVaziasEJsonInvalido_TerminaEmDone()
    {
        _routes["/api/chat"] = (200,
            "{\"message\":{\"content\":\"a\"},\"done\":false}\n" +
            "\n" +
            "linha-que-nao-e-json\n" +
            "{\"done\":true}\n", 0); // sem message: content vazio + done
        await SetConnectionsAsync([_mockUrl], [], []);

        var lines = await DrainAsync(
            NewService().StreamCompletionAsync(Req("m1", connection: "ollama")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lines, Has.Count.EqualTo(3));
            var chunk1 = JsonNode.Parse(lines[0]["data: ".Length..])!;
            Assert.That(
                chunk1["choices"]![0]!["delta"]!["content"]!.GetValue<string>(),
                Is.EqualTo("a"));
            Assert.That(chunk1["object"]!.GetValue<string>(),
                Is.EqualTo("chat.completion.chunk"));
            Assert.That(chunk1["choices"]![0]!["finish_reason"], Is.Null);
            var chunk2 = JsonNode.Parse(lines[1]["data: ".Length..])!;
            Assert.That(chunk2["choices"]![0]!["finish_reason"]!.GetValue<string>(),
                Is.EqualTo("stop"));
            Assert.That(lines[2], Is.EqualTo("data: [DONE]"));
        }
    }

    [Test]
    public async Task Stream_Ollama_ParamsViramOptions_MaxTokensPermaneceNoTopo()
    {
        _routes["/api/chat"] = (200, "{\"done\":true}\n", 0);
        await SetConnectionsAsync([_mockUrl], [], []);
        using var doc = JsonDocument.Parse("[1,2]");
        var request = new ChatCompletionRequest(
            "m1",
            [
                new ChatCompletionMessage("user", "oi", ToolCallId: "tc-9",
                    ToolCallsJson: "[{\"id\":\"c\",\"function\":{\"name\":\"f\",\"arguments\":{}}}]"),
                new ChatCompletionMessage("assistant", "certo"),
            ],
            Stream: true,
            Connection: "ollama",
            Tools: [doc.RootElement],
            Params: new Dictionary<string, object>
            {
                ["temperature"] = 0.7,      // double → options
                ["top_p"] = 0.9,            // double → options
                ["top_k"] = 5,              // int → options
                ["num_predict"] = 16,       // int → options
                ["repeat_penalty"] = 1.1f,  // float → options
                ["seed"] = 7L,              // long → options
                ["stop"] = "fim",           // string → options
                ["max_tokens"] = 99,        // não está na lista de movidos: fica no topo
                ["decimalParam"] = 1.5m,    // decimal
                ["boolParam"] = true,       // bool
                ["nullParam"] = null!,      // null
                ["jsonParam"] = doc.RootElement, // JsonElement
                ["objParam"] = ConstantArray3,   // fallback SerializeToNode
            });

        var lines = await DrainAsync(NewService().StreamCompletionAsync(request));

        var sent = JsonNode.Parse(_requests.Last(r => r.Path == "/api/chat").Body)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(lines, Has.Count.EqualTo(2)); // chunk done + [DONE]
            var options = sent["options"]!;
            Assert.That(options["temperature"]!.GetValue<double>(), Is.EqualTo(0.7));
            Assert.That(options["top_p"]!.GetValue<double>(), Is.EqualTo(0.9));
            Assert.That(options["top_k"]!.GetValue<int>(), Is.EqualTo(5));
            Assert.That(options["num_predict"]!.GetValue<int>(), Is.EqualTo(16));
            Assert.That(options["repeat_penalty"]!.GetValue<float>(), Is.EqualTo(1.1f));
            Assert.That(options["seed"]!.GetValue<long>(), Is.EqualTo(7L));
            Assert.That(options["stop"]!.GetValue<string>(), Is.EqualTo("fim"));
            // Chaves fora da lista ficam no topo (inclui max_tokens).
            Assert.That(sent["temperature"], Is.Null);
            Assert.That(sent["max_tokens"]!.GetValue<int>(), Is.EqualTo(99));
            Assert.That(sent["decimalParam"]!.GetValue<decimal>(), Is.EqualTo(1.5m));
            Assert.That(sent["boolParam"]!.GetValue<bool>(), Is.True);
            // Param null vira propriedade JSON null (JsonObject mantém a chave).
            Assert.That(sent.AsObject().ContainsKey("nullParam"), Is.True);
            Assert.That(sent["nullParam"], Is.Null);
            Assert.That(sent["jsonParam"]!.AsArray(), Has.Count.EqualTo(2));
            Assert.That(sent["objParam"]!.AsArray(), Has.Count.EqualTo(2));
            var msg0 = sent["messages"]![0]!;
            Assert.That(msg0["tool_call_id"]!.GetValue<string>(), Is.EqualTo("tc-9"));
            Assert.That(msg0["tool_calls"], Is.Not.Null);
            Assert.That(sent["messages"]![1]!["tool_call_id"], Is.Null);
            Assert.That(sent["tools"], Is.Not.Null);
            Assert.That(sent["stream"]!.GetValue<bool>(), Is.True);
        }
    }

    [Test]
    public async Task Stream_OpenAi_EncaminhaLinhasEParaEmDone()
    {
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"delta\":{\"content\":\"x\"}}]}\n" +
            "\n" +
            "data: [DONE]\n" +
            "data: {\"depois\":true}\n", 0); // linha após DONE não deve sair
        await SetConnectionsAsync([], [_mockUrl], []); // sem chave: sai sem Authorization

        var lines = await DrainAsync(
            NewService().StreamCompletionAsync(Req("g", connection: "openai")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lines, Is.EqualTo(DataChoicesDeltaContDataDoneArray));
            Assert.That(
                _requests.Last(r => r.Path == "/chat/completions").Authorization,
                Is.Null);
        }
    }

    [Test]
    public async Task CompleteWithTools_OpenAi_NormalizaToolCallsEArguments()
    {
        _routes["/chat/completions"] = (200,
            "{\"choices\":[{\"message\":{\"content\":\"\",\"tool_calls\":[" +
            "{\"id\":\"c1\",\"function\":{\"name\":\"f1\",\"arguments\":\"{\\\"a\\\":1}\"}}," +
            "{\"function\":{\"name\":\"f2\",\"arguments\":{\"b\":2}}}," +
            "{\"id\":\"c3\",\"function\":{\"name\":null}}]}}]}", 0); // sem name: ignorada
        await SetConnectionsAsync([], [_mockUrl], []);

        var result = await NewService().CompleteWithToolsAsync(Req("g", connection: "openai"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ToolCalls, Has.Count.EqualTo(2));
            Assert.That(result.ToolCalls[0].Id, Is.EqualTo("c1"));
            Assert.That(result.ToolCalls[0].Name, Is.EqualTo("f1"));
            // arguments como string JSON (JsonValue): preservada.
            Assert.That(result.ToolCalls[0].ArgumentsJson, Is.EqualTo("{\"a\":1}"));
            // sem id: gera GUID "N"; arguments objeto: serializado.
            Assert.That(result.ToolCalls[1].Id, Does.Match("^[0-9a-f]{32}$"));
            Assert.That(result.ToolCalls[1].Name, Is.EqualTo("f2"));
            Assert.That(result.ToolCalls[1].ArgumentsJson, Is.EqualTo("{\"b\":2}"));
            Assert.That(result.ToolCallsJson, Does.Contain("f1"));
        }
    }

    [Test]
    public async Task CompleteWithTools_Ollama_SemCalls_RetornaCallsJsonVazio()
    {
        _routes["/api/chat"] = (200, "{\"message\":{\"content\":\"so texto\"}}", 0);
        await SetConnectionsAsync([_mockUrl], [], []);

        var result = await NewService().CompleteWithToolsAsync(Req("m1", connection: "ollama"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Content, Is.EqualTo("so texto"));
            Assert.That(result.ToolCalls, Is.Empty);
            Assert.That(result.ToolCallsJson, Is.EqualTo("[]"));
        }
    }

    // ---- Fake-200 (SPEC-20261118-masked-provider-failure, OmniRoute-style) ----

    // Camada-2 buffered: o aviso de billing É o content do assistant com
    // usage zerado → 402 não-retentável (a cadeia adaptive avança).
    [Test]
    public async Task Complete_Fake200_BillingContent_Lanca402()
    {
        _routes["/chat/completions"] = (200,
            "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":" +
            "\"The account behind this API key doesn't have enough credits. " +
            "Please top up or complete a quest, then try again.\"}," +
            "\"finish_reason\":\"stop\"}]," +
            "\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":0}}", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var ex = await Assert.ThrowsAsync<ProviderHttpException>(async () =>
            await NewService().CompleteAsync(Req("g", connection: "openai")));
        Assert.That(ex!.StatusCode, Is.EqualTo(HttpStatusCode.PaymentRequired));
    }

    // Camada-1 buffered: envelope sem `error` mas com `message`/`detail`
    // top-level carregando marcador de esgotamento → 402.
    [Test]
    public async Task Complete_Fake200_EnvelopeMarker_Lanca402()
    {
        _routes["/chat/completions"] = (200,
            "{\"message\":\"insufficient balance on this account\"," +
            "\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"\"}}]}", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var ex = await Assert.ThrowsAsync<ProviderHttpException>(async () =>
            await NewService().CompleteAsync(Req("g", connection: "openai")));
        Assert.That(ex!.StatusCode, Is.EqualTo(HttpStatusCode.PaymentRequired));
    }

    // Anti-falso-positivo: prosa que menciona créditos com usage real
    // (completion_tokens>0) nunca é classificada como falha upstream.
    [Test]
    public async Task Complete_ProsaSobreCredits_ComUsage_Passa()
    {
        _routes["/chat/completions"] = (200,
            "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":" +
            "\"Você pode comprar pacotes; basta top up to continue no painel.\"}," +
            "\"finish_reason\":\"stop\"}]," +
            "\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":24}}", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var text = await NewService().CompleteAsync(Req("g", connection: "openai"));
        Assert.That(text, Does.Contain("top up"));
    }

    // Streaming: o aviso de billing chega em deltas → 402 e NENHUM delta
    // é entregue ao cliente (o buffer retido descarta tudo).
    [Test]
    public async Task Stream_Fake200_BillingNotice_Lanca402SemDeltas()
    {
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"delta\":{\"content\":\"The account behind \"}}]}\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"this API key doesn't have enough credits. Please top up.\"}}]}\n" +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n" +
            "data: [DONE]\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var deltas = new List<string>();
        var ex = await Assert.ThrowsAsync<ProviderHttpException>(async () =>
            await NewService().CompleteWithToolsStreamingAsync(
                Req("g", connection: "openai"),
                (d, _) => { deltas.Add(d); return Task.CompletedTask; }));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.StatusCode, Is.EqualTo(HttpStatusCode.PaymentRequired));
            Assert.That(deltas, Is.Empty);
        }
    }

    // Resposta curta real (<512 chars) sem marcador: segura até o fim,
    // mas libera tudo intacto no veredito.
    [Test]
    public async Task Stream_ConteudoCurtoReal_DeltasLiberadosIntactos()
    {
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"delta\":{\"content\":\"Olá, \"}}]}\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"mundo!\"}}]}\n" +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n" +
            "data: [DONE]\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var deltas = new List<string>();
        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("g", connection: "openai"),
            (d, _) => { deltas.Add(d); return Task.CompletedTask; });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result!.Content, Is.EqualTo("Olá, mundo!"));
            Assert.That(deltas, Is.EqualTo(OlMundoArray));
        }
    }

    // Prosa longa: ao passar do teto de 512 chars o portão libera na
    // hora — o stream não fica retido até o final.
    [Test]
    public async Task Stream_RespostaLonga_LiberaAposTeto()
    {
        var longText = new string('a', 600);
        _routes["/chat/completions"] = (200,
            $"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{longText}\"}}}}]}}\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"fim\"}}]}\n" +
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n" +
            "data: [DONE]\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var deltas = new List<string>();
        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("g", connection: "openai"),
            (d, _) => { deltas.Add(d); return Task.CompletedTask; });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result!.Content, Is.EqualTo(longText + "fim"));
            Assert.That(deltas, Is.EqualTo(new[] { longText, "fim" }));
        }
    }

    // Usage>0 reportado pelo upstream: mesmo com a frase no conteúdo,
    // tokens reais significam geração genuína → libera (parity OmniRoute).
    // Um marcador isolado (só "enough credits", sem ação de billing) não
    // é aviso forte — segue o gate de usage.
    [Test]
    public async Task Stream_Fake200Frase_ComUsagePositivo_Libera()
    {
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"delta\":{\"content\":\"You don't have enough credits on trial.\"}}]}\n" +
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":8,\"completion_tokens\":12}}\n" +
            "data: [DONE]\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var deltas = new List<string>();
        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("g", connection: "openai"),
            (d, _) => { deltas.Add(d); return Task.CompletedTask; });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result!.Content, Does.Contain("enough credits"));
            Assert.That(deltas, Has.Count.EqualTo(1));
        }
    }

    // Regressão (chat 9ead0a1f): Pollinations devolve o aviso de "sem
    // créditos" COM usage reportado — aviso FORTE (crédito + ação de
    // billing) curto vence o usage → 402 e a cadeia avança.
    [Test]
    public async Task Complete_Fake200_AvisoForteComUsage_Lanca402()
    {
        _routes["/chat/completions"] = (200,
            "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":" +
            "\"The account behind this API key doesn't have enough credits. " +
            "Please top up or complete a quest, then try again.\"}," +
            "\"finish_reason\":\"stop\"}]," +
            "\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":30}}", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var ex = await Assert.ThrowsAsync<ProviderHttpException>(async () =>
            await NewService().CompleteAsync(Req("g", connection: "openai")));
        Assert.That(ex!.StatusCode, Is.EqualTo(HttpStatusCode.PaymentRequired));
    }

    // Streaming idem: aviso forte + usage>0 → 402 e nenhum delta sai —
    // usage>0 não libera quando o prefixo já é suspeito.
    [Test]
    public async Task Stream_Fake200_AvisoForteComUsage_Lanca402SemDeltas()
    {
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"delta\":{\"content\":\"The account behind \"}}]}\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"this API key doesn't have enough credits. Please top up or complete a quest.\"}}]}\n" +
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":8,\"completion_tokens\":25}}\n" +
            "data: [DONE]\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var deltas = new List<string>();
        var ex = await Assert.ThrowsAsync<ProviderHttpException>(async () =>
            await NewService().CompleteWithToolsStreamingAsync(
                Req("g", connection: "openai"),
                (d, _) => { deltas.Add(d); return Task.CompletedTask; }));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.StatusCode, Is.EqualTo(HttpStatusCode.PaymentRequired));
            Assert.That(deltas, Is.Empty);
        }
    }

    // Anti-falso-positivo do aviso forte: prosa LONGA (>640) com os dois
    // marcadores + usage segue liberando — só resposta curta perde o
    // gate de usage.
    [Test]
    public async Task Stream_ProsaLongaComAmbosMarcadores_LiberaComUsage()
    {
        var prosa = "You don't have enough credits to run this example, "
            + "so first top up the sandbox account. " + new string('x', 600);
        _routes["/chat/completions"] = (200,
            $"data: {{\"choices\":[{{\"delta\":{{\"content\":\"{prosa}\"}}}}]}}\n" +
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":8,\"completion_tokens\":80}}\n" +
            "data: [DONE]\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var deltas = new List<string>();
        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("g", connection: "openai"),
            (d, _) => { deltas.Add(d); return Task.CompletedTask; });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result!.Content, Is.EqualTo(prosa));
            Assert.That(deltas, Is.Not.Empty);
        }
    }

    // ---------------- Conexões tipadas (anthropic / google) ----------------

    private Task SetProvidersAsync(params ProviderConnection[] providers) =>
        _config.SetAsync("connections", new ConnectionsConfig([], [], [], Providers: providers));

    [Test]
    public async Task ListModels_Anthropic_ListaNativoComHeaders()
    {
        _routes["/v1/models"] = (200,
            "{\"data\":[{\"id\":\"claude-3-5-sonnet-20241022\",\"display_name\":\"Claude 3.5 Sonnet\"}," +
            "{\"id\":\"claude-3-haiku-20240307\"}]}", 0);
        await SetProvidersAsync(new ProviderConnection("anthropic", _mockUrl, "sk-ant-test"));

        var models = await NewService().ListModelsAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(models, Has.Count.EqualTo(2));
            Assert.That(models[0].Id, Is.EqualTo("claude-3-5-sonnet-20241022"));
            Assert.That(models[0].Name, Is.EqualTo("Claude 3.5 Sonnet"));
            Assert.That(models[0].Provider, Is.EqualTo("anthropic"));
            Assert.That(models[1].Name, Is.EqualTo("claude-3-haiku-20240307"));
        }
        var req = _requests.Single(r => r.Path == "/v1/models");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(req.XApiKey, Is.EqualTo("sk-ant-test"));
            Assert.That(req.AnthropicVersion, Is.EqualTo("2023-06-01"));
            Assert.That(req.Authorization, Is.Null);
        }
    }

    [Test]
    public async Task ListModels_Google_ListaNativoStripPrefix()
    {
        _routes["/models"] = (200,
            "{\"models\":[{\"name\":\"models/gemini-2.0-flash\",\"displayName\":\"Gemini 2.0 Flash\"}," +
            "{\"name\":\"models/gemini-1.5-pro\"}]}", 0);
        await SetProvidersAsync(new ProviderConnection("google", _mockUrl, "gk-test"));

        var models = await NewService().ListModelsAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(models, Has.Count.EqualTo(2));
            Assert.That(models[0].Id, Is.EqualTo("gemini-2.0-flash"));
            Assert.That(models[0].Name, Is.EqualTo("Gemini 2.0 Flash"));
            Assert.That(models[0].Provider, Is.EqualTo("google"));
        }
        var req = _requests.Single(r => r.Path == "/models");
        Assert.That(req.XGoogApiKey, Is.EqualTo("gk-test"));
    }

    [Test]
    public async Task ListModelsForConnection_AnanthropicEGoogle()
    {
        _routes["/v1/models"] = (200, "{\"data\":[{\"id\":\"c1\"}]}", 0);
        _routes["/models"] = (200, "{\"models\":[{\"name\":\"models/g1\"}]}", 0);
        await SetProvidersAsync(
            new ProviderConnection("anthropic", _mockUrl, "k1"),
            new ProviderConnection("google", _mockUrl, "k2"));

        var service = NewService();
        var anthropic = await service.ListModelsForConnectionAsync("anthropic", 0);
        var google = await service.ListModelsForConnectionAsync("google", 0);
        var outOfRange = await service.ListModelsForConnectionAsync("google", 5);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(anthropic.Select(m => m.Id), Is.EqualTo(C1Array));
            Assert.That(google.Select(m => m.Id), Is.EqualTo(G1Array));
            Assert.That(outOfRange, Is.Empty);
        }
    }

    [Test]
    public async Task ListModels_TypedProvider_SemKeyNaoChama()
    {
        await SetProvidersAsync(new ProviderConnection("anthropic", _mockUrl, null));

        var models = await NewService().ListModelsAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(models, Is.Empty);
            Assert.That(_requests, Is.Empty);
        }
    }

    [Test]
    public async Task Complete_AutoResolve_ModeloAnthropic_VaiParaMessages()
    {
        _routes["/v1/models"] = (200, "{\"data\":[{\"id\":\"claude-x\"}]}", 0);
        _routes["/v1/messages"] = (200,
            "{\"content\":[{\"type\":\"text\",\"text\":\"resposta claude\"}]}", 0);
        await SetProvidersAsync(new ProviderConnection("anthropic", _mockUrl, "k"));

        var result = await NewService().CompleteWithToolsAsync(Req("claude-x"));

        Assert.That(result.Content, Is.EqualTo("resposta claude"));
        var req = _requests.Single(r => r.Path == "/v1/messages");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(req.XApiKey, Is.EqualTo("k"));
            Assert.That(req.AnthropicVersion, Is.EqualTo("2023-06-01"));
        }
        var body = JsonNode.Parse(req.Body)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(body["model"]!.GetValue<string>(), Is.EqualTo("claude-x"));
            Assert.That(body["max_tokens"]!.GetValue<int>(), Is.EqualTo(4096));
            Assert.That(body["stream"]!.GetValue<bool>(), Is.False);
        }
    }

    [Test]
    public async Task CompleteAnthropic_Payload_SystemTopLevelEToolResult()
    {
        _routes["/v1/messages"] = (200,
            "{\"content\":[{\"type\":\"text\",\"text\":\"ok\"}," +
            "{\"type\":\"tool_use\",\"id\":\"tu_1\",\"name\":\"get_time\",\"input\":{\"tz\":\"UTC\"}}]}", 0);
        await SetProvidersAsync(new ProviderConnection("anthropic", _mockUrl, "k"));

        var toolCalls = "[{\"id\":\"tu_0\",\"type\":\"function\",\"function\":" +
            "{\"name\":\"get_time\",\"arguments\":\"{\\\"tz\\\":\\\"UTC\\\"}\"}}]";
        var tools = new[] { JsonDocument.Parse(
            "{\"type\":\"function\",\"function\":{\"name\":\"get_time\",\"description\":\"hora\"," +
            "\"parameters\":{\"type\":\"object\",\"properties\":{\"tz\":{\"type\":\"string\"}}}}}").RootElement };
        var request = new ChatCompletionRequest(
            "claude",
            [
                new ChatCompletionMessage("system", "seja direto"),
                new ChatCompletionMessage("user", "que horas?"),
                new ChatCompletionMessage("assistant", "vou ver", ToolCallsJson: toolCalls),
                new ChatCompletionMessage("tool", "12:00", ToolCallId: "tu_0"),
                new ChatCompletionMessage("tool", "UTC", ToolCallId: "tu_0"),
            ],
            Stream: false,
            Connection: "anthropic",
            Tools: tools);

        var result = await NewService().CompleteWithToolsAsync(request);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Content, Is.EqualTo("ok"));
            Assert.That(result.ToolCalls, Has.Count.EqualTo(1));
            Assert.That(result.ToolCalls[0].Id, Is.EqualTo("tu_1"));
            Assert.That(result.ToolCalls[0].ArgumentsJson, Is.EqualTo("{\"tz\":\"UTC\"}"));
            Assert.That(result.ToolCallsJson, Does.Contain("\"name\":\"get_time\""));
        }

        var body = JsonNode.Parse(_requests.Single(r => r.Path == "/v1/messages").Body)!;
        var messages = body["messages"]!.AsArray();
        using (Assert.EnterMultipleScope())
        {
            // SPEC-20261103-agent-prompt-cache RF-002: system é array de blocos.
            Assert.That(body["system"]!.AsArray()[0]!["text"]!.GetValue<string>(),
                Is.EqualTo("seja direto"));
            // system fora das messages; tool_calls -> blocos tool_use; tools -> input_schema.
            Assert.That(messages.Select(m => m!["role"]!.GetValue<string>()),
                Is.EqualTo(UserAssistantUserArray));
            Assert.That(messages[1]!["content"]!.AsArray()[1]!["type"]!.GetValue<string>(),
                Is.EqualTo("tool_use"));
            Assert.That(messages[1]!["content"]!.AsArray()[1]!["input"]!["tz"]!.GetValue<string>(),
                Is.EqualTo("UTC"));
            // Dois tool results consecutivos agrupados numa única mensagem user.
            Assert.That(messages[2]!["content"]!.AsArray(), Has.Count.EqualTo(2));
            Assert.That(messages[2]!["content"]!.AsArray()[0]!["type"]!.GetValue<string>(),
                Is.EqualTo("tool_result"));
            Assert.That(body["tools"]!.AsArray()[0]!["input_schema"]!["properties"]!["tz"],
                Is.Not.Null);
            Assert.That(body["tools"]!.AsArray()[0]!["description"]!.GetValue<string>(),
                Is.EqualTo("hora"));
        }
    }

    [Test]
    public async Task StreamAnthropic_TextoViraChunkOpenAi()
    {
        _routes["/v1/messages"] = (200,
            "event: content_block_delta\n" +
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"oi\"}}\n\n" +
            "event: content_block_delta\n" +
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\" mundo\"}}\n\n" +
            "event: message_stop\n" +
            "data: {\"type\":\"message_stop\"}\n\n", 0);
        await SetProvidersAsync(new ProviderConnection("anthropic", _mockUrl, "k"));

        var lines = await DrainAsync(NewService().StreamCompletionAsync(
            Req("claude", connection: "anthropic")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lines[0], Does.Contain("\"content\":\"oi\""));
            Assert.That(lines[1], Does.Contain("\"content\":\" mundo\""));
            Assert.That(lines[^1], Is.EqualTo("data: [DONE]"));
        }
        var body = JsonNode.Parse(_requests.Single(r => r.Path == "/v1/messages").Body)!;
        Assert.That(body["stream"]!.GetValue<bool>(), Is.True);
    }

    [Test]
    public async Task StreamAnthropicTools_ToolUseAcumulado()
    {
        _routes["/v1/messages"] = (200,
            "event: content_block_delta\n" +
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"vou chamar\"}}\n\n" +
            "event: content_block_start\n" +
            "data: {\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"tool_use\",\"id\":\"tu_9\",\"name\":\"get_time\"}}\n\n" +
            "event: content_block_delta\n" +
            "data: {\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"tz\\\":\"}}\n\n" +
            "event: content_block_delta\n" +
            "data: {\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"\\\"UTC\\\"}\"}}\n\n" +
            "event: content_block_stop\n" +
            "data: {\"type\":\"content_block_stop\",\"index\":1}\n\n" +
            "event: message_stop\n" +
            "data: {\"type\":\"message_stop\"}\n\n", 0);
        await SetProvidersAsync(new ProviderConnection("anthropic", _mockUrl, "k"));

        var deltas = new List<string>();
        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("claude", connection: "anthropic"),
            (d, _) => { deltas.Add(d); return Task.CompletedTask; });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.Not.Null);
            Assert.That(result!.Content, Is.EqualTo("vou chamar"));
            Assert.That(deltas, Is.EqualTo(VouChamarArray));
            Assert.That(result.ToolCalls, Has.Count.EqualTo(1));
            Assert.That(result.ToolCalls[0].Id, Is.EqualTo("tu_9"));
            Assert.That(result.ToolCalls[0].Name, Is.EqualTo("get_time"));
            Assert.That(result.ToolCalls[0].ArgumentsJson, Is.EqualTo("{\"tz\":\"UTC\"}"));
            Assert.That(result.ToolCallsJson, Does.Contain("\"id\":\"tu_9\""));
        }
    }

    [Test]
    public async Task CompleteAnthropic_Params_Whitelist()
    {
        _routes["/v1/messages"] = (200, "{\"content\":[{\"type\":\"text\",\"text\":\"x\"}]}", 0);
        await SetProvidersAsync(new ProviderConnection("anthropic", _mockUrl, "k"));
        var request = new ChatCompletionRequest(
            "claude",
            [new ChatCompletionMessage("user", "oi")],
            Stream: false,
            Connection: "anthropic",
            Params: new Dictionary<string, object>
            {
                ["max_tokens"] = 128,
                ["temperature"] = 0.5,
                ["stop"] = "FIM",
                ["frequency_penalty"] = 0.9, // não existe na Messages API — descartado
            });

        await NewService().CompleteAsync(request);

        var body = JsonNode.Parse(_requests.Single(r => r.Path == "/v1/messages").Body)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(body["max_tokens"]!.GetValue<int>(), Is.EqualTo(128));
            Assert.That(body["temperature"]!.GetValue<double>(), Is.EqualTo(0.5));
            Assert.That(body["stop_sequences"]!.AsArray()[0]!.GetValue<string>(), Is.EqualTo("FIM"));
            Assert.That(body["frequency_penalty"], Is.Null);
        }
    }

    [Test]
    public async Task CompleteGoogle_Payload_ModelRolesEFunctionResponse()
    {
        _routes["/models/gemini-2.0-flash:generateContent"] = (200,
            "{\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"certo\"}," +
            "{\"functionCall\":{\"name\":\"get_time\",\"args\":{\"tz\":\"UTC\"}}}]}}]}", 0);
        await SetProvidersAsync(new ProviderConnection("google", _mockUrl, "gk"));

        var toolCalls = "[{\"id\":\"c1\",\"type\":\"function\",\"function\":" +
            "{\"name\":\"get_time\",\"arguments\":\"{\\\"tz\\\":\\\"UTC\\\"}\"}}]";
        var tools = new[] { JsonDocument.Parse(
            "{\"type\":\"function\",\"function\":{\"name\":\"get_time\",\"description\":\"hora\"," +
            "\"parameters\":{\"type\":\"object\",\"properties\":{\"tz\":{\"type\":\"string\"}}}}}").RootElement };
        var request = new ChatCompletionRequest(
            "gemini-2.0-flash",
            [
                new ChatCompletionMessage("system", "seja breve"),
                new ChatCompletionMessage("user", "horas?"),
                new ChatCompletionMessage("assistant", "", ToolCallsJson: toolCalls),
                new ChatCompletionMessage("tool", "12:00", ToolCallId: "c1"),
            ],
            Stream: false,
            Connection: "google",
            Tools: tools,
            Params: new Dictionary<string, object> { ["max_tokens"] = 64 });

        var result = await NewService().CompleteWithToolsAsync(request);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Content, Is.EqualTo("certo"));
            Assert.That(result.ToolCalls, Has.Count.EqualTo(1));
            Assert.That(result.ToolCalls[0].Name, Is.EqualTo("get_time"));
            Assert.That(result.ToolCalls[0].ArgumentsJson, Is.EqualTo("{\"tz\":\"UTC\"}"));
        }

        var req = _requests.Single(r => r.Path == "/models/gemini-2.0-flash:generateContent");
        Assert.That(req.XGoogApiKey, Is.EqualTo("gk"));
        var body = JsonNode.Parse(req.Body)!;
        var contents = body["contents"]!.AsArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(body["systemInstruction"]!["parts"]![0]!["text"]!.GetValue<string>(),
                Is.EqualTo("seja breve"));
            Assert.That(contents.Select(c => c!["role"]!.GetValue<string>()),
                Is.EqualTo(UserModelUserArray));
            Assert.That(contents[1]!["parts"]!.AsArray()[0]!["functionCall"]!["name"]!.GetValue<string>(),
                Is.EqualTo("get_time"));
            // functionResponse resolve o nome pelo id registrado nos tool_calls.
            Assert.That(contents[2]!["parts"]!.AsArray()[0]!["functionResponse"]!["name"]!.GetValue<string>(),
                Is.EqualTo("get_time"));
            Assert.That(contents[2]!["parts"]!.AsArray()[0]!["functionResponse"]!["response"]!["result"]!.GetValue<string>(),
                Is.EqualTo("12:00"));
            Assert.That(body["tools"]!.AsArray()[0]!["functionDeclarations"]!.AsArray()[0]!["name"]!.GetValue<string>(),
                Is.EqualTo("get_time"));
            Assert.That(body["generationConfig"]!["maxOutputTokens"]!.GetValue<int>(), Is.EqualTo(64));
        }
    }

    [Test]
    public async Task StreamGoogle_TextoEFunctionCall()
    {
        _routes["/models/g1:streamGenerateContent"] = (200,
            "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"vou\"}]}}]}\n\n" +
            "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\" ver\"}]}}]}\n\n" +
            "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"functionCall\":{\"name\":\"f\",\"args\":{\"a\":1}}}]}}]}\n\n", 0);
        await SetProvidersAsync(new ProviderConnection("google", _mockUrl, "gk"));

        var deltas = new List<string>();
        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("g1", connection: "google"),
            (d, _) => { deltas.Add(d); return Task.CompletedTask; });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result!.Content, Is.EqualTo("vou ver"));
            Assert.That(deltas, Is.EqualTo(VouVerArray));
            Assert.That(result.ToolCalls, Has.Count.EqualTo(1));
            Assert.That(result.ToolCalls[0].Name, Is.EqualTo("f"));
            Assert.That(result.ToolCalls[0].ArgumentsJson, Is.EqualTo("{\"a\":1}"));
        }
    }

    [Test]
    public async Task Resolve_AutoResolve_ModeloOllama_GanhaDeOpenAi()
    {
        // Mesmo id exposto por ollama e anthropic: precedência ollama primeiro.
        _routes["/api/tags"] = (200, "{\"models\":[{\"model\":\"m1\",\"name\":\"m1\"}]}", 0);
        _routes["/v1/models"] = (200, "{\"data\":[{\"id\":\"m1\"}]}", 0);
        _routes["/api/chat"] = (200, "{\"message\":{\"content\":\"ok ollama\"},\"done\":true}", 0);
        await _config.SetAsync("connections", new ConnectionsConfig(
            [_mockUrl], [], [],
            Providers: [new ProviderConnection("anthropic", _mockUrl, "k")]));

        var content = await NewService().CompleteAsync(Req("m1"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(content, Is.EqualTo("ok ollama"));
            Assert.That(_requests.Any(r => r.Path == "/api/chat"), Is.True);
        }
    }


    [Test]
    public async Task StreamGoogle_TextoPuro_ChunksFormatoOpenAi()
    {
        _routes["/models/g1:streamGenerateContent"] = (200,
            "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"oi\"}]}}]}\n\n" +
            "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\" la\"}]}}]}\n\n" +
            "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[]}}]}\n\n", 0);
        await SetProvidersAsync(new ProviderConnection("google", _mockUrl, "gk"));

        var lines = await DrainAsync(NewService().StreamCompletionAsync(
            Req("g1", connection: "google")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lines, Has.Count.EqualTo(3));
            Assert.That(lines[0], Does.Contain("\"delta\":{\"content\":\"oi\"}"));
            Assert.That(lines[1], Does.Contain("\"content\":\" la\""));
            Assert.That(lines[2], Is.EqualTo("data: [DONE]"));
        }
    }

    // ---- SPEC-20261013-chat-media-attachments RF-006: payload multimodal por provider ----

    [Test]
    public async Task CompleteOllama_MensagemComImagem_CampoImages()
    {
        _routes["/api/chat"] = (200, "{\"message\":{\"content\":\"ok\"},\"done\":true}", 0);
        await SetConnectionsAsync([_mockUrl], [], []);
        var b64 = Convert.ToBase64String([1, 2, 3, 4]);
        var request = new ChatCompletionRequest(
            "m1",
            [new ChatCompletionMessage("user", "olha",
                Images: [new ChatImageData("image/png", b64)])],
            Stream: false,
            Connection: "ollama");

        await NewService().CompleteAsync(request);

        var body = JsonNode.Parse(_requests.Single(r => r.Path == "/api/chat").Body)!;
        var msg = body["messages"]!.AsArray()[0]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(msg["content"]!.GetValue<string>(), Is.EqualTo("olha"));
            Assert.That(msg["images"]!.AsArray()[0]!.GetValue<string>(), Is.EqualTo(b64));
        }
    }

    [Test]
    public async Task CompleteOpenAi_MensagemComImagem_ContentComImageUrl()
    {
        _routes["/chat/completions"] = (200,
            "{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);
        var request = new ChatCompletionRequest(
            "m1",
            [new ChatCompletionMessage("user", "olha",
                Images: [new ChatImageData("image/png", "QUJD")])],
            Stream: false,
            Connection: "openai");

        await NewService().CompleteAsync(request);

        var body = JsonNode.Parse(_requests.Single(r => r.Path == "/chat/completions").Body)!;
        var content = body["messages"]!.AsArray()[0]!["content"]!.AsArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(content[0]!["type"]!.GetValue<string>(), Is.EqualTo("text"));
            Assert.That(content[0]!["text"]!.GetValue<string>(), Is.EqualTo("olha"));
            Assert.That(content[1]!["type"]!.GetValue<string>(), Is.EqualTo("image_url"));
            Assert.That(content[1]!["image_url"]!["url"]!.GetValue<string>(),
                Is.EqualTo("data:image/png;base64,QUJD"));
        }
    }

    [Test]
    public async Task CompleteAnthropic_MensagemComImagem_BlocoImageBase64()
    {
        _routes["/v1/messages"] = (200, "{\"content\":[{\"type\":\"text\",\"text\":\"ok\"}]}", 0);
        await SetProvidersAsync(new ProviderConnection("anthropic", _mockUrl, "k"));
        var request = new ChatCompletionRequest(
            "claude",
            [new ChatCompletionMessage("user", "olha",
                Images: [new ChatImageData("image/png", "QUJD")])],
            Stream: false,
            Connection: "anthropic");

        await NewService().CompleteAsync(request);

        var body = JsonNode.Parse(_requests.Single(r => r.Path == "/v1/messages").Body)!;
        var content = body["messages"]!.AsArray()[0]!["content"]!.AsArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(content[0]!["type"]!.GetValue<string>(), Is.EqualTo("text"));
            Assert.That(content[1]!["type"]!.GetValue<string>(), Is.EqualTo("image"));
            Assert.That(content[1]!["source"]!["type"]!.GetValue<string>(), Is.EqualTo("base64"));
            Assert.That(content[1]!["source"]!["media_type"]!.GetValue<string>(), Is.EqualTo("image/png"));
            Assert.That(content[1]!["source"]!["data"]!.GetValue<string>(), Is.EqualTo("QUJD"));
        }
    }

    [Test]
    public async Task CompleteOllama_MensagemSemImagem_ContentStringSemImages()
    {
        _routes["/api/chat"] = (200, "{\"message\":{\"content\":\"ok\"},\"done\":true}", 0);
        await SetConnectionsAsync([_mockUrl], [], []);

        await NewService().CompleteAsync(Req("m1"));

        var body = JsonNode.Parse(_requests.Single(r => r.Path == "/api/chat").Body)!;
        var msg = body["messages"]!.AsArray()[0]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(msg["content"]!.GetValue<string>(), Is.EqualTo("oi"));
            Assert.That(msg["images"], Is.Null);
        }
    }

    // ---- SPEC-20261015-chat-thinking-stream: reasoning/thinking por provider ----

    [Test]
    public async Task StreamOpenAiTools_ReasoningVariants_ViramOnReasoning()
    {
        // RF-001: gateways OpenAI-compatíveis emitem reasoning em 3 formatos —
        // reasoning_content (deepseek/qwen), reasoning (openrouter/gpt-oss) e
        // reasoning_details[] (openrouter detalhado). Todos viram onReasoning;
        // nunca se misturam ao content.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"pensando \"}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning\":\"mais \"}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_details\":[{\"type\":\"reasoning.text\",\"text\":\"detalhe \"}]}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"resp\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var deltas = new List<string>();
        var reasoning = new List<string>();
        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"),
            (d, _) => { deltas.Add(d); return Task.CompletedTask; },
            (r, _) => { reasoning.Add(r); return Task.CompletedTask; });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reasoning, Is.EqualTo(PensandoMaisDetalheArray));
            Assert.That(deltas, Is.EqualTo(RespArray));
            Assert.That(result!.Content, Is.EqualTo("resp"));
        }
    }

    [Test]
    public async Task StreamOpenAiTools_RespostaNaoSSE_ReasoningBuffered()
    {
        // Endpoint que ignora stream:true e devolve JSON: o reasoning da
        // mensagem buffered ainda deve sair no ProviderCompletion.Reasoning.
        _routes["/chat/completions"] = (200,
            "{\"choices\":[{\"message\":{\"content\":\"resp\",\"reasoning_content\":\"pensei\"}}]}", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"), null, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result!.Content, Is.EqualTo("resp"));
            Assert.That(result.Reasoning, Is.EqualTo("pensei"));
        }
    }

    [Test]
    public async Task StreamAnthropicTools_ThinkingDelta_ViraOnReasoning()
    {
        // RF-001: thinking_delta → onReasoning; signature_delta é ignorada
        // silenciosamente (metadado criptográfico, não texto).
        _routes["/v1/messages"] = (200,
            "event: content_block_delta\n" +
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"hmm \"}}\n\n" +
            "event: content_block_delta\n" +
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"signature_delta\",\"signature\":\"sig\"}}\n\n" +
            "event: content_block_delta\n" +
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"oi\"}}\n\n" +
            "event: message_stop\n" +
            "data: {\"type\":\"message_stop\"}\n\n", 0);
        await SetProvidersAsync(new ProviderConnection("anthropic", _mockUrl, "k"));

        var deltas = new List<string>();
        var reasoning = new List<string>();
        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("claude", connection: "anthropic"),
            (d, _) => { deltas.Add(d); return Task.CompletedTask; },
            (r, _) => { reasoning.Add(r); return Task.CompletedTask; });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reasoning, Is.EqualTo(HmmArray2));
            Assert.That(deltas, Is.EqualTo(OiArray));
            Assert.That(result!.Content, Is.EqualTo("oi"));
        }
    }

    [Test]
    public async Task StreamGoogleTools_ThoughtPart_ViraOnReasoning()
    {
        // RF-001: parts com thought:true são a cadeia de pensamento do
        // Gemini — hoje vazam para o content; devem ir para onReasoning.
        _routes["/models/g1:streamGenerateContent"] = (200,
            "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"pensando \",\"thought\":true}]}}]}\n\n" +
            "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"oi\"}]}}]}\n\n", 0);
        await SetProvidersAsync(new ProviderConnection("google", _mockUrl, "gk"));

        var deltas = new List<string>();
        var reasoning = new List<string>();
        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("g1", connection: "google"),
            (d, _) => { deltas.Add(d); return Task.CompletedTask; },
            (r, _) => { reasoning.Add(r); return Task.CompletedTask; });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reasoning, Is.EqualTo(PensandoArray));
            Assert.That(deltas, Is.EqualTo(OiArray));
            Assert.That(result!.Content, Is.EqualTo("oi"));
        }
    }

    [Test]
    public async Task StreamOllamaTools_Thinking_ViraOnReasoning()
    {
        // RF-001: Ollama (modelos think) emite message.thinking separado
        // de message.content na mesma linha NDJSON.
        _routes["/api/chat"] = (200,
            "{\"message\":{\"role\":\"assistant\",\"thinking\":\"hmm \",\"content\":\"\"},\"done\":false}\n" +
            "{\"message\":{\"role\":\"assistant\",\"content\":\"oi\"},\"done\":true}\n", 0);
        await SetConnectionsAsync([_mockUrl], [], []);

        var deltas = new List<string>();
        var reasoning = new List<string>();
        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "ollama"),
            (d, _) => { deltas.Add(d); return Task.CompletedTask; },
            (r, _) => { reasoning.Add(r); return Task.CompletedTask; });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reasoning, Is.EqualTo(HmmArray2));
            Assert.That(deltas, Is.EqualTo(OiArray));
            Assert.That(result!.Content, Is.EqualTo("oi"));
        }
    }

    [Test]
    public async Task StreamAnthropic_ThinkingDelta_ViraReasoningChunk()
    {
        // RF-002 (caminho sem tools): thinking_delta vira delta.reasoning
        // no chunk OpenAI normalizado; signature_delta é ignorada.
        _routes["/v1/messages"] = (200,
            "event: content_block_delta\n" +
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"hmm \"}}\n\n" +
            "event: content_block_delta\n" +
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"signature_delta\",\"signature\":\"sig\"}}\n\n" +
            "event: content_block_delta\n" +
            "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"oi\"}}\n\n" +
            "event: message_stop\n" +
            "data: {\"type\":\"message_stop\"}\n\n", 0);
        await SetProvidersAsync(new ProviderConnection("anthropic", _mockUrl, "k"));

        var lines = await DrainAsync(NewService().StreamCompletionAsync(
            Req("claude", connection: "anthropic")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lines[0], Does.Contain("\"reasoning\":\"hmm \""));
            Assert.That(lines[1], Does.Contain("\"content\":\"oi\""));
            Assert.That(lines[^1], Is.EqualTo("data: [DONE]"));
            Assert.That(lines, Has.Count.EqualTo(3));
        }
    }

    [Test]
    public async Task StreamGoogle_ThoughtPart_ViraReasoningChunk()
    {
        // RF-002 (sem tools): part thought:true vira delta.reasoning.
        _routes["/models/g1:streamGenerateContent"] = (200,
            "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"pensando \",\"thought\":true}]}}]}\n\n" +
            "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"oi\"}]}}]}\n\n", 0);
        await SetProvidersAsync(new ProviderConnection("google", _mockUrl, "gk"));

        var lines = await DrainAsync(NewService().StreamCompletionAsync(
            Req("g1", connection: "google")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lines[0], Does.Contain("\"reasoning\":\"pensando \""));
            Assert.That(lines[1], Does.Contain("\"content\":\"oi\""));
            Assert.That(lines[^1], Is.EqualTo("data: [DONE]"));
        }
    }

    [Test]
    public async Task StreamOllama_Thinking_ViraReasoningChunk()
    {
        // RF-002 (sem tools): message.thinking vira delta.reasoning no
        // chunk traduzido — content vazio não gera lixo.
        _routes["/api/chat"] = (200,
            "{\"message\":{\"role\":\"assistant\",\"thinking\":\"hmm \",\"content\":\"\"},\"done\":false}\n" +
            "{\"message\":{\"role\":\"assistant\",\"content\":\"oi\"},\"done\":true}\n", 0);
        await SetConnectionsAsync([_mockUrl], [], []);

        var lines = await DrainAsync(NewService().StreamCompletionAsync(Req("m1")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lines[0], Does.Contain("\"reasoning\":\"hmm \""));
            Assert.That(lines[1], Does.Contain("\"content\":\"oi\""));
            Assert.That(lines[^1], Is.EqualTo("data: [DONE]"));
        }
    }

    [Test]
    public async Task StreamOpenAi_ReasoningContent_PassaCruParaOCliente()
    {
        // RF-002 (sem tools, OpenAI-compatível): o pass-through repassa as
        // linhas cruas — o campo nativo do provider chega intacto ao
        // cliente, que faz o mapping (ChatStreamService).
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"hmm\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"oi\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var lines = await DrainAsync(NewService().StreamCompletionAsync(
            Req("m1", connection: "openai")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lines[0], Does.Contain("reasoning_content"));
            Assert.That(lines[1], Does.Contain("\"content\":\"oi\""));
        }
    }

    [Test]
    public async Task CompleteGoogle_ThoughtPart_SaiDoContent()
    {
        // Buffered: part thought:true ia parar no Content (vazamento do
        // raciocínio interno na resposta persistida) — agora vai para
        // Reasoning e some do Content.
        _routes["/models/g1:generateContent"] = (200,
            "{\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[" +
            "{\"text\":\"pensando \",\"thought\":true},{\"text\":\"oi\"}]}}]}", 0);
        await SetProvidersAsync(new ProviderConnection("google", _mockUrl, "gk"));

        var result = await NewService().CompleteWithToolsAsync(
            Req("g1", connection: "google"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Content, Is.EqualTo("oi"));
            Assert.That(result.Reasoning, Is.EqualTo("pensando "));
        }
    }

    [Test]
    public async Task CompleteAnthropic_ThinkingBlock_ViraReasoning()
    {
        // Buffered: bloco content[type=thinking] vai para Reasoning, não
        // para o Content persistido.
        _routes["/v1/messages"] = (200,
            "{\"content\":[{\"type\":\"thinking\",\"thinking\":\"pensei \"}," +
            "{\"type\":\"text\",\"text\":\"oi\"}]}", 0);
        await SetProvidersAsync(new ProviderConnection("anthropic", _mockUrl, "k"));

        var result = await NewService().CompleteWithToolsAsync(
            Req("claude", connection: "anthropic"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Content, Is.EqualTo("oi"));
            Assert.That(result.Reasoning, Is.EqualTo("pensei "));
        }
    }

    // ---- DeepSeek DSML: tool calls entregues como markup no texto ----

    [Test]
    public async Task StreamOpenAiTools_DsmlNoReasoning_ViraToolCallSemVazar()
    {
        // DeepSeek via gateway compatível emite <｜DSML｜tool_calls> dentro
        // de reasoning_content em vez de delta.tool_calls — o filtro
        // converte em ProviderToolCall e o markup não vaza na UI.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"preciso ler \"}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"<｜DSML｜tool_calls><｜DSML｜invoke name=\\\"file_read\\\"><｜DSML｜parameter name=\\\"path\\\" string=\\\"true\\\">a.md</｜DSML｜parameter><｜DSML｜parameter name=\\\"offset\\\" string=\\\"false\\\">26</｜DSML｜parameter></｜DSML｜invoke>\"}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"</｜DSML｜tool_calls>\"}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var deltas = new List<string>();
        var reasoning = new List<string>();
        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"),
            (d, _) => { deltas.Add(d); return Task.CompletedTask; },
            (r, _) => { reasoning.Add(r); return Task.CompletedTask; });

        using (Assert.EnterMultipleScope())
        {
            var call = result!.ToolCalls.Single();
            Assert.That(call.Name, Is.EqualTo("file_read"));
            var args = JsonNode.Parse(call.ArgumentsJson)!;
            Assert.That(args["path"]!.GetValue<string>(), Is.EqualTo("a.md"));
            Assert.That(args["offset"]!.GetValue<int>(), Is.EqualTo(26));
            Assert.That(string.Concat(reasoning), Is.EqualTo("preciso ler "));
            Assert.That(deltas, Is.EqualTo(OkArray));
            // Echo no formato tool_calls p/ o modelo ver na próxima rodada.
            Assert.That(result.ToolCallsJson, Does.Contain("\"file_read\""));
        }
    }

    [Test]
    public async Task StreamOpenAiTools_DsmlQuebradoEntreChunks_AindaParseia()
    {
        // O marcador pode chegar partido no meio ("<｜DSML｜tool_" + "calls>")
        // — o filtro segura o sufixo suspeito até o bloco fechar.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"vou ler <｜DSML｜tool_\"}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"calls><｜DSML｜invoke name=\\\"search\\\"><｜DSML｜parameter name=\\\"q\\\" string=\\\"true\\\">x</｜DSML｜parameter></｜DSML｜invoke></｜DSML｜tool_calls> pronto\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var deltas = new List<string>();
        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"),
            (d, _) => { deltas.Add(d); return Task.CompletedTask; }, null);

        using (Assert.EnterMultipleScope())
        {
            var call = result!.ToolCalls.Single();
            Assert.That(call.Name, Is.EqualTo("search"));
            Assert.That(JsonNode.Parse(call.ArgumentsJson)!["q"]!.GetValue<string>(),
                Is.EqualTo("x"));
            Assert.That(result.Content, Is.EqualTo("vou ler  pronto"));
            Assert.That(string.Concat(deltas), Does.Not.Contain("DSML"));
        }
    }

    [Test]
    public async Task CompleteOpenAi_DsmlNoContentBuffered_ViraToolCall()
    {
        // Resposta buffered (endpoint ignorou stream): markup no content
        // também vira call e sai do texto persistido.
        _routes["/chat/completions"] = (200,
            "{\"choices\":[{\"message\":{\"content\":\"feito<｜DSML｜tool_calls>" +
            "<｜DSML｜invoke name=\\\"git_commit\\\"></｜DSML｜invoke>" +
            "</｜DSML｜tool_calls>\"}}]}", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var result = await NewService().CompleteWithToolsAsync(
            Req("m1", connection: "openai"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Content, Is.EqualTo("feito"),
                "markup DSML deve sair do texto persistido");
            var call = result.ToolCalls.Single();
            Assert.That(call.Name, Is.EqualTo("git_commit"),
                "invoke DSML buffered deve virar tool call estruturada");
            Assert.That(result.ToolCallsJson, Does.Contain("\"git_commit\""));
        }
    }

    [Test]
    public async Task StreamOpenAi_SemTools_DsmlNaoVazaNaUi()
    {
        // Caminho sem tools: markup nunca vira call (nada a executar), mas
        // também não pode poluir o texto do usuário nem o reasoning.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"delta\":{\"content\":\"lendo <｜DSML｜tool_calls><｜DSML｜invoke name=\\\"x\\\"></｜DSML｜invoke></｜DSML｜tool_calls>\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"pens<｜DSML｜tool_calls><｜DSML｜invoke name=\\\"y\\\"></｜DSML｜invoke></｜DSML｜tool_calls>ou\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var lines = await DrainAsync(NewService().StreamCompletionAsync(
            Req("m1", connection: "openai")));

        using (Assert.EnterMultipleScope())
        {
            var all = string.Concat(lines);
            Assert.That(all, Does.Not.Contain("DSML"));
            Assert.That(all, Does.Contain("lendo "));
            Assert.That(all, Does.Contain("pensou"));
            Assert.That(lines[^1], Is.EqualTo("data: [DONE]"));
        }
    }

    [Test]
    public async Task StreamOpenAiTools_DsmlParamJsonInvalido_ViraString()
    {
        // string="false" com valor não-JSON cai no fallback de texto em vez
        // de quebrar o parse do invoke.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"<｜DSML｜tool_calls><｜DSML｜invoke name=\\\"w\\\"><｜DSML｜parameter name=\\\"p\\\" string=\\\"false\\\">not[json</｜DSML｜parameter></｜DSML｜invoke></｜DSML｜tool_calls>\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"),
            (d, _) => Task.CompletedTask, null);

        var call = result!.ToolCalls.Single();
        Assert.That(
            JsonNode.Parse(call.ArgumentsJson)!["p"]!.GetValue<string>(),
            Is.EqualTo("not[json"));
    }

    [Test]
    public async Task StreamOpenAiTools_DsmlBlocoTruncado_SalvaInvokesCompletos()
    {
        // Stream morre no meio do bloco: invoke completo ainda vira call,
        // fragmento final é descartado sem vazar markup.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok <｜DSML｜tool_calls><｜DSML｜invoke name=\\\"a\\\"></｜DSML｜invoke><｜DSML｜invoke name=\\\"b\\\"\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var deltas = new List<string>();
        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"),
            (d, _) => { deltas.Add(d); return Task.CompletedTask; }, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result!.ToolCalls.Select(c => c.Name),
                Is.EqualTo(AArray));
            Assert.That(string.Concat(deltas), Is.EqualTo("ok "));
        }
    }

    [Test]
    public async Task StreamOpenAiTools_PrefixoDeMarcadorFalso_TextoPreservado()
    {
        // Texto que só parece marcador ("<｜DSML｜tool_x") é segurado um
        // chunk e depois liberado inteiro — nada é perdido.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"a <｜DSML｜tool_\"}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"x> b\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"),
            (d, _) => Task.CompletedTask, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result!.ToolCalls, Is.Empty);
            Assert.That(result.Content, Is.EqualTo("a <｜DSML｜tool_x> b"));
        }
    }

    [Test]
    public async Task StreamOpenAiTools_DsmlMultiplosInvokes_TodasViramCalls()
    {
        // Payload real observado: 3 invokes num único bloco.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"<｜DSML｜tool_calls>" +
            "<｜DSML｜invoke name=\\\"f1\\\"><｜DSML｜parameter name=\\\"p\\\" string=\\\"true\\\">a</｜DSML｜parameter></｜DSML｜invoke>" +
            "<｜DSML｜invoke name=\\\"f2\\\"></｜DSML｜invoke>" +
            "<｜DSML｜invoke name=\\\"f3\\\"><｜DSML｜parameter name=\\\"n\\\" string=\\\"false\\\">[1,2]</｜DSML｜parameter></｜DSML｜invoke>" +
            "</｜DSML｜tool_calls>\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"),
            (d, _) => Task.CompletedTask, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result!.ToolCalls.Select(c => c.Name),
                Is.EqualTo(F1F2F3Array));
            Assert.That(JsonNode.Parse(result.ToolCalls[2].ArgumentsJson)!["n"]!
                .AsArray(), Has.Count.EqualTo(2));
            Assert.That(result.ToolCalls.Select(c => c.Id),
                Is.EqualTo(Dsml0Dsml1Dsml2Array));
        }
    }

    // ---- DSML: variantes observadas em produção (chat a7ef2949) ----

    [Test]
    public async Task StreamOpenAiTools_DsmlFunctionCalls_ViraToolCallSemVazar()
    {
        // Produção (run a6ed008e, auto/deepseek): o bloco real emitido é
        // <｜DSML｜function_calls> — não "tool_calls", a única forma que o
        // filtro conhecia. Resultado: markup vazava no content persistido.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"vou ler <｜DSML｜function_calls><｜DSML｜invoke name=\\\"file_read\\\"><｜DSML｜parameter name=\\\"path\\\" string=\\\"true\\\">a.md</｜DSML｜parameter></｜DSML｜invoke></｜DSML｜function_calls> pronto\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var deltas = new List<string>();
        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"),
            (d, _) => { deltas.Add(d); return Task.CompletedTask; }, null);

        using (Assert.EnterMultipleScope())
        {
            var call = result!.ToolCalls.Single();
            Assert.That(call.Name, Is.EqualTo("file_read"));
            Assert.That(JsonNode.Parse(call.ArgumentsJson)!["path"]!
                .GetValue<string>(), Is.EqualTo("a.md"));
            Assert.That(result.Content, Is.EqualTo("vou ler  pronto"));
            Assert.That(string.Concat(deltas), Does.Not.Contain("DSML"));
        }
    }

    [Test]
    public async Task StreamOpenAiTools_DsmlPipesAscii_ViraToolCallSemVazar()
    {
        // Variante com pipes ASCII (produção, mesmo run): o bloco inteiro
        // chega com "|" no lugar de "｜" — marcador, invoke e parameter.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok <|DSML|function_calls><|DSML|invoke name=\\\"search\\\"><|DSML|parameter name=\\\"q\\\" string=\\\"true\\\">x</|DSML|parameter></|DSML|invoke></|DSML|function_calls>\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var deltas = new List<string>();
        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"),
            (d, _) => { deltas.Add(d); return Task.CompletedTask; }, null);

        using (Assert.EnterMultipleScope())
        {
            var call = result!.ToolCalls.Single();
            Assert.That(call.Name, Is.EqualTo("search"));
            Assert.That(JsonNode.Parse(call.ArgumentsJson)!["q"]!
                .GetValue<string>(), Is.EqualTo("x"));
            Assert.That(result.Content, Is.EqualTo("ok "));
            Assert.That(string.Concat(deltas), Does.Not.Contain("DSML"));
        }
    }

    [Test]
    public async Task StreamOpenAiTools_DsmlMarcadoresEspurios_InvokesConvertemEProsaSobrevive()
    {
        // Payload real de produção (chat a7ef2949, run a6ed008e — DeepSeek
        // via OmniRoute): o modelo repete o marcador de abertura SEM '>'
        // antes do invoke de verdade, mistura pipe ASCII e fecha em
        // function_calls. Ao final um marcador solto abre outro bloco
        // sem fechamento — a prosa depois dele não pode ser perdida.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Vou organizar:\\n\\n<｜DSML｜function_calls\\n\\n<｜DSML｜function_calls\\n\\n<|DSML|function_calls\\n<｜DSML｜invoke name=\\\"builtin_worktree_diff\\\"><｜DSML｜parameter name=\\\"run_id\\\" string=\\\"true\\\">r-1</｜DSML｜parameter></｜DSML｜invoke></｜DSML｜function_calls>\\n\\n<｜DSML｜function_calls\\n\\nTo address the tasks, I will proceed:\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var deltas = new List<string>();
        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"),
            (d, _) => { deltas.Add(d); return Task.CompletedTask; }, null);

        using (Assert.EnterMultipleScope())
        {
            var call = result!.ToolCalls.Single();
            Assert.That(call.Name, Is.EqualTo("builtin_worktree_diff"));
            Assert.That(JsonNode.Parse(call.ArgumentsJson)!["run_id"]!
                .GetValue<string>(), Is.EqualTo("r-1"));
            Assert.That(result.Content, Does.Contain("Vou organizar:"));
            Assert.That(result.Content,
                Does.Contain("To address the tasks, I will proceed:"));
            Assert.That(result.Content, Does.Not.Contain("DSML"));
            Assert.That(string.Concat(deltas), Is.EqualTo(result.Content));
        }
    }

    [Test]
    public async Task CompleteOpenAi_DsmlNoReasoningBuffered_ViraToolCall()
    {
        // Buffered: markup dentro de reasoning_content também é extraído.
        _routes["/chat/completions"] = (200,
            "{\"choices\":[{\"message\":{\"content\":\"oi\"," +
            "\"reasoning_content\":\"p<｜DSML｜tool_calls><｜DSML｜invoke name=\\\"r\\\"></｜DSML｜invoke></｜DSML｜tool_calls>e\"}}]}", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var result = await NewService().CompleteWithToolsAsync(
            Req("m1", connection: "openai"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ToolCalls.Single().Name, Is.EqualTo("r"));
            Assert.That(result.Reasoning, Is.EqualTo("pe"));
            Assert.That(result.Content, Is.EqualTo("oi"),
                "markup DSML deve sair do texto persistido");
        }
    }

    // ---- SSE idle watchdog + timeout explícito de request ----

    [Test]
    public async Task StreamOpenAiTools_SseSilencioso_WatchdogOciosidadeTimeout()
    {
        // Cenário do incidente de produção (chat a7ef2949): o gateway abre
        // o stream, entrega um delta e fica em silêncio absoluto. Sem o
        // watchdog de ociosidade (Providers:StreamIdleSeconds) o
        // ReadLineAsync pende até o caller desistir — a run parece travada.
        _routes["/chat/completions"] = (-1,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"oi\"}}]}\n\n",
            15000);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);
        var svc = NewService(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            { ["Providers:StreamIdleSeconds"] = "1" }).Build());

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.CatchAsync<TimeoutException>(async () =>
            await svc.CompleteWithToolsStreamingAsync(
                Req("m1", connection: "openai"),
                (d, _) => Task.CompletedTask, null));
        Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(12)),
            "o watchdog tem que disparar bem antes do mock abortar");
    }

    [Test]
    public async Task StreamOpenAiTools_HeadersPendentes_RequestTimeoutDispara()
    {
        // Provider aceita a conexão e nunca devolve headers —
        // Providers:RequestTimeoutSeconds delimita a fase de resposta
        // (sem depender do timeout implícito do HttpClient). O cancelamento
        // com ct íntegro é classificado como transporte morto: o método
        // devolve null e a camada de retry/reposição decide o próximo passo.
        _routes["/chat/completions"] = (200, "data: [DONE]\n\n", 15000);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);
        var svc = NewService(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            { ["Providers:RequestTimeoutSeconds"] = "1" }).Build());

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = await svc.CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"),
            (d, _) => Task.CompletedTask, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.Null,
                "timeout de request conta como transporte morto → null");
            Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(12)),
                "o timeout de request tem que disparar bem antes do mock responder");
        }
    }

    [Test]
    public async Task StreamOpenAi_SemDone_SoltaTailSegurado()
    {
        // Stream termina sem [DONE]: o sufixo segurado pelo filtro ainda
        // chega à UI num delta sintético.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"delta\":{\"content\":\"abc <\"}}]}\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var lines = await DrainAsync(NewService().StreamCompletionAsync(
            Req("m1", connection: "openai")));

        // O "<" chega no delta sintético, escapado pelo encoder JSON.
        var all = string.Concat(lines);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(all, Does.Contain("abc "));
            Assert.That(all, Does.Contain("\\u003C"));
        }
    }

    [Test]
    public async Task StreamOpenAi_SemTools_CaudaNoDone_EmiteDeltaSintetico()
    {
        // Sufixos segurados quando o [DONE] chega saem num delta sintético
        // antes do marcador — content e reasoning liberados juntos.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"fim <｜DSML｜tool_\"}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning\":\"pensei <｜DSML｜\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var lines = await DrainAsync(NewService().StreamCompletionAsync(
            Req("m1", connection: "openai")));

        using (Assert.EnterMultipleScope())
        {
            var all = string.Concat(lines);
            Assert.That(all, Does.Contain("fim "));
            Assert.That(all, Does.Contain("pensei "));
            Assert.That(lines[^1], Is.EqualTo("data: [DONE]"));
            var tail = lines[^2];
            Assert.That(tail, Does.StartWith("data: {"));
            var delta = JsonNode.Parse(tail["data:".Length..])!["choices"]![0]!["delta"]!;
            Assert.That(delta["content"]!.GetValue<string>(), Is.EqualTo("<｜DSML｜tool_"));
            Assert.That(delta["reasoning"]!.GetValue<string>(), Is.EqualTo("<｜DSML｜"));
        }
    }

    [Test]
    public async Task StreamOpenAi_SemTools_LinhasNaoDelta_PassaIntacto()
    {
        // O filtro deixa passar verbatim o que não é delta de content/
        // reasoning: comentários, eventos, JSON quebrado e chunks de controle.
        _routes["/chat/completions"] = (200,
            ": keep-alive\n\n" +
            "event: ping\n\n" +
            "data: {quebrado\n\n" +
            "data: {\"choices\":[]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"finish_reason\":\"stop\"}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"oi\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var lines = await DrainAsync(NewService().StreamCompletionAsync(
            Req("m1", connection: "openai")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lines, Has.Member(": keep-alive"));
            Assert.That(lines, Has.Member("event: ping"));
            Assert.That(lines, Has.Member("data: {quebrado"));
            Assert.That(lines, Has.Member("data: {\"choices\":[]}"));
            Assert.That(lines, Has.Member(
                "data: {\"choices\":[{\"index\":0,\"finish_reason\":\"stop\"}]}"));
            Assert.That(string.Concat(lines), Does.Contain("oi"));
            Assert.That(lines[^1], Is.EqualTo("data: [DONE]"));
        }
    }

    [Test]
    public async Task StreamOpenAi_SemTools_CallsSemDone_DescartadasComAviso()
    {
        // Bloco completo no caminho sem tools + EOF sem [DONE]: as calls
        // são extraídas mas não executáveis — sanitizadas e contabilizadas
        // no log de warning (markup nunca vaza na UI).
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok <｜DSML｜tool_calls>" +
            "<｜DSML｜invoke name=\\\"x\\\"></｜DSML｜invoke></｜DSML｜tool_calls>\"}}]}\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var lines = await DrainAsync(NewService().StreamCompletionAsync(
            Req("m1", connection: "openai")));

        var all = string.Concat(lines);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(all, Does.Contain("ok "));
            Assert.That(all, Does.Not.Contain("invoke"));
            Assert.That(all, Does.Not.Contain("DSML"));
        }
    }

    [Test]
    public async Task StreamOpenAiTools_CaudaRetidaNoDone_SoltaTextoEReasoning()
    {
        // No caminho com tools, a cauda segurada sai no flush após o loop:
        // content vira delta e reasoning vira pensamento.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"fim <｜DSML｜tool_\"}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"pensei <｜DSML｜\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var deltas = new List<string>();
        var reasoning = new List<string>();
        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"),
            (d, _) => { deltas.Add(d); return Task.CompletedTask; },
            (r, _) => { reasoning.Add(r); return Task.CompletedTask; });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(string.Concat(deltas), Is.EqualTo("fim <｜DSML｜tool_"));
            Assert.That(string.Concat(reasoning), Is.EqualTo("pensei <｜DSML｜"));
            Assert.That(result!.ToolCalls, Is.Empty);
        }
    }

    // ---- ChatPipeline.RunToolLoopAsync: steer, notas, queued e teto ----

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    // Respostas sequenciadas sem HttpListener (provider-resilience RF-006):
    // o 1º request devolve um stream que morre no meio dos deltas.
    private sealed class SeqHandler(List<string> bodies,
        params Func<HttpRequestMessage, HttpResponseMessage>[] steps)
        : HttpMessageHandler
    {
        private int _calls;
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is not null)
            {
                bodies.Add(await request.Content.ReadAsStringAsync(ct));
            }
            return steps[Math.Min(_calls++, steps.Length - 1)](request);
        }
    }

    private sealed class SeqFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler);
    }

    /// <summary>Stream que entrega <paramref name="head"/> e depois lança —
    /// simula conexão morta no meio de um SSE sem [DONE].</summary>
    private sealed class DieStream(string head) : Stream
    {
        private readonly byte[] _bytes = Encoding.UTF8.GetBytes(head);
        private int _pos;

        private int Feed(Span<byte> buffer)
        {
            var n = Math.Min(buffer.Length, _bytes.Length - _pos);
            _bytes.AsSpan(_pos, n).CopyTo(buffer);
            _pos += n;
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            _pos < _bytes.Length
                ? Feed(buffer.AsSpan(offset, count))
                : throw new IOException("connection reset by peer");

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken ct = default) =>
            _pos < _bytes.Length
                ? ValueTask.FromResult(Feed(buffer.Span))
                : throw new IOException("connection reset by peer");

        public override Task<int> ReadAsync(
            byte[] buffer, int offset, int count, CancellationToken ct) =>
            Task.FromResult(Read(buffer, offset, count));

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => _pos;
            set => throw new NotSupportedException();
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();
        public override void SetLength(long value) =>
            throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) =>
            throw new NotSupportedException();
    }

    private ToolExecutor NewExecutor() =>
        NewExecutor(new StubHttpClientFactory());

    private ToolExecutor NewExecutor(IHttpClientFactory httpFactory) =>
        new(_db, httpFactory,
            new PythonToolExecutor(new ConfigurationBuilder().Build()),
            new McpClientService(_db, TestCache.Create()),
            new BuiltinToolRegistry([], new ConfigurationBuilder().Build()),
            _config);

    // Tool HTTP que demora de propósito — execução longa real para o
    // sinal de vida "tool_wait" (SPEC stall fix).
    private sealed class DelayedHttpFactory(int delayMs) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(new DelayedHandler(delayMs));
    }

    private sealed class DelayedHandler(int delayMs) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(delayMs, ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("resultado da tool"),
            };
        }
    }

    private static Tool NewTool(string name) => new()
    {
        UserId = "u1",
        Name = name,
        SpecJson = $"{{\"type\":\"function\",\"function\":{{\"name\":\"{name}\",\"parameters\":{{}}}}}}",
        Url = "http://localhost:1/tool",
        Enabled = true,
    };

    [Test]
    public async Task RunToolLoop_ToolLonga_EmiteSinalDeVidaToolWait()
    {
        // Execução real lenta (~2.4s — cenário dos dotnet test de 250s do
        // incidente): o loop publica a fase "tool_wait" periodicamente —
        // a UI distingue tool trabalhando de run travada.
        _routeQueues["/chat/completions"] = new();
        _routeQueues["/chat/completions"].Enqueue((200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"minha_tool\",\"arguments\":\"{}\"}}]}}]}\n\n" +
            "data: [DONE]\n\n", 0));
        _routeQueues["/chat/completions"].Enqueue((200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"fim\"}}]}\n\n" +
            "data: [DONE]\n\n", 0));
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var phases = new List<string>();
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnPhaseAsync: (phase, _, _) =>
            {
                phases.Add(phase);
                return Task.CompletedTask;
            },
            OnResultAsync: (_, _, _, _, _) => Task.CompletedTask);

        var outcome = await ChatPipeline.RunToolLoopAsync(
            ToolReq(), [NewTool("minha_tool")],
            NewExecutor(new DelayedHttpFactory(2400)), NewService(), default,
            new ChatPipeline.ToolLoopOptions(callbacks,
                UserId: "u1", Log: NullLogger.Instance,
                ToolProgressInterval: TimeSpan.FromSeconds(1)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.Not.Null);
            Assert.That(phases.Count(p => p == "tool_wait"),
                Is.GreaterThanOrEqualTo(2),
                "tool de ~2.4s com intervalo de 1s deve emitir ≥2 sinais");
        }
    }

    private static ChatCompletionRequest ToolReq() =>
        new("m1", [new ChatCompletionMessage("user", "oi")],
            Stream: true, Connection: "openai",
            Tools: [JsonDocument.Parse(
                "{\"type\":\"function\",\"function\":{\"name\":\"minha_tool\",\"parameters\":{\"type\":\"object\",\"properties\":{}}}}")
                .RootElement.Clone()]);

    [Test]
    public async Task RunToolLoop_SteerNotasETeto_LoopResetaEAvisa()
    {
        // Steer (boundary idle=false) e notas de contexto entram no
        // histórico; o steer zera o teto. O modelo pede tool em toda
        // rodada → após 5 rounds efetivos o teto dispara: warning no log
        // e rodada final sem tools.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"minha_tool\",\"arguments\":\"{}\"}}]}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var steerInjected = false;
        var noteInjected = false;
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnPhaseAsync: (_, _, _) => Task.CompletedTask,
            OnCallAsync: (_, _) => Task.CompletedTask,
            GateAsync: (_, _) => Task.FromResult(new ToolGateDecision(true, Output: "ok")),
            OnResultAsync: (_, _, _, _, _) => Task.CompletedTask,
            OnRoundBoundaryAsync: (idle, _) =>
            {
                if (idle || steerInjected)
                {
                    return Task.FromResult<IReadOnlyList<ChatCompletionMessage>>([]);
                }
                steerInjected = true;
                return Task.FromResult<IReadOnlyList<ChatCompletionMessage>>(
                    [new ChatCompletionMessage("user", "steer")]);
            },
            OnContextNotesAsync: _ =>
            {
                if (noteInjected)
                {
                    return Task.FromResult<IReadOnlyList<ChatCompletionMessage>>([]);
                }
                noteInjected = true;
                return Task.FromResult<IReadOnlyList<ChatCompletionMessage>>(
                    [new ChatCompletionMessage("system", "nota")]);
            });

        var outcome = await ChatPipeline.RunToolLoopAsync(ToolReq(), [NewTool("minha_tool")], NewExecutor(), NewService(), default, new ChatPipeline.ToolLoopOptions(callbacks, UserId: "u1", Log: NullLogger.Instance, MaxSteps: 5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.Not.Null);
            Assert.That(outcome!.ToolMessages.Count(m => m.Role == "tool"), Is.EqualTo(5));
            Assert.That(outcome.ToolMessages.Count(m => m.Role == "assistant"), Is.EqualTo(5));
            Assert.That(steerInjected, Is.True);
            Assert.That(noteInjected, Is.True);
        }
    }

    [Test]
    public async Task RunToolLoop_QueuedNoOcio_PromoveEReiniciaTurno()
    {
        // Modelo responde sem tool_calls, mas havia mensagem queued — o
        // boundary idle=true promove e o loop recomeça; com a fila vazia
        // na segunda vez, a run encerra normal.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"pronto\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var queuedCalls = 0;
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnRoundBoundaryAsync: (idle, _) => Task.FromResult<IReadOnlyList<ChatCompletionMessage>>(
                idle && queuedCalls++ == 0 ? [new ChatCompletionMessage("user", "queued")] : []));

        var outcome = await ChatPipeline.RunToolLoopAsync(ToolReq(), [NewTool("minha_tool")], NewExecutor(), NewService(), default, new ChatPipeline.ToolLoopOptions(callbacks, UserId: "u1", Log: NullLogger.Instance));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.Not.Null);
            Assert.That(queuedCalls, Is.EqualTo(2));
            // Um request por rodada — o turno reiniciado conta de novo.
            Assert.That(
                _requests.Count(r => r.Path == "/chat/completions"), Is.EqualTo(2));
        }
    }

    // ---- Tolerância do stream OpenAI + diagnóstico de round vazio ----

    [Test]
    public async Task StreamOpenAiTools_ArgumentsObjeto_SerializaEmVezDeQuebrar()
    {
        // Alguns gateways mandam arguments já montado como objeto JSON em
        // vez de string fragmentada — o buffer deve serializar, não falhar.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"minha_tool\",\"arguments\":{\"path\":\"/tmp\",\"n\":2}}}]}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"finish_reason\":\"tool_calls\",\"delta\":{}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"), null, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result!.ToolCalls, Has.Count.EqualTo(1));
            Assert.That(result.ToolCalls[0].Name, Is.EqualTo("minha_tool"));
            Assert.That(result.ToolCalls[0].ArgumentsJson,
                Does.Contain("\"path\":\"/tmp\""));
        }
    }

    [Test]
    public async Task StreamOpenAiTools_ToolCallsForaDeArray_IgnoraSemExcecao()
    {
        // tool_calls como objeto solto (fora do shape OpenAI) é contado no
        // diagnóstico em vez de quebrar o round com exceção.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":{\"id\":\"c1\",\"function\":{\"name\":\"x\"}}}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"), null, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.Not.Null);
            Assert.That(result!.ToolCalls, Is.Empty);
            Assert.That(result.Content, Is.EqualTo("ok"));
        }
    }

    [Test]
    public async Task StreamOpenAiTools_RoundSoReasoning_RetornaVazio()
    {
        // Só reasoning + [DONE]: o completion sai com Content/ToolCalls
        // vazios — é o sinal que dispara o auto-continue no loop.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"hmm\"}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"delta\":{}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var reasoning = new List<string>();
        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"), null,
            (r, _) => { reasoning.Add(r); return Task.CompletedTask; });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reasoning, Is.EqualTo(HmmArray));
            Assert.That(result!.Content, Is.Empty);
            Assert.That(result.ToolCalls, Is.Empty);
        }
    }

    [Test]
    public async Task CompleteOpenAi_AssistantComDsmlVazado_SanitizaPayload()
    {
        // Histórico persistido com markup DSML cru (resposta pré-filtro):
        // o payload upstream não pode devolver o markup — induziria o
        // modelo a re-emitir o formato em vez de tool_calls estruturado.
        _routes["/chat/completions"] = (200,
            "{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var req = new ChatCompletionRequest("m1",
            [
                new ChatCompletionMessage("user", "leia o readme"),
                new ChatCompletionMessage("assistant",
                    "vou ler\n\n<｜DSML｜tool_calls>\n<｜DSML｜invoke name=\"f\">\n"
                    + "</｜DSML｜invoke>\n</｜DSML｜tool_calls>"),
                new ChatCompletionMessage("user", "continue"),
            ], Stream: false, Connection: "openai");

        var content = await NewService().CompleteAsync(req, "u1");

        var body = JsonNode.Parse(
            _requests.Last(r => r.Path == "/chat/completions").Body)!;
        var assistantContent = body["messages"]!.AsArray()
            .First(m => m!["role"]!.GetValue<string>() == "assistant")!
            ["content"]!.GetValue<string>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(content, Is.EqualTo("ok"));
            Assert.That(assistantContent, Does.Not.Contain("DSML"));
            Assert.That(assistantContent, Does.Contain("vou ler"));
        }
    }

    [Test]
    public async Task RunToolLoop_RoundVazio_AutoContinuaEResponde()
    {
        // Rodada 1: só reasoning, sem content nem calls — o loop injeta o
        // nudge de continuação e a rodada 2 responde. Sem o fix a run
        // encerrava "completed" com 0 chars (stall pós-pensamento).
        _routeQueues["/chat/completions"] = new ConcurrentQueue<(int, string, int)>(
        [
            (200,
                "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"pensando\"}}]}\n\n" +
                "data: {\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"delta\":{}}]}\n\n" +
                "data: [DONE]\n\n", 0),
            (200,
                "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"resposta\"}}]}\n\n" +
                "data: [DONE]\n\n", 0),
        ]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var deltas = new List<string>();
        var outcome = await ChatPipeline.RunToolLoopAsync(ToolReq(), [NewTool("minha_tool")], NewExecutor(), NewService(), default, new ChatPipeline.ToolLoopOptions(new ChatPipeline.ToolLoopCallbacks(
                OnDeltaAsync: (d, _) => { deltas.Add(d); return Task.CompletedTask; }), UserId: "u1", Log: NullLogger.Instance));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.Not.Null);
            Assert.That(outcome!.FinalContent, Is.EqualTo("resposta"));
            Assert.That(deltas, Is.EqualTo(RespostaArray));
            Assert.That(
                _requests.Count(r => r.Path == "/chat/completions"), Is.EqualTo(2));
            // O nudge foi injetado como mensagem user no 2º request.
            var second = JsonNode.Parse(
                _requests.Where(r => r.Path == "/chat/completions").Last().Body)!;
            var lastMsg = second["messages"]!.AsArray().Last()!;
            Assert.That(lastMsg["role"]!.GetValue<string>(), Is.EqualTo("user"));
            Assert.That(lastMsg["content"]!.GetValue<string>(),
                Does.Contain("veio vazia"));
        }
    }

    [Test]
    public async Task RunToolLoop_RoundsVaziosSeguidos_EncerraAposLimite()
    {
        // Modelo insiste em rounds vazios: 3 nudges e encerra — o
        // auto-continue não vira loop infinito.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"...\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var outcome = await ChatPipeline.RunToolLoopAsync(ToolReq(), [NewTool("minha_tool")], NewExecutor(), NewService(), default, new ChatPipeline.ToolLoopOptions(UserId: "u1", Log: NullLogger.Instance));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.Not.Null);
            Assert.That(outcome!.FinalContent, Is.Empty);
            // r0..r3: 4 requests — 3 nudges injetados, 4º vazio encerra.
            Assert.That(
                _requests.Count(r => r.Path == "/chat/completions"), Is.EqualTo(4));
        }
    }

    // ---- SPEC-20261016-agent-steps-usage: steps, wrap-up e usage ----

    [Test]
    public async Task RunToolLoop_MaxSteps2_UltimoRoundSemToolsEComWrapUp()
    {
        // maxSteps=2: a 2ª rodada já vai sem "tools" no payload e com a
        // mensagem sintética de wrap-up — o modelo se encerra em vez de
        // bater no teto (RF-002).
        _routeQueues["/chat/completions"] = new();
        _routeQueues["/chat/completions"].Enqueue((200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"minha_tool\",\"arguments\":\"{}\"}}]}}]}\n\n" +
            "data: [DONE]\n\n", 0));
        _routeQueues["/chat/completions"].Enqueue((200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"wrap final\"}}]}\n\n" +
            "data: [DONE]\n\n", 0));
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var outcome = await ChatPipeline.RunToolLoopAsync(ToolReq(), [NewTool("minha_tool")], NewExecutor(), NewService(), default, new ChatPipeline.ToolLoopOptions(UserId: "u1", Log: NullLogger.Instance, MaxSteps: 2));

        var bodies = _requests.Where(r => r.Path == "/chat/completions")
            .Select(r => r.Body).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bodies, Has.Count.EqualTo(2));
            Assert.That(bodies[0], Does.Contain("\"tools\""));
            Assert.That(bodies[1], Does.Not.Contain("\"tools\""));
            Assert.That(bodies[1], Does.Contain("passos desta execu"));
            Assert.That(outcome!.FinalContent, Is.EqualTo("wrap final"));
            Assert.That(outcome.TotalSteps, Is.EqualTo(2));
            Assert.That(
                outcome.ToolMessages.Count(m => m.Role == "tool"), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task RunToolLoop_UsageReportado_AcumulaPorStep()
    {
        // Chunk final com usage (stream_options.include_usage) → cada
        // round registra tokens no outcome (RF-004).
        _routeQueues["/chat/completions"] = new();
        _routeQueues["/chat/completions"].Enqueue((200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"minha_tool\",\"arguments\":\"{}\"}}]}}]}\n\n" +
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":4}}\n\n" +
            "data: [DONE]\n\n", 0));
        _routeQueues["/chat/completions"].Enqueue((200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"fim\"}}]}\n\n" +
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":20,\"completion_tokens\":8,\"completion_tokens_details\":{\"reasoning_tokens\":3}}}\n\n" +
            "data: [DONE]\n\n", 0));
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var outcome = await ChatPipeline.RunToolLoopAsync(ToolReq(), [NewTool("minha_tool")], NewExecutor(), NewService(), default, new ChatPipeline.ToolLoopOptions(UserId: "u1", Log: NullLogger.Instance, MaxSteps: 5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome!.TotalSteps, Is.EqualTo(2));
            Assert.That(outcome.StepUsages, Has.Count.EqualTo(2));
            Assert.That(outcome.StepUsages![0].PromptTokens, Is.EqualTo(10));
            Assert.That(outcome.StepUsages[1].CompletionTokens, Is.EqualTo(8));
            Assert.That(outcome.StepUsages[1].ReasoningTokens, Is.EqualTo(3));
        }
    }

    [Test]
    public async Task RunToolLoop_SemUsage_StepsPresenteTokensOmitidos()
    {
        // Provider sem usage: TotalSteps conta as rodadas, StepUsages
        // fica vazio — nada é inventado (AC do SPEC).
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ok\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var outcome = await ChatPipeline.RunToolLoopAsync(ToolReq(), [NewTool("minha_tool")], NewExecutor(), NewService(), default, new ChatPipeline.ToolLoopOptions(UserId: "u1", Log: NullLogger.Instance, MaxSteps: 5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome!.TotalSteps, Is.EqualTo(1));
            Assert.That(outcome.StepUsages, Is.Empty);
        }
    }

    [Test]
    public async Task RunToolLoop_SteerResetaContador_DeMaxSteps()
    {
        // Steer na fronteira zera o teto (RF-003): com maxSteps=2 o
        // contador recomeça — total de 3 completions (1 pré-steer + 2).
        _routeQueues["/chat/completions"] = new();
        _routeQueues["/chat/completions"].Enqueue((200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"minha_tool\",\"arguments\":\"{}\"}}]}}]}\n\n" +
            "data: [DONE]\n\n", 0));
        _routeQueues["/chat/completions"].Enqueue((200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"c2\",\"type\":\"function\",\"function\":{\"name\":\"minha_tool\",\"arguments\":\"{}\"}}]}}]}\n\n" +
            "data: [DONE]\n\n", 0));
        _routeQueues["/chat/completions"].Enqueue((200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"pos-steer\"}}]}\n\n" +
            "data: [DONE]\n\n", 0));
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        // Steer só na segunda fronteira (depois da 1ª completion) — a
        // primeira chamada do boundary acontece antes de qualquer round.
        var boundaries = 0;
        var steered = false;
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnRoundBoundaryAsync: (idle, _) =>
            {
                if (idle || steered || ++boundaries < 2)
                {
                    return Task.FromResult<IReadOnlyList<ChatCompletionMessage>>([]);
                }
                steered = true;
                return Task.FromResult<IReadOnlyList<ChatCompletionMessage>>(
                    [new ChatCompletionMessage("user", "steer")]);
            });

        var outcome = await ChatPipeline.RunToolLoopAsync(ToolReq(), [NewTool("minha_tool")], NewExecutor(), NewService(), default, new ChatPipeline.ToolLoopOptions(callbacks, UserId: "u1", Log: NullLogger.Instance, MaxSteps: 2));

        using (Assert.EnterMultipleScope())
        {
            // r0 toolcall → steer reseta → r0' toolcall → r1' (last) wrap-up.
            Assert.That(
                _requests.Count(r => r.Path == "/chat/completions"), Is.EqualTo(3));
            Assert.That(outcome!.FinalContent, Is.EqualTo("pos-steer"));
            Assert.That(outcome.TotalSteps, Is.EqualTo(3));
        }
    }

    [Test]
    public async Task StreamOpenAiTools_UsageChunkFinal_CapturadoNoResult()
    {
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"oi\"}}]}\n\n" +
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":42,\"completion_tokens\":7}}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"), null, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result!.Usage, Is.Not.Null);
            Assert.That(result.Usage!.PromptTokens, Is.EqualTo(42));
            Assert.That(result.Usage.CompletionTokens, Is.EqualTo(7));
            // E o payload pediu stream_options.include_usage.
            var sent = JsonNode.Parse(
                _requests.Last(r => r.Path == "/chat/completions").Body)!;
            Assert.That(
                sent["stream_options"]?["include_usage"]?.GetValue<bool>(),
                Is.True);
        }
    }

    [Test]
    public async Task ParseUsage_OllamaEOpenAi_Shapes()
    {
        var ollama = JsonNode.Parse(
            "{\"done\":true,\"prompt_eval_count\":11,\"eval_count\":6}")!;
        var openai = JsonNode.Parse(
            "{\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":5,\"completion_tokens_details\":{\"reasoning_tokens\":2}}}")!;
        var vazio = JsonNode.Parse("{\"done\":false}")!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ProviderService.ParseUsage(ollama, openAi: false),
                Is.EqualTo(new ProviderUsage(11, 6, null)));
            Assert.That(ProviderService.ParseUsage(openai, openAi: true),
                Is.EqualTo(new ProviderUsage(10, 5, 2)));
            Assert.That(ProviderService.ParseUsage(vazio, openAi: false), Is.Null);
            Assert.That(ProviderService.ParseUsage(vazio, openAi: true), Is.Null);
        }
        await Task.CompletedTask;
    }

    // ---- Provider-resilience (SPEC-20261016): backoff, 429/Retry-After,
    // finish=length, context-overflow→compact, stream morto e cancel ----

    private static string Sse(string content, string finishReason = "stop") =>
        "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\""
        + content + "\"},\"finish_reason\":\"" + finishReason + "\"}]}\n\n"
        + "data: [DONE]\n\n";

    /// <summary>Escapa texto para dentro do JSON do <see cref="Sse"/> —
    /// aspas, barras e quebras de linha reais viram escapes JSON.</summary>
    private static string J(string text) => text
        .Replace("\\", "\\\\").Replace("\"", "\\\"")
        .Replace("\n", "\\n");

    private const string OverflowBody =
        "{\"error\":{\"message\":\"context_length_exceeded: this model's "
        + "maximum context length is 8192 tokens — reduce the length.\"}}";
    private static readonly string[] Expected = new[] { "m1", "m2" };

    [Test]
    public void RetryPolicy_Decide_ScheduleExataEClassificacao()
    {
        var rl = new ProviderHttpException(HttpStatusCode.TooManyRequests, null, "{}");
        var se = new ProviderHttpException(HttpStatusCode.InternalServerError, null, "{}");

        using (Assert.EnterMultipleScope())
        {
            // Backoff 2s→4s→8s→cap10s, sem jitter para delays exatos.
            Assert.That(ProviderRetryPolicy.Decide(rl, 0, 0, jitter: false).Delay,
                Is.EqualTo(TimeSpan.FromSeconds(2)));
            Assert.That(ProviderRetryPolicy.Decide(rl, 1, 0, jitter: false).Delay,
                Is.EqualTo(TimeSpan.FromSeconds(4)));
            Assert.That(ProviderRetryPolicy.Decide(rl, 2, 0, jitter: false).Delay,
                Is.EqualTo(TimeSpan.FromSeconds(8)));
            Assert.That(ProviderRetryPolicy.Decide(rl, 3, 0, jitter: false).Delay,
                Is.EqualTo(TimeSpan.FromSeconds(10)));
            // 6ª tentativa (attempt=5) não retenta — orçamento esgotado.
            Assert.That(ProviderRetryPolicy.Decide(rl, 5, 0, jitter: false).Retry,
                Is.False);
            Assert.That(ProviderRetryPolicy.Decide(se, 0, 0).Reason,
                Is.EqualTo(ProviderRetryReason.ServerError));
        }
    }

    [Test]
    public void RetryPolicy_Decide_RetryAfterViraPisoECapa15Min()
    {
        var curto = new ProviderHttpException(
            HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(5), "{}");
        var longo = new ProviderHttpException(
            HttpStatusCode.TooManyRequests, TimeSpan.FromMinutes(20), "{}");

        using (Assert.EnterMultipleScope())
        {
            // Retry-After=5s > base 2s → piso de 5s.
            Assert.That(ProviderRetryPolicy.Decide(curto, 0, 0, jitter: false).Delay,
                Is.EqualTo(TimeSpan.FromSeconds(5)));
            // 20min capado em 15min.
            Assert.That(ProviderRetryPolicy.Decide(longo, 0, 0, jitter: false).Delay,
                Is.EqualTo(ProviderRetryPolicy.MaxRetryAfter));
        }
    }

    [Test]
    public void RetryPolicy_Decide_TimeoutCap3EnaoRetentavel()
    {
        var tce = new TaskCanceledException();
        var bad = new ProviderHttpException(
            HttpStatusCode.BadRequest, null, "{\"error\":\"invalid\"}");
        var ovf = new ProviderHttpException(
            HttpStatusCode.BadRequest, null, OverflowBody);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ProviderRetryPolicy.Decide(tce, 0, 3, jitter: false).Retry, Is.True);
            // 4º timeout consecutivo encerra a chamada.
            Assert.That(ProviderRetryPolicy.Decide(tce, 0, 4, jitter: false).Retry, Is.False);
            Assert.That(ProviderRetryPolicy.Classify(tce),
                Is.EqualTo(ProviderRetryReason.Timeout));
            // 400 genérico nunca retenta.
            Assert.That(ProviderRetryPolicy.Classify(bad),
                Is.EqualTo(ProviderRetryReason.NonRetryable));
            // 400 com assinatura de janela cheia → caminho de compactação.
            Assert.That(ProviderRetryPolicy.IsContextOverflow(ovf), Is.True);
            Assert.That(ProviderRetryPolicy.Classify(ovf),
                Is.EqualTo(ProviderRetryReason.ContextOverflow));
            Assert.That(ProviderRetryPolicy.IsLengthFinish("length"), Is.True);
            Assert.That(ProviderRetryPolicy.IsLengthFinish("MAX_TOKENS"), Is.True);
            Assert.That(ProviderRetryPolicy.IsLengthFinish("stop"), Is.False);
        }
    }

    // Covers RF-002: reset de stream/transporte sem status HTTP permanece
    // retentável no mesmo candidato antes do fallback entre modelos.
    [Test]
    public void RetryPolicy_Classify_IoException_EhTransporte()
    {
        var reset = new IOException("stream reset");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ProviderRetryPolicy.Classify(reset),
                Is.EqualTo(ProviderRetryReason.Transport));
            Assert.That(ProviderRetryPolicy.Decide(reset, 0, 0, jitter: false).Retry,
                Is.True);
        }
    }

    // Covers RF-002: HTTP 425 é transitório e usa o mesmo retry do candidato.
    [Test]
    public void RetryPolicy_Classify_Http425_EhRateLimit()
    {
        var tooEarly = new ProviderHttpException((HttpStatusCode)425, null, "{}");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ProviderRetryPolicy.Classify(tooEarly),
                Is.EqualTo(ProviderRetryReason.RateLimit));
            Assert.That(ProviderRetryPolicy.Decide(tooEarly, 0, 0, jitter: false).Retry,
                Is.True);
        }
    }

    [Test]
    public async Task RunToolLoop_429ComRetryAfter_RespeitaDelayEPublicaRetrying()
    {
        // Stream 429 → fallback buffered 429 (lança) → retry honrando o
        // Retry-After=5s do mock → 3ª request responde 200 SSE.
        _routeQueues["/chat/completions"] = new(
            [(429, "{}", 0), (429, "{}", 0), (200, Sse("recuperado"), 0)]);
        _routeHeaders["/chat/completions"] = new() { ["Retry-After"] = "5" };
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var retries = new List<(int Attempt, TimeSpan Delay, string Reason)>();
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnRetryingAsync: (attempt, delay, reason, _) =>
            {
                retries.Add((attempt, delay, reason));
                return Task.CompletedTask; // sem dormir — delay fica registrado
            });

        var outcome = await ChatPipeline.RunToolLoopAsync(ToolReq(), [NewTool("minha_tool")], NewExecutor(), NewService(), default, new ChatPipeline.ToolLoopOptions(callbacks, UserId: "u1", Log: NullLogger.Instance));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome!.FinalContent, Is.EqualTo("recuperado"));
            Assert.That(_requests.Count(r => r.Path == "/chat/completions"),
                Is.EqualTo(3));
            Assert.That(retries, Has.Count.EqualTo(1));
            Assert.That(retries[0].Reason, Is.EqualTo("RateLimit"));
            Assert.That(retries[0].Attempt, Is.EqualTo(1));
            // Backoff puro seria ~2s; o piso de 5s (±25% → ≥3.75s) prova o
            // Retry-After sendo honrado.
            Assert.That(retries[0].Delay, Is.GreaterThan(TimeSpan.FromSeconds(3)));
        }
    }

    [Test]
    public async Task RunToolLoop_429Persistente_FalhaRateLimitApos6()
    {
        _routes["/chat/completions"] = (429, "{}", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var retries = 0;
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnRetryingAsync: (_, _, _, _) =>
            {
                retries++;
                return Task.CompletedTask;
            });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChatPipeline.RunToolLoopAsync(ToolReq(), [NewTool("minha_tool")], NewExecutor(), NewService(), default, new ChatPipeline.ToolLoopOptions(callbacks, UserId: "u1", Log: NullLogger.Instance)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.Contain("rate-limit"));
            // 6 tentativas × (stream + buffered) = 12 requests; 5 retryings.
            Assert.That(_requests.Count(r => r.Path == "/chat/completions"),
                Is.EqualTo(12));
            Assert.That(retries, Is.EqualTo(5));
        }
    }

    [Test]
    public async Task RunToolLoop_ServerError5xx_RetentaAteResponder()
    {
        _routeQueues["/chat/completions"] = new(
            [(500, "{}", 0), (500, "{}", 0), (200, Sse("de volta"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var reasons = new List<string>();
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnRetryingAsync: (_, _, reason, _) =>
            {
                reasons.Add(reason);
                return Task.CompletedTask;
            });

        var outcome = await ChatPipeline.RunToolLoopAsync(ToolReq(), [NewTool("minha_tool")], NewExecutor(), NewService(), default, new ChatPipeline.ToolLoopOptions(callbacks, UserId: "u1", Log: NullLogger.Instance));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome!.FinalContent, Is.EqualTo("de volta"));
            Assert.That(reasons, Is.EqualTo(ServererrorArray));
        }
    }

    [Test]
    public async Task RunToolLoop_FinishLength_ContinuaEConcatena()
    {
        _routeQueues["/chat/completions"] = new(
            [(200, Sse("parte1", "length"), 0), (200, Sse("parte2"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var outcome = await ChatPipeline.RunToolLoopAsync(ToolReq(), [NewTool("minha_tool")], NewExecutor(), NewService(), default, new ChatPipeline.ToolLoopOptions(new ChatPipeline.ToolLoopCallbacks(), UserId: "u1", Log: NullLogger.Instance));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome!.FinalContent, Is.EqualTo("parte1parte2"));
            Assert.That(_requests.Count(r => r.Path == "/chat/completions"),
                Is.EqualTo(2));
            // A parte truncada vira mensagem assistant no histórico do loop.
            Assert.That(
                outcome.ToolMessages.Any(m =>
                    m.Role == "assistant" && m.Content == "parte1"), Is.True);
            // O 2º request carrega o prompt de continuação.
            Assert.That(
                _requests.Last(r => r.Path == "/chat/completions").Body,
                Does.Contain("Continue exatamente de onde parou"));
        }
    }

    [Test]
    public async Task RunToolLoop_FinishDesconhecido_NaoContinuaPorSubstring()
    {
        // Covers SPEC-20261225-stream-finish-malformed-contract AC-02: token
        // desconhecido que apenas contém "length" nunca aciona continuação.
        _routes["/chat/completions"] = (200, Sse("resposta", "not_length_reason"), 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var outcome = await ChatPipeline.RunToolLoopAsync(
            ToolReq(), [NewTool("minha_tool")], NewExecutor(), NewService(), default,
            new ChatPipeline.ToolLoopOptions(
                new ChatPipeline.ToolLoopCallbacks(), UserId: "u1",
                Log: NullLogger.Instance));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome!.FinalContent, Is.EqualTo("resposta"));
            Assert.That(_requests.Count(r => r.Path == "/chat/completions"),
                Is.EqualTo(1));
        }
    }

    [Test]
    public async Task RunToolLoop_Length3Seguidas_OutputLimit()
    {
        _routes["/chat/completions"] = (200, Sse("bla", "length"), 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChatPipeline.RunToolLoopAsync(ToolReq(), [NewTool("minha_tool")], NewExecutor(), NewService(), default, new ChatPipeline.ToolLoopOptions(new ChatPipeline.ToolLoopCallbacks(), UserId: "u1", Log: NullLogger.Instance)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.Contain("output-limit"));
            // Round truncado + 3 continuações truncadas → 4 requests, erro.
            Assert.That(_requests.Count(r => r.Path == "/chat/completions"),
                Is.EqualTo(4));
        }
    }

    [Test]
    public async Task RunToolLoop_LengthComArgsTruncados_NaoReparaNemExecuta()
    {
        // Covers RF-002/AC-04: em finish=length, JSON parcial reparável não
        // pode ser fechado e executado como se estivesse semanticamente completo.
        var tool = new FakeMutatingTool("mut_write");
        var (executor, tools) = NewExecutorWith([tool]);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCallArgsFinish("builtin_mut_write",
                "{\"path\":\"a.cs\",\"content\":\"abc", "length"), 0),
             (200, Sse("fim"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var outcome = await ChatPipeline.RunToolLoopAsync(
            ToolReq(), tools, executor, NewService(), default,
            new ChatPipeline.ToolLoopOptions(
                new ChatPipeline.ToolLoopCallbacks(), TestCtx(),
                UserId: "u1", Log: NullLogger.Instance, MaxSteps: 5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tool.Calls, Is.Zero);
            Assert.That(outcome!.FinalContent, Is.EqualTo("fim"));
            Assert.That(outcome.ToolMessages.Any(m =>
                m.Role == "tool" && m.Content!.Contains("Argumentos inválidos", StringComparison.Ordinal)), Is.True);
        }
    }

    [Test]
    public async Task RunToolLoop_LengthComArgsValidos_PreservaFluxoNormal()
    {
        // Covers AC-03: o sinal de length não bloqueia uma call cujo JSON já
        // chegou completo/parseável — só reparos estruturais são fail-closed.
        var tool = new FakeMutatingTool("mut_valid");
        var (executor, tools) = NewExecutorWith([tool]);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCallArgsFinish("builtin_mut_valid", "{}", "length"), 0),
             (200, Sse("fim"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var outcome = await ChatPipeline.RunToolLoopAsync(
            ToolReq(), tools, executor, NewService(), default,
            new ChatPipeline.ToolLoopOptions(
                new ChatPipeline.ToolLoopCallbacks(), TestCtx(),
                UserId: "u1", Log: NullLogger.Instance, MaxSteps: 5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tool.Calls, Is.EqualTo(1));
            Assert.That(outcome!.FinalContent, Is.EqualTo("fim"));
        }
    }

    [Test]
    public async Task RunToolLoop_LengthCapCustomizado_UmaContinuacaoDepoisOutputLimit()
    {
        // Covers RF-001/RF-002: cap customizado limita a continuação existente
        // e emite metadata auditável sem conteúdo do modelo.
        _routes["/chat/completions"] = (200, Sse("bla", "length"), 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var notices = new List<ChatPipeline.OutputTruncationNotice>();
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnOutputTruncationAsync: (notice, _) =>
            {
                notices.Add(notice);
                return Task.CompletedTask;
            });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChatPipeline.RunToolLoopAsync(ToolReq(), [NewTool("minha_tool")], NewExecutor(), NewService(), default, new ChatPipeline.ToolLoopOptions(callbacks, UserId: "u1", Log: NullLogger.Instance, MaxLengthContinuations: 1)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.Contain("output-limit"));
            Assert.That(_requests.Count(r => r.Path == "/chat/completions"),
                Is.EqualTo(2));
            Assert.That(notices, Has.Count.EqualTo(2));
            Assert.That(notices[0].Round, Is.EqualTo(1));
            Assert.That(notices[0].Continuation, Is.EqualTo(1));
            Assert.That(notices[0].MaxContinuations, Is.EqualTo(1));
            Assert.That(notices[0].FinishReason, Is.EqualTo("length"));
            Assert.That(notices[0].ContentChars, Is.EqualTo(3));
            Assert.That(notices[0].WillContinue, Is.True);
            Assert.That(notices[1].Continuation, Is.EqualTo(1));
            Assert.That(notices[1].WillContinue, Is.False);
        }
    }

    [Test]
    public async Task RunToolLoop_LengthCapZero_NaoContinua()
    {
        // Covers RF-001/RF-002: zero desliga a continuação sem alterar o
        // erro fail-closed de output-limit.
        _routes["/chat/completions"] = (200, Sse("bla", "length"), 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var notices = new List<ChatPipeline.OutputTruncationNotice>();
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnOutputTruncationAsync: (notice, _) =>
            {
                notices.Add(notice);
                return Task.CompletedTask;
            });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChatPipeline.RunToolLoopAsync(ToolReq(), [NewTool("minha_tool")], NewExecutor(), NewService(), default, new ChatPipeline.ToolLoopOptions(callbacks, UserId: "u1", Log: NullLogger.Instance, MaxLengthContinuations: 0)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.Contain("output-limit"));
            Assert.That(_requests.Count(r => r.Path == "/chat/completions"),
                Is.EqualTo(1));
            Assert.That(notices, Has.Count.EqualTo(1));
            Assert.That(notices[0].Continuation, Is.Zero);
            Assert.That(notices[0].MaxContinuations, Is.Zero);
            Assert.That(notices[0].WillContinue, Is.False);
        }
    }

    [Test]
    public async Task RunToolLoop_ResumeComCallPreExecucao_ExecutaAntesDoProximoRound()
    {
        // SPEC-20261226-preexecution-tool-resume RF-003: a call recuperada
        // entra no caminho normal de tools antes do próximo completion.
        _routes["/chat/completions"] = (200, Sse("final"), 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);
        var order = new List<string>();
        var toolA = new FakeMutatingTool("tool_a", order);
        var toolB = new FakeMutatingTool("tool_b", order);
        var (executor, tools) = NewExecutorWith([toolA, toolB]);
        const string toolCallsJson = "["
            + "{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"tool_a\",\"arguments\":\"{}\"}},"
            + "{\"id\":\"c2\",\"type\":\"function\",\"function\":{\"name\":\"tool_b\",\"arguments\":\"{}\"}}]";
        var assistant = new ChatCompletionMessage(
            "assistant", "", ToolCallsJson: toolCallsJson);
        var resume = new RunLoopCheckpoint(
            1,
            [new ChatCompletionMessage("user", "oi"), assistant],
            [assistant],
            1, [], 0, 0, "",
            PendingToolCalls:
            [
                new RecoveredToolCall("c1", "tool_a", "{}"),
                new RecoveredToolCall("c2", "tool_b", "{}"),
            ]);

        var outcome = await ChatPipeline.RunToolLoopAsync(
            ToolReq(), tools, executor, NewService(), default,
            new ChatPipeline.ToolLoopOptions(
                new ChatPipeline.ToolLoopCallbacks(), TestCtx(),
                UserId: "u1", Log: NullLogger.Instance, Resume: resume));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(toolA.Calls, Is.EqualTo(1),
                "primeira call pendente de pré-execução deve executar uma vez");
            Assert.That(toolB.Calls, Is.EqualTo(1),
                "segunda call pendente de pré-execução deve executar uma vez");
            Assert.That(order, Is.EqualTo(ToolAToolBArray),
                "calls recuperadas devem seguir a ordem original do provider");
            Assert.That(outcome!.FinalContent, Is.EqualTo("final"));
            Assert.That(_requests.Count(r => r.Path == "/chat/completions"),
                Is.EqualTo(1), "depois da call recuperada só pode haver o completion seguinte");
        }
    }

    [Test]
    public async Task RunToolLoop_ExecucaoReal_EmiteExecutionStartedAntesDaTool()
    {
        // SPEC-20261226-preexecution-tool-resume RF-001: a fronteira durável
        // acontece uma vez por invocação, antes do side effect real.
        _routes["/chat/completions"] = (200, SseCalls("minha_tool") + "__NEXT__" + Sse("final"), 0);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCalls("minha_tool"), 0), (200, Sse("final"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);
        var tool = new FakeMutatingTool("minha_tool");
        var (executor, tools) = NewExecutorWith([tool]);
        var started = new List<string?>();

        var outcome = await ChatPipeline.RunToolLoopAsync(
            ToolReq(), tools, executor, NewService(), default,
            new ChatPipeline.ToolLoopOptions(
                new ChatPipeline.ToolLoopCallbacks(
                    OnExecutionStartedAsync: (call, _) =>
                    {
                        started.Add(call.InvocationId);
                        return Task.CompletedTask;
                    }),
                TestCtx(), UserId: "u1", Log: NullLogger.Instance));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tool.Calls, Is.EqualTo(1));
            Assert.That(started, Has.Count.EqualTo(1));
            Assert.That(started[0], Does.StartWith("inv-"));
            Assert.That(outcome!.FinalContent, Is.EqualTo("final"));
        }
    }

    [Test]
    public async Task RunToolLoop_FalhaExecutionStarted_NaoExecutaTool()
    {
        // SPEC-20261226-preexecution-tool-resume RF-001: a fronteira é
        // obrigatória; se ela não persistiu, o side effect não pode começar.
        _routeQueues["/chat/completions"] = new(
            [(200, SseCalls("minha_tool"), 0), (200, Sse("final"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);
        var tool = new FakeMutatingTool("minha_tool");
        var (executor, tools) = NewExecutorWith([tool]);

        var outcome = await ChatPipeline.RunToolLoopAsync(
            ToolReq(), tools, executor, NewService(), default,
            new ChatPipeline.ToolLoopOptions(
                new ChatPipeline.ToolLoopCallbacks(
                    OnExecutionStartedAsync: (_, _) =>
                        throw new InvalidOperationException("falha de persistência")),
                TestCtx(), UserId: "u1", Log: NullLogger.Instance));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tool.Calls, Is.Zero,
                "side effect não pode começar sem fronteira durável");
            Assert.That(outcome!.FinalContent, Is.EqualTo("final"));
        }
    }

    [Test]
    public void ChatPipeline_CanonicalizeToolInvocationId_PreservaValidoESubstituiInvalido()
    {
        // Covers SPEC-20261224-tool-invocation-identity edge cases.
        const string valid = "inv-0123456789abcdef0123456789abcdef";

        var invalid = ChatPipeline.CanonicalizeToolInvocationId("inv-XYZ");
        var empty = ChatPipeline.CanonicalizeToolInvocationId(null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ChatPipeline.CanonicalizeToolInvocationId(valid), Is.EqualTo(valid));
            Assert.That(invalid, Does.Match("^inv-[0-9a-f]{32}$"));
            Assert.That(empty, Does.Match("^inv-[0-9a-f]{32}$"));
            Assert.That(invalid, Is.Not.EqualTo(empty));
        }
    }

    [Test]
    public void ChatPipeline_NormalizeMaxLengthContinuations_ClampaFaixa()
    {
        // Covers RF-001: ausente preserva default 3; zero desliga; hard cap 10.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ChatPipeline.NormalizeMaxLengthContinuations(null), Is.EqualTo(3));
            Assert.That(ChatPipeline.NormalizeMaxLengthContinuations(-1), Is.Zero);
            Assert.That(ChatPipeline.NormalizeMaxLengthContinuations(0), Is.Zero);
            Assert.That(ChatPipeline.NormalizeMaxLengthContinuations(3), Is.EqualTo(3));
            Assert.That(ChatPipeline.NormalizeMaxLengthContinuations(99), Is.EqualTo(10));
        }
    }

    [Test]
    public async Task RunToolLoop_ContextOverflow_CompactaComTailProgressivo()
    {
        // 2 overflows (stream+buffered cada) depois 200 — as duas primeiras
        // compactações usam tail 70% e 50%.
        _routeQueues["/chat/completions"] = new(
            [(400, OverflowBody, 0), (400, OverflowBody, 0),
             (400, OverflowBody, 0), (400, OverflowBody, 0),
             (200, Sse("apos compactar"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var scales = new List<double>();
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnOverflowCompactAsync: (history, scale, _) =>
            {
                scales.Add(scale);
                return Task.FromResult<IReadOnlyList<ChatCompletionMessage>?>(
                    [new ChatCompletionMessage("user", "janela reduzida")]);
            });

        var outcome = await ChatPipeline.RunToolLoopAsync(ToolReq(), [NewTool("minha_tool")], NewExecutor(), NewService(), default, new ChatPipeline.ToolLoopOptions(callbacks, UserId: "u1", Log: NullLogger.Instance));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome!.FinalContent, Is.EqualTo("apos compactar"));
            Assert.That(_requests.Count(r => r.Path == "/chat/completions"),
                Is.EqualTo(5));
            Assert.That(scales, Is.EqualTo(ConstantArray2));
        }
    }

    [Test]
    public async Task RunToolLoop_ContextOverflow_SemCompactacao_Falha()
    {
        _routes["/chat/completions"] = (400, OverflowBody, 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnOverflowCompactAsync: (_, _, _) =>
                Task.FromResult<IReadOnlyList<ChatCompletionMessage>?>(null));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChatPipeline.RunToolLoopAsync(ToolReq(), [NewTool("minha_tool")], NewExecutor(), NewService(), default, new ChatPipeline.ToolLoopOptions(callbacks, UserId: "u1", Log: NullLogger.Instance)));

        Assert.That(ex!.Message, Does.Contain("context-overflow"));
    }

    [Test]
    public async Task RunToolLoop_OverflowEsgotado_ContextOverflow()
    {
        _routes["/chat/completions"] = (400, OverflowBody, 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var scales = new List<double>();
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnOverflowCompactAsync: (history, scale, _) =>
            {
                scales.Add(scale);
                return Task.FromResult<IReadOnlyList<ChatCompletionMessage>?>(
                    [new ChatCompletionMessage("user", "janela reduzida")]);
            });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChatPipeline.RunToolLoopAsync(ToolReq(), [NewTool("minha_tool")], NewExecutor(), NewService(), default, new ChatPipeline.ToolLoopOptions(callbacks, UserId: "u1", Log: NullLogger.Instance)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.Contain("context-overflow"));
            // 4 overflows (stream+buffered cada) → 8 requests; 3 compactações.
            Assert.That(_requests.Count(r => r.Path == "/chat/completions"),
                Is.EqualTo(8));
            Assert.That(scales, Is.EqualTo(ConstantArray));
        }
    }

    [Test]
    public async Task RunToolLoop_TimeoutsConsecutivos_ProviderTimeout()
    {
        // Resposta mais lenta que o timeout do client → TaskCanceledException
        // a cada chamada; o 4º timeout consecutivo encerra.
        _clientTimeout = TimeSpan.FromMilliseconds(100);
        _routes["/chat/completions"] = (200, Sse("nunca"), 600);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var retries = 0;
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnRetryingAsync: (_, _, _, _) =>
            {
                retries++;
                return Task.CompletedTask;
            });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ChatPipeline.RunToolLoopAsync(ToolReq(), [NewTool("minha_tool")], NewExecutor(), NewService(), default, new ChatPipeline.ToolLoopOptions(callbacks, UserId: "u1", Log: NullLogger.Instance)));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.Contain("provider-timeout"));
            // Cada tentativa = stream (TCE engolido) + buffered (TCE lançado).
            Assert.That(_requests.Count(r => r.Path == "/chat/completions"),
                Is.EqualTo(8));
            Assert.That(retries, Is.EqualTo(3));
        }
    }

    [Test]
    public async Task RunToolLoop_CancelamentoDuranteBackoff_Imediato()
    {
        _routes["/chat/completions"] = (429, "{}", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        using var cts = new CancellationTokenSource();
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnRetryingAsync: (_, delay, _, t) =>
            {
                cts.Cancel();
                // Delay com o ct da run — cancela na hora, não espera o backoff.
                return Task.Delay(delay, t);
            });

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThatAsync(
            () => ChatPipeline.RunToolLoopAsync(ToolReq(), [NewTool("minha_tool")], NewExecutor(), NewService(), cts.Token, new ChatPipeline.ToolLoopOptions(callbacks, UserId: "u1", Log: NullLogger.Instance)),
            Throws.InstanceOf<OperationCanceledException>());
        Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
    }

    [Test]
    public async Task RunToolLoop_StreamMorreAposDelta_PedeContinuacao()
    {
        // Stream morre depois do delta "parte" (sem [DONE]) — a reposição
        // buffered carrega a parte como assistant + prompt de continuação.
        var bodies = new List<string>();
        var handler = new SeqHandler(bodies,
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new DieStream(
                    "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"parte\"}}]}\n\n"))
                { Headers = { ContentType = new("text/event-stream") } },
            },
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"choices\":[{\"message\":{\"content\":\" resto\"}}]}"),
            });
        var service = new ProviderService(
            new SeqFactory(handler), _config,
            NullLogger<ProviderService>.Instance, TestCache.Create(),
            new ConfigurationBuilder().Build());
        await SetConnectionsAsync([], ["http://provider.invalid"], ["k"]);

        var deltas = new List<string>();
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnDeltaAsync: (piece, _) =>
            {
                deltas.Add(piece);
                return Task.CompletedTask;
            });

        var outcome = await ChatPipeline.RunToolLoopAsync(ToolReq(), [NewTool("minha_tool")], NewExecutor(), service, default, new ChatPipeline.ToolLoopOptions(callbacks, UserId: "u1", Log: NullLogger.Instance));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome!.FinalContent, Is.EqualTo(" resto"));
            Assert.That(deltas, Is.EqualTo(ParteRestoArray));
            // Continuação: a parte vai como assistant + prompt de stream-break.
            Assert.That(bodies[1], Does.Contain("parte"));
            Assert.That(bodies[1], Does.Contain("falha de transporte"));
        }
    }

    // ---- Parallel tool calls (SPEC-20261016): grupos contíguos de
    // SafeInParallel executam concorrentes, resultados na ordem das calls ----

    private sealed class ConcurrencyProbe
    {
        private int _current;
        public int Max;
        public void Enter()
        {
            var c = Interlocked.Increment(ref _current);
            if (c > Max)
            {
                Max = c;
            }
        }
        public void Exit() => Interlocked.Decrement(ref _current);
    }

    private sealed class FakeReadTool(
        string name, int delayMs, ConcurrencyProbe? probe = null,
        bool throws = false,
        ConcurrentQueue<BuiltinToolContext>? contexts = null,
        Action? entered = null,
        Action? failing = null) : IBuiltinChatTool
    {
        public string Name => name;
        public string Description => "fake read";
        public string ParametersJson => "{}";
        public ApprovalTier Tier => ApprovalTier.Read;
        public bool SafeInParallel => true;
        public async Task<BuiltinToolResult> ExecuteAsync(
            JsonElement args, BuiltinToolContext context, CancellationToken ct)
        {
            contexts?.Enqueue(context);
            probe?.Enter();
            entered?.Invoke();
            try
            {
                await Task.Delay(delayMs, ct);
                if (throws)
                {
                    failing?.Invoke();
                    throw new InvalidOperationException($"falhou-{name}");
                }
                return new BuiltinToolResult($"ok-{name}");
            }
            finally
            {
                probe?.Exit();
            }
        }
    }

    private sealed class FakeMutatingTool(
        string name, List<string>? order = null) : IBuiltinChatTool
    {
        public string Name => name;
        public string Description => "fake write";
        public string ParametersJson => "{}";
        public ApprovalTier Tier => ApprovalTier.Write;
        public int Calls { get; private set; }
        public Task<BuiltinToolResult> ExecuteAsync(
            JsonElement args, BuiltinToolContext context, CancellationToken ct)
        {
            Calls++;
            order?.Add(name);
            return Task.FromResult(new BuiltinToolResult($"mut-{name}"));
        }
    }

    private (ToolExecutor Executor, List<Tool> Tools) NewExecutorWith(
        IReadOnlyList<IBuiltinChatTool> builtins, IConfiguration? cfg = null)
    {
        var registry = new BuiltinToolRegistry(
            builtins, cfg ?? new ConfigurationBuilder().Build());
        var executor = new ToolExecutor(_db, new StubHttpClientFactory(),
            new PythonToolExecutor(new ConfigurationBuilder().Build()),
            new McpClientService(_db, TestCache.Create()), registry, _config);
        return (executor, builtins.Select(registry.ToSyntheticTool).ToList());
    }

    private static BuiltinToolContext TestCtx() =>
        new("u1", null, null, Path.GetTempPath(), Path.GetTempPath());

    private static string SseCalls(params string[] names) =>
        SseCallsWithIds(names.Select((n, i) => ("c" + i, n)).ToArray());

    private static string SseCallsWithIds(params (string Id, string Name)[] calls) =>
        "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":["
        + string.Join(",", calls.Select((call, i) =>
            "{\"index\":" + i + ",\"id\":" + JsonSerializer.Serialize(call.Id)
            + ",\"type\":\"function\",\"function\":{\"name\":"
            + JsonSerializer.Serialize(call.Name)
            + ",\"arguments\":\"{}\"}}"))
        + "]}}]}\n\ndata: [DONE]\n\n";

    [Test]
    public async Task RunToolLoop_ResultadoTransformado_EntraNoHistoricoAntesDoFooter()
    {
        // SPEC-20261218-tool-result-injection-probe RF-001/RF-002: a
        // transformação de segurança acontece antes do histórico/provider
        // e antes do footer operacional, sem esconder o output original.
        var (executor, tools) = NewExecutorWith(
            [new FakeReadTool("t1", 1)]);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCalls("builtin_t1"), 0),
             (200, Sse("fim"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var seenByCallback = string.Empty;
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnResultAsync: (_, output, _, _, _) =>
            {
                seenByCallback = output;
                return Task.CompletedTask;
            },
            ToolResultFooter: "FOOTER",
            TransformToolResultAsync: (_, output, _) =>
                Task.FromResult(output + "\n\nprobe-warning"));

        var outcome = await ChatPipeline.RunToolLoopAsync(
            ToolReq(), tools, executor, NewService(), default,
            new ChatPipeline.ToolLoopOptions(callbacks,
                BuiltinContext: TestCtx(),
                UserId: "u1", Log: NullLogger.Instance));

        var toolMessage = outcome!.ToolMessages.Single(m => m.Role == "tool");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(seenByCallback, Is.EqualTo("ok-t1\n\nprobe-warning"));
            Assert.That(toolMessage.Content,
                Is.EqualTo("ok-t1\n\nprobe-warning\n\nFOOTER"));
        }
    }

    [Test]
    public async Task RunToolLoop_ResultadoNegado_NaoPassaPelaTransformacao()
    {
        // SPEC-20261218 RF-001 edge: deny do gate não é conteúdo externo
        // executado; a sonda não deve gastar scan nem adicionar warning.
        var (executor, tools) = NewExecutorWith(
            [new FakeReadTool("t1", 1)]);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCalls("builtin_t1"), 0),
             (200, Sse("fim"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var transformCalls = 0;
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            GateAsync: (_, _) => Task.FromResult(ToolGateDecision.Deny),
            TransformToolResultAsync: (_, output, _) =>
            {
                transformCalls++;
                return Task.FromResult(output + "\n\nprobe-warning");
            });

        var outcome = await ChatPipeline.RunToolLoopAsync(
            ToolReq(), tools, executor, NewService(), default,
            new ChatPipeline.ToolLoopOptions(callbacks,
                BuiltinContext: TestCtx(),
                UserId: "u1", Log: NullLogger.Instance));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(transformCalls, Is.Zero);
            Assert.That(outcome!.ToolMessages.Single(m => m.Role == "tool").Content,
                Does.Not.Contain("probe-warning"));
        }
    }

    [Test]
    public async Task RunToolLoop_ResultadoNegado_PropagaMetadataParaEnvelope()
    {
        // Covers RF-001/AC-01: denial do gate com metadata preserva somente
        // os campos seguros no runtime.error do envelope unificado.
        var (executor, tools) = NewExecutorWith(
            [new FakeReadTool("t1", 1)]);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCalls("builtin_t1"), 0),
             (200, Sse("fim"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var metadata = JsonSerializer.SerializeToElement(new
        {
            errorCode = "approval_denied",
            errorRetryable = false,
        });
        JsonElement? published = null;
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            GateAsync: (_, _) => Task.FromResult(
                new ToolGateDecision(false, Result: metadata)),
            OnResultAsync: (_, _, result, _, _) =>
            {
                published = result;
                return Task.CompletedTask;
            });

        var outcome = await ChatPipeline.RunToolLoopAsync(
            ToolReq(), tools, executor, NewService(), CancellationToken.None,
            new ChatPipeline.ToolLoopOptions(callbacks,
                BuiltinContext: TestCtx(),
                UserId: "u1", Log: NullLogger.Instance,
                UnifiedToolResultEnvelope: true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.Not.Null);
            Assert.That(published, Is.Not.Null);
            var runtime = published!.Value.GetProperty("runtime");
            Assert.That(runtime.GetProperty("invocationId").GetString(),
                Does.Match("^inv-[0-9a-f]{32}$"));
            Assert.That(runtime.GetProperty("providerCallId").GetString(), Is.EqualTo("c0"));
            var error = runtime.GetProperty("error");
            Assert.That(error.GetProperty("code").GetString(), Is.EqualTo("approval_denied"));
            Assert.That(error.GetProperty("retryable").GetBoolean(), Is.False);
        }
    }

    [Test]
    public async Task RunToolLoop_InvocacaoCanonica_ProjetaIdsSemTrocarCallId()
    {
        // Covers SPEC-20261224-tool-invocation-identity RF-001/RF-003/AC-02.
        var (executor, tools) = NewExecutorWith(
            [new FakeReadTool("t1", 1)]);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCalls("builtin_t1"), 0),
             (200, Sse("fim"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        JsonElement? published = null;
        string? outerCallId = null;
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnResultAsync: (call, _, result, _, _) =>
            {
                outerCallId = call.Id;
                published = result;
                return Task.CompletedTask;
            });

        var outcome = await ChatPipeline.RunToolLoopAsync(
            ToolReq(), tools, executor, NewService(), CancellationToken.None,
            new ChatPipeline.ToolLoopOptions(callbacks,
                BuiltinContext: TestCtx(),
                UserId: "u1", Log: NullLogger.Instance,
                UnifiedToolResultEnvelope: true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.Not.Null);
            Assert.That(published, Is.Not.Null);
            Assert.That(outerCallId, Is.EqualTo("c0"));
            var runtime = published!.Value.GetProperty("runtime");
            Assert.That(runtime.GetProperty("invocationId").GetString(),
                Does.Match("^inv-[0-9a-f]{32}$"));
            Assert.That(runtime.GetProperty("providerCallId").GetString(), Is.EqualTo("c0"));
        }
    }

    [Test]
    public async Task RunToolLoop_InvocacaoCanonica_ParaleloComIdsDuplicados_ContextosDistintos()
    {
        // Covers SPEC-20261224-tool-invocation-identity RF-001/RF-002/AC-01/AC-04.
        var contexts = new ConcurrentQueue<BuiltinToolContext>();
        var fake = new FakeReadTool("t1", 1, contexts: contexts);
        var (executor, tools) = NewExecutorWith([fake]);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCallsWithIds(("dup", "builtin_t1"), ("dup", "builtin_t1")), 0),
             (200, Sse("fim"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var published = new List<JsonElement?>();
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnResultAsync: (_, _, result, _, _) =>
            {
                published.Add(result);
                return Task.CompletedTask;
            });
        var baseContext = TestCtx();

        var outcome = await ChatPipeline.RunToolLoopAsync(
            ToolReq(), tools, executor, NewService(), CancellationToken.None,
            new ChatPipeline.ToolLoopOptions(callbacks,
                BuiltinContext: baseContext,
                UserId: "u1", Log: NullLogger.Instance,
                UnifiedToolResultEnvelope: true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.Not.Null);
            Assert.That(contexts, Has.Count.EqualTo(2));
            Assert.That(baseContext.InvocationId, Is.Null);
            Assert.That(baseContext.ProviderCallId, Is.Null);
            var contextIds = contexts.Select(c => c.InvocationId).ToArray();
            Assert.That(contextIds.All(id =>
                id is not null && Regex.IsMatch(id, "^inv-[0-9a-f]{32}$")), Is.True);
            Assert.That(contextIds[0], Is.Not.EqualTo(contextIds[1]));
            Assert.That(contexts.Select(c => c.ProviderCallId), Is.All.EqualTo("dup"));
            var runtimeIds = published.Select(p =>
                p!.Value.GetProperty("runtime").GetProperty("invocationId").GetString()).ToArray();
            Assert.That(runtimeIds, Is.EquivalentTo(contextIds));
        }
    }

    [Test]
    public async Task RunToolLoop_InvocacaoCanonica_RepairDeArgs_PreservaIdentidadeAtePublicacao()
    {
        // Covers SPEC-20261224-tool-invocation-identity RF-001/AC-03.
        var contexts = new ConcurrentQueue<BuiltinToolContext>();
        var fake = new FakeReadTool("t1", 1, contexts: contexts);
        var (executor, tools) = NewExecutorWith([fake]);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCallArgs("builtin_t1", "{"), 0),
             (200, Sse("fim"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        JsonElement? published = null;
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnResultAsync: (_, _, result, _, _) =>
            {
                published = result;
                return Task.CompletedTask;
            });

        var outcome = await ChatPipeline.RunToolLoopAsync(
            ToolReq(), tools, executor, NewService(), CancellationToken.None,
            new ChatPipeline.ToolLoopOptions(callbacks,
                BuiltinContext: TestCtx(),
                UserId: "u1", Log: NullLogger.Instance,
                UnifiedToolResultEnvelope: true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.Not.Null);
            Assert.That(contexts, Has.Count.EqualTo(1));
            Assert.That(published, Is.Not.Null);
            var invocationId = published!.Value.GetProperty("runtime")
                .GetProperty("invocationId").GetString();
            Assert.That(invocationId, Does.Match("^inv-[0-9a-f]{32}$"));
            Assert.That(contexts.Single().InvocationId, Is.EqualTo(invocationId));
            Assert.That(contexts.Single().ProviderCallId, Is.EqualTo("c0"));
        }
    }

    [Test]
    public async Task RunToolLoop_InvocacaoCanonica_RetriesInternos_MantemMesmaIdentidade()
    {
        // Covers SPEC-20261224-tool-invocation-identity RF-001/RF-002/AC-03.
        var contexts = new ConcurrentQueue<BuiltinToolContext>();
        var fake = new FakeReadTool("t1", 1, throws: true, contexts: contexts);
        var (executor, tools) = NewExecutorWith([fake]);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCalls("builtin_t1"), 0),
             (200, Sse("fim"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var outcome = await ChatPipeline.RunToolLoopAsync(
            ToolReq(), tools, executor, NewService(), CancellationToken.None,
            new ChatPipeline.ToolLoopOptions(new ChatPipeline.ToolLoopCallbacks(),
                BuiltinContext: TestCtx(),
                UserId: "u1", Log: NullLogger.Instance,
                UnifiedToolResultEnvelope: true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.Not.Null);
            Assert.That(contexts, Has.Count.EqualTo(3));
            Assert.That(contexts.Select(c => c.InvocationId).Distinct().Count(), Is.EqualTo(1));
            Assert.That(contexts.Select(c => c.ProviderCallId), Is.All.EqualTo("c0"));
        }
    }

    [Test]
    public async Task RunToolLoop_InvocacaoCanonica_ProviderIdInseguro_OmiteCorrelacao()
    {
        // Covers SPEC-20261224-tool-invocation-identity RF-003/AC-05.
        var (executor, tools) = NewExecutorWith(
            [new FakeReadTool("t1", 1)]);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCallsWithIds(("CALL-UPPER", "builtin_t1")), 0),
             (200, Sse("fim"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        JsonElement? published = null;
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnResultAsync: (_, _, result, _, _) =>
            {
                published = result;
                return Task.CompletedTask;
            });

        var outcome = await ChatPipeline.RunToolLoopAsync(
            ToolReq(), tools, executor, NewService(), CancellationToken.None,
            new ChatPipeline.ToolLoopOptions(callbacks,
                BuiltinContext: TestCtx(),
                UserId: "u1", Log: NullLogger.Instance,
                UnifiedToolResultEnvelope: true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.Not.Null);
            Assert.That(published, Is.Not.Null);
            var runtime = published!.Value.GetProperty("runtime");
            Assert.That(runtime.GetProperty("invocationId").GetString(),
                Does.Match("^inv-[0-9a-f]{32}$"));
            Assert.That(runtime.TryGetProperty("providerCallId", out _), Is.False);
        }
    }

    [Test]
    public async Task RunToolLoop_BatchParalelo_ConcorrenciaEOrdem()
    {
        // 3 leituras num único round: executam concorrentes (max ≥2) e as
        // tool messages saem na ordem exata das calls.
        var probe = new ConcurrencyProbe();
        IBuiltinChatTool[] builtins =
        [
            new FakeReadTool("t1", 250, probe),
            new FakeReadTool("t2", 250, probe),
            new FakeReadTool("t3", 250, probe),
        ];
        var (executor, tools) = NewExecutorWith(builtins);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCalls("builtin_t1", "builtin_t2", "builtin_t3"), 0),
             (200, Sse("fim"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var outcome = await ChatPipeline.RunToolLoopAsync(ToolReq(), tools, executor, NewService(), CancellationToken.None, new ChatPipeline.ToolLoopOptions(new ChatPipeline.ToolLoopCallbacks(), TestCtx(), UserId: "u1", Log: NullLogger.Instance, MaxSteps: 5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(probe.Max, Is.GreaterThanOrEqualTo(2),
                "3 leituras sequenciais não chegariam a 2 em paralelo");
            Assert.That(
                outcome!.ToolMessages.Where(m => m.Role == "tool")
                    .Select(m => m.Content).ToArray(),
                Is.EqualTo(OkT1OkT2OkT3Array));
            Assert.That(outcome.FinalContent, Is.EqualTo("fim"));
        }
    }

    [Test]
    public async Task RunToolLoop_BatchMisto_ParticaoContigua()
    {
        // [s1,s2,m1,s3,s4]: grupos {s1,s2} e {s3,s4} concorrentes, m1
        // sequencial no meio — ordem de resultado = ordem das calls.
        var probe = new ConcurrencyProbe();
        IBuiltinChatTool[] builtins =
        [
            new FakeReadTool("s1", 200, probe),
            new FakeReadTool("s2", 200, probe),
            new FakeMutatingTool("m1"),
            new FakeReadTool("s3", 200, probe),
            new FakeReadTool("s4", 200, probe),
        ];
        var (executor, tools) = NewExecutorWith(builtins);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCalls(
                "builtin_s1", "builtin_s2", "builtin_m1",
                "builtin_s3", "builtin_s4"), 0),
             (200, Sse("fim"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var outcome = await ChatPipeline.RunToolLoopAsync(ToolReq(), tools, executor, NewService(), CancellationToken.None, new ChatPipeline.ToolLoopOptions(new ChatPipeline.ToolLoopCallbacks(), TestCtx(), UserId: "u1", Log: NullLogger.Instance, MaxSteps: 5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(probe.Max, Is.EqualTo(2),
                "cada run contíguo de leituras chega a 2 concorrentes");
            Assert.That(
                outcome!.ToolMessages.Where(m => m.Role == "tool")
                    .Select(m => m.Content).ToArray(),
                Is.EqualTo(OkS1OkS2MutM1OkS3Array));
        }
    }

    [Test]
    public async Task RunToolLoop_DenyMidBatch_NaoCancelaIrmas()
    {
        // Gate nega a call do meio do grupo paralelo — as irmãs completam
        // e o deny ocupa a posição da call.
        var probe = new ConcurrencyProbe();
        IBuiltinChatTool[] builtins =
        [
            new FakeReadTool("t1", 100, probe),
            new FakeReadTool("t2", 100, probe),
            new FakeReadTool("t3", 100, probe),
        ];
        var (executor, tools) = NewExecutorWith(builtins);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCalls("builtin_t1", "builtin_t2", "builtin_t3"), 0),
             (200, Sse("fim"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            GateAsync: (call, _) => Task.FromResult(
                call.Name == "builtin_t2"
                    ? ToolGateDecision.Deny : ToolGateDecision.Allow));

        var outcome = await ChatPipeline.RunToolLoopAsync(ToolReq(), tools, executor, NewService(), CancellationToken.None, new ChatPipeline.ToolLoopOptions(callbacks, TestCtx(), UserId: "u1", Log: NullLogger.Instance, MaxSteps: 5));

        var results = outcome!.ToolMessages.Where(m => m.Role == "tool")
            .Select(m => m.Content).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results, Has.Length.EqualTo(3));
            Assert.That(results[0], Is.EqualTo("ok-t1"));
            Assert.That(results[1], Does.Contain("negada"));
            Assert.That(results[2], Is.EqualTo("ok-t3"));
        }
    }

    [Test]
    public async Task RunToolLoop_MaxParallelCap_NuncaPassaDoLimite()
    {
        var probe = new ConcurrencyProbe();
        var builtins = Enumerable.Range(1, 5)
            .Select(i => new FakeReadTool($"t{i}", 150, probe))
            .Cast<IBuiltinChatTool>().ToArray();
        var (executor, tools) = NewExecutorWith(builtins);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCalls([.. builtins.Select(b => $"builtin_{b.Name}")]), 0),
             (200, Sse("fim"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var outcome = await ChatPipeline.RunToolLoopAsync(ToolReq(), tools, executor, NewService(), CancellationToken.None, new ChatPipeline.ToolLoopOptions(new ChatPipeline.ToolLoopCallbacks(), TestCtx(), UserId: "u1", Log: NullLogger.Instance, MaxSteps: 5, MaxParallelTools: 2));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(probe.Max, Is.EqualTo(2));
            Assert.That(
                outcome!.ToolMessages.Count(m => m.Role == "tool"),
                Is.EqualTo(5));
        }
        // O cap também sai da config BuiltinTools:MaxParallel no registry.
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?> { ["BuiltinTools:MaxParallel"] = "2" })
            .Build();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(new BuiltinToolRegistry([], cfg).MaxParallel, Is.EqualTo(2));
            Assert.That(new BuiltinToolRegistry(
                [], new ConfigurationBuilder().Build()).MaxParallel, Is.EqualTo(4));
        }
    }

    [Test]
    public async Task RunToolLoop_ParaleloUmaFalha_ErroNaPosicao()
    {
        var probe = new ConcurrencyProbe();
        IBuiltinChatTool[] builtins =
        [
            new FakeReadTool("t1", 50, probe),
            new FakeReadTool("t2", 50, probe, throws: true),
            new FakeReadTool("t3", 50, probe),
        ];
        var (executor, tools) = NewExecutorWith(builtins);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCalls("builtin_t1", "builtin_t2", "builtin_t3"), 0),
             (200, Sse("fim"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var outcome = await ChatPipeline.RunToolLoopAsync(ToolReq(), tools, executor, NewService(), CancellationToken.None, new ChatPipeline.ToolLoopOptions(new ChatPipeline.ToolLoopCallbacks(), TestCtx(), UserId: "u1", Log: NullLogger.Instance, MaxSteps: 5));

        var results = outcome!.ToolMessages.Where(m => m.Role == "tool")
            .Select(m => m.Content).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results[0], Is.EqualTo("ok-t1"));
            Assert.That(results[1], Does.Contain("falhou-t2"));
            Assert.That(results[2], Is.EqualTo("ok-t3"));
        }
    }

    [Test]
    public async Task RunToolLoop_CancelamentoParalelo_PublicaOutcomesTerminaisIndependentes()
    {
        // SPEC-20261224-tool-cancellation-terminal RF-002/RF-003/RF-004: cada
        // invocação em voo vira outcome terminal próprio antes do cancelamento sair.
        var startedCount = 2;
        var allStarted = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        void Entered()
        {
            if (Interlocked.Decrement(ref startedCount) == 0)
            {
                allStarted.TrySetResult(null);
            }
        }

        IBuiltinChatTool[] builtins =
        [
            new FakeReadTool("t1", 10_000, entered: Entered),
            new FakeReadTool("t2", 10_000, entered: Entered),
        ];
        var (executor, tools) = NewExecutorWith(builtins);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCalls("builtin_t1", "builtin_t2"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var sync = new object();
        var published = new List<JsonElement?>();
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnResultAsync: (_, _, result, _, publicationCt) =>
            {
                publicationCt.ThrowIfCancellationRequested();
                lock (sync)
                {
                    published.Add(result);
                }
                return Task.CompletedTask;
            });

        using var cts = new CancellationTokenSource();
        var runTask = ChatPipeline.RunToolLoopAsync(
            ToolReq(), tools, executor, NewService(), cts.Token,
            new ChatPipeline.ToolLoopOptions(callbacks, TestCtx(), UserId: "u1",
                Log: NullLogger.Instance, MaxSteps: 5,
                UnifiedToolResultEnvelope: true));
        await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        await cts.CancelAsync();

        var cancelamento = await Assert.CatchAsync<OperationCanceledException>(
            async () => await runTask);
        Assert.That(cancelamento, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(published, Has.Count.EqualTo(2));
            var results = published.Select(p => p!.Value).ToArray();
            Assert.That(results.Select(r =>
                r.GetProperty("runtime").GetProperty("tool").GetString()),
                Is.EqualTo(BuiltinT1BuiltinT2Array));
            foreach (var result in results)
            {
                Assert.That(result.GetProperty("errorCode").GetString(),
                    Is.EqualTo("tool_cancelled"));
                Assert.That(result.GetProperty("errorRetryable").GetBoolean(), Is.False);
                var runtime = result.GetProperty("runtime");
                Assert.That(runtime.GetProperty("status").GetString(),
                    Is.EqualTo("cancelled"));
                Assert.That(runtime.GetProperty("error").GetProperty("code").GetString(),
                    Is.EqualTo("tool_cancelled"));
                Assert.That(runtime.GetProperty("error").GetProperty("retryable").GetBoolean(),
                    Is.False);
            }
        }
    }

    [Test]
    public async Task RunToolLoop_CancelamentoComCap_NaoFabricaCallsPosteriores()
    {
        // SPEC-20261224-tool-cancellation-terminal AC: quem esperava o cap
        // recebe outcome cancelado; grupos posteriores não são fabricados.
        var startedCount = 2;
        var allStarted = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        void Entered()
        {
            if (Interlocked.Decrement(ref startedCount) == 0)
            {
                allStarted.TrySetResult(null);
            }
        }

        var mutating = new FakeMutatingTool("m1");
        IBuiltinChatTool[] builtins =
        [
            new FakeReadTool("t1", 10_000, entered: Entered),
            new FakeReadTool("t2", 10_000, entered: Entered),
            new FakeReadTool("t3", 10_000),
            mutating,
            new FakeReadTool("t4", 10_000),
        ];
        var (executor, tools) = NewExecutorWith(builtins);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCalls("builtin_t1", "builtin_t2", "builtin_t3",
                "builtin_m1", "builtin_t4"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var published = new List<JsonElement?>();
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnResultAsync: (_, _, result, _, publicationCt) =>
            {
                publicationCt.ThrowIfCancellationRequested();
                published.Add(result);
                return Task.CompletedTask;
            });

        using var cts = new CancellationTokenSource();
        var runTask = ChatPipeline.RunToolLoopAsync(
            ToolReq(), tools, executor, NewService(), cts.Token,
            new ChatPipeline.ToolLoopOptions(callbacks, TestCtx(), UserId: "u1",
                Log: NullLogger.Instance, MaxSteps: 5, MaxParallelTools: 2,
                UnifiedToolResultEnvelope: true));
        await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        await cts.CancelAsync();

        var cancelamento = await Assert.CatchAsync<OperationCanceledException>(
            async () => await runTask);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cancelamento, Is.Not.Null);
            Assert.That(published, Has.Count.EqualTo(3));
            Assert.That(published.Select(p =>
                p!.Value.GetProperty("runtime").GetProperty("tool").GetString()),
                Is.EqualTo(["builtin_t1", "builtin_t2", "builtin_t3"]));
            Assert.That(published.Select(p =>
                p!.Value.GetProperty("errorCode").GetString()),
                Is.All.EqualTo("tool_cancelled"));
            Assert.That(mutating.Calls, Is.Zero,
                "a call mutável do grupo posterior não pode iniciar");
        }
    }

    [Test]
    public async Task RunToolLoop_CancelamentoDuranteBackoff_PublicaOutcomeTerminal()
    {
        // SPEC-20261224-tool-cancellation-terminal RF-001: cancelamento no
        // backoff de retry ainda pertence à invocation em voo — não vira erro genérico.
        var failed = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var (executor, tools) = NewExecutorWith(
            [new FakeReadTool("t1", 1, throws: true,
                failing: () => failed.TrySetResult(null))]);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCalls("builtin_t1"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var published = new List<JsonElement?>();
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnResultAsync: (_, _, result, _, publicationCt) =>
            {
                publicationCt.ThrowIfCancellationRequested();
                published.Add(result);
                return Task.CompletedTask;
            });

        using var cts = new CancellationTokenSource();
        var runTask = ChatPipeline.RunToolLoopAsync(
            ToolReq(), tools, executor, NewService(), cts.Token,
            new ChatPipeline.ToolLoopOptions(callbacks, TestCtx(), UserId: "u1",
                Log: NullLogger.Instance, MaxSteps: 5));
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        await cts.CancelAsync();

        var cancelamento = await Assert.CatchAsync<OperationCanceledException>(
            async () => await runTask);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cancelamento, Is.Not.Null);
            Assert.That(published, Has.Count.EqualTo(1));
            Assert.That(published[0]!.Value.GetProperty("errorCode").GetString(),
                Is.EqualTo("tool_cancelled"));
            Assert.That(published[0]!.Value.GetProperty("errorRetryable").GetBoolean(),
                Is.False);
        }
    }

    [Test]
    public async Task RunToolLoop_CancelamentoSequencial_PublicaOutcomeAntesDePropagar()
    {
        // SPEC-20261224-tool-cancellation-terminal RF-001/RF-003: o caminho
        // sequencial também publica o outcome terminal antes de relançar OCE.
        var started = new TaskCompletionSource<object?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var (executor, tools) = NewExecutorWith(
            [new FakeReadTool("t1", 10_000, entered: () => started.TrySetResult(null))]);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCalls("builtin_t1"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var published = new List<JsonElement?>();
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnResultAsync: (_, _, result, _, publicationCt) =>
            {
                publicationCt.ThrowIfCancellationRequested();
                published.Add(result);
                return Task.CompletedTask;
            });

        using var cts = new CancellationTokenSource();
        var runTask = ChatPipeline.RunToolLoopAsync(
            ToolReq(), tools, executor, NewService(), cts.Token,
            new ChatPipeline.ToolLoopOptions(callbacks, TestCtx(), UserId: "u1",
                Log: NullLogger.Instance, MaxSteps: 5));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        await cts.CancelAsync();

        var cancelamento = await Assert.CatchAsync<OperationCanceledException>(
            async () => await runTask);
        Assert.That(cancelamento, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(published, Has.Count.EqualTo(1));
            var result = published[0]!.Value;
            Assert.That(result.GetProperty("errorCode").GetString(),
                Is.EqualTo("tool_cancelled"));
            Assert.That(result.GetProperty("errorRetryable").GetBoolean(), Is.False);
            string[] expectedKeys = ["errorCode", "errorRetryable"];
            Assert.That(result.EnumerateObject().Select(p => p.Name),
                Is.EquivalentTo(expectedKeys),
                "metadata de cancelamento não pode carregar output/args/exceção/paths");
            Assert.That(result.GetRawText(), Does.Not.Contain("operation was canceled"));
        }
    }

    [Test]
    public async Task RunToolLoop_GateOutputResult_PropagaMetadataEstruturada()
    {
        // Covers RF-002/AC-01: metadata estruturada emitida por um shortcut
        // de gate chega a tool_result sem virar texto nem copiar arguments.
        var tool = new FakeMutatingTool("t_gate");
        var (executor, tools) = NewExecutorWith([tool]);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCalls("builtin_t_gate"), 0),
             (200, Sse("fim"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);
        var marker = JsonSerializer.SerializeToElement(new
        {
            retryToolCall = true,
            schemaLoaded = true,
            reason = "deferred_tool_schema_loaded",
        });
        JsonElement? observed = null;
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            GateAsync: (_, _) => Task.FromResult(
                new ToolGateDecision(true, Output: "reemitir", Result: marker)),
            OnResultAsync: (_, _, result, _, _) =>
            {
                observed = result;
                return Task.CompletedTask;
            });

        var outcome = await ChatPipeline.RunToolLoopAsync(
            ToolReq(), tools, executor, NewService(), CancellationToken.None,
            new ChatPipeline.ToolLoopOptions(
                callbacks, TestCtx(), UserId: "u1",
                Log: NullLogger.Instance, MaxSteps: 5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tool.Calls, Is.Zero);
            Assert.That(observed, Is.Not.Null);
            Assert.That(observed!.Value.GetProperty("retryToolCall").GetBoolean(), Is.True);
            Assert.That(outcome!.ToolMessages.Single(m => m.Role == "tool").Content,
                Is.EqualTo("reemitir"));
        }
    }

    // ---- Autonomia: retry de tool que lança exceção + auto-continue
    // quando o turno encerra com tarefas abertas no todo_write ----

    /// <summary>Tool que lança <paramref name="failures"/> vezes e só então
    /// responde — mede o loop de 3 tentativas do ExecuteCallAsync.</summary>
    private sealed class FlakyTool(int failures) : IBuiltinChatTool
    {
        public int Calls;
        public string Name => "flaky";
        public string Description => "fake flaky";
        public string ParametersJson => "{}";
        public ApprovalTier Tier => ApprovalTier.Read;
        public Task<BuiltinToolResult> ExecuteAsync(
            JsonElement args, BuiltinToolContext context, CancellationToken ct) =>
            ++Calls <= failures
                ? throw new IOException($"transiente-{Calls}")
                : Task.FromResult(new BuiltinToolResult("recuperou"));
    }

    /// <summary>SSE de uma tool call com argumentos reais (o helper
    /// <see cref="SseCalls"/> fixa <c>"{}"</c>).</summary>
    private static string SseCallArgs(string name, string argsJson) =>
        "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{"
        + "\"index\":0,\"id\":\"c0\",\"type\":\"function\",\"function\":{\"name\":\""
        + name + "\",\"arguments\":" + JsonSerializer.Serialize(argsJson)
        + "}}]}}]}\n\ndata: [DONE]\n\n";

    /// <summary>SSE de tool call seguida de finish reason explícito.</summary>
    private static string SseCallArgsFinish(string name, string argsJson, string finishReason) =>
        "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{"
        + "\"index\":0,\"id\":\"c0\",\"type\":\"function\",\"function\":{\"name\":\""
        + name + "\",\"arguments\":" + JsonSerializer.Serialize(argsJson)
        + "}}]}}]}\n\n"
        + "data: {\"choices\":[{\"index\":0,\"finish_reason\":\"" + finishReason
        + "\",\"delta\":{}}]}\n\ndata: [DONE]\n\n";

    [Test]
    public async Task RunToolLoop_ToolLancaExcecao_RetentaAte3()
    {
        // Exceção de execução (IO/rede) não derruba a run: retenta com
        // backoff até 3 tentativas — aqui a 3ª consegue.
        var flaky = new FlakyTool(2);
        var (executor, tools) = NewExecutorWith([flaky]);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCalls("builtin_flaky"), 0), (200, Sse("fim"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var outcome = await ChatPipeline.RunToolLoopAsync(ToolReq(), tools, executor, NewService(), CancellationToken.None, new ChatPipeline.ToolLoopOptions(new ChatPipeline.ToolLoopCallbacks(), TestCtx(), UserId: "u1", Log: NullLogger.Instance, MaxSteps: 5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(flaky.Calls, Is.EqualTo(3), "2 falhas + sucesso na 3ª");
            string[] expectedToolOutputs = ["recuperou"];
            Assert.That(outcome!.ToolMessages.Where(m => m.Role == "tool")
                .Select(m => m.Content), Is.EqualTo(expectedToolOutputs));
            Assert.That(outcome.FinalContent, Is.EqualTo("fim"));
        }
    }

    [Test]
    public async Task RunToolLoop_ToolSempreFalha_Esgota3Tentativas()
    {
        // Falha permanente: exatamente 3 tentativas e o erro volta como
        // resultado da tool — a run segue e o modelo decide o próximo passo.
        var flaky = new FlakyTool(int.MaxValue);
        var (executor, tools) = NewExecutorWith([flaky]);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCalls("builtin_flaky"), 0), (200, Sse("fim"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var outcome = await ChatPipeline.RunToolLoopAsync(ToolReq(), tools, executor, NewService(), CancellationToken.None, new ChatPipeline.ToolLoopOptions(new ChatPipeline.ToolLoopCallbacks(), TestCtx(), UserId: "u1", Log: NullLogger.Instance, MaxSteps: 5));

        var toolText = outcome!.ToolMessages.Single(m => m.Role == "tool").Content;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(flaky.Calls, Is.EqualTo(3));
            Assert.That(toolText, Does.Contain("3 tentativas"));
            Assert.That(toolText, Does.Contain("transiente-"));
            Assert.That(outcome.FinalContent, Is.EqualTo("fim"));
        }
    }

    [Test]
    public async Task RunToolLoop_TodosPendentes_AutoContinuaSemPerguntar()
    {
        // O modelo fecha A e deixa B in_progress, depois encerra o turno —
        // o modo de falha "parou e perguntou se era para continuar". O loop
        // injeta 1 nudge de tarefas pendentes; o modelo re-planeja (fecha B)
        // e só então responde o texto final.
        var injected = new List<ChatCompletionMessage>();
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnMessagesAddedAsync: (msgs, _, _) =>
            {
                injected.AddRange(msgs);
                return Task.CompletedTask;
            });
        var (executor, tools) = NewExecutorWith([new TodoWriteBuiltinTool()]);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCallArgs("builtin_todo_write",
                "{\"todos\":[{\"content\":\"A\",\"status\":\"completed\"},"
                + "{\"content\":\"B\",\"status\":\"in_progress\"}]}"), 0),
             (200, Sse("Vou parar por aqui."), 0),
             (200, SseCallArgs("builtin_todo_write",
                "{\"todos\":[{\"content\":\"A\",\"status\":\"completed\"},"
                + "{\"content\":\"B\",\"status\":\"completed\"}]}"), 0),
             (200, Sse("Tudo feito."), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var outcome = await ChatPipeline.RunToolLoopAsync(ToolReq(), tools, executor, NewService(), CancellationToken.None, new ChatPipeline.ToolLoopOptions(callbacks, TestCtx(), UserId: "u1", Log: NullLogger.Instance, MaxSteps: 10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome!.FinalContent, Is.EqualTo("Tudo feito."));
            Assert.That(injected.Count(m =>
                m.Role == "user" && m.Content?.Contains("pendente") == true),
                Is.EqualTo(1), "exatamente 1 nudge de tarefas pendentes");
            Assert.That(_requests.Count(r => r.Path == "/chat/completions"),
                Is.EqualTo(4), "tool + texto + tool + texto final");
        }
    }

    [Test]
    public async Task RunToolLoop_TodosPendentes_RespeitaCapDeNudges()
    {
        // Modelo insiste em encerrar com a lista aberta: após 3 nudges o
        // loop desiste de insistir e devolve a resposta — nunca loop infinito.
        var injected = new List<ChatCompletionMessage>();
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnMessagesAddedAsync: (msgs, _, _) =>
            {
                injected.AddRange(msgs);
                return Task.CompletedTask;
            });
        var (executor, tools) = NewExecutorWith([new TodoWriteBuiltinTool()]);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCallArgs("builtin_todo_write",
                "{\"todos\":[{\"content\":\"A\",\"status\":\"in_progress\"}]}"), 0),
             (200, Sse("paro1"), 0),
             (200, Sse("paro2"), 0),
             (200, Sse("paro3"), 0),
             (200, Sse("final"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var outcome = await ChatPipeline.RunToolLoopAsync(ToolReq(), tools, executor, NewService(), CancellationToken.None, new ChatPipeline.ToolLoopOptions(callbacks, TestCtx(), UserId: "u1", Log: NullLogger.Instance, MaxSteps: 10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome!.FinalContent, Is.EqualTo("final"));
            Assert.That(injected.Count(m =>
                m.Role == "user" && m.Content?.Contains("pendente") == true),
                Is.EqualTo(3), "3 nudges e para — o teto respeita o modelo");
            Assert.That(_requests.Count(r => r.Path == "/chat/completions"),
                Is.EqualTo(5));
        }
    }

    [Test]
    public async Task RunToolLoop_FalsoSucesso_NudgeExigeToolCallReal()
    {
        // Incidente a7ef2949/run a6ed008e: o modelo encerrou o turno com
        // comandos shell num bloco markdown + alegação "implementadas e
        // commitadas" — sem chamar nenhuma tool de execução. O guard
        // detecta a assinatura (fence shell + claim + todos pendentes) e
        // injeta o nudge exigindo a call real em vez de aceitar a prosa.
        var injected = new List<ChatCompletionMessage>();
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnMessagesAddedAsync: (msgs, _, _) =>
            {
                injected.AddRange(msgs);
                return Task.CompletedTask;
            });
        var (executor, tools) = NewExecutorWith([new TodoWriteBuiltinTool()]);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCallArgs("builtin_todo_write",
                "{\"todos\":[{\"content\":\"A\",\"status\":\"in_progress\"}]}"), 0),
             (200, Sse(J("Vou executar:\n\n```bash\ndotnet test\n"
                 + "git commit -m \"x\"\n```\n\nAs alterações foram "
                 + "implementadas e commitadas.")), 0),
             (200, SseCallArgs("builtin_todo_write",
                "{\"todos\":[{\"content\":\"A\",\"status\":\"completed\"}]}"), 0),
             (200, Sse("agora sim, de verdade"), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var outcome = await ChatPipeline.RunToolLoopAsync(
            ToolReq(), tools, executor, NewService(), CancellationToken.None,
            new ChatPipeline.ToolLoopOptions(callbacks, TestCtx(),
                UserId: "u1", Log: NullLogger.Instance, MaxSteps: 10));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome!.FinalContent, Is.EqualTo("agora sim, de verdade"));
            Assert.That(injected.Any(m =>
                m.Role == "user" && m.Content?.Contains("NÃO rodaram") == true),
                Is.True, "nudge de falso sucesso injetado");
            Assert.That(_requests.Count(r => r.Path == "/chat/completions"),
                Is.EqualTo(4), "tool + falso sucesso + tool + final");
        }
    }

    [Test]
    public async Task RunToolLoop_BashSemClaimOuSemTodos_RespostaPassa()
    {
        // Bloco shell SEM alegação de conclusão não é falso sucesso —
        // segue o fluxo normal (nudge de pendentes, não o específico);
        // e claim com a lista fechada também passa direto.
        var injected = new List<ChatCompletionMessage>();
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnMessagesAddedAsync: (msgs, _, _) =>
            {
                injected.AddRange(msgs);
                return Task.CompletedTask;
            });
        var (executor, tools) = NewExecutorWith([new TodoWriteBuiltinTool()]);
        _routeQueues["/chat/completions"] = new(
            [(200, SseCallArgs("builtin_todo_write",
                "{\"todos\":[{\"content\":\"A\",\"status\":\"completed\"}]}"), 0),
             (200, Sse(J("Exemplo de comando:\n\n```bash\ndotnet test\n```\n\n"
                 + "As alterações foram implementadas.")), 0)]);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var outcome = await ChatPipeline.RunToolLoopAsync(
            ToolReq(), tools, executor, NewService(), CancellationToken.None,
            new ChatPipeline.ToolLoopOptions(callbacks, TestCtx(),
                UserId: "u1", Log: NullLogger.Instance, MaxSteps: 5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(injected.Any(m =>
                m.Content?.Contains("NÃO rodaram") == true),
                Is.False, "lista fechada: claim não dispara o guard");
            Assert.That(outcome, Is.Not.Null);
        }
    }

    // ---- SPEC-20261019-gemini-response-shape: parse defensivo de shape ----

    [Test]
    public async Task StreamOpenAiTools_ChunkEscalar_Sobrevive()
    {
        // Repro do erro das runs 4b72fadd/accb84e6/d3aee8c1: chunk `data:`
        // escalar ("keepalive") ou campo fora de objeto fazia o indexer
        // lançar 'Object' esperado vs 'String' e derrubava a run inteira.
        _routes["/chat/completions"] = (200,
            "data: \"keepalive\"\n\n" +
            "data: 42\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"oi \"}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":[{\"type\":\"text\",\"text\":\"parts\"}]}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"), null, null);

        Assert.That(result!.Content, Is.EqualTo("oi parts"));
    }

    [Test]
    public async Task StreamGoogleTools_ChunkEscalar_Sobrevive()
    {
        _routes["/models/g1:streamGenerateContent"] = (200,
            "data: \"heartbeat\"\n\n" +
            "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"ok\"}]}}]}\n\n", 0);
        await SetProvidersAsync(new ProviderConnection("google", _mockUrl, "gk"));

        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("g1", connection: "google"), null, null);

        Assert.That(result!.Content, Is.EqualTo("ok"));
    }

    [Test]
    public async Task CompleteWithTools_OpenAi_ContentEmParts_Sobrevive()
    {
        // Gateway responde message.content como array de parts (shape
        // legítimo de multimodal) — o GetValue<string> cru quebrava.
        _routes["/chat/completions"] = (200,
            "{\"choices\":[{\"message\":{\"content\":[{\"type\":\"text\",\"text\":\"oi\"},{\"type\":\"text\",\"text\":\" la\"}]}}]}", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var result = await NewService().CompleteWithToolsAsync(Req("g", connection: "openai"));

        Assert.That(result!.Content, Is.EqualTo("oi la"));
    }

    [Test]
    public async Task StreamOpenAiTools_ErroMidStream_ViraErroDeProvider()
    {
        // `{"error":...}` no meio do SSE: erro honesto de provider para a
        // retry policy classificar — nunca descarte silencioso nem crash.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"oi\"}}]}\n\n" +
            "data: {\"error\":{\"message\":\"rate limited\",\"type\":\"rate_limit\"}}\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var ex = await Assert.ThrowsAsync<ProviderHttpException>(async () =>
            await NewService().CompleteWithToolsStreamingAsync(
                Req("m1", connection: "openai"), null, null));

        Assert.That(ex!.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
    }

    // ---- Tags de raciocínio inline / special tokens <|…|> ----
    // Paridade com DEFAULT_REASONING_TAGS do upstream + variante
    // <|channel>thought\n<channel|> observada em produção (chat 30b15271,
    // msgs 148/150 — token cru chegou no delta.content via OmniRoute→Gemini).

    [Test]
    public async Task StreamOpenAi_SemTools_ChannelThoughtNaoVaza()
    {
        // AC-01 (RF-001): o marcador real do incidente chega dentro de
        // delta.content no caminho sem tools — não pode vazar na UI.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"resp\\n\\n<|channel>thought\\n<channel|>segue\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var lines = await DrainAsync(NewService().StreamCompletionAsync(
            Req("m1", connection: "openai")));

        var all = string.Concat(lines);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(all, Does.Not.Contain("<|"));
            Assert.That(all, Does.Not.Contain("|>"));
            Assert.That(all, Does.Contain("resp"));
            Assert.That(all, Does.Contain("segue"));
        }
    }

    [Test]
    public async Task StreamOpenAiTools_ThinkInline_VaiPraReasoning()
    {
        // AC-02 (RF-001): <think>…</think> inline em content vai para o
        // canal de reasoning — nunca permanece no texto.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"<think>segredo</think>resposta\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var reasoning = new List<string>();
        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"),
            (d, _) => Task.CompletedTask,
            (r, _) => { reasoning.Add(r); return Task.CompletedTask; });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result!.Content, Is.EqualTo("resposta"));
            Assert.That(string.Concat(reasoning), Does.Contain("segredo"));
        }
    }

    [Test]
    public async Task StreamOpenAiTools_MarcadorQuebradoEntreChunks_NaoVaza()
    {
        // AC-03 (RF-003): "<|chan" + "nel|>y" — sufixo segurado até o
        // próximo chunk resolve o token sem vazar metade dele.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"x<|chan\"}}]}\n\n" +
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"nel|>y\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"), null, null);

        Assert.That(result!.Content, Is.EqualTo("xy"));
    }

    [Test]
    public async Task CompleteOpenAi_ThoughtBuffered_VaiPraReasoning()
    {
        // AC-04 (RF-004 buffered): resposta não-streamed com <thought>
        // inline — Content limpo e Reasoning povoado.
        _routes["/chat/completions"] = (200,
            "{\"choices\":[{\"message\":{\"content\":\"<thought>análise</thought>resposta\"}}]}", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var result = await NewService().CompleteWithToolsAsync(
            Req("m1", connection: "openai"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result!.Content, Is.EqualTo("resposta"));
            Assert.That(result.Reasoning, Is.EqualTo("análise"));
        }
    }

    [Test]
    public async Task StreamOpenAiTools_TokensOrfaos_Removidos()
    {
        // RF-002: special tokens harmony/ChatML sem bloco de raciocínio
        // são removidos onde aparecem.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"a<|im_start|>b<|end|>c<|channel|>d<|eot_id|>e\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"), null, null);

        Assert.That(result!.Content, Is.EqualTo("abcde"));
    }

    [Test]
    public async Task StreamOpenAiTools_TokenNoReasoning_Limpo()
    {
        // RF-002 no canal reasoning: token órfão também some do thinking.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"x<|im_end|>y\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var reasoning = new List<string>();
        await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"), null,
            (r, _) => { reasoning.Add(r); return Task.CompletedTask; });

        Assert.That(string.Concat(reasoning), Is.EqualTo("xy"));
    }

    [Test]
    public async Task StreamOpenAiTools_TagNaoFechada_Descartada()
    {
        // Edge (RF-001): bloco que o stream abandona no meio é descartado
        // como markup — o fragmento não vaza no final.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"texto <|channel>thought\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"), null, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result!.Content, Is.EqualTo("texto "));
            Assert.That(result.Content, Does.Not.Contain("<|"));
        }
    }

    [Test]
    public async Task StreamOpenAiTools_CaseVariantThought_Detectado()
    {
        // RF-001/edge: <Thought> (capitalizado) está na lista upstream.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"<Thought>ideia</Thought>b\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var reasoning = new List<string>();
        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"), null,
            (r, _) => { reasoning.Add(r); return Task.CompletedTask; });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result!.Content, Is.EqualTo("b"));
            Assert.That(string.Concat(reasoning), Does.Contain("ideia"));
        }
    }

    [Test]
    public async Task StreamOpenAiTools_TagsLegitimas_PassamIntactas()
    {
        // AC-05 (RF-002): markup normal sem pipe — <div>/<code>/<custom>
        // não é special token, passa intacto (sem over-strip).
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"use <div> e <code> ok <custom>\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"), null, null);

        Assert.That(result!.Content, Is.EqualTo("use <div> e <code> ok <custom>"));
    }

    [Test]
    public async Task StreamOpenAiTools_DsmlETokenJuntos()
    {
        // Edge: markup DSML + special token no mesmo chunk — DSML vira
        // call, token some, texto fica.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"a<｜DSML｜tool_calls><｜DSML｜invoke name=\\\"f\\\"></｜DSML｜invoke></｜DSML｜tool_calls><|channel|>b\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"), null, null);

        using (Assert.EnterMultipleScope())
        {
            string[] expectedToolNames = ["f"];
            Assert.That(result!.ToolCalls.Select(c => c.Name), Is.EqualTo(expectedToolNames));
            Assert.That(result.Content, Is.EqualTo("ab"));
        }
    }

    [Test]
    public async Task StreamOpenAiTools_Regressao_PayloadRealChat30b15271()
    {
        // RF-006: recorte real persistido na msg 150 do chat 30b15271 —
        // o delta.content cru do provider carregava o marcador inline.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"e **Stack Tecnológica**.\\n\\n<|channel>thought\\n<channel|>O arquivo foi criado\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var deltas = new List<string>();
        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"),
            (d, _) => { deltas.Add(d); return Task.CompletedTask; }, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result!.Content, Does.Not.Contain("<|"));
            Assert.That(result.Content, Does.Not.Contain("|>"));
            Assert.That(result.Content, Does.Contain("Stack Tecnológica"));
            Assert.That(result.Content, Does.Contain("O arquivo foi criado"));
            Assert.That(string.Concat(deltas), Does.Not.Contain("channel"));
        }
    }

    [Test]
    public async Task CompleteOllama_TagNoContentBuffered_Limpo()
    {
        // RF-004: Ollama buffered — message.content recebe a mesma
        // sanitização (gpt-oss no Ollama emite harmony <|…|>).
        _routes["/api/chat"] = (200,
            "{\"message\":{\"content\":\"oi<|channel>thought\\n<channel|> lá\"},\"done\":true}", 0);
        await SetConnectionsAsync([_mockUrl], [], []);

        var result = await NewService().CompleteWithToolsAsync(
            Req("m1", connection: "ollama"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Content, Does.Not.Contain("<|"));
            Assert.That(result.Content, Does.Contain("oi"));
            Assert.That(result.Content, Does.Contain("lá"));
        }
    }

    [Test]
    public async Task StreamOllamaTools_TokenNdjson_NaoVaza()
    {
        // RF-004: stream NDJSON do Ollama — token em message.content não
        // vaza no delta nem no Content final.
        _routes["/api/chat"] = (200,
            "{\"message\":{\"role\":\"assistant\",\"content\":\"a<|im_end|>b\"},\"done\":false}\n" +
            "{\"message\":{\"role\":\"assistant\",\"content\":\"c\"},\"done\":true}\n", 0);
        await SetConnectionsAsync([_mockUrl], [], []);

        var deltas = new List<string>();
        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "ollama"),
            (d, _) => { deltas.Add(d); return Task.CompletedTask; }, null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result!.Content, Is.EqualTo("abc"));
            Assert.That(string.Concat(deltas), Does.Not.Contain("<|"));
        }
    }

    [Test]
    public async Task ReasoningMarkupFilter_Strip_IdempotenteELimpa()
    {
        // RF-005: o Strip one-shot usado antes de persistir remove
        // marcadores e é seguro em texto já limpo.
        var sujo = "a<|channel>thought\n<channel|>b<|im_end|>c";
        var limpo = ReasoningMarkupFilter.Strip(sujo);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(limpo, Is.EqualTo("abc"));
            Assert.That(ReasoningMarkupFilter.Strip(limpo), Is.EqualTo(limpo));
            Assert.That(ReasoningMarkupFilter.Strip("texto <code>x</code>"),
                Is.EqualTo("texto <code>x</code>"));
        }
    }

    [Test]
    public async Task StreamOpenAiTools_HarmonyCompleto_RespostaPreservada()
    {
        // Harmony padrão: header de channel é controle; o conteúdo após
        // <|message|> é a resposta visível.
        _routes["/chat/completions"] = (200,
            "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"<|channel>analysis<|message|>resposta final\"}}]}\n\n" +
            "data: [DONE]\n\n", 0);
        await SetConnectionsAsync([], [_mockUrl], ["k"]);

        var result = await NewService().CompleteWithToolsStreamingAsync(
            Req("m1", connection: "openai"), null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result!.Content, Is.EqualTo("resposta final"));
            Assert.That(result.Content, Does.Not.Contain("<|"));
        }
    }

    [Test]
    public async Task Stream_Ollama_TruncadoSemDone_SoltaCaudaFiltrada()
    {
        // Stream NDJSON encerrado sem done:true (conexão cortada): o bloco
        // <|channel> não fechado que o filtro segurou não pode se perder —
        // o interno drena ao reasoning no delta de cauda antes do [DONE].
        _routes["/api/chat"] = (200,
            "{\"message\":{\"role\":\"assistant\",\"content\":\"vis<|channel>reason nunca fecha\"},\"done\":false}\n", 0);
        await SetConnectionsAsync([_mockUrl], [], []);

        var lines = await DrainAsync(
            NewService().StreamCompletionAsync(Req("m1", connection: "ollama")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lines[^1], Is.EqualTo("data: [DONE]"));
            var all = string.Concat(lines);
            Assert.That(all, Does.Not.Contain("<|"));
            Assert.That(all, Does.Not.Contain("channel>"));
            // Delta de cauda: o interno do bloco não fechado vira reasoning.
            var tail = JsonNode.Parse(lines[^2]["data: ".Length..])!;
            Assert.That(
                tail["choices"]![0]!["delta"]!["reasoning"]!.GetValue<string>(),
                Does.Contain("reason nunca fecha"));
            Assert.That(tail["choices"]![0]!["finish_reason"]!.GetValue<string>(),
                Is.EqualTo("stop"));
        }
    }

    [Test]
    public void BuildOpenAiMessage_RoleInternaCompaction_ViraUser()
    {
        // Marcador interno de compactação de contexto (Role="compaction")
        // não existe no contrato OpenAI — upstream rejeita com 400
        // ("role must be system, developer, user, assistant, tool, or
        // function"). No wire ele sai como "user" carregando o relatório.
        var node = ProviderService.BuildOpenAiMessage(
            new ChatCompletionMessage("compaction", "relatorio de contexto"),
            ProviderTypes.OpenAi);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(node["role"]!.GetValue<string>(), Is.EqualTo("user"));
            Assert.That(node["content"]!.GetValue<string>(),
                Is.EqualTo("relatorio de contexto"));
        }
    }

    [Test]
    public void BuildOpenAiMessage_RolesPadrao_PassamSemTraducao()
    {
        foreach (var role in new[] { "system", "developer", "user", "assistant", "tool" })
        {
            var node = ProviderService.BuildOpenAiMessage(
                new ChatCompletionMessage(role, "x"), ProviderTypes.OpenAi);
            Assert.That(node["role"]!.GetValue<string>(), Is.EqualTo(role), role);
        }
    }

    [Test]
    public async Task ListModels_TypedProviders500_RetornaVazio()
    {
        _routes["/v1/models"] = (500, "{}", 0);
        _routes["/models"] = (500, "{}", 0);
        await SetProvidersAsync(
            new ProviderConnection("anthropic", _mockUrl, "sk-ant-test"),
            new ProviderConnection("google", _mockUrl, "gk-test"));

        var models = await NewService().ListModelsAsync(CancellationToken.None);

        Assert.That(models, Is.Empty);
    }

    [Test]
    public async Task ListModels_TypedProvidersTimeout_RetornaVazio()
    {
        _routes["/v1/models"] = (200, "{}", 1_000);
        _routes["/models"] = (200, "{}", 1_000);
        _clientTimeout = TimeSpan.FromMilliseconds(150);
        await SetProvidersAsync(
            new ProviderConnection("anthropic", _mockUrl, "sk-ant-test"),
            new ProviderConnection("google", _mockUrl, "gk-test"));

        var models = await NewService().ListModelsAsync(CancellationToken.None);

        Assert.That(models, Is.Empty);
    }


    [Test]
    public async Task ListModels_OllamaLento_TimeoutIgnorado()
    {
        _routes["/api/tags"] = (200, "{}", 1_000);
        _clientTimeout = TimeSpan.FromMilliseconds(150);
        await SetConnectionsAsync([_mockUrl], [], []);

        var models = await NewService().ListModelsAsync(CancellationToken.None);

        Assert.That(models, Is.Empty);
    }

    [Test]
    public async Task ListModels_TypedProvidersIndisponiveis_RetornaVazio()
    {
        const string deadUrl = "http://127.0.0.1:1";
        await SetProvidersAsync(
            new ProviderConnection("anthropic", deadUrl, "sk-ant-test"),
            new ProviderConnection("google", deadUrl, "gk-test"));

        var models = await NewService().ListModelsAsync(CancellationToken.None);

        Assert.That(models, Is.Empty);
    }


}
