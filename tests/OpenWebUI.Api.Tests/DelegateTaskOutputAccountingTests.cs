using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Application.Interfaces;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Tools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261223-delegate-output-accounting: contabilidade exata do cap
/// de 6.000 caracteres na delegação síncrona wait=true.
/// </summary>
[TestFixture]
public sealed class DelegateTaskOutputAccountingTests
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
        _root = Path.Join(Path.GetTempPath(), $"owui-delegate-result-{Guid.NewGuid():N}");
        _workspace = Path.Join(_root, "workspace");
        _uploadDir = Path.Join(_root, "uploads");
        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(_uploadDir);
        _dbPath = Path.Join(_root, "test.db");

        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(
            o => o.UseSqlite($"Data Source={_dbPath}"));
        services.AddLogging();
        services.AddHybridCache();
        services.AddSingleton<IHostEnvironment>(new StubEnv(_root));
        services.AddScoped<ConfigService>();
        services.AddScoped<WorkspaceRepoService>();
        services.AddScoped<ProviderService>();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddScoped<NotificationService>();
        services.AddScoped<AutomationService>();
        services.AddSingleton<IHttpClientFactory>(
            new StubHttpClientFactory());
        services.AddScoped<GitHubService>();
        _dispatcher = new FakeDispatcher();
        services.AddSingleton<IChatRunDispatcher>(_dispatcher);
        _provider = services.BuildServiceProvider();

        await using var db = NewDb();
        await db.Database.EnsureCreatedAsync(CancellationToken.None);
        await db.Users.AddAsync(new User { Id = "u1", Name = "U1", Email = "u1@t.local", Role = "user" },
            CancellationToken.None);
        await db.Chats.AddAsync(new Chat { Id = "c1", UserId = "u1", Title = "t" },
            CancellationToken.None);
        await db.ChatRuns.AddAsync(new ChatRun
        {
            Id = "r1",
            ChatId = "c1",
            UserId = "u1",
            Model = "m/x",
            Status = ChatRunStatus.Running,
            RequestJson = JsonSerializer.Serialize(
                new ChatCompletionRequest("m/x",
                    [new ChatCompletionMessage("user", "delegue")],
                    Stream: true, ToolIds: ["builtin:delegate_task"])),
            CreatedAt = 1,
        }, CancellationToken.None);
        await db.SaveChangesAsync(CancellationToken.None);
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

    private DelegateTaskBuiltinTool NewTool() =>
        new(_provider.GetRequiredService<IServiceScopeFactory>(), _dispatcher);

    private static JsonElement Args(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static JsonElement Metadata(BuiltinToolResult result)
    {
        Assert.That(result.Result, Is.Not.Null);
        return JsonSerializer.SerializeToElement(result.Result);
    }

    private async Task<string> WaitForEnqueuedAsync(int count)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(3);
        while (_dispatcher.Enqueued.Count < count && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10, CancellationToken.None);
        }

        Assert.That(_dispatcher.Enqueued, Has.Count.GreaterThanOrEqualTo(count));
        return _dispatcher.Enqueued[count - 1];
    }

    private async Task CompleteRunAsync(string runId, string? content,
        string status = ChatRunStatus.Completed)
    {
        await using var db = NewDb();
        var run = await db.ChatRuns.SingleAsync(r => r.Id == runId, CancellationToken.None);
        run.Status = status;
        run.PartialContent = content;
        run.Error = status == ChatRunStatus.Failed ? "boom" : null;
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private Task<BuiltinToolResult> StartDelegateAsync(string args) =>
        NewTool().ExecuteAsync(Args(args), Ctx(), CancellationToken.None);

    private static Task<BuiltinToolResult> AwaitDelegateAsync(
        Task<BuiltinToolResult> pending) =>
        pending.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);

    [TestCase(6000, false)]
    [TestCase(6001, true)]
    public async Task Delegate_LegadoNoCap_ContaBoundaryExato(int chars, bool expectedTruncated)
    {
        // Covers RF-001/AC-01/AC-02: o boundary exato decide true/false sem copiar conteúdo.
        var pending = StartDelegateAsync("""{"prompt":"resuma","wait":true}""");
        var childId = await WaitForEnqueuedAsync(1);
        await CompleteRunAsync(childId, new string('x', chars));

        var result = await AwaitDelegateAsync(pending);
        var meta = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.EqualTo(expectedTruncated));
            Assert.That(meta.GetProperty("partialResult").GetBoolean(), Is.True);
            Assert.That(meta.TryGetProperty("originalOutputChars", out var original),
                Is.EqualTo(expectedTruncated));
            if (expectedTruncated)
            {
                Assert.That(original.GetInt32(), Is.EqualTo(chars));
            }
        }
    }

    [Test]
    public async Task Delegate_StructuredValidoAcimaDoCap_ContaJsonCanonico()
    {
        // Covers RF-002/AC-03: a medida é o JSON canônico, sem alterar structured_output.
        var pending = StartDelegateAsync(
            $$"""{"prompt":"resuma","wait":true,"output_schema":{{SchemaJson}},"schema_mode":"strict"}""");
        var childId = await WaitForEnqueuedAsync(1);
        var content = JsonSerializer.Serialize(new { summary = new string('x', 6000) });
        await CompleteRunAsync(childId, content);

        var result = await AwaitDelegateAsync(pending);
        var meta = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("validation_status").GetString(), Is.EqualTo("valid"));
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("originalOutputChars").GetInt32(),
                Is.EqualTo(content.Length));
            Assert.That(meta.GetProperty("partialResult").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("structured_output")
                .GetProperty("summary").GetString()!, Has.Length.EqualTo(6000));
        }
    }

    [Test]
    public async Task Delegate_PermissiveInvalidoAcimaDoCap_ContaPrimeiroOutput()
    {
        // Covers RF-003/AC-04: após a retentativa, o warning permissivo mede o primeiro output original.
        var pending = StartDelegateAsync(
            $$"""{"prompt":"resuma","wait":true,"output_schema":{{SchemaJson}},"schema_mode":"permissive"}""");
        var firstId = await WaitForEnqueuedAsync(1);
        await CompleteRunAsync(firstId, new string('x', 6001));
        var retryId = await WaitForEnqueuedAsync(2);
        await CompleteRunAsync(retryId, "ainda inválido");

        var result = await AwaitDelegateAsync(pending);
        var meta = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("validation_status").GetString(), Is.EqualTo("invalid"));
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("originalOutputChars").GetInt32(), Is.EqualTo(6001));
            Assert.That(meta.GetProperty("partialResult").GetBoolean(), Is.True);
        }
    }

    [Test]
    public async Task Delegate_StrictInvalidoOuFailed_NaoFabricaTruncamento()
    {
        // Covers RF-004/AC-05: strict failure e falha terminal não inventam corte.
        var strictPending = StartDelegateAsync(
            $$"""{"prompt":"resuma","wait":true,"output_schema":{{SchemaJson}},"schema_mode":"strict"}""");
        var strictFirstId = await WaitForEnqueuedAsync(1);
        await CompleteRunAsync(strictFirstId, "prosa inválida");
        var strictRetryId = await WaitForEnqueuedAsync(2);
        await CompleteRunAsync(strictRetryId, "ainda inválido");
        var strictResult = await AwaitDelegateAsync(strictPending);

        var failedPending = StartDelegateAsync("""{"prompt":"resuma","wait":true}""");
        var failedId = await WaitForEnqueuedAsync(3);
        await CompleteRunAsync(failedId, null, ChatRunStatus.Failed);
        var failedResult = await AwaitDelegateAsync(failedPending);

        using (Assert.EnterMultipleScope())
        {
            AssertNoPositiveTruncation(Metadata(strictResult));
            AssertNoPositiveTruncation(Metadata(failedResult));
        }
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

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class StubEnv(string contentRoot) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    // RF-007: relatório completo no wait síncrono carrega
    // report_contract_status=complete no resultado estrutural.
    [Test]
    public async Task Delegate_RelatorioCompleto_ContratoCompleto()
    {
        var pending = StartDelegateAsync("""{"prompt":"resuma","wait":true}""");
        var childId = await WaitForEnqueuedAsync(1);
        await CompleteRunAsync(childId, """
            ## Done
            Implementado.

            ## Evidence
            Testes verdes.

            ## Deviations
            Nenhum.

            ## Pending
            Nada.
            """);

        var result = await AwaitDelegateAsync(pending);
        var meta = Metadata(result);
        Assert.That(meta.GetProperty("report_contract_status").GetString(),
            Is.EqualTo("complete"));
    }

    // RF-007: relatório incompleto não é plenamente confiável — aviso
    // estrutural no resultado, seções ausentes listadas e warning no texto.
    [Test]
    public async Task Delegate_RelatorioIncompleto_AvisoEstrutural()
    {
        var pending = StartDelegateAsync("""{"prompt":"resuma","wait":true}""");
        var childId = await WaitForEnqueuedAsync(1);
        await CompleteRunAsync(childId, "## Done\nImplementado.\n");

        var result = await AwaitDelegateAsync(pending);
        var meta = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("report_contract_status").GetString(),
                Is.EqualTo("incomplete"));
            var missing = meta.GetProperty("report_contract_missing");
            Assert.That(missing.GetArrayLength(), Is.EqualTo(3));
            Assert.That(result.Text, Does.Contain("report_contract_status=incomplete"));
        }
    }
}
