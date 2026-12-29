using Microsoft.EntityFrameworkCore;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261220-secrets-vault-hardening: formato v2, compatibilidade v1,
/// migração lazy por escrita e falha closed para ciphertext inválido.
/// </summary>
[TestFixture]
public class SecretsVaultHardeningUnitTests
{
    private string _dbPath = null!;

    [SetUp]
    public void SetUp() => _dbPath = TestInfra.NewDbPath("secvault");

    [TearDown]
    public void TearDown() => TestInfra.DeleteDb(_dbPath);

    private AppDbContext NewDb()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);
        db.Database.EnsureCreated();
        return db;
    }

    [Test]
    public async Task Vault_NovoSecret_NaoPersistePlaintextMasResolveEmMemoria()
    {
        await using var db = NewDb();
        var cfg = new ConfigService(db, TestCache.Create());
        var svc = new UserSecretsService(cfg, new TestSecretProtector());
        const string plaintext = "token-super-secreto-123";

        Assert.That(await svc.SetUserAsync("u1", "API_TOKEN", plaintext, CancellationToken.None), Is.Null);

        var rawJson = await db.ConfigEntries.AsNoTracking()
            .Where(e => e.Key == "u:u1:secrets")
            .Select(e => e.ValueJson)
            .SingleAsync();
        Assert.That(rawJson, Does.Not.Contain(plaintext));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rawJson, Does.Contain("protection"));
            Assert.That((await svc.ResolveValuesAsync("u1", CancellationToken.None))["API_TOKEN"],
                Is.EqualTo(plaintext));
        }
    }

    [Test]
    public async Task Vault_UpdateDoNivel_MigraLegadoPlaintext()
    {
        await using var db = NewDb();
        const string legacy = "legado-em-claro-123";
        const string updated = "novo-em-claro-456";
        db.ConfigEntries.Add(new ConfigEntry
        {
            Key = "u:u1:secrets",
            ValueJson = "{\"LEGACY\":{\"value\":\"" + legacy + "\",\"createdAt\":1,\"updatedAt\":1}}",
            UpdatedAt = 1,
        });
        await db.SaveChangesAsync();

        var cfg = new ConfigService(db, TestCache.Create());
        var svc = new UserSecretsService(cfg, new TestSecretProtector());
        Assert.That(await svc.SetUserAsync("u1", "NOVO", updated, CancellationToken.None), Is.Null);

        var rawJson = await db.ConfigEntries.AsNoTracking()
            .Where(e => e.Key == "u:u1:secrets")
            .Select(e => e.ValueJson)
            .SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rawJson, Does.Not.Contain(legacy));
            Assert.That(rawJson, Does.Not.Contain(updated));
        }

        var resolved = await svc.ResolveValuesAsync("u1", CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved["LEGACY"], Is.EqualTo(legacy));
            Assert.That(resolved["NOVO"], Is.EqualTo(updated));
        }
    }

    [Test]
    public async Task Vault_Reencrypt_MigraRecriptografaEPreservaEntradaIlegivel()
    {
        await using var db = NewDb();
        var protector = new TestSecretProtector();
        const string legacy = "legado-reencrypt-unit";
        const string valid = "valor-bom-123";
        const string brokenCipher = "ciphertext-corrompido";
        var validCipher = protector.Protect(valid);
        db.ConfigEntries.Add(new ConfigEntry
        {
            Key = "u:u1:secrets",
            ValueJson = "{\"LEGACY\":{\"value\":\"" + legacy + "\",\"createdAt\":1,\"updatedAt\":1}"
                + ",\"VALID\":{\"value\":\"" + validCipher + "\",\"createdAt\":1,\"updatedAt\":1,\"protection\":\"v2:aspnet-dataprotection\"}"
                + ",\"BROKEN\":{\"value\":\"" + brokenCipher + "\",\"createdAt\":1,\"updatedAt\":1,\"protection\":\"v2:aspnet-dataprotection\"}}",
            UpdatedAt = 1,
        });
        await db.SaveChangesAsync();

        var svc = new UserSecretsService(new ConfigService(db, TestCache.Create()), protector);
        var result = await svc.ReencryptAllAsync(CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Levels, Is.EqualTo(1));
            Assert.That(result.Migrated, Is.EqualTo(1));
            Assert.That(result.Reencrypted, Is.EqualTo(1));
            Assert.That(result.Failed, Is.EqualTo(1));
        }
        var rawJson = await db.ConfigEntries.AsNoTracking()
            .Where(e => e.Key == "u:u1:secrets")
            .Select(e => e.ValueJson)
            .SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rawJson, Does.Not.Contain(legacy));
            Assert.That(rawJson, Does.Not.Contain(valid));
            Assert.That(rawJson, Does.Not.Contain(validCipher));
            Assert.That(rawJson, Does.Contain(brokenCipher));
        }
    }

    [Test]
    public async Task Vault_FormatoDesconhecido_FalhaClosedSemExporValor()
    {
        await using var db = NewDb();
        db.ConfigEntries.Add(new ConfigEntry
        {
            Key = "u:u1:secrets",
            ValueJson = "{\"K\":{\"value\":\"payload-ilegivel\",\"createdAt\":1,\"updatedAt\":1,\"protection\":\"v99\"}}",
            UpdatedAt = 1,
        });
        await db.SaveChangesAsync();

        var svc = new UserSecretsService(new ConfigService(db, TestCache.Create()), new TestSecretProtector());
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await svc.ResolveValuesAsync("u1", CancellationToken.None));
        Assert.That(ex!.Message, Does.Not.Contain("payload-ilegivel"));
    }

    [Test]
    public async Task Vault_CiphertextInvalido_FalhaClosedSemExporValor()
    {
        await using var db = NewDb();
        db.ConfigEntries.Add(new ConfigEntry
        {
            Key = "u:u1:secrets",
            ValueJson = "{\"K\":{\"value\":\"ciphertext-adulterado\",\"createdAt\":1,\"updatedAt\":1,\"protection\":\"v2:aspnet-dataprotection\"}}",
            UpdatedAt = 1,
        });
        await db.SaveChangesAsync();

        var svc = new UserSecretsService(new ConfigService(db, TestCache.Create()), new TestSecretProtector());
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await svc.ResolveValuesAsync("u1", CancellationToken.None));
        Assert.That(ex!.Message, Does.Not.Contain("ciphertext-adulterado"));
    }
}
