using System.Text.Json;

namespace OpenWebUI.Acp;

/// <summary>Utilidades do framing NDJSON/JSON-RPC do adaptador ACP.</summary>
internal static class AcpDispatch
{
    /// <summary>Loop principal: lê linhas JSON-RPC do stdin até EOF e executa shutdown best-effort.</summary>
    internal static async Task RunStdinLoopAsync(
        Action<object> send,
        Func<JsonElement, Task> handleAsync,
        Func<Task>? shutdownAsync = null)
    {
        try
        {
            string? line;
            while ((line = await Console.In.ReadLineAsync()) is not null)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }
                JsonDocument req;
                try
                {
                    req = JsonDocument.Parse(line);
                }
                catch (JsonException)
                {
                    send(new
                    {
                        jsonrpc = "2.0",
                        id = (object?)null,
                        error = new { code = -32700, message = "Parse error" },
                    });
                    continue;
                }
                using (req)
                {
                    await handleAsync(req.RootElement);
                }
            }
        }
        finally
        {
            if (shutdownAsync is not null)
            {
                await shutdownAsync();
            }
        }
    }
}
