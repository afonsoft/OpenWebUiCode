using System.Text.Json;
using Microsoft.Extensions.Caching.Hybrid;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Cliente interno do DeepWiki MCP público. Não depende do MCP seedado no
/// catálogo do usuário. A consulta é propositalmente genérica e recebe apenas
/// o slug público do repo — nunca texto do prompt do usuário.
/// </summary>
public sealed class DeepWikiClientService(
    HybridCache cache,
    ConfigService config,
    GitHubService? github = null,
    McpClientService? mcp = null,
    Func<string, string, CancellationToken, Task<string?>>? transport = null,
    Func<string, string, CancellationToken, Task<bool?>>? visibility = null)
{
    /// <summary>Tamanho máximo do trecho injetado no prompt.</summary>
    public const int MaxPromptChars = 1200;

    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);
    private const string GenericQuestion =
        "Summarize the repository architecture, main modules, runtime flow, "
        + "and operational conventions for an AI coding agent.";

    /// <summary>
    /// Consulta DeepWiki somente quando um binding verificado confirma repo público.
    /// Em todo cache miss a visibilidade é revalidada: IsPublic é apenas a última
    /// confirmação conhecida e pode estar obsoleta após 24h de cache.
    /// </summary>
    public async Task<string?> GetArchitectureSummaryAsync(
        WorkspaceRepoBinding binding, string? userId, CancellationToken ct)
    {
        var features = new RepoWikiFeatureService(config);
        if (!await features.DeepWikiEnabledAsync(ct)
            || binding.IsPublic is not true
            || !binding.IsRepoVerified
            || string.IsNullOrWhiteSpace(userId))
        {
            return null;
        }
        var repo = RepoWikiValidation.NormalizeRepoSlug(binding.Repo);
        if (repo is null)
        {
            return null;
        }

        var key = $"deepwiki:architecture:{repo}";
        var cached = await cache.GetOrCreateAsync(
            key,
            async cancel => await FetchIfStillPublicAsync(repo, userId, cancel) ?? string.Empty,
            new HybridCacheEntryOptions
            {
                Expiration = CacheTtl,
                LocalCacheExpiration = CacheTtl,
            },
            cancellationToken: ct);
        if (string.IsNullOrWhiteSpace(cached))
        {
            // Miss/timeout não vira cache negativo de 24h: repos recém-indexados
            // podem aparecer sem esperar um dia inteiro.
            await cache.RemoveAsync(key, ct);
            return null;
        }
        return cached.Length <= MaxPromptChars ? cached : cached[..MaxPromptChars];
    }

    private async Task<string?> FetchIfStillPublicAsync(
        string repo, string userId, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            if (!await IsStillPublicAsync(repo, userId, timeout.Token))
            {
                return null;
            }
            return await FetchAsync(repo, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Timeout da revalidação/consulta externa falha fechado; só o
            // cancelamento explícito do request do usuário deve propagar.
            return null;
        }
    }

    private async Task<bool> IsStillPublicAsync(
        string repo, string userId, CancellationToken ct)
    {
        if (visibility is not null)
        {
            return await visibility(userId, repo, ct) is true;
        }
        if (github is null)
        {
            return false;
        }
        var parts = repo.Split('/', 2);
        return await github.GetRepoVisibilityAsync(userId, parts[0], parts[1], ct) is true;
    }

    private async Task<string?> FetchAsync(string repo, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            if (transport is not null)
            {
                return await transport(repo, GenericQuestion, timeout.Token);
            }
            if (mcp is null)
            {
                return null;
            }

            var server = new McpServer
            {
                Id = "internal-deepwiki",
                Name = "deepwiki-internal",
                Transport = "http",
                Url = "https://mcp.deepwiki.com/mcp",
                Enabled = true,
            };
            var args = JsonSerializer.Serialize(new
            {
                repoName = repo,
                question = GenericQuestion,
            });
            var result = await mcp.CallToolAsync(server, "ask_question", args, timeout.Token);
            return result.StartsWith("Erro:", StringComparison.OrdinalIgnoreCase)
                ? null
                : result;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            or InvalidOperationException)
        {
            return null;
        }
    }
}
