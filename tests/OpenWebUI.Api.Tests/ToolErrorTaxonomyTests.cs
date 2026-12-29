using System.Net;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Tools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261223-tool-error-taxonomy e SPEC-20261223-mcp-python-error-taxonomy:
/// erros do executor/MCP/Python carregam classificação machine-readable sem
/// depender do texto visível ao modelo.
/// </summary>
[TestFixture]
public sealed class ToolErrorTaxonomyTests
{
    private string _root = null!;
    private AppDbContext _db = null!;
    private static readonly string[] first = new[] { "errorCode", "errorRetryable" };

    [SetUp]
    public void SetUp()
    {
        _root = Path.Join(Path.GetTempPath(), $"owui-tool-errors-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={Path.Join(_root, "t.db")}").Options);
        _db.Database.EnsureCreated();
    }

    [TearDown]
    public void TearDown()
    {
        _db.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Limpeza best-effort.
        }
        catch (UnauthorizedAccessException)
        {
            // Limpeza best-effort.
        }
    }

    private ToolExecutor NewExecutor(
        HttpMessageHandler? handler = null,
        IConfiguration? pythonConfiguration = null,
        TimeSpan? mcpTimeout = null,
        TimeSpan? pythonTimeout = null,
        IReadOnlyList<IBuiltinChatTool>? builtinTools = null)
    {
        return new ToolExecutor(
            _db,
            new StubFactory(handler ?? new StaticHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("ok"),
                })),
            pythonTimeout is { } pyTimeout
                ? new PythonToolExecutor(
                    pythonConfiguration ?? new ConfigurationBuilder().Build(), pyTimeout)
                : new PythonToolExecutor(
                    pythonConfiguration ?? new ConfigurationBuilder().Build()),
            mcpTimeout is { } timeout
                ? new McpClientService(_db, TestCache.Create(), timeout)
                : new McpClientService(_db, TestCache.Create()),
            new BuiltinToolRegistry(builtinTools ?? [], new ConfigurationBuilder().Build()),
            new ConfigService(_db, TestCache.Create()));
    }

    private static Tool HttpTool(
        string name = "http_tool", string url = "http://tool.test/call") => new()
    {
        UserId = "u1",
        Name = name,
        SpecJson = "{\"type\":\"function\",\"function\":{\"name\":\"" + name
            + "\",\"parameters\":{\"type\":\"object\"}}}",
        Url = url,
        Enabled = true,
    };

    private static McpServer NewMcpServer(bool enabled = true) => new()
    {
        Id = "s1",
        UserId = "u1",
        Name = "alpha",
        Transport = "http",
        Url = "http://localhost:9/mcp",
        Enabled = enabled,
    };

    private async Task<Tool> SeedFakeMcpToolAsync(
        FakeMcpServer fake, string toolName, bool includeToken = true)
    {
        var server = NewMcpServer();
        server.Url = fake.Url;
        if (includeToken)
        {
            server.HeadersJson = "{\"X-Token\":\"segredo\"}";
        }
        _db.McpServers.Add(server);
        await _db.SaveChangesAsync();
        var tool = HttpTool(toolName);
        tool.Url = $"mcp://s1/{toolName}";
        return tool;
    }

    private static IConfiguration PythonConfig(string pythonPath) =>
        new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["PYTHON_PATH"] = pythonPath }).Build();

    private static bool HasPython() =>
        Environment.GetEnvironmentVariable("PATH")!.Split(Path.PathSeparator)
            .Any(dir => File.Exists(Path.Join(dir, "python3"))
                || File.Exists(Path.Join(dir, "python3.exe")));

    private static void AssertError(
        ToolExecutionOutcome outcome, string code, bool retryable,
        params string[] additionalMetadata)
    {
        Assert.That(outcome.Result, Is.Not.Null);
        var meta = outcome.Result!.Value;
        var metadataNames = meta.EnumerateObject().Select(p => p.Name).ToArray();
        var expectedNames = first.Concat(additionalMetadata).ToArray();
        using (Assert.EnterMultipleScope())
        {
            // RF-005/AC-07: nunca vaza texto/args/URL/output na metadata.
            Assert.That(metadataNames, Is.EquivalentTo(expectedNames));
            Assert.That(meta.GetProperty("errorCode").GetString(), Is.EqualTo(code));
            Assert.That(meta.GetProperty("errorRetryable").GetBoolean(), Is.EqualTo(retryable));
        }
    }

    [Test]
    public async Task Executor_ToolAusente_ClassificaToolNotFound()
    {
        // Covers RF-003: função não habilitada vira erro canônico não retryable.
        var outcome = await NewExecutor().ExecuteAsync(
            Array.Empty<Tool>(), "missing", "{}", CancellationToken.None);

        AssertError(outcome, "tool_not_found", retryable: false);
    }

    [Test]
    public async Task Executor_Http500_ClassificaUpstreamRetryable()
    {
        // Covers RF-003: 5xx é upstream retryable.
        var outcome = await NewExecutor(new StaticHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.InternalServerError))).ExecuteAsync(
            [HttpTool()], "http_tool", "{}", CancellationToken.None);

        AssertError(outcome, "tool_upstream_error", retryable: true);
    }

    [Test]
    public async Task Executor_Http400_ClassificaUpstreamNaoRetryable()
    {
        // Covers RF-003: 4xx é upstream não retryable.
        var outcome = await NewExecutor(new StaticHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.BadRequest))).ExecuteAsync(
            [HttpTool()], "http_tool", "{}", CancellationToken.None);

        AssertError(outcome, "tool_upstream_error", retryable: false);
    }

    [Test]
    public async Task Executor_HttpTimeoutSemCancelamento_ClassificaTimeout()
    {
        // Covers RF-003: timeout local sem cancelamento externo é retryable.
        var outcome = await NewExecutor(new StaticHandler(_ =>
            throw new TaskCanceledException("timeout"))).ExecuteAsync(
            [HttpTool()], "http_tool", "{}", CancellationToken.None);

        AssertError(outcome, "tool_timeout", retryable: true);
    }

    [Test]
    public async Task Executor_CancelamentoExterno_ClassificaCancelled()
    {
        // Covers RF-003: cancelamento externo não é retryable.
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var outcome = await NewExecutor(new StaticHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK))).ExecuteAsync(
            [HttpTool()], "http_tool", "{}", cts.Token);

        AssertError(outcome, "tool_cancelled", retryable: false);
        Assert.That(outcome.CancellationRequested, Is.True,
            "cancelamento externo comprovado deve preservar o status terminal");
    }

    [Test]
    public async Task Executor_ServidorMcpDesabilitado_ClassificaMcpServerDisabled()
    {
        // Covers RF-003/AC-06: servidor MCP desabilitado vira erro canônico não retryable.
        var server = NewMcpServer(enabled: false);
        _db.McpServers.Add(server);
        await _db.SaveChangesAsync();
        var tool = HttpTool("run");
        tool.Url = "mcp://s1/run";
        var outcome = await NewExecutor().ExecuteAsync(
            [tool], "run", "{}", CancellationToken.None);

        AssertError(outcome, "mcp_server_disabled", retryable: false);
    }

    [Test]
    public async Task Executor_McpFalhaHttp_ClassificaToolUpstreamError()
    {
        // Covers RF-003: falha de transporte/rede MCP é retryable.
        _db.McpServers.Add(NewMcpServer());
        await _db.SaveChangesAsync();
        var tool = HttpTool("echo");
        tool.Url = "mcp://s1/echo";
        var outcome = await NewExecutor().ExecuteAsync(
            [tool], "echo", "{}", CancellationToken.None);

        AssertError(outcome, "tool_upstream_error", retryable: true);
    }

    [Test]
    public async Task Executor_McpErroProtocolo_ClassificaMcpProtocolError()
    {
        // Covers RF-003: erro JSON-RPC/cliente MCP não é retryable.
        using var fake = new FakeMcpServer();
        fake.Start();
        var tool = await SeedFakeMcpToolAsync(fake, "echo", includeToken: false);
        var outcome = await NewExecutor().ExecuteAsync(
            [tool], "echo", "{}", CancellationToken.None);

        AssertError(outcome, "mcp_protocol_error", retryable: false);
    }

    [Test]
    public async Task Executor_McpTimeoutLocal_ClassificaToolTimeout()
    {
        // Covers RF-003: timeout local sem cancelamento externo é retryable.
        using var silent = new SilentTcpServer();
        var server = NewMcpServer();
        server.Url = $"http://127.0.0.1:{silent.Port}/mcp";
        _db.McpServers.Add(server);
        await _db.SaveChangesAsync();
        var tool = HttpTool("echo");
        tool.Url = "mcp://s1/echo";
        var outcome = await NewExecutor(
            mcpTimeout: TimeSpan.FromMilliseconds(100)).ExecuteAsync(
            [tool], "echo", "{}", CancellationToken.None);

        AssertError(outcome, "tool_timeout", retryable: true);
    }

    [Test]
    public async Task Executor_McpSucesso_NaoInventaErro()
    {
        // Covers RF-001/RF-005: resultado MCP normal não ganha runtime.error.
        using var fake = new FakeMcpServer();
        fake.Start();
        var tool = await SeedFakeMcpToolAsync(fake, "echo");
        var outcome = await NewExecutor().ExecuteAsync(
            [tool], "echo", "{\"msg\":\"ok\"}", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Result, Is.Not.Null);
            Assert.That(outcome.Result!.Value.TryGetProperty("errorCode", out _), Is.False);
            Assert.That(outcome.Result.Value.TryGetProperty("errorRetryable", out _), Is.False);
            Assert.That(outcome.Result.Value.GetProperty("mcp")
                .GetProperty("contentBlocks").GetArrayLength(), Is.EqualTo(1));
            Assert.That(outcome.Text, Is.EqualTo("echo:ok"));
        }
    }

    [Test]
    public async Task Executor_ReadResourceSemUri_ClassificaToolArgumentsInvalid()
    {
        // Covers RF-003/AC-05: argumento obrigatório ausente é retryable.
        using var fake = new FakeMcpServer();
        fake.Start();
        var tool = await SeedFakeMcpToolAsync(fake, "read_resource");
        var outcome = await NewExecutor().ExecuteAsync(
            [tool], "read_resource", "{}", CancellationToken.None);

        AssertError(outcome, "tool_arguments_invalid", retryable: true);
    }

    [Test]
    public async Task Executor_McpIsError_ClassificaMcpToolError()
    {
        // Covers RF-003/AC-04: IsError da tool remota é erro não retryable.
        using var fake = new FakeMcpServer();
        fake.Start();
        var tool = await SeedFakeMcpToolAsync(fake, "boom");
        var outcome = await NewExecutor().ExecuteAsync(
            [tool], "boom", "{}", CancellationToken.None);

        AssertError(outcome, "mcp_tool_error", retryable: false, "mcp");
    }

    [Test]
    public async Task Executor_PythonException_ClassificaPythonToolError()
    {
        // Covers RF-004/AC-01: exceção da tool Python vira erro canônico não retryable.
        if (!HasPython())
        {
            Assert.Ignore("python3 não disponível no ambiente.");
        }
        var tool = HttpTool("python_tool");
        tool.Code = """
            class Tools:
                def python_tool(self):
                    raise ValueError("falhou de propósito")
            """;
        var outcome = await NewExecutor().ExecuteAsync(
            [tool], "python_tool", "{}", CancellationToken.None);

        AssertError(outcome, "python_tool_error", retryable: false);
    }

    [Test]
    public async Task Executor_PythonInterpretadorAusente_ClassificaInterpreterMissing()
    {
        // Covers RF-004/AC-02: executável inexistente não é retryable.
        var missing = Path.Join(_root, "python-inexistente");
        var tool = HttpTool("python_tool");
        tool.Code = "class Tools:\n    def python_tool(self): return \"ok\"";
        var outcome = await NewExecutor(
            pythonConfiguration: PythonConfig(missing)).ExecuteAsync(
            [tool], "python_tool", "{}", CancellationToken.None);

        AssertError(outcome, "python_interpreter_missing", retryable: false);
        Assert.That(outcome.Text, Is.EqualTo(
            $"Erro: interpretador Python '{missing}' não encontrado."));
    }

    [Test]
    public async Task Executor_PythonSemResultado_ClassificaPythonToolError()
    {
        // Covers RF-004/AC-03: processo sem resultado marcado é erro da tool.
        if (!File.Exists("/bin/true"))
        {
            Assert.Ignore("/bin/true não disponível no ambiente.");
        }
        var tool = HttpTool("python_tool");
        tool.Code = "class Tools:\n    def python_tool(self): return \"ok\"";
        var outcome = await NewExecutor(
            pythonConfiguration: PythonConfig("/bin/true")).ExecuteAsync(
            [tool], "python_tool", "{}", CancellationToken.None);

        AssertError(outcome, "python_tool_error", retryable: false);
    }

    [Test]
    public async Task Executor_PythonTimeoutLocal_ClassificaToolTimeout()
    {
        // Covers RF-004: timeout local sem cancelamento externo é retryable.
        if (!HasPython())
        {
            Assert.Ignore("python3 não disponível no ambiente.");
        }
        var tool = HttpTool("python_tool");
        tool.Code = """
            import time
            class Tools:
                def python_tool(self):
                    time.sleep(2)
                    return "ok"
            """;
        var outcome = await NewExecutor(
            pythonTimeout: TimeSpan.FromMilliseconds(100)).ExecuteAsync(
            [tool], "python_tool", "{}", CancellationToken.None);

        AssertError(outcome, "tool_timeout", retryable: true);
    }

    [Test]
    public async Task Executor_PythonResultadoInvalido_ClassificaPythonInvalidResult()
    {
        // Covers RF-004: JSON inválido no resultado marcado não é retryable.
        if (!HasPython())
        {
            Assert.Ignore("python3 não disponível no ambiente.");
        }
        var tool = HttpTool("python_tool");
        tool.Code = """
            import json
            json.dumps = lambda *args, **kwargs: "json-invalido"
            class Tools:
                def python_tool(self):
                    return "ok"
            """;
        var outcome = await NewExecutor().ExecuteAsync(
            [tool], "python_tool", "{}", CancellationToken.None);

        AssertError(outcome, "python_invalid_result", retryable: false);
    }

    [Test]
    public async Task Executor_PythonSucessoComecandoComErro_NaoInventaErro()
    {
        // Covers RF-004 edge: texto normal iniciado por "Erro" continua sucesso.
        if (!HasPython())
        {
            Assert.Ignore("python3 não disponível no ambiente.");
        }
        var tool = HttpTool("python_tool");
        tool.Code = """
            class Tools:
                def python_tool(self):
                    return "Erro aparente, mas sucesso"
            """;
        var outcome = await NewExecutor().ExecuteAsync(
            [tool], "python_tool", "{}", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Result, Is.Null);
            Assert.That(outcome.Text, Is.EqualTo("Erro aparente, mas sucesso"));
        }
    }

    [Test]
    public async Task Executor_ServidorMcpAusente_ClassificaMcpServerMissing()
    {
        // Covers RF-003: servidor MCP removido não é retryable.
        var tool = HttpTool("mcp_tool", "mcp://missing/tool");
        var outcome = await NewExecutor().ExecuteAsync(
            [tool], "mcp_tool", "{}", CancellationToken.None);

        AssertError(outcome, "mcp_server_missing", retryable: false);
    }

    [Test]
    public async Task Executor_FetchUrlSsrfGuard_PropagaCodigoSeguro()
    {
        // Covers RF-001/RF-002/AC-01: recusa builtin comprovada chega ao envelope base.
        var fetch = new FetchUrlBuiltinTool(new StubFactory(new StaticHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK))));
        var executor = NewExecutor(builtinTools: [fetch]);
        var registry = new BuiltinToolRegistry([fetch], new ConfigurationBuilder().Build());
        var tool = registry.ResolveIds(["builtin:fetch_url"], [])[0];
        var outcome = await executor.ExecuteAsync(
            [tool], "fetch_url", "{\"url\":\"http://127.0.0.1/admin\"}",
            new BuiltinToolContext("u1", "c1", "r1", _root, _root), CancellationToken.None);

        AssertError(outcome, "ssrf_guard_denied", retryable: false);
    }

    [Test]
    public async Task Executor_DeliveryValidateRecusa_PreservaPayloadLegadoEClassifica()
    {
        // Covers RF-001/RF-004/AC-09: metadata entra sem apagar campos legados.
        var validate = new DeliveryValidateBuiltinTool();
        var executor = NewExecutor(builtinTools: [validate]);
        var registry = new BuiltinToolRegistry([validate], new ConfigurationBuilder().Build());
        var tool = registry.ResolveIds(["builtin:delivery_validate"], [])[0];
        var outcome = await executor.ExecuteAsync(
            [tool], "delivery_validate", "{\"command\":\"echo ok\"}",
            new BuiltinToolContext("u1", "c1", "r1", _root, _root), CancellationToken.None);

        Assert.That(outcome.Result, Is.Not.Null);
        var meta = outcome.Result!.Value;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("validated").GetBoolean(), Is.False);
            Assert.That(meta.GetProperty("refused").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("errorCode").GetString(),
                Is.EqualTo("custom_validation_command_denied"));
            Assert.That(meta.GetProperty("errorRetryable").GetBoolean(), Is.False);
        }

        var envelope = ToolResultRuntimeEnvelope.Apply(
            outcome.Result, "call-delivery", "delivery_validate", "error", 3,
            outcome.Text, outcome.OutputTruncated, outcome.OriginalOutputChars);
        var error = envelope.GetProperty("runtime").GetProperty("error");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error.EnumerateObject().Select(p => p.Name).ToArray(),
                Is.EquivalentTo(["code", "retryable"]));
            Assert.That(error.GetProperty("code").GetString(),
                Is.EqualTo("custom_validation_command_denied"));
            Assert.That(error.GetProperty("retryable").GetBoolean(), Is.False);
        }
    }

    [Test]
    public async Task Executor_BuiltinSemContexto_ClassificaMissingExecutionContext()
    {
        // Covers RF-003: builtin sem contexto operacional não é retryable.
        var tool = HttpTool("builtin_file_read", "builtin://file_read");
        var outcome = await NewExecutor().ExecuteAsync(
            [tool], "builtin_file_read", "{}", CancellationToken.None);

        AssertError(outcome, "missing_execution_context", retryable: false);
    }

    [Test]
    public async Task Executor_BuiltinDesconhecida_ClassificaUnknownBuiltin()
    {
        // Covers RF-003: URL builtin sem implementação registrada não é retryable.
        var tool = HttpTool("builtin_missing", "builtin://missing");
        var outcome = await NewExecutor().ExecuteAsync(
            [tool], "builtin_missing", "{}",
            new BuiltinToolContext("u1", "c1", "r1", _root, _root), CancellationToken.None);

        AssertError(outcome, "unknown_builtin_tool", retryable: false);
    }

    private sealed class SilentTcpServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<TcpClient> _clients = [];

        public SilentTcpServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptAsync);
        }

        public int Port { get; }

        private async Task AcceptAsync()
        {
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    lock (_clients)
                    {
                        _clients.Add(client);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Encerramento esperado do fixture.
            }
            catch (SocketException)
            {
                // Listener parado durante o Dispose.
            }
            catch (ObjectDisposedException)
            {
                // Listener parado durante o Dispose.
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            lock (_clients)
            {
                foreach (var client in _clients)
                {
                    client.Dispose();
                }
                _clients.Clear();
            }
            _stop.Dispose();
        }
    }

    private sealed class StaticHandler(
        Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler);
    }
}
