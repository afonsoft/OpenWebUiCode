using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Context;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261225-context-window-coordinator RF-004/RF-005/RF-006:
/// integração do plano efetivo com spawn, uso de contexto e telemetria
/// de pressão — sem substituir o pipeline de compactação existente.
/// </summary>
[TestFixture]
public sealed class ContextWindowCompactionIntegrationTests
{
    private string _dir = null!;
    private string _dbPath = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Join(Path.GetTempPath(), $"owui-ctxwin-compact-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Join(_dir, "t.db");
    }

    [TearDown]
    public void TearDown()
    {
        try { if (Directory.Exists(_dir)) { Directory.Delete(_dir, true); } }
        catch { /* ignore */ }
    }

    private AppDbContext NewDb()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);
        db.Database.EnsureCreated();
        return db;
    }

    private static ContextCompactionService NewService(
        AppDbContext db, ConfigService config, bool withCoordinator)
    {
        var roles = new ModelRoleResolver(db, config,
            _ => Task.FromResult(new List<ModelInfo>()),
            NullLogger<ModelRoleResolver>.Instance);
        var deps = withCoordinator
            ? new CompactionDeps(Window: new ContextWindowCoordinator(config))
            : null;
        return new ContextCompactionService(db, config,
            new FakeSummarizer(), roles,
            NullLogger<ContextCompactionService>.Instance, deps);
    }

    private static List<ChatCompletionMessage> Msgs(int n, int chars) =>
        [.. Enumerable.Range(0, n).Select(i =>
            new ChatCompletionMessage(i % 2 == 0 ? "user" : "assistant", new string('x', chars)))];

    private static ContextWindowMeasurement LargeReserves => new(
        SystemPromptTokens: 10_000,
        ToolSchemaTokens: 8_000,
        OutputReserveTokens: 4_096);

    // Covers RF-003/RF-007: a mesma estimativa de mídia alimenta a guarda
    // de extend_context — base64 200 chars ≈ 150 bytes → ceil(150/3)=50.
    [Test]
    public async Task EstimativaMidia_ImagemInline_UsaCeilBytes3()
    {
        await using var db = NewDb();
        var config = new ConfigService(db, TestCache.Create());
        var svc = NewService(db, config, withCoordinator: true);
        var history = new List<ChatCompletionMessage>
        {
            new("user", "img")
            {
                Images = [new ChatImageData("image/png", new string('a', 200))],
            },
        };

        var tokens = await svc.EstimateWindowMediaTokensAsync(
            history, TestContext.CurrentContext.CancellationToken);

        Assert.That(tokens, Is.EqualTo(50));
    }

    // Covers SPEC-20261226-media-aware-prompt-reserve edge: conversão de
    // arquivo muito grande satura em int.MaxValue sem copiar conteúdo.
    [Test]
    public async Task EstimativaMidia_ArquivoMuitoGrande_SaturaEmIntMax()
    {
        await using var db = NewDb();
        db.Files.Add(new FileEntry
        {
            Id = "huge-file", UserId = "u1", Size = long.MaxValue - 2,
        });
        await db.SaveChangesAsync();
        var history = new List<ChatCompletionMessage>
        {
            new("user", "arquivo", FileIds: ["huge-file"]),
        };

        var tokens = await ContextCompactionService.EstimateWindowMediaTokensAsync(
            db, history, TestContext.CurrentContext.CancellationToken);

        Assert.That(tokens, Is.EqualTo(int.MaxValue));
    }

    // Covers RF-004/RF-005/AC-03: budget efetivo reduz o limiar legado e o
    // resultado carrega causas estruturais de pressão.
    [Test]
    public async Task Spawn_ComCoordenador_UsaBudgetEfetivoECausas()
    {
        await using var db = NewDb();
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("context_window:m1:tokens", 80_000L);
        await config.SetAsync("compaction:threshold", 10_000_000);
        await config.SetAsync("compaction:threshold_tokens", 256_000);
        var svc = NewService(db, config, withCoordinator: true);
        var history = Msgs(80, 2_000); // 160k chars → 40k tokens.

        var result = await svc.MaybeSpawnAsync(
            "c1", history, "m1", null, TestContext.CurrentContext.CancellationToken,
            windowMeasurement: LargeReserves);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Spawned, Is.True);
            Assert.That(result.Trigger, Is.EqualTo("tokens"));
            Assert.That(result.WindowPlan, Is.Not.Null);
            Assert.That(result.WindowPlan!.EffectiveHistoryBudgetTokens, Is.EqualTo(51_504));
            Assert.That(result.PressureCauses, Does.Contain("history"));
            Assert.That(result.PressureCauses, Does.Contain("system_prompt"));
            Assert.That(result.PressureCauses, Does.Contain("tool_schema"));
        }
    }

    // Covers RF-004/AC-09: sem coordenador a construção manual preserva o legado.
    [Test]
    public async Task Spawn_SemCoordenador_MantemLimiarLegado()
    {
        await using var db = NewDb();
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("context_window:m1:tokens", 80_000L);
        await config.SetAsync("compaction:threshold", 10_000_000);
        await config.SetAsync("compaction:threshold_tokens", 256_000);
        var svc = NewService(db, config, withCoordinator: false);
        var history = Msgs(80, 2_000);

        var result = await svc.MaybeSpawnAsync(
            "c1", history, "m1", null, TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Spawned, Is.False);
            Assert.That(result.WindowPlan, Is.Null);
        }
    }

    // Covers RF-006/AC-03: a nota efêmera usa o budget efetivo, não o threshold independente.
    [Test]
    public async Task ContextUsage_ComCoordenador_MostraBudgetEfetivo()
    {
        await using var db = NewDb();
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("context_window:m1:tokens", 80_000L);
        await config.SetAsync("compaction:threshold_tokens", 256_000);
        var svc = NewService(db, config, withCoordinator: true);

        var window = await svc.WithContextUsageAsync(
            "c1", Msgs(2, 10), "m1", TestContext.CurrentContext.CancellationToken,
            windowMeasurement: LargeReserves);

        Assert.That(window[^1].Content, Does.Contain("of 51k tokens used"));
    }

    // Covers RF-003/RF-004/RF-005/AC-06: bytes de mídia entram como estimativa segura,
    // acionam o trigger legado e aparecem como causa numérica/estrutural.
    [Test]
    public async Task Spawn_AttachmentGrande_MediaCauseSemConteudo()
    {
        await using var db = NewDb();
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("context_window:m1:tokens", 100_000L);
        await config.SetAsync("compaction:threshold", 10_000_000);
        await config.SetAsync("compaction:attachment_threshold_bytes", 100L);
        var svc = NewService(db, config, withCoordinator: true);
        var history = new List<ChatCompletionMessage>
        {
            new("user", "imagem", Images:
                [new ChatImageData("image/png", new string('a', 200))]),
        };

        var result = await svc.MaybeSpawnAsync(
            "c1", history, "m1", null, TestContext.CurrentContext.CancellationToken,
            windowMeasurement: new ContextWindowMeasurement(
                SystemPromptTokens: 8_192,
                ToolSchemaTokens: 4_096,
                OutputReserveTokens: 4_096));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Spawned, Is.True);
            Assert.That(result.Trigger, Is.EqualTo("attachments"));
            Assert.That(result.WindowPlan!.MediaTokens, Is.EqualTo(50));
            Assert.That(result.PressureCauses, Does.Contain("attachments"));
            Assert.That(result.PressureCauses, Does.Contain("media"));
        }
    }

    private sealed class FakeSummarizer : IContextSummarizer
    {
        public Task<ContextSummary?> SummarizeAsync(
            string model, string transcript, string? userId, CancellationToken ct,
            string? promptOverride = null, string? contextAppend = null) =>
            Task.FromResult<ContextSummary?>(
                new ContextSummary("RESUMO", [], [], []));
    }
}
