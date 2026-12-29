using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.AspNetCore.Hosting;
using NSubstitute;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261222-secrets-vault-server-only-scope: credenciais de conectores
/// server-only não podem virar variáveis de processo do agente.
/// </summary>
[TestFixture]
public class ServerOnlySecretsTests
{
    private static readonly string[] ExpectedServerScope = ["server"];

    private string _dbPath = null!;
    private string _tmp = null!;

    [SetUp]
    public void SetUp()
    {
        _dbPath = TestInfra.NewDbPath("serveronly");
        _tmp = Path.Join(Path.GetTempPath(), $"serveronly-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tmp);
    }

    [TearDown]
    public void TearDown()
    {
        TestInfra.DeleteDb(_dbPath);
        try { Directory.Delete(_tmp, recursive: true); }
        catch (IOException) { /* best effort */ }
        catch (UnauthorizedAccessException) { /* best effort */ }
    }

    private AppDbContext NewDb()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);
        db.Database.EnsureCreated();
        return db;
    }

    private static UserSecretsService Secrets(AppDbContext db) =>
        new(new ConfigService(db, TestCache.Create()), new TestSecretProtector());

    [Test]
    public void ServerScope_NormalizaCaseEspacos()
    {
        Assert.That(UserSecretsService.NormalizeScopes([" SERVER "]),
            Is.EqualTo(ExpectedServerScope));
    }

    [Test]
    public void ServerScope_MistoComProcesso_EhInvalido()
    {
        Assert.That(UserSecretsService.ValidateScopes(["server", "shell"]),
            Does.Contain("server"));
    }

    [Test]
    public void ServerOnly_AllowsSurface_FalhaFechadoInclusiveSemSurface()
    {
        var secret = new StoredSecret("token", 1, 1, ["server"]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(UserSecretsService.AllowsSurface(secret, UserSecretsService.ShellScope), Is.False);
            Assert.That(UserSecretsService.AllowsSurface(secret, UserSecretsService.EvalScope), Is.False);
            Assert.That(UserSecretsService.AllowsSurface(secret, UserSecretsService.TerminalScope), Is.False);
            Assert.That(UserSecretsService.AllowsSurface(secret, UserSecretsService.ScmScope), Is.False);
            Assert.That(UserSecretsService.AllowsSurface(secret, null), Is.False);
        }
    }

    [Test]
    public async Task SetUserAsync_ComEscopoServer_PersisteValorCriptografadoEMetadata()
    {
        await using var db = NewDb();
        var secrets = Secrets(db);
        const string plaintext = "server-token-123";

        var error = await secrets.SetUserAsync(
            "u1", "GATEWAY_BOT_TESTE", plaintext, ["server"], CancellationToken.None);

        Assert.That(error, Is.Null);
        var stored = (await secrets.GetUserSecretsAsync("u1", CancellationToken.None))["GATEWAY_BOT_TESTE"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stored.Value, Is.EqualTo(plaintext));
            Assert.That(stored.Scopes, Is.EqualTo(ExpectedServerScope));
        }

        var raw = await db.ConfigEntries.AsNoTracking()
            .Where(e => e.Key == "u:u1:secrets")
            .Select(e => e.ValueJson)
            .SingleAsync();
        Assert.That(raw, Does.Not.Contain(plaintext));
        Assert.That(raw, Does.Contain("server"));
    }

    [Test]
    public async Task SetUserAsync_EntradaServerOnly_NaoPodeSerConvertidaParaProcesso()
    {
        await using var db = NewDb();
        var secrets = Secrets(db);
        Assert.That(await secrets.SetUserAsync(
            "u1", "SERVER_LOCKED", "server-value-123", ["server"], CancellationToken.None), Is.Null);

        var conversionError = await secrets.SetUserAsync(
            "u1", "SERVER_LOCKED", "attacker-controlled-123", ["shell"], CancellationToken.None);
        var valueOnlyError = await secrets.SetUserAsync(
            "u1", "SERVER_LOCKED", "rotated-server-value-123", CancellationToken.None);

        var stored = (await secrets.GetUserSecretsAsync("u1", CancellationToken.None))["SERVER_LOCKED"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(conversionError, Is.Not.Null);
            Assert.That(valueOnlyError, Is.Null);
            Assert.That(stored.Value, Is.EqualTo("rotated-server-value-123"));
            Assert.That(stored.Scopes, Is.EqualTo(ExpectedServerScope));
        }
    }

    [Test]
    public async Task AgentEnv_ServerOnly_NaoInjetaMesmoSemSurfaceEAuditaOmissao()
    {
        await using var db = NewDb();
        var secrets = Secrets(db);
        const string plaintext = "server-only-env-123";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await secrets.SetUserAsync(
                    "u1", "SERVER_ONLY", plaintext, ["server"], CancellationToken.None), Is.Null);
            Assert.That(await secrets.SetUserAsync(
                "u1", "LEGACY_ALL", "legacy-value-123", CancellationToken.None), Is.Null);
        }

        var audit = new SecretAccessAuditService(db);
        var envService = new AgentSecretsEnvService(
            secrets,
            new GitHubService(new NullHttpFactory(), new ConfigService(db, TestCache.Create())),
            TestWebHostEnvironment(_tmp),
            audit);
        var env = await envService.BuildAsync("u1", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(env.Vars.ContainsKey("SERVER_ONLY"), Is.False);
            Assert.That(env.Vars["LEGACY_ALL"], Is.EqualTo("legacy-value-123"));
        }
        var events = await db.SecretAccessAudits.AsNoTracking()
            .Where(a => a.UserId == "u1")
            .ToListAsync();
        Assert.That(events.Any(a => a.Action == "server-only-omitted"), Is.True);
        var serialized = string.Join('|', events.Select(a => $"{a.Level}{a.Action}{a.Surface}"));
        Assert.That(serialized, Does.Not.Contain(plaintext));
    }

    [Test]
    public async Task ServerSecretResolver_ConsumerAutorizadoResolveSomenteServerOnlyEAuditaMetadata()
    {
        await using var db = NewDb();
        var secrets = Secrets(db);
        const string plaintext = "brokered-secret-123";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await secrets.SetUserAsync(
                    "u1", "GATEWAY_BOT_BROKER", plaintext, ["server"], CancellationToken.None), Is.Null);
            Assert.That(await secrets.SetUserAsync(
                "u1", "PROCESS_ONLY", "process-secret-123", ["shell"], CancellationToken.None), Is.Null);
        }

        var audit = new SecretAccessAuditService(db);
        var resolver = new ServerSecretResolver(secrets, audit);

        var resolved = await resolver.ResolveAsync(
            ServerSecretConsumers.Gateway, "u1", "GATEWAY_BOT_BROKER", CancellationToken.None);
        var wrongScope = await resolver.ResolveAsync(
            ServerSecretConsumers.Gateway, "u1", "PROCESS_ONLY", CancellationToken.None);
        var missing = await resolver.ResolveAsync(
            ServerSecretConsumers.Gateway, "u1", "MISSING", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved, Is.EqualTo(plaintext));
            Assert.That(wrongScope, Is.Null);
            Assert.That(missing, Is.Null);
        }
        var events = await db.SecretAccessAudits.AsNoTracking()
            .Where(a => a.Action == "server-resolve")
            .ToListAsync();
        Assert.That(events, Has.Count.EqualTo(3));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(events.Any(e => e is
            {
                Consumer: ServerSecretConsumers.Gateway,
                SecretRef: "GATEWAY_BOT_BROKER",
                Result: "resolved",
            }), Is.True);
            Assert.That(events.Any(e => e is
            {
                SecretRef: "PROCESS_ONLY",
                Result: "wrong-scope",
            }), Is.True);
            Assert.That(events.Any(e => e is
            {
                SecretRef: "MISSING",
                Result: "not-found",
            }), Is.True);
            Assert.That(string.Join('|', events.Select(e =>
                $"{e.Consumer}{e.SecretRef}{e.Result}{e.Level}{e.Surface}")),
                Does.Not.Contain(plaintext));
        }
    }

    [Test]
    public async Task ServerSecretResolver_ConsumerForaDaAllowlist_NegaSemLerValorEAudita()
    {
        await using var db = NewDb();
        var secrets = Secrets(db);
        const string plaintext = "denied-secret-123";
        Assert.That(await secrets.SetUserAsync(
            "u1", "GATEWAY_BOT_DENIED", plaintext, ["server"], CancellationToken.None), Is.Null);
        var audit = new SecretAccessAuditService(db);
        var resolver = new ServerSecretResolver(secrets, audit);

        var resolved = await resolver.ResolveAsync(
            "model-payload", "u1", "GATEWAY_BOT_DENIED", CancellationToken.None);

        Assert.That(resolved, Is.Null);
        var auditEvent = await db.SecretAccessAudits.AsNoTracking()
            .SingleAsync(a => a.Action == "server-resolve");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(auditEvent.Consumer, Is.EqualTo("model-payload"));
            Assert.That(auditEvent.SecretRef, Is.EqualTo("GATEWAY_BOT_DENIED"));
            Assert.That(auditEvent.Result, Is.EqualTo("denied"));
        }
    }

    [Test]
    public async Task Backfill_GatewayRefs_LegacyViramServerOnlyDeFormaIdempotente()
    {
        await using var db = NewDb();
        var secrets = Secrets(db);
        const string botValue = "legacy-bot-token-123";
        const string signValue = "legacy-signing-secret-123";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await secrets.SetUserAsync(
                    "u1", "GATEWAY_BOT_ABC12345", botValue, CancellationToken.None), Is.Null);
            Assert.That(await secrets.SetUserAsync(
                "u1", "GATEWAY_SIGN_ABC12345", signValue, CancellationToken.None), Is.Null);
        }

        db.GatewayChannels.Add(new GatewayChannel
        {
            OwnerUserId = "u1",
            Platform = GatewayPlatforms.Slack,
            SecretRef = "GATEWAY_BOT_ABC12345",
            VerificationSecretRef = "GATEWAY_SIGN_ABC12345",
        });
        await db.SaveChangesAsync();
        var backfill = new ServerSecretBackfillService(
            db, secrets, new SecretAccessAuditService(db));

        var first = await backfill.RunAsync(CancellationToken.None);
        var second = await backfill.RunAsync(CancellationToken.None);

        var entries = await secrets.GetUserSecretsAsync("u1", CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.GatewayMarked, Is.EqualTo(2));
            Assert.That(second.GatewayMarked, Is.Zero);
            Assert.That(second.AlreadyServerOnly, Is.GreaterThanOrEqualTo(2));
            Assert.That(entries["GATEWAY_BOT_ABC12345"].Value, Is.EqualTo(botValue));
            Assert.That(entries["GATEWAY_BOT_ABC12345"].Scopes, Is.EqualTo(ExpectedServerScope));
            Assert.That(entries["GATEWAY_SIGN_ABC12345"].Value, Is.EqualTo(signValue));
            Assert.That(entries["GATEWAY_SIGN_ABC12345"].Scopes, Is.EqualTo(ExpectedServerScope));
        }
        var auditRows = await db.SecretAccessAudits.AsNoTracking()
            .Where(a => a.Action == "server-backfill").ToListAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(auditRows, Is.Not.Empty);
            Assert.That(string.Join('|', auditRows.Select(a => $"{a.SecretRef}{a.Result}{a.Consumer}")),
                Does.Not.Contain(botValue).And.Not.Contain(signValue));
        }
    }

    [Test]
    public async Task ServerSecretResolver_VaultCorrompido_FalhaFechadoComErroAuditado()
    {
        await using var db = NewDb();
        db.ConfigEntries.Add(new ConfigEntry
        {
            Key = "u:u1:secrets", ValueJson = "not-json", UpdatedAt = 1,
        });
        await db.SaveChangesAsync();
        var resolver = new ServerSecretResolver(
            Secrets(db), new SecretAccessAuditService(db));

        var resolved = await resolver.ResolveAsync(
            ServerSecretConsumers.Gateway, "u1", "GATEWAY_BOT_CORRUPT",
            CancellationToken.None);

        Assert.That(resolved, Is.Null);
        var audit = await db.SecretAccessAudits.AsNoTracking()
            .SingleAsync(a => a.Action == "server-resolve");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(audit.SecretRef, Is.EqualTo("GATEWAY_BOT_CORRUPT"));
            Assert.That(audit.Result, Is.EqualTo("error"));
        }
    }

    [Test]
    public async Task Backfill_GatewayRefAusenteOuVaultCorrompido_PreservaRegistro()
    {
        await using var db = NewDb();
        db.ConfigEntries.Add(new ConfigEntry
        {
            Key = "u:u1:secrets", ValueJson = "not-json", UpdatedAt = 1,
        });
        db.GatewayChannels.Add(new GatewayChannel
        {
            OwnerUserId = "u1", Platform = GatewayPlatforms.Slack,
            SecretRef = "GATEWAY_BOT_CORRUPT",
        });
        db.GatewayChannels.Add(new GatewayChannel
        {
            OwnerUserId = "u2", Platform = GatewayPlatforms.Slack,
            SecretRef = "GATEWAY_BOT_MISSING",
        });
        await db.SaveChangesAsync();
        var backfill = new ServerSecretBackfillService(
            db, Secrets(db), new SecretAccessAuditService(db));

        var result = await backfill.RunAsync(CancellationToken.None);

        var channelCount = await db.GatewayChannels.CountAsync();
        var auditResults = await db.SecretAccessAudits.AsNoTracking()
            .Where(a => a.Action == "server-backfill")
            .Select(a => a.Result)
            .ToListAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Failed, Is.EqualTo(1));
            Assert.That(result.Missing, Is.EqualTo(1));
            Assert.That(channelCount, Is.EqualTo(2));
            Assert.That(auditResults, Does.Contain("error"));
            Assert.That(auditResults, Does.Contain("not-found"));
        }
    }

    [Test]
    public async Task Backfill_HooksComDadosInvalidos_ContamErroSemApagarPlaintext()
    {
        await using var db = NewDb();
        db.Users.Add(new User
        {
            Id = "u1", Name = "U1", Email = "u1@test.local", Role = "user",
            CreatedAt = 1, UpdatedAt = 1,
        });
        db.Chats.Add(new Chat
        {
            Id = "chat1", UserId = "u1", Title = "hook chat",
            CreatedAt = 1, UpdatedAt = 1,
        });
        db.AutomationHooks.Add(new AutomationHook
        {
            UserId = "u1", ChatId = "chat1", Name = "empty", Secret = string.Empty,
        });
        db.AutomationHooks.Add(new AutomationHook
        {
            UserId = "u1", ChatId = "chat1", Name = "badref",
            Secret = "hook-secret-123", SecretRef = "ref com espaço",
        });
        await db.SaveChangesAsync();
        var backfill = new ServerSecretBackfillService(
            db, Secrets(db), new SecretAccessAuditService(db));

        var result = await backfill.RunAsync(CancellationToken.None);

        var hooks = await db.AutomationHooks.AsNoTracking().ToListAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Failed, Is.EqualTo(2));
            Assert.That(hooks.Select(h => h.Secret), Has.All.Not.Null);
            Assert.That(hooks.Single(h => h.Name == "badref").Secret,
                Is.EqualTo("hook-secret-123"));
        }
    }

    [Test]
    public async Task Backfill_AutomationHookSecret_MigradoParaVaultEPlaintextRemovidoAposVerificacao()
    {
        await using var db = NewDb();
        var secrets = Secrets(db);
        const string plaintext = "hook-hmac-secret-123";
        db.Users.Add(new User
        {
            Id = "u1", Name = "U1", Email = "u1@test.local", Role = "user",
            CreatedAt = 1, UpdatedAt = 1,
        });
        db.Chats.Add(new Chat
        {
            Id = "chat1", UserId = "u1", Title = "hook chat",
            CreatedAt = 1, UpdatedAt = 1,
        });
        var hook = new AutomationHook
        {
            UserId = "u1",
            ChatId = "chat1",
            Name = "hook",
            Secret = plaintext,
        };
        db.AutomationHooks.Add(hook);
        await db.SaveChangesAsync();
        var backfill = new ServerSecretBackfillService(
            db, secrets, new SecretAccessAuditService(db));

        var first = await backfill.RunAsync(CancellationToken.None);
        var hookAfterFirst = await db.AutomationHooks.AsNoTracking().SingleAsync();
        var firstRef = hookAfterFirst.SecretRef;
        var second = await backfill.RunAsync(CancellationToken.None);
        var hookAfterSecond = await db.AutomationHooks.AsNoTracking().SingleAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.HooksMigrated, Is.EqualTo(1));
            Assert.That(second.HooksMigrated, Is.Zero);
            Assert.That(firstRef, Is.Not.Null.And.Not.Empty);
            Assert.That(hookAfterSecond.SecretRef, Is.EqualTo(firstRef));
            Assert.That(hookAfterFirst.Secret, Is.Null);
            Assert.That(hookAfterSecond.Secret, Is.Null);
        }
        var entries = await secrets.GetUserSecretsAsync("u1", CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(entries[firstRef!].Value, Is.EqualTo(plaintext));
            Assert.That(entries[firstRef!].Scopes, Is.EqualTo(ExpectedServerScope));
        }
    }

    [Test]
    public async Task Backfill_HookComVaultCorrompido_PreservaPlaintextEVault()
    {
        await using var db = NewDb();
        const string plaintext = "hook-secret-preserved-123";
        db.ConfigEntries.Add(new ConfigEntry
        {
            Key = "u:u1:secrets", ValueJson = "not-json", UpdatedAt = 1,
        });
        db.Users.Add(new User
        {
            Id = "u1", Name = "U1", Email = "u1@test.local", Role = "user",
            CreatedAt = 1, UpdatedAt = 1,
        });
        db.Chats.Add(new Chat
        {
            Id = "chat1", UserId = "u1", Title = "hook chat",
            CreatedAt = 1, UpdatedAt = 1,
        });
        db.AutomationHooks.Add(new AutomationHook
        {
            UserId = "u1", ChatId = "chat1", Name = "hook", Secret = plaintext,
        });
        await db.SaveChangesAsync();
        var backfill = new ServerSecretBackfillService(
            db, Secrets(db), new SecretAccessAuditService(db));

        var result = await backfill.RunAsync(CancellationToken.None);

        var hook = await db.AutomationHooks.AsNoTracking().SingleAsync();
        var rawVault = await db.ConfigEntries.AsNoTracking()
            .Where(e => e.Key == "u:u1:secrets")
            .Select(e => e.ValueJson)
            .SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Failed, Is.EqualTo(1));
            Assert.That(hook.Secret, Is.EqualTo(plaintext));
            Assert.That(hook.SecretRef, Is.Null);
            Assert.That(rawVault, Is.EqualTo("not-json"));
        }
    }

    private sealed class NullHttpFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private static IWebHostEnvironment TestWebHostEnvironment(string root)
    {
        var env = Substitute.For<IWebHostEnvironment>();
        env.ContentRootPath.Returns(root);
        env.ContentRootFileProvider.Returns(new PhysicalFileProvider(root));
        env.EnvironmentName.Returns("Test");
        return env;
    }
}
