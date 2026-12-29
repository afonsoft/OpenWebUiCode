using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Tools;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261223-rich-output-accounting: readers ricos reportam
/// truncamento real dos caps internos sem inferência pelo texto visível.
/// </summary>
[TestFixture]
public sealed class ReadRichOutputAccountingTests
{
    private string _workspace = null!;
    private BuiltinToolContext _ctx = null!;

    private static JsonElement Args(string json) =>
        JsonDocument.Parse(json).RootElement;

    private static JsonElement Metadata(BuiltinToolResult result)
    {
        Assert.That(result.Result, Is.Not.Null);
        return JsonSerializer.SerializeToElement(result.Result);
    }

    [SetUp]
    public void SetUp()
    {
        _workspace = Path.Join(Path.GetTempPath(), $"owui-rich-accounting-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspace);
        _ctx = new BuiltinToolContext("u1", "c1", "r1", _workspace, "/tmp/up");
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_workspace, true);

    private async Task MakeZipWithEntriesAsync(string name, int entries)
    {
        var full = Path.Join(_workspace, name);
        await using var fs = File.Create(full);
        await using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        for (var i = 0; i < entries; i++)
        {
            zip.CreateEntry($"entry-{i:000}.txt");
        }
    }

    private async Task MakeZipWithMemberAsync(string name, int memberBytes)
    {
        var full = Path.Join(_workspace, name);
        await using var fs = File.Create(full);
        await using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        var entry = zip.CreateEntry("big.txt");
        await using var stream = await entry.OpenAsync(CancellationToken.None);
        var payload = Encoding.ASCII.GetBytes(new string('x', memberBytes));
        await stream.WriteAsync(payload, CancellationToken.None);
    }

    [Test]
    public async Task Archive_ListaNoCapExato_NaoMarcaTruncamento()
    {
        await MakeZipWithEntriesAsync("exact.zip", 500);
        var result = await new ReadArchiveBuiltinTool().ExecuteAsync(
            Args("""{"path":"exact.zip"}"""), _ctx, CancellationToken.None);

        var meta = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("count").GetInt32(), Is.EqualTo(500));
            Assert.That(meta.GetProperty("total").GetInt32(), Is.EqualTo(500));
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.False);
            Assert.That(meta.GetProperty("partialResult").GetBoolean(), Is.True);
        }
    }

    [Test]
    public async Task Archive_ListaAcimaDoCap_MarcaTruncamentoComTotal()
    {
        await MakeZipWithEntriesAsync("overflow.zip", 501);
        var result = await new ReadArchiveBuiltinTool().ExecuteAsync(
            Args("""{"path":"overflow.zip"}"""), _ctx, CancellationToken.None);

        var meta = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("count").GetInt32(), Is.EqualTo(500));
            Assert.That(meta.GetProperty("total").GetInt32(), Is.EqualTo(501));
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("partialResult").GetBoolean(), Is.True);
        }
    }

    [Test]
    public async Task Archive_MembroNoCapExato_NaoMarcaTruncamento()
    {
        await MakeZipWithMemberAsync("member-exact.zip", 64 * 1024);
        var result = await new ReadArchiveBuiltinTool().ExecuteAsync(
            Args("""{"path":"member-exact.zip","member":"big.txt"}"""), _ctx, CancellationToken.None);

        var meta = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.False);
            Assert.That(meta.GetProperty("originalBytes").GetInt64(), Is.EqualTo(64 * 1024));
            Assert.That(meta.GetProperty("partialResult").GetBoolean(), Is.True);
        }
    }

    [Test]
    public async Task Archive_MembroAcimaDoCap_MarcaTruncamentoComTamanhoBytes()
    {
        await MakeZipWithMemberAsync("member-overflow.zip", 64 * 1024 + 1);
        var result = await new ReadArchiveBuiltinTool().ExecuteAsync(
            Args("""{"path":"member-overflow.zip","member":"big.txt"}"""), _ctx, CancellationToken.None);

        var meta = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("originalBytes").GetInt64(), Is.EqualTo(64 * 1024 + 1));
            Assert.That(meta.GetProperty("capBytes").GetInt32(), Is.EqualTo(64 * 1024));
            Assert.That(meta.GetProperty("partialResult").GetBoolean(), Is.True);
        }
    }

    private async Task MakeTablesDbAsync(string name, int tableCount)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Join(_workspace, name),
        }.ToString();
        await using var conn = new SqliteConnection(cs);
        await conn.OpenAsync(CancellationToken.None);
        for (var i = 0; i < tableCount; i++)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"CREATE TABLE t{i:000} (id INTEGER PRIMARY KEY);";
            await cmd.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    [Test]
    public async Task Sqlite_CemTabelasExatas_NaoMarcaTruncamento()
    {
        await MakeTablesDbAsync("tables-exact.db", 100);
        var result = await new ReadSqliteBuiltinTool().ExecuteAsync(
            Args("""{"path":"tables-exact.db"}"""), _ctx, CancellationToken.None);

        var meta = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("count").GetInt32(), Is.EqualTo(100));
            Assert.That(meta.GetProperty("total").GetInt32(), Is.EqualTo(100));
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.False);
            Assert.That(meta.GetProperty("partialResult").GetBoolean(), Is.True);
        }
    }

    [Test]
    public async Task Sqlite_TabelasAcimaDoCap_MarcaTruncamentoComTotalReal()
    {
        await MakeTablesDbAsync("tables-overflow.db", 101);
        var result = await new ReadSqliteBuiltinTool().ExecuteAsync(
            Args("""{"path":"tables-overflow.db"}"""), _ctx, CancellationToken.None);

        var meta = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("count").GetInt32(), Is.EqualTo(100));
            Assert.That(meta.GetProperty("total").GetInt32(), Is.EqualTo(101));
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("partialResult").GetBoolean(), Is.True);
        }
    }

    private async Task MakeWideDbAsync(string name, int rows, int columns)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Join(_workspace, name),
        }.ToString();
        await using var conn = new SqliteConnection(cs);
        await conn.OpenAsync(CancellationToken.None);

        var definitions = string.Join(", ", Enumerable.Range(0, columns).Select(i => $"c{i} INTEGER"));
        await using var create = conn.CreateCommand();
        create.CommandText = $"CREATE TABLE wide ({definitions});";
        await create.ExecuteNonQueryAsync(CancellationToken.None);

        var names = string.Join(", ", Enumerable.Range(0, columns).Select(i => $"c{i}"));
        for (var row = 0; row < rows; row++)
        {
            var values = string.Join(", ", Enumerable.Range(0, columns).Select(i => row + i));
            await using var insert = conn.CreateCommand();
            insert.CommandText = $"INSERT INTO wide ({names}) VALUES ({values});";
            await insert.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    [Test]
    public async Task Sqlite_SelectNoCapExato_NaoMarcaTruncamento()
    {
        await MakeWideDbAsync("select-exact.db", rows: 200, columns: 20);
        var result = await new ReadSqliteBuiltinTool().ExecuteAsync(
            Args("""{"path":"select-exact.db","query":"SELECT * FROM wide ORDER BY c0"}"""),
            _ctx, CancellationToken.None);

        var meta = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("rows").GetInt32(), Is.EqualTo(200));
            Assert.That(meta.GetProperty("rowTruncated").GetBoolean(), Is.False);
            Assert.That(meta.GetProperty("columns").GetInt32(), Is.EqualTo(20));
            Assert.That(meta.GetProperty("totalColumns").GetInt32(), Is.EqualTo(20));
            Assert.That(meta.GetProperty("columnTruncated").GetBoolean(), Is.False);
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.False);
            Assert.That(meta.GetProperty("partialResult").GetBoolean(), Is.True);
        }
    }

    [Test]
    public async Task Sqlite_SelectAcimaDosCaps_MarcaLinhasEColunasOmitidas()
    {
        await MakeWideDbAsync("select-overflow.db", rows: 201, columns: 21);
        var result = await new ReadSqliteBuiltinTool().ExecuteAsync(
            Args("""{"path":"select-overflow.db","query":"SELECT * FROM wide ORDER BY c0"}"""),
            _ctx, CancellationToken.None);

        var meta = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("rows").GetInt32(), Is.EqualTo(200));
            Assert.That(meta.GetProperty("rowTruncated").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("columns").GetInt32(), Is.EqualTo(20));
            Assert.That(meta.GetProperty("totalColumns").GetInt32(), Is.EqualTo(21));
            Assert.That(meta.GetProperty("columnTruncated").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(meta.GetProperty("partialResult").GetBoolean(), Is.True);
        }
    }

    [Test]
    public async Task Sqlite_SelectSemLinhas_MetadataNaoTrunca()
    {
        await MakeWideDbAsync("select-empty.db", rows: 0, columns: 2);
        var result = await new ReadSqliteBuiltinTool().ExecuteAsync(
            Args("""{"path":"select-empty.db","query":"SELECT * FROM wide"}"""),
            _ctx, CancellationToken.None);

        Assert.That(result.Text, Is.EqualTo("Query retornou 0 linhas."));
        var meta = Metadata(result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta.GetProperty("rows").GetInt32(), Is.Zero);
            Assert.That(meta.GetProperty("truncated").GetBoolean(), Is.False);
        }
    }

    [Test]
    public async Task Sqlite_QueryInvalida_NaoFabricaTruncamento()
    {
        await MakeWideDbAsync("select-error.db", rows: 1, columns: 2);
        var result = await new ReadSqliteBuiltinTool().ExecuteAsync(
            Args("""{"path":"select-error.db","query":"SELECT * FROM missing"}"""),
            _ctx, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.StartWith("Erro SQLite:"));
            Assert.That(result.Result, Is.Null);
        }
    }
}
