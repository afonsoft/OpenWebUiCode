using Microsoft.Extensions.Configuration;
using OpenWebUI.Infrastructure.SystemPrompt;

namespace OpenWebUI.Api.Completions.Contributors;

/// <summary>
/// Bloco 2: variante pequena por família/modelo (SPEC-20261128-model-prompt-variants).
/// Static porque o conteúdo depende apenas do modelo/configuração, nunca de chat/usuário.
/// </summary>
public sealed class ModelPromptVariantContributor(IConfiguration configuration)
    : ISystemPromptContributor
{
    /// <inheritdoc />
    public int Order => 2;

    /// <inheritdoc />
    public string ContributorId => "model-prompt-variant";

    /// <inheritdoc />
    public PromptPriority Priority => PromptPriority.ToolingDoctrine;

    /// <summary>
    /// Contribui com contexto para o prompt do sistema de forma assíncrona.
    /// </summary>
    public Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx)
    {
        var profile = ModelPromptProfiles.Resolve(provider: null, ctx.Model, configuration);
        if (profile is null)
        {
            return Task.FromResult<IReadOnlyList<string>>([]);
        }
        ctx.PromptProfileId = profile.Id;
        return Task.FromResult<IReadOnlyList<string>>(
            profile.Modules.Select(LoadModule).ToArray());
    }

    /// <summary>
    /// Carrega módulo.
    /// </summary>
    private static string LoadModule(string file)
    {
        using var stream = typeof(ModelPromptVariantContributor).Assembly
            .GetManifestResourceStream($"OpenWebUI.Api.Completions.prompts.{file}")
            ?? throw new InvalidOperationException($"Prompt module '{file}' ausente do assembly.");
        using var reader = new StreamReader(stream);
        return System.Text.RegularExpressions.Regex.Replace(reader.ReadToEnd(), @"\s+", " ",
            System.Text.RegularExpressions.RegexOptions.None, RegexDefaults.MatchTimeout).Trim();
    }
}
