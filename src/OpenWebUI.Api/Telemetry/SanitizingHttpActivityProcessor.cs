using System.Diagnostics;
using OpenTelemetry;

namespace OpenWebUI.Api.Telemetry;

/// <summary>
/// Processor de exportação OTel (SPEC-20261218-otel-audit-minimal RF-002):
/// remove query string/fragmento/credenciais de URLs HTTP antes que spans
/// saiam do processo. Query strings são um canal comum de tokens em APIs
/// externas e nunca devem ir para o backend de observabilidade.
/// </summary>
internal sealed class SanitizingHttpActivityProcessor : BaseProcessor<Activity>
{
    /// <summary>Remove dados sensíveis de tags HTTP conhecidas.</summary>
    public override void OnEnd(Activity activity)
    {
        SanitizeAbsoluteUrl(activity, "url.full");
        SanitizeAbsoluteUrl(activity, "http.url");
        SanitizeTarget(activity, "http.target");
        activity.SetTag("url.query", null);
        activity.SetTag("http.query", null);
    }

    private static void SanitizeAbsoluteUrl(Activity activity, string key)
    {
        if (activity.GetTagItem(key) is not string raw
            || !Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            return;
        }

        var sanitized = new UriBuilder(uri)
        {
            Query = string.Empty,
            Fragment = string.Empty,
            UserName = string.Empty,
            Password = string.Empty,
        };
        activity.SetTag(key, sanitized.Uri.ToString());
    }

    private static void SanitizeTarget(Activity activity, string key)
    {
        if (activity.GetTagItem(key) is not string raw)
        {
            return;
        }

        var end = raw.IndexOfAny(['?', '#']);
        activity.SetTag(key, end < 0 ? raw : raw[..end]);
    }
}
