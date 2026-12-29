using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Tools;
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

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Error, Is.EqualTo(RepoWikiError.None));
            Assert.That(first.Suggestion, Is.Not.Null);
            Assert.That(first.Suggestion!.RepoSlug, Is.EqualTo("owner/repo"));
            Assert.That(first.Suggestion.Status, Is.EqualTo("pending"));
            Assert.That(duplicate.Error, Is.EqualTo(RepoWikiError.DuplicatePending));
        }
        Assert.That(await _db.RepoWikiSuggestions.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task Suggest_InputInvalidoOuAcimaDoCap_EhRejeitadoSemPersistir()
    {
        // SPEC-20261212-repo-wiki RF-005/edge cases: conteúdo acima do cap
        // recebe validação explícita em vez de truncamento silencioso.
        var svc = Service();
        var invalid = await svc.CreateSuggestionAsync(
            "owner/repo", Request("Slug_Invalido"), "u1", "agent", default);
        var huge = await svc.CreateSuggestionAsync(
            "owner/repo",
            Request() with { Content = new string('x', RepoWikiService.MaxContentChars + 1) },
            "u1", "agent", default);
        var badKind = await svc.CreateSuggestionAsync(
            "owner/repo", Request() with { Kind = "invalid" }, "u1", "agent", default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(invalid.Error, Is.EqualTo(RepoWikiError.InvalidInput));
            Assert.That(huge.Error, Is.EqualTo(RepoWikiError.InvalidInput));
            Assert.That(badKind.Error, Is.EqualTo(RepoWikiError.InvalidInput));
        }
        Assert.That(await _db.RepoWikiSuggestions.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task Approve_CriaPaginaPublicadaEMarcaSugestao_NaMesmaTransacao()
    {
        var svc = Service();
        var created = await svc.CreateSuggestionAsync(
            "owner/repo", Request(), "u1", "agent", default);

        var approved = await svc.ApproveAsync(
            created.Suggestion!.Id, "admin1", default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(approved.Error, Is.EqualTo(RepoWikiError.None));
            Assert.That(approved.Page, Is.Not.Null);
            Assert.That(approved.Page!.RepoSlug, Is.EqualTo("owner/repo"));
            Assert.That(approved.Page.ApprovedByUserId, Is.EqualTo("admin1"));
            Assert.That(approved.Page.ContentHash, Has.Length.EqualTo(64));
        }
        var suggestion = await _db.RepoWikiSuggestions.SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(suggestion.Status, Is.EqualTo("approved"));
            Assert.That(suggestion.ReviewedByUserId, Is.EqualTo("admin1"));
            Assert.That(suggestion.PageId, Is.EqualTo(approved.Page!.Id));
        }
    }

    [Test]
    public async Task Reject_NaoCriaPagina_EMarcaAuditoria()
    {
        // SPEC-20261212-repo-wiki RF-005/AC-02: rejeição admin deixa a wiki
        // inalterada e registra revisor/nota/timestamp na sugestão.
        var svc = Service();
        var created = await svc.CreateSuggestionAsync(
            "owner/repo", Request(), "u1", "agent", default);

        var rejected = await svc.RejectAsync(
            created.Suggestion!.Id, "admin1", "fora de escopo", default);

        Assert.That(rejected, Is.EqualTo(RepoWikiError.None));
        var suggestion = await _db.RepoWikiSuggestions.SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(suggestion.Status, Is.EqualTo("rejected"));
            Assert.That(suggestion.ReviewedByUserId, Is.EqualTo("admin1"));
            Assert.That(suggestion.ReviewNote, Is.EqualTo("fora de escopo"));
            Assert.That(suggestion.ReviewedAt, Is.Not.Null);
        }
        Assert.That(await _db.RepoWikiPages.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task Approve_UpdateDePagina_PreservaPublishedAtOriginal()
    {
        // RF-004/RF-005: UpdatedAt acompanha a nova versão, PublishedAt fica
        // na primeira publicação aprovada.
        var svc = Service();
        _db.RepoWikiPages.Add(new RepoWikiPage
        {
            RepoSlug = "owner/repo", Slug = "architecture", Title = "old",
            Kind = "architecture", Summary = "old", Content = "old",
            Source = "manual", ContentHash = new string('a', 64),
            CreatedAt = 10, PublishedAt = 10, UpdatedAt = 10,
        });
        await _db.SaveChangesAsync();
        var created = await svc.CreateSuggestionAsync(
            "owner/repo", Request() with { Content = "novo conteúdo" },
            "u1", "agent", default);

        var approved = await svc.ApproveAsync(
            created.Suggestion!.Id, "admin1", default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(approved.Error, Is.EqualTo(RepoWikiError.None));
            Assert.That(approved.Page!.PublishedAt, Is.EqualTo(10));
            Assert.That(approved.Page.UpdatedAt, Is.GreaterThan(10));
        }
    }

    [Test]
    public async Task RepoWikiTool_SearchReadSuggestERefresh_NoRepoBound()
    {
        var config = new ConfigService(_db, TestCache.Create());
        var repos = new WorkspaceRepoService(config, new StubEnvLocal(
            Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        await config.SetAsync("chat:c1:workspace.repo",
            new WorkspaceRepoBinding("owner/a", "main", "dir", IsRepoVerified: true));
        _db.RepoWikiPages.Add(new RepoWikiPage
        {
            RepoSlug = "owner/a",
            Slug = "deploy",
            Title = "Deploy",
            Kind = "operations",
            Summary = "deploy production",
            Content = "conteúdo deploy",
            Source = "manual",
            ContentHash = new string('e', 64),
            CreatedAt = 1,
            UpdatedAt = 1,
        });
        _db.RepoWikiPages.Add(new RepoWikiPage
        {
            RepoSlug = "owner/b",
            Slug = "deploy",
            Title = "Deploy B",
            Kind = "operations",
            Summary = "deploy production",
            Content = "não pode sair",
            Source = "manual",
            ContentHash = new string('f', 64),
            CreatedAt = 1,
            UpdatedAt = 1,
        });
        await _db.SaveChangesAsync();
        var tool = new RepoWikiBuiltinTool(new RepoWikiService(_db), repos);
        var ctx = new BuiltinToolContext("u1", "c1", null, "/tmp", "/tmp");

        var search = await tool.ExecuteAsync(
            System.Text.Json.JsonDocument.Parse("""{"action":"search","query":"deploy"}""").RootElement,
            ctx, default);
        var read = await tool.ExecuteAsync(
            System.Text.Json.JsonDocument.Parse("""{"action":"read","slug":"deploy"}""").RootElement,
            ctx, default);
        var suggest = await tool.ExecuteAsync(
            System.Text.Json.JsonDocument.Parse("""{"action":"suggest","slug":"runbook","title":"Runbook","kind":"runbook","summary":"s","content":"c","rationale":"r"}""").RootElement,
            ctx, default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(search.Text, Does.Contain("deploy"));
            Assert.That(search.Text, Does.Not.Contain("não pode sair"));
            Assert.That(read.Text, Does.Contain("conteúdo deploy"));
            Assert.That(suggest.Text, Does.Contain("pendente"));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _db.RepoWikiSuggestions.CountAsync(
                    s => s.RepoSlug == "owner/a" && s.Status == "pending"), Is.EqualTo(1));
            Assert.That(await _db.RepoWikiPages.CountAsync(
                p => p.RepoSlug == "owner/a" && p.Slug == "runbook"), Is.Zero);
        }

        var noBinding = await tool.ExecuteAsync(
            System.Text.Json.JsonDocument.Parse("""{"action":"search","query":"x"}""").RootElement,
            new BuiltinToolContext("u1", "sem-binding", null, "/tmp", "/tmp"), default);
        Assert.That(noBinding.Text, Does.Contain("repo vinculado"));
    }

    [Test]
    public async Task RepoWikiTool_Refresh_EnfileiraBootstrapSemPublicarDireto()
    {
        var config = new ConfigService(_db, TestCache.Create());
        var repos = new WorkspaceRepoService(config, new StubEnvLocal(
            Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        await config.SetAsync("chat:c1:workspace.repo",
            new WorkspaceRepoBinding("owner/a", "main", "dir", IsRepoVerified: true));
        var tool = new RepoWikiBuiltinTool(new RepoWikiService(_db), repos);

        var result = await tool.ExecuteAsync(
            System.Text.Json.JsonDocument.Parse("""{"action":"refresh"}""").RootElement,
            new BuiltinToolContext("u1", "c1", null, "/tmp", "/tmp"), default);

        var markers = await _db.RepoWikiBootstraps.CountAsync(
            b => b.RepoSlug == "owner/a" && b.Status == "queued");
        var pages = await _db.RepoWikiPages.CountAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("enfileirado"));
            Assert.That(markers, Is.EqualTo(1));
            Assert.That(pages, Is.Zero);
        }
    }

    [Test]
    public async Task RepoWikiTool_InputInvalido_FalhaControladaSemEscrever()
    {
        var config = new ConfigService(_db, TestCache.Create());
        var repos = new WorkspaceRepoService(config, new StubEnvLocal(
            Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        await config.SetAsync("chat:c1:workspace.repo",
            new WorkspaceRepoBinding("owner/a", "main", "dir", IsRepoVerified: true));
        var tool = new RepoWikiBuiltinTool(new RepoWikiService(_db), repos);
        var ctx = new BuiltinToolContext("u1", "c1", null, "/tmp", "/tmp");

        var invalidAction = await tool.ExecuteAsync(
            System.Text.Json.JsonDocument.Parse("""{"action":"delete"}""").RootElement, ctx, default);
        var missingSlug = await tool.ExecuteAsync(
            System.Text.Json.JsonDocument.Parse("""{"action":"read"}""").RootElement, ctx, default);
        var emptySearch = await tool.ExecuteAsync(
            System.Text.Json.JsonDocument.Parse("""{"action":"search","query":"nada"}""").RootElement, ctx, default);
        var invalidSuggestion = await tool.ExecuteAsync(
            System.Text.Json.JsonDocument.Parse("""{"action":"suggest","slug":"x"}""").RootElement, ctx, default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(invalidAction.Text, Does.Contain("Action inválida"));
            Assert.That(missingSlug.Text, Does.Contain("obrigatório"));
            Assert.That(emptySearch.Text, Does.Contain("Nenhuma página"));
            Assert.That(invalidSuggestion.Text, Does.Contain("Sugestão inválida"));
        }
        Assert.That(await _db.RepoWikiSuggestions.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task Access_RepoInvalidoOuConfigCorrompida_FalhaFechado()
    {
        var config = new ConfigService(_db, TestCache.Create());
        var repos = new WorkspaceRepoService(config, new StubEnvLocal(
            Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        var access = new RepoWikiAccessService(_db, repos);
        _db.Users.Add(new User { Id = "u1", Name = "U", Email = "u@x", Role = "user" });
        _db.Chats.Add(new Chat { Id = "c1", UserId = "u1", Title = "t" });
        _db.ConfigEntries.Add(new ConfigEntry
        {
            Key = "chat:c1:workspace.repo", ValueJson = "{json inválido",
        });
        await _db.SaveChangesAsync();
        var user = await _db.Users.SingleAsync(u => u.Id == "u1");

        var invalidRepo = await access.CanAccessAsync(user, "repo-invalido", default);
        var corruptedConfig = await access.CanAccessAsync(user, "owner/a", default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(invalidRepo, Is.False);
            Assert.That(corruptedConfig, Is.False);
        }
    }

    [Test]
    public async Task RepoWikiTool_ChatDelegado_UsaBindingEfetivoDoPai()
    {
        // O filho delegado trabalha no workspace herdado do pai; repo_wiki
        // deve enxergar o mesmo binding efetivo, não apenas binding direto.
        var config = new ConfigService(_db, TestCache.Create());
        var repos = new WorkspaceRepoService(config, new StubEnvLocal(
            Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        await config.SetAsync("chat:pai:workspace.repo",
            new WorkspaceRepoBinding("owner/a", "main", "dir", IsRepoVerified: true));
        await repos.SetScratchParentAsync("filho", "pai", default);
        _db.RepoWikiPages.Add(new RepoWikiPage
        {
            RepoSlug = "owner/a", Slug = "overview", Title = "Overview",
            Kind = "overview", Summary = "arquitetura", Content = "conteúdo",
            Source = "manual", ContentHash = new string('a', 64),
            CreatedAt = 1, UpdatedAt = 1,
        });
        await _db.SaveChangesAsync();
        var tool = new RepoWikiBuiltinTool(new RepoWikiService(_db), repos);

        var result = await tool.ExecuteAsync(
            System.Text.Json.JsonDocument.Parse("""{"action":"search","query":"arquitetura"}""").RootElement,
            new BuiltinToolContext("u1", "filho", null, "/tmp", "/tmp"), default);

        Assert.That(result.Text, Does.Contain("overview"));
    }

    [Test]
    public async Task RepoWikiTool_MasterDesligada_BloqueiaTodasAcoes()
    {
        // RF-015: a tool interna também some operacionalmente quando a feature
        // está off — inclusive search/read, não apenas refresh/LLM.
        var config = new ConfigService(_db, TestCache.Create());
        await config.SetAsync("repowiki.enabled", false, default);
        var repos = new WorkspaceRepoService(config, new StubEnvLocal(
            Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        await config.SetAsync("chat:c1:workspace.repo",
            new WorkspaceRepoBinding("owner/a", "main", "dir", IsRepoVerified: true));
        var tool = new RepoWikiBuiltinTool(
            new RepoWikiService(_db), repos, new RepoWikiFeatureService(config));
        var ctx = new BuiltinToolContext("u1", "c1", null, "/tmp", "/tmp");

        foreach (var action in new[] { "search", "read", "suggest", "refresh" })
        {
            var result = await tool.ExecuteAsync(
                System.Text.Json.JsonDocument.Parse($$"""{"action":"{{action}}"}""").RootElement,
                ctx, default);
            Assert.That(result.Text, Does.Contain("desabilitada"), action);
        }
    }

    [Test]
    public async Task RepoWikiTool_BindingNaoVerificado_NaoLeWikiOrganizacional()
    {
        // Review PR #874: clone_url customizado pode produzir binding com slug
        // que não corresponde ao checkout. Esse binding não prova acesso à wiki.
        var config = new ConfigService(_db, TestCache.Create());
        var repos = new WorkspaceRepoService(config, new StubEnvLocal(
            Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        await config.SetAsync("chat:c1:workspace.repo",
            new WorkspaceRepoBinding("owner/a", "main", "dir", IsRepoVerified: false));
        _db.RepoWikiPages.Add(new RepoWikiPage
        {
            RepoSlug = "owner/a", Slug = "deploy", Title = "Deploy",
            Kind = "operations", Summary = "deploy", Content = "CONTEUDO-ORG-PRIVADO",
            Source = "manual", ContentHash = new string('e', 64), CreatedAt = 1, UpdatedAt = 1,
        });
        await _db.SaveChangesAsync();
        var tool = new RepoWikiBuiltinTool(new RepoWikiService(_db), repos);

        var result = await tool.ExecuteAsync(
            System.Text.Json.JsonDocument.Parse("""{"action":"search","query":"deploy"}""").RootElement,
            new BuiltinToolContext("u1", "c1", null, "/tmp", "/tmp"), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("não verificado"));
            Assert.That(result.Text, Does.Not.Contain("CONTEUDO-ORG-PRIVADO"));
        }
    }

    [Test]
    public async Task Access_BindingNaoVerificado_NaoConcedeAcesso()
    {
        var config = new ConfigService(_db, TestCache.Create());
        var repos = new WorkspaceRepoService(config, new StubEnvLocal(
            Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        var access = new RepoWikiAccessService(_db, repos);
        _db.Users.Add(new User { Id = "u1", Name = "U", Email = "u@x", Role = "user" });
        _db.Chats.Add(new Chat { Id = "c1", UserId = "u1", Title = "t" });
        await _db.SaveChangesAsync();
        await config.SetAsync("chat:c1:workspace.repo",
            new WorkspaceRepoBinding("owner/a", "main", "dir", IsRepoVerified: false));
        var user = await _db.Users.SingleAsync(u => u.Id == "u1");

        Assert.That(await access.CanAccessAsync(user, "owner/a", default), Is.False);
    }

    [Test]
    public async Task Access_UsuarioSoAcessaRepoComBinding_AdminAcessaTudo()
    {
        // SPEC-20261212-repo-wiki RF-013: wiki organizacional é compartilhada,
        // mas leitura não-admin exige binding global ou em algum chat.
        var config = new ConfigService(_db, TestCache.Create());
        var repos = new WorkspaceRepoService(config, new StubEnvLocal(
            Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
        var access = new RepoWikiAccessService(_db, repos);
        _db.Users.Add(new User { Id = "u1", Name = "U", Email = "u@x", Role = "user" });
        _db.Chats.Add(new Chat { Id = "c1", UserId = "u1", Title = "t" });
        await _db.SaveChangesAsync();
        await config.SetAsync("chat:c1:workspace.repo",
            new WorkspaceRepoBinding("owner/a", "main", "dir", IsRepoVerified: true));
        var user = await _db.Users.SingleAsync(u => u.Id == "u1");
        var admin = new User { Id = "adm", Name = "A", Email = "a@x", Role = "admin" };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await access.CanAccessAsync(user, "owner/a", default), Is.True);
            Assert.That(await access.CanAccessAsync(user, "owner/b", default), Is.False);
            Assert.That(await access.CanAccessAsync(admin, "owner/b", default), Is.True);
        }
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

        using (Assert.EnterMultipleScope())
        {
            Assert.That(results, Has.Count.LessThanOrEqualTo(3));
            Assert.That(results.Select(r => r.RepoSlug).Distinct().Single(),
                Is.EqualTo("owner/a"));
            Assert.That(results.Sum(r => r.Snippet.Length), Is.LessThanOrEqualTo(1800));
            Assert.That(results.Select(r => r.Slug), Does.Not.Contain("deploy-b"));
        }
    }

    private sealed class StubEnvLocal(string contentRoot) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "OpenWebUI.Tests";
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
