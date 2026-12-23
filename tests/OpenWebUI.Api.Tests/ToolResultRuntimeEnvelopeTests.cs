using System.Text;
using System.Text.Json;
using NUnit.Framework;
using OpenWebUI.Infrastructure.ChatTools;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261223-tool-result-runtime-envelope: adaptador legado do envelope
/// aditivo de tool_result — preservação de campos, identidade/correlação,
/// contadores unicode e truncamento honesto.
/// </summary>
[TestFixture]
public class ToolResultRuntimeEnvelopeTests
{
    private static JsonElement Objeto(object value) =>
        JsonSerializer.SerializeToElement(value);

    private static JsonElement Runtime(JsonElement adapted) =>
        adapted.GetProperty("runtime");

    [Test]
    public void Adapta_ObjetoLegado_PreservaCamposEAdicionaRuntime()
    {
        var legacy = Objeto(new
        {
            tasks = new[] { new { content = "tarefa", status = "pending" } },
            truncated = true,
            outputPath = "tool-output/tool_x.txt",
            totalLines = 120,
            totalBytes = 8192,
        });
        var output = "oké 😊";

        var adapted = ToolResultRuntimeEnvelope.Apply(
            legacy, "call-1", "builtin:todo_write", "success", 7,
            output, outputTruncated: true, originalOutputChars: 500);

        Assert.Multiple(() =>
        {
            Assert.That(adapted.GetProperty("tasks").GetArrayLength(), Is.EqualTo(1));
            Assert.That(adapted.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(adapted.GetProperty("outputPath").GetString(),
                Is.EqualTo("tool-output/tool_x.txt"));
            var runtime = Runtime(adapted);
            Assert.That(runtime.GetProperty("schemaVersion").GetInt32(), Is.EqualTo(1));
            Assert.That(runtime.GetProperty("invocationId").GetString(), Is.EqualTo("call-1"));
            Assert.That(runtime.GetProperty("tool").GetString(), Is.EqualTo("builtin:todo_write"));
            Assert.That(runtime.GetProperty("status").GetString(), Is.EqualTo("success"));
            Assert.That(runtime.GetProperty("wallTimeMs").GetInt64(), Is.EqualTo(7));
            var outputInfo = runtime.GetProperty("output");
            Assert.That(outputInfo.GetProperty("chars").GetInt32(), Is.EqualTo(output.Length));
            Assert.That(outputInfo.GetProperty("bytes").GetInt32(),
                Is.EqualTo(Encoding.UTF8.GetByteCount(output)));
            Assert.That(outputInfo.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(outputInfo.GetProperty("truncationKnown").GetBoolean(), Is.True);
            Assert.That(outputInfo.GetProperty("originalChars").GetInt32(), Is.EqualTo(500));
            Assert.That(outputInfo.GetProperty("outputPath").GetString(),
                Is.EqualTo("tool-output/tool_x.txt"));
            Assert.That(outputInfo.GetProperty("totalLines").GetInt32(), Is.EqualTo(120));
            Assert.That(outputInfo.GetProperty("totalBytes").GetInt32(), Is.EqualTo(8192));
        });
    }

    [Test]
    public void Adapta_ResultadoNulo_CriaObjetoComTruncamentoDesconhecido()
    {
        var adapted = ToolResultRuntimeEnvelope.Apply(
            null, "call-null", "mcp__srv__tool", "success", 0, "saída");

        Assert.Multiple(() =>
        {
            Assert.That(adapted.ValueKind, Is.EqualTo(JsonValueKind.Object));
            Assert.That(adapted.TryGetProperty("value", out _), Is.False);
            var outputInfo = Runtime(adapted).GetProperty("output");
            Assert.That(outputInfo.GetProperty("truncated").ValueKind,
                Is.EqualTo(JsonValueKind.Null));
            Assert.That(outputInfo.GetProperty("truncationKnown").GetBoolean(), Is.False);
        });
    }

    [Test]
    public void Adapta_ResultadoPrimitivoOuArray_PreservaEmValue()
    {
        var legacy = Objeto(new[] { 1, 2 });

        var adapted = ToolResultRuntimeEnvelope.Apply(
            legacy, "call-array", "tool", "success", 1, "ok");

        Assert.Multiple(() =>
        {
            Assert.That(adapted.ValueKind, Is.EqualTo(JsonValueKind.Object));
            Assert.That(adapted.GetProperty("value").GetArrayLength(), Is.EqualTo(2));
            Assert.That(adapted.GetProperty("value")[0].GetInt32(), Is.EqualTo(1));
            Assert.That(Runtime(adapted).GetProperty("invocationId").GetString(),
                Is.EqualTo("call-array"));
        });
    }

    [Test]
    public void Adapta_TruncamentoExplicitoFalso_RegistraComoConhecido()
    {
        var adapted = ToolResultRuntimeEnvelope.Apply(
            null, "call-false", "builtin:file_read", "success", 2,
            "abc", outputTruncated: false);

        var outputInfo = Runtime(adapted).GetProperty("output");
        Assert.Multiple(() =>
        {
            Assert.That(outputInfo.GetProperty("truncated").GetBoolean(), Is.False);
            Assert.That(outputInfo.GetProperty("truncationKnown").GetBoolean(), Is.True);
        });
    }

    [Test]
    public void Adapta_MetadataLegadaSemOutputTruncated_UsaDeclaracaoExistente()
    {
        var legacy = Objeto(new { truncated = true });

        var adapted = ToolResultRuntimeEnvelope.Apply(
            legacy, "call-legacy", "builtin:shell_exec", "success", 3, "abc");

        var outputInfo = Runtime(adapted).GetProperty("output");
        Assert.Multiple(() =>
        {
            Assert.That(outputInfo.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(outputInfo.GetProperty("truncationKnown").GetBoolean(), Is.True);
        });
    }

    [Test]
    public void Adapta_OutputComSecret_NaoCopiaConteudoNemArguments()
    {
        const string output = "token secreto abc123 comando rm -rf";

        var adapted = ToolResultRuntimeEnvelope.Apply(
            null, "call-secret", "builtin:shell_exec", "success", 3,
            output, outputTruncated: false);
        var serialized = adapted.GetRawText();

        Assert.Multiple(() =>
        {
            Assert.That(serialized, Does.Not.Contain("abc123"));
            Assert.That(serialized, Does.Not.Contain("rm -rf"));
            Assert.That(serialized, Does.Not.Contain("arguments"));
        });
    }
}
