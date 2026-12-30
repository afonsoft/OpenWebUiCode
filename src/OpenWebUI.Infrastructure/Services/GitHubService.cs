using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Hybrid;
using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Integração GitHub por usuário (SPEC-20261008-github-repo-workspace):
/// o PAT fica no kv <see cref="ConfigService"/> sob
/// <c>u:{userId}:github.token</c> — nunca retorna pela API; a tela só vê
/// <c>configured</c> + <c>login</c>. Token validado em <c>GET /user</c>
/// antes de persistir.
/// </summary>
public sealed class GitHubService(
    IHttpClientFactory httpFactory, ConfigService config, HybridCache? cache = null)
{
    /// <summary>Nome do <see cref="HttpClient"/> registrado no Program.cs.</summary>
    public const string HttpClientName = "github";

    private const string ApiBase = "https://api.github.com";

    private const string HtmlUrlProperty = "html_url";

    private static readonly TimeSpan PullsCacheTtl = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Retorna a chave de cache ou estado para token.
    /// </summary>
    private static string TokenKey(string userId) => $"u:{userId}:github.token";
    /// <summary>
    /// Autentica chave.
    /// </summary>
    private static string LoginKey(string userId) => $"u:{userId}:github.login";

    /// <summary>Chaves do default global do admin (SPEC-20261014-config-layers RF-003).</summary>
    public const string GlobalTokenKey = "github.token";
    private const string GlobalLoginKey = "github.login";

    /// <summary>Status da integração do usuário (token mascarado, com provenance).</summary>
    public async Task<GitHubConfigResponse> GetStatusAsync(string userId, CancellationToken ct)
    {
        if (await config.GetAsync<string?>(TokenKey(userId), null, ct) is { Length: > 0 })
        {
            var login = await config.GetAsync<string?>(LoginKey(userId), null, ct);
            return new GitHubConfigResponse(true, login, "user");
        }
        if (await config.GetAsync<string?>(GlobalTokenKey, null, ct) is { Length: > 0 })
        {
            var login = await config.GetAsync<string?>(GlobalLoginKey, null, ct);
            return new GitHubConfigResponse(true, login, "global");
        }
        return new GitHubConfigResponse(false, null);
    }

    /// <summary>
    /// Token efetivo (uso interno — nunca exposto em resposta): PAT do
    /// usuário → default global do admin (RF-003).
    /// </summary>
    public async Task<string?> GetTokenAsync(string userId, CancellationToken ct) =>
        await config.GetAsync<string?>(TokenKey(userId), null, ct)
        ?? await config.GetAsync<string?>(GlobalTokenKey, null, ct);

    /// <summary>
    /// Só o PAT global do admin (sem fallback de usuário) — para processos
    /// compartilhados como o terminal local (SPEC-20261017-agent-secrets-env).
    /// </summary>
    public async Task<string?> GetGlobalTokenAsync(CancellationToken ct) =>
        await config.GetAsync<string?>(GlobalTokenKey, null, ct);

    /// <summary>
    /// Grava o token default global (admin). Devolve o login validado ou
    /// null quando o GitHub recusa. O valor nunca volta pela API.
    /// </summary>
    public async Task<string?> SetGlobalTokenAsync(string token, CancellationToken ct)
    {
        var login = await ValidateTokenAsync(token, ct);
        if (login is null)
        {
            return null;
        }
        await config.SetAsync(GlobalTokenKey, token, ct);
        await config.SetAsync(GlobalLoginKey, login, ct);
        return login;
    }

    /// <summary>Remove o token default global.</summary>
    public async Task ClearGlobalTokenAsync(CancellationToken ct)
    {
        await config.SetAsync<string?>(GlobalTokenKey, null, ct);
        await config.SetAsync<string?>(GlobalLoginKey, null, ct);
    }

    /// <summary>
    /// Valida o token em <c>GET /user</c> e persiste; devolve o login ou
    /// null quando o GitHub recusa (401/403) ou a API está indisponível.
    /// </summary>
    public async Task<string?> SetTokenAsync(string userId, string token, CancellationToken ct)
    {
        var login = await ValidateTokenAsync(token, ct);
        if (login is null)
        {
            return null;
        }

        await config.SetAsync(TokenKey(userId), token, ct);
        await config.SetAsync(LoginKey(userId), login, ct);
        return login;
    }

    /// <summary>
    /// Login efetivo associado ao token que seria usado internamente
    /// (usuário → global). Valida e persiste o login quando instalações
    /// legadas têm apenas o token no kv.
    /// </summary>
    public async Task<string?> GetEffectiveLoginAsync(string userId, CancellationToken ct)
    {
        if (await config.GetAsync<string?>(TokenKey(userId), null, ct) is { Length: > 0 } userToken)
        {
            var login = await config.GetAsync<string?>(LoginKey(userId), null, ct);
            if (!string.IsNullOrWhiteSpace(login))
            {
                return login;
            }
            login = await ValidateTokenAsync(userToken, ct);
            if (login is not null)
            {
                await config.SetAsync(LoginKey(userId), login, ct);
            }
            return login;
        }
        if (await config.GetAsync<string?>(GlobalTokenKey, null, ct) is { Length: > 0 } globalToken)
        {
            var login = await config.GetAsync<string?>(GlobalLoginKey, null, ct);
            if (!string.IsNullOrWhiteSpace(login))
            {
                return login;
            }
            login = await ValidateTokenAsync(globalToken, ct);
            if (login is not null)
            {
                await config.SetAsync(GlobalLoginKey, login, ct);
            }
            return login;
        }
        return null;
    }

    /// <summary>Remove token + login do usuário.</summary>
    public async Task ClearTokenAsync(string userId, CancellationToken ct)
    {
        await config.SetAsync<string?>(TokenKey(userId), null, ct);
        await config.SetAsync<string?>(LoginKey(userId), null, ct);
    }

    /// <summary>Valida um token em <c>GET /user</c>; devolve o login ou null.</summary>
    public async Task<string?> ValidateTokenAsync(string token, CancellationToken ct)
    {
        try
        {
            using var doc = await SendAsync(token, HttpMethod.Get, $"{ApiBase}/user", ct);
            if (doc is null)
            {
                return null;
            }
            return doc.RootElement.TryGetProperty("login", out var l)
                ? l.GetString()
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Lista repositórios do usuário (mais recentes primeiro, até 100).</summary>
    public async Task<IReadOnlyList<GitHubRepoResponse>> ListReposAsync(
        string userId, CancellationToken ct)
    {
        var token = await GetTokenAsync(userId, ct);
        if (token is null)
        {
            return [];
        }

        try
        {
            using var doc = await SendAsync(token, HttpMethod.Get,
                $"{ApiBase}/user/repos?per_page=100&sort=updated&affiliation=owner,collaborator,organization_member", ct);
            if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var repos = new List<GitHubRepoResponse>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (ParseRepo(el) is { } repo)
                {
                    repos.Add(repo);
                }
            }
            return repos;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Analisa os dados de repo.
    /// </summary>
    private static GitHubRepoResponse? ParseRepo(JsonElement el)
    {
        var fullName = el.TryGetProperty("full_name", out var fn) ? fn.GetString() : null;
        if (string.IsNullOrEmpty(fullName))
        {
            return null;
        }
        return new GitHubRepoResponse(
            fullName,
            el.TryGetProperty("name", out var n) ? n.GetString() ?? fullName : fullName,
            el.TryGetProperty("private", out var p) && p.GetBoolean(),
            el.TryGetProperty("default_branch", out var db) ? db.GetString() ?? "main" : "main",
            el.TryGetProperty(HtmlUrlProperty, out var h) ? h.GetString() ?? $"https://github.com/{fullName}" : $"https://github.com/{fullName}",
            el.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null,
            el.TryGetProperty("updated_at", out var u) ? u.GetString() : null);
    }

    /// <summary>Visibilidade confirmada do repo; null em erro/sem acesso/desconhecida.</summary>
    public async Task<bool?> GetRepoVisibilityAsync(
        string userId, string owner, string repo, CancellationToken ct)
    {
        var token = await GetTokenAsync(userId, ct);
        if (token is null)
        {
            return null;
        }
        try
        {
            using var doc = await SendAsync(token, HttpMethod.Get,
                $"{ApiBase}/repos/{owner}/{repo}", ct);
            return doc is not null
                && doc.RootElement.TryGetProperty("private", out var p)
                && p.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? !p.GetBoolean()
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// PRs abertos do repo vinculado com rollup de checks (SPEC-20261009-pr-ci-panel).
    /// Sem token ou token recusado (401/403) → <c>NeedsToken</c>; falha de rede →
    /// null (o endpoint responde <c>github:false</c>). Resultados OK ficam 60s em cache.
    /// </summary>
    public async Task<WorkspacePullsResponse?> ListPullRequestsAsync(
        string userId, string owner, string repo, CancellationToken ct)
    {
        var token = await GetTokenAsync(userId, ct);
        if (token is null)
        {
            return new WorkspacePullsResponse(false, true, []);
        }

        var cacheKey = $"github:pulls:{userId}:{owner}/{repo}";
        var pulls = cache is null
            ? await FetchPullsAsync(ct)
            : await cache.GetOrCreateAsync(
                cacheKey,
                async cancel => await FetchPullsAsync(cancel),
                new HybridCacheEntryOptions
                {
                    Expiration = PullsCacheTtl,
                    LocalCacheExpiration = PullsCacheTtl,
                },
                tags: ["github"],
                cancellationToken: ct);
        return pulls;

        async Task<WorkspacePullsResponse?> FetchPullsAsync(CancellationToken cancel)
        {
        try
        {
            var (status, doc) = await SendStatusAsync(token, HttpMethod.Get,
                $"{ApiBase}/repos/{owner}/{repo}/pulls?state=open&per_page=31", cancel);
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new WorkspacePullsResponse(false, true, []);
            }
            if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var items = doc.RootElement.EnumerateArray().ToList();
            var truncated = items.Count > 30;
            var tasks = items.Take(30)
                .Select(pr => MapPullAsync(token, owner, repo, pr, cancel))
                .ToList();
            var mapped = await Task.WhenAll(tasks);
            // Auth recusada no caminho dos checks (token revogado) → needsToken.
            if (mapped.Any(p => p is null))
            {
                return new WorkspacePullsResponse(false, true, []);
            }

            return new WorkspacePullsResponse(
                true, false, mapped.Select(p => p!).ToList(), truncated);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
        }
    }

    /// <summary>
    /// Detalhe de um PR (SPEC-20261128-gh-tools, `builtin:gh_view`):
    /// metadados + checks do head + corpo + estatísticas de diff.
    /// null quando o GitHub está inacessível (rede/HTTP 5xx).
    /// </summary>
    public async Task<WorkspacePullDetailResponse?> GetPullDetailAsync(
        string userId, string owner, string repo, int number, CancellationToken ct)
    {
        var token = await GetTokenAsync(userId, ct);
        if (token is null)
        {
            return new WorkspacePullDetailResponse(false, true, false, null, null, 0, 0, 0, false);
        }
        try
        {
            var (status, doc) = await SendStatusAsync(token, HttpMethod.Get,
                $"{ApiBase}/repos/{owner}/{repo}/pulls/{number}", ct);
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new WorkspacePullDetailResponse(false, true, false, null, null, 0, 0, 0, false);
            }
            if (status is HttpStatusCode.NotFound)
            {
                return new WorkspacePullDetailResponse(true, false, true, null, null, 0, 0, 0, false);
            }
            if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            var pr = doc.RootElement;
            var mapped = await MapPullAsync(token, owner, repo, pr, ct);
            if (mapped is null)
            {
                return new WorkspacePullDetailResponse(false, true, false, null, null, 0, 0, 0, false);
            }
            return new WorkspacePullDetailResponse(
                true, false, false, mapped,
                GetString(pr, "body"),
                GetInt(pr, "changed_files"),
                GetInt(pr, "additions"),
                GetInt(pr, "deletions"),
                pr.TryGetProperty("mergeable", out var m) && m.ValueKind is JsonValueKind.True);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Diff de um PR (`builtin:gh_diff`): até dez páginas de 100 arquivos do
    /// endpoint <c>/pulls/{n}/files</c>, montadas como patch unificado e
    /// truncado em 16 KiB. null quando o GitHub está inacessível.
    /// </summary>
    public async Task<WorkspacePullDiffResponse?> GetPullDiffAsync(
        string userId, string owner, string repo, int number, CancellationToken ct)
    {
        var token = await GetTokenAsync(userId, ct);
        if (token is null)
        {
            return new WorkspacePullDiffResponse(false, true, false, null, false);
        }
        try
        {
            var accumulator = new DiffAccumulator(16 * 1024);
            var complete = false;

            for (var page = 1; page <= 10; page++)
            {
                var (status, doc) = await SendStatusAsync(token, HttpMethod.Get,
                    $"{ApiBase}/repos/{owner}/{repo}/pulls/{number}/files?per_page=100&page={page}", ct);
                if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    return new WorkspacePullDiffResponse(false, true, false, null, false);
                }
                if (status is HttpStatusCode.NotFound)
                {
                    return new WorkspacePullDiffResponse(true, false, true, null, false);
                }
                if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    return null;
                }

                using var pageDoc = doc;
                var pageLength = pageDoc.RootElement.GetArrayLength();
                foreach (var file in pageDoc.RootElement.EnumerateArray())
                {
                    accumulator.AddFile(file);
                }

                if (pageLength < 100)
                {
                    complete = true;
                    break;
                }
            }

            if (!complete)
            {
                accumulator.AppendNote("\n… (limite defensivo de 1000 arquivos; diff pode continuar)\n");
            }
            return new WorkspacePullDiffResponse(
                true, false, false, accumulator.Text,
                accumulator.TextTruncated || !complete, accumulator.Files);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Acumulador do diff textual paginado: monta os chunks por
    /// arquivo com cap de caracteres, registra os arquivos estruturados e
    /// marca truncamento uma única vez.</summary>
    private sealed class DiffAccumulator(int maxChars)
    {
        private readonly StringBuilder _sb = new();
        private bool _textTruncated;

        public bool TextTruncated => _textTruncated;
        public List<GitHubPullFile> Files { get; } = [];
        public string Text => _sb.ToString();

        public void AddFile(JsonElement file)
        {
            var name = GetString(file, "filename") ?? "arquivo-desconhecido";
            var patch = GetString(file, "patch");
            Files.Add(new GitHubPullFile(name, patch));
            if (_textTruncated)
            {
                return;
            }

            var chunk = $"diff --git a/{name} b/{name}\n"
                + (patch is null
                    ? "# patch omitido pelo GitHub (arquivo grande/binário)\n"
                    : patch + "\n");
            if (_sb.Length + chunk.Length > maxChars)
            {
                _sb.Append("\n… (diff truncado em 16 KiB)\n");
                _textTruncated = true;
                return;
            }
            _sb.Append(chunk);
        }

        public void AppendNote(string note) => _sb.Append(note);
    }

    /// <summary>Lista comentários de issue do PR em páginas de 100 (cap defensivo de 1000).</summary>
    public Task<GitHubIssueCommentListResponse> ListPullCommentsAsync(
        string userId, string owner, string repo, int number, CancellationToken ct) =>
        ListCommentsAsync(userId, owner, repo, number, reviewComments: false, ct);

    /// <summary>Lista review comments formais do PR em páginas de 100 (cap defensivo de 1000).</summary>
    public Task<GitHubIssueCommentListResponse> ListPullReviewCommentsAsync(
        string userId, string owner, string repo, int number, CancellationToken ct) =>
        ListCommentsAsync(userId, owner, repo, number, reviewComments: true, ct);

    /// <summary>Lista comentários de issue ou review comments usando o endpoint apropriado.</summary>
    private async Task<GitHubIssueCommentListResponse> ListCommentsAsync(
        string userId, string owner, string repo, int number, bool reviewComments, CancellationToken ct)
    {
        var token = await GetTokenAsync(userId, ct);
        if (token is null)
        {
            return new GitHubIssueCommentListResponse(false, true, []);
        }
        try
        {
            List<GitHubIssueCommentResponse> comments = [];
            var kind = reviewComments ? "pulls" : "issues";
            for (var page = 1; page <= 10; page++)
            {
                var (status, doc) = await SendStatusAsync(token, HttpMethod.Get,
                    $"{ApiBase}/repos/{owner}/{repo}/{kind}/{number}/comments?per_page=100&page={page}", ct);
                if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    return new GitHubIssueCommentListResponse(false, true, []);
                }
                if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    return new GitHubIssueCommentListResponse(false, false, []);
                }
                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    if (ParseComment(item, reviewComments) is { } comment)
                    {
                        comments.Add(comment);
                    }
                }
                if (doc.RootElement.GetArrayLength() < 100)
                {
                    break;
                }
            }
            return new GitHubIssueCommentListResponse(true, false, comments);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new GitHubIssueCommentListResponse(false, false, []);
        }
    }

    /// <summary>Parse tolerante de um comentário: exige id numérico;
    /// review comments derivam isActive da presença de position não-nula.
    /// </summary>
    private static GitHubIssueCommentResponse? ParseComment(
        JsonElement item, bool reviewComments)
    {
        if (item.ValueKind != JsonValueKind.Object
            || !item.TryGetProperty("id", out var id)
            || id.ValueKind != JsonValueKind.Number
            || !id.TryGetInt64(out var commentId))
        {
            return null;
        }
        bool? isActive = null;
        if (reviewComments && item.TryGetProperty("position", out var position))
        {
            isActive = position.ValueKind != JsonValueKind.Null;
        }
        return new GitHubIssueCommentResponse(
            commentId, GetString(item, "body"), GetNestedString(item, "user", "login"),
            isActive);
    }

    /// <summary>
    /// Cria uma Pull Request Review formal exclusivamente com evento COMMENT e
    /// comentários já validados contra o diff. APPROVE/REQUEST_CHANGES não são suportados.
    /// </summary>
    public async Task<GitHubPullReviewMutationResponse> CreatePullReviewAsync(
        string userId, string owner, string repo, int number, string commitId,
        string reviewBody, IReadOnlyList<PrReviewInlineComment> comments, CancellationToken ct)
    {
        var token = await GetTokenAsync(userId, ct);
        if (token is null)
        {
            return new GitHubPullReviewMutationResponse(true, false);
        }
        if (comments.Count == 0)
        {
            return new GitHubPullReviewMutationResponse(false, false);
        }
        try
        {
            using var content = JsonContent.Create(new
            {
                commit_id = commitId,
                body = reviewBody,
                @event = "COMMENT",
                comments = comments.Select(comment => new
                {
                    path = comment.Path,
                    line = comment.Line,
                    side = comment.Side,
                    body = comment.Body,
                }).ToArray(),
            });
            var (status, text) = await SendTextAsync(token, HttpMethod.Post,
                $"{ApiBase}/repos/{owner}/{repo}/pulls/{number}/reviews", ct, content);
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new GitHubPullReviewMutationResponse(
                    true, false, (int)status);
            }
            if (status is not HttpStatusCode.OK and not HttpStatusCode.Created)
            {
                return new GitHubPullReviewMutationResponse(
                    false, false, (int)status);
            }
            long? id = null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("id", out var idEl)
                    && idEl.ValueKind == JsonValueKind.Number
                    && idEl.TryGetInt64(out var parsedId))
                {
                    id = parsedId;
                }
            }
            return new GitHubPullReviewMutationResponse(
                false, true, (int)status, id);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new GitHubPullReviewMutationResponse(false, false);
        }
    }

    /// <summary>Atualiza um comentário existente de issue/PR via PATCH.</summary>
    public async Task<GitHubIssueCommentMutationResponse> UpdatePullCommentAsync(
        string userId, string owner, string repo, long commentId, string body, CancellationToken ct)
    {
        var token = await GetTokenAsync(userId, ct);
        if (token is null)
        {
            return new GitHubIssueCommentMutationResponse(false, true, false, null);
        }
        try
        {
            using var content = JsonContent.Create(new { body });
            var (status, doc) = await SendStatusAsync(token, HttpMethod.Patch,
                $"{ApiBase}/repos/{owner}/{repo}/issues/comments/{commentId}", ct, content);
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new GitHubIssueCommentMutationResponse(false, true, false, null);
            }
            if (status is HttpStatusCode.NotFound)
            {
                return new GitHubIssueCommentMutationResponse(true, false, false, null);
            }
            if (doc is null)
            {
                return new GitHubIssueCommentMutationResponse(false, false, false, null);
            }
            return new GitHubIssueCommentMutationResponse(
                true, false, true, GetString(doc.RootElement, HtmlUrlProperty));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new GitHubIssueCommentMutationResponse(false, false, false, null);
        }
    }

    /// <summary>
    /// Cria um comentário no PR (`builtin:gh_comment`) pelo endpoint de
    /// issue comments. null quando o GitHub está inacessível.
    /// </summary>
    public async Task<WorkspacePullCommentResponse?> CommentPullAsync(
        string userId, string owner, string repo, int number, string body, CancellationToken ct)
    {
        var token = await GetTokenAsync(userId, ct);
        if (token is null)
        {
            return new WorkspacePullCommentResponse(false, true, false, null);
        }
        try
        {
            using var content = JsonContent.Create(new { body });
            var (status, doc) = await SendStatusAsync(token, HttpMethod.Post,
                $"{ApiBase}/repos/{owner}/{repo}/issues/{number}/comments", ct, content);
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new WorkspacePullCommentResponse(false, true, false, null);
            }
            if (status is HttpStatusCode.NotFound || doc is null)
            {
                return status == HttpStatusCode.NotFound
                    ? new WorkspacePullCommentResponse(true, false, false, null)
                    : null;
            }
            var url = doc.RootElement.ValueKind == JsonValueKind.Object
                ? GetString(doc.RootElement, HtmlUrlProperty)
                : null;
            return new WorkspacePullCommentResponse(true, false, true, url);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Mapeia um PR da API; null quando a auth falha no caminho.</summary>
    private async Task<WorkspacePullResponse?> MapPullAsync(
        string token, string owner, string repo, JsonElement pr, CancellationToken ct)
    {
        var headObj = pr.TryGetProperty("head", out var h0) && h0.ValueKind == JsonValueKind.Object
            ? h0 : (JsonElement?)null;
        var checks = await ResolveChecksAsync(token, owner, repo, headObj, ct);
        if (checks is null)
        {
            return null; // 401/403 no caminho dos checks
        }

        return new WorkspacePullResponse(
            GetInt(pr, "number"),
            GetString(pr, "title") ?? string.Empty,
            GetNestedString(pr, "user", "login"),
            headObj is { } hb ? GetString(hb, "ref") : null,
            GetString(pr, "updated_at"),
            GetString(pr, HtmlUrlProperty) ?? string.Empty,
            pr.TryGetProperty("draft", out var d) && d.GetBoolean(),
            checks);
    }

    /// <summary>Rollup de checks do head.sha; <see cref="EmptyChecks"/> sem sha.</summary>
    private async Task<WorkspacePrChecksResponse?> ResolveChecksAsync(
        string token, string owner, string repo, JsonElement? headObj, CancellationToken ct)
    {
        var sha = headObj is { } hh && hh.TryGetProperty("sha", out var s) ? s.GetString() : null;
        return sha is null
            ? EmptyChecks
            : await FetchChecksAsync(token, owner, repo, sha, ct);
    }

    /// <summary>
    /// Obtém os dados de inteiro.
    /// </summary>
    private static int GetInt(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) ? v.GetInt32() : 0;

    /// <summary>
    /// Obtém os dados de cadeia de caracteres.
    /// </summary>
    private static string? GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) ? v.GetString() : null;

    /// <summary>
    /// Obtém os dados de nested cadeia de caracteres.
    /// </summary>
    private static string? GetNestedString(JsonElement el, string name, string nested) =>
        el.TryGetProperty(name, out var o) && o.ValueKind == JsonValueKind.Object
            && o.TryGetProperty(nested, out var v) ? v.GetString() : null;

    private static readonly WorkspacePrChecksResponse EmptyChecks =
        new(0, 0, 0, 0, "pending");

    /// <summary>
    /// Rollup de CI do commit: combined status + check runs (RF-002).
    /// null quando a auth é recusada; checks vazios quando o endpoint falha.
    /// </summary>
    private async Task<WorkspacePrChecksResponse?> FetchChecksAsync(
        string token, string owner, string repo, string sha, CancellationToken ct)
    {
        var tally = new CheckTally();

        var (statusCode, statusDoc) = await SendStatusAsync(token, HttpMethod.Get,
            $"{ApiBase}/repos/{owner}/{repo}/commits/{sha}/status", ct);
        if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return null;
        }
        CountStatuses(statusDoc, tally);

        var (checksCode, checksDoc) = await SendStatusAsync(token, HttpMethod.Get,
            $"{ApiBase}/repos/{owner}/{repo}/commits/{sha}/check-runs?per_page=100", ct);
        if (checksCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return null;
        }
        CountCheckRuns(checksDoc, tally);

        var state = tally switch
        {
            { Failing: > 0 } => "failure",
            { Pending: > 0 } => "pending",
            { Total: 0 } => "pending",
            _ => "success",
        };
        return new WorkspacePrChecksResponse(
            tally.Total, tally.Passing, tally.Failing, tally.Pending, state);
    }

    /// <summary>Soma o array <c>statuses</c> do combined status no tally.</summary>
    private static void CountStatuses(JsonDocument? statusDoc, CheckTally tally)
    {
        if (statusDoc is null
            || !statusDoc.RootElement.TryGetProperty("statuses", out var statuses)
            || statuses.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        foreach (var st in statuses.EnumerateArray())
        {
            tally.AddStatus(st.TryGetProperty("state", out var s) ? s.GetString() : null);
        }
    }

    /// <summary>Soma o array <c>check_runs</c> no tally (só runs completados contam).</summary>
    private static void CountCheckRuns(JsonDocument? checksDoc, CheckTally tally)
    {
        if (checksDoc is null
            || !checksDoc.RootElement.TryGetProperty("check_runs", out var runs)
            || runs.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        foreach (var run in runs.EnumerateArray())
        {
            var runStatus = run.TryGetProperty("status", out var rs) ? rs.GetString() : null;
            var conclusion = run.TryGetProperty("conclusion", out var c)
                && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            tally.AddRun(runStatus, conclusion);
        }
    }

    /// <summary>Contadores do rollup de CI (passing/failing/pending).</summary>
    private sealed class CheckTally
    {
        public int Passing { get; private set; }
        public int Failing { get; private set; }
        public int Pending { get; private set; }
        public int Total => Passing + Failing + Pending;

        /// <summary>
        /// Adiciona status.
        /// </summary>
        public void AddStatus(string? state)
        {
            switch (state)
            {
                case "success": Passing++; break;
                case "failure" or "error": Failing++; break;
                default: Pending++; break;
            }
        }

        /// <summary>
        /// Adiciona execução.
        /// </summary>
        public void AddRun(string? runStatus, string? conclusion)
        {
            switch (runStatus == "completed" ? conclusion : null)
            {
                case "success" or "neutral" or "skipped": Passing++; break;
                case "failure" or "cancelled" or "timed_out"
                    or "action_required" or "startup_failure": Failing++; break;
                default: Pending++; break;
            }
        }
    }

    /// <summary>Branches do repositório (até 100) + a branch padrão.</summary>
    public async Task<GitHubBranchesResponse?> ListBranchesAsync(
        string userId, string owner, string repo, CancellationToken ct)
    {
        var token = await GetTokenAsync(userId, ct);
        if (token is null)
        {
            return null;
        }

        try
        {
            var defaultBranch = "main";
            using var repoDoc = await SendAsync(
                token, HttpMethod.Get, $"{ApiBase}/repos/{owner}/{repo}", ct);
            if (repoDoc is not null
                && repoDoc.RootElement.TryGetProperty("default_branch", out var db)
                && db.GetString() is { Length: > 0 } def)
            {
                defaultBranch = def;
            }

            var branches = new List<string>();
            using var doc = await SendAsync(token, HttpMethod.Get,
                $"{ApiBase}/repos/{owner}/{repo}/branches?per_page=100", ct);
            if (doc is not null && doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var name in doc.RootElement.EnumerateArray()
                             .Select(el => el.TryGetProperty("name", out var n) ? n.GetString() : null)
                             .Where(name => !string.IsNullOrEmpty(name)))
                {
                    branches.Add(name!);
                }
            }
            if (branches.Count == 0)
            {
                branches.Add(defaultBranch);
            }

            return new GitHubBranchesResponse(defaultBranch, branches);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Resolve o slug efetivo do repo (SPEC-20261027-scratch-workspace RF-006):
    /// <paramref name="repo"/> com <c>owner/name</c> é usado como está;
    /// sem owner, assume a conta do token (login persistido ou
    /// <c>GET /user</c> para PAT ad-hoc).
    /// </summary>
    public async Task<string?> ResolveRepoSlugAsync(
        string userId, string repo, string? adhocToken, CancellationToken ct)
    {
        var slug = SanitizeRepoName(repo);
        if (slug is null)
        {
            return null;
        }
        if (slug.Contains('/'))
        {
            return slug;
        }

        var login = adhocToken is not null
            ? await ValidateTokenAsync(adhocToken, ct)
            : await config.GetAsync<string?>(LoginKey(userId), null, ct)
                ?? await config.GetAsync<string?>(GlobalLoginKey, null, ct);
        return login is null ? null : $"{login}/{slug}";
    }

    /// <summary>
    /// Garante que <c>owner/name</c> exista: cria na conta do token quando
    /// a API responde 404 (com owner ≠ login atual o GitHub recusa e a
    /// criação falha — devolvemos <c>Ok=false</c>).
    /// </summary>
    /// <returns><c>Ok</c> = repo acessível; <c>Created</c> = criado agora (vazio).</returns>
    public async Task<(bool Ok, bool Created)> EnsureRepoExistsAsync(
        string userId, string slug, string? adhocToken, CancellationToken ct)
    {
        var token = adhocToken ?? await GetTokenAsync(userId, ct);
        if (token is null)
        {
            return (false, false);
        }

        try
        {
            var (status, _) = await SendStatusAsync(
                token, HttpMethod.Get, $"{ApiBase}/repos/{slug}", ct);
            if (status == HttpStatusCode.OK)
            {
                return (true, false);
            }
            if (status != HttpStatusCode.NotFound)
            {
                return (false, false);
            }

            var client = httpFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{ApiBase}/user/repos");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.UserAgent.ParseAdd("OpenWebUI-NET");
            request.Content = JsonContent.Create(
                new { name = slug[(slug.IndexOf('/') + 1)..], @private = true });
            using var response = await client.SendAsync(request, ct);
            return (response.IsSuccessStatusCode
                || response.StatusCode == HttpStatusCode.UnprocessableEntity, // já existia
                response.IsSuccessStatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (false, false);
        }
    }

    /// <summary>
    /// <c>owner/repo</c> com os caracteres do GitHub; devolve null para
    /// qualquer outra forma (vazio, caracteres inválidos).
    /// </summary>
    private static string? SanitizeRepoName(string? raw)
    {
        var s = (raw ?? string.Empty).Trim().Trim('/');
        if (s.Length == 0 || s.Length > 200)
        {
            return null;
        }
        return s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/')
            && !s.Contains("//") && !s.StartsWith('.') && !s.EndsWith('.')
            ? s
            : null;
    }

    /// <summary>Chamada autenticada à API do GitHub; null em não-2xx/timeout.</summary>

    /// <summary>PR aberto existente para head/base, usado pelo scm_loop.</summary>
    public async Task<ScmPullInfo?> FindOpenPullAsync(
        string userId, string owner, string repo, string head, string baseBranch, CancellationToken ct)
    {
        var token = await GetTokenAsync(userId, ct);
        if (token is null) return null;
        var (status, text) = await SendTextAsync(token, HttpMethod.Get,
            $"{ApiBase}/repos/{owner}/{repo}/pulls?state=open&head={Uri.EscapeDataString(owner + ":" + head)}&base={Uri.EscapeDataString(baseBranch)}", ct);
        if (status != HttpStatusCode.OK || text is null) return null;
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0
            ? ParseScmPull(doc.RootElement[0]) : null;
    }

    /// <summary>Cria PR pela API e devolve metadados essenciais.</summary>
    public async Task<(HttpStatusCode Status, ScmPullInfo? Pull, string? Error)> CreatePullAsync(
        string userId, string owner, string repo, string title, string body,
        string head, string baseBranch, bool draft, CancellationToken ct)
    {
        var token = await GetTokenAsync(userId, ct);
        if (token is null) return (HttpStatusCode.Unauthorized, null, "token GitHub ausente");
        using var content = JsonContent.Create(new { title, body, head, @base = baseBranch, draft });
        var (status, text) = await SendTextAsync(token, HttpMethod.Post,
            $"{ApiBase}/repos/{owner}/{repo}/pulls", ct, content);
        ScmPullInfo? pull = null;
        string? error = null;
        if (text is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (status is HttpStatusCode.Created or HttpStatusCode.OK) pull = ParseScmPull(doc.RootElement);
                else error = GetString(doc.RootElement, "message") ?? text;
            }
            catch (JsonException) { error = text; }
        }
        return (status, pull, error);
    }

    /// <summary>Detalhe de PR para os gates do scm_loop.</summary>
    public async Task<ScmPullInfo?> GetScmPullAsync(
        string userId, string owner, string repo, int number, CancellationToken ct)
    {
        var token = await GetTokenAsync(userId, ct);
        if (token is null) return null;
        var (status, text) = await SendTextAsync(token, HttpMethod.Get,
            $"{ApiBase}/repos/{owner}/{repo}/pulls/{number}", ct);
        if (status != HttpStatusCode.OK || text is null) return null;
        using var doc = JsonDocument.Parse(text);
        return ParseScmPull(doc.RootElement);
    }

    /// <summary>Rollup público de checks de um sha para o scm_loop.</summary>
    public async Task<WorkspacePrChecksResponse?> GetChecksAsync(
        string userId, string owner, string repo, string sha, CancellationToken ct)
    {
        var token = await GetTokenAsync(userId, ct);
        return token is null ? null : await FetchChecksAsync(token, owner, repo, sha, ct);
    }

    /// <summary>Merge de PR pela API. Devolve status e mensagem textual sanitizada pela tool.</summary>
    public async Task<(HttpStatusCode Status, bool Merged, string? Sha, string? Message)> MergePullAsync(
        string userId, string owner, string repo, int number, string method, string? expectedHeadSha, CancellationToken ct)
    {
        var token = await GetTokenAsync(userId, ct);
        if (token is null) return (HttpStatusCode.Unauthorized, false, null, "token GitHub ausente");
        using var content = JsonContent.Create(new { merge_method = method, sha = expectedHeadSha });
        var (status, text) = await SendTextAsync(token, HttpMethod.Put,
            $"{ApiBase}/repos/{owner}/{repo}/pulls/{number}/merge", ct, content);
        if (text is null) return (status, false, null, null);
        try
        {
            using var doc = JsonDocument.Parse(text);
            var success2xx = (int)status is >= 200 and <= 299;
            return (status,
                success2xx && doc.RootElement.TryGetProperty("merged", out var m) && m.GetBoolean(),
                GetString(doc.RootElement, "sha"), GetString(doc.RootElement, "message"));
        }
        catch (JsonException) { return (status, false, null, text); }
    }

    /// <summary>Remove branch remota depois de merge bem-sucedido.</summary>
    public async Task<bool> DeleteBranchAsync(
        string userId, string owner, string repo, string branch, CancellationToken ct)
    {
        var token = await GetTokenAsync(userId, ct);
        if (token is null) return false;
        var (status, _) = await SendTextAsync(token, HttpMethod.Delete,
            $"{ApiBase}/repos/{owner}/{repo}/git/refs/heads/{EscapeGitRef(branch)}", ct);
        return status is HttpStatusCode.NoContent or HttpStatusCode.OK;
    }

    /// <summary>
    /// Escapa Git referência.
    /// </summary>
    private static string EscapeGitRef(string gitRef) =>
        string.Join('/', gitRef.Split('/').Select(Uri.EscapeDataString));

    /// <summary>
    /// Analisa os dados de uma pull request ou operação SCM.
    /// </summary>
    private static ScmPullInfo ParseScmPull(JsonElement pr) => new(
        GetInt(pr, "number"), GetString(pr, HtmlUrlProperty) ?? string.Empty,
        GetNestedString(pr, "head", "ref") ?? string.Empty,
        GetNestedString(pr, "head", "sha") ?? string.Empty,
        GetNestedString(pr, "base", "ref") ?? string.Empty,
        pr.TryGetProperty("draft", out var d) && d.GetBoolean(),
        pr.TryGetProperty("mergeable", out var m) && m.ValueKind == JsonValueKind.True,
        GetString(pr, "title") ?? string.Empty,
        pr.TryGetProperty("head", out var head) && head.ValueKind == JsonValueKind.Object
            ? GetNestedString(head, "repo", "full_name") ?? string.Empty
            : string.Empty);

    /// <summary>
    /// Envia texto de forma assíncrona.
    /// </summary>
    private async Task<(HttpStatusCode Status, string? Text)> SendTextAsync(
        string token, HttpMethod method, string uri, CancellationToken ct, HttpContent? content = null)
    {
        var client = httpFactory.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(method, uri);
        request.Content = content;
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.UserAgent.ParseAdd("OpenWebUI-NET");
        using var response = await client.SendAsync(request, ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(ct));
    }

    /// <summary>
    /// Envia os dados informados de forma assíncrona.
    /// </summary>
    private async Task<JsonDocument?> SendAsync(
        string token, HttpMethod method, string uri, CancellationToken ct)
    {
        var (_, doc) = await SendStatusAsync(token, method, uri, ct);
        return doc;
    }

    /// <summary><see cref="SendAsync"/> que também devolve o status HTTP (401/403 importam).</summary>
    private async Task<(HttpStatusCode Status, JsonDocument? Doc)> SendStatusAsync(
        string token, HttpMethod method, string uri, CancellationToken ct,
        HttpContent? content = null)
    {
        var client = httpFactory.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(method, uri);
        request.Content = content;
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.UserAgent.ParseAdd("OpenWebUI-NET");
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            return (response.StatusCode, null);
        }

        return (response.StatusCode,
            await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: ct));
    }
}

/// <summary>Metadados mínimos de PR para automação SCM.</summary>
public sealed record ScmPullInfo(
    int Number, string Url, string HeadRef, string HeadSha, string BaseRef,
    bool Draft, bool Mergeable, string Title, string HeadRepoFullName);
