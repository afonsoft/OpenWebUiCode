using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Tools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Lsp;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

#pragma warning disable CA1416 // Rollback permission test uses POSIX modes; CI runs on Linux.

/// <summary>
/// SPEC-20261204-lsp-mutation-tools: navegação v2, rename símbolo/arquivo,
/// code actions e WorkspaceEdit validado/atomicamente aplicado.
/// </summary>
[TestFixture, IsolateEnvironment]
public sealed class LspMutationToolsTests
{
    private string _root = null!;
    private string _workdir = null!;
    private string _fake = null!;
    private AppDbContext _db = null!;
    private ConfigService _config = null!;
    private WorkspaceRepoService _repos = null!;
    private LspService _lsp = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Join(TestContext.CurrentContext.WorkDirectory,
            "lsp-mutation-" + Guid.NewGuid().ToString("N")[..8]);
        _workdir = Path.Join(_root, "data", "workspaces", "u1", "repos", "o__b");
        Directory.CreateDirectory(_workdir);
        _fake = Path.Join(_root, "fake-lsp.py");
        File.WriteAllText(_fake, FakeServer);

        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={Path.Join(_root, "t.db")}").Options);
        DatabaseMigrator.MigrateAsync(_db).GetAwaiter().GetResult();
        _config = new ConfigService(_db, TestCache.Create());
        _repos = new WorkspaceRepoService(_config, new StubEnv(_root));
        _lsp = NewLsp();
    }

    [TearDown]
    public async Task TearDown()
    {
        await _lsp.DisposeAsync();
        await _db.DisposeAsync();
        try { Directory.Delete(_root, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            await TestContext.Progress.WriteLineAsync($"cleanup best-effort: {ex.Message}");
        }
    }

    private LspService NewLsp(params string[] extraArgs) => new(new LspOptions
    {
        RequestTimeoutSeconds = 10,
        ShutdownTimeoutSeconds = 2,
        Servers = new Dictionary<string, LspServerSpec>
        {
            ["python"] = new("python3", [ _fake, .. extraArgs ]),
        },
    }, NullLogger<LspService>.Instance);

    private BuiltinToolContext Ctx() => new("u1", "c", "r", _workdir, _workdir);

    private async Task BindAsync() =>
        await _config.SetAsync("u:u1:workspace.repo",
            new WorkspaceRepoBinding("o/b", "main", "repos/o__b"));

    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement;

    private static JsonElement Metadata(BuiltinToolResult result) =>
        JsonSerializer.SerializeToElement(result.Result);

    private string Read(string path) => File.ReadAllText(Path.Join(_workdir, path));

    private void Write(string path, string content)
    {
        var full = Path.Join(_workdir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    [Test]
    public async Task Implementation_Rf001_DevolveLocationsNoFormatoExistente()
    {
        await BindAsync();
        Write("a.py", "old = 1\n");
        var result = await new LspImplementationBuiltinTool(_lsp, _repos).ExecuteAsync(
            Args("""{"path":"a.py","line":1,"col":2}"""), Ctx(), CancellationToken.None);
        var meta = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("a.py:1"));
            Assert.That(meta.GetProperty("count").GetInt32(), Is.EqualTo(50));
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.True);
        }
    }

    [Test]
    public async Task Implementation_CapExato_MetadataNaoMarcaTruncamento()
    {
        // Covers AC-05: cap exato não é truncamento sem uma location válida adicional.
        await BindAsync();
        Write("a.py", "old = 1\n");
        var result = await new LspImplementationBuiltinTool(_lsp, _repos).ExecuteAsync(
            Args("""{"path":"a.py","line":1,"col":1}"""), Ctx(), CancellationToken.None);
        var meta = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("count").GetInt32(), Is.EqualTo(50));
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.False);
        }
    }

    [Test]
    public async Task TypeDefinition_Rf001_DevolveLocationsNoFormatoExistente()
    {
        await BindAsync();
        Write("a.py", "old = 1\n");
        var result = await new LspTypeDefinitionBuiltinTool(_lsp, _repos).ExecuteAsync(
            Args("""{"path":"a.py","line":1,"col":2}"""), Ctx(), CancellationToken.None);
        var meta = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("a.py:1"));
            Assert.That(meta.GetProperty("count").GetInt32(), Is.EqualTo(50));
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.True);
        }
    }

    [Test]
    public async Task TypeDefinition_CapExato_MetadataNaoMarcaTruncamento()
    {
        // Covers AC-05: cap exato não é truncamento sem uma location válida adicional.
        await BindAsync();
        Write("a.py", "old = 1\n");
        var result = await new LspTypeDefinitionBuiltinTool(_lsp, _repos).ExecuteAsync(
            Args("""{"path":"a.py","line":1,"col":1}"""), Ctx(), CancellationToken.None);
        var meta = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("count").GetInt32(), Is.EqualTo(50));
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.False);
        }
    }

    [Test]
    public async Task RenameSymbol_Ac001_AplicaWorkspaceEditEmTodasAsReferences()
    {
        await BindAsync();
        Write("a.py", "old = 1\n");
        Write("b.py", "old = 2\n");
        var tool = new LspRenameBuiltinTool(_lsp, _repos);
        var result = await tool.ExecuteAsync(
            Args("""{"path":"a.py","line":1,"col":1,"new_name":"renamed"}"""), Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tool.Tier, Is.EqualTo(ApprovalTier.Write));
            Assert.That(Read("a.py"), Is.EqualTo("renamed = 1\n"));
            Assert.That(Read("b.py"), Is.EqualTo("renamed = 2\n"));
            Assert.That(result.Text, Does.Contain("a.py").And.Contain("b.py"));
        }
    }

    [Test]
    public async Task RenameFile_Ac002_ServidorSemSuporte_ErroClaroSemMutacao()
    {
        await using var noSupport = NewLsp("--no-file-rename");
        await BindAsync();
        Write("a.py", "old = 1\n");
        var tool = new LspRenameFileBuiltinTool(noSupport, _repos);
        var result = await tool.ExecuteAsync(
            Args("""{"path":"a.py","new_path":"renamed.py"}"""), Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("não suporta rename de arquivo"));
            Assert.That(File.Exists(Path.Join(_workdir, "a.py")), Is.True);
            Assert.That(File.Exists(Path.Join(_workdir, "renamed.py")), Is.False);
        }
    }

    [Test]
    public async Task RenameFile_Rf003_AplicaWillRenameEditMoveArquivoENotifica()
    {
        var log = Path.Join(_root, "lsp-methods.log");
        await using var loggingLsp = NewLsp("--log=" + log);
        await BindAsync();
        Write("a.py", "old = 1\n");
        Write("use.py", "import a\n");
        var tool = new LspRenameFileBuiltinTool(loggingLsp, _repos);
        var result = await tool.ExecuteAsync(
            Args("""{"path":"a.py","new_path":"pkg/renamed.py"}"""), Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(Path.Join(_workdir, "a.py")), Is.False);
            Assert.That(Read("pkg/renamed.py"), Is.EqualTo("old = 1\n"));
            Assert.That(Read("use.py"), Is.EqualTo("import renamed\n"));
            Assert.That(result.Text, Does.Contain("pkg/renamed.py"));
        }
        var deadline = DateTime.UtcNow.AddSeconds(2);
        var logText = File.Exists(log) ? await File.ReadAllTextAsync(log) : string.Empty;
        while (!logText.Contains("workspace/didRenameFiles") && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25);
            logText = File.Exists(log) ? await File.ReadAllTextAsync(log) : string.Empty;
        }
        Assert.That(logText, Does.Contain("workspace/didRenameFiles"));
    }

    [Test]
    public async Task CodeActions_ListaActionsExecutaveisSemCommand()
    {
        await BindAsync();
        Write("a.py", "old = 1\n");
        var result = await new LspCodeActionsBuiltinTool(_lsp, _repos).ExecuteAsync(
            Args("""{"path":"a.py","line":1,"col":1}"""), Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("1. Mark cleaned"));
            Assert.That(result.Text, Does.Contain("Diagnostics: 1"));
            Assert.That(result.Text, Does.Not.Contain("Command only"));
            // Branch do RenderActionList extraído: a lista fecha com a
            // instrução de apply para o agente executar a action.
            Assert.That(result.Text, Does.Contain("apply=<número>"));
        }
    }

    [Test]
    public async Task CodeActions_Ac003_AplicaActionSelecionadaEReportaArquivos()
    {
        await BindAsync();
        Write("a.py", "old = 1\n");
        var result = await new LspCodeActionsBuiltinTool(_lsp, _repos).ExecuteAsync(
            Args("""{"path":"a.py","line":1,"col":1,"apply":1}"""), Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read("a.py"), Is.EqualTo("clean = 1\n"));
            Assert.That(result.Text, Does.Contain("Mark cleaned").And.Contain("a.py"));
        }
    }

    [Test]
    public async Task WorkspaceEdit_Ac004_TargetForaDoWorkspace_RejeitaAntesDeEscrever()
    {
        Write("a.py", "old = 1\n");
        var outside = Path.Join(_root, "outside.py");
        await File.WriteAllTextAsync(outside, "outside = 1\n");
        var edit = JsonSerializer.SerializeToElement(new
        {
            changes = new Dictionary<string, object[]>
            {
                [LspClient.UriForPath(Path.Join(_workdir, "a.py"))] =
                    [new { range = Range(0, 0, 0, 3), newText = "changed" }],
                [LspClient.UriForPath(outside)] =
                    [new { range = Range(0, 0, 0, 3), newText = "bad" }],
            },
        });

        var ex = await Assert.ThrowsAsync<LspWorkspaceEditException>(() =>
            LspWorkspaceEditApplier.ApplyAsync(_workdir, edit, CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.Contain("fora do workspace"));
            Assert.That(Read("a.py"), Is.EqualTo("old = 1\n"));
            Assert.That(File.ReadAllText(outside), Is.EqualTo("outside = 1\n"));
        }
    }

    /// <summary>Rename trailing com destino fora do workspace é rejeitado
    /// antes de qualquer escrita — cobre o guard do helper extraído
    /// (S3776 slice).</summary>
    [Test]
    public async Task WorkspaceEdit_TrailingRenameForaDoWorkspace_RejeitaSemEscrever()
    {
        Write("a.py", "old = 1\n");
        var edit = JsonSerializer.SerializeToElement(new
        {
            changes = new Dictionary<string, object[]>
            {
                [LspClient.UriForPath(Path.Join(_workdir, "a.py"))] =
                    [new { range = Range(0, 0, 0, 3), newText = "changed" }],
            },
        });
        var trailing = new[]
        {
            new LspFileRenameOperation(
                Path.Join(_workdir, "a.py"), Path.Join(_root, "escaped.py")),
        };

        var ex = await Assert.ThrowsAsync<LspWorkspaceEditException>(() =>
            LspWorkspaceEditApplier.ApplyAsync(
                _workdir, edit, CancellationToken.None, trailing));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.Contain("fora do workspace"));
            Assert.That(Read("a.py"), Is.EqualTo("old = 1\n"));
        }
    }

    [Test]
    public async Task WorkspaceEdit_TrailingRenameParaPathSecreto_RejeitaSemEscrever()
    {
        Write("a.py", "old = 1\n");
        var edit = JsonSerializer.SerializeToElement(new
        {
            changes = new Dictionary<string, object[]>
            {
                [LspClient.UriForPath(Path.Join(_workdir, "a.py"))] =
                    [new { range = Range(0, 0, 0, 3), newText = "changed" }],
            },
        });
        var trailing = new[]
        {
            new LspFileRenameOperation(
                Path.Join(_workdir, "a.py"), Path.Join(_workdir, ".env")),
        };

        var ex = await Assert.ThrowsAsync<LspWorkspaceEditException>(() =>
            LspWorkspaceEditApplier.ApplyAsync(
                _workdir, edit, CancellationToken.None, trailing));

        Assert.That(Read("a.py"), Is.EqualTo("old = 1\n"));
        Assert.That(ex!.Message, Does.Contain(".env"));
    }

    [Test]
    public async Task WorkspaceEdit_Rf002_RangeInvalido_EValidadoAntesDeQualquerEscrita()
    {
        Write("a.py", "old = 1\n");
        Write("b.py", "x = 1\n");
        var edit = JsonSerializer.SerializeToElement(new
        {
            changes = new Dictionary<string, object[]>
            {
                [LspClient.UriForPath(Path.Join(_workdir, "a.py"))] =
                    [new { range = Range(0, 0, 0, 3), newText = "changed" }],
                [LspClient.UriForPath(Path.Join(_workdir, "b.py"))] =
                    [new { range = Range(99, 0, 99, 1), newText = "bad" }],
            },
        });

        await Assert.ThrowsAsync<LspWorkspaceEditException>(() =>
            LspWorkspaceEditApplier.ApplyAsync(_workdir, edit, CancellationToken.None));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read("a.py"), Is.EqualTo("old = 1\n"));
            Assert.That(Read("b.py"), Is.EqualTo("x = 1\n"));
        }
    }


    [Test]
    public async Task WorkspaceEdit_Rf002_DocumentChanges_CreateRenameDeleteEmOrdem()
    {
        Write("a.py", "old = 1\n");
        Write("b.py", "delete = 1\n");
        var createUri = LspClient.UriForPath(Path.Join(_workdir, "created.py"));
        var oldUri = LspClient.UriForPath(Path.Join(_workdir, "a.py"));
        var newUri = LspClient.UriForPath(Path.Join(_workdir, "moved.py"));
        var deleteUri = LspClient.UriForPath(Path.Join(_workdir, "b.py"));
        var edit = JsonSerializer.SerializeToElement(new
        {
            documentChanges = new object[]
            {
                new { kind = "create", uri = createUri },
                new
                {
                    textDocument = new { uri = createUri, version = (int?)null },
                    edits = new[]
                    {
                        new { range = Range(0, 0, 0, 0), newText = "created = 1\n" },
                    },
                },
                new { kind = "rename", oldUri, newUri },
                new { kind = "delete", uri = deleteUri },
            },
        });

        var result = await LspWorkspaceEditApplier.ApplyAsync(_workdir, edit, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read("created.py"), Is.EqualTo("created = 1\n"));
            Assert.That(File.Exists(Path.Join(_workdir, "a.py")), Is.False);
            Assert.That(Read("moved.py"), Is.EqualTo("old = 1\n"));
            Assert.That(File.Exists(Path.Join(_workdir, "b.py")), Is.False);
            Assert.That(result.Files, Does.Contain("created.py"));
            Assert.That(result.Operations, Has.Some.EqualTo("rename:a.py→moved.py"));
            Assert.That(result.EditCount, Is.EqualTo(4));
        }
    }

    [Test]
    public async Task WorkspaceEdit_Rf002_FalhaDeEscrita_FazRollbackDosArquivosAnteriores()
    {
        Write("a.py", "old = 1\n");
        Write("b.py", "locked = 1\n");
        var locked = Path.Join(_workdir, "b.py");
        File.SetUnixFileMode(locked, UnixFileMode.UserRead);
        var edit = JsonSerializer.SerializeToElement(new
        {
            changes = new Dictionary<string, object[]>
            {
                [LspClient.UriForPath(Path.Join(_workdir, "a.py"))] =
                    [new { range = Range(0, 0, 0, 3), newText = "changed" }],
                [LspClient.UriForPath(locked)] =
                    [new { range = Range(0, 0, 0, 3), newText = "bad" }],
            },
        });

        try
        {
            await Assert.ThrowsAsync<LspWorkspaceEditException>(() =>
                LspWorkspaceEditApplier.ApplyAsync(_workdir, edit, CancellationToken.None));
        }
        finally
        {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read("a.py"), Is.EqualTo("old = 1\n"));
            Assert.That(Read("b.py"), Is.EqualTo("locked = 1\n"));
        }
    }

    [Test]
    public async Task RenameFile_Rf003_DestinoExistente_ErroAntesDeConsultarServidor()
    {
        await BindAsync();
        Write("a.py", "old = 1\n");
        Write("renamed.py", "existing = 1\n");
        var result = await new LspRenameFileBuiltinTool(_lsp, _repos).ExecuteAsync(
            Args("""{"path":"a.py","new_path":"renamed.py"}"""), Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("já existe"));
            Assert.That(Read("a.py"), Is.EqualTo("old = 1\n"));
            Assert.That(Read("renamed.py"), Is.EqualTo("existing = 1\n"));
        }
    }


    [Test]
    public async Task RenameSymbol_SecretPath_EBloqueadoComoArquivoSensivel()
    {
        await BindAsync();
        Write(".env", "TOKEN=secret\n");
        var result = await new LspRenameBuiltinTool(_lsp, _repos).ExecuteAsync(
            Args("""{"path":".env","line":1,"col":1,"new_name":"renamed"}"""), Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("credenciais/segredos"));
            Assert.That(Read(".env"), Is.EqualTo("TOKEN=secret\n"));
        }
    }

    [Test]
    public async Task WorkspaceEdit_SecretUri_ERejeitadoAntesDeEscrever()
    {
        Write("a.py", "old = 1\n");
        Write(".env", "TOKEN=secret\n");
        var edit = JsonSerializer.SerializeToElement(new
        {
            changes = new Dictionary<string, object[]>
            {
                [LspClient.UriForPath(Path.Join(_workdir, "a.py"))] =
                    [new { range = Range(0, 0, 0, 3), newText = "changed" }],
                [LspClient.UriForPath(Path.Join(_workdir, ".env"))] =
                    [new { range = Range(0, 0, 0, 3), newText = "bad" }],
            },
        });

        var ex = await Assert.ThrowsAsync<LspWorkspaceEditException>(() =>
            LspWorkspaceEditApplier.ApplyAsync(_workdir, edit, CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Message, Does.Contain("credenciais/segredos"));
            Assert.That(Read("a.py"), Is.EqualTo("old = 1\n"));
            Assert.That(Read(".env"), Is.EqualTo("TOKEN=secret\n"));
        }
    }


    [Test]
    public async Task WorkspaceEdit_SecretAtrasDeSymlink_ERejeitado()
    {
        Write(".env", "TOKEN=secret\n");
        Write("a.py", "old = 1\n");
        var link = Path.Join(_workdir, "alias.py");
        File.CreateSymbolicLink(link, Path.Join(_workdir, ".env"));
        var edit = JsonSerializer.SerializeToElement(new
        {
            changes = new Dictionary<string, object[]>
            {
                [LspClient.UriForPath(link)] =
                    [new { range = Range(0, 0, 0, 3), newText = "bad" }],
            },
        });

        await Assert.ThrowsAsync<LspWorkspaceEditException>(() =>
            LspWorkspaceEditApplier.ApplyAsync(_workdir, edit, CancellationToken.None));
        Assert.That(Read(".env"), Is.EqualTo("TOKEN=secret\n"));
    }

    [Test]
    public async Task RenameFile_Symlink_ERejeitadoSemMoverAlvo()
    {
        await BindAsync();
        Write("real.py", "old = 1\n");
        File.CreateSymbolicLink(Path.Join(_workdir, "link.py"), Path.Join(_workdir, "real.py"));
        var result = await new LspRenameFileBuiltinTool(_lsp, _repos).ExecuteAsync(
            Args("""{"path":"link.py","new_path":"moved.py"}"""), Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("link simbólico"));
            Assert.That(File.Exists(Path.Join(_workdir, "real.py")), Is.True);
            Assert.That(File.Exists(Path.Join(_workdir, "moved.py")), Is.False);
        }
    }

    private static object Range(int sl, int sc, int el, int ec) => new
    {
        start = new { line = sl, character = sc },
        end = new { line = el, character = ec },
    };

    private const string FakeServer = """
        import sys, json, os
        inp, out = sys.stdin.buffer, sys.stdout.buffer
        supports_file_rename = "--no-file-rename" not in sys.argv
        log_path = next((a.split("=", 1)[1] for a in sys.argv if a.startswith("--log=")), None)
        def log_method(method):
            if log_path and method:
                with open(log_path, "a", encoding="utf-8") as f:
                    f.write(method + "\n")
        def send(obj):
            b = json.dumps(obj).encode()
            out.write(b"Content-Length: %d\r\n\r\n" % len(b) + b)
            out.flush()
        def read():
            n = 0
            while True:
                line = inp.readline()
                if not line:
                    return None
                line = line.strip()
                if not line:
                    break
                if line.lower().startswith(b"content-length:"):
                    n = int(line.split(b":")[1])
            return inp.read(n)
        def uri_sibling(uri, name):
            return uri.rsplit("/", 1)[0] + "/" + name
        def edit(uri, text):
            return {"range": {"start": {"line": 0, "character": 0},
                              "end": {"line": 0, "character": 3}}, "newText": text}
        while True:
            raw = read()
            if raw is None:
                break
            msg = json.loads(raw)
            mid, method = msg.get("id"), msg.get("method")
            log_method(method)
            if method == "initialize":
                caps = {"textDocumentSync": 1, "renameProvider": True,
                        "implementationProvider": True, "typeDefinitionProvider": True,
                        "codeActionProvider": True}
                if supports_file_rename:
                    caps["workspace"] = {"fileOperations": {"willRename": {"filters": []}}}
                send({"jsonrpc": "2.0", "id": mid, "result": {"capabilities": caps}})
            elif method == "shutdown":
                send({"jsonrpc": "2.0", "id": mid, "result": None})
            elif method == "exit":
                sys.exit(0)
            elif method in ("textDocument/implementation", "textDocument/typeDefinition"):
                uri = msg["params"]["textDocument"]["uri"]
                count = 51 if msg["params"]["position"]["character"] >= 1 else 50
                send({"jsonrpc": "2.0", "id": mid, "result": [
                    {"uri": uri, "range": {"start": {"line": i, "character": 0},
                                           "end": {"line": i, "character": 3}}}
                    for i in range(count)]})
            elif method == "textDocument/rename":
                uri = msg["params"]["textDocument"]["uri"]
                other = uri_sibling(uri, "b.py")
                send({"jsonrpc": "2.0", "id": mid, "result": {"changes": {
                    uri: [edit(uri, "renamed")], other: [edit(other, "renamed")]}}})
            elif method == "textDocument/didOpen":
                uri = msg["params"]["textDocument"]["uri"]
                send({"jsonrpc": "2.0", "method": "textDocument/publishDiagnostics",
                      "params": {"uri": uri, "diagnostics": [
                          {"range": {"start": {"line": 0, "character": 0},
                                     "end": {"line": 0, "character": 3}},
                           "severity": 2, "source": "fake", "message": "old name"}]}})
            elif method == "textDocument/codeAction":
                uri = msg["params"]["textDocument"]["uri"]
                count = len(msg["params"]["context"].get("diagnostics", []))
                send({"jsonrpc": "2.0", "id": mid, "result": [
                    {"title": "Mark cleaned", "kind": "quickfix",
                     "edit": {"changes": {uri: [edit(uri, "clean")]}}},
                    {"title": "Diagnostics: " + str(count), "kind": "quickfix",
                     "edit": {"changes": {uri: [edit(uri, "clean")]}}},
                    {"title": "Command only", "command": {"title": "x", "command": "x"}}]})
            elif method == "workspace/willRenameFiles":
                old = msg["params"]["files"][0]["oldUri"]
                use = uri_sibling(old, "use.py")
                send({"jsonrpc": "2.0", "id": mid, "result": {"changes": {
                    use: [{"range": {"start": {"line": 0, "character": 7},
                                     "end": {"line": 0, "character": 8}},
                           "newText": "renamed"}]}}})
            elif mid is not None:
                send({"jsonrpc": "2.0", "id": mid, "result": None})
        """;

    private sealed class StubEnv(string contentRoot) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "OpenWebUI.Tests";
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } =
            new PhysicalFileProvider(contentRoot);
    }
}
