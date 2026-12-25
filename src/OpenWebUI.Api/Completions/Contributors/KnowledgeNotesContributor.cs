using Microsoft.EntityFrameworkCore;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;
using OpenWebUI.Infrastructure.SystemPrompt;

namespace OpenWebUI.Api.Completions.Contributors;

/// <summary>
/// Bloco de notas de conhecimento (SPEC-20261104-customize-hub RF-004):
/// injeta no system prompt as <see cref="Domain.KnowledgeNote"/>s efetivas —
/// pinadas sempre; demais quando o trigger casa a última mensagem do
/// usuário. Escopo: globais (<c>UserId null</c>) menos tombstones
/// (<c>u:{id}:knowledge-disabled</c>) + pessoais do chamador. Tier Dynamic —
/// o conteúdo depende da mensagem corrente.
/// </summary>
public sealed class KnowledgeNotesContributor(
    AppDbContext db, UserConfigOverlayService overlay) : ISystemPromptContributor
{
    /// <inheritdoc />
    public int Order => 73;

    /// <inheritdoc />
    public string ContributorId => "knowledge-notes";

    /// <inheritdoc />
    public PromptPriority Priority => PromptPriority.MemoryAndSkills;

    /// <inheritdoc />
    public PromptTrustLevel Trust => PromptTrustLevel.User;

    /// <inheritdoc />
    public PromptEvictionPolicy Eviction => PromptEvictionPolicy.TruncateTail;

    /// <inheritdoc />
    public int MaxChars => MaxBlockChars;

    /// <inheritdoc />
    public PromptCacheTier CacheTier => PromptCacheTier.Dynamic;

    /// <summary>Teto total do bloco de conhecimento (chars).</summary>
    public const int MaxBlockChars = 4000;

    /// <summary>
    /// Contribui com contexto para o prompt do sistema de forma assíncrona.
    /// </summary>
    public async Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx)
    {
        var disabled = await overlay.GetKnowledgeDisabledAsync(ctx.User.Id, ctx.Ct);
        var notes = await db.KnowledgeNotes.AsNoTracking()
            .Where(n => n.UserId == null || n.UserId == ctx.User.Id)
            .ToListAsync(ctx.Ct);
        var boundRepo = (await ctx.GetRepoBindingAsync())?.Repo;
        var effective = notes
            .Where(n => n.UserId is not null || !disabled.Contains(n.Id))
            .Where(n => n.RepoSlug is null
                || string.Equals(n.RepoSlug, boundRepo, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (effective.Count == 0)
        {
            return [];
        }

        var text = ctx.LastUserText ?? string.Empty;
        var pinned = effective.Where(n => n.Pinned);
        var matched = effective
            .Where(n => !n.Pinned && Matches(n.Trigger, text));
        var ordered = pinned.Concat(matched)
            .OrderByDescending(n => n.UpdatedAt);

        var sections = new List<string>();
        var chars = 0;
        foreach (var note in ordered)
        {
            var section = $"## Knowledge: {note.Title}\n{note.Content}";
            if (chars + section.Length > MaxBlockChars)
            {
                break;
            }
            chars += section.Length;
            sections.Add(section);
        }
        return sections;
    }

    /// <summary>Trigger = termos separados por vírgula/ponto-e-vírgula —
    /// basta um termo estar contido no texto (case-insensitive).</summary>
    private static bool Matches(string? trigger, string text)
    {
        if (string.IsNullOrWhiteSpace(trigger) || string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        return trigger.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries
                | StringSplitOptions.TrimEntries)
            .Any(term => text.Contains(term, StringComparison.OrdinalIgnoreCase));
    }
}
