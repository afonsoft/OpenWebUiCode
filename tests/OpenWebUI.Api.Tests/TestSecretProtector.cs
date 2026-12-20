using System.Text;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>Protector reversível simples para testes unitários sem key ring real.</summary>
internal sealed class TestSecretProtector : ISecretValueProtector
{
    public string Format => SecretProtectionFormats.AspNetDataProtectionV2;

    public bool CanUnprotect(string format) =>
        string.Equals(format, Format, StringComparison.Ordinal);

    public string Protect(string plaintext) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext))
        + "." + Guid.NewGuid().ToString("N");

    public string Unprotect(string format, string protectedValue)
    {
        var separator = protectedValue.IndexOf('.', StringComparison.Ordinal);
        var payload = separator < 0 ? protectedValue : protectedValue[..separator];
        return Encoding.UTF8.GetString(Convert.FromBase64String(payload));
    }
}
