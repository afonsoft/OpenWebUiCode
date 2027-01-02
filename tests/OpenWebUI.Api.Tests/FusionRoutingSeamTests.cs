using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Api.Completions;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261229-fusion-dynamic-routing RF-005 (fatia G2): seam tipada de
/// routing no tool loop — ordem depois de steer/context notes/user edits e
/// antes de snapshot/budget/announce/provider call; mutação centralizada de
/// ToolLoopMutable.Request somente na seam; cancellation relido antes da
/// mutação; reavaliação em overflow compaction antes da retry.
/// </summary>
[TestFixture]
public class FusionRoutingSeamTests
{
    private string _dbPath = null!;
    private AppDbContext _db = null!;
    private ConfigService _config = null!;

    [SetUp]
    public void SetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"owui-seam-{Guid.NewGuid():N}.db");
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);
        _db.Database.EnsureCreated();
        _config = new ConfigService(_db, TestCache.Create());
    }

    [TearDown]
    public void TearDown()
    {
        _db.Dispose();
        if (File.Exists(_dbPath))
        {
            TestInfra.DeleteDb(_dbPath);
        }
    }

    private sealed class QueueHandler(List<string> bodies,
        params string[] responses) : HttpMessageHandler
    {
        private int _calls;
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is not null)
            {
                bodies.Add(await request.Content.ReadAsStringAsync(ct));
            }
            var body = responses[Math.Min(_calls++, responses.Length - 1)];
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8,
                    "text/event-stream"),
            };
        }
    }

    private sealed class QueueFactory(HttpMessageHandler h) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(h);
    }

    private async Task<ProviderService> NewProvidersAsync(HttpMessageHandler h)
    {
        await _config.SetAsync("connections", new ConnectionsConfig(
            [], ["http://x.test"], ["k"]));
        return new ProviderService(new QueueFactory(h), _config,
            NullLogger<ProviderService>.Instance, TestCache.Create(),
            new ConfigurationBuilder().Build());
    }

    private ToolExecutor NewExecutor() =>
        new(_db, new QueueFactory(new QueueHandler([])),
            new PythonToolExecutor(new ConfigurationBuilder().Build()),
            new McpClientService(_db, TestCache.Create()),
            new BuiltinToolRegistry(
                [], new ConfigurationBuilder().Build()),
            _config);

    private static string Sse(string text) =>
        $"data: {{\"choices\":[{{\"index\":0,\"delta\":{{\"content\":\"{text}\"}}}}]}}\n\n"
        + "data: [DONE]\n\n";

    private static ChatCompletionRequest Req() =>
        new("leader-x", [new ChatCompletionMessage("user", "faz o trabalho")],
            Stream: true, Connection: "openai");

    private static string ModelOf(string body)
    {
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.GetProperty("model").GetString()!;
    }

    // RF-005: a seam roda depois das notas/edits e antes de snapshot, budget
    // e da chamada ao provider — checkpoint/budget da mesma rodada já veem
    // o leaf novo.
    [Test]
    public async Task Seam_OrdemAntesDeSnapshotBudgetEProvider()
    {
        var bodies = new List<string>();
        var order = new List<string>();
        var providers = await NewProvidersAsync(new QueueHandler(bodies,
            Sse("resposta final")));
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnRoutingSeamAsync: (_, _) =>
            {
                order.Add("seam");
                return Task.FromResult<ChatPipeline.RoutingSeamDecision?>(
                    new ChatPipeline.RoutingSeamDecision("sidekick-x"));
            },
            OnCheckpointAsync: (_, _) =>
            {
                order.Add("snapshot");
                return Task.CompletedTask;
            },
            OnBudgetCheckAsync: _ =>
            {
                order.Add("budget");
                return Task.FromResult<string?>(null);
            },
            OnStepAsync: (_, _, _) =>
            {
                order.Add("announce");
                return Task.CompletedTask;
            });

        await ChatPipeline.RunToolLoopAsync(Req(), [],
            NewExecutor(), providers, CancellationToken.None,
            new ChatPipeline.ToolLoopOptions(callbacks, UserId: "u1",
                Log: NullLogger.Instance));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(order.IndexOf("seam"), Is.GreaterThanOrEqualTo(0));
            Assert.That(order.IndexOf("seam"), Is.LessThan(order.IndexOf("snapshot")));
            Assert.That(order.IndexOf("seam"), Is.LessThan(order.IndexOf("budget")));
            Assert.That(order.IndexOf("seam"), Is.LessThan(order.IndexOf("announce")));
            Assert.That(ModelOf(bodies[0]), Is.EqualTo("sidekick-x"),
                "a primeira chamada ao provider já usa o leaf novo");
        }
    }

    // RF-005: decisão null mantém o leaf original — request intocado.
    [Test]
    public async Task Seam_DecisaoNull_MantemLeaf()
    {
        var bodies = new List<string>();
        var providers = await NewProvidersAsync(new QueueHandler(bodies,
            Sse("ok")));
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnRoutingSeamAsync: (_, _) =>
                Task.FromResult<ChatPipeline.RoutingSeamDecision?>(null));

        await ChatPipeline.RunToolLoopAsync(Req(), [],
            NewExecutor(), providers, CancellationToken.None,
            new ChatPipeline.ToolLoopOptions(callbacks, UserId: "u1"));

        Assert.That(ModelOf(bodies[0]), Is.EqualTo("leader-x"));
    }

    // RF-005: decisão igual ao leaf atual é no-op de mutação.
    [Test]
    public async Task Seam_MesmoLeaf_NaoMuta()
    {
        var bodies = new List<string>();
        var providers = await NewProvidersAsync(new QueueHandler(bodies,
            Sse("ok")));
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnRoutingSeamAsync: (_, _) =>
                Task.FromResult<ChatPipeline.RoutingSeamDecision?>(
                    new ChatPipeline.RoutingSeamDecision("leader-x")));

        await ChatPipeline.RunToolLoopAsync(Req(), [],
            NewExecutor(), providers, CancellationToken.None,
            new ChatPipeline.ToolLoopOptions(callbacks, UserId: "u1"));

        Assert.That(ModelOf(bodies[0]), Is.EqualTo("leader-x"));
    }

    // RF-005: o contexto da seam carrega round, leaf atual e boundary.
    [Test]
    public async Task Seam_ContextoCarregaRoundLeafEBoundary()
    {
        var bodies = new List<string>();
        ChatPipeline.RoutingSeamContext? seen = null;
        var providers = await NewProvidersAsync(new QueueHandler(bodies,
            Sse("ok")));
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnRoutingSeamAsync: (ctx, _) =>
            {
                seen = ctx;
                return Task.FromResult<ChatPipeline.RoutingSeamDecision?>(null);
            });

        await ChatPipeline.RunToolLoopAsync(Req(), [],
            NewExecutor(), providers, CancellationToken.None,
            new ChatPipeline.ToolLoopOptions(callbacks, UserId: "u1"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(seen, Is.Not.Null);
            Assert.That(seen!.CurrentModel, Is.EqualTo("leader-x"));
            Assert.That(seen.Boundary, Is.EqualTo(FusionRoutingBoundaries.RoundBoundary));
        }
    }

    // RF-005: cancelamento antes da mutação — a decisão calculada não é
    // aplicada e o loop aborta sem trocar o leaf.
    [Test]
    public async Task Seam_CancelamentoAntesDaMutacao_NaoAplica()
    {
        var bodies = new List<string>();
        using var cts = new CancellationTokenSource();
        var providers = await NewProvidersAsync(new QueueHandler(bodies,
            Sse("ok")));
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnRoutingSeamAsync: (_, _) =>
            {
                // ReSharper disable once AccessToDisposedClosure — o callback só executa
                // dentro do await do pipeline, sempre antes do dispose ao fim do teste.
                cts.Cancel();
                return Task.FromResult<ChatPipeline.RoutingSeamDecision?>(
                    new ChatPipeline.RoutingSeamDecision("sidekick-x"));
            });

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await ChatPipeline.RunToolLoopAsync(Req(), [],
                NewExecutor(), providers, cts.Token,
                new ChatPipeline.ToolLoopOptions(callbacks, UserId: "u1")));
        Assert.That(bodies, Is.Empty,
            "nenhuma chamada ao provider saiu — a mutação foi abortada antes");
    }

    // RF-005: sem callback de seam o loop roda exatamente como antes.
    [Test]
    public async Task Seam_Ausente_ComportamentoLegado()
    {
        var bodies = new List<string>();
        var providers = await NewProvidersAsync(new QueueHandler(bodies,
            Sse("ok")));

        var outcome = await ChatPipeline.RunToolLoopAsync(Req(), [],
            NewExecutor(), providers, CancellationToken.None,
            new ChatPipeline.ToolLoopOptions(
                new ChatPipeline.ToolLoopCallbacks(), UserId: "u1"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ModelOf(bodies[0]), Is.EqualTo("leader-x"));
            Assert.That(outcome, Is.Not.Null);
        }
    }

    // RF-006: a troca de leaf injeta nota estrutural curta na conversa —
    // o histórico não é reescrito e o modelo novo vê a transição como fato
    // da run.
    [Test]
    public async Task Seam_Troca_InjetaNotaEstruturalDeLeaf()
    {
        var bodies = new List<string>();
        var providers = await NewProvidersAsync(new QueueHandler(bodies,
            Sse("resposta final")));
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnRoutingSeamAsync: (_, _) =>
                Task.FromResult<ChatPipeline.RoutingSeamDecision?>(
                    new ChatPipeline.RoutingSeamDecision("sidekick-x")));

        await ChatPipeline.RunToolLoopAsync(Req(), [],
            NewExecutor(), providers, CancellationToken.None,
            new ChatPipeline.ToolLoopOptions(callbacks, UserId: "u1",
                Log: NullLogger.Instance));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bodies[0], Does.Contain("[fusion_router]"));
            Assert.That(bodies[0], Does.Contain("sidekick-x"));
            Assert.That(bodies[0], Does.Contain("leader-x"),
                "a nota registra a transição a partir do leaf anterior");
        }
    }

    // RF-006: o contexto da seam carrega a presença de journal de tools —
    // insumo da validação de compatibilidade antes da troca.
    [Test]
    public async Task Seam_ComJournalDeTools_ContextoSinalizaJournal()
    {
        var bodies = new List<string>();
        var flags = new List<bool>();
        var providers = await NewProvidersAsync(new QueueHandler(bodies,
            Sse("resposta final")));
        var callbacks = new ChatPipeline.ToolLoopCallbacks(
            OnRoutingSeamAsync: (ctx, _) =>
            {
                flags.Add(ctx.HasToolJournal);
                return Task.FromResult<ChatPipeline.RoutingSeamDecision?>(null);
            });

        var requestComJournal = new ChatCompletionRequest(
            "leader-x",
            [new ChatCompletionMessage("assistant", "",
                ToolCallsJson: "[{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"t\",\"arguments\":\"{}\"}}]")],
            Stream: true, Connection: "openai");

        await ChatPipeline.RunToolLoopAsync(requestComJournal, [],
            NewExecutor(), providers, CancellationToken.None,
            new ChatPipeline.ToolLoopOptions(callbacks, UserId: "u1",
                Log: NullLogger.Instance));

        Assert.That(flags, Is.Not.Empty);
        Assert.That(flags[0], Is.True,
            "journal pré-existente de tool calls é sinalizado na seam");
    }
}
