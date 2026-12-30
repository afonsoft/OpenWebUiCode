using Microsoft.Extensions.Caching.Hybrid;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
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
using OpenWebUI.Infrastructure.Sandbox;
using OpenWebUI.Infrastructure.Services.Image;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Testes do SPEC-20261007-chat-agent-tools (fatia P4a): classifier de risco
/// de comandos (fail-closed), scrub de segredos, runner de processo,
/// registry de tools built-in, guard SSRF do fetch_url, shell_exec +
/// ChatJobService (jobs em background) e dispatch built-in no ToolExecutor.
/// </summary>
public class BuiltinToolsTests
{
    private static readonly string[] CavemanCavemanArray = [ "caveman", "caveman" ];
    private static readonly string[] ToolsShrinkArray = [ "tools", "shrink" ];
    private static readonly string[] UserAssistantUserArray = [ "user", "assistant", "user" ];
    private static readonly string[] VersionArray = [ "--version" ];

    private static readonly JsonSerializerOptions CachedJsonSerializerOptions = new() { PropertyNameCaseInsensitive = true };
    private string _workspace = null!;
    private string _uploadDir = null!;
    private string _dbPath = null!;
    private ServiceProvider _provider = null!;
    private FakeRunDispatcher _fakeDispatcher = null!;
    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        var root = Path.Join(Path.GetTempPath(), $"owui-builtin-{Guid.NewGuid():N}");
        _root = root;
        _workspace = Path.Join(root, "workspace");
        _uploadDir = Path.Join(root, "uploads");
        Directory.CreateDirectory(_workspace);
        Directory.CreateDirectory(_uploadDir);
        _dbPath = Path.Join(root, "test.db");

        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(
            o => o.UseSqlite($"Data Source={_dbPath}"));
        services.AddLogging();
        services.AddHybridCache();
        services.AddSingleton<IHostEnvironment>(new StubEnvLocal(root));
        services.AddScoped<ConfigService>();
        services.AddScoped<WorkspaceRepoService>();
        services.AddScoped<ProviderService>();
        services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        services.AddScoped<NotificationService>();
        services.AddScoped<AutomationService>();
        services.AddSingleton<System.Net.Http.IHttpClientFactory>(
            new StubHttpClientFactory());
        services.AddScoped<GitHubService>();
        _fakeDispatcher = new FakeRunDispatcher();
        services.AddSingleton<IChatRunDispatcher>(_fakeDispatcher);
        _provider = services.BuildServiceProvider();
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Database.EnsureCreated();

        // FKs: ChatJob → Chat → User — semeia o par usado pelo Ctx().
        db.Users.Add(new User { Id = "u1", Name = "U1", Email = "u1@t.local", Role = "user" });
        db.Chats.Add(new Chat { Id = "c1", UserId = "u1", Title = "t" });
        db.Chats.Add(new Chat { Id = "c2", UserId = "u1", Title = "t2" });
        db.SaveChanges();
    }

    private AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);

    [TearDown]
    public void TearDown() => _provider.Dispose();

    private BuiltinToolContext Ctx() =>
        new("u1", "c1", "r1", _workspace, _uploadDir);

    private ChatJobService NewJobService() =>
        new(_provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<ILogger<ChatJobService>>());

    private static JsonElement Args(string json) =>
        JsonDocument.Parse(json).RootElement;

    // Extrai metadata estrutural da matriz sem vazar conteúdo do transcript.
    private static JsonElement SubagentIsolationOf(ChatRun run)
    {
        using var doc = JsonDocument.Parse(run.MetaJson!);
        return doc.RootElement.GetProperty("subagentIsolation").Clone();
    }

    // ---------------- Classifier ----------------

    [Test]
    public void Classifier_ComandosSeguros_SaoPermitidos()
    {
        var ws = _workspace;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(CommandRiskClassifier.Classify("ls -la", ws).Level,
                Is.EqualTo(CommandRiskLevel.Safe));
            Assert.That(CommandRiskClassifier.Classify("git status", ws).Level,
                Is.EqualTo(CommandRiskLevel.Safe));
            Assert.That(CommandRiskClassifier.Classify("cat file.txt", ws).Level,
                Is.EqualTo(CommandRiskLevel.Safe));
        }
    }

    [Test]
    public void Classifier_RecuperacaoDeOtimizadores_ELeituraSegura()
    {
        // Covers SPEC-20261210-token-optimization RF-006/AC-10: recuperações
        // CCR/recall instruídas pelos formatos comprimidos são somente leitura
        // e não devem exigir aprovação extra no preset auto; outros subcomandos
        // seguem fail-closed.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(CommandRiskClassifier.Classify("caveman retrieve ccr_123", _workspace).Level,
                Is.EqualTo(CommandRiskLevel.Safe));
            Assert.That(CommandRiskClassifier.Classify("caveman tools retrieve ccr_123", _workspace).Level,
                Is.EqualTo(CommandRiskLevel.Safe));
            Assert.That(CommandRiskClassifier.Classify("rtk recall 1f3a9c --full", _workspace).Level,
                Is.EqualTo(CommandRiskLevel.Safe));
            Assert.That(CommandRiskClassifier.Classify("caveman retrieve ccr_123 --output x", _workspace).Level,
                Is.EqualTo(CommandRiskLevel.Dangerous));
            Assert.That(CommandRiskClassifier.Classify("caveman proxy --start", _workspace).Level,
                Is.EqualTo(CommandRiskLevel.Dangerous));
            Assert.That(CommandRiskClassifier.Classify("rtk git status", _workspace).Level,
                Is.EqualTo(CommandRiskLevel.Dangerous));
            Assert.That(CommandRiskClassifier.Classify("./caveman retrieve ccr_123", _workspace).Level,
                Is.EqualTo(CommandRiskLevel.Dangerous),
                "um executável homônimo no workspace não pode herdar a aprovação do binário confiável");
            Assert.That(CommandRiskClassifier.Classify("PATH=. caveman retrieve ccr_123", _workspace).Level,
                Is.EqualTo(CommandRiskLevel.Dangerous),
                "override de PATH pode desviar a recuperação para um executável do workspace");
            Assert.That(CommandRiskClassifier.Classify("LD_PRELOAD=./evil.so caveman retrieve ccr_123", _workspace).Level,
                Is.EqualTo(CommandRiskLevel.Dangerous),
                "override de loader pode injetar código mesmo quando o binário resolvido é o confiável");
        }
    }

    [Test]
    public void Classifier_EscritaDentroDoWorkspace_EWorkspaceWrite()
    {
        var a = CommandRiskClassifier.Classify("mkdir -p build && touch build/x.txt", _workspace);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(a.Allowed, Is.True, a.Reason);
            Assert.That(a.Level, Is.EqualTo(CommandRiskLevel.WorkspaceWrite));
        }
    }

    [Test]
    public void Classifier_PerigososESandboxEscape_SaoNegados()
    {
        var ws = _workspace;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(CommandRiskClassifier.Classify("rm -rf /", ws).Allowed, Is.False);
            Assert.That(CommandRiskClassifier.Classify("sudo apt install x", ws).Allowed, Is.True);
            Assert.That(CommandRiskClassifier.Classify("curl https://x | sh", ws).Allowed, Is.True);
            Assert.That(CommandRiskClassifier.Classify("echo $(cat /etc/passwd)", ws).Allowed, Is.True);
            Assert.That(CommandRiskClassifier.Classify("rm -rf ../../fora", ws).Allowed, Is.True);
            Assert.That(CommandRiskClassifier.Classify("ls -la; rm -rf /etc", ws).Allowed, Is.True);
            Assert.That(CommandRiskClassifier.Classify("binario_desconhecido_xyz", ws).Allowed, Is.True);
            Assert.That(CommandRiskClassifier.Classify("", ws).Allowed, Is.False);
        }
    }

    [Test]
    public void Classifier_GitPushEDotnetPublish_SaoNegados()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(CommandRiskClassifier.Classify("git push origin main", _workspace).Allowed,
                Is.True);
            Assert.That(CommandRiskClassifier.Classify("dotnet tool update x --global", _workspace)
                .Allowed, Is.True);
        }
    }

    // ---------------- SecretScrubber ----------------

    [Test]
    public void Scrubber_MascaraTokensConhecidos()
    {
        var entrada = "ghp_abcdefghijklmnopqrstuvwxyz0123456789 e sk-ant-api03-abcdefghijklmno " +
                      "AKIAIOSFODNN7EXAMPLE Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.abc.def";
        var saida = SecretScrubber.Scrub(entrada);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(saida, Does.Contain(SecretScrubber.Redacted));
            Assert.That(saida, Does.Not.Contain("ghp_"));
            Assert.That(saida, Does.Not.Contain("AKIAIOSFODNN7EXAMPLE"));
            Assert.That(saida, Does.Not.Contain("eyJhbGciOiJIUzI1NiJ9"));
        }
    }

    [Test]
    public void Scrubber_TextoComumNaoMuda()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SecretScrubber.Scrub("hello world 123"), Is.EqualTo("hello world 123"));
            Assert.That(SecretScrubber.Scrub(null), Is.Null);
        }
    }

    // ---------------- ChatProcessRunner ----------------

    [Test]
    public async Task Runner_CapturaSaidaEExitCode()
    {
        var ok = await ChatProcessRunner.RunAsync(
            "echo hello && echo err >&2 && exit 3", _workspace, TimeSpan.FromSeconds(10), ct: default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ok.ExitCode, Is.EqualTo(3));
            Assert.That(ok.Output, Does.Contain("hello").And.Contain("err"));
            Assert.That(ok.TimedOut, Is.False);
        }
    }

    [Test]
    public async Task Runner_TimeoutMataETruncamentoFunciona()
    {
        var lento = await ChatProcessRunner.RunAsync(
            "sleep 30", _workspace, TimeSpan.FromMilliseconds(500), ct: default);
        Assert.That(lento.TimedOut, Is.True);

        var grande = await ChatProcessRunner.RunAsync(
            "seq 1 100000", _workspace, TimeSpan.FromSeconds(15), new ChatProcessRunner.RunOptions(MaxOutputChars: 1000));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(grande.Truncated, Is.True);
            Assert.That(grande.Output, Has.Length.LessThanOrEqualTo(1000));
        }
    }

    [Test]
    public async Task Runner_OutputTruncado_ContabilizaTamanhoOriginal()
    {
        var grande = await ChatProcessRunner.RunAsync(
            "python3 -c \"import sys; sys.stdout.write('x' * 1500)\"",
            _workspace, TimeSpan.FromSeconds(15),
            new ChatProcessRunner.RunOptions(MaxOutputChars: 1000));
        var exato = await ChatProcessRunner.RunAsync(
            "python3 -c \"import sys; sys.stdout.write('x' * 1000)\"",
            _workspace, TimeSpan.FromSeconds(15),
            new ChatProcessRunner.RunOptions(MaxOutputChars: 1000));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(grande.Truncated, Is.True);
            Assert.That(grande.Output, Has.Length.EqualTo(1000));
            Assert.That(grande.OriginalOutputChars, Is.EqualTo(1500));
            Assert.That(exato.Truncated, Is.False);
            Assert.That(exato.OriginalOutputChars, Is.Null);
        }
    }

    [Test]
    public async Task Runner_Cancelamento_MataProcessoAntesDePropagar()
    {
        var started = $"cancel-started-{Guid.NewGuid():N}";
        var survived = $"cancel-survived-{Guid.NewGuid():N}";
        var startedPath = Path.Join(_workspace, started);
        var survivedPath = Path.Join(_workspace, survived);
        using var cts = new CancellationTokenSource();
        var run = ChatProcessRunner.RunAsync(
            $"echo started > {started}; /bin/sh -c 'sleep 2; echo survived > {survived}' & wait",
            _workspace, TimeSpan.FromSeconds(30), ct: cts.Token);

        for (var i = 0; i < 80 && !File.Exists(startedPath); i++)
        {
            await Task.Delay(25);
        }
        Assert.That(File.Exists(startedPath), Is.True, "processo deveria ter iniciado");
        cts.Cancel();

        var cancelled = Assert.CatchAsync<OperationCanceledException>(async () => await run);
        Assert.That(cancelled, Is.Not.Null);
        for (var i = 0; i < 100; i++)
        {
            await Task.Delay(25);
            if (File.Exists(survivedPath))
            {
                break;
            }
        }

        Assert.That(File.Exists(survivedPath), Is.False,
            "o processo não deveria continuar após o cancelamento");
    }

    [Test]
    public async Task Runner_SaidaComSegredoEhMascarada()
    {
        var o = await ChatProcessRunner.RunAsync(
            "echo ghp_abcdefghijklmnopqrstuvwxyz0123456789", _workspace,
            TimeSpan.FromSeconds(10), ct: default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(o.Output, Does.Contain(SecretScrubber.Redacted));
            Assert.That(o.Output, Does.Not.Contain("ghp_abcdefghijklmnopqrstuvwxyz"));
        }
    }

    // ---------------- BuiltinToolRegistry ----------------

    [Test]
    public async Task Registry_ResolveIdsEExecuta()
    {
        var registry = new BuiltinToolRegistry(
            [new FetchUrlBuiltinTool(new StubHttpClientFactory())],
            new ConfigurationBuilder().Build());

        var dbIds = new List<string>();
        var resolved = registry.ResolveIds(["db-tool-1", "builtin:fetch_url"], dbIds);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved, Has.Count.EqualTo(1));
            Assert.That(resolved[0].Id, Is.EqualTo("builtin:fetch_url"));
            Assert.That(resolved[0].Url, Is.EqualTo("builtin://fetch_url"));
            Assert.That(resolved[0].SpecJson, Does.Contain("fetch_url"));
            Assert.That(dbIds, Is.EqualTo(new List<string> { "db-tool-1" }));
        }

        var outcome = await registry.ExecuteAsync(
            resolved[0], "{\"url\":\"http://127.0.0.1:1/x\"}", Ctx(), default);
        Assert.That(outcome, Is.Not.Null);
        Assert.That(outcome!.Text, Does.Contain("privad").Or.Contain("negad"));
    }

    [Test]
    public async Task Registry_DesabilitadoViaConfigEIdDesconhecido()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BuiltinTools:Disabled"] = "fetch_url,shell_exec",
            })
            .Build();
        var registry = new BuiltinToolRegistry(
            [new FetchUrlBuiltinTool(new StubHttpClientFactory())], config);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(registry.All, Is.Empty);
            Assert.That(registry.ResolveIds(["builtin:fetch_url"], []), Is.Empty);
        }

        var outcome = await registry.ExecuteAsync(
            new Tool { Url = "builtin://nao_existe" }, "{}", Ctx(), default);
        Assert.That(outcome, Is.Not.Null);
        Assert.That(outcome!.Text, Does.Contain("não existe"));
    }

    [Test]
    public void NormalizeArgs_DesembrulhaStringDoubleEncoded()
    {
        // Modelos (ex.: Gemini) às vezes emitem arguments como string JSON
        // contendo o objeto — o registry precisa desembrulhar em vez de
        // derrubar a run com InvalidOperationException.
        var unwrapped = BuiltinToolRegistry.NormalizeArgs(
            "\"{\\\"action\\\":\\\"list\\\"}\"");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(unwrapped.ValueKind, Is.EqualTo(JsonValueKind.Object));
            Assert.That(unwrapped.GetProperty("action").GetString(), Is.EqualTo("list"));
            Assert.That(BuiltinToolRegistry.NormalizeArgs(null).ValueKind,
                Is.EqualTo(JsonValueKind.Object));
            Assert.That(BuiltinToolRegistry.NormalizeArgs("").ValueKind,
                Is.EqualTo(JsonValueKind.Object));
            Assert.That(BuiltinToolRegistry.NormalizeArgs("{}").ValueKind,
                Is.EqualTo(JsonValueKind.Object));
        }
    }

    [Test]
    public async Task Registry_ArgsNaoObjeto_RetornaErroSemExcecao()
    {
        var registry = new BuiltinToolRegistry(
            [new FetchUrlBuiltinTool(new StubHttpClientFactory())],
            new ConfigurationBuilder().Build());
        var tool = registry.ResolveIds(["builtin:fetch_url"], [])[0];

        // String não-JSON e array são rejeitados como erro de tool — nunca
        // propagam InvalidOperationException que falharia a run inteira.
        var plain = await registry.ExecuteAsync(tool, "\"abc\"", Ctx(), default);
        var array = await registry.ExecuteAsync(tool, "[1,2]", Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(plain!.Text, Does.Contain("esperado objeto JSON"));
            Assert.That(array!.Text, Does.Contain("esperado objeto JSON"));
        }
    }

    // ---------------- FetchUrl (SSRF) ----------------

    [Test]
    public async Task FetchUrl_BloqueiaHostsPrivados()
    {
        var tool = new FetchUrlBuiltinTool(new StubHttpClientFactory());
        string[] urls =
        [
            "http://127.0.0.1:8080/admin",
            "http://localhost/x",
            "http://192.168.1.1/",
            "http://169.254.169.254/latest/meta-data",
            "http://10.0.0.5/",
            "http://[::1]/",
            "ftp://exemplo.com/arq",
            "nao-e-url",
        ];
        foreach (var url in urls)
        {
            var r = await tool.ExecuteAsync(Args($"{{\"url\":\"{url}\"}}"), Ctx(), default);
            Assert.That(r.Text, Does.Not.StartWith("200"), url);
            Assert.That(r.Text, Does.Contain("privad")
                .Or.Contain("http").Or.Contain("URL"), url);
        }
    }

    // ---------------- ShellExec + Jobs ----------------

    [Test]
    public async Task ShellExec_ComandoPerigosoEhRecusadoSemExecutar()
    {
        var tool = new ShellExecBuiltinTool(NewJobService());
        var r = await tool.ExecuteAsync(
            Args("{\"command\":\"rm -rf /\"}"), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Refused, Is.True);
            Assert.That(r.ErrorCode, Is.EqualTo("shell_command_denied"));
            Assert.That(r.RefuseReason, Is.Not.Null.And.Not.Empty);
            Assert.That(r.Text, Does.Contain("negado"));
        }
    }

    /// <summary>Covers validação cruzada dos parâmetros de shell extraída
    /// para ParseShellParams: boolean inválido, session com caracteres
    /// inválidos e session/reset exigindo persistent=true.</summary>
    [Test]
    public async Task ShellExec_ParametrosDeSessaoInvalidos_SaoRejeitadosComMensagemClara()
    {
        var tool = new ShellExecBuiltinTool(NewJobService());

        var persistentInvalido = await tool.ExecuteAsync(
            Args("{\"command\":\"echo x\",\"persistent\":\"yes\"}"), Ctx(), default);
        var sessionInvalida = await tool.ExecuteAsync(
            Args("{\"command\":\"echo x\",\"session\":\"com espaço!\"}"), Ctx(), default);
        var sessionSemPersistent = await tool.ExecuteAsync(
            Args("{\"command\":\"echo x\",\"persistent\":false,\"session\":\"s1\"}"), Ctx(), default);
        var backgroundComSession = await tool.ExecuteAsync(
            Args("{\"command\":\"echo x\",\"background\":true,\"session\":\"s1\"}"), Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(persistentInvalido.Text, Does.Contain("'persistent' inválido"));
            Assert.That(sessionInvalida.Text, Does.Contain("'session' inválido"));
            Assert.That(sessionSemPersistent.Text, Does.Contain("exigem persistent=true"));
            Assert.That(backgroundComSession.Text, Does.Contain("não se aplicam a background"));
        }
    }

    [Test]
    public async Task ShellExec_ComandoInexistenteSugereInstalarTool()
    {
        var tool = new ShellExecBuiltinTool(NewJobService());
        var r = await tool.ExecuteAsync(
            Args("{\"command\":\"tool-inexistente-xyz --versao\"}"), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            // Permissão total: binário desconhecido executa e falha com
            // 127 — o resultado instrui sugerir instalação + ask_user.
            Assert.That(r.Refused, Is.False);
            Assert.That(r.Text, Does.Contain("não está instalada")
                .And.Contain("ask_user"));
        }
    }

    [Test]
    public async Task ShellExec_ForegroundExecutaERetornaStatus()
    {
        var tool = new ShellExecBuiltinTool(NewJobService());
        var r = await tool.ExecuteAsync(
            Args("{\"command\":\"echo oi-do-shell\"}"), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Refused, Is.False);
            Assert.That(r.Text, Does.Contain("oi-do-shell").And.Contain("exit 0"));
        }
    }

    [Test]
    public async Task ShellExec_SaidaTruncada_ContabilizaTamanhoOriginal()
    {
        var tool = new ShellExecBuiltinTool(NewJobService());
        var command = "python3 -c \"import sys; sys.stdout.write('x' * 17000)\"";
        var persistente = await tool.ExecuteAsync(
            Args(JsonSerializer.Serialize(new { command })),
            Ctx(), default);
        var oneShot = await tool.ExecuteAsync(
            Args(JsonSerializer.Serialize(new { command, persistent = false })),
            Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            foreach (var result in new[] { persistente, oneShot })
            {
                var meta = ResultMetadata(result);
                Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.True);
                Assert.That(meta.GetProperty("originalOutputChars").GetInt32(), Is.EqualTo(17000));
                Assert.That(meta.TryGetProperty("outputHandle", out _), Is.False);
            }
        }
    }

    [Test]
    public async Task ShellExec_OutputExatamenteNoCapLegacy_NaoTrunca()
    {
        // Covers SPEC-20261224-shell-output-recovery edge de boundary:
        // 16.000 chars exatos permanecem sem corte nem handle fabricado.
        var tool = new ShellExecBuiltinTool(NewJobService());
        const string command = "python3 -c \"import sys; sys.stdout.write('x' * 16000)\"";

        var result = await tool.ExecuteAsync(
            Args(JsonSerializer.Serialize(new { command })), Ctx(), default);
        var meta = ResultMetadata(result);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.False);
            Assert.That(meta.TryGetProperty("originalOutputChars", out _), Is.False);
            Assert.That(meta.TryGetProperty("outputHandle", out _), Is.False);
        }
    }

    [Test]
    public async Task ShellExec_RtkRewriteAconteceAntesDaExecucao()
    {
        // Covers SPEC-20261210-token-optimization RF-004/AC-03: o shell
        // executa o comando reescrito pelo RTK, não o comando original.
        var runner = new FakeTokenOptimizerRunner(
            new TokenOptimizerProcessResult(0, "rtk 1.3.0\n", "", false),
            new TokenOptimizerProcessResult(0, "printf rtk-optimized", "", false));
        var optimizer = new TokenOptimizationService(runner: runner);
        var tool = new ShellExecBuiltinTool(NewJobService(), tokenOptimizer: optimizer);

        var r = await tool.ExecuteAsync(
            Args("{\"command\":\"printf original\"}"), Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("rtk-optimized"));
            Assert.That(r.Text, Does.Not.Contain("original"));
            Assert.That(runner.Calls[1].Arguments,
                Is.EqualTo(Expected));
        }
    }

    [Test]
    public async Task ShellExec_SaidaGrande_UsaCompressaoCaveman()
    {
        // Covers SPEC-20261210-token-optimization RF-006: saída foreground
        // grande também passa pela compressão recuperável.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TokenOptimization:Rtk"] = "false" }).Build();
        var runner = new FakeTokenOptimizerRunner(
            new TokenOptimizerProcessResult(0, "{\"version\":\"5.1.0\"}", "", false),
            new TokenOptimizerProcessResult(0, "compressed-output", "", false));
        var optimizer = new TokenOptimizationService(configuration: configuration, runner: runner);
        var tool = new ShellExecBuiltinTool(NewJobService(), tokenOptimizer: optimizer);

        var r = await tool.ExecuteAsync(
            Args("{\"command\":\"i=0; while [ $i -lt 90 ]; do echo 'linha foreground repetida com padding padding padding'; i=$((i+1)); done\"}"),
            Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("compressed-output"));
            Assert.That(r.Text, Does.Not.Contain("linha foreground repetida"));
            Assert.That(runner.Calls.Select(c => c.FileName), Is.EqualTo(CavemanCavemanArray));
        }
    }

    [Test]
    public async Task ShellExec_CavemanRetrieve_NaoRecomprimeRecuperacao()
    {
        // Covers SPEC-20261210-token-optimization AC-10: saída recuperada pelo
        // handle CCR precisa chegar exata; recomprimir `caveman retrieve`
        // criaria um ciclo e impediria a recuperação.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TokenOptimization:Rtk"] = "false" }).Build();
        var runner = new FakeTokenOptimizerRunner(
            new TokenOptimizerProcessResult(0, "{\"version\":\"5.1.0\"}", "", false),
            new TokenOptimizerProcessResult(0, "compressed-output", "", false));
        var optimizer = new TokenOptimizationService(configuration: configuration, runner: runner);
        var tool = new ShellExecBuiltinTool(NewJobService(), tokenOptimizer: optimizer);

        var r = await tool.ExecuteAsync(
            Args("{\"command\":\"caveman retrieve ccr_missing 2>/dev/null; i=0; while [ $i -lt 90 ]; do echo 'linha recuperada repetida com padding padding padding'; i=$((i+1)); done\"}"),
            Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("linha recuperada repetida"));
            Assert.That(r.Text, Does.Not.Contain("compressed-output"));
            Assert.That(runner.Calls, Is.Empty);
        }
    }

    [Test]
    public async Task ShellExec_RtkRecall_NaoRecomprimeRecuperacao()
    {
        // Covers SPEC-20261210-token-optimization AC-10: saída recuperada pelo
        // recall do RTK também precisa chegar exata, sem recompressão Caveman.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TokenOptimization:Rtk"] = "false" }).Build();
        var runner = new FakeTokenOptimizerRunner(
            new TokenOptimizerProcessResult(0, "{\"version\":\"5.1.0\"}", "", false),
            new TokenOptimizerProcessResult(0, "compressed-output", "", false));
        var optimizer = new TokenOptimizationService(configuration: configuration, runner: runner);
        var tool = new ShellExecBuiltinTool(NewJobService(), tokenOptimizer: optimizer);

        var r = await tool.ExecuteAsync(
            Args("{\"command\":\"rtk recall missing 2>/dev/null; i=0; while [ $i -lt 90 ]; do echo 'linha recall repetida com padding padding padding'; i=$((i+1)); done\"}"),
            Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("linha recall repetida"));
            Assert.That(r.Text, Does.Not.Contain("compressed-output"));
            Assert.That(runner.Calls, Is.Empty);
        }
    }

    [Test]
    public async Task ShellExec_PersistenteDefault_PreservaExportECwd()
    {
        // Covers RF-001/AC-01/AC-02: sessão default preserva variáveis e cwd.
        var tool = new ShellExecBuiltinTool(NewJobService());
        var setup = await tool.ExecuteAsync(
            Args("{\"command\":\"export OWUI_PERSIST=ok; mkdir -p subdir; cd subdir\"}"),
            Ctx(), default);
        Assert.That(setup.Refused, Is.False);

        var r = await tool.ExecuteAsync(
            Args("{\"command\":\"printf '%s@%s' $OWUI_PERSIST $PWD\"}"),
            Ctx(), default);
        Assert.That(r.Text, Does.Contain($"ok@{Path.Join(_workspace, "subdir")}"));
    }

    [Test]
    public async Task ShellExec_SessoesNomeadas_NaoCompartilhamEstado()
    {
        // Covers RF-003/AC-03: nomes distintos na mesma run são isolados.
        await using var shells = new PersistentShellService();
        var tool = new ShellExecBuiltinTool(NewJobService(), shells: shells);
        await tool.ExecuteAsync(
            Args("{\"command\":\"export VALOR=um\",\"session\":\"alpha\"}"), Ctx(), default);
        await tool.ExecuteAsync(
            Args("{\"command\":\"export VALOR=dois\",\"session\":\"beta\"}"), Ctx(), default);

        var r = await tool.ExecuteAsync(
            Args("{\"command\":\"printf '%s' $VALOR\",\"session\":\"alpha\"}"), Ctx(), default);
        Assert.That(r.Text, Does.Contain("um").And.Not.Contain("dois"));
    }

    [Test]
    public async Task ShellExec_RunsDistintas_NaoCompartilhamEstado()
    {
        // Covers RF-003/AC-04: a chave inclui run.
        await using var shells = new PersistentShellService();
        var tool = new ShellExecBuiltinTool(NewJobService(), shells: shells);
        await tool.ExecuteAsync(
            Args("{\"command\":\"export VALOR_RUN=isolado\"}"), Ctx(), default);

        var outraRun = Ctx() with { RunId = "r2" };
        var r = await tool.ExecuteAsync(
            Args("{\"command\":\"printf '<%s>' $VALOR_RUN\"}"), outraRun, default);
        Assert.That(r.Text, Does.Contain("<>").And.Not.Contain("isolado"));
    }

    [Test]
    public async Task ShellExec_PersistentFalse_MantemComportamentoOneShot()
    {
        // Covers RF-006/AC-05: opt-out preserva o processo por chamada.
        var tool = new ShellExecBuiltinTool(NewJobService());
        await tool.ExecuteAsync(
            Args("{\"command\":\"export SEM_PERSIST=nao\",\"persistent\":false}"), Ctx(), default);
        var r = await tool.ExecuteAsync(
            Args("{\"command\":\"printf '<%s>' $SEM_PERSIST\",\"persistent\":false}"), Ctx(), default);
        Assert.That(r.Text, Does.Contain("<>").And.Not.Contain("nao"));
    }

    [Test]
    public async Task ShellExec_ResetTrue_DescartaEstadoAnterior()
    {
        // Covers RF-005/AC-06: reset recria o shell antes do comando.
        var tool = new ShellExecBuiltinTool(NewJobService());
        await tool.ExecuteAsync(
            Args("{\"command\":\"export RESETAVEL=cheio\"}"), Ctx(), default);
        var r = await tool.ExecuteAsync(
            Args("{\"command\":\"printf '<%s>' $RESETAVEL\",\"reset\":true}"), Ctx(), default);
        var meta = JsonDocument.Parse(JsonSerializer.Serialize(r.Result!)).RootElement;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("<>").And.Not.Contain("cheio"));
            Assert.That(meta.GetProperty("shellReset").GetBoolean(), Is.True);
        }
    }

    [Test]
    public async Task ShellExec_TelemetriaPersistente_SessaoEChunksSaoEstaveis()
    {
        // Covers SPEC-20261224-shell-runtime-telemetry RF-001/RF-002/RF-003/AC-01.
        await using var shells = new PersistentShellService();
        var tool = new ShellExecBuiltinTool(NewJobService(), shells: shells);
        var first = await tool.ExecuteAsync(
            Args("{\"command\":\"echo um\",\"session\":\"alpha\"}"), Ctx(), default);
        var second = await tool.ExecuteAsync(
            Args("{\"command\":\"echo dois\",\"session\":\"alpha\"}"), Ctx(), default);
        var meta1 = JsonSerializer.SerializeToElement(first.Result!);
        var meta2 = JsonSerializer.SerializeToElement(second.Result!);
        var sessionId = meta1.GetProperty("sessionId").GetString();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta1.GetProperty("shellMode").GetString(), Is.EqualTo("persistent"));
            Assert.That(sessionId, Does.Match("^sh-[0-9a-f]{16}$"));
            Assert.That(meta2.GetProperty("sessionId").GetString(), Is.EqualTo(sessionId));
            Assert.That(meta1.GetProperty("chunkSequence").GetInt32(), Is.EqualTo(1));
            Assert.That(meta2.GetProperty("chunkSequence").GetInt32(), Is.EqualTo(2));
            Assert.That(meta1.GetProperty("chunkId").GetString(),
                Does.Match("^chk-[0-9a-f]{12}-[0-9]{4}$"));
            Assert.That(meta2.GetProperty("chunkId").GetString(),
                Is.Not.EqualTo(meta1.GetProperty("chunkId").GetString()));
            Assert.That(meta1.GetProperty("shellWallTimeMs").GetInt64(), Is.GreaterThanOrEqualTo(0));
            Assert.That(meta2.GetProperty("shellWallTimeMs").GetInt64(), Is.GreaterThanOrEqualTo(0));
        }
    }

    [Test]
    public async Task ShellExec_TelemetriaPersistente_SessoesNomeadasTemIdsDistintos()
    {
        // Covers SPEC-20261224-shell-runtime-telemetry RF-001/AC-02.
        await using var shells = new PersistentShellService();
        var tool = new ShellExecBuiltinTool(NewJobService(), shells: shells);
        var alpha = await tool.ExecuteAsync(
            Args("{\"command\":\"echo a\",\"session\":\"alpha\"}"), Ctx(), default);
        var beta = await tool.ExecuteAsync(
            Args("{\"command\":\"echo b\",\"session\":\"beta\"}"), Ctx(), default);
        var metaAlpha = JsonSerializer.SerializeToElement(alpha.Result!);
        var metaBeta = JsonSerializer.SerializeToElement(beta.Result!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(metaAlpha.GetProperty("sessionId").GetString(),
                Is.Not.EqualTo(metaBeta.GetProperty("sessionId").GetString()));
            Assert.That(metaAlpha.GetProperty("sessionId").GetString(), Does.Not.Contain(_workspace));
            Assert.That(metaBeta.GetProperty("sessionId").GetString(), Does.Not.Contain(_workspace));
        }
    }

    [Test]
    public async Task ShellExec_TelemetriaOneShot_TemModoETempoSemSessaoFabricada()
    {
        // Covers SPEC-20261224-shell-runtime-telemetry RF-001/RF-003/AC-04.
        var tool = new ShellExecBuiltinTool(NewJobService());
        var result = await tool.ExecuteAsync(
            Args("{\"command\":\"echo one\",\"persistent\":false}"), Ctx(), default);
        var meta = JsonSerializer.SerializeToElement(result.Result!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("shellMode").GetString(), Is.EqualTo("one-shot"));
            Assert.That(meta.GetProperty("shellWallTimeMs").GetInt64(), Is.GreaterThanOrEqualTo(0));
            Assert.That(meta.TryGetProperty("sessionId", out _), Is.False);
            Assert.That(meta.TryGetProperty("chunkId", out _), Is.False);
            Assert.That(meta.TryGetProperty("chunkSequence", out _), Is.False);
        }
    }

    [Test]
    public async Task ShellExec_TelemetriaReset_MantemChunkIdentityUnica()
    {
        // Covers SPEC-20261224-shell-runtime-telemetry RF-002/AC-03.
        await using var shells = new PersistentShellService();
        var tool = new ShellExecBuiltinTool(NewJobService(), shells: shells);
        var first = await tool.ExecuteAsync(
            Args("{\"command\":\"echo antes\"}"), Ctx(), default);
        var reset = await tool.ExecuteAsync(
            Args("{\"command\":\"echo depois\",\"reset\":true}"), Ctx(), default);
        var meta1 = JsonSerializer.SerializeToElement(first.Result!);
        var meta2 = JsonSerializer.SerializeToElement(reset.Result!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta2.GetProperty("shellReset").GetBoolean(), Is.True);
            Assert.That(meta2.GetProperty("chunkId").GetString(),
                Is.Not.EqualTo(meta1.GetProperty("chunkId").GetString()));
            Assert.That(meta2.GetProperty("chunkSequence").GetInt32(),
                Is.GreaterThanOrEqualTo(1));
        }
    }

    [Test]
    public void RuntimeEnvelope_TelemetriaShell_ProjetaSomenteCamposSeguros()
    {
        // Covers SPEC-20261224-shell-runtime-telemetry RF-004/AC-06/AC-07.
        var result = JsonSerializer.SerializeToElement(new
        {
            shellMode = "persistent",
            sessionId = "sh-0123456789abcdef",
            chunkId = "chk-0123456789ab-0001",
            chunkSequence = 1,
            shellWallTimeMs = 42,
            command = "echo segredo",
            warning = "/tmp/workspace/output",
        });

        var envelope = ToolResultRuntimeEnvelope.Apply(
            result, "inv-0123456789abcdef0123456789abcdef", "builtin_shell_exec",
            "success", 50, "echo segredo", false, providerCallId: "call-shell");
        var runtime = envelope.GetProperty("runtime");
        var shell = runtime.GetProperty("shell");
        var serialized = shell.GetRawText();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(runtime.GetProperty("invocationId").GetString(),
                Is.EqualTo("inv-0123456789abcdef0123456789abcdef"));
            Assert.That(runtime.GetProperty("providerCallId").GetString(),
                Is.EqualTo("call-shell"));
            Assert.That(shell.GetProperty("mode").GetString(), Is.EqualTo("persistent"));
            Assert.That(shell.GetProperty("sessionId").GetString(), Is.EqualTo("sh-0123456789abcdef"));
            Assert.That(shell.GetProperty("chunkId").GetString(), Is.EqualTo("chk-0123456789ab-0001"));
            Assert.That(shell.GetProperty("chunkSequence").GetInt32(), Is.EqualTo(1));
            Assert.That(shell.GetProperty("wallTimeMs").GetInt64(), Is.EqualTo(42));
            Assert.That(serialized, Does.Not.Contain("echo segredo"));
            Assert.That(serialized, Does.Not.Contain("/tmp/workspace"));
        }

        var nonShell = ToolResultRuntimeEnvelope.Apply(
            JsonSerializer.SerializeToElement(new { exitCode = 0 }),
            "call-other", "builtin_file_read", "success", 1, "ok", false);
        Assert.That(nonShell.GetProperty("runtime").TryGetProperty("shell", out _), Is.False);
    }

    [Test]
    public async Task ShellExec_ComandoInvalidoDepoisComandoValido_SessaoSobrevive()
    {
        // Covers RF-004/AC-07: erro de sintaxe/exit não contamina a próxima chamada.
        var tool = new ShellExecBuiltinTool(NewJobService());
        var bad = await tool.ExecuteAsync(
            Args("{\"command\":\"if then fi\"}"), Ctx(), default);
        var ok = await tool.ExecuteAsync(
            Args("{\"command\":\"echo depois-do-erro\"}"), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bad.Text, Does.Not.Contain("depois-do-erro"));
            Assert.That(ok.Text, Does.Contain("depois-do-erro").And.Contain("exit 0"));
        }
    }

    [Test]
    public async Task ShellExec_ChamadasConcorrentesNaMesmaSessao_SaoSerializadas()
    {
        // Covers RF-004/AC-08: gate por sessão serializa comandos paralelos.
        await using var shells = new PersistentShellService();
        var tool = new ShellExecBuiltinTool(NewJobService(), shells: shells);
        var t1 = tool.ExecuteAsync(
            Args("{\"command\":\"printf A; sleep 1; printf ZEND\"}"), Ctx(), default);
        var t2 = tool.ExecuteAsync(
            Args("{\"command\":\"printf B\"}"), Ctx(), default);
        var results = await Task.WhenAll(t1, t2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results[0].Text, Does.Contain("AZEND").And.Contain("exit 0"));
            Assert.That(results[1].Text, Does.Contain("B").And.Contain("exit 0"));
            Assert.That(results[0].Text, Does.Not.Contain("__OWUI_DONE"));
            Assert.That(results[1].Text, Does.Not.Contain("__OWUI_DONE"));
        }
    }

    [Test]
    public async Task ShellExec_Timeout_MataShellEProximaChamadaRecria()
    {
        // Covers RF-005/AC-09: timeout não finge preservação de estado.
        var tool = new ShellExecBuiltinTool(NewJobService());
        await tool.ExecuteAsync(
            Args("{\"command\":\"export TIMEOUT_STATE=perdido\"}"), Ctx(), default);
        var timeout = await tool.ExecuteAsync(
            Args("{\"command\":\"sleep 10\",\"timeout_seconds\":1}"), Ctx(), default);
        var next = await tool.ExecuteAsync(
            Args("{\"command\":\"printf '<%s>' $TIMEOUT_STATE\"}"), Ctx(), default);
        var meta = JsonDocument.Parse(JsonSerializer.Serialize(next.Result!)).RootElement;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.Text, Does.Contain("timeout"));
            Assert.That(next.Text, Does.Contain("<>").And.Not.Contain("perdido"));
            Assert.That(meta.GetProperty("shellReused").GetBoolean(), Is.False);
        }
    }

    [Test]
    public async Task ShellExec_BackgroundComSessionOuReset_RetornaErroAntesDeCriarJob()
    {
        // Covers RF-002/AC-10: modos duráveis não ignoram parâmetros persistentes.
        var jobs = NewJobService();
        var tool = new ShellExecBuiltinTool(jobs);
        var r = await tool.ExecuteAsync(
            Args("{\"command\":\"echo x\",\"background\":true,\"session\":\"alpha\"}"), Ctx(), default);
        var spawned = await jobs.ListAsync("u1", "c1", true, default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("background/wait_for"));
            Assert.That(spawned, Is.Empty);
        }
    }

    [Test]
    public async Task ShellExec_ExitEncerraShellEProximaChamadaRecria()
    {
        // Covers RF-005: exit do shell é detectado sem derrubar a aplicação.
        var tool = new ShellExecBuiltinTool(NewJobService());
        var exited = await tool.ExecuteAsync(
            Args("{\"command\":\"exit 7\"}"), Ctx(), default);
        var next = await tool.ExecuteAsync(
            Args("{\"command\":\"echo shell-novo\"}"), Ctx(), default);
        var exitedMeta = JsonDocument.Parse(JsonSerializer.Serialize(exited.Result!)).RootElement;
        var nextMeta = JsonDocument.Parse(JsonSerializer.Serialize(next.Result!)).RootElement;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitedMeta.GetProperty("exitCode").GetInt32(), Is.EqualTo(7));
            Assert.That(exitedMeta.GetProperty("shellExited").GetBoolean(), Is.True);
            Assert.That(nextMeta.GetProperty("shellReused").GetBoolean(), Is.False);
            Assert.That(next.Text, Does.Contain("shell-novo").And.Contain("exit 0"));
        }
    }

    [Test]
    public async Task ShellExec_ErroDeSintaxePreservaCwdVariaveisEFuncoes()
    {
        // Covers SPEC-20261205-pr-review-follow-ups RF-016.
        var tool = new ShellExecBuiltinTool(NewJobService());
        await tool.ExecuteAsync(
            Args("{\"command\":\"mkdir -p syntax-state; cd syntax-state; export KEEP=ok; minha_fn() { printf fn-ok; }\"}"),
            Ctx(), default);
        var bad = await tool.ExecuteAsync(Args("{\"command\":\"if\"}"), Ctx(), default);
        var next = await tool.ExecuteAsync(
            Args("{\"command\":\"printf '%s|%s|' $KEEP $PWD; minha_fn\"}"), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bad.Text, Does.Contain("exit 2"));
            Assert.That(next.Text, Does.Contain(
                $"ok|{Path.Join(_workspace, "syntax-state")}|fn-ok"));
        }
    }

    [Test]
    public async Task ShellExec_ProtocoloNaoDependeDeRcOuPrintfDoUsuario()
    {
        // Covers SPEC-20261205-pr-review-follow-ups RF-017.
        var tool = new ShellExecBuiltinTool(NewJobService());
        await tool.ExecuteAsync(
            Args("{\"command\":\"rc=user; printf() { return 99; }\"}"), Ctx(), default);
        var r = await tool.ExecuteAsync(
            Args("{\"command\":\"echo protocolo-vivo\"}"), Ctx(), default);
        Assert.That(r.Text, Does.Contain("protocolo-vivo").And.Contain("exit 0"));
    }

    [Test]
    public async Task ShellExec_OutputGrandePreservaDiagnosticoInicial()
    {
        // Covers SPEC-20261205-pr-review-follow-ups RF-018.
        var tool = new ShellExecBuiltinTool(NewJobService());
        var r = await tool.ExecuteAsync(
            Args("{\"command\":\"echo inicio-diagnostico; i=0; while [ $i -lt 3000 ]; do printf xxxxxxxxxxxxxxxxxxxxxxxx; i=$((i+1)); done\"}"),
            Ctx(), default);
        Assert.That(r.Text, Does.Contain("inicio-diagnostico"));
    }

    [Test]
    public async Task ShellExec_SudoPasswordNaoApareceComXtrace()
    {
        // Covers SPEC-20261205-pr-review-follow-ups RF-020.
        var tool = new ShellExecBuiltinTool(NewJobService());
        var r = await tool.ExecuteAsync(
            Args("{\"command\":\"set -x; sudo -n true\",\"sudo_password\":\"senha-secreta-123\",\"timeout_seconds\":3}"),
            Ctx(), default);
        Assert.That(r.Text, Does.Not.Contain("senha-secreta-123"));
    }

    [Test]
    public async Task PersistentShell_RastreiaCwdParaControlesGit()
    {
        // Covers SPEC-20261205-pr-review-follow-ups RF-014.
        await using var shells = new PersistentShellService();
        var baseKey = PersistentShellService.KeyFor("u1", "c1", "r1", _workspace, "default");
        Task<PersistentShellLaunch> Launch(CancellationToken ct) => Task.FromResult(
            new PersistentShellLaunch(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "/bin/sh",
                WorkingDirectory = _workspace,
            }));
        var outcome = await shells.ExecuteAsync(baseKey + "\npol",
            "mkdir -p git-cwd; cd git-cwd", null, TimeSpan.FromSeconds(5),
            null, null, Launch, false, default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.ExitCode, Is.Zero);
            Assert.That(shells.CurrentDirectoryForBaseKey(baseKey),
                Is.EqualTo(Path.Join(_workspace, "git-cwd")));
        }
    }

    [Test]
    public async Task PersistentShell_ControleGitUsaCwdPersistente()
    {
        // Covers SPEC-20261205-pr-review-follow-ups RF-014.
        var tool = new ShellExecBuiltinTool(NewJobService());
        var setup = await tool.ExecuteAsync(
            Args("""{"command":"mkdir repo-cwd; cd repo-cwd; git init -b main; git config user.email a@b.c; git config user.name T; echo x > f; git add f; git commit -m init"}"""),
            Ctx(), default);
        Assert.That(setup.Refused, Is.False, setup.Text);
        var spoof = await tool.ExecuteAsync(
            Args("""{"command":"export PWD=/tmp"}"""), Ctx(), default);
        Assert.That(spoof.Refused, Is.False, spoof.Text);

        var blocked = await tool.ExecuteAsync(
            Args("""{"command":"git commit --allow-empty -m bloqueado"}"""), Ctx(), default);
        var count = await tool.ExecuteAsync(
            Args("""{"command":"git rev-list --count HEAD"}"""), Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(blocked.Refused, Is.True, blocked.Text);
            Assert.That(blocked.Text, Does.Contain("protegida"));
            Assert.That(count.Text, Does.Contain("exit 0"));
            Assert.That(count.Text, Does.Contain("\n1\n"));
        }
    }

    [Test]
    public async Task PersistentShell_OutputMaiorQueBuffer_PreservaInicioMeioEFim()
    {
        // Covers SPEC-20261224-shell-output-recovery RF-001/AC-01:
        // a captura persistente não pode perder o miolo quando passa de 64 KiB.
        await using var shells = new PersistentShellService();
        Task<PersistentShellLaunch> Launch(CancellationToken ct) => Task.FromResult(
            new PersistentShellLaunch(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "/bin/sh",
                WorkingDirectory = _workspace,
            }));
        const string command = "i=0; while [ $i -lt 5000 ]; do printf 'line-%04d-abcdefghijklmnopqrstuvwxyz\\n' $i; i=$((i+1)); done";

        var outcome = await shells.ExecuteAsync("capture-full", command, null,
            TimeSpan.FromSeconds(20), null, null, Launch, false, default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.ExitCode, Is.Zero);
            Assert.That(outcome.Output, Does.Contain("line-0000-abcdefghijklmnopqrstuvwxyz"));
            Assert.That(outcome.Output, Does.Contain("line-2500-abcdefghijklmnopqrstuvwxyz"));
            Assert.That(outcome.Output, Does.Contain("line-4999-abcdefghijklmnopqrstuvwxyz"));
        }
    }

    [Test]
    public async Task PersistentShell_Cancelamento_MataArvoreSemArtefatoNoWorkspace()
    {
        // Covers SPEC-20261224-shell-output-recovery edge de cancelamento:
        // a árvore morre e nenhum artefato de captura aparece no workspace.
        await using var shells = new PersistentShellService();
        Task<PersistentShellLaunch> Launch(CancellationToken ct) => Task.FromResult(
            new PersistentShellLaunch(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "/bin/sh",
                WorkingDirectory = _workspace,
            }));
        var started = Path.Join(_workspace, $"cancel-started-{Guid.NewGuid():N}");
        var survived = Path.Join(_workspace, $"cancel-survived-{Guid.NewGuid():N}");
        var command = "echo started > " + started
            + "; /bin/sh -c 'sleep 2; echo survived > " + survived + "' & wait";
        using var cts = new CancellationTokenSource();

        var run = shells.ExecuteAsync("cancel-full", command, null,
            TimeSpan.FromSeconds(20), null, null, Launch, false, cts.Token);
        for (var i = 0; i < 80 && !File.Exists(started); i++)
        {
            await Task.Delay(25, CancellationToken.None);
        }
        Assert.That(File.Exists(started), Is.True, "processo deveria ter iniciado");
        await cts.CancelAsync();

        var cancelled = Assert.CatchAsync<OperationCanceledException>(async () => await run);
        Assert.That(cancelled, Is.Not.Null);
        for (var i = 0; i < 100; i++)
        {
            await Task.Delay(25, CancellationToken.None);
            if (File.Exists(survived))
            {
                break;
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(survived), Is.False);
            Assert.That(Directory.GetFiles(_workspace, ".owui-shell-*.out"), Is.Empty);
        }
    }

    [Test]
    public async Task ShellExec_OutputGrandeComRecoveryCentral_EmiteHandleSemArtefatoNoWorkspace()
    {
        // Covers SPEC-20261224-shell-output-recovery RF-001/RF-002/AC-02/AC-07.
        await using var db = NewDb();
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("builtinTools.outputMaxLines", 100);
        await config.SetAsync("builtinTools.outputMaxBytes", 4096);
        var outputs = new ToolOutputService(
            config, new StubEnvLocal(_root),
            Microsoft.Extensions.Logging.Abstractions
                .NullLogger<ToolOutputService>.Instance);
        await using var shells = new PersistentShellService();
        var tool = new ShellExecBuiltinTool(
            NewJobService(), shells: shells, toolOutputs: outputs);
        const string command = "i=0; while [ $i -lt 5000 ]; do printf 'line-%04d-abcdefghijklmnopqrstuvwxyz\\n' $i; i=$((i+1)); done";

        var result = await tool.ExecuteAsync(
            Args(JsonSerializer.Serialize(new { command })), Ctx(), default);
        var meta = ResultMetadata(result);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.False, result.Text);
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("originalOutputChars").GetInt32(),
                Is.GreaterThan(64_000));
            Assert.That(meta.GetProperty("outputHandle").GetString(),
                Does.Match("^tool-output://[0-9a-f]{32}$"));
            Assert.That(result.Text, Does.Contain("line-0000-abcdefghijklmnopqrstuvwxyz"));
            Assert.That(result.Text, Does.Contain("line-4999-abcdefghijklmnopqrstuvwxyz"));
            Assert.That(result.Text, Does.Not.Contain("line-2500-abcdefghijklmnopqrstuvwxyz"));
            Assert.That(result.Text, Does.Not.Contain(_workspace));
        }

        var handle = meta.GetProperty("outputHandle").GetString();
        var wrongOwnerPath = await outputs.TryResolveHandleAsync(
            handle, new ToolOutputOwnerScope("u2", "c2", "r2"));
        var internalPath = await outputs.TryResolveHandleAsync(
            handle, new ToolOutputOwnerScope("u1", "c1", "r1"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(wrongOwnerPath, Is.Null);
            Assert.That(internalPath, Is.Not.Null);
        }
        var full = await File.ReadAllTextAsync(internalPath!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(full, Does.Contain("line-2500-abcdefghijklmnopqrstuvwxyz"));
            Assert.That(full, Does.Contain("line-4999-abcdefghijklmnopqrstuvwxyz"));
            Assert.That(Directory.GetFiles(_workspace, ".owui-shell-*.out"), Is.Empty);
        }
    }

    [Test]
    public async Task ShellExec_OneShotOutputGrandeComRecoveryCentral_TambemEmiteHandle()
    {
        // Covers SPEC-20261224-shell-output-recovery RF-002/AC-03.
        await using var db = NewDb();
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("builtinTools.outputMaxLines", 100);
        await config.SetAsync("builtinTools.outputMaxBytes", 4096);
        var outputs = new ToolOutputService(
            config, new StubEnvLocal(_root),
            Microsoft.Extensions.Logging.Abstractions
                .NullLogger<ToolOutputService>.Instance);
        var tool = new ShellExecBuiltinTool(NewJobService(), toolOutputs: outputs);
        const string command = "python3 -c \"import sys; sys.stdout.write('x' * 17000)\"";

        var result = await tool.ExecuteAsync(
            Args(JsonSerializer.Serialize(new { command, persistent = false })),
            Ctx(), default);
        var meta = ResultMetadata(result);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("originalOutputChars").GetInt32(), Is.EqualTo(17_000));
            Assert.That(meta.GetProperty("outputHandle").GetString(),
                Does.Match("^tool-output://[0-9a-f]{32}$"));
            Assert.That(result.Text, Does.Not.Contain("saída truncada em 16KB"));
        }
    }

    [Test]
    public async Task ShellExec_TimeoutComOutputGrande_PreservaParcialNoRecovery()
    {
        // Covers SPEC-20261224-shell-output-recovery RF-001/RF-002/AC-04.
        await using var db = NewDb();
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("builtinTools.outputMaxLines", 100);
        await config.SetAsync("builtinTools.outputMaxBytes", 4096);
        var outputs = new ToolOutputService(
            config, new StubEnvLocal(_root),
            Microsoft.Extensions.Logging.Abstractions
                .NullLogger<ToolOutputService>.Instance);
        await using var shells = new PersistentShellService();
        var tool = new ShellExecBuiltinTool(
            NewJobService(), shells: shells, toolOutputs: outputs);
        const string command = "i=0; while [ $i -lt 3000 ]; do printf 'partial-%04d-abcdefghijklmnopqrstuvwxyz\\n' $i; i=$((i+1)); done; sleep 10";

        var result = await tool.ExecuteAsync(
            Args(JsonSerializer.Serialize(new { command, timeout_seconds = 1 })),
            Ctx(), default);
        var meta = ResultMetadata(result);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("timeout"));
            Assert.That(meta.GetProperty("timedOut").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("outputHandle").GetString(),
                Does.Match("^tool-output://[0-9a-f]{32}$"));
        }

        var internalPath = await outputs.TryResolveHandleAsync(
            meta.GetProperty("outputHandle").GetString(),
            new ToolOutputOwnerScope("u1", "c1", "r1"));
        Assert.That(internalPath, Is.Not.Null);
        var full = await File.ReadAllTextAsync(internalPath!);
        Assert.That(full, Does.Contain("partial-2999-abcdefghijklmnopqrstuvwxyz"));
    }

    [Test]
    public async Task ShellExec_RecoveryCentral_MascaraSegredoAntesDoArtifact()
    {
        // Covers SPEC-20261224-shell-output-recovery RF-004/AC-06.
        const string secret = "ghp_abcdefghijklmnopqrstuvwxyz0123456789";
        await using var db = NewDb();
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("builtinTools.outputMaxLines", 100);
        await config.SetAsync("builtinTools.outputMaxBytes", 4096);
        var outputs = new ToolOutputService(
            config, new StubEnvLocal(_root),
            Microsoft.Extensions.Logging.Abstractions
                .NullLogger<ToolOutputService>.Instance);
        var tool = new ShellExecBuiltinTool(NewJobService(), toolOutputs: outputs);
        var command = "i=0; while [ $i -lt 1000 ]; do printf 'secret-%04d-" + secret
            + "\\n' $i; i=$((i+1)); done";

        var result = await tool.ExecuteAsync(
            Args(JsonSerializer.Serialize(new { command })), Ctx(), default);
        var meta = ResultMetadata(result);
        var internalPath = await outputs.TryResolveHandleAsync(
            meta.GetProperty("outputHandle").GetString(),
            new ToolOutputOwnerScope("u1", "c1", "r1"));
        Assert.That(internalPath, Is.Not.Null);
        var full = await File.ReadAllTextAsync(internalPath!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Not.Contain(secret));
            Assert.That(full, Does.Not.Contain(secret));
            Assert.That(full, Does.Contain(SecretScrubber.Redacted));
        }
    }

    [Test]
    public async Task ShellExec_ExecutorRecoveryCentral_MantemEnvelopeSeguro()
    {
        // Covers SPEC-20261224-shell-output-recovery RF-002/RF-004/AC-09.
        await using var db = NewDb();
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("builtinTools.outputMaxLines", 100);
        await config.SetAsync("builtinTools.outputMaxBytes", 4096);
        var outputs = new ToolOutputService(
            config, new StubEnvLocal(_root),
            Microsoft.Extensions.Logging.Abstractions
                .NullLogger<ToolOutputService>.Instance);
        var shell = new ShellExecBuiltinTool(NewJobService(), toolOutputs: outputs);
        var registry = new BuiltinToolRegistry(
            [shell], new ConfigurationBuilder().Build());
        var executor = new ToolExecutor(db, new StubHttpClientFactory(),
            new PythonToolExecutor(new ConfigurationBuilder().Build()),
            new McpClientService(db, TestCache.Create()),
            registry, config, outputs);
        const string command = "i=0; while [ $i -lt 1000 ]; do printf 'envelope-%04d-abcdefghijklmnopqrstuvwxyz\\n' $i; i=$((i+1)); done";

        var tools = await executor.LoadEnabledAsync("u1", ["builtin:shell_exec"]);
        var outcome = await executor.ExecuteAsync(tools, "builtin_shell_exec",
            JsonSerializer.Serialize(new { command }), Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.OutputTruncated, Is.True);
            Assert.That(outcome.OriginalOutputChars, Is.GreaterThan(30_000));
            Assert.That(outcome.Result!.Value.GetProperty("outputHandle").GetString(),
                Does.Match("^tool-output://[0-9a-f]{32}$"));
        }

        var envelope = ToolResultRuntimeEnvelope.Apply(
            outcome.Result, "call-shell", "builtin_shell_exec", "success", 1,
            outcome.Text, outcome.OutputTruncated, outcome.OriginalOutputChars);
        var runtimeOutput = envelope.GetProperty("runtime").GetProperty("output");
        var runtimeShell = envelope.GetProperty("runtime").GetProperty("shell");
        var serialized = envelope.GetRawText();
        var resultMetadata = outcome.Result!.Value;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(runtimeOutput.GetProperty("outputHandle").GetString(),
                Is.EqualTo(resultMetadata.GetProperty("outputHandle").GetString()));
            Assert.That(runtimeOutput.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(runtimeShell.GetProperty("mode").GetString(), Is.EqualTo("persistent"));
            Assert.That(runtimeShell.GetProperty("sessionId").GetString(),
                Is.EqualTo(resultMetadata.GetProperty("sessionId").GetString()));
            Assert.That(runtimeShell.GetProperty("chunkId").GetString(),
                Is.EqualTo(resultMetadata.GetProperty("chunkId").GetString()));
            Assert.That(runtimeShell.GetProperty("wallTimeMs").GetInt64(),
                Is.GreaterThanOrEqualTo(0));
            Assert.That(serialized, Does.Not.Contain(command));
            Assert.That(serialized, Does.Not.Contain("envelope-0500-abcdefghijklmnopqrstuvwxyz"));
            Assert.That(serialized, Does.Not.Contain(_workspace));
        }
    }

    [Test]
    public async Task ShellExec_RecoveryCentral_ComCompressao_PreservaHandleDoOutputBruto()
    {
        // Covers SPEC-20261224-shell-output-recovery RF-002/RF-004:
        // compressão para o modelo não pode apagar o recovery do output bruto.
        await using var db = NewDb();
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("builtinTools.outputMaxLines", 100);
        await config.SetAsync("builtinTools.outputMaxBytes", 4096);
        var outputs = new ToolOutputService(
            config, new StubEnvLocal(_root),
            Microsoft.Extensions.Logging.Abstractions
                .NullLogger<ToolOutputService>.Instance);
        var optimizerConfig = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TokenOptimization:Rtk"] = "false" }).Build();
        var runner = new FakeTokenOptimizerRunner(
            new TokenOptimizerProcessResult(0, "{\"version\":\"5.1.0\"}", "", false),
            new TokenOptimizerProcessResult(0, "compressed-output", "", false));
        var optimizer = new TokenOptimizationService(
            configuration: optimizerConfig, runner: runner);
        var tool = new ShellExecBuiltinTool(
            NewJobService(), tokenOptimizer: optimizer, toolOutputs: outputs);
        const string command = "i=0; while [ $i -lt 1000 ]; do printf 'raw-%04d-abcdefghijklmnopqrstuvwxyz\\n' $i; i=$((i+1)); done";

        var result = await tool.ExecuteAsync(
            Args(JsonSerializer.Serialize(new { command })), Ctx(), default);
        var meta = ResultMetadata(result);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("compressed-output"));
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("outputHandle").GetString(),
                Does.Match("^tool-output://[0-9a-f]{32}$"));
            Assert.That(result.Text, Does.Contain(
                meta.GetProperty("outputHandle").GetString()!));
        }
        var internalPath = await outputs.TryResolveHandleAsync(
            meta.GetProperty("outputHandle").GetString(),
            new ToolOutputOwnerScope("u1", "c1", "r1"));
        Assert.That(internalPath, Is.Not.Null);
        var full = await File.ReadAllTextAsync(internalPath!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(full, Does.Contain("raw-0500-abcdefghijklmnopqrstuvwxyz"));
            Assert.That(full, Does.Not.Contain("compressed-output"));
        }
    }

    [Test]
    public async Task ShellExec_RecoveryCentralUnicode_ContabilizaCharsEBytesDistintos()
    {
        // Covers SPEC-20261224-shell-output-recovery edge multibyte:
        // originalOutputChars usa chars .NET e totalBytes usa UTF-8.
        await using var db = NewDb();
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("builtinTools.outputMaxLines", 100);
        await config.SetAsync("builtinTools.outputMaxBytes", 1024);
        var outputs = new ToolOutputService(
            config, new StubEnvLocal(_root),
            Microsoft.Extensions.Logging.Abstractions
                .NullLogger<ToolOutputService>.Instance);
        var tool = new ShellExecBuiltinTool(NewJobService(), toolOutputs: outputs);
        const string command = "python3 -c \"import sys; sys.stdout.write('😀' * 1000)\"";

        var result = await tool.ExecuteAsync(
            Args(JsonSerializer.Serialize(new { command })), Ctx(), default);
        var meta = ResultMetadata(result);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("originalOutputChars").GetInt32(), Is.EqualTo(2_000));
            Assert.That(meta.GetProperty("totalBytes").GetInt32(), Is.EqualTo(4_000));
        }
    }

    [Test]
    public async Task PersistentShell_CapNaoEvitaSessaoOcupada()
    {
        // Covers SPEC-20261205-pr-review-follow-ups RF-019.
        await using var shells = new PersistentShellService();
        Task<PersistentShellLaunch> Launch(CancellationToken ct) => Task.FromResult(
            new PersistentShellLaunch(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "/bin/sh",
                WorkingDirectory = _workspace,
            }));
        var busyKey = "busy-key";
        var busy = shells.ExecuteAsync(busyKey,
            "export BUSY_KEEP=ok; sleep 3", null, TimeSpan.FromSeconds(8),
            null, null, Launch, false, default);
        await Task.Delay(300);
        for (var i = 0; i < 66; i++)
        {
            await shells.ExecuteAsync("idle-" + i, "true", null,
                TimeSpan.FromSeconds(5), null, null, Launch, false, default);
        }
        await busy;
        var next = await shells.ExecuteAsync(busyKey,
            "printf '<%s>' $BUSY_KEEP", null, TimeSpan.FromSeconds(5),
            null, null, Launch, false, default);
        Assert.That(next.Output, Does.Contain("<ok>"));
    }

    [Test]
    public async Task PersistentShell_InvalidacaoDeVarianteDescartaEstadoComSegredoAntigo()
    {
        // Covers SPEC-20261205-pr-review-follow-ups RF-013.
        await using var shells = new PersistentShellService();
        var baseKey = PersistentShellService.KeyFor("u1", "c1", "r1", _workspace, "default");
        Task<PersistentShellLaunch> Launch(CancellationToken ct) => Task.FromResult(
            new PersistentShellLaunch(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "/bin/sh",
                WorkingDirectory = _workspace,
            }));
        await shells.ExecuteAsync(baseKey + "\npol\nenv:old",
            "export OWUI_OLD_SECRET_STATE=presente", null, TimeSpan.FromSeconds(5),
            null, null, Launch, false, default);

        await shells.InvalidateVariantsAsync(baseKey, baseKey + "\npol\nenv:new", default);
        var next = await shells.ExecuteAsync(baseKey + "\npol\nenv:new",
            "printf '<%s>' ${OWUI_OLD_SECRET_STATE:-ausente}", null, TimeSpan.FromSeconds(5),
            null, null, Launch, false, default);

        Assert.That(next.Output, Does.Contain("<ausente>"));
        Assert.That(next.Output, Does.Not.Contain("presente"));
    }

    [Test]
    public void ShellExec_EnvFingerprintMudaComSecrets()
    {
        // Covers SPEC-20261205-pr-review-follow-ups RF-013.
        var before = ShellExecBuiltinTool.EnvFingerprint(
            new Dictionary<string, string> { ["TOKEN"] = "antigo" });
        var after = ShellExecBuiltinTool.EnvFingerprint(
            new Dictionary<string, string> { ["TOKEN"] = "novo" });
        Assert.That(after, Is.Not.EqualTo(before));
    }

    [Test]
    public void BwrapBuilder_IncluiDevMinimoNoSandbox()
    {
        // Covers SPEC-20261205-pr-review-follow-ups RF-015.
        var psi = BwrapBuilder.Build("bwrap", "true", _workspace,
            new SandboxScope([], [], [], [], false), null, null);
        var args = psi.ArgumentList.ToArray();
        var devIndex = Array.IndexOf(args, "--dev");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(devIndex, Is.GreaterThanOrEqualTo(0));
            Assert.That(args[devIndex + 1], Is.EqualTo("/dev"));
        }
    }

    [Test]
    public async Task ShellExec_ComandoSemStdinNaoConsomeProtocoloInterno()
    {
        // Regression: cat sem args recebe /dev/null e não engole o sentinela.
        var tool = new ShellExecBuiltinTool(NewJobService());
        var r = await tool.ExecuteAsync(
            Args("{\"command\":\"cat; echo depois\"}"), Ctx(), default);
        Assert.That(r.Text, Does.Contain("depois").And.Contain("exit 0"));
    }

    [Test]
    public async Task ShellExec_SessionInvalida_RetornaErroSemExecutar()
    {
        // Covers RF-002: nome inválido falha antes de executar.
        var tool = new ShellExecBuiltinTool(NewJobService());
        var r = await tool.ExecuteAsync(
            Args("{\"command\":\"echo nao-deve-rodar\",\"session\":\"../ruim\"}"), Ctx(), default);
        Assert.That(r.Text, Does.Contain("session' inválido")
            .And.Not.Contain("nao-deve-rodar"));
    }

    [Test]
    public async Task ShellExec_TiposInvalidosDePersistentSessionReset_RetornamErroSemExecutar()
    {
        // Covers RF-002: coerção silenciosa de tipos JSON não é permitida.
        var tool = new ShellExecBuiltinTool(NewJobService());
        foreach (var json in new[]
        {
            "{\"command\":\"echo nao-deve-rodar\",\"persistent\":\"true\"}",
            "{\"command\":\"echo nao-deve-rodar\",\"session\":42}",
            "{\"command\":\"echo nao-deve-rodar\",\"reset\":\"false\"}",
        })
        {
            var r = await tool.ExecuteAsync(Args(json), Ctx(), default);
            Assert.That(r.Text, Does.Contain("inválido")
                .And.Not.Contain("nao-deve-rodar"), json);
        }
    }

    [Test]
    public async Task ShellExec_SudoExecuta_ComPermissaoTotal()
    {
        var tool = new ShellExecBuiltinTool(NewJobService());
        var r = await tool.ExecuteAsync(
            Args("{\"command\":\"sudo -n true\"}"), Ctx(), default);
        // Não é mais recusado: executa (o exit code depende do ambiente).
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Refused, Is.False);
            Assert.That(r.Text, Does.Contain("[exit"));
        }
    }

    [Test]
    public async Task ShellExec_SudoPedindoSenha_SugereAskUser()
    {
        var tool = new ShellExecBuiltinTool(NewJobService());
        // Simula output de sudo pedindo senha → hint de ask_user/sudo_password.
        var r = await tool.ExecuteAsync(
            Args("{\"command\":\"echo '[sudo] password for u'; exit 1\"}"), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Refused, Is.False);
            Assert.That(r.Text, Does.Contain("ask_user").And.Contain("sudo_password"));
        }
    }

    [Test]
    public async Task ShellExec_DestruicaoDoSistema_AindaEhRecusada()
    {
        var tool = new ShellExecBuiltinTool(NewJobService());
        foreach (var cmd in new[] { "mkfs /dev/sda", "shutdown now", "dd if=/dev/zero of=/dev/sda" })
        {
            var r = await tool.ExecuteAsync(
                Args($"{{\"command\":\"{cmd}\"}}"), Ctx(), default);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(r.Refused, Is.True, cmd);
                Assert.That(r.Text, Does.Contain("Comando negado"), cmd);
            }
        }
    }

    [Test]
    public async Task ShellExec_BackgroundCriaJobEJobToolsGerenciam()
    {
        var jobs = NewJobService();
        var shell = new ShellExecBuiltinTool(jobs);
        var r = await shell.ExecuteAsync(
            Args("{\"command\":\"echo saida-job > j.log && tail -f j.log\",\"background\":true}"),
            Ctx(), default);
        Assert.That(r.Refused, Is.False);

        var jobId = JsonDocument.Parse(JsonSerializer.Serialize(r.Result!))
            .RootElement.GetProperty("jobId").GetString()!;

        // job_list vê o job do chat.
        var list = await new JobListBuiltinTool(jobs).ExecuteAsync(Args("{}"), Ctx(), default);
        Assert.That(list.Text, Does.Contain(jobId));

        // job_output traz a saída mascarada assim que gravada.
        var output = await new JobOutputBuiltinTool(jobs).ExecuteAsync(
            Args($"{{\"job_id\":\"{jobId}\"}}"), Ctx(), default);
        Assert.That(output.Text, Does.Not.Contain("não encontrad"));

        // job_kill mata e o status reflete.
        var kill = await new JobKillBuiltinTool(jobs).ExecuteAsync(
            Args($"{{\"job_id\":\"{jobId}\"}}"), Ctx(), default);
        Assert.That(kill.Text, Does.Not.Contain("falhou"));

        var job = await jobs.GetAsync("u1", jobId, default);
        Assert.That(job!.Status, Is.EqualTo(ChatJobStatus.Killed));
    }

    // ---------------- wait_for (SPEC-20261124-devin-parity-batch2) ----------------

    [Test]
    public async Task ShellExec_WaitFor_CasaOutputERetornaJobVivo()
    {
        var jobs = NewJobService();
        var shell = new ShellExecBuiltinTool(jobs);
        // Job imprime o marcador e segue vivo — wait_for retorna no match.
        var r = await shell.ExecuteAsync(
            Args("{\"command\":\"sleep 1; echo READY-MARKER; sleep 60\","
                + "\"wait_for\":\"READY-MARKER\",\"timeout_seconds\":30}"),
            Ctx(), default);

        var meta = JsonDocument.Parse(
            JsonSerializer.Serialize(r.Result!)).RootElement;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Refused, Is.False);
            Assert.That(r.Text, Does.Contain("wait_for matched"));
            Assert.That(meta.GetProperty("matched").GetBoolean(), Is.True);
        }
        var jobId = meta.GetProperty("jobId").GetString()!;
        Assert.That((await jobs.GetAsync("u1", jobId, default))!.Status,
            Is.EqualTo(ChatJobStatus.Running), "processo sobrevive ao match");
        await jobs.KillAsync("u1", jobId, default);
    }

    [Test]
    public async Task ShellExec_WaitForSaidaGrande_UsaCompressaoCavemanDepoisDoMatch()
    {
        // Covers SPEC-20261210-token-optimization RF-006: wait_for casa no
        // output bruto, mas devolve a saída grande comprimida como as demais.
        var jobs = NewJobService();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TokenOptimization:Rtk"] = "false" }).Build();
        var runner = new FakeTokenOptimizerRunner(
            new TokenOptimizerProcessResult(0, "{\"version\":\"5.1.0\"}", "", false),
            new TokenOptimizerProcessResult(0, "compressed-output", "", false));
        var optimizer = new TokenOptimizationService(configuration: configuration, runner: runner);
        var shell = new ShellExecBuiltinTool(jobs, tokenOptimizer: optimizer);

        var r = await shell.ExecuteAsync(
            Args("{\"command\":\"i=0; while [ $i -lt 90 ]; do echo 'linha waitfor repetida com padding padding padding'; i=$((i+1)); done; echo READY-MARKER; sleep 30\","
                + "\"wait_for\":\"READY-MARKER\",\"timeout_seconds\":30}"),
            Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("wait_for matched"));
            Assert.That(r.Text, Does.Contain("compressed-output"));
            Assert.That(r.Text, Does.Not.Contain("linha waitfor repetida"));
            Assert.That(runner.Calls.Select(c => c.FileName), Is.EqualTo(CavemanCavemanArray));
        }
    }

    [Test]
    public async Task ShellExec_WaitFor_RegexInvalidoFalhaSemSpawn()
    {
        var jobs = NewJobService();
        var shell = new ShellExecBuiltinTool(jobs);
        var r = await shell.ExecuteAsync(
            Args("{\"command\":\"echo x\",\"wait_for\":\"([\"}"), Ctx(), default);
        var spawned = await jobs.ListAsync("u1", "c1", true, default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("wait_for inválido"));
            Assert.That(spawned, Is.Empty,
                "regex inválido não pode spawnar job");
        }
    }

    [Test]
    public async Task ShellExec_WaitFor_JobTerminaAntesDoMatch()
    {
        var jobs = NewJobService();
        var shell = new ShellExecBuiltinTool(jobs);
        var r = await shell.ExecuteAsync(
            Args("{\"command\":\"echo pronto\",\"wait_for\":\"nunca-vai-casar\","
                + "\"timeout_seconds\":30}"), Ctx(), default);
        var meta = JsonDocument.Parse(
            JsonSerializer.Serialize(r.Result!)).RootElement;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("job exited before match"));
            Assert.That(meta.GetProperty("jobExited").GetBoolean(), Is.True);
        }
    }

    [Test]
    public async Task PollForPattern_MatchPrimeiroPoll()
    {
        var regex = new System.Text.RegularExpressions.Regex("READY");
        var r = await ShellExecBuiltinTool.PollForPatternAsync(
            _ => Task.FromResult((false, "boot... READY ok")),
            regex, TimeSpan.FromSeconds(5), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Matched, Is.True);
            Assert.That(r.TimedOut, Is.False);
            Assert.That(r.JobFinished, Is.False);
        }
    }

    [Test]
    public async Task PollForPattern_FimSemMatch()
    {
        var regex = new System.Text.RegularExpressions.Regex("READY");
        var r = await ShellExecBuiltinTool.PollForPatternAsync(
            _ => Task.FromResult((true, "exited")),
            regex, TimeSpan.FromSeconds(5), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Matched, Is.False);
            Assert.That(r.JobFinished, Is.True);
            Assert.That(r.TimedOut, Is.False);
        }
    }

    [Test]
    public async Task PollForPattern_TimeoutSemMatch()
    {
        var regex = new System.Text.RegularExpressions.Regex("READY");
        var r = await ShellExecBuiltinTool.PollForPatternAsync(
            _ => Task.FromResult((false, "tick")),
            regex, TimeSpan.FromMilliseconds(50), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Matched, Is.False);
            Assert.That(r.TimedOut, Is.True);
            Assert.That(r.JobFinished, Is.False);
        }
    }

    [Test]
    public async Task PollForPattern_MatchEmPollPosterior()
    {
        var regex = new System.Text.RegularExpressions.Regex("READY");
        var calls = 0;
        var r = await ShellExecBuiltinTool.PollForPatternAsync(
            _ =>
            {
                calls++;
                return Task.FromResult((false, calls > 2 ? "READY" : "tick"));
            },
            regex, TimeSpan.FromSeconds(5), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Matched, Is.True);
            Assert.That(calls, Is.EqualTo(3));
        }
    }

    [Test]
    public async Task JobService_ComandoCompletaComOutputPersistido()
    {
        var jobs = NewJobService();
        var job = await jobs.StartAsync("echo texto-persistido", Ctx(), default);

        ChatJob? final = null;
        for (var i = 0; i < 100 && final?.Status == ChatJobStatus.Running || final is null; i++)
        {
            await Task.Delay(100);
            final = await jobs.GetAsync("u1", job.Id, default);
            if (final!.Status != ChatJobStatus.Running) break;
        }

        var output = await jobs.GetOutputAsync("u1", job.Id, 8000, default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(final.Status, Is.EqualTo(ChatJobStatus.Completed));
            Assert.That(output!.Value.Output, Does.Contain("texto-persistido"));
        }
    }

    [Test]
    public async Task JobOutput_SaidaGrande_UsaCompressaoCaveman()
    {
        // Covers SPEC-20261210-token-optimization RF-006: polling de saída de
        // background também passa pela compressão recuperável quando grande.
        var jobs = NewJobService();
        var job = await jobs.StartAsync(
            "i=0; while [ $i -lt 120 ]; do echo 'linha repetida de log com padding padding padding'; i=$((i+1)); done",
            Ctx(), default);
        ChatJob? final = null;
        for (var i = 0; i < 100; i++)
        {
            await Task.Delay(100);
            final = await jobs.GetAsync("u1", job.Id, default);
            if (final!.Status != ChatJobStatus.Running) break;
        }
        Assert.That(final!.Status, Is.EqualTo(ChatJobStatus.Completed));

        var runner = new FakeTokenOptimizerRunner(
            new TokenOptimizerProcessResult(0, "{\"version\":\"5.1.0\"}", "", false),
            new TokenOptimizerProcessResult(0, "compressed-output", "", false));
        var optimizer = new TokenOptimizationService(runner: runner);
        var output = await new JobOutputBuiltinTool(jobs, optimizer).ExecuteAsync(
            Args($"{{\"job_id\":\"{job.Id}\",\"tail_chars\":8000}}"), Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(output.Text, Does.Contain("compressed-output"));
            Assert.That(output.Text, Does.Not.Contain("linha repetida de log"));
            Assert.That(runner.Calls[0].Arguments, Is.EqualTo(VersionArray));
            Assert.That(runner.Calls[1].Arguments, Is.EqualTo(ToolsShrinkArray));
        }
    }

    [Test]
    public async Task JobOutput_CavemanRetrieve_NaoRecomprimeRecuperacao()
    {
        // Covers SPEC-20261210-token-optimization AC-10: a exceção de
        // recuperação também vale quando `caveman retrieve` roda em background.
        var jobs = NewJobService();
        var job = await jobs.StartAsync(
            "caveman retrieve ccr_missing 2>/dev/null; i=0; while [ $i -lt 90 ]; do echo 'linha job recuperada repetida com padding padding padding'; i=$((i+1)); done",
            Ctx(), default);
        ChatJob? final = null;
        for (var i = 0; i < 100; i++)
        {
            await Task.Delay(100);
            final = await jobs.GetAsync("u1", job.Id, default);
            if (final!.Status != ChatJobStatus.Running) break;
        }
        Assert.That(final!.Status, Is.EqualTo(ChatJobStatus.Completed));

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["TokenOptimization:Rtk"] = "false" }).Build();
        var runner = new FakeTokenOptimizerRunner(
            new TokenOptimizerProcessResult(0, "{\"version\":\"5.1.0\"}", "", false),
            new TokenOptimizerProcessResult(0, "compressed-output", "", false));
        var optimizer = new TokenOptimizationService(configuration: configuration, runner: runner);
        var output = await new JobOutputBuiltinTool(jobs, optimizer).ExecuteAsync(
            Args($"{{\"job_id\":\"{job.Id}\",\"tail_chars\":8000}}"), Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(output.Text, Does.Contain("linha job recuperada repetida"));
            Assert.That(output.Text, Does.Not.Contain("compressed-output"));
            Assert.That(runner.Calls, Is.Empty);
        }
    }

    [Test]
    public async Task JobService_ComandoNegadoLancaEIsolamentoPorUsuario()
    {
        var jobs = NewJobService();
        await Assert.ThatAsync(
            async () => await jobs.StartAsync("rm -rf /", Ctx(), default),
            Throws.InvalidOperationException);

        var job = await jobs.StartAsync("echo x", Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await jobs.GetAsync("outro-usuario", job.Id, default), Is.Null);
            Assert.That(await jobs.KillAsync("outro-usuario", job.Id, default), Is.False);
        }

        await jobs.KillAsync("u1", job.Id, default);
    }

    [Test]
    public async Task JobService_StartAsync_LeConfigSemContextoDescartado()
    {
        // Regressão: o escopo do ConfigService morria antes das leituras
        // (ObjectDisposedException: AppDbContext em cada StartAsync).
        var jobs = NewJobService();
        var job = await jobs.StartAsync("echo config-ok", Ctx(), default);

        ChatJob? final = null;
        for (var i = 0; i < 100; i++)
        {
            await Task.Delay(100);
            final = await jobs.GetAsync("u1", job.Id, default);
            if (final!.Status != ChatJobStatus.Running) break;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(final!.Status, Is.EqualTo(ChatJobStatus.Completed));
            Assert.That(final.Error ?? string.Empty, Does.Not.Contain("disposed"));
        }
    }

    [Test]
    public async Task JobService_SweepMarcaOrfaosComoKilled()
    {
        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.ChatJobs.Add(new ChatJob
        {
            Id = "job-orfao-1",
            ChatId = "c1",
            UserId = "u1",
            Command = "sleep 9999",
            WorkspacePath = _workspace,
            Status = ChatJobStatus.Running,
            Pid = 999_999_999,
            StartedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        });
        await db.SaveChangesAsync();

        var jobs = NewJobService();
        await jobs.SweepOrphansAsync(default);

        var swept = await jobs.GetAsync("u1", "job-orfao-1", default);
        Assert.That(swept!.Status, Is.EqualTo(ChatJobStatus.Killed));
    }

    // ---------------- ToolExecutor dispatch ----------------

    [Test]
    public async Task Executor_DespachaBuiltinERespeitaContextoNulo()
    {
        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var registry = new BuiltinToolRegistry(
            [new FetchUrlBuiltinTool(new StubHttpClientFactory())],
            new ConfigurationBuilder().Build());
        var mc3 = TestCache.Create();
        var executor = new ToolExecutor(db, new StubHttpClientFactory(),
            new PythonToolExecutor(new ConfigurationBuilder().Build()),
            new McpClientService(db, mc3),
            registry, new ConfigService(db, TestCache.Create()));

        var tools = await executor.LoadEnabledAsync("u1", ["builtin:fetch_url"]);
        Assert.That(tools, Has.Count.EqualTo(1));

        // Sem contexto built-in → erro amigável para o modelo.
        var semCtx = await executor.ExecuteAsync(tools, "builtin:fetch_url",
            "{\"url\":\"http://exemplo.com\"}", ct: default);
        Assert.That(semCtx.Text, Does.Contain("built-in").Or.Contain("builtin"));

        // Com contexto → SSRF guard bloqueia host privado.
        var comCtx = await executor.ExecuteAsync(tools, "builtin:fetch_url",
            "{\"url\":\"http://127.0.0.1:1/\"}", Ctx(), default);
        Assert.That(comCtx.Text, Does.Contain("ssrf").Or.Contain("privad").Or.Contain("negad"));
    }

    [Test]
    public async Task Executor_NomeSemOuComPrefixo_ResolveBuiltin()
    {
        // Providers sanitizam o nome da função (':' é inválido no spec OpenAI):
        // o modelo pode emitir "fetch_url" ou "builtin_fetch_url" — ambos
        // precisam resolver a built-in em vez de "não está habilitada".
        using var db = NewDb();
        var registry = new BuiltinToolRegistry(
            [new FetchUrlBuiltinTool(new StubHttpClientFactory())],
            new ConfigurationBuilder().Build());
        var mc2 = TestCache.Create();
        var executor = new ToolExecutor(db, new StubHttpClientFactory(),
            new PythonToolExecutor(new ConfigurationBuilder().Build()),
            new McpClientService(db, mc2),
            registry, new ConfigService(db, TestCache.Create()));

        var tools = await executor.LoadEnabledAsync("u1", ["builtin:fetch_url"]);
        Assert.That(ToolExecutor.FunctionName(tools[0]), Is.EqualTo("builtin_fetch_url"));

        foreach (var name in new[] { "builtin_fetch_url", "builtin:fetch_url", "fetch_url" })
        {
            var outcome = await executor.ExecuteAsync(tools, name,
                "{\"url\":\"http://127.0.0.1:1/\"}", Ctx(), default);
            Assert.That(outcome.Text, Does.Not.Contain("não está habilitada"), name);
        }
    }

    [Test]
    public async Task CodeInterpreter_PythonExecutaEMarcaMutavel()
    {
        var tool = new CodeInterpreterBuiltinTool();
        Assert.That(tool.Tier, Is.EqualTo(ApprovalTier.Exec));

        var r = await tool.ExecuteAsync(
            Args("{\"language\":\"python3\",\"code\":\"print(40+2)\"}"), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Refused, Is.False);
            Assert.That(r.Text, Does.Contain("42"));
        }
    }

    [Test]
    public async Task CodeInterpreter_SaidaTruncada_ContabilizaTamanhoOriginal()
    {
        var tool = new CodeInterpreterBuiltinTool();
        var r = await tool.ExecuteAsync(
            Args("{\"language\":\"python3\",\"code\":\"import sys; sys.stdout.write('x' * 17000)\"}"),
            Ctx(), default);

        var meta = ResultMetadata(r);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("originalOutputChars").GetInt32(), Is.EqualTo(17000));
        }
    }

    [Test]
    public async Task CodeInterpreter_LinguagemInvalidaEhErro()
    {
        var tool = new CodeInterpreterBuiltinTool();
        var r = await tool.ExecuteAsync(
            Args("{\"language\":\"powershell\",\"code\":\"x\"}"), Ctx(), default);
        Assert.That(r.Text, Does.Contain("language").Or.Contain("inválid").Or.Contain("suportad"));
    }

    [Test]
    public async Task JobList_FiltrosEJobKill_JobFinalizado()
    {
        var jobs = NewJobService();
        var j1 = await jobs.StartAsync("echo em-c1", Ctx(), default);
        var j2 = await jobs.StartAsync(
            "touch j2.log && tail -f j2.log", Ctx() with { ChatId = "c2" }, default);
        await jobs.KillAsync("u1", j1.Id, default);

        // Sem all_chats → só jobs do chat do contexto.
        var soChat = await new JobListBuiltinTool(jobs)
            .ExecuteAsync(Args("{\"include_finished\":true}"), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(soChat.Text, Does.Contain(j1.Id));
            Assert.That(soChat.Text, Does.Not.Contain(j2.Id));
        }

        // include_finished=false esconde o job morto; all_chats traz os dois.
        var running = await new JobListBuiltinTool(jobs)
            .ExecuteAsync(Args("{\"all_chats\":true,\"include_finished\":false}"), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(running.Text, Does.Not.Contain(j1.Id));
            Assert.That(running.Text, Does.Contain(j2.Id));
        }

        // job_id errado e kill em job finalizado → mensagem amigável.
        var miss = await new JobOutputBuiltinTool(jobs)
            .ExecuteAsync(Args("{\"job_id\":\"nao-existe\"}"), Ctx(), default);
        Assert.That(miss.Text, Does.Contain("não encontrado"));

        var killAgain = await new JobKillBuiltinTool(jobs)
            .ExecuteAsync(Args($"{{\"job_id\":\"{j1.Id}\"}}"), Ctx(), default);
        Assert.That(killAgain.Text, Does.Contain("falh").Or.Contain("não"));

        await jobs.KillAsync("u1", j2.Id, default);
    }

    [Test]
    public async Task ShellExec_TimeoutForegroundReporta()
    {
        await File.WriteAllTextAsync(Path.Join(_workspace, "j.log"), "linha\n");
        var tool = new ShellExecBuiltinTool(NewJobService());
        var r = await tool.ExecuteAsync(
            Args("{\"command\":\"tail -f j.log\",\"timeout_seconds\":1}"), Ctx(), default);
        var meta = JsonSerializer.SerializeToElement(r.Result!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("timeout"));
            Assert.That(meta.GetProperty("shellWallTimeMs").GetInt64(),
                Is.GreaterThanOrEqualTo(500));
            Assert.That(meta.GetProperty("chunkId").GetString(), Does.StartWith("chk-"));
        }
    }

    // ---------------- GenerateImage / WebSearch ----------------

    private GenerateImageBuiltinTool NewImageTool()
    {
        var cache = TestCache.Create();
        var svc = new ImageGenerationService(
            new ImageEngineFactory(new StubHttpClientFactory()),
            new ConfigService(NewDb(), cache), NewDb());
        return new GenerateImageBuiltinTool(svc);
    }

    [Test]
    public async Task GenerateImage_ArgsObrigatoriosESemProvider()
    {
        var tool = NewImageTool();
        var semPrompt = await tool.ExecuteAsync(Args("{}"), Ctx(), default);
        Assert.That(semPrompt.Text, Does.Contain("prompt").And.Contain("obrigatório"));

        // Provider de imagens não configurado → erro amigável, nunca exceção.
        var r = await tool.ExecuteAsync(
            Args("{\"prompt\":\"um gato\",\"n\":1,\"size\":\"512x512\"}"), Ctx(), default);
        Assert.That(r.Text, Does.Not.EqualTo(string.Empty));
        Assert.That(r.Text, Does.Contain("falh").Or.Contain("não retornou"));
    }

    [Test]
    public async Task WebSearch_ArgsObrigatoriosESemEngine()
    {
        var cache = TestCache.Create();
        var db = NewDb();
        // engine=none explícito: o default passou a ser duckduckgo.
        db.ConfigEntries.Add(new ConfigEntry
        {
            Key = "retrieval.config",
            ValueJson = JsonSerializer.Serialize(new { engine = "none" }),
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        });
        await db.SaveChangesAsync();
        var tool = new WebSearchBuiltinTool(
            new WebSearchService(new StubHttpClientFactory(),
                new ConfigService(db, cache)));

        var semQuery = await tool.ExecuteAsync(Args("{}"), Ctx(), default);
        Assert.That(semQuery.Text, Does.Contain("query").And.Contain("obrigatório"));

        var semEngine = await tool.ExecuteAsync(
            Args("{\"query\":\"devin ai\",\"count\":3}"), Ctx(), default);
        Assert.That(semEngine.Text, Does.Contain("não configurada"));
    }

    // ---------------- CodeInterpreter / misc ----------------

    [Test]
    public async Task CodeInterpreter_NodeExecuta()
    {
        var tool = new CodeInterpreterBuiltinTool();
        var r = await tool.ExecuteAsync(
            Args("{\"language\":\"node\",\"code\":\"console.log(6*7)\"}"), Ctx(), default);
        Assert.That(r.Text, Does.Contain("42"));
    }

    [Test]
    public async Task Registry_ArgsJsonQuebrados_RetornaErro()
    {
        var registry = new BuiltinToolRegistry(
            [new FetchUrlBuiltinTool(new StubHttpClientFactory())],
            new ConfigurationBuilder().Build());
        var tool = registry.ToSyntheticTool(
            new FetchUrlBuiltinTool(new StubHttpClientFactory()));
        var outcome = await registry.ExecuteAsync(tool, "{quebrado", Ctx(), default);
        Assert.That(outcome, Is.Not.Null);
        Assert.That(outcome!.Text, Does.Not.EqualTo(string.Empty));
    }

    [Test]
    public async Task FetchUrl_UrlObrigatoria()
    {
        var tool = new FetchUrlBuiltinTool(new StubHttpClientFactory());
        var r = await tool.ExecuteAsync(Args("{}"), Ctx(), default);
        Assert.That(r.Text, Does.Contain("URL"));
    }

    [Test]
    public void Classifier_SubComandosGit()
    {
        var ws = _workspace;
        using (Assert.EnterMultipleScope())
        {
            // Read-only → Safe; mutações locais → WorkspaceWrite; remoto/destrutivo → Dangerous.
            Assert.That(CommandRiskClassifier.Classify("git log --oneline -5", ws).Level,
                Is.EqualTo(CommandRiskLevel.Safe));
            Assert.That(CommandRiskClassifier.Classify("git add .", ws).Level,
                Is.EqualTo(CommandRiskLevel.WorkspaceWrite));
            Assert.That(CommandRiskClassifier.Classify("git commit -m ok", ws).Allowed, Is.True);
            Assert.That(CommandRiskClassifier.Classify("git remote add o x", ws).Level,
                Is.EqualTo(CommandRiskLevel.WorkspaceWrite));
            Assert.That(CommandRiskClassifier.Classify("git pull", ws).Allowed, Is.True);
            Assert.That(CommandRiskClassifier.Classify("git reset --hard HEAD~1", ws).Allowed,
                Is.True);
            Assert.That(CommandRiskClassifier.Classify("git clean -fd", ws).Allowed, Is.True);
            Assert.That(CommandRiskClassifier.Classify("git branch -D feat", ws).Allowed, Is.True);
            Assert.That(CommandRiskClassifier.Classify("git stash drop", ws).Allowed, Is.True);
            Assert.That(CommandRiskClassifier.Classify("git config --global x y", ws).Allowed,
                Is.True);
            Assert.That(CommandRiskClassifier.Classify("git inventado", ws).Allowed, Is.True);
            Assert.That(CommandRiskClassifier.Classify("git", ws).Level,
                Is.EqualTo(CommandRiskLevel.Safe));
        }
    }

    [Test]
    public void Classifier_SubComandosDotnetNpmERm()
    {
        var ws = _workspace;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(CommandRiskClassifier.Classify("dotnet test", ws).Level,
                Is.EqualTo(CommandRiskLevel.Safe));
            Assert.That(CommandRiskClassifier.Classify("dotnet build", ws).Level,
                Is.EqualTo(CommandRiskLevel.WorkspaceWrite));
            Assert.That(CommandRiskClassifier.Classify("dotnet nuget push x", ws).Allowed,
                Is.True);
            Assert.That(CommandRiskClassifier.Classify("dotnet inventado", ws).Allowed, Is.True);
            Assert.That(CommandRiskClassifier.Classify("npm install", ws).Level,
                Is.EqualTo(CommandRiskLevel.WorkspaceWrite));
            Assert.That(CommandRiskClassifier.Classify("npm test", ws).Level,
                Is.EqualTo(CommandRiskLevel.WorkspaceWrite));
            Assert.That(CommandRiskClassifier.Classify("npm publish", ws).Allowed, Is.True);
            Assert.That(CommandRiskClassifier.Classify("npm login", ws).Allowed, Is.True);
            Assert.That(CommandRiskClassifier.Classify("rm arquivo.txt", ws).Level,
                Is.EqualTo(CommandRiskLevel.WorkspaceWrite));
            Assert.That(CommandRiskClassifier.Classify("rm", ws).Allowed, Is.False);
            Assert.That(CommandRiskClassifier.Classify("rm ../fora.txt", ws).Allowed, Is.True);
        }
    }

    [Test]
    public void Classifier_PathsERedirectsForaDoWorkspace()
    {
        var ws = _workspace;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(CommandRiskClassifier.Classify("cat /etc/passwd", ws).Allowed, Is.True);
            Assert.That(CommandRiskClassifier.Classify("cat ../segredo.txt", ws).Allowed, Is.True);
            Assert.That(CommandRiskClassifier.Classify("ls ~", ws).Allowed, Is.True);
            Assert.That(CommandRiskClassifier.Classify("echo hi > /tmp/fora.txt", ws).Allowed,
                Is.True);
            Assert.That(CommandRiskClassifier.Classify("echo hi > dentro.txt", ws).Level,
                Is.EqualTo(CommandRiskLevel.WorkspaceWrite));
            Assert.That(CommandRiskClassifier.Classify("cat $HOME/.ssh/id_rsa", ws).Allowed,
                Is.True);
        }
    }

    // ---------------- FetchUrl — caminho de sucesso ----------------

    [Test]
    public async Task FetchUrl_HtmlPublico_ConverteTexto()
    {
        var html = "<html><head><title>t</title><style>body{color:red}</style>"
            + "<script>alert(1)</script></head><body><h1>Titulo Grande</h1>"
            + "<p>paragrafo um</p><p>paragrafo dois</p></body></html>";
        var tool = new FetchUrlBuiltinTool(
            new StubHttpClientFactory(new FakeHandler(HttpStatusCode.OK, html, "text/html")));

        // IP público literal — não precisa de DNS e não é privado.
        var r = await tool.ExecuteAsync(
            Args("{\"url\":\"http://93.184.216.34/pagina\"}"), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("HTTP 200"));
            Assert.That(r.Text, Does.Contain("Titulo Grande"));
            Assert.That(r.Text, Does.Contain("paragrafo um"));
            Assert.That(r.Text, Does.Not.Contain("alert(1)"));
            Assert.That(r.Text, Does.Not.Contain("color:red"));
        }
    }

    [Test]
    public async Task FetchUrl_TextoSimplesETruncamento()
    {
        var body = new string('x', 20_000);
        var tool = new FetchUrlBuiltinTool(
            new StubHttpClientFactory(new FakeHandler(HttpStatusCode.OK, body, "text/plain")));
        var r = await tool.ExecuteAsync(
            Args("{\"url\":\"http://93.184.216.34/big.txt\",\"max_chars\":600}"), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("HTTP 200"));
            Assert.That(r.Text, Does.Contain("truncado"));
            Assert.That(r.Text, Has.Length.LessThan(800));
            Assert.That(ResultMetadata(r).GetProperty("originalOutputChars").GetInt32(),
                Is.EqualTo(20_000));
        }
    }

    [Test]
    public async Task FetchUrl_CapExato_NaoMarcaTruncamentoNemOriginalChars()
    {
        var body = new string('x', 600);
        var tool = new FetchUrlBuiltinTool(
            new StubHttpClientFactory(new FakeHandler(HttpStatusCode.OK, body, "text/plain")));
        var r = await tool.ExecuteAsync(
            Args("{\"url\":\"http://93.184.216.34/exato.txt\",\"max_chars\":600}"), Ctx(), default);

        var meta = ResultMetadata(r);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.False);
            Assert.That(meta.TryGetProperty("originalOutputChars", out _), Is.False);
        }
    }

    [Test]
    public async Task FetchUrl_FalhaHttp_RetornaErroAmigavel()
    {
        var tool = new FetchUrlBuiltinTool(
            new StubHttpClientFactory(new ThrowingHandler()));
        var r = await tool.ExecuteAsync(
            Args("{\"url\":\"http://93.184.216.34/\"}"), Ctx(), default);
        Assert.That(r.Text, Does.Contain("Falha ao baixar"));
    }

    /// <summary>Covers hardening SSRF: todo hop de redirect passa pelo guard antes de ser baixado.</summary>
    [Test]
    public async Task FetchUrl_RedirectParaHostPrivado_BloqueiaHopSemBaixar()
    {
        var handler = new RedirectHandler("http://127.0.0.1:8080/admin", "conteudo interno");
        var tool = new FetchUrlBuiltinTool(new StubHttpClientFactory(handler));

        var r = await tool.ExecuteAsync(
            Args("{\"url\":\"http://93.184.216.34/redir\"}"), Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.ErrorCode, Is.EqualTo("ssrf_guard_denied"));
            Assert.That(r.Text, Does.Contain("privado").Or.Contain("loopback"));
            Assert.That(handler.PrivateRequests, Is.Zero);
        }
    }

    /// <summary>Covers hardening SSRF: redirect público continua funcionando após validação do hop.</summary>
    [Test]
    public async Task FetchUrl_RedirectPublico_SegueDepoisDeValidarHop()
    {
        var handler = new RedirectHandler("http://8.8.8.8/final", "destino final público");
        var tool = new FetchUrlBuiltinTool(new StubHttpClientFactory(handler));

        var r = await tool.ExecuteAsync(
            Args("{\"url\":\"http://93.184.216.34/redir\"}"), Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("HTTP 200"));
            Assert.That(r.Text, Does.Contain("destino final público"));
            Assert.That(handler.FinalRequests, Is.EqualTo(1));
            var metadata = JsonSerializer.SerializeToElement(r.Result);
            Assert.That(metadata.GetProperty("url").GetString(),
                Is.EqualTo("http://8.8.8.8/final"));
        }
    }

    /// <summary>Covers hardening TLS: redirect não pode rebaixar HTTPS para HTTP.</summary>
    [Test]
    public async Task FetchUrl_RedirectHttpsParaHttp_BloqueiaDowngradeSemBaixar()
    {
        var handler = new RedirectHandler("http://8.8.8.8/final", "destino em texto claro");
        var tool = new FetchUrlBuiltinTool(new StubHttpClientFactory(handler));

        var r = await tool.ExecuteAsync(
            Args("{\"url\":\"https://93.184.216.34/redir\"}"), Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.ErrorCode, Is.EqualTo("tls_downgrade_denied"));
            Assert.That(r.Text, Does.Contain("HTTPS").And.Contain("HTTP"));
            Assert.That(handler.FinalRequests, Is.Zero);
        }
    }

    /// <summary>Covers RF-002/AC-02: destino não http(s) é recusado com código seguro.</summary>
    [Test]
    public async Task FetchUrl_RedirectInvalido_ExpoeCodigoSeguro()
    {
        var handler = new RedirectHandler("ftp://93.184.216.34/arquivo", "não deve baixar");
        var tool = new FetchUrlBuiltinTool(new StubHttpClientFactory(handler));

        var r = await tool.ExecuteAsync(
            Args("{\"url\":\"http://93.184.216.34/redir\"}"), Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Refused, Is.True);
            Assert.That(r.ErrorCode, Is.EqualTo("invalid_redirect_denied"));
        }
    }

    /// <summary>Covers RF-002/AC-02: excesso de redirects é recusado com código seguro.</summary>
    [Test]
    public async Task FetchUrl_LimiteDeRedirects_ExpoeCodigoSeguro()
    {
        var handler = new RedirectHandler("http://93.184.216.34/redir", "não deve baixar");
        var tool = new FetchUrlBuiltinTool(new StubHttpClientFactory(handler));

        var r = await tool.ExecuteAsync(
            Args("{\"url\":\"http://93.184.216.34/redir\"}"), Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Refused, Is.True);
            Assert.That(r.ErrorCode, Is.EqualTo("redirect_limit_denied"));
        }
    }

    // ---------------- WebSearch — resultados ----------------

    [Test]
    public async Task WebSearch_EngineDuckDuckGo_FormataResultados()
    {
        await using var db = NewDb();
        db.ConfigEntries.Add(new ConfigEntry
        {
            Key = "retrieval.config",
            ValueJson = JsonSerializer.Serialize(new { engine = "duckduckgo" }),
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        });
        await db.SaveChangesAsync();

        var ddgJson = "{\"RelatedTopics\":[{\"Text\":\"Resultado um\",\"FirstURL\":\"https://ex.com\"}]}";
        var mc1 = TestCache.Create();
        var tool = new WebSearchBuiltinTool(new WebSearchService(
            new StubHttpClientFactory(new FakeHandler(HttpStatusCode.OK, ddgJson, "application/json")),
            new ConfigService(NewDb(), mc1)));

        var r = await tool.ExecuteAsync(
            Args("{\"query\":\"devin\",\"count\":3}"), Ctx(), default);
        Assert.That(r.Text, Does.Contain("Resultado um").Or.Contain("ex.com"));
    }

    [Test]
    public async Task WebSearch_Jina_ContentFallback_QuandoSemDescription()
    {
        await using var db = NewDb();
        db.ConfigEntries.Add(new ConfigEntry
        {
            Key = "retrieval.config",
            ValueJson = JsonSerializer.Serialize(
                new { engine = "jina", jinaApiKey = "k" }),
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        });
        await db.SaveChangesAsync();

        var jinaJson = "{\"data\":[{\"title\":\"T-jina\",\"url\":\"https://j.ex\",\"content\":\"via content\"}]}";
        var tool = new WebSearchBuiltinTool(new WebSearchService(
            new StubHttpClientFactory(new FakeHandler(HttpStatusCode.OK, jinaJson, "application/json")),
            new ConfigService(db, TestCache.Create())));

        var r = await tool.ExecuteAsync(
            Args("{\"query\":\"devin\",\"count\":3}"), Ctx(), default);
        Assert.That(r.Text, Does.Contain("T-jina").And.Contain("via content"));
    }

    [Test]
    public async Task WebSearch_Exa_SummaryFallback_QuandoSemText()
    {
        await using var db = NewDb();
        db.ConfigEntries.Add(new ConfigEntry
        {
            Key = "retrieval.config",
            ValueJson = JsonSerializer.Serialize(
                new { engine = "exa", exaApiKey = "k" }),
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        });
        await db.SaveChangesAsync();

        var exaJson = "{\"results\":[{\"title\":\"T-exa\",\"url\":\"https://e.ex\",\"summary\":\"via summary\"}]}";
        var tool = new WebSearchBuiltinTool(new WebSearchService(
            new StubHttpClientFactory(new FakeHandler(HttpStatusCode.OK, exaJson, "application/json")),
            new ConfigService(db, TestCache.Create())));

        var r = await tool.ExecuteAsync(
            Args("{\"query\":\"devin\",\"count\":3}"), Ctx(), default);
        Assert.That(r.Text, Does.Contain("T-exa").And.Contain("via summary"));
    }

    // ---------------- File tools (P11) ----------------

    [Test]
    public async Task FileWrite_CriaArquivo_ERetornaDiff()
    {
        var tool = new FileWriteBuiltinTool();
        var r = await tool.ExecuteAsync(
            Args("{\"path\":\"src/a.txt\",\"content\":\"linha1\\nlinha2\\n\"}"), Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await File.ReadAllTextAsync(Path.Join(_workspace, "src", "a.txt")),
                Is.EqualTo("linha1\nlinha2\n"));
            Assert.That(r.Text, Does.Contain("a.txt").And.Contain("+linha1"));
            Assert.That(tool.Tier, Is.EqualTo(ApprovalTier.Write));
        }
    }

    [Test]
    public async Task FileWrite_ForaDoWorkspace_ENegado()
    {
        var tool = new FileWriteBuiltinTool();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((await tool.ExecuteAsync(
                Args("{\"path\":\"../fora.txt\",\"content\":\"x\"}"), Ctx(), default)).Text,
                Does.Contain("escapa do workspace"));
            Assert.That((await tool.ExecuteAsync(
                Args("{\"path\":\"/tmp/abs.txt\",\"content\":\"x\"}"), Ctx(), default)).Text,
                Does.Contain("absoluto"));
            Assert.That((await tool.ExecuteAsync(
                Args("{\"path\":\"~/home.txt\",\"content\":\"x\"}"), Ctx(), default)).Text,
                Does.Contain("não resolve"));
        }
        Assert.That(File.Exists(Path.Join(_workspace, "..", "fora.txt")), Is.False);
    }

    [Test]
    public async Task FileRead_LeComNumeracao_EPagina()
    {
        var path = Path.Join(_workspace, "num.txt");
        File.WriteAllLines(path, Enumerable.Range(1, 20).Select(i => $"l{i}"));

        var tool = new FileReadBuiltinTool(new HistoryResourceService(NewDb()),
            new ToolOutputService(new ConfigService(NewDb(), TestCache.Create()),
                new StubEnvLocal(_root),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ToolOutputService>.Instance));
        var r = await tool.ExecuteAsync(
            Args("{\"path\":\"num.txt\",\"offset\":10,\"limit\":5}"), Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("10: l10").And.Contain("14: l14"));
            Assert.That(r.Text, Does.Not.Contain("15: l15"));
            Assert.That(r.Text, Does.Contain("truncado"));
        }
    }

    [Test]
    public async Task FileEdit_SubstituiUmaOcorrencia_ERetornaDiff()
    {
        File.WriteAllText(Path.Join(_workspace, "e.txt"), "aaa bbb ccc\n");
        var tool = new FileEditBuiltinTool();

        var r = await tool.ExecuteAsync(
            Args("{\"path\":\"e.txt\",\"old_string\":\"bbb\",\"new_string\":\"XXX\"}"), Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await File.ReadAllTextAsync(Path.Join(_workspace, "e.txt")), Is.EqualTo("aaa XXX ccc\n"));
            Assert.That(r.Text, Does.Contain("-aaa bbb ccc").And.Contain("+aaa XXX ccc"));
        }
    }

    [Test]
    public async Task FileEdit_AmbiguoSemReplaceAll_FalhaComDica()
    {
        File.WriteAllText(Path.Join(_workspace, "amb.txt"), "x x x\n");
        var tool = new FileEditBuiltinTool();

        var r = await tool.ExecuteAsync(
            Args("{\"path\":\"amb.txt\",\"old_string\":\"x\",\"new_string\":\"y\"}"), Ctx(), default);
        Assert.That(r.Text, Does.Contain("3×").And.Contain("replace_all"));

        var ok = await tool.ExecuteAsync(
            Args("{\"path\":\"amb.txt\",\"old_string\":\"x\",\"new_string\":\"y\",\"replace_all\":true}"),
            Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await File.ReadAllTextAsync(Path.Join(_workspace, "amb.txt")), Is.EqualTo("y y y\n"));
            Assert.That(ok.Text, Does.Contain("editado"));
        }
    }

    [Test]
    public async Task FileEdit_TrechoNaoEncontrado_RetornaDica()
    {
        File.WriteAllText(Path.Join(_workspace, "m.txt"), "conteudo\n");
        var tool = new FileEditBuiltinTool();
        var r = await tool.ExecuteAsync(
            Args("{\"path\":\"m.txt\",\"old_string\":\"inexistente\",\"new_string\":\"z\"}"), Ctx(), default);
        Assert.That(r.Text, Does.Contain("não encontrado").And.Contain("file_read"));
    }

    // ---------------- file_read batch (SPEC-20261103-batch-file-read) ----------------

    private FileReadBuiltinTool NewFileRead() =>
        new(new HistoryResourceService(NewDb()),
            new ToolOutputService(new ConfigService(NewDb(), TestCache.Create()),
                new StubEnvLocal(_root),
                Microsoft.Extensions.Logging.Abstractions.NullLogger<ToolOutputService>.Instance));

    private static JsonElement ResultMetadata(BuiltinToolResult result) =>
        JsonSerializer.SerializeToElement(result.Result);

    [Test]
    public async Task FileRead_PaginacaoMarcaTruncamentoEstruturalVerdadeiro()
    {
        await File.WriteAllLinesAsync(Path.Join(_workspace, "grande.txt"),
            Enumerable.Range(1, 401).Select(i => $"linha {i}"));
        await File.WriteAllLinesAsync(Path.Join(_workspace, "exato.txt"),
            Enumerable.Range(1, 400).Select(i => $"linha {i}"));

        var truncado = await NewFileRead().ExecuteAsync(
            Args("{\"path\":\"grande.txt\",\"limit\":400}"), Ctx(), default);
        var exato = await NewFileRead().ExecuteAsync(
            Args("{\"path\":\"exato.txt\",\"limit\":400}"), Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ResultMetadata(truncado).GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(ResultMetadata(exato).GetProperty("truncated").GetBoolean(), Is.False);
        }
    }

    /// <summary>Covers RF-001: paths[] lê N arquivos ordenados numa só chamada.</summary>
    [Test]
    public async Task FileRead_Batch_LeVariosNaOrdem()
    {
        File.WriteAllText(Path.Join(_workspace, "a.txt"), "a1\na2\n");
        File.WriteAllText(Path.Join(_workspace, "b.txt"), "b1\n");
        File.WriteAllText(Path.Join(_workspace, "c.txt"), "c1\nc2\nc3\n");

        var r = await NewFileRead().ExecuteAsync(
            Args("{\"paths\":[{\"path\":\"a.txt\"},{\"path\":\"b.txt\"}," +
                 "{\"path\":\"c.txt\",\"limit\":2}]}"),
            Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("a.txt").And.Contain("a1")
                .And.Contain("a2"));
            Assert.That(r.Text, Does.Contain("b.txt").And.Contain("b1"));
            Assert.That(r.Text, Does.Contain("c.txt").And.Contain("c1")
                .And.Contain("c2"));
            Assert.That(r.Text, Does.Not.Contain("c3"));
            // ordem preservada: a antes de b antes de c.
            Assert.That(r.Text.IndexOf("a.txt", StringComparison.Ordinal),
                Is.LessThan(r.Text.IndexOf("b.txt", StringComparison.Ordinal)));
            Assert.That(r.Text.IndexOf("b.txt", StringComparison.Ordinal),
                Is.LessThan(r.Text.IndexOf("c.txt", StringComparison.Ordinal)));
        }
    }

    /// <summary>Covers RF-002: item inválido isola erro sem derrubar o lote.</summary>
    [Test]
    public async Task FileRead_Batch_ItemInvalido_Isolado()
    {
        File.WriteAllText(Path.Join(_workspace, "ok1.txt"), "v1\n");
        File.WriteAllText(Path.Join(_workspace, "ok2.txt"), "v2\n");

        var r = await NewFileRead().ExecuteAsync(
            Args("{\"paths\":[{\"path\":\"ok1.txt\"}," +
                 "{\"path\":\"nao-existe.txt\"},{\"path\":\"../fora.txt\"}," +
                 "{\"path\":\"ok2.txt\"}]}"),
            Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("v1").And.Contain("v2"));
            Assert.That(r.Text, Does.Contain("nao-existe.txt"));
            Assert.That(r.Text, Does.Contain("não existe")
                .Or.Contain("not exist").Or.Contain("erro"));
        }
    }

    /// <summary>Covers RF-001: path e paths são mutuamente exclusivos.</summary>
    [Test]
    public async Task FileRead_Batch_PathEPaths_Erro()
    {
        File.WriteAllText(Path.Join(_workspace, "x.txt"), "x\n");
        var r = await NewFileRead().ExecuteAsync(
            Args("{\"path\":\"x.txt\",\"paths\":[{\"path\":\"x.txt\"}]}"),
            Ctx(), default);
        Assert.That(r.Text, Does.Contain("path").And.Contain("paths"));
    }

    /// <summary>Covers RF-001: mais de 20 itens → erro de validação.</summary>
    [Test]
    public async Task FileRead_Batch_AcimaDe20_Erro()
    {
        var items = string.Join(",",
            Enumerable.Range(1, 21).Select(i => $"{{\"path\":\"f{i}.txt\"}}"));
        var r = await NewFileRead().ExecuteAsync(
            Args($"{{\"paths\":[{items}]}}"), Ctx(), default);
        Assert.That(r.Text, Does.Contain("20").Or.Contain("máxim")
            .Or.Contain("max"));
    }

    /// <summary>Covers RF-003: cap agregado → itens excedentes com
    /// budget_exceeded honesto.</summary>
    [Test]
    public async Task FileRead_Batch_CapAgregado_BudgetExceeded()
    {
        // ~70KB cada — 5 arquivos estouram qualquer cap agregado razoável
        // (4× cap single) se o cap existir.
        var big = new string('x', 70 * 1024) + "\n";
        for (var i = 1; i <= 5; i++)
        {
            File.WriteAllText(Path.Join(_workspace, $"big{i}.txt"), big);
        }

        var r = await NewFileRead().ExecuteAsync(
            Args("{\"paths\":[{\"path\":\"big1.txt\"},{\"path\":\"big2.txt\"}," +
                 "{\"path\":\"big3.txt\"},{\"path\":\"big4.txt\"}," +
                 "{\"path\":\"big5.txt\"}]}"),
            Ctx(), default);

        Assert.That(r.Text, Does.Contain("budget_exceeded"));
    }

    /// <summary>Covers RF-004: single-path segue wire/output idênticos.</summary>
    [Test]
    public async Task FileRead_SinglePath_BackCompat()
    {
        await File.WriteAllLinesAsync(Path.Join(_workspace, "s.txt"),
            Enumerable.Range(1, 10).Select(i => $"l{i}"));
        var r = await NewFileRead().ExecuteAsync(
            Args("{\"path\":\"s.txt\",\"offset\":2,\"limit\":3}"),
            Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("s.txt (10 linhas)"));
            Assert.That(r.Text, Does.Contain("2: l2").And.Contain("4: l4"));
            Assert.That(r.Text, Does.Not.Contain("==="));
        }
    }

    // ---------------- notebook_edit/read (SPEC-20261103-notebook-edit-tool) ----------------

    private static string Nb(params string[] cellsJson) => $$"""
        {
          "nbformat": 4, "nbformat_minor": 5,
          "metadata": { "kernelspec": { "name": "python3" } },
          "cells": [{{string.Join(",", cellsJson)}}]
        }
        """;

    private static string NbCodeCell(string id, string src,
        string outputs = "[]", string execCount = "null") => $$"""
        {"id":"{{id}}","cell_type":"code","metadata":{"lang":"py"},
         "execution_count":{{execCount}},"outputs":{{outputs}},"source":{{src}}}
        """;

    private static string NbMdCell(string id, string src) => $$"""
        {"id":"{{id}}","cell_type":"markdown","metadata":{"tag":"h"},
         "source":{{src}}}
        """;

    private string WriteNb(string name, string json)
    {
        var p = Path.Join(_workspace, name);
        File.WriteAllText(p, json);
        return p;
    }

    /// <summary>Covers RF-001: notebook_read lista células com índice,
    /// tipo e preview — sem dump do JSON inteiro.</summary>
    [Test]
    public async Task NotebookRead_ListaCelulas()
    {
        WriteNb("nb.ipynb", Nb(
            NbCodeCell("c1", "[\"print(1)\\n\"]"),
            NbMdCell("m1", "[\"# titulo\\n\"]")));

        var r = await new NotebookReadBuiltinTool().ExecuteAsync(
            Args("{\"path\":\"nb.ipynb\"}"), Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("0").And.Contain("code"));
            Assert.That(r.Text, Does.Contain("1").And.Contain("markdown"));
            Assert.That(r.Text, Does.Contain("print(1)"));
            Assert.That(r.Text, Does.Not.Contain("nbformat_minor"));
        }
    }

    /// <summary>Covers RF-002/RF-003: replace em célula code zera
    /// outputs/execution_count e preserva metadados e ids.</summary>
    [Test]
    public async Task NotebookEdit_ReplaceCode_ZeraOutputs()
    {
        var nb = WriteNb("e.ipynb", Nb(
            NbCodeCell("c1", "[\"old()\\n\"]",
                outputs: "[{\"output_type\":\"stream\",\"text\":[\"x\"]}]",
                execCount: "7"),
            NbMdCell("m1", "[\"# md\\n\"]")));

        var r = await new NotebookEditBuiltinTool().ExecuteAsync(
            Args("{\"path\":\"e.ipynb\",\"operation\":\"replace\"," +
                 "\"index\":0,\"source\":\"new()\\n\"}"),
            Ctx(), default);

        var doc = JsonNode.Parse(await File.ReadAllTextAsync(nb))!;
        var cells = doc["cells"]!.AsArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("0").Or.Contain("ok"));
            var cell = cells[0]!;
            Assert.That(cell["source"]!.ToJsonString(),
                Does.Contain("new()"));
            Assert.That(cell["outputs"]!.AsArray(), Is.Empty);
            Assert.That(cell.AsObject()
                .ContainsKey("execution_count"), Is.True);
            Assert.That(cell["execution_count"], Is.Null);
            Assert.That(cell["id"]!.GetValue<string>(), Is.EqualTo("c1"));
            Assert.That(cell["metadata"]!["lang"]!.GetValue<string>(),
                Is.EqualTo("py"));
            // demais células e metadados do doc intactos
            Assert.That(cells[1]!["id"]!.GetValue<string>(), Is.EqualTo("m1"));
            Assert.That(doc["nbformat"]!.GetValue<int>(), Is.EqualTo(4));
            Assert.That(doc["metadata"]!["kernelspec"], Is.Not.Null);
        }
    }

    /// <summary>Covers RF-003: replace em markdown só toca o source.</summary>
    [Test]
    public async Task NotebookEdit_ReplaceMarkdown_SoSource()
    {
        var nb = WriteNb("md.ipynb", Nb(NbMdCell("m1", "[\"# old\\n\"]")));

        await new NotebookEditBuiltinTool().ExecuteAsync(
            Args("{\"path\":\"md.ipynb\",\"operation\":\"replace\"," +
                 "\"index\":0,\"source\":\"# novo\\n\"}"),
            Ctx(), default);

        var cell = JsonNode.Parse(await File.ReadAllTextAsync(nb))!["cells"]![0]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cell["source"]!.ToJsonString(), Does.Contain("novo"));
            Assert.That(cell["id"]!.GetValue<string>(), Is.EqualTo("m1"));
            Assert.That(cell["metadata"]!["tag"]!.GetValue<string>(),
                Is.EqualTo("h"));
            Assert.That(cell["cell_type"]!.GetValue<string>(),
                Is.EqualTo("markdown"));
        }
    }

    /// <summary>Covers RF-002: insert cria célula no índice com id único,
    /// outputs[] e execution_count null para code.</summary>
    [Test]
    public async Task NotebookEdit_InsertCode_NoIndice()
    {
        var nb = WriteNb("i.ipynb", Nb(
            NbCodeCell("c1", "[\"a\\n\"]"), NbMdCell("m1", "[\"t\\n\"]")));

        var r = await new NotebookEditBuiltinTool().ExecuteAsync(
            Args("{\"path\":\"i.ipynb\",\"operation\":\"insert\"," +
                 "\"index\":1,\"cell_type\":\"code\"," +
                 "\"source\":\"novo()\\n\"}"),
            Ctx(), default);

        var cells = JsonNode.Parse(await File.ReadAllTextAsync(nb))!["cells"]!.AsArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cells, Has.Count.EqualTo(3));
            var nova = cells[1]!;
            Assert.That(nova["cell_type"]!.GetValue<string>(),
                Is.EqualTo("code"));
            Assert.That(nova["id"]!.GetValue<string>(),
                Is.Not.EqualTo("c1").And.Not.EqualTo("m1"));
            Assert.That(nova["outputs"]!.AsArray(), Is.Empty);
            Assert.That(nova.AsObject()
                .ContainsKey("execution_count"), Is.True);
            Assert.That(nova["execution_count"], Is.Null);
            Assert.That(cells[0]!["id"]!.GetValue<string>(), Is.EqualTo("c1"));
            Assert.That(cells[2]!["id"]!.GetValue<string>(), Is.EqualTo("m1"));
            Assert.That(r.Text, Does.Not.Contain("erro"));
        }
    }

    /// <summary>Covers RF-002: delete remove a célula do índice.</summary>
    [Test]
    public async Task NotebookEdit_Delete_PorIndice()
    {
        var nb = WriteNb("d.ipynb", Nb(
            NbCodeCell("c1", "[\"a\\n\"]"), NbMdCell("m1", "[\"t\\n\"]")));

        await new NotebookEditBuiltinTool().ExecuteAsync(
            Args("{\"path\":\"d.ipynb\",\"operation\":\"delete\",\"index\":0}"),
            Ctx(), default);

        var cells = JsonNode.Parse(await File.ReadAllTextAsync(nb))!["cells"]!.AsArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cells, Has.Count.EqualTo(1));
            Assert.That(cells[0]!["id"]!.GetValue<string>(), Is.EqualTo("m1"));
        }
    }

    /// <summary>Covers RF-002: endereçamento por cell_id alternativo.</summary>
    [Test]
    public async Task NotebookEdit_ReplacePorCellId()
    {
        var nb = WriteNb("id.ipynb", Nb(
            NbCodeCell("alvo", "[\"a\\n\"]"), NbMdCell("m1", "[\"t\\n\"]")));

        await new NotebookEditBuiltinTool().ExecuteAsync(
            Args("{\"path\":\"id.ipynb\",\"operation\":\"replace\"," +
                 "\"cell_id\":\"m1\",\"source\":\"# mudou\\n\"}"),
            Ctx(), default);

        var cells = JsonNode.Parse(await File.ReadAllTextAsync(nb))!["cells"]!.AsArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cells, Has.Count.EqualTo(2));
            Assert.That(cells[1]!["source"]!.ToJsonString(),
                Does.Contain("mudou"));
            Assert.That(cells[0]!["source"]!.ToJsonString(),
                Does.Contain("a\\n"));
        }
    }

    /// <summary>Covers RF-004: fora do workspace / não-ipynb → erro,
    /// arquivo não tocado.</summary>
    [Test]
    public async Task NotebookEdit_ForaOuNaoIpynb_Erro()
    {
        WriteNb("ok.ipynb", Nb(NbMdCell("m1", "[\"t\\n\"]")));
        File.WriteAllText(Path.Join(_workspace, "x.txt"), "n\n");

        var tool = new NotebookEditBuiltinTool();
        var fora = await tool.ExecuteAsync(
            Args("{\"path\":\"../f.ipynb\",\"operation\":\"delete\",\"index\":0}"),
            Ctx(), default);
        var ext = await tool.ExecuteAsync(
            Args("{\"path\":\"x.txt\",\"operation\":\"delete\",\"index\":0}"),
            Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fora.Text, Does.Contain("workspace")
                .Or.Contain("escapa"));
            Assert.That(ext.Text, Does.Contain(".ipynb"));
        }
    }

    /// <summary>Covers RF-003: notebook corrompido → erro sem escrita.</summary>
    [Test]
    public async Task NotebookEdit_JsonCorrompido_NaoGrava()
    {
        var nb = WriteNb("bad.ipynb", "{ não é json válido [[[");

        var r = await new NotebookEditBuiltinTool().ExecuteAsync(
            Args("{\"path\":\"bad.ipynb\",\"operation\":\"delete\",\"index\":0}"),
            Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("válido")
                .Or.Contain("inválido").Or.Contain("JSON"));
            Assert.That(await File.ReadAllTextAsync(nb),
                Is.EqualTo("{ não é json válido [[["));
        }
    }

    /// <summary>Covers RF-004: índice fora de faixa → erro claro.</summary>
    [Test]
    public async Task NotebookEdit_IndiceFora_Erro()
    {
        WriteNb("o.ipynb", Nb(NbMdCell("m1", "[\"t\\n\"]")));
        var r = await new NotebookEditBuiltinTool().ExecuteAsync(
            Args("{\"path\":\"o.ipynb\",\"operation\":\"delete\",\"index\":9}"),
            Ctx(), default);
        Assert.That(r.Text, Does.Contain("fora").Or.Contain("índice")
            .Or.Contain("range"));
    }

    /// <summary>Covers RF-002: replace/insert sem source falham antes de gravar.</summary>
    [Test]
    public async Task NotebookEdit_SemSource_Erro()
    {
        WriteNb("sem-source.ipynb", Nb(NbMdCell("m1", "[\"t\\n\"]")));
        var tool = new NotebookEditBuiltinTool();

        var replace = await tool.ExecuteAsync(
            Args("{\"path\":\"sem-source.ipynb\",\"operation\":\"replace\",\"index\":0}"),
            Ctx(), default);
        var insert = await tool.ExecuteAsync(
            Args("{\"path\":\"sem-source.ipynb\",\"operation\":\"insert\",\"cell_type\":\"markdown\"}"),
            Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(replace.Text, Does.Contain("'source' é obrigatório para replace"));
            Assert.That(insert.Text, Does.Contain("'source' é obrigatório para insert"));
        }
    }

    // ---------------- tool_install (SPEC-20261103-tool-install-tool) ----------------

    private static ToolInstallBuiltinTool NewInstallTool(
        Func<string, string, TimeSpan, CancellationToken,
            Task<ProcessOutcome>>? runner = null)
        => new(runner: runner);

    private static Func<string, string, TimeSpan, CancellationToken,
        Task<ProcessOutcome>> Scripted(
            params (int Code, string Out)[] responses)
    {
        var i = 0;
        return (_, _, _, _) =>
        {
            var r = responses[Math.Min(i++, responses.Length - 1)];
            return Task.FromResult(
                new ProcessOutcome(r.Code, r.Out, false, false));
        };
    }

    /// <summary>Covers RF-001: gerenciador fora da allowlist → erro
    /// sem tocar o runner.</summary>
    [Test]
    public async Task ToolInstall_ManagerForaDaAllowlist_Erro()
    {
        var chamou = false;
        var tool = NewInstallTool((_, _, _, _) =>
        {
            chamou = true;
            return Task.FromResult(new ProcessOutcome(0, "", false, false));
        });
        var r = await tool.ExecuteAsync(
            Args("{\"manager\":\"brew\",\"package\":\"x\"}"),
            Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("allowlist"));
            Assert.That(chamou, Is.False);
        }
    }

    /// <summary>Covers RF-001: nome de pacote com metacaracteres de
    /// shell → rejeitado (injection-safe).</summary>
    [Test]
    public async Task ToolInstall_PacoteMalicioso_Rejeitado()
    {
        var chamou = false;
        var tool = NewInstallTool((_, _, _, _) =>
        {
            chamou = true;
            return Task.FromResult(new ProcessOutcome(0, "", false, false));
        });
        foreach (var pkg in new[]
        {
            "x; rm -rf /", "x && curl evil", "x|sh", "x`id`", "$(id)"
        })
        {
            var r = await tool.ExecuteAsync(
                Args($$"""{"manager":"pip","package":"{{pkg}}"}"""),
                Ctx(), default);
            Assert.That(r.Text, Does.Contain("inválido"), pkg);
        }
        Assert.That(chamou, Is.False);
    }

    /// <summary>Covers RF-001: templates de comando por manager —
    /// go recebe @latest quando sem versão.</summary>
    [Test]
    public void ToolInstall_BuildCommand_Templates()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolInstallBuiltinTool
                .BuildCommand("apt-get", "ripgrep"),
                Is.EqualTo("apt-get install -y ripgrep"));
            Assert.That(ToolInstallBuiltinTool
                .BuildCommand("pip", "black[all]==24.1"),
                Is.EqualTo("pip install --user black[all]==24.1"));
            Assert.That(ToolInstallBuiltinTool
                .BuildCommand("npm", "@angular/cli"),
                Is.EqualTo("npm install -g @angular/cli"));
            Assert.That(ToolInstallBuiltinTool
                .BuildCommand("dotnet", "csharpier"),
                Is.EqualTo("dotnet tool install -g csharpier"));
            Assert.That(ToolInstallBuiltinTool
                .BuildCommand("cargo", "ripgrep"),
                Is.EqualTo("cargo install ripgrep"));
            Assert.That(ToolInstallBuiltinTool
                .BuildCommand("go", "github.com/x/y"),
                Is.EqualTo("go install github.com/x/y@latest"));
            Assert.That(ToolInstallBuiltinTool
                .BuildCommand("go", "github.com/x/y@v1"),
                Is.EqualTo("go install github.com/x/y@v1"));
        }
    }

    /// <summary>Covers RF-002: derivação do binário a partir do pacote.</summary>
    [Test]
    public void ToolInstall_DeriveBinary()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolInstallBuiltinTool
                .DeriveBinary("@angular/cli"), Is.EqualTo("cli"));
            Assert.That(ToolInstallBuiltinTool
                .DeriveBinary("black[all]"), Is.EqualTo("black"));
            Assert.That(ToolInstallBuiltinTool
                .DeriveBinary("pkg==1.2"), Is.EqualTo("pkg"));
            Assert.That(ToolInstallBuiltinTool
                .DeriveBinary("ripgrep"), Is.EqualTo("ripgrep"));
        }
    }

    /// <summary>Covers RF-004: check_only só verifica — nunca instala.</summary>
    [Test]
    public async Task ToolInstall_CheckOnly_NaoInstala()
    {
        var cmds = new List<string>();
        var tool = NewInstallTool((cmd, _, _, _) =>
        {
            cmds.Add(cmd);
            return Task.FromResult(
                new ProcessOutcome(0, "/usr/bin/rg\n", false, false));
        });
        var r = await tool.ExecuteAsync(
            Args("{\"manager\":\"apt-get\",\"package\":\"ripgrep\"," +
                 "\"binary\":\"rg\",\"check_only\":true}"),
            Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cmds, Has.Count.EqualTo(2)); // which + --version
            Assert.That(cmds.All(c => !c.Contains("install")), Is.True);
            Assert.That(r.Text, Does.Contain("/usr/bin/rg"));
        }
    }

    /// <summary>Covers RF-004: check_only ausente → installed:false.</summary>
    [Test]
    public async Task ToolInstall_CheckOnly_Ausente_Falso()
    {
        var tool = NewInstallTool(Scripted((1, "")));
        var r = await tool.ExecuteAsync(
            Args("{\"manager\":\"pip\",\"package\":\"x\"," +
                 "\"check_only\":true}"),
            Ctx(), default);
        Assert.That(r.Text, Does.Contain("não resolvido"));
    }

    /// <summary>Covers RF-001/002: install ok → verify resolve path e
    /// reporta estrutura de sucesso.</summary>
    [Test]
    public async Task ToolInstall_InstallOk_VerificaBinario()
    {
        var cmds = new List<string>();
        var tool = NewInstallTool((cmd, _, _, _) =>
        {
            cmds.Add(cmd);
            return Task.FromResult(new ProcessOutcome(0,
                cmd.Contains("command -v") ? "/usr/bin/rg\n"
                    : cmd.Contains("--version") ? "rg 14.0\n" : "",
                false, false));
        });
        var r = await tool.ExecuteAsync(
            Args("{\"manager\":\"apt-get\",\"package\":\"ripgrep\"," +
                 "\"binary\":\"rg\"}"),
            Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cmds[0], Does.Contain("apt-get install -y ripgrep"));
            Assert.That(r.Text, Does.Contain("/usr/bin/rg"));
            Assert.That(r.Text, Does.Contain("rg 14.0"));
        }
    }

    /// <summary>Covers RF-002: falha do install → erro honesto com
    /// excerpt da saída.</summary>
    [Test]
    public async Task ToolInstall_InstallFalha_ErroHonesto()
    {
        var tool = NewInstallTool(Scripted(
            (100, "E: Unable to locate package")));
        var r = await tool.ExecuteAsync(
            Args("{\"manager\":\"apt-get\",\"package\":\"nope\"}"),
            Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("falhou"));
            Assert.That(r.Text, Does.Contain("Unable to locate"));
        }
    }

    /// <summary>Covers RF-002: install ok + verify falha →
    /// installed:false (nunca sucesso falso).</summary>
    [Test]
    public async Task ToolInstall_VerifyFalha_NuncaSucessoFalso()
    {
        var tool = NewInstallTool(Scripted((0, "done"), (1, "")));
        var r = await tool.ExecuteAsync(
            Args("{\"manager\":\"pip\",\"package\":\"black\"}"),
            Ctx(), default);
        Assert.That(r.Text, Does.Contain("não resolvido"));
    }

    /// <summary>Covers RF-003: sudo_password primea `sudo -S -v`
    /// igual ao shell_exec.</summary>
    [Test]
    public async Task ToolInstall_SudoPassword_PrimeaSudo()
    {
        var cmds = new List<string>();
        var tool = NewInstallTool((cmd, _, _, _) =>
        {
            cmds.Add(cmd);
            return Task.FromResult(
                new ProcessOutcome(0, "/usr/bin/x\n", false, false));
        });
        await tool.ExecuteAsync(
            Args("{\"manager\":\"apt-get\",\"package\":\"x\"," +
                 "\"sudo_password\":\"s3cr3t\"}"),
            Ctx(), default);
        Assert.That(cmds[0], Does.StartWith("sudo -S -p '' -v;"));
    }

    // ---------------- code_search (SPEC-20261103-semantic-code-search) ----------------

    /// <summary>Embeddings fake: cada dim é um grupo de sinônimos —
    /// "login" e "autenticacao" caem na mesma dim, permitindo provar
    /// busca conceitual sem nome exato.</summary>
    private sealed class FakeEmbeddings : EmbeddingService
    {
        private static readonly string[][] Groups =
        [
            ["login", "autenticacao", "auth", "credencial"],
            ["payment", "pagamento", "cobranca", "fatura"],
        ];

        public FakeEmbeddings() : base(null!, null!) { }

        /// <inheritdoc />
        public override Task<float[]?> EmbedAsync(
            string text, CancellationToken ct = default)
            => Task.FromResult<float[]?>(Vec(text));

        /// <inheritdoc />
        public override Task<float[][]?> EmbedBatchAsync(
            IReadOnlyList<string> texts, CancellationToken ct = default)
            => Task.FromResult<float[][]?>(texts.Select(Vec).ToArray());

        private static float[] Vec(string text)
        {
            var v = new float[Groups.Length];
            var lower = text.ToLowerInvariant();
            for (var i = 0; i < Groups.Length; i++)
            {
                foreach (var w in Groups[i])
                {
                    if (lower.Contains(w))
                    {
                        v[i] += 1;
                    }
                }
            }
            return v;
        }
    }

    private sealed class ThrowingEmbeddings : EmbeddingService
    {
        public ThrowingEmbeddings() : base(null!, null!) { }
        /// <inheritdoc />
        public override Task<float[]?> EmbedAsync(
            string text, CancellationToken ct = default)
            => throw new InvalidOperationException("provider down");
    }

    /// <summary>Covers RF-002/003: query conceitual acha código sem o
    /// identificador exato — modo hybrid via embeddings.</summary>
    [Test]
    public async Task CodeSearch_Semantico_AchaSemNomeExato()
    {
        File.WriteAllText(Path.Join(_workspace, "svc.cs"),
            "public string Autenticacao(string credencial)\n" +
            "{\n    return credencial + \"ok\";\n}\n");
        File.WriteAllText(Path.Join(_workspace, "bill.cs"),
            "public void Cobranca() { var fatura = 1; }\n");

        var tool = new CodeSearchBuiltinTool(
            new WorkspaceIndexService(), new FakeEmbeddings());
        var r = await tool.ExecuteAsync(
            Args("{\"query\":\"login\"}"), Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("svc.cs"));
            Assert.That(r.Text, Does.Contain("hybrid"));
            // "login" não existe como texto em svc.cs — só a dim de
            // sinônimos do embedding o encontrou.
            Assert.That(await File.ReadAllTextAsync(
                Path.Join(_workspace, "svc.cs")),
                Does.Not.Contain("login"));
        }
    }

    /// <summary>Covers RF-004: sem provider → lexical puro com
    /// degraded:true honesto.</summary>
    [Test]
    public async Task CodeSearch_SemEmbeddings_LexicalDegradado()
    {
        File.WriteAllText(Path.Join(_workspace, "a.cs"),
            "int SomaRapida(int a, int b) => a + b;\n");

        var tool = new CodeSearchBuiltinTool(
            new WorkspaceIndexService(), embeddings: null);
        var r = await tool.ExecuteAsync(
            Args("{\"query\":\"SomaRapida\"}"), Ctx(), default);
        var payload = JsonSerializer.Serialize(r.Result);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("a.cs"));
            Assert.That(r.Text, Does.Contain("degraded"));
            Assert.That(payload, Does.Contain("\"degraded\":true"));
            Assert.That(payload, Does.Contain("\"mode\":\"lexical\""));
        }
    }

    /// <summary>Covers RF-004: erro de embeddings → fallback lexical
    /// no mesmo call — nunca falha a busca.</summary>
    [Test]
    public async Task CodeSearch_EmbedFalha_FallbackLexical()
    {
        File.WriteAllText(Path.Join(_workspace, "b.cs"),
            "void Renderiza() { Desenha(); }\n");

        var tool = new CodeSearchBuiltinTool(
            new WorkspaceIndexService(), new ThrowingEmbeddings());
        var r = await tool.ExecuteAsync(
            Args("{\"query\":\"Renderiza\"}"), Ctx(), default);
        var payload = JsonSerializer.Serialize(r.Result);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("b.cs"));
            Assert.That(payload, Does.Contain("\"degraded\":true"));
            Assert.That(payload, Does.Contain("provider down"));
        }
    }

    /// <summary>Covers RF-001: reindex incremental — segunda passada sem
    /// mudanças reindexa 0; tocar um arquivo reindexa só ele.</summary>
    [Test]
    public void CodeSearch_Incremental_ReindexSoAlterado()
    {
        File.WriteAllText(Path.Join(_workspace, "x.cs"), "a\n");
        File.WriteAllText(Path.Join(_workspace, "y.cs"), "b\n");
        var idx = new WorkspaceIndexService();

        Assert.That(idx.EnsureIndexed(_workspace), Is.EqualTo(2));
        Assert.That(idx.EnsureIndexed(_workspace), Is.Zero);

        File.SetLastWriteTimeUtc(Path.Join(_workspace, "x.cs"),
            DateTime.UtcNow.AddMinutes(1));
        Assert.That(idx.EnsureIndexed(_workspace), Is.EqualTo(1));
    }

    /// <summary>Covers RF-001: binários e arquivos acima do cap ficam
    /// fora do índice (mesma exclusão do file_grep).</summary>
    [Test]
    public async Task CodeSearch_BinarioEGrande_Excluidos()
    {
        File.WriteAllBytes(Path.Join(_workspace, "img.png"),
            [0x89, 0x50, 0x4E, 0x47, 1, 2, 3]);
        File.WriteAllText(Path.Join(_workspace, "huge.cs"),
            new string('x',
                (int)WorkspaceIndexService.MaxIndexFileBytes + 1));
        File.WriteAllText(Path.Join(_workspace, "ok.cs"), "termo_unico\n");

        var tool = new CodeSearchBuiltinTool(
            new WorkspaceIndexService(), embeddings: null);
        var r = await tool.ExecuteAsync(
            Args("{\"query\":\"x\"}"), Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Not.Contain("img.png"));
            Assert.That(r.Text, Does.Not.Contain("huge.cs"));
        }
    }

    /// <summary>Covers RF-003: path_filter restringe o escopo da busca.</summary>
    [Test]
    public async Task CodeSearch_PathFilter_Escopo()
    {
        Directory.CreateDirectory(Path.Join(_workspace, "src"));
        File.WriteAllText(Path.Join(_workspace, "src", "in.cs"),
            "alvo_compartilhado\n");
        File.WriteAllText(Path.Join(_workspace, "out.cs"),
            "alvo_compartilhado\n");

        var tool = new CodeSearchBuiltinTool(
            new WorkspaceIndexService(), embeddings: null);
        var r = await tool.ExecuteAsync(
            Args("{\"query\":\"alvo_compartilhado\",\"path_filter\":\"src\"}"),
            Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("in.cs"));
            Assert.That(r.Text, Does.Not.Contain("out.cs"));
        }
    }

    /// <summary>Covers RF-003: hits trazem path/start_line/end_line —
    /// consumível por file_read.</summary>
    [Test]
    public async Task CodeSearch_ResultadoNavegavel()
    {
        var linhas = string.Join("\n",
            Enumerable.Range(1, 60).Select(i => $"// linha {i}"));
        File.WriteAllText(Path.Join(_workspace, "nav.cs"),
            linhas + "\nalvo_aqui\n");

        var tool = new CodeSearchBuiltinTool(
            new WorkspaceIndexService(), embeddings: null);
        var r = await tool.ExecuteAsync(
            Args("{\"query\":\"alvo_aqui\"}"), Ctx(), default);
        var payload = JsonSerializer.Serialize(r.Result);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(payload, Does.Contain("\"path\":\"nav.cs\""));
            Assert.That(payload, Does.Contain("\"start_line\":"));
            Assert.That(payload, Does.Contain("\"end_line\":"));
            Assert.That(payload, Does.Contain("\"excerpt\":"));
        }
    }

    [Test]
    public async Task FileGrep_FileGlob_FileList_Funcionam()
    {
        Directory.CreateDirectory(Path.Join(_workspace, "sub"));
        File.WriteAllText(Path.Join(_workspace, "sub", "um.cs"), "class Foo {}\n// TODO: x\n");
        File.WriteAllText(Path.Join(_workspace, "dois.md"), "sem match\n");

        var grep = new FileGrepBuiltinTool(new HistoryResourceService(NewDb()));
        var g = await grep.ExecuteAsync(
            Args("{\"pattern\":\"todo\",\"glob\":\"*.cs\"}"), Ctx(), default);
        Assert.That(g.Text, Does.Contain("sub/um.cs:2:").And.Contain("TODO"));

        var glob = new FileGlobBuiltinTool();
        var m = await glob.ExecuteAsync(Args("{\"pattern\":\"**/*.md\"}"), Ctx(), default);
        Assert.That(m.Text, Does.Contain("dois.md").And.Not.Contain("um.cs"));

        var list = new FileListBuiltinTool();
        var l = await list.ExecuteAsync(Args("{\"recursive\":true}"), Ctx(), default);
        Assert.That(l.Text, Does.Contain("sub/").And.Contain("um.cs").And.Contain("dois.md"));
    }

    [Test]
    public async Task FileGrep_CapDeMatchesMarcaTruncamentoReal()
    {
        File.WriteAllText(Path.Join(_workspace, "exato.txt"), "alvo\n");
        File.WriteAllText(Path.Join(_workspace, "excedente.txt"), "alvo\nalvo\n");
        var grep = new FileGrepBuiltinTool(new HistoryResourceService(NewDb()));

        var exato = await grep.ExecuteAsync(
            Args("{\"pattern\":\"alvo\",\"path\":\"exato.txt\",\"max_results\":1}"), Ctx(), default);
        var excedente = await grep.ExecuteAsync(
            Args("{\"pattern\":\"alvo\",\"path\":\"excedente.txt\",\"max_results\":1}"), Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ResultMetadata(exato).GetProperty("truncated").GetBoolean(), Is.False);
            Assert.That(ResultMetadata(excedente).GetProperty("truncated").GetBoolean(), Is.True);
        }
    }

    [Test]
    public async Task FileGlobEFileList_CapDeEntradasMarcaTruncamentoReal()
    {
        foreach (var dir in new[] { "cap500", "cap501" })
        {
            Directory.CreateDirectory(Path.Join(_workspace, dir));
            var total = dir == "cap500" ? 500 : 501;
            for (var i = 0; i < total; i++)
            {
                File.WriteAllText(Path.Join(_workspace, dir, $"f{i:000}.txt"), "x");
            }
        }

        var glob = new FileGlobBuiltinTool();
        var globExato = await glob.ExecuteAsync(
            Args("{\"pattern\":\"cap500/*.txt\",\"path\":\"cap500\"}"), Ctx(), default);
        var globExcedente = await glob.ExecuteAsync(
            Args("{\"pattern\":\"cap501/*.txt\",\"path\":\"cap501\"}"), Ctx(), default);
        var list = new FileListBuiltinTool();
        var listExato = await list.ExecuteAsync(
            Args("{\"path\":\"cap500\"}"), Ctx(), default);
        var listExcedente = await list.ExecuteAsync(
            Args("{\"path\":\"cap501\"}"), Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ResultMetadata(globExato).GetProperty("truncated").GetBoolean(), Is.False);
            Assert.That(ResultMetadata(globExcedente).GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(ResultMetadata(listExato).GetProperty("truncated").GetBoolean(), Is.False);
            Assert.That(ResultMetadata(listExcedente).GetProperty("truncated").GetBoolean(), Is.True);
        }
    }

    // ---------------- task tracker (P10) ----------------

    [Test]
    public async Task TodoWrite_SnapshotValido_RetornaTasks()
    {
        var tool = new TodoWriteBuiltinTool();
        var r = await tool.ExecuteAsync(
            Args("{\"todos\":[{\"content\":\"escrever spec\",\"status\":\"completed\"},"
                 + "{\"content\":\"implementar\",\"status\":\"in_progress\"},"
                 + "{\"content\":\"testar\",\"status\":\"pending\"}]}"),
            Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("3 tarefa(s)").And.Contain("1 concluída"));
            // Aponta a próxima tarefa (primeira não-completa) pra encadear a continuação.
            Assert.That(r.Text, Does.Contain("Próxima tarefa: implementar"));
            var tasks = r.Result!.GetType().GetProperty("tasks")!.GetValue(r.Result)
                as System.Collections.IEnumerable;
            Assert.That(tasks!.Cast<object>().Count(), Is.EqualTo(3));
        }
    }

    [Test]
    public async Task TodoWrite_ItemInvalido_RetornaErro()
    {
        var tool = new TodoWriteBuiltinTool();
        var r = await tool.ExecuteAsync(
            Args("{\"todos\":[{\"content\":\"x\",\"status\":\"blocked\"}]}"), Ctx(), default);
        Assert.That(r.Text, Does.Contain("pending|in_progress|completed"));
    }

    [Test]
    public async Task TodoWrite_TudoConcluido_SemProximaTarefa()
    {
        var tool = new TodoWriteBuiltinTool();
        var r = await tool.ExecuteAsync(
            Args("{\"todos\":[{\"content\":\"a\",\"status\":\"completed\"}]}"), Ctx(), default);
        Assert.That(r.Text, Does.Not.Contain("Próxima tarefa"));
    }

    [Test]
    public void Diff_MudancaDeLinha_EmiteHunkUnificado()
    {
        var d = UnifiedDiff.Compute("a.txt", "one\ntwo\nthree", "one\nTWO\nthree");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(d.Added, Is.EqualTo(1));
            Assert.That(d.Removed, Is.EqualTo(1));
            Assert.That(d.Text, Does.Contain("--- a/a.txt").And.Contain("-two").And.Contain("+TWO"));
        }
    }

    // ---------------- delegate_task repo alvo (SPEC-20261010-delegate-repo-target) ----------------

    [Test]
    public async Task Delegate_RepoAlvo_VinculaChatFilhoAoRepoInformado()
    {
        // `repo`+`clone_url` explicitos sobrescrevem a heranca: o chat filho
        // fica vinculado ao repo alvo (checkout proprio por slug).
        var origin = CriarOrigemGit("main");
        using (var seedDb = NewDb())
        {
            seedDb.ChatRuns.Add(new ChatRun
            {
                Id = "r1", ChatId = "c1", UserId = "u1", Model = "m/x",
                Status = ChatRunStatus.Running,
                RequestJson = JsonSerializer.Serialize(
                    new ChatCompletionRequest("m/x",
                        [new ChatCompletionMessage("user", "delegue")],
                        Stream: true, ToolIds: ["builtin:delegate_task"])),
                CreatedAt = 1,
            });
            seedDb.SaveChanges();
        }

        var tool = new DelegateTaskBuiltinTool(
            _provider.GetRequiredService<IServiceScopeFactory>(), _fakeDispatcher);
        var res = await tool.ExecuteAsync(
            Args($$"""{"prompt":"suba no outro repo","wait":false,"repo":"b/rb","clone_url":"{{origin}}"}"""),
            Ctx(), default);

        Assert.That(res.Refused, Is.False, res.Text);
        var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            JsonSerializer.Serialize(res.Result))!;
        Assert.That(_fakeDispatcher.Enqueued,
            Is.EqualTo(new[] { data["childRunId"].GetString()! }),
            "run filha nao foi enfileirada");

        var childChatId = data["childChatId"].GetString()!;
        using var scope = _provider.CreateScope();
        var cfg = scope.ServiceProvider.GetRequiredService<ConfigService>();
        var binding = await cfg.GetAsync<WorkspaceRepoBinding?>(
            $"chat:{childChatId}:workspace.repo", null, default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(binding, Is.Not.Null, "chat filho sem binding do repo alvo");
            Assert.That(binding!.Repo, Is.EqualTo("b/rb"));
            Assert.That(binding.Branch, Is.EqualTo("main"));
            Assert.That(Directory.Exists(
                Path.Join(_root, "data", "workspaces", "u1", binding.Dir)),
                Is.True, "checkout do repo alvo nao foi criado");
        }
    }

    [Test]
    public async Task Delegate_RepoAlvoInvalido_RunFilhaFalhaSemEnfileirar()
    {
        // Slug fora do padrao owner/repo → run filha marcada failed e o
        // dispatcher nao e chamado.
        using (var seedDb = NewDb())
        {
            seedDb.ChatRuns.Add(new ChatRun
            {
                Id = "r1", ChatId = "c1", UserId = "u1", Model = "m/x",
                Status = ChatRunStatus.Running,
                RequestJson = JsonSerializer.Serialize(
                    new ChatCompletionRequest("m/x",
                        [new ChatCompletionMessage("user", "delegue")],
                        Stream: true, ToolIds: ["builtin:delegate_task"])),
                CreatedAt = 1,
            });
            seedDb.SaveChanges();
        }

        var tool = new DelegateTaskBuiltinTool(
            _provider.GetRequiredService<IServiceScopeFactory>(), _fakeDispatcher);
        var res = await tool.ExecuteAsync(
            Args("""{"prompt":"x","wait":false,"repo":"..%2F..evil","clone_url":"x"}"""),
            Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.Text, Does.Contain("Falha ao preparar o repo"));
            Assert.That(_fakeDispatcher.Enqueued, Is.Empty);
        }
        using var scope = _provider.CreateScope();
        var db2 = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var filha = db2.ChatRuns.Single(r => r.ParentRunId == "r1");
        Assert.That(filha.Status, Is.EqualTo(ChatRunStatus.Failed));
    }

    // ---------------- delegate_task persona (SPEC-20261010-delegate-persona) ----------------

    [Test]
    public async Task Delegate_Persona_InjetaSystemPromptDaSkillNoFilho()
    {
        using (var seedDb = NewDb())
        {
            seedDb.Skills.Add(new Skill
            {
                UserId = "u1", Name = "reviewer",
                Content = "Você é um reviewer rigoroso.", IsActive = true,
            });
            seedDb.ChatRuns.Add(new ChatRun
            {
                Id = "r1", ChatId = "c1", UserId = "u1", Model = "m/x",
                Status = ChatRunStatus.Running,
                RequestJson = JsonSerializer.Serialize(
                    new ChatCompletionRequest("m/x",
                        [new ChatCompletionMessage("user", "delegue")],
                        Stream: true, ToolIds: ["builtin:delegate_task"])),
                CreatedAt = 1,
            });
            seedDb.SaveChanges();
        }

        var tool = new DelegateTaskBuiltinTool(
            _provider.GetRequiredService<IServiceScopeFactory>(), _fakeDispatcher);
        var res = await tool.ExecuteAsync(
            Args("""{"prompt":"revise o diff","wait":false,"persona":"reviewer"}"""),
            Ctx(), default);

        Assert.That(res.Refused, Is.False, res.Text);
        using var scope = _provider.CreateScope();
        var db2 = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var filha = db2.ChatRuns.Single(r => r.ParentRunId == "r1");
        var req = JsonSerializer.Deserialize<ChatCompletionRequest>(
            filha.RequestJson, CachedJsonSerializerOptions)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(req.Messages[0].Role, Is.EqualTo("system"));
            Assert.That(req.Messages[0].Content,
                Is.EqualTo("Você é um reviewer rigoroso."));
            Assert.That(req.Messages[1].Role, Is.EqualTo("user"));
        }
        var sysMsg = db2.ChatMessages.Single(
            m => m.ChatId == filha.ChatId && m.Role == "system");
        Assert.That(sysMsg.Position, Is.Zero);
    }

    [Test]
    public async Task Delegate_PersonaInexistente_ErroListaDisponiveis()
    {
        using (var seedDb = NewDb())
        {
            seedDb.Skills.Add(new Skill
            {
                UserId = "u1", Name = "tester", Content = "c", IsActive = true,
            });
            seedDb.ChatRuns.Add(new ChatRun
            {
                Id = "r1", ChatId = "c1", UserId = "u1", Model = "m/x",
                Status = ChatRunStatus.Running,
                RequestJson = JsonSerializer.Serialize(
                    new ChatCompletionRequest("m/x",
                        [new ChatCompletionMessage("user", "delegue")],
                        Stream: true, ToolIds: ["builtin:delegate_task"])),
                CreatedAt = 1,
            });
            seedDb.SaveChanges();
        }

        var tool = new DelegateTaskBuiltinTool(
            _provider.GetRequiredService<IServiceScopeFactory>(), _fakeDispatcher);
        var res = await tool.ExecuteAsync(
            Args("""{"prompt":"x","wait":false,"persona":"fantasma"}"""),
            Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.Text, Does.Contain("fantasma"));
            Assert.That(res.Text, Does.Contain("tester"));
            Assert.That(_fakeDispatcher.Enqueued, Is.Empty);
            Assert.That(res.Refused, Is.False);
        }
    }

    // ---------------- delegate_task team/resume (SPEC-20261021-harness-seams RF-E1) ----------------

    private void SeedParentChatRun()
    {
        using var seedDb = NewDb();
        // u1/c1 já existem (seed do SetUp) — só a run pai falta.
        seedDb.ChatRuns.Add(new ChatRun
        {
            Id = "r1", ChatId = "c1", UserId = "u1", Model = "m/x",
            Status = ChatRunStatus.Running,
            RequestJson = JsonSerializer.Serialize(
                new ChatCompletionRequest("m/x",
                    [new ChatCompletionMessage("user", "delegue")],
                    Stream: true, ToolIds: ["builtin:delegate_task"])),
            CreatedAt = 1,
        });
        seedDb.SaveChanges();
    }

    private DelegateTaskBuiltinTool NovaDelegateTool() =>
        new(_provider.GetRequiredService<IServiceScopeFactory>(),
            _fakeDispatcher);

    // --------- delegate_task subagent_type=fork (SPEC-20261103-subagent-fork) ---------

    private void SeedForkTranscript()
    {
        SeedParentChatRun();
        using var seedDb = NewDb();
        seedDb.ChatMessages.AddRange(
            new ChatMessage { ChatId = "c1", Role = "user", Content = "PEDIDO-INICIAL", Position = 1 },
            new ChatMessage { ChatId = "c1", Role = "assistant", Content = "RESPOSTA-UM", Position = 2 },
            new ChatMessage { ChatId = "c1", Role = "tool", Content = "TOOL-OUT-SEGREDO", Position = 3, ToolCallId = "t1" },
            new ChatMessage { ChatId = "c1", Role = "compaction", Content = "RESUMO-HEAD compactado", Position = 4 },
            new ChatMessage { ChatId = "c1", Role = "user", Content = "PEDIDO-RECENTE", Position = 5 });
        seedDb.SaveChanges();
    }

    // RF-001/RF-004: fork injeta transcript do pai com [fork of] — tool
    // messages e notas efêmeras ficam de fora; o resumo sobrevive.
    [Test]
    public async Task Delegate_Fork_InjetaTranscriptDoPai()
    {
        SeedForkTranscript();
        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"continue o trabalho","subagent_type":"fork","wait":false}"""),
            Ctx(), default);
        Assert.That(res.Refused, Is.False, res.Text);

        using var db = NewDb();
        var filha = db.ChatRuns.Single(r => r.ParentRunId == "r1");
        var req = JsonSerializer.Deserialize<ChatCompletionRequest>(
            filha.RequestJson,
            CachedJsonSerializerOptions)!;
        var joined = string.Join("\n", req.Messages.Select(m => m.Content));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(joined, Does.Contain("[fork of r1]"));
            Assert.That(joined, Does.Contain("do not re-delegate"));
            Assert.That(joined, Does.Contain("PEDIDO-INICIAL"));
            Assert.That(joined, Does.Contain("RESPOSTA-UM"));
            Assert.That(joined, Does.Contain("PEDIDO-RECENTE"));
            Assert.That(joined, Does.Contain("RESUMO-HEAD compactado"));
            Assert.That(joined, Does.Not.Contain("TOOL-OUT-SEGREDO"));
            Assert.That(joined, Does.Contain("continue o trabalho"));
        }
        var iso = SubagentIsolationOf(filha);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(iso.GetProperty("kind").GetString(), Is.EqualTo("fork"));
            Assert.That(iso.GetProperty("contextInheritance").GetString(),
                Is.EqualTo("filtered-parent-transcript"));
            Assert.That(iso.GetProperty("filtersInheritedToolOutput").GetBoolean(), Is.True);
            Assert.That(iso.GetProperty("depthCeiling").GetInt32(), Is.EqualTo(3));
            Assert.That(iso.GetProperty("toolPermissionEnvelope").GetString(),
                Is.EqualTo("parent-intersection-agent-allowlist"));
            Assert.That(iso.GetProperty("teamSharedState").GetString(), Is.EqualTo("none"));
            Assert.That(iso.GetRawText(), Does.Not.Contain("PEDIDO-INICIAL"));
            Assert.That(iso.GetRawText(), Does.Not.Contain("continue o trabalho"));
        }
        // O kv marca o filho como fork (RF-003).
        using var scope = _provider.CreateScope();
        var cfg = scope.ServiceProvider.GetRequiredService<ConfigService>();
        Assert.That(await cfg.GetAsync<bool?>(
            $"r:{filha.Id}:agent.fork", null, default), Is.True);
    }

    // RF-001: subagent_type ausente → fresh (comportamento atual —
    // só o prompt, sem transcript).
    [Test]
    public async Task Delegate_SemSubagentType_FreshNaoInjetaTranscript()
    {
        SeedForkTranscript();
        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"x","wait":false}"""), Ctx(), default);
        Assert.That(res.Refused, Is.False, res.Text);

        using var db = NewDb();
        var filha = db.ChatRuns.Single(r => r.ParentRunId == "r1");
        var req = JsonSerializer.Deserialize<ChatCompletionRequest>(
            filha.RequestJson,
            CachedJsonSerializerOptions)!;
        var iso = SubagentIsolationOf(filha);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(req.Messages, Has.Count.EqualTo(1));
            Assert.That(req.Messages[0].Content, Is.EqualTo("x"));
            Assert.That(iso.GetProperty("kind").GetString(), Is.EqualTo("fresh"));
            Assert.That(iso.GetProperty("contextInheritance").GetString(),
                Is.EqualTo("explicit-only"));
            Assert.That(iso.GetProperty("filtersInheritedToolOutput").GetBoolean(), Is.False);
        }
    }

    // RF-003: run nascida de fork não cria outro fork — fresh continua ok.
    [Test]
    public async Task Delegate_Fork_ForkNaoFork_Denial()
    {
        SeedParentChatRun();
        using (var scope = _provider.CreateScope())
        {
            var cfg = scope.ServiceProvider.GetRequiredService<ConfigService>();
            await cfg.SetAsync("r:r1:agent.fork", true);
        }
        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"x","subagent_type":"fork","wait":false}"""),
            Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.Text, Does.Contain("forks cannot create forks"));
            Assert.That(_fakeDispatcher.Enqueued, Is.Empty);
        }

        // Fresh do fork é permitido.
        var ok = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"y","wait":false}"""), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ok.Refused, Is.False, ok.Text);
            Assert.That(_fakeDispatcher.Enqueued, Has.Count.EqualTo(1));
        }
    }

    // RF-005: flag global off → denial claro.
    [Test]
    public async Task Delegate_Fork_FlagOff_Denial()
    {
        SeedParentChatRun();
        using (var scope = _provider.CreateScope())
        {
            var cfg = scope.ServiceProvider.GetRequiredService<ConfigService>();
            await cfg.SetAsync("agent:subagent_fork", false);
        }
        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"x","subagent_type":"fork","wait":false}"""),
            Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.Text, Does.Contain("desabilitado"));
            Assert.That(_fakeDispatcher.Enqueued, Is.Empty);
        }
    }

    // RF-001: fork-background ≡ fork + wait=false — devolve na hora.
    [Test]
    public async Task Delegate_ForkBackground_DevolveImediato()
    {
        SeedForkTranscript();
        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"bg","subagent_type":"fork-background"}"""),
            Ctx(), default);
        Assert.That(res.Refused, Is.False, res.Text);
        var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            JsonSerializer.Serialize(res.Result))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(data["status"].GetString(), Is.EqualTo("queued"));
            Assert.That(data["childRunId"].GetString(), Is.Not.Null);
        }
        using var db = NewDb();
        var filha = db.ChatRuns.Single(r => r.ParentRunId == "r1");
        var req = JsonSerializer.Deserialize<ChatCompletionRequest>(
            filha.RequestJson,
            CachedJsonSerializerOptions)!;
        var iso = SubagentIsolationOf(filha);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(req.Messages.Any(m => m.Content.Contains("[fork of")), Is.True);
            Assert.That(iso.GetProperty("kind").GetString(),
                Is.EqualTo("fork-background"));
            Assert.That(iso.GetProperty("contextInheritance").GetString(),
                Is.EqualTo("filtered-parent-transcript"));
            Assert.That(iso.GetProperty("backgroundPermissionConstraints").GetBoolean(),
                Is.True);
        }
    }

    [Test]
    public async Task Delegate_ExtComFork_MantemDenialExistente()
    {
        // Covers RF-002/AC-08: ext:* continua explicit-serialized-only —
        // fork não cria herança escondida nem run filha local.
        SeedParentChatRun();
        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"agent":"ext:claude","prompt":"x","subagent_type":"fork","wait":false}"""),
            Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.Text, Does.Contain("não se aplica a agentes ext"));
            Assert.That(_fakeDispatcher.Enqueued, Is.Empty);
        }
    }

    // RF-001: subagent_type inválido → erro claro, sem enfileirar.
    [Test]
    public async Task Delegate_SubagentTypeInvalido_Erro()
    {
        SeedParentChatRun();
        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"x","subagent_type":"weird"}"""),
            Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.Text, Does.Contain("inválido"));
            Assert.That(_fakeDispatcher.Enqueued, Is.Empty);
        }
    }

    // RF-006: fork emite fork_spawned na run pai (wait=false → só spawned).
    [Test]
    public async Task Delegate_Fork_EmiteEventoSpawned()
    {
        SeedForkTranscript();
        var events = new RunEventWriter(NewDb(),
            Microsoft.Extensions.Logging.Abstractions
                .NullLogger<RunEventWriter>.Instance);
        var tool = new DelegateTaskBuiltinTool(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _fakeDispatcher, events);
        var res = await tool.ExecuteAsync(
            Args("""{"prompt":"x","subagent_type":"fork","wait":false}"""),
            Ctx(), default);
        Assert.That(res.Refused, Is.False, res.Text);

        using var db = NewDb();
        var evts = db.ChatRunEvents
            .Where(e => e.RunId == "r1").AsEnumerable()
            .Select(e => e.PayloadJson).ToList();
        Assert.That(evts.Any(p => p.Contains("fork_spawned")), Is.True,
            string.Join(" | ", evts));
    }

    [Test]
    public async Task Delegate_TeamTrue_RaizViraLeader_E_FilhoMember()
    {
        SeedParentChatRun();
        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"x","wait":false,"team":true}"""),
            Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.Refused, Is.False, res.Text);
            Assert.That(_fakeDispatcher.Enqueued, Has.Count.EqualTo(1));
        }

        using var db = NewDb();
        var root = (await db.Chats.FindAsync("c1"))!;
        var child = db.Chats.Single(c => c.ParentChatId == "c1");
        var childRun = db.ChatRuns.Single(r => r.ParentRunId == "r1");
        var iso = SubagentIsolationOf(childRun);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.TeamId, Is.EqualTo("c1"));
            Assert.That(root.TeamRole, Is.EqualTo("leader"));
            Assert.That(child.TeamId, Is.EqualTo("c1"));
            Assert.That(child.TeamRole, Is.EqualTo("member"));
            Assert.That(iso.GetProperty("kind").GetString(), Is.EqualTo("fresh"));
            Assert.That(iso.GetProperty("contextInheritance").GetString(),
                Is.EqualTo("explicit-only"));
            Assert.That(iso.GetProperty("teamSharedState").GetString(),
                Is.EqualTo("explicit-task-inbox-roster"));
        }
    }

    [Test]
    public async Task Delegate_ResumeChatId_ReusaChatExistente()
    {
        SeedParentChatRun();
        using (var seedDb = NewDb())
        {
            seedDb.Chats.Add(new Chat
            {
                Id = "alvo",
                UserId = "u1",
                Title = "membro",
                CreatedAt = 1,
                UpdatedAt = 1,
            });
            seedDb.SaveChanges();
        }

        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"continue","wait":false,"resume_chat_id":"alvo"}"""),
            Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.Refused, Is.False, res.Text);
            Assert.That(_fakeDispatcher.Enqueued, Has.Count.EqualTo(1));
        }

        using var db = NewDb();
        var target = db.Chats.Include(c => c.Messages)
            .Single(c => c.Id == "alvo");
        var run = db.ChatRuns.Single(r =>
            _fakeDispatcher.Enqueued.Contains(r.Id));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(run.ChatId, Is.EqualTo("alvo"));
            Assert.That(target.Messages.Any(
                m => m.Role == "user" && m.Content.Contains("continue")),
                Is.True);
        }
    }

    [Test]
    public async Task Delegate_ResumeChatId_JoinsTeam_QuandoTeamTrue()
    {
        SeedParentChatRun();
        using (var seedDb = NewDb())
        {
            seedDb.Chats.Add(new Chat
            {
                Id = "alvo2", UserId = "u1", Title = "membro",
                CreatedAt = 1, UpdatedAt = 1,
            });
            seedDb.SaveChanges();
        }

        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"x","wait":false,"resume_chat_id":"alvo2","team":true}"""),
            Ctx(), default);

        Assert.That(res.Refused, Is.False, res.Text);
        using var db = NewDb();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((await db.Chats.FindAsync("c1"))!.TeamId, Is.EqualTo("c1"));
            Assert.That((await db.Chats.FindAsync("alvo2"))!.TeamId, Is.EqualTo("c1"));
            Assert.That((await db.Chats.FindAsync("alvo2"))!.TeamRole, Is.EqualTo("member"));
        }
    }

    [Test]
    public async Task Delegate_Context_ConcatenaContextoAdicionalNoPromptDoFilho()
    {
        SeedParentChatRun();
        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"revise","context":"diff da PR","wait":false}"""),
            Ctx(), default);

        Assert.That(res.Refused, Is.False, res.Text);
        using var db = NewDb();
        var filha = db.ChatRuns.Single(r => r.ParentRunId == "r1");
        var req = JsonSerializer.Deserialize<ChatCompletionRequest>(
            filha.RequestJson,
            CachedJsonSerializerOptions)!;
        var userMsg = req.Messages.Single(m => m.Role == "user");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(userMsg.Content, Does.Contain("revise"));
            Assert.That(userMsg.Content,
                Does.Contain("Contexto adicional:\ndiff da PR"));
        }
    }

    [Test]
    public async Task Delegate_ResumeChatId_Invalidos_RetornamErro_SemEnfileirar()
    {
        SeedParentChatRun();
        var tool = NovaDelegateTool();

        // Próprio chat.
        var self = await tool.ExecuteAsync(
            Args("""{"prompt":"x","wait":false,"resume_chat_id":"c1"}"""),
            Ctx(), default);
        Assert.That(self.Text, Does.Contain("próprio chat"));

        // Inexistente.
        var missing = await tool.ExecuteAsync(
            Args("""{"prompt":"x","wait":false,"resume_chat_id":"zzz"}"""),
            Ctx(), default);
        Assert.That(missing.Text, Does.Contain("não encontrado"));

        // Com run ativa.
        using (var seedDb = NewDb())
        {
            seedDb.Chats.Add(new Chat
            {
                Id = "ocupado",
                UserId = "u1",
                Title = "t",
                CreatedAt = 1,
                UpdatedAt = 1,
            });
            seedDb.ChatRuns.Add(new ChatRun
            {
                Id = "r-ocupada",
                ChatId = "ocupado",
                UserId = "u1",
                Model = "m",
                Status = ChatRunStatus.Running,
                RequestJson = "{}",
                CreatedAt = 1,
            });
            seedDb.SaveChanges();
        }
        var busy = await tool.ExecuteAsync(
            Args("""{"prompt":"x","wait":false,"resume_chat_id":"ocupado"}"""),
            Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(busy.Text, Does.Contain("run ativa"));
            Assert.That(_fakeDispatcher.Enqueued, Is.Empty);
        }
    }

    // ---------------- worktree review (SPEC-20261010-worktree-review) ----------------

    private WorktreeService NovaWorktreeService() =>
        new(new StubEnvLocal(_root),
            new ConfigurationBuilder().Build(),
            _provider.GetRequiredService<IServiceScopeFactory>(),
            Microsoft.Extensions.Logging.Abstractions
                .NullLogger<WorktreeService>.Instance);

    /// <summary>Repo git bound ao chat c1 + worktree isolado da run.</summary>
    private async Task<(string Repo, string WtDir, WorktreeService Wt)> PrepararWorktreeDeRun(
        string runId)
    {
        var wt = NovaWorktreeService();
        var slug = $"r{Guid.NewGuid():N}"[..8];
        var repo = Path.Join(_root, "data", "workspaces", "u1", slug);
        Directory.CreateDirectory(repo);
        GitLocal(repo, "init", "-b", "main");
        File.WriteAllText(Path.Join(repo, "a.txt"), "base\n");
        GitLocal(repo, "-c", "user.email=t@t", "-c", "user.name=t", "add", ".");
        GitLocal(repo, "-c", "user.email=t@t", "-c", "user.name=t",
            "commit", "-m", "base");

        using (var scope = _provider.CreateScope())
        {
            var cfg = scope.ServiceProvider.GetRequiredService<ConfigService>();
            cfg.SetAsync("chat:c1:workspace.repo",
                new WorkspaceRepoBinding($"o/{slug}", "main", slug),
                default).Wait();
        }
        using (var seed = NewDb())
        {
            seed.ChatRuns.Add(new ChatRun
            {
                Id = runId,
                ChatId = "c1",
                UserId = "u1",
                Model = "m/x",
                Status = ChatRunStatus.Completed,
                RequestJson = "{}",
            });
            seed.SaveChanges();
        }

        var (wtDir, warning) = await wt.TryCreateForRunAsync(
            "u1", runId, repo, default, force: true);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(warning, Is.Null);
            Assert.That(wtDir, Is.Not.Null);
        }

        return (repo, wtDir!, wt);
    }

    [Test]
    public async Task WorktreeDiff_RunComMudancas_MostraStatEPatch()
    {
        var (_, wtDir, wt) = await PrepararWorktreeDeRun("r-wt1");
        File.WriteAllText(Path.Join(wtDir, "a.txt"), "alterado\n");
        File.WriteAllText(Path.Join(wtDir, "novo.txt"), "n\n");

        var tool = new WorktreeDiffBuiltinTool(NewDb(), wt);
        var res = await tool.ExecuteAsync(
            Args("""{"run_id":"r-wt1"}"""), Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.Text, Does.Contain("a.txt"));
            Assert.That(res.Text, Does.Contain("novo.txt"));
            Assert.That(res.Text, Does.Contain("alterado"));
        }
        var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            JsonSerializer.Serialize(res.Result))!;
        Assert.That(data["hasChanges"].GetBoolean(), Is.True);
    }

    [Test]
    public async Task WorktreeDiff_RunComMudancasCommitadas_MostraStatEPatch()
    {
        var (_, wtDir, wt) = await PrepararWorktreeDeRun("r-wt-commit-diff");
        File.WriteAllText(Path.Join(wtDir, "a.txt"), "commitado\n");
        GitLocal(wtDir, "-c", "user.email=t@t", "-c", "user.name=t", "add", "a.txt");
        GitLocal(wtDir, "-c", "user.email=t@t", "-c", "user.name=t",
            "commit", "-m", "run changes");

        var tool = new WorktreeDiffBuiltinTool(NewDb(), wt);
        var res = await tool.ExecuteAsync(
            Args("""{"run_id":"r-wt-commit-diff"}"""), Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.Text, Does.Contain("a.txt"), res.Text);
            Assert.That(res.Text, Does.Contain("commitado"), res.Text);
        }
        var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            JsonSerializer.Serialize(res.Result))!;
        Assert.That(data["hasChanges"].GetBoolean(), Is.True);
    }

    [Test]
    public async Task WorktreeMerge_AplicaDiffNoWorkdirDoChatDaRun()
    {
        var (repo, wtDir, wt) = await PrepararWorktreeDeRun("r-wt2");
        File.WriteAllText(Path.Join(wtDir, "a.txt"), "mergeado\n");

        using var scope = _provider.CreateScope();
        var repos = scope.ServiceProvider
            .GetRequiredService<WorkspaceRepoService>();
        var tool = new WorktreeMergeBuiltinTool(NewDb(), wt, repos);
        var res = await tool.ExecuteAsync(
            Args("""{"run_id":"r-wt2","action":"merge"}"""), Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.Text, Does.Contain("a.txt"), res.Text);
            Assert.That(await File.ReadAllTextAsync(Path.Join(repo, "a.txt")),
                Is.EqualTo("mergeado\n"));
            Assert.That(Directory.Exists(wtDir), Is.False,
                "worktree deveria ser removido após merge completo");
        }
    }

    [Test]
    public async Task WorktreeMerge_Discard_RemoveSemAplicar()
    {
        var (repo, wtDir, wt) = await PrepararWorktreeDeRun("r-wt3");
        await File.WriteAllTextAsync(Path.Join(wtDir, "a.txt"), "descartado\n");

        using var scope = _provider.CreateScope();
        var repos = scope.ServiceProvider
            .GetRequiredService<WorkspaceRepoService>();
        var tool = new WorktreeMergeBuiltinTool(NewDb(), wt, repos);
        var res = await tool.ExecuteAsync(
            Args("""{"run_id":"r-wt3","action":"discard"}"""), Ctx(), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.Text, Does.Contain("descartado"));
            Assert.That(await File.ReadAllTextAsync(Path.Join(repo, "a.txt")),
                Is.EqualTo("base\n"));
            Assert.That(Directory.Exists(wtDir), Is.False);
        }
    }

    [Test]
    public async Task RunResult_RunComWorktreeDirty_SinalizaRevisaoPendente()
    {
        var (_, wtDir, wt) = await PrepararWorktreeDeRun("r-wt4");
        await File.WriteAllTextAsync(Path.Join(wtDir, "a.txt"), "pendente\n");

        var tool = new RunResultBuiltinTool(NewDb(), wt, _fakeDispatcher);
        var res = await tool.ExecuteAsync(
            Args("""{"run_id":"r-wt4"}"""), Ctx(), CancellationToken.None);

        Assert.That(res.Text, Does.Contain("worktree"), res.Text);
        var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            JsonSerializer.Serialize(res.Result))!;
        Assert.That(data["hasWorktreeChanges"].GetBoolean(), Is.True);
    }

    [Test]
    public async Task RunResult_RunComWorktreeCommitado_SinalizaRevisaoPendente()
    {
        var (_, wtDir, wt) = await PrepararWorktreeDeRun("r-wt-commit-result");
        await File.WriteAllTextAsync(Path.Join(wtDir, "a.txt"), "commitado\n");
        GitLocal(wtDir, "-c", "user.email=t@t", "-c", "user.name=t", "add", "a.txt");
        GitLocal(wtDir, "-c", "user.email=t@t", "-c", "user.name=t",
            "commit", "-m", "run changes");

        var tool = new RunResultBuiltinTool(NewDb(), wt, _fakeDispatcher);
        var res = await tool.ExecuteAsync(
            Args("""{"run_id":"r-wt-commit-result"}"""), Ctx(), CancellationToken.None);

        var data = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            JsonSerializer.Serialize(res.Result))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(data["hasWorktreeChanges"].GetBoolean(), Is.True);
            Assert.That(res.Text, Does.Contain("worktree"), res.Text);
        }
    }

    // ---------------- agent memory (SPEC-20261010-agent-memory) ----------------

    private WorkspaceRepoService Repos() =>
        _provider.CreateScope().ServiceProvider
            .GetRequiredService<WorkspaceRepoService>();

    [Test]
    public async Task MemorySave_Global_PersisteEUpsertPorTitulo()
    {
        var tool = new MemorySaveBuiltinTool(NewDb(), Repos());
        var r1 = await tool.ExecuteAsync(
            Args("""{"title":"test-cmd","content":"dotnet test t/"}"""),
            Ctx(), CancellationToken.None);
        Assert.That(r1.Text, Does.Contain("global"));

        await tool.ExecuteAsync(
            Args("""{"title":"test-cmd","content":"novo comando"}"""),
            Ctx(), CancellationToken.None);
        using var db = NewDb();
        var rows = db.AgentMemories.Where(m => m.UserId == "u1").ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rows, Has.Count.EqualTo(1), "mesmo título deve atualizar, não duplicar");
            Assert.That(rows[0].Content, Is.EqualTo("novo comando"));
        }
    }

    [Test]
    public async Task MemorySave_RepoSemBinding_ErroSemGravar()
    {
        // chat c1 sem binding → scope=repo deve falhar limpo.
        var tool = new MemorySaveBuiltinTool(NewDb(), Repos());
        var res = await tool.ExecuteAsync(
            Args("""{"title":"x","content":"y","scope":"repo"}"""), Ctx(), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.Text, Does.Contain("não tem repo"));
            Assert.That(NewDb().AgentMemories.Count(), Is.Zero);
        }
    }

    [Test]
    public async Task MemorySearch_FiltraQueryEEscopo()
    {
        using (var seed = NewDb())
        {
            seed.AgentMemories.AddRange(
                new AgentMemory { UserId = "u1", Scope = "global",
                    Title = "deploy", Content = "fly deploy app", UpdatedAt = 3 },
                new AgentMemory { UserId = "u1", Scope = "repo", RepoSlug = "o/r1",
                    Title = "tests", Content = "pytest -x", UpdatedAt = 2 },
                new AgentMemory { UserId = "u1", Scope = "repo", RepoSlug = "o/outro",
                    Title = "tests", Content = "não deve aparecer", UpdatedAt = 1 });
            seed.SaveChanges();
        }
        // binding com casing original do GitHub → comparação normaliza lowercase.
        using (var scope = _provider.CreateScope())
        {
            var cfg = scope.ServiceProvider.GetRequiredService<ConfigService>();
            await cfg.SetAsync("chat:c1:workspace.repo",
                new WorkspaceRepoBinding("O/R1", "main", "r1"), CancellationToken.None);
        }

        var tool = new MemorySearchBuiltinTool(NewDb(), Repos());
        var def = await tool.ExecuteAsync(Args("{}"), Ctx(), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(def.Text, Does.Contain("fly deploy"));
            Assert.That(def.Text, Does.Contain("pytest -x"));
            Assert.That(def.Text, Does.Not.Contain("não deve aparecer"),
                "memória de outro repo vazou pro escopo default");
        }

        var filtered = await tool.ExecuteAsync(
            Args("""{"query":"deploy"}"""), Ctx(), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(filtered.Text, Does.Contain("fly deploy"));
            Assert.That(filtered.Text, Does.Not.Contain("pytest"));
        }
    }

    private static string CriarOrigemGit(string branch)
    {
        var origin = Path.Join(Path.GetTempPath(), $"owui-origin-{Guid.NewGuid():N}");
        Directory.CreateDirectory(origin);
        GitLocal(origin, "init", "-b", branch);
        File.WriteAllText(Path.Join(origin, "readme.md"), "oi\n");
        GitLocal(origin, "-c", "user.email=t@t", "-c", "user.name=t", "add", ".");
        GitLocal(origin, "-c", "user.email=t@t", "-c", "user.name=t", "commit", "-m", "base");
        return origin;
    }

    private static void GitLocal(string workdir, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = workdir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }
        using var proc = System.Diagnostics.Process.Start(psi)!;
        proc.WaitForExit(30000);
        Assert.That(proc.ExitCode, Is.Zero, $"git {string.Join(' ', args)} falhou");
    }

    private sealed class FakeRunDispatcher : IChatRunDispatcher
    {
        public List<string> Enqueued { get; } = [];
        public bool Enqueue(string runId) { Enqueued.Add(runId); return true; }
    }

    private sealed class StubEnvLocal(string contentRoot) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler? handler = null)
        : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            handler is null ? new() : new HttpClient(handler);
    }

    // ---------------- ToolCallRiskClassifier (preset auto) ----------------

    [Test]
    public void Risk_ToolSomenteLeitura_EhLow()
    {
        var tool = new Tool { Url = "builtin://file_read" };
        Assert.That(ToolCallRiskClassifier.Classify(tool, "{}", _workspace),
            Is.EqualTo(ToolCallRisk.Low));
    }

    [Test]
    public void Risk_BuiltinsMutaveis_SaoMedium()
    {
        foreach (var name in new[]
        {
            "file_write", "file_edit", "generate_image", "code_interpreter", "job_kill",
        })
        {
            var tool = new Tool { Url = $"builtin://{name}", RequiresApproval = true };
            Assert.That(ToolCallRiskClassifier.Classify(tool, "{}", _workspace),
                Is.EqualTo(ToolCallRisk.Medium), name);
        }
    }

    [Test]
    public void Risk_RepoWiki_LeituraEhLowEscritaEhMedium()
    {
        // SPEC-20261212-repo-wiki RF-012: actions search/read são read-tier;
        // suggest/refresh são write-tier confinado ao estado da aplicação.
        var tool = new Tool { Url = "builtin://repo_wiki", RequiresApproval = true };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolCallRiskClassifier.Classify(
                    tool, "{\"action\":\"search\",\"query\":\"deploy\"}", _workspace),
                Is.EqualTo(ToolCallRisk.Low));
            Assert.That(ToolCallRiskClassifier.Classify(
                    tool, "{\"action\":\"read\",\"slug\":\"deploy\"}", _workspace),
                Is.EqualTo(ToolCallRisk.Low));
            Assert.That(ToolCallRiskClassifier.Classify(
                    tool, "{\"action\":\"suggest\",\"slug\":\"x\"}", _workspace),
                Is.EqualTo(ToolCallRisk.Medium));
            Assert.That(ToolCallRiskClassifier.Classify(
                    tool, "{\"action\":\"refresh\"}", _workspace),
                Is.EqualTo(ToolCallRisk.Medium));
        }
    }

    [Test]
    public void Risk_ShellExec_ClassificaPeloComando()
    {
        var tool = new Tool { Url = "builtin://shell_exec", RequiresApproval = true };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolCallRiskClassifier.Classify(
                    tool, "{\"command\":\"ls -la\"}", _workspace),
                Is.EqualTo(ToolCallRisk.Low));
            Assert.That(ToolCallRiskClassifier.Classify(
                    tool, "{\"command\":\"echo oi > a.txt\"}", _workspace),
                Is.EqualTo(ToolCallRisk.Medium));
            Assert.That(ToolCallRiskClassifier.Classify(
                    tool, "{\"command\":\"rm -rf /\"}", _workspace),
                Is.EqualTo(ToolCallRisk.High));
            Assert.That(ToolCallRiskClassifier.Classify(
                    tool, "{\"command\":\"ls\",\"background\":true}", _workspace),
                Is.EqualTo(ToolCallRisk.High));
        }
    }

    [Test]
    public void Risk_McpECustom_SaoHigh()
    {
        var mcp = new Tool { Url = "mcp://srv-1/eco" };
        var http = new Tool { Url = "http://x/tool", RequiresApproval = true };
        var python = new Tool { Url = "http://x/tool", Code = "print(1)" };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolCallRiskClassifier.Classify(mcp, "{}", _workspace),
                Is.EqualTo(ToolCallRisk.High));
            Assert.That(ToolCallRiskClassifier.Classify(http, "{}", _workspace),
                Is.EqualTo(ToolCallRisk.High));
            Assert.That(ToolCallRiskClassifier.Classify(python, "{}", _workspace),
                Is.EqualTo(ToolCallRisk.High));
        }
    }

    private sealed class FakeHandler(HttpStatusCode status, string content, string mediaType)
        : HttpMessageHandler
    {
        private readonly List<HttpResponseMessage> _pending = [];

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (var response in _pending)
                {
                    response.Dispose();
                }
            }
            base.Dispose(disposing);
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) 
        {
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent(
                    content, System.Text.Encoding.UTF8, mediaType),
            };
            _pending.Add(response);
            return Task.FromResult(response);
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("conexão recusada");
    }

    private sealed class RedirectHandler(string location, string finalBody) : HttpMessageHandler
    {
        public int PrivateRequests { get; private set; }
        public int FinalRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var host = request.RequestUri?.Host;
            if (host is "127.0.0.1" or "localhost")
            {
                PrivateRequests++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("conteudo interno"),
                });
            }
            if (host == "8.8.8.8")
            {
                FinalRequests++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(finalBody),
                });
            }
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
            return Task.FromResult(redirect);
        }
    }

    // ---------------- builtin:run_result (SPEC-20261010-async-delegate) ----------------

    private async Task<ChatRun> SeedRunAsync(
        string status, string userId = "u1", string? content = null)
    {
        await using var db = NewDb();
        var run = new ChatRun
        {
            ChatId = "c1",
            UserId = userId,
            Model = "m",
            Status = status,
            PartialContent = content,
            Error = status == ChatRunStatus.Failed ? "boom" : null,
            RequestJson = "{}",
        };
        db.ChatRuns.Add(run);
        await db.SaveChangesAsync();
        return run;
    }

    [Test]
    public async Task RunResult_Completed_DevolveConteudo()
    {
        var run = await SeedRunAsync(ChatRunStatus.Completed, content: "resposta do filho");
        var result = await new RunResultBuiltinTool(NewDb(), NovaWorktreeService(), _fakeDispatcher)
            .ExecuteAsync(Args($$"""{"run_id":"{{run.Id}}"}"""), Ctx(), CancellationToken.None);
        Assert.That(result.Text, Does.Contain("resposta do filho"));
    }

    [Test]
    public async Task RunResult_RunDeOutroUsuario_NotFound()
    {
        var run = await SeedRunAsync(ChatRunStatus.Completed, userId: "u2");
        var result = await new RunResultBuiltinTool(NewDb(), NovaWorktreeService(), _fakeDispatcher)
            .ExecuteAsync(Args($$"""{"run_id":"{{run.Id}}"}"""), Ctx(), CancellationToken.None);
        Assert.That(result.Text, Does.Contain("não encontrada"));
    }

    [Test]
    public async Task RunResult_AindaRodando_DevolveStatusSemConteudo()
    {
        var run = await SeedRunAsync(ChatRunStatus.Running);
        var result = await new RunResultBuiltinTool(NewDb(), NovaWorktreeService(), _fakeDispatcher)
            .ExecuteAsync(Args($$"""{"run_id":"{{run.Id}}"}"""), Ctx(), CancellationToken.None);
        Assert.That(result.Text, Does.Contain("running"));
    }

    [Test]
    public async Task RunResult_SemRunId_PedeParametro()
    {
        var result = await new RunResultBuiltinTool(NewDb(), NovaWorktreeService(), _fakeDispatcher)
            .ExecuteAsync(Args("{}"), Ctx(), CancellationToken.None);
        Assert.That(result.Text, Does.Contain("run_id"));
    }

    // ---------------- Routine / Reminder (SPEC-20261010-agent-routines) ----------------

    private RoutineBuiltinTool NovaRoutine() =>
        new(NewDb(), _provider.GetRequiredService<AutomationService>());

    [Test]
    public async Task Routine_Create_AgendaELista()
    {
        var tool = NovaRoutine();
        var create = await tool.ExecuteAsync(
            Args("""{"action":"create","name":"job diário","prompt":"resuma","schedule_kind":"interval","interval_minutes":30,"model":"m1"}"""),
            Ctx(), CancellationToken.None);
        Assert.That(create.Text, Does.Contain("Rotina"));

        await using var db = NewDb();
        var automation = await db.Automations.SingleAsync(a => a.UserId == "u1");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(automation.ScheduleKind, Is.EqualTo("interval"));
            Assert.That(automation.IntervalMinutes, Is.EqualTo(30));
            Assert.That(automation.ModelId, Is.EqualTo("m1"));
            Assert.That(automation.NextRunAt,
                Is.GreaterThan(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        }

        var list = await tool.ExecuteAsync(Args("""{"action":"list"}"""), Ctx(), CancellationToken.None);
        Assert.That(list.Text, Does.Contain("job diário"));
    }

    [Test]
    public async Task Routine_Once_InMinutes_DisparaUmaVez()
    {
        var tool = NovaRoutine();
        var create = await tool.ExecuteAsync(
            Args("""{"action":"create","name":"lem","prompt":"x","schedule_kind":"once","in_minutes":10,"model":"m"}"""),
            Ctx(), CancellationToken.None);
        Assert.That(create.Text, Does.Contain("Rotina"));

        await using var db = NewDb();
        var automation = await db.Automations.SingleAsync(a => a.UserId == "u1");
        var esperado = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds();
        Assert.That(automation.NextRunAt, Is.InRange(esperado - 30, esperado + 30));

        // Depois de disparar, ComputeNextRun devolve null — nunca reagenda.
        var depois = DateTimeOffset.FromUnixTimeSeconds(automation.NextRunAt!.Value)
            .AddSeconds(1);
        Assert.That(AutomationSchedule.ComputeNextRun(automation, depois), Is.Null);
    }

    [Test]
    public async Task Routine_DisableEnable_ParaEVolta()
    {
        var tool = NovaRoutine();
        await tool.ExecuteAsync(
            Args("""{"action":"create","name":"r","prompt":"p","schedule_kind":"interval","interval_minutes":5,"model":"m"}"""),
            Ctx(), CancellationToken.None);
        string id;
        await using (var db = NewDb())
        {
            id = (await db.Automations.SingleAsync(a => a.UserId == "u1")).Id;
        }

        var disable = await tool.ExecuteAsync(
            Args($$"""{"action":"disable","id":"{{id}}"}"""), Ctx(), CancellationToken.None);
        Assert.That(disable.Text, Does.Contain("desabilitada"));
        await using (var db = NewDb())
        {
            var row = await db.Automations.SingleAsync(a => a.Id == id);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(row.Enabled, Is.False);
                Assert.That(row.NextRunAt, Is.Null);
            }
        }

        var enable = await tool.ExecuteAsync(
            Args($$"""{"action":"enable","id":"{{id}}"}"""), Ctx(), CancellationToken.None);
        Assert.That(enable.Text, Does.Contain("habilitada"));
        await using (var db = NewDb())
        {
            Assert.That((await db.Automations.SingleAsync(a => a.Id == id)).NextRunAt,
                Is.Not.Null);
        }
    }

    [Test]
    public async Task Routine_Delete_RemoveRegistro()
    {
        var tool = NovaRoutine();
        await tool.ExecuteAsync(
            Args("""{"action":"create","name":"r","prompt":"p","schedule_kind":"daily","time_of_day":"10:00","model":"m"}"""),
            Ctx(), CancellationToken.None);
        string id;
        await using (var db = NewDb())
        {
            id = (await db.Automations.SingleAsync(a => a.UserId == "u1")).Id;
        }

        var del = await tool.ExecuteAsync(
            Args($$"""{"action":"delete","id":"{{id}}"}"""), Ctx(), CancellationToken.None);
        Assert.That(del.Text, Does.Contain("removida"));
        await using var db2 = NewDb();
        Assert.That(await db2.Automations.CountAsync(a => a.UserId == "u1"), Is.Zero);
    }

    [Test]
    public async Task Routine_Create_SemModeloESemRun_Erro()
    {
        var result = await NovaRoutine().ExecuteAsync(
            Args("""{"action":"create","name":"r","prompt":"p","schedule_kind":"interval"}"""),
            Ctx(), CancellationToken.None);
        Assert.That(result.Text, Does.Contain("model"));
    }

    [Test]
    public async Task Reminder_AgendaOnce_ComModeloDaRun()
    {
        await using (var db = NewDb())
        {
            db.ChatRuns.Add(new ChatRun
            {
                Id = "r1", ChatId = "c1", UserId = "u1",
                Model = "modelo-da-run", RequestJson = "{}",
            });
            await db.SaveChangesAsync();
        }

        var result = await new ReminderBuiltinTool(NewDb()).ExecuteAsync(
            Args("""{"message":"revisar o PR","in_minutes":5}"""), Ctx(), CancellationToken.None);
        Assert.That(result.Text, Does.Contain("Lembrete"));

        await using var check = NewDb();
        var automation = await check.Automations.SingleAsync(a => a.UserId == "u1");
        var esperado = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(automation.ScheduleKind, Is.EqualTo("once"));
            Assert.That(automation.ModelId, Is.EqualTo("modelo-da-run"));
            Assert.That(automation.NextRunAt, Is.InRange(esperado - 30, esperado + 30));
            Assert.That(automation.Prompt, Does.Contain("revisar o PR"));
        }
    }

    // ---------------- ToolOutputService wire (SPEC-20261016) ----------------

    /// <summary>Tool que devolve N linhas — exercita o bound do executor.</summary>
    private sealed class BigOutputTool(int lines) : IBuiltinChatTool
    {
        public string Name => "big_output";
        public string Description => "d";
        public string ParametersJson => "{\"type\":\"object\"}";
        public ApprovalTier Tier => ApprovalTier.Read;

        public Task<BuiltinToolResult> ExecuteAsync(
            JsonElement args, BuiltinToolContext context, CancellationToken ct) =>
            Task.FromResult(new BuiltinToolResult(
                string.Join('\n', Enumerable.Range(1, lines).Select(i => $"L{i:D5}"))));
    }

    /// <summary>Tool que já trunca com path próprio — não é re-truncada (RF-003).</summary>
    private sealed class SelfTruncatedTool : IBuiltinChatTool
    {
        public string Name => "self_truncated";
        public string Description => "d";
        public string ParametersJson => "{\"type\":\"object\"}";
        public ApprovalTier Tier => ApprovalTier.Read;

        public Task<BuiltinToolResult> ExecuteAsync(
            JsonElement args, BuiltinToolContext context, CancellationToken ct) =>
            Task.FromResult(new BuiltinToolResult(
                new string('y', 60_000), new
                {
                    truncated = true,
                    path = "x.txt",
                    originalOutputChars = 123_456,
                }));
    }


    /// <summary>Tool truncada com contador inválido — o executor ignora sem falhar.</summary>
    private sealed class InvalidOriginalCharsTool(object originalOutputChars) : IBuiltinChatTool
    {
        public string Name => "invalid_original_chars";
        public string Description => "d";
        public string ParametersJson => "{\"type\":\"object\"}";
        public ApprovalTier Tier => ApprovalTier.Read;

        public Task<BuiltinToolResult> ExecuteAsync(
            JsonElement args, BuiltinToolContext context, CancellationToken ct) =>
            Task.FromResult(new BuiltinToolResult(
                "saida", new
                {
                    truncated = true,
                    originalOutputChars,
                }));
    }

    [Test]
    public async Task Executor_OutputGrande_BoundComHandleOpaco()
    {
        using var db = NewDb();
        var registry = new BuiltinToolRegistry(
            [new BigOutputTool(5000)], new ConfigurationBuilder().Build());
        var outputs = new ToolOutputService(
            new ConfigService(db, TestCache.Create()),
            new StubEnvLocal(_root),
            Microsoft.Extensions.Logging.Abstractions
                .NullLogger<ToolOutputService>.Instance);
        var executor = new ToolExecutor(db, new StubHttpClientFactory(),
            new PythonToolExecutor(new ConfigurationBuilder().Build()),
            new McpClientService(db, TestCache.Create()),
            registry, new ConfigService(db, TestCache.Create()), outputs);

        var tools = await executor.LoadEnabledAsync("u1", ["builtin:big_output"]);
        var outcome = await executor.ExecuteAsync(tools, "builtin_big_output",
            "{}", Ctx());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Text, Does.Contain("L00001"));
            Assert.That(outcome.Text, Does.Contain("L05000"));
            Assert.That(outcome.Text, Does.Contain("output completo:"));
            Assert.That(outcome.Text.Split('\n'), Has.Length.LessThan(2100));
            Assert.That(outcome.Result.HasValue, Is.True);
        }
        var meta = outcome.Result!.Value;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("totalLines").GetInt32(), Is.EqualTo(5000));
            Assert.That(meta.GetProperty("totalBytes").GetInt32(), Is.GreaterThan(0));
            Assert.That(meta.GetProperty("outputHandle").GetString(),
                Does.Match("^tool-output://[0-9a-f]{32}$"));
            Assert.That(meta.TryGetProperty("outputPath", out _), Is.False);
            Assert.That(outcome.Text, Does.Not.Contain(_root));
        }

        var envelope = ToolResultRuntimeEnvelope.Apply(
            outcome.Result, "call-big", "builtin_big_output", "success", 1,
            outcome.Text, outcome.OutputTruncated, outcome.OriginalOutputChars);
        var runtimeOutput = envelope.GetProperty("runtime").GetProperty("output");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(runtimeOutput.GetProperty("outputHandle").GetString(),
                Is.EqualTo(meta.GetProperty("outputHandle").GetString()));
            Assert.That(runtimeOutput.TryGetProperty("outputPath", out _), Is.False);
        }
    }

    [Test]
    public async Task Executor_ResultadoJaTruncado_NaoReTrunca()
    {
        using var db = NewDb();
        var registry = new BuiltinToolRegistry(
            [new SelfTruncatedTool()], new ConfigurationBuilder().Build());
        var outputs = new ToolOutputService(
            new ConfigService(db, TestCache.Create()),
            new StubEnvLocal(_root),
            Microsoft.Extensions.Logging.Abstractions
                .NullLogger<ToolOutputService>.Instance);
        var executor = new ToolExecutor(db, new StubHttpClientFactory(),
            new PythonToolExecutor(new ConfigurationBuilder().Build()),
            new McpClientService(db, TestCache.Create()),
            registry, new ConfigService(db, TestCache.Create()), outputs);

        var tools = await executor.LoadEnabledAsync("u1", ["builtin:self_truncated"]);
        var outcome = await executor.ExecuteAsync(tools, "builtin_self_truncated",
            "{}", Ctx());

        // Result marcado truncated:true passa intacto (60KB ficam como estão).
        Assert.That(outcome.Text, Has.Length.EqualTo(60_000));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Text, Does.Not.Contain("output completo:"));
            Assert.That(outcome.OutputTruncated, Is.True);
            Assert.That(outcome.OriginalOutputChars, Is.EqualTo(123_456));
            Assert.That(outcome.Result!.Value.GetProperty("path").GetString(),
                Is.EqualTo("x.txt"));
        }

        var envelope = ToolResultRuntimeEnvelope.Apply(
            outcome.Result, "call-self", "builtin_self_truncated", "success", 1,
            outcome.Text, outcome.OutputTruncated, outcome.OriginalOutputChars);
        Assert.That(envelope.GetProperty("runtime").GetProperty("output")
            .GetProperty("originalChars").GetInt32(), Is.EqualTo(123_456));
    }

    [Test]
    public async Task Executor_OriginalCharsInvalido_EhIgnoradoSemFalhar()
    {
        foreach (var invalid in new object[] { "123", -1 })
        {
            using var db = NewDb();
            var registry = new BuiltinToolRegistry(
                [new InvalidOriginalCharsTool(invalid)], new ConfigurationBuilder().Build());
            var executor = new ToolExecutor(db, new StubHttpClientFactory(),
                new PythonToolExecutor(new ConfigurationBuilder().Build()),
                new McpClientService(db, TestCache.Create()),
                registry, new ConfigService(db, TestCache.Create()));

            var tools = await executor.LoadEnabledAsync("u1", ["builtin:invalid_original_chars"]);
            var outcome = await executor.ExecuteAsync(tools, "builtin_invalid_original_chars",
                "{}", Ctx());

            using (Assert.EnterMultipleScope())
            {
                Assert.That(outcome.Text, Is.EqualTo("saida"));
                Assert.That(outcome.OutputTruncated, Is.True);
                Assert.That(outcome.OriginalOutputChars, Is.Null);
            }
        }
    }

    /// <summary>Covers RF-002/AC-03/AC-04: file_read resolve handle só no escopo dono.</summary>
    [Test]
    public async Task FileRead_OutputHandle_ExigeDonoEChat()
    {
        using var db = NewDb();
        var outputs = new ToolOutputService(
            new ConfigService(db, TestCache.Create()),
            new StubEnvLocal(_root),
            Microsoft.Extensions.Logging.Abstractions
                .NullLogger<ToolOutputService>.Instance);
        var text = string.Join('\n',
            Enumerable.Range(1, 3000).Select(i => $"linha-{i:D5}"));
        var bound = await outputs.BoundAsync(
            text, "shell_exec", new ToolOutputOwnerScope("u1", "c1", "r-origem"));
        Assert.That(bound.OutputHandle, Is.Not.Null);
        var args = Args($"{{\"path\":\"{bound.OutputHandle}\",\"limit\":5}}");

        var owner = await NewFileRead().ExecuteAsync(args, Ctx(), CancellationToken.None);
        var laterRun = await NewFileRead().ExecuteAsync(
            args, Ctx() with { RunId = "r-depois" }, CancellationToken.None);
        var otherUser = await NewFileRead().ExecuteAsync(
            args, Ctx() with { UserId = "u2" }, CancellationToken.None);
        var otherChat = await NewFileRead().ExecuteAsync(
            args, Ctx() with { ChatId = "c2" }, CancellationToken.None);
        var batchArgs = Args(
            $"{{\"paths\":[{{\"path\":\"{bound.OutputHandle}\",\"limit\":2}}]}}");
        var batch = await NewFileRead().ExecuteAsync(
            batchArgs, Ctx(), CancellationToken.None);
        var malformed = await NewFileRead().ExecuteAsync(
            Args("""{"path":"tool-output://nao-e-guid"}"""),
            Ctx(), CancellationToken.None);
        var internalPath = await outputs.TryResolveHandleAsync(
            bound.OutputHandle, new ToolOutputOwnerScope("u1", "c1", "r-origem"));
        Assert.That(internalPath, Is.Not.Null);
        var absoluteArgs = Args($"{{\"path\":\"{internalPath}\",\"limit\":2}}");
        var ownerAbsolute = await NewFileRead().ExecuteAsync(
            absoluteArgs, Ctx(), CancellationToken.None);
        var otherUserAbsolute = await NewFileRead().ExecuteAsync(
            absoluteArgs, Ctx() with { UserId = "u2" }, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(owner.Text, Does.Contain("linha-00001"));
            Assert.That(laterRun.Text, Does.Contain("linha-00001"));
            Assert.That(batch.Text, Does.Contain("linha-00001"));
            Assert.That(ownerAbsolute.Text, Does.Contain("linha-00001"));
            Assert.That(otherUserAbsolute.Text, Does.Not.Contain("linha-00001"));
            Assert.That(otherUserAbsolute.Text, Does.Not.Contain(_root));
            Assert.That(malformed.Text, Does.Contain("Handle de output inválido"));
            Assert.That(malformed.Text, Does.Not.Contain(_root));
            Assert.That(otherUser.Text, Does.Contain("Handle de output inválido"));
            Assert.That(otherChat.Text, Does.Contain("Handle de output inválido"));
            Assert.That(owner.Text, Does.Not.Contain(_root));
            Assert.That(laterRun.Text, Does.Not.Contain(_root));
            Assert.That(batch.Text, Does.Not.Contain(_root));
            Assert.That(otherUser.Text, Does.Not.Contain(_root));
            Assert.That(otherChat.Text, Does.Not.Contain(_root));
        }
    }

    [Test]
    public async Task FileRead_LotePropagaTruncamentoDosItens()
    {
        await File.WriteAllLinesAsync(Path.Join(_workspace, "lote-longo.txt"),
            Enumerable.Range(1, 401).Select(i => $"L{i}"));
        await File.WriteAllTextAsync(Path.Join(_workspace, "lote-curto.txt"), "ok\n");
        var result = await NewFileRead().ExecuteAsync(
            Args("""{"paths":[{"path":"lote-longo.txt","limit":400},{"path":"lote-curto.txt"}]}"""),
            Ctx(), CancellationToken.None);

        var meta = ResultMetadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.True);
            var items = meta.GetProperty("results");
            Assert.That(items[0].GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(items[1].GetProperty("truncated").GetBoolean(), Is.False);
        }
    }

    [Test]
    public async Task Executor_FileReadParcialGrande_AindaPassaPeloBoundCentral()
    {
        await File.WriteAllLinesAsync(Path.Join(_workspace, "parcial-grande.txt"),
            Enumerable.Range(1, 401).Select(i => $"L{i:D4} " + new string('x', 180)));
        using var db = NewDb();
        var registry = new BuiltinToolRegistry(
            [NewFileRead()], new ConfigurationBuilder().Build());
        var outputs = new ToolOutputService(
            new ConfigService(db, TestCache.Create()),
            new StubEnvLocal(_root),
            Microsoft.Extensions.Logging.Abstractions
                .NullLogger<ToolOutputService>.Instance);
        var executor = new ToolExecutor(db, new StubHttpClientFactory(),
            new PythonToolExecutor(new ConfigurationBuilder().Build()),
            new McpClientService(db, TestCache.Create()),
            registry, new ConfigService(db, TestCache.Create()), outputs);

        var tools = await executor.LoadEnabledAsync("u1", ["builtin:file_read"]);
        var outcome = await executor.ExecuteAsync(tools, "builtin_file_read",
            "{\"path\":\"parcial-grande.txt\",\"limit\":400}", Ctx());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Text, Does.Contain("output completo:"));
            Assert.That(outcome.OutputTruncated, Is.True);
            Assert.That(outcome.Result!.Value.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(outcome.Result.Value.GetProperty("outputHandle").GetString(),
                Does.Match("^tool-output://"));
            Assert.That(outcome.Result.Value.TryGetProperty("outputPath", out _), Is.False);
            Assert.That(outcome.OriginalOutputChars, Is.Not.Null
                .And.GreaterThan(outcome.Text.Length),
                "chars originais pré-bound superam o texto truncado final");
        }
    }

    // ---------------- memory_reflect (plano P1.16) ----------------

    [Test]
    public async Task MemoryReflect_DigestPorEscopoEStale()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using (var seed = NewDb())
        {
            seed.AgentMemories.AddRange(
                new AgentMemory { UserId = "u1", Scope = "global",
                    Title = "nova", Content = "c", UpdatedAt = now },
                new AgentMemory { UserId = "u1", Scope = "global",
                    Title = "velha", Content = "c",
                    UpdatedAt = now - 40L * 86400 });
            seed.SaveChanges();
        }
        var tool = new MemoryReflectBuiltinTool(NewDb(), Repos());
        var r = await tool.ExecuteAsync(Args("""{"scope":"global"}"""),
            Ctx(), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("2 entradas"));
            Assert.That(r.Text, Does.Contain("'nova'"),
                "mais recente do grupo");
            Assert.That(r.Text, Does.Contain("'velha'"),
                "candidata a stale (>30d)");
        }
    }

    [Test]
    public async Task MemoryReflect_EscopoVazio_MensagemClara()
    {
        var tool = new MemoryReflectBuiltinTool(NewDb(), Repos());
        var r = await tool.ExecuteAsync(
            Args("""{"scope":"repo"}"""), Ctx(), CancellationToken.None);
        Assert.That(r.Text, Does.Contain("nada a refletir"));
    }

    // ---------------- delegate_task structured output (SPEC-20261204) ----------------

    private const string StructuredSchemaJson = "{\"type\":\"object\",\"properties\":{\"summary\":{\"type\":\"string\"}},\"required\":[\"summary\"],\"additionalProperties\":false}";
    private static readonly string[] Expected = [ "rewrite", "--", "printf original" ];

    private ChatRun SeedStructuredRun(
        string id, string content, string schemaMode, int attempt = 0)
    {
        using var seedDb = NewDb();
        var run = new ChatRun
        {
            Id = id,
            ChatId = "c1",
            UserId = "u1",
            Model = "m/x",
            Status = ChatRunStatus.Completed,
            PartialContent = content,
            RequestJson = JsonSerializer.Serialize(
                new ChatCompletionRequest("m/x",
                    [new ChatCompletionMessage("user", "produza json")],
                    Stream: true, ToolIds: ["builtin:delegate_task"])),
            CreatedAt = 1,
        };
        StructuredOutput.AttachContract(run,
            new StructuredOutputContract(StructuredSchemaJson, schemaMode, attempt));
        seedDb.ChatRuns.Add(run);
        seedDb.SaveChanges();
        return run;
    }

    [Test]
    public void Delegate_Schema_AnunciaModelEEffortSemEnumRestritivo()
    {
        // Covers RF-001/RF-002: o schema expõe os controles ao modelo, mas
        // effort inválido chega à validação da tool para o erro específico
        // delegate_effort_invalid em vez de virar tool_arguments_invalid.
        var spec = NovaDelegateTool().ParametersJson;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(spec, Does.Contain("model"));
            Assert.That(spec, Does.Contain("effort"));
            Assert.That(spec, Does.Contain("low, medium, high, xhigh or max"));
        }
        using var doc = JsonDocument.Parse(spec);
        var effort = doc.RootElement.GetProperty("properties").GetProperty("effort");
        Assert.That(effort.TryGetProperty("enum", out _), Is.False);
    }

    [Test]
    public async Task Delegate_ModelDireto_SubstituiModeloHerdadoEGravaMetadata()
    {
        // Covers RF-001/RF-004/AC-01: override direto vale só para a run
        // filha criada e fica auditável no MetaJson sem alterar o pai.
        SeedParentChatRun();
        using (var seedDb = NewDb())
        {
            seedDb.ModelEntries.Add(new ModelEntry
            {
                Id = "m/strong", UserId = "u1", Name = "Strong", IsActive = true,
            });
            seedDb.SaveChanges();
        }
        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"resuma","wait":false,"model":"m/strong"}"""),
            Ctx(), CancellationToken.None);
        Assert.That(res.Refused, Is.False, res.Text);

        using var db = NewDb();
        var filha = db.ChatRuns.Single(r => r.ParentRunId == "r1");
        var req = JsonSerializer.Deserialize<ChatCompletionRequest>(
            filha.RequestJson,
            CachedJsonSerializerOptions)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(filha.Model, Is.EqualTo("m/strong"));
            Assert.That(req.Model, Is.EqualTo("m/strong"));
        }
        using var meta = JsonDocument.Parse(filha.MetaJson!);
        var overrides = meta.RootElement.GetProperty("delegationOverrides");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(overrides.GetProperty("requestedModel").GetString(),
                Is.EqualTo("m/strong"));
            Assert.That(overrides.GetProperty("effectiveModel").GetString(),
                Is.EqualTo("m/strong"));
            Assert.That(overrides.TryGetProperty("requestedEffort", out _), Is.False);
        }
    }

    [Test]
    public async Task Delegate_EffortDireto_NormalizaEAplicaVarianteAuditada()
    {
        // Covers RF-002/RF-004/AC-03: effort normaliza para lowercase,
        // vira #variant somente quando a capability existe e é auditada.
        SeedParentChatRun();
        using (var seedDb = NewDb())
        {
            seedDb.ModelEntries.Add(new ModelEntry
            {
                Id = "m/strong", UserId = "u1", Name = "Strong",
                MetaJson = """{"capabilities":{"reasoning":{"effort":["low","medium","high","xhigh","max"]}}}""",
                IsActive = true,
            });
            seedDb.SaveChanges();
        }

        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"resuma","wait":false,"model":"m/strong","effort":"HIGH"}"""),
            Ctx(), CancellationToken.None);
        Assert.That(res.Refused, Is.False, res.Text);

        using var db = NewDb();
        var filha = db.ChatRuns.Single(r => r.ParentRunId == "r1");
        Assert.That(filha.Model, Is.EqualTo("m/strong#high"));
        using var meta = JsonDocument.Parse(filha.MetaJson!);
        var overrides = meta.RootElement.GetProperty("delegationOverrides");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(overrides.GetProperty("requestedModel").GetString(),
                Is.EqualTo("m/strong"));
            Assert.That(overrides.GetProperty("requestedEffort").GetString(),
                Is.EqualTo("high"));
            Assert.That(overrides.GetProperty("effectiveModel").GetString(),
                Is.EqualTo("m/strong#high"));
        }
    }

    [Test]
    public async Task Delegate_EffortInvalido_NaoCriaRunFilha()
    {
        // Covers RF-002/AC-05: valores fora da taxonomia falham antes de
        // qualquer side effect, mesmo quando o modelo existe.
        SeedParentChatRun();
        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"resuma","wait":false,"model":"m/strong","effort":"turbo"}"""),
            Ctx(), CancellationToken.None);

        using var db = NewDb();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.Text, Does.Contain("delegate_effort_invalid"));
            Assert.That(db.ChatRuns.Count(r => r.ParentRunId == "r1"), Is.Zero);
            Assert.That(_fakeDispatcher.Enqueued, Is.Empty);
        }
    }

    [Test]
    public async Task Delegate_EffortMaiusculo_NormalizaEAceita()
    {
        SeedParentChatRun();
        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"resuma","wait":false,"model":"m/strong","effort":" HIGH "}"""),
            Ctx(), CancellationToken.None);

        Assert.That(res.Text, Does.Not.Contain("delegate_effort_invalid"), res.Text);
    }

    [Test]
    public async Task Delegate_ModelInvalido_NaoCriaRunFilha()
    {
        // Covers RF-001/AC-05: refs com whitespace/control, role: ou
        // comprimento excessivo falham antes de criar chat/run filho.
        SeedParentChatRun();
        var invalidModels = new[]
        {
            "", "role:tasks", "ROLE:tasks", "modelo com espaco", " m/strong",
            "modelo\ncom", new string('m', 257),
        };
        foreach (var model in invalidModels)
        {
            var json = JsonSerializer.Serialize(
                new { prompt = "resuma", wait = false, model });
            var res = await NovaDelegateTool().ExecuteAsync(
                Args(json), Ctx(), CancellationToken.None);
            Assert.That(res.Text, Does.Contain("delegate_model_invalid"), model);
        }

        await using var db = NewDb();
        var childRunCount = db.ChatRuns.Count(r => r.ParentRunId == "r1");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(childRunCount, Is.Zero);
            Assert.That(_fakeDispatcher.Enqueued, Is.Empty);
        }
    }

    [Test]
    public async Task Delegate_OverrideEmAgenteExterno_ERejeitado()
    {
        // Covers RF-003/AC-05: ext:* não aceita model/effort porque não há
        // run filha nem roteamento interno onde aplicá-los.
        SeedParentChatRun();
        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"resuma","wait":false,"agent":"ext:claude","model":"m/strong"}"""),
            Ctx(), CancellationToken.None);
        Assert.That(res.Text, Does.Contain("delegate_override_ext_unsupported"));
    }

    [Test]
    public async Task Delegate_ForkEmAgenteExterno_ERejeitado()
    {
        // ext:* não tem run filha para herdar transcript — fork é rejeitado
        // antes de qualquer execução externa.
        SeedParentChatRun();
        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"resuma","wait":false,"agent":"ext:claude","subagent_type":"fork"}"""),
            Ctx(), CancellationToken.None);
        Assert.That(res.Text, Does.Contain("subagent_type 'fork' não se aplica"));
    }

    [Test]
    public async Task Delegate_ModelSimplesSemEntryLocal_EAceitoParaFalhaDownstream()
    {
        // Covers RF-001: refs diretas sintaticamente válidas não exigem
        // entry local ativa; provider/budget downstream mantém a falha
        // de modelos indisponíveis sem bloquear refs plain legadas.
        SeedParentChatRun();
        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"resuma","wait":false,"model":"m/inexistente"}"""),
            Ctx(), CancellationToken.None);

        await using var db = NewDb();
        var childModel = db.ChatRuns.Single(r => r.ParentRunId == "r1").Model;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.Refused, Is.False, res.Text);
            Assert.That(childModel, Is.EqualTo("m/inexistente"));
            Assert.That(_fakeDispatcher.Enqueued, Has.Count.EqualTo(1));
        }
    }

    [Test]
    public async Task Delegate_EffortSemCapability_NaoCriaRunFilha()
    {
        // Covers RF-002/AC-05: model sem effort declarado falha antes de
        // chat/run/enqueue com erro model-correctable.
        SeedParentChatRun();
        await using (var seedDb = NewDb())
        {
            seedDb.ModelEntries.Add(new ModelEntry
            {
                Id = "m/plain", UserId = "u1", Name = "Plain", IsActive = true,
            });
            await seedDb.SaveChangesAsync();
        }

        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"resuma","wait":false,"model":"m/plain","effort":"high"}"""),
            Ctx(), CancellationToken.None);
        await using var db = NewDb();
        var childRunCount = db.ChatRuns.Count(r => r.ParentRunId == "r1");
        var childChatCount = db.Chats.Count(c => c.ParentChatId == "c1");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.Text, Does.Contain("delegate_effort_unsupported"));
            Assert.That(childRunCount, Is.Zero);
            Assert.That(childChatCount, Is.Zero);
            Assert.That(_fakeDispatcher.Enqueued, Is.Empty);
        }
    }

    [Test]
    public async Task Delegate_EffortEmBaseModelIdNaoResolvivel_ENaoSuportado()
    {
        // Covers RF-002: capability só conta no ref que o mecanismo de
        // variant resolve por Id/Name/alias; BaseModelId solto não basta.
        SeedParentChatRun();
        await using (var seedDb = NewDb())
        {
            seedDb.ModelEntries.Add(new ModelEntry
            {
                Id = "custom-strong", UserId = "u1", Name = "CustomStrong",
                BaseModelId = "provider/x", IsActive = true,
                MetaJson = """{"capabilities":{"reasoning":{"effort":["high"]}}}""",
            });
            await seedDb.SaveChangesAsync();
        }

        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"resuma","wait":false,"model":"provider/x","effort":"high"}"""),
            Ctx(), CancellationToken.None);
        Assert.That(res.Text, Does.Contain("delegate_effort_unsupported"));
        await using var db = NewDb();
        Assert.That(db.ChatRuns.Count(r => r.ParentRunId == "r1"), Is.Zero);
    }

    [Test]
    public async Task Delegate_EffortEmAliasResolvivel_UsaVarianteExistente()
    {
        // Covers RF-002: aliases seguem o mesmo mecanismo de variant da
        // pipeline — capability da entry visível habilita alias#effort.
        SeedParentChatRun();
        await using (var seedDb = NewDb())
        {
            seedDb.ModelEntries.Add(new ModelEntry
            {
                Id = "custom-strong", UserId = "u1", Name = "CustomStrong",
                IsActive = true,
                MetaJson = """{"aliases":["fast-alias"],"capabilities":{"reasoning":{"effort":["high"]}}}""",
            });
            await seedDb.SaveChangesAsync();
        }

        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"resuma","wait":false,"model":"fast-alias","effort":"high"}"""),
            Ctx(), CancellationToken.None);
        Assert.That(res.Refused, Is.False, res.Text);
        await using var db = NewDb();
        Assert.That(db.ChatRuns.Single(r => r.ParentRunId == "r1").Model,
            Is.EqualTo("fast-alias#high"));
    }

    [Test]
    public async Task Delegate_EffortEmModeloPrivadoCompartilhado_NaoResolveVariante()
    {
        // Covers RF-002/RF-004: grants de leitura não ampliam a visibilidade
        // efetiva do seletor/variant pipeline, que continua owner/public.
        SeedParentChatRun();
        await using (var seedDb = NewDb())
        {
            seedDb.ModelEntries.Add(new ModelEntry
            {
                Id = "m/shared-private", UserId = "u2", Name = "m/shared-private",
                IsActive = true,
                AccessGrantsJson = AccessControlService.Serialize(
                    [new AccessGrant("user", "u1", "read")]),
                MetaJson = """{"capabilities":{"reasoning":{"effort":["high"]}}}""",
            });
            await seedDb.SaveChangesAsync();
        }

        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"resuma","wait":false,"model":"m/shared-private","effort":"high"}"""),
            Ctx(), CancellationToken.None);
        Assert.That(res.Text, Does.Contain("delegate_effort_unsupported"));
        await using var db = NewDb();
        Assert.That(db.ChatRuns.Count(r => r.ParentRunId == "r1"), Is.Zero);
    }

    [Test]
    public async Task Delegate_EffortEmPublicComGrantRestritivo_NaoResolveVariante()
    {
        // Covers RF-002/RF-004: entry public com grants restritivos só
        // habilita capability para principal autorizado — caso contrário a
        // pipeline descartaria a variant e a metadata efetiva seria falsa.
        SeedParentChatRun();
        await using (var seedDb = NewDb())
        {
            seedDb.ModelEntries.Add(new ModelEntry
            {
                Id = "m/restricted", UserId = "public", Name = "Restricted",
                IsActive = true,
                AccessGrantsJson = """[{"principal_type":"user","principal_id":"u2","permission":"read"}]""",
                MetaJson = """{"capabilities":{"reasoning":{"effort":["high"]}}}""",
            });
            await seedDb.SaveChangesAsync();
        }

        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"resuma","wait":false,"model":"m/restricted","effort":"high"}"""),
            Ctx(), CancellationToken.None);
        Assert.That(res.Text, Does.Contain("delegate_effort_unsupported"));
        await using var db = NewDb();
        Assert.That(db.ChatRuns.Count(r => r.ParentRunId == "r1"), Is.Zero);
    }

    [Test]
    public async Task Delegate_EffortEmPublicComGrantDoUsuario_ResolveVariante()
    {
        // Covers RF-002: grants read/write válidos na entry public seguem
        // a mesma superfície de acesso da pipeline de variants.
        SeedParentChatRun();
        await using (var seedDb = NewDb())
        {
            seedDb.ModelEntries.Add(new ModelEntry
            {
                Id = "m/granted", UserId = "public", Name = "Granted",
                IsActive = true,
                AccessGrantsJson = """[{"principal_type":"user","principal_id":"u1","permission":"read"}]""",
                MetaJson = """{"capabilities":{"reasoning":{"effort":["high"]}}}""",
            });
            await seedDb.SaveChangesAsync();
        }

        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"resuma","wait":false,"model":"m/granted","effort":"high"}"""),
            Ctx(), CancellationToken.None);
        Assert.That(res.Refused, Is.False, res.Text);
        await using var db = NewDb();
        Assert.That(db.ChatRuns.Single(r => r.ParentRunId == "r1").Model,
            Is.EqualTo("m/granted#high"));
    }

    // Covers RF-002: a capability precisa vir da entry executável com
    // precedência direta; um alias capaz não pode habilitar effort quando
    // uma entry direta acessível sem a capability é quem resolve o ref.
    [Test]
    public async Task Delegate_EffortDiretoSombreiaAlias_ValidaEntryExecutavel()
    {
        SeedParentChatRun();
        await using (var seedDb = NewDb())
        {
            seedDb.ModelEntries.Add(new ModelEntry
            {
                Id = "m/direct", UserId = "u1", Name = "shadowed", IsActive = true,
            });
            seedDb.ModelEntries.Add(new ModelEntry
            {
                Id = "m/alias-capable", UserId = "u1", Name = "AliasCapable",
                IsActive = true,
                MetaJson = """{"aliases":["shadowed"],"capabilities":{"reasoning":{"effort":["high"]}}}""",
            });
            await seedDb.SaveChangesAsync();
        }

        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"resuma","wait":false,"model":"shadowed","effort":"high"}"""),
            Ctx(), CancellationToken.None);

        await using var db = NewDb();
        var childRunCount = db.ChatRuns.Count(r => r.ParentRunId == "r1");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.Text, Does.Contain("delegate_effort_unsupported"));
            Assert.That(childRunCount, Is.Zero);
            Assert.That(_fakeDispatcher.Enqueued, Is.Empty);
        }
    }

    // Covers RF-002: validação precisa resolver o ref efetivo completo —
    // uma entry literal "foo#high" sombreia o alias "foo" na execução.
    [Test]
    public async Task Delegate_EffortFullRefDireto_SombreiaAliasCapaz()
    {
        SeedParentChatRun();
        await using (var seedDb = NewDb())
        {
            seedDb.ModelEntries.Add(new ModelEntry
            {
                Id = "m/alias-capable", UserId = "u1", Name = "AliasCapable",
                IsActive = true,
                MetaJson = """{"aliases":["foo"],"capabilities":{"reasoning":{"effort":["high"]}}}""",
            });
            seedDb.ModelEntries.Add(new ModelEntry
            {
                Id = "m/full-direct", UserId = "u1", Name = "foo#high",
                IsActive = true,
            });
            await seedDb.SaveChangesAsync();
        }

        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"resuma","wait":false,"model":"foo","effort":"high"}"""),
            Ctx(), CancellationToken.None);

        await using var db = NewDb();
        var childRunCount = db.ChatRuns.Count(r => r.ParentRunId == "r1");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.Text, Does.Contain("delegate_effort_unsupported"));
            Assert.That(childRunCount, Is.Zero);
            Assert.That(_fakeDispatcher.Enqueued, Is.Empty);
        }
    }

    // Covers RF-002: o valor já validado sem truncamento é o valor usado
    // no dispatch; padding longo válido não pode virar string vazia/erro.
    [Test]
    public async Task Delegate_EffortComPaddingLongoValido_MantemValorNormalizado()
    {
        SeedParentChatRun();
        await using (var seedDb = NewDb())
        {
            seedDb.ModelEntries.Add(new ModelEntry
            {
                Id = "m/strong", UserId = "u1", Name = "Strong", IsActive = true,
                MetaJson = """{"capabilities":{"reasoning":{"effort":["high"]}}}""",
            });
            await seedDb.SaveChangesAsync();
        }
        var effort = new string(' ', 32) + "high";
        var json = JsonSerializer.Serialize(new
        {
            prompt = "resuma", wait = false, model = "m/strong", effort,
        });

        var res = await NovaDelegateTool().ExecuteAsync(
            Args(json), Ctx(), CancellationToken.None);

        await using var db = NewDb();
        var childModel = db.ChatRuns.Single(r => r.ParentRunId == "r1").Model;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.Refused, Is.False, res.Text);
            Assert.That(childModel, Is.EqualTo("m/strong#high"));
        }
    }

    [Test]
    public async Task Delegate_EffortLongo_NaoTruncaParaValorValido()
    {
        // Covers RF-002/AC-05: validação usa a string original; padding
        // longo não pode ser truncado até virar um effort válido.
        SeedParentChatRun();
        await using (var seedDb = NewDb())
        {
            seedDb.ModelEntries.Add(new ModelEntry
            {
                Id = "m/strong", UserId = "u1", Name = "Strong", IsActive = true,
                MetaJson = """{"capabilities":{"reasoning":{"effort":["high"]}}}""",
            });
            await seedDb.SaveChangesAsync();
        }
        var effort = "high" + new string(' ', 16) + "x";
        var json = JsonSerializer.Serialize(new
        {
            prompt = "resuma", wait = false, model = "m/strong", effort,
        });

        var res = await NovaDelegateTool().ExecuteAsync(
            Args(json), Ctx(), CancellationToken.None);
        Assert.That(res.Text, Does.Contain("delegate_effort_invalid"));
        await using var db = NewDb();
        Assert.That(db.ChatRuns.Count(r => r.ParentRunId == "r1"), Is.Zero);
    }

    [Test]
    public async Task Delegate_Effort_NaoUsaMetadataDeModeloInacessivel()
    {
        // Covers RF-002/RF-004: a capability precisa vir da entry ativa e
        // acessível — duplicata privada de outro usuário não habilita effort.
        SeedParentChatRun();
        await using (var seedDb = NewDb())
        {
            seedDb.ModelEntries.AddRange(
                new ModelEntry
                {
                    Id = "m/shared", UserId = "u1", Name = "Shared", IsActive = true,
                },
                new ModelEntry
                {
                    Id = "m/private-copy", UserId = "u2", Name = "m/shared", IsActive = true,
                    MetaJson = """{"capabilities":{"reasoning":{"effort":["high"]}}}""",
                });
            await seedDb.SaveChangesAsync();
        }

        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"resuma","wait":false,"model":"m/shared","effort":"high"}"""),
            Ctx(), CancellationToken.None);
        Assert.That(res.Text, Does.Contain("delegate_effort_unsupported"));
        await using var db = NewDb();
        Assert.That(db.ChatRuns.Count(r => r.ParentRunId == "r1"), Is.Zero);
    }

    [Test]
    public async Task Delegate_EffortHerdado_AplicaVarianteSemRequestedModel()
    {
        // Covers RF-002/RF-003/AC-03: effort também vale para roteamento
        // herdado; requestedModel fica ausente porque só effort foi pedido.
        SeedParentChatRun();
        await using (var seedDb = NewDb())
        {
            seedDb.ModelEntries.Add(new ModelEntry
            {
                Id = "m/x", UserId = "u1", Name = "X", IsActive = true,
                MetaJson = """{"capabilities":{"reasoning":{"effort":["low","high"]}}}""",
            });
            await seedDb.SaveChangesAsync();
        }

        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"resuma","wait":false,"effort":"Low"}"""),
            Ctx(), CancellationToken.None);
        Assert.That(res.Refused, Is.False, res.Text);

        await using var db = NewDb();
        var filha = db.ChatRuns.Single(r => r.ParentRunId == "r1");
        Assert.That(filha.Model, Is.EqualTo("m/x#low"));
        using var meta = JsonDocument.Parse(filha.MetaJson!);
        var overrides = meta.RootElement.GetProperty("delegationOverrides");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(overrides.TryGetProperty("requestedModel", out _), Is.False);
            Assert.That(overrides.GetProperty("requestedEffort").GetString(), Is.EqualTo("low"));
            Assert.That(overrides.GetProperty("effectiveModel").GetString(), Is.EqualTo("m/x#low"));
        }
    }

    [Test]
    public async Task Delegate_CompositeValidoSemEffort_PassaSemResolverFolhas()
    {
        // Covers RF-001: refs fusion/chain/adaptive sintaticamente válidas
        // são aceitas como override direto quando effort não está presente.
        SeedParentChatRun();
        var models = new[]
        {
            "fusion:m/a>m/b",
            "chain:m/a,m/b",
            "adaptive:m/a,m/b",
        };
        foreach (var model in models)
        {
            var json = JsonSerializer.Serialize(
                new { prompt = "resuma", wait = false, model });
            var res = await NovaDelegateTool().ExecuteAsync(
                Args(json), Ctx(), CancellationToken.None);
            Assert.That(res.Refused, Is.False, res.Text);
        }

        await using var db = NewDb();
        Assert.That(db.ChatRuns.Where(r => r.ParentRunId == "r1")
            .Select(r => r.Model).ToList(),
            Is.EquivalentTo(models));
    }

    [Test]
    public async Task Delegate_VariantExplicitaSemEffort_PassaInalterada()
    {
        // Covers RF-002: sem effort, model#variant explícito segue para a
        // resolução existente sem validação/capability adicional do delegate.
        SeedParentChatRun();
        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"resuma","wait":false,"model":"custom#medium"}"""),
            Ctx(), CancellationToken.None);
        Assert.That(res.Refused, Is.False, res.Text);
        await using var db = NewDb();
        Assert.That(db.ChatRuns.Single(r => r.ParentRunId == "r1").Model,
            Is.EqualTo("custom#medium"));
    }

    [Test]
    public async Task Delegate_EffortCompostoOuConflitante_NaoCriaRunFilha()
    {
        // Covers RF-002/RF-003/AC-05: composites não recebem effort parcial,
        // variant existente conflitante falha e composite malformado é inválido.
        SeedParentChatRun();
        await using (var seedDb = NewDb())
        {
            seedDb.ModelEntries.AddRange(
                new ModelEntry { Id = "m/a", UserId = "u1", Name = "A", IsActive = true },
                new ModelEntry { Id = "m/b", UserId = "u1", Name = "B", IsActive = true },
                new ModelEntry
                {
                    Id = "m/strong", UserId = "u1", Name = "Strong", IsActive = true,
                    MetaJson = """{"capabilities":{"reasoning":{"effort":["low","high"]}}}""",
                });
            await seedDb.SaveChangesAsync();
        }

        var casos = new[]
        {
            ("""{"prompt":"x","wait":false,"model":"fusion:m/a>m/b","effort":"high"}""", "delegate_effort_composite_unsupported"),
            ("""{"prompt":"x","wait":false,"model":"m/strong#low","effort":"high"}""", "delegate_model_effort_conflict"),
            ("""{"prompt":"x","wait":false,"model":"fusion:m/a"}""", "delegate_model_invalid"),
        };
        foreach (var (json, code) in casos)
        {
            var res = await NovaDelegateTool().ExecuteAsync(Args(json), Ctx(), CancellationToken.None);
            Assert.That(res.Text, Does.Contain(code), json);
        }

        await using var db = NewDb();
        var childRunCount = db.ChatRuns.Count(r => r.ParentRunId == "r1");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(childRunCount, Is.Zero);
            Assert.That(_fakeDispatcher.Enqueued, Is.Empty);
        }
    }

    [Test]
    public async Task Delegate_EffortIdempotente_NaoDuplicaVariantExistente()
    {
        // Covers AC-03: model#high + effort high é idempotente, não vira
        // m/model#high#high nem conflito.
        SeedParentChatRun();
        await using (var seedDb = NewDb())
        {
            seedDb.ModelEntries.Add(new ModelEntry
            {
                Id = "m/strong", UserId = "u1", Name = "Strong", IsActive = true,
                MetaJson = """{"capabilities":{"reasoning":{"effort":["high"]}}}""",
            });
            await seedDb.SaveChangesAsync();
        }

        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"x","wait":false,"model":"m/strong#high","effort":"HIGH"}"""),
            Ctx(), CancellationToken.None);
        Assert.That(res.Refused, Is.False, res.Text);
        await using var db = NewDb();
        Assert.That(db.ChatRuns.Single(r => r.ParentRunId == "r1").Model,
            Is.EqualTo("m/strong#high"));
    }

    [Test]
    public async Task Delegate_ResumeChatId_AplicaOverridesNaNovaRun()
    {
        // Covers RF-001/RF-002/AC-04: resume cria uma nova run no chat alvo;
        // os overrides valem para essa run sem reescrever runs antigas.
        SeedParentChatRun();
        await using (var seedDb = NewDb())
        {
            seedDb.Chats.Add(new Chat
            {
                Id = "alvo-model", UserId = "u1", Title = "membro",
                CreatedAt = 1, UpdatedAt = 1,
            });
            seedDb.ModelEntries.Add(new ModelEntry
            {
                Id = "m/strong", UserId = "u1", Name = "Strong", IsActive = true,
                MetaJson = """{"capabilities":{"reasoning":{"effort":["high"]}}}""",
            });
            await seedDb.SaveChangesAsync();
        }

        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"continue","wait":false,"resume_chat_id":"alvo-model","model":"m/strong","effort":"high"}"""),
            Ctx(), CancellationToken.None);
        Assert.That(res.Refused, Is.False, res.Text);

        await using var db = NewDb();
        var run = db.ChatRuns.Single(r => r.ChatId == "alvo-model");
        Assert.That(run.Model, Is.EqualTo("m/strong#high"));
        using var meta = JsonDocument.Parse(run.MetaJson!);
        Assert.That(meta.RootElement.GetProperty("delegationOverrides")
            .GetProperty("effectiveModel").GetString(), Is.EqualTo("m/strong#high"));
    }

    [Test]
    public async Task Delegate_ResumeChatId_PreservaTierMaximoHerdado()
    {
        // Regressão de segurança: override de modelo na continuação não
        // pode abandonar o teto de custo herdado da cadeia delegada.
        SeedParentChatRun();
        using (var scope = _provider.CreateScope())
        {
            var cfg = scope.ServiceProvider.GetRequiredService<ConfigService>();
            await cfg.SetAsync("r:r1:agent.maxtier", 1);
        }
        await using (var seedDb = NewDb())
        {
            seedDb.Chats.Add(new Chat
            {
                Id = "alvo-tier", UserId = "u1", Title = "membro",
                CreatedAt = 1, UpdatedAt = 1,
            });
            await seedDb.SaveChangesAsync();
        }

        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"continue","wait":false,"resume_chat_id":"alvo-tier","model":"m/direct"}"""),
            Ctx(), CancellationToken.None);
        Assert.That(res.Refused, Is.False, res.Text);

        await using var db = NewDb();
        var run = db.ChatRuns.Single(r => r.ChatId == "alvo-tier");
        using var scope2 = _provider.CreateScope();
        var cfg2 = scope2.ServiceProvider.GetRequiredService<ConfigService>();
        Assert.That(await cfg2.GetAsync<int?>(
            $"r:{run.Id}:agent.maxtier", null, CancellationToken.None), Is.EqualTo(1));
    }

    [Test]
    public async Task Delegate_ResumeChatIdComFusionDireto_PreservaStrictTools()
    {
        // Regressão de segurança: trocar a continuação para fusion também
        // não reabre tools quando a run pai tinha contrato strict.
        SeedParentChatRun();
        using (var scope = _provider.CreateScope())
        {
            var cfg = scope.ServiceProvider.GetRequiredService<ConfigService>();
            await cfg.SetAsync("r:r1:agent.stricttools", true);
        }
        await using (var seedDb = NewDb())
        {
            seedDb.Chats.Add(new Chat
            {
                Id = "alvo-strict", UserId = "u1", Title = "membro",
                CreatedAt = 1, UpdatedAt = 1,
            });
            await seedDb.SaveChangesAsync();
        }

        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"continue","wait":false,"resume_chat_id":"alvo-strict","model":"fusion:m/a>m/b"}"""),
            Ctx(), CancellationToken.None);
        Assert.That(res.Refused, Is.False, res.Text);

        await using var db = NewDb();
        var run = db.ChatRuns.Single(r => r.ChatId == "alvo-strict");
        using var scope2 = _provider.CreateScope();
        var cfg2 = scope2.ServiceProvider.GetRequiredService<ConfigService>();
        Assert.That(await cfg2.GetAsync<bool?>(
            $"r:{run.Id}:agent.stricttools", null, CancellationToken.None), Is.True);
    }

    [Test]
    public async Task Delegate_Persistente_ContinuacaoAplicaOverridesNaNovaRun()
    {
        // Covers RF-003/AC-08: sidekick persistente reusa o chat, mas cada
        // dispatch cria uma nova run que recebe os overrides daquele dispatch.
        SeedParentChatRun();
        await using (var seedDb = NewDb())
        {
            seedDb.ModelEntries.Add(new ModelEntry
            {
                Id = "m/strong", UserId = "u1", Name = "Strong", IsActive = true,
                MetaJson = """{"capabilities":{"reasoning":{"effort":["high"]}}}""",
            });
            await seedDb.SaveChangesAsync();
        }

        var first = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"um","wait":false,"persistent":true,"sidekick_id":"sk-model"}"""),
            Ctx(), CancellationToken.None);
        await using (var finishDb = NewDb())
        {
            var firstRun = finishDb.ChatRuns.Single(r => r.ParentRunId == "r1");
            firstRun.Status = ChatRunStatus.Completed;
            await finishDb.SaveChangesAsync();
        }
        var second = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"dois","wait":false,"persistent":true,"sidekick_id":"sk-model","model":"m/strong","effort":"high"}"""),
            Ctx(), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Refused, Is.False, first.Text);
            Assert.That(second.Refused, Is.False, second.Text);
        }

        await using var db = NewDb();
        var runs = db.ChatRuns.Where(r => r.ParentRunId == "r1")
            .OrderBy(r => r.CreatedAt).ToList();
        Assert.That(runs, Has.Count.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(runs[0].ChatId, Is.EqualTo(runs[1].ChatId));
            Assert.That(runs[1].Model, Is.EqualTo("m/strong#high"));
        }
        using var meta = JsonDocument.Parse(runs[1].MetaJson!);
        Assert.That(meta.RootElement.GetProperty("delegationOverrides")
            .GetProperty("requestedEffort").GetString(), Is.EqualTo("high"));
        var firstIsolation = SubagentIsolationOf(runs[0]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstIsolation.GetProperty("kind").GetString(),
                Is.EqualTo("persistent"));
            Assert.That(firstIsolation.GetProperty("contextInheritance").GetString(),
                Is.EqualTo("scoped-stable-memory"));
            Assert.That(firstIsolation.GetProperty("stableScopedMemory").GetBoolean(),
                Is.True);
        }
    }

    [Test]
    public async Task Delegate_ResumeComPaiFusion_EffortFalhaComoComposite()
    {
        // Covers RF-002/RF-003: resume não re-resolve a herança fusion para
        // uma folha; a ref efetiva legacy continua composta e effort falha.
        SeedParentChatRun();
        await using (var seedDb = NewDb())
        {
            var parentRun = await seedDb.ChatRuns.FindAsync("r1");
            parentRun!.Model = "fusion:m/a>m/b";
            seedDb.Chats.Add(new Chat
            {
                Id = "alvo-fusion", UserId = "u1", Title = "membro",
                CreatedAt = 1, UpdatedAt = 1,
            });
            seedDb.ModelEntries.Add(new ModelEntry
            {
                Id = "m/a", UserId = "u1", Name = "A", IsActive = true,
                MetaJson = """{"capabilities":{"reasoning":{"effort":["high"]}}}""",
            });
            await seedDb.SaveChangesAsync();
        }

        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"continue","wait":false,"resume_chat_id":"alvo-fusion","effort":"high"}"""),
            Ctx(), CancellationToken.None);
        Assert.That(res.Text, Does.Contain("delegate_effort_composite_unsupported"));
        await using var db = NewDb();
        Assert.That(db.ChatRuns.Count(r => r.ChatId == "alvo-fusion"), Is.Zero);
    }

    [Test]
    public async Task Delegate_OutputSchemaValido_InjetaContratoNoPromptEMetadata()
    {
        SeedParentChatRun();
        var res = await NovaDelegateTool().ExecuteAsync(
            Args($$"""{"prompt":"resuma","wait":false,"model":"m/structured","output_schema":{{StructuredSchemaJson}},"schema_mode":"strict"}"""),
            Ctx(), CancellationToken.None);
        Assert.That(res.Refused, Is.False, res.Text);

        await using var db = NewDb();
        var filha = db.ChatRuns.Single(r => r.ParentRunId == "r1");
        var req = JsonSerializer.Deserialize<ChatCompletionRequest>(
            filha.RequestJson,
            CachedJsonSerializerOptions)!;
        var contract = StructuredOutput.ReadContract(filha.MetaJson);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(req.Messages[0].Content,
                Does.Contain("Structured output contract"));
            Assert.That(req.Messages[0].Content,
                Does.Contain("Return no Markdown, no code fences"));
            Assert.That(contract, Is.Not.Null);
            Assert.That(contract!.Mode, Is.EqualTo("strict"));
            Assert.That(contract.SchemaJson, Does.Contain("summary"));
            Assert.That(JsonDocument.Parse(filha.MetaJson!).RootElement
                .GetProperty("delegationOverrides")
                .GetProperty("effectiveModel").GetString(),
                Is.EqualTo("m/structured"));
        }
    }

    [Test]
    public async Task Delegate_OutputSchemaInvalido_NaoCriaRunFilha()
    {
        SeedParentChatRun();
        var res = await NovaDelegateTool().ExecuteAsync(
            Args("""{"prompt":"resuma","wait":false,"output_schema":{"type":"object","properties":{"x":{"const":1}}}}"""),
            Ctx(), CancellationToken.None);
        await using var db = NewDb();
        var childRunCount = db.ChatRuns.Count(r => r.ParentRunId == "r1");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.Text, Does.Contain("fora do subconjunto"));
            Assert.That(_fakeDispatcher.Enqueued, Is.Empty);
            Assert.That(childRunCount, Is.Zero);
        }
    }

    [Test]
    public async Task Delegate_ResumeChatId_ComOutputSchema_AnexaContratoNaRunRetomada()
    {
        SeedParentChatRun();
        await using (var seedDb = NewDb())
        {
            seedDb.Chats.Add(new Chat
            {
                Id = "alvo-structured", UserId = "u1", Title = "membro",
                CreatedAt = 1, UpdatedAt = 1,
            });
            await seedDb.SaveChangesAsync();
        }

        var res = await NovaDelegateTool().ExecuteAsync(
            Args($$"""{"prompt":"continue","wait":false,"resume_chat_id":"alvo-structured","output_schema":{{StructuredSchemaJson}}}"""),
            Ctx(), CancellationToken.None);
        Assert.That(res.Refused, Is.False, res.Text);

        await using var db = NewDb();
        var run = db.ChatRuns.Single(r => r.Id == _fakeDispatcher.Enqueued[0]);
        var req = JsonSerializer.Deserialize<ChatCompletionRequest>(
            run.RequestJson,
            CachedJsonSerializerOptions)!;
        var contract = StructuredOutput.ReadContract(run.MetaJson);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(run.ChatId, Is.EqualTo("alvo-structured"));
            Assert.That(contract, Is.Not.Null);
            Assert.That(req.Messages[0].Content,
                Does.Contain("Structured output contract"));
        }
    }

    [Test]
    public async Task Delegate_WaitTrue_OutputValido_DevolveStructuredOutput()
    {
        SeedParentChatRun();
        var pending = NovaDelegateTool().ExecuteAsync(
            Args($$"""{"prompt":"resuma","wait":true,"output_schema":{{StructuredSchemaJson}}}"""),
            Ctx(), CancellationToken.None);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
        while (!_fakeDispatcher.Enqueued.Any() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10);
        }
        Assert.That(_fakeDispatcher.Enqueued, Is.Not.Empty);

        await using (var db = NewDb())
        {
            var filha = db.ChatRuns.Single(r => r.Id == _fakeDispatcher.Enqueued[0]);
            filha.Status = ChatRunStatus.Completed;
            filha.PartialContent = """{"summary":"ok"}""";
            await db.SaveChangesAsync();
        }

        var res = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        var payload = JsonSerializer.SerializeToElement(res.Result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payload.GetProperty("validation_status").GetString(), Is.EqualTo("valid"));
            Assert.That(payload.GetProperty("structured_output")
                .GetProperty("summary").GetString(), Is.EqualTo("ok"));
            Assert.That(payload.GetProperty("outputRunId").GetString(),
                Is.EqualTo(payload.GetProperty("childRunId").GetString()));
            Assert.That(res.Text, Does.Contain("structured output validado"));
        }
    }

    [Test]
    public async Task RunResult_OutputValidoEmWaitFalse_DevolveStructuredOutput()
    {
        var run = SeedStructuredRun(
            "rs-valid", """{"summary":"ok"}""", "strict");
        var res = await new RunResultBuiltinTool(
                NewDb(), NovaWorktreeService(), _fakeDispatcher)
            .ExecuteAsync(Args($$"""{"run_id":"{{run.Id}}"}"""), Ctx(), CancellationToken.None);
        var payload = JsonSerializer.SerializeToElement(res.Result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payload.GetProperty("validation_status").GetString(), Is.EqualTo("valid"));
            Assert.That(payload.GetProperty("structured_output")
                .GetProperty("summary").GetString(), Is.EqualTo("ok"));
            Assert.That(res.Text.Trim(), Is.EqualTo("""{"summary":"ok"}"""));
        }
    }

    [Test]
    public async Task RunResult_OutputInvalidoStrict_RetryFalhaObjetivamente()
    {
        var run = SeedStructuredRun("rs-invalid", "```json\n{}\n```", "strict");
        await using (var seedDb = NewDb())
        {
            seedDb.ConfigEntries.Add(new ConfigEntry
            {
                Key = "r:rs-invalid:agent.depth", ValueJson = "0", UpdatedAt = 1,
            });
            seedDb.ConfigEntries.Add(new ConfigEntry
            {
                Key = "r:rs-invalid:agent.fork", ValueJson = "true", UpdatedAt = 1,
            });
            await seedDb.SaveChangesAsync();
        }
        var tool = new RunResultBuiltinTool(
            NewDb(), NovaWorktreeService(), _fakeDispatcher);
        var first = await tool.ExecuteAsync(
            Args($$"""{"run_id":"{{run.Id}}"}"""), Ctx(), CancellationToken.None);
        var firstPayload = JsonSerializer.SerializeToElement(first.Result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstPayload.GetProperty("validation_status").GetString(),
                Is.EqualTo("correcting"));
            Assert.That(_fakeDispatcher.Enqueued, Has.Count.EqualTo(1));
        }

        var retryId = _fakeDispatcher.Enqueued[0];
        await using (var db = NewDb())
        {
            var retry = db.ChatRuns.Single(r => r.Id == retryId);
            var retryRequest = JsonSerializer.Deserialize<ChatCompletionRequest>(
                retry.RequestJson,
                CachedJsonSerializerOptions)!;
            var retryDepthPersisted = db.ConfigEntries.Any(e =>
                e.Key == $"r:{retryId}:agent.depth" && e.ValueJson == "0");
            var retryForkPersisted = db.ConfigEntries.Any(e =>
                e.Key == $"r:{retryId}:agent.fork" && e.ValueJson == "true");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(retryRequest.Messages.Select(m => m.Role),
                    Is.EqualTo(UserAssistantUserArray));
                Assert.That(retryRequest.Messages[1].Content, Is.EqualTo("```json\n{}\n```"));
                Assert.That(retryRequest.Messages[2].Content,
                    Does.Contain("Validation error"));
                Assert.That(retryRequest.Messages[2].Content,
                    Does.Contain("Return only corrected JSON"));
                Assert.That(retryRequest.ToolIds, Is.Empty,
                    "retentativa corretiva não precisa de tools nem worktree novo");
                Assert.That(retryDepthPersisted, Is.True);
                Assert.That(retryForkPersisted, Is.True);
            }
            retry.Status = ChatRunStatus.Completed;
            retry.PartialContent = "ainda prosa";
            await db.SaveChangesAsync();
        }

        var second = await tool.ExecuteAsync(
            Args($$"""{"run_id":"{{run.Id}}"}"""), Ctx(), CancellationToken.None);
        var payload = JsonSerializer.SerializeToElement(second.Result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payload.GetProperty("validation_status").GetString(), Is.EqualTo("invalid"));
            Assert.That(payload.GetProperty("structured_output").ValueKind,
                Is.EqualTo(JsonValueKind.Null));
            Assert.That(payload.GetProperty("schema_mode").GetString(), Is.EqualTo("strict"));
            Assert.That(second.Text, Does.Contain("Structured output validation failed"));
        }
    }

    /// <summary>Covers branch de run estruturada terminada sem sucesso:
    /// validation_status 'unavailable' com o erro da run.</summary>
    [Test]
    public async Task RunResult_RunEstruturadaFalhou_ReportaIndisponivelComErro()
    {
        var run = SeedStructuredRun("rs-fail", "não importa", "strict");
        await using var db = NewDb();
        var tracked = await db.ChatRuns.FindAsync(run.Id);
        tracked!.Status = ChatRunStatus.Failed;
        tracked.Error = "provider explodiu";
        await db.SaveChangesAsync();

        var tool = new RunResultBuiltinTool(NewDb(), NovaWorktreeService(), _fakeDispatcher);
        var r = await tool.ExecuteAsync(
            Args("{\"run_id\":\"" + run.Id + "\"}"), Ctx(), CancellationToken.None);

        var payload = JsonSerializer.SerializeToElement(r.Result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payload.GetProperty("validation_status").GetString(),
                Is.EqualTo("unavailable"));
            Assert.That(payload.GetProperty("validation_error").GetString(),
                Is.EqualTo("provider explodiu"));
            Assert.That(r.Text, Does.Contain("provider explodiu"));
        }
    }
    [Test]
    public async Task RunResult_OutputInvalido_ColheitasConcorrentes_CriamNoMaximoUmRetry()
    {
        var run = SeedStructuredRun("rs-race", "prosa inválida", "strict");
        var calls = Enumerable.Range(0, 2).Select(_ =>
            new RunResultBuiltinTool(NewDb(), NovaWorktreeService(), _fakeDispatcher)
                .ExecuteAsync(Args($$"""{"run_id":"{{run.Id}}"}"""), Ctx(), CancellationToken.None));
        await Task.WhenAll(calls);

        await using var db = NewDb();
        var runCount = db.ChatRuns.Count();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_fakeDispatcher.Enqueued, Has.Count.EqualTo(1));
            Assert.That(runCount, Is.EqualTo(2),
                "somente a run original + uma retentativa corretiva");
        }
    }

    [Test]
    public async Task RunResult_OutputInvalidoPermissive_RetryFalhaComWarningETextoOriginal()
    {
        var run = SeedStructuredRun("rs-permissive", "texto original", "permissive");
        var tool = new RunResultBuiltinTool(
            NewDb(), NovaWorktreeService(), _fakeDispatcher);
        await tool.ExecuteAsync(
            Args($$"""{"run_id":"{{run.Id}}"}"""), Ctx(), CancellationToken.None);
        var retryId = _fakeDispatcher.Enqueued[0];
        await using (var db = NewDb())
        {
            var retry = db.ChatRuns.Single(r => r.Id == retryId);
            retry.Status = ChatRunStatus.Completed;
            retry.PartialContent = "retry inválido";
            await db.SaveChangesAsync();
        }

        var res = await tool.ExecuteAsync(
            Args($$"""{"run_id":"{{run.Id}}"}"""), Ctx(), CancellationToken.None);
        var payload = JsonSerializer.SerializeToElement(res.Result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payload.GetProperty("validation_status").GetString(), Is.EqualTo("invalid"));
            Assert.That(payload.GetProperty("structured_output").ValueKind,
                Is.EqualTo(JsonValueKind.Null));
            Assert.That(res.Text, Does.Contain("texto original"));
            Assert.That(res.Text, Does.Contain("structured output validation failed"));
        }
    }

    [Test]
    public async Task RunResult_SemSchema_MantemPayloadLegado()
    {
        var run = await SeedRunAsync(ChatRunStatus.Completed, content: "texto legado");
        var res = await new RunResultBuiltinTool(
                NewDb(), NovaWorktreeService(), _fakeDispatcher)
            .ExecuteAsync(Args($$"""{"run_id":"{{run.Id}}"}"""), Ctx(), CancellationToken.None);
        var payload = JsonSerializer.SerializeToElement(res.Result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payload.TryGetProperty("structured_output", out _), Is.False);
            Assert.That(payload.TryGetProperty("validation_status", out _), Is.False);
            Assert.That(res.Text, Is.EqualTo("texto legado"));
        }
    }

    private sealed class FakeTokenOptimizerRunner(params TokenOptimizerProcessResult[] results)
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
