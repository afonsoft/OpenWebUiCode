using Microsoft.EntityFrameworkCore;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Resolve a entry custom executável por id/nome/alias com a mesma
/// precedência da pipeline de completions: id/nome direto antes de alias e
/// somente entries ativas owner/public que passem pela ACL de modelo.
/// </summary>
public static class ExecutableModelResolver
{
    /// <summary>
    /// Resolve a entry executável para o ref informado, ou null quando não
    /// há entry custom acessível.
    /// </summary>
    public static async Task<ModelEntry?> ResolveAsync(
        AppDbContext db, User user, string modelRef, CancellationToken ct)
    {
        var (baseRef, variantId) = ModelVariantService.Split(modelRef);
        HashSet<string>? groupIds = null;
        async Task<HashSet<string>> LoadGroupIdsAsync()
        {
            groupIds ??= (await db.GroupMembers.AsNoTracking()
                .Where(g => g.UserId == user.Id)
                .Select(g => g.GroupId)
                .ToListAsync(ct)).ToHashSet();
            return groupIds;
        }

        var customModel = await FindModelAsync(
            db, user, baseRef, LoadGroupIdsAsync, ct);
        if (customModel is null && variantId is not null)
        {
            customModel = await FindModelAsync(
                db, user, modelRef, LoadGroupIdsAsync, ct);
        }
        return customModel ?? await FindByAliasAsync(
            db, user, baseRef, LoadGroupIdsAsync, ct);
    }

    private static async Task<ModelEntry?> FindModelAsync(
        AppDbContext db, User user, string modelRef,
        Func<Task<HashSet<string>>> loadGroupIds, CancellationToken ct)
    {
        var candidates = await db.ModelEntries.AsNoTracking()
            .Where(m => m.IsActive && (m.Id == modelRef || m.Name == modelRef)
                && (m.UserId == user.Id || m.UserId == "public"))
            .ToListAsync(ct);
        if (candidates.Count == 0)
        {
            return null;
        }
        var groups = await loadGroupIds();
        return candidates.FirstOrDefault(m => ModelAccessControl.HasAccess(
            user, m.UserId, m.AccessGrantsJson, groups));
    }

    private static async Task<ModelEntry?> FindByAliasAsync(
        AppDbContext db, User user, string modelRef,
        Func<Task<HashSet<string>>> loadGroupIds, CancellationToken ct)
    {
        var matches = (await db.ModelEntries.AsNoTracking()
            .Where(m => m.IsActive && m.MetaJson != null
                && (m.UserId == user.Id || m.UserId == "public"))
            .ToListAsync(ct))
            .Where(m => ModelVariantService.MatchesAlias(m.MetaJson, modelRef))
            .ToList();
        if (matches.Count == 0)
        {
            return null;
        }
        var groups = await loadGroupIds();
        return matches.FirstOrDefault(m => ModelAccessControl.HasAccess(
            user, m.UserId, m.AccessGrantsJson, groups));
    }
}
