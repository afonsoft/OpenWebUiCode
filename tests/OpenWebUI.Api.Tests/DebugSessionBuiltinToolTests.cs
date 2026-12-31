using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Tools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>SPEC-20261204-dap-debugger: lifecycle, protocolo, inspeção e isolamento.</summary>
[TestFixture]
public class DebugSessionBuiltinToolTests
{
    private string _workspace = null!;

    [SetUp]
    public void SetUp()
    {
        _workspace = Path.Join(Path.GetTempPath(), $"dap-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspace);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_workspace, recursive: true); } catch (IOException) { }
    }

    [Test]
    public void ResolveRequestKind_BranchesCobertas()
    {
        // Branch coverage do helper hoistado: explícito válido, inválido
        // (throw), inferência por program e default attach.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(DebugSessionService.ResolveRequestKind(
                new Dictionary<string, JsonElement>
                {
                    ["request"] = JsonDocument.Parse("\"attach\"").RootElement.Clone(),
                }), Is.EqualTo("attach"));
            Assert.That(DebugSessionService.ResolveRequestKind(
                new Dictionary<string, JsonElement>
                {
                    ["program"] = JsonDocument.Parse("\"app\"").RootElement.Clone(),
                }), Is.EqualTo("launch"));
            Assert.That(DebugSessionService.ResolveRequestKind(
                []), Is.EqualTo("attach"));
            Assert.Throws<InvalidOperationException>(() =>
                DebugSessionService.ResolveRequestKind(
                    new Dictionary<string, JsonElement>
                    {
                        ["request"] = JsonDocument.Parse("\"bogus\"").RootElement.Clone(),
                    }));
        }
    }

    [Test]
    public void DebugSession_AmbienteSeguro_NaoUsaTmpPublico()
    {
        var previous = Environment.GetEnvironmentVariable("TMPDIR");
        try
        {
            Environment.SetEnvironmentVariable("TMPDIR", null);
            var method = typeof(DebugSessionBuiltinTool).GetMethod(
                "SafeEnvironment", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.That(method, Is.Not.Null);
            var env = (IReadOnlyDictionary<string, string>)method!.Invoke(null, null)!;
            var tmp = env["TMPDIR"];

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tmp, Is.Not.EqualTo("/tmp"));
                Assert.That(Directory.Exists(tmp), Is.True);
            }
            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(tmp);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(mode.HasFlag(UnixFileMode.GroupWrite), Is.False);
                    Assert.That(mode.HasFlag(UnixFileMode.OtherWrite), Is.False);
                }
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMPDIR", previous);
        }
    }

    [Test]
    public async Task DebugSession_FluxoCompleto_ComAdapterFake()
    {
        // Covers RF-001/RF-003/RF-004/RF-006 + AC-01/03/04/05/10.
        await using var service = new DebugSessionService();
        var tool = new DebugSessionBuiltinTool(service);
        var script = await WriteFakeAdapterAsync();
        var startJson = "{\"action\":\"start\",\"adapterCommand\":"
            + JsonSerializer.Serialize(PythonExecutable())
            + ",\"adapterArgs\":[" + JsonSerializer.Serialize(script)
            + "],\"launch\":{\"program\":\"app.py\"}}";
        var start = await tool.ExecuteAsync(Args(startJson), Ctx(), default);
        Assert.That(start.Refused, Is.False, start.Text);
        var startMeta = Meta(start);
        Assert.That(startMeta.GetProperty("state").GetString(), Is.AnyOf("running", "stopped"));
        await WaitForStateAsync(tool, "stopped");

        var bp = await tool.ExecuteAsync(Args("""{"action":"breakpoints","path":"app.py","lines":[3,7]}"""), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bp.Refused, Is.False, bp.Text);
            Assert.That(JsonSerializer.Serialize(bp.Result), Does.Contain("verified").And.Contain("\"line\":3"));
        }

        var stack = await tool.ExecuteAsync(Args("""{"action":"stack"}"""), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stack.Refused, Is.False, stack.Text);
            Assert.That(JsonSerializer.Serialize(stack.Result), Does.Contain("main").And.Contain("app.py"));
        }

        var vars = await tool.ExecuteAsync(Args("""{"action":"variables","depth":1}"""), Ctx(), default);
        Assert.That(vars.Refused, Is.False, vars.Text);
        var varsJson = JsonSerializer.Serialize(vars.Result);
        Assert.That(varsJson, Does.Contain("token").And.Contain("[REDACTED_SECRET]"));
        Assert.That(varsJson, Does.Not.Contain("sk-debugsecret1234567890"));
        Assert.That(varsJson, Does.Not.Contain("ENDLONGSHOULDNOTAPPEAR"));
        // SPEC-20261227-envelope-producers-migration RF-002: o cap de 4000
        // chars aplicado ao texto do modelo declara truncamento no resultado
        // estruturado — nunca corte silencioso.
        var varsMeta = Meta(vars);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(varsMeta.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(varsMeta.GetProperty("originalOutputChars").GetInt32(), Is.GreaterThan(4_000));
        }

        var eval = await tool.ExecuteAsync(Args("""{"action":"evaluate","expression":"1+1"}"""), Ctx(), default);
        Assert.That(JsonSerializer.Serialize(eval.Result), Does.Contain("\"result\":\"2\""));

        var output = await tool.ExecuteAsync(Args("""{"action":"output"}"""), Ctx(), default);
        var outputJson = JsonSerializer.Serialize(output.Result);
        Assert.That(outputJson, Does.Contain("program started"));
        Assert.That(outputJson, Does.Contain("[REDACTED_SECRET]"));
        Assert.That(outputJson, Does.Not.Contain("sk-debugsecret1234567890"));
        Assert.That(outputJson, Does.Not.Contain("Content-Length"));
        Assert.That(outputJson, Does.Not.Contain("ENDSHOULDNOTAPPEAR"));

        var stop = await tool.ExecuteAsync(Args("""{"action":"stop"}"""), Ctx(), default);
        Assert.That(Meta(stop).GetProperty("state").GetString(), Is.EqualTo("terminated"));
        var repeatedStop = await tool.ExecuteAsync(Args("""{"action":"stop"}"""), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(repeatedStop.Refused, Is.False);
            Assert.That(Meta(repeatedStop).GetProperty("state").GetString(), Is.EqualTo("terminated"));
        }
        var afterStop = await tool.ExecuteAsync(Args("""{"action":"status"}"""), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(afterStop.Refused, Is.True);
            Assert.That(afterStop.Text, Does.Contain("inexistente ou encerrada"));
        }
    }

    [Test]
    public async Task DebugSession_SessoesNomeadas_NaoCompartilhamEstado()
    {
        // Covers RF-001/AC-02.
        await using var service = new DebugSessionService();
        var tool = new DebugSessionBuiltinTool(service);
        var script = await WriteFakeAdapterAsync();
        string[] sessionNames = ["alpha", "beta"];
        foreach (var name in sessionNames)
        {
            var json = "{\"action\":\"start\",\"session\":\"" + name
                + "\",\"adapterCommand\":" + JsonSerializer.Serialize(PythonExecutable())
                + ",\"adapterArgs\":[" + JsonSerializer.Serialize(script)
                + "],\"launch\":{\"program\":\"" + name + ".py\"}}";
            var r = await tool.ExecuteAsync(Args(json), Ctx(), default);
            Assert.That(r.Refused, Is.False, r.Text);
        }
        var stopAlpha = await tool.ExecuteAsync(Args("""{"action":"stop","session":"alpha"}"""), Ctx(), default);
        var statusBeta = await tool.ExecuteAsync(Args("""{"action":"status","session":"beta"}"""), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Meta(stopAlpha).GetProperty("state").GetString(), Is.EqualTo("terminated"));
            Assert.That(statusBeta.Refused, Is.False);
        }
    }

    [Test]
    public async Task DebugSession_ChamadasConcorrentes_SaoSerializadas()
    {
        // Covers RF-002/AC-06: gate por sessão impede requests cruzados.
        await using var service = new DebugSessionService();
        var tool = new DebugSessionBuiltinTool(service);
        var script = await WriteFakeAdapterAsync();
        var startJson = "{\"action\":\"start\",\"adapterCommand\":"
            + JsonSerializer.Serialize(PythonExecutable())
            + ",\"adapterArgs\":[" + JsonSerializer.Serialize(script)
            + "],\"launch\":{\"program\":\"app.py\"}}";
        var start = await tool.ExecuteAsync(Args(startJson), Ctx(), default);
        Assert.That(start.Refused, Is.False, start.Text);
        var calls = Enumerable.Range(0, 4).Select(_ =>
            tool.ExecuteAsync(Args("""{"action":"step_over"}"""), Ctx(), default)).ToArray();
        var results = await Task.WhenAll(calls);
        Assert.That(results.Count(r => !r.Refused), Is.EqualTo(4));
    }

    [Test]
    public async Task DebugSession_AdapterMorto_RetornaErroClaroSemDerrubar()
    {
        // Covers RF-001/AC-07.
        await using var service = new DebugSessionService();
        var tool = new DebugSessionBuiltinTool(service);
        var r = await tool.ExecuteAsync(Args("""{"action":"start","adapterCommand":"/bin/sh","adapterArgs":["-c","exit 0"],"launch":{"program":"x"}}"""), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Refused, Is.True);
            Assert.That(r.Text, Does.Contain("erro"));
        }
    }

    [Test]
    public async Task DebugSession_SandboxHabilitada_MantemFallbackOuConfinamento()
    {
        // Covers RF-005/AC-01: com Sandbox:Enabled o adapter nasce pela
        // política disponível; sem bwrap há aviso degradado explícito.
        var dbPath = Path.Join(_workspace, "config.db");
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath}").Options);
        await DatabaseMigrator.MigrateAsync(db);
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("Sandbox:Enabled", true, default);
        await using var service = new DebugSessionService();
        var tool = new DebugSessionBuiltinTool(service, config);
        var script = await WriteFakeAdapterAsync();
        var json = "{\"action\":\"start\",\"adapterCommand\":"
            + JsonSerializer.Serialize(PythonExecutable())
            + ",\"adapterArgs\":[" + JsonSerializer.Serialize(script)
            + "],\"launch\":{\"program\":\"app.py\"}}";
        var r = await tool.ExecuteAsync(Args(json), Ctx(), default);
        Assert.That(r.Refused, Is.False, r.Text);
        if (OpenWebUI.Infrastructure.Sandbox.BwrapBuilder.FindBwrap() is null)
        {
            Assert.That(JsonSerializer.Serialize(r.Result), Does.Contain("sem confinamento"));
        }
    }

    [Test]
    public async Task DebugSession_AdapterSemResposta_RetornaTimeoutSemCancelarRun()
    {
        // Covers RF-002: timeout vira erro da tool, não cancelamento da run.
        await using var service = new DebugSessionService(TimeSpan.FromMilliseconds(250));
        var tool = new DebugSessionBuiltinTool(service);
        var r = await tool.ExecuteAsync(Args("""{"action":"start","adapterCommand":"/bin/sh","launch":{"program":"x"}}"""), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Refused, Is.True);
            Assert.That(r.Text, Does.Contain("timeout"));
        }
    }

    [Test]
    public async Task DebugSession_Validacoes_FalhamAntesDeExecutar()
    {
        // Covers RF-001/RF-005/AC-08.
        var tool = new DebugSessionBuiltinTool(new DebugSessionService());
        var invalidSession = await tool.ExecuteAsync(Args("""{"action":"status","session":"../bad"}"""), Ctx(), default);
        var outside = await tool.ExecuteAsync(Args("""{"action":"breakpoints","path":"../outside.py","lines":[1]}"""), Ctx(), default);
        var outsideLaunch = await tool.ExecuteAsync(Args("""{"action":"start","adapterCommand":"/bin/sh","launch":{"program":"../outside.py"}}"""), Ctx(), default);
        var forbiddenAdapter = await tool.ExecuteAsync(Args("""{"action":"start","adapterCommand":"/sbin/shutdown","launch":{"program":"x.py"}}"""), Ctx(), default);
        // Branch do ParseBreakpointObject extraído: breakpoint rico sem
        // line numérica falha na validação antes de tocar a sessão.
        var bpSemLine = await tool.ExecuteAsync(Args("""{"action":"breakpoints","path":"app.py","breakpoints":[{"column":2}]}"""), Ctx(), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(invalidSession.Text, Does.Contain("session' inválido"));
            Assert.That(outside.Text, Does.Contain("fora do workspace"));
            Assert.That(outsideLaunch.Text, Does.Contain("fora do workspace"));
            Assert.That(forbiddenAdapter.Text, Does.Contain("recusado"));
            Assert.That(bpSemLine.Text, Does.Contain("line numérica"));
        }
    }

    [Test]
    public async Task DebugSession_ResultadosAparecemNoTextoParaOAgente()
    {
        // Covers SPEC-20261205-pr-review-follow-ups RF-003.
        await using var service = new DebugSessionService();
        var tool = new DebugSessionBuiltinTool(service);
        var script = await WriteFakeAdapterAsync();
        var start = await StartFakeAsync(tool, script);
        Assert.That(start.Refused, Is.False, start.Text);
        await WaitForStateAsync(tool, "stopped");

        var stack = await tool.ExecuteAsync(Args("""{"action":"stack"}"""), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stack.Text, Does.Contain("main").And.Contain("app.py"));
            Assert.That(stack.Text, Does.Not.EqualTo($"debug_session stack: {Meta(stack).GetProperty("state").GetString()}"));
        }
    }

    [Test]
    public async Task DebugSession_BreakpointsIniciaisSaoEnviadosAntesDeConfigurationDone()
    {
        // Covers SPEC-20261205-pr-review-follow-ups RF-004.
        await using var service = new DebugSessionService();
        var tool = new DebugSessionBuiltinTool(service);
        var script = await WriteFakeAdapterAsync();
        var start = await StartFakeAsync(tool, script,
            extra: ",\"path\":\"app.py\",\"lines\":[3,7]");
        Assert.That(start.Refused, Is.False, start.Text);
        await WaitForStateAsync(tool, "stopped");
        var output = await tool.ExecuteAsync(Args("""{"action":"output"}"""), Ctx(), default);
        Assert.That(JsonSerializer.Serialize(output.Result), Does.Contain("initial_bp=2"));
    }

    [Test]
    public async Task DebugSession_OutputConsomeTrechoJaLido()
    {
        // Covers SPEC-20261205-pr-review-follow-ups RF-006.
        await using var service = new DebugSessionService();
        var tool = new DebugSessionBuiltinTool(service);
        var script = await WriteFakeAdapterAsync();
        await StartFakeAsync(tool, script);
        await WaitForStateAsync(tool, "stopped");
        var first = await tool.ExecuteAsync(Args("""{"action":"output"}"""), Ctx(), default);
        var second = await tool.ExecuteAsync(Args("""{"action":"output"}"""), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(JsonSerializer.Serialize(first.Result), Does.Contain("program started"));
            Assert.That(JsonSerializer.Serialize(second.Result), Does.Not.Contain("program started"));
        }
    }

    [Test]
    public async Task DebugSession_ContinueSemEventoContinuedAtualizaEstadoERespeitaThread()
    {
        // Covers SPEC-20261205-pr-review-follow-ups RF-007/RF-008.
        await using var service = new DebugSessionService();
        var tool = new DebugSessionBuiltinTool(service);
        var script = await WriteFakeAdapterAsync();
        await StartFakeAsync(tool, script);
        await WaitForStateAsync(tool, "stopped");

        var cont = await tool.ExecuteAsync(Args("""{"action":"continue","threadId":99}"""), Ctx(), default);
        var meta = Meta(cont);
        var stack = await tool.ExecuteAsync(Args("""{"action":"stack","threadId":99}"""), Ctx(), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cont.Refused, Is.False, cont.Text);
            Assert.That(meta.GetProperty("state").GetString(), Is.EqualTo("running"));
            Assert.That(meta.GetProperty("threadId").GetInt32(), Is.EqualTo(99));
            Assert.That(JsonSerializer.Serialize(stack.Result), Does.Contain("main-t99"));
        }
    }

    [Test]
    public async Task DebugSession_ErroNoPayloadTambemEhMascarado()
    {
        // Covers SPEC-20261205-pr-review-follow-ups RF-009.
        await using var service = new DebugSessionService();
        var tool = new DebugSessionBuiltinTool(service);
        var script = await WriteFakeAdapterAsync();
        await StartFakeAsync(tool, script);
        await WaitForStateAsync(tool, "stopped");
        var eval = await tool.ExecuteAsync(Args("""{"action":"evaluate","expression":"secret_error"}"""), Ctx(), default);
        var serialized = JsonSerializer.Serialize(eval.Result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(eval.Refused, Is.True);
            Assert.That(serialized, Does.Contain("[REDACTED_SECRET]"));
            Assert.That(serialized, Does.Not.Contain("sk-debugsecret1234567890"));
        }
    }

    [Test]
    public async Task DebugSession_AdapterNaoHerdaEnvironmentDoServidor()
    {
        // Covers SPEC-20261205-pr-review-follow-ups RF-010.
        const string name = "OWUI_TEST_SECRET_ENV";
        const string secret = "sentinel-env-value";
        Environment.SetEnvironmentVariable(name, secret);
        try
        {
            await using var service = new DebugSessionService();
            var tool = new DebugSessionBuiltinTool(service);
            var script = await WriteFakeAdapterAsync();
            await StartFakeAsync(tool, script);
            await WaitForStateAsync(tool, "stopped");
            var output = await tool.ExecuteAsync(Args("""{"action":"output"}"""), Ctx(), default);
            var serialized = JsonSerializer.Serialize(output.Result);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(serialized, Does.Contain("env=missing"));
                Assert.That(serialized, Does.Not.Contain(secret));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Test]
    public async Task DebugSession_CapNaoEvitaSessaoDeOutroUsuario()
    {
        // Covers SPEC-20261205-pr-review-follow-ups RF-011.
        await using var service = new DebugSessionService(maxSessions: 1);
        var tool = new DebugSessionBuiltinTool(service);
        var script = await WriteFakeAdapterAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That((await StartFakeAsync(tool, script, Ctx("user-a"), ",\"session\":\"alpha\"")).Refused, Is.False);
            Assert.That((await StartFakeAsync(tool, script, Ctx("user-b"), ",\"session\":\"beta\"")).Refused, Is.False);
            Assert.That((await StartFakeAsync(tool, script, Ctx("user-b"), ",\"session\":\"gamma\"")).Refused, Is.False);
        }

        var alpha = await tool.ExecuteAsync(Args("""{"action":"status","session":"alpha"}"""), Ctx("user-a"), default);
        var beta = await tool.ExecuteAsync(Args("""{"action":"status","session":"beta"}"""), Ctx("user-b"), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(alpha.Refused, Is.False, alpha.Text);
            Assert.That(beta.Refused, Is.True, "a segunda sessão do próprio usuário é a vítima, nunca a de outro usuário");
        }
    }

    [Test]
    public async Task DebugSession_CancelamentoNaInicializacaoMataAdapter()
    {
        // Covers SPEC-20261205-pr-review-follow-ups RF-005.
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("verificação de cmdline usa /proc no Linux");
        }
        await using var service = new DebugSessionService(TimeSpan.FromSeconds(5));
        var tool = new DebugSessionBuiltinTool(service);
        var script = Path.Join(_workspace, "slow_dap.py");
        await File.WriteAllTextAsync(script, "import time\nwhile True: time.sleep(1)\n");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        OperationCanceledException? cancellation = null;
        try
        {
            await StartFakeAsync(tool, script, cancellationToken: cts.Token);
        }
        catch (OperationCanceledException ex)
        {
            cancellation = ex;
        }
        Assert.That(cancellation, Is.Not.Null);
        await Task.Delay(300);
        Assert.That(ProcessCommandLineContains(script), Is.False);
    }

    private async Task<BuiltinToolResult> StartFakeAsync(
        DebugSessionBuiltinTool tool, string script, BuiltinToolContext? context = null,
        string extra = "", CancellationToken cancellationToken = default)
    {
        var startJson = "{\"action\":\"start\",\"adapterCommand\":"
            + JsonSerializer.Serialize(PythonExecutable())
            + ",\"adapterArgs\":[" + JsonSerializer.Serialize(script)
            + "]" + extra + ",\"launch\":{\"program\":\"app.py\"}}";
        return await tool.ExecuteAsync(Args(startJson), context ?? Ctx(), cancellationToken);
    }

    private static bool ProcessCommandLineContains(string value)
    {
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out _))
            {
                continue;
            }
            try
            {
                if (File.ReadAllText(Path.Join(dir, "cmdline")).Contains(value, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            catch (IOException)
            {
                continue;
            }
            catch (UnauthorizedAccessException)
            {
                continue;
            }
        }
        return false;
    }

    private async Task WaitForStateAsync(DebugSessionBuiltinTool tool, string expected)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var status = await tool.ExecuteAsync(Args("""{"action":"status"}"""), Ctx(), CancellationToken.None);
            if (!status.Refused && Meta(status).GetProperty("state").GetString() == expected)
            {
                return;
            }
            await Task.Delay(20);
        }
        Assert.Fail($"estado '{expected}' não observado");
    }

    private async Task<string> WriteFakeAdapterAsync()
    {
        var path = Path.Join(_workspace, "fake_dap.py");
        await File.WriteAllTextAsync(path, FakeAdapter.Source);
        return path;
    }

    private BuiltinToolContext Ctx(string user = "u1") => new(
        user, "c1", "run1", _workspace,
        Path.Join(_workspace, "uploads"));

    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static JsonElement Meta(BuiltinToolResult result) =>
        JsonDocument.Parse(JsonSerializer.Serialize(result.Result!)).RootElement;

    private static string PythonExecutable()
    {
        var path = Path.Join("/usr/bin", "python3");
        return File.Exists(path) ? path : "python3";
    }

    private static class FakeAdapter
    {
        public const string Source = """
import sys, json, os
seq = 0
initial_bp_count = 0
pending_launch = None

def read_msg():
    length = None
    while True:
        line = sys.stdin.buffer.readline()
        if not line:
            return None
        line = line.decode('ascii').strip()
        if not line:
            break
        if line.lower().startswith('content-length:'):
            length = int(line.split(':', 1)[1].strip())
    if length is None:
        return None
    return json.loads(sys.stdin.buffer.read(length).decode('utf-8'))

def send(obj):
    global seq
    seq += 1
    obj.setdefault('seq', seq)
    body = json.dumps(obj, separators=(',', ':')).encode('utf-8')
    sys.stdout.buffer.write(('Content-Length: %d\r\n\r\n' % len(body)).encode('ascii') + body)
    sys.stdout.buffer.flush()

def response(req, body=None, success=True):
    obj = {'type':'response','request_seq':req['seq'],'success':success,'command':req.get('command')}
    if body is not None:
        obj['body'] = body
    send(obj)

while True:
    req = read_msg()
    if req is None:
        break
    cmd = req.get('command')
    if cmd == 'initialize':
        response(req, {'supportsConfigurationDoneRequest': True, 'supportsEvaluateForHovers': False})
    elif cmd == 'launch':
        pending_launch = req
        send({'type':'event','event':'initialized','body':{}})
    elif cmd == 'configurationDone':
        response(req, {})
        if pending_launch is not None:
            response(pending_launch, {})
            pending_launch = None
            envsecret = os.environ.get('OWUI_TEST_SECRET_ENV', 'missing')
            send({'type':'event','event':'output','body':{'category':'stdout','output':'program started token=sk-debugsecret1234567890 initial_bp=%d env=%s\n' % (initial_bp_count, envsecret) + ('A' * 17000) + 'ENDSHOULDNOTAPPEAR\n'}})
            send({'type':'event','event':'stopped','body':{'reason':'breakpoint','threadId':1,'allThreadsStopped':True}})
    elif cmd == 'setBreakpoints':
        bps = req.get('arguments', {}).get('breakpoints', [])
        if pending_launch is not None:
            initial_bp_count += len(bps)
        response(req, {'breakpoints':[{'verified':True,'line':bp.get('line')} for bp in bps]})
    elif cmd == 'threads':
        response(req, {'threads':[{'id':1,'name':'main thread'}]})
    elif cmd == 'stackTrace':
        thread = req.get('arguments', {}).get('threadId')
        response(req, {'stackFrames':[{'id':100,'name':'main-t%s' % thread,'source':{'path':'app.py'},'line':3,'column':1}], 'totalFrames':1})
    elif cmd == 'scopes':
        response(req, {'scopes':[{'name':'Locals','variablesReference':200,'expensive':False}]})
    elif cmd == 'variables':
        response(req, {'variables':[{'name':'token','value':'sk-debugsecret1234567890','variablesReference':0},{'name':'long','value':'B' * 17000 + 'ENDLONGSHOULDNOTAPPEAR','variablesReference':0},{'name':'items','value':'list(2)','variablesReference':201,'namedVariables':2}]})
    elif cmd == 'evaluate':
        if req.get('arguments', {}).get('expression') == 'secret_error':
            # resposta de erro com credencial no message
            obj = {'type':'response','request_seq':req['seq'],'success':False,'command':'evaluate','message':'falhou token=sk-debugsecret1234567890'}
            send(obj)
        else:
            response(req, {'result':'2','variablesReference':0})
    elif cmd in ('continue','pause','next','stepIn','stepOut'):
        response(req, {'threadId':req.get('arguments', {}).get('threadId')})
        if cmd != 'continue':
            send({'type':'event','event':'stopped','body':{'reason':'step','threadId':1,'allThreadsStopped':True}})
    elif cmd == 'disconnect':
        response(req, {})
        send({'type':'event','event':'terminated','body':{}})
        break
    else:
        response(req, None, False)
""";
    }
}
