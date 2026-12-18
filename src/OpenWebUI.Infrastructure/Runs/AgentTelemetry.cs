using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace OpenWebUI.Infrastructure.Runs;

/// <summary>
/// Ponto único de instrumentação vendor-neutral do harness de agente
/// (SPEC-20261218-otel-audit-minimal RF-002/RF-003). Labels de métricas
/// são sempre normalizadas para conjuntos pequenos; ids ficam restritos a
/// traces, nunca a métricas.
/// </summary>
public static class AgentTelemetry
{
    /// <summary>Nome do ActivitySource exportado pela composição OTel.</summary>
    public const string ActivitySourceName = "OpenWebUI.Agent";

    /// <summary>Nome do Meter exportado pela composição OTel.</summary>
    public const string MeterName = "OpenWebUI.Agent";

    /// <summary>Source de spans estruturais de run/tool.</summary>
    public static readonly ActivitySource ActivitySource = new(ActivitySourceName);

    private static readonly Meter MeterInstance = new(MeterName);

    private static readonly Counter<long> RunsCounter =
        MeterInstance.CreateCounter<long>(
            "openwebui.agent.runs",
            unit: "{run}",
            description: "Runs terminais do agente por outcome.");

    private static readonly Histogram<double> RunDuration =
        MeterInstance.CreateHistogram<double>(
            "openwebui.agent.run.duration",
            unit: "s",
            description: "Duração de runs terminais do agente.");

    private static readonly Counter<long> ToolCallsCounter =
        MeterInstance.CreateCounter<long>(
            "openwebui.agent.tool.calls",
            unit: "{call}",
            description: "Tool calls do agente por classe/outcome.");

    private static readonly Histogram<double> ToolDuration =
        MeterInstance.CreateHistogram<double>(
            "openwebui.agent.tool.duration",
            unit: "s",
            description: "Duração de tool calls do agente.");

    private static readonly Counter<long> SecurityEventsCounter =
        MeterInstance.CreateCounter<long>(
            "openwebui.security.events",
            unit: "{event}",
            description: "Eventos estruturais de segurança do harness.");

    /// <summary>Normaliza outcome de run para label controlada.</summary>
    public static string NormalizeOutcome(string? value) => value?.ToLowerInvariant() switch
    {
        "completed" or "complete" or "ok" => "completed",
        "failed" or "failure" or "error" => "failed",
        "stopped" or "cancelled" or "canceled" => "stopped",
        "denied" => "denied",
        _ => "unknown",
    };

    /// <summary>Normaliza decisões de segurança para label controlada.</summary>
    public static string NormalizeDecision(string? value) => value?.ToLowerInvariant() switch
    {
        "allow" or "allowed" => "allow",
        "deny" or "denied" => "deny",
        "ask" => "ask",
        "untrusted" => "untrusted",
        "executed" => "executed",
        "skipped" => "skipped",
        "warning" => "warning",
        "block" or "blocked" => "blocked",
        _ => "unknown",
    };

    /// <summary>Classifica nomes de função em buckets fixos de baixa cardinalidade.</summary>
    public static string ToolClass(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "unknown";
        }
        if (name.StartsWith("builtin_", StringComparison.Ordinal))
        {
            return "builtin";
        }
        if (name.StartsWith("mcp_", StringComparison.Ordinal))
        {
            return "mcp";
        }
        return "custom";
    }

    /// <summary>Registra uma run terminal.</summary>
    public static void RecordRun(string outcome, double durationSeconds)
    {
        var normalized = NormalizeOutcome(outcome);
        KeyValuePair<string, object?> outcomeTag = new("outcome", normalized);
        RunsCounter.Add(1, outcomeTag);
        RunDuration.Record(Math.Max(0, durationSeconds), outcomeTag);
    }

    /// <summary>Registra uma tool call liquidada.</summary>
    public static void RecordToolCall(string? toolName, string outcome, double durationSeconds)
    {
        KeyValuePair<string, object?> classTag = new("tool_class", ToolClass(toolName));
        KeyValuePair<string, object?> outcomeTag = new("outcome", NormalizeOutcome(outcome));
        ToolCallsCounter.Add(1, classTag, outcomeTag);
        ToolDuration.Record(Math.Max(0, durationSeconds), classTag, outcomeTag);
    }

    /// <summary>Registra um evento estrutural de segurança.</summary>
    public static void RecordSecurityEvent(string securityEvent, string decision)
    {
        SecurityEventsCounter.Add(1,
            new KeyValuePair<string, object?>("security_event", securityEvent),
            new KeyValuePair<string, object?>("decision", NormalizeDecision(decision)));
    }
}
