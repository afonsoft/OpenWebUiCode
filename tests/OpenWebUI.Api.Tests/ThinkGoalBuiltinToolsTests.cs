using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Tools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261128-think-goal-tools + SPEC-20261219-goal-executable:
/// <c>builtin think</c> continua nota privada; <c>builtin goal</c> vira
/// estado executável da run, com conclusão por evidência e auditoria.
/// </summary>
[TestFixture]
public sealed class ThinkGoalBuiltinToolsTests
{
    private static readonly BuiltinToolContext Ctx =
        new("u1", "c1", "r1", "/tmp/ws", "/tmp/up");

    private string _dbPath = null!;

    [SetUp]
    public void SetUp() => _dbPath = TestInfra.NewDbPath("goal-executable");

    [TearDown]
    public void TearDown() => TestInfra.DeleteDb(_dbPath);

    private static JsonElement Args(string json) =>
        JsonDocument.Parse(json).RootElement;

    private (GoalBuiltinTool Tool, ConfigService Config, AppDbContext Db) NewGoal()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);
        db.Database.EnsureCreated();
        var config = new ConfigService(db, TestCache.Create());
        var events = new RunEventWriter(db, NullLogger<RunEventWriter>.Instance);
        return (new GoalBuiltinTool(config, events), config, db);
    }

    [Test]
    public async Task Think_RegistraNotaEDevolvePayload()
    {
        var tool = new ThinkBuiltinTool();
        var r = await tool.ExecuteAsync(
            Args("""{"thought":"analisar antes de mutar"}"""), Ctx, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("registrada"));
            Assert.That(r.Result, Is.Not.Null);
            Assert.That(r.Refused, Is.False);
        }
        var json = JsonSerializer.Serialize(r.Result);
        Assert.That(json, Does.Contain("analisar antes de mutar"));
    }

    [Test]
    public async Task Think_SemThought_PedeParametro()
    {
        var tool = new ThinkBuiltinTool();
        var r = await tool.ExecuteAsync(Args("{}"), Ctx, CancellationToken.None);
        Assert.That(r.Text, Does.Contain("thought"));
    }

    [Test]
    public async Task Think_Capa2000Chars()
    {
        var tool = new ThinkBuiltinTool();
        var r = await tool.ExecuteAsync(
            Args($$"""{"thought":"{{new string('x', 3000)}}"}"""), Ctx, CancellationToken.None);
        var json = JsonSerializer.Serialize(r.Result);
        Assert.That(JsonDocument.Parse(json).RootElement
            .GetProperty("thought").GetString()!, Has.Length.LessThan(2100));
    }

    [Test]
    public async Task Goal_DefineObjetivoAtivoEPersisteEstadoDaRun()
    {
        var (tool, config, db) = NewGoal();
        await using var _ = db;

        var r = await tool.ExecuteAsync(
            Args("""{"goal":"migrar o layout mobile"}"""), Ctx, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("migrar o layout mobile"));
            Assert.That(r.Result, Is.Not.Null);
            Assert.That(r.Refused, Is.False);
        }
        var state = await config.GetAsync<GoalExecutionState?>(
            GoalExecutionState.KeyFor("r1"), null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(state, Is.Not.Null);
            Assert.That(state!.Status, Is.EqualTo("active"));
            Assert.That(state.Continuations, Is.Zero);
            Assert.That(state.MaxContinuations, Is.EqualTo(3));
        }
    }

    [Test]
    public async Task Goal_CompleteSemEvidencia_NaoAlteraObjetivoAtivo()
    {
        var (tool, config, db) = NewGoal();
        await using var _ = db;
        await tool.ExecuteAsync(
            Args("""{"goal":"terminar migration"}"""), Ctx, CancellationToken.None);

        var r = await tool.ExecuteAsync(
            Args("""{"action":"complete"}"""), Ctx, CancellationToken.None);

        var state = await config.GetAsync<GoalExecutionState?>(
            GoalExecutionState.KeyFor("r1"), null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("evidence"));
            Assert.That(state!.Status, Is.EqualTo("active"));
            Assert.That(state.Evidence, Is.Null);
        }
    }

    [Test]
    public async Task Goal_CompleteComEvidencia_FechaObjetivoEAudita()
    {
        var (tool, config, db) = NewGoal();
        await using var _ = db;
        await tool.ExecuteAsync(
            Args("""{"goal":"validar parser"}"""), Ctx, CancellationToken.None);

        var r = await tool.ExecuteAsync(
            Args("""{"action":"complete","evidence":"testes ParserTests passaram"}"""),
            Ctx, CancellationToken.None);

        var state = await config.GetAsync<GoalExecutionState?>(
            GoalExecutionState.KeyFor("r1"), null);
        var events = await db.ChatRunEvents
            .Where(e => e.RunId == "r1" && e.Type == RunEventWriter.Types.Goal)
            .ToListAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Text, Does.Contain("concluído"));
            Assert.That(state!.Status, Is.EqualTo("completed"));
            Assert.That(state.Evidence, Does.Contain("ParserTests"));
            Assert.That(events.Select(e => e.PayloadJson),
                Has.Some.Contains("\"transition\":\"completed\""));
        }
    }

    [Test]
    public async Task Goal_StatusSemEstado_DevolveNoneSemEscrever()
    {
        var (tool, _, db) = NewGoal();
        await using var _ = db;

        var r = await tool.ExecuteAsync(
            Args("""{"action":"status"}"""), Ctx, CancellationToken.None);

        var json = JsonSerializer.Serialize(r.Result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json, Does.Contain("none"));
            Assert.That(db.ConfigEntries.Count(), Is.Zero);
        }
    }

    [Test]
    public async Task Goal_Redefinir_PreservaContadorCumulativoDaRun()
    {
        var (tool, config, db) = NewGoal();
        await using var _ = db;
        await config.SetAsync(GoalExecutionState.KeyFor("r1"),
            new GoalExecutionState("antigo", "active", 2, 3, null, 1));

        await tool.ExecuteAsync(
            Args("""{"goal":"novo objetivo","maxContinuations":5}"""),
            Ctx, CancellationToken.None);

        var state = await config.GetAsync<GoalExecutionState?>(
            GoalExecutionState.KeyFor("r1"), null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(state!.Goal, Is.EqualTo("novo objetivo"));
            Assert.That(state.Continuations, Is.EqualTo(2),
                "redefinir não pode reiniciar o orçamento anti-loop da run");
            Assert.That(state.MaxContinuations, Is.EqualTo(5));
        }
    }

    [Test]
    public async Task Goal_MaxContinuations_EhClampadoEntre1E5()
    {
        var (tool, config, db) = NewGoal();
        await using var _ = db;

        await tool.ExecuteAsync(
            Args("""{"goal":"x","maxContinuations":99}"""), Ctx, CancellationToken.None);

        var state = await config.GetAsync<GoalExecutionState?>(
            GoalExecutionState.KeyFor("r1"), null);
        Assert.That(state!.MaxContinuations, Is.EqualTo(5));
    }

    [Test]
    public async Task Goal_SemRunId_FalhaControlada()
    {
        var (tool, _, db) = NewGoal();
        await using var _ = db;
        var semRun = Ctx with { RunId = null };

        var r = await tool.ExecuteAsync(
            Args("""{"goal":"x"}"""), semRun, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(r.Refused, Is.True);
            Assert.That(r.Text, Does.Contain("run"));
        }
    }

    [Test]
    public async Task Goal_SemGoal_PedeParametro()
    {
        var (tool, _, db) = NewGoal();
        await using var _ = db;
        var r = await tool.ExecuteAsync(Args("""{"goal":"  "}"""), Ctx, CancellationToken.None);
        Assert.That(r.Text, Does.Contain("goal"));
    }

    [Test]
    public void Ambas_SaoReadOnlyTier()
    {
        var (goal, _, db) = NewGoal();
        using (db)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(new ThinkBuiltinTool().Tier, Is.EqualTo(ApprovalTier.Read));
                Assert.That(goal.Tier, Is.EqualTo(ApprovalTier.Read));
                Assert.That(new ThinkBuiltinTool().Name, Is.EqualTo("think"));
                Assert.That(goal.Name, Is.EqualTo("goal"));
            }
        }
    }
}
