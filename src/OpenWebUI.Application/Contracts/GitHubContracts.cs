namespace OpenWebUI.Application.Contracts;

/// <summary>Status da integração GitHub do usuário (token nunca retorna).</summary>
/// <param name="Configured">Se há um token salvo.</param>
/// <param name="Login">Login do GitHub validado, quando configurado.</param>
/// <param name="Source">
/// Camada que forneceu o token (SPEC-20261014-config-layers RF-003):
/// <c>user</c> (PAT próprio) ou <c>global</c> (default do admin).
/// </param>
public sealed record GitHubConfigResponse(
    bool Configured, string? Login, string? Source = null);

/// <summary>Salva o token GitHub do usuário.</summary>
/// <param name="Token">Personal access token (repo scope).</param>
public sealed record GitHubTokenRequest(string? Token);

/// <summary>Repositório do usuário no GitHub.</summary>
/// <param name="FullName">Slug owner/repo.</param>
/// <param name="Name">Nome curto do repositório.</param>
/// <param name="Private">Visibilidade privada.</param>
/// <param name="DefaultBranch">Branch padrão.</param>
/// <param name="HtmlUrl">URL web do repositório.</param>
/// <param name="Description">Descrição opcional.</param>
/// <param name="UpdatedAt">Última atualização (ISO 8601).</param>
public sealed record GitHubRepoResponse(
    string FullName, string Name, bool Private, string DefaultBranch,
    string HtmlUrl, string? Description, string? UpdatedAt);

/// <summary>Branches de um repositório.</summary>
/// <param name="DefaultBranch">Branch padrão do repositório.</param>
/// <param name="Branches">Nomes das branches.</param>
public sealed record GitHubBranchesResponse(string DefaultBranch, IReadOnlyList<string> Branches);

/// <summary>Repositório vinculado ao workspace do usuário.</summary>
/// <param name="Repo">Slug owner/repo (null quando não vinculado).</param>
/// <param name="Branch">Branch aberta.</param>
/// <param name="Dir">Diretório do checkout dentro do workspace.</param>
public sealed record WorkspaceRepoResponse(
    string? Repo, string? Branch, string? Dir, string? TestCommand = null,
    string? FormatCommand = null);

/// <summary>Vincula/abre um repositório + branch no workspace.</summary>
/// <param name="Repo">Slug owner/repo.</param>
/// <param name="Branch">Branch a abrir.</param>
public sealed record WorkspaceRepoOpenRequest(
    string? Repo, string? Branch, string? TestCommand = null, string? FormatCommand = null);

/// <summary>Binding persistido do repositório do workspace (kv por usuário).</summary>
/// <param name="Repo">Slug owner/repo.</param>
/// <param name="Branch">Branch selecionada.</param>
/// <param name="Dir">Subdiretório do checkout dentro do workspace.</param>
/// <param name="TestCommand">Comando de teste customizado (override da detecção por manifesto — SPEC-20261009-ide-mentions-tests).</param>
/// <param name="FormatCommand">Format hook por-repo (SPEC-20261009-worktree-format-hooks) — override do global <c>Format:Command</c>.</param>
/// <param name="IsRepoVerified">True apenas quando o binding foi aberto pela aplicação contra o clone canônico do slug; clone customizado não prova acesso à wiki organizacional.</param>
public sealed record WorkspaceRepoBinding(
    string Repo, string Branch, string Dir, string? TestCommand = null,
    string? FormatCommand = null,
    /// <summary>Visibilidade confirmada no GitHub; null = desconhecida/privada por segurança.</summary>
    bool? IsPublic = null,
    bool IsRepoVerified = false);

/// <summary>Aplica o diff do worktree de uma run no workdir compartilhado (RF-002).</summary>
/// <param name="RunId">Id da run cujo worktree deve ser mergeado.</param>
public sealed record MergeWorktreeRequest(string? RunId);

/// <summary>Resultado do merge worktree → workdir.</summary>
/// <param name="Merged">True quando tudo aplicou e o worktree foi removido.</param>
/// <param name="Applied">Arquivos aplicados com sucesso.</param>
/// <param name="Conflicts">Arquivos com conflito (nunca aplicados à força).</param>
/// <param name="Error">Erro inesperado.</param>
public sealed record MergeWorktreeResponse(
    bool Merged, IReadOnlyList<string> Applied, IReadOnlyList<string> Conflicts,
    string? Error = null);

/// <summary>Rollup dos checks de CI de um pull request (SPEC-20261009-pr-ci-panel).</summary>
/// <param name="Total">Total de checks (status contexts + check runs).</param>
/// <param name="Passing">Checks verdes (success/neutral/skipped).</param>
/// <param name="Failing">Checks falhos (failure/error/timed_out/cancelled/action_required).</param>
/// <param name="Pending">Checks em andamento (pending/queued/in_progress/stale).</param>
/// <param name="State">Estado agregado: <c>success</c> | <c>failure</c> | <c>pending</c>.</param>
public sealed record WorkspacePrChecksResponse(
    int Total, int Passing, int Failing, int Pending, string State);

/// <summary>Pull request aberto do repositório vinculado.</summary>
/// <param name="Number">Número do PR.</param>
/// <param name="Title">Título.</param>
/// <param name="Author">Login do autor.</param>
/// <param name="HeadRef">Branch de origem.</param>
/// <param name="UpdatedAt">Última atualização (ISO 8601).</param>
/// <param name="Url">URL web do PR.</param>
/// <param name="Draft">Se é rascunho.</param>
/// <param name="Checks">Rollup de CI do head.</param>
public sealed record WorkspacePullResponse(
    int Number, string Title, string? Author, string? HeadRef,
    string? UpdatedAt, string Url, bool Draft, WorkspacePrChecksResponse Checks);

/// <summary>Resposta de <c>GET /api/v1/workspace/repo/pulls</c>.</summary>
/// <param name="Github">false quando o GitHub está inacessível/sem auth.</param>
/// <param name="NeedsToken">true quando falta (ou expirou) o PAT do usuário.</param>
/// <param name="Pulls">PRs abertos do repo vinculado.</param>
public sealed record WorkspacePullsResponse(
    bool Github, bool NeedsToken, IReadOnlyList<WorkspacePullResponse> Pulls);

/// <summary>Detalhe de um PR (SPEC-20261128-gh-tools, `builtin:gh_view`).</summary>
/// <param name="Github">false quando o GitHub está inacessível/sem auth.</param>
/// <param name="NeedsToken">true quando falta (ou expirou) o PAT.</param>
/// <param name="NotFound">true quando o número não existe no repo.</param>
public sealed record WorkspacePullDetailResponse(
    bool Github, bool NeedsToken, bool NotFound,
    WorkspacePullResponse? Pull, string? Body,
    int ChangedFiles, int Additions, int Deletions, bool Mergeable);

/// <summary>Diff de um PR (SPEC-20261128-gh-diff-comment, `builtin:gh_diff`).</summary>
/// <param name="Github">false quando o GitHub está inacessível/sem auth.</param>
/// <param name="NeedsToken">true quando falta (ou expirou) o PAT.</param>
/// <param name="NotFound">true quando o número não existe no repo.</param>
/// <param name="Diff">Patch montado por arquivo, possivelmente truncado.</param>
/// <param name="Truncated">true quando o cap local/paginação cortou conteúdo.</param>
/// <param name="Files">Arquivos/patches estruturados da primeira página, quando disponíveis.</param>
public sealed record WorkspacePullDiffResponse(
    bool Github, bool NeedsToken, bool NotFound, string? Diff, bool Truncated,
    IReadOnlyList<GitHubPullFile>? Files = null);

/// <summary>Resultado de comentário em PR (`builtin:gh_comment`).</summary>
/// <param name="Github">false quando o GitHub está inacessível/sem auth.</param>
/// <param name="NeedsToken">true quando falta (ou expirou) o PAT.</param>
/// <param name="Created">true quando o comentário foi criado.</param>
/// <param name="Url">URL web do comentário criado.</param>
public sealed record WorkspacePullCommentResponse(
    bool Github, bool NeedsToken, bool Created, string? Url);

/// <summary>Arquivo do PR retornado pela API de arquivos do GitHub.</summary>
/// <param name="Path">Caminho relativo atual no repositório.</param>
/// <param name="Status">Status do arquivo no diff (added/modified/removed/renamed).</param>
/// <param name="Patch">Patch textual do arquivo; null em binário/arquivo grande omitido pelo GitHub.</param>
public sealed record GitHubPullFile(
    string Path,
    string Status,
    string? Patch);

/// <summary>Comentário de issue/PR retornado pela API do GitHub.</summary>
/// <param name="Id">Id numérico estável do comentário.</param>
/// <param name="Body">Corpo markdown.</param>
/// <param name="Author">Login do autor do comentário.</param>
/// <param name="IsActive">false quando a API identifica review comment outdated;
/// null quando desconhecido/não aplicável.</param>
public sealed record GitHubIssueCommentResponse(
    long Id, string? Body, string? Author, bool? IsActive = null);

/// <summary>Resultado da listagem de comentários de um PR.</summary>
/// <param name="Github">false quando o GitHub está inacessível/sem auth.</param>
/// <param name="NeedsToken">true quando falta (ou expirou) o PAT.</param>
/// <param name="Comments">Comentários lidos (até 1000, em ordem da API).</param>
public sealed record GitHubIssueCommentListResponse(
    bool Github, bool NeedsToken, IReadOnlyList<GitHubIssueCommentResponse> Comments);

/// <summary>Resultado de update de comentário existente.</summary>
/// <param name="Github">false quando o GitHub está inacessível/sem auth.</param>
/// <param name="NeedsToken">true quando falta (ou expirou) o PAT.</param>
/// <param name="Success">true quando a mutação foi aceita.</param>
/// <param name="Url">URL web do comentário atualizado.</param>
/// <param name="StatusCode">Status HTTP observado quando disponível, para auditoria sem corpo sensível.</param>
/// <param name="Id">Id numérico do recurso criado/atualizado quando retornado pela API.</param>
public sealed record GitHubIssueCommentMutationResponse(
    bool Github, bool NeedsToken, bool Success, string? Url, int? StatusCode = null,
    long? Id = null);

/// <summary>Resultado da criação de uma Pull Request Review formal.</summary>
/// <param name="Github">false quando o GitHub está inacessível/sem auth.</param>
/// <param name="NeedsToken">true quando falta (ou expirou) o PAT.</param>
/// <param name="Success">true quando a review foi aceita.</param>
/// <param name="Url">URL web da review criada.</param>
/// <param name="StatusCode">Status HTTP observado quando disponível, para auditoria sem corpo sensível.</param>
/// <param name="Id">Id numérico da review quando retornado pela API.</param>
public sealed record GitHubPullReviewMutationResponse(
    bool Github, bool NeedsToken, bool Success, string? Url, int? StatusCode = null,
    long? Id = null);
