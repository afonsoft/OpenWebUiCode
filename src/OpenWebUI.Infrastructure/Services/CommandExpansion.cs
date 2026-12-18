using System.Text;
using System.Text.RegularExpressions;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Expansão server-side de commands markdown (SPEC-20261016-commands-v2,
/// RF-002/RF-006 — semântica de <c>command.ts</c> do opencode):
/// <list type="bullet">
/// <item><c>$ARGUMENTS</c> → linha inteira de args;</item>
/// <item><c>$1</c>..<c>$9</c> → token posicional (aspas simples/duplas
/// agrupam); o <b>último</b> placeholder numérico do template absorve o
/// resto dos tokens; <c>$0</c> e <c>$10+</c> são literais;</item>
/// <item>template sem placeholder → args anexados após linha em branco;</item>
/// <item>blocos <c>!`cmd`</c> do template → executados somente quando
/// <paramref name="allowShell"/> (default off →
/// <c>[shell block omitted: disabled]</c>); args/saída de shell são dados e
/// nunca criam novos blocos executáveis.</item>
/// </list>
/// </summary>
public static class CommandExpansion
{
    /// <summary>Timeout de um bloco shell (RF-006).</summary>
    public static readonly TimeSpan ShellTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Teto da saída capturada de um bloco shell (RF-006).</summary>
    public const int ShellOutputMaxBytes = 8 * 1024;

    /// <summary>Literal emitido quando shell expansion está desligado.</summary>
    public const string ShellDisabledLiteral = "[shell block omitted: disabled]";

    private static readonly Regex ShellBlock = new(
        @"!`([^`]+)`", RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Expande <paramref name="template"/> com <paramref name="args"/> e,
    /// quando habilitado, avalia blocos <c>!`shell`</c> em
    /// <paramref name="workdir"/>.
    /// </summary>
    /// <param name="shellRunner">
    /// Executa o comando e devolve a saída (já truncada). Injetado pelo
    /// chamador — o helper não conhece process runner.
    /// </param>
    public static async Task<string> ExpandAsync(
        string template, string args, bool allowShell,
        string? workdir,
        Func<string, string?, CancellationToken, Task<string>>? shellRunner,
        CancellationToken ct = default)
    {
        if (!ShellBlock.IsMatch(template))
        {
            return Interpolate(template, args);
        }

        // Segurança: o padrão !`...` é avaliado no template original, nunca no
        // resultado da interpolação. Args e saída de shell são dados — um
        // bloco digitado em /cmd ou lido de um arquivo não vira execução.
        var tokens = Tokenize(args);
        var numeric = HighestNumericPlaceholder(template);
        var sb = new StringBuilder(template.Length + args.Length + 256);
        var last = 0;
        foreach (Match m in ShellBlock.Matches(template))
        {
            sb.Append(InterpolateCore(
                template[last..m.Index], tokens, numeric, args));
            var cmd = InterpolateCore(
                m.Groups[1].Value.Trim(), tokens, numeric, args);
            if (!allowShell || shellRunner is null)
            {
                sb.Append(ShellDisabledLiteral);
            }
            else
            {
                var output = await shellRunner(cmd, workdir, ct);
                sb.Append("<shell-output cmd=\"").Append(cmd).Append("\">")
                    .Append(output).Append("</shell-output>");
            }
            last = m.Index + m.Length;
        }
        sb.Append(InterpolateCore(template[last..], tokens, numeric, args));
        return AppendArgsFallback(template, sb.ToString(), args, numeric);
    }

    /// <summary>Interpolação pura (sem shell) — mesma regra do opencode.</summary>
    public static string Interpolate(string template, string args)
    {
        var tokens = Tokenize(args);
        var numeric = HighestNumericPlaceholder(template);
        var result = InterpolateCore(template, tokens, numeric, args);
        return AppendArgsFallback(template, result, args, numeric);
    }

    /// <summary>Interpola placeholders sem o fallback de anexar args — usado
    /// por segmentos para que texto de args/saída de shell seja sempre dado.</summary>
    private static string InterpolateCore(
        string template, List<string> tokens, int numeric, string args)
    {
        var sb = new StringBuilder(template.Length + args.Length);
        var i = 0;
        while (i < template.Length)
        {
            if (template[i] == '$')
            {
                i = ExpandPlaceholderAt(sb, template, i, tokens, numeric, args);
            }
            else
            {
                sb.Append(template[i]);
                i++;
            }
        }

        return sb.ToString();
    }

    /// <summary>Aplica o fallback do opencode uma única vez ao template inteiro.</summary>
    private static string AppendArgsFallback(
        string template, string result, string args, int numeric)
    {
        // Sem nenhum placeholder: args vão anexados após linha em branco
        // (fallback do opencode para "/cmd x" com template fixo).
        return !string.IsNullOrWhiteSpace(args)
            && !template.Contains("$ARGUMENTS", StringComparison.Ordinal)
            && numeric == 0
                ? result.TrimEnd() + "\n\n" + args
                : result;
    }

    /// <summary>Expande o placeholder na posição <paramref name="i"/>
    /// (<c>$ARGUMENTS</c> ou <c>$N</c> com rest-capture) ou copia o
    /// literal <c>$</c>. Devolve o índice seguinte ao trecho consumido.
    /// </summary>
    private static int ExpandPlaceholderAt(
        StringBuilder sb, string template, int i,
        List<string> tokens, int numeric, string args)
    {
        if (template.AsSpan(i).StartsWith("$ARGUMENTS", StringComparison.Ordinal))
        {
            sb.Append(args);
            return i + "$ARGUMENTS".Length;
        }

        // $N com N de um dígito 1..9 NÃO seguido de outro dígito
        // ($10+ são literais); o último placeholder do template
        // absorve os tokens restantes ("rest capture").
        if (i + 1 < template.Length && template[i + 1] is >= '1' and <= '9'
            && (i + 2 >= template.Length || !char.IsDigit(template[i + 2])))
        {
            var n = template[i + 1] - '0';
            var token = string.Empty;
            if (n - 1 < tokens.Count)
            {
                token = n == numeric
                    ? string.Join(' ', tokens.Skip(n - 1))
                    : tokens[n - 1];
            }
            sb.Append(token);
            return i + 2;
        }

        sb.Append(template[i]);
        return i + 1;
    }

    /// <summary>Maior <c>$N</c> (1..9) presente no template — 0 se nenhum.</summary>
    private static int HighestNumericPlaceholder(string template)
    {
        var max = 0;
        for (var i = 0; i + 1 < template.Length; i++)
        {
            if (template[i] == '$' && template[i + 1] is >= '1' and <= '9'
                && (i + 2 >= template.Length
                    || !char.IsDigit(template[i + 2])))
            {
                max = Math.Max(max, template[i + 1] - '0');
            }
        }
        return max;
    }

    /// <summary>Tokeniza args respeitando aspas duplas/simples.</summary>
    private static List<string> Tokenize(string args)
    {
        var tokens = new List<string>();
        var cur = new StringBuilder();
        var quote = '\0';
        foreach (var c in args)
        {
            if (quote != '\0')
            {
                if (c == quote)
                {
                    quote = '\0';
                }
                else
                {
                    cur.Append(c);
                }
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (cur.Length > 0)
                {
                    tokens.Add(cur.ToString());
                    cur.Clear();
                }
            }
            else
            {
                cur.Append(c);
            }
        }
        if (cur.Length > 0)
        {
            tokens.Add(cur.ToString());
        }
        return tokens;
    }
}
