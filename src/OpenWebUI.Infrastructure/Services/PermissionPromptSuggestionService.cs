using Microsoft.EntityFrameworkCore;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Serviço read-only que recorta a janela temporal do usuário, limita o
/// volume analisado e delega a agregação conservadora ao analisador puro
/// (SPEC-20261218-fewer-permission-prompts RF-001/RF-002).
/// </summary>
public sealed class PermissionPromptSuggestionService(AppDbContext db)
{
    /// <summary>Tipo durável de decisão de aprovação manual.</summary>
    public const string ApprovalDecisionType = "approval_decision";

    private const int MaxEvents = 5_000;

    /// <summary>Retorna sugestões somente do usuário autenticado.</summary>
    public async Task<PermissionPromptSuggestionsResponse> GetSuggestionsAsync(
        string userId, int days, int limit, CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-days).ToUnixTimeSeconds();
        var events = await (
            from runEvent in db.ChatRunEvents.AsNoTracking()
            join run in db.ChatRuns.AsNoTracking() on runEvent.RunId equals run.Id
            where run.UserId == userId
                && runEvent.Type == ApprovalDecisionType
                && runEvent.CreatedAt >= cutoff
            orderby runEvent.CreatedAt descending
            select new PermissionPromptDecisionEvent(
                runEvent.PayloadJson, runEvent.CreatedAt))
            .Take(MaxEvents)
            .ToListAsync(ct);
        var rules = await db.UserPermissionRules.AsNoTracking()
            .Where(r => r.UserId == userId)
            .ToListAsync(ct);
        var saved = await db.SavedApprovals.AsNoTracking()
            .Where(s => s.UserId == userId)
            .ToListAsync(ct);

        var suggestions = PermissionPromptSuggestionAnalyzer.Analyze(
            events, rules, saved, limit);
        return new PermissionPromptSuggestionsResponse(
            days,
            events.Count(e => PermissionPromptSuggestionAnalyzer
                .IsApprovedDecisionPayload(e.PayloadJson)),
            suggestions);
    }
}
