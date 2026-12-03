namespace OpenWebUI.Client.Services;

/// <summary>
/// Normaliza nomes de tools para comparação na UI. Providers recebem
/// builtin como <c>builtin_nome</c> (spec OpenAI), enquanto contratos e
/// ids internos também usam <c>builtin:nome</c> ou <c>builtin/nome</c>.
/// </summary>
public static class ToolNameNormalizer
{
    /// <summary>
    /// Nome canônico sem prefixo de namespace/transporte (ex.:
    /// <c>builtin_shell_exec</c>, <c>builtin:shell_exec</c> e
    /// <c>builtin/shell_exec</c> → <c>shell_exec</c>).
    /// </summary>
    public static string BareName(string toolName)
    {
        var suffix = toolName.Split(':', '/', StringSplitOptions.None)[^1];
        return suffix.StartsWith("builtin_", StringComparison.OrdinalIgnoreCase)
            ? suffix["builtin_".Length..]
            : suffix;
    }
}
