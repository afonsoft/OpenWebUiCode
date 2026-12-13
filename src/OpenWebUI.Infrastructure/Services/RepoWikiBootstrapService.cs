using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Bootstrap assíncrono da wiki organizacional: transforma artefatos
/// versionados do próprio repo em sugestões pendentes, nunca publicando
/// automaticamente nem usando memórias pessoais como fonte.
/// </summary>
public sealed class RepoWikiBootstrapService(
    AppDbContext db,
    ProviderService providers,
    ModelRoleResolver roles,
    RepoWikiService wiki,
    RepoWikiFeatureService features,
    RepoOrientationService orientation,
    IHostEnvironment env,
    ILogger<RepoWikiBootstrapService> logger)
{
    /// <summary>Máximo de sugestões por ciclo/repo.</summary>
    public const int MaxSuggestions = 5;

    private const int MaxSourceChars = 9000;
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(60);

    /// <summary>Processa markers devidos, um repo por vez.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        if (!await features.EnabledAsync(ct))
        {
            return 0;
        }
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var dueBefore = now - (long)RetryInterval.TotalSeconds;
        var markers = await db.RepoWikiBootstraps
            .Where(b => b.Status == "queued"
                || (b.Status == "failed" && b.LastAttemptAt <= dueBefore))
            .OrderBy(b => b.UpdatedAt)
            .Take(3)
            .ToListAsync(ct);
        var processed = 0;
        foreach (var marker in markers)
        {
            ct.ThrowIfCancellationRequested();
            await ProcessAsync(marker, ct);
            processed++;
        }
        return processed;
    }

    private async Task ProcessAsync(RepoWikiBootstrap marker, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        marker.Status = "running";
        marker.LastAttemptAt = now;
        marker.UpdatedAt = now;
        marker.Reason = null;
        await db.SaveChangesAsync(ct);
        try
        {
            var generated = await GenerateAsync(marker.RepoSlug, marker.RequestedByUserId, ct);
            marker.Status = "succeeded";
            marker.LastSuccessAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            marker.Reason = generated == 0 ? "no_new_suggestions" : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "bootstrap da wiki falhou para {Repo}", marker.RepoSlug);
            marker.Status = "failed";
            marker.Reason = "provider_or_source_error";
        }
        marker.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await db.SaveChangesAsync(ct);
    }

    private async Task<int> GenerateAsync(
        string repoSlug, string? requestedByUserId, CancellationToken ct)
    {
        var workspace = await FindWorkspaceAsync(repoSlug, ct);
        if (workspace is null)
        {
            throw new InvalidOperationException("workspace_not_found");
        }
        // O bundle é lido do checkout do dono do workspace. Ele só pode ir ao
        // provider desse mesmo usuário; usar o provider de quem clicou refresh
        // enviaria conteúdo potencialmente privado através do isolamento.
        var providerUserId = workspace.Value.UserId;
        var suggestionUserId = requestedByUserId ?? providerUserId;

        var sourceBundle = BuildSourceBundle(workspace.Value.Workdir);
        if (sourceBundle is null)
        {
            throw new InvalidOperationException("sources_not_found");
        }
        var model = await roles.ResolveAsync("memory", providerUserId, string.Empty, ct);
        if (string.IsNullOrWhiteSpace(model))
        {
            throw new InvalidOperationException("model_not_found");
        }

        var prompt = $$"""
            Create up to {{MaxSuggestions}} organization wiki suggestions for repository {{repoSlug}}.
            Use ONLY the repository artifacts below as evidence. Do not use personal memories.
            Return STRICT JSON array; each object: slug,title,kind,summary,content,rationale,sources.
            slug kebab-case; kind one of overview, architecture, operations, conventions, decisions, pitfalls, runbook, reference.
            Sources must be repository-relative paths present in the evidence. If evidence is insufficient, return [].

            Repository artifacts:
            {{sourceBundle}}
            """;
        var reply = await providers.CompleteAsync(
            new ChatCompletionRequest(
                model, [new ChatCompletionMessage("user", prompt)], Stream: false),
            providerUserId, ct);
        var suggestions = ParseSuggestions(reply);
        var created = 0;
        foreach (var item in suggestions.Take(MaxSuggestions))
        {
            var sources = SafeExistingSources(item.Sources, workspace.Value.Workdir);
            if (sources.Count == 0)
            {
                continue;
            }
            var (_, error) = await wiki.CreateSuggestionAsync(
                repoSlug, item with { Sources = sources }, suggestionUserId, "bootstrap", ct);
            if (error == RepoWikiError.None)
            {
                created++;
            }
        }
        return created;
    }

    /// <summary>Fontes bootstrap precisam ser caminhos relativos existentes
    /// dentro do checkout — nunca path absoluto, traversal ou symlink.</summary>
    private static List<string> SafeExistingSources(
        IReadOnlyList<string>? sources, string workdir)
    {
        var root = Path.GetFullPath(workdir);
        var output = new List<string>();
        foreach (var raw in sources ?? [])
        {
            var rel = raw.Trim().Replace('\\', '/');
            if (rel.Length == 0 || rel.StartsWith('/') || rel.Split('/').Contains(".."))
            {
                continue;
            }
            var full = Path.GetFullPath(Path.Join(root, rel));
            if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || RepoFileIndexService.HasReparsePointInPath(root, full)
                || !File.Exists(full) || new FileInfo(full).LinkTarget is not null)
            {
                continue;
            }
            output.Add(rel);
        }
        return output.Distinct(StringComparer.Ordinal).ToList();
    }

    private async Task<(string UserId, string Workdir)?> FindWorkspaceAsync(
        string repoSlug, CancellationToken ct)
    {
        var rows = await db.ConfigEntries.AsNoTracking()
            .Where(c => c.Key.EndsWith(":workspace.repo"))
            .ToListAsync(ct);
        var opts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        foreach (var row in rows)
        {
            WorkspaceRepoBinding? binding;
            try
            {
                binding = JsonSerializer.Deserialize<WorkspaceRepoBinding>(row.ValueJson, opts);
            }
            catch (JsonException)
            {
                continue;
            }
            if (binding?.IsRepoVerified is not true
                || !string.Equals(
                    RepoWikiValidation.NormalizeRepoSlug(binding?.Repo), repoSlug,
                    StringComparison.Ordinal))
            {
                continue;
            }
            const string suffix = ":workspace.repo";
            string? userId = null;
            if (row.Key.StartsWith("u:", StringComparison.Ordinal))
            {
                userId = row.Key[2..(row.Key.Length - suffix.Length)];
            }
            else if (row.Key.StartsWith("chat:", StringComparison.Ordinal))
            {
                var chatId = row.Key[5..(row.Key.Length - suffix.Length)];
                userId = await db.Chats.AsNoTracking()
                    .Where(c => c.Id == chatId)
                    .Select(c => c.UserId)
                    .FirstOrDefaultAsync(ct);
            }
            if (userId is null || string.IsNullOrWhiteSpace(binding?.Dir))
            {
                continue;
            }
            var workdir = Path.Join(
                DataPaths.Root(env.ContentRootPath), "workspaces", userId, binding.Dir);
            if (Directory.Exists(workdir))
            {
                return (userId, workdir);
            }
        }
        return null;
    }

    private string? BuildSourceBundle(string workdir)
    {
        var sb = new StringBuilder();
        foreach (var name in new[] { "README.md", "AGENTS.md", "CLAUDE.md" })
        {
            var path = Path.Join(workdir, name);
            if (!File.Exists(path))
            {
                continue;
            }
            if (RepoFileIndexService.HasReparsePointInPath(workdir, path)
                || new FileInfo(path).LinkTarget is not null)
            {
                continue;
            }
            var text = ReadTextCap(path, 2500);
            sb.Append("\n--- ").Append(name).Append(" ---\n").Append(text).Append('\n');
        }
        if (RepoFileIndexService.Build(workdir) is { } index)
        {
            sb.Append("\n--- curated memory/wiki index ---\n").Append(index);
            foreach (var line in index.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(3))
            {
                var rel = line.TrimStart('-', ' ').Split(' ', '—')[0].Trim();
                var file = Path.Join(workdir, rel.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(file)
                    && !RepoFileIndexService.HasReparsePointInPath(workdir, file))
                {
                    var text = ReadTextCap(file, 1800);
                    sb.Append("\n--- ").Append(rel).Append(" ---\n").Append(text).Append('\n');
                }
            }
        }
        sb.Append("\n--- repo orientation map ---\n")
            .Append(orientation.GetSnapshot(workdir, 1800).Map);
        if (sb.Length > MaxSourceChars)
        {
            sb.Length = MaxSourceChars;
        }
        return sb.Length == 0 ? null : sb.ToString();
    }

    private static string ReadTextCap(string path, int maxChars)
    {
        var buffer = new char[maxChars + 1];
        using var reader = new StreamReader(path);
        var read = reader.ReadBlock(buffer, 0, buffer.Length);
        return new string(buffer, 0, Math.Min(read, maxChars));
    }

    private static List<RepoWikiSuggestionRequest> ParseSuggestions(string reply)
    {
        try
        {
            var start = reply.IndexOf('[', StringComparison.Ordinal);
            var end = reply.LastIndexOf(']');
            if (start < 0 || end <= start)
            {
                return [];
            }
            using var doc = JsonDocument.Parse(reply[start..(end + 1)]);
            var output = new List<RepoWikiSuggestionRequest>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                output.Add(new RepoWikiSuggestionRequest(
                    Get(item, "slug"), Get(item, "title"), Get(item, "kind"),
                    Get(item, "summary"), Get(item, "content"), Get(item, "rationale"),
                    item.TryGetProperty("sources", out var arr) && arr.ValueKind == JsonValueKind.Array
                        ? arr.EnumerateArray().Select(x => x.GetString() ?? string.Empty).ToList()
                        : []));
            }
            return output;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string? Get(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

/// <summary>Scheduler horário do bootstrap de wiki por repositório.</summary>
public sealed class RepoWikiBootstrapScheduler(
    IServiceScopeFactory scopeFactory,
    ILogger<RepoWikiBootstrapScheduler> logger) : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromHours(1);
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(5);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<RepoWikiBootstrapService>()
                    .RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Tick do bootstrap repo-wiki falhou.");
            }
            try
            {
                await Task.Delay(Tick, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
