using Microsoft.EntityFrameworkCore;
using OpenWebUI.Api.Completions.Contributors;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;
using OpenWebUI.Infrastructure.SystemPrompt;

namespace OpenWebUI.Api.Tests;

/// <summary>Testes dos fatiadores de contexto por repositório da
/// SPEC-20261212-repo-wiki.</summary>
[TestFixture]
public class RepoWikiContextTests
{
    private string _dbPath = null!;
    private AppDbContext _db = null!;
    private ConfigService _config = null!;

    [SetUp]
    public void SetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"owui-repowiki-{Guid.NewGuid():N}.db");
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);
        _db.Database.EnsureCreated();
        _config = new ConfigService(_db, TestCache.Create());
    }

    [TearDown]
    public void TearDown()
    {
        _db.Dispose();
        TestInfra.DeleteDb(_dbPath);
    }

    [Test]
    public async Task KnowledgeNotes_RepoScopeado_SoEntraNoRepoCorrespondente()
    {
        // SPEC-20261212-repo-wiki RF-011: RepoSlug null mantém comportamento;
        // nota de repo só aparece quando o binding efetivo é aquele repo.
        _db.KnowledgeNotes.AddRange(
            new KnowledgeNote
            {
                Title = "global", Trigger = "test", Content = "GLOBAL",
                UserId = "u1", CreatedAt = 1, UpdatedAt = 1,
            },
            new KnowledgeNote
            {
                Title = "repo a", Trigger = "test", Content = "REPO-A",
                UserId = "u1", RepoSlug = "owner/a", CreatedAt = 2, UpdatedAt = 2,
            },
            new KnowledgeNote
            {
                Title = "repo b", Trigger = "test", Content = "REPO-B",
                UserId = "u1", RepoSlug = "owner/b", CreatedAt = 3, UpdatedAt = 3,
            });
        await _db.SaveChangesAsync();
        var overlay = new UserConfigOverlayService(_db, _config);
        var contributor = new KnowledgeNotesContributor(_db, overlay);
        var ctx = new PromptContext
        {
            Request = new ChatCompletionRequest("m", [new ChatCompletionMessage("user", "test")]),
            User = new User { Id = "u1", Name = "U", Email = "u@x" },
            Ct = default,
            LastUserText = "test",
            Model = "m",
            BindingFactory = _ => Task.FromResult<WorkspaceRepoBinding?>(
                new WorkspaceRepoBinding("owner/a", "main", "dir")),
        };

        var sections = await contributor.ContributeAsync(ctx);
        var joined = string.Join('\n', sections);

        Assert.Multiple(() =>
        {
            Assert.That(joined, Does.Contain("GLOBAL"));
            Assert.That(joined, Does.Contain("REPO-A"));
            Assert.That(joined, Does.Not.Contain("REPO-B"));
        });
    }
}
