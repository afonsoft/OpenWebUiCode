using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace OpenWebUI.Acp;

/// <summary>Erro retornado pelo cliente ACP numa response JSON-RPC.</summary>
internal sealed class AcpClientException(string message) : Exception(message);

/// <summary>
/// Host ACP v1: demultiplexa JSON-RPC stdio, controla sessões e traduz o
/// backend OpenWebUiCode sem implementar um segundo loop agêntico.
/// </summary>
internal sealed class AcpHost
{
    private const string CancelledStopReason = "cancelled";
    private const string OutcomeProperty = "outcome";
    private const int AuthRequired = -32000;
    private const int SessionBusy = -32002;
    private readonly HttpClient _http;
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);
    private readonly System.Threading.Lock _outGate = new();
    private readonly Action<object>? _sendSink;
    private readonly ConcurrentDictionary<string, AcpSessionState> _sessions = new();
    private readonly ConcurrentDictionary<string, PendingClientRequest> _pendingClientRequests = new();
    private readonly ConcurrentDictionary<int, Task> _backgroundTasks = new();
    private int _nextClientRequestId;
    private int _nextBackgroundTaskId;
    private bool _clientCanReadTextFile;
    private static readonly TimeSpan DefaultPermissionTimeout = TimeSpan.FromMinutes(6);
    private readonly TimeSpan _permissionTimeout;

    /// <summary>Token Bearer exigido pelos métodos que criam/usam sessões.</summary>
    private string? Token { get; }

    /// <summary>Inicializa o host com a URL base do backend.</summary>
    public AcpHost(string baseUrl, string? token)
        : this(new HttpClient { BaseAddress = new Uri(baseUrl) }, token, null)
    {
    }

    /// <summary>Construtor testável com HttpClient e sink de saída injetados.</summary>
    internal AcpHost(
        HttpClient http, string? token, Action<object>? sendSink,
        TimeSpan? permissionTimeout = null)
    {
        Token = token;
        _http = http;
        _sendSink = sendSink;
        _permissionTimeout = permissionTimeout ?? DefaultPermissionTimeout;
        if (!string.IsNullOrEmpty(token)
            && _http.DefaultRequestHeaders.Authorization is null)
        {
            _http.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", token);
        }
    }

    /// <summary>Escreve uma linha JSON-RPC em stdout de forma serializada.</summary>
    public void Send(object msg)
    {
        if (_sendSink is not null)
        {
            _sendSink(msg);
            return;
        }
        lock (_outGate)
        {
            Console.Out.WriteLine(JsonSerializer.Serialize(msg, _jsonOptions));
            Console.Out.Flush();
        }
    }

    /// <summary>Envia uma response de sucesso.</summary>
    private void Reply(JsonElement? id, object result) =>
        Send(new { jsonrpc = "2.0", id, result });

    /// <summary>Envia uma response de erro.</summary>
    public void ReplyError(JsonElement? id, int code, string message) =>
        Send(new
        {
            jsonrpc = "2.0",
            id,
            error = new { code, message = AcpRunTranslator.SanitizeError(message) },
        });

    /// <summary>RPC ao API interno (POST /api/v1/rpc).</summary>
    public async Task<JsonElement?> RpcAsync(
        string method, object? parms, CancellationToken ct)
    {
        var resp = await _http.PostAsJsonAsync("/api/v1/rpc",
            new { jsonrpc = "2.0", id = 1, method, @params = parms },
            _jsonOptions, ct);
        var doc = await resp.Content.ReadFromJsonAsync<JsonElement>(
            _jsonOptions, ct);
        if (doc.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        if (doc.TryGetProperty("error", out var err))
        {
            var msg = err.TryGetProperty("message", out var m)
                ? m.GetString() : "rpc error";
            throw new InvalidOperationException(msg);
        }
        return doc.TryGetProperty("result", out var r) ? r.Clone() : null;
    }

    /// <summary>Despacha um método JSON-RPC de entrada para o handler —
    /// requests com id respondem; notifications sem id só executam;
    /// método desconhecido com id recebe -32601.</summary>
    private async Task DispatchMethodAsync(
        string method, JsonElement? id, JsonElement? parms)
    {
        switch (method)
        {
            case "initialize" when id is not null:
                HandleInitialize(id, parms);
                break;
            case "auth/status" when id is not null:
                Reply(id, new
                {
                    state = string.IsNullOrWhiteSpace(Token)
                        ? "unauthenticated"
                        : "authenticated",
                    accounts = Array.Empty<object>(),
                });
                break;
            case "session/new" when id is not null:
                await NewSessionAsync(id, parms);
                break;
            case "session/prompt" when id is not null:
                StartPrompt(id.Value, parms);
                break;
            case "session/cancel":
                CancelSession(parms);
                break;
            case "session/close" when id is not null:
                await CloseSessionAsync(id, parms);
                break;
            case "$/cancel_request":
                CancelIncomingRequest(parms);
                break;
            case "cancel":
                CancelSession(parms);
                if (id is not null)
                {
                    Reply(id, new { });
                }
                break;
            default:
                if (id is not null)
                {
                    ReplyError(id, -32601, $"Method not found: {method}");
                }
                break;
        }
    }

    /// <summary>Processa um frame JSON-RPC de entrada.</summary>
    public async Task HandleMessageAsync(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            ReplyError(null, -32600, "Invalid Request");
            return;
        }

        var hasMethod = root.TryGetProperty("method", out var methodNode);
        if (!hasMethod)
        {
            if (IsValidClientResponse(root))
            {
                HandleClientResponse(root);
            }
            return;
        }
        if (methodNode.ValueKind != JsonValueKind.String)
        {
            return;
        }

        var method = methodNode.GetString() ?? string.Empty;
        JsonElement? id = root.TryGetProperty("id", out var idNode)
            ? idNode.Clone()
            : null;
        JsonElement? parms = root.TryGetProperty("params", out var parmsNode)
            ? parmsNode.Clone()
            : null;

        try
        {
            await DispatchMethodAsync(method, id, parms);
        }
        catch (AcpInvalidParamsException ex)
        {
            if (id is not null)
            {
                ReplyError(id, -32602, ex.Message);
            }
        }
        catch (Exception ex)
        {
            if (id is not null)
            {
                ReplyError(id, -32603, ex.Message);
            }
        }
    }

    /// <summary>Aguarda prompts em background — usado por testes e shutdown.</summary>
    internal async Task WaitForBackgroundAsync()
    {
        while (true)
        {
            var tasks = _backgroundTasks.Values.ToArray();
            if (tasks.Length == 0)
            {
                return;
            }
            await Task.WhenAll(tasks);
        }
    }

    /// <summary>Shutdown best-effort: cliente desconectado nunca aprova e runs ativas recebem stop.</summary>
    public async Task ShutdownAsync()
    {
        foreach (var session in _sessions.Values)
        {
            string? runId;
            CancellationTokenSource? cts;
            lock (session.Gate)
            {
                runId = session.ActiveRunId;
                cts = session.TurnCts;
                session.CancelRequested = true;
            }
            if (runId is not null)
            {
                await StopRunBestEffortAsync(session.SessionId, runId);
            }
            CancelPendingRequests(session.SessionId);
            try
            {
                if (cts is not null)
                {
                    await cts.CancelAsync();
                }
            }
            catch (ObjectDisposedException)
            {
                // Turno já finalizado.
            }
        }

        var tasks = _backgroundTasks.Values.ToArray();
        if (tasks.Length > 0)
        {
            await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(TimeSpan.FromSeconds(2)));
        }
    }

    private void HandleInitialize(JsonElement? id, JsonElement? parms)
    {
        if (parms is { ValueKind: JsonValueKind.Object } p
            && p.TryGetProperty("protocolVersion", out var version)
            && (version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var n)
                || n < 0
                || n > ushort.MaxValue))
        {
            ReplyError(id, -32602, "protocolVersion deve ser um inteiro uint16");
            return;
        }

        _clientCanReadTextFile = parms is { ValueKind: JsonValueKind.Object } pp
            && pp.TryGetProperty("clientCapabilities", out var caps)
            && caps.ValueKind == JsonValueKind.Object
            && caps.TryGetProperty("fs", out var fs)
            && fs.ValueKind == JsonValueKind.Object
            && fs.TryGetProperty("readTextFile", out var read)
            && read.ValueKind == JsonValueKind.True;

        Reply(id, new
        {
            protocolVersion = 1,
            agentCapabilities = new
            {
                loadSession = false,
                promptCapabilities = new
                {
                    image = false,
                    audio = false,
                    embeddedContext = false,
                },
                mcpCapabilities = new { http = false, sse = false },
                sessionCapabilities = new
                {
                    close = new { },
                },
                auth = new
                {
                    status = new { },
                },
            },
            authMethods = Array.Empty<object>(),
            agentInfo = new { name = "open-webui", version = "1.0" },
        });
    }

    private bool RequireAuth(JsonElement? id)
    {
        if (!string.IsNullOrWhiteSpace(Token))
        {
            return true;
        }
        ReplyError(id, AuthRequired, "Authentication required");
        return false;
    }

    private async Task NewSessionAsync(JsonElement? id, JsonElement? parms)
    {
        if (!RequireAuth(id))
        {
            return;
        }
        if (parms is not { ValueKind: JsonValueKind.Object } p)
        {
            ReplyError(id, -32602, "params: cwd e mcpServers são obrigatórios");
            return;
        }
        var cwd = p.TryGetProperty("cwd", out var cwdNode)
            && cwdNode.ValueKind == JsonValueKind.String
            ? cwdNode.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(cwd) || !IsAbsoluteWorkspacePath(cwd))
        {
            ReplyError(id, -32602, "cwd deve ser um caminho absoluto");
            return;
        }
        if (!p.TryGetProperty("mcpServers", out var servers)
            || servers.ValueKind != JsonValueKind.Array)
        {
            ReplyError(id, -32602, "mcpServers deve ser um array");
            return;
        }
        if (servers.GetArrayLength() != 0)
        {
            ReplyError(id, -32602,
                "mcpServers dinâmicos não são suportados neste adaptador; use uma lista vazia");
            return;
        }

        var created = await RpcAsync("chats.create",
            new { title = $"ACP — {WorkspaceTitle(cwd)}" }, CancellationToken.None);
        var sessionId = created is { } c
            && c.TryGetProperty("chatId", out var cid)
            && cid.ValueKind == JsonValueKind.String
            ? cid.GetString()
            : null;
        if (sessionId is null)
        {
            ReplyError(id, -32603, "falha ao criar sessão");
            return;
        }
        _sessions[sessionId] = new AcpSessionState(sessionId);
        Reply(id, new { sessionId });
    }

    private void StartPrompt(JsonElement id, JsonElement? parms)
    {
        if (!RequireAuth(id))
        {
            return;
        }
        if (parms is not { ValueKind: JsonValueKind.Object } p)
        {
            ReplyError(id, -32602, "params: sessionId e prompt são obrigatórios");
            return;
        }
        var sessionId = p.TryGetProperty("sessionId", out var sidNode)
            && sidNode.ValueKind == JsonValueKind.String
            ? sidNode.GetString()
            : null;
        if (sessionId is null || !_sessions.TryGetValue(sessionId, out var session))
        {
            ReplyError(id, -32602, "sessionId desconhecido");
            return;
        }
        if (!p.TryGetProperty("prompt", out var prompt)
            || prompt.ValueKind != JsonValueKind.Array)
        {
            ReplyError(id, -32602, "prompt deve ser um array de content blocks");
            return;
        }

        lock (session.Gate)
        {
            if (session.PromptActive)
            {
                ReplyError(id, SessionBusy, "session busy");
                return;
            }
            session.PromptActive = true;
            session.CancelRequested = false;
            session.ActiveRunId = null;
            session.TurnCts?.Dispose();
            session.TurnCts = new CancellationTokenSource();
            session.ActivePromptKey = id.GetRawText();
        }

        var clonedId = id.Clone();
        var clonedPrompt = prompt.Clone();
        var model = ExtractModel(p);
        var task = PromptTurnAsync(clonedId, session, clonedPrompt, model);
        TrackBackground(task);
    }

    /// <summary>Dispara a run backend e devolve o runId. Não cancelamos
    /// o HTTP do start no meio: a run backend é detached e, se já tiver
    /// sido criada, precisamos do runId para pará-la fail-closed.</summary>
    private async Task<string?> StartBackendRunAsync(
        AcpSessionState session, string prompt, string effectiveModel)
    {
        var started = await RpcAsync("runs.start",
            new { chatId = session.SessionId, prompt, model = effectiveModel }, CancellationToken.None);
        return started is { } sr
            && sr.TryGetProperty("runId", out var rid)
            && rid.ValueKind == JsonValueKind.String
            ? rid.GetString()
            : null;
    }

    private async Task PromptTurnAsync(
        JsonElement id, AcpSessionState session, JsonElement promptBlocks, string model)
    {
        CancellationToken ct;
        lock (session.Gate)
        {
            ct = session.TurnCts?.Token ?? CancellationToken.None;
        }

        try
        {
            var prompt = await AcpPromptBuilder.BuildAsync(
                promptBlocks, session.SessionId, _clientCanReadTextFile,
                ReadTextFileThroughClientAsync, ct);
            ThrowIfCancelled(session);

            var effectiveModel = model == "default"
                ? await ResolveCatalogModelAsync(ct)
                    ?? throw new InvalidOperationException("nenhum modelo disponível para a sessão ACP")
                : model;

            var runId = await StartBackendRunAsync(session, prompt, effectiveModel);
            if (runId is null)
            {
                ReplyError(id, -32603, "run não iniciada");
                return;
            }
            lock (session.Gate)
            {
                session.ActiveRunId = runId;
            }
            if (IsCancelled(session))
            {
                await StopRunBestEffortAsync(session.SessionId, runId);
                Reply(id, new { stopReason = CancelledStopReason });
                return;
            }

            var relay = await AcpRunRelay.RelayAsync(
                _http, Send,
                (approval, relayCt) => HandleApprovalAsync(
                    session.SessionId, runId, approval, relayCt),
                session.SessionId, runId, ct,
                (question, relayCt) => HandleQuestionAsync(
                    session.SessionId, runId, question, relayCt));

            if (IsCancelled(session) || relay.Status == "stopped")
            {
                Reply(id, new { stopReason = CancelledStopReason });
            }
            else if (relay.Status == "failed")
            {
                ReplyError(id, -32603, relay.Error ?? "run failed");
            }
            else
            {
                Reply(id, new { stopReason = "end_turn" });
            }
        }
        catch (OperationCanceledException) when (IsCancelled(session))
        {
            if (GetActiveRunId(session) is { } activeRun)
            {
                await StopRunBestEffortAsync(session.SessionId, activeRun);
            }
            Reply(id, new { stopReason = CancelledStopReason });
        }
        catch (AcpInvalidParamsException ex)
        {
            ReplyError(id, -32602, ex.Message);
        }
        catch (Exception ex)
        {
            if (IsCancelled(session))
            {
                if (GetActiveRunId(session) is { } activeRun)
                {
                    await StopRunBestEffortAsync(session.SessionId, activeRun);
                }
                Reply(id, new { stopReason = CancelledStopReason });
            }
            else
            {
                ReplyError(id, -32603, ex.Message);
            }
        }
        finally
        {
            lock (session.Gate)
            {
                session.PromptActive = false;
                session.ActiveRunId = null;
                session.ActivePromptKey = null;
                session.TurnCts?.Dispose();
                session.TurnCts = null;
            }
        }
    }

    private async Task<bool> HandleApprovalAsync(
        string sessionId,
        string runId,
        AcpApprovalAsked approval,
        CancellationToken ct)
    {
        var options = new List<object>
        {
            new { optionId = "allow-once", name = "Allow once", kind = "allow_once" },
        };
        if (approval.CanRemember)
        {
            options.Add(new { optionId = "allow-always", name = "Always allow", kind = "allow_always" });
        }
        options.Add(new { optionId = "reject-once", name = "Reject once", kind = "reject_once" });
        if (approval.CanRemember)
        {
            options.Add(new { optionId = "reject-always", name = "Always reject", kind = "reject_always" });
        }

        var toolCall = new Dictionary<string, object?>
        {
            ["toolCallId"] = approval.CallId,
            ["title"] = approval.ToolName,
            ["name"] = approval.ToolName,
            ["kind"] = AcpRunTranslator.ToolKindFor(approval.Kind + " " + approval.ToolName),
            ["status"] = "pending",
        };
        if (AcpRunTranslator.TryParseJson(approval.ArgsPreview) is { } rawInput)
        {
            toolCall["rawInput"] = rawInput;
        }

        bool approved;
        bool remember;
        try
        {
            using var permissionTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            permissionTimeout.CancelAfter(_permissionTimeout);
            var result = await RequestClientAsync(
                "session/request_permission",
                new
                {
                    sessionId,
                    toolCall,
                    options,
                },
                sessionId,
                permissionTimeout.Token);
            (approved, remember) = ParsePermissionOutcome(result, approval.CanRemember);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            approved = false;
            remember = false;
        }
        catch (Exception)
        {
            approved = false;
            remember = false;
        }

        try
        {
            await PostApprovalAsync(
                sessionId, runId, approval.CallId,
                approved ? "approve" : "deny", remember, ct);
        }
        catch (Exception)
        {
            return false;
        }
        return approved;
    }

    private static (bool Approved, bool Remember) ParsePermissionOutcome(
        JsonElement? result, bool canRemember)
    {
        if (result is not { ValueKind: JsonValueKind.Object } r
            || !r.TryGetProperty(OutcomeProperty, out var outcome))
        {
            return (false, false);
        }
        string? outcomeKind = null;
        string? optionId = null;
        if (outcome.ValueKind == JsonValueKind.Object)
        {
            if (outcome.TryGetProperty(OutcomeProperty, out var kind)
                && kind.ValueKind == JsonValueKind.String)
            {
                outcomeKind = kind.GetString();
            }
            if (outcome.TryGetProperty("optionId", out var option)
                && option.ValueKind == JsonValueKind.String)
            {
                optionId = option.GetString();
            }
        }
        else if (outcome.ValueKind == JsonValueKind.String)
        {
            outcomeKind = outcome.GetString();
        }
        if (outcomeKind != "selected" || optionId is null)
        {
            return (false, false);
        }
        return optionId switch
        {
            "allow-once" => (true, false),
            "allow-always" when canRemember => (true, true),
            "reject-always" when canRemember => (false, true),
            _ => (false, false),
        };
    }

    private async Task<string?> ReadTextFileThroughClientAsync(
        string sessionId, string path, CancellationToken ct)
    {
        var result = await RequestClientAsync(
            "fs/read_text_file",
            new
            {
                sessionId,
                path,
                line = (int?)null,
                limit = AcpPromptBuilder.ClientReadLineLimit,
            },
            sessionId,
            ct);
        return result is { ValueKind: JsonValueKind.Object } r
            && r.TryGetProperty("content", out var content)
            && content.ValueKind == JsonValueKind.String
                ? content.GetString()
                : null;
    }

    private async Task<JsonElement?> RequestClientAsync(
        string method, object parms, string sessionId, CancellationToken ct)
    {
        var requestId = $"openwebui-acp-{Interlocked.Increment(ref _nextClientRequestId)}";
        var pending = new PendingClientRequest(
            requestId, sessionId,
            new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously));
        _pendingClientRequests[JsonSerializer.Serialize(requestId)] = pending;
        Send(new
        {
            jsonrpc = "2.0",
            id = requestId,
            method,
            @params = parms,
        });

        try
        {
            await using var registration = ct.Register(() =>
            {
                try
                {
                    Send(new
                    {
                        jsonrpc = "2.0",
                        method = "$/cancel_request",
                        @params = new { requestId },
                    });
                }
                catch (Exception)
                {
                    // Cancelamento best-effort — nunca pode derrubar o turno.
                }
                pending.Completion.TrySetCanceled(ct);
            });
            return await pending.Completion.Task;
        }
        finally
        {
            _pendingClientRequests.TryRemove(
                new KeyValuePair<string, PendingClientRequest>(
                    JsonSerializer.Serialize(requestId), pending));
        }
    }

    private static bool IsValidClientResponse(JsonElement root)
    {
        if (!root.TryGetProperty("jsonrpc", out var version)
            || version.ValueKind != JsonValueKind.String
            || version.GetString() != "2.0"
            || !root.TryGetProperty("id", out _))
        {
            return false;
        }
        var hasResult = root.TryGetProperty("result", out _);
        var hasError = root.TryGetProperty("error", out _);
        return hasResult != hasError;
    }

    private void HandleClientResponse(JsonElement root)
    {
        if (!root.TryGetProperty("id", out var id)
            || id.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return;
        }
        var key = id.GetRawText();
        if (!_pendingClientRequests.TryRemove(key, out var pending))
        {
            return;
        }
        if (root.TryGetProperty("error", out var error))
        {
            var message = error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("message", out var msg)
                && msg.ValueKind == JsonValueKind.String
                    ? msg.GetString() ?? "client error"
                    : "client error";
            pending.Completion.TrySetException(new AcpClientException(message));
            return;
        }
        pending.Completion.TrySetResult(
            root.TryGetProperty("result", out var result) ? result.Clone() : null);
    }

    private void CancelSession(JsonElement? parms)
    {
        if (parms is not { ValueKind: JsonValueKind.Object } p
            || !p.TryGetProperty("sessionId", out var sid)
            || sid.ValueKind != JsonValueKind.String
            || sid.GetString() is not { } sessionId
            || !_sessions.TryGetValue(sessionId, out var session))
        {
            return;
        }
        CancelSessionState(session);
    }

    private void CancelSessionState(AcpSessionState session)
    {
        CancellationTokenSource? cts;
        string? runId;
        lock (session.Gate)
        {
            if (!session.PromptActive)
            {
                return;
            }
            session.CancelRequested = true;
            cts = session.TurnCts;
            runId = session.ActiveRunId;
        }
        if (runId is not null)
        {
            _ = StopRunBestEffortAsync(session.SessionId, runId);
        }
        CancelPendingRequests(session.SessionId);
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Turno já finalizado.
        }
    }

    private void CancelIncomingRequest(JsonElement? parms)
    {
        if (parms is not { ValueKind: JsonValueKind.Object } p
            || !p.TryGetProperty("requestId", out var requestId))
        {
            return;
        }
        var key = requestId.GetRawText();
        foreach (var session in _sessions.Values)
        {
            lock (session.Gate)
            {
                if (session.ActivePromptKey == key)
                {
                    CancelSessionState(session);
                    return;
                }
            }
        }
    }

    private void CancelPendingRequests(string sessionId)
    {
        foreach (var (_, pending) in _pendingClientRequests)
        {
            if (pending.SessionId != sessionId)
            {
                continue;
            }
            try
            {
                Send(new
                {
                    jsonrpc = "2.0",
                    method = "$/cancel_request",
                    @params = new { requestId = pending.RequestId },
                });
            }
            catch (Exception)
            {
                // Melhor esforço.
            }
            pending.Completion.TrySetCanceled();
        }
    }

    private Task CloseSessionAsync(JsonElement? id, JsonElement? parms)
    {
        if (!RequireAuth(id))
        {
            return Task.CompletedTask;
        }
        var sessionId = parms is { ValueKind: JsonValueKind.Object } p
            && p.TryGetProperty("sessionId", out var sid)
            && sid.ValueKind == JsonValueKind.String
            ? sid.GetString()
            : null;
        if (sessionId is null || !_sessions.TryRemove(sessionId, out var session))
        {
            ReplyError(id, -32602, "sessionId desconhecido");
            return Task.CompletedTask;
        }
        CancelSessionState(session);
        Reply(id, new { });
        return Task.CompletedTask;
    }

    private async Task<string?> ResolveCatalogModelAsync(CancellationToken ct)
    {
        using var response = await _http.GetAsync("/api/v1/models/base", ct);
        response.EnsureSuccessStatusCode();
        await using var content = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(content, cancellationToken: ct);
        if (!doc.RootElement.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        foreach (var model in data.EnumerateArray())
        {
            if (model.ValueKind == JsonValueKind.Object
                && model.TryGetProperty("id", out var id)
                && id.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(id.GetString()))
            {
                return id.GetString();
            }
        }
        return null;
    }

    private async Task PostApprovalAsync(
        string sessionId, string runId, string callId, string decision, bool remember,
        CancellationToken ct, string? message = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await _http.PostAsJsonAsync(
            $"/api/v1/chats/{Uri.EscapeDataString(sessionId)}/runs/{Uri.EscapeDataString(runId)}/approvals/{Uri.EscapeDataString(callId)}",
            new { decision, remember, message }, _jsonOptions, timeout.Token);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// SPEC-20261227-acp-run-events RF-001: pergunta canônica single-select
    /// vira <c>session/request_permission</c> com uma opção por resposta
    /// (kind neutro allow_once) mais uma opção de cancelamento. A seleção
    /// volta como decision=approve + message no endpoint canônico; cancel,
    /// timeout, dismissal ou qualquer falha viram deny — nunca resposta
    /// afirmativa fabricada.
    /// </summary>
    private async Task HandleQuestionAsync(
        string sessionId,
        string runId,
        AcpQuestionAsked question,
        CancellationToken ct)
    {
        var options = new List<object>();
        for (var i = 0; i < question.Options.Count; i++)
        {
            options.Add(new
            {
                optionId = $"answer-{i}",
                name = question.Options[i],
                kind = "allow_once",
            });
        }
        options.Add(new { optionId = "cancel-question", name = "Cancel", kind = "reject_once" });

        var toolCall = new Dictionary<string, object?>
        {
            ["toolCallId"] = question.CallId,
            ["title"] = question.Question,
            ["name"] = question.Tool ?? "ask_user",
            ["kind"] = "think",
            ["status"] = "pending",
        };

        string? answer;
        try
        {
            using var permissionTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            permissionTimeout.CancelAfter(_permissionTimeout);
            var result = await RequestClientAsync(
                "session/request_permission",
                new
                {
                    sessionId,
                    toolCall,
                    options,
                },
                sessionId,
                permissionTimeout.Token);
            answer = ParseQuestionOutcome(result, question.Options);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            answer = null;
        }
        catch (Exception)
        {
            answer = null;
        }

        try
        {
            await PostApprovalAsync(
                sessionId, runId, question.CallId,
                answer is not null ? "approve" : "deny",
                remember: false, ct, message: answer);
        }
        catch (Exception)
        {
            // Falha do POST não pode escapar para o loop do relay; a run
            // resolve pelo timeout canônico do gate.
        }
    }

    /// <summary>Extrai a resposta selecionada; qualquer forma divergente vira null (sem resposta).</summary>
    private static string? ParseQuestionOutcome(
        JsonElement? result, IReadOnlyList<string> options)
    {
        if (result is not { ValueKind: JsonValueKind.Object } r
            || !r.TryGetProperty(OutcomeProperty, out var outcome)
            || outcome.ValueKind != JsonValueKind.Object
            || !outcome.TryGetProperty(OutcomeProperty, out var kind)
            || kind.ValueKind != JsonValueKind.String
            || kind.GetString() != "selected"
            || !outcome.TryGetProperty("optionId", out var option)
            || option.ValueKind != JsonValueKind.String
            || option.GetString() is not { } optionId
            || !optionId.StartsWith("answer-", StringComparison.Ordinal)
            || !int.TryParse(optionId["answer-".Length..], out var index)
            || index < 0
            || index >= options.Count)
        {
            return null;
        }
        return options[index];
    }

    private async Task StopRunBestEffortAsync(string sessionId, string runId)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var response = await _http.PostAsync(
                $"/api/v1/chats/{Uri.EscapeDataString(sessionId)}/runs/{Uri.EscapeDataString(runId)}/stop",
                content: null, timeout.Token);
        }
        catch (Exception)
        {
            // Stop é best-effort no shutdown/cancelamento; o estado fail-closed já foi garantido.
        }
    }

    private void TrackBackground(Task task)
    {
        var key = Interlocked.Increment(ref _nextBackgroundTaskId);
        _backgroundTasks[key] = task;
        _ = RemoveBackgroundWhenDoneAsync(key, task);
    }

    private async Task RemoveBackgroundWhenDoneAsync(int key, Task task)
    {
        try
        {
            await task;
        }
        catch (Exception)
        {
            // PromptTurnAsync já converte falhas em responses JSON-RPC.
        }
        finally
        {
            _backgroundTasks.TryRemove(key, out _);
        }
    }

    private static string ExtractModel(JsonElement parms)
    {
        if (parms.TryGetProperty("model", out var legacy)
            && legacy.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(legacy.GetString()))
        {
            return legacy.GetString()!;
        }
        return "default";
    }

    private static bool IsCancelled(AcpSessionState session)
    {
        lock (session.Gate)
        {
            return session.CancelRequested;
        }
    }

    private static void ThrowIfCancelled(AcpSessionState session)
    {
        if (IsCancelled(session))
        {
            throw new OperationCanceledException();
        }
    }

    private static string? GetActiveRunId(AcpSessionState session)
    {
        lock (session.Gate)
        {
            return session.ActiveRunId;
        }
    }

    private static bool IsAbsoluteWorkspacePath(string path) =>
        Path.IsPathRooted(path)
        || path.StartsWith(@"\\", StringComparison.Ordinal)
        || (path.Length >= 3
            && char.IsLetter(path[0])
            && path[1] == ':'
            && path[2] is '\\' or '/');

    private static string WorkspaceTitle(string cwd)
    {
        var trimmed = cwd.TrimEnd('/', '\\');
        var parts = trimmed.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? "session" : parts[^1];
    }

    private sealed class AcpSessionState(string sessionId)
    {
        public object Gate { get; } = new();
        public string SessionId { get; } = sessionId;
        public bool PromptActive { get; set; }
        public bool CancelRequested { get; set; }
        public string? ActiveRunId { get; set; }
        public string? ActivePromptKey { get; set; }
        public CancellationTokenSource? TurnCts { get; set; }
    }

    private sealed class PendingClientRequest(
        string requestId,
        string sessionId,
        TaskCompletionSource<JsonElement?> completion)
    {
        public string RequestId { get; } = requestId;
        public string SessionId { get; } = sessionId;
        public TaskCompletionSource<JsonElement?> Completion { get; } = completion;
    }
}
