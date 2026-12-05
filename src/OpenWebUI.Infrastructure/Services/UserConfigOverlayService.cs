using Microsoft.EntityFrameworkCore;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Proveniência de um valor efetivo (SPEC-20261014-config-layers RF-001):
/// <c>user</c> (override do usuário), <c>global</c> (padrão do admin) ou
/// <c>default</c> (valor de código).
/// </summary>
public enum ConfigSource
{
    /// <summary>Valor definido pelo próprio usuário.</summary>
    User,
    /// <summary>Padrão definido pelo admin.</summary>
    Global,
    /// <summary>Default de código — nenhuma camada definiu.</summary>
    Default,
}

/// <summary>Valor efetivo com a camada que o forneceu.</summary>
public sealed record LayeredValue<T>(T? Value, ConfigSource Source);

/// <summary>
/// Resolvedor de configuração em camadas
/// (<c>u:{userId}:{key}</c> → kv global <c>{key}</c> → default de código) e
/// catálogo efetivo de servidores MCP por usuário (RF-002): globais
/// habilitados − desabilitados pelo usuário − sombreados por nome +
/// servidores do próprio usuário. Tombstone explícito
/// (<c>u:{id}:mcp-disabled</c>) separa "ausente" de "desligado".
/// </summary>
public sealed class UserConfigOverlayService(AppDbContext db, ConfigService config)
{
    /// <summary>
    /// Retorna a chave de cache ou estado para usuário.
    /// </summary>
    private static string UserKey(string userId, string key) => $"u:{userId}:{key}";
    /// <summary>
    /// Retorna a chave de cache ou estado para mcp desabilitado.
    /// </summary>
    private static string McpDisabledKey(string userId) => $"u:{userId}:mcp-disabled";
    /// <summary>
    /// Retorna a chave de cache ou estado para skills desabilitado.
    /// </summary>
    private static string SkillsDisabledKey(string userId) => $"u:{userId}:skills-disabled";
    /// <summary>
    /// Retorna a chave de cache ou estado para conhecimento desabilitado.
    /// </summary>
    private static string KnowledgeDisabledKey(string userId) => $"u:{userId}:knowledge-disabled";

    /// <summary>Chave kv das chaves de provider do usuário (BYOK, RF-005).</summary>
    public static string ProviderKeysKey(string userId) => $"user:{userId}:provider-keys";

    /// <summary>Chave kv das conexões próprias do usuário
    /// (SPEC-20261104-model-visibility-gate RF-006).</summary>
    public static string UserConnectionsKey(string userId) => $"user:{userId}:connections";

    /// <summary>Chave kv do flag BYOK global (admin, default off).</summary>
    public const string UserProviderKeysFlag = "features.userProviderKeys";

    /// <summary>Chave kv do flag "conexões por usuário" (admin, default off —
    /// SPEC-20261104-model-visibility-gate RF-006).</summary>
    public const string UserConnectionsFlag = "features.userConnections";

    /// <summary>Chave kv global das repo-skills desligadas pelo admin (deny absoluto).</summary>
    public const string GlobalSkillsDisabledKey = "skills-disabled";

    private static readonly HashSet<string> s_byokProviders = new(StringComparer.OrdinalIgnoreCase)
    {
        ProviderTypes.OpenAi, ProviderTypes.Anthropic, ProviderTypes.Google,
    };

    /// <summary>Se <paramref name="provider"/> aceita chave de usuário (Ollama é sem chave).</summary>
    public static bool IsByokProvider(string provider) => s_byokProviders.Contains(provider);

    /// <summary>
    /// Resolve <paramref name="key"/> em camadas. Para coleções, a camada do
    /// usuário substitui a global inteira (replace, não merge) — overrides
    /// granulares por item ficam por conta de tombstones específicos.
    /// </summary>
    public async Task<LayeredValue<T>> GetAsync<T>(
        string userId, string key, T? fallback = default, CancellationToken ct = default)
    {
        // A camada é decidida por PRESENÇA da chave, não pelo valor — para
        // value types (bool/int) `default(T)` é indistinguível de "ausente"
        // e `x is not null` é sempre verdade, o que fingiria um override
        // inexistente (ex.: memsync.enabled ausente lendo como user=false).
        if (await ExistsAsync(UserKey(userId, key), ct))
        {
            return new LayeredValue<T>(
                await config.GetAsync(UserKey(userId, key), default(T)!, ct),
                ConfigSource.User);
        }
        if (await ExistsAsync(key, ct))
        {
            return new LayeredValue<T>(
                await config.GetAsync(key, default(T)!, ct),
                ConfigSource.Global);
        }
        return new LayeredValue<T>(fallback, ConfigSource.Default);
    }

    /// <summary>
    /// Presença da chave kv (sem cache — probes são baratos e raros).
    /// Payload <c>null</c> conta como ausente: <c>SetAsync(key, null)</c>
    /// persiste <c>"null"</c> na linha e o contrato do overlay é "null remove
    /// o override".
    /// </summary>
    private Task<bool> ExistsAsync(string key, CancellationToken ct) =>
        db.ConfigEntries.AsNoTracking()
            .AnyAsync(e => e.Key == key && e.ValueJson != "null", ct);

    /// <summary>Grava o override do usuário (null remove → volta a herdar).</summary>
    public Task SetUserAsync<T>(string userId, string key, T? value, CancellationToken ct) =>
        config.SetAsync(UserKey(userId, key), value, ct);

    /// <summary>Ids de servidores MCP globais que o usuário desligou para si.</summary>
    public async Task<HashSet<string>> GetMcpDisabledAsync(
        string userId, CancellationToken ct) =>
        new(await config.GetAsync<List<string>>(McpDisabledKey(userId), [], ct),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>Liga/desliga um servidor MCP global só para este usuário.</summary>
    public async Task SetMcpDisabledAsync(
        string userId, string serverId, bool disabled, CancellationToken ct)
    {
        var set = await GetMcpDisabledAsync(userId, ct);
        if (disabled)
        {
            set.Add(serverId);
        }
        else
        {
            set.Remove(serverId);
        }
        await config.SetAsync(McpDisabledKey(userId), set.ToList(), ct);
    }

    /// <summary>
    /// Catálogo efetivo de MCP do usuário (RF-002): servidores globais
    /// habilitados pelo admin − desligados pelo usuário − sombreados por um
    /// servidor próprio de mesmo nome (override por nome) + os servidores do
    /// usuário. Ordenado por nome.
    /// </summary>
    public async Task<List<(McpServer Server, ConfigSource Source, bool EnabledForMe)>>
        EffectiveMcpServersAsync(string userId, CancellationToken ct)
    {
        var all = await db.McpServers.AsNoTracking()
            .OrderBy(s => s.Name).ToListAsync(ct);
        var mine = all.Where(s => s.UserId == userId).ToList();
        var globals = all.Where(s => s.UserId == null).ToList();
        var disabled = await GetMcpDisabledAsync(userId, ct);
        var myNames = mine
            .Select(s => s.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var result = new List<(McpServer, ConfigSource, bool)>();
        foreach (var g in globals)
        {
            if (!g.Enabled)
            {
                // Desligado pelo admin some de todos — nem aparece no catálogo.
                continue;
            }
            if (myNames.Contains(g.Name))
            {
                // Servidor do usuário com o mesmo nome substitui o global.
                continue;
            }
            result.Add((g, ConfigSource.Global, !disabled.Contains(g.Id)));
        }
        result.AddRange(mine.Select(s => (s, ConfigSource.User, s.Enabled)));
        return result;
    }

    /// <summary>
    /// Ids de servidores cujas tools NÃO devem chegar ao usuário: globais
    /// desligados por ele + globais sombreados por nome + servidores de
    /// outros usuários + globais desligados pelo admin (paranoia — Enabled
    /// já filtra na query do picker).
    /// </summary>
    public async Task<HashSet<string>> HiddenMcpServerIdsAsync(
        string userId, CancellationToken ct)
    {
        var all = await db.McpServers.AsNoTracking()
            .Select(s => new { s.Id, s.Name, s.UserId, s.Enabled })
            .ToListAsync(ct);
        var myNames = all.Where(s => s.UserId == userId)
            .Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var disabled = await GetMcpDisabledAsync(userId, ct);
        var foreignIds = all.Where(s => s.UserId is not null && s.UserId != userId)
            .Select(s => s.Id);
        var globalHiddenIds = all.Where(s => s.UserId is null
                && (!s.Enabled               // admin desligou
                    || disabled.Contains(s.Id)   // eu desliguei
                    || myNames.Contains(s.Name)))  // sombreado por nome
            .Select(s => s.Id);
        return foreignIds.Concat(globalHiddenIds)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // ---------------- BYOK (RF-005) ----------------

    /// <summary>
    /// Chaves de provider do usuário quando o admin habilitou
    /// <see cref="UserProviderKeysFlag"/>; vazio/null quando desligado —
    /// o mapa nunca sai em resposta de API (só <c>hasKey</c>).
    /// </summary>
    public async Task<Dictionary<string, string>> UserProviderKeysAsync(
        string userId, CancellationToken ct)
    {
        if (!await config.GetAsync(UserProviderKeysFlag, false, ct))
        {
            return [];
        }
        return await config.GetAsync<Dictionary<string, string>?>(
            ProviderKeysKey(userId), null, ct) ?? [];
    }

    // ---------------- Conexões por usuário (RF-006) ----------------

    /// <summary><see cref="UserConnectionsFlag"/> ligado?</summary>
    public Task<bool> UserConnectionsEnabledAsync(CancellationToken ct) =>
        config.GetAsync(UserConnectionsFlag, false, ct);

    /// <summary>
    /// Conexões de provider do próprio usuário quando o admin habilitou
    /// <see cref="UserConnectionsFlag"/>; <c>null</c> quando a feature está
    /// desligada OU quando o usuário nunca salvou — distinga os dois casos
    /// com <see cref="UserConnectionsEnabledAsync"/> (a aba Conexões do
    /// usuário nunca lê/escreve a config global).
    /// </summary>
    public async Task<ConnectionsConfig?> UserConnectionsAsync(
        string userId, CancellationToken ct)
    {
        if (!await UserConnectionsEnabledAsync(ct))
        {
            return null;
        }
        return await config.GetAsync<ConnectionsConfig?>(
            UserConnectionsKey(userId), null, ct);
    }

    /// <summary>Persiste as conexões do usuário (kv próprio; global intocado).</summary>
    public Task SetUserConnectionsAsync(
        string userId, ConnectionsConfig? connections, CancellationToken ct) =>
        config.SetAsync(UserConnectionsKey(userId), connections, ct);

    /// <summary>Flag ligada e usuário possui ao menos uma conexão configurada?</summary>
    public async Task<bool> HasUserConnectionsAsync(string userId, CancellationToken ct)
    {
        var conn = await UserConnectionsAsync(userId, ct);
        return conn is not null
            && (conn.OllamaBaseUrls.Count > 0
                || conn.OpenAiBaseUrls.Count > 0
                || conn.ProvidersOrEmpty.Count > 0);
    }

    // ---------------- Repo-skills (tombstone por nome) ----------------

    /// <summary>
    /// Nomes de repo-skills invisíveis ao usuário: desligadas pelo admin
    /// (deny absoluto — usuário não religa) ∪ desligadas por ele.
    /// </summary>
    public async Task<HashSet<string>> HiddenSkillNamesAsync(
        string userId, CancellationToken ct)
    {
        var adminOff = await config.GetAsync<List<string>>(
            GlobalSkillsDisabledKey, [], ct);
        var mineOff = await config.GetAsync<List<string>>(
            SkillsDisabledKey(userId), [], ct);
        return adminOff.Concat(mineOff)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Conjunto só com as skills desligadas pelo admin (provenance na UI).</summary>
    public async Task<HashSet<string>> AdminDisabledSkillNamesAsync(CancellationToken ct) =>
        new(await config.GetAsync<List<string>>(GlobalSkillsDisabledKey, [], ct),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>Liga/desliga uma repo-skill só para este usuário (admin-denied permanece off).</summary>
    public async Task SetSkillDisabledAsync(
        string userId, string skillName, bool disabled, CancellationToken ct)
    {
        var set = await config.GetAsync<List<string>>(
            SkillsDisabledKey(userId), [], ct);
        var names = set.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (disabled)
        {
            names.Add(skillName);
        }
        else
        {
            names.Remove(skillName);
        }
        await config.SetAsync(SkillsDisabledKey(userId), names.ToList(), ct);
    }

    /// <summary>Sobrescreve a denylist global de skills (admin — nomes normalizados).</summary>
    public async Task SetGlobalSkillsDisabledAsync(
        IEnumerable<string> names, CancellationToken ct)
    {
        var clean = names.Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        await config.SetAsync(GlobalSkillsDisabledKey, clean, ct);
    }

    // ---------------- Knowledge notes (SPEC-20261104-customize-hub) ----------------

    /// <summary>Ids de notas globais de conhecimento que o usuário desligou para si.</summary>
    public async Task<HashSet<string>> GetKnowledgeDisabledAsync(
        string userId, CancellationToken ct) =>
        new(await config.GetAsync<List<string>>(KnowledgeDisabledKey(userId), [], ct),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>Liga/desliga uma nota global só para este usuário (tombstone).</summary>
    public async Task SetKnowledgeDisabledAsync(
        string userId, string noteId, bool disabled, CancellationToken ct)
    {
        var set = await GetKnowledgeDisabledAsync(userId, ct);
        if (disabled)
        {
            set.Add(noteId);
        }
        else
        {
            set.Remove(noteId);
        }
        await config.SetAsync(KnowledgeDisabledKey(userId), set.ToList(), ct);
    }
}
