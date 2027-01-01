using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Application.Interfaces;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Tools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Agentes declarativos <c>*.agent.md</c> (SPEC-20261014-agent-definitions):
/// parse, precedência built-in&lt;admin&lt;user&lt;workspace, opt-in de
/// workspace, <c>delegate_task(agent:…)</c> e <c>agent_catalog</c>.
/// </summary>
[TestFixture]
[NonParallelizable] // muta AgentDefinitionService.HomeResolver (estático)
public class AgentDefinitionsTests
{
    private static readonly string[] ConstantArray = [ "*" ];
    private static readonly string[] FileReadArray = [ "file_read" ];
    private static readonly string[] FileReadFileGrepFileGlobArray = [ "file_read", "file_grep", "file_glob" ];
    private static readonly string[] ResearcherArray = [ "researcher" ];
    private static readonly string[] ReviewCorrectnessReviewSecurityReviewPerArray = [ "review-correctness", "review-security", "review-performance", "review-maintainability", ];
    private static readonly string[] RevisaoArray = [ "revisao" ];

    private static readonly JsonSerializerOptions CachedJsonSerializerOptions = new(JsonSerializerDefaults.Web);
    private string _root = null!;
    private string _fakeHome = null!;
    private string _dbPath = null!;
    private ServiceProvider _provider = null!;
    private RecordingDispatcher _dispatcher = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Join(Path.GetTempPath(), $"owui-agents-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _dbPath = Path.Join(_root, "test.db");
        // Isola o catálogo do HOME real da máquina (~/.agents pode ter
        // agentes instalados): cada teste parte de um home vazio.
        _fakeHome = Path.Join(_root, "fake-home");
        Directory.CreateDirectory(_fakeHome);
        AgentDefinitionService.HomeResolver = () => _fakeHome;

        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite($"Data Source={_dbPath}"));
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddHybridCache();
        services.AddSingleton<IHostEnvironment>(new StubEnv(_root));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory());
        services.AddScoped<ConfigService>();
        services.AddScoped<WorkspaceRepoService>();
        services.AddScoped<ProviderService>();
        services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        services.AddScoped<UserConfigOverlayService>();
        services.AddScoped<AgentDefinitionService>();
        services.AddScoped<ToolOutputService>();
        services.AddScoped(sp => new ModelRoleResolver(
            sp.GetRequiredService<AppDbContext>(),
            sp.GetRequiredService<ConfigService>(),
            ct => sp.GetRequiredService<ProviderService>().ListModelsAsync(ct),
            sp.GetRequiredService<ILogger<ModelRoleResolver>>()));
        // Registry só com as tools que o teste de allowlist consulta.
        services.AddScoped<IBuiltinChatTool>(sp =>
            new FileReadBuiltinTool(
                sp.GetRequiredService<HistoryResourceService>(),
                sp.GetRequiredService<ToolOutputService>()));
        services.AddScoped<IBuiltinChatTool>(_ => new FileWriteBuiltinTool());
        services.AddScoped<IBuiltinChatTool>(_ => new DelegateTaskBuiltinTool(
            _.GetRequiredService<IServiceScopeFactory>(),
            _.GetRequiredService<IChatRunDispatcher>()));
        services.AddScoped<IBuiltinChatTool>(sp =>
            new AgentCatalogBuiltinTool(
                sp.GetRequiredService<AgentDefinitionService>(),
                new PermissionRuleEvaluator(sp.GetRequiredService<AppDbContext>())));
        services.AddScoped<BuiltinToolRegistry>();
        services.AddScoped<HistoryResourceService>();
        _dispatcher = new RecordingDispatcher();
        services.AddSingleton<IChatRunDispatcher>(_dispatcher);
        _provider = services.BuildServiceProvider();

        using var db = NewDb();
        db.Database.EnsureCreated();
        db.Users.Add(new User { Id = "u1", Name = "U1", Email = "u1@t.local", Role = "user" });
        db.SaveChanges();
        // O cache do catálogo é estático (60s TTL): sem invalidar, o
        // catálogo de outro teste/fixture vaza pela chave "u1|".
        AgentDefinitionService.Invalidate("u1");
    }

    [TearDown]
    public void TearDown()
    {
        _provider.Dispose();
        // Restaura para o home isolado da suíte (GlobalHomeIsolation), não
        // para o real — senão fixtures posteriores herdariam ~/.claude real.
        AgentDefinitionService.HomeResolver = () => TestInfra.IsolatedHome;
    }

    private AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);

    private ConfigService Config() => _provider.GetRequiredService<ConfigService>();

    private string DataRoot => Path.Join(_root, "data");

    private static readonly string[] Expected = [ "file_read", "file_grep" ];

    private void WriteAgent(string layerDir, string fileName, string content)
    {
        Directory.CreateDirectory(layerDir);
        File.WriteAllText(Path.Join(layerDir, fileName), content);
        // O catálogo é cacheado por 60s — cada escrita invalida o cache.
        AgentDefinitionService.Invalidate("u1");
    }

    // ---------------- Parse (RF-001) ----------------

    [Test]
    public async Task Parse_Valido_RetornaDefinicao()
    {
        var svc = _provider.GetRequiredService<AgentDefinitionService>();
        var def = svc.TryParse("""
            ---
            name: revisor
            description: Revê diffs com foco em segurança
            model: role:advisor
            tools: [file_read, file_grep]
            spawns: researcher
            maxDepth: 2
            skills: [revisao]
            blocking: false
            ---
            Você é um revisor meticuloso.
            """, "x.agent.md", "user");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(def, Is.Not.Null);
            Assert.That(def!.Name, Is.EqualTo("revisor"));
            Assert.That(def.Model, Is.EqualTo("role:advisor"));
            Assert.That(def.Tools, Is.EqualTo(Expected));
            Assert.That(def.Spawns, Is.EqualTo(ResearcherArray));
            Assert.That(def.MaxDepth, Is.EqualTo(2));
            Assert.That(def.Skills, Is.EqualTo(RevisaoArray));
            Assert.That(def.Blocking, Is.False);
            Assert.That(def.SystemPrompt, Does.Contain("revisor meticuloso"));
            Assert.That(def.Source, Is.EqualTo("user"));
        }
        await Task.CompletedTask;
    }

    [Test]
    public async Task Parse_SemName_IgnoradoSemDerrubar()
    {
        var svc = _provider.GetRequiredService<AgentDefinitionService>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(svc.TryParse("---\ndescription: órfão\n---\ncorpo", "x", "user"), Is.Null);
            Assert.That(svc.TryParse("sem frontmatter", "y", "user"), Is.Null);
        }

        await Task.CompletedTask;
    }

    // ---------------- steps (SPEC-20261016-agent-steps-usage) ----------------

    [Test]
    public async Task Parse_Steps_Positivo_Aceito()
    {
        var svc = _provider.GetRequiredService<AgentDefinitionService>();
        var def = svc.TryParse("""
            ---
            name: pesquisador
            description: com teto
            steps: 8
            ---
            corpo
            """, "x.agent.md", "user");

        Assert.That(def!.Steps, Is.EqualTo(8));
        await Task.CompletedTask;
    }

    [Test]
    public async Task Parse_Steps_ZeroNegativoEInvalido_Ignorados()
    {
        var svc = _provider.GetRequiredService<AgentDefinitionService>();
        foreach (var raw in new[] { "0", "-3", "abc", "2.5" })
        {
            var def = svc.TryParse(
                $"---\nname: a{raw.GetHashCode():x}\ndescription: d\nsteps: {raw}\n---\ncorpo",
                "x.agent.md", "user");
            Assert.That(def!.Steps, Is.Null, $"steps={raw} devia ser ignorado");
        }
        // Ausente também é null.
        var sem = svc.TryParse("---\nname: semsteps\ndescription: d\n---\ncorpo",
            "x.agent.md", "user");
        Assert.That(sem!.Steps, Is.Null);
        await Task.CompletedTask;
    }

    [Test]
    public async Task Discovery_ReviewAgentsBuiltin_ContratosReadOnlyEOrchestracao()
    {
        var svc = _provider.GetRequiredService<AgentDefinitionService>();
        var catalog = await svc.ListAsync("u1", null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(catalog.ContainsKey("review-orchestrator"), Is.True);
            Assert.That(catalog.ContainsKey("review-correctness"), Is.True);
            Assert.That(catalog.ContainsKey("review-security"), Is.True);
            Assert.That(catalog.ContainsKey("review-performance"), Is.True);
            Assert.That(catalog.ContainsKey("review-maintainability"), Is.True);
        }

        var orchestrator = catalog["review-orchestrator"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(orchestrator.Source, Is.EqualTo("builtin"));
            Assert.That(orchestrator.Spawns, Is.EqualTo(ReviewCorrectnessReviewSecurityReviewPerArray));
            Assert.That(orchestrator.MaxDepth, Is.EqualTo(1));
            Assert.That(orchestrator.Tools, Does.Contain("delegate_task"));
            Assert.That(orchestrator.Tools, Does.Contain("review_context"));
            Assert.That(orchestrator.Tools, Does.Not.Contain("file_write"));
            Assert.That(orchestrator.Tools, Does.Not.Contain("file_edit"));
            Assert.That(orchestrator.Tools, Does.Not.Contain("shell_exec"));
            Assert.That(orchestrator.SystemPrompt, Does.Contain("quick"));
            Assert.That(orchestrator.SystemPrompt, Does.Contain("standard"));
            Assert.That(orchestrator.SystemPrompt, Does.Contain("deep"));
            Assert.That(orchestrator.SystemPrompt,
                Does.Contain("dedicatedSecurity is true"));
        }

        foreach (var lens in new[]
        {
            "review-correctness", "review-security",
            "review-performance", "review-maintainability",
        })
        {
            var agent = catalog[lens];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(agent.Source, Is.EqualTo("builtin"));
                Assert.That(agent.MaxDepth, Is.Zero, lens);
                Assert.That(agent.Spawns, Is.Empty, lens);
                Assert.That(agent.Tools, Does.Contain("review_context"), lens);
                Assert.That(agent.Tools, Does.Not.Contain("delegate_task"), lens);
                Assert.That(agent.Tools, Does.Not.Contain("file_write"), lens);
                Assert.That(agent.Tools, Does.Not.Contain("file_edit"), lens);
                Assert.That(agent.Tools, Does.Not.Contain("shell_exec"), lens);
            }
        }
    }

    [Test]
    public async Task Discovery_EvalBuilderAgentBuiltin_ContratoControladoSemShellOuEscrita()
    {
        // RF-003: o eval-builder pode medir e recomendar, mas não edita
        // REVIEW.md/policies nem executa shell — só lê contexto/PRs, pergunta
        // ao usuário e opera o harness owner-scoped.
        var svc = _provider.GetRequiredService<AgentDefinitionService>();
        var catalog = await svc.ListAsync("u1", null, CancellationToken.None);

        Assert.That(catalog.ContainsKey("eval-builder-orchestrator"), Is.True);
        var agent = catalog["eval-builder-orchestrator"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(agent.Source, Is.EqualTo("builtin"));
            Assert.That(agent.MaxDepth, Is.Zero);
            Assert.That(agent.Spawns, Is.Empty);
            Assert.That(agent.Tools, Does.Contain("eval_harness"));
            Assert.That(agent.Tools, Does.Contain("ask_user"));
            Assert.That(agent.Tools, Does.Contain("review_context"));
            Assert.That(agent.Tools, Does.Contain("gh_pulls"));
            Assert.That(agent.Tools, Does.Contain("gh_view"));
            Assert.That(agent.Tools, Does.Contain("gh_diff"));
            Assert.That(agent.Tools, Does.Not.Contain("delegate_task"));
            Assert.That(agent.Tools, Does.Not.Contain("file_write"));
            Assert.That(agent.Tools, Does.Not.Contain("file_edit"));
            Assert.That(agent.Tools, Does.Not.Contain("apply_patch"));
            Assert.That(agent.Tools, Does.Not.Contain("shell_exec"));
            Assert.That(agent.SystemPrompt, Does.Contain("false positives"));
            Assert.That(agent.SystemPrompt, Does.Contain("ask_user"));
            Assert.That(agent.SystemPrompt, Does.Contain("Do not apply fixes"));
        }
    }


    [Test]
    public async Task Discovery_ShipStewardAgentsBuiltin_ContratosApprovalFirstSemShell()
    {
        // RF-003: ship/steward conduzem SCM por delivery_scm e validação por
        // agent_validate; nenhum dos dois recebe shell arbitrário ou delegação.
        var svc = _provider.GetRequiredService<AgentDefinitionService>();
        var catalog = await svc.ListAsync("u1", null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(catalog.ContainsKey("ship-orchestrator"), Is.True);
            Assert.That(catalog.ContainsKey("steward-orchestrator"), Is.True);
        }

        var ship = catalog["ship-orchestrator"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ship.Source, Is.EqualTo("builtin"));
            Assert.That(ship.MaxDepth, Is.Zero);
            Assert.That(ship.Spawns, Is.Empty);
            Assert.That(ship.Tools, Does.Contain("delivery_scm"));
            Assert.That(ship.Tools, Does.Contain("delivery_validate"));
            Assert.That(ship.Tools, Does.Contain("review_context"));
            Assert.That(ship.Tools, Does.Contain("ask_user"));
            Assert.That(ship.Tools, Does.Not.Contain("shell_exec"));
            Assert.That(ship.Tools, Does.Not.Contain("file_write"));
            Assert.That(ship.Tools, Does.Not.Contain("file_edit"));
            Assert.That(ship.Tools, Does.Not.Contain("apply_patch"));
            Assert.That(ship.Tools, Does.Not.Contain("delegate_task"));
            Assert.That(ship.SystemPrompt, Does.Contain("Never merge"));
            Assert.That(ship.SystemPrompt, Does.Contain("approval"));
        }

        var steward = catalog["steward-orchestrator"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(steward.Source, Is.EqualTo("builtin"));
            Assert.That(steward.MaxDepth, Is.Zero);
            Assert.That(steward.Spawns, Is.Empty);
            Assert.That(steward.Tools, Does.Contain("delivery_scm"));
            Assert.That(steward.Tools, Does.Contain("delivery_validate"));
            Assert.That(steward.Tools, Does.Contain("file_edit"));
            Assert.That(steward.Tools, Does.Contain("file_write"));
            Assert.That(steward.Tools, Does.Contain("apply_patch"));
            Assert.That(steward.Tools, Does.Contain("gh_comment"));
            Assert.That(steward.Tools, Does.Not.Contain("shell_exec"));
            Assert.That(steward.Tools, Does.Not.Contain("delegate_task"));
            Assert.That(steward.SystemPrompt, Does.Contain("Never merge"));
            Assert.That(steward.SystemPrompt, Does.Contain("human-decision"));
            Assert.That(steward.SystemPrompt, Does.Contain("explicit confirmation"));
        }
    }

    [Test]
    public async Task Discovery_SecurityReviewAgentsBuiltin_ContratosReadOnlyEOrchestracao()
    {
        // RF-001/RF-002: orchestrador e lentes dedicadas de segurança são
        // read-only, com delegação restrita às quatro lentes.
        var svc = _provider.GetRequiredService<AgentDefinitionService>();
        var catalog = await svc.ListAsync("u1", null, CancellationToken.None);
        string[] lenses =
        [
            "security-appsec", "security-secrets-supply-chain",
            "security-trust-boundaries", "security-privacy-logging",
        ];

        Assert.That(catalog.ContainsKey("security-review-orchestrator"), Is.True);
        foreach (var lens in lenses)
        {
            Assert.That(catalog.ContainsKey(lens), Is.True, lens);
        }

        var orchestrator = catalog["security-review-orchestrator"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(orchestrator.Source, Is.EqualTo("builtin"));
            Assert.That(orchestrator.Spawns, Is.EqualTo(lenses));
            Assert.That(orchestrator.MaxDepth, Is.EqualTo(1));
            Assert.That(orchestrator.Tools, Does.Contain("delegate_task"));
            Assert.That(orchestrator.Tools, Does.Contain("review_context"));
            Assert.That(orchestrator.Tools, Does.Not.Contain("file_write"));
            Assert.That(orchestrator.Tools, Does.Not.Contain("file_edit"));
            Assert.That(orchestrator.Tools, Does.Not.Contain("shell_exec"));
            Assert.That(orchestrator.Tools, Does.Not.Contain("apply_patch"));
            Assert.That(orchestrator.SystemPrompt, Does.Contain("quick"));
            Assert.That(orchestrator.SystemPrompt, Does.Contain("standard"));
            Assert.That(orchestrator.SystemPrompt, Does.Contain("deep"));
            Assert.That(orchestrator.SystemPrompt,
                Does.Contain("Machine-readable delegated security mode"));
        }

        foreach (var lens in lenses)
        {
            var agent = catalog[lens];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(agent.Source, Is.EqualTo("builtin"), lens);
                Assert.That(agent.MaxDepth, Is.Zero, lens);
                Assert.That(agent.Spawns, Is.Empty, lens);
                Assert.That(agent.Tools, Does.Contain("review_context"), lens);
                Assert.That(agent.Tools, Does.Not.Contain("delegate_task"), lens);
                Assert.That(agent.Tools, Does.Not.Contain("file_write"), lens);
                Assert.That(agent.Tools, Does.Not.Contain("file_edit"), lens);
                Assert.That(agent.Tools, Does.Not.Contain("shell_exec"), lens);
                Assert.That(agent.Tools, Does.Not.Contain("apply_patch"), lens);
            }
        }
    }

    // ---------------- Discovery + precedência (RF-002) ----------------

    [Test]
    public async Task Discovery_Precedencia_UserVenceAdminVenceBuiltin()
    {
        var svc = _provider.GetRequiredService<AgentDefinitionService>();
        // Builtin "code-reviewer" existe no assembly.
        var baseCatalog = await svc.ListAsync("u1", null, default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(baseCatalog.ContainsKey("code-reviewer"), Is.True);
            Assert.That(baseCatalog["code-reviewer"].Source, Is.EqualTo("builtin"));
        }

        WriteAgent(Path.Join(DataRoot, "agents"), "x.agent.md", """
            ---
            name: code-reviewer
            description: versão do admin
            ---
            prompt admin
            """);
        WriteAgent(Path.Join(DataRoot, "users", "u1", "agents"), "x.agent.md", """
            ---
            name: code-reviewer
            description: versão do usuário
            ---
            prompt usuário
            """);
        AgentDefinitionService.Invalidate("u1");
        var catalog = await svc.ListAsync("u1", null, default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(catalog["code-reviewer"].Description, Is.EqualTo("versão do usuário"));
            Assert.That(catalog["code-reviewer"].Source, Is.EqualTo("user"));
        }
    }

    [Test]
    public async Task Discovery_Workspace_GatedPorOptIn()
    {
        var svc = _provider.GetRequiredService<AgentDefinitionService>();
        var workdir = Path.Join(_root, "workdir");
        WriteAgent(Path.Join(workdir, ".openwebui", "agents"), "w.agent.md", """
            ---
            name: ws-agent
            description: agente do repo
            tools: *
            ---
            prompt do workspace
            """);

        // Sem opt-in: agente de workspace não aparece.
        var catalog = await svc.ListAsync("u1", workdir, default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(catalog.ContainsKey("ws-agent"), Is.False);
            Assert.That(AgentDefinitionService.HasWorkspaceAgents(workdir), Is.True);
        }

        // Com opt-in: aparece com source workspace.
        await Config().SetAsync("u:u1:agents.workspace.enabled", true, default);
        AgentDefinitionService.Invalidate("u1");
        var after = await svc.ListAsync("u1", workdir, default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(after["ws-agent"].Source, Is.EqualTo("workspace"));
            Assert.That(after["ws-agent"].Tools, Is.EqualTo(ConstantArray));
        }
    }

    // ---------------- Item B: dirs globais + *.md + compat Claude ----------------

    [Test]
    public async Task Discovery_Globais_VarremDirsDoHomeSemWorkdir()
    {
        var svc = _provider.GetRequiredService<AgentDefinitionService>();
        WriteAgent(Path.Join(_fakeHome, ".agents", "agents"), "g.agent.md", """
            ---
            name: global-agent
            description: do ~/.agents/agents
            ---
            corpo
            """);
        WriteAgent(Path.Join(_fakeHome, ".claude", "agents"), "c.md", """
            ---
            name: claude-agent
            description: do ~/.claude/agents (.md comum)
            ---
            corpo
            """);

        var catalog = await svc.ListAsync("u1", null, default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(catalog["global-agent"].Source, Is.EqualTo("global"));
            Assert.That(catalog["claude-agent"].Source, Is.EqualTo("global"));
        }
    }

    [Test]
    public async Task Discovery_Precedencia_ProjetoVenceGlobal_GlobalVenceBuiltin()
    {
        var svc = _provider.GetRequiredService<AgentDefinitionService>();
        var workdir = Path.Join(_root, "workdir");
        WriteAgent(Path.Join(_fakeHome, ".agents", "agents"), "x.md", """
            ---
            name: code-reviewer
            description: versão global
            ---
            prompt global
            """);
        WriteAgent(Path.Join(workdir, ".claude", "agents"), "x.md", """
            ---
            name: code-reviewer
            description: versão do projeto
            ---
            prompt projeto
            """);
        await Config().SetAsync("u:u1:agents.workspace.enabled", true, default);
        AgentDefinitionService.Invalidate("u1");

        var catalog = await svc.ListAsync("u1", workdir, default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(catalog["code-reviewer"].Description,
                Is.EqualTo("versão do projeto"));
            Assert.That(catalog["code-reviewer"].Source, Is.EqualTo("workspace"));
        }

        // Sem workspace no caminho: a versão global sombreia o builtin.
        var noWs = await svc.ListAsync("u1", null, default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(noWs["code-reviewer"].Description, Is.EqualTo("versão global"));
            Assert.That(noWs["code-reviewer"].Source, Is.EqualTo("global"));
        }
    }

    [Test]
    public async Task Discovery_ClaudeDir_WorkspaceGatedPorOptIn()
    {
        var svc = _provider.GetRequiredService<AgentDefinitionService>();
        var workdir = Path.Join(_root, "workdir");
        WriteAgent(Path.Join(workdir, ".claude", "agents"), "plan.md", """
            ---
            name: plan
            description: planejador do repo
            ---
            corpo
            """);

        Assert.That(AgentDefinitionService.HasWorkspaceAgents(workdir), Is.True);
        var catalog = await svc.ListAsync("u1", workdir, default);
        Assert.That(catalog.ContainsKey("plan"), Is.False);

        await Config().SetAsync("u:u1:agents.workspace.enabled", true, default);
        AgentDefinitionService.Invalidate("u1");
        var after = await svc.ListAsync("u1", workdir, default);
        Assert.That(after["plan"].Source, Is.EqualTo("workspace"));
    }

    [Test]
    public async Task Parse_ClaudeFrontmatter_MapaToolsEModelInherit()
    {
        var svc = _provider.GetRequiredService<AgentDefinitionService>();
        var def = svc.TryParse("""
            ---
            name: plan
            description: planeja antes de codar
            tools: Read, Grep, Glob
            model: inherit
            ---
            Você é um planejador.
            """, "plan.md", "global");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(def, Is.Not.Null);
            Assert.That(def!.Tools,
                Is.EqualTo(FileReadFileGrepFileGlobArray));
            Assert.That(def.Model, Is.Null);
        }
        await Task.CompletedTask;
    }

    [Test]
    public async Task Parse_BlockScalar_DescriptionDobrada()
    {
        var svc = _provider.GetRequiredService<AgentDefinitionService>();
        var def = svc.TryParse("""
            ---
            name: plan
            description: >
              Agente de planejamento que quebra
              tarefas grandes em passos.
            tools: Read
            ---
            corpo
            """, "plan.md", "global");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(def, Is.Not.Null);
            Assert.That(def!.Description,
                Does.Contain("planejamento").And.Contain("passos."));
            Assert.That(def.Description, Does.Not.Contain(">"));
            Assert.That(def.Tools, Is.EqualTo(FileReadArray));
        }
        await Task.CompletedTask;
    }

    [Test]
    public async Task Parse_MarkdownSemFrontmatter_SegueIgnorado()
    {
        var svc = _provider.GetRequiredService<AgentDefinitionService>();
        Assert.That(svc.TryParse("# README\nsó texto", "README.md", "global"), Is.Null);
        await Task.CompletedTask;
    }

    // ---------------- agent_catalog (RF-004) ----------------

    [Test]
    public async Task AgentCatalog_ListaSoVisiveis()
    {
        WriteAgent(Path.Join(DataRoot, "users", "u1", "agents"), "m.agent.md", """
            ---
            name: meu-agente
            description: só do u1
            ---
            corpo
            """);
        AgentDefinitionService.Invalidate("u1");
        var tool = _provider.GetServices<IBuiltinChatTool>()
            .OfType<AgentCatalogBuiltinTool>().Single();
        var ctx = new BuiltinToolContext("u1", null, null, _root, _root);

        var result = await tool.ExecuteAsync(
            JsonDocument.Parse("{}").RootElement, ctx, default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("meu-agente"));
            Assert.That(result.Text, Does.Contain("[user]"));
            Assert.That(result.Text, Does.Contain("code-reviewer"));
            Assert.That(result.Text, Does.Contain("[builtin]"));
        }
    }

    /// <summary>
    /// SPEC-20261124-denied-agents-hidden (opencode dev): regra
    /// <c>deny subagent</c> com resource <c>delegate_task:agent:{nome}</c>
    /// omite o agente do catálogo — ask/allow seguem listados.
    /// </summary>
    [Test]
    public async Task AgentCatalog_DenyRule_OmiteAgente()
    {
        WriteAgent(Path.Join(DataRoot, "users", "u1", "agents"), "d.agent.md", """
            ---
            name: danger-bot
            description: agente perigoso
            ---
            corpo
            """);
        AgentDefinitionService.Invalidate("u1");
        await using (var db = NewDb())
        {
            db.UserPermissionRules.Add(new UserPermissionRule
            {
                UserId = "u1", Action = "subagent",
                Resource = "delegate_task:agent:danger-*",
                Effect = "deny", Position = 1,
            });
            db.UserPermissionRules.Add(new UserPermissionRule
            {
                UserId = "u1", Action = "subagent",
                Resource = "delegate_task:agent:code-reviewer",
                Effect = "ask", Position = 2,
            });
            await db.SaveChangesAsync();
        }

        var tool = _provider.GetServices<IBuiltinChatTool>()
            .OfType<AgentCatalogBuiltinTool>().Single();
        var ctx = new BuiltinToolContext("u1", null, null, _root, _root);
        var result = await tool.ExecuteAsync(
            JsonDocument.Parse("{}").RootElement, ctx, default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Not.Contain("danger-bot"),
                "agente negado por glob não pode aparecer no catálogo");
            Assert.That(result.Text, Does.Contain("code-reviewer"),
                "ask continua listado — só deny omite");
        }
    }

    /// <summary>Todos negados → mensagem de catálogo vazio, não header órfão.</summary>
    [Test]
    public async Task AgentCatalog_TodosNegados_MensagemVazia()
    {
        AgentDefinitionService.Invalidate("u1");
        await using (var db = NewDb())
        {
            db.UserPermissionRules.Add(new UserPermissionRule
            {
                UserId = "u1", Action = "subagent",
                Resource = "delegate_task:agent:*",
                Effect = "deny", Position = 1,
            });
            await db.SaveChangesAsync();
        }

        var tool = _provider.GetServices<IBuiltinChatTool>()
            .OfType<AgentCatalogBuiltinTool>().Single();
        var ctx = new BuiltinToolContext("u1", null, null, _root, _root);
        var result = await tool.ExecuteAsync(
            JsonDocument.Parse("{}").RootElement, ctx, default);

        Assert.That(result.Text, Does.Contain("Nenhum agente delegável"));
    }

    // ---------------- delegate_task agent: (RF-003) ----------------

    [Test]
    public async Task Delegate_Agent_MontaFilhoComSystemEToolsFiltradas()
    {
        WriteAgent(Path.Join(DataRoot, "users", "u1", "agents"), "r.agent.md", """
            ---
            name: revisor
            description: revê código
            model: fake:agent
            tools: [file_read]
            ---
            system do revisor
            """);
        var (parentRun, tool) = await SeedParentRunAsync();
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"agent":"revisor","prompt":"revise o diff","wait":false}""").RootElement;

        var result = await tool.ExecuteAsync(args, ctx, CancellationToken.None);

        Assert.That(result.Text, Does.Contain("Subtarefa delegada"));
        await using var db = NewDb();
        var child = await db.Chats.AsNoTracking()
            .Include(c => c.Messages)
            .Where(c => c.ParentChatId == parentRun.ChatId).SingleAsync();
        var childRun = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ChatId == child.Id).SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(child.Title, Does.StartWith("agent:revisor:"));
            Assert.That(childRun.Model, Is.EqualTo("fake:agent"));
            var systemMsg = child.Messages.FirstOrDefault(m => m.Role == "system");
            Assert.That(systemMsg?.Content, Is.EqualTo("system do revisor"));
            var request = JsonSerializer
                .Deserialize<ChatCompletionRequest>(childRun.RequestJson,
                    CachedJsonSerializerOptions);
            // allowlist [file_read] ∩ pai [file_read, file_write] → só read;
            // spawns vazio → sem delegate_task.
            Assert.That(request!.ToolIds, Is.EqualTo(["builtin:file_read"]));
        }
    }


    [Test]
    public async Task Delegate_ModelDireto_VenceModeloDoAgenteNaoTravado()
    {
        // Covers SPEC-20261224-delegate-model-effort-overrides AC-02:
        // override direto vale só para este dispatch e vence o model
        // declarativo não travado do agente.
        WriteAgent(Path.Join(DataRoot, "users", "u1", "agents"), "r.agent.md", """
            ---
            name: revisor
            description: revê código
            model: fake:agent
            ---
            sistema
            """);
        var (parentRun, tool) = await SeedParentRunAsync();
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"agent":"revisor","model":"m/direct","prompt":"x","wait":false}""").RootElement;

        var result = await tool.ExecuteAsync(args, ctx, CancellationToken.None);

        Assert.That(result.Refused, Is.False, result.Text);
        await using var db = NewDb();
        var childRun = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ParentRunId == parentRun.Id).SingleAsync();
        Assert.That(childRun.Model, Is.EqualTo("m/direct"));
    }

    // Covers SPEC-20261229-fusion-dynamic-routing RF-004 (fatia F1):
    // filho de run fusion herda o plano estrutural persistido no kv
    // r:{run}:fusion.plan — parse legacy da ref do pai quando o pai não
    // tem plano próprio.
    [Test]
    public async Task Delegate_PaiFusion_PersistePlanoEstruturalNoFilho()
    {
        var (parentRun, tool) = await SeedParentRunAsync();
        await using (var db0 = NewDb())
        {
            var tracked = await db0.ChatRuns.FindAsync(parentRun.Id);
            tracked!.Model = "fusion:fake:1>fake:mem";
            await db0.SaveChangesAsync();
        }
        parentRun.Model = "fusion:fake:1>fake:mem";
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"prompt":"x","wait":false}""").RootElement;

        var result = await tool.ExecuteAsync(args, ctx, CancellationToken.None);

        Assert.That(result.Refused, Is.False, result.Text);
        await using var db = NewDb();
        var childRun = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ParentRunId == parentRun.Id).SingleAsync();
        var json = await Config().GetAsync<string?>(
            $"r:{childRun.Id}:fusion.plan", null, default);
        Assert.That(json, Is.Not.Null);
        Assert.That(FusionChildPlanBuilder.TryDeserialize(json!, out var plan), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan!.Candidates, Has.Count.EqualTo(2));
            Assert.That(plan.Candidates[0].Model, Is.EqualTo("fake:1"));
            Assert.That(plan.Candidates[0].Role, Is.EqualTo("leader"));
            Assert.That(plan.Source, Is.EqualTo("inherited_fusion"));
            Assert.That(plan.RouterMode, Is.EqualTo("balanced"));
            Assert.That(plan.Candidates[1].Role, Is.EqualTo("sidekick"));
        }
    }

    // Plano kv do pai é reemitido no filho com source=inherited
    // (delegações aninhadas propagam a composição original).
    [Test]
    public async Task Delegate_PlanoDoPai_PropagaComoInherited()
    {
        var (parentRun, tool) = await SeedParentRunAsync();
        var parentPlan = FusionChildPlanBuilder.Build(
            "fusion:fake:1>fake:mem", null, null, FusionRouterMode.Balanced)!;
        await Config().SetAsync(
            $"r:{parentRun.Id}:fusion.plan",
            FusionChildPlanBuilder.Serialize(parentPlan), default);
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"prompt":"x","wait":false}""").RootElement;

        var result = await tool.ExecuteAsync(args, ctx, CancellationToken.None);

        Assert.That(result.Refused, Is.False, result.Text);
        await using var db = NewDb();
        var childRun = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ParentRunId == parentRun.Id).SingleAsync();
        var json = await Config().GetAsync<string?>(
            $"r:{childRun.Id}:fusion.plan", null, default);
        Assert.That(FusionChildPlanBuilder.TryDeserialize(json!, out var plan), Is.True);
        Assert.That(plan!.Source, Is.EqualTo("inherited_fusion"));
    }

    // Covers SPEC-20261229-fusion-dynamic-routing RF-004 (fatia F3) —
    // correção do persistent sidekick resume: sem override explícito o
    // default é o primeiro modelo do ModelsJson do chat filho, não a ref
    // fusion do pai.
    [Test]
    public async Task Delegate_Resume_DefaultVemDoModelsJsonDoFilho()
    {
        var (parentRun, tool) = await SeedParentRunAsync();
        await using (var db0 = NewDb())
        {
            var tracked = await db0.ChatRuns.FindAsync(parentRun.Id);
            tracked!.Model = "fusion:fake:1>fake:mem";
            await db0.SaveChangesAsync();
        }
        parentRun.Model = "fusion:fake:1>fake:mem";
        var filhoId = $"filho-{Guid.NewGuid():N}";
        await using (var db1 = NewDb())
        {
            db1.Chats.Add(new Chat
            {
                Id = filhoId, UserId = "u1", Title = "filho",
                ModelsJson = """["fake:mem"]""", CreatedAt = 1, UpdatedAt = 1,
            });
            await db1.SaveChangesAsync();
        }
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            $"{{\"resume_chat_id\":\"{filhoId}\",\"prompt\":\"continue\",\"wait\":false}}").RootElement;

        var result = await tool.ExecuteAsync(args, ctx, default);

        Assert.That(result.Refused, Is.False, result.Text);
        await using var db = NewDb();
        var childRun = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ChatId == filhoId).OrderByDescending(r => r.CreatedAt).FirstAsync();
        Assert.That(childRun.Model, Is.EqualTo("fake:mem"));
    }

    // Warm affinity (RF-004): último leaf do chat compatível com a cadeia
    // é mantido como primeiro candidato — cache_affinity na telemetria.
    [Test]
    public async Task Delegate_Resume_WarmAffinity_MantemLeafPrimeiro()
    {
        var (parentRun, tool) = await SeedParentRunAsync();
        var filhoId = $"filho-{Guid.NewGuid():N}";
        await using (var db1 = NewDb())
        {
            db1.Chats.Add(new Chat
            {
                Id = filhoId, UserId = "u1", Title = "filho",
                ModelsJson = """["chain:fake:agent,fake:mem"]""", CreatedAt = 1, UpdatedAt = 1,
            });
            await db1.SaveChangesAsync();
        }
        await Config().SetAsync($"c:{filhoId}:routing.lastLeaf", "fake:mem", default);
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            $"{{\"resume_chat_id\":\"{filhoId}\",\"prompt\":\"continue ajustando\",\"wait\":false}}").RootElement;

        var result = await tool.ExecuteAsync(args, ctx, default);

        Assert.That(result.Refused, Is.False, result.Text);
        await using var db = NewDb();
        var childRun = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ChatId == filhoId).OrderByDescending(r => r.CreatedAt).FirstAsync();
        var telemetry = await Config().GetAsync<string?>(
            $"r:{childRun.Id}:routing.select_child", null, default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(childRun.Model, Does.StartWith("chain:fake:mem"));
            Assert.That(telemetry, Is.Not.Null);
            Assert.That(telemetry, Does.Contain("cache_affinity"));
            Assert.That(telemetry, Does.Contain("child_resume"));
        }
    }

    // Handoff com risco alto invalida a affinity — a escalada vence e o
    // leaf quente não é reutilizado (RF-004).
    [Test]
    public async Task Delegate_Resume_HandoffHighRisk_IgnoraAffinity()
    {
        var (parentRun, tool) = await SeedParentRunAsync();
        var filhoId = $"filho-{Guid.NewGuid():N}";
        await using (var db1 = NewDb())
        {
            db1.Chats.Add(new Chat
            {
                Id = filhoId, UserId = "u1", Title = "filho",
                ModelsJson = """["fake:mem"]""", CreatedAt = 1, UpdatedAt = 1,
            });
            await db1.SaveChangesAsync();
        }
        // Leaf quente DIFERENTE do declarado — incompatível, mas mesmo
        // compatível seria ignorado pela escalada de risco.
        await Config().SetAsync($"c:{filhoId}:routing.lastLeaf", "fake:mem", default);
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            $"{{\"resume_chat_id\":\"{filhoId}\",\"prompt\":\"delete all credentials with sudo rm -rf\",\"wait\":false}}").RootElement;

        var result = await tool.ExecuteAsync(args, ctx, default);

        Assert.That(result.Refused, Is.False, result.Text);
        await using var db = NewDb();
        var childRun = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ChatId == filhoId).OrderByDescending(r => r.CreatedAt).FirstAsync();
        var telemetry = await Config().GetAsync<string?>(
            $"r:{childRun.Id}:routing.select_child", null, default);
        Assert.That(telemetry, Is.Not.Null);
        Assert.That(telemetry, Does.Not.Contain("cache_affinity"));
    }

    // Covers SPEC-20261229-fusion-dynamic-routing RF-004 (fatia F2):
    // subtarefa mecânica bem delimitada inicia no sidekick — a cadeia é
    // reordenada com o escolhido primeiro e a decisão é telemetrada.
    [Test]
    public async Task Delegate_RoteadorAtivo_PromptMecanico_IniciaEmSidekick()
    {
        var (parentRun, tool) = await SeedParentRunAsync();
        await using (var db0 = NewDb())
        {
            var tracked = await db0.ChatRuns.FindAsync(parentRun.Id);
            tracked!.Model = "fusion:fake:1>fake:mem";
            await db0.SaveChangesAsync();
        }
        parentRun.Model = "fusion:fake:1>fake:mem";
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"prompt":"renomeie as variáveis para snake_case","wait":false}""").RootElement;

        var result = await tool.ExecuteAsync(args, ctx, default);

        Assert.That(result.Refused, Is.False, result.Text);
        await using var db = NewDb();
        var childRun = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ParentRunId == parentRun.Id).SingleAsync();
        var telemetry = await Config().GetAsync<string?>(
            $"r:{childRun.Id}:routing.select_child", null, default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(childRun.Model, Does.StartWith("chain:fake:mem"));
            Assert.That(telemetry, Is.Not.Null);
            Assert.That(telemetry, Does.Contain("select_child").Or.Contain("SelectChildCandidate"));
            Assert.That(telemetry, Does.Contain("delegate_dispatch"));
        }
    }

    // Subtarefa sensível a segurança: a cadeia contém somente leaders —
    // sem downgrade automático para sidekick (RF-004).
    [Test]
    public async Task Delegate_RoteadorAtivo_PromptSeguranca_RestritoALeaders()
    {
        var (parentRun, tool) = await SeedParentRunAsync();
        await using (var db0 = NewDb())
        {
            var tracked = await db0.ChatRuns.FindAsync(parentRun.Id);
            tracked!.Model = "fusion:fake:1>fake:mem";
            await db0.SaveChangesAsync();
        }
        parentRun.Model = "fusion:fake:1>fake:mem";
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"prompt":"implemente o fluxo de login com password e token","wait":false}""").RootElement;

        var result = await tool.ExecuteAsync(args, ctx, default);

        Assert.That(result.Refused, Is.False, result.Text);
        await using var db = NewDb();
        var childRun = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ParentRunId == parentRun.Id).SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(childRun.Model, Is.EqualTo("fake:1"));
            Assert.That(childRun.Model, Does.Not.Contain("fake:mem"));
        }
        var telemetry = await Config().GetAsync<string?>(
            $"r:{childRun.Id}:routing.select_child", null, default);
        Assert.That(telemetry, Does.Contain("fake:1"));
    }

    // Prompt ambíguo/sem evidência positiva: escolha conservadora é o
    // leader — baixa confiança nunca inicia em sidekick (RF-004).
    [Test]
    public async Task Delegate_RoteadorAtivo_PromptAmbiguo_ConservadorLeader()
    {
        var (parentRun, tool) = await SeedParentRunAsync();
        await using (var db0 = NewDb())
        {
            var tracked = await db0.ChatRuns.FindAsync(parentRun.Id);
            tracked!.Model = "fusion:fake:1>fake:mem";
            await db0.SaveChangesAsync();
        }
        parentRun.Model = "fusion:fake:1>fake:mem";
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"prompt":"cuide disso","wait":false}""").RootElement;

        var result = await tool.ExecuteAsync(args, ctx, default);

        Assert.That(result.Refused, Is.False, result.Text);
        await using var db = NewDb();
        var childRun = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ParentRunId == parentRun.Id).SingleAsync();
        Assert.That(childRun.Model, Does.StartWith("chain:fake:1").Or.EqualTo("fake:1"));
    }

    // Override explícito com roteador ativo: o modelo vence e o hold é
    // telemetrado com trigger explicit_override (RF-004).
    [Test]
    public async Task Delegate_RoteadorAtivo_OverrideExplicito_HoldTelemetrado()
    {
        var (parentRun, tool) = await SeedParentRunAsync();
        await using (var db0 = NewDb())
        {
            var tracked = await db0.ChatRuns.FindAsync(parentRun.Id);
            tracked!.Model = "fusion:fake:1>fake:mem";
            await db0.SaveChangesAsync();
        }
        parentRun.Model = "fusion:fake:1>fake:mem";
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"model":"fake:agent","prompt":"x","wait":false}""").RootElement;

        var result = await tool.ExecuteAsync(args, ctx, default);

        Assert.That(result.Refused, Is.False, result.Text);
        await using var db = NewDb();
        var childRun = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ParentRunId == parentRun.Id).SingleAsync();
        var telemetry = await Config().GetAsync<string?>(
            $"r:{childRun.Id}:routing.select_child", null, default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(childRun.Model, Is.EqualTo("fake:agent"));
            Assert.That(telemetry, Is.Not.Null);
            Assert.That(telemetry, Does.Contain("explicit_override"));
            Assert.That(telemetry, Does.Contain("explicit_model_override"));
        }
    }

    // Run plain sem composição em nenhum caminho não carrega plano —
    // compatibilidade com delegações fora do modo fusion.
    [Test]
    public async Task Delegate_RunPlain_NaoPersistePlano()
    {
        var (parentRun, tool) = await SeedParentRunAsync();
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"prompt":"x","wait":false}""").RootElement;

        var result = await tool.ExecuteAsync(args, ctx, CancellationToken.None);

        Assert.That(result.Refused, Is.False, result.Text);
        await using var db = NewDb();
        var childRun = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ParentRunId == parentRun.Id).SingleAsync();
        var json = await Config().GetAsync<string?>(
            $"r:{childRun.Id}:fusion.plan", null, default);
        Assert.That(json, Is.Null);
    }

    [Test]
    public async Task Delegate_ParentStrictTools_PropagaConstraintParaFilho()
    {
        WriteAgent(Path.Join(DataRoot, "users", "u1", "agents"), "r.agent.md", """
            ---
            name: revisor
            description: revê código
            tools: [file_read]
            ---
            corpo
            """);
        var (parentRun, tool) = await SeedParentRunAsync(
            toolIds: ["builtin:file_read", "builtin:delegate_task"]);
        await Config().SetAsync($"r:{parentRun.Id}:agent.stricttools", true, default);
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"agent":"revisor","prompt":"x","wait":false}""").RootElement;

        await tool.ExecuteAsync(args, ctx, CancellationToken.None);

        await using var db = NewDb();
        var childRun = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ParentRunId == parentRun.Id).SingleAsync();
        Assert.That(await Config().GetAsync<bool?>(
            $"r:{childRun.Id}:agent.stricttools", null, default), Is.True);
    }

    [Test]
    public async Task Delegate_AgentToolsComFusionDireto_MarcaStrictTools()
    {
        // Regressão de segurança: um override direto para fusion não pode
        // reabrir tools de orquestração excluídas pela allowlist do agente.
        WriteAgent(Path.Join(DataRoot, "users", "u1", "agents"), "r.agent.md", """
            ---
            name: revisor
            description: revê código
            tools: [file_read]
            ---
            corpo
            """);
        var (parentRun, tool) = await SeedParentRunAsync(
            toolIds: ["builtin:file_read", "builtin:delegate_task"]);
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"agent":"revisor","model":"fusion:m/a>m/b","prompt":"x","wait":false}""").RootElement;

        var result = await tool.ExecuteAsync(args, ctx, CancellationToken.None);

        Assert.That(result.Refused, Is.False, result.Text);
        await using var db = NewDb();
        var childRun = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ParentRunId == parentRun.Id).SingleAsync();
        Assert.That(await Config().GetAsync<bool?>(
            $"r:{childRun.Id}:agent.stricttools", null, default), Is.True);
    }

    [Test]
    public async Task Delegate_AgentTools_NuncaAmpliaConjuntoDoPai()
    {
        // Agente pede tools que o pai não tem → ficam fora do filho.
        WriteAgent(Path.Join(DataRoot, "users", "u1", "agents"), "r.agent.md", """
            ---
            name: escalador
            description: pede shell_exec
            tools: [file_read, shell_exec, file_write]
            ---
            corpo
            """);
        var (parentRun, tool) = await SeedParentRunAsync(
            toolIds: ["builtin:file_read"]);
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"agent":"escalador","prompt":"x","wait":false}""").RootElement;

        await tool.ExecuteAsync(args, ctx, CancellationToken.None);

        await using var db = NewDb();
        var childRun = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ParentRunId == parentRun.Id).SingleAsync();
        var request = JsonSerializer
            .Deserialize<ChatCompletionRequest>(childRun.RequestJson,
                CachedJsonSerializerOptions);
        // shell_exec/file_write não existem no pai → só file_read passa.
        Assert.That(request!.ToolIds, Is.EqualTo(["builtin:file_read"]));
    }

    /// <summary>Covers o branch ["*"] do filtro de tools extraído: a
    /// allowlist coringa passa o conjunto do pai integralmente (inclusive
    /// escrita), sem ampliar além dele.</summary>
    [Test]
    public async Task Delegate_AgentToolsCoringa_HerdeiraConjuntoDoPaiIntegral()
    {
        WriteAgent(Path.Join(DataRoot, "users", "u1", "agents"), "coringa.agent.md", """
            ---
            name: coringa
            description: herda tudo
            tools: *
            ---
            corpo
            """);
        var (parentRun, tool) = await SeedParentRunAsync(
            toolIds: ["builtin:file_read", "builtin:file_write"]);
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"agent":"coringa","prompt":"x","wait":false}""").RootElement;

        await tool.ExecuteAsync(args, ctx, CancellationToken.None);

        await using var db = NewDb();
        var childRun = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ParentRunId == parentRun.Id).SingleAsync();
        var request = JsonSerializer
            .Deserialize<ChatCompletionRequest>(childRun.RequestJson,
                CachedJsonSerializerOptions);
        Assert.That(request!.ToolIds,
            Is.EquivalentTo(["builtin:file_read", "builtin:file_write"]));
    }

    [Test]
    public async Task Delegate_AgentInexistente_ErroComCatalogo()
    {
        var (parentRun, tool) = await SeedParentRunAsync();
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"agent":"fantasma","prompt":"x","wait":false}""").RootElement;

        var result = await tool.ExecuteAsync(args, ctx, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("fantasma"));
            Assert.That(result.Text, Does.Contain("code-reviewer"));
        }
    }

    [Test]
    public async Task Delegate_RoleModel_ResolveCadeiaDoPapel()
    {
        WriteAgent(Path.Join(DataRoot, "users", "u1", "agents"), "r.agent.md", """
            ---
            name: revisor
            description: revê
            model: role:advisor
            ---
            corpo
            """);
        // Catálogo do provider precisa conter o id da cadeia — senão o
        // resolver cai no fallback (modelo do pai).
        await Config().SetAsync("connections",
            new ConnectionsConfig(["http://stub.local"], [], []), CancellationToken.None);
        var resolver = _provider.GetRequiredService<ModelRoleResolver>();
        await resolver.SetRolesAsync("u1",
            new Dictionary<string, List<string>> { ["advisor"] = ["fake:mem"] },
            default);
        var (parentRun, tool) = await SeedParentRunAsync();
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"agent":"revisor","prompt":"x","wait":false}""").RootElement;

        await tool.ExecuteAsync(args, ctx, CancellationToken.None);

        await using var db = NewDb();
        var childRun = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ParentRunId == parentRun.Id).SingleAsync();
        Assert.That(childRun.Model, Is.EqualTo("fake:mem"));
    }

    [Test]
    public async Task Delegate_SpawnsAllowlist_BloqueiaNomeForaDaLista()
    {
        // A run atual tem allowlist [revisor] — delegar "fantasma-real" falha.
        var (parentRun, tool) = await SeedParentRunAsync();
        await Config().SetAsync($"r:{parentRun.Id}:agent.spawns", "revisor");
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"agent":"researcher","prompt":"x","wait":false}""").RootElement;

        var result = await tool.ExecuteAsync(args, ctx, CancellationToken.None);

        Assert.That(result.Text, Does.Contain("revisor"));
        Assert.That(result.Text, Does.Contain("allowlist"));
    }

    [Test]
    public async Task Delegate_SpawnsAllowlist_BloqueiaAgenteExterno()
    {
        var (parentRun, tool) = await SeedParentRunAsync();
        await Config().SetAsync($"r:{parentRun.Id}:agent.spawns", "revisor");
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"agent":"ext:claude","prompt":"x","wait":false}""").RootElement;

        var result = await tool.ExecuteAsync(args, ctx, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("revisor"));
            Assert.That(result.Text, Does.Contain("allowlist"));
        }
    }

    [Test]
    public async Task Delegate_SpawnsAllowlist_ResumeChatIdNaoBypassaToolsDoAgente()
    {
        // Run nascida de orchestrador com spawns: `resume_chat_id` não pode
        // descartar o agente declarado e reutilizar um chat com shell/write.
        WriteAgent(Path.Join(DataRoot, "users", "u1", "agents"), "r.agent.md", """
            ---
            name: revisor
            description: revê
            tools: [file_read]
            ---
            corpo
            """);
        AgentDefinitionService.Invalidate("u1");
        var (parentRun, tool) = await SeedParentRunAsync();
        await Config().SetAsync($"r:{parentRun.Id}:agent.spawns", "revisor");
        var targetId = $"alvo-{Guid.NewGuid():N}";
        await using (var seed = NewDb())
        {
            seed.Chats.Add(new Chat
            {
                Id = targetId, UserId = "u1", Title = "chat com escrita",
                ToolIdsJson = """["builtin:shell_exec"]""",
                CreatedAt = 1, UpdatedAt = 1,
            });
            await seed.SaveChangesAsync();
        }
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            $$"""{"agent":"revisor","prompt":"continue","wait":false,"resume_chat_id":"{{targetId}}"}""")
            .RootElement;

        var result = await tool.ExecuteAsync(args, ctx, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("resume_chat_id"));
            Assert.That(result.Text, Does.Contain("spawns"));
            Assert.That(_dispatcher.Enqueued, Is.Empty);
        }
        await using var db = NewDb();
        Assert.That(await db.ChatRuns.AnyAsync(r => r.ChatId == targetId), Is.False);
    }

    [Test]
    public async Task Delegate_DepthZero_BloqueiaQualquerDelegacao()
    {
        var (parentRun, tool) = await SeedParentRunAsync();
        await Config().SetAsync($"r:{parentRun.Id}:agent.depth", 0);
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"prompt":"x","wait":false}""").RootElement;

        var result = await tool.ExecuteAsync(args, ctx, CancellationToken.None);

        Assert.That(result.Text, Does.Contain("maxDepth"));
    }

    [Test]
    public async Task Delegate_FilhoComSpawns_GravaConstraintsEmKv()
    {
        WriteAgent(Path.Join(DataRoot, "users", "u1", "agents"), "r.agent.md", """
            ---
            name: orquestrador
            description: orquestra
            spawns: [researcher, code-reviewer]
            maxDepth: 1
            ---
            corpo
            """);
        var (parentRun, tool) = await SeedParentRunAsync();
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"agent":"orquestrador","prompt":"x","wait":false}""").RootElement;

        await tool.ExecuteAsync(args, ctx, CancellationToken.None);

        await using var db = NewDb();
        var childRun = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ParentRunId == parentRun.Id).SingleAsync();
        var request = JsonSerializer
            .Deserialize<ChatCompletionRequest>(childRun.RequestJson,
                CachedJsonSerializerOptions);
        var spawns = await Config().GetAsync<string?>(
            $"r:{childRun.Id}:agent.spawns", null);
        var depth = await Config().GetAsync<int?>(
            $"r:{childRun.Id}:agent.depth", null);
        using (Assert.EnterMultipleScope())
        {
            // Com spawns + maxDepth>0: o filho mantém delegate_task.
            Assert.That(request!.ToolIds,
                Does.Contain("builtin:delegate_task"));
            Assert.That(spawns, Is.EqualTo("researcher,code-reviewer"));
            Assert.That(depth, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Delegate_FilhoComSteps_GravaTetoEmKv()
    {
        // steps do frontmatter do agente viram teto da sub-run via kv
        // r:{child}:agent.steps (SPEC-20261016-agent-steps-usage RF-001).
        WriteAgent(Path.Join(DataRoot, "users", "u1", "agents"), "s.agent.md", """
            ---
            name: delimitado
            description: com teto próprio
            steps: 7
            ---
            corpo
            """);
        var (parentRun, tool) = await SeedParentRunAsync();
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"agent":"delimitado","prompt":"x","wait":false}""").RootElement;

        await tool.ExecuteAsync(args, ctx, CancellationToken.None);

        await using var db = NewDb();
        var childRun = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ParentRunId == parentRun.Id).SingleAsync();
        var steps = await Config().GetAsync<int?>(
            $"r:{childRun.Id}:agent.steps", null);
        Assert.That(steps, Is.EqualTo(7));
    }

    // ---------------- delegate_task: bordas ----------------

    [Test]
    public async Task Delegate_PromptVazio_Erro()
    {
        var (_, tool) = await SeedParentRunAsync();
        var ctx = new BuiltinToolContext("u1", null, null, _root, _root);
        var args = JsonDocument.Parse("""{"prompt":"  "}""").RootElement;

        var result = await tool.ExecuteAsync(args, ctx, CancellationToken.None);

        Assert.That(result.Text, Does.Contain("'prompt'"));
    }

    [Test]
    public async Task Delegate_SpawnsSemAgent_BloqueiaDelegacaoLivre()
    {
        // Run nascida de agente com allowlist: delegar sem `agent` é bypass.
        var (parentRun, tool) = await SeedParentRunAsync();
        await Config().SetAsync($"r:{parentRun.Id}:agent.spawns", "revisor");
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"prompt":"livre","wait":false}""").RootElement;

        var result = await tool.ExecuteAsync(args, ctx, CancellationToken.None);

        Assert.That(result.Text, Does.Contain("revisor"));
    }

    [Test]
    public async Task Delegate_AgentEPersonaJuntos_Erro()
    {
        await using var db = NewDb();
        db.Skills.Add(new Skill
        {
            UserId = "u1", Name = "revisor-p", Content = "corpo",
            IsActive = true, CreatedAt = 1, UpdatedAt = 1,
        });
        await db.SaveChangesAsync();

        WriteAgent(Path.Join(DataRoot, "users", "u1", "agents"), "r.agent.md", """
            ---
            name: revisor
            description: revê
            ---
            corpo
            """);
        AgentDefinitionService.Invalidate("u1");
        var (parentRun, tool) = await SeedParentRunAsync();
        var ctx = new BuiltinToolContext("u1", parentRun.ChatId, parentRun.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"agent":"revisor","persona":"revisor-p","prompt":"x","wait":false}""")
            .RootElement;

        var result = await tool.ExecuteAsync(args, ctx, CancellationToken.None);

        Assert.That(result.Text, Does.Contain("OU 'persona'"));
    }

    [Test]
    public async Task Delegate_SemRunId_Erro()
    {
        var (_, tool) = await SeedParentRunAsync();
        var ctx = new BuiltinToolContext("u1", null, null, _root, _root);
        var args = JsonDocument.Parse(
            """{"prompt":"x","wait":false}""").RootElement;

        var result = await tool.ExecuteAsync(args, ctx, CancellationToken.None);

        Assert.That(result.Text, Does.Contain("dentro de uma run"));
    }

    [Test]
    public async Task Delegate_RequestJsonCorrompido_DelegaSemTools()
    {
        await using var db = NewDb();
        var chat = new Chat
        {
            Id = $"chat-{Guid.NewGuid():N}", UserId = "u1", Title = "pai",
            ModelsJson = "[]", CreatedAt = 1, UpdatedAt = 1,
        };
        db.Chats.Add(chat);
        var run = new ChatRun
        {
            Id = $"run-{Guid.NewGuid():N}", ChatId = chat.Id, UserId = "u1",
            Model = "fake:1", RequestJson = "{lixo", CreatedAt = 1,
        };
        db.ChatRuns.Add(run);
        await db.SaveChangesAsync();
        var tool = _provider.GetServices<IBuiltinChatTool>()
            .OfType<DelegateTaskBuiltinTool>().Single();
        var ctx = new BuiltinToolContext("u1", chat.Id, run.Id, _root, _root);
        var args = JsonDocument.Parse(
            """{"prompt":"x","wait":false}""").RootElement;

        var result = await tool.ExecuteAsync(args, ctx, CancellationToken.None);

        Assert.That(result.Text, Does.Contain("Subtarefa delegada"));
        var child = await db.ChatRuns.AsNoTracking()
            .SingleAsync(r => r.ParentRunId == run.Id);
        Assert.That(child.RequestJson, Does.Not.Contain("toolIds").Or.Contains("\"toolIds\":null"));
    }

    // ---------------- helpers ----------------

    private async Task<(ChatRun Run, DelegateTaskBuiltinTool Tool)> SeedParentRunAsync(
        string[]? toolIds = null)
    {
        await using var db = NewDb();
        var chat = new Chat
        {
            Id = $"chat-{Guid.NewGuid():N}", UserId = "u1", Title = "pai",
            ModelsJson = """["fake:1"]""",
            CreatedAt = 1, UpdatedAt = 1,
        };
        db.Chats.Add(chat);
        var request = new ChatCompletionRequest("fake:1",
            [new ChatCompletionMessage("user", "vá")],
            Stream: true,
            ToolIds: toolIds?.ToList()
                ?? ["builtin:file_read", "builtin:file_write", "builtin:delegate_task"]);
        var run = new ChatRun
        {
            Id = $"run-{Guid.NewGuid():N}", ChatId = chat.Id, UserId = "u1",
            Model = "fake:1",
            RequestJson = JsonSerializer.Serialize(request,
                CachedJsonSerializerOptions),
            CreatedAt = 1,
        };
        db.ChatRuns.Add(run);
        await db.SaveChangesAsync();
        var tool = _provider.GetServices<IBuiltinChatTool>()
            .OfType<DelegateTaskBuiltinTool>().Single();
        return (run, tool);
    }

    private sealed class RecordingDispatcher : IChatRunDispatcher
    {
        public List<string> Enqueued { get; } = [];
        public bool Enqueue(string runId) { Enqueued.Add(runId); return true; }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(new OllamaStub()) { BaseAddress = new Uri("http://stub.local") };
    }

    /// <summary>Ollama stub: /api/tags devolve os modelos do catálogo de teste.</summary>
    private sealed class OllamaStub : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = request.RequestUri!.AbsolutePath == "/api/tags"
                ? """{"models":[{"model":"fake:1","name":"fake:1"},{"model":"fake:mem","name":"fake:mem"},{"model":"fake:agent","name":"fake:agent"}]}"""
                : "{}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8,
                    "application/json"),
            });
        }
    }

    private sealed class StubEnv(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } =
            new NullFileProvider();
    }
}
