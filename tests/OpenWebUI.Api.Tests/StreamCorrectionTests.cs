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

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Rewrite));
            Assert.That(decision.Code, Is.EqualTo("json_repaired"));
            Assert.That(decision.Rule, Is.EqualTo("json_repair"));
            Assert.That(decision.RewriteArgsJson, Does.Contain("\"path\""));
        }
    }

    [Test]
    public void StreamCorrection_AppPatchSemTerminador_VetoCorretivo()
    {
        var args = "{\"patch\":\"*** Begin Patch\\n*** Update File: a.cs\\n@@\\n-old\\n+new\"}";
        var decision = StreamInterventionRuleService.Evaluate("apply_patch", args);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Veto));
            Assert.That(decision.Code, Is.EqualTo("patch_missing_end"));
            Assert.That(decision.Rule, Is.EqualTo("patch_shape"));
            Assert.That(decision.Reason, Does.Contain("End Patch"));
        }
    }

    [Test]
    public void StreamCorrection_SecretPath_VetaAntesDoDispatch()
    {
        var decision = StreamInterventionRuleService.Evaluate(
            "file_edit", "{\"path\":\"config/.env\",\"old\":\"x\",\"new\":\"y\"}");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Veto));
            Assert.That(decision.Code, Is.EqualTo("secret_path"));
            Assert.That(decision.Rule, Is.EqualTo("secret_path"));
        }
    }

    [Test]
    public void StreamCorrection_ComandoDestrutivo_Veto()
    {
        var decision = StreamInterventionRuleService.Evaluate(
            "builtin_shell_exec", "{\"command\":\"rm -rf /\"}");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Veto));
            Assert.That(decision.Code, Is.EqualTo("destructive_command"));
            Assert.That(decision.Rule, Is.EqualTo("destructive_command"));
        }
    }

    [Test]
    public void StreamCorrection_SecretLiteral_VetoSemVazarValor()
    {
        var secret = "sk-abcdefghijklmnopqrstuvwxyz";
        var decision = StreamInterventionRuleService.Evaluate(
            "file_write", "{\"path\":\"x\",\"content\":\"" + secret + "\"}");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Veto));
            Assert.That(decision.Code, Is.EqualTo("secret_literal"));
            Assert.That(decision.Reason, Does.Not.Contain(secret));
        }
    }

    [Test]
    public void StreamCorrection_FragmentoJsonParcial_AguardaSemFalsoVeto()
    {
        var decision = StreamInterventionRuleService.ObservePartial(
            "file_edit", "{\"path\":\"src/a.cs\",\"old\":\"using System");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Wait));
            Assert.That(decision.Code, Is.EqualTo("partial_json"));
        }
    }

    [Test]
    public void StreamCorrection_EvidenciaParcialInequivoca_VetoEstruturado()
    {
        var secretPath = StreamInterventionRuleService.ObservePartial(
            "file_edit", "{\"path\":\"config/.env\",\"old\":\"abc");
        var destructive = StreamInterventionRuleService.ObservePartial(
            "shell_exec", "{\"command\":\"rm -rf /");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(secretPath.Action, Is.EqualTo(StreamInterventionAction.Veto));
            Assert.That(secretPath.Code, Is.EqualTo("secret_path"));
            Assert.That(destructive.Action, Is.EqualTo(StreamInterventionAction.Veto));
            Assert.That(destructive.Code, Is.EqualTo("destructive_command"));
        }
    }

    [Test]
    public async Task StreamCorrection_GuardRewriteVetoEAntiLoop()
    {
        var guard = new CriticalToolCallGuard(new ConfigurationBuilder().Build());
        var rewrite = await guard.OnToolCallAsync(
            new ToolCallContext("r1", "c1", "u1", "file_edit", "{\"path\":\"a.cs\",}"),
            CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rewrite.Action, Is.EqualTo(ToolCallAction.Rewrite));
            Assert.That(rewrite.ArgumentsJson, Is.Not.Null);
        }

        var args = "{\"path\":\".env\",\"content\":\"x\"}";
        var first = await guard.OnToolCallAsync(
            new ToolCallContext("r1", "c1", "u1", "file_write", args), CancellationToken.None);
        var second = await guard.OnToolCallAsync(
            new ToolCallContext("r1", "c1", "u1", "file_write", args), CancellationToken.None);
        var third = await guard.OnToolCallAsync(
            new ToolCallContext("r1", "c1", "u1", "file_write", args), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Action, Is.EqualTo(ToolCallAction.Veto));
            Assert.That(first.Reason, Does.Contain("stream_intervention.secret_path"));
            Assert.That(second.Reason, Does.Not.Contain("stream_intervention.final"));
            Assert.That(third.Reason, Does.Contain("stream_intervention.final"));
            Assert.That(third.Reason, Does.Not.Contain("content"));
        }
    }

    [Test]
    public async Task StreamCorrection_OutputTruncatedJsonReparavel_VetaEmVezDeRewrite()
    {
        // Covers RF-003/AC-01: JSON cortado por length-stop não vira rewrite
        // executável; o modelo recebe correção fail-closed para reemitir.
        var guard = new CriticalToolCallGuard(new ConfigurationBuilder().Build());
        var decision = await guard.OnToolCallAsync(
            new ToolCallContext("r-trunc", "c1", "u1", "file_edit",
                "{\"path\":\"a.cs\",\"old\":\"abc", OutputTruncated: true),
            CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Action, Is.EqualTo(ToolCallAction.Veto));
            Assert.That(decision.Reason, Does.Contain("output_truncated_tool_call"));
            Assert.That(decision.Reason, Does.Not.Contain("abc"));
        }
    }

    [Test]
    public async Task StreamCorrection_RewriteRepetido_TerminaEmVetoFinal()
    {
        var guard = new CriticalToolCallGuard(new ConfigurationBuilder().Build());
        var ctx = new ToolCallContext("r-rewrite", "c1", "u1", "file_edit", "{\"path\":\"a.cs\",}");

        var first = await guard.OnToolCallAsync(ctx, CancellationToken.None);
        var second = await guard.OnToolCallAsync(ctx, CancellationToken.None);
        var third = await guard.OnToolCallAsync(ctx, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Action, Is.EqualTo(ToolCallAction.Rewrite));
            Assert.That(second.Action, Is.EqualTo(ToolCallAction.Rewrite));
            Assert.That(third.Action, Is.EqualTo(ToolCallAction.Veto));
            Assert.That(third.Reason, Does.Contain("stream_intervention.final.json_repaired"));
        }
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

            using (Assert.EnterMultipleScope())
            {
                Assert.That(third.Action, Is.EqualTo(ToolCallAction.Veto));
                Assert.That(third.Reason, Does.Contain("stream_intervention.final.secret_path"));
            }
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

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Vetoed, Is.True);
            Assert.That(outcome.Reason, Does.Contain("interceptor interno falhou"));
        }
    }

    [Test]
    public void StreamCorrection_JsonIrreparavel_VetoFinal()
    {
        var decision = StreamInterventionRuleService.Evaluate(
            "file_edit", "{\"path\":}", partial: false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Veto));
            Assert.That(decision.Code, Is.EqualTo("invalid_arguments_json"));
        }
    }

    [Test]
    public void StreamCorrection_RaizNaoObjeto_WaitParcialEVetoFinal()
    {
        var partial = StreamInterventionRuleService.Evaluate("file_edit", "[]", partial: true);
        var final = StreamInterventionRuleService.Evaluate("file_edit", "[]", partial: false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(partial.Action, Is.EqualTo(StreamInterventionAction.Wait));
            Assert.That(final.Action, Is.EqualTo(StreamInterventionAction.Veto));
            Assert.That(final.Code, Is.EqualTo("invalid_arguments_json"));
        }
    }

    [Test]
    public void StreamCorrection_PatchComArquivoSecreto_Veto()
    {
        var args = System.Text.Json.JsonSerializer.Serialize(new { patch = "*** Begin Patch\n*** Update File: .env\n@@\n-x\n+y\n*** End Patch" });
        var decision = StreamInterventionRuleService.Evaluate("apply_patch", args);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Veto));
            Assert.That(decision.Code, Is.EqualTo("secret_path"));
        }
    }

    [Test]
    public void StreamCorrection_PatchParcialIncompleto_Wait()
    {
        var args = System.Text.Json.JsonSerializer.Serialize(new { patch = "*** Begin Patch\n*** Update File: a.cs" });
        var decision = StreamInterventionRuleService.ObservePartial("builtin:apply_patch", args);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Wait));
            Assert.That(decision.Code, Is.EqualTo("partial_patch"));
        }
    }

    [Test]
    public void StreamCorrection_PatchSemInicioSemFimESemOperacao_VetosDistintos()
    {
        var semInicio = StreamInterventionRuleService.Evaluate(
            "apply_patch", System.Text.Json.JsonSerializer.Serialize(new { patch = "*** Update File: a.cs\n*** End Patch" }));
        var semFim = StreamInterventionRuleService.Evaluate(
            "apply_patch", System.Text.Json.JsonSerializer.Serialize(new { patch = "*** Begin Patch\n*** Update File: a.cs" }));
        var semOperacao = StreamInterventionRuleService.Evaluate(
            "apply_patch", System.Text.Json.JsonSerializer.Serialize(new { patch = "*** Begin Patch\n*** End Patch" }));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(semInicio.Code, Is.EqualTo("patch_missing_begin"));
            Assert.That(semFim.Code, Is.EqualTo("patch_missing_end"));
            Assert.That(semOperacao.Code, Is.EqualTo("patch_without_operation"));
        }
    }

    [Test]
    public void StreamCorrection_PatchValidoPassaEPatchNaoStringViraVeto()
    {
        var valid = StreamInterventionRuleService.Evaluate(
            "builtin_apply_patch",
            System.Text.Json.JsonSerializer.Serialize(new { patch = "*** Begin Patch\n*** Add File: a.cs\n+x\n*** End Patch" }));
        var nonString = StreamInterventionRuleService.Evaluate(
            "apply_patch", "{\"patch\":42}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid.Action, Is.EqualTo(StreamInterventionAction.Pass));
            Assert.That(nonString.Action, Is.EqualTo(StreamInterventionAction.Veto));
        }
    }

    [Test]
    public void StreamCorrection_ComandoVazioOuNaoString_NaoVeta()
    {
        var empty = StreamInterventionRuleService.Evaluate("shell_exec", "{\"command\":\"\"}");
        var nonString = StreamInterventionRuleService.Evaluate("shell_exec", "{\"command\":42}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(empty.Action, Is.EqualTo(StreamInterventionAction.Pass));
            Assert.That(nonString.Action, Is.EqualTo(StreamInterventionAction.Pass));
        }
    }

    [Test]
    public void StreamCorrection_RmRootEmComandoCompleto_Veto()
    {
        var decision = StreamInterventionRuleService.Evaluate(
            "shell_exec", "{\"command\":\"rm -rf /\"}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Veto));
            Assert.That(decision.Code, Is.EqualTo("destructive_command"));
        }
    }

    [Test]
    public void StreamCorrection_ToolNaoCriticaNaoTemVetoParcialPorPath()
    {
        var decision = StreamInterventionRuleService.ObservePartial(
            "web_search", "{\"path\":\".env\"");
        Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Wait));
    }

    [Test]
    public void StreamCorrection_PropriedadesNaoStringOuComunsNaoVetamPath()
    {
        var decision = StreamInterventionRuleService.Evaluate(
            "file_edit", "{\"path\":42,\"other\":\".env\",\"old\":\"x\",\"new\":\"y\"}");
        Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Pass));
    }

    [Test]
    public void StreamCorrection_SecretLiteral_VetoAntesDeQualquerOutraRegra()
    {
        var decision = StreamInterventionRuleService.Evaluate(
            "shell_exec", """{"command":"export KEY=sk-ant-api03-abcdefghijklmnopqrstuvwxyz"}""");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Veto));
            Assert.That(decision.Code, Is.EqualTo("secret_literal"));
        }
    }

    [Test]
    public void StreamCorrection_ArgumentosNulosVaziosEComandoBenigno_Passam()
    {
        var nulo = StreamInterventionRuleService.Evaluate("shell_exec", null);
        var vazio = StreamInterventionRuleService.Evaluate("shell_exec", "   ");
        var benigno = StreamInterventionRuleService.Evaluate(
            "builtin_shell_exec", "{\"command\":\"echo ok\"}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(nulo.Action, Is.EqualTo(StreamInterventionAction.Pass));
            Assert.That(vazio.Action, Is.EqualTo(StreamInterventionAction.Pass));
            Assert.That(benigno.Action, Is.EqualTo(StreamInterventionAction.Pass));
        }
    }

    [Test]
    public void StreamCorrection_PatchParcialComInicioSemFim_Aguarda()
    {
        var args = System.Text.Json.JsonSerializer.Serialize(new
        {
            patch = "*** Begin Patch\n*** Update File: a.txt\n@@\n-a\n+b",
        });
        var decision = StreamInterventionRuleService.ObservePartial("apply_patch", args);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Wait));
            Assert.That(decision.Code, Is.EqualTo("partial_patch"));
        }
    }

    [TestCase("apply_patch")]
    [TestCase("file_edit")]
    [TestCase("hashline_edit")]
    [TestCase("file_write")]
    [TestCase("notebook_edit")]
    [TestCase("scm_loop")]
    public void StreamCorrection_ToolsCriticasVetamPathSecretoParcial(string tool)
    {
        var decision = StreamInterventionRuleService.ObservePartial(
            tool, "{\"path\":\".env\"");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Veto));
            Assert.That(decision.Code, Is.EqualTo("secret_path"));
        }
    }

    [Test]
    public void StreamCorrection_ComandoAusente_PassaSemVeto()
    {
        var decision = StreamInterventionRuleService.Evaluate("shell_exec", "{}");
        Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Pass));
    }

    [Test]
    public void StreamCorrection_ComandoForbiddenClassificado_Veto()
    {
        var decision = StreamInterventionRuleService.Evaluate(
            "shell_exec", "{\"command\":\"shutdown now\"}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Veto));
            Assert.That(decision.Code, Is.EqualTo("destructive_command"));
        }
    }

    [TestCase("*** Begin Patch\n*** Add File: a.txt\n+x\n*** End Patch")]
    [TestCase("*** Begin Patch\n*** Update File: a.txt\n@@\n-x\n+y\n*** End Patch")]
    [TestCase("*** Begin Patch\n*** Delete File: a.txt\n*** End Patch")]
    public void StreamCorrection_PatchValidoEmCadaOperacao_Passa(string patch)
    {
        var args = System.Text.Json.JsonSerializer.Serialize(new { patch });
        var decision = StreamInterventionRuleService.Evaluate("apply_patch", args);
        Assert.That(decision.Action, Is.EqualTo(StreamInterventionAction.Pass));
    }

    private sealed class ThrowingInterceptor : IRunInterceptor
    {
        public int Order => 1;
        public Task<ToolCallDecision> OnToolCallAsync(ToolCallContext ctx, CancellationToken ct) =>
            throw new InvalidOperationException("boom");
    }
}
