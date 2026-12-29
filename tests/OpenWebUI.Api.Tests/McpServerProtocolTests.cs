using System.Text.Json;
using OpenWebUI.Mcp;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Testes BDD do dispatch JSON-RPC/MCP: handshake, ping, catálogo de tools,
/// notifications sem resposta e erros de protocolo sem dependência de rede.
/// </summary>
[TestFixture]
public class McpServerProtocolTests
{
    private readonly McpServer _server = new();

    private async Task<JsonDocument> HandleAsync(string line)
    {
        var response = await _server.HandleLineAsync(line, null!, CancellationToken.None);
        Assert.That(response, Is.Not.Null);
        return JsonDocument.Parse(response!);
    }

    [Test]
    public async Task Initialize_RetornaHandshakeDoServidor()
    {
        using var doc = await HandleAsync(
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""");

        var result = doc.RootElement.GetProperty("result");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(doc.RootElement.GetProperty("id").GetInt32(), Is.EqualTo(1));
            Assert.That(result.GetProperty("protocolVersion").GetString(),
                Is.EqualTo(McpServer.ProtocolVersion));
            Assert.That(result.GetProperty("serverInfo").GetProperty("name").GetString(),
                Is.EqualTo("openwebui-mcp"));
            Assert.That(result.GetProperty("capabilities").TryGetProperty("tools", out _),
                Is.True);
        }
    }

    [Test]
    public async Task Ping_RetornaResultadoVazio()
    {
        using var doc = await HandleAsync(
            """{"jsonrpc":"2.0","id":"p1","method":"ping"}""");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(doc.RootElement.GetProperty("id").GetString(), Is.EqualTo("p1"));
            Assert.That(doc.RootElement.GetProperty("result").EnumerateObject().Any(), Is.False);
        }
    }

    [Test]
    public async Task ToolsList_ExpoeCatalogoDeChatsERuns()
    {
        using var doc = await HandleAsync(
            """{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");

        var names = doc.RootElement.GetProperty("result").GetProperty("tools")
            .EnumerateArray()
            .Select(tool => tool.GetProperty("name").GetString())
            .ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(names, Does.Contain("chats.list"));
            Assert.That(names, Does.Contain("chats.create"));
            Assert.That(names, Does.Contain("runs.start"));
            Assert.That(names, Does.Contain("runs.status"));
        }
    }

    [Test]
    public async Task NotificationSemId_NaoGeraResposta()
    {
        var response = await _server.HandleLineAsync(
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            null!, CancellationToken.None);

        Assert.That(response, Is.Null);
    }

    [Test]
    public async Task MetodoDesconhecido_RetornaErroJsonRpc()
    {
        using var doc = await HandleAsync(
            """{"jsonrpc":"2.0","id":3,"method":"nao.existe"}""");

        var error = doc.RootElement.GetProperty("error");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error.GetProperty("code").GetInt32(), Is.EqualTo(-32601));
            Assert.That(error.GetProperty("message").GetString(),
                Is.EqualTo("Method not found: nao.existe"));
        }
    }

    [Test]
    public async Task JsonInvalido_RetornaParseError()
    {
        using var doc = await HandleAsync("{json inválido");

        var error = doc.RootElement.GetProperty("error");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error.GetProperty("code").GetInt32(), Is.EqualTo(-32700));
            Assert.That(error.GetProperty("message").GetString(), Is.EqualTo("Parse error"));
        }
    }
}
