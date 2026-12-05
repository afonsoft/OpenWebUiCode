using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace OpenWebUI.Infrastructure.ChatTools;

/// <summary>Cliente mínimo de Debug Adapter Protocol com framing Content-Length.</summary>
internal sealed class DapClient : IAsyncDisposable
{
    private readonly Process _process;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly StringBuilder _stderr = new();
    private int _seq;
    private bool _disposed;

    /// <summary>
    /// Inicializa uma nova instância da classe DapClient.
    /// </summary>
    public DapClient(ProcessStartInfo psi)
    {
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.UseShellExecute = false;
        _process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        _process.Start();
        _ = Task.Run(ReadLoopAsync);
        _ = Task.Run(ReadStderrAsync);
    }

    public event Action<JsonElement>? EventReceived;
    public bool IsAlive => !_process.HasExited;
    public int? ExitCode => _process.HasExited ? _process.ExitCode : null;

    /// <summary>
    /// Envia uma requisição JSON-RPC e aguarda sua resposta.
    /// </summary>
    public async Task<JsonElement> RequestAsync(
        string command, object? arguments, TimeSpan timeout, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsAlive)
        {
            throw new InvalidOperationException($"adaptador DAP encerrou ({ExitCode?.ToString() ?? "sem exit code"})");
        }
        var seq = Interlocked.Increment(ref _seq);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[seq] = tcs;
        var payload = new Dictionary<string, object?>
        {
            ["seq"] = seq,
            ["type"] = "request",
            ["command"] = command,
        };
        if (arguments is not null)
        {
            payload["arguments"] = arguments;
        }
        var body = JsonSerializer.SerializeToUtf8Bytes(payload);
        var header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        await _process.StandardInput.BaseStream.WriteAsync(header, ct);
        await _process.StandardInput.BaseStream.WriteAsync(body, ct);
        await _process.StandardInput.BaseStream.FlushAsync(ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        using var registration = timeoutCts.Token.Register(() =>
            tcs.TrySetCanceled(timeoutCts.Token));
        try
        {
            var response = await tcs.Task;
            if (response.TryGetProperty("success", out var ok) && ok.GetBoolean())
            {
                return response;
            }
            var message = response.TryGetProperty("message", out var m)
                ? m.GetString() : "request DAP falhou";
            throw new InvalidOperationException(message ?? "request DAP falhou");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"timeout no request DAP '{command}'");
        }
        finally
        {
            _pending.TryRemove(seq, out _);
        }
    }

    /// <summary>
    /// Consome stderr.
    /// </summary>
    public string ConsumeStderr()
    {
        lock (_stderr)
        {
            var text = _stderr.ToString();
            _stderr.Clear();
            return text;
        }
    }

    /// <summary>
    /// Lê os dados de loop de forma assíncrona.
    /// </summary>
    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_disposed)
            {
                var length = await ReadContentLengthAsync();
                if (length is null)
                {
                    break;
                }
                var buffer = new byte[length.Value];
                await ReadExactAsync(buffer);
                using var doc = JsonDocument.Parse(buffer);
                var message = doc.RootElement.Clone();
                if (message.TryGetProperty("type", out var type)
                    && type.GetString() == "response"
                    && message.TryGetProperty("request_seq", out var req)
                    && _pending.TryRemove(req.GetInt32(), out var tcs))
                {
                    tcs.TrySetResult(message);
                }
                else if (type.GetString() == "event")
                {
                    EventReceived?.Invoke(message);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or ObjectDisposedException)
        {
        }
        finally
        {
            foreach (var pending in _pending.Values)
            {
                pending.TrySetException(new InvalidOperationException("adaptador DAP encerrou durante request"));
            }
            _pending.Clear();
        }
    }

    /// <summary>
    /// Lê os dados de conteúdo length de forma assíncrona.
    /// </summary>
    private async Task<int?> ReadContentLengthAsync()
    {
        var stream = _process.StandardOutput.BaseStream;
        int? length = null;
        while (true)
        {
            var line = await ReadAsciiLineAsync(stream);
            if (line is null)
            {
                return null;
            }
            if (line.Length == 0)
            {
                return length;
            }
            if (!line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!int.TryParse(line[15..].Trim(), out var parsed) || parsed is < 1 or > 4_000_000)
            {
                throw new InvalidOperationException("Content-Length DAP inválido");
            }
            length = parsed;
        }
    }

    /// <summary>
    /// Lê os dados de ascii linha de forma assíncrona.
    /// </summary>
    private static async Task<string?> ReadAsciiLineAsync(Stream stream)
    {
        var bytes = new List<byte>(64);
        var one = new byte[1];
        while (bytes.Count < 4096)
        {
            var read = await stream.ReadAsync(one.AsMemory(0, 1));
            if (read == 0)
            {
                return bytes.Count == 0 ? null : Encoding.ASCII.GetString(bytes.ToArray());
            }
            var b = one[0];
            if (b == '\n')
            {
                if (bytes.Count > 0 && bytes[^1] == '\r')
                {
                    bytes.RemoveAt(bytes.Count - 1);
                }
                return Encoding.ASCII.GetString(bytes.ToArray());
            }
            bytes.Add(b);
        }
        throw new InvalidOperationException("header DAP grande demais");
    }

    /// <summary>
    /// Lê os dados de exact de forma assíncrona.
    /// </summary>
    private async Task ReadExactAsync(byte[] buffer)
    {
        var stream = _process.StandardOutput.BaseStream;
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset));
            if (read == 0)
            {
                throw new EndOfStreamException();
            }
            offset += read;
        }
    }

    /// <summary>
    /// Lê os dados de stderr de forma assíncrona.
    /// </summary>
    private async Task ReadStderrAsync()
    {
        var chars = new char[1024];
        try
        {
            while (true)
            {
                var read = await _process.StandardError.ReadAsync(chars.AsMemory());
                if (read <= 0)
                {
                    return;
                }
                lock (_stderr)
                {
                    if (_stderr.Length < 32_000)
                    {
                        _stderr.Append(chars, 0, read);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    /// <summary>
    /// Libera os recursos assíncronos utilizados pela instância.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
        }
        _process.Dispose();
        await Task.CompletedTask;
    }
}
