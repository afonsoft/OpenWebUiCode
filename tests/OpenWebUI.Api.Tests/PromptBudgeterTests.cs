using OpenWebUI.Infrastructure.SystemPrompt;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261225-prompt-budgeter-shadow: allocator puro e determinístico
/// em modo shadow — decisões tipadas sem carregar conteúdo.
/// </summary>
[TestFixture]
public class PromptBudgeterTests
{
    // Covers AC-01/RF-002: mesma entrada → decisões, chars e hashes idênticos.
    [Test]
    public void Allocate_MesmaEntrada_ResultadoDeterministico()
    {
        var sections = new[]
        {
            Section("zeta", 30, PromptPriority.ProjectContext, "123456"),
            Section("alpha", 10, PromptPriority.SafetyInvariant, "abc",
                eviction: PromptEvictionPolicy.NeverEvict, mandatory: true),
            Section("beta", 20, PromptPriority.MemoryAndSkills, "xy"),
        };

        var first = PromptBudgeter.Allocate(sections, budgetChars: 20);
        var second = PromptBudgeter.Allocate(sections, budgetChars: 20);

        Assert.Multiple(() =>
        {
            Assert.That(first.Status, Is.EqualTo(PromptBudgetStatus.Ok));
            Assert.That(second.Status, Is.EqualTo(PromptBudgetStatus.Ok));
            Assert.That(first.Sections.Select(s => s.ContributorId),
                Is.EqualTo(second.Sections.Select(s => s.ContributorId)));
            Assert.That(first.Sections.Select(s => s.AllocatedChars),
                Is.EqualTo(second.Sections.Select(s => s.AllocatedChars)));
            Assert.That(first.Sections.Select(s => s.ContentHash),
                Is.EqualTo(second.Sections.Select(s => s.ContentHash)));
            Assert.That(first.Sections.Select(s => s.Decision),
                Is.EqualTo(second.Sections.Select(s => s.Decision)));
            Assert.That(first.BudgetChars, Is.EqualTo(20));
            var alpha = first.Sections.Single(s => s.ContributorId == "alpha");
            Assert.That(alpha.Order, Is.EqualTo(10));
            Assert.That(alpha.Priority, Is.EqualTo(PromptPriority.SafetyInvariant));
            Assert.That(alpha.Trust, Is.EqualTo(PromptTrustLevel.System));
            Assert.That(alpha.CacheTier, Is.EqualTo(PromptCacheTier.Static));
            Assert.That(alpha.OriginalChars, Is.EqualTo(3));
        });
    }


    // Covers AC-02/RF-002: conteúdo obrigatório acima do orçamento falha fechado.
    [Test]
    public void Allocate_ObrigatorioExcedeBudget_MandatoryOverflow()
    {
        var result = PromptBudgeter.Allocate(
            [
                Section("safety", 0, PromptPriority.SafetyInvariant, "123456",
                    eviction: PromptEvictionPolicy.NeverEvict, mandatory: true),
                Section("optional", 1, PromptPriority.OptionalHeuristics, "x"),
            ],
            budgetChars: 5);

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(PromptBudgetStatus.MandatoryOverflow));
            Assert.That(result.Sections.Single(s => s.ContributorId == "safety").Decision,
                Is.EqualTo(PromptAllocationDecision.MandatoryOverflow));
            Assert.That(result.Sections.Single(s => s.ContributorId == "optional").Decision,
                Is.EqualTo(PromptAllocationDecision.Omitted));
            Assert.That(result.AllocatedChars, Is.Zero);
        });
    }

    // Covers AC-03/RF-002: truncamento respeita máximo e mínimo.
    [Test]
    public void Allocate_TruncateTail_RespeitaMaximoEMinimo()
    {
        var result = PromptBudgeter.Allocate(
            [
                Section("tail", 0, PromptPriority.ProjectContext, "12345678",
                    minChars: 3, maxChars: 5,
                    eviction: PromptEvictionPolicy.TruncateTail),
            ],
            budgetChars: 10);

        var section = result.Sections.Single();
        Assert.Multiple(() =>
        {
            Assert.That(section.Decision, Is.EqualTo(PromptAllocationDecision.TruncatedTail));
            Assert.That(section.AllocatedChars, Is.EqualTo(5));
        });
    }

    // Covers edge case: espaço abaixo do mínimo omite em vez de truncar demais.
    [Test]
    public void Allocate_TruncamentoAbaixoDoMinimo_Omite()
    {
        var result = PromptBudgeter.Allocate(
            [
                Section("tail", 0, PromptPriority.ProjectContext, "12345678",
                    minChars: 3, maxChars: 8,
                    eviction: PromptEvictionPolicy.TruncateTail),
            ],
            budgetChars: 2);

        var section = result.Sections.Single();
        Assert.Multiple(() =>
        {
            Assert.That(section.Decision, Is.EqualTo(PromptAllocationDecision.Omitted));
            Assert.That(section.AllocatedChars, Is.Zero);
        });
    }

    // Covers AC-03/RF-002: política de seção inteira não vira truncamento parcial.
    [Test]
    public void Allocate_OmitWhole_NuncaTruncaParcial()
    {
        var result = PromptBudgeter.Allocate(
            [
                Section("whole", 0, PromptPriority.ProjectContext, "123456",
                    eviction: PromptEvictionPolicy.OmitWholeSection),
            ],
            budgetChars: 5);

        var section = result.Sections.Single();
        Assert.Multiple(() =>
        {
            Assert.That(section.Decision, Is.EqualTo(PromptAllocationDecision.Omitted));
            Assert.That(section.Reason, Is.EqualTo(PromptAllocationReason.BudgetExhausted));
            Assert.That(section.AllocatedChars, Is.Zero);
        });
    }

    // Covers AC-03/RF-002: mínimos de prioridade menor são reservados antes
    // da expansão de prioridade maior.
    [Test]
    public void Allocate_MinimosSaoReservadosAntesDaExpansao()
    {
        var result = PromptBudgeter.Allocate(
            [
                Section("large", 0, PromptPriority.ProjectContext, new string('L', 10),
                    minChars: 0, maxChars: 10,
                    eviction: PromptEvictionPolicy.TruncateTail),
                Section("small", 1, PromptPriority.MemoryAndSkills, "abcd",
                    minChars: 4, maxChars: 4,
                    eviction: PromptEvictionPolicy.TruncateMiddle),
            ],
            budgetChars: 10);

        Assert.Multiple(() =>
        {
            Assert.That(result.Sections.Single(s => s.ContributorId == "small").AllocatedChars,
                Is.EqualTo(4));
            Assert.That(result.Sections.Single(s => s.ContributorId == "small").Decision,
                Is.EqualTo(PromptAllocationDecision.Included));
            Assert.That(result.Sections.Single(s => s.ContributorId == "large").AllocatedChars,
                Is.EqualTo(6));
        });
    }

    // Covers AC-04/RF-003: resultado não carrega o conteúdo sensível da seção.
    [Test]
    public void Allocate_ResultadoNaoVazaConteudo()
    {
        const string sentinel = "SEGREDO-SENTINELA-NUNCA-COPIAR";
        var result = PromptBudgeter.Allocate(
            [Section("secret", 0, PromptPriority.ProjectContext, sentinel)],
            budgetChars: 100);

        var serialized = System.Text.Json.JsonSerializer.Serialize(result);
        Assert.Multiple(() =>
        {
            Assert.That(serialized, Does.Not.Contain(sentinel));
            Assert.That(result.Sections.Single().ContentHash,
                Is.EqualTo("39237827424411a63b11f929ab87077f2b11764fd2d777865847fa2cfe8006d5"));
        });
    }

    // Covers edge cases: budget inválido falha antes da alocação.
    [Test]
    public void Allocate_BudgetInvalido_LancaValidacao()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PromptBudgeter.Allocate([], budgetChars: 0));
    }

    // Covers edge case: lista vazia produz resultado vazio viável.
    [Test]
    public void Allocate_SemSecoes_ResultadoVazioOk()
    {
        var result = PromptBudgeter.Allocate([], budgetChars: 10);
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(PromptBudgetStatus.Ok));
            Assert.That(result.Sections, Is.Empty);
            Assert.That(result.AllocatedChars, Is.Zero);
        });
    }


    // Covers edge case: seção opcional que cabe exatamente entra inteira.
    [Test]
    public void Allocate_SecaoExataNoBudget_IncluiInteira()
    {
        var result = PromptBudgeter.Allocate(
            [Section("exact", 0, PromptPriority.ProjectContext, "12345")],
            budgetChars: 5);

        var section = result.Sections.Single();
        Assert.Multiple(() =>
        {
            Assert.That(section.Decision, Is.EqualTo(PromptAllocationDecision.Included));
            Assert.That(section.AllocatedChars, Is.EqualTo(5));
        });
    }

    // Covers SPEC-20261226-project-instruction-budget-sections RF-001/AC-01:
    // em mesma prioridade, trust maior recebe orçamento antes de externo.
    [Test]
    public void Allocate_MesmaPrioridade_TrustMaiorExpandeAntes()
    {
        var result = PromptBudgeter.Allocate(
            [
                Section("external-first", 10, PromptPriority.ProjectContext,
                    new string('E', 10), eviction: PromptEvictionPolicy.TruncateTail)
                    with { Trust = PromptTrustLevel.External },
                Section("workspace-later", 20, PromptPriority.ProjectContext,
                    new string('W', 10), eviction: PromptEvictionPolicy.TruncateTail)
                    with { Trust = PromptTrustLevel.WorkspaceTrusted },
            ],
            budgetChars: 15);

        Assert.Multiple(() =>
        {
            Assert.That(result.Sections.Single(s => s.ContributorId == "workspace-later")
                .AllocatedChars, Is.EqualTo(10));
            Assert.That(result.Sections.Single(s => s.ContributorId == "external-first")
                .AllocatedChars, Is.EqualTo(5));
        });
    }

    // Covers edge case: ids duplicados continuam determinísticos por índice.
    [Test]
    public void Allocate_IdsDuplicados_ResultadoEstavelPorIndice()
    {
        PromptBudgetSection[] sections =
        [
            Section("dup", 0, PromptPriority.ProjectContext, "ab") with { SectionIndex = 1 },
            Section("dup", 0, PromptPriority.ProjectContext, "ab") with { SectionIndex = 0 },
        ];

        var first = PromptBudgeter.Allocate(sections, budgetChars: 10);
        var second = PromptBudgeter.Allocate(sections, budgetChars: 10);

        Assert.Multiple(() =>
        {
            Assert.That(first.Sections.Select(s => s.SectionIndex), Is.EqualTo([0, 1]));
            Assert.That(second.Sections.Select(s => s.SectionIndex), Is.EqualTo([0, 1]));
            Assert.That(first.Sections.Select(s => s.ContentHash),
                Is.EqualTo(second.Sections.Select(s => s.ContentHash)));
        });
    }

    // Covers edge cases: metadata estrutural inconsistente falha fechado.
    [Test]
    public void Allocate_MetadataInvalida_LancaValidacao()
    {
        Assert.Multiple(() =>
        {
            Assert.Throws<ArgumentException>(() => PromptBudgeter.Allocate(
                [Section("", 0, PromptPriority.ProjectContext, "abc")], budgetChars: 10));
            Assert.Throws<ArgumentException>(() => PromptBudgeter.Allocate(
                [Section("negative", 0, PromptPriority.ProjectContext, "abc", minChars: -1)],
                budgetChars: 10));
            Assert.Throws<ArgumentException>(() => PromptBudgeter.Allocate(
                [Section("inverted", 0, PromptPriority.ProjectContext, "abc",
                    minChars: 2, maxChars: 1)], budgetChars: 10));
        });
    }

    // Covers edge case: mínimo acima do conteúdo disponível é omissão tipada.
    [Test]
    public void Allocate_MinimoAcimaDoConteudo_OmiteComMinimumAboveMaximum()
    {
        var result = PromptBudgeter.Allocate(
            [
                Section("short", 0, PromptPriority.ProjectContext, "ab",
                    minChars: 3, maxChars: 5,
                    eviction: PromptEvictionPolicy.TruncateTail),
            ],
            budgetChars: 10);

        var section = result.Sections.Single();
        Assert.Multiple(() =>
        {
            Assert.That(section.Decision, Is.EqualTo(PromptAllocationDecision.Omitted));
            Assert.That(section.Reason,
                Is.EqualTo(PromptAllocationReason.MinimumAboveMaximum));
        });
    }

    // Covers edge case: truncável sem budget restante não recebe alocação zero válida.
    [Test]
    public void Allocate_TruncavelSemBudgetRestante_Omite()
    {
        var result = PromptBudgeter.Allocate(
            [
                Section("mandatory", 0, PromptPriority.SafetyInvariant, "12345",
                    eviction: PromptEvictionPolicy.NeverEvict, mandatory: true),
                Section("tail", 1, PromptPriority.ProjectContext, "1234",
                    eviction: PromptEvictionPolicy.TruncateTail),
            ],
            budgetChars: 5);

        var section = result.Sections.Single(s => s.ContributorId == "tail");
        Assert.Multiple(() =>
        {
            Assert.That(section.Decision, Is.EqualTo(PromptAllocationDecision.Omitted));
            Assert.That(section.Reason, Is.EqualTo(PromptAllocationReason.BudgetExhausted));
        });
    }

    // Covers AC-03/RF-002: seção inteira acima do máximo nunca vira truncamento.
    [Test]
    public void Allocate_WholeOuDegradeAcimaDoMaximo_OmiteComReasonTipada()
    {
        var result = PromptBudgeter.Allocate(
            [
                Section("whole", 0, PromptPriority.ProjectContext, "123456",
                    maxChars: 5, eviction: PromptEvictionPolicy.OmitWholeSection),
                Section("catalog", 1, PromptPriority.MemoryAndSkills, "123456",
                    maxChars: 5, eviction: PromptEvictionPolicy.DegradeToCatalogOnly),
            ],
            budgetChars: 20);

        Assert.Multiple(() =>
        {
            Assert.That(result.Sections.Single(s => s.ContributorId == "whole").Reason,
                Is.EqualTo(PromptAllocationReason.WholeSectionRequired));
            Assert.That(result.Sections.Single(s => s.ContributorId == "catalog").Reason,
                Is.EqualTo(PromptAllocationReason.SemanticFallbackUnavailable));
            Assert.That(result.Sections.Select(s => s.AllocatedChars), Is.All.Zero);
        });
    }

    // Covers RF-002: fallback de catálogo é tipado sem reescrever conteúdo.
    [Test]
    public void Allocate_DegradeSemEspaco_DecisaoTipada()
    {
        var result = PromptBudgeter.Allocate(
            [
                Section("catalog", 0, PromptPriority.MemoryAndSkills, "123456",
                    eviction: PromptEvictionPolicy.DegradeToCatalogOnly),
            ],
            budgetChars: 5);

        var section = result.Sections.Single();
        Assert.Multiple(() =>
        {
            Assert.That(section.Decision,
                Is.EqualTo(PromptAllocationDecision.Omitted));
            Assert.That(section.AllocatedChars, Is.Zero);
        });
    }

    private static PromptBudgetSection Section(
        string id, int order, PromptPriority priority, string content,
        int minChars = 0, int maxChars = int.MaxValue,
        PromptEvictionPolicy eviction = PromptEvictionPolicy.OmitWholeSection,
        bool mandatory = false) =>
        new(id, order, 0, priority, PromptTrustLevel.System,
            PromptCacheTier.Static, minChars, maxChars, eviction, mandatory,
            content);
}
