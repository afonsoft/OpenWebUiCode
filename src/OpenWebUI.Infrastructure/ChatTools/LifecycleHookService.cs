using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Sandbox;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools;

/// <summary>
/// Orquestrador dos lifecycle hooks (SPEC-20261031-lifecycle-hooks
/// RF-003..RF-008): resolve a config do workdir (cache por diretório),
/// filtra por matcher regex sobre <c>tool_name</c>, executa
/// <c>command</c>/<c>prompt</c> em ordem (primeiro <c>block</c> vence) e
/// persiste cada decisão no audit trail da run
/// (<c>hook.decision</c>).
/// </summary>
public sealed class LifecycleHookService(
    CommandHookRunner commands,
    PromptHookEvaluator prompts,
    RunEventWriter? events,
    HookTrustService trust,
    ConfigService config,
    Func<string>? homeResolver = null,
    ILogger<LifecycleHookService>? log = null)
{
    /// <summary>Seam de isolamento do HOME da conta do servidor nos testes.</summary>
    internal static Func<string> HomeResolver { get; set; } =
        () => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private readonly Func<string> _homePath = homeResolver ?? HomeResolver;

    /// <summary>Cache por workdir — reload só quando o arquivo muda.</summary>
    private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new();

    private sealed record CacheEntry(
        List<HookDefinition> Hooks, string Stamp);

    /// <summary>
    /// Fingerprint dos arquivos fonte. O conteúdo entra no stamp porque o
    /// trust é do hash semântico: editar o arquivo preservando mtime não pode
    /// deixar uma versão antiga aprovada executando como se fosse a atual.
    /// </summary>
    private static string StampOf(string? workdir, string home) =>
        string.Join('\n', SourcesOf(workdir, home).Select(path =>
        {
            try
            {
                using var stream = File.OpenRead(path);
                return path + "\0" + Convert.ToHexString(SHA256.HashData(stream));
            }
            catch (Exception ex) when (ex is FileNotFoundException
                or DirectoryNotFoundException)
            {
                return path + "\0missing";
            }
        }));

    /// <summary>Caminhos-fonte consultados (mesma ordem do loader).</summary>
    private static IEnumerable<string> SourcesOf(string? workdir, string home)
    {
        if (!string.IsNullOrWhiteSpace(workdir))
        {
            yield return Path.Combine(workdir, ".openwebui", "hooks.json");
            yield return Path.Combine(workdir, ".devin", "hooks.v1.json");
            yield return Path.Combine(workdir, ".devin", "config.json");
            yield return Path.Combine(workdir, ".claude", "settings.json");
            yield return Path.Combine(workdir, ".claude", "settings.local.json");
        }
        yield return Path.Combine(home, ".config", "openwebui", "hooks.json");
    }

    /// <summary>Hooks resolvidos para o workdir (cache com invalidação por fingerprint de conteúdo).</summary>
    public IReadOnlyList<HookDefinition> Resolve(string? workdir)
    {
        var home = _homePath();
        var key = workdir ?? "(none)";
        var stamp = StampOf(workdir, home);
        if (Cache.TryGetValue(key, out var hit) && hit.Stamp == stamp)
        {
            return hit.Hooks;
        }
        var hooks = HookConfigLoader.Load(workdir, log, home);
        Cache[key] = new CacheEntry(hooks, stamp);
        return hooks;
    }

    /// <summary>Matcher do hook bate o tool_name?</summary>
    public static bool Matches(HookDefinition hook, string? toolName) =>
        hook.Matcher is null
        || toolName is null
        || Regex.IsMatch(toolName, hook.Matcher, RegexOptions.IgnoreCase,
            TimeSpan.FromMilliseconds(500));

    /// <summary>
    /// Executa os hooks de um evento em ordem; primeiro <c>block</c>
    /// vence (demais seguem rodando? não — interrompe: "primeiro block
    /// vence"). <paramref name="toolName"/> filtra o matcher; o payload
    /// recebe <c>session_id/prompt_id/cwd/hook_event_name</c>.
    /// </summary>
    public async Task<HookOutcome> RunAsync(
        string eventName, string? workdir, ChatRun run,
        string? toolName, object? payloadExtra, CancellationToken ct)
    {
        var hooks = Resolve(workdir)
            .Where(h => string.Equals(h.Event, eventName,
                StringComparison.OrdinalIgnoreCase))
            .Where(h => Matches(h, toolName))
            .ToList();
        if (hooks.Count == 0)
        {
            return HookOutcome.ApproveNone;
        }

        var payload = BuildPayload(eventName, workdir, run, toolName, payloadExtra);
        var contexts = new List<string>();
        string? updated = null;
        var trustScope = await TryScopeAsync(run, workdir, ct);
        var sandbox = hooks.Any(h =>
            !h.Type.Equals("prompt", StringComparison.OrdinalIgnoreCase))
                ? await TryHookSandboxAsync(run, ct)
                : null;
        var home = _homePath();
        foreach (var hook in hooks)
        {
            if (!IsUserConfigHook(hook, home)
                && !await IsTrustedAsync(run, trustScope, hook, ct))
            {
                await AuditUntrustedAsync(run, eventName, hook,
                    trustScope, ct);
                continue;
            }

            var sw = Stopwatch.StartNew();
            var runsAsCommand = !hook.Type.Equals("prompt", StringComparison.OrdinalIgnoreCase);
            var outcome = runsAsCommand
                ? await commands.RunAsync(hook, payload,
                    workdir ?? Directory.GetCurrentDirectory(),
                    run.Id, run.ChatId, ct, sandbox?.Scope)
                : await prompts.EvaluateAsync(hook, payload, run, ct);
            if (runsAsCommand && sandbox is not null)
            {
                outcome = outcome with
                {
                    SandboxMode = outcome.SandboxMode ?? sandbox.Mode,
                };
            }
            sw.Stop();
            contexts.AddRange(outcome.AdditionalContexts);
            updated ??= outcome.UpdatedInput;
            await AuditAsync(run, eventName, hook, outcome, sw.Elapsed, ct);
            if (outcome.Decision is HookDecision.Block or HookDecision.Ask)
            {
                return outcome with { AdditionalContexts = contexts,
                    UpdatedInput = updated };
            }
        }
        return new HookOutcome(HookDecision.Approve, null, null,
            updated, contexts);
    }

    /// <summary>Escopo de sandbox dos hooks command da run.</summary>
    private async Task<HookSandboxResolution?> TryHookSandboxAsync(
        ChatRun run, CancellationToken ct)
    {
        try
        {
            if (!await SandboxExec.EnabledAsync(config, ct))
            {
                return new HookSandboxResolution(null, "disabled");
            }
            var sessionKey = run.Id ?? run.ChatId ?? run.UserId;
            var scope = await SandboxScope.LoadAsync(config, sessionKey, ct);
            if (scope.IsExcluded("lifecycle_hook"))
            {
                return new HookSandboxResolution(null, "excluded");
            }
            return new HookSandboxResolution(scope, "degraded");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.LogWarning(ex, "Hooks: falha ao carregar sandbox — execução direta degradada.");
            return new HookSandboxResolution(null, "degraded");
        }
    }

    private sealed record HookSandboxResolution(
        SandboxScope? Scope, string Mode);

    /// <summary>Escopo de trust da run; erro falha fechado para hooks do workspace.</summary>
    private async Task<string?> TryScopeAsync(
        ChatRun run, string? workdir, CancellationToken ct)
    {
        try
        {
            return await trust.ScopeAsync(run.UserId, run.ChatId, workdir, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.LogWarning(ex, "Hooks: falha ao resolver trust scope — hooks do workspace serão pulados.");
            return null;
        }
    }

    /// <summary>Consulta fail-closed do grant para um hook.</summary>
    private async Task<bool> IsTrustedAsync(
        ChatRun run, string? scope, HookDefinition hook, CancellationToken ct)
    {
        if (scope is null)
        {
            return false;
        }
        try
        {
            return await trust.IsTrustedAsync(run.UserId, scope,
                HookTrustService.HashOf(hook), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.LogWarning(ex, "Hooks: falha ao consultar trust — hook {Source} pulado.", hook.Source);
            return false;
        }
    }

    /// <summary>True quando a origem é o arquivo global do usuário.</summary>
    public bool IsUserConfigHook(HookDefinition hook) =>
        IsUserConfigHook(hook, _homePath());

    /// <summary>True quando a origem é exatamente o arquivo global do usuário.</summary>
    internal static bool IsUserConfigHook(HookDefinition hook, string home)
    {
        var userFile = Path.GetFullPath(
            Path.Combine(home, ".config", "openwebui", "hooks.json"));
        return string.Equals(Path.GetFullPath(hook.Source), userFile,
            StringComparison.Ordinal);
    }

    /// <summary>Payload JSON do evento nos campos do protocolo (RF-001).</summary>
    internal static JsonElement BuildPayload(
        string eventName, string? workdir, ChatRun run,
        string? toolName, object? extra)
    {
        var dict = new Dictionary<string, object?>
        {
            ["session_id"] = run.Id,
            ["prompt_id"] = run.ChatId,
            ["cwd"] = workdir,
            ["hook_event_name"] = eventName,
            ["tool_name"] = toolName,
        };
        if (extra is JsonElement je && je.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in je.EnumerateObject())
            {
                dict[p.Name] = p.Value;
            }
        }
        else if (extra is not null)
        {
            foreach (var p in extra.GetType().GetProperties())
            {
                var name = char.ToLowerInvariant(p.Name[0]) + p.Name[1..];
                dict[name] = p.GetValue(extra);
            }
        }
        return JsonSerializer.SerializeToElement(dict);
    }

    /// <summary>Auditoria de hook pulado por falta de trust — nunca executa o conteúdo.</summary>
    private async Task AuditUntrustedAsync(
        ChatRun run, string eventName, HookDefinition hook,
        string? trustScope, CancellationToken ct)
    {
        if (events is null)
        {
            return;
        }
        try
        {
            await events.AppendAsync(run.Id, "hook.decision", new
            {
                @event = eventName,
                hook = hook.Source,
                type = hook.Type,
                decision = "untrusted",
                trustHash = HookTrustService.HashOf(hook),
                trustScope,
                latencyMs = 0,
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.LogWarning(ex, "Hooks: auditoria de untrusted falhou (run {Run}).", run.Id);
        }
    }

    /// <summary>Auditoria por decisão (RF-008): evento durável na run.</summary>
    private async Task AuditAsync(
        ChatRun run, string eventName, HookDefinition hook,
        HookOutcome outcome, TimeSpan elapsed, CancellationToken ct)
    {
        if (events is null)
        {
            return;
        }
        try
        {
            await events.AppendAsync(run.Id, "hook.decision", new
            {
                @event = eventName,
                hook = hook.Source,
                type = hook.Type,
                decision = outcome.Decision.ToString().ToLowerInvariant(),
                sandboxed = outcome.Sandboxed,
                sandboxMode = outcome.SandboxMode,
                latencyMs = (int)elapsed.TotalMilliseconds,
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.LogWarning(ex, "Hooks: auditoria falhou (run {Run}).", run.Id);
        }
    }
}
