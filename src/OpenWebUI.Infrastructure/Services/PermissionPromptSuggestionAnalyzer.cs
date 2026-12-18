using System.Text.Json;
using System.Text.RegularExpressions;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>Evento durável de decisão de aprovação em payload JSON.</summary>
/// <param name="PayloadJson">Payload estrutural persistido em ChatRunEvents.</param>
/// <param name="CreatedAt">Timestamp autoritativo do evento, em epoch seconds.</param>
public sealed record PermissionPromptDecisionEvent(string PayloadJson, long CreatedAt);

/// <summary>
/// Analisador determinístico de decisões manuais repetidas
/// (SPEC-20261218-fewer-permission-prompts RF-002/RF-003). A v1 é
/// intencionalmente conservadora: nunca sugere shell/exec, wildcard amplo,
/// path raiz/traversal, perguntas ou qualquer shape fora dos formatos já
/// gerados por <see cref="PermissionRuleset.ArgPattern"/>.
/// </summary>
public static class PermissionPromptSuggestionAnalyzer
{
    /// <summary>Limiar mínimo de aprovações manuais repetidas.</summary>
    private const int MinimumApprovals = 3;

    private sealed record Decision(
        string Tool,
        string ArgPattern,
        string Action,
        string Resource,
        string? Workdir,
        long CreatedAt);

    /// <summary>Agrupa decisões elegíveis e devolve sugestões ordenadas.</summary>
    public static IReadOnlyList<PermissionPromptSuggestion> Analyze(
        IEnumerable<PermissionPromptDecisionEvent> events,
        IReadOnlyCollection<UserPermissionRule> userRules,
        IReadOnlyCollection<SavedApproval> savedApprovals,
        int limit)
    {
        var groups = new Dictionary<string, Aggregate>(StringComparer.Ordinal);
        foreach (var item in events)
        {
            var decision = Parse(item);
            if (decision is null
                || !IsEligible(decision)
                || CoveredByRule(decision, userRules)
                || CoveredBySavedApproval(decision, savedApprovals))
            {
                continue;
            }

            var key = decision.Action + "\n" + decision.Resource;
            if (!groups.TryGetValue(key, out var aggregate))
            {
                aggregate = new Aggregate(decision);
                groups[key] = aggregate;
            }
            aggregate.Add(decision);
        }

        return groups.Values
            .Where(g => g.Count >= MinimumApprovals)
            .OrderByDescending(g => g.Count)
            .ThenByDescending(g => g.LastSeenAt)
            .Take(limit)
            .Select(g => new PermissionPromptSuggestion(
                g.First.Action,
                g.First.Resource,
                "allow",
                g.First.Tool,
                g.First.ArgPattern,
                g.Count,
                g.Workdirs.Count,
                g.FirstSeenAt,
                g.LastSeenAt))
            .ToList();
    }

    /// <summary>Indica se o payload é JSON válido de uma decisão aprovada.</summary>
    internal static bool IsApprovedDecisionPayload(string payloadJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("approved", out var approved)
                && approved.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static Decision? Parse(PermissionPromptDecisionEvent item)
    {
        try
        {
            using var doc = JsonDocument.Parse(item.PayloadJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("approved", out var approved)
                || approved.ValueKind != JsonValueKind.True)
            {
                return null;
            }
            var tool = StringOf(root, "tool");
            var argPattern = StringOf(root, "argPattern");
            var action = StringOf(root, "action");
            var resource = StringOf(root, "resource");
            if (string.IsNullOrWhiteSpace(tool)
                || string.IsNullOrWhiteSpace(argPattern)
                || string.IsNullOrWhiteSpace(action)
                || string.IsNullOrWhiteSpace(resource))
            {
                return null;
            }
            return new Decision(tool, argPattern, action, resource,
                StringOf(root, "workdir"), item.CreatedAt);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? StringOf(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool IsEligible(Decision decision)
    {
        if (!string.Equals(decision.Action,
                PermissionRuleEvaluator.ActionOf(decision.Tool), StringComparison.Ordinal)
            || !string.Equals(decision.Resource,
                $"{decision.Tool}:{decision.ArgPattern}", StringComparison.Ordinal))
        {
            return false;
        }

        return decision.Tool switch
        {
            "file_write" or "file_edit" => IsNarrowWrite(decision.ArgPattern),
            "fetch_url" => IsHostFetch(decision.ArgPattern),
            "delegate_task" => IsSimpleAgent(decision.ArgPattern),
            _ => false,
        };
    }

    private static bool IsNarrowWrite(string pattern)
    {
        const string prefix = "write:";
        const string suffix = "/**";
        if (!pattern.StartsWith(prefix, StringComparison.Ordinal)
            || !pattern.EndsWith(suffix, StringComparison.Ordinal))
        {
            return false;
        }
        var directory = pattern[prefix.Length..^suffix.Length];
        return directory.Length > 0
            && directory is not ("." or "/" or "\\" or "**")
            && !directory.StartsWith('/')
            && !(directory.Length > 1 && char.IsAsciiLetter(directory[0]) && directory[1] == ':')
            && !directory.Contains("//", StringComparison.Ordinal)
            && !directory.Contains('\\')
            && !directory.Any(c => c is '*' or '?' or '[' or ']' or '{' or '}')
            && !directory.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Any(segment => segment is ".." or "*");
    }

    private static bool IsHostFetch(string pattern)
    {
        const string prefix = "fetch:";
        const string suffix = "/**";
        if (!pattern.StartsWith(prefix, StringComparison.Ordinal)
            || !pattern.EndsWith(suffix, StringComparison.Ordinal))
        {
            return false;
        }
        var origin = pattern[prefix.Length..^suffix.Length];
        return Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https"
            && !string.IsNullOrWhiteSpace(uri.Host)
            && string.IsNullOrEmpty(uri.UserInfo)
            && uri.AbsolutePath is "" or "/"
            && string.IsNullOrEmpty(uri.Query)
            && string.IsNullOrEmpty(uri.Fragment);
    }

    private static bool IsSimpleAgent(string pattern)
    {
        const string prefix = "agent:";
        if (!pattern.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }
        var agent = pattern[prefix.Length..];
        return agent.Length is > 0 and <= 128
            && agent.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
    }

    private static bool CoveredByRule(
        Decision decision, IReadOnlyCollection<UserPermissionRule> rules) =>
        rules.Any(rule =>
            string.Equals(rule.Action, decision.Action, StringComparison.OrdinalIgnoreCase)
            && (string.Equals(rule.Effect, "allow", StringComparison.OrdinalIgnoreCase)
                || string.Equals(rule.Effect, "deny", StringComparison.OrdinalIgnoreCase))
            && ResourceAliases(decision).Any(candidate =>
                GlobMatches(
                    PermissionRuleset.NormalizeWriteResourcePattern(
                        CanonicalBuiltinForm(rule.Resource)),
                    PermissionRuleset.NormalizeWriteResourcePattern(candidate))));

    private static bool CoveredBySavedApproval(
        Decision decision, IReadOnlyCollection<SavedApproval> savedApprovals) =>
        savedApprovals.Any(saved =>
            string.Equals(PermissionRuleset.BuiltinName(saved.Tool),
                decision.Tool, StringComparison.Ordinal)
            && (string.Equals(saved.Decision, "allow", StringComparison.OrdinalIgnoreCase)
                || string.Equals(saved.Decision, "deny", StringComparison.OrdinalIgnoreCase))
            && PermissionRuleset.ArgPatternAliases(decision.ArgPattern).Any(candidate =>
                GlobMatches(
                    PermissionRuleset.NormalizeWriteArgPattern(saved.ArgPattern),
                    PermissionRuleset.NormalizeWriteArgPattern(candidate))));

    private static IEnumerable<string> ResourceAliases(Decision decision) =>
        PermissionRuleset.ArgPatternAliases(decision.ArgPattern)
            .Select(pattern => $"{decision.Tool}:{pattern}");

    private static string CanonicalBuiltinForm(string value)
    {
        if (value.StartsWith(BuiltinToolRegistry.IdPrefix,
                StringComparison.OrdinalIgnoreCase))
        {
            return value[BuiltinToolRegistry.IdPrefix.Length..];
        }
        return value.StartsWith(BuiltinToolRegistry.SpecPrefix,
            StringComparison.OrdinalIgnoreCase)
            ? value[BuiltinToolRegistry.SpecPrefix.Length..]
            : value;
    }

    private static bool GlobMatches(string pattern, string candidate)
    {
        try
        {
            return pattern == "*"
                || WorkspaceFiles.GlobToRegex(pattern).IsMatch(candidate);
        }
        catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private sealed class Aggregate(Decision first)
    {
        public Decision First { get; } = first;
        public int Count { get; private set; }
        public long FirstSeenAt { get; private set; } = first.CreatedAt;
        public long LastSeenAt { get; private set; } = first.CreatedAt;
        public HashSet<string> Workdirs { get; } = new(StringComparer.Ordinal);

        public void Add(Decision decision)
        {
            Count++;
            FirstSeenAt = Math.Min(FirstSeenAt, decision.CreatedAt);
            LastSeenAt = Math.Max(LastSeenAt, decision.CreatedAt);
            if (!string.IsNullOrWhiteSpace(decision.Workdir))
            {
                Workdirs.Add(decision.Workdir);
            }
        }
    }
}
