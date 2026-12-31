using System.Text.Json;
using System.Text.RegularExpressions;
using OpenWebUI.Infrastructure.ChatTools;

namespace OpenWebUI.Infrastructure.Runs;

/// <summary>Ação determinística de intervenção em uma tool call.</summary>
public enum StreamInterventionAction
{
    /// <summary>Nenhuma evidência — segue o fluxo.</summary>
    Pass,
    /// <summary>Reparo determinístico seguro aplicável aos arguments.</summary>
    Rewrite,
    /// <summary>Execução deve ser negada com correção curta ao modelo.</summary>
    Veto,
    /// <summary>Buffer parcial ainda não tem evidência suficiente.</summary>
    Wait,
}

/// <summary>Decisão estruturada de uma regra de intervenção.</summary>
public sealed record StreamInterventionDecision(
    StreamInterventionAction Action,
    string? Reason = null,
    string? Code = null,
    string Confidence = "high",
    string? RewriteArgsJson = null,
    string? Rule = null)
{
    public static readonly StreamInterventionDecision PassInstance =
        new(StreamInterventionAction.Pass, Confidence: "high");
}

/// <summary>
/// Regras determinísticas de intervenção em tool calls críticas
/// (SPEC-20261205-stream-correction RF-001/RF-003): detecta segredos literais,
/// secret paths, patches claramente malformados e comandos autodestrutivos.
/// Em buffers parciais, regras que dependem de JSON/terminador completo só
/// devolvem <see cref="StreamInterventionAction.Wait"/> — nunca falso veto por
/// fragmento natural de stream. Nenhuma regra executa código arbitrário.
/// </summary>
public static class StreamInterventionRuleService
{
    private const string JsonRepairRuleKey = "json_repair";
    private const string SecretPathRuleKey = "secret_path";
    private const string DestructiveCommandRuleKey = "destructive_command";
    private const string PatchShapeRuleKey = "patch_shape";

    private static readonly Regex RootDelete = new(
        @"\brm\s+(?:-[a-zA-Z]*[rf][a-zA-Z]*(?:\s+|$))+\s*(?:/|~)(?:\s|$|;|&|\*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, RegexDefaults.MatchTimeout);

    /// <summary>Avalia arguments completos ou parciais sem executar nada.</summary>
    public static StreamInterventionDecision Evaluate(
        string toolName, string? argumentsJson, bool partial = false)
    {
        var tool = NormalizeToolName(toolName);
        var args = argumentsJson ?? string.Empty;

        if (SecretScrubber.ContainsSecret(args))
        {
            return new(StreamInterventionAction.Veto,
                "arguments contêm um secret literal. Remova a credencial, use uma referência segura e tente novamente.",
                "secret_literal", Rule: "secret_literal");
        }
        if (partial && UnequivocalPartialEvidence(tool, args) is { } partialDecision)
        {
            return partialDecision;
        }

        JsonDocument? doc = null;
        try
        {
            doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(args) ? "{}" : args);
        }
        catch (JsonException)
        {
            return InvalidJsonDecision(args, partial);
        }

        using (doc)
        {
            if (EvaluateParsedDocument(doc, tool, partial) is { } decision)
            {
                return decision;
            }
        }

        return partial
            ? new StreamInterventionDecision(StreamInterventionAction.Wait,
                Code: "waiting_completion", Confidence: "low", Rule: "partial_probe")
            : StreamInterventionDecision.PassInstance;
    }


    /// <summary>Decisão para JSON que não parseou: stream parcial
    /// aguarda, malformado reparável vira rewrite determinístico e o
    /// restante é veto com orientação de reemissão.</summary>
    private static StreamInterventionDecision InvalidJsonDecision(
        string args, bool partial)
    {
        if (partial)
        {
            return new(StreamInterventionAction.Wait,
                "arguments JSON ainda incompletos no stream.",
                "partial_json", Confidence: "low", Rule: JsonRepairRuleKey);
        }
        if (ToolArgRepair.TryRepair(args, out var repaired))
        {
            return new(StreamInterventionAction.Rewrite,
                "arguments JSON malformados foram reparados deterministicamente.",
                "json_repaired", RewriteArgsJson: repaired, Rule: JsonRepairRuleKey);
        }
        return new(StreamInterventionAction.Veto,
            "arguments JSON inválidos. Reemita um objeto JSON completo e válido antes de executar a tool.",
            "invalid_arguments_json", Rule: JsonRepairRuleKey);
    }

    /// <summary>Avalia o documento parseado: shape de objeto, paths de
    /// credenciais, patch malformado e comando destrutivo. Null quando
    /// nenhuma regra dispara — o chamador aplica o veredito de pass.</summary>
    private static StreamInterventionDecision? EvaluateParsedDocument(
        JsonDocument doc, string tool, bool partial)
    {
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return partial
                ? new StreamInterventionDecision(StreamInterventionAction.Wait,
                    Code: "partial_json", Confidence: "low", Rule: JsonRepairRuleKey)
                : new StreamInterventionDecision(StreamInterventionAction.Veto,
                    "arguments devem ser um objeto JSON.", "invalid_arguments_json", Rule: JsonRepairRuleKey);
        }

        if (FindSecretPath(doc.RootElement) is { } secretPath)
        {
            return new(StreamInterventionAction.Veto,
                $"path proibido '{secretPath}' aponta para arquivo de credenciais. Escolha um arquivo não sensível no workspace.",
                SecretPathRuleKey, Rule: SecretPathRuleKey);
        }

        if (tool == "apply_patch" && IsCriticalTool(tool))
        {
            var patch = ReadString(doc.RootElement, "patch");
            var malformed = MalformedPatch(patch, partial);
            if (malformed is not null)
            {
                return malformed;
            }
        }

        if (tool == "shell_exec")
        {
            var command = ReadString(doc.RootElement, "command");
            if (ClearlyDestructive(command))
            {
                return new(StreamInterventionAction.Veto,
                    "comando claramente destrutivo fora do workspace/host autorizado. Não execute; proponha uma alternativa confinada e reversível.",
                    DestructiveCommandRuleKey, Rule: DestructiveCommandRuleKey);
            }
        }
        return null;
    }

    /// <summary>Probe explícito de buffer parcial — conveniência para o stream OpenAI.</summary>
    public static StreamInterventionDecision ObservePartial(
        string toolName, string? argumentsJson) =>
        Evaluate(toolName, argumentsJson, partial: true);


    /// <summary>
    /// Verifica evidência inequívoca de patch parcial.
    /// </summary>
    private static StreamInterventionDecision? UnequivocalPartialEvidence(string tool, string args)
    {
        if (tool == "shell_exec" && ClearlyDestructive(args))
        {
            return new(StreamInterventionAction.Veto,
                "comando claramente destrutivo identificado no buffer parcial. Não execute; proponha alternativa confinada.",
                DestructiveCommandRuleKey, Rule: DestructiveCommandRuleKey);
        }
        if (!IsCriticalTool(tool))
        {
            return null;
        }
        foreach (Match match in Regex.Matches(args,
            "\"(?:path|file|[^\"]+_path)\"\\s*:\\s*\"([^\"]+)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            RegexDefaults.MatchTimeout))
        {
            var path = match.Groups[1].Value;
            if (SecretPathGuard.IsSecretPath(path))
            {
                return new(StreamInterventionAction.Veto,
                    $"path proibido '{Path.GetFileName(path)}' identificado no buffer parcial aponta para credenciais.",
                    SecretPathRuleKey, Rule: SecretPathRuleKey);
            }
        }
        return null;
    }

    /// <summary>
    /// Verifica se critical ferramenta atende à condição esperada.
    /// </summary>
    private static bool IsCriticalTool(string tool) => tool is
        "apply_patch" or "file_edit" or "hashline_edit" or "file_write"
        or "notebook_edit" or "shell_exec" or "scm_loop";

    /// <summary>
    /// Normaliza ferramenta nome.
    /// </summary>
    private static string NormalizeToolName(string name)
    {
        var normalized = name;
        if (normalized.StartsWith("builtin_", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized["builtin_".Length..];
        }
        else if (normalized.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized["builtin:".Length..];
        }
        return normalized;
    }

    /// <summary>
    /// Localiza segredo caminho.
    /// </summary>
    private static string? FindSecretPath(JsonElement root)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String
                && IsPathProperty(property.Name)
                && SecretPathGuard.IsSecretPath(property.Value.GetString()))
            {
                return Path.GetFileName(property.Value.GetString()!);
            }
            if (property.NameEquals("patch") && property.Value.ValueKind == JsonValueKind.String
                && FindSecretInPatchLines(property.Value.GetString()!) is { } patchHit)
            {
                return patchHit;
            }
        }
        return null;
    }


    /// <summary>Varre as linhas <c>*** … File:</c> de um patch apply_patch
    /// procurando path de credenciais; devolve o nome do arquivo ou null.</summary>
    private static string? FindSecretInPatchLines(string patch)
    {
        foreach (var line in patch.Split('\n'))
        {
            if (!line.StartsWith("*** ", StringComparison.Ordinal)
                || line.IndexOf("File:", StringComparison.Ordinal) < 0)
            {
                continue;
            }
            var path = line[(line.IndexOf("File:", StringComparison.Ordinal) + 5)..].Trim();
            if (SecretPathGuard.IsSecretPath(path))
            {
                return Path.GetFileName(path);
            }
        }
        return null;
    }

    /// <summary>
    /// Verifica se caminho propriedade atende à condição esperada.
    /// </summary>
    private static bool IsPathProperty(string name) =>
        name.Equals("path", StringComparison.OrdinalIgnoreCase)
        || name.Equals("file", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("path", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("_path", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Verifica se o conteúdo representa um patch malformado.
    /// </summary>
    private static StreamInterventionDecision? MalformedPatch(string patch, bool partial)
    {
        var hasBegin = patch.Contains("*** Begin Patch", StringComparison.Ordinal);
        var hasEnd = patch.Contains("*** End Patch", StringComparison.Ordinal);
        if (partial && (!hasBegin || !hasEnd))
        {
            return new(StreamInterventionAction.Wait,
                "patch parcial ainda aguarda estrutura/terminador.",
                "partial_patch", Confidence: "low", Rule: PatchShapeRuleKey);
        }
        if (!hasBegin)
        {
            return new(StreamInterventionAction.Veto,
                "patch malformado: falta '*** Begin Patch'. Reemita no formato OpenAI apply_patch completo.",
                "patch_missing_begin", Rule: PatchShapeRuleKey);
        }
        if (!hasEnd)
        {
            return new(StreamInterventionAction.Veto,
                "patch malformado: falta '*** End Patch'. Reemita o patch completo antes de aplicar.",
                "patch_missing_end", Rule: PatchShapeRuleKey);
        }
        if (!patch.Contains("*** Add File:", StringComparison.Ordinal)
            && !patch.Contains("*** Update File:", StringComparison.Ordinal)
            && !patch.Contains("*** Delete File:", StringComparison.Ordinal))
        {
            return new(StreamInterventionAction.Veto,
                "patch malformado: não há operação Add/Update/Delete File. Reemita um patch com ao menos uma operação válida.",
                "patch_without_operation", Rule: PatchShapeRuleKey);
        }
        return null;
    }

    /// <summary>
    /// Verifica a condição associada a clearly destructive.
    /// </summary>
    private static bool ClearlyDestructive(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }
        if (RootDelete.IsMatch(command))
        {
            return true;
        }
        return CommandRiskClassifier.Classify(command, Path.GetTempPath()).Level
            == CommandRiskLevel.Forbidden;
    }

    /// <summary>
    /// Lê uma cadeia de caracteres da fonte atual.
    /// </summary>
    private static string ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty : string.Empty;
}
