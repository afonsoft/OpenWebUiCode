using System.Text.Json;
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

        var chatIds = (await db.Chats.AsNoTracking()
                .Where(c => c.UserId == user.Id)
                .Select(c => c.Id)
                .ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        if (chatIds.Count == 0)
        {
            return false;
        }

        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        foreach (var chunk in chatIds.Chunk(500))
        {
            var keys = chunk.Select(id => $"chat:{id}:workspace.repo").ToArray();
            var rows = await db.ConfigEntries.AsNoTracking()
                .Where(c => keys.Contains(c.Key))
                .Select(c => c.ValueJson)
                .ToListAsync(ct);
            foreach (var valueJson in rows)
            {
                WorkspaceRepoBinding? binding;
                try
                {
                    binding = JsonSerializer.Deserialize<WorkspaceRepoBinding>(valueJson, json);
                }
                catch (JsonException)
                {
                    continue;
                }
                if (Matches(binding, repo))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool Matches(WorkspaceRepoBinding? binding, string repo) =>
        binding is not null
        && binding.IsRepoVerified
        && string.Equals(
            RepoWikiValidation.NormalizeRepoSlug(binding.Repo), repo, StringComparison.Ordinal);
}
