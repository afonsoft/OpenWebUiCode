using Microsoft.EntityFrameworkCore;
using OpenWebUI.Api.Completions;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;
using OpenWebUI.Infrastructure.SystemPrompt;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261226-prompt-golden-manifests: goldens estruturais do manifesto
/// de prompt, sem copiar conteúdo para metadata.
/// </summary>
[TestFixture]
public class PromptGoldenManifestTests
{
    private const string SafeHash = "10a87133a313ecf05f5be2f63a927977b5347ec0578bb5d21fcab2f86695d49c";
    private const string OrientHash = "98a4268d75efb3ff39607e12060caae7d30bba7b2d4c1527fd3dc77252041e47";
    private const string UserHash = "92b7b421992ef490f3b75898ec0e511f1a5c02422819d89719b20362b023ee4f";
    private const string OptionalHash = "ae26d4ac08c9577600d3bd5e4216327c63d810d698acc680aa058d91487745bb";
    private const string LowHash = "5fbdda1b8c72e849493a8534652682ed35b5bde51896cd1f457278883b0c5cf4";
    private const string StableHash = "5d8cbcc61af32e61d54a827b393866a857d50ef2468cea6b441e230cc912cbe2";
    private const string DynamicHash = "5537e040788ff438329ed5ed13aad214b4bfdfe29379e1415e5926fcc76d9897";
    private const string ScarceStableHash = "2c738a6efde85ac95d37c669225b2320bd07d79a049e43491adf0384f25afa08";
    private const string MandatoryHash = "461fe4627266ef80603ebf19365ef364453a12ebb25cf6a9d3181f330ea34f6b";
    private const string ScarceHash = "558fe061174816b78a57a1364a0d14fd5bf17262d8470120ca50f0e8b04f0c8f";

    private string _dbPath = null!;
    private AppDbContext _db = null!;
    private ConfigService _config = null!;

    [SetUp]
    public void SetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"owui-pgm-{Guid.NewGuid():N}.db");
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);
        _db.Database.EnsureCreated();
        _config = new ConfigService(_db, TestCache.Create());
    }

    [TearDown]
    public void TearDown()
    {
        _db.Dispose();
        if (File.Exists(_dbPath))
        {
            TestInfra.DeleteDb(_dbPath);
        }
    }

    // Covers RF-001/RF-002/AC-01: fixture amplo fixa tupla, hashes e ordem.
    [Test]
    public async Task Pipeline_FixtureAmplo_ManifestGoldenExato()
    {
        await _config.SetAsync("context_window:fake:1:tokens", 128_000L);

        var (effective, diagnostics) = await RunAsync(AmpleContributors());

        string[] expectedSystems = ["SAFE\n\nORIENT", "USER\n\nOPTIONAL"];
        var systems = effective.Messages
            .Where(m => m.Role == "system").Select(m => m.Content).ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(systems, Is.EqualTo(expectedSystems));
            Assert.That(ManifestLines(diagnostics), Is.EqualTo(ExpectedAmpleLines()));
            Assert.That(diagnostics.BudgetChars, Is.EqualTo(128_000));
            Assert.That(diagnostics.BudgetStatus, Is.EqualTo(PromptBudgetStatus.Ok));
            Assert.That(diagnostics.OriginalChars, Is.EqualTo(22));
            Assert.That(diagnostics.AllocatedChars, Is.EqualTo(22));
            Assert.That(diagnostics.StableChars, Is.EqualTo(12));
            Assert.That(diagnostics.DynamicChars, Is.EqualTo(14));
            Assert.That(diagnostics.TotalSystemChars, Is.EqualTo(26));
            Assert.That(diagnostics.EstimatedSystemPromptTokens, Is.EqualTo(7));
            Assert.That(diagnostics.TokenEstimator, Is.EqualTo("chars_div_4_ceiling"));
            Assert.That(diagnostics.StablePrefixHash, Is.EqualTo(StableHash));
            Assert.That(diagnostics.DynamicSuffixHash, Is.EqualTo(DynamicHash));
            Assert.That(diagnostics.BudgetEnforced, Is.True);
            Assert.That(diagnostics.BudgetContextWindowTokens, Is.EqualTo(128_000));
            Assert.That(diagnostics.BudgetModelWindowKnown, Is.True);
            Assert.That(diagnostics.BudgetToolSchemaTokens, Is.EqualTo(4_096));
            Assert.That(diagnostics.BudgetMediaTokens, Is.Zero);
            Assert.That(diagnostics.BudgetOutputReserveTokens, Is.EqualTo(4_096));
            Assert.That(diagnostics.BudgetSafetyMarginTokens, Is.EqualTo(10_240));
            Assert.That(diagnostics.BudgetConversationReserveTokens, Is.EqualTo(4_096));
            Assert.That(diagnostics.BudgetMaxSharePercent, Is.EqualTo(25));
            Assert.That(System.Text.Json.JsonSerializer.Serialize(diagnostics),
                Does.Not.Contain("SAFE").And.Not.Contain("ORIENT")
                    .And.Not.Contain("USER\n\nOPTIONAL"));
        }
    }

    // Covers RF-002/AC-02: mesma entrada repete prompt, hashes e decisões.
    [Test]
    public async Task Pipeline_FixtureRepetido_Deterministico()
    {
        await _config.SetAsync("context_window:fake:1:tokens", 128_000L);

        var first = await RunAsync(AmpleContributors());
        var second = await RunAsync(AmpleContributors());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SystemText(second.Effective), Is.EqualTo(SystemText(first.Effective)));
            Assert.That(ManifestLines(second.Diagnostics), Is.EqualTo(ManifestLines(first.Diagnostics)));
            Assert.That(second.Diagnostics.StablePrefixHash, Is.EqualTo(first.Diagnostics.StablePrefixHash));
            Assert.That(second.Diagnostics.DynamicSuffixHash, Is.EqualTo(first.Diagnostics.DynamicSuffixHash));
        }
    }

    // Covers RF-003/AC-03: contributor dinâmico de baixa prioridade não
    // invalida nem reordena o prefixo estável existente.
    [Test]
    public async Task Pipeline_AdicionaBaixaPrioridadeDinamica_PrefixoEstavelPreservado()
    {
        await _config.SetAsync("context_window:fake:1:tokens", 128_000L);
        var plusContributors = AmpleContributors();
        plusContributors.Add(new GoldenContributor(
            "golden-low", 50, "LOW", PromptPriority.OptionalHeuristics,
            PromptTrustLevel.System, PromptCacheTier.Dynamic));

        var baseline = await RunAsync(AmpleContributors());
        var plus = await RunAsync(plusContributors);

        var plusLines = ManifestLines(plus.Diagnostics);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(StableText(plus.Effective), Is.EqualTo(StableText(baseline.Effective)));
            Assert.That(plus.Diagnostics.StablePrefixHash, Is.EqualTo(baseline.Diagnostics.StablePrefixHash));
            Assert.That(DynamicText(plus.Effective), Is.EqualTo("USER\n\nOPTIONAL\n\nLOW"));
            Assert.That(plusLines.Take(4).ToArray(), Is.EqualTo(ManifestLines(baseline.Diagnostics)));
            Assert.That(plusLines[4], Is.EqualTo(
                $"golden-low|50|0|OptionalHeuristics|System|Dynamic|Included|Included|3|3|{LowHash}"));
        }
    }

    // Covers RF-004/AC-04: boundary exata fixa decisão/contagem/hash sem folga artificial.
    [Test]
    public void Allocate_BoundaryExata_ManifestGoldenExato()
    {
        var section = new PromptBudgetSection(
            "golden-exact", 1, 0,
            PromptPriority.OptionalHeuristics, PromptTrustLevel.System,
            PromptCacheTier.Static, 0, int.MaxValue,
            PromptEvictionPolicy.TruncateTail, false, new string('E', 40));

        var result = PromptBudgeter.Allocate([section], 40);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(PromptBudgetStatus.Ok));
            Assert.That(ManifestLine(result.Sections.Single()), Is.EqualTo(
                "golden-exact|1|0|OptionalHeuristics|System|Static|Included|Included|40|40|"
                    + "b3d4ef923b2833b367534a6bc398f8817a1ef05c4cf959ceb16ecaf14b26592d"));
            Assert.That(result.AllocatedChars, Is.EqualTo(40));
        }
    }

    // Covers RF-004/AC-05: budget escasso fixa truncamento/razão/hash sem conteúdo.
    [Test]
    public async Task Pipeline_BudgetEscasso_ManifestGoldenExato()
    {
        await _config.SetAsync("context_window:fake:1:tokens", 32_000L);
        await _config.SetAsync("prompt_budget:max_share_percent", 5);
        var contributors = new List<ISystemPromptContributor>
        {
            new GoldenContributor(
                "golden-mandatory", 10, new string('M', 6_000),
                PromptPriority.SafetyInvariant, PromptTrustLevel.System,
                PromptCacheTier.Static, PromptEvictionPolicy.NeverEvict, true),
            new GoldenContributor(
                "golden-scarce", 20, new string('O', 500),
                PromptPriority.OptionalHeuristics, PromptTrustLevel.System,
                PromptCacheTier.Static, PromptEvictionPolicy.TruncateTail),
        };

        var (effective, diagnostics) = await RunAsync(contributors);

        string[] expectedLines =
        [
            $"golden-mandatory|10|0|SafetyInvariant|System|Static|Included|Included|6000|6000|{MandatoryHash}",
            $"golden-scarce|20|0|OptionalHeuristics|System|Static|TruncatedTail|BudgetExhausted|500|398|{ScarceHash}",
        ];
        var system = effective.Messages.Single(m => m.Role == "system").Content;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(system, Has.Length.EqualTo(6_400));
            Assert.That(diagnostics.StablePrefixHash, Is.EqualTo(ScarceStableHash));
            Assert.That(diagnostics.BudgetChars, Is.EqualTo(6_400));
            Assert.That(diagnostics.OriginalChars, Is.EqualTo(6_500));
            Assert.That(diagnostics.AllocatedChars, Is.EqualTo(6_398));
            Assert.That(ManifestLines(diagnostics), Is.EqualTo(expectedLines));
            Assert.That(System.Text.Json.JsonSerializer.Serialize(diagnostics),
                Does.Not.Contain(new string('M', 32)).And.Not.Contain(new string('O', 32)));
        }
    }

    private async Task<(ChatCompletionRequest Effective, PromptCompositionDiagnostics Diagnostics)> RunAsync(
        IReadOnlyList<ISystemPromptContributor> contributors)
    {
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")]);
        PromptCompositionDiagnostics? diagnostics = null;
        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(contributors),
            TestContext.CurrentContext.CancellationToken,
            compositionDiagnostics: d => diagnostics = d);
        return (effective, diagnostics!);
    }

    private ChatPipeline.EnrichDeps Deps(IReadOnlyList<ISystemPromptContributor> contributors) =>
        new(_db, _config, null!, null!, null!, contributors);

    private static List<ISystemPromptContributor> AmpleContributors() =>
    [
        new GoldenContributor(
            "golden-safe", 10, "SAFE", PromptPriority.SafetyInvariant,
            PromptTrustLevel.System, PromptCacheTier.Static,
            PromptEvictionPolicy.NeverEvict, true),
        new GoldenContributor(
            "golden-orient", 20, "ORIENT", PromptPriority.Orientation,
            PromptTrustLevel.WorkspaceUntrusted, PromptCacheTier.Static),
        new GoldenContributor(
            "golden-user", 30, "USER", PromptPriority.UserInstruction,
            PromptTrustLevel.User, PromptCacheTier.Dynamic,
            PromptEvictionPolicy.TruncateTail),
        new GoldenContributor(
            "golden-optional", 40, "OPTIONAL", PromptPriority.OptionalHeuristics,
            PromptTrustLevel.System, PromptCacheTier.Dynamic),
    ];

    private static string[] ExpectedAmpleLines() =>
    [
        $"golden-safe|10|0|SafetyInvariant|System|Static|Included|Included|4|4|{SafeHash}",
        $"golden-user|30|0|UserInstruction|User|Dynamic|Included|Included|4|4|{UserHash}",
        $"golden-orient|20|0|Orientation|WorkspaceUntrusted|Static|Included|Included|6|6|{OrientHash}",
        $"golden-optional|40|0|OptionalHeuristics|System|Dynamic|Included|Included|8|8|{OptionalHash}",
    ];

    private static string[] ManifestLines(PromptCompositionDiagnostics diagnostics) =>
        diagnostics.Sections.Select(ManifestLine).ToArray();

    private static string ManifestLine(PromptSectionAllocation section) =>
        string.Join('|',
            section.ContributorId,
            section.Order,
            section.SectionIndex,
            section.Priority,
            section.Trust,
            section.CacheTier,
            section.Decision,
            section.Reason,
            section.OriginalChars,
            section.AllocatedChars,
            section.ContentHash);

    private static string SystemText(ChatCompletionRequest request) =>
        string.Join("\n", request.Messages.Where(m => m.Role == "system").Select(m => m.Content));

    private static string StableText(ChatCompletionRequest request) =>
        request.Messages.Where(m => m.Role == "system").Select(m => m.Content).First();

    private static string DynamicText(ChatCompletionRequest request) =>
        request.Messages.Where(m => m.Role == "system").Select(m => m.Content).Last();

    private static readonly User Usuario = new() { Id = "u1", Name = "U", Email = "u@x" };

    private sealed class GoldenContributor(
        string contributorId,
        int order,
        string content,
        PromptPriority priority,
        PromptTrustLevel trust,
        PromptCacheTier cacheTier,
        PromptEvictionPolicy eviction = PromptEvictionPolicy.OmitWholeSection,
        bool mandatory = false) : ISystemPromptContributor
    {
        public int Order => order;
        public string ContributorId => contributorId;
        public PromptPriority Priority => priority;
        public PromptTrustLevel Trust => trust;
        public PromptCacheTier CacheTier => cacheTier;
        public PromptEvictionPolicy Eviction => eviction;
        public bool Mandatory => mandatory;
        public Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx) =>
            Task.FromResult<IReadOnlyList<string>>([content]);
    }
}
