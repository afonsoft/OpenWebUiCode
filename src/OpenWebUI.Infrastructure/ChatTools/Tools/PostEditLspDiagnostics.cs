using System.Text;
using OpenWebUI.Infrastructure.Lsp;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// Coleta e formata diagnostics frescos depois de uma mutação de arquivo
/// (SPEC-20261204-post-edit-lsp-diagnostics). O resultado é informativo:
/// indisponibilidade/timeout do servidor nunca transforma uma edição
/// bem-sucedida em falha da tool.
/// </summary>
internal static class PostEditLspDiagnostics
{
    private static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Coleta diagnostics dos paths absolutos e formata o bloco textual.</summary>
    public static async Task<(string Text, object Details)?> CollectAsync(
        LspService lsp, string workdir, IEnumerable<string> absolutePaths, CancellationToken ct)
    {
        var files = new List<object>();
        var text = new StringBuilder();
        var paths = absolutePaths.Distinct(StringComparer.Ordinal)
            .Where(full => LspService.LanguageFor(full) is not null)
            .ToList();
        var batches = await Task.WhenAll(paths.Select(async full =>
            (Full: full, Batch: await lsp.CollectFileDiagnosticsAsync(
                workdir, full, PublishTimeout, ct))));
        foreach (var (full, batch) in batches)
        {
            var rel = WorkspaceFiles.RelativeOf(workdir, full);
            if (batch is null)
            {
                files.Add(new { path = rel, available = false, timedOut = false, count = 0 });
                text.AppendLine($"[lsp] {rel}: diagnostics indisponíveis.");
                continue;
            }

            var deduped = batch.Diagnostics.Distinct().ToList();
            var shown = deduped.Take(LspOptions.ResultCap).ToList();
            files.Add(new
            {
                path = rel,
                available = true,
                timedOut = batch.TimedOut,
                count = deduped.Count,
                diagnostics = shown.Select(d => new
                {
                    line = d.Line + 1,
                    col = d.Col + 1,
                    endLine = d.EndLine + 1,
                    endCol = d.EndCol + 1,
                    severity = SeverityName(d.Severity),
                    code = d.Code,
                    source = d.Source,
                    message = d.Message,
                }).ToList(),
            });

            if (batch.TimedOut)
            {
                text.AppendLine($"[lsp] {rel}: timeout aguardando diagnostics.");
            }
            else if (deduped.Count == 0)
            {
                text.AppendLine($"[lsp] {rel}: sem diagnostics.");
            }
            else
            {
                text.AppendLine($"[lsp] {rel}: {deduped.Count} diagnostic(s).");
                foreach (var d in shown)
                {
                    text.Append("  ").Append(rel)
                        .Append(':').Append(d.Line + 1)
                        .Append(':').Append(d.Col + 1)
                        .Append(' ').Append(SeverityName(d.Severity))
                        .Append(' ').AppendLine(d.Message.ReplaceLineEndings(" "));
                }
                if (deduped.Count > shown.Count)
                {
                    text.AppendLine($"  [...{deduped.Count - shown.Count} mais]");
                }
            }
        }
        return files.Count == 0 ? null : (text.ToString().TrimEnd(), new { files });
    }

    /// <summary>
    /// Retorna os dados de severidade nome.
    /// </summary>
    private static string SeverityName(int severity) => severity switch
    {
        1 => "error",
        2 => "warning",
        3 => "information",
        4 => "hint",
        _ => $"severity{severity}",
    };
}
