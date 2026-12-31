using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>Seleção segura de inline findings contra o diff do PR (SPEC-20261222-pr-review-inline-comments).</summary>
[TestFixture]
public class PrReviewInlineCommentServiceTests
{
    private const string Patch = """
        @@ -9,4 +9,5 @@
         context nine
         context ten
        -old eleven
        +new eleven
        +added twelve
        \ No newline at end of file
         context thirteen
        """;

    /// <summary>Covers RF-003: RIGHT/LEFT/context válidos no diff viram comentários selecionados.</summary>
    [Test]
    public void Select_FindingsValidos_ValidaLinhasRightLeftEContexto()
    {
        var files = Files(("src/A.cs", Patch));
        PrReviewInlineCandidate[] candidates =
        [
            Candidate(line: 11, side: "RIGHT", fingerprint: "fp-right-1"),
            Candidate(line: 11, side: "LEFT", fingerprint: "fp-left-11"),
            Candidate(line: 10, side: "RIGHT", confidence: "high", severity: "medium",
                fingerprint: "fp-context"),
        ];

        var selected = PrReviewInlineCommentService.Select(candidates, files, "hook-1");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(selected.Comments.Select(c => c.Fingerprint[..^13]),
                Is.EqualTo(["fp-left-11", "fp-right-1", "fp-context"]));
            Assert.That(selected.EligibleCount, Is.EqualTo(3));
            Assert.That(selected.InvalidCount, Is.Zero);
            Assert.That(selected.InvalidPositionCount, Is.Zero);
            Assert.That(selected.OmittedCount, Is.Zero);
        }
    }

    /// <summary>Covers RF-003: path ausente, linha fora do hunk e patch binário/ausente não são publicados.</summary>
    [Test]
    public void Select_PosicoesInvalidasFicamForaDoReview()
    {
        var files = Files(("src/A.cs", Patch), ("src/Binary.cs", null));
        PrReviewInlineCandidate[] candidates =
        [
            Candidate(path: "src/A.cs", line: 99, fingerprint: "fp-outside"),
            Candidate(path: "src/Missing.cs", line: 11, fingerprint: "fp-missing"),
            Candidate(path: "src/Binary.cs", line: 1, fingerprint: "fp-binaryy"),
            Candidate(path: "src/A.cs", line: 10, side: "LEFT", fingerprint: "fp-ctx-left"),
        ];

        var selected = PrReviewInlineCommentService.Select(candidates, files, "hook-1");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(selected.Comments, Is.Empty);
            Assert.That(selected.EligibleCount, Is.EqualTo(4));
            Assert.That(selected.InvalidPositionCount, Is.EqualTo(4));
        }
    }

    /// <summary>Covers RF-003 edge: hunk truncado/incompleto não comprova posição comentável.</summary>
    [Test]
    public void Select_HunkTruncado_NaoPublicaPosicaoParcial()
    {
        const string truncatedPatch = """
            @@ -9,5 +9,6 @@
             context nine
             context ten
            -old eleven
            """;
        var files = Files(("src/A.cs", truncatedPatch));

        var selected = PrReviewInlineCommentService.Select(
            [Candidate(line: 11, side: "LEFT", fingerprint: "fp-truncated")],
            files, "hook-1");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(selected.Comments, Is.Empty);
            Assert.That(selected.InvalidPositionCount, Is.EqualTo(1));
        }
    }

    /// <summary>Covers RF-002/004: somente high/medium com confidence high, side válido e fingerprint estável são elegíveis.</summary>
    [Test]
    public void Select_ElegibilidadeInvalida_EhDescartadaComContagem()
    {
        var files = Files(("src/A.cs", Patch));
        PrReviewInlineCandidate[] candidates =
        [
            Candidate(severity: "blocker", fingerprint: "fp-blocker"),
            Candidate(severity: "low", fingerprint: "fp-lowwwww"),
            Candidate(confidence: "medium", fingerprint: "fp-confmed"),
            Candidate(side: "BOTH", fingerprint: "fp-sidebad"),
            Candidate(fingerprint: "short"),
            Candidate(fingerprint: "fp bad space"),
            Candidate(fingerprint: "FP-UPPER"),
        ];

        var selected = PrReviewInlineCommentService.Select(candidates, files, "hook-1");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(selected.Comments, Is.Empty);
            Assert.That(selected.InvalidCount, Is.EqualTo(7));
            Assert.That(selected.EligibleCount, Is.Zero);
        }
    }

    /// <summary>Covers RF-004: caps por arquivo e por review são determinísticos.</summary>
    [Test]
    public void Select_CapsPorArquivoEReview_SaoAplicadosEmOrdemDeterministica()
    {
        var manyLines = "@@ -0,0 +1,20 @@\n"
            + string.Join("\n", Enumerable.Range(1, 20).Select(i => $"+line{i}"));
        var files = Files(("src/A.cs", manyLines));
        var candidates = Enumerable.Range(1, 5)
            .Select(i => Candidate(line: i, fingerprint: $"fp-file-{i:D2}"))
            .ToArray();

        var fileCap = PrReviewInlineCommentService.Select(candidates, files, "hook-1");

        var manyFiles = Files(Enumerable.Range(1, 30)
            .Select(i => ((string Path, string? Patch))($"src/F{i}.cs", "@@ -0,0 +1,1 @@\n+line"))
            .ToArray());
        var reviewCandidates = Enumerable.Range(1, 30)
            .Select(i => Candidate(path: $"src/F{i}.cs", line: 1, fingerprint: $"fp-review-{i:D2}"))
            .ToArray();
        var reviewCap = PrReviewInlineCommentService.Select(reviewCandidates, manyFiles, "hook-1");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fileCap.Comments, Has.Count.EqualTo(3));
            Assert.That(fileCap.OmittedCount, Is.EqualTo(2));
            Assert.That(reviewCap.Comments, Has.Count.EqualTo(10));
            Assert.That(reviewCap.OmittedCount, Is.EqualTo(20));
        }
    }

    /// <summary>Covers RF-007: body é sanitizado, escapado, truncado e carrega fingerprint estável.</summary>
    [Test]
    public void Select_BodyMaliciosoOuEnorme_EhSanitizadoComFingerprint()
    {
        var token = "ghp_" + new string('a', 36);
        var files = Files(("src/A.cs", Patch));
        var candidate = Candidate(
            title: "<script>alert(1)</script> [x](https://evil.example)",
            evidence: token + new string('e', 3000),
            impact: "impact",
            recommendation: "recommendation",
            fingerprint: "fp-sanitize",
            body: token + " metadata: https://169.254.169.254/latest " + new string('e', 3000));

        var selected = PrReviewInlineCommentService.Select([candidate], files, "hook-1");
        var body = selected.Comments.Single().Body;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(body, Does.Contain("openwebui-pr-review-inline"));
            Assert.That(body, Does.Contain("fingerprint:fp-sanitize"));
            Assert.That(body, Does.Not.Contain("<script>"));
            Assert.That(body, Does.Not.Contain("https://"));
            Assert.That(body, Does.Not.Contain("169.254.169.254"));
            Assert.That(body, Does.Not.Contain(token));
            Assert.That(body, Does.Contain(SecretScrubber.Redacted));
            Assert.That(body, Does.Contain("URL omitted"));
            Assert.That(body, Has.Length.LessThanOrEqualTo(PrReviewInlineCommentService.MaxBodyChars));
        }
    }

    /// <summary>Covers RF-006: findings duplicados na mesma seleção não viram dois comentários na review.</summary>
    [Test]
    public void Select_FindingsDuplicados_NaoPublicaDuasVezes()
    {
        var files = Files(("src/A.cs", Patch));
        var duplicate = Candidate(fingerprint: "fp-dupe-1");

        var selected = PrReviewInlineCommentService.Select(
            [duplicate, duplicate], files, "hook-1", "owner/repo#7");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(selected.Comments, Has.Count.EqualTo(1));
            Assert.That(selected.EligibleCount, Is.EqualTo(2));
            Assert.That(selected.OmittedCount, Is.EqualTo(1));
        }
    }

    /// <summary>Covers RF-006: fingerprint publicado incorpora escopo repo/PR/path/line/side e finding normalizado.</summary>
    [Test]
    public void Select_FingerprintPublicado_EhCompostoEstavelEEscopado()
    {
        var files = Files(("src/A.cs", Patch));
        var candidate = Candidate(fingerprint: "fp-model-1");

        var first = PrReviewInlineCommentService.Select(
            [candidate], files, "hook-1", "owner/repo#7").Comments.Single();
        var second = PrReviewInlineCommentService.Select(
            [candidate], files, "hook-1", "owner/repo#7").Comments.Single();
        var otherPr = PrReviewInlineCommentService.Select(
            [candidate], files, "hook-1", "owner/repo#8").Comments.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Fingerprint, Is.Not.EqualTo("fp-model-1"));
            Assert.That(first.Fingerprint, Does.StartWith("fp-model-1-"));
            Assert.That(first.Fingerprint, Is.EqualTo(second.Fingerprint));
            Assert.That(first.Fingerprint, Is.Not.EqualTo(otherPr.Fingerprint));
            Assert.That(first.Fingerprint, Has.Length.LessThanOrEqualTo(128));
            Assert.That(first.Body, Does.Contain($"fingerprint:{first.Fingerprint}"));
        }
    }

    /// <summary>Covers RF-004: configuração pode reduzir caps, nunca aumentar acima dos tetos.</summary>
    [Test]
    public void Select_ConfiguracaoDeCap_ReduzEAumentaAteTetoAbsoluto()
    {
        var manyLines = "@@ -0,0 +1,20 @@\n"
            + string.Join("\n", Enumerable.Range(1, 20).Select(i => $"+line{i}"));
        var files = Files(("src/A.cs", manyLines));
        var candidates = Enumerable.Range(1, 12)
            .Select(i => Candidate(line: i, fingerprint: $"fp-cap-{i:D2}"))
            .ToArray();

        var reduced = PrReviewInlineCommentService.Select(
            candidates, files, "hook-1", maxPerReview: 2, maxPerFile: 2);
        var manyFiles = Files(Enumerable.Range(1, 25)
            .Select(i => ((string Path, string? Patch))($"src/C{i}.cs", "@@ -0,0 +1,1 @@\n+line"))
            .ToArray());
        var reviewCandidates = Enumerable.Range(1, 25)
            .Select(i => Candidate(path: $"src/C{i}.cs", line: 1, fingerprint: $"fp-hard-{i:D2}"))
            .ToArray();
        var increased = PrReviewInlineCommentService.Select(
            reviewCandidates, manyFiles, "hook-1", maxPerReview: 99, maxPerFile: 99);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(reduced.Comments, Has.Count.EqualTo(2));
            Assert.That(reduced.OmittedCount, Is.EqualTo(10));
            Assert.That(increased.Comments, Has.Count.EqualTo(PrReviewInlineCommentService.HardMaxPerReview));
            Assert.That(increased.OmittedCount, Is.EqualTo(5));
        }
    }

    /// <summary>Covers RF-003 segurança: paths absolutos/traversal não são elegíveis.</summary>
    [Test]
    public void Select_PathInvalido_NaoPublica()
    {
        var files = Files(("src/A.cs", Patch));
        PrReviewInlineCandidate[] candidates =
        [
            Candidate(path: "../src/A.cs", fingerprint: "fp-traversal"),
            Candidate(path: "/src/A.cs", fingerprint: "fp-absolute"),
            Candidate(path: "src//A.cs", fingerprint: "fp-double-slash"),
        ];

        var selected = PrReviewInlineCommentService.Select(candidates, files, "hook-1");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(selected.Comments, Is.Empty);
            Assert.That(selected.InvalidCount, Is.EqualTo(3));
        }
    }

    private static IReadOnlyList<GitHubPullFile> Files(params (string Path, string? Patch)[] files) =>
        files.Select(f => new GitHubPullFile(f.Path, f.Patch)).ToArray();

    private static PrReviewInlineCandidate Candidate(
        string severity = "high", string path = "src/A.cs", int line = 11,
        string side = "RIGHT", string confidence = "high", string title = "title",
        string evidence = "evidence", string impact = "impact",
        string recommendation = "recommendation", string fingerprint = "fp-default",
        string body = "body") =>
        new(severity, path, line, side, confidence, title,
            evidence, impact, recommendation, fingerprint, body);
}
