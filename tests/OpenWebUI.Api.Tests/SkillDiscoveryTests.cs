using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Tools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Cobertura de <see cref="SkillDiscoveryService"/> (E16 S3+S4): scan de
/// skills/commands com precedência de raízes, frontmatter, dedupe por nome,
/// caps, cache/Invalidate e instruções de projeto (AGENTS/CLAUDE/cursor rules).
/// </summary>
[TestFixture]
public class SkillDiscoveryTests
{
    private static readonly string[] BashReadWriteArray = new[] { "bash", "read", "write" };
    private static readonly string[] ExecLsArray = new[] { "exec", "ls" };
    private static readonly string[] OkArray = new[] { "ok" };
    private static readonly string[] VisivelArray = new[] { "visivel" };
    private static readonly string[] YSrvArray = new[] { "-y", "srv" };

    private string _dir = null!;
    private SkillDiscoveryService _svc = null!;
    private static readonly string[] Expected = new[] { "build", "deploy" };

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Join(Path.GetTempPath(), $"skills-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        _svc = new SkillDiscoveryService();
    }

    [TearDown]
    public void TearDown()
    {
        SkillDiscoveryService.Invalidate(_dir);
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    private string WriteFile(string rel, string content)
    {
        var full = Path.Join(_dir, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    [Test]
    public void Scan_WorkdirVazio_SkillsVaziasECommandsBuiltin()
    {
        var scan = _svc.Scan(_dir);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(scan.Skills, Is.Empty);
            Assert.That(scan.Commands, Has.Count.EqualTo(11));
            Assert.That(scan.Commands.Select(c => c.Scope), Is.All.EqualTo("builtin"));
        }
    }

    [Test]
    public void Scan_WorkdirVazio_IncluiCommandPackEngineering()
    {
        var scan = _svc.Scan(_dir);
        var commands = scan.Commands.Where(c => c.Scope == "builtin").ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(commands.Select(c => c.Name), Is.EquivalentTo(
                ["verify", "review", "security-review", "eval-builder", "ship", "steward", "goal", "batch", "deep-research", "doctor", "init"]));
            Assert.That(commands.Select(c => c.Path), Has.All.StartsWith("builtin:commands/"));
            Assert.That(commands.Single(c => c.Name == "verify").Mode, Is.EqualTo("build"));
            Assert.That(commands.Single(c => c.Name == "review").Mode, Is.EqualTo("build"));
            Assert.That(commands.Single(c => c.Name == "security-review").Mode, Is.EqualTo("build"));
            Assert.That(commands.Single(c => c.Name == "eval-builder").Mode, Is.EqualTo("build"));
            Assert.That(commands.Single(c => c.Name == "ship").Mode, Is.EqualTo("build"));
            Assert.That(commands.Single(c => c.Name == "steward").Mode, Is.EqualTo("build"));
            Assert.That(commands.Single(c => c.Name == "goal").Mode, Is.EqualTo("build"));
            Assert.That(commands.Single(c => c.Name == "batch").Mode, Is.EqualTo("build"));
            Assert.That(commands.Single(c => c.Name == "deep-research").Mode, Is.EqualTo("plan"));
            Assert.That(commands.Single(c => c.Name == "doctor").Mode, Is.EqualTo("plan"));
            Assert.That(commands.Single(c => c.Name == "init").Mode, Is.EqualTo("build"));
            Assert.That(commands.Select(c => c.Body), Has.All.Not.Contains("!`"));
        }
    }

    [Test]
    public void Scan_CommandPack_TemplatesCobremContratosDeSeguranca()
    {
        var commands = _svc.Scan(_dir).Commands.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(commands["review"].Body, Does.Contain("Do not modify files"));
            Assert.That(commands["review"].Body, Does.Contain("file:line"));
            Assert.That(commands["security-review"].Body, Does.Contain("authentication/authorization"));
            Assert.That(commands["security-review"].Body, Does.Contain("injection"));
            Assert.That(commands["security-review"].Body, Does.Contain("secret"));
            Assert.That(commands["security-review"].Body, Does.Contain("trust boundaries"));
            Assert.That(commands["eval-builder"].Body, Does.Contain("eval_harness"));
            Assert.That(commands["eval-builder"].Body, Does.Contain("Do not apply fixes"));
            Assert.That(commands["ship"].Body, Does.Contain("delivery_scm"));
            Assert.That(commands["ship"].Body, Does.Contain("Never merge"));
            Assert.That(commands["steward"].Body, Does.Contain("observe first"));
            Assert.That(commands["steward"].Body, Does.Contain("Never merge"));
            Assert.That(commands["steward"].Body, Does.Contain("human-decision"));
            Assert.That(commands["goal"].Body, Does.Contain("action=set"));
            Assert.That(commands["goal"].Body, Does.Contain("action=complete"));
            Assert.That(commands["goal"].Body, Does.Contain("concrete evidence"));
            Assert.That(commands["goal"].RequiredTools, Is.EqualTo(new List<string> { "goal" }));
            Assert.That(commands["batch"].Body, Does.Contain("research"));
            Assert.That(commands["batch"].Body, Does.Contain("5-30"));
            Assert.That(commands["batch"].Body, Does.Contain("approve-plan"));
            Assert.That(commands["batch"].Body, Does.Contain("builtin:batch"));
            Assert.That(commands["batch"].Body, Does.Contain("never use raw run_workflow"));
            Assert.That(commands["batch"].Agent, Is.Null,
                "workers herdam o toolset do request — um agente restritivo de batch impediria edição");
            Assert.That(commands["deep-research"].Body, Does.Contain("direct URL citations"));
            Assert.That(commands["doctor"].Body, Does.Contain("Do not change files"));
            Assert.That(commands["init"].Body, Does.Contain("Never overwrite"));
            Assert.That(commands["init"].Body, Does.Contain("confirmation"));
            Assert.That(commands["init"].Body, Does.Contain("bind or select a repository"));
        }
    }

    [Test]
    public void Scan_CommandDoProjetoComMesmoNome_SubstituiBuiltin()
    {
        WriteFile(".claude/commands/review.md", "review customizado do projeto");
        var scan = _svc.Scan(_dir);
        var review = scan.Commands.Single(c => c.Name == "review");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(review.Scope, Is.EqualTo("project"));
            Assert.That(review.Body, Is.EqualTo("review customizado do projeto"));
            Assert.That(scan.Commands.Count(c => c.Name == "review"), Is.EqualTo(1));
        }
    }

    [Test]
    public void Scan_AchaSkillMd_ComFrontmatter()
    {
        WriteFile(".claude/skills/minha-skill/SKILL.md",
            "---\nname: custom-name\ndescription: faz coisas\nagent: builder\nsubtask: true\n---\n\nCorpo da skill.");
        var scan = _svc.Scan(_dir);
        Assert.That(scan.Skills, Has.Count.EqualTo(1));
        var s = scan.Skills[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(s.Name, Is.EqualTo("custom-name"));
            Assert.That(s.Description, Is.EqualTo("faz coisas"));
            Assert.That(s.Body, Is.EqualTo("Corpo da skill."));
            Assert.That(s.Agent, Is.EqualTo("builder"));
            Assert.That(s.Subtask, Is.True);
            Assert.That(s.Path, Is.EqualTo(".claude/skills/minha-skill/SKILL.md"));
        }
    }

    [Test]
    public void Scan_SkillSemFrontmatter_NomeDoDirEDescricaoDaPrimeiraLinha()
    {
        WriteFile("skills/minha/SKILL.md", "# Título da skill\n\nresto do corpo");
        var scan = _svc.Scan(_dir);
        Assert.That(scan.Skills, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(scan.Skills[0].Name, Is.EqualTo("minha"));
            Assert.That(scan.Skills[0].Description, Is.EqualTo("Título da skill"));
        }
    }

    [Test]
    public void Scan_PrecedenciaDeRaiz_PrimeiroNomeVence()
    {
        WriteFile(".agents/skills/mesma/SKILL.md", "---\ndescription: agents\n---\nA");
        WriteFile("skills/mesma/SKILL.md", "---\ndescription: skills\n---\nB");
        var scan = _svc.Scan(_dir);
        Assert.That(scan.Skills, Has.Count.EqualTo(1));
        Assert.That(scan.Skills[0].Description, Is.EqualTo("agents"),
            ".agents/skills tem precedência sobre skills/");
    }

    [Test]
    public void Scan_AchaCommands_PorBasename()
    {
        WriteFile(".opencode/command/build.md", "roda o build");
        WriteFile(".claude/commands/deploy.md", "faz deploy");
        var scan = _svc.Scan(_dir);
        using (Assert.EnterMultipleScope())
        {
            var project = scan.Commands.Where(c => c.Scope == "project").ToList();
            Assert.That(project, Has.Count.EqualTo(2));
            Assert.That(project.Select(c => c.Name), Is.EquivalentTo(Expected));
        }
    }

    [Test]
    public void Scan_PulaArquivoGrandeEVazio()
    {
        WriteFile(".claude/skills/vazia/SKILL.md", "");
        WriteFile(".claude/skills/grande/SKILL.md", new string('x', SkillDiscoveryService.MaxFileBytes + 1));
        WriteFile(".claude/skills/ok/SKILL.md", "valida");
        var scan = _svc.Scan(_dir);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(scan.Skills, Has.Count.EqualTo(1));
            Assert.That(scan.Skills[0].Name, Is.EqualTo("ok"));
        }
    }

    [Test]
    public void Scan_IgnoraSkipDirs()
    {
        WriteFile("skills/escondida/node_modules/x/SKILL.md", "não deve aparecer");
        WriteFile("skills/visivel/SKILL.md", "aparece");
        var scan = _svc.Scan(_dir);
        Assert.That(scan.Skills.Select(s => s.Name), Is.EqualTo(VisivelArray));
    }

    [Test]
    public void Scan_CacheInvalidadoPorInvalidate()
    {
        WriteFile("skills/a/SKILL.md", "primeira");
        Assert.That(_svc.Scan(_dir).Skills, Has.Count.EqualTo(1));
        WriteFile("skills/b/SKILL.md", "segunda");
        Assert.That(_svc.Scan(_dir).Skills, Has.Count.EqualTo(1), "cache segura o scan novo");
        SkillDiscoveryService.Invalidate(_dir);
        Assert.That(_svc.Scan(_dir).Skills, Has.Count.EqualTo(2));
    }

    [Test]
    public void Find_SkillPrimeiroDepoisCommand_CaseInsensitive()
    {
        WriteFile("skills/dup/SKILL.md", "skill body");
        WriteFile(".claude/commands/dup.md", "command body");
        var scan = _svc.Scan(_dir);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SkillDiscoveryService.Find(scan, "DUP")!.Body, Is.EqualTo("skill body"));
            Assert.That(SkillDiscoveryService.Find(scan, "inexistente"), Is.Null);
        }
    }

    [Test]
    public void LoadProjectInstructions_OrdemArquivos()
    {
        WriteFile("README.md", "readme aqui");
        WriteFile("AGENTS.md", "agents primeiro");
        var text = SkillDiscoveryService.LoadProjectInstructions(_dir);
        Assert.That(text, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(text, Does.Contain("--- AGENTS.md ---"));
            Assert.That(text, Does.Contain("agents primeiro"));
            Assert.That(text, Does.Contain("--- README.md ---"));
            Assert.That(text, Does.Contain("readme aqui"));
            Assert.That(text!.IndexOf("AGENTS.md"), Is.LessThan(text.IndexOf("README.md")));
        }
    }

    [Test]
    public void LoadProjectInstructions_CursorRulesNoMeio()
    {
        WriteFile("CLAUDE.md", "claude");
        WriteFile(".cursor/rules/r1.md", "regra um");
        WriteFile(".cursor/rules/r2.md", "regra dois");
        var text = SkillDiscoveryService.LoadProjectInstructions(_dir);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(text, Does.Contain("regra um"));
            Assert.That(text, Does.Contain("regra dois"));
            Assert.That(text!.IndexOf("regra um"), Is.LessThan(text.IndexOf("regra dois")));
        }
    }

    [Test]
    public void LoadProjectInstructions_RegraPathScoped_NaoEntraEager()
    {
        WriteFile(".claude/rules/global.md", "regra global");
        WriteFile(".claude/rules/dotnet.md", """
            ---
            paths:
              - "**/*.cs"
            ---
            regra dotnet
            """);
        WriteFile(".claude/rules/invalida.md", """
            ---
            paths:
            ---
            regra fallback global
            """);
        var text = SkillDiscoveryService.LoadProjectInstructions(_dir);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(text, Does.Contain("regra global"));
            Assert.That(text, Does.Not.Contain("regra dotnet"));
            Assert.That(text, Does.Contain("regra fallback global"),
                "paths vazio/malformado permanece global para não desaparecer");
        }
    }

    [Test]
    public void LoadProjectInstructions_SemArquivos_Null()
    {
        Assert.That(SkillDiscoveryService.LoadProjectInstructions(_dir), Is.Null);
    }

    [Test]
    public void LoadProjectInstructions_ClaudeRules()
    {
        WriteFile(".claude/rules/r1.md", "regra claude");
        var text = SkillDiscoveryService.LoadProjectInstructions(_dir);
        Assert.That(text, Does.Contain("regra claude"));
    }

    [Test]
    public void LoadProjectInstructions_HarnessSemDespejarMemorias()
    {
        // SPEC-20261212-repo-wiki RF-008: memórias viram índice compacto no
        // contexto de repo; instructions não embutem mais o conteúdo em massa.
        WriteFile("AGENTS.md", "veja .agents/CONTEXT.md e .claude/memory");
        WriteFile(".agents/CONTEXT.md", "contexto harness");
        WriteFile(".claude/MEMORY.md", "memoria do projeto");
        WriteFile(".agents/memory/licao.md", "licao aprendida");
        WriteFile(".claude/memory/nota.md", "nota do repo");
        var text = SkillDiscoveryService.LoadProjectInstructions(_dir);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(text, Does.Contain("contexto harness"));
            Assert.That(text, Does.Contain("memoria do projeto"));
            Assert.That(text, Does.Not.Contain("licao aprendida"));
            Assert.That(text, Does.Not.Contain("nota do repo"));
        }
    }

    [Test]
    public void LoadProjectInstructions_SymlinkDedup()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("symlink POSIX — layout skills.sh");
            return;
        }
        var target = WriteFile(".agents/MEMORY.md", "conteudo unico");
        var link = Path.Join(_dir, ".claude", "MEMORY.md");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        File.CreateSymbolicLink(link, target);
        var text = SkillDiscoveryService.LoadProjectInstructions(_dir);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(text, Does.Contain("conteudo unico"));
            Assert.That(
                System.Text.RegularExpressions.Regex.Matches(text!, "conteudo unico"),
                Has.Count.EqualTo(1));
        }
    }

    [Test]
    public void Scan_LimiteDeItens_CortaEmMaxItems()
    {
        for (var i = 0; i < SkillDiscoveryService.MaxItems + 3; i++)
        {
            WriteFile($".claude/skills/s{i:D3}/SKILL.md", $"skill numero {i}");
        }
        var scan = _svc.Scan(_dir);
        Assert.That(scan.Skills, Has.Count.EqualTo(SkillDiscoveryService.MaxItems));
    }

    [Test]
    public void Scan_SkillSemPermissao_Ignorada()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("permissões POSIX não existem em Windows");
            return;
        }
        var path = WriteFile(".claude/skills/secret/SKILL.md", "nao pode ler");
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Normal);
        File.SetUnixFileMode(path, UnixFileMode.None);
        var scan = _svc.Scan(_dir);
        Assert.That(scan.Skills, Is.Empty);
    }

    [Test]
    public void Scan_SubdirSemPermissao_IgnoradoSemFalhar()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("permissões POSIX não existem em Windows");
            return;
        }
        WriteFile(".claude/skills/ok/SKILL.md", "skill boa");
        var locked = Path.Join(_dir, ".claude", "skills", "locked");
        Directory.CreateDirectory(locked);
        WriteFile(".claude/skills/locked/SKILL.md", "skill trancada");
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            var scan = _svc.Scan(_dir);
            Assert.That(scan.Skills.Select(s => s.Name), Is.EqualTo(OkArray));
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(locked,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    [Test]
    public void Scan_CommandNomeVazio_Ignorado()
    {
        // ".md" sem basename → GetFileNameWithoutExtension == "" → entrada nula.
        WriteFile(".claude/commands/.md", "conteudo sem nome");
        var scan = _svc.Scan(_dir);
        Assert.That(scan.Commands.Where(c => c.Scope != "builtin"), Is.Empty);
    }

    [Test]
    public void Scan_FrontmatterSemFechamento_UsaCorpoInteiro()
    {
        WriteFile(".claude/skills/aberta/SKILL.md",
            "---\nname: aberta\ndescription: sem fim\nmais texto");
        var s = _svc.Scan(_dir).Skills[0];
        // Sem "\n---" de fechamento: frontmatter ignorado, nome cai no dir.
        Assert.That(s.Name, Is.EqualTo("aberta"));
    }

    [Test]
    public void Scan_FenceNaPrimeiraLinhaMasNaoSo_Fallback()
    {
        WriteFile(".claude/skills/fence/SKILL.md",
            "---x\nname: fence\n---\ncorpo");
        var s = _svc.Scan(_dir).Skills[0];
        Assert.That(s.Name, Is.EqualTo("fence"));
    }

    [Test]
    public void Scan_FrontmatterLinhaSemDoisPontos_Ignorada()
    {
        WriteFile(".claude/skills/colon/SKILL.md",
            "---\nlinha sem dois pontos\nname: colon\n---\ncorpo");
        var s = _svc.Scan(_dir).Skills[0];
        Assert.That(s.Name, Is.EqualTo("colon"));
    }

    [Test]
    public void Instructions_BudgetEsgotado_PulaCursorRules()
    {
        // Caps individuais impedem um único arquivo de consumir o agregado;
        // três arquivos elegíveis de 16 KiB esgotam o budget antes de r1.
        WriteFile("AGENTS.md", new string('a',
            SkillDiscoveryService.MaxProjectInstructionFileChars));
        WriteFile("CLAUDE.md", new string('c',
            SkillDiscoveryService.MaxProjectInstructionFileChars));
        WriteFile(".cursor/rules/a.md", new string('x',
            SkillDiscoveryService.MaxProjectInstructionFileChars));
        WriteFile(".cursor/rules/r1.md", "regra um");
        var text = SkillDiscoveryService.LoadProjectInstructions(_dir);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(text, Is.Not.Null);
            Assert.That(text, Does.Contain(".cursor/rules/a.md"));
            Assert.That(text, Does.Contain("[…truncated]"));
            Assert.That(text, Does.Not.Contain("regra um"));
        }
    }

    [Test]
    public void Instructions_ArquivoSemPermissao_Ignorado()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("permissões POSIX não existem em Windows");
            return;
        }
        var p = WriteFile("AGENTS.md", "instrucoes secretas");
        File.SetUnixFileMode(p, UnixFileMode.None);
        try
        {
            Assert.That(SkillDiscoveryService.LoadProjectInstructions(_dir), Is.Null);
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(p, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }

    [Test]
    public void Instructions_BudgetInsuficientePraCriarNada()
    {
        // Residual 9 fica menor que o overhead de r1 (path + 16), então o
        // arquivo é omitido mesmo sem exceção.
        var filler = SkillDiscoveryService.MaxInstructionsBytes - 9
            - (2 * (SkillDiscoveryService.MaxProjectInstructionFileChars + 25))
            - (".cursor/rules/a.md".Length + 16);
        WriteFile("AGENTS.md", new string('a',
            SkillDiscoveryService.MaxProjectInstructionFileChars));
        WriteFile("CLAUDE.md", new string('c',
            SkillDiscoveryService.MaxProjectInstructionFileChars));
        WriteFile(".cursor/rules/a.md", new string('x', filler));
        WriteFile(".cursor/rules/r1.md", "regra um");
        var text = SkillDiscoveryService.LoadProjectInstructions(_dir);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(text, Does.Contain("AGENTS.md"));
            Assert.That(text, Does.Not.Contain("regra um"));
        }
    }

    [Test]
    public void Instructions_ArquivoTruncadoMarcaReticencias()
    {
        // Residual 36 → take = 36 - ".cursor/rules/r1.md"(19) - 16 = 1 char.
        var filler = SkillDiscoveryService.MaxInstructionsBytes - 36
            - (2 * (SkillDiscoveryService.MaxProjectInstructionFileChars + 25))
            - (".cursor/rules/a.md".Length + 16);
        WriteFile("AGENTS.md", new string('a',
            SkillDiscoveryService.MaxProjectInstructionFileChars));
        WriteFile("CLAUDE.md", new string('c',
            SkillDiscoveryService.MaxProjectInstructionFileChars));
        WriteFile(".cursor/rules/a.md", new string('x', filler));
        WriteFile(".cursor/rules/r1.md", "regra um");
        var text = SkillDiscoveryService.LoadProjectInstructions(_dir);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(text, Does.Contain(".cursor/rules/r1.md"));
            Assert.That(text, Does.Contain("[…truncated]"));
            Assert.That(text, Does.Not.Contain("regra um"));
        }
    }

    [Test]
    public void FirstLine_LinhaLonga_Trunca160()
    {
        var big = new string('x', 200);
        WriteFile(".claude/skills/long/SKILL.md", big);
        var s = _svc.Scan(_dir).Skills[0];
        Assert.That(s.Description, Has.Length.EqualTo(160));
    }

    // ---- builtin:skill — caminho de skill encontrada (SPEC-20261016) ----

    [Test]
    public async Task SkillTool_Encontra_DevolveCorpoEPath()
    {
        WriteFile(".claude/skills/runbook/SKILL.md",
            "---\nname: runbook\ndescription: ops\n---\nSiga o runbook 42.\n");

        var dbPath = TestInfra.NewDbPath("sk-tool");
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite($"Data Source={dbPath}"));
        services.AddHybridCache();
        services.AddLogging();
        using var provider = services.BuildServiceProvider();
        using (var scope = provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<AppDbContext>()
                .Database.EnsureCreatedAsync();
        }

        var scope2 = provider.CreateAsyncScope();
        var db = scope2.ServiceProvider.GetRequiredService<AppDbContext>();
        var cache = scope2.ServiceProvider.GetRequiredService<HybridCache>();
        var overlay = new UserConfigOverlayService(db, new ConfigService(db, cache));
        var tool = new SkillBuiltinTool(_svc, overlay);

        using var args = JsonDocument.Parse("{\"name\":\"runbook\"}");
        var result = await tool.ExecuteAsync(args.RootElement,
            new BuiltinToolContext("u1", null, null, _dir, _dir),
            CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("Siga o runbook 42."));
            Assert.That(result.Text, Does.Contain("runbook"));
        }

        // Skill escondida pelo overlay → mensagem de "não encontrada".
        await overlay.SetSkillDisabledAsync("u1", "runbook", disabled: true, CancellationToken.None);
        using var args2 = JsonDocument.Parse("{\"name\":\"runbook\"}");
        var denied = await tool.ExecuteAsync(args2.RootElement,
            new BuiltinToolContext("u1", null, null, _dir, _dir),
            CancellationToken.None);
        Assert.That(denied.Text, Does.Contain("não encontrada ou desabilitada"));

        TestInfra.DeleteDb(dbPath);
    }

    private string CriaHomeVazio()
    {
        var home = Path.Join(_dir, $"nohome-{Guid.NewGuid():N}");
        Directory.CreateDirectory(home);
        return home;
    }

    // ---------- cobertura de borda: frontmatter, mcp.json, home ----------

    [Test]
    public void Frontmatter_SemFechamento_CorpoInteiroSemMeta()
    {
        // "---" inicial sem o segundo marcador → nada vira frontmatter.
        WriteFile(".claude/skills/sem-fim/SKILL.md",
            "---\nname: nao-vale\n\nCorpo visível inteiro.");
        var scan = _svc.Scan(_dir, includeGlobal: false);
        Assert.That(scan.Skills, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            // Sem frontmatter, o nome cai no fallback do diretório.
            Assert.That(scan.Skills[0].Name, Is.EqualTo("sem-fim"));
            Assert.That(scan.Skills[0].Body, Does.Contain("name: nao-vale"));
        }
    }

    [Test]
    public void Frontmatter_LinhaSemDoisPontosEValorVazio_Ignorados()
    {
        WriteFile(".claude/skills/mista/SKILL.md",
            "---\nlinha solta sem colon\nname: mista\nvazia:\n:outro\n---\n\nCorpo.");
        var scan = _svc.Scan(_dir, includeGlobal: false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(scan.Skills[0].Name, Is.EqualTo("mista"));
            Assert.That(scan.Skills[0].Description, Is.EqualTo("Corpo."));
        }
    }

    [Test]
    public void Frontmatter_SemNewlineAposFechamento_CorpoVazio()
    {
        // "---" final é a última linha do arquivo — body fica vazio e a
        // descrição cai no fallback de string vazia.
        WriteFile(".claude/skills/semcorpo/SKILL.md",
            "---\nname: semcorpo\ndescription: só meta\n---");
        var scan = _svc.Scan(_dir, includeGlobal: false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(scan.Skills[0].Name, Is.EqualTo("semcorpo"));
            Assert.That(scan.Skills[0].Description, Is.EqualTo("só meta"));
        }
    }

    [Test]
    public void Descricao_CaiNaPrimeiraLinhaDoCorpo()
    {
        WriteFile(".claude/skills/sem-desc/SKILL.md",
            "---\nname: sem-desc\n---\n\n# Título grande\n\nTexto depois.");
        var scan = _svc.Scan(_dir, includeGlobal: false);
        Assert.That(scan.Skills[0].Description, Is.EqualTo("Título grande"));
    }

    [Test]
    public void Descricao_PrimeiraLinhaLonga_TruncadaEm160()
    {
        var linhaLonga = new string('a', 200);
        WriteFile(".claude/skills/longa/SKILL.md",
            "---\nname: longa\n---\n\n" + linhaLonga);
        var scan = _svc.Scan(_dir, includeGlobal: false);
        Assert.That(scan.Skills[0].Description, Has.Length.EqualTo(160));
    }

    [Test]
    public void Subtask_VariantesAgenteESubagent()
    {
        WriteFile(".claude/skills/st-agent/SKILL.md",
            "---\nname: st-agent\nsubtask: agent\n---\nCorpo.");
        WriteFile(".claude/skills/st-true/SKILL.md",
            "---\nname: st-true\nsubtask: true\n---\nCorpo.");
        WriteFile(".claude/skills/sa-true/SKILL.md",
            "---\nname: sa-true\nsubagent: true\n---\nCorpo.");
        WriteFile(".claude/skills/st-no/SKILL.md",
            "---\nname: st-no\nsubtask: no\n---\nCorpo.");
        var scan = _svc.Scan(_dir, includeGlobal: false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(scan.Skills.Single(s => s.Name == "st-agent").Subtask, Is.True);
            Assert.That(scan.Skills.Single(s => s.Name == "st-true").Subtask, Is.True);
            Assert.That(scan.Skills.Single(s => s.Name == "sa-true").Subtask, Is.True);
            Assert.That(scan.Skills.Single(s => s.Name == "st-no").Subtask, Is.False);
        }
    }

    [Test]
    public void Autoinvoke_VariantesTruthy()
    {
        WriteFile(".claude/skills/ai-yes/SKILL.md",
            "---\nname: ai-yes\nautoinvoke: yes\n---\nCorpo.");
        WriteFile(".claude/skills/ai-1/SKILL.md",
            "---\nname: ai-1\nautoinvoke: 1\n---\nCorpo.");
        WriteFile(".claude/skills/ai-no/SKILL.md",
            "---\nname: ai-no\nautoinvoke: no\n---\nCorpo.");
        var scan = _svc.Scan(_dir, includeGlobal: false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(scan.Skills.Single(s => s.Name == "ai-yes").Autoinvoke, Is.True);
            Assert.That(scan.Skills.Single(s => s.Name == "ai-1").Autoinvoke, Is.True);
            Assert.That(scan.Skills.Single(s => s.Name == "ai-no").Autoinvoke, Is.False);
        }
    }

    [Test]
    public void ParseAllowedTools_CsvEListaInline()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SkillDiscoveryService.ParseAllowedTools(
                new Dictionary<string, string> { ["allowed-tools"] = "Bash, Read , 'Write'" }),
                Is.EqualTo(BashReadWriteArray));
            Assert.That(SkillDiscoveryService.ParseAllowedTools(
                new Dictionary<string, string> { ["allowed_tools"] = "[exec, ls]" }),
                Is.EqualTo(ExecLsArray));
            Assert.That(SkillDiscoveryService.ParseAllowedTools(
                new Dictionary<string, string> { ["allowed-tools"] = " , ," }), Is.Null);
            Assert.That(SkillDiscoveryService.ParseAllowedTools(
                new Dictionary<string, string>()), Is.Null);
        }
    }

    [Test]
    public void ParseEntryContent_Remoto_UsaFallbackEFrontmatter()
    {
        using (Assert.EnterMultipleScope())
        {
            // Sem name no frontmatter → fallbackName; descrição da 1ª linha.
            var semNome = SkillDiscoveryService.ParseEntryContent(
                "Sem frontmatter algum.\nsegunda linha", "remota-x", "remote/x", "remote");
            Assert.That(semNome, Is.Not.Null);
            Assert.That(semNome!.Name, Is.EqualTo("remota-x"));
            Assert.That(semNome.Scope, Is.EqualTo("remote"));
            Assert.That(semNome.Description, Is.EqualTo("Sem frontmatter algum."));

            // Name só whitespace nunca sobrevive ao parser de frontmatter,
            // mas string vazia no frontmatter + fallback vazio → null.
            var comMeta = SkillDiscoveryService.ParseEntryContent(
                "---\nname: catalogada\nsubtask: agent\n---\nCorpo.", "fb", "remote/y", "remote");
            Assert.That(comMeta!.Name, Is.EqualTo("catalogada"));
            Assert.That(comMeta.Subtask, Is.True);
        }
    }

    [Test]
    public void Scan_EscopoGlobal_ViaHomeOverride()
    {
        var home = Path.Join(_dir, "fakehome");
        WriteFile("fakehome/.agents/skills/global-skill/SKILL.md",
            "---\nname: global-skill\ndescription: do home\n---\nCorpo global.");
        var scan = _svc.Scan(_dir, includeGlobal: true, home: home);
        var g = scan.Skills.SingleOrDefault(s => s.Name == "global-skill");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(g, Is.Not.Null);
            Assert.That(g!.Scope, Is.EqualTo("global"));
            // Entries globais carregam o caminho absoluto.
            Assert.That(g.Path, Does.Contain("fakehome"));
        }
    }

    [Test]
    public void Invalidate_RemoveSoChavesDoWorkdir()
    {
        WriteFile(".claude/skills/inv/SKILL.md", "---\nname: inv\n---\nCorpo.");
        var scan1 = _svc.Scan(_dir, includeGlobal: false);
        Assert.That(scan1.Skills, Has.Count.EqualTo(1));

        // Invalida um workdir diferente — o cache do nosso sobrevive.
        SkillDiscoveryService.Invalidate(_dir + "-outro");
        var aindaCache = _svc.Scan(_dir, includeGlobal: false);
        Assert.That(ReferenceEquals(scan1, aindaCache), Is.True);

        // Invalida o nosso — o próximo scan relê (objeto novo).
        SkillDiscoveryService.Invalidate(_dir);
        var depois = _svc.Scan(_dir, includeGlobal: false);
        Assert.That(ReferenceEquals(scan1, depois), Is.False);
    }

    [Test]
    public void McpJson_ParseCompleto()
    {
        WriteFile(".agents/mcp.json", """
            {"mcpServers":{
              "stdio-one":{"command":"npx","args":["-y","srv",42],"env":{"KEY":"v","IGN":42}},
              "http-one":{"url":"https://mcp.example.com","headers":{"Authorization":"Bearer x"}}
            }}
            """);
        var cfg = SkillDiscoveryService.LoadMcpServers(_dir, home: CriaHomeVazio());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cfg.Servers.Select(s => s.Id), Does.Contain("stdio-one"));
            Assert.That(cfg.Servers.Select(s => s.Id), Does.Contain("http-one"));
            var stdio = cfg.Servers.Single(s => s.Id == "stdio-one");
            Assert.That(stdio.Transport, Is.EqualTo("stdio"));
            Assert.That(stdio.Args, Is.EqualTo(YSrvArray));
            Assert.That(stdio.Env["KEY"], Is.EqualTo("v"));
            var http = cfg.Servers.Single(s => s.Id == "http-one");
            Assert.That(http.Transport, Is.EqualTo("http"));
            Assert.That(http.Headers["Authorization"], Is.EqualTo("Bearer x"));
        }
    }

    [Test]
    public void McpJson_EntradasInvalidas_ViramWarnings()
    {
        WriteFile(".agents/mcp.json", """
            {"mcpServers":{
              "nao-objeto":42,
              "sem-nada":{"timeout":5}
            }}
            """);
        var cfg = SkillDiscoveryService.LoadMcpServers(_dir, home: CriaHomeVazio());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cfg.Servers, Is.Empty);
            Assert.That(cfg.Warnings, Has.Count.EqualTo(2));
            Assert.That(cfg.Warnings[0], Does.Contain("nao-objeto"));
            Assert.That(cfg.Warnings[1], Does.Contain("sem-nada"));
        }
    }

    [Test]
    public void McpJson_InvalidoEVazio()
    {
        WriteFile(".agents/mcp.json", "{ json quebrado ");
        var cfg = SkillDiscoveryService.LoadMcpServers(_dir, home: CriaHomeVazio());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cfg.Servers, Is.Empty);
            Assert.That(cfg.Warnings, Has.Count.EqualTo(1));
            Assert.That(cfg.Warnings[0], Does.Contain("inválido"));
        }

        // Sem a chave mcpServers — zero servers, zero warnings.
        var dir2 = Path.Join(_dir, "w2");
        Directory.CreateDirectory(Path.Join(dir2, ".agents"));
        File.WriteAllText(Path.Join(dir2, ".agents", "mcp.json"), """{"outra":{}}""");
        var cfg2 = SkillDiscoveryService.LoadMcpServers(dir2, home: CriaHomeVazio());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cfg2.Servers, Is.Empty);
            Assert.That(cfg2.Warnings, Is.Empty);
        }
    }

    [Test]
    public void SkillArquivoVazioOuGigante_Ignorado()
    {
        WriteFile(".claude/skills/vazia/SKILL.md", "");
        WriteFile(".claude/skills/gigante/SKILL.md",
            "---\nname: gigante\n---\n" + new string('x', 70 * 1024));
        var scan = _svc.Scan(_dir, includeGlobal: false);
        Assert.That(scan.Skills, Is.Empty);
    }
}
