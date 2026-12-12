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
    McpClientService? mcp = null,
    Func<string, string, CancellationToken, Task<string?>>? transport = null)
{
    /// <summary>Tamanho máximo do trecho injetado no prompt.</summary>
    public const int MaxPromptChars = 1200;

    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(24);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);
    private const string GenericQuestion =
        "Summarize the repository architecture, main modules, runtime flow, "
        + "and operational conventions for an AI coding agent.";

    /// <summary>Consulta DeepWiki somente quando o binding confirma repo público.</summary>
    public async Task<string?> GetArchitectureSummaryAsync(
        WorkspaceRepoBinding binding, CancellationToken ct)
    {
        var features = new RepoWikiFeatureService(config);
        if (!await features.DeepWikiEnabledAsync(ct) || binding.IsPublic is not true)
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
            async cancel => await FetchAsync(repo, cancel) ?? string.Empty,
            new HybridCacheEntryOptions
            {
                Expiration = CacheTtl,
                LocalCacheExpiration = CacheTtl,
            },
            cancellationToken: ct);
        return string.IsNullOrWhiteSpace(cached)
            ? null
            : cached.Length <= MaxPromptChars ? cached : cached[..MaxPromptChars];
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
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException
            or JsonException or InvalidOperationException or OperationCanceledException)
        {
            return null;
        }
    }
}
