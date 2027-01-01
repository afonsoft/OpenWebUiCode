using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Client.Components;
using OpenWebUI.Client.Services;

namespace OpenWebUI.Client.Tests;

/// <summary>
/// SPEC-20261229-fusion-dynamic-routing (J1): chips da timeline de
/// decisões do roteador — switch/hold/advice com metadados estruturais,
/// forward-compatible com ações desconhecidas.
/// </summary>
[TestFixture]
public sealed class FusionRoutingStripTests
{
    private static readonly System.Collections.Concurrent.ConcurrentBag<HttpClient> Clients = new();

    [TearDown]
    public void TearDown()
    {
        while (Clients.TryTake(out var client))
        {
            client.Dispose();
        }
    }

    private static BunitContext Setup()
    {
        var ownedCtx = new BunitContext();
        ownedCtx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        Clients.Add(http);
        ownedCtx.Services.AddSingleton(http);
        ownedCtx.Services.AddSingleton(
            new LocalizationService(http, ownedCtx.JSInterop.JSRuntime));
        return ownedCtx;
    }

    [Test]
    public void Strip_SemDecisoes_NaoRenderizaNada()
    {
        using var ctx = Setup();
        var cut = ctx.Render<FusionRoutingStrip>(p => p
            .Add(c => c.Decisions, []));
        Assert.That(cut.Markup.Trim(), Is.Empty);
    }

    [Test]
    public void Strip_Switch_MostraTransicaoDeLeafs()
    {
        using var ctx = Setup();
        var cut = ctx.Render<FusionRoutingStrip>(p => p
            .Add(c => c.Decisions,
            [
                new RunRoutingDecisionEvent("SwitchCandidate",
                    Candidate: "anthropic/claude-sonnet-4#high",
                    NextCandidate: "openai/gpt-5",
                    NextCandidateRole: "leader", Mode: "Balanced", Round: 7),
            ]));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.Markup, Does.Contain("#high"),
                "variante exata preservada mesmo com truncamento (RF-008)");
            Assert.That(cut.Markup, Does.Contain("gpt-5"));
            Assert.That(cut.Markup, Does.Contain("→"));
            Assert.That(cut.Markup, Does.Contain(">L<"),
                "role do destino vira badge curto");
        }
    }

    [Test]
    public void Strip_HoldEMetaNoTitulo()
    {
        using var ctx = Setup();
        var cut = ctx.Render<FusionRoutingStrip>(p => p
            .Add(c => c.Decisions,
            [
                new RunRoutingDecisionEvent("Hold",
                    Mode: "Quality", Round: 3,
                    ReasonCodes: ["capability_gap"]),
            ]));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.Markup, Does.Contain("capability_gap"),
                "reason codes vão ao tooltip estrutural");
        }
    }

    [Test]
    public void Strip_AcaoDesconhecida_RenderizaGenericoSemQuebrar()
    {
        using var ctx = Setup();
        var cut = ctx.Render<FusionRoutingStrip>(p => p
            .Add(c => c.Decisions,
            [
                new RunRoutingDecisionEvent("FutureRouterAction"),
            ]));
        Assert.That(cut.Markup, Does.Contain("FutureRouterAction"));
    }

    [Test]
    public void Strip_DelegationAdvice_RenderizaChipProprio()
    {
        using var ctx = Setup();
        var cut = ctx.Render<FusionRoutingStrip>(p => p
            .Add(c => c.Decisions,
            [
                new RunRoutingDecisionEvent("delegation_advice", Round: 5),
            ]));
        Assert.That(cut.Markup, Does.Contain("chat.fusion.advice"));
    }
}
