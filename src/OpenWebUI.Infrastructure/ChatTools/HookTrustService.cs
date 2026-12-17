using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools;

/// <summary>
/// Trust explícito de lifecycle hooks (SPEC-20261217-hook-trust): um hook
/// vindo do workdir/repo/scratch só executa quando o hash do seu conteúdo
/// semântico foi aprovado para aquele usuário e escopo. Grants ficam no kv
/// <c>user:{id}:hook-trust</c>; hooks do arquivo global do usuário são
/// implicitamente confiáveis pelo <see cref="LifecycleHookService"/>.
/// </summary>
public sealed class HookTrustService(
    ConfigService config, WorkspaceRepoService repos)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // Grants são read-modify-write num documento kv. Serializa mutações no
    // processo para que approve/revoke concorrentes não ressuscitem nem
    // percam grants por escritas baseadas num snapshot antigo.
    private static readonly SemaphoreSlim MutationGate = new(1, 1);

    /// <summary>Chave kv dos grants do usuário.</summary>
    private static string Key(string userId) => $"user:{userId}:hook-trust";

    /// <summary>Hash SHA-256 estável do conteúdo semântico do hook.</summary>
    public static string HashOf(HookDefinition hook)
    {
        object?[] canonicalParts =
        [
            hook.Event.ToLowerInvariant(),
            hook.Matcher,
            hook.Type.ToLowerInvariant(),
            hook.Command,
            hook.TimeoutSeconds,
        ];
        var canonical = JsonSerializer.Serialize(canonicalParts, JsonOptions);
        return Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    /// <summary>True quando o valor tem formato de hash SHA-256 hex.</summary>
    public static bool IsValidHash(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    /// <summary>
    /// Escopo do trust: repo efetivo quando existe binding; fallback no path
    /// absoluto do workdir para scratch/workspace sem repo. O escopo nunca é
    /// compartilhado entre usuários porque a chave kv já é por usuário.
    /// </summary>
    public async Task<string> ScopeAsync(
        string userId, string? chatId, string? workdir, CancellationToken ct)
    {
        var binding = await repos.ResolveEffectiveBindingAsync(userId, chatId, ct);
        if (!string.IsNullOrWhiteSpace(binding?.Repo))
        {
            return "repo:" + binding.Repo.ToLowerInvariant();
        }
        return "path:" + (string.IsNullOrWhiteSpace(workdir)
            ? "(none)"
            : Path.GetFullPath(workdir));
    }

    /// <summary>Hashes aprovados para um escopo do usuário.</summary>
    public async Task<HashSet<string>> TrustedHashesAsync(
        string userId, string scope, CancellationToken ct)
    {
        var grants = await GrantsAsync(userId, ct);
        return grants.TryGetValue(scope, out var hashes)
            ? new HashSet<string>(hashes, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>True quando o hash foi aprovado no escopo do usuário.</summary>
    public async Task<bool> IsTrustedAsync(
        string userId, string scope, string hash, CancellationToken ct) =>
        (await TrustedHashesAsync(userId, scope, ct)).Contains(hash);

    /// <summary>Aprova hashes no escopo; devolve os hashes efetivamente adicionados.</summary>
    public async Task<IReadOnlyList<string>> ApproveAsync(
        string userId, string scope, IEnumerable<string> hashes, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        var normalized = hashes
            .Where(IsValidHash)
            .Select(h => h.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (normalized.Count == 0)
        {
            return [];
        }

        await MutationGate.WaitAsync(ct);
        try
        {
            var grants = await GrantsAsync(userId, ct);
            grants.TryGetValue(scope, out var existing);
            existing ??= [];
            List<string> added = [];
            foreach (var hash in normalized)
            {
                if (!existing.Contains(hash, StringComparer.OrdinalIgnoreCase))
                {
                    existing.Add(hash);
                    added.Add(hash);
                }
            }
            grants[scope] = existing;
            await config.SetAsync(Key(userId), grants, ct);
            return added;
        }
        finally
        {
            MutationGate.Release();
        }
    }

    /// <summary>Revoga um hash do escopo. True quando havia grant.</summary>
    public async Task<bool> RevokeAsync(
        string userId, string scope, string hash, CancellationToken ct)
    {
        await MutationGate.WaitAsync(ct);
        try
        {
            var grants = await GrantsAsync(userId, ct);
            if (!grants.TryGetValue(scope, out var existing))
            {
                return false;
            }
            var removed = existing.RemoveAll(
                h => string.Equals(h, hash, StringComparison.OrdinalIgnoreCase)) > 0;
            if (existing.Count == 0)
            {
                grants.Remove(scope);
            }
            else
            {
                grants[scope] = existing;
            }
            if (removed)
            {
                await config.SetAsync(Key(userId), grants, ct);
            }
            return removed;
        }
        finally
        {
            MutationGate.Release();
        }
    }

    /// <summary>Mapa persistido escopo → hashes.</summary>
    private async Task<Dictionary<string, List<string>>> GrantsAsync(
        string userId, CancellationToken ct)
    {
        var grants = await config.GetAsync(Key(userId),
            new Dictionary<string, List<string>>(StringComparer.Ordinal), ct);
        // Deep copy das listas: o HybridCache devolve a mesma instância
        // entre leituras; mutar uma lista rasa compartilhada poderia alterar
        // o cache antes/sem a persistência do grant.
        return grants.ToDictionary(
            pair => pair.Key,
            pair => new List<string>(pair.Value),
            StringComparer.Ordinal);
    }
}
