using System.Net;
using System.Text.Json;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>Testes da política tipada de roteamento/fallback (RF-001/RF-002).</summary>
[TestFixture]
public class ModelRoutingPolicyTests
{
    // Covers RF-001: chain:{a,b} vira plano tipado ordenado, sem herança filha.
    [Test]
    public void Parse_Chain_CandidatosOrdenadosComPoliticaEstrutural()
    {
        var plan = ModelRoutingPolicy.Parse(
            "chain:gpt-a,gpt-b", new RetryPolicyOptions(2, 3),
            TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(45));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.Kind, Is.EqualTo(ModelRoutingKind.Chain));
            Assert.That(plan.Candidates.Select(c => c.ModelId),
                Is.EqualTo(["gpt-a", "gpt-b"]));
            Assert.That(plan.Candidates.Select(c => c.QualityOrdinal),
                Is.EqualTo([0, 1]));
            Assert.That(plan.ChildInheritance,
                Is.EqualTo(RoutingChildInheritance.None));
            Assert.That(plan.CostPolicy, Is.EqualTo("budget_tier_gate"));
            Assert.That(plan.QualityPolicy, Is.EqualTo("declared_order"));
            Assert.That(plan.MaxAttemptsPerCandidate, Is.EqualTo(2));
            Assert.That(plan.MaxConsecutiveTimeoutsPerCandidate, Is.EqualTo(3));
            Assert.That(plan.RequestTimeoutSeconds, Is.EqualTo(30));
            Assert.That(plan.StreamIdleTimeoutSeconds, Is.EqualTo(45));
        }
    }

    // Covers RF-001: fusion preserva leader→sidekick e herança explícita dos filhos.
    [Test]
    public void Parse_Fusion_CadeiaEHerancaTipadas()
    {
        var plan = ModelRoutingPolicy.Parse(
            "fusion:l1,l2>s1,s2", RetryPolicyOptions.Default,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.Kind, Is.EqualTo(ModelRoutingKind.Fusion));
            Assert.That(plan.Candidates.Select(c => c.ModelId),
                Is.EqualTo(["l1", "l2", "s1", "s2"]));
            Assert.That(plan.Candidates.Select(c => c.Role),
                Is.EqualTo(["leader", "leader", "sidekick", "sidekick"]));
            Assert.That(plan.ChildInheritance,
                Is.EqualTo(RoutingChildInheritance.SidekicksThenLeadersChain));
            Assert.That(plan.HasStickyProbe, Is.False);
            Assert.That(plan.RequestTimeoutSeconds, Is.Null);
            Assert.That(plan.StreamIdleTimeoutSeconds, Is.Null);
        }
    }

    // Covers RF-001: modelo simples é plano de um candidato e não tem fallback.
    [Test]
    public void Parse_ModeloSimples_UmCandidatoSemFallback()
    {
        var plan = ModelRoutingPolicy.Parse(
            "gpt-a", RetryPolicyOptions.Default,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var decision = ModelRoutingPolicy.EvaluateFallback(plan, 0,
            new ProviderHttpException(HttpStatusCode.BadGateway, null, "{}"),
            toolSideEffectsOccurred: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.Kind, Is.EqualTo(ModelRoutingKind.Single));
            Assert.That(plan.Candidates, Has.Count.EqualTo(1));
            Assert.That(plan.HasStickyProbe, Is.False);
            Assert.That(plan.AdaptiveStickyThreshold, Is.Null);
            Assert.That(plan.AdaptiveProbeIntervalSeconds, Is.Null);
            Assert.That(decision.Action, Is.EqualTo(RoutingFallbackAction.Exhausted));
        }
    }

    // Covers RF-001: adaptive carrega sticky/probe e herança do pool completo.
    [Test]
    public void Parse_Adaptive_PoolComStickyProbe()
    {
        var plan = ModelRoutingPolicy.Parse(
            "adaptive:a,b", RetryPolicyOptions.Default,
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.Kind, Is.EqualTo(ModelRoutingKind.Adaptive));
            Assert.That(plan.Candidates.Select(c => c.ModelId),
                Is.EqualTo(["a", "b"]));
            Assert.That(plan.ChildInheritance,
                Is.EqualTo(RoutingChildInheritance.AdaptiveRef));
            Assert.That(plan.HasStickyProbe, Is.True);
            Assert.That(plan.AdaptiveStickyThreshold, Is.EqualTo(3));
            Assert.That(plan.AdaptiveProbeIntervalSeconds, Is.EqualTo(1800));
        }
    }

    // Covers RF-002: classes transientes documentadas são retryable/fallback-eligible.
    [TestCase(HttpStatusCode.RequestTimeout, RoutingFailureClass.Http408)]
    [TestCase(HttpStatusCode.Conflict, RoutingFailureClass.Http409)]
    [TestCase((HttpStatusCode)425, RoutingFailureClass.Http425)]
    [TestCase(HttpStatusCode.TooManyRequests, RoutingFailureClass.Http429)]
    [TestCase(HttpStatusCode.BadGateway, RoutingFailureClass.HttpServerError)]
    public void ClassifyFailure_StatusTransiente_RetryableEFallbackEligible(
        HttpStatusCode status, RoutingFailureClass expected)
    {
        var assessment = ModelRoutingPolicy.ClassifyFailure(
            new ProviderHttpException(status, null, "{}"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(assessment.Class, Is.EqualTo(expected));
            Assert.That(assessment.Retryable, Is.True);
            Assert.That(assessment.FallbackEligible, Is.True);
        }
    }

    // Covers RF-002: 4xx permanentes não podem queimar candidatos de fallback.
    [TestCase(HttpStatusCode.BadRequest)]
    [TestCase(HttpStatusCode.Unauthorized)]
    [TestCase(HttpStatusCode.Forbidden)]
    [TestCase(HttpStatusCode.NotFound)]
    [TestCase(HttpStatusCode.UnprocessableEntity)]
    public void ClassifyFailure_StatusPermanente_TerminalSemFallback(HttpStatusCode status)
    {
        var assessment = ModelRoutingPolicy.ClassifyFailure(
            new ProviderHttpException(status, null, "{}"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(assessment.Retryable, Is.False);
            Assert.That(assessment.FallbackEligible, Is.False);
            Assert.That(assessment.Terminal, Is.True);
        }
    }

    // Covers RF-002: timeout/reset/stream/context-overflow têm elegibilidade explícita.
    [Test]
    public void ClassifyFailure_TransporteStreamEOverflow_ClassificamCorreto()
    {
        var timeout = ModelRoutingPolicy.ClassifyFailure(new TimeoutException());
        var transport = ModelRoutingPolicy.ClassifyFailure(
            new HttpRequestException("reset"));
        var ioReset = ModelRoutingPolicy.ClassifyFailure(new IOException("stream reset"));
        var stream = ModelRoutingPolicy.ClassifyFailure(
            new ProviderHttpException(HttpStatusCode.BadGateway, null, "{}", midStream: true));
        var overflow = ModelRoutingPolicy.ClassifyFailure(
            new ProviderHttpException(HttpStatusCode.BadRequest, null,
                "{\"error\":{\"code\":\"context_length_exceeded\"}}"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeout.Class, Is.EqualTo(RoutingFailureClass.NetworkTimeout));
            Assert.That(transport.Class, Is.EqualTo(RoutingFailureClass.NetworkReset));
            Assert.That(ioReset.Class, Is.EqualTo(RoutingFailureClass.NetworkReset));
            Assert.That(stream.Class, Is.EqualTo(RoutingFailureClass.StreamInterrupted));
            Assert.That(overflow.Class, Is.EqualTo(RoutingFailureClass.ContextOverflow));
            Assert.That(timeout.FallbackEligible, Is.True);
            Assert.That(transport.FallbackEligible, Is.True);
            Assert.That(ioReset.FallbackEligible, Is.True);
            Assert.That(stream.FallbackEligible, Is.True);
            Assert.That(overflow.Retryable, Is.False);
            Assert.That(overflow.FallbackEligible, Is.True);
        }
    }

    // Covers RF-003: avaliação tipada avança apenas falhas fallback-eligible.
    [Test]
    public void EvaluateFallback_FalhaTransiente_AvancaParaProximoCandidato()
    {
        var plan = ModelRoutingPolicy.Parse(
            "chain:a,b", RetryPolicyOptions.Default,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var ex = new ProviderHttpException(HttpStatusCode.TooManyRequests, null, "{}");

        var decision = ModelRoutingPolicy.EvaluateFallback(plan, 0, ex,
            toolSideEffectsOccurred: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Action, Is.EqualTo(RoutingFallbackAction.Advance));
            Assert.That(decision.NextPosition, Is.EqualTo(1));
            Assert.That(decision.SideEffectFree, Is.True);
            Assert.That(decision.Failure.Class, Is.EqualTo(RoutingFailureClass.Http429));
        }
    }

    // Covers RF-003: 4xx permanente não avança nem consome a cadeia.
    [Test]
    public void EvaluateFallback_FalhaPermanente_NaoAvanca()
    {
        var plan = ModelRoutingPolicy.Parse(
            "chain:a,b", RetryPolicyOptions.Default,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var ex = new ProviderHttpException(HttpStatusCode.BadRequest, null, "{}");

        var decision = ModelRoutingPolicy.EvaluateFallback(plan, 0, ex,
            toolSideEffectsOccurred: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Action,
                Is.EqualTo(RoutingFallbackAction.PermanentFailure));
            Assert.That(decision.NextPosition, Is.Null);
            Assert.That(decision.SideEffectFree, Is.True);
        }
    }

    // Covers RF-003: efeito colateral de tool bloqueia fallback mesmo transitório.
    [Test]
    public void EvaluateFallback_ComToolSideEffect_BloqueiaFallback()
    {
        var plan = ModelRoutingPolicy.Parse(
            "chain:a,b", RetryPolicyOptions.Default,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var ex = new ProviderHttpException(HttpStatusCode.BadGateway, null, "{}");

        var decision = ModelRoutingPolicy.EvaluateFallback(plan, 0, ex,
            toolSideEffectsOccurred: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Action,
                Is.EqualTo(RoutingFallbackAction.BlockedBySideEffects));
            Assert.That(decision.SideEffectFree, Is.False);
            Assert.That(decision.NextPosition, Is.Null);
        }
    }

    // Covers RF-003: último candidato transitório esgota a cadeia sem próximo.
    [Test]
    public void EvaluateFallback_UltimoCandidato_EsgotaCadeia()
    {
        var plan = ModelRoutingPolicy.Parse(
            "chain:a,b", RetryPolicyOptions.Default,
            Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        var ex = new ProviderHttpException(HttpStatusCode.BadGateway, null, "{}");

        var decision = ModelRoutingPolicy.EvaluateFallback(plan, 1, ex,
            toolSideEffectsOccurred: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decision.Action, Is.EqualTo(RoutingFallbackAction.Exhausted));
            Assert.That(decision.NextPosition, Is.Null);
        }
    }

    // Covers RF-002: corpo seguro de sobrecarga classifica sem copiar o body.
    [Test]
    public void ClassifyFailure_ProviderOverload_RetryableEFallbackEligible()
    {
        var assessment = ModelRoutingPolicy.ClassifyFailure(
            new ProviderHttpException(HttpStatusCode.ServiceUnavailable, null,
                "{\"error\":{\"type\":\"overloaded_error\"}}"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(assessment.Class,
                Is.EqualTo(RoutingFailureClass.ProviderOverload));
            Assert.That(assessment.Retryable, Is.True);
            Assert.That(assessment.FallbackEligible, Is.True);
        }
    }

    // Covers RF-002: quota/billing esgotada não retenta o mesmo modelo,
    // mas continua fallback-eligible para preservar o contrato masked-200/402.
    [Test]
    public void ClassifyFailure_PaymentRequired_ElegivelParaFallbackSemRetry()
    {
        var assessment = ModelRoutingPolicy.ClassifyFailure(
            new ProviderHttpException(HttpStatusCode.PaymentRequired, null,
                "{\"error\":{\"type\":\"insufficient_quota\"}}"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(assessment.Class,
                Is.EqualTo(RoutingFailureClass.ProviderQuotaExhausted));
            Assert.That(assessment.Retryable, Is.False);
            Assert.That(assessment.FallbackEligible, Is.True);
            Assert.That(assessment.Terminal, Is.False);
        }
    }

    // Covers RF-002: erro mid-stream com status terminal continua terminal;
    // a interrupção do stream não transforma auth/schema em fallback.
    [Test]
    public void ClassifyFailure_MidStreamComStatusTerminal_NaoViraFallback()
    {
        var assessment = ModelRoutingPolicy.ClassifyFailure(
            new ProviderHttpException(HttpStatusCode.Unauthorized, null, "{}",
                midStream: true));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(assessment.Class, Is.EqualTo(RoutingFailureClass.Authentication));
            Assert.That(assessment.FallbackEligible, Is.False);
            Assert.That(assessment.Terminal, Is.True);
        }
    }

    // Covers RF-002: modelo bloqueado por permissão/catalog policy é terminal.
    [Test]
    public void ClassifyFailure_ModeloDesabilitado_TerminalComoPermissao()
    {
        var assessment = ModelRoutingPolicy.ClassifyFailure(
            new ModelDisabledException("openai", "gpt-x"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(assessment.Class, Is.EqualTo(RoutingFailureClass.ModelPermission));
            Assert.That(assessment.FallbackEligible, Is.False);
            Assert.That(assessment.Terminal, Is.True);
        }
    }

    // Covers RF-002: cancelamento e resposta malformada são terminais.
    [Test]
    public void ClassifyFailure_CancelamentoEMalformed_SaoTerminais()
    {
        var cancelled = ModelRoutingPolicy.ClassifyFailure(
            new OperationCanceledException());
        var malformed = ModelRoutingPolicy.ClassifyFailure(
            new JsonException("bad provider json"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cancelled.Class, Is.EqualTo(RoutingFailureClass.Cancellation));
            Assert.That(cancelled.FallbackEligible, Is.False);
            Assert.That(malformed.Class,
                Is.EqualTo(RoutingFailureClass.MalformedProviderResponse));
            Assert.That(malformed.FallbackEligible, Is.False);
        }
    }
}
