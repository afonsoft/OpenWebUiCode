using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>Escopo mínimo de propriedade de um output gerenciado.</summary>
/// <param name="UserId">Dono autorizado do output.</param>
/// <param name="ChatId">Chat dono, quando a execução pertence a um chat.</param>
/// <param name="RunId">Run de origem, retida para correlação/auditoria.</param>
public sealed record ToolOutputOwnerScope(
    string UserId,
    string? ChatId,
    string? RunId);

/// <summary>
/// Bound genérico pós-execução de outputs de tool
/// (SPEC-20261016-tool-output-bounding, Epic #398, slice #402): outputs
/// acima de <c>builtinTools.outputMaxLines</c>/<c>builtinTools.outputMaxBytes</c>
/// (2000 linhas / 50 KiB por padrão) são gravados completos —
/// <see cref="SecretScrubber.Scrub"/> antes de tocar o disco — em
/// <c>{data}/tool-output/tool_*.txt</c> e o modelo recebe head+tail
/// delimitados com um handle opaco para leitura posterior via
/// <c>file_read</c>. Handles novos carregam sidecar mínimo de ownership;
/// paths absolutos antigos continuam apenas na allowlist legacy de
/// <see cref="TryResolveManaged"/> durante a retenção. Cleanup de arquivos
/// &gt;7 dias roda no ciclo de manutenção.
/// </summary>
public partial class ToolOutputService(
    ConfigService config,
    Microsoft.Extensions.Hosting.IHostEnvironment env,
    ILogger<ToolOutputService> logger)
{
    /// <summary>Default de linhas por resultado de tool (RF-001).</summary>
    public const int DefaultMaxLines = 2000;

    /// <summary>Default de bytes por resultado de tool (50 KiB, RF-001).</summary>
    public const int DefaultMaxBytes = 50 * 1024;

    /// <summary>Prefixo opaco de handles novos.</summary>
    private const string HandlePrefix = "tool-output://";

    /// <summary>Retenção dos arquivos gerenciados (RF-004).</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    /// <summary>Parte do head no limite de linhas (resto vai pro tail).</summary>
    private const double HeadShare = 0.7;

    private const int MaxSidecarBytes = 4096;

    private const string SidecarExtension = ".json";

    private string OutputDir =>
        Path.Join(DataPaths.Root(env.ContentRootPath), "tool-output");

    /// <summary>Resultado do bound (texto final + handle gerenciado quando houve overflow).</summary>
    public sealed record BoundResult(
        string Text,
        bool Truncated,
        string? OutputHandle = null,
        int TotalLines = 0,
        int TotalBytes = 0);

    private sealed record ManagedWrite(string Handle);

    private sealed record OwnershipMetadata(
        string UserId,
        string? ChatId,
        string? RunId,
        string ToolName,
        DateTimeOffset CreatedAtUtc,
        DateTimeOffset ExpiresAtUtc);

    /// <summary>Se o valor tem a forma de URI de um handle gerenciado.</summary>
    public static bool IsHandleUri(string? value) =>
        value is not null && value.StartsWith(HandlePrefix, StringComparison.Ordinal);

    /// <summary>
    /// Aplica o bound no <paramref name="text"/> já scrubbed da tool.
    /// Overflow → grava o output completo (re-scrub defensivo) e devolve
    /// head 70%/tail 30% com marcador de truncamento. Falha de escrita
    /// cai no fallback sem arquivo (workspace read-only).
    /// </summary>
    /// <param name="text">Output da tool (pós-execute, pós-scrub).</param>
    /// <param name="toolName">Nome da tool (legibilidade do arquivo).</param>
    /// <param name="owner">Dono user/chat/run autorizado a recuperar o output.</param>
    /// <param name="ct">Cancelamento.</param>
    public async Task<BoundResult> BoundAsync(
        string text, string toolName, ToolOutputOwnerScope owner,
        CancellationToken ct = default)
    {
        var maxLines = Math.Clamp(
            await config.GetAsync("builtinTools.outputMaxLines", DefaultMaxLines, ct),
            10, 100_000);
        var maxBytes = Math.Clamp(
            await config.GetAsync("builtinTools.outputMaxBytes", DefaultMaxBytes, ct),
            1024, 10 * 1024 * 1024);

        var lines = text.Split('\n');
        var totalBytes = Encoding.UTF8.GetByteCount(text);
        if (lines.Length <= maxLines && totalBytes <= maxBytes)
        {
            return new BoundResult(text, Truncated: false);
        }

        var headLines = (int)(maxLines * HeadShare);
        var tailLines = maxLines - headLines;
        var scrubbed = SecretScrubber.Scrub(text) ?? text;

        ManagedWrite? managed = null;
        try
        {
            managed = await WriteManagedAsync(toolName, scrubbed, owner, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Data dir read-only — só trunca, sem arquivo (edge case do SPEC).
            logger.LogWarning(ex, "tool-output: escrita falhou — devolvendo só truncado.");
        }

        var sb = new StringBuilder(capacity: Math.Min(maxBytes + 1024, text.Length));
        AppendLines(sb, lines, 0, headLines, ref maxBytes);
        var marker = managed is null
            ? $"[... {lines.Length} linhas omitidas — output excedeu o limite ...]"
            : $"[... {CountOmitted(lines, headLines, tailLines)} linhas omitidas — "
                + $"output completo: {managed.Handle} ({lines.Length} linhas, "
                + $"{totalBytes} B) ...]";
        sb.Append(marker).Append('\n');
        var start = Math.Max(headLines, lines.Length - tailLines);
        AppendLines(sb, lines, start, lines.Length - start, ref maxBytes);
        return new BoundResult(sb.ToString(), Truncated: true, managed?.Handle,
            lines.Length, totalBytes);
    }

    /// <summary>
    /// Resolve um handle opaco novo para o path interno somente quando o
    /// escopo user/chat confere com o sidecar persistido. Sidecar ausente,
    /// corrompido, expirado ou ownership divergente falha fechado com null.
    /// </summary>
    /// <param name="handle">Handle opaco recebido pelo modelo.</param>
    /// <param name="scope">Escopo da invocation atual.</param>
    /// <param name="ct">Cancelamento.</param>
    public async Task<string?> TryResolveHandleAsync(
        string? handle, ToolOutputOwnerScope scope, CancellationToken ct = default)
    {
        if (!IsHandleUri(handle))
        {
            return null;
        }

        var id = handle![HandlePrefix.Length..];
        if (id.Length != 32 || id.Any(c => !Uri.IsHexDigit(c) || char.IsUpper(c)))
        {
            return null;
        }

        try
        {
            var files = Directory.EnumerateFiles(OutputDir, $"tool_*_{id}.txt")
                .Take(2).ToArray();
            if (files.Length != 1)
            {
                return null;
            }

            var output = files[0];
            var sidecar = Path.ChangeExtension(output, SidecarExtension);
            return await OwnershipMatchesAsync(sidecar, scope, ct) ? output : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Resolve um path absoluto gerenciado preservando compatibilidade legacy:
    /// arquivos antigos sem sidecar seguem apenas a allowlist estrita; arquivos
    /// com sidecar de ownership exigem o mesmo escopo user/chat do handle.
    /// </summary>
    /// <param name="path">Path absoluto candidato dentro do diretório gerenciado.</param>
    /// <param name="scope">Escopo da invocation atual.</param>
    /// <param name="ct">Cancelamento.</param>
    public async Task<string?> TryResolveOwnedManagedAsync(
        string? path, ToolOutputOwnerScope scope, CancellationToken ct = default)
    {
        var managed = TryResolveManaged(path);
        if (managed is null)
        {
            return null;
        }

        var sidecar = Path.ChangeExtension(managed, SidecarExtension);
        if (!File.Exists(sidecar))
        {
            return managed;
        }

        return await OwnershipMatchesAsync(sidecar, scope, ct) ? managed : null;
    }

    /// <summary>
    /// Resolve um path absoluto legado sob <c>{data}/tool-output/</c> para
    /// <c>file_read</c> (RF-005): só nomes <c>tool_*.txt</c>, sem
    /// subdiretório nem traversal — null quando fora da allowlist.
    /// </summary>
    public string? TryResolveManaged(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
        {
            return null;
        }

        var name = Path.GetFileName(path);
        if (name is null || !name.StartsWith("tool_", StringComparison.Ordinal)
            || !name.EndsWith(".txt", StringComparison.Ordinal))
        {
            return null;
        }

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return null;
        }

        var dir = Path.GetDirectoryName(full);
        return dir is not null
            && CommandRiskClassifier.PathInside(OutputDir, full)
            && string.Equals(
                Path.GetFullPath(dir), Path.GetFullPath(OutputDir),
                StringComparison.Ordinal)
            ? full
            : null;
    }

    /// <summary>Remove outputs e sidecars <c>tool_*</c> com mais de <paramref name="maxAge"/> (RF-004).</summary>
    public Task<int> CleanupAsync(TimeSpan? maxAge = null, CancellationToken ct = default)
    {
        var cutoff = DateTime.UtcNow - (maxAge ?? Retention);
        var removed = 0;
        var removedSidecars = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (!Directory.Exists(OutputDir))
            {
                return Task.FromResult(0);
            }

            removed += CleanupExpiredOutputs(cutoff, removedSidecars, ct);
            removed += CleanupOrphanSidecars(cutoff, removedSidecars, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "tool-output cleanup falhou.");
        }

        if (removed > 0)
        {
            LogCleanupRemoved(logger, removed);
        }

        return Task.FromResult(removed);
    }

    /// <summary>Remove outputs <c>tool_*.txt</c> expirados junto com seus
    /// sidecars, registrando os sidecars já removidos para o passe de
    /// órfãos. Falhas individuais são best effort com warning.</summary>
    private int CleanupExpiredOutputs(
        DateTime cutoff, HashSet<string> removedSidecars, CancellationToken ct)
    {
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(OutputDir, "tool_*.txt"))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    File.Delete(file);
                    removed++;
                    var sidecar = Path.ChangeExtension(file, SidecarExtension);
                    if (File.Exists(sidecar))
                    {
                        File.Delete(sidecar);
                        removed++;
                        removedSidecars.Add(sidecar);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "tool-output cleanup: não removeu {File}", file);
            }
        }
        return removed;
    }

    /// <summary>Remove sidecars órfãos (sem output correspondente) ou
    /// expirados, pulando os já removidos no passe de outputs.</summary>
    private int CleanupOrphanSidecars(
        DateTime cutoff, HashSet<string> removedSidecars, CancellationToken ct)
    {
        var removed = 0;
        foreach (var sidecar in Directory.EnumerateFiles(OutputDir, "tool_*.json"))
        {
            ct.ThrowIfCancellationRequested();
            if (removedSidecars.Contains(sidecar))
            {
                continue;
            }
            try
            {
                var output = Path.ChangeExtension(sidecar, ".txt");
                if (!File.Exists(output) || File.GetLastWriteTimeUtc(sidecar) < cutoff)
                {
                    File.Delete(sidecar);
                    removed++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "tool-output cleanup: não removeu {File}", sidecar);
            }
        }
        return removed;
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "tool-output cleanup: {Removed} arquivos removidos.")]
    private static partial void LogCleanupRemoved(
        ILogger logger, int removed);

    /// <summary>Escrita atômica (tmp + rename) do output completo scrubbed e sidecar de ownership.</summary>
    private async Task<ManagedWrite> WriteManagedAsync(
        string toolName, string text, ToolOutputOwnerScope owner, CancellationToken ct)
    {
        Directory.CreateDirectory(OutputDir);
        var safe = new string([.. toolName.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_')]);
        var id = Guid.NewGuid().ToString("N");
        var file = Path.Join(OutputDir, $"tool_{safe}_{id}.txt");
        var sidecar = Path.ChangeExtension(file, SidecarExtension);
        var tmp = file + ".tmp";
        var sidecarTmp = sidecar + ".tmp";
        try
        {
            await File.WriteAllTextAsync(tmp, text, ct);
            var now = DateTimeOffset.UtcNow;
            var metadata = new OwnershipMetadata(
                owner.UserId, owner.ChatId, owner.RunId, toolName, now, now + Retention);
            await File.WriteAllTextAsync(
                sidecarTmp, JsonSerializer.Serialize(metadata), ct);
            File.Move(sidecarTmp, sidecar, overwrite: true);
            try
            {
                File.Move(tmp, file, overwrite: true);
            }
            catch
            {
                TryDelete(sidecar);
                throw;
            }
            return new ManagedWrite(HandlePrefix + id);
        }
        catch
        {
            TryDelete(tmp);
            TryDelete(sidecarTmp);
            TryDelete(file);
            TryDelete(sidecar);
            throw;
        }
    }

    private static async Task<bool> OwnershipMatchesAsync(
        string sidecar, ToolOutputOwnerScope scope, CancellationToken ct)
    {
        try
        {
            if (!File.Exists(sidecar) || new FileInfo(sidecar).Length > MaxSidecarBytes)
            {
                return false;
            }

            var json = await File.ReadAllTextAsync(sidecar, ct);
            var metadata = JsonSerializer.Deserialize<OwnershipMetadata>(json);
            return metadata is not null
                && metadata.ExpiresAtUtc > DateTimeOffset.UtcNow
                && string.Equals(metadata.UserId, scope.UserId, StringComparison.Ordinal)
                && (metadata.ChatId is null
                    || string.Equals(metadata.ChatId, scope.ChatId, StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or JsonException)
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException) { /* best effort de cleanup compensatório. */ }
        catch (UnauthorizedAccessException) { /* best effort de cleanup compensatório. */ }
    }

    /// <summary>
    /// Acrescenta linhas.
    /// </summary>
    private static void AppendLines(
        StringBuilder sb, string[] lines, int start, int count, ref int budgetBytes)
    {
        var end = Math.Min(lines.Length, start + count);
        for (var i = start; i < end && budgetBytes > 0; i++)
        {
            var line = lines[i];
            var bytes = Encoding.UTF8.GetByteCount(line) + 1;
            if (bytes > budgetBytes)
            {
                var room = Math.Max(0, budgetBytes - 16);
                sb.Append(Encoding.UTF8.GetString(
                    Encoding.UTF8.GetBytes(line).AsSpan(0, room)));
                sb.Append("\n[... linha truncada por bytes ...]\n");
                budgetBytes = 0;
                return;
            }

            sb.Append(line).Append('\n');
            budgetBytes -= bytes;
        }
    }

    /// <summary>
    /// Retorna os dados de contagem omitted.
    /// </summary>
    private static int CountOmitted(string[] lines, int head, int tail) =>
        Math.Max(0, lines.Length - head - tail);
}
