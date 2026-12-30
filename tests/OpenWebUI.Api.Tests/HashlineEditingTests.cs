using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Tools;
using OpenWebUI.Infrastructure.Lsp;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261205-hashline-editing: snapshots endereçáveis e edição por linhas
/// com rejeição explícita de base stale.
/// </summary>
[TestFixture, IsolateEnvironment]
public sealed class HashlineEditingTests
{
    private string _workdir = null!;

    [SetUp]
    public void SetUp()
    {
        _workdir = Path.Join(TestContext.CurrentContext.WorkDirectory,
            "hashline-" + Guid.NewGuid().ToString("N")[..8]);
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
    public async Task FileRead_Hashline_Ac001EmiteSnapshotEstavelSemAlterarDefault()
    {
        Write("a.txt", "one\ntwo\n");
        var normal = await Read("a.txt", hashline: false);
        var first = await Read("a.txt", hashline: true);
        var second = await Read("a.txt", hashline: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(normal.Text, Does.Not.Contain("[a.txt#"));
            Assert.That(first.Text, Does.Contain("[a.txt#"));
            Assert.That(SnapshotOf(first), Is.Not.Null.And.Not.Empty);
            Assert.That(SnapshotOf(second), Is.EqualTo(SnapshotOf(first)));
        }

        Write("a.txt", "one\ntwo changed\n");
        var changed = await Read("a.txt", hashline: true);
        Assert.That(SnapshotOf(changed), Is.Not.EqualTo(SnapshotOf(first)));
    }


    [Test]
    public async Task HashlineEdit_Replace_Ac003SubstituiApenasIntervaloERetornaDiff()
    {
        Write("a.txt", "one\ntwo\nthree\nfour\n");
        var read = await Read("a.txt", hashline: true);
        var result = await HashlineEdit("a.txt", SnapshotOf(read)!, new object[]
        {
            new { op = "replace", start = 2, end = 3, text = "TWO\nTHREE" },
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadText("a.txt"), Is.EqualTo("one\nTWO\nTHREE\nfour\n"));
            Assert.That(result.Text, Does.Contain("hashline"));
            Assert.That(result.Text, Does.Contain("-two"));
            Assert.That(result.Text, Does.Contain("+TWO"));
            Assert.That(NewSnapshotOf(result), Is.Not.EqualTo(SnapshotOf(read)));
        }
    }


    [Test]
    public async Task HashlineEdit_InsertDeleteMove_Ac004RespeitaNumeracaoDaBase()
    {
        Write("a.txt", "one\ntwo\nthree\nfour\nfive\n");
        var read = await Read("a.txt", hashline: true);

        var moved = await HashlineEdit("a.txt", SnapshotOf(read)!, new object[]
        {
            new { op = "move", start = 2, end = 3, after = 4 },
        });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ReadText("a.txt"), Is.EqualTo("one\nfour\ntwo\nthree\nfive\n"));
            Assert.That(moved.Text, Does.Contain("match_strategy=hashline"));
        }

        var readMoved = await Read("a.txt", hashline: true);
        await HashlineEdit("a.txt", SnapshotOf(readMoved)!, new object[]
        {
            new { op = "insert", before = 2, text = "inserted" },
            new { op = "delete", start = 5, end = 5 },
        });
        Assert.That(ReadText("a.txt"), Is.EqualTo("one\ninserted\nfour\ntwo\nthree\n"));
    }

    /// <summary>Covers validação do terceiro passe: insert mirando
    /// boundary dentro de intervalo mutado é rejeitado sem escrever.</summary>
    [Test]
    public async Task HashlineEdit_InsertDentroDeIntervaloMutado_RejeitaSemEscrever()
    {
        const string original = "one\ntwo\nthree\nfour\n";
        Write("a.txt", original);
        var read = await Read("a.txt", hashline: true);

        var result = await HashlineEdit("a.txt", SnapshotOf(read)!, new object[]
        {
            new { op = "delete", start = 2, end = 3 },
            new { op = "insert", before = 3, text = "intruso" },
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("dentro de intervalo mutado"));
            Assert.That(ReadText("a.txt"), Is.EqualTo(original));
        }
    }
    [Test]
    public async Task HashlineEdit_BaseStale_Ac005RejeitaSemEscrever()
    {
        const string original = "one\ntwo\n";
        Write("a.txt", original);
        var read = await Read("a.txt", hashline: true);
        Write("a.txt", "one\nchanged\n");

        var result = await HashlineEdit("a.txt", SnapshotOf(read)!, new object[]
        {
            new { op = "replace", start = 1, end = 1, text = "x" },
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("snapshot_stale"));
            Assert.That(ReadText("a.txt"), Is.EqualTo("one\nchanged\n"));
        }
    }

    [Test]
    public async Task FileEdit_ExpectedHashStale_Ac006FalhaAntesDeProcurarOldString()
    {
        Write("a.txt", "one\ntwo\n");
        var read = await Read("a.txt", hashline: true);
        Write("a.txt", "one\nchanged\n");

        var tool = new FileEditBuiltinTool();
        var args = JsonSerializer.Serialize(new
        {
            path = "a.txt",
            old_string = "trecho inexistente",
            new_string = "x",
            expected_hash = SnapshotOf(read),
        });
        var result = await tool.ExecuteAsync(
            JsonDocument.Parse(args).RootElement,
            new BuiltinToolContext("u", "c", "r", _workdir, _workdir),
            CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("snapshot_stale"));
            Assert.That(result.Text, Does.Not.Contain("old_string"));
        }
    }

    [Test]
    public async Task HashlineEdit_ValidacaoInvalida_Ac007NaoEscreveParcial()
    {
        const string original = "one\ntwo\nthree\n";
        Write("a.txt", original);
        var read = await Read("a.txt", hashline: true);

        var result = await HashlineEdit("a.txt", SnapshotOf(read)!, new object[]
        {
            new { op = "replace", start = 1, end = 2, text = "x" },
            new { op = "delete", start = 2, end = 2 },
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("sobrepõe"));
            Assert.That(ReadText("a.txt"), Is.EqualTo(original));
        }
    }

    [Test]
    public async Task HashlineEdit_RangeForaOuOperacaoMalformada_Ac007NaoEscreve()
    {
        const string original = "one\ntwo\nthree\n";
        Write("a.txt", original);
        var read = await Read("a.txt", hashline: true);
        var snapshot = SnapshotOf(read)!;

        var outside = await HashlineEdit("a.txt", snapshot, new object[]
        {
            new { op = "delete", start = 3, end = 4 },
        });
        var malformed = await HashlineEdit("a.txt", snapshot, new object[]
        {
            new { op = "insert", before = 1, after = 2, text = "x" },
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outside.Text, Does.Contain("fora do arquivo"));
            Assert.That(malformed.Text, Does.Contain("before").And.Contain("after"));
            Assert.That(ReadText("a.txt"), Is.EqualTo(original));
        }
    }

    [Test]
    public async Task HashlineEdit_MultiplasOperacoes_Ac005UsaCoordenadasOriginais()
    {
        Write("a.txt", "one\ntwo\nthree\nfour\nfive\n");
        var read = await Read("a.txt", hashline: true);

        var result = await HashlineEdit("a.txt", SnapshotOf(read)!, new object[]
        {
            new { op = "replace", start = 1, end = 1, text = "alpha" },
            new { op = "insert", after = 3, text = "inserted" },
            new { op = "delete", start = 5, end = 5 },
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("match_strategy=hashline"));
            Assert.That(ReadText("a.txt"), Is.EqualTo("alpha\ntwo\nthree\ninserted\nfour\n"));
        }
    }

    [Test]
    public async Task HashlineEdit_DeleteTodasAsLinhas_Ac004ArquivoFicaVazio()
    {
        Write("a.txt", "one\ntwo\n");
        var read = await Read("a.txt", hashline: true);

        await HashlineEdit("a.txt", SnapshotOf(read)!, new object[]
        {
            new { op = "delete", start = 1, end = 2 },
        });

        Assert.That(ReadText("a.txt"), Is.EqualTo(string.Empty));
    }

    [Test]
    public async Task HashlineEdit_SecretPath_Ac008RecusaMesmoComSnapshotValido()
    {
        Write(".env", "TOKEN=abc\n");
        var content = ReadText(".env");
        var snapshot = OpenWebUI.Infrastructure.ChatTools.HashlineSnapshot.Compute(content);

        var result = await HashlineEdit(".env", snapshot, new object[]
        {
            new { op = "replace", start = 1, end = 1, text = "TOKEN=other" },
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("credenciais").Or.Contain("secret"));
            Assert.That(ReadText(".env"), Is.EqualTo(content));
        }
    }


    [Test]
    public async Task FileRead_Hashline_Ac001SnapshotCobreArquivoInteiroMesmoPaginado()
    {
        Write("a.txt", "one\ntwo\nthree\n");
        var tool = new FileReadBuiltinTool(null!, null!);
        var args = JsonSerializer.Serialize(new { path = "a.txt", hashline = true, offset = 2, limit = 1 });
        var result = await tool.ExecuteAsync(
            JsonDocument.Parse(args).RootElement,
            new BuiltinToolContext("u", "c", "r", _workdir, _workdir),
            CancellationToken.None);
        var full = await Read("a.txt", hashline: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Not.Contain("one"));
            Assert.That(result.Text, Does.Contain("two"));
            Assert.That(SnapshotOf(result), Is.EqualTo(SnapshotOf(full)));
        }
    }

    [Test]
    public async Task FileRead_Hashline_Rf001NormalizaCrlfParaSnapshotLogico()
    {
        Write("lf.txt", "one\ntwo\n");
        Write("crlf.txt", "one\r\ntwo\r\n");
        var lf = await Read("lf.txt", hashline: true);
        var crlf = await Read("crlf.txt", hashline: true);

        Assert.That(SnapshotOf(crlf), Is.EqualTo(SnapshotOf(lf)));
    }

    [Test]
    public async Task HashlineEdit_MoveParaDentroDaOrigem_Ac007RejeitaSemEscrever()
    {
        const string original = "one\ntwo\nthree\nfour\n";
        Write("a.txt", original);
        var read = await Read("a.txt", hashline: true);

        var result = await HashlineEdit("a.txt", SnapshotOf(read)!, new object[]
        {
            new { op = "move", start = 2, end = 3, before = 3 },
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("destino do move dentro"));
            Assert.That(ReadText("a.txt"), Is.EqualTo(original));
        }
    }

    [Test]
    public async Task FileEdit_ExpectedHashValido_Ac006PreservaComportamentoExistente()
    {
        Write("a.txt", "one\ntwo\n");
        var read = await Read("a.txt", hashline: true);
        var tool = new FileEditBuiltinTool();
        var args = JsonSerializer.Serialize(new
        {
            path = "a.txt",
            old_string = "two",
            new_string = "TWO",
            expected_hash = SnapshotOf(read),
        });

        var result = await tool.ExecuteAsync(
            JsonDocument.Parse(args).RootElement,
            new BuiltinToolContext("u", "c", "r", _workdir, _workdir),
            CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("editado"));
            Assert.That(ReadText("a.txt"), Is.EqualTo("one\nTWO\n"));
        }
    }

    [Test]
    public async Task HashlineEdit_Lsp_Ac009RetornaFeedbackPosEdicao()
    {
        Write("broken.py", "def broken(:\n");
        var read = await Read("broken.py", hashline: true);
        await using var lsp = new LspService(new LspOptions(), NullLogger<LspService>.Instance);
        var tool = new HashlineEditBuiltinTool(lsp);
        var args = JsonSerializer.Serialize(new
        {
            path = "broken.py",
            snapshot = SnapshotOf(read),
            operations = new object[]
            {
                new { op = "replace", start = 1, end = 1, text = "def ok():\n    pass" },
            },
        });

        var result = await tool.ExecuteAsync(
            JsonDocument.Parse(args).RootElement,
            new BuiltinToolContext("u", "c", "r", _workdir, _workdir),
            CancellationToken.None);

        Assert.That(result.Text, Does.Contain("[lsp]"));
    }

    [Test]
    public async Task FileRead_HashlineBatch_Ac002HerdaFlagGlobalPorItem()
    {
        Write("a.txt", "one\n");
        Write("b.txt", "two\n");
        Write("c.txt", "three\n");
        var tool = new FileReadBuiltinTool(null!, null!);
        var args = JsonSerializer.Serialize(new
        {
            hashline = true,
            paths = new object[]
            {
                new { path = "a.txt" },
                new { path = "b.txt", hashline = true },
                new { path = "c.txt", hashline = false },
            },
        });
        var result = await tool.ExecuteAsync(
            JsonDocument.Parse(args).RootElement,
            new BuiltinToolContext("u", "c", "r", _workdir, _workdir),
            CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("[a.txt#"));
            Assert.That(result.Text, Does.Contain("[b.txt#"));
            Assert.That(result.Text, Does.Not.Contain("[c.txt#"));
        }
    }

    [Test]
    public async Task HashlineEdit_RejeicoesDeEntrada_NaoEscrevem()
    {
        Write("bin.txt", "a\0b");
        var tool = new HashlineEditBuiltinTool();
        var missing = await tool.ExecuteAsync(
            JsonDocument.Parse("{}").RootElement,
            new BuiltinToolContext("u", "c", "r", _workdir, _workdir),
            CancellationToken.None);
        var reference = await HashlineEdit("ref://docs/a.txt", "snapshot", [new { op = "delete", start = 1, end = 1 }]);
        var absent = await HashlineEdit("missing.txt", "snapshot", [new { op = "delete", start = 1, end = 1 }]);
        var binary = await HashlineEdit("bin.txt", "snapshot", [new { op = "delete", start = 1, end = 1 }]);
        var outside = await HashlineEdit("../outside.txt", "snapshot", [new { op = "delete", start = 1, end = 1 }]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(missing.Text, Does.Contain("obrigatórios"));
            Assert.That(reference.Text, Does.Contain("somente-leitura"));
            Assert.That(absent.Text, Does.Contain("não existe"));
            Assert.That(binary.Text, Does.Contain("binário"));
            Assert.That(outside.Text, Does.Not.Contain("editado"));
        }
    }

    [Test]
    public async Task HashlineEdit_SnapshotEmBranco_ERejeitadoComoObrigatorio()
    {
        var result = await HashlineEdit("a.txt", "   ", [new { op = "delete", start = 1, end = 1 }]);
        Assert.That(result.Text, Does.Contain("obrigatórios"));
    }

    [Test]
    public async Task HashlineEdit_ArquivoGrandeDemais_ERejeitadoAntesDeLer()
    {
        var path = Path.Join(_workdir, "large.txt");
        await using (var stream = new FileStream(path, FileMode.Create))
        {
            stream.SetLength(WorkspaceFiles.MaxFileBytes + 1);
        }
        var result = await HashlineEdit("large.txt", "snapshot", [new { op = "delete", start = 1, end = 1 }]);
        Assert.That(result.Text, Does.Contain("excede"));
    }

    [Test]
    public async Task HashlineEdit_FormaDeOperacoesInvalidas_ERejeitadaSemEscrever()
    {
        const string original = "one\ntwo\nthree\n";
        Write("a.txt", original);
        var snapshot = SnapshotOf(await Read("a.txt", hashline: true))!;
        var cases = new (object[] Operations, string Expected)[]
        {
            ([], "operations' vazio"),
            (["bad"], "objeto esperado"),
            ([new { op = "bad" }], "inválida"),
            ([new { op = "replace", start = 1, text = "x" }], "exige start/end"),
            ([new { op = "insert", before = 1, after = 1, text = "x" }], "nunca os dois"),
            ([new { op = "insert", before = 1, start = 1, text = "x" }], "não aceita start/end"),
            ([new { op = "insert", text = "x" }], "exige before ou after"),
            ([new { op = "replace", start = 1, end = 1 }], "exige text"),
        };
        foreach (var (operations, expected) in cases)
        {
            var result = await HashlineEdit("a.txt", snapshot, operations);
            Assert.That(result.Text, Does.Contain(expected), expected);
        }
        Assert.That(ReadText("a.txt"), Is.EqualTo(original));
    }

    [Test]
    public async Task HashlineEdit_LimitesLogicosInvalidos_NaoEscrevem()
    {
        const string original = "one\ntwo\nthree\n";
        Write("a.txt", original);
        var snapshot = SnapshotOf(await Read("a.txt", hashline: true))!;
        var cases = new (object[] Operations, string Expected)[]
        {
            ([new { op = "delete", start = 0, end = 1 }], "fora do arquivo"),
            ([new { op = "delete", start = 3, end = 2 }], "start deve ser <= end"),
            ([new { op = "insert", before = 4, text = "x" }], "âncora 4 fora do arquivo"),
            ([new { op = "move", start = 1, end = 1, after = 4 }], "âncora 4 fora do arquivo"),
            ([new { op = "delete", start = 2, end = 3 }, new { op = "insert", before = 3, text = "x" }], "destino do insert dentro"),
        };
        foreach (var (operations, expected) in cases)
        {
            var result = await HashlineEdit("a.txt", snapshot, operations);
            Assert.That(result.Text, Does.Contain(expected), expected);
        }
        Assert.That(ReadText("a.txt"), Is.EqualTo(original));
    }

    [Test]
    public async Task HashlineEdit_ArquivoVazioRejeitaEInsercoesNaMesmaBordaPreservamOrdem()
    {
        Write("empty.txt", string.Empty);
        var emptySnapshot = HashlineSnapshot.Compute(string.Empty);
        var empty = await HashlineEdit("empty.txt", emptySnapshot,
            [new { op = "insert", before = 1, text = "x" }]);
        Assert.That(empty.Text, Does.Contain("arquivo vazio"));

        Write("a.txt", "one\ntwo\n");
        var snapshot = SnapshotOf(await Read("a.txt", hashline: true))!;
        await HashlineEdit("a.txt", snapshot,
        [
            new { op = "insert", before = 2, text = "first" },
            new { op = "insert", before = 2, text = "second" },
        ]);
        Assert.That(ReadText("a.txt"), Is.EqualTo("one\nfirst\nsecond\ntwo\n"));
    }

    [Test]
    public async Task HashlineEdit_ArquivoSecretoERejeitadoAntesDeLer()
    {
        Write(".env", "TOKEN=secret");
        var result = await HashlineEdit(".env", "qualquer",
            [new { op = "replace", start = 1, end = 1, text = "x" }]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("credenciais").Or.Contain("secret"));
            Assert.That(ReadText(".env"), Is.EqualTo("TOKEN=secret"));
        }
    }

    private void Write(string path, string content) =>
        File.WriteAllText(Path.Join(_workdir, path), content);

    private string ReadText(string path) =>
        File.ReadAllText(Path.Join(_workdir, path));

    private async Task<BuiltinToolResult> Read(string path, bool hashline)
    {
        var tool = new FileReadBuiltinTool(null!, null!);
        var args = JsonSerializer.Serialize(new { path, hashline });
        return await tool.ExecuteAsync(
            JsonDocument.Parse(args).RootElement,
            new BuiltinToolContext("u", "c", "r", _workdir, _workdir),
            CancellationToken.None);
    }


    private async Task<BuiltinToolResult> HashlineEdit(
        string path, string snapshot, object[] operations)
    {
        var tool = new HashlineEditBuiltinTool();
        var args = JsonSerializer.Serialize(new { path, snapshot, operations });
        return await tool.ExecuteAsync(
            JsonDocument.Parse(args).RootElement,
            new BuiltinToolContext("u", "c", "r", _workdir, _workdir),
            CancellationToken.None);
    }

    private static string? NewSnapshotOf(BuiltinToolResult result)
    {
        if (result.Result is null)
        {
            return null;
        }
        using var newDoc = JsonDocument.Parse(JsonSerializer.Serialize(result.Result));
        return newDoc.RootElement.TryGetProperty("newSnapshot", out var snapshot)
            ? snapshot.GetString() : null;
    }

    private static string? SnapshotOf(BuiltinToolResult result)
    {
        if (result.Result is null)
        {
            return null;
        }
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(result.Result));
        return doc.RootElement.TryGetProperty("snapshot", out var snapshot)
            ? snapshot.GetString() : null;
    }
}
