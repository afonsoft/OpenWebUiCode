using System.Text.Json;
using System.Text.RegularExpressions;
using OpenWebUI.Infrastructure.ChatTools;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// SPEC-20261229-fusion-dynamic-routing RF-007: classificação estrutural
/// do trabalho de uma run filha pelo journal de tools — edições/escritas/
/// remoções de arquivo e comandos classificados como mutantes/destrutivos
/// pelo <see cref="CommandRiskClassifier"/>. Nunca usa a prosa do
/// relatório como evidência. Alimenta o turn-end guard: trabalho mutante
/// delegado exige revisão estrutural do Leader antes da finalização.
/// </summary>
public static class FusionChildWorkClassifier
{
    /// <summary>Resumo estrutural do trabalho observado no journal.</summary>
    public sealed record ChildWorkSummary(
        int ToolCalls, int MutatingCalls, bool HasMutatingWork);

    /// <summary>Classifica as tool calls duráveis da run filha. Comando de
    /// shell cujo args não se deixa extrair (truncado/corrompido) conta como
    /// mutante — fail-closed: o custo do falso positivo é um nudge de
    /// revisão, o do falso negativo é finalizar sem revisão.</summary>
    public static ChildWorkSummary Classify(
        IEnumerable<(string Name, string? ArgsJson)> toolCalls, string workspacePath)
    {
        var total = 0;
        var mutating = 0;
        foreach (var (name, argsJson) in toolCalls)
        {
            total++;
            if (IsMutatingCall(name, argsJson, workspacePath))
            {
                mutating++;
            }
        }
        return new ChildWorkSummary(total, mutating, mutating > 0);
    }

    /// <summary>Uma call é mutante quando escreve/remove no filesystem do
    /// workspace ou executa comando classificado como escrita/perigoso/
    /// proibido. delegate_task não conta — o trabalho do filho é avaliado
    /// no journal da própria run filha, nunca duplicado no pai.</summary>
    public static bool IsMutatingCall(string name, string? argsJson, string workspacePath)
    {
        switch (name)
        {
            case "file_write" or "file_edit" or "generate_image" or "code_interpreter":
                return true;
            case "shell_exec":
                var command = ExtractCommand(argsJson);
                if (command is null)
                {
                    return true; // fail-closed — ver summary
                }
                var level = CommandRiskClassifier.Classify(command, workspacePath).Level;
                return level is CommandRiskLevel.WorkspaceWrite
                    or CommandRiskLevel.Dangerous
                    or CommandRiskLevel.Forbidden;
            default:
                return false;
        }
    }

    /// <summary>Extrai o campo <c>command</c> do args JSON — o evento
    /// durável é truncado em PreviewChars e pode não fechar o JSON; cai
    /// para regex best-effort antes de desistir.</summary>
    internal static string? ExtractCommand(string? argsJson)
    {
        if (string.IsNullOrWhiteSpace(argsJson))
        {
            return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            if (doc.RootElement.TryGetProperty("command", out var cmd))
            {
                return cmd.GetString();
            }
        }
        catch (JsonException)
        {
            // Truncado — tenta regex abaixo.
        }
        var match = Regex.Match(argsJson,
            "\"command\"\\s*:\\s*\"(?<cmd>(?:[^\"\\\\]|\\\\.)*)",
            RegexOptions.None, TimeSpan.FromMilliseconds(100));
        if (!match.Success)
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<string>(
                "\"" + match.Groups["cmd"].Value + "\"");
        }
        catch (JsonException)
        {
            return match.Groups["cmd"].Value;
        }
    }
}
