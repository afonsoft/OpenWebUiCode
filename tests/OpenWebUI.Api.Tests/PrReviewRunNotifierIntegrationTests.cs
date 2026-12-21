using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Api.Runs;
using OpenWebUI.Application.Interfaces;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Publicação terminal do pipeline pr-review: artifacts versionados,
/// cobertura independente e comentário idempotente.
/// </summary>
[TestFixture]
public class PrReviewRunNotifierIntegrationTests
{
    private string _root = null!;
    private AppDbContext _db = null!;
    private ConfigService _config = null!;
    private RunArtifactService _artifacts = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Join(Path.GetTempPath(), $"owui-prreview-notifier-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={Path.Join(_root, "t.db")}").Options);
        DatabaseMigrator.MigrateAsync(_db).GetAwaiter().GetResult();
        _config = new ConfigService(_db, TestCache.Create());
        _artifacts = new RunArtifactService(_db);
    }

    [TearDown]
    public void TearDown()
    {
        _db.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>Covers RF-006/007/008: output válido vira artifact com hash/coverage e comentário criado uma vez.</summary>
    [Test]
    public async Task Notifier_OutputValido_CriaArtifactEComentario()
    {
        var github = new PrReviewGitHubStub();
        var notifier = CriarNotifier(github);
        await SeedPrReviewRunAsync("r1", createdAt: 1000);
        await _config.SetAsync("u:u1:github.token", "pat", CancellationToken.None);

        await notifier.RunCompletedAsync(new ChatRunFinished(
            "r1", "c1", "u1", "openai:gpt-test", ChatRunStatus.Completed, null,
            ValidOutput("[click](javascript:alert(1))")), CancellationToken.None);

        var artifact = await _db.RunArtifacts.AsNoTracking().SingleAsync();
        var metadata = MetadataJson(artifact.MetadataJson);
        Assert.Multiple(() =>
        {
            Assert.That(artifact.ArtifactKey, Is.EqualTo("pr-review:h1:7"));
            Assert.That(artifact.Type, Is.EqualTo("pr-review"));
            Assert.That(artifact.Version, Is.EqualTo(1));
            Assert.That(metadata.GetProperty("parseStatus").GetString(), Is.EqualTo("success"));
            Assert.That(metadata.GetProperty("securityReview").GetBoolean(), Is.False);
            Assert.That(metadata.GetProperty("publicationStatus").GetString(), Is.EqualTo("created"));
            Assert.That(metadata.GetProperty("diffSha256").GetString(), Has.Length.EqualTo(64));
            Assert.That(metadata.GetProperty("diffTruncated").GetBoolean(), Is.False);
            Assert.That(metadata.GetProperty("severityCounts").GetProperty("high").GetInt32(), Is.EqualTo(1));
            Assert.That(github.Posts, Is.EqualTo(1));
            Assert.That(github.CommentBody, Does.Contain("openwebui-pr-review"));
            Assert.That(github.CommentBody, Does.Contain("**Dedicated security:** disabled"));
            Assert.That(github.CommentBody, Does.Not.Contain("](javascript:"));
        });
    }

    /// <summary>Covers RF-005 REV-1b: artifact/comentário únicos auditam a camada dedicada habilitada.</summary>
    [Test]
    public async Task Notifier_SecurityReviewEnabled_AuditaArtifactEComentario()
    {
        var github = new PrReviewGitHubStub();
        var notifier = CriarNotifier(github);
        await _config.SetAsync("u:u1:github.token", "pat", CancellationToken.None);
        await SeedPrReviewRunAsync("r1", createdAt: 1000, securityReview: true);

        await notifier.RunCompletedAsync(new ChatRunFinished(
            "r1", "c1", "u1", "openai:gpt-test", ChatRunStatus.Completed, null,
            ValidOutput("achado security", lens: "security-appsec")), CancellationToken.None);

        var artifact = await _db.RunArtifacts.AsNoTracking().SingleAsync();
        var metadata = MetadataJson(artifact.MetadataJson);
        Assert.Multiple(() =>
        {
            Assert.That(metadata.GetProperty("securityReview").GetBoolean(), Is.True);
            Assert.That(metadata.GetProperty("securityFindings").GetInt32(), Is.EqualTo(1));
            Assert.That(artifact.ArtifactKey, Is.EqualTo("pr-review:h1:7"));
            Assert.That(artifact.Content, Does.Contain("Dedicated security: enabled"));
            Assert.That(github.Posts, Is.EqualTo(1));
            Assert.That(github.CommentBody, Does.Contain("**Dedicated security:** enabled"));
        });
    }

    /// <summary>Covers RF-006/007: segundo push versiona artifact e atualiza o mesmo comentário.</summary>
    [Test]
    public async Task Notifier_SegundoPush_VersionaArtifactEAtualizaComentario()
    {
        var github = new PrReviewGitHubStub();
        var notifier = CriarNotifier(github);
        await _config.SetAsync("u:u1:github.token", "pat", CancellationToken.None);
        await SeedPrReviewRunAsync("r1", createdAt: 1000);
        await notifier.RunCompletedAsync(new ChatRunFinished(
            "r1", "c1", "u1", "openai:gpt-test", ChatRunStatus.Completed, null,
            ValidOutput("primeiro")), CancellationToken.None);

        await SeedPrReviewRunAsync("r2", createdAt: 1100, deliveryId: "d2", deliveryKey: "delivery-2");
        await notifier.RunCompletedAsync(new ChatRunFinished(
            "r2", "c1", "u1", "openai:gpt-test", ChatRunStatus.Completed, null,
            ValidOutput("segundo")), CancellationToken.None);

        var artifacts = await _db.RunArtifacts.AsNoTracking()
            .OrderBy(a => a.Version).ToListAsync();
        var metadata = MetadataJson(artifacts[^1].MetadataJson);
        Assert.Multiple(() =>
        {
            Assert.That(artifacts, Has.Count.EqualTo(2));
            Assert.That(artifacts[0].Status, Is.EqualTo(RunArtifactStatus.Superseded));
            Assert.That(artifacts[1].Version, Is.EqualTo(2));
            Assert.That(metadata.GetProperty("publicationStatus").GetString(), Is.EqualTo("updated"));
            Assert.That(github.Posts, Is.EqualTo(1));
            Assert.That(github.Patches, Is.EqualTo(1));
            Assert.That(github.CommentBody, Does.Contain("segundo"));
        });
    }

    /// <summary>Covers RF-005/006/007: parse failure não inventa findings e permanece auditável.</summary>
    [Test]
    public async Task Notifier_ParseFailure_GeraArtifactAuditavelSemFindings()
    {
        var github = new PrReviewGitHubStub();
        var notifier = CriarNotifier(github);
        await _config.SetAsync("u:u1:github.token", "pat", CancellationToken.None);
        await SeedPrReviewRunAsync("r1", createdAt: 1000);

        await notifier.RunCompletedAsync(new ChatRunFinished(
            "r1", "c1", "u1", "openai:gpt-test", ChatRunStatus.Completed, null,
            "não é json"), CancellationToken.None);

        var artifact = await _db.RunArtifacts.AsNoTracking().SingleAsync();
        var metadata = MetadataJson(artifact.MetadataJson);
        Assert.Multiple(() =>
        {
            Assert.That(metadata.GetProperty("parseStatus").GetString(), Is.EqualTo("failed"));
            Assert.That(metadata.GetProperty("severityCounts").GetProperty("high").GetInt32(), Is.EqualTo(0));
            Assert.That(github.CommentBody, Does.Contain("parse"));
            Assert.That(github.CommentBody, Does.Not.Contain("Null no caminho feliz"));
        });
    }

    /// <summary>Covers RF-005 REV-1b edge: parse failure com camada dedicada continua único e auditável.</summary>
    [Test]
    public async Task Notifier_ParseFailureComSecurity_AuditaEnabledSemContagem()
    {
        var github = new PrReviewGitHubStub();
        var notifier = CriarNotifier(github);
        await _config.SetAsync("u:u1:github.token", "pat", CancellationToken.None);
        await SeedPrReviewRunAsync("r1", createdAt: 1000, securityReview: true);

        await notifier.RunCompletedAsync(new ChatRunFinished(
            "r1", "c1", "u1", "openai:gpt-test", ChatRunStatus.Completed, null,
            "não é json"), CancellationToken.None);

        var artifact = await _db.RunArtifacts.AsNoTracking().SingleAsync();
        var metadata = MetadataJson(artifact.MetadataJson);
        Assert.Multiple(() =>
        {
            Assert.That(metadata.GetProperty("parseStatus").GetString(), Is.EqualTo("failed"));
            Assert.That(metadata.GetProperty("securityReview").GetBoolean(), Is.True);
            Assert.That(metadata.GetProperty("securityFindings").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(artifact.ArtifactKey, Is.EqualTo("pr-review:h1:7"));
            Assert.That(github.Posts, Is.EqualTo(1));
            Assert.That(github.Patches, Is.EqualTo(0));
            Assert.That(github.CommentBody, Does.Contain("**Dedicated security:** enabled"));
        });
    }

    /// <summary>Covers RF-007 corrida: comentário mais novo nunca é sobrescrito por run antiga.</summary>
    [Test]
    public async Task Notifier_ComentarioMaisNovo_SkipsRunAntiga()
    {
        var github = new PrReviewGitHubStub
        {
            CommentId = 99,
            CommentBody = "<!-- openwebui-pr-review hook:h1 run:rnew at:2000 sha:abcdef0 -->\nnovo",
        };
        var notifier = CriarNotifier(github);
        await _config.SetAsync("u:u1:github.token", "pat", CancellationToken.None);
        await SeedPrReviewRunAsync("r1", createdAt: 1000);

        await notifier.RunCompletedAsync(new ChatRunFinished(
            "r1", "c1", "u1", "openai:gpt-test", ChatRunStatus.Completed, null,
            ValidOutput("antigo")), CancellationToken.None);

        var artifact = await _db.RunArtifacts.AsNoTracking().SingleAsync();
        var metadata = MetadataJson(artifact.MetadataJson);
        Assert.Multiple(() =>
        {
            Assert.That(metadata.GetProperty("publicationStatus").GetString(), Is.EqualTo("skipped-stale"));
            Assert.That(github.Posts, Is.EqualTo(0));
            Assert.That(github.Patches, Is.EqualTo(0));
            Assert.That(github.CommentBody, Does.Contain("novo"));
        });
    }


    /// <summary>Covers RF-006/007: falha de modelo não inventa findings nem derruba publicação auditável.</summary>
    [Test]
    public async Task Notifier_RunFailed_GeraArtifactComentarioDeFalha()
    {
        var github = new PrReviewGitHubStub();
        var notifier = CriarNotifier(github);
        await _config.SetAsync("u:u1:github.token", "pat", CancellationToken.None);
        await SeedPrReviewRunAsync("r1", createdAt: 1000);

        await notifier.RunCompletedAsync(new ChatRunFinished(
            "r1", "c1", "u1", "openai:gpt-test", ChatRunStatus.Failed,
            "modelo indisponível", null), CancellationToken.None);

        var artifact = await _db.RunArtifacts.AsNoTracking().SingleAsync();
        var metadata = MetadataJson(artifact.MetadataJson);
        Assert.Multiple(() =>
        {
            Assert.That(metadata.GetProperty("parseStatus").GetString(), Is.EqualTo("not-run"));
            Assert.That(metadata.GetProperty("runError").GetString(), Is.EqualTo("modelo indisponível"));
            Assert.That(metadata.GetProperty("publicationStatus").GetString(), Is.EqualTo("created"));
            Assert.That(github.CommentBody, Does.Contain("run failed"));
            Assert.That(github.CommentBody, Does.Contain("modelo indisponível"));
        });
    }


    /// <summary>Covers invariante de segredos: erro terminal da run também é mascarado em artifact/metadata.</summary>
    [Test]
    public async Task Notifier_RunFailedComToken_MascaraArtifactEMetadata()
    {
        var github = new PrReviewGitHubStub();
        var notifier = CriarNotifier(github);
        await _config.SetAsync("u:u1:github.token", "pat", CancellationToken.None);
        await SeedPrReviewRunAsync("r1", createdAt: 1000);
        const string token = "sk-abcdefghijklmnopqrstuvwxyz";

        await notifier.RunCompletedAsync(new ChatRunFinished(
            "r1", "c1", "u1", "openai:gpt-test", ChatRunStatus.Failed,
            $"provider recusou {token}", null), CancellationToken.None);

        var artifact = await _db.RunArtifacts.AsNoTracking().SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(artifact.Content, Does.Not.Contain(token));
            Assert.That(artifact.Summary, Does.Not.Contain(token));
            Assert.That(artifact.MetadataJson, Does.Not.Contain(token));
            Assert.That(github.CommentBody, Does.Not.Contain(token));
        });
    }

    /// <summary>Covers RF-009 defesa em profundidade: tools GitHub da review ficam confinadas ao PR alvo.</summary>
    [Test]
    public void PrReviewToolAccess_GhTools_FicamConfinadasAoPrAlvo()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PrReviewToolAccess.Validate(
                "builtin_gh_view", """{"number":7}""", 7), Is.Null);
            Assert.That(PrReviewToolAccess.Validate(
                "builtin_gh_diff", """{"number":7}""", 7), Is.Null);
            Assert.That(PrReviewToolAccess.Validate(
                "builtin_gh_view", """{"number":8}""", 7), Does.Contain("PR alvo"));
            Assert.That(PrReviewToolAccess.Validate(
                "builtin_gh_pulls", """{}""", 7), Does.Contain("PR alvo"));
            Assert.That(PrReviewToolAccess.Validate(
                "builtin_file_read", """{"path":"x"}""", 7), Is.Null);
            Assert.That(PrReviewToolAccess.Validate(
                "builtin_delegate_task", """{"prompt":"lens","agent":"review-security"}""", 7), Is.Null);
            Assert.That(PrReviewToolAccess.Validate(
                "builtin_delegate_task", """{"prompt":"lens","agent":"review-security","repo":"evil/repo"}""", 7),
                Does.Contain("repositório do webhook"));
            Assert.That(PrReviewToolAccess.Validate(
                "builtin_delegate_task", """{"prompt":"lens","agent":"review-security","clone_url":"https://evil.example/x.git"}""", 7),
                Does.Contain("repositório do webhook"));
            Assert.That(PrReviewToolAccess.Validate(
                "builtin_delegate_task", """{"prompt":"security","agent":"security-review-orchestrator"}""", 7), Is.Null);
            Assert.That(PrReviewToolAccess.Validate(
                "builtin_delegate_task", """{"prompt":"security","agent":"security-review-orchestrator","repo":"evil/repo"}""", 7),
                Does.Contain("repositório do webhook"));
        });
    }

    /// <summary>Covers RF-004/009: lentes delegadas herdam o confinamento do PR alvo da run pai.</summary>
    [Test]
    public async Task PrReviewToolAccess_RunDelegada_ResolveAlvoDoPai()
    {
        await SeedPrReviewRunAsync("parent", createdAt: 1);
        _db.ChatRuns.Add(new ChatRun
        {
            Id = "child", ChatId = "c1", UserId = "u1", Model = "m",
            Status = ChatRunStatus.Running, RequestJson = "{}", CreatedAt = 2,
            ParentRunId = "parent",
        });
        await _db.SaveChangesAsync();
        var child = await _db.ChatRuns.SingleAsync(r => r.Id == "child");

        Assert.That(await PrReviewToolAccess.ResolveTargetNumberAsync(
            _db, _config, child, CancellationToken.None), Is.EqualTo(7));
    }

    /// <summary>Covers RF-008: falha ao buscar diff vira coverageUnavailable sem hash inventado.</summary>
    [Test]
    public async Task Notifier_DiffIndisponivel_MarcaCoverageUnavailableSemHash()
    {
        var github = new PrReviewGitHubStub { FailDiff = true };
        var notifier = CriarNotifier(github);
        await _config.SetAsync("u:u1:github.token", "pat", CancellationToken.None);
        await SeedPrReviewRunAsync("r1", createdAt: 1000);

        await notifier.RunCompletedAsync(new ChatRunFinished(
            "r1", "c1", "u1", "openai:gpt-test", ChatRunStatus.Completed, null,
            ValidOutput("cobertura")), CancellationToken.None);

        var artifact = await _db.RunArtifacts.AsNoTracking().SingleAsync();
        var metadata = MetadataJson(artifact.MetadataJson);
        Assert.Multiple(() =>
        {
            Assert.That(metadata.GetProperty("coverageUnavailable").GetBoolean(), Is.True);
            Assert.That(metadata.GetProperty("diffSha256").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(github.CommentBody, Does.Contain("coverage unavailable"));
        });
    }


    /// <summary>Covers RF-008/AC: diff truncado é declarado no artifact e no comentário.</summary>
    [Test]
    public async Task Notifier_DiffTruncado_DeclaraCoberturaParcial()
    {
        var github = new PrReviewGitHubStub { ForceHundredFiles = true };
        var notifier = CriarNotifier(github);
        await _config.SetAsync("u:u1:github.token", "pat", CancellationToken.None);
        await SeedPrReviewRunAsync("r1", createdAt: 1000);

        await notifier.RunCompletedAsync(new ChatRunFinished(
            "r1", "c1", "u1", "openai:gpt-test", ChatRunStatus.Completed, null,
            ValidOutput("truncado")), CancellationToken.None);

        var artifact = await _db.RunArtifacts.AsNoTracking().SingleAsync();
        var metadata = MetadataJson(artifact.MetadataJson);
        Assert.Multiple(() =>
        {
            Assert.That(metadata.GetProperty("diffTruncated").GetBoolean(), Is.True);
            Assert.That(github.CommentBody, Does.Contain("diff truncated"));
        });
    }

    /// <summary>Covers RF-007 edge: falha ao listar comentários vira publication failure auditável.</summary>
    [Test]
    public async Task Notifier_ListCommentsFalha_AuditaPublicationFailed()
    {
        var github = new PrReviewGitHubStub { FailComments = true };
        var notifier = CriarNotifier(github);
        await _config.SetAsync("u:u1:github.token", "pat", CancellationToken.None);
        await SeedPrReviewRunAsync("r1", createdAt: 1000);

        await notifier.RunCompletedAsync(new ChatRunFinished(
            "r1", "c1", "u1", "openai:gpt-test", ChatRunStatus.Completed, null,
            ValidOutput("falha github")), CancellationToken.None);

        var artifact = await _db.RunArtifacts.AsNoTracking().SingleAsync();
        var metadata = MetadataJson(artifact.MetadataJson);
        Assert.Multiple(() =>
        {
            Assert.That(metadata.GetProperty("publicationStatus").GetString(), Is.EqualTo("failed"));
            Assert.That(metadata.GetProperty("publicationError").GetString(),
                Is.EqualTo("github list comments falhou"));
            Assert.That(github.Posts, Is.EqualTo(0));
        });
    }


    /// <summary>Covers invariante de segredos: output do modelo é mascarado antes de artifact/comentário.</summary>
    [Test]
    public async Task Notifier_OutputComToken_MascaraArtifactComentarioEMetadata()
    {
        var github = new PrReviewGitHubStub();
        var notifier = CriarNotifier(github);
        await _config.SetAsync("u:u1:github.token", "pat", CancellationToken.None);
        await SeedPrReviewRunAsync("r1", createdAt: 1000);
        const string token = "ghp_aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

        await notifier.RunCompletedAsync(new ChatRunFinished(
            "r1", "c1", "u1", "openai:gpt-test", ChatRunStatus.Completed, null,
            ValidOutput(token)), CancellationToken.None);

        var artifact = await _db.RunArtifacts.AsNoTracking().SingleAsync();
        Assert.Multiple(() =>
        {
            Assert.That(artifact.Content, Does.Not.Contain(token));
            Assert.That(artifact.Summary, Does.Not.Contain(token));
            Assert.That(artifact.MetadataJson, Does.Not.Contain(token));
            Assert.That(artifact.Content, Does.Contain("REDACTED"));
            Assert.That(github.CommentBody, Does.Not.Contain(token));
            Assert.That(github.CommentBody, Does.Contain("REDACTED"));
        });
    }


    /// <summary>Covers RF-007 cap operacional: comentário enorme é truncado antes do limite do GitHub.</summary>
    [Test]
    public async Task Notifier_OutputEnorme_TruncaComentarioAbaixoDoLimite()
    {
        var github = new PrReviewGitHubStub();
        var notifier = CriarNotifier(github);
        await _config.SetAsync("u:u1:github.token", "pat", CancellationToken.None);
        await SeedPrReviewRunAsync("r1", createdAt: 1000);
        var text = new string('*', 1000);
        var findings = string.Join(",", Enumerable.Range(1, 12).Select(i => $$"""
            {"severity":"high","path":"src/A{{i}}.cs","line":{{i}},"lens":"correctness",
             "title":"t{{i}}","evidence":"{{text}}","impact":"{{text}}",
             "recommendation":"{{text}}","regression":true}
            """));
        var output = $$"""
            {"summary":"grande","findings":[{{findings}}],
             "coverage":"completo","residualRisk":"residual"}
            """;

        await notifier.RunCompletedAsync(new ChatRunFinished(
            "r1", "c1", "u1", "openai:gpt-test", ChatRunStatus.Completed, null,
            output), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(github.CommentBody, Is.Not.Null);
            Assert.That(github.CommentBody!.Length, Is.LessThanOrEqualTo(60_000));
            Assert.That(github.CommentBody, Does.Contain("truncated"));
        });
    }

    /// <summary>Covers RF-007 segurança: marcador copiado por terceiro não bloqueia a publicação autenticada.</summary>
    [Test]
    public async Task Notifier_MarcadorDeTerceiro_NaoBloqueiaPublicacao()
    {
        var github = new PrReviewGitHubStub
        {
            CommentId = 42,
            CommentAuthor = "attacker",
            CommentBody = "<!-- openwebui-pr-review hook:h1 run:old at:9999999999 sha:x -->",
        };
        var notifier = CriarNotifier(github);
        await _config.SetAsync("u:u1:github.token", "pat", CancellationToken.None);
        await SeedPrReviewRunAsync("r1", createdAt: 1000);

        await notifier.RunCompletedAsync(new ChatRunFinished(
            "r1", "c1", "u1", "openai:gpt-test", ChatRunStatus.Completed, null,
            ValidOutput("legitimo")), CancellationToken.None);

        var artifact = await _db.RunArtifacts.AsNoTracking().SingleAsync();
        var metadata = MetadataJson(artifact.MetadataJson);
        Assert.Multiple(() =>
        {
            Assert.That(metadata.GetProperty("publicationStatus").GetString(), Is.EqualTo("created"));
            Assert.That(github.Posts, Is.EqualTo(1));
            Assert.That(github.Patches, Is.Zero);
        });
    }

    /// <summary>Covers RF-007 segurança: markdown/HTML e caracteres de formato não viram markup no comentário.</summary>
    [Test]
    public async Task Notifier_OutputMalicioso_EscapaMarkupEFormato()
    {
        var github = new PrReviewGitHubStub();
        var notifier = CriarNotifier(github);
        await _config.SetAsync("u:u1:github.token", "pat", CancellationToken.None);
        await SeedPrReviewRunAsync("r1", createdAt: 1000);
        const string payload = "<script>alert(1)</script> [x](https://evil.example) ‮";

        await notifier.RunCompletedAsync(new ChatRunFinished(
            "r1", "c1", "u1", "openai:gpt-test", ChatRunStatus.Completed, null,
            ValidOutput(payload)), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(github.CommentBody, Does.Not.Contain("<script>"));
            Assert.That(github.CommentBody, Does.Not.Contain("](https://evil.example)"));
            Assert.That(github.CommentBody, Does.Not.Contain('‮'));
        });
    }

    private static JsonElement MetadataJson(string metadataJson)
    {
        using var doc = JsonDocument.Parse(metadataJson);
        return doc.RootElement.Clone();
    }

    private PrReviewRunNotifier CriarNotifier(PrReviewGitHubStub github) =>
        new(_db, _config, _artifacts,
            new GitHubService(new StubFactory(github), _config),
            NullLogger<PrReviewRunNotifier>.Instance);

    private async Task SeedPrReviewRunAsync(
        string runId, long createdAt, string deliveryId = "d1",
        string deliveryKey = "delivery-1", bool securityReview = false)
    {
        if (!await _db.Users.AnyAsync(u => u.Id == "u1"))
        {
            _db.Users.Add(new User
            {
                Id = "u1", Name = "Reviewer", Email = "r@test.local",
                Role = "user", CreatedAt = createdAt, UpdatedAt = createdAt,
            });
            _db.Chats.Add(new Chat
            {
                Id = "c1", UserId = "u1", Title = "review",
                CreatedAt = createdAt, UpdatedAt = createdAt,
            });
            _db.AutomationHooks.Add(new AutomationHook
            {
                Id = "h1", UserId = "u1", ChatId = "c1", Name = "review",
                Provider = "github", RepoSlug = "o/r", Pipeline = "pr-review",
                ModelId = "openai:gpt-test", CreatedAt = createdAt,
            });
        }
        _db.AutomationHookDeliveries.Add(new AutomationHookDelivery
        {
            Id = deliveryId, HookId = "h1", DeliveryKey = deliveryKey,
            EventType = "pull_request", ReceivedAt = createdAt,
            Status = "accepted", RunId = runId,
        });
        _db.ChatRuns.Add(new ChatRun
        {
            Id = runId, ChatId = "c1", UserId = "u1", Model = "openai:gpt-test",
            Status = ChatRunStatus.Completed, RequestJson = "{}", CreatedAt = createdAt,
        });
        await _db.SaveChangesAsync();
        await _config.SetAsync($"r:{runId}:prreview", $$"""
            {"action":"opened","repo":"o/r","number":7,
             "headSha":"abcdef0","baseSha":"123abcf","headRef":"feature/x",
             "baseRef":"main","labels":["ready-for-review"],
             "dedicatedSecurity":{{securityReview.ToString().ToLowerInvariant()}}}
            """, CancellationToken.None);
    }

    private static string ValidOutput(string title, string lens = "correctness") => $$"""
        {
          "summary": "Resumo {{title}}",
          "findings": [{
            "severity": "high", "path": "src/A.cs", "line": 42,
            "lens": "{{lens}}", "title": "{{title}}",
            "evidence": "evidence", "impact": "impact",
            "recommendation": "recommendation", "regression": true
          }],
          "coverage": "diff completo",
          "residualRisk": "residual"
        }
        """;

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler);
    }

    private sealed class PrReviewGitHubStub : HttpMessageHandler
    {
        public long? CommentId { get; set; }
        public string? CommentBody { get; set; }
        public int Posts { get; private set; }
        public int Patches { get; private set; }
        public bool FailDiff { get; init; }
        public bool ForceHundredFiles { get; init; }
        public bool FailComments { get; init; }
        public string CommentAuthor { get; init; } = "reviewer-bot";

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            string body;
            if (path.EndsWith("/files", StringComparison.Ordinal))
            {
                if (FailDiff)
                {
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    {
                        Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                    };
                }
                body = ForceHundredFiles
                    ? "[" + string.Join(",", Enumerable.Range(1, 100).Select(i =>
                        $$"""{"filename":"src/A{{i}}.cs","patch":"@@ -1 +1 @@\n-a\n+b"}""")) + "]"
                    : """[{"filename":"src/A.cs","patch":"@@ -1 +1 @@\n-a\n+b"}]""";
            }
            else if (path.EndsWith("/comments", StringComparison.Ordinal)
                && request.Method == HttpMethod.Get)
            {
                if (FailComments)
                {
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    {
                        Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                    };
                }
                body = CommentId is null ? "[]" : JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        id = CommentId.Value,
                        body = CommentBody,
                        html_url = $"https://example.test/comment/{CommentId.Value}",
                        user = new { login = CommentAuthor },
                    },
                });
            }
            else if (path.EndsWith("/comments", StringComparison.Ordinal)
                && request.Method == HttpMethod.Post)
            {
                Posts++;
                CommentId = 99;
                var raw = await request.Content!.ReadAsStringAsync(cancellationToken);
                using var posted = JsonDocument.Parse(raw);
                CommentBody = posted.RootElement.GetProperty("body").GetString();
                body = """{"id":99,"html_url":"https://example.test/comment/99"}""";
            }
            else if (path.Contains("/issues/comments/", StringComparison.Ordinal)
                && request.Method == HttpMethod.Patch)
            {
                Patches++;
                var raw = await request.Content!.ReadAsStringAsync(cancellationToken);
                using var patched = JsonDocument.Parse(raw);
                CommentBody = patched.RootElement.GetProperty("body").GetString();
                body = """{"id":99,"html_url":"https://example.test/comment/99"}""";
            }
            else if (path == "/user")
            {
                body = """{"login":"reviewer-bot"}""";
            }
            else
            {
                body = "{}";
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }
    }
}
