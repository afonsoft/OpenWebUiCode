using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools.Tools;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Cobertura do pacing dinâmico de <c>/loop</c>
/// (SPEC-20261213-loop-dynamic-pacing): criação de loop dinâmico sem
/// intervalo, tool <c>loop_pace</c> (clamp, payload, no-op fora de
/// loop), rearme consumindo a decisão, fallback sem decisão e backoff
/// por no-change.
/// </summary>
[TestFixture]
public class LoopDynamicPacingTests
{
    private string _dbPath = null!;

    [SetUp]
    public void SetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"owui-loopdyn-{Guid.NewGuid():N}.db");
        using var db = NewDb();
        db.Database.EnsureCreated();
        db.Users.Add(new User { Id = "u1", Name = "U1", Email = "u1@c.local", Role = "user" });
        db.Chats.Add(new Chat
        {
            Id = "c1", UserId = "u1", Title = "chat",
            ModelsJson = "[\"fake:1\"]", CreatedAt = 1, UpdatedAt = 1,
        });
        db.SaveChanges();
    }

    [TearDown]
    public void TearDown()
    {
        if (File.Exists(_dbPath))
        {
            TestInfra.DeleteDb(_dbPath);
        }
    }

    private AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);

    // ---- criação dinâmica (RF-001) ----

    [Test]
    public async Task Handle_PromptWithoutInterval_CreatesDynamicLoop()
    {
        using var db = NewDb();
        var user = await db.Users.FirstAsync();
        var chat = await db.Chats.FirstAsync();
        var service = new LoopService(db);

        var outcome = await service.HandleAsync(
            user, chat, "check whether CI passed", "fake:1", default);

        Assert.That(outcome.Kind, Is.EqualTo("created-dynamic"));
        var loop = await db.Automations.SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(loop.ActionJson, Is.EqualTo(LoopService.DynamicPacingJson));
            Assert.That(loop.IntervalMinutes,
                Is.EqualTo(LoopService.DefaultDynamicIntervalMinutes));
            Assert.That(loop.IsSessionLoop, Is.True);
        }
    }

    // ---- tool loop_pace (RF-002/005) ----

    private static BuiltinToolContext Ctx(string? runId = "r1") =>
        new("u1", "c1", runId, "/tmp", "/tmp");

    private static JsonElement Args(string json) =>
        JsonDocument.Parse(json).RootElement;

    [Test]
    public async Task LoopPace_WritesDecisionConfig()
    {
        using var db = NewDb();
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("r:r1:loop", "auto-1", default);
        var tool = new LoopPaceBuiltinTool(config);

        var result = await tool.ExecuteAsync(
            Args("{\"minutes\": 15, \"reason\": \"build ainda rodando\"}"),
            Ctx(), default);

        Assert.That(result.Text, Does.Contain("15"));
        var payload = await config.GetAsync<string?>("loop:auto-1:pace", null, default);
        Assert.That(payload, Is.Not.Null);
        using var doc = JsonDocument.Parse(payload!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(doc.RootElement.GetProperty("minutes").GetInt32(), Is.EqualTo(15));
            Assert.That(doc.RootElement.GetProperty("reason").GetString(),
                Is.EqualTo("build ainda rodando"));
        }
    }

    [Test]
    public async Task LoopPace_ClampsToSixtyMinutes()
    {
        using var db = NewDb();
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("r:r1:loop", "auto-1", default);
        var tool = new LoopPaceBuiltinTool(config);

        await tool.ExecuteAsync(Args("{\"minutes\": 240, \"reason\": \"x\"}"), Ctx(), default);

        var payload = await config.GetAsync<string?>("loop:auto-1:pace", null, default);
        using var doc = JsonDocument.Parse(payload!);
        Assert.That(doc.RootElement.GetProperty("minutes").GetInt32(), Is.EqualTo(60));
    }

    [Test]
    public async Task LoopPace_OutsideLoopRun_IsNoOp()
    {
        using var db = NewDb();
        var config = new ConfigService(db, TestCache.Create());
        var tool = new LoopPaceBuiltinTool(config);

        var result = await tool.ExecuteAsync(
            Args("{\"minutes\": 5, \"reason\": \"x\"}"), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("não é uma iteração"));
            Assert.That(await config.GetAsync<string?>("loop:auto-1:pace", null, default), Is.Null);
        }
    }

    [Test]
    public void LoopPace_TierAndRegistration()
    {
        using var db = NewDb();
        var tool = new LoopPaceBuiltinTool(new ConfigService(db, TestCache.Create()));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tool.Tier, Is.EqualTo(ApprovalTier.Read));
            Assert.That(tool.Name, Is.EqualTo("loop_pace"));
        }
    }

    // ---- rearme (RF-003/004/006) ----

    private async Task<Automation> SeedDynamicLoopAsync(AppDbContext db)
    {
        var loop = new Automation
        {
            UserId = "u1", Name = "loop dyn", Prompt = "check ci",
            ModelId = "fake:1", ScheduleKind = "interval", IntervalMinutes = 10,
            ActionKind = "run", ActionJson = LoopService.DynamicPacingJson,
            ChatId = "c1", IsSessionLoop = true,
        };
        db.Automations.Add(loop);
        await db.SaveChangesAsync();
        return loop;
    }

    [Test]
    public async Task Rearm_PaceDecision_AppliesDelayAndConsumesKeys()
    {
        using var db = NewDb();
        var loop = await SeedDynamicLoopAsync(db);
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync($"loop:{loop.Id}:pace",
            "{\"minutes\": 20, \"reason\": \"pr quieto\"}", default);
        await config.SetAsync($"loop:{loop.Id}:run", "r1", default);
        var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var loops = new LoopService(db);

        await AutomationScheduler.RearmOneAsync(db, config, loops, loop, default);

        var updated = await db.Automations.SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated.IntervalMinutes, Is.EqualTo(20));
            Assert.That(updated.NextRunAt, Is.GreaterThanOrEqualTo(before + 20 * 60 - 5));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await config.GetAsync<string?>($"loop:{loop.Id}:pace", null, default), Is.Null);
            Assert.That(await config.GetAsync<string?>($"loop:{loop.Id}:run", null, default), Is.Null);
        }
        // RF-004: nota de pacing persistida no chat.
        var note = await db.ChatMessages.SingleAsync(m => m.ChatId == "c1" && m.Role == "system");
        Assert.That(note.Content, Does.Contain("20m"));
        Assert.That(note.Content, Does.Contain("pr quieto"));
    }

    [Test]
    public async Task Rearm_NoDecisionRunStillRunning_Waits()
    {
        using var db = NewDb();
        var loop = await SeedDynamicLoopAsync(db);
        var config = new ConfigService(db, TestCache.Create());
        db.ChatRuns.Add(new ChatRun
        {
            Id = "r1",
            ChatId = "c1",
            UserId = "u1",
            Model = "fake:1",
            RequestJson = "{}",
            Status = ChatRunStatus.Running,
        });
        await db.SaveChangesAsync();
        await config.SetAsync($"loop:{loop.Id}:run", "r1", default);
        var originalNext = loop.NextRunAt;

        await AutomationScheduler.RearmOneAsync(db, config, new LoopService(db), loop, default);

        var updated = await db.Automations.SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated.NextRunAt, Is.EqualTo(originalNext));
            Assert.That(updated.IntervalMinutes, Is.EqualTo(10));
        }
    }

    [Test]
    public async Task Rearm_NoDecisionRunFinished_DefaultTenMinutes()
    {
        using var db = NewDb();
        var loop = await SeedDynamicLoopAsync(db);
        var config = new ConfigService(db, TestCache.Create());
        db.ChatRuns.Add(new ChatRun
        {
            Id = "r1", ChatId = "c1", UserId = "u1", Model = "fake:1",
            RequestJson = "{}", Status = ChatRunStatus.Completed,
        });
        await db.SaveChangesAsync();
        await config.SetAsync($"loop:{loop.Id}:run", "r1", default);

        await AutomationScheduler.RearmOneAsync(db, config, new LoopService(db), loop, default);

        var updated = await db.Automations.SingleAsync();
        Assert.That(updated.IntervalMinutes,
            Is.EqualTo(LoopService.DefaultDynamicIntervalMinutes));
    }

    [Test]
    public async Task Rearm_NoChangeStreak_DoublesDelayUpToSixty()
    {
        using var db = NewDb();
        var loop = await SeedDynamicLoopAsync(db);
        var config = new ConfigService(db, TestCache.Create());
        // Mesma resposta do assistente na iteração anterior (hash igual) e
        // streak em 2 → esta é a 3ª no-change consecutiva: o delay dobra
        // uma vez (10 → 20).
        db.ChatMessages.Add(new ChatMessage
        {
            ChatId = "c1",
            Role = "assistant",
            Content = "nada mudou",
            Position = 0,
            Timestamp = 100,
        });
        await db.SaveChangesAsync();
        var hash = AutomationService.StableHash("nada mudou");
        await config.SetAsync($"loop:{loop.Id}:lasthash", hash, default);
        await config.SetAsync($"loop:{loop.Id}:streak", 2, default);
        await config.SetAsync($"loop:{loop.Id}:pace",
            "{\"minutes\": 10, \"reason\": \"sem novidade\"}", default);

        await AutomationScheduler.RearmOneAsync(db, config, new LoopService(db), loop, default);

        var updated = await db.Automations.SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated.IntervalMinutes, Is.EqualTo(20));
            Assert.That(await config.GetAsync($"loop:{loop.Id}:streak", 0, default), Is.EqualTo(3));
        }
    }

    [Test]
    public async Task Rearm_ChangedResponse_ResetsStreak()
    {
        using var db = NewDb();
        var loop = await SeedDynamicLoopAsync(db);
        var config = new ConfigService(db, TestCache.Create());
        db.ChatMessages.Add(new ChatMessage
        {
            ChatId = "c1",
            Role = "assistant",
            Content = "deploy finished!",
            Position = 0,
            Timestamp = 100,
        });
        await db.SaveChangesAsync();
        await config.SetAsync($"loop:{loop.Id}:lasthash",
            AutomationService.StableHash("outra coisa"), default);
        await config.SetAsync($"loop:{loop.Id}:streak", 3, default);
        await config.SetAsync($"loop:{loop.Id}:pace",
            "{\"minutes\": 5, \"reason\": \"terminou!\"}", default);

        await AutomationScheduler.RearmOneAsync(db, config, new LoopService(db), loop, default);

        var updated = await db.Automations.SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated.IntervalMinutes, Is.EqualTo(5));
            Assert.That(await config.GetAsync($"loop:{loop.Id}:streak", 0, default), Is.Zero);
        }
    }

    [Test]
    public async Task Rearm_NoChangeAtThreshold_PausesDynamicLoop()
    {
        using var db = NewDb();
        var loop = await SeedDynamicLoopAsync(db);
        var config = new ConfigService(db, TestCache.Create());
        db.ChatMessages.Add(new ChatMessage
        {
            ChatId = "c1",
            Role = "assistant",
            Content = "nada mudou",
            Position = 0,
            Timestamp = 100,
        });
        await db.SaveChangesAsync();
        await config.SetAsync($"loop:{loop.Id}:lasthash",
            AutomationService.StableHash("nada mudou"), default);
        await config.SetAsync($"loop:{loop.Id}:streak",
            AutomationScheduler.NoChangePauseThreshold - 1, default);
        await config.SetAsync($"loop:{loop.Id}:pace",
            "{\"minutes\": 10, \"reason\": \"sem novidade\"}", default);
        await config.SetAsync($"loop:{loop.Id}:run", "r1", default);

        await AutomationScheduler.RearmOneAsync(db, config, new LoopService(db), loop, default);

        var updated = await db.Automations.SingleAsync();
        var note = await db.ChatMessages.SingleAsync(
            m => m.ChatId == "c1" && m.Role == "system");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated.Enabled, Is.False);
            Assert.That(updated.NextRunAt, Is.Null);
            Assert.That(note.Content, Does.Contain("pausado"));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await config.GetAsync<string?>(
                    $"loop:{loop.Id}:paused", null, default), Is.EqualTo("nochange"));
            Assert.That(await config.GetAsync<string?>(
                $"loop:{loop.Id}:pace", null, default), Is.Null);
            Assert.That(await config.GetAsync<string?>(
                $"loop:{loop.Id}:run", null, default), Is.Null);
        }
    }
}
