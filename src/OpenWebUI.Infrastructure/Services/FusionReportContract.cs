namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Contrato estrutural de relatório de sidekick
/// (SPEC-20261229-fusion-dynamic-routing RF-007): seções mínimas
/// <c>## Done</c>, <c>## Evidence</c>, <c>## Deviations</c> e
/// <c>## Pending</c>. A validação é estrutural e conservadora — prosa
/// livre fora das seções não compensa seção ausente; relatório
/// incompleto não pode ser tratado como plenamente confiável.
/// </summary>
public static class FusionReportContract
{
    /// <summary>Seções exigidas do relatório estruturado.</summary>
    public static readonly string[] RequiredSections =
        ["## Done", "## Evidence", "## Deviations", "## Pending"];

    /// <summary>Avalia o conteúdo e devolve as seções ausentes — lista
    /// vazia significa relatório completo. Tolerante a variação de casing
    /// e a espaços extras após o marcador de seção.</summary>
    public static IReadOnlyList<string> MissingSections(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return RequiredSections;
        }
        var missing = new List<string>();
        foreach (var section in RequiredSections)
        {
            if (!ContainsSection(content, section))
            {
                missing.Add(section);
            }
        }
        return missing;
    }

    /// <summary>True quando todas as seções mínimas estão presentes.</summary>
    public static bool IsComplete(string? content) =>
        MissingSections(content).Count == 0;

    private static bool ContainsSection(string content, string section)
    {
        // Cabeçalho de seção no início de uma linha — evita falso positivo
        // de menção em prosa ("the ## Done criteria were…").
        using var reader = new StringReader(content);
        while (reader.ReadLine() is { } line)
        {
            var trimmed = line.TrimEnd();
            if (trimmed.Equals(section, StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith(section + " ", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
