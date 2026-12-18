using System.Text.Json;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261218-fewer-permission-prompts RF-002/RF-003: análise
/// determinística e conservadora das decisões manuais de aprovação.
/// </summary>
[TestFixture]
public sealed class PermissionPromptSuggestionTests
{
    private static string Payload(
        string tool, string argPattern, string action, string resource,
        bool approved = true, string workdir = "/repo") =>
        JsonSerializer.Serialize(new
        {
            callId = "call-1",
            tool,
            argPattern,
            approved,
            remember = false,
            rememberPersist = false,
            workdir,
            action,
            resource,
        });

    private static PermissionPromptDecisionEvent Event(
        string payload, long createdAt = 1_000) => new(payload, createdAt);

    private static List<PermissionPromptDecisionEvent> ThreeEligible(
        string tool = "file_write", string pattern = "write:src/**",
        string action = "edit", string resource = "file_write:write:src/**") =>
    [
        Event(Payload(tool, pattern, action, resource, workdir: "/repo"), 1_000),
        Event(Payload(tool, pattern, action, resource, workdir: "/repo"), 2_000),
        Event(Payload(tool, pattern, action, resource, workdir: "/other"), 3_000),
    ];

    [Test]
    public void Analyze_TresAprovacoesElegiveis_SugereRegraComEvidencia()
    {
        var result = PermissionPromptSuggestionAnalyzer.Analyze(
            ThreeEligible(), [], [], limit: 10);

        Assert.That(result, Has.Count.EqualTo(1));
        var suggestion = result[0];
        Assert.Multiple(() =>
        {
            Assert.That(suggestion!.Action, Is.EqualTo("edit"));
            Assert.That(suggestion.Resource, Is.EqualTo("file_write:write:src/**"));
            Assert.That(suggestion.Effect, Is.EqualTo("allow"));
            Assert.That(suggestion.Tool, Is.EqualTo("file_write"));
            Assert.That(suggestion.ArgPattern, Is.EqualTo("write:src/**"));
            Assert.That(suggestion.ApprovalCount, Is.EqualTo(3));
            Assert.That(suggestion.DistinctWorkdirs, Is.EqualTo(2));
            Assert.That(suggestion.FirstSeenAt, Is.EqualTo(1_000));
            Assert.That(suggestion.LastSeenAt, Is.EqualTo(3_000));
        });
    }

    [Test]
    public void Analyze_MenosDeTresAprovacoes_NaoSugere()
    {
        var result = PermissionPromptSuggestionAnalyzer.Analyze(
            ThreeEligible().Take(2).ToList(), [], [], limit: 10);

        Assert.That(result, Is.Empty);
    }

    [TestCase("shell_exec", "exec:git", "shell", "shell_exec:exec:git")]
    [TestCase("code_interpreter", "exec:python", "shell", "code_interpreter:exec:python")]
    [TestCase("file_write", "*", "edit", "file_write:*")]
    [TestCase("file_write", "write:./**", "edit", "file_write:write:./**")]
    [TestCase("file_write", "write:../segredo/**", "edit", "file_write:write:../segredo/**")]
    [TestCase("file_write", "write:C:/Users/afonso/**", "edit", "file_write:write:C:/Users/afonso/**")]
    [TestCase("file_write", "write:src/*conf/**", "edit", "file_write:write:src/*conf/**")]
    [TestCase("file_write", "write:src/{a,b}/**", "edit", "file_write:write:src/{a,b}/**")]
    [TestCase("file_write", "write:src/?conf/**", "edit", "file_write:write:src/?conf/**")]
    [TestCase("file_write", "write:src//conf/**", "edit", "file_write:write:src//conf/**")]
    [TestCase("ask_user", "*", "question", "ask_user:*")]
    [TestCase("delegate_task", "agent:bad:name", "subagent", "delegate_task:agent:bad:name")]
    [TestCase("fetch_url", "fetch:ftp://example.com/**", "webfetch", "fetch_url:fetch:ftp://example.com/**")]
    [TestCase("fetch_url", "fetch:https://example.com/path/**", "webfetch", "fetch_url:fetch:https://example.com/path/**")]
    [TestCase("fetch_url", "fetch:https://example.com/?a=1/**", "webfetch", "fetch_url:fetch:https://example.com/?a=1/**")]
    public void Analyze_EscopoInelegivel_NuncaSugere(
        string tool, string pattern, string action, string resource)
    {
        var result = PermissionPromptSuggestionAnalyzer.Analyze(
            ThreeEligible(tool, pattern, action, resource), [], [], limit: 10);

        Assert.That(result, Is.Empty);
    }

    [Test]
    public void Analyze_RegraAllowOuDenyExistente_OmiteSugestao()
    {
        foreach (var effect in new[] { "allow", "deny" })
        {
            var rules = new List<UserPermissionRule>
            {
                new()
                {
                    UserId = "u1",
                    Action = "edit",
                    Resource = "file_write:write:src/**",
                    Effect = effect,
                },
            };

            var result = PermissionPromptSuggestionAnalyzer.Analyze(
                ThreeEligible(), rules, [], limit: 10);

            Assert.That(result, Is.Empty, effect);
        }
    }

    [Test]
    public void Analyze_SavedApprovalEquivalente_OmiteSugestao()
    {
        var saved = new List<SavedApproval>
        {
            new()
            {
                UserId = "u1",
                Workdir = "/repo",
                Tool = "file_write",
                ArgPattern = "write:src/**",
                Decision = "allow",
            },
        };

        var result = PermissionPromptSuggestionAnalyzer.Analyze(
            ThreeEligible(), [], saved, limit: 10);

        Assert.That(result, Is.Empty);
    }

    [Test]
    public void Analyze_RegraOuSavedComPrefixoBuiltin_TambemOmiteSugestao()
    {
        var rules = new List<UserPermissionRule>
        {
            new()
            {
                UserId = "u1", Action = "edit",
                Resource = "builtin:file_write:write:src/**", Effect = "allow",
            },
        };
        var saved = new List<SavedApproval>
        {
            new()
            {
                UserId = "u1", Workdir = "/repo", Tool = "builtin:file_write",
                ArgPattern = "write:src/**", Decision = "allow",
            },
        };

        Assert.Multiple(() =>
        {
            Assert.That(PermissionPromptSuggestionAnalyzer.Analyze(
                ThreeEligible(), rules, [], limit: 10), Is.Empty);
            Assert.That(PermissionPromptSuggestionAnalyzer.Analyze(
                ThreeEligible(), [], saved, limit: 10), Is.Empty);
        });
    }

    [Test]
    public void Analyze_RegraOuSavedSomenteHost_OmiteFetchComPorta()
    {
        var events = ThreeEligible("fetch_url", "fetch:https://example.com:8443/**",
            "webfetch", "fetch_url:fetch:https://example.com:8443/**");
        var rules = new List<UserPermissionRule>
        {
            new()
            {
                UserId = "u1", Action = "webfetch",
                Resource = "fetch_url:fetch:https://example.com/**", Effect = "allow",
            },
        };
        var saved = new List<SavedApproval>
        {
            new()
            {
                UserId = "u1", Workdir = "/repo", Tool = "fetch_url",
                ArgPattern = "fetch:https://example.com/**", Decision = "allow",
            },
        };

        Assert.Multiple(() =>
        {
            Assert.That(PermissionPromptSuggestionAnalyzer.Analyze(
                events, rules, [], limit: 10), Is.Empty);
            Assert.That(PermissionPromptSuggestionAnalyzer.Analyze(
                events, [], saved, limit: 10), Is.Empty);
        });
    }

    [Test]
    public void Analyze_RegraOuSavedComPontoInicial_OmiteFormaNormalizada()
    {
        var rules = new List<UserPermissionRule>
        {
            new()
            {
                UserId = "u1", Action = "edit",
                Resource = "file_write:write:./src/**", Effect = "allow",
            },
        };
        var saved = new List<SavedApproval>
        {
            new()
            {
                UserId = "u1", Workdir = "/repo", Tool = "file_write",
                ArgPattern = "write:./src/**", Decision = "allow",
            },
        };

        Assert.Multiple(() =>
        {
            Assert.That(PermissionPromptSuggestionAnalyzer.Analyze(
                ThreeEligible(), rules, [], limit: 10), Is.Empty);
            Assert.That(PermissionPromptSuggestionAnalyzer.Analyze(
                ThreeEligible(), [], saved, limit: 10), Is.Empty);
        });
    }

    [Test]
    public void Analyze_EventoMalformedOuNegado_EIgnorado()
    {
        var events = ThreeEligible();
        events[0] = Event("not-json", 1_000);
        events[1] = Event(Payload("file_write", "write:src/**",
            "edit", "file_write:write:src/**", approved: false), 2_000);

        var result = PermissionPromptSuggestionAnalyzer.Analyze(
            events, [], [], limit: 10);

        Assert.That(result, Is.Empty);
    }

    [Test]
    public void Analyze_FormasElegiveis_IncluemFetchHostEDelegacao()
    {
        var events = new List<PermissionPromptDecisionEvent>();
        events.AddRange(ThreeEligible("fetch_url", "fetch:https://example.com/**",
            "webfetch", "fetch_url:fetch:https://example.com/**"));
        events.AddRange(ThreeEligible("fetch_url", "fetch:https://example.com:8443/**",
            "webfetch", "fetch_url:fetch:https://example.com:8443/**"));
        events.AddRange(ThreeEligible("delegate_task", "agent:reviewer",
            "subagent", "delegate_task:agent:reviewer"));

        var result = PermissionPromptSuggestionAnalyzer.Analyze(
            events, [], [], limit: 10);

        Assert.That(result.Select(s => s.Resource), Is.EquivalentTo(
            new[]
            {
                "fetch_url:fetch:https://example.com/**",
                "fetch_url:fetch:https://example.com:8443/**",
                "delegate_task:agent:reviewer",
            }));
    }

    [Test]
    public void Analyze_EmpateOrdenaPorUltimaOcorrenciaERespeitaLimite()
    {
        var events = new List<PermissionPromptDecisionEvent>();
        events.AddRange(ThreeEligible("file_write", "write:src/**",
            "edit", "file_write:write:src/**"));
        events.AddRange(ThreeEligible("delegate_task", "agent:reviewer",
            "subagent", "delegate_task:agent:reviewer"));
        // Empata a contagem, mas deixa delegate_task mais recente.
        events = events.Select((e, i) => i < 3
            ? e with { CreatedAt = 1_000 + i }
            : e with { CreatedAt = 2_000 + i }).ToList();

        var result = PermissionPromptSuggestionAnalyzer.Analyze(
            events, [], [], limit: 1);

        Assert.That(result, Has.Count.EqualTo(1));
        Assert.That(result[0].Resource, Is.EqualTo("delegate_task:agent:reviewer"));
    }

    [Test]
    public void Analyze_MetadataInconsistente_NuncaSugere()
    {
        var actionMismatch = ThreeEligible(action: "read");
        var resourceMismatch = ThreeEligible(resource: "file_write:write:other/**");

        Assert.Multiple(() =>
        {
            Assert.That(PermissionPromptSuggestionAnalyzer.Analyze(
                actionMismatch, [], [], limit: 10), Is.Empty);
            Assert.That(PermissionPromptSuggestionAnalyzer.Analyze(
                resourceMismatch, [], [], limit: 10), Is.Empty);
        });
    }
}
