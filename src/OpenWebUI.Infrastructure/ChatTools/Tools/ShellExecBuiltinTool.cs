using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Sandbox;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// <c>builtin:shell_exec</c> — executa um comando shell no workspace do
/// usuário (SPEC-20261007-chat-agent-tools RF-003). Antes de rodar passa
/// pelo <see cref="CommandRiskClassifier"/> — comandos Dangerous
/// (elevação, rede, fuga do workspace, binário desconhecido) são negados.
/// Mutável → gate de aprovação.
/// </summary>
public sealed class ShellExecBuiltinTool(
    ChatJobService jobs,
    AgentSecretsEnvService? agentEnv = null,
    ConfigService? config = null,
    PersistentShellService? shells = null,
    TokenOptimizationService? tokenOptimizer = null,
    ToolOutputService? toolOutputs = null) : IBuiltinChatTool
{
    private readonly PersistentShellService _shells = shells ?? new PersistentShellService();
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxTimeout = TimeSpan.FromSeconds(300);

    /// <inheritdoc />
    public string Name => "shell_exec";

    /// <inheritdoc />
    public string Description =>
        "Run a shell command — call for builds, tests, git, CLI.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "command": { "type": "string", "description": "Command to run in the workspace. Any command may run, incl. sudo/apt/curl — dangerous ones require user approval." },
            "sudo_password": { "type": "string", "description": "Sudo password when the user provided one via ask_user. Primed with 'sudo -S -v' so subsequent sudo calls in the same command reuse it." },
            "timeout_seconds": { "type": "integer", "description": "Timeout (max 300).", "default": 60 },
            "background": {
              "type": "boolean",
              "description": "true = run detached as a durable job; poll with job_output and kill with job_kill.",
              "default": false
            },
            "wait_for": {
              "type": "string",
              "description": "Regex: command starts detached as a job and the call returns as soon as output matches (readiness), the job exits, or timeout hits. Process survives — poll job_output, kill job_kill."
            },
            "persistent": {
              "type": "boolean",
              "description": "true (default): run in a persistent shell session for this run/workspace, preserving cd, exports, sourced environments and shell functions. false: use the legacy one-shot process.",
              "default": true
            },
            "session": {
              "type": "string",
              "description": "Optional persistent shell session name within this run/workspace (default 'default'); use separate names only for intentionally isolated shell state.",
              "default": "default"
            },
            "reset": {
              "type": "boolean",
              "description": "true: kill and recreate the persistent shell session before running the command, discarding prior shell state.",
              "default": false
            }
          },
          "required": ["command"]
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Exec;

    /// <summary>Parse e validação dos parâmetros de shell (persistent/session/
    /// reset/background/wait_for) com as regras cruzadas — jobs duráveis sem
    /// session/reset e session/reset exigindo persistent. Devolve o erro
    /// tipado ou os valores já validados.</summary>
    private static (BuiltinToolResult? Error, bool Persistent, string SessionName,
            bool Reset, bool Background, string? WaitFor) ParseShellParams(JsonElement args)
    {
        var hasPersistent = args.TryGetProperty("persistent", out var persistentEl);
        if (hasPersistent && persistentEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return (new BuiltinToolResult("Parâmetro 'persistent' inválido: esperado boolean."), false, string.Empty, false, false, null);
        }
        var persistent = !hasPersistent || persistentEl.ValueKind is JsonValueKind.True;
        var hasSession = args.TryGetProperty("session", out var sessionEl);
        if (hasSession && sessionEl.ValueKind != JsonValueKind.String)
        {
            return (new BuiltinToolResult("Parâmetro 'session' inválido: use até 64 caracteres [A-Za-z0-9._-]."), false, string.Empty, false, false, null);
        }
        var sessionName = hasSession
            ? sessionEl.GetString() ?? string.Empty
            : "default";
        var hasReset = args.TryGetProperty("reset", out var resetEl);
        if (hasReset && resetEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return (new BuiltinToolResult("Parâmetro 'reset' inválido: esperado boolean."), false, string.Empty, false, false, null);
        }
        var reset = hasReset && resetEl.ValueKind is JsonValueKind.True;
        if (!System.Text.RegularExpressions.Regex.IsMatch(
                sessionName, "^[A-Za-z0-9._-]{1,64}$",
                System.Text.RegularExpressions.RegexOptions.None, RegexDefaults.MatchTimeout))
        {
            return (new BuiltinToolResult("Parâmetro 'session' inválido: use até 64 caracteres [A-Za-z0-9._-]."), false, string.Empty, false, false, null);
        }

        var background = args.TryGetProperty("background", out var b)
            && b.ValueKind is JsonValueKind.True;
        // SPEC-20261124-devin-parity-batch2 RF-001 (Devin wait_for):
        // comando sobe como job e a call volta no primeiro match de
        // readiness — servidor/dev-server fica pronto antes do próximo
        // passo em vez de dormir um tempo chutado.
        var waitFor = args.TryGetProperty("wait_for", out var w)
            && w.ValueKind == JsonValueKind.String
            ? w.GetString() : null;
        if ((background || !string.IsNullOrEmpty(waitFor)) && (hasSession || hasReset))
        {
            return (new BuiltinToolResult("Parâmetros 'session'/'reset' não se aplicam a background/wait_for; use jobs duráveis sem esses parâmetros."), false, string.Empty, false, false, null);
        }
        if (!persistent && (hasSession || hasReset))
        {
            return (new BuiltinToolResult("Parâmetros 'session'/'reset' exigem persistent=true."), false, string.Empty, false, false, null);
        }
        return (null, persistent, sessionName, reset, background, waitFor);
    }

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var command = args.TryGetProperty("command", out var c) ? c.GetString() : null;
        if (string.IsNullOrWhiteSpace(command))
        {
            return new BuiltinToolResult("Parâmetro 'command' é obrigatório.");
        }

        var previewSessionName = args.TryGetProperty("session", out var previewSessionEl)
            && previewSessionEl.ValueKind == JsonValueKind.String
            ? previewSessionEl.GetString() ?? "default"
            : "default";
        var shellBaseKey = PersistentShellService.KeyFor(
            context.UserId, context.ChatId, context.RunId,
            context.WorkspacePath, previewSessionName);
        var effectiveWorkdir = _shells.CurrentDirectoryForBaseKey(shellBaseKey)
            ?? context.WorkspacePath;
        var assessment = CommandRiskClassifier.Classify(command, effectiveWorkdir);
        if (!assessment.Allowed)
        {
            return RefusedResult(assessment);
        }

        // SPEC-20261123-secret-file-guard: git add/commit não pode
        // incluir arquivo de credenciais (staged ou path literal no
        // comando) — o vetor de vazamento mais comum de um agente.
        if (await GitSecretStagingCheckAsync(command, effectiveWorkdir, ct)
            is { } gitRefuse)
        {
            return gitRefuse;
        }

        // SPEC-20261124-autonomous-delivery RF-001: commit/push direto na
        // branch protegida do repo clonado contorna o fluxo de PR.
        var protectedCsv = config is null
            ? null
            : await config.GetAsync<string?>("git.protectedBranches", null, ct);
        if (await GitProtectedBranchCheckAsync(
                command, effectiveWorkdir, protectedCsv, ct)
            is { } branchRefuse)
        {
            return branchRefuse;
        }

        var (paramError, persistent, sessionName, reset, background, waitFor) =
            ParseShellParams(args);
        if (paramError is not null)
        {
            return paramError;
        }
        var timeout = ResolveTimeout(args);
        // SPEC-20261210-token-optimization: rewrite fica depois de todos os
        // gates de risco/aprovação e antes de qualquer spawn de shell. O
        // comando original continua sendo a fonte das políticas acima; o RTK
        // falha aberto e devolve o original quando indisponível.
        var executedCommand = tokenOptimizer is null
            ? command
            : await tokenOptimizer.RewriteShellCommandAsync(command, ct);

        if (background)
        {
            return await RunInBackgroundAsync(executedCommand, context, ct);
        }
        if (!string.IsNullOrEmpty(waitFor))
        {
            return await RunAndWaitForAsync(executedCommand, waitFor, context, timeout, ct);
        }

        Directory.CreateDirectory(context.WorkspacePath);

        // Secrets user∪global ∪ managed GitHub entram na env do processo e
        // são mascarados na saída (SPEC-20261017-agent-secrets-env RF-005/007).
        var env = agentEnv is null
            ? AgentEnv.Empty
            : await agentEnv.BuildAsync(context.UserId, UserSecretsService.ShellScope, ct);

        if (persistent)
        {
            var sudoPassword = args.TryGetProperty("sudo_password", out var sp)
                ? sp.GetString() : null;
            var sandboxFingerprint = await SandboxFingerprintAsync(context, ct);
            var shellKey = shellBaseKey
                + "\n" + sandboxFingerprint
                + "\nenv:" + EnvFingerprint(env.Vars);
            await _shells.InvalidateVariantsAsync(shellBaseKey, shellKey, ct);
            var shellOutcome = await _shells.ExecuteAsync(
                shellKey,
                executedCommand, sudoPassword, timeout, env.Vars, env.SecretsToScrub,
                launchCt => CreatePersistentLaunchAsync(context, env.Vars, launchCt),
                reset, ct);
            if (!string.IsNullOrEmpty(sudoPassword)
                && shellOutcome.Output.Contains(sudoPassword, StringComparison.Ordinal))
            {
                shellOutcome = shellOutcome with
                {
                    Output = shellOutcome.Output.Replace(
                        sudoPassword, SecretScrubber.Redacted, StringComparison.Ordinal),
                };
            }
            var processOutcome = new ProcessOutcome(
                shellOutcome.ExitCode, shellOutcome.Output,
                shellOutcome.Truncated, shellOutcome.TimedOut)
            {
                WallTimeMs = shellOutcome.ShellWallTimeMs,
            };
            if (toolOutputs is null)
            {
                processOutcome = ApplyLegacyOutputCap(processOutcome);
            }
            (processOutcome, var persistentBound) = await ApplyCentralOutputPolicyAsync(
                processOutcome, context, ct);
            processOutcome = await OptimizeOutputAsync(
                processOutcome, executedCommand, ct);
            processOutcome = PreserveRecoveryHandle(processOutcome, persistentBound);
            var persistentResult = BuildResult(
                processOutcome, timeout, assessment, centralBounded: persistentBound is not null);
            if (shellOutcome.Warnings.Count > 0)
            {
                persistentResult = persistentResult with
                {
                    Text = persistentResult.Text + "\n" + string.Join("\n", shellOutcome.Warnings),
                };
            }
            var persistentMetadata = ResultMetadata(processOutcome, assessment);
            persistentMetadata["persistent"] = true;
            persistentMetadata["shellMode"] = "persistent";
            persistentMetadata["session"] = sessionName;
            persistentMetadata["sessionId"] = SessionIdFor(shellBaseKey);
            if (shellOutcome.ChunkId is not null)
            {
                persistentMetadata["chunkId"] = shellOutcome.ChunkId;
            }
            if (shellOutcome.ChunkSequence is not null)
            {
                persistentMetadata["chunkSequence"] = shellOutcome.ChunkSequence;
            }
            persistentMetadata["shellReused"] = shellOutcome.ShellReused;
            persistentMetadata["shellReset"] = shellOutcome.ShellReset;
            persistentMetadata["shellExited"] = shellOutcome.ShellExited;
            MergeCentralOutputMetadata(persistentMetadata, persistentBound);
            return persistentResult with
            {
                Result = persistentMetadata,
            };
        }

        var (prepared, stdin) = PrepareSudo(executedCommand, args);
        var captureMaxOutputChars = toolOutputs is null ? 16_000 : int.MaxValue;
        var runOptions = new ChatProcessRunner.RunOptions(
            MaxOutputChars: captureMaxOutputChars,
            Stdin: stdin, Env: env.Vars,
            SecretsToScrub: env.SecretsToScrub);
        // Sandbox (SPEC-20261031-sandboxed-exec): quando habilitado e a
        // tool não está em sandbox.excluded, roda via bwrap.
        var boxed = config is null
            ? new SandboxedOutcome(
                await ChatProcessRunner.RunAsync(
                    prepared, context.WorkspacePath, timeout,
                    runOptions, ct), false, [])
            : await SandboxExec.RunAsync(
                Name, prepared, context, config, timeout, runOptions, ct);
        var outcome = boxed.Outcome;
        if (toolOutputs is null)
        {
            outcome = ApplyLegacyOutputCap(outcome);
        }
        (outcome, var oneShotBound) = await ApplyCentralOutputPolicyAsync(
            outcome, context, ct);
        outcome = await OptimizeOutputAsync(outcome, executedCommand, ct);
        outcome = PreserveRecoveryHandle(outcome, oneShotBound);
        var footer = boxed.FooterText();

        var result = BuildResult(
            outcome, timeout, assessment, centralBounded: oneShotBound is not null);
        var oneShotMetadata = ResultMetadata(outcome, assessment);
        oneShotMetadata["shellMode"] = "one-shot";
        MergeCentralOutputMetadata(oneShotMetadata, oneShotBound);
        result = result with { Result = oneShotMetadata };
        if (footer.Length > 0)
        {
            result = result with { Text = result.Text + "\n" + footer };
        }
        return result;
    }

    /// <summary>Fallback legacy de 16 KiB quando não há recovery central disponível.</summary>
    private static ProcessOutcome ApplyLegacyOutputCap(ProcessOutcome outcome)
    {
        const int legacyMaxOutputChars = 16_000;
        if (outcome.Truncated)
        {
            return outcome;
        }
        return outcome.Output.Length <= legacyMaxOutputChars
            ? outcome with { Truncated = false, OriginalOutputChars = null }
            : outcome with
            {
                Output = outcome.Output[..legacyMaxOutputChars],
                Truncated = true,
                OriginalOutputChars = outcome.Output.Length,
            };
    }

    /// <summary>Aplica o bound central ao output completo quando o serviço de recovery está disponível.</summary>
    private async Task<(ProcessOutcome Outcome, ToolOutputService.BoundResult? Bound)> ApplyCentralOutputPolicyAsync(
        ProcessOutcome outcome, BuiltinToolContext context, CancellationToken ct)
    {
        if (toolOutputs is null || outcome.Output.Length == 0 || outcome.Truncated)
        {
            return (outcome, null);
        }

        var originalChars = outcome.Output.Length;
        var bound = await toolOutputs.BoundAsync(
            outcome.Output, Name,
            new ToolOutputOwnerScope(context.UserId, context.ChatId, context.RunId), ct);
        return !bound.Truncated
            ? (outcome with { Truncated = false, OriginalOutputChars = null }, null)
            : (outcome with
            {
                Output = bound.Text,
                Truncated = true,
                OriginalOutputChars = originalChars,
            }, bound);
    }

    /// <summary>Reexpõe o handle quando a compressão removeu o marcador visível ao modelo.</summary>
    private static ProcessOutcome PreserveRecoveryHandle(
        ProcessOutcome outcome, ToolOutputService.BoundResult? bound)
    {
        if (bound?.OutputHandle is not { } handle
            || outcome.Output.Contains(handle, StringComparison.Ordinal))
        {
            return outcome;
        }

        return outcome with
        {
            Output = outcome.Output + "\n[output completo: " + handle + "]",
        };
    }

    /// <summary>Mescla os campos seguros do bound central no metadata da tool.</summary>
    private static void MergeCentralOutputMetadata(
        IDictionary<string, object?> metadata, ToolOutputService.BoundResult? bound)
    {
        if (bound is null)
        {
            return;
        }

        metadata["truncated"] = true;
        if (bound.OutputHandle is not null)
        {
            metadata["outputHandle"] = bound.OutputHandle;
        }
        metadata["totalLines"] = bound.TotalLines;
        metadata["totalBytes"] = bound.TotalBytes;
    }

    /// <summary>Comprime a saída já mascarada/truncada, sem alterar status/timeout.</summary>
    private async Task<ProcessOutcome> OptimizeOutputAsync(
        ProcessOutcome outcome, string command, CancellationToken ct)
    {
        var compressed = await OptimizeOutputTextAsync(command, outcome.Output, ct);
        return ReferenceEquals(compressed, outcome.Output) || compressed == outcome.Output
            ? outcome
            : outcome with { Output = compressed };
    }

    /// <summary>Comprime texto de saída, preservando recuperações exatas de RTK/Caveman.</summary>
    private async Task<string> OptimizeOutputTextAsync(
        string command, string output, CancellationToken ct)
    {
        if (tokenOptimizer is null || output.Length == 0
            || TokenOptimizationService.IsTokenOptimizerRecoveryCommand(command))
        {
            return output;
        }
        return await tokenOptimizer.CompressShellOutputAsync(output, ct);
    }

    /// <summary>Hash opaco e estável da sessão lógica, sem expor dono/run/workspace/nome.</summary>
    private static string SessionIdFor(string baseKey)
    {
        var hex = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(baseKey))).ToLowerInvariant();
        return "sh-" + hex[..16];
    }

    /// <summary>Hash curto e irreversível da env efetiva — mudança de secret nunca reutiliza shell vivo.</summary>
    internal static string EnvFingerprint(IReadOnlyDictionary<string, string> vars)
    {
        var payload = string.Join('\n', vars
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => x.Key + "=" + x.Value));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)))[..16];
    }

    /// <summary>
    /// Fingerprint da política estática de sandbox. A concessão dinâmica de
    /// domínios por request_scope fica de fora: o proxy da sessão viva consulta
    /// os grants atuais sem exigir recriação; mudanças de configuração base,
    /// filesystem ou exclusão criam uma sessão nova em vez de reutilizar um
    /// confinamento obsoleto.
    /// </summary>
    private async Task<string> SandboxFingerprintAsync(
        BuiltinToolContext context, CancellationToken ct)
    {
        if (config is null || !await SandboxExec.EnabledAsync(config, ct))
        {
            return "sandbox:disabled";
        }
        var sessionKey = context.RunId ?? context.ChatId ?? context.UserId;
        var scope = await SandboxScope.LoadAsync(config, sessionKey, ct);
        var grants = SandboxScope.GrantedDomains(sessionKey)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var baseDomains = scope.AllowedDomains
            .Where(d => !grants.Contains(d))
            .OrderBy(d => d, StringComparer.OrdinalIgnoreCase);
        return string.Join('|',
            "sandbox:enabled",
            scope.NetworkEnabled,
            scope.IsExcluded(Name),
            string.Join(',', scope.WriteScopes.Order()),
            string.Join(',', scope.DenyReads.Order()),
            string.Join(',', baseDomains),
            string.Join(',', scope.ExcludedTools.Order(StringComparer.OrdinalIgnoreCase)));
    }

    /// <summary>Cria o shell persistente plain ou confinado conforme a sandbox atual.</summary>
    private async Task<PersistentShellLaunch> CreatePersistentLaunchAsync(
        BuiltinToolContext context,
        IReadOnlyDictionary<string, string> env,
        CancellationToken ct)
    {
        const string degradedWarning =
            "[sandbox] bwrap indisponível — execução sem confinamento.";
        System.Diagnostics.ProcessStartInfo PlainPsi() => new()
        {
            FileName = "/bin/sh",
            WorkingDirectory = context.WorkspacePath,
        };

        if (config is null || !await SandboxExec.EnabledAsync(config, ct))
        {
            return new PersistentShellLaunch(PlainPsi());
        }

        var sessionKey = context.RunId ?? context.ChatId ?? context.UserId;
        var scope = await SandboxScope.LoadAsync(config, sessionKey, ct);
        if (scope.IsExcluded(Name))
        {
            return new PersistentShellLaunch(
                PlainPsi(), Warning: degradedWarning
                + $"\ntool '{Name}' excluída do sandbox (sandbox.excluded)");
        }

        var bwrap = BwrapBuilder.FindBwrap();
        if (bwrap is null)
        {
            return new PersistentShellLaunch(PlainPsi(), Warning: degradedWarning);
        }

        SandboxProxyServer? proxy = null;
        try
        {
            int? proxyPort = null;
            if (scope.NetworkEnabled)
            {
                proxy = SandboxProxyServer.Start(
                    scope.AllowedDomains,
                    host => DomainAllowlist.IsAllowed(
                        host, SandboxScope.GrantedDomains(sessionKey).ToArray()));
                proxyPort = proxy.Port;
            }
            var psi = BwrapBuilder.Build(
                bwrap, "exec /bin/sh", context.WorkspacePath, scope,
                proxyPort, env);
            return new PersistentShellLaunch(
                psi, proxy, proxy is null ? null : () => proxy.DeniedHosts().ToArray());
        }
        catch
        {
            if (proxy is not null)
            {
                await proxy.DisposeAsync();
            }
            throw;
        }
    }

    /// <summary>
    /// SPEC-20261123-secret-file-guard: comandos <c>git add</c>/<c>git
    /// commit</c> são barrados quando um arquivo de credenciais aparece
    /// como path literal no comando ou já está staged
    /// (<c>git diff --cached --name-only</c>). Não roda git quando o
    /// workdir não é repo — o comando segue e falha normalmente.
    /// </summary>
    private static BuiltinToolResult PolicyRefusal(string message, string errorCode) =>
        new(message, Refused: true, RefuseReason: message, ErrorCode: errorCode);

    /// <summary>
    /// Executa a operação Git de segredo staging check de forma assíncrona.
    /// </summary>
    internal static async Task<BuiltinToolResult?> GitSecretStagingCheckAsync(
        string command, string workdir, CancellationToken ct)
    {
        var tokens = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var isGitMutate = false;
        for (var i = 0; i + 1 < tokens.Length; i++)
        {
            if (tokens[i].Equals("git", StringComparison.Ordinal)
                && tokens[i + 1] is "add" or "commit" or "stage")
            {
                isGitMutate = true;
                break;
            }
        }
        if (!isGitMutate)
        {
            return null;
        }
        // Path literal no comando que já é segredo (git add .env).
        var secretToken = tokens.Skip(1)
            .FirstOrDefault(t => !t.StartsWith('-') && SecretPathGuard.IsSecretPath(t));
        if (secretToken is not null)
        {
            var message = SecretPathGuard.BlockMessage(secretToken)
                + " Comando git recusado pelo secret-file-guard.";
            return new BuiltinToolResult(message, Refused: true, RefuseReason: message,
                ErrorCode: "secret_path_denied");
        }
        // Arquivo de credenciais já staged pega carona no commit.
        var staged = await GitStagedNamesAsync(workdir, ct);
        var secretStaged = staged.FirstOrDefault(SecretPathGuard.IsSecretPath);
        return secretStaged is null
            ? null
            : PolicyRefusal(
                SecretPathGuard.BlockMessage(secretStaged)
                + " O arquivo está staged — remova com 'git restore --staged' "
                + "antes de commitar.", "secret_path_denied");
    }

    /// <summary>
    /// SPEC-20261124-autonomous-delivery RF-001: comandos git mutantes de
    /// ref (commit/merge/rebase/cherry-pick/am/push) são barrados quando
    /// miram uma branch protegida. Precheck barato evita rodar
    /// <c>rev-parse</c> em todo comando; fora de repo git falha sozinho.
    /// </summary>
    internal static async Task<BuiltinToolResult?> GitProtectedBranchCheckAsync(
        string command, string workdir, string? protectedCsv, CancellationToken ct)
    {
        // Precheck: sem subcomando mutante no texto, nem consulta o repo.
        var tokens = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var maybeMutating = false;
        for (var i = 0; i + 1 < tokens.Length; i++)
        {
            if (tokens[i].Equals("git", StringComparison.Ordinal)
                && tokens[i + 1] is "commit" or "merge" or "rebase"
                    or "cherry-pick" or "am" or "push")
            {
                maybeMutating = true;
                break;
            }
        }
        if (!maybeMutating)
        {
            return null;
        }

        var branch = await GitCurrentBranchAsync(workdir, ct);
        if (branch is null)
        {
            return null; // fora de repo — git falha sozinho
        }

        var violation = ProtectedBranchGuard.Check(
            command, branch, ProtectedBranchGuard.ParseSet(protectedCsv));
        return violation is null ? null : PolicyRefusal(violation, "protected_branch_denied");
    }

    /// <summary>Branch corrente (<c>HEAD</c> detached → "HEAD"; fora de repo → null).</summary>
    private static async Task<string?> GitCurrentBranchAsync(
        string workdir, CancellationToken ct)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(
                "git", "rev-parse --abbrev-ref HEAD")
            {
                WorkingDirectory = workdir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null)
            {
                return null;
            }
            var output = await proc.StandardOutput.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            return proc.ExitCode == 0 ? output.Trim() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Nomes dos arquivos staged (vazio fora de repo ou sem git).</summary>
    private static async Task<string[]> GitStagedNamesAsync(
        string workdir, CancellationToken ct)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(
                "git", "diff --cached --name-only")
            {
                WorkingDirectory = workdir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null)
            {
                return [];
            }
            var output = await proc.StandardOutput.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            return proc.ExitCode == 0
                ? output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : [];
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>Negação do classifier com hint de instalação quando o binário é desconhecido.</summary>
    private static BuiltinToolResult RefusedResult(CommandRiskAssessment assessment)
    {
        var refuseText = $"Comando negado: {assessment.Reason}";
        // Binário fora da allowlist: pode ser só uma ferramenta não
        // instalada/mapeada — orienta o agente a sugerir a instalação
        // e pedir aprovação via ask_user em vez de desistir.
        if (assessment.Reason?.Contains("Binário desconhecido") == true)
        {
            refuseText += MissingCommandHint;
        }

        return new BuiltinToolResult(
            refuseText,
            new { risk = assessment.Level.ToString(), reason = assessment.Reason },
            Refused: true,
            RefuseReason: assessment.Reason,
            ErrorCode: "shell_command_denied");
    }

    /// <summary>Execução detached como job durável (poll job_output, kill job_kill).</summary>
    private async Task<BuiltinToolResult> RunInBackgroundAsync(
        string command, BuiltinToolContext context, CancellationToken ct)
    {
        var job = await jobs.StartAsync(command, context, ct);
        var jobText = job.Status == ChatJobStatus.Running
            ? $"Job iniciado em background: {job.Id} (pid {job.Pid}). "
              + "Consulte com job_output e mate com job_kill."
            : $"Job falhou ao iniciar: {job.Error}";
        return new BuiltinToolResult(jobText, new
        {
            jobId = job.Id,
            status = job.Status,
            pid = job.Pid,
        });
    }

    /// <summary>
    /// RF-001 wait_for: inicia o job e faz poll no log até o regex casar,
    /// o job terminar ou o timeout estourar — o processo segue vivo.
    /// Regex inválido falha antes de spawnar nada.
    /// </summary>
    private async Task<BuiltinToolResult> RunAndWaitForAsync(
        string command, string pattern, BuiltinToolContext context,
        TimeSpan timeout, CancellationToken ct)
    {
        System.Text.RegularExpressions.Regex regex;
        try
        {
            regex = new System.Text.RegularExpressions.Regex(
                pattern, System.Text.RegularExpressions.RegexOptions.Compiled,
                TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException ex)
        {
            return new BuiltinToolResult(
                $"Regex de wait_for inválido: {ex.Message}");
        }

        var job = await jobs.StartAsync(command, context, ct);
        if (job.Status != ChatJobStatus.Running)
        {
            return new BuiltinToolResult(
                $"Job falhou ao iniciar: {job.Error}",
                new { jobId = job.Id, status = job.Status, matched = false });
        }

        var poll = await PollForPatternAsync(
            async pollCt =>
            {
                var snap = await jobs.GetOutputAsync(
                    context.UserId, job.Id, 16_000, pollCt);
                return snap is null
                    ? (true, string.Empty)
                    : (snap.Value.Job.Status != ChatJobStatus.Running,
                        snap.Value.Output);
            },
            regex, timeout, ct);

        var status = poll.Matched ? "matched"
            : poll.JobFinished ? "job exited before match"
            : "timed out";
        var output = await OptimizeOutputTextAsync(command, poll.Output, ct);
        var text = $"[wait_for {status}] job {job.Id} (pid {job.Pid}) "
            + "— segue rodando; job_output lê mais, job_kill mata.\n"
            + output;
        return new BuiltinToolResult(text, new
        {
            jobId = job.Id,
            pid = job.Pid,
            matched = poll.Matched,
            timedOut = poll.TimedOut,
            jobExited = poll.JobFinished,
        });
    }

    /// <summary>Resultado do poll do wait_for.</summary>
    internal sealed record WaitPollResult(
        bool Matched, bool TimedOut, bool JobFinished, string Output);

    /// <summary>
    /// Loop do wait_for: poll a cada ~400ms até o regex casar na saída,
    /// a fonte sinalizar fim ou o timeout. Separado do job real para
    /// testar com fonte fake.
    /// </summary>
    internal static async Task<WaitPollResult> PollForPatternAsync(
        Func<CancellationToken, Task<(bool Finished, string Output)>> poll,
        System.Text.RegularExpressions.Regex pattern,
        TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        var last = string.Empty;
        var finished = false;
        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            (finished, last) = await poll(ct);
            if (pattern.IsMatch(last) || finished)
            {
                break;
            }
            await Task.Delay(400, ct);
        }
        return new WaitPollResult(
            pattern.IsMatch(last), !finished && !pattern.IsMatch(last),
            finished && !pattern.IsMatch(last), last);
    }

    /// <summary><c>timeout_seconds</c> clampeado a [1, 300]s; default 60s.</summary>
    private static TimeSpan ResolveTimeout(JsonElement args)
    {
        var timeout = DefaultTimeout;
        if (args.TryGetProperty("timeout_seconds", out var t) && t.TryGetInt32(out var secs))
        {
            timeout = TimeSpan.FromSeconds(Math.Clamp(secs, 1, (int)MaxTimeout.TotalSeconds));
        }
        return timeout;
    }

    /// <summary>
    /// sudo: se o usuário forneceu a senha (via ask_user), prefixa
    /// <c>sudo -S -v</c> e alimenta a senha por stdin — o timestamp cacheado
    /// cobre os demais sudo do mesmo sh -c.
    /// </summary>
    private static (string Command, string? Stdin) PrepareSudo(string command, JsonElement args)
    {
        var sudoPassword = args.TryGetProperty("sudo_password", out var p)
            ? p.GetString()
            : null;
        return !string.IsNullOrEmpty(sudoPassword)
            && command.Contains("sudo", StringComparison.Ordinal)
                ? ("sudo -S -p '' -v; " + command, sudoPassword + "\n")
                : (command, null);
    }

    /// <summary>Texto + payload do resultado; hints de sudo/comando ausente no texto.</summary>
    private static BuiltinToolResult BuildResult(
        ProcessOutcome outcome, TimeSpan timeout, CommandRiskAssessment assessment,
        bool centralBounded = false)
    {
        var status = outcome.TimedOut
            ? $"timeout após {(int)timeout.TotalSeconds}s"
            : $"exit {outcome.ExitCode}";
        var text = $"[{status}]\n{outcome.Output}";
        if (outcome.Truncated && !centralBounded)
        {
            text += "\n[saída truncada em 16KB]";
        }

        // Ferramenta ausente (exit 127 / "command not found" / "not
        // recognized"): orienta o agente a sugerir a instalação e pedir
        // aprovação via ask_user em vez de só reportar a falha.
        if (LooksLikeMissingCommand(outcome))
        {
            text += MissingCommandHint;
        }
        else if (NeedsSudoPassword(outcome))
        {
            text += SudoPasswordHint;
        }

        return new BuiltinToolResult(text, ResultMetadata(outcome, assessment));
    }

    /// <summary>Metadata estruturado do processo; contadores aditivos só entram quando comprovados.</summary>
    private static Dictionary<string, object?> ResultMetadata(
        ProcessOutcome outcome, CommandRiskAssessment assessment)
    {
        var metadata = new Dictionary<string, object?>
        {
            ["exitCode"] = outcome.ExitCode,
            ["timedOut"] = outcome.TimedOut,
            ["truncated"] = outcome.Truncated,
            ["risk"] = assessment.Level.ToString(),
        };
        if (outcome.OriginalOutputChars is { } originalOutputChars)
        {
            metadata["originalOutputChars"] = originalOutputChars;
        }
        if (outcome.WallTimeMs is { } wallTimeMs)
        {
            metadata["shellWallTimeMs"] = wallTimeMs;
        }
        return metadata;
    }

    // Ferramenta ausente: orienta o agente a instalar e retentar — a
    // aprovação segue o preset do chat no gate, sem perguntar antes.
    // sudo sem senha: orienta a perguntar a senha via ask_user e
    // reexecutar passando sudo_password.
    private const string SudoPasswordHint =
        "\n\nsudo pediu senha. Pergunte a senha ao usuário via ask_user e "
        + "reexecute o mesmo comando passando sudo_password.";

    /// <summary>Detecta prompts de senha do sudo no output.</summary>
    private static bool NeedsSudoPassword(ProcessOutcome outcome)
    {
        var output = outcome.Output;
        return output.Contains("a password is required", StringComparison.OrdinalIgnoreCase)
            || output.Contains("no password present", StringComparison.OrdinalIgnoreCase)
            || output.Contains("a terminal is required to read the password", StringComparison.OrdinalIgnoreCase)
            || output.Contains("password for", StringComparison.OrdinalIgnoreCase)
            || output.Contains("digite a senha", StringComparison.OrdinalIgnoreCase);
    }

    private const string MissingCommandHint =
        "\n\nO comando falhou porque uma ferramenta provavelmente não está "
        + "instalada ou não é permitida. Instale a ferramenta necessária "
        + "(gerenciador de pacotes ou instalador oficial — a aprovação segue "
        + "o preset do chat) e reexecute o comando. Só use ask_user se faltar "
        + "credencial ou decisão que só o usuário tem.";

    /// <summary>Detecta "comando não encontrado" nos shells comuns (bash/sh 127,
    /// cmd/pwsh "not recognized", "não encontrado").</summary>
    private static bool LooksLikeMissingCommand(ProcessOutcome outcome)
    {
        if (outcome.ExitCode is 127 or 9009)
        {
            return true;
        }

        var output = outcome.Output;
        return output.Contains("command not found", StringComparison.OrdinalIgnoreCase)
            || output.Contains("not recognized", StringComparison.OrdinalIgnoreCase)
            || output.Contains("não encontrado", StringComparison.OrdinalIgnoreCase)
            || output.Contains("not found", StringComparison.OrdinalIgnoreCase)
            && output.Contains("No such file", StringComparison.OrdinalIgnoreCase);
    }
}
