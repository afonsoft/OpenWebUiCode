using Microsoft.EntityFrameworkCore;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>Controle de acesso de leitura/escrita da wiki organizacional.</summary>
public sealed class RepoWikiAccessService(AppDbContext db, WorkspaceRepoService repos)
{
    /// <summary>Admin acessa tudo; usuário comum precisa ter binding global ou em chat.</summary>
    public async Task<bool> CanAccessAsync(User user, string repoSlug, CancellationToken ct)
    {
        if (user.Role == UserRoles.Admin)
        {
            return true;
        }
        var repo = RepoWikiValidation.NormalizeRepoSlug(repoSlug);
        if (repo is null)
        {
            return false;
        }
        var global = await repos.GetBindingAsync(user.Id, ct);
        if (Matches(global, repo))
        {
            return true;
        }

        var chatIds = await db.Chats.AsNoTracking()
            .Where(c => c.UserId == user.Id)
            .Select(c => c.Id)
            .ToListAsync(ct);
        foreach (var chatId in chatIds)
        {
            if (Matches(await repos.GetChatBindingAsync(chatId, ct), repo))
            {
                return true;
            }
        }
        return false;
    }

    private static bool Matches(WorkspaceRepoBinding? binding, string repo) =>
        binding is not null
        && string.Equals(
            RepoWikiValidation.NormalizeRepoSlug(binding.Repo), repo, StringComparison.Ordinal);
}
