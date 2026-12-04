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
        Assert.That(bp.Refused, Is.False, bp.Text);
        Assert.That(JsonSerializer.Serialize(bp.Result), Does.Contain("verified").And.Contain("\"line\":3"));

        var stack = await tool.ExecuteAsync(Args("""{"action":"stack"}"""), Ctx(), default);
        Assert.That(stack.Refused, Is.False, stack.Text);
        Assert.That(JsonSerializer.Serialize(stack.Result), Does.Contain("main").And.Contain("app.py"));

        var vars = await tool.ExecuteAsync(Args("""{"action":"variables","depth":1}"""), Ctx(), default);
        Assert.That(vars.Refused, Is.False, vars.Text);
        var varsJson = JsonSerializer.Serialize(vars.Result);
        Assert.That(varsJson, Does.Contain("token").And.Contain("[REDACTED_SECRET]"));
        Assert.That(varsJson, Does.Not.Contain("sk-debugsecret1234567890"));
        Assert.That(varsJson, Does.Not.Contain("ENDLONGSHOULDNOTAPPEAR"));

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
        var afterStop = await tool.ExecuteAsync(Args("""{"action":"status"}"""), Ctx(), default);
        Assert.That(afterStop.Refused, Is.True);
        Assert.That(afterStop.Text, Does.Contain("inexistente ou encerrada"));
    }

    [Test]
    public async Task DebugSession_SessoesNomeadas_NaoCompartilhamEstado()
    {
        // Covers RF-001/AC-02.
        await using var service = new DebugSessionService();
        var tool = new DebugSessionBuiltinTool(service);
        var script = await WriteFakeAdapterAsync();
        foreach (var name in new[] { "alpha", "beta" })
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
        Assert.Multiple(() =>
        {
            Assert.That(Meta(stopAlpha).GetProperty("state").GetString(), Is.EqualTo("terminated"));
            Assert.That(statusBeta.Refused, Is.False);
        });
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
        Assert.That(r.Refused, Is.True);
        Assert.That(r.Text, Does.Contain("erro"));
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
        Assert.Multiple(() =>
        {
            Assert.That(r.Refused, Is.True);
            Assert.That(r.Text, Does.Contain("timeout"));
        });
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
        Assert.Multiple(() =>
        {
            Assert.That(invalidSession.Text, Does.Contain("session' inválido"));
            Assert.That(outside.Text, Does.Contain("fora do workspace"));
            Assert.That(outsideLaunch.Text, Does.Contain("fora do workspace"));
            Assert.That(forbiddenAdapter.Text, Does.Contain("recusado"));
        });
    }

    private async Task WaitForStateAsync(DebugSessionBuiltinTool tool, string expected)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(3);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var status = await tool.ExecuteAsync(Args("""{"action":"status"}"""), Ctx(), default);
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

    private BuiltinToolContext Ctx() => new(
        "u1", "c1", "run1", _workspace,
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
import sys, json
seq = 0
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
            send({'type':'event','event':'output','body':{'category':'stdout','output':'program started token=sk-debugsecret1234567890\n' + ('A' * 17000) + 'ENDSHOULDNOTAPPEAR\n'}})
            send({'type':'event','event':'stopped','body':{'reason':'breakpoint','threadId':1,'allThreadsStopped':True}})
    elif cmd == 'setBreakpoints':
        bps = req.get('arguments', {}).get('breakpoints', [])
        response(req, {'breakpoints':[{'verified':True,'line':bp.get('line')} for bp in bps]})
    elif cmd == 'threads':
        response(req, {'threads':[{'id':1,'name':'main thread'}]})
    elif cmd == 'stackTrace':
        response(req, {'stackFrames':[{'id':100,'name':'main','source':{'path':'app.py'},'line':3,'column':1}], 'totalFrames':1})
    elif cmd == 'scopes':
        response(req, {'scopes':[{'name':'Locals','variablesReference':200,'expensive':False}]})
    elif cmd == 'variables':
        response(req, {'variables':[{'name':'token','value':'sk-debugsecret1234567890','variablesReference':0},{'name':'long','value':'B' * 17000 + 'ENDLONGSHOULDNOTAPPEAR','variablesReference':0},{'name':'items','value':'list(2)','variablesReference':201,'namedVariables':2}]})
    elif cmd == 'evaluate':
        response(req, {'result':'2','variablesReference':0})
    elif cmd in ('continue','pause','next','stepIn','stepOut'):
        response(req, {})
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
