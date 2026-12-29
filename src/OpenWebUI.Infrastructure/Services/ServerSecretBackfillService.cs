using Microsoft.EntityFrameworkCore;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>Resultado agregado do backfill server-only, sem valores sensíveis.</summary>
/// <param name="GatewayMarked">Refs de gateway convertidas nesta execução.</param>
/// <param name="HooksMigrated">Hooks cujo plaintext legado foi migrado e removido nesta execução.</param>
/// <param name="AlreadyServerOnly">Refs já migradas encontradas de forma idempotente.</param>
/// <param name="Missing">Refs apontando para chaves inexistentes.</param>
/// <param name="Failed">Refs/hooks preservados por erro de leitura, escrita ou verificação.</param>
public sealed record ServerSecretBackfillResult(
    int GatewayMarked, int HooksMigrated, int AlreadyServerOnly,
    int Missing, int Failed);

/// <summary>
/// Backfill idempotente de credenciais server-only: refs de gateway passam a
/// ter scope <c>server</c> e signing secrets plaintext de hooks são copiados
/// para o vault criptografado, verificados e só então removidos da coluna
/// legada. Nenhum valor é logado ou auditado.
/// </summary>
public sealed class ServerSecretBackfillService(
    AppDbContext db, UserSecretsService secrets, SecretAccessAuditService audit)
{
    private const string ErrorOutcome = "error";

    /// <summary>Executa o backfill; repetir a operação não duplica nem altera valores já migrados.</summary>
    public async Task<ServerSecretBackfillResult> RunAsync(CancellationToken ct)
    {
        var gatewayMarked = 0;
        var hooksMigrated = 0;
        var alreadyServerOnly = 0;
        var missing = 0;
        var failed = 0;

        var channels = await db.GatewayChannels.AsNoTracking()
            .Select(c => new { c.OwnerUserId, c.SecretRef, c.VerificationSecretRef })
            .ToListAsync(ct);
        var gatewayRefs = channels
            .SelectMany(c => new[]
            {
                new { c.OwnerUserId, Ref = (string?)c.SecretRef },
                new { c.OwnerUserId, Ref = c.VerificationSecretRef },
            })
            .Where(x => !string.IsNullOrWhiteSpace(x.Ref))
            .Select(x => new { x.OwnerUserId, Ref = x.Ref! })
            .Distinct()
            .ToList();

        foreach (var item in gatewayRefs)
        {
            var outcome = await MarkGatewayRefAsync(item.OwnerUserId, item.Ref, ct);
            switch (outcome)
            {
                case "marked": gatewayMarked++; break;
                case "already-server-only": alreadyServerOnly++; break;
                case "not-found": missing++; break;
                default: failed++; break;
            }
            await TryAuditAsync(item.OwnerUserId, item.Ref, outcome, ct);
        }

        var legacyHooks = await db.AutomationHooks
            .Where(h => h.Secret != null)
            .ToListAsync(ct);
        foreach (var hook in legacyHooks)
        {
            var outcome = await MigrateHookAsync(hook, ct);
            if (outcome == "migrated")
            {
                hooksMigrated++;
            }
            else
            {
                failed++;
            }
            await TryAuditAsync(
                hook.UserId, hook.SecretRef ?? SecretRefFor(hook), outcome, ct);
        }

        return new ServerSecretBackfillResult(
            gatewayMarked, hooksMigrated, alreadyServerOnly, missing, failed);
    }

    /// <summary>Marca uma ref de gateway preservando valor; nunca cria segredo fake para ref ausente.</summary>
    private async Task<string> MarkGatewayRefAsync(
        string userId, string secretRef, CancellationToken ct)
    {
        try
        {
            var entries = await secrets.GetUserSecretsStrictAsync(userId, ct);
            if (!entries.TryGetValue(secretRef, out var entry))
            {
                return "not-found";
            }
            if (UserSecretsService.IsServerOnly(entry))
            {
                return "already-server-only";
            }
            return await secrets.MarkUserServerOnlyAsync(userId, secretRef, ct)
                ? "marked" : "not-found";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ErrorOutcome;
        }
    }

    /// <summary>Migra um hook plaintext com verificação antes de apagar a coluna legada.</summary>
    private async Task<string> MigrateHookAsync(AutomationHook hook, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(hook.Secret))
        {
            return ErrorOutcome;
        }
        try
        {
            var secretRef = hook.SecretRef ?? SecretRefFor(hook);
            var writeError = await secrets.SetUserServerAsync(
                hook.UserId, secretRef, hook.Secret, ct);
            if (writeError is not null)
            {
                return ErrorOutcome;
            }

            var entries = await secrets.GetUserSecretsStrictAsync(hook.UserId, ct);
            if (!entries.TryGetValue(secretRef, out var migrated)
                || !UserSecretsService.IsServerOnly(migrated)
                || !string.Equals(migrated.Value, hook.Secret, StringComparison.Ordinal))
            {
                return ErrorOutcome;
            }

            hook.SecretRef = secretRef;
            hook.Secret = null;
            await db.SaveChangesAsync(ct);
            return "migrated";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ErrorOutcome;
        }
    }

    /// <summary>Ref determinística por hook — repetição do backfill converge sem reconfiguração manual.</summary>
    private static string SecretRefFor(AutomationHook hook) =>
        ServerSecretRefs.AutomationHook(hook.Id);

    /// <summary>Auditoria best-effort; falha não apaga dados nem expõe valor.</summary>
    private async Task TryAuditAsync(
        string userId, string secretRef, string result, CancellationToken ct)
    {
        try
        {
            await audit.RecordServerBackfillAsync(userId, secretRef, result, ct);
        }
        catch (DbUpdateException)
        {
            // Auditoria operacional é best-effort como o restante do vault.
        }
    }
}
