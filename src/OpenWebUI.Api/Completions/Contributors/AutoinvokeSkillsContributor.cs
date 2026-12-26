using OpenWebUI.Infrastructure.Services;
using OpenWebUI.Infrastructure.SystemPrompt;

namespace OpenWebUI.Api.Completions.Contributors;

/// <summary>
/// Bloco 3.5b: skills <c>autoinvoke:true</c> (SPEC-20261018-agent-polish
/// RF-002) — skills do repo/global/catálogo remoto cujo frontmatter marca
/// autoinvoke têm o corpo injetado direto no system prompt como
/// <c>## Skill: {name}</c>, sem precisar ser invocadas. Respeita os
/// toggles de skill do usuário (<c>u:{id}:skills-disabled</c>) e o
/// deny global do admin — skill desligada nunca entra.
/// </summary>
public sealed class AutoinvokeSkillsContributor(
    SkillDiscoveryService skills,
    RemoteSkillCatalog remote,
    UserConfigOverlayService overlay,
    ConfigService config) : ISystemPromptCatalogFallbackContributor
{
    /// <inheritdoc />
    public int Order => 72;

    /// <inheritdoc />
    public string ContributorId => "autoinvoke-skills";

    /// <inheritdoc />
    public PromptPriority Priority => PromptPriority.MemoryAndSkills;

    /// <inheritdoc />
    public PromptTrustLevel Trust => PromptTrustLevel.WorkspaceUntrusted;

    /// <inheritdoc />
    public PromptEvictionPolicy Eviction => PromptEvictionPolicy.DegradeToCatalogOnly;

    /// <inheritdoc />
    public int MaxChars => MaxBlockChars;

    /// <summary>Teto total do bloco de skills autoinvoked (chars).</summary>
    public const int MaxBlockChars = 4000;

    /// <summary>
    /// Contribui com contexto para o prompt do sistema de forma assíncrona.
    /// </summary>
    public async Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx)
    {
        var sections = new List<string>();
        var chars = 0;
        foreach (var skill in await EnabledAutoinvokeSkillsAsync(ctx))
        {
            var section = $"## Skill: {skill.Name}\n{skill.Body}";
            if (chars + section.Length > MaxBlockChars)
            {
                break;
            }
            chars += section.Length;
            sections.Add(section);
        }
        return sections;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string?>> ContributeCatalogAsync(PromptContext ctx)
    {
        var enabled = await EnabledAutoinvokeSkillsAsync(ctx);
        var catalogs = new List<string?>();
        var chars = 0;
        foreach (var skill in enabled)
        {
            var fullLength = $"## Skill: {skill.Name}\n{skill.Body}".Length;
            if (chars + fullLength > MaxBlockChars)
            {
                break;
            }
            chars += fullLength;
            var description = string.IsNullOrWhiteSpace(skill.Description)
                ? "(sem descrição)" : skill.Description.Replace('\n', ' ');
            catalogs.Add($"## Skill: {skill.Name}\n- {skill.Name} — {description}; "
                + $"load full instructions with builtin:skill{{{skill.Name}}}.");
        }
        return catalogs;
    }

    /// <summary>Carrega as mesmas skills autoinvoked elegíveis usadas pelo corpo completo.</summary>
    private async Task<List<(string Name, string Description, string Body)>>
        EnabledAutoinvokeSkillsAsync(PromptContext ctx)
    {
        if (ctx.Items.TryGetValue(typeof(AutoinvokeSkillsContributor), out var cached)
            && cached is List<(string Name, string Description, string Body)> memoized)
        {
            return memoized;
        }
        await remote.RefreshIfStaleAsync(config, ctx.Ct);

        var workdir = await ctx.GetWorkdirAsync();
        var scan = skills.Scan(
            string.IsNullOrWhiteSpace(workdir) ? null : workdir);
        var auto = scan.Skills.Where(s => s.Autoinvoke).ToList();
        if (auto.Count == 0)
        {
            return [];
        }

        var hidden = await overlay.HiddenSkillNamesAsync(ctx.User.Id, ctx.Ct);
        var adminOff = await overlay.AdminDisabledSkillNamesAsync(ctx.Ct);
        var enabled = auto
            .Where(s => !hidden.Contains(s.Name) && !adminOff.Contains(s.Name))
            .Select(s => (s.Name, s.Description, s.Body))
            .ToList();
        ctx.Items[typeof(AutoinvokeSkillsContributor)] = enabled;
        return enabled;
    }
}
