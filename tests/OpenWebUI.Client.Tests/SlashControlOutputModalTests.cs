using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using OpenWebUI.Client.Components;
using OpenWebUI.Client.Services;

namespace OpenWebUI.Client.Tests;

/// <summary>Modal efêmero do slash control-plane: markdown sanitizado,
/// acessível e fechável.</summary>
[TestFixture]
public sealed class SlashControlOutputModalTests
{
    private static BunitContext Setup()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(new HttpClientHandler())
        {
            BaseAddress = new Uri("http://localhost/"),
        };
        ctx.Services.AddSingleton(new LocalizationService(http, ctx.JSInterop.JSRuntime));
        return ctx;
    }

    [Test]
    public void Modal_RenderizaMarkdownSanitizado()
    {
        using var ctx = Setup();
        var cut = ctx.Render<SlashControlOutputModal>(p => p
            .Add(c => c.Title, "/help")
            .Add(c => c.Markdown, "## Estado\n\n<script>alert(1)</script>\n\n- **Modelo:** teste"));

        Assert.Multiple(() =>
        {
            Assert.That(cut.Markup, Does.Contain("<h2"));
            Assert.That(cut.Markup, Does.Contain("Modelo"));
            Assert.That(cut.Markup, Does.Not.Contain("<script>"));
            Assert.That(cut.Markup, Does.Contain("role=\"dialog\""));
        });
    }

    [Test]
    public void Modal_BotaoFecharDisparaCallback()
    {
        using var ctx = Setup();
        var closed = false;
        var cut = ctx.Render<SlashControlOutputModal>(p => p
            .Add(c => c.Title, "/usage")
            .Add(c => c.Markdown, "ok")
            .Add(c => c.OnClose, () => closed = true));

        cut.Find("button[aria-label='chat.close_preview']").Click();
        Assert.That(closed, Is.True);
    }
    [Test]
    public void Modal_InjecaoDeImagemMarkdown_NaoCarregaRecursoExterno()
    {
        using var ctx = Setup();
        var cut = ctx.Render<SlashControlOutputModal>(p => p
            .Add(c => c.Title, "/hooks")
            .Add(c => c.Markdown, "` `![track](https://attacker.example/pixel)` `"));

        Assert.Multiple(() =>
        {
            Assert.That(cut.Markup, Does.Not.Contain("<img"));
        });
    }

}
