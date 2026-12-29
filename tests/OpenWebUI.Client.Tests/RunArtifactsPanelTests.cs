using System.Net;
using System.Text;
using System.Text.Json;
using AngleSharp.Dom;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using OpenWebUI.Client.Components;
using OpenWebUI.Client.Services;

namespace OpenWebUI.Client.Tests;

/// <summary>Testes básicos da UI do artifact review loop.</summary>
[TestFixture]
public sealed class RunArtifactsPanelTests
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

    private static object ListPayload() => new[]
    {
        new
        {
            id = "a1", chatId = "c1", runId = "r1", type = "plan",
            title = "Plano de teste", status = "in_review", version = 2,
            contentRef = "plans/teste.md", summary = "Resumo do plano",
            metadataJson = "{}", createdAt = 1L, updatedAt = 2L, commentCount = 1,
        },
    };

    private static object DetailPayload() => new
    {
        id = "a1", chatId = "c1", runId = "r1", type = "plan",
        title = "Plano de teste", status = "in_review", version = 2,
        contentRef = "plans/teste.md", content = "# Plano\n\nPasso seguro",
        contentTruncated = false, summary = "Resumo do plano", metadataJson = "{}",
        reviewedByUserId = (string?)null, reviewedAt = (long?)null,
        createdAt = 1L, updatedAt = 2L,
        comments = new[]
        {
            new { id = "cm1", userId = "u1", content = "verificar risco", status = (string?)null, createdAt = 2L },
        },
    };

    private static BunitContext Setup(Func<HttpRequestMessage, HttpResponseMessage> route)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(new FakeHandler(route)) { BaseAddress = new Uri("http://localhost/") };
        var l10n = new LocalizationService(http, ctx.JSInterop.JSRuntime);
        var auth = new AuthService(http, new BrowserStorage(ctx.JSInterop.JSRuntime), l10n);
        ctx.Services.AddSingleton(new ApiService(http, auth));
        ctx.Services.AddSingleton(l10n);
        return ctx;
    }

    [Test]
    public void Painel_ListaArtifacts_ExpandePreviewComentariosEAcoes()
    {
        using var ctx = Setup(req => req.RequestUri!.AbsolutePath switch
        {
            "/api/v1/chats/c1/artifacts" => Json(ListPayload()),
            "/api/v1/artifacts/a1" => Json(DetailPayload()),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var cut = ctx.Render<RunArtifactsPanel>(p => p
            .Add(c => c.ChatId, "c1").Add(c => c.RunId, "r1"));

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Plano de teste"));
            Assert.That(cut.Markup, Does.Contain("v2"));
        }, TimeSpan.FromSeconds(5));

        cut.Find("button[aria-expanded]").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Passo seguro"));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cut.Markup, Does.Contain("verificar risco"));
                Assert.That(cut.FindAll("[data-testid='artifact-approve']"), Has.Count.EqualTo(1));
                Assert.That(cut.FindAll("[data-testid='artifact-reject']"), Has.Count.EqualTo(1));
            }
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public void Aprovar_PostarStatusComComentario()
    {
        string? body = null;
        using var ctx = Setup(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Post && path == "/api/v1/artifacts/a1/status")
            {
                body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return Json(new { id = "a1", status = "approved", reviewedAt = 3L });
            }
            return path switch
            {
                "/api/v1/chats/c1/artifacts" => Json(ListPayload()),
                "/api/v1/artifacts/a1" => Json(DetailPayload()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        });
        var cut = ctx.Render<RunArtifactsPanel>(p => p
            .Add(c => c.ChatId, "c1").Add(c => c.RunId, "r1"));
        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("Plano de teste")),
            TimeSpan.FromSeconds(5));
        cut.Find("button[aria-expanded]").Click();
        cut.WaitForAssertion(() => Assert.That(cut.FindAll("textarea"), Has.Count.EqualTo(1)),
            TimeSpan.FromSeconds(5));

        cut.Find("textarea").Change("ok para seguir");
        cut.Find("[data-testid='artifact-approve']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.That(body, Is.Not.Null);
            Assert.That(body, Does.Contain("approved"));
            Assert.That(body, Does.Contain("ok para seguir"));
        }, TimeSpan.FromSeconds(5));
    }
}
