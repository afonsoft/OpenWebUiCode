using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace OpenWebUI.Client.Services;

/// <summary>Token visual de comando/saída de terminal.</summary>
/// <param name="Text">Trecho preservado exatamente como deve aparecer.</param>
/// <param name="Kind">Tipo semântico do token (operator/flag/key/error etc.).</param>
/// <param name="IsJson">True quando o token veio do bloco JSON pretty-printed.</param>
public sealed record TerminalToken(string Text, string Kind, bool IsJson = false);

/// <summary>Saída de shell separada em status e tokens visuais.</summary>
/// <param name="Status">Linha de status reconhecida, quando presente.</param>
/// <param name="StatusSuccess">True apenas para <c>[exit 0]</c>; false para exit não-zero/timeout.</param>
/// <param name="Tokens">Tokens do corpo da saída.</param>
public sealed record ShellTerminalOutput(
    string? Status, bool? StatusSuccess, IReadOnlyList<TerminalToken> Tokens);

/// <summary>
/// Formata comandos e saídas de <c>shell_exec</c> para um painel visual de
/// terminal: tokenização leve do comando, status de saída e pretty-print
/// de JSON sem descartar texto posterior (footers de sandbox/repair).
/// </summary>
public static class ShellTerminalFormatter
{
    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly string[] JsonLiterals = ["true", "false", "null"];

    /// <summary>
    /// Tokeniza um comando shell para coloração visual. Não é um parser de
    /// shell completo — preserva o texto e marca operadores, flags, strings,
    /// variáveis, URLs e comandos em posição inicial/depois de separadores.
    /// </summary>
    public static IReadOnlyList<TerminalToken> TokenizeCommand(string? command)
    {
        if (string.IsNullOrEmpty(command))
        {
            return [];
        }

        var tokens = new List<TerminalToken>();
        var i = 0;
        var expectCommand = true;
        while (i < command.Length)
        {
            if (char.IsWhiteSpace(command[i]))
            {
                var start = i;
                while (i < command.Length && char.IsWhiteSpace(command[i]))
                {
                    i++;
                }
                tokens.Add(new TerminalToken(command[start..i], "whitespace"));
                continue;
            }

            if (command[i] is '\'' or '"')
            {
                var end = ScanQuoted(command, i);
                tokens.Add(new TerminalToken(command[i..end], "string"));
                expectCommand = false;
                i = end;
                continue;
            }

            if (TryScanOperator(command, i, out var op))
            {
                tokens.Add(new TerminalToken(op, "operator"));
                expectCommand = op is "&&" or "||" or "|" or ";" or "&";
                i += op.Length;
                continue;
            }

            if (command[i] == '$' && TryScanVariable(command, i, out var variable))
            {
                tokens.Add(new TerminalToken(variable, "variable"));
                expectCommand = false;
                i += variable.Length;
                continue;
            }

            var wordStart = i;
            while (i < command.Length && !IsWordDelimiter(command[i]))
            {
                i++;
            }
            if (i == wordStart)
            {
                tokens.Add(new TerminalToken(command[i].ToString(), "text"));
                i++;
                expectCommand = false;
                continue;
            }

            var word = command[wordStart..i];
            var kind = ClassifyCommandWord(word, expectCommand);
            tokens.Add(new TerminalToken(word, kind));
            expectCommand = false;
        }
        return tokens;
    }

    /// <summary>
    /// Separa a linha de status inicial (<c>[exit N]</c>/<c>[timeout...]</c>)
    /// e tokeniza o corpo. Quando o corpo começa com objeto/array JSON, esse
    /// valor é reformatado com indentação e coloração sintática; texto após
    /// o JSON permanece como saída comum.
    /// </summary>
    public static ShellTerminalOutput ParseOutput(string? output)
    {
        if (string.IsNullOrEmpty(output))
        {
            return new ShellTerminalOutput(null, null, []);
        }

        var normalized = output.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        var newline = normalized.IndexOf('\n');
        var firstLine = newline >= 0 ? normalized[..newline] : normalized;
        string? status = null;
        bool? success = null;
        var body = normalized;
        if (IsStatusLine(firstLine))
        {
            status = firstLine;
            success = firstLine.StartsWith("[exit 0]", StringComparison.Ordinal);
            body = newline >= 0 ? normalized[(newline + 1)..] : string.Empty;
        }

        List<TerminalToken> tokens = TryFormatLeadingJson(body, out var jsonTokens, out var trailing)
            ? [.. jsonTokens, .. TokenizePlainOutput(trailing)]
            : [.. TokenizePlainOutput(body)];
        return new ShellTerminalOutput(status, success, tokens);
    }

    /// <summary>
    /// Classifica comando word.
    /// </summary>
    private static string ClassifyCommandWord(string word, bool expectCommand)
    {
        if (expectCommand)
        {
            return "command";
        }
        if (word.StartsWith('-') && word.Length > 1)
        {
            return "flag";
        }
        return word.Contains("://", StringComparison.Ordinal) ? "url" : "text";
    }

    /// <summary>
    /// Verifica se word delimiter atende à condição esperada.
    /// </summary>
    private static bool IsWordDelimiter(char c) =>
        char.IsWhiteSpace(c) || c is '\'' or '"' or '|' or '&' or ';' or '<' or '>' or '$';

    /// <summary>
    /// Verifica quoted.
    /// </summary>
    private static int ScanQuoted(string command, int start)
    {
        var quote = command[start];
        var i = start + 1;
        while (i < command.Length)
        {
            if (quote == '"' && command[i] == '\\' && i + 1 < command.Length)
            {
                i += 2;
                continue;
            }
            if (command[i] == quote)
            {
                return i + 1;
            }
            i++;
        }
        return command.Length;
    }

    /// <summary>
    /// Tenta executar varredura operator e indica se a operação foi bem-sucedida.
    /// </summary>
    private static bool TryScanOperator(string command, int index, out string op)
    {
        if (index + 1 < command.Length)
        {
            var two = command.Substring(index, 2);
            if (two is "&&" or "||" or ";;" or ">>")
            {
                op = two;
                return true;
            }
        }
        if (command[index] is '|' or '&' or ';' or '<' or '>')
        {
            op = command[index].ToString();
            return true;
        }
        op = string.Empty;
        return false;
    }

    /// <summary>
    /// Tenta executar varredura variável e indica se a operação foi bem-sucedida.
    /// </summary>
    private static bool TryScanVariable(string command, int index, out string variable)
    {
        var i = index + 1;
        if (i < command.Length && command[i] == '{')
        {
            var close = command.IndexOf('}', i + 1);
            if (close > i)
            {
                variable = command[index..(close + 1)];
                return true;
            }
        }
        while (i < command.Length
               && (char.IsLetterOrDigit(command[i]) || command[i] == '_'))
        {
            i++;
        }
        if (i > index + 1)
        {
            variable = command[index..i];
            return true;
        }
        variable = string.Empty;
        return false;
    }

    /// <summary>
    /// Verifica se status linha atende à condição esperada.
    /// </summary>
    private static bool IsStatusLine(string line) =>
        line.StartsWith("[exit ", StringComparison.Ordinal)
        || line.StartsWith("[timeout", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Tenta executar formatação leading JSON e indica se a operação foi bem-sucedida.
    /// </summary>
    private static bool TryFormatLeadingJson(
        string body, out List<TerminalToken> jsonTokens, out string trailing)
    {
        jsonTokens = [];
        trailing = body;
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }
        var trimmed = body.TrimStart();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('['))
        {
            return false;
        }

        try
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            var reader = new Utf8JsonReader(bytes, isFinalBlock: true, state: default);
            using var doc = JsonDocument.ParseValue(ref reader);
            if (doc.RootElement.ValueKind is not JsonValueKind.Object
                and not JsonValueKind.Array)
            {
                return false;
            }
            if (reader.BytesConsumed <= 0 || reader.BytesConsumed > int.MaxValue)
            {
                return false;
            }

            var jsonSource = Encoding.UTF8.GetString(bytes.AsSpan(0, (int)reader.BytesConsumed));
            trailing = body[jsonSource.Length..];
            var formatted = JsonSerializer.Serialize(doc.RootElement, IndentedJsonOptions);
            jsonTokens = [.. TokenizeJson(formatted)];
            return true;
        }
        catch (JsonException)
        {
            // Preview SSE é truncado em 2KB: JSON de gh/pr grande frequentemente
            // não fecha. Cai no pretty-printer leniente abaixo em vez de voltar
            // ao bloco compacto de uma linha.
        }

        return TryFormatLenientJson(body, out jsonTokens, out trailing);
    }

    /// <summary>
    /// Formata JSON mesmo truncado/malformado, preservando o conteúdo das
    /// strings e reformatando apenas whitespace estrutural. Usado como fallback
    /// do parse estrito porque o preview de tool é limitado.
    /// </summary>
    private static bool TryFormatLenientJson(
        string body, out List<TerminalToken> jsonTokens, out string trailing)
    {
        jsonTokens = [];
        trailing = body;
        var start = 0;
        while (start < body.Length && char.IsWhiteSpace(body[start]))
        {
            start++;
        }
        if (start >= body.Length || body[start] is not ('{' or '['))
        {
            return false;
        }

        var end = LeadingJsonEnd(body, start);
        var jsonSource = body[..end];
        trailing = body[end..];
        var formatted = FormatJsonLenient(jsonSource);
        jsonTokens = [.. TokenizeJson(formatted)];
        return true;
    }

    /// <summary>Fim do primeiro valor JSON; EOF quando o preview truncou antes de fechar.</summary>
    private static int LeadingJsonEnd(string body, int start)
    {
        var depth = 0;
        var inString = false;
        var escape = false;
        for (var i = start; i < body.Length; i++)
        {
            var c = body[i];
            if (inString)
            {
                if (escape)
                {
                    escape = false;
                }
                else if (c == '\\')
                {
                    escape = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }
                continue;
            }
            if (c == '"')
            {
                inString = true;
                continue;
            }
            if (c is '{' or '[')
            {
                depth++;
                continue;
            }
            if (c is '}' or ']')
            {
                depth--;
                if (depth == 0)
                {
                    return i + 1;
                }
                if (depth < 0)
                {
                    return body.Length;
                }
            }
        }
        return body.Length;
    }

    /// <summary>Pretty-printer leniente: indenta por estrutura sem exigir JSON fechado.</summary>
    private static string FormatJsonLenient(string json)
    {
        var sb = new StringBuilder(json.Length + 64);
        var indent = 0;
        var inString = false;
        var escape = false;
        for (var i = 0; i < json.Length; i++)
        {
            var c = json[i];
            if (inString)
            {
                sb.Append(c);
                if (escape)
                {
                    escape = false;
                }
                else if (c == '\\')
                {
                    escape = true;
                }
                else if (c == '"')
                {
                    inString = false;
                }
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                continue;
            }
            if (c == '"')
            {
                sb.Append(c);
                inString = true;
                continue;
            }
            if (c is '{' or '[')
            {
                sb.Append(c);
                indent++;
                if (NextNonWhitespace(json, i + 1) is { } next && next is not ('}' or ']'))
                {
                    AppendIndent(sb, indent);
                }
                continue;
            }
            if (c is '}' or ']')
            {
                indent = Math.Max(0, indent - 1);
                AppendIndent(sb, indent);
                sb.Append(c);
                continue;
            }
            if (c == ',')
            {
                sb.Append(c);
                AppendIndent(sb, indent);
                continue;
            }
            if (c == ':')
            {
                sb.Append(':').Append(' ');
                continue;
            }
            sb.Append(c);
        }
        return sb.ToString();

        static int? NextNonWhitespace(string text, int index)
        {
            while (index < text.Length && char.IsWhiteSpace(text[index]))
            {
                index++;
            }
            return index < text.Length ? text[index] : null;
        }

        static void AppendIndent(StringBuilder target, int level)
        {
            target.Append('\n');
            target.Append(' ', level * 2);
        }
    }

    /// <summary>
    /// Divide JSON em tokens.
    /// </summary>
    private static IEnumerable<TerminalToken> TokenizeJson(string json)
    {
        var i = 0;
        while (i < json.Length)
        {
            if (char.IsWhiteSpace(json[i]))
            {
                var start = i;
                while (i < json.Length && char.IsWhiteSpace(json[i]))
                {
                    i++;
                }
                yield return new TerminalToken(json[start..i], "whitespace", IsJson: true);
                continue;
            }

            if (json[i] == '"')
            {
                var end = ScanJsonString(json, i);
                var look = end;
                while (look < json.Length && char.IsWhiteSpace(json[look]))
                {
                    look++;
                }
                var kind = look < json.Length && json[look] == ':' ? "key" : "string";
                yield return new TerminalToken(json[i..end], kind, IsJson: true);
                i = end;
                continue;
            }

            if (json[i] is '{' or '}' or '[' or ']' or ',' or ':')
            {
                yield return new TerminalToken(json[i].ToString(), "punctuation", IsJson: true);
                i++;
                continue;
            }

            if (char.IsDigit(json[i]) || json[i] == '-')
            {
                var start = i;
                while (i < json.Length
                       && (char.IsDigit(json[i]) || json[i] is '-' or '+' or '.' or 'e' or 'E'))
                {
                    i++;
                }
                yield return new TerminalToken(json[start..i], "number", IsJson: true);
                continue;
            }

            if (TryScanJsonLiteral(json, i, out var literal))
            {
                yield return new TerminalToken(literal, "literal", IsJson: true);
                i += literal.Length;
                continue;
            }

            yield return new TerminalToken(json[i].ToString(), "punctuation", IsJson: true);
            i++;
        }
    }

    /// <summary>
    /// Verifica JSON cadeia de caracteres.
    /// </summary>
    private static int ScanJsonString(string json, int start)
    {
        var i = start + 1;
        while (i < json.Length)
        {
            if (json[i] == '\\' && i + 1 < json.Length)
            {
                i += 2;
                continue;
            }
            if (json[i] == '"')
            {
                return i + 1;
            }
            i++;
        }
        return json.Length;
    }

    /// <summary>
    /// Tenta executar varredura JSON literal e indica se a operação foi bem-sucedida.
    /// </summary>
    private static bool TryScanJsonLiteral(string json, int index, out string literal)
    {
        foreach (var candidate in JsonLiterals)
        {
            if (json.AsSpan(index).StartsWith(candidate, StringComparison.Ordinal))
            {
                literal = candidate;
                return true;
            }
        }
        literal = string.Empty;
        return false;
    }

    /// <summary>
    /// Divide plain saída em tokens.
    /// </summary>
    private static List<TerminalToken> TokenizePlainOutput(string text)
    {
        var tokens = new List<TerminalToken>();
        var start = 0;
        var inDiff = false;
        while (start < text.Length)
        {
            var newline = text.IndexOf('\n', start);
            var end = newline >= 0 ? newline + 1 : text.Length;
            var line = text[start..end];
            var kind = ClassifyPlainLine(line, inDiff);
            tokens.Add(new TerminalToken(line, kind));
            if (line.StartsWith("diff --git ", StringComparison.Ordinal)
                || line.StartsWith("@@ ", StringComparison.Ordinal))
            {
                inDiff = true;
            }
            start = end;
        }
        return tokens;
    }

    /// <summary>
    /// Classifica plain linha.
    /// </summary>
    private static string ClassifyPlainLine(string line, bool inDiff)
    {
        var trimmed = line.TrimStart();
        if (trimmed.Length == 0)
        {
            return "plain";
        }
        if (trimmed.StartsWith("# ", StringComparison.Ordinal))
        {
            return "heading";
        }
        if (line.StartsWith("diff --git ", StringComparison.Ordinal)
            || line.StartsWith("@@ ", StringComparison.Ordinal)
            || inDiff && line.StartsWith("+++", StringComparison.Ordinal)
            || inDiff && line.StartsWith("---", StringComparison.Ordinal))
        {
            return "diff-meta";
        }
        if (inDiff && line.StartsWith('+'))
        {
            return "diff-add";
        }
        if (inDiff && line.StartsWith('-'))
        {
            return "diff-remove";
        }
        if (trimmed.StartsWith("[sandbox]", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("(nota", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("[saída truncada", StringComparison.OrdinalIgnoreCase))
        {
            return "meta";
        }
        if (trimmed.Contains("error", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("erro", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("fatal", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("failed", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("failure", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("falha", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("denied", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("negado", StringComparison.OrdinalIgnoreCase))
        {
            return "error";
        }
        if (trimmed.Contains("warning", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("warn", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("aviso", StringComparison.OrdinalIgnoreCase))
        {
            return "warning";
        }
        if (trimmed.Contains("success", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("passed", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("sucesso", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("concluído", StringComparison.OrdinalIgnoreCase))
        {
            return "success";
        }
        return "plain";
    }
}
