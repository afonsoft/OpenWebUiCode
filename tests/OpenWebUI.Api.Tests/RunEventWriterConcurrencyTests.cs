using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Dois writers em scopes diferentes (executor + endpoint de aprovação) não
/// podem repetir/perder sequência ao gravar eventos da mesma run.
/// </summary>
[TestFixture, IsolateEnvironment]
public sealed class RunEventWriterConcurrencyTests
{
    private string _dbPath = null!;

    [SetUp]
    public async Task SetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-events-{Guid.NewGuid():N}.db");
        await using var db = CreateContext();
        await db.Database.EnsureCreatedAsync();
        db.Users.Add(new User
        {
            Id = "u1", Name = "User", Email = "u@local", PasswordHash = "x",
            Role = "user",
        });
        db.Chats.Add(new Chat
        {
            Id = "c1", UserId = "u1", Title = "Chat",
        });
        db.ChatRuns.Add(new ChatRun
        {
            Id = "run1", ChatId = "c1", UserId = "u1", Model = "fake",
            Status = ChatRunStatus.Running, RequestJson = "{}",
        });
        await db.SaveChangesAsync();
    }

    [TearDown]
    public void TearDown()
    {
        if (File.Exists(_dbPath))
        {
            TestInfra.DeleteDb(_dbPath);
        }
    }

    private AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}")
            .Options;
        return new AppDbContext(options);
    }

    [Test]
    public async Task AppendAsync_WritersEmScopesDistintos_NaoRepetemNemPerdemSeq()
    {
        var writers = Enumerable.Range(0, 2).Select(writerIndex => Task.Run(async () =>
        {
            await using var db = CreateContext();
            var events = new RunEventWriter(db, NullLogger<RunEventWriter>.Instance);
            for (var i = 0; i < 10; i++)
            {
                await events.AppendAsync("run1", "note",
                    new { writerIndex, i }, CancellationToken.None);
            }
        })).ToArray();

        await Task.WhenAll(writers);

        await using var verify = CreateContext();
        var seqs = await verify.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == "run1")
            .Select(e => e.Seq)
            .ToListAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(seqs, Has.Count.EqualTo(20));
            Assert.That(seqs, Is.Unique);
        }
    }

    [Test]
    public async Task AppendAsync_MesmoRunIdEmOutraBase_NaoHerdaSequencia()
    {
        await using (var db = CreateContext())
        {
            var events = new RunEventWriter(db, NullLogger<RunEventWriter>.Instance);
            await events.AppendAsync("run1", "note", new { }, CancellationToken.None);
        }

        var otherPath = Path.Join(Path.GetTempPath(), $"openwebui-events-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite($"Data Source={otherPath}")
                .Options;
            await using var other = new AppDbContext(options);
            await other.Database.EnsureCreatedAsync();
            other.Users.Add(new User
            {
                Id = "u1", Name = "User", Email = "u@local", PasswordHash = "x",
                Role = "user",
            });
            other.Chats.Add(new Chat { Id = "c1", UserId = "u1", Title = "Chat" });
            other.ChatRuns.Add(new ChatRun
            {
                Id = "run1", ChatId = "c1", UserId = "u1", Model = "fake",
                Status = ChatRunStatus.Running, RequestJson = "{}",
            });
            await other.SaveChangesAsync();
            var events = new RunEventWriter(other, NullLogger<RunEventWriter>.Instance);

            await events.AppendAsync("run1", "note", new { }, CancellationToken.None);

            Assert.That(other.ChatRunEvents.Single(e => e.RunId == "run1").Seq,
                Is.EqualTo(1));
        }
        finally
        {
            if (File.Exists(otherPath))
            {
                TestInfra.DeleteDb(otherPath);
            }
        }
    }
}
