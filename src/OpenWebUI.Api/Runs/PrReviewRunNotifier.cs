using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Application.Interfaces;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Runs;

/// <summary>
/// Finalização do pipeline automatizado <c>pr-review</c>: valida o output
/// strict, mede cobertura/diff independentemente do modelo, publica um
/// comentário-resumo idempotente e grava RunArtifact versionado. Best-effort:
/// falhas viram metadata auditável e nunca sobem para o dispatcher.
/// </summary>
internal sealed class PrReviewRunNotifier(
    AppDbContext db,
    ConfigService config,
    RunArtifactService artifacts,
    GitHubService github,
    ILogger<PrReviewRunNotifier> logger) : IChatRunNotifier
{
    private const int MaxFindingsInComment = 10;
    private const int MaxCommentChars = 60_000;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly Regex MarkerTimestamp = new(
        @"\bat:(\d+)\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <inheritdoc />
    public async Task RunCompletedAsync(ChatRunFinished run, CancellationToken cancellationToken)
    {
        try
        {
            if (await config.GetAsync<string?>(
                    $"r:{run.RunId}:prreview", null, cancellationToken) is not { } metaJson)
            {
                return;
            }
            if (!TryParseMeta(metaJson, out var meta))
            {
                logger.LogWarning("pr-review notifier: metadata inválida na run {RunId}", run.RunId);
                return;
            }
            var delivery = await db.AutomationHookDeliveries.AsNoTracking()
                .Where(d => d.RunId == run.RunId)
                .OrderByDescending(d => d.ReceivedAt)
                .FirstOrDefaultAsync(cancellationToken);
            if (delivery is null)
            {
                logger.LogWarning("pr-review notifier: delivery ausente na run {RunId}", run.RunId);
                return;
            }
            var hook = await db.AutomationHooks.AsNoTracking()
                .FirstOrDefaultAsync(h => h.Id == delivery.HookId, cancellationToken);
            if (hook is null || meta.Repo.Split('/') is not [var owner, var repo])
            {
                logger.LogWarning("pr-review notifier: hook/repo inválido na run {RunId}", run.RunId);
                return;
            }
            var runCreatedAt = await db.ChatRuns.AsNoTracking()
                .Where(r => r.Id == run.RunId)
                .Select(r => (long?)r.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken)
                ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            var coverageUnavailable = false;
            string? diffSha256 = null;
            var diffTruncated = false;
            var diff = await github.GetPullDiffAsync(
                run.UserId, owner, repo, meta.Number, cancellationToken);
            if (diff is { Github: true, NotFound: false, Diff: { } diffText })
            {
                diffSha256 = Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(diffText))).ToLowerInvariant();
                diffTruncated = diff.Truncated;
            }
            else
            {
                coverageUnavailable = true;
            }

            var parsed = ScrubOutput(run.Status == ChatRunStatus.Completed
                ? PrReviewOutputParser.Parse(run.PartialContent)
                : new PrReviewOutputParseResult(false, null, null));
            var runError = SecretScrubber.Scrub(run.Error);
            var parseStatus = run.Status == ChatRunStatus.Completed
                ? parsed.Success ? "success" : "failed"
                : "not-run";
            var artifactKey = $"pr-review:{hook.Id}:{meta.Number}";
            var body = RenderComment(
                artifactKey, hook.Id, run, meta, runCreatedAt, parsed,
                parseStatus, coverageUnavailable, diffTruncated, runError);
            var publication = await PublishCommentAsync(
                run.UserId, owner, repo, meta.Number, hook.Id,
                runCreatedAt, body, cancellationToken);

            var counts = SeverityCounts(parsed.Output);
            var metadata = new
            {
                schemaVersion = 1,
                hookId = hook.Id,
                deliveryId = delivery.Id,
                repo = meta.Repo,
                number = meta.Number,
                action = meta.Action,
                baseSha = meta.BaseSha,
                headSha = meta.HeadSha,
                diffSha256,
                diffTruncated,
                coverageUnavailable,
                securityReview = meta.DedicatedSecurity,
                securityFindings = parsed.Output?.Findings.Count(f =>
                    f.Lens.StartsWith("security-", StringComparison.OrdinalIgnoreCase)),
                severityCounts = counts,
                parseStatus,
                parseError = parsed.Error,
                runStatus = run.Status,
                runError,
                publicationStatus = publication.Status,
                publicationError = SecretScrubber.Scrub(publication.Error),
            };
            var content = RenderArtifactContent(
                artifactKey, run, meta, parsed, parseStatus,
                coverageUnavailable, diffTruncated, publication.Status, runError);
            await artifacts.UpsertAsync(
                run.UserId, run.ChatId, run.RunId, artifactKey,
                "pr-review", $"PR review #{meta.Number} — {meta.HeadSha[..Math.Min(7, meta.HeadSha.Length)]}",
                content, null, parsed.Output?.Summary ?? parsed.Error ?? runError,
                metadata, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "pr-review notifier falhou para run {RunId}", run.RunId);
        }
    }

    /// <summary>Metadata estruturada gravada no enqueue do webhook.</summary>
    private sealed record PrReviewKvMeta(
        string Action, string Repo, int Number, string HeadSha, string BaseSha,
        string HeadRef, string BaseRef, string[] Labels, bool DedicatedSecurity = false);

    /// <summary>Resultado interno da publicação.</summary>
    private sealed record PublicationResult(string Status, string? Error);

    /// <summary>Parse defensivo da metadata kv; qualquer inconsistência descarta a notificação.</summary>
    private static bool TryParseMeta(string json, out PrReviewKvMeta meta)
    {
        meta = null!;
        try
        {
            var parsed = JsonSerializer.Deserialize<PrReviewKvMeta>(json, JsonOptions);
            if (parsed is null || parsed.Number <= 0
                || string.IsNullOrWhiteSpace(parsed.Repo)
                || string.IsNullOrWhiteSpace(parsed.HeadSha)
                || string.IsNullOrWhiteSpace(parsed.BaseSha))
            {
                return false;
            }
            meta = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }


    /// <summary>Mascara padrões conhecidos de segredo em todo texto do output antes de persistir/publicar.</summary>
    private static PrReviewOutputParseResult ScrubOutput(PrReviewOutputParseResult result)
    {
        if (result.Output is not { } output)
        {
            return result with
            {
                Error = SecretScrubber.Scrub(result.Error),
            };
        }
        var findings = output.Findings.Select(f => f with
        {
            Path = SecretScrubber.Scrub(f.Path) ?? string.Empty,
            Lens = SecretScrubber.Scrub(f.Lens) ?? string.Empty,
            Title = SecretScrubber.Scrub(f.Title) ?? string.Empty,
            Evidence = SecretScrubber.Scrub(f.Evidence) ?? string.Empty,
            Impact = SecretScrubber.Scrub(f.Impact) ?? string.Empty,
            Recommendation = SecretScrubber.Scrub(f.Recommendation) ?? string.Empty,
        }).ToArray();
        return result with
        {
            Output = new PrReviewOutput(
                SecretScrubber.Scrub(output.Summary) ?? string.Empty,
                findings,
                SecretScrubber.Scrub(output.Coverage) ?? string.Empty,
                SecretScrubber.Scrub(output.ResidualRisk) ?? string.Empty),
            Error = SecretScrubber.Scrub(result.Error),
        };
    }

    /// <summary>Upsert do comentário-resumo por marcador estável com proteção contra corrida de pushes.</summary>
    private async Task<PublicationResult> PublishCommentAsync(
        string userId, string owner, string repo, int number, string hookId,
        long runCreatedAt, string body, CancellationToken ct)
    {
        var comments = await github.ListPullCommentsAsync(userId, owner, repo, number, ct);
        if (!comments.Github)
        {
            return new PublicationResult("failed",
                comments.NeedsToken ? "github token ausente/expirado" : "github list comments falhou");
        }
        var marker = $"openwebui-pr-review hook:{hookId}";
        var expectedAuthor = await github.GetEffectiveLoginAsync(userId, ct);
        if (string.IsNullOrWhiteSpace(expectedAuthor))
        {
            return new PublicationResult("failed", "github login indisponível");
        }
        var existing = comments.Comments.FirstOrDefault(c =>
            c.Body?.Contains(marker, StringComparison.Ordinal) == true
            && string.Equals(c.Author, expectedAuthor, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            var created = await github.CommentPullAsync(userId, owner, repo, number, body, ct);
            return created?.Created == true
                ? new PublicationResult("created", null)
                : new PublicationResult("failed",
                    created?.NeedsToken == true ? "github token ausente/expirado" : "github create comment falhou");
        }

        var existingAt = ExistingTimestamp(existing.Body);
        if (existingAt > runCreatedAt)
        {
            return new PublicationResult("skipped-stale", null);
        }
        var updated = await github.UpdatePullCommentAsync(
            userId, owner, repo, existing.Id, body, ct);
        return updated.Success
            ? new PublicationResult("updated", null)
            : new PublicationResult("failed",
                updated.NeedsToken ? "github token ausente/expirado" : "github update comment falhou");
    }

    /// <summary>Timestamp embutido no marcador; zero trata comentários antigos sem timestamp como atualizáveis.</summary>
    private static long ExistingTimestamp(string? body)
    {
        if (body is null)
        {
            return 0;
        }
        var match = MarkerTimestamp.Match(body);
        return match.Success && long.TryParse(match.Groups[1].Value, out var at) ? at : 0;
    }

    /// <summary>Render controlado do comentário: texto do modelo é escapado e nunca vira markdown/link executável.</summary>
    private static string RenderComment(
        string artifactKey, string hookId, ChatRunFinished run, PrReviewKvMeta meta,
        long runCreatedAt, PrReviewOutputParseResult parsed, string parseStatus,
        bool coverageUnavailable, bool diffTruncated, string? runError)
    {
        var output = parsed.Output;
        var status = run.Status != ChatRunStatus.Completed
            ? $"run {run.Status}"
            : parseStatus == "success" ? "completed" : "parse failed";
        var coverage = coverageUnavailable
            ? "coverage unavailable: the server could not fetch the diff; review completeness is unknown"
            : diffTruncated
                ? "diff truncated by API/server cap; review is partial"
                : output?.Coverage ?? "coverage reported by reviewer";
        var residual = output?.ResidualRisk ?? parsed.Error ?? runError ?? "review did not produce structured output";
        var sb = new StringBuilder();
        sb.Append("<!-- openwebui-pr-review hook:").Append(hookId)
            .Append(" run:").Append(run.RunId)
            .Append(" at:").Append(runCreatedAt)
            .Append(" sha:").Append(meta.HeadSha).AppendLine(" -->");
        sb.AppendLine("## Automated PR review");
        sb.AppendLine();
        sb.Append("**Status:** ").AppendLine(EscapeInline(status));
        sb.Append("**Artifact:** `").Append(artifactKey).AppendLine("`");
        sb.Append("**Dedicated security:** ")
            .AppendLine(meta.DedicatedSecurity ? "enabled" : "disabled");
        sb.Append("**Coverage:** ").AppendLine(EscapeInline(coverage));
        sb.Append("**Residual risk:** ").AppendLine(EscapeInline(residual));
        sb.AppendLine();
        if (output is not null)
        {
            sb.AppendLine(EscapeBlock(output.Summary));
            sb.AppendLine();
            sb.Append("### Findings (").Append(output.Findings.Count).AppendLine(")");
            if (output.Findings.Count == 0)
            {
                sb.AppendLine("No verified findings.");
            }
            foreach (var finding in output.Findings.Take(MaxFindingsInComment))
            {
                sb.Append("- **").Append(finding.Severity.ToUpperInvariant()).Append("** `")
                    .Append(EscapeInline(finding.Path)).Append(':').Append(finding.Line)
                    .Append("` — ").AppendLine(EscapeInline(finding.Title));
                sb.Append("  - Evidence: ").AppendLine(EscapeInline(finding.Evidence));
                sb.Append("  - Impact: ").AppendLine(EscapeInline(finding.Impact));
                sb.Append("  - Recommendation: ").AppendLine(EscapeInline(finding.Recommendation));
                sb.Append("  - Status: ").AppendLine(finding.Regression ? "regression" : "pre-existing");
            }
            if (output.Findings.Count > MaxFindingsInComment)
            {
                sb.AppendLine().Append("… ")
                    .Append(output.Findings.Count - MaxFindingsInComment)
                    .AppendLine(" additional finding(s) are available in the artifact.");
            }
        }
        else
        {
            sb.AppendLine("The review did not produce valid structured JSON; no findings are reported.");
        }
        var rendered = sb.ToString();
        if (rendered.Length <= MaxCommentChars)
        {
            return rendered;
        }
        const string suffix = "\n… [truncated]\n";
        return rendered[..(MaxCommentChars - suffix.Length)] + suffix;
    }

    /// <summary>Conteúdo auditável do artifact, também sem incorporar instruções/texto cru do diff.</summary>
    private static string RenderArtifactContent(
        string artifactKey, ChatRunFinished run, PrReviewKvMeta meta,
        PrReviewOutputParseResult parsed, string parseStatus,
        bool coverageUnavailable, bool diffTruncated, string publicationStatus,
        string? runError)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Automated PR review artifact");
        sb.AppendLine();
        sb.AppendLine($"- Artifact: `{artifactKey}`");
        sb.AppendLine($"- Run: `{run.RunId}` (`{run.Status}`)");
        sb.AppendLine($"- PR: `{meta.Repo}#{meta.Number}` action `{meta.Action}`");
        sb.AppendLine($"- Base/head: `{meta.BaseSha}` → `{meta.HeadSha}`");
        sb.AppendLine($"- Parse: `{parseStatus}`");
        sb.AppendLine($"- Publication: `{publicationStatus}`");
        sb.AppendLine($"- Dedicated security: {(meta.DedicatedSecurity ? "enabled" : "disabled")}");
        sb.AppendLine($"- Diff coverage: `{(coverageUnavailable ? "unavailable" : diffTruncated ? "truncated" : "available")}`");
        sb.AppendLine();
        if (parsed.Output is { } output)
        {
            sb.AppendLine("## Summary");
            sb.AppendLine(EscapeBlock(output.Summary));
            sb.AppendLine();
            sb.AppendLine("## Findings");
            foreach (var finding in output.Findings)
            {
                sb.AppendLine($"### {finding.Severity.ToUpperInvariant()} — {EscapeInline(finding.Title)}");
                sb.AppendLine($"- Location: `{EscapeInline(finding.Path)}:{finding.Line}`");
                sb.AppendLine($"- Lens: {EscapeInline(finding.Lens)}");
                sb.AppendLine($"- Regression: {(finding.Regression ? "true" : "false")}");
                sb.AppendLine($"- Evidence: {EscapeInline(finding.Evidence)}");
                sb.AppendLine($"- Impact: {EscapeInline(finding.Impact)}");
                sb.AppendLine($"- Recommendation: {EscapeInline(finding.Recommendation)}");
            }
            if (output.Findings.Count == 0)
            {
                sb.AppendLine("No verified findings.");
            }
            sb.AppendLine();
            sb.AppendLine("## Coverage and residual risk");
            sb.AppendLine(EscapeBlock(output.Coverage));
            sb.AppendLine(EscapeBlock(output.ResidualRisk));
        }
        else
        {
            sb.AppendLine("## Failure");
            sb.AppendLine(EscapeBlock(parsed.Error ?? runError ?? "run failed"));
        }
        return sb.ToString();
    }

    /// <summary>Contagens fixas por severidade para metadata estruturada.</summary>
    private static object SeverityCounts(PrReviewOutput? output) => new
    {
        blocker = output?.Findings.Count(f => f.Severity == "blocker") ?? 0,
        high = output?.Findings.Count(f => f.Severity == "high") ?? 0,
        medium = output?.Findings.Count(f => f.Severity == "medium") ?? 0,
        low = output?.Findings.Count(f => f.Severity == "low") ?? 0,
    };

    /// <summary>Escapa markdown e achata controles/newlines de um campo inline.</summary>
    private static string EscapeInline(string? value)
    {
        var oneLine = Regex.Replace(value ?? string.Empty, @"\s+", " ").Trim();
        if (oneLine.Length > 1000)
        {
            oneLine = oneLine[..1000] + "…";
        }
        var sb = new StringBuilder(oneLine.Length * 2);
        foreach (var c in oneLine)
        {
            if (char.IsControl(c)
                || char.GetUnicodeCategory(c) is UnicodeCategory.Format)
            {
                continue;
            }
            if (c is '\\' or '`' or '*' or '_' or '{' or '}' or '[' or ']'
                or '(' or ')' or '#' or '+' or '!' or '<' or '>' or '|')
            {
                sb.Append('\\');
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Escapa markdown linha a linha preservando quebras controladas.</summary>
    private static string EscapeBlock(string? value) =>
        string.Join('\n', (value ?? string.Empty)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n')
            .Select(EscapeInline));
}
