using Microsoft.Extensions.Configuration;
using OpenWebUI.Api.Completions.Contributors;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Services;
using OpenWebUI.Infrastructure.SystemPrompt;

namespace OpenWebUI.Api.Tests;

/// <summary>Testes do SPEC-20261210-token-optimization.</summary>
public class TokenOptimizationTests
{
    private static readonly string[] RewriteGitStatusArray = new[] { "rewrite", "--", "git status" };

    private static readonly string[] ExpectedFileNames = new[] { "rtk", "rtk" };

    [Test]
    public async Task Rewrite_RtkExit0ComStdout_UsaComandoReescrito()
    {
        // Covers RF-004/AC-03: stdout de `rtk rewrite` substitui o comando.
        var runner = new FakeRunner(
            new TokenOptimizerProcessResult(0, "rtk 1.3.0\n", "", false),
            new TokenOptimizerProcessResult(0, "rtk git status\n", "", false));
        var service = new TokenOptimizationService(runner: runner);

        var rewritten = await service.RewriteShellCommandAsync("git status", default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rewritten, Is.EqualTo("rtk git status"));
            Assert.That(runner.Calls.Select(c => c.FileName), Is.EqualTo(ExpectedFileNames));
            Assert.That(runner.Calls[1].Arguments, Is.EqualTo(RewriteGitStatusArray));
        }
    }

    [Test]
    public async Task Rewrite_RtkExit3ComStdout_UsaComandoReescrito()
    {
        // Covers RF-005/AC-03: exit 3 com stdout também é sucesso.
        var runner = new FakeRunner(
            new TokenOptimizerProcessResult(0, "rtk 1.3.0\n", "", false),
            new TokenOptimizerProcessResult(3, "rtk cargo test\n", "", false));
        var service = new TokenOptimizationService(runner: runner);

        var rewritten = await service.RewriteShellCommandAsync("cargo test", default);

        Assert.That(rewritten, Is.EqualTo("rtk cargo test"));
    }

    [Test]
    public async Task Rewrite_RtkFalhaOuSemStdout_MantemComandoOriginal()
    {
        // Covers RF-005/AC-04: rewrite falha aberto para o comando original.
        foreach (var rewriteResult in new[]
        {
            new TokenOptimizerProcessResult(1, "", "", false),
            new TokenOptimizerProcessResult(2, "", "", false),
            new TokenOptimizerProcessResult(0, "", "", false),
            new TokenOptimizerProcessResult(0, "rtk x\n", "", true),
        })
        {
            var runner = new FakeRunner(
                new TokenOptimizerProcessResult(0, "rtk 1.3.0\n", "", false),
                rewriteResult);
            var service = new TokenOptimizationService(runner: runner);

            var rewritten = await service.RewriteShellCommandAsync("git log", default);

            Assert.That(rewritten, Is.EqualTo("git log"));
        }
    }

    [Test]
    public async Task Rewrite_RtkAntigo_MantemComandoOriginalENaoTentaRewrite()
    {
        // Covers RF-005: versão anterior a 0.25.0 é incompatível; versão
        // malformada/inesperada também falha aberta em vez de quebrar shell_exec.
        foreach (var versionOutput in new[]
        {
            "rtk 0.24.0\n",
            "rtk 999999999999999999999999.0.0\n",
        })
        {
            var runner = new FakeRunner(
                new TokenOptimizerProcessResult(0, versionOutput, "", false));
            var service = new TokenOptimizationService(runner: runner);

            var rewritten = await service.RewriteShellCommandAsync("git log", default);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(rewritten, Is.EqualTo("git log"));
                Assert.That(runner.Calls, Has.Count.EqualTo(1));
            }
        }
    }

    [Test]
    public async Task Rewrite_RtkDisabledNoAmbiente_NaoInvocaRtk()
    {
        // Covers RF-004/RF-005: RTK_DISABLED=1 é escape hatch documentado pelo
        // contrato de embedding e vence mesmo com os toggles ligados.
        var previous = Environment.GetEnvironmentVariable("RTK_DISABLED");
        Environment.SetEnvironmentVariable("RTK_DISABLED", "1");
        try
        {
            var runner = new FakeRunner();
            var service = new TokenOptimizationService(runner: runner);

            var rewritten = await service.RewriteShellCommandAsync("git status", default);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(rewritten, Is.EqualTo("git status"));
                Assert.That(runner.Calls, Is.Empty);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("RTK_DISABLED", previous);
        }
    }

    [Test]
    public async Task Rewrite_ComandoRecuperacao_NaoPassaPeloRtk()
    {
        // Covers RF-006/AC-10: recuperação precisa executar byte-exata; se o
        // próprio RTK filtrar `caveman retrieve`/`rtk recall`, o conteúdo
        // recuperado já chega comprimido antes mesmo do pós-processo Caveman.
        foreach (var command in new[]
        {
            "caveman retrieve ccr_123",
            "caveman tools retrieve ccr_123",
            "rtk recall abc123 --full",
        })
        {
            var runner = new FakeRunner(
                new TokenOptimizerProcessResult(0, "rtk 1.3.0\n", "", false),
                new TokenOptimizerProcessResult(0, "rtk rewritten\n", "", false));
            var service = new TokenOptimizationService(runner: runner);

            var rewritten = await service.RewriteShellCommandAsync(command, default);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(rewritten, Is.EqualTo(command));
                Assert.That(runner.Calls, Is.Empty,
                    "nenhuma chamada RTK pode ficar entre a recuperação e o output exato");
            }
        }
    }

    private static readonly string[] ExpectedArguments = new[] { "tools", "shrink" };

    [Test]
    public async Task Compress_SaidaMenor_UsaResultadoComprimido()
    {
        // Covers RF-006/AC-01: compressão vencedora substitui a saída.
        var original = new string('x', 4_000);
        var compressed = new string('y', 500) + "\n‹caveman: recover: caveman retrieve ccr_abc›\n";
        var runner = new FakeRunner(
            new TokenOptimizerProcessResult(0, "caveman 5.1.0\n", "", false),
            new TokenOptimizerProcessResult(0, compressed, "{}", false));
        var service = new TokenOptimizationService(runner: runner);

        var result = await service.CompressShellOutputAsync(original, default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(compressed));
            Assert.That(runner.Calls[1].FileName, Is.EqualTo("caveman"));
            Assert.That(runner.Calls[1].Arguments, Is.EqualTo(ExpectedArguments));
            Assert.That(runner.Calls[1].Stdin, Is.EqualTo(original));
        }
    }

    [Test]
    public async Task Compress_FalhaOuResultadoMaior_MantemSaidaOriginal()
    {
        // Covers RF-006/AC-02: compressão falha aberto e só vence quando reduz bytes.
        var original = new string('x', 4_000);
        foreach (var compressResult in new[]
        {
            new TokenOptimizerProcessResult(1, "", "erro", false),
            new TokenOptimizerProcessResult(0, new string('z', 5_000), "", false),
            new TokenOptimizerProcessResult(0, "", "", false),
            new TokenOptimizerProcessResult(0, "small", "", true),
        })
        {
            var runner = new FakeRunner(
                new TokenOptimizerProcessResult(0, "caveman 5.1.0\n", "", false),
                compressResult);
            var service = new TokenOptimizationService(runner: runner);

            var result = await service.CompressShellOutputAsync(original, default);

            Assert.That(result, Is.EqualTo(original));
        }
    }

    [Test]
    public async Task MasterDisabled_NaoInvocaOtimizadores()
    {
        // Covers RF-003/AC-05: master desligada desativa RTK e Caveman.
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TokenOptimization:Enabled"] = "false",
        }).Build();
        var runner = new FakeRunner();
        var service = new TokenOptimizationService(configuration: config, runner: runner);

        var rewritten = await service.RewriteShellCommandAsync("git status", default);
        var compressed = await service.CompressShellOutputAsync(new string('x', 4_000), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rewritten, Is.EqualTo("git status"));
            Assert.That(compressed, Is.EqualTo(new string('x', 4_000)));
            Assert.That(runner.Calls, Is.Empty);
        }
    }

    [Test]
    public async Task FlagsGranulares_DesligamApenasFerramentaCorrespondente()
    {
        // Covers RF-001/RF-002: flags granulares independentes por ambiente/configuração.
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TokenOptimization:Rtk"] = "false",
        }).Build();
        var runner = new FakeRunner(
            new TokenOptimizerProcessResult(0, "caveman 5.1.0\n", "", false),
            new TokenOptimizerProcessResult(0, "small", "{}", false));
        var service = new TokenOptimizationService(configuration: config, runner: runner);

        var rewritten = await service.RewriteShellCommandAsync("git status", default);
        var compressed = await service.CompressShellOutputAsync(new string('x', 4_000), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rewritten, Is.EqualTo("git status"));
            Assert.That(compressed, Is.EqualTo("small"));
            Assert.That(runner.Calls.Select(c => c.FileName), Does.Not.Contain("rtk"));
        }
    }

    [Test]
    public void ExecutableResolver_PathMuda_ResolveNovamente()
    {
        // Covers RF-004/RF-006: o cache de resolução não pode congelar um PATH
        // antigo, senão a instalação manual das ferramentas exigiria reinício
        // do host para passar a ser vista.
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("o teste cria arquivos em PATH POSIX");
        }
        var root = Path.Join(Path.GetTempPath(), "resolver-" + Guid.NewGuid().ToString("N"));
        var first = Path.Join(root, "first");
        var second = Path.Join(root, "second");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        const string name = "tokenopt-cache-probe";
        var firstPath = Path.Join(first, name);
        var secondPath = Path.Join(second, name);
        File.WriteAllText(firstPath, "");
        File.WriteAllText(secondPath, "");
        var previousPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", first);
            Assert.That(ExecutableResolver.Resolve(name), Is.EqualTo(firstPath));

            Environment.SetEnvironmentVariable("PATH", second);
            Assert.That(ExecutableResolver.Resolve(name), Is.EqualTo(secondPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", previousPath);
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task ProcessRunner_ComBinariosFake_ExecutaRewriteECompressaoReais()
    {
        // Covers RF-004/RF-006/RF-007: além do runner fake, prova o caminho de
        // processo real (stdout, stdin, exit code e ausência de shell) com
        // binários temporários controlados no PATH.
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("o teste cria scripts POSIX executáveis");
        }
        var dir = Path.Join(Path.GetTempPath(), "tokenopt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var rtk = Path.Join(dir, "rtk");
        var caveman = Path.Join(dir, "caveman");
        await File.WriteAllTextAsync(rtk, """
            #!/bin/sh
            if [ "${1:-}" = "--version" ]; then printf 'rtk 1.3.0'; exit 0; fi
            if [ "${1:-}" = "rewrite" ]; then printf 'rtk git status'; exit 3; fi
            exit 1
            """);
        await File.WriteAllTextAsync(caveman, """
            #!/bin/sh
            if [ "${1:-}" = "--version" ]; then printf '{"version":"5.1.0"}'; exit 0; fi
            if [ "${1:-}" = "tools" ] && [ "${2:-}" = "shrink" ]; then
                input=$(cat)
                if [ -n "$input" ]; then printf 'compressed-real'; exit 0; fi
            fi
            exit 1
            """);
        await MakeExecutableAsync(rtk);
        await MakeExecutableAsync(caveman);

        var previousPath = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", dir + Path.PathSeparator + previousPath);
        try
        {
            var service = new TokenOptimizationService();

            var rewritten = await service.RewriteShellCommandAsync("git status", default);
            var compressed = await service.CompressShellOutputAsync(new string('x', 4_000), default);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(rewritten, Is.EqualTo("rtk git status"));
                Assert.That(compressed, Is.EqualTo("compressed-real"));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", previousPath);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task ProcessRunner_CavemanNaoLeStdin_TimeoutFalhaAberto()
    {
        // Covers RF-006/RF-007: timeout precisa valer também enquanto o payload
        // está sendo escrito em stdin; um CLI quebrado que nunca lê stdin não
        // pode segurar shell_exec para sempre.
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("o teste cria scripts POSIX executáveis");
        }
        var dir = Path.Join(Path.GetTempPath(), "tokenopt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var caveman = Path.Join(dir, "caveman");
        await File.WriteAllTextAsync(caveman, """
            #!/bin/sh
            if [ "${1:-}" = "--version" ]; then printf '{"version":"5.1.0"}'; exit 0; fi
            exec sleep 30
            """);
        await MakeExecutableAsync(caveman);

        var previousPath = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", dir + Path.PathSeparator + previousPath);
        try
        {
            var service = new TokenOptimizationService();
            var original = new string('x', 1024 * 1024);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var started = System.Diagnostics.Stopwatch.StartNew();

            var result = await service.CompressShellOutputAsync(original, cts.Token);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result, Is.EqualTo(original));
                Assert.That(started.Elapsed, Is.LessThan(TimeSpan.FromSeconds(11)));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", previousPath);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task PromptContributor_Ativo_InstruiBypassERecuperacao()
    {
        // Covers RF-011: prompt ensina os escape hatches sem depender da
        // presença dos binários no ambiente de teste.
        var contributor = new TokenOptimizationContributor(
            new TokenOptimizationService(runner: new FakeRunner()));

        var sections = await contributor.ContributeAsync(PromptCtx());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sections, Has.Count.EqualTo(1));
            Assert.That(sections[0], Does.Contain("rtk bypass"));
            Assert.That(sections[0], Does.Contain("without rtk filtering"));
            Assert.That(sections[0], Does.Not.Contain("exact raw command output"),
                "rtk bypass evita o rewrite/filtro RTK, mas Caveman ainda pode comprimir saídas grandes recuperavelmente.");
            Assert.That(sections[0], Does.Not.Contain("rtk run"),
                "RTK v1.3.0 pinado tem `rtk bypass` como escape hatch documentado.");
            Assert.That(sections[0], Does.Contain("caveman retrieve"));
        }
    }

    [Test]
    public async Task PromptContributor_MasterDesligado_NaoEmiteSecao()
    {
        // Covers RF-011/AC-05: toggle master também remove as instruções do prompt.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TokenOptimization:Enabled"] = "false" }).Build();
        var contributor = new TokenOptimizationContributor(
            new TokenOptimizationService(configuration: configuration, runner: new FakeRunner()));

        var sections = await contributor.ContributeAsync(PromptCtx());

        Assert.That(sections, Is.Empty);
    }

    private static async Task MakeExecutableAsync(string path)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo("/bin/chmod");
        startInfo.ArgumentList.Add("755");
        startInfo.ArgumentList.Add(path);
        using var process = System.Diagnostics.Process.Start(startInfo)
            ?? throw new InvalidOperationException("chmod não iniciou.");
        await process.WaitForExitAsync();
        Assert.That(process.ExitCode, Is.Zero);
    }

    private static PromptContext PromptCtx() => new()
    {
        Request = new ChatCompletionRequest(
            "m", [new ChatCompletionMessage("user", "oi")], Stream: true),
        User = new User { Id = "u1", Name = "U", Email = "u@c.local" },
        LastUserText = "oi",
        Model = "m",
        Ct = CancellationToken.None,
    };

    private sealed class FakeRunner(params TokenOptimizerProcessResult[] results)
        : ITokenOptimizationProcessRunner
    {
        private readonly Queue<TokenOptimizerProcessResult> _results = new(results);
        public List<TokenOptimizerProcessRequest> Calls { get; } = [];

        public Task<TokenOptimizerProcessResult> RunAsync(
            TokenOptimizerProcessRequest request, CancellationToken ct)
        {
            Calls.Add(request);
            var result = _results.Count > 0
                ? _results.Dequeue()
                : new TokenOptimizerProcessResult(-1, "", "not found", false);
            return Task.FromResult(result);
        }
    }
}
