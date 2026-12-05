using OpenWebUI.Application.Contracts;
using OpenWebUI.Application.Interfaces;

namespace OpenWebUI.Infrastructure.Services.Image;

/// <summary>
/// Base dos motores de imagem: herda os helpers HTTP de
/// <see cref="MediaEngineBase"/> e acrescenta o contrato
/// <see cref="IImageEngine"/> (geração, edição, teste).
/// </summary>
public abstract class ImageEngineBase(IHttpClientFactory httpClientFactory)
    : MediaEngineBase(httpClientFactory), IImageEngine
{
    /// <inheritdoc />
    public abstract string Name { get; }

    /// <inheritdoc />
    public virtual bool SupportsEdit => false;

    /// <summary>
    /// Gera o conteúdo solicitado de forma assíncrona.
    /// </summary>
    public abstract Task<IReadOnlyList<byte[]>> GenerateAsync(
        ImagesConfig config, string prompt, int n, string? size, CancellationToken ct);

    /// <summary>
    /// Edita o registro informado de forma assíncrona.
    /// </summary>
    public virtual Task<byte[]> EditAsync(
        ImagesConfig config, byte[] sourceImage, string prompt, string? size, CancellationToken ct) =>
        throw new InvalidOperationException($"O motor '{Name}' não suporta edição de imagem.");

    /// <summary>
    /// Executa a verificação de integridade ou comportamento de forma assíncrona.
    /// </summary>
    public abstract Task<(bool Ok, string Detail)> TestAsync(ImagesConfig config, CancellationToken ct);
}
