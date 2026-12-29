using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261224-transport-output-recovery: outputs grandes de HTTP, Python e
/// MCP usam o bound central com handle opaco quando o escopo dono existe, sem
/// perder o fallback conservador de 4000 chars fora desse caminho.
/// </summary>
[TestFixture]
public sealed class TransportOutputRecoveryTests
{
    private const int LargeOutputChars = 5000;
    private string _root = null!;
    private AppDbContext _db = null!;
    private ConfigService _config = null!;

    [SetUp]
    public async Task SetUp()
    {
        _root = Path.Join(Path.GetTempPath(), $"owui-transport-output-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={Path.Join(_root, "t.db")}").Options);
        await _db.Database.EnsureCreatedAsync();
        _config = new ConfigService(_db, TestCache.Create());
        await _config.SetAsync("builtinTools.outputMaxBytes", 1024);
    }

    [TearDown]
    public async Task TearDown()
    {
        await _db.DisposeAsync();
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

    private ToolOutputService NewOutputService() =>
        new(_config, new StubEnv(_root), NullLogger<ToolOutputService>.Instance);

    private ToolExecutor NewExecutor(
        HttpMessageHandler? handler = null,
        ToolOutputService? outputs = null) =>
        new(
            _db,
            new StubFactory(handler ?? new StaticHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("ok"),
                })),
            new PythonToolExecutor(new ConfigurationBuilder().Build()),
            new McpClientService(_db, TestCache.Create()),
            new BuiltinToolRegistry([], new ConfigurationBuilder().Build()),
            _config,
            outputs);

    private BuiltinToolContext Ctx()
    {
        var workspace = Path.Join(_root, "workspace");
        var uploads = Path.Join(_root, "uploads");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(uploads);
        return new BuiltinToolContext("u1", "c1", "r1", workspace, uploads);
    }

    private static Tool HttpTool(string name = "http_tool") => new()
    {
        UserId = "u1",
        Name = name,
        SpecJson = "{\"type\":\"function\",\"function\":{\"name\":\"" + name
            + "\",\"parameters\":{\"type\":\"object\"}}}",
        Url = "http://tool.test/call",
        Enabled = true,
    };

    private static void AssertCentralRecovery(
        ToolExecutionOutcome outcome, int originalChars)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.OutputTruncated, Is.True);
            Assert.That(outcome.OriginalOutputChars, Is.EqualTo(originalChars));
            Assert.That(outcome.Text, Does.Contain("output completo: tool-output://"));
            Assert.That(outcome.Text, Does.Not.Contain("/tmp/"));
            Assert.That(outcome.Result, Is.Not.Null);
        }
        var result = outcome.Result!.Value;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(result.GetProperty("outputHandle").GetString(),
                Does.Match("^tool-output://[0-9a-f]{32}$"));
            Assert.That(result.GetProperty("totalBytes").GetInt32(), Is.EqualTo(originalChars));
            Assert.That(result.TryGetProperty("outputPath", out _), Is.False);
        }
    }

    [Test]
    public async Task Http_OutputGrande_ComEscopo_UsaHandleCentral()
    {
        // RF-001: o cap HTTP de 4000 não pode descartar a cauda antes do
        // bound central; o comportamento exigido é handle opaco e contagem exata.
        var large = new string('h', LargeOutputChars);
        var executor = NewExecutor(
            new StaticHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(large),
            }), NewOutputService());

        var outcome = await executor.ExecuteAsync(
            [HttpTool()], "http_tool", "{}", Ctx(), CancellationToken.None);

        AssertCentralRecovery(outcome, LargeOutputChars);
    }

    [Test]
    public async Task Http_OutputMultibyte_ContaBytesUtf8SemConfundirComChars()
    {
        // RF-001: OriginalOutputChars conta chars .NET, enquanto totalBytes
        // permanece em UTF-8; a distinção importa para budgets centrais.
        var large = new string('é', LargeOutputChars);
        var executor = NewExecutor(
            new StaticHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(large),
            }), NewOutputService());

        var outcome = await executor.ExecuteAsync(
            [HttpTool()], "http_tool", "{}", Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.OutputTruncated, Is.True);
            Assert.That(outcome.OriginalOutputChars, Is.EqualTo(LargeOutputChars));
            Assert.That(outcome.Result!.Value.GetProperty("totalBytes").GetInt32(),
                Is.EqualTo(Encoding.UTF8.GetByteCount(large)));
        }
    }

    [Test]
    public async Task Http_OutputGrande_SemEscopo_MantemFallbackLegado()
    {
        // Regressão da RF-002: sem contexto de execução não se inventa owner nem
        // handle; o cap legado continua como contenção conservadora.
        var large = new string('h', LargeOutputChars);
        var executor = NewExecutor(
            new StaticHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(large),
            }), NewOutputService());

        var outcome = await executor.ExecuteAsync(
            [HttpTool()], "http_tool", "{}", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.OutputTruncated, Is.True);
            Assert.That(outcome.OriginalOutputChars, Is.EqualTo(LargeOutputChars));
            Assert.That(outcome.Text, Has.Length.EqualTo(4000));
            Assert.That(outcome.Result, Is.Null);
        }
    }

    [Test]
    public async Task Http_OutputGrande_ComEscopoSemServico_MantemFallbackLegado()
    {
        // RF-002: owner scope sozinho não habilita recovery; sem o serviço
        // central o transporte precisa conservar o cap legado sem handle.
        var large = new string('h', LargeOutputChars);
        var executor = NewExecutor(
            new StaticHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(large),
            }));

        var outcome = await executor.ExecuteAsync(
            [HttpTool()], "http_tool", "{}", Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.OutputTruncated, Is.True);
            Assert.That(outcome.OriginalOutputChars, Is.EqualTo(LargeOutputChars));
            Assert.That(outcome.Text, Has.Length.EqualTo(4000));
            Assert.That(outcome.Result, Is.Null);
        }
    }

    [Test]
    public async Task Mcp_OutputGrande_SemEscopoOuSemServico_MantemFallbackLegado()
    {
        // RF-002: o fallback executor-level precisa valer também para MCP,
        // tanto sem owner scope quanto sem o serviço central.
        using var fake = new FakeMcpServer();
        fake.Start();
        await SeedMcpServerAsync(fake);
        var tool = HttpTool("long");
        tool.Url = "mcp://s1/long";

        var semEscopo = await NewExecutor(outputs: NewOutputService()).ExecuteAsync(
            [tool], "long", "{}", CancellationToken.None);
        var semServico = await NewExecutor().ExecuteAsync(
            [tool], "long", "{}", Ctx(), CancellationToken.None);

        foreach (var outcome in new[] { semEscopo, semServico })
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(outcome.OutputTruncated, Is.True);
                Assert.That(outcome.OriginalOutputChars, Is.EqualTo(LargeOutputChars));
                Assert.That(outcome.Text, Has.Length.EqualTo(4000));
                Assert.That(outcome.Result, Is.Not.Null);
                Assert.That(outcome.Result!.Value.TryGetProperty("outputHandle", out _), Is.False);
                Assert.That(outcome.Result!.Value.TryGetProperty("totalBytes", out _), Is.False);
            }
        }
    }

    [Test]
    public async Task Python_OutputGrande_SemEscopoOuSemServico_MantemFallbackLegado()
    {
        // RF-002: Python segue a mesma matriz de fallback executor-level sem
        // inventar handle fora do caminho central.
        if (!HasPython())
        {
            Assert.Ignore("python3 não disponível no ambiente.");
        }
        var tool = HttpTool("python_tool");
        tool.Code = """
            class Tools:
                def python_tool(self):
                    return "p" * 5000
            """;

        var semEscopo = await NewExecutor(outputs: NewOutputService()).ExecuteAsync(
            [tool], "python_tool", "{}", CancellationToken.None);
        var semServico = await NewExecutor().ExecuteAsync(
            [tool], "python_tool", "{}", Ctx(), CancellationToken.None);

        foreach (var outcome in new[] { semEscopo, semServico })
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(outcome.OutputTruncated, Is.True);
                Assert.That(outcome.OriginalOutputChars, Is.EqualTo(LargeOutputChars));
                Assert.That(outcome.Text, Has.Length.EqualTo(4000));
                Assert.That(outcome.Result, Is.Null);
            }
        }
    }

    [Test]
    public async Task Python_OutputGrande_ComEscopo_UsaHandleCentral()
    {
        // RF-001: o subprocess já materializa stdout completo; descartar a
        // cauda em 4000 impediria recuperação sem necessidade.
        if (!HasPython())
        {
            Assert.Ignore("python3 não disponível no ambiente.");
        }
        var tool = HttpTool("python_tool");
        tool.Code = """
            class Tools:
                def python_tool(self):
                    return "p" * 5000
            """;
        var executor = NewExecutor(outputs: NewOutputService());

        var outcome = await executor.ExecuteAsync(
            [tool], "python_tool", "{}", Ctx(), CancellationToken.None);

        AssertCentralRecovery(outcome, LargeOutputChars);
    }

    [Test]
    public async Task Python_OutputGrande_HandleResolveSomenteNoEscopoDono()
    {
        // AC-03/RF-001: além de emitir o handle, o artefato Python resolve no
        // user/chat donos e falha fechado fora desse escopo.
        if (!HasPython())
        {
            Assert.Ignore("python3 não disponível no ambiente.");
        }
        var tool = HttpTool("python_tool");
        tool.Code = """
            class Tools:
                def python_tool(self):
                    return "p" * 5000
            """;
        var outputs = NewOutputService();
        var executor = NewExecutor(outputs: outputs);

        var outcome = await executor.ExecuteAsync(
            [tool], "python_tool", "{}", Ctx(), CancellationToken.None);

        AssertCentralRecovery(outcome, LargeOutputChars);
        var handle = outcome.Result!.Value.GetProperty("outputHandle").GetString();
        var inScope = await outputs.TryResolveHandleAsync(
            handle, new ToolOutputOwnerScope("u1", "c1", "r1"));
        var wrongUser = await outputs.TryResolveHandleAsync(
            handle, new ToolOutputOwnerScope("u2", "c1", "r1"));
        var wrongChat = await outputs.TryResolveHandleAsync(
            handle, new ToolOutputOwnerScope("u1", "c2", "r1"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(inScope, Is.Not.Null);
            Assert.That(wrongUser, Is.Null);
            Assert.That(wrongChat, Is.Null);
        }
    }

    [Test]
    public async Task Mcp_OutputGrande_ComEscopo_PreservaInventarioEUsaHandleCentral()
    {
        // RF-001/RF-003: MCP normalizado preserva o inventário estrutural
        // enquanto o texto grande passa pelo recovery handle central.
        using var fake = new FakeMcpServer();
        fake.Start();
        await SeedMcpServerAsync(fake);
        var tool = HttpTool("long");
        tool.Url = "mcp://s1/long";
        var executor = NewExecutor(outputs: NewOutputService());

        var outcome = await executor.ExecuteAsync(
            [tool], "long", "{}", Ctx(), CancellationToken.None);

        AssertCentralRecovery(outcome, LargeOutputChars);
        var result = outcome.Result!.Value;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GetProperty("mcp").GetProperty("contentBlocks")
                .GetArrayLength(), Is.EqualTo(1));
            Assert.That(result.GetProperty("mcp").GetProperty("contentBlocks")[0]
                .GetProperty("textChars").GetInt32(), Is.EqualTo(LargeOutputChars));
        }
    }

    [Test]
    public async Task OutputsPequenos_NoCaminhoCentral_PermanecemCompativeis()
    {
        // AC-07/edge: outputs dentro do budget — inclusive exatamente 4.000
        // chars — permanecem byte-for-byte e sem metadata de truncamento.
        await _config.SetAsync("builtinTools.outputMaxBytes", 8192);
        var exact = new string('e', 4000);
        var http = NewExecutor(
            new StaticHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(exact),
            }), NewOutputService());
        var httpOutcome = await http.ExecuteAsync(
            [HttpTool()], "http_tool", "{}", Ctx(), CancellationToken.None);

        using var fake = new FakeMcpServer();
        fake.Start();
        await SeedMcpServerAsync(fake);
        var echo = HttpTool("echo");
        echo.Url = "mcp://s1/echo";
        var mcpExecutor = NewExecutor(outputs: NewOutputService());
        var mcpOutcome = await mcpExecutor.ExecuteAsync(
            [echo], "echo", "{\"msg\":\"ola\"}", Ctx(), CancellationToken.None);

        ToolExecutionOutcome? pythonOutcome = null;
        if (HasPython())
        {
            var python = HttpTool("python_tool");
            python.Code = """
                class Tools:
                    def python_tool(self):
                        return "curto"
                """;
            pythonOutcome = await NewExecutor(outputs: NewOutputService()).ExecuteAsync(
                [python], "python_tool", "{}", Ctx(), CancellationToken.None);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(httpOutcome.Text, Is.EqualTo(exact));
            Assert.That(httpOutcome.OutputTruncated, Is.False);
            Assert.That(httpOutcome.OriginalOutputChars, Is.Null);
            Assert.That(mcpOutcome.Text, Is.EqualTo("echo:ola"));
            Assert.That(mcpOutcome.OutputTruncated, Is.False);
            Assert.That(mcpOutcome.OriginalOutputChars, Is.Null);
            if (pythonOutcome is not null)
            {
                Assert.That(pythonOutcome.Text, Is.EqualTo("curto"));
                Assert.That(pythonOutcome.OutputTruncated, Is.False);
                Assert.That(pythonOutcome.OriginalOutputChars, Is.Null);
            }
        }
    }

    [Test]
    public async Task Http_OutputMaiorQueLegadoMenorQueBudgetCentral_NaoTrunca()
    {
        // AC-02/RF-001: o cap de 4000 é só fallback; no caminho central um
        // output dentro do budget deve chegar byte-for-byte ao modelo.
        await _config.SetAsync("builtinTools.outputMaxBytes", 8192);
        var large = new string('m', 4500);
        var executor = NewExecutor(
            new StaticHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(large),
            }), NewOutputService());

        var outcome = await executor.ExecuteAsync(
            [HttpTool()], "http_tool", "{}", Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Text, Is.EqualTo(large));
            Assert.That(outcome.OutputTruncated, Is.False);
            Assert.That(outcome.OriginalOutputChars, Is.Null);
            Assert.That(outcome.Result, Is.Null);
        }
    }

    [Test]
    public async Task Mcp_OutputMaiorQueLegadoMenorQueBudgetCentral_NaoTrunca()
    {
        // AC-02/RF-001: especificamente no transporte MCP, o cap de 4000 é
        // apenas fallback; dentro do budget central o texto chega completo.
        await _config.SetAsync("builtinTools.outputMaxBytes", 8192);
        using var fake = new FakeMcpServer();
        fake.Start();
        await SeedMcpServerAsync(fake);
        var tool = HttpTool("mixed");
        tool.Url = "mcp://s1/mixed";
        var executor = NewExecutor(outputs: NewOutputService());

        var outcome = await executor.ExecuteAsync(
            [tool], "mixed", "{\"mode\":\"large_structured\"}", Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Text, Has.Length.EqualTo(LargeOutputChars));
            Assert.That(outcome.OutputTruncated, Is.False);
            Assert.That(outcome.OriginalOutputChars, Is.Null);
            Assert.That(outcome.Result, Is.Not.Null);
        }
    }

    [Test]
    public async Task McpStructuredContent_OutputGrande_ComEscopo_SobreviveAoMergeCentral()
    {
        // RF-003/AC-01: structuredContent permanece dentro do inventário MCP
        // quando o merge central adiciona truncated/outputHandle/total*.
        using var fake = new FakeMcpServer();
        fake.Start();
        await SeedMcpServerAsync(fake);
        var tool = HttpTool("mixed");
        tool.Url = "mcp://s1/mixed";
        var executor = NewExecutor(outputs: NewOutputService());

        var outcome = await executor.ExecuteAsync(
            [tool], "mixed", "{\"mode\":\"large_structured\"}", Ctx(), CancellationToken.None);

        AssertCentralRecovery(outcome, LargeOutputChars);
        var mcp = outcome.Result!.Value.GetProperty("mcp");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mcp.GetProperty("structuredContentOmitted").GetBoolean(), Is.False);
            Assert.That(mcp.GetProperty("structuredContent")
                .GetProperty("answer").GetString(), Is.EqualTo("estruturado"));
            Assert.That(mcp.GetProperty("contentBlocks")[0]
                .GetProperty("textChars").GetInt32(), Is.EqualTo(LargeOutputChars));
        }
    }

    [Test]
    public async Task McpErro_OutputGrande_ComEscopo_MesclaErroInventarioEBound()
    {
        // AC-06/RF-003: erro MCP grande também passa pela política central sem
        // perder a taxonomia nem o inventário estrutural aditivo.
        using var fake = new FakeMcpServer();
        fake.Start();
        await SeedMcpServerAsync(fake);
        var tool = HttpTool("boom");
        tool.Url = "mcp://s1/boom";
        var executor = NewExecutor(outputs: NewOutputService());

        var outcome = await executor.ExecuteAsync(
            [tool], "boom", "{\"msg\":\"long\"}", Ctx(), CancellationToken.None);

        AssertCentralRecovery(outcome, LargeOutputChars + "Erro: ".Length);
        var result = outcome.Result!.Value;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GetProperty("errorCode").GetString(), Is.EqualTo("mcp_tool_error"));
            Assert.That(result.GetProperty("errorRetryable").GetBoolean(), Is.False);
            Assert.That(result.GetProperty("mcp").GetProperty("contentBlocks")[0]
                .GetProperty("textChars").GetInt32(), Is.EqualTo(LargeOutputChars));
        }
    }

    [Test]
    public async Task McpReadResource_OutputGrande_ComEscopo_UsaHandleCentral()
    {
        // AC-09/RF-001: a tool virtual read_resource segue o mesmo contrato de
        // recovery handle, sem exceção de transporte.
        using var fake = new FakeMcpServer();
        fake.Start();
        await SeedMcpServerAsync(fake);
        var tool = HttpTool("read_resource");
        tool.Url = "mcp://s1/read_resource";
        var executor = NewExecutor(outputs: NewOutputService());

        var outcome = await executor.ExecuteAsync(
            [tool], "read_resource", "{\"uri\":\"memo://long\"}", Ctx(), CancellationToken.None);

        AssertCentralRecovery(outcome, 4500);
    }

    [Test]
    public async Task Http_HandleCentral_EnvelopeRuntimeExpoeSomenteMetadataSegura()
    {
        // AC-08/RF-003: o envelope copia apenas campos allowlisted; nunca texto,
        // URL, argumentos ou conteúdo recuperável no runtime.output.
        var large = new string('h', LargeOutputChars);
        var executor = NewExecutor(
            new StaticHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(large),
            }), NewOutputService());
        var outcome = await executor.ExecuteAsync(
            [HttpTool()], "http_tool", "{\"secret\":\"nao-expor\"}", Ctx(), CancellationToken.None);

        var envelope = ToolResultRuntimeEnvelope.Apply(
            outcome.Result, "call-http", "http_tool", "success", 1,
            outcome.Text, outcome.OutputTruncated, outcome.OriginalOutputChars);
        var runtimeOutput = envelope.GetProperty("runtime").GetProperty("output");
        var allowed = new[]
        {
            "chars", "bytes", "truncated", "truncationKnown", "originalChars",
            "outputHandle", "totalLines", "totalBytes",
        };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(runtimeOutput.EnumerateObject().Select(p => p.Name).ToArray(),
                Is.SubsetOf(allowed));
            Assert.That(runtimeOutput.GetProperty("outputHandle").GetString(),
                Does.Match("^tool-output://[0-9a-f]{32}$"));
            Assert.That(envelope.GetRawText(), Does.Not.Contain("nao-expor"));
            Assert.That(envelope.GetRawText(), Does.Not.Contain("tool.test/call"));
        }
    }

    private async Task SeedMcpServerAsync(FakeMcpServer fake)
    {
        _db.McpServers.Add(new McpServer
        {
            Id = "s1",
            UserId = "u1",
            Name = "alpha",
            Transport = "http",
            Url = fake.Url,
            HeadersJson = "{\"X-Token\":\"segredo\"}",
            Enabled = true,
        });
        await _db.SaveChangesAsync();
    }

    private static bool HasPython() =>
        Environment.GetEnvironmentVariable("PATH")!.Split(Path.PathSeparator)
            .Any(dir => File.Exists(Path.Join(dir, "python3"))
                || File.Exists(Path.Join(dir, "python3.exe")));

    private sealed class StaticHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubEnv(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "OpenWebUI.Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } =
            new PhysicalFileProvider(root);
    }
}
