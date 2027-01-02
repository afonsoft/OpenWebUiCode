using System.Text.Json;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// SPEC-20261229-fusion-dynamic-routing (J3): extração estrutural de
/// métricas de runs filhas de eval — custo/delegação/switch/review/cache
/// a partir do MetaJson persistido e dos eventos duráveis da run, nunca
/// de prosa. Campos ausentes (provider sem reporte) degradam para null
/// em vez de zero fabricado.
/// </summary>
public static class FusionEvalMetrics
{
    /// <summary>Métricas estruturais de uma única run filha.</summary>
    public sealed record RunMetrics(
        long? BillableInputTokens,
        long? BillableOutputTokens,
        double? CostUsd,
        long CachedTokens,
        long CacheWriteTokens,
        int Delegations,
        int Switches,
        int ReviewNudges,
        int AuxiliaryCalls);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>Extrai os contadores estruturais da run. MetaJson null ou
    /// malformado degrada para contadores zero/null — nunca lança.</summary>
    public static RunMetrics Extract(
        string? metaJson,
        IEnumerable<(string Type, string PayloadJson)> events)
    {
        long? billableIn = null;
        long? billableOut = null;
        double? costUsd = null;
        long cached = 0;
        long cacheWrite = 0;
        var auxCalls = 0;
        long auxBillableIn = 0;
        long auxBillableOut = 0;
        var auxReported = false;

        if (metaJson is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(metaJson);
                var root = doc.RootElement;
                if (root.TryGetProperty("billableInputTokens", out var bi)
                    && bi.TryGetInt64(out var biVal))
                {
                    billableIn = biVal;
                }
                if (root.TryGetProperty("billableOutputTokens", out var bo)
                    && bo.TryGetInt64(out var boVal))
                {
                    billableOut = boVal;
                }
                if (root.TryGetProperty("costUsd", out var cu)
                    && cu.ValueKind is JsonValueKind.Number)
                {
                    costUsd = cu.GetDouble();
                }
                if (root.TryGetProperty("perStep", out var perStep)
                    && perStep.ValueKind is JsonValueKind.Array)
                {
                    foreach (var step in perStep.EnumerateArray())
                    {
                        if (step.TryGetProperty("cachedTokens", out var c)
                            && c.TryGetInt64(out var cVal))
                        {
                            cached += cVal;
                        }
                        if (step.TryGetProperty("cacheWriteTokens", out var cw)
                            && cw.TryGetInt64(out var cwVal))
                        {
                            cacheWrite += cwVal;
                        }
                    }
                }
                if (root.TryGetProperty("auxiliary", out var aux)
                    && aux.ValueKind is JsonValueKind.Array)
                {
                    foreach (var entry in aux.EnumerateArray())
                    {
                        auxCalls++;
                        if (entry.TryGetProperty("billableInputTokens", out var abi)
                            && abi.TryGetInt64(out var abiVal))
                        {
                            auxBillableIn += abiVal;
                            auxReported = true;
                        }
                        if (entry.TryGetProperty("billableOutputTokens", out var abo)
                            && abo.TryGetInt64(out var aboVal))
                        {
                            auxBillableOut += aboVal;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Meta malformado — cobertura desconhecida, não erro.
            }
        }

        // RF-008: auxiliares reportadas somam ao total billable da run —
        // são chamadas controladas pela run e parte do custo real.
        if (auxReported)
        {
            billableIn = (billableIn ?? 0) + auxBillableIn;
            billableOut = (billableOut ?? 0) + auxBillableOut;
        }

        var delegations = 0;
        var switches = 0;
        var reviewNudges = 0;
        foreach (var (type, payload) in events)
        {
            if (type == "fusion_review_gate")
            {
                reviewNudges++;
                continue;
            }
            if (type != "routing_decision")
            {
                continue;
            }
            var action = ReadAction(payload);
            if (action is null)
            {
                continue;
            }
            if (action.Contains("select", StringComparison.OrdinalIgnoreCase)
                && action.Contains("child", StringComparison.OrdinalIgnoreCase))
            {
                delegations++;
            }
            else if (action.Contains("switch", StringComparison.OrdinalIgnoreCase)
                || action.Contains("escalat", StringComparison.OrdinalIgnoreCase))
            {
                switches++;
            }
        }

        return new RunMetrics(
            billableIn, billableOut, costUsd, cached, cacheWrite,
            delegations, switches, reviewNudges, auxCalls);
    }

    private static string? ReadAction(string payloadJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            // O payload durável pode aninhar o corpo sob chaves de envelope —
            // procurar action/status no nível raiz e um nível abaixo.
            if (TryReadAction(doc.RootElement, out var action))
            {
                return action;
            }
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind is JsonValueKind.Object
                    && TryReadAction(prop.Value, out var nested))
                {
                    return nested;
                }
            }
        }
        catch (JsonException)
        {
            return null;
        }
        return null;
    }

    private static bool TryReadAction(JsonElement el, out string? action)
    {
        action = null;
        if (el.ValueKind is not JsonValueKind.Object)
        {
            return false;
        }
        if (el.TryGetProperty("action", out var a) && a.ValueKind is JsonValueKind.String)
        {
            action = a.GetString();
            return true;
        }
        if (el.TryGetProperty("status", out var st) && st.ValueKind is JsonValueKind.String)
        {
            action = st.GetString();
            return true;
        }
        return false;
    }

    /// <summary>Modo fusionRouter de um EvalRun a partir do ParamsJson —
    /// "default" quando ausente (run pré-J3 ou sem params).</summary>
    public static string ModeOf(string? paramsJson)
    {
        if (paramsJson is null)
        {
            return "default";
        }
        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(
                paramsJson, JsonOptions);
            return dict is not null
                && dict.TryGetValue("fusionRouter", out var mode)
                ? mode
                : "default";
        }
        catch (JsonException)
        {
            return "default";
        }
    }
}
