using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Client.Components;
using OpenWebUI.Client.Services;

namespace OpenWebUI.Client.Tests;

/// <summary>
/// SPEC-20261218-slash-control-plane RF-002/RF-003: comandos de controle
/// reconhecidos abrem output efêmero e nunca criam mensagem/run.
/// </summary>
[TestFixture]
public sealed class ChatSlashControlTests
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

    private static HttpResponseMessage EmptyOk() => new(HttpStatusCode.OK)
    {
        Content = new StringContent(string.Empty, Encoding.UTF8, "application/json"),
    };

    private static object Chat(object[]? messages = null) => new
    {
        id = "c1", title = "Chat de teste", models = new[] { "gpt-test" },
        messages = messages ?? Array.Empty<object>(), pinned = false, archived = false,
        tags = Array.Empty<string>(), folderId = (string?)null, shareId = (string?)null,
        toolIds = Array.Empty<string>(), createdAt = 1L, updatedAt = 1L,
        approvalPreset = "smart", mode = "build", parentChatId = (string?)null,
        parentTitle = (string?)null, advisorEnabled = false,
        activeLeafId = (string?)null, branchCount = 0, messagesHasMore = false,
    };

    private static HttpResponseMessage Route(
        HttpRequestMessage req, List<string> messagePosts,
        object[]? chatMessages = null, List<string>? completionPayloads = null,
        bool completionFails = false, List<string>? messagePayloads = null,
        bool promptQualityTranslations = false)
    {
        var path = req.RequestUri?.AbsolutePath ?? "";
        if (promptQualityTranslations && path == "/i18n/locales.json")
        {
            return Json(new { locales = new[] { new { code = "pt-BR", name = "Português" } } });
        }
        if (promptQualityTranslations && path is "/i18n/pt-BR.json" or "/i18n/en-US.json")
        {
            return Json(new Dictionary<string, string>
            {
                ["chat.prompt_quality_template"] = "Objetivo: {{goal}}\nArquivos/componentes:\nReferência/erro:\nValidação:\nRestrições/não fazer:\nEntregável:",
            });
        }
        if (req.Method == HttpMethod.Post && path == "/api/v1/chats/c1/messages")
        {
            messagePosts.Add(path);
            messagePayloads?.Add(
                req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return Json(new { id = "run-unexpected" });
        }
        if (req.Method == HttpMethod.Post && path == "/api/chat/completions")
        {
            completionPayloads?.Add(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            if (completionFails)
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json"),
                };
            }
            var chunk = JsonSerializer.Serialize(new
            {
                choices = new[] { new { delta = new { content = "resposta efêmera" } } },
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"data: {chunk}\n\n", Encoding.UTF8, "text/event-stream"),
            };
        }
        if (path == "/api/v1/chats/c1") return Json(Chat(chatMessages));
        if (path == "/api/v1/chats/c1/workspace-repo")
            return Json(new { binding = (object?)null, source = "none" });
        if (path == "/api/v1/chats/c1/runs/active") return EmptyOk();
        if (path == "/api/v1/usage/chats/c1")
        {
            return Json(new
            {
                chatId = "c1",
                totals = new { runs = 1, promptTokens = 1000, completionTokens = 500, reasoningTokens = 40, costUsd = 0.123 },
                models = new[]
                {
                    new { modelId = "gpt-test", runs = 1, promptTokens = 1000, completionTokens = 500, reasoningTokens = 40, tokens = 1540, costUsd = 0.123 },
                },
                runs = Array.Empty<object>(),
            });
        }
        if (path == "/api/v1/usage/me")
        {
            return Json(new
            {
                month = "2026-12", promptTokens = 5000, completionTokens = 2000,
                costUsd = 1.5, runs = 9, cap = new { usdPerMonth = 10.0, usedPct = 15.0 },
            });
        }
        if (path == "/api/v1/permissions/rules")
        {
            return Json(new[]
            {
                new { id = "r1", action = "tool", resource = "shell_exec", effect = "ask", position = 1, createdAt = 1L },
            });
        }
        if (path == "/api/v1/permissions/approvals")
        {
            return Json(new[]
            {
                new { id = "a1", workdir = "/repo", tool = "shell_exec", argPattern = "dotnet test*", decision = "allow", createdAt = 1L },
            });
        }
        if (path == "/api/v1/permissions/prompt-suggestions")
        {
            return Json(new
            {
                days = 30,
                inspectedDecisions = 12,
                suggestions = new[]
                {
                    new
                    {
                        action = "edit", resource = "file_write:write:src/**", effect = "allow",
                        tool = "file_write", argPattern = "write:src/**", approvalCount = 4,
                        distinctWorkdirs = 1, firstSeenAt = 1000L, lastSeenAt = 2000L,
                    },
                },
            });
        }
        if (path == "/api/v1/workspace/repo/hooks")
        {
            return Json(new[]
            {
                new
                {
                    @event = "PreToolUse", matcher = "shell", type = "command", command = "./check.sh",
                    timeoutSeconds = 60, source = ".openwebui/hooks.json", trustHash = "abcdef1234567890",
                    trusted = true, trustScope = "repo:test/repo", userConfig = false,
                },
            });
        }
        if (path == "/api/v1/chats/c1/task-lists")
        {
            return Json(new[]
            {
                new
                {
                    runId = "r1", chatId = "c1", chatTitle = "Chat de teste", runStatus = "completed", model = "gpt-test", createdAt = 1L,
                    items = new[] { new { id = "t1", content = "Implementar fatia", status = "completed" } },
                },
            });
        }
        if (path == "/api/v1/chats/c1/runs")
        {
            return Json(new[]
            {
                new
                {
                    id = "r1", chatId = "c1", status = "completed", model = "gpt-test",
                    partialContent = (string?)null, error = (string?)null, createdAt = 1L,
                    startedAt = 1L, completedAt = 2L, parentRunId = (string?)null,
                },
            });
        }
        if (path == "/api/v1/chats/c1/runs/r1/diff")
        {
            return Json(new
            {
                git = true, branch = "feature/x", added = 12, removed = 3,
                files = new[] { new { path = "src/a.cs", added = 10, removed = 2, status = "M", oldPath = (string?)null } },
                diff = "diff --git grande", diffTruncated = true, worktree = false, gitWrite = false,
                baseRef = "origin/main", baseSha = "abc",
            });
        }
        if (path == "/api/v1/workspace/repo/checkpoints")
        {
            return Json(new[]
            {
                new { hash = "abcdef", turn = 2, createdAt = 1800000000L },
            });
        }
        if (path == "/api/v1/workspace/repo/commands")
        {
            var semChatId = string.IsNullOrEmpty(req.RequestUri?.Query);
            var items = new List<object>
            {
                new
                {
                    name = "verify", description = "chat.cmd_pack_verify", agent = (string?)null,
                    model = (string?)null, subtask = false, source = "command",
                    path = "builtin:commands/verify.md", scope = "builtin",
                },
            };
            if (semChatId)
            {
                items.Add(new
                {
                    name = "global-leak", description = "projeto do binding global", agent = (string?)null,
                    model = (string?)null, subtask = false, source = "command",
                    path = ".claude/commands/global-leak.md", scope = "project",
                });
            }
            return Json(items);
        }
        if (path.Contains("/tree")) return Json(new { path = "", entries = Array.Empty<object>(), nextCursor = default(string), truncated = false });
        if (path.Contains("/prompts") || path.Contains("/tools") || path.Contains("/jobs")
            || path.Contains("/mcps") || path.Contains("/skills")
            || path.Contains("/references") || path.Contains("/checkpoints"))
        {
            return Json(Array.Empty<object>());
        }
        if (path.EndsWith("/api/models")) return Json(new { data = Array.Empty<object>() });
        if (path.EndsWith("/models/")) return Json(Array.Empty<object>());
        return Json(new { });
    }

    private static BunitContext Setup(
        out List<string> messagePosts,
        object[]? chatMessages = null,
        List<string>? completionPayloads = null,
        bool completionFails = false,
        List<string>? messagePayloads = null,
        bool promptQualityTranslations = false) =>
        Setup(out messagePosts, out _, chatMessages, completionPayloads,
            completionFails, messagePayloads, promptQualityTranslations);

    private static BunitContext Setup(
        out List<string> messagePosts,
        out LocalizationService localization,
        object[]? chatMessages = null,
        List<string>? completionPayloads = null,
        bool completionFails = false,
        List<string>? messagePayloads = null,
        bool promptQualityTranslations = false)
    {
        var posts = new List<string>();
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient(new FakeHandler(
            req => Route(req, posts, chatMessages, completionPayloads,
                completionFails, messagePayloads, promptQualityTranslations)))
        {
            BaseAddress = new Uri("http://localhost/"),
        };
        ctx.Services.AddSingleton(http);
        localization = new LocalizationService(http, ctx.JSInterop.JSRuntime);
        var storage = new BrowserStorage(ctx.JSInterop.JSRuntime);
        var auth = new AuthService(http, storage, localization);
        var api = new ApiService(http, auth);
        ctx.Services.AddSingleton(api);
        ctx.Services.AddSingleton(localization);
        ctx.Services.AddSingleton(auth);
        ctx.Services.AddSingleton(storage);
        ctx.Services.AddSingleton(new ChatStreamService(http, auth));
        ctx.Services.AddSingleton(new ChatListState());
        ctx.Services.AddSingleton(new RealtimeService());
        ctx.Services.AddSingleton(new DialogService());
        ctx.Services.AddSingleton(new ToastService());
        ctx.Services.AddSingleton(new IdeTestRunService(api));
        ctx.Services.AddSingleton(new AttentionInboxState(api));
        messagePosts = posts;
        return ctx;
    }

    private static bool ToolIdsAreAbsentOrNull(JsonDocument doc) =>
        !doc.RootElement.TryGetProperty("toolIds", out var toolIds)
        || toolIds.ValueKind == JsonValueKind.Null;

    [Test]
    public void HelpDigitado_AbreModalENaoCriaRun()
    {
        using var ctx = Setup(out var posts);
        var cut = ctx.Render<ChatView>(p => p.Add(c => c.ChatId, "c1"));
        var textarea = cut.Find("textarea");
        cut.WaitForAssertion(() =>
            Assert.That(textarea.GetAttribute("disabled"), Is.Null), TimeSpan.FromSeconds(5));

        textarea.Input("/help");
        textarea.KeyDown("Enter");

        cut.WaitForAssertion(() =>
        {
            var dialog = cut.Find("[role=dialog][aria-label='/help']");
            Assert.That(dialog.TextContent, Does.Contain("chat.slash_help_title"));
            Assert.That(dialog.TextContent, Does.Contain("/verify"));
            Assert.That(dialog.TextContent, Does.Contain("/ask"));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(dialog.TextContent, Does.Contain("/btw"));
                Assert.That(textarea.GetAttribute("value") ?? "", Is.EqualTo(string.Empty));
                Assert.That(posts, Is.Empty);
            }
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public void CommandPackAutocomplete_ChatNovoSemRepo_ApareceVerify()
    {
        using var ctx = Setup(out _);
        var cut = ctx.Render<ChatView>();
        var textarea = cut.Find("#chat-composer-textarea");
        cut.WaitForAssertion(() =>
            Assert.That(textarea.GetAttribute("disabled"), Is.Null), TimeSpan.FromSeconds(5));

        textarea.Input("/ver");
        cut.WaitForAssertion(() =>
        {
            var options = cut.FindAll("[role=option]");
            Assert.That(options.Select(o => o.TextContent), Has.Some.Contains("/verify"));
        }, TimeSpan.FromSeconds(5));

        textarea.Input("/g");
        cut.WaitForAssertion(() =>
        {
            var options = cut.FindAll("[role=option]");
            Assert.That(options.Select(o => o.TextContent), Has.None.Contains("global-leak"),
                "chat novo não herda commands de projeto do binding global legado");
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public void UsageDigitado_CarregaUsoENaoCriaRun()
    {
        using var ctx = Setup(out var posts);
        var cut = ctx.Render<ChatView>(p => p.Add(c => c.ChatId, "c1"));
        var textarea = cut.Find("textarea");
        cut.WaitForAssertion(() =>
            Assert.That(textarea.GetAttribute("disabled"), Is.Null), TimeSpan.FromSeconds(5));

        textarea.Input("/usage");
        textarea.KeyDown("Enter");

        cut.WaitForAssertion(() =>
        {
            var dialog = cut.Find("[role=dialog][aria-label='/usage']");
            Assert.That(dialog.InnerHtml, Does.Contain("gpt-test"));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(dialog.InnerHtml, Does.Contain("2026-12"));
                Assert.That(posts, Is.Empty);
            }
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public void ComandosReadOnly_CobremSuperficiesPrincipaisSemRun()
    {
        using var ctx = Setup(out var posts);
        var cut = ctx.Render<ChatView>(p => p.Add(c => c.ChatId, "c1"));
        var textarea = cut.Find("textarea");
        cut.WaitForAssertion(() =>
            Assert.That(textarea.GetAttribute("disabled"), Is.Null), TimeSpan.FromSeconds(5));

        var cases = new[]
        {
            ("context", "gpt-test"),
            ("model", "gpt-test"),
            ("mode", "smart"),
            ("permissions", "shell_exec"),
            ("fewer-permission-prompts", "file_write:write:src/**"),
            ("hooks", "PreToolUse"),
            ("tasks", "Implementar fatia"),
            ("diff", "feature/x"),
            ("rewind", "abcdef"),
        };
        foreach (var (command, expected) in cases)
        {
            textarea.Input("/" + command);
            textarea.KeyDown("Enter");
            cut.WaitForAssertion(() =>
            {
                var dialog = cut.Find($"[role=dialog][aria-label='/{command}']");
                Assert.That(dialog.InnerHtml, Does.Contain(expected));
            }, TimeSpan.FromSeconds(5));
            cut.Find($"[role=dialog][aria-label='/{command}']").KeyDown("Escape");
            cut.WaitForAssertion(() =>
                Assert.That(cut.FindAll($"[role=dialog][aria-label='/{command}']"), Is.Empty),
                TimeSpan.FromSeconds(3));
        }

        Assert.That(posts, Is.Empty);
    }

    [Test]
    public void FewerPermissionPromptsDigitado_NaoExigeChatPersistido()
    {
        using var ctx = Setup(out var posts);
        var cut = ctx.Render<ChatView>();
        var textarea = cut.Find("textarea");
        cut.WaitForAssertion(() =>
            Assert.That(textarea.GetAttribute("disabled"), Is.Null), TimeSpan.FromSeconds(5));

        textarea.Input("/fewer-permission");
        var option = cut.WaitForElement("[role=listbox] [role=option]", TimeSpan.FromSeconds(5));
        option.Click();

        cut.WaitForAssertion(() =>
        {
            var dialog = cut.Find("[role=dialog][aria-label='/fewer-permission-prompts']");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(dialog.InnerHtml, Does.Contain("file_write:write:src/**"));
                Assert.That(posts, Is.Empty);
            }
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public void Autocomplete_MostraComandoDeControle()
    {
        using var ctx = Setup(out _);
        var cut = ctx.Render<ChatView>(p => p.Add(c => c.ChatId, "c1"));
        var textarea = cut.Find("textarea");

        textarea.Input("/us");
        var option = cut.WaitForElement("[role=listbox] [role=option]", TimeSpan.FromSeconds(5));

        Assert.That(option.TextContent, Does.Contain("/usage"));
        Assert.That(option.TextContent, Does.Contain("control").Or.Contain("controle").Or.Contain("chat.src_control"));
    }
    [Test]
    public void SelecionarSugestaoDeControle_ExecutaSemCriarRun()
    {
        using var ctx = Setup(out var posts);
        var cut = ctx.Render<ChatView>(p => p.Add(c => c.ChatId, "c1"));
        var textarea = cut.Find("textarea");
        cut.WaitForAssertion(() =>
            Assert.That(textarea.GetAttribute("disabled"), Is.Null), TimeSpan.FromSeconds(5));

        textarea.Input("/us");
        var option = cut.WaitForElement("[role=listbox] [role=option]", TimeSpan.FromSeconds(5));
        option.Click();

        cut.WaitForAssertion(() =>
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cut.Find("[role=dialog][aria-label='/usage']").InnerHtml,
                            Does.Contain("gpt-test"));
                Assert.That(textarea.GetAttribute("value") ?? "", Is.EqualTo(string.Empty));
                Assert.That(posts, Is.Empty);
            }
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public void AskDigitado_UsaContextoLimitadoSemCriarRun()
    {
        var completions = new List<string>();
        var messages = new object[]
        {
            new { id = "m1", role = "user", content = "contexto principal", model = (string?)null, timestamp = 1L, parentId = (string?)null },
        };
        using var ctx = Setup(out var posts, messages, completions);
        var cut = ctx.Render<ChatView>(p => p.Add(c => c.ChatId, "c1"));
        var textarea = cut.Find("textarea");
        cut.WaitForAssertion(() =>
            Assert.That(textarea.GetAttribute("disabled"), Is.Null), TimeSpan.FromSeconds(5));

        textarea.Input("/ask resuma o contexto");
        textarea.KeyDown("Enter");

        cut.WaitForAssertion(() =>
        {
            var dialog = cut.Find("[role=dialog][aria-label='/ask']");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(dialog.InnerHtml, Does.Contain("resposta efêmera"));
                Assert.That(posts, Is.Empty);
                Assert.That(completions, Has.Count.EqualTo(1));
            }
        }, TimeSpan.FromSeconds(5));

        using var doc = JsonDocument.Parse(completions[0]);
        var payloadMessages = doc.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        var hasContext = payloadMessages.Any(m => m.GetProperty("content").GetString() == "contexto principal");
        var lastContent = payloadMessages.Last().GetProperty("content").GetString();
        var toolIdsAbsent = ToolIdsAreAbsentOrNull(doc);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(hasContext, Is.True);
            Assert.That(lastContent, Is.EqualTo("resuma o contexto"));
            Assert.That(toolIdsAbsent, Is.True);
        }
    }

    [Test]
    public void BtwDigitado_NaoUsaHistoricoNemCriaRun()
    {
        var completions = new List<string>();
        var messages = new object[]
        {
            new { id = "m1", role = "user", content = "contexto principal", model = (string?)null, timestamp = 1L, parentId = (string?)null },
        };
        using var ctx = Setup(out var posts, messages, completions);
        var cut = ctx.Render<ChatView>(p => p.Add(c => c.ChatId, "c1"));
        var textarea = cut.Find("textarea");
        cut.WaitForAssertion(() =>
            Assert.That(textarea.GetAttribute("disabled"), Is.Null), TimeSpan.FromSeconds(5));

        textarea.Input("/btw pergunta lateral");
        textarea.KeyDown("Enter");

        cut.WaitForAssertion(() =>
        {
            var dialog = cut.Find("[role=dialog][aria-label='/btw']");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(dialog.InnerHtml, Does.Contain("resposta efêmera"));
                Assert.That(posts, Is.Empty);
                Assert.That(completions, Has.Count.EqualTo(1));
            }
        }, TimeSpan.FromSeconds(5));

        using var doc = JsonDocument.Parse(completions[0]);
        var payloadMessages = doc.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payloadMessages, Has.Length.EqualTo(2));
            Assert.That(payloadMessages.Any(m => m.GetProperty("content").GetString() == "contexto principal"), Is.False);
            Assert.That(payloadMessages.Last().GetProperty("content").GetString(), Is.EqualTo("pergunta lateral"));
        }
    }

    [Test]
    public async Task AskSemPergunta_NaoChamaCompletionNemRun()
    {
        var completions = new List<string>();
        await using var ctx = Setup(out var posts, completionPayloads: completions);
        var cut = ctx.Render<ChatView>(p => p.Add(c => c.ChatId, "c1"));
        var textarea = cut.Find("textarea");
        await cut.WaitForAssertionAsync(() =>
            Assert.That(textarea.GetAttribute("disabled"), Is.Null), TimeSpan.FromSeconds(5));

        await textarea.InputAsync("/ask");
        await textarea.KeyDownAsync("Enter");
        await Task.Delay(200);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(completions, Is.Empty);
            Assert.That(posts, Is.Empty);
        }
    }

    [Test]
    public void Autocomplete_MostraAskEBtw()
    {
        using var ctx = Setup(out _);
        var cut = ctx.Render<ChatView>(p => p.Add(c => c.ChatId, "c1"));
        var textarea = cut.Find("textarea");

        textarea.Input("/as");
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll("[role=option]").Select(o => o.TextContent),
                Has.Some.Contains("/ask")), TimeSpan.FromSeconds(5));
        textarea.Input("/bt");
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll("[role=option]").Select(o => o.TextContent),
                Has.Some.Contains("/btw")), TimeSpan.FromSeconds(5));
    }

    [Test]
    public void AskFalhaNaCompletion_NaoDeixaModalParcialNemCriaRun()
    {
        var completions = new List<string>();
        using var ctx = Setup(out var posts, completionPayloads: completions, completionFails: true);
        var cut = ctx.Render<ChatView>(p => p.Add(c => c.ChatId, "c1"));
        var textarea = cut.Find("textarea");
        cut.WaitForAssertion(() =>
            Assert.That(textarea.GetAttribute("disabled"), Is.Null), TimeSpan.FromSeconds(5));

        textarea.Input("/ask resuma");
        textarea.KeyDown("Enter");

        cut.WaitForAssertion(() =>
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(completions, Has.Count.EqualTo(1));
                Assert.That(posts, Is.Empty);
                Assert.That(cut.FindAll("[role=dialog][aria-label='/ask']"), Is.Empty);
            }
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public void PromptVago_MostraPreflightSemBloquearComposer()
    {
        using var ctx = Setup(out _);
        var cut = ctx.Render<ChatView>(p => p.Add(c => c.ChatId, "c1"));
        var textarea = cut.Find("#chat-composer-textarea");
        cut.WaitForAssertion(() =>
            Assert.That(textarea.GetAttribute("disabled"), Is.Null), TimeSpan.FromSeconds(5));

        textarea.Input("corrija o bug");

        cut.WaitForAssertion(() =>
        {
            var hint = cut.Find("#prompt-quality-hint");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(hint.GetAttribute("role"), Is.EqualTo("status"));
                Assert.That(hint.TextContent, Does.Contain("chat.prompt_quality_title"));
                Assert.That(textarea.GetAttribute("disabled"), Is.Null);
            }
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public void PromptConcreto_NaoMostraPreflight()
    {
        using var ctx = Setup(out _);
        var cut = ctx.Render<ChatView>(p => p.Add(c => c.ChatId, "c1"));
        var textarea = cut.Find("#chat-composer-textarea");
        cut.WaitForAssertion(() =>
            Assert.That(textarea.GetAttribute("disabled"), Is.Null), TimeSpan.FromSeconds(5));

        textarea.Input("corrija NullReferenceException em src/Auth.cs");
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll("#prompt-quality-hint"), Is.Empty),
            TimeSpan.FromSeconds(3));
    }

    [Test]
    public async Task AplicarPreflight_PreservaTextoOriginalNoObjetivo()
    {
        await using var ctx = Setup(out _, out var localization, promptQualityTranslations: true);
        await localization.InitializeAsync();
        var cut = ctx.Render<ChatView>(p => p.Add(c => c.ChatId, "c1"));
        var textarea = cut.Find("#chat-composer-textarea");
        await cut.WaitForAssertionAsync(() =>
            Assert.That(textarea.GetAttribute("disabled"), Is.Null), TimeSpan.FromSeconds(5));
        await textarea.InputAsync("corrija o bug");
        await cut.WaitForElementAsync("#prompt-quality-hint", TimeSpan.FromSeconds(5));

        await cut.Find("#prompt-quality-apply").ClickAsync();

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.That(cut.FindAll("#prompt-quality-hint"), Is.Empty);
            var value = textarea.GetAttribute("value") ?? string.Empty;
            Assert.That(value, Does.Contain("corrija o bug"));
            Assert.That(value, Does.Not.Contain("{{goal}}"));
            Assert.That(value.Split('\n'), Has.Length.EqualTo(6));
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public void DispensarPreflight_NaoReapareceParaMesmoTexto()
    {
        using var ctx = Setup(out _);
        var cut = ctx.Render<ChatView>(p => p.Add(c => c.ChatId, "c1"));
        var textarea = cut.Find("#chat-composer-textarea");
        cut.WaitForAssertion(() =>
            Assert.That(textarea.GetAttribute("disabled"), Is.Null), TimeSpan.FromSeconds(5));
        textarea.Input("corrija o bug");
        cut.WaitForElement("#prompt-quality-hint", TimeSpan.FromSeconds(5));

        cut.Find("#prompt-quality-dismiss").Click();

        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll("#prompt-quality-hint"), Is.Empty),
            TimeSpan.FromSeconds(3));
    }

    [Test]
    public void EnviarComPreflightVisivel_NaoAlteraPayload()
    {
        var payloads = new List<string>();
        using var ctx = Setup(out _, messagePayloads: payloads);
        var cut = ctx.Render<ChatView>(p => p.Add(c => c.ChatId, "c1"));
        var textarea = cut.Find("#chat-composer-textarea");
        cut.WaitForAssertion(() =>
            Assert.That(textarea.GetAttribute("disabled"), Is.Null), TimeSpan.FromSeconds(5));
        textarea.Input("corrija o bug");
        cut.WaitForElement("#prompt-quality-hint", TimeSpan.FromSeconds(5));

        textarea.KeyDown("Enter");

        cut.WaitForAssertion(() =>
        {
            Assert.That(payloads, Has.Count.EqualTo(1));
            using var doc = JsonDocument.Parse(payloads[0]);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(doc.RootElement.GetProperty("content").GetString(),
                            Is.EqualTo("corrija o bug"));
                Assert.That(cut.FindAll("#prompt-quality-hint"), Is.Empty);
            }
        }, TimeSpan.FromSeconds(5));
    }

    [Test]
    public void PromptPreflightDesligado_NaoMostraHint()
    {
        using var ctx = Setup(out _);
        ctx.JSInterop.Setup<string?>(
            "localStorage.getItem", "webui.chat.prompt_preflight").SetResult("false");
        var cut = ctx.Render<ChatView>(p => p.Add(c => c.ChatId, "c1"));
        var textarea = cut.Find("#chat-composer-textarea");
        cut.WaitForAssertion(() =>
            Assert.That(textarea.GetAttribute("disabled"), Is.Null), TimeSpan.FromSeconds(5));

        textarea.Input("corrija o bug");
        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll("#prompt-quality-hint"), Is.Empty),
            TimeSpan.FromSeconds(3));
    }

}
