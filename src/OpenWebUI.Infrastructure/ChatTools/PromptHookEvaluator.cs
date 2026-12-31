using System.Text.Json;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools;

/// <summary>
/// Executor de hooks <c>prompt</c> (SPEC-20261031-lifecycle-hooks
/// RF-002): envia o evento a um modelo rápido (papel <c>advisor</c>,
/// configurável via <c>hooks.promptModel</c>) com instrução fixa e
/// interpreta <c>approve|block|ask</c>, <c>true/false</c> ou
/// <c>{"pass":bool}</c>. Resposta não-parseável = não-bloqueante; o
/// prompt do hook nunca chega ao modelo principal.
/// </summary>
public sealed class PromptHookEvaluator(
    ModelRoleResolver roles,
    ConfigService config,
    Func<ChatCompletionRequest, string?, CancellationToken, Task<ProviderCompletion>> complete)
{
    private const string Instruction = """
        Você é um hook de política de um agente. Avalie o evento JSON e
        responda SOMENTE uma palavra: "approve" (segue), "block" (bloqueia
        com razão na segunda linha) ou "ask" (pede aprovação humana).
        Regra do hook: {rule}
        """;

    /// <summary>Avalia o hook prompt; falha/modelo ausente = approve.</summary>
    public async Task<HookOutcome> EvaluateAsync(
        HookDefinition hook, JsonElement payload, ChatRun run,
        CancellationToken ct)
    {
        try
        {
            var model = await config.GetAsync("hooks.promptModel", (string?)null, ct)
                ?? await roles.ResolveAsync("advisor", run.UserId, run.Model, ct);
            var messages = new List<ChatCompletionMessage>
            {
                new("system", Instruction.Replace("{rule}", hook.Command)),
                new("user", payload.GetRawText()),
            };
            var step = await complete(
                new ChatCompletionRequest(model, messages, Stream: false),
                run.UserId, ct);
            return Parse(step.Content ?? string.Empty, hook);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return HookOutcome.ApproveNone;
        }
    }

    /// <summary>Parse tolerante da resposta do modelo.</summary>
    internal static HookOutcome Parse(string content, HookDefinition hook)
    {
        var text = content.Trim();
        if (TryParseJson(text, hook) is { } outcome)
        {
            return outcome;
        }
        var first = text.Split('\n', 2);
        var decision = first[0].Trim().ToLowerInvariant();
        var reason = first.Length > 1 ? first[1].Trim() : null;
        return decision switch
        {
            "block" or "false" => new HookOutcome(
                HookDecision.Block, reason, hook.Source, null, []),
            "ask" => new HookOutcome(HookDecision.Ask, reason, hook.Source, null, []),
            "approve" or "true" => HookOutcome.ApproveNone,
            _ => HookOutcome.ApproveNone,
        };
    }

    /// <summary>Variante JSON <c>{"pass": bool}</c> — <c>null</c> quando o
    /// texto não é JSON desse shape (cai no parse textual).</summary>
    private static HookOutcome? TryParseJson(string text, HookDefinition hook)
    {
        if (!text.StartsWith('{'))
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("pass", out var p)
                && p.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                // SPEC-20261124-compaction-hook: o modelo pode devolver
                // "updatedInput" (substitui o prompt do evento — ex.:
                // prompt custom do summarizer) e "additionalContext".
                var updated = ReadUpdatedInput(doc.RootElement);
                var contexts = ReadAdditionalContexts(doc.RootElement);
                var pass = p.GetBoolean();
                return new HookOutcome(
                    pass ? HookDecision.Approve : HookDecision.Block,
                    null, pass ? null : hook.Source, updated, contexts);
            }
        }
        catch (JsonException)
        {
            // cai no parse textual
        }
        return null;
    }

    /// <summary>Lê o campo <c>updatedInput</c> do outcome JSON: string
    /// vai crua, outros tipos serializam de volta — ausente vira null.</summary>
    private static string? ReadUpdatedInput(JsonElement root) =>
        root.TryGetProperty("updatedInput", out var u)
            ? u.ValueKind == JsonValueKind.String
                ? u.GetString()
                : u.GetRawText()
            : null;

    /// <summary>Lê <c>additionalContext</c> do outcome JSON como lista
    /// unitária quando string não-vazia; vazia/ausente vira lista vazia.</summary>
    private static List<string> ReadAdditionalContexts(JsonElement root) =>
        root.TryGetProperty("additionalContext", out var ac)
            && ac.ValueKind == JsonValueKind.String
            && ac.GetString() is { Length: > 0 } ctx
                ? [ctx]
                : [];
}
