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
/// SPEC-20261104-session-insights-v2 RF-004: painel de insights no chat —
/// chip de tamanho, categoria, issues/timeline e botão gerar análise.
/// </summary>
[TestFixture]
public sealed class InsightsPanelTests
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

    private static object InsightPayload(string size = "XL") => new
    {
        sizeClass = size,
        category = "bugfix",
        metrics = new { tokensIn = 400000L, tokensOut = 400000L, costUsd = 0.5, runs = 3, userMessages = 5 },
        issues = new object[]
        {
            new { label = "run_failed", impact = "high", description = "3 runs com erro", count = 3 },
        },
        timeline = new object[]
        {
            new { at = 1L, kind = "error", title = "tool falhou: boom", @ref = "r1" },
        },
        analysis = (object?)null,
    };

    private static BunitContext Setup(
        Func<HttpRequestMessage, HttpResponseMessage> route)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(new FakeHandler(route)) { BaseAddress = new Uri("http://localhost/") };
        ctx.Services.AddSingleton(http);
        var l10n = new LocalizationService(http, ctx.JSInterop.JSRuntime);
        var auth = new AuthService(http, new BrowserStorage(ctx.JSInterop.JSRuntime), l10n);
        ctx.Services.AddSingleton(new ApiService(http, auth));
        ctx.Services.AddSingleton(l10n);
        return ctx;
    }

    [Test]
    public void Panel_XlChat_ChipAlertaEErrosNaTimeline()
    {
        using var ctx = Setup(req => Json(InsightPayload()));
        var cut = ctx.Render<InsightsPanel>(p => p.Add(c => c.ChatId, "c1"));

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("XL"));
            Assert.That(cut.Markup, Does.Contain("bugfix"));
            Assert.That(cut.Markup, Does.Contain("insights.unhealthy"));
            Assert.That(cut.Markup, Does.Contain("tool falhou"));
            Assert.That(cut.Markup, Does.Contain("run_failed"));
        }, TimeSpan.FromSeconds(5));
    }

    private static readonly string[] stringArray = new[] { "retry" };

    [Test]
    public void Panel_Gerar_ChamadaPostEExibeAnalise()
    {
        var calls = new List<string>();
        using var ctx = Setup(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Post)
            {
                calls.Add(path);
                return Json(new
                {
                    sizeClass = "M", category = "feature",
                    metrics = new { tokensIn = 1L, tokensOut = 1L, costUsd = 0, runs = 1, userMessages = 1 },
                    issues = Array.Empty<object>(), timeline = Array.Empty<object>(),
                    analysis = new
                    {
                        summary = "resumo da análise",
                        issues = stringArray,
                        improvedPrompt = "prompt melhor",
                        changes = Array.Empty<object>(),
                        actionItems = new[] { new { kind = "skill", text = "criar skill" } },
                        knowledgeUsed = Array.Empty<string>(),
                        modelId = "adm-a", generatedAt = 1L,
                    },
                });
            }
            return Json(InsightPayload("M"));
        });
        var cut = ctx.Render<InsightsPanel>(p => p.Add(c => c.ChatId, "c1"));

        cut.WaitForElement("button.msg-action", TimeSpan.FromSeconds(5)).Click();
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("resumo da análise"));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cut.Markup, Does.Contain("prompt melhor"));
                Assert.That(calls, Has.Some.Contains("/insights/generate"));
            }
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public void Panel_ApplyKnowledge_MarcaApplied()
    {
        var posts = new List<string>();
        using var ctx = Setup(req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.EndsWith("/apply"))
            {
                posts.Add(req.Content!.ReadAsStringAsync().Result);
                return Json(new { applied = new[] { new { kind = "knowledge", refId = "n1", title = "use pino v2" } }, skipped = Array.Empty<object>() });
            }
            return Json(new
            {
                sizeClass = "M", category = "feature",
                metrics = new { tokensIn = 1L, tokensOut = 1L, costUsd = 0, runs = 1, userMessages = 1 },
                issues = Array.Empty<object>(), timeline = Array.Empty<object>(),
                analysis = new
                {
                    summary = "s", issues = Array.Empty<string>(), improvedPrompt = (string?)null,
                    changes = Array.Empty<object>(),
                    actionItems = new[] { new { kind = "knowledge", text = "use pino v2" } },
                    knowledgeUsed = Array.Empty<string>(), modelId = "m", generatedAt = 1L,
                },
            });
        });
        var cut = ctx.Render<InsightsPanel>(p => p.Add(c => c.ChatId, "c1"));

        var btn = cut.WaitForElement("button.msg-action:not([disabled])", TimeSpan.FromSeconds(5));
        btn.Click();

        cut.WaitForAssertion(() =>
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cut.Markup, Does.Contain("insights.applied"));
                Assert.That(posts, Has.Count.EqualTo(1));
            }
        }, TimeSpan.FromSeconds(5));
    }


    [Test]
    public void Panel_TaskHistory_ExibeProgressoPorRun()
    {
        using var ctx = Setup(_ => Json(InsightPayload("M")));
        var history = new List<ChatTaskListEntry>
        {
            new("run-1", "c1", "corrigir bug", "completed", "m", 1,
            [
                new RunTaskItem("1", "ler código", "completed"),
                new RunTaskItem("2", "rodar testes", "completed"),
            ]),
            new("run-2", "c1", "revisar PR", "running", "m", 2,
            [
                new RunTaskItem("3", "abrir diff", "completed"),
                new RunTaskItem("4", "comentar", "pending"),
            ]),
        };
        var cut = ctx.Render<InsightsPanel>(p => p
            .Add(c => c.ChatId, "c1")
            .Add(c => c.TaskHistory, history));

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("insight-task-stats"));
            Assert.That(cut.Markup, Does.Contain("corrigir bug"));
            Assert.That(cut.Markup, Does.Contain("2/2"));
            Assert.That(cut.Markup, Does.Contain("revisar PR"));
            Assert.That(cut.Markup, Does.Contain("1/2"));
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public void Panel_SkillItem_MostraBotaoEditar()
    {
        using var ctx = Setup(_ => Json(new
        {
            sizeClass = "M", category = "feature",
            metrics = new { tokensIn = 1L, tokensOut = 1L, costUsd = 0, runs = 1, userMessages = 1 },
            issues = Array.Empty<object>(), timeline = Array.Empty<object>(),
            analysis = new
            {
                summary = "s", issues = Array.Empty<string>(), improvedPrompt = (string?)null,
                changes = Array.Empty<object>(),
                actionItems = new[] { new { kind = "skill", text = "crie skill" } },
                knowledgeUsed = Array.Empty<string>(), modelId = "m", generatedAt = 1L,
            },
        }));
        var cut = ctx.Render<InsightsPanel>(p => p.Add(c => c.ChatId, "c1"));

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("insights.edit_skill")), TimeSpan.FromSeconds(5));
    }

    [Test]
    public void Panel_SemChat_NaoCarrega()
    {
        var called = false;
        using var ctx = Setup(_ =>
        {
            called = true;
            return Json(InsightPayload());
        });
        ctx.Render<InsightsPanel>(p => p.Add(c => c.ChatId, (string?)null));
        Assert.That(called, Is.False);
    }
}
