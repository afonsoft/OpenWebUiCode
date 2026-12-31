using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenWebUI.Api.Runs;

/// <summary>Finding machine-readable validado do pipeline pr-review.</summary>
internal sealed record PrReviewFinding(
    string Severity, string Path, int Line, string Lens, string Title,
    string Evidence, string Impact, string Recommendation, bool Regression,
    string? Side = null, string? Confidence = null, string? Fingerprint = null,
    string? Body = null);

/// <summary>Saída machine-readable validada do pipeline pr-review.</summary>
internal sealed record PrReviewOutput(
    string Summary, IReadOnlyList<PrReviewFinding> Findings,
    string Coverage, string ResidualRisk);

/// <summary>Resultado auditável do parse strict do output do modelo.</summary>
internal sealed record PrReviewOutputParseResult(
    bool Success, PrReviewOutput? Output, string? Error);

/// <summary>
/// Parser strict do contrato REV-1: um único objeto JSON (ou uma única
/// fence <c>json</c>, sem texto extra) com caps defensivos por campo.
/// </summary>
internal static class PrReviewOutputParser
{
    private const int MaxOutputChars = 128 * 1024;
    private const int MaxSummaryChars = 4000;
    private const int MaxTextFieldChars = 2000;
    private const int MaxPathChars = 300;
    private const int MaxFindings = 50;

    private static readonly Regex SingleJsonFence = new(
        "^\\s*```(?:json)?\\s*\\r?\\n(?<json>.*?)\\r?\\n```\\s*$",
        RegexOptions.Singleline | RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexDefaults.MatchTimeout);

    /// <summary>Interpreta o conteúdo terminal ou devolve erro estruturado.</summary>
    public static PrReviewOutputParseResult Parse(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return Fail("output vazio");
        }
        if (content.Length > MaxOutputChars)
        {
            return Fail($"output excede {MaxOutputChars} chars");
        }

        var json = content.Trim();
        if (json.StartsWith("```", StringComparison.Ordinal))
        {
            var fence = SingleJsonFence.Match(json);
            if (!fence.Success)
            {
                return Fail("conteúdo fora do JSON/fence inválido");
            }
            json = fence.Groups["json"].Value.Trim();
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Fail("output não é um objeto JSON");
            }
            var root = doc.RootElement;
            if (!RequiredString(root, "summary", MaxSummaryChars, out var summary)
                || !RequiredString(root, "coverage", MaxTextFieldChars, out var coverage)
                || !RequiredString(root, "residualRisk", MaxTextFieldChars, out var residualRisk))
            {
                return Fail("summary/coverage/residualRisk ausentes ou acima do cap");
            }
            if (!root.TryGetProperty("findings", out var findingsEl)
                || findingsEl.ValueKind != JsonValueKind.Array
                || findingsEl.GetArrayLength() > MaxFindings)
            {
                return Fail("findings ausente ou acima do cap");
            }

            List<PrReviewFinding> findings = [];
            foreach (var item in findingsEl.EnumerateArray())
            {
                if (!TryParseFinding(item, out var finding))
                {
                    return Fail("finding fora do schema");
                }
                findings.Add(finding);
            }

            return new PrReviewOutputParseResult(
                true, new PrReviewOutput(summary, findings, coverage, residualRisk), null);
        }
        catch (JsonException)
        {
            return Fail("JSON malformado");
        }

        static PrReviewOutputParseResult Fail(string error) =>
            new(false, null, error);
    }


    /// <summary>Valida e constrói um finding do array: todos os campos
    /// obrigatórios com caps, severity no vocabulário, line inteiro
    /// não-negativo e regression booleano; campos inline opcionais vão
    /// com cap defensivo.</summary>
    private static bool TryParseFinding(JsonElement item, out PrReviewFinding finding)
    {
        finding = null!;
        if (item.ValueKind != JsonValueKind.Object
            || !RequiredString(item, "severity", 20, out var severity)
            || severity.ToLowerInvariant() is not ("blocker" or "high" or "medium" or "low")
            || !RequiredString(item, "path", MaxPathChars, out var path)
            || !item.TryGetProperty("line", out var lineEl)
            || lineEl.ValueKind != JsonValueKind.Number
            || !lineEl.TryGetInt32(out var line) || line < 0
            || !RequiredString(item, "lens", 80, out var lens)
            || !RequiredString(item, "title", 240, out var title)
            || !RequiredString(item, "evidence", MaxTextFieldChars, out var evidence)
            || !RequiredString(item, "impact", MaxTextFieldChars, out var impact)
            || !RequiredString(item, "recommendation", MaxTextFieldChars, out var recommendation)
            || !item.TryGetProperty("regression", out var regressionEl)
            || regressionEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return false;
        }
        finding = new PrReviewFinding(
            severity.ToLowerInvariant(), path, line, lens, title,
            evidence, impact, recommendation, regressionEl.GetBoolean(),
            OptionalString(item, "side", 10),
            OptionalString(item, "confidence", 20),
            OptionalString(item, "fingerprint", 128),
            OptionalString(item, "body", MaxTextFieldChars));
        return true;
    }

    /// <summary>Extrai campo inline opcional; tipo/cap inválido vira null para contagem posterior.</summary>
    private static string? OptionalString(JsonElement obj, string property, int maxChars)
    {
        if (!obj.TryGetProperty(property, out var element)
            || element.ValueKind != JsonValueKind.String)
        {
            return null;
        }
        var value = element.GetString();
        return value is { Length: > 0 } && value.Length <= maxChars ? value : null;
    }

    /// <summary>Extrai string obrigatória com cap defensivo.</summary>
    private static bool RequiredString(
        JsonElement obj, string property, int maxChars, out string value)
    {
        value = string.Empty;
        if (!obj.TryGetProperty(property, out var element)
            || element.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        value = element.GetString() ?? string.Empty;
        return value.Length is > 0 and <= 4000 && value.Length <= maxChars;
    }
}
