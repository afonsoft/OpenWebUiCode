using System.Net;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using OpenWebUI.Client.Components;
using OpenWebUI.Client.Services;

namespace OpenWebUI.Client.Tests;

/// <summary>
/// Eval-builder security: operações com gasto cobrável pedem decisão
/// explícita por execução e não expõem grants de remember/always-allow.
/// </summary>
[TestFixture]
public sealed class PermissionPromptCardTests
{
    private static BunitContext Setup()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(new HttpClientHandler())
        {
            BaseAddress = new Uri("http://localhost/"),
        };
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(new LocalizationService(http, ctx.JSInterop.JSRuntime));
        return ctx;
    }

    [Test]
    public void SemRemember_NaoExibeGrantsDeAprovacao()
    {
        using var ctx = Setup();
        var cut = ctx.Render<PermissionPromptCard>(p => p
            .Add(x => x.ToolName, "builtin:eval_harness")
            .Add(x => x.Kind, "builtin")
            .Add(x => x.ArgsPreview, "eval create_run")
            .Add(x => x.CanRemember, false));

        Assert.That(cut.FindAll("input[type='checkbox']"), Is.Empty);
    }

    [Test]
    public void ComRemember_MantemGrantsComunsDeAprovacao()
    {
        using var ctx = Setup();
        var cut = ctx.Render<PermissionPromptCard>(p => p
            .Add(x => x.ToolName, "builtin:file_write")
            .Add(x => x.Kind, "builtin")
            .Add(x => x.ArgsPreview, "path=x")
            .Add(x => x.CanRemember, true));

        Assert.That(cut.FindAll("input[type='checkbox']"), Has.Count.EqualTo(2));
    }
}
