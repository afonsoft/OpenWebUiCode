using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using OpenWebUI.Domain;
using OpenWebUI.Application.Contracts;
using McpNotificationMethods = ModelContextProtocol.Protocol.NotificationMethods;
using McpTool = ModelContextProtocol.Client.McpClientTool;
using TextContentBlock = ModelContextProtocol.Protocol.TextContentBlock;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Cliente MCP: conecta a servers registrados (stdio via subprocess ou
/// streamable HTTP), descobre tools via <c>tools/list</c> e executa
/// <c>tools/call</c>. Tools são materializadas como <see cref="Tool"/>
/// virtuais (<c>UserId = "mcp"</c>, <c>Url = "mcp://{serverId}/{tool}"</c>)
/// para fluir no pipeline de function calling existente.
/// Timeout de 30s por operação; falhas viram <see cref="McpServer.LastError"/>,
/// nunca exceção para o chamador de chat.
/// </summary>
public partial class McpClientService(
    AppDbContext db,
    HybridCache cache,
    PolicyService? policies = null,
    SkillDiscoveryService? skills = null,
    ILogger<McpClientService>? logger = null,
    McpOAuthService? oauth = null)
{

    /// <summary>Prefixo interno de URL das tools virtuais MCP.</summary>
    public const string VirtualUrlPrefix = "mcp://";

    /// <summary>Prefixo de id de servidor declarado em <c>.agents/mcp.json</c> (não cadastrado via UI).</summary>
    public const string EnvServerIdPrefix = "env:";

    private const string FunctionType = "function";

    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Teto estendido de chamadas com ponte de elicitation viva
    /// (SPEC-20261227 RF-005): cobre a janela limitada de interação do dono
    /// (mesmo teto das aprovações) mais margem de transporte. Só se aplica
    /// quando a ponte existe — chamadas comuns seguem nos 30s.
    /// </summary>
    private static readonly TimeSpan ElicitationCallTimeout = TimeSpan.FromMinutes(6);
    private readonly TimeSpan? _operationTimeout;

    private TimeSpan Timeout => _operationTimeout ?? DefaultTimeout;

    /// <summary>Construtor com timeout curto para testes internos do comportamento local.</summary>
    internal McpClientService(AppDbContext db, HybridCache cache, TimeSpan operationTimeout)
        : this(db, cache)
    {
        _operationTimeout = operationTimeout;
    }
    private static readonly TimeSpan ToolsCacheTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan EnvSyncTtl = TimeSpan.FromSeconds(120);

    // Valores literais de env dos servers env:* (resolvidos na sync; o DB
    // persiste só os NOMES em EnvJson — valores ficam em memória e são
    // repovoados a cada boot/sync, RF-006 global-agents-scope).
    private static readonly ConcurrentDictionary<string, Dictionary<string, string?>> EnvLiterals = new();
    private static readonly ConcurrentDictionary<string, DateTimeOffset> EnvSyncAt = new();

    private static readonly HybridCacheEntryOptions CacheOptions = new()
    {
        Expiration = ToolsCacheTtl,
        LocalCacheExpiration = ToolsCacheTtl,
    };
    private const int MaxOutputChars = 4000;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    /// <summary>Sonda resources/templates do server e materializa no cache —
    /// falhas de probe degradam para lista vazia sem derrubar o refresh.</summary>
    private async Task<(List<McpResourceDescriptor>? Resources, List<McpResourceTemplateDescriptor>? Templates)> ProbeResourcesAsync(
        McpClient client, McpServer server, CancellationToken ct)
    {
        List<McpResourceDescriptor>? resources = null;
        List<McpResourceTemplateDescriptor>? templates = null;
        try
        {
            var listed = await client.ListResourcesAsync(
                cancellationToken: ct);
            if (listed.Count > 0)
            {
                resources = listed
                    .Select(r => new McpResourceDescriptor(
                        r.Name, r.Uri, r.MimeType, r.Description))
                    .ToList();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (logger is not null)
            {
                LogResourceDiscoveryUnavailable(logger, ex, server.Name);
            }
        }

        try
        {
            var listedTemplates = await client.ListResourceTemplatesAsync(
                cancellationToken: ct);
            if (listedTemplates.Count > 0)
            {
                templates = listedTemplates
                    .Select(r => new McpResourceTemplateDescriptor(
                        r.Name, r.UriTemplate, r.MimeType, r.Description))
                    .ToList();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (logger is not null)
            {
                LogResourceTemplateDiscoveryUnavailable(logger, ex, server.Name);
            }
        }

        await cache.SetAsync(ResourcesCacheKey(server.Id),
            resources ?? [], CacheOptions,
            tags: ["mcp"], cancellationToken: ct);
        await cache.SetAsync(ResourceTemplatesCacheKey(server.Id),
            templates ?? [], CacheOptions,
            tags: ["mcp"], cancellationToken: ct);
        return (resources, templates);
    }

    /// <summary>Sonda os prompts do server e materializa no cache — falha de
    /// probe degrada para cache ausente sem derrubar o refresh.</summary>
    private async Task ProbePromptsAsync(
        McpClient client, McpServer server, CancellationToken ct)
    {
        try
        {
            var prompts = await client.ListPromptsAsync(
                cancellationToken: ct);
            await cache.SetAsync(PromptsCacheKey(server.Id),
                prompts.Select(p => new McpPromptDescriptor(
                    p.Name, p.Description,
                    p.ProtocolPrompt.Arguments?
                        .Select(a => a.Name ?? "").ToList() ?? []))
                    .ToList(),
                CacheOptions, tags: ["mcp"], cancellationToken: ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (logger is not null)
            {
                LogPromptDiscoveryUnavailable(logger, ex, server.Name);
            }
        }
    }



    /// <summary>
    /// Re-descobre as tools do server (<c>tools/list</c>) e materializa como
    /// Tools virtuais. Atualiza <see cref="McpServer.LastError"/>.
    /// </summary>
    /// <param name="server">Server registrado.</param>
    /// <param name="ct">Cancelamento.</param>
    /// <returns>Número de tools descobertas.</returns>
    /// <exception cref="InvalidOperationException">Server desabilitado ou inacessível.</exception>
    public async Task<int> RefreshToolsAsync(McpServer server, CancellationToken ct = default)
    {
        if (!server.Enabled)
        {
            throw new InvalidOperationException("Servidor MCP desabilitado.");
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);

            await using var client = await ConnectAsync(server, timeout.Token);
            var capabilities = CaptureCapabilities(client);
            var capabilitiesJson = JsonSerializer.Serialize(capabilities, JsonOptions);
            var tools = capabilities.Tools
                ? await client.ListToolsAsync(cancellationToken: timeout.Token)
                : [];

            // RF-003 (SPEC-20261018-agent-polish): servers com resources
            // ganham a tool virtual read-only `read_resource`
            // (mcp_{server}_read_resource) — o modelo lê qualquer URI do
            // resources/list sem tool específica por recurso. A matriz
            // negociada evita probe de uma capacidade não anunciada.
            List<McpResourceDescriptor>? resources = null;
            List<McpResourceTemplateDescriptor>? templates = null;
            if (capabilities.Resources)
            {
                (resources, templates) = await ProbeResourcesAsync(client, server, timeout.Token);
            }

            // Prompts expostos via slash `{server}:{prompt}` (RF-003) —
            // cache paralelo ao de tools; capacidade ausente → cache vazio
            // sem probe obrigatório.
            if (capabilities.Prompts)
            {
                await ProbePromptsAsync(client, server, timeout.Token);
            }
            else
            {
                await cache.SetAsync(PromptsCacheKey(server.Id),
                    new List<McpPromptDescriptor>(), CacheOptions,
                    tags: ["mcp"], cancellationToken: timeout.Token);
            }

            var (virtualTools, now) = await MaterializeVirtualToolsAsync(
                server, tools, resources, templates, capabilities, timeout.Token);

            server.CapabilitiesJson = capabilitiesJson;
            server.LastError = null;
            server.UpdatedAt = now;
            await db.SaveChangesAsync(timeout.Token);

            await cache.SetAsync(ToolsCacheKey(server.Id),
                virtualTools.Select(t => new McpToolDescriptor(t.Name, t.Description ?? "")).ToList(), CacheOptions,
                tags: ["mcp"], cancellationToken: timeout.Token);
            return virtualTools.Count;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            server.LastError = $"Timeout de {Timeout.TotalSeconds}s ao contactar o servidor MCP.";
            await db.SaveChangesAsync(CancellationToken.None);
            throw new InvalidOperationException(server.LastError);
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            server.LastError = ex.Message;
            await db.SaveChangesAsync(CancellationToken.None);
            throw new InvalidOperationException($"Falha ao contactar o servidor MCP: {ex.Message}");
        }
    }

    /// <summary>
    /// Executa <c>tools/call</c> no server e serializa o resultado
    /// (texto ou JSON dos content blocks) para o modelo.
    /// </summary>
    /// <param name="server">Server dono da tool.</param>
    /// <param name="toolName">Nome da tool no server.</param>
    /// <param name="argumentsJson">Argumentos JSON do function call.</param>
    /// <param name="ct">Cancelamento.</param>
    /// <returns>Texto do resultado ou mensagem de erro para o modelo.</returns>
    public async Task<string> CallToolAsync(
        McpServer server, string toolName, string argumentsJson, CancellationToken ct = default) =>
        (await CallToolDetailedAsync(server, toolName, argumentsJson, ct)).Text;

    /// <summary>
    /// Executa <c>tools/call</c> preservando a contabilidade do cap de output.
    /// Erros anteriores à execução são marcados como não truncados; somente o
    /// corte do texto final visível ao modelo gera <c>OutputTruncated=true</c>.
    /// </summary>
    /// <param name="server">Server dono da tool.</param>
    /// <param name="toolName">Nome da tool no server.</param>
    /// <param name="argumentsJson">Argumentos JSON do function call.</param>
    /// <param name="ct">Cancelamento.</param>
    /// <returns>Texto final e metadata de truncamento.</returns>
    public Task<ToolTextOutcome> CallToolDetailedAsync(
        McpServer server, string toolName, string argumentsJson, CancellationToken ct = default) =>
        CallToolDetailedCoreAsync(server, toolName, argumentsJson, true, ct);

    /// <summary>
    /// Executa <c>tools/call</c> permitindo que o executor central desligue o
    /// cap legado somente quando ele próprio aplicará o bound owner-scoped.
    /// </summary>
    internal async Task<ToolTextOutcome> CallToolDetailedCoreAsync(
        McpServer server, string toolName, string argumentsJson,
        bool applyLegacyOutputCap, CancellationToken ct,
        IMcpElicitationBridge? elicitationBridge = null)
    {
        if (!server.Enabled)
        {
            return ToolTextOutcome.Complete(
                $"Erro: servidor MCP '{server.Name}' está desabilitado.",
                "mcp_server_disabled");
        }

        // Policies admin (SPEC-20261018-policies-admin RF-004): hard-deny
        // de integração antes de conectar.
        if (policies is not null
            && await policies.DenyAsync(PolicyService.ActionIntegrationUse,
                new[] { $"mcp:{server.Id}", $"mcp:{server.Name}" }, server.UserId, ct) is { } denied)
        {
            return ToolTextOutcome.Complete(
                "Erro: " + PolicyService.DeniedMessage(denied, $"mcp:{server.Name}"));
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // RF-005: a interação do dono tem teto de minutos, então a
            // chamada com ponte viva usa timeout estendido limitado; sem
            // ponte o teto normal de operação segue valendo.
            timeout.CancelAfter(elicitationBridge is null ? Timeout : ElicitationCallTimeout);

            await using var client = await ConnectAsync(server, timeout.Token, elicitationBridge);
            var args = ParseArguments(argumentsJson);

            // Tool virtual read-only (RF-003): lê um resource do server.
            if (toolName.Equals(ReadResourceToolName, StringComparison.OrdinalIgnoreCase))
            {
                var uri = args.TryGetValue("uri", out var u) ? u?.ToString() : null;
                return string.IsNullOrWhiteSpace(uri)
                    ? ToolTextOutcome.Complete(
                        "Erro: argumento 'uri' é obrigatório.",
                        "tool_arguments_invalid", errorRetryable: true)
                    : await ReadResourceCoreAsync(
                        client, uri, timeout.Token, applyLegacyOutputCap);
            }

            if (toolName.Equals(ReadResourceTemplateToolName, StringComparison.OrdinalIgnoreCase))
            {
                return await ReadResourceTemplateCoreAsync(
                    server, client, args, timeout.Token, applyLegacyOutputCap);
            }

            return await ExecuteProtocolCallAsync(
                client, toolName, args, applyLegacyOutputCap, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ToolTextOutcome.Complete(
                $"Erro: timeout de {Timeout.TotalSeconds}s ao executar a tool no servidor MCP.",
                "tool_timeout", errorRetryable: true);
        }
        catch (HttpRequestException ex)
        {
            return ToolTextOutcome.Complete(
                $"Erro ao executar a tool MCP '{toolName}': {ex.Message}",
                "tool_upstream_error", errorRetryable: true);
        }
        catch (Exception ex) when (ex is JsonException
            or InvalidOperationException
            or McpException)
        {
            return ToolTextOutcome.Complete(
                $"Erro ao executar a tool MCP '{toolName}': {ex.Message}",
                "mcp_protocol_error");
        }
    }

    /// <summary>Executa o <c>tools/call</c> do protocolo e normaliza o
    /// resultado no outcome final. Lê o resultado como JSON leniente:
    /// blocos de versões futuras do protocolo não podem derrubar a
    /// desserialização da chamada inteira.</summary>
    private static async Task<ToolTextOutcome> ExecuteProtocolCallAsync(
        McpClient client, string toolName, IReadOnlyDictionary<string, object?> args,
        bool applyLegacyOutputCap, CancellationToken ct)
    {
        var raw = await client.SendRequestAsync<Dictionary<string, object?>, JsonElement>(
            ModelContextProtocol.Protocol.RequestMethods.ToolsCall,
            new Dictionary<string, object?>
            {
                ["name"] = toolName,
                ["arguments"] = args.ToDictionary(
                    pair => pair.Key,
                    pair => pair.Value is JsonElement json
                        ? json
                        : JsonSerializer.SerializeToElement(pair.Value, JsonOptions)),
            },
            serializerOptions: JsonOptions,
            cancellationToken: ct);
        var result = McpToolResultNormalizer.ParseResult(raw);

        var text = McpToolResultNormalizer.SerializeResult(result);
        var isError = result.IsError;
        var finalText = isError ? $"Erro: {text}" : text;
        var payload = McpToolResultNormalizer.StructuredPayload(result);
        return applyLegacyOutputCap
            ? ToolTextOutcome.Bounded(
                finalText, MaxOutputChars, isError ? "mcp_tool_error" : null,
                result: payload)
            : ToolTextOutcome.Complete(
                finalText, isError ? "mcp_tool_error" : null, result: payload);
    }

    /// <summary>Substitui as tools virtuais stale do server pelas recém
    /// descobertas, adicionando as tools read-only de resources/templates
    /// quando a capacidade foi anunciada e o probe materializou dados.
    /// Tools virtuais herdam o dono do server (SPEC-20261014-config-
    /// layers RF-002): globais ficam null (visíveis a todos); de
    /// usuário carregam o userId e só entram no catálogo dele.</summary>
    private async Task<(List<Tool> VirtualTools, long Now)> MaterializeVirtualToolsAsync(
        McpServer server, IList<McpClientTool> tools,
        List<McpResourceDescriptor>? resources,
        List<McpResourceTemplateDescriptor>? templates,
        McpServerCapabilitiesResponse capabilities, CancellationToken ct)
    {
        var stale = await db.Tools
            .Where(t => t.Url.StartsWith($"{VirtualUrlPrefix}{server.Id}/"))
            .ToListAsync(ct);
        db.Tools.RemoveRange(stale);

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var virtualTools = tools.Select(t => new Tool
        {
            UserId = server.UserId,
            Name = t.Name,
            Description = t.Description,
            SpecJson = BuildSpecJson(server, t),
            Url = $"{VirtualUrlPrefix}{server.Id}/{t.Name}",
            Enabled = true,
            CreatedAt = now,
            UpdatedAt = now,
        }).ToList();
        if (capabilities.Tools && resources is not null)
        {
            virtualTools.Add(BuildReadResourceTool(server, now));
        }
        if (capabilities.Tools && templates is not null)
        {
            virtualTools.Add(BuildReadResourceTemplateTool(server, now, templates));
        }
        db.Tools.AddRange(virtualTools);
        return (virtualTools, now);
    }

    /// <summary>Nome da tool virtual de leitura de resources (RF-003).</summary>
    public const string ReadResourceToolName = "read_resource";

    /// <summary>Nome da tool virtual de leitura controlada de resource templates.</summary>
    private const string ReadResourceTemplateToolName = "read_resource_template";

    /// <summary>
    /// Lista os resources do server (<c>resources/list</c>) — RF-003.
    /// Falha → lista vazia (resources não derrubam a run).
    /// </summary>
    public async Task<List<McpResourceDescriptor>> ListResourcesAsync(
        McpServer server, CancellationToken ct = default)
    {
        if (!server.Enabled)
        {
            return [];
        }
        if (ParseCapabilities(server.CapabilitiesJson)?.Resources == false)
        {
            return [];
        }
        var cached = await cache.GetOrCreateAsync(
            ResourcesCacheKey(server.Id),
            async cancel =>
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    timeout.CancelAfter(Timeout);
                    await using var client = await ConnectAsync(server, timeout.Token);
                    var resources = await client.ListResourcesAsync(
                        cancellationToken: timeout.Token);
                    return resources
                        .Select(r => new McpResourceDescriptor(
                            r.Name, r.Uri, r.MimeType, r.Description))
                        .ToList();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (logger is not null)
                    {
                        LogResourceListFailure(logger, ex, server.Name);
                    }
                    return new List<McpResourceDescriptor>();
                }
            },
            CacheOptions, tags: ["mcp"], cancellationToken: ct);
        return [.. cached];
    }

    /// <summary>
    /// Valida um template descoberto, expande as variáveis client-side dentro
    /// de limites estruturais e só então executa resources/read no server dono.
    /// </summary>
    private async Task<ToolTextOutcome> ReadResourceTemplateCoreAsync(
        McpServer server,
        McpClient client,
        IReadOnlyDictionary<string, object?> args,
        CancellationToken ct,
        bool applyLegacyOutputCap)
    {
        var templateKey = args.TryGetValue("template", out var templateValue)
            ? templateValue?.ToString()
            : null;
        if (string.IsNullOrWhiteSpace(templateKey) || templateKey.Length > 512)
        {
            return InvalidResourceTemplate("template_invalid");
        }

        var templates = await ResourceTemplatesForClientAsync(server, client, ct);
        var matches = templates.Where(t =>
                string.Equals(t.Name, templateKey, StringComparison.Ordinal)
                || string.Equals(t.UriTemplate, templateKey, StringComparison.Ordinal))
            .ToList();
        if (matches.Count != 1)
        {
            return InvalidResourceTemplate("template_unknown_or_ambiguous");
        }

        var selected = matches[0];
        if (!TryParseResourceTemplate(selected.UriTemplate, out var segments, out var required)
            || !TryReadTemplateVariables(args, required, out var values)
            || !TryExpandResourceTemplate(segments, values, out var expandedUri))
        {
            return InvalidResourceTemplate("template_or_variables_invalid");
        }

        return await ReadResourceCoreAsync(client, expandedUri, ct, applyLegacyOutputCap);
    }

    private static ToolTextOutcome InvalidResourceTemplate(string reason) =>
        ToolTextOutcome.Complete(
            "Erro: resource template inválido ou variáveis ausentes/fora dos limites; nenhuma leitura foi executada.",
            "mcp_resource_template_invalid",
            errorRetryable: true,
            result: JsonSerializer.SerializeToElement(new { reason }, JsonOptions));

    /// <summary>Carrega templates pelo cache separado; uma falha de discovery
    /// degrada para conjunto vazio e fecha a validação sem executar read.</summary>
    private async Task<List<McpResourceTemplateDescriptor>> ResourceTemplatesForClientAsync(
        McpServer server, McpClient client, CancellationToken ct)
    {
        try
        {
            var cached = await cache.GetOrCreateAsync(
                ResourceTemplatesCacheKey(server.Id),
                async cancel =>
                {
                    var listed = await client.ListResourceTemplatesAsync(
                        cancellationToken: cancel);
                    return listed
                        .Select(r => new McpResourceTemplateDescriptor(
                            r.Name, r.UriTemplate, r.MimeType, r.Description))
                        .ToList();
                },
                CacheOptions, tags: ["mcp"], cancellationToken: ct);
            return [.. cached];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (logger is not null)
            {
                LogResourceTemplateExecutionFailure(logger, ex, server.Name);
            }
            return [];
        }
    }

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Server {Server}: resources/list falhou — sem read_resource.")]
    private static partial void LogResourceDiscoveryUnavailable(
        ILogger logger, Exception exception, string server);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Server {Server}: prompts/list falhou — sem slash prompts.")]
    private static partial void LogPromptDiscoveryUnavailable(
        ILogger logger, Exception exception, string server);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Server {Server}: resources/list falhou.")]
    private static partial void LogResourceListFailure(
        ILogger logger, Exception exception, string server);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Server {Server}: prompts/list falhou.")]
    private static partial void LogPromptListFailure(
        ILogger logger, Exception exception, string server);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Server {Server}: prompts/get falhou.")]
    private static partial void LogPromptGetFailure(
        ILogger logger, Exception exception, string server);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Server {Server}: resources/templates/list falhou — sem read_resource_template.")]
    private static partial void LogResourceTemplateDiscoveryUnavailable(
        ILogger logger, Exception exception, string server);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Server {Server}: resources/templates/list falhou durante execução.")]
    private static partial void LogResourceTemplateExecutionFailure(
        ILogger logger, Exception exception, string server);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Server {Server}: resources/templates/list falhou.")]
    private static partial void LogResourceTemplateListFailure(
        ILogger logger, Exception exception, string server);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Invalidação best-effort do discovery MCP falhou para {ServerId}.")]
    private static partial void LogDiscoveryCacheInvalidationFailure(
        ILogger logger, Exception exception, string serverId);

    private sealed record TemplateSegment(
        string? Literal, char Operator, IReadOnlyList<string> Variables);

    /// <summary>Faz parse de um subconjunto conservador de RFC 6570. Operadores
    /// reservados para uso futuro, explode e prefix modifiers são rejeitados em
    /// vez de parcialmente expandidos.</summary>
    /// <summary>Consome uma expressão <c>{...}</c> a partir de
    /// <paramref name="open"/>: valida fechamento/conteúdo, registra o
    /// literal pendente, acumula as variáveis e devolve a posição do
    /// fechamento em <paramref name="close"/>.</summary>
    private static bool TryAppendTemplateExpression(
        string uriTemplate, int open, int literalStart,
        List<TemplateSegment> segments, HashSet<string> variables,
        out int close)
    {
        close = uriTemplate.IndexOf('}', open + 1);
        if (close < 0 || close == open + 1)
        {
            return false;
        }

        var expression = uriTemplate[(open + 1)..close];
        if (expression.Contains('{')
            || !TryParseTemplateExpression(expression, out var op, out var names))
        {
            return false;
        }

        if (open > literalStart)
        {
            segments.Add(new TemplateSegment(
                uriTemplate[literalStart..open], '\0', []));
        }
        foreach (var name in names)
        {
            variables.Add(name);
        }
        segments.Add(new TemplateSegment(null, op, names));
        return true;
    }

    private static bool TryParseResourceTemplate(
        string uriTemplate,
        out List<TemplateSegment> segments,
        out HashSet<string> variables)
    {
        segments = [];
        variables = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(uriTemplate)
            || uriTemplate.Length > 512
            || uriTemplate.Any(char.IsWhiteSpace)
            || uriTemplate.Any(char.IsControl))
        {
            return false;
        }

        var literalStart = 0;
        var index = 0;
        while (index < uriTemplate.Length)
        {
            var open = uriTemplate.IndexOf('{', index);
            var closeBeforeOpen = uriTemplate.IndexOf('}', index);
            if (closeBeforeOpen >= 0 && (open < 0 || closeBeforeOpen < open))
            {
                return false;
            }
            if (open < 0)
            {
                break;
            }

            if (!TryAppendTemplateExpression(
                    uriTemplate, open, literalStart,
                    segments, variables, out var close))
            {
                return false;
            }
            index = close + 1;
            literalStart = index;
        }

        if (literalStart < uriTemplate.Length)
        {
            segments.Add(new TemplateSegment(uriTemplate[literalStart..], '\0', []));
        }
        return variables.Count <= 8;
    }

    private static bool TryParseTemplateExpression(
        string expression, out char op, out List<string> names)
    {
        op = '\0';
        names = [];
        if ("=,!@|".Contains(expression[0]))
        {
            return false;
        }
        if ("+#./;?&".Contains(expression[0]))
        {
            op = expression[0];
            expression = expression[1..];
        }
        if (expression.Length == 0)
        {
            return false;
        }

        foreach (var varspec in expression.Split(','))
        {
            if (varspec.Length is < 1 or > 64
                || varspec.Contains('*')
                || varspec.Contains(':')
                || !TemplateVariableNameRegex().IsMatch(varspec))
            {
                return false;
            }
            names.Add(varspec);
        }

        return names.Count > 0;
    }

    /// <summary>Lê somente variáveis escalares exatas; valores nunca entram
    /// em erros/telemetria e tipos compostos são rejeitados antes do read.</summary>
    private static bool TryReadTemplateVariables(
        IReadOnlyDictionary<string, object?> args,
        HashSet<string> required,
        out Dictionary<string, object> values)
    {
        values = new Dictionary<string, object>(StringComparer.Ordinal);
        if (!args.TryGetValue("variables", out var raw)
            || raw is not JsonElement variablesElement
            || variablesElement.ValueKind != JsonValueKind.Object)
        {
            return required.Count == 0;
        }

        var supplied = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in variablesElement.EnumerateObject())
        {
            if (!supplied.Add(property.Name) || property.Name.Length > 64)
            {
                return false;
            }

            switch (property.Value.ValueKind)
            {
                case JsonValueKind.String:
                    var text = property.Value.GetString();
                    if (text is null || text.Length > 256 || text.Any(char.IsControl))
                    {
                        return false;
                    }
                    values[property.Name] = text;
                    break;
                case JsonValueKind.Number:
                    if (property.Value.TryGetInt64(out var integer))
                    {
                        values[property.Name] = integer;
                    }
                    else if (property.Value.TryGetDouble(out var number)
                        && double.IsFinite(number))
                    {
                        values[property.Name] = number;
                    }
                    else
                    {
                        return false;
                    }
                    break;
                case JsonValueKind.True:
                    values[property.Name] = true;
                    break;
                case JsonValueKind.False:
                    values[property.Name] = false;
                    break;
                default:
                    return false;
            }
        }

        return supplied.SetEquals(required);
    }

    private static bool TryExpandResourceTemplate(
        IReadOnlyList<TemplateSegment> segments,
        IReadOnlyDictionary<string, object> values,
        out string expandedUri)
    {
        var output = new StringBuilder();
        foreach (var segment in segments)
        {
            if (segment.Literal is not null)
            {
                output.Append(segment.Literal);
            }
            else
            {
                var parts = segment.Variables.Select(name =>
                    ExpandTemplateVariable(segment.Operator, name, values[name])).ToList();
                output.Append(TemplateOperatorPrefix(segment.Operator));
                output.Append(string.Join(TemplateOperatorSeparator(segment.Operator), parts));
            }

            if (output.Length > 2048)
            {
                expandedUri = "";
                return false;
            }
        }

        expandedUri = output.ToString();
        return expandedUri.Length <= 2048
            && !expandedUri.Any(char.IsControl)
            && Uri.TryCreate(expandedUri, UriKind.Absolute, out _);
    }

    private static string ExpandTemplateVariable(char op, string name, object value)
    {
        var scalar = TemplateScalar(value);
        if (op is ';' or '?' or '&')
        {
            var encodedName = EncodeTemplateValue(name, allowReserved: false);
            if (scalar.Length == 0)
            {
                return op == ';' ? encodedName : encodedName + "=";
            }
            return encodedName + "=" + EncodeTemplateValue(scalar, allowReserved: false);
        }

        return EncodeTemplateValue(scalar, allowReserved: op is '+' or '#');
    }

    private static string TemplateScalar(object value) => value switch
    {
        string text => text,
        long integer => integer.ToString(CultureInfo.InvariantCulture),
        double number => number.ToString("R", CultureInfo.InvariantCulture),
        bool flag => flag ? "true" : "false",
        _ => "",
    };

    private static string TemplateOperatorPrefix(char op) => op switch
    {
        '#' => "#",
        '.' => ".",
        '/' => "/",
        ';' => ";",
        '?' => "?",
        '&' => "&",
        _ => "",
    };

    private static string TemplateOperatorSeparator(char op) => op switch
    {
        '.' => ".",
        '/' => "/",
        ';' => ";",
        '?' or '&' => "&",
        _ => ",",
    };

    private static string EncodeTemplateValue(string value, bool allowReserved)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var encoded = new StringBuilder(bytes.Length);
        const string hex = "0123456789ABCDEF";
        foreach (var b in bytes)
        {
            if (IsUnreservedByte(b) || (allowReserved && IsReservedByte(b)))
            {
                encoded.Append((char)b);
            }
            else
            {
                encoded.Append('%').Append(hex[b >> 4]).Append(hex[b & 0x0F]);
            }
        }
        return encoded.ToString();
    }

    private const string UnreservedCharacters =
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~";
    private const string ReservedCharacters = ":/?#[]@!$&'()*+,;=";

    private static bool IsUnreservedByte(byte value) =>
        value < 128 && UnreservedCharacters.Contains((char)value);

    private static bool IsReservedByte(byte value) =>
        value < 128 && ReservedCharacters.Contains((char)value);

    /// <summary>
    /// Lista os resource templates do server (<c>resources/templates/list</c>).
    /// Cache separado dos resources concretos; falha → lista vazia porque
    /// templates são opcionais.
    /// </summary>
    public async Task<List<McpResourceTemplateDescriptor>> ListResourceTemplatesAsync(
        McpServer server, CancellationToken ct = default)
    {
        if (!server.Enabled)
        {
            return [];
        }
        if (ParseCapabilities(server.CapabilitiesJson)?.Resources == false)
        {
            return [];
        }
        var cached = await cache.GetOrCreateAsync(
            ResourceTemplatesCacheKey(server.Id),
            async cancel =>
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    timeout.CancelAfter(Timeout);
                    await using var client = await ConnectAsync(server, timeout.Token);
                    var templates = await client.ListResourceTemplatesAsync(
                        cancellationToken: timeout.Token);
                    return templates
                        .Select(r => new McpResourceTemplateDescriptor(
                            r.Name, r.UriTemplate, r.MimeType, r.Description))
                        .ToList();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (logger is not null)
                    {
                        LogResourceTemplateListFailure(logger, ex, server.Name);
                    }
                    return new List<McpResourceTemplateDescriptor>();
                }
            },
            CacheOptions, tags: ["mcp"], cancellationToken: ct);
        return [.. cached];
    }

    /// <summary>
    /// Lê um resource do server (<c>resources/read</c>) — RF-003. Texto
    /// retorna direto; blob vira nota de tamanho+mime. Erros viram
    /// mensagem para o modelo, nunca exceção.
    /// </summary>
    public async Task<string> ReadResourceAsync(
        McpServer server, string uri, CancellationToken ct = default)
    {
        if (!server.Enabled)
        {
            return $"Erro: servidor MCP '{server.Name}' está desabilitado.";
        }
        if (ParseCapabilities(server.CapabilitiesJson)?.Resources == false)
        {
            return $"Erro: servidor MCP '{server.Name}' não anunciou resources.";
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            await using var client = await ConnectAsync(server, timeout.Token);
            return (await ReadResourceCoreAsync(client, uri, timeout.Token)).Text;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return $"Erro: timeout de {Timeout.TotalSeconds}s ao ler o resource no servidor MCP.";
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            or InvalidOperationException or McpException)
        {
            return $"Erro ao ler o resource '{uri}' no servidor MCP: {ex.Message}";
        }
    }

    /// <summary>
    /// Lê um resource e aplica o cap sobre o texto final com contabilidade explícita.
    /// </summary>
    private static async Task<ToolTextOutcome> ReadResourceCoreAsync(
        McpClient client, string uri, CancellationToken ct,
        bool applyLegacyOutputCap = true)
    {
        var result = await client.ReadResourceAsync(uri, cancellationToken: ct);
        var parts = new List<string>();
        foreach (var content in result.Contents)
        {
            switch (content)
            {
                case ModelContextProtocol.Protocol.TextResourceContents textRes:
                    parts.Add(textRes.Text);
                    break;
                case ModelContextProtocol.Protocol.BlobResourceContents blob:
                    parts.Add($"[blob {blob.MimeType ?? "application/octet-stream"} — {blob.Blob.Length} bytes]");
                    break;
            }
        }
        var text = string.Join("\n", parts);
        if (string.IsNullOrWhiteSpace(text))
        {
            return ToolTextOutcome.Complete("(resource vazio)");
        }

        return applyLegacyOutputCap
            ? ToolTextOutcome.Bounded(text, MaxOutputChars)
            : ToolTextOutcome.Complete(text);
    }

    /// <summary>
    /// Lista os prompts do server (<c>prompts/list</c>) — RF-003. Cache
    /// de 60s junto às tools; falha → cache vazio (prompts são opcionais).
    /// </summary>
    public async Task<List<McpPromptDescriptor>> ListPromptsAsync(
        McpServer server, CancellationToken ct = default)
    {
        if (!server.Enabled)
        {
            return [];
        }
        if (ParseCapabilities(server.CapabilitiesJson)?.Prompts == false)
        {
            return [];
        }
        var cached = await cache.GetOrCreateAsync(
            PromptsCacheKey(server.Id),
            async cancel =>
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    timeout.CancelAfter(Timeout);
                    await using var client = await ConnectAsync(server, timeout.Token);
                    var prompts = await client.ListPromptsAsync(
                        cancellationToken: timeout.Token);
                    return prompts.Select(p => new McpPromptDescriptor(
                        p.Name, p.Description,
                        p.ProtocolPrompt.Arguments?
                            .Select(a => a.Name ?? "").ToList() ?? []))
                        .ToList();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (logger is not null)
                    {
                        LogPromptListFailure(logger, ex, server.Name);
                    }
                    return new List<McpPromptDescriptor>();
                }
            },
            CacheOptions, tags: ["mcp"], cancellationToken: ct);
        return [.. cached];
    }

    /// <summary>
    /// Resolve um prompt do server (<c>prompts/get</c>) — RF-003:
    /// devolve o texto dos blocos unidos; erro vira null para o chamador
    /// mapear 404/400.
    /// </summary>
    public async Task<string?> GetPromptAsync(
        McpServer server, string promptName,
        IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
    {
        if (!server.Enabled)
        {
            return null;
        }
        if (ParseCapabilities(server.CapabilitiesJson)?.Prompts == false)
        {
            return null;
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            await using var client = await ConnectAsync(server, timeout.Token);
            var result = await client.GetPromptAsync(
                promptName, args, cancellationToken: timeout.Token);
            var parts = result.Messages.Select(message =>
                message.Content is TextContentBlock text
                    ? text.Text
                    : JsonSerializer.Serialize(message.Content, message.Content.GetType(), JsonOptions));
            return string.Join("\n\n", parts);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            or InvalidOperationException or McpException)
        {
            if (logger is not null)
            {
                LogPromptGetFailure(logger, ex, server.Name);
            }
            return null;
        }
    }

    /// <summary>Spec JSON da tool virtual read_resource (RF-003).</summary>
    private static Tool BuildReadResourceTool(McpServer server, long now)
    {
        var spec = new Dictionary<string, object?>
        {
            ["type"] = FunctionType,
            [FunctionType] = new Dictionary<string, object?>
            {
                ["name"] = VirtualFunctionName(server, ReadResourceToolName),
                ["description"] = $"Lê um resource exposto pelo servidor MCP {server.Name} por URI.",
                ["parameters"] = JsonDocument.Parse("""
                    {"type":"object","properties":{"uri":{"type":"string","description":"URI do resource (veja resources/list)"}},"required":["uri"]}
                    """).RootElement,
            },
        };
        return new Tool
        {
            UserId = server.UserId,
            Name = ReadResourceToolName,
            Description = $"Lê resources concretos do servidor MCP {server.Name}; não expande templates — use read_resource_template para isso.",
            SpecJson = JsonSerializer.Serialize(spec, JsonOptions),
            Url = $"{VirtualUrlPrefix}{server.Id}/{ReadResourceToolName}",
            Enabled = true,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    /// <summary>Resume templates descobertos para o modelo sem copiar descriptions
    /// livres do servidor; nomes/URI templates são limitados e caracteres de controle viram espaço.</summary>
    private static string ResourceTemplateModelDescription(
        McpServer server, IReadOnlyList<McpResourceTemplateDescriptor> templates)
    {
        var entries = templates.Take(4)
            .Select(t =>
            {
                var variables = TryParseResourceTemplate(t.UriTemplate, out _, out var required)
                    ? string.Join(",", required.OrderBy(v => v, StringComparer.Ordinal))
                    : "unsupported";
                return $"{SanitizeTemplateMetadata(t.Name)} = {SanitizeTemplateMetadata(t.UriTemplate)} (variables: {variables})";
            })
            .ToList();
        if (templates.Count > 4)
        {
            entries.Add($"+{templates.Count - 4} more");
        }

        var description = $"Expande resource templates descobertos do servidor MCP {server.Name} com variáveis escalares limitadas. Templates: {string.Join("; ", entries)}. Resources concretos usam read_resource, não esta tool.";
        return description.Length <= 1000 ? description : description[..999] + "…";
    }

    private static string SanitizeTemplateMetadata(string? value)
    {
        var cleaned = new string((value ?? "")
            .Select(c => char.IsControl(c) ? ' ' : c)
            .ToArray());
        return cleaned.Length <= 160 ? cleaned : cleaned[..160];
    }

    /// <summary>Spec JSON da tool virtual read_resource_template (SPEC-20261226-mcp-resource-templates).</summary>
    private static Tool BuildReadResourceTemplateTool(
        McpServer server, long now, IReadOnlyList<McpResourceTemplateDescriptor> templates)
    {
        var modelDescription = ResourceTemplateModelDescription(server, templates);
        var spec = new Dictionary<string, object?>
        {
            ["type"] = FunctionType,
            [FunctionType] = new Dictionary<string, object?>
            {
                ["name"] = VirtualFunctionName(server, ReadResourceTemplateToolName),
                ["description"] = modelDescription,
                ["parameters"] = JsonDocument.Parse("""
                    {"type":"object","properties":{"template":{"type":"string","description":"Nome exato ou URI template exata descoberta"},"variables":{"type":"object","description":"Variáveis escalares para expansão RFC 6570 controlada"}},"required":["template"]}
                    """).RootElement,
            },
        };
        return new Tool
        {
            UserId = server.UserId,
            Name = ReadResourceTemplateToolName,
            Description = modelDescription,
            SpecJson = JsonSerializer.Serialize(spec, JsonOptions),
            Url = $"{VirtualUrlPrefix}{server.Id}/{ReadResourceTemplateToolName}",
            Enabled = true,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    /// <summary>Nome da função virtual de uma tool MCP (OpenAI-safe: [a-zA-Z0-9_-], máx 64).</summary>
    public static string VirtualFunctionName(McpServer server, string toolName)
    {
        var raw = $"mcp_{Slug(server.Name)}_{Slug(toolName)}";
        return raw.Length > 64 ? raw[..64] : raw;
    }

    /// <summary>Extrai serverId e toolName de uma URL virtual <c>mcp://{serverId}/{tool}</c>.</summary>
    internal static (string ServerId, string ToolName)? ParseVirtualUrl(string url)
    {
        if (!url.StartsWith(VirtualUrlPrefix, StringComparison.Ordinal))
        {
            return null;
        }
        var rest = url[VirtualUrlPrefix.Length..];
        var slash = rest.IndexOf('/');
        return slash <= 0 ? null : (rest[..slash], rest[(slash + 1)..]);
    }

    /// <summary>Captura somente metadata estrutural das capacidades
    /// negociadas; instructions/valores experimentais nunca entram.</summary>
    private static McpServerCapabilitiesResponse CaptureCapabilities(McpClient client)
    {
        var caps = client.ServerCapabilities;
        return new McpServerCapabilitiesResponse(
            NormalizeProtocolVersion(client.NegotiatedProtocolVersion),
            caps.Tools is not null,
            caps.Tools?.ListChanged == true,
            caps.Resources is not null,
            caps.Resources?.ListChanged == true,
            caps.Resources?.Subscribe == true,
            caps.Prompts is not null,
            caps.Prompts?.ListChanged == true,
            IsLoggingSupported(caps),
            caps.Completions is not null,
            Math.Min(caps.Experimental?.Count ?? 0, 1024),
            DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    private static bool IsLoggingSupported(
        ModelContextProtocol.Protocol.ServerCapabilities capabilities)
    {
#pragma warning disable MCP9005 // matriz diagnostica capacidades anunciadas, inclusive legadas
        return capabilities.Logging is not null;
#pragma warning restore MCP9005
    }

    /// <summary>Protocolo MCP persistido só no formato de data da especificação;
    /// qualquer valor ausente/malformado vira null.</summary>
    internal static string? NormalizeProtocolVersion(string? value) =>
        value is not null && ProtocolVersionRegex().IsMatch(value) ? value : null;

    [GeneratedRegex(@"^[A-Za-z0-9_]+(\.[A-Za-z0-9_]+)*$")]
    private static partial Regex TemplateVariableNameRegex();

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$")]
    private static partial Regex ProtocolVersionRegex();

    /// <summary>Parse tolerante da matriz persistida; JSON legado/corrompido
    /// vira null e nunca derruba leitura de endpoints.</summary>
    public static McpServerCapabilitiesResponse? ParseCapabilities(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<McpServerCapabilitiesResponse>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Cria opções do client com invalidação best-effort de caches
    /// quando o server anuncia mudanças de listas. O payload da notificação
    /// nunca é copiado; persistent listeners continuam fora do escopo.</summary>
    internal McpClientOptions CreateClientOptions(
        McpServer server, IMcpElicitationBridge? elicitationBridge = null)
    {
        async ValueTask InvalidateDiscoveryCache(
            ModelContextProtocol.Protocol.JsonRpcNotification notification, CancellationToken cancellationToken)
        {
            _ = notification;
            try
            {
                await cache.RemoveAsync(ToolsCacheKey(server.Id), cancellationToken);
                await cache.RemoveAsync(PromptsCacheKey(server.Id), cancellationToken);
                await cache.RemoveAsync(ResourcesCacheKey(server.Id), cancellationToken);
                await cache.RemoveAsync(ResourceTemplatesCacheKey(server.Id), cancellationToken);
                await cache.RemoveAsync($"mcp-server:{server.Id}", cancellationToken);
                await cache.RemoveByTagAsync("mcp", cancellationToken);
            }
            catch (Exception ex)
            {
                if (logger is not null)
                {
                    LogDiscoveryCacheInvalidationFailure(logger, ex, server.Id);
                }
            }
        }

        // SPEC-20261227-mcp-elicitation-bridge RF-001: a capacidade
        // elicitation (form mode apenas) só é anunciada quando a conexão
        // serve uma execução mediada por run com a ponte viva — discovery,
        // refresh, reads e callers não-run nunca a anunciam. Capacidade e
        // handler sempre juntos: sem handler o server não teria quem
        // atendesse o pedido; sem capacidade o server nem o enviaria.
        var handlers = new McpClientHandlers
        {
            NotificationHandlers = new Dictionary<string, Func<ModelContextProtocol.Protocol.JsonRpcNotification, CancellationToken, ValueTask>>
            {
                [McpNotificationMethods.ToolListChangedNotification] = InvalidateDiscoveryCache,
                [McpNotificationMethods.PromptListChangedNotification] = InvalidateDiscoveryCache,
                [McpNotificationMethods.ResourceListChangedNotification] = InvalidateDiscoveryCache,
            },
        };
        if (elicitationBridge is not null)
        {
            handlers.ElicitationHandler = (request, cancellationToken) =>
                McpElicitationHandler.HandleAsync(
                    server.Name, elicitationBridge, request, cancellationToken);
        }
        return new McpClientOptions
        {
            Capabilities = elicitationBridge is null ? null : new ModelContextProtocol.Protocol.ClientCapabilities
            {
                Elicitation = new ModelContextProtocol.Protocol.ElicitationCapability
                {
                    Form = new ModelContextProtocol.Protocol.FormElicitationCapability(),
                },
            },
            Handlers = handlers,
        };
    }

    /// <summary>
    /// Abre o transporte (stdio ou streamable HTTP). Servers HTTP do
    /// usuário ganham <c>Authorization: Bearer</c> via
    /// <see cref="McpOAuthService"/> quando há token (SPEC-20261018-
    /// mcp-oauth RF-004); falha 401 marca o server como
    /// <c>authState=required</c> e repropaga o erro original.
    /// </summary>
    private async Task<McpClient> ConnectAsync(
        McpServer server, CancellationToken ct,
        IMcpElicitationBridge? elicitationBridge = null)
    {
        IClientTransport transport = server.Transport == "stdio"
            ? new StdioClientTransport(new StdioClientTransportOptions
            {
                Name = server.Name,
                Command = server.Command!,
                Arguments = ParseStringList(server.ArgsJson),
                EnvironmentVariables = LoadEnv(server),
                InheritEnvironmentVariables = false,
            })
            : new HttpClientTransport(new HttpClientTransportOptions
            {
                Name = server.Name,
                Endpoint = new Uri(server.Url!, UriKind.Absolute),
                TransportMode = HttpTransportMode.AutoDetect,
                AdditionalHeaders = await ResolveHeadersAsync(server, ct),
            });

        try
        {
            return await McpClient.CreateAsync(
                transport, CreateClientOptions(server, elicitationBridge), null, ct);
        }
        catch (Exception ex) when (oauth is not null
            && server.UserId is not null
            && McpOAuthService.IsAuthError(ex))
        {
            await oauth.MarkRequiredAsync(server.UserId, server.Id, ct);
            throw;
        }
    }

    /// <summary>Headers do server + Bearer OAuth quando há token válido.</summary>
    private async Task<Dictionary<string, string>> ResolveHeadersAsync(
        McpServer server, CancellationToken ct)
    {
        var headers = ParseHeaders(server.HeadersJson);
        if (oauth is null || server.UserId is not { Length: > 0 } userId)
        {
            return headers;
        }
        var token = await oauth.GetAccessTokenAsync(userId, server.Id, ct);
        if (token is { Length: > 0 })
        {
            headers["Authorization"] = $"Bearer {token}";
        }
        return headers;
    }

    /// <summary>
    /// Só os nomes listados em EnvJson são lidos do ambiente e passados ao
    /// processo — valores nunca persistidos (permit-list, RF-004). Servers
    /// <c>env:*</c> mesclam os literais declarados no <c>mcp.json</c>
    /// (resolvidos na sync, mantidos em memória apenas).
    /// </summary>
    private static Dictionary<string, string?> LoadEnv(McpServer server)
    {
        var env = new Dictionary<string, string?>();
        foreach (var name in ParseStringList(server.EnvJson).Where(n => !string.IsNullOrWhiteSpace(n)))
        {
            env[name] = Environment.GetEnvironmentVariable(name);
        }

        if (server.Id.StartsWith(EnvServerIdPrefix, StringComparison.Ordinal)
            && EnvLiterals.TryGetValue(server.Id, out var literals))
        {
            foreach (var (k, v) in literals)
            {
                env[k] = v;
            }
        }

        return env;
    }

    /// <summary>
    /// Constrói spec JSON.
    /// </summary>
    private static string BuildSpecJson(McpServer server, McpClientTool tool)
    {
        var spec = new Dictionary<string, object?>
        {
            ["type"] = FunctionType,
            [FunctionType] = new Dictionary<string, object?>
            {
                ["name"] = VirtualFunctionName(server, tool.Name),
                ["description"] = tool.Description ?? $"Tool {tool.Name} do servidor MCP {server.Name}",
                ["parameters"] = tool.JsonSchema.ValueKind == JsonValueKind.Object
                    ? tool.JsonSchema
                    : JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement,
            },
        };
        return JsonSerializer.Serialize(spec, JsonOptions);
    }

    /// <summary>
    /// Analisa os dados de argumentos.
    /// </summary>
    private static IReadOnlyDictionary<string, object?> ParseArguments(string argumentsJson)
    {
        var args = new Dictionary<string, object?>();
        try
        {
            using var doc = JsonDocument.Parse(
                string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    args[prop.Name] = prop.Value.Clone();
                }
            }
        }
        catch (JsonException)
        {
            // argumentos inválidos → chamada vazia; o server responde com erro de schema
        }
        return args;
    }

    /// <summary>Deserializa uma lista de strings em JSON (tolerante a malformado).</summary>
    public static List<string> ParseStringList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Deserializa um objeto de headers em JSON (tolerante a malformado).</summary>
    public static Dictionary<string, string> ParseHeaders(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Materializa os servidores declarados em <c>~/.agents/mcp.json</c> +
    /// <c>{workdir}/.agents/mcp.json</c> (SPEC-20261016-global-agents-scope
    /// RF-006): upsert de linhas <c>env:{id}</c> (globais, <c>UserId</c>
    /// null), desativa as não mais declaradas e re-descobre suas tools como
    /// <c>mcp://</c> virtuais. Throttle de 120s por workdir — o refresh
    /// conecta de fato a cada server. Falhas de um server viram
    /// <see cref="McpServer.LastError"/>, nunca quebram a run.
    /// </summary>
    /// <param name="workdir">Workdir do repo vinculado (null = só o global).</param>
    /// <param name="ct">Cancelamento.</param>
    /// <returns>Quantidade de tools materializadas.</returns>
    public async Task<int> SyncEnvServersAsync(string? workdir, CancellationToken ct = default)
    {
        if (skills is null)
        {
            return 0;
        }

        var throttleKey = workdir ?? "";
        if (EnvSyncAt.TryGetValue(throttleKey, out var last)
            && DateTimeOffset.UtcNow - last < EnvSyncTtl)
        {
            return 0;
        }
        EnvSyncAt[throttleKey] = DateTimeOffset.UtcNow;

        var config = SkillDiscoveryService.LoadMcpServers(workdir);
        foreach (var w in config.Warnings)
        {
            logger?.LogWarning("mcp.json: {Warning}", w);
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var rows = new List<McpServer>();
        foreach (var def in config.Servers)
        {
            var id = EnvServerIdPrefix + def.Id;
            var envNames = new List<string>();
            var envValues = new Dictionary<string, string?>();
            foreach (var (k, v) in def.Env)
            {
                envNames.Add(k);
                envValues[k] = ResolveEnvRef(v);
            }
            EnvLiterals[id] = envValues;

            var row = await db.McpServers.FirstOrDefaultAsync(s => s.Id == id, ct);
            if (row is null)
            {
                row = new McpServer { Id = id, CreatedAt = now };
                db.McpServers.Add(row);
            }

            row.Name = def.Id;
            row.Transport = def.Transport;
            row.Command = def.Command;
            row.ArgsJson = JsonSerializer.Serialize(def.Args, JsonOptions);
            row.EnvJson = JsonSerializer.Serialize(envNames, JsonOptions);
            row.Url = def.Url;
            row.HeadersJson = JsonSerializer.Serialize(def.Headers, JsonOptions);
            row.UserId = null;
            row.Enabled = true;
            row.UpdatedAt = now;
            rows.Add(row);
        }

        var declared = rows.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        var stale = await db.McpServers
            .Where(s => s.Id.StartsWith(EnvServerIdPrefix) && !declared.Contains(s.Id))
            .ToListAsync(ct);
        foreach (var s in stale)
        {
            s.Enabled = false;
            s.UpdatedAt = now;
            EnvLiterals.TryRemove(s.Id, out _);
        }

        await db.SaveChangesAsync(ct);
        await cache.RemoveByTagAsync("mcp", ct);

        var materialized = 0;
        foreach (var row in rows)
        {
            try
            {
                materialized += await RefreshToolsAsync(row, ct);
            }
            catch (InvalidOperationException ex)
            {
                logger?.LogWarning(
                    ex, "Servidor MCP env:{Id} falhou no refresh", row.Name);
            }
        }

        return materialized;
    }

    /// <summary>
    /// Resolve referências <c>${VAR}</c>/<c>{env:VAR}</c>/<c>$VAR</c> de
    /// <c>mcp.json</c> lendo o ambiente do processo; demais valores passam
    /// como literais (mantidos só em memória).
    /// </summary>
    internal static string? ResolveEnvRef(string value)
    {
        var m = EnvRefRegex().Match(value);
        return m.Success
            ? Environment.GetEnvironmentVariable(m.Groups["v"].Value)
            : value;
    }

    /// <summary>
    /// Retorna a expressão regular usada para ambiente referência.
    /// </summary>
    [GeneratedRegex(@"^\$\{(?<v>[A-Za-z_][A-Za-z0-9_]*)\}$|^\{env:(?<v>[A-Za-z_][A-Za-z0-9_]*)\}$|^\$(?<v>[A-Za-z_][A-Za-z0-9_]*)$")]
    private static partial Regex EnvRefRegex();

    /// <summary>
    /// Obtém um servidor MCP por id com cache de 30s (hot path do
    /// <c>tools/call</c> — evita query ao SQLite por execução de tool).
    /// Invalidado pela tag "mcp" em qualquer mutação de servidor.
    /// </summary>
    /// <param name="serverId">Id do servidor MCP.</param>
    /// <param name="ct">Token de cancelamento.</param>
    public Task<McpServer?> GetServerAsync(string serverId, CancellationToken ct = default)
        => cache.GetOrCreateAsync(
            $"mcp-server:{serverId}",
            async cancel => await db.McpServers.AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == serverId, cancel),
            new HybridCacheEntryOptions
            {
                Expiration = TimeSpan.FromSeconds(30),
                LocalCacheExpiration = TimeSpan.FromSeconds(30),
            },
            tags: ["mcp"],
            cancellationToken: ct).AsTask();

    /// <summary>
    /// Retorna a chave de cache ou estado para ferramentas cache.
    /// </summary>
    private static string ToolsCacheKey(string serverId) => $"mcp-tools:{serverId}";

    /// <summary>
    /// Retorna a chave de cache ou estado para prompts cache.
    /// </summary>
    private static string PromptsCacheKey(string serverId) => $"mcp-prompts:{serverId}";

    /// <summary>
    /// Retorna a chave de cache dos resources concretos descobertos.
    /// </summary>
    private static string ResourcesCacheKey(string serverId) => $"mcp-resources:{serverId}";

    /// <summary>
    /// Retorna a chave de cache dos resource templates descobertos.
    /// </summary>
    private static string ResourceTemplatesCacheKey(string serverId) => $"mcp-resource-templates:{serverId}";

    /// <summary>
    /// Gera um identificador textual normalizado.
    /// </summary>
    private static string Slug(string value)
    {
        var slug = SlugRegex().Replace(value, "_");
        return string.IsNullOrEmpty(slug) ? "x" : slug;
    }

    /// <summary>
    /// Gera o slug de expressão regular.
    /// </summary>
    [GeneratedRegex("[^a-zA-Z0-9_-]+")]
    private static partial Regex SlugRegex();
}

/// <summary>Descrição serializável de uma tool MCP para o HybridCache (tuplas não serializam).</summary>
public sealed record McpToolDescriptor(string Name, string Description);

/// <summary>Descrição serializável de um prompt MCP (RF-003) — slash `{server}:{prompt}`.</summary>
public sealed record McpPromptDescriptor(
    string Name, string? Description, IReadOnlyList<string> Arguments);

/// <summary>Descrição serializável de um resource MCP (RF-003).</summary>
public sealed record McpResourceDescriptor(
    string Name, string Uri, string? MimeType, string? Description);
/// <summary>Descrição serializável de um resource template MCP (SPEC-20261226-mcp-resource-templates).</summary>
public sealed record McpResourceTemplateDescriptor(
    string Name, string UriTemplate, string? MimeType, string? Description);
