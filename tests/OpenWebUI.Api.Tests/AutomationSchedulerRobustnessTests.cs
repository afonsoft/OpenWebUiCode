using System.Net;
using System.Reflection;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Testes da SPEC-20261115-scheduler-robustness: retry com backoff,
/// circuit breaker (ConsecutiveFailures → Enabled=false), jitter do
/// NextRunAt, threshold de "missed" e validação do MisfirePolicy.
/// Fixture espelha <see cref="AutomationCallersTests"/> (sqlite temp).
/// </summary>
[TestFixture]
public class AutomationSchedulerRobustnessTests
{
    private string _dbPath = null!;

    [SetUp]
    public void SetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-sched-{Guid.NewGuid():N}.db");
        using var db = NewDb();
        db.Database.EnsureCreated();
        db.Users.Add(new User { Id = "u1", Name = "U1", Email = "u1@c.local", Role = "user" });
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

    private static Automation NewAutomation(
        string actionKind = "webhook", string? actionJson = null) =>
        new()
        {
            UserId = "u1",
            Name = "auto-teste",
            Prompt = "diga olá",
            ModelId = "fake:1",
            ScheduleKind = "interval",
            IntervalMinutes = 5,
            ActionKind = actionKind,
            ActionJson = actionJson,
        };

    private static async Task<Automation> PersistAsync(AppDbContext db, Automation automation)
    {
        db.Automations.Add(automation);
        await db.SaveChangesAsync();
        return automation;
    }

    private static AutomationService NewService(
        AppDbContext db, IHttpClientFactory? httpFactory = null,
        IConfiguration? config = null) =>
        new(db,
            new ProviderService(new FailFactory(), new ConfigService(db, TestCache.Create()),
                NullLogger<ProviderService>.Instance, TestCache.Create(),
                new ConfigurationBuilder().Build()),
            new NotificationService(new FailFactory(), db, NullLogger<NotificationService>.Instance),
            httpFactory: httpFactory, config: config)
        {
            // Backoff real (1s→4s) não roda em teste.
            RetryDelayAsync = (_, _) => Task.CompletedTask,
        };

    // ---------- RF-003: retry transitório ----------

    [Test]
    public async Task Retry_TransientFailure_SucceedsOnThirdAttempt()
    {
        var handler = new SequenceHandler(
            HttpStatusCode.InternalServerError,
            HttpStatusCode.BadGateway,
            HttpStatusCode.OK);
        await using var db = NewDb();
        var service = NewService(db, new StubFactory(handler));

        var run = await service.RunNowAsync(
            await PersistAsync(db, NewAutomation("webhook",
                "{\"url\":\"https://api.exemplo.com/hook\"}")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(run.Status, Is.EqualTo("ok"), run.Error);
            Assert.That(handler.Calls, Is.EqualTo(3));
        }
    }

    [Test]
    public async Task Retry_AllTransient_ExhaustsAttemptsAndFails()
    {
        var handler = new SequenceHandler(HttpStatusCode.ServiceUnavailable);
        await using var db = NewDb();
        var service = NewService(db, new StubFactory(handler));

        var run = await service.RunNowAsync(
            await PersistAsync(db, NewAutomation("webhook",
                "{\"url\":\"https://api.exemplo.com/hook\"}")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(run.Status, Is.EqualTo("failed"));
            Assert.That(run.Error, Does.Contain("503"));
            Assert.That(handler.Calls, Is.EqualTo(AutomationService.MaxTransientAttempts));
        }
    }

    [Test]
    public async Task Retry_NonTransient400_DoesNotRetry()
    {
        var handler = new SequenceHandler(HttpStatusCode.BadRequest);
        await using var db = NewDb();
        var service = NewService(db, new StubFactory(handler));

        var run = await service.RunNowAsync(
            await PersistAsync(db, NewAutomation("webhook",
                "{\"url\":\"https://api.exemplo.com/hook\"}")));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(run.Status, Is.EqualTo("failed"));
            Assert.That(handler.Calls, Is.EqualTo(1));
        }
    }

    // ---------- RF-003: circuit breaker ----------

    [Test]
    public async Task CircuitBreaker_ThresholdReached_DisablesAutomation()
    {
        var handler = new SequenceHandler(HttpStatusCode.InternalServerError);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Automation:CircuitBreakerThreshold"] = "3",
            }).Build();
        await using var db = NewDb();
        var service = NewService(db, new StubFactory(handler), config);
        var automation = await PersistAsync(db, NewAutomation("webhook",
            "{\"url\":\"https://api.exemplo.com/hook\"}"));

        for (var i = 0; i < 3; i++)
        {
            await service.RunNowAsync(automation);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(automation.ConsecutiveFailures, Is.EqualTo(3));
            Assert.That(automation.Enabled, Is.False);
            Assert.That(automation.NextRunAt, Is.Null);
        }
    }

    [Test]
    public async Task CircuitBreaker_Success_ResetsCounter()
    {
        // 1ª run: 3 tentativas 500 → failed, contador=1.
        // 2ª run: 200 → ok, contador volta a 0.
        var handler = new SequenceHandler(HttpStatusCode.InternalServerError);
        await using var db = NewDb();
        var service = NewService(db, new StubFactory(handler));
        var automation = await PersistAsync(db, NewAutomation("webhook",
            "{\"url\":\"https://api.exemplo.com/hook\"}"));

        await service.RunNowAsync(automation);
        Assert.That(automation.ConsecutiveFailures, Is.EqualTo(1));

        handler.Enqueue(HttpStatusCode.OK);
        await service.RunNowAsync(automation);
        Assert.That(automation.ConsecutiveFailures, Is.Zero);
    }

    [Test]
    public async Task CircuitBreaker_SessionLoopDesabilitaCom3Falhas_MesmoComThresholdGlobalMaior()
    {
        // RF-004: loops de sessão pausam em 3 falhas consecutivas mesmo
        // quando o threshold global é maior.
        var handler = new SequenceHandler(HttpStatusCode.InternalServerError);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Automation:CircuitBreakerThreshold"] = "8",
            }).Build();
        await using var db = NewDb();
        var service = NewService(db, new StubFactory(handler), config);
        var automation = await PersistAsync(db, NewAutomation("webhook",
            "{\"url\":\"https://api.exemplo.com/hook\"}"));
        automation.IsSessionLoop = true;
        await db.SaveChangesAsync();

        for (var i = 0; i < 3; i++)
        {
            await service.RunNowAsync(automation);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(automation.ConsecutiveFailures, Is.EqualTo(3));
            Assert.That(automation.Enabled, Is.False);
        }
    }

    // ---------- RF-005: jitter ----------

    [Test]
    public void Jitter_StaysWithinPlusMinus5Pct()
    {
        var now = DateTimeOffset.UtcNow;
        var baseNext = now.ToUnixTimeSeconds() + 3600;
        for (var i = 0; i < 200; i++)
        {
            var jittered = AutomationService.ApplyJitter(baseNext, now, "interval");
            Assert.That(jittered, Is.Not.Null);
            var delta = jittered!.Value - baseNext;
            Assert.That(Math.Abs(delta), Is.LessThanOrEqualTo(3600 * 0.05 + 2),
                $"jitter fora do range: {delta}");
        }
    }

    [Test]
    public void Jitter_OnceAndNull_AreUntouched()
    {
        var now = DateTimeOffset.UtcNow;
        var baseNext = now.ToUnixTimeSeconds() + 3600;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(AutomationService.ApplyJitter(baseNext, now, "once"),
                Is.EqualTo(baseNext));
            Assert.That(AutomationService.ApplyJitter(null, now, "interval"),
                Is.Null);
        }
    }

    // ---------- RF-002: threshold de missed ----------

    [Test]
    public void MissedThreshold_IntervalVsDaily()
    {
        var interval = NewAutomation();
        interval.IntervalMinutes = 5;
        var daily = NewAutomation();
        daily.ScheduleKind = "daily";

        using (Assert.EnterMultipleScope())
        {
            Assert.That(AutomationScheduler.MissedThresholdSeconds(interval),
                Is.EqualTo(600));
            Assert.That(AutomationScheduler.MissedThresholdSeconds(daily),
                Is.EqualTo(86400));
        }
    }

    // ---------- execução agendada de loops ----------

    private static (AutomationScheduler Scheduler, ServiceProvider Provider) NewScheduler(
        AppDbContext db, AutomationService service)
    {
        var provider = new ServiceCollection()
            .AddSingleton(db)
            .AddSingleton(service)
            .AddSingleton(new LoopService(db))
            .BuildServiceProvider();
        var scheduler = new AutomationScheduler(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(),
            NullLogger<AutomationScheduler>.Instance);
        return (scheduler, provider);
    }

    private static async Task InvokeRunOneAsync(AutomationScheduler scheduler, string automationId)
    {
        var method = typeof(AutomationScheduler).GetMethod(
            "RunOneAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)method.Invoke(scheduler, [automationId, CancellationToken.None])!;
    }

    private static async Task InvokeTickAsync(AutomationScheduler scheduler)
    {
        var method = typeof(AutomationScheduler).GetMethod(
            "ExecuteTickAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)method.Invoke(scheduler, [CancellationToken.None])!;
    }

    [Test]
    public async Task Tick_ExecutaSomenteAutomationsVencidasEHabilitadas()
    {
        await using var db = NewDb();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var due = NewAutomation("run");
        due.NextRunAt = now - 5;
        var future = NewAutomation("run");
        future.NextRunAt = now + 3600;
        var disabled = NewAutomation("run");
        disabled.Enabled = false;
        disabled.NextRunAt = now - 5;
        await PersistAsync(db, due);
        await PersistAsync(db, future);
        await PersistAsync(db, disabled);
        var service = NewService(db);
        var (scheduler, provider) = NewScheduler(db, service);
        await using (provider)
        {
            await InvokeTickAsync(scheduler);
        }

        var ranIds = await db.AutomationRuns
            .Select(r => r.AutomationId)
            .Distinct()
            .ToListAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ranIds, Is.EqualTo(new[] { due.Id }));
            Assert.That(due.NextRunAt, Is.GreaterThan(now));
            Assert.That(future.NextRunAt, Is.EqualTo(now + 3600));
            Assert.That(disabled.NextRunAt, Is.EqualTo(now - 5));
        }
    }

    [Test]
    public async Task RunOne_SessionLoopExpirado_DesabilitaEPersisteNota()
    {
        await using var db = NewDb();
        db.Chats.Add(new Chat
        {
            Id = "c1", UserId = "u1", Title = "chat",
            ModelsJson = "[\"fake:1\"]", CreatedAt = 1, UpdatedAt = 1,
        });
        await db.SaveChangesAsync();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var automation = NewAutomation("run");
        automation.IsSessionLoop = true;
        automation.ChatId = "c1";
        automation.CreatedAt = now - (long)LoopService.IdleExpiry.TotalSeconds - 60;
        automation.NextRunAt = now - 30;
        await PersistAsync(db, automation);
        var service = NewService(db);
        var (scheduler, provider) = NewScheduler(db, service);
        using (provider)
        {
            await InvokeRunOneAsync(scheduler, automation.Id);
        }

        var runCount = await db.AutomationRuns.CountAsync();
        var note = await db.ChatMessages.SingleAsync(m => m.Role == "system");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(automation.Enabled, Is.False);
            Assert.That(automation.NextRunAt, Is.Null);
            Assert.That(runCount, Is.Zero);
            Assert.That(note.Content, Does.Contain("expirado por inatividade"));
        }
    }

    [Test]
    public async Task RunOne_FalhaDaAutomation_AindaRegistraRunEReagenda()
    {
        await using var db = NewDb();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var automation = NewAutomation("run");
        automation.CreatedAt = now;
        automation.NextRunAt = now - AutomationScheduler.MissedThresholdSeconds(automation) - 5;
        await PersistAsync(db, automation);
        var service = NewService(db);
        var (scheduler, provider) = NewScheduler(db, service);
        using (provider)
        {
            await InvokeRunOneAsync(scheduler, automation.Id);
        }

        var run = await db.AutomationRuns.SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(run.Status, Is.EqualTo("failed"));
            Assert.That(run.Missed, Is.True);
            Assert.That(automation.NextRunAt, Is.GreaterThan(now));
            Assert.That(automation.Enabled, Is.True);
        }
    }

    // ---------- fakes ----------

    /// <summary>Responde na sequência configurada; repete a última resposta.</summary>
    private sealed class SequenceHandler(params HttpStatusCode[] statuses)
        : HttpMessageHandler
    {
        private readonly Queue<HttpStatusCode> _queue = new(statuses);
        private HttpStatusCode _last = statuses[^1];

        public int Calls { get; private set; }

        public void Enqueue(HttpStatusCode status) => _queue.Enqueue(status);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            _last = _queue.Count > 0 ? _queue.Dequeue() : _last;
            return Task.FromResult(new HttpResponseMessage(_last)
            {
                Content = new StringContent("seq", Encoding.UTF8, "text/plain"),
            });
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler);
    }

    private sealed class FailFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new FailHandler());
    }

    private sealed class FailHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            });
    }
    [Test]
    public async Task Tick_AutomationEmVoo_PulaSemExecutar()
    {
        await using var db = NewDb();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var automation = NewAutomation("run");
        automation.NextRunAt = now - 5;
        await PersistAsync(db, automation);
        var service = NewService(db);
        var (scheduler, provider) = NewScheduler(db, service);
        var inFlight = (System.Collections.Concurrent.ConcurrentDictionary<string, byte>)
            typeof(AutomationScheduler)
                .GetField("_inFlight", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(scheduler)!;
        inFlight.TryAdd(automation.Id, 0);

        await using (provider)
        {
            await InvokeTickAsync(scheduler);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await db.AutomationRuns.CountAsync(), Is.Zero);
            Assert.That(automation.NextRunAt, Is.EqualTo(now - 5));
        }
    }


}
