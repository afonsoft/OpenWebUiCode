using Microsoft.EntityFrameworkCore;
using OpenWebUI.Application.Interfaces;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Cobertura do comando <c>/loop</c> (SPEC-20261213-loop-command):
/// parsing de intervalos (bare, cláusula every, arredondamento de
/// segundos), criação/list/cancel de loops de sessão, expiração por
/// inatividade/teto absoluto e overlap guard.
/// </summary>
[TestFixture]
public class LoopCommandTests
{
    private string _dbPath = null!;

    [SetUp]
    public void SetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"owui-loop-{Guid.NewGuid():N}.db");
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

    // ---- parsing (RF-001) ----

    [TestCase("5m", 5)]
    [TestCase("30s", 1)] // segundos arredondam para cima (granularidade de 1 min)
    [TestCase("90s", 2)]
    [TestCase("2h", 120)]
    [TestCase("1d", 1440)]
    public void ParseIntervalToken_ValidUnits(string token, int expected) =>
        Assert.That(LoopService.ParseIntervalToken(token), Is.EqualTo(expected));

    [TestCase("0m")]
    [TestCase("abc")]
    [TestCase("5")]
    [TestCase("m")]
    public void ParseIntervalToken_Invalid(string token) =>
        Assert.That(LoopService.ParseIntervalToken(token), Is.Null);

    [Test]
    public void ParseIntervalAndPrompt_LeadingBareToken()
    {
        var parsed = LoopService.ParseIntervalAndPrompt("5m check the deploy");
        Assert.That(parsed, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed!.Value.Minutes, Is.EqualTo(5));
            Assert.That(parsed.Value.Prompt, Is.EqualTo("check the deploy"));
        }
    }

    [Test]
    public void ParseIntervalAndPrompt_TrailingEveryClause()
    {
        var parsed = LoopService.ParseIntervalAndPrompt("check the deploy every 2 hours");
        Assert.That(parsed, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed!.Value.Minutes, Is.EqualTo(120));
            Assert.That(parsed.Value.Prompt, Is.EqualTo("check the deploy"));
        }
    }

    [Test]
    public void ParseIntervalAndPrompt_TrailingEveryMinutes()
    {
        var parsed = LoopService.ParseIntervalAndPrompt("ping the api every 15 minutes");
        Assert.That(parsed, Is.Not.Null);
        Assert.That(parsed!.Value.Minutes, Is.EqualTo(15));
    }

    [Test]
    public void ParseIntervalAndPrompt_NoInterval_ReturnsNull() =>
        Assert.That(LoopService.ParseIntervalAndPrompt("check the deploy"), Is.Null);

    // ---- create/list/cancel (RF-001..RF-006) ----

    private async Task<(User User, Chat Chat)> LoadAsync(AppDbContext db) =>
        (await db.Users.FirstAsync(u => u.Id == "u1"),
         await db.Chats.FirstAsync(c => c.Id == "c1"));

    [Test]
    public async Task Handle_CreateLoop_PersistsSessionAutomation()
    {
        using var db = NewDb();
        var (user, chat) = await LoadAsync(db);
        var service = new LoopService(db);

        var outcome = await service.HandleAsync(user, chat, "5m check the deploy", "fake:1", default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Kind, Is.EqualTo("created"));
            Assert.That(outcome.IntervalMinutes, Is.EqualTo(5));
        }

        var loop = await db.Automations.SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(loop.IsSessionLoop, Is.True);
            Assert.That(loop.ActionKind, Is.EqualTo("run"));
            Assert.That(loop.ChatId, Is.EqualTo("c1"));
            Assert.That(loop.ScheduleKind, Is.EqualTo("interval"));
            Assert.That(loop.Enabled, Is.True);
            Assert.That(loop.NextRunAt, Is.Not.Null);
        }
        // RF-008: confirmação persistida como mensagem de sistema no chat.
        var sys = await db.ChatMessages.SingleAsync(m => m.ChatId == "c1");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sys.Role, Is.EqualTo("system"));
            Assert.That(sys.Content, Does.Contain("Loop"));
        }
    }

    [Test]
    public async Task Handle_BareLoop_CreatesMaintenanceLoop()
    {
        using var db = NewDb();
        var (user, chat) = await LoadAsync(db);
        var service = new LoopService(db);

        var outcome = await service.HandleAsync(user, chat, "", "fake:1", default);

        Assert.That(outcome.Kind, Is.EqualTo("maintenance"));
        var loop = await db.Automations.SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(loop.IntervalMinutes, Is.EqualTo(LoopService.MaintenanceIntervalMinutes));
            Assert.That(loop.Prompt, Is.EqualTo(LoopService.MaintenancePrompt));
        }
    }

    [Test]
    public async Task Handle_NoInterval_CreatesDynamicLoop()
    {
        // SPEC-20261213-loop-dynamic-pacing RF-001: sem intervalo o loop é
        // dinâmico — o agente escolhe o delay a cada iteração (substitui o
        // erro de formato da fase 1).
        using var db = NewDb();
        var (user, chat) = await LoadAsync(db);
        var service = new LoopService(db);

        var outcome = await service.HandleAsync(user, chat, "check the deploy", "fake:1", default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Kind, Is.EqualTo("created-dynamic"));
            Assert.That(await db.Automations.CountAsync(), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Handle_ListAndCancel_Roundtrip()
    {
        using var db = NewDb();
        var (user, chat) = await LoadAsync(db);
        var service = new LoopService(db);

        await service.HandleAsync(user, chat, "5m first loop", "fake:1", CancellationToken.None);
        var list = await service.HandleAsync(user, chat, "list", "fake:1", default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(list.Kind, Is.EqualTo("listed"));
            Assert.That(list.Loops, Has.Count.EqualTo(1));
        }

        var shortId = list.Loops![0].ShortId;
        Assert.That(shortId, Has.Length.EqualTo(8));

        var cancel = await service.HandleAsync(user, chat, $"cancel {shortId}", "fake:1", default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cancel.Kind, Is.EqualTo("cancelled"));
            Assert.That(await db.Automations.CountAsync(), Is.Zero);
        }
    }

    [Test]
    public async Task Handle_CancelUnknown_ReturnsError()
    {
        using var db = NewDb();
        var (user, chat) = await LoadAsync(db);
        var service = new LoopService(db);

        var outcome = await service.HandleAsync(user, chat, "cancel deadbeef", "fake:1", CancellationToken.None);
        Assert.That(outcome.Kind, Is.EqualTo("error"));
    }

    [Test]
    public async Task Handle_CancelResumeSemIdOuDesconhecido_RetornaErro()
    {
        using var db = NewDb();
        var (user, chat) = await LoadAsync(db);
        var service = new LoopService(db);

        var cancelEmpty = await service.HandleAsync(user, chat, "cancel", "fake:1", CancellationToken.None);
        var cancelUnknown = await service.HandleAsync(user, chat, "cancel deadbeef", "fake:1", CancellationToken.None);
        var resumeEmpty = await service.HandleAsync(user, chat, "resume", "fake:1", CancellationToken.None);
        var resumeUnknown = await service.HandleAsync(user, chat, "resume deadbeef", "fake:1", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cancelEmpty.Kind, Is.EqualTo("error"));
            Assert.That(cancelEmpty.Detail, Does.Contain("/loop cancel <id>"));
            Assert.That(cancelUnknown.Kind, Is.EqualTo("error"));
            Assert.That(resumeEmpty.Kind, Is.EqualTo("error"));
            Assert.That(resumeEmpty.Detail, Does.Contain("/loop resume <id>"));
            Assert.That(resumeUnknown.Kind, Is.EqualTo("error"));
        }
    }

    [Test]
    public async Task Loops_AreIsolatedPerChat()
    {
        using var db = NewDb();
        db.Chats.Add(new Chat
        {
            Id = "c2", UserId = "u1", Title = "outro",
            ModelsJson = "[\"fake:1\"]", CreatedAt = 1, UpdatedAt = 1,
        });
        await db.SaveChangesAsync();
        var (user, chat) = await LoadAsync(db);
        var service = new LoopService(db);

        await service.HandleAsync(user, chat, "5m first loop", "fake:1", CancellationToken.None);
        var other = await db.Chats.FirstAsync(c => c.Id == "c2");
        var list = await service.HandleAsync(user, other, "list", "fake:1", CancellationToken.None);
        Assert.That(list.Loops, Is.Empty);
    }

    // ---- expiração (RF-007) ----

    [Test]
    public void IsExpired_AbsoluteThreshold()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var automation = new Automation
        {
            CreatedAt = now - (long)LoopService.AbsoluteExpiry.TotalSeconds - 10,
        };
        Assert.That(LoopService.IsExpired(automation, now, now), Is.True);
    }

    [Test]
    public void IsExpired_IdleThreshold()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var automation = new Automation { CreatedAt = now - 2 * 86400 };
        var lastUser = now - (long)LoopService.IdleExpiry.TotalSeconds - 10;
        Assert.That(LoopService.IsExpired(automation, now, lastUser), Is.True);
    }

    [Test]
    public void IsExpired_ActiveUser_NotExpired()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var automation = new Automation { CreatedAt = now - 3600 };
        Assert.That(LoopService.IsExpired(automation, now, now - 60), Is.False);
    }

    // ---- overlap guard + prefixo oculto (RF-009/RF-010) ----

    private static AutomationService NewAutomationService(
        AppDbContext db, IChatRunDispatcher? dispatcher = null) =>
        new(db,
            new ProviderService(new FailFactory(), new ConfigService(db, TestCache.Create()),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ProviderService>.Instance,
                TestCache.Create(), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()),
            new NotificationService(new FailFactory(), db,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<NotificationService>.Instance),
            dispatcher: dispatcher);

    private async Task<Automation> SeedLoopAsync(AppDbContext db)
    {
        var loop = new Automation
        {
            UserId = "u1", Name = "loop teste", Prompt = "check the deploy",
            ModelId = "fake:1", ScheduleKind = "interval", IntervalMinutes = 5,
            ActionKind = "run", ChatId = "c1", IsSessionLoop = true,
        };
        db.Automations.Add(loop);
        await db.SaveChangesAsync();
        return loop;
    }

    [Test]
    public async Task RunNow_ActiveRunInChat_SkipsIteration()
    {
        using var db = NewDb();
        var loop = await SeedLoopAsync(db);
        // Run ainda ativa no chat (iteração anterior ou interação do usuário).
        db.ChatRuns.Add(new ChatRun
        {
            ChatId = "c1",
            UserId = "u1",
            Model = "fake:1",
            RequestJson = "{}",
            Status = ChatRunStatus.Running,
        });
        await db.SaveChangesAsync();
        var dispatcher = new FakeDispatcher();

        var run = await NewAutomationService(db, dispatcher).RunNowAsync(loop);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(run.Status, Is.EqualTo("ok"));
            Assert.That(run.Output, Does.Contain("skipped"));
            Assert.That(dispatcher.Enqueued, Is.Empty);
        }
    }

    [Test]
    public async Task RunNow_LoopIteration_PersistsBarePromptButModelSeesPrefix()
    {
        using var db = NewDb();
        var loop = await SeedLoopAsync(db);
        var dispatcher = new FakeDispatcher();

        var run = await NewAutomationService(db, dispatcher).RunNowAsync(loop);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(run.Status, Is.EqualTo("ok"));
            Assert.That(dispatcher.Enqueued, Has.Count.EqualTo(1));
        }
        // RF-009: a bolha persistida mostra só o prompt...
        var userMsg = await db.ChatMessages.SingleAsync(
            m => m.ChatId == "c1" && m.Role == "user");
        Assert.That(userMsg.Content, Is.EqualTo("check the deploy"));
        // ...mas o request da run carrega o prefixo oculto de iteração.
        var chatRun = await db.ChatRuns.SingleAsync(r => r.ChatId == "c1");
        Assert.That(chatRun.RequestJson, Does.Contain("[loop "));
    }

    [Test]
    public async Task RunNow_NonLoopAutomation_NoPrefix()
    {
        await using var db = NewDb();
        var automation = new Automation
        {
            UserId = "u1", Name = "auto comum", Prompt = "faça algo",
            ModelId = "fake:1", ScheduleKind = "interval", IntervalMinutes = 5,
            ActionKind = "run", ChatId = "c1", IsSessionLoop = false,
        };
        db.Automations.Add(automation);
        await db.SaveChangesAsync();

        await NewAutomationService(db, new FakeDispatcher()).RunNowAsync(automation);

        var chatRun = await db.ChatRuns.SingleAsync(r => r.ChatId == "c1");
        Assert.That(chatRun.RequestJson, Does.Not.Contain("[loop "));
    }

    // ---- formatação ----

    [TestCase(5, "5m")]
    [TestCase(60, "1h")]
    [TestCase(120, "2h")]
    [TestCase(1440, "1d")]
    [TestCase(90, "90m")]
    public void FormatInterval_Compact(int minutes, string expected) =>
        Assert.That(LoopService.FormatInterval(minutes), Is.EqualTo(expected));

    private sealed class FakeDispatcher : IChatRunDispatcher
    {
        public List<string> Enqueued { get; } = [];

        public bool Enqueue(string runId)
        {
            Enqueued.Add(runId);
            return true;
        }
    }

    private sealed class FailFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(new FailHandler());
    }

    private sealed class FailHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
            });
    }
}
