using Microsoft.EntityFrameworkCore;
using OpenWebUI.Domain;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Cobertura da higiene de contexto de loops
/// (SPEC-20261213-loop-context-hygiene): compactação de iterações no
/// contexto do modelo, checkpoint de foco, auto-pausa por no-change,
/// circuit breaker de 3 falhas em loops e retomada.
/// </summary>
[TestFixture]
public class LoopContextHygieneTests
{
    private string _dbPath = null!;

    [SetUp]
    public void SetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"owui-loophyg-{Guid.NewGuid():N}.db");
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

    private static ChatCompletionMessage User(string content) => new("user", content);
    private static ChatCompletionMessage Assistant(string content) => new("assistant", content);

    // ---- compactação (RF-001) ----

    [Test]
    public void Compact_OlderIterations_CollapseToOneLine()
    {
        var history = new List<ChatCompletionMessage>
        {
            User("pergunta inicial do usuário"),
            Assistant("resposta inicial"),
            User("check the deploy"),
            Assistant("ainda rodando"),
            User("check the deploy"),
            Assistant("ainda rodando de novo"),
            User("check the deploy"),
            Assistant("deploy finished!"),
        };

        var compacted = LoopContextCompactor.Compact(history, "check the deploy");
        using (Assert.EnterMultipleScope())
        {

            // Interações do usuário intactas + 2 linhas compactadas + última íntegra.
            Assert.That(compacted.Count(m => m.Role == "system"
                && m.Content!.StartsWith("[loop compactado]")), Is.EqualTo(2));
            Assert.That(compacted.Last().Content, Is.EqualTo("deploy finished!"));
            Assert.That(compacted.Count(m => m.Content == "ainda rodando"), Is.Zero);
            Assert.That(compacted.First().Content, Is.EqualTo("pergunta inicial do usuário"));
        }
    }

    [Test]
    public void Compact_SingleIteration_Untouched()
    {
        var history = new List<ChatCompletionMessage>
        {
            User("check the deploy"),
            Assistant("rodando"),
        };
        var compacted = LoopContextCompactor.Compact(history, "check the deploy");
        Assert.That(compacted, Has.Count.EqualTo(2));
    }

    [Test]
    public void Compact_HiddenPrefixPrompts_AlsoCompacted()
    {
        var history = new List<ChatCompletionMessage>
        {
            User("[loop abc12345 — iteração agendada] check ci"),
            Assistant("nothing"),
            User("[loop abc12345 — iteração agendada] check ci"),
            Assistant("nothing again"),
        };
        var compacted = LoopContextCompactor.Compact(
            history, "[loop abc12345 — iteração agendada] check ci");
        Assert.That(compacted.Count(m => m.Role == "system"
            && m.Content!.StartsWith("[loop compactado]")), Is.EqualTo(1));
    }

    [Test]
    public void Compact_VerdictCapped()
    {
        var longReply = new string('x', 200);
        var history = new List<ChatCompletionMessage>
        {
            User("p"), Assistant(longReply),
            User("p"), Assistant("last"),
        };
        var compacted = LoopContextCompactor.Compact(history, "p");
        var line = compacted.First(m => m.Content!.StartsWith("[loop compactado]"));
        Assert.That(line.Content!, Has.Length.LessThan(160));
    }

    // ---- auto-pausa por no-change (RF-003) ----

    private async Task<Automation> SeedFixedLoopAsync(AppDbContext db, int createdAt = 1)
    {
        var loop = new Automation
        {
            UserId = "u1", Name = "loop fixo", Prompt = "check ci",
            ModelId = "fake:1", ScheduleKind = "interval", IntervalMinutes = 5,
            ActionKind = "run", ChatId = "c1", IsSessionLoop = true,
            CreatedAt = createdAt,
        };
        db.Automations.Add(loop);
        await db.SaveChangesAsync();
        return loop;
    }

    private async Task SeedIterationsAsync(AppDbContext db, Automation loop, int count)
    {
        for (var i = 0; i < count; i++)
        {
            db.AutomationRuns.Add(new AutomationRun
            {
                AutomationId = loop.Id, Status = "ok",
                StartedAt = 100 + i, FinishedAt = 100 + i,
            });
        }
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task NoChange_StreakAtThreshold_PausesLoop()
    {
        using var db = NewDb();
        var loop = await SeedFixedLoopAsync(db);
        await SeedIterationsAsync(db, loop, 6);
        db.ChatMessages.Add(new ChatMessage
        {
            ChatId = "c1",
            Role = "assistant",
            Content = "nada mudou",
            Position = 0,
            Timestamp = 200,
        });
        await db.SaveChangesAsync();
        var config = new ConfigService(db, TestCache.Create());
        // Streak já em 4 com o mesmo hash — esta é a 5ª consecutiva.
        await config.SetAsync($"loop:{loop.Id}:lasthash",
            AutomationService.StableHash("nada mudou"), default);
        await config.SetAsync($"loop:{loop.Id}:streak", 4, default);
        await config.SetAsync($"loop:{loop.Id}:itercount", 5, default);

        await AutomationScheduler.PauseIfNoChangeAsync(
            db, config, new LoopService(db), loop, default);

        var updated = await db.Automations.SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated.Enabled, Is.False);
            Assert.That(await config.GetAsync<string?>(
                $"loop:{updated.Id}:paused", null, default), Is.EqualTo("nochange"));
        }

        var note = await db.ChatMessages.SingleAsync(
                    m => m.ChatId == "c1" && m.Role == "system");
        Assert.That(note.Content, Does.Contain("pausado"));
    }

    [Test]
    public async Task NoChange_NoNewIteration_NoEvaluation()
    {
        using var db = NewDb();
        var loop = await SeedFixedLoopAsync(db);
        await SeedIterationsAsync(db, loop, 6);
        var config = new ConfigService(db, TestCache.Create());
        // itercount já igual ao número de runs — nada a avaliar.
        await config.SetAsync($"loop:{loop.Id}:itercount", 6, default);
        await config.SetAsync($"loop:{loop.Id}:streak", 4, default);
        await config.SetAsync($"loop:{loop.Id}:lasthash",
            AutomationService.StableHash("x"), default);

        await AutomationScheduler.PauseIfNoChangeAsync(
            db, config, new LoopService(db), loop, default);

        Assert.That((await db.Automations.SingleAsync()).Enabled, Is.True);
    }

    [Test]
    public async Task NoChange_ChangedResponse_ResetsStreakKeepsEnabled()
    {
        using var db = NewDb();
        var loop = await SeedFixedLoopAsync(db);
        await SeedIterationsAsync(db, loop, 3);
        db.ChatMessages.Add(new ChatMessage
        {
            ChatId = "c1",
            Role = "assistant",
            Content = "novidade!",
            Position = 0,
            Timestamp = 200,
        });
        await db.SaveChangesAsync();
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync($"loop:{loop.Id}:lasthash",
            AutomationService.StableHash("outra"), default);
        await config.SetAsync($"loop:{loop.Id}:streak", 4, default);

        await AutomationScheduler.PauseIfNoChangeAsync(
            db, config, new LoopService(db), loop, default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((await db.Automations.SingleAsync()).Enabled, Is.True);
            Assert.That(await config.GetAsync($"loop:{loop.Id}:streak", 0, default), Is.Zero);
        }
    }

    [Test]
    public async Task SystemNote_EncadeiaNoLeafAnterior()
    {
        // Regressão do bug do E2E visual: notas de sistema do loop sem
        // ParentId quebravam o caminho ativo do chat.
        using var db = NewDb();
        var chat = await db.Chats.FirstAsync();
        db.ChatMessages.Add(new ChatMessage
        {
            ChatId = "c1", Role = "user", Content = "original",
            Position = 0, Timestamp = 1,
        });
        await db.SaveChangesAsync();
        var first = db.ChatMessages.Local.Single();
        chat.LeafMessageId = first.Id;
        await db.SaveChangesAsync();

        var service = new LoopService(db);
        await service.PersistSystemMessageAsync(chat, "nota do loop", default);

        var note = await db.ChatMessages.SingleAsync(m => m.Role == "system");
        Assert.That(note.ParentId, Is.EqualTo(first.Id));
    }

    // ---- retomada (RF-005) ----

    [Test]
    public async Task ResumeLoop_ReenablesAndReschedules()
    {
        using var db = NewDb();
        var loop = await SeedFixedLoopAsync(db);
        loop.Enabled = false;
        loop.NextRunAt = null;
        loop.ConsecutiveFailures = 3;
        await db.SaveChangesAsync();

        await LoopService.ResumeLoopAsync(db, loop, default);

        var updated = await db.Automations.SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(updated.Enabled, Is.True);
            Assert.That(updated.ConsecutiveFailures, Is.Zero);
            Assert.That(updated.NextRunAt, Is.Not.Null);
        }
    }

    [Test]
    public async Task Handle_ResumeCommand_Roundtrip()
    {
        using var db = NewDb();
        var user = await db.Users.FirstAsync();
        var chat = await db.Chats.FirstAsync();
        var service = new LoopService(db);
        await service.HandleAsync(user, chat, "5m check ci", "fake:1", default);
        var loop = await db.Automations.SingleAsync();
        loop.Enabled = false;
        await db.SaveChangesAsync();

        var outcome = await service.HandleAsync(
            user, chat, $"resume {loop.Id[..8]}", "fake:1", default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Kind, Is.EqualTo("resumed"));
            Assert.That((await db.Automations.SingleAsync()).Enabled, Is.True);
        }
    }

    // ---- list counters (RF-006) ----

    [Test]
    public async Task List_ShowsIterationsStreakAndTokens()
    {
        using var db = NewDb();
        var user = await db.Users.FirstAsync();
        var chat = await db.Chats.FirstAsync();
        var config = new ConfigService(db, TestCache.Create());
        var service = new LoopService(db, config);
        await service.HandleAsync(user, chat, "5m check ci", "fake:1", default);
        var loop = await db.Automations.SingleAsync();
        await config.SetAsync($"loop:{loop.Id}:streak", 2, default);
        db.ChatMessages.Add(new ChatMessage
        {
            ChatId = "c1",
            Role = "assistant",
            Content = new string('a', 400),
            Position = 1,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        });
        await db.SaveChangesAsync();

        var list = await service.HandleAsync(user, chat, "list", "fake:1", default);

        var info = list.Loops!.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(info.NoChangeStreak, Is.EqualTo(2));
            Assert.That(info.EstimatedTokens, Is.GreaterThanOrEqualTo(100));
            Assert.That(list.Detail, Does.Contain("sem novidade"));
        }
    }
}
