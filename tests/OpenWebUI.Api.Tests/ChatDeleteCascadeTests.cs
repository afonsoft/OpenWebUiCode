using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Api.Endpoints;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261201-chat-delete-cascade: DELETE do chat apaga os filhos
/// delegados (ParentChatId) em cascata — meta deletada, disco e
/// histórico — sem órfãos, e o delete é idempotente sob concorrência
/// (sem UNIQUE violation no meta nem DbUpdateConcurrencyException).
/// </summary>
[TestFixture, IsolateEnvironment]
public class ChatDeleteCascadeTests
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;
    private static readonly string[] Expected = new[] { "outro", "sem chat" };

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-cascade-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", $"Data Source={_dbPath}");
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();

        var admin = await SignUpAsync("Admin", "admin@cascade.local", "senha123");
        UseToken(admin.Token);
        var config = AdminConfig.Default with { DefaultUserRole = "user" };
        var updated = await _client.PostAsJsonAsync("/api/v1/auths/admin/config", config);
        Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await updated.Content.ReadAsStringAsync());
        _client.DefaultRequestHeaders.Authorization = null;
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _client.Dispose();
        _factory.Dispose();
        if (File.Exists(_dbPath))
        {
            TestInfra.DeleteDb(_dbPath);
        }
    }

    private async Task<AuthResponse> SignUpAsync(string name, string email, string password)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/auths/signup", new SignUpRequest(name, email, password));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private void UseToken(string token) =>
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

    private async Task<ChatResponse> CriarChatAsync(string titulo)
    {
        var created = await _client.PostAsJsonAsync(
            "/api/v1/chats/", new ChatUpsertRequest(titulo, ["llama3"], []));
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<ChatResponse>())!;
    }

    /// <summary>Semeia um chat direto no banco (filho delegado de um pai).</summary>
    private async Task<Chat> SeedChatAsync(
        string userId, string? parentChatId, string titulo)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var chat = new Chat
        {
            UserId = userId,
            ParentChatId = parentChatId,
            Title = titulo,
            ModelsJson = "[\"llama3\"]",
            Mode = "build",
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Chats.Add(chat);
        await db.SaveChangesAsync();
        return chat;
    }

    private async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> action)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await action(db);
    }

    private async Task WithDbAsync(Func<AppDbContext, Task> action)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await action(db);
    }

    // ---------------- RF-001: cascata de descendentes ----------------

    [Test]
    public async Task Delete_PaiComFilhosENeto_DeletaFamiliaInteira()
    {
        var auth = await SignUpAsync("Casc", "casc@cascade.local", "senha123");
        UseToken(auth.Token);
        var pai = await CriarChatAsync("Pai");
        var filhoA = await SeedChatAsync(auth.User.Id, pai.Id, "delegado: A");
        var filhoB = await SeedChatAsync(auth.User.Id, pai.Id, "delegado: B");
        var neto = await SeedChatAsync(auth.User.Id, filhoA.Id, "delegado: neto");

        var deleted = await _client.DeleteAsync($"/api/v1/chats/{pai.Id}");
        Assert.That(deleted.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await deleted.Content.ReadAsStringAsync());

        // Nem o pai, nem filhos, nem o neto podem sobrar.
        var restantes = await WithDbAsync(db => db.Chats
            .Where(c => c.UserId == auth.User.Id).Select(c => c.Id).ToListAsync());
        Assert.That(restantes, Is.Empty);

        // Todos ganham meta "deleted" — analytics cobre a família inteira.
        var metas = await WithDbAsync(db => db.ChatArchiveMetas
            .Where(m => m.UserId == auth.User.Id)
            .ToDictionaryAsync(m => m.ChatId, m => m.Status));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(metas.Keys, Is.EquivalentTo(new[] { pai.Id, filhoA.Id, filhoB.Id, neto.Id }));
            Assert.That(metas.Values, Has.All.EqualTo("deleted"));
        }
    }

    [Test]
    public async Task Delete_Filho_PaiSobrevive()
    {
        var auth = await SignUpAsync("Filho", "filho@cascade.local", "senha123");
        UseToken(auth.Token);
        var pai = await CriarChatAsync("Pai");
        var filho = await SeedChatAsync(auth.User.Id, pai.Id, "delegado: único");

        var deleted = await _client.DeleteAsync($"/api/v1/chats/{filho.Id}");
        Assert.That(deleted.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var restantes = await WithDbAsync(db => db.Chats
            .Where(c => c.UserId == auth.User.Id).Select(c => c.Id).ToListAsync());
        Assert.That(restantes, Is.EquivalentTo(new[] { pai.Id }));
    }

    // ---------------- RF-002: histórico pesado dos filhos é purgado ----------------

    [Test]
    public async Task Delete_PaiComFilhoComRuns_PurgaHistoricoDoFilho()
    {
        var auth = await SignUpAsync("Purge", "purge@cascade.local", "senha123");
        UseToken(auth.Token);
        var pai = await CriarChatAsync("Pai");
        var filho = await SeedChatAsync(auth.User.Id, pai.Id, "delegado: com run");

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await WithDbAsync(async db =>
        {
            var run = new ChatRun
            {
                ChatId = filho.Id, UserId = auth.User.Id, Model = "llama3",
                Status = ChatRunStatus.Completed, RequestJson = "{}",
                CreatedAt = now, CompletedAt = now,
            };
            db.ChatRuns.Add(run);
            db.ChatRunEvents.Add(new ChatRunEvent
            {
                RunId = run.Id, Seq = 1, Type = "note",
                PayloadJson = "{}", CreatedAt = now,
            });
            db.ChatRunSteers.Add(new ChatRunSteer
            {
                RunId = run.Id, ChatId = filho.Id,
                Content = "steer", Timestamp = now,
            });
            db.ChatMessages.Add(new ChatMessage
            {
                ChatId = filho.Id, Role = "user",
                Content = "trabalhe", Position = 0, Timestamp = now,
            });
            await db.SaveChangesAsync();
        });

        var deleted = await _client.DeleteAsync($"/api/v1/chats/{pai.Id}");
        Assert.That(deleted.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var sobras = await WithDbAsync(async db => new
        {
            Runs = await db.ChatRuns.CountAsync(r => r.ChatId == filho.Id),
            Events = await db.ChatRunEvents.CountAsync(
                e => db.ChatRuns.Where(r => r.ChatId == filho.Id)
                    .Select(r => r.Id).Contains(e.RunId)),
            Steers = await db.ChatRunSteers.CountAsync(s => s.ChatId == filho.Id),
            Msgs = await db.ChatMessages.CountAsync(m => m.ChatId == filho.Id),
        });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sobras.Runs, Is.Zero);
            Assert.That(sobras.Events, Is.Zero);
            Assert.That(sobras.Steers, Is.Zero);
            Assert.That(sobras.Msgs, Is.Zero);
        }
    }

    // ---------------- RF-009: notificações do feed ----------------

    [Test]
    public async Task Delete_PaiComFilho_RemoveNotificacoesDaFamiliaEPreservaOutras()
    {
        var auth = await SignUpAsync("Notif", "notif@cascade.local", "senha123");
        UseToken(auth.Token);
        var pai = await CriarChatAsync("Pai notificações");
        var filho = await SeedChatAsync(auth.User.Id, pai.Id, "delegado: notificações");
        var outro = await CriarChatAsync("Outro chat");

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await WithDbAsync(async db =>
        {
            db.Notifications.AddRange(
                new Notification
                {
                    UserId = auth.User.Id, Kind = "run.completed",
                    Title = "pai", Link = $"/c/{pai.Id}", CreatedAt = now,
                },
                new Notification
                {
                    UserId = auth.User.Id, Kind = "run.failed",
                    Title = "filho", Link = $"/c/{filho.Id}",
                    ReadAt = now, CreatedAt = now + 1,
                },
                new Notification
                {
                    UserId = auth.User.Id, Kind = "run.completed",
                    Title = "outro", Link = $"/c/{outro.Id}", CreatedAt = now + 2,
                },
                new Notification
                {
                    UserId = auth.User.Id, Kind = "automation.reminder",
                    Title = "sem chat", Body = "lembrete", CreatedAt = now + 3,
                });
            await db.SaveChangesAsync();
        });

        var deleted = await _client.DeleteAsync($"/api/v1/chats/{pai.Id}");
        Assert.That(deleted.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await deleted.Content.ReadAsStringAsync());

        var restantes = await WithDbAsync(db => db.Notifications
            .Where(n => n.UserId == auth.User.Id)
            .OrderBy(n => n.Title)
            .Select(n => new { n.Title, n.Link })
            .ToListAsync());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(restantes, Has.Count.EqualTo(2));
            Assert.That(restantes.Select(n => n.Title),
                Is.EqualTo(Expected));
            Assert.That(restantes.Any(n => n.Link == $"/c/{pai.Id}"), Is.False);
            Assert.That(restantes.Any(n => n.Link == $"/c/{filho.Id}"), Is.False);
        }
    }

    [Test]
    public async Task Feed_NotificacaoOrfaLegada_ERemovidaAoListar()
    {
        var auth = await SignUpAsync("Legacy", "legacy@cascade.local", "senha123");
        UseToken(auth.Token);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await WithDbAsync(async db =>
        {
            db.Notifications.Add(new Notification
            {
                UserId = auth.User.Id, Kind = "run.completed",
                Title = "órfã legada", Link = $"/c/{Guid.NewGuid()}",
                CreatedAt = now,
            });
            await db.SaveChangesAsync();
        });

        var feed = await _client.GetAsync("/api/v1/notifications/");
        Assert.That(feed.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await feed.Content.ReadAsStringAsync());
        var restantes = await WithDbAsync(db => db.Notifications
            .CountAsync(n => n.UserId == auth.User.Id));
        Assert.That(restantes, Is.Zero);
    }

    // ---------------- RF-010/RF-011: dados derivados vs analytics ----------------

    [Test]
    public async Task Delete_RemoveDadosDerivadosPesadosEPreservaMetaEMetricas()
    {
        var auth = await SignUpAsync("Deep", "deep@cascade.local", "senha123");
        UseToken(auth.Token);
        var chat = await CriarChatAsync("Limpeza profunda");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        await WithDbAsync(async db =>
        {
            var run = new ChatRun
            {
                Id = $"run-{chat.Id}",
                ChatId = chat.Id, UserId = auth.User.Id, Model = "llama3",
                Status = ChatRunStatus.Completed, RequestJson = "{}",
                CreatedAt = now, CompletedAt = now,
            };
            db.ChatRuns.Add(run);
            var artifact = new RunArtifact
            {
                Id = $"artifact-{chat.Id}",
                UserId = auth.User.Id, ChatId = chat.Id, RunId = run.Id,
                ArtifactKey = $"plan:{chat.Id}", Title = "plano",
                Content = "conteúdo", CreatedAt = now, UpdatedAt = now,
            };
            db.RunArtifacts.Add(artifact);
            db.RunArtifactComments.Add(new RunArtifactComment
            {
                ArtifactId = artifact.Id, UserId = auth.User.Id,
                Content = "comentário", CreatedAt = now,
            });
            db.ChatTaskLists.Add(new ChatTaskList
            {
                ChatId = chat.Id, RunId = run.Id, UserId = auth.User.Id,
                Workdir = "/tmp/work", Seq = 1, ItemsJson = "[]", CreatedAt = now,
            });
            db.ContextSnapshots.Add(new ContextSnapshot
            {
                ChatId = chat.Id, Version = 1, PayloadJson = "[]",
                TokenEstimate = 1, CreatedAt = now, CreatedByUserId = auth.User.Id,
            });
            db.ChatInsights.Add(new ChatInsight
            {
                ChatId = chat.Id, UserId = auth.User.Id,
                AnalysisJson = "{}", UpdatedAt = now,
            });
            db.Feedbacks.Add(new Feedback
            {
                UserId = auth.User.Id, ChatId = chat.Id,
                MessageId = $"m-{chat.Id}", Rating = 1,
                CreatedAt = now, UpdatedAt = now,
            });
            db.ChatJobs.Add(new ChatJob
            {
                ChatId = chat.Id, UserId = auth.User.Id,
                Command = "echo ok", WorkspacePath = "/tmp/work",
                StartedAt = now, FinishedAt = now,
            });
            db.AgentPersonaSessions.Add(new AgentPersonaSession
            {
                PersonaId = "persona-teste", ChatKey = "default",
                ChatId = chat.Id, UpdatedAt = now,
            });
            db.GatewaySessions.Add(new GatewaySession
            {
                PeerId = $"peer-{chat.Id}", ChatId = chat.Id,
                CreatedAt = now, LastInboundAt = now,
            });
            db.AgentTurns.Add(new AgentTurn
            {
                PersonaId = "persona-teste", RunId = run.Id,
                InText = "entrada confidencial", OutText = "resposta",
                Timestamp = now,
            });
            db.GatewayDeliveries.Add(new GatewayDelivery
            {
                ChannelId = "channel-teste", PeerId = $"peer-{chat.Id}",
                Direction = "in", Status = "accepted", RunId = run.Id,
                Excerpt = "trecho confidencial", CreatedAt = now,
            });
            db.AutomationHooks.Add(new AutomationHook
            {
                Id = $"hook-{chat.Id}", UserId = auth.User.Id,
                ChatId = chat.Id, Name = "hook", CreatedAt = now,
            });
            db.AutomationHookDeliveries.Add(new AutomationHookDelivery
            {
                HookId = $"hook-{chat.Id}", RunId = run.Id,
                Status = "accepted", ReceivedAt = now,
            });
            db.ConfigEntries.Add(new ConfigEntry
            {
                Key = $"chat:{chat.Id}:context-notes",
                ValueJson = "\"notas confidenciais\"", UpdatedAt = now,
            });
            db.RunUsageRecords.Add(new RunUsageRecord
            {
                RunId = run.Id, ChatId = chat.Id, UserId = auth.User.Id,
                ModelId = "llama3", PromptTokens = 10, CompletionTokens = 5,
                CostUsd = 0.01, CreatedAt = now,
            });
            await db.SaveChangesAsync();
        });

        var deleted = await _client.DeleteAsync($"/api/v1/chats/{chat.Id}");
        Assert.That(deleted.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await deleted.Content.ReadAsStringAsync());

        var sobras = await WithDbAsync(async db => new
        {
            Artifacts = await db.RunArtifacts.CountAsync(a => a.ChatId == chat.Id),
            Comments = await db.RunArtifactComments.CountAsync(
                c => c.ArtifactId == $"artifact-{chat.Id}"),
            Tasks = await db.ChatTaskLists.CountAsync(t => t.ChatId == chat.Id),
            Snapshots = await db.ContextSnapshots.CountAsync(x => x.ChatId == chat.Id),
            Insights = await db.ChatInsights.CountAsync(i => i.ChatId == chat.Id),
            Feedbacks = await db.Feedbacks.CountAsync(f => f.ChatId == chat.Id),
            Jobs = await db.ChatJobs.CountAsync(j => j.ChatId == chat.Id),
            Personas = await db.AgentPersonaSessions.CountAsync(x => x.ChatId == chat.Id),
            Gateways = await db.GatewaySessions.CountAsync(x => x.ChatId == chat.Id),
            AgentTurns = await db.AgentTurns.CountAsync(x => x.RunId == $"run-{chat.Id}"),
            GatewayDeliveries = await db.GatewayDeliveries.CountAsync(
                x => x.RunId == $"run-{chat.Id}" || x.PeerId == $"peer-{chat.Id}"),
            Hooks = await db.AutomationHooks.CountAsync(x => x.ChatId == chat.Id),
            HookDeliveries = await db.AutomationHookDeliveries.CountAsync(
                x => x.HookId == $"hook-{chat.Id}"),
            Configs = await db.ConfigEntries.CountAsync(
                x => x.Key.StartsWith($"chat:{chat.Id}:")),
            Metas = await db.ChatArchiveMetas.CountAsync(m => m.ChatId == chat.Id),
            Usage = await db.RunUsageRecords.CountAsync(r => r.ChatId == chat.Id),
        });
        using (Assert.EnterMultipleScope())
        {
            Assert.That(sobras.Artifacts, Is.Zero);
            Assert.That(sobras.Comments, Is.Zero);
            Assert.That(sobras.Tasks, Is.Zero);
            Assert.That(sobras.Snapshots, Is.Zero);
            Assert.That(sobras.Insights, Is.Zero);
            Assert.That(sobras.Feedbacks, Is.Zero);
            Assert.That(sobras.Jobs, Is.Zero);
            Assert.That(sobras.Personas, Is.Zero);
            Assert.That(sobras.Gateways, Is.Zero);
            Assert.That(sobras.AgentTurns, Is.Zero);
            Assert.That(sobras.GatewayDeliveries, Is.Zero);
            Assert.That(sobras.Hooks, Is.Zero);
            Assert.That(sobras.HookDeliveries, Is.Zero);
            Assert.That(sobras.Configs, Is.Zero);
            Assert.That(sobras.Metas, Is.EqualTo(1), "título/resumo do lifecycle permanecem");
            Assert.That(sobras.Usage, Is.EqualTo(1), "tokens/custo permanecem para analytics");
        }
    }

    // ---------------- RF-003: idempotência / sem 500 sob concorrência ----------------

    [Test]
    public async Task Delete_ChatComMetaArquivada_NaoEstouraUniqueViolation()
    {
        var auth = await SignUpAsync("Meta", "meta@cascade.local", "senha123");
        UseToken(auth.Token);
        var chat = await CriarChatAsync("Vai morrer");

        // Simula um archive prévio: meta já existe antes do DELETE —
        // o INSERT cego era o que quebrava com UNIQUE constraint (prod 500).
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await WithDbAsync(async db =>
        {
            db.ChatArchiveMetas.Add(new ChatArchiveMeta
            {
                ChatId = chat.Id, UserId = auth.User.Id,
                Title = chat.Title, Status = "archived",
                Summary = "resumo do archive",
                CreatedAt = now, ArchivedAt = now,
            });
            await db.SaveChangesAsync();
        });

        var deleted = await _client.DeleteAsync($"/api/v1/chats/{chat.Id}");
        Assert.That(deleted.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await deleted.Content.ReadAsStringAsync());

        var meta = await WithDbAsync(db => db.ChatArchiveMetas
            .FirstOrDefaultAsync(m => m.ChatId == chat.Id));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meta, Is.Not.Null);
            Assert.That(meta!.Status, Is.EqualTo("deleted"));
            Assert.That(meta.DeletedAt, Is.Not.Null);
            // O resumo do archive é preservado (reuso, não overwrite).
            Assert.That(meta.Summary, Is.EqualTo("resumo do archive"));
        }
    }

    [Test]
    public async Task Delete_SegundoDelete_Retorna404SemErro()
    {
        var auth = await SignUpAsync("Duplo", "duplo@cascade.local", "senha123");
        UseToken(auth.Token);
        var chat = await CriarChatAsync("Morre duas vezes");
        await SeedChatAsync(auth.User.Id, chat.Id, "delegado: morre junto");

        var primeiro = await _client.DeleteAsync($"/api/v1/chats/{chat.Id}");
        Assert.That(primeiro.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        // Double-click/retry do client: 404 limpo, nunca 500.
        var segundo = await _client.DeleteAsync($"/api/v1/chats/{chat.Id}");
        Assert.That(segundo.StatusCode, Is.EqualTo(HttpStatusCode.NotFound),
            await segundo.Content.ReadAsStringAsync());
    }
}
