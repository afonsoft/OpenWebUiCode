using System.Net;
using System.Net.Sockets;
using System.Text;

namespace OpenWebUI.Infrastructure.Sandbox;

/// <summary>
/// Allowlist de domínios do proxy do sandbox
/// (SPEC-20261031-sandboxed-exec RF-003): <c>*.example.com</c> cobre
/// subdomínios; <c>localhost</c>/<c>127.0.0.1</c>/<c>::1</c> sempre passam.
/// </summary>
public static class DomainAllowlist
{
    /// <summary>Host permitido por wildcard exato ou <c>*.dominio</c>.</summary>
    public static bool IsAllowed(string host, IReadOnlyList<string> allowlist)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }
        host = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (host is "localhost" or "127.0.0.1" or "::1"
            || host.EndsWith(".localhost", StringComparison.Ordinal))
        {
            return true;
        }
        foreach (var entry in allowlist)
        {
            var e = entry.Trim().TrimEnd('.').ToLowerInvariant();
            if (e.Length == 0)
            {
                continue;
            }
            if (e.StartsWith("*.", StringComparison.Ordinal))
            {
                var suffix = e[1..]; // ".example.com"
                if (host.EndsWith(suffix, StringComparison.Ordinal)
                    || host == e[2..])
                {
                    return true;
                }
            }
            else if (host == e)
            {
                return true;
            }
        }
        return false;
    }
}

/// <summary>
/// Proxy HTTP mínimo em processo (CONNECT + GET absolute-URI) que filtra
/// por <see cref="DomainAllowlist"/>. Domínio negado → 403 e registro em
/// <see cref="DeniedHosts"/> (lido como evento
/// <c>sandbox.network.denied</c> pelo runner).
/// </summary>
public sealed class SandboxProxyServer : IAsyncDisposable
{
    private readonly IReadOnlyList<string> _allowlist;
    private readonly Func<string, bool>? _dynamicAllow;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();

    private readonly System.Collections.Concurrent
        .ConcurrentDictionary<string, byte> _deniedHosts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Hosts negados nesta instância (sandbox.network.denied).</summary>
    public IReadOnlyCollection<string> DeniedHosts() =>
        _deniedHosts.Keys.ToArray();

    public int Port { get; }

    /// <summary>
    /// Inicializa uma nova instância da classe SandboxProxyServer.
    /// </summary>
    private SandboxProxyServer(
        IReadOnlyList<string> allowlist, int port,
        Func<string, bool>? dynamicAllow = null)
    {
        _allowlist = allowlist;
        _dynamicAllow = dynamicAllow;
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    /// <summary>Sobe o proxy em porta efêmera do loopback.</summary>
    public static SandboxProxyServer Start(
        IReadOnlyList<string> allowlist, Func<string, bool>? dynamicAllow = null)
    {
        var server = new SandboxProxyServer(allowlist, 0, dynamicAllow);
        _ = Task.Run(() => server.AcceptLoopAsync(server._stop.Token));
        return server;
    }

    /// <summary>
    /// Executa o loop de aceite de conexões do proxy.
    /// </summary>
    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct);
            }
            catch (OperationCanceledException) { return; }
            catch (SocketException) { return; }
            catch (ObjectDisposedException) { return; }
            _ = Task.Run(() => HandleAsync(client), _stop.Token);
        }
    }

    /// <summary>
    /// Processa a solicitação recebida de forma assíncrona.
    /// </summary>
    private async Task<byte[]?> ReadHeaderAsync(NetworkStream stream)
    {
        var header = new List<byte>();
        var buf = new byte[1];
        try
        {
            // Lê até \r\n\r\n.
            while (header.Count < 64 * 1024)
            {
                var n = await stream.ReadAsync(buf.AsMemory(), _stop.Token);
                if (n <= 0) { return null; }
                header.Add(buf[0]);
                var count = header.Count;
                if (count >= 4
                    && header[count - 4] == (byte)'\r'
                    && header[count - 3] == (byte)'\n'
                    && header[count - 2] == (byte)'\r'
                    && header[count - 1] == (byte)'\n')
                {
                    break;
                }
            }
        }
        catch (IOException) { return null; }
        catch (SocketException) { return null; }

        return header.ToArray();
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            var header = await ReadHeaderAsync(stream);
            if (header is null) { return; }

            var request = Encoding.ASCII.GetString(header);
            var first = request.Split("\r\n", 2)[0];
            var parts = first.Split(' ');
            if (parts.Length < 2)
            {
                return;
            }

            var host = ExtractHost(parts[1], request);
            if (host is null
                || (!DomainAllowlist.IsAllowed(host, _allowlist)
                    && _dynamicAllow?.Invoke(host) != true))
            {
                if (host is not null)
                {
                    _deniedHosts.TryAdd(host, 1);
                }
                await WriteAsync(stream,
                    "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n");
                return;
            }

            if (parts[0].Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
            {
                await TunnelConnectAsync(stream, host, request, _stop.Token);
            }
            else
            {
                await WriteAsync(stream,
                    "HTTP/1.1 501 Not Implemented\r\nContent-Length: 0\r\n\r\n");
            }
        }
    }

    /// <summary>
    /// Extrai host.
    /// </summary>
    private static string? ExtractHost(string target, string request)
    {
        // CONNECT host:port
        var connect = target.Split(':')[0];
        if (!target.Contains("://", StringComparison.Ordinal))
        {
            return connect;
        }
        // absolute-URI → header Host:
        if (Uri.TryCreate(target, UriKind.Absolute, out var uri))
        {
            return uri.Host;
        }
        return request.Split("\r\n")
            .Where(l => l.StartsWith("Host:", StringComparison.OrdinalIgnoreCase))
            .Select(l => l[5..].Trim().Split(':')[0])
            .FirstOrDefault();
    }

    /// <summary>
    /// Encaminha uma conexão TCP pelo túnel do proxy.
    /// </summary>
    private static async Task TunnelConnectAsync(
        NetworkStream clientStream, string host, string request,
        CancellationToken ct)
    {
        var parts = request.Split(' ')[1].Split(':');
        var port = parts.Length > 1 && int.TryParse(parts[1], out var p)
            ? p : 443;
        TcpClient upstream;
        try
        {
            upstream = new TcpClient();
            await upstream.ConnectAsync(host, port);
        }
        catch (SocketException)
        {
            await WriteAsync(clientStream,
                "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\n\r\n");
            return;
        }
        using (upstream)
        {
            await WriteAsync(clientStream,
                "HTTP/1.1 200 Connection Established\r\n\r\n");
            var up = upstream.GetStream();
            var t1 = clientStream.CopyToAsync(up, ct);
            var t2 = up.CopyToAsync(clientStream, ct);
            try
            {
                await Task.WhenAny(t1, t2);
            }
            catch (IOException) { /* túnel fechado */ }
        }
    }

    /// <summary>
    /// Grava os dados informados de forma assíncrona.
    /// </summary>
    private static Task WriteAsync(NetworkStream stream, string text) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes(text)).AsTask();

    /// <summary>
    /// Libera os recursos assíncronos utilizados pela instância.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        _stop.Dispose();
        return ValueTask.CompletedTask;
    }
}
