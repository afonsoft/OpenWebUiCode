using Microsoft.EntityFrameworkCore;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>Testes de persistência, aprovação e retrieval da wiki por repo.</summary>
[TestFixture]
public class RepoWikiTests
{
    private string _dbPath = null!;
    private AppDbContext _db = null!;

    [SetUp]
    public void SetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"owui-wiki-{Guid.NewGuid():N}.db");
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);
        _db.Database.EnsureCreated();
    }

    [TearDown]
    public void TearDown()
    {
        _db.Dispose();
        TestInfra.DeleteDb(_dbPath);
    }

    private RepoWikiService Service() => new(_db);

    private static RepoWikiSuggestionRequest Request(string slug = "architecture") =>
        new(slug, "Architecture", "architecture", "Resumo",
            "Conteúdo da arquitetura", "validado", ["README.md"]);

    [Test]
    public async Task Suggest_CriaPendente_NormalizaRepoEDuplicataDa409Controlado()
    {
        var svc = Service();
        var first = await svc.CreateSuggestionAsync(
            "Owner/Repo", Request(), "u1", "agent", default);
        var duplicate = await svc.CreateSuggestionAsync(
            "owner/repo", Request(), "u1", "agent", default);

        Assert.Multiple(() =>
        {
            Assert.That(first.Error, Is.EqualTo(RepoWikiError.None));
            Assert.That(first.Suggestion, Is.Not.Null);
            Assert.That(first.Suggestion!.RepoSlug, Is.EqualTo("owner/repo"));
            Assert.That(first.Suggestion.Status, Is.EqualTo("pending"));
            Assert.That(duplicate.Error, Is.EqualTo(RepoWikiError.DuplicatePending));
        });
        Assert.That(await _db.RepoWikiSuggestions.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task Approve_CriaPaginaPublicadaEMarcaSugestao_NaMesmaTransacao()
    {
        var svc = Service();
        var created = await svc.CreateSuggestionAsync(
            "owner/repo", Request(), "u1", "agent", default);

        var approved = await svc.ApproveAsync(
            created.Suggestion!.Id, "admin1", default);

        Assert.Multiple(() =>
        {
            Assert.That(approved.Error, Is.EqualTo(RepoWikiError.None));
            Assert.That(approved.Page, Is.Not.Null);
            Assert.That(approved.Page!.RepoSlug, Is.EqualTo("owner/repo"));
            Assert.That(approved.Page.ApprovedByUserId, Is.EqualTo("admin1"));
            Assert.That(approved.Page.ContentHash, Has.Length.EqualTo(64));
        });
        var suggestion = await _db.RepoWikiSuggestions.SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(suggestion.Status, Is.EqualTo("approved"));
            Assert.That(suggestion.ReviewedByUserId, Is.EqualTo("admin1"));
            Assert.That(suggestion.PageId, Is.EqualTo(approved.Page!.Id));
        });
    }

    [Test]
    public async Task Search_LexicalRespeitaRepoLimiteDePaginasEBudget()
    {
        var svc = Service();
        for (var i = 0; i < 5; i++)
        {
            _db.RepoWikiPages.Add(new RepoWikiPage
            {
                RepoSlug = "owner/a", Slug = $"deploy-{i}", Title = $"Deploy {i}",
                Kind = "operations", Summary = "deploy production kubernetes",
                Content = new string('x', 900) + " deploy production",
                Source = "manual", CreatedAt = i, UpdatedAt = i,
                ContentHash = new string('a', 64),
            });
        }
        _db.RepoWikiPages.Add(new RepoWikiPage
        {
            RepoSlug = "owner/b", Slug = "deploy-b", Title = "Deploy B",
            Kind = "operations", Summary = "deploy production",
            Content = "deploy production", Source = "manual",
            CreatedAt = 10, UpdatedAt = 10, ContentHash = new string('b', 64),
        });
        await _db.SaveChangesAsync();

        var results = await svc.SearchAsync(
            "owner/a", "como fazer deploy em production", 3, 1800, default);

        Assert.Multiple(() =>
        {
            Assert.That(results, Has.Count.LessThanOrEqualTo(3));
            Assert.That(results.Select(r => r.RepoSlug).Distinct().Single(),
                Is.EqualTo("owner/a"));
            Assert.That(results.Sum(r => r.Snippet.Length), Is.LessThanOrEqualTo(1800));
            Assert.That(results.Select(r => r.Slug), Does.Not.Contain("deploy-b"));
        });
    }
}
