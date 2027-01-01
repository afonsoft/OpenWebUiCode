using System.Net;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using System.Text;
using System.Text.Json;
using Microsoft.JSInterop;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Client.Components;
using OpenWebUI.Client.Services;

namespace OpenWebUI.Client.Tests;

/// <summary>
/// Cobertura dos componentes e do estado do workspace paralelo de
/// sub-agentes (SPEC-20261228-subagent-parallel-workspace fases D1–D5):
/// renderização estrutural, ações de lifecycle/foco/pin/layout e o loop
/// de attach SSE com fallback de polling.
/// </summary>
[TestFixture]
public sealed class SubagentWorkspaceComponentsTests
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private static readonly Dictionary<string, string> Dict = new()
    {
        ["subagents.status_running"] = "Executando",
        ["subagents.status_finished"] = "Concluído",
        ["subagents.status_error"] = "Erro",
        ["subagents.status_awaitinginput"] = "Aguardando input",
        ["subagents.status_cancelled"] = "Cancelado",
        ["subagents.status_deciding"] = "Decidindo",
        ["subagents.pin"] = "Fixar",
        ["subagents.unpin"] = "Desafixar",
        ["subagents.focus"] = "Focar",
        ["subagents.pause"] = "Pausar",
        ["subagents.resume"] = "Retomar",
        ["subagents.stop"] = "Parar",
        ["subagents.retry"] = "Retentar",
    };

    private static SubagentWorkspaceItem Item(
        string chatId, SubagentCanonicalStatus status, int order,
        string? runId = null, long elapsed = 0) =>
        new(chatId, runId ?? ("run-" + chatId), null, order, "t-" + chatId,
            "scope", null, null, status, "running", null, 1, null, null,
            elapsed, null, null, null, null, false, false, [], 0);

    private static HttpResponseMessage Json(object payload, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload, JsonOptions),
                Encoding.UTF8, "application/json"),
        };

    private static object ChatPayload() => new
    {
        id = "p", title = "Chat pai", models = new[] { "gpt-test" },
        messages = Array.Empty<object>(), pinned = false, archived = false,
        tags = Array.Empty<string>(), folderId = (string?)null, shareId = (string?)null,
        toolIds = Array.Empty<string>(), createdAt = 1L, updatedAt = 1L,
        approvalPreset = "smart", mode = "build", parentChatId = (string?)null,
        parentTitle = (string?)null, advisorEnabled = false,
        activeLeafId = (string?)null, branchCount = 0, messagesHasMore = false,
    };

    private static HttpResponseMessage DefaultRoute(HttpRequestMessage req)
    {
        var path = req.RequestUri?.AbsolutePath ?? "";
        if (path.EndsWith("/subagents/workspace", StringComparison.Ordinal))
        {
            return Json(new { chatId = "p", aggregateStatus = 0, items = Array.Empty<object>(), seq = 0L });
        }
        if (path.EndsWith("/subagents/events", StringComparison.Ordinal))
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("", Encoding.UTF8, "text/event-stream"),
            };
        }
        if (path == "/api/v1/chats/p") return Json(ChatPayload());
        if (path.Contains("/tree")) return Json(new { path = "", entries = Array.Empty<object>(), nextCursor = default(string), truncated = false });
        if (path.EndsWith("/workspace/repo") || path.EndsWith("/workspace-repo"))
        {
            return Json(new { repo = "test/repo", branch = "main", dir = "repos/x" });
        }
        if (path.Contains("/prompts") || path.Contains("/tools") || path.Contains("/jobs")
            || path.Contains("/mcps") || path.Contains("/commands")
            || path.Contains("/references") || path.Contains("/skills"))
        {
            return Json(Array.Empty<object>());
        }
        if (path.EndsWith("/api/models")) return Json(new { data = Array.Empty<object>() });
        if (path.EndsWith("/runs/active")) return Json(new { });
        return Json(new { });
    }

    private sealed class FakeHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);

        public static FakeHandler Of(Func<HttpRequestMessage, HttpResponseMessage> sync) =>
            new((req, _) => Task.FromResult(sync(req)));
    }

    private static async Task<(BunitContext Ctx, HttpClient Http, SubagentWorkspaceState Ws)>
        SetupAsync(Func<HttpRequestMessage, HttpResponseMessage>? route = null)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        route ??= DefaultRoute;
        var handler = new FakeHandler((req, _) =>
        {
            try
            {
                return Task.FromResult(route(req));
            }
            catch (Exception)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
        });
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var l10n = new LocalizationService(http, ctx.JSInterop.JSRuntime);
        await l10n.InitializeAsync();
        var auth = new AuthService(http,
            new BrowserStorage(ctx.JSInterop.JSRuntime), l10n);
        var api = new ApiService(http, auth);
        var chatStream = new ChatStreamService(http, auth);
        var ws = new SubagentWorkspaceState(http, auth);
        ctx.Services.AddSingleton(api);
        ctx.Services.AddSingleton(l10n);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(new BrowserStorage(ctx.JSInterop.JSRuntime));
        ctx.Services.AddSingleton(chatStream);
        ctx.Services.AddSingleton(ws);
        ctx.Services.AddSingleton(new DialogService());
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddSingleton(new RealtimeService());
        ctx.Services.AddSingleton(new IdeTestRunService(api));
        ctx.Services.AddSingleton(new AttentionInboxState(api));
        ctx.Services.AddSingleton(new ThemeService(
            ctx.JSInterop.JSRuntime, new BrowserStorage(ctx.JSInterop.JSRuntime)));
        ctx.Services.AddSingleton(new ChatListState());
        return (ctx, http, ws);
    }

    // -------- SubagentStatusBadge --------

    [TestCase("running")]
    [TestCase("deciding")]
    [TestCase("awaitinginput")]
    [TestCase("awaiting_input")]
    [TestCase("error")]
    [TestCase("interrupted")]
    [TestCase("finished")]
    [TestCase("cancelled")]
    [TestCase("paused")]
    [TestCase("mystery")]
    public async Task Badge_TodosOsEstados_RenderizaComDataStatus(string status)
    {
        var (ctx, http, _) = await SetupAsync();
        await using var _ctx = ctx;
        using var _http = http;

        using var cut = ctx.Render<SubagentStatusBadge>(p => p.Add(x => x.Status, status));

        var badge = cut.Find("[data-testid='subagent-status-badge']");
        Assert.That(badge.GetAttribute("data-status"), Is.EqualTo(status));
    }

    // -------- Estado: foco/pin/layout/slots --------

    [Test]
    public async Task Estado_SetFocusAlternaLayout11EvoltaAoParalelo()
    {
        var (ctx, http, ws) = await SetupAsync();
        await using var _ctx = ctx;
        using var _http = http;
        await using var _ws = ws;
        var view = ws.ViewOf("p");
        view.Items["c1"] = Item("c1", SubagentCanonicalStatus.Running, 0);
        view.Items["c2"] = Item("c2", SubagentCanonicalStatus.Running, 1);
        SubagentWorkspaceState.RecomputeSlots(view);

        ws.SetFocus("p", "c1");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(view.Layout, Is.EqualTo("1+1"));
            Assert.That(view.FocusedChatId, Is.EqualTo("c1"));
            Assert.That(view.VisibleSlots, Is.EqualTo(new[] { "c1" }).AsCollection);
        }

        ws.SetFocus("p", null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(view.Layout, Is.EqualTo("1+3"));
            Assert.That(view.FocusedChatId, Is.Null);
        }
    }

    [Test]
    public async Task Estado_TogglePinAlternaESlotPinadoVemPrimeiro()
    {
        var (ctx, http, ws) = await SetupAsync();
        await using var _ctx = ctx;
        using var _http = http;
        await using var _ws = ws;
        var view = ws.ViewOf("p");
        view.Items["c1"] = Item("c1", SubagentCanonicalStatus.Running, 0);
        view.Items["c2"] = Item("c2", SubagentCanonicalStatus.Running, 1);

        ws.TogglePin("p", "c2");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(view.Pinned, Does.Contain("c2"));
            Assert.That(view.VisibleSlots[0], Is.EqualTo("c2"));
        }

        ws.TogglePin("p", "c2");
        Assert.That(view.Pinned, Is.Empty);
    }

    [Test]
    public async Task Estado_SetLayoutMainLimpaFocoEChangedDispara()
    {
        var (ctx, http, ws) = await SetupAsync();
        await using var _ctx = ctx;
        using var _http = http;
        await using var _ws = ws;
        var view = ws.ViewOf("p");
        view.Items["c1"] = Item("c1", SubagentCanonicalStatus.Running, 0);
        ws.SetFocus("p", "c1");
        var changes = 0;
        ws.Changed += () => changes++;

        ws.SetLayout("p", "main");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(view.Layout, Is.EqualTo("main"));
            Assert.That(view.FocusedChatId, Is.Null);
            Assert.That(changes, Is.GreaterThan(0));
        }
    }

    [Test]
    public async Task Estado_SlotsRespeitamMaximoVisivelEOverflow()
    {
        var (ctx, http, ws) = await SetupAsync();
        await using var _ctx = ctx;
        using var _http = http;
        await using var _ws = ws;
        var view = ws.ViewOf("p");
        for (var i = 0; i < 5; i++)
        {
            view.Items[$"c{i}"] = Item($"c{i}", SubagentCanonicalStatus.Running, i);
        }
        SubagentWorkspaceState.RecomputeSlots(view);
        Assert.That(view.VisibleSlots.Count,
            Is.EqualTo(SubagentWorkspaceState.MaxVisibleSlots));
    }

    // -------- Estado: snapshot/stream/dispatch --------

    [Test]
    public async Task Estado_LoadAsyncAplicaSnapshotMarcaLoaded()
    {
        const string snapshotJson = """
            {
              "chatId": "p",
              "aggregateStatus": 1,
              "seq": 7,
              "items": [
                {
                  "chatId": "c1", "runId": "r1", "parentRunId": null, "order": 0,
                  "title": "filho", "targetScope": "s", "agentName": null,
                  "isolationKind": null, "status": 3, "coarseStatus": "running",
                  "phase": null, "createdAt": 1, "startedAt": null, "completedAt": null,
                  "activeElapsedSeconds": 3, "currentStepLabel": null, "step": 1,
                  "maxSteps": null, "summaryPreview": null,
                  "hasPendingApproval": false, "hasPendingQuestion": false,
                  "artifacts": [], "unreadCount": 0
                }
              ]
            }
            """;
        var (ctx, http, ws) = await SetupAsync(req =>
            req.RequestUri!.AbsolutePath.EndsWith("/workspace", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(snapshotJson, Encoding.UTF8, "application/json"),
                }
                : Json(new { }));
        await using var _ctx = ctx;
        using var _http = http;
        await using var _ws = ws;

        var ok = await ws.LoadAsync("p");

        var view = ws.ViewOf("p");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ok, Is.True);
            Assert.That(view.Loaded, Is.True);
            Assert.That(view.Items, Contains.Key("c1"));
        }
    }

    [Test]
    public async Task Estado_LoadAsyncFalhaRetornaFalse()
    {
        var (ctx, http, ws) = await SetupAsync(_ =>
            new HttpResponseMessage(HttpStatusCode.NotFound));
        await using var _ctx = ctx;
        using var _http = http;
        await using var _ws = ws;

        Assert.That(await ws.LoadAsync("p"), Is.False);
    }

    [Test]
    public async Task Estado_AttachConsomeStreamSseEDetachCancela()
    {
        var sse = string.Join('\n',
            "id: 4",
            "event: subagent_progress",
            "data: {quebrado",
            "",
            "id: 5",
            "event: subagent_created",
            """data: {"chatId":"c9","status":"running","order":0,"title":"novo"}""",
            "",
            "");
        var requests = 0;
        var (ctx, http, ws) = await SetupAsync(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/events", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref requests);
                // Stream que termina — o loop vai re-tentar; o detach encerra.
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(requests == 1 ? sse : "", Encoding.UTF8, "text/event-stream"),
                };
            }
            return Json(new { items = Array.Empty<object>(), aggregateStatus = "none", lastSeq = 0 });
        });
        await using var _ctx = ctx;
        using var _http = http;
        await using var _ws = ws;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var attach = ws.AttachAsync("p", cts.Token);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!ws.ViewOf("p").Items.ContainsKey("c9") && DateTime.UtcNow < deadline)
        {
            await Task.Delay(25, cts.Token);
        }
        Assert.That(ws.ViewOf("p").Items, Contains.Key("c9"),
            "evento subagent_created do stream projetou o item");

        ws.Detach("p");
        cts.Cancel();
        await attach;
    }

    // -------- SubagentsSummaryCard --------

    [Test]
    public async Task SummaryCard_ComItens_RenderizaSegmentosEAcoes()
    {
        var (ctx, http, ws) = await SetupAsync();
        await using var _ctx = ctx;
        using var _http = http;
        await using var _ws = ws;
        var view = ws.ViewOf("p");
        view.Items["c1"] = Item("c1", SubagentCanonicalStatus.Running, 0, elapsed: 65);
        view.Items["c2"] = Item("c2", SubagentCanonicalStatus.Finished, 1);
        view.Loaded = true;
        SubagentWorkspaceState.RecomputeSlots(view);

        using var cut = ctx.Render<SubagentsSummaryCard>(p => p.Add(x => x.ChatId, "p"));

        cut.Find("[data-testid='subagents-summary-toggle']").Click();
        Assert.That(cut.Markup, Does.Contain("t-c1"));
    }

    [Test]
    public async Task SummaryCard_SemChatId_NaoRenderiza()
    {
        var (ctx, http, _) = await SetupAsync();
        await using var _ctx = ctx;
        using var _http = http;

        using var cut = ctx.Render<SubagentsSummaryCard>();

        Assert.That(cut.Markup.Trim(), Is.Empty);
    }

    // -------- SubagentSplitViewport + SubagentConversationPane --------

    [Test]
    public async Task Viewport_ComSlots_RenderizaPainesEOverflowBar()
    {
        var (ctx, http, ws) = await SetupAsync();
        await using var _ctx = ctx;
        using var _http = http;
        await using var _ws = ws;
        var view = ws.ViewOf("p");
        for (var i = 0; i < 4; i++)
        {
            view.Items[$"c{i}"] = Item($"c{i}", SubagentCanonicalStatus.Running, i, elapsed: 30);
        }
        SubagentWorkspaceState.RecomputeSlots(view);

        using var cut = ctx.Render<SubagentSplitViewport>(p => p.Add(x => x.ChatId, "p"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.FindAll("[data-testid='subagent-pane']").Count,
                Is.EqualTo(SubagentWorkspaceState.MaxVisibleSlots));
            Assert.That(cut.FindAll("[data-testid='subagent-overflow-bar']"), Has.Count.EqualTo(1));
            Assert.That(cut.FindAll("[data-testid='subagent-timer']").Count, Is.GreaterThan(0));
        }
    }

    [Test]
    public async Task Viewport_FocoEmPainel_EscondeOverflow()
    {
        var (ctx, http, ws) = await SetupAsync();
        await using var _ctx = ctx;
        using var _http = http;
        await using var _ws = ws;
        var view = ws.ViewOf("p");
        for (var i = 0; i < 4; i++)
        {
            view.Items[$"c{i}"] = Item($"c{i}", SubagentCanonicalStatus.Running, i);
        }
        SubagentWorkspaceState.RecomputeSlots(view);
        ws.SetFocus("p", "c0");

        using var cut = ctx.Render<SubagentSplitViewport>(p => p.Add(x => x.ChatId, "p"));

        Assert.That(cut.FindAll("[data-testid='subagent-pane']"), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ConversationPane_SemMensagens_RenderizaComposer()
    {
        var (ctx, http, _) = await SetupAsync();
        await using var _ctx = ctx;
        using var _http = http;

        using var cut = ctx.Render<SubagentConversationPane>(p => p
            .Add(x => x.ChatId, "c1")
            .Add(x => x.RunId, "r1"));

        Assert.That(cut.Markup.Length, Is.GreaterThan(10));
    }

    // -------- SubagentWorkspaceShell --------

    [Test]
    public async Task Shell_ComChatId_RenderizaLayoutEAtalhos()
    {
        var (ctx, http, ws) = await SetupAsync();
        await using var _ctx = ctx;
        using var _http = http;
        await using var _ws = ws;
        var view = ws.ViewOf("p");
        view.Items["c1"] = Item("c1", SubagentCanonicalStatus.Running, 0);
        SubagentWorkspaceState.RecomputeSlots(view);

        using var cut = ctx.Render<SubagentWorkspaceShell>(p => p.Add(x => x.ChatId, "p"));

        Assert.That(cut.Markup.Length, Is.GreaterThan(10));
    }

    [Test]
    public async Task Shell_HotkeyDigitoZero_VoltaParaMain()
    {
        var (ctx, http, ws) = await SetupAsync();
        await using var _ctx = ctx;
        using var _http = http;
        await using var _ws = ws;
        var view = ws.ViewOf("p");
        view.Items["c1"] = Item("c1", SubagentCanonicalStatus.Running, 0);
        SubagentWorkspaceState.RecomputeSlots(view);

        using var cut = ctx.Render<SubagentWorkspaceShell>(p => p.Add(x => x.ChatId, "p"));
        cut.Instance.OnSubagentHotkey(0);

        Assert.That(view.Layout, Is.EqualTo("main"));
    }
}
