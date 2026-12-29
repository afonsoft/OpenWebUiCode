using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Application.Interfaces;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;
using OpenWebUI.Infrastructure.Services.Gateway;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Entrega da resposta final à plataforma
/// (SPEC-20261023-messaging-gateway E/RF-004): run completada num chat de
/// sessão envia o texto final; falha vira aviso; deliveries out auditadas;
/// chat sem sessão é ignorado; segredo ausente marca delivery failed.
/// </summary>
[TestFixture]
public class GatewayReplyTests
{
    private string _root = null!;
    private string _dbPath = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Join(Path.GetTempPath(), $"owui-gwreply-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _dbPath = Path.Join(_root, "test.db");
        using var db = NewDb();
        db.Database.EnsureCreated();
        db.Users.Add(new User
        {
            Id = "u1", Name = "U", Email = "u@t.local", Role = "user",
        });
        db.Chats.Add(new Chat
        {
            Id = "chat1", UserId = "u1", Title = "gateway:telegram:ana",
            CreatedAt = 1, UpdatedAt = 1,
        });
        db.SaveChanges();
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);

    /// <summary>Monta o notifier com adapter espião e segredo opcional no cofre.</summary>
    private async Task<(GatewayReplyService Svc, SpyAdapter Spy, AppDbContext Db)>
        BuildAsync(bool withSecret = true, bool withSession = true, string platform = GatewayPlatforms.Telegram)
    {
        var db = NewDb();
        var config = new ConfigService(db, TestCache.Create());
        var secrets = new UserSecretsService(config, new TestSecretProtector());
        var spy = new SpyAdapter(platform);
        var pairing = new GatewayPairingService(db, config);
        var publicUrl = new GatewayPublicUrlResolver(
            new ConfigurationBuilder().Build());
        var audit = new SecretAccessAuditService(db);
        var serverSecrets = new ServerSecretResolver(secrets, audit);
        var inbound = new GatewayInboundService(
            db, [spy], pairing, serverSecrets, config, new NullDispatcher(), publicUrl);
        var svc = new GatewayReplyService(
            db, [spy], inbound, NullLogger<GatewayReplyService>.Instance);

        db.GatewayChannels.Add(new GatewayChannel
        {
            Id = "ch1", OwnerUserId = "u1",
            Platform = platform,
            SecretRef = "GATEWAY_BOT_X", WebhookSecret = "s",
        });
        db.GatewayPeers.Add(new GatewayPeer
        {
            Id = "p1", ChannelId = "ch1", ExternalChatId = "555",
            ExternalUserId = "777", PairedUserId = "u1", PairedAt = 1,
        });
        if (withSession)
        {
            db.GatewaySessions.Add(new GatewaySession
            {
                PeerId = "p1", ChatId = "chat1", CreatedAt = 1,
            });
        }
        await db.SaveChangesAsync();
        if (withSecret)
        {
            await secrets.SetUserAsync("u1", "GATEWAY_BOT_X", "123:abc",
                [UserSecretsService.ServerScope], default);
        }
        return (svc, spy, db);
    }

    private static ChatRunFinished Run(
        string status = ChatRunStatus.Completed,
        string chatId = "chat1", string? content = "resposta final",
        string? error = null) =>
        new("r1", chatId, "u1", "m1", status, error, content);

    [Test]
    public async Task RunCompleted_Envia_Texto_E_Audita_Ok()
    {
        var (svc, spy, db) = await BuildAsync();
        await svc.RunCompletedAsync(Run(), CancellationToken.None);

        Assert.That(spy.Sent, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(spy.Sent[0].Text, Is.EqualTo("resposta final"));
            Assert.That(await db.GatewayDeliveries.AnyAsync(
                d => d.Direction == "out" && d.Status == "ok" && d.RunId == "r1"),
                Is.True);
        }
    }

    [Test]
    public async Task RunCompleted_Sem_Sessao_NoOp()
    {
        var (svc, spy, db) = await BuildAsync(withSession: false);
        await svc.RunCompletedAsync(Run(chatId: "chat1"), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(spy.Sent, Is.Empty);
            Assert.That(await db.GatewayDeliveries.CountAsync(), Is.Zero);
        }
    }

    [Test]
    public async Task RunFailed_Envia_Aviso_Generico_Sem_Internais()
    {
        var (svc, spy, _) = await BuildAsync();
        await svc.RunCompletedAsync(Run(
            status: ChatRunStatus.Failed, content: null,
            error: "provider down em /srv/prod"), default);
        Assert.That(spy.Sent, Has.Count.EqualTo(1));
        Assert.That(spy.Sent[0].Text, Does.Contain("failed"));
        Assert.That(spy.Sent[0].Text, Does.Not.Contain("provider down"));
    }

    [Test]
    public async Task Peer_Bloqueado_Nao_Recebe_Reply()
    {
        var (svc, spy, db) = await BuildAsync();
        var peer = await db.GatewayPeers.FirstAsync(p => p.Id == "p1");
        peer.Blocked = true;
        await db.SaveChangesAsync();

        await svc.RunCompletedAsync(Run(), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(spy.Sent, Is.Empty);
            Assert.That(await db.GatewayDeliveries.AnyAsync(
                d => d.Direction == "out" && d.Status == "skipped"), Is.True);
        }
    }

    [Test]
    public async Task Canal_Desabilitado_Nao_Entrega()
    {
        var (svc, spy, db) = await BuildAsync();
        var channel = await db.GatewayChannels.FirstAsync(c => c.Id == "ch1");
        channel.Enabled = false;
        await db.SaveChangesAsync();

        await svc.RunCompletedAsync(Run(), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(spy.Sent, Is.Empty);
            Assert.That(await db.GatewayDeliveries.AnyAsync(
                d => d.Direction == "out" && d.Status == "skipped"), Is.True);
        }
    }

    [Test]
    public async Task Peer_Inexistente_NoOp()
    {
        var (svc, spy, db) = await BuildAsync();
        // Sessão apontando para peer que não existe.
        db.GatewaySessions.Add(new GatewaySession
        {
            PeerId = "peer-ghost", ChatId = "chat-ghost", CreatedAt = 1,
        });
        await db.SaveChangesAsync();

        await svc.RunCompletedAsync(Run(chatId: "chat-ghost"), default);
        Assert.That(spy.Sent, Is.Empty);
    }

    [Test]
    public async Task Canal_Inexistente_NoOp()
    {
        var (svc, spy, db) = await BuildAsync();
        db.GatewayPeers.Add(new GatewayPeer
        {
            Id = "p-orphan", ChannelId = "ch-nao-existe",
            ExternalChatId = "1", ExternalUserId = "2",
            PairedUserId = "u1", CreatedAt = 1,
        });
        db.GatewaySessions.Add(new GatewaySession
        {
            PeerId = "p-orphan", ChatId = "chat-orphan", CreatedAt = 1,
        });
        await db.SaveChangesAsync();

        await svc.RunCompletedAsync(Run(chatId: "chat-orphan"), default);
        Assert.That(spy.Sent, Is.Empty);
    }

    [Test]
    public async Task Plataforma_Sem_Adapter_NoOp()
    {
        var (svc, spy, db) = await BuildAsync();
        db.GatewayChannels.Add(new GatewayChannel
        {
            Id = "ch-slack", OwnerUserId = "u1", Platform = "slack",
        });
        db.GatewayPeers.Add(new GatewayPeer
        {
            Id = "p-slack", ChannelId = "ch-slack",
            ExternalChatId = "1", ExternalUserId = "2",
            PairedUserId = "u1", CreatedAt = 1,
        });
        db.GatewaySessions.Add(new GatewaySession
        {
            PeerId = "p-slack", ChatId = "chat-slack", CreatedAt = 1,
        });
        await db.SaveChangesAsync();

        await svc.RunCompletedAsync(Run(chatId: "chat-slack"), default);
        Assert.That(spy.Sent, Is.Empty);
    }

    [Test]
    public async Task Sem_PartialContent_Usa_Ultimo_Assistente()
    {
        var (svc, spy, db) = await BuildAsync();
        db.GatewayPeers.Add(new GatewayPeer
        {
            Id = "p2", ChannelId = "ch1", ExternalChatId = "556",
            ExternalUserId = "778", PairedUserId = "u1",
            PairedAt = 1, CreatedAt = 1,
        });
        db.GatewaySessions.Add(new GatewaySession
        {
            PeerId = "p2", ChatId = "chat-pc", CreatedAt = 1,
        });
        db.Chats.Add(new Chat
        {
            Id = "chat-pc", UserId = "u1", Title = "gw",
            CreatedAt = 1, UpdatedAt = 1,
        });
        db.ChatMessages.Add(new ChatMessage
        {
            ChatId = "chat-pc", Role = "assistant",
            Content = "resposta do histórico", Position = 1, Timestamp = 1,
        });
        await db.SaveChangesAsync();

        // PartialContent null → fallback para a última msg assistant.
        await svc.RunCompletedAsync(Run(chatId: "chat-pc", content: null),
            default);
        Assert.That(spy.Sent, Has.Count.EqualTo(1));
        Assert.That(spy.Sent[0].Text, Is.EqualTo("resposta do histórico"));
    }


    /// <summary>Regressão: run iniciada na web não é publicada em canal Slack compartilhado.</summary>
    [Test]
    public async Task Slack_Run_Sem_MetaJson_Nao_Publica_No_Canal()
    {
        var (svc, spy, db) = await BuildAsync(platform: GatewayPlatforms.Slack);
        db.ChatRuns.Add(new ChatRun
        {
            Id = "r1",
            ChatId = "chat1",
            UserId = "u1",
            Model = "m1",
            Status = ChatRunStatus.Completed,
            MetaJson = null,
            CreatedAt = 1,
        });
        await db.SaveChangesAsync();

        await svc.RunCompletedAsync(Run(), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(spy.Sent, Is.Empty);
            Assert.That(await db.GatewayDeliveries.AnyAsync(
                d => d.Direction == "out" && d.Status == "skipped"), Is.True);
        }
    }

    /// <summary>Covers RF-007: MetaJson.gateway direciona reply para a thread Slack original.</summary>
    [Test]
    public async Task RunCompleted_MetaJson_Usa_ExternalChat_E_Thread()
    {
        var (svc, spy, db) = await BuildAsync();
        db.ChatRuns.Add(new ChatRun
        {
            Id = "r1", ChatId = "chat1", UserId = "u1", Model = "m1",
            MetaJson = """{"gateway":{"platform":"slack","externalChatId":"C1","threadId":"1700.1","messageId":"1700.2"}}""",
            CreatedAt = 1,
        });
        await db.SaveChangesAsync();

        await svc.RunCompletedAsync(Run(), CancellationToken.None);

        Assert.That(spy.Sent, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(spy.Sent[0].Target.ExternalChatId, Is.EqualTo("C1"));
            Assert.That(spy.Sent[0].Target.ThreadId, Is.EqualTo("1700.1"));
        }
    }

    /// <summary>Covers RF-005: MetaJson.gateway preserva serviceUrl no reply target Teams.</summary>
    [Test]
    public async Task RunCompleted_MetaJson_Usa_ServiceUrl_Teams()
    {
        var (svc, spy, db) = await BuildAsync();
        db.ChatRuns.Add(new ChatRun
        {
            Id = "r1", ChatId = "chat1", UserId = "u1", Model = "m1",
            MetaJson = """{"gateway":{"platform":"teams","externalChatId":"19:channel","threadId":"act-1","serviceUrl":"https://smba.trafficmanager.net/amer/"}}""",
            CreatedAt = 1,
        });
        await db.SaveChangesAsync();

        await svc.RunCompletedAsync(Run(), CancellationToken.None);

        Assert.That(spy.Sent, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(spy.Sent[0].Target.ExternalChatId, Is.EqualTo("19:channel"));
            Assert.That(spy.Sent[0].Target.ThreadId, Is.EqualTo("act-1"));
            Assert.That(spy.Sent[0].Target.ServiceUrl,
                Is.EqualTo("https://smba.trafficmanager.net/amer/"));
        }
    }

    [Test]
    public async Task Texto_Vazio_Nao_Envia()
    {
        var (svc, spy, _) = await BuildAsync();
        await svc.RunCompletedAsync(Run(content: null), CancellationToken.None);
        Assert.That(spy.Sent, Is.Empty);
    }

    [Test]
    public async Task Sem_Secret_Marca_Delivery_Failed()
    {
        var (svc, spy, db) = await BuildAsync(withSecret: false);
        await svc.RunCompletedAsync(Run(), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(spy.Sent, Is.Empty);
            Assert.That(await db.GatewayDeliveries.AnyAsync(
                d => d.Direction == "out" && d.Status == "failed"), Is.True);
        }
    }

    [Test]
    public async Task RunCompleted_ComServerOnly_UsaBrokerEAuditaResolucaoSemValor()
    {
        var (svc, spy, db) = await BuildAsync();

        await svc.RunCompletedAsync(Run(), CancellationToken.None);

        Assert.That(spy.Sent, Has.Count.EqualTo(1));
        var audit = await db.SecretAccessAudits.SingleAsync(a =>
            a.Action == "server-resolve" && a.SecretRef == "GATEWAY_BOT_X");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(audit.Consumer, Is.EqualTo(ServerSecretConsumers.Gateway));
            Assert.That(audit.Result, Is.EqualTo("resolved"));
        }
    }

    [Test]
    public async Task Envio_Falho_Vira_Delivery_Failed_Sem_Excecao()
    {
        var (svc, spy, db) = await BuildAsync();
        spy.FailWith = "telegram 500: down";
        await svc.RunCompletedAsync(Run(), CancellationToken.None);
        Assert.That(await db.GatewayDeliveries.AnyAsync(
            d => d.Direction == "out" && d.Status == "failed"
                && d.Error != null && d.Error.Contains("telegram")), Is.True);
    }

    private sealed class SpyAdapter(string platform) : IGatewayAdapter
    {
        public List<(GatewayReplyTarget Target, string Text)> Sent = [];
        public string? FailWith;

        public string Platform => platform;
        public string SignatureHeader => "X-Telegram-Bot-Api-Secret-Token";
        public string? TimestampHeader => null;

        public Task<bool> VerifySignatureAsync(
            GatewayChannel channel, string? signatureValue, string? timestampValue,
            string? verificationSecret, string rawBody) =>
            Task.FromResult(signatureValue == channel.WebhookSecret);

        public string? ParseUrlVerificationChallenge(string rawBody) => null;

        public GatewayInboundMessage? ParseInbound(string rawBody) => null;

        public Task<GatewaySendResult> SendReplyAsync(
            GatewayChannel channel, GatewayReplyTarget target, string text,
            string botToken, CancellationToken ct)
        {
            if (FailWith is not null)
            {
                return Task.FromResult(new GatewaySendResult(false, FailWith));
            }
            Sent.Add((target, text));
            return Task.FromResult(new GatewaySendResult(true, null));
        }
    }

    private sealed class NullDispatcher : IChatRunDispatcher
    {
        public bool Enqueue(string runId) { return true; }
    }
}
