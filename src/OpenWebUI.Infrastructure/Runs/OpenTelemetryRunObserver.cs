using System.Diagnostics;
using System.Text.Json;
using OpenWebUI.Application.Interfaces;

namespace OpenWebUI.Infrastructure.Runs;

/// <summary>
/// Observer OTel do ciclo de vida de runs
/// (SPEC-20261218-otel-audit-minimal RF-002/RF-003/RF-004): converte os
/// eventos internos já higienizados em spans/métricas estruturais. Nunca
/// copia argumentos, output, prompt ou mensagens de erro para telemetria.
/// </summary>
public sealed class OpenTelemetryRunObserver : IAgentRunObserver
{
    private readonly Dictionary<string, ToolObservation> _tools = new(StringComparer.Ordinal);
    private Activity? _runActivity;
    private long _runStartedTimestamp;

    /// <summary>Processa um evento de run sem nunca propagar falha.</summary>
    public Task OnRunEventAsync(AgentRunEvent e, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return Task.CompletedTask;
        }

        try
        {
            switch (e.Type)
            {
                case "run.started":
                    StartRun(e);
                    break;
                case "tool_call":
                    StartTool(e);
                    break;
                case "tool_result":
                    FinishTool(e);
                    break;
                case "run.completed" or "run.failed" or "run.stopped":
                    FinishRun(e.Type["run.".Length..]);
                    break;
                default:
                    RecordSecurity(e);
                    break;
            }
        }
        catch (JsonException)
        {
            // Eventos internos são best-effort; payload malformado é ignorado.
        }
        return Task.CompletedTask;
    }

    private void StartRun(AgentRunEvent e)
    {
        _runStartedTimestamp = Stopwatch.GetTimestamp();
        _runActivity?.Stop();
        _runActivity = AgentTelemetry.ActivitySource.StartActivity(
            "agent.run",
            ActivityKind.Internal,
            default(ActivityContext));
        if (_runActivity is not null)
        {
            _runActivity.SetTag("run.id", e.RunId);
            if (!string.IsNullOrWhiteSpace(e.ChatId))
            {
                _runActivity.SetTag("chat.id", e.ChatId);
            }
            if (!string.IsNullOrWhiteSpace(e.UserId))
            {
                _runActivity.SetTag("user.id", e.UserId);
            }
        }
    }

    private void StartTool(AgentRunEvent e)
    {
        using var doc = JsonDocument.Parse(e.PayloadJson);
        var callId = StringProperty(doc.RootElement, "id")
            ?? StringProperty(doc.RootElement, "callId");
        if (string.IsNullOrWhiteSpace(callId))
        {
            return;
        }

        var name = StringProperty(doc.RootElement, "name");
        var toolClass = AgentTelemetry.ToolClass(name);
        var parent = _runActivity?.Context ?? default;
        var activity = AgentTelemetry.ActivitySource.StartActivity(
            "agent.tool", ActivityKind.Internal, parent);
        if (activity is not null)
        {
            activity.SetTag("tool.call_id", callId);
            activity.SetTag("tool.class", toolClass);
        }
        _tools[callId] = new ToolObservation(
            name, Stopwatch.GetTimestamp(), activity);
    }

    private void FinishTool(AgentRunEvent e)
    {
        using var doc = JsonDocument.Parse(e.PayloadJson);
        var callId = StringProperty(doc.RootElement, "callId")
            ?? StringProperty(doc.RootElement, "id");
        if (string.IsNullOrWhiteSpace(callId)
            || !_tools.Remove(callId, out var observation))
        {
            return;
        }

        var outcome = BoolProperty(doc.RootElement, "denied") == true
            ? "denied"
            : IsCancelledToolResult(doc.RootElement) ? "cancelled" : "completed";
        var elapsed = ElapsedSeconds(observation.StartedTimestamp);
        observation.Activity?.SetTag("outcome", outcome);
        observation.Activity?.Stop();
        AgentTelemetry.RecordToolCall(observation.Name, outcome, elapsed);
    }

    private void FinishRun(string outcome)
    {
        var normalized = AgentTelemetry.NormalizeOutcome(outcome);
        var elapsed = _runStartedTimestamp == 0
            ? 0 : ElapsedSeconds(_runStartedTimestamp);
        _runActivity?.SetTag("outcome", normalized);
        _runActivity?.Stop();
        _runActivity = null;
        AgentTelemetry.RecordRun(normalized, elapsed);
    }

    private static void RecordSecurity(AgentRunEvent e)
    {
        if (e.Type is not ("hook.decision" or "prompt_injection_probe")
            && !e.Type.StartsWith("permission.", StringComparison.Ordinal))
        {
            return;
        }

        using var doc = JsonDocument.Parse(e.PayloadJson);
        if (e.Type == "hook.decision")
        {
            var decision = StringProperty(doc.RootElement, "decision");
            if (!string.IsNullOrWhiteSpace(decision))
            {
                AgentTelemetry.RecordSecurityEvent("hook", decision);
            }
            return;
        }

        if (e.Type == "prompt_injection_probe")
        {
            AgentTelemetry.RecordSecurityEvent("prompt_injection", "warning");
            return;
        }

        var permissionDecision = StringProperty(doc.RootElement, "decision")
            ?? e.Type[e.Type.LastIndexOf('.')..].TrimStart('.');
        AgentTelemetry.RecordSecurityEvent("permission", permissionDecision);
    }

    private static bool IsCancelledToolResult(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("result", out var result)
            || result.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        if (StringProperty(result, "errorCode") is "tool_cancelled")
        {
            return true;
        }
        return result.TryGetProperty("runtime", out var runtime)
            && runtime.ValueKind == JsonValueKind.Object
            && StringProperty(runtime, "status") is "cancelled";
    }

    private static string? StringProperty(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool? BoolProperty(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty(name, out var value)
        && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private static double ElapsedSeconds(long startedTimestamp) =>
        (Stopwatch.GetTimestamp() - startedTimestamp) / (double)Stopwatch.Frequency;

    private sealed record ToolObservation(
        string? Name, long StartedTimestamp, Activity? Activity);
}
