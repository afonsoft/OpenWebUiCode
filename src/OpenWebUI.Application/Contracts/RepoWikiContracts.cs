using System.Collections.Immutable;

namespace OpenWebUI.Application.Contracts;

/// <summary>Validação/normalização compartilhada da wiki por repositório.</summary>
public static class RepoWikiValidation
{
    /// <summary>Kinds aceitos na v1.</summary>
    public static readonly ImmutableHashSet<string> Kinds = ImmutableHashSet.Create(StringComparer.Ordinal,
        "overview", "architecture", "operations", "conventions",
        "decisions", "pitfalls", "runbook", "reference");

    /// <summary>Fontes aceitas na v1.</summary>
    public static readonly ImmutableHashSet<string> Sources = ImmutableHashSet.Create(StringComparer.Ordinal,
        "manual", "agent", "bootstrap", "repo-file", "deepwiki");

    /// <summary>Normaliza owner/repo para lowercase; null quando inválido/vazio.</summary>
    public static string? NormalizeRepoSlug(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        var slug = raw.Trim().ToLowerInvariant();
        return System.Text.RegularExpressions.Regex.IsMatch(
            slug, "^[a-z0-9][a-z0-9._-]{0,99}/[a-z0-9][a-z0-9._-]{0,99}$",
            System.Text.RegularExpressions.RegexOptions.None, RegexDefaults.MatchTimeout)
            ? slug
            : null;
    }

    /// <summary>Slug de página em kebab-case.</summary>
    public static bool IsValidPageSlug(string? slug) =>
        !string.IsNullOrWhiteSpace(slug)
        && System.Text.RegularExpressions.Regex.IsMatch(
            slug, "^[a-z0-9][a-z0-9-]{0,79}$",
            System.Text.RegularExpressions.RegexOptions.None, RegexDefaults.MatchTimeout);
}

/// <summary>Resumo de página publicada em listagens.</summary>
public sealed record RepoWikiPageSummaryResponse(
    string Id,
    string Slug,
    string Title,
    string Kind,
    string Summary,
    string Source,
    long UpdatedAt);

/// <summary>Lista de páginas publicadas de um repo.</summary>
public sealed record RepoWikiPagesResponse(
    string Repo,
    IReadOnlyList<RepoWikiPageSummaryResponse> Pages);

/// <summary>Página publicada completa.</summary>
public sealed record RepoWikiPageResponse(
    string Id,
    string Repo,
    string Slug,
    string Title,
    string Kind,
    string Summary,
    string Content,
    string Source,
    long UpdatedAt,
    long PublishedAt);

/// <summary>Nova sugestão manual/agente de wiki.</summary>
public sealed record RepoWikiSuggestionRequest(
    string? Slug,
    string? Title,
    string? Kind,
    string? Summary,
    string? Content,
    string? Rationale,
    IReadOnlyList<string>? Sources);

/// <summary>Sugestão criada ou revisada.</summary>
public sealed record RepoWikiSuggestionResponse(
    string Id,
    string Repo,
    string? PageId,
    string Slug,
    string Title,
    string Kind,
    string Summary,
    string Content,
    string Rationale,
    IReadOnlyList<string> Sources,
    string Status,
    long CreatedAt);

/// <summary>Lista administrativa de sugestões.</summary>
public sealed record RepoWikiSuggestionsResponse(
    IReadOnlyList<RepoWikiSuggestionResponse> Suggestions);

/// <summary>Resultado de refresh/bootstrap enfileirado.</summary>
public sealed record RepoWikiRefreshResponse(string Repo, bool Queued);

/// <summary>Resultado de approve.</summary>
public sealed record RepoWikiApproveResponse(string Id, string Status, string PageId);

/// <summary>Rejeição administrativa.</summary>
public sealed record RepoWikiRejectRequest(string? Note);

/// <summary>Resultado de reject.</summary>
public sealed record RepoWikiRejectResponse(string Id, string Status);
