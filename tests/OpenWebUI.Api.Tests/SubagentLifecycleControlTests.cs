using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Api.Runs;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.ChatTools;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Covers SPEC-20261226-subagent-lifecycle-control: superfície normalizada
/// de lifecycle de subagents, escopo por linhagem/team e transições canônicas.
/// </summary>
public class SubagentLifecycleControlTests
{
    private string _dbPath = null!;
    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Join(Path.GetTempPath(), $"owui-subagent-lifecycle-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        _dbPath = Path.Join(_root, "test.db");
        using var db = NewDb();
        db.Database.EnsureCreated();
    }

    private AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath}").Options);

    private static async Task SeedBaseAsync(AppDbContext db)
    {
        db.Users.Add(new User { Id = "u1", Name = "U1", Email = "u1@t.local" });
        db.Chats.AddRange(
            new Chat { Id = "c-parent", UserId = "u1", Title = "parent title" },
            new Chat { Id = "c-child", UserId = "u1", Title = "child title" },
            new Chat { Id = "c-grand", UserId = "u1", Title = "grand title" },
            new Chat { Id = "c-other", UserId = "u1", Title = "other title" });
        await db.SaveChangesAsync();
    }

    private static ChatRun Run(
        string id, string chatId, string status,
        string? parentRunId = null, long createdAt = 1,
        long? startedAt = null) => new()
        {
            Id = id,
            ChatId = chatId,
            UserId = "u1",
            Model = "m",
            Status = status,
            ParentRunId = parentRunId,
            CreatedAt = createdAt,
            StartedAt = startedAt,
            RequestJson = "{}",
        };

    private static SubagentLifecycleService NewService(
        AppDbContext db, FakeSubagentRunControl control)
    {
        var events = new RunEventWriter(
            db, NullLogger<RunEventWriter>.Instance);
        var runControl = new ChatRunControlService(db, control, events);
        return new SubagentLifecycleService(db, runControl, events);
    }

    /// <summary>Covers RF-002/RF-003: list children usa linhagem transitiva,
    /// ordem determinística e não vaza runs fora da árvore do caller.</summary>
    [Test]
    public async Task List_Children_RetornaDescendentesSemConteudo()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        db.ChatRuns.AddRange(
            Run("r-parent", "c-parent", ChatRunStatus.Running, createdAt: 1, startedAt: 2),
            Run("r-child", "c-child", ChatRunStatus.Running, "r-parent", createdAt: 2, startedAt: 3),
            Run("r-grand", "c-grand", ChatRunStatus.Queued, "r-child", createdAt: 3),
            Run("r-other", "c-other", ChatRunStatus.Running, createdAt: 4, startedAt: 5));
        await db.SaveChangesAsync();

        var items = await NewService(db, new FakeSubagentRunControl()).ListAsync(
            "u1", "r-parent", "c-parent", "children", limit: 20,
            CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(items.Select(i => i.RunId),
                Is.EqualTo(["r-child", "r-grand"]));
            Assert.That(items[0].ParentRunId, Is.EqualTo("r-parent"));
            Assert.That(items[0].Lifecycle, Is.EqualTo("running"));
            Assert.That(items[1].Lifecycle, Is.EqualTo("queued"));
            Assert.That(JsonSerializer.Serialize(items), Does.Not.Contain("child title"),
                "projeção estrutural não deve copiar títulos/conteúdo livre");
        }
    }

    /// <summary>Covers RF-002/RF-003: status só autoriza descendente; uma run
    /// válida do mesmo usuário fora da linhagem/team falha fechado.</summary>
    [Test]
    public async Task Status_RunForaDaLinhagem_FalhaFechado()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        db.ChatRuns.AddRange(
            Run("r-parent", "c-parent", ChatRunStatus.Running, createdAt: 1, startedAt: 2),
            Run("r-child", "c-child", ChatRunStatus.Paused, "r-parent", createdAt: 2, startedAt: 3),
            Run("r-other", "c-other", ChatRunStatus.Running, createdAt: 4, startedAt: 5));
        await db.SaveChangesAsync();
        var service = NewService(db, new FakeSubagentRunControl());

        var child = await service.StatusAsync(
            "u1", "r-parent", "c-parent", "r-child", CancellationToken.None);
        var unrelated = await service.StatusAsync(
            "u1", "r-parent", "c-parent", "r-other", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(child, Is.Not.Null);
            Assert.That(child!.Lifecycle, Is.EqualTo("paused"));
            Assert.That(unrelated, Is.Null);
        }
    }

    /// <summary>Covers RF-002/RF-003: escopo team é explícito e inclui somente
    /// chats do mesmo team, sem incluir a árvore de um team estranho.</summary>
    [Test]
    public async Task List_Team_RestringeAoTeamExplicito()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        var parent = await db.Chats.FirstAsync(c => c.Id == "c-parent");
        var child = await db.Chats.FirstAsync(c => c.Id == "c-child");
        parent.TeamId = parent.Id;
        parent.TeamRole = "leader";
        child.TeamId = parent.Id;
        child.TeamRole = "worker";
        db.ChatRuns.AddRange(
            Run("r-parent", "c-parent", ChatRunStatus.Running, createdAt: 1, startedAt: 2),
            Run("r-child", "c-child", ChatRunStatus.Running, createdAt: 2, startedAt: 3),
            Run("r-other", "c-other", ChatRunStatus.Running, createdAt: 4, startedAt: 5));
        await db.SaveChangesAsync();

        var items = await NewService(db, new FakeSubagentRunControl()).ListAsync(
            "u1", "r-parent", "c-parent", "team", limit: 20,
            CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(items.Select(i => i.RunId), Is.EqualTo(["r-parent", "r-child"]));
            Assert.That(items.Single(i => i.RunId == "r-child").TeamRole, Is.EqualTo("worker"));
            Assert.That(items.Select(i => i.RunId), Does.Not.Contain("r-other"));
        }
    }



    /// <summary>Regression for SEC-1125-0001/RF-002: descendente de chat do
    /// team sem inscrição explícita (`TeamId` nulo) não vira membro implícito
    /// controlável pelo lifecycle.</summary>
    [Test]
    public async Task Status_ChatDescendenteSemTeamIdExplicito_FalhaFechado()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        var parent = await db.Chats.FirstAsync(c => c.Id == "c-parent");
        var other = await db.Chats.FirstAsync(c => c.Id == "c-other");
        parent.TeamId = parent.Id;
        parent.TeamRole = "leader";
        other.ParentChatId = parent.Id;
        other.TeamId = null;
        db.ChatRuns.AddRange(
            Run("r-parent", "c-parent", ChatRunStatus.Running, createdAt: 1, startedAt: 2),
            Run("r-other", "c-other", ChatRunStatus.Running, createdAt: 2, startedAt: 3));
        await db.SaveChangesAsync();
        var service = NewService(db, new FakeSubagentRunControl());

        var item = await service.StatusAsync(
            "u1", "r-parent", "c-parent", "r-other", CancellationToken.None);

        Assert.That(item, Is.Null);
    }

    /// <summary>Covers RF-006: resume de run paused-not-started volta para
    /// queued uma única vez, enfileira uma vez e grava transição com actor/reason
    /// estruturais.</summary>
    [Test]
    public async Task Resume_PausedNotStarted_VoltaParaQueuedEEnfileiraUmaVez()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        db.ChatRuns.Add(Run("r-child", "c-child", ChatRunStatus.Paused,
            "r-parent", createdAt: 2, startedAt: null));
        await db.SaveChangesAsync();
        var control = new FakeSubagentRunControl();
        var events = new RunEventWriter(db, NullLogger<RunEventWriter>.Instance);
        var service = new ChatRunControlService(db, control, events);
        var run = await db.ChatRuns.FirstAsync(r => r.Id == "r-child");

        var result = await service.ResumeAsync(
            run, CancellationToken.None, actor: "system", reason: "subagent_resume");

        var saved = await db.ChatRuns.AsNoTracking().FirstAsync(r => r.Id == "r-child");
        var transition = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == "r-child" && e.Type == RunEventWriter.Types.RunState)
            .SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(ChatRunResumeResult.Queued));
            Assert.That(saved.Status, Is.EqualTo(ChatRunStatus.Queued));
            Assert.That(control.Enqueued, Is.EqualTo(["r-child"]));
            Assert.That(control.Resumed, Is.Empty);
            Assert.That(transition.PayloadJson, Does.Contain("\"actor\":\"system\""));
            Assert.That(transition.PayloadJson, Does.Contain("subagent_resume"));
        }
    }

    /// <summary>Covers RF-006: resume de run paused-started volta para running
    /// e libera o gate in-process sem enfileirar uma nova execução.</summary>
    [Test]
    public async Task Resume_PausedStarted_VoltaParaRunningELiberaGate()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        db.ChatRuns.Add(Run("r-child", "c-child", ChatRunStatus.Paused,
            "r-parent", createdAt: 2, startedAt: 3));
        await db.SaveChangesAsync();
        var control = new FakeSubagentRunControl();
        var events = new RunEventWriter(db, NullLogger<RunEventWriter>.Instance);
        var service = new ChatRunControlService(db, control, events);
        var run = await db.ChatRuns.FirstAsync(r => r.Id == "r-child");

        var result = await service.ResumeAsync(
            run, CancellationToken.None, actor: "system", reason: "subagent_resume");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(ChatRunResumeResult.Running));
            Assert.That(run.Status, Is.EqualTo(ChatRunStatus.Running));
            Assert.That(control.Resumed, Is.EqualTo(["r-child"]));
            Assert.That(control.Enqueued, Is.Empty);
        }
    }

    /// <summary>Covers RF-007: pausa canônica de uma run running aplica o gate
    /// in-process e persiste transição atômica.</summary>
    [Test]
    public async Task Pause_Running_MarcaPausaEAplicaGate()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        db.ChatRuns.Add(Run("r-child", "c-child", ChatRunStatus.Running,
            "r-parent", createdAt: 2, startedAt: 3));
        await db.SaveChangesAsync();
        var control = new FakeSubagentRunControl();
        var events = new RunEventWriter(db, NullLogger<RunEventWriter>.Instance);
        var service = new ChatRunControlService(db, control, events);
        var run = await db.ChatRuns.FirstAsync(r => r.Id == "r-child");

        var result = await service.PauseAsync(
            run, CancellationToken.None, actor: "system", reason: "parent_interrupted");

        var saved = await db.ChatRuns.AsNoTracking().FirstAsync(r => r.Id == "r-child");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(ChatRunPauseResult.Paused));
            Assert.That(saved.Status, Is.EqualTo(ChatRunStatus.Paused));
            Assert.That(control.Paused, Is.EqualTo(["r-child"]));
        }
    }

    /// <summary>Covers RF-005/RF-006: estados terminais não são ressuscitados
    /// nem pausados por operações de lifecycle.</summary>
    [Test]
    public async Task PauseResume_Terminal_NaoMutaRun()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        db.ChatRuns.Add(Run("r-child", "c-child", ChatRunStatus.Completed,
            "r-parent", createdAt: 2, startedAt: 3));
        await db.SaveChangesAsync();
        var control = new FakeSubagentRunControl();
        var events = new RunEventWriter(db, NullLogger<RunEventWriter>.Instance);
        var service = new ChatRunControlService(db, control, events);
        var run = await db.ChatRuns.FirstAsync(r => r.Id == "r-child");

        var pause = await service.PauseAsync(run, CancellationToken.None);
        var resume = await service.ResumeAsync(run, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(pause, Is.EqualTo(ChatRunPauseResult.InvalidState));
            Assert.That(resume, Is.EqualTo(ChatRunResumeResult.InvalidState));
            Assert.That(run.Status, Is.EqualTo(ChatRunStatus.Completed));
            Assert.That(control.Paused, Is.Empty);
            Assert.That(control.Resumed, Is.Empty);
            Assert.That(control.Enqueued, Is.Empty);
        }
    }


    /// <summary>Covers RF-004/RF-008: mensagem para filho running vira steer,
    /// não altera escopo/permissões e o resultado estrutural não ecoa conteúdo.</summary>
    [Test]
    public async Task Message_Running_CriaSteerSemEscalarPermissoes()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        db.ChatRuns.AddRange(
            Run("r-parent", "c-parent", ChatRunStatus.Running, createdAt: 1, startedAt: 2),
            Run("r-child", "c-child", ChatRunStatus.Running, "r-parent", createdAt: 2, startedAt: 3));
        await db.SaveChangesAsync();
        var child = await db.ChatRuns.FirstAsync(r => r.Id == "r-child");
        child.RequestJson = """{"toolIds":["builtin:read_file"],"approvalPreset":"allow-readonly"}""";
        await db.SaveChangesAsync();
        var before = child.RequestJson;
        var control = new FakeSubagentRunControl();
        var service = NewService(db, control);

        var result = await service.MessageAsync(
            "u1", "r-parent", "c-parent", "r-child", "conteúdo secreto da instrução",
            CancellationToken.None);

        Assert.That(result, Is.Not.Null);
        Assert.That(result!.Outcome, Is.EqualTo("steer"));
        var steer = await db.ChatRunSteers.AsNoTracking().SingleAsync();
        var unchanged = await db.ChatRuns.AsNoTracking().FirstAsync(r => r.Id == "r-child");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Outcome, Is.EqualTo("steer"));
            Assert.That(steer.RunId, Is.EqualTo("r-child"));
            Assert.That(steer.Mode, Is.EqualTo("steer"));
            Assert.That(steer.Content, Does.Contain("conteúdo secreto da instrução"));
            Assert.That(unchanged.RequestJson, Is.EqualTo(before));
            Assert.That(JsonSerializer.Serialize(result), Does.Not.Contain("conteúdo secreto"));
        }
    }

    /// <summary>Covers RF-004: alvo paused recebe queue e nunca steer imediato.</summary>
    [Test]
    public async Task Message_Paused_UsaQueue()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        db.ChatRuns.AddRange(
            Run("r-parent", "c-parent", ChatRunStatus.Running, createdAt: 1, startedAt: 2),
            Run("r-child", "c-child", ChatRunStatus.Paused, "r-parent", createdAt: 2, startedAt: 3));
        await db.SaveChangesAsync();

        var result = await NewService(db, new FakeSubagentRunControl()).MessageAsync(
            "u1", "r-parent", "c-parent", "r-child", "continue",
            CancellationToken.None);

        var steer = await db.ChatRunSteers.AsNoTracking().SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result!.Outcome, Is.EqualTo("queue"));
            Assert.That(steer.Mode, Is.EqualTo("queue"));
            Assert.That(steer.Status, Is.EqualTo("pending"));
        }
    }

    /// <summary>Covers RF-004: alvo interrupted/não ativo recebe mensagem durável
    /// bounded para a próxima continuação; target terminal não recebe nada.</summary>
    [Test]
    public async Task Message_Interrupted_CriaDuravelETerminalNaoRecebe()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        db.ChatRuns.AddRange(
            Run("r-parent", "c-parent", ChatRunStatus.Running, createdAt: 1, startedAt: 2),
            Run("r-child", "c-child", ChatRunStatus.Interrupted, "r-parent", createdAt: 2, startedAt: 3),
            Run("r-done", "c-grand", ChatRunStatus.Completed, "r-parent", createdAt: 3, startedAt: 4));
        await db.SaveChangesAsync();
        var service = NewService(db, new FakeSubagentRunControl());

        var interrupted = await service.MessageAsync(
            "u1", "r-parent", "c-parent", "r-child", "retome por aqui",
            CancellationToken.None);
        var terminal = await service.MessageAsync(
            "u1", "r-parent", "c-parent", "r-done", "não entregue",
            CancellationToken.None);

        var durable = await db.ChatMessages.AsNoTracking().SingleOrDefaultAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(interrupted!.Outcome, Is.EqualTo("durable"));
            Assert.That(durable, Is.Not.Null);
            Assert.That(durable!.ChatId, Is.EqualTo("c-child"));
            Assert.That(durable.Role, Is.EqualTo("user"));
            Assert.That(durable.Content, Does.Contain("retome por aqui"));
            Assert.That(terminal!.Outcome, Is.EqualTo("not_deliverable"));
            Assert.That(JsonSerializer.Serialize(interrupted), Does.Not.Contain("retome por aqui"));
        }
    }

    /// <summary>Covers RF-005: cancel running delega ao token canônico; cancel
    /// queued faz transição stopped uma única vez com actor/reason da control plane.</summary>
    [Test]
    public async Task Cancel_RunningEQueued_UsaSemanticaCanonica()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        db.ChatRuns.AddRange(
            Run("r-parent", "c-parent", ChatRunStatus.Running, createdAt: 1, startedAt: 2),
            Run("r-running", "c-child", ChatRunStatus.Running, "r-parent", createdAt: 2, startedAt: 3),
            Run("r-queued", "c-grand", ChatRunStatus.Queued, "r-parent", createdAt: 3));
        await db.SaveChangesAsync();
        var control = new FakeSubagentRunControl();
        var service = NewService(db, control);

        var running = await service.CancelAsync(
            "u1", "r-parent", "c-parent", "r-running", CancellationToken.None);
        var queued = await service.CancelAsync(
            "u1", "r-parent", "c-parent", "r-queued", CancellationToken.None);

        var savedQueued = await db.ChatRuns.AsNoTracking().FirstAsync(r => r.Id == "r-queued");
        var transition = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.RunId == "r-queued" && e.Type == RunEventWriter.Types.RunState)
            .SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(running!.Outcome, Is.EqualTo("stop_requested"));
            Assert.That(control.Stopped, Is.EqualTo(["r-running"]));
            Assert.That(queued!.Outcome, Is.EqualTo("stopped"));
            Assert.That(savedQueued.Status, Is.EqualTo(ChatRunStatus.Stopped));
            Assert.That(transition.PayloadJson, Does.Contain("subagent_cancel"));
        }
    }

    /// <summary>Covers RF-006: resume autorizado usa a transição canônica e
    /// resume de terminal não ressuscita a run.</summary>
    [Test]
    public async Task Resume_AutorizadoUsaCanonicoETerminalNaoRessuscita()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        db.ChatRuns.AddRange(
            Run("r-parent", "c-parent", ChatRunStatus.Running, createdAt: 1, startedAt: 2),
            Run("r-paused", "c-child", ChatRunStatus.Paused, "r-parent", createdAt: 2),
            Run("r-done", "c-grand", ChatRunStatus.Completed, "r-parent", createdAt: 3, startedAt: 4));
        await db.SaveChangesAsync();
        var control = new FakeSubagentRunControl();
        var service = NewService(db, control);

        var resumed = await service.ResumeAsync(
            "u1", "r-parent", "c-parent", "r-paused", CancellationToken.None);
        var terminal = await service.ResumeAsync(
            "u1", "r-parent", "c-parent", "r-done", CancellationToken.None);

        var saved = await db.ChatRuns.AsNoTracking().FirstAsync(r => r.Id == "r-paused");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resumed!.Outcome, Is.EqualTo("queued"));
            Assert.That(saved.Status, Is.EqualTo(ChatRunStatus.Queued));
            Assert.That(control.Enqueued, Is.EqualTo(["r-paused"]));
            Assert.That(terminal!.Outcome, Is.EqualTo("terminal"));
        }
    }


    /// <summary>Covers RF-007/AC-14: parent failed/stopped estaciona filhos
    /// ativos diretos como paused com transições duráveis; filho terminal não
    /// é ressuscitado e parent completed não estaciona background detachado.</summary>
    [Test]
    public async Task ParkActiveChildren_ParentInterrompido_PausaSomenteAtivos()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        db.ChatRuns.AddRange(
            Run("r-parent", "c-parent", ChatRunStatus.Stopped, createdAt: 1, startedAt: 2),
            Run("r-queued", "c-child", ChatRunStatus.Queued, "r-parent", createdAt: 2),
            Run("r-running", "c-grand", ChatRunStatus.Running, "r-parent", createdAt: 3, startedAt: 4),
            Run("r-done", "c-other", ChatRunStatus.Completed, "r-parent", createdAt: 4, startedAt: 5));
        await db.SaveChangesAsync();
        var control = new FakeSubagentRunControl();
        var service = NewService(db, control);

        var parked = await service.ParkActiveChildrenAsync("r-parent", CancellationToken.None);

        var statuses = await db.ChatRuns.AsNoTracking()
            .Where(r => r.ParentRunId == "r-parent")
            .OrderBy(r => r.Id)
            .Select(r => new { r.Id, r.Status })
            .ToListAsync();
        var transitions = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.Type == RunEventWriter.Types.RunState)
            .ToListAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parked.Select(p => p.Outcome), Is.All.EqualTo("paused"));
            Assert.That(statuses.Single(s => s.Id == "r-queued").Status, Is.EqualTo(ChatRunStatus.Paused));
            Assert.That(statuses.Single(s => s.Id == "r-running").Status, Is.EqualTo(ChatRunStatus.Paused));
            Assert.That(statuses.Single(s => s.Id == "r-done").Status, Is.EqualTo(ChatRunStatus.Completed));
            Assert.That(control.Paused, Is.EqualTo(["r-running"]));
            Assert.That(transitions, Has.Count.EqualTo(2));
            Assert.That(transitions.Select(t => t.PayloadJson), Has.All.Contains("parent_interrupted"));
        }
    }

    /// <summary>Covers RF-007/AC-15: parent completed é compatível com
    /// delegate wait=false e não estaciona filhos background somente por completar.</summary>
    [Test]
    public async Task ParkActiveChildren_ParentCompleted_NaoEstacionaFilhos()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        db.ChatRuns.AddRange(
            Run("r-parent", "c-parent", ChatRunStatus.Completed, createdAt: 1, startedAt: 2),
            Run("r-child", "c-child", ChatRunStatus.Running, "r-parent", createdAt: 2, startedAt: 3));
        await db.SaveChangesAsync();
        var service = NewService(db, new FakeSubagentRunControl());

        var parked = await service.ParkActiveChildrenAsync("r-parent", CancellationToken.None);

        var child = await db.ChatRuns.AsNoTracking().FirstAsync(r => r.Id == "r-child");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parked, Is.Empty);
            Assert.That(child.Status, Is.EqualTo(ChatRunStatus.Running));
        }
    }



    /// <summary>Covers RF-001/RF-004 edge: mensagem acima de 4000 chars é
    /// truncada na fronteira durável; resultado e telemetria continuam sem eco.</summary>
    [Test]
    public async Task Message_MaiorQue4000_TruncaSemEchoar()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        db.ChatRuns.AddRange(
            Run("r-parent", "c-parent", ChatRunStatus.Running, createdAt: 1, startedAt: 2),
            Run("r-child", "c-child", ChatRunStatus.Running, "r-parent", createdAt: 2, startedAt: 3));
        await db.SaveChangesAsync();
        var service = NewService(db, new FakeSubagentRunControl());
        var message = new string('x', 4200);

        var result = await service.MessageAsync(
            "u1", "r-parent", "c-parent", "r-child", message, CancellationToken.None);

        var steer = await db.ChatRunSteers.AsNoTracking().SingleAsync();
        var lifecycle = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.Type == "subagent_lifecycle").SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.Not.Null);
            Assert.That(steer.Content, Has.Length.EqualTo("subagent c-parent: ".Length + 4000));
            Assert.That(steer.Content.EndsWith(new string('x', 100), StringComparison.Ordinal), Is.True);
            Assert.That(lifecycle.PayloadJson, Does.Not.Contain("xxxx"));
        }
    }

    /// <summary>Covers RF-003 edge: metadata de isolamento corrompida é
    /// tolerada e simplesmente omitida da projeção estrutural.</summary>
    [Test]
    public async Task Status_MetaJsonCorrompido_OmiteIsolamentoSemFalhar()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        var child = Run("r-child", "c-child", ChatRunStatus.Running, "r-parent", createdAt: 2, startedAt: 3);
        child.MetaJson = "{not-json";
        db.ChatRuns.AddRange(
            Run("r-parent", "c-parent", ChatRunStatus.Running, createdAt: 1, startedAt: 2),
            child);
        await db.SaveChangesAsync();
        var service = NewService(db, new FakeSubagentRunControl());

        var item = await service.StatusAsync(
            "u1", "r-parent", "c-parent", "r-child", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(item, Is.Not.Null);
            Assert.That(item!.IsolationKind, Is.Null);
            Assert.That(item.RunId, Is.EqualTo("r-child"));
        }
    }

    /// <summary>Covers RF-001/RF-003: a tool normalizada devolve payload
    /// estrutural bounded para list, sem conteúdo de chat/resultado.</summary>
    [Test]
    public async Task Tool_List_RetornaPayloadEstruturalSemConteudo()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        db.ChatRuns.AddRange(
            Run("r-parent", "c-parent", ChatRunStatus.Running, createdAt: 1, startedAt: 2),
            Run("r-child", "c-child", ChatRunStatus.Running, "r-parent", createdAt: 2, startedAt: 3));
        await db.SaveChangesAsync();
        var service = NewService(db, new FakeSubagentRunControl());
        var tool = new SubagentManageBuiltinTool(service);

        var result = await tool.ExecuteAsync(
            JsonDocument.Parse("""{"operation":"list"}""").RootElement,
            new BuiltinToolContext("u1", "c-parent", "r-parent", "/tmp/w", "/tmp/u"),
            CancellationToken.None);

        var payload = JsonSerializer.Serialize(result.Result);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.False);
            Assert.That(payload, Does.Contain("r-child"));
            Assert.That(payload, Does.Contain("\"operation\":\"list\""));
            Assert.That(payload, Does.Contain("\"ChatId\":\"c-child\""));
            Assert.That(payload, Does.Contain("\"CreatedAt\""));
            Assert.That(payload, Does.Contain("\"CompletedAt\""));
            Assert.That(payload, Does.Contain("\"TeamId\""));
            Assert.That(payload, Does.Contain("\"IsolationKind\""));
            Assert.That(payload, Does.Not.Contain("child title"));
            Assert.That(result.Text, Does.Not.Contain("child title"));
        }
    }

    /// <summary>Covers RF-002: a tool falha fechado para target fora da
    /// linhagem/team com código estrutural seguro.</summary>
    [Test]
    public async Task Tool_Status_ForaDeEscopo_FalhaFechado()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        db.ChatRuns.AddRange(
            Run("r-parent", "c-parent", ChatRunStatus.Running, createdAt: 1, startedAt: 2),
            Run("r-other", "c-other", ChatRunStatus.Running, createdAt: 2, startedAt: 3));
        await db.SaveChangesAsync();
        var service = NewService(db, new FakeSubagentRunControl());
        var tool = new SubagentManageBuiltinTool(service);

        var result = await tool.ExecuteAsync(
            JsonDocument.Parse("""{"operation":"status","run_id":"r-other"}""").RootElement,
            new BuiltinToolContext("u1", "c-parent", "r-parent", "/tmp/w", "/tmp/u"),
            CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.True);
            Assert.That(result.ErrorCode, Is.EqualTo("subagent_forbidden"));
            Assert.That(result.ErrorRetryable, Is.False);
            Assert.That(JsonSerializer.Serialize(result.Result), Does.Not.Contain("c-other"));
        }
    }

    /// <summary>Covers RF-004/RF-008: execução de message na tool não copia o
    /// conteúdo enviado para texto, payload ou evento lifecycle.</summary>
    [Test]
    public async Task Tool_Message_NaoEchoaConteudoEmResultadoOuEvento()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        db.ChatRuns.AddRange(
            Run("r-parent", "c-parent", ChatRunStatus.Running, createdAt: 1, startedAt: 2),
            Run("r-child", "c-child", ChatRunStatus.Running, "r-parent", createdAt: 2, startedAt: 3));
        await db.SaveChangesAsync();
        var service = NewService(db, new FakeSubagentRunControl());
        var tool = new SubagentManageBuiltinTool(service);

        var result = await tool.ExecuteAsync(
            JsonDocument.Parse("""{"operation":"message","run_id":"r-child","message":"segredo operacional"}""").RootElement,
            new BuiltinToolContext("u1", "c-parent", "r-parent", "/tmp/w", "/tmp/u"),
            CancellationToken.None);

        var lifecycle = await db.ChatRunEvents.AsNoTracking()
            .Where(e => e.Type == "subagent_lifecycle")
            .SingleAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Refused, Is.False);
            Assert.That(result.Text, Does.Not.Contain("segredo operacional"));
            Assert.That(JsonSerializer.Serialize(result.Result), Does.Not.Contain("segredo operacional"));
            Assert.That(lifecycle.PayloadJson, Does.Not.Contain("segredo operacional"));
        }
    }

    /// <summary>Covers RF-001: argumentos inválidos da tool falham fechado
    /// com código estrutural antes de qualquer mutação lifecycle.</summary>
    [Test]
    public async Task Tool_InvalidArgs_FalhamFechadoSemExecutarOperacao()
    {
        await using var db = NewDb();
        var service = NewService(db, new FakeSubagentRunControl());
        var tool = new SubagentManageBuiltinTool(service);
        var context = new BuiltinToolContext("u1", "c-parent", "r-parent", "/tmp/w", "/tmp/u");
        string[] cases =
        [
            """{}""",
            """{"operation":"bad"}""",
            """{"operation":"list","scope":"bad"}""",
            """{"operation":"status"}""",
            """{"operation":"message","run_id":"r-child"}""",
            """{"operation":"message","run_id":"r-child","message":" "}""",
            """{"operation":"cancel"}""",
            """{"operation":"resume"}""",
        ];

        foreach (var arguments in cases)
        {
            using var doc = JsonDocument.Parse(arguments);
            var result = await tool.ExecuteAsync(
                doc.RootElement, context, CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Refused, Is.True, arguments);
                Assert.That(result.ErrorCode, Is.EqualTo("subagent_invalid_args"), arguments);
                Assert.That(result.ErrorRetryable, Is.False, arguments);
            }
        }
    }

    /// <summary>Covers RF-005/RF-006: a tool despacha cancel/resume canônicos
    /// e mantém forbidden estrutural para alvos fora de escopo.</summary>
    [Test]
    public async Task Tool_CancelEResume_ExecutamEFalhamFechado()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        db.ChatRuns.AddRange(
            Run("r-parent", "c-parent", ChatRunStatus.Running, createdAt: 1, startedAt: 2),
            Run("r-cancel", "c-child", ChatRunStatus.Running, "r-parent", createdAt: 2, startedAt: 3),
            Run("r-resume", "c-grand", ChatRunStatus.Paused, "r-parent", createdAt: 3),
            Run("r-other", "c-other", ChatRunStatus.Running, createdAt: 4, startedAt: 5));
        await db.SaveChangesAsync();
        var control = new FakeSubagentRunControl();
        var tool = new SubagentManageBuiltinTool(NewService(db, control));
        var context = new BuiltinToolContext("u1", "c-parent", "r-parent", "/tmp/w", "/tmp/u");

        using var cancelArgs = JsonDocument.Parse(
            """{"operation":"cancel","run_id":"r-cancel"}""");
        var cancel = await tool.ExecuteAsync(cancelArgs.RootElement, context, CancellationToken.None);
        using var resumeArgs = JsonDocument.Parse(
            """{"operation":"resume","run_id":"r-resume"}""");
        var resume = await tool.ExecuteAsync(resumeArgs.RootElement, context, CancellationToken.None);
        using var forbiddenCancelArgs = JsonDocument.Parse(
            """{"operation":"cancel","run_id":"r-other"}""");
        var forbiddenCancel = await tool.ExecuteAsync(
            forbiddenCancelArgs.RootElement, context, CancellationToken.None);
        using var forbiddenResumeArgs = JsonDocument.Parse(
            """{"operation":"resume","run_id":"r-other"}""");
        var forbiddenResume = await tool.ExecuteAsync(
            forbiddenResumeArgs.RootElement, context, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cancel.Refused, Is.False);
            Assert.That(JsonSerializer.Serialize(cancel.Result), Does.Contain("stop_requested"));
            Assert.That(resume.Refused, Is.False);
            Assert.That(JsonSerializer.Serialize(resume.Result), Does.Contain("queued"));
            Assert.That(forbiddenCancel.ErrorCode, Is.EqualTo("subagent_forbidden"));
            Assert.That(forbiddenResume.ErrorCode, Is.EqualTo("subagent_forbidden"));
            Assert.That(control.Stopped, Is.EqualTo(["r-cancel"]));
            Assert.That(control.Enqueued, Is.EqualTo(["r-resume"]));
        }
    }

    /// <summary>Covers RF-002: ids ausentes, target igual ao caller, target
    /// inexistente e team inexistente colapsam em fail-closed estrutural.</summary>
    [Test]
    public async Task Lifecycle_EntradasInvalidasOuForaDeEscopo_FalhamFechado()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        db.ChatRuns.AddRange(
            Run("r-parent", "c-parent", ChatRunStatus.Running, createdAt: 1, startedAt: 2),
            Run("r-other", "c-other", ChatRunStatus.Running, createdAt: 2, startedAt: 3));
        await db.SaveChangesAsync();
        var service = NewService(db, new FakeSubagentRunControl());

        var withoutRun = await service.ListAsync(
            "u1", null, "c-parent", "children", null, CancellationToken.None);
        var withoutChat = await service.ListAsync(
            "u1", "r-parent", null, "children", null, CancellationToken.None);
        var withoutTeam = await service.ListAsync(
            "u1", "r-parent", "c-parent", "team", null, CancellationToken.None);
        var nullCaller = await service.StatusAsync(
            "u1", null, "c-parent", "r-other", CancellationToken.None);
        var sameRun = await service.StatusAsync(
            "u1", "r-parent", "c-parent", "r-parent", CancellationToken.None);
        var missing = await service.StatusAsync(
            "u1", "r-parent", "c-parent", "r-missing", CancellationToken.None);
        var message = await service.MessageAsync(
            "u1", "r-parent", "c-parent", "r-other", "x", CancellationToken.None);
        var cancel = await service.CancelAsync(
            "u1", "r-parent", "c-parent", "r-other", CancellationToken.None);
        var resume = await service.ResumeAsync(
            "u1", "r-parent", "c-parent", "r-other", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(withoutRun, Is.Empty);
            Assert.That(withoutChat, Is.Empty);
            Assert.That(withoutTeam, Is.Empty);
            Assert.That(nullCaller, Is.Null);
            Assert.That(sameRun, Is.Null);
            Assert.That(missing, Is.Null);
            Assert.That(message, Is.Null);
            Assert.That(cancel, Is.Null);
            Assert.That(resume, Is.Null);
        }
    }

    /// <summary>Covers RF-006: resume é idempotente para run ativa e não
    /// ressuscita run terminal.</summary>
    [Test]
    public async Task Resume_ActiveETerminal_RetornaOutcomesSemMutar()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        db.ChatRuns.AddRange(
            Run("r-parent", "c-parent", ChatRunStatus.Running, createdAt: 1, startedAt: 2),
            Run("r-active", "c-child", ChatRunStatus.Running, "r-parent", createdAt: 2, startedAt: 3),
            Run("r-done", "c-grand", ChatRunStatus.Completed, "r-parent", createdAt: 3, startedAt: 4));
        await db.SaveChangesAsync();
        var service = NewService(db, new FakeSubagentRunControl());

        var active = await service.ResumeAsync(
            "u1", "r-parent", "c-parent", "r-active", CancellationToken.None);
        var terminal = await service.ResumeAsync(
            "u1", "r-parent", "c-parent", "r-done", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(active?.Outcome, Is.EqualTo("already_active"));
            Assert.That(terminal?.Outcome, Is.EqualTo("terminal"));
        }
    }

    /// <summary>Covers RF-002: ciclos de parentesco são cortados pelo
    /// traversal bounded e falham fechado.</summary>
    [Test]
    public async Task Status_CicloDeLinhagem_FalhaFechado()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        db.ChatRuns.AddRange(
            Run("r-parent", "c-parent", ChatRunStatus.Running, createdAt: 1, startedAt: 2),
            Run("r-a", "c-child", ChatRunStatus.Running, "r-b", createdAt: 2, startedAt: 3),
            Run("r-b", "c-grand", ChatRunStatus.Running, "r-a", createdAt: 3, startedAt: 4));
        await db.SaveChangesAsync();
        var service = NewService(db, new FakeSubagentRunControl());

        var item = await service.StatusAsync(
            "u1", "r-parent", "c-parent", "r-a", CancellationToken.None);

        Assert.That(item, Is.Null);
    }

    /// <summary>Covers RF-003: metadata de isolamento inválida ou desconhecida
    /// é omitida; apenas kinds da matriz formal são projetados.</summary>
    [Test]
    public async Task Status_MetaJsonVariantes_ProjetaApenasKindValido()
    {
        await using var db = NewDb();
        await SeedBaseAsync(db);
        var valid = Run("r-valid", "c-child", ChatRunStatus.Running, "r-parent", createdAt: 2, startedAt: 3);
        valid.MetaJson = """{"subagentIsolation":{"kind":"fork"}}""";
        var unknown = Run("r-unknown", "c-grand", ChatRunStatus.Running, "r-parent", createdAt: 3, startedAt: 4);
        unknown.MetaJson = """{"subagentIsolation":{"kind":"unknown"}}""";
        var missing = Run("r-missing", "c-other", ChatRunStatus.Completed, "r-parent", createdAt: 4, startedAt: 5);
        missing.MetaJson = """{"subagentIsolation":{}}""";
        db.ChatRuns.AddRange(
            Run("r-parent", "c-parent", ChatRunStatus.Running, createdAt: 1, startedAt: 2),
            valid, unknown, missing);
        await db.SaveChangesAsync();
        var service = NewService(db, new FakeSubagentRunControl());

        var validItem = await service.StatusAsync(
            "u1", "r-parent", "c-parent", "r-valid", CancellationToken.None);
        var unknownItem = await service.StatusAsync(
            "u1", "r-parent", "c-parent", "r-unknown", CancellationToken.None);
        var missingItem = await service.StatusAsync(
            "u1", "r-parent", "c-parent", "r-missing", CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(validItem?.IsolationKind, Is.EqualTo("fork"));
            Assert.That(unknownItem?.IsolationKind, Is.Null);
            Assert.That(missingItem?.IsolationKind, Is.Null);
            Assert.That(missingItem?.Lifecycle, Is.EqualTo("terminal"));
        }
    }

    /// <summary>Covers RF-003/RF-007: helper do gate dinâmico reconhece somente
    /// list/status como leitura; mutações seguem o pipeline normal de aprovação.</summary>
    [Test]
    public void ReadOnlyGate_ApenasListStatusSaoLivres()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(SubagentManageBuiltinTool.IsReadOnlyOperation(
                """{"operation":"list"}"""), Is.True);
            Assert.That(SubagentManageBuiltinTool.IsReadOnlyOperation(
                """{"operation":"status","run_id":"r"}"""), Is.True);
            Assert.That(SubagentManageBuiltinTool.IsReadOnlyOperation(
                """{"operation":"message","run_id":"r","message":"x"}"""), Is.False);
            Assert.That(SubagentManageBuiltinTool.IsReadOnlyOperation(
                """{"operation":"cancel","run_id":"r"}"""), Is.False);
            Assert.That(SubagentManageBuiltinTool.IsReadOnlyOperation(
                """{"operation":"resume","run_id":"r"}"""), Is.False);
            Assert.That(SubagentManageBuiltinTool.IsReadOnlyOperation("not-json"), Is.False);
        }
    }

    private sealed class FakeSubagentRunControl : ISubagentRunControl
    {
        public List<string> Stopped { get; } = [];
        public List<string> Paused { get; } = [];
        public List<string> Resumed { get; } = [];
        public List<string> Enqueued { get; } = [];

        public bool TryStop(string runId)
        {
            Stopped.Add(runId);
            return true;
        }

        public void Pause(string runId) => Paused.Add(runId);
        public void Resume(string runId) => Resumed.Add(runId);

        public bool Enqueue(string runId)
        {
            Enqueued.Add(runId);
            return true;
        }
    }
}
