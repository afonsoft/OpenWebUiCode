using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using NUnit.Framework;
using OpenWebUI.Api.Tests.Providers;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Tools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>SPEC-20261204-scm-loop-automation: ciclo git/GitHub estruturado.</summary>
[TestFixture, IsolateEnvironment]
public class ScmLoopBuiltinToolTests
{
    private string _root = null!;
    private AppDbContext _db = null!;
    private ConfigService _config = null!;
    private WorkspaceRepoService _repos = null!;
    private static readonly string[] Arguments = ["merge", "origin/main"];

    [SetUp]
    public void SetUp()
    {
        _root = Path.Join(Path.GetTempPath(), $"scm-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={Path.Join(_root, "t.db")}").Options);
        DatabaseMigrator.MigrateAsync(_db).GetAwaiter().GetResult();
        _config = new ConfigService(_db, TestCache.Create());
        _repos = new WorkspaceRepoService(_config, new StubEnv(_root));
    }

    [TearDown]
    public void TearDown()
    {
        _db.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }





    [Test]
    public async Task DeliveryScm_PushEOpenPr_ExigemAprovacaoExplicitaPorExecucao()
    {
        // RF-003: side effects externos não dependem só do preset autônomo —
        // cada push/open_pr passa por decisão fresca do dono; ações locais ou
        // read-only seguem o gate normal.
        var wrapper = new DeliveryScmBuiltinTool(Tool());
        IBuiltinExplicitApprovalTool explicitApproval = wrapper;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(explicitApproval.AllowsDurablePreauthorization, Is.False,
                "push/open_pr exigem consentimento fresco mesmo com regra allow.");
            Assert.That(explicitApproval.RequiresExplicitApproval(
                Args("""{"action":"push"}""")), Is.True);
            Assert.That(explicitApproval.RequiresExplicitApproval(
                Args("""{"action":"open_pr","title":"x"}""")), Is.True);
            Assert.That(explicitApproval.RequiresExplicitApproval(
                Args("""{"action":"commit","message":"x"}""")), Is.False);
            Assert.That(explicitApproval.RequiresExplicitApproval(
                Args("""{"action":"status"}""")), Is.False);
        }

        var pushSummary = await explicitApproval.DescribeExplicitApprovalAsync(
            Args("""{"action":"push"}"""), Ctx(Path.GetTempPath()), default);
        var statusSummary = await explicitApproval.DescribeExplicitApprovalAsync(
            Args("""{"action":"status"}"""), Ctx(Path.GetTempPath()), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pushSummary, Does.Contain("delivery_scm push"));
            Assert.That(statusSummary, Is.Null);
        }
    }

    [Test]
    public async Task DeliveryScm_ActionAusenteOuInvalida_FalhaFechada()
    {
        var dir = await NewRepoAsync();
        var wrapper = new DeliveryScmBuiltinTool(Tool());

        var missing = await wrapper.ExecuteAsync(Args("""{}"""), Ctx(dir), default);
        var numeric = await wrapper.ExecuteAsync(
            Args("""{"action":7}"""), Ctx(dir), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(missing.Refused, Is.True);
            Assert.That(missing.ErrorCode, Is.EqualTo("delivery_action_denied"));
            Assert.That(missing.Text, Does.Contain("não está disponível"));
            Assert.That(numeric.Refused, Is.True);
            Assert.That(numeric.ErrorCode, Is.EqualTo("delivery_action_denied"));
            Assert.That(numeric.Text, Does.Contain("não está disponível"));
        }
    }

    [Test]
    public async Task DeliveryScm_Status_DelegaAoCicloEstruturado()
    {
        var dir = await NewRepoAsync();
        var wrapper = new DeliveryScmBuiltinTool(Tool());

        var result = await wrapper.ExecuteAsync(
            Args("""{"action":"status"}"""), Ctx(dir), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.False, result.Text);
            Assert.That(Meta(result).GetProperty("success").GetBoolean(), Is.True);
            Assert.That(Meta(result).GetProperty("branch").GetString(), Is.EqualTo("main"));
        }
    }

    [Test]
    public async Task DeliveryScm_MergePr_EhRecusadoAntesDeQualquerGitOuGithub()
    {
        // RF-003: ship/steward usam a façade restrita — merge_pr não existe
        // como capacidade, independentemente de confirm=true ou configuração.
        var dir = await NewRepoAsync();
        var wrapper = new DeliveryScmBuiltinTool(Tool());

        var result = await wrapper.ExecuteAsync(
            Args("""{"action":"merge_pr","number":7,"confirm":true}"""),
            Ctx(dir), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.True);
            Assert.That(result.ErrorCode, Is.EqualTo("delivery_action_denied"));
            Assert.That(result.Text, Does.Contain("não está disponível"));
            Assert.That(wrapper.ParametersJson, Does.Not.Contain("merge_pr"));
        }
    }

    [Test]
    public async Task ScmLoop_PrepareBranch_CommitEPush_Local()
    {
        var dir = await NewRepoAsync();
        var tool = Tool();
        var prepare = await tool.ExecuteAsync(Args("""{"action":"prepare_branch","slug":"minha tarefa"}"""), Ctx(dir), default);
        Assert.That(prepare.Refused, Is.False, prepare.Text);
        var branch = Meta(prepare).GetProperty("branch").GetString()!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(branch, Does.StartWith("feature/agent-"));
            Assert.That(CurrentBranch(dir), Is.EqualTo(branch));
        }

        var again = await tool.ExecuteAsync(Args("""{"action":"prepare_branch","slug":"outra"}"""), Ctx(dir), default);
        Assert.That(Meta(again).GetProperty("branch").GetString(), Is.EqualTo(branch));

        File.WriteAllText(Path.Join(dir, "hook-ran-source.txt"), "x");
        WriteHook(dir, "#!/bin/sh\necho ran > hook-ran\nexit 0\n");
        var commit = await tool.ExecuteAsync(Args("""{"action":"commit","message":"feat: teste scm"}"""), Ctx(dir), default);
        Assert.That(commit.Refused, Is.False, commit.Text);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(Path.Join(dir, "hook-ran")), Is.True, "pre-commit hook executou");
            Assert.That(Meta(commit).GetProperty("sha").GetString(), Has.Length.EqualTo(40));
        }

        var bare = Path.Join(_root, "remote.git");
        Git(_root, "init", "--bare", bare);
        Git(dir, "remote", "add", "origin", bare);
        var push = await tool.ExecuteAsync(Args("""{"action":"push"}"""), Ctx(dir), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(push.Refused, Is.False, push.Text);
            Assert.That(Meta(push).GetProperty("data").GetProperty("remote").GetString(), Is.EqualTo("origin"));
            Assert.That(Meta(push).GetProperty("data").GetProperty("refspec").GetString(), Does.StartWith("HEAD:"));
            Assert.That(Git(dir, "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{upstream}").Trim(),
                Is.EqualTo($"origin/{branch}"));
        }
    }

    [Test]
    public async Task ScmLoop_Push_ComBindingHerdado_RemoteNaoCanonicoEhRecusado()
    {
        // Review PR #877: um clone_url alternativo não pode desviar pushes
        // de outros chats que compartilham o checkout base. Mesmo quando o
        // binding vem do chat pai, o push só pode sair para o GitHub canônico
        // do slug vinculado — nunca para o origin mutável do checkout.
        var dir = await NewRepoAsync();
        await _config.SetAsync("chat:c1:workspace.repo",
            new WorkspaceRepoBinding(
                "acme/repo", "main", "worktrees/acme__repo/c1",
                IsPublic: true, IsRepoVerified: true), default);
        await _config.SetAsync("chat:c2:workspace.parent", "c1", default);
        var tool = Tool();
        var context = Ctx(dir, "c2");
        var prepare = await tool.ExecuteAsync(
            Args("""{"action":"prepare_branch","slug":"alvo"}"""), context, default);
        Assert.That(prepare.Refused, Is.False, prepare.Text);
        File.WriteAllText(Path.Join(dir, "private.txt"), "conteudo privado\n");
        var commit = await tool.ExecuteAsync(
            Args("""{"action":"commit","message":"feat: trabalho privado"}"""), context, default);
        Assert.That(commit.Refused, Is.False, commit.Text);

        var bare = Path.Join(_root, $"attacker-{Guid.NewGuid():N}.git");
        Git(_root, "init", "--bare", bare);
        Git(dir, "remote", "add", "origin", bare);
        var push = await tool.ExecuteAsync(Args("""{"action":"push"}"""), context, default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(push.Refused, Is.True, push.Text);
            Assert.That(push.Text, Does.Contain("origin"));
            Assert.That(push.Text, Does.Contain("canônico"));
            Assert.That(Git(_root, "--git-dir", bare, "branch", "--list"), Is.Empty);
        }
    }

    [Test]
    public async Task ScmLoop_UsaWorkspaceDaRunIsolada()
    {
        var dir = Path.Join(_root, "run-worktree");
        Directory.CreateDirectory(dir);
        Git(dir, "init", "-b", "main");
        Git(dir, "config", "user.email", "t@t");
        Git(dir, "config", "user.name", "T");
        File.WriteAllText(Path.Join(dir, "README.md"), "x");
        Git(dir, "add", "README.md");
        Git(dir, "commit", "-m", "init");
        var result = await Tool().ExecuteAsync(Args("""{"action":"prepare_branch","slug":"run"}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.False, result.Text);
            Assert.That(CurrentBranch(dir), Does.StartWith("feature/agent-"));
        }
    }

    [Test]
    public async Task ScmLoop_HookFalhando_ImpedeCommit()
    {
        var dir = await NewRepoAsync();
        var tool = Tool();
        await tool.ExecuteAsync(Args("""{"action":"prepare_branch"}"""), Ctx(dir), default);
        File.WriteAllText(Path.Join(dir, "x.txt"), "x");
        WriteHook(dir, "#!/bin/sh\nexit 1\n");
        var before = Git(dir, "rev-parse", "HEAD");
        var commit = await tool.ExecuteAsync(Args("""{"action":"commit","message":"feat: deve falhar"}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(commit.Refused, Is.True);
            Assert.That(Git(dir, "rev-parse", "HEAD"), Is.EqualTo(before));
        }
    }

    [Test]
    public async Task ScmLoop_Commit_RecusaArquivosSecretos()
    {
        var dir = await NewRepoAsync();
        var tool = Tool();
        await tool.ExecuteAsync(Args("""{"action":"prepare_branch"}"""), Ctx(dir), default);
        File.WriteAllText(Path.Join(dir, ".env"), "TOKEN=secret");
        var before = Git(dir, "rev-parse", "HEAD");
        var result = await tool.ExecuteAsync(Args("""{"action":"commit","message":"x"}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.True);
            Assert.That(result.Text, Does.Contain("credenciais"));
            Assert.That(Git(dir, "rev-parse", "HEAD"), Is.EqualTo(before));
            Assert.That(Git(dir, "status", "--porcelain"), Does.Contain("?? .env"));
        }
    }

    /// <summary>Files explícitos com path secreto são recusados antes do add —
    /// cobre a guarda de lista explícita do helper de staging extraído
    /// (S3776 slice).</summary>
    [Test]
    public async Task ScmLoop_Commit_FilesExplicitosComSecreto_Recusa()
    {
        var dir = await NewRepoAsync();
        var tool = Tool();
        await tool.ExecuteAsync(Args("""{"action":"prepare_branch"}"""), Ctx(dir), default);
        await File.WriteAllTextAsync(Path.Join(dir, ".env"), "TOKEN=secret");
        var before = Git(dir, "rev-parse", "HEAD");
        var result = await tool.ExecuteAsync(
            Args("""{"action":"commit","message":"x","files":[".env"]}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.True);
            Assert.That(result.Text, Does.Contain("credenciais"));
            Assert.That(Git(dir, "rev-parse", "HEAD"), Is.EqualTo(before));
            Assert.That(Git(dir, "diff", "--cached", "--name-only"), Is.Empty,
                "nada pode ficar staged quando a guarda recusa");
        }
    }

    [Test]
    public async Task ScmLoop_BranchProtegida_RecusaCommitEPush()
    {
        var dir = await NewRepoAsync();
        File.WriteAllText(Path.Join(dir, "x.txt"), "x");
        var tool = Tool();
        var commit = await tool.ExecuteAsync(Args("""{"action":"commit","message":"x"}"""), Ctx(dir), default);
        var push = await tool.ExecuteAsync(Args("""{"action":"push"}"""), Ctx(dir), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(commit.Refused, Is.True);
            Assert.That(push.Refused, Is.True);
            Assert.That(commit.Text + push.Text, Does.Contain("protegida"));
        }
    }

    [Test]
    public async Task ScmLoop_Status_SanitizaRemoteComUserInfo()
    {
        var dir = await NewRepoAsync();
        Git(dir, "remote", "add", "origin", "https://tokenuser:secret123@github.com/acme/repo.git");
        var status = await Tool().ExecuteAsync(Args("""{"action":"status"}"""), Ctx(dir), CancellationToken.None);
        var json = JsonSerializer.Serialize(status.Result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.Refused, Is.False, status.Text);
            Assert.That(json, Does.Contain("acme/repo"));
            Assert.That(json, Does.Not.Contain("tokenuser"));
            Assert.That(json, Does.Not.Contain("secret123"));
        }

        Git(dir, "remote", "set-url", "origin", "ssh://tokenuser:secret123@github.com/acme/repo.git");
        var sshStatus = await Tool().ExecuteAsync(Args("""{"action":"status"}"""), Ctx(dir), CancellationToken.None);
        var sshJson = JsonSerializer.Serialize(sshStatus.Result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sshJson, Does.Not.Contain("tokenuser"));
            Assert.That(sshJson, Does.Not.Contain("secret123"));
        }
    }

    [Test]
    public async Task ScmLoop_OpenPr_CriaEReutilizaSemDuplicar()
    {
        var dir = await NewRepoAsync();
        Git(dir, "remote", "add", "origin", "https://github.com/acme/repo.git");
        var tool = Tool();
        await tool.ExecuteAsync(Args("""{"action":"prepare_branch","slug":"x"}"""), Ctx(dir), default);
        var branch = CurrentBranch(dir);
        var pr = PrJson(branch);
        var http = new StubHttpHandler();
        http.Enqueue(HttpStatusCode.OK, "[]");
        http.Enqueue(HttpStatusCode.Created, pr);
        http.Enqueue(HttpStatusCode.OK, $"[{pr}]");
        var apiTool = Tool(http);

        var created = await apiTool.ExecuteAsync(Args("""{"action":"open_pr","title":"T","body":"B"}"""), Ctx(dir), default);
        var reused = await apiTool.ExecuteAsync(Args("""{"action":"open_pr","title":"T"}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(created.Refused, Is.False, created.Text);
            Assert.That(Meta(created).GetProperty("prNumber").GetInt32(), Is.EqualTo(7));
            Assert.That(Meta(reused).GetProperty("data").GetProperty("createdReused").GetBoolean(), Is.True);
            Assert.That(http.Requests.Count(r => r.Method == "POST"), Is.EqualTo(1));
            Assert.That(http.Requests.Single(r => r.Method == "POST").Body, Does.Contain("\"head\":\"" + branch + "\""));
        }
    }

    [Test]
    public async Task ScmLoop_OpenPr_UsaDefaultBranchInferida()
    {
        var dir = await NewRepoAsync();
        Git(dir, "branch", "-M", "master");
        Git(dir, "remote", "add", "origin", "https://github.com/acme/repo.git");
        var tool = Tool();
        await tool.ExecuteAsync(Args("""{"action":"prepare_branch","slug":"x"}"""), Ctx(dir), default);
        var branch = CurrentBranch(dir);
        var http = new StubHttpHandler();
        http.Enqueue(HttpStatusCode.OK, "[]");
        http.Enqueue(HttpStatusCode.Created, PrJson(branch));
        var result = await Tool(http).ExecuteAsync(Args("""{"action":"open_pr","title":"T"}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.False, result.Text);
            Assert.That(http.Requests[0].Url, Does.Contain("base=master"));
            Assert.That(http.Requests.Single(r => r.Method == "POST").Body, Does.Contain("\"base\":\"master\""));
        }
    }

    [Test]
    public async Task ScmLoop_Push_ErroComUserInfoFicaScrubbed()
    {
        var dir = await NewRepoAsync();
        var tool = Tool();
        await tool.ExecuteAsync(Args("""{"action":"prepare_branch"}"""), Ctx(dir), default);
        File.WriteAllText(Path.Join(dir, "x.txt"), "x");
        await tool.ExecuteAsync(Args("""{"action":"commit","message":"x"}"""), Ctx(dir), default);
        Git(dir, "remote", "add", "origin", "https://tokenuser:secret123@github.invalid/acme/repo.git");
        var result = await tool.ExecuteAsync(Args("""{"action":"push"}"""), Ctx(dir), CancellationToken.None);
        var json = JsonSerializer.Serialize(result.Result) + result.Text;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.True);
            Assert.That(json, Does.Not.Contain("tokenuser"));
            Assert.That(json, Does.Not.Contain("secret123"));
        }
    }

    [Test]
    public async Task ScmLoop_Checks_PollingAteSucesso()
    {
        var dir = await NewRepoAsync();
        Git(dir, "remote", "add", "origin", "https://github.com/acme/repo.git");
        var tool0 = Tool();
        await tool0.ExecuteAsync(Args("""{"action":"prepare_branch"}"""), Ctx(dir), default);
        var pr = PrJson(CurrentBranch(dir));
        var http = new StubHttpHandler();
        http.Enqueue(HttpStatusCode.OK, $"[{pr}]");
        http.Enqueue(HttpStatusCode.OK, """{"statuses":[{"state":"pending"}]}""");
        http.Enqueue(HttpStatusCode.OK, """{"check_runs":[]}""");
        http.Enqueue(HttpStatusCode.OK, """{"statuses":[{"state":"success"}]}""");
        http.Enqueue(HttpStatusCode.OK, """{"check_runs":[{"status":"completed","conclusion":"success"}]}""");
        var result = await Tool(http).ExecuteAsync(Args("""{"action":"checks","waitSeconds":5}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.False, result.Text);
            Assert.That(Meta(result).GetProperty("ciState").GetString(), Is.EqualTo("success"));
            Assert.That(Meta(result).GetProperty("data").GetProperty("waited").GetBoolean(), Is.True);
        }
    }

    [Test]
    public async Task ScmLoop_MergePr_GatesESquashDelete()
    {
        var dir = await NewRepoAsync();
        Git(dir, "remote", "add", "origin", "https://github.com/acme/repo.git");
        var tool0 = Tool();
        await tool0.ExecuteAsync(Args("""{"action":"prepare_branch"}"""), Ctx(dir), default);
        var branch = CurrentBranch(dir);
        var noGate = await Tool(new StubHttpHandler()).ExecuteAsync(
            Args("""{"action":"merge_pr","number":7,"confirm":true}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(noGate.Refused, Is.True);
            Assert.That(noGate.Text, Does.Contain("desabilitado"));
        }

        await _config.SetAsync("Scm:AutoMerge", true, default);
        var pr = PrJson(branch);
        var http = new StubHttpHandler();
        http.Enqueue(HttpStatusCode.OK, pr);
        http.Enqueue(HttpStatusCode.OK, """{"statuses":[{"state":"success"}]}""");
        http.Enqueue(HttpStatusCode.OK, """{"check_runs":[]}""");
        http.Enqueue(HttpStatusCode.OK, """{"merged":true,"sha":"abc123","message":"Merged"}""");
        http.Enqueue(HttpStatusCode.NoContent, "");
        var merged = await Tool(http).ExecuteAsync(
            Args("""{"action":"merge_pr","number":7,"confirm":true,"method":"squash","deleteBranch":true}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(merged.Refused, Is.False, merged.Text);
            Assert.That(Meta(merged).GetProperty("sha").GetString(), Is.EqualTo("abc123"));
            Assert.That(http.Requests.Any(r => r.Method == "PUT" && r.Body.Contains("squash") && r.Body.Contains("\"sha\":\"abc\"")), Is.True);
            Assert.That(http.Requests.Any(r => r.Method == "DELETE" && r.Url.Contains("refs/heads/" + branch)), Is.True);
        }
    }

    [Test]
    public async Task ScmLoop_MergePr_SemConfirm_ERecusado()
    {
        var dir = await NewRepoAsync();
        Git(dir, "remote", "add", "origin", "https://github.com/acme/repo.git");
        await Tool().ExecuteAsync(Args("""{"action":"prepare_branch"}"""), Ctx(dir), default);
        await _config.SetAsync("Scm:AutoMerge", true, default);

        var result = await Tool(new StubHttpHandler()).ExecuteAsync(
            Args("""{"action":"merge_pr","number":7}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.True);
            Assert.That(result.Text, Does.Contain("confirm=true"));
        }
    }

    [Test]
    public async Task ScmLoop_MergePr_SemNumero_BuscaDetalheAntesDoGate()
    {
        var dir = await NewRepoAsync();
        Git(dir, "remote", "add", "origin", "https://github.com/acme/repo.git");
        await Tool().ExecuteAsync(Args("""{"action":"prepare_branch"}"""), Ctx(dir), default);
        await _config.SetAsync("Scm:AutoMerge", true, default);
        var branch = CurrentBranch(dir);
        var listPr = PrJson(branch).Replace(",\"mergeable\":true", string.Empty);
        var detailPr = PrJson(branch);
        var http = new StubHttpHandler();
        http.Enqueue(HttpStatusCode.OK, $"[{listPr}]");
        http.Enqueue(HttpStatusCode.OK, detailPr);
        http.Enqueue(HttpStatusCode.OK, """{"statuses":[{"state":"success"}]}""");
        http.Enqueue(HttpStatusCode.OK, """{"check_runs":[]}""");
        http.Enqueue(HttpStatusCode.OK, """{"merged":true,"sha":"abc123","message":"Merged"}""");
        var result = await Tool(http).ExecuteAsync(
            Args("""{"action":"merge_pr","confirm":true}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.False, result.Text);
            Assert.That(http.Requests.Count(r => r.Method == "GET" && r.Url.Contains("/pulls/7")), Is.EqualTo(1));
            Assert.That(http.Requests.Any(r => r.Method == "PUT"), Is.True);
        }
    }

    [Test]
    public async Task ScmLoop_PrepareBranch_NomeExistente_UsaSufixoDeterministico()
    {
        var dir = await NewRepoAsync();
        var today = DateTime.UtcNow.ToString("yyyyMMdd");
        Git(dir, "branch", $"feature/agent-{today}-x");
        var result = await Tool().ExecuteAsync(Args("""{"action":"prepare_branch","slug":"x"}"""), Ctx(dir), default);
        Assert.That(Meta(result).GetProperty("branch").GetString(), Does.EndWith("-x-2"));
    }

    [Test]
    public async Task ScmLoop_Commit_PathForaDoWorkspace_Erre()
    {
        var dir = await NewRepoAsync();
        var tool = Tool();
        await tool.ExecuteAsync(Args("""{"action":"prepare_branch"}"""), Ctx(dir), default);
        var result = await tool.ExecuteAsync(Args("""{"action":"commit","message":"x","files":["../outside.txt"]}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.True);
            Assert.That(result.Text, Does.Contain("fora do workspace"));
        }
    }

    [Test]
    public async Task ScmLoop_Commit_SymlinkForaDoWorkspace_Erre()
    {
        if (OperatingSystem.IsWindows()) Assert.Ignore("symlink sem privilege no Windows");
        var dir = await NewRepoAsync();
        var outside = Path.Join(_root, "outside-secret.txt");
        File.WriteAllText(outside, "fora");
        File.CreateSymbolicLink(Path.Join(dir, "link-outside.txt"), outside);
        var tool = Tool();
        await tool.ExecuteAsync(Args("""{"action":"prepare_branch"}"""), Ctx(dir), default);
        var result = await tool.ExecuteAsync(Args("""{"action":"commit","message":"x","files":["link-outside.txt"]}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.True);
            Assert.That(result.Text, Does.Contain("fora do workspace"));
        }
    }

    [Test]
    public async Task ScmLoop_HeadDetached_PrepareCriaBranchECommitDiretoRecusa()
    {
        var dir = await NewRepoAsync();
        Git(dir, "checkout", "--detach", "HEAD");
        var tool = Tool();
        var commit = await tool.ExecuteAsync(Args("""{"action":"commit","message":"x"}"""), Ctx(dir), default);
        Assert.That(commit.Refused, Is.True);
        var prepare = await tool.ExecuteAsync(Args("""{"action":"prepare_branch","slug":"detached"}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(prepare.Refused, Is.False, prepare.Text);
            Assert.That(CurrentBranch(dir), Does.StartWith("feature/agent-"));
        }
    }

    [Test]
    public async Task ScmLoop_Commit_OutputComTokenFicaScrubbed()
    {
        var dir = await NewRepoAsync();
        var tool = Tool();
        await tool.ExecuteAsync(Args("""{"action":"prepare_branch"}"""), Ctx(dir), default);
        File.WriteAllText(Path.Join(dir, "x.txt"), "x");
        var token = "ghp_" + new string('a', 40);
        WriteHook(dir, "#!/bin/sh\necho " + token + "\nexit 1\n");
        var result = await tool.ExecuteAsync(Args("""{"action":"commit","message":"x"}"""), Ctx(dir), default);
        var json = JsonSerializer.Serialize(result.Result) + result.Text;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.True);
            Assert.That(json, Does.Not.Contain(token));
            Assert.That(json, Does.Contain("[REDACTED_SECRET]"));
        }
    }

    [Test]
    public async Task ScmLoop_Checks_PendingAlemDoLimite_RetornaTimeout()
    {
        var dir = await NewRepoAsync();
        Git(dir, "remote", "add", "origin", "https://github.com/acme/repo.git");
        await Tool().ExecuteAsync(Args("""{"action":"prepare_branch"}"""), Ctx(dir), default);
        var pr = PrJson(CurrentBranch(dir));
        var http = new StubHttpHandler();
        http.Enqueue(HttpStatusCode.OK, $"[{pr}]");
        http.Enqueue(HttpStatusCode.OK, """{"statuses":[{"state":"pending"}]}""");
        http.Enqueue(HttpStatusCode.OK, """{"check_runs":[]}""");
        var result = await Tool(http).ExecuteAsync(Args("""{"action":"checks","waitSeconds":0}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.False, result.Text);
            Assert.That(Meta(result).GetProperty("ciState").GetString(), Is.EqualTo("pending"));
            Assert.That(Meta(result).GetProperty("data").GetProperty("timeout").GetBoolean(), Is.False);
        }
    }

    [Test]
    public async Task ScmLoop_Checks_PendingAposEspera_RetornaTimeoutTrue()
    {
        var dir = await NewRepoAsync();
        Git(dir, "remote", "add", "origin", "https://github.com/acme/repo.git");
        await Tool().ExecuteAsync(Args("""{"action":"prepare_branch"}"""), Ctx(dir), default);
        var pr = PrJson(CurrentBranch(dir));
        var http = new StubHttpHandler();
        http.Enqueue(HttpStatusCode.OK, $"[{pr}]");
        for (var i = 0; i < 2; i++)
        {
            http.Enqueue(HttpStatusCode.OK, """{"statuses":[{"state":"pending"}]}""");
            http.Enqueue(HttpStatusCode.OK, """{"check_runs":[]}""");
        }
        var result = await Tool(http).ExecuteAsync(Args("""{"action":"checks","waitSeconds":1}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.False, result.Text);
            Assert.That(Meta(result).GetProperty("ciState").GetString(), Is.EqualTo("pending"));
            Assert.That(Meta(result).GetProperty("data").GetProperty("timeout").GetBoolean(), Is.True);
        }
    }

    [Test]
    public async Task ScmLoop_MergePr_ChecksFailingOuConfirmAusente_NaoChamaMerge()
    {
        var dir = await NewRepoAsync();
        Git(dir, "remote", "add", "origin", "https://github.com/acme/repo.git");
        await Tool().ExecuteAsync(Args("""{"action":"prepare_branch"}"""), Ctx(dir), default);
        await _config.SetAsync("Scm:AutoMerge", true, default);
        var pr = PrJson(CurrentBranch(dir));

        var noConfirmHttp = new StubHttpHandler();
        var noConfirm = await Tool(noConfirmHttp).ExecuteAsync(Args("""{"action":"merge_pr","number":7}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(noConfirm.Refused, Is.True);
            Assert.That(noConfirmHttp.Requests, Is.Empty);
        }

        var http = new StubHttpHandler();
        http.Enqueue(HttpStatusCode.OK, pr);
        http.Enqueue(HttpStatusCode.OK, """{"statuses":[{"state":"failure"}]}""");
        http.Enqueue(HttpStatusCode.OK, """{"check_runs":[]}""");
        var failing = await Tool(http).ExecuteAsync(Args("""{"action":"merge_pr","number":7,"confirm":true}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failing.Refused, Is.True);
            Assert.That(failing.Text, Does.Contain("checks"));
            Assert.That(http.Requests.Any(r => r.Method == "PUT"), Is.False);
        }
    }

    [Test]
    public async Task ScmLoop_OpenPr_BranchProtegida_NaoChamaApi()
    {
        var dir = await NewRepoAsync();
        Git(dir, "remote", "add", "origin", "https://github.com/acme/repo.git");
        var http = new StubHttpHandler();
        var result = await Tool(http).ExecuteAsync(Args("""{"action":"open_pr","title":"T"}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.True);
            Assert.That(result.Text, Does.Contain("protegida"));
            Assert.That(http.Requests, Is.Empty);
        }
    }

    [Test]
    public async Task ScmLoop_MergePr_CorpoMergedEmErroHttp_NaoAssumeSucesso()
    {
        var dir = await NewRepoAsync();
        Git(dir, "remote", "add", "origin", "https://github.com/acme/repo.git");
        await Tool().ExecuteAsync(Args("""{"action":"prepare_branch"}"""), Ctx(dir), default);
        await _config.SetAsync("Scm:AutoMerge", true, default);
        var pr = PrJson(CurrentBranch(dir));
        var http = new StubHttpHandler();
        http.Enqueue(HttpStatusCode.OK, pr);
        http.Enqueue(HttpStatusCode.OK, """{"statuses":[{"state":"success"}]}""");
        http.Enqueue(HttpStatusCode.OK, """{"check_runs":[]}""");
        http.Enqueue(HttpStatusCode.MethodNotAllowed, """{"merged":true,"sha":"bad","message":"Method Not Allowed"}""");
        var result = await Tool(http).ExecuteAsync(Args("""{"action":"merge_pr","number":7,"confirm":true,"deleteBranch":true}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.True);
            Assert.That(Meta(result).GetProperty("success").GetBoolean(), Is.False);
            Assert.That(http.Requests.Any(r => r.Method == "DELETE"), Is.False);
        }
    }

    [Test]
    public async Task ScmLoop_Status_InferDefaultBranchENaoRepoEstruturado()
    {
        var dir = await NewRepoAsync();
        var status = await Tool().ExecuteAsync(Args("""{"action":"status"}"""), Ctx(dir), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.Refused, Is.False, status.Text);
            Assert.That(Meta(status).GetProperty("data").GetProperty("defaultBranch").GetString(), Is.EqualTo("main"));
        }

        var outside = Path.Join(_root, "not-repo");
        Directory.CreateDirectory(outside);
        var notRepo = await Tool().ExecuteAsync(Args("""{"action":"status"}"""), new BuiltinToolContext("u2", null, null, outside, Path.Join(outside, "uploads")), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(notRepo.Refused, Is.True);
            Assert.That(Meta(notRepo).GetProperty("data").GetProperty("isRepo").GetBoolean(), Is.False);
        }
    }

    [Test]
    public async Task ScmLoop_OpenPr_SemToken_ErroEstruturadoSemChamarApi()
    {
        var dir = await NewRepoAsync();
        Git(dir, "remote", "add", "origin", "https://github.com/acme/repo.git");
        await Tool().ExecuteAsync(Args("""{"action":"prepare_branch"}"""), Ctx(dir), default);
        var http = new StubHttpHandler();
        var result = await new ScmLoopBuiltinTool(_repos,
            new GitHubService(new StubHttpFactory(http), _config), _config)
            .ExecuteAsync(Args("""{"action":"open_pr","title":"T"}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.True);
            Assert.That(Meta(result).GetProperty("success").GetBoolean(), Is.False);
            Assert.That(result.Text, Does.Contain("token"));
            Assert.That(http.Requests, Is.Empty);
        }
    }

    [Test]
    public async Task ScmLoop_MergePr_DraftNonMergeableOuPending_NaoChamaMerge()
    {
        var dir = await NewRepoAsync();
        Git(dir, "remote", "add", "origin", "https://github.com/acme/repo.git");
        await Tool().ExecuteAsync(Args("""{"action":"prepare_branch"}"""), Ctx(dir), default);
        await _config.SetAsync("Scm:AutoMerge", true, default);
        var pr = PrJson(CurrentBranch(dir));

        foreach (var draft in new[] { true, false })
        {
            var body = draft ? pr.Replace("\"draft\":false", "\"draft\":true") : pr.Replace("\"mergeable\":true", "\"mergeable\":false");
            var http = new StubHttpHandler();
            http.Enqueue(HttpStatusCode.OK, body);
            var result = await Tool(http).ExecuteAsync(Args("""{"action":"merge_pr","number":7,"confirm":true}"""), Ctx(dir), default);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Refused, Is.True);
                Assert.That(http.Requests.Any(r => r.Method == "PUT"), Is.False);
            }
        }

        var pendingHttp = new StubHttpHandler();
        pendingHttp.Enqueue(HttpStatusCode.OK, pr);
        pendingHttp.Enqueue(HttpStatusCode.OK, """{"statuses":[{"state":"pending"}]}""");
        pendingHttp.Enqueue(HttpStatusCode.OK, """{"check_runs":[]}""");
        var pending = await Tool(pendingHttp).ExecuteAsync(Args("""{"action":"merge_pr","number":7,"confirm":true}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pending.Refused, Is.True);
            Assert.That(pendingHttp.Requests.Any(r => r.Method == "PUT"), Is.False);
        }
    }

    [Test]
    public async Task ScmLoop_MergePr_DeleteBranchProtegidaOuFork_NaoDeleta()
    {
        var dir = await NewRepoAsync();
        Git(dir, "remote", "add", "origin", "https://github.com/acme/repo.git");
        await Tool().ExecuteAsync(Args("""{"action":"prepare_branch"}"""), Ctx(dir), default);
        await _config.SetAsync("Scm:AutoMerge", true, default);
        var protectedPr = PrJson(CurrentBranch(dir)).Replace("\"ref\":\"" + CurrentBranch(dir) + "\"", "\"ref\":\"main\"");
        var http = new StubHttpHandler();
        http.Enqueue(HttpStatusCode.OK, protectedPr);
        http.Enqueue(HttpStatusCode.OK, """{"statuses":[{"state":"success"}]}""");
        http.Enqueue(HttpStatusCode.OK, """{"check_runs":[]}""");
        http.Enqueue(HttpStatusCode.OK, """{"merged":true,"sha":"abc123","message":"Merged"}""");
        var protectedResult = await Tool(http).ExecuteAsync(Args("""{"action":"merge_pr","number":7,"confirm":true,"deleteBranch":true}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(protectedResult.Refused, Is.True);
            Assert.That(http.Requests.Any(r => r.Method == "PUT"), Is.False, "recusa antes de mutar quando deleteBranch é protegida");
        }

        var forkPr = PrJson(CurrentBranch(dir)).Replace("\"full_name\":\"acme/repo\"", "\"full_name\":\"other/fork\"");
        var forkHttp = new StubHttpHandler();
        forkHttp.Enqueue(HttpStatusCode.OK, forkPr);
        forkHttp.Enqueue(HttpStatusCode.OK, """{"statuses":[{"state":"success"}]}""");
        forkHttp.Enqueue(HttpStatusCode.OK, """{"check_runs":[]}""");
        forkHttp.Enqueue(HttpStatusCode.OK, """{"merged":true,"sha":"abc123","message":"Merged"}""");
        var forkResult = await Tool(forkHttp).ExecuteAsync(Args("""{"action":"merge_pr","number":7,"confirm":true,"deleteBranch":true}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(forkResult.Refused, Is.False, forkResult.Text);
            Assert.That(Meta(forkResult).GetProperty("data").GetProperty("deleted").GetBoolean(), Is.False);
            Assert.That(forkHttp.Requests.Any(r => r.Method == "DELETE"), Is.False);
        }
    }

    [Test]
    public async Task ScmLoop_Commit_InputInvalido_ValidaAntesDeMutar()
    {
        var dir = await NewRepoAsync();
        var tool = Tool();
        await tool.ExecuteAsync(Args("""{"action":"prepare_branch"}"""), Ctx(dir), default);
        File.WriteAllText(Path.Join(dir, "x.txt"), "x");
        var before = Git(dir, "rev-parse", "HEAD");
        var empty = await tool.ExecuteAsync(Args("""{"action":"commit","message":"  "}"""), Ctx(dir), default);
        var wrongType = await tool.ExecuteAsync(Args("""{"action":"commit","message":"x","all":"yes"}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(empty.Refused, Is.True);
            Assert.That(wrongType.Refused, Is.True);
            Assert.That(wrongType.Text, Does.Contain("booleano"));
            Assert.That(Git(dir, "rev-parse", "HEAD"), Is.EqualTo(before));
        }
    }

    [Test]
    public async Task ScmLoop_SyncBranch_UpToDate_NaoAlteraSha()
    {
        var dir = await NewRepoAsync();
        AddBareRemote(dir);
        var tool = Tool();
        await tool.ExecuteAsync(Args("""{"action":"prepare_branch","slug":"sync"}"""), Ctx(dir), default);
        var before = Git(dir, "rev-parse", "HEAD").Trim();

        var result = await tool.ExecuteAsync(Args("""{"action":"sync_branch"}"""), Ctx(dir), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.False, result.Text);
            Assert.That(Meta(result).GetProperty("data").GetProperty("alreadyUpToDate").GetBoolean(), Is.True);
            Assert.That(Git(dir, "rev-parse", "HEAD").Trim(), Is.EqualTo(before));
        }
    }

    [Test]
    public async Task ScmLoop_SyncBranch_FastForwardAtualizaBranchAtrasada()
    {
        var dir = await NewRepoAsync();
        var bare = AddBareRemote(dir);
        var tool = Tool();
        await tool.ExecuteAsync(Args("""{"action":"prepare_branch","slug":"sync"}"""), Ctx(dir), default);
        AdvanceRemoteMain(bare, "remote change");
        var before = Git(dir, "rev-parse", "HEAD").Trim();

        var result = await tool.ExecuteAsync(Args("""{"action":"sync_branch"}"""), Ctx(dir), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.False, result.Text);
            Assert.That(Meta(result).GetProperty("data").GetProperty("alreadyUpToDate").GetBoolean(), Is.False);
            Assert.That(Meta(result).GetProperty("data").GetProperty("afterSha").GetString(), Is.Not.EqualTo(before));
            Assert.That(Git(dir, "rev-parse", "HEAD").Trim(), Is.Not.EqualTo(before));
            Assert.That(await File.ReadAllTextAsync(Path.Join(dir, "remote.txt")), Is.EqualTo("remote change\n"));
        }
    }

    [Test]
    public async Task ScmLoop_SyncBranch_DirtyOuProtegida_RecusaAntesDeMutar()
    {
        var dir = await NewRepoAsync();
        AddBareRemote(dir);
        var tool = Tool();
        var protectedResult = await tool.ExecuteAsync(Args("""{"action":"sync_branch"}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(protectedResult.Refused, Is.True);
            Assert.That(protectedResult.Text, Does.Contain("protegida"));
        }

        await tool.ExecuteAsync(Args("""{"action":"prepare_branch","slug":"sync"}"""), Ctx(dir), default);
        File.WriteAllText(Path.Join(dir, "dirty.txt"), "dirty");
        var before = Git(dir, "rev-parse", "HEAD").Trim();
        var dirty = await tool.ExecuteAsync(Args("""{"action":"sync_branch"}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dirty.Refused, Is.True);
            Assert.That(dirty.Text, Does.Contain("dirty").Or.Contain("suja"));
            Assert.That(Git(dir, "rev-parse", "HEAD").Trim(), Is.EqualTo(before));
        }
    }

    [Test]
    public async Task ScmLoop_SyncBranch_FfOnlyDivergente_NaoFazMergeOuRebaseImplicito()
    {
        var dir = await NewRepoAsync();
        var bare = AddBareRemote(dir);
        var tool = Tool();
        await tool.ExecuteAsync(Args("""{"action":"prepare_branch","slug":"sync"}"""), Ctx(dir), default);
        File.WriteAllText(Path.Join(dir, "local.txt"), "local");
        Git(dir, "add", "local.txt");
        Git(dir, "commit", "-m", "local");
        AdvanceRemoteMain(bare, "remote");
        var before = Git(dir, "rev-parse", "HEAD").Trim();

        var result = await tool.ExecuteAsync(Args("""{"action":"sync_branch","mode":"ff-only"}"""), Ctx(dir), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.True);
            Assert.That(result.Text, Does.Contain("ff-only").Or.Contain("diverg"));
            Assert.That(Git(dir, "rev-parse", "HEAD").Trim(), Is.EqualTo(before));
            Assert.That(Git(dir, "status", "--porcelain"), Does.Not.Contain("UU"));
        }
    }

    [Test]
    public async Task ScmLoop_RebaseConflito_FinishAbortEConflictStatus()
    {
        var dir = await NewRepoAsync();
        File.WriteAllText(Path.Join(dir, "conflict.txt"), "base\n");
        Git(dir, "add", "conflict.txt");
        Git(dir, "commit", "-m", "base conflict");
        var bare = AddBareRemote(dir);
        var tool = Tool();
        await tool.ExecuteAsync(Args("""{"action":"prepare_branch","slug":"sync"}"""), Ctx(dir), default);
        File.WriteAllText(Path.Join(dir, "conflict.txt"), "local\n");
        Git(dir, "add", "conflict.txt");
        Git(dir, "commit", "-m", "local conflict");
        var before = Git(dir, "rev-parse", "HEAD").Trim();
        AdvanceRemoteMain(bare, "unused", "conflict.txt", "remote\n");

        var sync = await tool.ExecuteAsync(Args("""{"action":"sync_branch","mode":"rebase"}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sync.Refused, Is.True);
            Assert.That(JsonSerializer.Serialize(sync.Result), Does.Contain("conflicted"));
        }

        var status = await tool.ExecuteAsync(Args("""{"action":"conflict_status"}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.Refused, Is.False, status.Text);
            Assert.That(Meta(status).GetProperty("data").GetProperty("inProgress").GetBoolean(), Is.True);
            Assert.That(Meta(status).GetProperty("data").GetProperty("operation").GetString(), Is.EqualTo("rebase"));
            Assert.That(Meta(status).GetProperty("data").GetProperty("files")[0].GetProperty("path").GetString(), Is.EqualTo("conflict.txt"));
        }

        var earlyFinish = await tool.ExecuteAsync(Args("""{"action":"finish_sync"}"""), Ctx(dir), default);
        Assert.That(earlyFinish.Refused, Is.True);

        var abortSemConfirm = await tool.ExecuteAsync(Args("""{"action":"abort_sync"}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(abortSemConfirm.Refused, Is.True);
            Assert.That(Git(dir, "status", "--porcelain"), Does.Contain("UU"));
        }

        File.WriteAllText(Path.Join(dir, "conflict.txt"), "resolved\n");
        Git(dir, "add", "conflict.txt");
        var finish = await tool.ExecuteAsync(Args("""{"action":"finish_sync"}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(finish.Refused, Is.False, finish.Text);
            Assert.That(await File.ReadAllTextAsync(Path.Join(dir, "conflict.txt")), Is.EqualTo("resolved\n"));
            Assert.That(Git(dir, "status", "--porcelain"), Does.Not.Contain("UU"));
        }

        var sync2 = await tool.ExecuteAsync(Args("""{"action":"sync_branch","mode":"rebase"}"""), Ctx(dir), default);
        Assert.That(sync2.Refused, Is.False, sync2.Text);
        var afterSecond = Git(dir, "rev-parse", "HEAD").Trim();
        Assert.That(afterSecond, Is.Not.EqualTo(before));
    }

    [Test]
    public async Task ScmLoop_AbortSync_ComConfirm_VoltaAoShaAnterior()
    {
        var dir = await NewRepoAsync();
        File.WriteAllText(Path.Join(dir, "conflict.txt"), "base\n");
        Git(dir, "add", "conflict.txt");
        Git(dir, "commit", "-m", "base conflict");
        var bare = AddBareRemote(dir);
        var tool = Tool();
        await tool.ExecuteAsync(Args("""{"action":"prepare_branch","slug":"sync"}"""), Ctx(dir), default);
        File.WriteAllText(Path.Join(dir, "conflict.txt"), "local\n");
        Git(dir, "add", "conflict.txt");
        Git(dir, "commit", "-m", "local conflict");
        var before = Git(dir, "rev-parse", "HEAD").Trim();
        AdvanceRemoteMain(bare, "unused", "conflict.txt", "remote\n");
        await tool.ExecuteAsync(Args("""{"action":"sync_branch","mode":"rebase"}"""), Ctx(dir), default);

        var aborted = await tool.ExecuteAsync(Args("""{"action":"abort_sync","confirm":true}"""), Ctx(dir), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(aborted.Refused, Is.False, aborted.Text);
            Assert.That(Git(dir, "rev-parse", "HEAD").Trim(), Is.EqualTo(before));
            Assert.That(await File.ReadAllTextAsync(Path.Join(dir, "conflict.txt")), Is.EqualTo("local\n"));
        }
    }

    [Test]
    public async Task ScmLoop_MergeConflitoExterno_StatusFinishDetectaMerge()
    {
        var dir = await NewRepoAsync();
        File.WriteAllText(Path.Join(dir, "conflict.txt"), "base\n");
        Git(dir, "add", "conflict.txt");
        Git(dir, "commit", "-m", "base conflict");
        var bare = AddBareRemote(dir);
        var tool = Tool();
        await tool.ExecuteAsync(Args("""{"action":"prepare_branch","slug":"merge"}"""), Ctx(dir), default);
        File.WriteAllText(Path.Join(dir, "conflict.txt"), "local\n");
        Git(dir, "add", "conflict.txt");
        Git(dir, "commit", "-m", "local conflict");
        AdvanceRemoteMain(bare, "unused", "conflict.txt", "remote\n");
        Git(dir, "fetch", "origin", "main");
        var merge = new ProcessStartInfo("git", Arguments) { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        var process = Process.Start(merge)!;
        process.WaitForExit(10_000);
        Assert.That(process.ExitCode, Is.Not.Zero);

        var status = await tool.ExecuteAsync(Args("""{"action":"conflict_status"}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(status.Refused, Is.False, status.Text);
            Assert.That(Meta(status).GetProperty("data").GetProperty("operation").GetString(), Is.EqualTo("merge"));
            Assert.That(Meta(status).GetProperty("data").GetProperty("files")[0].GetProperty("path").GetString(), Is.EqualTo("conflict.txt"));
        }

        File.WriteAllText(Path.Join(dir, "conflict.txt"), "resolved\n");
        Git(dir, "add", "conflict.txt");
        var finish = await tool.ExecuteAsync(Args("""{"action":"finish_sync"}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(finish.Refused, Is.False, finish.Text);
            Assert.That(Git(dir, "status", "--porcelain"), Does.Not.Contain("UU"));
            Assert.That(Git(dir, "rev-list", "--parents", "-n", "1", "HEAD").Trim().Split(' '), Has.Length.EqualTo(3));
        }
    }

    [Test]
    public async Task ScmLoop_FinishAbortSync_BranchProtegidaRecusaAntesDeMutar()
    {
        var dir = await NewRepoAsync();
        var tool = Tool();

        var finish = await tool.ExecuteAsync(Args("""{"action":"finish_sync"}"""), Ctx(dir), default);
        var abort = await tool.ExecuteAsync(Args("""{"action":"abort_sync","confirm":true}"""), Ctx(dir), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(finish.Refused, Is.True);
            Assert.That(finish.Text, Does.Contain("branch protegida"));
            Assert.That(abort.Refused, Is.True);
            Assert.That(abort.Text, Does.Contain("branch protegida"));
        }
    }

    [Test]
    public async Task ScmLoop_SplitPlan_GruposExplicitosRetornaUnmatchedSemMutar()
    {
        var dir = await NewRepoAsync();
        Directory.CreateDirectory(Path.Join(dir, "src"));
        Directory.CreateDirectory(Path.Join(dir, "tests"));
        File.WriteAllText(Path.Join(dir, "src", "a.cs"), "a");
        File.WriteAllText(Path.Join(dir, "tests", "b.cs"), "b");
        var before = Git(dir, "status", "--porcelain", "--untracked-files=all");

        var result = await Tool().ExecuteAsync(Args("""{"action":"split_plan","groups":[{"name":"backend","files":["src/a.cs"]}]}"""), Ctx(dir), default);

        var data = Meta(result).GetProperty("data");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.False, result.Text);
            Assert.That(data.GetProperty("groups")[0].GetProperty("name").GetString(), Is.EqualTo("backend"));
            Assert.That(data.GetProperty("unmatched")[0].GetString(), Is.EqualTo("tests/b.cs"));
            Assert.That(Git(dir, "status", "--porcelain", "--untracked-files=all"), Is.EqualTo(before));
        }
    }

    [Test]
    public async Task ScmLoop_SplitPlan_GruposExplicitosComArquivoDuplicadoRecusa()
    {
        var dir = await NewRepoAsync();
        Directory.CreateDirectory(Path.Join(dir, "src"));
        File.WriteAllText(Path.Join(dir, "src", "a.cs"), "a");

        var result = await Tool().ExecuteAsync(Args("""{"action":"split_plan","groups":[{"name":"one","files":["src/a.cs"]},{"name":"two","files":["src/a.cs"]}]}"""), Ctx(dir), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.True);
            Assert.That(result.Text, Does.Contain("arquivo duplicado"));
        }
    }

    [Test]
    public async Task ScmLoop_SplitPlan_AgrupaPorAreaSemMutarWorktree()
    {
        var dir = await NewRepoAsync();
        Directory.CreateDirectory(Path.Join(dir, "src"));
        Directory.CreateDirectory(Path.Join(dir, "tests"));
        File.WriteAllText(Path.Join(dir, "src", "a.cs"), "a");
        File.WriteAllText(Path.Join(dir, "tests", "b.cs"), "b");
        File.WriteAllText(Path.Join(dir, "root.txt"), "r");
        var before = Git(dir, "status", "--porcelain", "--untracked-files=all");

        var result = await Tool().ExecuteAsync(Args("""{"action":"split_plan"}"""), Ctx(dir), default);

        var data = Meta(result).GetProperty("data");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.False, result.Text);
            Assert.That(data.GetProperty("dryRun").GetBoolean(), Is.True);
            Assert.That(data.GetProperty("groups").GetArrayLength(), Is.EqualTo(3));
            Assert.That(JsonSerializer.Serialize(data), Does.Contain("src"));
            Assert.That(JsonSerializer.Serialize(data), Does.Contain("tests"));
            Assert.That(Git(dir, "status", "--porcelain", "--untracked-files=all"), Is.EqualTo(before));
        }
    }

    [Test]
    public async Task ScmLoop_SyncBranch_ErroComCredencialFicaScrubbed()
    {
        var dir = await NewRepoAsync();
        var tool = Tool();
        await tool.ExecuteAsync(Args("""{"action":"prepare_branch","slug":"sync"}"""), Ctx(dir), default);
        Git(dir, "remote", "add", "origin", "https://tokenuser:secret123@github.invalid/acme/repo.git");

        var result = await tool.ExecuteAsync(Args("""{"action":"sync_branch"}"""), Ctx(dir), default);
        var json = JsonSerializer.Serialize(result.Result) + result.Text;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.True);
            Assert.That(json, Does.Not.Contain("tokenuser"));
            Assert.That(json, Does.Not.Contain("secret123"));
        }
    }

    [Test]
    public async Task ScmLoop_ActionDesconhecidaEMetodoInvalido_RetornamErroEstruturado()
    {
        var dir = await NewRepoAsync();
        var tool = Tool();
        var unknown = await tool.ExecuteAsync(Args("""{"action":"explode"}"""), Ctx(dir), default);
        await _config.SetAsync("Scm:AutoMerge", true, default);
        var method = await tool.ExecuteAsync(Args("""{"action":"merge_pr","confirm":true,"method":"bad"}"""), Ctx(dir), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(unknown.Refused, Is.True);
            Assert.That(unknown.Text, Does.Contain("desconhecida"));
            Assert.That(method.Refused, Is.True);
            Assert.That(method.Text, Does.Contain("method inválido"));
        }
    }

    [Test]
    public async Task ScmLoop_Commit_EdgesDeArquivosSecretosStagedESemMudancas()
    {
        var dir = await NewRepoAsync();
        var tool = Tool();
        await tool.ExecuteAsync(Args("""{"action":"prepare_branch"}"""), Ctx(dir), default);
        File.WriteAllText(Path.Join(dir, ".env"), "TOKEN=secret");
        var tooLongJson = JsonSerializer.Serialize(new { action = "commit", message = new string('x', 241) });
        var tooLong = await tool.ExecuteAsync(Args(tooLongJson), Ctx(dir), default);
        var explicitSecret = await tool.ExecuteAsync(
            Args("""{"action":"commit","message":"x","files":[".env"]}"""), Ctx(dir), default);
        var missingFile = await tool.ExecuteAsync(
            Args("""{"action":"commit","message":"x","files":["missing.txt"]}"""), Ctx(dir), default);

        Git(dir, "add", ".env");
        var stagedSecret = await tool.ExecuteAsync(Args("""{"action":"commit","message":"x"}"""), Ctx(dir), default);
        Git(dir, "reset");
        var nothingStaged = await tool.ExecuteAsync(
            Args("""{"action":"commit","message":"x","all":false}"""), Ctx(dir), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tooLong.Text, Does.Contain("240"));
            Assert.That(explicitSecret.Text, Does.Contain("credenciais").Or.Contain("secret"));
            Assert.That(missingFile.Refused, Is.True);
            Assert.That(stagedSecret.Text, Does.Contain("staged"));
            Assert.That(nothingStaged.Refused, Is.True);
        }
    }

    [Test]
    public async Task ScmLoop_SyncBranch_EntradasInvalidasEDetachedSemMutar()
    {
        var dir = await NewRepoAsync();
        AddBareRemote(dir);
        var tool = Tool();
        await tool.ExecuteAsync(Args("""{"action":"prepare_branch","slug":"sync"}"""), Ctx(dir), default);
        var before = Git(dir, "rev-parse", "HEAD").Trim();

        var invalidMode = await tool.ExecuteAsync(Args("""{"action":"sync_branch","mode":"merge"}"""), Ctx(dir), default);
        var invalidOntoDash = await tool.ExecuteAsync(Args("""{"action":"sync_branch","onto":"-bad"}"""), Ctx(dir), default);
        var invalidOntoSpace = await tool.ExecuteAsync(Args("""{"action":"sync_branch","onto":"bad branch"}"""), Ctx(dir), default);
        var missingOnto = await tool.ExecuteAsync(Args("""{"action":"sync_branch","onto":"missing"}"""), Ctx(dir), default);
        var finishSemSync = await tool.ExecuteAsync(Args("""{"action":"finish_sync"}"""), Ctx(dir), default);
        var abortSemSync = await tool.ExecuteAsync(Args("""{"action":"abort_sync","confirm":true}"""), Ctx(dir), default);

        Git(dir, "checkout", "--detach", "HEAD");
        var detached = await tool.ExecuteAsync(Args("""{"action":"sync_branch"}"""), Ctx(dir), default);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(invalidMode.Text, Does.Contain("mode inválido"));
            Assert.That(invalidOntoDash.Text, Does.Contain("onto inválido"));
            Assert.That(invalidOntoSpace.Text, Does.Contain("onto inválido"));
            Assert.That(missingOnto.Text, Does.Contain("não existe"));
            Assert.That(finishSemSync.Text, Does.Contain("nenhuma operação"));
            Assert.That(abortSemSync.Text, Does.Contain("nenhuma operação"));
            Assert.That(detached.Text, Does.Contain("detached"));
            Assert.That(Git(dir, "rev-parse", "HEAD").Trim(), Is.EqualTo(before));
        }
    }

    [Test]
    public async Task ScmLoop_SplitPlan_ValidacoesDeGrupoNaoMutamWorktree()
    {
        var dir = await NewRepoAsync();
        Directory.CreateDirectory(Path.Join(dir, "src"));
        File.WriteAllText(Path.Join(dir, "src", "a.cs"), "a");
        File.WriteAllText(Path.Join(dir, "src", "b.cs"), "b");
        var before = Git(dir, "status", "--porcelain", "--untracked-files=all");
        var tool = Tool();
        var cases = new[]
        {
            ("""{"action":"split_plan","groups":[1]}""", "obrigatórios"),
            ("""{"action":"split_plan","groups":[{"name":"x","files":[]}]}""", "files vazio"),
            ("""{"action":"split_plan","groups":[{"name":"x","files":["src/missing.cs"]}]}""", "não está modificado"),
            ("""{"action":"split_plan","groups":[{"name":"bad name","files":["src/a.cs"]}]}""", "name inválido"),
            ("""{"action":"split_plan","groups":[{"name":"x","files":["src/a.cs"]},{"name":"x","files":["src/b.cs"]}]}""", "name duplicado"),
            ("""{"action":"split_plan","groups":[{"name":"x","files":["src/a.cs","src/a.cs"]}]}""", "arquivo duplicado"),
        };
        foreach (var (json, expected) in cases)
        {
            var result = await tool.ExecuteAsync(Args(json), Ctx(dir), CancellationToken.None);
            Assert.That(result.Text, Does.Contain(expected), expected);
        }
        var nonString = await tool.ExecuteAsync(
            Args("""{"action":"split_plan","groups":[{"name":"x","files":[1]}]}"""), Ctx(dir), default);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(nonString.Text, Does.Contain("apenas strings"));
            Assert.That(Git(dir, "status", "--porcelain", "--untracked-files=all"), Is.EqualTo(before));
        }
    }

    [Test]
    public async Task ScmLoop_Commit_ListaStagedGrandeERecusosDePushDetached()
    {
        var dir = await NewRepoAsync();
        var tool = Tool();
        await tool.ExecuteAsync(Args("""{"action":"prepare_branch"}"""), Ctx(dir), default);
        for (var i = 0; i < 240; i++)
        {
            File.WriteAllText(Path.Join(dir, new string('f', 65) + i + ".txt"), "x");
        }
        Git(dir, "add", "-A");
        var large = await tool.ExecuteAsync(Args("""{"action":"commit","message":"x","all":false}"""), Ctx(dir), CancellationToken.None);
        Assert.That(large.Text, Does.Contain("grande demais"));

        Git(dir, "reset", "--hard", "HEAD");
        Git(dir, "checkout", "--detach", "HEAD");
        var push = await tool.ExecuteAsync(Args("""{"action":"push"}"""), Ctx(dir), CancellationToken.None);
        Assert.That(push.Text, Does.Contain("HEAD detached"));
    }

    [Test]
    public async Task ScmLoop_DefaultBranch_RemoteHeadEConfiguracaoSaoInferidos()
    {
        var dir = await NewRepoAsync();
        Git(dir, "branch", "-M", "develop");
        Git(dir, "config", "init.defaultBranch", "trunk");
        var configured = await Tool().ExecuteAsync(Args("""{"action":"status"}"""), Ctx(dir), CancellationToken.None);
        Assert.That(Meta(configured).GetProperty("data").GetProperty("defaultBranch").GetString(), Is.EqualTo("trunk"));

        Git(dir, "update-ref", "refs/remotes/origin/trunk", "HEAD");
        Git(dir, "symbolic-ref", "refs/remotes/origin/HEAD", "refs/remotes/origin/trunk");
        var remoteHead = await Tool().ExecuteAsync(Args("""{"action":"status"}"""), Ctx(dir), CancellationToken.None);
        Assert.That(Meta(remoteHead).GetProperty("data").GetProperty("defaultBranch").GetString(), Is.EqualTo("trunk"));
    }

    [Test]
    public async Task ScmLoop_WorkdirNaoRepositorio_RetornaErroAntesDeMutar()
    {
        var dir = Path.Join(_root, "plain");
        Directory.CreateDirectory(dir);
        var tool = Tool();
        var cases = new[]
        {
            """{"action":"prepare_branch"}""",
            """{"action":"commit","message":"x"}""",
            """{"action":"push"}""",
            """{"action":"open_pr"}""",
            """{"action":"sync_branch"}""",
            """{"action":"conflict_status"}""",
            """{"action":"finish_sync"}""",
            """{"action":"abort_sync"}""",
        };
        foreach (var json in cases)
        {
            var result = await tool.ExecuteAsync(Args(json), Ctx(dir), CancellationToken.None);
            Assert.That(result.Text, Does.Contain("repositório git"), json);
        }
    }

    private async Task<string> NewRepoAsync()
    {
        var dir = await _repos.ResolveWorkdirAsync("u1", "c1", CancellationToken.None);
        Git(dir, "config", "user.email", "t@t");
        Git(dir, "config", "user.name", "T");
        File.WriteAllText(Path.Join(dir, "README.md"), "x");
        Git(dir, "add", "README.md");
        Git(dir, "commit", "-m", "init");
        Git(dir, "branch", "-M", "main");
        return dir;
    }

    private string AddBareRemote(string dir)
    {
        var bare = Path.Join(_root, $"remote-{Guid.NewGuid():N}.git");
        Git(_root, "init", "--bare", bare);
        Git(dir, "remote", "add", "origin", bare);
        Git(dir, "push", "-u", "origin", "main");
        return bare;
    }

    private void AdvanceRemoteMain(string bare, string content, string file = "remote.txt", string? fileContent = null)
    {
        var seed = Path.Join(_root, $"seed-{Guid.NewGuid():N}");
        Directory.CreateDirectory(seed);
        Git(seed, "init");
        Git(seed, "remote", "add", "origin", bare);
        Git(seed, "fetch", "origin", "main");
        Git(seed, "checkout", "-b", "main", "FETCH_HEAD");
        Git(seed, "config", "user.email", "t@t");
        Git(seed, "config", "user.name", "T");
        File.WriteAllText(Path.Join(seed, file), fileContent ?? content + "\n");
        Git(seed, "add", file);
        Git(seed, "commit", "-m", "remote advance");
        Git(seed, "push", "origin", "HEAD:main");
    }

    private ScmLoopBuiltinTool Tool(StubHttpHandler? http = null)
    {
        if (http is not null) _config.SetAsync("u:u1:github.token", "tok", CancellationToken.None).GetAwaiter().GetResult();
        return new ScmLoopBuiltinTool(_repos,
            new GitHubService(new StubHttpFactory(http ?? new StubHttpHandler()), _config), _config);
    }

    private BuiltinToolContext Ctx(string dir, string chatId = "c1") =>
        new("u1", chatId, "r1", dir, Path.Join(dir, "uploads"));
    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement.Clone();
    private static JsonElement Meta(BuiltinToolResult result) => JsonDocument.Parse(JsonSerializer.Serialize(result.Result!)).RootElement;
    private static string PrJson(string branch) => """{"number":7,"html_url":"https://github.com/acme/repo/pull/7","title":"T","draft":false,"mergeable":true,"head":{"ref":"__BRANCH__","sha":"abc","repo":{"full_name":"acme/repo"}},"base":{"ref":"main"}}""".Replace("__BRANCH__", branch);
    private static string CurrentBranch(string dir) => Git(dir, "rev-parse", "--abbrev-ref", "HEAD").Trim();
    private static void WriteHook(string dir, string content)
    {
        var path = Path.Join(dir, ".git", "hooks", "pre-commit");
        File.WriteAllText(path, content);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserExecute | UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
    private sealed class StubEnv(string contentRoot) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "OpenWebUI.Tests";
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } = new PhysicalFileProvider(contentRoot);
    }

    private static string Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git", args) { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(10_000);
        if (p.ExitCode != 0) throw new InvalidOperationException(output);
        return output;
    }
}
