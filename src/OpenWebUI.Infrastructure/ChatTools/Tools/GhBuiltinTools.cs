using System.Text;
using System.Text.Json;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// <c>builtin:gh_pulls</c> — PRs abertos do repo vinculado ao chat
/// (plano P1.17, omp <c>gh_*</c>): número, título, autor, branch e rollup
/// de CI — para o agente revisar estado dos PRs sem sair do loop.
/// Reusa <see cref="GitHubService"/> (PAT do usuário, cache 60s).
/// Read-only.
/// </summary>
public sealed class GhPullsBuiltinTool(GitHubService github, WorkspaceRepoService repos)
    : IBuiltinChatTool
{
    /// <inheritdoc />
    public string Name => "gh_pulls";

    /// <inheritdoc />
    public string Description =>
        "List open pull requests of the chat's bound repository — number, "
            + "title, author, head branch and CI rollup. Read-only.";

    /// <inheritdoc />
    public string ParametersJson => """{ "type": "object", "properties": {} }""";

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Read;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var binding = await repos.ResolveEffectiveBindingAsync(
            context.UserId, context.ChatId, ct);
        if (binding?.Repo is not { } slug
            || slug.Split('/') is not [var owner, var repo])
        {
            return new BuiltinToolResult(
                "Erro: este chat não tem repo vinculado.");
        }

        var resp = await github.ListPullRequestsAsync(
            context.UserId, owner, repo, ct);
        if (resp is null || !resp.Github)
        {
            return new BuiltinToolResult(
                resp?.NeedsToken == true
                    ? "Erro: falta (ou expirou) o PAT do GitHub — configure em Integrações."
                    : "Erro: GitHub inacessível agora.");
        }
        if (resp.Pulls.Count == 0)
        {
            return new BuiltinToolResult(
                $"Nenhum PR aberto em {slug}.",
                new { count = 0, truncated = false, partialResult = true });
        }

        var sb = new StringBuilder();
        sb.AppendLine($"# {slug} — {resp.Pulls.Count} PR(s) aberto(s)");
        foreach (var pr in resp.Pulls)
        {
            var checks = pr.Checks is { } c
                ? $" ci:{c.State}"
                : string.Empty;
            sb.AppendLine(
                $"- #{pr.Number} {pr.Title}"
                    + (pr.Author is not null ? $" @{pr.Author}" : "")
                    + (pr.HeadRef is not null ? $" ({pr.HeadRef})" : "")
                    + checks);
        }
        return new BuiltinToolResult(
            SecretScrubber.Scrub(sb.ToString()) ?? string.Empty,
            new
            {
                count = resp.Pulls.Count,
                truncated = resp.Truncated,
                partialResult = true,
            });
    }
}

/// <summary>
/// <c>builtin:gh_view</c> — detalhe de um PR do repo vinculado
/// (plano P1.17): metadados, corpo (truncado em <see cref="MaxBodyChars"/>),
/// rollup de CI e estatísticas do diff (+/-/arquivos, mergeable).
/// Read-only.
/// </summary>
public sealed class GhViewBuiltinTool(GitHubService github, WorkspaceRepoService repos)
    : IBuiltinChatTool
{
    private const int MaxBodyChars = 4000;

    /// <inheritdoc />
    public string Name => "gh_view";

    /// <inheritdoc />
    public string Description =>
        "Show one pull request of the chat's bound repository by number — "
            + "metadata, body, CI rollup, diff stats and mergeable state. Read-only.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "number": { "type": "integer", "description": "Pull request number." }
          },
          "required": ["number"]
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Read;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var number = args.TryGetProperty("number", out var nEl)
            && nEl.ValueKind is JsonValueKind.Number
                ? nEl.GetInt32()
                : 0;
        if (number <= 0)
        {
            return new BuiltinToolResult(
                "Erro: 'number' (inteiro > 0) é obrigatório.");
        }

        var binding = await repos.ResolveEffectiveBindingAsync(
            context.UserId, context.ChatId, ct);
        if (binding?.Repo is not { } slug
            || slug.Split('/') is not [var owner, var repo])
        {
            return new BuiltinToolResult(
                "Erro: este chat não tem repo vinculado.");
        }

        var resp = await github.GetPullDetailAsync(
            context.UserId, owner, repo, number, ct);
        if (resp is null || !resp.Github)
        {
            return new BuiltinToolResult(
                resp?.NeedsToken == true
                    ? "Erro: falta (ou expirou) o PAT do GitHub — configure em Integrações."
                    : "Erro: GitHub inacessível agora.");
        }
        if (resp.NotFound || resp.Pull is not { } pr)
        {
            return new BuiltinToolResult(
                $"PR #{number} não encontrado em {slug}.");
        }

        var (text, metadata) = RenderPullDetail(slug, pr, resp, number);
        return new BuiltinToolResult(
            SecretScrubber.Scrub(text) ?? string.Empty,
            metadata);
    }
    private static (string Text, object Metadata) RenderPullDetail(
        string slug, OpenWebUI.Application.Contracts.WorkspacePullResponse pr, OpenWebUI.Application.Contracts.WorkspacePullDetailResponse resp, int number)
    {
        var checks = pr.Checks is { } c
            ? $"ci:{c.State} ({c.Passing}✓ {c.Failing}✗ {c.Pending}⏳ de {c.Total})"
            : "ci:n/d";
        var bodyTruncated = resp.Body is { Length: > MaxBodyChars };
        var body = bodyTruncated
            ? resp.Body![..MaxBodyChars] + "… [truncado]"
            : resp.Body ?? "(sem descrição)";
        var text = $"# {slug} PR #{pr.Number}: {pr.Title}\n"
            + $"autor: @{pr.Author ?? "?"} | head: {pr.HeadRef ?? "?"}"
            + (pr.Draft ? " (draft)" : "") + "\n"
            + $"{checks} | +{resp.Additions}/-{resp.Deletions}"
            + $" em {resp.ChangedFiles} arquivo(s)"
            + $" | mergeable:{(resp.Mergeable ? "sim" : "não/indefinido")}\n"
            + $"url: {pr.Url}\n\n{body}";
        object metadata = bodyTruncated
            ? new
            {
                number,
                checks = pr.Checks.State,
                mergeable = resp.Mergeable,
                truncated = true,
                originalBodyChars = resp.Body!.Length,
                partialResult = true,
            }
            : new
            {
                number,
                checks = pr.Checks.State,
                mergeable = resp.Mergeable,
                truncated = false,
                partialResult = true,
            };
        return (text, metadata);
    }
}


/// <summary>
/// <c>builtin:gh_diff</c> — diff truncado de um PR do repo vinculado
/// (SPEC-20261128-gh-diff-comment). Read-only e permitido no plan mode.
/// </summary>
public sealed class GhDiffBuiltinTool(GitHubService github, WorkspaceRepoService repos)
    : IBuiltinChatTool
{
    /// <inheritdoc />
    public string Name => "gh_diff";

    /// <inheritdoc />
    public string Description =>
        "Read the truncated patch of one pull request in the chat's bound repository. Read-only.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "number": { "type": "integer", "description": "Pull request number." }
          },
          "required": ["number"]
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Read;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var number = args.TryGetProperty("number", out var nEl)
            && nEl.ValueKind is JsonValueKind.Number
                ? nEl.GetInt32()
                : 0;
        if (number <= 0)
        {
            return new BuiltinToolResult(
                "Erro: 'number' (inteiro > 0) é obrigatório.");
        }

        var binding = await repos.ResolveEffectiveBindingAsync(
            context.UserId, context.ChatId, ct);
        if (binding?.Repo is not { } slug
            || slug.Split('/') is not [var owner, var repo])
        {
            return new BuiltinToolResult(
                "Erro: este chat não tem repo vinculado.");
        }

        var resp = await github.GetPullDiffAsync(
            context.UserId, owner, repo, number, ct);
        if (resp is null || !resp.Github)
        {
            return new BuiltinToolResult(
                resp?.NeedsToken == true
                    ? "Erro: falta (ou expirou) o PAT do GitHub — configure em Integrações."
                    : "Erro: GitHub inacessível agora.");
        }
        if (resp.NotFound)
        {
            return new BuiltinToolResult(
                $"PR #{number} não encontrado em {slug}.");
        }

        var header = $"# diff de {slug} PR #{number}"
            + (resp.Truncated ? " (truncado)" : "") + "\n\n";
        return new BuiltinToolResult(
            SecretScrubber.Scrub(header + (resp.Diff ?? "(diff vazio)")) ?? string.Empty,
            new { number, truncated = resp.Truncated, partialResult = true });
    }
}

/// <summary>
/// <c>builtin:gh_comment</c> — cria um comentário em PR do repo vinculado
/// (SPEC-20261128-gh-diff-comment). É write: exige aprovação fora do plan mode.
/// </summary>
public sealed class GhCommentBuiltinTool(GitHubService github, WorkspaceRepoService repos)
    : IBuiltinChatTool
{
    /// <inheritdoc />
    public string Name => "gh_comment";

    /// <inheritdoc />
    public string Description =>
        "Comment on one pull request in the chat's bound repository. This writes to GitHub and requires approval.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "number": { "type": "integer", "description": "Pull request number." },
            "body": { "type": "string", "description": "Markdown comment body." }
          },
          "required": ["number", "body"]
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Write;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var number = args.TryGetProperty("number", out var nEl)
            && nEl.ValueKind is JsonValueKind.Number
                ? nEl.GetInt32()
                : 0;
        var body = args.TryGetProperty("body", out var bEl)
            && bEl.ValueKind is JsonValueKind.String
                ? bEl.GetString()
                : null;
        if (number <= 0 || string.IsNullOrWhiteSpace(body))
        {
            return new BuiltinToolResult(
                "Erro: 'number' (inteiro > 0) e 'body' são obrigatórios.");
        }

        var binding = await repos.ResolveEffectiveBindingAsync(
            context.UserId, context.ChatId, ct);
        if (binding?.Repo is not { } slug
            || slug.Split('/') is not [var owner, var repo])
        {
            return new BuiltinToolResult(
                "Erro: este chat não tem repo vinculado.");
        }

        var resp = await github.CommentPullAsync(
            context.UserId, owner, repo, number, body, ct);
        if (resp is null || !resp.Github)
        {
            return new BuiltinToolResult(
                resp?.NeedsToken == true
                    ? "Erro: falta (ou expirou) o PAT do GitHub — configure em Integrações."
                    : "Erro: GitHub inacessível agora.");
        }
        if (!resp.Created)
        {
            return new BuiltinToolResult(
                $"Erro: GitHub não criou o comentário no PR #{number}.");
        }

        return new BuiltinToolResult(
            $"Comentário criado em {slug} PR #{number}: {resp.Url ?? "(url não retornada)"}",
            new { number, url = resp.Url });
    }
}
