using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using OpenWebUI.Api.Completions;
using OpenWebUI.Api.Completions.Contributors;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;
using OpenWebUI.Infrastructure.SystemPrompt;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261225-prompt-budget-enforcement: calculadora model-aware,
/// materialização e integração do enforcement de system prompt.
/// </summary>
[TestFixture]
public class PromptBudgetEnforcementTests
{
    private string _dbPath = null!;
    private AppDbContext _db = null!;
    private ConfigService _config = null!;

    [SetUp]
    public void SetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"owui-pbe-{Guid.NewGuid():N}.db");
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

    // Covers RF-001: o share máximo do modelo limita o budget em caracteres.
    [Test]
    public void Calculator_ShareDoModelo_LimitaBudgetEmChars()
    {
        var chars = SystemPromptBudgetCalculator.CalculateChars(
            contextWindowTokens: 128_000,
            maxSharePercent: 25,
            toolSchemaTokens: 4_096,
            mediaReserveTokens: 0,
            outputReserveTokens: 4_096,
            safetyMarginTokens: 10_240,
            conversationReserveTokens: 4_096);

        Assert.That(chars, Is.EqualTo(128_000));
    }

    // Covers RF-002/AC edge: truncamento de cauda respeita o limite sem
    // terminar no meio de uma tag angle-bracket.
    [Test]
    public void Materializer_TruncateTail_NaoCortaTagPelaMetade()
    {
        var content = "abc <tag attr=\"123\"> suffix";
        var section = Section(content, PromptEvictionPolicy.TruncateTail);
        var allocation = Allocation(section, PromptAllocationDecision.TruncatedTail, 14);

        var materialized = PromptBudgetMaterializer.Materialize(section, allocation);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(materialized, Is.EqualTo("abc "));
            Assert.That(materialized!, Has.Length.LessThanOrEqualTo(14));
        }
    }

    // Covers RF-002 edge: truncamento de cauda prefere boundary de linha.
    [Test]
    public void Materializer_TruncateTail_PrefereBoundaryDeLinha()
    {
        var section = Section("aaaa\nbbbb\ncccc", PromptEvictionPolicy.TruncateTail);
        var allocation = Allocation(section, PromptAllocationDecision.TruncatedTail, 11);

        var materialized = PromptBudgetMaterializer.Materialize(section, allocation);

        Assert.That(materialized, Is.EqualTo("aaaa\nbbbb"));
    }

    // Covers RF-002 edge: truncamento middle preserva início/fim dentro do cap.
    [Test]
    public void Materializer_TruncateMiddle_PreservaInicioEFimDentroDoCap()
    {
        var section = Section(
            "0123456789abcdefghijklmnopqrstuvwxyz", PromptEvictionPolicy.TruncateMiddle);
        var allocation = Allocation(section, PromptAllocationDecision.TruncatedMiddle, 21);

        var materialized = PromptBudgetMaterializer.Materialize(section, allocation);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(materialized, Does.StartWith("012"));
            Assert.That(materialized, Does.EndWith("xyz"));
            Assert.That(materialized, Does.Contain("…"));
            Assert.That(materialized!, Has.Length.LessThanOrEqualTo(21));
        }
    }

    // Covers RF-002 edge: truncamento nunca produz surrogate UTF-16 partido.
    [Test]
    public void Materializer_TruncateTail_NaoParteSurrogate()
    {
        var section = Section("abc😀def", PromptEvictionPolicy.TruncateTail);
        var allocation = Allocation(section, PromptAllocationDecision.TruncatedTail, 4);

        var materialized = PromptBudgetMaterializer.Materialize(section, allocation);

        Assert.That(materialized, Is.EqualTo("abc"));
    }

    // Covers RF-002 edge: boundary exata inclui o conteúdo sem alteração.
    [Test]
    public void Allocate_BoundaryExata_IncluiConteudoSemAlteracao()
    {
        var section = Section(new string('E', 40), PromptEvictionPolicy.TruncateTail);

        var result = PromptBudgeter.Allocate([section], 40);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Sections.Single().Decision,
                Is.EqualTo(PromptAllocationDecision.Included));
            Assert.That(PromptBudgetMaterializer.Materialize(
                section, result.Sections.Single()), Is.EqualTo(section.Content));
        }
    }

    // Covers RF-003: fallback maior que o espaço disponível não vaza acima do
    // budget; a seção é omitida com razão estrutural.
    [Test]
    public void Allocate_CatalogoMaiorQueEspaco_OmiteSemUltrapassarBudget()
    {
        var mandatory = new PromptBudgetSection(
            "mandatory", 0, 0,
            PromptPriority.SafetyInvariant, PromptTrustLevel.System,
            PromptCacheTier.Static, 0, int.MaxValue,
            PromptEvictionPolicy.NeverEvict, true, new string('M', 20));
        var degradable = Section(
            new string('F', 100), PromptEvictionPolicy.DegradeToCatalogOnly,
            catalog: new string('C', 50));

        var result = PromptBudgeter.Allocate([mandatory, degradable], 40);

        var degraded = result.Sections.Single(s => s.ContributorId == degradable.ContributorId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(degraded.Decision, Is.EqualTo(PromptAllocationDecision.Omitted));
            Assert.That(degraded.Reason,
                Is.EqualTo(PromptAllocationReason.SemanticFallbackUnavailable));
            Assert.That(result.Sections.Sum(s => s.AllocatedChars),
                Is.LessThanOrEqualTo(40));
        }
    }

    // Covers RF-003: fallback de catálogo entra no orçamento quando o corpo
    // completo de uma seção degradável não cabe.
    [Test]
    public void Allocate_DegradableSemEspacoParaCorpo_UsaCatalogoDentroDoBudget()
    {
        var mandatory = new PromptBudgetSection(
            "mandatory", 0, 0,
            PromptPriority.SafetyInvariant, PromptTrustLevel.System,
            PromptCacheTier.Static, 0, int.MaxValue,
            PromptEvictionPolicy.NeverEvict, true, new string('M', 20));
        var degradable = Section(
            new string('F', 100), PromptEvictionPolicy.DegradeToCatalogOnly,
            catalog: new string('C', 20));

        var result = PromptBudgeter.Allocate([mandatory, degradable], 40);

        var degraded = result.Sections.Single(s => s.ContributorId == degradable.ContributorId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Status, Is.EqualTo(PromptBudgetStatus.Ok));
            Assert.That(degraded.Decision,
                Is.EqualTo(PromptAllocationDecision.DegradedToCatalogOnly));
            Assert.That(degraded.AllocatedChars, Is.EqualTo(20));
            Assert.That(degraded.Reason,
                Is.EqualTo(PromptAllocationReason.CatalogFallback));
        }
    }

    // Covers RF-002/AC-03: instrução de usuário é preservada antes de
    // heurística opcional quando o orçamento aperta.
    [Test]
    public async Task Pipeline_BudgetApertado_UserInstructionAntesDeOpcional()
    {
        await _config.SetAsync("context_window:fake:1:tokens", 32_000L);
        await _config.SetAsync("prompt_budget:max_share_percent", 5);
        var userInstruction = new string('U', 6_200);
        var optional = new string('O', 1_000);
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")]);

        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario,
            Deps(
                new ConfigurableContributor(1, optional),
                new ConfigurableContributor(2, userInstruction,
                    PromptPriority.UserInstruction,
                    PromptEvictionPolicy.TruncateTail)),
            CancellationToken.None);

        var system = effective.Messages.Single(m => m.Role == "system").Content;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(system, Does.Contain(userInstruction));
            Assert.That(system, Does.Not.Contain(optional));
            Assert.That(system, Has.Length.LessThanOrEqualTo(6_400));
        }
    }

    // Covers SPEC-20261226-project-instruction-budget-sections RF-003/AC-06:
    // enforcement decide truncamento/omissão por arquivo de instrução, não por bundle.
    [Test]
    public async Task Pipeline_BudgetApertado_InstrucoesProjetoSaoDecididasPorArquivo()
    {
        var root = Path.Join(Path.GetTempPath(), $"owui-instr-budget-{Guid.NewGuid():N}");
        try
        {
            var repos = new WorkspaceRepoService(_config, new StubEnv(root));
            var repoDir = Path.Join(repos.WorkspaceRoot(Usuario.Id), "repos", "o__b");
            Directory.CreateDirectory(Path.Join(repoDir, ".git"));
            await File.WriteAllTextAsync(Path.Join(repoDir, "AGENTS.md"), new string('A', 7_000));
            await File.WriteAllTextAsync(Path.Join(repoDir, "CLAUDE.md"), new string('C', 5_000));
            await _config.SetAsync($"u:{Usuario.Id}:workspace.repo",
                new WorkspaceRepoBinding("o/b", "main", "repos/o__b"));
            await _config.SetAsync("context_window:fake:1:tokens", 128_000L);
            await _config.SetAsync("prompt_budget:max_share_percent", 25);
            var request = new ChatCompletionRequest(
                "fake:1", [new ChatCompletionMessage("user", "oi")]);
            var deps = new ChatPipeline.EnrichDeps(_db, _config, null!, null!, repos,
                [new RepoBindingContributor()]);

            var adequateFirst = await ChatPipeline.EnrichRequestAsync(
                request, Usuario, deps, CancellationToken.None);
            var adequateSecond = await ChatPipeline.EnrichRequestAsync(
                request, Usuario, deps, CancellationToken.None);
            var adequateSystem = adequateFirst.Messages.Single(m => m.Role == "system").Content;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(adequateSystem, Is.EqualTo(
                    adequateSecond.Messages.Single(m => m.Role == "system").Content));
                Assert.That(adequateSystem.IndexOf("Repositório vinculado", StringComparison.Ordinal),
                    Is.LessThan(adequateSystem.IndexOf("source=\"AGENTS.md\"", StringComparison.Ordinal)));
                Assert.That(adequateSystem.IndexOf("source=\"AGENTS.md\"", StringComparison.Ordinal),
                    Is.LessThan(adequateSystem.IndexOf("source=\"CLAUDE.md\"", StringComparison.Ordinal)));
            }

            await _config.SetAsync("context_window:fake:1:tokens", 32_000L);
            await _config.SetAsync("prompt_budget:max_share_percent", 5);
            PromptCompositionDiagnostics? diagnostics = null;

            var effective = await ChatPipeline.EnrichRequestAsync(
                request, Usuario, deps,
                CancellationToken.None,
                compositionDiagnostics: d => diagnostics = d);

            var repoSections = diagnostics!.Sections
                .Where(s => s.ContributorId == "repo-binding-orientation")
                .OrderBy(s => s.SectionIndex)
                .ToList();
            var system = effective.Messages.Single(m => m.Role == "system").Content;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(repoSections, Has.Count.EqualTo(3));
                Assert.That(repoSections[0].Decision, Is.EqualTo(PromptAllocationDecision.Included));
                Assert.That(repoSections[1].Decision, Is.EqualTo(PromptAllocationDecision.TruncatedTail));
                Assert.That(repoSections[2].Decision, Is.EqualTo(PromptAllocationDecision.Omitted));
                Assert.That(system, Does.Contain("<project_instructions source=\"AGENTS.md\">"));
                Assert.That(system, Does.Not.Contain("<project_instructions source=\"CLAUDE.md\">"));
                Assert.That(System.Text.Json.JsonSerializer.Serialize(repoSections),
                    Does.Not.Contain("AGENTS.md").And.Not.Contain("CLAUDE.md"));
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    // Covers RF-002 edge: seção vazia não produz heading nem whitespace extra.
    [Test]
    public async Task Pipeline_SecaoVazia_NaoProduzWhitespaceExtra()
    {
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")]);

        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario,
            Deps(
                new ConfigurableContributor(1, ""),
                new ConfigurableContributor(2, "CONTEUDO")),
            CancellationToken.None);

        var system = effective.Messages.Single(m => m.Role == "system").Content;
        Assert.That(system, Is.EqualTo("CONTEUDO"));
    }

    // Covers RF-002 edge: separadores do join contam no orçamento final sem
    // copiar conteúdo para metadata.
    [Test]
    public async Task Pipeline_DuasSecoesMesmoTier_SeparadoresContamNoBudget()
    {
        await _config.SetAsync("context_window:fake:1:tokens", 32_000L);
        await _config.SetAsync("prompt_budget:max_share_percent", 5);
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")]);

        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario,
            Deps(
                new ConfigurableContributor(1, new string('U', 6_200),
                    PromptPriority.UserInstruction,
                    PromptEvictionPolicy.TruncateTail),
                new ConfigurableContributor(2, new string('O', 1_000),
                    PromptPriority.OptionalHeuristics,
                    PromptEvictionPolicy.TruncateTail)),
            CancellationToken.None);

        var system = effective.Messages.Single(m => m.Role == "system").Content;
        Assert.That(system, Has.Length.EqualTo(6_400));
    }

    // Covers RF-002/AC-01/AC-02: enforcement nunca reordena os tiers;
    // static permanece antes de dynamic mesmo com contributor dynamic antes.
    [Test]
    public async Task Pipeline_StaticBeforeDynamic_OrdemPreservada()
    {
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")]);

        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario,
            Deps(
                new ConfigurableContributor(1, "DYNAMIC", tier: PromptCacheTier.Dynamic),
                new ConfigurableContributor(2, "STATIC", tier: PromptCacheTier.Static)),
            CancellationToken.None);

        var systems = effective.Messages.Where(m => m.Role == "system").ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(systems, Has.Count.EqualTo(2));
            Assert.That(systems[0].Content, Is.EqualTo("STATIC"));
            Assert.That(systems[1].Content, Is.EqualTo("DYNAMIC"));
            Assert.That(effective.Messages, Has.Count.EqualTo(3));
            Assert.That(effective.Messages[2].Role, Is.EqualTo("user"));
        }
    }

    // Covers RF-001 edge: modelo sem override usa a janela conservadora do
    // coordenador e marca apenas metadata numérica estrutural.
    [Test]
    public async Task Pipeline_ModeloDesconhecido_UsaJanelaDefaultConservadora()
    {
        var request = new ChatCompletionRequest(
            "unknown-model", [new ChatCompletionMessage("user", "oi")]);

        PromptCompositionDiagnostics? diagnostics = null;
        await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(), CancellationToken.None,
            compositionDiagnostics: d => diagnostics = d);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(diagnostics!.BudgetChars, Is.EqualTo(128_000));
            Assert.That(diagnostics.BudgetContextWindowTokens, Is.EqualTo(128_000));
            Assert.That(diagnostics.BudgetModelWindowKnown, Is.False);
        }
    }

    // Covers RF-001/RF-002/AC-05: enforcement usa a janela configurada do
    // modelo e trunca conteúdo opcional em vez de apenas medir em shadow.
    [Test]
    public async Task Pipeline_JanelaMenor_TruncaConteudoOpcionalDentroDoBudget()
    {
        await _config.SetAsync("context_window:fake:1:tokens", 32_000L);
        await _config.SetAsync("prompt_budget:max_share_percent", 5);
        var content = new string('X', 10_000);
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")]);

        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario,
            Deps(new ConfigurableContributor(0, content,
                eviction: PromptEvictionPolicy.TruncateTail)),
            CancellationToken.None);

        var system = effective.Messages.Single(m => m.Role == "system");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(system.Content, Is.Not.EqualTo(content));
            Assert.That(system.Content, Has.Length.LessThanOrEqualTo(6_400));
            Assert.That(content.StartsWith(system.Content, StringComparison.Ordinal), Is.True);
        }
    }

    // Covers RF-003/AC-06: na pipeline, corpo degradável que não cabe é
    // substituído pelo catálogo compacto em vez de desaparecer.
    [Test]
    public async Task Pipeline_CorpoDegradavelNaoCabe_MaterializaCatalogo()
    {
        await _config.SetAsync("context_window:fake:1:tokens", 32_000L);
        await _config.SetAsync("prompt_budget:max_share_percent", 5);
        var full = new string('F', 1_000);
        var catalog = "## Skill: synthetic\nload with builtin:skill";
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")]);

        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario,
            Deps(
                new ConfigurableContributor(0, new string('M', 6_200),
                    PromptPriority.SafetyInvariant,
                    PromptEvictionPolicy.NeverEvict, mandatory: true),
                new ConfigurableContributor(1, full,
                    eviction: PromptEvictionPolicy.DegradeToCatalogOnly,
                    catalog: [catalog])),
            CancellationToken.None);

        var system = effective.Messages.Single(m => m.Role == "system");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(system.Content, Does.Contain(catalog));
            Assert.That(system.Content, Does.Not.Contain(full));
            Assert.That(system.Content, Has.Length.LessThanOrEqualTo(6_400));
        }
    }

    // Covers RF-004/AC-07: system do request participa do budget e não é
    // um bypass ilimitado.
    [Test]
    public async Task Pipeline_RequestSystemGrande_EhBudgetedComoUserInstruction()
    {
        await _config.SetAsync("context_window:fake:1:tokens", 32_000L);
        await _config.SetAsync("prompt_budget:max_share_percent", 5);
        var requestSystem = new string('R', 10_000);
        var request = new ChatCompletionRequest(
            "fake:1",
            [
                new ChatCompletionMessage("system", requestSystem),
                new ChatCompletionMessage("user", "oi"),
            ]);

        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(), CancellationToken.None);

        var systems = effective.Messages.Where(m => m.Role == "system").ToList();
        var dynamic = systems[^1].Content;
        var total = systems.Sum(s => s.Content.Length);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dynamic, Is.Not.EqualTo(requestSystem));
            Assert.That(dynamic, Has.Length.LessThan(requestSystem.Length));
            Assert.That(total, Is.LessThanOrEqualTo(6_400));
        }
    }

    // Covers RF-004 edge: apenas o primeiro system do request é budgeted;
    // system messages adicionais preservam o merge atual por contrato.
    [Test]
    public async Task Pipeline_MultiplosRequestSystems_PrimeiroBudgetedDemaisPreservados()
    {
        await _config.SetAsync("context_window:fake:1:tokens", 32_000L);
        await _config.SetAsync("prompt_budget:max_share_percent", 5);
        var firstSystem = new string('A', 10_000);
        var secondSystem = new string('B', 500);
        var request = new ChatCompletionRequest(
            "fake:1",
            [
                new ChatCompletionMessage("system", firstSystem),
                new ChatCompletionMessage("system", secondSystem),
                new ChatCompletionMessage("user", "oi"),
            ]);

        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(), CancellationToken.None);

        var systems = effective.Messages.Where(m => m.Role == "system").ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(systems.Select(m => m.Content), Does.Contain(secondSystem));
            Assert.That(systems.Select(m => m.Content), Does.Not.Contain(firstSystem));
        }
    }

    // Covers RF-003: skills anexadas ao modelo degradam para nome/descrição
    // sem copiar o corpo completo.
    [Test]
    public async Task ModelSkills_CatalogFallback_TemNomeSemCorpo()
    {
        var skill = new Skill
        {
            UserId = Usuario.Id,
            Name = "reviewer",
            Description = "revisa código",
            Content = "CORPO-COMPLETO-DA-SKILL",
            IsActive = true,
        };
        _db.Skills.Add(skill);
        await _db.SaveChangesAsync();
        var contributor = new ModelSkillsContributor(_db);
        var ctx = new PromptContext
        {
            Request = new ChatCompletionRequest(
                "m", [new ChatCompletionMessage("user", "oi")], Stream: true),
            User = Usuario,
            LastUserText = "oi",
            Model = "m",
            Ct = CancellationToken.None,
            CustomModel = new ModelEntry
            {
                UserId = Usuario.Id,
                MetaJson = $"{{\"skill_ids\":[\"{skill.Id}\"]}}",
            },
        };

        var full = await contributor.ContributeAsync(ctx);
        var fallback = await contributor.ContributeCatalogAsync(ctx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(full, Has.Count.EqualTo(1));
            Assert.That(fallback, Has.Count.EqualTo(1));
            Assert.That(fallback[0], Does.Contain("reviewer"));
            Assert.That(fallback[0], Does.Contain("revisa código"));
            Assert.That(fallback[0], Does.Not.Contain("CORPO-COMPLETO-DA-SKILL"));
        }
    }

    // Covers RF-001/AC-02: reserva explícita de mídia reduz o budget efetivo.
    [Test]
    public async Task Pipeline_ComAnexo_ReservaMediaReduzBudget()
    {
        await _config.SetAsync("context_window:fake:1:tokens", 32_000L);
        await _config.SetAsync("prompt_budget:max_share_percent", 25);
        await _config.SetAsync("prompt_budget:media_reserve_tokens", 16_000);
        var contributor = new ConfigurableContributor(
            80, new string('M', 50_000), eviction: PromptEvictionPolicy.TruncateTail);
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")],
            FileIds: ["missing-file"]);

        PromptCompositionDiagnostics? diagnostics = null;
        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(contributor), CancellationToken.None,
            compositionDiagnostics: d => diagnostics = d);

        var total = effective.Messages.Where(m => m.Role == "system")
            .Sum(m => m.Content.Length);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(diagnostics!.BudgetChars, Is.EqualTo(4_608));
            Assert.That(diagnostics.AllocatedChars, Is.EqualTo(4_608));
            Assert.That(diagnostics.BudgetEnforced, Is.True);
            Assert.That(diagnostics.BudgetContextWindowTokens, Is.EqualTo(32_000));
            Assert.That(diagnostics.BudgetModelWindowKnown, Is.True);
            Assert.That(diagnostics.BudgetMediaTokens, Is.EqualTo(16_000));
            Assert.That(diagnostics.BudgetConversationReserveTokens, Is.EqualTo(4_096));
            Assert.That(total, Is.EqualTo(4_608));
        }
    }

    // Covers SPEC-20261226-media-aware-prompt-reserve RF-003/AC-03:
    // anexo grande usa estimativa medida acima do floor conservador.
    [Test]
    public async Task Pipeline_AnexoGrande_UsaEstimativaMediaAcimaDoFloor()
    {
        await _config.SetAsync("context_window:fake:1:tokens", 128_000L);
        _db.Files.Add(new FileEntry
        {
            Id = "large-file", UserId = Usuario.Id,
            Filename = "nome-secreto-do-anexo.bin", Size = 96_000,
        });
        await _db.SaveChangesAsync();
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")],
            FileIds: ["large-file"]);
        PromptCompositionDiagnostics? diagnostics = null;

        await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(), CancellationToken.None,
            compositionDiagnostics: d => diagnostics = d);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(diagnostics!.BudgetMediaTokens, Is.EqualTo(32_000));
            Assert.That(System.Text.Json.JsonSerializer.Serialize(diagnostics),
                Does.Not.Contain("large-file").And.Not.Contain("nome-secreto-do-anexo.bin"));
        }
    }

    // Covers SPEC-20261226-media-aware-prompt-reserve RF-003/AC-01:
    // sem anexo não há pressão de mídia.
    [Test]
    public async Task Pipeline_SemAnexo_MidiaZero()
    {
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")]);
        PromptCompositionDiagnostics? diagnostics = null;

        await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(), CancellationToken.None,
            compositionDiagnostics: d => diagnostics = d);

        Assert.That(diagnostics!.BudgetMediaTokens, Is.Zero);
    }

    // Covers SPEC-20261226-media-aware-prompt-reserve RF-002/AC-05:
    // id duplicado entre request e mensagem conta uma única vez.
    [Test]
    public async Task Pipeline_AnexoDuplicado_ContaUmaVez()
    {
        _db.Files.Add(new FileEntry
        {
            Id = "dup-file", UserId = Usuario.Id, Size = 60_000,
        });
        await _db.SaveChangesAsync();
        var request = new ChatCompletionRequest(
            "fake:1",
            [new ChatCompletionMessage("user", "oi", FileIds: ["dup-file"])],
            FileIds: ["dup-file"]);
        PromptCompositionDiagnostics? diagnostics = null;

        await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(), CancellationToken.None,
            compositionDiagnostics: d => diagnostics = d);

        Assert.That(diagnostics!.BudgetMediaTokens, Is.EqualTo(20_000));
    }

    // Covers SPEC-20261226-media-aware-prompt-reserve RF-001/AC-06:
    // imagem inline usa a estimativa determinística de bytes decodificados.
    [Test]
    public async Task Pipeline_ImagemInline_UsaEstimativaDeterministica()
    {
        var request = new ChatCompletionRequest(
            "fake:1",
            [new ChatCompletionMessage("user", "img",
                Images: [new ChatImageData("image/png", new string('a', 20_000))])]);
        PromptCompositionDiagnostics? diagnostics = null;

        await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(), CancellationToken.None,
            compositionDiagnostics: d => diagnostics = d);

        Assert.That(diagnostics!.BudgetMediaTokens, Is.EqualTo(5_000));
    }

    // Covers SPEC-20261226-media-aware-prompt-reserve RF-001/RF-003/AC-07:
    // floor zero não desativa a medição; metadata ausente usa fallback de conteúdo.
    [Test]
    public async Task Pipeline_ArquivoAusenteComFloorZero_UsaFallbackConteudo()
    {
        await _config.SetAsync("prompt_budget:media_reserve_tokens", 0);
        var request = new ChatCompletionRequest(
            "fake:1",
            [new ChatCompletionMessage("user", new string('x', 4_000))],
            FileIds: ["missing-file"]);
        PromptCompositionDiagnostics? diagnostics = null;

        await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(), CancellationToken.None,
            compositionDiagnostics: d => diagnostics = d);

        Assert.That(diagnostics!.BudgetMediaTokens, Is.EqualTo(1_000));
    }

    // Covers SPEC-20261226-media-aware-prompt-reserve RF-001/RF-004 security:
    // arquivo de outro usuário não vira oráculo de existência/tamanho.
    [Test]
    public async Task Pipeline_AnexoDeOutroUsuario_NaoMedeTamanho()
    {
        await _config.SetAsync("prompt_budget:media_reserve_tokens", 0);
        _db.Files.Add(new FileEntry
        {
            Id = "foreign-file", UserId = "other-user", Size = 96_000,
        });
        await _db.SaveChangesAsync();
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")],
            FileIds: ["foreign-file"]);
        PromptCompositionDiagnostics? diagnostics = null;

        await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(), CancellationToken.None,
            compositionDiagnostics: d => diagnostics = d);

        Assert.That(diagnostics!.BudgetMediaTokens, Is.EqualTo(1));
    }

    // Covers SPEC-20261226-media-aware-prompt-reserve RF-001/RF-002 edge:
    // id ausente duplicado na mesma mensagem usa fallback uma única vez.
    [Test]
    public async Task Pipeline_AnexoAusenteDuplicado_FallbackContaUmaVez()
    {
        await _config.SetAsync("prompt_budget:media_reserve_tokens", 0);
        var request = new ChatCompletionRequest(
            "fake:1",
            [new ChatCompletionMessage("user", new string('x', 4_000),
                FileIds: ["missing-file", "missing-file"])]);
        PromptCompositionDiagnostics? diagnostics = null;

        await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(), CancellationToken.None,
            compositionDiagnostics: d => diagnostics = d);

        Assert.That(diagnostics!.BudgetMediaTokens, Is.EqualTo(1_000));
    }

    // Covers SPEC-20261226-media-aware-prompt-reserve RF-002 edge:
    // sem mensagem de usuário, ids do request usam projeção só de estimativa.
    [Test]
    public async Task Pipeline_RequestFileIdsSemUsuario_ProjetaSomenteParaEstimativa()
    {
        _db.Files.Add(new FileEntry
        {
            Id = "orphan-file", UserId = Usuario.Id, Size = 60_000,
        });
        await _db.SaveChangesAsync();
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("assistant", "contexto")],
            FileIds: ["orphan-file"]);
        PromptCompositionDiagnostics? diagnostics = null;

        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(), CancellationToken.None,
            compositionDiagnostics: d => diagnostics = d);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(diagnostics!.BudgetMediaTokens, Is.EqualTo(20_000));
            Assert.That(effective.Messages.Count(m =>
                m is { Role: "user", Content: "" }), Is.Zero);
        }
    }

    // Covers SPEC-20261226-media-aware-prompt-reserve RF-003/AC-08:
    // mesma entrada de anexo produz medição e composição determinísticas.
    [Test]
    public async Task Pipeline_AnexoRepetido_MedicaoDeterministica()
    {
        _db.Files.Add(new FileEntry
        {
            Id = "repeat-file", UserId = Usuario.Id, Size = 60_000,
        });
        await _db.SaveChangesAsync();
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")],
            FileIds: ["repeat-file"]);
        PromptCompositionDiagnostics? firstDiagnostics = null;
        PromptCompositionDiagnostics? secondDiagnostics = null;

        var first = await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(), CancellationToken.None,
            compositionDiagnostics: d => firstDiagnostics = d);
        var second = await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(), CancellationToken.None,
            compositionDiagnostics: d => secondDiagnostics = d);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstDiagnostics!.BudgetMediaTokens, Is.EqualTo(20_000));
            Assert.That(secondDiagnostics!.BudgetMediaTokens, Is.EqualTo(20_000));
            Assert.That(first.Messages.Select(m => $"{m.Role}:{m.Content}").ToArray(),
                Is.EqualTo(second.Messages.Select(m => $"{m.Role}:{m.Content}").ToArray()));
        }
    }

    // Covers RF-001/AC-02: schema de tools reservado reduz o budget efetivo.
    [Test]
    public async Task Pipeline_ComToolSchema_ReservaSchemaReduzBudget()
    {
        await _config.SetAsync("context_window:fake:1:tokens", 32_000L);
        await _config.SetAsync("prompt_budget:max_share_percent", 25);
        using var toolDoc = System.Text.Json.JsonDocument.Parse(
            "{\"type\":\"function\",\"function\":{\"name\":\"large\",\"description\":\""
            + new string('D', 60_000) + "\"}}");
        var tool = toolDoc.RootElement.Clone();
        var contributor = new ConfigurableContributor(
            80, new string('T', 50_000), eviction: PromptEvictionPolicy.TruncateTail);
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")], Tools: [tool]);

        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(contributor), CancellationToken.None);

        var total = effective.Messages.Where(m => m.Role == "system")
            .Sum(m => m.Content.Length);
        var toolTokens = ContextTokens.Estimate(
            tool.GetRawText().Length);
        var expectedTokens = 32_000 - toolTokens - 4_096 - 2_560 - 4_096;
        Assert.That(total, Is.EqualTo(expectedTokens * 4));
    }

    // Covers RF-001/AC-02: max_tokens explícito reduz o budget efetivo.
    [Test]
    public async Task Pipeline_ComMaxTokens_ReservaSaidaReduzBudget()
    {
        await _config.SetAsync("context_window:fake:1:tokens", 32_000L);
        await _config.SetAsync("prompt_budget:max_share_percent", 25);
        var contributor = new ConfigurableContributor(
            80, new string('S', 50_000), eviction: PromptEvictionPolicy.TruncateTail);
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")],
            Params: new Dictionary<string, object> { ["max_tokens"] = 18_000 });

        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(contributor), CancellationToken.None);

        var total = effective.Messages.Where(m => m.Role == "system")
            .Sum(m => m.Content.Length);
        Assert.That(total, Is.EqualTo(12_992));
    }

    // Covers RF-001/AC-03: decisão é recomputada por chamada quando a janela
    // configurada muda, sem cache de budget entre requests.
    [Test]
    public async Task Pipeline_JanelaConfiguradaMuda_RecomputePorChamada()
    {
        await _config.SetAsync("context_window:fake:1:tokens", 32_000L);
        await _config.SetAsync("prompt_budget:max_share_percent", 5);
        var content = new string('R', 20_000);
        var contributor = new ConfigurableContributor(
            80, content, eviction: PromptEvictionPolicy.TruncateTail);
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")], Stream: true);

        var tight = await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(contributor), CancellationToken.None);
        await _config.SetAsync("context_window:fake:1:tokens", 128_000L);
        var wide = await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(contributor), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tight.Messages.Where(m => m.Role == "system")
                .Sum(m => m.Content.Length), Is.EqualTo(6_400));
            Assert.That(wide.Messages.Where(m => m.Role == "system")
                .Select(m => m.Content), Does.Contain(content));
        }
    }

    // Covers RF-008/AC-08: rollback por config restaura composição não-enforced.
    [Test]
    public async Task Pipeline_RollbackDesabilitado_PreservaConteudoCompleto()
    {
        await _config.SetAsync("context_window:fake:1:tokens", 32_000L);
        await _config.SetAsync("prompt_budget:max_share_percent", 5);
        await _config.SetAsync("prompt_budget:enabled", false);
        var content = new string('O', 10_000);
        var contributor = new ConfigurableContributor(
            80, content, eviction: PromptEvictionPolicy.TruncateTail);
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")], Stream: true);

        PromptCompositionDiagnostics? diagnostics = null;
        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(contributor), CancellationToken.None,
            compositionDiagnostics: d => diagnostics = d);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(effective.Messages
                .Where(m => m.Role == "system")
                .Select(m => m.Content), Does.Contain(content));
            Assert.That(diagnostics!.BudgetEnforced, Is.False);
            Assert.That(diagnostics.BudgetStatus, Is.Not.Null);
        }
    }

    // Covers RF-002/AC-09: quando tudo cabe, conteúdo materializado é
    // byte-identical e determinístico em chamadas repetidas.
    [Test]
    public async Task Pipeline_ConteudoCabe_ByteParityEDeterministico()
    {
        var content = "linha 1\n<tag attr=\"ok\">valor</tag>\núltima linha";
        var contributor = new ConfigurableContributor(
            80, content, eviction: PromptEvictionPolicy.TruncateTail);
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")], Stream: true);

        PromptCompositionDiagnostics? firstDiagnostics = null;
        PromptCompositionDiagnostics? secondDiagnostics = null;
        var first = await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(contributor), CancellationToken.None,
            compositionDiagnostics: d => firstDiagnostics = d);
        var second = await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(contributor), CancellationToken.None,
            compositionDiagnostics: d => secondDiagnostics = d);

        await _config.SetAsync("prompt_budget:enabled", false);
        var rollback = await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(contributor), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Messages.Where(m => m.Role == "system")
                .Select(m => m.Content), Does.Contain(content));
            Assert.That(first.Messages.Select(m => $"{m.Role}:{m.Content}").ToArray(),
                Is.EqualTo(second.Messages.Select(m => $"{m.Role}:{m.Content}").ToArray()));
            Assert.That(first.Messages.Select(m => $"{m.Role}:{m.Content}").ToArray(),
                Is.EqualTo(rollback.Messages.Select(m => $"{m.Role}:{m.Content}").ToArray()));
            Assert.That(firstDiagnostics!.StablePrefixHash,
                Is.EqualTo(secondDiagnostics!.StablePrefixHash));
            Assert.That(firstDiagnostics.DynamicSuffixHash,
                Is.EqualTo(secondDiagnostics.DynamicSuffixHash));
            Assert.That(firstDiagnostics.Sections.Select(s => s.Decision).ToArray(),
                Is.EqualTo(secondDiagnostics.Sections.Select(s => s.Decision).ToArray()));
        }
    }

    // Covers RF-007/AC-10: contributor dinâmico de baixa prioridade adicionado
    // depois não altera ordem/hash do prefixo estável existente.
    [Test]
    public async Task Pipeline_DynamicBaixaPrioridadeAdicionado_StablePrefixHashInalterado()
    {
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")], Stream: true);
        var staticContributor = new ConfigurableContributor(
            1, "STATIC", PromptPriority.SafetyInvariant,
            PromptEvictionPolicy.NeverEvict, mandatory: true,
            tier: PromptCacheTier.Static);

        PromptCompositionDiagnostics? before = null;
        PromptCompositionDiagnostics? after = null;
        await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(staticContributor), CancellationToken.None,
            compositionDiagnostics: d => before = d);
        await ChatPipeline.EnrichRequestAsync(
            request, Usuario,
            Deps(staticContributor,
                new ConfigurableContributor(99, "NEW-OPTIONAL",
                    tier: PromptCacheTier.Dynamic)),
            CancellationToken.None, compositionDiagnostics: d => after = d);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(after!.StablePrefixHash, Is.EqualTo(before!.StablePrefixHash));
            Assert.That(after.Sections.First(s => s.CacheTier == PromptCacheTier.Static)
                .ContentHash,
                Is.EqualTo(before.Sections.First(
                    s => s.CacheTier == PromptCacheTier.Static).ContentHash));
        }
    }

    // Covers SPEC-20261226-dynamic-context-exact-dedupe RF-002/AC-07/AC-08:
    // composição enforced materializa só o survivor e registra metadata sem conteúdo.
    [Test]
    public async Task Pipeline_DuplicataDinamicaExata_MaterializaSomenteSurvivor()
    {
        const string duplicate = "duplicate canonical memory";
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")]);
        PromptCompositionDiagnostics? diagnostics = null;

        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario,
            Deps(
                new ConfigurableContributor(10, duplicate,
                    PromptPriority.Orientation, tier: PromptCacheTier.Dynamic),
                new ConfigurableContributor(20, duplicate,
                    PromptPriority.UserInstruction, tier: PromptCacheTier.Dynamic),
                new ConfigurableContributor(30, "UNIQUE-FOLLOWING-CONTEXT",
                    tier: PromptCacheTier.Dynamic)),
            CancellationToken.None,
            compositionDiagnostics: d => diagnostics = d);

        var system = effective.Messages.Single(m => m.Role == "system").Content;
        var loser = diagnostics!.Sections.Single(s => s.ContributorId == "test-10");
        var survivor = diagnostics.Sections.Single(s => s.ContributorId == "test-20");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(system.Split(duplicate).Length - 1,
                Is.EqualTo(1));
            Assert.That(system, Does.Contain("UNIQUE-FOLLOWING-CONTEXT"));
            Assert.That(system.IndexOf(duplicate, StringComparison.Ordinal),
                Is.LessThan(system.IndexOf("UNIQUE-FOLLOWING-CONTEXT", StringComparison.Ordinal)));
            Assert.That(survivor.Decision, Is.EqualTo(PromptAllocationDecision.Included));
            Assert.That(loser.Decision, Is.EqualTo(PromptAllocationDecision.Omitted));
            Assert.That(loser.Reason, Is.EqualTo(PromptAllocationReason.DuplicateContext));
            Assert.That(System.Text.Json.JsonSerializer.Serialize(diagnostics.Sections),
                Does.Not.Contain(duplicate).And.Not.Contain("UNIQUE-FOLLOWING-CONTEXT"));
        }
    }

    // Covers RF-005 edge: metadata inválida de contributor mantém fallback
    // shadow-unavailable sem derrubar a composição.
    [Test]
    public async Task Pipeline_MetadataInvalida_ComposicaoNaoQuebra()
    {
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")]);

        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario, Deps(new InvalidMetadataContributor()), CancellationToken.None);

        Assert.That(effective.Messages
            .Where(m => m.Role == "system")
            .Select(m => m.Content), Does.Contain("INVALID-CONTENT"));
    }

    // Covers RF-005 edge: contributor que lança na contribuição é omitido
    // sem derrubar a composição nem os demais contributors.
    [Test]
    public async Task Pipeline_ContributorLancaExcecao_SecaoOmitidaSemQuebrarComposicao()
    {
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")]);

        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario,
            Deps(
                new ThrowingContributeContributor(1),
                new ConfigurableContributor(2, "SURVIVING-CONTENT")),
            CancellationToken.None);

        var systemContents = effective.Messages
            .Where(m => m.Role == "system")
            .Select(m => m.Content)
            .ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(systemContents, Does.Contain("SURVIVING-CONTENT"));
            Assert.That(systemContents.Any(c => c.Contains("throwing-contribute")),
                Is.False);
        }
    }

    // Covers RF-005 edge: mandatory em fit exato é incluída; opcionais ficam
    // sem budget e não causam falso overflow por separadores.
    [Test]
    public async Task Pipeline_MandatoryFitExato_IncluiMandatorySemFalsoOverflow()
    {
        await _config.SetAsync("context_window:fake:1:tokens", 32_000L);
        await _config.SetAsync("prompt_budget:max_share_percent", 5);
        var mandatory = new string('M', 6_400);
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")]);

        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario,
            Deps(
                new ConfigurableContributor(1, mandatory,
                    PromptPriority.SafetyInvariant,
                    PromptEvictionPolicy.NeverEvict, mandatory: true),
                new ConfigurableContributor(2, new string('O', 100))),
            CancellationToken.None);

        Assert.That(effective.Messages
            .Where(m => m.Role == "system")
            .Select(m => m.Content), Does.Contain(mandatory));
    }

    // Covers RF-006/AC-05: conteúdo mandatório acima do budget falha fechado
    // com erro tipado estrutural.
    [Test]
    public async Task Pipeline_MandatoryOverflow_FalhaFechadoComErroTipado()
    {
        await _config.SetAsync("context_window:fake:1:tokens", 32_000L);
        await _config.SetAsync("prompt_budget:max_share_percent", 5);
        var contributor = new ConfigurableContributor(
            5, new string('M', 10_000),
            priority: PromptPriority.SafetyInvariant,
            eviction: PromptEvictionPolicy.NeverEvict,
            mandatory: true);
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")], Stream: true);

        var ex = await Assert.ThrowsAsync<PromptBudgetException>(() =>
            ChatPipeline.EnrichRequestAsync(request, Usuario, Deps(contributor), CancellationToken.None));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.Code, Is.EqualTo("prompt_budget_mandatory_overflow"));
            Assert.That(ex.MandatorySections, Is.GreaterThanOrEqualTo(1));
            Assert.That(ex.Message, Does.Not.Contain("MMMM"));
        }
    }

    [Test]
    public void OverflowException_MetadataNaoVazaConteudo()
    {
        var secretLike = "SENSITIVE-MANDATORY-BODY";
        var section = Section(secretLike, PromptEvictionPolicy.NeverEvict);
        var result = PromptBudgeter.Allocate([section], 10);
        var ex = new PromptBudgetException(result);
        var serialized = System.Text.Json.JsonSerializer.Serialize(new
        {
            ex.Message,
            ex.Code,
            Status = ex.Status.ToString(),
            ex.BudgetChars,
            ex.OriginalChars,
            ex.MandatorySections,
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(serialized, Does.Not.Contain(secretLike));
            Assert.That(ex.Code, Is.EqualTo("prompt_budget_mandatory_overflow"));
            Assert.That(ex.MandatorySections, Is.EqualTo(1));
        }
    }

    private static readonly User Usuario = new() { Id = "u1", Name = "U", Email = "u@x" };

    // Covers fallback throw: catálogo degradável que falha não derruba o
    // enrich nem altera o corpo — o fallback é omitido (caminho do catch
    // de CatalogFallbacksAsync, com logger não-nulo para cobertura).
    [Test]
    public async Task Pipeline_CatalogoFallbackFalha_EnrichSobrevive()
    {
        await _config.SetAsync("context_window:fake:1:tokens", 32_000L);
        await _config.SetAsync("prompt_budget:max_share_percent", 5);
        var request = new ChatCompletionRequest(
            "fake:1", [new ChatCompletionMessage("user", "oi")]);
        var logger = new ListLogger();

        var effective = await ChatPipeline.EnrichRequestAsync(
            request, Usuario,
            Deps(
                new ConfigurableContributor(0, new string('M', 6_200),
                    PromptPriority.SafetyInvariant,
                    PromptEvictionPolicy.NeverEvict, mandatory: true),
                new ThrowingCatalogContributor(1, new string('F', 1_000))),
            CancellationToken.None, log: logger);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(effective.Messages.Any(m => m.Role == "system"), Is.True,
                "system prompt deve materializar mesmo com fallback quebrado");
            Assert.That(logger.Messages.Any(m =>
                m.Contains("catalog fallback falhou", StringComparison.Ordinal)), Is.True,
                "catch do catalog fallback não logou: " + string.Join(" | ", logger.Messages));
        }
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    private ChatPipeline.EnrichDeps Deps(params ISystemPromptContributor[] contributors) =>
        new(_db, _config, null!, null!, null!, contributors);

    private sealed class StubEnv(string contentRoot) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class InvalidMetadataContributor : ISystemPromptContributor
    {
        public int Order => 0;
        public string ContributorId => "invalid-metadata";
        public int MinChars => 10;
        public int MaxChars => 1;
        public Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx) =>
            Task.FromResult<IReadOnlyList<string>>(["INVALID-CONTENT"]);
    }

    private sealed class ThrowingContributeContributor(int order) : ISystemPromptContributor
    {
        public int Order => order;
        public string ContributorId => $"throwing-contribute-{order}";
        public Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx) =>
            throw new InvalidOperationException("contribute boom");
    }

    private sealed class ThrowingCatalogContributor(int order, string content)
        : ISystemPromptCatalogFallbackContributor
    {
        public int Order => order;
        public string ContributorId => $"throwing-{order}";
        public PromptPriority Priority => PromptPriority.OptionalHeuristics;
        public PromptEvictionPolicy Eviction => PromptEvictionPolicy.DegradeToCatalogOnly;
        public bool Mandatory => false;
        public PromptCacheTier CacheTier => PromptCacheTier.Static;
        public Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx) =>
            Task.FromResult<IReadOnlyList<string>>([content]);
        public Task<IReadOnlyList<string?>> ContributeCatalogAsync(PromptContext ctx) =>
            throw new InvalidOperationException("catalog boom");
    }

    private sealed class ConfigurableContributor(
        int order,
        string content,
        PromptPriority priority = PromptPriority.OptionalHeuristics,
        PromptEvictionPolicy eviction = PromptEvictionPolicy.OmitWholeSection,
        bool mandatory = false,
        PromptCacheTier tier = PromptCacheTier.Static,
        IReadOnlyList<string?>? catalog = null) : ISystemPromptCatalogFallbackContributor
    {
        public int Order => order;
        public string ContributorId => $"test-{order}";
        public PromptPriority Priority => priority;
        public PromptEvictionPolicy Eviction => eviction;
        public bool Mandatory => mandatory;
        public PromptCacheTier CacheTier => tier;
        public Task<IReadOnlyList<string>> ContributeAsync(PromptContext ctx) =>
            Task.FromResult<IReadOnlyList<string>>([content]);
        public Task<IReadOnlyList<string?>> ContributeCatalogAsync(PromptContext ctx) =>
            Task.FromResult(catalog ?? [null]);
    }

    private static PromptBudgetSection Section(
        string content, PromptEvictionPolicy eviction, string? catalog = null) =>
        new("test-contributor", 1, 0,
            PromptPriority.OptionalHeuristics, PromptTrustLevel.System,
            PromptCacheTier.Static, 0, int.MaxValue,
            eviction, false, content, catalog);

    private static PromptSectionAllocation Allocation(
        PromptBudgetSection section, PromptAllocationDecision decision, int allocated) =>
        new(section.ContributorId, section.Order, section.SectionIndex,
            section.Priority, section.Trust, section.CacheTier,
            decision, PromptAllocationReason.BudgetExhausted,
            section.Content.Length, allocated, "hash");
}
