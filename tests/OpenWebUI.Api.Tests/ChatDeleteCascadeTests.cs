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
        Assert.Multiple(() =>
        {
            Assert.That(metas.Keys, Is.EquivalentTo(new[] { pai.Id, filhoA.Id, filhoB.Id, neto.Id }));
            Assert.That(metas.Values, Has.All.EqualTo("deleted"));
        });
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
        Assert.Multiple(() =>
        {
            Assert.That(sobras.Runs, Is.Zero);
            Assert.That(sobras.Events, Is.Zero);
            Assert.That(sobras.Steers, Is.Zero);
            Assert.That(sobras.Msgs, Is.Zero);
        });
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
        Assert.Multiple(() =>
        {
            Assert.That(meta, Is.Not.Null);
            Assert.That(meta!.Status, Is.EqualTo("deleted"));
            Assert.That(meta.DeletedAt, Is.Not.Null);
            // O resumo do archive é preservado (reuso, não overwrite).
            Assert.That(meta.Summary, Is.EqualTo("resumo do archive"));
        });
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
