using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Tools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261223-gh-output-accounting: tools gh_* reportam truncamento real
/// dos caps internos sem inferência pelo texto visível ao modelo.
/// </summary>
[TestFixture]
public sealed class GhOutputAccountingTests
{
    private string _root = null!;
    private AppDbContext _db = null!;
    private GitHubStub _github = null!;
    private GitHubService _service = null!;
    private WorkspaceRepoService _repos = null!;

    private static JsonElement Args(string json) =>
        JsonDocument.Parse(json).RootElement.Clone();

    private static JsonElement Metadata(BuiltinToolResult result)
    {
        Assert.That(result.Result, Is.Not.Null);
        return JsonSerializer.SerializeToElement(result.Result);
    }

    [SetUp]
    public async Task SetUp()
    {
        _root = Path.Join(Path.GetTempPath(), $"owui-gh-accounting-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={Path.Join(_root, "t.db")}").Options);
        await DatabaseMigrator.MigrateAsync(_db);
        var cache = TestCache.Create();
        var config = new ConfigService(_db, cache);
        await config.SetAsync("u:u1:github.token", "pat-1", CancellationToken.None);
        _github = new GitHubStub();
        _service = new GitHubService(new StubFactory(_github), config);
        _repos = new WorkspaceRepoService(config, new StubEnv(_root));
        await _repos.SetChatBindingAsync(
            "c1",
            new WorkspaceRepoBinding("afonsoft/OpenWebUiCode", "main", "repos/afonsoft_OpenWebUiCode"),
            CancellationToken.None);
    }

    [TearDown]
    public void TearDown()
    {
        _db.Dispose();
        _github.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    private BuiltinToolContext ToolContext() =>
        new("u1", "c1", "r1", _root, _root);

    [Test]
    public async Task GhPulls_TrintaNoCapExato_NaoMarcaTruncamento()
    {
        _github.PullsBody = PullsJson(30);
        var result = await new GhPullsBuiltinTool(_service, _repos).ExecuteAsync(
            Args("{}"), ToolContext(), CancellationToken.None);

        var meta = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("count").GetInt32(), Is.EqualTo(30));
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.False);
            Assert.That(meta.GetProperty("partialResult").GetBoolean(), Is.True);
            Assert.That(_github.PullsQueries.Last(), Does.Contain("per_page=31"));
        }
    }

    [Test]
    public async Task GhPulls_TrintaEUm_MarcaOverflowSemExibirItemExtra()
    {
        _github.PullsBody = PullsJson(31);
        var result = await new GhPullsBuiltinTool(_service, _repos).ExecuteAsync(
            Args("{}"), ToolContext(), CancellationToken.None);

        var meta = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("30 PR(s) aberto(s)"));
            Assert.That(result.Text, Does.Contain("#30 pr 30"));
            Assert.That(result.Text, Does.Not.Contain("#31 pr 31"));
            Assert.That(meta.GetProperty("count").GetInt32(), Is.EqualTo(30));
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("partialResult").GetBoolean(), Is.True);
        }
    }

    [Test]
    public async Task GhView_CorpoNoCapExato_NaoMarcaTruncamento()
    {
        _github.PullDetailBody = DetailJson(new string('x', 4_000));
        var result = await new GhViewBuiltinTool(_service, _repos).ExecuteAsync(
            Args("""{"number":7}"""), ToolContext(), CancellationToken.None);

        var meta = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Not.Contain("[truncado]"));
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.False);
            Assert.That(meta.GetProperty("partialResult").GetBoolean(), Is.True);
        }
    }

    [Test]
    public async Task GhView_CorpoAcimaDoCap_MarcaComprimentoOriginal()
    {
        _github.PullDetailBody = DetailJson(new string('x', 4_100));
        var result = await new GhViewBuiltinTool(_service, _repos).ExecuteAsync(
            Args("""{"number":7}"""), ToolContext(), CancellationToken.None);

        var meta = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("[truncado]"));
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("originalBodyChars").GetInt32(), Is.EqualTo(4_100));
            Assert.That(meta.GetProperty("partialResult").GetBoolean(), Is.True);
        }
    }

    [Test]
    public async Task GhDiff_ResultadoCompleto_PreservaClassificacaoParcial()
    {
        var result = await new GhDiffBuiltinTool(_service, _repos).ExecuteAsync(
            Args("""{"number":7}"""), ToolContext(), CancellationToken.None);

        var meta = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.False);
            Assert.That(meta.GetProperty("partialResult").GetBoolean(), Is.True);
        }
    }

    [Test]
    public async Task GhTools_Erros_NaoFabricamTruncamento()
    {
        var invalid = await new GhViewBuiltinTool(_service, _repos).ExecuteAsync(
            Args("""{"number":0}"""), ToolContext(), CancellationToken.None);
        var missing = await new GhPullsBuiltinTool(_service, _repos).ExecuteAsync(
            Args("{}"), new BuiltinToolContext("u1", "sem-binding", "r1", _root, _root), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(invalid.Result, Is.Null);
            Assert.That(missing.Result, Is.Null);
        }
    }

    private static string PullsJson(int count) =>
        JsonSerializer.Serialize(Enumerable.Range(1, count).Select(i => new
        {
            number = i,
            title = $"pr {i}",
            draft = false,
            user = new { login = "afonso" },
            head = new { @ref = $"devin/pr-{i}" },
            updated_at = "2026-12-23T10:00:00Z",
            html_url = $"https://github.com/afonsoft/OpenWebUiCode/pull/{i}",
        }));

    private static string DetailJson(string body) =>
        JsonSerializer.Serialize(new
        {
            number = 7,
            title = "feat: painel",
            draft = false,
            user = new { login = "afonso" },
            head = new { @ref = "devin/x", sha = "abc1" },
            updated_at = "2026-12-23T10:00:00Z",
            html_url = "https://github.com/afonsoft/OpenWebUiCode/pull/7",
            body,
            changed_files = 1,
            additions = 1,
            deletions = 0,
            mergeable = true,
        });

    private sealed class GitHubStub : HttpMessageHandler
    {
        public string? PullsBody { get; set; }
        public string? PullDetailBody { get; set; }
        public List<string> PullsQueries { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/pulls", StringComparison.Ordinal))
            {
                PullsQueries.Add(request.RequestUri.Query);
            }

            var body = path.EndsWith("/files", StringComparison.Ordinal)
                ? """[{"filename":"a.cs","patch":"@@ -1 +1 @@\n-a\n+b"}]"""
                : path.Contains("/pulls/", StringComparison.Ordinal)
                    ? PullDetailBody ?? DetailJson("descricao")
                    : path.EndsWith("/pulls", StringComparison.Ordinal)
                        ? PullsBody ?? "[]"
                        : path.EndsWith("/status", StringComparison.Ordinal)
                            ? """{"state":"success","statuses":[]}"""
                            : path.EndsWith("/check-runs", StringComparison.Ordinal)
                                ? """{"check_runs":[]}"""
                                : "{}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler);
    }

    private sealed class StubEnv(string contentRoot) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
