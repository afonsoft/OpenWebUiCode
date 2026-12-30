using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Auto-sync de memória do agente (SPEC-20261010-memory-autosync-retention):
/// a cada tick, destila os chats atualizados desde o último sync em fatos
/// duráveis via LLM e grava como <see cref="AgentMemory"/> no escopo do repo
/// efetivo do chat (ou global sem binding) com título <c>auto:{chat}</c>.
/// Opt-out por usuário: kv <c>u:{uid}:memsync.enabled</c> = false.
/// </summary>
public partial class MemorySyncService(
    AppDbContext db, ConfigService config, ProviderService providers,
    UserConfigOverlayService overlay, ModelRoleResolver roles,
    InstinctService instincts, WorkspaceRepoService repos,
    ILogger<MemorySyncService> logger)
{
    /// <summary>Chats processados por usuário a cada sync.</summary>
    private const int MaxChatsPerUser = 3;

    /// <summary>Mensagens mais recentes por chat enviadas à destilação.</summary>
    private const int MaxMessagesPerChat = 20;

    /// <summary>Cap por mensagem no transcript.</summary>
    private const int MaxMessageChars = 500;

    /// <summary>Cap total do transcript enviado ao modelo.</summary>
    private const int MaxTranscriptChars = 6000;

    /// <summary>Máximo de memórias <c>auto:*</c> mantidas por usuário.</summary>
    private const int MaxAutoMemories = 25;

    /// <summary>Cap de caracteres do título derivado do chat.</summary>
    private const int MaxTitleChars = 45;

    /// <summary>Intervalo default entre syncs por usuário (horas).</summary>
    public const int DefaultIntervalHours = 6;

    /// <summary>Janela default de chats elegíveis (dias).</summary>
    public const int DefaultMaxAgeDays = 30;

    /// <summary>Executa um ciclo de sync para todos os usuários com chats.</summary>
    public async Task RunOnceAsync(CancellationToken ct)
    {
        var userIds = await db.Chats
            .Select(c => c.UserId)
            .Distinct()
            .ToListAsync(ct);
        foreach (var userId in userIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await SyncUserAsync(userId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "memsync falhou para o usuário {UserId}", userId);
            }

            // Lifecycle de instincts (SPEC-20261023-instincts-learning):
            // promove pending ≥ threshold e expira sem-hit — independente
            // do memsync.enabled (não chama provider).
            try
            {
                await instincts.ApplyLifecycleAsync(userId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(
                    ex, "lifecycle de instincts falhou para {UserId}", userId);
            }
        }
    }

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "memsync: global admin desligou — skip {UserId}")]
    private static partial void LogGlobalDisabled(ILogger logger, string userId);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "memsync: {UserId} enabled={V} src={S}")]
    private static partial void LogUserEnabled(
        ILogger logger, string userId, bool v, ConfigSource s);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "memsync: usuário {UserId} optou por desligar")]
    private static partial void LogUserOptOut(ILogger logger, string userId);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "memsync: {UserId} dentro do intervalo ({H}h) — skip")]
    private static partial void LogWithinInterval(
        ILogger logger, string userId, int h);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "memsync: {UserId} com {Count} chats elegíveis")]
    private static partial void LogEligibleChats(
        ILogger logger, string userId, int count);

    /// <summary>
    /// Sincroniza as memórias do usuário de forma assíncrona.
    /// </summary>
    private async Task SyncUserAsync(string userId, CancellationToken ct)
    {
        // SPEC-20261014-memory-pipeline RF-004: config em camadas — o
        // global do admin `memsync.enabled=false` é negativa absoluta
        // (custo de provider); senão o usuário decide (default on, opt-out).
        if (await config.GetAsync<bool?>("memsync.enabled", null, ct) == false)
        {
            LogGlobalDisabled(logger, userId);
            return;
        }
        var enabled = await overlay.GetAsync(
            userId, "memsync.enabled", true, ct);
        LogUserEnabled(logger, userId, enabled.Value, enabled.Source);
        if (!enabled.Value)
        {
            LogUserOptOut(logger, userId);
            return;
        }

        var intervalHours = Math.Clamp(
            (await overlay.GetAsync(userId, "memsync.intervalHours",
                DefaultIntervalHours, ct)).Value, 1, 168);
        var maxAgeDays = Math.Clamp(
            (await overlay.GetAsync(userId, "memsync.maxAgeDays",
                DefaultMaxAgeDays, ct)).Value, 1, 365);

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var last = await config.GetAsync($"u:{userId}:memsync.last", 0L, ct);
        if (last > 0 && now - last < intervalHours * 3600L)
        {
            LogWithinInterval(logger, userId, intervalHours);
            return;
        }
        var cutoff = now - maxAgeDays * 86400L;
        var chats = await db.Chats
            .Include(c => c.Messages)
            .Where(c => c.UserId == userId
                && !c.IsEphemeral
                && c.UpdatedAt > last
                && c.UpdatedAt >= cutoff)
            .OrderByDescending(c => c.UpdatedAt)
            .Take(MaxChatsPerUser)
            .ToListAsync(ct);
        LogEligibleChats(logger, userId, chats.Count);

        var complete = true;
        foreach (var chat in chats)
        {
            if (!await DistillChatAsync(userId, chat, ct))
            {
                // Provider fora: não avança o watermark — retenta no próximo tick.
                complete = false;
                break;
            }
        }

        if (complete)
        {
            await config.SetAsync($"u:{userId}:memsync.last", now, ct);
        }

        // Poda: só as MaxAutoMemories mais recentes sobrevivem em cada
        // escopo/repo — um repositório ativo não pode consumir a cota de outro.
        var autos = await db.AgentMemories
            .Where(m => m.UserId == userId && m.Title.StartsWith("auto:"))
            .ToListAsync(ct);
        var stale = autos
            .GroupBy(m => (m.Scope, m.RepoSlug))
            .SelectMany(g => g.OrderByDescending(m => m.UpdatedAt).Skip(MaxAutoMemories))
            .ToList();
        if (stale.Count > 0)
        {
            db.AgentMemories.RemoveRange(stale);
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Destila um chat em memória <c>auto:{título}</c> (SPEC-20261016-
    /// session-maintenance RF-002 — reusado pela poda de retenção).
    /// Devolve <c>true</c> quando o chat pode seguir (destilado ou nada a
    /// destilar); <c>false</c> só quando o provider falhou — quem chama NÃO
    /// deve apagar o chat nesse caso.
    /// </summary>
    public async Task<bool> DistillChatAsync(
        string userId, Chat chat, CancellationToken ct)
    {
        // RF-001/AC: papel `memory` (SPEC-20261013-model-roles) primeiro;
        // sem papel configurado cai no primeiro modelo do chat.
        var model = await roles.ResolveAsync(
            "memory", userId, FirstModel(chat.ModelsJson) ?? string.Empty, ct);
        var transcript = BuildTranscript(chat);
        if (string.IsNullOrWhiteSpace(model) || transcript is null)
        {
            return true;
        }

        string reply;
        try
        {
            reply = await providers.CompleteAsync(
                new ChatCompletionRequest(
                    model,
                    [new ChatCompletionMessage("user", DistillPrompt + transcript)],
                    Stream: false),
                userId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "memsync: provider falhou no chat {ChatId}", chat.Id);
            return false;
        }
        if (string.IsNullOrWhiteSpace(reply))
        {
            return true;
        }

        var repoSlug = await ResolveEffectiveRepoSlugAsync(userId, chat.Id, ct);
        await UpsertAutoMemoryAsync(userId, chat, reply.Trim(), repoSlug, ct);
        return true;
    }

    /// <summary>Resolve o repo efetivo do chat seguindo a cadeia de pais de
    /// chats delegados, igual à resolução de workdir (SPEC-20261201).</summary>
    private async Task<string?> ResolveEffectiveRepoSlugAsync(
        string userId, string chatId, CancellationToken ct)
    {
        var binding = await repos.ResolveEffectiveBindingAsync(userId, chatId, ct);
        return binding?.Repo.ToLowerInvariant();
    }

    /// <summary>
    /// Cria ou atualiza uma memória automática do usuário.
    /// </summary>
    private async Task UpsertAutoMemoryAsync(
        string userId, Chat chat, string content, string? repoSlug, CancellationToken ct)
    {
        var chatTitle = string.IsNullOrWhiteSpace(chat.Title) ? chat.Id : chat.Title.Trim();
        var title = $"auto:{chatTitle}";
        if (title.Length > MaxTitleChars)
        {
            title = title[..MaxTitleChars];
        }
        if (content.Length > 4000)
        {
            content = content[..4000];
        }

        var scope = repoSlug is null ? "global" : "repo";
        var existing = await db.AgentMemories.FirstOrDefaultAsync(
            m => m.UserId == userId && m.Scope == scope
                && m.RepoSlug == repoSlug && m.Title == title, ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (existing is null)
        {
            db.AgentMemories.Add(new AgentMemory
            {
                UserId = userId,
                Scope = scope,
                RepoSlug = repoSlug,
                Title = title,
                Content = content,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }
        else
        {
            existing.Content = content;
            existing.UpdatedAt = now;
        }
    }

    private const string DistillPrompt =
        "Abaixo está o transcript de uma conversa entre usuário e assistente. "
            + "Extraia somente fatos duráveis que valem lembrar em sessões futuras "
            + "(preferências do usuário, decisões do projeto, convenções, comandos "
            + "de build/test, nomes de repos/ambientes). Uma linha por fato, no "
            + "máximo 8 linhas, sem preâmbulo nem marcadores extras. Se não houver "
            + "nada durável, responda apenas 'nada'.\n\n";

    /// <summary>
    /// Constrói transcript.
    /// </summary>
    private static string? BuildTranscript(Chat chat)
    {
        // Caminho ativo (SPEC-20261013-chat-branching): a destilação lê o
        // ramo corrente, não todos os leafs misturados por Position.
        var messages = BranchService.WalkPath(chat)
            .Where(m => m.Role is "user" or "assistant")
            .TakeLast(MaxMessagesPerChat)
            .ToList();
        if (messages.Count == 0)
        {
            return null;
        }

        var sb = new System.Text.StringBuilder();
        foreach (var m in messages)
        {
            var content = m.Content ?? string.Empty;
            if (content.Length > MaxMessageChars)
            {
                content = content[..MaxMessageChars] + "…";
            }
            sb.Append(m.Role).Append(": ").AppendLine(content);
            if (sb.Length > MaxTranscriptChars)
            {
                break;
            }
        }
        var transcript = sb.ToString();
        return transcript.Length > MaxTranscriptChars
            ? transcript[..MaxTranscriptChars]
            : transcript;
    }

    /// <summary>
    /// Seleciona o primeiro modelo disponível.
    /// </summary>
    private static string? FirstModel(string modelsJson)
    {
        try
        {
            var models = JsonSerializer.Deserialize<string[]>(modelsJson);
            return models is { Length: > 0 } ? models[0] : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// BackgroundService que acorda a cada hora; a cadência efetiva por usuário
/// é o kv em camadas <c>memsync.intervalHours</c> (SPEC-20261014
/// memory-pipeline RF-004 — default 6h, range 1–168).
/// </summary>
public class MemorySyncScheduler(
    IServiceScopeFactory scopeFactory, ILogger<MemorySyncScheduler> logger)
    : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromHours(1);
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<MemorySyncService>();
                await service.RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Tick do memsync falhou.");
            }

            try
            {
                await Task.Delay(Tick, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
