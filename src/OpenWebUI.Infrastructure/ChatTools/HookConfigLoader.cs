using System.Text.Json;
using Microsoft.Extensions.Logging;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools;

/// <summary>
/// Loader de hooks multi-fonte (SPEC-20261031-lifecycle-hooks RF-007):
/// repo vinculado — <c>.openwebui/hooks.json</c> (nativo),
/// <c>.devin/hooks.v1.json</c>, chave <c>hooks</c> de
/// <c>.devin/config.json</c> e <c>.claude/settings*.json</c> — e
/// <c>~/.config/openwebui/hooks.json</c> do usuário. Ordem repo &gt;
/// usuário (hooks do repo rodam primeiro). Chaves desconhecidas =
/// warning não fatal.
/// </summary>
public static class HookConfigLoader
{
    /// <summary>Eventos reconhecidos no MVP.</summary>
    public static readonly string[] KnownEvents =
    [
        "PreToolUse", "PostToolUse", "UserPromptSubmit",
        "Stop", "SessionStart", "SessionEnd", "SessionCompacting",
        // futuros — aceitos no parse, ignorados sem ponto de integração
        "PermissionRequest", "PostCompaction",
    ];

    /// <summary>
    /// Carrega todos os hooks aplicáveis ao workdir; <paramref name="home"/>
    /// injetável para testes (default = home do usuário).
    /// </summary>
    public static List<HookDefinition> Load(
        string? workdir, ILogger? log = null, string? home = null)
    {
        var hooks = new List<HookDefinition>();
        if (!string.IsNullOrWhiteSpace(workdir))
        {
            LoadWorkspaceFile(hooks,
                Path.Combine(workdir, ".openwebui", "hooks.json"), workdir, log);
            LoadWorkspaceFile(hooks,
                Path.Combine(workdir, ".devin", "hooks.v1.json"), workdir, log);
            LoadWorkspaceKey(hooks,
                Path.Combine(workdir, ".devin", "config.json"), "hooks", workdir, log);
            var claude = Path.Combine(workdir, ".claude");
            LoadWorkspaceKey(hooks,
                Path.Combine(claude, "settings.json"), "hooks", workdir, log);
            LoadWorkspaceKey(hooks,
                Path.Combine(claude, "settings.local.json"), "hooks", workdir, log);
        }
        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            LoadFile(hooks, Path.Combine(home, ".config", "openwebui", "hooks.json"), log);
        }
        return hooks;
    }

    /// <summary>
    /// Arquivo de workspace só é lido quando o caminho dentro do checkout não
    /// atravessa symlink/reparse point. Repositórios são conteúdo hostil: um
    /// link poderia transformar arquivos fora do workspace em hooks visíveis.
    /// </summary>
    private static void LoadWorkspaceFile(
        List<HookDefinition> hooks, string path, string workdir, ILogger? log)
    {
        if (RepoFileIndexService.HasReparsePointInPath(workdir, path))
        {
            log?.LogWarning(
                "Hooks: {Path} atravessa symlink/reparse point — ignorado.", path);
            return;
        }
        LoadFile(hooks, path, log);
    }

    /// <summary>Variante de settings JSON da guarda de symlink do workspace.</summary>
    private static void LoadWorkspaceKey(
        List<HookDefinition> hooks, string path, string key, string workdir, ILogger? log)
    {
        if (RepoFileIndexService.HasReparsePointInPath(workdir, path))
        {
            log?.LogWarning(
                "Hooks: {Path} atravessa symlink/reparse point — ignorado.", path);
            return;
        }
        LoadKey(hooks, path, key, log);
    }

    /// <summary>Arquivo inteiro = definição (nativo + hooks.v1).</summary>
    private static void LoadFile(
        List<HookDefinition> hooks, string path, ILogger? log)
    {
        if (!File.Exists(path))
        {
            return;
        }
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            ParseHooks(doc.RootElement, path, hooks, log);
        }
        catch (JsonException ex)
        {
            log?.LogWarning(ex, "Hooks: JSON inválido em {Path}", path);
        }
    }

    /// <summary>Chave aninhada de um settings JSON (compat claude/devin).</summary>
    private static void LoadKey(
        List<HookDefinition> hooks, string path, string key, ILogger? log)
    {
        if (!File.Exists(path))
        {
            return;
        }
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty(key, out var el))
            {
                ParseHooks(el, path, hooks, log);
            }
        }
        catch (JsonException ex)
        {
            log?.LogWarning(ex, "Hooks: JSON inválido em {Path}", path);
        }
    }

    /// <summary>
    /// Parse do schema <c>{"&lt;Event&gt;": [{matcher?, hooks:[]}]}</c>
    /// — aceita também hook direto na lista
    /// (<c>{type, command, matcher?}</c>).
    /// </summary>
    private static void ParseHooks(
        JsonElement root, string source,
        List<HookDefinition> hooks, ILogger? log)
    {
        // Compat: {"hooks": {...}} como objeto raiz.
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("hooks", out var nested)
            && nested.ValueKind == JsonValueKind.Object)
        {
            root = nested;
        }
        if (root.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        foreach (var ev in root.EnumerateObject())
        {
            if (!KnownEvents.Contains(ev.Name, StringComparer.OrdinalIgnoreCase))
            {
                log?.LogWarning(
                    "Hooks: evento desconhecido '{Event}' em {Path} — ignorado.",
                    ev.Name, source);
                continue;
            }
            if (ev.Value.ValueKind != JsonValueKind.Array)
            {
                continue;
            }
            foreach (var group in ev.Value.EnumerateArray())
            {
                AddGroupHooks(hooks, ev.Name, group, source, log);
            }
        }
    }

    /// <summary>Um grupo do array: objeto <c>{matcher?, hooks:[]}</c> ou
    /// hook direto — ambos viram AddHook com o matcher do grupo.</summary>
    private static void AddGroupHooks(
        List<HookDefinition> hooks, string evName, JsonElement group,
        string source, ILogger? log)
    {
        var matcher = Str(group, "matcher");
        if (group.TryGetProperty("hooks", out var inner)
            && inner.ValueKind == JsonValueKind.Array)
        {
            foreach (var h in inner.EnumerateArray())
            {
                AddHook(hooks, evName, matcher, h, source, log);
            }
        }
        else
        {
            AddHook(hooks, evName, matcher, group, source, log);
        }
    }

    /// <summary>
    /// Adiciona hook.
    /// </summary>
    private static void AddHook(
        List<HookDefinition> hooks, string evName, string? matcher,
        JsonElement h, string source, ILogger? log)
    {
        var type = Str(h, "type") ?? "command";
        var command = Str(h, "command") ?? Str(h, "prompt");
        if (string.IsNullOrWhiteSpace(command))
        {
            log?.LogWarning(
                "Hooks: hook sem command/prompt em {Path} — ignorado.", source);
            return;
        }
        if (matcher is not null && !IsValidRegex(matcher))
        {
            log?.LogWarning(
                "Hooks: matcher regex inválido '{Matcher}' em {Path} — hook desabilitado.",
                matcher, source);
            return;
        }
        var timeout = h.TryGetProperty("timeout", out var t)
            && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var n)
                ? Math.Clamp(n, 1, 300)
                : 60;
        hooks.Add(new HookDefinition(
            evName, matcher ?? Str(h, "matcher"), type, command,
            timeout, source));
    }

    /// <summary>
    /// Verifica se válido expressão regular atende à condição esperada.
    /// </summary>
    private static bool IsValidRegex(string pattern)
    {
        try
        {
            _ = new System.Text.RegularExpressions.Regex(pattern, System.Text.RegularExpressions.RegexOptions.None,
                TimeSpan.FromMilliseconds(500));
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Converte o valor para texto.
    /// </summary>
    private static string? Str(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object
        && el.TryGetProperty(name, out var v)
        && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}
