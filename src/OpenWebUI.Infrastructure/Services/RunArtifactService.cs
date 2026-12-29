using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Núcleo dos artifacts first-class (SPEC-20261128-artifact-review-loop):
/// criação versionada, sanitização defensiva e feedback humano entregue à
/// run ativa via inbox steer/queue existente.
/// </summary>
public sealed class RunArtifactService(AppDbContext db)
{
    /// <summary>Cap do conteúdo persistido inline (128KB).</summary>
    public const int MaxInlineContentChars = 128 * 1024;
    /// <summary>Cap do conteúdo devolvido pelo endpoint de detalhe (64KB).</summary>
    public const int MaxEndpointContentChars = 64 * 1024;
    /// <summary>Cap de comentário individual.</summary>
    public const int MaxCommentChars = 4000;

    private static readonly Regex ScriptTag = new(
        @"<\s*/?\s*(script|iframe|object|embed|form)[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexDefaults.MatchTimeout);
    private static readonly Regex DangerousLink = new(
        @"\((\s*)(javascript|vbscript|data)\s*:",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexDefaults.MatchTimeout);

    /// <summary>
    /// Cria uma nova versão do artifact identificado por <paramref name="artifactKey"/>;
    /// a versão ativa anterior vira <c>superseded</c> sem perder histórico.
    /// </summary>
    public async Task<RunArtifact> UpsertAsync(
        string userId, string chatId, string runId, string artifactKey,
        string type, string title, string? content, string? contentRef,
        string? summary, object? metadata, CancellationToken ct,
        string initialStatus = RunArtifactStatus.InReview)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var previous = await db.RunArtifacts
            .Where(a => a.ChatId == chatId && a.ArtifactKey == artifactKey
                && a.Status != RunArtifactStatus.Superseded)
            .OrderByDescending(a => a.Version)
            .FirstOrDefaultAsync(ct);
        var version = 1;
        if (previous is not null)
        {
            previous.Status = RunArtifactStatus.Superseded;
            previous.UpdatedAt = now;
            version = previous.Version + 1;
        }

        var artifact = new RunArtifact
        {
            UserId = userId,
            ChatId = chatId,
            RunId = runId,
            ArtifactKey = artifactKey,
            Type = type,
            Title = Clip(title, 160),
            Status = initialStatus,
            Version = version,
            ContentRef = contentRef,
            Content = Clip(SanitizeMarkdown(content), MaxInlineContentChars),
            Summary = Clip(SanitizeMarkdown(summary), 1000),
            MetadataJson = metadata is null
                ? "{}" : System.Text.Json.JsonSerializer.Serialize(metadata),
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.RunArtifacts.Add(artifact);
        await db.SaveChangesAsync(ct);
        return artifact;
    }

    /// <summary>
    /// Registra comentário/decisão humana e entrega feedback estruturado à
    /// run viva por <see cref="ChatRunSteer"/> — sem polling manual do modelo.
    /// </summary>
    public async Task<RunArtifact> AddFeedbackAsync(
        RunArtifact artifact, string userId, string? status, string? comment, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (status is not null)
        {
            artifact.Status = status;
            artifact.ReviewedByUserId = userId;
            artifact.ReviewedAt = now;
            artifact.UpdatedAt = now;
        }
        if (!string.IsNullOrWhiteSpace(comment) || status is not null)
        {
            db.RunArtifactComments.Add(new RunArtifactComment
            {
                ArtifactId = artifact.Id,
                UserId = userId,
                Status = status,
                Content = Clip(SanitizeMarkdown(comment) ?? string.Empty, MaxCommentChars),
                CreatedAt = now,
            });
        }

        var runAlive = await db.ChatRuns.AsNoTracking()
            .AnyAsync(r => r.Id == artifact.RunId
                && (r.Status == ChatRunStatus.Queued
                    || r.Status == ChatRunStatus.Running
                    || r.Status == ChatRunStatus.Paused), ct);
        if (runAlive)
        {
            var feedback = $"[artifact_feedback] id={artifact.Id}; type={artifact.Type}; "
                + $"status={status ?? artifact.Status}; title={artifact.Title}"
                + (string.IsNullOrWhiteSpace(comment) ? "" : $"; comment={comment}");
            db.ChatRunSteers.Add(new ChatRunSteer
            {
                RunId = artifact.RunId,
                ChatId = artifact.ChatId,
                Content = Clip(feedback, MaxCommentChars),
                Mode = "steer",
                Status = "pending",
                Timestamp = now,
            });
        }
        await db.SaveChangesAsync(ct);
        return artifact;
    }

    /// <summary>
    /// Sanitização defensiva de markdown/texto persistido: remove tags de
    /// execução/embed e neutraliza links javascript/vbscript/data. O preview
    /// Blazor ainda renderiza como texto, nunca HTML cru.
    /// </summary>
    public static string? SanitizeMarkdown(string? input)
    {
        if (input is null)
        {
            return null;
        }
        var clean = ScriptTag.Replace(input, string.Empty);
        clean = DangerousLink.Replace(clean, "($1blocked:");
        return clean;
    }

    /// <summary>Trunca texto com marcador explícito.</summary>
    public static string Clip(string? value, int max)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= max)
        {
            return value ?? string.Empty;
        }
        return value[..max] + "\n… [truncated]";
    }
}
