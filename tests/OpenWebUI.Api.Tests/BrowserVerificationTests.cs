using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Browser;
using OpenWebUI.Infrastructure.ChatTools.Tools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>Testes da verificação browser auditável com app HTTP local controlado.</summary>
[TestFixture]
[NonParallelizable]
public class BrowserVerificationTests
{
    private string _workspace = null!;
    private HttpListener _server = null!;
    private CancellationTokenSource _serverCts = null!;
    private string _baseUrl = null!;

    [SetUp]
    public void SetUp()
    {
        _workspace = Path.Join(Path.GetTempPath(), "browser-verify-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workspace);
        var port = FreePort();
        _baseUrl = $"http://127.0.0.1:{port}";
        _server = new HttpListener();
        _server.Prefixes.Add(_baseUrl + "/");
        _server.Start();
        _serverCts = new CancellationTokenSource();
        _ = Task.Run(() => ServeAsync(_serverCts.Token));
    }

    [TearDown]
    public void TearDown()
    {
        _serverCts.Cancel();
        _server.Close();
        _serverCts.Dispose();
        if (Directory.Exists(_workspace))
        {
            Directory.Delete(_workspace, recursive: true);
        }
    }

    [Test]
    public async Task Verify_CenarioPassa_GeraArtifactComScreenshotTraceERelatorios()
    {
        var report = await VerifyAsync($$"""
            {
              "url": "{{_baseUrl}}/",
              "steps": [{"act":"click","selector":"#save"}],
              "assertions": [
                {"type":"visible","selector":"#status"},
                {"type":"text","selector":"#status","contains":"salvo"},
                {"type":"no_console_errors"},
                {"type":"no_failed_network"}
              ],
              "record": {"trace": true, "video": false, "screenshot": true}
            }
            """, chatId: "chat-a");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.Status, Is.EqualTo("passed"));
            Assert.That(report.Artifacts.Trace, Is.Not.Null);
            Assert.That(report.Artifacts.Video, Is.Null);
            Assert.That(report.Artifacts.Screenshots, Has.Count.EqualTo(1));
            Assert.That(File.Exists(Path.Join(_workspace, report.Artifacts.Report)), Is.True);
            Assert.That(File.Exists(Path.Join(_workspace, report.Artifacts.Markdown)), Is.True);
            Assert.That(File.Exists(Path.Join(_workspace, report.Artifacts.Trace!)), Is.True);
            Assert.That(report.Artifacts.Report, Does.Contain("chat-a/run-1"));
            Assert.That(report.Steps, Has.Count.EqualTo(1));
            Assert.That(report.Steps[0].Action, Is.EqualTo("click"));
            Assert.That(report.Steps[0].Target, Is.EqualTo("#save"));
            Assert.That(report.Steps[0].Passed, Is.True);
        }
    }

    [Test]
    public async Task Verify_ConsoleError_FalhaAssertionERedigeSegredos()
    {
        var report = await VerifyAsync($$"""
            {
              "url": "{{_baseUrl}}/?console=1",
              "assertions": [{"type":"no_console_errors"}],
              "record": {"trace": false, "video": false, "screenshot": true}
            }
            """, chatId: "chat-secret");

        var json = File.ReadAllText(Path.Join(_workspace, report.Artifacts.Report));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.Status, Is.EqualTo("failed"));
            Assert.That(report.Assertions.Single().Passed, Is.False);
            Assert.That(report.ConsoleEntries.Count(e => e.Type == "error"), Is.EqualTo(1));
            using var summary = JsonDocument.Parse(JsonSerializer.Serialize(report.Summary()));
            Assert.That(summary.RootElement.GetProperty("consoleErrors").GetInt32(), Is.EqualTo(1));
            Assert.That(json, Does.Contain("[redacted]"));
            Assert.That(json, Does.Not.Contain("abc123"));
            Assert.That(json, Does.Not.Contain("super-secret"));
        }
    }

    [Test]
    public async Task Verify_Network500_FalhaAssertionComUrlSanitizada()
    {
        var report = await VerifyAsync($$"""
            {
              "url": "{{_baseUrl}}/?network=1&token=abc123",
              "assertions": [{"type":"no_failed_network"}],
              "record": {"trace": false, "video": false, "screenshot": true}
            }
            """, chatId: "chat-net");

        var json = File.ReadAllText(Path.Join(_workspace, report.Artifacts.Report));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.Status, Is.EqualTo("failed"));
            Assert.That(report.NetworkFailures, Is.Not.Empty);
            Assert.That(report.NetworkFailures.Any(n => n.Status == 500), Is.True);
            Assert.That(json, Does.Contain("token=[redacted]"));
            Assert.That(json, Does.Not.Contain("token=abc123"));
        }
    }

    [Test]
    public async Task Verify_DoisChats_NaoSobrescrevemArtifacts()
    {
        var body = "{\"url\":\"" + _baseUrl + "/\",\"assertions\":[{\"type\":\"visible\",\"selector\":\"#save\"}],"
            + "\"record\":{\"trace\":false,\"video\":false,\"screenshot\":false}}";
        var one = await VerifyAsync(body, chatId: "chat-1");
        var two = await VerifyAsync(body, chatId: "chat-2");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(one.Artifacts.Report, Is.Not.EqualTo(two.Artifacts.Report));
            Assert.That(File.Exists(Path.Join(_workspace, one.Artifacts.Report)), Is.True);
            Assert.That(File.Exists(Path.Join(_workspace, two.Artifacts.Report)), Is.True);
        }
    }


    [Test]
    public async Task Verify_TotalTimeout_RetornaErrorSemDerrubarRun()
    {
        var started = DateTimeOffset.UtcNow;
        var report = await VerifyAsync($$"""
            {
              "url": "{{_baseUrl}}/",
              "steps": [{"act":"wait","ms":5000}],
              "timeout_ms": 1000,
              "step_timeout_ms": 8000,
              "record": {"trace": false, "video": false, "screenshot": true}
            }
            """, chatId: "chat-timeout");
        var elapsed = DateTimeOffset.UtcNow - started;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.Status, Is.EqualTo("error"));
            Assert.That(report.Error, Is.Not.Null);
            Assert.That(elapsed, Is.LessThan(TimeSpan.FromSeconds(7)));
            Assert.That(File.Exists(Path.Join(_workspace, report.Artifacts.Report)), Is.True);
        }
    }

    [Test]
    public void Redaction_CobreQueryAuthorizationETokenEmTexto()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(BrowserVerificationService.SanitizeUrl(
                    "https://user:pass@example.com/a?token=abc&ok=1#frag"),
                Does.Contain("token=[redacted]").And.Contain("ok=1")
                    .And.Not.Contain("abc").And.Not.Contain("pass"));
            Assert.That(BrowserVerificationService.RedactSecrets(
                    "Authorization: Bearer super-secret token=abc123"),
                Does.Not.Contain("super-secret").And.Not.Contain("abc123"));
        }
    }


    [Test]
    public async Task Tool_FlagOff_RecusaAntesDoBrowser()
    {
        await using var db = NewDb(out var dbPath);
        try
        {
            var tool = NewTool(db, new ConfigurationBuilder().AddInMemoryCollection().Build());
            var result = await tool.ExecuteAsync(Args("{\"url\":\"" + _baseUrl + "/\"}"), Ctx(), CancellationToken.None);
            Assert.That(result.Text, Does.Contain("desabilitada"));
        }
        finally { TestInfra.DeleteDb(dbPath); }
    }

    [Test]
    public async Task Tool_UrlInvalidaEPrivada_SaoBloqueadas()
    {
        await using var db = NewDb(out var dbPath);
        try
        {
            var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["BrowserTools:Enabled"] = "true" }).Build();
            var tool = NewTool(db, cfg);
            var invalid = await tool.ExecuteAsync(Args("{\"url\":\"ftp://x\"}"), Ctx(), CancellationToken.None);
            var lan = await tool.ExecuteAsync(Args("{\"url\":\"http://192.168.1.10/admin\"}"), Ctx(), CancellationToken.None);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(invalid.Text, Does.Contain("URL inválida"));
                Assert.That(lan.Text, Does.Contain("bloqueado"));
                Assert.That(tool.Tier, Is.EqualTo(ApprovalTier.Exec));
            }
        }
        finally { TestInfra.DeleteDb(dbPath); }
    }

    private BrowserVerifyBuiltinTool NewTool(AppDbContext db, IConfiguration cfg)
    {
        var sessions = new BrowserSessionService(cfg, NullLogger<BrowserSessionService>.Instance);
        return new BrowserVerifyBuiltinTool(
            new BrowserVerificationService(sessions),
            new ConfigService(db, TestCache.Create()), cfg);
    }

    private static AppDbContext NewDb(out string path)
    {
        path = TestInfra.NewDbPath("browser-verify-tool");
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={path}").Options);
        db.Database.EnsureCreated();
        return db;
    }

    private BuiltinToolContext Ctx() => new("u1", "c1", "r1", _workspace, _workspace);

    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement;

    private async Task<BrowserVerificationReport> VerifyAsync(string json, string chatId)
    {
        var sessions = new BrowserSessionService(
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BrowserTools:Enabled"] = "true",
                ["BrowserTools:MaxActionsPerRun"] = "30",
            }).Build(), NullLogger<BrowserSessionService>.Instance);
        var service = new BrowserVerificationService(sessions);
        using var doc = JsonDocument.Parse(json);
        try
        {
            return await service.VerifyAsync(doc.RootElement, _workspace,
                "u1", chatId, "run-1", CancellationToken.None);
        }
        finally
        {
            await sessions.DisposeAsync();
        }
    }

    private async Task ServeAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _server.GetContextAsync().WaitAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (HttpListenerException) { break; }
            var path = ctx.Request.Url?.AbsolutePath ?? "/";
            if (path == "/api/fail")
            {
                ctx.Response.StatusCode = 500;
                await WriteAsync(ctx, "erro", "text/plain");
                continue;
            }
            var query = ctx.Request.Url?.Query ?? string.Empty;
            var console = query.Contains("console=1", StringComparison.Ordinal)
                ? "<script>console.error('Authorization: Bearer super-secret token=abc123')</script>" : "";
            var network = query.Contains("network=1", StringComparison.Ordinal)
                ? "<script>fetch('/api/fail?token=abc123').catch(()=>{})</script>" : "";
            var html = $$"""
                <!doctype html><html><body>
                <button id="save" onclick="document.querySelector('#status').textContent='salvo'">Save</button>
                <div id="status"></div>{{console}}{{network}}
                </body></html>
                """;
            await WriteAsync(ctx, html, "text/html");
        }
    }

    private static async Task WriteAsync(HttpListenerContext ctx, string text, string contentType)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        ctx.Response.ContentType = contentType;
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes);
        ctx.Response.Close();
    }

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
