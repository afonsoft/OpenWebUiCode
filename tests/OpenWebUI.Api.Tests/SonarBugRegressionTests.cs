using System.Collections.Immutable;
using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Api.Tests;

/// <summary>Regressões dos bugs estruturais reportados pelo scan Sonar real.</summary>
[TestFixture]
public sealed class SonarBugRegressionTests
{
    [Test]
    public void RepoWikiValidation_ConjuntosPublicos_SaoImutaveis()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(RepoWikiValidation.Kinds, Is.InstanceOf<IImmutableSet<string>>());
            Assert.That(RepoWikiValidation.Sources, Is.InstanceOf<IImmutableSet<string>>());
        }
    }
}
