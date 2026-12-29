using System.Text.Json;
using NUnit.Framework;
using OpenWebUI.Acp;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Testes do framing NDJSON do ACP e dos helpers legados de extração.
/// O contrato v1 completo está em <see cref="AcpV1ContractTests"/>.
/// </summary>
[TestFixture, NonParallelizable] // RunStdinLoopAsync redireciona Console.In
public class AcpDispatchTests
{
    /// <summary>Loop do stdin: linhas não-JSON → -32700 e segue; EOF executa shutdown.</summary>
    [Test]
    public async Task RunStdinLoop_ParseErrorSegueEofExecutaShutdown()
    {
        var sent = new List<object>();
        var handled = new List<string>();
        var shutdowns = 0;
        var original = Console.In;
        using var reader = new StringReader(
            "lixo-nao-json\n\n{\"id\":1}\n{\"id\":2}\n");
        try
        {
            Console.SetIn(reader);
            await AcpDispatch.RunStdinLoopAsync(
                sent.Add,
                root =>
                {
                    handled.Add(root.GetRawText());
                    return Task.CompletedTask;
                },
                () =>
                {
                    shutdowns++;
                    return Task.CompletedTask;
                });
        }
        finally
        {
            Console.SetIn(original);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(handled, Has.Count.EqualTo(2));
            Assert.That(sent, Has.Count.EqualTo(1));
            var wire = JsonSerializer.Serialize(sent[0]);
            Assert.That(wire, Does.Contain("-32700"));
            Assert.That(shutdowns, Is.EqualTo(1));
        }
    }
}
