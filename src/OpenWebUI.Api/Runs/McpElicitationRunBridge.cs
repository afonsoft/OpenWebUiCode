using System.Text.Json;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Application.Interfaces;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Runs;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Runs;

/// <summary>
/// Ponte de elicitation MCP para execuções mediadas por run
/// (SPEC-20261227-mcp-elicitation-bridge RF-002): traduz o form validado
/// para o gate canônico de perguntas (fato durável, evento vivo, espera do
/// dono) e converte a decisão em reply estruturado. Extraída do executor
/// para ser testável isoladamente — as dependências são os serviços
/// concretos da run, e a espera chega como delegate para o executor
/// controlar keepalive/registro da pendência. Respostas vão para um server
/// externo, então são sempre decisão do dono: nunca afirmativa fabricada.
/// </summary>
internal sealed class McpElicitationRunBridge(
    RunEventWriter runEvents,
    ChatRunBroadcaster broadcaster,
    AgentRunEventBus runBus,
    Func<string, RunQuestionAskedEvent, CancellationToken,
        Task<ChatRunApprovals.ApprovalResult>> waitFactory,
    ChatRun run) : IMcpElicitationBridge
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<McpElicitationReply> ElicitAsync(
        McpElicitationForm form, CancellationToken ct)
    {
        var items = McpElicitationQuestionMapper.ToItems(form);
        if (items.Count == 0)
        {
            return new McpElicitationReply(McpElicitationReplyKind.Declined);
        }
        // SEC: opções/headers também são texto não-confiável do server —
        // o payload vivo recebe o mesmo tratamento da pergunta.
        items = [.. McpElicitationQuestionMapper.SanitizeItems(
            items, ChatRunExecutor.Scrub, ChatRunExecutor.PreviewChars)];
        // callId sintético por pedido — correlação entre fato durável,
        // evento e endpoint de resolução; o recovery conservador de
        // restart trata gates órfãos como cancelamento (fail-closed).
        var callId = "mcpelicit-" + Guid.NewGuid().ToString("N")[..16];
        var single = items.Count == 1;
        var first = items[0];
        var asked = new RunQuestionAskedEvent(
            callId,
            ChatRunExecutor.Scrub(ChatRunExecutor.Truncate(first.Question, ChatRunExecutor.PreviewChars)),
            first.Options, first.Multiple,
            single ? null : items.Select(i => i with
            {
                Question = ChatRunExecutor.Scrub(
                    ChatRunExecutor.Truncate(i.Question, ChatRunExecutor.PreviewChars))
            }).ToArray(),
            "mcp:elicitation");
        await runEvents.AppendRequiredAsync(run.Id,
            RunEventWriter.Types.ApprovalGateOpened,
            new
            {
                callId,
                gate = "mcp_elicitation",
                toolName = "mcp:elicitation",
                argPattern = "*",
                canRemember = false,
                asked = ChatRunExecutor.SanitizeDurableQuestionPayload(asked),
            }, ct);
        var wait = waitFactory(callId, asked, ct);
        broadcaster.Publish(run.Id,
            $"event: status\ndata: {JsonSerializer.Serialize(new RunPhaseEvent("awaiting_approval", "mcp:elicitation"), JsonOptions)}");
        broadcaster.Publish(run.Id,
            $"event: question_asked\ndata: {JsonSerializer.Serialize(asked, JsonOptions)}");
        await runBus.PublishAsync(
            new AgentRunEvent(
                run.Id, run.ChatId, run.UserId, "run.question_asked",
                JsonSerializer.Serialize(asked, JsonOptions)),
            ct);
        var result = await wait;

        if (!result.Approved)
        {
            return new McpElicitationReply(
                result.DenialReason is ChatRunApprovals.ApprovalDenialReason.Rejected
                    ? McpElicitationReplyKind.Declined
                    : McpElicitationReplyKind.Cancelled);
        }
        if (string.IsNullOrWhiteSpace(result.Message)
            || !McpElicitationQuestionMapper.TryExtractAnswers(
                result.Message, items.Count, out var answers))
        {
            // Resposta fora do contrato do form não vira conteúdo — o
            // server recebe decline, nunca dado malformado.
            return new McpElicitationReply(McpElicitationReplyKind.Declined);
        }
        return new McpElicitationReply(McpElicitationReplyKind.Answered, answers);
    }
}
