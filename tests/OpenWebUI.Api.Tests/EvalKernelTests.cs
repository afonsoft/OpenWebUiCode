using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Tools;
using OpenWebUI.Infrastructure.Sandbox;

namespace OpenWebUI.Api.Tests;

/// <summary>Testes do SPEC-20261205-persistent-eval-kernel.</summary>
public class EvalKernelTests
{
    private string _root = null!;
    private string _workspace = null!;
    private EvalKernelService _kernels = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Join(Path.GetTempPath(), $"owui-eval-{Guid.NewGuid():N}");
        _workspace = Path.Join(_root, "workspace");
        Directory.CreateDirectory(_workspace);
        _kernels = new EvalKernelService();
    }

    [TearDown]
    public void TearDown()
    {
        _kernels.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException ex)
        {
            TestContext.Out.WriteLine($"cleanup de teste best-effort: {ex.Message}");
        }
    }

    private BuiltinToolContext Ctx(string run = "r1", string? workspace = null) =>
        new("u1", "c1", run, workspace ?? _workspace, Path.Join(_root, "uploads"));

    private EvalKernelBuiltinTool Tool(IServiceProvider? services = null) =>
        new(_kernels, services);

    private static JsonElement Args(object value) =>
        JsonDocument.Parse(JsonSerializer.Serialize(value)).RootElement;

    private static async Task<BuiltinToolResult> Run(
        EvalKernelBuiltinTool tool, BuiltinToolContext ctx, string code, int timeout = 10) =>
        await tool.ExecuteAsync(
            Args(new { action = "run", code, timeout_seconds = timeout }), ctx, CancellationToken.None);

    [Test]
    public void EvalKernelCleanupDiagnostics_RegistraFalhaBestEffort()
    {
        // Covers SPEC-20261205-pr-review-follow-ups RF-001.
        EvalKernelCleanupDiagnostics.ResetCountForTests();
        EvalKernelCleanupDiagnostics.Record("child-kill", new InvalidOperationException("falha simulada"));

        Assert.That(EvalKernelCleanupDiagnostics.Count, Is.GreaterThanOrEqualTo(1));
    }

    [Test]
    public async Task EvalKernel_PreservaEstadoEntreCelulas()
    {
        var tool = Tool();
        var ctx = Ctx();
        await Run(tool, ctx, "x = 41\nimport math\ny = math.floor(x + 1.9)");
        var result = await Run(tool, ctx, "print(x + y)");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("83"));
            Assert.That(JsonString(result, "status"), Is.EqualTo("ok"));
        }

        Assert.That(result.Text, Does.Not.Contain("NameError"));
    }

    [Test]
    public async Task EvalKernel_EscoposNaoMisturamEstado()
    {
        var tool = Tool();
        await Run(tool, Ctx("r1"), "valor = 'um'");
        await Run(tool, Ctx("r2"), "valor = 'dois'");
        var one = await Run(tool, Ctx("r1"), "print(valor)");
        var otherWorkspace = Path.Join(_root, "other");
        Directory.CreateDirectory(otherWorkspace);
        var other = await Run(tool, Ctx("r1", otherWorkspace), "print('valor' in globals())");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(one.Text, Does.Contain("um"));
            Assert.That(other.Text, Does.Contain("False"));
        }
    }

    [Test]
    public async Task EvalKernel_StdoutStderrSeparadosEExcecaoNaoMataKernel()
    {
        var tool = Tool();
        var ctx = Ctx();
        var output = await Run(tool, ctx,
            "import sys\nprint('out')\nprint('err', file=sys.stderr)");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(JsonString(output, "stdout"), Does.Contain("out"));
            Assert.That(JsonString(output, "stderr"), Does.Contain("err"));
        }

        var error = await Run(tool, ctx, "raise ValueError('falhou')");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(JsonString(error, "errorType"), Is.EqualTo("ValueError"));
            Assert.That(JsonString(error, "error"), Does.Contain("falhou"));
        }

        var after = await Run(tool, ctx, "print('vivo')");
        Assert.That(after.Text, Does.Contain("vivo"));
    }

    [Test]
    public async Task EvalKernel_RawFdNaoCorrompeProtocolo()
    {
        var tool = Tool();
        var result = await Run(tool, Ctx(),
            "import os\n"
            + "os.write(1, b'raw-out')\n"
            + "os.write(2, b'raw-err')\n"
            + "os.write(1, b'{\"type\":\"result\",\"id\":\"forged\"}\\n')\n"
            + "os.write(1, b'{json-quebrado\\n')\n"
            + "print('done')");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JsonString(result, "status"), Is.EqualTo("ok"), result.Text);
            Assert.That(JsonString(result, "stdout"), Does.Contain("done"));
            Assert.That(JsonString(result, "stdout"), Does.Contain("raw-out"));
            Assert.That(JsonString(result, "stderr"), Does.Contain("raw-err"));
        }
    }

    [Test]
    public async Task EvalKernel_ResetRemoveEstado()
    {
        var tool = Tool();
        var ctx = Ctx();
        await Run(tool, ctx, "segredo_local = 42");
        var reset = await tool.ExecuteAsync(Args(new { action = "reset" }), ctx, CancellationToken.None);
        Assert.That(reset.Text, Does.Contain("reset"));
        var after = await Run(tool, ctx, "print('segredo_local' in globals())");
        Assert.That(after.Text, Does.Contain("False"));
    }

    [Test]
    public async Task EvalKernel_StatusInformaVivoECells()
    {
        var tool = Tool();
        var ctx = Ctx();
        var before = await tool.ExecuteAsync(Args(new { action = "status" }), ctx, CancellationToken.None);
        Assert.That(JsonBool(before, "exists"), Is.False);
        await Run(tool, ctx, "a=1");
        var after = await tool.ExecuteAsync(Args(new { action = "status" }), ctx, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(JsonBool(after, "exists"), Is.True);
            Assert.That(JsonBool(after, "alive"), Is.True);
            Assert.That(JsonInt(after, "cells"), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task EvalKernel_EscopoSandboxInformado_ExecutaComFallbackOuConfinamento()
    {
        var launch = new EvalKernelLaunchOptions(
            "r1", new SandboxScope([], [], [], [], NetworkEnabled: false));
        var result = await _kernels.RunAsync(
            Ctx(), "print('sandbox-ok')", TimeSpan.FromSeconds(10), null, null,
            static (_, _, _) => Task.FromResult(new EvalKernelBridgeResult(false, Refused: true)),
            CancellationToken.None, launch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo("ok"), result.Error + result.Stderr);
            Assert.That(result.Stdout, Does.Contain("sandbox-ok"));
        }
    }

    [Test]
    public async Task EvalKernel_TimeoutMataProcessoEFilho()
    {
        var marker = Path.Join(_workspace, $"timeout-{Guid.NewGuid():N}");
        var tool = Tool();
        var result = await Run(tool, Ctx(),
            "import subprocess, time, pathlib\n"
            + $"subprocess.Popen(['/bin/sh','-c','sleep 2; touch {marker}'])\n"
            + "time.sleep(30)", timeout: 1);

        Assert.That(JsonBool(result, "timedOut"), Is.True);
        await Task.Delay(2300);
        Assert.That(File.Exists(marker), Is.False, "filho não deveria sobreviver ao kill da árvore");
    }

    [Test]
    public async Task EvalKernel_CancelamentoMataProcessoAntesDePropagar()
    {
        var marker = Path.Join(_workspace, $"cancel-{Guid.NewGuid():N}");
        var tool = Tool();
        using var cts = new CancellationTokenSource();
        var started = Path.Join(_workspace, $"started-{Guid.NewGuid():N}");
        var execute = tool.ExecuteAsync(
            Args(new
            {
                action = "run",
                code = "import subprocess, time, pathlib\n"
                    + $"subprocess.Popen(['/bin/sh','-c','sleep 2; touch {marker}'])\n"
                    + $"pathlib.Path('{started}').write_text('started')\n"
                    + "time.sleep(30)",
                timeout_seconds = 30,
            }), Ctx(), cts.Token);
        for (var i = 0; i < 100 && !File.Exists(started); i++)
        {
            await Task.Delay(25);
        }
        Assert.That(File.Exists(started), Is.True, "célula deveria ter iniciado");
        cts.Cancel();
        var cancelled = Assert.CatchAsync<OperationCanceledException>(async () => await execute);
        Assert.That(cancelled, Is.Not.Null);
        await Task.Delay(2300);
        Assert.That(File.Exists(marker), Is.False);
    }

    [Test]
    public async Task EvalKernel_BridgePermiteFileReadDoWorkspace()
    {
        File.WriteAllText(Path.Join(_workspace, "dados.txt"), "conteudo\n");
        var tool = Tool(BridgeProvider());
        var result = await Run(tool, Ctx(),
            "data = tool('file_read', {'path':'dados.txt'})\nprint(data['text'])");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("conteudo"));
            Assert.That(JsonInt(result, "bridgeCalls"), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task EvalKernel_BridgeRecusaMutavelExecERecursiva()
    {
        var tool = Tool(BridgeProvider());
        var mutable = await Run(tool, Ctx(),
            "try:\n tool('file_write', {'path':'x','content':'y'})\nexcept Exception as e:\n print(type(e).__name__, e)");
        Assert.That(mutable.Text, Does.Contain("bridge_tool_denied"));
        var recursive = await Run(tool, Ctx(),
            "try:\n tool('eval_kernel', {'action':'run','code':'print(1)'})\nexcept Exception as e:\n print(e)");
        Assert.That(recursive.Text, Does.Contain("bridge_tool_denied"));
    }


    [Test]
    public async Task EvalKernel_SegredosNaSaidaFicamScrubbed()
    {
        var tool = Tool();
        var secret = "sk-abcdefghijklmnopqrstuvwxyz";
        var result = await Run(tool, Ctx(), $"print('{secret}')");
        Assert.That(result.Text, Does.Not.Contain(secret));
        Assert.That(result.Text, Does.Contain("[REDACTED_SECRET]"));
    }

    [Test]
    public async Task EvalKernel_EnvAlterado_ReiniciaSemSecretRemovido()
    {
        var ctx = Ctx("r-env-change");
        var withSecret = new Dictionary<string, string> { ["EVAL_FIRST_ONLY"] = "first-secret" };
        await _kernels.RunAsync(
            ctx, "valor_preservado = 42", TimeSpan.FromSeconds(10), withSecret, null,
            static (_, _, _) => Task.FromResult(new EvalKernelBridgeResult(false, Refused: true)),
            CancellationToken.None);

        var result = await _kernels.RunAsync(
            ctx, "import os\nprint('<%s>' % os.getenv('EVAL_FIRST_ONLY', ''))\nprint('state=%s' % ('valor_preservado' in globals()))",
            TimeSpan.FromSeconds(10), null, null,
            static (_, _, _) => Task.FromResult(new EvalKernelBridgeResult(false, Refused: true)),
            CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Stdout, Does.Contain("<>"), result.Error + result.Stderr);
            Assert.That(result.Stdout, Does.Contain("state=False"));
            Assert.That(result.Stdout, Does.Not.Contain("first-secret"));
        }
    }

    [Test]
    public async Task EvalKernel_RestartAposMorte_UsaEnvMaisRecente()
    {
        var ctx = Ctx("r-env-restart");
        var withSecret = new Dictionary<string, string> { ["EVAL_RESTART_ONLY"] = "restart-secret" };
        await _kernels.RunAsync(
            ctx, "import os\nos._exit(0)", TimeSpan.FromSeconds(10), withSecret, null,
            static (_, _, _) => Task.FromResult(new EvalKernelBridgeResult(false, Refused: true)),
            CancellationToken.None);

        var result = await _kernels.RunAsync(
            ctx, "import os\nprint('<%s>' % os.getenv('EVAL_RESTART_ONLY', ''))",
            TimeSpan.FromSeconds(10), null, null,
            static (_, _, _) => Task.FromResult(new EvalKernelBridgeResult(false, Refused: true)),
            CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Stdout, Does.Contain("<>"), result.Error + result.Stderr);
            Assert.That(result.Stdout, Does.Not.Contain("restart-secret"));
        }
    }

    [Test]
    public async Task EvalKernel_SaidaGrandeTruncadaComMarcador()
    {
        var tool = Tool();
        var result = await Run(tool, Ctx(), "print('x' * 50000)");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(JsonBool(result, "truncated"), Is.True);
            Assert.That(result.Text, Does.Contain("truncada"));
        }

        Assert.That(result.Text, Has.Length.LessThan(30000));
    }

    [Test]
    public async Task EvalKernel_LinhasProtocoloInvalidasSaoIgnoradas()
    {
        var result = await Run(Tool(), Ctx(),
            "import sys\n"
            + "p=sys.modules['__main__']._proto\n"
            + "p.write('not-json\\n')\n"
            + "p.flush()\n"
            + "p.write('{\"type\":\"result\",\"id\":\"wrong\"}\\n')\n"
            + "p.flush()\n"
            + "print('depois')");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JsonString(result, "status"), Is.EqualTo("ok"), result.Text);
            Assert.That(JsonString(result, "stdout"), Does.Contain("depois"));
        }
    }

    [Test]
    public async Task EvalKernel_SerializacaoDaBridgeFalhaViraErroAuditado()
    {
        var cycle = new Cycle();
        cycle.Self = cycle;
        Assert.That(cycle.Self, Is.SameAs(cycle));
        var result = await _kernels.RunAsync(
            Ctx(), "tool('file_read', {'path':'x'})", TimeSpan.FromSeconds(10), null, null,
            (_, _, _) => Task.FromResult(new EvalKernelBridgeResult(true, Result: cycle)),
            CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorType, Is.EqualTo("RuntimeError"), result.Error);
            Assert.That(result.Error, Does.Contain("bridge result serialization failed"));
            Assert.That(result.Bridge[0].Ok, Is.False);
        }
    }

    [Test]
    public async Task EvalKernel_SandboxComRedeConfiguradaExecuta()
    {
        var launch = new EvalKernelLaunchOptions(
            "r1", new SandboxScope([], [], [], [], NetworkEnabled: true));
        var result = await _kernels.RunAsync(
            Ctx(), "print('network-scope-ok')", TimeSpan.FromSeconds(10), null, null,
            static (_, _, _) => Task.FromResult(new EvalKernelBridgeResult(false, Refused: true)),
            CancellationToken.None, launch);
        Assert.That(result.Stdout, Does.Contain("network-scope-ok"), result.Error + result.Stderr);
    }

    [Test]
    public async Task EvalKernel_StatusAposMorteInformaNaoVivo()
    {
        var tool = Tool();
        var ctx = Ctx();
        await Run(tool, ctx, "import os\nos._exit(0)");
        var status = await tool.ExecuteAsync(Args(new { action = "status" }), ctx, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(JsonBool(status, "exists"), Is.True);
            Assert.That(JsonBool(status, "alive"), Is.False);
        }
    }

    [Test]
    public async Task EvalKernel_BridgeSemRegistrySemToolOuRecusadaRetornaErro()
    {
        var noRegistry = await Run(
            Tool(new ServiceCollection().BuildServiceProvider()), Ctx("r-no-registry"),
            "tool('file_read', {'path':'x'})");
        Assert.That(JsonString(noRegistry, "error"), Does.Contain("registry não resolvido"));
    }

    [Test]
    public async Task EvalKernel_BridgeRegistryPathsSaoEstruturados()
    {
        var emptyServices = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddScoped<BuiltinToolRegistry>()
            .BuildServiceProvider();
        var missing = await Run(Tool(emptyServices), Ctx("r-missing-tool"),
            "tool('file_read', {'path':'x'})");
        Assert.That(JsonString(missing, "error"), Does.Contain("não registrada"));

        await File.WriteAllTextAsync(Path.Join(_workspace, "ok.txt"), "ok", CancellationToken.None);
        var refused = await Run(Tool(BridgeProvider()), Ctx("r-refused"),
            "tool('file_read', {'path':'../outside.txt'})");
        Assert.That(JsonString(refused, "error"), Does.Contain("outside"));
    }

    [Test]
    public async Task EvalKernel_ConfigSandboxCarregaEscopo()
    {
        var dbPath = Path.Join(_root, "config.db");
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath}").Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("Sandbox:Enabled", true, CancellationToken.None);
        var tool = new EvalKernelBuiltinTool(_kernels, config: config);

        var result = await Run(tool, Ctx("r-config-sandbox"), "print('config-sandbox-ok')");
        Assert.That(result.Text, Does.Contain("config-sandbox-ok"));
    }

    [Test]
    public async Task EvalKernel_ResetInexistenteInformaFalse()
    {
        var result = await Tool().ExecuteAsync(Args(new { action = "reset" }), Ctx("r-no-kernel"), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("nenhum kernel existia"));
            Assert.That(JsonBool(result, "existed"), Is.False);
        }
    }

    private sealed class Cycle
    {
        public Cycle? Self { get; set; }
    }

    private static IServiceProvider BridgeProvider()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IBuiltinChatTool>(new EvalKernelTestsFileReadTool());
        services.AddScoped<BuiltinToolRegistry>();
        return services.BuildServiceProvider();
    }

    private sealed class EvalKernelTestsFileReadTool : IBuiltinChatTool
    {
        public string Name => "file_read";
        public string Description => "test file read";
        public string ParametersJson => "{}";
        public ApprovalTier Tier => ApprovalTier.Read;

        public async Task<BuiltinToolResult> ExecuteAsync(
            JsonElement args, BuiltinToolContext context, CancellationToken ct)
        {
            var path = args.GetProperty("path").GetString()!;
            var full = Path.GetFullPath(Path.Join(context.WorkspacePath, path));
            if (!full.StartsWith(context.WorkspacePath, StringComparison.Ordinal))
            {
                return new BuiltinToolResult("fora do workspace", Refused: true, RefuseReason: "outside");
            }
            return new BuiltinToolResult(await File.ReadAllTextAsync(full, ct));
        }
    }

    [Test]
    public async Task EvalKernel_ProcessoMorre_ReportaDeadERecriaNaProxima()
    {
        var dead = await Run(Tool(), Ctx(), "import os\nos._exit(0)");
        var after = await Run(Tool(), Ctx(), "print('recriado')");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(JsonString(dead, "errorType"), Is.EqualTo("kernel_dead"));
            Assert.That(after.Text, Does.Contain("recriado"));
        }
    }

    [Test]
    public async Task EvalKernel_WorkspaceInexistente_RetornaKernelUnavailable()
    {
        var result = await Run(Tool(), Ctx("r-missing", Path.Join(_root, "missing")), "print(1)");
        Assert.That(JsonString(result, "errorType"), Is.EqualTo("kernel_unavailable"));
    }

    [Test]
    public async Task EvalKernel_ExcecaoDaBridgeViraErroPythonEAuditada()
    {
        var result = await _kernels.RunAsync(
            Ctx(), "tool('file_read', {'path':'x'})", TimeSpan.FromSeconds(10), null, null,
            static (_, _, _) => throw new InvalidOperationException("bridge exploded"),
            CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorType, Is.EqualTo("RuntimeError"), result.Error);
            Assert.That(result.Error, Does.Contain("bridge exploded"));
            Assert.That(result.BridgeCalls, Is.EqualTo(1));
            Assert.That(result.Bridge[0].Ok, Is.False);
        }
    }

    [Test]
    public async Task EvalKernel_EnvAplicadoNaCriacao()
    {
        var result = await _kernels.RunAsync(
            Ctx(), "import os\nprint(os.getenv('OWUI_EVAL_TEST'))", TimeSpan.FromSeconds(10),
            new Dictionary<string, string> { ["OWUI_EVAL_TEST"] = "env-ok" }, null,
            static (_, _, _) => Task.FromResult(new EvalKernelBridgeResult(false, Refused: true)),
            CancellationToken.None);
        Assert.That(result.Stdout, Does.Contain("env-ok"));
    }

    [Test]
    public async Task EvalKernel_SandboxExcluded_ExecutaForaDoSandbox()
    {
        var launch = new EvalKernelLaunchOptions(
            "r1", new SandboxScope([], [], [], ["eval_kernel"], NetworkEnabled: false));
        var result = await _kernels.RunAsync(
            Ctx(), "print('excluded-ok')", TimeSpan.FromSeconds(10), null, null,
            static (_, _, _) => Task.FromResult(new EvalKernelBridgeResult(false, Refused: true)),
            CancellationToken.None, launch);
        Assert.That(result.Stdout, Does.Contain("excluded-ok"));
    }

    [Test]
    public async Task EvalKernel_ParametrosInvalidosEDefaultsSaoTratados()
    {
        var tool = Tool();
        var missing = await tool.ExecuteAsync(Args(new { action = "run" }), Ctx(), CancellationToken.None);
        var invalid = await tool.ExecuteAsync(Args(new { action = "bogus" }), Ctx(), CancellationToken.None);
        var timeout = await Run(tool, Ctx(), "print('timeout-ok')", timeout: 999);
        var timeoutZero = await Run(tool, Ctx(), "print('timeout-zero-ok')", timeout: 0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(missing.Text, Does.Contain("'code' é obrigatório"));
            Assert.That(invalid.Text, Does.Contain("action 'bogus' inválida"));
            Assert.That(timeout.Text, Does.Contain("timeout-ok"));
            Assert.That(timeoutZero.Text, Does.Contain("timeout-zero-ok"));
        }
    }

    private static string JsonString(BuiltinToolResult result, string name)
    {
        var json = JsonSerializer.SerializeToElement(result.Result);
        return json.GetProperty(name).GetString() ?? string.Empty;
    }

    private static bool JsonBool(BuiltinToolResult result, string name)
    {
        var json = JsonSerializer.SerializeToElement(result.Result);
        return json.GetProperty(name).GetBoolean();
    }

    private static int JsonInt(BuiltinToolResult result, string name)
    {
        var json = JsonSerializer.SerializeToElement(result.Result);
        return json.GetProperty(name).GetInt32();
    }

}
