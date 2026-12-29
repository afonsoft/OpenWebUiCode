using System.Text;
using System.Text.Json;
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
            outputHandle = "tool-output://0123456789abcdef0123456789abcdef",
            totalLines = 120,
            totalBytes = 8192,
        });
        var output = "oké 😊";

        var adapted = ToolResultRuntimeEnvelope.Apply(
            legacy, "call-1", "builtin:todo_write", "success", 7,
            output, outputTruncated: true, originalOutputChars: 500);

        using (Assert.EnterMultipleScope())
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
            Assert.That(outputInfo.GetProperty("outputHandle").GetString(),
                Is.EqualTo("tool-output://0123456789abcdef0123456789abcdef"));
            Assert.That(outputInfo.GetProperty("totalLines").GetInt32(), Is.EqualTo(120));
            Assert.That(outputInfo.GetProperty("totalBytes").GetInt32(), Is.EqualTo(8192));
        }
    }

    [Test]
    public void Adapta_ProviderCallIdSeguro_ProjetaCorrelacaoSemSubstituirInvocation()
    {
        // Covers SPEC-20261224-tool-invocation-identity RF-003/RF-004/AC-02.
        var adapted = ToolResultRuntimeEnvelope.Apply(
            null, "inv-0123456789abcdef0123456789abcdef", "tool", "success", 1,
            "ok", providerCallId: "call-provider_1");

        var runtime = Runtime(adapted);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(runtime.GetProperty("invocationId").GetString(),
                Is.EqualTo("inv-0123456789abcdef0123456789abcdef"));
            Assert.That(runtime.GetProperty("providerCallId").GetString(),
                Is.EqualTo("call-provider_1"));
        }
    }

    [TestCase("CALL com espaços")]
    [TestCase("CALL\nCOM-CONTROLE")]
    [TestCase("")]
    public void Adapta_ProviderCallIdInseguro_OmiteSomenteCorrelacao(string providerCallId)
    {
        // Covers SPEC-20261224-tool-invocation-identity RF-003/AC-05.
        var adapted = ToolResultRuntimeEnvelope.Apply(
            null, "inv-0123456789abcdef0123456789abcdef", "tool", "success", 1,
            "ok", providerCallId: providerCallId);

        var runtime = Runtime(adapted);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(runtime.GetProperty("invocationId").GetString(),
                Is.EqualTo("inv-0123456789abcdef0123456789abcdef"));
            Assert.That(runtime.TryGetProperty("providerCallId", out _), Is.False);
        }
    }

    [Test]
    public void Adapta_ResultadoNulo_CriaObjetoComTruncamentoDesconhecido()
    {
        var adapted = ToolResultRuntimeEnvelope.Apply(
            null, "call-null", "mcp__srv__tool", "success", 0, "saída");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(adapted.ValueKind, Is.EqualTo(JsonValueKind.Object));
            Assert.That(adapted.TryGetProperty("value", out _), Is.False);
            var outputInfo = Runtime(adapted).GetProperty("output");
            Assert.That(outputInfo.GetProperty("truncated").ValueKind,
                Is.EqualTo(JsonValueKind.Null));
            Assert.That(outputInfo.GetProperty("truncationKnown").GetBoolean(), Is.False);
        }
    }

    private static readonly int[] int32Array = new[] { 1, 2 };

    [Test]
    public void Adapta_ResultadoPrimitivoOuArray_PreservaEmValue()
    {
        var legacy = Objeto(int32Array);

        var adapted = ToolResultRuntimeEnvelope.Apply(
            legacy, "call-array", "tool", "success", 1, "ok");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(adapted.ValueKind, Is.EqualTo(JsonValueKind.Object));
            Assert.That(adapted.GetProperty("value").GetArrayLength(), Is.EqualTo(2));
            Assert.That(adapted.GetProperty("value")[0].GetInt32(), Is.EqualTo(1));
            Assert.That(Runtime(adapted).GetProperty("invocationId").GetString(),
                Is.EqualTo("call-array"));
        }
    }

    [Test]
    public void Adapta_TruncamentoExplicitoFalso_RegistraComoConhecido()
    {
        var adapted = ToolResultRuntimeEnvelope.Apply(
            null, "call-false", "builtin:file_read", "success", 2,
            "abc", outputTruncated: false);

        var outputInfo = Runtime(adapted).GetProperty("output");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outputInfo.GetProperty("truncated").GetBoolean(), Is.False);
            Assert.That(outputInfo.GetProperty("truncationKnown").GetBoolean(), Is.True);
        }
    }

    [Test]
    public void Adapta_MetadataLegadaSemOutputTruncated_UsaDeclaracaoExistente()
    {
        var legacy = Objeto(new { truncated = true });

        var adapted = ToolResultRuntimeEnvelope.Apply(
            legacy, "call-legacy", "builtin:shell_exec", "success", 3, "abc");

        var outputInfo = Runtime(adapted).GetProperty("output");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outputInfo.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(outputInfo.GetProperty("truncationKnown").GetBoolean(), Is.True);
        }
    }

    [Test]
    public void Adapta_OutputComSecret_NaoCopiaConteudoNemArguments()
    {
        const string output = "token secreto abc123 comando rm -rf";

        var adapted = ToolResultRuntimeEnvelope.Apply(
            null, "call-secret", "builtin:shell_exec", "success", 3,
            output, outputTruncated: false);
        var serialized = adapted.GetRawText();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(serialized, Does.Not.Contain("abc123"));
            Assert.That(serialized, Does.Not.Contain("rm -rf"));
            Assert.That(serialized, Does.Not.Contain("arguments"));
        }
    }

    [Test]
    public void Adapta_ValidationErrorLegado_ExpoeErroCanonicoSemMensagem()
    {
        // Covers SPEC-20261223-tool-error-taxonomy RF-001/RF-002.
        var legacy = Objeto(new
        {
            validationError = true,
            retryable = true,
            reason = "tool_arguments_invalid",
        });

        var adapted = ToolResultRuntimeEnvelope.Apply(
            legacy, "call-invalid", "builtin:shell_exec", "error", 2,
            "Erro: arguments da tool não correspondem ao schema; path=/tmp/x token abc123");

        var runtime = Runtime(adapted);
        var error = runtime.GetProperty("error");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error.GetProperty("code").GetString(),
                Is.EqualTo("tool_arguments_invalid"));
            Assert.That(error.GetProperty("retryable").GetBoolean(), Is.True);
            Assert.That(error.GetRawText(), Does.Not.Contain("/tmp/x"));
            Assert.That(error.GetRawText(), Does.Not.Contain("abc123"));
            Assert.That(error.GetRawText(), Does.Not.Contain("arguments da tool"));
        }
    }

    [Test]
    public void Adapta_ErrorCodeLegado_ExpoeErroCanonico()
    {
        // Covers SPEC-20261223-tool-error-taxonomy RF-001/RF-003.
        var legacy = Objeto(new
        {
            errorCode = "tool_timeout",
            errorRetryable = true,
        });

        var adapted = ToolResultRuntimeEnvelope.Apply(
            legacy, "call-timeout", "http_tool", "error", 30_000, "Erro de transporte");

        var error = Runtime(adapted).GetProperty("error");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error.GetProperty("code").GetString(), Is.EqualTo("tool_timeout"));
            Assert.That(error.GetProperty("retryable").GetBoolean(), Is.True);
            Assert.That(error.GetRawText(), Does.Not.Contain("transporte"));
        }
    }

    [Test]
    public void Adapta_ValidationReasonMalformado_NaoInventaCodigo()
    {
        // Covers SPEC-20261223-tool-error-taxonomy RF-001/RF-004.
        var legacy = Objeto(new
        {
            validationError = true,
            retryable = true,
            reason = "../segredo com espaços",
        });

        var adapted = ToolResultRuntimeEnvelope.Apply(
            legacy, "call-invalid-reason", "tool", "error", 1, "Erro");

        Assert.That(Runtime(adapted).TryGetProperty("error", out _), Is.False);
    }

    [Test]
    public void Adapta_SuccessSemClassificacao_NaoFabricaErro()
    {
        // Covers SPEC-20261223-tool-error-taxonomy RF-001/RF-004.
        var adapted = ToolResultRuntimeEnvelope.Apply(
            null, "call-ok", "builtin:file_read", "success", 1, "ok");

        Assert.That(Runtime(adapted).TryGetProperty("error", out _), Is.False);
    }
}
