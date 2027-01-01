using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Testes puros da máquina de estados canônica de sub-agentes
/// (SPEC-20261228-subagent-parallel-workspace RF-006, INV-002/003/004/007)
/// — sem banco nem provider.
/// </summary>
public class SubagentWorkspaceProjectionTests
{
    // ---------- mapeamento direto da tabela da SPEC ----------

    [Test]
    public void Project_SemRunProjetaLoading()
    {
        Assert.That(SubagentStateProjector.Project(
            null, null, false, false), Is.EqualTo(SubagentCanonicalStatus.Loading));
    }

    [Test]
    public void Project_QueuedProjetaWaiting()
    {
        Assert.That(SubagentStateProjector.Project(
            ChatRunStatus.Queued, null, false, false),
            Is.EqualTo(SubagentCanonicalStatus.Waiting));
    }

    [Test]
    public void Project_RunningFaseGeneratingProjetaDeciding()
    {
        Assert.That(SubagentStateProjector.Project(
            ChatRunStatus.Running, "generating", false, false),
            Is.EqualTo(SubagentCanonicalStatus.Deciding));
    }

    [Test]
    public void Project_RunningSemFaseProjetaDeciding()
    {
        // Fase ainda desconhecida antes do primeiro tool → deciding.
        Assert.That(SubagentStateProjector.Project(
            ChatRunStatus.Running, null, false, false),
            Is.EqualTo(SubagentCanonicalStatus.Deciding));
    }

    [Test]
    public void Project_RunningFaseRunningToolProjetaRunning()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SubagentStateProjector.Project(
                ChatRunStatus.Running, "running_tool", false, false),
                Is.EqualTo(SubagentCanonicalStatus.Running));
            Assert.That(SubagentStateProjector.Project(
                ChatRunStatus.Running, "retrying", false, false),
                Is.EqualTo(SubagentCanonicalStatus.Running));
        }
    }

    [Test]
    public void Project_CompletedProjetaFinished()
    {
        Assert.That(SubagentStateProjector.Project(
            ChatRunStatus.Completed, null, false, false),
            Is.EqualTo(SubagentCanonicalStatus.Finished));
    }

    [Test]
    public void Project_TerminaisMapeiamParaErrorCancelledInterrupted()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SubagentStateProjector.Project(
                ChatRunStatus.Failed, null, false, false),
                Is.EqualTo(SubagentCanonicalStatus.Error));
            Assert.That(SubagentStateProjector.Project(
                ChatRunStatus.Stopped, null, false, false),
                Is.EqualTo(SubagentCanonicalStatus.Cancelled));
            Assert.That(SubagentStateProjector.Project(
                ChatRunStatus.Interrupted, null, false, false),
                Is.EqualTo(SubagentCanonicalStatus.Interrupted));
        }
    }

    // ---------- precedência obrigatória ----------

    [Test]
    public void Project_PendenciaVencePausedWaitingRunning()
    {
        // awaiting_input > paused > waiting > running/deciding — approval
        // ou question pendente domina qualquer estado não terminal.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SubagentStateProjector.Project(
                ChatRunStatus.Paused, null, true, false),
                Is.EqualTo(SubagentCanonicalStatus.AwaitingInput));
            Assert.That(SubagentStateProjector.Project(
                ChatRunStatus.Queued, null, false, true),
                Is.EqualTo(SubagentCanonicalStatus.AwaitingInput));
            Assert.That(SubagentStateProjector.Project(
                ChatRunStatus.Running, "running_tool", true, false),
                Is.EqualTo(SubagentCanonicalStatus.AwaitingInput));
        }
    }

    [Test]
    public void Project_TerminalVencePendenciaOrfa()
    {
        // Terminal é a precedência máxima: uma pendência não reconciliada
        // não reabre uma run terminada.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SubagentStateProjector.Project(
                ChatRunStatus.Completed, null, true, false),
                Is.EqualTo(SubagentCanonicalStatus.Finished));
            Assert.That(SubagentStateProjector.Project(
                ChatRunStatus.Failed, null, false, true),
                Is.EqualTo(SubagentCanonicalStatus.Error));
        }
    }

    [Test]
    public void Project_PausedVenceWaitingERunning()
    {
        Assert.That(SubagentStateProjector.Project(
            ChatRunStatus.Paused, "running_tool", false, false),
            Is.EqualTo(SubagentCanonicalStatus.Paused));
    }

    // ---------- cronômetro (INV-004) ----------

    [Test]
    public void Timer_AtivoSoEmDecidingERunning()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SubagentStateProjector.IsTimerActive(
                SubagentCanonicalStatus.Deciding), Is.True);
            Assert.That(SubagentStateProjector.IsTimerActive(
                SubagentCanonicalStatus.Running), Is.True);
            Assert.That(SubagentStateProjector.IsTimerActive(
                SubagentCanonicalStatus.Waiting), Is.False);
            Assert.That(SubagentStateProjector.IsTimerActive(
                SubagentCanonicalStatus.AwaitingInput), Is.False);
            Assert.That(SubagentStateProjector.IsTimerActive(
                SubagentCanonicalStatus.Paused), Is.False);
            Assert.That(SubagentStateProjector.IsTimerActive(
                SubagentCanonicalStatus.Finished), Is.False);
        }
    }

    // ---------- agregado (INV-002/003) ----------

    [Test]
    public void Aggregate_VazioProjetaNone()
    {
        Assert.That(SubagentStateProjector.Aggregate([]),
            Is.EqualTo(SubagentAggregateStatus.None));
    }

    [Test]
    public void Aggregate_UmAwaitingInputViraNeedsAttention()
    {
        // INV-003: mesmo com outros ainda ativos.
        var states = new[]
        {
            SubagentCanonicalStatus.Running,
            SubagentCanonicalStatus.AwaitingInput,
            SubagentCanonicalStatus.Deciding,
        };
        Assert.That(SubagentStateProjector.Aggregate(states),
            Is.EqualTo(SubagentAggregateStatus.NeedsAttention));
    }

    [Test]
    public void Aggregate_UmErrorOuInterruptedViraNeedsAttention()
    {
        // INV-003: error/interrupted com trabalho ainda em curso → atenção.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SubagentStateProjector.Aggregate(
                [SubagentCanonicalStatus.Running, SubagentCanonicalStatus.Error]),
                Is.EqualTo(SubagentAggregateStatus.NeedsAttention));
            Assert.That(SubagentStateProjector.Aggregate(
                [SubagentCanonicalStatus.Running, SubagentCanonicalStatus.Interrupted]),
                Is.EqualTo(SubagentAggregateStatus.NeedsAttention));
        }
    }

    [Test]
    public void Aggregate_TodosTerminaisComErrorViraCompletedWithErrors()
    {
        // INV-002 precede INV-003 quando todos estão terminais — cenário de
        // aceite da SPEC: "#2 termina error e #1/#3 terminam finished →
        // completed_with_errors".
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SubagentStateProjector.Aggregate(
                [SubagentCanonicalStatus.Finished, SubagentCanonicalStatus.Error]),
                Is.EqualTo(SubagentAggregateStatus.CompletedWithErrors));
            Assert.That(SubagentStateProjector.Aggregate(
                [SubagentCanonicalStatus.Finished, SubagentCanonicalStatus.Interrupted]),
                Is.EqualTo(SubagentAggregateStatus.CompletedWithErrors));
        }
    }

    [Test]
    public void Aggregate_TodosFinishedViraCompleted()
    {
        Assert.That(SubagentStateProjector.Aggregate(
            [SubagentCanonicalStatus.Finished, SubagentCanonicalStatus.Finished]),
            Is.EqualTo(SubagentAggregateStatus.Completed));
    }

    [Test]
    public void Aggregate_TodosTerminaisComCancelledViraCompletedWithErrors()
    {
        // Cancelled não está na regra do needs_attention (INV-003 cobre só
        // awaiting_input/error/interrupted), mas todos terminais com ao
        // menos um não-finished → completed_with_errors (INV-002).
        Assert.That(SubagentStateProjector.Aggregate(
            [SubagentCanonicalStatus.Finished, SubagentCanonicalStatus.Cancelled]),
            Is.EqualTo(SubagentAggregateStatus.CompletedWithErrors));
    }

    [Test]
    public void Aggregate_AtivosSemAtencaoViraActive()
    {
        Assert.That(SubagentStateProjector.Aggregate(
            [SubagentCanonicalStatus.Running, SubagentCanonicalStatus.Waiting]),
            Is.EqualTo(SubagentAggregateStatus.Active));
    }

    // ---------- ordenação de eventos (INV-007) ----------

    [Test]
    public void Reducer_EventoForaDeOrdemEDescartado()
    {
        var reducer = new SubagentStatusReducer();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reducer.Apply("r1", 10, SubagentCanonicalStatus.Running), Is.True);
            // Seq mais antigo nunca sobrescreve estado mais novo.
            Assert.That(reducer.Apply("r1", 9, SubagentCanonicalStatus.Waiting), Is.False);
            Assert.That(reducer.StatusOf("r1"), Is.EqualTo(SubagentCanonicalStatus.Running));
            // Seq mais novo aplica normalmente.
            Assert.That(reducer.Apply("r1", 11, SubagentCanonicalStatus.Finished), Is.True);
            Assert.That(reducer.StatusOf("r1"), Is.EqualTo(SubagentCanonicalStatus.Finished));
        }
    }

    [Test]
    public void Reducer_SeqIgualAoUltimoAplica()
    {
        // Reentrega do mesmo seq (replay) é idempotente — não é "mais
        // antigo", então aplica sem divergir.
        var reducer = new SubagentStatusReducer();
        reducer.Apply("r1", 5, SubagentCanonicalStatus.Running);
        Assert.That(reducer.Apply("r1", 5, SubagentCanonicalStatus.Running), Is.True);
    }

    [Test]
    public void Reducer_RunsIndependentesNaoInterferem()
    {
        var reducer = new SubagentStatusReducer();
        reducer.Apply("r1", 10, SubagentCanonicalStatus.Running);
        using (Assert.EnterMultipleScope())
        {
            // Seq baixo em OUTRO run não é fora de ordem.
            Assert.That(reducer.Apply("r2", 1, SubagentCanonicalStatus.Waiting), Is.True);
            Assert.That(reducer.StatusOf("r2"), Is.EqualTo(SubagentCanonicalStatus.Waiting));
        }
    }

    [Test]
    public void Reducer_ResetPermiteRessincronizacaoPorSnapshot()
    {
        var reducer = new SubagentStatusReducer();
        reducer.Apply("r1", 10, SubagentCanonicalStatus.Running);
        reducer.Reset("r1");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reducer.StatusOf("r1"), Is.Null);
            // Após reset, seq baixo volta a ser aceito (snapshot autoritativo).
            Assert.That(reducer.Apply("r1", 1, SubagentCanonicalStatus.Paused), Is.True);
        }
    }
}
