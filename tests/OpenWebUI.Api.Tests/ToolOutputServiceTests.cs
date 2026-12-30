using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Bound genérico de outputs de tool (SPEC-20261016-tool-output-bounding):
/// pass-through sob o limite, overflow → arquivo gerenciado + head/tail,
/// allowlist de leitura, scrub antes de gravar e cleanup &gt;7d.
/// </summary>
[TestFixture]
public class ToolOutputServiceTests
{
    private string _root = null!;
    private string _dbPath = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Join(Path.GetTempPath(), $"owui-tout-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _dbPath = Path.Join(_root, "test.db");
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    private AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);

    private ToolOutputService NewService()
    {
        var db = NewDb();
        db.Database.EnsureCreated();
        return new ToolOutputService(
            new ConfigService(db, TestCache.Create()),
            new StubEnv(_root),
            NullLogger<ToolOutputService>.Instance);
    }

    private string OutputDir => Path.Join(_root, "data", "tool-output");

    private static ToolOutputOwnerScope Owner(
        string user = "u1", string? chat = "c1", string? run = "r1") =>
        new(user, chat, run);

    [Test]
    public async Task Bound_OutputPequeno_PassaIntacto()
    {
        var service = NewService();
        var text = string.Join('\n', Enumerable.Range(1, 30).Select(i => $"linha {i}"));

        var bound = await service.BoundAsync(text, "file_grep", Owner());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bound.Truncated, Is.False);
            Assert.That(bound.Text, Is.EqualTo(text));
            Assert.That(bound.OutputHandle, Is.Null);
        }
        Assert.That(Directory.Exists(OutputDir), Is.False);
    }

    [Test]
    public async Task Bound_OutputGrande_GravaArquivo_EDevolveHeadTail()
    {
        var service = NewService();
        var text = string.Join('\n',
            Enumerable.Range(1, 5000).Select(i => $"linha-{i:D5}"));

        var bound = await service.BoundAsync(text, "file_grep", Owner());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bound.Truncated, Is.True);
            Assert.That(bound.OutputHandle, Does.Match("^tool-output://[0-9a-f]{32}$"));
            Assert.That(bound.TotalLines, Is.EqualTo(5000));
            Assert.That(bound.Text, Does.Contain("linha-00001"));          // head
            Assert.That(bound.Text, Does.Contain("linha-05000"));          // tail
            Assert.That(bound.Text, Does.Not.Contain("linha-03000"));      // meio omitido
            Assert.That(bound.Text, Does.Contain("output completo: tool-output://"));
            Assert.That(bound.Text, Does.Not.Contain(_root));
            Assert.That(bound.Text.Split('\n'), Has.Length.LessThan(2100));
        }

        var resolved = await service.TryResolveHandleAsync(bound.OutputHandle, Owner());
        Assert.That(resolved, Is.Not.Null);
        Assert.That(File.Exists(Path.ChangeExtension(resolved!, ".json")), Is.True);
        var full = await File.ReadAllTextAsync(resolved!);
        Assert.That(full, Does.Contain("linha-03000"));
        Assert.That(full.Split('\n'), Has.Length.EqualTo(5000));
    }

    [Test]
    public async Task Bound_LimiteBytes_TruncaPorBytes()
    {
        await using var db = NewDb();
        db.Database.EnsureCreated();
        var config = new ConfigService(db, TestCache.Create());
        // Limite de bytes apertado — 2000 linhas mas ~4KB.
        await config.SetAsync("builtinTools.outputMaxBytes", 4 * 1024);
        var service = new ToolOutputService(
            config, new StubEnv(_root), NullLogger<ToolOutputService>.Instance);

        var text = string.Join('\n',
            Enumerable.Range(1, 200).Select(i => new string('x', 100)));
        var bound = await service.BoundAsync(text, "shell_exec", Owner());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bound.Truncated, Is.True);
            Assert.That(bound.Text, Has.Length.LessThan(6000));
        }
    }

    [Test]
    public async Task Bound_Secret_ScrubAntesDeGravar()
    {
        var service = NewService();
        var secret = "sk-abcdefghij0123456789abcdefghij";
        var text = string.Join('\n',
            Enumerable.Range(1, 3000).Select(i => $"linha-{i:D5} {secret}"));

        var bound = await service.BoundAsync(text, "shell_exec", Owner());

        Assert.That(bound.OutputHandle, Is.Not.Null);
        var resolved = await service.TryResolveHandleAsync(bound.OutputHandle, Owner());
        Assert.That(resolved, Is.Not.Null);
        var full = await File.ReadAllTextAsync(resolved!);
        var sidecar = await File.ReadAllTextAsync(
            Path.ChangeExtension(resolved!, ".json"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(full, Does.Not.Contain(secret));
            Assert.That(full, Does.Contain("[REDACTED_SECRET]"));
            Assert.That(sidecar, Does.Not.Contain(secret));
            Assert.That(sidecar, Does.Not.Contain("linha-03000"));
            Assert.That(sidecar, Does.Not.Contain(_root));
        }
    }

    /// <summary>Covers RF-001 edge: falha de escrita cai no fallback sem vazar path.</summary>
    [Test]
    public async Task Bound_FalhaEscrita_FallbackSemHandleOuPath()
    {
        Directory.CreateDirectory(Path.Join(_root, "data"));
        await File.WriteAllTextAsync(
            Path.Join(_root, "data", "tool-output"), "não é diretório");
        var service = NewService();
        var text = string.Join('\n',
            Enumerable.Range(1, 3000).Select(i => $"linha-{i:D5}"));

        var bound = await service.BoundAsync(text, "shell_exec", Owner());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bound.Truncated, Is.True);
            Assert.That(bound.OutputHandle, Is.Null);
            Assert.That(bound.Text, Does.Contain("output excedeu o limite"));
            Assert.That(bound.Text, Does.Not.Contain("output completo:"));
            Assert.That(bound.Text, Does.Not.Contain(_root));
        }
    }

    /// <summary>Covers RF-002/AC-03/AC-04: handles novos preservam user/chat sem prender à run.</summary>
    [Test]
    public async Task TryResolveHandle_EscopoCorreto_DonoErradoFalhaFechado()
    {
        var service = NewService();
        var text = string.Join('\n',
            Enumerable.Range(1, 3000).Select(i => $"linha-{i:D5}"));
        var bound = await service.BoundAsync(text, "shell_exec", Owner(run: "r-origem"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await service.TryResolveHandleAsync(bound.OutputHandle, Owner(run: "r-depois")), Is.Not.Null);
            Assert.That(await service.TryResolveHandleAsync(bound.OutputHandle, Owner(user: "u2")), Is.Null);
            Assert.That(await service.TryResolveHandleAsync(bound.OutputHandle, Owner(chat: "c2")), Is.Null);
            Assert.That(await service.TryResolveHandleAsync(bound.OutputHandle, Owner(chat: null)), Is.Null);
            Assert.That(await service.TryResolveHandleAsync("tool-output://00000000000000000000000000000000", Owner()), Is.Null);
            Assert.That(await service.TryResolveHandleAsync("tool-output://nao-e-guid", Owner()), Is.Null);
            Assert.That(await service.TryResolveHandleAsync(null, Owner()), Is.Null);
        }

        var semChat = await service.BoundAsync(
            text, "shell_exec", Owner(chat: null, run: null));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await service.TryResolveHandleAsync(
                semChat.OutputHandle, Owner(chat: null, run: null)), Is.Not.Null);
            Assert.That(await service.TryResolveHandleAsync(
                semChat.OutputHandle, Owner(user: "u2", chat: null, run: null)), Is.Null);
        }
    }

    /// <summary>Covers RF-002/AC-05: sidecar ausente ou corrompido fecha o handle.</summary>
    [Test]
    public async Task TryResolveHandle_SemSidecarValido_FalhaFechado()
    {
        var service = NewService();
        var text = string.Join('\n',
            Enumerable.Range(1, 3000).Select(i => $"linha-{i:D5}"));
        var bound = await service.BoundAsync(text, "shell_exec", Owner());
        var resolved = await service.TryResolveHandleAsync(bound.OutputHandle, Owner());
        Assert.That(resolved, Is.Not.Null);
        var sidecar = Path.ChangeExtension(resolved!, ".json");
        File.Delete(sidecar);

        Assert.That(await service.TryResolveHandleAsync(bound.OutputHandle, Owner()), Is.Null);

        var corrompido = await service.BoundAsync(text, "shell_exec", Owner());
        var resolvidoCorrompido = await service.TryResolveHandleAsync(
            corrompido.OutputHandle, Owner());
        Assert.That(resolvidoCorrompido, Is.Not.Null);
        await File.WriteAllTextAsync(
            Path.ChangeExtension(resolvidoCorrompido!, ".json"), "not-json");
        Assert.That(await service.TryResolveHandleAsync(corrompido.OutputHandle, Owner()), Is.Null);

        var expirado = await service.BoundAsync(text, "shell_exec", Owner());
        var resolvidoExpirado = await service.TryResolveHandleAsync(
            expirado.OutputHandle, Owner());
        Assert.That(resolvidoExpirado, Is.Not.Null);
        await File.WriteAllTextAsync(
            Path.ChangeExtension(resolvidoExpirado!, ".json"),
            """{"UserId":"u1","ChatId":"c1","RunId":"r1","ToolName":"shell_exec","CreatedAtUtc":"2020-01-01T00:00:00+00:00","ExpiresAtUtc":"2020-01-02T00:00:00+00:00"}""");
        Assert.That(await service.TryResolveHandleAsync(expirado.OutputHandle, Owner()), Is.Null);
    }

    /// <summary>Covers RF-004/AC-07: output e sidecar expirados saem juntos.</summary>
    [Test]
    public async Task Cleanup_OutputExpirado_RemoveSidecarJunto()
    {
        var service = NewService();
        var text = string.Join('\n',
            Enumerable.Range(1, 3000).Select(i => $"linha-{i:D5}"));
        var bound = await service.BoundAsync(text, "shell_exec", Owner());
        var resolved = await service.TryResolveHandleAsync(bound.OutputHandle, Owner());
        Assert.That(resolved, Is.Not.Null);
        var sidecar = Path.ChangeExtension(resolved!, ".json");
        var orphanSidecar = Path.Join(OutputDir, "tool_orphan.json");
        await File.WriteAllTextAsync(orphanSidecar, "{}");
        var expired = DateTime.UtcNow.AddDays(-8);
        File.SetLastWriteTimeUtc(resolved!, expired);
        File.SetLastWriteTimeUtc(sidecar, expired);

        var removed = await service.CleanupAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(removed, Is.EqualTo(3));
            Assert.That(File.Exists(resolved!), Is.False);
            Assert.That(File.Exists(sidecar), Is.False);
            Assert.That(File.Exists(orphanSidecar), Is.False);
        }
    }

    [Test]
    public async Task Cleanup_RemoveMais7Dias_PreservaRecentes()
    {
        var service = NewService();
        Directory.CreateDirectory(OutputDir);
        var velho = Path.Join(OutputDir, "tool_velho.txt");
        var novo = Path.Join(OutputDir, "tool_novo.txt");
        var estranho = Path.Join(OutputDir, "not-tool.txt");
        await File.WriteAllTextAsync(velho, "velho");
        await File.WriteAllTextAsync(novo, "novo");
        await File.WriteAllTextAsync(estranho, "não é tool");
        var sidecarRecente = Path.Join(OutputDir, "tool_novo.json");
        await File.WriteAllTextAsync(sidecarRecente, "{}");
        File.SetLastWriteTimeUtc(velho, DateTime.UtcNow.AddDays(-8));

        var removed = await service.CleanupAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(removed, Is.EqualTo(1));
            Assert.That(File.Exists(velho), Is.False);
            Assert.That(File.Exists(novo), Is.True);
            Assert.That(File.Exists(estranho), Is.True); // fora do padrão
            Assert.That(File.Exists(sidecarRecente), Is.True,
                "sidecar recente com output vivo não é órfão nem expirado");
        }
    }

    [Test]
    public async Task Cleanup_DirInexistente_ZeroSemErro()
    {
        var service = NewService();
        Assert.That(await service.CleanupAsync(), Is.Zero);
    }

    [Test]
    public void TryResolveManaged_AceitaToolTxt_NegaResto()
    {
        var service = NewService();
        var dir = Path.Join(_root, "data", "tool-output");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                service.TryResolveManaged(Path.Join(dir, "tool_abc.txt")),
                Is.EqualTo(Path.Join(dir, "tool_abc.txt")));
            Assert.That(service.TryResolveManaged(Path.Join(dir, "evil.md")), Is.Null);
            Assert.That(service.TryResolveManaged("/etc/passwd"), Is.Null);
            Assert.That(
                service.TryResolveManaged(Path.Join(dir, "..", "tool_x.txt")),
                Is.Null);
            Assert.That(
                service.TryResolveManaged(Path.Join(dir, "sub", "tool_x.txt")),
                Is.Null);
            Assert.That(service.TryResolveManaged("relativo.txt"), Is.Null);
            Assert.That(service.TryResolveManaged(null), Is.Null);
        }
    }

    private sealed class StubEnv(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } =
            new NullFileProvider();
    }

    [Test]
    public async Task Cleanup_SegundaExecucao_NaoRemoveNovamente()
    {
        var service = NewService();
        Directory.CreateDirectory(OutputDir);
        var velho = Path.Join(OutputDir, "tool_velho.txt");
        await File.WriteAllTextAsync(velho, "velho");
        File.SetLastWriteTimeUtc(velho, DateTime.UtcNow.AddDays(-8));

        Assert.That(await service.CleanupAsync(), Is.EqualTo(1));
        Assert.That(await service.CleanupAsync(), Is.EqualTo(0));
    }

}
