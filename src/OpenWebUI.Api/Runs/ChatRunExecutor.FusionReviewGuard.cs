using Microsoft.EntityFrameworkCore;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;
using System.Text.Json;

namespace OpenWebUI.Api.Runs;

/// <summary>
/// SPEC-20261229-fusion-dynamic-routing RF-007: turn-end guard de Fusion.
/// A revisão exigida é da run orquestradora/pai: trabalho mutante de filho
/// (ou mutante direto sob as condições do modo) sem evidência estrutural de
/// revisão posterior — leitura/diff/teste/validação ou follow-up de
/// correção, nunca prosa — bloqueia a primeira tentativa de finalizar com
/// um reminder. Cap de 1 nudge por relatório filho; a finalização posterior
/// só é permitida com leaf leader; sem leader compatível a run falha com
/// erro estrutural em vez de finalizar silenciosamente sem revisão.
/// Nada aqui amplia permissões, ignora approvals ou executa comandos.
/// </summary>
public sealed partial class ChatRunExecutor
{
    /// <summary>Snapshot da avaliação estrutural de revisão da run pai.</summary>
    internal sealed record FusionReviewSnapshot(
        IReadOnlyList<FusionReviewGate.PendingReview> Pending,
        bool LeafIsLeader,
        bool LeafIsSidekick,
        bool DirectMutationUnverified,
        FusionRouterMode Mode);

    /// <summary>Núcleo estático e testável da avaliação de revisão — null
    /// quando a run não é Fusion dinâmica com roteador ativo (gate não se
    /// aplica: comportamento legado idêntico).</summary>
    internal static async Task<FusionReviewSnapshot?> EvaluateFusionReviewCoreAsync(
        ConfigService config, AppDbContext db, ChatRun run,
        string workspacePath, CancellationToken ct)
    {
        if (!FusionModelRef.IsFusion(run.Model))
        {
            return null;
        }
        var mode = ResolveRunRouterMode(run);
        if (mode is FusionRouterMode.Off || !FusionRoutingDefaults.IsEnabled(configuration: null))
        {
            return null;
        }

        var events = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id
                && (e.Type == "tool_call" || e.Type == "fusion_child_work"))
            .OrderBy(e => e.Seq)
            .Select(e => new { e.Seq, e.Type, e.PayloadJson })
            .ToListAsync(ct);

        var childWork = new List<(long Seq, string ChildRunId, bool Mutating)>();
        var calls = new List<(long Seq, string Name)>();
        var callsDetailed = new List<(long Seq, string Name, bool Mutating)>();
        foreach (var evt in events)
        {
            string? name = null;
            string? args = null;
            string? childRunId = null;
            var mutating = false;
            try
            {
                using var doc = JsonDocument.Parse(evt.PayloadJson);
                if (doc.RootElement.TryGetProperty("name", out var n))
                {
                    name = n.GetString();
                }
                if (doc.RootElement.TryGetProperty("args", out var a)
                    && a.ValueKind == JsonValueKind.String)
                {
                    args = a.GetString();
                }
                if (doc.RootElement.TryGetProperty("childRunId", out var cr))
                {
                    childRunId = cr.GetString();
                }
                if (doc.RootElement.TryGetProperty("mutating", out var mu))
                {
                    mutating = mu.ValueKind is JsonValueKind.True;
                }
            }
            catch (JsonException)
            {
                continue;
            }

            if (evt.Type == "fusion_child_work" && childRunId is not null)
            {
                childWork.Add((evt.Seq, childRunId, mutating));
            }
            else if (evt.Type == "tool_call" && name is not null)
            {
                calls.Add((evt.Seq, name));
                callsDetailed.Add((evt.Seq, name,
                    FusionChildWorkClassifier.IsMutatingCall(name, args, workspacePath)));
            }
        }

        var pending = FusionReviewGate.ComputePending(childWork, calls);
        var directUnverified = FusionReviewGate.HasUnverifiedDirectMutation(callsDetailed);

        var leafIsLeader = true;
        var stateJson = await config.GetAsync<string?>(
            $"r:{run.Id}:routing.active", null, ct);
        if (stateJson is not null
            && FusionRoutingStateStore.TryDeserialize(stateJson, out var routingState))
        {
            leafIsLeader = string.Equals(
                routingState.Role, "leader", StringComparison.Ordinal);
        }
        return new FusionReviewSnapshot(
            pending, leafIsLeader, !leafIsLeader, directUnverified, mode);
    }


    /// <summary>Sinais estruturais de revisão para a seam de routing:
    /// trabalho mutante de filho sem engajamento posterior do leader
    /// (qualquer tool que não seja nova delegação) e relatório de sidekick
    /// consumido com contrato incompleto. Fonte única: eventos duráveis.</summary>
    internal static async Task<(bool MutatingUnreviewed, bool ReportIncomplete)>
        ComputeReviewSignalsAsync(AppDbContext db, ChatRun run, CancellationToken ct)
    {
        var events = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == run.Id
                && (e.Type == "tool_call" || e.Type == "fusion_child_work" || e.Type == "note"))
            .OrderBy(e => e.Seq)
            .Select(e => new { e.Seq, e.Type, e.PayloadJson })
            .ToListAsync(ct);

        var childWork = new List<(long Seq, string ChildRunId, bool Mutating)>();
        var calls = new List<(long Seq, string Name)>();
        var reportIncomplete = false;
        foreach (var evt in events)
        {
            try
            {
                using var doc = JsonDocument.Parse(evt.PayloadJson);
                if (evt.Type == "fusion_child_work"
                    && doc.RootElement.TryGetProperty("childRunId", out var cr)
                    && cr.GetString() is { } childRunId)
                {
                    var mutating = doc.RootElement.TryGetProperty("mutating", out var mu)
                        && mu.ValueKind is JsonValueKind.True;
                    childWork.Add((evt.Seq, childRunId, mutating));
                }
                else if (evt.Type == "tool_call"
                    && doc.RootElement.TryGetProperty("name", out var n)
                    && n.GetString() is { } toolName)
                {
                    calls.Add((evt.Seq, toolName));
                }
                else if (evt.Type == "note"
                    && doc.RootElement.TryGetProperty("note", out var note)
                    && string.Equals(note.GetString(),
                        "report_contract_status=incomplete", StringComparison.Ordinal))
                {
                    reportIncomplete = true;
                }
            }
            catch (JsonException)
            {
                // Payload truncado/corrompido não contribui evidência.
            }
        }

        var pending = FusionReviewGate.ComputePending(childWork, calls);
        return (pending.Count > 0, reportIncomplete);
    }

    /// <summary>Avalia o gate no turn-end: devolve o reminder quando um
    /// relatório ainda não nudgado está pendente (cap 1 por relatório;
    /// trabalho direto mutante compartilha um único token "direct"). Marca
    /// o flag de escalada consumido pela seam de routing.</summary>
    internal static async Task<string?> FusionReviewGuardNudgeCoreAsync(
        ConfigService config, AppDbContext db, RunEventWriter runEvents,
        ChatRun run, string workspacePath, CancellationToken t)
    {
        var snap = await EvaluateFusionReviewCoreAsync(config, db, run, workspacePath, t);
        if (snap is null)
        {
            return null;
        }
        var directTrigger = snap.DirectMutationUnverified
            && (snap.Mode is FusionRouterMode.Quality || snap.LeafIsSidekick);
        if (snap.Pending.Count == 0 && !directTrigger)
        {
            return null;
        }

        var nudgedKey = $"r:{run.Id}:fusion.reviewnudges";
        var nudged = await config.GetAsync<string[]?>(nudgedKey, null, t)
            ?? [];
        var unnudged = snap.Pending
            .Where(p => !nudged.Contains(p.ChildRunId))
            .Select(p => p.ChildRunId)
            .ToList();
        var directDue = directTrigger && !nudged.Contains("direct");
        if (unnudged.Count == 0 && !directDue)
        {
            // Cap atingido — a verificação pós-loop decide o destino da run.
            return null;
        }

        var marked = nudged.Concat(unnudged).ToList();
        if (directDue)
        {
            marked.Add("direct");
        }
        await config.SetAsync(nudgedKey, marked.ToArray(), CancellationToken.None);
        await config.SetAsync($"r:{run.Id}:fusion.reviewpending", true, CancellationToken.None);
        await runEvents.AppendAsync(run.Id, "fusion_review_gate",
            new { status = "nudge", children = unnudged, direct = directDue }, t);

        var alvo = unnudged.Count > 0
            ? $"child run(s) {string.Join(", ", unnudged)} executed mutating work"
            : "direct mutating work was executed";
        return "[fusion_router] review gate: " + alvo
            + " without structural evidence of leader review. Before finishing, "
            + "review the changes (read the diff/files, run tests or validation) or "
            + "correct them. The review round must happen under a leader leaf — "
            + "if the active leaf is a sidekick, the router escalates before review.";
    }

    /// <summary>Verificação terminal pós-loop: gate engatado (nudge já
    /// entregue) com revisão ainda pendente e leaf não-leader → a run não
    /// pode finalizar silenciosamente sem revisão. Devolve a razão
    /// estrutural ou null quando a finalização é permitida.</summary>
    internal static async Task<string?> FusionReviewTerminalBlockCoreAsync(
        ConfigService config, AppDbContext db, ChatRun run,
        string workspacePath, CancellationToken ct)
    {
        if (!await config.GetAsync(
                $"r:{run.Id}:fusion.reviewpending", false, ct))
        {
            return null;
        }
        var snap = await EvaluateFusionReviewCoreAsync(config, db, run, workspacePath, ct);
        if (snap is null)
        {
            return null;
        }
        var directTrigger = snap.DirectMutationUnverified
            && (snap.Mode is FusionRouterMode.Quality || snap.LeafIsSidekick);
        if (snap.Pending.Count == 0 && !directTrigger)
        {
            return null;
        }
        if (snap.LeafIsLeader)
        {
            // RF-007: após o nudge, finalização posterior é permitida quando
            // o leaf ativo é de role leader — a própria resposta final do
            // leader é a rodada de revisão; não há prova estrutural maior.
            return null;
        }
        return "fusion_review_gate: mutating work without leader review — "
            + "no compatible leader leaf completed the mandatory review round";
    }
}
