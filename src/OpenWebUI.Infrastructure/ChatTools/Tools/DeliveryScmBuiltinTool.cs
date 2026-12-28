using System.Text.Json;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// Façade restrita do <see cref="ScmLoopBuiltinTool"/> para fluxos de entrega
/// assistidos (`/ship`/`/steward`): expõe as operações estruturadas de
/// status/branch/commit/push/PR/checks/sync, mas remove merge da superfície.
/// Assim um agente com essa allowlist não tem capacidade de merge mesmo se o
/// conteúdo não-confiável do PR tentar induzi-lo.
/// </summary>
public sealed class DeliveryScmBuiltinTool(ScmLoopBuiltinTool inner)
    : IBuiltinChatTool, IBuiltinExplicitApprovalTool
{
    private static readonly HashSet<string> SAllowed = new(StringComparer.Ordinal)
    {
        "status", "prepare_branch", "commit", "push", "open_pr", "checks",
        "sync_branch", "conflict_status", "finish_sync", "abort_sync", "split_plan",
    };

    /// <inheritdoc />
    public string Name => "delivery_scm";

    /// <inheritdoc />
    public string Description =>
        "Run structured source-control delivery operations without merge capability: status, branch, commit, push, PR creation, checks, and safe sync/conflict handling. Never force-pushes, bypasses hooks, or merges pull requests.";

    /// <inheritdoc />
    public string ParametersJson => """
        {"type":"object","properties":{
          "action":{"type":"string","enum":["status","prepare_branch","commit","push","open_pr","checks","sync_branch","conflict_status","finish_sync","abort_sync","split_plan"]},
          "slug":{"type":"string"},"message":{"type":"string"},
          "files":{"type":"array","items":{"type":"string"}},"all":{"type":"boolean"},
          "title":{"type":"string"},"body":{"type":"string"},"base":{"type":"string"},"draft":{"type":"boolean"},
          "number":{"type":"integer"},"waitSeconds":{"type":"integer"},
          "setUpstream":{"type":"boolean"},
          "mode":{"type":"string","enum":["ff-only","rebase"]},"onto":{"type":"string"},"groups":{"type":"array","items":{"type":"object"}}
        },"required":["action"]}
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Exec;


    /// <inheritdoc />
    public bool AllowsDurablePreauthorization => false;

    /// <inheritdoc />
    public bool RequiresExplicitApproval(JsonElement args) =>
        args.TryGetProperty("action", out var el)
        && el.ValueKind == JsonValueKind.String
        && el.GetString() is "push" or "open_pr";

    /// <inheritdoc />
    public Task<string?> DescribeExplicitApprovalAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        if (!RequiresExplicitApproval(args))
        {
            return Task.FromResult<string?>(null);
        }
        var action = args.GetProperty("action").GetString();
        var summary = action == "push"
            ? "delivery_scm push: publica commits locais no remote canônico do repositório vinculado."
            : "delivery_scm open_pr: cria ou reutiliza um pull request externo no repositório vinculado.";
        return Task.FromResult<string?>(summary);
    }

    /// <summary>Filtra a ação antes de delegar ao ciclo SCM completo.</summary>
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var action = args.TryGetProperty("action", out var el)
            && el.ValueKind == JsonValueKind.String
                ? el.GetString()
                : null;
        if (string.IsNullOrWhiteSpace(action) || !SAllowed.Contains(action))
        {
            var shown = string.IsNullOrWhiteSpace(action) ? "(vazia)" : action;
            return new BuiltinToolResult(
                $"Ação scm '{shown}' não está disponível em delivery_scm — merge e operações fora do ciclo de entrega ficam fora desta façade.",
                new { action, success = false },
                Refused: true,
                RefuseReason: "delivery_scm action unavailable",
                ErrorCode: "delivery_action_denied");
        }

        return await inner.ExecuteAsync(args, context, ct);
    }
}
