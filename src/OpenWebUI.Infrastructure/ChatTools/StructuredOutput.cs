using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Application.Interfaces;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools;

/// <summary>Contrato estruturado persistido em <see cref="ChatRun.MetaJson"/>.</summary>
/// <param name="SchemaJson">Schema JSON canônico bounded aceito pelo subset local.</param>
/// <param name="Mode"><c>permissive</c> ou <c>strict</c>.</param>
/// <param name="Attempt">Tentativa corretiva legacy de subagente.</param>
/// <param name="RetryOf">Run original legacy quando este contrato pertence a retry.</param>
/// <param name="RetryRunId">Run corretiva legacy associada à run original.</param>
public sealed record StructuredOutputContract(
    string SchemaJson, string Mode, int Attempt = 0,
    string? RetryOf = null, string? RetryRunId = null);

/// <summary>Resultado da extração/validação do output final.</summary>
/// <param name="IsValid">Indica se o output parseado satisfaz o schema.</param>
/// <param name="Output">JSON parseado intencional quando válido.</param>
/// <param name="Error">Diagnóstico estrutural seguro quando inválido.</param>
/// <param name="CanonicalJson">JSON canônico quando válido.</param>
public sealed record StructuredValidation(
    bool IsValid, JsonElement? Output, string? Error, string? CanonicalJson);

/// <summary>
/// Parser/validator local do contrato <c>output_schema</c> de subagentes
/// (SPEC-20261204-structured-subagent-output). Implementa apenas o subset
/// auditável declarado na SPEC — sem executar código nem resolver refs.
/// </summary>
public static class StructuredOutput
{
    /// <summary>Modo best-effort: output inválido permanece prosa com diagnóstico.</summary>
    public const string Permissive = "permissive";
    /// <summary>Modo estrito: uma correção interna bounded é tentada.</summary>
    public const string Strict = "strict";
    /// <summary>Chave de <see cref="ChatRun.MetaJson"/> que armazena o contrato.</summary>
    public const string ContractMetaKey = "structuredOutputContract";

    private const string AnyOfKey = "anyOf";
    private const string OneOfKey = "oneOf";
    private const string BooleanType = "boolean";
    private const string PropertiesKey = "properties";

    private static readonly HashSet<string> SupportedKeys = new(StringComparer.Ordinal)
    {
        "type", PropertiesKey, "required", "items", "enum",
        "additionalProperties", "nullable", AnyOfKey, OneOfKey,
        "$schema", "title", "description", "default", "examples",
    };

    private static readonly HashSet<string> SupportedTypes = new(StringComparer.Ordinal)
    {
        "object", "array", "string", "number", "integer", BooleanType, "null",
    };

    private static readonly string[] CompositionKeys = [AnyOfKey, OneOfKey];

    private const int MaxSchemaJsonChars = 16_384;
    private const int MaxSchemaDepth = 32;
    private const int MaxValidationErrorChars = 1_000;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Lê <c>output_schema</c>/<c>schema_mode</c> dos args da tool.</summary>
    public static bool TryReadContract(
        JsonElement args, out StructuredOutputContract? contract, out string? error)
    {
        contract = null;
        error = null;
        var hasSchema = args.TryGetProperty("output_schema", out var schema);
        var hasMode = args.TryGetProperty("schema_mode", out var modeEl);
        if (!hasSchema)
        {
            if (hasMode)
            {
                error = "schema_mode exige output_schema.";
                return false;
            }
            return true;
        }
        if (schema.ValueKind != JsonValueKind.Object)
        {
            error = "output_schema deve ser um objeto JSON Schema.";
            return false;
        }

        string? modeValue = null;
        if (hasMode)
        {
            if (modeEl.ValueKind != JsonValueKind.String)
            {
                error = "schema_mode deve ser 'permissive' ou 'strict'.";
                return false;
            }
            modeValue = modeEl.GetString();
        }
        return TryCreateContract(
            schema, modeValue, hasMode, out contract, out error);
    }

    /// <summary>Lê o contrato direto de run (<c>outputSchema</c>/<c>schemaMode</c>).</summary>
    public static bool TryReadRunContract(
        JsonElement? schema, string? schemaMode,
        out StructuredOutputContract? contract, out string? error)
    {
        contract = null;
        error = null;
        if (schema is null)
        {
            if (schemaMode is not null)
            {
                error = "schema_mode exige output_schema.";
                return false;
            }
            return true;
        }
        return TryCreateContract(
            schema.Value, schemaMode, schemaMode is not null,
            out contract, out error);
    }

    private static bool TryCreateContract(
        JsonElement schema, string? modeValue, bool hasMode,
        out StructuredOutputContract? contract, out string? error)
    {
        contract = null;
        error = null;
        if (schema.ValueKind != JsonValueKind.Object)
        {
            error = "output_schema deve ser um objeto JSON Schema.";
            return false;
        }

        var mode = Permissive;
        if (hasMode)
        {
            mode = modeValue?.Trim().ToLowerInvariant() ?? string.Empty;
            if (mode is not (Permissive or Strict))
            {
                error = "schema_mode deve ser 'permissive' ou 'strict'.";
                return false;
            }
        }

        var canonicalSchema = JsonSerializer.Serialize(schema, JsonOptions);
        if (canonicalSchema.Length > MaxSchemaJsonChars)
        {
            error = $"output_schema excede o limite de 16_384 chars ({canonicalSchema.Length}).";
            return false;
        }
        if (!ValidateSchemaSubset(schema, "$", 1, out error))
        {
            return false;
        }

        contract = new StructuredOutputContract(canonicalSchema, mode);
        return true;
    }

    /// <summary>Instrução anexada ao prompt do filho quando há schema.</summary>
    public static string BuildPromptContract(string schemaJson) => $$"""

        ## Structured output contract
        Your final answer must be only JSON conforming to the schema below.
        Return no Markdown, no code fences, no explanation and no prose before
        or after the JSON. If the task cannot be completed, still return JSON
        that satisfies the schema and explain the failure inside the schema's
        own fields.

        Schema:
        {{schemaJson}}
        """;

    /// <summary>Prompt curto da única tentativa corretiva interna.</summary>
    public static string BuildCorrectionPrompt(
        string schemaJson, string validationError, string previousOutput)
    {
        var previous = previousOutput.Length <= 2_000
            ? previousOutput
            : previousOutput[..2_000] + "…";
        return $$"""
            Your previous final answer did not satisfy the structured output contract.
            Validation error: {{validationError}}

            Return only corrected JSON conforming to the schema below. Return no
            Markdown, no code fences, no explanation and no prose.

            Schema:
            {{schemaJson}}

            Previous answer:
            {{previous}}
            """;
    }

    /// <summary>Extrai e valida o JSON final contra o subset da SPEC.</summary>
    public static StructuredValidation Validate(string? content, string schemaJson)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return new StructuredValidation(
                false, null, "output vazio — JSON ausente", null);
        }

        JsonDocument outputDoc;
        try
        {
            outputDoc = JsonDocument.Parse(content.Trim());
        }
        catch (JsonException ex)
        {
            var position = ex is { LineNumber: { } line, BytePositionInLine: { } bytePos }
                ? $"linha {line + 1}, byte {bytePos + 1}"
                : "posição desconhecida";
            return new StructuredValidation(
                false, null, $"output não é JSON válido ({position})", null);
        }

        using (outputDoc)
        {
            using var schemaDoc = JsonDocument.Parse(schemaJson);
            var errors = new List<string>();
            ValidateValue(schemaDoc.RootElement, outputDoc.RootElement, "$", errors);
            if (errors.Count > 0)
            {
                return new StructuredValidation(
                    false, null,
                    BoundedValidationError(errors), null);
            }

            return new StructuredValidation(
                true, outputDoc.RootElement.Clone(), null,
                JsonSerializer.Serialize(outputDoc.RootElement, JsonOptions));
        }
    }

    /// <summary>Grava o contrato no MetaJson da run, preservando demais chaves.</summary>
    public static void AttachContract(ChatRun run, StructuredOutputContract contract)
    {
        var meta = ReadMetaObject(run.MetaJson);
        meta[ContractMetaKey] = ContractToNode(contract);
        run.MetaJson = meta.ToJsonString();
    }

    /// <summary>Lê o contrato do MetaJson; ausente/corrompido = null.</summary>
    public static StructuredOutputContract? ReadContract(string? metaJson)
    {
        if (string.IsNullOrWhiteSpace(metaJson))
        {
            return null;
        }
        try
        {
            if (JsonNode.Parse(metaJson) is not JsonObject meta
                || meta[ContractMetaKey] is not JsonObject node
                || node["schema"] is not { } schemaNode)
            {
                return null;
            }
            var mode = node["mode"]?.GetValue<string>() ?? Permissive;
            var attempt = node["attempt"]?.GetValue<int>() ?? 0;
            return new StructuredOutputContract(
                schemaNode.ToJsonString(), mode, attempt,
                node["retryOf"]?.GetValue<string>(),
                node["retryRunId"]?.GetValue<string>());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Marca a run corretiva no contrato da run original.</summary>
    public static void AttachRetryRunId(ChatRun run, string retryRunId)
    {
        var contract = ReadContract(run.MetaJson);
        if (contract is null)
        {
            return;
        }
        AttachContract(run, contract with { RetryRunId = retryRunId });
    }

    private static readonly SemaphoreSlim RetryGate = new(1, 1);

    /// <summary>
    /// Cria (ou reutiliza) a única run corretiva de uma child cujo output não
    /// validou. A correção fica no mesmo chat e preserva as mensagens do
    /// request original + o output inválido, sem depender de migration.
    /// </summary>
    public static async Task<ChatRun?> GetOrCreateRetryAsync(
        AppDbContext db, IChatRunDispatcher dispatcher, string runId,
        string validationError, CancellationToken ct,
        RunEventWriter? events = null)
    {
        // Max-one-retry também sob colheitas concorrentes; a criação é rara
        // e curta, então um gate global simples evita corrida sem reter mapas.
        await RetryGate.WaitAsync(ct);
        try
        {
            return await GetOrCreateRetryCoreAsync(
                db, dispatcher, runId, validationError, ct, events);
        }
        finally
        {
            RetryGate.Release();
        }
    }

    /// <summary>
    /// Obtém os dados de or criação retry core de forma assíncrona.
    /// </summary>
    private static async Task<ChatRun?> GetOrCreateRetryCoreAsync(
        AppDbContext db, IChatRunDispatcher dispatcher, string runId,
        string validationError, CancellationToken ct,
        RunEventWriter? events)
    {
        var run = await db.ChatRuns
            .FirstOrDefaultAsync(r => r.Id == runId, ct);
        if (run is null)
        {
            return null;
        }
        var contract = ReadContract(run.MetaJson);
        if (contract is null || contract.Attempt > 0)
        {
            return null;
        }
        if (contract.RetryRunId is { } existing)
        {
            return await db.ChatRuns.AsNoTracking()
                .FirstOrDefaultAsync(r => r.Id == existing, ct);
        }

        ChatCompletionRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<ChatCompletionRequest>(
                run.RequestJson, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
        if (request is null)
        {
            return null;
        }

        var chat = await db.Chats.Include(c => c.Messages)
            .FirstOrDefaultAsync(c => c.Id == run.ChatId, ct);
        if (chat is null)
        {
            return null;
        }

        var invalidOutput = run.PartialContent ?? string.Empty;
        var correction = BuildCorrectionPrompt(
            contract.SchemaJson, validationError, invalidOutput);
        var messages = request.Messages.ToList();
        if (invalidOutput.Length > 0)
        {
            messages.Add(new ChatCompletionMessage("assistant", invalidOutput));
        }
        messages.Add(new ChatCompletionMessage("user", correction));

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var retry = new ChatRun
        {
            ChatId = run.ChatId,
            UserId = run.UserId,
            Model = run.Model,
            RequestJson = JsonSerializer.Serialize(
                request with { Messages = messages, ToolIds = [] }, JsonOptions),
            ParentRunId = run.ParentRunId,
            CreatedAt = now,
        };
        AttachContract(retry, contract with
        {
            Attempt = contract.Attempt + 1,
            RetryOf = run.Id,
            RetryRunId = null,
        });
        db.ChatRuns.Add(retry);

        // Constraints de delegação são por run: sem copiar o prefixo kv, a
        // retentativa ficaria mais permissiva que a execução que falhou.
        var constraints = await db.ConfigEntries.AsNoTracking()
            .Where(e => e.Key.StartsWith($"r:{run.Id}:agent."))
            .ToListAsync(ct);
        foreach (var constraint in constraints)
        {
            db.ConfigEntries.Add(new ConfigEntry
            {
                Key = $"r:{retry.Id}:agent.{constraint.Key[($"r:{run.Id}:agent.".Length)..]}",
                ValueJson = constraint.ValueJson,
                UpdatedAt = now,
            });
        }

        var correctionMessage = new ChatMessage
        {
            ChatId = chat.Id,
            Role = "user",
            Content = correction,
            Position = chat.Messages.Count == 0
                ? 0 : chat.Messages.Max(m => m.Position) + 1,
            Timestamp = now,
            ParentId = BranchService.ResolveLeaf(chat)?.Id,
        };
        chat.Messages.Add(correctionMessage);
        chat.LeafMessageId = correctionMessage.Id;
        chat.UpdatedAt = now;
        AttachRetryRunId(run, retry.Id);
        await db.SaveChangesAsync(ct);

        if (!dispatcher.Enqueue(retry.Id))
        {
            var fromStatus = retry.Status;
            retry.Status = ChatRunStatus.Failed;
            retry.Error = "fila de runs cheia";
            await db.SaveChangesAsync(ct);
            if (events is not null)
            {
                await events.AppendRunStateAsync(
                    retry.Id, fromStatus, ChatRunStatus.Failed,
                    "system", "structured_retry_queue_full", CancellationToken.None);
            }
            return null;
        }
        return retry;
    }

    /// <summary>
    /// Lê os dados de meta object.
    /// </summary>
    private static JsonObject ReadMetaObject(string? metaJson)
    {
        if (!string.IsNullOrWhiteSpace(metaJson))
        {
            try
            {
                if (JsonNode.Parse(metaJson) is JsonObject existing)
                {
                    return existing;
                }
            }
            catch (JsonException)
            {
                // Meta corrompido não pode derrubar a finalização da run.
            }
        }
        return new JsonObject();
    }

    /// <summary>
    /// Converte um contrato de saída estruturada em nó de schema.
    /// </summary>
    private static JsonObject ContractToNode(StructuredOutputContract contract)
    {
        var node = new JsonObject
        {
            ["schema"] = JsonNode.Parse(contract.SchemaJson),
            ["mode"] = contract.Mode,
            ["attempt"] = contract.Attempt,
        };
        if (contract.RetryOf is not null)
        {
            node["retryOf"] = contract.RetryOf;
        }
        if (contract.RetryRunId is not null)
        {
            node["retryRunId"] = contract.RetryRunId;
        }
        return node;
    }

    /// <summary>Diagnóstico estrutural bounded: paths + tipos, nunca valores do output.</summary>
    private static string BoundedValidationError(IReadOnlyList<string> errors)
    {
        var joined = string.Join("; ", errors.Take(5));
        return joined.Length <= MaxValidationErrorChars
            ? joined
            : joined[..MaxValidationErrorChars] + "…";
    }

    /// <summary>
    /// Valida esquema subset.
    /// </summary>
    private static bool ValidateSchemaSubset(
        JsonElement schema, string path, int depth, out string? error)
    {
        error = null;
        if (depth > MaxSchemaDepth)
        {
            error = $"{path}: profundidade máxima de 32 níveis excedida.";
            return false;
        }
        if (schema.ValueKind != JsonValueKind.Object)
        {
            error = $"{path}: schema deve ser objeto.";
            return false;
        }

        foreach (var prop in schema.EnumerateObject())
        {
            if (!SupportedKeys.Contains(prop.Name))
            {
                error = $"{path}: keyword '{prop.Name}' fora do subconjunto suportado.";
                return false;
            }
        }

        if (!ValidateScalarKeywords(schema, path, out error))
        {
            return false;
        }
        return ValidateNestedSchemas(schema, path, depth, out error)
            && ValidateCompositions(schema, path, depth, out error);
    }

    /// <summary>Valida os aninhados estruturais do schema: properties como
    /// objeto com cada filho validado, items e additionalProperties (quando
    /// schema e não booleano) recursivamente.</summary>
    private static bool ValidateNestedSchemas(
        JsonElement schema, string path, int depth, out string? error)
    {
        if (schema.TryGetProperty(PropertiesKey, out var properties))
        {
            if (properties.ValueKind != JsonValueKind.Object)
            {
                error = $"{path}.properties: deve ser objeto.";
                return false;
            }
            foreach (var child in properties.EnumerateObject())
            {
                if (!ValidateSchemaSubset(
                    child.Value, $"{path}.properties.{child.Name}", depth + 1, out error))
                {
                    return false;
                }
            }
        }
        if (schema.TryGetProperty("items", out var items)
            && !ValidateSchemaSubset(items, $"{path}.items", depth + 1, out error))
        {
            return false;
        }
        if (schema.TryGetProperty("additionalProperties", out var additional)
            && additional.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            && !ValidateSchemaSubset(additional, $"{path}.additionalProperties", depth + 1, out error))
        {
            return false;
        }
        error = null;
        return true;
    }

    /// <summary>Valida as keywords escalares do subconjunto (type, nullable,
    /// required, enum) sem descer na estrutura.</summary>
    private static bool ValidateScalarKeywords(
        JsonElement schema, string path, out string? error)
    {
        error = null;
        if (schema.TryGetProperty("type", out var type)
            && !ValidateTypeKeyword(type, path, out error))
        {
            return false;
        }
        if (schema.TryGetProperty("nullable", out var nullable)
            && nullable.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            error = $"{path}.nullable: deve ser boolean.";
            return false;
        }
        if (schema.TryGetProperty("required", out var required)
            && !ValidateStringArray(required, $"{path}.required", out error))
        {
            return false;
        }
        if (schema.TryGetProperty("enum", out var enumEl)
            && (enumEl.ValueKind != JsonValueKind.Array
                || !enumEl.EnumerateArray().Any()))
        {
            error = $"{path}.enum: deve ser array não vazio.";
            return false;
        }
        return true;
    }

    /// <summary>Valida as composições (allOf/anyOf/oneOf) — arrays não vazios
    /// cujos itens são schemas válidos do subconjunto.</summary>
    private static bool ValidateCompositions(
        JsonElement schema, string path, int depth, out string? error)
    {
        error = null;
        foreach (var key in CompositionKeys)
        {
            if (!schema.TryGetProperty(key, out var composition))
            {
                continue;
            }
            if (composition.ValueKind != JsonValueKind.Array
                || !composition.EnumerateArray().Any())
            {
                error = $"{path}.{key}: deve ser array não vazio.";
                return false;
            }
            var index = 0;
            foreach (var child in composition.EnumerateArray())
            {
                if (!ValidateSchemaSubset(child, $"{path}.{key}[{index++}]", depth + 1, out error))
                {
                    return false;
                }
            }
        }
        return true;
    }

    /// <summary>
    /// Valida tipo keyword.
    /// </summary>
    private static bool ValidateTypeKeyword(
        JsonElement type, string path, out string? error)
    {
        error = null;
        if (type.ValueKind == JsonValueKind.String)
        {
            if (SupportedTypes.Contains(type.GetString() ?? string.Empty))
            {
                return true;
            }
            error = $"{path}.type: tipo não suportado.";
            return false;
        }
        if (type.ValueKind == JsonValueKind.Array
            && type.EnumerateArray().Any()
            && type.EnumerateArray().All(x =>
                x.ValueKind == JsonValueKind.String
                && SupportedTypes.Contains(x.GetString() ?? string.Empty)))
        {
            return true;
        }
        error = $"{path}.type: deve ser string ou array de tipos suportados.";
        return false;
    }

    /// <summary>
    /// Valida cadeia de caracteres array.
    /// </summary>
    private static bool ValidateStringArray(
        JsonElement value, string path, out string? error)
    {
        error = null;
        if (value.ValueKind == JsonValueKind.Array
            && value.EnumerateArray().All(x => x.ValueKind == JsonValueKind.String))
        {
            return true;
        }
        error = $"{path}: deve ser array de strings.";
        return false;
    }

    /// <summary>Conta quantos schemas de cada composição (anyOf/oneOf/allOf)
    /// o valor satisfaz e registra erro quando a cardinalidade falha.</summary>
    private static void ValidateCompositionMatches(
        JsonElement schema, JsonElement value, string path, List<string> errors)
    {
        foreach (var key in CompositionKeys)
        {
            if (!schema.TryGetProperty(key, out var composition))
            {
                continue;
            }
            var matches = 0;
            foreach (var child in composition.EnumerateArray())
            {
                var childErrors = new List<string>();
                ValidateValue(child, value, path, childErrors);
                if (childErrors.Count == 0)
                {
                    matches++;
                }
            }
            if (key == AnyOfKey && matches == 0)
            {
                errors.Add($"{path}: não corresponde a nenhum schema de anyOf");
            }
            if (key == OneOfKey && matches != 1)
            {
                errors.Add($"{path}: corresponde a {matches} schemas de oneOf (esperado 1)");
            }
        }
    }

    /// <summary>
    /// Valida valor.
    /// </summary>
    private static void ValidateValue(
        JsonElement schema, JsonElement value, string path, List<string> errors)
    {
        if (Nullable(schema) && value.ValueKind == JsonValueKind.Null)
        {
            return;
        }
        ValidateCompositionMatches(schema, value, path, errors);

        if (schema.TryGetProperty("type", out var type)
            && !TypeMatches(type, value, Nullable(schema)))
        {
            errors.Add($"{path}: tipo '{Describe(value)}' não corresponde ao schema");
            return;
        }
        if (schema.TryGetProperty("enum", out var enumEl)
            && !enumEl.EnumerateArray().Any(x => JsonDeepEquals(x, value)))
        {
            errors.Add($"{path}: valor não está em enum");
        }

        if (value.ValueKind == JsonValueKind.Object)
        {
            ValidateObject(schema, value, path, errors);
        }
        if (value.ValueKind == JsonValueKind.Array
            && schema.TryGetProperty("items", out var items))
        {
            var index = 0;
            foreach (var item in value.EnumerateArray())
            {
                ValidateValue(items, item, $"{path}[{index++}]", errors);
            }
        }
    }

    /// <summary>
    /// Valida object.
    /// </summary>
    private static void ValidateObject(
        JsonElement schema, JsonElement value, string path, List<string> errors)
    {
        var present = value.EnumerateObject().Select(p => p.Name).ToHashSet();
        if (schema.TryGetProperty("required", out var required))
        {
            foreach (var name in required.EnumerateArray().Select(x => x.GetString()!))
            {
                if (!present.Contains(name))
                {
                    errors.Add($"{path}: propriedade required '{name}' ausente");
                }
            }
        }

        var declared = new HashSet<string>(StringComparer.Ordinal);
        if (schema.TryGetProperty(PropertiesKey, out var properties))
        {
            foreach (var prop in properties.EnumerateObject())
            {
                declared.Add(prop.Name);
                if (value.TryGetProperty(prop.Name, out var child))
                {
                    ValidateValue(prop.Value, child, $"{path}.{prop.Name}", errors);
                }
            }
        }

        ValidateAdditionalProperties(schema, value, path, declared, errors);
    }

    /// <summary>Valida as propriedades não declaradas contra
    /// additionalProperties: false rejeita todas, objeto valida cada valor
    /// recursivamente, ausente/booleano true permite.</summary>
    private static void ValidateAdditionalProperties(
        JsonElement schema, JsonElement value, string path,
        HashSet<string> declared, List<string> errors)
    {
        if (!schema.TryGetProperty("additionalProperties", out var additional))
        {
            return;
        }
        foreach (var prop in value.EnumerateObject())
        {
            if (declared.Contains(prop.Name))
            {
                continue;
            }
            if (additional.ValueKind == JsonValueKind.False)
            {
                errors.Add($"{path}.{prop.Name}: additionalProperties não permitida");
            }
            else if (additional.ValueKind == JsonValueKind.Object)
            {
                ValidateValue(additional, prop.Value, $"{path}.{prop.Name}", errors);
            }
        }
    }

    /// <summary>
    /// Verifica a condição associada a nullable.
    /// </summary>
    private static bool Nullable(JsonElement schema) =>
        schema.TryGetProperty("nullable", out var nullable)
        && nullable.ValueKind == JsonValueKind.True;

    /// <summary>
    /// Verifica a condição associada a tipo matches.
    /// </summary>
    private static bool TypeMatches(JsonElement type, JsonElement value, bool nullable)
    {
        var types = type.ValueKind == JsonValueKind.Array
            ? type.EnumerateArray().Select(x => x.GetString()!).ToList()
            : [type.GetString()!];
        if (nullable && value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }
        return types.Any(t => t switch
        {
            "object" => value.ValueKind == JsonValueKind.Object,
            "array" => value.ValueKind == JsonValueKind.Array,
            "string" => value.ValueKind == JsonValueKind.String,
            BooleanType => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "null" => value.ValueKind == JsonValueKind.Null,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number && IsInteger(value),
            _ => false,
        });
    }

    /// <summary>
    /// Verifica se integer atende à condição esperada.
    /// </summary>
    private static bool IsInteger(JsonElement value) =>
        value.TryGetDecimal(out var number) && number == decimal.Truncate(number);

    /// <summary>
    /// Descreve a operação.
    /// </summary>
    private static string Describe(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => "object",
        JsonValueKind.Array => "array",
        JsonValueKind.String => "string",
        JsonValueKind.Number => "number",
        JsonValueKind.True => BooleanType,
        JsonValueKind.False => BooleanType,
        JsonValueKind.Null => "null",
        _ => "undefined",
    };

    /// <summary>
    /// Verifica a condição associada a JSON deep equals.
    /// </summary>
    private static bool JsonDeepEquals(JsonElement left, JsonElement right)
    {
        if (left.ValueKind == JsonValueKind.Number
            && right.ValueKind == JsonValueKind.Number
            && left.TryGetDecimal(out var ln)
            && right.TryGetDecimal(out var rn))
        {
            return ln == rn;
        }
        if (left.ValueKind != right.ValueKind)
        {
            return false;
        }
        return left.ValueKind switch
        {
            JsonValueKind.Object => ObjectDeepEquals(left, right),
            JsonValueKind.Array => left.EnumerateArray().SequenceEqual(
                right.EnumerateArray(), new JsonElementComparer()),
            JsonValueKind.String => left.GetString() == right.GetString(),
            JsonValueKind.Number => left.GetRawText() == right.GetRawText(),
            _ => true,
        };
    }

    /// <summary>
    /// Verifica a condição associada a object deep equals.
    /// </summary>
    private static bool ObjectDeepEquals(JsonElement left, JsonElement right)
    {
        var leftProps = left.EnumerateObject().ToList();
        var rightProps = right.EnumerateObject().ToList();
        if (leftProps.Count != rightProps.Count)
        {
            return false;
        }
        return leftProps.All(lp => rightProps.Any(rp =>
            rp.Name == lp.Name && JsonDeepEquals(lp.Value, rp.Value)));
    }

    private sealed class JsonElementComparer : IEqualityComparer<JsonElement>
    {
        /// <summary>
        /// Determina se a instância atual é igual ao objeto informado.
        /// </summary>
        public bool Equals(JsonElement x, JsonElement y) => JsonDeepEquals(x, y);
        /// <summary>
        /// Retorna o código hash da instância.
        /// </summary>
        public int GetHashCode(JsonElement obj) =>
            StringComparer.Ordinal.GetHashCode(obj.GetRawText());
    }
}
