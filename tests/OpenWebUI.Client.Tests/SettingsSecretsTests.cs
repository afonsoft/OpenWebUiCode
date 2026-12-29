using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Client.Components;
using OpenWebUI.Client.Services;

namespace OpenWebUI.Client.Tests;

/// <summary>SPEC-20261218-agent-secret-scopes RF-004: inventário de scopes em Settings.</summary>
[TestFixture]
public sealed class SettingsSecretsTests
{
    private static readonly JsonSerializerOptions CachedJsonSerializerOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly string[] ExpectedEvalScope = ["eval"];
    private static readonly string[] ExpectedEvalShellScopes = ["eval", "shell"];

    private sealed class TestNav : NavigationManager
    {
        public TestNav() => Initialize("http://localhost/", "http://localhost/");
    }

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

    private static BunitContext Setup(out List<string> secretPuts)
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var puts = new List<string>();
        var entries = new List<object>
        {
            new
            {
                name = "EVAL_ONLY",
                source = "user",
                createdAt = 1,
                updatedAt = 2,
                scopes = ExpectedEvalScope,
            },
        };

        var http = new HttpClient(new FakeHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get && path == "/api/v1/secrets")
            {
                return Json(entries);
            }
            if (req.Method == HttpMethod.Put && path.StartsWith("/api/v1/secrets/", StringComparison.Ordinal))
            {
                var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                puts.Add(body);
                using var doc = JsonDocument.Parse(body);
                var scopes = doc.RootElement.TryGetProperty("scopes", out var ss)
                    ? ss.EnumerateArray().Select(x => x.GetString()).ToArray()
                    : ["shell", "terminal", "eval", "scm"];
                entries.Add(new
                {
                    name = "NEW_TOKEN",
                    source = "user",
                    createdAt = 3,
                    updatedAt = 3,
                    scopes,
                });
                return Json(new { name = "NEW_TOKEN" });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }))
        { BaseAddress = new Uri("http://localhost/") };

        secretPuts = puts;
        ctx.Services.AddSingleton(http);
        var localization = new LocalizationService(http, ctx.JSInterop.JSRuntime);
        var auth = new AuthService(http, new BrowserStorage(ctx.JSInterop.JSRuntime), localization);
        var api = new ApiService(http, auth);
        var toast = new ToastService();
        var realtime = new RealtimeService();
        var nav = new TestNav();
        ctx.Services.AddSingleton(localization);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(api);
        ctx.Services.AddSingleton(new ThemeService(ctx.JSInterop.JSRuntime,
            new BrowserStorage(ctx.JSInterop.JSRuntime)));
        ctx.Services.AddSingleton(new ChatNotificationsService(
            realtime, nav, ctx.JSInterop.JSRuntime, api, auth, toast));
        return ctx;
    }

    private static IRenderedComponent<SettingsModal> OpenIntegrationsTab(BunitContext ctx)
    {
        var cut = ctx.Render<SettingsModal>(p => p.Add(c => c.IsOpen, true));
        var tab = cut.FindAll("button.modal-tab")
            .Single(b => b.TextContent.Contains("settings.integrations"));
        tab.Click();
        return cut;
    }

    [Test]
    public void IntegrationsTab_SecretScopes_AparecemNoInventario()
    {
        using var ctx = Setup(out _);
        var cut = OpenIntegrationsTab(ctx);

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("EVAL_ONLY")));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.Markup, Does.Contain("settings.secret_scopes"));
            Assert.That(cut.Markup, Does.Contain("eval"));
        }
    }

    [Test]
    public void IntegrationsTab_AddSecret_ComScopesCsv_EnviadosNoPut()
    {
        using var ctx = Setup(out var puts);
        var cut = OpenIntegrationsTab(ctx);
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("EVAL_ONLY")));

        cut.Find("#secret-name").Change("NEW_TOKEN");
        cut.Find("#secret-value").Change("write-only-value");
        cut.Find("#secret-scopes").Change("eval, shell");
        cut.Find("#secret-add").Click();

        cut.WaitForAssertion(() => Assert.That(puts, Has.Count.EqualTo(1)));
        using var doc = JsonDocument.Parse(puts[0]);
        var scopes = doc.RootElement.GetProperty("scopes")
            .EnumerateArray().Select(x => x.GetString()).ToArray();
        var secretValue = doc.RootElement.GetProperty("value").GetString();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(scopes, Is.EqualTo(ExpectedEvalShellScopes));
            Assert.That(secretValue, Is.EqualTo("write-only-value"));
        }
    }

    [Test]
    public void IntegrationsTab_AddSecret_ComServerScope_NaoChamaApi()
    {
        using var ctx = Setup(out var puts);
        var cut = OpenIntegrationsTab(ctx);
        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("EVAL_ONLY")));

        cut.Find("#secret-name").Change("NEW_TOKEN");
        cut.Find("#secret-value").Change("write-only-value");
        cut.Find("#secret-scopes").Change("server, shell");
        cut.Find("#secret-add").Click();

        cut.WaitForAssertion(() =>
            Assert.That(cut.Markup, Does.Contain("settings.secret_server_scope_reserved")));
        Assert.That(puts, Is.Empty);
    }
}
