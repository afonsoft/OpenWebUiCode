using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Sandbox;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>Fecha o ciclo SCM do agente com operações git/GitHub estruturadas.</summary>
public sealed class ScmLoopBuiltinTool(
    WorkspaceRepoService repos,
    GitHubService github,
    ConfigService config,
    AgentSecretsEnvService? agentEnv = null) : IBuiltinChatTool
{
    private const string StatusAction = "status";
    private const string RevParseCommand = "rev-parse";
    private const string RemoteCommand = "remote";
    private const string GetUrlSubcommand = "get-url";
    private const string OriginRemote = "origin";
    private const string QuietOption = "--quiet";
    private const string VerifyOption = "--verify";
    private const string FfOnlyMode = "ff-only";
    private const string RebaseMode = "rebase";
    private const string MergeMethod = "merge";

    public string Name => "scm_loop";
    public string Description =>
        "Run the structured source-control loop: status, branch, commit, push, PR, checks, merge, safe sync/conflict handling and commit split planning. Never force-pushes or bypasses hooks.";
    public ApprovalTier Tier => ApprovalTier.Exec;
    public string ParametersJson => """
        {"type":"object","properties":{
          "action":{"type":"string","enum":["status","prepare_branch","commit","push","open_pr","checks","merge_pr","sync_branch","conflict_status","finish_sync","abort_sync","split_plan"]},
          "slug":{"type":"string"},"message":{"type":"string"},
          "files":{"type":"array","items":{"type":"string"}},"all":{"type":"boolean"},
          "title":{"type":"string"},"body":{"type":"string"},"base":{"type":"string"},"draft":{"type":"boolean"},
          "number":{"type":"integer"},"waitSeconds":{"type":"integer"},
          "method":{"type":"string","enum":["merge","squash","rebase"]},"deleteBranch":{"type":"boolean"},"confirm":{"type":"boolean"},"setUpstream":{"type":"boolean"},
          "mode":{"type":"string","enum":["ff-only","rebase"]},"onto":{"type":"string"},"groups":{"type":"array","items":{"type":"object"}}
        },"required":["action"]}
        """;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public async Task<BuiltinToolResult> ExecuteAsync(JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var action = ReadString(args, "action") ?? string.Empty;
        IReadOnlyCollection<string>? secrets = null;
        try
        {
            var agent = agentEnv is null ? AgentEnv.Empty : await agentEnv.BuildAsync(context.UserId, UserSecretsService.ScmScope, ct);
            secrets = agent.SecretsToScrub;
            var workdir = context.WorkspacePath;
            var binding = await repos.ResolveEffectiveBindingAsync(
                context.UserId, context.ChatId, ct);
            object? outcome = action switch
            {
                StatusAction => await StatusAsync(workdir, binding?.Branch, ct),
                "prepare_branch" => await PrepareBranchAsync(workdir, ReadString(args, "slug") ?? "task", ct),
                "commit" => await CommitAsync(workdir, args, context, ct),
                "push" => await PushAsync(workdir, args, agent.Vars, binding, ct),
                "open_pr" => await OpenPrAsync(workdir, binding, args, context.UserId, ct),
                "checks" => await ChecksAsync(workdir, binding, args, context.UserId, ct),
                "merge_pr" => await MergePrAsync(workdir, binding, args, context.UserId, ct),
                "sync_branch" => await SyncBranchAsync(workdir, args, context.UserId, ct),
                "conflict_status" => await ConflictStatusAsync(workdir, context.UserId, ct),
                "finish_sync" => await FinishSyncAsync(workdir, context.UserId, ct),
                "abort_sync" => await AbortSyncAsync(workdir, args, context.UserId, ct),
                "split_plan" => await SplitPlanAsync(workdir, args, ct),
                _ => new ScmOutcome(false, Error: $"action '{action}' desconhecida"),
            };
            return Result(action, (ScmOutcome)outcome, secrets);
        }
        catch (ArgumentException ex)
        {
            var validationError = ScrubText(ex.Message, secrets);
            return new BuiltinToolResult(validationError ?? ex.Message, new { action, success = false, error = validationError }, Refused: true);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            return new BuiltinToolResult(
                $"scm_loop {action}: erro — timeout ou operação cancelada internamente",
                new { action, success = false, error = ex.Message },
                Refused: true);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or InvalidOperationException)
        {
            return new BuiltinToolResult(
                $"scm_loop {action}: erro — {ScrubText(ex.Message, secrets)}",
                new { action, success = false, error = ScrubText(ex.Message, secrets) },
                Refused: true);
        }
    }

    /// <summary>
    /// Obtém o status atual de forma assíncrona.
    /// </summary>
    private async Task<ScmOutcome> StatusAsync(string workdir, string? defaultBranch, CancellationToken ct)
    {
        var probe = await Git(workdir, ct, RevParseCommand, "--show-toplevel");
        if (!probe.Ok || !SamePath(probe.Out.Trim(), workdir))
            return new ScmOutcome(false, new
            {
                isRepo = false, branch = (string?)null, detached = false, protectedBranch = false,
                dirty = false, ahead = 0, behind = 0, remote = (string?)null,
                remoteSlug = (string?)null, defaultBranch
            }, Error: "workdir não é raiz de repositório git");
        defaultBranch ??= await InferDefaultBranchAsync(workdir, ct);
        var branch = (await Git(workdir, ct, RevParseCommand, "--abbrev-ref", "HEAD")).Out.Trim();
        var dirty = !string.IsNullOrWhiteSpace((await Git(workdir, ct, StatusAction, "--porcelain")).Out);
        var upstream = await Git(workdir, ct, RevParseCommand, "--abbrev-ref", "--symbolic-full-name", "@{upstream}");
        int ahead = 0, behind = 0;
        if (upstream.Ok)
        {
            var counts = (await Git(workdir, ct, "rev-list", "--left-right", "--count", "HEAD...@{upstream}")).Out.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (counts.Length == 2) { int.TryParse(counts[0], out ahead); int.TryParse(counts[1], out behind); }
        }
        var remote = SanitizeRemote((await Git(workdir, ct, RemoteCommand, GetUrlSubcommand, OriginRemote)).Out.Trim());
        var slug = GitHubSlug(remote);
        var isProtected = ProtectedSet(await config.GetAsync<string?>("git.protectedBranches", null, ct)).Contains(branch);
        return new ScmOutcome(true, new
        {
            isRepo = true, branch, detached = branch == "HEAD", protectedBranch = isProtected,
            dirty, ahead, behind, remote, remoteSlug = slug, defaultBranch }, Branch: branch,
            ProtectedBranch: isProtected, DefaultBranch: defaultBranch);
    }

    /// <summary>
    /// Infere padrão branch de forma assíncrona.
    /// </summary>
    private static async Task<string?> InferDefaultBranchAsync(string workdir, CancellationToken ct)
    {
        var remoteHead = await Git(workdir, ct, "symbolic-ref", QuietOption, "--short", "refs/remotes/origin/HEAD");
        if (remoteHead.Ok && remoteHead.Out.Trim().StartsWith("origin/", StringComparison.Ordinal))
            return remoteHead.Out.Trim()["origin/".Length..];
        foreach (var candidate in new[] { "main", "master" })
        {
            if ((await Git(workdir, ct, RevParseCommand, VerifyOption, QuietOption, $"refs/heads/{candidate}")).Ok)
                return candidate;
        }
        var configured = await Git(workdir, ct, "config", "--get", "init.defaultBranch");
        return configured.Ok && !string.IsNullOrWhiteSpace(configured.Out) ? configured.Out.Trim() : "main";
    }

    /// <summary>
    /// Prepara branch de forma assíncrona.
    /// </summary>
    private async Task<ScmOutcome> PrepareBranchAsync(string workdir, string slug, CancellationToken ct)
    {
        var status = await StatusAsync(workdir, null, ct);
        if (!status.Success) return status;
        var branch = status.Branch!;
        var protectedSet = ProtectedSet(await config.GetAsync<string?>("git.protectedBranches", null, ct));
        if (branch != "HEAD" && !protectedSet.Contains(branch))
            return new ScmOutcome(true, new { branch, created = false, reused = true }, Branch: branch);
        var clean = Regex.Replace(slug.ToLowerInvariant(), "[^a-z0-9]+", "-", RegexOptions.None, RegexDefaults.MatchTimeout).Trim('-');
        if (clean.Length == 0) clean = "task";
        var baseName = $"feature/agent-{DateTime.UtcNow:yyyyMMdd}-{clean[..Math.Min(40, clean.Length)]}";
        var name = baseName;
        for (var i = 2; await Git(workdir, ct, RevParseCommand, VerifyOption, QuietOption, $"refs/heads/{name}") is { Ok: true }; i++)
            name = $"{baseName}-{i}";
        var checkout = await Git(workdir, ct, "checkout", "-b", name);
        return checkout.Ok
            ? new ScmOutcome(true, new { branch = name, created = true, reused = false, previous = branch }, Branch: name)
            : new ScmOutcome(false, Branch: branch, Error: checkout.Err);
    }

    /// <summary>Staging do commit: valida paths dentro do workspace e fora da
    /// lista de segredos, verifica o staged antes/depois do add e devolve o
    /// outcome de erro quando qualquer guarda falha — null quando staged ok.</summary>
    private async Task<ScmOutcome?> StageForCommitAsync(
        string workdir, IReadOnlyList<string> files, bool all, string? branch,
        CancellationToken ct)
    {
        if (files.Count > 0)
        {
            foreach (var file in files) ValidateInside(workdir, file);
            if (files.FirstOrDefault(SecretPathGuard.IsSecretPath) is { } secretFile)
                return new ScmOutcome(false, Branch: branch, Error: SecretPathGuard.BlockMessage(secretFile));
        }
        if (await SecretStagedAsync(workdir, ct) is { } secretStaged)
            return new ScmOutcome(false, Branch: branch, Error: secretStaged);
        if (files.Count > 0)
        {
            var addArgs = new List<string> { "add", "--" }.Concat(files).ToArray();
            var add = await Git(workdir, ct, addArgs);
            if (!add.Ok) return new ScmOutcome(false, Branch: branch, Error: add.Err);
        }
        else if (all)
        {
            var candidates = (await Git(workdir, ct, "ls-files", "--modified", "--others", "--exclude-standard")).Out
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (candidates.FirstOrDefault(SecretPathGuard.IsSecretPath) is { } secretCandidate)
                return new ScmOutcome(false, Branch: branch, Error: SecretPathGuard.BlockMessage(secretCandidate));
            var add = await Git(workdir, ct, "add", "-A");
            if (!add.Ok) return new ScmOutcome(false, Branch: branch, Error: add.Err);
        }
        if (await SecretStagedAsync(workdir, ct) is { } secretAfterAdd)
            return new ScmOutcome(false, Branch: branch, Error: secretAfterAdd);
        return null;
    }

    /// <summary>
    /// Confirma a operação de forma assíncrona.
    /// </summary>
    private async Task<ScmOutcome> CommitAsync(string workdir, JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var message = ReadString(args, "message");
        if (string.IsNullOrWhiteSpace(message)) throw new ArgumentException("commit exige 'message'.");
        if (message.Length > 240) throw new ArgumentException("message deve ter no máximo 240 caracteres.");
        var status = await StatusAsync(workdir, null, ct);
        if (!status.Success) return status;
        if (status.ProtectedBranch)
            return new ScmOutcome(false, Branch: status.Branch, Error: "branch protegida — execute prepare_branch antes de commitar");
        if (status.Branch == "HEAD")
            return new ScmOutcome(false, Branch: status.Branch, Error: "HEAD detached — execute prepare_branch antes de commitar");
        var files = ReadStringArray(args, "files");
        var all = ReadBool(args, "all", true);
        if (await StageForCommitAsync(workdir, files, all, status.Branch, ct) is { } stageError)
            return stageError;
        var commit = await CommitInSandboxAsync(workdir, context, message, ct);
        if (!commit.Ok) return new ScmOutcome(false, Branch: status.Branch, Error: Limit(commit.Err + commit.Out));
        var sha = (await Git(workdir, ct, RevParseCommand, "HEAD")).Out.Trim();
        return new ScmOutcome(true, new { branch = status.Branch, sha, committed = true }, Branch: status.Branch, Sha: sha);
    }

    /// <summary>
    /// Executa a operação assíncrona de segredo staged.
    /// </summary>
    private static async Task<string?> SecretStagedAsync(string workdir, CancellationToken ct)
    {
        var scan = await Git(workdir, ct, "diff", "--cached", "--name-only", "-z");
        if (scan.Out.Length >= 16_000)
            return "lista staged grande demais para verificação segura de segredos — use files explícitos";
        var secret = scan.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(SecretPathGuard.IsSecretPath);
        return secret is null ? null : SecretPathGuard.BlockMessage(secret) + " O arquivo está staged.";
    }

    /// <summary>
    /// Confirma in sandbox de forma assíncrona.
    /// </summary>
    private async Task<GitOut> CommitInSandboxAsync(string workdir, BuiltinToolContext context, string message, CancellationToken ct)
    {
        var gitCommon = (await Git(workdir, ct, RevParseCommand, "--git-common-dir")).Out.Trim();
        var commonDir = Path.GetFullPath(Path.IsPathRooted(gitCommon) ? gitCommon : Path.Join(workdir, gitCommon));
        var workspaceRoot = Path.GetFullPath(repos.WorkspaceRoot(context.UserId));
        if (!IsUnder(commonDir, workdir) && !IsUnder(commonDir, workspaceRoot))
            throw new ArgumentException("metadados git fora do workspace autorizado.");
        var gitArgs = new[]
        {
            "-c", "user.name=OpenWebUI Agent", "-c", "user.email=agent@openwebui.local",
            "commit", "-m", message,
        };
        if (!BwrapBuilder.IsAvailable)
            return await Git(workdir, ct, gitArgs);
        var argv = new[] { ExecutableResolver.Resolve("git"), "-c", "safe.directory=*" }.Concat(gitArgs).ToArray();
        var command = string.Join(' ', argv.Select(ShellQuote));
        var boxed = await SandboxExec.RunAsync(
            Name, command, context, config, TimeSpan.FromSeconds(30),
            extraWriteScopes: [commonDir], ct: ct);
        return new GitOut(boxed.Outcome.ExitCode == 0, string.Empty, boxed.Outcome.Output);
    }

    /// <summary>
    /// Verifica se under atende à condição esperada.
    /// </summary>
    private static bool IsUnder(string path, string root) =>
        Path.GetFullPath(path).StartsWith(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
        || SamePath(path, root);

    /// <summary>
    /// Escapa um valor para uso seguro em comando shell.
    /// </summary>
    private static string ShellQuote(string value) =>
        "'" + value.Replace("'", "'\''", StringComparison.Ordinal) + "'";

    /// <summary>Resolve o target do sync: fetch com prune, preferência pelo
    /// ref remoto quando o onto não foi explícito e verificação de existência
    /// do commit. Devolve o outcome de erro quando fetch/target falham.</summary>
    private async Task<(string? Target, string BeforeSha, ScmOutcome? Error)> ResolveSyncTargetAsync(
        string workdir, string? requestedOnto, string ontoBranch, string? branch,
        CancellationToken ct)
    {
        var beforeSha = (await Git(workdir, ct, RevParseCommand, "HEAD")).Out.Trim();
        var fetch = await Git(workdir, ct, "fetch", OriginRemote, "--prune");
        if (!fetch.Ok)
            return (null, beforeSha, new ScmOutcome(false, Branch: branch, Sha: beforeSha,
                Error: Limit(fetch.Err + fetch.Out)));

        var target = requestedOnto is not null
            ? ontoBranch
            : (await Git(workdir, ct, RevParseCommand, VerifyOption, QuietOption, $"refs/remotes/origin/{ontoBranch}")).Ok
                ? $"origin/{ontoBranch}"
                : ontoBranch;
        if (!(await Git(workdir, ct, RevParseCommand, VerifyOption, QuietOption, target + "^{commit}")).Ok)
            return (null, beforeSha, new ScmOutcome(false, Branch: branch, Sha: beforeSha,
                Error: $"onto '{target}' não existe"));
        return (target, beforeSha, null);
    }

    /// <summary>
    /// Sincroniza branch de forma assíncrona.
    /// </summary>
    private async Task<ScmOutcome> SyncBranchAsync(string workdir, JsonElement args, string userId, CancellationToken ct)
    {
        var status = await StatusAsync(workdir, null, ct);
        if (!status.Success) return status;
        if (status.ProtectedBranch)
            return new ScmOutcome(false, Branch: status.Branch, Error: "sync em branch protegida recusado — execute prepare_branch");
        if (status.Branch == "HEAD")
            return new ScmOutcome(false, Branch: status.Branch, Error: "sync com HEAD detached recusado — execute prepare_branch");
        var dirty = !string.IsNullOrWhiteSpace((await Git(workdir, ct, StatusAction, "--porcelain")).Out);
        if (dirty)
            return new ScmOutcome(false, Branch: status.Branch, Error: "worktree dirty — commit/stash/descarte antes de sync_branch");
        var currentState = await ReadSyncStateAsync(workdir, repos.WorkspaceRoot(userId), ct);
        if (currentState.InProgress)
            return new ScmOutcome(false, Branch: status.Branch, Error: $"{currentState.Operation} já está em andamento — use finish_sync ou abort_sync");

        var mode = ReadString(args, "mode") ?? FfOnlyMode;
        if (mode is not (FfOnlyMode or RebaseMode)) throw new ArgumentException("mode inválido — use ff-only ou rebase.");
        var requestedOnto = ReadString(args, "onto")?.Trim();
        var ontoBranch = string.IsNullOrWhiteSpace(requestedOnto)
            ? status.DefaultBranch ?? "main"
            : requestedOnto;
        if (ontoBranch.StartsWith('-') || ontoBranch.Any(char.IsWhiteSpace))
            throw new ArgumentException("onto inválido.");
        var (target, beforeSha, targetError) = await ResolveSyncTargetAsync(
            workdir, requestedOnto, ontoBranch, status.Branch, ct);
        if (targetError is not null)
            return targetError;

        if ((await Git(workdir, ct, "merge-base", "--is-ancestor", target!, "HEAD")).Ok)
        {
            return new ScmOutcome(true, new
            {
                synced = false, alreadyUpToDate = true, mode, branch = status.Branch, onto = target,
                beforeSha, afterSha = beforeSha, state = "up-to-date"
            }, Branch: status.Branch, Sha: beforeSha);
        }

        if (mode == FfOnlyMode
            && !(await Git(workdir, ct, "merge-base", "--is-ancestor", "HEAD", target!)).Ok)
        {
            return new ScmOutcome(false, new
            {
                synced = false, alreadyUpToDate = false, mode, branch = status.Branch, onto = target,
                beforeSha, afterSha = beforeSha, state = "diverged"
            }, Branch: status.Branch, Sha: beforeSha,
                Error: "branch divergiu — mode=ff-only não faz merge/rebase implícito");
        }

        var operation = mode == FfOnlyMode
            ? await Git(workdir, ct, MergeMethod, "--ff-only", target!)
            : await GitWithEnv(workdir, ct, NonInteractiveGitEnv(), RebaseMode, target!);
        var state = await ReadSyncStateAsync(workdir, repos.WorkspaceRoot(userId), ct);
        var afterSha = (await Git(workdir, ct, RevParseCommand, "HEAD")).Out.Trim();
        if (!operation.Ok && state.InProgress)
        {
            return new ScmOutcome(false, new
            {
                synced = false, alreadyUpToDate = false, mode, branch = status.Branch, onto = target,
                beforeSha, afterSha, state = "conflicted", conflicts = state.Files.Select(f => new { path = f.Path, status = f.Status }).ToArray()
            }, Branch: status.Branch, Sha: afterSha,
                Error: $"{mode} encontrou conflito — resolva os arquivos e use finish_sync, ou abort_sync");
        }
        if (!operation.Ok)
        {
            return new ScmOutcome(false, Branch: status.Branch, Sha: afterSha,
                Error: Limit(operation.Err + operation.Out));
        }

        return new ScmOutcome(true, new
        {
            synced = afterSha != beforeSha, alreadyUpToDate = false, mode, branch = status.Branch, onto = target,
            beforeSha, afterSha, state = "clean"
        }, Branch: status.Branch, Sha: afterSha);
    }

    /// <summary>
    /// Executa a operação assíncrona de conflict status.
    /// </summary>
    private async Task<ScmOutcome> ConflictStatusAsync(string workdir, string userId, CancellationToken ct)
    {
        var status = await StatusAsync(workdir, null, ct);
        if (!status.Success) return status;
        var state = await ReadSyncStateAsync(workdir, repos.WorkspaceRoot(userId), ct);
        return new ScmOutcome(true, new
        {
            inProgress = state.InProgress,
            operation = state.Operation,
            files = state.Files.Select(f => new { path = f.Path, status = f.Status }).ToArray(),
            canContinue = state.InProgress && state.Files.Count == 0,
            canAbort = state.InProgress,
        }, Branch: status.Branch);
    }

    /// <summary>
    /// Finaliza sincronização de forma assíncrona.
    /// </summary>
    private async Task<ScmOutcome> FinishSyncAsync(string workdir, string userId, CancellationToken ct)
    {
        var status = await StatusAsync(workdir, null, ct);
        if (!status.Success) return status;
        if (status.ProtectedBranch)
            return new ScmOutcome(false, Branch: status.Branch, Error: "operação de sync em branch protegida recusada");
        var state = await ReadSyncStateAsync(workdir, repos.WorkspaceRoot(userId), ct);
        if (!state.InProgress)
            return new ScmOutcome(false, Branch: status.Branch, Error: "nenhuma operação de sync em andamento");
        if (state.Files.Count > 0)
            return new ScmOutcome(false, Branch: status.Branch,
                Error: $"ainda há {state.Files.Count} arquivo(s) unmerged — resolva e rode git add antes de finish_sync");
        var beforeSha = (await Git(workdir, ct, RevParseCommand, "HEAD")).Out.Trim();
        var operation = state.Operation == RebaseMode
            ? await GitWithEnv(workdir, ct, NonInteractiveGitEnv(), RebaseMode, "--continue")
            : await GitWithEnv(workdir, ct, NonInteractiveGitEnv(), "commit", "--no-edit");
        var afterState = await ReadSyncStateAsync(workdir, repos.WorkspaceRoot(userId), ct);
        var afterSha = (await Git(workdir, ct, RevParseCommand, "HEAD")).Out.Trim();
        if (!operation.Ok)
        {
            return new ScmOutcome(false, new
            {
                finished = false, operation = state.Operation, beforeSha, afterSha,
                state = afterState.InProgress ? "conflicted" : "error",
                conflicts = afterState.Files.Select(f => new { path = f.Path, status = f.Status }).ToArray(),
            }, Branch: status.Branch, Sha: afterSha, Error: Limit(operation.Err + operation.Out));
        }
        return new ScmOutcome(true, new
        {
            finished = true, operation = state.Operation, beforeSha, afterSha,
            state = afterState.InProgress ? afterState.Operation : "clean",
        }, Branch: status.Branch, Sha: afterSha);
    }

    /// <summary>
    /// Interrompe sincronização de forma assíncrona.
    /// </summary>
    private async Task<ScmOutcome> AbortSyncAsync(string workdir, JsonElement args, string userId, CancellationToken ct)
    {
        var status = await StatusAsync(workdir, null, ct);
        if (!status.Success) return status;
        if (status.ProtectedBranch)
            return new ScmOutcome(false, Branch: status.Branch, Error: "operação de sync em branch protegida recusada");
        if (!args.TryGetProperty("confirm", out var confirm) || confirm.ValueKind is not JsonValueKind.True)
            return new ScmOutcome(false, Branch: status.Branch, Error: "abort_sync exige confirm=true");
        var state = await ReadSyncStateAsync(workdir, repos.WorkspaceRoot(userId), ct);
        if (!state.InProgress)
            return new ScmOutcome(false, Branch: status.Branch, Error: "nenhuma operação de sync em andamento");
        var beforeSha = (await Git(workdir, ct, RevParseCommand, "HEAD")).Out.Trim();
        var operation = state.Operation == RebaseMode
            ? await Git(workdir, ct, RebaseMode, "--abort")
            : await Git(workdir, ct, MergeMethod, "--abort");
        var afterSha = (await Git(workdir, ct, RevParseCommand, "HEAD")).Out.Trim();
        if (!operation.Ok)
            return new ScmOutcome(false, Branch: status.Branch, Sha: afterSha, Error: Limit(operation.Err + operation.Out));
        return new ScmOutcome(true, new
        {
            aborted = true, operation = state.Operation, beforeSha, afterSha, state = "clean"
        }, Branch: status.Branch, Sha: afterSha);
    }

    /// <summary>
    /// Divide plano de forma assíncrona.
    /// </summary>
    private async Task<ScmOutcome> SplitPlanAsync(string workdir, JsonElement args, CancellationToken ct)
    {
        var status = await StatusAsync(workdir, null, ct);
        if (!status.Success) return status;
        var changed = await ChangedPathsAsync(workdir, ct);
        var requested = ReadRequestedGroups(workdir, args, changed, out var validationError);
        if (validationError is not null)
            return new ScmOutcome(false, Branch: status.Branch, Error: validationError);
        var groups = requested ?? InferSplitGroups(changed);
        var grouped = groups.SelectMany(g => g.Files).ToHashSet(StringComparer.Ordinal);
        var unmatched = changed.Where(path => !grouped.Contains(path)).ToArray();
        return new ScmOutcome(true, new
        {
            dryRun = true,
            groups = groups.Select(g => new { name = g.Name, files = g.Files, reason = g.Reason }).ToArray(),
            unmatched,
        }, Branch: status.Branch);
    }

    private sealed record SplitGroup(string Name, string[] Files, string Reason);

    /// <summary>
    /// Lê os dados de requested grupos.
    /// </summary>
    private static List<SplitGroup>? ReadRequestedGroups(string workdir, JsonElement args, IReadOnlyCollection<string> changed, out string? error)
    {
        error = null;
        if (!args.TryGetProperty("groups", out var element) || element.ValueKind is not JsonValueKind.Array)
            return null;
        var groups = new List<SplitGroup>();
        var order = 0;
        foreach (var item in element.EnumerateArray())
        {
            order++;
            if (item.ValueKind is not JsonValueKind.Object
                || !item.TryGetProperty("name", out var nameElement) || nameElement.ValueKind is not JsonValueKind.String
                || !item.TryGetProperty("files", out var filesElement) || filesElement.ValueKind is not JsonValueKind.Array)
            {
                error = $"group {order}: name/files são obrigatórios";
                return null;
            }
            var files = filesElement.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String
                ? x.GetString()!
                : throw new ArgumentException("groups.files deve conter apenas strings.")).ToArray();
            if (files.Length == 0)
            {
                error = $"group {order}: files vazio";
                return null;
            }
            foreach (var file in files)
            {
                ValidateInside(workdir, file);
                if (!changed.Contains(file))
                {
                    error = $"group {order}: arquivo '{file}' não está modificado no status";
                    return null;
                }
            }
            var name = nameElement.GetString()!.Trim();
            if (name.Length == 0 || name.Any(char.IsWhiteSpace))
            {
                error = $"group {order}: name inválido";
                return null;
            }
            if (groups.Any(g => string.Equals(g.Name, name, StringComparison.Ordinal)))
            {
                error = $"group {order}: name duplicado '{name}'";
                return null;
            }
            if (files.Distinct(StringComparer.Ordinal).Count() != files.Length
                || groups.SelectMany(g => g.Files).Intersect(files, StringComparer.Ordinal).Any())
            {
                error = $"group {order}: arquivo duplicado";
                return null;
            }
            groups.Add(new SplitGroup(name, files.OrderBy(x => x, StringComparer.Ordinal).ToArray(), "grupo explícito do caller"));
        }
        return groups.OrderBy(g => g.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// Infere split grupos.
    /// </summary>
    private static List<SplitGroup> InferSplitGroups(IReadOnlyCollection<string> changed) => changed
        .GroupBy(path => path.Contains('/') ? path.Split('/')[0] : "root", StringComparer.Ordinal)
        .OrderBy(g => g.Key, StringComparer.Ordinal)
        .Select(g => new SplitGroup(
            g.Key,
            g.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            g.Key == "root" ? "arquivos na raiz do repositório" : $"agrupamento determinístico por top-level path '{g.Key}'"))
        .ToList();

    /// <summary>
    /// Executa a operação assíncrona de changed paths.
    /// </summary>
    private static async Task<IReadOnlyCollection<string>> ChangedPathsAsync(string workdir, CancellationToken ct)
    {
        var status = await Git(workdir, ct, StatusAction, "--porcelain=v1", "-z", "--untracked-files=all");
        var entries = status.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var paths = new List<string>();
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (entry.Length < 4) continue;
            paths.Add(entry[3..]);
            if (entry[0] is 'R' or 'C' || entry[1] is 'R' or 'C') i++;
        }
        return paths.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
    }

    private sealed record ConflictFile(string Path, string Status);
    private sealed record SyncState(bool InProgress, string? Operation, IReadOnlyList<ConflictFile> Files);

    /// <summary>
    /// Lê os dados de sincronização estado de forma assíncrona.
    /// </summary>
    private static async Task<SyncState> ReadSyncStateAsync(string workdir, string workspaceRoot, CancellationToken ct)
    {
        var gitDirValue = (await Git(workdir, ct, RevParseCommand, "--git-dir")).Out.Trim();
        var gitDir = Path.GetFullPath(Path.IsPathRooted(gitDirValue) ? gitDirValue : Path.Join(workdir, gitDirValue));
        if (!IsUnder(gitDir, workdir) && !IsUnder(gitDir, workspaceRoot))
            throw new ArgumentException("metadados git fora do workspace autorizado.");
        var rebase = Directory.Exists(Path.Join(gitDir, "rebase-merge"))
            || Directory.Exists(Path.Join(gitDir, "rebase-apply"));
        var merge = File.Exists(Path.Join(gitDir, "MERGE_HEAD"));
        var operation = rebase ? RebaseMode : merge ? MergeMethod : null;
        var unmerged = await Git(workdir, ct, StatusAction, "--porcelain=v1", "-z", "--untracked-files=no");
        var files = unmerged.Out.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(entry => entry.Length >= 4 && entry[..2] is "DD" or "AU" or "UD" or "UA" or "DU" or "AA" or "UU")
            .OrderBy(x => x, StringComparer.Ordinal)
            .Select(entry => new ConflictFile(entry[3..], entry[..2]))
            .ToArray();
        return new SyncState(operation is not null, operation, files);
    }

    /// <summary>
    /// Retorna ambiente de non interactive Git.
    /// </summary>
    private static IReadOnlyDictionary<string, string> NonInteractiveGitEnv() => new Dictionary<string, string>
    {
        ["GIT_EDITOR"] = "true",
        ["GIT_SEQUENCE_EDITOR"] = "true",
    };

    /// <summary>
    /// Publica a operação de forma assíncrona.
    /// </summary>
    private async Task<ScmOutcome> PushAsync(
        string workdir, JsonElement args, IReadOnlyDictionary<string, string> env,
        WorkspaceRepoBinding? binding, CancellationToken ct)
    {
        var status = await StatusAsync(workdir, null, ct);
        if (!status.Success) return status;
        if (status.ProtectedBranch)
            return new ScmOutcome(false, Branch: status.Branch, Error: "push em branch protegida recusado");
        if (status.Branch == "HEAD")
            return new ScmOutcome(false, Branch: status.Branch, Error: "push com HEAD detached recusado — execute prepare_branch");
        if (binding is not null)
        {
            var remote = (await Git(workdir, ct, RemoteCommand, GetUrlSubcommand, OriginRemote)).Out.Trim();
            if (!WorkspaceRepoService.IsCanonicalGitHubCloneUrl(binding.Repo, remote))
            {
                return new ScmOutcome(false, Branch: status.Branch,
                    Error: "push recusado — o remote origin não é o clone canônico "
                        + "do repositório vinculado");
            }
        }
        var setUpstream = ReadBool(args, "setUpstream", true);
        var push = setUpstream
            ? await GitWithEnv(workdir, ct, env, "push", "-u", OriginRemote, "HEAD")
            : await GitWithEnv(workdir, ct, env, "push", OriginRemote, "HEAD");
        return push.Ok
            ? new ScmOutcome(true, new { remote = OriginRemote, branch = status.Branch, refspec = $"HEAD:{status.Branch}", pushed = true, upstream = setUpstream ? $"origin/{status.Branch}" : null }, Branch: status.Branch)
            : new ScmOutcome(false, Branch: status.Branch, Error: Limit(push.Err + push.Out));
    }

    /// <summary>
    /// Abre PR de forma assíncrona.
    /// </summary>
    private async Task<ScmOutcome> OpenPrAsync(string workdir, WorkspaceRepoBinding? binding, JsonElement args, string userId, CancellationToken ct)
    {
        var status = await StatusAsync(workdir, binding?.Branch, ct);
        if (!status.Success) return status;
        var remote = (await Git(workdir, ct, RemoteCommand, GetUrlSubcommand, OriginRemote)).Out.Trim();
        var slug = binding?.Repo ?? GitHubSlug(SanitizeRemote(remote));
        if (slug?.Split('/') is not [var owner, var repo]) return new ScmOutcome(false, Error: "repo GitHub não identificado no binding/remote");
        var baseBranch = ReadString(args, "base") ?? binding?.Branch ?? status.DefaultBranch ?? "main";
        var head = status.Branch!;
        if (status.ProtectedBranch) return new ScmOutcome(false, Branch: head, Error: "open_pr em branch protegida recusado — execute prepare_branch");
        if (head == "HEAD") return new ScmOutcome(false, Branch: head, Error: "open_pr com HEAD detached recusado — execute prepare_branch");
        var existing = await github.FindOpenPullAsync(userId, owner, repo, head, baseBranch, ct);
        if (existing is not null)
            return new ScmOutcome(true, Pr(existing, true), Branch: head, PrNumber: existing.Number, PrUrl: existing.Url);
        var title = ReadString(args, "title") ?? (await Git(workdir, ct, "log", "-1", "--pretty=%s")).Out.Trim();
        if (string.IsNullOrWhiteSpace(title)) title = head;
        var body = ReadString(args, "body") ?? string.Empty;
        if (title.Length > 240 || body.Length > 32_000) return new ScmOutcome(false, Error: "title/body excedem limite");
        var draft = ReadBool(args, "draft", false);
        var created = await github.CreatePullAsync(userId, owner, repo, Limit(title), body, head, baseBranch, draft, ct);
        return created.Pull is not null
            ? new ScmOutcome(true, Pr(created.Pull, false, true), Branch: head, PrNumber: created.Pull.Number, PrUrl: created.Pull.Url)
            : new ScmOutcome(false, Branch: head, Error: created.Error ?? $"GitHub status {(int)created.Status}");
    }

    /// <summary>
    /// Retorna verificações de o item de forma assíncrona.
    /// </summary>
    private async Task<ScmOutcome> ChecksAsync(string workdir, WorkspaceRepoBinding? binding, JsonElement args, string userId, CancellationToken ct)
    {
        var resolved = await ResolvePrAsync(workdir, binding, args, userId, ct);
        if (resolved.Error is not null) return new ScmOutcome(false, Error: resolved.Error);
        var (owner, repo, pr, _) = resolved;
        var wait = ReadInt(args, "waitSeconds") ?? 0;
        if (wait is < 0 or > 600) throw new ArgumentException("waitSeconds deve ficar entre 0 e 600.");
        var deadline = DateTimeOffset.UtcNow.AddSeconds(wait);
        WorkspacePrChecksResponse? checks = null;
        var waited = false;
        do
        {
            checks = await github.GetChecksAsync(userId, owner, repo, pr!.HeadSha, ct);
            if (checks is null) return new ScmOutcome(false, PrNumber: pr.Number, PrUrl: pr.Url, Error: "checks indisponíveis ou token ausente");
            if (checks.State != "pending" || DateTimeOffset.UtcNow >= deadline) break;
            waited = true;
            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) break;
            await Task.Delay(remaining < TimeSpan.FromSeconds(2) ? remaining : TimeSpan.FromSeconds(2), ct);
        } while (!ct.IsCancellationRequested);
        return new ScmOutcome(true, new
        {
            checks.State, checks.Total, checks.Passing, checks.Failing, checks.Pending,
            waited, timeout = checks.State == "pending" && wait > 0, headSha = pr.HeadSha,
            prNumber = pr.Number, prUrl = pr.Url
        }, Branch: pr.HeadRef, PrNumber: pr.Number, PrUrl: pr.Url, CiState: checks.State);
    }

    /// <summary>
    /// Mescla PR de forma assíncrona.
    /// </summary>
    private async Task<(string? Error, string Method)> ValidateMergeRequestAsync(JsonElement args, CancellationToken ct)
    {
        var enabled = await config.GetAsync<bool?>("Scm:AutoMerge", null, ct) == true
            || await config.GetAsync<bool?>("scm.auto_merge", null, ct) == true;
        if (!enabled) return ("merge autônomo desabilitado — configure Scm:AutoMerge/scm.auto_merge", string.Empty);
        if (!args.TryGetProperty("confirm", out var c) || c.ValueKind != JsonValueKind.True)
            return ("merge_pr exige confirm=true", string.Empty);
        var method = ReadString(args, "method") ?? "squash";
        if (method is not (MergeMethod or "squash" or RebaseMode)) throw new ArgumentException("method inválido.");
        return (null, method);
    }

    private async Task<ScmOutcome> MergePrAsync(string workdir, WorkspaceRepoBinding? binding, JsonElement args, string userId, CancellationToken ct)
    {
        var (requestError, method) = await ValidateMergeRequestAsync(args, ct);
        if (requestError is not null) return new ScmOutcome(false, Error: requestError);
        var resolved = await ResolvePrAsync(workdir, binding, args, userId, ct);
        if (resolved.Error is not null) return new ScmOutcome(false, Error: resolved.Error);
        var (owner, repo, pr, _) = resolved;
        if (!args.TryGetProperty("number", out _))
            pr = await github.GetScmPullAsync(userId, owner, repo, pr!.Number, ct) ?? pr;
        if (pr!.Draft) return new ScmOutcome(false, PrNumber: pr.Number, PrUrl: pr.Url, Error: "PR draft não pode ser mergeado");
        if (!pr.Mergeable) return new ScmOutcome(false, PrNumber: pr.Number, PrUrl: pr.Url, Error: "PR não está mergeable");
        var checks = await github.GetChecksAsync(userId, owner, repo, pr.HeadSha, ct);
        if (checks?.State != "success")
            return new ScmOutcome(false, PrNumber: pr.Number, PrUrl: pr.Url, CiState: checks?.State, Error: $"checks não estão verdes ({checks?.State ?? "indisponível"})");
        var deleteRequested = ReadBool(args, "deleteBranch", false);
        var protectedSet = ProtectedSet(await config.GetAsync<string?>("git.protectedBranches", null, ct));
        if (deleteRequested && protectedSet.Contains(pr.HeadRef))
            return new ScmOutcome(false, PrNumber: pr.Number, PrUrl: pr.Url, Error: "deleteBranch recusado para branch protegida");
        var merged = await github.MergePullAsync(userId, owner, repo, pr.Number, method, pr.HeadSha, ct);
        if (!merged.Merged)
            return new ScmOutcome(false, PrNumber: pr.Number, PrUrl: pr.Url, Error: merged.Message ?? $"GitHub status {(int)merged.Status}");
        var delete = deleteRequested;
        var sameRepoHead = string.Equals(pr.HeadRepoFullName, $"{owner}/{repo}", StringComparison.OrdinalIgnoreCase);
        var deleted = delete && sameRepoHead && await github.DeleteBranchAsync(userId, owner, repo, pr.HeadRef, ct);
        return new ScmOutcome(true, new { merged = true, sha = merged.Sha, method, deleted, forkHead = delete && !sameRepoHead, message = merged.Message, prNumber = pr.Number, prUrl = pr.Url },
            Branch: pr.HeadRef, PrNumber: pr.Number, PrUrl: pr.Url, Sha: merged.Sha);
    }

    /// <summary>
    /// Resolve PR de forma assíncrona.
    /// </summary>
    private async Task<(string Owner, string Repo, ScmPullInfo? Pull, string? Error)> ResolvePrAsync(
        string workdir, WorkspaceRepoBinding? binding, JsonElement args, string userId, CancellationToken ct)
    {
        var status = await StatusAsync(workdir, binding?.Branch, ct);
        if (!status.Success) return ("", "", null, status.Error ?? "workdir não é repositório git");
        var remote = (await Git(workdir, ct, RemoteCommand, GetUrlSubcommand, OriginRemote)).Out.Trim();
        var slug = binding?.Repo ?? GitHubSlug(SanitizeRemote(remote));
        if (slug?.Split('/') is not [var owner, var repo]) return ("", "", null, "repo GitHub não identificado");
        var number = ReadInt(args, "number");
        if (number is <= 0) throw new ArgumentException("number deve ser positivo.");
        ScmPullInfo? pull;
        if (number is not null)
        {
            pull = await github.GetScmPullAsync(userId, owner, repo, number.Value, ct);
        }
        else
        {
            var baseBranch = ReadString(args, "base") ?? binding?.Branch ?? status.DefaultBranch ?? "main";
            pull = await github.FindOpenPullAsync(userId, owner, repo, status.Branch ?? "", baseBranch, ct);
        }
        return pull is null ? (owner, repo, null, "PR não encontrado ou token ausente") : (owner, repo, pull, null);
    }

    /// <summary>
    /// Retorna os dados de PR.
    /// </summary>
    private static object Pr(ScmPullInfo pr, bool reused, bool created = false) => new
    {
        number = pr.Number, url = pr.Url, createdReused = reused, created, head = pr.HeadRef, @base = pr.BaseRef, draft = pr.Draft
    };

    /// <summary>
    /// Remove dados sensíveis de texto.
    /// </summary>
    private static string? ScrubText(string? value, IReadOnlyCollection<string>? secrets)
    {
        var scrubbed = SecretScrubber.Scrub(value, secrets);
        return scrubbed is null ? null : Regex.Replace(scrubbed, @"\b[a-z][a-z0-9+.-]*://[^/@\s]+@", "$1", RegexOptions.IgnoreCase, RegexDefaults.MatchTimeout);
    }

    /// <summary>
    /// Cria o resultado de operação.
    /// </summary>
    private static BuiltinToolResult Result(string action, ScmOutcome outcome, IReadOnlyCollection<string>? secrets)
    {
        var error = ScrubText(outcome.Error, secrets) is { } e ? Limit(e) : null;
        var payload = new { action, success = outcome.Success, branch = outcome.Branch, sha = outcome.Sha, prNumber = outcome.PrNumber, prUrl = outcome.PrUrl, ciState = outcome.CiState, data = outcome.Data, error };
        var details = string.Join(' ', new[]
        {
            outcome.Branch is null ? null : $"branch={outcome.Branch}",
            outcome.Sha is null ? null : $"sha={outcome.Sha[..Math.Min(12, outcome.Sha.Length)]}",
            outcome.PrNumber is null ? null : $"pr=#{outcome.PrNumber}",
            outcome.PrUrl is null ? null : $"url={outcome.PrUrl}",
            outcome.CiState is null ? null : $"ci={outcome.CiState}",
        }.Where(x => x is not null));
        var text = outcome.Success
            ? $"scm_loop {action}: ok{(details.Length > 0 ? " — " + details : string.Empty)}"
            : $"scm_loop {action}: erro — {error}";
        return new BuiltinToolResult(text, payload, Refused: !outcome.Success);
    }

    private sealed record ScmOutcome(bool Success, object? Data = null, string? Branch = null,
        string? Sha = null, int? PrNumber = null, string? PrUrl = null, string? CiState = null,
        string? Error = null, bool ProtectedBranch = false, string? DefaultBranch = null);
    private sealed record GitOut(bool Ok, string Out, string Err);

    /// <summary>
    /// Executa a operação Git de suporte.
    /// </summary>
    private static async Task<GitOut> Git(string workdir, CancellationToken ct, params string[] args) =>
        await GitWithEnv(workdir, ct, null, args);

    /// <summary>
    /// Executa a operação Git de with ambiente.
    /// </summary>
    private static async Task<GitOut> GitWithEnv(string workdir, CancellationToken ct, IReadOnlyDictionary<string, string>? env, params string[] args)
    {
        var psi = new ProcessStartInfo { FileName = ExecutableResolver.Resolve("git"), WorkingDirectory = workdir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add("-c"); psi.ArgumentList.Add("safe.directory=*");
        if (env is not null)
        {
            foreach (var (key, value) in env) psi.Environment[key] = value;
        }
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        Process? process = null;
        try
        {
            process = Process.Start(psi)!;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return new GitOut(process.ExitCode == 0, Limit(await stdout), Limit(await stderr));
        }
        catch (OperationCanceledException ex)
        {
            try { if (process is not null && !process.HasExited) process.Kill(entireProcessTree: true); } catch (Exception cleanup) when (cleanup is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception) { }
            if (ct.IsCancellationRequested) throw;
            return new GitOut(false, "", $"timeout ao executar git: {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return new GitOut(false, "", ex.Message); }
        finally
        {
            process?.Dispose();
        }
    }

    /// <summary>
    /// Retorna os dados de protected set.
    /// </summary>
    private static HashSet<string> ProtectedSet(string? csv) => ProtectedBranchGuard.ParseSet(csv);
    /// <summary>
    /// Lê uma cadeia de caracteres da fonte atual.
    /// </summary>
    private static string? ReadString(JsonElement args, string name) => args.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
    /// <summary>
    /// Lê os dados de valor booleano.
    /// </summary>
    private static bool ReadBool(JsonElement args, string name, bool defaultValue)
    {
        if (!args.TryGetProperty(name, out var el)) return defaultValue;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new ArgumentException($"parâmetro '{name}' deve ser booleano."),
        };
    }

    /// <summary>
    /// Lê um valor inteiro da fonte atual.
    /// </summary>
    private static int? ReadInt(JsonElement args, string name)
    {
        if (!args.TryGetProperty(name, out var el)) return null;
        return el.ValueKind == JsonValueKind.Number
            ? el.GetInt32()
            : throw new ArgumentException($"parâmetro '{name}' deve ser inteiro.");
    }
    /// <summary>
    /// Lê os dados de cadeia de caracteres array.
    /// </summary>
    private static IReadOnlyList<string> ReadStringArray(JsonElement args, string name)
    {
        if (!args.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Array) return [];
        return el.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String
            ? x.GetString()!
            : throw new ArgumentException($"parâmetro '{name}' deve conter apenas strings.")).ToArray();
    }
    /// <summary>
    /// Retorna limite de o item.
    /// </summary>
    private static string Limit(string value) => value.Length > 16_000 ? value[..16_000] : value;
    /// <summary>
    /// Resolve o caminho de same.
    /// </summary>
    private static bool SamePath(string a, string b) => string.Equals(
        Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
        Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    /// <summary>
    /// Valida inside.
    /// </summary>
    private static void ValidateInside(string root, string input)
    {
        if (WorkspaceFiles.ResolveInsideFinal(root, input, out _) is null)
            throw new ArgumentException("path fora do workspace.");
    }
    /// <summary>
    /// Sanitiza remoto.
    /// </summary>
    private static string SanitizeRemote(string remote) => Regex.Replace(remote, @"\b[a-z][a-z0-9+.-]*://[^/@\s]+@", "$1", RegexOptions.IgnoreCase, RegexDefaults.MatchTimeout);
    /// <summary>
    /// Executa a operação Git de hub slug.
    /// </summary>
    private static string? GitHubSlug(string remote)
    {
        var m = Regex.Match(remote, @"github\.com[:/](?<slug>[^/]+/[^/]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase, RegexDefaults.MatchTimeout);
        return m.Success ? m.Groups["slug"].Value : null;
    }
}
