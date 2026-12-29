using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using OpenWebUI.Api.Telemetry;
using OpenWebUI.Infrastructure.Runs;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261218-otel-audit-minimal RF-001: resolução opt-in da
/// configuração OpenTelemetry, compatível com chaves hierárquicas e
/// variáveis OTel usuais.
/// </summary>
[TestFixture]
public class OpenTelemetryConfigurationTests
{
    [Test]
    public void Configuracao_Ausente_DefaultDesligadoComEndpointLocal()
    {
        var settings = OpenTelemetryConfiguration.Resolve(Configuration([]));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(settings.Enabled, Is.False);
            Assert.That(settings.ServiceName, Is.EqualTo("openwebui-dotnet"));
            Assert.That(settings.Endpoint.ToString(), Is.EqualTo("http://localhost:4317/"));
        }
    }

    [Test]
    public void Configuracao_HierarquicaEVariaveisOtel_HabilitamComPrecedencia()
    {
        var settings = OpenTelemetryConfiguration.Resolve(Configuration(new Dictionary<string, string?>
        {
            ["OpenTelemetry:Enabled"] = "true",
            ["OpenTelemetry:ServiceName"] = "svc-config",
            ["OpenTelemetry:Endpoint"] = "http://collector:4317",
            ["OTEL_SERVICE_NAME"] = "svc-env",
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://env-collector:4317",
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(settings.Enabled, Is.True);
            Assert.That(settings.ServiceName, Is.EqualTo("svc-config"));
            Assert.That(settings.Endpoint.ToString(), Is.EqualTo("http://collector:4317/"));
        }
    }

    [Test]
    public void Configuracao_VariavelOtelSozinha_HabilitaSemChaveHierarquica()
    {
        var settings = OpenTelemetryConfiguration.Resolve(Configuration(new Dictionary<string, string?>
        {
            ["OTEL_ENABLED"] = "true",
            ["OTEL_SERVICE_NAME"] = "svc-env",
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://collector:4317",
        }));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(settings.Enabled, Is.True);
            Assert.That(settings.ServiceName, Is.EqualTo("svc-env"));
            Assert.That(settings.Endpoint.Host, Is.EqualTo("collector"));
        }
    }

    [Test]
    public void Configuracao_EndpointInvalido_FalhaExplicito()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            OpenTelemetryConfiguration.Resolve(Configuration(new Dictionary<string, string?>
            {
                ["OpenTelemetry:Enabled"] = "true",
                ["OpenTelemetry:Endpoint"] = "nota-url",
            })));
        Assert.That(ex!.Message, Does.Contain("OpenTelemetry endpoint"));
        var invalidScheme = Assert.Throws<InvalidOperationException>(() =>
            OpenTelemetryConfiguration.Resolve(Configuration(new Dictionary<string, string?>
            {
                ["OpenTelemetry:Enabled"] = "true",
                ["OpenTelemetry:Endpoint"] = "ftp://collector:4317",
            })));
        Assert.That(invalidScheme!.Message, Does.Contain("OpenTelemetry endpoint"));
    }

    private static IConfiguration Configuration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();
}

/// <summary>
/// SPEC-20261218-otel-audit-minimal RF-002: auto-instrumentação HTTP não
/// pode vazar tokens/keys de query string para o backend OTel.
/// </summary>
[TestFixture]
public class SanitizingHttpActivityProcessorTests
{
    [Test]
    public void Processor_UrlComSegredos_RemovePathEQueryAntesDaExportacao()
    {
        using var source = new ActivitySource("test-http-sanitizer");
        using var listener = new ActivityListener();
        listener.ShouldListenTo = static _ => true;
        listener.Sample = SampleAllData;
        ActivitySource.AddActivityListener(listener);

        using var activity = source.StartActivity()!;
        activity.SetTag("url.full", "https://api.example/path?api_key=secret-token&x=1");
        activity.SetTag("http.url", "https://api.example/path?access_token=secret-token");
        activity.SetTag("http.target", "/api/v1/hooks/secret-token?sig=secret-token");
        activity.DisplayName = "POST /api/v1/hooks/secret-token";
        activity.SetTag("url.query", "api_key=secret-token");
        activity.SetTag("http.query", "api_key=secret-token");
        activity.SetTag("url.path", "/bot123456789:AA-secret-token/sendMessage");
        activity.SetTag("http.path", "/bot123456789:AA-secret-token/sendMessage");

        new SanitizingHttpActivityProcessor().OnEnd(activity);

        var serialized = string.Join('|', activity.Tags.Select(t => $"{t.Key}={t.Value}"));
        var urlFull = activity.GetTagItem("url.full");
        var httpUrl = activity.GetTagItem("http.url");
        var target = activity.GetTagItem("http.target");
        var displayName = activity.DisplayName;
        var urlPath = activity.GetTagItem("url.path");
        var httpPath = activity.GetTagItem("http.path");
        var urlQuery = activity.GetTagItem("url.query");
        var httpQuery = activity.GetTagItem("http.query");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(urlFull, Is.EqualTo("https://api.example/"));
            Assert.That(httpUrl, Is.EqualTo("https://api.example/"));
            Assert.That(target, Is.EqualTo("/"));
            Assert.That(displayName, Is.EqualTo("POST /"));
            Assert.That(urlPath, Is.EqualTo("/"));
            Assert.That(httpPath, Is.EqualTo("/"));
            Assert.That(urlQuery, Is.Null);
            Assert.That(httpQuery, Is.Null);
            Assert.That(serialized, Does.Not.Contain("secret-token"));
        }
    }

    [Test]
    public void Processor_UrlTelegramComTokenNoPath_RemoveCredencial()
    {
        using var source = new ActivitySource("test-http-sanitizer-telegram");
        using var listener = new ActivityListener();
        listener.ShouldListenTo = static _ => true;
        listener.Sample = SampleAllData;
        ActivitySource.AddActivityListener(listener);

        using var activity = source.StartActivity()!;
        const string token = "123456789:AA-secret-token";
        activity.SetTag("url.full", $"https://api.telegram.org/bot{token}/sendMessage");
        activity.DisplayName = $"GET /bot{token}/sendMessage";

        new SanitizingHttpActivityProcessor().OnEnd(activity);

        var serialized = string.Join('|', activity.Tags.Select(t => $"{t.Key}={t.Value}"));
        var urlFull = activity.GetTagItem("url.full");
        var displayName = activity.DisplayName;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(urlFull, Is.EqualTo("https://api.telegram.org/"));
            Assert.That(displayName, Is.EqualTo("GET /"));
            Assert.That(serialized + displayName, Does.Not.Contain(token));
        }
    }

    private static ActivitySamplingResult SampleAllData(
        ref ActivityCreationOptions<ActivityContext> _) =>
        ActivitySamplingResult.AllData;
}
