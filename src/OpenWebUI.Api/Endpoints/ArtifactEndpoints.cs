using Microsoft.EntityFrameworkCore;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Endpoints;

/// <summary>
/// Endpoints de artifacts first-class (SPEC-20261128-artifact-review-loop):
/// listagem por chat/run, detalhe truncado, comentários e lifecycle de
/// aprovação/rejeição com scoping estrito por dono do chat.
/// </summary>
public static class ArtifactEndpoints
{
    private const int ListTake = 100;

    /// <summary>Mapeia as rotas de artifacts.</summary>
    public static void MapArtifactEndpoints(this IEndpointRouteBuilder app)
    {
        var chats = app.MapGroup("/api/v1/chats").RequireAuthorization();
        chats.MapGet("/{chatId}/artifacts", ListAsync);

        var artifacts = app.MapGroup("/api/v1/artifacts").RequireAuthorization();
        artifacts.MapGet("/{artifactId}", GetAsync);
        artifacts.MapPost("/{artifactId}/comments", CommentAsync);
        artifacts.MapPost("/{artifactId}/status", StatusAsync);
    }

    /// <summary>
    /// Lista os registros disponíveis de forma assíncrona.
    /// </summary>
    private static async Task<IResult> ListAsync(
        string chatId, string? runId, HttpContext http, AppDbContext db, CancellationToken ct)
    {
        var (user, reject) = await RequireChatOwnerAsync(http, db, chatId, ct);
        if (reject is not null)
        {
            return reject;
        }
        var query = db.RunArtifacts.AsNoTracking()
            .Where(a => a.ChatId == chatId && a.UserId == user!.Id
            && a.Status != RunArtifactStatus.Superseded);
        if (!string.IsNullOrWhiteSpace(runId))
        {
            query = query.Where(a => a.RunId == runId);
        }
        var items = await query
            .OrderByDescending(a => a.UpdatedAt)
            .Take(ListTake)
            .Select(a => new RunArtifactListItem(
                a.Id, a.ChatId, a.RunId, a.Type, a.Title, a.Status, a.Version,
                a.ContentRef, a.Summary, a.MetadataJson, a.CreatedAt, a.UpdatedAt,
                a.Comments.Count))
            .ToListAsync(ct);
        return Results.Ok(items);
    }

    /// <summary>
    /// Obtém os dados solicitados de forma assíncrona.
    /// </summary>
    private static async Task<IResult> GetAsync(
        string artifactId, HttpContext http, AppDbContext db, CancellationToken ct)
    {
        var (artifact, reject) = await RequireArtifactOwnerAsync(http, db, artifactId, ct);
        if (reject is not null)
        {
            return reject;
        }
        var comments = await db.RunArtifactComments.AsNoTracking()
            .Where(c => c.ArtifactId == artifact!.Id)
            .OrderBy(c => c.CreatedAt)
            .Take(200)
            .Select(c => new RunArtifactCommentItem(
                c.Id, c.UserId, c.Content, c.Status, c.CreatedAt))
            .ToListAsync(ct);
        var content = artifact!.Content;
        var truncated = content is not null && content.Length > RunArtifactService.MaxEndpointContentChars;
        if (truncated)
        {
            content = RunArtifactService.Clip(content, RunArtifactService.MaxEndpointContentChars);
        }
        return Results.Ok(new RunArtifactDetail(
            artifact.Id, artifact.ChatId, artifact.RunId, artifact.Type,
            artifact.Title, artifact.Status, artifact.Version, artifact.ContentRef,
            content, truncated, artifact.Summary, artifact.MetadataJson,
            artifact.ReviewedByUserId, artifact.ReviewedAt,
            artifact.CreatedAt, artifact.UpdatedAt, comments));
    }

    /// <summary>
    /// Comenta a operação de forma assíncrona.
    /// </summary>
    private static async Task<IResult> CommentAsync(
        string artifactId, RunArtifactCommentRequest request,
        HttpContext http, AppDbContext db, RunArtifactService artifacts, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Content))
        {
            return Results.BadRequest(new { detail = "Comentário vazio." });
        }
        var (artifact, reject) = await RequireArtifactOwnerAsync(http, db, artifactId, ct, tracking: true);
        if (reject is not null)
        {
            return reject;
        }
        await artifacts.AddFeedbackAsync(
            artifact!, artifact!.UserId, status: null, request.Content, ct);
        return Results.Ok(new { added = true });
    }

    /// <summary>
    /// Obtém o status atual de forma assíncrona.
    /// </summary>
    private static async Task<IResult> StatusAsync(
        string artifactId, RunArtifactStatusRequest request,
        HttpContext http, AppDbContext db, RunArtifactService artifacts, CancellationToken ct)
    {
        var status = request.Status?.Trim().ToLowerInvariant();
        if (status is not (RunArtifactStatus.Approved
            or RunArtifactStatus.Rejected or RunArtifactStatus.InReview))
        {
            return Results.BadRequest(new
            {
                detail = "Status inválido — use approved, rejected ou in_review.",
            });
        }
        var (artifact, reject) = await RequireArtifactOwnerAsync(http, db, artifactId, ct, tracking: true);
        if (reject is not null)
        {
            return reject;
        }
        await artifacts.AddFeedbackAsync(
            artifact!, artifact!.UserId, status, request.Comment, ct);
        return Results.Ok(new
        {
            artifact.Id,
            artifact.Status,
            artifact.ReviewedAt,
        });
    }

    /// <summary>
    /// Exige conversa owner de forma assíncrona.
    /// </summary>
    private static async Task<(User? User, IResult? Reject)> RequireChatOwnerAsync(
        HttpContext http, AppDbContext db, string chatId, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return (null, Results.Unauthorized());
        }
        var owns = await db.Chats.AsNoTracking()
            .AnyAsync(c => c.Id == chatId && c.UserId == user.Id, ct);
        return owns
            ? (user, null)
            : (null, Results.NotFound(new { detail = "Chat não encontrado." }));
    }

    /// <summary>
    /// Exige artefato owner de forma assíncrona.
    /// </summary>
    private static async Task<(RunArtifact? Artifact, IResult? Reject)> RequireArtifactOwnerAsync(
        HttpContext http, AppDbContext db, string artifactId, CancellationToken ct,
        bool tracking = false)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return (null, Results.Unauthorized());
        }
        var source = tracking ? db.RunArtifacts : db.RunArtifacts.AsNoTracking();
        var artifact = await source.FirstOrDefaultAsync(
            a => a.Id == artifactId && a.UserId == user.Id, ct);
        return artifact is null
            ? (null, Results.NotFound(new { detail = "Artifact não encontrado." }))
            : (artifact, null);
    }
}
