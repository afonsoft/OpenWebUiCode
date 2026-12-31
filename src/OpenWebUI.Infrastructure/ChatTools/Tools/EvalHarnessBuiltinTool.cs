using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Infrastructure.ChatTools.Tools;

/// <summary>
/// <c>builtin:eval_harness</c> — acesso controlado ao harness de evals do
/// usuário: cria datasets/casos, agenda runs e lê status/resultados/compare.
/// Todas as operações são owner-scoped pelo usuário da run; <c>create_run</c>
/// é potencialmente custoso e pode executar o toolset escolhido, por isso a
/// tool inteira é fail-closed (<see cref="ApprovalTier.Exec"/>).
/// </summary>
public sealed class EvalHarnessBuiltinTool(AppDbContext db, ConfigService config)
    : IBuiltinChatTool, IBuiltinExplicitApprovalTool
{
    private const int MaxCasesPerCall = 50;
    private const int MaxResults = 100;
    private const int MaxTextChars = 12_000;
    private const int MaxPromptChars = 20_000;
    private const int MaxRubricChars = 10_000;
    private const int MaxNameChars = 160;
    private const int MaxDescriptionChars = 1_000;
    private const int MaxExpectedChars = 4_000;
    private const int MaxListStringChars = 200;

    private static readonly HashSet<string> Graders =
        ["exact", "contains", "regex", "rubric", "trajectory"];

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public string Name => "eval_harness";

    /// <inheritdoc />
    public string Description =>
        "Operate this user's agent evaluation harness — op: create_dataset | create_run | run_status | results | compare | list_datasets | list_runs. Use it to turn historical bugs or review examples into small datasets, run controlled evaluations, and inspect pass@k/score/cost evidence. create_run can consume billable model usage and execute the selected target toolset.";

    /// <inheritdoc />
    public string ParametersJson => """
        {
          "type": "object",
          "properties": {
            "op": {
              "type": "string",
              "enum": ["create_dataset", "create_run", "run_status", "results", "compare", "list_datasets", "list_runs"]
            },
            "name": {"type": "string", "description": "Dataset name for create_dataset."},
            "description": {"type": "string"},
            "tags": {"type": "array", "items": {"type": "string"}},
            "cases": {
              "type": "array",
              "description": "Inline eval cases for create_dataset (max 50).",
              "items": {
                "type": "object",
                "properties": {
                  "prompt": {"type": "string"},
                  "expected": {"type": "string"},
                  "grader": {"type": "string", "enum": ["exact", "contains", "regex", "rubric", "trajectory"]},
                  "rubric": {"type": "string"},
                  "expectTools": {"type": "array", "items": {"type": "string"}},
                  "forbidTools": {"type": "array", "items": {"type": "string"}},
                  "maxSteps": {"type": "integer"}
                },
                "required": ["prompt"]
              }
            },
            "datasetId": {"type": "string"},
            "modelId": {"type": "string"},
            "agent": {"type": "string"},
            "toolset": {"type": "array", "items": {"type": "string"}},
            "k": {"type": "integer"},
            "concurrency": {"type": "integer"},
            "runId": {"type": "string"},
            "baseline": {"type": "string", "description": "Baseline run id or baseline name for compare."}
          },
          "required": ["op"]
        }
        """;

    /// <inheritdoc />
    public ApprovalTier Tier => ApprovalTier.Exec;

    /// <inheritdoc />
    public bool RequiresExplicitApproval(JsonElement args) =>
        string.Equals(ReadString(args, "op"), "create_run", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public async Task<string?> DescribeExplicitApprovalAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        if (!RequiresExplicitApproval(args))
        {
            return null;
        }
        var datasetId = ReadString(args, "datasetId");
        var modelId = ReadString(args, "modelId") ?? "?";
        var requestedK = Math.Max(1, ReadInt(args, "k") ?? 1);
        var ownsDataset = !string.IsNullOrWhiteSpace(datasetId)
            && await db.EvalDatasets.AsNoTracking()
                .AnyAsync(d => d.Id == datasetId && d.UserId == context.UserId, ct);
        var caseCount = !ownsDataset
            ? 0
            : await db.EvalCases.AsNoTracking()
                .CountAsync(c => c.DatasetId == datasetId, ct);
        var totalJobs = caseCount * requestedK;
        var agent = ReadString(args, "agent") ?? "default";
        var toolset = ReadStringArray(args, "toolset");
        var toolsSummary = toolset.Count == 0
            ? "default"
            : string.Join(",", toolset.Take(5).Select(SingleLine))
                + (toolset.Count > 5 ? $",+{toolset.Count - 5}" : string.Empty);
        return "eval create_run: "
            + $"{caseCount} cases × k={requestedK} = {totalJobs} model executions; "
            + $"modelId={SingleLine(modelId)}; agent={SingleLine(agent)}; toolset={toolsSummary}";
    }

    private static string SingleLine(string value)
    {
        var clean = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length <= 120 ? clean : clean[..120];
    }

    /// <summary>
    /// Executa a operação principal de forma assíncrona.
    /// </summary>
    public async Task<BuiltinToolResult> ExecuteAsync(
        JsonElement args, BuiltinToolContext context, CancellationToken ct)
    {
        var op = ReadString(args, "op")?.ToLowerInvariant();
        return op switch
        {
            "create_dataset" => await CreateDatasetAsync(args, context.UserId, ct),
            "create_run" => await CreateRunAsync(args, context.UserId, ct),
            "run_status" => await RunStatusAsync(args, context.UserId, ct),
            "results" => await ResultsAsync(args, context.UserId, ct),
            "compare" => await CompareAsync(args, context.UserId, ct),
            "list_datasets" => await ListDatasetsAsync(context.UserId, ct),
            "list_runs" => await ListRunsAsync(context.UserId, ct),
            _ => new BuiltinToolResult(
                "op deve ser create_dataset|create_run|run_status|results|compare|list_datasets|list_runs."),
        };
    }

    private static (List<EvalCaseInput> Parsed, string? Error) ParseCaseArray(JsonElement casesEl)
    {
        var parsed = new List<EvalCaseInput>();
        var index = 0;
        foreach (var item in casesEl.EnumerateArray())
        {
            index++;
            var input = ParseCase(item);
            if (input.Error is not null)
            {
                return (parsed, $"error: case {index}: {input.Error}");
            }
            parsed.Add(input.Case!);
        }

        return (parsed, null);
    }

    private async Task<BuiltinToolResult> CreateDatasetAsync(
        JsonElement args, string userId, CancellationToken ct)
    {
        var name = ReadString(args, "name")?.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            return new BuiltinToolResult("error: name obrigatório.");
        }
        if (name.Length > MaxNameChars)
        {
            return new BuiltinToolResult($"error: name excede {MaxNameChars} chars.");
        }
        if (!args.TryGetProperty("cases", out var casesEl)
            || casesEl.ValueKind != JsonValueKind.Array)
        {
            return new BuiltinToolResult("error: cases deve ser um array.");
        }
        if (casesEl.GetArrayLength() == 0)
        {
            return new BuiltinToolResult("error: cases não pode ser vazio.");
        }
        if (casesEl.GetArrayLength() > MaxCasesPerCall)
        {
            return new BuiltinToolResult(
                $"error: cases excede o limite de {MaxCasesPerCall} por chamada.");
        }

        var (parsed, casesError) = ParseCaseArray(casesEl);
        if (casesError is not null)
        {
            return new BuiltinToolResult(casesError);
        }

        var description = ReadString(args, "description");
        if (description?.Length > MaxDescriptionChars)
        {
            return new BuiltinToolResult(
                $"error: description excede {MaxDescriptionChars} chars.");
        }
        var tags = ReadStringArray(args, "tags");
        if (tags.Any(tag => tag.Length > MaxListStringChars))
        {
            return new BuiltinToolResult(
                $"error: tag excede {MaxListStringChars} chars.");
        }
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var dataset = new EvalDataset
        {
            UserId = userId,
            Name = name,
            Description = description,
            TagsJson = JsonSerializer.Serialize(tags, JsonOptions),
            CreatedAt = now,
        };
        db.EvalDatasets.Add(dataset);
        foreach (var input in parsed)
        {
            db.EvalCases.Add(new EvalCase
            {
                DatasetId = dataset.Id,
                Prompt = input.Prompt!,
                Expected = input.Expected,
                Grader = input.Grader ?? "exact",
                Rubric = input.Rubric,
                ExpectToolsJson = input.ExpectTools is { Count: > 0 }
                    ? JsonSerializer.Serialize(input.ExpectTools, JsonOptions)
                    : null,
                ForbidToolsJson = input.ForbidTools is { Count: > 0 }
                    ? JsonSerializer.Serialize(input.ForbidTools, JsonOptions)
                    : null,
                MaxSteps = input.MaxSteps,
                CreatedAt = now,
            });
        }
        await db.SaveChangesAsync(ct);
        var text = $"datasetId={dataset.Id} name=\"{name}\" cases={parsed.Count}";
        return new BuiltinToolResult(text, new
        {
            datasetId = dataset.Id,
            name,
            cases = parsed.Count,
        });
    }

    private async Task<BuiltinToolResult> CreateRunAsync(
        JsonElement args, string userId, CancellationToken ct)
    {
        var datasetId = ReadString(args, "datasetId");
        var modelId = ReadString(args, "modelId");
        if (string.IsNullOrWhiteSpace(datasetId))
        {
            return new BuiltinToolResult("error: datasetId obrigatório.");
        }
        if (string.IsNullOrWhiteSpace(modelId))
        {
            return new BuiltinToolResult("error: modelId obrigatório.");
        }
        var dataset = await db.EvalDatasets.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == datasetId && d.UserId == userId, ct);
        if (dataset is null)
        {
            return new BuiltinToolResult("error: dataset not found.");
        }
        var maxK = await config.GetAsync(EvalRunnerService.MaxKKey, 5, ct);
        var requestedK = ReadInt(args, "k") ?? 1;
        if (requestedK > maxK)
        {
            return new BuiltinToolResult($"error: k > MaxK ({maxK}).");
        }
        if (requestedK < 1)
        {
            return new BuiltinToolResult("error: k deve ser >= 1.");
        }
        var caseCount = await db.EvalCases.CountAsync(c => c.DatasetId == dataset.Id, ct);
        if (caseCount == 0)
        {
            return new BuiltinToolResult("error: dataset sem casos.");
        }
        var maxConcurrency = await config.GetAsync(
            EvalRunnerService.MaxConcurrencyKey, 2, ct);
        if (modelId.Length > MaxListStringChars)
        {
            return new BuiltinToolResult(
                $"error: modelId excede {MaxListStringChars} chars.");
        }
        var agent = ReadString(args, "agent");
        if (agent?.Length > MaxListStringChars)
        {
            return new BuiltinToolResult(
                $"error: agent excede {MaxListStringChars} chars.");
        }
        var toolset = ReadStringArray(args, "toolset");
        if (toolset.Any(tool => tool.Length > MaxListStringChars))
        {
            return new BuiltinToolResult(
                $"error: toolset entry excede {MaxListStringChars} chars.");
        }
        var run = new EvalRun
        {
            DatasetId = dataset.Id,
            UserId = userId,
            ModelId = modelId,
            AgentName = agent,
            ToolsetJson = toolset.Count > 0
                ? JsonSerializer.Serialize(toolset, JsonOptions)
                : null,
            K = requestedK,
            Concurrency = Math.Clamp(ReadInt(args, "concurrency") ?? 2, 1, maxConcurrency),
            TotalJobs = caseCount * requestedK,
        };
        db.EvalRuns.Add(run);
        await db.SaveChangesAsync(ct);
        var text = $"runId={run.Id} status={run.Status} totalJobs={run.TotalJobs} "
            + $"k={run.K} concurrency={run.Concurrency}";
        return new BuiltinToolResult(text, new
        {
            runId = run.Id,
            run.Status,
            run.TotalJobs,
            run.K,
            run.Concurrency,
        });
    }

    private async Task<BuiltinToolResult> RunStatusAsync(
        JsonElement args, string userId, CancellationToken ct)
    {
        var run = await OwnRunAsync(args, userId, ct);
        if (run is null)
        {
            return new BuiltinToolResult("error: run not found.");
        }
        var metrics = await BuildRunMetricsAsync(run, ct);
        var text = $"runId={run.Id} status={run.Status} totalJobs={run.TotalJobs} "
            + $"doneJobs={run.DoneJobs} passAtK={Fmt(metrics.PassAtK)} "
            + $"meanScore={Fmt(metrics.MeanScore)} costUsd={Fmt(metrics.CostUsd)}";
        if (run.Error is not null)
        {
            text += $" error=\"{run.Error}\"";
        }
        return new BuiltinToolResult(text, new
        {
            runId = run.Id,
            run.DatasetId,
            run.ModelId,
            run.AgentName,
            run.K,
            run.Concurrency,
            run.Status,
            run.TotalJobs,
            run.DoneJobs,
            metrics.PassAtK,
            metrics.MeanScore,
            metrics.CostUsd,
            metrics.ResultCount,
        });
    }

    private async Task<BuiltinToolResult> ResultsAsync(
        JsonElement args, string userId, CancellationToken ct)
    {
        var run = await OwnRunAsync(args, userId, ct);
        if (run is null)
        {
            return new BuiltinToolResult("error: run not found.");
        }
        var query = db.EvalResults.AsNoTracking()
            .Where(r => r.EvalRunId == run.Id)
            .OrderBy(r => r.CaseId).ThenBy(r => r.Rep);
        var total = await query.CountAsync(ct);
        var rows = await query.Take(MaxResults).ToListAsync(ct);
        var sb = new StringBuilder($"runId={run.Id} results={rows.Count}/{total}\n");
        foreach (var row in rows)
        {
            sb.Append(CultureInfo.InvariantCulture,
                $"- caseId={row.CaseId} rep={row.Rep} pass={row.Pass} score={Nullable(row.Score)} chatId={row.ChatId ?? "-"} chatRunId={row.ChatRunId ?? "-"}");
            if (!string.IsNullOrEmpty(row.GraderDetailJson))
            {
                sb.Append(CultureInfo.InvariantCulture,
                    $" detail={Truncate(row.GraderDetailJson, 240)}");
            }
            sb.Append('\n');
        }
        if (total > rows.Count)
        {
            sb.Append(CultureInfo.InvariantCulture,
                $"truncated={total - rows.Count}\n");
        }
        return new BuiltinToolResult(Truncate(sb.ToString(), MaxTextChars), new
        {
            runId = run.Id,
            total,
            returned = rows.Count,
            results = rows.Select(r => new
            {
                r.CaseId, r.Rep, r.Pass, r.Score, r.ChatId, r.ChatRunId,
            }),
        });
    }

    /// <summary>Classificação do diff por caso: sem baseline é new;
    /// mesmo resultado unchanged; flip para pass improved, para fail
    /// regressed.</summary>
    private static string ClassifyStatus(bool hasBaseline, bool wasPass, bool pass)
    {
        if (!hasBaseline)
        {
            return "new";
        }
        if (pass == wasPass)
        {
            return "unchanged";
        }
        return pass ? "improved" : "regressed";
    }

    private async Task<BuiltinToolResult> CompareAsync(
        JsonElement args, string userId, CancellationToken ct)
    {
        var run = await OwnRunAsync(args, userId, ct);
        if (run is null)
        {
            return new BuiltinToolResult("error: run not found.");
        }
        var baselineArg = ReadString(args, "baseline");
        if (string.IsNullOrWhiteSpace(baselineArg))
        {
            return new BuiltinToolResult("error: baseline obrigatório.");
        }
        var pointer = await db.EvalBaselines.AsNoTracking()
            .FirstOrDefaultAsync(b => b.UserId == userId
                && (b.Id == baselineArg || b.Name == baselineArg), ct);
        var baselineRunId = pointer?.EvalRunId ?? baselineArg;
        var baseline = await db.EvalRuns.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == baselineRunId && r.UserId == userId, ct);
        if (baseline is null)
        {
            return new BuiltinToolResult("error: baseline not found.");
        }

        var current = await db.EvalResults.AsNoTracking()
            .Where(r => r.EvalRunId == run.Id).ToListAsync(ct);
        var previous = await db.EvalResults.AsNoTracking()
            .Where(r => r.EvalRunId == baseline.Id).ToListAsync(ct);
        var currentByCase = current.GroupBy(r => r.CaseId)
            .ToDictionary(g => g.Key, g => g.Any(r => r.Pass));
        var previousByCase = previous.GroupBy(r => r.CaseId)
            .ToDictionary(g => g.Key, g => g.Any(r => r.Pass));
        var rows = currentByCase.Select(kv =>
        {
            var status = ClassifyStatus(
                previousByCase.TryGetValue(kv.Key, out var was), was, kv.Value);
            return new
            {
                caseId = kv.Key,
                status,
                passAtK = kv.Value,
                baselinePassAtK = previousByCase.GetValueOrDefault(kv.Key),
                chatId = current.First(r => r.CaseId == kv.Key).ChatId,
            };
        }).OrderBy(r => r.status == "regressed" ? 0 : 1).ToList();
        var sb = new StringBuilder($"runId={run.Id} baseline={baseline.Id} cases={rows.Count}\n");
        foreach (var row in rows.Take(MaxResults))
        {
            sb.Append(CultureInfo.InvariantCulture,
                $"- caseId={row.caseId} status={row.status} passAtK={row.passAtK} baselinePassAtK={row.baselinePassAtK} chatId={row.chatId ?? "-"}\n");
        }
        return new BuiltinToolResult(Truncate(sb.ToString(), MaxTextChars), new
        {
            runId = run.Id,
            baseline = baseline.Id,
            diff = rows,
        });
    }

    private async Task<BuiltinToolResult> ListDatasetsAsync(
        string userId, CancellationToken ct)
    {
        var rows = await db.EvalDatasets.AsNoTracking()
            .Where(d => d.UserId == userId)
            .OrderByDescending(d => d.CreatedAt)
            .Take(50)
            .ToListAsync(ct);
        var counts = await db.EvalCases.AsNoTracking()
            .Where(c => rows.Select(r => r.Id).Contains(c.DatasetId))
            .GroupBy(c => c.DatasetId)
            .Select(g => new { g.Key, N = g.Count() })
            .ToListAsync(ct);
        var sb = new StringBuilder($"datasets={rows.Count}\n");
        foreach (var row in rows)
        {
            sb.Append(CultureInfo.InvariantCulture,
                $"- datasetId={row.Id} name=\"{row.Name}\" cases={counts.FirstOrDefault(c => c.Key == row.Id)?.N ?? 0}\n");
        }
        return new BuiltinToolResult(sb.ToString(), new
        {
            datasets = rows.Select(d => new
            {
                datasetId = d.Id,
                d.Name,
                cases = counts.FirstOrDefault(c => c.Key == d.Id)?.N ?? 0,
                d.CreatedAt,
            }),
        });
    }

    private async Task<BuiltinToolResult> ListRunsAsync(
        string userId, CancellationToken ct)
    {
        var rows = await db.EvalRuns.AsNoTracking()
            .Where(r => r.UserId == userId)
            .OrderByDescending(r => r.StartedAt ?? 0)
            .Take(50)
            .ToListAsync(ct);
        var sb = new StringBuilder($"runs={rows.Count}\n");
        foreach (var row in rows)
        {
            sb.Append(CultureInfo.InvariantCulture,
                $"- runId={row.Id} datasetId={row.DatasetId} modelId={row.ModelId} status={row.Status} totalJobs={row.TotalJobs} doneJobs={row.DoneJobs}\n");
        }
        return new BuiltinToolResult(sb.ToString(), new
        {
            runs = rows.Select(r => new
            {
                runId = r.Id,
                r.DatasetId,
                r.ModelId,
                r.Status,
                r.TotalJobs,
                r.DoneJobs,
            }),
        });
    }

    private async Task<EvalRun?> OwnRunAsync(
        JsonElement args, string userId, CancellationToken ct)
    {
        var runId = ReadString(args, "runId");
        if (string.IsNullOrWhiteSpace(runId))
        {
            return null;
        }
        return await db.EvalRuns.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == runId && r.UserId == userId, ct);
    }

    private async Task<RunMetrics> BuildRunMetricsAsync(EvalRun run, CancellationToken ct)
    {
        var results = await db.EvalResults.AsNoTracking()
            .Where(r => r.EvalRunId == run.Id)
            .ToListAsync(ct);
        var passAtK = results.GroupBy(r => r.CaseId)
            .Select(g => g.Any(r => r.Pass) ? 1d : 0d)
            .DefaultIfEmpty(0d)
            .Average();
        var meanScore = results.Where(r => r.Score is not null)
            .Select(r => r.Score!.Value)
            .DefaultIfEmpty(0d)
            .Average();
        var chatRunIds = results.Where(r => r.ChatRunId != null)
            .Select(r => r.ChatRunId!).ToList();
        var costUsd = await db.RunUsageRecords.AsNoTracking()
            .Where(u => chatRunIds.Contains(u.RunId) && u.CostUsd != null)
            .SumAsync(u => u.CostUsd, ct) ?? 0d;
        return new RunMetrics(Math.Round(passAtK, 4), Math.Round(meanScore, 4),
            Math.Round(costUsd, 6), results.Count);
    }

    private static (EvalCaseInput? Case, string? Error) ParseCase(
        JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            return (null, "case deve ser objeto");
        }
        var input = new EvalCaseInput
        {
            Prompt = ReadString(item, "prompt"),
            Expected = ReadString(item, "expected"),
            Grader = ReadString(item, "grader") ?? "exact",
            Rubric = ReadString(item, "rubric"),
            ExpectTools = ReadStringArray(item, "expectTools"),
            ForbidTools = ReadStringArray(item, "forbidTools"),
            MaxSteps = ReadInt(item, "maxSteps"),
        };
        if (string.IsNullOrWhiteSpace(input.Prompt))
        {
            return (null, "prompt obrigatório");
        }
        if (input.Prompt.Length > MaxPromptChars)
        {
            return (null, $"prompt excede {MaxPromptChars} chars");
        }
        if (!Graders.Contains(input.Grader))
        {
            return (null, $"grader inválido: {input.Grader}");
        }
        if (input.Expected?.Length > MaxExpectedChars)
        {
            return (null, $"expected excede {MaxExpectedChars} chars");
        }
        if (input.ExpectTools?.Any(tool => tool.Length > MaxListStringChars) == true
            || input.ForbidTools?.Any(tool => tool.Length > MaxListStringChars) == true)
        {
            return (null, $"tool name excede {MaxListStringChars} chars");
        }
        if (input.Rubric?.Length > MaxRubricChars)
        {
            return (null, $"rubric excede {MaxRubricChars} chars");
        }
        return (input, null);
    }

    private sealed class EvalCaseInput
    {
        public string? Prompt { get; init; }
        public string? Expected { get; init; }
        public string? Grader { get; init; }
        public string? Rubric { get; init; }
        public List<string>? ExpectTools { get; init; }
        public List<string>? ForbidTools { get; init; }
        public int? MaxSteps { get; init; }
    }

    private sealed record RunMetrics(
        double PassAtK, double MeanScore, double CostUsd, int ResultCount);

    private static string? ReadString(JsonElement args, string name) =>
        args.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static int? ReadInt(JsonElement args, string name) =>
        args.TryGetProperty(name, out var el)
        && el.ValueKind == JsonValueKind.Number
        && el.TryGetInt32(out var value)
            ? value
            : null;

    private static List<string> ReadStringArray(JsonElement args, string name)
    {
        if (!args.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Array)
        {
            return [];
        }
        return el.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString()!)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Take(50)
            .ToList();
    }

    private static string Fmt(double value) =>
        value.ToString("0.####", CultureInfo.InvariantCulture);

    private static string Nullable(double? value) =>
        value is null ? "-" : Fmt(value.Value);

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";
}
