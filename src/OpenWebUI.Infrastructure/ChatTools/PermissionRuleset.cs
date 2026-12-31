using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools;

/// <summary>Decisão do ruleset de permissão por modo do agente.</summary>
public enum PermissionDecision
{
    /// <summary>O modo permite — executa sem passar pelo fluxo de aprovação.</summary>
    Allow = 0,

    /// <summary>O modo não decide — segue o gate normal (preset de aprovação).</summary>
    Ask = 1,

    /// <summary>O modo bloqueia — nem anunciada ao provider; call devolve erro.</summary>
    Deny = 2,
}

/// <summary>
/// Ruleset de permissão por modo do agente
/// (SPEC-20261009-agent-modes-plan-build RF-002, padrão do
/// <c>permission/evaluate.ts</c> do opencode): no modo <c>plan</c> o
/// conjunto de leitura + <c>plan_exit</c> roda livre, a escrita fica
/// restrita a artefatos de planejamento (planos/SPECs em markdown) e a
/// execução (shell/intérprete — builds, testes, git) é anunciada mas
/// cai no gate do preset como mutação — aprovada, roda para a análise
/// detalhada (SPEC-20261030-plan-exec-analysis). O restante é negado
/// (não anunciado ao provider; call que escape devolve erro estruturado).
/// Em <c>build</c> (default) o ruleset não decide — vale o gate do
/// preset como antes.
/// </summary>
public static class PermissionRuleset
{
    /// <summary>Modo completo do agente (default) — tools completas.</summary>
    public const string BuildMode = "build";

    /// <summary>Modo somente-leitura — produz plano e pede aprovação.</summary>
    public const string PlanMode = "plan";

    /// <summary>
    /// Conversa comum sem workspace (SPEC-15): tools de arquivo/shell/jobs/
    /// worktree não são anunciadas e uma call que escape devolve erro —
    /// é o modo disponível em chats sem repositório vinculado.
    /// </summary>
    public const string ChatMode = "chat";

    /// <summary>Normaliza o modo persistido; desconhecido → <see cref="BuildMode"/>.</summary>
    public static string Normalize(string? mode) =>
        mode switch
        {
            { } m when string.Equals(m, PlanMode, StringComparison.OrdinalIgnoreCase) => PlanMode,
            { } m when string.Equals(m, ChatMode, StringComparison.OrdinalIgnoreCase) => ChatMode,
            _ => BuildMode,
        };

    /// <summary>
    /// Built-ins permitidas no modo plan: read/list/grep/glob, web/fetch,
    /// ask, task-tracker, plan_exit, readers de jobs/screenshot/workflows e a
    /// leitura estrutural do projeto — <c>worktree_diff</c>, <c>specs</c>
    /// (o ciclo SDD é jailed em <c>.specs/</c> — a tool mutável segue o
    /// preset na op transition) e as tools LSP (diagnóstico/símbolos são
    /// read-only por natureza).
    /// </summary>
    private static readonly HashSet<string> PlanAllowed = new(StringComparer.OrdinalIgnoreCase)
    {
        "file_list", "file_read", "file_grep", "file_glob",
        "web_search", "fetch_url", "ask_user", "todo_write",
        "think", "goal",
        "read_archive", "read_sqlite", "read_pdf", "memory_reflect", "wait",
        "loop_pace",
        "gh_pulls", "gh_view", "gh_diff",
        "plan_exit", "write_plan", "browser_screenshot",
        "browser_navigate", "browser_observe", "browser_close",
        "job_list", "job_output", "n8n_list_workflows",
        "worktree_diff", "specs",
        "lsp_diagnostics", "lsp_symbols", "lsp_workspace_symbols",
        "lsp_definition", "lsp_references", "lsp_hover",
        "lsp_implementation", "lsp_type_definition",
        "notebook_read", "code_search", "repo_map", "review_context",
    };

    /// <summary>
    /// Built-ins de escrita que o modo plan só aceita em artefatos de
    /// planejamento (SPEC-20261030-plan-exec-analysis): o alvo precisa ser
    /// um arquivo <c>*.md</c> ou viver sob <c>.openwebui/</c>,
    /// <c>.specs/</c>, <c>docs/specs/</c> ou <c>plans/</c> — decidido por
    /// <see cref="PlanWriteDecision"/> a partir dos args da call.
    /// </summary>
    private static readonly HashSet<string> PlanSpecWriters = new(StringComparer.OrdinalIgnoreCase)
    {
        "file_write", "file_edit", "apply_patch",
    };

    /// <summary>
    /// Built-ins de execução que o modo plan anuncia sem liberar de graça
    /// (SPEC-20261030-plan-exec-analysis): <see cref="Ask"/> devolve o
    /// controle ao gate do preset — builds, testes e comandos git
    /// (clone/status/diff/log/commit para gravar SPECs) rodam mediante
    /// aprovação do dono, exatamente como em build/chat.
    /// </summary>
    private static readonly HashSet<string> PlanExecGated = new(StringComparer.OrdinalIgnoreCase)
    {
        "shell_exec", "code_interpreter", "agent_validate",
    };

    /// <summary>
    /// Diretórios do workdir onde a escrita em modo plan é livre de
    /// restrição adicional (além do <c>*.md</c> aceito em qualquer lugar).
    /// </summary>
    private static readonly string[] PlanWritableDirs =
        [".openwebui/", ".specs/", "docs/specs/", "plans/"];

    /// <summary>
    /// Decide uma call pelo modo do chat. <paramref name="toolName"/> é o
    /// nome da função chamada (aceita <c>builtin_*</c>/<c>builtin:*</c> ou
    /// o nome puro); <paramref name="isBuiltin"/> indica se a tool é
    /// built-in — tools externas (HTTP/MCP/python) são negadas no plan por
    /// abrirem rede/código arbitrário. <paramref name="argsSummary"/>
    /// reserva-se para regras por padrão de argumento (ex.: whitelist de
    /// comandos read-only no futuro).
    /// </summary>
    /// <summary>
    /// Built-ins que tocam o workspace (SPEC-15): sistema de arquivos,
    /// shell/exec, jobs, worktrees e delegação de subtarefas (que herdam
    /// o binding do chat). No modo <c>plan</c> fora da allowlist são
    /// negadas; em <c>chat</c> seguem o preset — a pasta scratch da
    /// conversa garante onde escrever (SPEC-20261027).
    /// </summary>
    private static readonly HashSet<string> WorkspaceTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "file_list", "file_read", "file_grep", "file_glob",
        "file_write", "file_edit", "apply_patch", "shell_exec",
        "code_interpreter", "job_list", "job_output", "job_kill",
        "worktree_diff", "worktree_merge", "plan_exit", "delegate_task",
        "specs",
        "lsp_diagnostics", "lsp_symbols", "lsp_workspace_symbols",
        "lsp_definition", "lsp_references", "lsp_hover",
        "lsp_implementation", "lsp_type_definition",
        "lsp_rename", "lsp_rename_file", "lsp_code_actions",
        "notebook_read", "notebook_edit", "tool_install",
        "code_search", "agent_validate", "dev_pipeline", "run_workflow",
        "batch", "pipeline_board",
    };

    /// <summary>
    /// Subconjunto de <see cref="WorkspaceTools"/> que só faz sentido com
    /// repo/worktree real — não é anunciado no modo chat mesmo com scratch
    /// (evita ruído: worktree/lsp/specs exigem projeto, não pasta vazia).
    /// </summary>
    private static readonly HashSet<string> BuildOnlyTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "worktree_diff", "worktree_merge", "specs", "review_context",
        "lsp_diagnostics", "lsp_symbols", "lsp_workspace_symbols",
        "lsp_definition", "lsp_references", "lsp_hover",
        "lsp_implementation", "lsp_type_definition",
        "lsp_rename", "lsp_rename_file", "lsp_code_actions",
        "agent_validate", "dev_pipeline", "run_workflow",
        "batch",
    };

    /// <summary>
    /// Avalia a operação.
    /// </summary>
    public static PermissionDecision Evaluate(
        string? mode, string toolName, bool isBuiltin = true, string? argsSummary = null)
    {
        var normalized = Normalize(mode);
        if (normalized == ChatMode)
        {
            // SPEC-20261027-scratch-workspace: toda conversa tem pasta
            // scratch — workspace tools não são mais negadas por falta de
            // repo; seguem o preset (Ask) como qualquer outra tool.
            return PermissionDecision.Ask;
        }
        if (normalized != PlanMode)
        {
            // build: o ruleset não restringe — o preset decide por call.
            return PermissionDecision.Ask;
        }

        var name = BuiltinName(toolName);
        if (!isBuiltin)
        {
            // Tools externas (HTTP/MCP/python) abrem rede/código arbitrário
            // — seguem negadas no plan.
            return PermissionDecision.Deny;
        }
        if (PlanAllowed.Contains(name))
        {
            return PermissionDecision.Allow;
        }
        if (PlanExecGated.Contains(name))
        {
            // Execução para análise (build/testes/git) — o preset decide.
            return PermissionDecision.Ask;
        }
        return PlanSpecWriters.Contains(name)
            ? PlanWriteDecision(name, argsSummary)
            : PermissionDecision.Deny;
    }

    /// <summary>Sobrecarga com o <see cref="Tool"/> carregado (builtin-ness pela URL).</summary>
    public static PermissionDecision Evaluate(string? mode, Tool tool, string? argsSummary = null)
    {
        var isBuiltin = tool.Url?.StartsWith(
            BuiltinToolRegistry.UrlPrefix, StringComparison.OrdinalIgnoreCase) == true;
        var name = isBuiltin
            ? tool.Url![BuiltinToolRegistry.UrlPrefix.Length..]
            : ToolExecutor.FunctionName(tool) ?? tool.Name;
        return Evaluate(mode, name, isBuiltin, argsSummary);
    }

    /// <summary>
    /// Decisão da escrita em modo plan (SPEC-20261030): todos os paths
    /// tocados precisam ser artefatos de planejamento — <c>*.md</c> ou sob
    /// <see cref="PlanWritableDirs"/>. Path fora do escopo → Deny; args
    /// sem path legível → Ask (a prévia da aprovação decide).
    /// </summary>
    private static PermissionDecision PlanWriteDecision(string name, string? argumentsJson)
    {
        var paths = PlanWritePaths(name, argumentsJson);
        if (paths.Count == 0)
        {
            return PermissionDecision.Ask;
        }
        return paths.All(IsPlanWritablePath)
            ? PermissionDecision.Allow
            : PermissionDecision.Deny;
    }

    /// <summary>Paths-alvo da call: <c>path</c> direto ou os cabeçalhos
    /// <c>*** … File:</c>/<c>*** Move to:</c> do patch OpenAI.</summary>
    private static List<string> PlanWritePaths(string name, string? argumentsJson)
    {
        if (string.Equals(name, "apply_patch", StringComparison.OrdinalIgnoreCase))
        {
            var patch = TryGetString(argumentsJson, "patch");
            if (string.IsNullOrWhiteSpace(patch))
            {
                return [];
            }
            var ops = ApplyPatch.Parse(patch, out _);
            return ops is null
                ? []
                : ops.SelectMany(op => op.MoveTo is null
                        ? new[] { op.Path }
                        : new[] { op.Path, op.MoveTo })
                    .ToList();
        }
        var path = TryGetString(argumentsJson, "path");
        return string.IsNullOrWhiteSpace(path) ? [] : [path];
    }

    /// <summary>Path dentro do escopo de planejamento (normalizado: só
    /// caminho relativo ao workdir, sem <c>..</c>, sem absoluto/drive).</summary>
    internal static bool IsPlanWritablePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }
        var normalized = path.Replace('\\', '/');
        // Absoluto posix ou drive windows — fora do workdir relativo.
        if (normalized.StartsWith('/') || normalized.Contains(':'))
        {
            return false;
        }
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }
        if (normalized.Split('/').Contains(".."))
        {
            return false;
        }
        return PlanWritableDirs.Any(d =>
                normalized.StartsWith(d, StringComparison.OrdinalIgnoreCase))
            || normalized.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Se a tool entra no spec anunciado ao provider neste modo.</summary>
    public static bool ShouldAnnounce(string? mode, Tool tool)
    {
        var isBuiltin = tool.Url?.StartsWith(
            BuiltinToolRegistry.UrlPrefix, StringComparison.OrdinalIgnoreCase) == true;
        var name = isBuiltin ? tool.Url![BuiltinToolRegistry.UrlPrefix.Length..] : null;
        if (string.Equals(name, "plan_exit", StringComparison.OrdinalIgnoreCase))
        {
            // plan_exit só é anunciado no modo plan — fora dele nem existe.
            return Normalize(mode) == PlanMode;
        }
        if (Normalize(mode) == ChatMode)
        {
            // SPEC-20261027: com scratch garantido, file/shell/delegate
            // entram no spec anunciado em modo chat — exceto as que só
            // servem com repo real (worktree, lsp, specs).
            return !(isBuiltin && BuildOnlyTools.Contains(name!));
        }
        return Normalize(mode) != PlanMode
            || Evaluate(mode, tool) != PermissionDecision.Deny;
    }

    /// <summary>Extrai o nome puro de uma call (<c>builtin:x</c>/<c>builtin_x</c>/x).</summary>
    public static string BuiltinName(string toolName)
    {
        if (toolName.StartsWith(BuiltinToolRegistry.IdPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return toolName[BuiltinToolRegistry.IdPrefix.Length..];
        }
        if (toolName.StartsWith(BuiltinToolRegistry.SpecPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return toolName[BuiltinToolRegistry.SpecPrefix.Length..];
        }
        return toolName;
    }

    /// <summary>
    /// Assinatura de argumentos da call para a allowlist "sempre nesta
    /// sessão" (RF-005): reduz os args a um padrão estável que reaprova a
    /// mesma classe de ação — <c>exec:{comando}</c> pelo primeiro token,
    /// <c>write:{dir}/**</c> pelo diretório, <c>fetch:{scheme}://{host}/**</c>
    /// pelo host (com porta não-default quando presente) e <c>*</c> (tool
    /// inteira) no resto. Matching é glob
    /// (<see cref="WorkspaceFiles.GlobToRegex"/>).
    /// </summary>
    private static string EvalHarnessArgPattern(string? argumentsJson)
    {
        // create_run gasta modelo e pode executar o toolset alvo —
        // remember/regras derivadas ficam escopados ao payload exato
        // (hash fail-closed), nunca à tool inteira.
        var normalized = NormalizeJsonArgs(argumentsJson);
        var op = TryGetString(normalized, "op")?.ToLowerInvariant();
        if (!string.Equals(op, "create_run", StringComparison.Ordinal))
        {
            return string.IsNullOrWhiteSpace(op) ? "eval:unknown" : $"eval:{op}";
        }
        var hash = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(normalized ?? "{}")))[..16];
        return $"eval:create_run:{hash}";
    }

    public static string ArgPattern(string toolName, string? argumentsJson)
    {
        var name = BuiltinName(toolName);
        switch (name)
        {
            case "shell_exec":
            {
                var command = TryGetString(argumentsJson, "command") ?? string.Empty;
                var first = command.TrimStart().Split(' ', 2,
                    StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "*";
                return $"exec:{first}";
            }
            case "file_write":
            case "file_edit":
            {
                var path = NormalizePatternPath(
                    TryGetString(argumentsJson, "path") ?? string.Empty);
                var dir = path.Contains('/') ? path[..path.LastIndexOf('/')] : ".";
                return $"write:{dir}/**";
            }
            case "fetch_url":
            {
                var url = TryGetString(argumentsJson, "url") ?? string.Empty;
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                {
                    return "fetch:*";
                }
                // Inclui porta não-default: sem isso aprovar localhost:3000
                // cobriria qualquer porta do mesmo host — amplo demais para
                // remember/regras derivadas (SPEC-20261218-fewer-permission-prompts).
                var host = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
                return $"fetch:{uri.Scheme}://{host}/**";
            }
            case "eval_harness":
                return EvalHarnessArgPattern(argumentsJson);
            case "delivery_scm":
            {
                // Push/open_pr são side effects externos enquanto commit/status
                // são locais — grants lembrados nunca podem cobrir a tool
                // inteira (`*`), senão aprovar commit autorizaria push depois.
                var action = TryGetString(argumentsJson, "action")?.ToLowerInvariant();
                return string.IsNullOrWhiteSpace(action)
                    ? "scm:unknown"
                    : $"scm:{action}";
            }
            case "delegate_task":
            {
                // SPEC-20261124-denied-agents-hidden (opencode dev):
                // assinatura por alvo da delegação — agent, ou persona
                // quando agent ausente. Regra "deny subagent" com
                // resource delegate_task:agent:danger-* passa a casar
                // esta call; o catálogo omite os agentes negados.
                var agent = TryGetString(argumentsJson, "agent")
                    ?? TryGetString(argumentsJson, "persona");
                return string.IsNullOrWhiteSpace(agent)
                    ? "*"
                    : $"agent:{agent.Trim()}";
            }
            default:
                return "*";
        }
    }


    /// <summary>
    /// Assinatura primária mais aliases de compatibilidade segura. Em fetch
    /// com porta não-default, inclui a forma legada somente-host para que
    /// policies/regras/admin denials existentes por host continuem cobrindo
    /// todas as portas; a forma primária exata permanece primeiro.
    /// </summary>
    public static IReadOnlyList<string> ArgPatternCandidates(
        string toolName, string? argumentsJson) =>
        ArgPatternAliases(ArgPattern(toolName, argumentsJson));

    /// <summary>
    /// Candidatos de recurso usados pelos gates de policy/regras: nome da
    /// tool seguido de cada forma <c>tool:arg-pattern</c>, exata e aliases.
    /// </summary>
    public static IReadOnlyList<string> ResourceCandidates(
        string toolName, string? argumentsJson)
    {
        return
        [
            toolName,
            .. ArgPatternCandidates(toolName, argumentsJson)
                .Select(pattern => $"{toolName}:{pattern}"),
        ];
    }

    /// <summary>Devolve a assinatura e aliases estruturalmente equivalentes.</summary>
    public static IReadOnlyList<string> ArgPatternAliases(string argPattern)
    {
        const string prefix = "fetch:";
        const string suffix = "/**";
        if (!argPattern.StartsWith(prefix, StringComparison.Ordinal)
            || !argPattern.EndsWith(suffix, StringComparison.Ordinal))
        {
            return [argPattern];
        }
        var origin = argPattern[prefix.Length..^suffix.Length];
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            || uri.IsDefaultPort)
        {
            return [argPattern];
        }
        var hostOnly = $"fetch:{uri.Scheme}://{uri.Host}/**";
        return string.Equals(hostOnly, argPattern, StringComparison.Ordinal)
            ? [argPattern]
            : [argPattern, hostOnly];
    }

    /// <summary>Resolve os segmentos lexicalmente: <c>.</c> some, nome
    /// comum empilha e <c>..</c> desempilha — em path relativo o
    /// <c>..</c> excedente é preservado para não colapsar traversal.</summary>
    private static List<string> ResolveSegments(string rest, bool rooted)
    {
        var segments = new List<string>();
        foreach (var segment in rest.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }
            if (segment != "..")
            {
                segments.Add(segment);
                continue;
            }
            if (segments.Count > 0 && segments[^1] != "..")
            {
                segments.RemoveAt(segments.Count - 1);
            }
            else if (!rooted)
            {
                segments.Add("..");
            }
        }
        return segments;
    }

    /// <summary>
    /// Normaliza separadores e resolve <c>.</c>/<c>..</c> lexicalmente antes
    /// de derivar o diretório. Sem isso <c>src/../other/x</c> ainda começa
    /// textualmente por <c>src/</c> e uma regra estreita de <c>src</c>
    /// cobriria escrita em <c>other</c>.
    /// </summary>
    private static string NormalizePatternPath(string path)
    {
        var windowsPaths = OperatingSystem.IsWindows();
        var value = path.Replace('\\', '/');
        var prefix = string.Empty;
        var rest = value;
        if (rest.StartsWith('/'))
        {
            prefix = "/";
            rest = rest[1..];
        }
        else if (windowsPaths && rest.Length > 1 && char.IsAsciiLetter(rest[0]) && rest[1] == ':')
        {
            prefix = rest[..2];
            rest = rest[2..];
            if (rest.StartsWith('/'))
            {
                prefix += "/";
                rest = rest[1..];
            }
        }

        var rooted = prefix.EndsWith('/');
        var segments = ResolveSegments(rest, rooted);

        var joined = string.Join('/', segments);
        if (prefix.Length == 0 || prefix.EndsWith('/'))
        {
            return prefix + joined;
        }
        return joined.Length == 0 ? prefix : prefix + "/" + joined;
    }

    /// <summary>
    /// Canonica a forma <c>write:{dir}/**</c> para comparar regras antigas
    /// com assinaturas novas sem depender de <c>.</c>, barras duplicadas ou
    /// sequências de traversal lexicalmente equivalentes.
    /// </summary>
    public static string NormalizeWriteArgPattern(string pattern)
    {
        const string prefix = "write:";
        const string suffix = "/**";
        if (!pattern.StartsWith(prefix, StringComparison.Ordinal)
            || !pattern.EndsWith(suffix, StringComparison.Ordinal))
        {
            return pattern;
        }
        var directory = pattern[prefix.Length..^suffix.Length];
        if (directory.Length == 0)
        {
            return pattern;
        }
        if (directory.Any(c => c is '*' or '?' or '[' or ']' or '{' or '}'))
        {
            return pattern;
        }
        var normalized = NormalizePatternPath(directory);
        var canonicalDirectory = normalized switch
        {
            "" => ".",
            "/" => "",
            _ when normalized.Length > 1 && normalized.EndsWith('/') => normalized.TrimEnd('/'),
            _ => normalized,
        };
        return $"write:{canonicalDirectory}/**";
    }

    /// <summary>Canonica apenas recursos <c>tool:write:...</c>.</summary>
    public static string NormalizeWriteResourcePattern(string resource)
    {
        var marker = resource.IndexOf(":write:", StringComparison.Ordinal);
        return marker < 0
            ? resource
            : resource[..(marker + 1)] + NormalizeWriteArgPattern(resource[(marker + 1)..]);
    }

    /// <summary>Normaliza args possivelmente double-encoded para hashing/assinatura.</summary>
    private static string? NormalizeJsonArgs(string? json)
    {
        var current = json;
        for (var i = 0; i < 3 && !string.IsNullOrWhiteSpace(current); i++)
        {
            try
            {
                using var doc = JsonDocument.Parse(current);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    return doc.RootElement.GetRawText();
                }
                if (doc.RootElement.ValueKind != JsonValueKind.String
                    || doc.RootElement.GetString() is not { Length: > 0 } inner)
                {
                    return current;
                }
                current = inner;
            }
            catch (JsonException)
            {
                return current;
            }
        }
        return current;
    }

    /// <summary>Lê um campo string do JSON de argumentos (defensivo).</summary>
    private static string? TryGetString(string? json, string field)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(field, out var el))
            {
                return el.ValueKind == JsonValueKind.String
                    ? el.GetString()
                    : el.GetRawText();
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
