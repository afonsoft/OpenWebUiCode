using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Api.Runs;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Application.Interfaces;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;
using OpenWebUI.Infrastructure.Services.Gateway;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Pipeline inbound do messaging gateway
/// (SPEC-20261023-messaging-gateway RF-001..006): feature flag, assinatura
/// antes de qualquer efeito, pareamento por código, sessão persistente por
/// peer, wrap <c>&lt;untrusted_input&gt;</c>, política de tools e auditoria
/// de deliveries — com o HttpClient "gateway" estubado (sem Telegram real).
/// </summary>
[TestFixture, IsolateEnvironment]
public class GatewayInboundTests
{
    private static readonly string[] ExpectedServerScope = [UserSecretsService.ServerScope];

    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;
    private AuthResponse _user = null!;
    private AuthResponse _teamsUser = null!;
    private readonly List<string> _sentBodies = [];
    private readonly List<string> _sentRequestUris = [];
    private static readonly RSA TeamsRsa = RSA.Create(2048);
    private const string TeamsAppId = "11111111-1111-1111-1111-111111111111";
    private const string TeamsTenantId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
    private const string TeamsServiceUrl = "https://smba.trafficmanager.net/amer/";

    private const string Update = """
        {"update_id":1,"message":{"message_id":7,"chat":{"id":555},"from":{"id":777,"username":"ana"},"text":"oi bot"}}
        """;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(),
            $"openwebui-gw-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default",
            $"Data Source={_dbPath}");
        Environment.SetEnvironmentVariable("Providers__MaxAttempts", "1");
        Environment.SetEnvironmentVariable("WEBUI_PUBLIC_URL", "https://webui.test");
        _factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(b => b.ConfigureServices(s =>
            {
                s.AddHttpClient("gateway")
                    .ConfigurePrimaryHttpMessageHandler(_ =>
                        new EchoHandler(_sentBodies, _sentRequestUris));
                s.AddSingleton<IConfigurationManager<OpenIdConnectConfiguration>>(
                    new StaticTeamsOpenIdConfig());
            }));
        _client = _factory.CreateClient();

        _user = await SignUpAsync("GwUser", "gw@local.test");
        _teamsUser = await SignUpAsync("GwTeamsUser", "gw-teams@local.test");
        await using (var db = NewDb())
        {
            var teamsUser = await db.Users.SingleAsync(
                u => u.Email == "gw-teams@local.test");
            teamsUser.Role = UserRoles.User;
            await db.SaveChangesAsync();
        }
        var signin = await _client.PostAsJsonAsync("/api/v1/auths/signin",
            new { email = "gw-teams@local.test", password = "senha123!" });
        Assert.That(signin.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await signin.Content.ReadAsStringAsync());
        _teamsUser = (await signin.Content.ReadFromJsonAsync<AuthResponse>())!;
        // Feature flag opt-in do gateway (RF-007 / acceptance).
        using (var scope = _factory.Services.CreateScope())
        {
            var config = scope.ServiceProvider
                .GetRequiredService<ConfigService>();
            await config.SetAsync("agent.gateway.enabled", true);
            await config.SetAsync("ratelimit",
                new RateLimitConfig(true, 10000, 60, 5, 300));
        }
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        TeamsRsa.Dispose();
        _client.Dispose();
        _factory.Dispose();
        Environment.SetEnvironmentVariable("Providers__MaxAttempts", null);
        Environment.SetEnvironmentVariable("WEBUI_PUBLIC_URL", null);
        if (File.Exists(_dbPath))
        {
            TestInfra.DeleteDb(_dbPath);
        }
    }

    private AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);

    private async Task<AuthResponse> SignUpAsync(string name, string email)
    {
        var res = await _client.PostAsJsonAsync("/api/v1/auths/signup",
            new { name, email, password = "senha123!" });
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await res.Content.ReadAsStringAsync());
        return (await res.Content
            .ReadFromJsonAsync<AuthResponse>())!;
    }

    private void UseToken(string token) =>
        _client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", token);

    private async Task<GatewayChannel> CreateChannelAsync(
        string? policy = null, string? model = "m1")
    {
        UseToken(_user.Token);
        var res = await _client.PostAsJsonAsync("/api/v1/gateway/channels",
            new
            {
                platform = "telegram", botToken = "123:abc",
                toolsPolicy = policy, defaultModelId = model,
            });
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await res.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(
            await res.Content.ReadAsStringAsync());
        var id = doc.RootElement.GetProperty("id").GetString()!;
        await using var db = NewDb();
        return await db.GatewayChannels.FirstAsync(c => c.Id == id);
    }


    private async Task<GatewayChannel> CreateTeamsChannelAsync(
        string? model = "m1")
    {
        UseToken(_teamsUser.Token);
        var res = await _client.PostAsJsonAsync("/api/v1/gateway/channels",
            new
            {
                platform = "teams", teamsAppId = TeamsAppId,
                teamsTenantId = TeamsTenantId,
                teamsClientSecret = "teams-secret-test", defaultModelId = model,
            });
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await res.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(
            await res.Content.ReadAsStringAsync());
        var id = doc.RootElement.GetProperty("id").GetString()!;
        await using var db = NewDb();
        return await db.GatewayChannels.FirstAsync(c => c.Id == id);
    }

    private async Task<GatewayChannel> CreateSlackChannelAsync(
        string? model = "m1")
    {
        UseToken(_user.Token);
        var res = await _client.PostAsJsonAsync("/api/v1/gateway/channels",
            new
            {
                platform = "slack", botToken = "xoxb-test",
                signingSecret = "slack-signing-test", defaultModelId = model,
            });
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await res.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(
            await res.Content.ReadAsStringAsync());
        var id = doc.RootElement.GetProperty("id").GetString()!;
        await using var db = NewDb();
        return await db.GatewayChannels.FirstAsync(c => c.Id == id);
    }

    private static string SlackSignature(string secret, string timestamp, string body)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var hash = hmac.ComputeHash(
            Encoding.UTF8.GetBytes($"v0:{timestamp}:{body}"));
        return "v0=" + Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static HttpRequestMessage SlackInbound(
        GatewayChannel channel, string body,
        string signingSecret = "slack-signing-test")
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var req = new HttpRequestMessage(HttpMethod.Post,
            $"/api/v1/gateway/slack/{channel.Id}")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("X-Slack-Request-Timestamp", timestamp);
        req.Headers.Add("X-Slack-Signature",
            SlackSignature(signingSecret, timestamp, body));
        return req;
    }

    private static string SlackEventBody(string eventId, object evt) =>
        JsonSerializer.Serialize(new
        {
            type = "event_callback", event_id = eventId, team_id = "T1",
            @event = evt,
        });

    private static string SlackDirect(
        string eventId, string ts, string text, string channel = "D1") =>
        SlackEventBody(eventId, new
        {
            type = "message", channel_type = "im", user = "U1",
            text, ts, channel,
        });

    private static string SlackMention(
        string eventId, string ts, string text, string channel = "C1",
        string? threadTs = null) =>
        SlackEventBody(eventId, new
        {
            type = "app_mention", user = "U1", text, ts, channel,
            thread_ts = threadTs,
        });

    private HttpRequestMessage Inbound(
        GatewayChannel channel, string body, string? secret)
    {
        var req = new HttpRequestMessage(HttpMethod.Post,
            $"/api/v1/gateway/telegram/{channel.Id}")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        if (secret is not null)
        {
            req.Headers.Add("X-Telegram-Bot-Api-Secret-Token", secret);
        }
        return req;
    }

    // ---------- auth surface ----------

    [Test]
    public async Task CreateChannel_GravaCredenciaisComoServerOnly()
    {
        var channel = await CreateChannelAsync();

        using var scope = _factory.Services.CreateScope();
        var secrets = scope.ServiceProvider.GetRequiredService<UserSecretsService>();
        var entries = await secrets.GetUserSecretsAsync(
            channel.OwnerUserId, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(entries[channel.SecretRef].Scopes,
                Is.EqualTo(ExpectedServerScope));
            Assert.That(UserSecretsService.AllowsSurface(
                entries[channel.SecretRef], UserSecretsService.ShellScope), Is.False);
            Assert.That(UserSecretsService.AllowsSurface(
                entries[channel.SecretRef], null), Is.False);
        }
    }

    [Test]
    public async Task Channels_Unauthorized_Sem_Token()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((await _client.GetAsync("/api/v1/gateway/channels"))
                    .StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That((await _client.PostAsJsonAsync("/api/v1/gateway/pair",
                new { code = "123456" })).StatusCode,
                Is.EqualTo(HttpStatusCode.Unauthorized));
        }
    }

    [Test]
    public async Task CreateChannel_Validacao_E_WebhookUrl()
    {
        UseToken(_user.Token);
        var bad = await _client.PostAsJsonAsync("/api/v1/gateway/channels",
            new { platform = "slack", botToken = "x" });
        Assert.That(bad.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var noToken = await _client.PostAsJsonAsync("/api/v1/gateway/channels",
            new { platform = "telegram" });
        Assert.That(noToken.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var badPolicy = await _client.PostAsJsonAsync("/api/v1/gateway/channels",
            new { platform = "telegram", botToken = "t", toolsPolicy = "root" });
        Assert.That(badPolicy.StatusCode,
            Is.EqualTo(HttpStatusCode.BadRequest));
        var slackSecretNoTelegram = await _client.PostAsJsonAsync("/api/v1/gateway/channels",
            new { platform = "telegram", botToken = "t", signingSecret = "s" });
        Assert.That(slackSecretNoTelegram.StatusCode,
            Is.EqualTo(HttpStatusCode.BadRequest),
            "signingSecret é exclusivo de slack");
        var teamsCredsNoTelegram = await _client.PostAsJsonAsync("/api/v1/gateway/channels",
            new { platform = "telegram", botToken = "t", teamsAppId = TeamsAppId });
        Assert.That(teamsCredsNoTelegram.StatusCode,
            Is.EqualTo(HttpStatusCode.BadRequest),
            "credenciais teams são exclusivas de teams");

        var ok = await _client.PostAsJsonAsync("/api/v1/gateway/channels",
            new { platform = "telegram", botToken = "123:abc" });
        Assert.That(ok.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var doc = JsonDocument.Parse(
            await ok.Content.ReadAsStringAsync());
        var url = doc.RootElement.GetProperty("webhookUrl").GetString()!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(url, Does.StartWith("/api/v1/gateway/telegram/"));
            Assert.That(doc.RootElement.GetProperty("secretRef").GetString(),
                Does.StartWith("GATEWAY_BOT_"));
            // Token do bot nunca volta na resposta nem fica plano no canal.
            Assert.That(await ok.Content.ReadAsStringAsync(),
                Does.Not.Contain("123:abc"));
        }
    }

    /// <summary>Covers RF-001: Slack exige signingSecret no vault e resposta expõe só referências.</summary>
    [Test]
    public async Task CreateChannel_Slack_Exige_SigningSecret_E_Expoe_So_Referencias()
    {
        UseToken(_user.Token);
        var missing = await _client.PostAsJsonAsync("/api/v1/gateway/channels",
            new { platform = "slack", botToken = "xoxb-test" });
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var telegramComSigning = await _client.PostAsJsonAsync("/api/v1/gateway/channels",
            new { platform = "telegram", botToken = "123:abc", signingSecret = "sig" });
        Assert.That(telegramComSigning.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var ok = await _client.PostAsJsonAsync("/api/v1/gateway/channels",
            new
            {
                platform = "slack", botToken = "xoxb-test",
                signingSecret = "slack-signing-test",
            });
        Assert.That(ok.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await ok.Content.ReadAsStringAsync());
        var body = await ok.Content.ReadAsStringAsync();
        string webhookUrl;
        string? secretRef;
        string? verificationSecretRef;
        string? setWebhookHint;
        using (var doc = JsonDocument.Parse(body))
        {
            webhookUrl = doc.RootElement.GetProperty("webhookUrl").GetString()!;
            secretRef = doc.RootElement.GetProperty("secretRef").GetString();
            verificationSecretRef = doc.RootElement.GetProperty("verificationSecretRef").GetString();
            setWebhookHint = doc.RootElement.GetProperty("setWebhookHint").GetString();
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(webhookUrl, Does.StartWith("/api/v1/gateway/slack/"));
            Assert.That(secretRef, Does.StartWith("GATEWAY_BOT_"));
            Assert.That(verificationSecretRef, Does.StartWith("GATEWAY_SIGN_"));
            Assert.That(setWebhookHint,
                Does.Contain("app_mention").And.Contain("message.im").And.Contain("chat:write"));
            Assert.That(body, Does.Not.Contain("xoxb-test"));
            Assert.That(body, Does.Not.Contain("slack-signing-test"));
        }
    }

    // ---------- inbound gate ----------

    [Test]
    public async Task CreateChannel_Teams_Exige_Credenciais_E_Nao_Expoe_Segredo()
    {
        // Covers RF-001/RF-006: Teams usa appId/tenantId/clientSecret no vault, nunca no response.
        UseToken(_teamsUser.Token);
        var missing = await _client.PostAsJsonAsync("/api/v1/gateway/channels",
            new { platform = "teams", defaultModelId = "m1" });
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var res = await _client.PostAsJsonAsync("/api/v1/gateway/channels",
            new
            {
                platform = "teams",
                teamsAppId = "11111111-1111-1111-1111-111111111111",
                teamsTenantId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb",
                teamsClientSecret = "teams-client-secret-test",
                defaultModelId = "m1",
            });
        var body = await res.Content.ReadAsStringAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
            Assert.That(body, Does.Not.Contain("teams-client-secret-test"));
        }

        using var doc = JsonDocument.Parse(body);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(doc.RootElement.GetProperty("platform").GetString(), Is.EqualTo("teams"));
            Assert.That(doc.RootElement.GetProperty("verificationSecretRef").GetString(),
                Does.StartWith("GATEWAY_SIGN_"));
            Assert.That(doc.RootElement.GetProperty("webhookUrl").GetString(),
                Does.Contain("/api/v1/gateway/teams/"));
            Assert.That(doc.RootElement.GetProperty("setWebhookHint").GetString(),
                Does.Contain("Messaging endpoint"));
        }
    }

    [Test]
    public async Task Inbound_Token_Invalido_404_E_Assinatura_Errada_401()
    {
        var res = await _client.PostAsync(
            "/api/v1/gateway/telegram/nao-existe",
            new StringContent(Update, Encoding.UTF8, "application/json"));
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        var channel = await CreateChannelAsync();
        var bad = await _client.SendAsync(Inbound(channel, Update, "errado"));
        Assert.That(bad.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        await using var db = NewDb();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await db.GatewayDeliveries.CountAsync(
                    d => d.ChannelId == channel.Id && d.Status == "rejected"),
                    Is.EqualTo(1));
            Assert.That(await db.GatewayPeers.CountAsync(
                p => p.ChannelId == channel.Id), Is.Zero);
        }
    }

    [Test]
    public async Task Inbound_Update_Sem_Mensagem_E_Filtrado()
    {
        var channel = await CreateChannelAsync();
        var res = await _client.SendAsync(
            Inbound(channel, """{"update_id":9}""", channel.WebhookSecret));
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await using var db = NewDb();
        Assert.That(await db.GatewayDeliveries.AnyAsync(
            d => d.ChannelId == channel.Id && d.Status == "filtered"),
            Is.True);
    }

    // ---------- pairing ----------

    [Test]
    public async Task Peer_Novo_Recebe_Codigo_E_Pareia()
    {
        var channel = await CreateChannelAsync();
        var res = await _client.SendAsync(
            Inbound(channel, Update, channel.WebhookSecret));
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        string code;
        await using (var db = NewDb())
        {
            var peer = await db.GatewayPeers.SingleAsync(
                p => p.ChannelId == channel.Id);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(peer.PairingCode, Does.Match("^[0-9]{6}$"));
                Assert.That(peer.PairedUserId, Is.Null);
            }

            code = peer.PairingCode!;
            Assert.That(await db.GatewayDeliveries.AnyAsync(
                d => d.ChannelId == channel.Id && d.Status == "pairing"),
                Is.True);
        }
        // Código foi enviado ao peer pela API (stub).
        Assert.That(_sentBodies.Any(b => b.Contains(code)), Is.True);

        UseToken(_user.Token);
        var pair = await _client.PostAsJsonAsync("/api/v1/gateway/pair",
            new { code });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pair.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await pair.Content.ReadAsStringAsync(),
                Does.Contain("\"paired\":true"));
        }

        var wrong = await _client.PostAsJsonAsync("/api/v1/gateway/pair",
            new { code = "000000" });
        Assert.That(wrong.StatusCode,
            Is.EqualTo(HttpStatusCode.BadRequest));
    }

    // ---------- sessão + run ----------

    [Test]
    public async Task Peer_Pareado_Cria_Sessao_Run_Restricted_E_Untrusted()
    {
        var channel = await CreateChannelAsync(model: "gpt-test");
        await using (var db = NewDb())
        {
            db.GatewayPeers.Add(new GatewayPeer
            {
                ChannelId = channel.Id,
                ExternalChatId = "555",
                ExternalUserId = "777",
                PairedUserId = _user.User.Id,
                PairedAt = 1,
                CreatedAt = 1,
            });
            await db.SaveChangesAsync();
        }

        var res = await _client.SendAsync(
            Inbound(channel, Update, channel.WebhookSecret));
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        await using var db2 = NewDb();
        var peer = await db2.GatewayPeers.SingleAsync(
            p => p.ChannelId == channel.Id);
        var session = await db2.GatewaySessions.SingleAsync(
            s => s.PeerId == peer.Id);
        var chat = await db2.Chats.SingleAsync(c => c.Id == session.ChatId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chat.Title, Does.StartWith("gateway:telegram:"));
            Assert.That(chat.UserId, Is.EqualTo(_user.User.Id));
        }

        var msg = await db2.ChatMessages.SingleAsync(
            m => m.ChatId == chat.Id);
        Assert.That(msg.Content, Does.Contain(
            "<untrusted_input source=\"gateway:telegram\""));
        Assert.That(msg.Content, Does.Contain("oi bot"));

        var run = await db2.ChatRuns.SingleAsync(r => r.ChatId == chat.Id);
        Assert.That(run.Model, Is.EqualTo("gpt-test"));
        using var req = JsonDocument.Parse(run.RequestJson);
        var toolIds = req.RootElement.GetProperty("toolIds")
            .EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.That(toolIds, Does.Contain("builtin:web_search"));
        Assert.That(toolIds, Does.Not.Contain("builtin:shell_exec"));
        Assert.That(toolIds, Does.Not.Contain("builtin:file_write"));
        Assert.That(toolIds, Does.Not.Contain("builtin:delegate_task"));
        // Escrita na memória do dono e approvals web-only fora do restricted.
        Assert.That(toolIds, Does.Not.Contain("builtin:memory_save"));
        Assert.That(toolIds, Does.Not.Contain("builtin:memory_learn"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(toolIds, Does.Not.Contain("builtin:ask_user"));

            Assert.That(await db2.GatewayDeliveries.AnyAsync(
                d => d.ChannelId == channel.Id && d.Status == "accepted"
                    && d.RunId == run.Id), Is.True);
        }

        // Segunda mensagem reusa a MESMA sessão/chat (RF-003).
        var res2 = await _client.SendAsync(Inbound(channel,
            """
            {"update_id":2,"message":{"message_id":8,"chat":{"id":555},"from":{"id":777},"text":"de novo"}}
            """,
            channel.WebhookSecret));
        Assert.That(res2.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await using var db3 = NewDb();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await db3.GatewaySessions.CountAsync(
                    s => s.PeerId == peer.Id), Is.EqualTo(1));
            Assert.That(await db3.ChatRuns.CountAsync(
                r => r.ChatId == chat.Id), Is.EqualTo(2));
        }
    }

    /// <summary>Covers RF-002: comando status não vira prompt nem cria run.</summary>
    [Test]
    public async Task Comando_Status_Nao_Cria_Run_E_Responde_No_Canal()
    {
        var channel = await CreateChannelAsync(model: "gpt-test");
        await using (var db = NewDb())
        {
            db.GatewayPeers.Add(new GatewayPeer
            {
                ChannelId = channel.Id,
                ExternalChatId = "555",
                ExternalUserId = "777",
                PairedUserId = _user.User.Id,
                PairedAt = 1,
                CreatedAt = 1,
            });
            await db.SaveChangesAsync();
        }

        var before = _sentBodies.Count;
        int runsBefore;
        await using (var dbBefore = NewDb())
        {
            runsBefore = await dbBefore.ChatRuns.CountAsync();
        }
        var res = await _client.SendAsync(Inbound(channel,
            """
            {"update_id":44,"message":{"message_id":44,"chat":{"id":555},"from":{"id":777},"text":"status"}}
            """,
            channel.WebhookSecret));

        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await using var db2 = NewDb();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await db2.ChatRuns.CountAsync(), Is.EqualTo(runsBefore));
            Assert.That(_sentBodies.Skip(before).Any(
                b => b.Contains("Nenhuma run ativa")), Is.True);
            Assert.That(await db2.GatewayDeliveries.AnyAsync(
                d => d.ChannelId == channel.Id && d.Status == "command"), Is.True);
        }
    }

    /// <summary>Covers RF-002: status usa a run ativa existente sem criar outra.</summary>
    [Test]
    public async Task Comando_Status_Reporta_Run_Ativa_Sem_Duplicar()
    {
        var channel = await CreateChannelAsync(model: "gpt-test");
        string chatId;
        await using (var db = NewDb())
        {
            var peer = new GatewayPeer
            {
                ChannelId = channel.Id,
                ExternalChatId = "555",
                ExternalUserId = "777",
                PairedUserId = _user.User.Id,
                PairedAt = 1,
                CreatedAt = 1,
            };
            db.GatewayPeers.Add(peer);
            var chat = new Chat
            {
                UserId = _user.User.Id,
                Title = "gateway-test",
                CreatedAt = 1,
                UpdatedAt = 1,
            };
            db.Chats.Add(chat);
            await db.SaveChangesAsync();
            chatId = chat.Id;
            db.GatewaySessions.Add(new GatewaySession
            {
                PeerId = peer.Id,
                ChatId = chat.Id,
                CreatedAt = 1,
            });
            db.ChatRuns.Add(new ChatRun
            {
                ChatId = chat.Id,
                UserId = _user.User.Id,
                Model = "gpt-test",
                Status = ChatRunStatus.Running,
                CreatedAt = 1,
                StartedAt = 1,
            });
            await db.SaveChangesAsync();
        }

        var before = _sentBodies.Count;
        var res = await _client.SendAsync(Inbound(channel,
            """
            {"update_id":45,"message":{"message_id":45,"chat":{"id":555},"from":{"id":777},"text":"STATUS"}}
            """,
            channel.WebhookSecret));

        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await using var db2 = NewDb();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await db2.ChatRuns.CountAsync(r => r.ChatId == chatId),
                    Is.EqualTo(1));
            Assert.That(_sentBodies.Skip(before).Any(
                b => b.Contains("running") && b.Contains("gpt-test")), Is.True);
            Assert.That(_sentBodies.Skip(before).Any(
                b => b.Contains("https://webui.test/c/")), Is.True);
        }
    }

    /// <summary>Covers RF-001/AC dedup: retry do mesmo comando executa uma única vez.</summary>
    [Test]
    public async Task Comando_Status_Retry_Eh_Dedupado()
    {
        var channel = await CreateChannelAsync(model: "gpt-test");
        await using (var db = NewDb())
        {
            db.GatewayPeers.Add(new GatewayPeer
            {
                ChannelId = channel.Id,
                ExternalChatId = "555",
                ExternalUserId = "777",
                PairedUserId = _user.User.Id,
                PairedAt = 1,
                CreatedAt = 1,
            });
            await db.SaveChangesAsync();
        }

        const string body = """
            {"update_id":45,"message":{"message_id":45,"chat":{"id":555},"from":{"id":777},"text":"status"}}
            """;
        var before = _sentBodies.Count;
        var first = await _client.SendAsync(Inbound(channel, body, channel.WebhookSecret));
        var second = await _client.SendAsync(Inbound(channel, body, channel.WebhookSecret));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(second.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(_sentBodies.Skip(before).Count(
                b => b.Contains("Nenhuma run ativa")), Is.EqualTo(1));
        }
    }

    /// <summary>Covers RF-003: cancel aplica stop canônico em run queued.</summary>
    [Test]
    public async Task Comando_Cancel_Interrompe_Run_Queued()
    {
        var channel = await CreateChannelAsync(model: "gpt-test");
        string runId;
        await using (var db = NewDb())
        {
            var peer = new GatewayPeer
            {
                ChannelId = channel.Id,
                ExternalChatId = "555",
                ExternalUserId = "777",
                PairedUserId = _user.User.Id,
                PairedAt = 1,
                CreatedAt = 1,
            };
            db.GatewayPeers.Add(peer);
            var chat = new Chat
            {
                UserId = _user.User.Id,
                Title = "gateway-test",
                CreatedAt = 1,
                UpdatedAt = 1,
            };
            db.Chats.Add(chat);
            await db.SaveChangesAsync();
            var run = new ChatRun
            {
                ChatId = chat.Id,
                UserId = _user.User.Id,
                Model = "gpt-test",
                Status = ChatRunStatus.Queued,
                CreatedAt = 1,
            };
            db.ChatRuns.Add(run);
            db.GatewaySessions.Add(new GatewaySession
            {
                PeerId = peer.Id,
                ChatId = chat.Id,
                CreatedAt = 1,
            });
            await db.SaveChangesAsync();
            runId = run.Id;
        }

        var before = _sentBodies.Count;
        var res = await _client.SendAsync(Inbound(channel,
            """
            {"update_id":46,"message":{"message_id":46,"chat":{"id":555},"from":{"id":777},"text":"cancel"}}
            """,
            channel.WebhookSecret));

        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await using var db2 = NewDb();
        var runAfter = await db2.ChatRuns.SingleAsync(r => r.Id == runId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(runAfter.Status, Is.EqualTo(ChatRunStatus.Stopped));
            Assert.That(_sentBodies.Skip(before).Any(
                b => b.Contains("Run interrompida")), Is.True);
        }
    }

    /// <summary>Covers RF-004: respond resolve somente question_asked pelo gate canônico.</summary>
    [Test]
    public async Task Comando_Respond_Resolve_Pergunta_Pendente()
    {
        var channel = await CreateChannelAsync(model: "gpt-test");
        string chatId;
        string runId;
        await using (var db = NewDb())
        {
            var peer = new GatewayPeer
            {
                ChannelId = channel.Id,
                ExternalChatId = "555",
                ExternalUserId = "777",
                PairedUserId = _user.User.Id,
                PairedAt = 1,
                CreatedAt = 1,
            };
            db.GatewayPeers.Add(peer);
            var chat = new Chat
            {
                UserId = _user.User.Id,
                Title = "gateway-test",
                CreatedAt = 1,
                UpdatedAt = 1,
            };
            db.Chats.Add(chat);
            await db.SaveChangesAsync();
            chatId = chat.Id;
            var run = new ChatRun
            {
                ChatId = chat.Id,
                UserId = _user.User.Id,
                Model = "gpt-test",
                Status = ChatRunStatus.Running,
                CreatedAt = 1,
                StartedAt = 1,
            };
            db.ChatRuns.Add(run);
            db.GatewaySessions.Add(new GatewaySession
            {
                PeerId = peer.Id,
                ChatId = chat.Id,
                CreatedAt = 1,
            });
            await db.SaveChangesAsync();
            runId = run.Id;
        }

        using var scope = _factory.Services.CreateScope();
        var approvals = scope.ServiceProvider.GetRequiredService<ChatRunApprovals>();
        var asked = new RunQuestionAskedEvent("call-question", "Escolha?", [], false);
        var wait = approvals.WaitAsync(
            runId, chatId, "call-question", "builtin:ask_user",
            CancellationToken.None, askedPayload: asked);

        var res = await _client.SendAsync(Inbound(channel,
            """
            {"update_id":47,"message":{"message_id":47,"chat":{"id":555},"from":{"id":777},"text":"respond minha resposta"}}
            """,
            channel.WebhookSecret));

        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var completed = await Task.WhenAny(wait, Task.Delay(2000));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(completed, Is.SameAs(wait));
            Assert.That(wait.Result.Approved, Is.True);
            Assert.That(wait.Result.Message, Is.EqualTo("minha resposta"));
        }

        await using var dbAudit = NewDb();
        var audit = await dbAudit.GatewayDeliveries.SingleAsync(
            d => d.ChannelId == channel.Id && d.MessageId == "47"
                && d.Status == "command");
        Assert.That(audit.Excerpt, Is.EqualTo("respond"),
            "auditoria do comando registra só o tipo, nunca a resposta privada");
    }

    /// <summary>Covers RF-004/RF-007: respond nunca aprova tool mutável inline.</summary>
    [Test]
    public async Task Comando_Respond_Nao_Resolve_Aprovacao_De_Tool()
    {
        var channel = await CreateChannelAsync(model: "gpt-test");
        string chatId;
        string runId;
        await using (var db = NewDb())
        {
            var peer = new GatewayPeer
            {
                ChannelId = channel.Id,
                ExternalChatId = "555",
                ExternalUserId = "777",
                PairedUserId = _user.User.Id,
                PairedAt = 1,
                CreatedAt = 1,
            };
            db.GatewayPeers.Add(peer);
            var chat = new Chat
            {
                UserId = _user.User.Id,
                Title = "gateway-test",
                CreatedAt = 1,
                UpdatedAt = 1,
            };
            db.Chats.Add(chat);
            await db.SaveChangesAsync();
            chatId = chat.Id;
            var run = new ChatRun
            {
                ChatId = chat.Id,
                UserId = _user.User.Id,
                Model = "gpt-test",
                Status = ChatRunStatus.Running,
                CreatedAt = 1,
                StartedAt = 1,
            };
            db.ChatRuns.Add(run);
            db.GatewaySessions.Add(new GatewaySession
            {
                PeerId = peer.Id,
                ChatId = chat.Id,
                CreatedAt = 1,
            });
            await db.SaveChangesAsync();
            runId = run.Id;
        }

        using var scope = _factory.Services.CreateScope();
        var approvals = scope.ServiceProvider.GetRequiredService<ChatRunApprovals>();
        var asked = new RunApprovalAskedEvent(
            "call-approval", "builtin:shell_exec", "python", "args");
        var wait = approvals.WaitAsync(
            runId, chatId, "call-approval", "builtin:shell_exec",
            CancellationToken.None, askedPayload: asked);

        var before = _sentBodies.Count;
        var res = await _client.SendAsync(Inbound(channel,
            """
            {"update_id":48,"message":{"message_id":48,"chat":{"id":555},"from":{"id":777},"text":"respond aprova tudo"}}
            """,
            channel.WebhookSecret));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(wait.IsCompleted, Is.False);
            Assert.That(approvals.IsPending(runId, "call-approval"), Is.True);
            Assert.That(_sentBodies.Skip(before).Any(
                b => b.Contains("decida na web UI")), Is.True);
        }

        approvals.Cancel(runId);
    }

    /// <summary>Covers RF-005: observer notifica question_asked na thread gateway sem internals.</summary>
    [Test]
    public async Task Observer_QuestionAsked_Notifica_Peer_Gateway()
    {
        var channel = await CreateChannelAsync(model: "gpt-test");
        var (chatId, runId) = await SeedGatewayRunAsync(channel, "555", "777");
        using var scope = _factory.Services.CreateScope();
        var observer = scope.ServiceProvider
            .GetServices<IAgentRunObserver>()
            .OfType<GatewayRunAttentionObserver>()
            .Single();
        var before = _sentBodies.Count;
        var payload = JsonSerializer.Serialize(new
        {
            callId = "call-question",
            question = "Qual branch devo usar?",
            options = Array.Empty<string>(),
            multiple = false,
        });

        await observer.OnRunEventAsync(new AgentRunEvent(
            runId, chatId, _user.User.Id, "run.question_asked", payload),
            CancellationToken.None);

        var sent = _sentBodies.Skip(before).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sent.Any(
                    b => b.Contains("Qual branch devo usar?")), Is.True);
            Assert.That(sent.Any(b => b.Contains("555")), Is.True);
            Assert.That(sent.Any(
                b => b.Contains("https://webui.test/c/")), Is.True);
        }
    }

    /// <summary>Covers RF-005/RF-007: approval_asked notifica sem argsPreview nem caminhos.</summary>
    [Test]
    public async Task Observer_ApprovalAsked_Notifica_Sem_Args()
    {
        var channel = await CreateChannelAsync(model: "gpt-test");
        var (chatId, runId) = await SeedGatewayRunAsync(channel, "555", "777");
        using var scope = _factory.Services.CreateScope();
        var observer = scope.ServiceProvider
            .GetServices<IAgentRunObserver>()
            .OfType<GatewayRunAttentionObserver>()
            .Single();
        var before = _sentBodies.Count;
        var payload = JsonSerializer.Serialize(new
        {
            callId = "call-approval",
            toolName = "builtin:shell_exec",
            kind = "python",
            argsPreview = "cmd=rm -rf /tmp/secret",
            canRemember = true,
        });

        await observer.OnRunEventAsync(new AgentRunEvent(
            runId, chatId, _user.User.Id, "run.approval_asked", payload),
            CancellationToken.None);

        var sent = _sentBodies.Skip(before).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sent.Any(
                    b => b.Contains("builtin:shell_exec")), Is.True);
            Assert.That(sent.Any(b => b.Contains("rm -rf")), Is.False);
            Assert.That(sent.Any(b => b.Contains("/tmp/secret")), Is.False);
        }
    }

    /// <summary>Covers RF-005: run sem MetaJson gateway íntegro não recebe notificação externa.</summary>
    [Test]
    public async Task Observer_Run_Sem_Meta_Gateway_Nao_Notifica()
    {
        var channel = await CreateChannelAsync(model: "gpt-test");
        var (chatId, runId) = await SeedGatewayRunAsync(
            channel, "555", "777", includeGatewayMeta: false);
        using var scope = _factory.Services.CreateScope();
        var observer = scope.ServiceProvider
            .GetServices<IAgentRunObserver>()
            .OfType<GatewayRunAttentionObserver>()
            .Single();
        var before = _sentBodies.Count;
        var payload = JsonSerializer.Serialize(new
        {
            callId = "call-question",
            question = "Qual branch devo usar?",
            options = Array.Empty<string>(),
            multiple = false,
        });

        await observer.OnRunEventAsync(new AgentRunEvent(
            runId, chatId, _user.User.Id, "run.question_asked", payload),
            CancellationToken.None);

        Assert.That(_sentBodies.Skip(before).Any(
            b => b.Contains("Qual branch devo usar?")), Is.False);
    }

    /// <summary>Semeia peer pareado, sessão e run com destino gateway íntegro.</summary>
    private async Task<(string ChatId, string RunId)> SeedGatewayRunAsync(
        GatewayChannel channel, string externalChatId, string externalUserId,
        bool includeGatewayMeta = true, string? serviceUrl = null,
        string threadId = "7")
    {
        await using var db = NewDb();
        var peer = new GatewayPeer
        {
            ChannelId = channel.Id, ExternalChatId = externalChatId,
            ExternalUserId = externalUserId, PairedUserId = _user.User.Id,
            PairedAt = 1, CreatedAt = 1,
        };
        db.GatewayPeers.Add(peer);
        var chat = new Chat
        {
            UserId = _user.User.Id, Title = "gateway-test",
            CreatedAt = 1, UpdatedAt = 1,
        };
        db.Chats.Add(chat);
        await db.SaveChangesAsync();
        var metaJson = includeGatewayMeta
            ? JsonSerializer.Serialize(new
            {
                gateway = new
                {
                    platform = channel.Platform,
                    externalChatId,
                    threadId,
                    messageId = "7",
                    serviceUrl,
                },
            })
            : null;
        var run = new ChatRun
        {
            ChatId = chat.Id, UserId = _user.User.Id, Model = "gpt-test",
            Status = ChatRunStatus.Running, CreatedAt = 1, StartedAt = 1,
            MetaJson = metaJson,
        };
        db.ChatRuns.Add(run);
        db.GatewaySessions.Add(new GatewaySession
        {
            PeerId = peer.Id, ChatId = chat.Id, CreatedAt = 1,
        });
        await db.SaveChangesAsync();
        return (chat.Id, run.Id);
    }

    [Test]
    public async Task Inbound_Sem_Modelo_Falha_E_Avisa_Peer()
    {
        var channel = await CreateChannelAsync(model: null);
        await using (var db = NewDb())
        {
            db.GatewayPeers.Add(new GatewayPeer
            {
                ChannelId = channel.Id,
                ExternalChatId = "555",
                ExternalUserId = "777",
                PairedUserId = _user.User.Id,
                PairedAt = 1,
                CreatedAt = 1,
            });
            await db.SaveChangesAsync();
        }

        var res = await _client.SendAsync(
            Inbound(channel, Update, channel.WebhookSecret));
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        await using var db2 = NewDb();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await db2.GatewayDeliveries.AnyAsync(
                    d => d.ChannelId == channel.Id && d.Status == "failed"),
                    Is.True);
            Assert.That(_sentBodies.Any(b => b.Contains("modelo")), Is.True);
        }
    }

    [Test]
    public async Task Peer_Bloqueado_Silencioso_Sem_Run()
    {
        var channel = await CreateChannelAsync();
        await using (var db = NewDb())
        {
            db.GatewayPeers.Add(new GatewayPeer
            {
                ChannelId = channel.Id,
                ExternalChatId = "555",
                ExternalUserId = "999",
                Blocked = true,
                PairedUserId = _user.User.Id,
                PairedAt = 1,
                CreatedAt = 1,
            });
            await db.SaveChangesAsync();
        }
        int runsBefore;
        await using (var dbBefore = NewDb())
        {
            runsBefore = await dbBefore.ChatRuns.CountAsync();
        }
        var res = await _client.SendAsync(Inbound(channel,
            """
            {"update_id":3,"message":{"chat":{"id":555},"from":{"id":999},"text":"hello"}}
            """,
            channel.WebhookSecret));
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await using var db2 = NewDb();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await db2.GatewayDeliveries.AnyAsync(
                    d => d.ChannelId == channel.Id && d.Status == "blocked"),
                    Is.True);
            Assert.That(await db2.ChatRuns.CountAsync(), Is.EqualTo(runsBefore));
        }
    }

    [Test]
    public async Task Policy_Standard_Nao_Forca_ToolIds()
    {
        var channel = await CreateChannelAsync(
            policy: "standard", model: "m1");
        await using (var db = NewDb())
        {
            db.GatewayPeers.Add(new GatewayPeer
            {
                ChannelId = channel.Id, ExternalChatId = "555",
                ExternalUserId = "777", PairedUserId = _user.User.Id,
                PairedAt = 1, CreatedAt = 1,
            });
            await db.SaveChangesAsync();
        }
        await _client.SendAsync(
            Inbound(channel, Update, channel.WebhookSecret));
        await using var db2 = NewDb();
        var peer = await db2.GatewayPeers.SingleAsync(
            p => p.ChannelId == channel.Id);
        var session = await db2.GatewaySessions.SingleAsync(
            s => s.PeerId == peer.Id);
        var run = await db2.ChatRuns.SingleAsync(
            r => r.ChatId == session.ChatId);
        using var req = JsonDocument.Parse(run.RequestJson);
        var hasTools = req.RootElement.TryGetProperty("toolIds", out var t)
            && t.ValueKind == JsonValueKind.Array && t.GetArrayLength() > 0;
        Assert.That(hasTools, Is.False);
    }

    // ---------- peers / deliveries API ----------

    [Test]
    public async Task Peers_List_Block_E_Deliveries_Audit()
    {
        var channel = await CreateChannelAsync();
        await _client.SendAsync(
            Inbound(channel, Update, channel.WebhookSecret));

        UseToken(_user.Token);
        var peers = await _client.GetAsync("/api/v1/gateway/peers");
        Assert.That(peers.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var body = await peers.Content.ReadAsStringAsync();
        Assert.That(body, Does.Contain("\"externalUserId\":\"777\""));

        await using (var db = NewDb())
        {
            var peer = await db.GatewayPeers.SingleAsync(
                p => p.ChannelId == channel.Id);
            var block = await _client.PatchAsJsonAsync(
                $"/api/v1/gateway/peers/{peer.Id}", new { blocked = true });
            Assert.That(block.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
        var deliveries = await _client.GetAsync(
            $"/api/v1/gateway/channels/{channel.Id}/deliveries");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(deliveries.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await deliveries.Content.ReadAsStringAsync(),
                Does.Contain("\"status\":\"pairing\""));
        }
    }

    // ---------- channels CRUD coverage ----------

    [Test]
    public async Task Channels_List_Somente_Do_Dono()
    {
        var mine = await CreateChannelAsync();
        await using (var db = NewDb())
        {
            // Canal de outro dono não aparece na lista.
            db.GatewayChannels.Add(new GatewayChannel
            {
                OwnerUserId = "outro", Platform = GatewayPlatforms.Telegram,
            });
            await db.SaveChangesAsync();
        }
        UseToken(_user.Token);
        var res = await _client.GetAsync("/api/v1/gateway/channels");
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var body = await res.Content.ReadAsStringAsync();
        Assert.That(body, Does.Contain(mine.Id));
        Assert.That(body, Does.Not.Contain("\"ownerUserId\":\"outro\""));
    }

    [Test]
    public async Task UpdateChannel_Todos_Campos_E_Validacoes()
    {
        var channel = await CreateChannelAsync();
        var oldSecret = channel.WebhookSecret;

        UseToken(_user.Token);
        var patch = await _client.PatchAsJsonAsync(
            $"/api/v1/gateway/channels/{channel.Id}", new
            {
                enabled = false, toolsPolicy = "standard",
                defaultModelId = "m2", personaId = "p1",
                botToken = "999:zzz", rotateWebhookSecret = true,
            });
        Assert.That(patch.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var body = await patch.Content.ReadAsStringAsync();
        Assert.That(body, Does.Contain("\"enabled\":false"));
        Assert.That(body, Does.Contain("\"toolsPolicy\":\"standard\""));
        Assert.That(body, Does.Contain("\"defaultModelId\":\"m2\""));
        // Segredo do endpoint rotacionado.
        Assert.That(body, Does.Not.Contain(oldSecret));

        var bad = await _client.PatchAsJsonAsync(
            $"/api/v1/gateway/channels/{channel.Id}",
            new { toolsPolicy = "root" });
        Assert.That(bad.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var missing = await _client.PatchAsJsonAsync(
            "/api/v1/gateway/channels/nao-existe", new { enabled = true });
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task UpdateChannel_De_Outro_Dono_404()
    {
        await using (var db = NewDb())
        {
            db.GatewayChannels.Add(new GatewayChannel
            {
                OwnerUserId = "outro", Platform = GatewayPlatforms.Telegram,
            });
            await db.SaveChangesAsync();
        }
        string id;
        await using (var db = NewDb())
        {
            id = (await db.GatewayChannels.FirstAsync(
                c => c.OwnerUserId == "outro")).Id;
        }
        UseToken(_user.Token);
        var res = await _client.PatchAsJsonAsync(
            $"/api/v1/gateway/channels/{id}", new { enabled = false });
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task ListDeliveries_De_Outro_Dono_404()
    {
        await using (var db = NewDb())
        {
            db.GatewayChannels.Add(new GatewayChannel
            {
                OwnerUserId = "outro2", Platform = GatewayPlatforms.Telegram,
            });
            await db.SaveChangesAsync();
        }
        string id;
        await using (var db = NewDb())
        {
            id = (await db.GatewayChannels.FirstAsync(
                c => c.OwnerUserId == "outro2")).Id;
        }
        UseToken(_user.Token);
        var res = await _client.GetAsync(
            $"/api/v1/gateway/channels/{id}/deliveries");
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task Pair_Codigo_Expirado_E_Esgotado_400()
    {
        var channel = await CreateChannelAsync();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await using (var db = NewDb())
        {
            db.GatewayPeers.Add(new GatewayPeer
            {
                ChannelId = channel.Id,
                ExternalChatId = "1",
                ExternalUserId = "2",
                PairingCode = "111111",
                PairingExpiresAt = now - 10,
                CreatedAt = 1,
            });
            db.GatewayPeers.Add(new GatewayPeer
            {
                ChannelId = channel.Id,
                ExternalChatId = "3",
                ExternalUserId = "4",
                PairingCode = "222222",
                PairingExpiresAt = now + 600,
                PairingAttempts = GatewayPairingService.MaxPairAttempts,
                CreatedAt = 1,
            });
            await db.SaveChangesAsync();
        }

        UseToken(_user.Token);
        var expired = await _client.PostAsJsonAsync("/api/v1/gateway/pair",
            new { code = "111111" });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(expired.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(await expired.Content.ReadAsStringAsync(),
                Does.Contain("expirado"));
        }

        var exhausted = await _client.PostAsJsonAsync("/api/v1/gateway/pair",
            new { code = "222222" });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exhausted.StatusCode,
                    Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(await exhausted.Content.ReadAsStringAsync(),
                Does.Contain("esgotadas"));
        }
    }

    // ---------- higiene de sessão/canal ----------

    [Test]
    public async Task Unpair_Remove_Sessao_E_Requer_Novo_Codigo()
    {
        var channel = await CreateChannelAsync();
        string peerId;
        string oldChatId;
        await using (var db = NewDb())
        {
            var peer = new GatewayPeer
            {
                ChannelId = channel.Id,
                ExternalChatId = "555",
                ExternalUserId = "777",
                PairedUserId = _user.User.Id,
                PairedAt = 1,
                CreatedAt = 1,
            };
            db.GatewayPeers.Add(peer);
            await db.SaveChangesAsync();
            peerId = peer.Id;
        }
        await _client.SendAsync(
            Inbound(channel, Update, channel.WebhookSecret));
        await using (var db = NewDb())
        {
            oldChatId = (await db.GatewaySessions
                .SingleAsync(s => s.PeerId == peerId)).ChatId;
        }

        UseToken(_user.Token);
        var unpair = await _client.PatchAsJsonAsync(
            $"/api/v1/gateway/peers/{peerId}", new { unpair = true });
        Assert.That(unpair.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        await using (var db = NewDb())
        {
            Assert.That(await db.GatewaySessions.CountAsync(
                s => s.PeerId == peerId), Is.Zero,
                "unpair remove a sessão do dono anterior");
        }

        // Nova mensagem → peer não-pareado: recebe código, sem run e sem
        // reabrir o chat antigo.
        _client.DefaultRequestHeaders.Authorization = null;
        const string secondUpdate = """
            {"update_id":2,"message":{"message_id":8,"chat":{"id":555},"from":{"id":777,"username":"ana"},"text":"oi bot"}}
            """;
        var res = await _client.SendAsync(
            Inbound(channel, secondUpdate, channel.WebhookSecret));
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await using var db2 = NewDb();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await db2.ChatRuns.CountAsync(
                    r => r.ChatId == oldChatId), Is.EqualTo(1));
            Assert.That(await db2.GatewayDeliveries.AnyAsync(
                d => d.ChannelId == channel.Id && d.Status == "pairing"), Is.True);
        }
    }

    [Test]
    public async Task DeleteChannel_Limpa_Dependentes_E_Segredo()
    {
        var channel = await CreateChannelAsync();
        string peerId;
        await using (var db = NewDb())
        {
            var peer = new GatewayPeer
            {
                ChannelId = channel.Id,
                ExternalChatId = "555",
                ExternalUserId = "777",
                PairedUserId = _user.User.Id,
                PairedAt = 1,
                CreatedAt = 1,
            };
            db.GatewayPeers.Add(peer);
            await db.SaveChangesAsync();
            peerId = peer.Id;
            db.GatewaySessions.Add(new GatewaySession
            {
                PeerId = peer.Id,
                ChatId = "chat-orphan",
                CreatedAt = 1,
            });
            db.GatewayDeliveries.Add(new GatewayDelivery
            {
                ChannelId = channel.Id,
                PeerId = peer.Id,
                Direction = "in",
                Status = "accepted",
                CreatedAt = 1,
            });
            db.GatewayInboundEvents.Add(new GatewayInboundEvent
            {
                ChannelId = channel.Id,
                EventId = "EvDelete",
                CreatedAt = 1,
            });
            await db.SaveChangesAsync();
        }

        UseToken(_user.Token);
        var del = await _client.DeleteAsync(
            $"/api/v1/gateway/channels/{channel.Id}");
        Assert.That(del.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        await using var db2 = NewDb();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await db2.GatewayChannels.CountAsync(
                    c => c.Id == channel.Id), Is.Zero);
            Assert.That(await db2.GatewayPeers.CountAsync(
                p => p.ChannelId == channel.Id), Is.Zero);
            Assert.That(await db2.GatewaySessions.CountAsync(
                x => x.PeerId == peerId), Is.Zero);
            Assert.That(await db2.GatewayDeliveries.CountAsync(
                d => d.ChannelId == channel.Id), Is.Zero);
            Assert.That(await db2.GatewayInboundEvents.CountAsync(
                e => e.ChannelId == channel.Id), Is.Zero);
        }
    }

    [Test]
    public async Task DeleteChannel_Sem_SecretRef_Tambem_Remove()
    {
        await using (var db = NewDb())
        {
            db.GatewayChannels.Add(new GatewayChannel
            {
                OwnerUserId = _user.User.Id,
                Platform = GatewayPlatforms.Telegram,
                SecretRef = string.Empty,
            });
            await db.SaveChangesAsync();
        }
        string id;
        await using (var db = NewDb())
        {
            id = (await db.GatewayChannels.FirstAsync(
                c => c.SecretRef == "" && c.OwnerUserId == _user.User.Id)).Id;
        }
        UseToken(_user.Token);
        var del = await _client.DeleteAsync($"/api/v1/gateway/channels/{id}");
        Assert.That(del.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task Inbound_Payload_Grande_413_Sem_Ler_Tudo()
    {
        var channel = await CreateChannelAsync();
        var req = new HttpRequestMessage(HttpMethod.Post,
            $"/api/v1/gateway/telegram/{channel.Id}")
        {
            Content = new StringContent(
                new string('x', 300 * 1024), Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("X-Telegram-Bot-Api-Secret-Token", channel.WebhookSecret);
        var res = await _client.SendAsync(req);
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));
    }


    // ---------- Slack transport/inbound ----------


    /// <summary>Covers RF-001: rotação do signing secret atualiza vault sem expor valor.</summary>
    [Test]
    public async Task UpdateChannel_Slack_Rotaciona_SigningSecret_Sem_Expor()
    {
        var channel = await CreateSlackChannelAsync();
        UseToken(_user.Token);
        var empty = await _client.PatchAsJsonAsync(
            $"/api/v1/gateway/channels/{channel.Id}",
            new { signingSecret = "   " });
        Assert.That(empty.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        var patch = await _client.PatchAsJsonAsync(
            $"/api/v1/gateway/channels/{channel.Id}",
            new { signingSecret = "new-signing-secret" });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(patch.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await patch.Content.ReadAsStringAsync(),
                Does.Not.Contain("new-signing-secret"));
        }

        const string challenge = """{"type":"url_verification","challenge":"rotated"}""";
        var oldRes = await _client.SendAsync(SlackInbound(channel, challenge));
        Assert.That(oldRes.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        var newRes = await _client.SendAsync(SlackInbound(
            channel, challenge, signingSecret: "new-signing-secret"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(newRes.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await newRes.Content.ReadAsStringAsync(), Is.EqualTo("rotated"));
        }
    }



    /// <summary>Covers RF-002/010: assinatura Slack inválida falha fechada sem efeitos.</summary>
    [Test]
    public async Task Slack_Assinatura_Invalida_401_Sem_Peer_Ou_Challenge()
    {
        var channel = await CreateSlackChannelAsync();
        const string body = """{"type":"url_verification","challenge":"nao-ecoa"}""";

        var res = await _client.SendAsync(SlackInbound(
            channel, body, signingSecret: "segredo-errado"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(await res.Content.ReadAsStringAsync(),
                Does.Not.Contain("nao-ecoa"));
        }

        await using var db = NewDb();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await db.GatewayPeers.CountAsync(
                    p => p.ChannelId == channel.Id), Is.Zero);
            Assert.That(await db.GatewayInboundEvents.CountAsync(
                e => e.ChannelId == channel.Id), Is.Zero);
            Assert.That(await db.GatewayDeliveries.AnyAsync(
                d => d.ChannelId == channel.Id && d.Status == "rejected"), Is.True);
        }
    }

    /// <summary>Covers RF-004/010: subtype Slack é filtered com 200 e sem peer/run.</summary>
    [Test]
    public async Task Slack_Subtype_E_Filtrado_Sem_Efeitos()
    {
        var channel = await CreateSlackChannelAsync();
        var body = SlackEventBody("EvFiltered", new
        {
            type = "message",
            subtype = "message_changed",
            channel_type = "im",
            user = "U1",
            text = "editado",
            ts = "1700000006.000100",
            channel = "D1",
        });

        var res = await _client.SendAsync(SlackInbound(channel, body));

        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await using var db = NewDb();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await db.GatewayPeers.CountAsync(
                    p => p.ChannelId == channel.Id), Is.Zero);
            Assert.That(await db.GatewayInboundEvents.CountAsync(
                e => e.ChannelId == channel.Id), Is.Zero);
            Assert.That(await db.GatewayDeliveries.AnyAsync(
                d => d.ChannelId == channel.Id && d.Status == "filtered"), Is.True);
        }
    }

    /// <summary>Covers RF-003: challenge assinado responde plaintext sem efeitos.</summary>
    [Test]
    public async Task Slack_UrlVerification_Responde_Challenge_Sem_Efeitos()
    {
        var channel = await CreateSlackChannelAsync();
        const string body = """{"type":"url_verification","challenge":"abc123","token":"legacy"}""";

        var res = await _client.SendAsync(SlackInbound(channel, body));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(res.Content.Headers.ContentType?.MediaType,
                Is.EqualTo("text/plain"));
            Assert.That(await res.Content.ReadAsStringAsync(), Is.EqualTo("abc123"));
        }

        await using var db = NewDb();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await db.GatewayPeers.CountAsync(
                    p => p.ChannelId == channel.Id), Is.Zero);
            Assert.That(await db.GatewayDeliveries.AnyAsync(
                d => d.ChannelId == channel.Id && d.Status == "challenge"), Is.True);
        }
    }

    /// <summary>Covers RF-005: retry Slack com mesmo event_id não duplica side effects.</summary>
    [Test]
    public async Task Slack_Evento_Duplicado_Nao_Duplica_Mensagem_Ou_Run()
    {
        var channel = await CreateSlackChannelAsync(model: "gpt-test");
        await using (var db = NewDb())
        {
            db.GatewayPeers.Add(new GatewayPeer
            {
                ChannelId = channel.Id,
                ExternalChatId = "D1",
                ExternalUserId = "T1:U1",
                PairedUserId = _user.User.Id,
                PairedAt = 1,
                CreatedAt = 1,
            });
            await db.SaveChangesAsync();
        }
        var body = SlackDirect("EvDup", "1700000000.000100", "oi direto");

        var first = await _client.SendAsync(SlackInbound(channel, body));
        var second = await _client.SendAsync(SlackInbound(channel, body));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(second.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
        await using var db2 = NewDb();
        var peer = await db2.GatewayPeers.SingleAsync(
            p => p.ChannelId == channel.Id);
        var session = await db2.GatewaySessions.SingleAsync(
            s => s.PeerId == peer.Id);
        using (Assert.EnterMultipleScope())
        {
            // A run pode terminar em paralelo e acrescentar a resposta assistant;
            // a deduplicação inbound diz respeito à mensagem de usuário externa.
            Assert.That(await db2.ChatMessages.CountAsync(
                m => m.ChatId == session.ChatId && m.Role == "user"
                    && m.Content.Contains("oi direto")), Is.EqualTo(1));
            Assert.That(await db2.ChatRuns.CountAsync(
                r => r.ChatId == session.ChatId), Is.EqualTo(1));
            Assert.That(await db2.GatewayDeliveries.AnyAsync(
                d => d.ChannelId == channel.Id && d.Status == "duplicate"), Is.True);
        }
    }

    /// <summary>Covers RF-006: código nunca vai para canal público e autorização propaga por identidade Slack.</summary>
    [Test]
    public async Task Slack_Publico_Nao_Vaza_Codigo_E_Pareamento_Propaga_Por_Usuario()
    {
        var channel = await CreateSlackChannelAsync(model: "gpt-test");
        var publicBody = SlackMention(
            "EvPublic1", "1700000001.000100", "<@UBOT> posso usar?");

        var publicRes = await _client.SendAsync(
            SlackInbound(channel, publicBody));
        Assert.That(publicRes.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await using (var db = NewDb())
        {
            var publicPeer = await db.GatewayPeers.SingleAsync(
                p => p.ChannelId == channel.Id && p.ExternalChatId == "C1");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(publicPeer.PairingCode, Does.Match("^[0-9]{6}$"));
                Assert.That(_sentBodies.Count(b => b.Contains(
                    publicPeer.PairingCode!)), Is.Zero);
                Assert.That(_sentBodies.Any(b => b.Contains("\"channel\":\"C1\"")
                    && b.Contains("mensagem direta")), Is.True);
            }
        }

        var dmBody = SlackDirect(
            "EvDm1", "1700000002.000100", "quero parear");
        var dmRes = await _client.SendAsync(SlackInbound(channel, dmBody));
        Assert.That(dmRes.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        string code;
        await using (var db = NewDb())
        {
            var dmPeer = await db.GatewayPeers.SingleAsync(
                p => p.ChannelId == channel.Id && p.ExternalChatId == "D1");
            code = dmPeer.PairingCode!;
            Assert.That(_sentBodies.Any(b => b.Contains(code)
                && b.Contains("\"channel\":\"D1\"")), Is.True);
        }

        UseToken(_user.Token);
        var pair = await _client.PostAsJsonAsync("/api/v1/gateway/pair",
            new { code });
        Assert.That(pair.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var secondMention = SlackMention(
            "EvPublic2", "1700000003.000100", "<@UBOT> agora vai");
        var secondRes = await _client.SendAsync(
            SlackInbound(channel, secondMention));
        Assert.That(secondRes.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        await using var db2 = NewDb();
        var peers = await db2.GatewayPeers.Where(
            p => p.ChannelId == channel.Id).ToListAsync();
        var pairedUserId = _user.User.Id;
        var propagatedIds = peers.Where(p => p.ExternalUserId == "T1:U1")
            .Select(p => p.PairedUserId).ToList();
        Assert.That(propagatedIds, Is.Not.Empty);
        Assert.That(propagatedIds, Is.All.EqualTo(pairedUserId));
        var publicPeer2 = peers.Single(p => p.ExternalChatId == "C1");
        var session = await db2.GatewaySessions.SingleAsync(
            s => s.PeerId == publicPeer2.Id);
        Assert.That(await db2.ChatRuns.CountAsync(
            r => r.ChatId == session.ChatId), Is.EqualTo(1));
    }

    /// <summary>Covers RF-006: propagação não desbloqueia peer explicitamente bloqueado.</summary>
    [Test]
    public async Task Slack_Peer_Bloqueado_Nao_E_Desbloqueado_Por_Propagacao()
    {
        var channel = await CreateSlackChannelAsync(model: "gpt-test");
        await using (var db = NewDb())
        {
            db.GatewayPeers.Add(new GatewayPeer
            {
                ChannelId = channel.Id,
                ExternalChatId = "D1",
                ExternalUserId = "T1:U1",
                PairedUserId = _user.User.Id,
                PairedAt = 1,
                CreatedAt = 1,
            });
            db.GatewayPeers.Add(new GatewayPeer
            {
                ChannelId = channel.Id,
                ExternalChatId = "C1",
                ExternalUserId = "T1:U1",
                Blocked = true,
                CreatedAt = 1,
            });
            await db.SaveChangesAsync();
        }

        var res = await _client.SendAsync(SlackInbound(channel,
            SlackMention("EvBlocked", "1700000004.000100", "<@UBOT> ainda bloqueado")));
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        await using var db2 = NewDb();
        var blocked = await db2.GatewayPeers.SingleAsync(
            p => p.ChannelId == channel.Id && p.ExternalChatId == "C1");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blocked.Blocked, Is.True);
            Assert.That(await db2.GatewaySessions.CountAsync(
                s => s.PeerId == blocked.Id), Is.Zero);
            Assert.That(await db2.GatewayDeliveries.AnyAsync(
                d => d.ChannelId == channel.Id && d.PeerId == blocked.Id
                    && d.Status == "blocked"), Is.True);
        }
    }

    /// <summary>Regressão: autorização Slack propagada não se aplica a grupos Telegram.</summary>
    [Test]
    public async Task Telegram_Nao_Propaga_Pareamento_Entre_Conversas()
    {
        var channel = await CreateChannelAsync(model: "gpt-test");
        await using (var db = NewDb())
        {
            db.GatewayPeers.Add(new GatewayPeer
            {
                ChannelId = channel.Id,
                ExternalChatId = "555",
                ExternalUserId = "777",
                PairedUserId = _user.User.Id,
                PairedAt = 1,
                CreatedAt = 1,
            });
            db.GatewayPeers.Add(new GatewayPeer
            {
                ChannelId = channel.Id,
                ExternalChatId = "556",
                ExternalUserId = "777",
                CreatedAt = 1,
            });
            await db.SaveChangesAsync();
        }
        const string groupUpdate = """
            {"update_id":91,"message":{"message_id":91,"chat":{"id":556},"from":{"id":777,"username":"ana"},"text":"oi bot"}}
            """;

        var res = await _client.SendAsync(
            Inbound(channel, groupUpdate, channel.WebhookSecret));
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        await using var db2 = NewDb();
        var groupPeer = await db2.GatewayPeers.SingleAsync(
            p => p.ChannelId == channel.Id && p.ExternalChatId == "556");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(groupPeer.PairedUserId, Is.Null);
            Assert.That(await db2.GatewaySessions.CountAsync(
                s => s.PeerId == groupPeer.Id), Is.Zero);
        }
    }

    /// <summary>Regressão: unpair explícito exige novo código e não volta por propagação.</summary>
    [Test]
    public async Task Slack_Unpair_Nao_Volta_Por_Propagacao()
    {
        var channel = await CreateSlackChannelAsync(model: "gpt-test");
        string publicPeerId;
        await using (var db = NewDb())
        {
            db.GatewayPeers.Add(new GatewayPeer
            {
                ChannelId = channel.Id,
                ExternalChatId = "D1",
                ExternalUserId = "T1:U1",
                PairedUserId = _user.User.Id,
                PairedAt = 1,
                CreatedAt = 1,
            });
            var publicPeer = new GatewayPeer
            {
                ChannelId = channel.Id,
                ExternalChatId = "C1",
                ExternalUserId = "T1:U1",
                PairedUserId = _user.User.Id,
                PairedAt = 1,
                CreatedAt = 1,
            };
            db.GatewayPeers.Add(publicPeer);
            await db.SaveChangesAsync();
            publicPeerId = publicPeer.Id;
        }

        UseToken(_user.Token);
        var unpair = await _client.PatchAsJsonAsync(
            $"/api/v1/gateway/peers/{publicPeerId}", new { unpair = true });
        Assert.That(unpair.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        _client.DefaultRequestHeaders.Authorization = null;

        var res = await _client.SendAsync(SlackInbound(channel,
            SlackMention("EvRevoked", "1700000006.000100", "<@UBOT> ainda autorizado?")));
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        await using var db2 = NewDb();
        var peer = await db2.GatewayPeers.SingleAsync(p => p.Id == publicPeerId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(peer.PairedUserId, Is.Null);
            Assert.That(await db2.GatewaySessions.CountAsync(
                s => s.PeerId == peer.Id), Is.Zero);
        }
    }

    [Test]
    public async Task UpdateChannel_Teams_Rotaciona_Credenciais_Sem_Expor()
    {
        // Covers RF-001: rotação Teams substitui bundle no vault e audience público sem vazar segredo.
        var channel = await CreateTeamsChannelAsync();
        UseToken(_teamsUser.Token);
        var res = await _client.PatchAsJsonAsync(
            $"/api/v1/gateway/channels/{channel.Id}", new
            {
                teamsAppId = "22222222-2222-2222-2222-222222222222",
                teamsTenantId = "botframework.com",
                teamsClientSecret = "teams-client-secret-rotated",
            });
        var body = await res.Content.ReadAsStringAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK), body);
            Assert.That(body, Does.Not.Contain("teams-client-secret-rotated"));
        }

        using var scope = _factory.Services.CreateScope();
        var secrets = scope.ServiceProvider.GetRequiredService<UserSecretsService>();
        var vault = await secrets.GetUserSecretsAsync(_teamsUser.User.Id, CancellationToken.None);
        var credential = vault[channel.SecretRef].Value;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(credential, Does.Contain("22222222-2222-2222-2222-222222222222"));
            Assert.That(credential, Does.Contain("botframework.com"));
            Assert.That(credential, Does.Contain("teams-client-secret-rotated"));
            Assert.That(vault[channel.VerificationSecretRef!].Value,
                Is.EqualTo("22222222-2222-2222-2222-222222222222"));
        }
    }

    /// <summary>Covers AC Teams: peer novo em DM recebe código por reply do Bot Connector.</summary>
    [Test]
    public async Task Teams_Peer_Novo_Recebe_Codigo_Por_DM()
    {
        var channel = await CreateTeamsChannelAsync();
        var body = """
            {"type":"message","id":"act-dm-1","serviceUrl":"https://smba.trafficmanager.net/amer/","channelId":"msteams","text":"oi","from":{"id":"29:user","aadObjectId":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","name":"Ana"},"recipient":{"id":"28:bot","name":"Bot"},"conversation":{"id":"19:dm","conversationType":"personal"},"channelData":{"tenant":{"id":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"}}}
            """;
        var before = _sentBodies.Count;

        var res = await _client.SendAsync(TeamsInbound(channel, body));
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        await using var db = NewDb();
        var peer = await db.GatewayPeers.SingleAsync(
            p => p.ChannelId == channel.Id && p.ExternalChatId == "19:dm");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(peer.PairingCode, Is.Not.Null);
            Assert.That(_sentBodies.Skip(before),
                Has.Some.Contains(peer.PairingCode!));
        }
    }

    /// <summary>Covers AC Teams: menção pública não vaza código e orienta DM.</summary>
    [Test]
    public async Task Teams_Mencao_Publica_Nao_Vaza_Codigo()
    {
        var channel = await CreateTeamsChannelAsync(model: "gpt-test");
        var before = _sentBodies.Count;

        var res = await _client.SendAsync(TeamsInbound(channel,
            TeamsMention("act-public-1", "<at>Bot</at> posso usar?")));

        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await using var db = NewDb();
        var peer = await db.GatewayPeers.SingleAsync(
            p => p.ChannelId == channel.Id && p.ExternalChatId == "19:channel");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(peer.PairingCode, Is.Not.Null);
            Assert.That(_sentBodies.Skip(before).Any(
                b => b.Contains(peer.PairingCode!)), Is.False);
            Assert.That(_sentBodies.Skip(before).Any(
                b => b.Contains("mensagem direta")), Is.True);
            Assert.That(await db.GatewaySessions.CountAsync(
                x => x.PeerId == peer.Id), Is.Zero);
        }
    }

    /// <summary>Covers AC Teams: observer envia pergunta ao serviceUrl/thread persistidos.</summary>
    [Test]
    public async Task Teams_Observer_QuestionAsked_Usa_ServiceUrl_E_Thread()
    {
        var channel = await CreateTeamsChannelAsync(model: "gpt-test");
        const string teamsUser = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb:aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        var (chatId, runId) = await SeedGatewayRunAsync(
            channel, "19:channel", teamsUser,
            serviceUrl: TeamsServiceUrl, threadId: "act-root");
        using var scope = _factory.Services.CreateScope();
        var observer = scope.ServiceProvider
            .GetServices<IAgentRunObserver>()
            .OfType<GatewayRunAttentionObserver>()
            .Single();
        var before = _sentBodies.Count;
        var payload = JsonSerializer.Serialize(new
        {
            callId = "call-question",
            question = "Qual branch devo usar?",
            options = Array.Empty<string>(),
            multiple = false,
        });

        await observer.OnRunEventAsync(new AgentRunEvent(
            runId, chatId, _user.User.Id, "run.question_asked", payload),
            CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_sentBodies.Skip(before).Any(
                b => b.Contains("Qual branch devo usar?")), Is.True);
            Assert.That(_sentRequestUris.Skip(before).Any(
                u => u.Contains("/amer/v3/conversations/19%3Achannel/activities/act-root")), Is.True);
        }
    }

    /// <summary>Covers AC Teams: Bearer inválido falha fechada sem peer nem evento.</summary>
    [Test]
    public async Task Teams_Token_Invalido_401_Sem_Efeitos()
    {
        var channel = await CreateTeamsChannelAsync();
        var res = await _client.SendAsync(TeamsInbound(
            channel, TeamsDirect("act-invalid", "oi"), token: "invalid-token"));

        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        await using var db = NewDb();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await db.GatewayPeers.CountAsync(
                    p => p.ChannelId == channel.Id), Is.Zero);
            Assert.That(await db.GatewayInboundEvents.CountAsync(
                e => e.ChannelId == channel.Id), Is.Zero);
            Assert.That(await db.GatewayDeliveries.AnyAsync(
                d => d.ChannelId == channel.Id && d.Status == "rejected"), Is.True);
        }
    }

    /// <summary>Covers AC Teams: retry da mesma activity não duplica mensagem nem run.</summary>
    [Test]
    public async Task Teams_Activity_Duplicada_Nao_Duplica_Mensagem_Ou_Run()
    {
        var channel = await CreateTeamsChannelAsync(model: "gpt-test");
        const string teamsUser = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb:aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        await using (var db = NewDb())
        {
            db.GatewayPeers.Add(new GatewayPeer
            {
                ChannelId = channel.Id,
                ExternalChatId = "19:dm",
                ExternalUserId = teamsUser,
                PairedUserId = _user.User.Id,
                PairedAt = 1,
                CreatedAt = 1,
            });
            await db.SaveChangesAsync();
        }
        var body = TeamsDirect("act-dup", "oi direto");

        var first = await _client.SendAsync(TeamsInbound(channel, body));
        var second = await _client.SendAsync(TeamsInbound(channel, body));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(second.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
        await using var db2 = NewDb();
        var peer = await db2.GatewayPeers.SingleAsync(
            p => p.ChannelId == channel.Id);
        var session = await db2.GatewaySessions.SingleAsync(
            s => s.PeerId == peer.Id);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await db2.ChatMessages.CountAsync(
                    m => m.ChatId == session.ChatId && m.Role == "user"), Is.EqualTo(1));
            Assert.That(await db2.ChatRuns.CountAsync(
                r => r.ChatId == session.ChatId), Is.EqualTo(1));
            Assert.That(await db2.GatewayDeliveries.AnyAsync(
                d => d.ChannelId == channel.Id && d.Status == "duplicate"), Is.True);
        }
    }

    /// <summary>Covers AC Teams: comando status compartilhado não cria run e responde pelo Connector.</summary>
    [Test]
    public async Task Teams_Comando_Status_Nao_Cria_Run()
    {
        var channel = await CreateTeamsChannelAsync(model: "gpt-test");
        const string teamsUser = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb:aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        await using (var db = NewDb())
        {
            db.GatewayPeers.Add(new GatewayPeer
            {
                ChannelId = channel.Id,
                ExternalChatId = "19:dm",
                ExternalUserId = teamsUser,
                PairedUserId = _user.User.Id,
                PairedAt = 1,
                CreatedAt = 1,
            });
            await db.SaveChangesAsync();
        }
        var before = _sentBodies.Count;
        int runsBefore;
        await using (var dbBefore = NewDb())
        {
            runsBefore = await dbBefore.ChatRuns.CountAsync();
        }

        var res = await _client.SendAsync(TeamsInbound(channel,
            TeamsDirect("act-status", "status")));

        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await using var db2 = NewDb();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await db2.ChatRuns.CountAsync(), Is.EqualTo(runsBefore));
            Assert.That(_sentBodies.Skip(before).Any(
                b => b.Contains("Nenhuma run ativa")), Is.True);
            Assert.That(await db2.GatewayDeliveries.AnyAsync(
                d => d.ChannelId == channel.Id && d.Status == "command"), Is.True);
        }
    }

    /// <summary>Covers RF-002/RF-005: webhook Teams autenticado persiste serviceUrl/thread no destino da run.</summary>
    [Test]
    public async Task Teams_Run_MetaJson_Guarda_ServiceUrl_E_Thread_Raiz()
    {
        var channel = await CreateTeamsChannelAsync(model: "gpt-test");
        const string teamsUser = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb:aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        await using (var db = NewDb())
        {
            db.GatewayPeers.Add(new GatewayPeer
            {
                ChannelId = channel.Id, ExternalChatId = "19:channel",
                ExternalUserId = teamsUser, PairedUserId = _user.User.Id,
                PairedAt = 1, CreatedAt = 1,
            });
            await db.SaveChangesAsync();
        }

        var res = await _client.SendAsync(TeamsInbound(channel,
            TeamsMention("act-teams-1", "<at>Bot</at> responde na thread")));
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await res.Content.ReadAsStringAsync());

        await using var db2 = NewDb();
        var peer = await db2.GatewayPeers.SingleAsync(
            p => p.ChannelId == channel.Id);
        var session = await db2.GatewaySessions.SingleAsync(
            s => s.PeerId == peer.Id);
        var run = await db2.ChatRuns.SingleAsync(
            r => r.ChatId == session.ChatId);
        using var meta = JsonDocument.Parse(run.MetaJson!);
        var gateway = meta.RootElement.GetProperty("gateway");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(gateway.GetProperty("platform").GetString(), Is.EqualTo("teams"));
            Assert.That(gateway.GetProperty("externalChatId").GetString(), Is.EqualTo("19:channel"));
            Assert.That(gateway.GetProperty("threadId").GetString(), Is.EqualTo("act-teams-1"));
            Assert.That(gateway.GetProperty("serviceUrl").GetString(), Is.EqualTo(TeamsServiceUrl));
        }
    }

    /// <summary>Covers RF-007: run carrega reply target Slack com thread raiz.</summary>
    [Test]
    public async Task Slack_Run_MetaJson_Guarda_Plataforma_Chat_E_Thread_Raiz()
    {
        var channel = await CreateSlackChannelAsync(model: "gpt-test");
        await using (var db = NewDb())
        {
            db.GatewayPeers.Add(new GatewayPeer
            {
                ChannelId = channel.Id, ExternalChatId = "C1",
                ExternalUserId = "T1:U1", PairedUserId = _user.User.Id,
                PairedAt = 1, CreatedAt = 1,
            });
            await db.SaveChangesAsync();
        }
        var body = SlackMention("EvThread", "1700000005.000200",
            "<@UBOT> responde na thread", threadTs: "1700000005.000100");

        var res = await _client.SendAsync(SlackInbound(channel, body));
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        await using var db2 = NewDb();
        var peer = await db2.GatewayPeers.SingleAsync(
            p => p.ChannelId == channel.Id);
        var session = await db2.GatewaySessions.SingleAsync(
            s => s.PeerId == peer.Id);
        var run = await db2.ChatRuns.SingleAsync(
            r => r.ChatId == session.ChatId);
        Assert.That(run.MetaJson, Is.Not.Null);
        using var meta = JsonDocument.Parse(run.MetaJson!);
        var gateway = meta.RootElement.GetProperty("gateway");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(gateway.GetProperty("platform").GetString(), Is.EqualTo("slack"));
            Assert.That(gateway.GetProperty("externalChatId").GetString(), Is.EqualTo("C1"));
            Assert.That(gateway.GetProperty("threadId").GetString(), Is.EqualTo("1700000005.000100"));
        }
    }

    private static HttpRequestMessage TeamsInbound(
        GatewayChannel channel, string body, string? token = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post,
            $"/api/v1/gateway/teams/{channel.Id}");
        req.Headers.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Bearer", token ?? CreateTeamsJwt(TeamsServiceUrl));
        req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return req;
    }

    private static string TeamsDirect(
        string activityId, string text, string conversationId = "19:dm") => """
        {"type":"message","id":"__ACTIVITY__","serviceUrl":"https://smba.trafficmanager.net/amer/","channelId":"msteams","text":"__TEXT__","from":{"id":"29:user","aadObjectId":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","name":"Ana"},"recipient":{"id":"28:bot","name":"Bot"},"conversation":{"id":"__CONVERSATION__","conversationType":"personal"},"channelData":{"tenant":{"id":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"}}}
        """.Replace("__ACTIVITY__", activityId)
            .Replace("__TEXT__", text)
            .Replace("__CONVERSATION__", conversationId);

    private static string TeamsMention(string activityId, string text) => """
        {"type":"message","id":"__ACTIVITY__","serviceUrl":"https://smba.trafficmanager.net/amer/","channelId":"msteams","text":"__TEXT__","from":{"id":"29:user","aadObjectId":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","name":"Ana"},"recipient":{"id":"28:bot","name":"Bot"},"conversation":{"id":"19:channel","conversationType":"channel"},"channelData":{"tenant":{"id":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"}},"entities":[{"type":"mention","text":"<at>Bot</at>","mentioned":{"id":"28:bot","name":"Bot"}}]}
        """.Replace("__ACTIVITY__", activityId).Replace("__TEXT__", text);

    private static string CreateTeamsJwt(string serviceUrl)
    {
        var key = new RsaSecurityKey(TeamsRsa) { KeyId = "teams-test" };
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = "https://api.botframework.com",
            Audience = TeamsAppId,
            NotBefore = DateTime.UtcNow.AddMinutes(-5),
            Expires = DateTime.UtcNow.AddMinutes(10),
            SigningCredentials = new SigningCredentials(
                key, SecurityAlgorithms.RsaSha256),
            Claims = new Dictionary<string, object>
            {
                ["serviceurl"] = serviceUrl,
            },
        };
        return new JwtSecurityTokenHandler().CreateEncodedJwt(descriptor);
    }

    private sealed class StaticTeamsOpenIdConfig
        : IConfigurationManager<OpenIdConnectConfiguration>
    {
        private static readonly OpenIdConnectConfiguration Config = CreateConfig();

        public Task<OpenIdConnectConfiguration> GetConfigurationAsync(
            CancellationToken cancel) => Task.FromResult(Config);

        public void RequestRefresh()
        {
        }

        private static OpenIdConnectConfiguration CreateConfig()
        {
            var key = new RsaSecurityKey(
                TeamsRsa.ExportParameters(false)) { KeyId = "teams-test" };
            var config = new OpenIdConnectConfiguration
            {
                Issuer = "https://api.botframework.com",
            };
            config.SigningKeys.Add(key);
            return config;
        }
    }

    /// <summary>Handler de teste: captura o corpo e responde ok=true do Telegram.</summary>
    private sealed class EchoHandler(
        List<string> sentBodies, List<string> sentRequestUris) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            sentRequestUris.Add(request.RequestUri!.ToString());
            sentBodies.Add(
                await request.Content!.ReadAsStringAsync(cancellationToken));
            if (request.RequestUri!.Host == "login.microsoftonline.com")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"token_type":"Bearer","expires_in":3600,"access_token":"teams-connector-token"}""",
                        Encoding.UTF8, "application/json"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true}"""),
            };
        }
    }
}
