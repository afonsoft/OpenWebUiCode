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
        Assert.Multiple(() =>
        {
            Assert.That(tables, Does.Contain("Users"));
            Assert.That(tables, Does.Contain("Chats"));
            Assert.That(tables, Does.Contain("__EFMigrationsHistory"));
        });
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

        Assert.Multiple(async () =>
        {
            Assert.That(await db.Database.GetPendingMigrationsAsync(), Is.Empty);
            Assert.That(await ColumnExistsAsync(db, "AutomationHooks", "SecretRef"), Is.True);
            Assert.That(await ColumnExistsAsync(db, "SecretAccessAudits", "Consumer"), Is.True);
        });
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
        Assert.Multiple(async () =>
        {
            Assert.That(tables, Does.Contain("__EFMigrationsHistory"));
            Assert.That(await db.Users.CountAsync(), Is.EqualTo(1));
            Assert.That(await db.Database.GetPendingMigrationsAsync(), Is.Empty);
        });
    }
}
