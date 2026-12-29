using System.Diagnostics;
using System.Diagnostics.Metrics;
using OpenWebUI.Application.Interfaces;
using OpenWebUI.Infrastructure.Runs;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261218-otel-audit-minimal RF-002/RF-003/RF-004: observer OTel
/// cria spans/métricas estruturais sem payload nem labels de cardinalidade
/// alta.
/// </summary>
[TestFixture]
public class OpenTelemetryRunObserverTests
{
    [Test]
    public async Task Observer_RunETool_CriaSpansEstruturaisSemConteudoSensivel()
    {
        var stopped = new List<Activity>();
        using var listener = new ActivityListener();
        listener.ShouldListenTo = static source => source.Name == AgentTelemetry.ActivitySourceName;
        listener.Sample = SampleAllDataAndRecorded;
        listener.ActivityStopped = stopped.Add;
        ActivitySource.AddActivityListener(listener);

        var observer = new OpenTelemetryRunObserver();
        await PublishAsync(observer, "run.started", "{}");
        Assert.That(Activity.Current, Is.Null,
            "span lógico da run não pode vazar como Activity.Current para o pipeline");
        await PublishAsync(observer, "tool_call",
            """{"id":"call-1","name":"builtin_shell_exec","args":"SECRET-PAYLOAD"}""");
        await Task.Delay(2);
        await PublishAsync(observer, "tool_result",
            """{"callId":"call-1","output":"SECRET-OUTPUT","denied":false}""");
        await PublishAsync(observer, "run.completed", "{}");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stopped.Select(a => a.OperationName),
                Does.Contain("agent.tool").And.Contain("agent.run"));
            var tool = stopped.Single(a => a.OperationName == "agent.tool");
            Assert.That(tool.GetTagItem("tool.class"), Is.EqualTo("builtin"));
            Assert.That(tool.GetTagItem("outcome"), Is.EqualTo("completed"));
            Assert.That(tool.GetTagItem("tool.args"), Is.Null);
            Assert.That(tool.GetTagItem("output"), Is.Null);
            Assert.That(string.Join('|', tool.Tags.Select(t => $"{t.Key}={t.Value}")),
                Does.Not.Contain("SECRET-PAYLOAD").And.Not.Contain("SECRET-OUTPUT"));

            var run = stopped.Single(a => a.OperationName == "agent.run");
            Assert.That(run.GetTagItem("outcome"), Is.EqualTo("completed"));
        }
    }

    [Test]
    public async Task Observer_Metricas_UsaLabelsControladasENuncaNomeBrutoDaTool()
    {
        var measurements = new List<(string Instrument, double Value, Dictionary<string, string?> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = static (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentTelemetry.MeterName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            measurements.Add((instrument.Name, value, CopyTags(tags))));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
            measurements.Add((instrument.Name, value, CopyTags(tags))));
        listener.Start();

        var observer = new OpenTelemetryRunObserver();
        await PublishAsync(observer, "run.started", "{}");
        Assert.That(Activity.Current, Is.Null,
            "span lógico da run não pode vazar como Activity.Current para o pipeline");
        await PublishAsync(observer, "tool_call",
            """{"id":"call-x","name":"custom_tool_with_arbitrary_secret_name"}""");
        await PublishAsync(observer, "tool_result",
            """{"callId":"call-x","denied":true}""");
        await PublishAsync(observer, "run.failed", "{}");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(measurements.Select(m => m.Instrument),
                Does.Contain("openwebui.agent.runs")
                    .And.Contain("openwebui.agent.run.duration")
                    .And.Contain("openwebui.agent.tool.calls")
                    .And.Contain("openwebui.agent.tool.duration"));
            var toolCall = measurements.Single(m => m.Instrument == "openwebui.agent.tool.calls");
            Assert.That(toolCall.Tags["tool_class"], Is.EqualTo("custom"));
            Assert.That(toolCall.Tags.Values,
                Has.None.EqualTo("custom_tool_with_arbitrary_secret_name"));
            var run = measurements.Single(m => m.Instrument == "openwebui.agent.runs");
            Assert.That(run.Tags["outcome"], Is.EqualTo("failed"));
        }
    }

    [Test]
    public async Task Observer_ToolResultCancelado_PropagaOutcomeCancelado()
    {
        // SPEC-20261224-tool-cancellation-terminal RF-004: telemetria não
        // pode confundir cancelamento terminal com completion comum.
        var stopped = new List<Activity>();
        using var listener = new ActivityListener();
        listener.ShouldListenTo = static source => source.Name == AgentTelemetry.ActivitySourceName;
        listener.Sample = SampleAllDataAndRecorded;
        listener.ActivityStopped = stopped.Add;
        ActivitySource.AddActivityListener(listener);
        var observer = new OpenTelemetryRunObserver();

        await PublishAsync(observer, "run.started", "{}");
        await PublishAsync(observer, "tool_call",
            """{"id":"call-cancel","name":"builtin_file_read"}""");
        await PublishAsync(observer, "tool_result",
            """{"callId":"call-cancel","denied":false,"result":{"errorCode":"tool_cancelled","errorRetryable":false,"runtime":{"status":"cancelled"}}}""");
        await PublishAsync(observer, "run.stopped", "{}");

        var tool = stopped.Single(a => a.OperationName == "agent.tool");
        Assert.That(tool.GetTagItem("outcome"), Is.EqualTo("cancelled"));
    }

    [Test]
    public async Task Observer_EventosSeguranca_ContaTiposConhecidosEIgnotaPayloadInvalido()
    {
        var measurements = new List<(string Instrument, Dictionary<string, string?> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = static (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == AgentTelemetry.MeterName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measurements.Add((instrument.Name, CopyTags(tags))));
        listener.Start();

        var observer = new OpenTelemetryRunObserver();
        await PublishAsync(observer, "hook.decision",
            """{"decision":"untrusted"}""");
        await PublishAsync(observer, "permission.smart.deny",
            """{"decision":"deny"}""");
        await PublishAsync(observer, "prompt_injection_probe",
            """{"count":2}""");
        await PublishAsync(observer, "hook.decision", "{broken");

        var security = measurements
            .Where(m => m.Instrument == "openwebui.security.events")
            .Select(m => (m.Tags["security_event"], m.Tags["decision"]))
            .ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(security, Does.Contain(("hook", "untrusted")));
            Assert.That(security, Does.Contain(("permission", "deny")));
            Assert.That(security, Does.Contain(("prompt_injection", "warning")));
            Assert.That(security.Count(s => s.Item1 == "hook"), Is.EqualTo(1),
                "payload inválido não pode duplicar contagem nem derrubar observer");
        }
    }

    [Test]
    public async Task Observer_ToolResultSemCallConhecida_NaoFalhaNemCriaSpanOrfao()
    {
        var observer = new OpenTelemetryRunObserver();
        await PublishAsync(observer, "run.started", "{}");
        await PublishAsync(observer, "tool_result", """{"callId":"desconhecida"}""");
        await PublishAsync(observer, "run.stopped", "{}");
        Assert.Pass("observer ignorou resultado órfão sem exceção");
    }


    [Test]
    public async Task Observer_CancellationTokenCancelado_IgnoraEvento()
    {
        var observer = new OpenTelemetryRunObserver();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await observer.OnRunEventAsync(
            new AgentRunEvent("run-cancel", "chat", "user", "run.started", "{}"),
            cts.Token);
    }

    [Test]
    public async Task Observer_EventosIncompletosOuForaDoEscopo_SaoIgnoradosSemFalha()
    {
        var observer = new OpenTelemetryRunObserver();

        await PublishAsync(observer, "tool_call", """{"name":"builtin_shell_exec"}""");
        await PublishAsync(observer, "tool_result", """{"denied":false}""");
        await PublishAsync(observer, "step_started", """{"step":1}""");
        await PublishAsync(observer, "permission.deny", "{}");
        await PublishAsync(observer, "run.failed", "{}");
    }

    [Test]
    public async Task Observer_ToolComIdsAlternativosEDeniedInvalido_ConcluiSemFalha()
    {
        var observer = new OpenTelemetryRunObserver();

        await PublishAsync(observer, "tool_call",
            """{"callId":"call-alt","name":"mcp_tool"}""");
        await PublishAsync(observer, "tool_result",
            """{"id":"call-alt","denied":"not-a-boolean"}""");
    }

    [Test]
    public async Task Observer_RunReiniciadaSemIds_EncerraSpanAnterior()
    {
        var stopped = new List<Activity>();
        using var listener = new ActivityListener();
        listener.ShouldListenTo = static source => source.Name == AgentTelemetry.ActivitySourceName;
        listener.Sample = SampleAllDataAndRecorded;
        listener.ActivityStopped = stopped.Add;
        ActivitySource.AddActivityListener(listener);
        var observer = new OpenTelemetryRunObserver();

        await observer.OnRunEventAsync(
            new AgentRunEvent("run-a", null, null, "run.started", "{}"),
            CancellationToken.None);
        await PublishAsync(observer, "run.started", "{}");
        await PublishAsync(observer, "run.completed", "{}");

        Assert.That(
            stopped.Count(activity => activity.OperationName == "agent.run"),
            Is.GreaterThanOrEqualTo(2));
    }

    private static ActivitySamplingResult SampleAllDataAndRecorded(
        ref ActivityCreationOptions<ActivityContext> _) =>
        ActivitySamplingResult.AllDataAndRecorded;

    private static async Task PublishAsync(
        OpenTelemetryRunObserver observer, string type, string payload) =>
        await observer.OnRunEventAsync(
            new AgentRunEvent("run-1", "chat-1", "user-1", type, payload),
            CancellationToken.None);

    private static Dictionary<string, string?> CopyTags(
        ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var copy = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var tag in tags)
        {
            copy[tag.Key] = tag.Value?.ToString();
        }
        return copy;
    }
}
