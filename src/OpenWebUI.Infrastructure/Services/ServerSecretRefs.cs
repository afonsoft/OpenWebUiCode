namespace OpenWebUI.Infrastructure.Services;

/// <summary>Nomes determinísticos de refs server-only gerenciadas pelo servidor.</summary>
public static class ServerSecretRefs
{
    /// <summary>Ref do signing secret de um automation hook (máx. 64 chars).</summary>
    public static string AutomationHook(string hookId) =>
        $"HOOK_SIGN_{hookId.Replace("-", string.Empty, StringComparison.Ordinal).ToUpperInvariant()}";
}
