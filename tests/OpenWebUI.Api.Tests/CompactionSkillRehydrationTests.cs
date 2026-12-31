using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261218-skill-rehydration: skills carregadas via
/// <c>builtin:skill</c> são reidratadas dentro da mensagem de resumo após a
/// compactação, com gates e caps determinísticos — sem elevar o conteúdo ao
/// system prompt.
/// </summary>
[TestFixture]
public class CompactionSkillRehydrationTests
{
    private string _dir = null!;
    private string _dbPath = null!;
    private string _workdir = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Join(Path.GetTempPath(), $"owui-skill-rehydrate-{Guid.NewGuid():N}");
        _workdir = Path.Join(_dir, "repo");
        Directory.CreateDirectory(_workdir);
        _dbPath = Path.Join(_dir, "t.db");
    }

    [TearDown]
    public void TearDown()
    {
        SkillDiscoveryService.Invalidate(_workdir);
        try { if (Directory.Exists(_dir)) { Directory.Delete(_dir, true); } }
        catch (IOException) { /* ignore */ }
    }

    private AppDbContext NewDb()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);
        db.Database.EnsureCreated();
        return db;
    }

    private async Task<(ContextCompactionService Compaction,
            ConfigService Config, AppDbContext Db)> NewCompactionAsync()
    {
        var db = NewDb();
        db.Users.Add(new User { Id = "u1", Name = "U1", Email = "u1@t.local", Role = "user" });
        db.Chats.Add(new Chat { Id = "c1", UserId = "u1", Title = "t" });
        await db.SaveChangesAsync();
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("compaction:threshold", 10);
        await config.SetAsync("compaction:tail_messages", 2);
        var roles = new ModelRoleResolver(db, config,
            _ => Task.FromResult(new List<ModelInfo>()),
            NullLogger<ModelRoleResolver>.Instance);
        var catalog = new RemoteSkillCatalog(new EmptyHttpFactory());
        var overlay = new UserConfigOverlayService(db, config);
        var compaction = new ContextCompactionService(db, config,
            new FakeSummarizer(), roles,
            NullLogger<ContextCompactionService>.Instance,
            new CompactionDeps(
                Skills: new SkillDiscoveryService(catalog),
                RemoteSkills: catalog,
                Overlay: overlay,
                Policies: new PolicyService(db)));
        return (compaction, config, db);
    }

    private static List<ChatCompletionMessage> BuildHistoryWithSkill(params string[] skillNames)
    {
        var calls = "[" + string.Join(",", skillNames.Select((name, i) =>
            "{\"id\":\"c" + i + "\",\"type\":\"function\",\"function\":{\"name\":\"builtin_skill\",\"arguments\":\"{\\\"name\\\":\\\"" + name + "\\\"}\"}}")) + "]";
        var history = Enumerable.Range(0, 10)
            .Select(i => new ChatCompletionMessage(
                i % 2 == 0 ? "user" : "assistant", "xxxxx"))
            .ToList();
        history[1] = new ChatCompletionMessage(
            "assistant", "carregando skill", ToolCallsJson: calls);
        return history;
    }

    private async Task<List<ChatCompletionMessage>> CompactHistoryWithSkillAsync(
        ContextCompactionService compaction, params string[] skillNames)
    {
        var history = BuildHistoryWithSkill(skillNames);
        Assert.That(await compaction.MaybeCompactAsync(
            "c1", history, "m", CancellationToken.None,
            userId: "u1", workdir: _workdir), Is.True);
        return await compaction.ApplyAsync(
            "c1", history, CancellationToken.None,
            userId: "u1", workdir: _workdir);
    }

    private async Task WriteSkillAsync(
        string name, string body, bool autoinvoke = false)
    {
        var dir = Path.Join(_workdir, ".agents", "skills", name);
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Join(dir, "SKILL.md"),
            "---\nname: " + name + "\ndescription: skill de teste\n"
            + (autoinvoke ? "autoinvoke: true\n" : string.Empty)
            + "---\n" + body);
        SkillDiscoveryService.Invalidate(_workdir);
    }

    [Test]
    public async Task SkillRehydration_ComJanelaCompactada_InjetaCorpoAtual()
    {
        await WriteSkillAsync("repo-rules", "Use o padrão atual do repositório.");
        var (compaction, _, _) = await NewCompactionAsync();
        var window = await CompactHistoryWithSkillAsync(compaction, "repo-rules", "repo-rules");

        var content = window[0].Content;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(content, Does.Contain("repo-rules")
                .And.Contain("Use o padrão atual do repositório."));
            var first = content.IndexOf("Use o padrão atual do repositório.", StringComparison.Ordinal);
            Assert.That(content.IndexOf("Use o padrão atual do repositório.", first + 1, StringComparison.Ordinal),
                Is.EqualTo(-1), "dedupe case-insensitive não injeta corpo duplicado");
        }
    }

    [Test]
    public async Task SkillRehydration_SemCompactacaoValida_NaoInjeta()
    {
        await WriteSkillAsync("repo-rules", "corpo");
        var (compaction, _, _) = await NewCompactionAsync();
        var uncompacted = Enumerable.Range(0, 10)
            .Select(_ => new ChatCompletionMessage("user", "xxxxx"))
            .ToList();

        var projected = await compaction.ApplyAsync(
            "c1", uncompacted, CancellationToken.None,
            userId: "u1", workdir: _workdir);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(projected, Has.Count.EqualTo(10));
            Assert.That(string.Join("\n", projected.Select(m => m.Content)),
                Does.Not.Contain("corpo"));
        }
    }

    [Test]
    public async Task SkillRehydration_SegundaCompactacao_PreservaSkillOriginal()
    {
        await WriteSkillAsync("repo-rules", "corpo persistente");
        var (compaction, _, _) = await NewCompactionAsync();
        var history = BuildHistoryWithSkill("repo-rules");
        Assert.That(await compaction.MaybeCompactAsync(
            "c1", history, "m", CancellationToken.None,
            userId: "u1", workdir: _workdir), Is.True);
        var extended = history.Concat(Enumerable.Range(0, 8)
            .Select(i => new ChatCompletionMessage(
                i % 2 == 0 ? "user" : "assistant", "yyyyy")))
            .ToList();

        Assert.That(await compaction.MaybeCompactAsync(
            "c1", extended, "m", CancellationToken.None,
            userId: "u1", workdir: _workdir), Is.True);
        var window = await compaction.ApplyAsync(
            "c1", extended, CancellationToken.None,
            userId: "u1", workdir: _workdir);

        Assert.That(window[0].Content, Does.Contain("corpo persistente"));
    }

    [Test]
    public async Task SkillRehydration_TurnoParcialNoCutoff_PreservaCallDaSkill()
    {
        await WriteSkillAsync("repo-rules", "corpo do turno parcial");
        var (compaction, _, _) = await NewCompactionAsync();
        var history = Enumerable.Range(0, 7)
            .Select(i => new ChatCompletionMessage(
                i % 2 == 0 ? "user" : "assistant", "xxxxx"))
            .ToList();
        var calls = """[{"id":"c0","type":"function","function":{"name":"builtin_skill","arguments":"{\"name\":\"repo-rules\"}"}}]""";
        history.Add(new ChatCompletionMessage(
            "assistant", "carregando skill", ToolCallsJson: calls));
        history.Add(new ChatCompletionMessage("tool", "skill carregada", "c0"));
        history.Add(new ChatCompletionMessage("tool", "outra tool", "c1"));
        history.Add(new ChatCompletionMessage("user", "tail"));

        Assert.That(await compaction.MaybeCompactAsync(
            "c1", history, "m", CancellationToken.None,
            userId: "u1", workdir: _workdir), Is.True);
        var window = await compaction.ApplyAsync(
            "c1", history, CancellationToken.None,
            userId: "u1", workdir: _workdir);

        Assert.That(window[0].Content, Does.Contain("corpo do turno parcial"));
    }

    [Test]
    public async Task SkillRehydration_SemUsuarioEfetivo_OmitePorFailSafe()
    {
        await WriteSkillAsync("repo-rules", "corpo");
        var (compaction, _, _) = await NewCompactionAsync();
        var window = await CompactHistoryWithSkillAsync(compaction, "repo-rules");
        var withoutContext = await compaction.ApplyAsync(
            "c1", BuildHistoryWithSkill("repo-rules"), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(window[0].Content, Does.Contain("corpo"));
            Assert.That(withoutContext[0].Content, Does.Not.Contain("## Skill reidratada"));
        }
    }

    [Test]
    public async Task SkillRehydration_OcultaOuAutoinvoke_NaoInjetaPorEsteCaminho()
    {
        await WriteSkillAsync("hidden-skill", "corpo oculto");
        await WriteSkillAsync("auto-skill", "corpo auto", autoinvoke: true);
        var (compaction, config, _) = await NewCompactionAsync();
        await config.SetAsync("u:u1:skills-disabled", new List<string> { "hidden-skill" });
        var window = await CompactHistoryWithSkillAsync(
            compaction, "hidden-skill", "auto-skill");

        Assert.That(window[0].Content, Does.Not.Contain("corpo oculto")
            .And.Not.Contain("corpo auto"));
    }

    [Test]
    public async Task SkillRehydration_PolicyDenied_NaoInjeta()
    {
        await WriteSkillAsync("denied-skill", "corpo negado");
        var (compaction, _, db) = await NewCompactionAsync();
        db.AdminPolicyStatements.Add(new AdminPolicyStatement
        {
            Action = PolicyService.ActionIntegrationUse,
            Resource = "skill:denied-skill",
            Effect = "deny",
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        });
        await db.SaveChangesAsync();
        var window = await CompactHistoryWithSkillAsync(compaction, "denied-skill");

        Assert.That(window[0].Content, Does.Not.Contain("corpo negado"));
    }

    [Test]
    public async Task SkillRehydration_AplicaCapsDeterministicos()
    {
        await WriteSkillAsync("skill-1", new string('a', 2_100));
        await WriteSkillAsync("skill-2", "corpo 2");
        await WriteSkillAsync("skill-3", "corpo 3");
        await WriteSkillAsync("skill-4", "corpo 4");
        var (compaction, _, _) = await NewCompactionAsync();
        var window = await CompactHistoryWithSkillAsync(
            compaction, "skill-1", "skill-2", "skill-3", "skill-4");
        var summary = window[0].Content;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary, Does.Contain("skill-1"));
            Assert.That(summary, Does.Contain("skill-2"));
            Assert.That(summary, Does.Contain("skill-3"));
            Assert.That(summary, Does.Not.Contain("skill-4"));
            Assert.That(summary, Does.Contain("truncada"));
            Assert.That(summary, Has.Length.LessThanOrEqualTo(5_500));
        }
    }

    [Test]
    public void CompactionDeps_DI_PreencheDependenciasOpcionaisRegistradas()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new SkillDiscoveryService());
        services.AddScoped<CompactionDeps>();
        using var provider = services.BuildServiceProvider();

        var deps = provider.GetRequiredService<CompactionDeps>();

        Assert.That(deps.Skills, Is.Not.Null);
    }

    private sealed class FakeSummarizer : IContextSummarizer
    {
        public Task<ContextSummary?> SummarizeAsync(
            string model, string transcript, string? userId, CancellationToken ct,
            string? promptOverride = null, string? contextAppend = null) =>
            Task.FromResult<ContextSummary?>(
                new ContextSummary("RESUMO", [], [], []));
    }

    private sealed class EmptyHttpFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(new EmptyHandler());
    }

    private sealed class EmptyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
    }
}
