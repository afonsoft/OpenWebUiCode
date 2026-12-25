using OpenWebUI.Infrastructure.Services;
using OpenWebUI.Infrastructure.SystemPrompt;

namespace OpenWebUI.Api.Completions.Contributors;

/// <summary>
/// Bloco de orientação compacta do repositório
/// (SPEC-20261128-repo-orientation-map): injeta um mapa heurístico pequeno
/// quando há repo binding. Fica no tier dinâmico — depende do estado do
/// workspace e não pode invalidar o prefixo estático de prompt cache.
/// </summary>
public sealed class RepoOrientationContributor(RepoOrientationService orientation)
    : ISystemPromptContributor
{
    /// <inheritdoc />
    public int Order => 72;

    /// <inheritdoc />
    public string ContributorId => "repo-orientation";

    /// <inheritdoc />
    public PromptPriority Priority => PromptPriority.Orientation;

    /// <inheritdoc />
    public PromptTrustLevel Trust => PromptTrustLevel.WorkspaceUntrusted;

    /// <inheritdoc />
    public PromptEvictionPolicy Eviction => PromptEvictionPolicy.TruncateTail;

    /// <inheritdoc />
    public PromptCacheTier CacheTier => PromptCacheTier.Dynamic;

    /// <summary>
    /// Contribui com contexto para o prompt do sistema de forma assíncrona.
    /// </summary>
    public async Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx)
    {
        if (await ctx.GetRepoBindingAsync() is null)
        {
            return [];
        }
        var workdir = await ctx.GetWorkdirAsync();
        if (string.IsNullOrWhiteSpace(workdir) || !Directory.Exists(workdir))
        {
            return [];
        }
        var snapshot = orientation.GetSnapshot(workdir);
        return snapshot.FilesScanned == 0 ? [] : [snapshot.Map];
    }
}
