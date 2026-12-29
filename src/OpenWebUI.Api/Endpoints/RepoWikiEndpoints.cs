using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Endpoints;

/// <summary>Endpoints da wiki organizacional por repositório.</summary>
public static class RepoWikiEndpoints
{
    private const string InvalidRepoDetail = "Repo inválido — use owner/repo.";

    /// <summary>Mapeia rotas user/admin de repo-wiki.</summary>
    public static void MapRepoWikiEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/repo-wiki").RequireAuthorization();
        group.MapGet("/{owner}/{repo}/pages", ListPagesAsync);
        group.MapGet("/{owner}/{repo}/pages/{slug}", GetPageAsync);
        group.MapPost("/{owner}/{repo}/suggestions", CreateSuggestionAsync);
        group.MapPost("/{owner}/{repo}/refresh", RefreshAsync);

        var admin = app.MapGroup("/api/v1/admin/repo-wiki").RequireAuthorization();
        admin.MapGet("/suggestions", ListSuggestionsAsync);
        admin.MapPost("/suggestions/{id}/approve", ApproveAsync);
        admin.MapPost("/suggestions/{id}/reject", RejectAsync);
    }

    private static async Task<IResult> ListPagesAsync(
        string owner, string repo, HttpContext http, AppDbContext db,
        RepoWikiService wiki, RepoWikiAccessService access,
        RepoWikiFeatureService features, CancellationToken ct)
    {
        if (!await features.EnabledAsync(ct))
        {
            return Results.NotFound();
        }
        if (RepoWikiValidation.NormalizeRepoSlug($"{owner}/{repo}") is null)
        {
            return Results.BadRequest(new { detail = InvalidRepoDetail });
        }
        var (user, slug) = await RequireRepoAccessAsync(
            owner, repo, http, db, access, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        if (slug is null)
        {
            return Results.Forbid();
        }
        var pages = await wiki.ListPagesAsync(slug, ct);
        return Results.Ok(new RepoWikiPagesResponse(
            slug,
            pages.Select(p => new RepoWikiPageSummaryResponse(
                p.Id, p.Slug, p.Title, p.Kind, p.Summary, p.Source, p.UpdatedAt))
                .ToList()));
    }

    private static async Task<IResult> GetPageAsync(
        string owner, string repo, string slug, HttpContext http, AppDbContext db,
        RepoWikiService wiki, RepoWikiAccessService access,
        RepoWikiFeatureService features, CancellationToken ct)
    {
        if (!await features.EnabledAsync(ct))
        {
            return Results.NotFound();
        }
        if (RepoWikiValidation.NormalizeRepoSlug($"{owner}/{repo}") is null)
        {
            return Results.BadRequest(new { detail = InvalidRepoDetail });
        }
        var (user, repoSlug) = await RequireRepoAccessAsync(
            owner, repo, http, db, access, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        if (repoSlug is null)
        {
            return Results.Forbid();
        }
        var page = await wiki.GetPageAsync(repoSlug, slug, ct);
        return page is null
            ? Results.NotFound(new { detail = "Página não encontrada." })
            : Results.Ok(ToPageResponse(page));
    }

    private static async Task<IResult> CreateSuggestionAsync(
        string owner, string repo, [FromBody] RepoWikiSuggestionRequest request,
        HttpContext http, AppDbContext db, RepoWikiService wiki,
        RepoWikiAccessService access, RepoWikiFeatureService features,
        CancellationToken ct)
    {
        if (!await features.EnabledAsync(ct))
        {
            return Results.NotFound();
        }
        if (RepoWikiValidation.NormalizeRepoSlug($"{owner}/{repo}") is null)
        {
            return Results.BadRequest(new { detail = InvalidRepoDetail });
        }
        var (user, repoSlug) = await RequireRepoAccessAsync(
            owner, repo, http, db, access, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        if (repoSlug is null)
        {
            return Results.Forbid();
        }
        var (suggestion, error) = await wiki.CreateSuggestionAsync(
            repoSlug, request, user.Id, "manual", ct);
        return error switch
        {
            RepoWikiError.None => Results.Created(
                $"/api/v1/repo-wiki/{owner}/{repo}/suggestions/{suggestion!.Id}",
                ToSuggestionResponse(suggestion)),
            RepoWikiError.DuplicatePending => Results.Conflict(
                new { detail = "duplicate_pending" }),
            _ => Results.BadRequest(new { detail = "Sugestão inválida." }),
        };
    }

    private static async Task<IResult> RefreshAsync(
        string owner, string repo, HttpContext http, AppDbContext db,
        RepoWikiService wiki, RepoWikiAccessService access,
        RepoWikiFeatureService features, CancellationToken ct)
    {
        if (!await features.EnabledAsync(ct))
        {
            return Results.NotFound();
        }
        if (RepoWikiValidation.NormalizeRepoSlug($"{owner}/{repo}") is null)
        {
            return Results.BadRequest(new { detail = InvalidRepoDetail });
        }
        var (user, repoSlug) = await RequireRepoAccessAsync(
            owner, repo, http, db, access, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        if (repoSlug is null)
        {
            return Results.Forbid();
        }
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var recent = await db.RepoWikiBootstraps.AsNoTracking().AnyAsync(b =>
            b.RepoSlug == repoSlug && b.Status == "queued" && b.UpdatedAt > now - 600, ct);
        if (recent)
        {
            return Results.StatusCode(429);
        }
        await wiki.QueueRefreshAsync(repoSlug, user.Id, ct);
        return Results.Ok(new RepoWikiRefreshResponse(repoSlug, true));
    }

    private static async Task<IResult> ListSuggestionsAsync(
        HttpContext http, AppDbContext db, string? status, string? repo, CancellationToken ct)
    {
        var admin = await RequireAdminAsync(http, db, ct);
        if (admin is null)
        {
            return Results.Unauthorized();
        }
        if (admin == false)
        {
            return Results.Forbid();
        }
        var normalized = RepoWikiValidation.NormalizeRepoSlug(repo);
        if (!string.IsNullOrWhiteSpace(repo) && normalized is null)
        {
            return Results.BadRequest(new { detail = InvalidRepoDetail });
        }
        var wanted = string.IsNullOrWhiteSpace(status) ? "pending" : status.Trim().ToLowerInvariant();
        if (wanted is not ("pending" or "approved" or "rejected"))
        {
            return Results.BadRequest(new { detail = "Status inválido." });
        }
        var rows = await db.RepoWikiSuggestions.AsNoTracking()
            .Where(s => s.Status == wanted)
            .Where(s => normalized == null || s.RepoSlug == normalized)
            .OrderByDescending(s => s.CreatedAt)
            .Take(200)
            .ToListAsync(ct);
        return Results.Ok(new RepoWikiSuggestionsResponse(
            rows.Select(ToSuggestionResponse).ToList()));
    }

    private static async Task<IResult> ApproveAsync(
        string id, HttpContext http, AppDbContext db,
        RepoWikiService wiki, CancellationToken ct)
    {
        var admin = await RequireAdminAsync(http, db, ct);
        if (admin is null)
        {
            return Results.Unauthorized();
        }
        if (admin == false)
        {
            return Results.Forbid();
        }
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        var (page, error) = await wiki.ApproveAsync(id, user!.Id, ct);
        return error switch
        {
            RepoWikiError.None => Results.Ok(
                new RepoWikiApproveResponse(id, "approved", page!.Id)),
            RepoWikiError.NotFound => Results.NotFound(
                new { detail = "Sugestão não encontrada." }),
            _ => Results.Conflict(new { detail = "Sugestão já revisada." }),
        };
    }

    private static async Task<IResult> RejectAsync(
        string id, [FromBody] RepoWikiRejectRequest request,
        HttpContext http, AppDbContext db, RepoWikiService wiki, CancellationToken ct)
    {
        var admin = await RequireAdminAsync(http, db, ct);
        if (admin is null)
        {
            return Results.Unauthorized();
        }
        if (admin == false)
        {
            return Results.Forbid();
        }
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        var error = await wiki.RejectAsync(id, user!.Id, request.Note, ct);
        return error switch
        {
            RepoWikiError.None => Results.Ok(new RepoWikiRejectResponse(id, "rejected")),
            RepoWikiError.NotFound => Results.NotFound(
                new { detail = "Sugestão não encontrada." }),
            _ => Results.Conflict(new { detail = "Sugestão já revisada." }),
        };
    }

    private static async Task<(User? User, string? RepoSlug)> RequireRepoAccessAsync(
        string owner, string repo, HttpContext http, AppDbContext db,
        RepoWikiAccessService access, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return (null, null);
        }
        var slug = RepoWikiValidation.NormalizeRepoSlug($"{owner}/{repo}");
        return slug is not null && await access.CanAccessAsync(user, slug, ct)
            ? (user, slug)
            : (user, null);
    }

    private static async Task<bool?> RequireAdminAsync(
        HttpContext http, AppDbContext db, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        return user is null ? null : user.Role == UserRoles.Admin;
    }

    private static RepoWikiPageResponse ToPageResponse(RepoWikiPage p) =>
        new(p.Id, p.RepoSlug, p.Slug, p.Title, p.Kind, p.Summary,
            p.Content, p.Source, p.UpdatedAt, p.PublishedAt);

    private static RepoWikiSuggestionResponse ToSuggestionResponse(RepoWikiSuggestion s)
    {
        IReadOnlyList<string> sources;
        try
        {
            sources = JsonSerializer.Deserialize<List<string>>(s.SourcesJson) ?? [];
        }
        catch (JsonException)
        {
            sources = [];
        }
        return new RepoWikiSuggestionResponse(
            s.Id, s.RepoSlug, s.PageId, s.Slug, s.Title, s.Kind,
            s.ProposedSummary, s.ProposedContent, s.Rationale,
            sources, s.Status, s.CreatedAt);
    }
}
