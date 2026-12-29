using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Tools;
using OpenWebUI.Infrastructure.Lsp;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261204-post-edit-lsp-diagnostics: mutations return fresh LSP
/// diagnostics in the same tool response and degrade without failing edits.
/// </summary>
[TestFixture, IsolateEnvironment]
public sealed class PostEditLspDiagnosticsTests
{
    private string _workdir = null!;

    [SetUp]
    public void SetUp()
    {
        _workdir = Path.Join(TestContext.CurrentContext.WorkDirectory,
            "post-edit-lsp-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_workdir);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_workdir, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TestContext.Progress.WriteLine($"cleanup best-effort: {ex.Message}");
        }
    }

    [Test]
    public async Task CollectFileDiagnostics_Rf001_PublicaErroFrescoAposDidChange()
    {
        var fake = await WriteFakeServerAsync();
        await using var lsp = new LspService(Options(fake), NullLogger<LspService>.Instance);
        var file = Path.Join(_workdir, "a.py");
        await File.WriteAllTextAsync(file, "x=1\n");

        var batch = await lsp.CollectFileDiagnosticsAsync(
            _workdir, file, TimeSpan.FromSeconds(3), CancellationToken.None);

        Assert.That(batch, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(batch!.TimedOut, Is.False);
            Assert.That(batch.Diagnostics, Has.Count.EqualTo(1));
        }

        Assert.That(batch.Diagnostics[0].Message, Is.EqualTo("post-edit failure"));
    }

    [Test]
    public async Task FileWrite_Ac001_IncluiDiagnosticsNoMesmoResultado()
    {
        var fake = await WriteFakeServerAsync();
        await using var lsp = new LspService(Options(fake), NullLogger<LspService>.Instance);
        var tool = new FileWriteBuiltinTool(lsp);

        var result = await tool.ExecuteAsync(
            JsonDocument.Parse("""{"path":"broken.py","content":"def broken(:\n"}""").RootElement,
            Ctx(), CancellationToken.None);

        var payload = JsonSerializer.Serialize(result.Result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("[lsp]"));
            Assert.That(result.Text, Does.Contain("broken.py:1"));
            Assert.That(result.Text, Does.Contain("error"));
            Assert.That(result.Text, Does.Contain("post-edit failure"));
            Assert.That(payload, Does.Contain("lspDiagnostics"));
            Assert.That(payload, Does.Contain("post-edit failure"));
        }
    }

    [Test]
    public async Task FileWrite_Ac003_LspIndisponivelNaoFalhaEdicao()
    {
        await using var lsp = new LspService(new LspOptions(), NullLogger<LspService>.Instance);
        var tool = new FileWriteBuiltinTool(lsp);

        var result = await tool.ExecuteAsync(
            JsonDocument.Parse("""{"path":"ok.py","content":"x=1\n"}""").RootElement,
            Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(Path.Join(_workdir, "ok.py")), Is.True);
            Assert.That(result.Text, Does.Contain("criado"));
            Assert.That(result.Text, Does.Contain("[lsp]"));
        }
    }



    [Test]
    public async Task FileWrite_Rf001_ExtensaoSemLspNaoPoluiResultado()
    {
        var fake = await WriteFakeServerAsync();
        await using var lsp = new LspService(Options(fake), NullLogger<LspService>.Instance);
        var tool = new FileWriteBuiltinTool(lsp);

        var result = await tool.ExecuteAsync(
            JsonDocument.Parse("""{"path":"notes.md","content":"# hi\n"}""").RootElement,
            Ctx(), CancellationToken.None);

        Assert.That(result.Text, Does.Not.Contain("[lsp]"));
    }

    [Test]
    public async Task FileEdit_Ac001_IncluiDiagnosticsNoMesmoResultado()
    {
        var fake = await WriteFakeServerAsync();
        await using var lsp = new LspService(Options(fake), NullLogger<LspService>.Instance);
        var file = Path.Join(_workdir, "edit.py");
        await File.WriteAllTextAsync(file, "x=1\n");
        var tool = new FileEditBuiltinTool(lsp);

        var result = await tool.ExecuteAsync(
            JsonDocument.Parse("""{"path":"edit.py","old_string":"x=1","new_string":"x=clean"}""").RootElement,
            Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("editado"));
            Assert.That(result.Text, Does.Contain("[lsp]"));
            Assert.That(result.Text, Does.Contain("sem diagnostics"));
            Assert.That(result.Text, Does.Not.Contain("post-edit failure"),
                "diagnostics da versão anterior não podem vazar para o edit corrigido");
        }
    }

    [Test]
    public async Task CollectFileDiagnostics_Rf003_ServidorSemPublishReportaTimeout()
    {
        var fake = Path.Join(_workdir, "fake-no-diagnostics-lsp.py");
        await File.WriteAllTextAsync(fake, FakeServerWithoutDiagnostics);
        await using var lsp = new LspService(Options(fake), NullLogger<LspService>.Instance);
        var file = Path.Join(_workdir, "slow.py");
        await File.WriteAllTextAsync(file, "x=1\n");

        var batch = await lsp.CollectFileDiagnosticsAsync(
            _workdir, file, TimeSpan.FromMilliseconds(250), CancellationToken.None);

        Assert.That(batch, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(batch!.TimedOut, Is.True);
            Assert.That(batch.Diagnostics, Is.Empty);
        }
    }

    [Test]
    public async Task ApplyPatch_Ac002_AgrupaDiagnosticsPorArquivo()
    {
        var fake = await WriteFakeServerAsync();
        await using var lsp = new LspService(Options(fake), NullLogger<LspService>.Instance);
        var tool = new ApplyPatchBuiltinTool(lsp: lsp);

        var patch = """
            *** Begin Patch
            *** Add File: a.py
            +x=1
            *** Add File: b.py
            +y=1
            *** End Patch
            """;
        var result = await tool.ExecuteAsync(
            JsonDocument.Parse(JsonSerializer.Serialize(new { patch })).RootElement,
            Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("[lsp]"));
            Assert.That(result.Text, Does.Contain("a.py"));
            Assert.That(result.Text, Does.Contain("b.py"));
        }
    }

    private BuiltinToolContext Ctx() => new("u", "c", "r", _workdir, _workdir);

    private static LspOptions Options(string fake) => new()
    {
        RequestTimeoutSeconds = 10,
        ShutdownTimeoutSeconds = 4,
        Servers = new Dictionary<string, LspServerSpec>
        {
            ["python"] = new("python3", [fake]),
        },
    };

    private async Task<string> WriteFakeServerAsync()
    {
        var path = Path.Join(_workdir, "fake-post-edit-lsp.py");
        await File.WriteAllTextAsync(path, FakeServer);
        return path;
    }

    private const string FakeServer = """
        import sys, json
        inp, out = sys.stdin.buffer, sys.stdout.buffer
        def send(obj):
            b = json.dumps(obj).encode()
            out.write(b"Content-Length: %d\r\n\r\n" % len(b) + b)
            out.flush()
        def read():
            n = 0
            while True:
                line = inp.readline()
                if not line: return None
                line = line.strip()
                if not line: break
                if line.lower().startswith(b"content-length:"):
                    n = int(line.split(b":")[1])
            return inp.read(n)
        def publish(uri, text):
            one = {"range":{"start":{"line":0,"character":0},"end":{"line":0,"character":1}},"severity":1,"source":"fake","message":"post-edit failure"}
            diags = [] if "clean" in text else [one, dict(one)]
            send({"jsonrpc":"2.0","method":"textDocument/publishDiagnostics","params":{"uri":uri,"diagnostics":diags}})
        while True:
            raw = read()
            if raw is None: break
            msg = json.loads(raw)
            mid, method = msg.get("id"), msg.get("method")
            if method == "initialize":
                send({"jsonrpc":"2.0","id":mid,"result":{"capabilities":{}}})
            elif method == "shutdown":
                send({"jsonrpc":"2.0","id":mid,"result":None})
            elif method == "exit":
                sys.exit(0)
            elif method == "textDocument/didOpen":
                publish(msg["params"]["textDocument"]["uri"], msg["params"]["textDocument"].get("text", ""))
            elif method == "textDocument/didChange":
                publish(msg["params"]["textDocument"]["uri"], msg["params"]["contentChanges"][0].get("text", ""))
            elif mid is not None:
                send({"jsonrpc":"2.0","id":mid,"result":None})
        """;

    private const string FakeServerWithoutDiagnostics = """
        import sys, json
        inp, out = sys.stdin.buffer, sys.stdout.buffer
        def send(obj):
            b = json.dumps(obj).encode()
            out.write(b"Content-Length: %d\r\n\r\n" % len(b) + b)
            out.flush()
        def read():
            n = 0
            while True:
                line = inp.readline()
                if not line: return None
                line = line.strip()
                if not line: break
                if line.lower().startswith(b"content-length:"):
                    n = int(line.split(b":")[1])
            return inp.read(n)
        while True:
            raw = read()
            if raw is None: break
            msg = json.loads(raw)
            mid, method = msg.get("id"), msg.get("method")
            if method == "initialize":
                send({"jsonrpc":"2.0","id":mid,"result":{"capabilities":{}}})
            elif method == "shutdown":
                send({"jsonrpc":"2.0","id":mid,"result":None})
            elif method == "exit":
                sys.exit(0)
            elif mid is not None:
                send({"jsonrpc":"2.0","id":mid,"result":None})
        """;
}
