using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Api.Runs;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Application.Interfaces;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Runs;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Cobre SPEC-20261227-mcp-elicitation-bridge RF-002/004/005 no adaptador
/// de run extraído: fato durável + eventos vivos + conversão da decisão do
/// dono em reply estruturado — nunca afirmativa nem dado malformado para o
/// server externo.
/// </summary>
[TestFixture, IsolateEnvironment]
public sealed class McpElicitationRunBridgeTests
{
    private string _dbPath = null!;

    [SetUp]
    public async Task SetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-elicit-{Guid.NewGuid():N}.db");
        await using var db = CreateContext();
        await db.Database.EnsureCreatedAsync();
        db.Users.Add(new User
        {
            Id = "u1", Name = "User", Email = "u@local", PasswordHash = "x",
            Role = "user",
        });
        db.Chats.Add(new Chat { Id = "c1", UserId = "u1", Title = "Chat" });
        db.ChatRuns.Add(RunEntity());
        await db.SaveChangesAsync();
    }

    [TearDown]
    public void TearDown()
    {
        if (File.Exists(_dbPath))
        {
            TestInfra.DeleteDb(_dbPath);
        }
    }

    private static ChatRun RunEntity() => new()
    {
        Id = "run1", ChatId = "c1", UserId = "u1", Model = "fake",
        Status = ChatRunStatus.Running, RequestJson = "{}",
    };

    private AppDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);

    private static McpElicitationForm FormularioSimples() => new(
        "fake-server", "Preciso de dados",
        [new McpElicitationField("nome", McpElicitationFieldKind.Text,
            "Nome", null, true, MaxLength: 40)]);

    private McpElicitationRunBridge CriarPonte(
        ChatRunBroadcaster broadcaster,
        Func<string, RunQuestionAskedEvent, CancellationToken,
            Task<ChatRunApprovals.ApprovalResult>> waitFactory)
    {
        var db = CreateContext();
        var runEvents = new RunEventWriter(
            db, NullLogger<RunEventWriter>.Instance);
        var bus = new AgentRunEventBus(
            Array.Empty<IAgentRunObserver>(),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            NullLogger<AgentRunEventBus>.Instance);
        return new McpElicitationRunBridge(
            runEvents, broadcaster, bus, waitFactory, RunEntity());
    }

    private static ChatRunApprovals.ApprovalResult Aprovado(string? message) =>
        new(true, message);

    // RF-002: caminho feliz — fato durável, eventos vivos e respostas
    // tipadas alinhadas por índice voltam como Answered.
    [Test]
    public async Task AprovadoComJson_RespondeTipadoEPersisteFato()
    {
        var broadcaster = new ChatRunBroadcaster();
        string? callIdObservado = null;
        var ponte = CriarPonte(broadcaster, (callId, _, _) =>
        {
            callIdObservado = callId;
            return Task.FromResult(Aprovado("""{"answers":["afonso"]}"""));
        });

        var reply = await ponte.ElicitAsync(FormularioSimples(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reply.Kind, Is.EqualTo(McpElicitationReplyKind.Answered));
            Assert.That(reply.Answers, Is.EqualTo((string?[])["afonso"]));
            Assert.That(callIdObservado, Does.StartWith("mcpelicit-"));
        }
        await using var db = CreateContext();
        var fatos = await db.ChatRunEvents
            .Where(e => e.RunId == "run1" && e.Type == "approval_gate_opened")
            .ToListAsync();
        Assert.That(fatos, Has.Count.EqualTo(1), "fato durável do gate");
        string? gate;
        bool canRemember;
        using (var doc = JsonDocument.Parse(fatos[0].PayloadJson))
        {
            gate = doc.RootElement.GetProperty("gate").GetString();
            canRemember = doc.RootElement.GetProperty("canRemember").GetBoolean();
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(gate, Is.EqualTo("mcp_elicitation"));
            Assert.That(canRemember, Is.False);
        }
        var (backlog, _) = broadcaster.GetEventsSince("run1", 0);
        var payloads = string.Join("\n", backlog.Select(e => e.Payload));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payloads, Does.Contain("event: question_asked"));
            Assert.That(payloads, Does.Contain("awaiting_approval"));
        }
    }

    // RF-002: campo único aceita texto livre simples como resposta.
    [Test]
    public async Task AprovadoComTextoLivre_CampoUnicoResponde()
    {
        var ponte = CriarPonte(new ChatRunBroadcaster(), (_, _, _) =>
            Task.FromResult(Aprovado("resposta livre")));

        var reply = await ponte.ElicitAsync(FormularioSimples(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reply.Kind, Is.EqualTo(McpElicitationReplyKind.Answered));
            Assert.That(reply.Answers, Is.EqualTo((string?[])["resposta livre"]));
        }
    }

    // RF-004: rejeição explícita do dono vira Declined — nunca conteúdo.
    [Test]
    public async Task Rejeitado_ViraDeclined()
    {
        var ponte = CriarPonte(new ChatRunBroadcaster(), (_, _, _) =>
            Task.FromResult(new ChatRunApprovals.ApprovalResult(
                false, null, ChatRunApprovals.ApprovalDenialReason.Rejected)));

        var reply = await ponte.ElicitAsync(FormularioSimples(), CancellationToken.None);

        Assert.That(reply.Kind, Is.EqualTo(McpElicitationReplyKind.Declined));
    }

    // RF-004: timeout/cancelamento/conflito viram Cancelled — distintos de
    // rejeição, e igualmente sem conteúdo.
    [TestCase(ChatRunApprovals.ApprovalDenialReason.Timeout)]
    [TestCase(ChatRunApprovals.ApprovalDenialReason.Cancelled)]
    [TestCase(ChatRunApprovals.ApprovalDenialReason.Conflict)]
    public async Task NaoRejeicao_ViraCancelled(ChatRunApprovals.ApprovalDenialReason motivo)
    {
        var ponte = CriarPonte(new ChatRunBroadcaster(), (_, _, _) =>
            Task.FromResult(new ChatRunApprovals.ApprovalResult(false, null, motivo)));

        var reply = await ponte.ElicitAsync(FormularioSimples(), CancellationToken.None);

        Assert.That(reply.Kind, Is.EqualTo(McpElicitationReplyKind.Cancelled), motivo.ToString());
    }

    // RF-004: aprovação com mensagem fora do contrato do form vira Declined
    // — dado malformado nunca chega ao server.
    [TestCase(null)]
    [TestCase("")]
    [TestCase("{\"answers\":[]}")]
    [TestCase("{\"answers\":[\"a\",\"b\"]}")]
    public async Task MensagemForaDoContrato_ViraDeclined(string? mensagem)
    {
        var ponte = CriarPonte(new ChatRunBroadcaster(), (_, _, _) =>
            Task.FromResult(Aprovado(mensagem)));

        var reply = await ponte.ElicitAsync(FormularioSimples(), CancellationToken.None);

        Assert.That(reply.Kind, Is.EqualTo(McpElicitationReplyKind.Declined), mensagem ?? "null");
    }

    // RF-002: form sem campos mapeáveis não abre gate nenhum — decline
    // imediato sem fato durável.
    [Test]
    public async Task FormSemCampos_DeclineSemGate()
    {
        var ponte = CriarPonte(new ChatRunBroadcaster(), (_, _, _) =>
            throw new InvalidOperationException("gate não deveria abrir"));

        var reply = await ponte.ElicitAsync(
            new McpElicitationForm("fake", "vazio", []), CancellationToken.None);

        Assert.That(reply.Kind, Is.EqualTo(McpElicitationReplyKind.Declined));
        await using var db = CreateContext();
        Assert.That(await db.ChatRunEvents.CountAsync(e => e.RunId == "run1"), Is.Zero);
    }

    // RF-005/SEC: texto não-confiável do server é scrubbed/truncado no
    // payload vivo e no fato durável — segredo embutido nunca sai íntegro.
    [Test]
    public async Task PerguntaComSegredo_EsfoladaAntesDePublicar()
    {
        var segredo = "sk-abcdefgh12345678";
        var form = new McpElicitationForm("fake", "informe " + segredo,
            [new McpElicitationField("nome", McpElicitationFieldKind.Text,
                "Nome", null, true, MaxLength: 40)]);
        RunQuestionAskedEvent? askedObservado = null;
        var ponte = CriarPonte(new ChatRunBroadcaster(), (_, asked, _) =>
        {
            askedObservado = asked;
            return Task.FromResult(Aprovado("x"));
        });

        await ponte.ElicitAsync(form, CancellationToken.None);

        Assert.That(askedObservado, Is.Not.Null);
        Assert.That(askedObservado!.Question, Does.Not.Contain(segredo),
            "o payload vivo nunca carrega o segredo íntegro");
    }
}
