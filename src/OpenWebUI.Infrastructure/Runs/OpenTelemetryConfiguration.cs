using Microsoft.Extensions.Configuration;

namespace OpenWebUI.Infrastructure.Runs;

/// <summary>Configuração efetiva da exportação OpenTelemetry.</summary>
public sealed record OpenTelemetrySettings(
    bool Enabled, string ServiceName, Uri Endpoint);

/// <summary>
/// Resolve configuração OpenTelemetry opt-in
/// (SPEC-20261218-otel-audit-minimal RF-001), aceitando chaves
/// hierárquicas do ASP.NET Core e as variáveis OTel usuais.
/// </summary>
public static class OpenTelemetryConfiguration
{
    private const string DefaultServiceName = "openwebui-dotnet";
    private const string DefaultEndpoint = "http://localhost:4317";

    /// <summary>Resolve as settings efetivas ou falha explicitamente em URL inválida.</summary>
    public static OpenTelemetrySettings Resolve(IConfiguration configuration)
    {
        var enabled = IsTrue(configuration["OpenTelemetry:Enabled"])
            || IsTrue(configuration["OTEL_ENABLED"]);
        var serviceName = FirstNonEmpty(
            configuration["OpenTelemetry:ServiceName"],
            configuration["OTEL_SERVICE_NAME"],
            DefaultServiceName);
        var endpointText = FirstNonEmpty(
            configuration["OpenTelemetry:Endpoint"],
            configuration["OTEL_EXPORTER_OTLP_ENDPOINT"],
            DefaultEndpoint);

        if (!Uri.TryCreate(endpointText, UriKind.Absolute, out var endpoint)
            || endpoint.Scheme is not ("http" or "https"))
        {
            throw new InvalidOperationException(
                $"OpenTelemetry endpoint inválido: '{endpointText}'. Use URL http(s) absoluta.");
        }

        return new OpenTelemetrySettings(enabled, serviceName, endpoint);
    }

    private static bool IsTrue(string? value) =>
        string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "1", StringComparison.Ordinal);

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
        ?? string.Empty;
}
