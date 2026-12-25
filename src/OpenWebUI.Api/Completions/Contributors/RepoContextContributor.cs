using OpenWebUI.Infrastructure.Services;
using OpenWebUI.Infrastructure.SystemPrompt;

namespace OpenWebUI.Api.Completions.Contributors;

/// <summary>Bloco dinâmico da cadeia interna de contexto de repositório.</summary>
public sealed class RepoContextContributor(RepoContextService repoContext)
    : ISystemPromptContributor
{
    /// <inheritdoc />
    public int Order => 74;

    /// <inheritdoc />
    public string ContributorId => "repo-context";

    /// <inheritdoc />
    public PromptPriority Priority => PromptPriority.ProjectContext;

    /// <inheritdoc />
    public PromptTrustLevel Trust => PromptTrustLevel.External;

    /// <inheritdoc />
    public PromptEvictionPolicy Eviction => PromptEvictionPolicy.TruncateTail;

    /// <inheritdoc />
    public PromptCacheTier CacheTier => PromptCacheTier.Dynamic;

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx)
    {
        var binding = await ctx.GetRepoBindingAsync();
        if (binding is null)
        {
            return [];
        }
        var workdir = await ctx.GetWorkdirAsync();
        var block = await repoContext.BuildAsync(
            binding, workdir, ctx.LastUserText ?? string.Empty, ctx.User.Id, ctx.Ct);
        return string.IsNullOrWhiteSpace(block) ? [] : [block];
    }
}
