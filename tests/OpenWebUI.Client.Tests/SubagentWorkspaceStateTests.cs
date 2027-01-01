using System.Text.Json;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Client.Services;

namespace OpenWebUI.Client.Tests;

/// <summary>
/// Cobertura do reducer estrutural e do estado compartilhado do workspace
/// no cliente (SPEC-20261228-subagent-parallel-workspace RF-006/INV-007).
/// </summary>
[TestFixture]
public sealed class SubagentWorkspaceStateTests
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private static JsonElement Parse(string json) =>
        JsonDocument.Parse(json).RootElement.Clone();

    private static SubagentWorkspaceState.WorkspaceView ViewCom(
        params (string chatId, SubagentCanonicalStatus status, int order)[] items)
    {
        var view = new SubagentWorkspaceState.WorkspaceView();
        foreach (var (chatId, status, order) in items)
        {
            view.Items[chatId] = new SubagentWorkspaceItem(
                chatId, "run-" + chatId, null, order, "t-" + chatId, string.Empty,
                null, null, status, "running", null, 1, null, null, 0,
                null, null, null, null, false, false, [], 0);
        }
        return view;
    }

    [Test]
    public void Reducer_EventoForaDeOrdemEhDescartado_INV007()
    {
        var view = ViewCom(("c1", SubagentCanonicalStatus.Running, 0));
        view.LastSeq = 10;

        var aplicado = SubagentWorkspaceStreamReducer.Apply(view, 5,
            "subagent_status_changed",
            Parse("""{"chatId":"c1","status":"finished","coarseStatus":"completed"}"""));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(aplicado, Is.False);
            Assert.That(view.Items["c1"].Status, Is.EqualTo(SubagentCanonicalStatus.Running));
            Assert.That(view.LastSeq, Is.EqualTo(10));
        }
    }

    [Test]
    public void Reducer_StatusChangedAtualizaEstadoCanonicoESeq()
    {
        var view = ViewCom(("c1", SubagentCanonicalStatus.Running, 0));
        view.LastSeq = 3;

        var aplicado = SubagentWorkspaceStreamReducer.Apply(view, 4,
            "subagent_status_changed",
            Parse("""{"chatId":"c1","status":"finished","coarseStatus":"completed","activeElapsedSeconds":42}"""));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(aplicado, Is.True);
            Assert.That(view.Items["c1"].Status, Is.EqualTo(SubagentCanonicalStatus.Finished));
            Assert.That(view.Items["c1"].CoarseStatus, Is.EqualTo("completed"));
            Assert.That(view.Items["c1"].ActiveElapsedSeconds, Is.EqualTo(42));
            Assert.That(view.LastSeq, Is.EqualTo(4));
        }
    }

    [Test]
    public void Reducer_SeqIgualReaplicaIdempotente()
    {
        var view = ViewCom(("c1", SubagentCanonicalStatus.Running, 0));
        view.LastSeq = 4;

        // Replay do mesmo seq (reattach duplicado) — idempotente, não erro.
        var aplicado = SubagentWorkspaceStreamReducer.Apply(view, 4,
            "subagent_status_changed",
            Parse("""{"chatId":"c1","status":"finished","coarseStatus":"completed"}"""));
        Assert.That(aplicado, Is.True);
    }

    [Test]
    public void Reducer_ProgressNaoMudaStatus()
    {
        var view = ViewCom(("c1", SubagentCanonicalStatus.Running, 0));

        SubagentWorkspaceStreamReducer.Apply(view, 1, "subagent_progress",
            Parse("""{"chatId":"c1","phase":"running_tool","label":"shell_exec","step":3,"maxSteps":9}"""));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(view.Items["c1"].Status, Is.EqualTo(SubagentCanonicalStatus.Running));
            Assert.That(view.Items["c1"].Phase, Is.EqualTo("running_tool"));
            Assert.That(view.Items["c1"].Step, Is.EqualTo(3));
            Assert.That(view.Items["c1"].MaxSteps, Is.EqualTo(9));
        }
    }

    [Test]
    public void Reducer_InputPendingMarcaPendenciaPorTipo()
    {
        var view = ViewCom(("c1", SubagentCanonicalStatus.Running, 0));

        SubagentWorkspaceStreamReducer.Apply(view, 1, "subagent_input_pending",
            Parse("""{"chatId":"c1","kind":"approval","callId":"k1"}"""));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(view.Items["c1"].HasPendingApproval, Is.True);
            Assert.That(view.Items["c1"].HasPendingQuestion, Is.False);
            Assert.That(view.Items["c1"].Status, Is.EqualTo(SubagentCanonicalStatus.AwaitingInput));
        }

        SubagentWorkspaceStreamReducer.Apply(view, 2, "subagent_input_resolved",
            Parse("""{"chatId":"c1","kind":"approval","callId":"k1"}"""));
        Assert.That(view.Items["c1"].HasPendingApproval, Is.False);
    }

    [Test]
    public void Reducer_InputPendingQuestionNaoConfundeComApproval()
    {
        var view = ViewCom(("c1", SubagentCanonicalStatus.Running, 0));

        SubagentWorkspaceStreamReducer.Apply(view, 1, "subagent_input_pending",
            Parse("""{"chatId":"c1","kind":"question","callId":"q1"}"""));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(view.Items["c1"].HasPendingQuestion, Is.True);
            Assert.That(view.Items["c1"].HasPendingApproval, Is.False);
        }
    }

    [Test]
    public void Reducer_ConsolidationAtualizaAgregadoSemRecomputar()
    {
        var view = ViewCom(("c1", SubagentCanonicalStatus.Running, 0));

        SubagentWorkspaceStreamReducer.Apply(view, 1, "consolidation_updated",
            Parse("""{"aggregateStatus":"completed_with_errors","total":3,"needsAttention":1,"finished":2}"""));

        // O agregado vem projetado do servidor — o cliente nunca re-deriva.
        Assert.That(view.Aggregate, Is.EqualTo(SubagentAggregateStatus.CompletedWithErrors));
    }

    [Test]
    public void Reducer_SubagentCreatedEntraNosSlotsRecomputados()
    {
        var view = ViewCom(("c1", SubagentCanonicalStatus.Running, 0));
        SubagentWorkspaceState.RecomputeSlots(view);

        var aplicado = SubagentWorkspaceStreamReducer.Apply(view, 1, "subagent_created",
            Parse("""{"chatId":"c2","runId":"r2","order":1,"title":"novo","targetScope":"","status":"waiting"}"""));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(aplicado, Is.True);
            Assert.That(view.Items.ContainsKey("c2"), Is.True);
            Assert.That(view.Items["c2"].Status, Is.EqualTo(SubagentCanonicalStatus.Waiting));
            Assert.That(view.VisibleSlots, Does.Contain("c2"));
        }
    }

    [Test]
    public void Reducer_EventoDesconhecidoEhIgnorado()
    {
        var view = ViewCom(("c1", SubagentCanonicalStatus.Running, 0));
        var aplicado = SubagentWorkspaceStreamReducer.Apply(view, 1,
            "evento_inventado", Parse("""{"x":1}"""));
        Assert.That(aplicado, Is.False);
    }

    [Test]
    public void Reducer_SnapshotRebaselaProjecaoInteira()
    {
        var view = ViewCom(("c1", SubagentCanonicalStatus.Running, 0));
        var snapshot = new SubagentWorkspaceSnapshot(
            "pai", SubagentAggregateStatus.Completed,
            [new SubagentWorkspaceItem(
                "c1", "r1", null, 0, "t", string.Empty, null, null,
                SubagentCanonicalStatus.Finished, "completed", null, 1, 2, 3, 0,
                null, null, null, null, false, false, [], 0)],
            5);

        var aplicado = SubagentWorkspaceStreamReducer.Apply(view, 8, "workspace_snapshot",
            JsonSerializer.SerializeToElement(snapshot, JsonOptions));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(aplicado, Is.True);
            Assert.That(view.Items["c1"].Status, Is.EqualTo(SubagentCanonicalStatus.Finished));
            Assert.That(view.Aggregate, Is.EqualTo(SubagentAggregateStatus.Completed));
            Assert.That(view.Loaded, Is.True);
        }
    }

    [Test]
    public void Slots_PinadoTemPrioridadeSobreOrdem()
    {
        var view = ViewCom(
            ("c1", SubagentCanonicalStatus.Running, 0),
            ("c2", SubagentCanonicalStatus.Running, 1),
            ("c3", SubagentCanonicalStatus.Running, 2),
            ("c4", SubagentCanonicalStatus.Running, 3));

        view.Pinned.Add("c4");
        SubagentWorkspaceState.RecomputeSlots(view);

        using (Assert.EnterMultipleScope())
        {
            // Máximo 3 montados, pinado primeiro.
            Assert.That(view.VisibleSlots, Has.Count.EqualTo(3));
            Assert.That(view.VisibleSlots[0], Is.EqualTo("c4"));
            Assert.That(view.VisibleSlots, Does.Not.Contain("c3"));
        }
    }

    [Test]
    public void Slots_Layout1x1MostraApenasFocado()
    {
        var view = ViewCom(
            ("c1", SubagentCanonicalStatus.Running, 0),
            ("c2", SubagentCanonicalStatus.Running, 1));
        view.Layout = "1+1";
        view.FocusedChatId = "c2";

        SubagentWorkspaceState.RecomputeSlots(view);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(view.VisibleSlots, Has.Count.EqualTo(1));
            Assert.That(view.VisibleSlots[0], Is.EqualTo("c2"));
        }
    }
}
