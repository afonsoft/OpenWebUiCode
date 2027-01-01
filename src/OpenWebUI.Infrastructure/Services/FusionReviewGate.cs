namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// SPEC-20261229-fusion-dynamic-routing RF-007: turn-end guard de Fusion.
/// Avalia puramente evidência estrutural — eventos duráveis do journal,
/// nunca prosa: um relatório de filho com trabalho mutante exige engajamento
/// posterior do Leader/main agent (qualquer tool que não seja nova
/// delegação) antes da finalização. O cap de 1 nudge por relatório filho
/// e o papel do leaf ativo são avaliados pelo chamador.
/// </summary>
public static class FusionReviewGate
{
    /// <summary>Relatório filho mutante ainda sem evidência de revisão.</summary>
    public sealed record PendingReview(string ChildRunId, long WorkSeq);

    /// <summary>
    /// Computa os relatórios mutantes pendentes de revisão. Evidência de
    /// revisão = qualquer tool call do pai com seq posterior ao evento de
    /// consumo do relatório que não seja nova delegação — leitura, diff,
    /// teste/validação ou follow-up de correção todos contam como
    /// engajamento estrutural do Leader com o estado do mundo; delegar
    /// mais trabalho nunca conta como revisão.
    /// </summary>
    public static IReadOnlyList<PendingReview> ComputePending(
        IEnumerable<(long Seq, string ChildRunId, bool Mutating)> childWorkEvents,
        IEnumerable<(long Seq, string Name)> parentToolCalls)
    {
        var calls = parentToolCalls
            .Where(c => !string.Equals(c.Name, "delegate_task", StringComparison.Ordinal))
            .Select(c => c.Seq)
            .ToList();
        var pending = new List<PendingReview>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (seq, childRunId, mutating) in childWorkEvents.OrderBy(e => e.Seq))
        {
            if (!mutating || !seen.Add(childRunId + ":" + seq))
            {
                continue;
            }
            if (!calls.Any(c => c > seq))
            {
                pending.Add(new PendingReview(childRunId, seq));
            }
        }
        return pending;
    }

    /// <summary>Sequência corrente de ações mecânicas/mutantes diretas do
    /// pai — leituras/escritas de arquivo, shell, code interpreter — sem
    /// delegação pelo caminho (RF-007 delegation advice). Qualquer tool de
    /// trabalho conta como ação mecânica delegável; delegate_task ou tool
    /// fora do conjunto encerra a sequência.</summary>
    public static int ComputeDirectMechanicalStreak(
        IEnumerable<(long Seq, string Name)> parentToolCalls)
    {
        var streak = 0;
        foreach (var (_, name) in parentToolCalls.OrderByDescending(c => c.Seq))
        {
            if (string.Equals(name, "delegate_task", StringComparison.Ordinal))
            {
                break;
            }
            if (!IsMechanicalWorkTool(name))
            {
                break;
            }
            streak++;
        }
        return streak;
    }

    private static bool IsMechanicalWorkTool(string name) =>
        name is "file_write" or "file_edit" or "file_read"
            or "shell_exec" or "code_interpreter" or "generate_image";

    /// <summary>Trabalho mutante direto do pai ainda sem verificação
    /// posterior — usado no modo quality (alto risco) e no gate de leaf
    /// sidekick. Mesma regra de evidência: qualquer tool posterior não
    /// mutante conta como verificação; mutations subsequentes são
    /// continuação do trabalho, não revisão.</summary>
    public static bool HasUnverifiedDirectMutation(
        IEnumerable<(long Seq, string Name, bool Mutating)> parentToolCalls)
    {
        var calls = parentToolCalls.OrderBy(c => c.Seq).ToList();
        for (var i = 0; i < calls.Count; i++)
        {
            if (!calls[i].Mutating)
            {
                continue;
            }
            var verified = calls.Skip(i + 1).Any(c =>
                !c.Mutating
                && !string.Equals(c.Name, "delegate_task", StringComparison.Ordinal));
            if (!verified)
            {
                return true;
            }
        }
        return false;
    }
}
