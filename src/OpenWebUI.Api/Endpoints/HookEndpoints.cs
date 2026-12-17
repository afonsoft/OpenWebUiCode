using System.Text.Json;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Endpoints;

/// <summary>
/// Lifecycle hooks do workspace (SPEC-20261031-lifecycle-hooks RF-007):
/// lista os hooks resolvidos (repo + usuário) e grava o arquivo nativo
/// <c>.openwebui/hooks.json</c> do repo (admin). <c>POST …/hooks/test</c>
/// roda um hook command com payload fornecido (dry-run).
/// </summary>
public static class HookEndpoints
{
    /// <summary>Mapeia as rotas dentro do grupo workspace/repo.</summary>
    public static void MapHookEndpoints(this IEndpointRouteBuilder app)
    {
        var repo = app.MapGroup("/api/v1/workspace/repo").RequireAuthorization();
        repo.MapGet("/hooks", ListAsync);
        repo.MapPut("/hooks", PutAsync);
        repo.MapPost("/hooks/trust", TrustAsync);
        repo.MapDelete("/hooks/trust/{hash}", RevokeAsync);
        repo.MapPost("/hooks/test", TestAsync);
    }

    /// <summary><c>GET …/hooks</c> — hooks resolvidos; configuração do servidor só para admin.</summary>
    private static async Task<IResult> ListAsync(
        string? chatId, HttpContext http, AppDbContext db,
        WorkspaceRepoService repos, LifecycleHookService service,
        HookTrustService trust, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        var workdir = await repos.ResolveWorkdirAsync(user.Id, chatId, ct);
        var scope = await trust.ScopeAsync(user.Id, chatId, workdir, ct);
        var trusted = await trust.TrustedHashesAsync(user.Id, scope, ct);
        var isAdmin = user.Role == "admin";
        var hooks = service.Resolve(workdir)
            // Hooks da conta do servidor podem carregar paths internos,
            // endpoints ou segredos embutidos pelo operador. Eles executam
            // para todas as contas, mas só admins podem inspecioná-los.
            .Where(h => isAdmin || !service.IsUserConfigHook(h))
            .Select(h =>
            {
                var hash = HookTrustService.HashOf(h);
                var userConfig = service.IsUserConfigHook(h);
                return new
                {
                    h.Event,
                    h.Matcher,
                    h.Type,
                    h.Command,
                    h.TimeoutSeconds,
                    h.Source,
                    TrustHash = hash,
                    Trusted = userConfig || trusted.Contains(hash),
                    TrustScope = scope,
                    UserConfig = userConfig,
                };
            })
            .ToList();
        return Results.Ok(hooks);
    }

    /// <summary><c>PUT …/hooks</c> — grava .openwebui/hooks.json (admin).</summary>
    private static async Task<IResult> PutAsync(
        string? chatId, JsonElement body, HttpContext http,
        AppDbContext db, WorkspaceRepoService repos,
        LifecycleHookService service, HookTrustService trust,
        CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        if (user.Role != "admin")
        {
            return Results.Forbid();
        }
        var workdir = await repos.ResolveWorkdirAsync(user.Id, chatId, ct);
        var dir = Path.Combine(workdir, ".openwebui");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "hooks.json");
        await File.WriteAllTextAsync(file, body.GetRawText(), ct);

        // A escrita admin do arquivo nativo já é uma aprovação explícita:
        // sem isso o próprio fluxo de configuração criaria hooks mortos até
        // um segundo POST. Hooks vindos das outras fontes seguem exigindo
        // trust separado.
        var scope = await trust.ScopeAsync(user.Id, chatId, workdir, ct);
        var native = Path.GetFullPath(file);
        var resolved = service.Resolve(workdir).ToList();
        var hashes = resolved
            .Where(h => string.Equals(Path.GetFullPath(h.Source), native,
                StringComparison.Ordinal))
            .Select(HookTrustService.HashOf)
            .ToList();
        await trust.ApproveAsync(user.Id, scope, hashes, ct);
        return Results.Ok(new
        {
            written = ".openwebui/hooks.json",
            hooks = resolved.Count,
            trusted = hashes.Count,
        });
    }

    /// <summary><c>POST …/hooks/trust</c> — aprova hashes atualmente resolvidos.</summary>
    private static async Task<IResult> TrustAsync(
        string? chatId, JsonElement body, HttpContext http,
        AppDbContext db, WorkspaceRepoService repos,
        LifecycleHookService service, HookTrustService trust,
        CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        if (!body.TryGetProperty("hashes", out var raw)
            || raw.ValueKind != JsonValueKind.Array)
        {
            return Results.BadRequest(new { detail = "hashes é obrigatório." });
        }
        var elements = raw.EnumerateArray().ToList();
        if (elements.Count == 0
            || elements.Any(h => h.ValueKind != JsonValueKind.String))
        {
            return Results.BadRequest(new { detail = "hashes deve conter SHA-256 hex." });
        }
        var hashes = elements.Select(h => h.GetString()!).ToList();
        if (hashes.Any(h => !HookTrustService.IsValidHash(h)))
        {
            return Results.BadRequest(new { detail = "hashes deve conter SHA-256 hex." });
        }

        var workdir = await repos.ResolveWorkdirAsync(user.Id, chatId, ct);
        var resolvedHashes = service.Resolve(workdir)
            .Where(h => !service.IsUserConfigHook(h))
            .Select(HookTrustService.HashOf)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var normalized = hashes.Select(h => h.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
        if (normalized.Any(h => !resolvedHashes.Contains(h)))
        {
            return Results.NotFound(new { detail = "Hash não pertence aos hooks resolvidos." });
        }

        var scope = await trust.ScopeAsync(user.Id, chatId, workdir, ct);
        var added = await trust.ApproveAsync(user.Id, scope, normalized, ct);
        return Results.Ok(new
        {
            scope,
            approved = added.Count,
            trusted = normalized,
        });
    }

    /// <summary><c>DELETE …/hooks/trust/{hash}</c> — revoga um hash do escopo.</summary>
    private static async Task<IResult> RevokeAsync(
        string hash, string? chatId, HttpContext http,
        AppDbContext db, WorkspaceRepoService repos,
        HookTrustService trust, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        if (!HookTrustService.IsValidHash(hash))
        {
            return Results.BadRequest(new { detail = "hash deve ser SHA-256 hex." });
        }
        var workdir = await repos.ResolveWorkdirAsync(user.Id, chatId, ct);
        var scope = await trust.ScopeAsync(user.Id, chatId, workdir, ct);
        var revoked = await trust.RevokeAsync(user.Id, scope, hash, ct);
        if (!revoked)
        {
            return Results.NotFound(new { detail = "Hash não possui grant neste escopo." });
        }
        return Results.Ok(new { scope, revoked });
    }

    /// <summary><c>POST …/hooks/test</c> — dry-run de um hook command.</summary>
    private static async Task<IResult> TestAsync(
        JsonElement body, HttpContext http, AppDbContext db,
        WorkspaceRepoService repos, CommandHookRunner runner,
        CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        if (user.Role != "admin")
        {
            return Results.Forbid();
        }
        var command = body.TryGetProperty("command", out var c)
            && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        if (string.IsNullOrWhiteSpace(command))
        {
            return Results.BadRequest(new { detail = "command é obrigatório." });
        }
        var workdir = await repos.ResolveWorkdirAsync(
            user.Id, body.TryGetProperty("chatId", out var ch)
                && ch.ValueKind == JsonValueKind.String
                    ? ch.GetString() : null, ct);
        var hook = new HookDefinition(
            body.TryGetProperty("event", out var e)
                && e.ValueKind == JsonValueKind.String
                    ? e.GetString()! : "PreToolUse",
            null, "command", command,
            body.TryGetProperty("timeout", out var t)
                && t.ValueKind == JsonValueKind.Number
                && t.TryGetInt32(out var n) ? n : 60, "test");
        var payload = body.TryGetProperty("payload", out var p)
            ? p : JsonSerializer.SerializeToElement(new { });
        var raw = await runner.ExecAsync(hook, payload,
            workdir, null, null, ct);
        return Results.Ok(new
        {
            exitCode = raw.ExitCode,
            stdout = raw.Stdout,
            stderr = raw.Stderr,
            timedOut = raw.TimedOut,
        });
    }
}
