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

        using (Assert.EnterMultipleScope())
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
        }
    }


    [Test]
    public void Allocate_TruncamentoCabeNoBudget_DecisaoTruncatedTail()
    {
        var result = PromptBudgeter.Allocate(
            [
                Section("opt", 0, PromptPriority.OptionalHeuristics, "1234567890",
                    eviction: PromptEvictionPolicy.TruncateTail),
            ],
            budgetChars: 5);

        using (Assert.EnterMultipleScope())
        {
            var sec = result.Sections.Single();
            Assert.That(sec.Decision, Is.EqualTo(PromptAllocationDecision.TruncatedTail));
            Assert.That(sec.AllocatedChars, Is.LessThan(sec.OriginalChars));
        }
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

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(PromptBudgetStatus.MandatoryOverflow));
            Assert.That(result.Sections.Single(s => s.ContributorId == "safety").Decision,
                Is.EqualTo(PromptAllocationDecision.MandatoryOverflow));
            Assert.That(result.Sections.Single(s => s.ContributorId == "optional").Decision,
                Is.EqualTo(PromptAllocationDecision.Omitted));
            Assert.That(result.AllocatedChars, Is.Zero);
        }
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
        using (Assert.EnterMultipleScope())
        {
            Assert.That(section.Decision, Is.EqualTo(PromptAllocationDecision.TruncatedTail));
            Assert.That(section.AllocatedChars, Is.EqualTo(5));
        }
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
        using (Assert.EnterMultipleScope())
        {
            Assert.That(section.Decision, Is.EqualTo(PromptAllocationDecision.Omitted));
            Assert.That(section.AllocatedChars, Is.Zero);
        }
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
        using (Assert.EnterMultipleScope())
        {
            Assert.That(section.Decision, Is.EqualTo(PromptAllocationDecision.Omitted));
            Assert.That(section.Reason, Is.EqualTo(PromptAllocationReason.BudgetExhausted));
            Assert.That(section.AllocatedChars, Is.Zero);
        }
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

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Sections.Single(s => s.ContributorId == "small").AllocatedChars,
                Is.EqualTo(4));
            Assert.That(result.Sections.Single(s => s.ContributorId == "small").Decision,
                Is.EqualTo(PromptAllocationDecision.Included));
            Assert.That(result.Sections.Single(s => s.ContributorId == "large").AllocatedChars,
                Is.EqualTo(6));
        }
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
        using (Assert.EnterMultipleScope())
        {
            Assert.That(serialized, Does.Not.Contain(sentinel));
            Assert.That(result.Sections.Single().ContentHash,
                Is.EqualTo("39237827424411a63b11f929ab87077f2b11764fd2d777865847fa2cfe8006d5"));
        }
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
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(PromptBudgetStatus.Ok));
            Assert.That(result.Sections, Is.Empty);
            Assert.That(result.AllocatedChars, Is.Zero);
        }
    }


    // Covers edge case: seção opcional que cabe exatamente entra inteira.
    [Test]
    public void Allocate_SecaoExataNoBudget_IncluiInteira()
    {
        var result = PromptBudgeter.Allocate(
            [Section("exact", 0, PromptPriority.ProjectContext, "12345")],
            budgetChars: 5);

        var section = result.Sections.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(section.Decision, Is.EqualTo(PromptAllocationDecision.Included));
            Assert.That(section.AllocatedChars, Is.EqualTo(5));
        }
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

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Sections.Single(s => s.ContributorId == "workspace-later")
                .AllocatedChars, Is.EqualTo(10));
            Assert.That(result.Sections.Single(s => s.ContributorId == "external-first")
                .AllocatedChars, Is.EqualTo(5));
        }
    }

    // Covers SPEC-20261226-dynamic-context-exact-dedupe RF-002/AC-01:
    // duplicata dinâmica exata não consome budget mesmo quando cabe.
    [Test]
    public void Allocate_DuplicataDinamicaExata_OmiteComDuplicateContext()
    {
        var result = PromptBudgeter.Allocate(
            [
                Section("orientation", 10, PromptPriority.Orientation, "same context")
                    with { CacheTier = PromptCacheTier.Dynamic },
                Section("memory", 20, PromptPriority.MemoryAndSkills, "same context")
                    with { CacheTier = PromptCacheTier.Dynamic },
            ],
            budgetChars: 100);

        using (Assert.EnterMultipleScope())
        {
            var survivor = result.Sections.Single(s => s.ContributorId == "memory");
            var loser = result.Sections.Single(s => s.ContributorId == "orientation");
            Assert.That(survivor.Decision, Is.EqualTo(PromptAllocationDecision.Included));
            Assert.That(survivor.AllocatedChars, Is.EqualTo("same context".Length));
            Assert.That(loser.Decision, Is.EqualTo(PromptAllocationDecision.Omitted));
            Assert.That(loser.Reason, Is.EqualTo(PromptAllocationReason.DuplicateContext));
            Assert.That(loser.AllocatedChars, Is.Zero);
            Assert.That(result.AllocatedChars, Is.EqualTo("same context".Length));
        }
    }

    // Covers SPEC-20261226-dynamic-context-exact-dedupe RF-001/AC-02:
    // apenas line endings/trim canonizam; case e whitespace interno não.
    [Test]
    public void Allocate_CanonicalizacaoDinamica_NaoConfundeConteudoDistinto()
    {
        var result = PromptBudgeter.Allocate(
            [
                Section("canonical-a", 10, PromptPriority.MemoryAndSkills,
                    " same\r\ncontext ")
                    with { CacheTier = PromptCacheTier.Dynamic },
                Section("canonical-b", 20, PromptPriority.MemoryAndSkills,
                    "same\ncontext")
                    with { CacheTier = PromptCacheTier.Dynamic },
                Section("case-diff", 30, PromptPriority.MemoryAndSkills,
                    "Same\ncontext")
                    with { CacheTier = PromptCacheTier.Dynamic },
                Section("internal-space", 40, PromptPriority.MemoryAndSkills,
                    "same  \ncontext")
                    with { CacheTier = PromptCacheTier.Dynamic },
            ],
            budgetChars: 100);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Sections.Single(s => s.ContributorId == "canonical-b").Reason,
                Is.EqualTo(PromptAllocationReason.DuplicateContext));
            Assert.That(result.Sections.Single(s => s.ContributorId == "canonical-a").Decision,
                Is.EqualTo(PromptAllocationDecision.Included));
            Assert.That(result.Sections.Single(s => s.ContributorId == "case-diff").Decision,
                Is.EqualTo(PromptAllocationDecision.Included));
            Assert.That(result.Sections.Single(s => s.ContributorId == "internal-space").Decision,
                Is.EqualTo(PromptAllocationDecision.Included));
        }
    }

    // Covers SPEC-20261226-dynamic-context-exact-dedupe RF-002/AC-03/AC-04:
    // mandatory nunca é removido e vence duplicata opcional.
    [Test]
    public void Allocate_DuplicataMandatory_SobreviveEOpcionalEhOmitida()
    {
        var result = PromptBudgeter.Allocate(
            [
                Section("optional", 10, PromptPriority.UserInstruction, "contract")
                    with { CacheTier = PromptCacheTier.Dynamic },
                Section("mandatory", 20, PromptPriority.Orientation, "contract",
                    eviction: PromptEvictionPolicy.NeverEvict, mandatory: true)
                    with { CacheTier = PromptCacheTier.Dynamic },
                Section("mandatory-second", 30, PromptPriority.OptionalHeuristics, "contract",
                    eviction: PromptEvictionPolicy.NeverEvict, mandatory: true)
                    with { CacheTier = PromptCacheTier.Dynamic },
            ],
            budgetChars: 100);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Sections.Single(s => s.ContributorId == "mandatory").Decision,
                Is.EqualTo(PromptAllocationDecision.Included));
            Assert.That(result.Sections.Single(s => s.ContributorId == "mandatory-second").Decision,
                Is.EqualTo(PromptAllocationDecision.Included));
            Assert.That(result.Sections.Single(s => s.ContributorId == "optional").Reason,
                Is.EqualTo(PromptAllocationReason.DuplicateContext));
            Assert.That(result.AllocatedChars, Is.EqualTo("contract".Length * 2));
        }
    }

    // Covers SPEC-20261226-dynamic-context-exact-dedupe RF-001/AC-05:
    // tier static fica fora deste slice de dedupe.
    [Test]
    public void Allocate_DuplicataStatic_NaoEhDeduplicada()
    {
        var result = PromptBudgeter.Allocate(
            [
                Section("static-a", 10, PromptPriority.ProjectContext, "same"),
                Section("static-b", 20, PromptPriority.ProjectContext, "same"),
            ],
            budgetChars: 100);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Sections.Select(s => s.Decision),
                Is.All.EqualTo(PromptAllocationDecision.Included));
            Assert.That(result.AllocatedChars, Is.EqualTo("same".Length * 2));
        }
    }

    // Covers SPEC-20261226-dynamic-context-exact-dedupe RF-002 edge:
    // loser truncável/fallback não volta para mínimo, expansão ou catálogo.
    [Test]
    public void Allocate_DuplicataComMinimoEFallback_NaoConsomeBudget()
    {
        var result = PromptBudgeter.Allocate(
            [
                Section("survivor", 10, PromptPriority.MemoryAndSkills, "same")
                    with { CacheTier = PromptCacheTier.Dynamic },
                Section("loser", 20, PromptPriority.Orientation, "same",
                    minChars: 2, eviction: PromptEvictionPolicy.TruncateTail)
                    with { CacheTier = PromptCacheTier.Dynamic },
                Section("catalog-loser", 30, PromptPriority.Orientation, "same",
                    eviction: PromptEvictionPolicy.DegradeToCatalogOnly)
                    with { CacheTier = PromptCacheTier.Dynamic, CatalogContent = "catalog" },
            ],
            budgetChars: 100);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Sections.Single(s => s.ContributorId == "loser")
                .AllocatedChars, Is.Zero);
            Assert.That(result.Sections.Single(s => s.ContributorId == "catalog-loser")
                .AllocatedChars, Is.Zero);
            Assert.That(result.Sections.Single(s => s.ContributorId == "catalog-loser")
                .Decision, Is.EqualTo(PromptAllocationDecision.Omitted));
            Assert.That(result.Sections.Single(s => s.ContributorId == "catalog-loser")
                .Reason, Is.EqualTo(PromptAllocationReason.DuplicateContext));
            Assert.That(result.AllocatedChars, Is.EqualTo("same".Length));
        }
    }

    // Covers SPEC-20261226-dynamic-context-exact-dedupe RF-001 edge:
    // conteúdo canonicamente vazio não participa de dedupe.
    [Test]
    public void Allocate_ConteudoCanonicoVazio_NaoEhDeduplicado()
    {
        var result = PromptBudgeter.Allocate(
            [
                Section("empty-a", 10, PromptPriority.ProjectContext, "  \r\n")
                    with { CacheTier = PromptCacheTier.Dynamic },
                Section("empty-b", 20, PromptPriority.ProjectContext, "\n")
                    with { CacheTier = PromptCacheTier.Dynamic },
            ],
            budgetChars: 100);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Sections.Select(s => s.Decision),
                Is.All.EqualTo(PromptAllocationDecision.Included));
            Assert.That(result.Sections.Select(s => s.Reason),
                Is.All.Not.EqualTo(PromptAllocationReason.DuplicateContext));
        }
    }

    // Covers SPEC-20261226-dynamic-context-exact-dedupe edge:
    // winner e contexto único cabem exatamente após dedupe, sem overflow artificial.
    [Test]
    public void Allocate_LimiteExatoAposDedupe_IncluiSemOverflow()
    {
        var result = PromptBudgeter.Allocate(
            [
                Section("winner", 10, PromptPriority.ProjectContext, "12345")
                    with { CacheTier = PromptCacheTier.Dynamic },
                Section("loser", 20, PromptPriority.Orientation, "12345")
                    with { CacheTier = PromptCacheTier.Dynamic },
                Section("unique", 30, PromptPriority.MemoryAndSkills, "abc")
                    with { CacheTier = PromptCacheTier.Dynamic },
            ],
            budgetChars: 8);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(PromptBudgetStatus.Ok));
            Assert.That(result.Sections.Select(s => s.Decision).Count(
                d => d == PromptAllocationDecision.Included), Is.EqualTo(2));
            Assert.That(result.AllocatedChars, Is.EqualTo(8));
        }
    }

    // Covers SPEC-20261226-dynamic-context-exact-dedupe RF-002/RF-003 edge:
    // motivo duplicate do loser é preservado mesmo em mandatory overflow.
    [Test]
    public void Allocate_MandatoryOverflow_PreservaDuplicateContextDoLoser()
    {
        var result = PromptBudgeter.Allocate(
            [
                Section("mandatory", 10, PromptPriority.SafetyInvariant, "123456",
                    eviction: PromptEvictionPolicy.NeverEvict, mandatory: true),
                Section("survivor", 20, PromptPriority.ProjectContext, "same")
                    with { CacheTier = PromptCacheTier.Dynamic },
                Section("loser", 30, PromptPriority.Orientation, "same")
                    with { CacheTier = PromptCacheTier.Dynamic },
            ],
            budgetChars: 5);

        var loser = result.Sections.Single(s => s.ContributorId == "loser");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(PromptBudgetStatus.MandatoryOverflow));
            Assert.That(loser.Reason, Is.EqualTo(PromptAllocationReason.DuplicateContext));
            Assert.That(loser.AllocatedChars, Is.Zero);
        }
    }

    // Covers SPEC-20261226-dynamic-context-exact-dedupe RF-002:
    // desempates de survivor seguem trust, ordem, id e índice.
    [Test]
    public void Allocate_Duplicatas_RespeitamDesempatesDeterministicos()
    {
        var byTrust = PromptBudgeter.Allocate(
            [
                Section("external-first", 1, PromptPriority.ProjectContext, "same")
                    with { CacheTier = PromptCacheTier.Dynamic, Trust = PromptTrustLevel.External },
                Section("system-second", 2, PromptPriority.ProjectContext, "same")
                    with { CacheTier = PromptCacheTier.Dynamic },
            ], 100);
        var byOrder = PromptBudgeter.Allocate(
            [
                Section("late-order", 20, PromptPriority.ProjectContext, "same")
                    with { CacheTier = PromptCacheTier.Dynamic },
                Section("early-order", 10, PromptPriority.ProjectContext, "same")
                    with { CacheTier = PromptCacheTier.Dynamic },
            ], 100);
        var byId = PromptBudgeter.Allocate(
            [
                Section("zeta", 10, PromptPriority.ProjectContext, "same")
                    with { CacheTier = PromptCacheTier.Dynamic },
                Section("alpha", 10, PromptPriority.ProjectContext, "same")
                    with { CacheTier = PromptCacheTier.Dynamic },
            ], 100);
        var firstIndex = Section("same-id", 10, PromptPriority.ProjectContext, "same")
            with { CacheTier = PromptCacheTier.Dynamic };
        var secondIndex = firstIndex with { SectionIndex = 1 };
        var byIndex = PromptBudgeter.Allocate([secondIndex, firstIndex], 100);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(byTrust.Sections.Single(s => s.ContributorId == "system-second")
                .Decision, Is.EqualTo(PromptAllocationDecision.Included));
            Assert.That(byOrder.Sections.Single(s => s.ContributorId == "early-order")
                .Decision, Is.EqualTo(PromptAllocationDecision.Included));
            Assert.That(byId.Sections.Single(s => s.ContributorId == "alpha")
                .Decision, Is.EqualTo(PromptAllocationDecision.Included));
            Assert.That(byIndex.Sections.Single(s => s.SectionIndex == 0).Decision,
                Is.EqualTo(PromptAllocationDecision.Included));
            Assert.That(byIndex.Sections.Single(s => s.SectionIndex == 1).Reason,
                Is.EqualTo(PromptAllocationReason.DuplicateContext));
        }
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

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Sections.Select(s => s.SectionIndex), Is.EqualTo([0, 1]));
            Assert.That(second.Sections.Select(s => s.SectionIndex), Is.EqualTo([0, 1]));
            Assert.That(first.Sections.Select(s => s.ContentHash),
                Is.EqualTo(second.Sections.Select(s => s.ContentHash)));
        }
    }

    // Covers edge cases: metadata estrutural inconsistente falha fechado.
    [Test]
    public void Allocate_MetadataInvalida_LancaValidacao()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.Throws<ArgumentException>(() => PromptBudgeter.Allocate(
                [Section("", 0, PromptPriority.ProjectContext, "abc")], budgetChars: 10));
            Assert.Throws<ArgumentException>(() => PromptBudgeter.Allocate(
                [Section("negative", 0, PromptPriority.ProjectContext, "abc", minChars: -1)],
                budgetChars: 10));
            Assert.Throws<ArgumentException>(() => PromptBudgeter.Allocate(
                [Section("inverted", 0, PromptPriority.ProjectContext, "abc",
                    minChars: 2, maxChars: 1)], budgetChars: 10));
        }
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
        using (Assert.EnterMultipleScope())
        {
            Assert.That(section.Decision, Is.EqualTo(PromptAllocationDecision.Omitted));
            Assert.That(section.Reason,
                Is.EqualTo(PromptAllocationReason.MinimumAboveMaximum));
        }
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
        using (Assert.EnterMultipleScope())
        {
            Assert.That(section.Decision, Is.EqualTo(PromptAllocationDecision.Omitted));
            Assert.That(section.Reason, Is.EqualTo(PromptAllocationReason.BudgetExhausted));
        }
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

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Sections.Single(s => s.ContributorId == "whole").Reason,
                Is.EqualTo(PromptAllocationReason.WholeSectionRequired));
            Assert.That(result.Sections.Single(s => s.ContributorId == "catalog").Reason,
                Is.EqualTo(PromptAllocationReason.SemanticFallbackUnavailable));
            Assert.That(result.Sections.Select(s => s.AllocatedChars), Is.All.Zero);
        }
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
        using (Assert.EnterMultipleScope())
        {
            Assert.That(section.Decision,
                Is.EqualTo(PromptAllocationDecision.Omitted));
            Assert.That(section.AllocatedChars, Is.Zero);
        }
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
