using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// <c>builtin:file_list</c> — lista entradas de um diretório do workspace
/// (SPEC-20261007-chat-agent-parity RF-011). Somente leitura.
/// </summary>
public sealed class FileListBuiltinTool(ExternalAccessRegistry? external = null)
    : IBuiltinChatTool
{
    /// <inheritdoc />
    public string Name => "file_list";

    /// <inheritdoc />
    public string Description =>
        "List a directory — call to see workspace files/sizes.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "Directory relative to the workspace (default '.').", "default": "." },
            "recursive": { "type": "boolean", "description": "true = descend into subdirectories (up to 500 entries).", "default": false }
          }
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Read;
    /// <inheritdoc />
    public bool SafeInParallel => true;


    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var path = args.TryGetProperty("path", out var p) ? p.GetString() : null;
        var full = WorkspaceFiles.ResolveInsideOrExternal(
            context.WorkspacePath, path, external, context.RunId, out var error);
        if (full is null)
        {
            return Task.FromResult(new BuiltinToolResult(error));
        }

        if (!Directory.Exists(full))
        {
            return Task.FromResult(new BuiltinToolResult(
                File.Exists(full)
                    ? $"'{path}' é um arquivo — use file_read."
                    : $"Diretório '{path ?? "."}' não existe."));
        }

        var recursive = args.TryGetProperty("recursive", out var r)
            && r.ValueKind is JsonValueKind.True;
        var (text, count, truncated) = CollectEntries(full, recursive);
        if (truncated)
        {
            text += $"\n[listagem truncada em {WorkspaceEntriesCap} entradas]";
        }

        return Task.FromResult(new BuiltinToolResult(text, new
        {
            path = WorkspaceFiles.RelativeOf(
                Path.GetFullPath(context.WorkspacePath), full),
            entries = count,
            truncated,
            partialResult = true,
        }));
    }

    /// <summary>Varredura BFS do diretório até o cap de entradas.</summary>
    private static (string Text, int Count, bool Truncated) CollectEntries(string full, bool recursive)
    {
        var sb = new StringBuilder();
        var count = 0;
        var truncated = false;
        var pending = new Queue<(string Dir, int Depth)>();
        pending.Enqueue((full, 0));
        while (pending.Count > 0 && count < WorkspaceFiles.MaxEntries)
        {
            var (dir, depth) = pending.Dequeue();
            List<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(dir)
                    .OrderByDescending(Directory.Exists)
                    .ThenBy(e => e, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            foreach (var entry in entries)
            {
                if (count >= WorkspaceFiles.MaxEntries)
                {
                    truncated = true;
                    break;
                }

                AppendEntry(sb, entry, depth, recursive, pending);
                count++;
            }
        }

        if (!truncated && recursive)
        {
            truncated = pending.Any(dir => HasAnyEntry(dir.Dir));
        }
        return (sb.Length == 0 ? "(diretório vazio)" : sb.ToString().TrimEnd(), count, truncated);
    }

    /// <summary>Detecta entradas adicionais sem materializar a listagem.</summary>
    private static bool HasAnyEntry(string dir)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(dir).Any();
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>Formata uma entrada (dir ou arquivo) e enfileira sub-dirs.</summary>
    private static void AppendEntry(
        StringBuilder sb, string entry, int depth, bool recursive,
        Queue<(string Dir, int Depth)> pending)
    {
        var indent = new string(' ', depth * 2);
        if (Directory.Exists(entry))
        {
            sb.Append(indent).Append(Path.GetFileName(entry)).Append('/').Append('\n');
            if (recursive
                && !Path.GetFileName(entry).Equals(".git", StringComparison.OrdinalIgnoreCase))
            {
                pending.Enqueue((entry, depth + 1));
            }
        }
        else
        {
            var size = new FileInfo(entry).Length;
            sb.Append(indent).Append(Path.GetFileName(entry))
                .Append("  (").Append(FormatSize(size)).Append(')').Append('\n');
        }
    }

    private const int WorkspaceEntriesCap = WorkspaceFiles.MaxEntries;

    /// <summary>
    /// Formata tamanho.
    /// </summary>
    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024):0.#} MB",
    };
}

/// <summary>
/// <c>builtin:file_read</c> — lê um arquivo do workspace com numeração de
/// linhas e paginação (<paramref>offset</paramref>/<paramref>limit</paramref>).
/// Somente leitura.
/// </summary>
public sealed class FileReadBuiltinTool(
    HistoryResourceService history, ToolOutputService toolOutputs,
    ReferenceService? refs = null, ExternalAccessRegistry? external = null)
    : IBuiltinChatTool
{
    /// <inheritdoc />
    public string Name => "file_read";

    /// <inheritdoc />
    public string Description =>
        "Read a file (numbered, paged) — call to inspect code/text. "
        + "Also accepts history://{chatId|current}[/tail:{n}|/msg:{id}|/call:{id}] "
        + "to read the persisted chat transcript (including messages compacted "
        + "out of the context window), or a scoped tool-output:// handle returned "
        + "when a large tool output is truncated.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "Path relative to the workspace, a history:// URI, or a scoped tool-output:// handle." },
            "paths": {
              "type": "array",
              "maxItems": 20,
              "items": {
                "type": "object",
                "properties": {
                  "path": { "type": "string" },
                  "offset": { "type": "integer", "default": 1 },
                  "limit": { "type": "integer", "default": 400 },
                  "hashline": { "type": "boolean", "default": false }
                },
                "required": ["path"]
              },
              "description": "Batch: read up to 20 files in one call (mutually exclusive with 'path')."
            },
            "offset": { "type": "integer", "description": "First line (1-based, default 1).", "default": 1 },
            "limit": { "type": "integer", "description": "Lines to read (default 400, max 2000).", "default": 400 },
            "hashline": { "type": "boolean", "description": "Include content snapshot hash for anchored hashline editing.", "default": false }
          }
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Read;
    /// <inheritdoc />
    public bool SafeInParallel => true;

    /// <summary>Máximo de itens por chamada batch (SPEC-20261103-batch-file-read RF-001).</summary>
    private const int MaxBatchItems = 20;

    /// <summary>Cap agregado de saída do batch (~4× uma leitura single típica
    /// de 2000 linhas) — itens excedentes viram <c>budget_exceeded</c>
    /// honesto em vez de truncamento silencioso (RF-003).</summary>
    private const int MaxBatchChars = 256 * 1024;


    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        // SPEC-20261103-batch-file-read: paths[] lê N arquivos numa chamada.
        if (args.TryGetProperty("paths", out var pathsElem))
        {
            return await ReadBatchAsync(pathsElem, args, context, ct);
        }

        var path = args.TryGetProperty("path", out var p) ? p.GetString() : null;
        var (single, _) = await ReadOneAsync(path, args, context, ct);
        return single;
    }

    /// <summary>Lê N itens com isolamento de erro por item e cap agregado.</summary>
    private async Task<BuiltinToolResult> ReadBatchAsync(
        JsonElement pathsElem, JsonElement args, BuiltinToolContext context,
        CancellationToken ct)
    {
        if (args.TryGetProperty("path", out _))
        {
            return new BuiltinToolResult(
                "Use 'path' (leitura única) OU 'paths' (lote) — nunca os dois.");
        }
        if (pathsElem.ValueKind is not JsonValueKind.Array)
        {
            return new BuiltinToolResult("'paths' deve ser um array de {path, offset?, limit?}.");
        }
        if (pathsElem.GetArrayLength() == 0)
        {
            return new BuiltinToolResult("'paths' vazio — informe ao menos 1 item.");
        }
        if (pathsElem.GetArrayLength() > MaxBatchItems)
        {
            return new BuiltinToolResult(
                $"'paths' aceita no máximo {MaxBatchItems} itens por chamada.");
        }

        var sb = new StringBuilder();
        var results = new List<object>();
        var usedChars = 0;
        var truncated = false;
        var inheritedHashline = args.TryGetProperty("hashline", out var ghl)
            && ghl.ValueKind is JsonValueKind.True;
        foreach (var item in pathsElem.EnumerateArray())
        {
            var itemPath = item.ValueKind is JsonValueKind.Object
                && item.TryGetProperty("path", out var ip)
                ? ip.GetString() : null;
            var display = string.IsNullOrEmpty(itemPath) ? "?" : itemPath;

            sb.AppendLine($"=== {display} ===");
            if (usedChars >= MaxBatchChars)
            {
                truncated = true;
                sb.AppendLine("ERRO: budget_exceeded — cap agregado do lote atingido; "
                    + "continue numa nova chamada.");
                results.Add(new { path = display, error = "budget_exceeded", truncated = true });
                continue;
            }

            var itemInheritsHashline = inheritedHashline
                && !(item.ValueKind is JsonValueKind.Object
                    && item.TryGetProperty("hashline", out _));
            var (one, ok) = await ReadOneAsync(itemPath, item, context, ct, itemInheritsHashline);
            sb.AppendLine(one.Text);
            sb.AppendLine();
            usedChars += one.Text.Length;
            var itemTruncated = MetadataTruncated(one.Result);
            truncated |= itemTruncated;
            results.Add(ok
                ? (object)new { path = display, truncated = itemTruncated }
                : new { path = display, error = "read_failed", truncated = itemTruncated });
        }
        return new BuiltinToolResult(sb.ToString().TrimEnd(), new
        {
            results,
            truncated,
            partialResult = true,
        });
    }

    /// <summary>Extrai o flag estrutural de truncamento do metadata de uma leitura.</summary>
    private static bool MetadataTruncated(object? result)
    {
        if (result is null)
        {
            return false;
        }

        var element = JsonSerializer.SerializeToElement(result);
        return element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty("truncated", out var truncated)
            && truncated.ValueKind == JsonValueKind.True;
    }

    /// <summary>Lê um path único (workspace/managed/ref/history) — o mesmo
    /// pipeline de resolução serve ao item de lote; <paramref name="ok"/>
    /// marca sucesso/erro para o índice do lote.</summary>
    private async Task<(BuiltinToolResult Result, bool Ok)> ReadOneAsync(
        string? path, JsonElement args, BuiltinToolContext context,
        CancellationToken ct, bool inheritedHashline = false)
    {
        if (HistoryResourceService.IsHistoryUri(path))
        {
            return await ReadHistoryAsync(path!, args, context, ct);
        }

        // Handles novos (SPEC-20261224-output-handle-ownership): resolvem
        // somente quando o sidecar de ownership confere com user/chat atuais;
        // o texto de erro não revela path, owner ou existência do artifact.
        if (ToolOutputService.IsHandleUri(path))
        {
            var scoped = await toolOutputs.TryResolveHandleAsync(
                path, new ToolOutputOwnerScope(
                    context.UserId, context.ChatId, context.RunId), ct);
            return scoped is null
                ? (new BuiltinToolResult(
                    "Handle de output inválido, expirado ou fora do escopo."), false)
                : await ReadFileAsync(scoped, path!, args, ct, inheritedHashline);
        }

        // Allowlist legacy (RF-005 SPEC-20261016-tool-output-bounding): path
        // absoluto antigo sob {data}/tool-output/tool_*.txt continua lido só
        // durante a retenção. Outputs novos não expõem mais esse path.
        if (Path.IsPathRooted(path) && toolOutputs.TryResolveManaged(path) is not null)
        {
            var scoped = await toolOutputs.TryResolveOwnedManagedAsync(
                path, new ToolOutputOwnerScope(
                    context.UserId, context.ChatId, context.RunId), ct);
            return scoped is null
                ? (new BuiltinToolResult(
                    "Handle de output inválido, expirado ou fora do escopo."), false)
                : await ReadFileAsync(scoped, scoped, args, ct, inheritedHashline);
        }

        // ref://alias/path — referência anexada (somente-leitura; RF-003).
        if (refs is not null
            && ReferenceService.TrySplitRef(path, out _, out _))
        {
            var (target, refError) = await refs.ResolveToolTargetAsync(
                context.UserId, path, context.AttachedRefs, ct);
            if (target is null)
            {
                return (new BuiltinToolResult(refError!), false);
            }
            return await ReadFileAsync(target.Full, target.Display, args, ct, inheritedHashline);
        }

        var full = WorkspaceFiles.ResolveInsideOrExternal(
            context.WorkspacePath, path, external, context.RunId, out var error);
        if (full is null)
        {
            return (new BuiltinToolResult(error), false);
        }

        var rel = WorkspaceFiles.RelativeOf(context.WorkspacePath, full);
        return await ReadFileAsync(full, rel, args, ct, inheritedHashline);
    }

    /// <summary>Ramo history:// — transcript paginado igual ao de arquivo.</summary>
    private async Task<(BuiltinToolResult Result, bool Ok)> ReadHistoryAsync(
        string path, JsonElement args, BuiltinToolContext context,
        CancellationToken ct)
    {
        var (transcript, histError) = await history.ResolveAsync(
            path, context.UserId, context.ChatId, ct);
        if (transcript is null)
        {
            return (new BuiltinToolResult(histError ?? "histórico vazio."), false);
        }

        var histLines = transcript.Split('\n');
        var hOffset = args.TryGetProperty("offset", out var ho)
            && ho.TryGetInt32(out var hoff)
            ? Math.Max(1, hoff) : 1;
        var hLimit = args.TryGetProperty("limit", out var hl)
            && hl.TryGetInt32(out var hlim)
            ? Math.Clamp(hlim, 1, 2000) : 400;
        var hsb = new StringBuilder($"{path} ({histLines.Length} linhas)\n");
        for (var i = hOffset - 1; i < histLines.Length && i < hOffset - 1 + hLimit; i++)
        {
            hsb.Append($"{i + 1,6}: {histLines[i]}\n");
        }
        var historyTruncated = hOffset - 1 + hLimit < histLines.Length;
        if (historyTruncated)
        {
            hsb.Append($"[truncado — restam {histLines.Length - (hOffset - 1 + hLimit)} linhas; "
                + "use offset para continuar]");
        }
        return (new BuiltinToolResult(hsb.ToString().TrimEnd(), new
        {
            path,
            totalLines = histLines.Length,
            offset = hOffset,
            limit = hLimit,
            truncated = historyTruncated,
            partialResult = true,
        }), true);
    }

    private static string? CheckReadable(string full, string displayPath)
    {
        if (Directory.Exists(full))
        {
            return $"'{displayPath}' é um diretório — use file_list.";
        }

        if (!File.Exists(full))
        {
            return $"Arquivo '{displayPath}' não existe.";
        }

        if (new FileInfo(full).Length > WorkspaceFiles.MaxFileBytes)
        {
            return $"Arquivo '{displayPath}' excede {WorkspaceFiles.MaxFileBytes / 1024}KB — leia por partes "
                + "com offset/limit após um file_grep para achar a região.";
        }

        if (WorkspaceFiles.LooksBinary(full))
        {
            return $"Arquivo '{displayPath}' parece binário — leitura negada.";
        }

        return null;
    }

    /// <summary>Leitura paginada comum (workspace ou arquivo gerenciado allowlisted).</summary>
    private static async Task<(BuiltinToolResult Result, bool Ok)> ReadFileAsync(
        string full, string displayPath, JsonElement args, CancellationToken ct,
        bool inheritedHashline = false)
    {
        var readabilityError = CheckReadable(full, displayPath);
        if (readabilityError is not null)
        {
            return (new BuiltinToolResult(readabilityError), false);
        }

        var offset = args.TryGetProperty("offset", out var o) && o.TryGetInt32(out var off)
            ? Math.Max(1, off) : 1;
        var limit = args.TryGetProperty("limit", out var l) && l.TryGetInt32(out var lim)
            ? Math.Clamp(lim, 1, 2000) : 400;

        var content = await File.ReadAllTextAsync(full, ct);
        var lines = HashlineSnapshot.LogicalLines(content);
        var hashline = inheritedHashline
            || (args.TryGetProperty("hashline", out var hl)
                && hl.ValueKind is JsonValueKind.True);
        var snapshot = hashline ? HashlineSnapshot.Compute(content) : null;
        var sb = new StringBuilder();
        if (snapshot is not null)
        {
            sb.Append($"[{displayPath}#{snapshot}]\n");
        }
        sb.Append($"{displayPath} ({lines.Length} linhas)\n");
        for (var i = offset - 1; i < lines.Length && i < offset - 1 + limit; i++)
        {
            sb.Append($"{i + 1,6}: {lines[i]}\n");
        }

        var truncated = offset - 1 + limit < lines.Length;
        if (truncated)
        {
            sb.Append($"[truncado — restam {lines.Length - (offset - 1 + limit)} linhas; "
                + $"continue com offset={offset + limit}]");
        }

        return (new BuiltinToolResult(sb.ToString().TrimEnd(), new
        {
            path = displayPath,
            snapshot = hashline ? snapshot : null,
            totalLines = lines.Length,
            offset,
            limit,
            truncated,
            partialResult = true,
        }), true);
    }
}

/// <summary>
/// <c>builtin:file_grep</c> — busca regex no workspace retornando
/// <c>path:linha: conteúdo</c>. Somente leitura.
/// </summary>
public sealed class FileGrepBuiltinTool(
    HistoryResourceService history, ReferenceService? refs = null,
    ExternalAccessRegistry? external = null)
    : IBuiltinChatTool
{
    /// <inheritdoc />
    public string Name => "file_grep";

    /// <inheritdoc />
    public string Description =>
        "Regex-search file contents — call to find text/code. "
        + "path also accepts a history:// URI to grep the persisted chat transcript.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "pattern": { "type": "string", "description": "Regex to search for." },
            "path": { "type": "string", "description": "Relative directory/file (default '.').", "default": "." },
            "glob": { "type": "string", "description": "File filter (e.g. '*.cs', 'src/**')." },
            "ignore_case": { "type": "boolean", "default": true },
            "max_results": { "type": "integer", "description": "Match cap (default 100).", "default": 100 }
          },
          "required": ["pattern"]
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Read;
    /// <inheritdoc />
    public bool SafeInParallel => true;


    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var pattern = args.TryGetProperty("pattern", out var p) ? p.GetString() : null;
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return new BuiltinToolResult("Parâmetro 'pattern' é obrigatório.");
        }

        Regex regex;
        try
        {
            var ic = !args.TryGetProperty("ignore_case", out var icEl)
                || icEl.ValueKind is not JsonValueKind.False;
            regex = new Regex(pattern,
                RegexOptions.Compiled | (ic ? RegexOptions.IgnoreCase : RegexOptions.None),
                RegexDefaults.MatchTimeout);
        }
        catch (ArgumentException ex)
        {
            return new BuiltinToolResult($"Regex inválida: {ex.Message}");
        }

        var max = args.TryGetProperty("max_results", out var m) && m.TryGetInt32(out var mx)
            ? Math.Clamp(mx, 1, 500) : 100;

        var path = args.TryGetProperty("path", out var pEl) ? pEl.GetString() : null;
        if (HistoryResourceService.IsHistoryUri(path))
        {
            return await GrepHistoryAsync(path!, regex, max, context, ct);
        }
        var (root, full, targetError) = await ResolveGrepTargetAsync(path, context, ct);
        if (targetError is not null)
        {
            return targetError;
        }

        root = Path.GetFullPath(root);
        var files = EnumerateGrepFiles(root, full, args);
        var sb = new StringBuilder();
        var (matches, scanned, truncated) = await CollectMatchesAsync(
            files, regex, root, max, sb, ct);

        string text;
        if (matches == 0)
        {
            text = $"Nenhum match de '{pattern}' ({scanned} arquivos lidos).";
        }
        else
        {
            text = sb.ToString().TrimEnd();
            if (truncated)
            {
                text += $"\n[truncado em {max} matches]";
            }
        }
        return new BuiltinToolResult(text, new
        {
            pattern,
            matches,
            scanned,
            truncated,
            partialResult = true,
        });
    }

    /// <summary>Ramo history:// — casa a regex linha a linha no transcript.</summary>
    private async Task<BuiltinToolResult> GrepHistoryAsync(
        string path, Regex regex, int max, BuiltinToolContext context,
        CancellationToken ct)
    {
        var (transcript, histError) = await history.ResolveAsync(
            path, context.UserId, context.ChatId, ct);
        if (transcript is null)
        {
            return new BuiltinToolResult(histError ?? "histórico vazio.");
        }
        var hits = transcript.Split('\n')
            .Where(line => regex.IsMatch(line))
            .Take(max + 1)
            .ToList();
        var truncated = hits.Count > max;
        var shown = hits.Take(max).ToList();
        return new BuiltinToolResult(shown.Count == 0
            ? "Sem matches no histórico."
            : string.Join('\n', shown.Select(h => $"history: {h}")),
            new { matches = shown.Count, truncated, partialResult = true });
    }

    /// <summary>Resolve raiz+alvo do grep — ref:// usa a raiz da referência
    /// como jail; senão, o workspace.</summary>
    private async Task<(string Root, string Full, BuiltinToolResult? Error)>
        ResolveGrepTargetAsync(
            string? path, BuiltinToolContext context, CancellationToken ct)
    {
        if (refs is not null
            && ReferenceService.TrySplitRef(path, out _, out _))
        {
            // ref://alias/dir — raiz da referência vira o jail do grep (RF-003).
            var (target, refError) = await refs.ResolveToolTargetAsync(
                context.UserId, path, context.AttachedRefs, ct);
            if (target is null)
            {
                return (string.Empty, string.Empty, new BuiltinToolResult(refError!));
            }
            return (target.Root, target.Full, null);
        }
        var resolved = WorkspaceFiles.ResolveInsideOrExternal(
            context.WorkspacePath, path, external, context.RunId, out var error);
        return resolved is null
            ? (string.Empty, string.Empty, new BuiltinToolResult(error))
            : (context.WorkspacePath, resolved, null);
    }

    /// <summary>Enumera os arquivos do alvo aplicando o filtro de glob.</summary>
    private static IEnumerable<string> EnumerateGrepFiles(
        string root, string full, JsonElement args)
    {
        var globPattern = args.TryGetProperty("glob", out var g) ? g.GetString() : null;
        Regex? glob = !string.IsNullOrWhiteSpace(globPattern)
            ? WorkspaceFiles.GlobToRegex(globPattern)
            : null;
        // Sem '/' o glob casa o basename (convenção rg/gitignore); com '/', o relativo inteiro.
        var globOnBasename = globPattern?.Contains('/') == false;

        IEnumerable<string> files;
        if (File.Exists(full))
        {
            files = [full];
        }
        else if (Directory.Exists(full))
        {
            files = WorkspaceFiles.EnumerateFiles(full);
        }
        else
        {
            files = [];
        }
        return glob is null
            ? files
            : files.Where(f => glob.IsMatch(globOnBasename
                ? Path.GetFileName(f)
                : WorkspaceFiles.RelativeOf(root, f)));
    }

    /// <summary>Varre os arquivos acumulando matches até o cap.</summary>
    private static async Task<(int Matches, int Scanned, bool Truncated)> CollectMatchesAsync(
        IEnumerable<string> files, Regex regex, string root, int max,
        StringBuilder sb, CancellationToken ct)
    {
        var matches = 0;
        var scanned = 0;
        var truncated = false;
        foreach (var file in files)
        {
            if (truncated)
            {
                break;
            }

            if (new FileInfo(file).Length > WorkspaceFiles.MaxFileBytes
                || WorkspaceFiles.LooksBinary(file))
            {
                continue;
            }

            scanned++;
            var rel = WorkspaceFiles.RelativeOf(root, file);
            var lineNo = 0;
            await foreach (var line in ReadLinesAsync(file, ct))
            {
                lineNo++;
                if (!regex.IsMatch(line))
                {
                    continue;
                }

                if (matches >= max)
                {
                    truncated = true;
                    break;
                }
                sb.Append(rel).Append(':').Append(lineNo).Append(": ").Append(line).Append('\n');
                matches++;
            }
        }
        return (matches, scanned, truncated);
    }

    /// <summary>
    /// Lê os dados de linhas de forma assíncrona.
    /// </summary>
    private static async IAsyncEnumerable<string> ReadLinesAsync(
        string path, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(path);
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            yield return line;
        }
    }
}

/// <summary>
/// <c>builtin:file_glob</c> — casamento de arquivos por glob
/// (<c>**/*.cs</c>, <c>{a,b}</c>, <c>[abc]</c>) no workspace. Somente leitura.
/// </summary>
public sealed class FileGlobBuiltinTool(ReferenceService? refs = null,
    ExternalAccessRegistry? external = null)
    : IBuiltinChatTool
{
    /// <inheritdoc />
    public string Name => "file_glob";

    /// <inheritdoc />
    public string Description =>
        "Find files by glob — call to locate e.g. 'src/**/*.cs'.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "pattern": { "type": "string", "description": "Glob (supports **, *, ?, {}, [])." },
            "path": { "type": "string", "description": "Relative directory to search from (default '.').", "default": "." }
          },
          "required": ["pattern"]
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Read;
    /// <inheritdoc />
    public bool SafeInParallel => true;


    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var pattern = args.TryGetProperty("pattern", out var p) ? p.GetString() : null;
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return new BuiltinToolResult("Parâmetro 'pattern' é obrigatório.");
        }

        var path = args.TryGetProperty("path", out var pEl) ? pEl.GetString() : null;
        string root;
        string full;
        if (refs is not null
            && ReferenceService.TrySplitRef(path, out _, out _))
        {
            // ref://alias/dir — raiz da referência vira o jail do glob (RF-003).
            var (target, refError) = await refs.ResolveToolTargetAsync(
                context.UserId, path, context.AttachedRefs, ct);
            if (target is null)
            {
                return new BuiltinToolResult(refError!);
            }
            root = target.Root;
            full = target.Full;
        }
        else
        {
            root = context.WorkspacePath;
            var resolved = WorkspaceFiles.ResolveInsideOrExternal(
                root, path, external, context.RunId, out var error);
            if (resolved is null)
            {
                return new BuiltinToolResult(error);
            }
            full = resolved;
        }

        if (!Directory.Exists(full))
        {
            return new BuiltinToolResult($"Diretório '{path ?? "."}' não existe.");
        }

        var regex = WorkspaceFiles.GlobToRegex(pattern);
        var enumerated = WorkspaceFiles.EnumerateFiles(
            full, maxEntries: WorkspaceFiles.MaxEntries + 1).ToList();
        var truncated = enumerated.Count > WorkspaceFiles.MaxEntries;
        var matches = enumerated.Take(WorkspaceFiles.MaxEntries)
            .Select(f => WorkspaceFiles.RelativeOf(root, f))
            .Where(rel => regex.IsMatch(rel))
            .OrderBy(rel => rel, StringComparer.OrdinalIgnoreCase)
            .Take(WorkspaceFiles.MaxEntries)
            .ToList();

        var text = matches.Count == 0
            ? $"Nenhum arquivo casa '{pattern}'."
            : string.Join('\n', matches);
        return new BuiltinToolResult(text, new
        {
            pattern,
            matches = matches.Count,
            files = matches,
            truncated,
            partialResult = true,
        });
    }
}

/// <summary>
/// <c>builtin:file_write</c> — cria ou sobrescreve um arquivo do
/// workspace; retorna o diff unificado da mudança. Mutável → gate de
/// aprovação. Depois da escrita roda o format hook
/// (<see cref="FormatHookService"/>) — falha vira warning no result.
/// </summary>
/// <param name="lsp">Notificações didChange do servidor LSP (S8).</param>
/// <param name="formatHook">Format hook pós-escrita (RF-004).</param>
public sealed class FileWriteBuiltinTool(
    Lsp.LspService? lsp = null,
    FormatHookService? formatHook = null,
    ExternalAccessRegistry? external = null) : IBuiltinChatTool
{
    /// <inheritdoc />
    public string Name => "file_write";

    /// <inheritdoc />
    public string Description =>
        "Create/overwrite a file — call to write full content.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "Path relative to the workspace (dirs are created)." },
            "content": { "type": "string", "description": "Full file content." }
          },
          "required": ["path", "content"]
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Write;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var path = args.TryGetProperty("path", out var p) ? p.GetString() : null;
        var content = args.TryGetProperty("content", out var c) ? c.GetString() : null;
        if (string.IsNullOrWhiteSpace(path) || content is null)
        {
            return new BuiltinToolResult("Parâmetros 'path' e 'content' são obrigatórios.");
        }
        if (ReferenceService.TrySplitRef(path, out _, out _))
        {
            return new BuiltinToolResult("ref:// é somente-leitura — escrita negada.");
        }

        var full = WorkspaceFiles.ResolveInsideOrExternal(
            context.WorkspacePath, path, external, context.RunId, out var error);
        if (full is null)
        {
            return new BuiltinToolResult(error);
        }

        if (Directory.Exists(full))
        {
            return new BuiltinToolResult($"'{path}' é um diretório — escrita negada.");
        }

        if (Encoding.UTF8.GetByteCount(content) > WorkspaceFiles.MaxFileBytes)
        {
            return new BuiltinToolResult(
                $"Conteúdo excede {WorkspaceFiles.MaxFileBytes / 1024}KB — escrita negada.");
        }

        var existed = File.Exists(full);
        var oldText = existed ? await File.ReadAllTextAsync(full, ct) : null;
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.WriteAllTextAsync(full, content, ct);
        var rel = WorkspaceFiles.RelativeOf(context.WorkspacePath, full);
        var diff = UnifiedDiff.Compute(rel, oldText, content);
        var lines = content.Replace("\r\n", "\n").Split('\n').Length;
        var text = existed
            ? $"Arquivo '{rel}' atualizado (+{diff.Added}/-{diff.Removed} linhas)."
            : $"Arquivo '{rel}' criado ({lines} linhas).";
        if (diff.Text.Length > 0)
        {
            text += "\n" + Truncate(diff.Text, 8192);
        }

        // Format hook (RF-004): falha → warning, nunca erro da tool.
        var formatWarning = formatHook is null ? null : await formatHook.RunForUserAsync(
            context.UserId, context.WorkspacePath, [rel], ct, context.ChatId);
        if (formatWarning is not null)
        {
            text += $"\n[format] {formatWarning}";
        }

        (string Text, object Details)? lspFeedback = lsp is null ? null : await PostEditLspDiagnostics.CollectAsync(
            lsp, context.WorkspacePath, [full], ct);
        if (!string.IsNullOrEmpty(lspFeedback?.Text))
        {
            text += "\n" + lspFeedback.Value.Text;
        }

        return new BuiltinToolResult(text, new
        {
            path = rel,
            created = !existed,
            added = diff.Added,
            removed = diff.Removed,
            diff = Truncate(diff.Text, 8192),
            formatWarning,
            lspDiagnostics = lspFeedback?.Details,
        });
    }

    /// <summary>
    /// Reduz o conteúdo ao limite configurado, preservando o trecho mais relevante.
    /// </summary>
    internal static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "\n[diff truncado]";
}

/// <summary>
/// <c>builtin:file_edit</c> — substituição exata de texto num arquivo do
/// workspace (estilo opencode/Claude edit): <c>old_string</c> deve casar
/// exatamente uma vez (ou <c>replace_all</c>). Retorna o diff unificado.
/// Mutável → gate de aprovação. Depois da edição roda o format hook
/// (<see cref="FormatHookService"/>) — falha vira warning no result.
/// </summary>
/// <param name="lsp">Notificações didChange do servidor LSP (S8).</param>
/// <param name="formatHook">Format hook pós-escrita (RF-004).</param>
public sealed class FileEditBuiltinTool(
    Lsp.LspService? lsp = null,
    FormatHookService? formatHook = null,
    ExternalAccessRegistry? external = null) : IBuiltinChatTool
{
    /// <inheritdoc />
    public string Name => "file_edit";

    /// <inheritdoc />
    public string Description =>
        "Replace text in a file — exact-first with whitespace-tolerant fallback.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "Path relative to the workspace." },
            "old_string": { "type": "string", "description": "Snippet to replace; exact match wins, then deterministic whitespace fallbacks." },
            "new_string": { "type": "string", "description": "Replacement snippet." },
            "replace_all": { "type": "boolean", "description": "true = replace every occurrence.", "default": false },
            "expected_hash": { "type": "string", "description": "Optional file_read hashline snapshot; stale snapshots are rejected before editing." }
          },
          "required": ["path", "old_string", "new_string"]
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Write;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var path = args.TryGetProperty("path", out var p) ? p.GetString() : null;
        var oldString = args.TryGetProperty("old_string", out var o) ? o.GetString() : null;
        var newString = args.TryGetProperty("new_string", out var n) ? n.GetString() : null;
        if (string.IsNullOrEmpty(path) || oldString is null || newString is null)
        {
            return new BuiltinToolResult(
                "Parâmetros 'path', 'old_string' e 'new_string' são obrigatórios.");
        }
        if (ReferenceService.TrySplitRef(path, out _, out _))
        {
            return new BuiltinToolResult("ref:// é somente-leitura — edição negada.");
        }

        var full = WorkspaceFiles.ResolveInsideOrExternal(
            context.WorkspacePath, path, external, context.RunId, out var error);
        if (full is null)
        {
            return new BuiltinToolResult(error);
        }

        if (!File.Exists(full))
        {
            return new BuiltinToolResult($"Arquivo '{path}' não existe — use file_write para criar.");
        }

        var oldText = await File.ReadAllTextAsync(full, ct);
        if (args.TryGetProperty("expected_hash", out var eh)
            && eh.ValueKind is JsonValueKind.String
            && eh.GetString() is { Length: > 0 } expectedHash)
        {
            var currentHash = HashlineSnapshot.Compute(oldText);
            if (!HashlineSnapshot.Matches(expectedHash, currentHash))
            {
                var relPath = WorkspaceFiles.RelativeOf(context.WorkspacePath, full);
                return new BuiltinToolResult(
                    $"snapshot_stale em '{relPath}': esperado {expectedHash}, atual {currentHash}. "
                    + "Releia com file_read hashline=true antes de editar.",
                    new { error = "snapshot_stale", path = relPath, expected = expectedHash, current = currentHash });
            }
        }
        var occurrences = Occurrences(oldText, oldString);
        var replaceAll = args.TryGetProperty("replace_all", out var ra)
            && ra.ValueKind is JsonValueKind.True;
        var newText = string.Empty;
        var replaced = occurrences;
        var strategy = "exact";
        if (occurrences > 0)
        {
            var guard = CheckOccurrences(occurrences, replaceAll, path);
            if (guard is not null)
            {
                return guard;
            }

            newText = replaceAll
                ? oldText.Replace(oldString, newString, StringComparison.Ordinal)
                : ReplaceFirst(oldText, oldString, newString);
        }
        else
        {
            var fallback = ResilientEditMatcher.Find(oldText, oldString, path);
            if (fallback.Error is not null)
            {
                return new BuiltinToolResult(fallback.Error);
            }
            if (fallback.Match is null)
            {
                return new BuiltinToolResult(
                    $"'old_string' não encontrado em '{path}' — sem match exato nem fallback "
                    + "line_trimmed/block_anchor. Releia com file_read e ajuste o trecho "
                    + "(atenção a indentação, contexto e quebras de linha).");
            }

            strategy = fallback.Match.Strategy;
            replaced = 1;
            var replacement = ResilientEditMatcher.PreserveIndentation(
                oldText, oldString, newString, fallback.Match);
            newText = string.Concat(
                oldText.AsSpan(0, fallback.Match.Start),
                replacement,
                oldText.AsSpan(fallback.Match.End));
        }

        await File.WriteAllTextAsync(full, newText, ct);
        return await BuildResultAsync(context, full, oldText, newText, replaced, strategy, ct);
    }

    /// <summary>Guarda exact-first: &gt;1 ocorrência sem replace_all → erro de ambiguidade.</summary>
    private static BuiltinToolResult? CheckOccurrences(int occurrences, bool replaceAll, string path)
    {
        if (occurrences > 1 && !replaceAll)
        {
            return new BuiltinToolResult(
                $"'old_string' aparece {occurrences}× em '{path}' — inclua mais contexto "
                + "para um trecho único, ou replace_all=true para trocar todas.");
        }

        return null;
    }

    /// <summary>Diff + format hook + resultado estruturado da edição.</summary>
    private async Task<BuiltinToolResult> BuildResultAsync(
        BuiltinToolContext context, string full, string oldText, string newText,
        int occurrences, string matchStrategy, CancellationToken ct)
    {
        var rel = WorkspaceFiles.RelativeOf(context.WorkspacePath, full);
        var diff = UnifiedDiff.Compute(rel, oldText, newText);
        var text = $"Arquivo '{rel}' editado (+{diff.Added}/-{diff.Removed} linhas); match_strategy={matchStrategy}.";
        if (diff.Text.Length > 0)
        {
            text += "\n" + FileWriteBuiltinTool.Truncate(diff.Text, 8192);
        }

        // Format hook (RF-004): falha → warning, nunca erro da tool.
        var formatWarning = formatHook is null ? null : await formatHook.RunForUserAsync(
            context.UserId, context.WorkspacePath, [rel], ct, context.ChatId);
        if (formatWarning is not null)
        {
            text += $"\n[format] {formatWarning}";
        }

        (string Text, object Details)? lspFeedback = lsp is null ? null : await PostEditLspDiagnostics.CollectAsync(
            lsp, context.WorkspacePath, [full], ct);
        if (!string.IsNullOrEmpty(lspFeedback?.Text))
        {
            text += "\n" + lspFeedback.Value.Text;
        }

        return new BuiltinToolResult(text, new
        {
            path = rel,
            added = diff.Added,
            removed = diff.Removed,
            occurrences,
            match_strategy = matchStrategy,
            diff = FileWriteBuiltinTool.Truncate(diff.Text, 8192),
            formatWarning,
            lspDiagnostics = lspFeedback?.Details,
        });
    }

    /// <summary>
    /// Retorna os dados de ocorrências.
    /// </summary>
    private static int Occurrences(string haystack, string needle)
    {
        if (needle.Length == 0)
        {
            return 0;
        }

        var count = 0;
        var i = 0;
        while ((i = haystack.IndexOf(needle, i, StringComparison.Ordinal)) >= 0)
        {
            count++;
            i += needle.Length;
        }

        return count;
    }

    /// <summary>
    /// Substitui primeiro.
    /// </summary>
    private static string ReplaceFirst(string text, string oldValue, string newValue)
    {
        var i = text.IndexOf(oldValue, StringComparison.Ordinal);
        return i < 0 ? text : string.Concat(text.AsSpan(0, i), newValue, text.AsSpan(i + oldValue.Length));
    }
}
