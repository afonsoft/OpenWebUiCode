using OpenWebUI.Api.Completions.Contributors;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Services;
using OpenWebUI.Infrastructure.SystemPrompt;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261226-project-instruction-budget-sections: descoberta estruturada
/// de instruções eager do projeto com caps individuais/agregados e ordem
/// determinística.
/// </summary>
[TestFixture]
public class ProjectInstructionBudgetTests
{
    // Covers RF-002/AC-02: ordem documentada e dedupe lógico das fontes eager.
    [Test]
    public void Loader_FontesEager_PreservaOrdemDocumentada()
    {
        var dir = NewWorkdir();
        try
        {
            File.WriteAllText(Path.Join(dir, "CLAUDE.md"), "claude");
            File.WriteAllText(Path.Join(dir, "AGENTS.md"), "agents");
            Write(dir, ".cursor/rules/global.md", "cursor rule");
            Write(dir, ".claude/rules/global.md", "claude rule");
            Write(dir, ".agents/CONTEXT.md", "agents context");
            Write(dir, ".claude/CONTEXT.md", "claude context");
            File.WriteAllText(Path.Join(dir, "README.md"), "readme");

            var entries = SkillDiscoveryService.LoadProjectInstructionFiles(dir);

            Assert.That(entries.Select(e => e.RelativePath), Is.EqualTo(
            [
                "AGENTS.md",
                "CLAUDE.md",
                ".cursor/rules/global.md",
                ".claude/rules/global.md",
                ".agents/CONTEXT.md",
                ".claude/CONTEXT.md",
                "README.md",
            ]));
        }
        finally { Directory.Delete(dir, true); }
    }

    // Covers RF-002/AC-03: cap individual não impede arquivo seguinte pequeno.
    [Test]
    public void Loader_ArquivoAcimaDoCapIndividual_TruncaEPreservaProximo()
    {
        var dir = NewWorkdir();
        try
        {
            File.WriteAllText(Path.Join(dir, "AGENTS.md"),
                new string('A', SkillDiscoveryService.MaxProjectInstructionFileChars + 100));
            File.WriteAllText(Path.Join(dir, "CLAUDE.md"), "claude-small");

            var entries = SkillDiscoveryService.LoadProjectInstructionFiles(dir);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(entries, Has.Count.EqualTo(2));
                Assert.That(entries[0].Content,
                    Has.Length.EqualTo(SkillDiscoveryService.MaxProjectInstructionFileChars));
                Assert.That(entries[0].Truncated, Is.True);
                Assert.That(entries[1].RelativePath, Is.EqualTo("CLAUDE.md"));
                Assert.That(entries[1].Content, Is.EqualTo("claude-small"));
                Assert.That(entries[1].Truncated, Is.False);
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    // Covers RF-002/AC-04: regra com paths: fica fora do carregamento eager.
    [Test]
    public void Loader_RegraPathScoped_NaoEntraEager()
    {
        var dir = NewWorkdir();
        try
        {
            Write(dir, ".cursor/rules/scoped.md",
                "---\npaths:\n  - src/**/*.cs\n---\nscoped");
            Write(dir, ".cursor/rules/global.md", "global");

            var entries = SkillDiscoveryService.LoadProjectInstructionFiles(dir);

            Assert.That(entries.Select(e => e.RelativePath),
                Is.EqualTo([".cursor/rules/global.md"]));
        }
        finally { Directory.Delete(dir, true); }
    }

    // Covers RF-003/AC-05: contributor emite orientação + cada instrução como
    // seção independente, truncável e deterministicamente ordenada.
    [Test]
    public async Task Contributor_ComRepoVinculado_EmiteInstrucoesComoSecoesIndependentes()
    {
        var dir = NewWorkdir();
        try
        {
            await File.WriteAllTextAsync(Path.Join(dir, "AGENTS.md"), "agents-body");
            await File.WriteAllTextAsync(Path.Join(dir, "CLAUDE.md"), "claude-body");
            await File.WriteAllTextAsync(Path.Join(dir, "README.md"), "readme-body");
            var ctx = Ctx(dir);
            var contributor = new RepoBindingContributor();

            var first = await contributor.ContributeAsync(ctx);
            var second = await contributor.ContributeAsync(ctx);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(contributor.Eviction,
                    Is.EqualTo(PromptEvictionPolicy.TruncateTail));
                Assert.That(first, Is.EqualTo(second));
                Assert.That(first, Has.Count.EqualTo(4));
                Assert.That(first[0], Does.Contain("Repositório vinculado ao workspace"));
                Assert.That(first[1], Does.Contain("<project_instructions source=\"AGENTS.md\">"));
                Assert.That(first[1], Does.Contain("agents-body"));
                Assert.That(first[2], Does.Contain("<project_instructions source=\"CLAUDE.md\">"));
                Assert.That(first[3], Does.Contain("<project_instructions source=\"README.md\">"));
                Assert.That(first.Count(section =>
                    section.Contains("<project_instructions", StringComparison.Ordinal)),
                    Is.EqualTo(3));
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    // Covers RF-002 edge: arquivo exatamente no cap individual não é marcado.
    [Test]
    public void Loader_ArquivoExatamenteNoCapIndividual_NaoMarcaTruncado()
    {
        var dir = NewWorkdir();
        try
        {
            File.WriteAllText(Path.Join(dir, "AGENTS.md"),
                new string('A', SkillDiscoveryService.MaxProjectInstructionFileChars));

            var entry = SkillDiscoveryService.LoadProjectInstructionFiles(dir).Single();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(entry.Content, Has.Length.EqualTo(
                    SkillDiscoveryService.MaxProjectInstructionFileChars));
                Assert.That(entry.Truncated, Is.False);
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    // Covers RF-003 edge: contributor preserva o marcador estrutural de arquivo
    // já truncado pelo loader sem copiar metadata extra.
    [Test]
    public async Task Contributor_ArquivoTruncado_PreservaMarcador()
    {
        var dir = NewWorkdir();
        try
        {
            await File.WriteAllTextAsync(Path.Join(dir, "AGENTS.md"),
                new string('A', SkillDiscoveryService.MaxProjectInstructionFileChars + 10));

            var sections = await new RepoBindingContributor().ContributeAsync(Ctx(dir));

            Assert.That(sections[1], Does.Contain("[…truncated]"));
        }
        finally { Directory.Delete(dir, true); }
    }

    // Covers RF-002 edge: arquivo vazio/ausente não quebra nem gera entrada.
    [Test]
    public void Loader_ArquivoVazioOuAusente_OmiteSemExcecao()
    {
        var dir = NewWorkdir();
        try
        {
            File.WriteAllText(Path.Join(dir, "AGENTS.md"), string.Empty);
            File.WriteAllText(Path.Join(dir, "CLAUDE.md"), "   \n  ");

            var entries = SkillDiscoveryService.LoadProjectInstructionFiles(dir);

            Assert.That(entries, Is.Empty);
        }
        finally { Directory.Delete(dir, true); }
    }

    // Covers RF-002 edge: cap agregado omite arquivos finais deterministicamente.
    [Test]
    public void Loader_CapAgregadoExcedido_OmiteCaudaDeterministicamente()
    {
        var dir = NewWorkdir();
        try
        {
            File.WriteAllText(Path.Join(dir, "AGENTS.md"), new string('A', 10_000));
            File.WriteAllText(Path.Join(dir, "CLAUDE.md"), new string('C', 10_000));
            Write(dir, ".cursor/rules/a.md", new string('R', 10_000));
            Write(dir, ".claude/rules/b.md", new string('B', 10_000));
            Write(dir, ".agents/CONTEXT.md", new string('H', 10_000));
            File.WriteAllText(Path.Join(dir, "README.md"), "readme-tail");

            var entries = SkillDiscoveryService.LoadProjectInstructionFiles(dir);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(entries.Select(e => e.RelativePath), Does.Contain("AGENTS.md"));
                Assert.That(entries.Select(e => e.RelativePath), Does.Not.Contain("README.md"));
            }
        }
        finally { Directory.Delete(dir, true); }
    }

    private static PromptContext Ctx(string workdir) =>
        new()
        {
            Request = new ChatCompletionRequest(
                "fake:1", [new ChatCompletionMessage("user", "oi")]),
            User = new User { Id = "u1", Name = "U", Email = "u@x" },
            LastUserText = "oi",
            Model = "fake:1",
            Ct = CancellationToken.None,
            BindingFactory = _ => Task.FromResult<WorkspaceRepoBinding?>(
                new WorkspaceRepoBinding("a/b", "main", string.Empty)),
            WorkdirFactory = _ => Task.FromResult(workdir),
        };

    private static void Write(string root, string relative, string content)
    {
        var full = Path.Join(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private static string NewWorkdir()
    {
        var dir = Path.Join(Path.GetTempPath(), $"project-instructions-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }
}
