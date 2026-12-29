using System.Text.Json;
using NUnit.Framework;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Tools;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261204-resilient-edit-matching: exact-first plus deterministic
/// line-trimmed/block-anchor fallbacks with ambiguity guards.
/// </summary>
[TestFixture, IsolateEnvironment]
public sealed class ResilientEditMatchingTests
{
    private string _workdir = null!;

    [SetUp]
    public void SetUp()
    {
        _workdir = Path.Join(TestContext.CurrentContext.WorkDirectory,
            "resilient-edit-" + Guid.NewGuid().ToString("N")[..8]);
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
    public async Task ExactMatch_Rf001_PreservaComportamentoEReportaExact()
    {
        Write("a.cs", "var x = 1;\nvar y = 2;\n");
        var result = await Edit("a.cs", "var x = 1;", "var x = 3;");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read("a.cs"), Does.Contain("var x = 3;"));
            Assert.That(result.Text, Does.Contain("match_strategy=exact"));
            Assert.That(JsonSerializer.Serialize(result.Result), Does.Contain("exact"));
        }
    }


    [Test]
    public async Task ExactMatch_Rf001_TemPrioridadeMesmoComMaisCandidatosFallback()
    {
        Write("a.cs", "var x = 1;\nUse(x);\nvar x = 1;\n    Use(x);\n");
        var result = await Edit("a.cs", "var x = 1;\nUse(x);", "var x = 3;\nUse(x);");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read("a.cs"), Is.EqualTo("var x = 3;\nUse(x);\nvar x = 1;\n    Use(x);\n"));
            Assert.That(result.Text, Does.Contain("match_strategy=exact"));
        }
    }

    [Test]
    public async Task LineTrimmed_Ac001WhitespaceDivergente_AplicaPreservandoIndentacao()
    {
        Write("a.cs", "void M()\n{\n    var x = 1;\n    Use(x);\n}\n");
        var result = await Edit("a.cs", "var x = 1;\nUse(x);", "var x = 2;\nUse(x);");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read("a.cs"), Does.Contain("    var x = 2;\n    Use(x);"));
            Assert.That(result.Text, Does.Contain("match_strategy=line_trimmed"));
        }
    }

    [Test]
    public async Task BlockAnchor_Rf003_IgnoraLinhaWhitespaceOnlyDivergente()
    {
        Write("a.cs", "public int Alpha()\n{\n    var x = 1;\n\n    return x;\n}\n");
        var result = await Edit(
            "a.cs",
            "public int Alpha()\n{\nvar x = 1;\nreturn x;\n}",
            "public int Alpha()\n{\nvar x = 2;\nreturn x;\n}");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read("a.cs"), Does.Contain("    var x = 2;"));
            Assert.That(result.Text, Does.Contain("match_strategy=block_anchor"));
        }
    }

    [Test]
    public async Task FallbackAmbiguo_Ac002_NaoMutaERetornaAmbiguidade()
    {
        const string content = "\tvar x = 1;\n\tvar x = 1;\n";
        Write("a.cs", content);
        var result = await Edit("a.cs", "  var x = 1;", "  var x = 2;");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read("a.cs"), Is.EqualTo(content));
            Assert.That(result.Text, Does.Contain("ambíguo").IgnoreCase);
        }
    }


    [Test]
    public async Task LineTrimmed_Ac001WhitespaceFinalDivergente_AplicaUmaSubstituicao()
    {
        Write("a.cs", "var x = 1;   \nvar y = 2;\n");
        var result = await Edit("a.cs", "var x = 1;\nvar y = 2;", "var x = 3;\nvar y = 2;");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read("a.cs"), Is.EqualTo("var x = 3;\nvar y = 2;\n"));
            Assert.That(result.Text, Does.Contain("match_strategy=line_trimmed"));
        }
    }


    [Test]
    public async Task LineTrimmed_EdgeCrlf_NormalizaReplacementParaNewlineDoArquivo()
    {
        Write("a.cs", "var x = 1;\r\nvar y = 2;\r\n");
        var result = await Edit("a.cs", "var x = 1;\nvar y = 2;", "var x = 3;\nvar y = 2;");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read("a.cs"), Is.EqualTo("var x = 3;\r\nvar y = 2;\r\n"));
            Assert.That(result.Text, Does.Contain("match_strategy=line_trimmed"));
        }
    }

    [Test]
    public async Task BlockAnchorAmbiguo_Rf003_NaoMuta()
    {
        const string block = "public int Alpha()\n{\n    var x = 1;\n\n    return x;\n}\n";
        Write("a.cs", block + block);
        var result = await Edit(
            "a.cs",
            "public int Alpha()\n{\nvar x = 1;\nreturn x;\n}",
            "public int Alpha()\n{\nvar x = 2;\nreturn x;\n}");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read("a.cs"), Is.EqualTo(block + block));
            Assert.That(result.Text, Does.Contain("block_anchor").And.Contain("ambíguo"));
        }
    }

    [Test]
    public async Task SemMatch_Ac004_ErroPreservaDiagnosticoUtil()
    {
        const string content = "var x = 1;\n";
        Write("a.cs", content);
        var result = await Edit("a.cs", "var z = 9;", "var z = 10;");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Read("a.cs"), Is.EqualTo(content));
            Assert.That(result.Text, Does.Contain("old_string"));
            Assert.That(result.Text, Does.Contain("exato"));
            Assert.That(result.Text, Does.Contain("fallback"));
        }
    }

    private void Write(string path, string content) =>
        File.WriteAllText(Path.Join(_workdir, path), content);

    private string Read(string path) =>
        File.ReadAllText(Path.Join(_workdir, path));

    private async Task<BuiltinToolResult> Edit(string path, string oldString, string newString)
    {
        var tool = new FileEditBuiltinTool();
        var args = JsonSerializer.Serialize(new
        {
            path,
            old_string = oldString,
            new_string = newString,
        });
        return await tool.ExecuteAsync(
            JsonDocument.Parse(args).RootElement,
            new BuiltinToolContext("u", "c", "r", _workdir, _workdir),
            CancellationToken.None);
    }
}
