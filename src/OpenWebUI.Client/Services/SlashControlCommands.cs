using System.Globalization;
using System.Text;
using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Client.Services;

/// <summary>
/// Registry e formatadores puros do slash control-plane
/// (SPEC-20261218-slash-control-plane): comandos locais/read-only de
/// transparência, nunca expandidos como prompt nem enviados ao modelo.
/// </summary>
public static class SlashControlCommands
{
    private const string ControlSource = "control";

    /// <summary>Comandos de transparência locais da v1.</summary>
    public static IReadOnlyList<SlashItem> Items { get; } =
    [
        new("help", "chat.cmd_slash_help", ControlSource),
        new("context", "chat.cmd_slash_context", ControlSource),
        new("usage", "chat.cmd_slash_usage", ControlSource),
        new("model", "chat.cmd_slash_model", ControlSource),
        new("mode", "chat.cmd_slash_mode", ControlSource),
        new("permissions", "chat.cmd_slash_permissions", ControlSource),
        new("hooks", "chat.cmd_slash_hooks", ControlSource),
        new("tasks", "chat.cmd_slash_tasks", ControlSource),
        new("diff", "chat.cmd_slash_diff", ControlSource),
        new("rewind", "chat.cmd_slash_rewind", ControlSource),
        new("fewer-permission-prompts", "chat.cmd_slash_fewer_permission_prompts", ControlSource),
    ];

    /// <summary>Nomes aceitos pelo executor local.</summary>
    private static bool IsControlCommand(string command) =>
        Items.Any(i => string.Equals(i.Command, command, StringComparison.OrdinalIgnoreCase));

    /// <summary>Extrai o comando quando o texto começa exatamente por ele.</summary>
    public static string? ParseCommand(string input)
    {
        var text = input.TrimStart();
        if (!text.StartsWith('/') || text.Length == 1)
        {
            return null;
        }
        var end = 1;
        while (end < text.Length && !char.IsWhiteSpace(text[end]))
        {
            end++;
        }
        var token = text[1..end];
        return IsControlCommand(token) ? token.ToLowerInvariant() : null;
    }

    /// <summary>Ajuda dos builtins de slash, gerada do mesmo registry da UI.</summary>
    public static string HelpMarkdown(
        IEnumerable<SlashItem> items, Func<string, string> localize)
    {
        var sb = new StringBuilder();
        sb.Append("## ").AppendLine(localize("chat.slash_help_title"));
        sb.AppendLine();
        sb.Append("| ").Append(localize("chat.slash_command"))
            .Append(" | ").Append(localize("chat.slash_description")).AppendLine(" |");
        sb.AppendLine("| --- | --- |");
        foreach (var item in items.DistinctBy(
                     i => i.Command, StringComparer.OrdinalIgnoreCase))
        {
            sb.Append("| `/").Append(Md(item.Command)).Append("` | ")
                .Append(Md(localize(item.Title))).AppendLine(" |");
        }
        return sb.ToString();
    }

    /// <summary>Estado local do composer/chat para /context, /model e /mode.</summary>
    public sealed record LocalState(
        string? ChatId, string? ChatTitle, string? Model, string AgentMode,
        string ApprovalPreset, int MessageCount, string? ActiveRunId,
        string? ActiveRunStatus, bool Playground,
        string? Repo = null, string? RepoBranch = null);

    public static string FormatContext(LocalState state, Func<string, string> localize)
    {
        var sb = Title("chat.slash_context_title", localize);
        Line(sb, localize("chat.slash_label_chat"), state.ChatTitle ?? state.ChatId ?? Empty(localize));
        Line(sb, localize("chat.slash_label_model"), state.Model ?? Empty(localize));
        if (state.Repo is not null)
        {
            Line(sb, localize("chat.slash_label_repo"),
                state.RepoBranch is null ? state.Repo : $"{state.Repo}@{state.RepoBranch}");
        }
        Line(sb, localize("chat.slash_label_mode"), state.AgentMode);
        Line(sb, localize("chat.slash_label_preset"), state.ApprovalPreset);
        Line(sb, localize("chat.slash_label_messages"), state.MessageCount.ToString(CultureInfo.InvariantCulture));
        Line(sb, localize("chat.slash_label_run"), state.ActiveRunId is null
            ? Empty(localize)
            : $"{state.ActiveRunId} ({state.ActiveRunStatus ?? "unknown"})");
        if (state.Playground)
        {
            sb.AppendLine().Append('_').Append(localize("chat.slash_playground_note")).AppendLine("_");
        }
        return sb.ToString();
    }

    public static string FormatUsage(
        ChatUsageResponse? chatUsage, MyUsageResponse? monthly,
        Func<string, string> localize)
    {
        var sb = Title("chat.slash_usage_title", localize);
        if (monthly is not null)
        {
            sb.Append("### ").AppendLine(localize("chat.slash_usage_month"));
            Line(sb, localize("chat.slash_label_month"), monthly.Month);
            Line(sb, localize("chat.slash_label_runs"), monthly.Runs.ToString(CultureInfo.InvariantCulture));
            Line(sb, localize("chat.slash_label_prompt_tokens"), monthly.PromptTokens.ToString("N0", CultureInfo.CurrentCulture));
            Line(sb, localize("chat.slash_label_completion_tokens"), monthly.CompletionTokens.ToString("N0", CultureInfo.CurrentCulture));
            Line(sb, localize("chat.slash_label_cost"), Usd(monthly.CostUsd));
            if (monthly.Cap is not null)
            {
                Line(sb, localize("chat.slash_label_cap"),
                    $"{Usd(monthly.Cap.UsdPerMonth)} — {monthly.Cap.UsedPct.ToString("0.#", CultureInfo.InvariantCulture)}%");
            }
        }
        if (chatUsage is not null)
        {
            sb.AppendLine().Append("### ").AppendLine(localize("chat.slash_usage_chat"));
            Line(sb, localize("chat.slash_label_runs"), chatUsage.Totals.Runs.ToString(CultureInfo.InvariantCulture));
            var totalTokens = chatUsage.Totals.PromptTokens
                + chatUsage.Totals.CompletionTokens + chatUsage.Totals.ReasoningTokens;
            Line(sb, localize("chat.slash_label_total_tokens"), totalTokens.ToString("N0", CultureInfo.CurrentCulture));
            Line(sb, localize("chat.slash_label_cost"), Usd(chatUsage.Totals.CostUsd));
            if (chatUsage.Models.Count > 0)
            {
                sb.AppendLine();
                sb.Append("| ").Append(localize("chat.slash_label_model"))
                    .Append(" | ").Append(localize("chat.slash_label_tokens"))
                    .Append(" | ").Append(localize("chat.slash_label_cost")).AppendLine(" |");
                sb.AppendLine("| --- | ---: | ---: |");
                foreach (var row in chatUsage.Models.Take(10))
                {
                    sb.Append("| `").Append(Md(row.ModelId)).Append("` | ")
                        .Append(row.Tokens.ToString("N0", CultureInfo.CurrentCulture)).Append(" | ")
                        .Append(Usd(row.CostUsd)).AppendLine(" |");
                }
            }
        }
        if (monthly is null && chatUsage is null)
        {
            sb.AppendLine(localize("chat.slash_usage_empty"));
        }
        return sb.ToString();
    }

    public static string FormatModel(LocalState state, Func<string, string> localize)
    {
        var sb = Title("chat.slash_model_title", localize);
        Line(sb, localize("chat.slash_label_model"), state.Model ?? Empty(localize));
        if (FusionModelRef.TryParse(state.Model, out var leader, out var sidekick))
        {
            Line(sb, localize("chat.slash_label_leader"), leader);
            Line(sb, localize("chat.slash_label_sidekick"), sidekick);
        }
        sb.AppendLine().Append('_').Append(localize("chat.slash_readonly_note")).AppendLine("_");
        return sb.ToString();
    }

    public static string FormatMode(LocalState state, Func<string, string> localize)
    {
        var sb = Title("chat.slash_mode_title", localize);
        Line(sb, localize("chat.slash_label_mode"), state.AgentMode);
        Line(sb, localize("chat.slash_label_preset"), state.ApprovalPreset);
        sb.AppendLine().Append('_').Append(localize("chat.slash_readonly_note")).AppendLine("_");
        return sb.ToString();
    }

    public static string FormatPermissions(
        IReadOnlyList<PermissionRuleResponse> rules,
        IReadOnlyList<SavedApprovalResponse> approvals,
        Func<string, string> localize)
    {
        var sb = Title("chat.slash_permissions_title", localize);
        sb.Append("### ").AppendLine(localize("chat.slash_permissions_rules"));
        if (rules.Count == 0)
        {
            sb.AppendLine(localize("chat.slash_permissions_no_rules"));
        }
        else
        {
            foreach (var rule in rules.OrderBy(r => r.Position).Take(20))
            {
                sb.Append("- `").Append(Md(rule.Action)).Append("` `")
                    .Append(Md(rule.Resource)).Append("` → **")
                    .Append(Md(rule.Effect)).AppendLine("**");
            }
        }
        sb.AppendLine().Append("### ").AppendLine(localize("chat.slash_permissions_approvals"));
        if (approvals.Count == 0)
        {
            sb.AppendLine(localize("chat.slash_permissions_no_approvals"));
        }
        else
        {
            foreach (var approval in approvals.Take(20))
            {
                sb.Append("- `").Append(Md(approval.Tool)).Append("` `")
                    .Append(Md(Cell(approval.ArgPattern, 72))).Append("` — ")
                    .Append(Md(approval.Decision)).AppendLine();
            }
        }
        return sb.ToString();
    }

    public static string FormatHooks(
        IReadOnlyList<WorkspaceRepoHookResponse> hooks,
        Func<string, string> localize)
    {
        var sb = Title("chat.slash_hooks_title", localize);
        if (hooks.Count == 0)
        {
            sb.AppendLine(localize("chat.slash_hooks_empty"));
            return sb.ToString();
        }
        sb.Append("| ").Append(localize("chat.slash_label_event"))
            .Append(" | ").Append(localize("chat.slash_label_type"))
            .Append(" | ").Append(localize("chat.slash_label_trusted"))
            .Append(" | ").Append(localize("chat.slash_label_hook")).AppendLine(" |");
        sb.AppendLine("| --- | --- | --- | --- |");
        foreach (var hook in hooks.Take(20))
        {
            var trust = hook.UserConfig
                ? localize("chat.slash_trust_user_config")
                : hook.Trusted ? localize("chat.slash_trust_yes") : localize("chat.slash_trust_no");
            var eventCell = hook.Matcher is null
                ? hook.Event
                : $"{hook.Event} · {hook.Matcher}";
            sb.Append("| `").Append(Md(eventCell)).Append("` | `")
                .Append(Md(hook.Type)).Append(" · ").Append(hook.TimeoutSeconds).Append("s` | ").Append(trust)
                .Append(" | `").Append(Md(Cell(hook.Command))).Append("`")
                .Append("<br>`").Append(Md(hook.TrustHash[..Math.Min(12, hook.TrustHash.Length)]))
                .Append("` — ").Append(Md(hook.TrustScope))
                .Append(" — ").Append(Md(Cell(hook.Source, 72))).AppendLine(" |");
        }
        if (hooks.Count > 20)
        {
            sb.AppendLine().Append(localize("chat.slash_truncated"))
                .Append(' ').Append(hooks.Count - 20).AppendLine();
        }
        return sb.ToString();
    }

    public static string FormatTasks(
        IReadOnlyList<ChatTaskListEntry> entries,
        Func<string, string> localize)
    {
        var sb = Title("chat.slash_tasks_title", localize);
        if (entries.Count == 0)
        {
            sb.AppendLine(localize("chat.slash_tasks_empty"));
            return sb.ToString();
        }
        foreach (var entry in entries.Take(5))
        {
            sb.Append("### ").Append(Md(entry.ChatTitle ?? entry.ChatId))
                .Append(" — `").Append(Md(entry.RunStatus)).AppendLine("`");
            foreach (var item in entry.Items.Take(8))
            {
                sb.Append("- [").Append(item.Status == "completed" ? 'x' : ' ')
                    .Append("] ").Append(Md(Cell(item.Content, 120))).AppendLine();
            }
        }
        return sb.ToString();
    }

    public static string FormatDiff(
        WorkspaceGitResponse diff, string runId,
        Func<string, string> localize)
    {
        var sb = Title("chat.slash_diff_title", localize);
        if (!diff.Git)
        {
            sb.AppendLine(localize("chat.slash_diff_not_git"));
            return sb.ToString();
        }
        Line(sb, localize("chat.slash_label_run"), runId);
        Line(sb, localize("chat.slash_label_branch"), diff.Branch ?? Empty(localize));
        Line(sb, localize("chat.slash_label_base"), diff.BaseRef ?? Empty(localize));
        Line(sb, localize("chat.slash_label_changes"), $"+{diff.Added}/−{diff.Removed}");
        sb.AppendLine().Append("| ").Append(localize("chat.slash_label_file"))
            .Append(" | ").Append(localize("chat.slash_label_changes")).AppendLine(" |");
        sb.AppendLine("| --- | ---: |");
        foreach (var file in diff.Files.Take(20))
        {
            sb.Append("| `").Append(Md(file.Path)).Append("` | +")
                .Append(file.Added).Append("/−").Append(file.Removed).AppendLine(" |");
        }
        if (diff.DiffTruncated)
        {
            sb.AppendLine().Append('_').Append(localize("chat.slash_diff_truncated")).AppendLine("_");
        }
        return sb.ToString();
    }

    /// <summary>Renderiza sugestões read-only de regras estreitas de permissão.</summary>
    public static string FormatPermissionPromptSuggestions(
        PermissionPromptSuggestionsResponse response,
        Func<string, string> localize)
    {
        var sb = Title("chat.slash_perm_suggestions_title", localize);
        Line(sb, localize("chat.slash_perm_suggestions_window"),
            response.Days.ToString(CultureInfo.InvariantCulture));
        Line(sb, localize("chat.slash_perm_suggestions_inspected"),
            response.InspectedDecisions.ToString(CultureInfo.InvariantCulture));
        if (response.Suggestions.Count == 0)
        {
            sb.AppendLine().AppendLine(localize("chat.slash_perm_suggestions_empty"));
            return sb.ToString();
        }

        foreach (var suggestion in response.Suggestions)
        {
            sb.AppendLine().Append("### `").Append(Md(suggestion.Effect))
                .Append("` `").Append(Md(suggestion.Action)).Append("` `")
                .Append(Md(suggestion.Resource)).AppendLine("`");
            Line(sb, localize("chat.slash_perm_suggestions_pattern"),
                $"{suggestion.Tool} · {suggestion.ArgPattern}");
            Line(sb, localize("chat.slash_perm_suggestions_evidence"),
                $"{suggestion.ApprovalCount} · {suggestion.DistinctWorkdirs}");
            Line(sb, localize("chat.slash_perm_suggestions_seen"),
                $"{Utc(suggestion.FirstSeenAt)} — {Utc(suggestion.LastSeenAt)}");
        }
        sb.AppendLine().Append('_')
            .Append(localize("chat.slash_perm_suggestions_readonly")).AppendLine("_");
        return sb.ToString();
    }

    public static string FormatRewind(
        IReadOnlyList<WorkspaceCheckpointItem> checkpoints,
        Func<string, string> localize)
    {
        var sb = Title("chat.slash_rewind_title", localize);
        if (checkpoints.Count == 0)
        {
            sb.AppendLine(localize("chat.slash_rewind_empty"));
            return sb.ToString();
        }
        foreach (var checkpoint in checkpoints.Take(20))
        {
            sb.Append("- `").Append(Md(checkpoint.Hash)).Append("` — ")
                .Append(localize("chat.slash_label_turn")).Append(' ')
                .Append(checkpoint.Turn).Append(" — ")
                .Append(DateTimeOffset.FromUnixTimeSeconds(checkpoint.CreatedAt)
                    .UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))
                .AppendLine(" UTC");
        }
        sb.AppendLine().Append('_').Append(localize("chat.slash_rewind_readonly")).AppendLine("_");
        return sb.ToString();
    }

    /// <summary>Trunca texto potencialmente hostil/grande para uma linha curta.</summary>
    private static string Cell(string? value, int max = 96)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "—";
        }
        var flat = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flat.Length <= max ? flat : flat[..Math.Max(0, max - 1)] + "…";
    }

    private static StringBuilder Title(string key, Func<string, string> localize)
    {
        var sb = new StringBuilder();
        sb.Append("## ").AppendLine(localize(key)).AppendLine();
        return sb;
    }

    private static void Line(StringBuilder sb, string label, string value) =>
        sb.Append("- **").Append(Md(label)).Append(":** ")
            .Append(Md(value)).AppendLine();

    private static string Empty(Func<string, string> localize) =>
        localize("chat.slash_none");

    private static string Usd(double value) =>
        "$" + value.ToString("0.######", CultureInfo.InvariantCulture);

    private static string Utc(long epochSeconds) =>
        DateTimeOffset.FromUnixTimeSeconds(epochSeconds)
            .UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    private static string Md(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("`", "\\`", StringComparison.Ordinal)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);
}
