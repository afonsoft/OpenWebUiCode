using System.Globalization;
using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Núcleo fail-closed da ponte de elicitation MCP (SPEC-20261227-mcp-
/// elicitation-bridge RF-002/003/004): traduz o request do server para o
/// contrato neutro, decide ANTES de qualquer interação quando o pedido não
/// é suportado e valida as respostas contra o schema antes de montar o
/// content. Nada aqui copia respostas/schema/texto livre do server para
/// logs ou telemetry — só a decisão estrutural.
/// </summary>
internal static class McpElicitationHandler
{
    /// <summary>Cap de campos por form — alinhado ao cap do ask_user (RF-003).</summary>
    private const int MaxFields = 5;
    private const string CancelAction = "cancel";

    /// <summary>
    /// Traduz <see cref="ElicitRequestParams"/> para o form neutro ou
    /// devolve false quando o pedido é recusado antes de interação:
    /// url mode, schema ausente/não-objeto, propriedades vazias ou acima
    /// do cap, tipos fora do subset primitivo (multi-select, nested,
    /// array) ou enum sem valores.
    /// </summary>
    private static bool TryMapForm(
        string serverName, ElicitRequestParams request, out McpElicitationForm? form)
    {
        form = null;
        if (!string.IsNullOrEmpty(request.Mode)
            && !string.Equals(request.Mode, "form", StringComparison.Ordinal))
        {
            return false;
        }
        var schema = request.RequestedSchema;
        if (schema is null
            || !string.Equals(schema.Type, "object", StringComparison.Ordinal)
            || schema.Properties is not { Count: > 0 and <= MaxFields } properties)
        {
            return false;
        }
        var required = schema.Required is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(schema.Required, StringComparer.Ordinal);

        var fields = new List<McpElicitationField>(properties.Count);
        foreach (var pair in properties)
        {
            if (pair.Value is not { } definition)
            {
                return false;
            }
            var isRequired = required.Contains(pair.Key);
            switch (definition)
            {
                case ElicitRequestParams.StringSchema text:
                    fields.Add(new McpElicitationField(
                        pair.Key, McpElicitationFieldKind.Text,
                        definition.Title, definition.Description, isRequired,
                        MinLength: text.MinLength, MaxLength: text.MaxLength));
                    break;
                case ElicitRequestParams.NumberSchema number:
                    fields.Add(new McpElicitationField(
                        pair.Key, McpElicitationFieldKind.Number,
                        definition.Title, definition.Description, isRequired,
                        Minimum: number.Minimum, Maximum: number.Maximum));
                    break;
                case ElicitRequestParams.BooleanSchema:
                    fields.Add(new McpElicitationField(
                        pair.Key, McpElicitationFieldKind.Boolean,
                        definition.Title, definition.Description, isRequired,
                        Choices: ["true", "false"]));
                    break;
                case ElicitRequestParams.UntitledSingleSelectEnumSchema { Enum: { Count: > 0 } enumValues }:
                    fields.Add(new McpElicitationField(
                        pair.Key, McpElicitationFieldKind.Choice,
                        definition.Title, definition.Description, isRequired,
                        Choices: [.. enumValues.Where(v => v.Length > 0)]));
                    break;
                case ElicitRequestParams.TitledSingleSelectEnumSchema { OneOf: { Count: > 0 } options }:
                    fields.Add(new McpElicitationField(
                        pair.Key, McpElicitationFieldKind.Choice,
                        definition.Title, definition.Description, isRequired,
                        Choices: [.. options.Select(o => o.Const).Where(v => v.Length > 0)]));
                    break;
#pragma warning disable MCP9001 // schema legacy depreciado na spec 2025-11-25, mas ainda emitido por servers antigos — suporte defensivo de leitura.
                case ElicitRequestParams.LegacyTitledEnumSchema { Enum: { Count: > 0 } legacyValues }:
                    fields.Add(new McpElicitationField(
                        pair.Key, McpElicitationFieldKind.Choice,
                        definition.Title, definition.Description, isRequired,
                        Choices: [.. legacyValues.Where(v => v.Length > 0)]));
                    break;
#pragma warning restore MCP9001
                default:
                    // Multi-select, nested object/array, string-enum fora do
                    // subset, tipo desconhecido — recusa antes de interação.
                    return false;
            }
        }
        if (fields.Any(f => f is { Kind: McpElicitationFieldKind.Choice, Choices: not { Count: > 0 } }))
        {
            return false;
        }
        form = new McpElicitationForm(serverName, request.Message, fields);
        return true;
    }

    /// <summary>Valida e converte uma resposta não-branca contra as restrições
    /// do campo (comprimento, faixa numérica, tipo booleano, enum de escolhas).
    /// Devolve false quando qualquer restrição falha.</summary>
    internal static bool TryBuildFieldValue(
        McpElicitationField field, string value, out JsonElement typed)
    {
        static JsonElement Typed<T>(T v) => JsonSerializer.SerializeToElement(v);
        typed = default;
        switch (field.Kind)
        {
            case McpElicitationFieldKind.Text:
                if (field.MinLength is { } minLen && value.Length < minLen)
                {
                    return false;
                }
                if (field.MaxLength is { } maxLen && value.Length > maxLen)
                {
                    return false;
                }
                typed = Typed(value);
                return true;
            case McpElicitationFieldKind.Number:
                if (!double.TryParse(value, NumberStyles.Float,
                        CultureInfo.InvariantCulture, out var number))
                {
                    return false;
                }
                if (field.Minimum is { } min && number < min)
                {
                    return false;
                }
                if (field.Maximum is { } max && number > max)
                {
                    return false;
                }
                typed = JsonSerializer.SerializeToElement(number);
                return true;
            case McpElicitationFieldKind.Boolean:
                if (!bool.TryParse(value, out var boolean))
                {
                    return false;
                }
                typed = Typed(boolean);
                return true;
            case McpElicitationFieldKind.Choice:
                if (field.Choices is null
                    || !field.Choices.Contains(value, StringComparer.Ordinal))
                {
                    return false;
                }
                typed = Typed(value);
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Valida as respostas cruas contra os campos e monta o content tipado.
    /// Devolve false — sem content — se qualquer restrição falhar
    /// (required em branco, tipo inválido, fora de faixa/comprimento,
    /// fora do enum). Campos opcionais em branco são omitidos, nunca null.
    /// </summary>
    private static bool TryBuildContent(
        McpElicitationForm form, IReadOnlyList<string?>? answers,
        out Dictionary<string, JsonElement>? content)
    {
        content = null;
        if (answers is null || answers.Count != form.Fields.Count)
        {
            return false;
        }
        var built = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        for (var i = 0; i < form.Fields.Count; i++)
        {
            var field = form.Fields[i];
            var raw = answers[i];
            var blank = string.IsNullOrWhiteSpace(raw);
            if (blank)
            {
                if (field.Required)
                {
                    return false;
                }
                continue;
            }
            if (!TryBuildFieldValue(field, raw!.Trim(), out var typed))
            {
                return false;
            }
            built[field.Name] = typed;
        }
        content = built;
        return true;
    }

    /// <summary>
    /// Handler registrado no client: decide o desfecho sem nunca lançar —
    /// qualquer falha vira cancel/decline sem content (RF-004).
    /// </summary>
    internal static async ValueTask<ElicitResult> HandleAsync(
        string serverName, IMcpElicitationBridge bridge,
        ElicitRequestParams? request, CancellationToken ct)
    {
        static ElicitResult WithoutContent(string action) => new() { Action = action };
        try
        {
            if (request is null || !TryMapForm(serverName, request, out var form) || form is null)
            {
                return WithoutContent("decline");
            }
            McpElicitationReply reply;
            try
            {
                reply = await bridge.ElicitAsync(form, ct);
            }
            catch (OperationCanceledException)
            {
                return WithoutContent(CancelAction);
            }
            catch (Exception)
            {
                // Falha do gate nunca escapa para o loop de transporte.
                return WithoutContent(CancelAction);
            }
            return reply.Kind switch
            {
                McpElicitationReplyKind.Declined => WithoutContent("decline"),
                McpElicitationReplyKind.Cancelled => WithoutContent(CancelAction),
                _ => TryBuildContent(form, reply.Answers, out var content) && content is not null
                    ? new ElicitResult { Action = "accept", Content = content }
                    : WithoutContent("decline"),
            };
        }
        catch (Exception)
        {
            return WithoutContent(CancelAction);
        }
    }
}
