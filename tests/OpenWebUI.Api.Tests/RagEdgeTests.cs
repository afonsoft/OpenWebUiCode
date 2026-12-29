using Microsoft.Extensions.Caching.Hybrid;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using NUnit.Framework;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>Branches de erro e borda do RagService (chunking, search e retrieval) e do DatabaseMigrator.</summary>
[TestFixture, IsolateEnvironment]
public class RagEdgeTests
{
    private string _dbPath = null!;
    private HybridCache _mc1 = null!;
    private HybridCache _mc2 = null!;
    private HybridCache _mc3 = null!;

    [SetUp]
    public void SetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-rag-{Guid.NewGuid():N}.db");
        _mc1 = TestCache.Create();
        _mc2 = TestCache.Create();
        _mc3 = TestCache.Create();
    }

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

    /// <summary>Cria o contexto com o schema completo (necessário para os testes de RAG).</summary>
    private async Task<AppDbContext> CreateContextAsync()
    {
        var db = CreateContext();
        await db.Database.EnsureCreatedAsync();
        return db;
    }
    private RagService NewRag(AppDbContext db) =>
        new(db, new EmbeddingService(new StubHttpClientFactory(), new ConfigService(db, _mc2)), new ConfigService(db, _mc3), new StubHttpClientFactory());

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private static FileEntry NewFile(string? text) => new()
    {
        UserId = "u1",
        Filename = "doc.txt",
        ExtractedText = text,
    };

    private static EmbeddingChunk NewChunk(string fileId, string text, string embeddingJson) =>
        new()
        {
            UserId = "u1",
            FileId = fileId,
            ChunkIndex = 0,
            Text = text,
            EmbeddingJson = embeddingJson,
            CreatedAt = 1,
        };

    // ---------- RagService ----------

    [Test]
    public void Chunk_TextoVazioOuEspacos_RetornaVazio()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(RagService.ChunkText(""), Is.Empty);
            Assert.That(RagService.ChunkText("   "), Is.Empty);
        }
    }

    [Test]
    public void Chunk_PrefereLimiteDeFraseOuParagrafo()
    {
        // Frase termina em ~930 dentro da metade final da janela de 1000.
        var text = new string('a', 930) + ". " + new string('b', 1500);
        var chunks = RagService.ChunkText(text, chunkSize: 1000, overlap: 100);

        using (Assert.EnterMultipleScope())
        {
            // O primeiro chunk corta no fim da frase (pos 931), não em 1000.
            Assert.That(chunks[0], Has.Length.EqualTo(931));
            Assert.That(chunks[0], Does.EndWith("."));
            // A próxima janela recomeça dentro da sobreposição e cobre o resto.
            Assert.That(chunks[^1], Does.Contain("bbb"));
        }
    }

    [Test]
    public void Chunk_SemLimite_CortaNoTamanhoMaximo()
    {
        // Sem pontuação/parágrafo: comportamento anterior de janela fixa.
        var text = new string('a', 2500);
        var chunks = RagService.ChunkText(text, chunkSize: 1000, overlap: 100);
        Assert.That(chunks[0], Has.Length.EqualTo(1000));
    }

    [Test]
    public void Chunk_ComOverlap_RespeitaTamanhoESobreposicao()
    {
        var text = new string('a', 2500);
        var chunks = RagService.ChunkText(text, chunkSize: 1000, overlap: 100);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(chunks, Has.Count.EqualTo(3));
            Assert.That(chunks[0], Has.Length.EqualTo(1000));
            // step = 900: chunks em 0, 900 e 1800 — o último cobre os 700 restantes.
            Assert.That(chunks[2], Has.Length.EqualTo(700));
            Assert.That(chunks[1][0], Is.EqualTo(text[900]));
        }
    }

    [Test]
    public async Task Index_ArquivoVazioOuBinario_RetornaFalse()
    {
        await using var db = await CreateContextAsync();
        var rag = NewRag(db);

        // Arquivo binário não tem ExtractedText extraído.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await rag.IndexFileAsync(NewFile(null)), Is.False);
            Assert.That(await rag.IndexFileAsync(NewFile("   ")), Is.False);
        }
        Assert.That(await db.EmbeddingChunks.CountAsync(), Is.Zero);
    }
    /// <summary>Zera as conexões: o default aponta para localhost:11434 e um
    /// Ollama real no host tornaria o teste dependente do ambiente.</summary>
    private async Task SeedSemConexoesAsync(AppDbContext db) =>
        await new ConfigService(db, _mc1)
            .SetAsync("connections", new ConnectionsConfig([], [], []));

    [Test]
    public async Task Index_SemProviderDeEmbedding_RetornaFalse()
    {
        await using var db = await CreateContextAsync();
        await SeedSemConexoesAsync(db);
        var rag = NewRag(db);

        // Sem conexões configuradas, EmbedAsync devolve null e nada é indexado.
        var indexed = await rag.IndexFileAsync(NewFile("conteudo de texto suficiente"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(indexed, Is.False);
            Assert.That(await db.EmbeddingChunks.CountAsync(), Is.Zero);
        }
    }

    [Test]
    public async Task Search_ColecaoVazia_RetornaNull()
    {
        await using var db = await CreateContextAsync();
        var rag = NewRag(db);

        var result = await rag.SearchAsync("u1", [1f, 0f], null);
        Assert.That(result, Is.Null);
    }

    [Test]
    public async Task Search_EmbeddingVazio_IgnoraChunkERetornaNull()
    {
        await using var db = await CreateContextAsync();
        var rag = NewRag(db);
        db.EmbeddingChunks.Add(NewChunk("f1", "texto", "[]"));
        await db.SaveChangesAsync();

        var result = await rag.SearchAsync("u1", [1f, 0f], null);
        Assert.That(result, Is.Null);
    }

    [Test]
    public async Task Search_EscopoOutroArquivo_RetornaNull()
    {
        await using var db = await CreateContextAsync();
        var rag = NewRag(db);
        db.EmbeddingChunks.Add(NewChunk("f1", "texto", "[1.0,0.0]"));
        await db.SaveChangesAsync();

        var result = await rag.SearchAsync("u1", [1f, 0f], ["f2"]);
        Assert.That(result, Is.Null);

        // Escopo correto retorna o contexto montado.
        var hit = await rag.SearchAsync("u1", [1f, 0f], ["f1"]);
        Assert.That(hit, Does.Contain("Contexto recuperado").And.Contain("texto"));
    }

    [Test]
    public async Task Search_OrdenaPorSimilaridadeERespeitaBudget()
    {
        await using var db = await CreateContextAsync();
        var rag = NewRag(db);
        // Budget apertado: cabe o chunk mais similar mas o segundo estoura.
        rag.ContextBudget = 120;
        db.EmbeddingChunks.Add(NewChunk("f1", "chunk distante " + new string('f', 60), "[0.0,1.0]"));
        db.EmbeddingChunks.Add(NewChunk("f1", "chunk proximo " + new string('p', 60), "[1.0,0.0]"));
        await db.SaveChangesAsync();

        // Query alinhada ao segundo chunk: ele entra primeiro; o budget
        // pequeno corta o restante (branch do break no budget).
        var result = await rag.SearchAsync("u1", [1f, 0f], null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Does.Contain("chunk proximo"));
            Assert.That(result, Does.Not.Contain("chunk distante"));
        }
    }

    [Test]
    public async Task Retrieve_SemProvider_RetornaNull()
    {
        await using var db = await CreateContextAsync();
        await SeedSemConexoesAsync(db);
        var rag = NewRag(db);
        db.EmbeddingChunks.Add(NewChunk("f1", "texto", "[1.0,0.0]"));
        await db.SaveChangesAsync();

        // Sem provider, nem a query vira embedding: retrieval devolve null
        // e o chamador cai no fallback de texto integral.
        var result = await rag.RetrieveAsync("u1", "pergunta", null);
        Assert.That(result, Is.Null);
    }

    [Test]
    public async Task RemoveFileChunks_RemoveSomenteDoArquivo()
    {
        await using var db = await CreateContextAsync();
        var rag = NewRag(db);
        db.EmbeddingChunks.Add(NewChunk("f1", "a", "[1.0]"));
        db.EmbeddingChunks.Add(NewChunk("f2", "b", "[1.0]"));
        await db.SaveChangesAsync();

        await rag.RemoveFileChunksAsync("f1");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await db.EmbeddingChunks.CountAsync(), Is.EqualTo(1));
            Assert.That(await db.EmbeddingChunks.SingleAsync(), Is.Not.Null);
        }
    }

    [Test]
    public void L2Norm_ECosine_VetoresConhecidos()
    {
        // [3,4] tem norma 5; cosseno de [1,0] x [0,1] é 0 (ortogonais)
        // e de [1,0] x [1,0] é 1 (idênticos).
        using (Assert.EnterMultipleScope())
        {
            Assert.That(RagService.L2Norm([3f, 4f]), Is.EqualTo(5.0).Within(1e-6));
            Assert.That(RagService.Cosine([1f, 0f], [0f, 1f]), Is.EqualTo(0).Within(1e-6));
            Assert.That(RagService.Cosine([1f, 0f], [1f, 0f]), Is.EqualTo(1).Within(1e-6));
            // Norma 0 (query/chunk degenerado) devolve 0 em vez de NaN.
            Assert.That(RagService.Cosine([0f, 0f], [1f, 0f]), Is.Zero);
        }
    }

    [Test]
    public async Task VectorRank_NormaPersistidaEFallback_LegadoSemNorma()
    {
        await using var db = await CreateContextAsync();
        var rag = NewRag(db);
        // Chunk legado sem norma (0): cai no cálculo em memória via L2Norm(b).
        db.EmbeddingChunks.Add(NewChunk("f1", "legado", "[0.0,1.0]"));
        // Chunk novo com norma persistida — deve vir primeiro no ranking.
        var novo = NewChunk("f1", "novo", "[1.0,0.0]");
        novo.EmbeddingNorm = 1.0;
        db.EmbeddingChunks.Add(novo);
        await db.SaveChangesAsync();

        var ranked = await rag.VectorRankAsync("u1", [1f, 0f], null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ranked, Has.Count.EqualTo(2));
            Assert.That(ranked[0].chunk.Text, Is.EqualTo("novo"));
            Assert.That(ranked[0].score, Is.GreaterThan(ranked[1].score));
        }
    }

    [Test]
    public async Task HybridRank_CombinaCossenoEBm25()
    {
        await using var db = await CreateContextAsync();
        var rag = NewRag(db);
        var proximo = NewChunk("f1", "pagamento boleto pix", "[1.0,0.0]");
        proximo.EmbeddingNorm = 1.0;
        db.EmbeddingChunks.Add(proximo);
        db.EmbeddingChunks.Add(NewChunk("f1", "receita de bolo", "[0.0,1.0]"));
        await db.SaveChangesAsync();

        var ranked = await rag.HybridRankAsync(
            "u1", "pagamento boleto", [1f, 0f], null,
            RetrievalConfig.Default with { HybridWeight = 0.5 });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ranked, Has.Count.EqualTo(2));
            Assert.That(ranked[0].chunk.Text, Does.Contain("pagamento"));
        }
    }

    // ---------- DatabaseMigrator ----------

    [Test]
    public async Task Migrate_DbJaNaVersaoAtual_IdempotenteSemDuplicarHistorico()
    {
        await using var db = CreateContext();
        await DatabaseMigrator.MigrateAsync(db);
        await DatabaseMigrator.MigrateAsync(db);

        var applied = await db.Database.GetAppliedMigrationsAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied.Count(), Is.EqualTo(db.Database.GetMigrations().Count()));
            Assert.That(await db.Database.GetPendingMigrationsAsync(), Is.Empty);
        }
    }

    [Test]
    public async Task Migrate_DbMigradoComDados_PreservaRegistros()
    {
        await using (var db = CreateContext())
        {
            await DatabaseMigrator.MigrateAsync(db);
            db.Users.Add(new User
            {
                Name = "Persistente",
                Email = "persistente@rag.local",
                PasswordHash = "x",
                Role = "user",
            });
            await db.SaveChangesAsync();
        }

        // Segunda execução no mesmo banco: nada a migrar e dados intactos.
        await using (var db = CreateContext())
        {
            await DatabaseMigrator.MigrateAsync(db);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(await db.Users.CountAsync(), Is.EqualTo(1));
                Assert.That(await db.Database.GetPendingMigrationsAsync(), Is.Empty);
            }
        }
    }

    [Test]
    public async Task Migrate_BaseLegada_AplicaMigracoesPosterioresPreservandoDados()
    {
        // A base pré-migrations corresponde ao snapshot InitialSchema sem
        // __EFMigrationsHistory; migrações posteriores devem ser aplicadas.
        await using (var legacy = CreateContext())
        {
            await legacy.Database.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>()
                .MigrateAsync("20261001211231_InitialSchema");
            await legacy.Database.ExecuteSqlRawAsync(
                "DROP TABLE IF EXISTS \"__EFMigrationsHistory\"");
            await legacy.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"Users\" (\"Id\",\"Name\",\"Email\",\"PasswordHash\",\"Role\",\"SettingsJson\",\"CreatedAt\",\"UpdatedAt\") VALUES ('u1','Legado','legado@rag.local','x','admin','{{}}',1,1)");
        }

        await using var db = CreateContext();
        await DatabaseMigrator.MigrateAsync(db);

        var applied = await db.Database.GetAppliedMigrationsAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied.Count(), Is.EqualTo(db.Database.GetMigrations().Count()));
            Assert.That(await db.Users.CountAsync(), Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Migrate_ArquivoVazioExistente_CriaSchemaCompleto()
    {
        // Arquivo criado vazio (sem nenhuma tabela): segue o caminho normal,
        // sem baseline, aplicando todas as migrações.
        await File.WriteAllBytesAsync(_dbPath, []);

        await using var db = CreateContext();
        await DatabaseMigrator.MigrateAsync(db);

        var tables = new List<string>();
        var connection = db.Database.GetDbConnection();
        await connection.OpenAsync();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type='table'";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }
        await connection.CloseAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tables, Does.Contain("Users"));
            Assert.That(tables, Does.Contain("__EFMigrationsHistory"));
            Assert.That(await db.Database.GetPendingMigrationsAsync(), Is.Empty);
        }
    }
}
