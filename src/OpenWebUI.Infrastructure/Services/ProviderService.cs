using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Runs;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Resolve conexões com provedores de IA (Ollama e APIs compatíveis com OpenAI),
/// lista modelos e transmite completions no formato SSE da OpenAI.
/// </summary>
public partial class ProviderService(
    IHttpClientFactory httpClientFactory,
    ConfigService config,
    ILogger<ProviderService> logger,
    HybridCache cache,
    IConfiguration cfg,
    PolicyService? policies = null,
    GeminiContextCacheService? contextCache = null,
    ModelExecutionProfileResolver? executionProfiles = null)
{
    /// <summary>Limites de retry lidos de <c>Providers:*</c>
    /// (SPEC-20261016-provider-resilience).</summary>
    public RetryPolicyOptions RetryOptions { get; } =
        RetryPolicyOptions.FromConfig(cfg);

    /// <summary>Ociosidade máxima entre linhas de um stream SSE/NDJSON
    /// antes de estourar <see cref="TimeoutException"/> — entra na política
    /// de retry como Timeout. <c>Providers:StreamIdleSeconds</c>
    /// (≤0 desativa — só o ct do caller manda). Causa-raiz do stall de
    /// produção: stream aberto sem bytes pendia o ReadLineAsync por tempo
    /// indeterminado (só o timeout implícito do HttpClient limitava).</summary>
    public TimeSpan StreamIdleTimeout { get; } =
        cfg.GetValue("Providers:StreamIdleSeconds", 45) is > 0 and var idle
            ? TimeSpan.FromSeconds(idle)
            : Timeout.InfiniteTimeSpan;

    /// <summary>Timeout explícito da fase request→headers de cada chamada
    /// ao provider (<c>Providers:RequestTimeoutSeconds</c>, ≤0 desativa).
    /// O corpo do stream NÃO é coberto — esse é o papel de
    /// <see cref="StreamIdleTimeout"/>.</summary>
    public TimeSpan RequestTimeout { get; } =
        cfg.GetValue("Providers:RequestTimeoutSeconds", 100) is > 0 and var req
            ? TimeSpan.FromSeconds(req)
            : Timeout.InfiniteTimeSpan;

    /// <summary>Lê uma linha do SSE com watchdog de ociosidade: silêncio
    /// além de <see cref="StreamIdleTimeout"/> vira
    /// <see cref="TimeoutException"/> (→ retry), não um ReadLineAsync
    /// pendente para sempre.</summary>
    private async Task<string?> ReadLineWithIdleAsync(
        StreamReader reader, CancellationToken ct)
    {
        if (StreamIdleTimeout == Timeout.InfiniteTimeSpan)
        {
            return await reader.ReadLineAsync(ct);
        }
        return await reader.ReadLineAsync(ct).AsTask()
            .WaitAsync(StreamIdleTimeout, ct);
    }

    /// <summary>Versão estática do watchdog para helpers sem instância.</summary>
    private static async Task<string?> ReadLineWithIdleAsync(
        StreamReader reader, TimeSpan idleTimeout, CancellationToken ct)
    {
        if (idleTimeout == Timeout.InfiniteTimeSpan)
        {
            return await reader.ReadLineAsync(ct);
        }
        return await reader.ReadLineAsync(ct).AsTask()
            .WaitAsync(idleTimeout, ct);
    }

    /// <summary>SendAsync delimitado a request→headers por
    /// <see cref="RequestTimeout"/>: o CTS linkado morre com o retorno —
    /// o stream do corpo segue no ct do caller (e no watchdog de linha).</summary>
    private async Task<HttpResponseMessage> SendProviderAsync(
        HttpRequestMessage request, HttpCompletionOption option,
        CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient();
        if (RequestTimeout == Timeout.InfiniteTimeSpan)
        {
            return await client.SendAsync(request, option, ct);
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RequestTimeout);
        return await client.SendAsync(request, option, cts.Token);
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "{Count} tool call(s) extraídas de markup DSML na resposta buffered ({Names}) — o gateway não emitiu tool_calls estruturado.")]
    private static partial void LogDsmlBufferedExtraction(
        ILogger logger, int count, string names);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "{Count} tool call(s) extraídas de markup DSML no texto do stream ({Names}) — o gateway não emitiu tool_calls estruturado.")]
    private static partial void LogDsmlStreamExtraction(
        ILogger logger, int count, string names);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Round streamed encerrou vazio: model={UpstreamModel}, {Chunks} chunks, reasoning={ReasoningChars} chars, finish_reason={FinishReason}, dsmlMarker={DsmlSeen}, tool_call_parts={ToolCallParts}, tool_calls_fora_de_array={NonArray}, chunks_escalares={NonObject}.")]
    private static partial void LogStreamedRoundEmpty(
        ILogger logger, string upstreamModel, int chunks, int reasoningChars,
        string finishReason, bool dsmlSeen, int toolCallParts,
        int nonArray, int nonObject);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "{Count} chunk(s) com tool_calls fora do array OpenAI ignorados no stream.")]
    private static partial void LogNonArrayToolCallsIgnored(
        ILogger logger, int count);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "gemini context cache falhou — request segue sem cache.")]
    private static partial void LogGeminiContextCacheFailure(
        ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "{Count} tool call(s) DSML detectadas no caminho sem tools — markup sanitizado, mas as chamadas não são executáveis.")]
    private static partial void LogDsmlCallsDroppedNoTools(
        ILogger logger, int count);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "prompt_cache_mode_unknown legacy_url_heuristic model={Model} source={Source}")]
    private static partial void LogPromptCacheModeUnknown(
        ILogger logger, string model, string source);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "structured_output_negotiation provider={Provider} model={Model} mode={Mode} reason={Reason} source={Source}")]
    private static partial void LogStructuredOutputNegotiation(
        ILogger logger, string provider, string model, string mode,
        string reason, string source);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "reasoning_effort_decision status={Status} provider={Provider} model={Model} requested={Requested} effective={Effective} source={Source} reason={Reason}")]
    private static partial void LogReasoningEffortDecision(
        ILogger logger, string status, string provider, string model,
        string requested, string effective, string source, string reason);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Falha ao listar modelos do Ollama em {BaseUrl}.")]
    private static partial void LogOllamaModelsFailure(
        ILogger logger, Exception exception, string baseUrl);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Timeout ao listar modelos do Ollama em {BaseUrl}.")]
    private static partial void LogOllamaModelsTimeout(
        ILogger logger, Exception exception, string baseUrl);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Falha ao listar modelos OpenAI em {BaseUrl}.")]
    private static partial void LogOpenAiModelsFailure(
        ILogger logger, Exception exception, string baseUrl);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Timeout ao listar modelos OpenAI em {BaseUrl}.")]
    private static partial void LogOpenAiModelsTimeout(
        ILogger logger, Exception exception, string baseUrl);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Falha ao listar modelos Anthropic em {BaseUrl}.")]
    private static partial void LogAnthropicModelsFailure(
        ILogger logger, Exception exception, string baseUrl);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Timeout ao listar modelos Anthropic em {BaseUrl}.")]
    private static partial void LogAnthropicModelsTimeout(
        ILogger logger, Exception exception, string baseUrl);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Falha ao listar modelos Google em {BaseUrl}.")]
    private static partial void LogGoogleModelsFailure(
        ILogger logger, Exception exception, string baseUrl);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Timeout ao listar modelos Google em {BaseUrl}.")]
    private static partial void LogGoogleModelsTimeout(
        ILogger logger, Exception exception, string baseUrl);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // Cache curto da lista de modelos: sem ele, cada mensagem de chat
    // (ResolveProviderAsync) fazia GET /models em TODAS as conexões.
    private static readonly TimeSpan ModelsCacheTtl = TimeSpan.FromSeconds(60);

    /// <summary>Lista modelos de todas as conexões configuradas.</summary>
    /// <param name="ct">Token de cancelamento.</param>
    public async Task<List<ModelInfo>> ListModelsAsync(CancellationToken ct = default)
    {
        var connections = await config.GetConnectionsAsync(ct);
        var cacheKey = $"provider-models:{ConnectionsFingerprint(connections)}";
        return await cache.GetOrCreateAsync(
            cacheKey,
            async cancel => await FetchAllModelsAsync(connections, cancel),
            new HybridCacheEntryOptions
            {
                Expiration = ModelsCacheTtl,
                LocalCacheExpiration = ModelsCacheTtl,
            },
            tags: ["providers"],
            cancellationToken: ct);
    }

    /// <summary>
    /// Busca todos modelos de forma assíncrona.
    /// </summary>
    private async Task<List<ModelInfo>> FetchAllModelsAsync(
        ConnectionsConfig connections, CancellationToken ct)
    {
        var models = new List<ModelInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var baseUrl in connections.OllamaBaseUrls.Where(u => !string.IsNullOrWhiteSpace(u)))
        {
            models.AddRange((await FetchOllamaModelsAsync(baseUrl, ct))
                .Where(model => seen.Add($"ollama:{model.Id}")));
        }

        for (var i = 0; i < connections.OpenAiBaseUrls.Count; i++)
        {
            models.AddRange((await FetchOpenAiModelsAsync(
                connections.OpenAiBaseUrls[i],
                connections.OpenAiApiKeys.ElementAtOrDefault(i), ct))
                .Where(model => seen.Add($"openai:{model.Id}")));
        }

        foreach (var provider in connections.ProvidersOrEmpty)
        {
            models.AddRange((await FetchTypedModelsAsync(provider, ct))
                .Where(model => seen.Add($"{provider.Type}:{model.Id}")));
        }

        return models;
    }

    /// <summary>
    /// Busca typed modelos de forma assíncrona.
    /// </summary>
    private async Task<List<ModelInfo>> FetchTypedModelsAsync(
        ProviderConnection provider, CancellationToken ct) =>
        provider.Type switch
        {
            ProviderTypes.Anthropic => await FetchAnthropicModelsAsync(
                provider.BaseUrl, provider.ApiKey, ct),
            ProviderTypes.Google => await FetchGoogleModelsAsync(
                provider.BaseUrl, provider.ApiKey, ct),
            _ => [],
        };

    /// <summary>
    /// Retorna os dados de conexões impressão digital.
    /// </summary>
    private static string ConnectionsFingerprint(ConnectionsConfig c)
    {
        var raw = string.Join('\n', c.OllamaBaseUrls) + '|'
            + string.Join('\n', c.OpenAiBaseUrls) + '|'
            + string.Join('\n', c.OpenAiApiKeys) + '|'
            + string.Join('\n',
                c.ProvidersOrEmpty.Select(p => $"{p.Type}|{p.BaseUrl}|{p.ApiKey}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    /// <summary>
    /// Lista modelos de uma única conexão cadastrada (por tipo e índice).
    /// Usado pela UI admin para combos de modelos por conexão.
    /// </summary>
    /// <param name="type">ProviderTypes.Ollama ou ProviderTypes.OpenAi.</param>
    /// <param name="index">Índice da conexão na lista configurada.</param>
    /// <param name="ct">Token de cancelamento.</param>
    public async Task<List<ModelInfo>> ListModelsForConnectionAsync(
        string type, int index, CancellationToken ct = default)
    {
        var connections = await config.GetConnectionsAsync(ct);
        if (type is ProviderTypes.Anthropic or ProviderTypes.Google)
        {
            var typed = connections.ProvidersOrEmpty
                .Where(p => string.Equals(p.Type, type, StringComparison.OrdinalIgnoreCase))
                .ToList();
            return index >= 0 && index < typed.Count
                ? await FetchTypedModelsAsync(typed[index], ct)
                : [];
        }

        if (type == ProviderTypes.Ollama)
        {
            return index >= 0 && index < connections.OllamaBaseUrls.Count
                ? await FetchOllamaModelsAsync(connections.OllamaBaseUrls[index], ct)
                : [];
        }
        return index >= 0 && index < connections.OpenAiBaseUrls.Count
            ? await FetchOpenAiModelsAsync(
                connections.OpenAiBaseUrls[index],
                connections.OpenAiApiKeys.ElementAtOrDefault(index), ct)
            : [];
    }

    /// <summary>GET {base}/api/tags do Ollama; vazio quando indisponível.</summary>
    private async Task<List<ModelInfo>> FetchOllamaModelsAsync(
        string baseUrl, CancellationToken ct)
    {
        var models = new List<ModelInfo>();
        try
        {
            using var response = await httpClientFactory.CreateClient()
                .GetAsync($"{TrimSlash(baseUrl)}/api/tags", ct);
            if (!response.IsSuccessStatusCode)
            {
                return models;
            }

            var json = await response.Content.ReadAsStringAsync(ct);
            var node = JsonNode.Parse(json);
            // Indexer defensivo (SPEC-20261019-gemini-response-shape): lista
            // escalar ou sem "models" (gateway/proxy de erro) vira vazio em
            // vez de InvalidOperationException.
            foreach (var model in Prop(node, "models") as JsonArray ?? [])
            {
                var id = Str(Prop(model, ModelKey)) ?? Str(Prop(model, "name"));
                if (!string.IsNullOrEmpty(id))
                {
                    // Ollama recente reporta capabilities no /api/tags (SPEC-20261013-model-roles).
                    var caps = (Prop(model, "capabilities") as JsonArray)
                        ?.Select(Str)
                        .OfType<string>()
                        .Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
                    models.Add(new ModelInfo(
                        id, Str(Prop(model, "name")) ?? id, ProviderTypes.Ollama, ProviderTypes.Ollama,
                        caps is { Count: > 0 } ? caps : null));
                }
            }
        }
        catch (HttpRequestException ex)
        {
            // Provedor indisponível: ignora e segue para o próximo.
            LogOllamaModelsFailure(logger, ex, baseUrl);
        }
        catch (TaskCanceledException ex)
        {
            // Timeout na conexão: ignora e segue para o próximo.
            LogOllamaModelsTimeout(logger, ex, baseUrl);
        }
        return models;
    }

    /// <summary>GET {base}/models de uma API OpenAI-compatível; vazio quando indisponível.</summary>
    private async Task<List<ModelInfo>> FetchOpenAiModelsAsync(
        string baseUrl, string? apiKey, CancellationToken ct)
    {
        var models = new List<ModelInfo>();
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return models;
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{TrimSlash(baseUrl)}/models");
            if (!string.IsNullOrEmpty(apiKey))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue(BearerScheme, apiKey);
            }

            using var response = await httpClientFactory.CreateClient().SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                return models;
            }

            var json = await response.Content.ReadAsStringAsync(ct);
            var node = JsonNode.Parse(json);
            foreach (var model in Prop(node, "data") as JsonArray ?? [])
            {
                var id = Str(Prop(model, "id"));
                if (!string.IsNullOrEmpty(id))
                {
                    models.Add(new ModelInfo(
                        id,
                        id,
                        ProviderTypes.OpenAi,
                        Str(Prop(model, "owned_by"))));
                }
            }
        }
        catch (HttpRequestException ex)
        {
            // Provedor indisponível: ignora e segue para o próximo.
            LogOpenAiModelsFailure(logger, ex, baseUrl);
        }
        catch (TaskCanceledException ex)
        {
            // Timeout na conexão: ignora e segue para o próximo.
            LogOpenAiModelsTimeout(logger, ex, baseUrl);
        }
        return models;
    }

    /// <summary>GET {base}/v1/models da Anthropic (x-api-key + anthropic-version); vazio quando indisponível.</summary>
    private async Task<List<ModelInfo>> FetchAnthropicModelsAsync(
        string baseUrl, string? apiKey, CancellationToken ct)
    {
        var models = new List<ModelInfo>();
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrEmpty(apiKey))
        {
            return models;
        }

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get, $"{TrimSlash(baseUrl)}/v1/models");
            request.Headers.Add("x-api-key", apiKey);
            request.Headers.Add("anthropic-version", "2023-06-01");

            using var response = await httpClientFactory.CreateClient().SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                return models;
            }

            var json = await response.Content.ReadAsStringAsync(ct);
            var node = JsonNode.Parse(json);
            foreach (var model in Prop(node, "data") as JsonArray ?? [])
            {
                var id = Str(Prop(model, "id"));
                if (!string.IsNullOrEmpty(id))
                {
                    models.Add(new ModelInfo(
                        id,
                        Str(Prop(model, "display_name")) ?? id,
                        ProviderTypes.Anthropic,
                        ProviderTypes.Anthropic));
                }
            }
        }
        catch (HttpRequestException ex)
        {
            // Provedor indisponível: ignora e segue para o próximo.
            LogAnthropicModelsFailure(logger, ex, baseUrl);
        }
        catch (TaskCanceledException ex)
        {
            // Timeout na conexão: ignora e segue para o próximo.
            LogAnthropicModelsTimeout(logger, ex, baseUrl);
        }
        return models;
    }

    /// <summary>GET {base}/models do Google AI Studio (x-goog-api-key); vazio quando indisponível.</summary>
    private async Task<List<ModelInfo>> FetchGoogleModelsAsync(
        string baseUrl, string? apiKey, CancellationToken ct)
    {
        var models = new List<ModelInfo>();
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrEmpty(apiKey))
        {
            return models;
        }

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get, $"{TrimSlash(baseUrl)}/models");
            request.Headers.Add("x-goog-api-key", apiKey);

            using var response = await httpClientFactory.CreateClient().SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                return models;
            }

            var json = await response.Content.ReadAsStringAsync(ct);
            var node = JsonNode.Parse(json);
            foreach (var model in Prop(node, "models") as JsonArray ?? [])
            {
                var name = Str(Prop(model, "name"));
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                var id = name.StartsWith("models/", StringComparison.Ordinal)
                    ? name["models/".Length..]
                    : name;
                models.Add(new ModelInfo(
                    id,
                    Str(Prop(model, "displayName")) ?? id,
                    ProviderTypes.Google,
                    ProviderTypes.Google));
            }
        }
        catch (HttpRequestException ex)
        {
            // Provedor indisponível: ignora e segue para o próximo.
            LogGoogleModelsFailure(logger, ex, baseUrl);
        }
        catch (TaskCanceledException ex)
        {
            // Timeout na conexão: ignora e segue para o próximo.
            LogGoogleModelsTimeout(logger, ex, baseUrl);
        }
        return models;
    }

    /// <summary>
    /// Aplica as chaves BYOK do usuário sobre a config global
    /// (SPEC-20261014-config-layers RF-005): quando
    /// <c>features.userProviderKeys</c> está ligado e o usuário tem chave
    /// para o tipo, ela substitui a(s) chave(s) globais daquele tipo —
    /// a config retornada nunca vaza a chave de outro usuário.
    /// </summary>
    internal async Task<ConnectionsConfig> ApplyUserKeysAsync(
        ConnectionsConfig connections, string? userId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(userId)
            || !await config.GetAsync(
                UserConfigOverlayService.UserProviderKeysFlag, false, ct))
        {
            return connections;
        }
        var keys = await config.GetAsync<Dictionary<string, string>?>(
            UserConfigOverlayService.ProviderKeysKey(userId), null, ct);
        if (keys is not { Count: > 0 })
        {
            return connections;
        }

        var openAiKeys = connections.OpenAiApiKeys;
        if (keys.TryGetValue(ProviderTypes.OpenAi, out var openAiKey)
            && !string.IsNullOrWhiteSpace(openAiKey))
        {
            // A chave do usuário cobre todas as conexões openai do tipo
            // (sem granularidade por URL na v1 — ver SPEC RF-005).
            openAiKeys = connections.OpenAiBaseUrls.Select(_ => openAiKey).ToList();
        }
        var providers = connections.ProvidersOrEmpty
            .Select(p => keys.TryGetValue(p.Type, out var key)
                    && !string.IsNullOrWhiteSpace(key)
                ? p with { ApiKey = key }
                : p)
            .ToList();
        return connections with { OpenAiApiKeys = openAiKeys, Providers = providers };
    }

    // ---------- Catálogo efetivo por usuário ----------
    // (SPEC-20261104-model-visibility-gate RF-005/006/007): conexões do
    // usuário + sintéticas BYOK + globais, com proveniência por modelo.

    /// <summary>Origem "conexão global do admin" — única sujeita ao gate.</summary>
    public const string ModelSourceGlobal = "global";
    /// <summary>Origem "conexão própria do usuário".</summary>
    public const string ModelSourceUser = "user";
    /// <summary>Origem "chave BYOK do usuário" (sobre URL default ou do admin).</summary>
    public const string ModelSourceByok = "byok";
    /// <summary>Origem "modelo custom do workspace" (ACL própria).</summary>
    public const string ModelSourceWorkspace = "workspace";

    /// <summary>Conexões do usuário (kv próprio) quando a feature está ligada.</summary>
    private async Task<ConnectionsConfig?> UserConnectionsAsync(
        string userId, CancellationToken ct) =>
        await config.GetAsync(
            UserConfigOverlayService.UserConnectionsFlag, false, ct)
            ? await config.GetAsync<ConnectionsConfig?>(
                UserConfigOverlayService.UserConnectionsKey(userId), null, ct)
            : null;

    /// <summary>Mapa de chaves BYOK do usuário (vazio quando a feature está off).</summary>
    private async Task<Dictionary<string, string>> UserByokKeysAsync(
        string userId, CancellationToken ct) =>
        await config.GetAsync(
            UserConfigOverlayService.UserProviderKeysFlag, false, ct)
            ? await config.GetAsync<Dictionary<string, string>?>(
                UserConfigOverlayService.ProviderKeysKey(userId), null, ct) ?? []
            : [];

    /// <summary>A config tem ao menos uma conexão do tipo informado?</summary>
    internal static bool HasConnOfType(ConnectionsConfig? c, string type) => type switch
    {
        ProviderTypes.Ollama => c is { OllamaBaseUrls.Count: > 0 },
        ProviderTypes.OpenAi => c is { OpenAiBaseUrls.Count: > 0 },
        _ => c?.ProvidersOrEmpty.Any(p =>
            string.Equals(p.Type, type, StringComparison.OrdinalIgnoreCase)) == true,
    };

    /// <summary>
    /// Conexões sintéticas BYOK (RF-005): um tipo com chave do usuário e sem
    /// conexão (nem do usuário nem do admin) ganha uma conexão na URL oficial
    /// do provider usando a chave dele.
    /// </summary>
    private static List<ConnectionsConfig> ByokSyntheticConnections(
        ConnectionsConfig global, ConnectionsConfig? userConns,
        Dictionary<string, string> byok)
    {
        var synth = new List<ConnectionsConfig>();
        foreach (var (type, key) in byok)
        {
            if (string.IsNullOrWhiteSpace(key)
                || HasConnOfType(userConns, type)
                || HasConnOfType(global, type))
            {
                continue;
            }
            var baseUrl = ProviderTypes.DefaultBaseUrl(type);
            if (string.IsNullOrEmpty(baseUrl))
            {
                continue;
            }
            synth.Add(type == ProviderTypes.OpenAi
                ? new ConnectionsConfig([], [baseUrl], [key])
                : new ConnectionsConfig(
                    [], [], [],
                    Providers: [new ProviderConnection(type, baseUrl, key)]));
        }
        return synth;
    }

    /// <summary>
    /// Conexões efetivas do usuário para execução (RF-006): conexões próprias
    /// primeiro (vencem o dedup/roteamento), globais com overlay BYOK em
    /// seguida e sintéticas BYOK ao final.
    /// </summary>
    internal async Task<ConnectionsConfig> EffectiveConnectionsAsync(
        string? userId, CancellationToken ct)
    {
        var global = await ApplyUserKeysAsync(
            await config.GetConnectionsAsync(ct), userId, ct);
        if (string.IsNullOrEmpty(userId))
        {
            return global;
        }
        var userConns = await UserConnectionsAsync(userId, ct);
        var byok = await UserByokKeysAsync(userId, ct);
        if (userConns is null && byok.Count == 0)
        {
            return global;
        }
        var synth = ByokSyntheticConnections(global, userConns, byok);
        var synthOpenAi = synth.SelectMany(s => s.OpenAiBaseUrls
            .Select((u, i) => (Url: u, Key: s.OpenAiApiKeys.ElementAtOrDefault(i) ?? "")))
            .ToList();
        var synthTyped = synth.SelectMany(s => s.ProvidersOrEmpty).ToList();
        return new ConnectionsConfig(
            OllamaBaseUrls: (userConns?.OllamaBaseUrls ?? [])
                .Concat(global.OllamaBaseUrls).ToList(),
            OpenAiBaseUrls: (userConns?.OpenAiBaseUrls ?? [])
                .Concat(global.OpenAiBaseUrls)
                .Concat(synthOpenAi.Select(s => s.Url)).ToList(),
            OpenAiApiKeys: (userConns?.OpenAiApiKeys ?? [])
                .Concat(global.OpenAiApiKeys)
                .Concat(synthOpenAi.Select(s => s.Key)).ToList(),
            OllamaNames: MergeNames(userConns?.OllamaNames, global.OllamaNames),
            OpenAiNames: MergeNames(userConns?.OpenAiNames, global.OpenAiNames),
            Providers: (userConns?.ProvidersOrEmpty ?? [])
                .Concat(global.ProvidersOrEmpty).Concat(synthTyped).ToList());
    }

    /// <summary>
    /// Mescla names.
    /// </summary>
    private static IReadOnlyList<string>? MergeNames(
        IReadOnlyList<string>? first, IReadOnlyList<string>? second) =>
        (first is { Count: > 0 } || second is { Count: > 0 })
            ? (first ?? []).Concat(second ?? []).ToList()
            : null;

    /// <summary>
    /// Catálogo efetivo do usuário com proveniência (RF-005): modelos das
    /// conexões do usuário (<c>user</c>), das conexões sintéticas BYOK e dos
    /// tipos cobertos por chave BYOK (<c>byok</c>) e das conexões globais
    /// (<c>global</c>) — dedup por <c>{provider}:{id}</c>, o usuário vence.
    /// </summary>
    /// <param name="userId">Usuário chamador; null = só catálogo global.</param>
    /// <param name="ct">Token de cancelamento.</param>
    public async Task<List<SourcedModel>> ListEffectiveModelsAsync(
        string? userId, CancellationToken ct)
    {
        var global = await config.GetConnectionsAsync(ct);
        ConnectionsConfig? userConns = null;
        Dictionary<string, string> byok = [];
        if (!string.IsNullOrEmpty(userId))
        {
            userConns = await UserConnectionsAsync(userId, ct);
            byok = await UserByokKeysAsync(userId, ct);
        }
        var byokTypes = byok
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
            .Select(kv => kv.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var result = new List<SourcedModel>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(IEnumerable<ModelInfo> models, string source)
        {
            result.AddRange(models
                .Where(m => seen.Add($"{m.Provider}:{m.Id}"))
                .Select(m => new SourcedModel(m, source)));
        }

        if (userConns is not null)
        {
            Add(await FetchAllModelsAsync(userConns, ct), ModelSourceUser);
        }
        foreach (var synth in ByokSyntheticConnections(global, userConns, byok))
        {
            Add(await FetchAllModelsAsync(synth, ct), ModelSourceByok);
        }
        foreach (var m in await FetchAllModelsAsync(global, ct))
        {
            if (!seen.Add($"{m.Provider}:{m.Id}"))
            {
                continue;
            }
            // Chave BYOK sobre conexão do admin: o modelo roda com a chave do
            // usuário → "byok" (fora do gate — SPEC RF-005/Q4).
            var source = byokTypes.Contains(m.Provider)
                && !HasConnOfType(userConns, m.Provider)
                ? ModelSourceByok
                : ModelSourceGlobal;
            result.Add(new SourcedModel(m, source));
        }
        return result;
    }

    /// <summary>Denylist do gate global (<c>ui.models.DisabledModels</c>).</summary>
    public async Task<HashSet<string>> DisabledModelsGateAsync(CancellationToken ct) =>
        new((await config.GetAsync("ui.models", ModelsConfig.Empty, ct))
            .DisabledModels ?? [], StringComparer.OrdinalIgnoreCase);

    /// <summary>O usuário tem fonte própria do provider (conexão própria ou
    /// chave BYOK) — exime o modelo do gate global (RF-005/Q4).</summary>
    private async Task<bool> HasUserSourceAsync(
        string? userId, string provider, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(userId))
        {
            return false;
        }
        if (HasConnOfType(await UserConnectionsAsync(userId, ct), provider))
        {
            return true;
        }
        var byok = await UserByokKeysAsync(userId, ct);
        return byok.TryGetValue(provider, out var key)
            && !string.IsNullOrWhiteSpace(key);
    }

    /// <summary>
    /// Gate de execução (RF-008): true quando o modelo é global e está na
    /// denylist do admin e o usuário não tem fonte própria do provider.
    /// Prefixos <c>arena:</c>/<c>pipeline:</c>/modelos fora do catálogo de
    /// providers não são cobertos — os fluxos próprios decidem.
    /// </summary>
    public async Task<bool> IsModelGateBlockedAsync(
        string model, string? userId, CancellationToken ct)
    {
        var raw = model.StartsWith("arena:", StringComparison.Ordinal)
            ? model["arena:".Length..]
            : model;
        var gate = await DisabledModelsGateAsync(ct);
        if (gate.Count == 0)
        {
            return false;
        }
        var hit = (await ListModelsAsync(ct))
            .FirstOrDefault(m => string.Equals(
                m.Id, raw, StringComparison.OrdinalIgnoreCase));
        return hit is not null
            && gate.Contains($"{hit.Provider}:{hit.Id}")
            && !await HasUserSourceAsync(userId, hit.Provider, ct);
    }

    /// <summary>Lança quando o gate global bloqueia o modelo resolvido.</summary>
    private async Task ThrowIfModelGateBlockedAsync(
        string provider, string model, string? userId, CancellationToken ct)
    {
        var gate = await DisabledModelsGateAsync(ct);
        if (gate.Contains($"{provider}:{model}")
            && !await HasUserSourceAsync(userId, provider, ct))
        {
            throw new ModelDisabledException(provider, model);
        }
    }

    /// <summary>Modelos de UMA conexão, cacheados por fingerprint com as
    /// capabilities reportadas já disponíveis — reusar esse resultado evita
    /// probes adicionais na normalização de execução.</summary>
    private async Task<List<ModelInfo>> ConnModelsAsync(
        string kind, string fingerprint,
        Func<CancellationToken, Task<List<ModelInfo>>> fetch, CancellationToken ct)
    {
        var fp = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{kind}|{fingerprint}")));
        return await cache.GetOrCreateAsync(
            $"provider-conn-models:{fp}",
            async cancel => await fetch(cancel),
            new HybridCacheEntryOptions
            {
                Expiration = ModelsCacheTtl,
                LocalCacheExpiration = ModelsCacheTtl,
            },
            tags: ["providers"],
            cancellationToken: ct);
    }

    private static ModelInfo? MatchModel(IEnumerable<ModelInfo> models, string modelId) =>
        models.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Move índice to front.
    /// </summary>
    private static IReadOnlyList<T> MoveIndexToFront<T>(IReadOnlyList<T> list, int i)
    {
        var copy = list.ToList();
        var item = copy[i];
        copy.RemoveAt(i);
        copy.Insert(0, item);
        return copy;
    }

    /// <summary>
    /// Move índice to front or null.
    /// </summary>
    private static IReadOnlyList<T>? MoveIndexToFrontOrNull<T>(
        IReadOnlyList<T>? list, int i) =>
        list is { Count: > 0 } && i < list.Count ? MoveIndexToFront(list, i) : list;

    /// <summary>
    /// Resolve o provider do modelo e reordena a conexão que o serve para a
    /// frente da lista do tipo — a execução usa exatamente a conexão que
    /// declarou o modelo (conexões do usuário são consultadas primeiro).
    /// </summary>
    private async Task<(string Provider, ConnectionsConfig Connections, IReadOnlyList<string>? Reported)>
        ResolveEffectiveProviderAsync(
            ChatCompletionRequest request, ConnectionsConfig merged, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(request.Connection))
        {
            return (request.Connection, merged, null);
        }
        for (var i = 0; i < merged.OllamaBaseUrls.Count; i++)
        {
            var url = merged.OllamaBaseUrls[i];
            var models = await ConnModelsAsync("ollama", url,
                c => FetchOllamaModelsAsync(url, c), ct);
            if (MatchModel(models, request.Model) is { } model)
            {
                return (ProviderTypes.Ollama, merged with
                {
                    OllamaBaseUrls = MoveIndexToFront(merged.OllamaBaseUrls, i),
                    OllamaNames = MoveIndexToFrontOrNull(merged.OllamaNames, i),
                }, model.Capabilities);
            }
        }
        for (var i = 0; i < merged.OpenAiBaseUrls.Count; i++)
        {
            var url = merged.OpenAiBaseUrls[i];
            var key = merged.OpenAiApiKeys.ElementAtOrDefault(i);
            var models = await ConnModelsAsync("openai", $"{url}|{key}",
                c => FetchOpenAiModelsAsync(url, key, c), ct);
            if (MatchModel(models, request.Model) is { } model)
            {
                return (ProviderTypes.OpenAi, merged with
                {
                    OpenAiBaseUrls = MoveIndexToFront(merged.OpenAiBaseUrls, i),
                    OpenAiApiKeys = MoveIndexToFront(merged.OpenAiApiKeys, i),
                    OpenAiNames = MoveIndexToFrontOrNull(merged.OpenAiNames, i),
                }, model.Capabilities);
            }
        }
        var typed = merged.ProvidersOrEmpty;
        for (var i = 0; i < typed.Count; i++)
        {
            var p = typed[i];
            var models = await ConnModelsAsync(p.Type, $"{p.BaseUrl}|{p.ApiKey}",
                c => FetchTypedModelsAsync(p, c), ct);
            if (MatchModel(models, request.Model) is { } model)
            {
                return (p.Type, merged with
                {
                    Providers = MoveIndexToFront(typed, i),
                }, model.Capabilities);
            }
        }
        return (merged.OpenAiBaseUrls.Count > 0
            ? ProviderTypes.OpenAi : ProviderTypes.Ollama, merged, null);
    }

    /// <summary>Executa uma completion sem streaming e retorna o texto do assistant.</summary>
    /// <param name="request">Requisição de completion (Stream é ignorado).</param>
    /// <param name="userId">Usuário da requisição — resolve chaves BYOK quando habilitadas.</param>
    /// <param name="ct">Token de cancelamento.</param>
    public async Task<string> CompleteAsync(
        ChatCompletionRequest request, string? userId = null, CancellationToken ct = default)
    {
        var (text, _) = await CompleteWithUsageAsync(request, userId, ct);
        return text;
    }

    /// <summary>SPEC-20261229-fusion-dynamic-routing RF-008 (I3): completion
    /// sem streaming preservando o <see cref="ProviderUsage"/> reportado —
    /// chamadas auxiliares da run (compaction, correções estruturadas,
    /// keepalive) passam a ser medidas em vez de custo zero implícito.
    /// Quando o provider não reporta usage, <c>Usage</c> vem null e a
    /// cobertura degrada para desconhecida — nunca zero fabricado.</summary>
    /// <param name="request">Requisição de completion (Stream é ignorado).</param>
    /// <param name="userId">Usuário da requisição — resolve chaves BYOK quando habilitadas.</param>
    /// <param name="ct">Token de cancelamento.</param>
    public async Task<(string Text, ProviderUsage? Usage)> CompleteWithUsageAsync(
        ChatCompletionRequest request, string? userId = null, CancellationToken ct = default)
    {
        var (provider, connections, reported) = await ResolveEffectiveProviderAsync(
            request, await EffectiveConnectionsAsync(userId, ct), ct);
        await ThrowIfModelGateBlockedAsync(provider, request.Model, userId, ct);
        request = ApplyProviderOverlay(request, provider, connections);
        // SPEC-20261103-anthropic-messages-v2 RF-003: userId da run vira
        // metadata.user_id na Messages API (só o builder Anthropic lê).
        request = request with { UserId = userId };
        request = await NormalizeReasoningEffortAsync(request, provider, reported, ct);
        request = await NormalizeStructuredOutputAsync(
            request, provider, reported, connections, ct);

        return provider switch
        {
            ProviderTypes.Ollama => await CompleteOllamaAsync(request, connections, ct),
            ProviderTypes.OpenAi => await CompleteOpenAiAsync(request, connections, ct),
            ProviderTypes.Anthropic => await CompleteAnthropicAsync(request, connections, ct),
            ProviderTypes.Google => await CompleteGoogleAsync(request, connections, ct),
            _ => throw new InvalidOperationException(
                $"Nenhuma conexão configurada atende ao modelo '{request.Model}'."),
        };
    }

    /// <summary>
    /// Transmite uma completion como linhas SSE no formato de chunks da OpenAI.
    /// Roteia para Ollama ou OpenAI conforme o provedor resolvido para o modelo.
    /// </summary>
    /// <param name="request">Requisição de completion enviada pelo cliente.</param>
    /// <param name="userId">Usuário da requisição — resolve chaves BYOK quando habilitadas.</param>
    /// <param name="ct">Token de cancelamento.</param>
    public async IAsyncEnumerable<string> StreamCompletionAsync(
        ChatCompletionRequest request,
        string? userId = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var (provider, connections, reported) = await ResolveEffectiveProviderAsync(
            request, await EffectiveConnectionsAsync(userId, ct), ct);
        await ThrowIfModelGateBlockedAsync(provider, request.Model, userId, ct);

        // Policies admin (SPEC-20261018-policies-admin RF-003): hard-deny
        // por provider (provider.use) e por modelo (model.use) — avaliado
        // antes de qualquer request sair.
        if (policies is not null)
        {
            var deniedProvider = await policies.DenyAsync(PolicyService.ActionProviderUse,
                new[] { provider, $"{provider}/{request.Model}" }, userId, ct)
                ?? await policies.DenyAsync(PolicyService.ActionModelUse,
                    new[] { request.Model, $"{provider}/{request.Model}" }, userId, ct);
            if (deniedProvider is not null)
            {
                throw new InvalidOperationException(
                    PolicyService.DeniedMessage(deniedProvider, request.Model));
            }
        }

        request = ApplyProviderOverlay(request, provider, connections);
        // SPEC-20261103-anthropic-messages-v2 RF-003: userId da run vira
        // metadata.user_id na Messages API (só o builder Anthropic lê).
        request = request with { UserId = userId };
        request = await NormalizeReasoningEffortAsync(request, provider, reported, ct);
        request = await NormalizeStructuredOutputAsync(
            request, provider, reported, connections, ct);
        var lines = provider switch
        {
            ProviderTypes.Ollama => StreamOllamaAsync(request, connections, ct),
            ProviderTypes.OpenAi => StreamOpenAiAsync(request, connections, ct),
            ProviderTypes.Anthropic => StreamAnthropicAsync(request, connections, ct),
            ProviderTypes.Google => StreamGoogleAsync(request, connections, ct),
            _ => throw new InvalidOperationException(
                $"Nenhuma conexão configurada atende ao modelo '{request.Model}'."),
        };

        await foreach (var line in lines.WithCancellation(ct))
        {
            yield return line;
        }
    }

    /// <summary>
    /// Executa uma completion não-streamed que pode retornar tool_calls
    /// (loop de tools). Roteia Ollama/OpenAI e normaliza as chamadas.
    /// </summary>
    /// <param name="request">Requisição com Tools preenchidas.</param>
    /// <param name="userId">Usuário da requisição — resolve chaves BYOK quando habilitadas.</param>
    /// <param name="ct">Token de cancelamento.</param>
    public async Task<ProviderCompletion> CompleteWithToolsAsync(
        ChatCompletionRequest request, string? userId = null, CancellationToken ct = default)
    {
        var (provider, connections, reported) = await ResolveEffectiveProviderAsync(
            request, await EffectiveConnectionsAsync(userId, ct), ct);
        await ThrowIfModelGateBlockedAsync(provider, request.Model, userId, ct);
        request = ApplyProviderOverlay(request, provider, connections);
        // SPEC-20261103-anthropic-messages-v2 RF-003: userId da run vira
        // metadata.user_id na Messages API (só o builder Anthropic lê).
        request = request with { UserId = userId };
        request = await NormalizeReasoningEffortAsync(request, provider, reported, ct);
        request = await NormalizeStructuredOutputAsync(
            request, provider, reported, connections, ct);
        var payload = BuildPayload(request, stream: false, provider);
        JsonNode? json;
        bool openAi = provider == ProviderTypes.OpenAi;

        if (provider is ProviderTypes.Anthropic)
        {
            return await CompleteAnthropicWithToolsAsync(request, connections, ct);
        }

        if (provider is ProviderTypes.Google)
        {
            return await CompleteGoogleWithToolsAsync(request, connections, ct);
        }

        if (openAi)
        {
            var (index, baseUrl) = FirstOpenAiConnection(connections);
            using var httpRequest = new HttpRequestMessage(
                HttpMethod.Post, $"{TrimSlash(baseUrl)}/chat/completions")
            {
                Content = new StringContent(
                    payload.ToJsonString(), Encoding.UTF8, JsonMediaType),
            };
            var apiKey = connections.OpenAiApiKeys.ElementAtOrDefault(index);
            if (!string.IsNullOrEmpty(apiKey))
            {
                httpRequest.Headers.Authorization =
                    new AuthenticationHeaderValue(BearerScheme, apiKey);
            }
            ApplyExtraHeaders(httpRequest, request);
            using var response = await httpClientFactory.CreateClient()
                .SendAsync(httpRequest, ct);
            await EnsureSuccessOrProviderErrorAsync(response, ct);
            json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        }
        else
        {
            var baseUrl = FirstBaseUrl(connections)
                ?? throw new InvalidOperationException(NoOllamaUrlMessage);
            using var httpRequest = new HttpRequestMessage(
                HttpMethod.Post, $"{TrimSlash(baseUrl)}/api/chat")
            {
                Content = new StringContent(
                    payload.ToJsonString(), Encoding.UTF8, JsonMediaType),
            };
            ApplyExtraHeaders(httpRequest, request);
            using var response = await httpClientFactory.CreateClient()
                .SendAsync(httpRequest, ct);
            await EnsureSuccessOrProviderErrorAsync(response, ct);
            json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        }

        return ParseCompletionMessage(json, openAi);
    }

    /// <summary>
    /// Extrai o texto de raciocínio de um <c>delta</c>/<c>message</c>
    /// OpenAI-compatível: <c>reasoning_content</c> (deepseek/qwen),
    /// <c>reasoning</c> (openrouter/gpt-oss) ou
    /// <c>reasoning_details[].text</c> (openrouter detalhado).
    /// </summary>
    private static string? ExtractOpenAiReasoning(JsonNode? node)
    {
        if (Str(Prop(node, "reasoning_content")) is { Length: > 0 } s)
        {
            return s;
        }
        if (Str(Prop(node, ReasoningKey)) is { Length: > 0 } r)
        {
            return r;
        }
        if (Prop(node, "reasoning_details") is JsonArray details)
        {
            var joined = string.Concat(details.Select(d => Str(Prop(d, TextKey))));
            return joined.Length > 0 ? joined : null;
        }
        return null;
    }

    /// <summary>
    /// Acesso defensivo a propriedade de nó: providers/gateways devolvem
    /// String/Number onde o schema espera Object — o indexer cru lançava
    /// <see cref="InvalidOperationException"/> e derrubava a run inteira
    /// (SPEC-20261019-gemini-response-shape). Não-objeto → null.
    /// </summary>
    private static JsonNode? Prop(JsonNode? node, string name) =>
        node is JsonObject obj ? obj[name] : null;

    /// <summary>Leitura defensiva de string — só JsonValue realmente textual.</summary>
    private static string? Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Leitura defensiva de inteiro — só JsonValue realmente numérico.</summary>
    private static int? IntNum(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    /// <summary>
    /// <c>{"error": ...}</c> no meio de um stream SSE: monta
    /// <see cref="ProviderHttpException"/> classificável pela retry
    /// policy — rate/quota → 429, janela de contexto → 400 (o detector de
    /// overflow lê o corpo), demais → 502 transitório. O nó de erro pode
    /// ser string solta ou objeto <c>{message, type}</c>.
    /// </summary>
    private static ProviderHttpException MidStreamProviderError(JsonNode errorNode)
    {
        var message = Str(errorNode) ?? Str(Prop(errorNode, MessageKey))
            ?? "erro de provider não identificado";
        var snippet = errorNode.ToJsonString();
        if (snippet.Length > ProviderHttpException.MaxBodyChars)
        {
            snippet = snippet[..ProviderHttpException.MaxBodyChars];
        }
        var status = HttpStatusCode.BadGateway;
        if (message.Contains("rate", StringComparison.OrdinalIgnoreCase)
            || message.Contains("quota", StringComparison.OrdinalIgnoreCase)
            || message.Contains("exhaust", StringComparison.OrdinalIgnoreCase))
        {
            status = HttpStatusCode.TooManyRequests;
        }
        else if (message.Contains("context", StringComparison.OrdinalIgnoreCase)
            || message.Contains("token", StringComparison.OrdinalIgnoreCase)
            || message.Contains("length", StringComparison.OrdinalIgnoreCase)
            || message.Contains("too long", StringComparison.OrdinalIgnoreCase))
        {
            status = HttpStatusCode.BadRequest;
        }
        return new ProviderHttpException(status, null, snippet, midStream: true);
    }

    /// <summary>
    /// Texto de um campo que pode chegar como string OU como array de
    /// parts <c>[{type:"text",text:"..."}]</c> (shape multimodal que
    /// gateways devolvem no lugar do content plano).
    /// </summary>
    private static string CoerceText(JsonNode? node) =>
        Str(node) ?? (node is JsonArray parts
            ? string.Concat(parts.Select(p => Str(Prop(p, TextKey))))
            : string.Empty);

    /// <summary>Normaliza <c>choices[0].message</c> (OpenAI) ou <c>message</c> (Ollama).</summary>
    private ProviderCompletion ParseCompletionMessage(JsonNode? json, bool openAi)
    {
        // Resposta buffered com {"error":...} (gateway devolve 200 + corpo
        // de erro): classifica como erro de provider em vez de completion
        // vazia silenciosa.
        if (Prop(json, ErrorKey) is { } bufferedError)
        {
            throw MidStreamProviderError(bufferedError);
        }
        // Fake-200 camada-1 (SPEC-20261118-masked-provider-failure):
        // envelope sem `error` próprio mas com message/detail top-level
        // carregando marcador de esgotamento de créditos.
        if (MaskedProviderError.EnvelopeText(json) is { } envText
            && MaskedProviderError.MatchesEnvelope(envText))
        {
            throw MaskedProviderError.As402(envText, midStream: false);
        }
        var firstChoice = Prop(json, ChoicesKey) is JsonArray { Count: > 0 } arr ? arr[0] : null;
        var message = openAi ? Prop(firstChoice, MessageKey) : Prop(json, MessageKey);
        var (content, reasoning, dsmlCalls) = ExtractDsmlFields(message, openAi);
        var calls = new List<ProviderToolCall>();
        var callsNode = Prop(message, ToolCallsKey) as JsonArray;
        var callsJson = callsNode?.ToJsonString() ?? "[]";
        if (callsNode is not null)
        {
            foreach (var call in callsNode)
            {
                var function = Prop(call, FunctionKey);
                var name = Str(Prop(function, "name"));
                if (name is null)
                {
                    continue;
                }
                var args = Prop(function, ArgumentsKey);
                var argsJson = Str(args) ?? args?.ToJsonString() ?? "{}";
                calls.Add(new ProviderToolCall(
                    Str(Prop(call, "id")) ?? Guid.NewGuid().ToString("N"),
                    name, argsJson));
            }
        }
        if (dsmlCalls.Count > 0)
        {
            calls.AddRange(dsmlCalls);
            // Echo no formato OpenAI: o callsJson precisa incluir as calls
            // sintetizadas para o modelo ver na próxima rodada.
            callsJson = SerializeToolCallsEcho(calls);
        }

        var usage = ParseUsage(json, openAi);
        // Fake-200 camada-2: o aviso de billing É o content do assistant
        // (Pollinations/OmniRoute-style). O gate em completion_tokens
        // ausente/≤0 mantém o contrato anti-falso-positivo — prosa real
        // sempre carrega uso. Aviso FORTE (crédito+ação de billing) numa
        // resposta curta vence o usage: gateway reporta tokens até no
        // "sem créditos" (chat 9ead0a1f).
        if (content.Length > 0
            && MaskedProviderError.MatchesContent(content)
            && ((usage?.CompletionTokens ?? 0) <= 0
                || (content.Length <= MaskedProviderError.NoticeSizedMaxChars
                    && MaskedProviderError.MatchesStrongNotice(content))))
        {
            throw MaskedProviderError.As402(content, midStream: false);
        }

        return new ProviderCompletion(content, calls, callsJson, reasoning,
            usage,
            FinishReason: Str(Prop(firstChoice, "finish_reason")));
    }

    /// <summary>
    /// Extrai o uso de tokens da resposta (RF-004 SPEC-20261016-agent-
    /// steps-usage): OpenAI <c>usage.{prompt_tokens,completion_tokens,
    /// completion_tokens_details.reasoning_tokens}</c>; Ollama
    /// <c>{prompt_eval_count,eval_count}</c> (buffered ou linha
    /// <c>done:true</c> do NDJSON). Ausente → null (nunca estima).
    /// </summary>
    internal static ProviderUsage? ParseUsage(JsonNode? root, bool openAi)
    {
        if (openAi)
        {
            var u = Prop(root, UsageKey);
            if (IntNum(Prop(u, "prompt_tokens")) is not { } prompt)
            {
                return null;
            }
            var completion = IntNum(Prop(u, "completion_tokens")) ?? 0;
            var reasoning = IntNum(Prop(
                Prop(u, "completion_tokens_details"), "reasoning_tokens"));
            var (bi, bo) = BillableUsageNormalizer.OpenAiShaped(
                new ProviderUsage(prompt, completion, reasoning));
            return new ProviderUsage(prompt, completion, reasoning,
                BillableInputTokens: bi, BillableOutputTokens: bo);
        }

        var promptEval = IntNum(Prop(root, "prompt_eval_count"));
        var eval = IntNum(Prop(root, "eval_count"));
        return promptEval is null && eval is null
            ? null
            : new ProviderUsage(promptEval ?? 0, eval ?? 0,
                BillableInputTokens: promptEval ?? 0,
                BillableOutputTokens: eval ?? 0);
    }

    /// <summary>Limpa markup DSML (DeepSeek) e tags de raciocínio inline /
    /// special tokens de content/reasoning de uma message OpenAI-compatível
    /// e devolve as calls extraídas.</summary>
    private (string Content, string? Reasoning, List<ProviderToolCall> DsmlCalls)
        ExtractDsmlFields(JsonNode? message, bool openAi)
    {
        var (content, dsmlCalls) = DsmlToolCallFilter.Extract(
            CoerceText(Prop(message, ContentKey)));
        var rawReasoning = openAi
            ? ExtractOpenAiReasoning(message)
            : Str(Prop(message, ThinkingKey));
        if (rawReasoning is not null)
        {
            var (clean, moreCalls) = DsmlToolCallFilter.Extract(rawReasoning);
            rawReasoning = clean.Length > 0 ? clean : null;
            dsmlCalls.AddRange(moreCalls);
        }
        // Tags de raciocínio inline (<think>…, <|channel>…) e special
        // tokens <|…|>: o interno vai ao canal reasoning, os marcadores
        // somem do content (paridade upstream tag_output_handler).
        var (cleanContent, lifted) = ReasoningMarkupFilter.Extract(content);
        content = cleanContent;
        if (rawReasoning is not null)
        {
            var (cleanReasoning, _) = ReasoningMarkupFilter.Extract(
                rawReasoning, keepInnerText: true);
            rawReasoning = cleanReasoning.Length > 0 ? cleanReasoning : null;
        }
        if (lifted.Length > 0)
        {
            rawReasoning = (rawReasoning ?? string.Empty) + lifted;
        }
        if (dsmlCalls.Count > 0)
        {
            var names = string.Join(", ", dsmlCalls.Select(c => c.Name).Distinct());
            LogDsmlBufferedExtraction(logger, dsmlCalls.Count, names);
        }
        return (content, rawReasoning, dsmlCalls);
    }

    /// <summary>Serializa calls no shape <c>tool_calls</c> OpenAI (echo p/
    /// o modelo ver as chamadas na próxima rodada).</summary>
    private static string SerializeToolCallsEcho(IEnumerable<ProviderToolCall> calls) =>
        JsonSerializer.Serialize(calls.Select(c => new
        {
            id = c.Id,
            type = FunctionKey,
            function = new { name = c.Name, arguments = c.ArgumentsJson },
        }));

    /// <summary>
    /// Variante streamed de <see cref="CompleteWithToolsAsync"/>: emite os
    /// pedaços de texto via <paramref name="onDelta"/> conforme chegam e
    /// acumula os fragmentos de <c>tool_calls</c> (OpenAI manda name/id uma
    /// vez e arguments em pedaços por <c>index</c>; Ollama manda o array
    /// completo na mensagem final). Retorna null quando a requisição falha
    /// antes de produzir saída — sinal para o chamador cair na variante
    /// buffered (alguns endpoints OpenAI-compatíveis rejeitam stream+tools).
    /// </summary>
    /// <param name="request">Requisição com Tools preenchidas (ou null para o round final).</param>
    /// <param name="onDelta">Callback por pedaço de texto (pode ser null — vira buffered).</param>
    /// <param name="onReasoning">Callback por pedaço de raciocínio/thinking
    /// (reasoning_content, thinking_delta, thought:true, message.thinking).
    /// Canal separado do conteúdo — a UI mostra colapsado e nada é
    /// persistido na mensagem (SPEC-20261015-chat-thinking-stream).</param>
    /// <param name="userId">Usuário da requisição — resolve chaves BYOK quando habilitadas.</param>
    /// <param name="ct">Token de cancelamento.</param>
    public async Task<ProviderCompletion?> CompleteWithToolsStreamingAsync(
        ChatCompletionRequest request,
        Func<string, CancellationToken, Task>? onDelta,
        Func<string, CancellationToken, Task>? onReasoning = null,
        string? userId = null,
        CancellationToken ct = default)
    {
        var (provider, connections, reported) = await ResolveEffectiveProviderAsync(
            request, await EffectiveConnectionsAsync(userId, ct), ct);
        await ThrowIfModelGateBlockedAsync(provider, request.Model, userId, ct);
        request = ApplyProviderOverlay(request, provider, connections);
        // SPEC-20261103-anthropic-messages-v2 RF-003: userId da run vira
        // metadata.user_id na Messages API (só o builder Anthropic lê).
        request = request with { UserId = userId };
        request = await NormalizeReasoningEffortAsync(request, provider, reported, ct);
        request = await NormalizeStructuredOutputAsync(
            request, provider, reported, connections, ct);
        var payload = BuildPayload(request, stream: true, provider);

        try
        {
            return provider switch
            {
                ProviderTypes.OpenAi => await StreamOpenAiToolsAsync(request, connections, payload, onDelta, onReasoning, ct),
                ProviderTypes.Anthropic => await StreamAnthropicToolsAsync(request, connections, onDelta, onReasoning, ct),
                ProviderTypes.Google => await StreamGoogleToolsAsync(request, connections, onDelta, onReasoning, ct),
                _ => await StreamOllamaToolsAsync(request, connections, payload, onDelta, onReasoning, ct),
            };
        }
        catch (ProviderHttpException ex) when (!ex.MidStream)
        {
            // Erro da RESPOSTA inicial (não-2xx): a tentativa streamed é só
            // um probe — devolve null e a reposição buffered refaz o pedido;
            // o erro da reposição é quem a retry policy classifica (1 retry
            // por round, contabilidade que os testes de resiliência travam).
            return null;
        }
        catch (Exception ex) when ((ex is HttpRequestException and not ProviderHttpException)
            || ex is IOException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // Falha de transporte/setup antes da resposta — o chamador
            // refaz a rodada buffered. Erros mid-stream chegam aqui também
            // (timeout do HttpClient com o ct da run íntegro conta como
            // stream morto; cancelamento do usuário propaga): o texto já
            // emitido vira mensagem assistant parcial e a reposição pede
            // continuação (RF-006) em vez de recomeçar.
            // ProviderHttpException mid-stream NÃO entra em nenhum dos dois
            // catches: {"error":...} dentro do SSE sobe para a retry policy
            // classificar — engoli-lo re-pediria sem backoff e a reposição
            // buffered quebraria no parse do corpo SSE
            // (SPEC-20261019-gemini-response-shape RF-003).
            return null;
        }
    }

    /// <summary>
    /// Round streamed OpenAI: lê linhas <c>data:</c>, emite deltas de
    /// <c>content</c> e monta os tool_calls fragmentados por
    /// <c>index</c>. <c>ToolCallsJson</c> reproduz o formato upstream
    /// (<c>arguments</c> como string) para o echo na próxima mensagem.
    /// </summary>
    private async Task<ProviderCompletion> StreamOpenAiToolsAsync(
        ChatCompletionRequest request,
        ConnectionsConfig connections,
        JsonObject payload,
        Func<string, CancellationToken, Task>? onDelta,
        Func<string, CancellationToken, Task>? onReasoning,
        CancellationToken ct)
    {
        using var httpRequest = BuildOpenAiRequest(request, connections, payload);

        using var response = await SendProviderAsync(
            httpRequest, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessOrProviderErrorAsync(response, ct);

        if (!string.Equals(response.Content.Headers.ContentType?.MediaType,
                "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            return await ReadBufferedOpenAiResponseAsync(
                response, onDelta, onReasoning, ct);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        var content = new StringBuilder();
        var callBuffers = new SortedDictionary<int, OpenAiToolCallBuffer>();
        // Saneamento do texto do provider: DSML (tool calls markup →
        // ProviderToolCall) + tags de raciocínio inline / special tokens
        // <|…|> — markup nunca vaza na UI nem no content persistido.
        var dsmlContent = new DeltaFilterChain();
        var dsmlReasoning = new DeltaFilterChain(forReasoning: true);
        var diag = new OpenAiStreamDiag();
        // Fake-200 streaming (SPEC-20261118-masked-provider-failure,
        // OmniRoute #20528): o aviso de billing chega como content do
        // assistant — deltas ficam retidos até o prefixo passar de
        // 512 chars ou sinal de conteúdo real aparecer (usage>0,
        // tool_calls, reasoning). No fim, pattern + sem usage → 402.
        var maskedGate = new MaskedNoticeGate();
        Func<string, CancellationToken, Task>? gatedDelta = onDelta is null
            ? null
            : (piece, t) => maskedGate.EmitAsync(piece, onDelta, t);

        try
        {
            while (await ReadLineWithIdleAsync(reader, ct) is { } line)
            {
                if (!line.StartsWith(SseDataPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                var data = line[SseDataPrefix.Length..].Trim();
                if (data == "[DONE]")
                {
                    break;
                }

                JsonNode? node;
                try
                {
                    node = JsonNode.Parse(data);
                }
                catch (JsonException)
                {
                    continue;
                }
                diag.Chunks++;
                diag.SawDsmlMarker |= data.Contains("DSML", StringComparison.Ordinal);
                // Chunk fora de objeto — heartbeat serializado como escalar
                // ("keepalive", 42, true): nada a extrair, e o indexer cru era
                // o que derrubava a run com 'Object' esperado vs 'String'
                // (SPEC-20261019-gemini-response-shape RF-002).
                if (node is not JsonObject obj)
                {
                    diag.NonObjectChunks++;
                    continue;
                }

                await ProcessOpenAiChunkAsync(
                    obj,
                    new OpenAiStreamCtx(diag, content, callBuffers,
                        dsmlContent, dsmlReasoning, gatedDelta, onReasoning),
                    ct);
                await maskedGate.ReleaseIfRealAsync(diag, callBuffers.Count, onDelta, ct);
            }
        }
        catch
        {
            // Stream morreu no meio (transporte/chunk de erro): o que o
            // portão reteve é conteúdo parcial REAL — o aviso mascarado
            // só é julgado num fim de stream limpo. Entrega o buffer
            // antes de propagar, senão os deltas emitidos se perdem.
            await maskedGate.FlushAsync(onDelta, CancellationToken.None);
            throw;
        }

        var streamed = await FinalizeOpenAiStreamAsync(
            new OpenAiStreamCtx(diag, content, callBuffers,
                dsmlContent, dsmlReasoning, gatedDelta, onReasoning),
            ct);
        // Veredito final: aviso de billing sem usage reportado → 402 antes
        // de qualquer delta sair; caso contrário libera o buffer retido.
        await maskedGate.FinalizeAsync(diag, content.ToString(), onDelta, ct);
        return streamed;
    }

    /// <summary>
    /// Constrói open IA solicitação.
    /// </summary>
    private HttpRequestMessage BuildOpenAiRequest(
        ChatCompletionRequest request,
        ConnectionsConfig connections,
        JsonObject payload)
    {
        var (index, baseUrl) = FirstOpenAiConnection(connections);
        var httpRequest = new HttpRequestMessage(
            HttpMethod.Post, $"{TrimSlash(baseUrl)}/chat/completions")
        {
            Content = new StringContent(
                payload.ToJsonString(), Encoding.UTF8, JsonMediaType),
        };
        var apiKey = connections.OpenAiApiKeys.ElementAtOrDefault(index);
        if (!string.IsNullOrEmpty(apiKey))
        {
            httpRequest.Headers.Authorization =
                new AuthenticationHeaderValue(BearerScheme, apiKey);
        }
        ApplyExtraHeaders(httpRequest, request);
        return httpRequest;
    }

    /// <summary>Endpoint ignorou <c>stream:true</c> (compat/proxy) e devolveu a
    /// completion de uma vez — parseia buffered e entrega o texto num delta só,
    /// mantendo a semântica do método.</summary>
    private async Task<ProviderCompletion> ReadBufferedOpenAiResponseAsync(
        HttpResponseMessage response,
        Func<string, CancellationToken, Task>? onDelta,
        Func<string, CancellationToken, Task>? onReasoning,
        CancellationToken ct)
    {
        var buffered = ParseCompletionMessage(
            JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)), openAi: true);
        if (buffered.Content.Length > 0 && onDelta is not null)
        {
            await onDelta(buffered.Content, ct);
        }
        if (!string.IsNullOrEmpty(buffered.Reasoning) && onReasoning is not null)
        {
            await onReasoning(buffered.Reasoning, ct);
        }
        return buffered;
    }

    /// <summary>
    /// Processa um chunk SSE do stream OpenAI: content, reasoning e
    /// tool_calls fragmentadas por <c>index</c>.
    /// </summary>
    private static async Task ProcessOpenAiChunkAsync(
        JsonObject node, OpenAiStreamCtx ctx, CancellationToken ct)
    {
        var (diag, content, callBuffers, dsmlContent, dsmlReasoning,
            onDelta, onReasoning) = ctx;
        // {"error": ...} mid-stream: erro honesto de provider que a
        // retry policy classifica — antes era engolido em silêncio.
        if (Prop(node, ErrorKey) is { } errorNode)
        {
            throw MidStreamProviderError(errorNode);
        }

        // Gateways como o OmniRoute roteiam o alias pedido para backends
        // diferentes por request — registrar o modelo real que respondeu
        // explica diferenças de comportamento (tool calling, tetos).
        // Chunks de heartbeat chegam com model="keepalive": ignorar.
        if (diag.UpstreamModel is null
            && Str(Prop(node, ModelKey)) is { } m
            && m != "keepalive")
        {
            diag.UpstreamModel = m;
        }

        var choice = Prop(node, ChoicesKey) is JsonArray { Count: > 0 } arr ? arr[0] : null;
        var delta = Prop(choice, DeltaKey);
        if (Str(Prop(choice, "finish_reason")) is { Length: > 0 } fr)
        {
            diag.FinishReason = fr;
        }
        // Chunk final com stream_options.include_usage traz usage
        // sem choices (SPEC-20261016-agent-steps-usage RF-004).
        if (Prop(node, UsageKey) is not null)
        {
            diag.StreamUsage = ParseUsage(node, openAi: true);
        }

        await EmitContentDeltaAsync(
            delta, content, dsmlContent, onDelta, onReasoning, ct);
        await EmitReasoningDeltaAsync(delta, diag, dsmlReasoning, onReasoning, ct);
        AccumulateOpenAiToolCalls(delta, diag, callBuffers);
        ObservePartialToolCalls(diag, callBuffers);
    }

    /// <summary>Observa buffers parciais de tool calls sem executar nem mutar;
    /// só vetos inequívocos são retidos como intervenção estruturada.</summary>
    private static void ObservePartialToolCalls(
        OpenAiStreamDiag diag,
        SortedDictionary<int, OpenAiToolCallBuffer> callBuffers)
    {
        foreach (var buffer in callBuffers.Values)
        {
            if (buffer.Name is null)
            {
                continue;
            }
            var decision = StreamInterventionRuleService.ObservePartial(
                buffer.Name, buffer.Args.ToString());
            if (decision.Action != StreamInterventionAction.Veto)
            {
                continue;
            }
            var key = buffer.Name + "\n" + decision.Code;
            diag.Interventions.TryAdd(key, decision);
        }
    }

    /// <summary>content chega string ou array de parts (<c>CoerceText</c>); um
    /// delta escalar solto — gateway que não estrutura o objeto — vale como o
    /// próprio texto. Raciocínio extraído de tags inline
    /// (<c>&lt;think&gt;</c>…, <c>&lt;|channel&gt;</c>…) dentro do content sai
    /// pelo canal próprio.</summary>
    private static async Task EmitContentDeltaAsync(
        JsonNode? delta,
        StringBuilder content,
        DeltaFilterChain dsmlContent,
        Func<string, CancellationToken, Task>? onDelta,
        Func<string, CancellationToken, Task>? onReasoning,
        CancellationToken ct)
    {
        var piece = CoerceText(Prop(delta, ContentKey));
        if (piece.Length == 0 && delta is JsonValue)
        {
            piece = Str(delta) ?? string.Empty;
        }
        if (string.IsNullOrEmpty(piece))
        {
            return;
        }
        var visible = dsmlContent.Feed(piece);
        if (visible.Length > 0)
        {
            content.Append(visible);
            if (onDelta is not null)
            {
                await onDelta(visible, ct);
            }
        }
        if (onReasoning is not null
            && dsmlContent.Markup.TakeReasoning() is { Length: > 0 } lifted)
        {
            await onReasoning(lifted, ct);
        }
    }

    /// <summary>Reasoning/thinking de gateways OpenAI-compatíveis (deepseek,
    /// openrouter, OmniRoute): <c>reasoning_content</c> | <c>reasoning</c> |
    /// <c>reasoning_details[].text</c> — canal separado do content.</summary>
    private static async Task EmitReasoningDeltaAsync(
        JsonNode? delta,
        OpenAiStreamDiag diag,
        DeltaFilterChain dsmlReasoning,
        Func<string, CancellationToken, Task>? onReasoning,
        CancellationToken ct)
    {
        if (ExtractOpenAiReasoning(delta) is not { Length: > 0 } thought)
        {
            return;
        }
        diag.ReasoningChars += thought.Length;
        if (onReasoning is not null
            && dsmlReasoning.Feed(thought) is { Length: > 0 } clean)
        {
            await onReasoning(clean, ct);
        }
    }

    /// <summary>Acumula parts de <c>tool_calls</c> nos buffers por index.
    /// Gateway emitiu tool_calls fora do shape OpenAI (objeto solto, string
    /// etc.) — contar em vez de engolir em silêncio.</summary>
    private static void AccumulateOpenAiToolCalls(
        JsonNode? delta,
        OpenAiStreamDiag diag,
        SortedDictionary<int, OpenAiToolCallBuffer> callBuffers)
    {
        var callsNode = Prop(delta, ToolCallsKey);
        if (callsNode is not JsonArray callParts)
        {
            if (callsNode is not null)
            {
                diag.NonArrayToolCalls++;
            }
            return;
        }
        diag.ToolCallParts += callParts.Count;
        AccumulateOpenAiToolCallParts(callParts, callBuffers);
    }

    /// <summary>
    /// Acumula as partes fragmentadas de <c>tool_calls</c> por
    /// <c>index</c> — arguments chega como string solta; alguns gateways
    /// mandam o objeto já montado (serializa em vez de quebrar).
    /// </summary>
    private static void AccumulateOpenAiToolCallParts(
        JsonArray callParts,
        SortedDictionary<int, OpenAiToolCallBuffer> callBuffers)
    {
        foreach (var part in callParts)
        {
            var position = IntNum(Prop(part, IndexKey)) ?? callBuffers.Count;
            if (!callBuffers.TryGetValue(position, out var buffer))
            {
                buffer = new OpenAiToolCallBuffer();
                callBuffers[position] = buffer;
            }
            buffer.Id = Str(Prop(part, "id")) ?? buffer.Id;
            var function = Prop(part, FunctionKey);
            var name = Str(Prop(function, "name"));
            if (name is not null)
            {
                buffer.Name = name;
            }
            var argsNode = Prop(function, ArgumentsKey);
            if (Str(argsNode) is { } args)
            {
                buffer.Args.Append(args);
            }
            else if (argsNode is not null)
            {
                buffer.Args.Append(argsNode.ToJsonString());
            }
        }
    }

    /// <summary>
    /// Fecha o round streamed: flush dos filtros DSML, montagem das
    /// tool calls, observabilidade (trace opt-in + warning de round
    /// vazio) e o <see cref="ProviderCompletion"/> final.
    /// </summary>
    private async Task<ProviderCompletion> FinalizeOpenAiStreamAsync(
        OpenAiStreamCtx ctx, CancellationToken ct)
    {
        var (diag, content, callBuffers, dsmlContent, dsmlReasoning,
            onDelta, onReasoning) = ctx;
        // [DONE]: solta o que os filtros seguraram (texto normal segue;
        // markup truncado já entregou os invokes completos que couberam).
        var tailContent = dsmlContent.Flush();
        if (tailContent.Length > 0)
        {
            content.Append(tailContent);
            if (onDelta is not null)
            {
                await onDelta(tailContent, ct);
            }
        }
        var tailReasoning = dsmlReasoning.Flush() + dsmlContent.Markup.TakeReasoning();
        if (tailReasoning.Length > 0 && onReasoning is not null)
        {
            await onReasoning(tailReasoning, ct);
        }

        var calls = callBuffers.Values
            .Where(b => b.Name is not null)
            .Select(b => new ProviderToolCall(
                b.Id ?? Guid.NewGuid().ToString("N"),
                b.Name!,
                b.Args.Length > 0 ? b.Args.ToString() : "{}"))
            .ToList();
        calls.AddRange(dsmlContent.Calls);
        calls.AddRange(dsmlReasoning.Calls);
        if (dsmlContent.Calls.Count + dsmlReasoning.Calls.Count is > 0 and var dsmlCount)
        {
            var names = string.Join(", ", dsmlContent.Calls.Concat(dsmlReasoning.Calls)
                .Select(c => c.Name).Distinct());
            LogDsmlStreamExtraction(logger, dsmlCount, names);
        }

        // Observabilidade do round: o trace por-chunk é opt-in; o "round
        // vazio" (sem content e sem calls — a run morre em silêncio na UI)
        // sempre loga, junto dos sinais que explicam a causa.
        if (diag.TraceUpstream)
        {
            logger.LogInformation(
                "Upstream stream: model={UpstreamModel}, {Chunks} chunks, "
                + "{ToolCallParts} tool_call part(s), "
                + "{NonArrayToolCalls} tool_calls fora de array, "
                + "{NonObjectChunks} chunks escalares, finish_reason={FinishReason}, "
                + "dsmlMarker={DsmlSeen}, content={ContentChars} chars, reasoning={ReasoningChars} chars.",
                diag.UpstreamModel ?? NonePlaceholder, diag.Chunks, diag.ToolCallParts, diag.NonArrayToolCalls,
                diag.NonObjectChunks, diag.FinishReason ?? NonePlaceholder, diag.SawDsmlMarker,
                content.Length, diag.ReasoningChars);
        }
        if (calls.Count == 0 && content.Length == 0)
        {
            LogStreamedRoundEmpty(
                logger, diag.UpstreamModel ?? NonePlaceholder, diag.Chunks, diag.ReasoningChars,
                diag.FinishReason ?? NonePlaceholder, diag.SawDsmlMarker, diag.ToolCallParts,
                diag.NonArrayToolCalls, diag.NonObjectChunks);
        }
        else if (diag.NonArrayToolCalls > 0)
        {
            LogNonArrayToolCallsIgnored(logger, diag.NonArrayToolCalls);
        }

        var callsJson = SerializeToolCallsEcho(calls);
        return new ProviderCompletion(
            content.ToString(), calls, callsJson, Usage: diag.StreamUsage,
            FinishReason: diag.FinishReason,
            StreamInterventions: diag.Interventions.Values.ToArray());
    }

    /// <summary>
    /// Portão de "fake 200" no stream (SPEC-20261118-masked-provider-
    /// failure, espelhando o peek #20528 do OmniRoute): segura os deltas
    /// de content até o prefixo passar de
    /// <see cref="MaskedProviderError.StreamNoticeMaxChars"/> ou sinal de
    /// geração real aparecer (completion_tokens>0, tool_call, reasoning).
    /// Se o stream termina dentro da janela com o aviso de billing e sem
    /// usage, lança 402 antes de liberar qualquer delta — a cadeia
    /// adaptive/pool avança para o próximo modelo.
    /// </summary>
    private sealed class MaskedNoticeGate
    {
        private readonly StringBuilder _prefix = new();
        private readonly List<string> _held = [];
        private bool _released;

        /// <summary>Delta de content: retido enquanto o veredito está
        /// pendente, encaminhado direto depois da liberação.</summary>
        public async Task EmitAsync(string piece,
            Func<string, CancellationToken, Task> onDelta, CancellationToken ct)
        {
            if (_released)
            {
                await onDelta(piece, ct);
                return;
            }
            _held.Add(piece);
            if (_prefix.Length < MaskedProviderError.StreamNoticeMaxChars)
            {
                _prefix.Append(piece);
            }
        }

        /// <summary>Fim de chunk: libera o buffer assim que conteúdo real
        /// é certo — o aviso mascarado nunca carrega usage, tool_calls
        /// nem reasoning, e prosa genuína passa do teto do prefixo.</summary>
        public async Task ReleaseIfRealAsync(
            OpenAiStreamDiag diag, int toolCallBuffers,
            Func<string, CancellationToken, Task>? onDelta,
            CancellationToken ct)
        {
            if (_released)
            {
                return;
            }
            // usage>0 não libera quando o prefixo já é aviso de billing
            // FORTE — gateway como o Pollinations reporta tokens até no
            // aviso de "sem créditos".
            var suspect = _prefix.Length > 0
                && MaskedProviderError.MatchesStrongNotice(_prefix.ToString());
            if (toolCallBuffers > 0
                || diag.ReasoningChars > 0
                || _prefix.Length >= MaskedProviderError.StreamNoticeMaxChars
                || (diag.StreamUsage?.CompletionTokens > 0 && !suspect))
            {
                await FlushAsync(onDelta, ct);
            }
        }

        /// <summary>Veredito de fim de stream: marcador de billing sem
        /// uso reportado = falha mascarada — 402 antes de liberar nada;
        /// qualquer outro conteúdo libera o buffer como estava. O
        /// <paramref name="accumulatedContent"/> cobre o caso sem
        /// callback de delta (o content do StringBuilder acumula igual).</summary>
        public async Task FinalizeAsync(
            OpenAiStreamDiag diag, string accumulatedContent,
            Func<string, CancellationToken, Task>? onDelta,
            CancellationToken ct)
        {
            if (_released)
            {
                return;
            }
            var prefix = accumulatedContent.Length <= MaskedProviderError.StreamNoticeMaxChars
                ? accumulatedContent
                : accumulatedContent[..MaskedProviderError.StreamNoticeMaxChars];
            // usage>0 não salva aviso FORTE curto — Pollinations reporta
            // tokens até no "sem créditos"; prosa longa com os dois
            // marcadores segue liberando (contrato anti-falso-positivo).
            if (prefix.Length > 0
                && MaskedProviderError.MatchesContent(prefix)
                && (diag.StreamUsage?.CompletionTokens is not > 0
                    || (accumulatedContent.Length
                            <= MaskedProviderError.NoticeSizedMaxChars
                        && MaskedProviderError.MatchesStrongNotice(
                            accumulatedContent))))
            {
                throw MaskedProviderError.As402(prefix, midStream: true);
            }
            await FlushAsync(onDelta, ct);
        }

        /// <summary>Entrega o buffer retido como estava — usado no
        /// veredito limpo e na falha mid-stream (conteúdo parcial real
        /// não pode se perder com a exceção).</summary>
        public async Task FlushAsync(
            Func<string, CancellationToken, Task>? onDelta, CancellationToken ct)
        {
            _released = true;
            if (onDelta is not null)
            {
                foreach (var piece in _held)
                {
                    await onDelta(piece, ct);
                }
            }
            _held.Clear();
        }
    }

    /// <summary>Diagnóstico acumulado do round streamed OpenAI.</summary>
    private sealed class OpenAiStreamDiag
    {
        /// <summary>
        /// Inicializa uma nova instância da classe OpenAiStreamDiag.
        /// </summary>
        public OpenAiStreamDiag()
        {
            // Diagnóstico do round: contadores estruturais alimentam o
            // warning de "round vazio" e o trace opcional por chunk
            // (OPENWEBUI_LOG_UPSTREAM_STREAM=1).
            TraceUpstream = string.Equals(
                Environment.GetEnvironmentVariable("OPENWEBUI_LOG_UPSTREAM_STREAM"),
                "1", StringComparison.Ordinal);
        }

        public bool TraceUpstream { get; }
        public int Chunks { get; set; }
        public int ToolCallParts { get; set; }
        public int NonArrayToolCalls { get; set; }
        public int NonObjectChunks { get; set; }
        public int ReasoningChars { get; set; }
        public bool SawDsmlMarker { get; set; }
        public string? FinishReason { get; set; }
        public string? UpstreamModel { get; set; }
        public ProviderUsage? StreamUsage { get; set; }

        /// <summary>Intervenções inequívocas observadas durante os fragments.</summary>
        public Dictionary<string, StreamInterventionDecision> Interventions { get; } =
            new(StringComparer.Ordinal);
    }

    /// <summary>Buffer de uma tool_call fragmentada no stream OpenAI.</summary>
    private sealed class OpenAiToolCallBuffer
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public StringBuilder Args { get; } = new();
    }

    /// <summary>
    /// Filtro streaming-safe de tool calls no markup DSML do DeepSeek
    /// (<c>&lt;｜DSML｜tool_calls&gt;…&lt;/｜DSML｜tool_calls&gt;</c>):
    /// alguns gateways OpenAI-compatíveis entregam as chamadas como texto
    /// dentro de <c>reasoning_content</c>/<c>content</c> em vez do campo
    /// <c>tool_calls</c> — sem o filtro o markup vaza na UI e a tool nunca
    /// executa (a run "trava"). O filtro segura apenas o que pode ser o
    /// início do marcador, converte invokes completos em
    /// <see cref="ProviderToolCall"/> e some com o markup.
    /// <para>
    /// Variantes observadas em produção (chat a7ef2949, run a6ed008e —
    /// DeepSeek via OmniRoute): o bloco real é
    /// <c>function_calls</c> (não só <c>tool_calls</c>), os pipes vêm
    /// full-width <c>｜</c> OU ASCII <c>|</c>, a tag de abertura chega
    /// sem <c>&gt;</c> e o modelo repete marcadores espúrios antes do
    /// invoke de verdade.
    /// </para>
    /// </summary>
    private sealed class DsmlToolCallFilter
    {
        /// <summary>Abertura de bloco: pipes full-width ou ASCII, nomes
        /// <c>tool_calls</c>/<c>function_calls</c>, <c>&gt;</c> opcional.</summary>
        private static readonly Regex OpenMarkerPattern = new(
            "<[｜|]DSML[｜|](?:tool_calls|function_calls)>?",
            RegexOptions.Compiled, RegexTimeout);
        private static readonly Regex CloseMarkerPattern = new(
            "</[｜|]DSML[｜|](?:tool_calls|function_calls)>",
            RegexOptions.Compiled, RegexTimeout);
        /// <summary>Qualquer tag/fragmento DSML — sanitiza o resíduo de
        /// bloco sem fechamento (o markup nunca vaza).</summary>
        private static readonly Regex DsmlTagPattern = new(
            "</?[｜|]DSML[｜|][^>\n]*>?",
            RegexOptions.Compiled, RegexTimeout);
        /// <summary>Esqueletos de marcador para o sufixo segurado —
        /// aberturas/fechamentos nas duas variantes de pipe mais os
        /// elementos internos (invoke/parameter) que podem completar
        /// no próximo chunk.</summary>
        private static readonly string[] MarkerSkeletons =
        [
            "<｜DSML｜function_calls", "<｜DSML｜tool_calls",
            "<|DSML|function_calls", "<|DSML|tool_calls",
            "</｜DSML｜function_calls", "</｜DSML｜tool_calls",
            "</|DSML|function_calls", "</|DSML|tool_calls",
            "<｜DSML｜invoke", "<|DSML|invoke",
            "<｜DSML｜parameter", "<|DSML|parameter",
            "</｜DSML｜invoke", "</|DSML|invoke",
            "</｜DSML｜parameter", "</|DSML|parameter",
        ];
        /// <summary>Bloco aberto além desse tamanho é desistido (modelo quebrado).</summary>
        private const int MaxBlockLength = 256 * 1024;

        private static readonly Regex InvokePattern = new(
            "<[｜|]DSML[｜|]invoke name=\"(?<name>[^\"]+)\"\\s*>(?<body>.*?)</[｜|]DSML[｜|]invoke>",
            RegexOptions.Singleline | RegexOptions.Compiled, RegexTimeout);
        private static readonly Regex ParameterPattern = new(
            "<[｜|]DSML[｜|]parameter name=\"(?<name>[^\"]+)\"(?<attrs>[^>]*)>(?<value>.*?)</[｜|]DSML[｜|]parameter>",
            RegexOptions.Singleline | RegexOptions.Compiled, RegexTimeout);
        private static readonly Regex StringAttrPattern = new(
            "string=\"(?<v>true|false)\"", RegexOptions.Compiled, RegexTimeout);

        private readonly StringBuilder _pending = new();
        private readonly List<ProviderToolCall> _calls = [];
        private int _syntheticId;

        /// <summary>Calls já extraídas de blocos completos.</summary>
        public IReadOnlyList<ProviderToolCall> Calls => _calls;

        /// <summary>
        /// Retorna feed de o item.
        /// </summary>
        public string Feed(string piece)
        {
            _pending.Append(piece);
            return Drain(flush: false);
        }

        /// <summary>
        /// Descarrega a operação.
        /// </summary>
        public string Flush() => Drain(flush: true);

        /// <summary>Uso one-shot (resposta buffered): limpa o texto e coleta
        /// as calls de uma vez.</summary>
        public static (string Text, List<ProviderToolCall> Calls) Extract(string text)
        {
            var filter = new DsmlToolCallFilter();
            var visible = filter.Feed(text) + filter.Flush();
            return (visible, [.. filter.Calls]);
        }

        /// <summary>
        /// Remove e retorna os itens acumulados do buffer.
        /// </summary>
        private string Drain(bool flush)
        {
            var text = _pending.ToString();
            _pending.Clear();
            var output = new StringBuilder();
            var pos = 0;
            while (pos < text.Length)
            {
                var open = OpenMarkerPattern.Match(text, pos);
                if (!open.Success)
                {
                    break;
                }
                EmitSafe(output, text, pos, open.Index);
                var close = CloseMarkerPattern.Match(text, open.Index + open.Length);
                if (close.Success)
                {
                    ParseInvokes(text.AsSpan(
                        open.Index, close.Index + close.Length - open.Index));
                    pos = close.Index + close.Length;
                    continue;
                }
                var tail = text.Length - open.Index;
                if (!flush && tail <= MaxBlockLength)
                {
                    _pending.Append(text, open.Index, tail);
                    return output.ToString();
                }
                // Bloco sem fechamento (fim do stream ou gigante): invokes
                // completos viram calls; o resíduo é sanitizado — markup e
                // fragmentos de tag saem, a prosa do modelo fica.
                ParseInvokes(text.AsSpan(open.Index));
                output.Append(SanitizeBlockResidue(text[open.Index..]));
                pos = text.Length;
            }
            // Sem bloco aberto restante: emite tudo menos o sufixo que pode
            // ser o começo de um novo marcador.
            var hold = flush ? 0 : HeldSuffixLength(text, pos);
            var safe = text.Length - pos - hold;
            if (safe > 0)
            {
                EmitSafe(output, text, pos, pos + safe);
            }
            if (hold > 0)
            {
                _pending.Append(text, text.Length - hold, hold);
            }
            return output.ToString();
        }

        /// <summary>Texto visível fora de bloco: elementos DSML órfãos
        /// (invoke, parameter e fechamentos soltos) nunca são prosa
        /// legítima — remove e emite o resto.</summary>
        private static void EmitSafe(StringBuilder output, string text, int from, int to)
        {
            if (to <= from)
            {
                return;
            }
            output.Append(
                ParameterPattern.Replace(
                    InvokePattern.Replace(
                        CloseMarkerPattern.Replace(text[from..to], string.Empty),
                        string.Empty),
                    string.Empty));
        }

        /// <summary>Resíduo de bloco sem fechamento: invokes já viraram
        /// calls; saem os elementos completos, os marcadores e qualquer
        /// fragmento de tag — a prosa do modelo é preservada.</summary>
        private static string SanitizeBlockResidue(string block) =>
            DsmlTagPattern.Replace(
                ParameterPattern.Replace(
                    InvokePattern.Replace(block, string.Empty),
                    string.Empty),
                string.Empty);

        /// <summary>Tamanho do sufixo de <paramref name="text"/> (depois de
        /// <paramref name="pos"/>) que é prefixo de algum esqueleto de
        /// marcador — não pode ser emitido ainda porque pode completar um
        /// marcador DSML no próximo chunk.</summary>
        private static int HeldSuffixLength(string text, int pos)
        {
            var tail = text.AsSpan(text.Length - Math.Min(
                MarkerSkeletons.Max(s => s.Length) - 1, text.Length - pos));
            var best = 0;
            foreach (var skel in MarkerSkeletons)
            {
                var max = Math.Min(skel.Length - 1, tail.Length);
                for (var len = max; len > best; len--)
                {
                    if (tail[^len..].SequenceEqual(skel.AsSpan(0, len)))
                    {
                        best = len;
                        break;
                    }
                }
            }
            return best;
        }

        /// <summary>Converte os invokes de um bloco (completo ou truncado)
        /// em calls normalizadas; fragmentos incompletos são descartados.</summary>
        private void ParseInvokes(ReadOnlySpan<char> block)
        {
            foreach (var invokeGroups in InvokePattern.Matches(block.ToString())
                .Select(m => m.Groups))
            {
                var args = new JsonObject();
                foreach (var paramGroups in ParameterPattern.Matches(
                    invokeGroups["body"].Value).Select(m => m.Groups))
                {
                    var name = paramGroups["name"].Value;
                    var raw = paramGroups["value"].Value;
                    var isString = StringAttrPattern.Match(
                        paramGroups["attrs"].Value) is not { Success: true } attr
                        || attr.Groups["v"].Value != "false";
                    if (isString)
                    {
                        args[name] = raw;
                        continue;
                    }
                    JsonNode? parsed = null;
                    try
                    {
                        parsed = JsonNode.Parse(raw.Trim());
                    }
                    catch (JsonException)
                    {
                        // valor não-JSON com string="false" — vai como texto
                    }
                    args[name] = parsed ?? JsonValue.Create(raw);
                }
                _calls.Add(new ProviderToolCall(
                    $"dsml_{_syntheticId++}",
                    invokeGroups["name"].Value,
                    args.ToJsonString(JsonOptions)));
            }
        }
    }

    /// <summary>
    /// Round streamed Ollama (<c>/api/chat</c> NDJSON): emite
    /// <c>message.content</c> por linha e captura o array
    /// <c>message.tool_calls</c> verbatim — o echo na próxima mensagem
    /// precisa do formato original (arguments como objeto).
    /// </summary>
    private async Task<ProviderCompletion> StreamOllamaToolsAsync(
        ChatCompletionRequest request,
        ConnectionsConfig connections,
        JsonObject payload,
        Func<string, CancellationToken, Task>? onDelta,
        Func<string, CancellationToken, Task>? onReasoning,
        CancellationToken ct)
    {
        var baseUrl = FirstBaseUrl(connections)
            ?? throw new InvalidOperationException(NoOllamaUrlMessage);

        // Ollama aceita "options" em vez de parâmetros de topo (mesmo remap de StreamOllamaAsync).
        if (request.Params is { Count: > 0 })
        {
            var options = new JsonObject();
            foreach (var key in new[] { TemperatureKey, TopPKey, TopKKey, "num_predict", "repeat_penalty", "seed", "stop" }
                         .Where(k => payload.ContainsKey(k)))
            {
                options[MapOllamaParam(key)] = payload[key];
                payload.Remove(key);
            }

            if (options.Count > 0)
            {
                payload["options"] = options;
            }
        }

        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Post, $"{TrimSlash(baseUrl)}/api/chat")
        {
            Content = new StringContent(
                payload.ToJsonString(), Encoding.UTF8, JsonMediaType),
        };
        ApplyExtraHeaders(httpRequest, request);

        using var response = await SendProviderAsync(
            httpRequest, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessOrProviderErrorAsync(response, ct);

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        var content = new StringBuilder();
        var callNodes = new List<JsonNode>();
        // Modelos harmony no Ollama (gpt-oss) também emitem <|…|> inline —
        // mesma sanitização dos caminhos OpenAI (sem DSML: Ollama nativo
        // não produz o markup DeepSeek).
        var markupContent = new ReasoningMarkupFilter();
        var markupReasoning = new ReasoningMarkupFilter(keepInnerText: true);
        ProviderUsage? usage = null;
        string? doneReason = null;
        while (await ReadLineWithIdleAsync(reader, ct) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JsonNode? node;
            try
            {
                node = JsonNode.Parse(line);
            }
            catch (JsonException)
            {
                continue;
            }

            (usage, doneReason) = await ProcessOllamaLineAsync(
                node, usage, doneReason, callNodes,
                new ProviderStreamCtx(content, markupContent, markupReasoning,
                    onDelta, onReasoning), ct);
        }

        // Fim do NDJSON: solta o que os filtros seguraram.
        var ollamaTail = markupContent.Flush();
        if (ollamaTail.Length > 0)
        {
            content.Append(ollamaTail);
            if (onDelta is not null)
            {
                await onDelta(ollamaTail, ct);
            }
        }
        var ollamaTailReasoning = markupReasoning.Flush()
            + markupContent.TakeReasoning();
        if (ollamaTailReasoning.Length > 0 && onReasoning is not null)
        {
            await onReasoning(ollamaTailReasoning, ct);
        }

        var callsJson = new JsonArray(callNodes.ToArray());
        var parsed = ParseOllamaToolCalls(callNodes);

        return new ProviderCompletion(
            content.ToString(), parsed, callsJson.ToJsonString(), Usage: usage,
            FinishReason: doneReason);
    }

    /// <summary>
    /// Processa uma linha NDJSON do stream Ollama: content, thinking
    /// separado, tool_calls clonadas, usage da linha final e
    /// <c>done_reason</c>. Retorna o par (usage, doneReason) atualizado.
    /// </summary>

    /// <summary>Sinks compartilhados dos streams (buffer + filtros de
    /// markup + callbacks) — agrupa parâmetros repetidos (S107).</summary>
    private sealed record ProviderStreamCtx(
        StringBuilder Content,
        ReasoningMarkupFilter MarkupContent,
        ReasoningMarkupFilter MarkupReasoning,
        Func<string, CancellationToken, Task>? OnDelta,
        Func<string, CancellationToken, Task>? OnReasoning);

    /// <summary>Estado compartilhado do stream OpenAI (S107).</summary>
    private sealed record OpenAiStreamCtx(
        OpenAiStreamDiag Diag,
        StringBuilder Content,
        SortedDictionary<int, OpenAiToolCallBuffer> CallBuffers,
        DeltaFilterChain DsmlContent,
        DeltaFilterChain DsmlReasoning,
        Func<string, CancellationToken, Task>? OnDelta,
        Func<string, CancellationToken, Task>? OnReasoning);

    /// <summary>Estado compartilhado do stream Anthropic (S107).</summary>
    private sealed record AnthropicStreamCtx(
        AnthropicStreamState State,
        StringBuilder Content,
        List<ProviderToolCall> Calls,
        JsonArray CallsJson,
        Dictionary<int, (string Id, string Name, StringBuilder Args)> OpenTools,
        ProviderStreamCtx Sink);

    /// <summary>
    /// Executa a operação de ollama linha de forma assíncrona.
    /// </summary>
    private static async Task<(ProviderUsage? Usage, string? DoneReason)> ProcessOllamaLineAsync(
        JsonNode? node,
        ProviderUsage? usage,
        string? doneReason,
        List<JsonNode> callNodes,
        ProviderStreamCtx sink,
        CancellationToken ct)
    {
        var (content, markupContent, markupReasoning, onDelta, onReasoning) = sink;
        if (Prop(node, ErrorKey) is { } errorNode)
        {
            throw MidStreamProviderError(errorNode);
        }
        var message = Prop(node, MessageKey);
        await EmitOllamaContentAsync(
            Prop(message, ContentKey), content, markupContent,
            onDelta, onReasoning, ct);
        await EmitOllamaThoughtAsync(
            message, markupReasoning, onReasoning, ct);

        // Linha final done:true carrega prompt_eval_count/eval_count
        // (SPEC-20261016-agent-steps-usage RF-004).
        if (ParseUsage(node, openAi: false) is { } lineUsage)
        {
            usage = lineUsage;
        }
        if (Prop(message, ToolCallsKey) is JsonArray { Count: > 0 } calls)
        {
            callNodes.AddRange(calls.Select(c => c!.DeepClone()));
        }
        // done_reason da linha final do Ollama ("stop"/"length") — RF-003
        // do provider-resilience: continuação automática em truncamento.
        if (Str(Prop(node, "done_reason")) is { Length: > 0 } dr)
        {
            doneReason = dr;
        }
        return (usage, doneReason);
    }

    /// <summary>Content de uma linha NDJSON: filtra markup, acumula e
    /// emite onDelta + raciocínio içado pelo filtro.</summary>
    private static async Task EmitOllamaContentAsync(
        JsonNode? contentNode, StringBuilder content,
        ReasoningMarkupFilter markupContent,
        Func<string, CancellationToken, Task>? onDelta,
        Func<string, CancellationToken, Task>? onReasoning,
        CancellationToken ct)
    {
        var piece = CoerceText(contentNode);
        if (string.IsNullOrEmpty(piece))
        {
            return;
        }
        var visible = markupContent.Feed(piece);
        if (visible.Length > 0)
        {
            content.Append(visible);
            if (onDelta is not null)
            {
                await onDelta(visible, ct);
            }
        }
        if (onReasoning is not null
            && markupContent.TakeReasoning() is { Length: > 0 } lifted)
        {
            await onReasoning(lifted, ct);
        }
    }

    /// <summary><c>message.thinking</c> dos modelos "think" do Ollama —
    /// canal separado do content na mesma linha NDJSON.</summary>
    private static async Task EmitOllamaThoughtAsync(
        JsonNode? message, ReasoningMarkupFilter markupReasoning,
        Func<string, CancellationToken, Task>? onReasoning,
        CancellationToken ct)
    {
        if (onReasoning is null
            || Str(Prop(message, ThinkingKey)) is not { Length: > 0 } thought)
        {
            return;
        }
        var clean = markupReasoning.Feed(thought);
        if (clean.Length > 0)
        {
            await onReasoning(clean, ct);
        }
    }

    /// <summary>Monta os <see cref="ProviderToolCall"/> das linhas NDJSON do Ollama.</summary>
    private static List<ProviderToolCall> ParseOllamaToolCalls(List<JsonNode> callNodes)
    {
        var parsed = new List<ProviderToolCall>();
        foreach (var call in callNodes)
        {
            var function = Prop(call, FunctionKey);
            var name = Str(Prop(function, "name"));
            if (name is null)
            {
                continue;
            }
            var args = Prop(function, ArgumentsKey);
            var argsJson = Str(args) ?? args?.ToJsonString() ?? "{}";
            parsed.Add(new ProviderToolCall(
                Str(Prop(call, "id")) ?? Guid.NewGuid().ToString("N"),
                name, argsJson));
        }
        return parsed;
    }

    // ---------------- Anthropic (Messages API) ----------------

    private const string AnthropicVersion = "2023-06-01";
    private const string AnthropicStructuredOutputVersion = "2026-10-21";
    private const string ContentKey = "content";
    private const string MessageKey = "message";
    private const string ErrorKey = "error";
    private const string ChoicesKey = "choices";
    private const string UsageKey = "usage";
    private const string ParametersKey = "parameters";
    private const string ThinkingBudgetKey = "thinking_budget";
    private const string ThinkingLevelKey = "thinking_level";
    private const string ReasoningEffortKey = "reasoning_effort";
    private const string ReasoningExactOnlyKey = "models:reasoning-exact-only";
    private const string ResultKey = "result";
    private const string ThoughtKey = "thought";
    private const string InteractionsApiKey = "interactions_api";
    private const string ToolCallsKey = "tool_calls";
    private const string FunctionKey = "function";
    private const string ArgumentsKey = "arguments";
    private const string ThinkingKey = "thinking";
    private const string DeltaKey = "delta";
    private const string IndexKey = "index";
    private const string CandidatesKey = "candidates";
    private const string TextKey = "text";
    private const string PartsKey = "parts";
    private const string ModelKey = "model";
    private const string BearerScheme = "Bearer";
    private const string JsonMediaType = "application/json";
    private const string NoOllamaUrlMessage = "Nenhuma URL do Ollama configurada.";
    private const string ReasoningKey = "reasoning";
    private const string SseDataPrefix = "data:";
    private const string NonePlaceholder = "(none)";
    private const string TemperatureKey = "temperature";
    private const string TopKKey = "top_k";
    private const string TopPKey = "top_p";
    private const string RoleSystem = "system";
    private const string RoleAssistant = "assistant";
    private const string MaxTokensKey = "max_tokens";
    private const string DescriptionKey = "description";
    private const string ObjectKey = "object";
    private const string ToolsKey = "tools";
    private const string CacheControlKey = "cache_control";
    private const string SseDoneLine = "data: [DONE]";
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Localiza typed connection.
    /// </summary>
    private static ProviderConnection FindTypedConnection(
        ConnectionsConfig connections, string type) =>
        connections.ProvidersOrEmpty.FirstOrDefault(p =>
            string.Equals(p.Type, type, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException($"Nenhuma conexão '{type}' configurada.");

    /// <summary>
    /// Cria uma nova instância de anthropic solicitação.
    /// </summary>
    private static HttpRequestMessage NewAnthropicRequest(
        ProviderConnection connection, JsonObject payload,
        ChatCompletionRequest? request = null)
    {
        var httpRequest = new HttpRequestMessage(
            HttpMethod.Post, $"{TrimSlash(connection.BaseUrl)}/v1/messages")
        {
            Content = new StringContent(
                payload.ToJsonString(), Encoding.UTF8, JsonMediaType),
        };
        if (!string.IsNullOrEmpty(connection.ApiKey))
        {
            httpRequest.Headers.Add("x-api-key", connection.ApiKey);
        }
        httpRequest.Headers.Add("anthropic-version",
            payload["output_config"] is null
                ? AnthropicVersion
                : AnthropicStructuredOutputVersion);
        if (request is not null)
        {
            ApplyExtraHeaders(httpRequest, request);
        }
        return httpRequest;
    }

    /// <summary>
    /// Converte a conversa OpenAI-shaped para o formato da Messages API:
    /// <c>system</c> vira campo top-level, mensagens <c>tool</c> viram blocos
    /// <c>tool_result</c> numa mensagem user consecutiva, <c>tool_calls</c> do
    /// assistant viram blocos <c>tool_use</c> com <c>input</c> objeto e tools
    /// OpenAI viram <c>{name, description, input_schema}</c>.
    /// </summary>
    private static JsonObject BuildAnthropicPayload(
        ChatCompletionRequest request, bool stream, bool cacheAllowed = true)
    {
        var (system, messages) = BuildAnthropicMessages(request);

        var payload = new JsonObject
        {
            [ModelKey] = request.Model,
            [MaxTokensKey] = 4096,
            ["messages"] = new JsonArray(messages.Cast<JsonNode>().ToArray()),
            ["stream"] = stream,
        };
        if (system.Count > 0)
        {
            // SPEC-20261103-agent-prompt-cache RF-001/RF-002: system como
            // array de blocos — um por mensagem system do request, na
            // ordem. O bloco 0 é o prefixo estático (recebe cache_control);
            // os demais ficam depois do breakpoint.
            payload[RoleSystem] = new JsonArray(system.Select(s =>
                (JsonNode)new JsonObject { ["type"] = TextKey, [TextKey] = s }).ToArray());
        }

        if (request.Tools is { Count: > 0 })
        {
            var tools = BuildAnthropicTools(request.Tools);
            if (tools.Count > 0)
            {
                payload[ToolsKey] = tools;
            }
        }

        ApplyAnthropicParams(payload, request);

        // SPEC-20261018-model-variants RF-003: cache_format anthropic →
        // cache_control ephemeral em system/tools/última user text; e
        // overlay de body da variant por cima de tudo.
        if (cacheAllowed && string.Equals(request.CacheFormat, ProviderTypes.Anthropic,
                StringComparison.OrdinalIgnoreCase))
        {
            ApplyAnthropicCacheControl(payload);
        }
        // RF-003: metadata.user_id — abuse tracking pedido pela Anthropic;
        // vem do userId interno da run, nunca do client.
        if (request.UserId is { Length: > 0 } uid)
        {
            payload["metadata"] = new JsonObject { ["user_id"] = uid };
        }
        if (request.ExtraBody is { Count: > 0 } overlay)
        {
            ModelVariantService.DeepMerge(payload, overlay);
        }
        StructuredOutputWireFormatter.Apply(payload, request, ProviderTypes.Anthropic);

        return payload;
    }

    /// <summary>Mapeia cada mensagem OpenAI-shaped para os blocos da
    /// Messages API, separando <c>system</c> (top-level) das mensagens.</summary>
    private static (List<string> System, List<JsonObject> Messages)
        BuildAnthropicMessages(ChatCompletionRequest request)
    {
        var system = new List<string>();
        var messages = new List<JsonObject>();
        foreach (var m in request.Messages)
        {
            if (MapAnthropicMessage(m, messages) is { } systemPart)
            {
                system.Add(systemPart);
            }
        }
        return (system, messages);
    }

    /// <summary>
    /// Mapeia uma mensagem do chat para o formato Anthropic: system sai
    /// do fluxo (retorna o texto), tool_result/tool_use/imagem/texto vão
    /// para <paramref name="messages"/> (retorna <c>null</c>).
    /// </summary>
    private static string? MapAnthropicMessage(
        ChatCompletionMessage m, List<JsonObject> messages)
    {
        if (m.Role == RoleSystem)
        {
            return string.IsNullOrWhiteSpace(m.Content) ? null : m.Content;
        }
        if (m.ToolCallId is not null || m.Role == "tool")
        {
            AppendAnthropicToolResult(m, messages);
            return null;
        }
        if (m.Role == RoleAssistant && m.ToolCallsJson is not null)
        {
            messages.Add(BuildAnthropicToolUseMessage(m));
            return null;
        }
        // SPEC-20261013-chat-media-attachments RF-006: imagens do anexo
        // viram blocos {type:"image", source:{base64}} na Messages API.
        if (m.Images is { Count: > 0 } images && m.Role == "user")
        {
            messages.Add(BuildAnthropicImageMessage(m, images));
            return null;
        }
        messages.Add(new JsonObject
        {
            ["role"] = m.Role == RoleAssistant ? RoleAssistant : "user",
            [ContentKey] = m.Content,
        });
        return null;
    }

    /// <summary>
    /// Anexa um <c>tool_result</c>: entra na mensagem user anterior se ela
    /// já só carrega tool_results (mesma rodada), senão abre uma nova.
    /// </summary>
    private static void AppendAnthropicToolResult(
        ChatCompletionMessage m, List<JsonObject> messages)
    {
        var block = new JsonObject
        {
            ["type"] = "tool_result",
            ["tool_use_id"] = m.ToolCallId,
            [ContentKey] = m.Content,
        };
        if (messages.Count > 0
            && messages[^1]["role"]?.GetValue<string>() == "user"
            && messages[^1][ContentKey] is JsonArray prev
            && prev.All(n => n?["type"]?.GetValue<string>() == "tool_result"))
        {
            // Tool results da mesma rodada entram numa única mensagem user.
            prev.Add(block);
        }
        else
        {
            messages.Add(new JsonObject
            {
                ["role"] = "user",
                [ContentKey] = new JsonArray(block),
            });
        }
    }

    /// <summary>
    /// Mensagem assistant com <c>tool_calls</c> → blocos text + tool_use da
    /// Messages API (input parseado ou o objeto já montado pelo gateway).
    /// </summary>
    private static JsonObject BuildAnthropicToolUseMessage(ChatCompletionMessage m)
    {
        var blocks = new JsonArray();
        if (!string.IsNullOrEmpty(m.Content))
        {
            blocks.Add(new JsonObject { ["type"] = TextKey, [TextKey] = m.Content });
        }
        foreach (var call in JsonNode.Parse(m.ToolCallsJson!)!.AsArray())
        {
            var name = call?[FunctionKey]?["name"]?.GetValue<string>();
            if (name is null)
            {
                continue;
            }
            var argsRaw = call![FunctionKey]![ArgumentsKey];
            JsonNode? input;
            try
            {
                input = argsRaw is JsonValue s
                    ? JsonNode.Parse(s.GetValue<string>())
                    : argsRaw?.DeepClone();
            }
            catch (Exception)
            {
                input = new JsonObject();
            }
            blocks.Add(new JsonObject
            {
                ["type"] = "tool_use",
                ["id"] = call["id"]?.GetValue<string>()
                    ?? Guid.NewGuid().ToString("N"),
                ["name"] = name,
                ["input"] = input ?? new JsonObject(),
            });
        }
        return new JsonObject
        {
            ["role"] = RoleAssistant,
            [ContentKey] = blocks,
        };
    }

    /// <summary>Mensagem user com anexos → blocos text + image base64.</summary>
    private static JsonObject BuildAnthropicImageMessage(
        ChatCompletionMessage m, IReadOnlyList<ChatImageData> images)
    {
        var blocks = new JsonArray
        {
            new JsonObject { ["type"] = TextKey, [TextKey] = m.Content },
        };
        foreach (var img in images)
        {
            // SPEC-20261103-anthropic-messages-v2 RF-001: PDFs viram blocos
            // document (com citations habilitado — a API cita o conteúdo);
            // demais mídias seguem como image.
            if (string.Equals(img.MimeType, "application/pdf",
                    StringComparison.OrdinalIgnoreCase))
            {
                blocks.Add(new JsonObject
                {
                    ["type"] = "document",
                    ["source"] = new JsonObject
                    {
                        ["type"] = "base64",
                        ["media_type"] = "application/pdf",
                        ["data"] = img.Base64Data,
                    },
                    ["citations"] = new JsonObject { ["enabled"] = true },
                });
                continue;
            }
            blocks.Add(new JsonObject
            {
                ["type"] = "image",
                ["source"] = new JsonObject
                {
                    ["type"] = "base64",
                    ["media_type"] = img.MimeType,
                    ["data"] = img.Base64Data,
                },
            });
        }
        return new JsonObject
        {
            ["role"] = "user",
            [ContentKey] = blocks,
        };
    }

    /// <summary>Converte as tools OpenAI-shaped em blocos Anthropic.</summary>
    private static JsonArray BuildAnthropicTools(IReadOnlyList<JsonElement> toolDefs)
    {
        var tools = new JsonArray();
        foreach (var tool in toolDefs)
        {
            var fn = JsonNode.Parse(tool.GetRawText())?[FunctionKey];
            var name = fn?["name"]?.GetValue<string>();
            if (name is null)
            {
                continue;
            }
            tools.Add(new JsonObject
            {
                ["name"] = name,
                [DescriptionKey] = fn![DescriptionKey]?.GetValue<string>(),
                ["input_schema"] = fn[ParametersKey]?.DeepClone()
                    ?? new JsonObject { ["type"] = ObjectKey },
            });
        }
        return tools;
    }

    /// <summary>Remapeia os params OpenAI do request para o payload Anthropic.</summary>
    /// <summary>
    /// Chaves internas de control-plane em <c>Params</c> — controlam
    /// comportamento do harness (modo de agente, delegação, contexto
    /// gerado, roteador Fusion) e nunca podem ser serializadas no corpo
    /// de nenhum provider.
    /// </summary>
    internal static readonly IReadOnlySet<string> InternalParamKeys =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "mode", "agent", "subagent", "gen_context", "fusionRouter",
        };

    /// <summary>
    /// Chaves internas de control-plane nunca vão ao provider
    /// (SPEC-20261229-fusion-dynamic-routing RF-003): mode/agent/subagent/
    /// gen_context já vazavam antes deste filtro — o payload OpenAI-shaped
    /// copiava params verbatim sem distinção.
    /// </summary>
    internal static bool IsInternalParam(string key) => InternalParamKeys.Contains(key);

    private static void ApplyAnthropicParams(
        JsonObject payload, ChatCompletionRequest request)
    {
        if (request.Params is null)
        {
            return;
        }
        foreach (var (key, value) in request.Params)
        {
            switch (key)
            {
                case TemperatureKey:
                case TopPKey:
                case TopKKey:
                    payload[key] = ToJsonNode(value);
                    break;
                case MaxTokensKey:
                case "max_completion_tokens":
                    payload[MaxTokensKey] = ToJsonNode(value);
                    break;
                // SPEC-20261103-anthropic-thinking-config RF-001/RF-002:
                // knob first-class de extended thinking (model params,
                // variant settings ou connection settings → Params).
                case ThinkingBudgetKey:
                    ApplyThinkingBudget(payload, value);
                    break;
                case ReasoningEffortKey:
                    if (ReasoningEffortPolicy.TryParse(Str(ToJsonNode(value)), out var effort)
                        && effort != ReasoningEffort.None)
                    {
                        ApplyThinkingBudget(payload, CanonicalThinkingBudget(effort));
                    }
                    break;
                case "stop":
                    payload["stop_sequences"] = value is string s
                        ? new JsonArray(s)
                        : ToJsonNode(value);
                    break;
            }
        }
        EnsureMaxTokensAboveBudget(payload);
    }

    /// <summary>thinking_budget → generationConfig.thinking (budget
    /// mínimo da API é 1024; &lt;=0 desliga explicitamente). S3776.</summary>
    private static void ApplyThinkingBudget(JsonObject payload, object value)
    {
        if (IntNum(ToJsonNode(value)) is { } raw && raw > 0)
        {
            payload["thinking"] = new JsonObject
            {
                ["type"] = "enabled",
                ["budget_tokens"] = Math.Max(1024, raw),
            };
        }
    }

    /// <summary>RF-002: a API exige max_tokens &gt; budget_tokens — quando o
    /// budget passa do max configurado (default 4096), eleva para
    /// budget+1024 com cap conservador de 64k de saída. S3776.</summary>
    private static void EnsureMaxTokensAboveBudget(JsonObject payload)
    {
        if (payload["thinking"] is JsonObject th
            && IntNum(th["budget_tokens"]) is { } tb
            && (IntNum(payload[MaxTokensKey]) ?? 0) <= tb)
        {
            payload[MaxTokensKey] = Math.Min(tb + 1024, 64_000);
        }
    }

    /// <summary>
    /// cacheFormat:ProviderTypes.Anthropic (RF-003): cache_control {type:"ephemeral"}
    /// no system, em cada tool e no último bloco text da última user msg —
    /// reaproveita o prefixo do prompt/tools entre turnos.
    /// </summary>
    private static void ApplyAnthropicCacheControl(JsonObject payload)
    {
        // SPEC-20261103-agent-prompt-cache RF-002: marca todos os blocos
        // menos o último — com o split estático/dinâmico do pipeline, o
        // bloco dinâmico (último) fica fora do prefixo cacheável.
        if (payload[RoleSystem] is JsonArray sysBlocks && sysBlocks.Count > 0)
        {
            for (var i = 0; i < sysBlocks.Count - 1 || sysBlocks.Count == 1 && i == 0; i++)
            {
                if (sysBlocks[i] is JsonObject b)
                {
                    b[CacheControlKey] = EphemeralMarker();
                }
            }
        }
        if (payload[ToolsKey] is JsonArray tools && tools.Count > 0
            && tools[^1] is JsonObject lastTool)
        {
            lastTool[CacheControlKey] = EphemeralMarker();
        }
        MarkLastAnthropicUserMessage(payload);
    }

    /// <summary>
    /// Retorna o marcador de ephemeral.
    /// </summary>
    private static JsonObject EphemeralMarker() =>
        new() { ["type"] = "ephemeral" };

    /// <summary>Marca o último bloco text da última user msg — content
    /// string vira array de partes com o marker embutido.</summary>
    private static void MarkLastAnthropicUserMessage(JsonObject payload)
    {
        if (payload["messages"] is not JsonArray msgs
            || msgs.LastOrDefault(m =>
                m?["role"]?.GetValue<string>() == "user") is not JsonObject lastUser)
        {
            return;
        }
        if (lastUser[ContentKey] is JsonArray blocks
            && blocks.LastOrDefault(b =>
                b?["type"]?.GetValue<string>() == TextKey) is JsonObject textBlock)
        {
            textBlock[CacheControlKey] = EphemeralMarker();
        }
        else if (lastUser[ContentKey] is JsonValue)
        {
            lastUser[ContentKey] = new JsonArray(
                new JsonObject
                {
                    ["type"] = TextKey,
                    [TextKey] = lastUser[ContentKey]!.DeepClone(),
                    [CacheControlKey] = EphemeralMarker(),
                });
        }
    }

    /// <summary>
    /// Converte o objeto atual para JSON node.
    /// </summary>
    private static JsonNode? ToJsonNode(object? value) => value switch
    {
        JsonElement e => JsonNode.Parse(e.GetRawText()),
        bool b => b,
        int i => i,
        long l => l,
        float f => f,
        double d => d,
        decimal m => m,
        string s => s,
        null => null,
        _ => JsonSerializer.SerializeToNode(value, JsonOptions),
    };

    /// <summary>Parseia a resposta da Messages API: texto + tool_use normalizados.</summary>
    private static ProviderCompletion ParseAnthropicResponse(JsonNode? json)
    {
        // Resposta buffered com {"error":...} (200 + corpo de erro, ex.:
        // api_error/overloaded_error) — erro honesto, nunca conteúdo vazio.
        if (Prop(json, ErrorKey) is { } bufferedError)
        {
            throw MidStreamProviderError(bufferedError);
        }

        var content = new StringBuilder();
        var reasoning = new StringBuilder();
        var calls = new List<ProviderToolCall>();
        var callsJson = new JsonArray();
        // Indexers defensivos (SPEC-20261019-gemini-response-shape): bloco
        // escalar ou content fora de array não pode derrubar a run.
        foreach (var block in Prop(json, ContentKey) as JsonArray ?? [])
        {
            switch (Str(Prop(block, "type")))
            {
                case TextKey:
                    content.Append(Str(Prop(block, TextKey)));
                    break;
                case ThinkingKey:
                    // Bloco de raciocínio (extended thinking): canal separado —
                    // não entra no Content persistido.
                    reasoning.Append(Str(Prop(block, ThinkingKey)));
                    break;
                case "tool_use":
                    var id = Str(Prop(block, "id"))
                        ?? Guid.NewGuid().ToString("N");
                    var name = Str(Prop(block, "name")) ?? string.Empty;
                    var input = Prop(block, "input")?.ToJsonString() ?? "{}";
                    calls.Add(new ProviderToolCall(id, name, input));
                    callsJson.Add(new JsonObject
                    {
                        ["id"] = id,
                        ["type"] = FunctionKey,
                        [FunctionKey] = new JsonObject
                        {
                            ["name"] = name,
                            [ArgumentsKey] = input,
                        },
                    });
                    break;
            }
        }
        // Mesma sanitização dos caminhos OpenAI: markup inline nunca
        // alcança o Content persistido (defesa para gateways compatíveis).
        var (cleanText, lifted) = ReasoningMarkupFilter.Extract(content.ToString());
        var (cleanThinking, _) = ReasoningMarkupFilter.Extract(
            reasoning.ToString(), keepInnerText: true);
        reasoning.Clear().Append(cleanThinking).Append(lifted);
        return new ProviderCompletion(
            cleanText, calls, callsJson.ToJsonString(),
            reasoning.Length > 0 ? reasoning.ToString() : null,
            Usage: ParseAnthropicUsage(json),
            FinishReason: Str(Prop(json, "stop_reason")));
    }

    /// <summary>Resolve o gate explícito de cache local da Anthropic. O
    /// modo do perfil sempre vence; somente <c>unknown</c> usa a heurística
    /// legada de URL OmniRoute para migração.</summary>
    private async Task<bool> AllowsAnthropicCacheAsync(
        ChatCompletionRequest request, ProviderConnection connection, CancellationToken ct)
    {
        if (!string.Equals(request.CacheFormat, ProviderTypes.Anthropic,
            StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var legacyGatewayManaged = IsOmniroute(connection.BaseUrl);
        if (executionProfiles is null)
        {
            return !legacyGatewayManaged;
        }

        var (baseModel, _) = ModelVariantService.Split(request.Model);
        var profile = await executionProfiles.ResolveAsync(
            ProviderTypes.Anthropic, baseModel, reported: null, ct,
            connectionId: ProviderTypes.Anthropic);
        if (profile.PromptCache == PromptCacheMode.Unknown)
        {
            LogPromptCacheModeUnknown(logger, baseModel, profile.CapabilitySource);
        }
        return ModelExecutionProfileResolver.AllowsLocalCache(
            profile, legacyGatewayManaged);
    }

    /// <summary>
    /// Conclui anthropic de forma assíncrona.
    /// </summary>
    private async Task<(string Text, ProviderUsage? Usage)> CompleteAnthropicAsync(
        ChatCompletionRequest request, ConnectionsConfig connections, CancellationToken ct)
    {
        var connection = FindTypedConnection(connections, ProviderTypes.Anthropic);
        var payload = BuildAnthropicPayload(request, stream: false,
            cacheAllowed: await AllowsAnthropicCacheAsync(request, connection, ct));
        using var httpRequest = NewAnthropicRequest(connection, payload, request);
        using var response = await httpClientFactory.CreateClient().SendAsync(httpRequest, ct);
        await EnsureSuccessOrProviderErrorAsync(response, ct);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        var completion = ParseAnthropicResponse(json);
        return (completion.Content, completion.Usage);
    }

    /// <summary>
    /// Conclui anthropic with ferramentas de forma assíncrona.
    /// </summary>
    private async Task<ProviderCompletion> CompleteAnthropicWithToolsAsync(
        ChatCompletionRequest request, ConnectionsConfig connections, CancellationToken ct)
    {
        var connection = FindTypedConnection(connections, ProviderTypes.Anthropic);
        var payload = BuildAnthropicPayload(request, stream: false,
            cacheAllowed: await AllowsAnthropicCacheAsync(request, connection, ct));
        using var httpRequest = NewAnthropicRequest(connection, payload, request);
        using var response = await httpClientFactory.CreateClient().SendAsync(httpRequest, ct);
        await EnsureSuccessOrProviderErrorAsync(response, ct);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        return ParseAnthropicResponse(json);
    }

    /// <summary>Lê eventos SSE (pares event:/data: separados por linha em
    /// branco) com o mesmo watchdog de ociosidade dos demais streams.</summary>
    private static async IAsyncEnumerable<(string Event, JsonNode? Data)> ReadSseEventsAsync(
        StreamReader reader, TimeSpan idleTimeout,
        [EnumeratorCancellation] CancellationToken ct)
    {
        string? eventName = null;
        JsonNode? data = null;
        while (await ReadLineWithIdleAsync(reader, idleTimeout, ct) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                if (eventName is not null || data is not null)
                {
                    yield return (eventName ?? string.Empty, data);
                    eventName = null;
                    data = null;
                }
                continue;
            }
            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                eventName = line["event:".Length..].Trim();
            }
            else if (line.StartsWith(SseDataPrefix, StringComparison.Ordinal))
            {
                try
                {
                    data = JsonNode.Parse(line[SseDataPrefix.Length..].Trim());
                }
                catch (JsonException)
                {
                    data = null;
                }
            }
        }
        if (eventName is not null || data is not null)
        {
            yield return (eventName ?? string.Empty, data);
        }
    }

    /// <summary>
    /// Stream simples para o cliente: traduz content_block_delta de texto da
    /// Anthropic em linhas <c>data:</c> de chunk OpenAI, terminando em [DONE].
    /// </summary>
    private async IAsyncEnumerable<string> StreamAnthropicAsync(
        ChatCompletionRequest request,
        ConnectionsConfig connections,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var connection = FindTypedConnection(connections, ProviderTypes.Anthropic);
        var payload = BuildAnthropicPayload(request, stream: true,
            cacheAllowed: await AllowsAnthropicCacheAsync(request, connection, ct));
        using var httpRequest = NewAnthropicRequest(connection, payload, request);
        using var response = await SendProviderAsync(
            httpRequest, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessOrProviderErrorAsync(response, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        await foreach (var (eventName, data) in ReadSseEventsAsync(reader, StreamIdleTimeout, ct))
        {
            if (Prop(data, ErrorKey) is { } errorNode)
            {
                throw MidStreamProviderError(errorNode);
            }
            if (eventName == "content_block_delta")
            {
                var deltaType = Str(Prop(Prop(data, DeltaKey), "type"));
                // thinking_delta sai como delta.reasoning (canal separado);
                // signature_delta (metadado criptográfico) é descartada.
                var (field, prop) = deltaType switch
                {
                    "text_delta" => (ContentKey, TextKey),
                    "thinking_delta" => (ReasoningKey, ThinkingKey),
                    _ => (null, null),
                };
                if (field is not null && prop is not null
                    && Str(Prop(Prop(data, DeltaKey), prop)) is { Length: > 0 } text)
                {
                    var chunk = new JsonObject
                    {
                        [ObjectKey] = "chat.completion.chunk",
                        [ChoicesKey] = new JsonArray(new JsonObject
                        {
                            [IndexKey] = 0,
                            [DeltaKey] = new JsonObject { [field] = text },
                        }),
                    };
                    yield return $"data: {chunk.ToJsonString()}";
                }
            }
            else if (eventName == "message_stop")
            {
                break;
            }
        }
        yield return SseDoneLine;
    }

    /// <summary>
    /// Round streamed Anthropic: text_delta dispara <paramref name="onDelta"/>;
    /// blocos tool_use chegam via content_block_start (id/name) + deltas
    /// input_json_delta (partial_json acumulado por index) até o stop do bloco.
    /// </summary>
    private async Task<ProviderCompletion> StreamAnthropicToolsAsync(
        ChatCompletionRequest request,
        ConnectionsConfig connections,
        Func<string, CancellationToken, Task>? onDelta,
        Func<string, CancellationToken, Task>? onReasoning,
        CancellationToken ct)
    {
        var connection = FindTypedConnection(connections, ProviderTypes.Anthropic);
        var payload = BuildAnthropicPayload(request, stream: true,
            cacheAllowed: await AllowsAnthropicCacheAsync(request, connection, ct));
        using var httpRequest = NewAnthropicRequest(connection, payload, request);
        using var response = await SendProviderAsync(
            httpRequest, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessOrProviderErrorAsync(response, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        var content = new StringBuilder();
        var calls = new List<ProviderToolCall>();
        var callsJson = new JsonArray();
        var openTools = new Dictionary<int, (string Id, string Name, StringBuilder Args)>();
        // Tags de raciocínio inline / special tokens <|…|>: gateways
        // Anthropic-compatíveis podem repassar markup de modelos harmony.
        var markupContent = new ReasoningMarkupFilter();
        var markupReasoning = new ReasoningMarkupFilter(keepInnerText: true);
        var state = new AnthropicStreamState();

        await foreach (var (eventName, data) in ReadSseEventsAsync(reader, StreamIdleTimeout, ct))
        {
            if (Prop(data, ErrorKey) is { } errorNode)
            {
                throw MidStreamProviderError(errorNode);
            }
            await ProcessAnthropicEventAsync(
                eventName, data,
                new AnthropicStreamCtx(state, content, calls, callsJson,
                    openTools,
                    new ProviderStreamCtx(content, markupContent,
                        markupReasoning, onDelta, onReasoning)),
                ct);
        }

        // Fim do SSE: solta o que os filtros de markup seguraram.
        var anthropicTail = markupContent.Flush();
        if (anthropicTail.Length > 0)
        {
            content.Append(anthropicTail);
            if (onDelta is not null)
            {
                await onDelta(anthropicTail, ct);
            }
        }
        var anthropicTailReasoning = markupReasoning.Flush()
            + markupContent.TakeReasoning();
        if (anthropicTailReasoning.Length > 0 && onReasoning is not null)
        {
            await onReasoning(anthropicTailReasoning, ct);
        }

        return new ProviderCompletion(
            content.ToString(), calls, callsJson.ToJsonString(),
            Usage: state.ToUsage(),
            FinishReason: state.StopReason);
    }

    /// <summary>Estado mutável do round streamed Anthropic.</summary>
    private sealed class AnthropicStreamState
    {
        public string? StopReason { get; set; }

        // SPEC-20261103-providers-usage-tokens RF-001: message_start.usage
        // alimenta input/cache; message_delta.usage traz output acumulado
        // — o último valor vence.
        public int? InputTokens { get; set; }
        public int? OutputTokens { get; set; }
        public int? CacheReadTokens { get; set; }
        public int? CacheWriteTokens { get; set; }

        /// <summary>
        /// Converte o objeto atual para uso.
        /// </summary>
        public ProviderUsage? ToUsage() =>
            InputTokens is null && OutputTokens is null
            && CacheReadTokens is null && CacheWriteTokens is null
                ? null
                : WithAnthropicBillable(new ProviderUsage(
                    InputTokens ?? 0, OutputTokens ?? 0,
                    CachedTokens: CacheReadTokens,
                    CacheWriteTokens: CacheWriteTokens));
    }

    /// <summary>Normalização Anthropic pinada (RF-008): input billable é a
    /// soma das três buckets — input_tokens exclui cache no contrato.</summary>
    private static ProviderUsage WithAnthropicBillable(ProviderUsage usage)
    {
        var (bi, bo) = BillableUsageNormalizer.Anthropic(usage);
        return usage with { BillableInputTokens = bi, BillableOutputTokens = bo };
    }

    /// <summary>usage da Messages API: input/output + campos de cache
    /// (SPEC-20261103-providers-usage-tokens RF-001).</summary>
    private static ProviderUsage? ParseAnthropicUsage(JsonNode? root)
    {
        var u = Prop(root, UsageKey);
        var input = IntNum(Prop(u, "input_tokens"));
        var output = IntNum(Prop(u, "output_tokens"));
        if (input is null && output is null)
        {
            return null;
        }
        var cacheRead = IntNum(Prop(u, "cache_read_input_tokens"));
        var cacheWrite = IntNum(Prop(u, "cache_creation_input_tokens"));
        return WithAnthropicBillable(new ProviderUsage(input ?? 0, output ?? 0,
            CachedTokens: cacheRead,
            CacheWriteTokens: cacheWrite));
    }

    /// <summary>usageMetadata do Gemini: prompt/candidates/thoughts/cached
    /// (SPEC-20261103-providers-usage-tokens RF-002).</summary>
    private static ProviderUsage? ParseGoogleUsage(JsonNode? root)
    {
        var u = Prop(root, "usageMetadata");
        var prompt = IntNum(Prop(u, "promptTokenCount"));
        var candidates = IntNum(Prop(u, "candidatesTokenCount"));
        if (prompt is null && candidates is null)
        {
            return null;
        }
        var thoughts = IntNum(Prop(u, "thoughtsTokenCount"));
        var geminiUsage = new ProviderUsage(prompt ?? 0, candidates ?? 0,
            ReasoningTokens: thoughts,
            CachedTokens: IntNum(Prop(u, "cachedContentTokenCount")));
        var (gbi, gbo) = BillableUsageNormalizer.Gemini(geminiUsage);
        return geminiUsage with
        {
            BillableInputTokens = gbi, BillableOutputTokens = gbo,
        };
    }

    /// <summary>Despacha um evento SSE do stream Anthropic por nome/tipo.</summary>
    private static async Task ProcessAnthropicEventAsync(
        string eventName, JsonNode? data, AnthropicStreamCtx actx,
        CancellationToken ct)
    {
        var state = actx.State;
        var calls = actx.Calls;
        var callsJson = actx.CallsJson;
        var openTools = actx.OpenTools;
        var index = IntNum(Prop(data, IndexKey)) ?? 0;
        var block = Prop(data, "content_block");
        if (eventName == "content_block_start"
            && Str(Prop(block, "type")) == "tool_use")
        {
            openTools[index] = (
                Str(Prop(block, "id")) ?? Guid.NewGuid().ToString("N"),
                Str(Prop(block, "name")) ?? string.Empty,
                new StringBuilder());
        }
        else if (eventName == "content_block_delta")
        {
            await ProcessAnthropicDeltaAsync(
                Prop(data, DeltaKey), index, openTools, actx.Sink, ct);
        }
        else if (eventName == "content_block_stop"
            && openTools.Remove(index, out var closed))
        {
            var args = closed.Args.ToString();
            if (args.Length == 0)
            {
                args = "{}";
            }
            calls.Add(new ProviderToolCall(closed.Id, closed.Name, args));
            callsJson.Add(new JsonObject
            {
                ["id"] = closed.Id,
                ["type"] = FunctionKey,
                [FunctionKey] = new JsonObject
                {
                    ["name"] = closed.Name,
                    [ArgumentsKey] = args,
                },
            });
        }
        else if (eventName == "message_start")
        {
            // usage inicial: input_tokens + campos de cache (RF-001).
            CaptureAnthropicUsage(Prop(data, MessageKey), state);
        }
        else if (eventName == "message_delta")
        {
            // message_delta carrega stop_reason ("end_turn"/MaxTokensKey) —
            // MaxTokensKey sinaliza truncamento para a continuação RF-003.
            if (Str(Prop(Prop(data, DeltaKey), "stop_reason")) is { Length: > 0 } sr)
            {
                state.StopReason = sr;
            }
            // usage.output_tokens acumulado — o último delta vence (RF-001).
            CaptureAnthropicUsage(data, state);
        }
    }

    /// <summary>Captura campos de usage Anthropic no estado do stream
    /// (input/cache em <c>message_start</c>; output acumulado em
    /// <c>message_delta</c>).</summary>
    private static void CaptureAnthropicUsage(JsonNode? node, AnthropicStreamState state)
    {
        var u = Prop(node, UsageKey);
        if (u is null)
        {
            return;
        }
        if (IntNum(Prop(u, "input_tokens")) is { } i)
        {
            state.InputTokens = i;
        }
        if (IntNum(Prop(u, "output_tokens")) is { } o)
        {
            state.OutputTokens = o;
        }
        if (IntNum(Prop(u, "cache_read_input_tokens")) is { } cr)
        {
            state.CacheReadTokens = cr;
        }
        if (IntNum(Prop(u, "cache_creation_input_tokens")) is { } cw)
        {
            state.CacheWriteTokens = cw;
        }
    }

    /// <summary>Despacha um <c>content_block_delta</c> por tipo de delta.</summary>
    private static async Task ProcessAnthropicDeltaAsync(
        JsonNode? delta,
        int index,
        Dictionary<int, (string Id, string Name, StringBuilder Args)> openTools,
        ProviderStreamCtx sink,
        CancellationToken ct)
    {
        var (content, markupContent, markupReasoning, onDelta, onReasoning) = sink;
        var deltaType = Str(Prop(delta, "type"));
        if (deltaType == "text_delta")
        {
            await EmitAnthropicTextAsync(
                delta, content, markupContent, onDelta, onReasoning, ct);
        }
        else if (deltaType == "thinking_delta")
        {
            await EmitAnthropicThinkingAsync(
                delta, markupReasoning, onReasoning, ct);
        }
        else if (deltaType == "input_json_delta"
            && openTools.TryGetValue(index, out var tool))
        {
            tool.Args.Append(Str(Prop(delta, "partial_json")));
        }
    }

    /// <summary>
    /// Emite texto no formato de streaming da Anthropic.
    /// </summary>
    private static async Task EmitAnthropicTextAsync(
        JsonNode? delta,
        StringBuilder content,
        ReasoningMarkupFilter markupContent,
        Func<string, CancellationToken, Task>? onDelta,
        Func<string, CancellationToken, Task>? onReasoning,
        CancellationToken ct)
    {
        var text = Str(Prop(delta, TextKey));
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        var visible = markupContent.Feed(text);
        if (visible.Length > 0)
        {
            content.Append(visible);
            if (onDelta is not null)
            {
                await onDelta(visible, ct);
            }
        }
        if (onReasoning is not null
            && markupContent.TakeReasoning() is { Length: > 0 } lifted)
        {
            await onReasoning(lifted, ct);
        }
    }

    /// <summary>Canal separado: thinking não entra no content da run.</summary>
    private static async Task EmitAnthropicThinkingAsync(
        JsonNode? delta,
        ReasoningMarkupFilter markupReasoning,
        Func<string, CancellationToken, Task>? onReasoning,
        CancellationToken ct)
    {
        var thinking = Str(Prop(delta, ThinkingKey));
        if (onReasoning is null || string.IsNullOrEmpty(thinking))
        {
            return;
        }
        var clean = markupReasoning.Feed(thinking);
        if (clean.Length > 0)
        {
            await onReasoning(clean, ct);
        }
    }

    // ---------------- Google AI Studio (Gemini API) ----------------

    /// <summary>
    /// Cria uma nova instância de Google solicitação.
    /// </summary>
    private static HttpRequestMessage NewGoogleRequest(
        ProviderConnection connection, string model, bool stream, JsonObject payload,
        ChatCompletionRequest? request = null)
    {
        var action = stream ? "streamGenerateContent" : "generateContent";
        var url = $"{TrimSlash(connection.BaseUrl)}/models/" +
            $"{Uri.EscapeDataString(model)}:{action}";
        if (stream)
        {
            url += "?alt=sse";
        }

        var httpRequest = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(
                payload.ToJsonString(), Encoding.UTF8, JsonMediaType),
        };
        if (!string.IsNullOrEmpty(connection.ApiKey))
        {
            httpRequest.Headers.Add("x-goog-api-key", connection.ApiKey);
        }
        if (request is not null)
        {
            ApplyExtraHeaders(httpRequest, request);
        }
        return httpRequest;
    }

    /// <summary>
    /// Converte a conversa OpenAI-shaped para o formato Gemini: <c>system</c> vira
    /// <c>systemInstruction</c>, assistant vira role <c>model</c>, tool_calls viram
    /// partes <c>functionCall</c>, tool results viram <c>functionResponse</c>
    /// (agrupados num turno user) e tools viram <c>functionDeclarations</c>.
    /// </summary>
    private static JsonObject BuildGooglePayload(ChatCompletionRequest request)
    {
        var (system, contents) = BuildGoogleContents(request);

        var payload = new JsonObject
        {
            ["contents"] = new JsonArray(contents.Cast<JsonNode>().ToArray()),
        };
        if (system.Count > 0)
        {
            payload["systemInstruction"] = new JsonObject
            {
                [PartsKey] = new JsonArray(
                    new JsonObject { [TextKey] = string.Join("\n", system) }),
            };
        }

        if (request.Tools is { Count: > 0 })
        {
            var declarations = BuildGoogleDeclarations(request.Tools);
            if (declarations.Count > 0)
            {
                payload[ToolsKey] = new JsonArray(
                    new JsonObject { ["functionDeclarations"] = declarations });
            }
        }

        // SPEC-20261103-gemini-native-tools RF-001: native_tools (csv em
        // params/model/variant/connection) → entries no tools[] junto das
        // functionDeclarations: google_search, code_execution, url_context.
        if (request.Params is not null
            && request.Params.TryGetValue("native_tools", out var nativeTools)
            && Str(ToJsonNode(nativeTools)) is { Length: > 0 } nativeCsv)
        {
            ApplyGoogleNativeTools(payload, nativeCsv);
        }

        if (request.Params is { Count: > 0 })
        {
            var config = BuildGoogleGenerationConfig(request.Params);
            if (config.Count > 0)
            {
                payload["generationConfig"] = config;
            }
        }
        StructuredOutputWireFormatter.Apply(payload, request, ProviderTypes.Google);

        return payload;
    }

    /// <summary>Acrescenta as tools nativas do Gemini (csv) ao tools[].</summary>
    private static void ApplyGoogleNativeTools(JsonObject payload, string nativeCsv)
    {
        var toolsArray = payload[ToolsKey] as JsonArray ?? new JsonArray();
        foreach (var tool in nativeCsv.Split(
                     [',', ';'],
                     StringSplitOptions.RemoveEmptyEntries
                     | StringSplitOptions.TrimEntries))
        {
            var key = tool.ToLowerInvariant() switch
            {
                "google_search" => "google_search",
                "code_execution" => "code_execution",
                "url_context" => "url_context",
                _ => null,
            };
            if (key is not null)
            {
                toolsArray.Add(new JsonObject { [key] = new JsonObject() });
            }
        }
        if (toolsArray.Count > 0)
        {
            payload[ToolsKey] = toolsArray;
        }
    }

    /// <summary>
    /// SPEC-20261103-gemini-context-caching RF-002/003: conexão com
    /// <c>context_caching</c> ativa e systemInstruction acima do threshold
    /// estimado → <c>cachedContent</c> referenciando um cachedContents
    /// criado/reusado (system sai do payload, conforme a API exige).
    /// Qualquer falha → degrade: request segue inline sem cache.
    /// </summary>
    private async Task TryApplyContextCacheAsync(
        ChatCompletionRequest request,
        ProviderConnection connection,
        JsonObject payload,
        CancellationToken ct)
    {
        if (contextCache is null || !GoogleContextCachingEnabled(connection))
        {
            return;
        }
        var sysText = Str(payload["systemInstruction"]?["parts"]?[0]?["text"]);
        if (string.IsNullOrEmpty(sysText)
            || EstimateTokens(sysText)
                < GoogleContextCachingMinTokens(connection))
        {
            return;
        }
        try
        {
            var name = await contextCache.ResolveAsync(
                connection, request.Model, sysText, ct);
            if (name is not null)
            {
                payload.Remove("systemInstruction");
                payload["cachedContent"] = name;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogGeminiContextCacheFailure(logger, ex);
        }
    }

    /// <summary>Flag <c>context_caching</c> por conexão (Settings) —
    /// bool true ou string "true".</summary>
    private static bool GoogleContextCachingEnabled(ProviderConnection conn) =>
        GoogleSettingFlag(conn, "context_caching");

    /// <summary>Flag booleana em <c>ProviderConnection.Settings</c> —
    /// aceita bool true ou string "true".</summary>
    private static bool GoogleSettingFlag(ProviderConnection conn, string key) =>
        conn.Settings?[key] is JsonValue v
            && ((v.TryGetValue<bool>(out var b) && b)
                || (v.TryGetValue<string>(out var s)
                    && string.Equals(s, "true",
                        StringComparison.OrdinalIgnoreCase)));

    /// <summary>Threshold configurável
    /// (<c>context_caching_min_tokens</c>, default ~4k tokens estimados).</summary>
    private static int GoogleContextCachingMinTokens(ProviderConnection conn) =>
        IntNum(conn.Settings?["context_caching_min_tokens"]) ?? 4096;

    /// <summary>Estimativa ~4 chars/token (heurística documentada — evita
    /// criar cache para prompts curtos).</summary>
    private static int EstimateTokens(string text) =>
        (int)Math.Ceiling(text.Length / 4.0);

    /// <summary>Mapeia cada mensagem para os <c>contents</c> Gemini, separando
    /// <c>systemInstruction</c> e populando o mapa id→nome das tool calls.</summary>
    private static (List<string> System, List<JsonObject> Contents)
        BuildGoogleContents(ChatCompletionRequest request)
    {
        var system = new List<string>();
        var contents = new List<JsonObject>();
        var toolNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in request.Messages)
        {
            if (m.Role == RoleSystem)
            {
                if (!string.IsNullOrWhiteSpace(m.Content))
                {
                    system.Add(m.Content);
                }
                continue;
            }

            if (m.ToolCallId is not null || m.Role == "tool")
            {
                AppendGoogleToolResponse(m, contents, toolNames);
                continue;
            }

            if (m.Role == RoleAssistant)
            {
                contents.Add(BuildGoogleModelContent(m, toolNames));
                continue;
            }

            contents.Add(new JsonObject
            {
                ["role"] = "user",
                [PartsKey] = new JsonArray(new JsonObject { [TextKey] = m.Content }),
            });
        }
        return (system, contents);
    }

    /// <summary>
    /// Anexa um <c>functionResponse</c>: entra no turno user anterior se ele
    /// já só carrega functionResponses (mesma rodada), senão abre um novo.
    /// </summary>
    private static void AppendGoogleToolResponse(
        ChatCompletionMessage m, List<JsonObject> contents, Dictionary<string, string> toolNames)
    {
        var part = new JsonObject
        {
            ["functionResponse"] = new JsonObject
            {
                ["name"] = toolNames.TryGetValue(m.ToolCallId ?? "", out var n)
                    ? n
                    : m.ToolCallId ?? "tool",
                ["response"] = new JsonObject
                {
                    [ResultKey] = m.Content,
                },
            },
        };
        if (contents.Count > 0
            && contents[^1]["role"]?.GetValue<string>() == "user"
            && contents[^1][PartsKey] is JsonArray prevParts
            && prevParts.All(p => p?["functionResponse"] is not null))
        {
            prevParts.Add(part);
        }
        else
        {
            contents.Add(new JsonObject
            {
                ["role"] = "user",
                [PartsKey] = new JsonArray(part),
            });
        }
    }

    /// <summary>
    /// Turno assistant → role <c>model</c>: text part + partes
    /// <c>functionCall</c> derivadas do <c>tool_calls</c> OpenAI-shaped.
    /// </summary>
    private static JsonObject BuildGoogleModelContent(
        ChatCompletionMessage m, Dictionary<string, string> toolNames)
    {
        var parts = new JsonArray();
        if (!string.IsNullOrEmpty(m.Content))
        {
            parts.Add(new JsonObject { [TextKey] = m.Content });
        }
        if (m.ToolCallsJson is not null)
        {
            foreach (var call in JsonNode.Parse(m.ToolCallsJson)!.AsArray())
            {
                if (BuildGoogleFunctionCallPart(call, toolNames) is { } part)
                {
                    parts.Add(part);
                }
            }
        }
        return new JsonObject { ["role"] = ModelKey, [PartsKey] = parts };
    }

    /// <summary>Uma tool call OpenAI-shaped → parte <c>functionCall</c> Gemini;
    /// <c>null</c> quando a call não traz nome.</summary>
    private static JsonObject? BuildGoogleFunctionCallPart(
        JsonNode? call, Dictionary<string, string> toolNames)
    {
        if (call is null)
        {
            return null;
        }
        var name = call[FunctionKey]?["name"]?.GetValue<string>();
        if (name is null)
        {
            return null;
        }
        var id = call["id"]?.GetValue<string>();
        if (id is not null)
        {
            toolNames[id] = name;
        }
        var argsRaw = call[FunctionKey]![ArgumentsKey];
        JsonNode? args;
        try
        {
            args = argsRaw is JsonValue s
                ? JsonNode.Parse(s.GetValue<string>())
                : argsRaw?.DeepClone();
        }
        catch (Exception)
        {
            args = new JsonObject();
        }
        return new JsonObject
        {
            ["functionCall"] = new JsonObject
            {
                ["name"] = name,
                ["args"] = args ?? new JsonObject(),
            },
        };
    }

    /// <summary>Converte as tools OpenAI-shaped em <c>functionDeclarations</c>.</summary>
    private static JsonArray BuildGoogleDeclarations(IReadOnlyList<JsonElement> toolDefs)
    {
        var declarations = new JsonArray();
        foreach (var tool in toolDefs)
        {
            var fn = JsonNode.Parse(tool.GetRawText())?[FunctionKey];
            var name = fn?["name"]?.GetValue<string>();
            if (name is null)
            {
                continue;
            }
            declarations.Add(new JsonObject
            {
                ["name"] = name,
                [DescriptionKey] = fn![DescriptionKey]?.GetValue<string>(),
                [ParametersKey] = fn[ParametersKey]?.DeepClone()
                    ?? new JsonObject { ["type"] = ObjectKey },
            });
        }
        return declarations;
    }

    /// <summary>Remapeia os params OpenAI para <c>generationConfig</c> do Gemini.</summary>
    private static JsonObject BuildGoogleGenerationConfig(
        IReadOnlyDictionary<string, object> parameters)
    {
        var config = new JsonObject();
        foreach (var (key, value) in parameters)
        {
            switch (key)
            {
                case TemperatureKey:
                    config[TemperatureKey] = ToJsonNode(value);
                    break;
                case TopPKey:
                    config["topP"] = ToJsonNode(value);
                    break;
                case TopKKey:
                    config["topK"] = ToJsonNode(value);
                    break;
                case MaxTokensKey:
                case "max_completion_tokens":
                    config["maxOutputTokens"] = ToJsonNode(value);
                    break;
                case "stop":
                    config["stopSequences"] = value is string s
                        ? new JsonArray(s)
                        : ToJsonNode(value);
                    break;
                // SPEC-20261103-gemini-native-tools RF-004: thinking_budget
                // → thinkingConfig (0=off, -1=dynamic — pass-through da API).
                case ThinkingBudgetKey:
                    if (IntNum(ToJsonNode(value)) is { } tb)
                    {
                        config["thinkingConfig"] = new JsonObject
                        {
                            ["thinkingBudget"] = tb,
                        };
                    }
                    break;
                case ReasoningEffortKey:
                    if (ReasoningEffortPolicy.TryParse(Str(ToJsonNode(value)), out var effort))
                    {
                        config["thinkingConfig"] = new JsonObject
                        {
                            ["thinkingBudget"] = CanonicalThinkingBudget(effort),
                        };
                    }
                    break;
            }
        }
        return config;
    }

    /// <summary>Parseia candidates[].content.parts: text + functionCall normalizados.</summary>
    private static ProviderCompletion ParseGoogleResponse(JsonNode? json)
    {
        var content = new StringBuilder();
        var reasoning = new StringBuilder();
        var calls = new List<ProviderToolCall>();
        var callsJson = new JsonArray();
        if (Prop(json, ErrorKey) is { } bufferedError)
        {
            throw MidStreamProviderError(bufferedError);
        }
        var parts = Prop(json, CandidatesKey) is JsonArray { Count: > 0 } c
            ? Prop(Prop(c[0], ContentKey), PartsKey) as JsonArray
            : null;
        foreach (var part in parts ?? [])
        {
            // RF-003: executableCode/codeExecutionResult viram blocos
            // demarcados no content (code_execution nativo do Gemini).
            if (GoogleExecBlock(part) is { } execBlock)
            {
                content.Append(execBlock);
                continue;
            }
            if (Str(Prop(part, TextKey)) is { } text)
            {
                // part.thought=true é raciocínio — não vai para o Content.
                var isThought = Prop(part, ThoughtKey) is JsonValue flag
                    && flag.TryGetValue<bool>(out var b) && b;
                if (isThought)
                {
                    reasoning.Append(text);
                }
                else
                {
                    content.Append(text);
                }
            }
            else if (Prop(part, "functionCall") is JsonObject call)
            {
                var id = Guid.NewGuid().ToString("N");
                var name = Str(Prop(call, "name")) ?? string.Empty;
                var args = Prop(call, "args")?.ToJsonString() ?? "{}";
                calls.Add(new ProviderToolCall(id, name, args));
                callsJson.Add(new JsonObject
                {
                    ["id"] = id,
                    ["type"] = FunctionKey,
                    [FunctionKey] = new JsonObject
                    {
                        ["name"] = name,
                        [ArgumentsKey] = args,
                    },
                });
            }
        }
        // Mesma sanitização dos caminhos OpenAI: markup inline nunca
        // alcança o Content persistido.
        var (cleanText, lifted) = ReasoningMarkupFilter.Extract(content.ToString());
        var (cleanThinking, _) = ReasoningMarkupFilter.Extract(
            reasoning.ToString(), keepInnerText: true);
        reasoning.Clear().Append(cleanThinking).Append(lifted);
        return new ProviderCompletion(
            cleanText + GoogleSourcesMarkdown(GoogleGroundingChunks(json)),
            calls, callsJson.ToJsonString(),
            reasoning.Length > 0 ? reasoning.ToString() : null,
            Usage: ParseGoogleUsage(json),
            FinishReason: Prop(json, CandidatesKey) is JsonArray { Count: > 0 } fc
                ? Str(Prop(fc[0], "finishReason")) : null);
    }

    /// <summary>
    /// Conclui Google de forma assíncrona.
    /// </summary>
    private async Task<(string Text, ProviderUsage? Usage)> CompleteGoogleAsync(
        ChatCompletionRequest request, ConnectionsConfig connections, CancellationToken ct)
    {
        var connection = FindTypedConnection(connections, ProviderTypes.Google);
        // SPEC-20261103-gemini-interactions-api RF-005: flag por conexão —
        // Interactions API quando on, generateContent (legacy) quando off.
        if (GoogleSettingFlag(connection, InteractionsApiKey))
        {
            var interactionsCompletion = await CompleteGoogleInteractionsWithToolsAsync(
                request, connection, ct);
            return (interactionsCompletion.Content, interactionsCompletion.Usage);
        }
        var payload = BuildGooglePayload(request);
        await TryApplyContextCacheAsync(request, connection, payload, ct);
        using var httpRequest = NewGoogleRequest(connection, request.Model, stream: false, payload, request);
        using var response = await httpClientFactory.CreateClient().SendAsync(httpRequest, ct);
        await EnsureSuccessOrProviderErrorAsync(response, ct);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        var completion = ParseGoogleResponse(json);
        return (completion.Content, completion.Usage);
    }

    /// <summary>
    /// Conclui Google with ferramentas de forma assíncrona.
    /// </summary>
    private async Task<ProviderCompletion> CompleteGoogleWithToolsAsync(
        ChatCompletionRequest request, ConnectionsConfig connections, CancellationToken ct)
    {
        var connection = FindTypedConnection(connections, ProviderTypes.Google);
        if (GoogleSettingFlag(connection, InteractionsApiKey))
        {
            return await CompleteGoogleInteractionsWithToolsAsync(request, connection, ct);
        }
        var payload = BuildGooglePayload(request);
        await TryApplyContextCacheAsync(request, connection, payload, ct);
        using var httpRequest = NewGoogleRequest(connection, request.Model, stream: false, payload, request);
        using var response = await httpClientFactory.CreateClient().SendAsync(httpRequest, ct);
        await EnsureSuccessOrProviderErrorAsync(response, ct);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        return ParseGoogleResponse(json);
    }

    /// <summary>Stream simples: text parts de cada chunk viram linhas <c>data:</c> OpenAI.</summary>
    private async IAsyncEnumerable<string> StreamGoogleAsync(
        ChatCompletionRequest request,
        ConnectionsConfig connections,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var connection = FindTypedConnection(connections, ProviderTypes.Google);
        if (GoogleSettingFlag(connection, InteractionsApiKey))
        {
            await foreach (var line in StreamGoogleInteractionsAsync(
                request, connection, ct))
            {
                yield return line;
            }
            yield break;
        }
        var payload = BuildGooglePayload(request);
        await TryApplyContextCacheAsync(request, connection, payload, ct);
        using var httpRequest = NewGoogleRequest(connection, request.Model, stream: true, payload, request);
        using var response = await SendProviderAsync(
            httpRequest, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessOrProviderErrorAsync(response, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        // Mesma sanitização dos demais providers: markup harmony <|…|> e
        // tags de raciocínio inline podem chegar dentro de parts.text.
        var markupContent = new ReasoningMarkupFilter();
        var markupReasoning = new ReasoningMarkupFilter(keepInnerText: true);

        await foreach (var (_, data) in ReadSseEventsAsync(reader, StreamIdleTimeout, ct))
        {
            if (Prop(data, ErrorKey) is { } errorNode)
            {
                throw MidStreamProviderError(errorNode);
            }
            var parts = Prop(data, CandidatesKey) is JsonArray { Count: > 0 } c
                ? Prop(Prop(c[0], ContentKey), PartsKey) as JsonArray
                : null;
            foreach (var part in parts ?? [])
            {
                if (BuildGoogleDelta(part, markupContent, markupReasoning)
                        is { Count: > 0 } delta)
                {
                    yield return $"data: {NewChunkDelta(delta).ToJsonString()}";
                }
            }
        }
        // Fim do SSE: solta o que os filtros seguraram antes do [DONE].
        if (BuildGoogleTailDelta(markupContent, markupReasoning)
                is { Count: > 0 } tailDelta)
        {
            yield return $"data: {NewChunkDelta(tailDelta).ToJsonString()}";
        }
        yield return SseDoneLine;
    }

    /// <summary>Uma part Gemini → delta OpenAI-shaped; <c>null</c>/vazio quando
    /// não há nada a emitir. <c>thought:true</c> = raciocínio do modelo →
    /// <c>delta.reasoning</c>; thinking e raciocínio extraído do content vão ao
    /// mesmo canal.</summary>
    private static JsonObject? BuildGoogleDelta(
        JsonNode? part,
        ReasoningMarkupFilter markupContent,
        ReasoningMarkupFilter markupReasoning)
    {
        var text = Str(Prop(part, TextKey));
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }
        var isThought = Prop(part, ThoughtKey) is JsonValue flag
            && flag.TryGetValue<bool>(out var b) && b;
        var filtered = isThought
            ? markupReasoning.Feed(text)
            : markupContent.Feed(text);
        var reasoning = markupContent.TakeReasoning();
        var delta = new JsonObject();
        if (isThought)
        {
            if (filtered.Length + reasoning.Length > 0)
            {
                delta[ReasoningKey] = filtered + reasoning;
            }
        }
        else
        {
            if (filtered.Length > 0)
            {
                delta[ContentKey] = filtered;
            }
            if (reasoning.Length > 0)
            {
                delta[ReasoningKey] = reasoning;
            }
        }
        return delta.Count > 0 ? delta : null;
    }

    /// <summary>
    /// Constrói Google tail alteração incremental.
    /// </summary>
    private static JsonObject? BuildGoogleTailDelta(
        ReasoningMarkupFilter markupContent,
        ReasoningMarkupFilter markupReasoning)
    {
        var tail = markupContent.Flush();
        var reasoning = markupReasoning.Flush() + markupContent.TakeReasoning();
        var delta = new JsonObject();
        if (tail.Length > 0)
        {
            delta[ContentKey] = tail;
        }
        if (reasoning.Length > 0)
        {
            delta[ReasoningKey] = reasoning;
        }
        return delta.Count > 0 ? delta : null;
    }

    /// <summary>
    /// Cria uma nova instância de chunk alteração incremental.
    /// </summary>
    private static JsonObject NewChunkDelta(JsonObject delta) => new()
    {
        [ObjectKey] = "chat.completion.chunk",
        [ChoicesKey] = new JsonArray(new JsonObject
        {
            [IndexKey] = 0,
            [DeltaKey] = delta,
        }),
    };

    /// <summary>
    /// Round streamed Gemini: chunks trazem parts com text (deltas) ou
    /// functionCall (completo num chunk — Gemini não fragmenta args).
    /// </summary>
    private async Task<ProviderCompletion> StreamGoogleToolsAsync(
        ChatCompletionRequest request,
        ConnectionsConfig connections,
        Func<string, CancellationToken, Task>? onDelta,
        Func<string, CancellationToken, Task>? onReasoning,
        CancellationToken ct)
    {
        var connection = FindTypedConnection(connections, ProviderTypes.Google);
        if (GoogleSettingFlag(connection, InteractionsApiKey))
        {
            return await StreamGoogleInteractionsToolsAsync(
                request, connection, onDelta, onReasoning, ct);
        }
        var payload = BuildGooglePayload(request);
        await TryApplyContextCacheAsync(request, connection, payload, ct);
        using var httpRequest = NewGoogleRequest(connection, request.Model, stream: true, payload, request);
        using var response = await SendProviderAsync(
            httpRequest, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessOrProviderErrorAsync(response, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        var content = new StringBuilder();
        var calls = new List<ProviderToolCall>();
        var callsJson = new JsonArray();
        // Gateways Gemini-compatíveis (OmniRoute) podem repassar markup
        // harmony <|…|> e tags de raciocínio inline dentro de parts.text.
        var markupContent = new ReasoningMarkupFilter();
        var markupReasoning = new ReasoningMarkupFilter(keepInnerText: true);
        string? finishReason = null;
        // usageMetadata chega no(s) último(s) chunk(s) — o último lido
        // vence (SPEC-20261103-providers-usage-tokens RF-002).
        ProviderUsage? googleUsage = null;
        // groundingMetadata dos chunks alimenta a lista de fontes ao fim
        // (SPEC-20261103-gemini-native-tools RF-002).
        var grounding = new List<(string Uri, string Title)>();

        await foreach (var (_, data) in ReadSseEventsAsync(reader, StreamIdleTimeout, ct))
        {
            if (Prop(data, ErrorKey) is { } errorNode)
            {
                throw MidStreamProviderError(errorNode);
            }
            if (ParseGoogleUsage(data) is { } chunkUsage)
            {
                googleUsage = chunkUsage;
            }
            grounding.AddRange(GoogleGroundingChunks(data));
            if (Prop(data, CandidatesKey) is JsonArray { Count: > 0 } cand
                && Str(Prop(cand[0], "finishReason")) is { Length: > 0 } fr)
            {
                finishReason = fr;
            }
            var parts = Prop(data, CandidatesKey) is JsonArray { Count: > 0 } c
                ? Prop(Prop(c[0], ContentKey), PartsKey) as JsonArray
                : null;
            foreach (var part in parts ?? [])
            {
                await ProcessGooglePartAsync(
                    part, calls, callsJson,
                    new ProviderStreamCtx(content, markupContent,
                        markupReasoning, onDelta, onReasoning), ct);
            }
        }

        // Fim do SSE: solta o que os filtros de markup seguraram.
        var googleTail = markupContent.Flush();
        if (googleTail.Length > 0)
        {
            content.Append(googleTail);
            if (onDelta is not null)
            {
                await onDelta(googleTail, ct);
            }
        }
        var googleTailReasoning = markupReasoning.Flush()
            + markupContent.TakeReasoning();
        if (googleTailReasoning.Length > 0 && onReasoning is not null)
        {
            await onReasoning(googleTailReasoning, ct);
        }

        // RF-002: fontes do grounding como lista markdown ao fim do
        // content (canal de sources formal é design separado).
        var sourcesText = GoogleSourcesMarkdown(grounding);
        if (sourcesText.Length > 0)
        {
            content.Append(sourcesText);
            if (onDelta is not null)
            {
                await onDelta(sourcesText, ct);
            }
        }

        return new ProviderCompletion(
            content.ToString(), calls, callsJson.ToJsonString(),
            Usage: googleUsage,
            FinishReason: finishReason);
    }

    /// <summary>Parts <c>executableCode</c>/<c>codeExecutionResult</c> do
    /// code_execution nativo viram bloco demarcado no content (RF-003).</summary>
    private static string? GoogleExecBlock(JsonNode? part)
    {
        if (Prop(part, "executableCode") is JsonObject ec
            && Str(Prop(ec, "code")) is { Length: > 0 } code)
        {
            var lang = Str(Prop(ec, "language"))?.ToLowerInvariant() ?? "python";
            return $"\n\n```{lang}\n{code}\n```\n";
        }
        if (Prop(part, "codeExecutionResult") is JsonObject cer)
        {
            var outcome = Str(Prop(cer, "outcome")) ?? "OUTCOME_OK";
            var output = Str(Prop(cer, "output"));
            return $"\n\n> execução: {outcome}\n```\n{output}\n```\n";
        }
        return null;
    }

    /// <summary>Extrai (uri, title) dos groundingChunks web de um chunk/
    /// response Gemini (RF-002).</summary>
    private static IEnumerable<(string Uri, string Title)> GoogleGroundingChunks(
        JsonNode? node)
    {
        var cand = Prop(node, CandidatesKey) as JsonArray;
        var gm = cand is { Count: > 0 }
            ? Prop(cand[0], "groundingMetadata") : null;
        foreach (var chunk in Prop(gm, "groundingChunks") as JsonArray ?? [])
        {
            var web = Prop(chunk, "web");
            if (Str(Prop(web, "uri")) is { Length: > 0 } uri)
            {
                yield return (uri, Str(Prop(web, "title")) ?? uri);
            }
        }
    }

    /// <summary>Renderiza as fontes únicas do grounding como lista
    /// markdown (<c>**Fontes:**</c>); vazio quando não há chunks web.</summary>
    private static string GoogleSourcesMarkdown(
        IEnumerable<(string Uri, string Title)> chunks)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new StringBuilder();
        foreach (var (uri, title) in chunks)
        {
            if (seen.Add(uri))
            {
                list.Append($"\n- [{title}]({uri})");
            }
        }
        return list.Length > 0 ? "\n\n**Fontes:**" + list : string.Empty;
    }

    /// <summary>
    /// Processa um part de <c>candidates[].content.parts</c>: texto
    /// (content ou cadeia de raciocínio <c>thought</c>) ou
    /// <c>functionCall</c>.
    /// </summary>
    private static async Task ProcessGooglePartAsync(
        JsonNode? part,
        List<ProviderToolCall> calls,
        JsonArray callsJson,
        ProviderStreamCtx sink,
        CancellationToken ct)
    {
        var (content, markupContent, markupReasoning, onDelta, onReasoning) = sink;
        // RF-003: partes de execução viram bloco demarcado no content.
        if (GoogleExecBlock(part) is { } execBlock)
        {
            content.Append(execBlock);
            if (onDelta is not null)
            {
                await onDelta(execBlock, ct);
            }
            return;
        }
        if (Str(Prop(part, TextKey)) is { } text)
        {
            await EmitGoogleTextPartAsync(
                part, text,
                new GoogleTextSink(
                    content, markupContent, markupReasoning,
                    onDelta, onReasoning),
                ct);
            return;
        }
        if (Prop(part, "functionCall") is JsonObject call)
        {
            var id = Guid.NewGuid().ToString("N");
            var name = Str(Prop(call, "name")) ?? string.Empty;
            var args = Prop(call, "args")?.ToJsonString() ?? "{}";
            calls.Add(new ProviderToolCall(id, name, args));
            callsJson.Add(new JsonObject
            {
                ["id"] = id,
                ["type"] = FunctionKey,
                [FunctionKey] = new JsonObject
                {
                    ["name"] = name,
                    [ArgumentsKey] = args,
                },
            });
        }
    }

    /// <summary><c>part.thought=true</c> é a cadeia de raciocínio do Gemini —
    /// antes vazava para o content persistido da resposta; texto comum alimenta
    /// o filtro de markup e emite <c>onDelta</c>/<c>onReasoning</c>.</summary>
    /// <summary>Destinos do texto emitido pelo Gemini (S107).</summary>
    private sealed record GoogleTextSink(
        StringBuilder Content,
        ReasoningMarkupFilter MarkupContent,
        ReasoningMarkupFilter MarkupReasoning,
        Func<string, CancellationToken, Task>? OnDelta,
        Func<string, CancellationToken, Task>? OnReasoning);

    /// <summary>
    /// Emite uma parte de texto no formato de streaming do Google.
    /// </summary>
    private static async Task EmitGoogleTextPartAsync(
        JsonNode? part,
        string text,
        GoogleTextSink sink,
        CancellationToken ct)
    {
        var (content, markupContent, markupReasoning, onDelta, onReasoning) = sink;
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        var isThought = Prop(part, ThoughtKey) is JsonValue flag
            && flag.TryGetValue<bool>(out var b) && b;
        if (isThought)
        {
            var cleanThought = markupReasoning.Feed(text);
            if (cleanThought.Length > 0 && onReasoning is not null)
            {
                await onReasoning(cleanThought, ct);
            }
            return;
        }
        var visible = markupContent.Feed(text);
        if (visible.Length > 0)
        {
            content.Append(visible);
            if (onDelta is not null)
            {
                await onDelta(visible, ct);
            }
        }
        if (onReasoning is not null
            && markupContent.TakeReasoning() is { Length: > 0 } lifted)
        {
            await onReasoning(lifted, ct);
        }
    }

    // ---------------- Google Interactions API ----------------
    // SPEC-20261103-gemini-interactions-api: wire novo do Google
    // (POST /interactions) roteado por Settings["interactions_api"] na
    // conexão — generateContent virou legacy na doc oficial e fica como
    // fallback. Steps tipados (thought/model_output/function_call) no lugar
    // de candidates/parts; stream:true → SSE step.start/delta/stop.
    // previous_interaction_id (stateful) e background ficam para a fase 2:
    // aqui o histórico completo viaja em cada request com store:false.

    /// <summary>Revisão exigida pela Interactions API no header
    /// <c>Api-Revision</c> (doc get-started.md — obrigatório no wire).</summary>
    private const string GoogleInteractionsApiRevision = "2026-05-20";

    /// <summary>Request da Interactions API: POST {base}/interactions com
    /// <c>x-goog-api-key</c> + <c>Api-Revision</c> — ausente/errado o gateway
    /// responde 4xx (a Ensure traduz em ProviderHttpException).</summary>
    private static HttpRequestMessage NewGoogleInteractionsRequest(
        ProviderConnection connection, JsonObject payload,
        ChatCompletionRequest? request = null)
    {
        var httpRequest = new HttpRequestMessage(
            HttpMethod.Post, $"{TrimSlash(connection.BaseUrl)}/interactions")
        {
            Content = new StringContent(
                payload.ToJsonString(), Encoding.UTF8, JsonMediaType),
        };
        if (!string.IsNullOrEmpty(connection.ApiKey))
        {
            httpRequest.Headers.Add("x-goog-api-key", connection.ApiKey);
        }
        httpRequest.Headers.Add("Api-Revision", GoogleInteractionsApiRevision);
        if (request is not null)
        {
            ApplyExtraHeaders(httpRequest, request);
        }
        return httpRequest;
    }

    /// <summary>
    /// Converte a conversa OpenAI-shaped para o wire da Interactions API:
    /// <c>system</c> → <c>system_instruction</c> top-level; user → steps
    /// <c>user_input</c>; assistant → <c>model_output</c> + um step
    /// <c>function_call</c> por tool_call; tool → <c>function_result</c> com o
    /// <c>call_id</c> do step original. Pergunta única colapsa para
    /// <c>input</c> string (forma canônica da doc). <c>store:false</c> marca
    /// o modo stateless — previous_interaction_id fica para a fase 2.
    /// </summary>
    private static JsonObject BuildGoogleInteractionsPayload(
        ChatCompletionRequest request, bool stream)
    {
        var (system, steps) = BuildGoogleInteractionsInput(request);
        // Pergunta única (um user_input com um part de texto) colapsa para
        // input string — forma canônica da doc; histórico vai como steps[].
        JsonNode input = steps.Count == 1
            && Str(Prop(steps[0], "type")) == "user_input"
            && Prop(steps[0], ContentKey) is JsonArray { Count: 1 } single
            && Str(Prop(single[0], TextKey)) is { } singleText
                ? JsonValue.Create(singleText)
                : new JsonArray(steps.Cast<JsonNode>().ToArray());
        var payload = new JsonObject
        {
            [ModelKey] = request.Model,
            ["input"] = input,
        };
        if (system.Count > 0)
        {
            payload["system_instruction"] = string.Join("\n", system);
        }
        payload["store"] = false;
        if (stream)
        {
            payload["stream"] = true;
        }
        var tools = BuildGoogleInteractionsTools(request);
        if (tools.Count > 0)
        {
            payload[ToolsKey] = tools;
        }
        if (request.Params is { Count: > 0 })
        {
            var config = BuildGoogleInteractionsGenerationConfig(request.Params);
            if (config.Count > 0)
            {
                payload["generation_config"] = config;
            }
        }
        StructuredOutputWireFormatter.Apply(
            payload, request, ProviderTypes.Google, googleInteractions: true);
        return payload;
    }

    /// <summary>Mapeia cada mensagem para os steps de input da Interactions,
    /// separando <c>system_instruction</c> e populando o mapa id→nome das
    /// tool calls (function_result ecoa o call_id do function_call).</summary>
    private static (List<string> System, List<JsonObject> Steps)
        BuildGoogleInteractionsInput(ChatCompletionRequest request)
    {
        var system = new List<string>();
        var steps = new List<JsonObject>();
        var toolNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in request.Messages)
        {
            if (m.Role == RoleSystem)
            {
                if (!string.IsNullOrWhiteSpace(m.Content))
                {
                    system.Add(m.Content);
                }
                continue;
            }

            if (m.ToolCallId is not null || m.Role == "tool")
            {
                steps.Add(new JsonObject
                {
                    ["type"] = "function_result",
                    ["name"] = toolNames.TryGetValue(m.ToolCallId ?? "", out var n)
                        ? n
                        : m.ToolCallId ?? "tool",
                    ["call_id"] = m.ToolCallId,
                    [ResultKey] = new JsonArray(new JsonObject
                    {
                        ["type"] = TextKey, [TextKey] = m.Content,
                    }),
                });
                continue;
            }

            if (m.Role == RoleAssistant)
            {
                AppendGoogleInteractionsModelSteps(m, steps, toolNames);
                continue;
            }

            steps.Add(new JsonObject
            {
                ["type"] = "user_input",
                [ContentKey] = new JsonArray(new JsonObject
                {
                    ["type"] = TextKey, [TextKey] = m.Content,
                }),
            });
        }
        return (system, steps);
    }

    /// <summary>Turno assistant → step <c>model_output</c> (texto) + steps
    /// <c>function_call</c> derivados do <c>tool_calls</c> OpenAI-shaped.</summary>
    private static void AppendGoogleInteractionsModelSteps(
        ChatCompletionMessage m, List<JsonObject> steps,
        Dictionary<string, string> toolNames)
    {
        if (!string.IsNullOrEmpty(m.Content))
        {
            steps.Add(new JsonObject
            {
                ["type"] = "model_output",
                [ContentKey] = new JsonArray(new JsonObject
                {
                    ["type"] = TextKey, [TextKey] = m.Content,
                }),
            });
        }
        if (m.ToolCallsJson is null)
        {
            return;
        }
        foreach (var call in JsonNode.Parse(m.ToolCallsJson)!.AsArray())
        {
            var name = Str(Prop(Prop(call, FunctionKey), "name"));
            if (name is null)
            {
                continue;
            }
            var id = Str(Prop(call, "id")) ?? Guid.NewGuid().ToString("N");
            toolNames[id] = name;
            JsonNode? args;
            try
            {
                var argsRaw = Prop(call, FunctionKey)?[ArgumentsKey];
                args = argsRaw is JsonValue s
                    ? JsonNode.Parse(s.GetValue<string>())
                    : argsRaw?.DeepClone();
            }
            catch (Exception)
            {
                args = new JsonObject();
            }
            steps.Add(new JsonObject
            {
                ["type"] = "function_call",
                ["id"] = id,
                ["name"] = name,
                [ArgumentsKey] = args ?? new JsonObject(),
            });
        }
    }

    /// <summary>Tools OpenAI-shaped → <c>{type:"function",…}</c>; natives do
    /// param <c>native_tools</c> → <c>{type:"google_search"|"code_execution"|
    /// "url_context"}</c> (entries diretas no tools[] do wire novo).</summary>
    private static JsonArray BuildGoogleInteractionsTools(
        ChatCompletionRequest request)
    {
        var tools = new JsonArray();
        if (request.Tools is { Count: > 0 })
        {
            foreach (var tool in request.Tools)
            {
                var fn = JsonNode.Parse(tool.GetRawText())?[FunctionKey];
                var name = Str(Prop(fn, "name"));
                if (name is null)
                {
                    continue;
                }
                tools.Add(new JsonObject
                {
                    ["type"] = FunctionKey,
                    ["name"] = name,
                    [DescriptionKey] = Str(Prop(fn, DescriptionKey)),
                    [ParametersKey] = Prop(fn, ParametersKey)?.DeepClone()
                        ?? new JsonObject { ["type"] = ObjectKey },
                });
            }
        }
        if (request.Params is not null
            && request.Params.TryGetValue("native_tools", out var nativeTools)
            && Str(ToJsonNode(nativeTools)) is { Length: > 0 } nativeCsv)
        {
            foreach (var tool in nativeCsv.Split(
                         [',', ';'],
                         StringSplitOptions.RemoveEmptyEntries
                         | StringSplitOptions.TrimEntries))
            {
                switch (tool.ToLowerInvariant())
                {
                    case "google_search":
                    case "code_execution":
                    case "url_context":
                        tools.Add(new JsonObject
                        {
                            ["type"] = tool.ToLowerInvariant(),
                        });
                        break;
                }
            }
        }
        return tools;
    }

    /// <summary>Params OpenAI → <c>generation_config</c> da Interactions API
    /// (snake_case: max_output_tokens/thinking_level/etc.).</summary>
    private static JsonObject BuildGoogleInteractionsGenerationConfig(
        IReadOnlyDictionary<string, object> parameters)
    {
        var config = new JsonObject();
        foreach (var (key, value) in parameters)
        {
            switch (key)
            {
                case TemperatureKey:
                    config[TemperatureKey] = ToJsonNode(value);
                    break;
                case TopPKey:
                    config[TopPKey] = ToJsonNode(value);
                    break;
                case TopKKey:
                    config[TopKKey] = ToJsonNode(value);
                    break;
                case MaxTokensKey:
                case "max_completion_tokens":
                    config["max_output_tokens"] = ToJsonNode(value);
                    break;
                case "stop":
                    config["stop_sequences"] = value is string s
                        ? new JsonArray(s)
                        : ToJsonNode(value);
                    break;
                // thinking_budget numérico passa direto (budget de tokens);
                // thinking_level (string low/high/…) é o campo novo da API.
                case ThinkingBudgetKey:
                    if (IntNum(ToJsonNode(value)) is { } tb)
                    {
                        config[ThinkingBudgetKey] = tb;
                    }
                    break;
                case ReasoningEffortKey:
                    if (ReasoningEffortPolicy.TryParse(Str(ToJsonNode(value)), out var effort))
                    {
                        if (effort == ReasoningEffort.None)
                        {
                            config[ThinkingBudgetKey] = 0;
                        }
                        else
                        {
                            config[ThinkingLevelKey] = ReasoningEffortPolicy.Canonical(effort);
                        }
                    }
                    break;
                case ThinkingLevelKey:
                    if (Str(ToJsonNode(value)) is { Length: > 0 } level)
                    {
                        config[ThinkingLevelKey] = level;
                    }
                    break;
            }
        }
        return config;
    }

    /// <summary>Parseia os <c>steps[]</c> da Interactions API:
    /// <c>model_output</c> → content (annotations url_citation → fontes),
    /// <c>thought</c> (summary) → reasoning, <c>function_call</c> →
    /// tool_calls OpenAI-shape cujo id é o call_id que o function_result
    /// ecoa de volta, e steps de server-side tools viram blocos/fontes.</summary>
    private static ProviderCompletion ParseGoogleInteractionsResponse(
        JsonNode? json)
    {
        if (Prop(json, ErrorKey) is { } bufferedError)
        {
            throw MidStreamProviderError(bufferedError);
        }
        var content = new StringBuilder();
        var reasoning = new StringBuilder();
        var calls = new List<ProviderToolCall>();
        var callsJson = new JsonArray();
        var sources = new List<(string Uri, string Title)>();
        foreach (var step in Prop(json, "steps") as JsonArray ?? [])
        {
            switch (Str(Prop(step, "type")))
            {
                case "model_output":
                    foreach (var part in Prop(step, ContentKey) as JsonArray ?? [])
                    {
                        if (Str(Prop(part, TextKey)) is { } text)
                        {
                            content.Append(text);
                        }
                        sources.AddRange(GoogleInteractionsCitations(part));
                    }
                    break;
                case ThoughtKey:
                    reasoning.Append(GoogleInteractionsThoughtText(step));
                    break;
                case "function_call":
                    var id = Str(Prop(step, "id"))
                        ?? Guid.NewGuid().ToString("N");
                    var name = Str(Prop(step, "name")) ?? string.Empty;
                    var args = Prop(step, ArgumentsKey)?.ToJsonString() ?? "{}";
                    calls.Add(new ProviderToolCall(id, name, args));
                    callsJson.Add(new JsonObject
                    {
                        ["id"] = id,
                        ["type"] = FunctionKey,
                        [FunctionKey] = new JsonObject
                        {
                            ["name"] = name,
                            [ArgumentsKey] = args,
                        },
                    });
                    break;
                default:
                    if (GoogleInteractionsExecBlock(step) is { } execBlock)
                    {
                        content.Append(execBlock);
                    }
                    sources.AddRange(GoogleInteractionsSources(step));
                    break;
            }
        }
        // Mesma sanitização dos demais caminhos: markup inline nunca alcança
        // o Content persistido.
        var (cleanText, lifted) = ReasoningMarkupFilter.Extract(content.ToString());
        var (cleanThinking, _) = ReasoningMarkupFilter.Extract(
            reasoning.ToString(), keepInnerText: true);
        reasoning.Clear().Append(cleanThinking).Append(lifted);
        return new ProviderCompletion(
            cleanText + GoogleSourcesMarkdown(sources),
            calls, callsJson.ToJsonString(),
            reasoning.Length > 0 ? reasoning.ToString() : null,
            Usage: ParseGoogleInteractionsUsage(json),
            FinishReason: Str(Prop(json, "status")));
    }

    /// <summary>Texto legível de um step <c>thought</c>: summary (quando
    /// thinking_summaries está on) ou parts de content — signature crua é
    /// metadado opaco, não raciocínio apresentável.</summary>
    private static string GoogleInteractionsThoughtText(JsonNode? step)
    {
        if (Str(Prop(step, "summary")) is { Length: > 0 } summary)
        {
            return summary;
        }
        var sb = new StringBuilder();
        foreach (var part in Prop(step, ContentKey) as JsonArray ?? [])
        {
            sb.Append(Str(Prop(part, TextKey))
                ?? Str(Prop(Prop(part, ContentKey), TextKey)));
        }
        return sb.ToString();
    }

    /// <summary>Annotations <c>url_citation</c> de uma part model_output →
    /// (uri, title) para a lista de fontes (mesmo formato do grounding).</summary>
    private static IEnumerable<(string Uri, string Title)>
        GoogleInteractionsCitations(JsonNode? part)
    {
        foreach (var ann in Prop(part, "annotations") as JsonArray ?? [])
        {
            if (Str(Prop(ann, "type")) == "url_citation"
                && Str(Prop(ann, "url")) is { Length: > 0 } url)
            {
                yield return (url, Str(Prop(ann, "title")) ?? url);
            }
        }
    }

    /// <summary>Steps <c>*_result</c> de server-side tools (google_search,
    /// url_context): extrai (uri, title) dos itens de result quando
    /// presentes.</summary>
    private static IEnumerable<(string Uri, string Title)>
        GoogleInteractionsSources(JsonNode? step)
    {
        if (Str(Prop(step, "type")) is not ("google_search_result"
            or "url_context_result"))
        {
            yield break;
        }
        foreach (var item in Prop(step, ResultKey) as JsonArray ?? [])
        {
            var uri = Str(Prop(item, "url")) ?? Str(Prop(item, "uri"));
            if (uri is { Length: > 0 })
            {
                yield return (uri, Str(Prop(item, "title")) ?? uri);
            }
        }
    }

    /// <summary>Steps <c>code_execution_call</c>/<c>code_execution_result</c>
    /// viram bloco demarcado no content (mesma convenção do path legacy).</summary>
    private static string? GoogleInteractionsExecBlock(JsonNode? step)
    {
        switch (Str(Prop(step, "type")))
        {
            case "code_execution_call":
                var args = Prop(step, ArgumentsKey);
                if (Str(Prop(args, "code")) is { Length: > 0 } code)
                {
                    var lang = Str(Prop(args, "language"))
                        ?.ToLowerInvariant() ?? "python";
                    return $"\n\n```{lang}\n{code}\n```\n";
                }
                return null;
            case "code_execution_result":
                var outcome = Str(Prop(step, "outcome")) ?? "OUTCOME_OK";
                var output = Str(Prop(step, "output"))
                    ?? Str(Prop(Prop(step, ResultKey) is JsonArray { Count: > 0 } r
                        ? r[0] : null, TextKey))
                    ?? Prop(step, ResultKey)?.ToJsonString();
                return $"\n\n> execução: {outcome}\n```\n{output}\n```\n";
            default:
                return null;
        }
    }

    /// <summary><c>usage</c> da Interactions API: total_input/output/
    /// thought/cached tokens — lido do objeto de resposta ou do evento
    /// <c>interaction.completed</c> (<c>interaction.usage</c>).</summary>
    private static ProviderUsage? ParseGoogleInteractionsUsage(JsonNode? root)
    {
        var u = Prop(root, UsageKey) ?? Prop(Prop(root, "interaction"), UsageKey);
        var input = IntNum(Prop(u, "total_input_tokens"));
        var output = IntNum(Prop(u, "total_output_tokens"));
        var thought = IntNum(Prop(u, "total_thought_tokens"));
        var cached = IntNum(Prop(u, "total_cached_tokens"));
        if (input is null && output is null && thought is null && cached is null)
        {
            return null;
        }
        var interactionsUsage = new ProviderUsage(input ?? 0, output ?? 0,
            ReasoningTokens: thought, CachedTokens: cached);
        var (ibi, ibo) = BillableUsageNormalizer.Gemini(interactionsUsage);
        return interactionsUsage with
        {
            BillableInputTokens = ibi, BillableOutputTokens = ibo,
        };
    }

    /// <summary>
    /// Conclui Google interactions with ferramentas de forma assíncrona.
    /// </summary>
    private async Task<ProviderCompletion> CompleteGoogleInteractionsWithToolsAsync(
        ChatCompletionRequest request, ProviderConnection connection,
        CancellationToken ct)
    {
        var payload = BuildGoogleInteractionsPayload(request, stream: false);
        using var httpRequest = NewGoogleInteractionsRequest(connection, payload, request);
        using var response = await httpClientFactory.CreateClient().SendAsync(httpRequest, ct);
        await EnsureSuccessOrProviderErrorAsync(response, ct);
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        return ParseGoogleInteractionsResponse(json);
    }

    /// <summary>Stream simples da Interactions API: <c>step.delta</c> de
    /// texto vira chunk OpenAI; <c>thought_summary</c>/<c>thought_signature</c>
    /// vai ao canal de reasoning; termina em [DONE].</summary>
    private async IAsyncEnumerable<string> StreamGoogleInteractionsAsync(
        ChatCompletionRequest request,
        ProviderConnection connection,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var payload = BuildGoogleInteractionsPayload(request, stream: true);
        using var httpRequest = NewGoogleInteractionsRequest(connection, payload, request);
        using var response = await SendProviderAsync(
            httpRequest, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessOrProviderErrorAsync(response, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        // Mesma sanitização do path legacy: markup harmony/tags inline podem
        // chegar dentro de delta.text via gateways compatíveis.
        var markupContent = new ReasoningMarkupFilter();
        var markupReasoning = new ReasoningMarkupFilter(keepInnerText: true);

        await foreach (var (eventName, data) in ReadSseEventsAsync(reader, StreamIdleTimeout, ct))
        {
            if (Prop(data, ErrorKey) is { } errorNode)
            {
                throw MidStreamProviderError(errorNode);
            }
            if (eventName != "step.delta")
            {
                continue;
            }
            if (BuildGoogleInteractionsDelta(data, markupContent, markupReasoning)
                    is { Count: > 0 } delta)
            {
                yield return $"data: {NewChunkDelta(delta).ToJsonString()}";
            }
        }
        if (BuildGoogleTailDelta(markupContent, markupReasoning)
                is { Count: > 0 } tailDelta)
        {
            yield return $"data: {NewChunkDelta(tailDelta).ToJsonString()}";
        }
        yield return SseDoneLine;
    }

    /// <summary>Um <c>step.delta</c> Interactions → delta OpenAI-shaped:
    /// <c>text</c> → content; <c>thought_summary</c>/<c>thought_signature</c>
    /// → reasoning; demais tipos (image/audio/arguments_delta) não emitem
    /// nada no stream simples.</summary>
    private static JsonObject? BuildGoogleInteractionsDelta(
        JsonNode? data,
        ReasoningMarkupFilter markupContent,
        ReasoningMarkupFilter markupReasoning)
    {
        var delta = Prop(data, DeltaKey);
        switch (Str(Prop(delta, "type")))
        {
            case TextKey:
                if (Str(Prop(delta, TextKey)) is not { Length: > 0 } text)
                {
                    return null;
                }
                var filtered = markupContent.Feed(text);
                var reasoning = markupContent.TakeReasoning();
                var chunk = new JsonObject();
                if (filtered.Length > 0)
                {
                    chunk[ContentKey] = filtered;
                }
                if (reasoning.Length > 0)
                {
                    chunk[ReasoningKey] = reasoning;
                }
                return chunk.Count > 0 ? chunk : null;
            case "thought_summary":
            case "thought_signature":
                var rtext = Str(Prop(Prop(delta, ContentKey), TextKey))
                    ?? Str(Prop(delta, TextKey))
                    ?? Str(Prop(delta, "signature"));
                if (string.IsNullOrEmpty(rtext))
                {
                    return null;
                }
                var filteredR = markupReasoning.Feed(rtext);
                return filteredR.Length > 0
                    ? new JsonObject { [ReasoningKey] = filteredR }
                    : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// Round streamed Interactions: <c>step.start</c> function_call abre o
    /// step (id/name), <c>arguments_delta</c> acumula o JSON dos args por
    /// index, <c>step.stop</c> fecha a call. Server-side tools viram
    /// blocos/fontes; usage vem no <c>interaction.completed</c>.
    /// </summary>
    private async Task<ProviderCompletion> StreamGoogleInteractionsToolsAsync(
        ChatCompletionRequest request,
        ProviderConnection connection,
        Func<string, CancellationToken, Task>? onDelta,
        Func<string, CancellationToken, Task>? onReasoning,
        CancellationToken ct)
    {
        var payload = BuildGoogleInteractionsPayload(request, stream: true);
        using var httpRequest = NewGoogleInteractionsRequest(connection, payload, request);
        using var response = await SendProviderAsync(
            httpRequest, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessOrProviderErrorAsync(response, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        var content = new StringBuilder();
        var calls = new List<ProviderToolCall>();
        var callsJson = new JsonArray();
        var markupContent = new ReasoningMarkupFilter();
        var markupReasoning = new ReasoningMarkupFilter(keepInnerText: true);
        var sources = new List<(string Uri, string Title)>();
        var openSteps = new Dictionary<int, OpenInteractionCall>();
        ProviderUsage? usage = null;
        string? finishReason = null;

        await foreach (var (eventName, data) in ReadSseEventsAsync(reader, StreamIdleTimeout, ct))
        {
            if (Prop(data, ErrorKey) is { } errorNode)
            {
                throw MidStreamProviderError(errorNode);
            }
            if (ParseGoogleInteractionsUsage(data) is { } chunkUsage)
            {
                usage = chunkUsage;
            }
            if (Str(Prop(Prop(data, "interaction"), "status"))
                    is { Length: > 0 } status)
            {
                finishReason = status;
            }
            var index = IntNum(Prop(data, IndexKey)) ?? -1;
            switch (eventName)
            {
                case "step.start":
                    await HandleStepStartAsync(
                        data, index, openSteps, content, onDelta, sources, ct);
                    break;
                case "step.delta":
                    await ProcessGoogleInteractionsDeltaAsync(
                        index, data, openSteps,
                        new GoogleInteractionsStreamSink(
                            content, markupContent, markupReasoning,
                            onDelta, onReasoning),
                        ct);
                    break;
                case "step.stop":
                    if (openSteps.Remove(index, out var done))
                    {
                        AppendInteractionCall(done, calls, callsJson);
                    }
                    break;
            }
        }
        // Stream encerrado sem step.stop (gateway cortou): fecha as calls
        // abertas com os args acumulados até ali.
        foreach (var leftover in openSteps.Values)
        {
            AppendInteractionCall(leftover, calls, callsJson);
        }

        var tail = markupContent.Flush();
        if (tail.Length > 0)
        {
            content.Append(tail);
            if (onDelta is not null)
            {
                await onDelta(tail, ct);
            }
        }
        var tailReasoning = markupReasoning.Flush()
            + markupContent.TakeReasoning();
        if (tailReasoning.Length > 0 && onReasoning is not null)
        {
            await onReasoning(tailReasoning, ct);
        }
        var sourcesText = GoogleSourcesMarkdown(sources);
        if (sourcesText.Length > 0)
        {
            content.Append(sourcesText);
            if (onDelta is not null)
            {
                await onDelta(sourcesText, ct);
            }
        }

        return new ProviderCompletion(
            content.ToString(), calls, callsJson.ToJsonString(),
            Usage: usage,
            FinishReason: finishReason);
    }

    /// <summary>Processa um <c>step.start</c>: abre function_call por index,
    /// emite bloco de execução server-side e coleta fontes.</summary>
    private static async Task HandleStepStartAsync(
        JsonNode? data,
        int index,
        Dictionary<int, OpenInteractionCall> openSteps,
        StringBuilder content,
        Func<string, CancellationToken, Task>? onDelta,
        List<(string Uri, string Title)> sources,
        CancellationToken ct)
    {
        var step = Prop(data, "step");
        if (Str(Prop(step, "type")) == "function_call")
        {
            var open = new OpenInteractionCall(
                Str(Prop(step, "id"))
                    ?? Guid.NewGuid().ToString("N"),
                Str(Prop(step, "name")) ?? string.Empty);
            if (Prop(step, ArgumentsKey) is JsonObject
                { Count: > 0 } presetArgs)
            {
                open.Args.Append(presetArgs.ToJsonString());
            }
            openSteps[index] = open;
        }
        else if (GoogleInteractionsExecBlock(step) is { } startExec)
        {
            content.Append(startExec);
            if (onDelta is not null)
            {
                await onDelta(startExec, ct);
            }
        }
        sources.AddRange(GoogleInteractionsSources(step));
    }

    /// <summary>Estado mutável de um step function_call aberto no stream.</summary>
    private sealed class OpenInteractionCall(string id, string name)
    {
        public string Id { get; } = id;
        public string Name { get; } = name;
        public StringBuilder Args { get; } = new();
    }

    /// <summary>Destinos do stream Interactions (content/reasoning).</summary>
    private sealed record GoogleInteractionsStreamSink(
        StringBuilder Content,
        ReasoningMarkupFilter MarkupContent,
        ReasoningMarkupFilter MarkupReasoning,
        Func<string, CancellationToken, Task>? OnDelta,
        Func<string, CancellationToken, Task>? OnReasoning);

    /// <summary>Processa um <c>step.delta</c>: text → content (+reasoning
    /// levantado do markup), thought_* → reasoning, arguments_delta →
    /// acumulado no step aberto em <paramref name="openSteps"/>.</summary>
    private static async Task ProcessGoogleInteractionsDeltaAsync(
        int index,
        JsonNode? data,
        Dictionary<int, OpenInteractionCall> openSteps,
        GoogleInteractionsStreamSink sink,
        CancellationToken ct)
    {
        var delta = Prop(data, DeltaKey);
        switch (Str(Prop(delta, "type")))
        {
            case TextKey:
                await ApplyTextDeltaAsync(delta, sink, ct);
                break;
            case "thought_summary":
            case "thought_signature":
                await ApplyThoughtDeltaAsync(delta, sink, ct);
                break;
            case "arguments_delta":
                if (openSteps.TryGetValue(index, out var fc)
                    && Str(Prop(delta, ArgumentsKey)) is { } argChunk)
                {
                    fc.Args.Append(argChunk);
                }
                break;
        }
    }

    /// <summary>Delta <c>text</c>: filtra markup → content/onDelta e
    /// reemite reasoning levantado pelo filtro.</summary>
    private static async Task ApplyTextDeltaAsync(
        JsonNode? delta, GoogleInteractionsStreamSink sink, CancellationToken ct)
    {
        if (Str(Prop(delta, TextKey)) is not { Length: > 0 } text)
        {
            return;
        }
        var filtered = sink.MarkupContent.Feed(text);
        if (filtered.Length > 0)
        {
            sink.Content.Append(filtered);
            if (sink.OnDelta is not null)
            {
                await sink.OnDelta(filtered, ct);
            }
        }
        if (sink.OnReasoning is not null
            && sink.MarkupContent.TakeReasoning() is { Length: > 0 } lifted)
        {
            await sink.OnReasoning(lifted, ct);
        }
    }

    /// <summary>Delta <c>thought_*</c>: extrai o texto do pensamento e
    /// emite em reasoning após o filtro de markup.</summary>
    private static async Task ApplyThoughtDeltaAsync(
        JsonNode? delta, GoogleInteractionsStreamSink sink, CancellationToken ct)
    {
        var rtext = Str(Prop(Prop(delta, ContentKey), TextKey))
            ?? Str(Prop(delta, TextKey))
            ?? Str(Prop(delta, "signature"));
        if (string.IsNullOrEmpty(rtext))
        {
            return;
        }
        var filteredR = sink.MarkupReasoning.Feed(rtext);
        if (filteredR.Length > 0 && sink.OnReasoning is not null)
        {
            await sink.OnReasoning(filteredR, ct);
        }
    }

    /// <summary>Fecha um step function_call: args acumulados (ou "{}" quando
    /// vazio) → <see cref="ProviderToolCall"/> + entry OpenAI-shaped.</summary>
    private static void AppendInteractionCall(
        OpenInteractionCall call,
        List<ProviderToolCall> calls,
        JsonArray callsJson)
    {
        var args = call.Args.Length > 0 ? call.Args.ToString() : "{}";
        calls.Add(new ProviderToolCall(call.Id, call.Name, args));
        callsJson.Add(new JsonObject
        {
            ["id"] = call.Id,
            ["type"] = FunctionKey,
            [FunctionKey] = new JsonObject
            {
                ["name"] = call.Name,
                [ArgumentsKey] = args,
            },
        });
    }

    /// <summary>Resolve a negociação structured-output do request efetivo sem executar completion.</summary>
    /// <param name="request">Requisição já enriquecida, com os campos internos JSON-ignored preenchidos.</param>
    /// <param name="userId">Usuário da requisição — resolve chaves BYOK quando habilitadas.</param>
    /// <param name="ct">Token de cancelamento.</param>
    public async Task<StructuredOutputNegotiation> NegotiateStructuredOutputAsync(
        ChatCompletionRequest request, string? userId = null, CancellationToken ct = default)
    {
        var (provider, connections, reported) = await ResolveEffectiveProviderAsync(
            request, await EffectiveConnectionsAsync(userId, ct), ct);
        request = ApplyProviderOverlay(request, provider, connections);
        return await ResolveStructuredOutputNegotiationAsync(
            request, provider, reported, connections, ct);
    }

    /// <summary>Aplica a decisão structured-output ao request interno.</summary>
    private async Task<ChatCompletionRequest> NormalizeStructuredOutputAsync(
        ChatCompletionRequest request, string provider, IReadOnlyList<string>? reported,
        ConnectionsConfig connections, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.StructuredOutputSchemaJson))
        {
            return request;
        }
        var decision = await ResolveStructuredOutputNegotiationAsync(
            request, provider, reported, connections, ct);
        return request with { StructuredOutputExecutionMode = decision.ExecutionMode };
    }

    /// <summary>Resolve perfil/compatibilidade structured-output com telemetria segura.</summary>
    private async Task<StructuredOutputNegotiation> ResolveStructuredOutputNegotiationAsync(
        ChatCompletionRequest request, string provider, IReadOnlyList<string>? reported,
        ConnectionsConfig connections, CancellationToken ct)
    {
        var (baseModel, _) = ModelVariantService.Split(request.Model);
        if (executionProfiles is null)
        {
            return new StructuredOutputNegotiation(
                null, StructuredOutputNegotiationPolicy.ProviderModeLocalFallback,
                "unsupported_capability", "unavailable");
        }
        var profile = await executionProfiles.ResolveAsync(
            provider, baseModel, reported, ct, connectionId: provider);
        var transportAvailable = StructuredOutputTransportAvailable(
            provider, baseModel, connections);
        var decision = StructuredOutputNegotiationPolicy.Negotiate(
            request.StructuredOutputSchemaJson, provider, profile.StructuredOutput,
            profile.StructuredOutputSource, transportAvailable);
        if (decision.ExecutionMode is null
            || decision.ExecutionMode != profile.StructuredOutput)
        {
            LogStructuredOutputNegotiation(
                logger, provider, baseModel, decision.ProviderMode, decision.Reason,
                decision.CapabilitySource);
        }
        return decision;
    }

    /// <summary>Ollama Cloud não suporta structured output; servidor local segue elegível.</summary>
    private static bool StructuredOutputTransportAvailable(
        string provider, string baseModel, ConnectionsConfig connections)
    {
        if (provider != ProviderTypes.Ollama)
        {
            return true;
        }
        if (baseModel.EndsWith(":cloud", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var baseUrl = FirstBaseUrl(connections);
        return !Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            || (!uri.Host.Equals("ollama.com", StringComparison.OrdinalIgnoreCase)
                && !uri.Host.EndsWith(".ollama.com", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Normaliza <c>reasoning_effort</c> contra o perfil de execução antes de
    /// qualquer serializador de provider. Decisões inválidas/desconhecidas
    /// removem o controle canônico; degradação registra apenas metadata segura.
    /// </summary>
    private async Task<ChatCompletionRequest> NormalizeReasoningEffortAsync(
        ChatCompletionRequest request, string provider, IReadOnlyList<string>? reported,
        CancellationToken ct)
    {
        if (executionProfiles is null
            || request.Params is null
            || !request.Params.TryGetValue(ReasoningEffortKey, out var raw))
        {
            return request;
        }

        var (baseModel, _) = ModelVariantService.Split(request.Model);
        var profile = await executionProfiles.ResolveAsync(
            provider, baseModel, reported, ct, connectionId: provider);
        var exactOnly = await config.GetAsync(ReasoningExactOnlyKey, false, ct);
        var decision = ReasoningEffortPolicy.Normalize(
            Str(ParamToJsonNode(raw)), profile, exactOnly);
        if (decision.Status != ReasoningEffortDecisionStatus.Exact)
        {
            var status = decision.Status.ToString().ToLowerInvariant();
            var requested = decision.Requested.HasValue
                ? ReasoningEffortPolicy.Canonical(decision.Requested.Value) : "invalid";
            var canonical = decision.CanonicalValue ?? "omitted";
            LogReasoningEffortDecision(
                logger, status, provider, baseModel,
                requested, canonical, profile.CapabilitySource, decision.Reason);
        }

        var normalized = new Dictionary<string, object>(request.Params);
        normalized.Remove(ReasoningEffortKey);
        normalized.Remove(ThinkingBudgetKey);
        normalized.Remove(ThinkingLevelKey);
        normalized.Remove("think");
        if (decision.Effective.HasValue)
        {
            normalized[ReasoningEffortKey] = decision.CanonicalValue!;
        }
        return request with { Params = normalized };
    }

    /// <summary>Budget canônico da gateway para serializers que só expõem
    /// budget numérico de thinking; clamps nativos continuam aplicando depois.</summary>
    private static int CanonicalThinkingBudget(ReasoningEffort effort) => effort switch
    {
        ReasoningEffort.Low => 1024,
        ReasoningEffort.Medium => 2048,
        ReasoningEffort.High => 4096,
        ReasoningEffort.XHigh => 8192,
        ReasoningEffort.Max => 16384,
        _ => 0,
    };

    /// <summary>
    /// Monta o payload chat-completions. <paramref name="provider"/> decide o
    /// formato das imagens (SPEC-20261013-chat-media-attachments RF-006):
    /// Ollama recebe <c>images: [base64]</c> ao lado do content string;
    /// OpenAI-compatible recebe <c>content</c> como array de partes
    /// <c>text</c> + <c>image_url</c> (data-url). Mensagem sem imagens
    /// mantém <c>content</c> string (compat).
    /// </summary>
    private static JsonObject BuildPayload(ChatCompletionRequest request, bool stream, string provider)
    {
        var payload = new JsonObject
        {
            [ModelKey] = request.Model,
            ["messages"] = new JsonArray(request.Messages
                .Select(m => BuildOpenAiMessage(m, provider))
                .ToArray()),
            ["stream"] = stream,
        };

        // OpenAI só envia `usage` no stream quando pedido (RF-004).
        if (stream && provider == ProviderTypes.OpenAi)
        {
            payload["stream_options"] = new JsonObject { ["include_usage"] = true };
        }

        if (request.Tools is { Count: > 0 })
        {
            payload[ToolsKey] = new JsonArray(request.Tools
                .Select(t => JsonNode.Parse(t.GetRawText()))
                .ToArray());
        }

        if (request.Params is not null)
        {
            foreach (var (key, value) in request.Params)
            {
                if (key == ReasoningEffortKey && provider == ProviderTypes.Ollama)
                {
                    if (ReasoningEffortPolicy.TryParse(Str(ParamToJsonNode(value)), out var effort))
                    {
                        payload["think"] = effort != ReasoningEffort.None;
                    }
                    continue;
                }
                if (IsInternalParam(key))
                {
                    continue;
                }
                payload[key] = ParamToJsonNode(value);
            }
        }

        // SPEC-20261018-model-variants: overlay de body resolvido por
        // variant — merge profundo por cima de params/messages/tools.
        if (request.ExtraBody is { Count: > 0 } overlay)
        {
            ModelVariantService.DeepMerge(payload, overlay);
        }
        StructuredOutputWireFormatter.Apply(payload, request, provider);

        return payload;
    }

    /// <summary>
    /// Mensagem OpenAI-shaped: assistant com markup DSML histórico é
    /// sanitizado, imagens seguem o formato do provider (Ollama
    /// <c>images</c> vs OpenAI parts <c>image_url</c>).
    /// </summary>
    internal static JsonNode BuildOpenAiMessage(ChatCompletionMessage m, string provider)
    {
        // Histórico pode conter markup DSML vazado de respostas
        // antigas (pré-filtro): devolvê-lo ao modelo induz a
        // re-emissão do formato — sanitiza o texto do assistant.
        var content = m.Role == RoleAssistant
            && m.Content.Contains("<｜DSML｜", StringComparison.Ordinal)
            ? DsmlToolCallFilter.Extract(m.Content).Text
            : m.Content;
        // Roles internas (ex.: marcador "compaction" do contexto) não
        // existem no contrato OpenAI — upstream rejeita com 400
        // ("role must be system, developer, user, assistant, tool, or
        // function"). Colapsa para "user": o relatório de contexto
        // segue chegando ao modelo (mesmo destino dos serializers
        // Anthropic/Gemini).
        var role = m.Role is "system" or "developer" or "user"
            or "assistant" or "tool" or "function"
            ? m.Role
            : "user";
        var node = new JsonObject
        {
            ["role"] = role,
            [ContentKey] = content,
        };
        if (m.Images is { Count: > 0 } images)
        {
            if (provider == ProviderTypes.Ollama)
            {
                node["images"] = new JsonArray(images
                    .Select(img => (JsonNode)JsonValue.Create(img.Base64Data))
                    .ToArray());
            }
            else
            {
                node[ContentKey] = BuildOpenAiImageParts(content, images);
            }
        }
        if (m.ToolCallId is not null)
        {
            node["tool_call_id"] = m.ToolCallId;
        }
        if (m.ToolCallsJson is not null)
        {
            node[ToolCallsKey] = JsonNode.Parse(m.ToolCallsJson);
        }
        return node;
    }

    /// <summary>Content multipart OpenAI: part text + partes image_url data-url.</summary>
    private static JsonArray BuildOpenAiImageParts(
        string content, IReadOnlyList<ChatImageData> images)
    {
        var parts = new JsonArray
        {
            new JsonObject
            {
                ["type"] = TextKey,
                [TextKey] = content,
            },
        };
        foreach (var img in images)
        {
            parts.Add(new JsonObject
            {
                ["type"] = "image_url",
                ["image_url"] = new JsonObject
                {
                    ["url"] = $"data:{img.MimeType};base64,{img.Base64Data}",
                },
            });
        }
        return parts;
    }

    /// <summary>Converte um param do request para <see cref="JsonNode"/>.</summary>
    private static JsonNode? ParamToJsonNode(object? value) => value switch
    {
        JsonElement e => JsonNode.Parse(e.GetRawText()),
        bool b => b,
        int i => i,
        long l => l,
        float f => f,
        double d => d,
        decimal m => m,
        string s => s,
        null => null,
        _ => JsonSerializer.SerializeToNode(value, JsonOptions),
    };

    /// <summary>
    /// Overlay da conexão tipada (SPEC-20261018-model-variants RF-004):
    /// <c>settings</c> semeiam <see cref="ChatCompletionRequest.Params"/>,
    /// <c>headers</c> viram <c>ExtraHeaders</c> e <c>body</c> <c>ExtraBody</c> —
    /// sempre na menor precedência (model/variant/persona vencem o provider).
    /// Sem conexão tipada do provider resolvido → request inalterado.
    /// </summary>
    private static ChatCompletionRequest ApplyProviderOverlay(
        ChatCompletionRequest request, string provider, ConnectionsConfig connections)
    {
        var conn = connections.ProvidersOrEmpty.FirstOrDefault(p =>
            string.Equals(p.Type, provider, StringComparison.OrdinalIgnoreCase));
        if (conn is null)
        {
            return request;
        }

        var merged = request;
        if (conn.Settings is { Count: > 0 } settings)
        {
            var p = new Dictionary<string, object>();
            foreach (var (key, value) in settings)
            {
                if (value is not null)
                {
                    p[key] = JsonSerializer.Deserialize<JsonElement>(value.ToJsonString());
                }
            }
            if (request.Params is not null)
            {
                foreach (var (key, value) in request.Params)
                {
                    p[key] = value;
                }
            }
            merged = merged with { Params = p };
        }
        if (conn.Headers is { Count: > 0 } headers)
        {
            var h = headers.ToDictionary(
                kv => kv.Key,
                kv => kv.Value?.GetValue<string>() ?? string.Empty,
                StringComparer.OrdinalIgnoreCase);
            if (request.ExtraHeaders is not null)
            {
                foreach (var (key, value) in request.ExtraHeaders)
                {
                    h[key] = value;
                }
            }
            merged = merged with { ExtraHeaders = h };
        }
        if (conn.Body is { Count: > 0 } body)
        {
            var b = (JsonObject)body.DeepClone();
            if (request.ExtraBody is not null)
            {
                ModelVariantService.DeepMerge(b, request.ExtraBody);
            }
            merged = merged with { ExtraBody = b };
        }
        return merged;
    }

    /// <summary>
    /// Headers extras de variant/overlay (RF-004) — nunca sobrescrevem
    /// Authorization nem Content-Type (proteção do canal autenticado).
    /// </summary>
    private static void ApplyExtraHeaders(
        HttpRequestMessage httpRequest, ChatCompletionRequest request)
    {
        if (request.ExtraHeaders is null)
        {
            return;
        }
        foreach (var (name, value) in request.ExtraHeaders)
        {
            if (string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            httpRequest.Headers.TryAddWithoutValidation(name, value);
        }
    }

    /// <summary>
    /// Seleciona o primeiro item de base URL.
    /// </summary>
    private static string? FirstBaseUrl(ConnectionsConfig connections) =>
        connections.OllamaBaseUrls.FirstOrDefault(u => !string.IsNullOrWhiteSpace(u));

    /// <summary>Heurística OmniRoute (mesma do ModelWarmer): URL aponta para
    /// o gateway, que já gerencia prompt-cache próprio → cache local off.</summary>
    private static bool IsOmniroute(string? baseUrl) =>
        baseUrl?.Contains("omniroute", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Conclui ollama de forma assíncrona.
    /// </summary>
    private async Task<(string Text, ProviderUsage? Usage)> CompleteOllamaAsync(
        ChatCompletionRequest request, ConnectionsConfig connections, CancellationToken ct)
    {
        var baseUrl = FirstBaseUrl(connections)
            ?? throw new InvalidOperationException(NoOllamaUrlMessage);

        var payload = BuildPayload(request, stream: false, ProviderTypes.Ollama);
        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Post, $"{TrimSlash(baseUrl)}/api/chat")
        {
            Content = new StringContent(
                payload.ToJsonString(), Encoding.UTF8, JsonMediaType),
        };
        ApplyExtraHeaders(httpRequest, request);
        using var response = await httpClientFactory.CreateClient()
            .SendAsync(httpRequest, ct);
        await EnsureSuccessOrProviderErrorAsync(response, ct);

        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        if (Prop(json, ErrorKey) is { } errorNode)
        {
            throw MidStreamProviderError(errorNode);
        }
        if (MaskedProviderError.EnvelopeText(json) is { } envText
            && MaskedProviderError.MatchesEnvelope(envText))
        {
            throw MaskedProviderError.As402(envText, midStream: false);
        }
        var content = Str(Prop(Prop(json, MessageKey), ContentKey)) ?? string.Empty;
        var ollamaUsage = ParseUsage(json, openAi: false);
        if (content.Length > 0
            && MaskedProviderError.MatchesContent(content)
            && ((ollamaUsage?.CompletionTokens ?? 0) <= 0
                || (content.Length <= MaskedProviderError.NoticeSizedMaxChars
                    && MaskedProviderError.MatchesStrongNotice(content))))
        {
            throw MaskedProviderError.As402(content, midStream: false);
        }
        return (content, ollamaUsage);
    }

    /// <summary>
    /// Conclui open IA de forma assíncrona.
    /// </summary>
    private async Task<(string Text, ProviderUsage? Usage)> CompleteOpenAiAsync(
        ChatCompletionRequest request, ConnectionsConfig connections, CancellationToken ct)
    {
        var (index, baseUrl) = FirstOpenAiConnection(connections);

        var payload = BuildPayload(request, stream: false, ProviderTypes.OpenAi);
        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Post, $"{TrimSlash(baseUrl)}/chat/completions")
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, JsonMediaType),
        };
        var apiKey = connections.OpenAiApiKeys.ElementAtOrDefault(index);
        if (!string.IsNullOrEmpty(apiKey))
        {
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue(BearerScheme, apiKey);
        }
        ApplyExtraHeaders(httpRequest, request);

        using var response = await httpClientFactory.CreateClient().SendAsync(httpRequest, ct);
        await EnsureSuccessOrProviderErrorAsync(response, ct);

        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        // Fake-200 (SPEC-20261118-masked-provider-failure): mesmas
        // camadas do ParseCompletionMessage — envelope de erro e aviso
        // de billing no content com usage zerado viram 402.
        if (Prop(json, ErrorKey) is { } errorNode)
        {
            throw MidStreamProviderError(errorNode);
        }
        if (MaskedProviderError.EnvelopeText(json) is { } envText
            && MaskedProviderError.MatchesEnvelope(envText))
        {
            throw MaskedProviderError.As402(envText, midStream: false);
        }
        var content = Prop(json, ChoicesKey) is JsonArray { Count: > 0 } arr
            ? Str(Prop(Prop(arr[0], MessageKey), ContentKey)) ?? string.Empty
            : string.Empty;
        var openAiUsage = ParseUsage(json, openAi: true);
        if (content.Length > 0
            && MaskedProviderError.MatchesContent(content)
            && ((openAiUsage?.CompletionTokens ?? 0) <= 0
                || (content.Length <= MaskedProviderError.NoticeSizedMaxChars
                    && MaskedProviderError.MatchesStrongNotice(content))))
        {
            throw MaskedProviderError.As402(content, midStream: false);
        }
        return (content, openAiUsage);
    }

    /// <summary>
    /// Executa o streaming de respostas do Ollama.
    /// </summary>
    private async IAsyncEnumerable<string> StreamOllamaAsync(
        ChatCompletionRequest request,
        ConnectionsConfig connections,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var baseUrl = FirstBaseUrl(connections)
            ?? throw new InvalidOperationException(NoOllamaUrlMessage);

        var payload = BuildPayload(request, stream: true, ProviderTypes.Ollama);
        MoveOllamaParamsToOptions(request, payload);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"{TrimSlash(baseUrl)}/api/chat")
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, JsonMediaType),
        };
        ApplyExtraHeaders(httpRequest, request);

        using var response = await SendProviderAsync(
            httpRequest, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessOrProviderErrorAsync(response, ct);

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        // Mesma sanitização dos caminhos OpenAI: modelos harmony no Ollama
        // (gpt-oss) emitem <|…|> e tags de raciocínio inline no NDJSON.
        var markupContent = new ReasoningMarkupFilter();
        var markupReasoning = new ReasoningMarkupFilter(keepInnerText: true);

        while (await ReadLineWithIdleAsync(reader, ct) is { } line)
        {
            if (ParseOllamaLine(line) is not { } node)
            {
                continue;
            }

            var done = Prop(node, "done") is JsonValue doneValue
                && doneValue.TryGetValue<bool>(out var doneFlag)
                && doneFlag;
            var (visible, reasoningText) = ComputeOllamaDeltas(
                node, done, markupContent, markupReasoning);
            yield return $"data: {BuildOllamaChunk(visible, reasoningText, done, request.Model).ToJsonString()}";

            if (done)
            {
                yield return SseDoneLine;
                yield break;
            }
        }

        // Stream truncado sem done:true: solta o que os filtros seguraram
        // antes do [DONE] — sufixo visível não pode se perder.
        var truncTail = markupContent.Flush();
        var truncReasoning = markupReasoning.Flush() + markupContent.TakeReasoning();
        if (truncTail.Length > 0 || truncReasoning.Length > 0)
        {
            yield return $"data: {BuildOllamaChunk(truncTail, truncReasoning, done: true, request.Model).ToJsonString()}";
        }

        yield return SseDoneLine;
    }

    /// <summary>Ollama aceita <c>options</c> em vez de parâmetros de topo:
    /// move os extras conhecidos para lá.</summary>
    private static void MoveOllamaParamsToOptions(
        ChatCompletionRequest request, JsonObject payload)
    {
        if (request.Params is not { Count: > 0 })
        {
            return;
        }
        var options = new JsonObject();
        foreach (var key in new[] { TemperatureKey, TopPKey, TopKKey, "num_predict", "repeat_penalty", "seed", "stop" }
            .Where(payload.ContainsKey))
        {
            payload.Remove(key, out var value);
            options[MapOllamaParam(key)] = value;
        }
        if (options.Count > 0)
        {
            payload["options"] = options;
        }
    }

    /// <summary>Parseia uma linha NDJSON; <c>null</c> para linha vazia,
    /// JSON inválido ou linha escalar (heartbeat "keepalive" etc.) — mesmo
    /// guarda do stream OpenAI (SPEC-20261019): pular em vez de quebrar o
    /// bridge com InvalidOperationException.</summary>
    private static JsonObject? ParseOllamaLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }
        try
        {
            return JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Extrai os deltas visível/raciocínio da linha. Modelos "think"
    /// do Ollama emitem <c>message.thinking</c> separado — soma o raciocínio
    /// extraído de tags inline no content; na linha final (<c>done</c>) solta
    /// o que os filtros seguraram.</summary>
    private static (string Visible, string Reasoning) ComputeOllamaDeltas(
        JsonObject node,
        bool done,
        ReasoningMarkupFilter markupContent,
        ReasoningMarkupFilter markupReasoning)
    {
        var message = Prop(node, MessageKey);
        var piece = Str(Prop(message, ContentKey));
        var visible = piece is null ? string.Empty : markupContent.Feed(piece);
        var reasoningText =
            (Str(Prop(message, ThinkingKey)) is { Length: > 0 } thinking
                ? markupReasoning.Feed(thinking) : string.Empty)
            + markupContent.TakeReasoning();
        if (done)
        {
            visible += markupContent.Flush();
            reasoningText += markupReasoning.Flush()
                + markupContent.TakeReasoning();
        }
        return (visible, reasoningText);
    }

    /// <summary>
    /// Monta um chunk <c>chat.completion.chunk</c> OpenAI-shaped a partir
    /// de uma linha NDJSON do Ollama (delta content + reasoning opcional).
    /// </summary>
    private static JsonObject BuildOllamaChunk(
        string visible, string reasoningText, bool done, string model)
    {
        var delta = new JsonObject
        {
            ["role"] = RoleAssistant,
            [ContentKey] = visible,
        };
        if (reasoningText.Length > 0)
        {
            delta[ReasoningKey] = reasoningText;
        }
        return new JsonObject
        {
            ["id"] = $"chatcmpl-{Guid.NewGuid():N}",
            [ObjectKey] = "chat.completion.chunk",
            ["created"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            [ModelKey] = model,
            [ChoicesKey] = new JsonArray(new JsonObject
            {
                [IndexKey] = 0,
                [DeltaKey] = delta,
                ["finish_reason"] = done ? "stop" : null,
            }),
        };
    }

    /// <summary>
    /// Mapeia ollama param.
    /// </summary>
    private static string MapOllamaParam(string key) => key switch
    {
        MaxTokensKey => "num_predict",
        _ => key,
    };

    /// <summary>
    /// Executa o streaming de respostas OpenAI-compatíveis.
    /// </summary>
    private async IAsyncEnumerable<string> StreamOpenAiAsync(
        ChatCompletionRequest request,
        ConnectionsConfig connections,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var (index, baseUrl) = FirstOpenAiConnection(connections);

        var payload = BuildPayload(request, stream: true, ProviderTypes.OpenAi);
        using var httpRequest = new HttpRequestMessage(
            HttpMethod.Post, $"{TrimSlash(baseUrl)}/chat/completions")
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, JsonMediaType),
        };

        var apiKey = connections.OpenAiApiKeys.ElementAtOrDefault(index);
        if (!string.IsNullOrEmpty(apiKey))
        {
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue(BearerScheme, apiKey);
        }
        ApplyExtraHeaders(httpRequest, request);

        using var response = await SendProviderAsync(
            httpRequest, HttpCompletionOption.ResponseHeadersRead, ct);
        await EnsureSuccessOrProviderErrorAsync(response, ct);

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        // Saneamento do texto do provider: DSML (tool calls markup) +
        // tags de raciocínio inline / special tokens <|…|> — no caminho
        // sem tools nada executa, mas o markup não pode poluir a UI.
        var dsmlContent = new DeltaFilterChain();
        var dsmlReasoning = new DeltaFilterChain(forReasoning: true);
        while (await ReadLineWithIdleAsync(reader, ct) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            if (line == SseDoneLine)
            {
                var tail = EmitDsmlTail(dsmlContent, dsmlReasoning);
                if (tail is not null)
                {
                    yield return tail;
                }
                yield return line;
                yield break;
            }

            yield return FilterOpenAiDeltaLine(line, dsmlContent, dsmlReasoning);
        }

        // Stream encerrado sem [DONE]: solta o que o filtro segurou.
        var orphanTail = EmitDsmlTail(dsmlContent, dsmlReasoning);
        if (orphanTail is not null)
        {
            yield return orphanTail;
        }
        if (dsmlContent.Calls.Count + dsmlReasoning.Calls.Count is > 0 and var dropped)
        {
            LogDsmlCallsDroppedNoTools(logger, dropped);
        }
    }

    /// <summary>
    /// Cadeia de saneamento de um campo de texto do delta: primeiro o
    /// filtro DSML (tool calls markup → <see cref="ProviderToolCall"/>),
    /// depois o <see cref="ReasoningMarkupFilter"/> (tags de raciocínio
    /// inline → canal reasoning; special tokens <c>&lt;|…|&gt;</c> →
    /// removidos). Com <paramref name="forReasoning"/> o canal já é de
    /// thinking — o texto interno das tags permanece na saída.
    /// </summary>
    private sealed class DeltaFilterChain
    {
        /// <summary>
        /// Inicializa uma nova instância da classe DeltaFilterChain.
        /// </summary>
        public DeltaFilterChain(bool forReasoning = false) =>
            Markup = new ReasoningMarkupFilter(keepInnerText: forReasoning);

        public DsmlToolCallFilter Dsml { get; } = new();
        public ReasoningMarkupFilter Markup { get; }

        /// <summary>Calls DSML extraídas do campo (só faz sentido no path
        /// com tools — sem tools viram apenas markup removido).</summary>
        public IReadOnlyList<ProviderToolCall> Calls => Dsml.Calls;

        /// <summary>
        /// Retorna feed de o item.
        /// </summary>
        public string Feed(string piece) => Markup.Feed(Dsml.Feed(piece));

        /// <summary>
        /// Descarrega a operação.
        /// </summary>
        public string Flush() => Markup.Feed(Dsml.Flush()) + Markup.Flush();
    }

    /// <summary>Passa content/reasoning de um chunk OpenAI pela cadeia
    /// DSML→markup e reemite a linha reescrita; raciocínio extraído de
    /// tags inline no content é promovido a <c>delta.reasoning</c>;
    /// linhas não-delta passam intactas.</summary>
    private static string FilterOpenAiDeltaLine(
        string line, DeltaFilterChain content, DeltaFilterChain reasoning)
    {
        if (!line.StartsWith(SseDataPrefix, StringComparison.Ordinal))
        {
            return line;
        }
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(line[SseDataPrefix.Length..]);
        }
        catch (JsonException)
        {
            return line;
        }
        if (node is not JsonObject
            || Prop(node, ChoicesKey) is not JsonArray { Count: > 0 } choices
            || choices[0] is not JsonObject first
            || first[DeltaKey] is not JsonObject delta)
        {
            return line;
        }
        var extracted = string.Empty;
        if (delta[ContentKey] is JsonValue c
            && c.TryGetValue<string>(out var s) && s.Length > 0)
        {
            delta[ContentKey] = content.Feed(s);
            extracted = content.Markup.TakeReasoning();
        }
        // reasoning_details[] é array de segmentos — bloco DSML dividido
        // entre elementos é raro; cobre os campos escalares (deepseek/omniroute).
        foreach (var field in new[] { "reasoning_content", ReasoningKey }
            .Where(f => delta[f] is JsonValue r
                && r.TryGetValue<string>(out var rs) && rs.Length > 0))
        {
            delta[field] = reasoning.Feed(delta[field]!.AsValue().GetValue<string>());
        }
        // Raciocínio extraído de tags inline no content sai pelo canal
        // próprio — merge com o reasoning já filtrado sem sobrescrever.
        if (extracted.Length > 0)
        {
            var existing = Str(Prop(delta, ReasoningKey)) ?? string.Empty;
            delta[ReasoningKey] = existing + extracted;
        }
        return $"data: {node.ToJsonString(JsonOptions)}";
    }

    /// <summary>Delta sintético final com o que os filtros seguraram no
    /// fim do stream (texto solto emite; raciocínio extraído de tags
    /// inline no content é promovido a <c>delta.reasoning</c>; markup
    /// truncado vira calls descartadas no caminho sem tools).</summary>
    private static string? EmitDsmlTail(
        DeltaFilterChain content, DeltaFilterChain reasoning)
    {
        var tail = content.Flush();
        var tailReasoning = reasoning.Flush() + content.Markup.TakeReasoning();
        if (tail.Length == 0 && tailReasoning.Length == 0)
        {
            return null;
        }
        var delta = new JsonObject();
        if (tail.Length > 0)
        {
            delta[ContentKey] = tail;
        }
        if (tailReasoning.Length > 0)
        {
            delta[ReasoningKey] = tailReasoning;
        }
        var chunk = new JsonObject
        {
            [ChoicesKey] = new JsonArray(new JsonObject
            {
                [IndexKey] = 0,
                [DeltaKey] = delta,
            }),
        };
        return $"data: {chunk.ToJsonString(JsonOptions)}";
    }

    /// <summary>
    /// Seleciona o primeiro item de open IA connection.
    /// </summary>
    private static (int Index, string BaseUrl) FirstOpenAiConnection(ConnectionsConfig connections)
    {
        for (var i = 0; i < connections.OpenAiBaseUrls.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(connections.OpenAiBaseUrls[i]))
            {
                return (i, connections.OpenAiBaseUrls[i]);
            }
        }

        throw new InvalidOperationException("Nenhuma conexão OpenAI configurada.");
    }

    /// <summary>
    /// Remove espaços ou excesso de slash.
    /// </summary>
    private static string TrimSlash(string url) => url.TrimEnd('/');

    /// <summary>
    /// Garante sucesso ou lança <see cref="ProviderHttpException"/> com
    /// <c>Retry-After</c> e recorte do corpo (SPEC-20261016-provider-
    /// resilience): o motor de retry precisa do header e da assinatura de
    /// context-overflow que o <c>EnsureSuccessStatusCode</c> descartava.
    /// </summary>
    private static async Task EnsureSuccessOrProviderErrorAsync(
        HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        string? body = null;
        try
        {
            body = await response.Content.ReadAsStringAsync(ct);
            if (body.Length > ProviderHttpException.MaxBodyChars)
            {
                body = body[..ProviderHttpException.MaxBodyChars];
            }
        }
        catch (Exception)
        {
            body = null;
        }

        var ra = response.Headers.RetryAfter;
        TimeSpan? retryAfter = ra?.Delta
            ?? (ra?.Date is { } when && when > DateTimeOffset.UtcNow
                ? when - DateTimeOffset.UtcNow : null);
        throw new ProviderHttpException(response.StatusCode, retryAfter, body);
    }
}

/// <summary>Resultado de uma completion com suporte a tool_calls.</summary>
/// <param name="Content">Texto final (pode ser vazio quando só há calls).</param>
/// <param name="ToolCalls">Chamadas de função pedidas pelo modelo.</param>
public sealed record ProviderCompletion(
    string Content,
    IReadOnlyList<ProviderToolCall> ToolCalls,
    string ToolCallsJson,
    /// <summary>Raciocínio do modelo (reasoning/thinking) quando o provider
    /// o expõe — nunca faz parte de <paramref name="Content"/>: vai para o
    /// canal próprio do stream e não deve ser persistido na mensagem.</param>
    string? Reasoning = null,
    /// <summary>Uso de tokens reportado pelo provider (RF-004 do SPEC
    /// agent-steps-usage); null quando o provider não informa — nunca
    /// estimado.</param>
    ProviderUsage? Usage = null,
    /// <summary>Motivo de parada reportado pelo provider (OpenAI
    /// <c>finish_reason</c>, Ollama <c>done_reason</c>, Anthropic
    /// <c>stop_reason</c>, Google <c>finishReason</c>) — <c>length</c>/
    /// <c>max_tokens</c>/<c>MAX_TOKENS</c> sinalizam resposta truncada para a
    /// continuação automática (SPEC-20261016-provider-resilience RF-003).</param>
    string? FinishReason = null,
    /// <summary>Intervenções determinísticas observadas em buffers parciais
    /// de tool calls no streaming (SPEC-20261205-stream-correction). Nunca
    /// contém arguments completos nem segredos.</summary>
    IReadOnlyList<StreamInterventionDecision>? StreamInterventions = null)
{
    /// <summary>Motivo terminal normalizado para decisões internas do loop;
    /// <see cref="FinishReason"/> permanece como evidência bruta do provider.</summary>
    public ProviderFinishKind FinishKind =>
        AgentStreamContract.NormalizeFinishReason(FinishReason);
}

/// <summary>Uso de tokens de uma completion (OpenAI usage / Ollama eval_count).</summary>
/// <param name="PromptTokens">Tokens do prompt (prompt_eval_count no Ollama).</param>
/// <param name="CompletionTokens">Tokens gerados (eval_count no Ollama).</param>
/// <param name="ReasoningTokens">Tokens de reasoning quando discriminados.</param>
/// <param name="CachedTokens">Tokens lidos de cache do provider
/// (<c>cache_read_input_tokens</c> Anthropic, <c>cachedContentTokenCount</c>
/// Gemini) — cobrados com desconto.</param>
/// <param name="CacheWriteTokens">Tokens gravados em cache
/// (<c>cache_creation_input_tokens</c> Anthropic).</param>
public sealed record ProviderUsage(
    int PromptTokens, int CompletionTokens, int? ReasoningTokens = null,
    int? CachedTokens = null, int? CacheWriteTokens = null,
    int? BillableInputTokens = null, int? BillableOutputTokens = null);

/// <summary>Chamada de função normalizada (Ollama/OpenAI).</summary>
/// <param name="Id">Id da chamada (echo em tool_call_id).</param>
/// <param name="Name">Nome da função.</param>
/// <param name="ArgumentsJson">Argumentos em JSON.</param>
/// <param name="OutputTruncated">True quando a completion terminou por
/// length/max tokens; usado internamente para não tratar arguments
/// estruturalmente reparáveis como semanticamente completos.</param>
/// <param name="InvocationId">Identidade canônica interna da invocação lógica,
/// atribuída pelo pipeline antes de gate/execução; nunca vem do provider.</param>
public sealed record ProviderToolCall(
    string Id, string Name, string ArgumentsJson, bool OutputTruncated = false,
    string? InvocationId = null)
{
    /// <summary>Classificação estrutural segura da call antes/depois do parser,
    /// sem carregar arguments nem conteúdo.</summary>
    public ToolCallParseKind ParseKind =>
        AgentStreamContract.ClassifyToolCallParse(Name, ArgumentsJson, OutputTruncated);
}

/// <summary>Modelo com proveniência no catálogo efetivo do usuário
/// (SPEC-20261104-model-visibility-gate RF-005).</summary>
/// <param name="Model">Modelo reportado pela conexão.</param>
/// <param name="Source"><c>global</c> (conexão do admin — sujeita ao gate),
/// <c>user</c> (conexão própria), <c>byok</c> (chave BYOK do usuário) ou
/// <c>workspace</c> (modelo custom).</param>
public sealed record SourcedModel(ModelInfo Model, string Source);

/// <summary>Modelo bloqueado pelo gate global do admin
/// (SPEC-20261104-model-visibility-gate RF-008): o usuário não tem fonte
/// própria do provider para contornar a denylist.</summary>
public sealed class ModelDisabledException : InvalidOperationException
{
    /// <summary>Monta a exceção com provider e id do modelo.</summary>
    public ModelDisabledException(string provider, string model)
        : base($"O modelo '{model}' ({provider}) está desabilitado pelo administrador.")
    {
        Provider = provider;
        Model = model;
    }

    /// <summary>Provider do modelo bloqueado.</summary>
    public string Provider { get; }
    /// <summary>Id do modelo bloqueado.</summary>
    public string Model { get; }
}
