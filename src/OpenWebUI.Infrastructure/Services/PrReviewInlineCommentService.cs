using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.ChatTools;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>Campo estruturado mínimo de um finding elegível a inline review comment.</summary>
public sealed record PrReviewInlineCandidate(
    string Severity,
    string Path,
    int Line,
    string Side,
    string Confidence,
    string Title,
    string Evidence,
    string Impact,
    string Recommendation,
    string Fingerprint,
    string Body);

/// <summary>Comentário inline validado contra o diff e pronto para publicação.</summary>
public sealed record PrReviewInlineComment(
    string Path,
    int Line,
    string Side,
    string Body,
    string Fingerprint);

/// <summary>Resultado auditável da seleção de inline comments.</summary>
public sealed record PrReviewInlineSelection(
    IReadOnlyList<PrReviewInlineComment> Comments,
    int EligibleCount,
    int InvalidCount,
    int InvalidPositionCount,
    int OmittedCount);

/// <summary>
/// Valida findings estruturados contra o unified diff do PR e aplica caps,
/// sanitização e ordenação determinística antes da publicação GitHub.
/// </summary>
public static partial class PrReviewInlineCommentService
{
    /// <summary>Cap default de inline comments por review nesta fatia.</summary>
    public const int MaxPerReview = 10;

    /// <summary>Máximo absoluto de inline comments por arquivo nesta fatia.</summary>
    public const int MaxPerFile = 3;

    /// <summary>Teto absoluto defensivo por review, mesmo em configuração incorreta.</summary>
    public const int HardMaxPerReview = 20;

    /// <summary>Tamanho máximo determinístico do markdown publicado.</summary>
    public const int MaxBodyChars = 2000;

    /// <summary>Remove qualquer URL HTTP(S) porque URLs de modelo/diff são untrusted.</summary>
    [GeneratedRegex(@"\bhttps?://[^\s""'<>]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlRegex();

    /// <summary>Cabeçalho unified-diff com starts/counts obrigatórios para provar hunk completo.</summary>
    [GeneratedRegex(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@", RegexOptions.CultureInvariant)]
    private static partial Regex HunkHeaderRegex();

    /// <summary>
    /// Seleciona findings elegíveis e posicionáveis no diff. Campos ou posições
    /// inválidas são omitidos com contagens auditáveis; nunca há adivinhação de posição.
    /// </summary>
    public static PrReviewInlineSelection Select(
        IEnumerable<PrReviewInlineCandidate>? candidates,
        IReadOnlyList<GitHubPullFile>? files,
        string hookId,
        string? fingerprintScope = null,
        int maxPerReview = MaxPerReview,
        int maxPerFile = MaxPerFile)
    {
        var effectiveMaxPerReview = Math.Clamp(maxPerReview, 0, HardMaxPerReview);
        var effectiveMaxPerFile = Math.Clamp(maxPerFile, 0, MaxPerFile);
        var invalid = 0;
        var invalidPosition = 0;
        var omitted = 0;
        var comments = new List<PrReviewInlineComment>();
        var perFile = new Dictionary<string, int>(StringComparer.Ordinal);
        var selectedFingerprints = new HashSet<string>(StringComparer.Ordinal);
        var fileByPath = (files ?? [])
            .Where(f => !string.IsNullOrWhiteSpace(f.Path))
            .GroupBy(f => f.Path, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var patchCache = new Dictionary<string, HashSet<(int Line, string Side)>>(StringComparer.Ordinal);

        var eligible = new List<PrReviewInlineCandidate>();
        foreach (var candidate in candidates ?? [])
        {
            if (!IsEligible(candidate))
            {
                invalid++;
                continue;
            }
            eligible.Add(candidate);
        }

        foreach (var candidate in eligible
                     .OrderBy(c => SeverityRank(c.Severity))
                     .ThenBy(c => c.Path, StringComparer.Ordinal)
                     .ThenBy(c => c.Line)
                     .ThenBy(c => c.Side, StringComparer.Ordinal)
                     .ThenBy(c => c.Fingerprint, StringComparer.Ordinal))
        {
            if (!fileByPath.TryGetValue(candidate.Path, out var file)
                || string.IsNullOrWhiteSpace(file.Patch)
                || !IsPositionCommentable(file.Patch, candidate.Path, candidate.Line,
                    candidate.Side, patchCache))
            {
                invalidPosition++;
                continue;
            }

            perFile.TryGetValue(candidate.Path, out var fileCount);
            if (comments.Count >= effectiveMaxPerReview || fileCount >= effectiveMaxPerFile)
            {
                omitted++;
                continue;
            }

            var publishedFingerprint = ComposeFingerprint(candidate, fingerprintScope ?? hookId);
            if (!selectedFingerprints.Add(publishedFingerprint))
            {
                omitted++;
                continue;
            }
            comments.Add(new PrReviewInlineComment(
                candidate.Path,
                candidate.Line,
                candidate.Side,
                BuildBody(candidate, hookId, publishedFingerprint),
                publishedFingerprint));
            perFile[candidate.Path] = fileCount + 1;
        }

        return new PrReviewInlineSelection(
            comments, eligible.Count, invalid, invalidPosition, omitted);
    }

    private static bool IsEligible(PrReviewInlineCandidate candidate) =>
        candidate.Line > 0
        && IsValidPath(candidate.Path)
        && candidate.Severity is "high" or "medium"
        && string.Equals(candidate.Confidence, "high", StringComparison.Ordinal)
        && candidate.Side is "RIGHT" or "LEFT"
        && IsValidFingerprint(candidate.Fingerprint)
        && !string.IsNullOrWhiteSpace(candidate.Body);

    private static int SeverityRank(string severity) => severity == "high" ? 0 : 1;

    private static bool IsValidPath(string? path) =>
        !string.IsNullOrWhiteSpace(path)
        && path.Length <= 300
        && !path.StartsWith('/')
        && !path.Contains('\\', StringComparison.Ordinal)
        && !path.Contains("//", StringComparison.Ordinal)
        && !path.Split('/', StringSplitOptions.RemoveEmptyEntries).Contains("..")
        && path.All(c => !char.IsControl(c));

    private static bool IsValidFingerprint(string? fingerprint) =>
        !string.IsNullOrWhiteSpace(fingerprint)
        && fingerprint.Length is >= 8 and <= 128
        && fingerprint.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c)
            || c is '-' or '_' or '.')
        && !SecretScrubber.ContainsSecret(fingerprint);

    private static bool IsPositionCommentable(
        string patch,
        string path,
        int line,
        string side,
        Dictionary<string, HashSet<(int Line, string Side)>> cache)
    {
        if (!cache.TryGetValue(path, out var positions))
        {
            positions = ParseCommentablePositions(patch);
            cache[path] = positions;
        }
        return positions.Contains((line, side));
    }

    private static HashSet<(int Line, string Side)> ParseCommentablePositions(string patch)
    {
        var parser = new HunkPositionParser();
        foreach (var rawLine in patch.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            parser.ProcessLine(rawLine);
        }
        return parser.Positions;
    }

    /// <summary>State machine do parse de posições comentáveis: acompanha os
    /// contadores old/new do hunk corrente e só publica as posições quando o
    /// hunk se completa — hunk truncado/inválido é descartado inteiro.</summary>
    private sealed class HunkPositionParser
    {
        private readonly List<(int Line, string Side)> _hunkPositions = [];
        private int _oldLine;
        private int _newLine;
        private int _oldRemaining;
        private int _newRemaining;
        private bool _inHunk;

        public HashSet<(int Line, string Side)> Positions { get; } = [];

        public void ProcessLine(string rawLine)
        {
            if (rawLine.StartsWith("@@", StringComparison.Ordinal))
            {
                _inHunk = TryParseHunkHeader(
                    rawLine, out _oldLine, out _newLine, out _oldRemaining, out _newRemaining);
                _hunkPositions.Clear();
                return;
            }
            if (!_inHunk || rawLine.StartsWith('\\'))
            {
                return;
            }
            if (rawLine.Length == 0)
            {
                AbortHunk();
                return;
            }
            ConsumeContentLine(rawLine[0]);
        }

        private void AbortHunk()
        {
            _inHunk = false;
            _hunkPositions.Clear();
        }

        private void ConsumeContentLine(char kind)
        {
            var consumesOld = kind is ' ' or '-';
            var consumesNew = kind is ' ' or '+';
            if ((!consumesOld && !consumesNew)
                || (consumesOld && _oldRemaining == 0)
                || (consumesNew && _newRemaining == 0))
            {
                AbortHunk();
                return;
            }

            if (kind == ' ')
            {
                _hunkPositions.Add((_newLine, "RIGHT"));
            }
            else if (kind == '-')
            {
                _hunkPositions.Add((_oldLine, "LEFT"));
            }
            else
            {
                _hunkPositions.Add((_newLine, "RIGHT"));
            }
            if (consumesOld)
            {
                _oldLine++;
                _oldRemaining--;
            }
            if (consumesNew)
            {
                _newLine++;
                _newRemaining--;
            }
            if (_oldRemaining == 0 && _newRemaining == 0)
            {
                Positions.UnionWith(_hunkPositions);
                _hunkPositions.Clear();
                _inHunk = false;
            }
        }
    }

    private static bool TryParseHunkHeader(
        string line, out int oldLine, out int newLine, out int oldCount, out int newCount)
    {
        oldLine = 0;
        newLine = 0;
        oldCount = 0;
        newCount = 0;
        var match = HunkHeaderRegex().Match(line);
        return match.Success
            && int.TryParse(match.Groups[1].Value, out oldLine)
            && int.TryParse(match.Groups[2].Success ? match.Groups[2].Value : "1", out oldCount)
            && int.TryParse(match.Groups[3].Value, out newLine)
            && int.TryParse(match.Groups[4].Success ? match.Groups[4].Value : "1", out newCount);
    }

    private static string ComposeFingerprint(
        PrReviewInlineCandidate candidate, string fingerprintScope)
    {
        static string Normalized(string? value) =>
            string.Join(' ', (value ?? string.Empty)
                .Replace("\r", " ", StringComparison.Ordinal)
                .Replace("\n", " ", StringComparison.Ordinal)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Trim()
                .ToUpperInvariant();
        var input = string.Join('\n',
            Normalized(fingerprintScope),
            Normalized(candidate.Path),
            candidate.Line.ToString(System.Globalization.CultureInfo.InvariantCulture),
            candidate.Side,
            Normalized(candidate.Fingerprint),
            Normalized(candidate.Title),
            Normalized(candidate.Evidence),
            Normalized(candidate.Impact),
            Normalized(candidate.Recommendation),
            Normalized(candidate.Body));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)))
            .ToLowerInvariant()[..12];
        var suffix = "-" + hash;
        var prefix = candidate.Fingerprint.Length <= 128 - suffix.Length
            ? candidate.Fingerprint
            : candidate.Fingerprint[..(128 - suffix.Length)];
        return prefix.TrimEnd('-', '_', '.') + suffix;
    }

    private static string BuildBody(
        PrReviewInlineCandidate candidate, string hookId, string publishedFingerprint)
    {
        var safeHookId = string.Concat(hookId.Where(c => !char.IsControl(c)));
        var marker = $"<!-- openwebui-pr-review-inline hook:{safeHookId} fingerprint:{publishedFingerprint} -->";
        var body = new StringBuilder()
            .Append("**").Append(EscapeInline(candidate.Title)).Append("**\n\n")
            .Append(EscapeInline(candidate.Body)).Append("\n\n")
            .Append("**Impact:** ").Append(EscapeInline(candidate.Impact)).Append("\n")
            .Append("**Recommendation:** ").Append(EscapeInline(candidate.Recommendation))
            .ToString();
        var budget = Math.Max(0, MaxBodyChars - marker.Length - 1);
        if (body.Length > budget)
        {
            body = body[..Math.Max(0, budget - 1)] + "…";
        }
        return body + "\n" + marker;
    }

    private static string EscapeInline(string? value)
    {
        var withoutUrls = UrlRegex().Replace(value ?? string.Empty, "‹URL omitted›");
        var scrubbed = SecretScrubber.Scrub(withoutUrls) ?? string.Empty;
        var output = new StringBuilder(scrubbed.Length);
        foreach (var c in scrubbed)
        {
            if ((char.IsControl(c) && c is not '\n' and not '\t')
                || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format)
            {
                continue;
            }
            if (c is '\\' or '`' or '*' or '_' or '{' or '}' or '[' or ']'
                or '(' or ')' or '<' or '>' or '#' or '+' or '-' or '.' or '!'
                or '|' or '~')
            {
                output.Append('\\');
            }
            output.Append(c);
        }
        return output.ToString().Replace(
            "\\[REDACTED\\_SECRET\\]", SecretScrubber.Redacted,
            StringComparison.Ordinal);
    }
}
