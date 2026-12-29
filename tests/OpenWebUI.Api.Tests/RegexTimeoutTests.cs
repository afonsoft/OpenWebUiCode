using System.Reflection;
using System.Text.RegularExpressions;
using OpenWebUI.Api.Runs;
using OpenWebUI.Infrastructure.Runs;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>Regressão da mitigação ReDoS Sonar S6444 em regexes estáticas.</summary>
[TestFixture]
public sealed class RegexTimeoutTests
{
    [Test]
    public void RegexesEstaticasDeSeguranca_TemTimeoutFinito()
    {
        AssertMultiple(
            (typeof(PrReviewRunNotifier), "MarkerTimestamp"),
            (typeof(PrReviewRunNotifier), "InlineFingerprint"),
            (typeof(PrReviewOutputParser), "SingleJsonFence"),
            (typeof(StreamInterventionRuleService), "RootDelete"),
            (typeof(RunArtifactService), "ScriptTag"),
            (typeof(RunArtifactService), "DangerousLink"),
            (typeof(ContextCompactionService), "DataUrlRe"));
    }

    private static void AssertMultiple(params (Type Type, string Field)[] regexes)
    {
        using (Assert.EnterMultipleScope())
        {
            foreach (var (type, field) in regexes)
            {
                var regex = type
                    .GetField(field, BindingFlags.NonPublic | BindingFlags.Static)
                    ?.GetValue(null) as Regex;
                Assert.That(regex, Is.Not.Null, $"{type.Name}.{field}");
                Assert.That(regex!.MatchTimeout, Is.Not.EqualTo(Regex.InfiniteMatchTimeout),
                    $"{type.Name}.{field} sem timeout");
                Assert.That(regex.MatchTimeout, Is.LessThanOrEqualTo(TimeSpan.FromSeconds(1)),
                    $"{type.Name}.{field} com timeout permissivo demais");
            }
        }
    }
}
