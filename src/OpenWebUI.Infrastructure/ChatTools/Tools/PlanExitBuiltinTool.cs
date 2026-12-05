using System.Text.Json;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// <c>builtin:plan_exit</c> — saída do modo plan do agente
/// (SPEC-20261009-agent-modes-plan-build RF-003, padrão do
/// <c>plan_exit</c> do opencode): só é anunciada em modo <c>plan</c>.
/// Grava o plano em <c>.openwebui/plans/{runId}.md</c> dentro do workdir
/// (jail por <see cref="WorkspaceFiles.ResolveInside"/>) e o gate do
/// executor encadeia o prompt "Executar este plano?" — aprovado, promove
/// o chat a <c>build</c> e devolve a instrução de execução; negado,
/// devolve o caminho gravado para o modelo ajustar o plano.
/// </summary>
public sealed class PlanExitBuiltinTool : IBuiltinChatTool
{
    /// <summary>Prefixo jailed onde os planos ficam sob o workdir.</summary>
    public const string PlansDir = ".openwebui/plans";

    /// <inheritdoc />
    public string Name => "plan_exit";

    /// <inheritdoc />
    public string Description =>
        "Plan-mode only: call when the SPEC SDD plan is ready — saves it to "
        + ".openwebui/plans/ and asks the user to approve execution. The plan "
        + "must follow the SPEC SDD structure (Metadata, User Story, Scope, "
        + "Requirements RF-###, Acceptance Criteria, Task Plan, DoD, Open "
        + "Questions) — a plain checklist is refused.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "plan": {
              "type": "string",
              "description": "The full plan, in markdown."
            },
            "title": {
              "type": "string",
              "description": "Short plan title (optional)."
            }
          },
          "required": ["plan"]
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Exec;

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var plan = args.TryGetProperty("plan", out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString() ?? string.Empty
            : string.Empty;
        if (string.IsNullOrWhiteSpace(plan))
        {
            return Task.FromResult(new BuiltinToolResult(
                "Erro: informe o plano completo em `plan`.", Refused: true));
        }

        // SPEC-20261015-plan-spec-sdd RF-002: o plano precisa ser uma SPEC
        // SDD — recusa com a lista do que falta para o modelo reenviar.
        var invalid = PlanSpecTemplate.Validate(plan);
        if (invalid is not null)
        {
            return Task.FromResult(new BuiltinToolResult(invalid, Refused: true));
        }

        var title = args.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String
            ? t.GetString() : null;
        var fileName = $"{SanitizeName(context.RunId ?? "plan")}.md";
        var relative = $"{PlansDir}/{fileName}";
        var full = WorkspaceFiles.ResolveInside(context.WorkspacePath, relative, out var error);
        if (full is null)
        {
            return Task.FromResult(new BuiltinToolResult(
                $"Erro: caminho do plano inválido — {error}", Refused: true));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        // A SPEC já começa com o heading `# SPEC-...` — o título wrapper só
        // entra quando o plano não abre com heading próprio.
        var doc = (plan.TrimStart().StartsWith("# ", StringComparison.Ordinal)
                ? plan
                : $"# {title ?? "Plano"}\n\n{plan}")
            + $"\n\n---\n_Run `{context.RunId}` — {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC_\n";
        File.WriteAllText(full, doc);
        // RF-004: quando a sessão já gravou um plano via write_plan, o
        // path segue na confirmação/contexto do build.
        var latest = PlanFileService.LatestOf(context.RunId);
        var suffix = latest is null
            ? string.Empty
            : $" Plano da sessão em `{latest}`.";
        return Task.FromResult(new BuiltinToolResult(
            $"Plano gravado em `{relative}`.{suffix}",
            Result: new { path = relative, planPath = latest }));
    }

    /// <summary>Nome de arquivo seguro a partir do id da run.</summary>
    private static string SanitizeName(string name)
    {
        var chars = name.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray();
        return chars.Length is 0 ? "plan" : new string(chars);
    }
}
