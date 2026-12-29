using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.ChatTools.Tools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Cobre SPEC-20261227-event-monitor RF-001..004: lifecycle scoped com
/// deadline/caps, posse por run, scrub de conteúdo não-confiável e morte
/// automática no fim da run — nunca canal de exfiltração sem limite.
/// </summary>
[TestFixture]
public sealed class EventMonitorTests
{
    private string _workspace = null!;
    private EventMonitorBuiltinTool _tool = null!;
    private static readonly string[] value = new[] { "event_monitor" };

    [SetUp]
    public void SetUp()
    {
        EventMonitorRegistry.ClearAll();
        _workspace = Path.Combine(Path.GetTempPath(), "evmon-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_workspace);
        _tool = new EventMonitorBuiltinTool();
    }

    [TearDown]
    public void TearDown()
    {
        EventMonitorRegistry.ClearAll();
        try { Directory.Delete(_workspace, recursive: true); } catch { /* best effort */ }
    }

    private static JsonElement StructOf(BuiltinToolResult result) =>
        JsonSerializer.SerializeToElement(result.Result);

    private static BuiltinToolContext Contexto(string runId = "run1") => new(
        "u1", "c1", runId, "/tmp", "/tmp");

    private static JsonElement Args(string json) =>
        JsonDocument.Parse(json).RootElement.Clone();

    private static async Task<string> EspereEventoAsync(
        EventMonitorBuiltinTool tool, string monitorId, long cursor, int tentativas = 40)
    {
        for (var i = 0; i < tentativas; i++)
        {
            var result = await tool.ExecuteAsync(
                Args($$"""{"op":"poll","monitor_id":"{{monitorId}}","cursor":{{cursor}}}"""),
                Contexto(), CancellationToken.None);
            if (!result.Text.Contains("(sem eventos novos)"))
            {
                return result.Text;
            }
            await Task.Delay(100);
        }
        return string.Empty;
    }

    // RF-001/002: lifecycle completo — start publica id, poll entrega linhas
    // como eventos estruturados com cursor e stop encerra.
    [Test]
    public async Task Lifecycle_StartPollStop()
    {
        var start = await _tool.ExecuteAsync(
            Args("""{"op":"start","command":"printf 'linha1\\nlinha2\\n'","deadline_seconds":60}"""),
            Contexto(), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(start.Text, Does.Contain("mon-"), start.Text);
            Assert.That(start.Result, Is.Not.Null);
        }
        var monitorId = StructOf(start).GetProperty("monitorId").GetString()!;

        var texto = await EspereEventoAsync(_tool, monitorId, 0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(texto, Does.Contain("linha1"));
            Assert.That(texto, Does.Contain("linha2"));
            Assert.That(texto, Does.Contain("cursor=2"));
        }

        var stop = await _tool.ExecuteAsync(
            Args($$"""{"op":"stop","monitor_id":"{{monitorId}}"}"""),
            Contexto(), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stop.Text, Does.Contain("encerrado"));
            Assert.That(EventMonitorRegistry.OwnerOf(monitorId), Is.Null, "removido do registry");
        }
    }

    // RF-001: posse — poll/stop de outra run/user é inexistente, nunca vaza.
    [Test]
    public async Task Posse_OutraRunNaoAcessa()
    {
        var start = await _tool.ExecuteAsync(
            Args("""{"op":"start","command":"sleep 30","deadline_seconds":60}"""),
            Contexto(), CancellationToken.None);
        var monitorId = StructOf(start).GetProperty("monitorId").GetString()!;

        var poll = await _tool.ExecuteAsync(
            Args($$"""{"op":"poll","monitor_id":"{{monitorId}}"}"""),
            Contexto("run2"), CancellationToken.None);
        Assert.That(poll.Text, Does.Contain("inexistente"));

        var stopOutro = await _tool.ExecuteAsync(
            Args($$"""{"op":"stop","monitor_id":"{{monitorId}}"}"""),
            Contexto("run2"), CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stopOutro.Text, Does.Contain("inexistente"));
            Assert.That(EventMonitorRegistry.OwnerOf(monitorId), Is.Not.Null,
                "monitor do dono segue vivo");
        }
    }

    // RF-002: cap de buffer — eventos além do limite descartam os antigos
    // com marcador de dropped explícito.
    [Test]
    public async Task CapBuffer_DescartaAntigosComMarcador()
    {
        var linhas = string.Join("\\n", Enumerable.Range(1, EventMonitorRegistry.MaxBufferedEvents + 20).Select(i => $"echo e{i}"));
        var start = await _tool.ExecuteAsync(
            Args($$"""{"op":"start","command":"{{linhas}}","deadline_seconds":60}"""),
            Contexto(), CancellationToken.None);
        var monitorId = StructOf(start).GetProperty("monitorId").GetString()!;

        string texto = string.Empty;
        for (var i = 0; i < 60 && !texto.Contains("dropped="); i++)
        {
            var result = await _tool.ExecuteAsync(
                Args($$"""{"op":"poll","monitor_id":"{{monitorId}}"}"""),
                Contexto(), CancellationToken.None);
            texto = result.Text;
            if (!texto.Contains("status=running"))
            {
                break;
            }
            await Task.Delay(100);
        }
        Assert.That(texto, Does.Contain("dropped="), texto);
    }

    // RF-001: deadline é enforced — processo morre mesmo sem stop.
    [Test]
    public async Task Deadline_MataMonitor()
    {
        var start = await _tool.ExecuteAsync(
            Args("""{"op":"start","command":"sleep 60","deadline_seconds":5}"""),
            Contexto(), CancellationToken.None);
        Assert.That(start.Text, Does.Contain("deadline 5s"), start.Text);
        var monitorId = StructOf(start).GetProperty("monitorId").GetString()!;

        var deadlineHit = false;
        for (var i = 0; i < 60 && !deadlineHit; i++)
        {
            var result = EventMonitorRegistry.Poll(monitorId, 0);
            if (result is null || result.Status is "deadline" or "exited")
            {
                deadlineHit = true;
            }
            else
            {
                await Task.Delay(200);
            }
        }
        Assert.That(deadlineHit, Is.True, "monitor morreu no deadline");
    }

    // RF-004: segredo no output é scrubbed — conteúdo nunca sai íntegro.
    [Test]
    public async Task Output_SegredoScrubbed()
    {
        var segredo = "sk-livekeyabcdef1234567";
        var start = await _tool.ExecuteAsync(
            Args($$"""{"op":"start","command":"echo token={{segredo}}","deadline_seconds":60}"""),
            Contexto(), CancellationToken.None);
        var monitorId = StructOf(start).GetProperty("monitorId").GetString()!;

        var texto = await EspereEventoAsync(_tool, monitorId, 0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(texto, Does.Not.Contain(segredo), "segredo nunca íntegro");
            Assert.That(texto, Does.Not.EqualTo(string.Empty), "evento chegou");
        }
    }

    // RF-001: StopAllForRun encerra todos os monitores da run — o hook do
    // executor garante que nada sobrevive ao fim da execução.
    [Test]
    public async Task StopAllForRun_EncerraTudo()
    {
        var start = await _tool.ExecuteAsync(
            Args("""{"op":"start","command":"sleep 60","deadline_seconds":300}"""),
            Contexto("run-x"), CancellationToken.None);
        var monitorId = StructOf(start).GetProperty("monitorId").GetString()!;
        Assert.That(EventMonitorRegistry.OwnerOf(monitorId), Is.Not.Null);

        EventMonitorRegistry.StopAllForRun("run-x");

        Assert.That(EventMonitorRegistry.OwnerOf(monitorId), Is.Null);
    }

    // RF-003: comando negado pela classificação de risco não vira monitor —
    // o monitor nunca é bypass do shell_exec.
    [Test]
    public async Task ComandoPerigoso_Negado()
    {
        var result = await _tool.ExecuteAsync(
            Args("""{"op":"start","command":"rm -rf /","deadline_seconds":60}"""),
            Contexto(), CancellationToken.None);

        Assert.That(result.Text, Does.Contain("egado"), result.Text);
    }

    // RF-001: validações de contrato — op inválida, command ausente,
    // monitor_id ausente.
    [Test]
    public async Task ValidacoesDeContrato()
    {
        var opInvalida = await _tool.ExecuteAsync(
            Args("""{"op":"bogus"}"""), Contexto(), CancellationToken.None);
        var semCommand = await _tool.ExecuteAsync(
            Args("""{"op":"start"}"""), Contexto(), CancellationToken.None);
        var semId = await _tool.ExecuteAsync(
            Args("""{"op":"poll"}"""), Contexto(), CancellationToken.None);
        var inexistente = await _tool.ExecuteAsync(
            Args("""{"op":"poll","monitor_id":"mon-inexistente"}"""),
            Contexto(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(opInvalida.Text, Does.Contain("start|poll|stop"));
            Assert.That(semCommand.Text, Does.Contain("command"));
            Assert.That(semId.Text, Does.Contain("monitor_id"));
            Assert.That(inexistente.Text, Does.Contain("inexistente"));
        }
    }

    // RF-001: escopo — sem run/chat no contexto, start é recusado (monitores
    // são primitiva de run, não de chamada solta).
    [Test]
    public async Task SemEscopoDeRun_StartRecusado()
    {
        var contextoSemRun = new BuiltinToolContext("u1", null, null, "/tmp", "/tmp");

        var result = await _tool.ExecuteAsync(
            Args("""{"op":"start","command":"echo x","deadline_seconds":60}"""),
            contextoSemRun, CancellationToken.None);

        Assert.That(result.Text, Does.Contain("escopo de run"));
    }

    private async Task<ConfigService> CriarConfigAsync()
    {
        var dbPath = Path.Join(_workspace, "cfg-" + Guid.NewGuid().ToString("N")[..6] + ".db");
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbPath}").Options);
        await DatabaseMigrator.MigrateAsync(db);
        return new ConfigService(db, TestCache.Create());
    }

    // RF-002: metadata de catálogo — contrato de descoberta da tool.
    [Test]
    public void Metadata_CatalogoCompleto()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_tool.Name, Is.EqualTo("event_monitor"));
            Assert.That(_tool.Description, Does.Contain("stdout"));
            Assert.That(_tool.ParametersJson, Does.Contain("start").And.Contains("poll").And.Contains("stop"));
            Assert.That(_tool.Tier, Is.EqualTo(ApprovalTier.Exec));
            Assert.That(_tool.SafeInParallel, Is.True);
        }
    }

    // RF-003: evento acima do cap de bytes é truncado com marcador explícito
    // — nunca buffer ilimitado nem corte invisível.
    [Test]
    public async Task EventoLongo_TruncaComMarcador()
    {
        var longLine = new string('x', 3_000);
        var start = await _tool.ExecuteAsync(
            Args($$"""{"op":"start","command":"echo {{longLine}}","deadline_seconds":30}"""),
            Contexto(), CancellationToken.None);
        var monitorId = StructOf(start).GetProperty("monitorId").GetString()!;

        var texto = await EspereEventoAsync(_tool, monitorId, 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(texto, Does.Contain("[truncated]"));
            Assert.That(texto, Does.Not.Contain(new string('x', 2_100)),
                "linha truncada no cap de bytes por evento");
        }
    }

    // RF-003: cap total de bytes encerra o monitor com marcador terminal —
    // exfiltração por volume vira status explícito.
    [Test]
    public async Task CapTotal_MataMonitorComMarcador()
    {
        // ~35 linhas de 2KB estouram o cap total de 64KB.
        var spam = "i=0; while [ $i -lt 60 ]; do printf '=%.0s' $(seq 1 2000); echo; i=$((i+1)); done";
        var start = await _tool.ExecuteAsync(
            Args($$"""{"op":"start","command":"{{spam}}","deadline_seconds":60}"""),
            Contexto(), CancellationToken.None);
        var monitorId = StructOf(start).GetProperty("monitorId").GetString()!;

        var texto = string.Empty;
        for (var i = 0; i < 60 && !texto.Contains("total byte cap reached"); i++)
        {
            var poll = await _tool.ExecuteAsync(
                Args($$"""{"op":"poll","monitor_id":"{{monitorId}}","cursor":0}"""),
                Contexto(), CancellationToken.None);
            texto = poll.Text;
            if (!texto.Contains("total byte cap reached"))
            {
                await Task.Delay(200);
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(texto, Does.Contain("total byte cap reached"));
            Assert.That(texto, Does.Contain("totalCap=hit"));
        }
    }

    // RF-002: teto de monitores simultâneos por run — o quinto é recusado.
    [Test]
    public async Task LimitePorRun_QuintoMonitorRecusado()
    {
        string? ultimoErro = null;
        var iniciados = 0;
        for (var i = 0; i < 5; i++)
        {
            var start = await _tool.ExecuteAsync(
                Args("""{"op":"start","command":"sleep 20","deadline_seconds":30}"""),
                Contexto(), CancellationToken.None);
            if (start.Text.Contains("iniciado"))
            {
                iniciados++;
            }
            else
            {
                ultimoErro = start.Text;
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(iniciados, Is.EqualTo(4));
            Assert.That(ultimoErro, Does.Contain("limite"));
        }
    }

    // RF-001: stop idempotente falha honesto — segunda parada reporta
    // inexistência em vez de fingir sucesso.
    [Test]
    public async Task StopDuplo_SegundaVezInexistente()
    {
        var start = await _tool.ExecuteAsync(
            Args("""{"op":"start","command":"sleep 30","deadline_seconds":60}"""),
            Contexto(), CancellationToken.None);
        var monitorId = StructOf(start).GetProperty("monitorId").GetString()!;

        var primeiro = await _tool.ExecuteAsync(
            Args($$"""{"op":"stop","monitor_id":"{{monitorId}}"}"""),
            Contexto(), CancellationToken.None);
        var segundo = await _tool.ExecuteAsync(
            Args($$"""{"op":"stop","monitor_id":"{{monitorId}}"}"""),
            Contexto(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(primeiro.Text, Does.Contain("encerrado"));
            Assert.That(segundo.Text, Does.Contain("inexistente"));
        }
    }

    // RF-005 (review SEC-1): com sandbox ativa e sem exclusão explícita do
    // admin, o monitor é recusado — processo de host de vida longa não
    // pode fingir confinamento que não existe.
    [Test]
    public async Task SandboxAtiva_SemExclusao_StartRecusado()
    {
        var config = await CriarConfigAsync();
        await config.SetAsync("Sandbox:Enabled", true, CancellationToken.None);
        var tool = new EventMonitorBuiltinTool(config);

        var result = await tool.ExecuteAsync(
            Args("""{"op":"start","command":"echo x","deadline_seconds":60}"""),
            Contexto(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.True);
            Assert.That(result.Text, Does.Contain("sandbox"));
        }
    }

    // RF-005: admin que exclui event_monitor explicitamente aceita a
    // execução host — mesmo escape hatch documentado das demais tools.
    [Test]
    public async Task SandboxAtiva_ComExclusao_StartPermitido()
    {
        var config = await CriarConfigAsync();
        await config.SetAsync("Sandbox:Enabled", true, CancellationToken.None);
        await config.SetAsync("Sandbox:ExcludedTools", value, CancellationToken.None);
        var tool = new EventMonitorBuiltinTool(config);

        var result = await tool.ExecuteAsync(
            Args("""{"op":"start","command":"echo ok","deadline_seconds":30}"""),
            Contexto(), CancellationToken.None);

        Assert.That(result.Refused, Is.False, result.Text);
    }

    // RF-005 (review SEC-2): git add/commit com arquivo de credenciais é
    // barrado pelo mesmo secret-file-guard do shell_exec.
    [Test]
    public async Task GitAddArquivoSecreto_Recusado()
    {
        var result = await _tool.ExecuteAsync(
            Args("""{"op":"start","command":"git add .env","deadline_seconds":30}"""),
            Contexto(), CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.True);
            Assert.That(result.Text, Does.Contain("secret").Or.Contains("credenciais").Or.Contains(".env"));
        }
    }

    // RF-005 (review SEC-3): commit em branch protegida é barrado pela
    // mesma política do shell_exec.
    [Test]
    public async Task GitCommitBranchProtegida_Recusado()
    {
        // Repo git real em branch "main" — a política default protege main.
        var repo = Path.Join(_workspace, "repo");
        Directory.CreateDirectory(repo);
        await File.WriteAllTextAsync(Path.Join(repo, "seed.txt"), "seed");
        foreach (var cmd in new[] { "init -b main", "config user.email t@t", "config user.name t",
                     "add seed.txt", "commit -m seed" })
        {
            var psi = new System.Diagnostics.ProcessStartInfo("git", cmd)
            {
                WorkingDirectory = repo,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var proc = System.Diagnostics.Process.Start(psi)!;
            await proc.WaitForExitAsync();
        }
        var config = await CriarConfigAsync();
        var tool = new EventMonitorBuiltinTool(config);
        var contextoRepo = new BuiltinToolContext("u1", "c1", "run1", repo, repo);

        var result = await tool.ExecuteAsync(
            Args("""{"op":"start","command":"git commit -m x","deadline_seconds":30}"""),
            contextoRepo, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.True);
            Assert.That(result.Text, Does.Contain("protegida").Or.Contains("protected"));
        }
    }
}
