using System.Text.Json;
using OpenWebUI.Api.Runs;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261226-approval-gate-recovery: fatos duráveis de gate aberto,
/// projeção conservadora de pendências e reanexação do worker recuperado.
/// </summary>
[TestFixture]
public class ApprovalGateRecoveryTests
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private static ChatRunEvent Event(long seq, string type, object payload) =>
        new()
        {
            RunId = "run-1",
            Seq = seq,
            Type = type,
            PayloadJson = JsonSerializer.Serialize(payload, JsonOptions),
            CreatedAt = 1,
        };

    private static RunApprovalAskedEvent ApprovalAsked(string callId) =>
        new(callId, "shell", "exec", "{}");

    private static object OpenPayload(
        string callId, string gate = "tool", string tool = "shell",
        string pattern = "*", bool canRemember = true,
        object? asked = null, string? planPath = null,
        string? sessionPlanPath = null) => new
    {
        callId,
        gate,
        toolName = tool,
        argPattern = pattern,
        canRemember,
        asked = asked ?? ApprovalAsked(callId),
        planPath,
        sessionPlanPath,
    };

    /// <summary>Covers RF-001/RF-002: fato íntegro vira pendência reidratável com payload asked tipado.</summary>
    [Test]
    public void PendingGate_FatoIntegro_ReconstroiPayloadTipado()
    {
        var asked = ApprovalAsked("c1");
        var events = new[]
        {
            Event(10, RunEventWriter.Types.ApprovalGateOpened,
                OpenPayload("c1", asked: asked)),
        };

        var gate = ApprovalGateRecovery.PendingGate(events, "c1");

        Assert.That(gate, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(gate!.Gate, Is.EqualTo("tool"));
            Assert.That(gate.ToolName, Is.EqualTo("shell"));
            Assert.That(gate.ArgPattern, Is.EqualTo("*"));
            Assert.That(gate.CanRemember, Is.True);
        }
        var payload = ApprovalGateRecovery.AskedPayload(gate);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payload, Is.TypeOf<RunApprovalAskedEvent>());
            Assert.That(((RunApprovalAskedEvent)payload!).ToolName, Is.EqualTo("shell"));
        }
    }

    /// <summary>Covers RF-002/AC-11: decisão, execução iniciada ou tool_result posterior fecha a pendência.</summary>
    [Test]
    public void PendingGate_ComFechamentoPosterior_NaoReidrata()
    {
        foreach (var (type, payload) in new (string Type, object Payload)[]
        {
            ("approval_decision", new { callId = "c1", approved = true }),
            (RunEventWriter.Types.ToolExecutionStarted, new { callId = "c1", tool = "shell" }),
            (RunEventWriter.Types.ToolResult, new { callId = "c1", output = "ok" }),
        })
        {
            var events = new[]
            {
                Event(10, RunEventWriter.Types.ApprovalGateOpened, OpenPayload("c1")),
                Event(11, type, payload),
            };

            Assert.That(ApprovalGateRecovery.PendingGate(events, "c1"), Is.Null,
                $"{type} posterior não pode manter pendência");
        }
    }

    /// <summary>Covers edge corrupt boundary: tool_execution_started ou
    /// tool_result sem callId legível pode esconder a fronteira da call;
    /// a reidratação falha fechado em vez de projetar uma pendência ambígua.</summary>
    [Test]
    public void PendingGate_FechamentoCorrompidoInatribuivel_NaoReidrata()
    {
        foreach (var type in new[]
        {
            RunEventWriter.Types.ToolExecutionStarted,
            RunEventWriter.Types.ToolResult,
        })
        {
            var events = new[]
            {
                Event(1, RunEventWriter.Types.ApprovalGateOpened,
                    OpenPayload("c1")),
                new ChatRunEvent
                {
                    RunId = "run-1", Seq = 2, Type = type,
                    PayloadJson = "{ inválido",
                },
            };

            Assert.That(ApprovalGateRecovery.PendingGate(events, "c1"), Is.Null,
                $"{type} corrompido não pode ser ignorado");
        }
    }

    /// <summary>Covers RF-004/AC-10: artifact inválido de plan_exit não é recuperável.</summary>
    [Test]
    public void PendingGate_PlanExitSemArtifactValido_NaoReidrata()
    {
        foreach (var path in new[] { null, "../plano.md", "plans/x.md", "/tmp/x.md" })
        {
            var events = new[]
            {
                Event(10, RunEventWriter.Types.ApprovalGateOpened,
                    OpenPayload("c1", gate: "plan_exit", tool: "builtin:plan_exit",
                        asked: new RunQuestionAskedEvent("c1", "Executar?", ["sim"], false),
                        planPath: path)),
            };

            Assert.That(ApprovalGateRecovery.PendingGate(events, "c1"), Is.Null,
                $"path inválido reidratou: {path ?? "<null>"}");
        }
    }

    /// <summary>Covers edge corrupt opened payload: fato mais novo ambíguo
    /// na mesma call invalida a pendência em vez de cair num fato antigo.</summary>
    [Test]
    public void PendingGate_FatoMaisNovoCorrompido_NaoReidrata()
    {
        foreach (var corrupt in new[]
        {
            "{ json quebrado",
            "{\"callId\":\"c1\",\"gate\":\"tool\"}",
        })
        {
            var events = new[]
            {
                Event(10, RunEventWriter.Types.ApprovalGateOpened, OpenPayload("c1")),
                new ChatRunEvent
                {
                    RunId = "run-1", Seq = 11,
                    Type = RunEventWriter.Types.ApprovalGateOpened,
                    PayloadJson = corrupt, CreatedAt = 1,
                },
            };

            Assert.That(ApprovalGateRecovery.PendingGate(events, "c1"), Is.Null,
                $"fato corrompido reidratou: {corrupt}");
        }
    }

    /// <summary>Covers complete gate fact: asked sem identidade/pergunta
    /// mínima é payload incompleto e não vira pendência recuperável.</summary>
    [Test]
    public void PendingGate_AskedIncompleto_NaoReidrata()
    {
        foreach (var (gate, asked) in new (string Gate, object Asked)[]
        {
            ("tool", new { }),
            ("tool", new { callId = "outra", toolName = "eco", kind = "http" }),
            ("ask_user", new { callId = "c1", question = "", options = Array.Empty<string>() }),
            ("ask_user", new { callId = "c1", options = Array.Empty<string>() }),
        })
        {
            var events = new[]
            {
                Event(10, RunEventWriter.Types.ApprovalGateOpened,
                    OpenPayload("c1", gate: gate, asked: asked)),
            };

            Assert.That(ApprovalGateRecovery.PendingGate(events, "c1"), Is.Null,
                $"asked incompleto reidratou: {JsonSerializer.Serialize(asked, JsonOptions)}");
        }
    }

    /// <summary>Covers exact-once: decisão anterior à abertura do gate é
    /// stale e não pode autorizar uma invocação reaberta/reutilizada.</summary>
    [Test]
    public void DurableDecision_AnteriorAoGate_NaoAutoriza()
    {
        var events = new[]
        {
            Event(3, PermissionPromptSuggestionService.ApprovalDecisionType,
                new { callId = "c1", approved = true, message = "velha" }),
            Event(5, PermissionPromptSuggestionService.ApprovalDecisionType,
                new { callId = "c1", approved = false, message = "nova" }),
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ChatRunExecutor.DurableApprovalDecisionDetails(
                events, "c1", afterSeq: 4)?.Approved, Is.False);
            Assert.That(ChatRunExecutor.DurableApprovalDecisionDetails(
                events.Take(1), "c1", afterSeq: 4), Is.Null,
                "decisão anterior ao gate não pode ser consumida");

            // Branch do TryParseDecisionEvent extraído: message com
            // forma inválida (número) invalida só aquele evento — a
            // decisão anterior íntegra continua consumível.
            var comInvalido = new[]
            {
                Event(3, PermissionPromptSuggestionService.ApprovalDecisionType,
                    new { callId = "c1", approved = true, message = "velha" }),
                Event(5, PermissionPromptSuggestionService.ApprovalDecisionType,
                    new { callId = "c1", approved = false, message = 42 }),
            };
            Assert.That(ChatRunExecutor.DurableApprovalDecisionDetails(
                comInvalido, "c1")?.Approved, Is.True);
        }
    }

    /// <summary>Covers cleanup de projeção: pendência detached reidratada
    /// não fica eterna quando irmã é negada ou a run é cancelada.</summary>
    [Test]
    public async Task PendenciaDetached_NegadaEmGrupoOuCancelada_ELimpa()
    {
        foreach (var cancel in new[] { false, true })
        {
            var approvals = new ChatRunApprovals(TimeSpan.FromMilliseconds(80));
            Assert.That(approvals.TryRehydrate(
                "r1", "chat1", "c-detached", "shell",
                "*", ApprovalAsked("c-detached"), canRemember: true), Is.True);
            if (!cancel)
            {
                var live = approvals.WaitAsync("r1", "chat1", "c-live", "shell",
                    CancellationToken.None, "*", ApprovalAsked("c-live"));
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(approvals.Resolve(
                                    "r1", "chat1", "c-live", approved: false, remember: false), Is.True);
                    Assert.That((await live).Approved, Is.False);
                }
            }
            else
            {
                approvals.Cancel("r1");
            }

            Assert.That(approvals.IsPending("r1", "c-detached"), Is.True,
                $"decisão detached precisa ficar anexável para o worker (cancel={cancel})");
            var limite = DateTime.UtcNow.AddSeconds(1);
            while (approvals.IsPending("r1", "c-detached")
                && DateTime.UtcNow < limite)
            {
                await Task.Delay(20);
            }
            Assert.That(approvals.IsPending("r1", "c-detached"), Is.False,
                $"detached não foi limpa após o timeout (cancel={cancel})");
        }
    }

    /// <summary>Covers edge inconsistent metadata: o payload renderizável
    /// não pode anunciar uma tool diferente do fato estrutural que governa
    /// decisão/attach; divergência falha fechado para não enganar o dono.</summary>
    [Test]
    public void PendingGate_AskedComToolDivergente_NaoReidrata()
    {
        var events = new[]
        {
            Event(1, RunEventWriter.Types.ApprovalGateOpened,
                OpenPayload("c1", tool: "shell",
                    asked: new RunApprovalAskedEvent(
                        "c1", "eco", "exec", null))),
        };

        Assert.That(ApprovalGateRecovery.PendingGate(events, "c1"), Is.Null);
    }

    /// <summary>Covers edge corrupt payload na varredura ampla: um fato
    /// mais novo corrompido suprime a call legível; JSON sem callId
    /// comprovável falha fechado para toda a run, sem reidratar fato antigo.</summary>
    [Test]
    public void PendingGates_ComPayloadNovoCorrompido_FalhaFechado()
    {
        var valido = Event(1, RunEventWriter.Types.ApprovalGateOpened,
            OpenPayload("c1"));
        var corrompidoMesmaCall = new ChatRunEvent
        {
            RunId = "run-1", Seq = 2,
            Type = RunEventWriter.Types.ApprovalGateOpened,
            PayloadJson = "{\"callId\":\"c1\",",
        };
        var corrompidoInatribuivel = new ChatRunEvent
        {
            RunId = "run-1", Seq = 3,
            Type = RunEventWriter.Types.ApprovalGateOpened,
            PayloadJson = "{ inválido",
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ApprovalGateRecovery.PendingGates(
                [valido, corrompidoMesmaCall]), Is.Empty,
                "payload corrompido da mesma call não pode ser ignorado");
            Assert.That(ApprovalGateRecovery.PendingGates(
                [valido, corrompidoInatribuivel]), Is.Empty,
                "payload inatribuível torna a varredura ambígua");
        }
    }

    /// <summary>Covers RF-003: na presença de um gate durável íntegro,
    /// decisões anteriores à abertura são stale e não autorizam a invocação;
    /// runs legadas sem gate mantêm o comportamento histórico de consumo.</summary>
    [Test]
    public void DecisaoAprovacaoRecuperada_GateIntegro_FiltraDecisoesAnteriores()
    {
        static ChatRunEvent Ev(long seq, string type, object payload) => new()
        {
            RunId = "r", Seq = seq, Type = type,
            PayloadJson = JsonSerializer.Serialize(payload, JsonOptions),
        };
        static object Gate(string callId) => new
        {
            callId,
            gate = "tool",
            toolName = "eco",
            argPattern = "*",
            canRemember = true,
            asked = new RunApprovalAskedEvent(callId, "eco", "exec", null),
        };
        static object Decision(string callId, bool approved) =>
            new { callId, approved };
        var gateType = RunEventWriter.Types.ApprovalGateOpened;
        var decisionType = PermissionPromptSuggestionService.ApprovalDecisionType;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ChatRunExecutor.RecoveredToolApprovalDecision(
                [Ev(1, decisionType, Decision("c1", true)),
                 Ev(2, gateType, Gate("c1"))], "c1", "eco", "*"), Is.Null,
                "decisão anterior ao gate não pode autorizar a invocação");
            Assert.That(ChatRunExecutor.RecoveredToolApprovalDecision(
                [Ev(1, gateType, Gate("c1")),
                 Ev(2, decisionType, Decision("c1", true))], "c1", "eco", "*"), Is.True,
                "decisão posterior ao gate deve ser consumida");
            Assert.That(ChatRunExecutor.RecoveredToolApprovalDecision(
                [Ev(1, decisionType, Decision("legacy", true))],
                "legacy", "eco", "*"), Is.True,
                "run legada sem gate preserva o consumo histórico");
            Assert.That(ChatRunExecutor.RecoveredToolApprovalDecision(
                [Ev(1, gateType, Gate("c1")),
                 Ev(2, decisionType, Decision("c1", true))],
                "c1", "shell", "*"), Is.Null,
                "gate de outra tool não autoriza metadata ambígua");
        }
    }

    /// <summary>Covers segurança de corrida em decisões duplicadas: uma
    /// segunda aprovação que perdeu o TrySet não pode gravar remember em
    /// memória depois de uma recusa já vencedora.</summary>
    [Test]
    public void Resolve_DecisaoDuplicadaPerdida_NaoGravaRemember()
    {
        var approvals = new ChatRunApprovals(TimeSpan.FromMilliseconds(200));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(approvals.TryRehydrate(
                    "r1", "chat1", "c1", "shell",
                    "*", ApprovalAsked("c1"), canRemember: true), Is.True);
            Assert.That(approvals.Resolve(
                "r1", "chat1", "c1", approved: false, remember: false), Is.True);

            Assert.That(approvals.Resolve(
                "r1", "chat1", "c1", approved: true, remember: true), Is.False);
            Assert.That(approvals.IsRemembered("chat1", "shell"), Is.False,
                "decisão perdedora gravou grant de sessão");
        }
    }

    /// <summary>Covers cleanup de pendência detached: se o worker recuperado
    /// nunca anexar, a projeção expira no timeout em vez de vazar memória e
    /// manter o inbox de attention indefinidamente.</summary>
    [Test]
    public async Task PendenciaReidratada_SemWorker_ExpiraNoTimeout()
    {
        var approvals = new ChatRunApprovals(TimeSpan.FromMilliseconds(50));
        Assert.That(approvals.TryRehydrate(
            "r1", "chat1", "c-expira", "shell",
            "*", ApprovalAsked("c-expira"), canRemember: true), Is.True);

        var limite = DateTime.UtcNow.AddSeconds(1);
        while (approvals.IsPending("r1", "c-expira")
            && DateTime.UtcNow < limite)
        {
            await Task.Delay(15);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(approvals.IsPending("r1", "c-expira"), Is.False,
                "pendência detached não expirou");
            Assert.That(approvals.PendingAsked("r1"), Is.Null);
        }
    }

    /// <summary>Covers exact-once na corrida restart/polling: decisão em
    /// pendência detached antes do worker anexar é consumida por ele, sem
    /// criar uma segunda espera órfã.</summary>
    [Test]
    public async Task PendenciaReidratada_DecididaAntesDoWorker_AnexaEConsome()
    {
        var approvals = new ChatRunApprovals(TimeSpan.FromMilliseconds(80));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(approvals.TryRehydrate(
                    "r1", "chat1", "c1", "shell",
                    "*", ApprovalAsked("c1"), canRemember: true), Is.True);
            Assert.That(approvals.Resolve(
                "r1", "chat1", "c1", approved: true, remember: false), Is.True);
            Assert.That(await approvals.PendingInfoAsync("r1", "c1"), Is.Null,
                "decisão já consumida não pode autorizar persistência duplicada");
        }

        var attached = await approvals.WaitAsync(
            "r1", "chat1", "c1", "shell", CancellationToken.None,
            "*", ApprovalAsked("c1"), canRemember: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(attached.Approved, Is.True,
                "worker não consumiu a decisão já resolvida");
            Assert.That(approvals.IsPending("r1", "c1"), Is.False,
                "pendência consumida não foi limpa");
        }
    }

    /// <summary>Covers edge bounded question payload: payload durável da
    /// pergunta é truncado/limitado sem alterar o card vivo já publicado.</summary>
    [Test]
    public void DurableQuestionPayload_PerguntasLongasOuExcesso_FicamBounded()
    {
        var longText = new string('x', 900);
        var item = new RunQuestionItem(
            longText, longText, Enumerable.Repeat(longText, 12).ToArray(),
            false, true);
        var asked = new RunQuestionAskedEvent(
            "c1", longText, Enumerable.Repeat(longText, 25).ToArray(),
            false, [item], Tool: "builtin:ask_user");

        var durable = ChatRunExecutor.SanitizeDurableQuestionPayload(asked);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(durable.Question, Has.Length.LessThanOrEqualTo(512));
            Assert.That(durable.Options, Has.Length.EqualTo(20));
            Assert.That(durable.Options.Max(o => o.Length), Is.LessThanOrEqualTo(512));
            Assert.That(durable.Questions, Has.Count.EqualTo(1));
            Assert.That(durable.Questions![0].Question, Has.Length.LessThanOrEqualTo(512));
            Assert.That(durable.Questions[0].Header!, Has.Length.LessThanOrEqualTo(128));
            Assert.That(durable.Questions[0].Options, Has.Length.EqualTo(4));
            Assert.That(durable.Questions[0].Options.Max(o => o.Length),
                Is.LessThanOrEqualTo(512));
            Assert.That(asked.Question, Has.Length.EqualTo(900),
                "payload vivo não pode ser mutado");
        }
    }

    /// <summary>Covers RF-002/AC-04: worker recuperado anexa na pendência reidratada em vez de conflito.</summary>
    [Test]
    public async Task WaitAsync_PendenciaReidratadaCorrespondente_AnexaEmVezDeConflito()
    {
        var approvals = new ChatRunApprovals();
        var asked = ApprovalAsked("c1");
        Assert.That(approvals.TryRehydrate(
            "r1", "chat1", "c1", "shell",
            "*", asked, canRemember: true), Is.True);

        var wait = approvals.WaitAsync("r1", "chat1", "c1", "shell",
            CancellationToken.None, "*", asked, canRemember: true);
        Assert.That(approvals.Resolve("r1", "chat1", "c1",
            approved: true, remember: false), Is.True);
        var result = await wait;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Approved, Is.True);
            Assert.That(result.DenialReason, Is.EqualTo(
                ChatRunApprovals.ApprovalDenialReason.None));
        }
    }

    /// <summary>Covers RF-002/AC-05: metadata divergente continua fail-closed como conflito.</summary>
    [Test]
    public async Task WaitAsync_PendenciaReidratadaDivergente_SegueConflito()
    {
        var approvals = new ChatRunApprovals();
        Assert.That(approvals.TryRehydrate(
            "r1", "chat1", "c1", "shell",
            "*", ApprovalAsked("c1"), canRemember: true), Is.True);

        var result = await approvals.WaitAsync("r1", "chat1", "c1", "write",
            CancellationToken.None, "*", ApprovalAsked("c1"), canRemember: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Approved, Is.False);
            Assert.That(result.DenialReason, Is.EqualTo(
                ChatRunApprovals.ApprovalDenialReason.Conflict));
        }
    }
}
