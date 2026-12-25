using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Contrato interno normalizado de finish reasons e classificação estrutural
/// de tool calls (SPEC-20261225-stream-finish-malformed-contract).
/// </summary>
[TestFixture]
public sealed class StreamParserContractTests
{
    [Test]
    public void FinishReason_Normalizacao_ReconheceVocabularioDocumentado()
    {
        // Covers RF-001/AC-01: spellings reais dos providers já implementados
        // convergem para o vocabulário canônico sem perder o valor bruto.
        Assert.Multiple(() =>
        {
            Assert.That(AgentStreamContract.NormalizeFinishReason("stop"), Is.EqualTo(ProviderFinishKind.Stop));
            Assert.That(AgentStreamContract.NormalizeFinishReason("end_turn"), Is.EqualTo(ProviderFinishKind.Stop));
            Assert.That(AgentStreamContract.NormalizeFinishReason("stop_sequence"), Is.EqualTo(ProviderFinishKind.Stop));
            Assert.That(AgentStreamContract.NormalizeFinishReason("STOP"), Is.EqualTo(ProviderFinishKind.Stop));
            Assert.That(AgentStreamContract.NormalizeFinishReason("completed"), Is.EqualTo(ProviderFinishKind.Stop));
            Assert.That(AgentStreamContract.NormalizeFinishReason("length"), Is.EqualTo(ProviderFinishKind.Length));
            Assert.That(AgentStreamContract.NormalizeFinishReason("max_tokens"), Is.EqualTo(ProviderFinishKind.Length));
            Assert.That(AgentStreamContract.NormalizeFinishReason("MAX_TOKENS"), Is.EqualTo(ProviderFinishKind.Length));
            Assert.That(AgentStreamContract.NormalizeFinishReason("tool_calls"), Is.EqualTo(ProviderFinishKind.ToolCalls));
            Assert.That(AgentStreamContract.NormalizeFinishReason("tool_use"), Is.EqualTo(ProviderFinishKind.ToolCalls));
            Assert.That(AgentStreamContract.NormalizeFinishReason("requires_action"), Is.EqualTo(ProviderFinishKind.ToolCalls));
            Assert.That(AgentStreamContract.NormalizeFinishReason("content_filter"), Is.EqualTo(ProviderFinishKind.ContentFilter));
            Assert.That(AgentStreamContract.NormalizeFinishReason("SAFETY"), Is.EqualTo(ProviderFinishKind.ContentFilter));
            Assert.That(AgentStreamContract.NormalizeFinishReason("RECITATION"), Is.EqualTo(ProviderFinishKind.ContentFilter));
            Assert.That(AgentStreamContract.NormalizeFinishReason("cancelled"), Is.EqualTo(ProviderFinishKind.Cancelled));
            Assert.That(AgentStreamContract.NormalizeFinishReason("failed"), Is.EqualTo(ProviderFinishKind.Error));
            Assert.That(AgentStreamContract.NormalizeFinishReason("cancelled"), Is.EqualTo(ProviderFinishKind.Cancelled));
            Assert.That(AgentStreamContract.NormalizeFinishReason("failed"), Is.EqualTo(ProviderFinishKind.Error));
        });
    }

    [Test]
    public void FinishReason_DesconhecidaOuAusente_NuncaViraLength()
    {
        // Covers RF-001/AC-02/AC-03: fallback conservador não aciona continuação.
        Assert.Multiple(() =>
        {
            Assert.That(AgentStreamContract.NormalizeFinishReason(null), Is.EqualTo(ProviderFinishKind.None));
            Assert.That(AgentStreamContract.NormalizeFinishReason(""), Is.EqualTo(ProviderFinishKind.None));
            Assert.That(AgentStreamContract.NormalizeFinishReason("not_length_reason"), Is.EqualTo(ProviderFinishKind.Unknown));
            Assert.That(AgentStreamContract.NormalizeFinishReason("LENGTH"), Is.EqualTo(ProviderFinishKind.Unknown));
            Assert.That(AgentStreamContract.NormalizeFinishReason(" length "), Is.EqualTo(ProviderFinishKind.Unknown));
            Assert.That(ProviderRetryPolicy.IsLengthFinish("not_length_reason"), Is.False);
            Assert.That(ProviderRetryPolicy.IsLengthFinish(null), Is.False);
        });
    }

    [Test]
    public void Completion_FinishKind_PreservaRawEExpoeNormalizado()
    {
        // Covers RF-001/RF-003: evidence bruta permanece e a decisão interna
        // passa pelo kind canônico.
        var completion = new ProviderCompletion(
            string.Empty, [], "[]", FinishReason: "max_tokens");

        Assert.Multiple(() =>
        {
            Assert.That(completion.FinishReason, Is.EqualTo("max_tokens"));
            Assert.That(completion.FinishKind, Is.EqualTo(ProviderFinishKind.Length));
            Assert.That(ProviderRetryPolicy.IsLengthFinish(completion.FinishReason), Is.True);
        });
    }

    [Test]
    public void ToolCall_ParseKind_ClassificaValidoInvalidoETruncado()
    {
        // Covers RF-002/AC-04/AC-05/AC-06: precedence estrutural segura.
        var valid = new ProviderToolCall("call-1", "shell", "{\"command\":\"echo ok\"}");
        var invalid = new ProviderToolCall("call-2", "shell", "{\"command\":");
        var truncated = new ProviderToolCall(
            "call-3", "shell", "{\"command\":", OutputTruncated: true);
        var truncatedValidJson = new ProviderToolCall(
            "call-4", "shell", "{}", OutputTruncated: true);

        Assert.Multiple(() =>
        {
            Assert.That(valid.ParseKind, Is.EqualTo(ToolCallParseKind.Valid));
            Assert.That(invalid.ParseKind, Is.EqualTo(ToolCallParseKind.InvalidJson));
            Assert.That(truncated.ParseKind, Is.EqualTo(ToolCallParseKind.OutputTruncated));
            Assert.That(truncatedValidJson.ParseKind, Is.EqualTo(ToolCallParseKind.OutputTruncated));
            Assert.That(AgentStreamContract.ClassifyToolCallParse("shell", "   ", false),
                Is.EqualTo(ToolCallParseKind.Valid));
            Assert.That(AgentStreamContract.ClassifyToolCallParse("", "{}", false),
                Is.EqualTo(ToolCallParseKind.MissingName));
        });
    }

    [Test]
    public void ToolCall_ParseKind_NaoCarregaArgumentsOuConteudo()
    {
        // Covers RF-002: o resultado é enum estrutural, sem string derivada
        // dos arguments; mesmo valores sensíveis não retornam no contrato.
        const string sensitive = "{\"token\":\"segredo\",\"path\":\"/tmp/x\"}";
        var kind = AgentStreamContract.ClassifyToolCallParse("shell", sensitive, false);
        var rendered = kind.ToString();

        Assert.Multiple(() =>
        {
            Assert.That(kind, Is.EqualTo(ToolCallParseKind.Valid));
            Assert.That(rendered, Does.Not.Contain("segredo"));
            Assert.That(rendered, Does.Not.Contain("/tmp/x"));
        });
    }
}
