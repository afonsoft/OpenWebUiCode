using Microsoft.EntityFrameworkCore;

using OpenWebUI.Application.Contracts;

using OpenWebUI.Infrastructure.Context;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261225-context-window-coordinator: contrato puro do plano de
/// janela (RF-001/RF-002), fallbacks e clamps determinísticos.
/// </summary>
[TestFixture]
public sealed class ContextWindowCoordinatorTests
{
    private static async Task<(ContextWindowCoordinator Coordinator, ConfigService Config, AppDbContext Db)> NewCoordinatorAsync()
    {
        var opts = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"ctxwin-{Guid.NewGuid():N}")
            .Options;
        var db = new AppDbContext(opts);
        await db.Database.EnsureCreatedAsync();
        var config = new ConfigService(db, TestCache.Create());
        return (new ContextWindowCoordinator(config), config, db);
    }

    // Covers RF-003/AC-02: max_tokens explícito entra como reserva numérica;
    // valores inválidos caem no default conservador do coordenador.
    [Test]
    public void OutputReserve_MaxTokensExplicito_LeituraNumericaSegura()
    {
        var valid = new ChatCompletionRequest(
            "m1", [], Params: new Dictionary<string, object>
            {
                ["max_tokens"] = 2_000,
            });
        var invalid = new ChatCompletionRequest(
            "m1", [], Params: new Dictionary<string, object>
            {
                ["max_tokens"] = "abc",
            });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ContextWindowOutputReserve.FromRequest(valid), Is.EqualTo(2_000));
            Assert.That(ContextWindowOutputReserve.FromRequest(invalid), Is.Null);
        }
    }

    // Covers RF-003: formatos numéricos comuns de max_tokens são aceitos;
    // ausentes, zero/negativos ou fora de int caem no default do coordenador.
    [Test]
    public void OutputReserve_FormatosNumericos_NormalizadosSemConteudo()
    {
        static ChatCompletionRequest Request(object? value) =>
            new("m1", [], Params: value is null
                ? null
                : new Dictionary<string, object> { ["max_tokens"] = value });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ContextWindowOutputReserve.FromRequest(Request(null)), Is.Null);
            Assert.That(ContextWindowOutputReserve.FromRequest(Request(2_000L)), Is.EqualTo(2_000));
            Assert.That(ContextWindowOutputReserve.FromRequest(
                Request(System.Text.Json.JsonSerializer.SerializeToElement(2_000))), Is.EqualTo(2_000));
            Assert.That(ContextWindowOutputReserve.FromRequest(Request("2000")), Is.EqualTo(2_000));
            Assert.That(ContextWindowOutputReserve.FromRequest(Request(0)), Is.Null);
            Assert.That(ContextWindowOutputReserve.FromRequest(Request(-1L)), Is.Null);
            Assert.That(ContextWindowOutputReserve.FromRequest(Request("0")), Is.Null);
            Assert.That(ContextWindowOutputReserve.FromRequest(Request((long)int.MaxValue + 1)), Is.Null);
        }
    }

    // Covers RF-001/RF-002/AC-01/AC-02: override exato vence e a fórmula é determinística.
    [Test]
    public async Task Plan_ModeloComOverride_CalculaFormulaDeterministicamente()
    {
        var (coordinator, config, db) = await NewCoordinatorAsync();
        await config.SetAsync("context_window:m1:tokens", 100_000L);
        var measurement = new ContextWindowMeasurement(
            SystemPromptTokens: 10_000,
            ToolSchemaTokens: 5_000,
            MediaTokens: 1_000,
            OutputReserveTokens: 4_000);

        var a = await coordinator.PlanAsync("m1", measurement, TestContext.CurrentContext.CancellationToken);
        var b = await coordinator.PlanAsync("m1", measurement, TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(a, Is.EqualTo(b));
            Assert.That(a.ContextWindowTokens, Is.EqualTo(100_000));
            Assert.That(a.ModelWindowKnown, Is.True);
            Assert.That(a.SafetyMarginTokens, Is.EqualTo(8_000));
            Assert.That(a.EffectiveHistoryBudgetTokens, Is.EqualTo(72_000));
            Assert.That(a.HardInWindowAllowanceTokens, Is.EqualTo(80_000));
        }
        await db.DisposeAsync();
    }

    // Covers RF-001/RF-002/AC-01: modelo desconhecido usa default conservador e reservas compatíveis.
    [Test]
    public async Task Plan_ModeloDesconhecido_DefaultConservadorEReservasCompativeis()
    {
        var (coordinator, _, db) = await NewCoordinatorAsync();

        var plan = await coordinator.PlanAsync("modelo-inexistente", null, TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.ContextWindowTokens, Is.EqualTo(128_000));
            Assert.That(plan.ModelWindowKnown, Is.False);
            Assert.That(plan.SystemPromptTokens, Is.EqualTo(8_192));
            Assert.That(plan.ToolSchemaTokens, Is.EqualTo(4_096));
            Assert.That(plan.MediaTokens, Is.Zero);
            Assert.That(plan.OutputReserveTokens, Is.EqualTo(4_096));
            Assert.That(plan.SafetyMarginTokens, Is.EqualTo(10_240));
            Assert.That(plan.EffectiveHistoryBudgetTokens, Is.EqualTo(101_376));
        }
        await db.DisposeAsync();
    }

    // Covers RF-002 edge case: reservas acima da janela nunca produzem budget negativo.
    [Test]
    public async Task Plan_ReservasExcedemJanela_BudgetMinimoSemNegativo()
    {
        var (coordinator, config, db) = await NewCoordinatorAsync();
        await config.SetAsync("context_window:m1:tokens", 32_000L);

        var plan = await coordinator.PlanAsync("m1", new ContextWindowMeasurement(
            SystemPromptTokens: 30_000,
            ToolSchemaTokens: 20_000,
            MediaTokens: 10_000,
            OutputReserveTokens: 8_000), TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.EffectiveHistoryBudgetTokens, Is.EqualTo(1_024));
            Assert.That(plan.EffectiveHistoryBudgetTokens, Is.LessThanOrEqualTo(plan.ContextWindowTokens));
        }
        await db.DisposeAsync();
    }

    // Covers RF-002: max_tokens explícito vira reserva de saída com clamp.
    [Test]
    public async Task Plan_OutputReserveExplicito_Clampeado()
    {
        var (coordinator, config, db) = await NewCoordinatorAsync();
        await config.SetAsync("context_window:m1:tokens", 100_000L);

        var alto = await coordinator.PlanAsync("m1", new ContextWindowMeasurement(
            OutputReserveTokens: 200_000), TestContext.CurrentContext.CancellationToken);
        var baixo = await coordinator.PlanAsync("m1", new ContextWindowMeasurement(
            OutputReserveTokens: 1), TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(alto.OutputReserveTokens, Is.EqualTo(64_000));
            Assert.That(baixo.OutputReserveTokens, Is.EqualTo(512));
        }
        await db.DisposeAsync();
    }

    // Covers RF-001: default configurado vale antes do fallback fixo, mas não
    // prova catálogo do modelo — permanece desconhecido/conservador.
    [Test]
    public async Task Plan_DefaultConfiguradoSemOverride_UsaDefaultWindow()
    {
        var (coordinator, config, db) = await NewCoordinatorAsync();
        await config.SetAsync("context_window:default_tokens", 64_000L);

        var plan = await coordinator.PlanAsync("unknown", null, TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.ContextWindowTokens, Is.EqualTo(64_000));
            Assert.That(plan.ModelWindowKnown, Is.False);
        }
        await db.DisposeAsync();
    }

    // Covers RF-001: limites de janela protegem configs inválidas/amplas demais.
    [Test]
    public async Task Plan_JanelaForaDosLimites_Clampeia()
    {
        var (coordinator, config, db) = await NewCoordinatorAsync();
        await config.SetAsync("context_window:tiny:tokens", 1L);
        await config.SetAsync("context_window:huge:tokens", 2_000_000L);

        var tiny = await coordinator.PlanAsync("tiny", null, TestContext.CurrentContext.CancellationToken);
        var huge = await coordinator.PlanAsync("huge", null, TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tiny.ContextWindowTokens, Is.EqualTo(32_000));
            Assert.That(huge.ContextWindowTokens, Is.EqualTo(1_000_000));
        }
        await db.DisposeAsync();
    }

    // Covers RF-002: safety margin configurável e clamp do intervalo 0..25%.
    [Test]
    public async Task Plan_MargemForaDoIntervalo_Clampeia()
    {
        var (coordinator, config, db) = await NewCoordinatorAsync();
        await config.SetAsync("context_window:m1:tokens", 100_000L);
        await config.SetAsync("context_window:safety_margin_percent", 50);

        var high = await coordinator.PlanAsync("m1", null, TestContext.CurrentContext.CancellationToken);
        await config.SetAsync("context_window:safety_margin_percent", -5);
        var low = await coordinator.PlanAsync("m1", null, TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(high.SafetyMarginTokens, Is.EqualTo(25_000));
            Assert.That(low.SafetyMarginTokens, Is.Zero);
        }
        await db.DisposeAsync();
    }

    // Covers RF-002 edge case: output reserve não positiva é inválida e cai
    // no default, não no piso de um max_tokens válido.
    [Test]
    public async Task Plan_OutputReserveInvalida_UsaDefault()
    {
        var (coordinator, config, db) = await NewCoordinatorAsync();
        await config.SetAsync("context_window:m1:tokens", 100_000L);

        var plan = await coordinator.PlanAsync("m1", new ContextWindowMeasurement(
            OutputReserveTokens: -10), TestContext.CurrentContext.CancellationToken);

        Assert.That(plan.OutputReserveTokens, Is.EqualTo(4_096));
        await db.DisposeAsync();
    }

    // Covers RF-002 edge case: medições extremas não podem transbordar a
    // aritmética do allowance duro e virar uma janela positiva falsa.
    [Test]
    public async Task Plan_MedicoesExtremas_HardAllowanceNaoTransborda()
    {
        var (coordinator, config, db) = await NewCoordinatorAsync();
        await config.SetAsync("context_window:m1:tokens", 32_000L);

        var plan = await coordinator.PlanAsync("m1", new ContextWindowMeasurement(
            SystemPromptTokens: int.MaxValue,
            ToolSchemaTokens: int.MaxValue,
            MediaTokens: int.MaxValue,
            OutputReserveTokens: 64_000), TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.HardInWindowAllowanceTokens, Is.Zero);
            Assert.That(plan.EffectiveHistoryBudgetTokens, Is.EqualTo(1_024));
        }
        await db.DisposeAsync();
    }

    // Covers RF-001 edge case: override inválido cai no default sem quebrar.
    [Test]
    public async Task Plan_OverrideInvalido_FallbackSemCrash()
    {
        var (coordinator, config, db) = await NewCoordinatorAsync();
        await config.SetAsync("context_window:m1:tokens", 0L);

        var plan = await coordinator.PlanAsync("m1", null, TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.ContextWindowTokens, Is.EqualTo(128_000));
            Assert.That(plan.ModelWindowKnown, Is.False);
        }
        await db.DisposeAsync();
    }

    // Covers RF-002 edge case: medições negativas são normalizadas deterministicamente.
    [Test]
    public async Task Plan_MedicoesNegativas_NormalizadasParaZero()
    {
        var (coordinator, config, db) = await NewCoordinatorAsync();
        await config.SetAsync("context_window:m1:tokens", 100_000L);

        var plan = await coordinator.PlanAsync("m1", new ContextWindowMeasurement(
            SystemPromptTokens: -10,
            ToolSchemaTokens: -20,
            MediaTokens: -30,
            OutputReserveTokens: 4_000), TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.SystemPromptTokens, Is.Zero);
            Assert.That(plan.ToolSchemaTokens, Is.Zero);
            Assert.That(plan.MediaTokens, Is.Zero);
        }
        await db.DisposeAsync();
    }
}
