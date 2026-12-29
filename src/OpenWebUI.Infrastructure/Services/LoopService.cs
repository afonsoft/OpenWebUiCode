using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Comando <c>/loop</c> de sessão de chat (SPEC-20261213-loop-command):
/// repete um prompt no contexto do chat em intervalo fixo — inspirado no
/// <c>/loop</c> do Claude Code. Um loop é uma <see cref="Automation"/>
/// efêmera (<see cref="Automation.IsSessionLoop"/>) com
/// <c>ActionKind=run</c> (cada disparo enfileira uma ChatRun real no
/// mesmo chat, herdando modelo/tools/permissões), escondida da tela de
/// Automações e com expiração por inatividade.
/// </summary>
public sealed class LoopService(AppDbContext db, ConfigService? config = null)
{
    private const string ErrorKind = "error";

    /// <summary>Intervalo default do prompt de manutenção (<c>/loop</c> puro).</summary>
    public const int MaintenanceIntervalMinutes = 10;

    /// <summary>Delay inicial de um loop dinâmico até a primeira decisão de pacing.</summary>
    public const int DefaultDynamicIntervalMinutes = 10;

    /// <summary>Marca de pacing dinâmico gravada no ActionJson da automação.</summary>
    public const string DynamicPacingJson = "{\"pacing\":\"dynamic\"}";

    /// <summary>Prompt embutido de manutenção usado por <c>/loop</c> sem args.</summary>
    public const string MaintenancePrompt =
        "[loop de manutenção] Resuma brevemente as pendências deste chat: "
        + "jobs ativos, artifacts produzidos, ações em aberto e o próximo "
        + "passo recomendado. Se não houver nada pendente, diga em uma frase.";

    /// <summary>Expiração absoluta de um loop (7 dias), RF-007.</summary>
    public static readonly TimeSpan AbsoluteExpiry = TimeSpan.FromDays(7);

    /// <summary>Expiração por inatividade do usuário no chat (24h), RF-007.</summary>
    public static readonly TimeSpan IdleExpiry = TimeSpan.FromHours(24);

    private static readonly Regex LeadingInterval = new(
        @"^(\d+)(s|m|h|d)\s+", RegexOptions.Compiled | RegexOptions.IgnoreCase,
        TimeSpan.FromSeconds(1));

    private static readonly Regex TrailingEvery = new(
        @"\s*every\s+(\d+)\s*(second|minute|hour|day)s?\.?\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    /// <summary>Intervalo mínimo de um loop: 1 minuto (granularidade cron).</summary>
    public const int MinIntervalMinutes = 1;

    /// <summary>
    /// Converte um token de intervalo bare (<c>30s</c>, <c>5m</c>,
    /// <c>2h</c>, <c>1d</c>) em minutos — segundos arredondam para cima
    /// (granularidade de 1 minuto); retorna null quando inválido/zero.
    /// </summary>
    public static int? ParseIntervalToken(string token)
    {
        if (token.Length < 2)
        {
            return null;
        }
        var unit = char.ToLowerInvariant(token[^1]);
        if (!int.TryParse(token[..^1], out var n) || n <= 0)
        {
            return null;
        }
        var minutes = unit switch
        {
            's' => (int)Math.Ceiling(n / 60.0),
            'm' => n,
            'h' => n * 60,
            'd' => n * 1440,
            _ => -1,
        };
        return minutes >= MinIntervalMinutes ? minutes : null;
    }

    /// <summary>
    /// Extrai o intervalo de um texto de loop: token bare no início
    /// (<c>5m check the deploy</c>) ou cláusula no fim
    /// (<c>check the deploy every 2 hours</c>). Devolve os minutos e o
    /// prompt restante; null quando nenhum formato casa.
    /// </summary>
    public static (int Minutes, string Prompt)? ParseIntervalAndPrompt(string text)
    {
        var trimmed = text.Trim();
        var lead = LeadingInterval.Match(trimmed);
        if (lead.Success)
        {
            var minutes = ParseIntervalToken(lead.Groups[1].Value + lead.Groups[2].Value);
            var rest = trimmed[lead.Length..].Trim();
            if (minutes is { } m && rest.Length > 0)
            {
                return (m, rest);
            }
        }

        var trail = TrailingEvery.Match(trimmed);
        if (trail.Success
            && int.TryParse(trail.Groups[1].Value, out var n) && n > 0)
        {
            var unitMinutes = trail.Groups[2].Value.ToLowerInvariant() switch
            {
                "second" => (int)Math.Ceiling(n / 60.0),
                "minute" => n,
                "hour" => n * 60,
                "day" => n * 1440,
                _ => 0,
            };
            var rest = trimmed[..trail.Index].Trim();
            if (unitMinutes >= MinIntervalMinutes && rest.Length > 0)
            {
                return (unitMinutes, rest);
            }
        }
        return null;
    }

    /// <summary>Resultado do handler de <c>/loop</c>.</summary>
    /// <param name="Kind">created | listed | cancelled | maintenance | error.</param>
    /// <param name="Detail">Texto humano do resultado (persistido no chat).</param>
    public sealed record LoopOutcome(
        string Kind, string Detail, string? LoopId = null,
        int? IntervalMinutes = null,
        IReadOnlyList<LoopInfo>? Loops = null);

    /// <summary>Resumo de um loop ativo para <c>/loop list</c>.</summary>
    /// <param name="NoChangeStreak">Iterações consecutivas sem novidade (RF-006).</param>
    /// <param name="EstimatedTokens">Tokens acumulados estimados das respostas (chars/4, RF-006).</param>
    public sealed record LoopInfo(
        string Id, string ShortId, int IntervalMinutes, string Prompt,
        long? NextRunAt, int Iterations, bool Enabled,
        int NoChangeStreak = 0, long EstimatedTokens = 0);

    /// <summary>
    /// Processa o texto após <c>/loop</c> no chat: cria, lista ou cancela
    /// loops de sessão. Persiste a confirmação como mensagem de sistema.
    /// </summary>
    public async Task<LoopOutcome> HandleAsync(
        User user, Chat chat, string text, string modelId, CancellationToken ct)
    {
        var args = text.Trim();
        LoopOutcome outcome;
        if (args.Length == 0)
        {
            outcome = await CreateAsync(user, chat, MaintenancePrompt,
                MaintenanceIntervalMinutes, modelId, ct);
            outcome = outcome with { Kind = "maintenance" };
        }
        else if (args.Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            outcome = await ListAsync(user, chat, ct);
        }
        else if (args.StartsWith("resume", StringComparison.OrdinalIgnoreCase))
        {
            outcome = await ResumeAsync(user, chat, args, ct);
        }
        else if (args.StartsWith("cancel", StringComparison.OrdinalIgnoreCase))
        {
            outcome = await CancelAsync(user, chat, args, ct);
        }
        else if (ParseIntervalAndPrompt(args) is { } parsed)
        {
            outcome = await CreateAsync(
                user, chat, parsed.Prompt, parsed.Minutes, modelId, ct);
        }
        else
        {
            // SPEC-20261213-loop-dynamic-pacing RF-001: sem intervalo o
            // próprio agente escolhe o delay a cada iteração (loop_pace).
            outcome = await CreateAsync(
                user, chat, args, DefaultDynamicIntervalMinutes, modelId, ct,
                dynamic: true);
        }

        if (outcome.Kind is not "listed")
        {
            await PersistSystemMessageAsync(chat, outcome.Detail, ct);
        }
        return outcome;
    }

    /// <summary>Cria o loop de sessão como automação efêmera bound ao chat.</summary>
    private async Task<LoopOutcome> CreateAsync(
        User user, Chat chat, string prompt, int intervalMinutes,
        string modelId, CancellationToken ct, bool dynamic = false)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var automation = new Automation
        {
            UserId = user.Id,
            ChatId = chat.Id,
            Prompt = prompt,
            ModelId = modelId,
            ScheduleKind = "interval",
            IntervalMinutes = Math.Max(MinIntervalMinutes, intervalMinutes),
            ActionKind = "run",
            ActionJson = dynamic ? DynamicPacingJson : null,
            ApprovalPreset = "allow-readonly",
            MisfirePolicy = "skip",
            IsSessionLoop = true,
            Enabled = true,
            CreatedAt = now,
            UpdatedAt = now,
        };
        AutomationService.Reschedule(automation);
        db.Automations.Add(automation);
        await db.SaveChangesAsync(ct);
        // Nome amigável com o id curto de 8 chars (como o job id do /loop
        // do Claude Code) — gravado depois do insert para derivar do Id.
        var shortId = automation.Id[..8];
        automation.Name = $"loop {shortId}";
        await db.SaveChangesAsync(ct);

        var next = automation.NextRunAt is { } nxt
            ? DateTimeOffset.FromUnixTimeSeconds(nxt).UtcDateTime.ToString("HH:mm")
            : "?";
        var cadence = dynamic
            ? "pacing dinâmico (o agente escolhe o delay a cada iteração, 1-60 min)"
            : $"a cada {FormatInterval(automation.IntervalMinutes)}";
        return new LoopOutcome(dynamic ? "created-dynamic" : "created",
            $"Loop {shortId} criado: {cadence} "
            + $"— \"{Cap(prompt)}\". Próxima execução ~{next} UTC. "
            + "Use \"/loop list\" para ver os ativos e "
            + $"\"/loop cancel {shortId}\" para cancelar.",
            LoopId: automation.Id, IntervalMinutes: automation.IntervalMinutes);
    }

    /// <summary>Lista os loops ativos (habilitados) do chat.</summary>
    private async Task<LoopOutcome> ListAsync(User user, Chat chat, CancellationToken ct)
    {
        var loops = await db.Automations.AsNoTracking()
            .Where(a => a.UserId == user.Id && a.ChatId == chat.Id && a.IsSessionLoop)
            .OrderByDescending(a => a.CreatedAt)
            .ToListAsync(ct);
        var iterations = await db.AutomationRuns
            .Where(r => loops.Select(l => l.Id).Contains(r.AutomationId))
            .GroupBy(r => r.AutomationId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var infos = new List<LoopInfo>();
        foreach (var a in loops)
        {
            // RF-006: contadores de higiene — streak de no-change (config)
            // e tokens estimados das respostas do assistente no chat
            // desde a criação do loop (chars/4, aproximação documentada).
            var streak = config is null
                ? 0
                : await config.GetAsync($"loop:{a.Id}:streak", 0, ct);
            var assistantChars = await db.ChatMessages
                .Where(m => m.ChatId == chat.Id && m.Role == "assistant"
                    && m.Timestamp >= a.CreatedAt)
                .Select(m => m.Content.Length)
                .SumAsync(ct);
            infos.Add(new LoopInfo(
                a.Id, a.Id[..8], a.IntervalMinutes, Cap(a.Prompt),
                a.NextRunAt, iterations.GetValueOrDefault(a.Id), a.Enabled,
                streak, assistantChars / 4L));
        }
        var detail = infos.Count == 0
            ? "Nenhum loop ativo neste chat."
            : "Loops neste chat:\n" + string.Join("\n", infos.Select(l =>
                $"- {l.ShortId}: a cada {FormatInterval(l.IntervalMinutes)} "
                + $"— \"{l.Prompt}\" · {l.Iterations} iterações"
                + (l.NoChangeStreak > 0 ? $" · {l.NoChangeStreak} sem novidade" : "")
                + $" · ~{l.EstimatedTokens} tokens"
                + (l.Enabled ? "" : " (desabilitado/expirado)")));
        return new LoopOutcome("listed", detail, Loops: infos);
    }

    /// <summary>Cancela um loop pelo id curto (8 chars) ou completo.</summary>
    private async Task<LoopOutcome> CancelAsync(
        User user, Chat chat, string args, CancellationToken ct)
    {
        var idArg = args.Length > "cancel".Length
            ? args["cancel".Length..].Trim() : string.Empty;
        if (idArg.Length == 0)
        {
            return new LoopOutcome(ErrorKind,
                "Informe o id do loop: \"/loop cancel <id>\" — veja os ids em \"/loop list\".");
        }

        var loop = await db.Automations
            .Where(a => a.UserId == user.Id && a.ChatId == chat.Id && a.IsSessionLoop)
            .FirstOrDefaultAsync(a => a.Id == idArg || a.Id.StartsWith(idArg), ct);
        if (loop is null)
        {
            return new LoopOutcome(ErrorKind,
                $"Loop \"{idArg}\" não encontrado neste chat — veja \"/loop list\".");
        }

        db.Automations.Remove(loop);
        await db.SaveChangesAsync(ct);
        return new LoopOutcome("cancelled",
            $"Loop {loop.Id[..8]} cancelado (\"{Cap(loop.Prompt)}\").",
            LoopId: loop.Id);
    }

    /// <summary>
    /// Retoma um loop pausado/expirado pelo id curto ou completo
    /// (SPEC-20261213-loop-context-hygiene RF-005): reabilita, zera o
    /// streak de no-change e reagenda a próxima execução.
    /// </summary>
    private async Task<LoopOutcome> ResumeAsync(
        User user, Chat chat, string args, CancellationToken ct)
    {
        var idArg = args.Length > "resume".Length
            ? args["resume".Length..].Trim() : string.Empty;
        if (idArg.Length == 0)
        {
            return new LoopOutcome(ErrorKind,
                "Informe o id do loop: \"/loop resume <id>\" — veja os ids em \"/loop list\".");
        }

        var loop = await db.Automations
            .Where(a => a.UserId == user.Id && a.ChatId == chat.Id && a.IsSessionLoop)
            .FirstOrDefaultAsync(a => a.Id == idArg || a.Id.StartsWith(idArg), ct);
        if (loop is null)
        {
            return new LoopOutcome(ErrorKind,
                $"Loop \"{idArg}\" não encontrado neste chat — veja \"/loop list\".");
        }

        await ResumeLoopAsync(db, loop, ct);
        return new LoopOutcome("resumed",
            $"Loop {loop.Id[..8]} retomado (\"{Cap(loop.Prompt)}\").",
            LoopId: loop.Id);
    }

    /// <summary>
    /// Reabilita um loop pausado: limpa streak/contadores de higiene,
    /// zera falhas consecutivas e reagenda. Compartilhado entre o
    /// comando <c>/loop resume</c> e a retomada automática por mensagem
    /// do usuário (RF-003/005).
    /// </summary>
    public static async Task ResumeLoopAsync(
        AppDbContext db, Automation loop, CancellationToken ct)
    {
        loop.Enabled = true;
        loop.ConsecutiveFailures = 0;
        loop.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        AutomationService.Reschedule(loop);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Persiste a confirmação/erro como mensagem de sistema no chat —
    /// visível na UI como divisor sutil e presente no histórico (o modelo
    /// fica ciente de que o loop existe).
    /// </summary>
    public async Task PersistSystemMessageAsync(
        Chat chat, string content, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var position = await db.ChatMessages
            .Where(m => m.ChatId == chat.Id)
            .MaxAsync(m => (int?)m.Position, ct) is { } max ? max + 1 : 0;
        // Aresta explícita para o leaf anterior: notas de sistema do
        // loop também participam da cadeia — sem o ParentId o caminho
        // ativo quebra e respostas viram ramos alternativos. Leaf
        // pendente (dangling) cai na aresta legada do BranchService.
        var msg = new ChatMessage
        {
            ChatId = chat.Id,
            Role = "system",
            Content = content,
            Position = position,
            Timestamp = now,
            ParentId = chat.LeafMessageId,
        };
        db.ChatMessages.Add(msg);
        chat.LeafMessageId = msg.Id;
        chat.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Expiração de loops de sessão (RF-007): absoluta (7 dias da
    /// criação) ou por inatividade — 24h sem mensagem de usuário que não
    /// seja a própria iteração do loop. Devolve true quando expirado
    /// (e desabilita + registra no chat).
    /// </summary>
    public static bool IsExpired(Automation automation, long now,
        long? lastRealUserMessageAt)
    {
        if (now - automation.CreatedAt > (long)AbsoluteExpiry.TotalSeconds)
        {
            return true;
        }
        var reference = lastRealUserMessageAt ?? automation.CreatedAt;
        return now - reference > (long)IdleExpiry.TotalSeconds;
    }

    /// <summary>Formata minutos como texto curto (5m, 2h, 1d).</summary>
    public static string FormatInterval(int minutes) =>
        minutes % 1440 == 0 ? $"{minutes / 1440}d"
        : minutes % 60 == 0 ? $"{minutes / 60}h"
        : $"{minutes}m";

    /// <summary>Capa o prompt para exibição (60 chars).</summary>
    internal static string Cap(string prompt, int max = 60) =>
        prompt.Length <= max ? prompt : prompt[..max] + "…";
}
