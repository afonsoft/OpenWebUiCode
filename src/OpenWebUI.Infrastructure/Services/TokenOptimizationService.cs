using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>Requisição de processo para uma ferramenta externa de otimização.</summary>
/// <param name="FileName">Nome do binário resolvido no PATH.</param>
/// <param name="Arguments">Argumentos passados sem shell.</param>
/// <param name="Stdin">Payload opcional escrito em stdin.</param>
/// <param name="Timeout">Tempo máximo antes de matar a árvore do processo.</param>
/// <param name="Environment">Variáveis adicionais do processo filho.</param>
public sealed record TokenOptimizerProcessRequest(
    string FileName,
    IReadOnlyList<string> Arguments,
    string? Stdin,
    TimeSpan Timeout,
    IReadOnlyDictionary<string, string>? Environment = null);

/// <summary>Resultado normalizado de uma ferramenta externa de otimização.</summary>
/// <param name="ExitCode">Código de saída, ou -1 quando não houve saída normal.</param>
/// <param name="Stdout">Conteúdo capturado de stdout.</param>
/// <param name="Stderr">Conteúdo capturado de stderr.</param>
/// <param name="TimedOut">Se o processo excedeu o timeout.</param>
public sealed record TokenOptimizerProcessResult(
    int ExitCode,
    string Stdout,
    string Stderr,
    bool TimedOut);

/// <summary>Runner injetável usado para manter os testes herméticos.</summary>
public interface ITokenOptimizationProcessRunner
{
    /// <summary>Executa um binário sem shell e captura stdout/stderr.</summary>
    Task<TokenOptimizerProcessResult> RunAsync(
        TokenOptimizerProcessRequest request, CancellationToken ct);
}

/// <summary>
/// Integração fail-open com RTK e Caveman (SPEC-20261210-token-optimization).
/// Otimizadores nunca podem impedir a execução do comando original: ausência,
/// timeout, versão incompatível ou saída inválida caem no caminho sem otimização.
/// </summary>
public sealed partial class TokenOptimizationService(
    ConfigService? config = null,
    IConfiguration? configuration = null,
    ITokenOptimizationProcessRunner? runner = null)
{
    /// <summary>Chave kv da chave mestre de otimização de tokens.</summary>
    public const string EnabledKey = "tokenOptimization.enabled";
    /// <summary>Chave kv do toggle RTK.</summary>
    public const string RtkKey = "tokenOptimization.rtk";
    /// <summary>Chave kv do toggle Caveman.</summary>
    public const string CavemanKey = "tokenOptimization.caveman";

    private const int CompressionThresholdChars = 2_048;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RewriteTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan CompressionTimeout = TimeSpan.FromSeconds(5);

    private static readonly IReadOnlyDictionary<string, string> OptimizerEnvironment =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["RTK_TELEMETRY_DISABLED"] = "1",
            ["CAVEMAN_TELEMETRY"] = "0",
            ["DO_NOT_TRACK"] = "1",
        };

    private readonly ITokenOptimizationProcessRunner _runner = runner ?? new ProcessTokenOptimizerRunner();
    private bool? _rtkAvailable;
    private bool? _cavemanAvailable;

    /// <summary>Obtém a configuração efetiva, com ambiente tendo precedência sobre o kv persistido.</summary>
    public async Task<TokenOptimizationConfig> GetConfigAsync(CancellationToken ct = default)
    {
        return new TokenOptimizationConfig(
            await ResolveBoolAsync(EnabledKey, "TokenOptimization:Enabled",
                "TOKEN_OPTIMIZATION_ENABLED", true, ct),
            await ResolveBoolAsync(RtkKey, "TokenOptimization:Rtk",
                "TOKEN_OPTIMIZATION_RTK", true, ct),
            await ResolveBoolAsync(CavemanKey, "TokenOptimization:Caveman",
                "TOKEN_OPTIMIZATION_CAVEMAN", true, ct));
    }

    /// <summary>Detecta comandos de recuperação cujo output não pode ser recomprimido.</summary>
    internal static bool IsTokenOptimizerRecoveryCommand(string? command)
    {
        return !string.IsNullOrWhiteSpace(command) && OptimizerRecoveryRegex().IsMatch(command);
    }

    /// <summary>Reescreve um comando shell via RTK quando disponível; caso contrário retorna o original.</summary>
    public async Task<string> RewriteShellCommandAsync(string command, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(command) || IsTokenOptimizerRecoveryCommand(command))
        {
            return command;
        }

        var settings = await GetConfigAsync(ct);
        if (!settings.Enabled || !settings.Rtk
            || Environment.GetEnvironmentVariable("RTK_DISABLED") == "1")
        {
            return command;
        }

        if (!await IsRtkAvailableAsync(ct))
        {
            return command;
        }

        var result = await RunToolAsync("rtk", ["rewrite", "--", command], null, RewriteTimeout, ct);
        var rewritten = NormalizeSingleTrailingNewline(result.Stdout);
        if (result.TimedOut || result.ExitCode is not (0 or 3) || string.IsNullOrWhiteSpace(rewritten))
        {
            return command;
        }

        return rewritten;
    }

    /// <summary>Comprime uma saída grande via Caveman quando o resultado é realmente menor.</summary>
    public async Task<string> CompressShellOutputAsync(string output, CancellationToken ct = default)
    {
        var settings = await GetConfigAsync(ct);
        if (!settings.Enabled || !settings.Caveman
            || output.Length < CompressionThresholdChars)
        {
            return output;
        }

        if (!await IsCavemanAvailableAsync(ct))
        {
            return output;
        }

        var result = await RunToolAsync("caveman", ["tools", "shrink"], output, CompressionTimeout, ct);
        var compressed = result.Stdout;
        if (result.TimedOut || result.ExitCode != 0 || string.IsNullOrEmpty(compressed)
            || compressed.Length >= output.Length)
        {
            return output;
        }

        return compressed;
    }

    /// <summary>Indica se o binário RTK presente é compatível com o contrato de rewrite.</summary>
    internal async Task<bool> IsRtkAvailableAsync(CancellationToken ct = default)
    {
        if (_rtkAvailable.HasValue)
        {
            return _rtkAvailable.Value;
        }

        var result = await RunToolAsync("rtk", ["--version"], null, ProbeTimeout, ct);
        _rtkAvailable = !result.TimedOut && result.ExitCode == 0
            && IsSupportedRtkVersion(result.Stdout + result.Stderr);
        return _rtkAvailable.Value;
    }

    /// <summary>Indica se o CLI Caveman responde no PATH/instalação local.</summary>
    internal async Task<bool> IsCavemanAvailableAsync(CancellationToken ct = default)
    {
        if (_cavemanAvailable.HasValue)
        {
            return _cavemanAvailable.Value;
        }

        var result = await RunToolAsync("caveman", ["--version"], null, ProbeTimeout, ct);
        _cavemanAvailable = !result.TimedOut && result.ExitCode == 0
            && !string.IsNullOrWhiteSpace(result.Stdout + result.Stderr);
        return _cavemanAvailable.Value;
    }

    private async Task<bool> ResolveBoolAsync(
        string key, string configurationKey, string environmentKey, bool fallback, CancellationToken ct)
    {
        var raw = configuration?[configurationKey];
        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = Environment.GetEnvironmentVariable(environmentKey);
        }
        if (bool.TryParse(raw, out var overridden))
        {
            return overridden;
        }

        if (config is null)
        {
            return fallback;
        }
        return await config.GetAsync<bool?>(key, null, ct) ?? fallback;
    }

    private async Task<TokenOptimizerProcessResult> RunToolAsync(
        string fileName, IReadOnlyList<string> arguments, string? stdin,
        TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            return await _runner.RunAsync(
                new TokenOptimizerProcessRequest(
                    fileName, arguments, stdin, timeout, OptimizerEnvironment), ct);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException
            or System.ComponentModel.Win32Exception)
        {
            return new TokenOptimizerProcessResult(-1, "", ex.Message, false);
        }
    }

    private static string NormalizeSingleTrailingNewline(string value) =>
        value.TrimEnd('\r', '\n');

    private static bool IsSupportedRtkVersion(string output)
    {
        var match = RtkVersionRegex().Match(output);
        if (!match.Success)
        {
            return false;
        }
        if (!int.TryParse(match.Groups[1].Value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var major)
            || !int.TryParse(match.Groups[2].Value, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var minor))
        {
            return false;
        }
        return major > 0 || minor >= 25;
    }

    [GeneratedRegex(@"(\d+)\.(\d+)\.(\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex RtkVersionRegex();

    [GeneratedRegex(@"\b(?:caveman\s+(?:tools\s+)?retrieve|rtk\s+recall)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OptimizerRecoveryRegex();

    private sealed class ProcessTokenOptimizerRunner : ITokenOptimizationProcessRunner
    {
        private static void CloseStandardInput(Process process)
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // Pipe já fechado pelo filho.
            }
            catch (InvalidOperationException)
            {
                // Pipe já fechado neste lado.
            }
        }

        public async Task<TokenOptimizerProcessResult> RunAsync(
            TokenOptimizerProcessRequest request, CancellationToken ct)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = ExecutableResolver.Resolve(request.FileName),
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var argument in request.Arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }
            if (request.Environment is not null)
            {
                foreach (var (key, value) in request.Environment)
                {
                    startInfo.Environment[key] = value;
                }
            }

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException(
                    $"Não foi possível iniciar '{request.FileName}'.");
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(request.Timeout);

            var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
            var timedOut = false;
            try
            {
                if (request.Stdin is not null)
                {
                    try
                    {
                        await process.StandardInput.WriteAsync(
                            request.Stdin.AsMemory(), timeoutCts.Token);
                    }
                    catch (IOException)
                    {
                        // O filho pode terminar cedo e fechar stdin; o exit
                        // code/stdout ainda decidem o fail-open na camada acima.
                    }
                }
                CloseStandardInput(process);
                await process.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                CloseStandardInput(process);
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // Processo já terminou entre timeout/cancelamento e kill.
                }
                await process.WaitForExitAsync(CancellationToken.None);
                if (ct.IsCancellationRequested)
                {
                    throw;
                }
                timedOut = true;
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            return new TokenOptimizerProcessResult(
                timedOut ? -1 : process.ExitCode, stdout, stderr, timedOut);
        }
    }
}
