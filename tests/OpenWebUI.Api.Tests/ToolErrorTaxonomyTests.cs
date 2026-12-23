using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261223-tool-error-taxonomy: erros locais do executor carregam
/// classificação machine-readable sem depender do texto visível ao modelo.
/// </summary>
[TestFixture]
public sealed class ToolErrorTaxonomyTests
{
    private string _root = null!;
    private AppDbContext _db = null!;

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

    private ToolExecutor NewExecutor(HttpMessageHandler? handler = null)
    {
        return new ToolExecutor(
            _db,
            new StubFactory(handler ?? new StaticHandler(_ =>
                new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("ok"),
                })),
            new PythonToolExecutor(new ConfigurationBuilder().Build()),
            new McpClientService(_db, TestCache.Create()),
            new BuiltinToolRegistry([], new ConfigurationBuilder().Build()),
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

    private static void AssertError(
        ToolExecutionOutcome outcome, string code, bool retryable)
    {
        Assert.That(outcome.Result, Is.Not.Null);
        var meta = outcome.Result!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(meta.GetProperty("errorCode").GetString(), Is.EqualTo(code));
            Assert.That(meta.GetProperty("errorRetryable").GetBoolean(), Is.EqualTo(retryable));
        });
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
