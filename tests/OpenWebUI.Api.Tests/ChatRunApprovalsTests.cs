using NUnit.Framework;
using OpenWebUI.Api.Runs;
using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261124-reject-siblings (portado do opencode dev): o reject do
/// dono nega também as demais aprovações de tool pendentes do mesmo
/// chat — pendências de <c>question_asked</c> (ask_user, plan_exit) e
/// de outros chats não são tocadas.
/// </summary>
[TestFixture]
public class ChatRunApprovalsTests
{
    private static RunApprovalAskedEvent Approval(string callId) =>
        new(callId, "shell", "exec", "{}");

    private static RunQuestionAskedEvent Question(string callId) =>
        new(callId, "Pergunta?", ["a", "b"], false);

    private static async Task<ChatRunApprovals.ApprovalResult> WaitForPendingAsync(
        ChatRunApprovals approvals, string runId, string chatId,
        string callId, string tool, object? payload)
    {
        var wait = approvals.WaitAsync(runId, chatId, callId, tool,
            CancellationToken.None, askedPayload: payload);
        await Task.Delay(50); // registra a pendência antes de resolver
        return await wait;
    }

    /// <summary>AC RF-002: a task devolvida já sai com a pendência registrada, permitindo publicar antes de aguardar.</summary>
    [Test]
    public async Task WaitAsync_TaskDevolvida_JaTemPendenciaRegistrada()
    {
        var approvals = new ChatRunApprovals();

        var wait = approvals.WaitAsync("r1", "c1", "k1", "shell",
            CancellationToken.None, askedPayload: Approval("k1"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(approvals.IsPending("r1", "k1"), Is.True,
                "o evento só pode ser publicado depois deste registro síncrono");
            Assert.That(approvals.Resolve("r1", "c1", "k1",
                approved: true, remember: false), Is.True);
        }

        var result = await wait;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Approved, Is.True);
            Assert.That(approvals.IsPending("r1", "k1"), Is.False);
        }
    }

    [Test]
    public async Task Resolve_Reject_NegaIrmasDaMesmaChat()
    {
        var approvals = new ChatRunApprovals();
        var t1 = WaitForPendingAsync(approvals, "r1", "c1", "k1", "shell", Approval("k1"));
        var t2 = WaitForPendingAsync(approvals, "r1", "c1", "k2", "write", Approval("k2"));
        var t3 = WaitForPendingAsync(approvals, "r1", "c1", "k3", "exec", Approval("k3"));

        Assert.That(approvals.Resolve("r1", "c1", "k1", approved: false, remember: false), Is.True);

        var (r1, r2, r3) = (await t1, await t2, await t3);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r1.Approved, Is.False);
            Assert.That(r1.DenialReason, Is.EqualTo(
                ChatRunApprovals.ApprovalDenialReason.Rejected),
                "Covers RF-002/RF-003: rejeição explícita tem proveniência própria");
            Assert.That(r2.Approved, Is.False, "irmã 1 devia ser negada");
            Assert.That(r2.DenialReason, Is.EqualTo(
                ChatRunApprovals.ApprovalDenialReason.Rejected),
                "sibling rejection compartilha a mesma proveniência de rejeição");
            Assert.That(r3.Approved, Is.False, "irmã 2 devia ser negada");
            Assert.That(r3.DenialReason, Is.EqualTo(
                ChatRunApprovals.ApprovalDenialReason.Rejected));
        }
        Assert.That(approvals.PendingChatIds(), Does.Not.Contain("c1"));
    }

    [Test]
    public async Task Resolve_Reject_PerguntaAskedSobrevive()
    {
        var approvals = new ChatRunApprovals();
        var tool = WaitForPendingAsync(approvals, "r1", "c1", "k1", "shell", Approval("k1"));
        var ask = approvals.WaitAsync("r1", "c1", "q1", "ask_user",
            CancellationToken.None, askedPayload: Question("q1"));
        await Task.Delay(50);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(approvals.Resolve("r1", "c1", "k1", approved: false, remember: false), Is.True);
            Assert.That((await tool).Approved, Is.False);
            Assert.That(approvals.IsPending("r1", "q1"), Is.True,
                "a pergunta aberta não pode morrer junto com a tool rejeitada");

            Assert.That(approvals.Resolve("r1", "c1", "q1", approved: true, remember: false), Is.True);
            Assert.That((await ask).Approved, Is.True);
        }
    }

    [Test]
    public async Task Resolve_Reject_NaoTocaOutroChat()
    {
        var approvals = new ChatRunApprovals();
        var t1 = WaitForPendingAsync(approvals, "r1", "c1", "k1", "shell", Approval("k1"));
        var other = approvals.WaitAsync("r2", "c2", "k9", "shell",
            CancellationToken.None, askedPayload: Approval("k9"));
        await Task.Delay(50);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(approvals.Resolve("r1", "c1", "k1", approved: false, remember: false), Is.True);
            Assert.That((await t1).Approved, Is.False);
            Assert.That(approvals.IsPending("r2", "k9"), Is.True,
                "pendência de outro chat não pode ser negada");
        }

        approvals.Cancel("r2");
        var cancelled = await other;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cancelled.Approved, Is.False);
            // Covers RF-002/AC-04: cancelamento tem proveniência própria.
            Assert.That(cancelled.DenialReason, Is.EqualTo(
                ChatRunApprovals.ApprovalDenialReason.Cancelled));
        }
    }

    [Test]
    public async Task WaitAsync_Timeout_MarcaTimeout()
    {
        // Covers RF-002/AC-03: timeout sem decisão tem proveniência própria.
        var approvals = new ChatRunApprovals(TimeSpan.FromMilliseconds(25));

        var result = await approvals.WaitAsync("r1", "c1", "k1", "shell",
            CancellationToken.None, askedPayload: Approval("k1"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Approved, Is.False);
            Assert.That(result.DenialReason, Is.EqualTo(
                ChatRunApprovals.ApprovalDenialReason.Timeout));
        }
    }

    [Test]
    public async Task WaitAsync_PendenciaDuplicada_MarcaConflito()
    {
        // Covers RF-002/AC-02: registro duplicado tem proveniência própria.
        var approvals = new ChatRunApprovals();
        var first = approvals.WaitAsync("r1", "c1", "k1", "shell",
            CancellationToken.None, askedPayload: Approval("k1"));

        var conflict = await approvals.WaitAsync("r1", "c1", "k1", "shell",
            CancellationToken.None, askedPayload: Approval("k1"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(conflict.Approved, Is.False);
            Assert.That(conflict.DenialReason, Is.EqualTo(
                ChatRunApprovals.ApprovalDenialReason.Conflict));
        }
        approvals.Cancel("r1");
        Assert.That((await first).DenialReason, Is.EqualTo(
            ChatRunApprovals.ApprovalDenialReason.Cancelled));
    }

    [Test]
    public async Task WaitAsync_CancelamentoExterno_MarcaCancelado()
    {
        // Covers RF-002 edge: cancelamento pelo token da run também é
        // proveniência comprovada, não timeout nem rejeição do dono.
        var approvals = new ChatRunApprovals();
        using var cts = new CancellationTokenSource();
        var wait = approvals.WaitAsync("r1", "c1", "k1", "shell",
            cts.Token, askedPayload: Approval("k1"));

        await cts.CancelAsync();
        var result = await wait;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Approved, Is.False);
            Assert.That(result.DenialReason, Is.EqualTo(
                ChatRunApprovals.ApprovalDenialReason.Cancelled));
        }
    }

    [Test]
    public void ApprovalErrorMetadata_MapeiaSomenteProvenienciasComprovadas()
    {
        // Covers RF-003/RF-004: o gate classifica a taxonomia inteira sem
        // fabricar erro para aprovação ou proveniência ausente.
        static void AssertCode(
            ChatRunApprovals.ApprovalResult result,
            string expectedCode, bool expectedRetryable)
        {
            var metadata = ChatRunExecutor.ApprovalErrorMetadata(result);
            Assert.That(metadata, Is.Not.Null);
            var names = metadata!.Value.EnumerateObject()
                .Select(p => p.Name).ToArray();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(names, Is.EquivalentTo(["errorCode", "errorRetryable"]));
                Assert.That(metadata.Value.GetProperty("errorCode").GetString(),
                    Is.EqualTo(expectedCode));
                Assert.That(metadata.Value.GetProperty("errorRetryable").GetBoolean(),
                    Is.EqualTo(expectedRetryable));
            }
        }

        AssertCode(new(false, null, ChatRunApprovals.ApprovalDenialReason.Rejected),
            "approval_denied", false);
        AssertCode(new(false, null, ChatRunApprovals.ApprovalDenialReason.Timeout),
            "approval_timeout", true);
        AssertCode(new(false, null, ChatRunApprovals.ApprovalDenialReason.Cancelled),
            "approval_cancelled", false);
        AssertCode(new(false, null, ChatRunApprovals.ApprovalDenialReason.Conflict),
            "approval_conflict", false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ChatRunExecutor.ApprovalErrorMetadata(
                new(true, null)), Is.Null);
            Assert.That(ChatRunExecutor.ApprovalErrorMetadata(
                new(false, null)), Is.Null,
                "denial legado sem reason não ganha metadata inventada");
        }
    }

    [Test]
    public async Task Resolve_RememberEmReject_NaoGuarda()
    {
        var approvals = new ChatRunApprovals();
        var wait = WaitForPendingAsync(approvals, "r1", "c1", "k1", "shell", Approval("k1"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(approvals.Resolve("r1", "c1", "k1",
                approved: false, remember: true), Is.True);

            Assert.That((await wait).Approved, Is.False);
            Assert.That(approvals.IsRemembered("c1", "shell"), Is.False,
                "remember só vale para aprovação — reject não pode virar grant.");
        }
    }

    [Test]
    public async Task WaitAsync_CallDuplicada_NaoSubstituiPendencia()
    {
        var approvals = new ChatRunApprovals();
        var first = approvals.WaitAsync("r1", "c1", "k1", "shell",
            CancellationToken.None, askedPayload: Approval("k1"));
        await Task.Delay(50);

        var duplicate = await approvals.WaitAsync("r1", "c1", "k1", "shell",
            CancellationToken.None, askedPayload: Approval("k1"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(duplicate.Approved, Is.False,
                "a segunda espera na mesma call falha fechada em vez de substituir a pendência.");
            Assert.That(approvals.Resolve("r1", "c1", "k1",
                approved: true, remember: false), Is.True);
            Assert.That((await first).Approved, Is.True,
                "a pendência original continua sendo a que recebe a decisão.");
        }
    }

    [Test]
    public async Task Resolve_Approve_NaoCascata()
    {
        var approvals = new ChatRunApprovals();
        var t1 = WaitForPendingAsync(approvals, "r1", "c1", "k1", "shell", Approval("k1"));
        var t2 = approvals.WaitAsync("r1", "c1", "k2", "write",
            CancellationToken.None, askedPayload: Approval("k2"));
        await Task.Delay(50);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(approvals.Resolve("r1", "c1", "k1", approved: true, remember: false), Is.True);
            Assert.That((await t1).Approved, Is.True);
            Assert.That(approvals.IsPending("r1", "k2"), Is.True,
                "approve resolve só a alvo — irmã continua pendente");
        }

        approvals.Cancel("r1");
        await t2;
    }

    // Covers SPEC-20261227-mcp-elicitation-bridge RF-004: gate de elicitation
    // é classificado distinto de ask_user para que a resposta do dono nunca
    // seja persistida na auditoria da run (vai apenas ao server MCP).
    [Test]
    public async Task PendingInfo_ElicitationGate_ClassificadoDistintoDeAskUser()
    {
        var approvals = new ChatRunApprovals();

        var elicitWait = approvals.WaitAsync("r1", "c1", "e1", "mcp:elicitation",
            CancellationToken.None, askedPayload: Question("e1"));
        var askWait = approvals.WaitAsync("r1", "c1", "a1", "builtin:ask_user",
            CancellationToken.None, askedPayload: Question("a1"));
        await Task.Delay(50);

        var elicit = await approvals.PendingInfoAsync("r1", "e1");
        var ask = await approvals.PendingInfoAsync("r1", "a1");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(elicit!.Value.Gate, Is.EqualTo("mcp_elicitation"));
            Assert.That(ask!.Value.Gate, Is.EqualTo("ask_user"));
        }

        approvals.Resolve("r1", "c1", "e1", approved: false, remember: false);
        approvals.Resolve("r1", "c1", "a1", approved: false, remember: false);
        await elicitWait;
        await askWait;
    }
}
