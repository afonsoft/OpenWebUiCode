using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261229-fusion-dynamic-routing (J3): extração estrutural de
/// métricas de eval — custo/delegação/switch/review/cache de MetaJson +
/// eventos duráveis, com degradação para cobertura desconhecida.
/// </summary>
[TestFixture]
public sealed class FusionEvalMetricsTests
{
    [Test]
    public void MetaNull_ZerosENullsSemLancar()
    {
        var m = FusionEvalMetrics.Extract(null, []);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(m.BillableInputTokens, Is.Null);
            Assert.That(m.Delegations, Is.Zero);
            Assert.That(m.Switches, Is.Zero);
            Assert.That(m.ReviewNudges, Is.Zero);
        }
    }

    [Test]
    public void MetaMalformado_NaoLanca()
    {
        var m = FusionEvalMetrics.Extract("{not json", []);
        Assert.That(m.BillableInputTokens, Is.Null);
    }

    [Test]
    public void BillableDoLoopPrincipal_Extraido()
    {
        var meta = """{"billableInputTokens":100,"billableOutputTokens":40,"costUsd":0.005}""";
        var m = FusionEvalMetrics.Extract(meta, []);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(m.BillableInputTokens, Is.EqualTo(100));
            Assert.That(m.BillableOutputTokens, Is.EqualTo(40));
            Assert.That(m.CostUsd, Is.EqualTo(0.005));
        }
    }

    [Test]
    public void AuxiliarReportada_SomaAoBillableDaRun()
    {
        // RF-008: compaction/keepalive são custo real controlado pela run —
        // entram no total billable quando reportados.
        var meta = """
            {"billableInputTokens":100,"billableOutputTokens":40,
             "auxiliary":[{"category":"compaction","coverage":"reported",
               "billableInputTokens":500,"billableOutputTokens":60}]}
            """;
        var m = FusionEvalMetrics.Extract(meta, []);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(m.BillableInputTokens, Is.EqualTo(600));
            Assert.That(m.BillableOutputTokens, Is.EqualTo(100));
            Assert.That(m.AuxiliaryCalls, Is.EqualTo(1));
        }
    }

    [Test]
    public void CacheTokens_SomadosDosSteps()
    {
        var meta = """
            {"perStep":[{"step":1,"cachedTokens":200,"cacheWriteTokens":50},
                        {"step":2,"cachedTokens":300}]}
            """;
        var m = FusionEvalMetrics.Extract(meta, []);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(m.CachedTokens, Is.EqualTo(500));
            Assert.That(m.CacheWriteTokens, Is.EqualTo(50));
        }
    }

    [Test]
    public void Eventos_DelegacaoSwitchReview_Contados()
    {
        var events = new[]
        {
            ("routing_decision", """{"action":"SelectChildCandidate"}"""),
            ("routing_decision", """{"action":"SwitchToLeader"}"""),
            ("routing_decision", """{"action":"Hold"}"""),
            ("fusion_review_gate", """{"status":"nudge"}"""),
        };
        var m = FusionEvalMetrics.Extract(null, events);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(m.Delegations, Is.EqualTo(1));
            Assert.That(m.Switches, Is.EqualTo(1));
            Assert.That(m.ReviewNudges, Is.EqualTo(1));
        }
    }

    [Test]
    public void PayloadComEnvelope_ActionLidaDoNivelAninhado()
    {
        var events = new[]
        {
            ("routing_decision", """{"payload":{"action":"EscalateForReview"}}"""),
        };
        var m = FusionEvalMetrics.Extract(null, events);
        Assert.That(m.Switches, Is.EqualTo(1));
    }

    [Test]
    public void ModeOf_ParamsAusenteOuMalformado_Default()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FusionEvalMetrics.ModeOf(null), Is.EqualTo("default"));
            Assert.That(FusionEvalMetrics.ModeOf("{bad"), Is.EqualTo("default"));
            Assert.That(FusionEvalMetrics.ModeOf("{}"), Is.EqualTo("default"));
        }
    }

    [Test]
    public void ModeOf_FusionRouterPresente_Devolve()
    {
        Assert.That(FusionEvalMetrics.ModeOf(
            """{"fusionRouter":"economy"}"""), Is.EqualTo("economy"));
    }
}
