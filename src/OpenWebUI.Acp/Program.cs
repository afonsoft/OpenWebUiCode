// OpenWebUI.Acp — host ACP (Agent Client Protocol) v1 sobre stdio.
// JSON-RPC 2.0 newline-delimited. O backend OpenWebUiCode permanece como
// executor canônico; este processo apenas traduz sessões, eventos,
// permissões e cancelamento.
namespace OpenWebUI.Acp;

/// <summary>Entry point do host stdio. Classe explícita para evitar ambiguidade com o Program do API.</summary>
internal static class Program
{
    /// <summary>Executa o fluxo principal da aplicação.</summary>
    private static async Task Main()
    {
        // S1075 won't-fix: default local documentado, sobrescrito por OPENWEBUI_URL.
        const string defaultBaseUrl = "http://localhost:8080"; // NOSONAR
        var baseUrl = (Environment.GetEnvironmentVariable("OPENWEBUI_URL")
            ?? defaultBaseUrl).TrimEnd('/');
        var host = new AcpHost(baseUrl,
            Environment.GetEnvironmentVariable("OPENWEBUI_ACP_TOKEN"));

        await AcpDispatch.RunStdinLoopAsync(
            host.Send,
            host.HandleMessageAsync,
            host.ShutdownAsync);
    }
}
