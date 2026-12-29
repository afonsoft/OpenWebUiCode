using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// RF-004 operacional: a migração server-only roda no startup antes do app
/// aceitar tráfego, remove plaintext somente após verificação no vault e é
/// observável por auditoria metadata-only.
/// </summary>
[TestFixture, IsolateEnvironment]
public class ServerOnlyStartupBackfillTests
{
    [Test]
    public async Task Startup_MigraHookLegadoParaVaultAntesDeServir()
    {
        var dbPath = Path.Join(Path.GetTempPath(),
            $"owui-server-backfill-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default",
            $"Data Source={dbPath}");
        const string plaintext = "legacy-startup-hook-secret";
        string hookId;
        try
        {
            await using (var seedDb = new AppDbContext(
                new DbContextOptionsBuilder<AppDbContext>()
                    .UseSqlite($"Data Source={dbPath}").Options))
            {
                await seedDb.Database.MigrateAsync();
                seedDb.Users.Add(new User
                {
                    Id = "u1", Name = "U1", Email = "u1@test.local",
                    Role = "user", CreatedAt = 1, UpdatedAt = 1,
                });
                seedDb.Chats.Add(new Chat
                {
                    Id = "chat1", UserId = "u1", Title = "legacy hook",
                    CreatedAt = 1, UpdatedAt = 1,
                });
                var hook = new AutomationHook
                {
                    UserId = "u1", ChatId = "chat1", Name = "legacy",
                    Secret = plaintext, CreatedAt = 1,
                };
                seedDb.AutomationHooks.Add(hook);
                await seedDb.SaveChangesAsync();
                hookId = hook.Id;
            }

            await using var factory = new WebApplicationFactory<Program>();
            using var client = factory.CreateClient();

            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var migratedHook = await db.AutomationHooks.AsNoTracking()
                .SingleAsync(h => h.Id == hookId);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(migratedHook.Secret, Is.Null);
                Assert.That(migratedHook.SecretRef, Is.Not.Null.And.Not.Empty);
            }

            var secrets = scope.ServiceProvider.GetRequiredService<UserSecretsService>();
            var entries = await secrets.GetUserSecretsAsync("u1", CancellationToken.None);
            var migrated = entries[migratedHook.SecretRef!];
            using (Assert.EnterMultipleScope())
            {
                Assert.That(migrated.Value, Is.EqualTo(plaintext));
                Assert.That(UserSecretsService.IsServerOnly(migrated), Is.True);
            }
            Assert.That(await db.SecretAccessAudits.AnyAsync(a =>
                a.Action == "server-backfill" && a.SecretRef == migratedHook.SecretRef
                && a.Result == "migrated"), Is.True);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ConnectionStrings__Default", null);
            if (File.Exists(dbPath))
            {
                TestInfra.DeleteDb(dbPath);
            }
        }
    }
}
