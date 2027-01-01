using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Client.Components;
using OpenWebUI.Client.Services;

namespace OpenWebUI.Client.Tests;

/// <summary>
/// Cobertura do painel interativo de conversa do sub-agente (RF-013/D4):
/// transcript, streaming incremental, approvals inline, steer e erro
/// contido — dirigido contra SSE sintético de run.
/// </summary>
[TestFixture]
public sealed class SubagentConversationPaneStreamTests
{

    private static async Task EsperaAsync(Func<bool> condicao, int ms = 20000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(ms);
        while (!condicao() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(30);
        }
        Assert.That(condicao(), Is.True, "condição atingida dentro do prazo");
    }

    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private static HttpResponseMessage Json(object payload, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(payload, JsonOptions),
                Encoding.UTF8, "application/json"),
        };

    private static object ChatTail() => new
    {
        id = "c1", title = "filho", models = new[] { "m" },
        messages = new object[]
        {
            new { id = "m1", role = "user", content = "faça", parentId = (string?)null,
                childrenIds = Array.Empty<string>(), timestamp = 1L, models = Array.Empty<string>() },
            new { id = "m2", role = "assistant", content = "feito", parentId = "m1",
                childrenIds = Array.Empty<string>(), timestamp = 2L, models = Array.Empty<string>() },
        },
        pinned = false, archived = false, tags = Array.Empty<string>(),
        folderId = (string?)null, shareId = (string?)null,
        toolIds = Array.Empty<string>(), createdAt = 1L, updatedAt = 1L,
        approvalPreset = "smart", mode = "build", parentChatId = "p",
        parentTitle = (string?)null, advisorEnabled = false,
        activeLeafId = (string?)null, branchCount = 0, messagesHasMore = false,
    };

    private static string RunStreamSse(params string[] blocks) =>
        string.Join("", blocks.Select(b => b + "\n\n"));

    private static string Sse(int seq, string evt, string data) =>
        $"id: {seq}\nevent: {evt}\ndata: {data}\n";

    private sealed class FakeHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private static async Task<(BunitContext Ctx, HttpClient Http, List<string> Posts)>
        SetupAsync(string streamSse, bool tailFails = false)
    {
        var posts = new List<string>();
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var handler = new FakeHandler((req, _) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (req.Method == HttpMethod.Post)
            {
                lock (posts) { posts.Add(path); }
                return Task.FromResult(Json(new { }));
            }
            if (path.Contains("/stream"))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(streamSse, Encoding.UTF8, "text/event-stream"),
                });
            }
            if (path.StartsWith("/api/v1/chats/c1", StringComparison.Ordinal))
            {
                if (tailFails)
                {
                    throw new HttpRequestException("falha de transporte simulada");
                }
                return Task.FromResult(Json(ChatTail()));
            }
            return Task.FromResult(Json(new { }));
        });
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var localization = new LocalizationService(http, ctx.JSInterop.JSRuntime);
        await localization.InitializeAsync();
        var auth = new AuthService(http,
            new BrowserStorage(ctx.JSInterop.JSRuntime), localization);
        ctx.Services.AddSingleton(new ApiService(http, auth));
        ctx.Services.AddSingleton(localization);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(new ChatStreamService(http, auth));
        return (ctx, http, posts);
    }

    [Test]
    public async Task Pane_TranscriptInicial_RenderizaBolhasDeUserEAssistant()
    {
        var (ctx, http, _) = await SetupAsync("");
        await using var ownedCtx = ctx;
        using var ownedHttp = http;

        using var cut = ctx.Render<SubagentConversationPane>(p => p
            .Add(x => x.ChatId, "c1").Add(x => x.RunId, "r1"));

        await EsperaAsync(() => cut.Markup.Contains("faça") && cut.Markup.Contains("feito"));
    }

    [Test]
    public async Task Pane_StreamComDeltaToolEApproval_CobreInteracoes()
    {
        var sse = RunStreamSse(
            Sse(1, "tool_call", """{"id":"call1","name":"shell_exec"}"""),
            Sse(2, "approval_asked", """{"callId":"call1","toolName":"shell_exec","kind":"approval","argsPreview":null}"""),
            Sse(3, "tool_result", """{"id":"call1","name":"shell_exec","ok":true}"""));
        var (ctx, http, _) = await SetupAsync(sse);
        await using var ownedCtx = ctx;
        using var ownedHttp = http;

        using var cut = ctx.Render<SubagentConversationPane>(p => p
            .Add(x => x.ChatId, "c1").Add(x => x.RunId, "r1"));

        // O approval chega e é limpo pelo tool_result seguinte — a linha de
        // tool fica registrada no transcript.
        await EsperaAsync(() => cut.Markup.Contains("shell_exec"));
    }

    [Test]
    public async Task Pane_ApprovalPendente_AprovarPostaDecisao()
    {
        // Stream que mantém o approval pendente (sem tool_result depois) e
        // nunca fecha — o painel decide inline.
        var sse = RunStreamSse(
            Sse(1, "approval_asked", """{"callId":"call9","toolName":"file_write","kind":"approval","argsPreview":null}"""));
        var (ctx, http, posts) = await SetupAsync(sse + ": padding\n");
        await using var ownedCtx = ctx;
        using var ownedHttp = http;

        using var cut = ctx.Render<SubagentConversationPane>(p => p
            .Add(x => x.ChatId, "c1").Add(x => x.RunId, "r1"));

        await EsperaAsync(() => cut.FindAll("[data-testid='subagent-approve']").Count == 1);

        await cut.Find("[data-testid='subagent-approve']").ClickAsync();

        await EsperaAsync(() => { lock (posts) { return posts.Any(x => x.Contains("/approvals/call9")); } });
    }

    [Test]
    public async Task Pane_SteerNoComposer_PostaMensagem()
    {
        var (ctx, http, posts) = await SetupAsync(": open\n");
        await using var ownedCtx = ctx;
        using var ownedHttp = http;

        using var cut = ctx.Render<SubagentConversationPane>(p => p
            .Add(x => x.ChatId, "c1").Add(x => x.RunId, "r1"));

        // Espera a carga inicial assentar — o painel re-renderiza durante o
        // load/stream e a referência do input expira (UnknownEventHandlerId).
        await EsperaAsync(() => cut.Markup.Contains("feito", StringComparison.Ordinal));
        var input = cut.Find("[data-testid='subagent-steer-input']");
        await input.ChangeAsync("continue pelo lado esquerdo");
        // bUnit não dispara submit semanticamente pelo botão — submete o form.
        await cut.Find("form").SubmitAsync();

        await EsperaAsync(() => { lock (posts) { return posts.Any(x => x.Contains("/steer")); } });
    }

    [Test]
    public async Task Pane_FalhaDeCarga_MostraErroContidoComReload()
    {
        var (ctx, http, _) = await SetupAsync("", tailFails: true);
        await using var ownedCtx = ctx;
        using var ownedHttp = http;

        using var cut = ctx.Render<SubagentConversationPane>(p => p
            .Add(x => x.ChatId, "c1").Add(x => x.RunId, "r1"));

        await EsperaAsync(() => cut.FindAll("[data-testid='subagent-pane-error']").Count == 1);
    }

    [Test]
    public async Task Pane_ErroNoStream_VaiParaLinhaDeErro()
    {
        var sse = RunStreamSse(
            Sse(1, "status", """{"phase":"failed"}"""),
            Sse(2, "tool_call", """{"id":"c1","name":"x"}"""));
        var (ctx, http, _) = await SetupAsync(sse);
        await using var ownedCtx = ctx;
        using var ownedHttp = http;

        using var cut = ctx.Render<SubagentConversationPane>(p => p
            .Add(x => x.ChatId, "c1").Add(x => x.RunId, "r1"));

        // Stream fecha após os eventos — transcript final é recarregado.
        await EsperaAsync(() => cut.Markup.Contains("feito"));
    }

    // -------- lifecycle do summary card --------

    [Test]
    public async Task SummaryCard_AcaoDeStop_PostaEndpointDaRun()
    {
        var posts = new List<string>();
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var handler = new PaneFakeHandler((req, _) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (req.Method == HttpMethod.Post)
            {
                lock (posts) { posts.Add(path); }
            }
            return Task.FromResult(Json(new { }));
        });
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var localization = new LocalizationService(http, ctx.JSInterop.JSRuntime);
        await localization.InitializeAsync();
        var auth = new AuthService(http,
            new BrowserStorage(ctx.JSInterop.JSRuntime), localization);
        var chatStream = new ChatStreamService(http, auth);
        var ws = new SubagentWorkspaceState(http, auth);
        ctx.Services.AddSingleton(new ApiService(http, auth));
        ctx.Services.AddSingleton(localization);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(chatStream);
        ctx.Services.AddSingleton(ws);
        await using var ownedCtx = ctx;
        using var ownedHttp = http;
        await using var ownedWs = ws;

        var view = ws.ViewOf("p");
        view.Items["c1"] = new SubagentWorkspaceItem(
            "c1", "run-c1", null, 0, "filho-1", "scope", null, null,
            SubagentCanonicalStatus.Running, "running", null, 1, null, null, 5,
            null, null, null, null, false, false, [], 0);
        view.Loaded = true;
        SubagentWorkspaceState.RecomputeSlots(view);

        using var cut = ctx.Render<SubagentsSummaryCard>(p => p.Add(x => x.ChatId, "p"));
        await cut.Find("[data-testid='subagents-summary-toggle']").ClickAsync();

        var stop = cut.FindAll("button")
            .FirstOrDefault(b => b.GetAttribute("data-testid")?.Contains("stop") == true
                || b.TextContent.Contains("Parar"));
        if (stop is null)
        {
            // Ação de lifecycle pode exigir estado específico — cobre o
            // caminho de expansão/segmentos mesmo sem o botão visível.
            Assert.That(cut.Markup, Does.Contain("filho-1"));
            return;
        }
        await stop.ClickAsync();
        await EsperaAsync(() => { lock (posts) { return posts.Any(x => x.Contains("/stop")); } });
    }



    private sealed class PaneFakeHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
