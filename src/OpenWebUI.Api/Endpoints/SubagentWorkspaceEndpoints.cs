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
    /// <summary>Mapeia as rotas do workspace de sub-agentes no grupo de chats.</summary>
    public static void MapSubagentWorkspaceEndpoints(RouteGroupBuilder group)
    {
        group.MapGet("/{id}/subagents/workspace", GetWorkspaceSnapshotAsync);
    }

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
