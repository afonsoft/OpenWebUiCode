using System.Net;
using System.Security.Cryptography;
using System.Text;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Services.Gateway;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Adapter Slack do messaging gateway (SPEC-20261221-slack-gateway
/// RF-002/003/004/008): HMAC com timestamp, challenge, parse de
/// app_mention/message.im e envio chat.postMessage com thread/chunking.
/// </summary>
[TestFixture]
public class SlackAdapterTests
{
    private const string Secret = "slack-signing-test";
    private const string Body = """
        {"type":"event_callback","event_id":"Ev1","team_id":"T1","event":{"type":"app_mention","user":"U1","text":"<@UBOT> olá <@U2>","ts":"1700000000.000100","channel":"C1"}}
        """;

    private static GatewayChannel Channel() => new()
    {
        Platform = GatewayPlatforms.Slack,
        OwnerUserId = "u1",
        SecretRef = "GATEWAY_BOT_X",
        VerificationSecretRef = "GATEWAY_SIGN_X",
    };

    private static string Sign(string secret, string timestamp, string body)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var hash = hmac.ComputeHash(
            Encoding.UTF8.GetBytes($"v0:{timestamp}:{body}"));
        return "v0=" + Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string Now() =>
        DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();

    // ---------- assinatura ----------

    [Test]
    public async Task VerifySignature_Aceita_Hmac_Valido_Com_Timestamp_Recente()
    {
        var ts = Now();
        var adapter = new SlackAdapter(new StubFactory());
        var sig = Sign(Secret, ts, Body);
        Assert.That(await adapter.VerifySignatureAsync(
            Channel(), sig, ts, Secret, Body), Is.True);
    }

    [Test]
    public void VerifySignature_Rejeita_Segredo_Header_Timestamp_Ou_Janela_Invalidos()
    {
        var ts = Now();
        var sig = Sign(Secret, ts, Body);
        var adapter = new SlackAdapter(new StubFactory());
        var old = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 301).ToString();
        var future = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 301).ToString();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(adapter.VerifySignatureAsync(Channel(), sig, ts, null, Body).GetAwaiter().GetResult(), Is.False);
            Assert.That(adapter.VerifySignatureAsync(Channel(), null, ts, Secret, Body).GetAwaiter().GetResult(), Is.False);
            Assert.That(adapter.VerifySignatureAsync(Channel(), sig, null, Secret, Body).GetAwaiter().GetResult(), Is.False);
            Assert.That(adapter.VerifySignatureAsync(Channel(), sig, "abc", Secret, Body).GetAwaiter().GetResult(), Is.False);
            Assert.That(adapter.VerifySignatureAsync(Channel(), sig, old, Secret, Body).GetAwaiter().GetResult(), Is.False);
            Assert.That(adapter.VerifySignatureAsync(Channel(), sig, future, Secret, Body).GetAwaiter().GetResult(), Is.False);
            Assert.That(adapter.VerifySignatureAsync(Channel(), "v0=00", ts, Secret, Body).GetAwaiter().GetResult(), Is.False);
            Assert.That(adapter.VerifySignatureAsync(Channel(), sig.Replace("v0=", "V0="), ts, Secret, Body).GetAwaiter().GetResult(), Is.False);
        }
    }

    // ---------- challenge ----------

    [Test]
    public void ParseUrlVerificationChallenge_Retorna_Challenge_Valido()
    {
        var adapter = new SlackAdapter(new StubFactory());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(adapter.ParseUrlVerificationChallenge(
                    """{"type":"url_verification","challenge":"abc123","token":"legacy"}"""),
                    Is.EqualTo("abc123"));
            Assert.That(adapter.ParseUrlVerificationChallenge(
                """{"type":"event_callback","challenge":"abc123"}"""), Is.Null);
            Assert.That(adapter.ParseUrlVerificationChallenge("not json"), Is.Null);
        }
    }

    // ---------- parse ----------

    [Test]
    public void ParseInbound_AppMention_Normaliza_Thread_Evento_E_Remove_Mencao_Inicial()
    {
        var adapter = new SlackAdapter(new StubFactory());
        var msg = adapter.ParseInbound(Body);

        Assert.That(msg, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(msg!.ExternalChatId, Is.EqualTo("C1"));
            Assert.That(msg.ExternalUserId, Is.EqualTo("T1:U1"));
            Assert.That(msg.Text, Is.EqualTo("olá <@U2>"));
            Assert.That(msg.MessageId, Is.EqualTo("1700000000.000100"));
            Assert.That(msg.EventId, Is.EqualTo("Ev1"));
            Assert.That(msg.ThreadId, Is.EqualTo("1700000000.000100"));
            Assert.That(msg.IsDirectMessage, Is.False);
        }
    }

    [Test]
    public void ParseInbound_AppMention_Em_Thread_Usa_Thread_Raiz()
    {
        var adapter = new SlackAdapter(new StubFactory());
        var body = """
            {"type":"event_callback","event_id":"Ev2","team_id":"T1","event":{"type":"app_mention","user":"U1","text":"<@UBOT> segue","ts":"1700000001.000100","thread_ts":"1700000000.000100","channel":"C1"}}
            """;
        var msg = adapter.ParseInbound(body);
        Assert.That(msg!.ThreadId, Is.EqualTo("1700000000.000100"));
    }

    [Test]
    public void ParseInbound_MessageIm_Normaliza_Como_Direto_Sem_Thread_Forcada()
    {
        var adapter = new SlackAdapter(new StubFactory());
        var body = """
            {"type":"event_callback","event_id":"Ev3","team_id":"T1","event":{"type":"message","channel_type":"im","user":"U1","text":"oi direto","ts":"1700000002.000100","channel":"D1"}}
            """;
        var msg = adapter.ParseInbound(body);

        Assert.That(msg, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(msg!.ExternalChatId, Is.EqualTo("D1"));
            Assert.That(msg.Text, Is.EqualTo("oi direto"));
            Assert.That(msg.ThreadId, Is.Null);
            Assert.That(msg.IsDirectMessage, Is.True);
        }
    }

    [Test]
    public void ParseInbound_Filtra_Bot_Subtype_Outros_Eventos_E_Vazios()
    {
        var adapter = new SlackAdapter(new StubFactory());
        const string prefix = """{"type":"event_callback","event_id":"Ev","team_id":"T1","event":""";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(adapter.ParseInbound(prefix + """{"type":"app_mention","bot_id":"B1","user":"U1","text":"x","ts":"1","channel":"C1"}}"""), Is.Null);
            Assert.That(adapter.ParseInbound(prefix + """{"type":"message","subtype":"message_changed","channel_type":"im","user":"U1","text":"x","ts":"1","channel":"D1"}}"""), Is.Null);
            Assert.That(adapter.ParseInbound(prefix + """{"type":"reaction_added","user":"U1"}}"""), Is.Null);
            Assert.That(adapter.ParseInbound(prefix + """{"type":"app_mention","user":"U1","text":"<@UBOT>","ts":"1","channel":"C1"}}"""), Is.Null);
            Assert.That(adapter.ParseInbound("not json"), Is.Null);
        }
    }

    // ---------- envio ----------

    [Test]
    public async Task SendReply_PostMessage_Usa_Bearer_Channel_Thread_E_Chunks()
    {
        var calls = new List<(string? Auth, string Body, HttpMethod Method, string? RequestUri, string? ContentType)>();
        var factory = new StubFactory(async req =>
        {
            calls.Add((req.Headers.Authorization?.ToString(),
                await req.Content!.ReadAsStringAsync(), req.Method,
                req.RequestUri?.ToString(), req.Content?.Headers.ContentType?.MediaType));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true}"""),
            };
        });
        var adapter = new SlackAdapter(factory);
        var target = new GatewayReplyTarget("C1", "1700000000.000100");

        var result = await adapter.SendReplyAsync(
            Channel(), target, new string('a', 4100), "xoxb-test", CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Ok, Is.True);
            Assert.That(calls, Has.Count.EqualTo(2));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls[0].Auth, Is.EqualTo("Bearer xoxb-test"));
            Assert.That(calls[0].Method, Is.EqualTo(HttpMethod.Post));
            Assert.That(calls[0].RequestUri, Is.EqualTo("https://slack.com/api/chat.postMessage"));
            Assert.That(calls[0].ContentType, Is.EqualTo("application/json"));
            Assert.That(calls[0].Body, Does.Contain("\"channel\":\"C1\""));
            Assert.That(calls[0].Body, Does.Contain("\"thread_ts\":\"1700000000.000100\""));
            Assert.That(calls[0].Body, Has.Length.GreaterThan(4000));
        }
    }

    [Test]
    public async Task SendReply_SlackOkFalse_OuHttpErro_Vira_Falha_Sem_Token()
    {
        var factory = new StubFactory(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":false,"error":"channel_not_found"}"""),
            }));
        var adapter = new SlackAdapter(factory);

        var result = await adapter.SendReplyAsync(
            Channel(), new GatewayReplyTarget("C1"), "oi", "xoxb-secret", CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Ok, Is.False);
            Assert.That(result.Error, Does.Contain("channel_not_found"));
        }

        Assert.That(result.Error, Does.Not.Contain("xoxb-secret"));
    }

    [Test]
    public async Task SendReply_ErroDaPlataforma_MascaraBotTokenServerOnly()
    {
        const string botToken = "xoxb-slack-server-secret";
        var factory = new StubFactory(_ => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.Unauthorized)
            {
                Content = new StringContent($"token revogado: {botToken}"),
            }));
        var adapter = new SlackAdapter(factory);

        var result = await adapter.SendReplyAsync(
            Channel(), new GatewayReplyTarget("C1"), "oi", botToken,
            CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Ok, Is.False);
            Assert.That(result.Error, Does.Not.Contain(botToken));
            Assert.That(result.Error, Does.Contain(SecretScrubber.Redacted));
        }
    }

    private sealed class StubFactory(
        Func<HttpRequestMessage, Task<HttpResponseMessage>>? respond = null)
        : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(new StubHandler(respond ?? (_ => Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("""{"ok":true}""") }))));
    }

    private sealed class StubHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request);
    }
}
