using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>Resultado detalhado de uma execução de tool.</summary>
/// <param name="Text">Texto retornado ao modelo (já truncado/higienizado).</param>
/// <param name="Result">Payload estruturado opcional para renderização no cliente.</param>
/// <param name="OutputTruncated">Truncamento comprovado do output; null quando o transporte ainda não informa.</param>
/// <param name="OriginalOutputChars">Tamanho original em chars quando um corte conhecido foi aplicado.</param>
/// <param name="CancellationRequested">A execução terminou porque o token da run foi cancelado.</param>
public sealed record ToolExecutionOutcome(
    string Text,
    JsonElement? Result = null,
    bool? OutputTruncated = null,
    int? OriginalOutputChars = null,
    bool CancellationRequested = false);

/// <summary>
/// Executa tools registradas via HTTP POST server-side (URL nunca exposta
/// ao cliente), em subprocess Python quando a tool tem
/// <see cref="Tool.Code"/> (convenção class Tools do upstream), em MCP
/// (URL virtual <c>mcp://</c>) ou in-process quando a URL é
/// <c>builtin://</c> (<see cref="BuiltinToolRegistry"/>,
/// SPEC-20261007-chat-agent-tools). Timeout de 30s nas HTTP; erro vira
/// resultado de erro para o modelo.
/// </summary>
public class ToolExecutor(
    AppDbContext db,
    IHttpClientFactory httpClientFactory,
    PythonToolExecutor pythonExecutor,
    McpClientService mcp,
    BuiltinToolRegistry builtins,
    ConfigService config,
    ToolOutputService? toolOutputs = null,
    HierarchicalContextService? hierarchicalContext = null)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private const int MaxOutputChars = 4000;

    /// <summary>
    /// Carrega tools habilitadas do usuário pelos ids selecionados — ids
    /// <c>builtin:*</c> resolvem no <see cref="BuiltinToolRegistry"/> sem
    /// tocar o banco.
    /// </summary>
    /// <param name="userId">Dono das tools.</param>
    /// <param name="toolIds">Ids selecionados no chat.</param>
    /// <param name="ct">Cancelamento.</param>
    public async Task<List<Tool>> LoadEnabledAsync(
        string userId, IReadOnlyList<string> toolIds, CancellationToken ct = default)
    {
        if (toolIds.Count == 0)
        {
            return [];
        }

        // Gate admin das tools de contexto (SPEC-20261013-agent-context-
        // management RF-005): com contexttools.enabled=false os ids nem
        // chegam ao anúncio — o modelo nunca vê checkpoint/rewind & cia.
        if (await config.GetAsync<bool?>("contexttools.enabled", null, ct) == false)
        {
            toolIds = toolIds
                .Where(id => !id.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase)
                    || !ContextBoundaryService.IsContextTool(id["builtin:".Length..]))
                .ToList();
            if (toolIds.Count == 0)
            {
                return [];
            }
        }

        var dbIds = new List<string>();
        var tools = builtins.ResolveIds(toolIds, dbIds);
        if (dbIds.Count > 0)
        {
            // Visibilidade MCP (SPEC-20261014-config-layers RF-002): tools
            // virtuais globais têm UserId null; as de usuário só para o
            // dono. Além disso o usuário pode ter desligado um servidor
            // global — HiddenMcpServerIds cobre disable + sombra por nome.
            var hidden = await new UserConfigOverlayService(db, config)
                .HiddenMcpServerIdsAsync(userId, ct);
            tools.AddRange(await db.Tools.AsNoTracking()
                .Where(t => dbIds.Contains(t.Id) && t.Enabled
                    && (t.UserId == userId
                        || (t.UserId == null
                            && t.Url.StartsWith(McpClientService.VirtualUrlPrefix))))
                .ToListAsync(ct));
            if (hidden.Count > 0)
            {
                tools.RemoveAll(t =>
                    t.Url.StartsWith(McpClientService.VirtualUrlPrefix)
                    && hidden.Contains(McpServerId(t.Url)));
            }
        }

        return tools;
    }

    /// <summary>Extrai o id do servidor de <c>mcp://{serverId}/{tool}</c>.</summary>
    private static string McpServerId(string url) =>
        url[McpClientService.VirtualUrlPrefix.Length..]
            .Split('/', 2)[0];

    /// <summary>
    /// Localiza a tool pelo nome da função do spec. Além do match exato,
    /// built-ins (<c>builtin://{name}</c>) casam por qualquer forma do nome
    /// (<c>name</c>, <c>builtin:name</c>, <c>builtin_name</c>) — providers
    /// podem sanitizar/emitir o nome anunciado sem o prefixo.
    /// </summary>
    public static Tool? FindTool(IReadOnlyList<Tool> tools, string functionName)
    {
        var tool = tools.FirstOrDefault(t => FunctionName(t) == functionName);
        if (tool is not null)
        {
            return tool;
        }

        var bare = PermissionRuleset.BuiltinName(functionName);
        return tools.FirstOrDefault(t =>
            t.Url.StartsWith(BuiltinToolRegistry.UrlPrefix, StringComparison.OrdinalIgnoreCase)
            && string.Equals(t.Url[BuiltinToolRegistry.UrlPrefix.Length..], bare,
                StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Cap de concorrência de um batch de calls paralelizáveis
    /// (<c>BuiltinTools:MaxParallel</c>, default 4 — RF-006 do SPEC
    /// parallel-tool-calls).</summary>
    public int MaxParallel => builtins.MaxParallel;

    /// <summary>
    /// A call <paramref name="functionName"/> resolve para uma built-in
    /// marcada <see cref="IBuiltinChatTool.SafeInParallel"/> e habilitada no
    /// contexto? Tools de DB/HTTP/MCP/python e desconhecidas → false —
    /// sequenciais (classificação conservadora, RF-001/RF-003).
    /// </summary>
    public bool IsSafeInParallel(IReadOnlyList<Tool> tools, string functionName)
    {
        var tool = FindTool(tools, functionName);
        return tool is not null
            && tool.Url.StartsWith(
                BuiltinToolRegistry.UrlPrefix, StringComparison.OrdinalIgnoreCase)
            && builtins.IsSafeInParallel(
                tool.Url[BuiltinToolRegistry.UrlPrefix.Length..]);
    }

    /// <summary>Atalho sem contexto built-in (tools do banco/HTTP/MCP apenas).</summary>
    /// <param name="tools">Tools habilitadas no contexto.</param>
    /// <param name="functionName">Nome da função pedida.</param>
    /// <param name="argumentsJson">Argumentos em JSON.</param>
    /// <param name="ct">Cancelamento.</param>
    public Task<ToolExecutionOutcome> ExecuteAsync(
        IReadOnlyList<Tool> tools, string functionName, string argumentsJson,
        CancellationToken ct) =>
        ExecuteAsync(tools, functionName, argumentsJson, null, ct);

    /// <summary>
    /// Executa a tool pelo nome da função chamada e retorna o texto do
    /// resultado (truncado) ou mensagem de erro para o modelo, mais o
    /// payload estruturado quando a tool o produz (builtins).
    /// </summary>
    /// <param name="tools">Tools habilitadas no contexto.</param>
    /// <param name="functionName">Nome da função pedida.</param>
    /// <param name="argumentsJson">Argumentos em JSON.</param>
    /// <param name="builtinContext">Contexto das tools built-in (workspace/dono); null desabilita.</param>
    /// <param name="ct">Cancelamento.</param>
    public async Task<ToolExecutionOutcome> ExecuteAsync(
        IReadOnlyList<Tool> tools, string functionName, string argumentsJson,
        BuiltinToolContext? builtinContext = null,
        CancellationToken ct = default)
    {
        var tool = FindTool(tools, functionName);
        if (tool is null)
        {
            return new($"Erro: tool '{functionName}' não está habilitada neste chat.",
                Result: ErrorMetadata("tool_not_found", retryable: false),
                OutputTruncated: false);
        }

        var useCentralOutputPolicy = toolOutputs is not null && builtinContext is not null;
        if (!string.IsNullOrWhiteSpace(tool.Code))
        {
            var python = await pythonExecutor.ExecuteDetailedCoreAsync(
                tool, functionName, argumentsJson,
                applyLegacyOutputCap: !useCentralOutputPolicy, ct: ct);
            return await ApplyTransportOutputPolicyAsync(
                python.Text, OutcomeErrorMetadata(python), python.OutputTruncated,
                python.OriginalOutputChars, functionName, builtinContext, ct);
        }

        if (McpClientService.ParseVirtualUrl(tool.Url) is { } mcpTarget)
        {
            var server = await mcp.GetServerAsync(mcpTarget.ServerId, ct);
            if (server is null)
            {
                return new($"Erro: servidor MCP da tool '{functionName}' não existe mais.",
                    Result: ErrorMetadata("mcp_server_missing", retryable: false),
                    OutputTruncated: false);
            }
            var mcpOutcome = await mcp.CallToolDetailedCoreAsync(
                server, mcpTarget.ToolName, argumentsJson,
                applyLegacyOutputCap: !useCentralOutputPolicy, ct: ct,
                elicitationBridge: builtinContext?.ElicitationBridge);
            return await ApplyTransportOutputPolicyAsync(
                mcpOutcome.Text, OutcomeErrorMetadata(mcpOutcome), mcpOutcome.OutputTruncated,
                mcpOutcome.OriginalOutputChars, functionName, builtinContext, ct);
        }

        if (tool.Url.StartsWith(BuiltinToolRegistry.UrlPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return await ExecuteBuiltinAsync(
                tool, functionName, argumentsJson, builtinContext, ct);
        }

        var httpOutcome = await PostHttpAsync(
            tool, functionName, argumentsJson, ct,
            applyLegacyOutputCap: !useCentralOutputPolicy);
        return await ApplyTransportOutputPolicyAsync(
            httpOutcome.Text, httpOutcome.Result, httpOutcome.OutputTruncated is true,
            httpOutcome.OriginalOutputChars, functionName, builtinContext, ct,
            httpOutcome.CancellationRequested);
    }

    /// <summary>
    /// Aplica a política central de output aos transportes quando há dono de
    /// execução. Sem esse caminho, o texto já chegou com o fallback legado de
    /// 4000 chars aplicado pelo transporte.
    /// </summary>
    private async Task<ToolExecutionOutcome> ApplyTransportOutputPolicyAsync(
        string text, JsonElement? result, bool outputTruncated,
        int? originalOutputChars, string functionName,
        BuiltinToolContext? builtinContext, CancellationToken ct,
        bool cancellationRequested = false)
    {
        if (cancellationRequested || toolOutputs is null || builtinContext is null)
        {
            return new(text, result, outputTruncated,
                outputTruncated ? originalOutputChars : null,
                CancellationRequested: cancellationRequested);
        }

        var preBoundChars = text.Length;
        var bound = await toolOutputs.BoundAsync(
            text, functionName,
            new ToolOutputOwnerScope(
                builtinContext.UserId, builtinContext.ChatId, builtinContext.RunId),
            ct);
        if (!bound.Truncated)
        {
            return new(text, result, outputTruncated,
                outputTruncated ? originalOutputChars : null,
                CancellationRequested: cancellationRequested);
        }

        return new(
            bound.Text,
            WithBoundMetadata(result, bound),
            OutputTruncated: true,
            OriginalOutputChars: preBoundChars,
            CancellationRequested: cancellationRequested);
    }

    /// <summary>Caminho built-in: executa via
    /// <see cref="BuiltinToolRegistry"/>, aplica o bound genérico de
    /// output (SPEC-20261016-tool-output-bounding — tool que já devolveu
    /// <c>truncated:true</c> não é re-truncada) e serializa o Result.</summary>
    private async Task<ToolExecutionOutcome> ExecuteBuiltinAsync(
        Tool tool, string functionName, string argumentsJson,
        BuiltinToolContext? builtinContext, CancellationToken ct)
    {
        if (builtinContext is null)
        {
            return new($"Erro: tool '{functionName}' requer contexto de execução built-in.",
                Result: ErrorMetadata("missing_execution_context", retryable: false),
                OutputTruncated: false);
        }

        if (!builtins.IsRegistered(tool))
        {
            var name = tool.Url[BuiltinToolRegistry.UrlPrefix.Length..];
            return new($"Tool built-in '{name}' não existe ou está desabilitada.",
                Result: ErrorMetadata("unknown_builtin_tool", retryable: false),
                OutputTruncated: false);
        }

        var outcome = await builtins.ExecuteAsync(tool, argumentsJson, builtinContext, ct);
        if (outcome is null)
        {
            return new($"Erro: tool '{functionName}' não é built-in registrada.",
                Result: ErrorMetadata("unknown_builtin_tool", retryable: false),
                OutputTruncated: false);
        }

        var text = outcome.Refused
            ? $"Erro: {outcome.RefuseReason ?? outcome.Text}"
            : outcome.Text;
        JsonElement? result = outcome.Result is null
            ? null
            : JsonSerializer.SerializeToElement(outcome.Result);
        if (outcome.ErrorCode is not null)
        {
            result = WithErrorMetadata(result, outcome.ErrorCode, outcome.ErrorRetryable);
        }

        var truncation = await ResolveBuiltinTruncationAsync(
            text, result, outcome.Refused, functionName, builtinContext, ct);
        var outputTruncated = truncation.OutputTruncated;
        var originalOutputChars = truncation.OriginalOutputChars;
        result = truncation.Result;
        text = truncation.Text;

        if (!outcome.Refused && hierarchicalContext is not null)
        {
            var lazyContext = await LazyContextFor(
                argumentsJson, builtinContext, hierarchicalContext, ct);
            if (!string.IsNullOrWhiteSpace(lazyContext))
            {
                text = lazyContext + "\n\n" + text;
            }
        }

        return new(text, result, outputTruncated,
            outputTruncated is true ? originalOutputChars : null);
    }

    /// <summary>Decide o truncamento do output built-in: self-bounded
    /// (truncated sem partialResult) respeita o cap da própria tool; com
    /// política central aplica o BoundAsync; declarado truncado propaga os
    /// chars originais dos metadados. Devolve texto/result possivelmente
    /// reescritos junto com as flags.</summary>
    private async Task<(bool? OutputTruncated, int? OriginalOutputChars,
            JsonElement? Result, string Text)> ResolveBuiltinTruncationAsync(
        string text, JsonElement? result, bool refused,
        string functionName, BuiltinToolContext builtinContext, CancellationToken ct)
    {
        var declaredTruncated = AlreadyTruncated(result);
        var selfBounded = declaredTruncated && !IsPartialResult(result);
        var metadataOriginalOutputChars = OriginalOutputChars(result);
        bool? outputTruncated = refused ? false : null;
        int? originalOutputChars = null;
        if (!refused && selfBounded)
        {
            outputTruncated = true;
            originalOutputChars = metadataOriginalOutputChars;
        }
        else if (!refused && toolOutputs is not null)
        {
            var preBoundChars = text.Length;
            var bound = await toolOutputs.BoundAsync(
                text, functionName,
                new ToolOutputOwnerScope(
                    builtinContext.UserId, builtinContext.ChatId, builtinContext.RunId),
                ct);
            outputTruncated = bound.Truncated || declaredTruncated;
            if (bound.Truncated)
            {
                originalOutputChars = preBoundChars;
                result = WithBoundMetadata(result, bound);
                text = bound.Text;
            }
        }
        else if (!refused && declaredTruncated)
        {
            outputTruncated = true;
            originalOutputChars = metadataOriginalOutputChars;
        }

        if (!refused
            && outputTruncated is true
            && originalOutputChars is null)
        {
            originalOutputChars = metadataOriginalOutputChars;
        }

        return (outputTruncated, originalOutputChars, result, text);
    }

    /// <summary>Extrai paths conhecidos dos argumentos e resolve instruções
    /// hierárquicas/path-scoped que ainda não foram injetadas neste executor.</summary>
    private static async Task<string?> LazyContextFor(
        string argumentsJson, BuiltinToolContext builtinContext,
        HierarchicalContextService hierarchicalContext, CancellationToken ct)
    {
        try
        {
            var args = BuiltinToolRegistry.NormalizeArgs(argumentsJson);
            var paths = HierarchicalContextService.ExtractCandidatePaths(args);
            return paths.Count == 0
                ? null
                : await hierarchicalContext.BuildInjectionAsync(
                    builtinContext.WorkspacePath, paths, ct);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Caminho HTTP: POST do argumentsJson na Url da tool com
    /// cap de saída — falhas de transporte viram texto de erro para o
    /// modelo, nunca exceção.</summary>
    private async Task<ToolExecutionOutcome> PostHttpAsync(
        Tool tool, string functionName, string argumentsJson,
        CancellationToken ct, bool applyLegacyOutputCap = true)
    {
        try
        {
            using var http = httpClientFactory.CreateClient();
            http.Timeout = Timeout;
            using var content = new StringContent(
                argumentsJson, System.Text.Encoding.UTF8, "application/json");
            using var response = await http.PostAsync(tool.Url, content, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                var retryable = statusCode == 429 || statusCode >= 500;
                return new($"Erro: tool '{functionName}' respondeu {statusCode}.",
                    Result: ErrorMetadata("tool_upstream_error", retryable),
                    OutputTruncated: false);
            }
            var truncated = applyLegacyOutputCap && body.Length > MaxOutputChars;
            return new(
                truncated ? body[..MaxOutputChars] : body,
                OutputTruncated: truncated,
                OriginalOutputChars: truncated ? body.Length : null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            string code;
            if (ex is not TaskCanceledException)
            {
                code = "tool_upstream_error";
            }
            else if (ct.IsCancellationRequested)
            {
                code = "tool_cancelled";
            }
            else
            {
                code = "tool_timeout";
            }
            var retryable = code is "tool_timeout" or "tool_upstream_error";
            var cancelled = code is "tool_cancelled";
            return new(
                cancelled
                    ? "Erro: execução cancelada."
                    : $"Erro ao executar tool '{functionName}': {ex.Message}",
                Result: ErrorMetadata(code, retryable),
                OutputTruncated: false,
                CancellationRequested: cancelled);
        }
    }

    private static JsonElement? OutcomeErrorMetadata(ToolTextOutcome outcome) =>
        outcome.ErrorCode is null
            ? outcome.Result
            : WithErrorMetadata(outcome.Result, outcome.ErrorCode, outcome.ErrorRetryable);

    private static JsonElement ErrorMetadata(string code, bool retryable) =>
        JsonSerializer.SerializeToElement(new
        {
            errorCode = code,
            errorRetryable = retryable,
        });

    private static JsonElement WithErrorMetadata(
        JsonElement? result, string code, bool retryable)
    {
        JsonObject node;
        if (result is { ValueKind: JsonValueKind.Object } objectResult)
        {
            node = JsonObject.Create(objectResult)!;
        }
        else
        {
            node = new JsonObject();
            if (result is { } legacy)
            {
                node["value"] = JsonNode.Parse(legacy.GetRawText());
            }
        }
        node["errorCode"] = code;
        node["errorRetryable"] = retryable;
        return JsonSerializer.SerializeToElement(node);
    }

    /// <summary>
    /// Se a tool é mutável para o gate de aprovação
    /// (SPEC-20261007-chat-tool-streaming RF-003): flag
    /// <see cref="Tool.RequiresApproval"/>, ou sempre — código Python e
    /// tools MCP são tratadas como mutáveis por poderem ter efeitos
    /// colaterais arbitrários. Tools HTTP POST seguem o flag (o dono
    /// decide se a URL escreve ou só lê).
    /// </summary>
    public static bool IsMutable(Tool tool) =>
        tool.RequiresApproval
        || !string.IsNullOrWhiteSpace(tool.Code)
        || McpClientService.ParseVirtualUrl(tool.Url) is not null;

    /// <summary>Result já marca <c>truncated:true</c> (a tool aplicou cap próprio).</summary>
    private static bool AlreadyTruncated(JsonElement? result)
    {
        if (result is not { } el || el.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        return el.TryGetProperty("truncated", out var t)
            && t.ValueKind == JsonValueKind.True;
    }

    /// <summary>Extrai o tamanho original estruturado somente quando inteiro não negativo.</summary>
    private static int? OriginalOutputChars(JsonElement? result)
    {
        if (result is not { } el || el.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return el.TryGetProperty("originalOutputChars", out var original)
            && original.ValueKind == JsonValueKind.Number
            && original.TryGetInt32(out var chars)
            && chars >= 0
                ? chars
                : null;
    }

    /// <summary>Result paginado/limitado semanticamente que ainda precisa do bound central de bytes/linhas.</summary>
    private static bool IsPartialResult(JsonElement? result)
    {
        if (result is not { } el || el.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        return el.TryGetProperty("partialResult", out var partial)
            && partial.ValueKind == JsonValueKind.True;
    }

    /// <summary>
    /// Mescla os metadados do bound (<c>truncated</c>, <c>outputHandle</c>,
    /// <c>totalLines</c>, <c>totalBytes</c>) no Result existente.
    /// </summary>
    private static JsonElement WithBoundMetadata(
        JsonElement? result, ToolOutputService.BoundResult bound)
    {
        var node = result is { } el && el.ValueKind == JsonValueKind.Object
            ? JsonObject.Create(el)
            : new JsonObject();
        node!["truncated"] = true;
        if (bound.OutputHandle is { } handle)
        {
            node["outputHandle"] = handle;
        }

        node["totalLines"] = bound.TotalLines;
        node["totalBytes"] = bound.TotalBytes;
        return JsonSerializer.SerializeToElement(node);
    }

    /// <summary>Extrai o nome da função do spec da tool.</summary>
    public static string? FunctionName(Tool tool)
    {
        try
        {
            using var doc = JsonDocument.Parse(tool.SpecJson);
            return doc.RootElement.TryGetProperty("function", out var fn) &&
                   fn.TryGetProperty("name", out var name)
                ? name.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
