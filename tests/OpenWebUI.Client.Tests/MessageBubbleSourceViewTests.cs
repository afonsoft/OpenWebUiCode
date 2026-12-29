using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Client.Components;
using OpenWebUI.Client.Services;

namespace OpenWebUI.Client.Tests;

/// <summary>
/// RF-001/RF-002 (SPEC-20261017-chat-markdown-source-view): bolha de assistente
/// alterna entre markdown renderizado (View) e fonte cru (Source), e o botão
/// copiar sempre envia o markdown original para o clipboard com feedback visual.
/// </summary>
[TestFixture]
public sealed class MessageBubbleSourceViewTests
{
    private static readonly JsonSerializerOptions CachedJsonSerializerOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> route)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(route(request));
    }

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(
            JsonSerializer.Serialize(body,
                CachedJsonSerializerOptions),
            Encoding.UTF8, "application/json"),
    };

    private HttpClient? _http;

    [TearDown]
    public void TearDown() => _http?.Dispose();

    private BunitContext Setup()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        // O client vive no field e sai no TearDown (o ServiceProvider do
        // ctx também o descarta — double-dispose de HttpClient é seguro).
        _http = new HttpClient(new FakeHandler(_ => Json(new
        {
            features = new { enableCodeExecution = false, enableImageGeneration = false },
        })))
        {
            BaseAddress = new Uri("http://localhost/"),
        };
        ctx.Services.AddSingleton(_http);
        var l10n = new LocalizationService(_http, ctx.JSInterop.JSRuntime);
        var storage = new BrowserStorage(ctx.JSInterop.JSRuntime);
        var auth = new AuthService(_http, storage, l10n);
        ctx.Services.AddSingleton(new ApiService(_http, auth));
        ctx.Services.AddSingleton(l10n);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(storage);
        return ctx;
    }

    private static ChatMessageModel Assistant(string content) =>
        new("m1", "assistant", content, "model", 0);

    private static ChatMessageModel User(string content) =>
        new("m2", "user", content, null, 0);

    private static IRenderedComponent<MessageBubble> Render(
        BunitContext ctx, ChatMessageModel msg) =>
        ctx.Render<MessageBubble>(p => p
            .Add(x => x.Message, msg)
            .Add(x => x.ShowActions, true));

    [Test]
    public void Source_Toggle_MostraMarkdownCru()
    {
        using var ctx = Setup();
        var cut = Render(ctx, Assistant("**negrito** e `code`"));

        var toggle = cut.Find("button[aria-pressed]");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(toggle.GetAttribute("aria-pressed"), Is.EqualTo("false"));
            Assert.That(cut.FindAll("pre"), Is.Empty, "modo View não mostra fonte crua");
            Assert.That(cut.Find("strong"), Is.Not.Null, "modo View renderiza markdown");
        }

        toggle.Click();

        var pre = cut.WaitForElement("pre");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pre.TextContent, Does.Contain("**negrito**"),
                    "modo Source mostra o markdown original, não o HTML");
            Assert.That(toggle.GetAttribute("aria-pressed"), Is.EqualTo("true"));
        }
    }

    [Test]
    public void Source_Toggle_RestauraRenderizacao()
    {
        using var ctx = Setup();
        var cut = Render(ctx, Assistant("**negrito**"));
        var toggle = cut.Find("button[aria-pressed]");

        toggle.Click();
        Assert.That(cut.FindAll("pre"), Has.Count.EqualTo(1));
        toggle.Click();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.FindAll("pre"), Is.Empty);
            Assert.That(cut.Find("strong"), Is.Not.Null);
        }
    }

    [Test]
    public void Copy_EnviaMarkdownCruParaClipboard()
    {
        using var ctx = Setup();
        const string md = "**negrito** com `code`";
        var cut = Render(ctx, Assistant(md));

        cut.FindAll("button")
            .First(b => b.GetAttribute("aria-pressed") is null)
            .Click();

        var invoke = ctx.JSInterop.VerifyInvoke("openwebui.copyText");
        Assert.That(invoke.Arguments[0], Is.EqualTo(md),
            "copiar envia o markdown cru (DisplayContent), nunca o HTML renderizado");
    }

    // ---- SPEC-20261019-codeblock-toolbar ----

    [Test]
    public void CodeBlocks_AssistenteContent_DisparaEnhance()
    {
        using var ctx = Setup();
        var cut = Render(ctx, Assistant("```bash\nls -la\n```"));

        cut.WaitForAssertion(() =>
        {
            var invoke = ctx.JSInterop.VerifyInvoke("openwebui.codeBlocks.enhance");
            Assert.That(invoke.Arguments, Has.Count.EqualTo(2),
                "enhance recebe o contentRef e o objeto de opções (run + labels)");
        });
    }

    [Test]
    public void CodeBlocks_UserMessage_NaoDisparaEnhance()
    {
        using var ctx = Setup();
        Render(ctx, new ChatMessageModel("m1", "user", "```bash\nls\n```", null, 0));

        Assert.That(
            ctx.JSInterop.Invocations.Where(
                i => i.Identifier == "openwebui.codeBlocks.enhance"),
            Is.Empty, "bolha de usuário não executa enhance JS da toolbar de código");
    }

    // ---- SPEC-20261114-user-message-markdown ----

    [Test]
    public void UserMessage_RenderizaMarkdownComProseESanitizacao()
    {
        // # Covers RF-001, RF-002, RF-006, AC-01, AC-05, AC-06
        using var ctx = Setup();
        var cut = Render(ctx, User("**negrito** e *italico* <script>alert('xss')</script>"));

        var content = cut.Find("div.prose");
        Assert.That(content.InnerHtml, Does.Contain("<strong>negrito</strong>"));
        Assert.That(content.InnerHtml, Does.Contain("<em>italico</em>"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(content.InnerHtml, Does.Not.Contain("<script"));
            Assert.That(content.GetAttribute("class"), Does.Contain("rounded-3xl"));
        }

        Assert.That(content.GetAttribute("class"), Does.Contain("bg-gray-100"));
    }

    [Test]
    public void UserMessage_RenderizaBlocoDeCodigoEListas()
    {
        // # Covers RF-001, AC-02, AC-04
        using var ctx = Setup();
        var cut = Render(ctx, User("```python\nprint('ola')\n```\n\n- item A\n- item B"));

        var content = cut.Find("div.prose");
        Assert.That(content.InnerHtml, Does.Contain("<code"));
        Assert.That(content.InnerHtml, Does.Contain("language-python"));
        Assert.That(content.InnerHtml, Does.Contain("<ul>"));
        Assert.That(content.InnerHtml, Does.Contain("<li>item A</li>"));
    }

    [Test]
    public void UserMessage_RenderizaLinkSeguro()
    {
        // # Covers RF-001, RF-006, AC-03
        using var ctx = Setup();
        var cut = Render(ctx, User("[Link](https://example.com)"));

        var link = cut.Find("a");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(link.GetAttribute("href"), Is.EqualTo("https://example.com"));
            Assert.That(link.GetAttribute("target"), Is.EqualTo("_blank"));
            Assert.That(link.GetAttribute("rel"), Does.Contain("noopener"));
        }
    }

    [Test]
    public void UserMessage_ToggleViewSource_AlternaEntreRawEMarkdown()
    {
        // # Covers RF-004, AC-07
        using var ctx = Setup();
        var cut = Render(ctx, User("**mensagem do usuario**"));
        using (Assert.EnterMultipleScope())
        {

            // Inicialmente renderizado
            Assert.That(cut.FindAll("strong"), Has.Count.EqualTo(1));
            Assert.That(cut.FindAll("pre"), Is.Empty);
        }

        // Clica no toggle ViewSource
        var toggle = cut.Find("button[aria-pressed]");
        toggle.Click();

        // Agora exibe o fonte cru
        Assert.That(cut.FindAll("strong"), Is.Empty);
        var pre = cut.Find("pre");
        Assert.That(pre.TextContent, Does.Contain("**mensagem do usuario**"));

        // Clica novamente para restaurar
        toggle = cut.Find("button[aria-pressed]");
        toggle.Click();
        Assert.That(cut.FindAll("strong"), Has.Count.EqualTo(1));
    }

    [Test]
    public void UserMessage_Copy_EnviaMarkdownCruParaClipboard()
    {
        // # Covers RF-001, AC-07
        using var ctx = Setup();
        const string md = "**texto do usuario** com `codigo`";
        var cut = Render(ctx, User(md));

        // Botão copiar (primeiro botão sem aria-pressed)
        cut.FindAll("button")
            .First(b => b.GetAttribute("aria-pressed") is null)
            .Click();

        var invoke = ctx.JSInterop.VerifyInvoke("openwebui.copyText");
        Assert.That(invoke.Arguments[0], Is.EqualTo(md));
    }
}
