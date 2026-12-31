using Microsoft.Extensions.Caching.Memory;
using System.Text;
using System.Text.Json;
using OpenWebUI.Infrastructure.Lsp;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// <c>builtin:lsp_implementation</c> — implementações de um símbolo.
/// </summary>
public sealed class LspImplementationBuiltinTool(LspService lsp, WorkspaceRepoService repos)
    : LspBuiltinToolBase(lsp, repos)
{
    /// <inheritdoc />
    public override string Name => "lsp_implementation";

    /// <inheritdoc />
    public override string Description =>
        "Go to implementation — call with path+line+col to find implementations.";

    /// <inheritdoc />
    public override string ParametersJson => PositionalSchema;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public override async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct) =>
        await PositionRequestAsync(context, args, "textDocument/implementation", ct);

    internal const string PositionalSchema = """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "File relative to the workspace." },
            "line": { "type": "integer", "description": "1-based line." },
            "col": { "type": "integer", "description": "1-based column." }
          },
          "required": ["path", "line", "col"]
        }
        """;
}

/// <summary>
/// <c>builtin:lsp_type_definition</c> — tipo da declaração de um símbolo.
/// </summary>
public sealed class LspTypeDefinitionBuiltinTool(LspService lsp, WorkspaceRepoService repos)
    : LspBuiltinToolBase(lsp, repos)
{
    /// <inheritdoc />
    public override string Name => "lsp_type_definition";

    /// <inheritdoc />
    public override string Description =>
        "Go to type definition — call with path+line+col to find the symbol's type.";

    /// <inheritdoc />
    public override string ParametersJson => LspImplementationBuiltinTool.PositionalSchema;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public override async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct) =>
        await PositionRequestAsync(context, args, "textDocument/typeDefinition", ct);
}

/// <summary>Utilidades compartilhadas das mutations LSP.</summary>
internal static class LspMutationTooling
{

    /// <summary>
    /// Resolve mutation caminho.
    /// </summary>
    internal static string? ResolveMutationPath(
        JsonElement args, BuiltinToolContext context, out string? error)
    {
        var path = args.TryGetProperty("path", out var p) ? p.GetString() : null;
        var full = WorkspaceFiles.ResolveInside(context.WorkspacePath, path, out error);
        var resolved = WorkspaceFiles.ResolveInsideFinal(context.WorkspacePath, path, out var resolveError);
        if (full is null || resolved is null)
        {
            error = full is null ? error : resolveError;
            return null;
        }
        var relative = WorkspaceFiles.RelativeOf(context.WorkspacePath, full);
        var resolvedRelative = WorkspaceFiles.RelativeOf(context.WorkspacePath, resolved);
        if (SecretPathGuard.IsSecretPath(relative) || SecretPathGuard.IsSecretPath(resolvedRelative))
        {
            error = SecretPathGuard.BlockMessage(
                SecretPathGuard.IsSecretPath(relative) ? relative : resolvedRelative);
            return null;
        }
        if (!string.Equals(full, resolved, StringComparison.Ordinal))
        {
            error = $"Arquivo '{path}' é um link simbólico — mutations LSP exigem o caminho real.";
            return null;
        }
        if (!File.Exists(full))
        {
            error = $"Arquivo '{path}' não existe.";
            return null;
        }
        return full;
    }
    /// <summary>
    /// Aplica and formatação de forma assíncrona.
    /// </summary>
    internal static async Task<BuiltinToolResult> ApplyAndFormatAsync(
        LspService lsp, BuiltinToolContext context, JsonElement edit, string action,
        CancellationToken ct, IReadOnlyList<LspFileRenameOperation>? trailingRenames = null)
    {
        LspWorkspaceEditResult applied;
        try
        {
            applied = await LspWorkspaceEditApplier.ApplyAsync(
                context.WorkspacePath, edit, ct, trailingRenames);
        }
        catch (LspWorkspaceEditException ex)
        {
            return new BuiltinToolResult($"{action} rejeitado: {ex.Message}", Refused: true, RefuseReason: ex.Message);
        }

        foreach (var relative in applied.Files)
        {
            var full = Path.GetFullPath(Path.Join(context.WorkspacePath, relative));
            context.EditWatcher?.MarkWrite(full);
            if (File.Exists(full))
            {
                await lsp.NotifyFileWrittenAsync(context.WorkspacePath, full, ct);
            }
        }

        if (applied.Files.Count == 0)
        {
            return new BuiltinToolResult($"{action} concluído sem alterações de arquivo.", new
            {
                files = Array.Empty<string>(),
                editCount = applied.EditCount,
            });
        }

        var text = new StringBuilder()
            .Append(action).AppendLine(" aplicado. Arquivos alterados:");
        foreach (var file in applied.Files)
        {
            text.Append("- ").AppendLine(file);
        }
        return new BuiltinToolResult(text.ToString().TrimEnd(), new
        {
            files = applied.Files,
            editCount = applied.EditCount,
            operations = applied.Operations,
        });
    }

}

/// <summary>
/// <c>builtin:lsp_rename</c> — rename semântico de símbolo via WorkspaceEdit.
/// </summary>
public sealed class LspRenameBuiltinTool(LspService lsp, WorkspaceRepoService repos)
    : LspBuiltinToolBase(lsp, repos)
{
    /// <inheritdoc />
    public override string Name => "lsp_rename";

    /// <inheritdoc />
    public override string Description =>
        "Rename a symbol semantically — call with path+line+col+new_name; edits are validated and atomic.";

    /// <inheritdoc />
    public override string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "File relative to the workspace." },
            "line": { "type": "integer", "description": "1-based line." },
            "col": { "type": "integer", "description": "1-based column." },
            "new_name": { "type": "string", "description": "Replacement symbol name." }
          },
          "required": ["path", "line", "col", "new_name"]
        }
        """;

    /// <inheritdoc />
    public override ApprovalTier Tier => ApprovalTier.Write;

    /// <inheritdoc />
    public override bool SafeInParallel => false;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public override async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        if (await GuardAsync(context, ct) is { } denied)
        {
            return new BuiltinToolResult(denied);
        }
        var newName = args.TryGetProperty("new_name", out var n) ? n.GetString() : null;
        if (string.IsNullOrWhiteSpace(newName))
        {
            return new BuiltinToolResult("Parâmetro 'new_name' é obrigatório.");
        }
        var full = LspMutationTooling.ResolveMutationPath(args, context, out var error);
        if (full is null)
        {
            return new BuiltinToolResult(error!);
        }
        var (client, clientErr) = await ClientForAsync(context, full, ct);
        if (client is null)
        {
            return new BuiltinToolResult(clientErr!);
        }

        try
        {
            await client.DidChangeAsync(full, await File.ReadAllTextAsync(full, ct), ct);
            var edit = await client.RequestAsync("textDocument/rename", new
            {
                textDocument = new { uri = LspClient.UriForPath(full) },
                position = new { line = Position(args, "line"), character = Position(args, "col") },
                newName,
            }, ct);
            if (edit.ValueKind == JsonValueKind.Null)
            {
                return new BuiltinToolResult("Servidor LSP não retornou WorkspaceEdit para o rename.");
            }
            return await LspMutationTooling.ApplyAndFormatAsync(
                Lsp, context, edit, $"Rename para '{newName}'", ct);
        }
        catch (LspRequestException ex)
        {
            return new BuiltinToolResult($"Rename LSP falhou: {ex.Message}");
        }
    }
}

/// <summary>
/// <c>builtin:lsp_rename_file</c> — move/renomeia arquivo usando
/// <c>workspace/willRenameFiles</c> na mesma transação de WorkspaceEdit.
/// </summary>
public sealed class LspRenameFileBuiltinTool(LspService lsp, WorkspaceRepoService repos)
    : LspBuiltinToolBase(lsp, repos)
{
    /// <inheritdoc />
    public override string Name => "lsp_rename_file";

    /// <inheritdoc />
    public override string Description =>
        "Rename/move a file semantically — uses LSP willRenameFiles and refuses unsupported servers.";

    /// <inheritdoc />
    public override string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "Current file relative to the workspace." },
            "new_path": { "type": "string", "description": "Destination file relative to the workspace." }
          },
          "required": ["path", "new_path"]
        }
        """;

    /// <inheritdoc />
    public override ApprovalTier Tier => ApprovalTier.Write;

    /// <inheritdoc />
    public override bool SafeInParallel => false;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public override async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        if (await GuardAsync(context, ct) is { } denied)
        {
            return new BuiltinToolResult(denied);
        }
        var full = LspMutationTooling.ResolveMutationPath(args, context, out var error);
        if (full is null)
        {
            return new BuiltinToolResult(error!);
        }
        var newPath = args.TryGetProperty("new_path", out var np) ? np.GetString() : null;
        var destination = WorkspaceFiles.ResolveInsideFinal(context.WorkspacePath, newPath, out error);
        if (destination is null)
        {
            return new BuiltinToolResult(error);
        }
        var destinationRelative = WorkspaceFiles.RelativeOf(context.WorkspacePath, destination);
        if (SecretPathGuard.IsSecretPath(destinationRelative))
        {
            return new BuiltinToolResult(SecretPathGuard.BlockMessage(destinationRelative));
        }
        if (string.Equals(full, destination, StringComparison.Ordinal))
        {
            return new BuiltinToolResult("'new_path' precisa ser diferente de 'path'.");
        }
        if (File.Exists(destination) || Directory.Exists(destination))
        {
            return new BuiltinToolResult($"Destino '{newPath}' já existe — rename negado.");
        }

        var (client, clientErr) = await ClientForAsync(context, full, ct);
        if (client is null)
        {
            return new BuiltinToolResult(clientErr!);
        }
        if (!client.SupportsWillRenameFiles)
        {
            return new BuiltinToolResult(
                $"Servidor LSP '{client.Language.ServerKey}' não suporta rename de arquivo (workspace/willRenameFiles).");
        }

        try
        {
            var oldUri = LspClient.UriForPath(full);
            var newUri = LspClient.UriForPath(destination);
            await client.DidChangeAsync(full, await File.ReadAllTextAsync(full, ct), ct);
            var edit = await client.RequestAsync("workspace/willRenameFiles", new
            {
                files = new[] { new { oldUri, newUri } },
            }, ct);
            var applied = await LspMutationTooling.ApplyAndFormatAsync(
                Lsp, context, edit, $"Rename de arquivo para '{WorkspaceFiles.RelativeOf(context.WorkspacePath, destination)}'",
                ct, [new LspFileRenameOperation(full, destination)]);
            if (applied.Refused)
            {
                return applied;
            }
            if (File.Exists(full) || !File.Exists(destination))
            {
                return new BuiltinToolResult("Rename de arquivo não foi materializado — nenhuma notificação enviada.");
            }
            await client.NotifyAsync("workspace/didRenameFiles", new
            {
                files = new[] { new { oldUri, newUri } },
            }, ct);
            return applied;
        }
        catch (LspRequestException ex)
        {
            return new BuiltinToolResult($"Rename de arquivo LSP falhou: {ex.Message}");
        }
    }
}

/// <summary>
/// <c>builtin:lsp_code_actions</c> — lista ou aplica code actions com
/// WorkspaceEdit próprio; actions command-only ficam fora da v1.
/// </summary>
public sealed class LspCodeActionsBuiltinTool(LspService lsp, WorkspaceRepoService repos)
    : LspBuiltinToolBase(lsp, repos)
{
    private const string EndLineArgument = "end_line";
    private const string EndColArgument = "end_col";

    private static readonly MemoryCache ListedActions = new(new MemoryCacheOptions { SizeLimit = 256 });
    /// <inheritdoc />
    public override string Name => "lsp_code_actions";

    /// <inheritdoc />
    public override string Description =>
        "List or apply LSP code actions — call once to list, then with apply=<number> to execute.";

    /// <inheritdoc />
    public override string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "File relative to the workspace." },
            "line": { "type": "integer", "description": "1-based start line." },
            "col": { "type": "integer", "description": "1-based start column." },
            "end_line": { "type": "integer", "description": "1-based end line (default line)." },
            "end_col": { "type": "integer", "description": "1-based end column (default col)." },
            "apply": { "type": "integer", "description": "1-based action number to apply; omit to list." }
          },
          "required": ["path", "line", "col"]
        }
        """;

    /// <inheritdoc />
    public override ApprovalTier Tier => ApprovalTier.Write;

    /// <inheritdoc />
    public override bool SafeInParallel => false;

    /// <summary>Posição final do range da code action: end_line/end_col
    /// explícitos quando informados, senão espelha line/col do ponto.</summary>
    private static (int EndLine, int EndCol) ResolveEndPosition(
        JsonElement args, int line, int col) =>
        (args.TryGetProperty(EndLineArgument, out _) ? Position(args, EndLineArgument) : line,
         args.TryGetProperty(EndColArgument, out _) ? Position(args, EndColArgument) : col);

    /// <summary>Lista numerada das actions executáveis com instrução de
    /// apply — o agente chama de novo com apply=N para executar.</summary>
    private static string RenderActionList(IReadOnlyList<JsonElement> actions)
    {
        var list = new StringBuilder("Code actions executáveis:");
        for (var i = 0; i < actions.Count; i++)
        {
            var actionTitle = actions[i].TryGetProperty("title", out var t) ? t.GetString() : "(sem título)";
            list.AppendLine().Append(i + 1).Append(". ").Append(actionTitle);
        }
        list.AppendLine().Append("Chame novamente com apply=<número> para aplicar.");
        return list.ToString();
    }

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public override async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        if (await GuardAsync(context, ct) is { } denied)
        {
            return new BuiltinToolResult(denied);
        }
        var full = LspMutationTooling.ResolveMutationPath(args, context, out var error);
        if (full is null)
        {
            return new BuiltinToolResult(error!);
        }
        var (client, clientErr) = await ClientForAsync(context, full, ct);
        if (client is null)
        {
            return new BuiltinToolResult(clientErr!);
        }

        try
        {
            await client.DidChangeAsync(full, await File.ReadAllTextAsync(full, ct), ct);
            await client.AwaitDiagnosticsAsync(full, TimeSpan.FromMilliseconds(500), ct);
            var line = Position(args, "line");
            var col = Position(args, "col");
            var uri = LspClient.UriForPath(full);
            var (endLine, endCol) = ResolveEndPosition(args, line, col);
            var diagnostics = client.DiagnosticsSnapshot().TryGetValue(uri, out var cached)
                ? cached.Select(d => new
                {
                    range = new
                    {
                        start = new { line = d.Line, character = d.Col },
                        end = new { line = d.EndLine, character = d.EndCol },
                    },
                    severity = d.Severity,
                    code = d.Code,
                    source = d.Source,
                    message = d.Message,
                }).ToArray()
                : [];
            var result = await client.RequestAsync("textDocument/codeAction", new
            {
                textDocument = new { uri },
                range = new
                {
                    start = new { line, character = col },
                    end = new
                    {
                        line = endLine,
                        character = endCol,
                    },
                },
                context = new { diagnostics },
            }, ct);
            if (result.ValueKind != JsonValueKind.Array)
            {
                return new BuiltinToolResult("Nenhuma code action disponível.");
            }

            var actions = result.EnumerateArray()
                .Where(a => a.ValueKind == JsonValueKind.Object
                    && a.TryGetProperty("edit", out var edit)
                    && edit.ValueKind == JsonValueKind.Object
                    && !a.TryGetProperty("command", out _))
                .ToList();
            if (actions.Count == 0)
            {
                return new BuiltinToolResult("Nenhuma code action com WorkspaceEdit executável.");
            }
            var cacheKey = string.Join('|', context.WorkspacePath, full, line, col,
                endLine, endCol);
            ListedActions.Set(cacheKey, actions.Select(a => a.Clone()).ToArray(), new MemoryCacheEntryOptions { Size = 1, SlidingExpiration = TimeSpan.FromMinutes(10) });
            if (!args.TryGetProperty("apply", out var applyEl))
            {
                return new BuiltinToolResult(
                    RenderActionList(actions), new { count = actions.Count });
            }

            var apply = applyEl.TryGetInt32(out var n) ? n : 0;
            if (apply < 1 || apply > actions.Count)
            {
                return new BuiltinToolResult(
                    $"'apply' precisa estar entre 1 e {actions.Count} para as actions listadas.");
            }
            var candidates = ListedActions.TryGetValue(cacheKey, out JsonElement[]? cachedActions) ? cachedActions! : actions.ToArray();
            var selected = candidates[apply - 1];
            ListedActions.Remove(cacheKey);
            var title = selected.TryGetProperty("title", out var titleEl)
                ? titleEl.GetString() ?? "code action" : "code action";
            return await LspMutationTooling.ApplyAndFormatAsync(
                Lsp, context, selected.GetProperty("edit"), $"Code action '{title}'", ct);
        }
        catch (LspRequestException ex)
        {
            return new BuiltinToolResult($"Code action LSP falhou: {ex.Message}");
        }
    }
}
