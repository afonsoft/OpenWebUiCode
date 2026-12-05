using System.Text.Json;
using Microsoft.Extensions.Configuration;
using OpenWebUI.Infrastructure.ChatTools.Browser;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// <c>builtin:browser_verify</c> — verificação browser auditável
/// (SPEC-20261128-browser-verification-artifacts): executa cenário com steps
/// e assertions, persistindo relatório JSON/Markdown, screenshots, trace e
/// vídeo opt-in. Tier <see cref="ApprovalTier.Exec"/> porque os passos podem
/// clicar/preencher e mutar a aplicação verificada.
/// </summary>
public sealed class BrowserVerifyBuiltinTool(
    BrowserVerificationService verification,
    ConfigService config,
    IConfiguration configuration,
    RunArtifactService? artifacts = null) : IBuiltinChatTool
{
    /// <inheritdoc />
    public string Name => "browser_verify";

    /// <inheritdoc />
    public string Description =>
        "Verify a web flow in a browser and persist auditable evidence: "
        + "steps, assertions, console errors, network failures, screenshots, "
        + "optional Playwright trace/video, plus JSON/Markdown reports.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "url": { "type": "string", "description": "Absolute http(s) URL to verify, usually localhost." },
            "timeout_ms": { "type": "integer", "description": "Total verification timeout in ms (1000-120000).", "default": 60000 },
            "step_timeout_ms": { "type": "integer", "description": "Timeout per browser step/assertion in ms.", "default": 8000 },
            "steps": {
              "type": "array",
              "description": "Actions: click/fill/select/wait_for_selector need selector; press uses key; scroll uses deltaY; wait uses ms.",
              "items": {
                "type": "object",
                "properties": {
                  "act": { "type": "string", "enum": ["click", "fill", "press", "select", "scroll", "wait", "wait_for_selector"] },
                  "selector": { "type": "string" },
                  "value": { "type": "string" },
                  "key": { "type": "string" },
                  "deltaY": { "type": "integer" },
                  "ms": { "type": "integer" }
                },
                "required": ["act"]
              },
              "default": []
            },
            "assertions": {
              "type": "array",
              "description": "Assertions: no_console_errors, no_failed_network, visible, text, url_contains.",
              "items": {
                "type": "object",
                "properties": {
                  "type": { "type": "string", "enum": ["no_console_errors", "no_failed_network", "visible", "text", "url_contains"] },
                  "selector": { "type": "string" },
                  "contains": { "type": "string" }
                },
                "required": ["type"]
              },
              "default": []
            },
            "record": {
              "type": "object",
              "properties": {
                "trace": { "type": "boolean", "default": true },
                "video": { "type": "boolean", "default": false },
                "screenshot": { "type": "boolean", "default": true }
              }
            }
          },
          "required": ["url"]
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Exec;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var enabled =
            string.Equals(configuration["BrowserTools:Enabled"], "true",
                StringComparison.OrdinalIgnoreCase)
            || await config.GetAsync(BrowserScreenshotBuiltinTool.EnabledKey, false, ct);
        if (!enabled)
        {
            return new BuiltinToolResult(
                "Erro: browser_verify está desabilitada — o administrador liga em "
                + "PUT /api/v1/browser/config ou env BrowserTools__Enabled=true.");
        }
        var url = args.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String
            ? u.GetString() : null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            return new BuiltinToolResult("URL inválida — use http(s) absoluta.");
        }
        if (await SsrfGuard.IsBlockedAsync(uri.Host, allowLoopback: true, ct))
        {
            return new BuiltinToolResult(
                $"Erro: host '{uri.Host}' resolve para endereço privado de rede — "
                + "bloqueado (apenas loopback/localhost é permitido).");
        }

        var report = await verification.VerifyAsync(
            args, context.WorkspacePath, context.UserId,
            context.ChatId ?? "no-chat", context.RunId ?? "no-run", ct);
        var summary = report.Summary();
        string? artifactId = null;
        if (artifacts is not null && context.ChatId is not null && context.RunId is not null)
        {
            var markdown = File.Exists(report.Artifacts.Markdown)
                ? await File.ReadAllTextAsync(report.Artifacts.Markdown, ct)
                : null;
            var artifact = await artifacts.UpsertAsync(
                context.UserId, context.ChatId, context.RunId,
                $"browser-verify:{context.RunId}:{report.Id}", "browser_evidence",
                $"Verificação browser {report.Status}", markdown, report.Artifacts.Report,
                $"Browser verification {report.Status}: {report.Assertions.Count(a => a.Passed)}/{report.Assertions.Count} assertions",
                new { report.Id, report.Status, report.Url, report.FinalUrl, summary, artifacts = report.Artifacts }, ct);
            artifactId = artifact.Id;
        }
        var text = $"browser_verify {report.Status}: {report.Assertions.Count(a => a.Passed)}/"
            + $"{report.Assertions.Count} assertions, "
            + $"{System.Text.Json.JsonSerializer.Serialize(summary)}. "
            + $"Report: {report.Artifacts.Markdown}";
        if (report.Error is not null)
        {
            text += $" | error: {report.Error}";
        }
        return new BuiltinToolResult(text, new
        {
            status = report.Status,
            artifact = report.Artifacts,
            summary,
            assertions = report.Assertions,
            consoleErrors = report.ConsoleEntries.Where(e => e.Type is "error" or "pageerror").ToList(),
            networkFailures = report.NetworkFailures,
            error = report.Error,
            artifactId,
        });
    }
}
