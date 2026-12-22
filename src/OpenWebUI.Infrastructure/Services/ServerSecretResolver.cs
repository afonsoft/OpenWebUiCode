
namespace OpenWebUI.Infrastructure.Services;

/// <summary>Consumers servidor-side permitidos na primeira fatia do broker server-only.</summary>
public static class ServerSecretConsumers
{
    /// <summary>Pipeline/adapters do messaging gateway.</summary>
    public const string Gateway = "gateway";

    /// <summary>Pipeline de webhooks de automação.</summary>
    public const string AutomationHook = "automation-hook";
}

/// <summary>
/// Broker único para resolver credenciais server-only. A allowlist é estática
/// nesta fatia e toda tentativa é auditada com metadata — nunca com o valor.
/// </summary>
public sealed class ServerSecretResolver(
    UserSecretsService secrets, SecretAccessAuditService audit)
{
    private static readonly HashSet<string> AllowedConsumers = new(StringComparer.OrdinalIgnoreCase)
    {
        ServerSecretConsumers.Gateway,
        ServerSecretConsumers.AutomationHook,
    };

    /// <summary>
    /// Resolve uma referência para um consumer autorizado. Qualquer ausência,
    /// consumer desconhecido, escopo incorreto ou erro de leitura falha fechado
    /// com <c>null</c>; o motivo aparece apenas como metadata na auditoria.
    /// </summary>
    public async Task<string?> ResolveAsync(
        string consumer, string userId, string? secretRef, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(secretRef))
        {
            return null;
        }

        var normalizedConsumer = consumer.Trim();
        var normalizedRef = secretRef.Trim();
        if (!AllowedConsumers.Contains(normalizedConsumer))
        {
            await TryAuditAsync(userId, normalizedConsumer, normalizedRef, "denied", ct);
            return null;
        }

        try
        {
            var userSecrets = await secrets.GetUserSecretsStrictAsync(userId, ct);
            if (!userSecrets.TryGetValue(normalizedRef, out var secret))
            {
                await TryAuditAsync(userId, normalizedConsumer, normalizedRef, "not-found", ct);
                return null;
            }
            if (!UserSecretsService.IsServerOnly(secret))
            {
                await TryAuditAsync(userId, normalizedConsumer, normalizedRef, "wrong-scope", ct);
                return null;
            }

            var audited = await TryAuditAsync(
                userId, normalizedConsumer, normalizedRef, "resolved", ct);
            return audited ? secret.Value : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await TryAuditAsync(userId, normalizedConsumer, normalizedRef, "error", ct);
            return null;
        }
    }

    /// <summary>Auditoria é obrigatória para liberar valor; falha fecha a resolução sem expor detalhe.</summary>
    private async Task<bool> TryAuditAsync(
        string userId, string consumer, string secretRef, string result,
        CancellationToken ct)
    {
        try
        {
            await audit.RecordServerResolveAsync(userId, consumer, secretRef, result, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }
}
