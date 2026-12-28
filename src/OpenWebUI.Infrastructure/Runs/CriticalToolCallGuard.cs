using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using OpenWebUI.Application.Interfaces;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.Runs;

/// <summary>
/// Interceptor pre-dispatch das regras críticas de stream/tool call
/// (SPEC-20261205-stream-correction RF-002/RF-004/RF-005): rewrite só usa o
/// reparo determinístico existente; veto devolve instrução curta ao modelo e a
/// assinatura hash da intervenção é persistida na config da run para impedir
/// loop de retry mesmo após compaction. Nunca registra arguments completos.
/// </summary>
public sealed class CriticalToolCallGuard(
    IConfiguration configuration,
    ConfigService? config = null) : IRunInterceptor
{
    private readonly ConcurrentDictionary<string, int> _memoryCounts = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _counterGate = new(1, 1);

    private int MaxRepeats { get; } =
        int.TryParse(configuration["interceptors.critical_tool_guard.max_repeats"], out var n)
            ? Math.Max(1, n) : 2;

    /// <inheritdoc />
    public int Order => 50;

    /// <summary>
    /// Processa o evento de ferramenta chamada de forma assíncrona.
    /// </summary>
    public async Task<ToolCallDecision> OnToolCallAsync(
        ToolCallContext ctx, CancellationToken ct)
    {
        var decision = StreamInterventionRuleService.Evaluate(
            ctx.ToolName, ctx.ArgumentsJson, partial: false);
        if (decision.Action == StreamInterventionAction.Pass)
        {
            return ToolCallDecision.Pass;
        }
        if (decision.Action != StreamInterventionAction.Veto
            && decision.Action != StreamInterventionAction.Rewrite)
        {
            return ToolCallDecision.Pass;
        }

        var signature = Signature(ctx);
        var count = await NextCountAsync(ctx.RunId, signature, ct);
        var truncatedRewrite = ctx.OutputTruncated
            && decision.Action == StreamInterventionAction.Rewrite;
        if (!truncatedRewrite
            && decision.Action == StreamInterventionAction.Rewrite)
        {
            if (decision.RewriteArgsJson is { } rewriteJson
                && count <= MaxRepeats)
            {
                return ToolCallDecision.Rewrite(rewriteJson);
            }
        }

        var corrective = truncatedRewrite
            ? "stream_intervention.output_truncated_tool_call: os arguments foram "
                + "cortados pelo limite de output do provider e a chamada não foi "
                + "executada. Reemita a tool call completa, sem presumir que o "
                + "conteúdo parcial foi aplicado."
            : $"stream_intervention.{decision.Code}: {decision.Reason} "
                + "Corrija os arguments e tente uma nova chamada; não repita a chamada original.";
        if (count > MaxRepeats)
        {
            corrective = truncatedRewrite
                ? $"stream_intervention.final.output_truncated_tool_call: a mesma chamada "
                    + $"truncada foi repetida {count} vezes. Pare de tentar essa tool call "
                    + "e explique o bloqueio ou mude de abordagem."
                : $"stream_intervention.final.{decision.Code}: a mesma intervenção "
                    + $"foi repetida {count} vezes. Pare de tentar essa tool call e explique "
                    + "o bloqueio ou mude de abordagem.";
        }
        return ToolCallDecision.Veto(corrective);
    }

    /// <summary>
    /// Obtém o próximo item de contagem de forma assíncrona.
    /// </summary>
    private async Task<int> NextCountAsync(string runId, string signature, CancellationToken ct)
    {
        if (config is null)
        {
            return _memoryCounts.AddOrUpdate(
                runId + ":" + signature, 1, static (_, current) => current + 1);
        }

        await _counterGate.WaitAsync(ct);
        try
        {
            var key = $"r:{runId}:stream-intervention:{signature}";
            var count = await config.GetAsync(key, 0, ct) + 1;
            await config.SetAsync(key, count, ct);
            return count;
        }
        finally
        {
            _counterGate.Release();
        }
    }

    /// <summary>
    /// Retorna assinatura de o item.
    /// </summary>
    private static string Signature(ToolCallContext ctx)
    {
        // SHA-256 da assinatura: suficiente para dedupe sem persistir args
        // (que podem conter dados sensíveis mesmo quando não são secrets regexáveis).
        var material = ctx.ToolName + "\n" + ctx.ArgumentsJson;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)))
            .ToLowerInvariant()[..16];
    }
}
