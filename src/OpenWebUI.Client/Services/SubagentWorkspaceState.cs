using System.Net.Http.Json;
using Microsoft.AspNetCore.Components.WebAssembly.Http;
using System.Text;
using System.Text.Json;
using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Client.Services;

/// <summary>
/// Estado compartilhado do workspace paralelo no cliente
/// (SPEC-20261228-subagent-parallel-workspace RF-006): snapshot + stream
/// estrutural com reducer que descarta eventos fora de ordem (INV-007),
/// cache por chatId, slots visíveis/pins/overflow e reconexão com polling
/// fallback. A projeção canônica é sempre computada no servidor — o
/// cliente só aplica valores já projetados, nunca re-deriva estado.
/// </summary>
public sealed class SubagentWorkspaceState : IAsyncDisposable
{
    /// <summary>Estado de workspace de um chat pai.</summary>
    public sealed class WorkspaceView
    {
        /// <summary>Itens por chatId do filho (ordem de chegada do snapshot).</summary>
        public Dictionary<string, SubagentWorkspaceItem> Items { get; } = new();

        /// <summary>Agregado vigente — sempre derivado no servidor.</summary>
        public SubagentAggregateStatus Aggregate { get; set; } = SubagentAggregateStatus.None;

        /// <summary>Último seq aplicado do stream (INV-007).</summary>
        public int LastSeq { get; set; }

        /// <summary>Stream conectado e saudável.</summary>
        public bool Connected { get; set; }

        /// <summary>Snapshot carregado ao menos uma vez.</summary>
        public bool Loaded { get; set; }

        /// <summary>chatIds dos painéis visíveis (máx. <see cref="MaxVisibleSlots"/>).</summary>
        public List<string> VisibleSlots { get; } = [];

        /// <summary>chatIds pinados — nunca caem no overflow automático.</summary>
        public HashSet<string> Pinned { get; } = new(StringComparer.Ordinal);

        /// <summary>Layout vigente: <c>1+3</c>, <c>1+1</c> ou <c>main</c>.</summary>
        public string Layout { get; set; } = "1+3";

        /// <summary>chatId em foco no layout 1+1.</summary>
        public string? FocusedChatId { get; set; }
    }

    /// <summary>Máximo de painéis completos montados simultaneamente.</summary>
    public const int MaxVisibleSlots = 3;

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly AuthService _auth;
    private readonly Dictionary<string, WorkspaceView> _views = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> _loops = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <summary>Notificação de mudança de estado — componentes re-renderizam.</summary>
    public event Action? Changed;

    /// <summary>Inicializa o serviço com o pipeline HTTP autenticado.</summary>
    public SubagentWorkspaceState(HttpClient http, AuthService auth) =>
        (_http, _auth) = (http, auth);

    /// <summary>View do chat pai — criada sob demanda.</summary>
    public WorkspaceView ViewOf(string chatId) =>
        _views.TryGetValue(chatId, out var view)
            ? view
            : _views[chatId] = new WorkspaceView();

    /// <summary>Carrega o snapshot autoritativo (primeiro passo do attach — §5.1).</summary>
    public async Task<bool> LoadAsync(string chatId, CancellationToken ct = default)
    {
        using var request = _auth.CreateRequest(
            HttpMethod.Get, $"/api/v1/chats/{chatId}/subagents/workspace");
        using var response = await _http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            return false;
        }
        var snapshot = await response.Content
            .ReadFromJsonAsync<SubagentWorkspaceSnapshot>(JsonOptions, ct);
        if (snapshot is null)
        {
            return false;
        }
        ApplySnapshot(ViewOf(chatId), snapshot);
        Changed?.Invoke();
        return true;
    }

    /// <summary>Aplica o snapshot autoritativo — substitui a projeção local
    /// e re-basela o seq; slots/pins são preservados (estado visual local).</summary>
    public static void ApplySnapshot(WorkspaceView view, SubagentWorkspaceSnapshot snapshot)
    {
        view.Items.Clear();
        foreach (var item in snapshot.Items)
        {
            view.Items[item.ChatId] = item;
        }
        view.Aggregate = snapshot.AggregateStatus;
        // LastSeq NÃO vem do snapshot: o seq do payload é epoch (foto),
        // enquanto o stream numera eventos — a âncora correta é o id do
        // evento workspace_snapshot, aplicado pelo reducer (INV-007).
        view.Loaded = true;
        RecomputeSlots(view);
    }

    /// <summary>Recomputa slots visíveis: pinados primeiro, depois ordem do
    /// workspace — no máximo <see cref="MaxVisibleSlots"/> montados (RF-008).</summary>
    public static void RecomputeSlots(WorkspaceView view)
    {
        if (view.FocusedChatId is not null && view.Layout == "1+1")
        {
            view.VisibleSlots.Clear();
            if (view.Items.ContainsKey(view.FocusedChatId))
            {
                view.VisibleSlots.Add(view.FocusedChatId);
            }
            return;
        }
        var ordered = view.Items.Values
            .OrderBy(i => i.Order)
            .Select(i => i.ChatId);
        var slots = view.Pinned
            .Where(view.Items.ContainsKey)
            .Concat(ordered)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxVisibleSlots)
            .ToList();
        view.VisibleSlots.Clear();
        view.VisibleSlots.AddRange(slots);
    }

    /// <summary>Ativa o painel focado (1+1) ou volta ao layout paralelo.</summary>
    public void SetFocus(string chatId, string? childChatId)
    {
        var view = ViewOf(chatId);
        view.FocusedChatId = childChatId;
        view.Layout = childChatId is null ? "1+3" : "1+1";
        RecomputeSlots(view);
        Changed?.Invoke();
    }

    /// <summary>Alterna pin de um painel — pinado nunca cai no overflow.</summary>
    public void TogglePin(string chatId, string childChatId)
    {
        var view = ViewOf(chatId);
        if (!view.Pinned.Remove(childChatId))
        {
            view.Pinned.Add(childChatId);
        }
        RecomputeSlots(view);
        Changed?.Invoke();
    }

    /// <summary>Define o layout principal (1+3/1+1/main).</summary>
    public void SetLayout(string chatId, string layout)
    {
        var view = ViewOf(chatId);
        view.Layout = layout;
        if (layout != "1+1")
        {
            view.FocusedChatId = null;
        }
        RecomputeSlots(view);
        Changed?.Invoke();
    }

    /// <summary>Attach ao stream estrutural com reconexão e polling fallback.
    /// Roda até <paramref name="ct"/> cancelar ou o detach do chat.</summary>
    public async Task AttachAsync(string chatId, CancellationToken ct = default)
    {
        if (_loops.ContainsKey(chatId))
        {
            return;
        }
        var loop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loops[chatId] = loop;
        try
        {
            await RunLoopAsync(chatId, loop.Token);
        }
        catch (OperationCanceledException)
        {
            // Detach/dispose — normal.
        }
        finally
        {
            _loops.Remove(chatId);
        }
    }

    /// <summary>Desanexa o stream do chat (navegação para outra conversa).</summary>
    public void Detach(string chatId)
    {
        if (_loops.Remove(chatId, out var loop))
        {
            loop.Cancel();
            loop.Dispose();
        }
    }

    private async Task RunLoopAsync(string chatId, CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await StreamOnceAsync(chatId, ct);
                failures = 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                failures++;
            }

            var view = ViewOf(chatId);
            view.Connected = false;
            Changed?.Invoke();

            // Polling fallback: após falhas consecutivas de SSE, repõe o
            // snapshot autoritativo — o stream re-atacha em seguida.
            if (failures >= 3)
            {
                try
                {
                    await LoadAsync(chatId, ct);
                }
                catch (Exception)
                {
                    // Próxima rodada tenta de novo.
                }
            }

            var delay = TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, failures)));
            try
            {
                await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task StreamOnceAsync(string chatId, CancellationToken ct)
    {
        var view = ViewOf(chatId);
        using var request = _auth.CreateRequest(
            HttpMethod.Get, $"/api/v1/chats/{chatId}/subagents/events");
        request.Headers.TryAddWithoutValidation("Last-Event-ID", view.LastSeq.ToString());
        request.SetBrowserResponseStreamingEnabled(true);

        using var response = await _http.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        view.Connected = true;
        Changed?.Invoke();

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var eventType = string.Empty;
        var data = new StringBuilder();
        var seq = 0;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length == 0)
            {
                if (seq != 0 || data.Length > 0)
                {
                    Dispatch(chatId, seq, eventType, data.ToString());
                }
                eventType = string.Empty;
                data.Clear();
                seq = 0;
                continue;
            }
            if (line.StartsWith(':'))
            {
                continue; // padding/heartbeat
            }
            if (line.StartsWith("id: ", StringComparison.Ordinal))
            {
                _ = int.TryParse(line[4..], out seq);
            }
            else if (line.StartsWith("event: ", StringComparison.Ordinal))
            {
                eventType = line[7..];
            }
            else if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
                if (data.Length > 0)
                {
                    data.Append('\n');
                }
                data.Append(line[6..]);
            }
        }
    }

    internal void Dispatch(string chatId, int seq, string eventType, string json)
    {
        var view = ViewOf(chatId);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (SubagentWorkspaceStreamReducer.Apply(view, seq, eventType, doc.RootElement))
            {
                Changed?.Invoke();
            }
        }
        catch (JsonException)
        {
            // Evento corrompido é descartado — o snapshot re-basela.
        }
    }

    /// <summary>Dispose assíncrono — cancela todos os loops de stream.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        foreach (var loop in _loops.Values)
        {
            await loop.CancelAsync();
            loop.Dispose();
        }
        _loops.Clear();
    }
}

/// <summary>
/// Reducer estrutural puro do stream do workspace (SPEC-20261228 INV-007):
/// evento com seq inferior ao último aplicado é descartado; a projeção
/// canônica vem pronta do servidor — aqui só se aplicam valores.
/// </summary>
public static class SubagentWorkspaceStreamReducer
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    /// <summary>Aplica um evento ao estado da view. Retorna false quando o
    /// evento é descartado (fora de ordem/tipo desconhecido) — sem re-render.</summary>
    public static bool Apply(
        SubagentWorkspaceState.WorkspaceView view, int seq, string type, JsonElement payload)
    {
        // INV-007: seq mais velho que o aplicado nunca sobrescreve estado
        // mais novo. Snapshot ancora sem exigir ordem (re-basela autoritativo).
        if (type != "workspace_snapshot" && seq != 0 && seq < view.LastSeq)
        {
            return false;
        }
        if (seq != 0)
        {
            view.LastSeq = Math.Max(view.LastSeq, seq);
        }

        switch (type)
        {
            case "workspace_snapshot":
                var snapshot = payload.Deserialize<SubagentWorkspaceSnapshot>(JsonOptions);
                if (snapshot is null)
                {
                    return false;
                }
                SubagentWorkspaceState.ApplySnapshot(view, snapshot);
                return true;

            case "subagent_created":
                var chatId = payload.GetProperty("chatId").GetString()!;
                view.Items[chatId] = new SubagentWorkspaceItem(
                    chatId,
                    payload.TryGetProperty("runId", out var rid) ? rid.GetString() : null,
                    payload.TryGetProperty("parentRunId", out var prid) ? prid.GetString() : null,
                    payload.TryGetProperty("order", out var ord) ? ord.GetInt32() : view.Items.Count,
                    payload.TryGetProperty("title", out var t) ? t.GetString() ?? string.Empty : string.Empty,
                    payload.TryGetProperty("targetScope", out var ts) ? ts.GetString() ?? string.Empty : string.Empty,
                    null, null,
                    ParseStatus(payload.GetProperty("status").GetString()),
                    "queued", null,
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds(), null, null, 0,
                    null, null, null, null, false, false, [], 0);
                SubagentWorkspaceState.RecomputeSlots(view);
                return true;

            case "subagent_status_changed":
                return Mutate(view, payload, item => item with
                {
                    Status = ParseStatus(payload.GetProperty("status").GetString()),
                    CoarseStatus = payload.TryGetProperty("coarseStatus", out var cs)
                        ? cs.GetString() ?? item.CoarseStatus : item.CoarseStatus,
                    Phase = payload.TryGetProperty("phase", out var ph)
                        ? ph.GetString() : item.Phase,
                    CurrentStepLabel = payload.TryGetProperty("currentStepLabel", out var lb)
                        ? lb.GetString() : item.CurrentStepLabel,
                    ActiveElapsedSeconds = payload.TryGetProperty("activeElapsedSeconds", out var el)
                        ? el.GetInt64() : item.ActiveElapsedSeconds,
                });

            case "subagent_progress":
                return Mutate(view, payload, item => item with
                {
                    Phase = payload.TryGetProperty("phase", out var ph)
                        ? ph.GetString() : item.Phase,
                    CurrentStepLabel = payload.TryGetProperty("label", out var lb)
                        ? lb.GetString() : item.CurrentStepLabel,
                    Step = payload.TryGetProperty("step", out var st) && st.ValueKind == JsonValueKind.Number
                        ? st.GetInt32() : item.Step,
                    MaxSteps = payload.TryGetProperty("maxSteps", out var mx) && mx.ValueKind == JsonValueKind.Number
                        ? mx.GetInt32() : item.MaxSteps,
                });

            case "subagent_input_pending":
                return MutateInput(view, payload, pending: true);
            case "subagent_input_resolved":
                return MutateInput(view, payload, pending: false);

            case "subagent_artifact_changed":
                // Artifacts completos são re-baselados pelo próximo snapshot —
                // o evento estrutural só sinaliza mudança para re-render.
                return view.Items.ContainsKey(
                    payload.TryGetProperty("chatId", out var ac) ? ac.GetString() ?? string.Empty : string.Empty);

            case "consolidation_updated":
                view.Aggregate = payload.GetProperty("aggregateStatus").GetString() switch
                {
                    "active" => SubagentAggregateStatus.Active,
                    "needs_attention" => SubagentAggregateStatus.NeedsAttention,
                    "completed" => SubagentAggregateStatus.Completed,
                    "completed_with_errors" => SubagentAggregateStatus.CompletedWithErrors,
                    _ => SubagentAggregateStatus.None,
                };
                return true;

            case "synthesis_updated":
                // O bloco de síntese busca o artifact sob demanda — aqui
                // basta sinalizar mudança.
                return true;

            default:
                return false;
        }
    }

    private static bool Mutate(
        SubagentWorkspaceState.WorkspaceView view, JsonElement payload,
        Func<SubagentWorkspaceItem, SubagentWorkspaceItem> mutate)
    {
        if (!payload.TryGetProperty("chatId", out var id)
            || id.GetString() is not { } chatId
            || !view.Items.TryGetValue(chatId, out var item))
        {
            return false;
        }
        view.Items[chatId] = mutate(item);
        return true;
    }

    private static bool MutateInput(
        SubagentWorkspaceState.WorkspaceView view, JsonElement payload, bool pending)
    {
        var isApproval = payload.TryGetProperty("kind", out var k)
            && k.GetString() == "approval";
        return Mutate(view, payload, item => item with
        {
            HasPendingApproval = isApproval ? pending : item.HasPendingApproval,
            HasPendingQuestion = !isApproval ? pending : item.HasPendingQuestion,
            Status = pending ? SubagentCanonicalStatus.AwaitingInput : item.Status,
        });
    }

    private static SubagentCanonicalStatus ParseStatus(string? status) => status switch
    {
        "waiting" => SubagentCanonicalStatus.Waiting,
        "deciding" => SubagentCanonicalStatus.Deciding,
        "running" => SubagentCanonicalStatus.Running,
        "awaiting_input" => SubagentCanonicalStatus.AwaitingInput,
        "paused" => SubagentCanonicalStatus.Paused,
        "finished" => SubagentCanonicalStatus.Finished,
        "error" => SubagentCanonicalStatus.Error,
        "cancelled" => SubagentCanonicalStatus.Cancelled,
        "interrupted" => SubagentCanonicalStatus.Interrupted,
        _ => SubagentCanonicalStatus.Loading,
    };
}
