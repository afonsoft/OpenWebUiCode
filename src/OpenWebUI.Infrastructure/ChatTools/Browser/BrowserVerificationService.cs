using System.Text;
using System.Text.Json;
using Microsoft.Playwright;

namespace OpenWebUI.Infrastructure.ChatTools.Browser;

/// <summary>Entrada sanitizada de console/pageerror persistida no artifact.</summary>
public sealed record BrowserConsoleEntry(string Type, string Text);

/// <summary>Falha/erro de rede sanitizado persistido no artifact.</summary>
public sealed record BrowserNetworkFailure(
    string Method, string Url, int? Status, string? Error);

/// <summary>Resultado de um passo executado.</summary>
public sealed record BrowserStepResult(
    int Index, string Action, string Target, bool Passed, string? Error);

/// <summary>Resultado de uma assertion declarativa.</summary>
public sealed record BrowserAssertionResult(
    string Type, string Target, bool Passed, string Message);

/// <summary>Paths relativos dos artefatos persistidos.</summary>
public sealed record BrowserVerificationArtifacts(
    string Report, string Markdown, string? Trace, string? Video,
    IReadOnlyList<string> Screenshots);

/// <summary>Relatório final da verificação browser.</summary>
public sealed record BrowserVerificationReport(
    string Id, string Status, string Url, string? FinalUrl,
    IReadOnlyList<BrowserStepResult> Steps,
    IReadOnlyList<BrowserAssertionResult> Assertions,
    IReadOnlyList<BrowserConsoleEntry> ConsoleEntries,
    IReadOnlyList<BrowserNetworkFailure> NetworkFailures,
    BrowserVerificationArtifacts Artifacts, string? Error)
{
    internal const string ConsoleErrorType = "error";

    /// <summary>Resumo compacto para o resultado estruturado da tool.</summary>
    public object Summary() => new
    {
        steps = Steps.Count,
        assertions = Assertions.Count,
        consoleErrors = ConsoleEntries.Count(e => e.Type is ConsoleErrorType or "pageerror"),
        networkFailures = NetworkFailures.Count,
    };
}

/// <summary>
/// Executor auditável de verificação browser
/// (SPEC-20261128-browser-verification-artifacts): contexto Playwright
/// descartável por cenário, console/network sanitizados, screenshots, trace
/// opcional, vídeo opt-in e relatórios JSON/Markdown estáveis por chat/run.
/// </summary>
public sealed class BrowserVerificationService(BrowserSessionService sessions)
{
    private static readonly JsonSerializerOptions CachedJsonSerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>Tamanho máximo de texto persistido por entrada.</summary>
    public const int MaxEntryChars = 1000;
    /// <summary>Cap de vídeo opt-in persistido por verificação (25MB).</summary>
    public const int MaxVideoBytes = 25 * 1024 * 1024;
    private static readonly HashSet<string> SensitiveQueryKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "token", "access_token", "api_key", "apikey", "key", "secret",
        "password", "passwd", "authorization", "auth", "signature", "sig",
    };

    /// <summary>Executa o cenário e persiste evidências no workspace.</summary>
    public async Task<BrowserVerificationReport> VerifyAsync(
        JsonElement args, string workspace, string userId, string chatId, string runId,
        CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N")[..12];
        var relDir = Path.Join(".openwebui", "browser-verifications", Safe(chatId), Safe(runId), id);
        var absDir = Path.Join(workspace, relDir);
        Directory.CreateDirectory(absDir);
        var record = args.TryGetProperty("record", out var rec) && rec.ValueKind == JsonValueKind.Object
            ? rec : default;
        var wantTrace = Bool(record, "trace", defaultValue: true);
        var wantVideo = Bool(record, "video", defaultValue: false);
        var wantScreenshot = Bool(record, "screenshot", defaultValue: true);
        var videoTmp = wantVideo ? Path.Join(absDir, "video-tmp") : null;
        var totalTimeoutMs = Num(args, "timeout_ms") ?? 60_000;
        var stepTimeoutMs = Num(args, "step_timeout_ms") ?? 8_000;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(Math.Clamp(totalTimeoutMs, 1_000, 120_000));
        var verifyCt = timeoutCts.Token;
        var url = args.GetProperty("url").GetString() ?? string.Empty;
        var console = new List<BrowserConsoleEntry>();
        var network = new List<BrowserNetworkFailure>();
        var steps = new List<BrowserStepResult>();
        var assertions = new List<BrowserAssertionResult>();
        var screenshots = new List<string>();
        string? traceRel = null;
        string? videoRel = null;
        string? finalUrl = null;
        string? error = null;
        var status = "error";

        IBrowserContext? context = null;
        IPage? page = null;
        try
        {
            context = await sessions.NewVerificationContextAsync(videoTmp, verifyCt);
            page = await context.NewPageAsync();
            page.SetDefaultTimeout(stepTimeoutMs);
            WirePageObservers(page, console, network);
            if (wantTrace)
            {
                await context.Tracing.StartAsync(new TracingStartOptions
                {
                    Screenshots = true,
                    Snapshots = true,
                    Sources = false,
                });
            }

            if (!sessions.TryConsumeAction(runId))
            {
                throw new InvalidOperationException(
                    $"Budget de ações de browser esgotado ({sessions.MaxActionsPerRun}/run).");
            }
            await page.GotoAsync(url, new PageGotoOptions
            {
                WaitUntil = WaitUntilState.DOMContentLoaded,
                Timeout = Math.Max(stepTimeoutMs, 20_000),
            }).WaitAsync(verifyCt);

            var stepArray = args.TryGetProperty("steps", out var st) && st.ValueKind == JsonValueKind.Array
                ? st.EnumerateArray().ToArray() : [];
            await RunScenarioStepsAsync(
                page, stepArray, runId, stepTimeoutMs, steps, verifyCt);

            try
            {
                await page.WaitForLoadStateAsync(LoadState.NetworkIdle,
                    new PageWaitForLoadStateOptions { Timeout = 5_000 });
            }
            catch (TimeoutException) { /* páginas com long-polling seguem verificáveis */ }
            catch (PlaywrightException) { /* página morta será tratada nas assertions */ }

            var assertionArray = args.TryGetProperty("assertions", out var aa) && aa.ValueKind == JsonValueKind.Array
                ? aa.EnumerateArray().ToArray() : [];
            foreach (var assertion in assertionArray)
            {
                assertions.Add(await EvaluateAssertionAsync(page, assertion, console, network));
            }
            finalUrl = page.Url;
            var stepFailed = steps.Any(s => !s.Passed);
            var assertionFailed = assertions.Any(a => !a.Passed);
            status = stepFailed || assertionFailed ? "failed" : "passed";
        }
        catch (Exception ex) when (ex is PlaywrightException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            error = Clip(ex.Message);
            status = status == "failed" ? "failed" : "error";
        }

        if (page is not null && wantScreenshot)
        {
            var shotRel = await CaptureScreenshotAsync(page, absDir, relDir,
                status == "passed" ? "final" : "failure");
            if (shotRel is not null)
            {
                screenshots.Add(shotRel);
            }
        }
        if (context is not null && wantTrace)
        {
            var tracePath = Path.Join(absDir, "trace.zip");
            try
            {
                await context.Tracing.StopAsync(new TracingStopOptions { Path = tracePath });
                if (File.Exists(tracePath))
                {
                    traceRel = Normalize(Path.Join(relDir, "trace.zip"));
                }
            }
            catch (PlaywrightException) { /* tracing é best-effort */ }
        }
        if (context is not null)
        {
            try { await context.CloseAsync(); }
            catch (PlaywrightException) { /* contexto já morto */ }
        }
        if (wantVideo && videoTmp is not null && Directory.Exists(videoTmp))
        {
            var video = Directory.EnumerateFiles(videoTmp, "*.webm").FirstOrDefault();
            if (video is not null)
            {
                var dest = Path.Join(absDir, "video.webm");
                File.Move(video, dest, overwrite: true);
                if (new FileInfo(dest).Length <= MaxVideoBytes)
                {
                    videoRel = Normalize(Path.Join(relDir, "video.webm"));
                }
                else
                {
                    File.Delete(dest);
                }
            }
        }

        var artifacts = new BrowserVerificationArtifacts(
            Normalize(Path.Join(relDir, "report.json")),
            Normalize(Path.Join(relDir, "report.md")), traceRel, videoRel, screenshots);
        var report = new BrowserVerificationReport(
            id, status, SanitizeUrl(url), finalUrl is null ? null : SanitizeUrl(finalUrl),
            steps, assertions, console, network, artifacts, error);
        await File.WriteAllTextAsync(Path.Join(absDir, "report.json"),
            JsonSerializer.Serialize(report, CachedJsonSerializerOptions), ct);
        await File.WriteAllTextAsync(Path.Join(absDir, "report.md"), Markdown(report), ct);
        return report;
    }

    /// <summary>Liga os observadores de console/network na página: erros de
    /// console/pageerror viram entradas clipadas, falhas de request e
    /// respostas >= 400 viram falhas de rede com URL sanitizada e segredos
    /// redigidos.</summary>
    private static void WirePageObservers(
        IPage page, List<BrowserConsoleEntry> console, List<BrowserNetworkFailure> network)
    {
        page.Console += (_, msg) => AddConsole(console, msg.Type, msg.Text);
        page.PageError += (_, err) => AddConsole(console, "pageerror", err);
        page.RequestFailed += (_, request) => network.Add(new BrowserNetworkFailure(
            request.Method, SanitizeUrl(request.Url), null,
            Clip(RedactSecrets(request.Failure ?? "request failed"))));
        page.Response += (_, response) =>
        {
            if (response.Status >= 400)
            {
                network.Add(new BrowserNetworkFailure(
                    response.Request.Method, SanitizeUrl(response.Url), response.Status, null));
            }
        };
    }

    /// <summary>Executa os passos do cenário consumindo budget de ações por
    /// passo: falha registra o passo com a mensagem clipada e relança para o
    /// fluxo de erro do verify.</summary>
    private async Task RunScenarioStepsAsync(
        IPage page, JsonElement[] stepArray, string runId, int stepTimeoutMs,
        List<BrowserStepResult> steps, CancellationToken verifyCt)
    {
        for (var i = 0; i < stepArray.Length; i++)
        {
            verifyCt.ThrowIfCancellationRequested();
            var step = stepArray[i];
            var action = Prop(step, "act") ?? Prop(step, "action") ?? "";
            var target = Prop(step, "selector") ?? Prop(step, "key") ?? "";
            try
            {
                if (!sessions.TryConsumeAction(runId))
                {
                    throw new InvalidOperationException(
                        $"Budget de ações de browser esgotado ({sessions.MaxActionsPerRun}/run).");
                }
                await RunStepAsync(page, step, action, stepTimeoutMs).WaitAsync(verifyCt);
                steps.Add(new BrowserStepResult(i, action, target, true, null));
            }
            catch (Exception ex) when (ex is PlaywrightException or InvalidOperationException or TimeoutException)
            {
                steps.Add(new BrowserStepResult(i, action, target, false, Clip(ex.Message)));
                throw;
            }
        }
    }

    /// <summary>
    /// Executa a operação de step de forma assíncrona.
    /// </summary>
    private static async Task RunStepAsync(IPage page, JsonElement step, string action, int stepTimeoutMs)
    {
        var selector = Prop(step, "selector");
        switch (action)
        {
            case "click" when selector is not null:
                await page.Locator(selector).First.ClickAsync(new LocatorClickOptions { Timeout = stepTimeoutMs });
                break;
            case "fill" when selector is not null:
                await page.Locator(selector).First.FillAsync(Prop(step, "value") ?? "",
                    new LocatorFillOptions { Timeout = stepTimeoutMs });
                break;
            case "press":
                await page.Keyboard.PressAsync(Prop(step, "key") ?? "Enter");
                break;
            case "select" when selector is not null:
                await page.Locator(selector).First.SelectOptionAsync(Prop(step, "value") ?? "",
                    new LocatorSelectOptionOptions { Timeout = stepTimeoutMs });
                break;
            case "scroll":
                await page.Mouse.WheelAsync(0, Num(step, "deltaY") ?? 600);
                break;
            case "wait" :
                await page.WaitForTimeoutAsync(Num(step, "ms") ?? 500);
                break;
            case "wait_for_selector" when selector is not null:
                await page.Locator(selector).First.WaitForAsync(new LocatorWaitForOptions { Timeout = stepTimeoutMs });
                break;
            default:
                throw new InvalidOperationException($"Passo inválido ou sem selector: '{action}'.");
        }
    }

    /// <summary>
    /// Avalia assertion de forma assíncrona.
    /// </summary>
    private static async Task<BrowserAssertionResult> EvaluateAssertionAsync(
        IPage page, JsonElement assertion,
        IReadOnlyList<BrowserConsoleEntry> console,
        IReadOnlyList<BrowserNetworkFailure> network)
    {
        var type = Prop(assertion, "type") ?? "";
        var selector = Prop(assertion, "selector") ?? "";
        try
        {
            switch (type)
            {
                case "no_console_errors":
                {
                    var errors = console.Where(e => e.Type is BrowserVerificationReport.ConsoleErrorType or "pageerror").ToList();
                    return new(type, "", errors.Count == 0,
                        errors.Count == 0 ? "sem erros de console" : string.Join(" | ", errors.Take(3).Select(e => e.Text)));
                }
                case "no_failed_network":
                    return new(type, "", network.Count == 0,
                        network.Count == 0 ? "sem falhas de rede" : string.Join(" | ", network.Take(3).Select(n => $"{n.Method} {n.Url} {n.Status}")));
                case "visible":
                {
                    await page.Locator(selector).First.WaitForAsync(
                        new LocatorWaitForOptions { Timeout = 5_000 });
                    var visible = await page.Locator(selector).First.IsVisibleAsync();
                    return new(type, selector, visible, visible ? "elemento visível" : "elemento não visível");
                }
                case "text":
                {
                    var expected = Prop(assertion, "contains") ?? "";
                    var text = await page.Locator(selector).First.InnerTextAsync(
                        new LocatorInnerTextOptions { Timeout = 5_000 });
                    var ok = text.Contains(expected, StringComparison.OrdinalIgnoreCase);
                    return new(type, selector, ok,
                        ok ? "texto encontrado" : $"esperava '{expected}', obteve '{Clip(text, 160)}'");
                }
                case "url_contains":
                {
                    var expected = Prop(assertion, "contains") ?? "";
                    var ok = page.Url.Contains(expected, StringComparison.OrdinalIgnoreCase);
                    return new(type, page.Url, ok,
                        ok ? "URL contém o trecho" : $"URL final: {SanitizeUrl(page.Url)}");
                }
                default:
                    return new(type, selector, false, $"assertion desconhecida '{type}'");
            }
        }
        catch (PlaywrightException ex)
        {
            return new(type, selector, false, Clip(ex.Message));
        }
    }

    /// <summary>
    /// Captura captura de tela de forma assíncrona.
    /// </summary>
    private static async Task<string?> CaptureScreenshotAsync(
        IPage page, string absDir, string relDir, string name)
    {
        try
        {
            var file = Path.Join(absDir, $"{name}.png");
            await page.ScreenshotAsync(new PageScreenshotOptions
            {
                Path = file,
                Type = ScreenshotType.Png,
                FullPage = true,
            });
            return File.Exists(file) ? Normalize(Path.Join(relDir, $"{name}.png")) : null;
        }
        catch (PlaywrightException)
        {
            return null;
        }
    }

    /// <summary>Redige query params sensíveis e fragmentos de URL.</summary>
    public static string SanitizeUrl(string raw)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            return raw;
        }
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part =>
            {
                var key = part.Split('=', 2)[0];
                return SensitiveQueryKeys.Contains(Uri.UnescapeDataString(key))
                    ? key + "=[redacted]" : part;
            });
        var builder = new UriBuilder(uri)
        {
            Query = string.Join('&', query),
            Fragment = string.Empty,
            UserName = string.IsNullOrEmpty(uri.UserInfo) ? string.Empty : "[redacted]",
            Password = string.Empty,
        };
        return builder.Uri.ToString();
    }


    /// <summary>Redige padrões comuns de credencial em texto livre.</summary>
    public static string RedactSecrets(string text)
    {
        var redacted = System.Text.RegularExpressions.Regex.Replace(
            text, @"(?i)(authorization\s*[:=]\s*bearer\s+)[^\s,;]+", "$1[redacted]",
            System.Text.RegularExpressions.RegexOptions.None, RegexDefaults.MatchTimeout);
        redacted = System.Text.RegularExpressions.Regex.Replace(
            redacted, @"(?i)((?:api[_-]?key|token|secret|password)\s*[:=]\s*)[^\s,;]+", "$1[redacted]",
            System.Text.RegularExpressions.RegexOptions.None, RegexDefaults.MatchTimeout);
        return redacted;
    }

    /// <summary>
    /// Adiciona console.
    /// </summary>
    private static void AddConsole(List<BrowserConsoleEntry> entries, string type, string text)
    {
        if (entries.Count < 200)
        {
            entries.Add(new BrowserConsoleEntry(type, Clip(RedactSecrets(text))));
        }
    }

    /// <summary>
    /// Retorna Markdown de o item.
    /// </summary>
    private static string Markdown(BrowserVerificationReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Browser verification — {report.Status}");
        sb.AppendLine();
        sb.AppendLine($"- URL: {report.Url}");
        sb.AppendLine($"- Final URL: {report.FinalUrl ?? "(não alcançada)"}");
        if (report.Error is not null) sb.AppendLine($"- Error: {report.Error}");
        sb.AppendLine($"- Assertions: {report.Assertions.Count(a => a.Passed)}/{report.Assertions.Count} passed");
        sb.AppendLine($"- Console errors: {report.ConsoleEntries.Count(e => e.Type is BrowserVerificationReport.ConsoleErrorType or "pageerror")}");
        sb.AppendLine($"- Network failures: {report.NetworkFailures.Count}");
        sb.AppendLine();
        sb.AppendLine("## Assertions");
        foreach (var a in report.Assertions)
        {
            sb.AppendLine($"- [{(a.Passed ? "x" : " ")}] `{a.Type}` {a.Target} — {a.Message}");
        }
        if (report.NetworkFailures.Count > 0)
        {
            sb.AppendLine("\n## Network failures");
            foreach (var n in report.NetworkFailures.Take(20))
            {
                sb.AppendLine($"- {n.Method} {n.Url} → {n.Status?.ToString() ?? n.Error}");
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Obtém o valor de uma propriedade do objeto informado.
    /// </summary>
    private static string? Prop(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var p)
            && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    /// <summary>
    /// Retorna número de o item.
    /// </summary>
    private static int? Num(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var p)
            && p.TryGetInt32(out var v) ? v : null;

    /// <summary>
    /// Verifica a condição associada a valor booleano.
    /// </summary>
    private static bool Bool(JsonElement el, string name, bool defaultValue) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var p)
            && p.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? p.GetBoolean() : defaultValue;

    /// <summary>
    /// Retorna os dados de clip.
    /// </summary>
    private static string Clip(string? value, int max = MaxEntryChars) =>
        string.IsNullOrEmpty(value) ? string.Empty
            : value.Length <= max ? value.ReplaceLineEndings(" ")
            : value[..max].ReplaceLineEndings(" ") + "…";

    /// <summary>
    /// Produz uma versão segura de valor informado.
    /// </summary>
    private static string Safe(string value) =>
        string.Concat(value.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));

    /// <summary>
    /// Normaliza o valor informado.
    /// </summary>
    private static string Normalize(string path) => path.Replace(Path.DirectorySeparatorChar, '/');
}
