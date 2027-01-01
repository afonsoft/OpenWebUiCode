using System.Text;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using OpenWebUI.Api.Runs;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Api.Endpoints;

/// <summary>
/// Endpoints do workspace paralelo de sub-agentes
/// (SPEC-20261228-subagent-parallel-workspace): snapshot consolidado
/// owner-scoped — 404 indistinguível para chat de outro usuário (INV-005).
/// </summary>
public static class SubagentWorkspaceEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    /// <summary>Mapeia as rotas do workspace de sub-agentes no grupo de chats.</summary>
    public static void MapSubagentWorkspaceEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/{id}/subagents/workspace", GetWorkspaceSnapshotAsync);
        group.MapGet("/{id}/subagents/events", StreamWorkspaceEventsAsync);
        group.MapPost("/{id}/subagents/synthesis", RegenerateSynthesisAsync);
    }

    /// <summary>Request da regeneração manual de síntese (§5.6).</summary>
    public sealed record SynthesisRequest(bool Force);

    /// <summary>Regeneração manual da síntese final (§5.6): cria nova
    /// versão do artifact; chamadas duplicadas enquanto pending são
    /// idempotentes e retornam o estado atual. Resposta 202 —
    /// <c>status</c> pending/ready/fallback conforme o estado vigente.</summary>
    private static async Task<IResult> RegenerateSynthesisAsync(
        string id, SynthesisRequest? request, HttpContext http, AppDbContext db,
        SubagentSynthesisOrchestrator orchestrator, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        var ownsChat = await db.Chats
            .AnyAsync(c => c.Id == id && c.UserId == user.Id, ct);
        if (!ownsChat)
        {
            return Results.NotFound();
        }

        if (orchestrator.IsInflight(id))
        {
            // Idempotente: já há geração em andamento — estado atual.
            return Results.Accepted(value: new { status = "pending" });
        }
        orchestrator.Trigger(id, force: request?.Force ?? false);
        return Results.Accepted(value: new { status = "pending" });
    }

    /// <summary>Stream estrutural SSE do workspace (RF-011 §5.2): snapshot
    /// primeiro, depois replay por <c>lastSeq</c>/Last-Event-ID e eventos
    /// vivos com heartbeat — nunca content delta nem tool output.</summary>
    private static async Task<IResult> StreamWorkspaceEventsAsync(
        string id, int? lastSeq, HttpContext http, AppDbContext db,
        SubagentWorkspaceStreamService streamService, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var snapshot = await SubagentWorkspaceService.BuildSnapshotAsync(
            db, user.Id, id, ct);
        if (snapshot is null)
        {
            return Results.NotFound();
        }

        var since = lastSeq ?? 0;
        if (since == 0
            && http.Request.Headers.TryGetValue("Last-Event-ID", out var lastEventId)
            && int.TryParse(lastEventId, out var parsed))
        {
            since = parsed;
        }

        http.Response.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers.Connection = "keep-alive";
        http.Response.Headers["X-Accel-Buffering"] = "no";

        await using var writer = new StreamWriter(
            http.Response.Body, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        try
        {
            await writer.WriteLineAsync($": pad {new string('x', 2048)}");
            await writer.WriteLineAsync();
            await writer.FlushAsync(ct);

            // Primeiro evento após attach: snapshot autoritativo âncora do
            // replay — o seq referencia o stream corrente e os eventos
            // posteriores aplicam sobre ele.
            var anchorSeq = Math.Max(since, streamService.CurrentSeq(id));
            await writer.WriteLineAsync($"id: {anchorSeq}");
            await writer.WriteLineAsync("event: workspace_snapshot");
            await writer.WriteLineAsync(
                $"data: {JsonSerializer.Serialize(snapshot, JsonOptions)}");
            await writer.WriteLineAsync();
            await writer.FlushAsync(ct);

            await using var enumerator = streamService
                .SubscribeAsync(id, Math.Max(since, anchorSeq), ct)
                .GetAsyncEnumerator(ct);
            await PumpWorkspaceEventsAsync(writer, enumerator, ct);
        }
        catch (OperationCanceledException)
        {
            // Cliente desconectou — normal.
        }
        catch (IOException)
        {
            // Disconnect no meio de um write — idem.
        }
        return Results.Empty;
    }

    private static async Task PumpWorkspaceEventsAsync(
        StreamWriter writer,
        IAsyncEnumerator<SubagentWorkspaceStreamService.WorkspaceEvent> enumerator,
        CancellationToken ct)
    {
        // ValueTask é consumo único — materializa em Task via helpers que
        // o aguardam exatamente uma vez (S5034) antes do WhenAny.
        var moveNext = AwaitMoveNextAsync(enumerator);
        try
        {
            using var heartbeat = new PeriodicTimer(TimeSpan.FromSeconds(10));
            var tick = AwaitTickAsync(heartbeat, ct);
            while (true)
            {
                var winner = await Task.WhenAny(moveNext, tick);
                if (winner == tick)
                {
                    await tick;
                    await writer.WriteLineAsync(": hb");
                    await writer.WriteLineAsync();
                    await writer.FlushAsync(ct);
                    tick = AwaitTickAsync(heartbeat, ct);
                    continue;
                }

                if (!await moveNext)
                {
                    break;
                }
                var evt = enumerator.Current;
                await writer.WriteLineAsync($"id: {evt.Seq}");
                await writer.WriteLineAsync($"event: {evt.Type}");
                foreach (var line in evt.PayloadJson.Split('\n'))
                {
                    await writer.WriteLineAsync($"data: {line}");
                }
                await writer.WriteLineAsync();
                await writer.FlushAsync(ct);
                moveNext = AwaitMoveNextAsync(enumerator);
            }
        }
        finally
        {
            try
            {
                // Drena o MoveNext em voo antes do dispose do enumerador.
                if (!moveNext.IsCompleted)
                {
                    _ = await Task.WhenAny(moveNext, Task.Delay(100, CancellationToken.None));
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelamento durante o drain — esperado no disconnect.
            }
        }
    }

    /// <summary>Await único de MoveNextAsync (S5034).</summary>
    private static async Task<bool> AwaitMoveNextAsync(
        IAsyncEnumerator<SubagentWorkspaceStreamService.WorkspaceEvent> enumerator) =>
        await enumerator.MoveNextAsync();

    /// <summary>Idem para <see cref="PeriodicTimer.WaitForNextTickAsync(CancellationToken)"/>.</summary>
    private static async Task<bool> AwaitTickAsync(
        PeriodicTimer timer, CancellationToken ct) =>
        await timer.WaitForNextTickAsync(ct);

    /// <summary>Snapshot consolidado da projeção canônica (RF-011).</summary>
    private static async Task<IResult> GetWorkspaceSnapshotAsync(
        string id, HttpContext http, AppDbContext db, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var snapshot = await SubagentWorkspaceService.BuildSnapshotAsync(
            db, user.Id, id, ct);
        return snapshot is null ? Results.NotFound() : Results.Ok(snapshot);
    }
}
