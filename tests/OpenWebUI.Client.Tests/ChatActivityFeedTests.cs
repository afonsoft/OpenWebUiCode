using System.Net;
using System.Text.Json;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Client.Components;
using OpenWebUI.Client.Services;

namespace OpenWebUI.Client.Tests;

/// <summary>
/// SPEC-20261010-chat-activity-feed: ToolActivityMap (nome → linha amigável)
/// e RunActivityFeed (linhas live, collapse "N passos", detalhes por linha).
/// </summary>
[TestFixture]
public sealed class ChatActivityFeedTests
{
    private static BunitContext Setup()
    {
        var ctx = new BunitContext();
        ctx.JSInterop.Mode = JSRuntimeMode.Loose;
        var http = new HttpClient { BaseAddress = new Uri("http://localhost/") };
        ctx.Services.AddSingleton(http);
        ctx.Services.AddSingleton(new LocalizationService(http, ctx.JSInterop.JSRuntime));
        return ctx;
    }

    private static ToolCallView Live(string id, string name, string? args = null,
        bool? ok = null, bool denied = false) => new()
        {
            Call = new RunToolCallEvent(id, name, args),
            Result = ok is null ? null
                : new RunToolResultEvent(id, name, ok.Value, "preview", Denied: denied),
        };

    [Test]
    public void ArgsPreview_NomeBuiltinUnderscore_ResolveCampoDeResumo()
    {
        Assert.That(ToolArgsPreview.Summary("builtin_web_search", "{\"query\":\"release notes dotnet\"}"),
            Is.EqualTo("release notes dotnet"));
    }

    [Test]
    public void Map_Categorias_EAlvo()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolActivityMap.Map("builtin:web_search", "{\"query\":\"release notes dotnet\"}"),
                Is.EqualTo(("chat.activity.web_search", "release notes dotnet")).AsCollection);
            Assert.That(ToolActivityMap.Map("builtin:file_edit", "{\"path\":\"src/x.cs\"}"),
                Is.EqualTo(("chat.activity.edit", "src/x.cs")).AsCollection);
            Assert.That(ToolActivityMap.Map("builtin:shell_exec", "{\"command\":\"ls -la\"}"),
                Is.EqualTo(("chat.activity.exec", "ls -la")).AsCollection);
            Assert.That(ToolActivityMap.Map("builtin:fetch_url", "{\"url\":\"https://ex.com/a\"}"),
                Is.EqualTo(("chat.activity.fetch", "https://ex.com/a")).AsCollection);
            Assert.That(ToolActivityMap.Map("builtin:delegate_task", null).Item1,
                Is.EqualTo("chat.activity.delegate"));
            Assert.That(ToolActivityMap.Map("builtin:file_grep", null).Item1,
                Is.EqualTo("chat.activity.search_code"));
            Assert.That(ToolActivityMap.Map("builtin:generate_image", null).Item1,
                Is.EqualTo("chat.activity.image"));
            Assert.That(ToolActivityMap.Map("builtin:memory_search", null).Item1,
                Is.EqualTo("chat.activity.memory"));
            Assert.That(ToolActivityMap.Map("builtin:read_pdf", "{\"path\":\"docs/spec.pdf\"}"),
                Is.EqualTo(("chat.activity.read_pdf", "docs/spec.pdf")).AsCollection);
            Assert.That(ToolActivityMap.Map("builtin:gh_diff", null).Item1,
                Is.EqualTo("chat.activity.gh_diff"));
            Assert.That(ToolActivityMap.Map("builtin:gh_comment", null).Item1,
                Is.EqualTo("chat.activity.gh_comment"));
            Assert.That(ToolActivityMap.Map("builtin:repo_map", null).Item1,
                Is.EqualTo("chat.activity.repo_map"));
            Assert.That(ToolActivityMap.Map("builtin:browser_verify", null).Item1,
                Is.EqualTo("chat.activity.browser_verify"));
            Assert.That(ToolActivityMap.Map("builtin:ask_user", null).Item1,
                Is.EqualTo("chat.activity.tool"));
            Assert.That(ToolActivityMap.Map("mcp:github/create_issue", null).Item1,
                Is.EqualTo("chat.activity.tool"));
        }
    }

    [Test]
    public void Map_AlvoTruncado_Em40Chars()
    {
        var longQuery = new string('q', 60);
        var (_, target) = ToolActivityMap.Map(
            "builtin:web_search", $"{{\"query\":\"{longQuery}\"}}");
        Assert.That(target, Has.Length.EqualTo(41)); // 40 + reticência
    }

    [Test]
    public void Feed_Live_LinhaAmigavel_ESpinner()
    {
        using var ctx = Setup();
        var calls = new List<ToolCallView>
        {
            Live("1", "builtin:web_search", "{\"query\":\"dotnet 10\"}"),
            Live("2", "builtin:file_edit", "{\"path\":\"a.cs\"}", ok: true),
        };
        var cut = ctx.Render<RunActivityFeed>(p => p
            .Add(c => c.Calls, calls)
            .Add(c => c.Streaming, true)
            .Add(c => c.Collapsed, false));

        using (Assert.EnterMultipleScope())
        {
            // Linhas amigáveis + painel auto-aberto da call em execução
            // (padrão Devin web: nome da tool e args visíveis enquanto roda).
            Assert.That(cut.Markup, Does.Contain("chat.activity.web_search"));
            Assert.That(cut.Markup, Does.Contain("dotnet 10"));
            // 1 spinner na linha + 1 no painel auto-aberto da call rodando.
            Assert.That(cut.FindAll("svg.animate-spin"), Has.Count.EqualTo(2));
            Assert.That(cut.Find("div[role='log']"), Is.Not.Null);
        }
    }

    [Test]
    public void Feed_Collapsed_MostraNPassos_EExpande()
    {
        using var ctx = Setup();
        var calls = new List<ToolCallView>
        {
            Live("1", "builtin:web_search", null, ok: true),
            Live("2", "builtin:file_edit", null, ok: true),
            Live("3", "builtin:shell_exec", null, ok: false, denied: true),
        };
        var cut = ctx.Render<RunActivityFeed>(p => p
            .Add(c => c.Calls, calls)
            .Add(c => c.Streaming, false)
            .Add(c => c.Collapsed, true));

        // Colapsado: só o resumo; marca âmbar do denied.
        Assert.That(cut.Markup, Does.Contain("chat.worklog.steps"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.Markup, Does.Not.Contain("chat.activity.web_search"));
            Assert.That(cut.FindAll("span.bg-amber-500"), Has.Count.EqualTo(1));
        }

        cut.Find("button[aria-expanded]").Click();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.Markup, Does.Contain("chat.activity.web_search"));
            Assert.That(cut.Markup, Does.Contain("chat.activity.exec"));
        }
    }

    [Test]
    public void Feed_LinhaExpande_DetalhesDoCard()
    {
        using var ctx = Setup();
        var calls = new List<ToolCallView>
        {
            Live("1", "builtin:file_edit", "{\"path\":\"a.cs\"}", ok: true),
        };
        var cut = ctx.Render<RunActivityFeed>(p => p
            .Add(c => c.Calls, calls)
            .Add(c => c.Streaming, false)
            .Add(c => c.Collapsed, false));

        // Nome da tool só aparece dentro dos detalhes (clique na linha).
        Assert.That(cut.Markup, Does.Not.Contain("builtin:file_edit"));
        cut.Find("button[aria-expanded]").Click();
        Assert.That(cut.Markup, Does.Contain("builtin:file_edit"));
        // segundo clique recolhe
        cut.Find("button[aria-expanded]").Click();
        Assert.That(cut.Markup, Does.Not.Contain("builtin:file_edit"));
    }

    [Test]
    public void Feed_Rodando_AbrePainelDaCall_ECliqueEsconde()
    {
        // Padrão Devin web: a call em execução mostra o painel
        // automaticamente; clique na linha esconde enquanto roda.
        using var ctx = Setup();
        var calls = new List<ToolCallView>
        {
            Live("1", "builtin:shell_exec", "{\"command\":\"ls -la\"}"),
            Live("2", "builtin:web_search", "{\"query\":\"x\"}", ok: true),
        };
        var cut = ctx.Render<RunActivityFeed>(p => p
            .Add(c => c.Calls, calls)
            .Add(c => c.Streaming, true)
            .Add(c => c.Collapsed, false));
        using (Assert.EnterMultipleScope())
        {

            // Painel do shell aberto sozinho; web_search concluída fica só na linha.
            Assert.That(cut.FindAll("[data-testid='tool-terminal-output'], .bg-gray-950"),
                Has.Count.EqualTo(1));
            Assert.That(cut.Markup, Does.Contain("ls -la"));
        }

        // Clique na linha em execução esconde o painel.
        cut.FindAll("button[aria-expanded]")[0].Click();
        Assert.That(cut.FindAll(".bg-gray-950"), Has.Count.EqualTo(0));
    }

    [Test]
    public void Persisted_Delegate_ReidrataChildChatId()
    {
        // Histórico: delegate_task grava "(chat filho: /c/{id})" no texto —
        // FromPersisted reidrata o payload pro painel da sub-conversa.
        var msg = new ChatMessageModel("m1", "tool",
            "Subtarefa delegada em background — run filha r1 (chat filho: /c/abc123). " +
            "Chame builtin_run_result com run_id=r1 para colher o resultado.",
            null, 0, ToolCallId: "builtin:delegate_task");

        var view = ToolCallView.FromPersisted(msg);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(view.Result?.Result?.ValueKind,
                Is.EqualTo(JsonValueKind.Object));
            Assert.That(view.Result!.Result!.Value
                .GetProperty("childChatId").GetString(), Is.EqualTo("abc123"));
        }

        // Tool comum não produz payload estruturado.
        var other = ToolCallView.FromPersisted(
            new ChatMessageModel("m2", "tool", "ok", null, 0,
                ToolCallId: "builtin:web_search"));
        Assert.That(other.Result?.Result, Is.Null);
    }


    [Test]
    public void Persisted_NomeRealVemDoToolCallsJson()
    {
        // Cobre RF-001/RF-002: id continua estável, mas o nome exibido e
        // classificado vem do function.name persistido na mensagem assistant.
        var assistant = new ChatMessageModel("a1", "assistant", string.Empty, null, 0,
            ToolCallsJson: "[{\"id\":\"call_20_file_write\",\"type\":\"function\",\"function\":{\"name\":\"file_write\",\"arguments\":\"{}\"}}]");
        var malformed = new ChatMessageModel("a2", "assistant", string.Empty, null, 0,
            ToolCallsJson: "{");
        var wrongShape = new ChatMessageModel("a3", "assistant", string.Empty, null, 0,
            ToolCallsJson: "[\"call_sem_objeto\"]");

        var names = ToolCallView.PersistedToolNames([assistant, malformed, wrongShape]);
        var view = ToolCallView.FromPersisted(
            new ChatMessageModel("m3", "tool", "diff", null, 0,
                ToolCallId: "call_20_file_write"),
            names["call_20_file_write"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(view.Call.Id, Is.EqualTo("call_20_file_write"));
            Assert.That(view.Call.Name, Is.EqualTo("file_write"));
            Assert.That(view.Result?.Name, Is.EqualTo("file_write"));
        }
    }

    [Test]
    public void Persisted_SemMapeamento_MantemFallbackDoId()
    {
        // Cobre RF-003: históricos antigos/quebrados não mudam de comportamento.
        var view = ToolCallView.FromPersisted(
            new ChatMessageModel("m4", "tool", "ok", null, 0,
                ToolCallId: "call_sem_mapa"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(view.Call.Name, Is.EqualTo("call_sem_mapa"));
            Assert.That(view.Result?.Name, Is.EqualTo("call_sem_mapa"));
        }
    }

    [Test]
    public void Card_OutputLongo_CabecalhoResumidoPorTipoECollapse()
    {
        using var ctx = Setup();
        var output = string.Join("\n", Enumerable.Range(1, 12).Select(i => $"linha {i}"));
        var cut = ctx.Render<ToolCallCard>(p => p
            .Add(c => c.Name, "builtin:web_search")
            .Add(c => c.ArgsPreview, "{\"query\":\"dotnet\"}")
            .Add(c => c.ResultPreview, output)
            .Add(c => c.Ok, true));

        cut.Find("button[aria-expanded]").Click();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.Markup, Does.Contain("tool-output-summary"));
            Assert.That(cut.Markup, Does.Contain("12"));
            Assert.That(cut.Markup, Does.Not.Contain("linha 12"));
        }
        cut.Find("[data-testid='tool-output-toggle']").Click();
        Assert.That(cut.Markup, Does.Contain("linha 12"));
    }

    [Test]
    public void Card_OutputDiff_ResumoContaMaisMenos()
    {
        using var ctx = Setup();
        var diff = "diff --git a/a.cs b/a.cs\n@@ -1 +1 @@\n-a\n+b\n+c";
        var cut = ctx.Render<ToolCallCard>(p => p
            .Add(c => c.Name, "builtin:file_edit")
            .Add(c => c.ResultPreview, diff)
            .Add(c => c.Ok, true));

        cut.Find("button[aria-expanded]").Click();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.Markup, Does.Contain("tool-output-summary"));
            Assert.That(cut.Markup, Does.Contain("data-output-kind=\"diff +2"));
            Assert.That(cut.Markup, Does.Contain("/−1"));
            Assert.That(cut.Markup, Does.Contain("-a\n"));
            Assert.That(cut.Markup, Does.Contain("+b\n"));
        }
    }

    [Test]
    public async Task Card_Shell_AutoAbreRodando_ColapsaAoTerminar()
    {
        using var ctx = Setup();
        var cut = ctx.Render<ToolCallCard>(p => p
            .Add(c => c.Name, "builtin:shell_exec")
            .Add(c => c.ArgsPreview, "{\"command\":\"dotnet test\"}")
            .Add(c => c.Running, true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.Find("button[aria-expanded]")
                .GetAttribute("aria-expanded"), Is.EqualTo("true"));
            Assert.That(cut.Markup, Does.Contain("bg-gray-950"));
            Assert.That(cut.Find("[data-testid='tool-terminal-command']").TextContent, Is.EqualTo("dotnet test"));
            Assert.That(cut.FindAll("div[title]"), Is.Empty, "comando não deve duplicar fora do terminal aberto");
        }

        // Resultado chegou → painel colapsa sozinho (linha continua clicável).
        await cut.InvokeAsync(() => cut.Instance.SetParametersAsync(
            Microsoft.AspNetCore.Components.ParameterView.FromDictionary(
                new Dictionary<string, object?>
                {
                    ["Running"] = false,
                    ["ResultPreview"] = "saida do comando",
                    ["Ok"] = true,
                })));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.Find("button[aria-expanded]")
                .GetAttribute("aria-expanded"), Is.EqualTo("false"));
            Assert.That(cut.Markup, Does.Not.Contain("bg-gray-950"));
        }

        // Clique reabre mostrando a saída no terminal com scroll.
        cut.Find("button[aria-expanded]").Click();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.Markup, Does.Contain("bg-gray-950"));
            Assert.That(cut.Markup, Does.Contain("saida do comando"));
            Assert.That(cut.Markup, Does.Contain("max-h-60 overflow-y-auto"));
        }

        // Segundo clique fecha de novo — escolha do usuário persiste.
        cut.Find("button[aria-expanded]").Click();
        Assert.That(cut.Markup, Does.Not.Contain("bg-gray-950"));
    }

    [Test]
    public void Card_Shell_NomeBuiltinUnderscore_MostraComandoDecodificadoSemJson()
    {
        using var ctx = Setup();
        const string command = "git remote -v && git fetch origin fix/20528-stream-masked-200-content-exhaustion && git fetch upstream release/v3.8.55 main --depth=50";
        const string args = "{\"command\":\"git remote -v \\u0026\\u0026 git fetch origin fix/20528-stream-masked-200-content-exhaustion \\u0026\\u0026 git fetch upstream release/v3.8.55 main --depth=50\"}";
        var cut = ctx.Render<ToolCallCard>(p => p
            .Add(c => c.Name, "builtin_shell_exec")
            .Add(c => c.ArgsPreview, args)
            .Add(c => c.Running, true));

        using (Assert.EnterMultipleScope())
        {
            var terminalCommand = cut.Find("[data-testid='tool-terminal-command']").TextContent;
            Assert.That(terminalCommand, Is.EqualTo(command));
            Assert.That(terminalCommand, Does.Not.Contain("{\"command\""));
            Assert.That(terminalCommand, Does.Not.Contain("\\u0026"));
            Assert.That(cut.FindAll("[data-command-token='operator']"), Has.Count.GreaterThanOrEqualTo(2));
            Assert.That(cut.FindAll("[data-command-token='flag']"), Has.Count.GreaterThanOrEqualTo(1));
        }
    }

    [Test]
    public void Card_Shell_ResultadoJson_PrettyPrintaColorindoEPreservaFooter()
    {
        using var ctx = Setup();
        const string output = "[exit 0]\n{\"baseRefName\":\"release/v3.8.55\",\"body\":\"## Summary\\n\\n- item\",\"mergeable\":\"MERGEABLE\",\"commits\":2}\n\n[sandbox] bwrap indisponível — execução sem confinamento.";
        var cut = ctx.Render<ToolCallCard>(p => p
            .Add(c => c.Name, "builtin_shell_exec")
            .Add(c => c.ArgsPreview, "{\"command\":\"gh pr view 20530 --json title,body\"}")
            .Add(c => c.ResultPreview, output)
            .Add(c => c.Ok, true));

        cut.Find("button[aria-expanded]").Click();
        var terminal = cut.Find("[data-testid='tool-terminal-output']");

        using (Assert.EnterMultipleScope())
        {
            const string expected = "[exit 0]\n{\n  \"baseRefName\": \"release/v3.8.55\",\n  \"body\": \"## Summary\\n\\n- item\",\n  \"mergeable\": \"MERGEABLE\",\n  \"commits\": 2\n}\n\n[sandbox] bwrap indisponível — execução sem confinamento.";
            Assert.That(terminal.TextContent, Is.EqualTo(expected), "whitespace de markup não pode infiltrar o terminal pre-wrap");
            Assert.That(terminal.TextContent, Does.Contain("\"baseRefName\": \"release/v3.8.55\""));
            Assert.That(terminal.TextContent, Does.Contain("  \"body\":"));
            Assert.That(terminal.TextContent, Does.Contain("[sandbox] bwrap indisponível"));
            Assert.That(cut.FindAll("[data-json-token='key']"), Has.Count.GreaterThanOrEqualTo(4));
            Assert.That(cut.FindAll("[data-json-token='string']"), Has.Count.GreaterThanOrEqualTo(3));
            Assert.That(cut.Find("[data-testid='tool-exit-status']").GetAttribute("data-status-kind"),
                Is.EqualTo("success"));
        }
    }

    [Test]
    public void ShellFormatter_JsonComUnicode_PreservaFooterAposJsonSemDuplicar()
    {
        const string footer = "[sandbox] bwrap indisponível — execução sem confinamento.";
        var output = ShellTerminalFormatter.ParseOutput(
            "[exit 0]\n{\"body\":\"conteúdo\"}\n\n" + footer);
        var text = string.Concat(output.Tokens.Select(t => t.Text));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(text, Does.Contain("\"body\": \"conteúdo\""));
            Assert.That(text, Does.Contain("}\n\n" + footer));
            Assert.That(text.IndexOf(footer, StringComparison.Ordinal),
                Is.EqualTo(text.LastIndexOf(footer, StringComparison.Ordinal)));
        }
    }

    [Test]
    public void Card_Shell_StatusTimeout_UsaIndicadorDeErro()
    {
        using var ctx = Setup();
        var cut = ctx.Render<ToolCallCard>(p => p
            .Add(c => c.Name, "builtin_shell_exec")
            .Add(c => c.ArgsPreview, "{\"command\":\"git fetch upstream\"}")
            .Add(c => c.ResultPreview, "[timeout após 60s]\norigin\thttps://github.com/afonsoft/OmniRoute.git (fetch)")
            .Add(c => c.Ok, false));

        cut.Find("button[aria-expanded]").Click();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.Find("[data-testid='tool-exit-status']").GetAttribute("data-status-kind"),
                Is.EqualTo("error"));
            Assert.That(cut.Find("[data-testid='tool-terminal-output']").TextContent, Does.Contain("[timeout após 60s]"));
            Assert.That(cut.Find("[data-testid='tool-terminal-output']").TextContent, Does.Contain("origin\thttps://github.com/afonsoft/OmniRoute.git (fetch)"));
        }
    }

    [Test]
    public void Card_Shell_ResultadoJsonTruncado_FormataSemDescartarConteudo()
    {
        using var ctx = Setup();
        const string output = "[exit 0]\n{\"baseRefName\":\"release/v3.8.55\",\"body\":\"## Summary\\n\\n- texto truncado no preview de 2KB\",\"mergeable\":\"MERGEABLE\",\"commits\":[{\"oid\":\"abc123\"";
        var cut = ctx.Render<ToolCallCard>(p => p
            .Add(c => c.Name, "builtin_shell_exec")
            .Add(c => c.ArgsPreview, "{\"command\":\"gh pr view 20530 --json title,body\"}")
            .Add(c => c.ResultPreview, output)
            .Add(c => c.Ok, true));

        cut.Find("button[aria-expanded]").Click();
        var terminal = cut.Find("[data-testid='tool-terminal-output']");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(terminal.TextContent, Does.Contain("\"baseRefName\": \"release/v3.8.55\""));
            Assert.That(terminal.TextContent, Does.Contain("  \"body\":"));
            Assert.That(terminal.TextContent, Does.Contain("texto truncado no preview de 2KB"));
            Assert.That(terminal.TextContent, Does.Contain("\"oid\": \"abc123\""));
            Assert.That(cut.FindAll("[data-json-token='key']"), Has.Count.GreaterThanOrEqualTo(4));
        }
    }

    [Test]
    public void Card_GhView_NomeBuiltinUnderscore_MostraComandoSemJson()
    {
        using var ctx = Setup();
        var cut = ctx.Render<ToolCallCard>(p => p
            .Add(c => c.Name, "builtin_gh_view")
            .Add(c => c.ArgsPreview, "{\"number\":485}")
            .Add(c => c.ResultPreview, "# afonsoft/EAF PR #485: Bump node-forge\nautor: @dependabot[bot]")
            .Add(c => c.Ok, true));

        cut.Find("button[aria-expanded]").Click();
        var command = cut.Find("[data-testid='tool-terminal-command']").TextContent;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(command, Is.EqualTo("gh pr view 485"));
            Assert.That(command, Does.Not.Contain("{\"number\""));
            Assert.That(cut.Find("[data-testid='tool-terminal-output']").TextContent,
                Does.Contain("# afonsoft/EAF PR #485"));
        }
    }

    [Test]
    public void Card_GhPulls_SaidaLista_PreservaTextoEColoreCabecalhoEStatus()
    {
        using var ctx = Setup();
        const string output = "# afonsoft/EAF — 2 PR(s) aberto(s)\n- #485 Bump node-forge @dependabot[bot] (branch) ci:success\n- #445 Bump Azure.Storage.Blobs @dependabot[bot] (branch) ci:failure\n";
        var cut = ctx.Render<ToolCallCard>(p => p
            .Add(c => c.Name, "builtin_gh_pulls")
            .Add(c => c.ArgsPreview, "{}")
            .Add(c => c.ResultPreview, output)
            .Add(c => c.Ok, true));

        cut.Find("button[aria-expanded]").Click();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.Find("[data-testid='tool-terminal-command']").TextContent,
                Is.EqualTo("gh pr list --state open"));
            Assert.That(cut.Find("[data-testid='tool-terminal-output']").TextContent, Is.EqualTo(output));
            Assert.That(cut.FindAll("[data-output-token='heading']"), Has.Count.GreaterThanOrEqualTo(1));
            Assert.That(cut.FindAll("[data-output-token='success']"), Has.Count.GreaterThanOrEqualTo(1));
            Assert.That(cut.FindAll("[data-output-token='error']"), Has.Count.GreaterThanOrEqualTo(1));
        }
    }

    [Test]
    public void Card_GhComment_BodyMultilinha_ViraPseudoComandoLegivel()
    {
        using var ctx = Setup();
        const string args = "{\"number\":476,\"body\":\"Olá! Estou fechando este PR.\\n\\nMotivo: incompatível.\"}";
        var cut = ctx.Render<ToolCallCard>(p => p
            .Add(c => c.Name, "builtin_gh_comment")
            .Add(c => c.ArgsPreview, args)
            .Add(c => c.ResultPreview, "Comentário criado em afonsoft/EAF PR #476: https://github.com/afonsoft/EAF/pull/476#issuecomment-1")
            .Add(c => c.Ok, true));

        cut.Find("button[aria-expanded]").Click();
        var command = cut.Find("[data-testid='tool-terminal-command']").TextContent;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(command, Does.StartWith("gh pr comment 476 --body "));
            Assert.That(command, Does.Contain("Olá! Estou fechando este PR."));
            Assert.That(command, Does.Contain("Motivo: incompatível."));
            Assert.That(command, Does.Not.Contain("\"body\""));
            Assert.That(command, Does.Not.Contain("\\n"));
        }
    }

    [Test]
    public void Card_GhDiff_SaidaUnificada_ColoreLinhasDeDiff()
    {
        using var ctx = Setup();
        const string output = "# diff de afonsoft/EAF PR #485\n\ndiff --git a/a.csproj b/a.csproj\n@@ -1,2 +1,2 @@\n-old\n+new\n";
        var cut = ctx.Render<ToolCallCard>(p => p
            .Add(c => c.Name, "builtin_gh_diff")
            .Add(c => c.ArgsPreview, "{\"number\":485}")
            .Add(c => c.ResultPreview, output)
            .Add(c => c.Ok, true));

        cut.Find("button[aria-expanded]").Click();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cut.Find("[data-testid='tool-terminal-command']").TextContent,
                Is.EqualTo("gh pr diff 485"));
            Assert.That(cut.FindAll("[data-output-token='diff-remove']"), Has.Count.GreaterThanOrEqualTo(1));
            Assert.That(cut.FindAll("[data-output-token='diff-add']"), Has.Count.GreaterThanOrEqualTo(1));
            Assert.That(cut.FindAll("[data-output-token='diff-meta']"), Has.Count.GreaterThanOrEqualTo(1));
        }
    }

}
