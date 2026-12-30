using System.ComponentModel;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Testes do SPEC-20261003-mcp-tool-servers: CRUD admin de servers MCP,
/// discovery (<c>tools/list</c>) materializando tools virtuais e execução
/// (<c>tools/call</c>) roteada pelo <see cref="ToolExecutor"/>.
/// Usa um server MCP fake sobre streamable HTTP (JSON-RPC puro).
/// </summary>
[TestFixture, IsolateEnvironment]
public class McpTests
{
    private static readonly string[] ArquivoArray = [ "arquivo" ];

    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;
    private FakeMcpServer _mcp = null!;
    private string _adminToken = null!;
    private static readonly string[] Expected = ["echo", "boom", "long", "mixed", "read_resource", "read_resource_template"];

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-mcp-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", $"Data Source={_dbPath}");
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();
        _mcp = new FakeMcpServer();
        _mcp.Start();

        var admin = await SignUpAsync("Admin", "admin@mcp.local", "senha123");
        _adminToken = admin.Token;
        UseToken(_adminToken);
        var config = AdminConfig.Default with { DefaultUserRole = "user" };
        var updated = await _client.PostAsJsonAsync("/api/v1/auths/admin/config", config);
        Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await updated.Content.ReadAsStringAsync());
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _mcp.Dispose();
        _client.Dispose();
        _factory.Dispose();
        if (File.Exists(_dbPath))
        {
            TestInfra.DeleteDb(_dbPath);
        }
    }

    private async Task<AuthResponse> SignUpAsync(string name, string email, string password)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/auths/signup", new SignUpRequest(name, email, password));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private void UseToken(string token) =>
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

    private AppDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={_dbPath}").Options);

    private static BuiltinToolRegistry EmptyRegistry() =>
        new([], new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private McpServerUpsertRequest HttpRequest(string name, Dictionary<string, string>? headers = null) =>
        new(name, "http", Url: _mcp.Url, Headers: headers ?? new Dictionary<string, string>());

    private async Task<McpServerResponse> CreateServerAsync(McpServerUpsertRequest? request = null)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/mcp/servers/", request ?? HttpRequest($"srv-{Guid.NewGuid():N}",
                new Dictionary<string, string> { ["X-Token"] = "segredo" }));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<McpServerResponse>())!;
    }

    private async Task<JsonElement> RefreshAsync(string id, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await _client.PostAsync($"/api/v1/mcp/servers/{id}/refresh", null);
        Assert.That(response.StatusCode, Is.EqualTo(expected), await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>())!;
    }

    private static string NomeFuncao(List<Tool> tools, string name) =>
        ToolExecutor.FunctionName(tools.First(t => t.Name == name))!;

    // ---- RF-001: CRUD admin ----

    [Test]
    public async Task Crud_AdminCriaEListaComHeadersMascarados()
    {
        var server = await CreateServerAsync(new McpServerUpsertRequest(
            "Fake MCP", "http", Url: _mcp.Url,
            Headers: new Dictionary<string, string> { ["X-Token"] = "segredo" }));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(server.Name, Is.EqualTo("Fake MCP"));
            Assert.That(server.Url, Is.EqualTo(_mcp.Url));
            Assert.That(server.Headers["X-Token"], Is.EqualTo("********"));
        }

        var list = await _client.GetFromJsonAsync<List<McpServerResponse>>("/api/v1/mcp/servers/");
        var found = list!.First(s => s.Id == server.Id);
        Assert.That(found.Headers["X-Token"], Is.EqualTo("********"),
            "valor do header nunca pode sair em claro na leitura");
    }

    [Test]
    public async Task Crud_UsuarioComum_Recebe403()
    {
        var user = await SignUpAsync("Comum", "comum@mcp.local", "senha123");
        UseToken(user.Token);
        try
        {
            var create = await _client.PostAsJsonAsync("/api/v1/mcp/servers/", HttpRequest("x"));
            Assert.That(create.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

            var list = await _client.GetAsync("/api/v1/mcp/servers/");
            Assert.That(list.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        }
        finally
        {
            UseToken(_adminToken);
        }
    }

    [Test]
    public async Task Validacao_CamposObrigatoriosEUrlMetadata()
    {
        var cases = new[]
        {
            new McpServerUpsertRequest("", "http", Url: _mcp.Url),
            new McpServerUpsertRequest("sem url", "http"),
            new McpServerUpsertRequest("url ruim", "http", Url: "ftp://x"),
            new McpServerUpsertRequest("metadata aws", "http", Url: "http://169.254.169.254/latest"),
            new McpServerUpsertRequest("metadata gcp", "http", Url: "http://metadata.google.internal/x"),
            new McpServerUpsertRequest("stdio sem cmd", "stdio"),
            new McpServerUpsertRequest("transporte ruim", "socket", Url: _mcp.Url),
        };

        foreach (var bad in cases)
        {
            var response = await _client.PostAsJsonAsync("/api/v1/mcp/servers/", bad);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest),
                $"esperava 400 para '{bad.Name}': {await response.Content.ReadAsStringAsync()}");
        }
    }

    // ---- RF-002: refresh/discovery ----

    // Covers SPEC-20261226-mcp-capability-negotiation RF-001/RF-002:
    // refresh capture a matriz sanitizada e a resposta admin a expõe de
    // forma aditiva, sem vazar headers nem texto livre do server.
    [Test]
    public async Task Refresh_PersisteMatrizCapacidadesNaResposta()
    {
        var server = await CreateServerAsync();
        await RefreshAsync(server.Id);

        using var listDoc = await _client.GetFromJsonAsync<JsonDocument>("/api/v1/mcp/servers/");
        var found = listDoc!.RootElement.EnumerateArray()
            .First(e => e.GetProperty("id").GetString() == server.Id);
        using var userDoc = await _client.GetFromJsonAsync<JsonDocument>("/api/v1/users/user/mcp-servers/");
        var userFound = userDoc!.RootElement.EnumerateArray()
            .Select(e => e.GetProperty("server"))
            .First(e => e.GetProperty("id").GetString() == server.Id);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found.TryGetProperty("capabilities", out var caps), Is.True,
                "resposta admin deve expor a matriz aditiva de capacidades");
            Assert.That(caps.ValueKind, Is.EqualTo(JsonValueKind.Object));
            Assert.That(caps.GetProperty("protocolVersion").GetString(), Is.EqualTo("2025-06-18"));
            Assert.That(caps.GetProperty("tools").GetBoolean(), Is.True);
            Assert.That(caps.GetProperty("toolsListChanged").GetBoolean(), Is.True);
            Assert.That(caps.GetProperty("resources").GetBoolean(), Is.True);
            Assert.That(caps.GetProperty("resourcesListChanged").GetBoolean(), Is.True);
            Assert.That(caps.GetProperty("prompts").GetBoolean(), Is.True);
            Assert.That(caps.GetProperty("promptsListChanged").GetBoolean(), Is.True);
            Assert.That(caps.GetProperty("experimentalCount").GetInt32(), Is.EqualTo(1));
            Assert.That(caps.GetProperty("capturedAt").GetInt64(), Is.GreaterThan(0));
            Assert.That(caps.GetRawText(), Does.Not.Contain("segredo"));
            Assert.That(caps.GetRawText(), Does.Not.Contain("vendor-probe"));
            Assert.That(caps.GetRawText(), Does.Not.Contain("texto livre"));
            Assert.That(found.GetProperty("headers").GetProperty("X-Token").GetString(),
                Is.EqualTo("********"));
            Assert.That(userFound.GetProperty("capabilities").GetProperty("protocolVersion").GetString(),
                Is.EqualTo("2025-06-18"));
            Assert.That(userFound.GetProperty("capabilities").GetProperty("tools").GetBoolean(), Is.True);
            Assert.That(userFound.GetProperty("headers").GetProperty("X-Token").GetString(),
                Is.EqualTo("********"));
        }
    }

    [Test]
    public async Task Refresh_MaterializaToolsVirtuaisNoCatalogo()
    {
        var server = await CreateServerAsync();
        var refresh = await RefreshAsync(server.Id);
        // 4 tools do FakeMcpServer + read_resource/read_resource_template
        // (o server anuncia resources concretos e um template).
        Assert.That(refresh.GetProperty("tools").GetInt32(), Is.EqualTo(6));

        var tools = await _client.GetFromJsonAsync<List<McpToolResponse>>(
            $"/api/v1/mcp/servers/{server.Id}/tools");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tools!.Select(t => t.Name), Is.EquivalentTo(
                    Expected));
            Assert.That(tools!.All(t => t.Enabled), Is.True);
            Assert.That(tools!.All(t => t.FunctionName.StartsWith("mcp_")), Is.True);
        }

        // Tools virtuais aparecem no catálogo geral (seletor do chat) com Source=mcp.
        var all = await _client.GetFromJsonAsync<List<ToolResponse>>("/api/v1/tools/");
        var virtuais = all!.Where(t => t.Source == "mcp" && (t.Url ?? "").StartsWith($"mcp://{server.Id}/")).ToList();
        Assert.That(virtuais, Has.Count.EqualTo(6));
        Assert.That(virtuais.First(t => t.Name == "echo").SpecJson, Does.Contain("\"msg\""),
            "spec materializada do inputSchema do server");
    }

    // Covers SPEC-20261226-mcp-capability-negotiation RF-003:
    // capabilities explícitas false pulam probes opcionais sem quebrar tools.
    [Test]
    public async Task Refresh_SomenteTools_PulaProbesOpcionaisENaoCriaReadResource()
    {
        using var limited = new FakeMcpServer(toolsOnly: true);
        limited.Start();
        var server = await CreateServerAsync(new McpServerUpsertRequest(
            $"limited-{Guid.NewGuid():N}", "http", Url: limited.Url,
            Headers: new Dictionary<string, string> { ["X-Token"] = "segredo" }));

        var refresh = await RefreshAsync(server.Id);

        using var listDoc = await _client.GetFromJsonAsync<JsonDocument>("/api/v1/mcp/servers/");
        var found = listDoc!.RootElement.EnumerateArray()
            .First(e => e.GetProperty("id").GetString() == server.Id);
        var caps = found.GetProperty("capabilities");
        var tools = await _client.GetFromJsonAsync<List<McpToolResponse>>(
            $"/api/v1/mcp/servers/{server.Id}/tools");

        var resourcesListRequests = limited.ResourcesListRequests;
        var promptsListRequests = limited.PromptsListRequests;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refresh.GetProperty("tools").GetInt32(), Is.EqualTo(4));
            Assert.That(caps.GetProperty("tools").GetBoolean(), Is.True);
            Assert.That(caps.GetProperty("resources").GetBoolean(), Is.False);
            Assert.That(caps.GetProperty("prompts").GetBoolean(), Is.False);
            Assert.That(tools!.Any(t => t.Name == "read_resource"), Is.False);
            Assert.That(resourcesListRequests, Is.Zero,
                "resources ausente na matriz não pode ser probed mesmo assim");
            Assert.That(promptsListRequests, Is.Zero,
                "prompts ausente na matriz não pode ser probed mesmo assim");
        }
    }

    // Covers SPEC-20261226-mcp-capability-negotiation RF-001 edge:
    // protocolVersion malformado/ausente vira null e nunca texto livre persistido.
    [Test]
    public void NormalizeProtocolVersion_RejeitaTextoLivre()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(McpClientService.NormalizeProtocolVersion("2025-06-18"),
                Is.EqualTo("2025-06-18"));
            Assert.That(McpClientService.NormalizeProtocolVersion("texto livre inválido"), Is.Null);
            Assert.That(McpClientService.NormalizeProtocolVersion(null), Is.Null);
        }
    }

    // Covers SPEC-20261226-mcp-capability-negotiation RF-003 edge:
    // server sem tools ainda é um initialize válido e materializa zero tools.
    [Test]
    public async Task Refresh_SemCapabilityTools_RegistraMatrizSemErro()
    {
        using var empty = new FakeMcpServer();
        empty.AdvertiseTools = false;
        empty.Start();
        var server = await CreateServerAsync(new McpServerUpsertRequest(
            $"empty-{Guid.NewGuid():N}", "http", Url: empty.Url,
            Headers: new Dictionary<string, string> { ["X-Token"] = "segredo" }));

        var refresh = await RefreshAsync(server.Id);

        using var listDoc = await _client.GetFromJsonAsync<JsonDocument>("/api/v1/mcp/servers/");
        var found = listDoc!.RootElement.EnumerateArray()
            .First(e => e.GetProperty("id").GetString() == server.Id);
        var caps = found.GetProperty("capabilities");
        var tools = await _client.GetFromJsonAsync<List<McpToolResponse>>(
            $"/api/v1/mcp/servers/{server.Id}/tools");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refresh.GetProperty("tools").GetInt32(), Is.Zero);
            Assert.That(caps.GetProperty("tools").GetBoolean(), Is.False);
            Assert.That(caps.GetProperty("resources").GetBoolean(), Is.True);
            Assert.That(tools, Is.Empty);
            Assert.That(found.GetProperty("lastError").ValueKind, Is.EqualTo(JsonValueKind.Null));
        }
    }

    [Test]
    public async Task Refresh_SemCredencial_GravaLastError()
    {
        var server = await CreateServerAsync(HttpRequest("sem-auth"));
        var refresh = await RefreshAsync(server.Id, HttpStatusCode.BadRequest);
        Assert.That(refresh.GetProperty("detail").GetString(), Is.Not.Empty);

        var list = await _client.GetFromJsonAsync<List<McpServerResponse>>("/api/v1/mcp/servers/");
        Assert.That(list!.First(s => s.Id == server.Id).LastError, Is.Not.Null.And.Not.Empty,
            "server inacessível registra o erro em LastError");

        var tools = await _client.GetFromJsonAsync<List<McpToolResponse>>(
            $"/api/v1/mcp/servers/{server.Id}/tools");
        Assert.That(tools, Is.Empty);
    }

    // Covers SPEC-20261226-mcp-capability-negotiation RF-003 edge:
    // operações opcionais fora do refresh também respeitam a matriz persistida.
    [Test]
    public async Task OperacoesOpcionais_ComCapacidadeFalse_NaoFazemChamadaDeProtocolo()
    {
        using var limited = new FakeMcpServer(toolsOnly: true);
        limited.Start();
        var created = await CreateServerAsync(new McpServerUpsertRequest(
            $"ops-{Guid.NewGuid():N}", "http", Url: limited.Url,
            Headers: new Dictionary<string, string> { ["X-Token"] = "segredo" }));
        await RefreshAsync(created.Id);

        await using var db = CreateContext();
        var row = await db.McpServers.AsNoTracking().FirstAsync(x => x.Id == created.Id);
        var service = new McpClientService(db, TestCache.Create(),
            logger: NullLogger<McpClientService>.Instance);

        var resources = await service.ListResourcesAsync(row);
        var prompts = await service.ListPromptsAsync(row);
        var read = await service.ReadResourceAsync(row, "file:///a.txt");
        var prompt = await service.GetPromptAsync(row, "code_review", new Dictionary<string, object?>());

        var resourcesListRequests = limited.ResourcesListRequests;
        var promptsListRequests = limited.PromptsListRequests;
        var resourcesReadRequests = limited.ResourcesReadRequests;
        var promptsGetRequests = limited.PromptsGetRequests;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resources, Is.Empty);
            Assert.That(prompts, Is.Empty);
            Assert.That(read, Does.Contain("não anunciou resources"));
            Assert.That(prompt, Is.Null);
            Assert.That(resourcesListRequests, Is.Zero);
            Assert.That(promptsListRequests, Is.Zero);
            Assert.That(resourcesReadRequests, Is.Zero);
            Assert.That(promptsGetRequests, Is.Zero);
        }
    }

    // Covers SPEC-20261226-mcp-capability-negotiation RF-003 compatibility:
    // linha legada sem matriz mantém probe-and-degrade até o primeiro refresh.
    [Test]
    public async Task OperacoesOpcionais_SemMatrizLegada_MantemProbeCompativel()
    {
        using var legacy = new FakeMcpServer();
        legacy.Start();
        var row = new McpServer
        {
            Id = $"legacy-{Guid.NewGuid():N}",
            Name = "legacy",
            Transport = "http",
            Url = legacy.Url,
            HeadersJson = "{\"X-Token\":\"segredo\"}",
            Enabled = true,
            CreatedAt = 1,
            UpdatedAt = 1,
        };
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create(),
            logger: NullLogger<McpClientService>.Instance);

        _ = await service.ListResourcesAsync(row);
        _ = await service.ListPromptsAsync(row);

        var resourcesListRequests = legacy.ResourcesListRequests;
        var promptsListRequests = legacy.PromptsListRequests;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resourcesListRequests, Is.EqualTo(1),
                "sem matriz persistida o comportamento legado continua probando resources");
            Assert.That(promptsListRequests, Is.EqualTo(1),
                "sem matriz persistida o comportamento legado continua probando prompts");
        }
    }

    // Covers SPEC-20261226-mcp-capability-negotiation RF-002 edge:
    // falha de refresh não apaga a última matriz boa conhecida.
    [Test]
    public async Task Refresh_FalhaAposCapture_PreservaMatrizAnterior()
    {
        using var mutable = new FakeMcpServer();
        mutable.Start();
        var server = await CreateServerAsync(new McpServerUpsertRequest(
            $"mutable-{Guid.NewGuid():N}", "http", Url: mutable.Url,
            Headers: new Dictionary<string, string> { ["X-Token"] = "segredo" }));
        await RefreshAsync(server.Id);

        mutable.AdvertiseResources = false;
        mutable.AdvertisePrompts = false;
        mutable.FailToolsList = true;
        await RefreshAsync(server.Id, HttpStatusCode.BadRequest);

        using var listDoc = await _client.GetFromJsonAsync<JsonDocument>("/api/v1/mcp/servers/");
        var found = listDoc!.RootElement.EnumerateArray()
            .First(e => e.GetProperty("id").GetString() == server.Id);
        var caps = found.GetProperty("capabilities");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found.GetProperty("lastError").GetString(), Is.Not.Null.And.Not.Empty);
            Assert.That(caps.GetProperty("resources").GetBoolean(), Is.True,
                "matriz da última descoberta boa não pode ser substituída por uma falha posterior");
            Assert.That(caps.GetProperty("prompts").GetBoolean(), Is.True);
        }
    }

    // Covers SPEC-20261226-mcp-capability-negotiation RF-003 edge:
    // probe de templates falhando degrada para cache vazio sem derrubar o refresh.
    [Test]
    public async Task Refresh_FalhaTemplatesList_DegradaSemDerrubar()
    {
        using var failing = new FakeMcpServer { FailResourceTemplatesList = true };
        failing.Start();
        var server = await CreateServerAsync(new McpServerUpsertRequest(
            $"tmplfail-{Guid.NewGuid():N}", "http", Url: failing.Url,
            Headers: new Dictionary<string, string> { ["X-Token"] = "segredo" }));

        await RefreshAsync(server.Id);

        using var listDoc = await _client.GetFromJsonAsync<JsonDocument>("/api/v1/mcp/servers/");
        var found = listDoc!.RootElement.EnumerateArray()
            .First(e => e.GetProperty("id").GetString() == server.Id);
        Assert.That(found.GetProperty("lastError").ValueKind,
            Is.EqualTo(JsonValueKind.Null),
            "falha no probe de templates não pode virar LastError do server");
    }

    // Covers SPEC-20261226-mcp-capability-negotiation RF-002 edge:
    // JSON legado/corrompido não derruba endpoint e vira capabilities null.
    [Test]
    public async Task Get_CapabilitiesJsonInvalido_ExpoeCapabilitiesNull()
    {
        var server = await CreateServerAsync();
        await using (var db = CreateContext())
        {
            var row = await db.McpServers.FirstAsync(x => x.Id == server.Id);
            row.CapabilitiesJson = "{json-corrompido";
            await db.SaveChangesAsync();
        }

        using var listDoc = await _client.GetFromJsonAsync<JsonDocument>("/api/v1/mcp/servers/");
        var found = listDoc!.RootElement.EnumerateArray()
            .First(e => e.GetProperty("id").GetString() == server.Id);

        Assert.That(found.GetProperty("capabilities").ValueKind,
            Is.EqualTo(JsonValueKind.Null));
    }

    // Covers SPEC-20261226-mcp-capability-negotiation RF-004:
    // notificação list_changed invalida cache por server/tag sem reabrir MCP.
    [Test]
    public async Task NotificationListChanged_InvalidaCachesDeDiscovery()
    {
        var server = await CreateServerAsync();
        await using var db = CreateContext();
        var row = await db.McpServers.FirstAsync(x => x.Id == server.Id);
        var cache = TestCache.Create();
        var logger = new ListLogger<McpClientService>();
        var service = new McpClientService(db, cache, logger: logger);
        var options = service.CreateClientOptions(row);

        await cache.SetAsync($"mcp-tools:{server.Id}",
            new List<McpToolDescriptor> { new("t", "d") }, tags: ["mcp"]);
        await cache.SetAsync($"mcp-prompts:{server.Id}",
            new List<McpPromptDescriptor> { new("p", null, []) }, tags: ["mcp"]);
        await cache.SetAsync($"mcp-resources:{server.Id}",
            new List<McpResourceDescriptor> { new("r", "memo://alpha", null, null) }, tags: ["mcp"]);
        await cache.SetAsync($"mcp-resource-templates:{server.Id}",
            new List<McpResourceTemplateDescriptor> { new("t", "memo://notes/{noteId}", null, null) }, tags: ["mcp"]);
        await cache.SetAsync($"mcp-server:{server.Id}", row, tags: ["mcp"]);

        var handlers = options.Handlers.NotificationHandlers!.ToDictionary();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(handlers.Keys, Does.Contain("notifications/tools/list_changed"));
            Assert.That(handlers.Keys, Does.Contain("notifications/prompts/list_changed"));
            Assert.That(handlers.Keys, Does.Contain("notifications/resources/list_changed"));
        }

        await Assert.DoesNotThrowAsync(async () => await handlers["notifications/tools/list_changed"](
            new ModelContextProtocol.Protocol.JsonRpcNotification { Method = "notifications/tools/list_changed" },
            new CancellationToken(canceled: true)));
        await handlers["notifications/tools/list_changed"](
            new ModelContextProtocol.Protocol.JsonRpcNotification { Method = "notifications/tools/list_changed" }, CancellationToken.None);

        var tools = await cache.GetOrCreateAsync($"mcp-tools:{server.Id}",
            _ => ValueTask.FromResult<List<McpToolDescriptor>?>(null));
        var prompts = await cache.GetOrCreateAsync($"mcp-prompts:{server.Id}",
            _ => ValueTask.FromResult<List<McpPromptDescriptor>?>(null));
        var resources = await cache.GetOrCreateAsync($"mcp-resources:{server.Id}",
            _ => ValueTask.FromResult<List<McpResourceDescriptor>?>(null));
        var templates = await cache.GetOrCreateAsync($"mcp-resource-templates:{server.Id}",
            _ => ValueTask.FromResult<List<McpResourceTemplateDescriptor>?>(null));
        var cachedServer = await cache.GetOrCreateAsync($"mcp-server:{server.Id}",
            _ => ValueTask.FromResult<McpServer?>(null));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tools, Is.Null);
            Assert.That(prompts, Is.Null);
            Assert.That(resources, Is.Null);
            Assert.That(templates, Is.Null);
            Assert.That(cachedServer, Is.Null);
        }

        var throwingService = new McpClientService(db, new ThrowingHybridCache(), logger: logger);
        var throwingHandlers = throwingService.CreateClientOptions(row)
            .Handlers.NotificationHandlers!.ToDictionary();
        await Assert.DoesNotThrowAsync(async () => await throwingHandlers["notifications/tools/list_changed"](
            new ModelContextProtocol.Protocol.JsonRpcNotification { Method = "notifications/tools/list_changed" },
            CancellationToken.None));
        Assert.That(logger.Messages, Has.Some.Contains("Invalidação best-effort do discovery MCP"));
    }

    [Test]
    public async Task Put_HeaderMascarado_PreservaValorGravado()
    {
        var server = await CreateServerAsync();
        await RefreshAsync(server.Id);

        // PUT com "********" mantém o segredo gravado — o fake rejeita sem o token.
        var update = await _client.PutAsJsonAsync($"/api/v1/mcp/servers/{server.Id}",
            HttpRequest(server.Name, new Dictionary<string, string> { ["X-Token"] = "********" }));
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await update.Content.ReadAsStringAsync());

        await RefreshAsync(server.Id); // ainda funciona → header preservado

        // PUT sem a chave remove o header → próxima chamada falha.
        update = await _client.PutAsJsonAsync($"/api/v1/mcp/servers/{server.Id}",
            HttpRequest(server.Name));
        Assert.That(update.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await RefreshAsync(server.Id, HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task Desabilitar_DesligaToolsVirtuaisSemApagar()
    {
        var server = await CreateServerAsync();
        await RefreshAsync(server.Id);

        var updated = await _client.PutAsJsonAsync($"/api/v1/mcp/servers/{server.Id}",
            HttpRequest(server.Name, new Dictionary<string, string> { ["X-Token"] = "********" })
                with { Enabled = false });
        Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        // Tools continuam existindo (não deletadas) mas fora do catálogo do chat.
        var tools = await _client.GetFromJsonAsync<List<McpToolResponse>>(
            $"/api/v1/mcp/servers/{server.Id}/tools");
        Assert.That(tools, Has.Count.EqualTo(6));
        Assert.That(tools!.All(t => !t.Enabled), Is.True);

        var all = await _client.GetFromJsonAsync<List<ToolResponse>>("/api/v1/tools/");
        Assert.That(all!.Any(t => (t.Url ?? "").StartsWith($"mcp://{server.Id}/")), Is.False);
    }

    [Test]
    public async Task Delete_RemoveServidorEToolsVirtuais()
    {
        var server = await CreateServerAsync();
        await RefreshAsync(server.Id);

        var deleted = await _client.DeleteAsync($"/api/v1/mcp/servers/{server.Id}");
        Assert.That(deleted.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var list = await _client.GetFromJsonAsync<List<McpServerResponse>>("/api/v1/mcp/servers/");
        Assert.That(list!.Any(s => s.Id == server.Id), Is.False);
        var all = await _client.GetFromJsonAsync<List<ToolResponse>>("/api/v1/tools/");
        Assert.That(all!.Any(t => (t.Url ?? "").StartsWith($"mcp://{server.Id}/")), Is.False);
    }

    // ---- RF-003: execução via ToolExecutor ----

    [Test]
    public async Task Execucao_RoteiaMcpUrl_ParaCallTool()
    {
        var server = await CreateServerAsync();
        await RefreshAsync(server.Id);

        await using var db = CreateContext();
        var mc2 = TestCache.Create();
        var executor = new ToolExecutor(db, new StubHttpClientFactory(),
            new PythonToolExecutor(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()),
            new McpClientService(db, mc2), EmptyRegistry(), new ConfigService(db, TestCache.Create()));

        var tools = await db.Tools.Where(t => t.Url.StartsWith($"mcp://{server.Id}/")).ToListAsync();

        var result = await executor.ExecuteAsync(tools, NomeFuncao(tools, "echo"), "{\"msg\":\"ola\"}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Is.EqualTo("echo:ola"));
            Assert.That(result.OutputTruncated, Is.False);
            Assert.That(result.OriginalOutputChars, Is.Null);
        }

        // Erro de protocolo vira mensagem para o modelo — nunca exceção.
        var boom = (await executor.ExecuteAsync(tools, NomeFuncao(tools, "boom"), "{}")).Text;
        Assert.That(boom, Does.Contain("Erro").And.Contain("kaboom"));

        // Saída grande trunca em 4000 chars, igual às tools HTTP, mas agora
        // com contabilidade explícita em vez de unknown.
        var longResult = await executor.ExecuteAsync(tools, NomeFuncao(tools, "long"), "{}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(longResult.Text, Has.Length.EqualTo(4000));
            Assert.That(longResult.OutputTruncated, Is.True);
            Assert.That(longResult.OriginalOutputChars, Is.EqualTo(5000));
        }

        var resourceResult = await executor.ExecuteAsync(
            tools, NomeFuncao(tools, "read_resource"), """{"uri":"memo://long"}""");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resourceResult.Text, Has.Length.EqualTo(4000));
            Assert.That(resourceResult.OutputTruncated, Is.True);
            Assert.That(resourceResult.OriginalOutputChars, Is.EqualTo(4500));
        }

        var envelope = ToolResultRuntimeEnvelope.Apply(
            null, "call-long", "mcp_long", "success", 1,
            longResult.Text, longResult.OutputTruncated, longResult.OriginalOutputChars);
        var outputInfo = envelope.GetProperty("runtime").GetProperty("output");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outputInfo.GetProperty("truncated").GetBoolean(), Is.True);
            Assert.That(outputInfo.GetProperty("truncationKnown").GetBoolean(), Is.True);
            Assert.That(outputInfo.GetProperty("originalChars").GetInt32(), Is.EqualTo(5000));
        }
    }

    [Test]
    public void Normalizador_ResourceSemPayload_UsaUnknownSemInventarMetadata()
    {
        using var doc = JsonDocument.Parse(
            """{"content":[{"type":"resource"},{"type":"resource_link","uri":"memo://linked"}]}""");

        var result = McpToolResultNormalizer.ParseResult(doc.RootElement);
        var text = McpToolResultNormalizer.SerializeResult(result);
        var payload = McpToolResultNormalizer.StructuredPayload(result);

        Assert.That(payload, Is.Not.Null);
        var blocks = payload!.Value.GetProperty("mcp").GetProperty("contentBlocks");
        var resource = blocks.EnumerateArray().Single(b => b.GetProperty("type").GetString() == "resource");
        var link = blocks.EnumerateArray().Single(b => b.GetProperty("type").GetString() == "resource_link");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(text, Does.Contain("[resource content]"));
            Assert.That(text, Does.Contain("unknown"));
            Assert.That(resource.GetProperty("resourceKind").GetString(), Is.EqualTo("unknown"));
            Assert.That(link.TryGetProperty("mimeType", out _), Is.False);
        }
    }

    [Test]
    public async Task Execucao_MixedContent_NormalizaTextoEPayloadEstruturado()
    {
        // Cobre RF-001/RF-002/AC-01/AC-02/AC-03: blocos mistos viram texto
        // conciso + inventário bounded, sem base64 nem JSON bruto no modelo.
        var server = await CreateServerAsync();
        await RefreshAsync(server.Id);

        await using var db = CreateContext();
        var executor = new ToolExecutor(db, new StubHttpClientFactory(),
            new PythonToolExecutor(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()),
            new McpClientService(db, TestCache.Create()), EmptyRegistry(), new ConfigService(db, TestCache.Create()));
        var tools = await db.Tools.Where(t => t.Url.StartsWith($"mcp://{server.Id}/")).ToListAsync();

        var outcome = await executor.ExecuteAsync(
            tools, NomeFuncao(tools, "mixed"), "{}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Text, Does.Contain("inicio"));
            Assert.That(outcome.Text, Does.Contain("image/png"));
            Assert.That(outcome.Text, Does.Contain("audio/mpeg"));
            Assert.That(outcome.Text, Does.Contain("conteudo embedded"));
            Assert.That(outcome.Text, Does.Contain("memo://linked"));
            Assert.That(outcome.Text, Does.Not.Contain("aGVsbG8="));
            Assert.That(outcome.Text, Does.Not.Contain("\"type\":\"image\""));
            Assert.That(outcome.OutputTruncated, Is.False);
            Assert.That(outcome.Result, Is.Not.Null);
        }

        var mcp = outcome.Result!.Value.GetProperty("mcp");
        var blocks = mcp.GetProperty("contentBlocks");
        Assert.That(blocks.GetArrayLength(), Is.EqualTo(6));
        var image = blocks.EnumerateArray().First(b => b.GetProperty("type").GetString() == "image");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(image.GetProperty("mimeType").GetString(), Is.EqualTo("image/png"));
            Assert.That(image.GetProperty("dataBytes").GetInt32(), Is.EqualTo(5));
            Assert.That(image.TryGetProperty("data", out _), Is.False);
            Assert.That(image.TryGetProperty("text", out _), Is.False);
            Assert.That(image.TryGetProperty("uri", out _), Is.False);
        }
        var embeddedText = blocks.EnumerateArray().First(b =>
            b.GetProperty("type").GetString() == "resource"
            && b.GetProperty("resourceKind").GetString() == "text");
        var embeddedBlob = blocks.EnumerateArray().First(b =>
            b.GetProperty("type").GetString() == "resource"
            && b.GetProperty("resourceKind").GetString() == "blob");
        var linked = blocks.EnumerateArray().First(b =>
            b.GetProperty("type").GetString() == "resource_link");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(embeddedText.GetProperty("textChars").GetInt32(),
                Is.EqualTo("conteudo embedded".Length));
            Assert.That(embeddedText.TryGetProperty("text", out _), Is.False);
            Assert.That(embeddedBlob.GetProperty("blobBytes").GetInt32(), Is.EqualTo(5));
            Assert.That(embeddedBlob.TryGetProperty("blob", out _), Is.False);
            Assert.That(linked.TryGetProperty("uri", out _), Is.False);
            Assert.That(linked.TryGetProperty("name", out _), Is.False);
        }
        var structured = mcp.GetProperty("structuredContent");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(structured.GetProperty("answer").GetString(), Is.EqualTo("ok"));
            Assert.That(mcp.GetProperty("structuredContentOmitted").GetBoolean(), Is.False);
            Assert.That(mcp.GetProperty("contentBlocksOmitted").GetInt32(), Is.Zero);
        }
    }

    [Test]
    public async Task Execucao_SoStructuredContent_MantemFallbackLegadoEPayload()
    {
        // Cobre a borda de RF-001/RF-002: sem content blocks, o JSON estruturado
        // continua dirigindo o fallback textual legado e o payload aditivo.
        var server = await CreateServerAsync();
        await RefreshAsync(server.Id);

        await using var db = CreateContext();
        var executor = new ToolExecutor(db, new StubHttpClientFactory(),
            new PythonToolExecutor(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()),
            new McpClientService(db, TestCache.Create()), EmptyRegistry(), new ConfigService(db, TestCache.Create()));
        var tools = await db.Tools.Where(t => t.Url.StartsWith($"mcp://{server.Id}/")).ToListAsync();

        var outcome = await executor.ExecuteAsync(
            tools, NomeFuncao(tools, "mixed"), """{"mode":"structured_only"}""");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Text, Does.Contain("somente-estruturado"));
            Assert.That(outcome.Text, Does.Contain("\"answer\""));
            Assert.That(outcome.Result, Is.Not.Null);
        }
        var mcp = outcome.Result!.Value.GetProperty("mcp");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mcp.GetProperty("contentBlocks").GetArrayLength(), Is.Zero);
            Assert.That(mcp.GetProperty("structuredContent")
                .GetProperty("answer").GetString(), Is.EqualTo("somente-estruturado"));
            Assert.That(mcp.GetProperty("structuredContentOmitted").GetBoolean(), Is.False);
        }
    }

    [Test]
    public async Task Execucao_BlocosNaoTextuaisFuturos_ViramPlaceholdersSemJsonBruto()
    {
        // Cobre a borda de RF-001: tipos desconhecidos/aninhados não despejam
        // JSON nem campos opacos no texto visível ao modelo.
        var server = await CreateServerAsync();
        await RefreshAsync(server.Id);

        await using var db = CreateContext();
        var executor = new ToolExecutor(db, new StubHttpClientFactory(),
            new PythonToolExecutor(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()),
            new McpClientService(db, TestCache.Create()), EmptyRegistry(), new ConfigService(db, TestCache.Create()));
        var tools = await db.Tools.Where(t => t.Url.StartsWith($"mcp://{server.Id}/")).ToListAsync();

        var outcome = await executor.ExecuteAsync(
            tools, NomeFuncao(tools, "mixed"), """{"mode":"future"}""");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Text, Does.Contain("future_block"));
            Assert.That(outcome.Text, Does.Contain("tool_use"));
            Assert.That(outcome.Text, Does.Not.Contain("nao-expor"));
            Assert.That(outcome.Text, Does.Not.Contain("\"opaque\""));
        }
    }

    [Test]
    public async Task Execucao_Base64Invalido_MantemPlaceholderSemTamanhoInventado()
    {
        // Cobre a borda de RF-001/RF-002: base64 inválido não interrompe o
        // resultado nem inventa byte count; só o placeholder de MIME permanece.
        var server = await CreateServerAsync();
        await RefreshAsync(server.Id);

        await using var db = CreateContext();
        var executor = new ToolExecutor(db, new StubHttpClientFactory(),
            new PythonToolExecutor(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()),
            new McpClientService(db, TestCache.Create()), EmptyRegistry(), new ConfigService(db, TestCache.Create()));
        var tools = await db.Tools.Where(t => t.Url.StartsWith($"mcp://{server.Id}/")).ToListAsync();

        var outcome = await executor.ExecuteAsync(
            tools, NomeFuncao(tools, "mixed"), """{"mode":"invalid_base64"}""");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Text, Does.Contain("image/png"));
            Assert.That(outcome.Text, Does.Contain("application/octet-stream"));
            Assert.That(outcome.Text, Does.Not.Contain("!!!"));
            Assert.That(outcome.Result, Is.Not.Null);
        }
        var blocks = outcome.Result!.Value.GetProperty("mcp").GetProperty("contentBlocks");
        var image = blocks.EnumerateArray().First(b => b.GetProperty("type").GetString() == "image");
        var blob = blocks.EnumerateArray().First(b =>
            b.GetProperty("type").GetString() == "resource"
            && b.GetProperty("resourceKind").GetString() == "blob");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(image.TryGetProperty("dataBytes", out _), Is.False);
            Assert.That(blob.TryGetProperty("blobBytes", out _), Is.False);
        }
    }

    [Test]
    public async Task Execucao_MixedContent_StructuredGrandeEMuitosBlocos_FicaBounded()
    {
        // Cobre RF-002/AC-04/AC-05: structured content grande é omitido por
        // contador e o inventário de blocos fica limitado a 64 entradas.
        var server = await CreateServerAsync();
        await RefreshAsync(server.Id);

        await using var db = CreateContext();
        var executor = new ToolExecutor(db, new StubHttpClientFactory(),
            new PythonToolExecutor(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()),
            new McpClientService(db, TestCache.Create()), EmptyRegistry(), new ConfigService(db, TestCache.Create()));
        var tools = await db.Tools.Where(t => t.Url.StartsWith($"mcp://{server.Id}/")).ToListAsync();

        var outcome = await executor.ExecuteAsync(
            tools, NomeFuncao(tools, "mixed"), """{"mode":"large_many"}""");
        Assert.That(outcome.Result, Is.Not.Null);
        var mcp = outcome.Result!.Value.GetProperty("mcp");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mcp.GetProperty("contentBlocks").GetArrayLength(), Is.EqualTo(64));
            Assert.That(mcp.GetProperty("contentBlocksOmitted").GetInt32(), Is.EqualTo(6));
            Assert.That(mcp.GetProperty("structuredContentChars").GetInt32(), Is.GreaterThan(16 * 1024));
            Assert.That(mcp.GetProperty("structuredContentOmitted").GetBoolean(), Is.True);
            Assert.That(mcp.TryGetProperty("structuredContent", out _), Is.False);
        }
    }

    [Test]
    public async Task Execucao_MixedError_PreservaPayloadEClassificacaoNoEnvelope()
    {
        // Cobre RF-003/AC-06/AC-08: erro MCP preserva o objeto estruturado e
        // mergeia errorCode sem copiar conteúdo para runtime.output.
        var server = await CreateServerAsync();
        await RefreshAsync(server.Id);

        await using var db = CreateContext();
        var executor = new ToolExecutor(db, new StubHttpClientFactory(),
            new PythonToolExecutor(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()),
            new McpClientService(db, TestCache.Create()), EmptyRegistry(), new ConfigService(db, TestCache.Create()));
        var tools = await db.Tools.Where(t => t.Url.StartsWith($"mcp://{server.Id}/")).ToListAsync();

        var outcome = await executor.ExecuteAsync(
            tools, NomeFuncao(tools, "mixed"), """{"mode":"error"}""");
        Assert.That(outcome.Result, Is.Not.Null);
        // Ramo isError do call extraído (S3776 slice): texto final prefixado.
        Assert.That(outcome.Text, Does.StartWith("Erro:"));
        var root = outcome.Result!.Value;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.GetProperty("mcp").GetProperty("structuredContent")
                .GetProperty("answer").GetString(), Is.EqualTo("ok"));
            Assert.That(root.GetProperty("errorCode").GetString(), Is.EqualTo("mcp_tool_error"));
            Assert.That(root.GetProperty("errorRetryable").GetBoolean(), Is.False);
        }

        var envelope = ToolResultRuntimeEnvelope.Apply(
            outcome.Result, "call-mixed", "mcp_mixed", "error", 1,
            outcome.Text, outcome.OutputTruncated, outcome.OriginalOutputChars);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(envelope.GetProperty("mcp").GetProperty("contentBlocks").GetArrayLength(), Is.EqualTo(6));
            Assert.That(envelope.GetProperty("runtime").GetProperty("error")
                .GetProperty("code").GetString(), Is.EqualTo("mcp_tool_error"));
            Assert.That(envelope.GetProperty("runtime").GetProperty("output").GetRawText(),
                Does.Not.Contain("aGVsbG8=").And.Not.Contain("memo://linked"));
        }
    }

    [Test]
    public async Task Execucao_ServidorRemovido_OuDesabilitado_RetornaErro()
    {
        var server = await CreateServerAsync();
        await RefreshAsync(server.Id);

        await using var db = CreateContext();
        var mc1 = TestCache.Create();
        var mcp = new McpClientService(db, mc1);
        var tools = await db.Tools.Where(t => t.Url.StartsWith($"mcp://{server.Id}/")).ToListAsync();

        // Server desabilitado → mensagem de erro (não exceção).
        var disabled = await mcp.CallToolAsync(
            new McpServer { Id = server.Id, Name = "x", Transport = "http", Url = _mcp.Url, Enabled = false },
            "echo", "{}");
        Assert.That(disabled, Does.Contain("desabilitado"));

        // Server deletado → executor devolve erro amigável.
        await _client.DeleteAsync($"/api/v1/mcp/servers/{server.Id}");
        var executor = new ToolExecutor(db, new StubHttpClientFactory(),
            new PythonToolExecutor(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()),
            mcp, EmptyRegistry(), new ConfigService(db, TestCache.Create()));
        var gone = (await executor.ExecuteAsync(tools, NomeFuncao(tools, "echo"), "{}")).Text;
        Assert.That(gone, Does.Contain("não existe mais"));
    }

    // ---- RF-003 (SPEC-20261018-agent-polish): endpoints /prompts ----

    /// <summary>POST /api/v1/users/user/mcp-servers — cria server escopo usuário.</summary>
    private async Task<string> CreateUserServerAsync(string name)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/users/user/mcp-servers/",
            new McpServerUpsertRequest(name, "http", Url: _mcp.Url,
                Headers: new Dictionary<string, string> { ["X-Token"] = "segredo" }));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<McpServerResponse>())!.Id;
    }

    [Test]
    public async Task Prompts_EndpointListaEResolve()
    {
        UseToken(_adminToken);
        var serverId = await CreateUserServerAsync("fake-user-srv");

        // GET /prompts — catálogo efetivo: server habilitado lista o fake.
        var prompts = await _client.GetFromJsonAsync<List<McpPromptItemResponse>>(
            "/api/v1/users/user/mcp-servers/prompts");
        var revisao = prompts!.FirstOrDefault(p =>
            p.Server == "fake-user-srv" && p.Name == "revisao");
        Assert.That(revisao, Is.Not.Null);
        Assert.That(revisao!.Arguments, Is.EqualTo(ArquivoArray));

        // Server desligado sai do catálogo efetivo (braço EnabledForMe).
        var off = await _client.PutAsJsonAsync(
            $"/api/v1/users/user/mcp-servers/{serverId}/enabled", new { enabled = false });
        Assert.That(off.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var semServer = await _client.GetFromJsonAsync<List<McpPromptItemResponse>>(
            "/api/v1/users/user/mcp-servers/prompts");
        Assert.That(semServer!.Any(p => p.Server == "fake-user-srv"), Is.False);

        // POST /prompts/resolve — texto do prompts/get.
        await _client.PutAsJsonAsync(
            $"/api/v1/users/user/mcp-servers/{serverId}/enabled", new { enabled = true });
        var resolve = await _client.PostAsJsonAsync(
            "/api/v1/users/user/mcp-servers/prompts/resolve",
            new McpPromptResolveRequest("fake-user-srv", "revisao", "a.cs"));
        Assert.That(resolve.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await resolve.Content.ReadAsStringAsync());
        var resolved = await resolve.Content.ReadFromJsonAsync<McpPromptResolveResponse>();
        Assert.That(resolved!.Text, Is.EqualTo("revise:a.cs"));
    }

    [Test]
    public async Task UserMcpTools_ListaToolsDoCatalogoEfetivo()
    {
        UseToken(_adminToken);
        var serverId = await CreateUserServerAsync("fake-user-tools");

        // GET /{id}/tools — tools virtuais materializadas do server fake.
        var tools = await _client.GetFromJsonAsync<List<McpToolResponse>>(
            $"/api/v1/users/user/mcp-servers/{serverId}/tools");
        Assert.That(tools, Is.Not.Null.And.Not.Empty);
        Assert.That(tools!.Any(t => t.Name.Contains("echo")), Is.True);

        // 404 — server fora do catálogo efetivo do usuário.
        var missing = await _client.GetAsync("/api/v1/users/user/mcp-servers/ghost/tools");
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task Prompts_EndpointResolve_Erros()
    {
        UseToken(_adminToken);
        await CreateUserServerAsync("fake-user-srv2");

        // 400 — campos obrigatórios.
        var bad = await _client.PostAsJsonAsync(
            "/api/v1/users/user/mcp-servers/prompts/resolve",
            new McpPromptResolveRequest("", "revisao"));
        Assert.That(bad.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        // 404 — prompt inexistente no server conhecido.
        var missing = await _client.PostAsJsonAsync(
            "/api/v1/users/user/mcp-servers/prompts/resolve",
            new McpPromptResolveRequest("fake-user-srv2", "naoexiste"));
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        // 404 — server desconhecido.
        var noServer = await _client.PostAsJsonAsync(
            "/api/v1/users/user/mcp-servers/prompts/resolve",
            new McpPromptResolveRequest("ghost", "revisao"));
        Assert.That(noServer.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    // ---- SPEC-20261018-mcp-oauth: endpoints de auth do server do usuário ----

    [Test]
    public async Task OAuth_Status_Authorize_Disconnect()
    {
        UseToken(_adminToken);
        var id = await CreateUserServerAsync($"oauth-{Guid.NewGuid():N}");

        // Status inicial: none.
        var status = await _client.GetFromJsonAsync<JsonObject>(
            $"/api/v1/users/user/mcp-servers/{id}/oauth/status");
        Assert.That(status!["authState"]!.GetValue<string>(), Is.EqualTo("none"));

        // Authorize: endpoint sem OAuth → 400 claro.
        var authorize = await _client.GetAsync(
            $"/api/v1/users/user/mcp-servers/{id}/oauth/authorize");
        Assert.That(authorize.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        // Disconnect: idempotente → none.
        var disconnect = await _client.PostAsync(
            $"/api/v1/users/user/mcp-servers/{id}/oauth/disconnect", null);
        Assert.That(disconnect.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        // 404 em server alheio/inexistente.
        var missing = await _client.GetAsync(
            "/api/v1/users/user/mcp-servers/ghost/oauth/status");
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task OAuth_CallbackAnonimo_StateInvalido()
    {
        var anon = _factory.CreateClient();
        var resp = await anon.GetAsync("/api/mcp/oauth/callback?code=x&state=y");
        Assert.That(resp.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var html = await resp.Content.ReadAsStringAsync();
        Assert.That(html, Does.Contain("Falha"));
        anon.Dispose();
    }

    private sealed class ThrowingHybridCache : HybridCache
    {
        public override ValueTask<T> GetOrCreateAsync<TState, T>(
            string key, TState state,
            Func<TState, CancellationToken, ValueTask<T>> factory,
            HybridCacheEntryOptions? options = null,
            IEnumerable<string>? tags = null,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("cache indisponível");

        public override ValueTask SetAsync<T>(
            string key, T value, HybridCacheEntryOptions? options = null,
            IEnumerable<string>? tags = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("cache indisponível");

        public override ValueTask RemoveAsync(
            string key, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("cache indisponível");

        public override ValueTask RemoveByTagAsync(
            string tag, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("cache indisponível");
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    [Test]
    public async Task OperacoesOpcionais_ServerInalcancavel_DegradaSemExcecao()
    {
        // Server morto (porta recusada): resources/list, prompts/list e
        // prompts/get degradam para vazio/null em vez de propagar.
        var row = new McpServer
        {
            Id = $"dead-{Guid.NewGuid():N}",
            Name = "dead",
            Transport = "http",
            Url = "http://127.0.0.1:1",
            HeadersJson = "{}",
            Enabled = true,
            CreatedAt = 1,
            UpdatedAt = 1,
        };
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create(),
            logger: NullLogger<McpClientService>.Instance);

        var resources = await service.ListResourcesAsync(row);
        var prompts = await service.ListPromptsAsync(row);
        var prompt = await service.GetPromptAsync(
            row, "code_review", new Dictionary<string, object?>());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resources, Is.Empty);
            Assert.That(prompts, Is.Empty);
            Assert.That(prompt, Is.Null);
        }
    }

    [Test]
    public async Task Refresh_CapacidadeAnunciadaMasListaFalha_DegradaSemExcecao()
    {
        // Server anuncia resources/prompts mas responde -32601 nas listas:
        // o refresh materializa as tools e degrada as capacidades sem
        // propagar a falha (caminho dos catches de discovery).
        using var fake = new FakeMcpServer(toolsOnly: true)
        {
            AdvertiseResources = true,
            AdvertisePrompts = true,
        };
        fake.Start();
        var row = new McpServer
        {
            Id = $"adv-{Guid.NewGuid():N}",
            Name = "adv",
            Transport = "http",
            Url = fake.Url,
            HeadersJson = "{\"X-Token\":\"segredo\"}",
            Enabled = true,
            CreatedAt = 1,
            UpdatedAt = 1,
        };
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create(),
            logger: NullLogger<McpClientService>.Instance);

        var count = await service.RefreshToolsAsync(row);

        Assert.That(count, Is.EqualTo(4), "tools reais do fake materializam mesmo com probes falhando");
    }
}
