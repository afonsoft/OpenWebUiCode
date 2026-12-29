using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Inventário executável de contrato das tools built-in registradas em DI
/// (SPEC-20261224-tool-contract-inventory). Não executa as tools reais —
/// apenas inspeciona metadata/specs para cobrir RF-001…RF-003 sem efeitos.
/// </summary>
[TestFixture, NonParallelizable]
public sealed class ToolContractInventoryTests
{
    private static readonly Regex NomeValido = new(
        "^[a-z0-9_]+$", RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));

    private WebApplicationFactory<Program> _factory = null!;
    private string _contentRoot = null!;
    private string _dbPath = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _contentRoot = Path.Join(Path.GetTempPath(), $"owui-contract-host-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_contentRoot);
        _dbPath = TestInfra.NewDbPath("tool-contract-inventory");
        var connectionString = $"Data Source={_dbPath}";
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connectionString)
            .Options;
        await using (var bootstrap = new AppDbContext(options))
        {
            await DatabaseMigrator.MigrateAsync(bootstrap);
        }

        var previousConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Default");
        try
        {
            Environment.SetEnvironmentVariable("ConnectionStrings__Default", connectionString);
            _factory = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(builder => builder.UseContentRoot(_contentRoot));
            _ = _factory.Services;
        }
        finally
        {
            Environment.SetEnvironmentVariable("ConnectionStrings__Default", previousConnectionString);
        }
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _factory.Dispose();
        TestInfra.DeleteDb(_dbPath);
        try
        {
            Directory.Delete(_contentRoot, recursive: true);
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
    public void Inventario_Producao_TemNomesUnicosESpecsProvedorValidos()
    {
        // Covers RF-001/RF-002: inventário real de DI e contrato provider-facing.
        using var scope = _factory.Services.CreateScope();
        var tools = scope.ServiceProvider
            .GetServices<IBuiltinChatTool>()
            .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var registry = scope.ServiceProvider.GetRequiredService<BuiltinToolRegistry>();
        var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(configuration.GetConnectionString("Default"),
                Is.EqualTo($"Data Source={_dbPath}"),
                "o fixture deve isolar o banco sem variáveis de ambiente process-wide");
            Assert.That(tools, Has.Length.GreaterThan(50),
                "o inventário deve vir da composição completa de produção, não de uma lista parcial");
            Assert.That(registry.All.Select(t => t.Name),
                Is.EquivalentTo(tools.Select(t => t.Name)),
                "o registry ativo deve refletir o inventário real registrado em DI");
        }

        var vistos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var falhas = new List<string>();
        foreach (var tool in tools)
        {
            if (!vistos.Add(tool.Name))
            {
                falhas.Add($"{tool.Name}: nome duplicado");
            }
            if (!NomeValido.IsMatch(tool.Name))
            {
                falhas.Add($"{tool.Name}: nome fora de snake_case/provider-safe");
            }
            if (string.IsNullOrWhiteSpace(tool.Description) || tool.Description.Length > 1024)
            {
                falhas.Add($"{tool.Name}: descrição ausente ou acima de 1024 chars");
            }

            string parametersCanonical;
            try
            {
                using var parameters = JsonDocument.Parse(tool.ParametersJson);
                var root = parameters.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    falhas.Add($"{tool.Name}: parameters não são objeto JSON");
                    continue;
                }
                parametersCanonical = JsonSerializer.Serialize(root);
                if (root.TryGetProperty("type", out var type)
                    && type.GetString() is not "object")
                {
                    falhas.Add($"{tool.Name}: parameters.type não é object");
                }
                var propertiesValid = !root.TryGetProperty("properties", out var properties)
                    || properties.ValueKind == JsonValueKind.Object;
                if (!propertiesValid)
                {
                    falhas.Add($"{tool.Name}: properties não é objeto");
                }
                if (root.TryGetProperty("required", out var required))
                {
                    if (required.ValueKind != JsonValueKind.Array
                        || required.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String))
                    {
                        falhas.Add($"{tool.Name}: required não é array de strings");
                    }
                    else if (propertiesValid)
                    {
                        foreach (var requiredName in required.EnumerateArray().Select(x => x.GetString()!))
                        {
                            if (!properties.TryGetProperty(requiredName, out _))
                            {
                                falhas.Add($"{tool.Name}: required '{requiredName}' ausente de properties");
                            }
                        }
                    }
                }
            }
            catch (JsonException ex)
            {
                falhas.Add($"{tool.Name}: ParametersJson malformado ({ex.Message.Split('\n')[0]})");
                continue;
            }

            var synthetic = registry.ToSyntheticTool(tool);
            try
            {
                using var spec = JsonDocument.Parse(synthetic.SpecJson);
                var function = spec.RootElement.GetProperty("function");
                var expectedName = $"builtin_{tool.Name}";
                if (function.GetProperty("name").GetString() != expectedName)
                {
                    falhas.Add($"{tool.Name}: synthetic function.name diverge");
                }
                if (!NomeValido.IsMatch(function.GetProperty("name").GetString()!))
                {
                    falhas.Add($"{tool.Name}: synthetic function.name não é provider-safe");
                }
                if (function.GetProperty("description").GetString() != tool.Description)
                {
                    falhas.Add($"{tool.Name}: synthetic description diverge");
                }
                if (JsonSerializer.Serialize(function.GetProperty("parameters")) != parametersCanonical)
                {
                    falhas.Add($"{tool.Name}: synthetic parameters divergem");
                }
                if (synthetic.RequiresApproval != tool.RequiresApproval)
                {
                    falhas.Add($"{tool.Name}: synthetic RequiresApproval diverge");
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
            {
                falhas.Add($"{tool.Name}: synthetic SpecJson inválido ({ex.Message.Split('\n')[0]})");
            }
        }

        Assert.That(falhas, Is.Empty, string.Join(Environment.NewLine, falhas));
    }

    [Test]
    public void Inventario_Producao_TiersAprovacao_CoerentesComRegistryEPolitica()
    {
        // Covers RF-003: tier declarado, RequiresApproval e resolução efetiva.
        using var scope = _factory.Services.CreateScope();
        var tools = scope.ServiceProvider.GetServices<IBuiltinChatTool>().ToArray();
        var registry = scope.ServiceProvider.GetRequiredService<BuiltinToolRegistry>();

        var falhas = new List<string>();
        foreach (var tool in tools)
        {
            if (!Enum.IsDefined(tool.Tier))
            {
                falhas.Add($"{tool.Name}: tier fora do enum");
            }
            var expectedRequiresApproval = tool.Tier != ApprovalTier.Read;
            if (tool.RequiresApproval != expectedRequiresApproval)
            {
                falhas.Add($"{tool.Name}: RequiresApproval inconsistente com tier {tool.Tier}");
            }

            var synthetic = registry.ToSyntheticTool(tool);
            var effective = ToolApprovalPolicy.TierOf(synthetic, registry);
            if (effective != tool.Tier)
            {
                falhas.Add($"{tool.Name}: política resolveu {effective}, esperado {tool.Tier}");
            }
        }

        var unknown = new Tool
        {
            Name = "unknown",
            Url = "builtin://definitely_unknown_contract_probe",
            RequiresApproval = false,
        };
        if (ToolApprovalPolicy.TierOf(unknown, registry) != ApprovalTier.Exec)
        {
            falhas.Add("builtin desconhecida não caiu fail-closed em Exec");
        }

        Assert.That(falhas, Is.Empty, string.Join(Environment.NewLine, falhas));
    }

    [Test]
    public async Task Inventario_Producao_ToolExecutor_UsaOutputPolicyCentralInjetada()
    {
        // Covers RF-005/AC-06: o executor construído pela DI de produção usa
        // o bound central quando há dono de execução; sem ele o fallback seria
        // o cap legado de 4000 chars, sem handle nem metadata estruturada.
        using var scope = _factory.Services.CreateScope();
        var executor = scope.ServiceProvider.GetRequiredService<ToolExecutor>();
        Assert.That(scope.ServiceProvider.GetService<ToolOutputService>(), Is.Not.Null);

        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var receive = listener.GetContextAsync();
        var large = new string('x', 60 * 1024);
        var tool = new Tool
        {
            Name = "http_contract_probe",
            Url = $"http://127.0.0.1:{port}/call",
            SpecJson = """
                {"type":"function","function":{"name":"http_contract_probe","parameters":{"type":"object"}}}
                """,
            Enabled = true,
        };
        var workspace = Path.Join(_contentRoot, "workspace");
        var uploads = Path.Join(_contentRoot, "uploads");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(uploads);
        var execute = executor.ExecuteAsync(
            [tool], "http_contract_probe", "{}",
            new BuiltinToolContext("u1", "c1", "r1", workspace, uploads),
            CancellationToken.None);

        var http = await receive;
        var bytes = Encoding.UTF8.GetBytes(large);
        http.Response.ContentLength64 = bytes.Length;
        await http.Response.OutputStream.WriteAsync(bytes, CancellationToken.None);
        http.Response.Close();
        var outcome = await execute;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.OutputTruncated, Is.True);
            Assert.That(outcome.OriginalOutputChars, Is.EqualTo(large.Length));
            Assert.That(outcome.Result, Is.Not.Null);
            Assert.That(outcome.Result!.Value.GetProperty("outputHandle").GetString(),
                Does.StartWith("tool-output://"));
        }
    }

    [Test]
    public void Inventario_Producao_SchemasTipados_SaoAplicadosPeloValidadorLocal()
    {
        // Covers RF-004: schema malformado/ausente não pode desligar validação
        // silenciosamente. Cada tool é classificada como validada por probe ou
        // explicitamente sem probe local (schema vazio/tipos não declarados).
        using var scope = _factory.Services.CreateScope();
        var tools = scope.ServiceProvider.GetServices<IBuiltinChatTool>().ToArray();
        var registry = scope.ServiceProvider.GetRequiredService<BuiltinToolRegistry>();

        var validadas = new List<string>();
        var semProbe = new List<string>();
        var falhas = new List<string>();
        foreach (var tool in tools)
        {
            var synthetic = registry.ToSyntheticTool(tool);
            try
            {
                using var spec = JsonDocument.Parse(synthetic.SpecJson);
                var parameters = spec.RootElement
                    .GetProperty("function").GetProperty("parameters");
                if (parameters.TryGetProperty("required", out var required)
                    && required.ValueKind == JsonValueKind.Array
                    && required.GetArrayLength() > 0
                    && ToolSchemaValidator.TryValidateArguments(
                        "{}", synthetic.SpecJson, out _))
                {
                    falhas.Add($"{tool.Name}: '{{}}' passou apesar de required root");
                }
                if (!TryBuildTypeMismatchProbe(parameters, out var probeJson))
                {
                    semProbe.Add(tool.Name);
                    continue;
                }

                var valid = ToolSchemaValidator.TryValidateArguments(
                    probeJson, synthetic.SpecJson, out var error);
                if (valid)
                {
                    falhas.Add($"{tool.Name}: probe de tipo incompatível passou ({probeJson})");
                }
                else
                {
                    validadas.Add(tool.Name);
                    if (string.IsNullOrWhiteSpace(error))
                    {
                        falhas.Add($"{tool.Name}: rejeição sem erro local");
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
            {
                falhas.Add($"{tool.Name}: schema indisponível para validação ({ex.Message.Split('\n')[0]})");
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(validadas, Has.Count.GreaterThan(40),
                "a maioria do inventário deve ter validação local comprovável");
            Assert.That(falhas, Is.Empty, string.Join(Environment.NewLine, falhas)
                + $"{Environment.NewLine}sem probe: {string.Join(',', semProbe)}");
        }
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    /// <summary>
    /// Constrói um probe mínimo com uma propriedade root cujo JSON kind é
    /// incompatível com o `type` declarado no schema. Tipos ausentes ou
    /// schemas sem propriedades simples ficam explicitamente sem probe.
    /// </summary>
    private static bool TryBuildTypeMismatchProbe(JsonElement parameters, out string probeJson)
    {
        probeJson = string.Empty;
        if (!parameters.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (var property in properties.EnumerateObject())
        {
            if (!property.Value.TryGetProperty("type", out var type))
            {
                continue;
            }
            var allowed = type.ValueKind == JsonValueKind.Array
                ? type.EnumerateArray().Select(x => x.GetString()).ToHashSet()
                : [type.GetString()];
            foreach (var (kind, json) in new[]
            {
                ("object", "{}"),
                ("array", "[]"),
                ("boolean", "true"),
                ("number", "1"),
                ("string", "\"probe\""),
            })
            {
                if (!allowed.Contains(kind))
                {
                    probeJson = "{" + JsonSerializer.Serialize(property.Name) + ":" + json + "}";
                    return true;
                }
            }
        }

        return false;
    }
}
