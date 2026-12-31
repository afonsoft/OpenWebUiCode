using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Fluxo e2e do SPEC-20261009-agent-modes-plan-build: chat em modo
/// <c>plan</c> anuncia as tools gated (SPEC-20261030-plan-exec-analysis:
/// escrita só de SPECs/planos + exec via preset) mas esconde as negadas,
/// a call <c>builtin:plan_exit</c> pergunta "Executar este plano?" e a
/// aprovação promove o chat a <c>build</c> (persistido + evento
/// <c>mode</c>); chamada de escrita fora do escopo de SPECs em plan
/// devolve erro estruturado e o modo permanece. O mock local
/// (HttpListener) faz de Ollama.
/// </summary>
[TestFixture, IsolateEnvironment]
[NonParallelizable]
public class AgentModeE2ETests
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;
    private string _mockBase = null!;
    private string _userId = null!;
    private HttpListener _mock = null!;
    private CancellationTokenSource _mockCts = null!;

    /// <summary>Corpos das chamadas /api/chat recebidas pelo mock.</summary>
    private readonly ConcurrentBag<string> _chatBodies = new();

    /// <summary>Resposta do /api/chat a alternar por teste.</summary>
    private volatile string _emit = "plan_exit";

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-modes-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", $"Data Source={_dbPath}");
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();
        _mockBase = StartMock();

        var admin = await SignUpAsync("Admin", "admin@modes.local");
        _userId = admin.User.Id;
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", admin.Token);
        var config = AdminConfig.Default with { DefaultUserRole = "user" };
        var updated = await _client.PostAsJsonAsync("/api/v1/auths/admin/config", config);
        Assert.That(updated.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await updated.Content.ReadAsStringAsync());

        var connResponse = await _client.PostAsJsonAsync(
            "/api/v1/configs/connections", new ConnectionsConfig([_mockBase], [], []));
        Assert.That(connResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _mockCts.Cancel();
        _mock.Stop();
        _client.Dispose();
        _factory.Dispose();
        if (File.Exists(_dbPath))
        {
            TestInfra.DeleteDb(_dbPath);
        }
        // Workdir criado pelo plan_exit dentro do content root da API.
        try
        {
            var dir = Path.Join(AppContext.BaseDirectory, "..", "..", "..", "..",
                "..", "src", "OpenWebUI.Api", "data", "workspaces", _userId);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException)
        {
            // Limpeza best-effort — data/ é ignorada pelo git.
        }
    }

    private string StartMock()
    {
        var random = new Random();
        var port = 0;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            port = random.Next(40000, 60000);
            _mock = new HttpListener();
            _mock.Prefixes.Add($"http://localhost:{port}/");
            try
            {
                _mock.Start();
                break;
            }
            catch (HttpListenerException)
            {
                _mock.Close();
            }
        }
        if (!_mock.IsListening)
        {
            throw new InvalidOperationException("Nenhuma porta livre para o mock.");
        }
        _mockCts = new CancellationTokenSource();
        _ = Task.Run(() => MockLoopAsync(_mockCts.Token));
        return $"http://localhost:{port}";
    }

    private async Task MockLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _mock.GetContextAsync();
            }
            catch (HttpListenerException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            string body = string.Empty;
            if (ctx.Request.HasEntityBody)
            {
                using var reader = new StreamReader(ctx.Request.InputStream);
                body = await reader.ReadToEndAsync(ct);
            }

            var path = ctx.Request.Url!.AbsolutePath;
            string json;
            if (path == "/api/tags")
            {
                json = "{\"models\":[{\"model\":\"fake:1\",\"name\":\"fake:1\"}]}";
            }
            else if (path == "/api/chat")
            {
                _chatBodies.Add(body);
                json = body.Contains("\"tool_call_id\"", StringComparison.Ordinal)
                    ? "{\"message\":{\"role\":\"assistant\",\"content\":\"resposta final\"}}"
                    : _emit switch
                    {
                        // Em plan: pede o plan_exit com uma SPEC SDD mínima
                        // válida (SPEC-20261015-plan-spec-sdd RF-002).
                        "file_write" =>
                            "{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"call-fw\",\"function\":{\"name\":\"builtin:file_write\",\"arguments\":{\"path\":\"x.txt\",\"content\":\"v\"}}}]}}",
                        "subagent_manage_list" =>
                            "{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"call-sm\",\"function\":{\"name\":\"builtin:subagent_manage\",\"arguments\":{\"operation\":\"list\"}}}]}}",
                        _ =>
                            "{\"message\":{\"role\":\"assistant\",\"content\":\"\",\"tool_calls\":[{\"id\":\"call-pe\",\"function\":{\"name\":\"builtin:plan_exit\",\"arguments\":{\"plan\":\"# SPEC-20261015-x\\n## 0. Metadata\\nStatus: Draft\\n## 1. User Story\\nx\\n## 2. Scope\\nx\\n## 4. Requirements\\nRF-001 1. Ler\\n## 6. Acceptance Criteria\\nx\\n## 7. Task Plan\\nx\",\"title\":\"T\"}}}]}}",
                    };
            }
            else
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                continue;
            }

            var bytes = Encoding.UTF8.GetBytes(json);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(bytes, ct);
            ctx.Response.Close();
        }
    }

    private async Task<AuthResponse> SignUpAsync(string name, string email)
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/auths/signup", new SignUpRequest(name, email, "senha123"));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private async Task<ChatResponse> CriarChatAsync(string? mode = null)
    {
        var created = await _client.PostAsJsonAsync(
            "/api/v1/chats/", new ChatUpsertRequest("Chat modos", ["fake:1"], []));
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await created.Content.ReadAsStringAsync());
        var chat = (await created.Content.ReadFromJsonAsync<ChatResponse>())!;
        if (mode is not null)
        {
            var patched = await _client.PatchAsJsonAsync(
                $"/api/v1/chats/{chat.Id}", new ChatPatchRequest(null, Mode: mode));
            Assert.That(patched.StatusCode, Is.EqualTo(HttpStatusCode.OK),
                await patched.Content.ReadAsStringAsync());
            chat = (await patched.Content.ReadFromJsonAsync<ChatResponse>())!;
        }
        return chat;
    }

    private async Task<ChatRunResponse> EnfileirarAsync(
        string chatId, IReadOnlyList<string>? toolIds = null,
        string content = "planeje")
    {
        // Corpos de /api/chat ficam por teste — a bag é compartilhada.
        _chatBodies.Clear();
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chatId}/messages",
            new EnqueueChatRunRequest(content, "fake:1", ToolIds: toolIds));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
            await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<ChatRunResponse>())!;
    }

    /// <summary>Lê o stream da run; ao ver <c>question_asked</c> aprova.</summary>
    private async Task<List<(string Event, string Data)>> LerStreamAteFecharAsync(
        string chatId, string runId, bool aprovarPergunta, CancellationToken ct,
        string decision = "approve")
    {
        var eventos = new List<(string, string)>();
        using var request = new HttpRequestMessage(
            HttpMethod.Get, $"/api/v1/chats/{chatId}/runs/{runId}/stream?lastSeq=0");
        using var response = await _client.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, ct);

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var evento = "";
        while (await reader.ReadLineAsync(ct) is { } linha)
        {
            if (linha.StartsWith("event:", StringComparison.Ordinal))
            {
                evento = linha["event:".Length..].Trim();
            }
            else if (linha.StartsWith("data:", StringComparison.Ordinal))
            {
                var payload = linha["data:".Length..].Trim();
                eventos.Add((evento, payload));
                if ((evento == "question_asked" || evento == "approval_asked")
                    && aprovarPergunta)
                {
                    var callId = JsonDocument.Parse(payload).RootElement
                        .GetProperty("callId").GetString()!;
                    var decide = await _client.PostAsJsonAsync(
                        $"/api/v1/chats/{chatId}/runs/{runId}/approvals/{callId}",
                        new RunApprovalDecisionRequest(decision, false, "Executar o plano"), ct);
                    Assert.That(decide.StatusCode, Is.EqualTo(HttpStatusCode.OK),
                        await decide.Content.ReadAsStringAsync(ct));
                }
                if (evento == "status"
                    && (payload.Contains("\"completed\"") || payload.Contains("\"failed\"")
                        || payload.Contains("\"stopped\"") || payload.Contains("\"interrupted\"")))
                {
                    break;
                }
                evento = "";
            }
        }
        return eventos;
    }

    // ---- PATCH mode (RF-001) ----

    [Test]
    public async Task Patch_Mode_PersisteEValida()
    {
        var chat = await CriarChatAsync();
        // SPEC-15: chat novo nasce em "chat" (sem repo → sem workspace).
        Assert.That(chat.Mode, Is.EqualTo("chat"));

        var plan = await _client.PatchAsJsonAsync(
            $"/api/v1/chats/{chat.Id}", new ChatPatchRequest(null, Mode: "plan"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(plan.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(
                (await plan.Content.ReadFromJsonAsync<ChatResponse>())!.Mode,
                Is.EqualTo("plan"));
        }

        var invalido = await _client.PatchAsJsonAsync(
            $"/api/v1/chats/{chat.Id}", new ChatPatchRequest(null, Mode: "yolo"));
        Assert.That(invalido.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var reload = await _client.GetFromJsonAsync<ChatResponse>($"/api/v1/chats/{chat.Id}");
        Assert.That(reload!.Mode, Is.EqualTo("plan"));
    }

    // ---- Fluxo plan → plan_exit → aprovação → build (RF-002/RF-003) ----

    [Test]
    public async Task PlanMode_PlanExitAprovado_PromoveBuild()
    {
        _emit = "plan_exit";
        var chat = await CriarChatAsync("plan");

        // SPEC-15: build exige repo vinculado — seed do binding por chat no
        // kv para a promoção plan→build resolver (clone é nível de serviço).
        using (var scope = _factory.Services.CreateScope())
        {
            var config = scope.ServiceProvider.GetRequiredService<ConfigService>();
            await config.SetAsync(
                $"chat:{chat.Id}:workspace.repo",
                new WorkspaceRepoBinding("a/b", "main", "repos/a__b", null, null),
                default);
        }
        var run = await EnfileirarAsync(chat.Id,
            ["builtin:file_read", "builtin:file_write", "builtin:job_kill"]);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var eventos = await LerStreamAteFecharAsync(chat.Id, run.Id, true, cts.Token);

        using (Assert.EnterMultipleScope())
        {
            // 1. Plan anuncia a escrita gated (SPEC-20261030) e o
            //    plan_exit; a tool negada (job_kill) fica de fora.
            var primeira = _chatBodies.First(b => !b.Contains("\"tool_call_id\""));
            Assert.That(primeira, Does.Contain("builtin_file_write"),
                "file_write gated é anunciada em plan");
            Assert.That(primeira, Does.Not.Contain("builtin_job_kill"),
                "job_kill segue negada — não anunciada em plan");
            Assert.That(primeira, Does.Contain("builtin_plan_exit"),
                "plan_exit precisa ser anunciado em plan");
            Assert.That(primeira, Does.Contain("builtin_file_read"));

            // 2. Pergunta "Executar este plano?" emitida pelo gate, com
            //    as duas opções canônicas do bloco de aprovação.
            Assert.That(eventos.Any(e => e.Event == "question_asked"
                && e.Data.Contains("Executar este plano")), Is.True);
            Assert.That(eventos.Any(e => e.Event == "question_asked"
                && e.Data.Contains("Continuar planejando")), Is.True,
                "opção de seguir planejando permanece na pergunta do gate");

            // 3. Evento mode=build publicado após a aprovação.
            Assert.That(eventos.Any(e => e.Event == "mode"
                && e.Data.Contains("\"build\"")), Is.True);

            // 4. Rodada pós-aprovação já anunciou file_write (modo build).
            var segunda = _chatBodies.LastOrDefault(b => b.Contains("\"tool_call_id\""));
            Assert.That(segunda, Is.Not.Null);
            Assert.That(segunda!, Does.Contain("builtin_file_write"),
                "após a promoção o spec anunciado volta a ter file_write");
        }

        // 5. Chat persistiu a promoção; plano gravado no workdir.
        var reload = await _client.GetFromJsonAsync<ChatResponse>($"/api/v1/chats/{chat.Id}");
        Assert.That(reload!.Mode, Is.EqualTo("build"));

        // 6. O fato durável do gate tem só metadata estrutural do artifact —
        // nunca o conteúdo do plano nem os arguments brutos da call.
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var gatePayload = db.ChatRunEvents
                .Where(e => e.RunId == run.Id
                    && e.Type == RunEventWriter.Types.ApprovalGateOpened)
                .OrderBy(e => e.Seq)
                .Select(e => e.PayloadJson)
                .AsEnumerable()
                .FirstOrDefault(e => e.Contains("\"callId\":\"call-pe\""));
            Assert.That(gatePayload, Is.Not.Null, "faltou approval_gate_opened do plan_exit");
            using var gateDoc = JsonDocument.Parse(gatePayload!);
            var gateRoot = gateDoc.RootElement;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(gateRoot.GetProperty("gate").GetString(), Is.EqualTo("plan_exit"));
                Assert.That(gateRoot.GetProperty("planPath").GetString(),
                    Does.StartWith(".openwebui/plans/"));
                Assert.That(gatePayload, Does.Not.Contain("1. Ler"),
                    "conteúdo do plano vazou no evento durável");
                Assert.That(gatePayload, Does.Not.Contain("argumentsJson"));
            }
        }

        var planDir = Path.Join(AppContext.BaseDirectory, "..", "..", "..", "..",
            "..", "src", "OpenWebUI.Api", "data", "workspaces", _userId,
            ".openwebui", "plans");
        Assert.That(Directory.Exists(planDir), Is.True, "diretório de planos não criado");
        var planFiles = Directory.GetFiles(planDir, "*.md");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(planFiles, Is.Not.Empty);
            Assert.That(File.ReadAllText(planFiles[0]), Does.Contain("1. Ler"));
        }
    }

    /// <summary>SPEC-20261122 RF-001: sem repo vinculado o plano aprovado
    /// promove para build do mesmo jeito (a pasta scratch cobre o workdir)
    /// — antes ia para chat e a aprovação parecia "não fazer nada".</summary>
    [Test]
    public async Task PlanMode_PlanExitAprovado_SemBinding_PromoveBuild()
    {
        _emit = "plan_exit";
        var chat = await CriarChatAsync("plan");
        // Sem seed de binding — o cenário do bug reportado.

        var run = await EnfileirarAsync(chat.Id, ["builtin:file_write"]);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var eventos = await LerStreamAteFecharAsync(chat.Id, run.Id, true, cts.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(eventos.Any(e => e.Event == "mode"
                && e.Data.Contains("\"build\"")), Is.True,
                "aprovação sem binding tem de promover a build");
        }
        var reload = await _client.GetFromJsonAsync<ChatResponse>(
            $"/api/v1/chats/{chat.Id}");
        Assert.That(reload!.Mode, Is.EqualTo("build"));
    }

    /// <summary>RF-004+RF-005: "/build …" digitado troca o modo, sobe o
    /// preset para smart e persiste só o restante como mensagem.</summary>
    [Test]
    public async Task Enqueue_SlashBuild_MudaModoPresetEConteudo()
    {
        var chat = await CriarChatAsync();
        Assert.That(chat.Mode, Is.EqualTo("chat"));

        _ = await EnfileirarAsync(chat.Id, content: "/build implemente x");

        var reload = await _client.GetFromJsonAsync<ChatResponse>(
            $"/api/v1/chats/{chat.Id}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reload!.Mode, Is.EqualTo("build"));
            Assert.That(reload.ApprovalPreset, Is.EqualTo("smart"),
                "entrada em build sobe o preset default para smart");
            Assert.That(reload.Messages.Any(m => m.Role == "user"
                && m.Content == "implemente x"), Is.True,
                "o /build não pode vazar para a mensagem persistida");
            Assert.That(reload.Messages.Any(m => m.Role == "user"
                && m.Content.StartsWith("/build")), Is.False);
        }
    }

    /// <summary>RF-005: preset pinado pelo dono não é sobrescrito pelas
    /// transições de modo.</summary>
    [Test]
    public async Task Patch_ModeEBumpDePreset_RespeitandoPin()
    {
        var chat = await CriarChatAsync();

        // Entrada em plan: preset conservador (default) → smart.
        var plan = await _client.PatchAsJsonAsync(
            $"/api/v1/chats/{chat.Id}", new ChatPatchRequest(null, Mode: "plan"));
        var planChat = (await plan.Content.ReadFromJsonAsync<ChatResponse>())!;
        Assert.That(planChat.ApprovalPreset, Is.EqualTo("smart"));

        // Escolha manual marca o pin — a transição seguinte não mexe.
        var manual = await _client.PatchAsJsonAsync(
            $"/api/v1/chats/{chat.Id}",
            new ChatPatchRequest("approve-mutations", Mode: "chat"));
        Assert.That((await manual.Content
            .ReadFromJsonAsync<ChatResponse>())!.ApprovalPreset,
            Is.EqualTo("approve-mutations"));

        var build = await _client.PatchAsJsonAsync(
            $"/api/v1/chats/{chat.Id}", new ChatPatchRequest(null, Mode: "build"));
        var buildChat = (await build.Content.ReadFromJsonAsync<ChatResponse>())!;
        Assert.That(buildChat.ApprovalPreset, Is.EqualTo("approve-mutations"),
            "preset pinado pelo dono sobrevive à entrada em build");
    }

    [Test]
    public async Task PlanMode_FileWriteCall_ErroEstruturadoEModoSeguePlan()
    {
        _emit = "file_write";
        try
        {
            var chat = await CriarChatAsync("plan");
            var run = await EnfileirarAsync(chat.Id, ["builtin:file_write"]);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var eventos = await LerStreamAteFecharAsync(chat.Id, run.Id, false, cts.Token);

            var payload = eventos.FirstOrDefault(e => e.Event == "tool_result"
                && e.Data.Contains("bloqueada")).Data;
            Assert.That(payload, Is.Not.Null,
                "esperava erro estruturado do ruleset no tool_result");
            using var doc = JsonDocument.Parse(payload!);
            var error = doc.RootElement.GetProperty("result")
                .GetProperty("runtime").GetProperty("error");
            using (Assert.EnterMultipleScope())
            {
                // Covers RF-003/AC-04: negação do modo tem taxonomia segura.
                Assert.That(error.EnumerateObject().Select(p => p.Name).ToArray(),
                    Is.EquivalentTo(["code", "retryable"]));
                Assert.That(error.GetProperty("code").GetString(),
                    Is.EqualTo("permission_mode_denied"));
                Assert.That(error.GetProperty("retryable").GetBoolean(), Is.False);
                // Sem prompt de aprovação — a negação do modo é direta.
                Assert.That(eventos.Any(e => e.Event == "approval_asked"), Is.False);
                Assert.That(eventos.Any(e => e.Event == "question_asked"), Is.False);
            }

            var reload = await _client.GetFromJsonAsync<ChatResponse>($"/api/v1/chats/{chat.Id}");
            Assert.That(reload!.Mode, Is.EqualTo("plan"), "modo permanece plan");
        }
        finally
        {
            _emit = "plan_exit";
        }
    }

    // ---- Overrides persistentes do dono (SPEC-20261013-approval-tiers RF-002) ----

    /// <summary>Chat em modo build (binding semeado) com preset opcional.</summary>
    private async Task<ChatResponse> CriarChatBuildAsync(string? preset = null)
    {
        var chat = await CriarChatAsync();
        using (var scope = _factory.Services.CreateScope())
        {
            var config = scope.ServiceProvider.GetRequiredService<ConfigService>();
            await config.SetAsync(
                $"chat:{chat.Id}:workspace.repo",
                new WorkspaceRepoBinding("a/b", "main", "repos/a__b", null, null),
                default);
        }
        var patched = await _client.PatchAsJsonAsync(
            $"/api/v1/chats/{chat.Id}",
            new ChatPatchRequest(preset, Mode: "build"));
        Assert.That(patched.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await patched.Content.ReadAsStringAsync());
        return (await patched.Content.ReadFromJsonAsync<ChatResponse>())!;
    }

    private async Task SetOverrideAsync(string tool, string? action)
    {
        var response = await _client.PutAsJsonAsync(
            "/api/v1/users/user/tool-approvals",
            new UpdateToolApprovalsRequest(
                new Dictionary<string, string?> { [tool] = action }));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await response.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task ApprovalRejeitada_FileWriteCall_ExpoeTaxonomiaNoEnvelope()
    {
        // Covers RF-003/AC-05: rejeição explícita vira runtime.error
        // machine-readable no envelope, sem mudar o texto visível ao modelo.
        _emit = "file_write";
        try
        {
            var chat = await CriarChatBuildAsync("approve-mutations");
            var run = await EnfileirarAsync(chat.Id, ["builtin:file_write"]);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var eventos = await LerStreamAteFecharAsync(
                chat.Id, run.Id, true, cts.Token, decision: "deny");

            var payload = eventos.FirstOrDefault(e => e.Event == "tool_result").Data;
            Assert.That(payload, Is.Not.Null, "faltou tool_result da negação");
            using var doc = JsonDocument.Parse(payload!);
            var result = doc.RootElement.GetProperty("result");
            var error = result.GetProperty("runtime").GetProperty("error");
            var preview = doc.RootElement.GetProperty("preview").GetString();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(error.EnumerateObject().Select(p => p.Name).ToArray(),
                    Is.EquivalentTo(["code", "retryable"]));
                Assert.That(error.GetProperty("code").GetString(),
                    Is.EqualTo("approval_denied"));
                Assert.That(error.GetProperty("retryable").GetBoolean(), Is.False);
                Assert.That(error.GetRawText(), Does.Not.Contain("Executar o plano"));
                Assert.That(preview,
                    Does.Contain("execução negada pelo usuário"));
            }
        }
        finally
        {
            _emit = "plan_exit";
        }
    }

    [Test]
    public async Task AllowReadonly_FileWriteCall_ExpoePresetNegadoNoEnvelope()
    {
        // Covers RF-003/AC-06: negação determinística do preset allow-readonly
        // vira permission_preset_denied no runtime.error.
        _emit = "file_write";
        try
        {
            var chat = await CriarChatBuildAsync("allow-readonly");
            var run = await EnfileirarAsync(chat.Id, ["builtin:file_write"]);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var eventos = await LerStreamAteFecharAsync(
                chat.Id, run.Id, false, cts.Token);

            var payload = eventos.FirstOrDefault(e => e.Event == "tool_result").Data;
            Assert.That(payload, Is.Not.Null, "faltou tool_result do preset");
            using var doc = JsonDocument.Parse(payload!);
            var error = doc.RootElement.GetProperty("result")
                .GetProperty("runtime").GetProperty("error");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(error.EnumerateObject().Select(p => p.Name).ToArray(),
                    Is.EquivalentTo(["code", "retryable"]));
                Assert.That(error.GetProperty("code").GetString(),
                    Is.EqualTo("permission_preset_denied"));
                Assert.That(error.GetProperty("retryable").GetBoolean(), Is.False);
                Assert.That(error.GetRawText(), Does.Not.Contain("x.txt"));
                Assert.That(eventos.Any(e => e.Event == "approval_asked"), Is.False);
            }
        }
        finally
        {
            _emit = "plan_exit";
        }
    }

    [Test]
    public async Task OverrideDeny_FileWriteCall_ErroSemPrompt()
    {
        _emit = "file_write";
        try
        {
            var chat = await CriarChatBuildAsync();
            await SetOverrideAsync("file_write", "deny");

            var run = await EnfileirarAsync(chat.Id, ["builtin:file_write"]);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var eventos = await LerStreamAteFecharAsync(chat.Id, run.Id, false, cts.Token);

            var payload = eventos.FirstOrDefault(e => e.Event == "tool_result"
                && e.Data.Contains("bloqueada pelo dono")).Data;
            Assert.That(payload, Is.Not.Null,
                "esperava erro estruturado do override deny");
            using var doc = JsonDocument.Parse(payload!);
            var error = doc.RootElement.GetProperty("result")
                .GetProperty("runtime").GetProperty("error");
            using (Assert.EnterMultipleScope())
            {
                // Covers RF-003/AC-08: override deny tem taxonomia segura.
                Assert.That(error.EnumerateObject().Select(p => p.Name).ToArray(),
                    Is.EquivalentTo(["code", "retryable"]));
                Assert.That(error.GetProperty("code").GetString(),
                    Is.EqualTo("tool_override_denied"));
                Assert.That(error.GetProperty("retryable").GetBoolean(), Is.False);
                Assert.That(eventos.Any(e => e.Event == "approval_asked"), Is.False);
                Assert.That(eventos.Any(e => e.Event == "question_asked"), Is.False);
            }
        }
        finally
        {
            await SetOverrideAsync("file_write", null);
            _emit = "plan_exit";
        }
    }


    /// <summary>Regression for SEC-1125-0002/RF-003: list é read-only e não
    /// pede aprovação, mas override deny do dono continua sendo um bloqueio
    /// duro anterior ao bypass estreito de approval.</summary>
    [Test]
    public async Task OverrideDeny_SubagentManageList_ErroSemPrompt()
    {
        _emit = "subagent_manage_list";
        try
        {
            var chat = await CriarChatBuildAsync();
            await SetOverrideAsync("subagent_manage", "deny");

            var run = await EnfileirarAsync(chat.Id, ["builtin:subagent_manage"]);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var eventos = await LerStreamAteFecharAsync(chat.Id, run.Id, false, cts.Token);

            var payload = eventos.FirstOrDefault(e => e.Event == "tool_result"
                && e.Data.Contains("bloqueada pelo dono")).Data;
            Assert.That(payload, Is.Not.Null,
                "override deny deve bloquear até operações read-only de subagent_manage");
            using var doc = JsonDocument.Parse(payload!);
            var error = doc.RootElement.GetProperty("result")
                .GetProperty("runtime").GetProperty("error");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(error.GetProperty("code").GetString(),
                    Is.EqualTo("tool_override_denied"));
                Assert.That(error.GetProperty("retryable").GetBoolean(), Is.False);
                Assert.That(eventos.Any(e => e.Event == "approval_asked"), Is.False);
                Assert.That(eventos.Any(e => e.Event == "question_asked"), Is.False);
            }
        }
        finally
        {
            await SetOverrideAsync("subagent_manage", null);
            _emit = "plan_exit";
        }
    }

    [Test]
    public async Task OverrideAllow_FileWriteCall_ExecutaSemPrompt()
    {
        _emit = "file_write";
        try
        {
            // Preset padrão approve-mutations pediria aprovação para
            // file_write — o override allow tem de curto-circuitar o gate.
            var chat = await CriarChatBuildAsync();
            await SetOverrideAsync("file_write", "allow");

            var run = await EnfileirarAsync(chat.Id, ["builtin:file_write"]);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var eventos = await LerStreamAteFecharAsync(chat.Id, run.Id, false, cts.Token);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(eventos.Any(e => e.Event == "approval_asked"), Is.False,
                    "override allow não pode pedir aprovação");
                Assert.That(eventos.Any(e => e.Event == "question_asked"), Is.False);
                // A tool rodou: resultado voltou ao provider (2ª /api/chat
                // com tool_call_id) e a run fechou completed.
                Assert.That(eventos.Any(e => e.Event == "tool_result"), Is.True);
                Assert.That(_chatBodies.Any(b => b.Contains("\"tool_call_id\"")),
                    Is.True, "tool_result não voltou ao provider");
                Assert.That(eventos.Any(e => e.Event == "status"
                    && e.Data.Contains("\"completed\"")), Is.True);
            }
        }
        finally
        {
            await SetOverrideAsync("file_write", null);
            _emit = "plan_exit";
        }
    }

    [Test]
    public async Task OverridePrompt_EmAlwaysAllow_NaoPergunta()
    {
        _emit = "file_write";
        try
        {
            // always-allow é automático de verdade: overrides de prompt
            // (ask não-negação) não podem estacionar a run — só negações
            // duras seguem vencendo o preset.
            var chat = await CriarChatBuildAsync("always-allow");
            await SetOverrideAsync("file_write", "prompt");

            var run = await EnfileirarAsync(chat.Id, ["builtin:file_write"]);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var eventos = await LerStreamAteFecharAsync(chat.Id, run.Id, true, cts.Token);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(eventos.Any(e => e.Event == "approval_asked"), Is.False,
                    "always-allow não pode pedir aprovação por override prompt");
                // Caminho rápido do gate tardio extraído: a call executa de
                // verdade — tool_result sem erro de permissão no runtime.
                var resultado = eventos.FirstOrDefault(e => e.Event == "tool_result").Data;
                Assert.That(resultado, Is.Not.Null);
                Assert.That(resultado, Does.Not.Contain("permission_"),
                    "execução passou sem negação de permissão");
                Assert.That(eventos.Any(e => e.Event == "tool_result"), Is.True);
                Assert.That(eventos.Any(e => e.Event == "status"
                    && e.Data.Contains("\"completed\"")), Is.True);
            }
        }
        finally
        {
            await SetOverrideAsync("file_write", null);
            _emit = "plan_exit";
        }
    }
}
