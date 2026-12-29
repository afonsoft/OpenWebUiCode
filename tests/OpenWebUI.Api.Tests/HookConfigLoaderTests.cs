using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using OpenWebUI.Infrastructure.ChatTools;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Cobertura de <see cref="HookConfigLoader"/>: multi-fonte (nativo,
/// hooks.v1, config.json, settings claude, home do usuário), JSON inválido
/// como warning não fatal, unwrap de {"hooks":{}}, evento desconhecido,
/// grupo vs hook direto, matcher regex inválido e clamp de timeout.
/// </summary>
[TestFixture]
public sealed class HookConfigLoaderTests
{
    private string _dir = null!;
    private string _home = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Join(Path.GetTempPath(), $"hooks-{Guid.NewGuid():N}");
        _home = Path.Join(Path.GetTempPath(), $"hooks-home-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        Directory.CreateDirectory(_home);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
        try { Directory.Delete(_home, recursive: true); } catch (IOException) { }
    }

    private string WriteFile(string root, string rel, string content)
    {
        var full = Path.Join(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    private static string HookJson(string eventName = "PreToolUse", string inner = """{"command":"echo hi"}""") =>
        $$"""{"{{eventName}}":[{"matcher":"exec","hooks":[{{inner}}]}]}""";

    [Test]
    public void WorkdirNulo_CarregaSoDoHome()
    {
        WriteFile(_home, ".config/openwebui/hooks.json", HookJson());
        var hooks = HookConfigLoader.Load(null, NullLogger.Instance, _home);
        Assert.That(hooks, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(hooks[0].Event, Is.EqualTo("PreToolUse"));
            Assert.That(hooks[0].Command, Is.EqualTo("echo hi"));
        }
    }

    [Test]
    public void HomeVazio_NaoCarregaUserHooks()
    {
        // home = "" pula o arquivo do usuário; workdir sem hooks → vazio.
        var hooks = HookConfigLoader.Load(_dir, NullLogger.Instance, "");
        Assert.That(hooks, Is.Empty);
    }

    [Test]
    public void JsonInvalidoEmHooksFile_WarningNaoFatal()
    {
        WriteFile(_dir, ".openwebui/hooks.json", "{ isto não é json ");
        Assert.DoesNotThrow(() =>
        {
            var hooks = HookConfigLoader.Load(_dir, NullLogger.Instance, _home);
            Assert.That(hooks, Is.Empty);
        });
    }

    [Test]
    public void JsonInvalidoEmSettingsKey_WarningNaoFatal()
    {
        WriteFile(_dir, ".claude/settings.json", "não é json {{{");
        Assert.DoesNotThrow(() =>
        {
            var hooks = HookConfigLoader.Load(_dir, NullLogger.Instance, _home);
            Assert.That(hooks, Is.Empty);
        });
    }

    [Test]
    public void HooksAninhadosEmChaveRaiz_Unwrap()
    {
        // Compat: {"hooks": {...}} como objeto raiz do arquivo inteiro.
        WriteFile(_dir, ".devin/hooks.v1.json",
            """{"hooks":{"PostToolUse":[{"matcher":".*","hooks":[{"command":"echo p"}]}]}}""");
        var hooks = HookConfigLoader.Load(_dir, NullLogger.Instance, _home);
        Assert.That(hooks, Has.Count.EqualTo(1));
        Assert.That(hooks[0].Event, Is.EqualTo("PostToolUse"));
    }

    [Test]
    public void RaizNaoObjeto_Ignorada()
    {
        WriteFile(_dir, ".openwebui/hooks.json", """["PreToolUse"]""");
        var hooks = HookConfigLoader.Load(_dir, NullLogger.Instance, _home);
        Assert.That(hooks, Is.Empty);
    }

    [Test]
    public void EventoDesconhecido_IgnoradoComWarning()
    {
        WriteFile(_dir, ".openwebui/hooks.json",
            """{"EventoInventado":[{"hooks":[{"command":"echo x"}]}]}""");
        var hooks = HookConfigLoader.Load(_dir, NullLogger.Instance, _home);
        Assert.That(hooks, Is.Empty);
    }

    [Test]
    public void EventoNaoArray_Ignorado()
    {
        WriteFile(_dir, ".openwebui/hooks.json",
            """{"PreToolUse":{"command":"echo x"}}""");
        var hooks = HookConfigLoader.Load(_dir, NullLogger.Instance, _home);
        Assert.That(hooks, Is.Empty);
    }

    [Test]
    public void HookDiretoNaLista_SemGrupoHooks()
    {
        // Hook direto (sem envelope {matcher, hooks:[]}) — vira hook com matcher do próprio objeto.
        WriteFile(_dir, ".openwebui/hooks.json",
            """{"PreToolUse":[{"type":"command","command":"echo direto","matcher":"bash"}]}""");
        var hooks = HookConfigLoader.Load(_dir, NullLogger.Instance, _home);
        Assert.That(hooks, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(hooks[0].Command, Is.EqualTo("echo direto"));
            Assert.That(hooks[0].Matcher, Is.EqualTo("bash"));
        }
    }

    [Test]
    public void HookSemCommandNemPrompt_Ignorado()
    {
        WriteFile(_dir, ".openwebui/hooks.json",
            """{"PreToolUse":[{"hooks":[{"type":"command"}]}]}""");
        var hooks = HookConfigLoader.Load(_dir, NullLogger.Instance, _home);
        Assert.That(hooks, Is.Empty);
    }

    [Test]
    public void HookComPrompt_AceitoComoCommand()
    {
        WriteFile(_dir, ".openwebui/hooks.json",
            """{"Stop":[{"hooks":[{"type":"prompt","prompt":"resuma a sessão"}]}]}""");
        var hooks = HookConfigLoader.Load(_dir, NullLogger.Instance, _home);
        Assert.That(hooks, Has.Count.EqualTo(1));
        Assert.That(hooks[0].Command, Is.EqualTo("resuma a sessão"));
    }

    [Test]
    public void MatcherRegexInvalido_HookDesabilitado()
    {
        WriteFile(_dir, ".openwebui/hooks.json",
            """{"PreToolUse":[{"matcher":"[aberto","hooks":[{"command":"echo x"}]}]}""");
        var hooks = HookConfigLoader.Load(_dir, NullLogger.Instance, _home);
        Assert.That(hooks, Is.Empty);
    }

    [Test]
    public void Timeout_ClampEntre1e300()
    {
        WriteFile(_dir, ".openwebui/hooks.json",
            """{"PreToolUse":[{"hooks":[{"command":"echo a","timeout":0},{"command":"echo b","timeout":999},{"command":"echo c","timeout":"abc"},{"command":"echo d","timeout":45}]}]}""");
        var hooks = HookConfigLoader.Load(_dir, NullLogger.Instance, _home);
        Assert.That(hooks, Has.Count.EqualTo(4));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(hooks[0].TimeoutSeconds, Is.EqualTo(1));
            Assert.That(hooks[1].TimeoutSeconds, Is.EqualTo(300));
            Assert.That(hooks[2].TimeoutSeconds, Is.EqualTo(60));
            Assert.That(hooks[3].TimeoutSeconds, Is.EqualTo(45));
        }
    }

    [Test]
    public void OrdemRepoAntesDoUsuario()
    {
        WriteFile(_dir, ".openwebui/hooks.json",
            """{"PreToolUse":[{"hooks":[{"command":"echo repo"}]}]}""");
        WriteFile(_home, ".config/openwebui/hooks.json",
            """{"PreToolUse":[{"hooks":[{"command":"echo user"}]}]}""");
        var hooks = HookConfigLoader.Load(_dir, NullLogger.Instance, _home);
        Assert.That(hooks, Has.Count.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(hooks[0].Command, Is.EqualTo("echo repo"));
            Assert.That(hooks[1].Command, Is.EqualTo("echo user"));
        }
    }

    [Test]
    public void DevinConfigJson_CarregaChaveHooks()
    {
        WriteFile(_dir, ".devin/config.json",
            """{"outra":"cfg","hooks":{"SessionStart":[{"hooks":[{"command":"echo s"}]}]}}""");
        var hooks = HookConfigLoader.Load(_dir, NullLogger.Instance, _home);
        Assert.That(hooks, Has.Count.EqualTo(1));
        Assert.That(hooks[0].Event, Is.EqualTo("SessionStart"));
    }
}
