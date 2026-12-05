using System.Text.Json;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// <c>builtin:repo_map</c> — orientação compacta do workspace
/// (SPEC-20261128-repo-orientation-map): show/refresh/stats sobre o mapa
/// heurístico cacheado. Read-only, seguro em paralelo e permitido no plan
/// mode; nunca lê paths bloqueados pelo secret guard.
/// </summary>
public sealed class RepoMapBuiltinTool(RepoOrientationService? orientation = null)
    : IBuiltinChatTool
{
    /// <inheritdoc />
    public string Name => "repo_map";

    /// <inheritdoc />
    public string Description =>
        "Show the compact repository orientation map — op: show | refresh | stats. "
            + "Use it at the start of repo work to choose which files to read; "
            + "refresh forces re-extraction, stats returns index/cache metadata.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "op": {
              "type": "string",
              "enum": ["show", "refresh", "stats"],
              "description": "show = current map; refresh = force re-extraction; stats = metadata without the full map.",
              "default": "show"
            },
            "budget_chars": {
              "type": "integer",
              "description": "Maximum map size in characters (800-12000).",
              "default": 3600
            }
          }
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Read;

    /// <inheritdoc />
    public bool SafeInParallel => true;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var op = args.TryGetProperty("op", out var o) && o.ValueKind == JsonValueKind.String
            ? o.GetString()?.ToLowerInvariant() ?? "show"
            : "show";
        var budget = args.TryGetProperty("budget_chars", out var b)
            && b.ValueKind == JsonValueKind.Number
            && b.TryGetInt32(out var parsed)
                ? parsed
                : RepoOrientationService.DefaultBudgetChars;
        var service = orientation ?? new RepoOrientationService();
        var snapshot = service.GetSnapshot(
            context.WorkspacePath, budget, forceRefresh: op == "refresh");

        if (op == "stats")
        {
            var stats = $"repo_map: mode={snapshot.Mode}, files={snapshot.FilesScanned}, "
                + $"symbols={snapshot.Symbols}, tokens≈{snapshot.EstimatedTokens}, "
                + $"cache={snapshot.Cache}, generationMs={snapshot.GenerationMs}, truncated={snapshot.Truncated}.";
            return Task.FromResult(new BuiltinToolResult(stats, new
            {
                op,
                mode = snapshot.Mode,
                filesIndexed = snapshot.FilesScanned,
                filesExtracted = snapshot.FilesExtracted,
                symbols = snapshot.Symbols,
                estimatedTokens = snapshot.EstimatedTokens,
                cache = snapshot.Cache,
                truncated = snapshot.Truncated,
                generationMs = snapshot.GenerationMs,
            }));
        }
        if (op is not ("show" or "refresh"))
        {
            return Task.FromResult(new BuiltinToolResult(
                $"op '{op}' inválido — use show, refresh ou stats."));
        }

        return Task.FromResult(new BuiltinToolResult(snapshot.Map, new
        {
            op,
            mode = snapshot.Mode,
            filesIndexed = snapshot.FilesScanned,
            filesExtracted = snapshot.FilesExtracted,
            symbols = snapshot.Symbols,
            estimatedTokens = snapshot.EstimatedTokens,
            cache = snapshot.Cache,
            truncated = snapshot.Truncated,
            generationMs = snapshot.GenerationMs,
            map = snapshot.Map,
        }));
    }
}
