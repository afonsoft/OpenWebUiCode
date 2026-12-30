using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>Resultado de um merge worktree → workdir principal.</summary>
/// <param name="Merged">True quando todos os arquivos aplicaram e o worktree foi removido.</param>
/// <param name="Applied">Paths relativos aplicados no workdir principal.</param>
/// <param name="Conflicts">Arquivos que falharam no <c>git apply --check</c> (nunca forçados).</param>
/// <param name="Error">Erro inesperado (quando há, Merged=false).</param>
public sealed record WorktreeMergeResult(
    bool Merged,
    IReadOnlyList<string> Applied,
    IReadOnlyList<string> Conflicts,
    string? Error = null);

/// <summary>
/// Worktrees git por run (SPEC-20261009-worktree-format-hooks, E16 S9):
/// quando <c>Workspace:RunIsolation=worktree</c>, cada run com tools ganha
/// um checkout isolado em <c>data/worktrees/{userId}/{runId}</c> —
/// <c>git worktree add --detach</c> no HEAD do workdir principal
/// (detached: a branch aberta no checkout principal não pode ser
/// re-check-out; o diff é sempre comparado com HEAD).
/// O worktree sobrevive ao fim da run: a aba Changes lê dele e o botão
/// "Merge into workspace" aplica o diff. A remoção acontece no merge
/// bem-sucedido ou no prune de órfãos no boot
/// (<see cref="PruneOrphansAsync"/>, TTL <c>Workspace:WorktreeTtlHours</c>,
/// default 168h). Sem git ou sem repo no workdir → fallback
/// <c>shared</c> com aviso (o executor emite evento status).
/// </summary>
public sealed partial class WorktreeService(
    IHostEnvironment env,
    IConfiguration configuration,
    IServiceScopeFactory scopeFactory,
    ILogger<WorktreeService> logger)
{
    [LoggerMessage(Level = LogLevel.Information,
        Message = "Worktree órfão removido: {Dir}")]
    private static partial void LogOrphanRemoved(ILogger logger, string dir);

    private const string WorktreeArg = "worktree";
    private const string RevParseArg = "rev-parse";
    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(1);
    private const int MaxErrorChars = 240;
    private const string BaseMetadataSuffix = ".openwebui-base";

    /// <summary>True quando o isolamento por run está ligado (default: <c>shared</c>).</summary>
    public bool IsolationEnabled => string.Equals(
        configuration["Workspace:RunIsolation"], WorktreeArg, StringComparison.OrdinalIgnoreCase);

    /// <summary>Horas até um worktree órfão/encerrado ser removido (default 7 dias).</summary>
    private int OrphanTtlHours => configuration.GetValue("Workspace:WorktreeTtlHours", 168);

    /// <summary>Raiz dos worktrees do usuário.</summary>
    public string WorktreesRoot(string userId) =>
        Path.Join(DataPaths.Root(env.ContentRootPath), "worktrees", Sanitize(userId));

    /// <summary>Caminho determinístico do worktree da run.</summary>
    public string PathFor(string userId, string runId) =>
        Path.Join(WorktreesRoot(userId), Sanitize(runId));

    /// <summary>Worktree existente da run (null quando não há).</summary>
    public string? ResolveIsolated(string userId, string runId)
    {
        var dir = PathFor(userId, runId);
        return Directory.Exists(dir) ? dir : null;
    }

    /// <summary>
    /// Cria o worktree da run em <paramref name="mainWorkdir"/> quando o
    /// isolamento está ligado. Devolve o caminho do worktree ou null com
    /// <c>Warning</c> descrevendo o fallback <c>shared</c>.
    /// </summary>
    public async Task<(string? Worktree, string? Warning)> TryCreateForRunAsync(
        string userId, string runId, string mainWorkdir, CancellationToken ct,
        bool force = false)
    {
        if (!IsolationEnabled && !force)
        {
            return (null, null);
        }

        if (await RunGitAsync(mainWorkdir, ct, RevParseArg, "--git-dir") is null)
        {
            return (null, "worktree off — workdir sem repo git; run usa o workdir compartilhado");
        }

        var dir = PathFor(userId, runId);
        if (Directory.Exists(dir))
        {
            // Sobra de uma tentativa anterior com o mesmo id — remove antes.
            await RemoveAsync(mainWorkdir, dir, ct);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(dir)!);
        var error = await RunGitLoggedAsync(
            mainWorkdir, ct, WorktreeArg, "add", "--detach", dir, "HEAD");
        if (error is not null)
        {
            logger.LogWarning(
                "git worktree add falhou ({Error}) — run {RunId} segue em shared", error, runId);
            return (null, $"worktree off ({error}) — run usa o workdir compartilhado");
        }

        if ((await RunGitAsync(dir, ct, RevParseArg, "HEAD"))?.Trim() is { } baseSha
            && IsGitSha(baseSha))
        {
            try
            {
                await File.WriteAllTextAsync(BaseMetadataPath(dir), baseSha + "\n", ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Falha ao gravar base do worktree {Dir}", dir);
            }
        }

        return (dir, null);
    }

    /// <summary>
    /// Remove o worktree isolado de uma run específica (delete de chat):
    /// resolve <c>data/worktrees/{user}/{run}</c> e aplica
    /// <see cref="RemoveAsync"/> — libera o disco imediatamente em vez de
    /// esperar o sweep de órfãos por TTL.
    /// </summary>
    /// <returns>O diretório removido (para limpeza dos checkpoints do
    /// chamador) ou null quando não existia.</returns>
    public async Task<string?> DeleteForRunAsync(
        string userId, string runId, string mainWorkdir, CancellationToken ct)
    {
        var dir = ResolveIsolated(userId, runId);
        if (dir is null)
        {
            return null;
        }
        await RemoveAsync(mainWorkdir, dir, ct);
        return dir;
    }

    /// <summary>
    /// Remove o worktree: <c>git worktree remove --force</c> + <c>prune</c>;
    /// se o repo principal não responder, deleta o diretório direto.
    /// </summary>
    public async Task RemoveAsync(string mainWorkdir, string worktreePath, CancellationToken ct)
    {
        var error = await RunGitLoggedAsync(
            mainWorkdir, ct, WorktreeArg, "remove", "--force", worktreePath);
        if (error is not null && Directory.Exists(worktreePath))
        {
            TryDelete(worktreePath);
        }

        _ = await RunGitAsync(mainWorkdir, ct, WorktreeArg, "prune");
        TryDeleteFile(BaseMetadataPath(worktreePath));
    }

    /// <summary>
    /// Aplica o diff do worktree no workdir principal (RF-002). Cada
    /// arquivo é validado com <c>git apply --check</c> implícito: os que
    /// falham viram conflitos listados e nunca são forçados. Merge
    /// completo remove o worktree; com conflito ele permanece para nova
    /// tentativa depois de resolvido à mão.
    /// </summary>
    public async Task<WorktreeMergeResult> MergeAsync(
        string mainWorkdir, string worktreePath, CancellationToken ct)
    {
        if (!Directory.Exists(worktreePath))
        {
            return new WorktreeMergeResult(false, [], [], "Worktree não existe.");
        }

        // Intent-to-add faz o diff cobrir também arquivos untracked; o reset
        // limpa o índice depois. A base gravada na criação preserva mudanças
        // que a própria run commitou no worktree (HEAD já teria avançado).
        var diffBase = await ResolveDiffBaseAsync(worktreePath, mainWorkdir, ct) ?? "HEAD";
        _ = await RunGitAsync(worktreePath, ct, "add", "--intent-to-add", "--all");
        var patch = await RunGitAsync(
            worktreePath, ct, "diff", diffBase, "--binary", "--no-renames");
        _ = await RunGitAsync(worktreePath, ct, "reset");

        if (patch is null)
        {
            return new WorktreeMergeResult(false, [], [], "Falha ao calcular o diff do worktree.");
        }

        if (string.IsNullOrWhiteSpace(patch))
        {
            await RemoveAsync(mainWorkdir, worktreePath, ct);
            return new WorktreeMergeResult(true, [], []);
        }

        var applied = new List<string>();
        var conflicts = new List<string>();
        foreach (var (file, filePatch) in SplitPerFile(patch))
        {
            // Sem --check separado: git apply é atômico por patch, então um
            // arquivo que falha sai intacto — exit≠0 já vira conflito.
            var (code, _, err) = await RunGitInputAsync(
                mainWorkdir, filePatch, ct, "apply", "--whitespace=nowarn");
            if (code == 0)
            {
                applied.Add(file);
            }
            else
            {
                conflicts.Add($"{file}: {FirstLine(err)}");
            }
        }

        if (conflicts.Count > 0)
        {
            return new WorktreeMergeResult(false, applied, conflicts);
        }

        await RemoveAsync(mainWorkdir, worktreePath, ct);
        return new WorktreeMergeResult(true, applied, conflicts);
    }

    /// <summary>
    /// Limpeza no boot (RF-005): remove worktrees cuja run não existe mais
    /// ou já terminou há mais de <c>Workspace:WorktreeTtlHours</c>.
    /// </summary>
    public async Task PruneOrphansAsync(CancellationToken ct)
    {
        try
        {
            var root = Path.Join(DataPaths.Root(env.ContentRootPath), "worktrees");
            if (!Directory.Exists(root))
            {
                return;
            }

            var cutoff = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (long)OrphanTtlHours * 3600;
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var repos = scope.ServiceProvider.GetRequiredService<WorkspaceRepoService>();

            foreach (var userDir in Directory.EnumerateDirectories(root))
            {
                var userId = Path.GetFileName(userDir);
                string? mainWorkdir = null;
                foreach (var wtDir in Directory.EnumerateDirectories(userDir))
                {
                    var runId = Path.GetFileName(wtDir);
                    var run = await db.ChatRuns.AsNoTracking()
                        .Where(r => r.Id == runId)
                        .Select(r => new { r.CompletedAt })
                        .FirstOrDefaultAsync(ct);

                    // Órfão = run inexistente ou terminada além do TTL.
                    var orphan = run is null
                        || (run.CompletedAt is not null && run.CompletedAt < cutoff);
                    if (!orphan)
                    {
                        continue;
                    }

                    mainWorkdir ??= await repos.ResolveWorkdirAsync(userId, ct);
                    await RemoveAsync(mainWorkdir, wtDir, ct);
                    LogOrphanRemoved(logger, wtDir);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Prune de worktrees órfãos falhou.");
        }
    }

    /// <summary>Divide um unified diff multi-arquivo em patches por arquivo.</summary>
    private static IEnumerable<(string File, string Patch)> SplitPerFile(string patch)
    {
        var current = new StringBuilder();
        string? file = null;
        foreach (var rawLine in patch.Split('\n'))
        {
            var line = rawLine;
            if (line.StartsWith("diff --git ", StringComparison.Ordinal) && file is not null)
            {
                yield return (file, current.ToString());
                current.Clear();
                file = null;
            }

            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                // "diff --git a/x b/y" → path do lado b/.
                var marker = line.IndexOf(" b/", StringComparison.Ordinal);
                file = marker > 0 ? line[(marker + 3)..].TrimEnd('\r') : line[11..].TrimEnd('\r');
            }

            current.Append(line).Append('\n');
        }

        if (file is not null && current.Length > 0)
        {
            yield return (file, current.ToString());
        }
    }

    /// <summary>
    /// Resolve o caminho de base metadados.
    /// </summary>
    private static string BaseMetadataPath(string worktreePath) =>
        worktreePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + BaseMetadataSuffix;

    /// <summary>
    /// Resolve diff base de forma assíncrona.
    /// </summary>
    private static async Task<string?> ResolveDiffBaseAsync(
        string worktreePath, string? mainWorkdir, CancellationToken ct)
    {
        if (await ReadRecordedBaseAsync(worktreePath, ct) is { } recorded
            && await CommitExistsAsync(worktreePath, recorded, ct))
        {
            return recorded;
        }

        mainWorkdir ??= await TryResolveMainWorkdirAsync(worktreePath, ct);
        if (mainWorkdir is null)
        {
            return null;
        }

        var mainHead = (await RunGitAsync(mainWorkdir, ct, RevParseArg, "HEAD"))?.Trim();
        if (mainHead is null || !IsGitSha(mainHead))
        {
            return null;
        }

        var mergeBase = (await RunGitAsync(
            worktreePath, ct, "merge-base", "HEAD", mainHead))?.Trim();
        return mergeBase is not null && IsGitSha(mergeBase) ? mergeBase : null;
    }

    /// <summary>
    /// Verifica se o commit existe no repositório de forma assíncrona.
    /// </summary>
    private static async Task<bool> CommitExistsAsync(
        string worktreePath, string sha, CancellationToken ct) =>
        await RunGitAsync(worktreePath, ct, "cat-file", "-e", sha + "^{commit}") is not null;

    /// <summary>
    /// Tenta executar resolve fluxo principal workdir e indica se a operação foi bem-sucedida de forma assíncrona.
    /// </summary>
    private static async Task<string?> TryResolveMainWorkdirAsync(
        string worktreePath, CancellationToken ct)
    {
        var gitCommon = (await RunGitAsync(
            worktreePath, ct, RevParseArg, "--git-common-dir"))?.Trim();
        if (string.IsNullOrWhiteSpace(gitCommon))
        {
            return null;
        }

        var fullCommon = Path.GetFullPath(Path.IsPathRooted(gitCommon)
            ? gitCommon
            : Path.Join(worktreePath, gitCommon));
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(Path.GetFileName(fullCommon), ".git", comparison)
            ? Directory.GetParent(fullCommon)?.FullName
            : null;
    }

    /// <summary>
    /// Lê os dados de recorded base de forma assíncrona.
    /// </summary>
    private static async Task<string?> ReadRecordedBaseAsync(
        string worktreePath, CancellationToken ct)
    {
        try
        {
            var path = BaseMetadataPath(worktreePath);
            if (!File.Exists(path))
            {
                return null;
            }

            var sha = (await File.ReadAllTextAsync(path, ct)).Trim();
            return IsGitSha(sha) ? sha : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Verifica se Git sha atende à condição esperada.
    /// </summary>
    private static bool IsGitSha(string value) =>
        value.Length is 40 or 64 && value.All(Uri.IsHexDigit);

    /// <summary>
    /// Tenta executar remoção e indica se a operação foi bem-sucedida.
    /// </summary>
    private void TryDelete(string dir)
    {
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Falha ao remover diretório de worktree {Dir}", dir);
        }
    }

    /// <summary>
    /// Tenta executar remoção arquivo e indica se a operação foi bem-sucedida.
    /// </summary>
    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Falha ao remover metadata de worktree {Path}", path);
        }
    }

    /// <summary>
    /// <c>git status --porcelain</c> do worktree (SPEC-20261010-worktree-review):
    /// não-vazio = há mudanças (tracked ou untracked) a revisar.
    /// </summary>
    public static async Task<string?> StatusPorcelainAsync(string worktreePath, CancellationToken ct) =>
        await RunGitAsync(worktreePath, ct, "status", "--porcelain");

    /// <summary>
    /// git genérico no workdir (SPEC-20261121-dev-pipeline): devolve stdout
    /// em sucesso, <c>null</c> em falha — usado pelo commit determinístico
    /// do orquestrador.
    /// </summary>
    public static async Task<string?> GitOutputAsync(
        string workdir, CancellationToken ct, params string[] args) =>
        await RunGitAsync(workdir, ct, args);

    /// <summary>git genérico: devolve a 1ª linha do erro ou null em sucesso.</summary>
    public static async Task<string?> GitErrorAsync(
        string workdir, CancellationToken ct, params string[] args) =>
        await RunGitLoggedAsync(workdir, ct, args);

    /// <summary>
    /// Diff do worktree contra a base gravada na criação (fallback: HEAD em
    /// worktrees antigos) — <paramref name="stat"/>=true devolve só
    /// <c>--stat</c>; senão o patch completo (binário, sem renames). O
    /// intent-to-add faz o diff cobrir também arquivos untracked; o índice é
    /// restaurado com <c>reset</c> no fim.
    /// </summary>
    public static async Task<string?> DiffAsync(
        string worktreePath, CancellationToken ct, bool stat = false)
    {
        var diffBase = await ResolveDiffBaseAsync(worktreePath, null, ct) ?? "HEAD";
        _ = await RunGitAsync(worktreePath, ct, "add", "--intent-to-add", "--all");
        var output = stat
            ? await RunGitAsync(worktreePath, ct, "diff", diffBase, "--stat")
            : await RunGitAsync(worktreePath, ct, "diff", diffBase, "--binary", "--no-renames");
        _ = await RunGitAsync(worktreePath, ct, "reset");
        return output;
    }

    /// <summary>
    /// SPEC-20261124-autonomous-delivery RF-002: garante que o workdir
    /// não está numa branch protegida antes do commit determinístico —
    /// se estiver, cria <c>feature/agent-{slug}</c> e devolve o nome;
    /// se já está numa branch de trabalho (ou fora de repo), null.
    /// </summary>
    public static async Task<string?> EnsureWorkBranchAsync(
        string workdir, string slug, ISet<string> protectedSet, CancellationToken ct)
    {
        var current = (await RunGitAsync(
            workdir, ct, RevParseArg, "--abbrev-ref", "HEAD"))?.Trim();
        if (current is null || !protectedSet.Contains(current))
        {
            return null;
        }

        var branch = $"feature/agent-{DateTime.UtcNow:yyyyMMdd}-{slug}";
        var err = await RunGitLoggedAsync(workdir, ct, "checkout", "-b", branch);
        return err is null ? branch : null;
    }

    /// <summary>
    /// SPEC-20261124-autonomous-delivery RF-002: tenta <c>gh pr create
    /// --fill</c> quando gh existe, o remote é GitHub e a env carrega
    /// GH_TOKEN (managed PAT). Devolve a URL do PR, ou a razão do skip
    /// em <paramref name="note"/> — PR nunca é fatal pra pipeline.
    /// </summary>
    public static async Task<string?> TryCreatePrAsync(
        string workdir,
        IReadOnlyDictionary<string, string> env,
        CancellationToken ct,
        Func<string, CancellationToken, Task<(int Code, string Stdout, string Stderr)>>? runner = null)
    {
        var remote = await RunGitAsync(workdir, ct, "remote", "get-url", "origin");
        if (remote is null || !remote.Contains("github.com", StringComparison.OrdinalIgnoreCase))
        {
            return null; // remoto não-GitHub ou inexistente — nada a fazer
        }

        if (!env.TryGetValue("GH_TOKEN", out var token) || token.Length == 0)
        {
            return null; // sem PAT gerenciado — gh não autentica
        }

        runner ??= RunWithEnvAsync;
        var (code, stdout, _) = await runner(workdir, ct);
        return code == 0 && stdout.Trim().StartsWith("http", StringComparison.Ordinal)
            ? stdout.Trim()
            : null;

        Task<(int, string, string)> RunWithEnvAsync(
            string dir, CancellationToken cancel)
        {
            var psi = new ProcessStartInfo
            {
                FileName = ExecutableResolver.Resolve("gh"),
                WorkingDirectory = dir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in new[] { "pr", "create", "--fill" })
            {
                psi.ArgumentList.Add(arg);
            }
            foreach (var (k, v) in env)
            {
                psi.Environment[k] = v;
            }
            return RunProcessAsync(psi, cancel);
        }
    }

    /// <summary>git genérico com env extra (ex.: GH_TOKEN pra gh/git).</summary>
    private static async Task<(int Code, string Stdout, string Stderr)> RunProcessAsync(
        ProcessStartInfo psi, CancellationToken ct)
    {
        try
        {
            using var process = Process.Start(psi);
            if (process is null)
            {
                return (-1, "", "processo não iniciou");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(GitTimeout);
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode, await stdout, await stderr);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException
            or OperationCanceledException)
        {
            return (-1, "", ex.Message);
        }
    }

    /// <summary>
    /// Executa um comando Git de forma assíncrona.
    /// </summary>
    private static async Task<string?> RunGitAsync(string workdir, CancellationToken ct, params string[] args)
    {
        var (code, stdout, _) = await RunGitInputAsync(workdir, null, ct, args);
        return code == 0 ? stdout : null;
    }

    /// <summary>git -C workdir args; devolve a 1ª linha do erro ou null em sucesso.</summary>
    private static async Task<string?> RunGitLoggedAsync(
        string workdir, CancellationToken ct, params string[] args)
    {
        var (code, _, stderr) = await RunGitInputAsync(workdir, null, ct, args);
        return code == 0 ? null : FirstLine(stderr);
    }

    /// <summary>git -C workdir args com patch opcional no stdin.</summary>
    private static async Task<(int Code, string Stdout, string Stderr)> RunGitInputAsync(
        string workdir, string? stdin, CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ExecutableResolver.Resolve("git"),
            WorkingDirectory = workdir,
            RedirectStandardInput = stdin is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // Checkouts/worktrees no volume DATA_ROOT podem ter outro dono —
        // evita "detected dubious ownership" sem mexer em config global.
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("safe.directory=*");
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        try
        {
            using var process = Process.Start(psi);
            if (process is null)
            {
                return (-1, "", "git não iniciou");
            }

            if (stdin is not null)
            {
                await process.StandardInput.WriteAsync(stdin);
                process.StandardInput.Close();
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(GitTimeout);
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode, await stdout, await stderr);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return (-1, "", ex.Message);
        }
    }

    /// <summary>
    /// Seleciona o primeiro item de linha.
    /// </summary>
    private static string FirstLine(string text)
    {
        var line = text.Split('\n')
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.Length > 0, "");
        return line.Length > MaxErrorChars ? line[..MaxErrorChars] : line;
    }

    /// <summary>
    /// Remove ou substitui conteúdo inseguro do valor informado.
    /// </summary>
    private static string Sanitize(string id)
    {
        var chars = id.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        return new string(chars.ToArray());
    }
}
