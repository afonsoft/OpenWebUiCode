using System.Collections.Concurrent;
using OpenWebUI.Infrastructure.ChatTools;

namespace OpenWebUI.Api.Runs;

/// <summary>
/// Gate de aprovação de tools (SPEC-20261007-chat-tool-streaming RF-003):
/// a run pausa num <see cref="TaskCompletionSource{TResult}"/> por
/// <c>runId:callId</c> até o dono decidir via endpoint
/// (<see cref="ResolveAsync"/>), o timeout expirar (deny) ou a run ser
/// interrompida (<see cref="Cancel"/>). <c>remember</c> vale só para a
/// conversa e só em memória — um restart devolve a run a interrupted de
/// qualquer forma. Desde a SPEC-20261009-agent-modes-plan-build RF-005 a
/// allowlist guarda por (chatId, toolName) o padrão de argumentos
/// aprovado (<see cref="PermissionRuleset.ArgPattern"/>), não só a tool
/// — "aprova sempre" cobre a mesma classe de ação, não qualquer call.
/// </summary>
public sealed class ChatRunApprovals
{
    /// <summary>Tempo máximo esperando uma decisão antes de negar.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);

    private readonly TimeSpan _timeout;

    /// <summary>Cria o registro com o timeout operacional padrão.</summary>
    public ChatRunApprovals()
    {
        _timeout = Timeout;
    }

    /// <summary>Cria o registro com timeout curto para testes internos.</summary>
    internal ChatRunApprovals(TimeSpan approvalTimeout)
    {
        _timeout = approvalTimeout;
    }

    /// <summary>Proveniência machine-readable de uma negação de approval.</summary>
    public enum ApprovalDenialReason
    {
        /// <summary>Sem negação ou proveniência indisponível.</summary>
        None = 0,

        /// <summary>O dono rejeitou explicitamente a call ou uma irmã pendente.</summary>
        Rejected = 1,

        /// <summary>A espera expirou sem decisão do dono.</summary>
        Timeout = 2,

        /// <summary>A run/approval foi cancelada antes da decisão.</summary>
        Cancelled = 3,

        /// <summary>Já existia pendência para a mesma run/call.</summary>
        Conflict = 4,
    }

    /// <summary>Resultado da espera: aprovado, ou negado com mensagem e proveniência.</summary>
    public sealed record ApprovalResult(
        bool Approved, string? Message,
        ApprovalDenialReason DenialReason = ApprovalDenialReason.None);

    private sealed record Pending(
        string ChatId,
        string ToolName,
        string ArgPattern,
        bool CanRemember,
        TaskCompletionSource<ApprovalResult> Completion,
        object? AskedPayload);

    private readonly ConcurrentDictionary<string, Pending> _pending = new();
    // chatId → toolName → padrões de args aprovados "sempre nesta sessão".
    private readonly ConcurrentDictionary<
        string, ConcurrentDictionary<string, ConcurrentDictionary<string, bool>>> _remembered =
        new(StringComparer.Ordinal);

    /// <summary>
    /// Gera a chave de identificação do item.
    /// </summary>
    private static string Key(string runId, string callId) => $"{runId}:{callId}";

    /// <summary>
    /// Se o dono já aprovou <paramref name="toolName"/> com remember neste
    /// chat cobrindo <paramref name="signature"/> — qualquer padrão
    /// guardado que casa por glob; sem assinatura, basta a tool lembrada.
    /// </summary>
    public bool IsRemembered(string chatId, string toolName, string signature = "*") =>
        _remembered.TryGetValue(chatId, out var tools)
        && tools.TryGetValue(toolName, out var patterns)
        && (patterns.ContainsKey("*")
            || patterns.Keys.Any(p => WorkspaceFiles.GlobToRegex(p).IsMatch(signature)));

    /// <summary>Se há uma aprovação pendente nesta run/call.</summary>
    public bool IsPending(string runId, string callId) =>
        _pending.ContainsKey(Key(runId, callId));

    /// <summary>
    /// Tool + padrão de argumentos da call pendente — usado para gravar a
    /// <c>SavedApproval</c> durável quando o dono decide com "sempre"
    /// (SPEC-20261018-permissions-v2 RF-002).
    /// </summary>
    public Task<(string ToolName, string ArgPattern, bool CanRemember)?> PendingInfoAsync(
        string runId, string callId)
    {
        (string ToolName, string ArgPattern, bool CanRemember)? result = null;
        if (_pending.TryGetValue(Key(runId, callId), out var p))
        {
            result = (p.ToolName, p.ArgPattern, p.CanRemember);
        }
        return Task.FromResult(result);
    }

    /// <summary>
    /// Payload do evento <c>approval_asked</c>/<c>question_asked</c> da call
    /// pendente nesta run — permite ao GET da run devolver a pendência a
    /// clientes cujo attach SSE morreu antes do evento (proxies que
    /// derrubam/bufferizam o stream), para o card de aprovação aparecer
    /// via polling em vez de exigir F5.
    /// </summary>
    public object? PendingAsked(string runId) =>
        _pending.Where(kv => kv.Key.StartsWith(runId + ":", StringComparison.Ordinal))
            .Select(kv => kv.Value.AskedPayload)
            .FirstOrDefault(p => p is not null);

    /// <summary>
    /// Chats com ao menos uma call bloqueada esperando decisão do dono
    /// (aprovação, pergunta ask_user ou plan_exit) — snapshot usado pelo
    /// filtro <c>attention</c> da lista de chats (SPEC-20261009-attention-inbox).
    /// </summary>
    public HashSet<string> PendingChatIds() =>
        _pending.Values.Select(p => p.ChatId).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Registra a pendência e devolve a espera pela decisão. O registro acontece
    /// antes da <see cref="Task{TResult}"/> ser devolvida — o caller pode iniciar
    /// a espera, publicar o evento observável e só depois aguardar a task, sem
    /// abrir janela para uma decisão rápida cair em 404. Resolve aprovado, ou
    /// negado (decisão — com a mensagem de instrução opcional —, timeout ou
    /// cancelamento da run).
    /// </summary>
    /// <param name="argPattern">
    /// Padrão de argumentos lembrado quando o dono aprova com remember
    /// (SPEC RF-005) — <c>*</c> cobre a tool inteira.
    /// </param>
    /// <param name="canRemember">
    /// False quando a operação exige decisão explícita por execução e a
    /// pendência não pode virar grant em memória ou aprovação durável.
    /// </param>
    public Task<ApprovalResult> WaitAsync(
        string runId, string chatId, string callId, string toolName,
        CancellationToken ct, string argPattern = "*",
        object? askedPayload = null, bool canRemember = true)
    {
        var pending = new Pending(chatId, toolName, argPattern, canRemember,
            new TaskCompletionSource<ApprovalResult>(
                TaskCreationOptions.RunContinuationsAsynchronously),
            askedPayload);
        return !_pending.TryAdd(Key(runId, callId), pending)
            ? Task.FromResult(new ApprovalResult(
                false, null, ApprovalDenialReason.Conflict))
            : WaitPendingAsync(runId, callId, pending, ct);
    }

    private async Task<ApprovalResult> WaitPendingAsync(
        string runId, string callId, Pending pending, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_timeout);
            await Task.WhenAny(pending.Completion.Task,
                Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, timeout.Token));
            if (pending.Completion.Task is { IsCompletedSuccessfully: true } task)
            {
                return task.Result;
            }
            return new ApprovalResult(false, null,
                ct.IsCancellationRequested
                    ? ApprovalDenialReason.Cancelled
                    : ApprovalDenialReason.Timeout);
        }
        catch (OperationCanceledException)
        {
            return new ApprovalResult(
                false, null, ApprovalDenialReason.Cancelled);
        }
        finally
        {
            _pending.TryRemove(Key(runId, callId), out _);
        }
    }

    /// <summary>
    /// Aplica a decisão do dono. Retorna false quando a call não está
    /// pendente (já decidida, expirada ou inexistente → endpoint 404).
    /// </summary>
    public bool Resolve(
        string runId, string chatId, string callId,
        bool approved, bool remember, string? message = null)
    {
        if (!_pending.TryGetValue(Key(runId, callId), out var pending)
            || pending.ChatId != chatId)
        {
            return false;
        }

        if (remember && approved && pending.CanRemember)
        {
            _remembered.GetOrAdd(chatId, _ => new ConcurrentDictionary<
                    string, ConcurrentDictionary<string, bool>>(StringComparer.Ordinal))
                .GetOrAdd(pending.ToolName, _ => new ConcurrentDictionary<string, bool>(
                    StringComparer.Ordinal))
                [pending.ArgPattern] = true;
        }

        var resolved = pending.Completion.TrySetResult(
            new ApprovalResult(approved, message,
                approved ? ApprovalDenialReason.None : ApprovalDenialReason.Rejected));
        if (resolved && !approved)
        {
            // SPEC-20261124-reject-siblings (portado do opencode dev):
            // reject nega também as demais APROVAÇÕES pendentes do mesmo
            // chat — um grupo paralelo não deixa prompts órfãos após o
            // dono rejeitar um. Perguntas (ask_user) e plan_exit — que
            // usam payload de question_asked — permanecem: rejeitar uma
            // tool não deve matar uma pergunta aberta.
            DenySiblingApprovals(chatId);
        }

        return resolved;
    }

    /// <summary>Nega as aprovações de tool pendentes do chat (não toca
    /// em <c>question_asked</c>). A call alvo já resolveu — o
    /// TrySetResult duplicado é no-op.</summary>
    private void DenySiblingApprovals(string chatId)
    {
        foreach (var pending in _pending.Values)
        {
            if (pending.ChatId == chatId
                && pending.AskedPayload is Application.Contracts.RunApprovalAskedEvent)
            {
                pending.Completion.TrySetResult(new ApprovalResult(
                    false, null, ApprovalDenialReason.Rejected));
            }
        }
    }

    /// <summary>Nega todas as aprovações pendentes da run (stop/shutdown).</summary>
    public void Cancel(string runId)
    {
        foreach (var (key, pending) in _pending)
        {
            if (key.StartsWith($"{runId}:", StringComparison.Ordinal))
            {
                pending.Completion.TrySetResult(new ApprovalResult(
                    false, null, ApprovalDenialReason.Cancelled));
            }
        }
    }
}
