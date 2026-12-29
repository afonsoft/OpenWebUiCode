using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261217-hook-trust: hash estável, grant por usuário/escopo e
/// enforcement fail-closed antes da execução de hooks de workspace.
/// </summary>
[TestFixture]
public class HookTrustTests
{
    private string _dir = string.Empty;
    private string _home = string.Empty;
    private AppDbContext _db = null!;
    private HookTrustService _trust = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"hook-trust-{Guid.NewGuid():N}");
        _home = Path.Combine(Path.GetTempPath(), $"hook-trust-home-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        Directory.CreateDirectory(_home);
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"hook-trust-{Guid.NewGuid():N}")
            .Options;
        _db = new AppDbContext(opts);
        _trust = NewTrust(_db);
    }

    [TearDown]
    public async Task TearDown()
    {
        await _db.DisposeAsync();
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
        if (Directory.Exists(_home))
        {
            Directory.Delete(_home, recursive: true);
        }
    }

    private static HookDefinition Hook(string command = "echo ok") =>
        new("PreToolUse", "shell_.*", "command", command, 30, "repo");

    [Test]
    public void Hash_MesmoConteudo_IgualEntreFontesDiferentes()
    {
        var first = Hook() with { Source = ".openwebui/hooks.json" };
        var second = Hook() with { Source = ".claude/settings.json" };
        var changed = Hook("echo outro") with { Source = first.Source };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(HookTrustService.HashOf(first),
                Is.EqualTo(HookTrustService.HashOf(second)));
            Assert.That(HookTrustService.HashOf(changed),
                Is.Not.EqualTo(HookTrustService.HashOf(first)));
            Assert.That(HookTrustService.HashOf(first), Has.Length.EqualTo(64));
        }
    }

    [Test]
    public async Task Trust_AprovacaoEhPorUsuarioEEscopo()
    {
        var hash = HookTrustService.HashOf(Hook());
        const string scope = "path:/tmp/workspace";

        Assert.That(await _trust.IsTrustedAsync("u1", scope, hash, CancellationToken.None), Is.False);

        await _trust.ApproveAsync("u1", scope, [hash], CancellationToken.None);

        var sameUser = await _trust.IsTrustedAsync("u1", scope, hash, CancellationToken.None);
        var otherUser = await _trust.IsTrustedAsync("u2", scope, hash, CancellationToken.None);
        var otherScope = await _trust.IsTrustedAsync("u1", "path:/tmp/outro", hash, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sameUser, Is.True);
            Assert.That(otherUser, Is.False);
            Assert.That(otherScope, Is.False);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _trust.RevokeAsync("u1", scope, hash, CancellationToken.None), Is.True);
            Assert.That(await _trust.IsTrustedAsync("u1", scope, hash, CancellationToken.None), Is.False);
        }
    }

    [Test]
    public async Task Trust_AprovacoesConcorrentes_PreservamTodosOsGrants()
    {
        const string scope = "path:/tmp/workspace";
        var hashes = Enumerable.Range(0, 20)
            .Select(i => i.ToString("x64"))
            .ToArray();

        await Task.WhenAll(hashes.Select(hash =>
            _trust.ApproveAsync("u1", scope, [hash], CancellationToken.None)));

        Assert.That(await _trust.TrustedHashesAsync("u1", scope, CancellationToken.None),
            Has.Count.EqualTo(hashes.Length));
    }

    [Test]
    public async Task Trust_EntradasInvalidasOuAusentes_NaoCriamGrant()
    {
        var hash = HookTrustService.HashOf(Hook());
        const string scope = "path:/tmp/workspace";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _trust.ApproveAsync("u1", scope, ["nao-e-hash"],
                CancellationToken.None), Is.Empty);
            Assert.That(await _trust.RevokeAsync("u1", scope, hash,
                CancellationToken.None), Is.False);
            Assert.That(await _trust.TrustedHashesAsync("u1", scope,
                CancellationToken.None), Is.Empty);
        }

        await Assert.ThrowsAsync<ArgumentException>(() =>
                    _trust.ApproveAsync("u1", " ", [hash], CancellationToken.None));
    }

    [Test]
    public async Task Lifecycle_HookDeWorkspaceNaoConfiavel_NaoExecuta()
    {
        await WriteRepoHook("touch \"$OPENWEBUI_PROJECT_DIR/untrusted-ran\"");
        var svc = NewLifecycleService();
        var run = new ChatRun { Id = "r", ChatId = "c", UserId = "u" };

        var outcome = await svc.RunAsync(
            "PreToolUse", _dir, run, "shell_exec", null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Decision, Is.EqualTo(HookDecision.Approve));
            Assert.That(File.Exists(Path.Combine(_dir, "untrusted-ran")), Is.False);
        }
    }

    [Test]
    public async Task Lifecycle_HookAprovadoNoEscopo_Executa()
    {
        await WriteRepoHook("touch \"$OPENWEBUI_PROJECT_DIR/trusted-ran\"");
        var svc = NewLifecycleService();
        var run = new ChatRun { Id = "r", ChatId = "c", UserId = "u" };
        var hook = svc.Resolve(_dir).Single();
        var scope = await _trust.ScopeAsync("u", "c", _dir, CancellationToken.None);
        await _trust.ApproveAsync("u", scope,
            [HookTrustService.HashOf(hook)], CancellationToken.None);

        await svc.RunAsync(
            "PreToolUse", _dir, run, "shell_exec", null, CancellationToken.None);

        Assert.That(File.Exists(Path.Combine(_dir, "trusted-ran")), Is.True);
    }

    [Test]
    public async Task Lifecycle_HookDoUsuario_ExecutaSemGrant()
    {
        var userDir = Path.Combine(_home, ".config", "openwebui");
        Directory.CreateDirectory(userDir);
        await File.WriteAllTextAsync(Path.Combine(userDir, "hooks.json"), """
            {"hooks": {"PreToolUse": [{"hooks": [{"type": "command",
              "command": "touch \"$OPENWEBUI_PROJECT_DIR/user-ran\""}]}]}}
            """);
        var svc = NewLifecycleService();
        var run = new ChatRun { Id = "r", ChatId = "c", UserId = "u" };

        await svc.RunAsync(
            "PreToolUse", _dir, run, "shell_exec", null, CancellationToken.None);

        Assert.That(File.Exists(Path.Combine(_dir, "user-ran")), Is.True);
    }

    [Test]
    public async Task Scope_ComBindingDeRepo_UsaSlugNaoPathDoWorktree()
    {
        var config = new ConfigService(_db, TestCache.Create());
        var repos = new WorkspaceRepoService(config, new TestHostEnvironment(_dir));
        await repos.SetChatBindingAsync("c",
            new WorkspaceRepoBinding("Owner/Repo", "main", "worktrees/x"), CancellationToken.None);
        var trust = new HookTrustService(config, repos);

        var scope = await trust.ScopeAsync(
            "u", "c", Path.Combine(_dir, "worktree-isolado"), CancellationToken.None);

        Assert.That(scope, Is.EqualTo("repo:owner/repo"));
    }

    [Test]
    public async Task Lifecycle_ConteudoAlterado_VoltaAFicarNaoConfiavel()
    {
        await WriteRepoHook("touch \"$OPENWEBUI_PROJECT_DIR/first-ran\"");
        var svc = NewLifecycleService();
        var run = new ChatRun { Id = "r", ChatId = "c", UserId = "u" };
        var scope = await _trust.ScopeAsync("u", "c", _dir, CancellationToken.None);
        await _trust.ApproveAsync("u", scope,
            svc.Resolve(_dir).Select(HookTrustService.HashOf), CancellationToken.None);

        await WriteRepoHook("touch \"$OPENWEBUI_PROJECT_DIR/changed-ran\"");
        File.SetLastWriteTimeUtc(Path.Combine(_dir, ".openwebui", "hooks.json"),
            DateTime.UtcNow.AddSeconds(2));
        await svc.RunAsync(
            "PreToolUse", _dir, run, "shell_exec", null, CancellationToken.None);

        Assert.That(File.Exists(Path.Combine(_dir, "changed-ran")), Is.False);
    }

    [Test]
    public async Task Lifecycle_ConteudoAlteradoComMesmoMtime_NaoExecutaVersaoAntiga()
    {
        await WriteRepoHook("touch \"$OPENWEBUI_PROJECT_DIR/first-ran\"");
        var hookFile = Path.Combine(_dir, ".openwebui", "hooks.json");
        var svc = NewLifecycleService();
        var run = new ChatRun { Id = "r", ChatId = "c", UserId = "u" };
        var scope = await _trust.ScopeAsync("u", "c", _dir, CancellationToken.None);
        await _trust.ApproveAsync("u", scope,
            svc.Resolve(_dir).Select(HookTrustService.HashOf), CancellationToken.None);
        await svc.RunAsync(
            "PreToolUse", _dir, run, "shell_exec", null, CancellationToken.None);
        Assert.That(File.Exists(Path.Combine(_dir, "first-ran")), Is.True);

        var originalMtime = File.GetLastWriteTimeUtc(hookFile);
        await WriteRepoHook("touch \"$OPENWEBUI_PROJECT_DIR/changed-ran\"");
        File.SetLastWriteTimeUtc(hookFile, originalMtime);
        File.Delete(Path.Combine(_dir, "first-ran"));
        await svc.RunAsync(
            "PreToolUse", _dir, run, "shell_exec", null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(Path.Combine(_dir, "first-ran")), Is.False);
            Assert.That(File.Exists(Path.Combine(_dir, "changed-ran")), Is.False);
        }
    }

    [Test]
    public async Task Lifecycle_HookNaoConfiavel_EAuditadoComoUntrusted()
    {
        await WriteRepoHook("echo nope");
        var writer = new RunEventWriter(_db, NullLogger<RunEventWriter>.Instance);
        var svc = NewLifecycleService(writer);
        var run = new ChatRun { Id = "r", ChatId = "c", UserId = "u" };

        await svc.RunAsync(
            "PreToolUse", _dir, run, "shell_exec", null, CancellationToken.None);

        var evt = _db.ChatRunEvents.Single(e => e.RunId == "r" && e.Type == "hook.decision");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(evt.PayloadJson, Does.Contain("\"decision\":\"untrusted\""));
            Assert.That(evt.PayloadJson, Does.Contain("\"trustHash\""));
            Assert.That(evt.PayloadJson, Does.Contain("\"trustScope\""));
        }
    }

    [Test]
    public async Task Lifecycle_FalhaNoTrust_FailClosedSemDerrubarRun()
    {
        await WriteRepoHook("touch \"$OPENWEBUI_PROJECT_DIR/failclosed-ran\"");
        var svc = NewLifecycleService();
        var run = new ChatRun { Id = "r", ChatId = "c", UserId = "u" };
        await _db.DisposeAsync();

        var outcome = await svc.RunAsync(
            "PreToolUse", _dir, run, "shell_exec", null, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Decision, Is.EqualTo(HookDecision.Approve));
            Assert.That(File.Exists(Path.Combine(_dir, "failclosed-ran")), Is.False);
        }
    }

    private async Task WriteRepoHook(string command)
    {
        var dir = Path.Combine(_dir, ".openwebui");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "hooks.json"),
            "{\"hooks\":{\"PreToolUse\":[{\"matcher\":\"shell_.*\",\"hooks\":[{\"type\":\"command\",\"command\":"
            + JsonSerializer.Serialize(command)
            + ",\"timeout\":30}]}]}}");
    }

    private LifecycleHookService NewLifecycleService(RunEventWriter? events = null) =>
        new(new CommandHookRunner(), prompts: null!, events,
            _trust, new ConfigService(_db, TestCache.Create()),
            homeResolver: () => _home);

    private HookTrustService NewTrust(AppDbContext db)
    {
        var config = new ConfigService(db, TestCache.Create());
        return new HookTrustService(config,
            new WorkspaceRepoService(config, new TestHostEnvironment(_dir)));
    }
}
