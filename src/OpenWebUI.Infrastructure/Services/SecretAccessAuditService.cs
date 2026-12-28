using Microsoft.EntityFrameworkCore;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Persiste e consulta auditoria de acesso/injeção do vault de secrets.
/// Eventos de injeção contêm apenas metadados operacionais agregados; eventos
/// server-only podem incluir consumer/ref/resultado operacional — nunca valores.
/// </summary>
public sealed class SecretAccessAuditService(AppDbContext db)
{
    /// <summary>Limite máximo de linhas devolvidas por consulta.</summary>
    private const int MaxTake = 200;

    /// <summary>Registra um evento de auditoria.</summary>
    public async Task RecordAsync(
        string? userId, string level, string action, string? surface,
        int count, CancellationToken ct)
    {
        db.SecretAccessAudits.Add(new SecretAccessAudit
        {
            UserId = userId,
            Level = level,
            Action = action,
            Surface = surface,
            Count = Math.Max(0, count),
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Registra uma resolução server-only sem incluir valor nem material sensível.</summary>
    public Task RecordServerResolveAsync(
        string? userId, string consumer, string secretRef, string result,
        CancellationToken ct)
    {
        db.SecretAccessAudits.Add(new SecretAccessAudit
        {
            UserId = userId,
            Level = "server",
            Action = "server-resolve",
            Surface = null,
            Count = result == "resolved" ? 1 : 0,
            Consumer = consumer,
            SecretRef = secretRef,
            Result = result,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        });
        return db.SaveChangesAsync(ct);
    }

    /// <summary>Registra o resultado do backfill server-only sem valores sensíveis.</summary>
    public Task RecordServerBackfillAsync(
        string? userId, string secretRef, string result, CancellationToken ct)
    {
        db.SecretAccessAudits.Add(new SecretAccessAudit
        {
            UserId = userId,
            Level = "server",
            Action = "server-backfill",
            Count = result is "migrated" or "marked" ? 1 : 0,
            Consumer = "server-backfill",
            SecretRef = secretRef,
            Result = result,
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        });
        return db.SaveChangesAsync(ct);
    }

    /// <summary>Lista eventos do próprio usuário, mais recentes primeiro.</summary>
    public async Task<IReadOnlyList<SecretAccessAudit>> ListForUserAsync(
        string userId, int take, CancellationToken ct) =>
        await db.SecretAccessAudits.AsNoTracking()
            .Where(a => a.UserId == userId)
            .OrderByDescending(a => a.CreatedAt)
            .ThenByDescending(a => a.Id)
            .Take(ClampTake(take))
            .ToListAsync(ct);

    /// <summary>Lista todos os eventos para admin, mais recentes primeiro.</summary>
    public async Task<IReadOnlyList<SecretAccessAudit>> ListAllAsync(
        int take, CancellationToken ct) =>
        await db.SecretAccessAudits.AsNoTracking()
            .OrderByDescending(a => a.CreatedAt)
            .ThenByDescending(a => a.Id)
            .Take(ClampTake(take))
            .ToListAsync(ct);

    private static int ClampTake(int take) => Math.Clamp(take <= 0 ? 50 : take, 1, MaxTake);
}
