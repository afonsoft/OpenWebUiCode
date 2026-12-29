using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Covers SPEC-20261227-mcp-elicitation-bridge RF-001..RF-005: ponte de
/// elicitation MCP ↔ gate canônico de perguntas. Round-trip end-to-end sobre
/// stdio (server fake Python que empurra elicitation/create no meio do
/// tools/call) mais a matriz fail-closed de validação/cancelamento.
/// </summary>
[TestFixture]
public class McpElicitationTests
{
    private string _dbPath = "";

    [SetUp]
    public void SetUp()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), "mcp-elicit-" + Guid.NewGuid().ToString("N") + ".db");
        using var db = CreateContext();
        db.Database.EnsureCreated();
    }

    [TearDown]
    public void TearDown()
    {
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); } catch { /* best effort */ }
    }

    private AppDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={_dbPath}").Options);

    private static void WriteEnvLauncher(string scriptPath, string capturePath, string behavior,
        string launcherPath, string? delay = null)
    {
        // Wrapper shell: exporta os envs do comportamento e executa o fake —
        // contorna o permit-list de env do stdio (só NOMES passam) fixando os
        // valores no launcher, que é parte do próprio fixture de teste.
        File.WriteAllText(launcherPath,
            "#!/bin/sh\n"
            + $"FAKE_MCP_BEHAVIOR={behavior} FAKE_MCP_CAPTURE={capturePath} "
            + (delay is null ? "" : $"FAKE_MCP_DELAY={delay} ")
            + $"exec python3 {scriptPath}\n");
    }

    private static async Task<(McpServer Server, string Capture)> SetupFakeAsync(
        string behavior, string? delay = null)
    {
        var (script, capture) = FakeMcpStdioServer.Materialize();
        var launcher = script + ".sh";
        WriteEnvLauncher(script, capture, behavior, launcher, delay);
        await Task.CompletedTask;
        return (new McpServer
        {
            Name = "fake-stdio",
            Transport = "stdio",
            Command = "/bin/sh",
            ArgsJson = JsonSerializer.Serialize(new[] { launcher }),
            Enabled = true,
        }, capture);
    }

    private static JsonElement InitializeCapabilities(string capture)
    {
        var events = FakeMcpStdioServer.ReadCapture(capture);
        var init = events.FirstOrDefault(e => e.Event == "initialize").Data;
        Assert.That(init.ValueKind, Is.Not.EqualTo(JsonValueKind.Undefined),
            "server fake não capturou o initialize do client");
        return init.GetProperty("capabilities").Clone();
    }

    private static JsonElement ElicitResult(string capture)
    {
        var events = FakeMcpStdioServer.ReadCapture(capture);
        var result = events.FirstOrDefault(e => e.Event == "elicit_result").Data;
        Assert.That(result.ValueKind, Is.Not.EqualTo(JsonValueKind.Undefined),
            "server fake não capturou o resultado da elicitation");
        return result;
    }

    /// <summary>Bridge fake scriptada: respostas por índice ou desfecho não-resposta.</summary>
    private sealed class ScriptedBridge(McpElicitationReply reply) : IMcpElicitationBridge
    {
        public int Invocations { get; private set; }
        public McpElicitationForm? LastForm { get; private set; }

        public Task<McpElicitationReply> ElicitAsync(McpElicitationForm form, CancellationToken ct)
        {
            Invocations++;
            LastForm = form;
            return Task.FromResult(reply);
        }
    }

    private sealed class ThrowingBridge : IMcpElicitationBridge
    {
        public Task<McpElicitationReply> ElicitAsync(McpElicitationForm form, CancellationToken ct) =>
            throw new InvalidOperationException("falha sintética do gate");
    }

    // RF-001: sem bridge (discovery/refresh/callers não-run) a capacidade
    // elicitation NÃO é anunciada no initialize.
    [Test]
    public async Task SemBridge_InitializeNaoAnunciaElicitation()
    {
        var (server, capture) = await SetupFakeAsync("plain");
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create());

        var outcome = await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None);

        Assert.That(outcome.Text, Does.Contain("plain-ok"), outcome.Text);
        var caps = InitializeCapabilities(capture);
        Assert.That(caps.TryGetProperty("elicitation", out _), Is.False,
            "sem bridge a capacidade elicitation não pode ser anunciada");
    }

    // RF-001: com bridge a capacidade é anunciada em form mode apenas —
    // nunca url.
    [Test]
    public async Task ComBridge_InitializeAnunciaElicitationFormSemUrl()
    {
        var (server, capture) = await SetupFakeAsync("accept");
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create());
        var bridge = new ScriptedBridge(new McpElicitationReply(
            McpElicitationReplyKind.Answered, ["afonso", "3", "red"]));

        await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None,
            elicitationBridge: bridge);

        var caps = InitializeCapabilities(capture);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(caps.TryGetProperty("elicitation", out var elicit), Is.True,
                    "com bridge a capacidade elicitation precisa ser anunciada");
            Assert.That(elicit.TryGetProperty("form", out _), Is.True,
                "form mode precisa estar presente");
            Assert.That(elicit.TryGetProperty("url", out var url) && url.ValueKind != JsonValueKind.Null,
                Is.False, "url mode nunca é anunciado nesta fatia");
        }
    }

    // RF-002/003 + AC1: resposta válida vira accept com content tipado por
    // schema — string como string, integer como número, enum como string.
    [Test]
    public async Task ElicitacaoValida_DevolveAcceptComConteudoTipado()
    {
        var (server, capture) = await SetupFakeAsync("accept");
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create());
        var bridge = new ScriptedBridge(new McpElicitationReply(
            McpElicitationReplyKind.Answered, ["afonso", "3", "red"]));

        var outcome = await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None,
            elicitationBridge: bridge);

        Assert.That(outcome.Text, Does.Contain("action=accept"), outcome.Text);
        var result = ElicitResult(capture);
        Assert.That(result.GetProperty("action").GetString(), Is.EqualTo("accept"));
        var content = result.GetProperty("content");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(content.GetProperty("name").ValueKind, Is.EqualTo(JsonValueKind.String));
            Assert.That(content.GetProperty("name").GetString(), Is.EqualTo("afonso"));
            Assert.That(content.GetProperty("count").ValueKind, Is.EqualTo(JsonValueKind.Number));
            Assert.That(content.GetProperty("count").GetInt32(), Is.EqualTo(3));
            Assert.That(content.GetProperty("color").GetString(), Is.EqualTo("red"));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bridge.Invocations, Is.EqualTo(1));
            Assert.That(bridge.LastForm!.Fields, Has.Count.EqualTo(3));
        }
    }

    // RF-001/AC3: url mode é recusado ANTES de qualquer interação — a bridge
    // não é nem invocada.
    [Test]
    public async Task ModoUrl_RecusadoAntesDeQualquerInteracao()
    {
        var (server, _) = await SetupFakeAsync("url");
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create());
        var bridge = new ScriptedBridge(new McpElicitationReply(
            McpElicitationReplyKind.Answered, ["x"]));

        var outcome = await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None,
            elicitationBridge: bridge);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Text, Does.Contain("action=decline"), outcome.Text);
            Assert.That(bridge.Invocations, Is.Zero, "url mode não pode abrir interação");
        }
    }

    // RF-003/AC3: schemas não suportados (multi-select, nested, >5 props)
    // são recusados antes de qualquer interação.
    [TestCase("multiselect")]
    [TestCase("nested")]
    [TestCase("oversized")]
    public async Task SchemaNaoSuportado_RecusadoAntesDeInteracao(string behavior)
    {
        var (server, _) = await SetupFakeAsync(behavior);
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create());
        var bridge = new ScriptedBridge(new McpElicitationReply(
            McpElicitationReplyKind.Answered, ["x"]));

        var outcome = await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None,
            elicitationBridge: bridge);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Text, Does.Contain("action=decline"), outcome.Text);
            Assert.That(bridge.Invocations, Is.Zero, $"{behavior} não pode abrir interação");
        }
    }

    // RF-003/AC5: respostas que violam o schema não voltam ao server —
    // viram decline sem content.
    [TestCase("|3|red", "required em branco")]
    [TestCase("afonso|99|red", "número acima do máximo")]
    [TestCase("afonso|0|red", "número abaixo do mínimo")]
    [TestCase("afonso|abc|red", "número não-parseável")]
    [TestCase("afonso|3|yellow", "enum fora do conjunto")]
    public async Task RespostaInvalida_ViraDeclineSemConteudo(string answersPipe, string cenario)
    {
        var (server, capture) = await SetupFakeAsync("accept");
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create());
        // Posições vazias no pipe representam resposta em branco (null).
        var answers = answersPipe.Split('|').Select(a => a.Length == 0 ? null : a).ToArray();
        var bridge = new ScriptedBridge(new McpElicitationReply(
            McpElicitationReplyKind.Answered, answers));

        await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None,
            elicitationBridge: bridge);

        var result = ElicitResult(capture);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GetProperty("action").GetString(), Is.EqualTo("decline"), cenario);
            Assert.That(result.TryGetProperty("content", out var content)
                && content.ValueKind == JsonValueKind.Object && content.EnumerateObject().Any(),
                Is.False, $"content não pode ir ao server quando inválido ({cenario})");
        }
    }

    // RF-002/003: campo opcional em branco é omitido do content — nunca null.
    [Test]
    public async Task OpcionalEmBranco_OmitidoDoConteudo()
    {
        var (server, capture) = await SetupFakeAsync("accept");
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create());
        var bridge = new ScriptedBridge(new McpElicitationReply(
            McpElicitationReplyKind.Answered, ["afonso", null, null]));

        await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None,
            elicitationBridge: bridge);

        var content = ElicitResult(capture).GetProperty("content");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(content.GetProperty("name").GetString(), Is.EqualTo("afonso"));
            Assert.That(content.TryGetProperty("count", out _), Is.False);
            Assert.That(content.TryGetProperty("color", out _), Is.False);
        }
    }

    // RF-004: recusa do dono vira decline sem content.
    [Test]
    public async Task RecusaDoDono_ViraDeclineSemConteudo()
    {
        var (server, capture) = await SetupFakeAsync("accept");
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create());
        var bridge = new ScriptedBridge(new McpElicitationReply(McpElicitationReplyKind.Declined));

        await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None,
            elicitationBridge: bridge);

        var result = ElicitResult(capture);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GetProperty("action").GetString(), Is.EqualTo("decline"));
            Assert.That(result.TryGetProperty("content", out _), Is.False);
        }
    }

    // RF-004: cancelamento/timeout nunca é afirmativo.
    [Test]
    public async Task Cancelamento_ViraCancelSemConteudo()
    {
        var (server, capture) = await SetupFakeAsync("accept");
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create());
        var bridge = new ScriptedBridge(new McpElicitationReply(McpElicitationReplyKind.Cancelled));

        await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None,
            elicitationBridge: bridge);

        var result = ElicitResult(capture);
        Assert.That(result.GetProperty("action").GetString(), Is.EqualTo("cancel"));
    }

    // RF-004/AC6: exceção na bridge não escapa para o loop de transporte —
    // vira cancel/decline e a chamada completa.
    [Test]
    public async Task ExcecaoNaBridge_NaoDerrubaTransporte()
    {
        var (server, capture) = await SetupFakeAsync("accept");
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create());

        // Se a exceção escapasse da bridge para o transporte, a própria
        // await falharia o teste — a asserção é a completude da chamada.
        var outcome = await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None,
            elicitationBridge: new ThrowingBridge());
        Assert.That(outcome, Is.Not.Null);
        var result = ElicitResult(capture);
        var action = result.GetProperty("action").GetString();
        Assert.That(action, Is.Not.EqualTo("accept"), "falha na bridge nunca pode ser afirmativa");
    }

    // RF-003: boolean schema valida parse estrito; opção booleana verdadeira
    // chega como boolean tipado ao server.
    [Test]
    public async Task BooleanoValido_ChegaTipado()
    {
        var (server, capture) = await SetupFakeAsync("boolean");
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create());
        var bridge = new ScriptedBridge(new McpElicitationReply(
            McpElicitationReplyKind.Answered, ["true"]));

        await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None,
            elicitationBridge: bridge);

        var content = ElicitResult(capture).GetProperty("content");
        Assert.That(content.GetProperty("confirm").ValueKind, Is.EqualTo(JsonValueKind.True));
    }

    // RF-005: chamada NÃO-elicitada lenta em conexão com bridge usa o timeout
    // estendido — sem bridge a mesma chamada estoura o timeout curto.
    [Test]
    public async Task ChamadaLenta_ComBridgeSobreviveAoTimeoutCurto()
    {
        var (server, _) = await SetupFakeAsync("slow", delay: "2");
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create(), TimeSpan.FromSeconds(1));
        var bridge = new ScriptedBridge(new McpElicitationReply(McpElicitationReplyKind.Declined));

        var bridged = await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None,
            elicitationBridge: bridge);
        Assert.That(bridged.Text, Does.Contain("slow-ok"), bridged.Text);

        var unbridged = await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None);
        Assert.That(unbridged.Text, Does.Contain("timeout"), unbridged.Text);
    }

    // RF-003: enum intitulado (oneOf const/title) é suportado — o valor bruto
    // const validado vai ao server.
    [Test]
    public async Task EnumIntitulado_AceitoComConstValidado()
    {
        var (server, capture) = await SetupFakeAsync("titledenum");
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create());
        var bridge = new ScriptedBridge(new McpElicitationReply(
            McpElicitationReplyKind.Answered, ["blue"]));

        var outcome = await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None,
            elicitationBridge: bridge);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Text, Does.Contain("action=accept"), outcome.Text);
            Assert.That(ElicitResult(capture).GetProperty("content")
                .GetProperty("color").GetString(), Is.EqualTo("blue"));
        }
    }

    // RF-003: enum legado (enum+enumNames) ainda emitido por servers antigos
    // é suportado defensivamente.
    [Test]
    public async Task EnumLegado_AceitoComValorValidado()
    {
        var (server, capture) = await SetupFakeAsync("legacyenum");
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create());
        var bridge = new ScriptedBridge(new McpElicitationReply(
            McpElicitationReplyKind.Answered, ["red"]));

        var outcome = await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None,
            elicitationBridge: bridge);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Text, Does.Contain("action=accept"), outcome.Text);
            Assert.That(ElicitResult(capture).GetProperty("content")
                .GetProperty("color").GetString(), Is.EqualTo("red"));
        }
    }

    // RF-003: string acima do maxLength vira decline sem content.
    [Test]
    public async Task TextoAcimaDoMaxLength_ViraDecline()
    {
        var (server, capture) = await SetupFakeAsync("textcap");
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create());
        var bridge = new ScriptedBridge(new McpElicitationReply(
            McpElicitationReplyKind.Answered, ["mais-de-cinco-chars"]));

        await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None,
            elicitationBridge: bridge);

        Assert.That(ElicitResult(capture).GetProperty("action").GetString(),
            Is.EqualTo("decline"));
    }

    // RF-003: boolean não-parseável vira decline.
    [Test]
    public async Task BooleanoInvalido_ViraDecline()
    {
        var (server, capture) = await SetupFakeAsync("boolean");
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create());
        var bridge = new ScriptedBridge(new McpElicitationReply(
            McpElicitationReplyKind.Answered, ["talvez"]));

        await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None,
            elicitationBridge: bridge);

        Assert.That(ElicitResult(capture).GetProperty("action").GetString(),
            Is.EqualTo("decline"));
    }

    // RF-003/004: respostas em quantidade divergente dos campos ou nulas
    // nunca viram content — o desalinhamento é tratado como inválido.
    [TestCase(2, "menos respostas que campos")]
    [TestCase(4, "mais respostas que campos")]
    public async Task QuantidadeDivergenteDeRespostas_ViraDecline(int count, string cenario)
    {
        var (server, capture) = await SetupFakeAsync("accept");
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create());
        var answers = Enumerable.Repeat<string?>("x", count).ToArray();
        var bridge = new ScriptedBridge(new McpElicitationReply(
            McpElicitationReplyKind.Answered, answers));

        await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None,
            elicitationBridge: bridge);

        Assert.That(ElicitResult(capture).GetProperty("action").GetString(),
            Is.EqualTo("decline"), cenario);
    }

    // RF-004: Answered sem lista de respostas vira decline.
    [Test]
    public async Task AnsweredSemRespostas_ViraDecline()
    {
        var (server, capture) = await SetupFakeAsync("accept");
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create());
        var bridge = new ScriptedBridge(new McpElicitationReply(
            McpElicitationReplyKind.Answered));

        await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None,
            elicitationBridge: bridge);

        Assert.That(ElicitResult(capture).GetProperty("action").GetString(),
            Is.EqualTo("decline"));
    }

    // RF-004: OperationCanceledException da bridge vira cancel sem escapar.
    [Test]
    public async Task CancelamentoNaBridge_ViraCancelSemEscapar()
    {
        var (server, capture) = await SetupFakeAsync("accept");
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create());

        var outcome = await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None,
            elicitationBridge: new CancellingBridge());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome, Is.Not.Null);
            Assert.That(ElicitResult(capture).GetProperty("action").GetString(),
                Is.EqualTo("cancel"));
        }
    }

    private sealed class CancellingBridge : IMcpElicitationBridge
    {
        public Task<McpElicitationReply> ElicitAsync(McpElicitationForm form, CancellationToken ct) =>
            throw new OperationCanceledException("cancelamento sintético do gate");
    }
}
