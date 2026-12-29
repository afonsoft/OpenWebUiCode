using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Tools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261223-job-output-accounting: contabilidade exata da cauda de
/// <c>job_output</c>, independente do prefixo textual e da compressão.
/// </summary>
public class JobOutputAccountingTests
{
    private string _root = null!;
    private string _workspace = null!;
    private string _dbPath = null!;
    private ServiceProvider _provider = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Join(Path.GetTempPath(), $"owui-job-accounting-{Guid.NewGuid():N}");
        _workspace = Path.Join(_root, "workspace");
        Directory.CreateDirectory(_workspace);
        _dbPath = Path.Join(_root, "test.db");

        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(
            o => o.UseSqlite($"Data Source={_dbPath}"));
        services.AddLogging();
        _provider = services.BuildServiceProvider();
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();
        db.Users.Add(new User { Id = "u1", Name = "U1", Email = "u1@t.local", Role = "user" });
        db.Chats.Add(new Chat { Id = "c1", UserId = "u1", Title = "t" });
        db.SaveChanges();
    }

    [TearDown]
    public async Task TearDown()
    {
        await _provider.DisposeAsync();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Limpeza best-effort em sistemas com arquivo ainda bloqueado.
        }
        catch (UnauthorizedAccessException)
        {
            // Limpeza best-effort em sistemas com arquivo ainda bloqueado.
        }
    }

    private AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);

    private BuiltinToolContext Ctx() => new("u1", "c1", "r1", _workspace, _workspace);

    private ChatJobService NewJobService() =>
        new(_provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<ILogger<ChatJobService>>());

    private static JsonElement Args(string json) =>
        JsonDocument.Parse(json).RootElement;

    private static JsonElement Metadata(BuiltinToolResult result) =>
        JsonSerializer.SerializeToElement(result.Result);

    private async Task<ChatJob> SeedJobWithLogAsync(string content, bool writeFile = true)
    {
        var outputPath = Path.Join(_workspace, $"{Guid.NewGuid():N}.log");
        if (writeFile)
        {
            await File.WriteAllTextAsync(outputPath, content);
        }
        var job = new ChatJob
        {
            ChatId = "c1",
            UserId = "u1",
            RunId = "r1",
            Command = "echo teste",
            WorkspacePath = _workspace,
            Status = ChatJobStatus.Completed,
            OutputPath = outputPath,
            ExitCode = 0,
            StartedAt = 1,
            FinishedAt = 2,
        };
        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.ChatJobs.Add(job);
        await db.SaveChangesAsync();
        return job;
    }

    [Test]
    public async Task LogAcimaDaCauda_MetadataTemTruncamentoETamanhoOriginal()
    {
        var content = new string('x', 250);
        var job = await SeedJobWithLogAsync(content);
        var result = await new JobOutputBuiltinTool(NewJobService()).ExecuteAsync(
            Args($"{{\"job_id\":\"{job.Id}\",\"tail_chars\":100}}"), Ctx(), CancellationToken.None);

        var metadata = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(metadata.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(metadata.GetProperty("originalOutputChars").GetInt32(),
                Is.EqualTo(content.Length));
        }
    }

    [Test]
    public async Task CapExato_MetadataNaoMarcaTruncamento()
    {
        var content = new string('x', 100);
        var job = await SeedJobWithLogAsync(content);
        var result = await new JobOutputBuiltinTool(NewJobService()).ExecuteAsync(
            Args($"{{\"job_id\":\"{job.Id}\",\"tail_chars\":100}}"), Ctx(), CancellationToken.None);

        var metadata = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(metadata.GetProperty("truncated").GetBoolean(), Is.False);
            Assert.That(metadata.TryGetProperty("originalOutputChars", out _), Is.False);
        }
    }

    [Test]
    public async Task LogCurtoComecandoComReticencias_NaoConfundeComoCorte()
    {
        var job = await SeedJobWithLogAsync("… saída curta completa");
        var result = await new JobOutputBuiltinTool(NewJobService()).ExecuteAsync(
            Args($"{{\"job_id\":\"{job.Id}\",\"tail_chars\":100}}"), Ctx(), CancellationToken.None);

        Assert.That(Metadata(result).GetProperty("truncated").GetBoolean(), Is.False);
    }

    [Test]
    public async Task LogTruncadoComprimido_MantemContabilidadeMesmoSemPrefixo()
    {
        var job = await SeedJobWithLogAsync(new string('x', 3_000));
        var runner = new FakeTokenOptimizerRunner(
            new TokenOptimizerProcessResult(0, "{\"version\":\"5.1.0\"}", "", false),
            new TokenOptimizerProcessResult(0, "compressed-output", "", false));
        var optimizer = new TokenOptimizationService(runner: runner);
        var result = await new JobOutputBuiltinTool(NewJobService(), optimizer).ExecuteAsync(
            Args($"{{\"job_id\":\"{job.Id}\",\"tail_chars\":2048}}"), Ctx(), CancellationToken.None);

        var metadata = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("compressed-output"));
            Assert.That(metadata.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(metadata.GetProperty("originalOutputChars").GetInt32(), Is.EqualTo(3_000));
        }
    }

    [Test]
    public async Task ArquivoDeLogInexistente_MetadataNaoTruncaNemInventaTamanho()
    {
        var job = await SeedJobWithLogAsync(string.Empty, writeFile: false);
        var result = await new JobOutputBuiltinTool(NewJobService()).ExecuteAsync(
            Args($"{{\"job_id\":\"{job.Id}\",\"tail_chars\":100}}"), Ctx(), CancellationToken.None);

        var metadata = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(metadata.GetProperty("truncated").GetBoolean(), Is.False);
            Assert.That(metadata.TryGetProperty("originalOutputChars", out _), Is.False);
        }
    }

    [Test]
    public async Task Executor_EnvelopeFinal_TemTruncamentoEOriginalConhecidos()
    {
        var content = new string('x', 250);
        var job = await SeedJobWithLogAsync(content);
        var jobs = NewJobService();
        await using var db = NewDb();
        var cache = TestCache.Create();
        var config = new ConfigService(db, cache);
        var registry = new BuiltinToolRegistry(
            [new JobOutputBuiltinTool(jobs)], new ConfigurationBuilder().Build());
        var executor = new ToolExecutor(db, new StubHttpClientFactory(),
            new PythonToolExecutor(new ConfigurationBuilder().Build()),
            new McpClientService(db, cache), registry, config);

        var tools = await executor.LoadEnabledAsync("u1", ["builtin:job_output"]);
        var outcome = await executor.ExecuteAsync(tools, "builtin_job_output",
            $"{{\"job_id\":\"{job.Id}\",\"tail_chars\":100}}", Ctx(), CancellationToken.None);
        var envelope = ToolResultRuntimeEnvelope.Apply(
            outcome.Result, "call-job-output", "builtin_job_output", "success", 1,
            outcome.Text, outcome.OutputTruncated, outcome.OriginalOutputChars);
        var output = envelope.GetProperty("runtime").GetProperty("output");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.OutputTruncated, Is.True);
            Assert.That(outcome.OriginalOutputChars, Is.EqualTo(content.Length));
            Assert.That(output.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(output.GetProperty("truncationKnown").GetBoolean(), Is.True);
            Assert.That(output.GetProperty("originalChars").GetInt32(), Is.EqualTo(content.Length));
            Assert.That(envelope.GetRawText(), Does.Not.Contain(content));
        }
    }

    [Test]
    public async Task JobInexistente_NaoFabricaMetadataDeTruncamento()
    {
        var result = await new JobOutputBuiltinTool(NewJobService()).ExecuteAsync(
            Args("{\"job_id\":\"nao-existe\"}"), Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("não encontrado"));
            Assert.That(result.Result, Is.Null);
        }
    }

    [Test]
    public async Task Watcher_JobReal_PersisteOutputParaContabilidade()
    {
        var jobs = NewJobService();
        var job = await jobs.StartAsync("echo watcher-output", Ctx(), CancellationToken.None);

        ChatJob? final = null;
        for (var i = 0; i < 100; i++)
        {
            final = await jobs.GetAsync("u1", job.Id, CancellationToken.None);
            if (final?.Status != ChatJobStatus.Running)
            {
                break;
            }
            await Task.Delay(100, CancellationToken.None);
        }

        var output = await jobs.GetOutputAsync("u1", job.Id, 8_000, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(final?.Status, Is.EqualTo(ChatJobStatus.Completed));
            Assert.That(output!.Value.Output, Does.Contain("watcher-output"));
            Assert.That(output.Value.Truncated, Is.False);
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class FakeTokenOptimizerRunner(params TokenOptimizerProcessResult[] results)
        : ITokenOptimizationProcessRunner
    {
        private readonly Queue<TokenOptimizerProcessResult> _results = new(results);

        public Task<TokenOptimizerProcessResult> RunAsync(
            TokenOptimizerProcessRequest request, CancellationToken ct)
        {
            var result = _results.Count > 0
                ? _results.Dequeue()
                : new TokenOptimizerProcessResult(-1, "", "not found", false);
            return Task.FromResult(result);
        }
    }
}
