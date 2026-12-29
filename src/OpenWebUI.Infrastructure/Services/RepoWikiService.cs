using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>Erros controlados da wiki por repositório.</summary>
public enum RepoWikiError
{
    /// <summary>Sem erro.</summary>
    None = 0,
    /// <summary>Input inválido.</summary>
    InvalidInput,
    /// <summary>Já existe sugestão pendente para repo+slug.</summary>
    DuplicatePending,
    /// <summary>Registro não encontrado.</summary>
    NotFound,
    /// <summary>Sugestão já revisada.</summary>
    AlreadyReviewed,
}

/// <summary>Resultado lexical compacto de uma página da wiki.</summary>
public sealed record RepoWikiSearchResult(
    string PageId,
    string RepoSlug,
    string Slug,
    string Title,
    string Kind,
    string Summary,
    string Snippet,
    int Score);

/// <summary>Serviço central da wiki organizacional por repositório.</summary>
public sealed class RepoWikiService(AppDbContext db)
{
    private const string PendingStatus = "pending";

    /// <summary>Caps explícitos de input — acima disso a sugestão é rejeitada.</summary>
    public const int MaxTitleChars = 200;
    /// <summary>Cap do resumo proposto.</summary>
    public const int MaxSummaryChars = 2000;
    /// <summary>Cap do conteúdo proposto.</summary>
    public const int MaxContentChars = 20000;
    /// <summary>Cap da rationale.</summary>
    public const int MaxRationaleChars = 2000;
    /// <summary>Máximo de fontes rastreáveis por sugestão.</summary>
    public const int MaxSources = 20;

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "como", "para", "com", "uma", "the", "and", "for", "how", "fazer", "sobre",
    };

    /// <summary>Lista páginas publicadas do repo.</summary>
    public async Task<IReadOnlyList<RepoWikiPage>> ListPagesAsync(
        string repoSlug, CancellationToken ct)
    {
        var repo = RepoWikiValidation.NormalizeRepoSlug(repoSlug);
        return repo is null
            ? []
            : await db.RepoWikiPages.AsNoTracking()
                .Where(p => p.RepoSlug == repo)
                .OrderBy(p => p.Slug)
                .ToListAsync(ct);
    }

    /// <summary>Lê uma página publicada por slug.</summary>
    public async Task<RepoWikiPage?> GetPageAsync(
        string repoSlug, string slug, CancellationToken ct)
    {
        var repo = RepoWikiValidation.NormalizeRepoSlug(repoSlug);
        var pageSlug = slug.Trim().ToLowerInvariant();
        return repo is null || !RepoWikiValidation.IsValidPageSlug(pageSlug)
            ? null
            : await db.RepoWikiPages.AsNoTracking()
                .FirstOrDefaultAsync(p => p.RepoSlug == repo && p.Slug == pageSlug, ct);
    }

    /// <summary>Cria uma sugestão pendente sem publicar conteúdo.</summary>
    public async Task<(RepoWikiSuggestion? Suggestion, RepoWikiError Error)> CreateSuggestionAsync(
        string repoSlug, RepoWikiSuggestionRequest request, string? userId,
        string source, CancellationToken ct)
    {
        var repo = RepoWikiValidation.NormalizeRepoSlug(repoSlug);
        var slug = request.Slug?.Trim().ToLowerInvariant() ?? string.Empty;
        var kind = request.Kind?.Trim().ToLowerInvariant() ?? "reference";
        if (repo is null || !RepoWikiValidation.IsValidPageSlug(slug)
            || string.IsNullOrWhiteSpace(request.Title)
            || string.IsNullOrWhiteSpace(request.Content)
            || request.Title.Trim().Length > MaxTitleChars
            || request.Content.Trim().Length > MaxContentChars
            || request.Summary?.Trim().Length > MaxSummaryChars
            || request.Rationale?.Trim().Length > MaxRationaleChars
            || (request.Sources?.Count ?? 0) > MaxSources
            || request.Sources?.Any(s => string.IsNullOrWhiteSpace(s) || s.Length > 500) == true
            || !RepoWikiValidation.Kinds.Contains(kind)
            || !RepoWikiValidation.Sources.Contains(source))
        {
            return (null, RepoWikiError.InvalidInput);
        }

        var duplicate = await db.RepoWikiSuggestions.AnyAsync(s =>
            s.RepoSlug == repo && s.Slug == slug && s.Status == PendingStatus, ct);
        if (duplicate)
        {
            return (null, RepoWikiError.DuplicatePending);
        }

        var page = await db.RepoWikiPages.FirstOrDefaultAsync(
            p => p.RepoSlug == repo && p.Slug == slug, ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var suggestion = new RepoWikiSuggestion
        {
            RepoSlug = repo,
            PageId = page?.Id,
            Slug = slug,
            Title = request.Title.Trim(),
            Kind = kind,
            ProposedSummary = request.Summary?.Trim() ?? string.Empty,
            ProposedContent = request.Content.Trim(),
            Rationale = request.Rationale?.Trim() ?? string.Empty,
            SourcesJson = JsonSerializer.Serialize(request.Sources ?? []),
            Status = PendingStatus,
            Source = source,
            ProposedByUserId = userId,
            CreatedAt = now,
        };
        db.RepoWikiSuggestions.Add(suggestion);
        await db.SaveChangesAsync(ct);
        return (suggestion, RepoWikiError.None);
    }

    /// <summary>Aprova sugestão e publica/atualiza a página na mesma transação.</summary>
    public async Task<(RepoWikiPage? Page, RepoWikiError Error)> ApproveAsync(
        string suggestionId, string adminUserId, CancellationToken ct)
    {
        var suggestion = await db.RepoWikiSuggestions.FirstOrDefaultAsync(
            s => s.Id == suggestionId, ct);
        if (suggestion is null)
        {
            return (null, RepoWikiError.NotFound);
        }
        if (suggestion.Status != PendingStatus)
        {
            return (null, RepoWikiError.AlreadyReviewed);
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var page = await db.RepoWikiPages.FirstOrDefaultAsync(
            p => p.RepoSlug == suggestion.RepoSlug && p.Slug == suggestion.Slug, ct);
        if (page is null)
        {
            page = new RepoWikiPage
            {
                RepoSlug = suggestion.RepoSlug,
                Slug = suggestion.Slug,
                CreatedAt = now,
                PublishedAt = now,
                CreatedByUserId = suggestion.ProposedByUserId,
            };
            db.RepoWikiPages.Add(page);
        }
        page.Title = suggestion.Title;
        page.Kind = suggestion.Kind;
        page.Summary = suggestion.ProposedSummary;
        page.Content = suggestion.ProposedContent;
        page.Source = suggestion.Source;
        page.ApprovedByUserId = adminUserId;
        page.ContentHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(suggestion.ProposedContent)))
            .ToLowerInvariant();
        page.UpdatedAt = now;

        suggestion.Status = "approved";
        suggestion.PageId = page.Id;
        suggestion.ReviewedByUserId = adminUserId;
        suggestion.ReviewedAt = now;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return (page, RepoWikiError.None);
    }

    /// <summary>Rejeita sugestão preservando auditoria.</summary>
    public async Task<RepoWikiError> RejectAsync(
        string suggestionId, string adminUserId, string? note, CancellationToken ct)
    {
        var suggestion = await db.RepoWikiSuggestions.FirstOrDefaultAsync(
            s => s.Id == suggestionId, ct);
        if (suggestion is null)
        {
            return RepoWikiError.NotFound;
        }
        if (suggestion.Status != PendingStatus)
        {
            return RepoWikiError.AlreadyReviewed;
        }
        suggestion.Status = "rejected";
        suggestion.ReviewedByUserId = adminUserId;
        suggestion.ReviewNote = note?.Trim();
        suggestion.ReviewedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await db.SaveChangesAsync(ct);
        return RepoWikiError.None;
    }

    /// <summary>Retrieval lexical determinístico com cap de páginas e caracteres.</summary>
    public async Task<IReadOnlyList<RepoWikiSearchResult>> SearchAsync(
        string repoSlug, string query, int maxPages, int maxChars, CancellationToken ct)
    {
        var repo = RepoWikiValidation.NormalizeRepoSlug(repoSlug);
        if (repo is null)
        {
            return [];
        }
        var pages = await db.RepoWikiPages.AsNoTracking()
            .Where(p => p.RepoSlug == repo)
            .ToListAsync(ct);
        var terms = query.Split([' ', '\t', '\r', '\n', '/', '-', '_', '.', ':'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.Trim().ToLowerInvariant())
            .Where(t => t.Length >= 3 && !StopWords.Contains(t))
            .Distinct()
            .ToList();

        var scored = pages.Select(p => new
            {
                Page = p,
                Score = terms.Sum(term =>
                    (p.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ? 5 : 0)
                    + (p.Summary.Contains(term, StringComparison.OrdinalIgnoreCase) ? 3 : 0)
                    + (p.Content.Contains(term, StringComparison.OrdinalIgnoreCase) ? 1 : 0)),
            })
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenByDescending(x => x.Page.UpdatedAt)
            .ThenBy(x => x.Page.Slug)
            .Take(Math.Max(1, maxPages))
            .Select(x => x.Page)
            .ToList();

        if (scored.Count == 0)
        {
            var fallback = pages
                .OrderBy(p => p.Kind == "overview" ? 0 : 1)
                .ThenByDescending(p => p.UpdatedAt)
                .ThenBy(p => p.Slug)
                .FirstOrDefault();
            if (fallback is not null)
            {
                scored.Add(fallback);
            }
        }

        var results = new List<RepoWikiSearchResult>();
        var remaining = Math.Max(0, maxChars);
        foreach (var page in scored)
        {
            if (remaining <= 0)
            {
                break;
            }
            var body = string.IsNullOrWhiteSpace(page.Summary)
                ? page.Content
                : page.Summary + "\n" + page.Content;
            var snippet = body.Length <= remaining ? body : body[..remaining];
            results.Add(new RepoWikiSearchResult(
                page.Id, page.RepoSlug, page.Slug, page.Title, page.Kind,
                page.Summary, snippet, ScoreFor(page)));
            remaining -= snippet.Length;
        }
        return results;

        int ScoreFor(RepoWikiPage p) => terms.Sum(term =>
            (p.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ? 5 : 0)
            + (p.Summary.Contains(term, StringComparison.OrdinalIgnoreCase) ? 3 : 0)
            + (p.Content.Contains(term, StringComparison.OrdinalIgnoreCase) ? 1 : 0));
    }


    /// <summary>Bootstrap só faz sentido quando não há sugestão pendente nem
    /// tentativa recente — evita custo de LLM a cada prompt enquanto a revisão
    /// administrativa está aberta e limita re-tentativas a ~1h.</summary>
    public async Task<bool> ShouldQueueBootstrapAsync(string repoSlug, CancellationToken ct)
    {
        var repo = RepoWikiValidation.NormalizeRepoSlug(repoSlug);
        if (repo is null)
        {
            return false;
        }
        var hasPending = await db.RepoWikiSuggestions.AsNoTracking().AnyAsync(
            s => s.RepoSlug == repo && s.Status == PendingStatus, ct);
        if (hasPending)
        {
            return false;
        }
        var recentAfter = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 3600;
        return !await db.RepoWikiBootstraps.AsNoTracking().AnyAsync(
            b => b.RepoSlug == repo && b.UpdatedAt > recentAfter, ct);
    }

    /// <summary>Marca bootstrap/refresh persistente para processamento em background.</summary>
    public async Task<RepoWikiBootstrap> QueueRefreshAsync(
        string repoSlug, string? userId, CancellationToken ct)
    {
        var repo = RepoWikiValidation.NormalizeRepoSlug(repoSlug)
            ?? throw new ArgumentException("RepoSlug inválido", nameof(repoSlug));
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var marker = await db.RepoWikiBootstraps.FirstOrDefaultAsync(
            b => b.RepoSlug == repo, ct);
        if (marker is null)
        {
            marker = new RepoWikiBootstrap
            {
                RepoSlug = repo,
                CreatedAt = now,
                UpdatedAt = now,
                Status = "queued",
                RequestedByUserId = userId,
            };
            db.RepoWikiBootstraps.Add(marker);
        }
        else
        {
            marker.Status = "queued";
            marker.RequestedByUserId = userId ?? marker.RequestedByUserId;
            marker.UpdatedAt = now;
        }
        await db.SaveChangesAsync(ct);
        return marker;
    }
}
