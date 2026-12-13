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
    public async Task DeepWiki_PrivadoOuDesconhecido_NuncaConsultaExterno()
    {
        // SPEC-20261212-repo-wiki RF-002/RF-003: null/false são privados por
        // segurança — nem mesmo um slug válido pode sair para o MCP externo.
        var calls = 0;
        var svc = new DeepWikiClientService(
            TestCache.Create(), _config,
            transport: (repo, question, ct) =>
            {
                calls++;
                return Task.FromResult<string?>("overview");
            });

        foreach (var isPublic in new bool?[] { null, false })
        {
            var result = await svc.GetArchitectureSummaryAsync(
                new WorkspaceRepoBinding("owner/repo", "main", "dir", IsPublic: isPublic),
                default);
            Assert.That(result, Is.Null);
        }
        Assert.That(calls, Is.Zero);
    }

    [Test]
    public async Task DeepWiki_Publico_UsaPerguntaGenericaECache()
    {
        var calls = new List<(string Repo, string Question)>();
        var svc = new DeepWikiClientService(
            TestCache.Create(), _config,
            transport: (repo, question, ct) =>
            {
                calls.Add((repo, question));
                return Task.FromResult<string?>(new string('x', 1300));
            });
        var binding = new WorkspaceRepoBinding(
            "owner/repo", "main", "dir", IsPublic: true);

        var first = await svc.GetArchitectureSummaryAsync(binding, default);
        var second = await svc.GetArchitectureSummaryAsync(binding, default);

        Assert.Multiple(() =>
        {
            Assert.That(first, Has.Length.EqualTo(1200));
            Assert.That(second, Is.EqualTo(first));
            Assert.That(calls, Has.Count.EqualTo(1));
            Assert.That(calls[0].Repo, Is.EqualTo("owner/repo"));
            Assert.That(calls[0].Question, Does.Contain("architecture"));
        });
    }

    [Test]
    public async Task DeepWiki_MissNaoViraCacheNegativoDeLongaDuracao()
    {
        // RF-002: cache positivo pode durar 24h, mas repo ainda não indexado
        // deve ser tentado de novo em vez de ficar invisível por um dia.
        var calls = 0;
        var svc = new DeepWikiClientService(
            TestCache.Create(), _config,
            transport: (_, _, _) =>
            {
                calls++;
                return Task.FromResult<string?>(null);
            });
        var binding = new WorkspaceRepoBinding(
            "owner/repo", "main", "dir", IsPublic: true);

        Assert.That(await svc.GetArchitectureSummaryAsync(binding, default), Is.Null);
        Assert.That(await svc.GetArchitectureSummaryAsync(binding, default), Is.Null);
        Assert.That(calls, Is.EqualTo(2));
    }

    [Test]
    public async Task RepoContext_DeepWikiWikiEArquivos_TemProvenanceEmOrdem()
    {
        // SPEC-20261212-repo-wiki RF-001/RF-007: cadeia DeepWiki → wiki interna
        // → índice curado, tudo rotulado por provenance.
        var workdir = Path.Join(Path.GetTempPath(), $"owui-ctx-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(workdir, ".agents", "wiki"));
        await File.WriteAllTextAsync(Path.Join(workdir, ".agents", "wiki", "deploy.md"),
            "Deploy exige Docker\nDetalhes extensos");
        try
        {
            _db.RepoWikiPages.Add(new RepoWikiPage
            {
                RepoSlug = "owner/repo", Slug = "deploy", Title = "Deploy",
                Kind = "operations", Summary = "deploy production",
                Content = "rode dotnet test antes", Source = "manual",
                ContentHash = new string('c', 64), CreatedAt = 1, UpdatedAt = 1,
            });
            await _db.SaveChangesAsync();
            var deep = new DeepWikiClientService(
                TestCache.Create(), _config,
                transport: (_, _, _) => Task.FromResult<string?>("DEEPWIKI-ARCH"));
            var svc = new RepoContextService(
                new RepoWikiService(_db), deep, new RepoWikiFeatureService(_config));
            var binding = new WorkspaceRepoBinding(
                "owner/repo", "main", "dir", IsPublic: true);

            var text = await svc.BuildAsync(binding, workdir, "deploy production", default);

            Assert.Multiple(() =>
            {
                Assert.That(text, Does.Contain("<repo_context>"));
                Assert.That(text!.IndexOf("[deepwiki]"), Is.LessThan(text.IndexOf("[wiki]")));
                Assert.That(text.IndexOf("[wiki]"), Is.LessThan(text.IndexOf("[repo-files]")));
                Assert.That(text, Does.Contain("DEEPWIKI-ARCH"));
                Assert.That(text, Does.Contain("rode dotnet test antes"));
                Assert.That(text, Does.Contain("deploy.md"));
            });
        }
        finally
        {
            Directory.Delete(workdir, recursive: true);
        }
    }

    [Test]
    public async Task RepoContext_SemCobertura_CriaMarkerBootstrapSemBloquear()
    {
        var deep = new DeepWikiClientService(
            TestCache.Create(), _config,
            transport: (_, _, _) => Task.FromResult<string?>(null));
        var svc = new RepoContextService(
            new RepoWikiService(_db), deep, new RepoWikiFeatureService(_config));
        var binding = new WorkspaceRepoBinding(
            "owner/repo", "main", "dir", IsPublic: true);
        var workdir = Path.Join(Path.GetTempPath(), $"owui-empty-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workdir);
        try
        {
            var text = await svc.BuildAsync(binding, workdir, "anything", default);

            Assert.That(text, Is.Null);
            Assert.That(await _db.RepoWikiBootstraps.CountAsync(
                b => b.RepoSlug == "owner/repo" && b.Status == "queued"), Is.EqualTo(1));
        }
        finally
        {
            Directory.Delete(workdir, recursive: true);
        }
    }

    [Test]
    public async Task RepoContext_ComSugestaoPendente_NaoReenfileiraBootstrap()
    {
        // RF-006/RF-015: sugestão pendente já é cobertura em revisão — não
        // queimar LLM em novo bootstrap a cada prompt enquanto o admin não decide.
        _db.RepoWikiSuggestions.Add(new RepoWikiSuggestion
        {
            RepoSlug = "owner/repo", Slug = "overview", Title = "Overview",
            Kind = "overview", ProposedSummary = "s", ProposedContent = "c",
            Rationale = "r", Status = "pending", Source = "bootstrap", CreatedAt = 1,
        });
        await _db.SaveChangesAsync();
        var deep = new DeepWikiClientService(
            TestCache.Create(), _config,
            transport: (_, _, _) => Task.FromResult<string?>(null));
        var svc = new RepoContextService(
            new RepoWikiService(_db), deep, new RepoWikiFeatureService(_config));

        var text = await svc.BuildAsync(
            new WorkspaceRepoBinding("owner/repo", "main", "dir", IsPublic: true),
            Path.GetTempPath(), "anything", default);

        Assert.That(text, Is.Null);
        Assert.That(await _db.RepoWikiBootstraps.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task RepoContext_MasterDesligada_NaoConsultaNemEnfileira()
    {
        // SPEC-20261212-repo-wiki RF-015: master=false significa nenhum custo
        // externo/LLM, nenhuma injeção e nenhum marker de bootstrap.
        await _config.SetAsync("repowiki.enabled", false, default);
        var calls = 0;
        var deep = new DeepWikiClientService(
            TestCache.Create(), _config,
            transport: (_, _, _) =>
            {
                calls++;
                return Task.FromResult<string?>("externo");
            });
        var svc = new RepoContextService(
            new RepoWikiService(_db), deep, new RepoWikiFeatureService(_config));

        var text = await svc.BuildAsync(
            new WorkspaceRepoBinding("owner/repo", "main", "dir", IsPublic: true),
            Path.GetTempPath(), "query", default);

        Assert.Multiple(() =>
        {
            Assert.That(text, Is.Null);
            Assert.That(calls, Is.Zero);
        });
        Assert.That(await _db.RepoWikiBootstraps.CountAsync(), Is.Zero);
    }

    [Test]
    public async Task RepoContextContributor_ComBinding_InjetaBlocoDinamico()
    {
        _db.RepoWikiPages.Add(new RepoWikiPage
        {
            RepoSlug = "owner/repo", Slug = "overview", Title = "Overview",
            Kind = "overview", Summary = "arquitetura",
            Content = "contexto interno", Source = "manual",
            ContentHash = new string('d', 64), CreatedAt = 1, UpdatedAt = 1,
        });
        await _db.SaveChangesAsync();
        var deep = new DeepWikiClientService(
            TestCache.Create(), _config,
            transport: (_, _, _) => Task.FromResult<string?>(null));
        var svc = new RepoContextService(
            new RepoWikiService(_db), deep, new RepoWikiFeatureService(_config));
        var contributor = new RepoContextContributor(svc);
        var ctx = new PromptContext
        {
            Request = new ChatCompletionRequest("m", [new ChatCompletionMessage("user", "arquitetura")]),
            User = new User { Id = "u1", Name = "U", Email = "u@x" },
            Ct = default,
            LastUserText = "arquitetura",
            Model = "m",
            BindingFactory = _ => Task.FromResult<WorkspaceRepoBinding?>(
                new WorkspaceRepoBinding("owner/repo", "main", "dir", IsPublic: false)),
            WorkdirFactory = _ => Task.FromResult(Path.GetTempPath()),
        };

        var sections = await contributor.ContributeAsync(ctx);

        Assert.Multiple(() =>
        {
            Assert.That(contributor.CacheTier, Is.EqualTo(PromptCacheTier.Dynamic));
            Assert.That(sections, Has.Count.EqualTo(1));
            Assert.That(sections[0], Does.Contain("<repo_context>"));
            Assert.That(sections[0], Does.Contain("contexto interno"));
        });
    }

    [Test]
    public void RepoFileIndex_CompactoLimitadoENaoDespejaConteudo()
    {
        // SPEC-20261212-repo-wiki RF-008: índice máximo 20 arquivos/800 chars,
        // com caminho+título/primeira linha, nunca o corpo inteiro.
        var dir = Path.Join(Path.GetTempPath(), $"owui-index-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(Path.Join(dir, ".agents", "memory"));
            Directory.CreateDirectory(Path.Join(dir, ".claude", "wiki"));
            File.WriteAllText(Path.Join(dir, ".agents", "memory", "deploy.md"),
                "Deploy exige Docker\n" + new string('x', 3000));
            File.WriteAllText(Path.Join(dir, ".claude", "wiki", "arch.md"),
                "# Arquitetura\nCorpo longo que não deve entrar");

            var index = RepoFileIndexService.Build(dir);

            Assert.Multiple(() =>
            {
                Assert.That(index, Does.Contain(".agents/memory/deploy.md"));
                Assert.That(index, Does.Contain("Deploy exige Docker"));
                Assert.That(index, Does.Contain(".claude/wiki/arch.md"));
                Assert.That(index, Does.Not.Contain("Corpo longo"));
                Assert.That(index!.Length, Is.LessThanOrEqualTo(800));
            });
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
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
