using OpenWebUI.Application.Contracts;
using OpenWebUI.Client.Services;

namespace OpenWebUI.Client.Tests;

/// <summary>
/// Control-plane de slash commands (SPEC-20261218-slash-control-plane):
/// registry único, parse exato e formatadores markdown read-only.
/// </summary>
[TestFixture]
public class SlashControlCommandsTests
{
    private static string T(string key) => key;

    [Test]
    public void Registry_ContemComandosDeTransparencia()
    {
        var commands = SlashControlCommands.Items.Select(i => i.Command).ToList();
        using (Assert.EnterMultipleScope())
        {
            foreach (var expected in new[]
            {
                "help", "context", "usage", "model", "mode",
                "permissions", "hooks", "tasks", "diff", "rewind",
                "fewer-permission-prompts",
            })
            {
                Assert.That(commands, Does.Contain(expected));
            }
            Assert.That(commands, Is.Unique);
            Assert.That(SlashControlCommands.Items.Select(i => i.Source).Distinct(),
                Is.EqualTo((string[])["control"]));
        }
    }

    [Test]
    public void ParseCommand_ExigeTokenExato()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SlashControlCommands.ParseCommand("/usage"), Is.EqualTo("usage"));
            Assert.That(SlashControlCommands.ParseCommand("/diff abc"), Is.EqualTo("diff"));
            Assert.That(SlashControlCommands.ParseCommand("/usagestats"), Is.Null);
            Assert.That(SlashControlCommands.ParseCommand("/unknown"), Is.Null);
            Assert.That(SlashControlCommands.ParseCommand("usage"), Is.Null);
        }
    }

    [Test]
    public void Merge_ControlItems_EntraNoAutocomplete()
    {
        var merged = RepoSlashCommands.Merge([], [], [], "us",
            builtins: RepoSlashCommands.Builtins.Concat(SlashControlCommands.Items));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(merged.Select(i => i.Command), Is.EqualTo((string[])["usage"]));
            Assert.That(merged[0].Source, Is.EqualTo("control"));
        }
    }

    [Test]
    public void Help_VemDoRegistry_EListaComandos()
    {
        var markdown = SlashControlCommands.HelpMarkdown(
            RepoSlashCommands.Builtins.Concat(SlashControlCommands.Items), T);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(markdown, Does.Contain("/help"));
            Assert.That(markdown, Does.Contain("/rewind"));
            Assert.That(markdown, Does.Contain("chat.slash_help_title"));
            Assert.That(markdown, Does.Contain("|"));
        }
    }

    [Test]
    public void FormatUsage_MostraChatMesECap()
    {
        var chat = new ChatUsageResponse(
            "chat-1", new ChatUsageTotals(3, 1000, 500, 40, 0.123),
            [new ChatUsageModelRow("gpt-test", 3, 1000, 500, 40, 1540, 0.123)],
            []);
        var monthly = new MyUsageResponse(
            "2026-12", 5000, 2000, 1.5, 9, new MyUsageCap(10, 15));
        var markdown = SlashControlCommands.FormatUsage(chat, monthly, T);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(markdown, Does.Contain("1,540").Or.Contain("1540"));
            Assert.That(markdown, Does.Contain("gpt-test"));
            Assert.That(markdown, Does.Contain("2026-12"));
            Assert.That(markdown, Does.Contain("15%"));
        }
    }

    [Test]
    public void FormatHooks_MarcaTrustETruncaComando()
    {
        var hooks = new[]
        {
            new WorkspaceRepoHookResponse(
                "PreToolUse", "shell", "command", new string('x', 160),
                60, ".openwebui/hooks.json", "abc123", false, "repo:/repo", false),
            new WorkspaceRepoHookResponse(
                "UserPromptSubmit", null, "prompt", "check", 30,
                "/home/server/.config/openwebui/hooks.json", "def456", true,
                "server-account", true),
        };
        var markdown = SlashControlCommands.FormatHooks(hooks, T);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(markdown, Does.Contain("PreToolUse"));
            Assert.That(markdown, Does.Contain("abc123"));
            Assert.That(markdown, Does.Contain("…"));
            Assert.That(markdown, Does.Not.Contain(new string('x', 120)));
            Assert.That(markdown, Does.Contain("UserPromptSubmit"));
            Assert.That(markdown, Does.Contain("shell"));
            Assert.That(markdown, Does.Contain("60s"));
            Assert.That(markdown, Does.Contain("repo:/repo"));
            Assert.That(markdown, Does.Contain(".openwebui/hooks.json"));
        }
    }

    [Test]
    public void FormatTasks_VazioTemMensagemClara()
    {
        var markdown = SlashControlCommands.FormatTasks([], T);
        Assert.That(markdown, Does.Contain("chat.slash_tasks_empty"));
    }

    [Test]
    public void FormatDiff_MostraResumoSemDiffCompleto()
    {
        var diff = new WorkspaceGitResponse(
            true, "feature/x", 12, 3,
            [new WorkspaceGitFileResponse("src/a.cs", 10, 2, "M")],
            "diff --git enorme", true, BaseRef: "origin/main", BaseSha: "abc");
        var markdown = SlashControlCommands.FormatDiff(diff, "run-1", T);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(markdown, Does.Contain("feature/x"));
            Assert.That(markdown, Does.Contain("origin/main"));
            Assert.That(markdown, Does.Contain("src/a.cs"));
            Assert.That(markdown, Does.Contain("run-1"));
            Assert.That(markdown, Does.Not.Contain("diff --git enorme"));
        }
    }

    [Test]
    public void FormatRewind_ListaCheckpointsSemReverter()
    {
        var markdown = SlashControlCommands.FormatRewind(
            [new WorkspaceCheckpointItem("abcdef", 2, 1_800_000_000)], T);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(markdown, Does.Contain("abcdef"));
            Assert.That(markdown, Does.Contain("chat.slash_rewind_readonly"));
        }
    }
    [Test]
    public void FormatContext_MostraRepoRunEPlayground()
    {
        var markdown = SlashControlCommands.FormatContext(
            new SlashControlCommands.LocalState(
                "c1", "Chat", "gpt", "build", "smart", 7,
                "r1", "running", true, "owner/repo", "main"), T);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(markdown, Does.Contain("owner/repo@main"));
            Assert.That(markdown, Does.Contain("r1 (running)"));
            Assert.That(markdown, Does.Contain("chat.slash_playground_note"));
        }
    }

    [Test]
    public void FormatUsage_SemDados_TemMensagemClara()
    {
        Assert.That(SlashControlCommands.FormatUsage(null, null, T),
            Does.Contain("chat.slash_usage_empty"));
    }

    [Test]
    public void FormatModel_Fusion_DecompoeLeaderSidekick()
    {
        var markdown = SlashControlCommands.FormatModel(
            new SlashControlCommands.LocalState(
                null, null, "fusion:gpt-lead>qwen-side", "build", "smart", 0,
                null, null, false), T);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(markdown, Does.Contain("gpt-lead"));
            Assert.That(markdown, Does.Contain("qwen-side"));
        }
    }

    [Test]
    public void FormatHooks_AcimaDoLimite_IndicaTruncamento()
    {
        var hooks = Enumerable.Range(0, 21).Select(i =>
            new WorkspaceRepoHookResponse(
                "PreToolUse", null, "command", $"cmd{i}", 60,
                "hooks.json", $"hash{i}", true, "scope", false)).ToList();
        var markdown = SlashControlCommands.FormatHooks(hooks, T);
        Assert.That(markdown, Does.Contain("chat.slash_truncated"));
    }

    [Test]
    public void FormatDiff_SemGit_TemMensagemClara()
    {
        var markdown = SlashControlCommands.FormatDiff(
            new WorkspaceGitResponse(false, null, 0, 0, [], null, false), "r1", T);
        Assert.That(markdown, Does.Contain("chat.slash_diff_not_git"));
    }

    [Test]
    public void FormatRewind_Vazio_TemMensagemClara()
    {
        Assert.That(SlashControlCommands.FormatRewind([], T),
            Does.Contain("chat.slash_rewind_empty"));
    }

    [Test]
    public void FormatPermissionPromptSuggestions_SemDados_TemMensagemClara()
    {
        var markdown = SlashControlCommands.FormatPermissionPromptSuggestions(
            new PermissionPromptSuggestionsResponse(30, 0, []), T);

        Assert.That(markdown, Does.Contain("chat.slash_perm_suggestions_empty"));
    }

    [Test]
    public void FormatPermissionPromptSuggestions_MostraEvidenciaSemAplicar()
    {
        var response = new PermissionPromptSuggestionsResponse(30, 12,
        [
            new PermissionPromptSuggestion(
                "edit", "file_write:write:src/**", "allow", "file_write",
                "write:src/**", 4, 2, 1000, 2000),
        ]);

        var markdown = SlashControlCommands.FormatPermissionPromptSuggestions(response, T);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(markdown, Does.Contain("file_write:write:src/**"));
            Assert.That(markdown, Does.Contain("write:src/**"));
            Assert.That(markdown, Does.Contain("4"));
            Assert.That(markdown, Does.Contain("2"));
            Assert.That(markdown, Does.Contain("chat.slash_perm_suggestions_readonly"));
            Assert.That(markdown, Does.Not.Contain("curl"));
            Assert.That(markdown, Does.Not.Contain("POST"));
        }
    }

}
