using NUnit.Framework;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Testes do classificador determinístico de sinais (SPEC-20261229 RF-002):
/// precedência das regras, confidence, struggle e a invariante
/// "unknown nunca vira low".
/// </summary>
[TestFixture]
public class FusionSignalsClassifierTests
{
    private static FusionToolJournalEntry Read(string tool = "builtin:file_read") =>
        new(tool, null, Success: true, Mutating: false, FilesTouched: 0);

    private static FusionToolJournalEntry Edit(int files = 1, bool success = true) =>
        new("builtin:file_write", null, success, Mutating: true, FilesTouched: files);

    private static FusionToolJournalEntry Shell(string command, bool success = true, bool mutating = false) =>
        new("builtin:shell_exec", command, success, mutating, FilesTouched: 0);

    [Test]
    public void EmptyTail_UnknownNeverLow()
    {
        var (task, risk, _, confidence) = FusionSignalsClassifier.ClassifyWork([]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(task, Is.EqualTo(FusionTaskClass.Unknown));
            Assert.That(risk, Is.Not.EqualTo(FusionRiskClass.Low));
            Assert.That(confidence, Is.EqualTo(FusionConfidence.Low));
        }
    }

    [Test]
    public void VerificationCommands_ClassifyAsVerification()
    {
        var tail = new[]
        {
            Shell("dotnet test tests/OpenWebUI.Api.Tests"),
            Shell("dotnet build OpenWebUI.slnx"),
        };
        var (task, _, complexity, confidence) = FusionSignalsClassifier.ClassifyWork(tail);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(task, Is.EqualTo(FusionTaskClass.Verification));
            Assert.That(complexity, Is.EqualTo(FusionComplexity.Low));
            Assert.That(confidence, Is.EqualTo(FusionConfidence.High));
        }
    }

    [Test]
    public void SubstringFalsePositives_DoNotClassifyAsVerification()
    {
        // "latest" contém "test" e "checkout" contém "check" — não são verificação.
        var tail = new[] { Shell("git checkout latest-release") };
        var (task, _, _, _) = FusionSignalsClassifier.ClassifyWork(tail);
        Assert.That(task, Is.Not.EqualTo(FusionTaskClass.Verification));
    }

    [Test]
    public void ReadOnlyTail_ClassifiesAsExploration()
    {
        var tail = new[] { Read(), Read(), Read() };
        var (task, risk, _, confidence) = FusionSignalsClassifier.ClassifyWork(tail);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(task, Is.EqualTo(FusionTaskClass.Exploration));
            Assert.That(risk, Is.EqualTo(FusionRiskClass.Low));
            Assert.That(confidence, Is.EqualTo(FusionConfidence.High));
        }
    }

    [Test]
    public void RepetitiveSmallEdits_ClassifyAsMechanical()
    {
        var tail = new[] { Edit(1), Edit(1), Edit(1) };
        var (task, risk, complexity, _) = FusionSignalsClassifier.ClassifyWork(tail);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(task, Is.EqualTo(FusionTaskClass.Mechanical));
            Assert.That(risk, Is.EqualTo(FusionRiskClass.Low));
            Assert.That(complexity, Is.EqualTo(FusionComplexity.Low));
        }
    }

    [Test]
    public void MultiFileMutation_ClassifiesAsFeatureImplementationMinMediumRisk()
    {
        var tail = new[] { Edit(2), Edit(3) };
        var (task, risk, _, _) = FusionSignalsClassifier.ClassifyWork(tail);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(task, Is.EqualTo(FusionTaskClass.FeatureImplementation));
            Assert.That(risk, Is.EqualTo(FusionRiskClass.Medium));
        }
    }

    [Test]
    public void DangerousCommand_ElevatesRiskToHigh_OverridesEconomySignals()
    {
        // Precedência: marcadores destrutivos vencem sinais de economia —
        // mesmo cercado de edições mecânicas, o risco não sai baixo.
        var tail = new[]
        {
            Edit(1), Edit(1),
            Shell("sudo rm -rf /var/data/production"),
        };
        var (_, risk, _, _) = FusionSignalsClassifier.ClassifyWork(tail);
        Assert.That(risk, Is.EqualTo(FusionRiskClass.High));
    }

    [Test]
    public void TwoConsecutiveVerificationFailures_MarkStruggle()
    {
        var tail = new[]
        {
            Shell("dotnet test", success: false),
            Shell("dotnet test", success: false),
        };
        Assert.That(FusionSignalsClassifier.DetectStruggle(tail), Is.True);
    }

    [Test]
    public void VerificationSuccessBetweenFailures_ResetsStreak()
    {
        var tail = new[]
        {
            Shell("dotnet test", success: false),
            Shell("dotnet test", success: true),
            Shell("dotnet test", success: false),
        };
        Assert.That(FusionSignalsClassifier.DetectStruggle(tail), Is.False);
    }

    [Test]
    public void ThreeFailureRounds_MarkStruggle()
    {
        var tail = new[]
        {
            Edit(1, success: false),
            Shell("curl example.com", success: false),
            Edit(1, success: false),
        };
        Assert.That(FusionSignalsClassifier.DetectStruggle(tail), Is.True);
    }

    [Test]
    public void StruggleWithVerification_TurnsIntoDebugging()
    {
        var tail = new[]
        {
            Shell("dotnet test", success: false),
            Shell("dotnet test", success: false),
        };
        var (task, _, _, _) = FusionSignalsClassifier.ClassifyWork(tail);
        Assert.That(task, Is.EqualTo(FusionTaskClass.Debugging));
    }

    [Test]
    public void MixedSignals_UnknownWithLowConfidence()
    {
        var tail = new[]
        {
            Read(),
            Shell("curl https://example.com/api"),
        };
        var (task, _, _, confidence) = FusionSignalsClassifier.ClassifyWork(tail);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(task, Is.EqualTo(FusionTaskClass.Unknown));
            Assert.That(confidence, Is.EqualTo(FusionConfidence.Low));
        }
    }

    [Test]
    public void FormatCommands_ClassifyAsMechanical()
    {
        var tail = new[] { Shell("dotnet format OpenWebUI.slnx"), Edit(1) };
        var (task, _, _, _) = FusionSignalsClassifier.ClassifyWork(tail);
        Assert.That(task, Is.EqualTo(FusionTaskClass.Mechanical));
    }

    [Test]
    public void FullClassify_ProducesStructuralSignalsWithoutContent()
    {
        var tail = new[] { Shell("dotnet test"), Read() };
        var signals = FusionSignalsClassifier.Classify(
            tail,
            compactionPressure: true,
            cacheOpportunity: false,
            cacheAffinity: false,
            delegationActive: true,
            reportIncomplete: false,
            mutatingWorkUnreviewed: false,
            budgetUsedPct: 0.42,
            currentLeaf: "leader-model",
            currentLeafRole: "leader",
            providerRound: 7,
            roundsSinceLastSwitch: 3,
            sideEffectFree: false,
            boundarySafe: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(signals.ContextPressure, Is.True);
            Assert.That(signals.DelegationActive, Is.True);
            Assert.That(signals.BudgetUsedPct, Is.EqualTo(0.42));
            Assert.That(signals.CurrentLeaf, Is.EqualTo("leader-model"));
            Assert.That(signals.ProviderRound, Is.EqualTo(7));
            Assert.That(signals.BoundarySafe, Is.True);
        }
    }

    [Test]
    public void SingleStrongSignal_MediumConfidence()
    {
        var tail = new[] { Shell("dotnet test") };
        var (_, _, _, confidence) = FusionSignalsClassifier.ClassifyWork(tail);
        Assert.That(confidence, Is.EqualTo(FusionConfidence.Medium));
    }

    // RF-004 — classificação de subtarefa no dispatch (prompt-driven)
    [Test]
    public void Prompt_DestructiveMarker_ElevaParaCorrectnessCritical()
    {
        var (taskClass, risk, confidence) = FusionSignalsClassifier
            .ClassifyDispatchPrompt("rode sudo rm -rf nos arquivos antigos");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(taskClass, Is.EqualTo(FusionTaskClass.CorrectnessCritical));
            Assert.That(risk, Is.EqualTo(FusionRiskClass.Critical));
            Assert.That(confidence, Is.EqualTo(FusionConfidence.High));
        }
    }

    [Test]
    public void Prompt_SecurityKeywords_SecuritySensitiveHigh()
    {
        var (taskClass, risk, _) = FusionSignalsClassifier
            .ClassifyDispatchPrompt("implemente login com password e token de sessão");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(taskClass, Is.EqualTo(FusionTaskClass.SecuritySensitive));
            Assert.That(risk, Is.EqualTo(FusionRiskClass.High));
        }
    }

    [Test]
    public void Prompt_MechanicalVerb_MechanicalLowRisk()
    {
        var (taskClass, risk, confidence) = FusionSignalsClassifier
            .ClassifyDispatchPrompt("renomeie as variáveis para snake_case");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(taskClass, Is.EqualTo(FusionTaskClass.Mechanical));
            Assert.That(risk, Is.EqualTo(FusionRiskClass.Low));
            Assert.That(confidence, Is.EqualTo(FusionConfidence.High));
        }
    }

    [Test]
    public void Prompt_VerificationVerb_VerificationLowRisk()
    {
        var (taskClass, risk, _) = FusionSignalsClassifier
            .ClassifyDispatchPrompt("test the input validation logic");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(taskClass, Is.EqualTo(FusionTaskClass.Verification));
            Assert.That(risk, Is.EqualTo(FusionRiskClass.Low));
        }
    }

    [Test]
    public void Prompt_Ambiguo_UnknownLowConfidence()
    {
        var (taskClass, risk, confidence) = FusionSignalsClassifier
            .ClassifyDispatchPrompt("cuide disso");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(taskClass, Is.EqualTo(FusionTaskClass.Unknown));
            Assert.That(risk, Is.EqualTo(FusionRiskClass.Medium));
            Assert.That(confidence, Is.EqualTo(FusionConfidence.Low));
        }
    }

    [Test]
    public void Prompt_VazioOuNulo_UnknownLowConfidence()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FusionSignalsClassifier.ClassifyDispatchPrompt(null).TaskClass,
                Is.EqualTo(FusionTaskClass.Unknown));
            Assert.That(FusionSignalsClassifier.ClassifyDispatchPrompt("").Confidence,
                Is.EqualTo(FusionConfidence.Low));
        }
    }

    [Test]
    public void Prompt_FeatureImplementation_RiscoMinimoMedium()
    {
        var (taskClass, risk, confidence) = FusionSignalsClassifier
            .ClassifyDispatchPrompt("implement a new settings page");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(taskClass, Is.EqualTo(FusionTaskClass.FeatureImplementation));
            Assert.That(risk, Is.EqualTo(FusionRiskClass.Medium));
            Assert.That(confidence, Is.Not.EqualTo(FusionConfidence.High));
        }
    }

    [Test]
    public void Prompt_Debugging_PriorizaSobreDemaisSinais()
    {
        var (taskClass, _, _) = FusionSignalsClassifier
            .ClassifyDispatchPrompt("fix the broken test that is failing");
        Assert.That(taskClass, Is.EqualTo(FusionTaskClass.Debugging));
    }
}
