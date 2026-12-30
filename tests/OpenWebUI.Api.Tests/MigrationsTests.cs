using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NUnit.Framework;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Api.Tests;

/// <summary>Testes do baseline de migrações EF Core (SPEC-20261001-ef-migrations).</summary>
[TestFixture, IsolateEnvironment]
public class MigrationsTests
{
    private string _dbPath = null!;

    [SetUp]
    public void SetUp() =>
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-migrations-{Guid.NewGuid():N}.db");

    [TearDown]
    public void TearDown()
    {
        if (File.Exists(_dbPath))
        {
            TestInfra.DeleteDb(_dbPath);
        }
    }

    private AppDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);

    private static string[] Tables(AppDbContext db)
    {
        var tables = new List<string>();
        var connection = db.Database.GetDbConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type='table'";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            tables.Add(reader.GetString(0));
        }
        connection.Close();
        return [.. tables];
    }

    [Test]
    // Covers RF-001: base nova sobe com schema completo via migrations.
    public async Task Migrate_BancoNovo_CriaSchemaCompleto()
    {
        await using var db = CreateContext();
        await DatabaseMigrator.MigrateAsync(db);

        var tables = Tables(db);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tables, Does.Contain("Users"));
            Assert.That(tables, Does.Contain("Chats"));
            Assert.That(tables, Does.Contain("__EFMigrationsHistory"));
        }
    }

    [Test]
    public async Task Migrate_BancoNovo_CriaIndicesDasMigrations()
    {
        // Índices cujas colunas foram extraídas para campos static readonly
        // (CA1861) continuam criados com os mesmos nomes/colunas.
        await using var db = CreateContext();
        await DatabaseMigrator.MigrateAsync(db);

        var indexes = new List<string>();
        var connection = db.Database.GetDbConnection();
        await connection.OpenAsync();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type='index'";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                indexes.Add(reader.GetString(0));
            }
        }
        await connection.CloseAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(indexes, Does.Contain("IX_RepoWikiPages_RepoSlug_Slug"),
                "índice do RepoWiki ausente");
            Assert.That(indexes, Does.Contain("IX_RepoWikiSuggestions_Status_CreatedAt"),
                "índice de suggestions ausente");
        }
    }

    [Test]
    public async Task Migrate_BaseLegadaPreMigrations_AplicaMigracoesPosteriores()
    {
        const string initialMigration = "20261001211231_InitialSchema";
        await using (var legacy = CreateContext())
        {
            await legacy.Database.GetService<IMigrator>()
                .MigrateAsync(initialMigration);
            await legacy.Database.ExecuteSqlRawAsync(
                "DROP TABLE IF EXISTS \"__EFMigrationsHistory\"");
        }

        await using var db = CreateContext();
        await DatabaseMigrator.MigrateAsync(db);

        var pending = await db.Database.GetPendingMigrationsAsync();
        var hasSecretRef = await ColumnExistsAsync(db, "AutomationHooks", "SecretRef");
        var hasConsumer = await ColumnExistsAsync(db, "SecretAccessAudits", "Consumer");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pending, Is.Empty);
            Assert.That(hasSecretRef, Is.True);
            Assert.That(hasConsumer, Is.True);
        }
    }

    private static async Task<bool> ColumnExistsAsync(
        AppDbContext db, string table, string column)
    {
        var connection = db.Database.GetDbConnection();
        var wasOpen = connection.State == System.Data.ConnectionState.Open;
        if (!wasOpen)
        {
            await connection.OpenAsync();
        }
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name='{column}'";
            return Convert.ToInt64(await command.ExecuteScalarAsync()) > 0;
        }
        finally
        {
            if (!wasOpen)
            {
                await connection.CloseAsync();
            }
        }
    }

    [Test]
    public async Task Migrate_RollbackServerOnly_HookMigradoNaoViraWebhookSemAssinatura()
    {
        await using (var db = CreateContext())
        {
            await DatabaseMigrator.MigrateAsync(db);
            var user = new Domain.User
            {
                Name = "Rollback", Email = "rollback@test.local",
                PasswordHash = "x", Role = "admin",
            };
            var chat = new Domain.Chat { UserId = user.Id, Title = "rollback" };
            db.Users.Add(user);
            db.Chats.Add(chat);
            db.AutomationHooks.Add(new Domain.AutomationHook
            {
                UserId = user.Id,
                ChatId = chat.Id,
                Name = "signed hook",
                Secret = null,
                SecretRef = "HOOK_SIGN_ROLLBACK",
                CreatedAt = 1,
            });
            await db.SaveChangesAsync();

            await db.Database.GetService<IMigrator>()
                .MigrateAsync("20261221125455_SlackGatewayPairingRevoked");
        }

        await using var connection = new SqliteConnection($"Data Source={_dbPath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT \"Secret\" FROM \"AutomationHooks\" LIMIT 1";
        var secret = await command.ExecuteScalarAsync() as string;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(secret, Is.Not.Null);
            Assert.That(secret!, Has.Length.GreaterThanOrEqualTo(32));
        }
    }

    [Test]
    // Covers RF-002: base legada pré-migrations é baselinada em InitialSchema, migrada e preservada.
    public async Task Migrate_BancoLegado_FazBaselineSemRecriar()
    {
        await using (var legacy = CreateContext())
        {
            await legacy.Database.GetService<IMigrator>()
                .MigrateAsync("20261001211231_InitialSchema");
            await legacy.Database.ExecuteSqlRawAsync(
                "DROP TABLE IF EXISTS \"__EFMigrationsHistory\"");
            await legacy.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"Users\" (\"Id\",\"Name\",\"Email\",\"PasswordHash\",\"Role\",\"SettingsJson\",\"CreatedAt\",\"UpdatedAt\") VALUES ('u1','Legado','legado@test.local','x','admin','{{}}',1,1)");
        }

        await using var db = CreateContext();
        await DatabaseMigrator.MigrateAsync(db);
        await DatabaseMigrator.MigrateAsync(db); // idempotente

        var tables = Tables(db);
        var userCount = await db.Users.CountAsync();
        var pending = await db.Database.GetPendingMigrationsAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tables, Does.Contain("__EFMigrationsHistory"));
            Assert.That(userCount, Is.EqualTo(1));
            Assert.That(pending, Is.Empty);
        }
    }
}
