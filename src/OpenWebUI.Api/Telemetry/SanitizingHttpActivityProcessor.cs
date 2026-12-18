using System.Diagnostics;
using OpenTelemetry;

namespace OpenWebUI.Api.Telemetry;

/// <summary>
/// Processor de exportação OTel (SPEC-20261218-otel-audit-minimal RF-002):
/// remove path concreto, query string, fragmento e credenciais de URLs HTTP antes
/// que spans saiam do processo. Webhooks e APIs externas podem carregar
/// tokens no path/query, então a v1 exporta só scheme/host/porta.
/// </summary>
internal sealed class SanitizingHttpActivityProcessor : BaseProcessor<Activity>
{
    /// <summary>Remove dados sensíveis de tags HTTP conhecidas.</summary>
    public override void OnEnd(Activity activity)
    {
        var concretePaths = ConcretePaths(activity);
        SanitizeAbsoluteUrl(activity, "url.full");
        SanitizeAbsoluteUrl(activity, "http.url");
        SanitizeTarget(activity, "http.target");
        activity.SetTag("url.path", "/");
        activity.SetTag("http.path", "/");
        activity.SetTag("url.query", null);
        activity.SetTag("http.query", null);
        foreach (var path in concretePaths)
        {
            if (activity.DisplayName.Contains(path, StringComparison.Ordinal))
            {
                activity.DisplayName = activity.DisplayName.Replace(
                    path, "/", StringComparison.Ordinal);
            }
        }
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
            Path = "/",
            Query = string.Empty,
            Fragment = string.Empty,
            UserName = string.Empty,
            Password = string.Empty,
        };
        activity.SetTag(key, sanitized.Uri.ToString());
    }

    private static void SanitizeTarget(Activity activity, string key) =>
        activity.SetTag(key, "/");

    private static List<string> ConcretePaths(Activity activity)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        AddTarget(paths, activity.GetTagItem("http.target") as string);
        AddTarget(paths, activity.GetTagItem("url.path") as string);
        AddTarget(paths, activity.GetTagItem("http.path") as string);
        AddAbsolute(paths, activity.GetTagItem("url.full") as string);
        AddAbsolute(paths, activity.GetTagItem("http.url") as string);
        return paths
            .Where(path => path.Length > 1)
            .OrderByDescending(path => path.Length)
            .ToList();
    }

    private static void AddTarget(HashSet<string> paths, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }
        var end = raw.IndexOfAny(['?', '#']);
        paths.Add(end < 0 ? raw : raw[..end]);
    }

    private static void AddAbsolute(HashSet<string> paths, string? raw)
    {
        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            paths.Add(uri.AbsolutePath);
        }
    }
}
