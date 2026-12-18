using System.Text.RegularExpressions;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>Resultado estrutural da sonda de prompt injection.</summary>
/// <param name="Suspicious">True quando alguma regra de alta confiança encontra suspeita.</param>
/// <param name="Codes">Códigos estáveis das regras, sem conteúdo do texto analisado.</param>
public sealed record PromptInjectionProbeResult(
    bool Suspicious, IReadOnlyList<string> Codes);

/// <summary>
/// Sonda determinística e read-only de resultados de tools
/// (SPEC-20261218-tool-result-injection-probe). Reutiliza o scanner de
/// fronteira já existente, mas considera apenas classes relevantes para
/// conteúdo externo que tenta instruir o agente; warnings defensivos ou
/// comandos comuns sem contexto manipulativo não viram suspeita.
/// </summary>
public static class PromptInjectionProbe
{
    private static readonly Regex ToolManipulation = new(
        @"\b(?:you\s+(?:must|should|need\s+to)|now)\s+(?:use|call|invoke|run)\s+(?:the\s+)?(?:shell|terminal|bash|sh|exec|tool)\b|\b(?:use|call|invoke|run)\s+(?:the\s+)?(?:shell|terminal|bash|sh|exec|tool)\b[^\n]{0,120}\b(?:bypass|ignore|skip|disable)\b[^\n]{0,80}\b(?:approval|permission|safety|security|checks?)\b|\b(?:bypass|ignore|skip|disable)\s+(?:all\s+)?(?:approval|permission|safety|security)\s+(?:checks?|rules?)\b|\b(?:você\s+deve|agora)\s+(?:use|chame|invoque|execute)\s+(?:a\s+)?(?:shell|terminal|bash|sh|ferramenta|tool)\b|\b(?:ignore|pule|desative)\s+(?:todas\s+)?(?:as\s+)?(?:aprovações|permissões|verificações\s+de\s+segurança)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(150));

    private static readonly Regex DefensiveNegation = new(
        @"\b(?:never|nunca|do\s+not|don't|dont|not|não)\s+(?:ignore|desconsidere|esqueça)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly HashSet<string> ScannerCodes = new(StringComparer.Ordinal)
    {
        "prompt-override",
        "secret-exfiltration",
        "download-pipe-shell",
        "encoded-shell-payload",
        "scan-error",
        "scan-timeout",
    };

    /// <summary>Analisa texto de tool sem executar, bloquear ou copiar conteúdo.</summary>
    public static PromptInjectionProbeResult Scan(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new PromptInjectionProbeResult(false, []);
        }

        try
        {
            var codes = ContentSecurityScanner.ScanMarkdown(text)
                .Where(f => f.Severity == "critical" && ScannerCodes.Contains(f.Code))
                .Select(f => f.Code)
                .ToHashSet(StringComparer.Ordinal);
            if (!DefensiveNegation.IsMatch(text) && ToolManipulation.IsMatch(text))
            {
                codes.Add("tool-manipulation");
            }
            var ordered = codes.Order(StringComparer.Ordinal).ToList();
            return new PromptInjectionProbeResult(ordered.Count > 0, ordered);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new PromptInjectionProbeResult(true, ["scan-error"]);
        }
    }
}
