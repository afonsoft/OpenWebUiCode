using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Tools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Contrato da built-in <c>eval_harness</c>: criação owner-scoped de
/// datasets/runs, validação sem escrita parcial, agregados e compare.
/// </summary>
[TestFixture]
public class EvalHarnessBuiltinToolTests
{
    private string _root = null!;
    private string _dbPath = null!;
    private AppDbContext _db = null!;
    private ConfigService _config = null!;
    private EvalHarnessBuiltinTool _tool = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Join(Path.GetTempPath(), $"owui-evaltool-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _dbPath = Path.Join(_root, "test.db");
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);
        _db.Database.EnsureCreated();
        _config = new ConfigService(_db, TestCache.Create());
        _tool = new EvalHarnessBuiltinTool(_db, _config);
    }

    [TearDown]
    public void TearDown()
    {
        _db.Dispose();
        if (File.Exists(_dbPath))
        {
            TestInfra.DeleteDb(_dbPath);
        }
        Directory.Delete(_root, recursive: true);
    }

    private static JsonElement Args(string json) =>
        JsonDocument.Parse(json).RootElement;

    private static BuiltinToolContext Ctx(string userId = "u1") =>
        new(userId, null, null, "/tmp", "/tmp");

    [Test]
    public async Task CreateDataset_CasosInline_PersisteOwnerScoped()
    {
        var result = await _tool.ExecuteAsync(Args("""
            {
              "op":"create_dataset",
              "name":"review-regressions",
              "description":"bugs históricos",
              "tags":["review","security"],
              "cases":[
                {"prompt":"revise o diff do PR 1","grader":"rubric","rubric":"deve apontar sql injection"},
                {"prompt":"revise o diff do PR 2","grader":"contains","expected":"path traversal"}
              ]
            }
            """), Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("datasetId"));
            Assert.That(result.Text, Does.Contain("cases=2"));
            Assert.That(_db.EvalDatasets.Count(d => d.UserId == "u1"), Is.EqualTo(1));
            Assert.That(_db.EvalCases.Count(), Is.EqualTo(2));
            Assert.That(_db.EvalDatasets.Single().TagsJson, Does.Contain("security"));
        }
    }

    [Test]
    public async Task CreateDataset_CasoInvalido_NaoCriaParcial()
    {
        var result = await _tool.ExecuteAsync(Args("""
            {
              "op":"create_dataset",
              "name":"invalid",
              "cases":[
                {"prompt":"ok","grader":"exact","expected":"x"},
                {"prompt":"   ","grader":"exact","expected":"x"}
              ]
            }
            """), Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("case 2"));
            Assert.That(result.Text, Does.Contain("prompt"));
            Assert.That(_db.EvalDatasets.Count(), Is.Zero);
            Assert.That(_db.EvalCases.Count(), Is.Zero);
        }
    }

    [Test]
    public async Task CreateDataset_PayloadAcimaDosCaps_NaoCriaParcial()
    {
        var oversizedExpected = await _tool.ExecuteAsync(Args($$"""
            {"op":"create_dataset","name":"caps","cases":[
              {"prompt":"p","expected":"{{new string('x', 4001)}}"}
            ]}
            """), Ctx(), CancellationToken.None);
        var oversizedDescription = await _tool.ExecuteAsync(Args($$"""
            {"op":"create_dataset","name":"caps","description":"{{new string('x', 1001)}}","cases":[{"prompt":"p"}]}
            """), Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(oversizedExpected.Text, Does.Contain("expected excede"));
            Assert.That(oversizedDescription.Text, Does.Contain("description excede"));
            Assert.That(_db.EvalDatasets.Count(), Is.Zero);
            Assert.That(_db.EvalCases.Count(), Is.Zero);
        }
    }

    [Test]
    public async Task CreateRun_KAcimaDoMaximo_ERejeitado()
    {
        var ds = new EvalDataset { UserId = "u1", Name = "ds", CreatedAt = 1 };
        _db.EvalDatasets.Add(ds);
        _db.EvalCases.Add(new EvalCase
        {
            DatasetId = ds.Id, Prompt = "p", Expected = "e", CreatedAt = 1,
        });
        await _db.SaveChangesAsync();
        await _config.SetAsync(EvalRunnerService.MaxKKey, 2);

        var result = await _tool.ExecuteAsync(Args($$"""
            {"op":"create_run","datasetId":"{{ds.Id}}","modelId":"gpt-mock","k":3}
            """), Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("MaxK"));
            Assert.That(_db.EvalRuns.Count(), Is.Zero);
        }
    }

    [Test]
    public async Task CreateRun_Valido_CriaPendingComCapsDoOwner()
    {
        var ds = new EvalDataset { UserId = "u1", Name = "ds", CreatedAt = 1 };
        _db.EvalDatasets.Add(ds);
        _db.EvalCases.Add(new EvalCase
        {
            DatasetId = ds.Id, Prompt = "p", Expected = "e", CreatedAt = 1,
        });
        await _db.SaveChangesAsync();

        var result = await _tool.ExecuteAsync(Args($$"""
            {
              "op":"create_run",
              "datasetId":"{{ds.Id}}",
              "modelId":"gpt-mock",
              "agent":"review-orchestrator",
              "toolset":["builtin:review_context"],
              "k":2,
              "concurrency":1
            }
            """), Ctx(), CancellationToken.None);
        var run = await _db.EvalRuns.SingleAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain("runId"));
            Assert.That(run.UserId, Is.EqualTo("u1"));
            Assert.That(run.Status, Is.EqualTo("pending"));
            Assert.That(run.TotalJobs, Is.EqualTo(2));
            Assert.That(run.AgentName, Is.EqualTo("review-orchestrator"));
            Assert.That(run.ToolsetJson, Does.Contain("review_context"));
        }
    }

    [Test]
    public async Task OwnerScoping_RunDeOutroUsuario_NaoExpoeDados()
    {
        var ds = new EvalDataset { UserId = "u2", Name = "secret", CreatedAt = 1 };
        var run = new EvalRun
        {
            DatasetId = ds.Id, UserId = "u2", ModelId = "m", Status = "done",
            TotalJobs = 1, StartedAt = 1,
        };
        _db.EvalDatasets.Add(ds);
        _db.EvalRuns.Add(run);
        await _db.SaveChangesAsync();

        var status = await _tool.ExecuteAsync(Args($$"""
            {"op":"run_status","runId":"{{run.Id}}"}
            """), Ctx(), CancellationToken.None);
        var results = await _tool.ExecuteAsync(Args($$"""
            {"op":"results","runId":"{{run.Id}}"}
            """), Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.Text, Does.Contain("not found"));
            Assert.That(results.Text, Does.Contain("not found"));
            Assert.That(status.Text, Does.Not.Contain("secret"));
        }
    }

    [Test]
    public async Task Compare_ComBaseline_RetornaImprovedRegressedENew()
    {
        var ds = new EvalDataset { UserId = "u1", Name = "ds", CreatedAt = 1 };
        var case1 = new EvalCase { DatasetId = ds.Id, Prompt = "p1", CreatedAt = 1 };
        var case2 = new EvalCase { DatasetId = ds.Id, Prompt = "p2", CreatedAt = 2 };
        var case3 = new EvalCase { DatasetId = ds.Id, Prompt = "p3", CreatedAt = 3 };
        var baseline = new EvalRun
        {
            DatasetId = ds.Id, UserId = "u1", ModelId = "m", Status = "done",
            TotalJobs = 2, StartedAt = 1,
        };
        var current = new EvalRun
        {
            DatasetId = ds.Id, UserId = "u1", ModelId = "m", Status = "done",
            TotalJobs = 2, StartedAt = 2,
        };
        _db.EvalDatasets.Add(ds);
        _db.EvalCases.AddRange(case1, case2, case3);
        _db.EvalRuns.AddRange(baseline, current);
        _db.EvalResults.AddRange(
            new EvalResult { EvalRunId = baseline.Id, CaseId = case1.Id, Pass = false, CreatedAt = 1 },
            new EvalResult { EvalRunId = baseline.Id, CaseId = case2.Id, Pass = true, CreatedAt = 1 },
            new EvalResult { EvalRunId = current.Id, CaseId = case1.Id, Pass = true, ChatId = "c1", CreatedAt = 2 },
            new EvalResult { EvalRunId = current.Id, CaseId = case2.Id, Pass = false, ChatId = "c2", CreatedAt = 2 },
            new EvalResult { EvalRunId = current.Id, CaseId = case3.Id, Pass = true, ChatId = "c3", CreatedAt = 2 });
        await _db.SaveChangesAsync();

        var result = await _tool.ExecuteAsync(Args($$"""
            {"op":"compare","runId":"{{current.Id}}","baseline":"{{baseline.Id}}"}
            """), Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Text, Does.Contain($"caseId={case2.Id} status=regressed"));
            Assert.That(result.Text, Does.Contain($"caseId={case1.Id} status=improved"));
            Assert.That(result.Text.IndexOf("status=regressed", StringComparison.Ordinal),
                Is.LessThan(result.Text.IndexOf("status=improved", StringComparison.Ordinal)));
            // Branch do ClassifyStatus extraído: caso só na run corrente
            // (sem baseline) classifica como new.
            Assert.That(result.Text, Does.Contain($"caseId={case3.Id} status=new"));
        }
    }

    [Test]
    public async Task ListDatasetsERuns_SomenteDoOwner()
    {
        _db.EvalDatasets.AddRange(
            new EvalDataset { UserId = "u1", Name = "mine", CreatedAt = 2 },
            new EvalDataset { UserId = "u2", Name = "other", CreatedAt = 3 });
        await _db.SaveChangesAsync();
        var mine = await _db.EvalDatasets.SingleAsync(d => d.UserId == "u1");
        _db.EvalRuns.Add(new EvalRun
        {
            DatasetId = mine.Id, UserId = "u1", ModelId = "m", Status = "pending",
            TotalJobs = 1, StartedAt = 4,
        });
        await _db.SaveChangesAsync();

        var datasets = await _tool.ExecuteAsync(Args("""{"op":"list_datasets"}"""),
            Ctx(), CancellationToken.None);
        var runs = await _tool.ExecuteAsync(Args("""{"op":"list_runs"}"""),
            Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(datasets.Text, Does.Contain("mine"));
            Assert.That(datasets.Text, Does.Not.Contain("other"));
            Assert.That(runs.Text, Does.Contain("modelId=m"));
            Assert.That(runs.Text, Does.Contain("status=pending"));
        }
    }

    [Test]
    public async Task ValidacoesBasicas_RunModeloDatasetEOpInvalida()
    {
        var missingDataset = await _tool.ExecuteAsync(Args("""
            {"op":"create_run","datasetId":"missing","modelId":"m"}
            """), Ctx(), CancellationToken.None);
        var missingModel = await _tool.ExecuteAsync(Args("""
            {"op":"create_run","datasetId":"x","modelId":" "}
            """), Ctx(), CancellationToken.None);
        var invalidOp = await _tool.ExecuteAsync(Args("""{"op":"delete_everything"}"""),
            Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(missingDataset.Text, Does.Contain("dataset not found"));
            Assert.That(missingModel.Text, Does.Contain("modelId"));
            Assert.That(invalidOp.Text, Does.Contain("op deve ser"));
            Assert.That(_db.EvalRuns.Count(), Is.Zero);
        }
    }

    [Test]
    public async Task RunStatusEResults_ComResultados_RetornamAgregadosECasos()
    {
        var ds = new EvalDataset { UserId = "u1", Name = "ds", CreatedAt = 1 };
        var case1 = new EvalCase
        {
            DatasetId = ds.Id, Prompt = "p1", Expected = "e1", CreatedAt = 1,
        };
        var run = new EvalRun
        {
            DatasetId = ds.Id, UserId = "u1", ModelId = "m", Status = "done",
            K = 2, TotalJobs = 2, DoneJobs = 2, StartedAt = 1,
        };
        _db.EvalDatasets.Add(ds);
        _db.EvalCases.Add(case1);
        _db.EvalRuns.Add(run);
        _db.EvalResults.AddRange(
            new EvalResult
            {
                EvalRunId = run.Id, CaseId = case1.Id, Rep = 0, Pass = false,
                ChatRunId = "cr0", ChatId = "chat0", CreatedAt = 1,
            },
            new EvalResult
            {
                EvalRunId = run.Id, CaseId = case1.Id, Rep = 1, Pass = true,
                Score = 0.75, ChatRunId = "cr1", ChatId = "chat1", CreatedAt = 2,
            });
        await _db.SaveChangesAsync();

        var status = await _tool.ExecuteAsync(Args($$"""
            {"op":"run_status","runId":"{{run.Id}}"}
            """), Ctx(), CancellationToken.None);
        var results = await _tool.ExecuteAsync(Args($$"""
            {"op":"results","runId":"{{run.Id}}"}
            """), Ctx(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.Text, Does.Contain("passAtK=1"));
            Assert.That(status.Text, Does.Contain("done"));
            Assert.That(results.Text, Does.Contain(case1.Id));
            Assert.That(results.Text, Does.Contain("chat1"));
            Assert.That(results.Text, Does.Contain("pass=True"));
        }
    }
}
