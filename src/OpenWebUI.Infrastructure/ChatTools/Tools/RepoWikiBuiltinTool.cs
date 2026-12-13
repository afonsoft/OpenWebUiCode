using System.Text;
using System.Text.Json;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>Tool interna para consultar e alimentar a wiki organizacional do repo bound.</summary>
public sealed class RepoWikiBuiltinTool(
    RepoWikiService wiki,
    WorkspaceRepoService repos,
    RepoWikiFeatureService? features = null) : IBuiltinChatTool
{
    /// <inheritdoc />
    public string Name => "repo_wiki";

    /// <inheritdoc />
    public string Description =>
        "Search, read, suggest, or refresh the organization wiki for the repository "
        + "bound to this chat. Suggestions stay pending until an admin approves them.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "action": {
              "type": "string",
              "enum": ["search", "read", "suggest", "refresh"],
              "description": "Operation to run."
            },
            "query": { "type": "string", "description": "Lexical search query for search." },
            "slug": { "type": "string", "description": "Page slug for read/suggest." },
            "title": { "type": "string" },
            "kind": { "type": "string", "enum": ["overview", "architecture", "operations", "conventions", "decisions", "pitfalls", "runbook", "reference"] },
            "summary": { "type": "string" },
            "content": { "type": "string" },
            "rationale": { "type": "string" },
            "sources": { "type": "array", "items": { "type": "string" } }
          },
          "required": ["action"]
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Write;

    /// <inheritdoc />
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var action = ReadString(args, "action")?.ToLowerInvariant();
        if (action is not ("search" or "read" or "suggest" or "refresh"))
        {
            return new BuiltinToolResult("Action inválida — use search, read, suggest ou refresh.");
        }
        var binding = await repos.ResolveEffectiveBindingAsync(context.UserId, context.ChatId, ct);
        if (binding is null)
        {
            return new BuiltinToolResult(
                "Este chat não tem repo vinculado — vincule um repositório antes de usar repo_wiki.");
        }
        if (features is not null && !await features.EnabledAsync(ct))
        {
            return new BuiltinToolResult("Repo wiki está desabilitada neste ambiente.");
        }
        if (!binding.IsRepoVerified)
        {
            return new BuiltinToolResult(
                "Repo vinculado não verificado — vincule o repositório novamente pela interface antes de usar a wiki organizacional.");
        }
        var repo = RepoWikiValidation.NormalizeRepoSlug(binding.Repo);
        if (repo is null)
        {
            return new BuiltinToolResult("Repo vinculado inválido para a wiki — use owner/repo.");
        }

        return action switch
        {
            "search" => await SearchAsync(repo, args, ct),
            "read" => await ReadAsync(repo, args, ct),
            "suggest" => await SuggestAsync(repo, args, context, ct),
            _ => await RefreshAsync(repo, context, ct),
        };
    }

    private async Task<BuiltinToolResult> SearchAsync(
        string repo, JsonElement args, CancellationToken ct)
    {
        var query = ReadString(args, "query") ?? string.Empty;
        var results = await wiki.SearchAsync(repo, query, 3, 1800, ct);
        if (results.Count == 0)
        {
            return new BuiltinToolResult($"Nenhuma página publicada encontrada em {repo}.");
        }
        var text = new StringBuilder($"Páginas publicadas de {repo}:");
        foreach (var page in results)
        {
            text.Append("\n- ").Append(page.Slug).Append(" — ").Append(page.Title)
                .Append(": ").Append(page.Summary);
        }
        return new BuiltinToolResult(text.ToString(), new
        {
            repo,
            slugs = results.Select(r => r.Slug).ToList(),
        });
    }

    private async Task<BuiltinToolResult> ReadAsync(
        string repo, JsonElement args, CancellationToken ct)
    {
        var slug = ReadString(args, "slug");
        if (string.IsNullOrWhiteSpace(slug))
        {
            return new BuiltinToolResult("Parâmetro 'slug' é obrigatório para read.");
        }
        var page = await wiki.GetPageAsync(repo, slug, ct);
        return page is null
            ? new BuiltinToolResult($"Página '{slug}' não encontrada em {repo}.")
            : new BuiltinToolResult(
                $"[{page.Slug}] {page.Title}\n{page.Content}",
                new { page.Id, page.Slug, page.Kind, page.Source });
    }

    private async Task<BuiltinToolResult> SuggestAsync(
        string repo, JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var sources = args.TryGetProperty("sources", out var arr)
            && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                .Select(x => x.GetString()!).ToList()
            : [];
        var request = new RepoWikiSuggestionRequest(
            ReadString(args, "slug"), ReadString(args, "title"), ReadString(args, "kind"),
            ReadString(args, "summary"), ReadString(args, "content"),
            ReadString(args, "rationale"), sources);
        var (suggestion, error) = await wiki.CreateSuggestionAsync(
            repo, request, context.UserId, "agent", ct);
        return error switch
        {
            RepoWikiError.None => new BuiltinToolResult(
                $"Sugestão pendente criada para '{suggestion!.Slug}' — publicação depende de aprovação admin.",
                new { suggestion.Id, suggestion.Slug, suggestion.Status }),
            RepoWikiError.DuplicatePending => new BuiltinToolResult(
                "Já existe uma sugestão pendente para este slug — revise ou aguarde a decisão admin."),
            _ => new BuiltinToolResult("Sugestão inválida — verifique slug, kind, title e content."),
        };
    }

    private async Task<BuiltinToolResult> RefreshAsync(
        string repo, BuiltinToolContext context, CancellationToken ct)
    {
        var marker = await wiki.QueueRefreshAsync(repo, context.UserId, ct);
        return new BuiltinToolResult(
            $"Refresh/bootstrap de {repo} enfileirado.",
            new { marker.RepoSlug, marker.Status });
    }

    private static string? ReadString(JsonElement args, string name) =>
        args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
