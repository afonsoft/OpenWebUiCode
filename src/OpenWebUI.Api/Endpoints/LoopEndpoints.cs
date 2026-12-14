using Microsoft.EntityFrameworkCore;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Endpoints;

/// <summary>
/// Endpoint do comando <c>/loop</c> (SPEC-20261213-loop-command):
/// cria/lista/cancela loops de sessão vinculados ao chat.
/// </summary>
public static class LoopEndpoints
{
    /// <summary>Mapeia as rotas de loop de sessão.</summary>
    public static RouteGroupBuilder MapLoopEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/chats").RequireAuthorization();
        group.MapPost("/{id}/loop", HandleAsync);
        return group;
    }

    private static async Task<IResult> HandleAsync(
        string id, LoopHandleRequest request, HttpContext http,
        AppDbContext db, LoopService loops, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var chat = await db.Chats
            .FirstOrDefaultAsync(c => c.Id == id && c.UserId == user.Id, ct);
        if (chat is null)
        {
            return Results.NotFound(new { detail = "Chat não encontrado." });
        }

        var model = !string.IsNullOrWhiteSpace(request.Model) ? request.Model!
            : chat.ModelsJson is { Length: > 4 } json
                && System.Text.Json.JsonSerializer.Deserialize<List<string>>(json) is { Count: > 0 } models
                ? models[0]
                : string.Empty;
        if (string.IsNullOrWhiteSpace(model))
        {
            return Results.BadRequest(new { detail = "model é obrigatório para criar um loop." });
        }

        var outcome = await loops.HandleAsync(user, chat, request.Text ?? string.Empty, model, ct);
        var response = new LoopHandleResponse(
            outcome.Kind, outcome.Detail, outcome.LoopId, outcome.IntervalMinutes,
            outcome.Loops?.Select(l => new LoopItemResponse(
                l.Id, l.ShortId, l.IntervalMinutes, l.Prompt,
                l.NextRunAt, l.Iterations, l.Enabled)).ToList());
        // Erros de formato voltam 200 com Kind=error — o client exibe o
        // Detail (que carrega a ajuda de uso) sem cerimônia de HTTP error.
        return Results.Ok(response);
    }
}
