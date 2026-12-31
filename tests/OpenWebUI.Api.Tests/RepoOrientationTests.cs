using System.Text.Json;
using NUnit.Framework;
using OpenWebUI.Api.Completions.Contributors;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.SystemPrompt;
using OpenWebUI.Infrastructure.ChatTools.Tools;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>Testes do mapa de orientação de repositório.</summary>
[TestFixture]
public class RepoOrientationTests
{
    private string _workspace = null!;

    [SetUp]
    public void SetUp()
    {
        _workspace = Path.Join(Path.GetTempPath(), "repo-orientation-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Join(_workspace, "src"));
        File.WriteAllText(Path.Join(_workspace, "src", "Program.cs"), """
            public class Program
            {
                public static void Main() { }
            }
            """);
        File.WriteAllText(Path.Join(_workspace, "src", "RepoService.cs"), """
            public sealed class RepoService
            {
                public string LoadMap() => "ok";
            }
            """);
        File.WriteAllText(Path.Join(_workspace, "README.md"), "# Demo\n");
        File.WriteAllText(Path.Join(_workspace, ".env"), "TOKEN=secret\n");
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_workspace))
        {
            Directory.Delete(_workspace, recursive: true);
        }
    }

    [Test]
    public void Mapa_IncluiArquivosESimbolosDentroDoBudget()
    {
        var service = new RepoOrientationService();

        var snapshot = service.GetSnapshot(_workspace, budgetChars: 1200);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshot.Map, Does.Contain("<repo_orientation>"));
            Assert.That(snapshot.Map, Does.Contain("src/Program.cs"));
            Assert.That(snapshot.Map, Does.Contain("public sealed class RepoService"));
            Assert.That(snapshot.Map, Has.Length.LessThanOrEqualTo(1250));
            Assert.That(snapshot.EstimatedTokens, Is.GreaterThan(0));
            Assert.That(snapshot.Mode, Is.EqualTo("heuristic"));
        }
    }

    [Test]
    public void Mapa_NaoIncluiArquivosSecretos()
    {
        var service = new RepoOrientationService();

        var snapshot = service.GetSnapshot(_workspace);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshot.Map, Does.Not.Contain(".env"));
            Assert.That(snapshot.Map, Does.Not.Contain("TOKEN=secret"));
        }
    }

    [Test]
    public void Mapa_NaoSegueSymlinksParaForaDoWorkspace()
    {
        // Checkout é conteúdo potencialmente hostil: symlink de arquivo ou de
        // diretório não pode transformar o repo map em leitura arbitrária.
        var outside = Path.Join(Path.GetTempPath(), $"owui-orient-out-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Join(outside, "OutsideSecret.cs"),
            "public class OutsideSecret { }\n");
        File.CreateSymbolicLink(
            Path.Join(_workspace, "src", "linked-secret.cs"),
            Path.Join(outside, "OutsideSecret.cs"));
        Directory.CreateSymbolicLink(
            Path.Join(_workspace, "linked-dir"), outside);
        try
        {
            var snapshot = new RepoOrientationService().GetSnapshot(_workspace);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(snapshot.Map, Does.Not.Contain("OutsideSecret"));
                Assert.That(snapshot.Map, Does.Not.Contain("linked-secret.cs"));
                Assert.That(snapshot.Map, Does.Not.Contain("linked-dir"));
            }
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Test]
    public void Mapa_RaizSymlink_NaoEnumeraForaDoWorkspace()
    {
        // Mesmo que o diretório raiz do checkout seja substituído por symlink,
        // o repo map automático não pode virar leitura arbitrária do host.
        var outside = Path.Join(Path.GetTempPath(), $"owui-orient-root-{Guid.NewGuid():N}");
        var link = Path.Join(Path.GetTempPath(), $"owui-orient-root-link-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Join(outside, "OutsideRootSecret.cs"),
            "public class OutsideRootSecret { }\n");
        Directory.CreateSymbolicLink(link, outside);
        try
        {
            var snapshot = new RepoOrientationService().GetSnapshot(link);

            Assert.That(snapshot.Map, Does.Not.Contain("OutsideRootSecret"));
        }
        finally
        {
            Directory.Delete(link);
            Directory.Delete(outside, recursive: true);
        }
    }

    /// <summary>Branch do TryGetInfo extraído: arquivo vazio (0 bytes)
    /// não entra no scan nem no mapa.</summary>
    [Test]
    public void Mapa_ArquivoVazio_NaoEntraNoScan()
    {
        File.WriteAllText(Path.Join(_workspace, "vazio.cs"), string.Empty);
        File.WriteAllText(Path.Join(_workspace, "cheio.cs"), "public class Cheio { }");
        var service = new RepoOrientationService();

        var snapshot = service.GetSnapshot(_workspace, forceRefresh: true);

        Assert.That(snapshot.Map, Does.Not.Contain("vazio.cs"));
    }

    [Test]
    public void Cache_ReutilizaMapaQuandoNadaMuda()
    {
        var service = new RepoOrientationService();

        var first = service.GetSnapshot(_workspace);
        var second = service.GetSnapshot(_workspace);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Cache, Is.EqualTo("miss"));
            Assert.That(second.Cache, Is.EqualTo("hit"));
            Assert.That(second.Map, Is.EqualTo(first.Map));
        }
    }

    [Test]
    public void Cache_InvalidaIncrementalmenteQuandoArquivoMuda()
    {
        var service = new RepoOrientationService();
        var first = service.GetSnapshot(_workspace);
        Thread.Sleep(20);
        File.WriteAllText(Path.Join(_workspace, "src", "NewService.cs"), """
            public class NewService
            {
                public int Run() => 1;
            }
            """);

        var second = service.GetSnapshot(_workspace);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.Cache, Is.EqualTo("miss"));
            Assert.That(second.Map, Is.Not.EqualTo(first.Map));
            Assert.That(second.Map, Does.Contain("NewService.cs"));
            Assert.That(second.FilesExtracted, Is.EqualTo(1), "apenas o arquivo novo deveria ser reextraído");
        }
    }


    [Test]
    public void Varredura_IgnoraDiretoriosPesadosAntesDoCap()
    {
        var heavy = Path.Join(_workspace, "node_modules", "junk");
        Directory.CreateDirectory(heavy);
        for (var i = 0; i < 520; i++)
        {
            File.WriteAllText(Path.Join(heavy, $"m{i}.js"), "export function x() {}\n");
        }

        var snapshot = new RepoOrientationService().GetSnapshot(_workspace);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshot.Map, Does.Contain("src/Program.cs"));
            Assert.That(snapshot.Map, Does.Not.Contain("node_modules"));
        }
    }

    [Test]
    public async Task Tool_ShowRefreshEStatsRetornamContrato()
    {
        var service = new RepoOrientationService();
        var tool = new RepoMapBuiltinTool(service);
        var context = Contexto();

        var show = await tool.ExecuteAsync(Args(new { op = "show" }), context, CancellationToken.None);
        var stats = await tool.ExecuteAsync(Args(new { op = "stats" }), context, CancellationToken.None);
        var refresh = await tool.ExecuteAsync(Args(new { op = "refresh" }), context, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(show.Text, Does.Contain("<repo_orientation>"));
            Assert.That(stats.Text, Does.Contain("cache="));
            Assert.That(stats.Text, Does.Contain("tokens≈"));
            Assert.That(refresh.Text, Does.Contain("src/Program.cs"));
            Assert.That(tool.Tier, Is.EqualTo(ApprovalTier.Read));
            Assert.That(tool.SafeInParallel, Is.True);
        }
    }

    [Test]
    public async Task Tool_OpInvalidaRetornaErroAmigavel()
    {
        var tool = new RepoMapBuiltinTool(new RepoOrientationService());

        var result = await tool.ExecuteAsync(
            Args(new { op = "delete" }), Contexto(), CancellationToken.None);

        Assert.That(result.Text, Does.Contain("use show, refresh ou stats"));
    }


    [Test]
    public async Task Contributor_ComBinding_InjetaMapa()
    {
        var contributor = new RepoOrientationContributor(new RepoOrientationService());
        var ctx = Ctx(comBinding: true);

        var blocks = await contributor.ContributeAsync(ctx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blocks, Has.Count.EqualTo(1));
            Assert.That(blocks[0], Does.Contain("<repo_orientation>"));
            Assert.That(blocks[0], Does.Contain("src/Program.cs"));
            Assert.That(contributor.CacheTier, Is.EqualTo(PromptCacheTier.Dynamic));
        }
    }

    [Test]
    public async Task Contributor_SemBinding_NaoInjetaMapa()
    {
        var contributor = new RepoOrientationContributor(new RepoOrientationService());

        var blocks = await contributor.ContributeAsync(Ctx(comBinding: false));

        Assert.That(blocks, Is.Empty);
    }

    private PromptContext Ctx(bool comBinding) => new()
    {
        Request = new ChatCompletionRequest(
            "model", [new ChatCompletionMessage("user", "oi")], Stream: true),
        User = new User { Id = "u1", Name = "U", Email = "u@c.local" },
        LastUserText = "oi",
        Model = "model",
        Ct = CancellationToken.None,
        BindingFactory = _ => Task.FromResult<WorkspaceRepoBinding?>(
            comBinding ? new WorkspaceRepoBinding("owner/repo", "main", ".") : null),
        WorkdirFactory = _ => Task.FromResult(_workspace),
    };

    private BuiltinToolContext Contexto() => new(
        UserId: "u1", ChatId: "c1", RunId: "r1",
        WorkspacePath: _workspace, UploadDir: _workspace);

    private static JsonElement Args(object value) =>
        JsonSerializer.SerializeToElement(value);
}
