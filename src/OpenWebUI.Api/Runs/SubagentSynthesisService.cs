using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Runs;

/// <summary>
/// Núcleo puro da síntese final consolidada (SPEC-20261228-subagent-
/// parallel-workspace RF-005): chave de idempotência, prompt bounded e
/// fallback determinístico — testáveis sem infraestrutura.
/// </summary>
public static class SubagentSynthesisService
{
    /// <summary>ArtifactKey estável da síntese no chat pai.</summary>
    public const string ArtifactKeyValue = "subagent-synthesis";

    /// <summary>Tipo do artifact de síntese.</summary>
    public const string ArtifactTypeValue = "subagent-synthesis";

    /// <summary>Cap de caracteres de cada resumo individual no prompt.</summary>
    public const int MaxResumoPorItem = 800;

    /// <summary>Chave de idempotência da composição terminal: sha256 de
    /// <c>runId:completedAt</c> ordenados — a mesma composição nunca gera
    /// duas sínteses (RF-005); regeneração explícita cria nova versão.</summary>
    public static string CompositionKey(IEnumerable<(string RunId, long? CompletedAt)> runs)
    {
        var ordered = runs
            .OrderBy(r => r.RunId, StringComparer.Ordinal)
            .Select(r => $"{r.RunId}:{r.CompletedAt?.ToString() ?? "-"}");
        var bytes = SHA256.HashData(
            Encoding.UTF8.GetBytes(string.Join("|", ordered)));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>Prompt bounded para o LLM: apenas resumos finais/parciais,
    /// summaries de artifacts e metadados estruturais — nunca transcript
    /// completo, tool output bruto ou secrets (RF-005).</summary>
    public static string BuildPrompt(SubagentWorkspaceSnapshot snapshot)
    {
        var sb = new StringBuilder();
        sb.AppendLine("### Task:");
        sb.AppendLine("Write a consolidated final synthesis in structured Markdown of the parallel sub-agent workspace below, in the same language as the sub-agent contents.");
        sb.AppendLine("### Required sections:");
        sb.AppendLine("- Visão geral");
        sb.AppendLine("- Resultados por sub-agente");
        sb.AppendLine("- Convergências");
        sb.AppendLine("- Divergências");
        sb.AppendLine("- Pendências e falhas");
        sb.AppendLine("- Próximos passos");
        sb.AppendLine();
        sb.AppendLine("### Workspace:");
        foreach (var item in snapshot.Items)
        {
            sb.AppendLine($"#### Sub-agente: {item.Title}");
            sb.AppendLine($"- status: {SubagentWorkspaceDiffer.StatusName(item.Status)}");
            if (item.AgentName is not null)
            {
                sb.AppendLine($"- agent: {item.AgentName}");
            }
            if (item.SummaryPreview is not null)
            {
                sb.AppendLine("- resumo:");
                sb.AppendLine(Clip(item.SummaryPreview, MaxResumoPorItem));
            }
            foreach (var artifact in item.Artifacts)
            {
                if (artifact.Summary is { Length: > 0 } summary)
                {
                    sb.AppendLine($"- artifact ({artifact.Type}) {artifact.Title}: "
                        + Clip(summary, 300).Replace('\n', ' '));
                }
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>Fallback determinístico quando a chamada LLM falha: mesmas
    /// seções mínimas preenchidas com resumos/artifacts disponíveis e aviso
    /// explícito da falha — nunca bloqueia os resultados individuais.</summary>
    public static string BuildFallbackMarkdown(SubagentWorkspaceSnapshot snapshot)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## Visão geral");
        sb.AppendLine();
        var finished = snapshot.Items.Count(i => i.Status == SubagentCanonicalStatus.Finished);
        sb.AppendLine($"Síntese automática indisponível (falha na geração por LLM). "
            + $"{finished} de {snapshot.Items.Count} sub-agentes finalizados com sucesso. "
            + "Use `Regenerar síntese` para tentar novamente.");
        sb.AppendLine();
        sb.AppendLine("## Resultados por sub-agente");
        sb.AppendLine();
        foreach (var item in snapshot.Items)
        {
            sb.AppendLine($"### {item.Title}");
            sb.AppendLine($"- Estado: {SubagentWorkspaceDiffer.StatusName(item.Status)}");
            if (item.SummaryPreview is not null)
            {
                sb.AppendLine($"- Resumo: {Clip(item.SummaryPreview, MaxResumoPorItem)}");
            }
            foreach (var artifact in item.Artifacts)
            {
                sb.AppendLine($"- Artifact ({artifact.Type}): {artifact.Title}"
                    + (artifact.Summary is { Length: > 0 } s ? $" — {Clip(s, 200)}" : string.Empty));
            }
            sb.AppendLine();
        }
        sb.AppendLine("## Convergências");
        sb.AppendLine();
        sb.AppendLine("_Indisponível no modo determinístico._");
        sb.AppendLine();
        sb.AppendLine("## Divergências");
        sb.AppendLine();
        sb.AppendLine("_Indisponível no modo determinístico._");
        sb.AppendLine();
        sb.AppendLine("## Pendências e falhas");
        sb.AppendLine();
        var comFalha = snapshot.Items.Where(i => i.Status
            is SubagentCanonicalStatus.Error
            or SubagentCanonicalStatus.Cancelled
            or SubagentCanonicalStatus.Interrupted).ToList();
        if (comFalha.Count == 0)
        {
            sb.AppendLine("Nenhuma pendência ou falha registrada.");
        }
        foreach (var item in comFalha)
        {
            sb.AppendLine($"- **{item.Title}**: {SubagentWorkspaceDiffer.StatusName(item.Status)}"
                + (item.SummaryPreview is not null ? $" — {Clip(item.SummaryPreview, 200)}" : string.Empty));
        }
        sb.AppendLine();
        sb.AppendLine("## Próximos passos");
        sb.AppendLine();
        sb.AppendLine("- Revisar os resultados individuais de cada sub-agente.");
        if (comFalha.Count > 0)
        {
            sb.AppendLine("- Considerar `Reexecutar` nos sub-agentes com falha.");
        }
        sb.AppendLine("- `Regenerar síntese` quando o modelo estiver disponível.");
        return sb.ToString();
    }

    private static string Clip(string text, int max) =>
        text.Length <= max ? text : text[..max];
}

/// <summary>
/// Orquestrador singleton da geração de síntese (SPEC-20261228 RF-005/§5.6):
/// dedupe em voo por chat, geração em background com escopo próprio e
/// idempotência por chave de composição terminal.
/// </summary>
public sealed class SubagentSynthesisOrchestrator(
    IServiceScopeFactory scopeFactory,
    ILogger<SubagentSynthesisOrchestrator> logger)
{
    private readonly ConcurrentDictionary<string, byte> _inflight = new();

    /// <summary>Se há geração em andamento para o chat.</summary>
    public bool IsInflight(string chatId) => _inflight.ContainsKey(chatId);

    /// <summary>Dispara a geração em background; retorna false quando já
    /// havia uma em voo (chamadas duplicadas são idempotentes — §5.6).</summary>
    public bool Trigger(string chatId, bool force)
    {
        if (!_inflight.TryAdd(chatId, 0))
        {
            return false;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await GenerateAsync(chatId, force);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Falha na geração de síntese do workspace {ChatId}", chatId);
            }
            finally
            {
                _inflight.TryRemove(chatId, out _);
            }
        });
        return true;
    }

    private async Task GenerateAsync(string chatId, bool force)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var providers = scope.ServiceProvider.GetRequiredService<ProviderService>();
        var roles = scope.ServiceProvider.GetRequiredService<ModelRoleResolver>();

        var chat = await db.Chats.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == chatId);
        if (chat is null)
        {
            return;
        }

        var snapshot = await SubagentWorkspaceService.BuildSnapshotAsync(
            db, chat.UserId, chatId, CancellationToken.None);
        if (snapshot is null
            || snapshot.AggregateStatus is not (SubagentAggregateStatus.Completed
                or SubagentAggregateStatus.CompletedWithErrors))
        {
            return;
        }

        var compositionKey = SubagentSynthesisService.CompositionKey(
            snapshot.Items.Where(i => i.RunId is not null)
                .Select(i => (i.RunId!, i.CompletedAt)));

        // Idempotência: mesma composição terminal já sintetizada → nada a
        // fazer, a menos que a regeneração seja explícita (force).
        var existente = await db.RunArtifacts.AsNoTracking()
            .Where(a => a.ChatId == chatId
                && a.ArtifactKey == SubagentSynthesisService.ArtifactKeyValue
                && a.Status != RunArtifactStatus.Superseded)
            .OrderByDescending(a => a.Version)
            .FirstOrDefaultAsync();
        if (!force && existente is not null
            && existente.MetadataJson.Contains(compositionKey, StringComparison.Ordinal))
        {
            return;
        }

        // Modelo: papel advisor quando elegível, fallback no modelo efetivo
        // do chat pai — nunca upgrade silencioso (RF-005, decisão aprovada).
        var fallbackModel = ReadFirstModel(chat.ModelsJson) ?? string.Empty;
        var model = await roles.ResolveAsync(
            "advisor", chat.UserId, fallbackModel, CancellationToken.None);

        string content;
        string synthesisStatus;
        string? synthesisError = null;
        try
        {
            var prompt = SubagentSynthesisService.BuildPrompt(snapshot);
            var request = new ChatCompletionRequest(
                model, [new ChatCompletionMessage("user", prompt)], Stream: false);
            var generated = await providers.CompleteAsync(
                request, chat.UserId, CancellationToken.None);
            if (string.IsNullOrWhiteSpace(generated))
            {
                throw new InvalidOperationException("empty synthesis");
            }
            content = generated;
            synthesisStatus = "ready";
        }
        catch (Exception ex) when (ex is InvalidOperationException
            or HttpRequestException or TaskCanceledException)
        {
            // Fallback determinístico com aviso — nunca bloqueia os
            // resultados individuais (RF-005).
            content = SubagentSynthesisService.BuildFallbackMarkdown(snapshot);
            synthesisStatus = "fallback";
            synthesisError = ex.Message.Length > 200 ? ex.Message[..200] : ex.Message;
        }

        // RunId do artifact: a run pai que orquestrou os filhos (comum a
        // todos) ou a mais recente do chat pai — nunca inventada.
        var runId = snapshot.Items
            .Select(i => i.ParentRunId)
            .FirstOrDefault(p => p is not null)
            ?? await db.ChatRuns.AsNoTracking()
                .Where(r => r.ChatId == chatId)
                .OrderByDescending(r => r.CreatedAt)
                .Select(r => r.Id)
                .FirstOrDefaultAsync()
            ?? string.Empty;

        var artifacts = scope.ServiceProvider.GetRequiredService<RunArtifactService>();
        await artifacts.UpsertAsync(
            chat.UserId, chatId, runId,
            SubagentSynthesisService.ArtifactKeyValue,
            SubagentSynthesisService.ArtifactTypeValue,
            "Síntese final consolidada",
            content, null,
            summary: null,
            metadata: new
            {
                compositionKey,
                synthesisStatus,
                synthesisError,
                aggregateStatus = snapshot.AggregateStatus == SubagentAggregateStatus.Completed
                    ? "completed" : "completed_with_errors",
                model,
            },
            CancellationToken.None,
            initialStatus: RunArtifactStatus.Approved);
    }

    private static string? ReadFirstModel(string? modelsJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(modelsJson ?? "[]");
            return doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().FirstOrDefault().GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
