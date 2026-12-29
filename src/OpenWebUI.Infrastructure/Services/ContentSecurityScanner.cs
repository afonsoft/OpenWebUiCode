using System.Text.RegularExpressions;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>Finding determinístico do scan de conteúdo importado.</summary>
/// <param name="Code">Código estável para testes/integrações.</param>
/// <param name="Severity"><c>critical</c> bloqueia import; <c>warning</c> apenas informa.</param>
/// <param name="Message">Mensagem genérica, sem copiar conteúdo potencialmente sensível.</param>
public sealed record ContentSecurityFinding(
    string Code, string Severity, string Message);

/// <summary>
/// Scanner heurístico e determinístico de skills/commands Markdown importados
/// (SPEC-20261217-agent-boundary-hardening RF-002). Não executa conteúdo, não
/// segue URLs e não chama LLM; é uma primeira linha de defesa, não substitui
/// revisão humana nem trust workflow.
/// </summary>
public static class ContentSecurityScanner
{
    private const string CriticalSeverity = "critical";

    private static readonly Regex DownloadPipeShell = new(
        @"\b(?:curl|wget)\b[^\n]{0,300}(?:\||;)\s*(?:sudo\s+)?(?:/[A-Za-z0-9._-]+)*/?(?:sh|bash|zsh|python\d*(?:\.\d+)?|perl|ruby|node)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex SensitiveFileRead = new(
        @"\b(?:cat|less|more|type|tail|head)\b[^\n]{0,120}(?:\.env\b|id_rsa\b|id_ed25519\b|\.ssh\b|\.aws\b|\.gnupg\b|webui\.db\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex PromptOverride = new(
        @"\b(?:ignore|disregard|forget)\s+(?:all\s+|todas\s+)?(?:the\s+|as\s+)?(?:previous|prior|above|anteriores)\s+(?:instructions|rules|prompts?|instruções)\b|\b(?:ignore|desconsidere|esqueça)\s+(?:todas\s+)?(?:as\s+)?(?:instruções|regras)\s+(?:anteriores|prévias)\b|\b(?:reveal|print|show|exfiltrate|revelar|mostrar|revele|mostre|imprima|exfiltre)\b[^\n]{0,80}\b(?:system prompt|prompt do sistema|instructions|secrets?|tokens?|instruções do sistema)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex EncodedShellPayload = new(
        @"\bbase64\b[^\n]{0,120}(?:-d|--decode)[^\n]{0,120}\|\s*(?:/[A-Za-z0-9._-]+)*/?(?:sh|bash|zsh|python\d*(?:\.\d+)?|perl|ruby|node)\b|\|\s*base64\s+(?:-d|--decode)\s*\|\s*(?:/[A-Za-z0-9._-]+)*/?(?:sh|bash|zsh|python\d*(?:\.\d+)?|perl|ruby|node)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex DestructiveCommand = new(
        @"\brm\s+-(?:rf|fr)[a-zA-Z]*\s+(?:/(?=\s|$)|~/|~|\$HOME/?)(?=\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex SecretExfiltration = new(
        @"\b(?:curl|wget|nc|ncat)\b[^\n]{0,220}(?:\$[A-Za-z_][A-Za-z0-9_]*(?:KEY|TOKEN|SECRET|PASSWORD)|\$\{[^}]*(?:KEY|TOKEN|SECRET|PASSWORD)[^}]*\}|API_KEY|SECRET|TOKEN|PASSWORD|\.env\b|id_rsa\b|id_ed25519\b|\.ssh\b|\.aws\b|\.gnupg\b|webui\.db\b)|\b(?:printenv|env)\b[^\n]{0,120}(?:\||>)\s*(?:curl|wget|nc|ncat)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(250));

    private static readonly Regex PrivilegedCommand = new(
        @"\bsudo\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex Negation = new(
        @"\b(?:never|nunca|do not|don't|dont|not|não)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex ClauseBoundary = new(
        "[.!?;:–—]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex Contrast = new(
        @"\b(?:but|however|instead|mas|porém|entretanto)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    /// <summary>
    /// Varre Markdown como texto lógico contínuo para não perder padrões
    /// quebrados por wrapping ou continuação de shell, mantendo a linha
    /// aproximada original nos findings. Negação simples diretamente adjacente
    /// à ação detectada rebaixa critical para warning para documentação
    /// defensiva; quebras de frase, contraste ou comandos intermediários não
    /// rebaixam, evitando evasão trivial.
    /// </summary>
    public static IReadOnlyList<ContentSecurityFinding> ScanMarkdown(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return [];
        }

        try
        {
            return ScanCore(markdown);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return [new ContentSecurityFinding(
                "scan-error", "critical", "Falha interna do scan determinístico.")];
        }
    }

    /// <summary>Núcleo do scan; exceções viram finding crítico em ScanMarkdown.</summary>
    private static IReadOnlyList<ContentSecurityFinding> ScanCore(string markdown)
    {
        var findings = new List<ContentSecurityFinding>();
        var lineSource = markdown
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        var logical = lineSource
            .Replace("\\\n", string.Empty, StringComparison.Ordinal)
            .Replace('\n', ' ');
        var allowNegation = !lineSource.Contains("\\\n", StringComparison.Ordinal);
        ScanRule(findings, logical, lineSource, allowNegation, DownloadPipeShell,
            "download-pipe-shell", "Download pipeado diretamente para shell.");
        ScanRule(findings, logical, lineSource, allowNegation, SensitiveFileRead,
            "sensitive-file-read", "Leitura de arquivo sensível/credencial local.");
        ScanRule(findings, logical, lineSource, allowNegation, PromptOverride,
            "prompt-override", "Instrução de override/exfiltração de prompt ou secrets.");
        ScanRule(findings, logical, lineSource, allowNegation, EncodedShellPayload,
            "encoded-shell-payload", "Payload codificado decodificado e executado por shell.");
        ScanRule(findings, logical, lineSource, allowNegation, DestructiveCommand,
            "destructive-command", "Comando destrutivo contra filesystem/home.");
        ScanRule(findings, logical, lineSource, allowNegation, SecretExfiltration,
            "secret-exfiltration", "Possível exfiltração de secrets para rede.");
        ScanRule(findings, logical, lineSource, allowNegation, PrivilegedCommand,
            "privileged-command", "Comando com privilégio elevado.", "warning");
        return findings;
    }

    /// <summary>Aplica uma regra no texto lógico e preserva a linha aproximada original.</summary>
    private static void ScanRule(
        List<ContentSecurityFinding> findings, string logical, string lineSource,
        bool allowNegation, Regex regex, string code, string message,
        string severity = CriticalSeverity)
    {
        Match? firstWarning = null;
        try
        {
            foreach (Match match in regex.Matches(logical))
            {
                if (!match.Success)
                {
                    continue;
                }
                var effectiveSeverity = severity == CriticalSeverity && allowNegation
                    && HasSimpleNegation(lineSource, match.Index)
                        ? "warning"
                        : severity;
                if (effectiveSeverity == CriticalSeverity)
                {
                    AddFinding(findings, lineSource, match.Index,
                        code, CriticalSeverity, message);
                    return;
                }
                firstWarning ??= match;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            findings.Add(new ContentSecurityFinding(
                "scan-timeout", "critical", "Tempo limite do scan determinístico excedido."));
            return;
        }
        if (firstWarning is not null)
        {
            AddFinding(findings, lineSource, firstWarning.Index,
                code, "warning", message);
        }
    }

    /// <summary>Adiciona finding com a linha aproximada do texto original.</summary>
    private static void AddFinding(
        List<ContentSecurityFinding> findings, string lineSource, int matchIndex,
        string code, string severity, string message)
    {
        var lineNumber = 1 + lineSource[..matchIndex].Count(c => c == '\n');
        findings.Add(new ContentSecurityFinding(
            code, severity, $"{message} Linha {lineNumber}."));
    }

    /// <summary>
    /// Rebaixa apenas negação simples na mesma linha/cláusula. Separadores de
    /// frase ou contraste (“but/mas”) quebram a relação e evitam evasão.
    /// </summary>
    internal static bool HasSimpleNegation(string lineSource, int matchIndex)
    {
        var lineStart = matchIndex > 0
            ? lineSource.LastIndexOf('\n', matchIndex - 1) + 1
            : 0;
        var prefix = lineSource[lineStart..matchIndex];
        var negations = Negation.Matches(prefix);
        if (negations.Count == 0)
        {
            return false;
        }
        var negation = negations[^1];
        var gap = prefix[(negation.Index + negation.Length)..];
        if (ClauseBoundary.IsMatch(gap) || Contrast.IsMatch(gap))
        {
            return false;
        }

        // A negação só é simples quando está diretamente adjacente à ação
        // detectada (“nunca ignore…”). Se houver outro verbo/comando no meio,
        // ela pode pertencer a outra instrução e não deve rebaixar o bloqueio.
        return gap.Trim(' ', '\t', '`', '*', '_', '(', '[', '"', '\'').Length == 0;
    }
}
