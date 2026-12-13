namespace OpenWebUI.Infrastructure.Services;

/// <summary>Feature flags da wiki por repositório. Variáveis de ambiente
/// <c>REPO_WIKI_ENABLED</c>/<c>REPO_WIKI_DEEPWIKI_ENABLED</c> têm precedência
/// sobre a config persistida.</summary>
public sealed class RepoWikiFeatureService(ConfigService config)
{
    /// <summary>Flag master — false desliga injeção, bootstrap e custo externo/LLM.</summary>
    public Task<bool> EnabledAsync(CancellationToken ct = default) =>
        GetFlagAsync("REPO_WIKI_ENABLED", "repowiki.enabled", true, ct);

    /// <summary>Flag da etapa externa DeepWiki (também exige master).</summary>
    public async Task<bool> DeepWikiEnabledAsync(CancellationToken ct = default) =>
        await EnabledAsync(ct)
        && await GetFlagAsync("REPO_WIKI_DEEPWIKI_ENABLED", "repowiki.deepwiki.enabled", true, ct);

    private async Task<bool> GetFlagAsync(
        string envName, string key, bool defaultValue, CancellationToken ct)
    {
        if (Environment.GetEnvironmentVariable(envName) is { Length: > 0 } raw
            && bool.TryParse(raw, out var envValue))
        {
            return envValue;
        }
        return await config.GetAsync(key, defaultValue, ct);
    }
}
