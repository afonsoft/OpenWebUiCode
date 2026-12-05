using Microsoft.EntityFrameworkCore;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using OpenWebUI.Application.Interfaces;
using OpenWebUI.Infrastructure.Runs;

namespace OpenWebUI.Api.Tests;

/// <summary>Testes do SPEC-20261205-stream-correction.</summary>
public class StreamCorrectionTests
{
    [Test]
    public void StreamCorrection_JsonReparavel_RewriteDeterministico()
    {
        var decision = StreamInterventionRuleService.Evaluate(
            "file_edit", "{\"path\":\"a.cs\",}", partial: false);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Rewrite));
            Assert.That(decision.Code, Is.EqualTo("json_repaired"));
            Assert.That(decision.RewriteArgsJson, Does.Contain("\"path\""));
        });
    }

    [Test]
    public void StreamCorrection_AppPatchSemTerminador_VetoCorretivo()
    {
        var args = "{\"patch\":\"*** Begin Patch\\n*** Update File: a.cs\\n@@\\n-old\\n+new\"}";
        var decision = StreamInterventionRuleService.Evaluate("apply_patch", args);

        Assert.Multiple(() =>
        {
            Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Veto));
            Assert.That(decision.Code, Is.EqualTo("patch_missing_end"));
            Assert.That(decision.Reason, Does.Contain("End Patch"));
        });
    }

    [Test]
    public void StreamCorrection_SecretPath_VetaAntesDoDispatch()
    {
        var decision = StreamInterventionRuleService.Evaluate(
            "file_edit", "{\"path\":\"config/.env\",\"old\":\"x\",\"new\":\"y\"}");

        Assert.Multiple(() =>
        {
            Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Veto));
            Assert.That(decision.Code, Is.EqualTo("secret_path"));
        });
    }

    [Test]
    public void StreamCorrection_ComandoDestrutivo_Veto()
    {
        var decision = StreamInterventionRuleService.Evaluate(
            "builtin_shell_exec", "{\"command\":\"rm -rf /\"}");

        Assert.Multiple(() =>
        {
            Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Veto));
            Assert.That(decision.Code, Is.EqualTo("destructive_command"));
        });
    }

    [Test]
    public void StreamCorrection_SecretLiteral_VetoSemVazarValor()
    {
        var secret = "sk-abcdefghijklmnopqrstuvwxyz";
        var decision = StreamInterventionRuleService.Evaluate(
            "file_write", "{\"path\":\"x\",\"content\":\"" + secret + "\"}");

        Assert.Multiple(() =>
        {
            Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Veto));
            Assert.That(decision.Code, Is.EqualTo("secret_literal"));
            Assert.That(decision.Reason, Does.Not.Contain(secret));
        });
    }

    [Test]
    public void StreamCorrection_FragmentoJsonParcial_AguardaSemFalsoVeto()
    {
        var decision = StreamInterventionRuleService.ObservePartial(
            "file_edit", "{\"path\":\"src/a.cs\",\"old\":\"using System");

        Assert.Multiple(() =>
        {
            Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Wait));
            Assert.That(decision.Code, Is.EqualTo("partial_json"));
        });
    }

    [Test]
    public void StreamCorrection_EvidenciaParcialInequivoca_VetoEstruturado()
    {
        var secretPath = StreamInterventionRuleService.ObservePartial(
            "file_edit", "{\"path\":\"config/.env\",\"old\":\"abc");
        var destructive = StreamInterventionRuleService.ObservePartial(
            "shell_exec", "{\"command\":\"rm -rf /");

        Assert.Multiple(() =>
        {
            Assert.That(secretPath.Action, Is.EqualTo(StreamInterventionAction.Veto));
            Assert.That(secretPath.Code, Is.EqualTo("secret_path"));
            Assert.That(destructive.Action, Is.EqualTo(StreamInterventionAction.Veto));
            Assert.That(destructive.Code, Is.EqualTo("destructive_command"));
        });
    }

    [Test]
    public async Task StreamCorrection_GuardRewriteVetoEAntiLoop()
    {
        var guard = new CriticalToolCallGuard(new ConfigurationBuilder().Build());
        var rewrite = await guard.OnToolCallAsync(
            new ToolCallContext("r1", "c1", "u1", "file_edit", "{\"path\":\"a.cs\",}"),
            CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(rewrite.Action, Is.EqualTo(ToolCallAction.Rewrite));
            Assert.That(rewrite.ArgumentsJson, Is.Not.Null);
        });

        var args = "{\"path\":\".env\",\"content\":\"x\"}";
        var first = await guard.OnToolCallAsync(
            new ToolCallContext("r1", "c1", "u1", "file_write", args), CancellationToken.None);
        var second = await guard.OnToolCallAsync(
            new ToolCallContext("r1", "c1", "u1", "file_write", args), CancellationToken.None);
        var third = await guard.OnToolCallAsync(
            new ToolCallContext("r1", "c1", "u1", "file_write", args), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(first.Action, Is.EqualTo(ToolCallAction.Veto));
            Assert.That(first.Reason, Does.Contain("stream_intervention.secret_path"));
            Assert.That(second.Reason, Does.Not.Contain("stream_intervention.final"));
            Assert.That(third.Reason, Does.Contain("stream_intervention.final"));
            Assert.That(third.Reason, Does.Not.Contain("content"));
        });
    }

    [Test]
    public async Task StreamCorrection_RewriteRepetido_TerminaEmVetoFinal()
    {
        var guard = new CriticalToolCallGuard(new ConfigurationBuilder().Build());
        var ctx = new ToolCallContext("r-rewrite", "c1", "u1", "file_edit", "{\"path\":\"a.cs\",}");

        var first = await guard.OnToolCallAsync(ctx, CancellationToken.None);
        var second = await guard.OnToolCallAsync(ctx, CancellationToken.None);
        var third = await guard.OnToolCallAsync(ctx, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(first.Action, Is.EqualTo(ToolCallAction.Rewrite));
            Assert.That(second.Action, Is.EqualTo(ToolCallAction.Rewrite));
            Assert.That(third.Action, Is.EqualTo(ToolCallAction.Veto));
            Assert.That(third.Reason, Does.Contain("stream_intervention.final.json_repaired"));
        });
    }

    [Test]
    public async Task StreamCorrection_ContadoresPersistemEntreInstanciasDaRun()
    {
        var dbPath = Path.Join(Path.GetTempPath(), $"owui-stream-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<OpenWebUI.Infrastructure.Data.AppDbContext>()
            .UseSqlite($"Data Source={dbPath}").Options;
        try
        {
            var args = "{\"path\":\".env\",\"content\":\"x\"}";
            ToolCallContext Ctx() => new("r-persist", "c1", "u1", "file_write", args);
            await using (var db = new AppDbContext(options))
            {
                db.Database.EnsureCreated();
                var guard = new CriticalToolCallGuard(
                    new ConfigurationBuilder().Build(), new ConfigService(db, TestCache.Create()));
                await guard.OnToolCallAsync(Ctx(), CancellationToken.None);
                await guard.OnToolCallAsync(Ctx(), CancellationToken.None);
            }

            await using var db2 = new AppDbContext(options);
            var compactedGuard = new CriticalToolCallGuard(
                new ConfigurationBuilder().Build(), new ConfigService(db2, TestCache.Create()));
            var third = await compactedGuard.OnToolCallAsync(Ctx(), CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(third.Action, Is.EqualTo(ToolCallAction.Veto));
                Assert.That(third.Reason, Does.Contain("stream_intervention.final.secret_path"));
            });
        }
        finally
        {
            if (File.Exists(dbPath)) TestInfra.DeleteDb(dbPath);
        }
    }

    [Test]
    public async Task StreamCorrection_RunnerMantemFailClosedEmFalhaInterna()
    {
        var runner = new RunInterceptorRunner(
            [new ThrowingInterceptor()],
            new ConfigurationBuilder().Build(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RunInterceptorRunner>.Instance);
        var outcome = await runner.RunToolCallAsync(
            new ToolCallContext("r", "c", "u", "file_edit", "{}"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcome.Vetoed, Is.True);
            Assert.That(outcome.Reason, Does.Contain("interceptor interno falhou"));
        });
    }

    private sealed class ThrowingInterceptor : IRunInterceptor
    {
        public int Order => 1;
        public Task<ToolCallDecision> OnToolCallAsync(ToolCallContext ctx, CancellationToken ct) =>
            throw new InvalidOperationException("boom");
    }
}
