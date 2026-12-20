using Microsoft.AspNetCore.DataProtection;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>Formatos persistidos de proteção dos valores do vault.</summary>
public static class SecretProtectionFormats
{
    /// <summary>Formato legado: valor em texto claro dentro do JSON do kv.</summary>
    public const string PlaintextV1 = "v1";

    /// <summary>Formato v2 protegido por ASP.NET Core Data Protection.</summary>
    public const string AspNetDataProtectionV2 = "v2:aspnet-dataprotection";
}

/// <summary>
/// Abstração do key provider do vault de secrets. O provider default usa
/// ASP.NET Core Data Protection; uma implementação futura pode delegar a
/// KMS/KeyVault sem mudar o <see cref="UserSecretsService"/>.
/// </summary>
public interface ISecretValueProtector
{
    /// <summary>Identificador persistido do formato/provider.</summary>
    string Format { get; }

    /// <summary>Indica se o provider consegue desproteger um formato persistido.</summary>
    /// <param name="format">Valor de metadata persistido no secret.</param>
    bool CanUnprotect(string format);

    /// <summary>Protege um plaintext para persistência.</summary>
    string Protect(string plaintext);

    /// <summary>Desprotege um ciphertext no formato persistido informado.</summary>
    /// <param name="format">Formato previamente aceito por <see cref="CanUnprotect"/>.</param>
    /// <param name="protectedValue">Ciphertext persistido.</param>
    string Unprotect(string format, string protectedValue);
}

/// <summary>
/// Implementação self-hosted default baseada em ASP.NET Core Data Protection.
/// O key ring é configurado na composição da aplicação e persistido no volume
/// de dados; payloads antigos continuam legíveis enquanto a chave estiver no ring.
/// </summary>
public sealed class DataProtectionSecretValueProtector : ISecretValueProtector
{
    private const string Purpose = "OpenWebUI.UserSecrets.v2";
    private readonly IDataProtector _protector;

    /// <summary>Cria o protector com purpose isolado do vault.</summary>
    public DataProtectionSecretValueProtector(IDataProtectionProvider provider) =>
        _protector = provider.CreateProtector(Purpose);

    /// <inheritdoc />
    public string Format => SecretProtectionFormats.AspNetDataProtectionV2;

    /// <inheritdoc />
    public bool CanUnprotect(string format) =>
        string.Equals(format, Format, StringComparison.Ordinal);

    /// <inheritdoc />
    public string Protect(string plaintext) => _protector.Protect(plaintext);

    /// <inheritdoc />
    public string Unprotect(string format, string protectedValue) =>
        CanUnprotect(format)
            ? _protector.Unprotect(protectedValue)
            : throw new InvalidOperationException("unsupported secret protection format");
}
