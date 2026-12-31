using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenWebUI.Infrastructure.Sandbox;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// Controla sessões reais de debugging via Debug Adapter Protocol
/// (SPEC-20261204-dap-debugger). O adapter é explícito e a sessão é efêmera,
/// isolada por usuário/run/workspace/nome.
/// </summary>
public sealed class DebugSessionBuiltinTool(
    DebugSessionService? sessions = null,
    ConfigService? config = null,
    AgentSecretsEnvService? agentEnv = null) : IBuiltinChatTool
{
    private const string ContinueAction = "continue";
    private const string FrameIdKey = "frameId";

    private readonly DebugSessionService _sessions = sessions ?? new DebugSessionService();
    private readonly ConfigService? _config = config;
    private readonly AgentSecretsEnvService? _agentEnv = agentEnv;

    public string Name => "debug_session";
    public string Description =>
        "Control real debugging sessions through the Debug Adapter Protocol: start/stop/status, breakpoints, stepping, stack, variables, evaluate and debuggee output.";
    public ApprovalTier Tier => ApprovalTier.Exec;

    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "action": {
              "type": "string",
              "enum": ["start", "stop", "status", "continue", "pause", "step_over", "step_into", "step_out", "breakpoints", "stack", "variables", "evaluate", "output"]
            },
            "session": { "type": "string", "default": "default" },
            "adapterCommand": { "type": "string" },
            "adapterArgs": { "type": "array", "items": { "type": "string" } },
            "launch": { "type": "object" },
            "path": { "type": "string" },
            "lines": { "type": "array", "items": { "type": "integer" } },
            "breakpoints": { "type": "array", "items": { "type": "object" } },
            "threadId": { "type": "integer" },
            "frameId": { "type": "integer" },
            "variablesReference": { "type": "integer" },
            "depth": { "type": "integer", "default": 1 },
            "expression": { "type": "string" },
            "context": { "type": "string" }
          },
          "required": ["action"]
        }
        """;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        if (!args.TryGetProperty("action", out var actionEl)
            || actionEl.ValueKind != JsonValueKind.String)
        {
            return new BuiltinToolResult("Parâmetro 'action' inválido.");
        }
        var action = actionEl.GetString() ?? string.Empty;
        if (args.TryGetProperty("session", out var sessionEl)
            && sessionEl.ValueKind != JsonValueKind.String)
        {
            return new BuiltinToolResult(
                "Parâmetro 'session' inválido: use até 64 caracteres [A-Za-z0-9._-].");
        }
        var sessionName = ReadString(args, "session") ?? "default";
        if (!Regex.IsMatch(sessionName, "^[A-Za-z0-9._-]{1,64}$", RegexOptions.None, RegexDefaults.MatchTimeout))
        {
            return new BuiltinToolResult(
                "Parâmetro 'session' inválido: use até 64 caracteres [A-Za-z0-9._-].");
        }
        var key = DebugSessionService.KeyFor(
            context.UserId, context.ChatId, context.RunId,
            context.WorkspacePath, sessionName);
        var secrets = _agentEnv is null
            ? null
            : (await _agentEnv.BuildAsync(context.UserId, ct)).SecretsToScrub;

        try
        {
            var outcome = action switch
            {
                "start" => await StartAsync(args, context, key, ct),
                "stop" => await _sessions.StopAsync(key, ct),
                "status" => await _sessions.ExecuteAsync(key,
                    async (session, token) => new
                    {
                        stderr = session.IsTerminal
                            ? string.Empty
                            : SecretScrubber.Scrub((await session.ClientAsync()).ConsumeStderr(), secrets),
                    }, ct, allowTerminal: true),
                "output" => await _sessions.ExecuteAsync(key,
                    async (session, token) =>
                    {
                        var client = await session.ClientAsync();
                        return new
                        {
                            output = Limit(SecretScrubber.Scrub(session.ReadOutput(), secrets) ?? string.Empty),
                            stderr = Limit(SecretScrubber.Scrub(client.ConsumeStderr(), secrets) ?? string.Empty),
                        };
                    }, ct, allowTerminal: true),
                "breakpoints" => await BreakpointsAsync(args, context, key, secrets, ct),
                "stack" => await StackAsync(args, key, secrets, ct),
                "variables" => await VariablesAsync(args, key, secrets, ct),
                "evaluate" => await EvaluateAsync(args, key, secrets, ct),
                ContinueAction or "pause" or "step_over" or "step_into" or "step_out" =>
                    await ControlAsync(action, args, key, secrets, ct),
                _ => new DebugActionOutcome("error", false, null, null, null,
                    $"action '{action}' desconhecida"),
            };
            return BuildResult(action, sessionName, outcome, secrets);
        }
        catch (ArgumentException ex)
        {
            return new BuiltinToolResult(ex.Message);
        }
    }

    /// <summary>
    /// Inicia a operação de forma assíncrona.
    /// </summary>
    private async Task<DebugActionOutcome> StartAsync(
        JsonElement args, BuiltinToolContext context, string key, CancellationToken ct)
    {
        var adapterCommand = ReadString(args, "adapterCommand")
            ?? throw new ArgumentException("start exige 'adapterCommand'.");
        if (!args.TryGetProperty("launch", out var launch) || launch.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("start exige objeto 'launch'.");
        }
        ValidateLaunchPaths(launch, context.WorkspacePath);
        var adapterArgs = ReadStringArray(args, "adapterArgs");
        var commandLine = string.Join(' ', new[] { adapterCommand }.Concat(adapterArgs));
        var risk = CommandRiskClassifier.Classify(commandLine, context.WorkspacePath);
        if (!risk.Allowed)
        {
            throw new ArgumentException($"adapterCommand recusado: {risk.Reason}");
        }
        return await _sessions.StartAsync(
            key,
            launchCt => CreateLaunchAsync(context, adapterCommand, adapterArgs, launchCt),
            launch.Clone(), ct, ReadInitialBreakpoints(args, context.WorkspacePath));
    }

    /// <summary>Cria o adapter plain ou confinado conforme a sandbox atual.</summary>
    private async Task<DebugLaunch> CreateLaunchAsync(
        BuiltinToolContext context, string adapterCommand,
        IReadOnlyList<string> adapterArgs, CancellationToken ct)
    {
        const string degradedWarning =
            "[sandbox] bwrap indisponível — debug adapter sem confinamento.";
        ProcessStartInfo PlainPsi() => new()
        {
            FileName = adapterCommand,
            WorkingDirectory = context.WorkspacePath,
        };
        ProcessStartInfo CreatePlainPsi()
        {
            var psi = PlainPsi();
            foreach (var arg in adapterArgs)
            {
                psi.ArgumentList.Add(arg);
            }
            ApplySafeEnvironment(psi);
            return psi;
        }

        if (_config is null || !await SandboxExec.EnabledAsync(_config, ct))
        {
            return new DebugLaunch(CreatePlainPsi());
        }
        var sessionKey = context.RunId ?? context.ChatId ?? context.UserId;
        var scope = await SandboxScope.LoadAsync(_config, sessionKey, ct);
        if (scope.IsExcluded(Name))
        {
            return new DebugLaunch(CreatePlainPsi(),
                Warning: $"tool '{Name}' excluída do sandbox (sandbox.excluded)");
        }
        var bwrap = BwrapBuilder.FindBwrap();
        if (bwrap is null)
        {
            return new DebugLaunch(CreatePlainPsi(), Warning: degradedWarning);
        }

        SandboxProxyServer? proxy = null;
        try
        {
            int? proxyPort = null;
            if (scope.NetworkEnabled)
            {
                proxy = SandboxProxyServer.Start(
                    scope.AllowedDomains,
                    host => DomainAllowlist.IsAllowed(
                        host, SandboxScope.GrantedDomains(sessionKey).ToArray()));
                proxyPort = proxy.Port;
            }
            var command = string.Join(' ',
                new[] { adapterCommand }.Concat(adapterArgs).Select(ShellQuote));
            var psi = BwrapBuilder.Build(
                bwrap, "exec " + command, context.WorkspacePath, scope,
                proxyPort, env: SafeEnvironment(), clearEnvironment: true);
            return new DebugLaunch(psi, proxy);
        }
        catch
        {
            if (proxy is not null)
            {
                await proxy.DisposeAsync();
            }
            throw;
        }
    }

    private static readonly string SafeTempDir =
        Directory.CreateTempSubdirectory("openwebui-debug-").FullName;

    /// <summary>
    /// Produz uma versão segura de ambiente.
    /// </summary>
    private static IReadOnlyDictionary<string, string> SafeEnvironment()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PATH"] = Environment.GetEnvironmentVariable("PATH")
                ?? "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin",
            ["HOME"] = Environment.GetEnvironmentVariable("HOME") ?? SafeTempDir,
            ["TMPDIR"] = SafeTempDir,
        };
        foreach (var key in new[] { "LANG", "LC_ALL", "DOTNET_ROOT" })
        {
            if (Environment.GetEnvironmentVariable(key) is { Length: > 0 } value)
            {
                result[key] = value;
            }
        }
        return result;
    }

    /// <summary>
    /// Aplica seguro ambiente.
    /// </summary>
    private static void ApplySafeEnvironment(ProcessStartInfo psi)
    {
        psi.Environment.Clear();
        foreach (var (key, value) in SafeEnvironment())
        {
            psi.Environment[key] = value;
        }
    }

    /// <summary>
    /// Escapa um valor para uso seguro em comando shell.
    /// </summary>
    private static string ShellQuote(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>
    /// Lê os dados de inicial breakpoints.
    /// </summary>
    private static DebugInitialBreakpoints? ReadInitialBreakpoints(
        JsonElement args, string workspace)
    {
        var hasAny = args.TryGetProperty("path", out _)
            || args.TryGetProperty("lines", out _)
            || args.TryGetProperty("breakpoints", out _);
        if (!hasAny)
        {
            return null;
        }
        var rawPath = ReadString(args, "path")
            ?? throw new ArgumentException("breakpoints iniciais exigem 'path'.");
        return new DebugInitialBreakpoints(
            WorkspacePath(rawPath, workspace), ReadBreakpointList(args));
    }

    /// <summary>Um breakpoint rico ({line, column?, condition?}) — line
    /// numérica obrigatória; column/condition entram só quando válidos.</summary>
    private static Dictionary<string, object?> ParseBreakpointObject(JsonElement bp)
    {
        if (bp.ValueKind != JsonValueKind.Object
            || !bp.TryGetProperty("line", out var line)
            || line.ValueKind != JsonValueKind.Number)
        {
            throw new ArgumentException("cada breakpoint exige line numérica.");
        }
        var item = new Dictionary<string, object?> { ["line"] = line.GetInt32() };
        if (bp.TryGetProperty("column", out var col) && col.ValueKind == JsonValueKind.Number)
        {
            item["column"] = col.GetInt32();
        }
        if (bp.TryGetProperty("condition", out var cond) && cond.ValueKind == JsonValueKind.String)
        {
            item["condition"] = cond.GetString();
        }
        return item;
    }

    /// <summary>Um breakpoint da forma simples (apenas número de linha).</summary>
    private static Dictionary<string, object?> ParseBreakpointLine(JsonElement line)
    {
        if (line.ValueKind != JsonValueKind.Number)
        {
            throw new ArgumentException("lines deve conter apenas números.");
        }
        return new Dictionary<string, object?> { ["line"] = line.GetInt32() };
    }

    /// <summary>
    /// Lê os dados de breakpoint listagem.
    /// </summary>
    private static List<Dictionary<string, object?>> ReadBreakpointList(JsonElement args)
    {
        if (args.TryGetProperty("breakpoints", out var bps) && bps.ValueKind == JsonValueKind.Array)
        {
            return bps.EnumerateArray().Select(ParseBreakpointObject).ToList();
        }
        if (args.TryGetProperty("lines", out var lines) && lines.ValueKind == JsonValueKind.Array)
        {
            return lines.EnumerateArray().Select(ParseBreakpointLine).ToList();
        }
        throw new ArgumentException("breakpoints exige 'lines' ou 'breakpoints'.");
    }

    /// <summary>
    /// Retorna breakpoints de o item de forma assíncrona.
    /// </summary>
    private async Task<DebugActionOutcome> BreakpointsAsync(
        JsonElement args, BuiltinToolContext context, string key,
        IReadOnlyCollection<string>? secrets, CancellationToken ct)
    {
        var rawPath = ReadString(args, "path")
            ?? throw new ArgumentException("breakpoints exige 'path'.");
        var path = WorkspacePath(rawPath, context.WorkspacePath);
        var breakpoints = ReadBreakpointList(args);
        return await _sessions.ExecuteAsync(key, async (session, token) =>
        {
            var client = await session.ClientAsync();
            var response = await client.RequestAsync("setBreakpoints", new
            {
                source = new { path },
                breakpoints,
            }, session.Timeout, token);
            return ScrubJson(Body(response), secrets);
        }, ct);
    }

    /// <summary>
    /// Retorna pilha de o item de forma assíncrona.
    /// </summary>
    private async Task<DebugActionOutcome> StackAsync(
        JsonElement args, string key, IReadOnlyCollection<string>? secrets, CancellationToken ct) =>
        await _sessions.ExecuteAsync(key, async (session, token) =>
        {
            var client = await session.ClientAsync();
            var requestedThread = ReadInt(args, "threadId");
            var thread = requestedThread ?? await session.RequireThreadAsync(client, token);
            if (requestedThread is not null)
            {
                session.ThreadId = requestedThread;
            }
            var response = await client.RequestAsync("stackTrace", new
            {
                threadId = thread,
                startFrame = 0,
                levels = 30,
            }, session.Timeout, token);
            var body = Body(response);
            if (body.TryGetProperty("stackFrames", out var frames)
                && frames.GetArrayLength() > 0
                && frames[0].TryGetProperty("id", out var id))
            {
                session.FrameId = id.GetInt32();
            }
            return ScrubJson(body, secrets);
        }, ct);

    /// <summary>
    /// Retorna variáveis de o item de forma assíncrona.
    /// </summary>
    private async Task<DebugActionOutcome> VariablesAsync(
        JsonElement args, string key,
        IReadOnlyCollection<string>? secrets, CancellationToken ct)
    {
        var depth = ReadInt(args, "depth") ?? 1;
        if (depth is < 0 or > 3)
        {
            throw new ArgumentException("depth deve ficar entre 0 e 3.");
        }
        return await _sessions.ExecuteAsync(key, async (session, token) =>
        {
            var client = await session.ClientAsync();
            var reference = ReadInt(args, "variablesReference");
            var frameId = ReadInt(args, FrameIdKey) ?? session.FrameId;
            if (reference is null)
            {
                if (frameId is null)
                {
                    throw new InvalidOperationException("sem frame selecionado; execute stack ou informe frameId/variablesReference");
                }
                var scopes = await client.RequestAsync("scopes", new { frameId },
                    session.Timeout, token);
                var scopesBody = Body(scopes);
                if (!scopesBody.TryGetProperty("scopes", out var scopeArray)
                    || scopeArray.GetArrayLength() == 0)
                {
                    throw new InvalidOperationException("adapter não retornou scopes");
                }
                reference = scopeArray[0].GetProperty("variablesReference").GetInt32();
            }
            var variables = await ExpandVariablesAsync(client, reference.Value, depth, session.Timeout, secrets, token);
            return new { variables };
        }, ct);
    }

    /// <summary>
    /// Expande variáveis de forma assíncrona.
    /// </summary>
    private static async Task<List<object?>> ExpandVariablesAsync(
        DapClient client, int reference, int depth, TimeSpan timeout,
        IReadOnlyCollection<string>? secrets, CancellationToken ct)
    {
        var response = await client.RequestAsync("variables", new { variablesReference = reference }, timeout, ct);
        var body = Body(response);
        if (!body.TryGetProperty("variables", out var vars))
        {
            return [];
        }
        var result = new List<object?>();
        foreach (var variable in vars.EnumerateArray().Take(80))
        {
            var item = ScrubJson(variable, secrets);
            if (depth > 0
                && item is Dictionary<string, object?> fields
                && variable.TryGetProperty("variablesReference", out var childRef)
                && childRef.GetInt32() > 0
                && ((variable.TryGetProperty("namedVariables", out var named)
                        && named.GetInt32() > 0)
                    || (variable.TryGetProperty("indexedVariables", out var indexed)
                        && indexed.GetInt32() > 0)))
            {
                fields["children"] = await ExpandVariablesAsync(
                    client, childRef.GetInt32(), depth - 1, timeout, secrets, ct);
            }
            result.Add(item);
        }
        return result;
    }

    /// <summary>
    /// Avalia a operação de forma assíncrona.
    /// </summary>
    private async Task<DebugActionOutcome> EvaluateAsync(
        JsonElement args, string key,
        IReadOnlyCollection<string>? secrets, CancellationToken ct)
    {
        var expression = ReadString(args, "expression")
            ?? throw new ArgumentException("evaluate exige 'expression'.");
        return await _sessions.ExecuteAsync(key, async (session, token) =>
        {
            var client = await session.ClientAsync();
            var arguments = new Dictionary<string, object?> { ["expression"] = expression };
            var frameId = ReadInt(args, FrameIdKey) ?? session.FrameId;
            if (frameId is not null)
            {
                arguments[FrameIdKey] = frameId;
            }
            var context = ReadString(args, "context");
            if (context is not null)
            {
                arguments["context"] = context;
            }
            var response = await client.RequestAsync("evaluate", arguments, session.Timeout, token);
            return ScrubJson(Body(response), secrets);
        }, ct);
    }

    /// <summary>
    /// Controla a operação de forma assíncrona.
    /// </summary>
    private async Task<DebugActionOutcome> ControlAsync(
        string action, JsonElement args, string key,
        IReadOnlyCollection<string>? secrets, CancellationToken ct) =>
        await _sessions.ExecuteAsync(key, async (session, token) =>
        {
            var client = await session.ClientAsync();
            var requestedThread = ReadInt(args, "threadId");
            var thread = requestedThread ?? await session.RequireThreadAsync(client, token);
            if (requestedThread is not null)
            {
                session.ThreadId = requestedThread;
            }
            var command = action switch
            {
                ContinueAction => ContinueAction,
                "pause" => "pause",
                "step_over" => "next",
                "step_into" => "stepIn",
                "step_out" => "stepOut",
                _ => throw new InvalidOperationException("ação inválida"),
            };
            var response = await client.RequestAsync(command, new { threadId = thread }, session.Timeout, token);
            if (action == ContinueAction)
            {
                session.MarkRunning();
            }
            return ScrubJson(Body(response), secrets);
        }, ct);

    /// <summary>
    /// Constrói resultado.
    /// </summary>
    private static BuiltinToolResult BuildResult(
        string action, string sessionName, DebugActionOutcome outcome,
        IReadOnlyCollection<string>? secrets)
    {
        var text = outcome.Error is not null
            ? $"debug_session {action}: erro — {SecretScrubber.Scrub(outcome.Error, secrets)}"
            : $"debug_session {action}: {outcome.State}";
        var truncated = false;
        int? originalOutputChars = null;
        if (outcome.Data is not null)
        {
            var dataText = JsonSerializer.Serialize(outcome.Data);
            if (dataText.Length > 4_000)
            {
                // SPEC-20261227-envelope-producers-migration RF-002: o cap
                // do texto visível ao modelo declara truncamento no payload
                // — o envelope reporta truncated:true em vez de unknown.
                originalOutputChars = dataText.Length;
                dataText = dataText[..4_000] + "…";
                truncated = true;
            }
            text += "\n" + dataText;
        }
        if (!string.IsNullOrEmpty(outcome.Warning))
        {
            text += "\n" + outcome.Warning;
        }
        var result = new Dictionary<string, object?>
        {
            ["action"] = action,
            ["session"] = sessionName,
            ["state"] = outcome.State,
            ["sessionReused"] = outcome.SessionReused,
            ["threadId"] = outcome.ThreadId,
            [FrameIdKey] = outcome.FrameId,
            ["data"] = outcome.Data,
            ["warning"] = outcome.Warning,
            ["error"] = SecretScrubber.Scrub(outcome.Error, secrets),
            ["truncated"] = truncated,
        };
        if (originalOutputChars is not null)
        {
            result["originalOutputChars"] = originalOutputChars;
        }
        return new BuiltinToolResult(text, result, Refused: outcome.Error is not null);
    }

    /// <summary>
    /// Valida launch paths.
    /// </summary>
    private static void ValidateLaunchPaths(JsonElement launch, string workspace)
    {
        foreach (var property in launch.EnumerateObject())
        {
            if (property.Name is not ("program" or "cwd")
                || property.Value.ValueKind != JsonValueKind.String)
            {
                continue;
            }
            WorkspacePath(property.Value.GetString() ?? string.Empty, workspace);
        }
    }

    /// <summary>
    /// Resolve o caminho de workspace.
    /// </summary>
    private static string WorkspacePath(string input, string workspace)
    {
        var root = Path.GetFullPath(workspace);
        var full = Path.GetFullPath(Path.IsPathRooted(input) ? input : Path.Join(root, input));
        if (!full.Equals(root, StringComparison.Ordinal)
            && !full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new ArgumentException("path fora do workspace.");
        }
        return full;
    }

    /// <summary>
    /// Retorna corpo de o item.
    /// </summary>
    private static JsonElement Body(JsonElement response) =>
        response.TryGetProperty("body", out var body) ? body : default;

    /// <summary>
    /// Lê uma cadeia de caracteres da fonte atual.
    /// </summary>
    private static string? ReadString(JsonElement args, string name) =>
        args.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString() : null;

    /// <summary>
    /// Lê um valor inteiro da fonte atual.
    /// </summary>
    private static int? ReadInt(JsonElement args, string name) =>
        args.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number
            ? el.GetInt32() : null;

    /// <summary>
    /// Lê os dados de cadeia de caracteres array.
    /// </summary>
    private static IReadOnlyList<string> ReadStringArray(JsonElement args, string name)
    {
        if (!args.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        return el.EnumerateArray().Select(x =>
        {
            if (x.ValueKind != JsonValueKind.String)
            {
                throw new ArgumentException($"parâmetro '{name}' deve conter apenas strings.");
            }
            return x.GetString() ?? string.Empty;
        }).ToArray();
    }

    /// <summary>
    /// Retorna limite de o item.
    /// </summary>
    private static string Limit(string value) =>
        value.Length > 16_000 ? value[..16_000] : value;

    /// <summary>
    /// Remove dados sensíveis de JSON.
    /// </summary>
    private static object? ScrubJson(
        JsonElement element, IReadOnlyCollection<string>? secrets)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                return element.EnumerateObject().ToDictionary(
                    x => x.Name, x => ScrubJson(x.Value, secrets));
            case JsonValueKind.Array:
                return element.EnumerateArray().Select(x => ScrubJson(x, secrets)).ToList();
            case JsonValueKind.String:
                return Limit(SecretScrubber.Scrub(element.GetString(), secrets) ?? string.Empty);
            case JsonValueKind.Number:
                return element.TryGetInt64(out var i) ? i : element.GetDouble();
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            default:
                return null;
        }
    }
}
