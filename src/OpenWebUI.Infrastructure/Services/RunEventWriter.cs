using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Escritor dos eventos duráveis de run (SPEC-20261016-run-recovery RF-001):
/// append-only com <c>Seq</c> monotônico por run. Falha de gravação é logada
/// e nunca derruba a run — a reconstrução tolera buracos (evento ausente =
/// fato não recuperado).
/// </summary>
public sealed class RunEventWriter(
    AppDbContext db,
    ILogger<RunEventWriter> logger,
    OpenWebUI.Infrastructure.Runs.AgentRunEventBus? runBus = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    // Writers vivem em scopes diferentes (executor e endpoints). O cadeado
    // process-wide serializa max(seq)+insert; o índice (RunId, Seq) torna o
    // MAX barato e evita cache stale entre bases/reset de testes.
    private static readonly SemaphoreSlim AppendLock = new(1, 1);

    /// <summary>Tipos emitidos pelo loop/executor.</summary>
    public static class Types
    {
        /// <summary>Loop-state por fronteira de round (RF-002).</summary>
        public const string Snapshot = "snapshot";
        /// <summary>Início de um step/round (1-based).</summary>
        public const string StepStarted = "step_started";
        /// <summary>Completion do round recebida; <c>calls</c> = ids das tool calls.</summary>
        public const string StepFinished = "step_finished";
        /// <summary>Mensagens apendadas ao histórico dentro do round.</summary>
        public const string MessagesAdded = "messages_added";
        /// <summary>Tool call despachada (antes da execução).</summary>
        public const string ToolCall = "tool_call";
        /// <summary>Fronteira imediatamente anterior à execução real da tool;
        /// payload é apenas metadata estrutural.</summary>
        public const string ToolExecutionStarted = "tool_execution_started";
        /// <summary>Gate de aprovação/pergunta aberto; payload sanitizado
        /// permite reidratar a pendência após restart.</summary>
        public const string ApprovalGateOpened = "approval_gate_opened";
        /// <summary>Resultado de uma tool call.</summary>
        public const string ToolResult = "tool_result";
        /// <summary>Texto agregado do assistant (flush ~2KB).</summary>
        public const string ContentDelta = "content_delta";
        /// <summary>Mudança de fase visível (SSE).</summary>
        public const string Phase = "phase";
        /// <summary>Nota de sistema (resume, advisor, etc.).</summary>
        public const string Note = "note";
        /// <summary>Veto de interceptor (SPEC-20261021-harness-seams RF-A2).</summary>
        public const string InterceptorVeto = "interceptor_veto";
        /// <summary>Intervenção observada em stream parcial
        /// (SPEC-20261205-stream-correction).</summary>
        public const string StreamIntervention = "stream_intervention";
        /// <summary>Aviso de aproximação do teto de budget
        /// (SPEC-20261023-run-cost-budgets).</summary>
        public const string BudgetWarning = "budget_warning";
        /// <summary>Suspeita de prompt injection em resultado de tool
        /// (SPEC-20261218-tool-result-injection-probe).</summary>
        public const string PromptInjectionProbe = "prompt_injection_probe";
        /// <summary>Transição de objetivo executável da run
        /// (SPEC-20261219-goal-executable).</summary>
        public const string Goal = "goal";
        /// <summary>Output truncado aceito para continuação automática;
        /// payload contém apenas metadata/contadores.</summary>
        public const string OutputTruncationContinued = "output_truncation_continued";
        /// <summary>Cap de continuações por output truncado exaurido antes
        /// do erro output-limit; payload contém apenas metadata/contadores.</summary>
        public const string OutputTruncationExhausted = "output_truncation_exhausted";
        /// <summary>Transição persistida do estado coarse da run; payload é
        /// apenas metadata controlada.</summary>
        public const string RunState = "run_state";
        /// <summary>Manifesto estrutural da composição de system prompt;
        /// payload contém só metadata/hash/contadores.</summary>
        public const string PromptManifest = "prompt_manifest";
        /// <summary>Outcome de cache reportado pelo provider em um step;
        /// ausência é <c>unknown</c>, nunca zero fabricado.</summary>
        public const string PromptCacheTelemetry = "prompt_cache_telemetry";
        /// <summary>Output final validado por schema de run; payload contém
        /// intencionalmente o JSON estruturado pedido pelo cliente.</summary>
        public const string StructuredOutput = "structured_output";
        /// <summary>Falha estrutural/indisponibilidade do output validado;
        /// diagnostics são seguros e não copiam a prosa final.</summary>
        public const string StructuredOutputError = "structured_output_error";
        /// <summary>Decisão tipada de roteamento/fallback entre candidatos;
        /// payload contém apenas metadata estrutural.</summary>
        public const string RoutingDecision = "routing_decision";
    }

    /// <summary>Append da transição persistida de estado coarse da run. O
    /// payload é deliberadamente pequeno: nunca texto de erro, conteúdo,
    /// argumentos, comandos, URLs, paths brutos ou secrets.</summary>
    public Task AppendRunStateAsync(
        string runId, string fromStatus, string toStatus,
        string actor, string reason, CancellationToken ct)
    {
        if (!IsCoarseRunStatus(fromStatus)
            || !IsCoarseRunStatus(toStatus)
            || actor is not ("system" or "user")
            || !IsSafeRunStateReason(reason))
        {
            logger.LogWarning(
                "Transição run_state da run {RunId} ignorada por metadata fora do contrato.",
                runId);
            return Task.CompletedTask;
        }
        return AppendAsync(runId, Types.RunState, new
        {
            from = fromStatus,
            to = toStatus,
            actor,
            reason,
            correlationId = runId,
        }, ct);
    }

    private static bool IsCoarseRunStatus(string status) =>
        status is ChatRunStatus.Queued or ChatRunStatus.Running
            or ChatRunStatus.Paused or ChatRunStatus.Completed
            or ChatRunStatus.Failed or ChatRunStatus.Stopped
            or ChatRunStatus.Interrupted;

    private static bool IsSafeRunStateReason(string reason)
    {
        if (reason.Length is 0 or > 64)
        {
            return false;
        }
        return reason.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_');
    }

    /// <summary>Append de um evento com payload já serializado.</summary>
    public Task AppendAsync(
        string runId, string type, string payloadJson, CancellationToken ct) =>
        AppendCoreAsync(runId, type, payloadJson, required: false, ct);

    /// <summary>Append obrigatório de evento que precisa ser anterior a um
    /// side effect; falha de persistência propaga para o caller impedir a ação.</summary>
    public Task AppendRequiredAsync(
        string runId, string type, string payloadJson, CancellationToken ct) =>
        AppendCoreAsync(runId, type, payloadJson, required: true, ct);

    private async Task AppendCoreAsync(
        string runId, string type, string payloadJson, bool required,
        CancellationToken ct)
    {
        try
        {
            var scrubbed = SecretScrubber.Scrub(payloadJson) ?? "";
            await AppendLock.WaitAsync(ct);
            try
            {
                var seq = await db.ChatRunEvents.AsNoTracking()
                    .Where(e => e.RunId == runId)
                    .Select(e => (long?)e.Seq)
                    .MaxAsync(ct) ?? 0;
                seq++;
                db.ChatRunEvents.Add(new ChatRunEvent
                {
                    RunId = runId,
                    Seq = seq,
                    Type = type,
                    PayloadJson = scrubbed,
                    CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                });
                await db.SaveChangesAsync(ct);
            }
            finally
            {
                AppendLock.Release();
            }

            // RF-A1 harness-seams: fan-out read-only aos observers com o
            // mesmo payload persistido (já scrubbed). Falha de observer é
            // isolada pelo bus — nunca derruba a run.
            if (runBus is not null)
            {
                await runBus.PublishAsync(
                    new Application.Interfaces.AgentRunEvent(
                        runId, null, null, type, scrubbed), ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !required)
        {
            logger.LogWarning(ex, "RunEvent {Type} da run {RunId} não persistiu.", type, runId);
        }
    }

    /// <summary>Append com payload de objeto anônimo.</summary>
    public Task AppendAsync(
        string runId, string type, object payload, CancellationToken ct) =>
        AppendAsync(runId, type, JsonSerializer.Serialize(payload, JsonOptions), ct);

    /// <summary>Append obrigatório com payload de objeto anônimo.</summary>
    public Task AppendRequiredAsync(
        string runId, string type, object payload, CancellationToken ct) =>
        AppendRequiredAsync(runId, type, JsonSerializer.Serialize(payload, JsonOptions), ct);
}
