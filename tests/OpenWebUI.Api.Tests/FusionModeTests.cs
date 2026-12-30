using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using NUnit.Framework;

using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Modo Adaptive/Fusion (SPEC-20261106): ref composta
/// <c>fusion:{leader}&gt;{sidekick}</c> — parse/format do contrato,
/// resolução do leader para caminhos sem orquestração e o kv
/// <c>r:{run}:fusion.{leader,sidekick}</c> que o <c>delegate_task</c> lê
/// para rotear os sub-agentes ao Sidekick do par.
/// </summary>
[TestFixture]
public class FusionModeTests
{
    private static readonly string[] AArray = new[] { "a" };
    private static readonly string[] ABCArray = new[] { "a", "B", "c" };
    private static readonly string[] AutoClaudeOpusOpenaiGpt5OllamaQwen38BArray = new[] { "auto/claude-opus", "openai/gpt-5", "ollama:qwen3:8b" };
    private static readonly string[] AutoGlmAutoKimiArray = new[] { "auto/glm", "auto/kimi" };
    private static readonly string[] AutoGlmAutoKimiAutoOpusArray = new[] { "auto/glm", "auto/kimi", "auto/opus" };
    private static readonly string[] BArray = new[] { "b" };
    private static readonly int[] ConstantArray = new[] { 3, 0, 1, 0 };
    private static readonly string[] L1L2S1S2Array = new[] { "L1", "L2", "S1", "S2" };
    private static readonly string[] M1M2Array = new[] { "m1", "m2" };

    private string _root = null!;
    private string _dbPath = null!;
    private ServiceProvider _provider = null!;
    private static readonly string[] Expected = new[] { "auto/claude-opus", "auto/claude-sonnet" };

    [SetUp]
    public void SetUp()
    {
        _root = Path.Join(Path.GetTempPath(), $"owui-fusion-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _dbPath = Path.Join(_root, "test.db");

        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(o => o.UseSqlite($"Data Source={_dbPath}"));
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddHybridCache();
        services.AddSingleton<IHostEnvironment>(new FusionEnv(_root));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddScoped<ConfigService>();
        _provider = services.BuildServiceProvider();

        using var scope = _provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<AppDbContext>()
            .Database.EnsureCreated();
    }

    [TearDown]
    public void TearDown()
    {
        _provider.Dispose();
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
        }
    }

    // Contrato: ref válida round-trips via Format/TryParse (ids com ':' e
    // '/' — padrão openai/ollama — só o '>' é o separador do par).
    [Test]
    public void TryParse_RefValida_RoundTrip()
    {
        var value = FusionModelRef.Format("openai/gpt-5", "ollama:qwen3:8b");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(value, Is.EqualTo("fusion:openai/gpt-5>ollama:qwen3:8b"));
            Assert.That(FusionModelRef.TryParse(value, out var leader, out var sidekick),
                Is.True);
            Assert.That(leader, Is.EqualTo("openai/gpt-5"));
            Assert.That(sidekick, Is.EqualTo("ollama:qwen3:8b"));
        }
    }

    // Refs malformadas não são fusion: sem prefixo, sem '>', lado vazio.
    [Test]
    public void TryParse_RefsInvalidas_Falham()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FusionModelRef.TryParse(null, out _, out _), Is.False);
            Assert.That(FusionModelRef.TryParse("gpt-5", out _, out _), Is.False);
            Assert.That(FusionModelRef.TryParse("fusion:", out _, out _), Is.False);
            Assert.That(FusionModelRef.TryParse("fusion:a>", out _, out _), Is.False);
            Assert.That(FusionModelRef.TryParse("fusion:>b", out _, out _), Is.False);
            Assert.That(FusionModelRef.TryParse("arena:gpt-5>mini", out _, out _), Is.False);
        }
    }

    // IsFusion/LeaderOrSelf: caminhos sem orquestração (tasks, playground)
    // resolvem ao leader; modelos comuns passam intocados.
    [Test]
    public void LeaderOrSelf_ResolveAoLeader_QuandoFusion()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FusionModelRef.IsFusion("fusion:a>b"), Is.True);
            Assert.That(FusionModelRef.IsFusion("FUSION:a>b"), Is.True);
            Assert.That(FusionModelRef.IsFusion("gpt-5"), Is.False);
            Assert.That(FusionModelRef.LeaderOrSelf("fusion:a>b"), Is.EqualTo("a"));
            Assert.That(FusionModelRef.LeaderOrSelf("gpt-5"), Is.EqualTo("gpt-5"));
            // Espaços nas pontas do par são tolerados no parse.
            Assert.That(FusionModelRef.TryParse("fusion: a > b ", out var l, out var s),
                Is.True);
            Assert.That((l, s), Is.EqualTo(("a", "b")));
        }
    }

    // SPEC-20261110 fusion-fallback-chain: cada papel aceita cadeia
    // ordenada separada por vírgula — TryParseChain extrai os dois lados.
    [Test]
    public void TryParseChain_CadeiaCompleta_ExtraiOsDoisPapeis()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FusionModelRef.TryParseChain(
                    "fusion:auto/claude-opus,auto/claude-sonnet>auto/glm,auto/kimi",
                    out var leaders, out var sidekicks), Is.True);
            Assert.That(leaders, Is.EqualTo(
                Expected));
            Assert.That(sidekicks, Is.EqualTo(
                AutoGlmAutoKimiArray));
        }
    }

    // O par legado fusion:{L}>{S} é a cadeia de 1 — TryParse continua
    // devolvendo a primeira posição de cada lado (backward-compat).
    [Test]
    public void TryParseChain_ParLegado_CadeiaDeUm()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FusionModelRef.TryParseChain("fusion:a>b",
                    out var leaders, out var sidekicks), Is.True);
            Assert.That(leaders, Is.EqualTo(AArray));
            Assert.That(sidekicks, Is.EqualTo(BArray));
            Assert.That(FusionModelRef.TryParse(
                "fusion:L1,L2>S1,S2", out var l, out var s), Is.True);
            Assert.That((l, s), Is.EqualTo(("L1", "S1")));
        }
    }

    // Slots vazios e ref malformada são rejeitados.
    [Test]
    public void TryParseChain_SlotVazio_Falha()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FusionModelRef.TryParseChain(
                    "fusion:a,>b", out _, out _), Is.False);
            Assert.That(FusionModelRef.TryParseChain(
                "fusion:a>b,", out _, out _), Is.False);
            Assert.That(FusionModelRef.TryParseChain(
                "fusion:a,,b>c", out _, out _), Is.False);
            Assert.That(FusionModelRef.TryParseChain(
                "chain:a>b", out _, out _), Is.False);
            Assert.That(FusionModelRef.TryParseChain(null, out _, out _), Is.False);
        }
    }

    // Cadeia efetiva = leaders primeiro, depois sidekicks, dedup
    // case-insensitive preservando a primeira posição.
    [Test]
    public void EffectiveChain_LeadersPrimeiro_Dedup()
    {
        var chain = FusionModelRef.EffectiveChain(
            ["L1", "L2"], ["S1", "L2", "S2", "l1"]);
        Assert.That(chain, Is.EqualTo(L1L2S1S2Array));
    }

    // chain:{m1,m2,…} — ref de fallback dos filhos, sem semântica fusion.
    [Test]
    public void ChainModelRef_RoundTrip_EInvalidas()
    {
        var value = ChainModelRef.Format(["auto/glm", "auto/kimi", "auto/opus"]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(value, Is.EqualTo("chain:auto/glm,auto/kimi,auto/opus"));
            Assert.That(ChainModelRef.TryParse(value, out var chain), Is.True);
            Assert.That(chain, Is.EqualTo(
                AutoGlmAutoKimiAutoOpusArray));

            Assert.That(ChainModelRef.TryParse("chain:", out _), Is.False);
            Assert.That(ChainModelRef.TryParse("chain:a,,b", out _), Is.False);
            Assert.That(ChainModelRef.TryParse("gpt-5", out _), Is.False);
            Assert.That(ChainModelRef.TryParse(null, out _), Is.False);
            Assert.That(ChainModelRef.IsChain("CHAIN:a,b"), Is.True);
        }
    }

    // LeaderOrSelf com ref de cadeia: devolve a primeira posição —
    // caminhos sem orquestração (tasks/playground) usam o leader 1.
    [Test]
    public void LeaderOrSelf_Cadeia_DevolvePrimeiroLeader()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FusionModelRef.LeaderOrSelf("fusion:L1,L2>S1,S2"),
                    Is.EqualTo("L1"));
            Assert.That(FusionModelRef.LeaderOrSelf("chain:a,b"),
                Is.EqualTo("chain:a,b"));
        }
    }

    // RF-003: kv do par — o executor grava r:{run}:fusion.sidekick e o
    // delegate_task a lê como modelo default dos sub-agentes; aqui o
    // roundtrip no ConfigService garante o contrato persistido.
    [Test]
    public async Task FusionKv_RoundtripDoPar()
    {
        using var scope = _provider.CreateScope();
        var config = scope.ServiceProvider.GetRequiredService<ConfigService>();
        var leaderKey = "r:run-1:fusion.leader";
        var sidekickKey = "r:run-1:fusion.sidekick";

        Assert.That(await config.GetAsync<string?>(
            sidekickKey, null, CancellationToken.None), Is.Null);

        await config.SetAsync(leaderKey, "openai/gpt-5", CancellationToken.None);
        await config.SetAsync(sidekickKey, "ollama:qwen3:8b", CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await config.GetAsync<string?>(
                leaderKey, null, CancellationToken.None), Is.EqualTo("openai/gpt-5"));
            Assert.That(await config.GetAsync<string?>(
                sidekickKey, null, CancellationToken.None),
                Is.EqualTo("ollama:qwen3:8b"));
        }
    }

    // ---- adaptive:{m1,…,m4} (SPEC-20261110 adaptive-model-pool) ----

    // Contrato: ref válida round-trips via Format/TryParse; ids com ':'
    // e '/' passam intactos (só a vírgula separa posições).
    [Test]
    public void AdaptiveRef_RoundTrip_PoolOrdenado()
    {
        var value = AdaptiveModelRef.Format(
            ["auto/claude-opus", "openai/gpt-5", "ollama:qwen3:8b"]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(value, Is.EqualTo(
                    "adaptive:auto/claude-opus,openai/gpt-5,ollama:qwen3:8b"));
            Assert.That(AdaptiveModelRef.TryParse(value, out var pool), Is.True);
            Assert.That(pool, Is.EqualTo(
                AutoClaudeOpusOpenaiGpt5OllamaQwen38BArray));
            Assert.That(AdaptiveModelRef.IsAdaptive(value), Is.True);
            Assert.That(AdaptiveModelRef.IsAdaptive("ADAPTIVE:a,b"), Is.True);
            Assert.That(AdaptiveModelRef.IsAdaptive("chain:a,b"), Is.False);
        }
    }

    // Refs malformadas não são adaptive: sem prefixo, corpo vazio, slot
    // vazio, pool fora dos limites 2–4.
    [Test]
    public void AdaptiveRef_Invalidas_Falham()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(AdaptiveModelRef.TryParse(null, out _), Is.False);
            Assert.That(AdaptiveModelRef.TryParse("gpt-5", out _), Is.False);
            Assert.That(AdaptiveModelRef.TryParse("adaptive:", out _), Is.False);
            Assert.That(AdaptiveModelRef.TryParse("adaptive:a", out _), Is.False);
            Assert.That(AdaptiveModelRef.TryParse("adaptive:a,,b", out _), Is.False);
            Assert.That(AdaptiveModelRef.TryParse("adaptive:a,", out _), Is.False);
            Assert.That(AdaptiveModelRef.TryParse(
                "adaptive:a,b,c,d,e", out _), Is.False);
            Assert.That(AdaptiveModelRef.TryParse(
                "fusion:a>b", out _), Is.False);
        }
    }

    // Dedup case-insensitive preserva a primeira posição; duplicados
    // podem derrubar o pool abaixo do mínimo.
    [Test]
    public void AdaptiveRef_Duplicados_DedupPrimeiraPosicao()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(AdaptiveModelRef.TryParse(
                    "adaptive:a,B,b,c", out var pool), Is.True);
            Assert.That(pool, Is.EqualTo(ABCArray));
            Assert.That(AdaptiveModelRef.TryParse(
                "adaptive:a,A", out _), Is.False);
        }
    }

    // FirstOrSelf: caminhos sem run (tasks, playground, metadata) usam
    // o preferido; modelos comuns passam intocados.
    [Test]
    public void AdaptiveRef_FirstOrSelf_Preferido()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(AdaptiveModelRef.FirstOrSelf("adaptive:m1,m2"),
                    Is.EqualTo("m1"));
            Assert.That(AdaptiveModelRef.FirstOrSelf("gpt-5"),
                Is.EqualTo("gpt-5"));
            // Espaços nos slots são tolerados.
            Assert.That(AdaptiveModelRef.TryParse(
                "adaptive: m1 , m2 ", out var pool), Is.True);
            Assert.That(pool, Is.EqualTo(M1M2Array));
        }
    }

    // RF-002: estado por chat — c:{chat}:adaptive.{sticky,fails,probe}
    // roundtrip pelo ConfigService (contrato persistido do pool).
    [Test]
    public async Task AdaptiveKv_EstadoPorChat_Roundtrip()
    {
        using var scope = _provider.CreateScope();
        var config = scope.ServiceProvider.GetRequiredService<ConfigService>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await config.GetAsync(
                "c:chat-1:adaptive.sticky", 0, CancellationToken.None), Is.Zero);
            Assert.That(await config.GetAsync(
                "c:chat-1:adaptive.fails", new int[4], CancellationToken.None),
                Is.EqualTo(new int[4]));
        }

        await config.SetAsync(
            "c:chat-1:adaptive.sticky", 2, CancellationToken.None);
        await config.SetAsync(
            "c:chat-1:adaptive.fails", ConstantArray, CancellationToken.None);
        await config.SetAsync(
            "c:chat-1:adaptive.probe", 1_800_000_000L, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await config.GetAsync(
                "c:chat-1:adaptive.sticky", 0, CancellationToken.None), Is.EqualTo(2));
            Assert.That(await config.GetAsync(
                "c:chat-1:adaptive.fails", new int[4], CancellationToken.None),
                Is.EqualTo(ConstantArray));
            Assert.That(await config.GetAsync(
                "c:chat-1:adaptive.probe", 0L, CancellationToken.None),
                Is.EqualTo(1_800_000_000L));
            // Chat isolado não vê o estado do vizinho.
            Assert.That(await config.GetAsync(
                "c:chat-2:adaptive.sticky", 0, CancellationToken.None), Is.Zero);
        }
    }

    private sealed class FusionEnv(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } =
            new NullFileProvider();
    }
}
