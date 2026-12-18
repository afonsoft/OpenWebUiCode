using System.Text.RegularExpressions;
using Ganss.Xss;
using Markdig;

namespace OpenWebUI.Client.Services;

/// <summary>Renderiza Markdown em HTML sanitizado, seguro para exibição.</summary>
public static partial class MarkdownService
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .Build();

    private static readonly HtmlSanitizer Sanitizer = CreateSanitizer();
    private static readonly HtmlSanitizer NoMediaSanitizer = CreateNoMediaSanitizer();

    /// <summary>Converte Markdown em HTML sanitizado.</summary>
    /// <param name="markdown">Texto em Markdown.</param>
    /// <returns>HTML seguro para injeção via MarkupString.</returns>
    public static string ToHtml(string? markdown) =>
        ToHtml(markdown, Sanitizer);

    /// <summary>
    /// Converte Markdown sem mídias embutidas. Usado em superfícies efêmeras
    /// com dados de repositório ainda não confiáveis: impedir tags de mídia
    /// evita requisições externas de rastreamento ao abrir o output.
    /// </summary>
    /// <param name="markdown">Texto em Markdown.</param>
    /// <returns>HTML seguro para injeção via MarkupString.</returns>
    public static string ToHtmlWithoutMedia(string? markdown) =>
        ToHtml(markdown, NoMediaSanitizer);

    private static string ToHtml(string? markdown, HtmlSanitizer sanitizer)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return string.Empty;
        }

        var html = Markdown.ToHtml(markdown, Pipeline);
        return OpenLinksInNewTab(sanitizer.Sanitize(html));
    }

    /// <summary>
    /// Links externos abrem em nova aba (comportamento do upstream): o
    /// target/rel é injetado depois do sanitize — o sanitizer não precisa
    /// liberar os atributos e nenhum esquema perigoso passa (o href já
    /// foi validado). Âncoras internas (#footnote, #heading) ficam na
    /// mesma aba.
    /// </summary>
    private static string OpenLinksInNewTab(string html) =>
        AnchorTagRegex().Replace(html, m => m.Groups[1].Value.StartsWith('#')
            ? m.Value
            : $"<a href=\"{m.Groups[1].Value}\" target=\"_blank\" rel=\"noopener noreferrer\"");

    /// <summary>
    /// Retorna a expressão regular usada para anchor tag.
    /// </summary>
    [GeneratedRegex("<a href=\"([^\"]*)\"")]
    private static partial Regex AnchorTagRegex();

    /// <summary>
    /// Cria sanitizer.
    /// </summary>
    private static HtmlSanitizer CreateSanitizer()
    {
        var sanitizer = new HtmlSanitizer();
        sanitizer.AllowedAttributes.Add("class");
        sanitizer.AllowedAttributes.Add("id");
        return sanitizer;
    }

    /// <summary>
    /// Cria sanitizer sem mídias embutidas ou frames — tags que disparam
    /// requisições externas apenas por renderizarem na tela.
    /// </summary>
    private static HtmlSanitizer CreateNoMediaSanitizer()
    {
        var sanitizer = CreateSanitizer();
        foreach (var tag in new[]
        {
            "img", "picture", "video", "audio", "source", "track",
            "iframe", "embed", "object", "svg",
        })
        {
            sanitizer.AllowedTags.Remove(tag);
        }
        return sanitizer;
    }
}
