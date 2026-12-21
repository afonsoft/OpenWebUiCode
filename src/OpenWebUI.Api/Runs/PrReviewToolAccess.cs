using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Runs;

/// <summary>
/// Confinamento de tools GitHub da pipeline <c>pr-review</c>: uma run de
/// review (ou qualquer lente delegada) só pode consultar o PR que originou
/// o webhook. Isso reduz exfiltração por prompt injection para outros PRs.
/// </summary>
internal static class PrReviewToolAccess
{
    /// <summary>Valida uma call GitHub contra o PR alvo; null significa permitido/fora do escopo.</summary>
    public static string? Validate(string toolName, string? argumentsJson, int targetNumber)
    {
        var bare = PermissionRuleset.BuiltinName(toolName);
        if (bare == "delegate_task")
        {
            return HasNonEmptyString(argumentsJson, "repo")
                || HasNonEmptyString(argumentsJson, "clone_url")
                ? "Erro: a review automatizada está confinada ao repositório do webhook; delegação para outro repositório não é permitida."
                : null;
        }
        if (bare is not ("gh_pulls" or "gh_view" or "gh_diff"))
        {
            return null;
        }
        if (bare == "gh_pulls")
        {
            return $"Erro: a review automatizada está confinada ao PR alvo #{targetNumber}; gh_pulls não é permitido.";
        }
        if (!TryNumber(argumentsJson, out var number))
        {
            // Argumento inválido/ausente segue para a validação didática da própria tool.
            return null;
        }
        return number == targetNumber
            ? null
            : $"Erro: a review automatizada está confinada ao PR alvo #{targetNumber}.";
    }

    /// <summary>Resolve o número do PR alvo subindo a cadeia de delegação da run.</summary>
    public static async Task<int?> ResolveTargetNumberAsync(
        AppDbContext db, ConfigService config, ChatRun run, CancellationToken ct)
    {
        var runId = run.Id;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (!string.IsNullOrWhiteSpace(runId) && visited.Add(runId))
        {
            var meta = await config.GetAsync<string?>($"r:{runId}:prreview", null, ct);
            if (TryTargetNumber(meta, out var target))
            {
                return target;
            }
            var currentRunId = runId;
            runId = await db.ChatRuns.AsNoTracking()
                .Where(r => r.Id == currentRunId)
                .Select(r => r.ParentRunId)
                .FirstOrDefaultAsync(ct);
        }
        return null;
    }

    /// <summary>Extrai somente o número estruturado da metadata kv; metadata inválida não confina.</summary>
    private static bool TryTargetNumber(string? metadataJson, out int targetNumber)
    {
        targetNumber = 0;
        if (string.IsNullOrWhiteSpace(metadataJson))
        {
            return false;
        }
        try
        {
            using var doc = JsonDocument.Parse(metadataJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("number", out var number)
                && number.ValueKind == JsonValueKind.Number
                && number.TryGetInt32(out targetNumber)
                && targetNumber > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool HasNonEmptyString(string? argumentsJson, string property)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return false;
        }
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(property, out var element)
                && element.ValueKind == JsonValueKind.String
                && element.GetString() is { Length: > 0 };
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryNumber(string? argumentsJson, out int number)
    {
        number = 0;
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return false;
        }
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("number", out var element)
                && element.ValueKind == JsonValueKind.Number
                && element.TryGetInt32(out number)
                && number > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
