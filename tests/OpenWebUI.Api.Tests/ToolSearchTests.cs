using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Tools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261031-tool-search-deferred: split opt-in (RF-001/RF-005),
/// índice leve (RF-002), tool_search (RF-003), merge por-run (RF-004) e
/// invariantes — chamada direta em deferida bloqueia; busca nunca expõe
/// tools fora do permitido.
/// </summary>
[TestFixture]
[NonParallelizable]
public class ToolSearchTests
{
    private static Tool BuiltinTool(string name, string desc = "",
        string parameters = "{\"type\":\"object\",\"properties\":{}}") => new()
    {
        Id = $"builtin:{name}",
        Name = name,
        Description = desc,
        Url = $"builtin://{name}",
        SpecJson = "{\"type\":\"function\",\"function\":{\"name\":\"builtin_" + name
            + "\",\"description\":\"" + desc
            + "\",\"parameters\":" + parameters + "}}",
    };

    private static Tool McpTool(string server, string name) => new()
    {
        Id = $"mcp:{server}:{name}",
        Name = name,
        Description = $"MCP {name}",
        Url = $"mcp://{server}/{name}",
        SpecJson = "{\"type\":\"function\",\"function\":{\"name\":\"mcp__" + server
            + "__" + name + "\",\"description\":\"" + name
            + "\",\"parameters\":{\"type\":\"object\",\"properties\":{}}}}",
    };

    private static ToolIndexService IndexWith(params (string K, string V)[] kv)
    {
        var cfg = new ConfigurationBuilder()
            .AddInMemoryCollection(kv
                .Select(p => new KeyValuePair<string, string?>(p.K, p.V)))
            .Build();
        return new ToolIndexService(cfg);
    }

    private static AppDbContext NewDb()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"toolsearch-{Guid.NewGuid():N}")
            .Options;
        var db = new AppDbContext(opts);
        db.Database.EnsureCreated();
        return db;
    }

    [Test]
    public void Split_Optin_VazioNaoDefereNada()
    {
        var index = IndexWith();
        var tools = new List<Tool>
            { BuiltinTool("file_read"), BuiltinTool("file_write") };
        Assert.That(index.SplitDeferred(tools), Is.Empty);
    }

    private static readonly string[] Expected = new[] { "file_read", "file_grep" };

    [Test]
    public void Split_CsvDefereNomeados_NuncaLoaderOuModo()
    {
        var index = IndexWith(("BuiltinTools:Deferred",
            "file_read, builtin:file_grep, builtin_tool_search, plan_exit"));
        var tools = new List<Tool>
        {
            BuiltinTool("file_read"), BuiltinTool("file_grep"),
            BuiltinTool("file_write"), BuiltinTool("tool_search"),
            BuiltinTool("plan_exit"), BuiltinTool("run_result"),
        };
        var deferred = index.SplitDeferred(tools);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deferred.Select(t => t.Name),
                Is.EquivalentTo(Expected));
            Assert.That(deferred.Any(t => t.Name == "tool_search"
                || t.Name == "plan_exit" || t.Name == "run_result"),
                Is.False, "loader/modo/result nunca deferidos");
        }
    }

    [Test]
    public void Split_McpAcimaDoThreshold_DefereForaDoCore()
    {
        var index = IndexWith(
            ("BuiltinTools:McpDeferThreshold", "2"),
            ("BuiltinTools:McpCore", "core1"));
        var tools = new List<Tool>
        {
            McpTool("core1", "a"), McpTool("s2", "b"), McpTool("s3", "c"),
            BuiltinTool("file_read"),
        };
        var deferred = index.SplitDeferred(tools);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deferred, Has.Count.EqualTo(2));
            Assert.That(deferred.All(t => t.Url.StartsWith("mcp://s")),
                Is.True, "servidores s2/s3 deferidos; core1 e builtins ficam");
        }
    }

    [Test]
    public void Index_BlocoLeve_ComCapEMaisN()
    {
        var index = IndexWith();
        var many = Enumerable.Range(0, 70)
            .Select(i => BuiltinTool($"tool_{i}", $"desc {i}")).ToList();
        var block = ToolIndexService.BuildIndex(many);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block, Does.Contain("## Available on demand"));
            Assert.That(block, Does.Contain("builtin_tool_0: desc 0"));
            Assert.That(block, Does.Contain("…and 10 more"));
            Assert.That(ToolIndexService.BuildIndex([]), Is.Null);
        }
    }

    [Test]
    public async Task ToolSearch_CarregaMatch_EExcluiJaCarregadas()
    {
        var db = NewDb();
        var state = new DeferredToolState();
        var index = IndexWith();
        var events = new RunEventWriter(db,
            NullLogger<RunEventWriter>.Instance);
        var tool = new ToolSearchBuiltinTool(state, events);

        state.Set("run1", "chat1",
            new[] { BuiltinTool("file_read", "read files"),
                BuiltinTool("file_grep", "search files") });

        var args = JsonDocument.Parse("""{"query":"file","limit":5}""")
            .RootElement;
        var ctx = new BuiltinToolContext("u1", "chat1", "run1", "/tmp", "/tmp");
        var result = await tool.ExecuteAsync(args, ctx, default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("builtin_file_read"));
            Assert.That(result.Text, Does.Contain("builtin_file_grep"));
            Assert.That(state.Deferred("run1"), Is.Empty,
                "ambas promovidas a loaded");
            Assert.That(state.Loaded("run1"), Has.Count.EqualTo(2));
        }
    }

    [Test]
    public async Task ToolSearch_SemMatch_InformativeSemCarregar()
    {
        var db = NewDb();
        var state = new DeferredToolState();
        var index = IndexWith();
        var events = new RunEventWriter(db,
            NullLogger<RunEventWriter>.Instance);
        var tool = new ToolSearchBuiltinTool(state, events);
        state.Set("run1", null, new[] { BuiltinTool("file_read") });

        var args = JsonDocument.Parse("""{"query":"zzz"}""").RootElement;
        var ctx = new BuiltinToolContext("u1", null, "run1", "/tmp", "/tmp");
        var result = await tool.ExecuteAsync(args, ctx, default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("No deferred tools match"));
            Assert.That(state.Deferred("run1"), Has.Count.EqualTo(1),
                "não carrega nada sem match");
        }
    }

    [Test]
    public async Task ToolSearch_SemDeferral_AvisaQueTudoJaEstaCore()
    {
        var db = NewDb();
        var state = new DeferredToolState();
        var events = new RunEventWriter(db,
            NullLogger<RunEventWriter>.Instance);
        var tool = new ToolSearchBuiltinTool(state, events);
        var args = JsonDocument.Parse("""{"query":"file"}""").RootElement;
        var ctx = new BuiltinToolContext("u1", null, "runX", "/tmp", "/tmp");
        var result = await tool.ExecuteAsync(args, ctx, default);
        Assert.That(result.Text, Does.Contain("No deferred tools"));
    }


    [Test]
    public void BlindCall_JsonValido_CarregaSchemaERetornaRetryEstruturado()
    {
        // Covers RF-001/RF-002/AC-01: a blind call não executa; ela carrega
        // o schema e devolve retryToolCall=true sem copiar arguments.
        var state = new DeferredToolState();
        var read = BuiltinTool("file_read", parameters:
            """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""");
        state.Set("r1", "c1", [read]);

        var outcome = DeferredToolReissue.TryCreate(
            state, "r1", read, "builtin_file_read", """{"path":"a.txt"}""");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.Not.Null);
            Assert.That(outcome!.Output, Does.Contain("Reemita"));
            Assert.That(state.IsDeferredOnly("r1", read), Is.False);
            Assert.That(outcome.Result, Is.Not.Null);
            Assert.That(outcome.Result!.Value.GetProperty("retryToolCall").GetBoolean(), Is.True);
            Assert.That(outcome.Result.Value.GetProperty("schemaLoaded").GetBoolean(), Is.True);
            Assert.That(outcome.Result.Value.GetProperty("reason").GetString(),
                Is.EqualTo("deferred_tool_schema_loaded"));
            Assert.That(outcome.Result.Value.GetRawText(), Does.Not.Contain("a.txt"));
        }
    }

    [Test]
    public void BlindCall_ArgumentsViolamSchema_ErroValidacaoSemRetry()
    {
        // Covers RF-003/AC-03: schema carregado não valida arguments inválidos
        // como executáveis; o modelo recebe erro de validação sem side effect.
        var state = new DeferredToolState();
        var read = BuiltinTool("file_read", parameters:
            """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""");
        state.Set("r1", null, [read]);

        var outcome = DeferredToolReissue.TryCreate(
            state, "r1", read, "builtin_file_read", "{}");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.Not.Null);
            Assert.That(outcome!.Output, Does.Contain("arguments inválidos"));
            Assert.That(outcome.Output, Does.Contain("path"));
            Assert.That(state.IsDeferredOnly("r1", read), Is.False,
                "o schema já foi carregado para a próxima tentativa corrigida");
            Assert.That(outcome.Result!.Value.GetProperty("retryToolCall").GetBoolean(), Is.False);
            Assert.That(outcome.Result.Value.GetProperty("validationError").GetBoolean(), Is.True);
        }
    }

    [Test]
    public void BlindCall_JsonMalformado_NaoCarregaNemExecuta()
    {
        // Covers RF-004/AC-04: malformed JSON permanece fail-closed e não
        // promove schema nem executa.
        var state = new DeferredToolState();
        var read = BuiltinTool("file_read");
        state.Set("r1", null, [read]);

        var outcome = DeferredToolReissue.TryCreate(
            state, "r1", read, "builtin_file_read", "{\"path\":");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.Not.Null);
            Assert.That(outcome!.Output, Does.Contain("JSON malformado"));
            Assert.That(outcome.Result, Is.Null);
            Assert.That(state.IsDeferredOnly("r1", read), Is.True);
        }
    }

    [Test]
    public void SchemaValidator_SchemaAusenteOuMalformado_PermiteSemInventar()
    {
        // Covers RF-003 edge case: validação local indisponível não bloqueia
        // o reissue nem inventa campos/defaults.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolSchemaValidator.TryValidateArguments(
                "{}", null, out var noSchemaError), Is.True);
            Assert.That(noSchemaError, Is.Null);
            Assert.That(ToolSchemaValidator.TryValidateArguments(
                "{}", "not-json", out var malformedError), Is.True);
            Assert.That(malformedError, Is.Null);
            Assert.That(ToolSchemaValidator.TryValidateArguments(
                "{}", "{}", out var emptyError), Is.True);
            Assert.That(emptyError, Is.Null);
        }
    }

    [Test]
    public void SchemaValidator_ParametersNaRaizEAdditionalProperties_Valida()
    {
        // Covers RF-003: aceita tanto parameters na raiz quanto em function e
        // aplica additionalProperties=false sem copiar valores para o erro.
        const string schema = """{"parameters":{"type":"object","properties":{"path":{"type":"string"}},"additionalProperties":false}}""";

        var valid = ToolSchemaValidator.TryValidateArguments(
            """{"path":"a.txt"}""", schema, out var validError);
        var invalid = ToolSchemaValidator.TryValidateArguments(
            """{"path":"a.txt","token":"secret-value"}""", schema, out var invalidError);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid, Is.True);
            Assert.That(validError, Is.Null);
            Assert.That(invalid, Is.False);
            Assert.That(invalidError, Does.Contain("additionalProperties"));
            Assert.That(invalidError, Does.Not.Contain("secret-value"));
        }
    }

    [Test]
    public void BlindCall_ToolNaoDeferida_RetornaNull()
    {
        // Covers RF-004: tools fora do estado deferido não passam pelo protocolo.
        var state = new DeferredToolState();
        var read = BuiltinTool("file_read");

        var outcome = DeferredToolReissue.TryCreate(
            state, "r1", read, "builtin_file_read", "{}");

        Assert.That(outcome, Is.Null);
    }

    [Test]
    public void SchemaGate_MalformedJson_FalhaFechadoSemVazarFragmento()
    {
        // Covers RF-006: JSON malformado residual vira o outcome genérico da
        // fronteira central, sem parser position nem fragmento de input.
        var tool = new Tool
        {
            Name = "schema custom",
            Url = "http://localhost/tool",
            SpecJson = """{"type":"function","function":{"name":"schema_custom","parameters":{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}}}""",
        };

        var rejection = ToolArgumentSchemaGate.Evaluate(
            tool, "schema_custom", "{\"query\":\"secret-fragment\"");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rejection, Is.Not.Null);
            Assert.That(rejection!.Output, Does.Contain("não foi executada"));
            Assert.That(rejection.Output, Does.Not.Contain("secret-fragment"));
            Assert.That(rejection.Output, Does.Not.Contain("LineNumber"));
            Assert.That(rejection.Result.GetProperty("reason").GetString(),
                Is.EqualTo("tool_arguments_invalid"));
        }
    }

    [Test]
    public void SchemaGate_EmptyArguments_SeguemConvencaoObjetoVazio()
    {
        // Covers RF-002 edge case: zero-arg tools continuam compatíveis com
        // providers que emitem arguments vazios/whitespace.
        var tool = BuiltinTool("file_list", parameters:
            """{"type":"object","properties":{"path":{"type":"string"}}}""");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolArgumentSchemaGate.Evaluate(
                tool, "builtin_file_list", string.Empty), Is.Null);
            Assert.That(ToolArgumentSchemaGate.Evaluate(
                tool, "builtin_file_list", "   "), Is.Null);
        }
    }

    [Test]
    public void SchemaGate_ErroDeTipo_NaoEcoaValorDosArguments()
    {
        // Covers RF-003/AC-07: erro traz path/tipo esperado, nunca o valor
        // sensível ou o JSON completo enviado pelo modelo.
        var tool = new Tool
        {
            Name = "schema custom",
            Url = "http://localhost/tool",
            SpecJson = """{"type":"function","function":{"name":"schema_custom","parameters":{"type":"object","properties":{"query":{"type":"string"}},"required":["query"]}}}""",
        };

        var rejection = ToolArgumentSchemaGate.Evaluate(
            tool, "schema_custom", """{"query":123,"token":"secret-value"}""");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rejection, Is.Not.Null);
            Assert.That(rejection!.Output, Does.Contain("$.query"));
            Assert.That(rejection.Output, Does.Not.Contain("123"));
            Assert.That(rejection.Output, Does.Not.Contain("secret-value"));
            Assert.That(rejection.Result.GetRawText(), Does.Not.Contain("secret-value"));
        }
    }

    [Test]
    public void SchemaGate_BuiltinDoubleEncoded_NormalizaSoParaBuiltin()
    {
        // Covers RF-002: builtin usa a normalização de execução; transporte
        // externo valida o JSON bruto porque não faz unwrap double-encoded.
        var schema = """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""";
        var builtin = BuiltinTool("file_read", parameters: schema);
        var external = new Tool
        {
            Name = "schema custom",
            Url = "http://localhost/tool",
            SpecJson = """{"type":"function","function":{"name":"schema_custom","parameters":{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}}}""",
        };
        var encoded = JsonSerializer.Serialize("""{"path":"a.txt"}""");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ToolArgumentSchemaGate.Evaluate(
                builtin, "builtin_file_read", encoded), Is.Null);
            Assert.That(ToolArgumentSchemaGate.Evaluate(
                external, "schema_custom", encoded), Is.Not.Null);
        }
    }

    [Test]
    public void State_GateDeferida_LoadEclearPorRun()
    {
        var state = new DeferredToolState();
        var read = BuiltinTool("file_read");
        state.Set("r1", "c1", new[] { read });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.IsDeferredOnly("r1", "builtin_file_read"), Is.True);
            Assert.That(state.IsDeferredOnly("r1", read), Is.True);
            Assert.That(state.IsDeferredOnly("r2", "builtin_file_read"),
                Is.False, "escopo é por run");
            Assert.That(state.IsDeferredOnly("c1", "builtin_file_read"),
                Is.True, "alias por chatId (contributor do prompt)");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.Load("r1", "builtin_file_read"), Is.SameAs(read));
            Assert.That(state.IsDeferredOnly("r1", "builtin_file_read"), Is.False);
        }

        Assert.That(state.Load("r1", "builtin_file_read"), Is.Null,
                    "segunda carga é no-op");

        state.Clear("r1", "c1");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.IsActive("r1"), Is.False);
            Assert.That(state.IsActive("c1"), Is.False);
        }
    }
}
