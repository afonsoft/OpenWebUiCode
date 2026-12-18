using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Sandbox;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261217-hook-sandbox: hooks command entram no bwrap existente com
/// ambiente mínimo (RF-001/RF-002) e sem executar duas vezes no fallback.
/// </summary>
[TestFixture, NonParallelizable] // muta PATH para o bwrap fake
public class HookSandboxTests
{
    private string _dir = string.Empty;
    private string _bin = string.Empty;
    private string? _originalPath;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"hk-sbx-{Guid.NewGuid():N}");
        _bin = Path.Combine(Path.GetTempPath(), $"hk-bin-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        Directory.CreateDirectory(_bin);
        _originalPath = Environment.GetEnvironmentVariable("PATH");
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable("PATH", _originalPath);
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
        if (Directory.Exists(_bin))
        {
            Directory.Delete(_bin, recursive: true);
        }
    }

    private static JsonElement EmptyPayload() =>
        JsonSerializer.SerializeToElement(new { });

    private static HookDefinition Cmd(string command) =>
        new("PreToolUse", null, "command", command, 60, "test");

    private async Task<string> InstallFakeBwrapAsync()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("fake bwrap depende de shell script — só Linux.");
        }
        if (BwrapBuilder.FindBwrap() is not null)
        {
            Assert.Ignore("bwrap real instalado — o fake competiria com ele.");
        }
        var log = Path.Combine(_dir, "bwrap-args.log");
        var envLog = Path.Combine(_dir, "bwrap-env.log");
        var bwrap = Path.Combine(_bin, "bwrap");
        await File.WriteAllTextAsync(bwrap, $"""
            #!/bin/sh
            /usr/bin/env > '{envLog}' 2>/dev/null || true
            printf '%s\n' "$@" > '{log}'
            while [ "$1" != "--" ]; do shift; done
            shift
            exec "$@"
            """);
        if (OperatingSystem.IsLinux())
        {
            File.SetUnixFileMode(bwrap,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Environment.SetEnvironmentVariable("PATH",
            _bin + Path.PathSeparator + (_originalPath ?? string.Empty));
        return log;
    }

    [Test]
    public async Task Runner_ComSandbox_UsaBwrapComAmbienteMinimo()
    {
        // Covers RF-001/RF-002/AC-01/AC-02.
        var log = await InstallFakeBwrapAsync();
        const string name = "OPENWEBUI_TEST_SECRET_SENTINEL";
        const string sentinel = "sentinel-ficticio";
        Environment.SetEnvironmentVariable(name, sentinel);
        try
        {
            var runner = new CommandHookRunner();
            var raw = await runner.ExecAsync(Cmd("printf ok"),
                EmptyPayload(), _dir, "sess-hook", "prompt-hook",
                CancellationToken.None,
                sandboxScope: new SandboxScope([], [], [], [], NetworkEnabled: false));

            Assert.Multiple(() =>
            {
                Assert.That(raw.ExitCode, Is.EqualTo(0));
                Assert.That(raw.Stdout, Is.EqualTo("ok"));
                Assert.That(raw.UsedSandbox, Is.True);
                Assert.That(raw.SandboxMode, Is.EqualTo("sandboxed"));
                Assert.That(File.Exists(log), Is.True);
            });
            var args = await File.ReadAllTextAsync(log);
            Assert.Multiple(() =>
            {
                Assert.That(args, Does.Contain("--clearenv"));
                Assert.That(args, Does.Contain("--unshare-net"));
                Assert.That(args, Does.Contain("--bind\n" + _dir + "\n" + _dir));
                Assert.That(args, Does.Contain("OPENWEBUI_PROJECT_DIR"));
                Assert.That(args, Does.Contain(_dir));
                Assert.That(args, Does.Contain("OPENWEBUI_SESSION_ID"));
                Assert.That(args, Does.Contain("sess-hook"));
                Assert.That(args, Does.Not.Contain(name));
                Assert.That(args, Does.Not.Contain(sentinel));
            });
            var launcherEnv = await File.ReadAllTextAsync(
                Path.Combine(_dir, "bwrap-env.log"));
            Assert.Multiple(() =>
            {
                Assert.That(launcherEnv, Does.Not.Contain(name));
                Assert.That(launcherEnv, Does.Not.Contain(sentinel));
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Test]
    public async Task Service_SandboxEnabled_HookAprovadoExecutaViaBwrap()
    {
        // Covers RF-001/AC-01: lifecycle carrega o SandboxScope da run.
        var log = await InstallFakeBwrapAsync();
        var hookDir = Path.Combine(_dir, ".openwebui");
        Directory.CreateDirectory(hookDir);
        await File.WriteAllTextAsync(Path.Combine(_dir, ".env"), "sentinel-ficticio");
        await File.WriteAllTextAsync(Path.Combine(hookDir, "hooks.json"), """
            {"hooks":{"PreToolUse":[{"hooks":[
              {"type":"command","command":"printf ok"}]}]}}
            """);
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"hook-sandbox-{Guid.NewGuid():N}")
            .Options;
        await using var db = new AppDbContext(opts);
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("Sandbox:Enabled", true, CancellationToken.None);
        var trust = new HookTrustService(config,
            new WorkspaceRepoService(config, new TestHostEnvironment(_dir)));
        var svc = new LifecycleHookService(new CommandHookRunner(),
            prompts: null!, events: null, trust, config,
            homeResolver: () => Path.Combine(_dir, "home"));
        var scope = await trust.ScopeAsync("u", "c", _dir, CancellationToken.None);
        await trust.ApproveAsync("u", scope,
            svc.Resolve(_dir).Select(HookTrustService.HashOf), CancellationToken.None);
        var run = new ChatRun { Id = "r", ChatId = "c", UserId = "u" };

        var outcome = await svc.RunAsync(
            "PreToolUse", _dir, run, "shell_exec", null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Decision, Is.EqualTo(HookDecision.Approve));
            Assert.That(File.Exists(log), Is.True,
                "hook deveria ter passado pelo bwrap fake");
        });
        var args = await File.ReadAllTextAsync(log);
        Assert.That(args, Does.Contain(
            "--ro-bind\n/dev/null\n" + Path.Combine(_dir, ".env")),
            "deny-read default do .env deve entrar no bwrap do hook");
    }

    [Test]
    public async Task Service_SandboxedHook_AuditoriaRegistraModoSandbox()
    {
        // Covers RF-005: hook.decision distingue execução confinada.
        await InstallFakeBwrapAsync();
        var hookDir = Path.Combine(_dir, ".openwebui");
        Directory.CreateDirectory(hookDir);
        await File.WriteAllTextAsync(Path.Combine(hookDir, "hooks.json"), """
            {"hooks":{"PreToolUse":[{"hooks":[
              {"type":"command","command":"printf ok"}]}]}}
            """);
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"hook-sandbox-audit-{Guid.NewGuid():N}")
            .Options;
        await using var db = new AppDbContext(opts);
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("Sandbox:Enabled", true, CancellationToken.None);
        var trust = new HookTrustService(config,
            new WorkspaceRepoService(config, new TestHostEnvironment(_dir)));
        var writer = new RunEventWriter(db, NullLogger<RunEventWriter>.Instance);
        var svc = new LifecycleHookService(new CommandHookRunner(),
            prompts: null!, events: writer, trust, config,
            homeResolver: () => Path.Combine(_dir, "home"));
        var scope = await trust.ScopeAsync("u", "c", _dir, CancellationToken.None);
        await trust.ApproveAsync("u", scope,
            svc.Resolve(_dir).Select(HookTrustService.HashOf), CancellationToken.None);
        var run = new ChatRun { Id = "r", ChatId = "c", UserId = "u" };

        await svc.RunAsync(
            "PreToolUse", _dir, run, "shell_exec", null, CancellationToken.None);

        var evt = db.ChatRunEvents.Single(e =>
            e.RunId == "r" && e.Type == "hook.decision");
        Assert.Multiple(() =>
        {
            Assert.That(evt.PayloadJson, Does.Contain("\"sandboxed\":true"));
            Assert.That(evt.PayloadJson, Does.Contain("\"sandboxMode\":\"sandboxed\""));
        });
    }

    [Test]
    public async Task Service_SandboxDisabled_NaoUsaBwrapEAuditaDisabled()
    {
        // Covers RF-001/RF-005/AC-03: comportamento direto preservado quando off.
        var log = await InstallFakeBwrapAsync();
        var hookDir = Path.Combine(_dir, ".openwebui");
        Directory.CreateDirectory(hookDir);
        await File.WriteAllTextAsync(Path.Combine(hookDir, "hooks.json"), """
            {"hooks":{"PreToolUse":[{"hooks":[
              {"type":"command","command":"printf ok"}]}]}}
            """);
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"hook-sandbox-disabled-{Guid.NewGuid():N}")
            .Options;
        await using var db = new AppDbContext(opts);
        var config = new ConfigService(db, TestCache.Create());
        var trust = new HookTrustService(config,
            new WorkspaceRepoService(config, new TestHostEnvironment(_dir)));
        var writer = new RunEventWriter(db, NullLogger<RunEventWriter>.Instance);
        var svc = new LifecycleHookService(new CommandHookRunner(),
            prompts: null!, events: writer, trust, config,
            homeResolver: () => Path.Combine(_dir, "home"));
        var scope = await trust.ScopeAsync("u", "c", _dir, CancellationToken.None);
        await trust.ApproveAsync("u", scope,
            svc.Resolve(_dir).Select(HookTrustService.HashOf), CancellationToken.None);
        var run = new ChatRun { Id = "r", ChatId = "c", UserId = "u" };

        var outcome = await svc.RunAsync(
            "PreToolUse", _dir, run, "shell_exec", null, CancellationToken.None);

        var evt = db.ChatRunEvents.Single(e =>
            e.RunId == "r" && e.Type == "hook.decision");
        Assert.Multiple(() =>
        {
            Assert.That(outcome.Decision, Is.EqualTo(HookDecision.Approve));
            Assert.That(File.Exists(log), Is.False,
                "sandbox desligada não pode invocar o bwrap");
            Assert.That(evt.PayloadJson, Does.Contain("\"sandboxed\":false"));
            Assert.That(evt.PayloadJson, Does.Contain("\"sandboxMode\":\"disabled\""));
        });
    }

    [Test]
    public async Task Service_LifecycleHookExcluded_NaoUsaBwrapEAuditaExcluded()
    {
        // Covers RF-003/AC-04: escape hatch administrativo explícito.
        var log = await InstallFakeBwrapAsync();
        var hookDir = Path.Combine(_dir, ".openwebui");
        Directory.CreateDirectory(hookDir);
        await File.WriteAllTextAsync(Path.Combine(hookDir, "hooks.json"), """
            {"hooks":{"PreToolUse":[{"hooks":[
              {"type":"command","command":"printf ok"}]}]}}
            """);
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"hook-sandbox-excluded-{Guid.NewGuid():N}")
            .Options;
        await using var db = new AppDbContext(opts);
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("Sandbox:Enabled", true, CancellationToken.None);
        await config.SetAsync("Sandbox:ExcludedTools", new[] { "lifecycle_hook" },
            CancellationToken.None);
        var trust = new HookTrustService(config,
            new WorkspaceRepoService(config, new TestHostEnvironment(_dir)));
        var writer = new RunEventWriter(db, NullLogger<RunEventWriter>.Instance);
        var svc = new LifecycleHookService(new CommandHookRunner(),
            prompts: null!, events: writer, trust, config,
            homeResolver: () => Path.Combine(_dir, "home"));
        var scope = await trust.ScopeAsync("u", "c", _dir, CancellationToken.None);
        await trust.ApproveAsync("u", scope,
            svc.Resolve(_dir).Select(HookTrustService.HashOf), CancellationToken.None);
        var run = new ChatRun { Id = "r", ChatId = "c", UserId = "u" };

        var outcome = await svc.RunAsync(
            "PreToolUse", _dir, run, "shell_exec", null, CancellationToken.None);

        var evt = db.ChatRunEvents.Single(e =>
            e.RunId == "r" && e.Type == "hook.decision");
        Assert.Multiple(() =>
        {
            Assert.That(outcome.Decision, Is.EqualTo(HookDecision.Approve));
            Assert.That(File.Exists(log), Is.False,
                "lifecycle_hook excluído não pode invocar o bwrap");
            Assert.That(evt.PayloadJson, Does.Contain("\"sandboxed\":false"));
            Assert.That(evt.PayloadJson, Does.Contain("\"sandboxMode\":\"excluded\""));
        });
    }

    [Test]
    public async Task Service_ServerAccountHook_TambemUsaSandbox()
    {
        // Covers RF-001/edge: config da conta do servidor é confiável, mas também confinada.
        var log = await InstallFakeBwrapAsync();
        var home = Path.Combine(_dir, "home");
        var configDir = Path.Combine(home, ".config", "openwebui");
        Directory.CreateDirectory(configDir);
        await File.WriteAllTextAsync(Path.Combine(configDir, "hooks.json"), """
            {"hooks":{"PreToolUse":[{"hooks":[
              {"type":"command","command":"printf ok"}]}]}}
            """);
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"hook-sandbox-server-{Guid.NewGuid():N}")
            .Options;
        await using var db = new AppDbContext(opts);
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("Sandbox:Enabled", true, CancellationToken.None);
        var trust = new HookTrustService(config,
            new WorkspaceRepoService(config, new TestHostEnvironment(_dir)));
        var svc = new LifecycleHookService(new CommandHookRunner(),
            prompts: null!, events: null, trust, config,
            homeResolver: () => home);
        var run = new ChatRun { Id = "r", ChatId = "c", UserId = "u" };

        var outcome = await svc.RunAsync(
            "PreToolUse", _dir, run, "shell_exec", null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Decision, Is.EqualTo(HookDecision.Approve));
            Assert.That(File.Exists(log), Is.True,
                "hook da conta do servidor deveria passar pelo bwrap fake");
        });
    }

    [Test]
    public async Task Service_TipoDesconhecido_ComandoContinuaConfinado()
    {
        // Covers RF-001/compat: o runner historicamente trata qualquer tipo
        // não-prompt como command; esses hooks não podem escapar do sandbox.
        var log = await InstallFakeBwrapAsync();
        var hookDir = Path.Combine(_dir, ".openwebui");
        Directory.CreateDirectory(hookDir);
        await File.WriteAllTextAsync(Path.Combine(hookDir, "hooks.json"), """
            {"hooks":{"PreToolUse":[{"hooks":[
              {"type":"shell","command":"printf ok"}]}]}}
            """);
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"hook-sandbox-type-{Guid.NewGuid():N}")
            .Options;
        await using var db = new AppDbContext(opts);
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("Sandbox:Enabled", true, CancellationToken.None);
        var trust = new HookTrustService(config,
            new WorkspaceRepoService(config, new TestHostEnvironment(_dir)));
        var svc = new LifecycleHookService(new CommandHookRunner(),
            prompts: null!, events: null, trust, config,
            homeResolver: () => Path.Combine(_dir, "home"));
        var scope = await trust.ScopeAsync("u", "c", _dir, CancellationToken.None);
        await trust.ApproveAsync("u", scope,
            svc.Resolve(_dir).Select(HookTrustService.HashOf), CancellationToken.None);
        var run = new ChatRun { Id = "r", ChatId = "c", UserId = "u" };

        var outcome = await svc.RunAsync(
            "PreToolUse", _dir, run, "shell_exec", null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Decision, Is.EqualTo(HookDecision.Approve));
            Assert.That(File.Exists(log), Is.True,
                "tipo desconhecido executa como command e deve usar o bwrap fake");
        });
    }

    [Test]
    public async Task Service_PromptHookComSandboxEnabled_NaoRecebeModoDeProcesso()
    {
        // Covers RF-001/RF-005/AC-06: prompt hook não vira processo nem herda
        // metadado de sandbox de um command hook do mesmo evento.
        await InstallFakeBwrapAsync();
        var hookDir = Path.Combine(_dir, ".openwebui");
        Directory.CreateDirectory(hookDir);
        await File.WriteAllTextAsync(Path.Combine(hookDir, "hooks.json"), """
            {"hooks":{"PreToolUse":[
              {"hooks":[{"type":"prompt","prompt":"check"}]},
              {"hooks":[{"type":"command","command":"printf ok"}]}]}}
            """);
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"hook-sandbox-prompt-{Guid.NewGuid():N}")
            .Options;
        await using var db = new AppDbContext(opts);
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("Sandbox:Enabled", true, CancellationToken.None);
        await config.SetAsync("hooks.promptModel", "m", CancellationToken.None);
        var roles = new ModelRoleResolver(db, config,
            _ => Task.FromResult(new List<ModelInfo>()),
            NullLogger<ModelRoleResolver>.Instance);
        var prompts = new PromptHookEvaluator(roles, config,
            (req, uid, ct) => Task.FromResult(new ProviderCompletion(
                "approve", [], "[]")));
        var trust = new HookTrustService(config,
            new WorkspaceRepoService(config, new TestHostEnvironment(_dir)));
        var writer = new RunEventWriter(db, NullLogger<RunEventWriter>.Instance);
        var svc = new LifecycleHookService(new CommandHookRunner(),
            prompts, events: writer, trust, config,
            homeResolver: () => Path.Combine(_dir, "home"));
        var scope = await trust.ScopeAsync("u", "c", _dir, CancellationToken.None);
        await trust.ApproveAsync("u", scope,
            svc.Resolve(_dir).Select(HookTrustService.HashOf), CancellationToken.None);
        var run = new ChatRun { Id = "r", ChatId = "c", UserId = "u" };

        await svc.RunAsync(
            "PreToolUse", _dir, run, "shell_exec", null, CancellationToken.None);

        var events = db.ChatRunEvents
            .Where(e => e.RunId == "r" && e.Type == "hook.decision")
            .OrderBy(e => e.Seq)
            .ToList();
        Assert.Multiple(() =>
        {
            Assert.That(events, Has.Count.EqualTo(2));
            Assert.That(events[0].PayloadJson, Does.Contain("\"type\":\"prompt\""));
            Assert.That(events[0].PayloadJson, Does.Contain("\"sandboxed\":false"));
            Assert.That(events[0].PayloadJson, Does.Contain("\"sandboxMode\":null"));
            Assert.That(events[1].PayloadJson, Does.Contain("\"type\":\"command\""));
            Assert.That(events[1].PayloadJson, Does.Contain("\"sandboxMode\":\"sandboxed\""));
        });
    }

    [Test]
    public async Task Service_SemBwrap_FallbackDiretoAuditaDegraded()
    {
        // Covers RF-004/RF-005/AC-05: sem bwrap o hook executa uma vez e a
        // auditoria deixa explícito que não houve confinamento.
        if (BwrapBuilder.FindBwrap() is not null)
        {
            Assert.Ignore("requer ausência de bwrap real no ambiente.");
        }
        Environment.SetEnvironmentVariable("PATH", _bin);
        var hookDir = Path.Combine(_dir, ".openwebui");
        Directory.CreateDirectory(hookDir);
        await File.WriteAllTextAsync(Path.Combine(hookDir, "hooks.json"), """
            {"hooks":{"PreToolUse":[{"hooks":[
              {"type":"command","command":"printf ok"}]}]}}
            """);
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"hook-sandbox-degraded-{Guid.NewGuid():N}")
            .Options;
        await using var db = new AppDbContext(opts);
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("Sandbox:Enabled", true, CancellationToken.None);
        var trust = new HookTrustService(config,
            new WorkspaceRepoService(config, new TestHostEnvironment(_dir)));
        var writer = new RunEventWriter(db, NullLogger<RunEventWriter>.Instance);
        var svc = new LifecycleHookService(new CommandHookRunner(),
            prompts: null!, events: writer, trust, config,
            homeResolver: () => Path.Combine(_dir, "home"));
        var scope = await trust.ScopeAsync("u", "c", _dir, CancellationToken.None);
        await trust.ApproveAsync("u", scope,
            svc.Resolve(_dir).Select(HookTrustService.HashOf), CancellationToken.None);
        var run = new ChatRun { Id = "r", ChatId = "c", UserId = "u" };

        var outcome = await svc.RunAsync(
            "PreToolUse", _dir, run, "shell_exec", null, CancellationToken.None);

        var evt = db.ChatRunEvents.Single(e =>
            e.RunId == "r" && e.Type == "hook.decision");
        Assert.Multiple(() =>
        {
            Assert.That(outcome.Decision, Is.EqualTo(HookDecision.Approve));
            Assert.That(evt.PayloadJson, Does.Contain("\"sandboxed\":false"));
            Assert.That(evt.PayloadJson, Does.Contain("\"sandboxMode\":\"degraded\""));
        });
    }

    [Test]
    public async Task Runner_TimeoutDentroDoSandbox_MataHookComoNaoBloqueante()
    {
        // Covers edge case: timeout dentro do sandbox mata a árvore e preserva metadado.
        await InstallFakeBwrapAsync();
        var runner = new CommandHookRunner();
        var hook = new HookDefinition("PreToolUse", null, "command",
            "sleep 2", 1, "test");

        var raw = await runner.ExecAsync(hook,
            EmptyPayload(), _dir, null, null, CancellationToken.None,
            sandboxScope: new SandboxScope([], [], [], [], NetworkEnabled: false));

        Assert.Multiple(() =>
        {
            Assert.That(raw.TimedOut, Is.True);
            Assert.That(raw.ExitCode, Is.EqualTo(-1));
            Assert.That(raw.UsedSandbox, Is.True);
            Assert.That(raw.SandboxMode, Is.EqualTo("sandboxed"));
        });
    }

    [Test]
    public async Task Runner_SemBwrap_FallbackDiretoComModoDegraded()
    {
        // Covers RF-004/AC-05: ausência do bwrap degrada sem bloquear o hook.
        if (BwrapBuilder.FindBwrap() is not null)
        {
            Assert.Ignore("requer ausência de bwrap real no ambiente.");
        }
        Environment.SetEnvironmentVariable("PATH", _bin);
        var runner = new CommandHookRunner();

        var raw = await runner.ExecAsync(Cmd("printf ok"),
            EmptyPayload(), _dir, null, null, CancellationToken.None,
            sandboxScope: new SandboxScope([], [], [], [], NetworkEnabled: false));

        Assert.Multiple(() =>
        {
            Assert.That(raw.ExitCode, Is.EqualTo(0));
            Assert.That(raw.Stdout, Is.EqualTo("ok"));
            Assert.That(raw.UsedSandbox, Is.False);
            Assert.That(raw.SandboxMode, Is.EqualTo("degraded"));
        });
    }

    [Test]
    public async Task Service_UntrustedComSandboxEnabled_NaoInvocaBwrap()
    {
        // Covers AC-07: trust continua fail-closed antes de qualquer processo.
        var log = await InstallFakeBwrapAsync();
        var hookDir = Path.Combine(_dir, ".openwebui");
        Directory.CreateDirectory(hookDir);
        await File.WriteAllTextAsync(Path.Combine(hookDir, "hooks.json"), """
            {"hooks":{"PreToolUse":[{"hooks":[
              {"type":"command","command":"printf ok"}]}]}}
            """);
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"hook-sandbox-untrusted-{Guid.NewGuid():N}")
            .Options;
        await using var db = new AppDbContext(opts);
        var config = new ConfigService(db, TestCache.Create());
        await config.SetAsync("Sandbox:Enabled", true, CancellationToken.None);
        var trust = new HookTrustService(config,
            new WorkspaceRepoService(config, new TestHostEnvironment(_dir)));
        var svc = new LifecycleHookService(new CommandHookRunner(),
            prompts: null!, events: null, trust, config,
            homeResolver: () => Path.Combine(_dir, "home"));
        var run = new ChatRun { Id = "r", ChatId = "c", UserId = "u" };

        var outcome = await svc.RunAsync(
            "PreToolUse", _dir, run, "shell_exec", null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Decision, Is.EqualTo(HookDecision.Approve));
            Assert.That(File.Exists(log), Is.False,
                "hook untrusted não pode chegar ao bwrap");
        });
    }

    [Test]
    public async Task Runner_BwrapFalhaSpawn_FallbackExecutaUmaVez()
    {
        // Covers RF-004/AC-05: falha antes do spawn não executa o hook duas vezes.
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("execução POSIX depende de Linux.");
        }
        if (BwrapBuilder.FindBwrap() is not null)
        {
            Assert.Ignore("bwrap real instalado — não simula falha de spawn.");
        }
        var bwrap = Path.Combine(_bin, "bwrap");
        await File.WriteAllTextAsync(bwrap, "not executable");
        Environment.SetEnvironmentVariable("PATH",
            _bin + Path.PathSeparator + (_originalPath ?? string.Empty));
        var countFile = Path.Combine(_dir, "count");
        var runner = new CommandHookRunner();

        var raw = await runner.ExecAsync(Cmd(
            $"echo x >> '{countFile}'; printf ok"),
            EmptyPayload(), _dir, null, null, CancellationToken.None,
            sandboxScope: new SandboxScope([], [], [], [], NetworkEnabled: false));

        Assert.Multiple(() =>
        {
            Assert.That(raw.ExitCode, Is.EqualTo(0));
            Assert.That(raw.Stdout, Is.EqualTo("ok"));
            Assert.That(raw.UsedSandbox, Is.False);
            Assert.That(raw.SandboxMode, Is.EqualTo("spawn-fallback"));
            Assert.That(File.Exists(countFile), Is.True);
            Assert.That(File.ReadAllLines(countFile), Has.Length.EqualTo(1));
        });
    }

}
