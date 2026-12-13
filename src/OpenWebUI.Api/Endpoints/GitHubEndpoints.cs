using Microsoft.EntityFrameworkCore;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Endpoints;

/// <summary>
/// Integração GitHub por usuário + repositório vinculado ao workspace
/// (SPEC-20261008-github-repo-workspace). O PAT fica server-side no kv —
/// a API só devolve status/repos. O repo vinculado vira o workdir das
/// tools <c>file_*</c>/<c>shell_exec</c> e do git snapshot do chat.
/// </summary>
public static class GitHubEndpoints
{
    /// <summary>Mapeia as rotas de GitHub e de workspace-repo.</summary>
    public static void MapGitHubEndpoints(this IEndpointRouteBuilder app)
    {
        var github = app.MapGroup("/api/v1/github").RequireAuthorization();
        github.MapGet("/config", GetConfigAsync);
        github.MapPut("/config", SetTokenAsync);
        github.MapDelete("/config", ClearTokenAsync);
        github.MapGet("/repos", ListReposAsync);
        github.MapGet("/repos/{owner}/{repo}/branches", ListBranchesAsync);

        var wrepo = app.MapGroup("/api/v1/workspace/repo").RequireAuthorization();
        wrepo.MapGet("/", GetBindingAsync);
        wrepo.MapPost("/open", OpenRepoAsync);
        wrepo.MapDelete("/", UnbindRepoAsync);
        wrepo.MapGet("/pulls", ListPullsAsync);
        wrepo.MapPost("/merge-worktree", MergeWorktreeAsync);
    }

    /// <summary>
    /// Obtém a configuração atual de forma assíncrona.
    /// </summary>
    private static async Task<IResult> GetConfigAsync(
        HttpContext http, AppDbContext db, GitHubService github, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        return Results.Ok(await github.GetStatusAsync(user.Id, ct));
    }

    /// <summary>Valida e persiste o PAT; o token nunca volta em resposta.</summary>
    private static async Task<IResult> SetTokenAsync(
        GitHubTokenRequest request,
        HttpContext http, AppDbContext db, GitHubService github, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        if (string.IsNullOrWhiteSpace(request.Token))
        {
            return Results.BadRequest(new { detail = "Token é obrigatório." });
        }

        var login = await github.SetTokenAsync(user.Id, request.Token.Trim(), ct);
        if (login is null)
        {
            return Results.BadRequest(new { detail = "Token inválido ou GitHub indisponível." });
        }

        return Results.Ok(new GitHubConfigResponse(true, login));
    }

    /// <summary>
    /// Limpa token de forma assíncrona.
    /// </summary>
    private static async Task<IResult> ClearTokenAsync(
        HttpContext http, AppDbContext db, GitHubService github, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        await github.ClearTokenAsync(user.Id, ct);
        return Results.Ok(new StatusResponse(true));
    }

    /// <summary>
    /// Lista os dados de repos de forma assíncrona.
    /// </summary>
    private static async Task<IResult> ListReposAsync(
        HttpContext http, AppDbContext db, GitHubService github, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        return Results.Ok(await github.ListReposAsync(user.Id, ct));
    }

    /// <summary>
    /// Lista os dados de branches de forma assíncrona.
    /// </summary>
    private static async Task<IResult> ListBranchesAsync(
        string owner, string repo,
        HttpContext http, AppDbContext db, GitHubService github, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var branches = await github.ListBranchesAsync(user.Id, owner, repo, ct);
        return branches is null
            ? Results.NotFound(new { detail = "Repositório não encontrado ou sem acesso." })
            : Results.Ok(branches);
    }

    /// <summary>
    /// Obtém os dados de binding de forma assíncrona.
    /// </summary>
    private static async Task<IResult> GetBindingAsync(
        HttpContext http, AppDbContext db, WorkspaceRepoService repos, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        var binding = await repos.GetBindingAsync(user.Id, ct);
        return Results.Ok(new WorkspaceRepoResponse(
            binding?.Repo, binding?.Branch, binding?.Dir, binding?.TestCommand,
            binding?.FormatCommand));
    }

    /// <summary>Clona (ou troca de branch) o repo no workspace do usuário.</summary>
    private static async Task<IResult> OpenRepoAsync(
        WorkspaceRepoOpenRequest request,
        HttpContext http, AppDbContext db,
        WorkspaceRepoService repos, GitHubService github, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        if (string.IsNullOrWhiteSpace(request.Repo) || string.IsNullOrWhiteSpace(request.Branch))
        {
            return Results.BadRequest(new { detail = "repo e branch são obrigatórios." });
        }

        var slug = request.Repo.Trim();
        var token = await github.GetTokenAsync(user.Id, ct);
        var parts = slug.Split('/', 2);
        var isPublic = parts.Length == 2
            && RepoWikiValidation.NormalizeRepoSlug(slug) is not null
            ? await github.GetRepoVisibilityAsync(user.Id, parts[0], parts[1], ct)
            : null;
        var (binding, error) = await repos.OpenAsync(
            user.Id, slug, request.Branch.Trim(),
            $"https://github.com/{slug}.git", token, ct, isPublic);
        if (binding is null)
        {
            return Results.BadRequest(new { detail = error });
        }
        if (request.TestCommand is not null)
        {
            await repos.SetTestCommandAsync(user.Id, request.TestCommand, ct);
            binding = binding with { TestCommand = string.IsNullOrWhiteSpace(request.TestCommand) ? null : request.TestCommand.Trim() };
        }
        if (request.FormatCommand is not null)
        {
            await repos.SetFormatCommandAsync(user.Id, request.FormatCommand, ct);
            binding = binding with { FormatCommand = string.IsNullOrWhiteSpace(request.FormatCommand) ? null : request.FormatCommand.Trim() };
        }
        return Results.Ok(new WorkspaceRepoResponse(
            binding.Repo, binding.Branch, binding.Dir, binding.TestCommand,
            binding.FormatCommand));
    }

    /// <summary>
    /// Aplica o diff do worktree da run no workdir compartilhado (RF-002).
    /// Conflitos são listados — nunca aplicados à força; o worktree fica
    /// para nova tentativa. Merge limpo remove o worktree.
    /// </summary>
    private static async Task<IResult> MergeWorktreeAsync(
        MergeWorktreeRequest request,
        HttpContext http, AppDbContext db,
        WorkspaceRepoService repos, WorktreeService worktrees, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }
        if (string.IsNullOrWhiteSpace(request.RunId))
        {
            return Results.BadRequest(new { detail = "runId é obrigatório." });
        }

        var run = await db.ChatRuns.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == request.RunId && r.UserId == user.Id, ct);
        if (run is null)
        {
            return Results.NotFound(new { detail = "Run não encontrada." });
        }

        var worktree = worktrees.ResolveIsolated(user.Id, run.Id);
        if (worktree is null)
        {
            return Results.NotFound(new { detail = "A run não tem worktree isolado." });
        }

        var mainWorkdir = await repos.ResolveWorkdirAsync(user.Id, ct);
        var result = await worktrees.MergeAsync(mainWorkdir, worktree, ct);
        return Results.Ok(new MergeWorktreeResponse(
            result.Merged, result.Applied, result.Conflicts, result.Error));
    }

    /// <summary>
    /// Executa a operação assíncrona de unbind repo.
    /// </summary>
    private static async Task<IResult> UnbindRepoAsync(
        HttpContext http, AppDbContext db, WorkspaceRepoService repos, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        await repos.UnbindAsync(user.Id, ct);
        return Results.Ok(new StatusResponse(true));
    }

    /// <summary>
    /// PRs abertos do repo vinculado + rollup de checks (SPEC-20261009-pr-ci-panel):
    /// 404 sem binding; <c>github:false/needsToken</c> sem PAT válido — nunca 500
    /// por token ausente ou indisponibilidade do GitHub.
    /// </summary>
    private static async Task<IResult> ListPullsAsync(
        string? chatId, HttpContext http, AppDbContext db,
        WorkspaceRepoService repos, GitHubService github, CancellationToken ct)
    {
        var user = await AuthEndpoints.FindUserAsync(http, db, ct);
        if (user is null)
        {
            return Results.Unauthorized();
        }

        if (chatId is not null
            && !await db.Chats.AsNoTracking().AnyAsync(c => c.Id == chatId && c.UserId == user.Id, ct))
        {
            return Results.NotFound(new { detail = "Chat não encontrado." });
        }

        var binding = (await repos.ResolveBindingAsync(user.Id, chatId, ct)).Binding;
        if (binding is null)
        {
            return Results.NotFound(new { detail = "Nenhum repositório vinculado ao workspace." });
        }

        var parts = binding.Repo.Split('/', 2);
        if (parts.Length != 2)
        {
            return Results.NotFound(new { detail = "Binding de repositório inválido." });
        }

        var pulls = await github.ListPullRequestsAsync(user.Id, parts[0], parts[1], ct);
        return Results.Ok(pulls ?? new WorkspacePullsResponse(false, false, []));
    }
}
