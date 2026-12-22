using System.Security.Cryptography;
using System.Text.RegularExpressions;
using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>Secret resolvido para listagem — nunca expõe o valor.</summary>
/// <param name="Name">Nome da variável (ex.: <c>SONAR_TOKEN</c>).</param>
/// <param name="Source"><c>user</c> quando definido pelo usuário (override), <c>global</c> quando herdado do default do admin.</param>
/// <param name="CreatedAt">Epoch seconds da criação.</param>
/// <param name="UpdatedAt">Epoch seconds da última edição.</param>
/// <param name="Scopes">Superfícies efetivas de injeção.</param>
public sealed record SecretEntry(
    string Name,
    string Source,
    long CreatedAt,
    long UpdatedAt,
    IReadOnlyList<string>? Scopes = null);

/// <summary>Valor persistido no kv (com timestamps para a listagem).</summary>
/// <param name="Value">Valor write-only do secret.</param>
/// <param name="CreatedAt">Epoch seconds da criação.</param>
/// <param name="UpdatedAt">Epoch seconds da última edição.</param>
/// <param name="Scopes">Superfícies permitidas; null é o formato legado (todas).</param>
public sealed record StoredSecret(
    string Value,
    long CreatedAt,
    long UpdatedAt,
    IReadOnlyList<string>? Scopes = null)
{
    /// <summary>
    /// Formato de proteção do <see cref="Value"/>: null/<c>v1</c> é plaintext
    /// legado; <c>v2:aspnet-dataprotection</c> é ciphertext protegido.
    /// Consumidores internos sempre recebem plaintext descriptografado com
    /// esta metadata normalizada para <c>v1</c>.
    /// </summary>
    public string? Protection { get; init; }
}

/// <summary>
/// Store de secrets chave→valor em dois níveis
/// (SPEC-20261017-agent-secrets-env RF-001): globais do admin no kv
/// <c>secrets</c> e do usuário em <c>u:{userId}:secrets</c> — no merge o
/// mesmo nome do usuário <b>vence</b> o global (padrão do PAT GitHub).
/// Valores nunca saem pela API; a resolução alimenta o env das tools.
/// </summary>
public sealed class UserSecretsService(
    ConfigService config, ISecretValueProtector protector)
{
    /// <summary>Máximo de secrets por nível (user e global).</summary>
    public const int MaxPerLevel = 50;

    /// <summary>Tamanho máximo do valor em chars (~8KB).</summary>
    public const int MaxValueChars = 8192;

    /// <summary>Chave kv dos defaults globais do admin.</summary>
    public const string GlobalKey = "secrets";

    /// <summary>Scope de comandos shell/jobs.</summary>
    public const string ShellScope = "shell";

    /// <summary>Scope de terminais interativos.</summary>
    public const string TerminalScope = "terminal";

    /// <summary>Scope de kernels/eval de código.</summary>
    public const string EvalScope = "eval";

    /// <summary>Scope de operações SCM/dev pipeline.</summary>
    public const string ScmScope = "scm";

    /// <summary>Scope de credenciais resolvidas somente no processo servidor autorizado.</summary>
    public const string ServerScope = "server";

    /// <summary>Scopes de processo suportados.</summary>
    private static IReadOnlyList<string> ProcessScopes { get; } =
        Array.AsReadOnly([ShellScope, TerminalScope, EvalScope, ScmScope]);

    /// <summary>Todos os scopes persistíveis, incluindo o escopo interno server-only.</summary>
    private static IReadOnlyList<string> AllScopes { get; } =
        Array.AsReadOnly([ServerScope, ShellScope, TerminalScope, EvalScope, ScmScope]);

    /// <summary>Scope efetivo: null legado significa todos os scopes de processo, nunca server.</summary>
    public static IReadOnlyList<string> EffectiveScopes(IReadOnlyList<string>? scopes) =>
        scopes is null ? ProcessScopes : NormalizeScopes(scopes);

    /// <summary>Normaliza case/espaços e ordena no cânone estável da feature.</summary>
    public static IReadOnlyList<string> NormalizeScopes(IEnumerable<string> scopes)
    {
        var lowered = scopes
            .Select(NormalizeScope)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return AllScopes.Where(lowered.Contains).ToArray();
    }

    /// <summary>Valida scopes opcionais; null representa omissão/compatibilidade.</summary>
    public static string? ValidateScopes(IReadOnlyList<string>? scopes)
    {
        if (scopes is null)
        {
            return null;
        }
        if (scopes.Count == 0)
        {
            return "Informe ao menos um scope.";
        }
        if (scopes.Count > AllScopes.Count)
        {
            return $"Informe no máximo {AllScopes.Count} scopes.";
        }
        var normalized = scopes.Select(NormalizeScope).ToList();
        if (normalized.Any(string.IsNullOrWhiteSpace))
        {
            return "Scope desconhecido ou vazio.";
        }
        if (normalized.Distinct(StringComparer.OrdinalIgnoreCase).Count() != normalized.Count)
        {
            return "Scope duplicado.";
        }
        if (normalized.Any(s => !AllScopes.Contains(s, StringComparer.OrdinalIgnoreCase)))
        {
            return "Scope desconhecido — use shell, terminal, eval ou scm.";
        }
        return normalized.Contains(ServerScope, StringComparer.OrdinalIgnoreCase)
            && normalized.Count > 1
            ? "Scope server não pode ser combinado com scopes de processo."
            : null;
    }


    private static string NormalizeScope(string? scope) => scope?.Trim() ?? string.Empty;

    /// <summary>
    /// Retorna a chave de cache ou estado para usuário.
    /// </summary>
    private static string UserKey(string userId) => $"u:{userId}:secrets";

    private static readonly Regex NamePattern =
        new("^[A-Za-z_][A-Za-z0-9_]{0,63}$", RegexOptions.Compiled,
            TimeSpan.FromMilliseconds(250));

    /// <summary>Nomes gerenciados (integração GitHub) ou críticos do processo.</summary>
    private static readonly HashSet<string> ReservedNames = new(StringComparer.Ordinal)
    {
        "GITHUB_TOKEN", "GH_TOKEN",
        "PATH", "HOME", "SHELL", "NODE_OPTIONS", "BASH_ENV", "ENV",
    };

    /// <summary>Prefixos reservados: GIT_* cobre GIT_ASKPASS/GIT_TERMINAL_PROMPT e cia.</summary>
    private static readonly string[] ReservedPrefixes = ["GIT_", "LD_", "DYLD_"];

    /// <summary>
    /// Valida o nome do secret. Devolve a mensagem de erro (pt-BR) ou null
    /// quando válido — reusado pelos endpoints user e admin.
    /// </summary>
    public static string? ValidateName(string name)
    {
        if (!NamePattern.IsMatch(name))
        {
            return "Nome inválido — use [A-Za-z_][A-Za-z0-9_] até 64 chars.";
        }
        if (ReservedNames.Contains(name))
        {
            return name is "GITHUB_TOKEN" or "GH_TOKEN"
                ? $"{name} é gerenciado pela integração GitHub (PAT em Integrations)."
                : $"{name} é um nome reservado do ambiente do processo.";
        }
        if (ReservedPrefixes.FirstOrDefault(p => name.StartsWith(p, StringComparison.Ordinal)) is { } hitPrefix)
        {
            return $"Nomes com prefixo {hitPrefix} são reservados.";
        }
        return null;
    }

    /// <summary>Secrets do usuário (descriptografados) — uso interno.</summary>
    public async Task<Dictionary<string, StoredSecret>> GetUserSecretsAsync(
        string userId, CancellationToken ct) =>
        await ReadDecryptedAsync(UserKey(userId), ct);

    /// <summary>Secrets do usuário com JSON corrompido tratado como erro — uso server-side.</summary>
    public async Task<Dictionary<string, StoredSecret>> GetUserSecretsStrictAsync(
        string userId, CancellationToken ct) =>
        await ReadDecryptedAsync(UserKey(userId), ct, strict: true);

    /// <summary>Secrets globais (descriptografados) — uso interno.</summary>
    public async Task<Dictionary<string, StoredSecret>> GetGlobalSecretsAsync(
        CancellationToken ct) =>
        await ReadDecryptedAsync(GlobalKey, ct);

    /// <summary>
    /// Lista mesclada para a API: global ∪ user (user vence) com
    /// <see cref="SecretEntry.Source"/> — sem valores.
    /// </summary>
    public async Task<IReadOnlyList<SecretEntry>> ListResolvedAsync(
        string userId, CancellationToken ct)
    {
        var merged = new Dictionary<string, SecretEntry>(StringComparer.Ordinal);
        foreach (var (name, s) in await GetGlobalSecretsAsync(ct))
        {
            merged[name] = new SecretEntry(
                name, "global", s.CreatedAt, s.UpdatedAt, EffectiveScopes(s.Scopes));
        }
        foreach (var (name, s) in await GetUserSecretsAsync(userId, ct))
        {
            merged[name] = new SecretEntry(
                name, "user", s.CreatedAt, s.UpdatedAt, EffectiveScopes(s.Scopes));
        }
        return merged.Values.OrderBy(e => e.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>Lista do nível global (admin) — sem valores.</summary>
    public async Task<IReadOnlyList<SecretEntry>> ListGlobalAsync(CancellationToken ct) =>
        (await GetGlobalSecretsAsync(ct))
            .Select(kv => new SecretEntry(
                kv.Key, "global", kv.Value.CreatedAt, kv.Value.UpdatedAt,
                EffectiveScopes(kv.Value.Scopes)))
            .OrderBy(e => e.Name, StringComparer.Ordinal)
            .ToList();

    /// <summary>Entradas efetivas com metadata — uso interno, nunca serializar valores.</summary>
    public async Task<IReadOnlyDictionary<string, StoredSecret>> ResolveEntriesAsync(
        string userId, CancellationToken ct)
    {
        var merged = new Dictionary<string, StoredSecret>(StringComparer.Ordinal);
        foreach (var (name, secret) in await GetGlobalSecretsAsync(ct))
        {
            merged[name] = secret;
        }
        foreach (var (name, secret) in await GetUserSecretsAsync(userId, ct))
        {
            merged[name] = secret;
        }
        return merged;
    }

    /// <summary>
    /// Mapa nome→valor efetivo para o env do processo: global ∪ user
    /// (user sobrescreve). Uso interno — nunca serializar.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> ResolveValuesAsync(
        string userId, CancellationToken ct) =>
        (await ResolveEntriesAsync(userId, ct))
            .ToDictionary(kv => kv.Key, kv => kv.Value.Value);

    /// <summary>Entradas só da camada global — processos compartilhados.</summary>
    public async Task<IReadOnlyDictionary<string, StoredSecret>> ResolveGlobalEntriesAsync(
        CancellationToken ct) =>
        await GetGlobalSecretsAsync(ct);

    /// <summary>Se a entrada é server-only. Qualquer metadata contendo server falha fechado.</summary>
    public static bool IsServerOnly(StoredSecret secret) =>
        secret.Scopes?.Any(IsServerScope) == true;

    private static bool IsServerScope(string? scope) =>
        scope is not null
        && string.Equals(scope.Trim(), ServerScope, StringComparison.OrdinalIgnoreCase);

    /// <summary>Se a entrada pode ser injetada na superfície solicitada.</summary>
    public static bool AllowsSurface(StoredSecret secret, string? surface) =>
        !IsServerOnly(secret)
        && (surface is null
            || EffectiveScopes(secret.Scopes).Contains(surface, StringComparer.Ordinal));

    /// <summary>
    /// Upsert de secret do usuário. Devolve mensagem de erro ou null.
    /// Cadastrar nome já existente no global vira override legítimo.
    /// </summary>
    public Task<string?> SetUserAsync(
        string userId, string name, string value, CancellationToken ct) =>
        SetUserAsync(userId, name, value, null, ct);

    /// <summary>Upsert de secret do usuário com scopes opcionais.</summary>
    public Task<string?> SetUserAsync(
        string userId, string name, string value,
        IReadOnlyList<string>? scopes, CancellationToken ct) =>
        SetAsync(UserKey(userId), name, value, scopes, ct);

    /// <summary>
    /// Upsert interno de secret server-only do usuário com leitura estrita:
    /// vault corrompido falha sem sobrescrever entradas existentes.
    /// </summary>
    public Task<string?> SetUserServerAsync(
        string userId, string name, string value, CancellationToken ct) =>
        SetAsync(UserKey(userId), name, value, [ServerScope], ct, strict: true);

    /// <summary>Upsert de secret global (admin). Devolve mensagem de erro ou null.</summary>
    public Task<string?> SetGlobalAsync(
        string name, string value, CancellationToken ct) =>
        SetGlobalAsync(name, value, null, ct);

    /// <summary>Upsert de secret global com scopes opcionais.</summary>
    public Task<string?> SetGlobalAsync(
        string name, string value,
        IReadOnlyList<string>? scopes, CancellationToken ct) =>
        SetAsync(GlobalKey, name, value, scopes, ct);

    /// <summary>
    /// Marca um secret existente do usuário como server-only preservando valor
    /// e timestamps. Devolve false quando a chave não existe; entradas já
    /// server-only são idempotentes.
    /// </summary>
    public async Task<bool> MarkUserServerOnlyAsync(
        string userId, string name, CancellationToken ct)
    {
        var key = UserKey(userId);
        var dict = await ReadDecryptedAsync(key, ct, strict: true);
        if (!dict.TryGetValue(name, out var existing))
        {
            return false;
        }
        if (IsServerOnly(existing))
        {
            return true;
        }
        dict[name] = existing with { Scopes = [ServerScope] };
        await config.SetAsync(key, ProtectDictionary(dict), ct);
        return true;
    }

    /// <summary>Remove secret do usuário (o global de mesmo nome volta a valer).</summary>
    public async Task DeleteUserAsync(string userId, string name, CancellationToken ct) =>
        await DeleteAsync(UserKey(userId), name, ct);

    /// <summary>Remove secret global (admin).</summary>
    public async Task DeleteGlobalAsync(string name, CancellationToken ct) =>
        await DeleteAsync(GlobalKey, name, ct);

    /// <summary>Lê um nível do vault e devolve valores descriptografados em memória.</summary>
    private async Task<Dictionary<string, StoredSecret>> ReadDecryptedAsync(
        string key, CancellationToken ct, bool strict = false)
    {
        var raw = strict
            ? await config.GetStrictAsync<Dictionary<string, StoredSecret>?>(key, null, ct)
            : await config.GetAsync<Dictionary<string, StoredSecret>?>(key, null, ct);
        if (raw is null)
        {
            return [];
        }
        var decrypted = new Dictionary<string, StoredSecret>(StringComparer.Ordinal);
        foreach (var (name, secret) in raw)
        {
            decrypted[name] = DecryptEntry(name, secret);
        }
        return decrypted;
    }

    /// <summary>Descriptografa uma entrada e normaliza metadata para plaintext em memória.</summary>
    private StoredSecret DecryptEntry(string name, StoredSecret stored)
    {
        var format = NormalizeFormat(stored.Protection);
        if (IsPlaintextFormat(format))
        {
            return stored with { Protection = SecretProtectionFormats.PlaintextV1 };
        }
        if (format is null || !protector.CanUnprotect(format))
        {
            throw new InvalidOperationException(
                $"Formato de proteção desconhecido para o secret '{name}'.");
        }

        try
        {
            return stored with
            {
                Value = protector.Unprotect(format, stored.Value),
                Protection = SecretProtectionFormats.PlaintextV1,
            };
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
        {
            throw new InvalidOperationException(
                $"Secret '{name}' não pôde ser descriptografado com o key provider atual.", ex);
        }
    }

    /// <summary>Criptografa todas as entradas plaintext antes de persistir o nível.</summary>
    private Dictionary<string, StoredSecret> ProtectDictionary(
        IReadOnlyDictionary<string, StoredSecret> plaintextEntries)
    {
        var protectedEntries = new Dictionary<string, StoredSecret>(StringComparer.Ordinal);
        foreach (var (name, secret) in plaintextEntries)
        {
            protectedEntries[name] = ProtectEntry(secret);
        }
        return protectedEntries;
    }

    /// <summary>Criptografa uma entrada plaintext com o provider atual.</summary>
    private StoredSecret ProtectEntry(StoredSecret plaintextEntry) =>
        plaintextEntry with
        {
            Value = protector.Protect(plaintextEntry.Value),
            Protection = protector.Format,
        };

    private static string? NormalizeFormat(string? format) => format?.Trim();

    private static bool IsPlaintextFormat(string? format) =>
        string.IsNullOrWhiteSpace(format)
        || string.Equals(format, SecretProtectionFormats.PlaintextV1, StringComparison.Ordinal);

    /// <summary>
    /// Re-criptografa o vault global e todos os vaults de usuário sem exigir
    /// reentrada manual. Entradas legadas migram para o formato atual;
    /// entradas já protegidas são regravadas com o key provider atual;
    /// entradas ilegíveis são preservadas e contadas como falha.
    /// </summary>
    /// <param name="ct">Token de cancelamento.</param>
    public async Task<SecretReencryptResult> ReencryptAllAsync(CancellationToken ct)
    {
        List<string> keys = [GlobalKey, .. await config.ListKeysAsync("u:", ":secrets", ct)];

        var levels = 0;
        var migrated = 0;
        var reencrypted = 0;
        var failed = 0;

        foreach (var key in keys.Distinct(StringComparer.Ordinal))
        {
            var raw = await config.GetAsync<Dictionary<string, StoredSecret>?>(key, null, ct);
            if (raw is null)
            {
                continue;
            }
            levels++;

            var rewritten = new Dictionary<string, StoredSecret>(StringComparer.Ordinal);
            var changed = false;
            foreach (var (name, stored) in raw)
            {
                var wasPlaintext = IsPlaintextFormat(NormalizeFormat(stored.Protection));
                try
                {
                    var decrypted = DecryptEntry(name, stored);
                    var protectedEntry = ProtectEntry(decrypted);
                    rewritten[name] = protectedEntry;
                    if (wasPlaintext)
                    {
                        migrated++;
                    }
                    else
                    {
                        reencrypted++;
                    }
                    changed |= protectedEntry.Value != stored.Value
                        || protectedEntry.Protection != stored.Protection;
                }
                catch (Exception ex) when (ex is InvalidOperationException
                    or CryptographicException or FormatException or ArgumentException)
                {
                    rewritten[name] = stored;
                    failed++;
                }
            }

            if (changed)
            {
                await config.SetAsync(key, rewritten, ct);
            }
        }

        return new SecretReencryptResult(levels, migrated, reencrypted, failed);
    }

    /// <summary>
    /// Atualiza os dados de estado de forma assíncrona.
    /// </summary>
    private async Task<string?> SetAsync(
        string key, string name, string value,
        IReadOnlyList<string>? scopes, CancellationToken ct,
        bool strict = false)
    {
        if (ValidateName(name) is { } error)
        {
            return error;
        }
        if (value.Length > MaxValueChars)
        {
            return $"Valor excede {MaxValueChars} chars.";
        }
        if (ValidateScopes(scopes) is { } scopeError)
        {
            return scopeError;
        }
        var dict = await ReadDecryptedAsync(key, ct, strict);
        if (!dict.ContainsKey(name) && dict.Count >= MaxPerLevel)
        {
            return $"Limite de {MaxPerLevel} secrets por nível.";
        }
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var existing = dict.GetValueOrDefault(name);
        var normalizedScopes = scopes is null ? null : NormalizeScopes(scopes);
        if (existing is not null && IsServerOnly(existing)
            && normalizedScopes is not null
            && (normalizedScopes.Count != 1
                || !string.Equals(normalizedScopes[0], ServerScope, StringComparison.Ordinal)))
        {
            return "Entradas server-only não podem ser convertidas para scopes de processo.";
        }
        var created = existing?.CreatedAt ?? now;
        var effectiveScopes = scopes is null
            ? existing?.Scopes
            : normalizedScopes;
        dict[name] = new StoredSecret(value, created, now, effectiveScopes);
        await config.SetAsync(key, ProtectDictionary(dict), ct);
        return null;
    }

    /// <summary>
    /// Remove o registro informado de forma assíncrona.
    /// </summary>
    private async Task DeleteAsync(string key, string name, CancellationToken ct)
    {
        var dict = await ReadDecryptedAsync(key, ct);
        if (!dict.Remove(name))
        {
            return;
        }
        await config.SetAsync(key, ProtectDictionary(dict), ct);
    }
}
