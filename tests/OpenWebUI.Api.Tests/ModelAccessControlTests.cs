using System.Collections.Frozen;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>Testes unitários da matriz de grants legados de modelos custom.</summary>
[TestFixture]
public class ModelAccessControlTests
{
    private static readonly FrozenSet<string> NoGroups = Enumerable.Empty<string>().ToFrozenSet();

    private static readonly User RegularUser = new()
    {
        Id = "u1", Name = "U1", Email = "u1@access.local", Role = UserRoles.User,
    };

    [TestCase("""[{"principal_type":"user","principal_id":"u1","permission":"read"}]""", true)]
    [TestCase("""[{"principal_type":"user","principal_id":"other","permission":"read"}]""", false)]
    [TestCase("""[{"principal_type":"group","principal_id":"g1","permission":"write"}]""", true)]
    [TestCase("""[{"principal_type":"group","principal_id":"g2","permission":"write"}]""", false)]
    [TestCase("""[{"principal_type":"*","principal_id":"any","permission":"read"}]""", true)]
    [TestCase("""[{"principal_type":"user","principal_id":"*","permission":"read"}]""", true)]
    [TestCase("""[{"principal_type":"user","principal_id":"u1","permission":"execute"}]""", false)]
    public void HasAccess_MatrizDeGrants(string grantsJson, bool expected)
    {
        var groups = new HashSet<string>(StringComparer.Ordinal) { "g1" };

        Assert.That(ModelAccessControl.HasAccess(
            RegularUser, "owner", grantsJson, groups), Is.EqualTo(expected));
    }

    [Test]
    public void HasAccess_OwnerAdminSemGrantsEArrayVazio()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ModelAccessControl.HasAccess(
                RegularUser, "u1", "[]", NoGroups), Is.True, "owner sempre passa");
            Assert.That(ModelAccessControl.HasAccess(
                new User
                {
                    Id = "admin1", Name = "Admin", Email = "admin@access.local",
                    Role = UserRoles.Admin,
                }, "owner", "[]", NoGroups), Is.True, "admin sempre passa");
            Assert.That(ModelAccessControl.HasAccess(
                RegularUser, "owner", null, NoGroups), Is.True, "sem grants preserva visibilidade do chamador");
            Assert.That(ModelAccessControl.HasAccess(
                RegularUser, "owner", "[]", NoGroups), Is.True, "array vazio não restringe");
        }
    }
}
