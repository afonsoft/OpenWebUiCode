using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.ChatTools;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Entrada estrutural de um evento do tool journal para o classificador
/// (SPEC-20261229 RF-002). <see cref="Command"/> é inspecionado em memória
/// para classificar e nunca é persistido nem entra em telemetria.
/// </summary>
public sealed record FusionToolJournalEntry(
    string? Command,
    bool Success,
    bool Mutating,
    int FilesTouched);

/// <summary>
/// Classificador leve determinístico de sinais (SPEC-20261229 RF-002):
/// extrai <see cref="FusionRoutingSignals"/> da cauda estrutural do
/// journal sem nenhuma chamada de rede/provider — custo negligível por
/// round. Precedência obrigatória:
/// 1. marcadores de irreversibilidade/segurança/correção crítica elevam
///    risco para high/critical antes de qualquer sinal de economia;
/// 2. comandos de verificação indicam <c>verification</c>;
/// 3. edições repetitivas/mecânicas indicam <c>mechanical</c>;
/// 4. leitura/busca sem mutation indica <c>exploration</c>;
/// 5. falhas repetidas elevam <c>struggle</c> e podem virar <c>debugging</c>;
/// 6. implementação mutante multi-arquivo é <c>feature_implementation</c>
///    com risco mínimo medium;
/// 7. <c>unknown</c> nunca vira low por ausência de evidência.
/// </summary>
public static class FusionSignalsClassifier
{
    /// <summary>Janela de cauda estrutural inspecionada por classificação (RF-002).</summary>
    private const int TailWindow = 20;

    /// <summary>Falhas consecutivas da mesma verificação que marcam struggle (limiar de política).</summary>
    private const int ConsecutiveVerificationFailuresStruggle = 2;

    /// <summary>Rounds com tool failure/sem progresso que marcam struggle (limiar de política).</summary>
    private const int FailureRoundsStruggle = 3;

    private static readonly string[] VerificationVerbs =
    [
        "test", "build", "lint", "typecheck", "tsc", "verify",
    ];

    private static readonly string[] FormatVerbs =
    [
        "format", "fmt", "prettier", "black", "dotnet format", "resharper", "cleanup",
    ];

    /// <summary>
    /// Classifica a cauda do journal em sinais estruturais. A entrada já
    /// deve vir capada em <see cref="TailWindow"/> eventos mais recentes
    /// pelo chamador (o classificador nunca consulta nada além do que recebe).
    /// </summary>
    public static FusionRoutingSignals Classify(
        IReadOnlyList<FusionToolJournalEntry> tail,
        bool compactionPressure,
        bool cacheOpportunity,
        bool cacheAffinity,
        bool delegationActive,
        bool reportIncomplete,
        bool mutatingWorkUnreviewed,
        double? budgetUsedPct,
        string? currentLeaf,
        string? currentLeafRole,
        int providerRound,
        int roundsSinceLastSwitch,
        bool sideEffectFree,
        bool boundarySafe,
        IReadOnlySet<string>? requiredCapabilities = null)
    {
        var (taskClass, risk, complexity, confidence) = ClassifyWork(tail);

        return new FusionRoutingSignals(
            taskClass,
            risk,
            complexity,
            confidence,
            Struggle: DetectStruggle(tail),
            ContextPressure: compactionPressure,
            CacheOpportunity: cacheOpportunity,
            CacheAffinity: cacheAffinity,
            DelegationActive: delegationActive,
            ReportIncomplete: reportIncomplete,
            MutatingWorkUnreviewed: mutatingWorkUnreviewed,
            BudgetUsedPct: budgetUsedPct,
            RequiredCapabilities: requiredCapabilities ?? new HashSet<string>(),
            CurrentLeaf: currentLeaf,
            CurrentLeafRole: currentLeafRole,
            ProviderRound: providerRound,
            RoundsSinceLastSwitch: roundsSinceLastSwitch,
            SideEffectFree: sideEffectFree,
            BoundarySafe: boundarySafe);
    }

    /// <summary>Núcleo da precedência — exposto para testes diretos.</summary>
    public static (FusionTaskClass TaskClass, FusionRiskClass Risk, FusionComplexity Complexity, FusionConfidence Confidence)
        ClassifyWork(IReadOnlyList<FusionToolJournalEntry> tail)
    {
        // Cap estrutural da cauda — o classificador nunca consulta nada
        // além dos TailWindow eventos mais recentes.
        if (tail.Count > TailWindow)
        {
            tail = tail.TakeLast(TailWindow).ToList();
        }
        if (tail.Count == 0)
        {
            return (FusionTaskClass.Unknown, FusionRiskClass.Medium, FusionComplexity.Unknown, FusionConfidence.Low);
        }

        // 1. Marcadores de segurança/irreversibilidade — precedência máxima
        // sobre qualquer sinal de economia (RF-002 regra 2).
        var worstRisk = FusionRiskClass.Low;
        var securitySensitive = false;
        var correctnessCritical = false;
        foreach (var entry in tail)
        {
            if (entry.Command is null)
            {
                continue;
            }
            var assessment = CommandRiskClassifier.Classify(entry.Command, "/");
            if (assessment.Level == CommandRiskLevel.Forbidden)
            {
                // Binários de destruição de sistema (dd/mkfs/shutdown…) —
                // marcador de irreversibilidade máximo.
                correctnessCritical = true;
            }
            else if (HasDestructiveMarker(entry.Command))
            {
                // Marcadores da SPEC: destruição de dados, elevação,
                // auth/permissions, secrets — Dangerous do sandbox não
                // basta (curl/ssh são Dangerous lá mas não elevam o risco
                // da TAREFA aqui).
                securitySensitive = true;
            }
        }
        if (correctnessCritical)
        {
            return (FusionTaskClass.CorrectnessCritical, FusionRiskClass.Critical,
                FusionComplexity.Unknown, FusionConfidence.High);
        }
        if (securitySensitive)
        {
            worstRisk = FusionRiskClass.High;
        }

        var mutating = tail.Where(e => e.Mutating).ToList();
        var verification = tail.Where(e => IsVerificationCommand(e.Command)).ToList();
        var formatting = tail.Where(e => IsFormatCommand(e.Command)).ToList();
        var readOnly = tail.Where(e => e is { Mutating: false, Command: null }).ToList();
        var failures = tail.Where(e => !e.Success).ToList();
        var struggle = DetectStruggle(tail);

        // 6. Struggle transforma verification/mechanical em debugging.
        if (struggle && (verification.Count > 0 || mutating.Count > 0 || failures.Count > 0))
        {
            var complexity = mutating.Sum(e => e.FilesTouched) > 3
                ? FusionComplexity.High
                : FusionComplexity.Medium;
            return (FusionTaskClass.Debugging,
                worstRisk == FusionRiskClass.High ? worstRisk : FusionRiskClass.Medium,
                complexity,
                ConfidenceFor(independentSignals: 2));
        }

        // 2. Comandos de verificação dominantes → verification.
        if (verification.Count > 0 && mutating.Count == 0)
        {
            var independentSignals = verification.Count >= 2 ? 2 : 1;
            return (FusionTaskClass.Verification, worstRisk, FusionComplexity.Low,
                ConfidenceFor(independentSignals));
        }

        // 3. Edições/formato mecânico: mutations pequenas repetitivas ou
        // comandos de formatação — bem delimitadas por natureza.
        if (formatting.Count > 0 && mutating.Sum(e => e.FilesTouched) <= 3)
        {
            return (FusionTaskClass.Mechanical, worstRisk, FusionComplexity.Low,
                ConfidenceFor(formatting.Count >= 2 ? 2 : 1));
        }
        if (mutating.Count >= 2 && mutating.Sum(e => e.FilesTouched) <= mutating.Count)
        {
            // Muitas edições pequenas de 1 arquivo — padrão mecânico/repetitivo.
            return (FusionTaskClass.Mechanical, worstRisk, FusionComplexity.Low,
                ConfidenceFor(1));
        }

        // 7. Implementação mutante multi-arquivo sem evidência contrária.
        if (mutating.Count > 0)
        {
            var files = mutating.Sum(e => e.FilesTouched);
            var complexity = files > 3 || mutating.Count > 3
                ? FusionComplexity.High
                : FusionComplexity.Medium;
            var risk = worstRisk == FusionRiskClass.High ? worstRisk : FusionRiskClass.Medium;
            return (FusionTaskClass.FeatureImplementation, risk, complexity,
                ConfidenceFor(files > 1 && verification.Count > 0 ? 2 : 1));
        }

        // 5. Somente leitura/busca — exploração.
        if (readOnly.Count == tail.Count)
        {
            return (FusionTaskClass.Exploration, worstRisk, FusionComplexity.Low,
                ConfidenceFor(readOnly.Count >= 2 ? 2 : 1));
        }

        // 8. Sinais mistos — unknown nunca vira low por ausência de evidência.
        return (FusionTaskClass.Unknown, FusionRiskClass.Medium, FusionComplexity.Unknown,
            FusionConfidence.Low);
    }

    /// <summary>
    /// Struggle (RF-002): 2 falhas consecutivas da mesma verificação ou
    /// 3+ rounds com tool failure na janela de cauda.
    /// </summary>
    public static bool DetectStruggle(IReadOnlyList<FusionToolJournalEntry> tail)
    {
        var consecutiveVerificationFailures = 0;
        string? lastVerificationCommand = null;
        var failureRounds = 0;
        foreach (var entry in tail)
        {
            if (!entry.Success)
            {
                failureRounds++;
                if (IsVerificationCommand(entry.Command))
                {
                    if (entry.Command == lastVerificationCommand || lastVerificationCommand is null)
                    {
                        consecutiveVerificationFailures++;
                        lastVerificationCommand = entry.Command;
                    }
                }
                continue;
            }
            if (IsVerificationCommand(entry.Command))
            {
                consecutiveVerificationFailures = 0;
                lastVerificationCommand = null;
            }
        }
        return consecutiveVerificationFailures >= ConsecutiveVerificationFailuresStruggle
            || failureRounds >= FailureRoundsStruggle;
    }

    private static FusionConfidence ConfidenceFor(int independentSignals) =>
        independentSignals >= 2 ? FusionConfidence.High
            : independentSignals == 1 ? FusionConfidence.Medium
            : FusionConfidence.Low;

    private static readonly string[] DestructiveMarkers =
    [
        "rm -rf", "rm -fr", "sudo ", "chmod ", "chown ", "mkfs",
        "git push --force", "git push -f", "git reset --hard",
        "drop table", "drop database", "truncate table",
        ".env", "id_rsa", "credentials", "secret",
    ];

    /// <summary>Marcadores estruturais de irreversibilidade/segurança
    /// (RF-002 regra 2): destruição de dados, elevação, auth/permissions,
    /// migração destrutiva e acesso a secrets.</summary>
    private static bool HasDestructiveMarker(string command)
    {
        var lower = command.ToLowerInvariant();
        return DestructiveMarkers.Any(m => lower.Contains(m, StringComparison.Ordinal));
    }

    /// <summary>
    /// Matching por token — substring solta geraria falso positivo
    /// ("latest" contém "test", "checkout" contém "check"). Um token casa
    /// quando é exatamente o verbo ou começa com ele seguido de separador
    /// de subcomando/pontuação (ex.: <c>dotnet test</c>, <c>npm run lint</c>).
    /// </summary>
    private static bool IsVerificationCommand(string? command) =>
        MatchesAnyVerb(command, VerificationVerbs);

    private static bool IsFormatCommand(string? command) =>
        MatchesAnyVerb(command, FormatVerbs);

    private static bool MatchesAnyVerb(string? command, string[] verbs)
    {
        if (command is null)
        {
            return false;
        }
        var tokens = command.ToLowerInvariant()
            .Split([' ', ';', '|', '&', '\t'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in tokens)
        {
            foreach (var verb in verbs)
            {
                if (string.Equals(token, verb, StringComparison.Ordinal)
                    || (token.Length > verb.Length
                        && token.StartsWith(verb, StringComparison.Ordinal)
                        && token[verb.Length] is '.' or '-' or '_' or ':' or '/'))
                {
                    return true;
                }
            }
        }
        return false;
    }

    // ---------------------------------------------------------------
    // RF-004 — classificação de subtarefa no dispatch (prompt-driven)
    // ---------------------------------------------------------------

    /// <summary>Verbos de implementação de feature no prompt.</summary>
    private static readonly string[] FeatureVerbs =
        ["implement", "implemente", "implementar", "add", "adiciona", "adicionar", "create", "cria", "criar", "build", "construa", "desenvolva"];

    /// <summary>Verbos de verificação/teste no prompt.</summary>
    private static readonly string[] VerifyVerbs =
        ["test", "teste", "testar", "verify", "verifique", "verificar", "check", "valide", "validar", "lint"];

    /// <summary>Verbos de trabalho mecânico no prompt.</summary>
    private static readonly string[] MechanicalVerbs =
        ["format", "formate", "rename", "renomeie", "renomear", "move", "mova", "typo", "fix typo", "comentário", "comment"];

    /// <summary>Verbos de exploração/leitura no prompt.</summary>
    private static readonly string[] ExploreVerbs =
        ["read", "leia", "ler", "explain", "explique", "explicar", "understand", "entenda", "find", "encontre", "search", "busque", "list", "liste", "how does", "como funciona"];

    /// <summary>Verbos de debugging/correção no prompt.</summary>
    private static readonly string[] DebugVerbs =
        ["fix", "corrija", "corrigir", "bug", "erro", "error", "failing", "falhando", "broken", "quebrado", "debug"];

    /// <summary>Marcadores de sensibilidade de segurança no prompt.</summary>
    private static readonly string[] SecurityMarkers =
        ["auth", "login", "password", "senha", "token", "secret", "segredo", "crypto", "encrypt", "certificate", "certificado", "permission", "permissão", "injection", "xss", "csrf", "vulnerab"];

    /// <summary>Marcadores de correção crítica/irreversibilidade.</summary>
    private static readonly string[] CorrectnessMarkers =
        ["payment", "pagamento", "billing", "migration", "migração", "data loss", "perda de dados", "irreversible", "irreversível", "drop table", "delete all", "financial", "financeiro", "ledger", "transaction integrity"];

    /// <summary>
    /// Classificação conservadora da subtarefa no dispatch (RF-004):
    /// usa somente o prompt/objetivo estrutural — sem journal ainda. A
    /// postura é fail-safe: ausência de evidência positiva bem delimitada
    /// NUNCA vira low-risk; unknown/baixa confiança deixam a escolha
    /// conservadora (leader) para o controlador.
    /// </summary>
    public static (FusionTaskClass TaskClass, FusionRiskClass Risk, FusionConfidence Confidence)
        ClassifyDispatchPrompt(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            return (FusionTaskClass.Unknown, FusionRiskClass.Medium, FusionConfidence.Low);
        }
        var lower = prompt.ToLowerInvariant();

        // Precedência máxima: irreversibilidade/correção crítica e
        // segurança elevam risco antes de qualquer sinal de economia —
        // mesma regra 2 do RF-002 aplicada ao prompt.
        if (ContainsAny(lower, CorrectnessMarkers) || HasDestructiveMarker(lower))
        {
            return (FusionTaskClass.CorrectnessCritical, FusionRiskClass.Critical, FusionConfidence.High);
        }
        if (ContainsAny(lower, SecurityMarkers))
        {
            return (FusionTaskClass.SecuritySensitive, FusionRiskClass.High, FusionConfidence.High);
        }

        var feature = ContainsAny(lower, FeatureVerbs);
        var verify = ContainsAny(lower, VerifyVerbs);
        var mechanical = ContainsAny(lower, MechanicalVerbs);
        var explore = ContainsAny(lower, ExploreVerbs);
        var debug = ContainsAny(lower, DebugVerbs);
        var hits = new[] { feature, verify, mechanical, explore, debug }.Count(x => x);

        if (debug)
        {
            return (FusionTaskClass.Debugging, FusionRiskClass.Medium,
                hits > 1 ? FusionConfidence.Medium : FusionConfidence.Low);
        }
        if (verify && !feature)
        {
            return (FusionTaskClass.Verification, FusionRiskClass.Low,
                hits == 1 ? FusionConfidence.High : FusionConfidence.Medium);
        }
        if (mechanical && !feature)
        {
            return (FusionTaskClass.Mechanical, FusionRiskClass.Low,
                hits == 1 ? FusionConfidence.High : FusionConfidence.Medium);
        }
        if (explore && !feature)
        {
            return (FusionTaskClass.Exploration, FusionRiskClass.Low,
                hits == 1 ? FusionConfidence.Medium : FusionConfidence.Low);
        }
        if (feature)
        {
            // Feature implementation: risco mínimo medium pela natureza
            // mutante — bem delimitação (done criteria) não se prova por
            // keyword, então a confiança nunca passa de medium aqui.
            return (FusionTaskClass.FeatureImplementation, FusionRiskClass.Medium,
                FusionConfidence.Medium);
        }
        return (FusionTaskClass.Unknown, FusionRiskClass.Medium, FusionConfidence.Low);
    }

    private static bool ContainsAny(string haystack, IEnumerable<string> needles) =>
        needles.Any(n => haystack.Contains(n, StringComparison.Ordinal));
}
