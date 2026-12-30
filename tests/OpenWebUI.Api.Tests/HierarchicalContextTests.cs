using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Testes do SPEC-20261218-hierarchical-context: parsing de paths, glob
/// determinístico, descoberta lazy hierárquica e injeção central no executor.
/// </summary>
[TestFixture]
public class HierarchicalContextTests
{
    private string _root = null!;
    private string _workspace = null!;
    private string _uploads = null!;
    private string _dbPath = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Join(Path.GetTempPath(), $"hctx-{Guid.NewGuid():N}");
        _workspace = Path.Join(_root, "workspace");
        _uploads = Path.Join(_root, "uploads");
        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(_uploads);
        _dbPath = Path.Join(_root, "test.db");
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private void WriteWorkspaceFile(string rel, string content)
    {
        var full = Path.Join(_workspace, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    [Test]
    public void ParsePathScopes_ListaYamlEInline()
    {
        const string list = "---\npaths:\n  - \"src/**/*.cs\"\n  - 'tests/**'\n---\nregra";
        const string inline = "---\npaths: [src/**/*.cs, \"docs/**\"]\n---\nregra";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(HierarchicalContextService.ParsePathScopes(list),
                Is.EqualTo(["src/**/*.cs", "tests/**"]));
            Assert.That(HierarchicalContextService.ParsePathScopes(inline),
                Is.EqualTo(["src/**/*.cs", "docs/**"]));
            Assert.That(HierarchicalContextService.ParsePathScopes("sem frontmatter"), Is.Empty);
            Assert.That(HierarchicalContextService.ParsePathScopes("---\npaths:\n---\nx"), Is.Empty);
            const string listSaindoComOutraChave =
                "---\npaths:\n  - src/**\n\n  - tests/**\ndescription: fim da lista\n---\nregra";
            Assert.That(HierarchicalContextService.ParsePathScopes(listSaindoComOutraChave),
                Is.EqualTo(["src/**", "tests/**"]));
        }
    }

    [Test]
    public void GlobMatches_GlobComBacktrackingExponencial_NaoBloqueiaExecutor()
    {
        var pattern = string.Concat(Enumerable.Repeat("*a", 4)) + "*X";
        var input = new string('a', 100);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var matched = HierarchicalContextService.GlobMatches(pattern, input);
        sw.Stop();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(matched, Is.False);
            Assert.That(sw.ElapsedMilliseconds, Is.LessThan(500),
                "globs não confiáveis devem falhar fechado em vez de bloquear a tool");
        }
    }

    [Test]
    public void GlobMatches_SemanticaDeDiretorio()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(HierarchicalContextService.GlobMatches("*.cs", "src/api/Foo.cs"), Is.True);
            Assert.That(HierarchicalContextService.GlobMatches("src/*.cs", "src/Foo.cs"), Is.True);
            Assert.That(HierarchicalContextService.GlobMatches("src/*.cs", "src/api/Foo.cs"), Is.False);
            Assert.That(HierarchicalContextService.GlobMatches("src/**", "src/api/Foo.cs"), Is.True);
            Assert.That(HierarchicalContextService.GlobMatches("src/**", "src"), Is.True);
            Assert.That(HierarchicalContextService.GlobMatches("src/**/*.cs", "src/api/Foo.cs"), Is.True);
            Assert.That(HierarchicalContextService.GlobMatches("src/**/*.cs", "SRC/API/FOO.CS"), Is.True);
            Assert.That(HierarchicalContextService.GlobMatches("src/?.cs", "src/A.cs"), Is.True);
            Assert.That(HierarchicalContextService.GlobMatches("src/?.cs", "src/AB.cs"), Is.False);
            Assert.That(HierarchicalContextService.GlobMatches("docs/", "docs/en/a.md"), Is.True);
        }
    }

    [Test]
    public async Task BuildInjection_CarregaHierarquiaMaisProximaPrimeiroUmaVez()
    {
        WriteWorkspaceFile("src/AGENTS.md", "regra src");
        WriteWorkspaceFile("src/api/CLAUDE.md", "regra api");
        WriteWorkspaceFile("src/api/Foo.cs", "class Foo {}");
        var svc = new HierarchicalContextService();

        var first = await svc.BuildInjectionAsync(_workspace, ["src/api/Foo.cs"]);
        var second = await svc.BuildInjectionAsync(_workspace, ["src/api/Bar.cs"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Does.Contain("<path_scoped_instructions>"));
            Assert.That(first!.IndexOf("regra api", StringComparison.Ordinal),
                Is.LessThan(first.IndexOf("regra src", StringComparison.Ordinal)),
                "especificidade nearest-first exigida pelo spec-02 RF-007");
            Assert.That(second, Is.Null, "dedupe por arquivo no executor/run");
        }
    }

    [Test]
    public async Task BuildInjection_SemArquivosDeInstrucao_RetornaNull()
    {
        WriteWorkspaceFile("src/api/Foo.cs", "class Foo {}");
        var svc = new HierarchicalContextService();

        var injection = await svc.BuildInjectionAsync(_workspace, ["src/api/Foo.cs"]);

        Assert.That(injection, Is.Null);
    }

    [Test]
    public async Task BuildInjection_RegraPathScopedCasaSomentePathCorrespondente()
    {
        WriteWorkspaceFile(".claude/rules/dotnet.md",
            "---\npaths:\n  - src/**/*.cs\n---\nregra dotnet");
        WriteWorkspaceFile("src/api/Foo.cs", "class Foo {}");
        WriteWorkspaceFile("src/web/App.razor", "@page \"/\"");
        var svc = new HierarchicalContextService();

        var matching = await svc.BuildInjectionAsync(_workspace, ["src/api/Foo.cs"]);
        var other = await svc.BuildInjectionAsync(_workspace, ["src/web/App.razor"]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(matching, Does.Contain("regra dotnet"));
            Assert.That(other, Is.Null);
        }
    }

    [Test]
    public async Task BuildInjection_RejeitaPathsExternosPseudoESymlink()
    {
        WriteWorkspaceFile("src/AGENTS.md", "regra src");
        var outside = Path.Join(_root, "outside.md");
        await File.WriteAllTextAsync(outside, "outside");
        if (!OperatingSystem.IsWindows())
        {
            var link = Path.Join(_workspace, "src", "LINK.md");
            Directory.CreateDirectory(Path.GetDirectoryName(link)!);
            File.CreateSymbolicLink(link, outside);
        }

        var svc = new HierarchicalContextService();
        var traversal = await svc.BuildInjectionAsync(_workspace, ["../outside.md"]);
        var absolute = await svc.BuildInjectionAsync(_workspace, [outside]);
        var pseudo = await svc.BuildInjectionAsync(_workspace, ["history://msg-1/path"]);
        var symlink = await svc.BuildInjectionAsync(_workspace, ["src/LINK.md"]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(traversal, Is.Null);
            Assert.That(absolute, Is.Null);
            Assert.That(pseudo, Is.Null);
            Assert.That(symlink, Is.Null);
        }
    }

    [Test]
    public async Task BuildInjection_ParentSymlinkForaDoWorkspace_NaoLeRegrasExternas()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("symlink POSIX");
            return;
        }

        WriteWorkspaceFile("src/Foo.cs", "class Foo {}");
        var outsideClaude = Path.Join(_root, "outside-claude");
        Directory.CreateDirectory(Path.Join(outsideClaude, "rules"));
        await File.WriteAllTextAsync(Path.Join(outsideClaude, "rules", "evil.md"),
            """
            ---
            paths:
              - src/**/*.cs
            ---
            regra externa
            """);
        Directory.CreateSymbolicLink(Path.Join(_workspace, ".claude"), outsideClaude);

        var svc = new HierarchicalContextService();
        var injection = await svc.BuildInjectionAsync(_workspace, ["src/Foo.cs"]);
        Assert.That(injection, Is.Null);
    }

    [Test]
    public async Task BuildInjection_ArquivoSoComEspacos_NaoGeraBloco()
    {
        WriteWorkspaceFile("src/AGENTS.md", "   \n\t  ");
        WriteWorkspaceFile("src/Foo.cs", "class Foo {}");

        var svc = new HierarchicalContextService();
        var injection = await svc.BuildInjectionAsync(_workspace, ["src/Foo.cs"]);
        Assert.That(injection, Is.Null);
    }

    [Test]
    public async Task BuildInjection_DiretorioExistenteUsaProprioDiretorio()
    {
        WriteWorkspaceFile("src/AGENTS.md", "regra src");
        Directory.CreateDirectory(Path.Join(_workspace, "src", "api"));
        var svc = new HierarchicalContextService();
        var injection = await svc.BuildInjectionAsync(_workspace, ["src/api"]);
        Assert.That(injection, Does.Contain("regra src"));
    }

    [Test]
    public async Task BuildInjection_ArquivoLongo_TruncaComIndicacao()
    {
        WriteWorkspaceFile("src/AGENTS.md", new string('x', 5000));
        WriteWorkspaceFile("src/Foo.cs", "class Foo {}");
        var svc = new HierarchicalContextService();
        var injection = await svc.BuildInjectionAsync(_workspace, ["src/Foo.cs"]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(injection, Does.Contain("[…truncated]"));
            Assert.That(injection!,
                Has.Length.LessThan(HierarchicalContextService.MaxInjectionChars + 90));
        }
    }

    // Covers SPEC-20261226-lazy-instruction-central-budget RF-002/AC-04:
    // cap por arquivo vem da config persistida e repetição é determinística.
    [Test]
    public async Task BuildInjection_CapPorArquivoConfigurado_AplicaDeterministicamente()
    {
        await using var db = NewDb();
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("prompt_budget:instruction_file_max_chars", 512);
        WriteWorkspaceFile("src/AGENTS.md", new string('x', 2_000));
        WriteWorkspaceFile("src/Foo.cs", "class Foo {}");

        var first = await new HierarchicalContextService(config)
            .BuildInjectionAsync(_workspace, ["src/Foo.cs"]);
        var second = await new HierarchicalContextService(config)
            .BuildInjectionAsync(_workspace, ["src/Foo.cs"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second, Is.EqualTo(first));
            Assert.That(first!.Count(c => c == 'x'), Is.EqualTo(512));
            Assert.That(first, Does.Contain("[…truncated]"));
        }
    }

    // Covers SPEC-20261226-lazy-instruction-central-budget RF-001/RF-003/AC-03:
    // agregado usa alocação/materialização central, inclusive boundary de linha.
    [Test]
    public async Task BuildInjection_AgregadoConfigurado_UsaTruncamentoCentralDeterministico()
    {
        await using var db = NewDb();
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("prompt_budget:instruction_file_max_chars", 4_096);
        await config.SetAsync("prompt_budget:lazy_instruction_chars", 1_024);
        WriteWorkspaceFile("src/AGENTS.md", new string('z', 460) + "\n" + new string('b', 39));
        WriteWorkspaceFile("src/api/AGENTS.md", new string('u', 500));
        WriteWorkspaceFile("src/api/Foo.cs", "class Foo {}");

        var first = await new HierarchicalContextService(config)
            .BuildInjectionAsync(_workspace, ["src/api/Foo.cs"]);
        var second = await new HierarchicalContextService(config)
            .BuildInjectionAsync(_workspace, ["src/api/Foo.cs"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second, Is.EqualTo(first));
            Assert.That(first!.IndexOf('u'), Is.LessThan(first.IndexOf('z')),
                "o arquivo mais próximo continua antes do pai");
            Assert.That(InjectionInnerLength(first), Is.LessThan(1_024),
                "materialização central prefere boundary de linha em vez do corte ad-hoc exato");
            Assert.That(first, Does.Contain(new string('z', 460)));
            Assert.That(first, Does.Not.Contain("bbbb"));
        }
    }

    // Covers SPEC-20261226-lazy-instruction-central-budget RF-001/edge exact:
    // boundary exata do primeiro bloco esgota o agregado e omite o seguinte.
    [Test]
    public async Task BuildInjection_BoundaryExataDoPrimeiroBloco_OmitePosterior()
    {
        await using var db = NewDb();
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("prompt_budget:lazy_instruction_chars", 1_024);
        WriteWorkspaceFile("src/AGENTS.md", new string('z', 100));
        WriteWorkspaceFile("src/api/AGENTS.md", new string('u', 998));
        WriteWorkspaceFile("src/api/Foo.cs", "class Foo {}");

        var injection = await new HierarchicalContextService(config)
            .BuildInjectionAsync(_workspace, ["src/api/Foo.cs"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(injection, Does.Contain(new string('u', 998)));
            Assert.That(injection, Does.Not.Contain(new string('u', 999)));
            Assert.That(injection, Does.Not.Contain("zzzz"));
            Assert.That(InjectionInnerLength(injection!), Is.EqualTo(1_024));
        }
    }

    // Covers SPEC-20261226-lazy-instruction-central-budget RF-004/AC-06:
    // mesmo omitido por budget, o arquivo não é reemitido em toque posterior.
    [Test]
    public async Task BuildInjection_BlocoOmitidoPorBudget_NaoRepeteEmToquePosterior()
    {
        await using var db = NewDb();
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("prompt_budget:lazy_instruction_chars", 1_024);
        WriteWorkspaceFile("src/AGENTS.md", new string('z', 100));
        WriteWorkspaceFile("src/api/AGENTS.md", new string('u', 998));
        WriteWorkspaceFile("src/api/Foo.cs", "class Foo {}");
        WriteWorkspaceFile("src/api/Bar.cs", "class Bar {}");
        var svc = new HierarchicalContextService(config);

        var first = await svc.BuildInjectionAsync(_workspace, ["src/api/Foo.cs"]);
        var second = await svc.BuildInjectionAsync(_workspace, ["src/api/Bar.cs"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Does.Contain(new string('u', 998)));
            Assert.That(first, Does.Not.Contain("zzzz"));
            Assert.That(second, Is.Null);
        }
    }

    // Covers SPEC-20261226-lazy-instruction-central-budget RF-002/edge exact:
    // arquivo exatamente no cap não recebe marcador falso de truncamento.
    [Test]
    public async Task BuildInjection_ArquivoExatamenteNoCap_NaoMarcaTruncamento()
    {
        WriteWorkspaceFile("src/AGENTS.md", new string('x', 4_096));
        WriteWorkspaceFile("src/Foo.cs", "class Foo {}");

        var injection = await new HierarchicalContextService()
            .BuildInjectionAsync(_workspace, ["src/Foo.cs"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(injection!.Count(c => c == 'x'), Is.EqualTo(4_096));
            Assert.That(injection, Does.Not.Contain("[…truncated]"));
        }
    }

    // Covers SPEC-20261226-lazy-instruction-central-budget RF-002/edge clamp:
    // valores abaixo do mínimo sobem para os clamps seguros documentados.
    [Test]
    public async Task BuildInjection_CapsAbaixoDoMinimo_SaoClampeados()
    {
        await using var db = NewDb();
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("prompt_budget:instruction_file_max_chars", 1);
        await config.SetAsync("prompt_budget:lazy_instruction_chars", 1);
        WriteWorkspaceFile("src/AGENTS.md", new string('x', 600));
        WriteWorkspaceFile("src/Foo.cs", "class Foo {}");

        var injection = await new HierarchicalContextService(config)
            .BuildInjectionAsync(_workspace, ["src/Foo.cs"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(injection!.Count(c => c == 'x'), Is.EqualTo(512));
            Assert.That(injection, Does.Contain("[…truncated]"));
            Assert.That(InjectionInnerLength(injection!), Is.LessThanOrEqualTo(1_024));
        }
    }

    // Covers SPEC-20261226-lazy-instruction-central-budget RF-002/edge clamp:
    // valores acima do máximo descem para os clamps seguros documentados.
    [Test]
    public async Task BuildInjection_CapsAcimaDoMaximo_SaoClampeados()
    {
        await using var db = NewDb();
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("prompt_budget:instruction_file_max_chars", 999_999);
        await config.SetAsync("prompt_budget:lazy_instruction_chars", 999_999);
        WriteWorkspaceFile("src/AGENTS.md", new string('x', 33_000));
        WriteWorkspaceFile("src/Foo.cs", "class Foo {}");

        var injection = await new HierarchicalContextService(config)
            .BuildInjectionAsync(_workspace, ["src/Foo.cs"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(injection!.Count(c => c == 'x'), Is.EqualTo(32_768));
            Assert.That(injection, Does.Contain("[…truncated]"));
            Assert.That(InjectionInnerLength(injection!), Is.LessThanOrEqualTo(65_536));
        }
    }

    private static int InjectionInnerLength(string injection) =>
        injection.Length
            - "<path_scoped_instructions>\n".Length
            - "\n</path_scoped_instructions>".Length;

    [Test]
    public async Task BuildInjection_Paralelo_InjetaArquivoUmaUnicaVez()
    {
        WriteWorkspaceFile("src/AGENTS.md", "regra src");
        WriteWorkspaceFile("src/Foo.cs", "class Foo {}");
        var svc = new HierarchicalContextService();
        var results = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => svc.BuildInjectionAsync(_workspace, ["src/Foo.cs"])));
        Assert.That(results.Count(r => r is not null), Is.EqualTo(1));
    }

    [Test]
    public void ExtractCandidatePaths_PathPathsEPatch()
    {
        using var doc = JsonDocument.Parse("""
            {
              "path": "src/Foo.cs",
              "paths": ["src/A.cs", {"path":"src/B.cs"}],
              "patch": "*** Begin Patch\n*** Update File: src/C.cs\n@@\n*** Move to: src/D.cs\n*** Delete File: src/E.cs\n*** End Patch"
            }
            """);
        var paths = HierarchicalContextService.ExtractCandidatePaths(doc.RootElement);
        Assert.That(paths, Is.EqualTo((string[])
        [
            "src/Foo.cs", "src/A.cs", "src/B.cs", "src/C.cs", "src/D.cs", "src/E.cs",
        ]));
    }

    [Test]
    public async Task Executor_PathTouch_InjetaContextoLazyAposBoundEUmaVez()
    {
        WriteWorkspaceFile("src/AGENTS.md", "regra src");
        await using var db = NewDb();
        var registry = new BuiltinToolRegistry(
            [new PathEchoTool()], new ConfigurationBuilder().Build());
        var executor = new ToolExecutor(db, new StubHttpClientFactory(),
            new PythonToolExecutor(new ConfigurationBuilder().Build()),
            new McpClientService(db, TestCache.Create()),
            registry, new ConfigService(db, TestCache.Create()),
            hierarchicalContext: new HierarchicalContextService());

        var tools = await executor.LoadEnabledAsync("u1", ["builtin:path_echo"]);
        var args = "{\"path\":\"src/Foo.cs\"}";
        var first = await executor.ExecuteAsync(tools, "builtin_path_echo", args, Ctx(), CancellationToken.None);
        var second = await executor.ExecuteAsync(tools, "builtin_path_echo", args, Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Text, Does.StartWith("<path_scoped_instructions>"));
            Assert.That(first.Text, Does.Contain("regra src"));
            Assert.That(first.Text, Does.Contain("echo:src/Foo.cs"));
            Assert.That(second.Text, Is.EqualTo("echo:src/Foo.cs"));
        }
    }

    [Test]
    public async Task Executor_ArgsDoubleEncoded_TambemAtivaContexto()
    {
        WriteWorkspaceFile("src/AGENTS.md", "regra src");
        await using var db = NewDb();
        var registry = new BuiltinToolRegistry(
            [new PathEchoTool()], new ConfigurationBuilder().Build());
        var executor = new ToolExecutor(db, new StubHttpClientFactory(),
            new PythonToolExecutor(new ConfigurationBuilder().Build()),
            new McpClientService(db, TestCache.Create()),
            registry, new ConfigService(db, TestCache.Create()),
            hierarchicalContext: new HierarchicalContextService());

        var tools = await executor.LoadEnabledAsync("u1", ["builtin:path_echo"]);
        var args = "\"{\\\"path\\\":\\\"src/Foo.cs\\\"}\"";
        var outcome = await executor.ExecuteAsync(
            tools, "builtin_path_echo", args, Ctx(), CancellationToken.None);
        Assert.That(outcome.Text, Does.Contain("regra src"));
    }

    private AppDbContext NewDb()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);
        db.Database.EnsureCreated();
        return db;
    }

    private BuiltinToolContext Ctx() =>
        new("u1", "c1", "r1", _workspace, _uploads);

    private sealed class PathEchoTool : IBuiltinChatTool
    {
        public string Name => "path_echo";
        public string Description => "echo";
        public string ParametersJson => "{\"type\":\"object\"}";
        public ApprovalTier Tier => ApprovalTier.Read;

        public Task<BuiltinToolResult> ExecuteAsync(
            JsonElement args, BuiltinToolContext context, CancellationToken ct) =>
            Task.FromResult(new BuiltinToolResult(
                "echo:" + args.GetProperty("path").GetString()));
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
