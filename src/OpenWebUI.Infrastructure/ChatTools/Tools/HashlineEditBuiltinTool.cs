using System.Text.Json;
using OpenWebUI.Infrastructure.Lsp;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// <c>builtin:hashline_edit</c> — edição ancorada por snapshot e linhas
/// (SPEC-20261205-hashline-editing). O snapshot cobre o arquivo inteiro; se a
/// base estiver stale a tool falha antes de validar/aplicar qualquer operação.
/// </summary>
public sealed class HashlineEditBuiltinTool(
    LspService? lsp = null,
    FormatHookService? formatHook = null,
    ExternalAccessRegistry? external = null) : IBuiltinChatTool
{
    private const string ReplaceOperation = "replace";
    private const string InsertOperation = "insert";
    private const string DeleteOperation = "delete";
    private const string MoveOperation = "move";

    /// <inheritdoc />
    public string Name => "hashline_edit";

    /// <inheritdoc />
    public string Description =>
        "Edit a file by numbered lines against a file_read hashline snapshot — use after file_read with hashline=true.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "Path relative to the workspace." },
            "snapshot": { "type": "string", "description": "Snapshot hash returned by file_read hashline=true." },
            "operations": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "op": { "type": "string", "enum": ["replace", "insert", "delete", "move"] },
                  "start": { "type": "integer" },
                  "end": { "type": "integer" },
                  "before": { "type": "integer" },
                  "after": { "type": "integer" },
                  "text": { "type": "string" }
                },
                "required": ["op"]
              },
              "description": "Line operations using 1-based inclusive ranges from the snapshotted file."
            }
          },
          "required": ["path", "snapshot", "operations"]
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Write;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    private (string? Full, string? Rel, string? Error) ValidateTarget(
        string path, BuiltinToolContext context)
    {
        if (ReferenceService.TrySplitRef(path, out _, out _))
        {
            return (null, null, "ref:// é somente-leitura — edição negada.");
        }

        var full = WorkspaceFiles.ResolveInsideOrExternal(
            context.WorkspacePath, path, external, context.RunId, out var error);
        if (full is null)
        {
            return (null, null, error);
        }
        var rel = WorkspaceFiles.RelativeOf(context.WorkspacePath, full);
        if (SecretPathGuard.IsSecretPath(rel))
        {
            return (null, null, SecretPathGuard.BlockMessage(rel));
        }
        if (!File.Exists(full))
        {
            return (null, null, $"Arquivo '{path}' não existe — use file_write para criar.");
        }
        if (new FileInfo(full).Length > WorkspaceFiles.MaxFileBytes)
        {
            return (null, null,
                $"Arquivo '{path}' excede {WorkspaceFiles.MaxFileBytes / 1024}KB — edição hashline negada.");
        }
        if (WorkspaceFiles.LooksBinary(full))
        {
            return (null, null, $"Arquivo '{path}' parece binário — edição negada.");
        }

        return (full, rel, null);
    }

    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var path = ReadString(args, "path");
        var snapshot = ReadString(args, "snapshot");
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(snapshot)
            || !args.TryGetProperty("operations", out var opsElement)
            || opsElement.ValueKind is not JsonValueKind.Array)
        {
            return new BuiltinToolResult(
                "Parâmetros 'path', 'snapshot' e 'operations' são obrigatórios.");
        }

        var (full, rel, targetError) = ValidateTarget(path, context);
        if (targetError is not null)
        {
            return new BuiltinToolResult(targetError);
        }

        var oldText = await File.ReadAllTextAsync(full!, ct);
        var currentSnapshot = HashlineSnapshot.Compute(oldText);
        if (!HashlineSnapshot.Matches(snapshot, currentSnapshot))
        {
            return new BuiltinToolResult(
                $"snapshot_stale em '{rel}': esperado {snapshot}, atual {currentSnapshot}. "
                + "Releia com file_read hashline=true antes de editar.",
                new { error = "snapshot_stale", path = rel, expected = snapshot, current = currentSnapshot });
        }

        var (operations, parseError) = ParseOperations(opsElement);
        if (parseError is not null)
        {
            return new BuiltinToolResult(parseError);
        }

        var (newText, applyError) = ApplyOperations(oldText, operations!);
        if (applyError is not null)
        {
            return new BuiltinToolResult(applyError);
        }

        await File.WriteAllTextAsync(full!, newText!, ct);
        var newSnapshot = HashlineSnapshot.Compute(newText!);
        var diff = UnifiedDiff.Compute(rel!, oldText, newText!);
        var text = $"Arquivo '{rel}' editado (+{diff.Added}/-{diff.Removed} linhas); match_strategy=hashline.";
        if (diff.Text.Length > 0)
        {
            text += "\n" + FileWriteBuiltinTool.Truncate(diff.Text, 8192);
        }

        var formatWarning = formatHook is null ? null : await formatHook.RunForUserAsync(
            context.UserId, context.WorkspacePath, [rel!], ct, context.ChatId);
        if (formatWarning is not null)
        {
            text += $"\n[format] {formatWarning}";
        }

        (string Text, object Details)? lspFeedback = lsp is null ? null : await PostEditLspDiagnostics.CollectAsync(
            lsp, context.WorkspacePath, [full!], ct);
        if (!string.IsNullOrEmpty(lspFeedback?.Text))
        {
            text += "\n" + lspFeedback.Value.Text;
        }

        return new BuiltinToolResult(text, new
        {
            path = rel,
            snapshot,
            newSnapshot,
            operations = operations!.Count,
            added = diff.Added,
            removed = diff.Removed,
            match_strategy = "hashline",
            diff = FileWriteBuiltinTool.Truncate(diff.Text, 8192),
            formatWarning,
            lspDiagnostics = lspFeedback?.Details,
        });
    }

    /// <summary>
    /// Lê uma cadeia de caracteres da fonte atual.
    /// </summary>
    private static string? ReadString(JsonElement args, string name) =>
        args.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String
            ? value.GetString() : null;

    private sealed record Operation(
        string Op,
        int? Start,
        int? End,
        int? Before,
        int? After,
        string? Text,
        int Order);

    /// <summary>
    /// Analisa os dados de operations.
    /// </summary>
    private static (List<Operation>? Operations, string? Error) ParseOperations(JsonElement element)
    {
        if (element.GetArrayLength() == 0)
        {
            return (null, "'operations' vazio — informe ao menos uma operação.");
        }

        var operations = new List<Operation>();
        var order = 0;
        foreach (var item in element.EnumerateArray())
        {
            order++;
            if (item.ValueKind is not JsonValueKind.Object)
            {
                return (null, $"Operação {order}: objeto esperado.");
            }
            var op = ReadString(item, "op");
            int? start = ReadInt(item, "start");
            int? end = ReadInt(item, "end");
            int? before = ReadInt(item, "before");
            int? after = ReadInt(item, "after");
            var text = ReadString(item, "text");
            if (op is not (ReplaceOperation or InsertOperation or DeleteOperation or MoveOperation))
            {
                return (null, $"Operação {order}: op '{op}' inválida.");
            }
            if (before.HasValue && after.HasValue)
            {
                return (null, $"Operação {order}: use 'before' ou 'after', nunca os dois.");
            }
            var shapeError = ValidateOperationShape(op, start, end, before, after, text, order);
            if (shapeError is not null)
            {
                return (null, shapeError);
            }
            operations.Add(new Operation(op, start, end, before, after, text, order));
        }
        return (operations, null);
    }

    private static string? ValidateOperationShape(
        string op, int? start, int? end, int? before, int? after, string? text, int order)
    {
        var needsRange = op is ReplaceOperation or DeleteOperation or MoveOperation;
        if (needsRange && (!start.HasValue || !end.HasValue))
        {
            return $"Operação {order}: '{op}' exige start/end.";
        }
        if (!needsRange && (start.HasValue || end.HasValue))
        {
            return $"Operação {order}: '{op}' não aceita start/end.";
        }
        if (op is InsertOperation or MoveOperation && !before.HasValue && !after.HasValue)
        {
            return $"Operação {order}: '{op}' exige before ou after.";
        }
        if (op is ReplaceOperation or InsertOperation && text is null)
        {
            return $"Operação {order}: '{op}' exige text.";
        }
        return null;
    }

    /// <summary>
    /// Lê um valor inteiro da fonte atual.
    /// </summary>
    private static int? ReadInt(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.TryGetInt32(out var number)
            ? number : null;

    /// <summary>
    /// Aplica operations.
    /// </summary>
    private static (string? NewText, string? Error) ApplyOperations(
        string oldText, IReadOnlyList<Operation> operations)
    {
        var newline = HashlineSnapshot.NewlineOf(oldText);
        var trailingNewline = oldText.EndsWith('\n');
        var original = HashlineSnapshot.LogicalLines(oldText);
        if (original.Length == 0)
        {
            return (null, "hashline_edit não inicializa arquivo vazio — use file_write ou insert após criar conteúdo.");
        }

        var removed = new bool[original.Length + 1];
        var insertions = new Dictionary<int, List<(int Order, string[] Lines)>>();
        var ranges = new List<(int Start, int End, int Order)>();

        if (ClassifyOperations(operations, original.Length, insertions, ranges)
            is { } classifyError)
        {
            return (null, classifyError);
        }

        var rangeError = FindRangeConflict(ranges);
        if (rangeError is not null)
        {
            return (null, rangeError);
        }

        if (ApplyRangeOperations(operations, original, removed, insertions, ranges)
            is { } applyError)
        {
            return (null, applyError);
        }

        if (ValidateInsertionBoundaries(operations, original.Length, ranges)
            is { } boundaryError)
        {
            return (null, boundaryError);
        }

        var output = new List<string>(original.Length + operations.Count * 2);
        for (var boundary = 0; boundary <= original.Length; boundary++)
        {
            if (insertions.TryGetValue(boundary, out var blocks))
            {
                foreach (var block in blocks.OrderBy(b => b.Order))
                {
                    output.AddRange(block.Lines);
                }
            }
            if (boundary < original.Length && !removed[boundary + 1])
            {
                output.Add(original[boundary]);
            }
        }

        var joined = string.Join(newline, output);
        if (trailingNewline && output.Count > 0)
        {
            joined += newline;
        }
        return (joined, null);
    }

    /// <summary>Primeiro passe: classifica cada operação validada em
    /// inserção por boundary ou intervalo de mutação, acumulando para os
    /// passes seguintes. Devolve o erro da primeira operação inválida.
    /// </summary>
    private static string? ClassifyOperations(
        IReadOnlyList<Operation> operations, int lineCount,
        Dictionary<int, List<(int Order, string[] Lines)>> insertions,
        List<(int Start, int End, int Order)> ranges)
    {
        foreach (var op in operations)
        {
            switch (op.Op)
            {
                case InsertOperation:
                {
                    if (!TryBoundary(op, lineCount, out var boundary, out var error))
                    {
                        return error;
                    }
                    AddInsertion(insertions, boundary, op.Order, HashlineSnapshot.LogicalLines(op.Text!));
                    break;
                }
                case ReplaceOperation or DeleteOperation or MoveOperation:
                {
                    if (!ValidateRange(op, lineCount, out var error))
                    {
                        return error;
                    }
                    ranges.Add((op.Start!.Value, op.End!.Value, op.Order));
                    break;
                }
            }
        }
        return null;
    }

    /// <summary>Segundo passe: marca as linhas removidas de cada intervalo
    /// e aplica replace/move como inserções — move valida boundary fora de
    /// qualquer intervalo mutado. Devolve o erro da primeira violação.
    /// </summary>
    private static string? ApplyRangeOperations(
        IReadOnlyList<Operation> operations, string[] original, bool[] removed,
        Dictionary<int, List<(int Order, string[] Lines)>> insertions,
        List<(int Start, int End, int Order)> ranges)
    {
        foreach (var op in operations)
        {
            if (op.Op is not (ReplaceOperation or DeleteOperation or MoveOperation))
            {
                continue;
            }
            var start = op.Start!.Value;
            var end = op.End!.Value;
            for (var line = start; line <= end; line++)
            {
                removed[line] = true;
            }

            if (op.Op == ReplaceOperation)
            {
                AddInsertion(insertions, start - 1, op.Order,
                    HashlineSnapshot.LogicalLines(op.Text!));
                continue;
            }

            if (op.Op == MoveOperation)
            {
                if (!TryBoundary(op, original.Length, out var boundary, out var error))
                {
                    return error;
                }
                if (BoundaryInsideAnyRange(boundary, ranges))
                {
                    return $"Operação {op.Order}: destino do move dentro de intervalo mutado";
                }
                var block = original[(start - 1)..end];
                AddInsertion(insertions, boundary, op.Order, block);
            }
        }
        return null;
    }

    /// <summary>Terceiro passe: insert não pode mirar boundary dentro de
    /// intervalo mutado (move já foi validado no segundo passe). Devolve o
    /// erro da primeira violação.</summary>
    private static string? ValidateInsertionBoundaries(
        IReadOnlyList<Operation> operations, int lineCount,
        List<(int Start, int End, int Order)> ranges)
    {
        foreach (var op in operations.Where(o => o.Op is InsertOperation or MoveOperation))
        {
            if (!TryBoundary(op, lineCount, out var boundary, out _))
            {
                continue;
            }
            if (op.Op == InsertOperation && BoundaryInsideAnyRange(boundary, ranges))
            {
                return $"Operação {op.Order}: destino do insert dentro de intervalo mutado";
            }
        }
        return null;
    }

    /// <summary>
    /// Valida intervalo.
    /// </summary>
    private static string? FindRangeConflict(
        IReadOnlyList<(int Start, int End, int Order)> ranges)
    {
        foreach (var range in ranges)
        {
            if (range.Start > range.End)
            {
                return $"Operação {range.Order}: start deve ser <= end.";
            }
            if (ranges.Any(other => other.Order != range.Order
                && range.Start <= other.End && other.Start <= range.End))
            {
                return $"Operação {range.Order}: intervalo {range.Start}-{range.End} sobrepõe outra operação.";
            }
        }
        return null;
    }

    private static bool ValidateRange(Operation op, int lineCount, out string? error)
    {
        error = null;
        var start = op.Start!.Value;
        var end = op.End!.Value;
        if (start < 1 || end < 1 || start > lineCount || end > lineCount)
        {
            error = $"Operação {op.Order}: intervalo {start}-{end} fora do arquivo ({lineCount} linhas).";
            return false;
        }
        return true;
    }

    /// <summary>
    /// Tenta executar boundary e indica se a operação foi bem-sucedida.
    /// </summary>
    private static bool TryBoundary(
        Operation op, int lineCount, out int boundary, out string? error)
    {
        error = null;
        var line = op.Before ?? op.After ?? -1;
        if (line < 1 || line > lineCount)
        {
            boundary = -1;
            error = $"Operação {op.Order}: âncora {line} fora do arquivo ({lineCount} linhas).";
            return false;
        }
        boundary = op.Before.HasValue ? line - 1 : line;
        return true;
    }

    /// <summary>
    /// Verifica a condição associada a boundary inside algum item intervalo.
    /// </summary>
    private static bool BoundaryInsideAnyRange(
        int boundary, IReadOnlyList<(int Start, int End, int Order)> ranges) =>
        ranges.Any(r => boundary > r.Start - 1 && boundary < r.End);

    /// <summary>
    /// Adiciona insertion.
    /// </summary>
    private static void AddInsertion(
        Dictionary<int, List<(int Order, string[] Lines)>> insertions,
        int boundary, int order, string[] lines)
    {
        if (!insertions.TryGetValue(boundary, out var blocks))
        {
            blocks = [];
            insertions[boundary] = blocks;
        }
        blocks.Add((order, lines));
    }
}
