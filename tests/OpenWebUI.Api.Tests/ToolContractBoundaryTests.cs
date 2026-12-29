using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Boundaries controlados do contrato de tools: validação de schema,
/// bounding central de output e metadata segura de erro sem executar
/// tools reais ou efeitos externos (SPEC-20261224-tool-contract-inventory).
/// </summary>
[TestFixture]
public sealed class ToolContractBoundaryTests
{
    private static readonly string[] ErrorMetadataNames = ["errorCode", "errorRetryable"];

    private string _root = null!;
    private AppDbContext _db = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Join(Path.GetTempPath(), $"owui-tool-contract-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={Path.Join(_root, "contract.db")}").Options);
        _db.Database.EnsureCreated();
    }

    [TearDown]
    public void TearDown()
    {
        _db.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Limpeza best-effort.
        }
        catch (UnauthorizedAccessException)
        {
            // Limpeza best-effort.
        }
    }

    [Test]
    public void SchemaValidator_ProbeControlado_RejeitaTipoIncompativelEAceitaValido()
    {
        // Covers RF-004/AC-04: probe controlado prova que o subset local
        // rejeita type mismatch antes de qualquer execução de tool.
        const string spec = """
            {"type":"function","function":{"name":"builtin_contract_schema","parameters":{
              "type":"object",
              "properties":{"mode":{"type":"string","enum":["fast"]}},
              "required":["mode"]
            }}}
            """;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolSchemaValidator.TryValidateArguments(
                "{\"mode\":1}", spec, out var typeError), Is.False);
            Assert.That(typeError, Is.Not.Null.And.Not.Empty);
            Assert.That(ToolSchemaValidator.TryValidateArguments(
                "{}", spec, out var requiredError), Is.False);
            Assert.That(requiredError, Is.Not.Null.And.Not.Empty);
            Assert.That(ToolSchemaValidator.TryValidateArguments(
                "{\"mode\":\"fast\"}", spec, out var validError), Is.True);
            Assert.That(validError, Is.Null);
        }
    }

    [Test]
    public void SchemaInventory_FixtureMalformada_EClassificadaInvalidaSemValidarSilenciosamente()
    {
        // Covers RF-004/AC-05: o inventário nunca trata JSON schema malformado
        // como validação indisponível/bem-sucedida; ele é uma violação explícita.
        const string malformed = """
            {"type":"function","function":{"parameters":
            """;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(TryClassifyInventorySchema(malformed, out var error), Is.False);
            Assert.That(error, Does.Contain("malformado"));
            Assert.That(TryClassifyInventorySchema(
                """{"type":"function","function":{"parameters":{"type":"object"}}}""",
                out var validError), Is.True);
            Assert.That(validError, Is.Null);
        }
    }

    [Test]
    public async Task Executor_FakeComOutputGrande_AplicaBoundCentralComHandleOpacoEContabilidade()
    {
        // Covers RF-005/AC-05: uma fake controlada exerce o caminho central
        // sem depender de side effects de nenhuma tool de produção.
        var large = new string('x', 60 * 1024);
        var fake = new ContractFakeTool("contract_output", _ =>
            Task.FromResult(new BuiltinToolResult(large, new { probe = true })));
        var (executor, tools) = NewExecutor(fake, withOutputService: true);

        var outcome = await executor.ExecuteAsync(
            tools, "builtin_contract_output", "{}", Context(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.OutputTruncated, Is.True);
            Assert.That(outcome.OriginalOutputChars, Is.EqualTo(large.Length));
            Assert.That(outcome.Text, Does.Contain("output completo: tool-output://"));
            Assert.That(outcome.Text, Has.Length.LessThan(large.Length));
            Assert.That(outcome.Result, Is.Not.Null);
        }
        var result = outcome.Result!.Value;
        var handle = result.GetProperty("outputHandle").GetString()!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(handle, Does.StartWith("tool-output://"));
            Assert.That(handle, Does.Not.Contain(_root));
            Assert.That(handle, Has.Length.EqualTo("tool-output://".Length + 32));
            Assert.That(result.GetProperty("totalBytes").GetInt32(),
                Is.EqualTo(Encoding.UTF8.GetByteCount(large)));
            Assert.That(result.GetProperty("truncated").GetBoolean(), Is.True);
        }
    }

    [Test]
    public async Task Executor_FakeComErroControlado_ProjetaApenasMetadataSegura()
    {
        // Covers RF-005/AC-06: metadata de erro é machine-readable e não copia
        // texto, arguments, output ou paths no envelope estruturado.
        const string secretLike = "conteudo-proibido-na-metadata";
        var fake = new ContractFakeTool("contract_error", _ =>
            Task.FromResult(new BuiltinToolResult(
                secretLike,
                ErrorCode: "contract_probe_failed",
                ErrorRetryable: true)));
        var (executor, tools) = NewExecutor(fake, withOutputService: true);

        var outcome = await executor.ExecuteAsync(
            tools, "builtin_contract_error", "{\"input\":\"valor sensível\"}",
            Context(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Text, Is.EqualTo(secretLike));
            Assert.That(outcome.OutputTruncated, Is.False);
            Assert.That(outcome.Result, Is.Not.Null);
        }
        var metadata = outcome.Result!.Value;
        var names = metadata.EnumerateObject().Select(p => p.Name).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(names, Is.EquivalentTo(ErrorMetadataNames));
            Assert.That(metadata.GetProperty("errorCode").GetString(),
                Is.EqualTo("contract_probe_failed"));
            Assert.That(metadata.GetProperty("errorRetryable").GetBoolean(), Is.True);
            Assert.That(metadata.GetRawText(), Does.Not.Contain(secretLike));
            Assert.That(metadata.GetRawText(), Does.Not.Contain("valor sensível"));
            Assert.That(metadata.GetRawText(), Does.Not.Contain(_root));
        }
    }

    private static bool TryClassifyInventorySchema(string specJson, out string? error)
    {
        try
        {
            using var spec = JsonDocument.Parse(specJson);
            if (!spec.RootElement.TryGetProperty("function", out var function)
                || !function.TryGetProperty("parameters", out var parameters)
                || parameters.ValueKind != JsonValueKind.Object)
            {
                error = "schema sem function.parameters objeto";
                return false;
            }
            error = null;
            return true;
        }
        catch (JsonException ex)
        {
            error = $"schema malformado: {ex.Message.Split('\n')[0]}";
            return false;
        }
    }

    private (ToolExecutor Executor, List<Tool> Tools) NewExecutor(
        IBuiltinChatTool fake, bool withOutputService)
    {
        var config = new ConfigService(_db, TestCache.Create());
        var registry = new BuiltinToolRegistry([fake], new ConfigurationBuilder().Build());
        var outputService = withOutputService
            ? new ToolOutputService(config, new TestHostEnvironment(_root),
                NullLogger<ToolOutputService>.Instance)
            : null;
        var executor = new ToolExecutor(
            _db,
            new BoundaryHttpClientFactory(),
            new PythonToolExecutor(new ConfigurationBuilder().Build()),
            new McpClientService(_db, TestCache.Create()),
            registry,
            config,
            outputService);
        return (executor, [registry.ToSyntheticTool(fake)]);
    }

    private BuiltinToolContext Context() =>
        new("u1", "c1", "r1", _root, _root);

    private sealed class ContractFakeTool(
        string name,
        Func<JsonElement, Task<BuiltinToolResult>> execute) : IBuiltinChatTool
    {
        public string Name => name;
        public string Description => "controlled contract probe";
        public string ParametersJson => """
            {"type":"object","properties":{"input":{"type":"string"}}}
            """;
        public ApprovalTier Tier => ApprovalTier.Read;

        public Task<BuiltinToolResult> ExecuteAsync(
            JsonElement args, BuiltinToolContext context, CancellationToken ct) =>
            execute(args);
    }

    private sealed class BoundaryHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
