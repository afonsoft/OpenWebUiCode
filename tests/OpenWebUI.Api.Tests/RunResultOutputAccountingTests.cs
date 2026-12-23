using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Application.Interfaces;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Tools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261223-run-result-output-accounting: contabilidade exata do cap
/// de 6.000 caracteres na colheita de runs delegadas.
/// </summary>
[TestFixture]
public sealed class RunResultOutputAccountingTests
{
    private const string SchemaJson = "{\"type\":\"object\",\"properties\":{\"summary\":{\"type\":\"string\"}},\"required\":[\"summary\"],\"additionalProperties\":false}";

    private string _root = null!;
    private string _workspace = null!;
    private string _uploadDir = null!;
    private string _dbPath = null!;
    private ServiceProvider _provider = null!;
    private FakeDispatcher _dispatcher = null!;

    [SetUp]
    public async Task SetUp()
    {
        _root = Path.Join(Path.GetTempPath(), $"owui-run-result-{Guid.NewGuid():N}");
        _workspace = Path.Join(_root, "workspace");
        _uploadDir = Path.Join(_root, "uploads");
        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(_uploadDir);
        _dbPath = Path.Join(_root, "test.db");

        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(
            o => o.UseSqlite($"Data Source={_dbPath}"));
        _provider = services.BuildServiceProvider();
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.EnsureCreatedAsync();
        db.Users.Add(new User { Id = "u1", Name = "U1", Email = "u1@t.local", Role = "user" });
        db.Chats.Add(new Chat { Id = "c1", UserId = "u1", Title = "t" });
        await db.SaveChangesAsync();
        _dispatcher = new FakeDispatcher();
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
            // Limpeza best-effort.
        }
        catch (UnauthorizedAccessException)
        {
            // Limpeza best-effort.
        }
    }

    private AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);

    private BuiltinToolContext Ctx() => new("u1", "c1", "r1", _workspace, _uploadDir);

    private RunResultBuiltinTool NewTool() =>
        new(NewDb(), NewWorktreeService(), _dispatcher);

    private WorktreeService NewWorktreeService() =>
        new(new StubEnv(_root), new ConfigurationBuilder().Build(),
            _provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<WorktreeService>.Instance);

    private static JsonElement Args(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static JsonElement Metadata(BuiltinToolResult result)
    {
        Assert.That(result.Result, Is.Not.Null);
        return JsonSerializer.SerializeToElement(result.Result);
    }

    private async Task<ChatRun> SeedRunAsync(
        string status, string? content = null, string? id = null)
    {
        await using var db = NewDb();
        var run = new ChatRun
        {
            Id = id ?? Guid.NewGuid().ToString(),
            ChatId = "c1",
            UserId = "u1",
            Model = "m",
            Status = status,
            PartialContent = content,
            Error = status == ChatRunStatus.Failed ? "boom" : null,
            RequestJson = "{}",
        };
        db.ChatRuns.Add(run);
        await db.SaveChangesAsync();
        return run;
    }

    private async Task<ChatRun> SeedStructuredRun(string id, string content, string mode, int attempt = 1)
    {
        await using var db = NewDb();
        var run = new ChatRun
        {
            Id = id,
            ChatId = "c1",
            UserId = "u1",
            Model = "m",
            Status = ChatRunStatus.Completed,
            PartialContent = content,
            RequestJson = "{}",
        };
        StructuredOutput.AttachContract(run,
            new StructuredOutputContract(SchemaJson, mode, attempt));
        db.ChatRuns.Add(run);
        await db.SaveChangesAsync();
        return run;
    }

    [Test]
    public async Task RunResult_LegadoNoCapExato_NaoMarcaTruncamento()
    {
        // Covers RF-001/AC-01: boundary exato não é truncamento.
        var run = await SeedRunAsync(
            ChatRunStatus.Completed, new string('x', 6000));
        var result = await NewTool().ExecuteAsync(
            Args($$"""{"run_id":"{{run.Id}}"}"""), Ctx(), CancellationToken.None);
        var meta = Metadata(result);

        Assert.Multiple(() =>
        {
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.False);
            Assert.That(meta.GetProperty("partialResult").GetBoolean(), Is.True);
            Assert.That(meta.TryGetProperty("originalOutputChars", out _), Is.False);
        });
    }

    [Test]
    public async Task RunResult_LegadoAcimaDoCap_ContaTruncamentoExato()
    {
        // Covers RF-001/AC-02: overflow mínimo prova corte e tamanho original.
        var run = await SeedRunAsync(
            ChatRunStatus.Completed, new string('x', 6001));
        var result = await NewTool().ExecuteAsync(
            Args($$"""{"run_id":"{{run.Id}}"}"""), Ctx(), CancellationToken.None);
        var meta = Metadata(result);

        Assert.Multiple(() =>
        {
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("originalOutputChars").GetInt32(), Is.EqualTo(6001));
            Assert.That(meta.GetProperty("partialResult").GetBoolean(), Is.True);
        });
    }

    [Test]
    public async Task RunResult_StructuredValidoAcimaDoCap_ContaJsonCanonico()
    {
        // Covers RF-002/AC-03: a medida é o JSON canônico, sem alterar structured_output.
        var content = JsonSerializer.Serialize(new { summary = new string('x', 6000) });
        var run = await SeedStructuredRun("structured-large", content, "strict");
        var result = await NewTool().ExecuteAsync(
            Args($$"""{"run_id":"{{run.Id}}"}"""), Ctx(), CancellationToken.None);
        var meta = Metadata(result);

        Assert.Multiple(() =>
        {
            Assert.That(meta.GetProperty("validation_status").GetString(), Is.EqualTo("valid"));
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("originalOutputChars").GetInt32(),
                Is.EqualTo(content.Length));
            Assert.That(meta.GetProperty("partialResult").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("structured_output")
                .GetProperty("summary").GetString()!.Length, Is.EqualTo(6000));
        });
    }

    [Test]
    public async Task RunResult_PermissiveInvalidoAcimaDoCap_ContaOutputOriginal()
    {
        // Covers RF-003/AC-04: warning permissivo ainda expõe contabilidade do output original.
        var run = await SeedStructuredRun("permissive-large", new string('x', 6001), "permissive");
        var result = await NewTool().ExecuteAsync(
            Args($$"""{"run_id":"{{run.Id}}"}"""), Ctx(), CancellationToken.None);
        var meta = Metadata(result);

        Assert.Multiple(() =>
        {
            Assert.That(meta.GetProperty("validation_status").GetString(), Is.EqualTo("invalid"));
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("originalOutputChars").GetInt32(), Is.EqualTo(6001));
            Assert.That(meta.GetProperty("partialResult").GetBoolean(), Is.True);
        });
    }

    [Test]
    public async Task RunResult_StrictRunningOuFailed_NaoFabricaTruncamento()
    {
        // Covers RF-004/AC-05: estados sem conteúdo/strict failure não inventam corte.
        var strict = await SeedStructuredRun("strict-invalid", "prosa inválida", "strict");
        var strictResult = await NewTool().ExecuteAsync(
            Args($$"""{"run_id":"{{strict.Id}}"}"""), Ctx(), CancellationToken.None);
        var running = await SeedRunAsync(ChatRunStatus.Running);
        var runningResult = await NewTool().ExecuteAsync(
            Args($$"""{"run_id":"{{running.Id}}"}"""), Ctx(), CancellationToken.None);
        var failed = await SeedRunAsync(ChatRunStatus.Failed);
        var failedResult = await NewTool().ExecuteAsync(
            Args($$"""{"run_id":"{{failed.Id}}"}"""), Ctx(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            AssertNoPositiveTruncation(Metadata(strictResult));
            AssertNoPositiveTruncation(Metadata(runningResult));
            AssertNoPositiveTruncation(Metadata(failedResult));
        });
    }

    private static void AssertNoPositiveTruncation(JsonElement meta)
    {
        Assert.That(
            meta.TryGetProperty("truncated", out var truncated)
            && truncated.ValueKind == JsonValueKind.True,
            Is.False);
    }

    private sealed class FakeDispatcher : IChatRunDispatcher
    {
        public List<string> Enqueued { get; } = [];
        public bool Enqueue(string runId)
        {
            Enqueued.Add(runId);
            return true;
        }
    }

    private sealed class StubEnv(string contentRoot) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
