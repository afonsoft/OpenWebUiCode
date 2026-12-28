using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Cobre SPEC-20261227-mcp-roots-policy RF-001/002: roots e sampling nunca
/// são anunciados nem atendidos — roots foi depreciada na especificação MCP
/// 2026-07-28 (SEP-2577) e sampling exige threat review própria; a política
/// explícita é não-anúncio total, mesmo em conexões mediadas por run com a
/// ponte de elicitation viva.
/// </summary>
[TestFixture]
public class McpRootsTests
{
    private string _dbPath = "";

    [SetUp]
    public void SetUp()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), "mcp-roots-" + Guid.NewGuid().ToString("N") + ".db");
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

    private static async Task<(McpServer Server, string Capture)> SetupFakeAsync()
    {
        var (script, capture) = FakeMcpStdioServer.Materialize();
        var launcher = script + ".sh";
        await File.WriteAllTextAsync(launcher,
            "#!/bin/sh\n"
            + $"FAKE_MCP_BEHAVIOR=plain FAKE_MCP_CAPTURE={capture} exec python3 {script}\n");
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

    // RF-001: chamada sem escopo nenhum — nem roots nem sampling aparecem.
    [Test]
    public async Task SemEscopo_RootsESamplingAusentes()
    {
        var (server, capture) = await SetupFakeAsync();
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create());

        var outcome = await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None);

        Assert.That(outcome.Text, Does.Contain("plain-ok"), outcome.Text);
        var caps = InitializeCapabilities(capture);
        Assert.Multiple(() =>
        {
            Assert.That(caps.TryGetProperty("roots", out _), Is.False,
                "roots foi depreciada na spec MCP 2026-07-28 (SEP-2577) — nunca anunciada");
            Assert.That(caps.TryGetProperty("sampling", out _), Is.False,
                "sampling exige opt-in/tetos/threat review — nunca anunciada");
        });
    }

    // RF-001/002: mesmo com a ponte de elicitation viva (cenário máximo de
    // capacidades), roots e sampling continuam ausentes — a política não
    // depende de contexto nenhum.
    [Test]
    public async Task ComPonteDeElicitation_RootsESamplingContinuamAusentes()
    {
        var (server, capture) = await SetupFakeAsync();
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create());

        var outcome = await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None,
            elicitationBridge: new NullBridge());

        Assert.That(outcome.Text, Does.Contain("plain-ok"), outcome.Text);
        var caps = InitializeCapabilities(capture);
        Assert.Multiple(() =>
        {
            Assert.That(caps.TryGetProperty("elicitation", out _), Is.True,
                "elicitation segue anunciada — o teste cobre o cenário máximo");
            Assert.That(caps.TryGetProperty("roots", out _), Is.False);
            Assert.That(caps.TryGetProperty("sampling", out _), Is.False);
        });
    }

    // RF-002: se o server pedir roots/list mesmo sem a capacidade anunciada,
    // o client responde com erro de método não suportado — nunca com dados
    // de filesystem.
    [Test]
    public async Task RootsListSemCapacidade_RespondeErroSemDados()
    {
        var (server, capture) = await SetupFakeAsync();
        await using var db = CreateContext();
        var service = new McpClientService(db, TestCache.Create());

        await service.CallToolDetailedCoreAsync(
            server, "echo_elicit", "{}", true, CancellationToken.None);

        JsonElement result = default;
        for (var i = 0; i < 50 && result.ValueKind is JsonValueKind.Undefined; i++)
        {
            var events = FakeMcpStdioServer.ReadCapture(capture);
            result = events.FirstOrDefault(e => e.Event == "roots_result").Data;
            if (result.ValueKind is JsonValueKind.Undefined)
            {
                await Task.Delay(100);
            }
        }
        Assert.That(result.ValueKind, Is.Not.EqualTo(JsonValueKind.Undefined),
            "server fake não capturou resposta ao roots/list");
        var text = result.ToString();
        Assert.Multiple(() =>
        {
            Assert.That(text, Does.Contain("-32601").Or.Contain("ethod"),
                "esperado method-not-found ou equivalente, veio: " + text);
            Assert.That(text, Does.Not.Contain("file://"),
                "nenhuma URI de filesystem pode vazar");
            Assert.That(text, Does.Not.Contain("/home/"),
                "nenhum caminho do host pode vazar");
        });
    }

    private sealed class NullBridge : IMcpElicitationBridge
    {
        public Task<McpElicitationReply> ElicitAsync(McpElicitationForm form, CancellationToken ct) =>
            Task.FromResult(new McpElicitationReply(McpElicitationReplyKind.Declined));
    }
}
