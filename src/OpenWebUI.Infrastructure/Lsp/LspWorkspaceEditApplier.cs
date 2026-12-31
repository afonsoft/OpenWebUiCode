using System.Text.Json;
using OpenWebUI.Infrastructure.ChatTools;

namespace OpenWebUI.Infrastructure.Lsp;

/// <summary>Falha de validação/aplicação de um WorkspaceEdit LSP.</summary>
public sealed class LspWorkspaceEditException(string message)
    : InvalidOperationException(message);

/// <summary>Rename/move físico aplicado na mesma transação do WorkspaceEdit.</summary>
public sealed record LspFileRenameOperation(string OldPath, string NewPath);

/// <summary>Resultado materializado de um WorkspaceEdit.</summary>
public sealed record LspWorkspaceEditResult(
    IReadOnlyList<string> Files,
    int EditCount,
    IReadOnlyList<string> Operations);

/// <summary>
/// Aplica WorkspaceEdits LSP com validação completa antes da primeira escrita:
/// todos os URIs precisam ficar no workspace, ranges são validados contra o
/// conteúdo virtual final e o resultado é materializado só depois do preflight.
/// Falha durante a escrita restaura os backups originais (rollback best-effort).
/// </summary>
internal static class LspWorkspaceEditApplier
{
    private const string RenameKind = "rename";

    private sealed record TextEditOp(int StartLine, int StartCol, int EndLine, int EndCol, string NewText);
    private sealed record DocumentEdit(string Path, IReadOnlyList<TextEditOp> Edits);
    private sealed record ResourceEdit(string Kind, string Path, string? NewPath,
        bool Overwrite, bool IgnoreIfExists, bool IgnoreIfNotExists);
    private sealed record Operation(DocumentEdit? Document, ResourceEdit? Resource, string Description);

    /// <summary>Valida renames trailing: ambos os lados precisam ficar dentro
    /// do workspace e fora de paths secretos; os paths válidos entram na
    /// lista de estado virtual.</summary>
    private static void ValidateTrailingRenames(
        string root, IReadOnlyList<LspFileRenameOperation> trailingRenames,
        List<string> paths)
    {
        foreach (var rename in trailingRenames)
        {
            var oldPath = Path.GetFullPath(rename.OldPath);
            var newPath = Path.GetFullPath(rename.NewPath);
            if (!CommandRiskClassifier.PathInside(root, oldPath)
                || !CommandRiskClassifier.PathInside(root, newPath))
            {
                throw new LspWorkspaceEditException(
                    "Rename de arquivo aponta para fora do workspace.");
            }
            var oldRelative = Path.GetRelativePath(root, oldPath);
            var newRelative = Path.GetRelativePath(root, newPath);
            if (SecretPathGuard.IsSecretPath(oldRelative) || SecretPathGuard.IsSecretPath(newRelative))
            {
                throw new LspWorkspaceEditException(
                    SecretPathGuard.BlockMessage(SecretPathGuard.IsSecretPath(oldRelative) ? oldRelative : newRelative));
            }
            paths.Add(oldPath);
            paths.Add(newPath);
        }
    }

    /// <summary>Valida e aplica <paramref name="workspaceEdit"/> dentro de <paramref name="workdir"/>.</summary>
    public static async Task<LspWorkspaceEditResult> ApplyAsync(
        string workdir, JsonElement workspaceEdit, CancellationToken ct,
        IReadOnlyList<LspFileRenameOperation>? trailingRenames = null)
    {
        var root = Path.GetFullPath(workdir);
        var operations = workspaceEdit.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
            ? []
            : Parse(workspaceEdit, root);
        if (operations.Count == 0 && trailingRenames is not { Count: > 0 })
        {
            return new LspWorkspaceEditResult([], 0, []);
        }

        List<string> paths = [];
        foreach (var operation in operations)
        {
            if (operation.Document is not null)
            {
                paths.Add(operation.Document.Path);
                continue;
            }
            paths.Add(operation.Resource!.Path);
            if (operation.Resource.NewPath is not null)
            {
                paths.Add(operation.Resource.NewPath);
            }
        }
        if (trailingRenames is not null)
        {
            ValidateTrailingRenames(root, trailingRenames, paths);
        }
        paths = paths.Distinct(StringComparer.Ordinal).ToList();
        var state = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            state[path] = await ReadVirtualAsync(path, ct);
        }
        var initial = new Dictionary<string, string?>(state, StringComparer.Ordinal);
        var editCount = ApplyOperationsToVirtualState(
            state, operations, trailingRenames, root, ct);

        var changed = paths
            .Where(path => !string.Equals(initial[path], state[path], StringComparison.Ordinal)
                || (initial[path] is null) != (state[path] is null))
            .ToList();
        if (changed.Count == 0)
        {
            return new LspWorkspaceEditResult([], editCount,
                operations.Select(o => o.Description).ToList());
        }

        await MaterializeChangesAsync(changed, state, root, ct);

        return new LspWorkspaceEditResult(
            changed.Select(path => Relative(root, path)).OrderBy(p => p, StringComparer.Ordinal).ToList(),
            editCount,
            operations.Select(o => o.Description).ToList());
    }

    /// <summary>Aplica as operações no estado virtual em memória: documentos
    /// exigem arquivo existente e acumulam o count de edits; resources e
    /// trailing renames aplicam via ApplyResource.</summary>
    private static int ApplyOperationsToVirtualState(
        Dictionary<string, string?> state, List<Operation> operations,
        IReadOnlyList<LspFileRenameOperation>? trailingRenames, string root,
        CancellationToken ct)
    {
        var editCount = 0;
        foreach (var operation in operations)
        {
            ct.ThrowIfCancellationRequested();
            if (operation.Document is not null)
            {
                var doc = operation.Document;
                if (!state.TryGetValue(doc.Path, out var text) || text is null)
                {
                    throw new LspWorkspaceEditException(
                        $"WorkspaceEdit edita arquivo inexistente '{Relative(root, doc.Path)}'.");
                }
                state[doc.Path] = ApplyTextEdits(text, doc.Edits, doc.Path, root);
                editCount += doc.Edits.Count;
                continue;
            }

            ApplyResource(state, operation.Resource!, root);
            editCount++;
        }

        if (trailingRenames is not null)
        {
            foreach (var rename in trailingRenames)
            {
                ApplyResource(state, new ResourceEdit(
                    RenameKind, Path.GetFullPath(rename.OldPath), Path.GetFullPath(rename.NewPath),
                    Overwrite: false, IgnoreIfExists: false, IgnoreIfNotExists: false), root);
                editCount++;
            }
        }
        return editCount;
    }

    /// <summary>Materializa os paths alterados em disco com backup prévio:
    /// falha de IO/cancelamento dispara rollback dos arquivos tocados e
    /// reempacota o erro com o resultado do rollback (parcial ou concluído).</summary>
    private static async Task MaterializeChangesAsync(
        List<string> changed, Dictionary<string, string?> state, string root,
        CancellationToken ct)
    {
        var backups = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        foreach (var path in changed)
        {
            backups[path] = File.Exists(path) ? await File.ReadAllBytesAsync(path, ct) : null;
        }

        HashSet<string> touched = [];
        try
        {
            foreach (var path in changed)
            {
                touched.Add(path);
                if (state[path] is null)
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, state[path]!, ct);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            List<string> rollbackErrors = [];
            foreach (var (path, bytes) in backups.Where(kv => touched.Contains(kv.Key)))
            {
                try
                {
                    if (bytes is null)
                    {
                        if (File.Exists(path))
                        {
                            File.Delete(path);
                        }
                    }
                    else
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        await File.WriteAllBytesAsync(path, bytes, CancellationToken.None);
                    }
                }
                catch (Exception rollbackEx) when (rollbackEx is IOException or UnauthorizedAccessException)
                {
                    rollbackErrors.Add(Relative(root, path) + ": " + rollbackEx.Message);
                }
            }

            var suffix = rollbackErrors.Count == 0
                ? "rollback concluído."
                : "rollback parcial: " + string.Join("; ", rollbackErrors);
            if (ex is OperationCanceledException)
            {
                throw;
            }
            throw new LspWorkspaceEditException(
                $"Falha ao materializar WorkspaceEdit ({ex.Message}); {suffix}");
        }
    }

    /// <summary>
    /// Analisa os dados de entrada.
    /// </summary>
    private static List<Operation> Parse(JsonElement edit, string root)
    {
        if (edit.ValueKind != JsonValueKind.Object)
        {
            throw new LspWorkspaceEditException("WorkspaceEdit inválido: esperado objeto.");
        }

        List<Operation> operations = [];
        if (edit.TryGetProperty("documentChanges", out var documentChanges)
            && documentChanges.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in documentChanges.EnumerateArray())
            {
                operations.Add(ParseDocumentChange(item, root));
            }
        }

        if (edit.TryGetProperty("changes", out var changes)
            && changes.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in changes.EnumerateObject())
            {
                var path = PathForWorkspaceUri(property.Name, root);
                operations.Add(new Operation(
                    new DocumentEdit(path, ParseTextEdits(property.Value, path, root)), null,
                    "edit:" + Relative(root, path)));
            }
        }

        return operations;
    }

    /// <summary>
    /// Analisa os dados de documento change.
    /// </summary>
    private static Operation ParseDocumentChange(JsonElement item, string root)
    {
        if (item.ValueKind == JsonValueKind.Object
            && item.TryGetProperty("textDocument", out var textDocument)
            && item.TryGetProperty("edits", out var edits))
        {
            var documentUri = textDocument.TryGetProperty("uri", out var u) ? u.GetString() : null;
            var documentPath = PathForWorkspaceUri(documentUri, root);
            return new Operation(new DocumentEdit(documentPath, ParseTextEdits(edits, documentPath, root)), null,
                "edit:" + Relative(root, documentPath));
        }

        return ParseResourceChange(item, root);
    }

    /// <summary>Faz parse de um documentChange de recurso (create/rename/delete)
    /// com as options booleanas e a descrição auditável.</summary>
    private static Operation ParseResourceChange(JsonElement item, string root)
    {
        var kind = item.TryGetProperty("kind", out var k) ? k.GetString() : null;
        if (kind is not ("create" or RenameKind or "delete"))
        {
            throw new LspWorkspaceEditException(
                "WorkspaceEdit contém documentChanges em formato não suportado.");
        }

        var pathUri = kind == RenameKind
            ? item.TryGetProperty("oldUri", out var oldUri) ? oldUri.GetString() : null
            : item.TryGetProperty("uri", out var uri) ? uri.GetString() : null;
        var path = PathForWorkspaceUri(pathUri, root);
        string? newPath = null;
        if (kind == RenameKind)
        {
            var newUri = item.TryGetProperty("newUri", out var n) ? n.GetString() : null;
            newPath = PathForWorkspaceUri(newUri, root);
        }

        var options = item.TryGetProperty("options", out var o) && o.ValueKind == JsonValueKind.Object
            ? o
            : default;
        bool Bool(string name) => options.ValueKind == JsonValueKind.Object
            && options.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.True;
        var resource = new ResourceEdit(kind, path, newPath,
            Bool("overwrite"), Bool("ignoreIfExists"), Bool("ignoreIfNotExists"));
        var description = kind == RenameKind
            ? $"rename:{Relative(root, path)}→{Relative(root, newPath!)}"
            : kind + ":" + Relative(root, path);
        return new Operation(null, resource, description);
    }

    /// <summary>
    /// Analisa os dados de texto edits.
    /// </summary>
    private static IReadOnlyList<TextEditOp> ParseTextEdits(JsonElement edits, string path, string root)
    {
        if (edits.ValueKind != JsonValueKind.Array)
        {
            throw new LspWorkspaceEditException(
                $"WorkspaceEdit de '{Relative(root, path)}' tem edits inválidos.");
        }

        List<TextEditOp> list = [];
        foreach (var edit in edits.EnumerateArray())
        {
            if (!edit.TryGetProperty("range", out var range)
                || !edit.TryGetProperty("newText", out var newText))
            {
                throw new LspWorkspaceEditException(
                    $"WorkspaceEdit de '{Relative(root, path)}' contém TextEdit incompleto.");
            }
            list.Add(new TextEditOp(
                Pos(range, "start", "line"), Pos(range, "start", "character"),
                Pos(range, "end", "line"), Pos(range, "end", "character"),
                newText.GetString() ?? string.Empty));
        }
        return list;
    }

    /// <summary>
    /// Retorna posição de o item.
    /// </summary>
    private static int Pos(JsonElement range, string side, string name)
    {
        if (!range.TryGetProperty(side, out var position)
            || !position.TryGetProperty(name, out var value)
            || !value.TryGetInt32(out var number)
            || number < 0)
        {
            throw new LspWorkspaceEditException("WorkspaceEdit contém Position inválida.");
        }
        return number;
    }

    /// <summary>
    /// Converte uma URI de workspace do LSP em caminho de arquivo.
    /// </summary>
    private static string PathForWorkspaceUri(string? uri, string root)
    {
        var path = LspClient.PathForUri(uri);
        if (path is null)
        {
            throw new LspWorkspaceEditException($"WorkspaceEdit URI inválida: '{uri}'.");
        }

        var full = Path.GetFullPath(path);
        if (!CommandRiskClassifier.PathInside(root, full))
        {
            throw new LspWorkspaceEditException(
                $"WorkspaceEdit aponta para fora do workspace: '{path}'.");
        }

        var relative = Path.GetRelativePath(root, full);
        if (SecretPathGuard.IsSecretPath(relative))
        {
            throw new LspWorkspaceEditException(SecretPathGuard.BlockMessage(relative));
        }
        var resolved = WorkspaceFiles.ResolveInsideFinal(root, relative, out var error)
            ?? throw new LspWorkspaceEditException(error);
        var resolvedRelative = Path.GetRelativePath(root, resolved);
        if (SecretPathGuard.IsSecretPath(resolvedRelative))
        {
            throw new LspWorkspaceEditException(SecretPathGuard.BlockMessage(resolvedRelative));
        }
        return resolved;
    }

    /// <summary>
    /// Lê os dados de virtual de forma assíncrona.
    /// </summary>
    private static async Task<string?> ReadVirtualAsync(string path, CancellationToken ct)
    {
        if (Directory.Exists(path))
        {
            throw new LspWorkspaceEditException($"WorkspaceEdit aponta para diretório '{path}'.");
        }
        return File.Exists(path) ? await File.ReadAllTextAsync(path, ct) : null;
    }

    /// <summary>
    /// Aplica resource.
    /// </summary>
    private static void ApplyResource(
        Dictionary<string, string?> state, ResourceEdit resource, string root)
    {
        static bool Exists(Dictionary<string, string?> state, string path) =>
            state.TryGetValue(path, out var text) && text is not null;

        var label = Relative(root, resource.Path);
        switch (resource.Kind)
        {
            case "create":
                if (Exists(state, resource.Path))
                {
                    if (resource.IgnoreIfExists)
                    {
                        return;
                    }
                    if (!resource.Overwrite)
                    {
                        throw new LspWorkspaceEditException($"CreateFile sobrescreveria '{label}'.");
                    }
                }
                state[resource.Path] = string.Empty;
                return;
            case "delete":
                if (!Exists(state, resource.Path))
                {
                    if (resource.IgnoreIfNotExists)
                    {
                        return;
                    }
                    throw new LspWorkspaceEditException($"DeleteFile aponta para arquivo inexistente '{label}'.");
                }
                state[resource.Path] = null;
                return;
            case RenameKind:
                var newLabel = Relative(root, resource.NewPath!);
                if (!Exists(state, resource.Path))
                {
                    if (resource.IgnoreIfNotExists)
                    {
                        return;
                    }
                    throw new LspWorkspaceEditException($"RenameFile aponta para origem inexistente '{label}'.");
                }
                if (Exists(state, resource.NewPath!) && !resource.Overwrite)
                {
                    throw new LspWorkspaceEditException($"RenameFile sobrescreveria '{newLabel}'.");
                }
                state[resource.NewPath!] = state[resource.Path];
                state[resource.Path] = null;
                return;
        }
    }

    /// <summary>
    /// Aplica texto edits.
    /// </summary>
    private static string ApplyTextEdits(
        string text, IReadOnlyList<TextEditOp> edits, string path, string root)
    {
        var resolved = edits.Select(edit =>
            {
                var start = Offset(text, edit.StartLine, edit.StartCol, path, root);
                var end = Offset(text, edit.EndLine, edit.EndCol, path, root);
                if (end < start)
                {
                    throw new LspWorkspaceEditException(
                        $"Range invertido em WorkspaceEdit de '{Relative(root, path)}'.");
                }
                return (start, end, edit.NewText);
            })
            .OrderBy(x => x.start)
            .ThenBy(x => x.end)
            .ToList();
        for (var i = 1; i < resolved.Count; i++)
        {
            if (resolved[i].start < resolved[i - 1].end)
            {
                throw new LspWorkspaceEditException(
                    $"WorkspaceEdit de '{Relative(root, path)}' contém ranges sobrepostos.");
            }
        }

        foreach (var edit in resolved.OrderByDescending(x => x.start).ThenByDescending(x => x.end))
        {
            text = string.Concat(text.AsSpan(0, edit.start), edit.NewText, text.AsSpan(edit.end));
        }
        return text;
    }

    /// <summary>
    /// Retorna deslocamento de o item.
    /// </summary>
    private static int Offset(string text, int line, int character, string path, string root)
    {
        var start = 0;
        for (var current = 0; current < line; current++)
        {
            var newline = text.IndexOf('\n', start);
            if (newline < 0)
            {
                throw new LspWorkspaceEditException(
                    $"Linha {line + 1} fora do arquivo '{Relative(root, path)}'.");
            }
            start = newline + 1;
        }

        var end = text.IndexOf('\n', start);
        if (end < 0)
        {
            end = text.Length;
        }
        var contentEnd = end > start && text[end - 1] == '\r' ? end - 1 : end;
        if (start + character > contentEnd)
        {
            throw new LspWorkspaceEditException(
                $"Coluna {character + 1} fora da linha {line + 1} em '{Relative(root, path)}'.");
        }
        return start + character;
    }

    /// <summary>
    /// Retorna os dados de relative.
    /// </summary>
    private static string Relative(string root, string path) =>
        WorkspaceFiles.RelativeOf(root, path);
}
