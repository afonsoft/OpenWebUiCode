using Microsoft.EntityFrameworkCore;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Endpoints;

/// <summary>Endpoints de automações (prompts agendados), espelhando o upstream.</summary>
public static class AutomationEndpoints
{
    private const string PromptKey = "prompt";
    private static readonly HashSet<string> Kinds = ["interval", "daily", "weekly", "once", "cron"];
    private static readonly HashSet<string> ApprovalPresets =
        ["allow-readonly", "approve-mutations", "always-allow"];

    /// <summary>Mapeia as rotas de automações.</summary>
    public static RouteGroupBuilder MapAutomationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/automations").RequireAuthorization();

        group.MapGet("/", ListAsync);
        group.MapPost("/", CreateAsync);
        group.MapGet("/runs", ListRunsInRangeAsync);
        group.MapGet("/{id}", GetAsync);
        group.MapPut("/{id}", UpdateAsync);
        group.MapDelete("/{id}", DeleteAsync);
        group.MapGet("/{id}/runs", ListRunsAsync);
        group.MapGet("/{id}/stats", StatsAsync);
        group.MapPost("/{id}/run-now", RunNowAsync);

        return group;
    }

    /// <summary>
    /// Converte o modelo interno no contrato de resposta.
    /// </summary>
    private static AutomationResponse ToResponse(Automation a) => new(
        a.Id, a.Name, a.Prompt, a.ModelId, a.ScheduleKind,
        a.IntervalMinutes, a.TimeOfDay, a.Weekday, a.Enabled,
        a.NextRunAt, a.CreatedAt, a.UpdatedAt,
        a.ActionKind, a.ActionJson, a.PermissionMode, a.ChatId,
        a.MisfirePolicy, a.ConsecutiveFailures,
        a.TimeZoneId, a.CronExpression, a.ApprovalPreset);

    /// <summary>
    /// Valida os dados informados.
    /// </summary>
    internal static string? Validate(AutomationUpsertRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.Name)) return "Nome obrigatório.";
        var kind = r.ActionKind ?? PromptKey;
        if (kind is PromptKey or "run" && string.IsNullOrWhiteSpace(r.Prompt))
            return "Prompt obrigatório.";
        if (kind is PromptKey or "skill" or "run" && string.IsNullOrWhiteSpace(r.ModelId))
            return "Modelo obrigatório.";
        var actionError = AutomationService.ValidateAction(kind, r.ActionJson);
        if (actionError is not null) return actionError;
        if (ValidateScalars(r) is { } scalarError)
        {
            return scalarError;
        }
        if (ValidateCron(r) is { } cronError)
        {
            return cronError;
        }
        return ValidateSchedule(r);
    }

    /// <summary>Validação dos enums escalares: permission mode, misfire
    /// policy, approval preset e fuso IANA — vocabulário fechado ou erro
    /// orientativo.</summary>
    private static string? ValidateScalars(AutomationUpsertRequest r)
    {
        if (r.PermissionMode is not (null or "default" or "auto" or "bypass"))
        {
            return "PermissionMode deve ser default, auto ou bypass.";
        }
        if (r.MisfirePolicy is not (null or "skip" or "run-once"))
        {
            return "MisfirePolicy deve ser skip ou run-once.";
        }
        if (r.ApprovalPreset is not null && !ApprovalPresets.Contains(r.ApprovalPreset))
        {
            return "ApprovalPreset deve ser allow-readonly, approve-mutations ou always-allow.";
        }
        if (r.TimeZoneId is not null && !IsValidTimeZone(r.TimeZoneId))
        {
            return "TimeZoneId deve ser um fuso IANA válido (ex.: America/Sao_Paulo).";
        }
        return null;
    }

    /// <summary>Validação do kind cron: expressão obrigatória e parse
    /// Cronos — formato inválido vira erro orientativo, nunca exceção.</summary>
    private static string? ValidateCron(AutomationUpsertRequest r)
    {
        if (r.ScheduleKind != "cron")
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(r.CronExpression))
        {
            return "CronExpression obrigatória para ScheduleKind cron.";
        }
        try
        {
            Cronos.CronExpression.Parse(r.CronExpression);
        }
        catch (Cronos.CronFormatException)
        {
            return "CronExpression inválida (formato: min hora dia mês semana).";
        }
        return null;
    }

    /// <summary>Fuso IANA existe no SO (SPEC-20261115-scheduler-advanced RF-001).</summary>
    private static bool IsValidTimeZone(string id)
    {
        try
        {
            TimeZoneInfo.FindSystemTimeZoneById(id);
            return true;
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return false;
        }
    }

    /// <summary>Checks do agendamento por kind (interval/once/daily/weekly).</summary>
    /// <summary>
    /// Vínculo de chat só é válido para chat do próprio usuário —
    /// sem isso a automação (e as notas de sistema de loops) poderia
    /// gravar em chat alheio (finding de segurança do review da
    /// SPEC-20261213-loop-context-hygiene).
    /// </summary>
    internal static async Task<string?> ValidateChatOwnershipAsync(
        AutomationUpsertRequest r, User user, AppDbContext db,
        CancellationToken ct)
    {
        if (r.ChatId is null)
        {
            return null;
        }
        var owns = await db.Chats.AnyAsync(
            c => c.Id == r.ChatId && c.UserId == user.Id, ct);
        return owns ? null : "Chat não encontrado.";
    }

    private static string? ValidateSchedule(AutomationUpsertRequest r)
    {
        if (!Kinds.Contains(r.ScheduleKind)) return "ScheduleKind deve ser interval, daily, weekly, once ou cron.";
        if (r.ScheduleKind == "interval" && (r.IntervalMinutes ?? 0) < 1)
            return "Intervalo mínimo é 1 minuto.";
        if (r.ScheduleKind == "once" &&
            r.RunAt is null or <= 0 && (r.InMinutes ?? 0) < 1)
            return "Once exige RunAt (epoch futuro) ou InMinutes >= 1.";
        if (r.ScheduleKind is "daily" or "weekly" &&
            !TimeOnly.TryParseExact(r.TimeOfDay, "HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
            return "TimeOfDay deve estar no formato HH:mm.";
        if (r.ScheduleKind == "weekly" && r.Weekday is null or < 0 or > 6)
            return "Weekday deve ser 0-6.";
        return null;
    }

    /// <summary>
    /// Aplica as alterações necessárias.
    /// </summary>
    private static void Apply(Automation a, AutomationUpsertRequest r)
    {
        a.Name = r.Name.Trim();
        a.Prompt = r.Prompt;
        a.ModelId = r.ModelId;
        a.ActionKind = r.ActionKind ?? PromptKey;
        a.ActionJson = r.ActionJson;
        a.PermissionMode = r.PermissionMode ?? "default";
        a.ChatId = r.ChatId;
        a.MisfirePolicy = r.MisfirePolicy ?? a.MisfirePolicy;
        a.TimeZoneId = r.TimeZoneId ?? a.TimeZoneId;
        a.CronExpression = r.ScheduleKind == "cron" ? r.CronExpression : r.CronExpression ?? a.CronExpression;
        a.ApprovalPreset = r.ApprovalPreset ?? a.ApprovalPreset;
        a.ScheduleKind = r.ScheduleKind;
        a.IntervalMinutes = Math.Max(1, r.IntervalMinutes ?? 60);
        a.TimeOfDay = r.TimeOfDay;
        a.Weekday = r.Weekday;
        a.Enabled = r.Enabled ?? a.Enabled;
        a.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (a.ScheduleKind == "once")
        {
            a.NextRunAt = r.RunAt is > 0
                ? r.RunAt
                : DateTimeOffset.UtcNow.AddMinutes(Math.Max(1, r.InMinutes ?? 1)).ToUnixTimeSeconds();
        }
    }

    /// <summary>
    /// Lista os registros disponíveis de forma assíncrona.
    /// </summary>
    private static async Task<IResult> ListAsync(
        HttpContext http, AppDbContext db, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null) return Results.Unauthorized();

        // Loops de sessão (/loop) são efêmeros e gerenciados no chat —
        // não aparecem na tela de Automações (SPEC-20261213-loop-command RF-006).
        var items = await db.Automations.AsNoTracking()
            .Where(a => a.UserId == user.Id && !a.IsSessionLoop)
            .OrderByDescending(a => a.UpdatedAt)
            .ToListAsync(ct);
        return Results.Ok(items.Select(ToResponse));
    }

    /// <summary>
    /// Obtém os dados solicitados de forma assíncrona.
    /// </summary>
    private static async Task<IResult> GetAsync(
        string id, HttpContext http, AppDbContext db, CancellationToken ct)
    {
        var (user, automation) = await FindOwnedAsync(id, http, db, ct);
        if (user is null) return Results.Unauthorized();
        if (automation is null) return Results.NotFound();
        return Results.Ok(ToResponse(automation));
    }

    /// <summary>
    /// Cria o registro ou recurso solicitado de forma assíncrona.
    /// </summary>
    private static async Task<IResult> CreateAsync(
        AutomationUpsertRequest request,
        HttpContext http, AppDbContext db,
        CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null) return Results.Unauthorized();

        var error = Validate(request);
        if (error is not null) return Results.BadRequest(new { detail = error });
        error = await ValidateChatOwnershipAsync(request, user, db, ct);
        if (error is not null) return Results.BadRequest(new { detail = error });

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var automation = new Automation { UserId = user.Id, CreatedAt = now, Enabled = true };
        Apply(automation, request);
        AutomationService.Reschedule(automation);
        db.Automations.Add(automation);
        await db.SaveChangesAsync(ct);
        return Results.Ok(ToResponse(automation));
    }

    /// <summary>
    /// Atualiza o registro ou recurso informado de forma assíncrona.
    /// </summary>
    private static async Task<IResult> UpdateAsync(
        string id, AutomationUpsertRequest request,
        HttpContext http, AppDbContext db,
        CancellationToken ct)
    {
        var (user, automation) = await FindOwnedAsync(id, http, db, ct);
        if (user is null) return Results.Unauthorized();
        if (automation is null) return Results.NotFound();

        var error = Validate(request);
        if (error is not null) return Results.BadRequest(new { detail = error });
        error = await ValidateChatOwnershipAsync(request, user, db, ct);
        if (error is not null) return Results.BadRequest(new { detail = error });

        Apply(automation, request);
        AutomationService.Reschedule(automation);
        await db.SaveChangesAsync(ct);
        return Results.Ok(ToResponse(automation));
    }

    /// <summary>
    /// Remove o registro informado de forma assíncrona.
    /// </summary>
    private static async Task<IResult> DeleteAsync(
        string id, HttpContext http, AppDbContext db, CancellationToken ct)
    {
        var (user, automation) = await FindOwnedAsync(id, http, db, ct);
        if (user is null) return Results.Unauthorized();
        if (automation is null) return Results.NotFound();

        db.Automations.Remove(automation);
        await db.SaveChangesAsync(ct);
        return Results.Ok(true);
    }

    /// <summary>
    /// Lista os dados de execuções de forma assíncrona.
    /// </summary>
    private static async Task<IResult> ListRunsAsync(
        string id, HttpContext http, AppDbContext db, CancellationToken ct)
    {
        var (user, automation) = await FindOwnedAsync(id, http, db, ct);
        if (user is null) return Results.Unauthorized();
        if (automation is null) return Results.NotFound();

        var runs = await db.AutomationRuns.AsNoTracking()
            .Where(r => r.AutomationId == id)
            .OrderByDescending(r => r.StartedAt)
            .Take(200)
            .ToListAsync(ct);
        return Results.Ok(runs.Select(r => ToRunResponse(r, automation.Name)));
    }

    /// <summary>
    /// Lista os dados de execuções in intervalo de forma assíncrona.
    /// </summary>
    private static async Task<IResult> ListRunsInRangeAsync(
        long from, long to,
        HttpContext http, AppDbContext db, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null) return Results.Unauthorized();

        var runs = await db.AutomationRuns.AsNoTracking()
            .Where(r => r.StartedAt >= from && r.StartedAt <= to &&
                        db.Automations.Any(a => a.Id == r.AutomationId && a.UserId == user.Id))
            .OrderBy(r => r.StartedAt)
            .ToListAsync(ct);
        var names = await db.Automations.AsNoTracking()
            .Where(a => a.UserId == user.Id)
            .ToDictionaryAsync(a => a.Id, a => a.Name, ct);
        return Results.Ok(runs.Select(r =>
            ToRunResponse(r, names.GetValueOrDefault(r.AutomationId, ""))));
    }

    /// <summary>
    /// Estatísticas da automação (SPEC-20261115-automation-observability
    /// RF-001): agregados em 2 queries — totais/falhas consecutivas e as
    /// últimas 20 runs (das quais as 10 mais novas vão ao cliente).
    /// </summary>
    private static async Task<IResult> StatsAsync(
        string id, HttpContext http, AppDbContext db, CancellationToken ct)
    {
        var (user, automation) = await FindOwnedAsync(id, http, db, ct);
        if (user is null) return Results.Unauthorized();
        if (automation is null) return Results.NotFound();

        var recent = await db.AutomationRuns.AsNoTracking()
            .Where(r => r.AutomationId == id)
            .OrderByDescending(r => r.StartedAt)
            .Take(20)
            .ToListAsync(ct);
        var totals = await db.AutomationRuns.AsNoTracking()
            .Where(r => r.AutomationId == id)
            .GroupBy(r => r.AutomationId)
            .Select(g => new
            {
                Total = g.Count(),
                Ok = g.Count(r => r.Status == "ok"),
                Failed = g.Count(r => r.Status == "failed"),
            })
            .SingleOrDefaultAsync(ct);

        var lastError = recent.FirstOrDefault(r => r.Status == "failed")?.Error;
        var rate = recent.Count == 0
            ? 0d
            : Math.Round(100d * recent.Count(r => r.Status == "ok") / recent.Count, 1);

        return Results.Ok(new AutomationStatsResponse(
            Total: totals?.Total ?? 0,
            Ok: totals?.Ok ?? 0,
            Failed: totals?.Failed ?? 0,
            SuccessRate: rate,
            LastRunAt: recent.FirstOrDefault()?.StartedAt,
            LastError: lastError,
            ConsecutiveFailures: automation.ConsecutiveFailures,
            Runs: recent.Take(10)
                .Select(r => ToRunResponse(r, automation.Name)).ToList()));
    }

    /// <summary>
    /// Executa imediatamente a rotina ou automação de forma assíncrona.
    /// </summary>
    private static async Task<IResult> RunNowAsync(
        string id, HttpContext http, AppDbContext db,
        AutomationService service, CancellationToken ct)
    {
        var (user, automation) = await FindOwnedAsync(id, http, db, ct);
        if (user is null) return Results.Unauthorized();
        if (automation is null) return Results.NotFound();

        var run = await service.RunNowAsync(automation, ct);
        AutomationService.Reschedule(automation);
        await db.SaveChangesAsync(ct);
        return Results.Ok(ToRunResponse(run, automation.Name));
    }

    /// <summary>
    /// Converte o objeto atual para execução resposta.
    /// </summary>
    private static AutomationRunResponse ToRunResponse(AutomationRun r, string name) => new(
        r.Id, r.AutomationId, name, r.Status, r.Error, r.ChatId, r.StartedAt, r.FinishedAt,
        r.ActionKind, r.Output, r.Missed, r.RunId);

    /// <summary>
    /// Localiza um registro pertencente ao usuário de forma assíncrona.
    /// </summary>
    private static async Task<(User?, Automation?)> FindOwnedAsync(
        string id, HttpContext http, AppDbContext db, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null) return (null, null);
        var automation = await db.Automations
            .FirstOrDefaultAsync(a => a.Id == id && a.UserId == user.Id, ct);
        return (user, automation);
    }
}
